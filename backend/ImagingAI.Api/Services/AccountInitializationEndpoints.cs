using System.Text.Json;
using System.Text.Json.Serialization;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Contracts.AdminUsers;
using Microsoft.AspNetCore.Http.Features;

namespace ImagingAI.Api.Services;

internal static class AccountInitializationEndpoints
{
    internal const string EnableKey = "AdminUsers:EnableInitialization";
    private sealed record Boundary(string Method);

    internal static bool IsAllowed(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<Boundary>() is { } boundary && context.Request.Method == boundary.Method;

    internal static void MapAccountInitialization(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/account-initialization");
        group.MapGet("/csrf", (HttpContext context, AccountInitializationAntiforgery csrf) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { token = csrf.Issue(context) });
        }).WithMetadata(new Boundary("GET"));
        group.MapPost("/challenge", ChallengeAsync).WithMetadata(new Boundary("POST"));
        group.MapPost("/verify", VerifyAsync).WithMetadata(new Boundary("POST"));
        group.MapPost("/complete", CompleteAsync).WithMetadata(new Boundary("POST"));
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record ChallengeRequest(string? Username, string? Email);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record VerifyRequest(string? Code);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record CompleteRequest(string? Password);

    private static async Task<IResult> ChallengeAsync(HttpContext context, AccountInitializationAntiforgery csrf,
        DevelopmentAuthRateLimiter limiter, AccountInitializationService.Flows flows,
        AccountInitializationService.DeliveryQueue queue)
    {
        if (await AllowAsync(context, csrf, limiter, "challenge") is not { } browser)
            return Results.StatusCode(403);
        var request = await ReadAsync<ChallengeRequest>(context);
        var entry = flows.Begin(browser);
        if (entry is not null && request?.Username is { } username &&
            AdminUserContractValidation.IsUsernameValid(username) &&
            request.Email?.Trim() is { } email && AdminUserContractValidation.IsEmailValid(email))
            queue.Enqueue(new(browser, entry, username.ToLowerInvariant(), email, context.Connection.RemoteIpAddress!));
        return Results.StatusCode(202);
    }

    private static async Task<IResult> VerifyAsync(HttpContext context, AccountInitializationAntiforgery csrf,
        DevelopmentAuthRateLimiter limiter, AccountInitializationService service)
    {
        if (await AllowAsync(context, csrf, limiter, "verify") is not { } browser)
            return Results.StatusCode(403);
        var request = await ReadAsync<VerifyRequest>(context);
        var purpose = await service.VerifyAsync(browser, context.Connection.RemoteIpAddress!, request?.Code,
            context.RequestAborted);
        return purpose switch
        {
            "INITIAL_PASSWORD" => Results.NoContent(),
            "EMAIL_REVERIFY" => Results.Ok(new { purpose = "emailReverify" }),
            _ => Results.StatusCode(403)
        };
    }

    private static async Task<IResult> CompleteAsync(HttpContext context, AccountInitializationAntiforgery csrf,
        DevelopmentAuthRateLimiter limiter, AccountInitializationService service)
    {
        if (await AllowAsync(context, csrf, limiter, "complete") is not { } browser)
            return Results.StatusCode(403);
        var request = await ReadAsync<CompleteRequest>(context);
        if (request is null)
            return Results.BadRequest();
        var (status, operation) = await service.CompleteAsync(browser, request.Password, context.RequestAborted);
        if (operation is { } id)
            context.Response.Headers["X-Operation-Id"] = id.ToString();
        return Results.StatusCode(status);
    }

    private static async Task<string?> AllowAsync(HttpContext context, AccountInitializationAntiforgery csrf,
        DevelopmentAuthRateLimiter limiter, string operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        var browser = await csrf.ValidateAsync(context);
        if (browser is null)
            return null;
        return limiter.TryAcquire("init-" + operation, AuthRegistration.SourceKey(context), out _) ? browser : null;
    }

    private static async Task<T?> ReadAsync<T>(HttpContext context) where T : class
    {
        if (!context.Request.HasJsonContentType() || context.Request.ContentLength > 4096) return null;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 4096;
        try { return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted); }
        catch (Exception error) when (error is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }
}
