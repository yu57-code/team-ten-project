using ImagingAI.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using ImagingAI.Web.Models;
using ImagingAI.Web.Services.Api;
using ImagingAI.Web.Services.Mock;
using ImagingAI.Web.Services.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using System.Reflection;
using Microsoft.JSInterop;
using static ImagingAI.Web.Models.AuthApiStatus;
using static ImagingAI.Web.Models.UserRole;

var tests = new List<(string, Func<Task>)>();
void Test(string name, Func<Task> run) => tests.Add((name, run));
Test("formal AI progress maps both APIs to the shared animation, completion and failure markup", async () =>
{
    var js = new FakeRuntime();
    var dashboardType = typeof(ApiCaseService).GetNestedType("ReviewerDashboard", BindingFlags.NonPublic)!;
    var logger = typeof(NullLogger<>).MakeGenericType(dashboardType).GetField("Instance")!.GetValue(null);
    var dashboard = Activator.CreateInstance(dashboardType, js, logger);
    var getCase = dashboardType.GetMethod("GetCaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var upload = new ApiUploadService(js);
    using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
    await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
    var job = new UploadJob { CaseId = "21", FileName = "synthetic.pdf" };

    for (var step = 2; step <= 4; step++)
    {
        var note = $"Processing {step}";
        var items = await GetSteps("Running", note, step);
        var html = await Render(items);
        Check(html.Contains("indeterminate-bar") && html.Contains(note) && !html.Contains("aria-valuenow"));
        Check(items[step].Progress == 0);
    }

    var done = await Render(await GetSteps("Done", "Candidate saved", 4));
    Check(done.Contains("title--done") && done.Contains("Candidate saved") && !done.Contains("indeterminate-bar"));
    var failed = await Render(await GetSteps("Failed", "Source verification failed", 4));
    Check(failed.Contains("desc--fail") && failed.Contains("Source verification failed") && !failed.Contains("indeterminate-bar"));

    var noDetail = new CaseRecord
    {
        CaseId = "21", MaskedMrn = "", UploadedAt = DateTime.UnixEpoch, Status = CaseStatus.Completed, StageIndex = 7
    };
    Check(StepViewBuilder.ForCase(noDetail, true).Skip(2).Take(3).All(stage => stage.State == StageState.Todo && !stage.IsPlanned));
    Check(StepViewBuilder.ForCase(noDetail).Skip(2).Take(3).All(stage => stage.IsPlanned));

    async Task<IReadOnlyList<StepView>> GetSteps(string state, string note, int step)
    {
        var response = JsonSerializer.SerializeToElement(new
        {
            status = 200,
            body = JsonSerializer.Serialize(new
            {
                caseId = "21", maskedMrn = "", reportType = "synthetic", uploadedAt = DateTime.UnixEpoch,
                status = "Processing", statusLabel = "Processing", stageIndex = 2, stageState = "Todo",
                stageStates = new Dictionary<int, string> { [step] = state },
                stageNotes = new Dictionary<int, string> { [step] = note }
            })
        });
        js.Enqueue(response);
        var detail = (Task<CaseRecord?>)getCase.Invoke(dashboard, new object[] { "21", CancellationToken.None })!;
        var overview = StepViewBuilder.ForCase((await detail)!, true);
        js.Enqueue(response);
        job.CaseProgress = await upload.GetProgressAsync(job, default);
        var tracked = StepViewBuilder.ForUpload(job, true);
        Check(overview[step] == tracked[step] && overview[step].Description == note);
        return overview;
    }

    Task<string> Render(IReadOnlyList<StepView> items) => renderer.Dispatcher.InvokeAsync(async () =>
    {
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Items"] = items });
        return (await renderer.RenderComponentAsync<ProcessSteps>(parameters)).ToHtmlString();
    });
});

Test("formal FHIR progress renders local completion as partial and preserves the upload and Mock stages", async () =>
{
    var record = new CaseRecord
    {
        CaseId = "21", MaskedMrn = "", UploadedAt = DateTime.UnixEpoch, Status = CaseStatus.Completed, StageIndex = 7
    };
    Check(StepViewBuilder.ForCase(record, true)[6] is { State: StageState.Todo, IsPlanned: false });
    Check(StepViewBuilder.ForCase(record)[6].IsPlanned);
    record.StageStates[6] = StageState.Partial;
    record.StageNotes[6] = "Bundle validated locally; server pending";
    var items = StepViewBuilder.ForCase(record, true);
    Check(items[5].State == StageState.Done && items[6] is { State: StageState.Partial, IsPlanned: false });
    Check(StepViewBuilder.ForUpload(new UploadJob { CaseId = "21", FileName = "synthetic.pdf", CaseProgress = record }, true).Count == 5);
    using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
    await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
    var html = await renderer.Dispatcher.InvokeAsync(async () =>
    {
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Items"] = new[] { items[6] } });
        return (await renderer.RenderComponentAsync<ProcessSteps>(parameters)).ToHtmlString();
    });
    Check(html.Contains("title--wait") && html.Contains(record.StageNotes[6]) &&
        !html.Contains("title--done") && !html.Contains("indeterminate-bar"));
});

Test("formal dashboard preserves unresolvable and view-only exception responses", async () =>
{
    var js = new FakeRuntime();
    var dashboardType = typeof(ApiCaseService).GetNestedType("ReviewerDashboard", BindingFlags.NonPublic)!;
    var logger = typeof(NullLogger<>).MakeGenericType(dashboardType).GetField("Instance")!.GetValue(null);
    var dashboard = Activator.CreateInstance(dashboardType, js, logger);
    var getCase = dashboardType.GetMethod("GetCaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    foreach (var (status, viewOnly) in new[] { ("Unresolvable", false), ("Exception", true) })
    {
        js.Enqueue(JsonSerializer.SerializeToElement(new
        {
            status = 200,
            body = JsonSerializer.Serialize(new
            {
                caseId = "24", maskedMrn = "", reportType = "synthetic", uploadedAt = DateTime.UnixEpoch,
                status, statusLabel = status, stageIndex = 1, stageState = "Failed", exceptionViewOnly = viewOnly
            })
        }));
        var record = await (Task<CaseRecord?>)getCase.Invoke(dashboard, new object[] { "24", CancellationToken.None })!;
        Check(record is not null && record.Status.ToString() == status && record.ExceptionViewOnly == viewOnly);
        if (!viewOnly)
            Check(StatusStyles.Tone(record!.Status) == BadgeTone.Mute);
    }
});

Test("formal upload conflict codes distinguish mismatch from missing link without exposing identifiers", () =>
{
    var parse = typeof(ApiUploadService)
        .GetMethod("BuildConflictException", BindingFlags.NonPublic | BindingFlags.Static)!;
    foreach (var (code, expected) in new[]
    {
        ("MRN_MISMATCH", UploadConflictType.PatientIdMismatch),
        ("MRN_LINK_MISSING", UploadConflictType.MissingPatientLinkRecord)
    })
    {
        var body = JsonSerializer.Serialize(new
        {
            conflictCode = code, message = "generic",
            existingCaseId = "999", existingMedicalRecordNumber = "synthetic-sensitive"
        });
        var conflict = (UploadConflictException)parse.Invoke(null, [body, "test.pdf", "test-mrn"])!;
        Check(conflict.ConflictType == expected && conflict.ExistingCaseId is null &&
            conflict.ExistingMedicalRecordNumber is null);
    }
    return Task.CompletedTask;
});
Test("review summary distinguishes unknown, zero and nonzero important result counts", () =>
{
    var format = typeof(ImagingAI.Web.Components.Pages.Reviewer.ReviewerReview)
        .GetMethod("FormatImportantResultCount", BindingFlags.NonPublic | BindingFlags.Static)!;
    foreach (var (count, label) in new (int?, string)[]
    {
        (null, "重要結果 —"), (0, "重要結果 0 項"), (4, "重要結果 4 項")
    })
    {
        var summary = new ImagingAI.Web.Services.Interfaces.PendingReviewSummary(
            "1", "—", "Synthetic", null, DateTime.UnixEpoch, count, false);
        var roundTrip = JsonSerializer.Deserialize<ImagingAI.Web.Services.Interfaces.PendingReviewSummary>(
            JsonSerializer.Serialize(summary))!;
        Check(roundTrip.ResultCount == count);
        Check((string?)format.Invoke(null, [roundTrip.ResultCount]) == label);
    }
    return Task.CompletedTask;
});
Test("review edit comparison covers all editable values", () =>
{
    var submissionType = typeof(ImagingAI.Web.Components.Pages.Reviewer.ReviewerReview).Assembly
        .GetType("ImagingAI.Web.Services.ReviewerSubmission", throwOnError: true)!;
    var submission = Activator.CreateInstance(submissionType, nonPublic: true)!;
    var reset = submissionType.GetMethod("Reset")!;
    var hasUnsavedChanges = submissionType.GetMethod("HasUnsavedChanges")!;
    var field = new ExtractedField { Key = "case_summary", Label = "Summary", Value = "Original" };
    var result = new ImportantResult { Key = "diag-1", Title = "Finding", Source = "Page 1" };
    var observation = new ObservationRow { Item = "Synthetic result", Value = "12", Unit = "mm" };
    var detail = new CaseReviewDetail
    {
        CaseId = "1", MaskedMrn = "—", RequiredFields = [field],
        ImportantResults = [result], Observations = [observation]
    };
    reset.Invoke(submission, [detail]);
    bool HasUnsavedChanges() => (bool)hasUnsavedChanges.Invoke(submission, [detail])!;
    field.Value = "Edited";
    Check(HasUnsavedChanges());
    field.Value = "Original";
    result.Confirmed = true;
    Check(HasUnsavedChanges());
    result.Confirmed = false;
    result.Title = "Edited";
    Check(HasUnsavedChanges());
    result.Title = "Finding";
    observation.Value = "13";
    Check(HasUnsavedChanges());
    observation.Value = "12";
    observation.CodeMapped = true;
    Check(HasUnsavedChanges());
    observation.CodeMapped = false;
    detail.Comment = "Edited";
    Check(HasUnsavedChanges());
    detail.Comment = "";
    detail.Version++;
    Check(!HasUnsavedChanges());
    return Task.CompletedTask;
});
var synthetic = "auth-transport-synthetic";
var time = new FixedClock(new DateTimeOffset(2026, 11, 26, 4, 0, 0, TimeSpan.Zero));
var validAdmin = new { userId = 7L, username = "synthetic-admin", activeRoleCode = "SYSTEM_ADMIN" };
var validReviewer = new { userId = 8L, username = "synthetic-reviewer", activeRoleCode = "MEDICAL_REVIEWER" };
var dual = new { state = "roleSelectionRequired", user = (object?)null,
    availableRoleCodes = new[] { "MEDICAL_REVIEWER", "SYSTEM_ADMIN" }, expiresInSeconds = 120 };
static JsonElement Reply(int status, object? body = null, string? retryAfter = null, bool duringCsrf = false) =>
    JsonSerializer.SerializeToElement(new { status, json = body, retryAfter, duringCsrf });
static object Success(object identity) => new { state = "authenticated", user = identity,
    availableRoleCodes = (object?)null, expiresInSeconds = (int?)null };
static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("assertion failed");
}

Test("reviewer activity proxy and pages retain exact GET and reviewer policy", () =>
{
    var gate = typeof(DevAuthWebRegistration).GetMethod("IsAuthProxyRequest",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    const string pattern = "/api/reviewer/audit/{id:long:min(1)}";
    foreach (var (path, route) in new[]
    {
        ("/api/reviewer/history", "/api/reviewer/history"), ("/api/reviewer/audit", "/api/reviewer/audit"),
        ("/api/reviewer/audit/9", pattern)
    })
    {
        Check(Allowed(path, "GET", route));
        Check(!Allowed(path, "POST", route) && !Allowed(path, "HEAD", route));
    }
    Check(!Allowed("/api/reviewer/audit/0", "GET", null));
    Check(!Allowed("/api/reviewer/audit/9/raw", "GET", null));
    foreach (var path in new[] { "/reviewer/history", "/reviewer/audit" })
    {
        var page = DevAuthPagePolicy.Resolve(path, null);
        Check(page.IsOpen && DevAuthPagePolicy.Evaluate(page, new System.Security.Claims.ClaimsPrincipal()) ==
            DevAuthPagePolicy.Decision.LoginRequired);
        Check(DevAuthPagePolicy.Evaluate(page, Principal("MEDICAL_REVIEWER")) == DevAuthPagePolicy.Decision.Allow);
        Check(DevAuthPagePolicy.Evaluate(page, Principal("SYSTEM_ADMIN")) == DevAuthPagePolicy.Decision.Forbidden);
    }
    return Task.CompletedTask;

    bool Allowed(string path, string method, string? route)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        if (route is not null)
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route), 0,
                EndpointMetadataCollection.Empty, null));
        return (bool)gate.Invoke(null, [context.Request])!;
    }

    static System.Security.Claims.ClaimsPrincipal Principal(string role) => new(
        new System.Security.Claims.ClaimsIdentity(
        [
            new(System.Security.Claims.ClaimTypes.NameIdentifier, "7"),
            new(System.Security.Claims.ClaimTypes.Role, role)
        ], DevAuthIdentityHandler.SchemeName));
});

Test("reviewer activity reads server counts and requires the exact approval for FHIR export", async () =>
{
    var js = new FakeRuntime();
    var client = new ReviewerActivityClient(js);
    var history = new ReviewerActivityClient.HistoryItem(9, 8, DateTime.UnixEpoch,
        ReviewerActivityClient.ApprovedAction, "COMPLETED");
    var audit = new ReviewerActivityClient.AuditItem(9, 8, 7, DateTime.UnixEpoch, history.Action, 2);
    var output = new ReviewerStructuredOutputClient.Summary(8, 2, DateTime.UnixEpoch, 7, null, "Synthetic",
        new(true, true, "unconfirmed", "unconfirmed"));
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    void ReplyBody(object value, int status = 200) =>
        js.Enqueue(JsonSerializer.SerializeToElement(new { status, body = JsonSerializer.Serialize(value, options) }));
    ReplyBody(new ReviewerActivityClient.HistoryResponse([history], new(500, 300, 2, 4), true));
    var response = await client.HistoryAsync(HistoryRange.ThisMonth, default);
    Check(response.HasMore && response.Items.Single() == history && response.Stats.Uploads == 500);
    Check((string?)js.Module.Calls.Last().Args[1] == "/api/reviewer/history?range=month");
    ReplyBody(audit);
    Check(await client.DetailAsync(9, default) == audit);
    Check(ReviewerActivityClient.CanExport(history, audit, output));
    Check(!ReviewerActivityClient.CanExport(history, audit with { DataVersion = 3 }, output));
    Check(!ReviewerActivityClient.CanExport(history, audit with { ReportId = 10 }, output));
    Check(!ReviewerActivityClient.CanExport(history, audit with { AuditId = 10 }, output));
    Check(!ReviewerActivityClient.CanExport(history, audit, output with { Fhir = new(true, false, "unconfirmed", "unconfirmed") }));
    ReplyBody(new { }, 401);
    try { await client.DetailAsync(9, default); throw new Exception("Unauthorized detail accepted."); }
    catch (HttpRequestException error) when ((int?)error.StatusCode == 401) { }
});

Test("reviewer activity discards a detail response arriving after cancellation", async () =>
{
    var js = new FakeRuntime();
    var client = new ReviewerActivityClient(js);
    using var oldSelection = new CancellationTokenSource();
    js.Module.Enqueue(() =>
    {
        oldSelection.Cancel();
        return JsonSerializer.SerializeToElement(new
        {
            status = 200,
            body = """{"auditId":9,"reportId":8,"actorId":7,"action":"REVIEW_DRAFT_SAVED","dataVersion":2}"""
        });
    });
    try { await client.DetailAsync(9, oldSelection.Token); throw new Exception("Stale detail accepted."); }
    catch (OperationCanceledException) when (oldSelection.IsCancellationRequested) { }
    js.Enqueue(JsonSerializer.SerializeToElement(new
    {
        status = 200,
        body = """{"auditId":10,"reportId":8,"actorId":7,"action":"REVIEW_DRAFT_SAVED","dataVersion":3}"""
    }));
    Check((await client.DetailAsync(10, default)).AuditId == 10);
});

Test("structured outputs allow only three exact proxy GETs and the page requires a reviewer", () =>
{
    const string root = "/api/reviewer/structured-outputs";
    var gate = typeof(DevAuthWebRegistration).GetMethod("IsAuthProxyRequest",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    var paths = new[]
    {
        (root, root),
        (root + "/8", root + "/{reportId:long:min(1)}"),
        (root + "/8/versions/2/fhir", root + "/{reportId:long:min(1)}/versions/{version:int:min(1)}/fhir")
    };
    foreach (var (path, pattern) in paths)
    {
        Check(Allowed(path, "GET", pattern));
        foreach (var method in new[] { "POST", "PUT", "DELETE", "HEAD" })
            Check(!Allowed(path, method, pattern));
    }
    Check(!Allowed(root + "/0", "GET", null));
    Check(!Allowed(root + "/8/versions/0/fhir", "GET", null));
    Check(!Allowed("/api/ocr/reviews/completed", "GET", null));
    Check(!Allowed("/api/ocr/reviews/8/fhir", "GET", null));
    var page = DevAuthPagePolicy.Resolve("/reviewer/structured-data", null);
    Check(page.IsOpen && DevAuthPagePolicy.Evaluate(page, new System.Security.Claims.ClaimsPrincipal()) ==
        DevAuthPagePolicy.Decision.LoginRequired);
    Check(DevAuthPagePolicy.Evaluate(page, Principal("MEDICAL_REVIEWER")) == DevAuthPagePolicy.Decision.Allow);
    Check(DevAuthPagePolicy.Evaluate(page, Principal("SYSTEM_ADMIN")) == DevAuthPagePolicy.Decision.Forbidden);
    return Task.CompletedTask;

    static System.Security.Claims.ClaimsPrincipal Principal(string role) => new(
        new System.Security.Claims.ClaimsIdentity(
        [
            new(System.Security.Claims.ClaimTypes.NameIdentifier, "7"),
            new(System.Security.Claims.ClaimTypes.Role, role)
        ], DevAuthIdentityHandler.SchemeName));

    bool Allowed(string path, string method, string? matchedRoute)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        if (matchedRoute is not null)
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
                RoutePatternFactory.Parse(matchedRoute), 0, EndpointMetadataCollection.Empty, null));
        return (bool)gate.Invoke(null, [context.Request])!;
    }
});
Test("structured output reads bind FHIR to the selected detail and reject version changes", async () =>
{
    var js = new FakeRuntime();
    var client = new ReviewerStructuredOutputClient(js);
    var row = new ReviewerStructuredOutputClient.Summary(8, 2, DateTime.UnixEpoch, 7, null, "Synthetic");
    var detail = new ReviewerStructuredOutputClient.Detail(row,
        JsonSerializer.SerializeToElement(new { reportId = 8 }),
        new(true, true, "unconfirmed", "unconfirmed"));
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    void ReplyBody(object value, int status = 200) =>
        js.Enqueue(JsonSerializer.SerializeToElement(new { status, body = JsonSerializer.Serialize(value, options) }));
    ReplyBody(new[] { row });
    Check((await client.ListAsync(default)).Single() == row);
    ReplyBody(detail);
    var selected = await client.DetailAsync(row, default);
    Check(selected.Fhir.ExternalSynchronization == "unconfirmed" && selected.Fhir.TwCoreValidation == "unconfirmed");
    ReplyBody(new { resourceType = "Bundle" });
    Check(await client.FhirAsync(selected, default) is not null);
    Check((string?)js.Module.Calls.Last().Args[1] == "/api/reviewer/structured-outputs/8/versions/2/fhir");
    var approvedLookup = typeof(ReviewerStructuredOutputClient)
        .GetMethod("ApprovedDetailAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    ReplyBody(detail with { Summary = row with { Version = 4 } });
    var approved = await (Task<ReviewerStructuredOutputClient.Detail>)approvedLookup.Invoke(client, [8L, CancellationToken.None])!;
    Check((string?)js.Module.Calls.Last().Args[1] == "/api/reviewer/structured-outputs/8");
    ReplyBody(new { resourceType = "Bundle" });
    Check(await client.FhirAsync(approved, default) is not null);
    Check((string?)js.Module.Calls.Last().Args[1] == "/api/reviewer/structured-outputs/8/versions/4/fhir");
    Check(await client.FhirAsync(selected with { Fhir = new(false, false, "unconfirmed", "unconfirmed") }, default) is null);
    ReplyBody(detail with { Summary = row with { Version = 3 } });
    try { await client.DetailAsync(row, default); throw new Exception("Unexpected version accepted."); }
    catch (InvalidDataException) { }
    foreach (var status in new[] { 401, 403, 404, 503 })
    {
        ReplyBody(new { }, status);
        try { await client.DetailAsync(row, default); throw new Exception("Failed response accepted."); }
        catch (HttpRequestException error) when ((int?)error.StatusCode == status) { }
    }
    ReplyBody(Array.Empty<object>());
    Check((await client.ListAsync(default)).Count == 0);
});

Test("structured summary keeps FHIR evidence separate and leaves absent identity fields unset", async () =>
{
    var js = new FakeRuntime();
    var client = new ReviewerStructuredOutputClient(js);
    js.Enqueue(JsonSerializer.SerializeToElement(new
    {
        status = 200,
        body = """[{"reportId":8,"version":2,"reviewerId":7,"fhir":{"savedLocally":true,"basicBundleFormatValid":true,"twCoreValidation":"unconfirmed","externalSynchronization":"unconfirmed"}}]"""
    }));
    var row = (await client.ListAsync(default)).Single();
    Check(row.MaskedMrn is null && row.ReviewerDisplayName is null &&
        row.Fhir is { SavedLocally: true, BasicBundleFormatValid: true,
            TwCoreValidation: "unconfirmed", ExternalSynchronization: "unconfirmed" });
});

Test("formal overview only selects pending from the explicit reviewer query", () =>
{
    var matcher = typeof(ImagingAI.Web.Components.Pages.Reviewer.ReviewerOverview)
        .GetMethod("HasPendingFilter", BindingFlags.NonPublic | BindingFlags.Static)!;
    bool Pending(string path) => (bool)matcher.Invoke(null, [new Uri("https://localhost:7018" + path)])!;
    Check(Pending("/reviewer?pending=true"));
    Check(!Pending("/reviewer"));
    Check(!Pending("/reviewer?pending=false"));
    Check(!Pending("/reviewer?pending=true&pending=false"));
    Check(!Pending("/reviewer/review/8?pending=true"));
    return Task.CompletedTask;
});

Test("formal review proxy only accepts resolved review routes and exact HTTP methods", () =>
{
    var gate = typeof(DevAuthWebRegistration).GetMethod("IsAuthProxyRequest",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    const string pattern = "/api/ocr/reviews/{caseId:long:min(1)}";
    foreach (var (action, method) in new[] { ("draft", "PUT"), ("submit", "POST"), ("return", "POST") })
    {
        var route = $"{pattern}/{action}";
        Check(Allowed($"/api/ocr/reviews/8/{action}", method, route));
        Check(!Allowed($"/api/ocr/reviews/8/{action}", "GET", route));
        Check(!Allowed($"/api/ocr/reviews/0/{action}", method, null));
        Check(!Allowed($"/api/ocr/reviews/abc/{action}", method, null));
    }
    Check(Allowed("/api/ocr/reviews/8", "GET", pattern));
    Check(Allowed("/api/auth/me", "GET", null));
    Check(!Allowed("/api/ocr/reviews/8/export", "POST", $"{pattern}/export"));
    return Task.CompletedTask;

    bool Allowed(string path, string method, string? matchedRoute)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        if (matchedRoute is not null)
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
                RoutePatternFactory.Parse(matchedRoute), 0, EndpointMetadataCollection.Empty, null));
        return (bool)gate.Invoke(null, [context.Request])!;
    }
});

Test("prerender avoids JavaScript entirely", async () =>
{
    var js = new FakeRuntime();
    await using var svc = new ApiAuthService(js);
    Check((await svc.MeAsync()).Status == BrowserInteropUnavailable && js.Imports == 0);
    Check((await svc.LoginAsync("test", "demo")).Status == BrowserInteropUnavailable && js.Imports == 0);
});
Test("csrf parsed, never serialized or printed by result", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, new { requestToken = synthetic }));
    await using var svc = Start(js);
    var r = await svc.GetCsrfAsync();
    Check(r.Status == CsrfReady && r.CsrfToken?.Value == synthetic &&
          !JsonSerializer.Serialize(r).Contains(synthetic) && !r.ToString().Contains(synthetic) &&
          js.Module.Calls.Single().Name == "getCsrf");
});
Test("single-role login identity and logout", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, Success(validAdmin)));
    js.Enqueue(Reply(204));
    await using var svc = Start(js);
    var r = await svc.VerifyOtpAsync(default);
    Check(r.Status == Authenticated && r.Identity is { UserId: 7, ActiveRole: SYSTEM_ADMIN } &&
          r.AvailableRoles is null && r.ExpiresInSeconds is null);
    Check((await svc.LogoutAsync()).Status == LoggedOut);
    Check(js.Imports == 1 && js.Module.Calls.Select(c => c.Name).SequenceEqual(new[] { "verifyOtp", "logout" }));
});
Test("dual roles are pending and selection sends only exact role", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, dual));
    js.Enqueue(Reply(200, Success(validReviewer)));
    await using var svc = Start(js);
    var r = await svc.VerifyOtpAsync(default);
    Check(r.Status == RoleSelectionRequired && r.Identity is null && r.ExpiresInSeconds == 120 &&
          r.AvailableRoles!.SequenceEqual(new[] { MEDICAL_REVIEWER, SYSTEM_ADMIN }));
    Check((await svc.SelectRoleAsync((UserRole)999)).Status == RoleNotAllowed);
    Check((await svc.SelectRoleAsync(MEDICAL_REVIEWER)).Identity?.ActiveRole == MEDICAL_REVIEWER);
    var call = js.Module.Calls.Last();
    Check(call.Name == "selectRole" && call.Args.Length == 1 && Equals(call.Args[0], "MEDICAL_REVIEWER"));
    Check((await svc.SelectRoleAsync(SYSTEM_ADMIN)).Status == InvalidRoleSelection);
    Check(js.Module.Calls.Count == 2);
});
Test("reject role response that contradicts submitted selection", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, dual));
    js.Enqueue(Reply(200, Success(validReviewer)));
    await using var svc = Start(js);
    _ = await svc.VerifyOtpAsync(default);
    Check((await svc.SelectRoleAsync(SYSTEM_ADMIN)).Status == ProtocolError);
});
Test("losing selection response cannot re-submit pending challenge", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, dual));
    js.Enqueue(JsonSerializer.SerializeToElement(new { transportError = "network_error" }));
    await using var svc = Start(js);
    _ = await svc.VerifyOtpAsync(default);
    Check((await svc.SelectRoleAsync(SYSTEM_ADMIN)).Status == NetworkError);
    Check((await svc.SelectRoleAsync(SYSTEM_ADMIN)).Status == InvalidRoleSelection);
    Check(js.Module.Calls.Count(x => x.Name == "selectRole") == 1);
});
Test("user A pending state does not authorize user B", async () =>
{
    var firstRuntime = new FakeRuntime();
    firstRuntime.Enqueue(Reply(200, dual));
    var secondRuntime = new FakeRuntime();
    await using var first = Start(firstRuntime);
    await using var second = Start(secondRuntime);
    _ = await first.VerifyOtpAsync(default);
    Check((await second.SelectRoleAsync(SYSTEM_ADMIN)).Status == InvalidRoleSelection && secondRuntime.Imports == 0);
});
Test("me uses correct browser export and strict role", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, validReviewer));
    await using var svc = Start(js);
    Check((await svc.MeAsync()).Identity?.ActiveRole == MEDICAL_REVIEWER && js.Module.Calls.Single().Name == "me");
});
foreach (var bad in new object[] { "Admin", "Reviewer", "system_admin", "UNKNOWN", 2 })
{
    var badRole = bad;
    Test("unknown/legacy/numeric role rejected " + badRole, async () =>
    {
        var js = new FakeRuntime();
        js.Enqueue(Reply(200, Success(new { userId = 1, username = "synthetic", activeRoleCode = badRole })));
        await using var svc = Start(js);
        Check((await svc.LoginAsync("test", synthetic)).Status == ProtocolError);
    });
}
Test("unknown role in pending array is rejected", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, new { state = "roleSelectionRequired",
        availableRoleCodes = new object[] { "SYSTEM_ADMIN", 1 }, expiresInSeconds = 120 }));
    await using var svc = Start(js);
    Check((await svc.LoginAsync("test", synthetic)).Status == ProtocolError);
});
Test("duplicate or mixed-state pending result is rejected", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, new { state = "roleSelectionRequired",
        availableRoleCodes = new[] { "SYSTEM_ADMIN", "SYSTEM_ADMIN" }, expiresInSeconds = 120 }));
    js.Enqueue(Reply(200, new { state = "roleSelectionRequired", user = validAdmin,
        availableRoleCodes = new[] { "SYSTEM_ADMIN", "MEDICAL_REVIEWER" }, expiresInSeconds = 120 }));
    await using var svc = Start(js);
    Check((await svc.LoginAsync("test", synthetic)).Status == ProtocolError);
    Check((await svc.LoginAsync("test", synthetic)).Status == ProtocolError);
});
Test("malformed JSON envelope cannot become success", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, null));
    js.Enqueue(Reply(200, "not-json-object"));
    js.Enqueue(Reply(200, new { requestToken = " " }));
    await using var svc = Start(js);
    Check((await svc.LoginAsync("test", synthetic)).Status == ProtocolError);
    Check((await svc.MeAsync()).Status == ProtocolError);
    Check((await svc.GetCsrfAsync()).Status == ProtocolError);
});
Test("unsafe browser integer identifier is rejected", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, new { userId = 9007199254740992L, username = "test", activeRoleCode = "SYSTEM_ADMIN" }));
    await using var svc = Start(js);
    Check((await svc.MeAsync()).Status == ProtocolError);
});
foreach (var (http, code, outcome) in new (int, string?, AuthApiStatus)[]
{
    (400, "invalid_request", InvalidRequest), (400, "invalid_csrf", InvalidCsrf),
    (401, "invalid_credentials", InvalidCredentials), (401, "invalid_session", InvalidSession),
    (401, "invalid_role_selection", InvalidRoleSelection), (401, null, Unauthorized),
    (403, "logout_required", LogoutRequired), (403, "role_not_allowed", RoleNotAllowed), (403, null, Forbidden),
    (404, "not_found", NotFound), (429, "rate_limited", RateLimited),
    (503, "account_store_unavailable", ServiceUnavailable), (503, "session_store_unavailable", ServiceUnavailable),
    (503, null, ServiceUnavailable), (502, null, ProxyError)
})
{
    Test($"HTTP status {http} {code ?? "no code"}", async () =>
    {
        var js = new FakeRuntime();
        js.Enqueue(Reply(http, code is null ? null : new { code }, http == 429 ? "17" : null));
        await using var svc = Start(js);
        var r = await svc.MeAsync();
        Check(r.Status == outcome && r.HttpStatus == http && r.ErrorCode == code && r.Identity is null &&
              (http != 429 || r.RetryAfter == TimeSpan.FromSeconds(17)));
    });
}
Test("Retry-After HTTP date uses server interval", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(429, new { code = "rate_limited" }, time.GetUtcNow().AddSeconds(45).ToString("r")));
    await using var svc = new ApiAuthService(js, time);
    svc.EnableBrowserInterop();
    Check((await svc.MeAsync()).RetryAfter == TimeSpan.FromSeconds(45));
});
Test("unknown error code and details are never surfaced", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(503, new { code = synthetic, detail = synthetic }));
    await using var svc = Start(js);
    var r = await svc.MeAsync();
    Check(r.Status == ServiceUnavailable && r.ErrorCode is null && !r.ToString().Contains(synthetic));
});
Test("only actual logout 204 is accepted", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, new { state = "authenticated" }));
    js.Enqueue(Reply(204, duringCsrf: true));
    js.Enqueue(Reply(400, new { code = "invalid_csrf" }));
    js.Enqueue(Reply(401, new { code = "invalid_session" }));
    js.Enqueue(Reply(503, new { code = "account_store_unavailable" }));
    js.Enqueue(JsonSerializer.SerializeToElement(new { transportError = "network_error" }));
    js.Enqueue(Reply(204));
    await using var svc = Start(js);
    foreach (var expected in new[] { ProtocolError, ProtocolError, InvalidCsrf, InvalidSession, ServiceUnavailable, NetworkError, LoggedOut })
        Check((await svc.LogoutAsync()).Status == expected);
});
Test("redirect and network error do not become authenticated", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(JsonSerializer.SerializeToElement(new { transportError = "protocol_error" }));
    js.Enqueue(JsonSerializer.SerializeToElement(new { transportError = "network_error" }));
    await using var svc = Start(js);
    Check((await svc.LoginAsync("test", synthetic)).Status == ProtocolError);
    Check((await svc.LoginAsync("test", synthetic)).Status == NetworkError);
    Check(js.Module.Calls.Count == 2);
});
Test("module is lazy, reused, disposed once, and unavailable after disposal", async () =>
{
    var js = new FakeRuntime();
    js.Enqueue(Reply(200, validAdmin));
    js.Enqueue(Reply(200, validAdmin));
    var svc = Start(js);
    Check(js.Imports == 0);
    _ = await svc.MeAsync();
    _ = await svc.MeAsync();
    await svc.DisposeAsync();
    await svc.DisposeAsync();
    Check(js.Imports == 1 && js.ImportPath == "./js/devAuth.js" && js.Module.Disposals == 1 &&
          (await svc.MeAsync()).Status == BrowserInteropUnavailable);
});
Test("JS disconnect during operation and disposal does not escape", async () =>
{
    var js = new FakeRuntime();
    js.Module.DisconnectOnDispose = true;
    js.Module.Enqueue(() => throw new JSDisconnectedException("private synthetic message"));
    await using var svc = Start(js);
    var r = await svc.MeAsync();
    Check(r.Status == NetworkError && r.Identity is null && !r.ToString().Contains("private"));
});
Test("mock credentials, OTP, role, logout and guest remain intact", async () =>
{
    var auth = new MockAuthService(new MockDataStore());
    Check((await auth.ValidateCredentialsAsync("synthetic-user", synthetic)).Succeeded);
    Check((await auth.VerifyMfaAsync("123456")).Succeeded);
    Check((await auth.CompleteSignInAsync(MEDICAL_REVIEWER)).Role == MEDICAL_REVIEWER &&
          auth.CurrentUser is { MfaEnabled: true });
    await auth.SignOutAsync();
    Check(auth.CurrentUser is null && auth.GetDemoUser(SYSTEM_ADMIN).Role == SYSTEM_ADMIN);
});

var failed = 0;
foreach (var (name, run) in tests)
{
    try { await run(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error.GetType().Name}"); }
}
Console.WriteLine($"CSharp tests={tests.Count} passed={tests.Count - failed} failed={failed}");
return failed == 0 ? 0 : 1;

static ApiAuthService Start(FakeRuntime js)
{
    var service = new ApiAuthService(js);
    service.EnableBrowserInterop();
    return service;
}
sealed class FixedClock(DateTimeOffset time) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => time;
}
sealed class FakeRuntime : IJSRuntime
{
    public FakeModule Module { get; } = new();
    public int Imports { get; private set; }
    public string? ImportPath { get; private set; }
    public void Enqueue(JsonElement r) => Module.Enqueue(() => r);

    public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
        InvokeAsync<T>(identifier, default, args);
    public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        if (identifier != "import") throw new InvalidOperationException();
        Imports++;
        ImportPath = (string?)args?.Single();
        return ValueTask.FromResult((T)(object)Module);
    }
}
sealed class FakeModule : IJSObjectReference
{
    private readonly Queue<Func<JsonElement>> replies = new();
    public List<(string Name, object?[] Args)> Calls { get; } = [];
    public bool DisconnectOnDispose { get; set; }
    public int Disposals { get; private set; }
    public void Enqueue(Func<JsonElement> reply) => replies.Enqueue(reply);
    public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
        InvokeAsync<T>(identifier, default, args);
    public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add((identifier, args ?? []));
        var reply = replies.Dequeue()();
        return ValueTask.FromResult(typeof(T) == typeof(JsonElement)
            ? (T)(object)reply : reply.Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
    }
    public ValueTask DisposeAsync()
    {
        Disposals++;
        if (DisconnectOnDispose) throw new JSDisconnectedException("test");
        return ValueTask.CompletedTask;
    }
}

