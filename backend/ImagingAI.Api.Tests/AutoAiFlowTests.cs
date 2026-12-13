using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

internal static class AutoAiFlowTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aUp0AAAAASUVORK5CYII=");

    internal static void Register(Action<string, Func<Task>> test)
    {
        test("Automatic AI consent is protected and bound to owner, auth version, upload, mode and expiry", Consent);
        test("Automatic AI seals every published PNG and fails closed on replacement or missing files", Seal);
        test("Automatic AI saves once, reloads a candidate and rejects mismatched or tampered artifacts", Candidate);
        test("Automatic AI reads protected V2 candidates after the V3 version switch", LegacyCandidate);
        test("Automatic AI requests preserve text, image and combined wire content and model metadata", WireModes);
        test("Automatic AI fallback only handles an explicit image input error with consent", Fallback);
        test("Automatic AI candidate projection preserves local values and represents conflicts and unknown confidence", Projection);
        test("Reviewer locates AI evidence only by unique blocks in the displayed OCR publication", OcrFindingLocations);
        test("Automatic AI upload progress reports actual mode, failures and skipped phases", Progress);
    }

    private static async Task Consent()
    {
        await using var f = new Files();
        var encoded = f.Store.ProtectIntent(42, 7, 5, "UPLOAD", false);
        var consent = f.Store.ReadIntent(42, encoded);
        Check(consent.Mode == "combined" && !consent.AllowTextFallback && consent.ConfirmedSynthetic &&
            consent.ConfirmedTransfer && f.Store.IsCurrent(consent, 42, 7, 5, "UPLOAD"));
        foreach (var invalid in new[]
        {
            consent with { ConfirmedSynthetic = false }, consent with { ConfirmedTransfer = false },
            consent with { Mode = "other" }, consent with { ExpiresAt = consent.GrantedAt },
            consent with { AuthVersion = 3 }, consent with { Owner = 8 }, consent with { UploadSha = "OTHER" }
        })
            Check(!f.Store.IsCurrent(invalid, 42, 7, 5, "UPLOAD"));
        await ExpectFailure(() => Task.FromResult(f.Store.ReadIntent(43, encoded)));
        f.Settings.CurrentValue.Enabled = false;
        Check(!f.Store.IsCurrent(consent, 42, 7, 5, "UPLOAD"));
    }

    private static async Task Seal()
    {
        await using var f = new Files();
        await f.WritePublication();
        await f.Store.SealVerifiedAsync(42, f.Attempt, f.Directory, default);
        var verified = await f.Store.OpenSealedAsync(42, f.Attempt, f.Directory, default);
        Check(verified.Pages.Length == 2 && verified.Pages.All(page => page.SequenceEqual(Png)));
        await ExpectFailure(() => f.Store.OpenSealedAsync(42, Guid.NewGuid(), f.Directory, default));
        var changed = Png.ToArray();
        changed[^5] ^= 1;
        var second = Path.Combine(f.Directory, "result_deidentified_pages", "page_002.png");
        await File.WriteAllBytesAsync(second, changed);
        await ExpectFailure(() => f.Store.OpenSealedAsync(42, f.Attempt, f.Directory, default));
        await ExpectFailure(() => f.Store.SealVerifiedAsync(42, f.Attempt, f.Directory, default));
        File.Delete(second);
        await ExpectFailure(() => f.Store.OpenSealedAsync(42, f.Attempt, f.Directory, default));
    }

    private static async Task Candidate()
    {
        await using var f = new Files();
        var publication = new ReviewService.ReviewerPublication(f.Directory, "publication", f.Attempt, [], null);
        var report = new AiReportOutput { ReportType = null, Summary = "summary", Conclusion = null,
            RequiresHumanReview = true, Observations = [], KeyFindings = [] };
        var candidate = new StoredAiCandidate(42, 7, f.Attempt, publication.Version, "combined", "combined",
            "digest", "model", OpenAiResponsesClient.PromptVersion, OpenAiResponsesClient.SchemaVersion,
            DateTimeOffset.UtcNow, "VALIDATED", report, new(null, new("summary", null), [], [], true), null, null);
        Check(await f.Store.ReadCandidateAsync(42, 7, publication, default) is null);
        var saves = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try { await f.Store.SaveCandidateAsync(candidate, f.Directory, default); return true; }
            catch (IOException) { return false; }
        }));
        Check(saves.Count(result => result) == 1);
        Check(await f.Store.ReadCandidateAsync(42, 7, publication, default) is
        {
            PromptVersion: "synthetic-report-v3", SchemaVersion: "medical_report_v1",
            Candidate.CaseSummary.Summary: "summary"
        });
        await ExpectFailure(() => f.Store.ReadCandidateAsync(42, 99, publication, default));
        await ExpectFailure(() => f.Store.ReadCandidateAsync(42, 7, publication with { Version = "new" }, default));
        await File.WriteAllTextAsync(Path.Combine(f.Directory, "ai_candidate.v1.protected"), "{}");
        await ExpectFailure(() => f.Store.ReadCandidateAsync(42, 7, publication, default));
    }

    private static async Task LegacyCandidate()
    {
        await using var f = new Files();
        var publication = new ReviewService.ReviewerPublication(f.Directory, "publication", f.Attempt, [], null);
        var report = new AiReportOutput { ReportType = null, Summary = "V2 summary", Conclusion = "V2 conclusion",
            Observations = [], KeyFindings = [], RequiresHumanReview = true };
        var legacy = new StoredAiCandidate(42, 7, f.Attempt, publication.Version, "text", "text",
            "digest", "model", "synthetic-report-v2", "medical_report_v1",
            DateTimeOffset.UnixEpoch, "VALIDATED", report,
            new(null, new("V2 summary", "V2 conclusion"), [], [], true), null, null);
        await f.Store.SaveCandidateAsync(legacy, f.Directory, default);
        await ExpectFailure(() => f.Store.SaveCandidateAsync(legacy with
        {
            PromptVersion = OpenAiResponsesClient.PromptVersion
        }, f.Directory, default));
        Check(await f.Store.ReadCandidateAsync(42, 7, publication, default) is
        {
            PromptVersion: "synthetic-report-v2", SchemaVersion: "medical_report_v1",
            Candidate.CaseSummary: { Summary: "V2 summary", Conclusion: "V2 conclusion" }
        });
    }

    private static async Task WireModes()
    {
        var digests = new HashSet<string>();
        foreach (var mode in new[] { "text", "image", "combined" })
        {
            var input = AutoAiProcessor.BuildInput(mode, [new("T1", 1, "local-line", "Synthetic report")], [Png, Png]);
            var digest = OpenAiResponsesClient.PayloadDigest(input);
            Check(digests.Add(digest));
            using var transport = new MockHttp(async (request, token) =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var wire = doc.RootElement.GetProperty("input")[0].GetProperty("content");
                Check(AutoAiStore.Digest(JsonSerializer.SerializeToUtf8Bytes(wire)) == digest);
                var parts = wire.EnumerateArray().ToArray();
                Check(parts.Count(x => x.GetProperty("type").GetString() == "input_image") == (mode == "text" ? 0 : 2));
                Check(!wire.GetRawText().Contains("local-line", StringComparison.Ordinal));
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    status = "completed", model = "mock-version", usage = new { input_tokens = 5, output_tokens = 4, total_tokens = 9 },
                    output = new[] { new { type = "message", content = new[] { new { type = "output_text", text =
                        """{"report_type":null,"summary":null,"observations":[],"key_findings":[],"conclusion":null,"requires_human_review":true}""" } } } }
                }) };
            });
            using var http = new HttpClient(transport);
            var options = Options.Create(new OpenAiOptions { Enabled = true, Model = "configured-model" });
            var result = await new AiParseService(new(http, options, () => "test-key"), new(), options).ParseAsync(input, default);
            Check(result is { Error: null, Metadata: { Model: "mock-version", TotalTokens: 9 } });
        }
    }

    private static async Task Fallback()
    {
        using var transport = new MockHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { error = new { code = "unsupported_image" } })
        }));
        using var http = new HttpClient(transport);
        var options = Options.Create(new OpenAiOptions { Enabled = true, Model = "configured-model" });
        var parser = new AiParseService(new(http, options, () => "test-key"), new(), options);
        var image = await parser.ParseAsync(AutoAiProcessor.BuildInput("combined", [new("T1", 1, null, "Synthetic")], [Png]), default);
        Check(AutoAiProcessor.CanFallback(image.Error, true, "combined"));
        Check(!AutoAiProcessor.CanFallback(image.Error, false, "combined"));
        Check(!AutoAiProcessor.CanFallback(image.Error, true, "text"));
        foreach (var blocked in new[] { AiParseError.Refusal, AiParseError.Timeout, AiParseError.ApiError,
            AiParseError.Incomplete, AiParseError.InvalidJson, AiParseError.Disabled })
            Check(!AutoAiProcessor.CanFallback(blocked, true, "combined"));
    }

    private static Task Projection()
    {
        var detail = new CaseReviewDetailDto
        {
            CaseId = "42", MaskedMrn = "local", Pages = [new(1, [])],
            RequiredFields = [new() { Key = "studyDate", Label = "date", Value = "2026-01-01" },
                new() { Key = "reportType", Label = "type", Value = "", Options = ["檢驗"] },
                new() { Key = "case_summary", Label = "summary", Value = "OCR", Kind = ReviewFieldKind.TextArea }],
            Observations = [new() { Item = "Synthetic", Value = "1", Unit = "mg/L", SourcePage = 1 }]
        };
        var mapped = new AiReviewCandidateMapper().Map(new AiReportOutput
        {
            ReportType = "檢驗", Summary = "AI summary", Conclusion = "source conclusion", RequiresHumanReview = true,
            Observations = [new() { Item = "Synthetic", Value = "2", Unit = "mg/L", SourceRefs = ["P1"] },
                new() { Item = "Synthetic", Value = "1", Unit = "mg/L", SourceRefs = ["T1"] }],
            KeyFindings = [new() { Text = "Page finding", SourceRefs = ["P1"] },
                new() { Text = "Unbound finding", SourceRefs = [] }]
        }, new Dictionary<string, AiEvidenceLocation>
        {
            ["T1"] = new("T1", 1, "line", false), ["P1"] = new("P1", 1, null, true)
        });
        OcrReviewService.ProjectAiCandidate(detail, mapped);
        Check(detail.RequiredFields[0].Value == "2026-01-01" && detail.MaskedMrn == "local" &&
            detail.RequiredFields[1].Value == "檢驗" && detail.RequiredFields[2].Value.Contains("source conclusion"));
        Check(detail.ImportantResults.Single() is { Confidence: null, SourcePage: 1, SourceLineKey: null, Confirmed: false });
        Check(detail.Observations.Single().Value == "1" && detail.AiSuggestions.Any(x => x.Text == "Unbound finding") &&
            detail.AiSuggestions.Count(x => x.SourceNote == "數值衝突，請核對原報告") == 2);
        return Task.CompletedTask;
    }

    private static async Task OcrFindingLocations()
    {
        var verification = new { passed_automated_checks = true };
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema_version = "deid_ocr/v1", deid_status = "AUTO_REDACTED_PENDING_REVIEW", review_status = "PENDING_REVIEW",
            cloud_upload_allowed = false, page_count = 2, verification,
            pages = Enumerable.Range(1, 2).Select(page => new { page, image_file = $"page_{page:D3}.png",
                image_size = new { width = 500, height = 600 }, verification }),
            blocks = new[]
            {
                Block(1, "diagnosis", "Diagnosis", [10, 20, 80, 40]),
                Block(1, "text-a", "Synthetic finding", [10, 80, 140, 100]),
                Block(1, "text-b", "Details", [150, 84, 220, 101]),
                Block(1, "hr-a", "HR", [10, 120, 40, 140]),
                Block(1, "hr-b", "HR", [10, 160, 40, 180]),
                Block(1, "duplicate", "Repeated identifier", [10, 200, 120, 220]),
                Block(1, "duplicate", "", [10, 240, 120, 260]),
                Block(1, "invalid", "Out of bounds", [450, 280, 520, 300]),
                Block(2, "text-a", "Cross-page details", [10, 40, 170, 61])
            }
        });
        var service = new OcrReviewService(null!, null!, new TestEnvironment(Path.GetTempPath()), null!);
        var payload = await service.TryLoadDeidPayloadFromDiskAsync(42, default, manifest, includeOcrSources: true)
            ?? throw new InvalidOperationException("Test manifest could not be read.");
        var attempt = Guid.NewGuid();
        var index = new ReviewerOcrSourceIndex("verified", attempt, payload.OcrSources);
        var candidate = new AiReviewCandidate(null, new(null, null), [],
        [
            Finding("Multi-block", new("T2", 2, "text-a", false), new("T1", 1, "text-a", false),
                new("T3", 1, "text-b", false), new("P1", 1, null, true)),
            Finding("Page only", new AiEvidenceLocation("P2", 2, null, true)),
            Finding("Ambiguous label", new AiEvidenceLocation("T4", 1, "HR", false)),
            Finding("Repeated block ID", new AiEvidenceLocation("T5", 1, "duplicate", false)),
            Finding("Malformed anchor", new AiEvidenceLocation("T6", 1, "invalid", false)),
            new("Unknown citation", new([new("T1", 1, "text-a", false)], [AiEvidenceIssue.UnknownReference]))
        ], true);

        var detail = Detail("verified", attempt);
        OcrReviewService.ProjectAiCandidate(detail, candidate, index);
        var located = detail.ImportantResults.Single(r => r.Title == "Multi-block");
        var sources = detail.OcrSources[located.Key];
        var blocks = sources.Blocks;
        Check(blocks.Count == 3 && sources.Pages.SequenceEqual([1, 2]) &&
            located.SourcePage == 1 && located.SourceLineKey == "deid-p1-r1" &&
            blocks[0].Bbox.SequenceEqual([10, 80, 140, 100]) && blocks[0].LineKey == blocks[1].LineKey &&
            blocks[2].Page == 2 && blocks[2].LineKey == "deid-p2-r0" &&
            blocks.All(block => detail.Pages.Single(page => page.Number == block.Page).Lines.Any(line => line.Key == block.LineKey)));
        Check(detail.ImportantResults.Single(r => r.Title == "Page only") is { SourcePage: 2, SourceLineKey: null } &&
            detail.ImportantResults.Where(r => r.Key != located.Key).All(r => r.SourceLineKey is null &&
                detail.OcrSources[r.Key].Blocks.Count == 0) &&
            detail.AiSuggestions.Any(s => s.Text == "Unknown citation"));
        Check(payload.DiagnosisItems.First().LineKey == "deid-p1-r1" && detail.Observations.Count == 0);

        foreach (var stale in new[] { Detail("stale", attempt), Detail("verified", Guid.NewGuid()) })
        {
            OcrReviewService.ProjectAiCandidate(stale, candidate, index);
            Check(stale.OcrSources.Count == 0 && stale.ImportantResults.Count == 0);
        }

        CaseReviewDetailDto Detail(string version, Guid id) => new()
        {
            CaseId = "42", MaskedMrn = "local", PublicationVersion = version, OcrAttemptId = id, Pages = payload.Pages,
            RequiredFields = [new() { Key = "reportType", Label = "type" }]
        };
        static AiFindingCandidate Finding(string title, params AiEvidenceLocation[] locations) => new(title, new(locations, []));
        static object Block(int page, string id, string text, int[] bbox) => new { page, block_id = id, text, bbox };
    }

    private static Task Progress()
    {
        const string authorized = "AI_REQUEST_AUTHORIZED";
        var candidate = new StoredAiCandidate(21, 7, Guid.NewGuid(), "publication", "combined", "combined",
            "digest", "model", "prompt", "schema", DateTimeOffset.UtcNow, "VALIDATED", null!, null!, null, null);
        foreach (var (eventCode, mode) in new[] { ("AI_DONE_COMBINED", "combined"), ("AI_DONE_IMAGE", "image"), ("AI_DONE_TEXT", "text") })
        {
            var result = ReviewerAiProgress.Project("COMPLETED", [eventCode, authorized], true,
                candidate with { RequestedMode = mode, ActualMode = mode }, null, true);
            Check(result.States.Values.All(state => state == "Done"));
        }
        var fallback = ReviewerAiProgress.Project("PENDING_REVIEW",
            ["AI_DONE_TEXT_FALLBACK", "AI_TEXT_FALLBACK_AUTHORIZED", authorized], true,
            candidate with { ActualMode = "text", FallbackReason = "AI_IMAGE_INPUT_UNSUPPORTED" }, null, true);
        Check(fallback.States[3] == "Done");

        var noCandidate = ReviewerAiProgress.Project("COMPLETED", ["AI_DONE_COMBINED", authorized], true, null, null, true);
        Check(noCandidate.States[3] == "Failed" && noCandidate.States[4] == "Failed");
        var wrongMode = ReviewerAiProgress.Project("COMPLETED", ["AI_DONE_IMAGE", authorized], true, candidate, null, true);
        Check(wrongMode.States[3] == "Failed");
        var skipped = ReviewerAiProgress.Project("PENDING_REVIEW", [], true, null, null, false);
        Check(skipped.States.Values.All(state => state == "Todo"));
        var consentOnly = ReviewerAiProgress.Project("AI_PARSING", ["AI_CONSENTED"], false, null, null, true);
        Check(consentOnly.States[2] == "Running" && consentOnly.States[3] == "Waiting");

        foreach (var code in new[] { "AI_INVALID_JSON", "AI_SOURCE_CONFLICT", "AI_CANDIDATE_SAVE_FAILED", "AI_API_ERROR" })
        {
            var failed = ReviewerAiProgress.Project("EXCEPTION", [code, "AI_DONE_COMBINED", authorized], true, candidate, null, true);
            Check(failed.States[3] == "Failed" && failed.States[4] == (code == "AI_API_ERROR" ? "Todo" : "Failed"));
        }
        var parsing = ReviewerAiProgress.Project("AI_PARSING", [authorized], true, null, "image", true);
        Check(parsing.States[2] == "Done" && parsing.States[3] == "Running");
        var running = ReviewerAiProgress.Project("AI_PARSING", ["AI_SCHEMA_VALIDATING", authorized], true, null, null, true);
        Check(running.States[3] == "Running" && running.States[4] == "Running");
        var queued = ReviewerAiProgress.Project("AI_QUEUED", ["AI_QUEUED"], false, null, null, true);
        Check(queued.States[2] == "Running" && queued.States[3] == "Waiting");
        return Task.CompletedTask;
    }

    private static void Check(bool result)
    {
        if (!result) throw new InvalidOperationException("Automatic AI assertion failed.");
    }

    private static async Task ExpectFailure(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        { return; }
        throw new InvalidOperationException("An untrusted AI artifact was accepted.");
    }

    private sealed class MockHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private sealed class OptionMonitor : IOptionsMonitor<OpenAiOptions>
    {
        public OpenAiOptions CurrentValue { get; } = new() { Enabled = true };
        public OpenAiOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<OpenAiOptions, string?> listener) => null;
    }

    private sealed class Files : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), $"auto-ai-test-{Guid.NewGuid():N}");
        internal string Directory { get; }
        internal Guid Attempt { get; } = Guid.NewGuid();
        internal OptionMonitor Settings { get; } = new();
        internal AutoAiStore Store { get; }

        internal Files()
        {
            Directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            Store = new(new TestEnvironment(root) { EnvironmentName = "Development" }, new EphemeralDataProtectionProvider(),
                Settings, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Auth:EnableDevelopmentLogin"] = "true" }).Build(), TimeProvider.System);
        }

        internal async Task WritePublication()
        {
            var pngs = Path.Combine(Directory, "result_deidentified_pages");
            var privateDir = Path.Combine(Directory, "private");
            System.IO.Directory.CreateDirectory(pngs);
            System.IO.Directory.CreateDirectory(privateDir);
            var verification = new { passed_automated_checks = true };
            await File.WriteAllTextAsync(Path.Combine(Directory, "result_deidentified.json"), JsonSerializer.Serialize(new
            {
                schema_version = "deid_ocr/v1", deid_status = "AUTO_REDACTED_PENDING_REVIEW", review_status = "PENDING_REVIEW",
                cloud_upload_allowed = false, page_count = 2, verification,
                pages = Enumerable.Range(1, 2).Select(page => new { page, image_file = $"page_{page:D3}.png",
                    image_size = new { width = 1, height = 1 }, verification })
            }));
            foreach (var page in Enumerable.Range(1, 2))
                await File.WriteAllBytesAsync(Path.Combine(pngs, $"page_{page:D3}.png"), Png);
            await File.WriteAllTextAsync(Path.Combine(privateDir, "result_private_record.json"), "{}");
        }

        public ValueTask DisposeAsync()
        {
            System.IO.Directory.Delete(root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
