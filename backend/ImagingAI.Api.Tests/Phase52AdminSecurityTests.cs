using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Controllers;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using static ImagingAI.Api.Auth.AuthRegistration;

internal static class Phase52AdminSecurityTests
{
    internal static async Task Run()
    {
        var stage = "configure isolated HTTPS host";
        var effects = 0;
        try
        {
            await RunCore(value => stage = value, () => effects, () => effects++, expiryOnly: false);
            effects = 0;
            await RunCore(value => stage = value, () => effects, () => effects++, expiryOnly: true);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Phase52 diagnostic: stage={stage}; exception={error.GetType().Name}; " +
                $"inner={error.InnerException?.GetType().Name ?? "none"}; effects={effects}");
            throw;
        }
    }

    private static async Task RunCore(Action<string> setStage, Func<int> effectCount, Action addEffect, bool expiryOnly)
    {
        const string name = "413570438";
        const string password = "isolated test password";
        const string role = "SYSTEM_ADMIN";
        var id = long.Parse(name);
        var hash = new PasswordHasher<object>().HashPassword(new object(), password);
        var credentials = new AuthService.AccountCredentials(id, name, hash, true, role, false, null);
        const string reviewer = "413570359";
        const string dual = "413570452";
        const string medical = "MEDICAL_REVIEWER";
        const string privateMarker = "synthetic-private-store-marker";
        var accounts = new[] { credentials,
            new AuthService.AccountCredentials(long.Parse(reviewer), reviewer, hash, true, medical, false, null),
            new AuthService.AccountCredentials(long.Parse(dual), dual, hash, true, medical, true, role)
        }.ToDictionary(row => row.Username);
        var cookies = new Dictionary<HttpClient, CookieContainer>();
        var clock = new TestClock();
        var sender = new TestOtpSender();
        var active = true;
        var verified = true;
        var unavailable = false;
        var currentRole = role;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(15));
        // Windows Schannel needs the normal transient PFX import to use this test key.
        var pfx = issued.Export(X509ContentType.Pfx);
        using var certificate = new X509Certificate2(pfx);
        CryptographicOperations.ZeroMemory(pfx);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        var mvc = builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);
        mvc.ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new AuthOnly()));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:EnableDevelopmentLogin"] = "true" }).Build();
        builder.Services.AddSingleton(new AuthProtection(new EphemeralDataProtectionProvider()));
        builder.Services.AddSingleton<TimeProvider>(clock);
        Check(AddDevelopmentAuth(mvc, builder.Environment, configuration));
        builder.Services.AddSingleton<IEmailOtpSender>(sender);
        builder.Services.RemoveAll<AuthService>();
        builder.Services.RemoveAll<EmailOtpService>();
        builder.Services.AddScoped(services => new AuthService((username, _) => Task.FromResult(accounts.GetValueOrDefault(username)),
            builder.Environment, services.GetRequiredService<ILogger<AuthService>>(),
            (accountId, _) =>
            {
                if (unavailable) throw new TimeoutException(privateMarker);
                var row = accounts[accountId.ToString()];
                return Task.FromResult<AuthService.AccountRoles?>(new(accountId, row.Username,
                    accountId != id || active, accountId == id ? currentRole : row.PrimaryRoleCode,
                    row.HasSecondaryRole, row.SecondaryRoleCode));
            },
            services.GetRequiredService<AuthSessionStore>()));
        builder.Services.AddSystemAdminAuthorization();
        var aiMock = DevAiParseTests.AddEndpointFixture(builder.Services, long.Parse(reviewer));
        builder.Services.AddSingleton<AdminSessionAntiforgery>();
        builder.Services.AddScoped(services => new EmailOtpService(
            (accountId, _) =>
            {
                var binding = TestOtpSender.Binding(accounts[accountId.ToString()]);
                return Task.FromResult<EmailOtpAccount?>(accountId == id
                    ? binding with { Active = active, PrimaryRole = currentRole, VerifiedAt = verified ? DateTime.UnixEpoch : null }
                    : binding);
            },
            services.GetRequiredService<EmailOtpChallengeStore>(), sender, clock, services.GetRequiredService<EmailOtpOptions>()));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseWhen(context => !context.Request.Path.StartsWithSegments("/phase52-probe"),
            branch => branch.UseApiSecurityBoundary(true));
        app.UseDevelopmentAuthBoundary(true);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapReviewerSecurity();
        app.MapDevAiParse(builder.Environment);
        app.MapGet("/unknown-endpoint", () => { addEffect(); return Results.NoContent(); });
        app.MapGet("/phase52-probe/csrf", (HttpContext context, AdminSessionAntiforgery csrf) =>
            Results.Json(new { token = csrf.Issue(context) })).RequireAuthorization(SystemAdminAuthorization.PolicyName);
        app.MapPost("/phase52-probe/write", async (HttpContext context, AdminSessionAntiforgery csrf) =>
        {
            if (!await csrf.ValidateAsync(context))
                return Results.BadRequest();
            if (!SystemAdminAuthorization.TryGetActor(context.User, out var actor) || actor != (context.User.Identity?.Name == dual ? long.Parse(dual) : id))
                return Results.StatusCode(500);
            addEffect();
            return Results.NoContent();
        }).RequireAuthorization(SystemAdminAuthorization.PolicyName);
        setStage("start isolated HTTPS host");
        await app.StartAsync();

        HttpClient NewClient(bool useCookies = true)
        {
            var handler = new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = useCookies,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                peer is not null && CryptographicOperations.FixedTimeEquals(certificate.RawData, peer.RawData)
            };
            var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
            cookies.Add(client, handler.CookieContainer);
            return client;
        }

        using var first = NewClient();
        using var second = NewClient();

        async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path,
            string? header = null, string? token = null, object? body = null, string? origin = null, string? rawCookie = null)
        {
            using var call = new HttpRequestMessage(method, path);
            if (header is not null)
                call.Headers.Add(header, token);
            if (origin is not null)
                call.Headers.Add("Origin", origin);
            if (rawCookie is not null)
                call.Headers.Add("Cookie", rawCookie);
            call.Headers.Add("X-Actor", "synthetic-forged-actor");
            call.Headers.Add("X-Actor-Id", "999");
            call.Headers.Add("X-Role", "SYSTEM_ADMIN");
            if (body is not null)
                call.Content = JsonContent.Create(body);
            return await client.SendAsync(call);
        }

        async Task Expect(Func<Task<HttpResponseMessage>> response, int expected, [CallerLineNumber] int line = 0)
        {
            var before = effectCount();
            using var result = await response();
            if ((int)result.StatusCode != expected)
            {
                var request = result.RequestMessage;
                Console.Error.WriteLine($"Phase52 assertion: line={line}; method={request?.Method}; " +
                    $"route={request?.RequestUri?.AbsolutePath}; expected={expected}; actual={(int)result.StatusCode}");
                throw new InvalidOperationException("Unexpected HTTP status.");
            }
            var delta = effectCount() - before;
            var path = result.RequestMessage?.RequestUri?.AbsolutePath;
            var expectedDelta = path == "/phase52-probe/write" && expected == 204 ? 1 : 0;
            if (delta != expectedDelta)
                throw new InvalidOperationException("Unexpected request side-effect count.");
            if (expected == 503)
            {
                using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
                var problem = json.RootElement;
                Check(problem.GetProperty("code").GetString() == "account_store_unavailable" &&
                      problem.GetProperty("title").GetString() == "account_store_unavailable" &&
                      problem.GetProperty("status").GetInt32() == 503 && problem.EnumerateObject().Count() == 3 &&
                      !result.Headers.Contains("Set-Cookie"));
            }
            Console.WriteLine($"Phase52 case: line={line}; method={result.RequestMessage?.Method}; " +
                $"route={path}; status={expected}; effects_delta={delta}");
        }

        async Task<string> Token(HttpClient client, string path, string name)
        {
            using var response = await client.GetAsync(path);
            if (!response.IsSuccessStatusCode)
                Console.Error.WriteLine($"Phase52 token assertion: method=GET; route={path}; " +
                    $"expected=2xx; actual={(int)response.StatusCode}");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty(name).GetString()!;
        }

        Task<string> LoginCsrf(HttpClient client) => Token(client, "/api/auth/csrf", "requestToken");
        Task<string> AdminCsrf(HttpClient client) => Token(client, "/phase52-probe/csrf", "token");

        async Task Login(HttpClient client, string username = name, string selectedRole = role)
        {
            await Expect(async () => await Send(client, HttpMethod.Post, "/api/auth/login", CsrfHeaderName,
                await LoginCsrf(client), new { username, password }), 200);
            await Expect(() => client.GetAsync("/phase52-probe/csrf"), 401);
            await Expect(() => Write(client, null, client.BaseAddress!.GetLeftPart(UriPartial.Authority)), 401);
            await Expect(async () => await Send(client, HttpMethod.Post, "/api/auth/otp/verify", CsrfHeaderName,
                await LoginCsrf(client), new { code = sender.Code }), 200);
            if (username == dual)
            {
                await Expect(() => client.GetAsync("/api/auth/me"), 401);
                await Expect(() => client.GetAsync("/phase52-probe/csrf"), 401);
                await Expect(() => Write(client, null, client.BaseAddress!.GetLeftPart(UriPartial.Authority)), 401);
                await Expect(async () => await Send(client, HttpMethod.Post, "/api/auth/select-role", CsrfHeaderName,
                    await LoginCsrf(client), new { roleCode = selectedRole }), 200);
            }
            await Expect(() => client.GetAsync("/api/auth/me"), 200);
            Check(await Token(client, "/api/auth/me", "activeRoleCode") == selectedRole);
        }

        var sameOrigin = first.BaseAddress!.GetLeftPart(UriPartial.Authority);
        const string aiRoute = "/api/dev/ai-parse/52";
        Task<HttpResponseMessage> ParseAi(HttpClient client, string? csrf = null, string? origin = null,
            string path = aiRoute, object? body = null) =>
            Send(client, HttpMethod.Post, path, csrf is null ? null : ReviewerSessionAntiforgery.HeaderName, csrf,
                body ?? new { confirmSyntheticCase = true }, origin);
        Task<HttpResponseMessage> Write(HttpClient client, string? token, string? origin, string? rawCookie = null) =>
            Send(client, HttpMethod.Post, "/phase52-probe/write",
                token is null ? null : AdminSessionAntiforgery.HeaderName, token, origin: origin, rawCookie: rawCookie);

        string SessionCookie(HttpClient client) =>
            CookieName + "=" + cookies[client].GetCookies(client.BaseAddress!)[CookieName]!.Value;

        using var replay = NewClient(useCookies: false);
        if (expiryOnly)
        {
            setStage("isolated session expiry and explicit cookie replay");
            await Login(first);
            _ = await AdminCsrf(first);
            var oldCookie = SessionCookie(first);
            clock.Advance(AuthSessionStore.SessionLifetime + TimeSpan.FromSeconds(1));
            Console.WriteLine($"Phase52 isolation: expired session replay at {clock.GetUtcNow():O}");
            await Expect(() => Write(replay, null, sameOrigin, oldCookie), 401);
            await app.StopAsync();
            return;
        }

        setStage("anonymous and default-deny routes");
        await Expect(() => Write(first, null, sameOrigin), 401);
        await Expect(() => ParseAi(first), 401);
        await Expect(() => first.GetAsync(aiRoute), 404);
        Check(aiMock.Calls == 0);
        await Expect(() => first.GetAsync("/unknown-endpoint"), 404);
        await Expect(() => first.GetAsync("/api/auth/login"), 404);
        await Expect(() => first.GetAsync("/api/health"), 404);
        await Expect(() => first.GetAsync("/api/database-test"), 404);
        await Expect(() => first.GetAsync("/swagger/v1/swagger.json"), 404);
        await Expect(() => first.GetAsync("/api/admin/users"), 404);
        setStage("first administrator login and verified management token");
        var anonymousToken = await LoginCsrf(first);
        await Login(first);
        await Expect(() => ParseAi(first), 403);
        Check(aiMock.Calls == 0);
        var firstToken = await AdminCsrf(first);
        setStage("invalid management CSRF and zero side effects");
        await Expect(() => Write(first, null, sameOrigin), 400);
        await Expect(() => Write(first, "invalid", sameOrigin), 400);
        await Expect(() => Write(first, firstToken, null), 400);
        await Expect(() => Write(first, firstToken, "https://example.invalid"), 400);
        await Expect(() => Write(first, anonymousToken, sameOrigin), 400);
        if (effectCount() != 0) throw new InvalidOperationException("A rejected endpoint executed.");
        setStage("valid management CSRF");
        await Expect(() => Write(first, firstToken, sameOrigin), 204);
        setStage("second administrator session and cross-session CSRF");
        await Login(second);
        _ = await AdminCsrf(second);
        await Expect(() => Write(second, firstToken, sameOrigin), 400);
        setStage("identity dependency unavailable");
        unavailable = true;
        await Expect(() => Write(first, firstToken, sameOrigin), 503);
        unavailable = false;
        setStage("disabled account");
        active = false;
        await Expect(() => Write(first, firstToken, sameOrigin), 401);
        setStage("renewed administrator session and old CSRF");
        active = true;
        await Login(first);
        var renewed = await AdminCsrf(first);
        await Expect(() => Write(first, firstToken, sameOrigin), 400);
        setStage("Email verification revoked");
        verified = false;
        await Expect(() => Write(first, renewed, sameOrigin), 401);
        setStage("renewed administrator session before role change");
        verified = true;
        var sendCount = sender.Count;
        await Expect(async () => await Send(first, HttpMethod.Post, "/api/auth/login", CsrfHeaderName,
            await LoginCsrf(first), new { username = name, password }), 429);
        Check(sender.Count == sendCount && cookies[first].GetCookies(first.BaseAddress!)[OtpCookieName] is null);
        Console.WriteLine($"Phase52 timing: before={clock.GetUtcNow():O}; account window=15m; second session lifetime=30m");
        clock.Advance(TimeSpan.FromMinutes(16));
        Console.WriteLine($"Phase52 timing: after={clock.GetUtcNow():O}");
        await Expect(() => second.GetAsync("/api/auth/me"), 200);
        await Login(first);
        renewed = await AdminCsrf(first);
        setStage("role change revokes existing administrator session");
        currentRole = "MEDICAL_REVIEWER";
        await Expect(() => Write(first, renewed, sameOrigin), 401);
        currentRole = role;
        setStage("logout revokes the second session");
        await Expect(() => second.GetAsync("/api/auth/me"), 200);
        var revokedCookie = SessionCookie(second);
        await Expect(async () => await Send(second, HttpMethod.Post, "/api/auth/logout", CsrfHeaderName,
            await LoginCsrf(second)), 204);
        await Expect(() => Write(second, firstToken, sameOrigin), 401);
        if (effectCount() != 1) throw new InvalidOperationException("Unexpected write count.");
        await Expect(() => Write(replay, null, sameOrigin, revokedCookie), 401);
        using var reviewerClient = NewClient();
        using var dualReviewer = NewClient();
        using var dualAdmin = NewClient();
        setStage("authenticated single-role reviewer rejects forged admin headers");
        await Login(reviewerClient, reviewer, medical);
        await Expect(() => Write(reviewerClient, null, sameOrigin), 403);
        setStage("Development AI endpoint uses the reviewer session, CSRF and owner scope");
        var reviewerCsrf = await Token(reviewerClient, "/api/reviewer/csrf", "requestToken");
        await Expect(() => ParseAi(reviewerClient, origin: sameOrigin), 403);
        await Expect(() => ParseAi(reviewerClient, reviewerCsrf, "https://example.invalid"), 403);
        await Expect(() => ParseAi(reviewerClient, reviewerCsrf, sameOrigin, "/api/dev/ai-parse/53"), 404);
        await Expect(() => ParseAi(reviewerClient, reviewerCsrf, sameOrigin,
            body: new { confirmSyntheticCase = false }), 409);
        await Expect(() => ParseAi(reviewerClient, reviewerCsrf, sameOrigin,
            body: new { confirmSyntheticCase = true, text = "caller supplied text" }), 400);
        Check(aiMock.Calls == 0);
        using (var response = await ParseAi(reviewerClient, reviewerCsrf, sameOrigin))
        {
            Check(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true);
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check(result.RootElement.GetProperty("succeeded").GetBoolean() &&
                result.RootElement.GetProperty("result").GetProperty("requires_human_review").GetBoolean() &&
                result.RootElement.GetProperty("candidate").GetProperty("observations").GetArrayLength() == 1);
        }
        Check(aiMock.Calls == 1);
        setStage("authenticated dual-role reviewer rejects forged admin headers");
        await Login(dualReviewer, dual, medical);
        await Expect(() => Write(dualReviewer, null, sameOrigin), 403);
        setStage("dual-role administrator uses trusted actor and valid CSRF");
        await Login(dualAdmin, dual, role);
        var dualToken = await AdminCsrf(dualAdmin);
        await Expect(() => Write(dualAdmin, dualToken, sameOrigin), 204);
        Check(effectCount() == 2);
        setStage("stop isolated HTTPS host");
        await app.StopAsync();
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Unable to configure the isolated auth host.");
    }

    private sealed class TestClock : TimeProvider
    {
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => start.AddTicks(GetTimestamp());
        internal void Advance(TimeSpan interval) => Interlocked.Add(ref ticks, interval.Ticks);
    }

    private sealed class AuthOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(c => c.AsType() != typeof(AuthController)).ToArray())
                feature.Controllers.Remove(controller);
        }
    }

}
