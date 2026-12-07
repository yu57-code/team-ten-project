using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

internal static class DevAiParseTests
{
    private const string Identifier = "PRIVATE-MRN-98765432";
    private static readonly Guid Attempt = Guid.NewGuid();
    private static readonly string RunId = Guid.NewGuid().ToString("N");
    private const string GoodText = "Synthetic observation: 0.50 mg/L";

    internal static void Register(Action<string, Func<Task>> test)
    {
        test("Dev AI blocks non-Development, disabled feature and unconfirmed synthetic case before HTTP", EnvironmentAndConfirmation);
        test("Dev AI blocks anonymous, wrong role, other owner and revoked session before HTTP", IdentityAndScope);
        test("Dev AI blocks MRN, de-identification, rescan, known PII and old cloud flag failures before HTTP", Verification);
        test("Dev AI blocks changed publication, payload hash, OCR attempt and missing artifact before HTTP", PublicationChanges);
        test("Dev AI authorizes exactly one mock text payload for both normal and formal MRN paths", VerifiedRequest);
        test("Dev AI authorizations cannot be reused or redeemed with a different binding", OneUse);
        test("Dev AI does not map the route outside Development", ProductionRoute);
    }

    private static async Task EnvironmentAndConfirmation()
    {
        using var production = new Fixture(environmentName: Environments.Production);
        await Reject(production, 404);
        using var disabled = new Fixture(enabled: false);
        await Reject(disabled, 409);
        using var unconfirmed = new Fixture();
        await Reject(unconfirmed, 409, confirmed: false);
    }

    private static async Task IdentityAndScope()
    {
        using var fixture = new Fixture();
        await Reject(fixture, 401, new ClaimsPrincipal());
        await Reject(fixture, 403, Principal("SYSTEM_ADMIN"));
        await Reject(fixture, 401, revalidate: () => Task.FromResult(false));
        var checks = 0;
        await Reject(fixture, 401, revalidate: () => Task.FromResult(++checks == 1));
        using var otherOwner = new Fixture(source: new Source((_, _) => (false, null)));
        await Reject(otherOwner, 404);
    }

    private static async Task Verification()
    {
        foreach (var publication in new[]
        {
            Publication() with { MrnValidation = "MRN_MISMATCH" },
            Publication(deid: "PENDING"),
            Publication(automated: false),
            Publication(rescan: false),
            Publication(privateMerge: false),
            Publication(cloud: true),
            Publication(text: "Split identifier: PRIVATE MRN 98765432"),
            Publication(text: "Residual contact: synthetic@example.invalid")
        })
        {
            using var fixture = new Fixture(source: new Source((_, _) => (true, publication)));
            await Reject(fixture, 409);
        }
    }

    private static async Task PublicationChanges()
    {
        var initial = Publication();
        foreach (var changed in new DevAiPublication?[]
        {
            null,
            initial with { Version = Guid.NewGuid().ToString("N") + "." + initial.Version.Split('.')[1] },
            initial with { AttemptId = Guid.NewGuid() },
            initial with { Manifest = Publication(text: "Unbound replacement").Manifest },
            Publication(text: "Different current payload")
        })
        {
            var reads = 0;
            using var fixture = new Fixture(source: new Source((_, _) => (true, ++reads == 1 ? initial : changed)));
            await Reject(fixture, 409);
        }
    }

    private static async Task VerifiedRequest()
    {
        foreach (var mrn in new[] { "MATCH", "FORMALLY_REVALIDATED" })
        {
            using var fixture = new Fixture(source: new Source((_, _) => (true, Publication() with { MrnValidation = mrn })));
            var result = await fixture.Service.ParseAsync(52, Principal(), true, ValidSession, default);
            Check(result is { Status: 200, Code: null, Parsed.Report.RequiresHumanReview: true } &&
                result.Parsed.Candidate?.Observations.Single().Evidence.Locations.Single().LineKey == "local-block" &&
                fixture.Http.Calls == 1);
        }
    }

    private static Task OneUse()
    {
        var binding = new DevAiParseService.Binding(52, 8, Attempt, "version", "fields", "text", "digest", "private", true);
        var valid = new DevAiParseService.OneUseGrant(binding);
        Check(valid.TryConsume(binding) && !valid.TryConsume(binding));
        foreach (var changed in new[]
        {
            binding with { Mode = "image" }, binding with { ActorId = 9 }, binding with { CaseId = 53 },
            binding with { ContentSha256 = "different" }, binding with { ConfirmedSyntheticCase = false }
        })
        {
            var grant = new DevAiParseService.OneUseGrant(binding);
            Check(!grant.TryConsume(changed) && !grant.TryConsume(binding));
        }
        return Task.CompletedTask;
    }

    private static async Task ProductionRoute()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        await using var app = builder.Build();
        app.MapDevAiParse(builder.Environment);
        Check(((IEndpointRouteBuilder)app).DataSources.Count == 0);
    }

    internal static MockHttp AddEndpointFixture(IServiceCollection services, long owner)
    {
        services.AddMedicalReviewerAuthorization();
        services.AddSingleton<ReviewerSessionAntiforgery>();
        services.Configure<OpenAiOptions>(options =>
        {
            options.Enabled = true;
            options.Model = "dev-ai-test-model";
        });
        services.AddSingleton<IDevAiCaseSource>(new Source((id, actor) => id == 52 && actor.UserId == owner
            ? (true, Publication())
            : (false, null)));
        var transport = new MockHttp();
        services.AddScoped(provider => new AiParseService(
            new OpenAiResponsesClient(provider.GetRequiredService<HttpClient>(),
                provider.GetRequiredService<IOptions<OpenAiOptions>>(), () => "dev-ai-fake-key"),
            new(), provider.GetRequiredService<IOptions<OpenAiOptions>>()));
        services.AddSingleton(_ => new HttpClient(transport));
        services.AddScoped<DevAiParseService>();
        return transport;
    }

    private static Task<bool> ValidSession() => Task.FromResult(true);

    private static async Task Reject(Fixture fixture, int status, ClaimsPrincipal? principal = null, bool confirmed = true,
        Func<Task<bool>>? revalidate = null)
    {
        var result = await fixture.Service.ParseAsync(52, principal ?? Principal(), confirmed,
            revalidate ?? ValidSession, default);
        Check(result.Status == status && result.Parsed is null && fixture.Http.Calls == 0);
        if (status == 409) Check(result.Code == DevAiParseService.Blocked);
    }

    private static ClaimsPrincipal Principal(string role = "MEDICAL_REVIEWER") => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "8"), new Claim(ClaimTypes.Role, role),
            new Claim(AuthRegistration.SessionClaim, "synthetic-session"),
            new Claim("amr", "pwd"), new Claim("amr", "email_otp")], AuthRegistration.Scheme));

    private static DevAiPublication Publication(string text = GoodText, string deid = "AUTO_REDACTED_PENDING_REVIEW",
        bool automated = true, bool rescan = true, bool privateMerge = true, bool cloud = false)
    {
        var verification = new
        {
            passed_automated_checks = automated,
            checks = new[] { CheckValue("image_redaction_checks"), CheckValue("no_known_pii_in_reocr_text"),
                CheckValue("no_text_inside_masked_regions"), CheckValue("no_pii_detected_on_rescan", rescan) }
        };
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = "deid_ocr/v1", deid_status = deid, review_status = "PENDING_REVIEW",
            cloud_upload_allowed = cloud, page_count = 1, source_file = "internal-filename",
            verification = new { passed_automated_checks = automated, checks = new[]
            {
                CheckValue("all_pages_passed_automated_checks"), CheckValue("no_known_pii_across_pages")
            } },
            pages = new[] { new { page = 1, image_file = "page_001.png", verification } },
            blocks = new[] { new { page = 1, block_id = "local-block", text } }
        });
        var privateRecord = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = "deid_private_record/v1",
            cross_page_checks = new[] { CheckValue("all_pages_passed_automated_checks"),
                CheckValue("no_known_pii_across_pages"), CheckValue("no_known_pii_in_merged_json", privateMerge) },
            pages = new[] { new { page = 1, verification_report = verification,
                mask_plan = new { known_values = new[] { new { value = Identifier } } } } }
        });
        return new(Attempt, RunId + "." + Convert.ToHexString(SHA256.HashData(manifest)), "fields", "MATCH",
            manifest, privateRecord, [Identifier]);
    }

    private static object CheckValue(string name, bool passed = true) => new { name, passed };

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Development AI safety assertion failed.");
    }

    private sealed class Source(Func<long, MedicalReviewerAuthorization.Actor, (bool, DevAiPublication?)> read)
        : IDevAiCaseSource
    {
        public Task<(bool Owned, DevAiPublication? Publication)> ReadAsync(long caseId,
            MedicalReviewerAuthorization.Actor actor, CancellationToken token) => Task.FromResult(read(caseId, actor));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly HttpClient client;
        private readonly ServiceProvider settings;
        internal MockHttp Http { get; } = new();
        internal DevAiParseService Service { get; }

        internal Fixture(string environmentName = "Development", bool enabled = true, Source? source = null)
        {
            client = new(Http);
            var services = new ServiceCollection();
            services.Configure<OpenAiOptions>(options =>
            {
                options.Enabled = enabled;
                options.Model = "dev-ai-test-model";
            });
            settings = services.BuildServiceProvider();
            var parser = new AiParseService(new(client, settings.GetRequiredService<IOptions<OpenAiOptions>>(),
                () => "dev-ai-fake-key"), new(), settings.GetRequiredService<IOptions<OpenAiOptions>>());
            Service = new(new TestEnvironment(Path.GetTempPath()) { EnvironmentName = environmentName },
                settings.GetRequiredService<IOptionsMonitor<OpenAiOptions>>(),
                source ?? new Source((_, _) => (true, Publication())), parser);
        }

        public void Dispose()
        {
            client.Dispose();
            settings.Dispose();
        }
    }

    internal sealed class MockHttp : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            using var parsed = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = parsed.RootElement;
            Check(body.GetProperty("instructions").GetString()!.Contains("confirmed synthetic", StringComparison.Ordinal));
            var content = body.GetProperty("input")[0].GetProperty("content");
            Check(content.GetArrayLength() == 1 && content[0].GetProperty("type").GetString() == "input_text");
            using var evidence = JsonDocument.Parse(content[0].GetProperty("text").GetString()!);
            var entry = evidence.RootElement;
            Check(entry.EnumerateObject().Count() == 3 && entry.GetProperty("report_text").GetString() == GoodText &&
                entry.GetProperty("evidence_id").GetString() == "T1" && entry.GetProperty("page").GetInt32() == 1);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    status = "completed",
                    output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = """
                        {"report_type":null,"summary":"Synthetic summary","observations":[
                        {"item":"Observation","value":"0.50","unit":"mg/L","source_refs":["T1"]}],
                        "key_findings":[],"conclusion":null,"requires_human_review":true}
                        """ } } } }
                })
            };
        }
    }
}
