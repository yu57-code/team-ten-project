using System.Net;
using System.Text.Json;
using ImagingAI.Web.Components.Pages.Reviewer;
using ImagingAI.Web.Models;
using ImagingAI.Web.Services;
using ImagingAI.Web.Services.Api;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor.Services;

internal static class ReviewerSubmissionTests
{
    internal static void Register(Action<string, Func<Task>> test)
    {
        test("Rendered review preserves source labels and uses a five-column Observation table", async () =>
        {
            foreach (var multipage in new[] { false, true })
            {
                var detail = new Fixture(alreadySaved: true).Visible;
                detail.Pages.Add(new(1, []));
                if (multipage) detail.Pages.Add(new(2, []));
                detail.ImportantResults[0] = new()
                {
                    Key = "finding", Source = "GPT 待確認・第 1 頁", Title = "finding",
                    Significance = Significance.Undetermined
                };
                detail.Observations[0] = new()
                {
                    Key = "hr-a", Item = "HR", Unit = "BPM", Value = "69", SourcePage = 1,
                    AiSourceNote = "GPT 候選與地端值一致・待確認"
                };
                detail.Observations[1] = new()
                {
                    Key = "spo2", Item = "SpO2", Unit = "%", Value = "96", SourcePage = 1,
                    AiSourceNote = "地端 OCR 座標配對・待確認"
                };
                detail.Observations.Add(new()
                {
                    Key = "edited", Item = "score", Unit = "", Value = "22", OriginalValue = "21",
                    AiSourceNote = "GPT 來源可核對・待確認"
                });
                detail.AiSuggestions.Add(new("未採用候選", "hidden candidate content", [1], "fixture"));
                await WithReviewRenderer(detail, (renderer, _) =>
                {
                    Check(renderer.ContainsText("69 BPM") && renderer.ContainsText("96 %") &&
                        renderer.ContainsText("數值／單位") && renderer.ContainsText("標準編碼"), "visible Observation fields changed");
                    Check(renderer.ContainsText("AI 擷取・OCR 數值一致") && renderer.ContainsText("地端 OCR 座標配對") &&
                        renderer.ContainsText("人工修正"), "AI, OCR or edited source was mislabeled");
                    Check(renderer.ContainsText("AI 擷取・第 1 頁") == multipage &&
                        renderer.HasAttribute("aria-label", "HR，第 1 頁") == multipage, "page labels did not follow document page count");
                    foreach (var label in new[] { "GPT 待確認", "待判定", "信心 —", "參考範圍", "旗標", "待確認資料與來源", "hidden candidate content" })
                        Check(!renderer.ContainsText(label), $"unexpected review label: {label}");
                    Check(renderer.HasAttribute("aria-label", "編輯 HR"), "Observation edit action is missing");
                    return Task.CompletedTask;
                });
            }
        });
        test("Rendered review uses one plain-language source warning and distinguishes unverified drafts", async () =>
        {
            var detail = new Fixture().Visible;
            detail.AiSuggestions.Add(new("開發人工覆核警告", "地端可辨識 8 列", [1], "fixture"));
            detail.AiSuggestions.Add(new("開發人工覆核警告", "引用完整涵蓋 2 列", [1], "fixture"));
            await WithReviewRenderer(detail, (renderer, _) =>
            {
                const string message = "部分 AI 擷取內容尚未完成自動來源驗證，請人工核對原始報告。";
                Check(renderer.CountText(message) == 1 && !renderer.ContainsText("地端可辨識") &&
                    !renderer.ContainsText("引用完整涵蓋"), "source details were repeated in the rendered review");
                Check(renderer.SubmitEnabled() && renderer.ContainsText("送出前會儲存並驗證草稿") &&
                    !renderer.ContainsText("覆核條件已完成"), "unverified draft status or button was incorrect");
                return Task.CompletedTask;
            });
        });
        test("Rendered AI summary keeps one review instruction and no technical warning duplicate", async () =>
        {
            var detail = new Fixture(alreadySaved: true).Visible;
            const string text = "The report records its examination and measurements.";
            var index = detail.RequiredFields.FindIndex(field => field.Key == "case_summary");
            detail.RequiredFields[index] = new()
            {
                Key = "case_summary", Label = "摘要／結論", Kind = FieldKind.TextArea,
                Hint = "僅供草稿覆核，來源證據不足", Value = text
            };
            detail.ReviewedSummary = text;
            detail.AiSuggestions.Add(new("開發摘要覆核警告", "自動語意或 OCR 定位未完成", [1], "fixture"));
            await WithReviewRenderer(detail, (renderer, _) =>
            {
                Check(renderer.ContainsText("AI 生成") && renderer.CountText("以上內容由 AI 生成，請核對原始報告後確認。") == 1 &&
                    renderer.ContainsText("已核對摘要／結論") && !renderer.ContainsText("來源證據不足") &&
                    !renderer.ContainsText("自動語意或 OCR 定位未完成") && renderer.SubmitEnabled(),
                    "AI summary instruction, quiet warning or existing submit control was lost");
                return Task.CompletedTask;
            });
        });
        test("Reviewer submit ignores manual warning suggestions and blocks an empty approval", () =>
        {
            var fixture = new Fixture(alreadySaved: true);
            fixture.Visible.AiSuggestions.Add(new("開發人工覆核警告", "已人工核對", [1], "合成病例"));
            Check(fixture.Submission.GetBlockers(fixture.Visible, formal: true).Count == 0,
                "a manual warning disabled the submit button");
            fixture.Visible.ImportantResults.Clear();
            fixture.Visible.Observations.Clear();
            fixture.Visible.RequiredFields.Single(field => field.Key == "case_summary").Value = "【GPT 摘要】";
            fixture.Visible.ReviewedSummary = "【GPT 摘要】";
            Check(fixture.Submission.GetBlockers(fixture.Visible, formal: true)
                .SequenceEqual(["尚無採用的檢查數值、重要結果或結論。"]), "empty formal approval was allowed");
            return Task.CompletedTask;
        });
        test("Reviewer Submit click saves, verifies and approves an unsaved draft", async () =>
        {
            var fixture = new Fixture();
            Check(fixture.Submission.GetBlockers(fixture.Visible, formal: true).Count == 0, "unsaved edits disabled submit");
            Check((await fixture.Click()).Succeeded && fixture.Visible.Status == CaseStatus.Completed, "direct approval failed");
            Check(fixture.Calls.SequenceEqual(["save:4", "reload:42", "submit:5"]), "wrong write sequence");
            Check(fixture.Progress.SequenceEqual(["正在儲存覆核資料……", "正在驗證資料版本與來源……", "正在送出審核並轉換 FHIR……"]),
                "progress differs from the executed stages");
        });
        test("Rendered ReviewerReview Submit button saves implicitly and respects a backend approval block", async () =>
        {
            foreach (var approvalBlock in new[] { null, "摘要／結論含無法與已採用資料核對的內容。" })
            {
                var api = new ReviewJs(approvalBlock, new Fixture().Visible);
                await using var services = new ServiceCollection().AddLogging().AddMudServices()
                    .AddSingleton<IJSRuntime>(api).AddSingleton<NavigationManager, ReviewNavigation>()
                    .AddScoped<ApiCaseService.ReviewerDashboard>().AddScoped<ApiNavBadgeService.ReviewerDashboardBadges>()
                    .AddScoped<BrowserDownloadService>().BuildServiceProvider();
                await using var renderer = new ReviewRenderer(services, services.GetRequiredService<ILoggerFactory>());
                try
                {
                    await renderer.Dispatcher.InvokeAsync(async () =>
                    {
                        await renderer.Load();
                        await renderer.ChangeStudyNumber("S-43");
                        Check(renderer.SubmitEnabled(), "dirty draft disabled the rendered Submit button");
                        api.Calls.Clear();
                        await renderer.ClickSubmit();
                        if (approvalBlock is null)
                            Check(api.Calls.Take(3).SequenceEqual(["draft", "read-detail", "submit"]) &&
                                api.Submitted is { Version: 5 } && api.Submitted.RequiredFields[0].Value == "S-43",
                                "rendered button did not submit the freshly verified draft");
                        else
                            Check(api.Calls.SequenceEqual(["draft", "read-detail"]) && !renderer.SubmitEnabled() &&
                                renderer.ContainsText(approvalBlock), "rendered button ignored or hid backend approval block");
                    });
                }
                catch (Exception error)
                {
                    Console.WriteLine($"Rendered review fixture failure: {error.GetBaseException().Message}");
                    throw;
                }
            }
        });
        test("Reviewer Submit click reuses the same verified draft without saving again", async () =>
        {
            var fixture = new Fixture(alreadySaved: true);
            Check((await fixture.Click()).Succeeded, "saved draft did not submit");
            Check(fixture.Calls.SequenceEqual(["submit:4"]), "duplicate draft or reload");
        });
        test("Rendered important result uses one confirmation and repairs incomplete old drafts only on click", async () =>
        {
            var detail = new Fixture(alreadySaved: true).Visible;
            detail.ImportantResults[0] = new()
            {
                Key = "finding", Source = "fixture", Title = "finding", ProjectionOnly = true,
                Confirmed = true, ReviewedTitle = "finding", EvidenceReviewed = false
            };
            await WithReviewRenderer(detail, async (renderer, api) =>
            {
                Check(!renderer.ResultChecked() && !renderer.SubmitEnabled() &&
                    renderer.ContainsText("原確認未完成") && !api.Calls.Contains("draft"),
                    "old draft appeared confirmed or was written on load");
                await renderer.ClickButton("修正");
                Check(!renderer.HasCheckboxLabel("已核對完整來源"), "edit mode retained the second checkbox");
                await renderer.ClickButton("完成");
                Check(!renderer.ResultChecked(), "closing edit auto-confirmed an old draft");
                await renderer.SetResultChecked(true);
                Check(renderer.ResultChecked() && renderer.SubmitEnabled(), "one click did not complete confirmation");
                api.Calls.Clear();
                await renderer.ClickSubmit();
                Check(api.Calls.Take(3).SequenceEqual(["draft", "read-detail", "submit"]) &&
                    api.Submitted?.ImportantResults[0] is { Confirmed: true, EvidenceReviewed: true, ReviewedTitle: "finding" },
                    "combined confirmation was not saved, reloaded and submitted");
            });
        });
        test("Rendered single checkbox resets on uncheck, edit and rejection while keeping Observation linkage", async () =>
        {
            var detail = new Fixture(alreadySaved: true).Visible;
            detail.ImportantResults[0] = new()
            {
                Key = "finding", Source = "fixture", Title = "finding", ProjectionOnly = true,
                Confirmed = true, EvidenceReviewed = true, ReviewedTitle = "finding"
            };
            detail.ImportantResults.Add(new()
            {
                Key = "linked", Source = "fixture", Title = "HR 69 BPM", MeasurementKey = "hr", ProjectionOnly = true,
                Confirmed = true, ReviewedTitle = "HR 69 BPM"
            });
            await WithReviewRenderer(detail, async (renderer, api) =>
            {
                await renderer.ClickButton("修正");
                await renderer.ClickButton("完成");
                await renderer.ClickButton("儲存草稿");
                Check(api.SavedDraft?.ImportantResults[0] is { Confirmed: true, EvidenceReviewed: true, ReviewedTitle: "finding" },
                    "finishing without changes cleared confirmation");
                await renderer.SetResultChecked(false);
                await renderer.ClickButton("儲存草稿");
                Check(api.SavedDraft?.ImportantResults[0] is { Confirmed: false, EvidenceReviewed: false, ReviewedTitle: null },
                    "uncheck did not clear the flags");
                await renderer.SetResultChecked(true);
                await renderer.ClickButton("修正");
                await renderer.ChangeFinding("corrected");
                await renderer.ClickButton("完成");
                await renderer.ClickButton("儲存草稿");
                Check(!renderer.ResultChecked() && !renderer.SubmitEnabled() &&
                    api.SavedDraft is { ReviewedSummary: null } &&
                    api.SavedDraft.ImportantResults[0] is { Title: "corrected", Confirmed: false, EvidenceReviewed: false, ReviewedTitle: null },
                    "editing did not invalidate the current decision and summary");
                await renderer.SetResultChecked(true);
                await renderer.ClickButton("修正");
                await renderer.ClickButton("不採用此筆資料");
                await renderer.ClickButton("完成");
                await renderer.SetResultChecked(false, index: 1);
                await renderer.ClickButton("儲存草稿");
                Check(api.SavedDraft?.ImportantResults[0] is { Rejected: true, Confirmed: false, EvidenceReviewed: false, ReviewedTitle: null } &&
                    api.SavedDraft.ImportantResults[1] is { Confirmed: false, ReviewedTitle: null } &&
                    api.SavedDraft.Observations[0] is { Confirmed: false, ReviewedValue: null },
                    "rejecting a finding or unchecking the linked finding lost decision coherence");
                await renderer.SetResultChecked(true, index: 1);
                await renderer.ClickButton("儲存草稿");
                Check(api.SavedDraft?.ImportantResults[1] is { Confirmed: true, EvidenceReviewed: false, ReviewedTitle: "HR 69 BPM" } &&
                    api.SavedDraft.Observations[0] is { Confirmed: true, ReviewedValue: "69" } && api.SavedDraft.Observations[1].Rejected,
                    "linked confirmation did not preserve the selected Observation");
            });
        });
        test("Reviewer Submit click stops at a failed draft save", async () =>
        {
            var fixture = new Fixture { SaveFailure = "草稿來源已變更" };
            Check(!(await fixture.Click()).Succeeded && fixture.Submission.Error == fixture.SaveFailure &&
                fixture.Calls.SequenceEqual(["save:4"]) && fixture.Visible.Observations[0].Value == "70", "save failure continued or lost edits");
        });
        test("Rendered conflicted draft can be rebuilt manually before it can submit", async () =>
        {
            var detail = Copy(new Fixture().Visible, conflict: true);
            var finding = detail.ImportantResults[0];
            finding.Confirmed = false;
            finding.ReviewedTitle = null;
            await WithReviewRenderer(detail, async (renderer, api) =>
            {
                Check(renderer.ContainsText("原草稿已保留") && !renderer.ResultChecked() &&
                    !renderer.SubmitEnabled() && api.Calls.SequenceEqual(["read-detail"]),
                    "opening the conflicted draft carried over confirmation or started a write");
                await renderer.SetResultChecked(true);
                await renderer.ChangeStudyNumber("S-CURRENT");
                Check(!renderer.SubmitEnabled(), "confirmation bypassed the source conflict");
                api.Calls.Clear();
                await renderer.ClickButton("儲存草稿");
                Check(api.Calls.SequenceEqual(["draft", "read-detail"]) &&
                    api.SavedDraft is { Version: 4, DraftSourceConflict: true } &&
                    api.SavedDraft.RequiredFields[0].Value == "S-CURRENT" && renderer.SubmitEnabled(),
                    "manual recovery did not save current edits and verify the replacement before enabling submit");
                api.Calls.Clear();
                await renderer.ClickSubmit();
                Check(api.Calls.Take(1).SequenceEqual(["submit"]) &&
                    api.Submitted is { Version: 5, ReviewDraftVerified: true, DraftSourceConflict: false },
                    "approval did not use the verified replacement version");
            });
        });
        test("Conflict recovery stays blocked until a verified replacement is reloaded", async () =>
        {
            var fixture = new Fixture(conflict: true) { AlterReload = detail => Copy(detail, verified: false) };
            Check(!(await fixture.ClickRaw(submit: false))!.Succeeded &&
                fixture.Visible.DraftSourceConflict && fixture.Submission.NeedsVerification &&
                fixture.Calls.SequenceEqual(["save:4", "reload:42"]), "unverified recovery cleared the conflict");
            Check(!(await fixture.Click()).Succeeded && fixture.Calls.Count == 2, "submit retried or bypassed recovery");
            fixture.AlterReload = null;
            Check((await fixture.ClickRaw(submit: false))!.Succeeded &&
                fixture.Calls.SequenceEqual(["save:4", "reload:42", "reload:42"]) &&
                fixture.Visible is { Version: 5, DraftSourceConflict: false, ReviewDraftVerified: true },
                "manual retry did not verify the previously stored replacement");
        });
        test("Reviewer Submit click stops on failed reload and retries verification without re-saving", async () =>
        {
            var fixture = new Fixture { ReloadFails = true };
            Check(!(await fixture.Click()).Succeeded && fixture.Submission.NeedsVerification &&
                fixture.Submission.Error?.Contains("無法重新載入") == true &&
                fixture.Calls.SequenceEqual(["save:4", "reload:42"]) &&
                fixture.Visible.Version == 4 && fixture.Visible.Observations[0].Value == "70", "reload failure advanced or lost edits");
            fixture.ReloadFails = false;
            Check((await fixture.Click()).Succeeded && fixture.Calls.SequenceEqual(["save:4", "reload:42", "reload:42", "submit:5"]),
                "retry did not reuse the persisted draft");
        });
        test("Reviewer Submit click stops on backend source, summary, comment, content and version failures", async () =>
        {
            foreach (var (expected, alter) in new (string, Func<CaseReviewDetail, CaseReviewDetail>)[]
            {
                ("草稿版本", detail => Copy(detail, version: detail.Version + 1)),
                ("草稿來源", detail => Copy(detail, source: "changed")),
                ("完整覆核驗證", detail => Copy(detail, verified: false)),
                ("來源不足", detail => Copy(detail, block: "來源不足")),
                ("重要結果第 1 筆｜來源頁面不符", detail => Copy(detail, blocks:
                    [new("source_location_mismatch", "來源頁面不符", "importantResults", detail.ImportantResults[0].Key, null)])),
                ("摘要／結論有誤", detail => Copy(detail, block: "摘要／結論有誤")),
                ("審核意見有誤", detail => Copy(detail, block: "審核意見有誤")),
                ("草稿內容", detail => { detail.Observations[0].Value = "72"; return detail; })
            })
            {
                var fixture = new Fixture { AlterReload = alter };
                Check(!(await fixture.Click()).Succeeded && fixture.Calls.SequenceEqual(["save:4", "reload:42"]) &&
                    (fixture.Submission.Error?.Contains(expected) == true ||
                     fixture.Submission.GetBlockers(fixture.Visible, formal: true).Any(reason => reason.Contains(expected))) &&
                    fixture.Visible.Observations[0].Value == "70", $"invalid reload continued or lost edits: {expected}");
            }
            var invalidVersion = new Fixture { SaveReceiptVersion = 19 };
            Check(!(await invalidVersion.Click()).Succeeded && invalidVersion.Submission.ReloadRequired &&
                invalidVersion.Calls.SequenceEqual(["save:4"]), "unexpected receipt version advanced");
        });
        test("Reviewer consecutive Submit clicks share one operation through save and approval", async () =>
        {
            var fixture = new Fixture
            {
                PauseSave = new(TaskCreationOptions.RunContinuationsAsynchronously),
                PauseSubmit = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            var first = fixture.Click();
            Check(fixture.Submission.IsBusy && await fixture.ClickRaw() is null && await fixture.ClickRaw(submit: false) is null,
                "duplicate submit or manual save accepted while saving");
            fixture.PauseSave.SetResult();
            await fixture.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(fixture.Submission.IsBusy && await fixture.ClickRaw() is null && await fixture.ClickRaw(submit: false) is null,
                "duplicate submit or manual save accepted while approving");
            fixture.PauseSubmit.SetResult();
            Check((await first).Succeeded && await fixture.ClickRaw() is null &&
                fixture.Calls.SequenceEqual(["save:4", "reload:42", "submit:5"]), "duplicate draft or approval");
        });
        test("Reviewer failed formal approval preserves the verified draft and does not retry", async () =>
        {
            var fixture = new Fixture { SubmitFailure = "病例來源或版本已變更" };
            Check(!(await fixture.Click()).Succeeded && fixture.Submission.Error == fixture.SubmitFailure &&
                fixture.Visible is { Version: 5, ReviewDraftVerified: true, Status: CaseStatus.PendingReview } &&
                fixture.Visible.Observations[0].Value == "70" && fixture.Stored!.Observations[1].Rejected &&
                fixture.Calls.SequenceEqual(["save:4", "reload:42", "submit:5"]), "failed approval rewrote or lost the draft");
        });
        test("Reviewer blockers enumerate unresolved checks and permit missing optional observation metadata", () =>
        {
            var fixture = new Fixture();
            fixture.Visible.RequiredFields[0].Value = "";
            fixture.Visible.Observations[1].Rejected = false;
            fixture.Visible.ImportantResults[0].Confirmed = false;
            fixture.Visible.ReviewedSummary = null;
            var blockers = fixture.Submission.GetBlockers(fixture.Visible, formal: true);
            Check(blockers.Count == 4 && blockers.Any(reason => reason.Contains("檢查單號")) &&
                blockers.Any(reason => reason.Contains("裁決衝突")) && blockers.Any(reason => reason.Contains("重要結果")) &&
                blockers.Any(reason => reason.Contains("摘要")), "missing immediate blockers");
            Check(new Fixture().Submission.GetBlockers(new Fixture().Visible, formal: true).Count == 0,
                "missing standard code, range or flag blocked approval");
            return Task.CompletedTask;
        });
        test("Reviewer still requires decisions when the last rejection is restored from a saved draft", async () =>
        {
            var fixture = new Fixture(alreadySaved: true);
            fixture.Visible.Observations.Clear();
            fixture.Visible.ImportantResults.Add(new() { Key = "prior", Source = "fixture", Title = "finding", Rejected = true });
            fixture.Submission.Reset(fixture.Visible);
            fixture.Visible.ImportantResults[1].Rejected = false;
            fixture.Visible.ImportantResults[1].Confirmed = true;
            fixture.Visible.ImportantResults[1].ReviewedTitle = "finding";
            fixture.Visible.ReviewedSummary = null;
            Check(fixture.Submission.GetBlockers(fixture.Visible, formal: true).Any(reason => reason.Contains("摘要")),
                "only the edited draft determined workflow eligibility");
            Check(!(await fixture.Click()).Succeeded && fixture.Calls.Count == 0, "incomplete restore was submitted");
        });
    }

    private static async Task WithReviewRenderer(CaseReviewDetail detail, Func<ReviewRenderer, ReviewJs, Task> check)
    {
        var api = new ReviewJs(null, detail);
        await using var services = new ServiceCollection().AddLogging().AddMudServices()
            .AddSingleton<IJSRuntime>(api).AddSingleton<NavigationManager, ReviewNavigation>()
            .AddScoped<ApiCaseService.ReviewerDashboard>().AddScoped<ApiNavBadgeService.ReviewerDashboardBadges>()
            .AddScoped<BrowserDownloadService>().BuildServiceProvider();
        await using var renderer = new ReviewRenderer(services, services.GetRequiredService<ILoggerFactory>());
        try
        {
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                await renderer.Load();
                await check(renderer, api);
            });
        }
        catch (Exception error)
        {
            Console.WriteLine($"Rendered confirmation failure: {error.GetBaseException().Message}");
            throw;
        }
    }

    private sealed class Fixture
    {
        public ReviewerSubmission Submission { get; } = new();
        public CaseReviewDetail Visible { get; private set; }
        public CaseReviewDetail? Stored { get; private set; }
        public List<string> Calls { get; } = [];
        public List<string> Progress { get; } = [];
        public string? SaveFailure { get; init; }
        public string? SubmitFailure { get; init; }
        public int? SaveReceiptVersion { get; init; }
        public bool ReloadFails { get; set; }
        public Func<CaseReviewDetail, CaseReviewDetail>? AlterReload { get; set; }
        public TaskCompletionSource? PauseSave { get; init; }
        public TaskCompletionSource? PauseSubmit { get; init; }
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Fixture(bool alreadySaved = false, bool conflict = false)
        {
            Visible = new()
            {
                CaseId = "42", MaskedMrn = "synthetic", PublicationVersion = "publication", FieldSourceVersion = "fields",
                OcrAttemptId = Guid.NewGuid(), Version = 4, ReviewDraftVerified = alreadySaved, ReviewedSummary = "",
                DraftSourceConflict = conflict,
                RequiredFields =
                [
                    new() { Key = "study_number", Label = "檢查單號", Value = "S-42", Kind = FieldKind.Mono },
                    new() { Key = "case_summary", Label = "摘要", Value = "", Kind = FieldKind.TextArea }
                ],
                ImportantResults = [new() { Key = "finding", Source = "fixture", Title = "finding", Confirmed = true, ReviewedTitle = "finding" }],
                Observations =
                [
                    new() { Key = "hr-a", Item = "HR", Unit = "BPM", Value = "69", MeasurementKey = "hr", Confirmed = true, ReviewedValue = "69" },
                    new() { Key = "hr-b", Item = "HR", Unit = "BPM", Value = "89", MeasurementKey = "hr", Rejected = true }
                ]
            };
            Submission.Reset(Visible);
            if (!alreadySaved) Visible.Observations[0].Value = Visible.Observations[0].ReviewedValue = "70";
            else Stored = Copy(Visible);
        }

        public async Task<OperationResult> Click() => await ClickRaw() ?? throw new InvalidOperationException("Click was ignored");

        public Task<OperationResult?> ClickRaw(bool submit = true) => Submission.RunAsync(Visible, submit, Save, Reload, Submit,
            refreshed => Visible = refreshed, () => Progress.Add(Submission.Progress!), CancellationToken.None);

        private async Task<OperationResult> Save(CaseReviewDetail detail, CancellationToken token)
        {
            Calls.Add($"save:{detail.Version}");
            if (PauseSave is not null) await PauseSave.Task.WaitAsync(token);
            if (SaveFailure is not null) return OperationResult.Fail(SaveFailure);
            Stored = Copy(detail, version: detail.Version + 1, verified: true, conflict: false);
            return OperationResult.Ok("草稿已儲存") with { DraftVersion = SaveReceiptVersion ?? Stored.Version };
        }

        private Task<CaseReviewDetail?> Reload(string caseId, CancellationToken _)
        {
            Calls.Add($"reload:{caseId}");
            if (ReloadFails) throw new HttpRequestException("Synthetic transport failure", null, HttpStatusCode.ServiceUnavailable);
            var saved = Copy(Stored!);
            return Task.FromResult<CaseReviewDetail?>(AlterReload?.Invoke(saved) ?? saved);
        }

        private async Task<OperationResult> Submit(CaseReviewDetail detail, CancellationToken token)
        {
            Calls.Add($"submit:{detail.Version}");
            SendStarted.SetResult();
            if (PauseSubmit is not null) await PauseSubmit.Task.WaitAsync(token);
            return SubmitFailure is null ? OperationResult.Ok("已完成") : OperationResult.Fail(SubmitFailure);
        }
    }

    private static CaseReviewDetail Copy(CaseReviewDetail detail, int? version = null, bool? verified = null,
        string? source = null, string? block = null, IReadOnlyList<ReviewApprovalBlock>? blocks = null, bool? conflict = null)
    {
        var clone = JsonSerializer.Deserialize<CaseReviewDetail>(JsonSerializer.Serialize(detail))!;
        return new()
        {
            CaseId = clone.CaseId, MaskedMrn = clone.MaskedMrn, Version = version ?? clone.Version, Status = clone.Status,
            Pages = clone.Pages,
            PublicationVersion = source ?? clone.PublicationVersion, FieldSourceVersion = clone.FieldSourceVersion,
            OcrAttemptId = clone.OcrAttemptId, ReviewDraftVerified = verified ?? clone.ReviewDraftVerified,
            DraftSourceConflict = conflict ?? clone.DraftSourceConflict,
            ReviewedSummary = clone.ReviewedSummary, Comment = clone.Comment, DecisionApprovalBlock = block,
            ApprovalBlocks = blocks ?? clone.ApprovalBlocks,
            RequiredFields = clone.RequiredFields, ImportantResults = clone.ImportantResults, Observations = clone.Observations
        };
    }

    private sealed class ReviewNavigation : NavigationManager
    {
        public ReviewNavigation() => Initialize("https://localhost/", "https://localhost/reviewer/review/42");
        protected override void SetNavigationLockState(bool value) { }
        protected override void NavigateToCore(string uri, bool forceLoad) => throw new InvalidOperationException($"Unexpected navigation {uri}");
    }

    // The renderer dispatches the actual Razor events. The mock ends at the transport boundary.
    #pragma warning disable BL0006
    private sealed class ReviewRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : Renderer(services, loggerFactory)
    {
        private int _root;
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Reviewer component failed to render", exception);

        public Task Load()
        {
            _root = AssignRootComponentId(InstantiateComponent(typeof(ReviewerReview)));
            return RenderRootComponentAsync(_root, ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ReviewerReview.IsFormal)] = true,
                [nameof(ReviewerReview.CaseId)] = "42"
            }));
        }

        public Task ChangeStudyNumber(string value) => DispatchEventAsync(
            FindAttributes("id", "f-study_number").Single(attribute => attribute.AttributeName == "oninput").AttributeEventHandlerId,
            null, new ChangeEventArgs { Value = value });

        public Task ChangeFinding(string value) => DispatchEventAsync(
            FindAttributes("id", "edit-finding").Single(attribute => attribute.AttributeName == "oninput").AttributeEventHandlerId,
            null, new ChangeEventArgs { Value = value });

        public bool ResultChecked(int index = 0) => (bool)ResultCheckboxes().ElementAt(index)
            .Single(attribute => attribute.AttributeName == "Value").AttributeValue;

        public Task SetResultChecked(bool value, int index = 0) =>
            ((EventCallback<bool>)ResultCheckboxes().ElementAt(index)
                .Single(attribute => attribute.AttributeName == "ValueChanged").AttributeValue).InvokeAsync(value);

        public bool HasCheckboxLabel(string label) => Checkboxes().Any(attributes =>
            attributes.Any(attribute => attribute.AttributeName == "Label" && Equals(attribute.AttributeValue, label)));

        private IEnumerable<RenderTreeFrame[]> ResultCheckboxes() => Checkboxes().Where(attributes =>
            attributes.Any(attribute => attribute.AttributeName == "Class" && Equals(attribute.AttributeValue, "result-check")));

        private IEnumerable<RenderTreeFrame[]> Checkboxes()
        {
            var frames = GetFrames(_root, includeChildren: false).ToArray();
            return frames.Select((frame, index) => (frame, index))
                .Where(entry => entry.frame.FrameType == RenderTreeFrameType.Component &&
                    entry.frame.ComponentType == typeof(MudBlazor.MudCheckBox<bool>))
                .Select(entry => frames.Skip(entry.index + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray());
        }

        public Task ClickButton(string label)
        {
            var frames = GetFrames(_root).ToArray();
            for (var index = 0; index < frames.Length; index++)
            {
                var frame = frames[index];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                var body = frames.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                if (!body.Any(child => child.FrameType switch
                    {
                        RenderTreeFrameType.Text => child.TextContent.Trim() == label,
                        RenderTreeFrameType.Markup => child.MarkupContent.Trim() == label,
                        _ => false
                    }))
                    continue;
                var handler = body.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute)
                    .Single(child => child.AttributeName == "onclick").AttributeEventHandlerId;
                return DispatchEventAsync(handler, null, new MouseEventArgs());
            }
            throw new InvalidOperationException($"Missing rendered button: {label}");
        }

        public Task ClickSubmit() => DispatchEventAsync(
            FindAttributes("aria-describedby", "review-submit-status").Single(attribute => attribute.AttributeName == "onclick").AttributeEventHandlerId,
            null, new MouseEventArgs());

        public bool SubmitEnabled() => FindAttributes("aria-describedby", "review-submit-status")
            .All(attribute => attribute.AttributeName != "disabled");

        public bool ContainsText(string text) => CountText(text) > 0;

        public int CountText(string text) => GetFrames(_root).Count(frame => frame.FrameType switch
        {
            RenderTreeFrameType.Text => frame.TextContent.Contains(text, StringComparison.Ordinal),
            RenderTreeFrameType.Markup => frame.MarkupContent.Contains(text, StringComparison.Ordinal),
            _ => false
        });

        public bool HasAttribute(string name, string value) => GetFrames(_root).Any(frame =>
            frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == name && Equals(frame.AttributeValue, value));

        private IReadOnlyList<RenderTreeFrame> FindAttributes(string name, string value)
        {
            var frames = GetFrames(_root).ToArray();
            for (var index = 0; index < frames.Length; index++)
            {
                if (frames[index].FrameType != RenderTreeFrameType.Element) continue;
                var attributes = frames.Skip(index + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray();
                if (attributes.Any(attribute => attribute.AttributeName == name && Equals(attribute.AttributeValue, value)))
                    return attributes;
            }
            throw new InvalidOperationException($"Missing rendered element {name}={value}");
        }

        private IEnumerable<RenderTreeFrame> GetFrames(int component, bool includeChildren = true)
        {
            var frames = GetCurrentRenderTreeFrames(component);
            for (var index = 0; index < frames.Count; index++)
            {
                var frame = frames.Array[index];
                yield return frame;
                if (!includeChildren || frame.FrameType != RenderTreeFrameType.Component) continue;
                foreach (var child in GetFrames(frame.ComponentId)) yield return child;
            }
        }
    }
    #pragma warning restore BL0006

    private sealed class ReviewJs(string? block, CaseReviewDetail detail) : IJSRuntime, IJSObjectReference
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private CaseReviewDetail _detail = detail;
        public List<string> Calls { get; } = [];
        public CaseReviewDetail? Submitted { get; private set; }
        public CaseReviewDetail? SavedDraft { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            InvokeAsync<T>(identifier, CancellationToken.None, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args)
        {
            if (identifier == "import") return ValueTask.FromResult((T)(object)this);
            if (identifier == "read")
            {
                var path = (string)args![1]!;
                if (path.EndsWith("/42", StringComparison.Ordinal))
                {
                    Calls.Add("read-detail");
                    return Respond<T>(_detail);
                }
                return Respond<T>(path.EndsWith("pending-summaries", StringComparison.Ordinal) ? Array.Empty<object>() : new { });
            }
            if (identifier != "writeReview") return ValueTask.FromResult(default(T)!);

            var action = (string)args![2]!;
            Calls.Add(action);
            var submitted = JsonSerializer.SerializeToElement(args[4], Json).GetProperty("detail").Deserialize<CaseReviewDetail>(Json)!;
            if (action == "draft")
            {
                SavedDraft = submitted;
                _detail = Copy(submitted, version: submitted.Version + 1, verified: true, block: block, conflict: false);
                return Respond<T>(OperationResult.Ok("草稿已儲存") with { DraftVersion = _detail.Version });
            }
            if (action != "submit") throw new InvalidOperationException($"Unexpected review action {action}");
            Submitted = submitted;
            return Respond<T>(OperationResult.Ok("已完成"));
        }

        private static ValueTask<T> Respond<T>(object body) => ValueTask.FromResult(
            JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(new { Status = 200, Body = JsonSerializer.Serialize(body, Json) }, Json), Json)!);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
