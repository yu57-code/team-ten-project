using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using ImagingAI.Api.Controllers;
using ImagingAI.Api.Data;
using ImagingAI.Api.Services;
using Microsoft.EntityFrameworkCore;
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


internal static class AdminUserReadEndpointTests
{
    private const string Users = "/api/admin/users";
    private const string Roles = "/api/admin/roles";
    private const string SyntheticFailure = "synthetic exception SELECT private_fixture";

    internal static void Register(Action<string, Func<Task>> register)
    {
        register("Phase845_strong_etag_representation_and_key", TestEntityTag);
        register("Phase845_isolated_admin_get_contract", () => RunHost(enableAdminReads: true));
        register("Phase845_default_api_boundary_denies_admin_gets", () => RunHost(enableAdminReads: false));
        register("Phase8410_configured_etag_restart_and_invalid_settings", ConfiguredKey);
        register("Phase87_write_endpoints_csrf_intent_and_route_boundaries",
            () => RunHost(enableAdminReads: true, enableAdminWrites: true));
    }

    private static async Task RunHost(bool enableAdminReads, IConfiguration? keyConfig = null,
        Action<string>? captureRestartTag = null, bool enableAdminWrites = false)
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
        var clock = new TestClock();
        var sender = new TestOtpSender();
        var active = true;
        var verified = true;
        var cookies = new Dictionary<HttpClient, CookieContainer>();
        var assertions = 0;
        var unavailable = false;
        var currentRole = role;
        var reviewerVersion = 1L;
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
        var logScan = new SafetyLogScan();
        builder.Logging.AddProvider(logScan);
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
        builder.Services.AddSingleton<AdminSessionAntiforgery>();
        builder.Services.AddMedicalReviewerAuthorization();
        builder.Services.AddSingleton<ReviewerSessionAntiforgery>();
        builder.Services.AddScoped<UploadCsrfFilter>();
        builder.Services.AddScoped<ReviewerCaseScope>();
        builder.Services.AddScoped<ReviewerStructuredOutputService>();
        builder.Services.AddScoped<ReviewerActivityService>();
        builder.Services.AddScoped<DashboardService>();
        builder.Services.AddScoped<ReviewerAiProgress>();
        builder.Services.AddScoped<ExceptionService>();
        builder.Services.AddScoped<ReviewService>();
        builder.Services.AddScoped<OcrReviewService>();
        builder.Services.AddScoped<MrnEvidenceService>();
        builder.Services.AddScoped<IMrnCorrectionAccess>(services => services.GetRequiredService<MrnEvidenceService>());
        builder.Services.AddScoped<IMrnCorrectionRepository, NpgsqlMrnCorrectionRepository>();
        builder.Services.AddScoped<IProtectedMrnCorrectionStore, ProtectedMrnCorrectionStore>();
        builder.Services.AddScoped<MrnCorrectionService>();
        builder.Services.AddScoped<IMrnWorkflowRepository, MrnWorkflowRepository>();
        builder.Services.AddScoped<MrnSourceCheckpoint>();
        builder.Services.AddScoped<MrnRevalidationService>();
        builder.Services.AddScoped<ProtectedFormalMrnWorkStore>();
        builder.Services.AddScoped<FormalMrnWorkJournal>();
        builder.Services.AddDbContext<ImagingAiDbContext>(options =>
            options.UseNpgsql("Host=127.0.0.1;Port=1;Database=disabled;Username=disabled;Timeout=1"));
        if (enableAdminWrites)
        {
            builder.Configuration["AdminUsers:EnableLifecycle"] = "true";
            builder.Services.AddSingleton<AdminUserWriteEndpoints.CreateIntents>();
            builder.Services.AddScoped<AdminUserStepUpStore>();
            builder.Services.AddScoped<AdminUserCreateService>();
            builder.Services.AddScoped<AdminUserWriteService>();
            builder.Services.AddSingleton<AccountInitializationAntiforgery>();
            builder.Services.AddSingleton<AccountInitializationService.Flows>();
            builder.Services.AddSingleton<AccountInitializationService.DeliveryQueue>();
            builder.Services.AddScoped<AccountInitializationService>();
        }
        builder.Services.AddScoped(services => new EmailOtpService(
            (accountId, _) =>
            {
                var binding = TestOtpSender.Binding(accounts[accountId.ToString()]);
                return Task.FromResult<EmailOtpAccount?>(accountId == id
                    ? binding with { Active = active, PrimaryRole = currentRole, VerifiedAt = verified ? DateTime.UnixEpoch : null }
                    : accountId == long.Parse(reviewer) ? binding with { AuthVersion = reviewerVersion } : binding);
            },
            services.GetRequiredService<EmailOtpChallengeStore>(), sender, clock, services.GetRequiredService<EmailOtpOptions>()));

        var store = new TestReadStore();
        builder.Services.AddSingleton<IAdminUserReadStore>(store);
        if (keyConfig is null)
            builder.Services.AddSingleton<AdminUserEntityTag>();
        else
            builder.Services.AddSingleton(_ => AdminUserEntityTag.FromConfiguration(keyConfig)
                ?? throw new InvalidOperationException("Configured test key was rejected"));
        if (enableAdminReads)
        {
            var existing = builder.Services.Last(s => s.ServiceType == typeof(IAuthorizationMiddlewareResultHandler));
            builder.Services.RemoveAll<IAuthorizationMiddlewareResultHandler>();
            builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler>(services =>
                new AdminUserReadEndpoints.ReadAuthorizationResultHandler(
                    (IAuthorizationMiddlewareResultHandler)ActivatorUtilities.CreateInstance(services, existing.ImplementationType!)));
        }

        await using var app = builder.Build();
        app.UseRouting();
        const string reviewerProbe = "/__test/reviewer-csrf";
        app.UseWhen(context => context.Request.Path != reviewerProbe, branch => branch.UseApiSecurityBoundary(true));
        app.UseDevelopmentAuthBoundary(true);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapReviewerSecurity();
        app.MapReviewerStructuredOutputs();
        app.MapReviewerActivity();
        app.MapPost(reviewerProbe, async (HttpContext context, ReviewerSessionAntiforgery csrf) =>
                await csrf.ValidateAsync(context) ? Results.NoContent() : Results.StatusCode(403))
            .RequireAuthorization(MedicalReviewerAuthorization.PolicyName);
        if (enableAdminReads)
            app.MapAdminUserReads();
        if (enableAdminWrites)
        {
            app.MapAdminUserWrites();
            app.MapAccountInitialization();
        }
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

        async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path,
            string? header = null, string? token = null, object? body = null, string? origin = null,
            string? rawCookie = null, string? host = null, string? ifMatch = null)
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
            call.Headers.Add("X-UserId", "999");
            call.Headers.Add("Authorization", "Bearer injected-input");
            call.Headers.Add("X-Forwarded-For", "127.0.0.1");
            call.Headers.Add("X-Forwarded-Proto", "https");
            call.Headers.Add("X-Forwarded-Host", "localhost");
            if (host is not null)
                call.Headers.Host = host;
            if (ifMatch is not null)
                call.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            if (body is not null)
                call.Content = JsonContent.Create(body);
            return await client.SendAsync(call);
        }


        async Task<byte[]> Expect(Func<Task<HttpResponseMessage>> pending, int status, int delta,
            bool etag = false, bool boundary = false, [CallerLineNumber] int line = 0)
        {
            var before = store.Calls;
            using var response = await pending();
            Check((int)response.StatusCode == status, $"HTTP line {line}: actual {(int)response.StatusCode}, expected {status}");
            Check(store.Calls - before == delta, $"Store count mismatch at line {line}");
            Check(response.Headers.CacheControl?.NoStore == true, $"no-store missing at line {line}");
            Check((response.Headers.ETag is not null) == etag, $"ETag presence mismatch at line {line}");
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Check(response.Headers.Location is null, $"Unexpected redirect at line {line}");
            var raw = System.Text.Encoding.UTF8.GetString(bytes) + response.Headers + response.Content.Headers;
            Check(!new[] { SyntheticFailure, "private_fixture", "StackTrace", "passwordHash", "authVersion",
                "smtpPassword", "sessionToken", "@example.", "injected-input", password, hash }.Any(value =>
                raw.Contains(value, StringComparison.OrdinalIgnoreCase)), $"Unsafe response at line {line}");
            using var parsed = JsonDocument.Parse(bytes);
            if (status != 200)
            {
                Check(response.Content.Headers.ContentType?.MediaType == AdminUserProblem.ContentType &&
                    parsed.RootElement.GetProperty("status").GetInt32() == status, $"Invalid problem at line {line}");
                if (!boundary)
                {
                    Check(parsed.RootElement.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(
                        new[] { "code", "status", "title", "traceId", "type" }), $"Invalid problem fields at line {line}");
                }
            }
            if (etag)
            {
                var tag = response.Headers.ETag!;
                var signer = app.Services.GetRequiredService<AdminUserEntityTag>();
                Check(!tag.IsWeak && tag.Tag == signer.Create(store.Detail.User.UserId, store.Detail.AuthVersion, bytes),
                    "ETag does not sign the actual response bytes");
            }
            assertions++;
            return bytes;
        }

        async Task Matrix(HttpClient client, int status, int delta, string? rawCookie = null,
            string? host = null, string listQuery = "", [CallerLineNumber] int line = 0)
        {
            foreach (var path in new[] { Users, Users + "/27", Roles })
                await Expect(() => Send(client, HttpMethod.Get, path == Users ? path + listQuery : path,
                    rawCookie: rawCookie, host: host), status, delta, etag: status == 200 && path == Users + "/27",
                    boundary: host is not null || !enableAdminReads, line: line);
        }

        string SessionCookie(HttpClient client) =>
            cookies[client].GetCookies(client.BaseAddress!)[CookieName]!.Value;

        async Task<string> Csrf(HttpClient client)
        {
            using var response = await client.GetAsync("/api/auth/csrf");
            Check(response.IsSuccessStatusCode, "Auth CSRF token unavailable");
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            return json.RootElement.GetProperty("requestToken").GetString()!;
        }

        async Task AuthPost(HttpClient client, string path, object body)
        {
            using var response = await Send(client, HttpMethod.Post, "/api/auth/" + path,
                CsrfHeaderName, await Csrf(client), body);
            Check(response.StatusCode == HttpStatusCode.OK, $"Auth operation {path}: status {(int)response.StatusCode}");
        }

        Task Password(HttpClient client, string username) => AuthPost(client, "login", new { username, password });
        Task Otp(HttpClient client) => AuthPost(client, "otp/verify", new { code = sender.Code });
        Task SelectRole(HttpClient client, string roleCode) => AuthPost(client, "select-role", new { roleCode });

        using var admin = NewClient();
        await Password(admin, name);
        if (enableAdminWrites)
        {
            async Task Status(Func<Task<HttpResponseMessage>> send, int expected, [CallerLineNumber] int line = 0)
            {
                using var response = await send();
                Check((int)response.StatusCode == expected,
                    $"Expected {expected}, got {(int)response.StatusCode} at line {line}");
                assertions++;
            }
            const string begin = Users + "/create-step-up";
            const string verify = begin + "/verify";
            using var anonymousWriter = NewClient();
            await Status(() => Send(anonymousWriter, HttpMethod.Get, "/api/admin/csrf"), 401);
            await Otp(admin);
            using var csrfResponse = await Send(admin, HttpMethod.Get, "/api/admin/csrf");
            Check((int)csrfResponse.StatusCode == 200 && csrfResponse.Headers.CacheControl?.NoStore == true);
            using var csrfJson = await JsonDocument.ParseAsync(await csrfResponse.Content.ReadAsStreamAsync());
            var csrfToken = csrfJson.RootElement.GetProperty("token").GetString()!;
            var origin = admin.BaseAddress!.GetLeftPart(UriPartial.Authority);
            Task<HttpResponseMessage> Write(HttpMethod method, string path, object body, string? source = null) =>
                Send(admin, method, path, AdminSessionAntiforgery.HeaderName, csrfToken, body, source ?? origin);
            var user = new CreateAdminUserRequest("Review.Test", null, "MEDICAL_REVIEWER", null, "review@example.invalid");
            var changed = user with { Email = "changed@example.invalid" };
            await Status(() => Send(admin, HttpMethod.Post, begin, body: new { user, password }, origin: origin), 403);
            await Status(() => Write(HttpMethod.Post, begin, new { user, password }, "https://localhost:1"), 403);
            await Status(() => Write(HttpMethod.Post, begin, new { user = user with { PrimaryRoleCode = role }, password }), 403);
            await Status(() => Write(HttpMethod.Post, begin, new { user = user with { SecondaryRoleCode = role }, password }), 403);
            await Status(() => Write(HttpMethod.Post, Users, user), 403);
            await Status(() => Write(HttpMethod.Put, Users + "/27", new { displayName = "Test" }), 428);
            await Status(() => Write(HttpMethod.Patch, Users + "/27", user), 404);
            await Status(() => Write(HttpMethod.Post, begin, new { user, password }), 204);
            await Status(() => Write(HttpMethod.Post, verify, new { user, code = sender.Code }), 204);
            await Status(() => Write(HttpMethod.Post, begin, new { cancel = true }), 204);
            await Status(() => Write(HttpMethod.Post, Users, user), 403);
            await Status(() => Write(HttpMethod.Post, begin, new { user, password }), 204);
            await Status(() => Write(HttpMethod.Post, verify, new { user, code = sender.Code }), 204);
            await Status(() => Write(HttpMethod.Post, Users, changed), 403);
            await Status(() => Write(HttpMethod.Post, Users, user), 403);
            const string init = "/api/account-initialization";
            using var guest = NewClient();
            using var guestCsrf = await Send(guest, HttpMethod.Get, init + "/csrf");
            Check((int)guestCsrf.StatusCode == 200 && guestCsrf.Headers.CacheControl?.NoStore == true);
            using var guestJson = await JsonDocument.ParseAsync(await guestCsrf.Content.ReadAsStreamAsync());
            var guestToken = guestJson.RootElement.GetProperty("token").GetString()!;
            Task<HttpResponseMessage> InitPost(string path, object body, string source, string token) =>
                Send(guest, HttpMethod.Post, init + path, "X-INITIALIZATION-CSRF-TOKEN", token, body, source);
            await Status(() => InitPost("/challenge", new { username = "fixture", email = "invalid" }, origin, guestToken), 202);
            await Status(() => InitPost("/challenge", new { username = "fixture", email = "fixture@example.invalid" }, origin, guestToken), 202);
            await Status(() => InitPost("/challenge", new { }, "https://localhost:1", guestToken), 403);
            await Status(() => InitPost("/challenge", new { }, origin, csrfToken), 403);
            await Status(() => InitPost("/verify", new { code = "123456" }, origin, guestToken), 403);
            await Status(() => InitPost("/complete", new { password = "synthetic acceptable password" }, origin, guestToken), 403);
            await Status(() => Send(guest, HttpMethod.Get, Users), 401);
            await Status(() => Send(guest, HttpMethod.Get, init + "/verify"), 404);
            var securityPath = Users + "/27/security";
            var stepPath = Users + "/27/step-up";
            var change = new { operation = "USER_ACTIVE", isActive = false };
            await Status(() => Send(anonymousWriter, HttpMethod.Put, securityPath, body: change, origin: origin), 401);
            await Status(() => Write(HttpMethod.Post, stepPath, new { cancel = true }, "https://localhost:1"), 403);
            await Status(() => Write(HttpMethod.Post, stepPath, new { cancel = true }), 204);
            await Status(() => Write(HttpMethod.Post, stepPath, new { change, password }), 400);
            await Status(() => Write(HttpMethod.Put, securityPath, change), 428);
            await Status(() => Write(HttpMethod.Patch, securityPath, change), 404);
            await Status(() => Write(HttpMethod.Post, Users + "/0/step-up", new { cancel = true }), 404);
            Task<HttpResponseMessage> SecurityStep(string tag, object body) =>
                Send(admin, HttpMethod.Post, stepPath, AdminSessionAntiforgery.HeaderName, csrfToken, body,
                    origin, ifMatch: tag);
            clock.Advance(TimeSpan.FromMinutes(16));
            await Status(() => SecurityStep("\"test-tag\"", new { change, password }), 204);
            await Status(() => SecurityStep("\"other-tag\"", new { change, code = sender.Code }), 403);
            // A changed ETag invalidates the stored intent. Start a new challenge to verify the bound path.
            await Status(() => SecurityStep("\"test-tag\"", new { change, password }), 204);
            await Status(() => SecurityStep("\"test-tag\"", new { change, code = sender.Code }), 204);
            await Status(() => Write(HttpMethod.Post, stepPath, new { cancel = true }), 204);
            builder.Configuration["AdminUsers:EnableAdministratorChanges"] = "true";
            var dualRole = user with { SecondaryRoleCode = role };
            await Status(() => Write(HttpMethod.Post, begin, new { user = dualRole, password }), 204);
            await Status(() => Write(HttpMethod.Post, verify, new { user = dualRole, code = sender.Code }), 204);
            await Status(() => Write(HttpMethod.Post, begin, new { cancel = true }), 204);
            Console.WriteLine($"Phase87 write boundary: {assertions} HTTP assertions");
            return;
        }
        if (captureRestartTag is not null)
        {
            await Otp(admin);
            using var response = await Send(admin, HttpMethod.Get, Users + "/27");
            var tag = response.Headers.ETag;
            Check(response.StatusCode == HttpStatusCode.OK && tag is { IsWeak: false } &&
                response.Headers.CacheControl?.NoStore == true, "Restart fixture detail response rejected");
            captureRestartTag(tag!.Tag);
            return;
        }
        if (!enableAdminReads)
        {
            await Otp(admin);
            await Matrix(admin, 404, 0);
            Console.WriteLine($"Phase846 default boundary: {assertions} HTTP assertions");
            return;
        }
        await Matrix(admin, 401, 0);
        await Otp(admin);

        using var anonymous = NewClient();
        await Matrix(anonymous, 401, 0, listQuery: "?actor=999&roleCode=SYSTEM_ADMIN");
        using var forged = NewClient(useCookies: false);
        await Matrix(forged, 401, 0, rawCookie: CookieName + "=fixture-invalid");

        var list = await Expect(() => Send(admin, HttpMethod.Get,
            Users + "?search=%E4%B8%AD%25_&page=2&pageSize=3&roleCode=SYSTEM_ADMIN&isActive=false"), 200, 1);
        using (var json = JsonDocument.Parse(list))
        {
            Check(json.RootElement.GetProperty("totalCount").GetInt64() == 7, "List response contract mismatch");
            CheckFields(json.RootElement, "items page pageSize totalCount");
            var items = json.RootElement.GetProperty("items");
            var states = new[] { "unbound", "pendingVerification", "verified" };
            for (var i = 0; i < states.Length; i++)
            {
                CheckFields(items[i], "userId username displayName isActive primaryRole secondaryRole email lastLoginAt");
                var email = items[i].GetProperty("email");
                CheckFields(email, "state maskedAddress verifiedAt");
                Check(email.GetProperty("state").GetString() == states[i] &&
                    email.GetProperty("maskedAddress").GetString() == (i == 0 ? null : "***@***") &&
                    (email.GetProperty("verifiedAt").ValueKind == JsonValueKind.Null) == (i != 2),
                    "Unexpected email state or mask");
            }
        }
        Check(store.LastQuery == new AdminUserListQuery("中%_", role, false, 2, 3), "Query parameter contract mismatch");
        var detail = await Expect(() => Send(admin, HttpMethod.Get, Users + "/27"), 200, 1, etag: true);
        var repeated = await Expect(() => Send(admin, HttpMethod.Get, Users + "/27"), 200, 1, etag: true);
        Check(detail.SequenceEqual(repeated), "Repeated detail bytes changed");
        using (var json = JsonDocument.Parse(detail))
        {
            CheckFields(json.RootElement, "userId username displayName isActive primaryRole secondaryRole email lastLoginAt developmentAdmitted passwordInitialized isProtectedServiceAccount");
            Check(json.RootElement.GetProperty("email").GetProperty("maskedAddress").GetString() == "***@***",
                "Detail email is not masked");
        }
        var roleBody = await Expect(() => Send(admin, HttpMethod.Get, Roles), 200, 1);
        using (var json = JsonDocument.Parse(roleBody))
        {
            CheckFields(json.RootElement, "items");
            foreach (var row in json.RootElement.GetProperty("items").EnumerateArray())
                CheckFields(row, "code displayName");
            Check(json.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("code").GetString())
                .SequenceEqual(new[] { medical, role }), "Roles response contract mismatch");
        }

        await Expect(() => Send(admin, HttpMethod.Get, Users + "/999"), 404, 1);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "/0"), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "/injected-input"), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "?page=0"), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "?isActive=injected-input"), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "?roleCode=injected-input"), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "?page=1&page=2"), 400, 0);
        foreach (var query in new[] { "?page=2147483648", "?page=2147483647&pageSize=100",
                     "?pageSize=101", "?pageSize=0", "?search=%00", "?search=" + new string('x', 101) })
            await Expect(() => Send(admin, HttpMethod.Get, Users + query), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "/9223372036854775808"), 400, 0);
        await Expect(() => Send(admin, HttpMethod.Get, Users + "?actor=injected-input&unknown=injected-input&search=%21"), 200, 1);
        Check(store.LastQuery == new AdminUserListQuery(Search: "!"), "Unknown query keys changed the search");
        await Matrix(admin, 404, 0, host: "fixture.invalid");

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            await Expect(() => Send(admin, method, Users + "/27"), 404, 0, boundary: true);

        store.Fail = true;
        await Matrix(admin, 503, 1);
        store.Fail = false;
        unavailable = true;
        await Matrix(admin, 503, 0);
        unavailable = false;

        using var reviewerClient = NewClient();
        await Password(reviewerClient, reviewer);
        await Otp(reviewerClient);
        await Matrix(reviewerClient, 403, 0, listQuery: "?roleCode=SYSTEM_ADMIN");

        using var dualReviewer = NewClient();
        await Password(dualReviewer, dual);
        await Otp(dualReviewer);
        await Matrix(dualReviewer, 401, 0);
        await SelectRole(dualReviewer, medical);
        await Matrix(dualReviewer, 403, 0);

        using var dualAdmin = NewClient();
        await Password(dualAdmin, dual);
        await Otp(dualAdmin);
        await SelectRole(dualAdmin, role);
        await Matrix(dualAdmin, 200, 1);

        const string reviewerCsrf = "/api/reviewer/csrf";
        await Expect(() => Send(forged, HttpMethod.Get, reviewerCsrf), 401, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Get, reviewerCsrf), 403, 0, boundary: true);
        await Expect(() => Send(dualReviewer, HttpMethod.Get, reviewerCsrf), 200, 0);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, reviewerCsrf), 404, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/reviewer/cases"), 404, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, reviewerCsrf, origin: "https://other.example"), 403, 0,
            boundary: true);
        var payload = await Expect(() => Send(reviewerClient, HttpMethod.Get, reviewerCsrf), 200, 0);
        using var reviewerJson = JsonDocument.Parse(payload);
        var reviewerToken = reviewerJson.RootElement.GetProperty("requestToken").GetString()!;
        var ownOrigin = reviewerClient.BaseAddress!.GetLeftPart(UriPartial.Authority);
        async Task UploadBoundary(HttpClient client, int status, string? token, string origin)
        {
            using var malformed = new StringContent("", System.Text.Encoding.UTF8, "multipart/form-data");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = malformed };
            request.Headers.Add("Origin", origin);
            if (token is not null) request.Headers.Add(ReviewerSessionAntiforgery.HeaderName, token);
            using var response = await client.SendAsync(request);
            Check((int)response.StatusCode == status, $"Upload boundary expected {status}, actual {(int)response.StatusCode}");
        }
        await UploadBoundary(forged, 401, null, ownOrigin);
        await UploadBoundary(dualAdmin, 403, null, ownOrigin);
        await UploadBoundary(reviewerClient, 403, null, ownOrigin);
        await UploadBoundary(reviewerClient, 403, "invalid", ownOrigin);
        await UploadBoundary(reviewerClient, 403, reviewerToken, "https://other.example");
        await UploadBoundary(reviewerClient, 400, reviewerToken, ownOrigin);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/upload"), 404, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Get, "/api/reviewer/uploads/1/status"), 403, 0, boundary: true);
        await Expect(() => Send(forged, HttpMethod.Get, "/api/reviewer/uploads/report-types"), 401, 0, boundary: true);
        foreach (var (client, token, source, expected) in new[]
        {
            (reviewerClient, reviewerToken, ownOrigin, 204),
            (reviewerClient, (string?)null, ownOrigin, 403),
            (reviewerClient, "invalid", ownOrigin, 403),
            (reviewerClient, reviewerToken, "https://other.example", 403),
            (dualReviewer, reviewerToken, ownOrigin, 403)
        })
        {
            using var result = await Send(client, HttpMethod.Post, reviewerProbe,
                token is null ? null : ReviewerSessionAntiforgery.HeaderName, token, origin: source);
            Check((int)result.StatusCode == expected, "Reviewer CSRF probe status mismatch");
        }
        using var secondReviewer = NewClient();
        await Password(secondReviewer, reviewer);
        await Otp(secondReviewer);
        var firstCsrfCookie = cookies[reviewerClient].GetCookies(reviewerClient.BaseAddress!)
            [ReviewerSessionAntiforgery.CookieName]!.Value;
        using (var replay = await Send(forged, HttpMethod.Post, reviewerProbe,
                   ReviewerSessionAntiforgery.HeaderName, reviewerToken, origin: ownOrigin,
                   rawCookie: $"{CookieName}={SessionCookie(secondReviewer)}; {ReviewerSessionAntiforgery.CookieName}={firstCsrfCookie}"))
            Check((int)replay.StatusCode == 403, "Reviewer CSRF cookie and token were accepted in another session");
        var ticketFormat = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(Scheme).TicketDataFormat;
        var adminContext = new DefaultHttpContext { User = ticketFormat.Unprotect(SessionCookie(admin))!.Principal };
        adminContext.Request.Scheme = "https";
        adminContext.Request.Host = new HostString(reviewerClient.BaseAddress!.Authority);
        adminContext.Connection.LocalIpAddress = IPAddress.Loopback;
        adminContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        var adminToken = app.Services.GetRequiredService<AdminSessionAntiforgery>().Issue(adminContext);
        var adminCookie = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(
            adminContext.Response.Headers.SetCookie.Single()!).Value;
        using (var wrongPurpose = await Send(forged, HttpMethod.Post, reviewerProbe,
                   ReviewerSessionAntiforgery.HeaderName, adminToken, origin: ownOrigin,
                   rawCookie: $"{CookieName}={SessionCookie(reviewerClient)}; {ReviewerSessionAntiforgery.CookieName}={adminCookie}"))
            Check((int)wrongPurpose.StatusCode == 403, "An admin antiforgery cookie and token were accepted");
        var reviewerTicket = ticketFormat.Unprotect(SessionCookie(reviewerClient));
        var reviewerActor = MedicalReviewerAuthorization.GetActor(reviewerTicket!.Principal)!;
        await Expect(() => Send(forged, HttpMethod.Get, "/api/exceptions"), 401, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Get, "/api/exceptions/summary"), 403, 0, boundary: true);
        foreach (var suffix in new[] { "original-file", "evidence" })
        {
            await Expect(() => Send(forged, HttpMethod.Get, "/api/exceptions/1/" + suffix), 401, 0, boundary: true);
            await Expect(() => Send(dualAdmin, HttpMethod.Get, "/api/exceptions/1/" + suffix), 403, 0, boundary: true);
            await Expect(() => Send(dualReviewer, HttpMethod.Post, "/api/exceptions/1/" + suffix), 404, 0, boundary: true);
            using var response = await Send(dualReviewer, HttpMethod.Get, "/api/exceptions/1/" + suffix);
            Check((int)response.StatusCode == 503 && response.Headers.CacheControl?.NoStore == true,
                "Unavailable evidence store must not transmit material");
        }
        const string closurePath = "/api/exceptions/1/unresolvable";
        foreach (var path in new[] { "/api/ocr/reviews/pending-ids", "/api/ocr/reviews/pending-summaries",
                     "/api/ocr/reviews/1/pages/1/image", "/api/ocr/reviews/1" })
        {
            await Expect(() => Send(forged, HttpMethod.Get, path), 401, 0, boundary: true);
            await Expect(() => Send(dualAdmin, HttpMethod.Get, path), 403, 0, boundary: true);
            await Expect(() => Send(reviewerClient, HttpMethod.Post, path, body: new { }), 404, 0, boundary: true);
        }
        foreach (var path in new[] { "/api/ocr/reviews/1/fhir", "/api/ocr/reviews/completed" })
            await Expect(() => Send(reviewerClient, HttpMethod.Get, path), 404, 0, boundary: true);
        foreach (var path in new[] { "/api/reviewer/structured-outputs",
            "/api/reviewer/structured-outputs/1", "/api/reviewer/structured-outputs/1/versions/1/fhir" })
        {
            await Expect(() => Send(forged, HttpMethod.Get, path), 401, 0, boundary: true);
            await Expect(() => Send(dualAdmin, HttpMethod.Get, path), 403, 0, boundary: true);
            await Expect(() => Send(reviewerClient, HttpMethod.Post, path, body: new { }), 404, 0, boundary: true);
            await Expect(() => Send(reviewerClient, HttpMethod.Get, path, origin: "https://other.example"),
                403, 0, boundary: true);
        }
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/reviewer/structured-outputs/0"),
            404, 0, boundary: true);
        foreach (var path in new[] { "/api/reviewer/history", "/api/reviewer/audit", "/api/reviewer/audit/1" })
        {
            await Expect(() => Send(forged, HttpMethod.Get, path), 401, 0, boundary: true);
            await Expect(() => Send(dualAdmin, HttpMethod.Get, path), 403, 0, boundary: true);
            await Expect(() => Send(reviewerClient, HttpMethod.Post, path, body: new { }), 404, 0, boundary: true);
            await Expect(() => Send(reviewerClient, HttpMethod.Get, path, origin: "https://other.example"),
                403, 0, boundary: true);
        }
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/reviewer/audit/0"), 404, 0, boundary: true);
        await Expect(() => Send(forged, HttpMethod.Post, closurePath, body: new { }), 401, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Post, closurePath, body: new { }), 403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, closurePath), 404, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, closurePath, body: new { }, origin: ownOrigin),
            403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, closurePath, ReviewerSessionAntiforgery.HeaderName,
            reviewerToken, new { }, "https://example.invalid"), 403, 0, boundary: true);
        foreach (var body in new object[] { new { note = "synthetic" }, new { note = "", expectedVersion = "1:2:3" } })
        {
            using var invalidClosure = await Send(reviewerClient, HttpMethod.Post, closurePath,
                ReviewerSessionAntiforgery.HeaderName, reviewerToken, body, ownOrigin);
            Check((int)invalidClosure.StatusCode == 400 && invalidClosure.Headers.CacheControl?.NoStore == true,
                "Closure must reject a missing reason or version after CSRF validation");
        }
        const string revalidationPath = "/api/exceptions/1/revalidate";
        await Expect(() => Send(forged, HttpMethod.Post, revalidationPath, body: new { }), 401, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Post, revalidationPath, body: new { }), 403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, revalidationPath), 404, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, revalidationPath, body: new { }, origin: ownOrigin),
            403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, revalidationPath, ReviewerSessionAntiforgery.HeaderName,
            reviewerToken, new { }, "https://example.invalid"), 403, 0, boundary: true);
        using (var invalid = await Send(reviewerClient, HttpMethod.Post, revalidationPath,
                   ReviewerSessionAntiforgery.HeaderName, reviewerToken, new { }, ownOrigin))
            Check((int)invalid.StatusCode == 400 && invalid.Headers.CacheControl?.NoStore == true,
                "Formal revalidation must reject invalid input after CSRF validation");
        using (var workerUnavailable = await Send(reviewerClient, HttpMethod.Post, revalidationPath,
                   ReviewerSessionAntiforgery.HeaderName, reviewerToken,
                   new ImagingAI.Api.Models.MrnRevalidationRequest(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(),
                       new string('A', 64), new string('B', 64)), ownOrigin))
            Check((int)workerUnavailable.StatusCode == 503 && workerUnavailable.Headers.CacheControl?.NoStore == true,
                "Formal revalidation must refuse scheduling when no formal worker is configured");
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Put, "/api/ocr/reviews/1/draft"),
            (HttpMethod.Post, "/api/ocr/reviews/1/submit"),
            (HttpMethod.Post, "/api/ocr/reviews/1/return")
        })
        {
            object validBody = path.EndsWith("/return", StringComparison.Ordinal)
                ? new ImagingAI.Api.Models.ReviewerReturnRequest("synthetic reason", 1, "synthetic-publication")
                : new ImagingAI.Api.Models.ReviewerSaveRequest(new ImagingAI.Api.Models.CaseReviewDetailDto
                {
                    CaseId = "1", MaskedMrn = "***"
                });
            await Expect(() => Send(forged, method, path, body: new { }), 401, 0, boundary: true);
            await Expect(() => Send(dualAdmin, method, path, body: new { }), 403, 0, boundary: true);
            await Expect(() => Send(reviewerClient, method, path, body: validBody), 403, 0, boundary: true);
            await Expect(() => Send(reviewerClient,
                method == HttpMethod.Put ? HttpMethod.Post : HttpMethod.Put, path, body: new { }),
                404, 0, boundary: true);
        }
        const string correctionPath = "/api/exceptions/1/resolve";
        await Expect(() => Send(forged, HttpMethod.Post, correctionPath, body: new { }), 401, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Post, correctionPath, body: new { }), 403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, correctionPath, body: new { }, origin: ownOrigin),
            403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, correctionPath, ReviewerSessionAntiforgery.HeaderName,
            "invalid", new { }, ownOrigin), 403, 0, boundary: true);
        await Expect(() => Send(forged, HttpMethod.Post, correctionPath, ReviewerSessionAntiforgery.HeaderName,
            reviewerToken, new { }, ownOrigin,
            rawCookie: $"{CookieName}={SessionCookie(secondReviewer)}; {ReviewerSessionAntiforgery.CookieName}={firstCsrfCookie}"),
            403, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, correctionPath, ReviewerSessionAntiforgery.HeaderName,
            reviewerToken, new { }, ownOrigin), 400, 0, boundary: true);
        using (var response = await Send(dualReviewer, HttpMethod.Get, "/api/exceptions?user_id=999"))
            Check((int)response.StatusCode == 503 && response.Headers.CacheControl?.NoStore == true,
                "Exception queue failure must not be returned as an empty success");
        await Expect(() => Send(forged, HttpMethod.Get, "/api/dashboard/cases"), 401, 0, boundary: true);
        await Expect(() => Send(dualAdmin, HttpMethod.Get, "/api/dashboard/cases"), 403, 0, boundary: true);
        await Expect(() => Send(dualReviewer, HttpMethod.Post, "/api/dashboard/cases"), 404, 0, boundary: true);
        await Expect(() => Send(dualReviewer, HttpMethod.Get, "/api/dashboard/cases?cursor=invalid"), 400, 0, boundary: true);
        using (var dbScope = app.Services.CreateScope())
        {
            var db = dbScope.ServiceProvider.GetRequiredService<ImagingAiDbContext>();
            var scoped = new ReviewerCaseScope().Reports(db.ClinicalReports.AsNoTracking(), reviewerActor);
            var sql = DashboardService.BuildReviewerCases(scoped, "%_", "Exception",
                (DateTime.SpecifyKind(DateTime.UnixEpoch.Date, DateTimeKind.Unspecified), 30), null).ToQueryString();
            Check(sql.Contains("uploaded_by") && sql.Contains("is_deleted") && sql.Contains("ORDER BY") &&
                sql.Contains("LIMIT") && !sql.Contains("password_hash") && !sql.Contains("storage_uri"));
            var outputsSql = ReviewerStructuredOutputService.Query(new ReviewerCaseScope(), reviewerActor,
                    db.ClinicalReports, db.StructuredOutputs, db.ReviewRecords)
                .Where(row => row.ReportId == 1 && row.Version == 2).ToQueryString();
            Check(outputsSql.Contains("uploaded_by") && outputsSql.Contains("is_deleted") &&
                  outputsSql.Contains("version_no") && outputsSql.Contains("data_version") &&
                  outputsSql.Contains("approval_status") && outputsSql.Contains("review_status") &&
                  outputsSql.Contains("patient_id") && outputsSql.Contains("mrn") &&
                  outputsSql.Contains("display_name") && !outputsSql.Contains("password_hash") &&
                  !outputsSql.Contains("email"));
            var historyQuery = ReviewerActivityService.HistoryQuery(new ReviewerCaseScope(), reviewerActor,
                db.ClinicalReports, db.ProcessingLogs, db.AuditTrails);
            var historySql = historyQuery.OrderByDescending(row => row.Time).Take(200).ToQueryString();
            var statsSql = historyQuery.Where(row => row.Time >= DateTime.UnixEpoch.Date)
                .GroupBy(row => row.Action).Select(group => new { Action = group.Key, Count = group.Count() })
                .ToQueryString();
            Check(historySql.Contains("uploaded_by") && historySql.Contains("actor_id") &&
                historySql.Contains("UNION ALL") && statsSql.Contains("GROUP BY") &&
                !historySql.Contains("before_json") && !historySql.Contains("after_json") &&
                !historySql.Contains("error_message"));
        }
        var caseScope = new ReviewerCaseScope();
        var reports = new[]
        {
            new ClinicalReport { ReportId = 1, UploadedBy = long.Parse(reviewer) },
            new ClinicalReport { ReportId = 2, UploadedBy = id },
            new ClinicalReport { ReportId = 3, UploadedBy = long.Parse(reviewer), IsDeleted = true }
        }.AsQueryable();
        var dualTicket = ticketFormat.Unprotect(SessionCookie(dualReviewer));
        var dualActor = MedicalReviewerAuthorization.GetActor(dualTicket!.Principal)!;
        var exceptionReports = reports.Append(new ClinicalReport
            { ReportId = 4, UploadedBy = dualActor.UserId }).AsQueryable();
        var exceptionRows = new[]
        {
            new ExceptionQueue { ExceptionId = 1, ReportId = 1, Status = "OPEN", ExceptionCategory = "MRN_MISMATCH" },
            new ExceptionQueue { ExceptionId = 2, ReportId = 1, Status = "IN_PROGRESS", ExceptionCategory = "DEID_VERIFICATION_FAILED" },
            new ExceptionQueue { ExceptionId = 3, ReportId = 1, Status = "RESOLVED", ExceptionCategory = "MRN_MISSING" },
            new ExceptionQueue { ExceptionId = 4, ReportId = 1, Status = "UNRESOLVABLE", ExceptionCategory = "MRN_MISSING" },
            new ExceptionQueue { ExceptionId = 5, ReportId = 1, Status = "CLOSED", ExceptionCategory = "MRN_MISSING" },
            new ExceptionQueue { ExceptionId = 6, ReportId = 3, Status = "OPEN", ExceptionCategory = "MRN_MISSING" },
            new ExceptionQueue { ExceptionId = 7, ReportId = 4, Status = "OPEN", AssignedUserId = reviewerActor.UserId,
                ExceptionCategory = "REPORT_TYPE_MISSING" }
        }.AsQueryable();
        var reviewerEvents = ExceptionService.ReviewerEvents(caseScope, exceptionReports, exceptionRows, reviewerActor, true);
        Check(reviewerEvents.Select(row => row.ExceptionId).SequenceEqual([1L, 2L]));
        var dualEvents = ExceptionService.ReviewerEvents(caseScope, exceptionReports, exceptionRows, dualActor, true);
        Check(dualEvents.Select(row => row.ExceptionId).SequenceEqual([7L]));
        var reviewerDetails = ExceptionService.ReviewerEvents(caseScope, exceptionReports, exceptionRows, reviewerActor, false);
        Check(reviewerDetails.Select(row => row.ExceptionId).SequenceEqual([1L, 2L, 3L, 4L, 5L]));
        var summary = JsonSerializer.SerializeToElement(ExceptionService.Summarize(reviewerEvents.Select(ExceptionService.Map).ToList()));
        Check(summary.GetProperty("Total").GetInt32() == 2 &&
              summary.GetProperty("MedicalRecordNumber").GetInt32() == 1 &&
              summary.GetProperty("PreParse").GetInt32() == 1 &&
              summary.GetProperty("ReportType").GetInt32() == 0 &&
              summary.GetProperty("AiResult").GetInt32() == 0 &&
              summary.GetProperty("Fhir").GetInt32() == 0);
        Check(ExceptionService.MapCategory("REPORT_TYPE_MISSING") == ImagingAI.Api.Models.ExceptionCategory.ReportType);
        Check(caseScope.Reports(reports, reviewerActor).Select(row => row.ReportId).SequenceEqual([1L]));
        var pendingFixture = Enumerable.Range(1, 8).Select(number => new ClinicalReport
        {
            ReportId = number,
            UploadedBy = number == 2 ? id : reviewerActor.UserId,
            IsDeleted = number == 3,
            ProcessingStatus = number == 4 ? "MRN_DEID_PROCESSING" : "PENDING_REVIEW",
            DeidStatus = number == 5 ? "NOT_STARTED" : "AUTO_REDACTED_PENDING_REVIEW"
        }).AsQueryable();
        var pendingExceptions = new[]
        {
            new ExceptionQueue { ReportId = 1, Status = "RESOLVED" },
            new ExceptionQueue { ReportId = 6, Status = "UNRESOLVABLE" },
            new ExceptionQueue { ReportId = 7, Status = "OPEN" }
        }.AsQueryable();
        var pendingReviews = new[] { new ReviewRecord { ReportId = 8, ReviewStatus = "CONFIRMED" } }.AsQueryable();
        Check(ReviewService.ReviewerPendingReports(caseScope.Reports(pendingFixture, reviewerActor),
            pendingExceptions, pendingReviews).Select(report => report.ReportId).SequenceEqual([1L]),
            "Formal review eligibility must exclude other owners, deleted and unverified reports, blockers, and confirmations");
        var syntheticRows = Enumerable.Range(1, 52).Select(number => new ClinicalReport
        {
            ReportId = number, UploadedBy = reviewerActor.UserId, UploadedAt = DateTime.UnixEpoch.Date,
            ProcessingStatus = "UPLOADED", ReportType = "fixture",
            Patient = new Patient { Mrn = $"A{number:00}%_TEST" }
        }).Concat([
            new ClinicalReport { ReportId = 53, UploadedBy = id, ProcessingStatus = "UPLOADED", ReportType = "fixture" },
            new ClinicalReport { ReportId = 54, UploadedBy = reviewerActor.UserId, IsDeleted = true, ProcessingStatus = "UPLOADED", ReportType = "fixture" }
        ]).AsQueryable();
        var owned = caseScope.Reports(syntheticRows, reviewerActor);
        var firstPage = DashboardService.BuildReviewerCases(owned, null, "Processing", null, null).Take(50).ToArray();
        var secondPage = DashboardService.BuildReviewerCases(owned, null, "Processing",
            (firstPage[^1].UploadedAt, firstPage[^1].ReportId), null).ToArray();
        Check(firstPage.Length == 50 && secondPage.Select(row => row.ReportId).SequenceEqual([2L, 1L]));
        Check(DashboardService.BuildReviewerCases(owned, "A01", "All", null, null).Single().ReportId == 1);
        Check(!DashboardService.BuildReviewerCases(owned, "%_", "All", null, null).Any());
        Check(!DashboardService.BuildReviewerCases(owned, null, "All", null, 53).Any());
        Check(!DashboardService.BuildReviewerCases(owned, null, "All", null, 54).Any());
        Check(!DashboardService.BuildReviewerCases(owned, null, "All", null, 55).Any());
        Check(firstPage[^1].Mask == "A03••••ST");
        Check(caseScope.Dependents(reports, new[] { 1L, 2L, 3L, 4L }.AsQueryable(), reportId => reportId,
            reviewerActor).SequenceEqual([1L]));
        reviewerVersion++;
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/reviewer/audit/1"),
            401, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/reviewer/structured-outputs"),
            401, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Post, correctionPath, body: new { }), 401, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, reviewerCsrf), 401, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/exceptions/1"), 401, 0, boundary: true);
        await Expect(() => Send(reviewerClient, HttpMethod.Get, "/api/exceptions/1/original-file"), 401, 0, boundary: true);
        await UploadBoundary(reviewerClient, 401, reviewerToken, ownOrigin);

        var loggedOutCookie = SessionCookie(dualAdmin);
        using (var logout = await Send(dualAdmin, HttpMethod.Post, "/api/auth/logout", CsrfHeaderName,
                   await Csrf(dualAdmin)))
            Check(logout.StatusCode == HttpStatusCode.NoContent, "Logout failed");
        await Matrix(forged, 401, 0, rawCookie: CookieName + "=" + loggedOutCookie);

        using var revoked = NewClient();
        await Password(revoked, name);
        await Otp(revoked);
        var revokedCookie = SessionCookie(revoked);
        var ticket = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(Scheme).TicketDataFormat.Unprotect(revokedCookie);
        var sessionId = ticket?.Principal.FindFirst(SessionClaim)?.Value;
        Check(sessionId is not null && app.Services.GetRequiredService<AuthSessionStore>().RevokeSession(sessionId),
            "Existing session revocation rejected the issued session");
        await Matrix(forged, 401, 0, rawCookie: CookieName + "=" + revokedCookie);

        active = false;
        await Matrix(admin, 401, 0);
        active = true;
        clock.Advance(TimeSpan.FromMinutes(16));
        using var roleChanged = NewClient();
        await Password(roleChanged, name);
        await Otp(roleChanged);
        currentRole = medical;
        await Matrix(roleChanged, 401, 0);
        currentRole = role;

        clock.Advance(TimeSpan.FromMinutes(16));
        using var emailChanged = NewClient();
        await Password(emailChanged, name);
        await Otp(emailChanged);
        var emailChangedCookie = SessionCookie(emailChanged);
        verified = false;
        await Matrix(emailChanged, 401, 0);
        verified = true;
        await Matrix(forged, 401, 0, rawCookie: CookieName + "=" + emailChangedCookie);

        clock.Advance(TimeSpan.FromMinutes(16));
        using var expired = NewClient();
        await Password(expired, name);
        await Otp(expired);
        var expiredCookie = SessionCookie(expired);
        clock.Advance(AuthSessionStore.SessionLifetime + TimeSpan.FromSeconds(1));
        await Matrix(forged, 401, 0, rawCookie: CookieName + "=" + expiredCookie);
        Check(logScan.Events > 0 && !logScan.Leaked, "Unsafe or unavailable isolated runtime log evidence");
        Console.WriteLine($"Phase846 enabled host: {assertions} HTTP assertions");
    }

    private static async Task ConfiguredKey()
    {
        var config = new ConfigurationManager();
        var setting = AdminUserEntityTag.ConfigurationKey;
        Check(AdminUserEntityTag.FromConfiguration(config) is null, "Missing key was accepted");
        config[setting] = "invalid-base64";
        Check(AdminUserEntityTag.FromConfiguration(config) is null, "Malformed key was accepted");
        config[setting] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(31));
        Check(AdminUserEntityTag.FromConfiguration(config) is null, "Short key was accepted");
        config[setting] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var first = AdminUserEntityTag.FromConfiguration(config);
        using var restarted = AdminUserEntityTag.FromConfiguration(config);
        Check(first is not null && restarted is not null &&
            first.Create(1, 2, "{}"u8) == restarted.Create(1, 2, "{}"u8), "Configured signing did not survive reinitialization");
        string? before = null, after = null;
        await RunHost(true, config, value => before = value);
        await RunHost(true, config, value => after = value);
        Check(before is not null && before == after, "HTTP ETag changed after rebuilding the HTTPS host");
    }

    private static Task TestEntityTag()
    {
        using var first = new AdminUserEntityTag();
        using var second = new AdminUserEntityTag();
        var detail = new TestReadStore().Detail.User;
        byte[] Encode(AdminUserDetail dto) => JsonSerializer.SerializeToUtf8Bytes(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var bytes = Encode(detail);
        var baseline = first.Create(detail.UserId, 12, bytes);
        Check(System.Text.RegularExpressions.Regex.IsMatch(baseline, "^\"[A-Za-z0-9_-]{43}\"$"), "Invalid strong ETag");
        Check(baseline == first.Create(detail.UserId, 12, bytes), "ETag unstable");
        Check(baseline != first.Create(28, 12, bytes) &&
              baseline != first.Create(detail.UserId, 13, bytes) &&
              baseline != first.Create(detail.UserId, 12, bytes, formatVersion: 2) &&
              baseline != second.Create(detail.UserId, 12, bytes), "ETag input separation failed");
        foreach (var variant in new[]
        {
            detail with { UserId = 28 }, detail with { Username = "changed" },
            detail with { DisplayName = null }, detail with { IsActive = false },
            detail with { PrimaryRole = detail.PrimaryRole with { DisplayName = "Changed" } },
            detail with { SecondaryRole = new AdminRole("MEDICAL_REVIEWER", "Reviewer") },
            detail with { Email = new AdminEmailStatus(true, DateTimeOffset.UnixEpoch) },
            detail with { DevelopmentAdmitted = false }, detail with { PasswordInitialized = true },
            detail with { IsProtectedServiceAccount = true },
            new AdminUserDetail(detail.UserId, detail.Username, detail.DisplayName, detail.IsActive, detail.PrimaryRole,
                detail.SecondaryRole, detail.Email, DateTimeOffset.UnixEpoch, detail.DevelopmentAdmitted,
                detail.PasswordInitialized, detail.IsProtectedServiceAccount)
        })
            Check(baseline != first.Create(detail.UserId, 12, Encode(variant)), "Changed DTO retained ETag");
        return Task.CompletedTask;
    }

    private static void Check(bool condition, string assertion = "Isolated auth host setup failed")
    {
        if (!condition)
        {
            Console.Error.WriteLine("Phase845 assertion: " + assertion);
            throw new InvalidOperationException(assertion);
        }
    }

    private static void CheckFields(JsonElement item, string names) =>
        Check(item.EnumerateObject().Select(property => property.Name).Order()
            .SequenceEqual(names.Split(' ').Order()), "Unexpected public JSON fields");

    private sealed class SafetyLogScan : ILoggerProvider, ILogger
    {
        private int events;
        private int leaked;
        internal int Events => Volatile.Read(ref events);
        internal bool Leaked => Volatile.Read(ref leaked) != 0;
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level))
                return;
            Interlocked.Increment(ref events);
            var message = formatter(state, exception) + exception;
            if (new[] { "private_fixture", "synthetic-private-store-marker", "injected-input", "passwordHash",
                        "smtpPassword", "sessionToken", "@example." }.Any(value =>
                message.Contains(value, StringComparison.OrdinalIgnoreCase)))
                Interlocked.Exchange(ref leaked, 1);
        }
    }

    private sealed class TestReadStore : IAdminUserReadStore
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        internal bool Fail { get; set; }
        internal AdminUserListQuery? LastQuery { get; private set; }
        internal AdminUserDetailResult Detail { get; } = new(new(27, "fixture-user", "Fixture", true,
            new("SYSTEM_ADMIN", "Administrator"), null, new(true, null), null, true, false, false), 12);

        private void Record()
        {
            Interlocked.Increment(ref calls);
            if (Fail)
                throw new TimeoutException(SyntheticFailure);
        }

        public Task<AdminUserListResponse> ListAsync(AdminUserListQuery query, CancellationToken cancellationToken)
        {
            Record();
            LastQuery = query;
            AdminUserSummary[] items = Enumerable.Range(0, 3).Select(index => new AdminUserSummary(
                30 + index, "fixture-" + index, null, false, Detail.User.PrimaryRole, null,
                new(index != 0, index == 2 ? DateTimeOffset.UnixEpoch : null), null)).ToArray();
            return Task.FromResult(new AdminUserListResponse(items.Take(query.PageSize).ToArray(), query.Page, query.PageSize, 7));
        }

        public Task<AdminUserDetailResult?> GetAsync(long userId, CancellationToken cancellationToken)
        {
            Record();
            return Task.FromResult(userId == Detail.User.UserId ? Detail : null);
        }

        public Task<AdminRoleListResponse> ListRolesAsync(CancellationToken cancellationToken)
        {
            Record();
            return Task.FromResult(new AdminRoleListResponse(
                [new("MEDICAL_REVIEWER", "Reviewer"), new("SYSTEM_ADMIN", "Administrator")]));
        }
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
            foreach (var controller in feature.Controllers.Where(c =>
                         c.AsType() != typeof(AuthController) && c.AsType() != typeof(UploadController) &&
                         c.AsType() != typeof(DashboardController) && c.AsType() != typeof(ExceptionsController) &&
                         c.AsType() != typeof(OcrReviewsController)).ToArray())
                feature.Controllers.Remove(controller);
        }
    }

}
