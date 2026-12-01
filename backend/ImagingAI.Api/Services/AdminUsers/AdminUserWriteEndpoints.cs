using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Contracts.AdminUsers;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace ImagingAI.Api.Services.AdminUsers;

internal static class AdminUserWriteEndpoints
{
    internal const string EnableKey = "AdminUsers:EnableWrites";
    private sealed record Boundary(string Method);

    internal static bool IsAllowed(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<Boundary>() is { } boundary &&
        context.Request.Method == boundary.Method;

    internal static void MapAdminUserWrites(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/admin").RequireAuthorization(SystemAdminAuthorization.PolicyName);
        group.MapGet("/csrf", (HttpContext context, AdminSessionAntiforgery csrf) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { token = csrf.Issue(context) });
        }).WithMetadata(new Boundary("GET"));
        group.MapPost("/users/create-step-up", BeginAsync).WithMetadata(new Boundary("POST"));
        group.MapPost("/users/create-step-up/verify", VerifyAsync).WithMetadata(new Boundary("POST"));
        group.MapPost("/users", CreateAsync).WithMetadata(new Boundary("POST"));
        group.MapPut("/users/{userId:long:min(1)}", RenameAsync).WithMetadata(new Boundary("PUT"));
        if (endpoints.ServiceProvider.GetRequiredService<IConfiguration>().GetValue<bool>("AdminUsers:EnableLifecycle"))
        {
            group.MapPost("/users/{userId:long:min(1)}/step-up", SecurityStepAsync).WithMetadata(new Boundary("POST"));
            group.MapPut("/users/{userId:long:min(1)}/security", SecurityWriteAsync).WithMetadata(new Boundary("PUT"));
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record BeginRequest(CreateAdminUserRequest? User, string? Password, bool Cancel = false);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record VerifyRequest(CreateAdminUserRequest? User, string? Code);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record SecurityStepRequest(AdminUserSecurityChange? Change, string? Password, string? Code, bool Cancel);

    private static async Task<IResult> SecurityStepAsync(HttpContext context, long userId,
        AdminSessionAntiforgery csrf, AuthSessionStore sessions, AdminUserStepUpStore stepUp, CreateIntents intents)
    {
        var (session, error) = await AuthorizeAsync(context, csrf, sessions);
        if (session is null) return Problem(error);
        if (await ReadBodyAsync<SecurityStepRequest>(context) is not { } body) return Problem(400);
        if (body.Cancel)
        {
            intents.Cancel(session.Id);
            return Results.NoContent();
        }
        var headers = context.Request.Headers.IfMatch;
        if (headers.Count != 1 || AdminUserContractValidation.ValidateIfMatch(headers[0]) is not null ||
            body.Change?.Normalize() is not { } change)
            return Problem(400);
        var digest = change.Digest(userId, headers[0]!.Trim(' ', '\t'));
        if (body.Password is { Length: > 0 and <= 256 } password && body.Code is null)
        {
            var entry = intents.Start(session.Id, digest, session.ExpiresAt);
            if (entry is null) return Problem(429);
            var result = await stepUp.BeginAsync(session, change.Operation, userId, digest,
                context.Connection.RemoteIpAddress!, password, context.RequestAborted);
            if (result is { Status: EmailOtpStatus.Pending, ChallengeId: not null })
                return intents.SetChallenge(session.Id, entry, result.ChallengeId) ? Results.NoContent() :
                    Problem(AdminUserError.StepUpRestartRequired);
            intents.Cancel(session.Id, entry);
            return OtpProblem(result.Status, AdminUserError.StepUpRestartRequired);
        }
        if (body.Password is not null || !EmailOtpCode.IsValid(body.Code)) return Problem(400);
        if (intents.Find(session.Id, digest) is not { Challenge: not null } current)
            return Problem(AdminUserError.StepUpRestartRequired);
        var verified = await stepUp.VerifyAsync(session, change.Operation, userId, digest,
            context.Connection.RemoteIpAddress!, current.Challenge, body.Code!, context.RequestAborted);
        return verified is { Status: EmailOtpStatus.Verified, Proof: not null }
            ? (intents.SetProof(session.Id, current, verified.Proof) ? Results.NoContent() :
                Problem(AdminUserError.StepUpRestartRequired))
            : OtpProblem(verified.Status, AdminUserError.StepUpCodeRejected);
    }

    private static async Task<IResult> SecurityWriteAsync(HttpContext context, long userId, AdminUserWriteService service)
    {
        context.Response.Headers.CacheControl = "no-store";
        if ((await ReadBodyAsync<AdminUserSecurityChange>(context))?.Normalize() is not { } change)
            return Problem(400);
        return WriteResponse(context, await service.WriteAsync(context, userId, change.DisplayName, change));
    }

    private static async Task<(AuthSessionStore.DevelopmentSession? Session, AdminUserError Error)> AuthorizeAsync(
        HttpContext context, AdminSessionAntiforgery csrf, AuthSessionStore sessions)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!SystemAdminAuthorization.TryGetActor(context.User, out var actor))
            return (null, AdminUserError.Forbidden);
        if (!await csrf.ValidateAsync(context))
            return (null, AdminUserError.InvalidAdminCsrf);
        var session = sessions.FindSession(context.User.FindFirstValue(AuthRegistration.SessionClaim));
        return session?.UserId == actor && session.ActiveRoleCode == "SYSTEM_ADMIN"
            ? (session, default) : (null, AdminUserError.Unauthenticated);
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpContext context) where T : class
    {
        if (!context.Request.HasJsonContentType() || context.Request.ContentLength > 4096) return null;
        var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 4096;
        try { return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted); }
        catch (Exception error) when (error is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<IResult> BeginAsync(HttpContext context,
        AdminSessionAntiforgery csrf, AuthSessionStore sessions, AdminUserStepUpStore stepUp, CreateIntents intents)
    {
        var (session, error) = await AuthorizeAsync(context, csrf, sessions);
        if (session is null) return Problem(error);
        intents.Cancel(session.Id);
        var request = await ReadBodyAsync<BeginRequest>(context);
        if (request is null) return Problem(400);
        if (request.Cancel) return Results.NoContent();
        if (AdminUserCreateService.Normalize(request.User) is not { } user ||
            request.Password is not { Length: > 0 and <= 256 } password)
            return Problem(400);
        if (user.IncludesAdministrator && !context.RequestServices.GetRequiredService<IConfiguration>()
                .GetValue<bool>("AdminUsers:EnableAdministratorChanges"))
            return Problem(AdminUserError.AdministratorGate);
        var entry = intents.Start(session.Id, user.Digest, session.ExpiresAt);
        if (entry is null) return Problem(429);
        var result = await stepUp.BeginAsync(session, "USER_CREATE", 0, user.Digest,
            context.Connection.RemoteIpAddress!, password, context.RequestAborted);
        if (result is { Status: EmailOtpStatus.Pending, ChallengeId: not null })
            return intents.SetChallenge(session.Id, entry, result.ChallengeId) ? Results.NoContent() :
                Problem(AdminUserError.StepUpRestartRequired);
        intents.Cancel(session.Id, entry);
        return OtpProblem(result.Status, AdminUserError.StepUpRestartRequired);
    }

    private static async Task<IResult> VerifyAsync(HttpContext context,
        AdminSessionAntiforgery csrf, AuthSessionStore sessions, AdminUserStepUpStore stepUp, CreateIntents intents)
    {
        var (session, error) = await AuthorizeAsync(context, csrf, sessions);
        if (session is null) return Problem(error);
        var request = await ReadBodyAsync<VerifyRequest>(context);
        if (request is null || AdminUserCreateService.Normalize(request.User) is not { } user || !EmailOtpCode.IsValid(request.Code))
        {
            intents.Cancel(session.Id);
            return Problem(400);
        }
        if (intents.Find(session.Id, user.Digest) is not { Challenge: not null } entry)
            return Problem(AdminUserError.StepUpRestartRequired);
        if (user.IncludesAdministrator && !context.RequestServices.GetRequiredService<IConfiguration>()
                .GetValue<bool>("AdminUsers:EnableAdministratorChanges"))
        {
            intents.Cancel(session.Id, entry);
            return Problem(AdminUserError.AdministratorGate);
        }
        var result = await stepUp.VerifyAsync(session, "USER_CREATE", 0, user.Digest,
            context.Connection.RemoteIpAddress!, entry.Challenge, request.Code!, context.RequestAborted);
        return result is { Status: EmailOtpStatus.Verified, Proof: not null }
            ? (intents.SetProof(session.Id, entry, result.Proof) ? Results.NoContent() :
                Problem(AdminUserError.StepUpRestartRequired))
            : OtpProblem(result.Status, AdminUserError.StepUpCodeRejected);
    }

    private static async Task<IResult> CreateAsync(HttpContext context,
        AdminSessionAntiforgery csrf, AuthSessionStore sessions, AdminUserCreateService service,
        CreateIntents intents, AdminUserEntityTag tag, IOptions<JsonOptions> json)
    {
        var (session, error) = await AuthorizeAsync(context, csrf, sessions);
        if (session is null) return Problem(error);
        if (AdminUserCreateService.Normalize(await ReadBodyAsync<CreateAdminUserRequest>(context)) is not { } user)
        {
            intents.Cancel(session.Id);
            return Problem(400);
        }
        if (intents.Find(session.Id, user.Digest) is not { Proof: not null } entry)
            return Problem(AdminUserError.StepUpRestartRequired);
        var result = await service.CreateAsync(session, user, entry, context.RequestAborted);
        if (result.Detail is null)
        {
            if (result.UnknownOperation is { } operation)
                context.Response.Headers["X-Operation-Id"] = operation.ToString();
            return Problem(result.Status);
        }
        var (bytes, etag) = AdminUserReadEndpoints.CreateRepresentation(result.Detail, tag, json.Value.SerializerOptions);
        context.Response.Headers.ETag = etag;
        context.Response.Headers.Location = "/api/admin/users/" + result.Detail.User.UserId.ToString(CultureInfo.InvariantCulture);
        context.Response.StatusCode = 201;
        return Results.Bytes(bytes, "application/json; charset=utf-8");
    }

    private static async Task<IResult> RenameAsync(HttpContext context,
        AdminUserWriteService service)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!long.TryParse(context.Request.RouteValues["userId"] as string, NumberStyles.None,
                CultureInfo.InvariantCulture, out var id) || id <= 0)
            return Problem(400);
        if (await ReadBodyAsync<UpdateAdminUserProfileRequest>(context) is not { } request)
            return Problem(400);
        return WriteResponse(context, await service.UpdateDisplayNameAsync(context, id, request));
    }

    private static IResult WriteResponse(HttpContext context, AdminUserWriteService.Result result)
    {
        if (result.CommitUnknown && result.OperationId is { } operation)
            context.Response.Headers["X-Operation-Id"] = operation.ToString();
        return result.Problem is { } problem
            ? Results.Json(problem, statusCode: result.Status, contentType: AdminUserProblem.ContentType)
            : Results.NoContent();
    }

    private static IResult OtpProblem(EmailOtpStatus status, AdminUserError rejected) => Problem(status switch
    {
        EmailOtpStatus.RateLimited or EmailOtpStatus.AttemptsExhausted => AdminUserError.RateLimited,
        EmailOtpStatus.Unavailable or EmailOtpStatus.DeliveryFailed => AdminUserError.Unavailable,
        EmailOtpStatus.PasswordRejected => AdminUserError.StepUpPasswordRejected,
        _ => rejected
    });

    private static IResult Problem(int status)
    {
        return Problem(status switch
        {
            400 => AdminUserError.InvalidRequest, 401 => AdminUserError.Unauthenticated,
            403 => AdminUserError.Forbidden, 409 => AdminUserError.Conflict, 429 => AdminUserError.RateLimited,
            _ => AdminUserError.Unavailable
        });
    }

    private static IResult Problem(AdminUserError error)
    {
        var problem = AdminUserProblem.Create(error);
        return Results.Json(problem, statusCode: problem.Status, contentType: AdminUserProblem.ContentType);
    }

    internal sealed class CreateIntents(TimeProvider clock)
    {
        internal sealed class Entry(string digest, DateTimeOffset expires)
        {
            internal string Digest { get; } = digest;
            internal DateTimeOffset Expires { get; } = expires;
            internal string? Challenge { get; set; }
            internal object? Proof { get; set; }
        }

        private readonly Dictionary<string, Entry> entries = [];

        internal Entry? Start(string session, string digest, DateTimeOffset expires)
        {
            lock (entries)
            {
                var now = clock.GetUtcNow();
                foreach (var pair in entries.Where(pair => pair.Value.Expires <= now).ToArray())
                    entries.Remove(pair.Key);
                if (entries.Count >= 256 && !entries.ContainsKey(session)) return null;
                return entries[session] = new(digest, expires < now.AddMinutes(5) ? expires : now.AddMinutes(5));
            }
        }

        internal Entry? Find(string session, string digest)
        {
            lock (entries)
            {
                if (entries.GetValueOrDefault(session) is not { } entry) return null;
                if (entry.Expires > clock.GetUtcNow() && entry.Digest == digest) return entry;
                entries.Remove(session);
                return null;
            }
        }

        internal void Cancel(string session, Entry? expected = null)
        {
            lock (entries)
                if (expected is null || ReferenceEquals(entries.GetValueOrDefault(session), expected))
                    entries.Remove(session);
        }

        internal bool SetChallenge(string session, Entry entry, string challenge)
        {
            lock (entries)
            {
                if (!IsCurrent(session, entry)) return false;
                entry.Challenge = challenge;
                return true;
            }
        }

        internal bool SetProof(string session, Entry entry, object proof)
        {
            lock (entries)
            {
                if (!IsCurrent(session, entry) || entry.Proof is not null) return false;
                entry.Proof = proof;
                return true;
            }
        }

        private bool IsCurrent(string session, Entry entry) =>
            ReferenceEquals(entries.GetValueOrDefault(session), entry) && entry.Expires > clock.GetUtcNow();

        internal object? Take(string session, Entry entry)
        {
            lock (entries)
            {
                if (!IsCurrent(session, entry) || entry.Proof is null) return null;
                entries.Remove(session);
                return entry.Proof;
            }
        }
    }
}
