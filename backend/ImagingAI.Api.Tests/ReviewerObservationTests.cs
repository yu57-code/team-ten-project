using System.Text.Json;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;

internal static class ReviewerObservationTests
{
    private const long ReportId = 42;
    private const long ReviewerId = 23;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ReviewDocPageDto[] Pages =
    [
        new(1,
        [
            new("年齡：72 歲", "deid-p1-r0"),
            new("檢查單號：12345", "deid-p1-r1"),
            new("血糖：112 mg/dL（參考值：70～100 mg/dL）", "deid-p1-r2"),
            new("血壓：[ID]", "deid-p1-r3"),
            new("總心搏數：105,672 次", "deid-p1-r4")
        ]),
        new(2,
        [
            new("血糖：69 mg/dL (70-100)", "deid-p2-r0"),
            new("WBC  5.6  10^9/L  (4.0~10.0)", "deid-p2-r1"),
            new("CRP: 13 mg/L H", "deid-p2-r2"),
            new("測試值：8 U/L (10–5)", "deid-p2-r3")
        ])
    ];

    internal static void Register(Action<string, Func<Task>> test)
    {
        test("Verified observation rows preserve values, bounds, flags and page identity", VerifyProjection);
        test("Structured observations take priority only with a matching verified row", VerifyStructuredProjection);
        test("Observation text keeps notes outside diagnosis and symptom sections", VerifyTextFallback);
        test("Reviewer observation writes insert once and preserve only stored coding", VerifyWrites);
        test("Observation drafts reload edits while checking their verified source", VerifyDrafts);
    }

    private static Task VerifyStructuredProjection()
    {
        var attempt = Guid.NewGuid();
        ReviewDocPageDto[] pages =
        [
            new(1,
            [
                new("抗原：陰性", "deid-p1-r0"),
                new("CRP：< 0.5 mg/L", "deid-p1-r1"),
                new("血糖：112 mg/dL", "deid-p1-r2"),
                new("血鉀：4 mg/L", "deid-p1-r3"),
                new("隱藏項目：[ID]", "deid-p1-r4")
            ])
        ];
        var manifest = """
            {
              "fields": {
                "observations": [
                  {"name":"抗原","value_text":"陰性","reference":"陰性","abnormal_flag":"NORMAL"},
                  {"test_name":"CRP","result":"<0.5","unit_code":"mg/L","range":"<= 1.0","source_line_key":"deid-p1-r1"},
                  {"label":"血糖","value":"112","unit":"mg/dL","reference_range":">=120","flag":"L"},
                  {"item":"血鉀","value":"11","unit":"mg/L","source_line_key":"deid-p1-r3"},
                  {"item":"隱藏項目","value":"105","source_line_key":"deid-p1-r4"}
                ]
              }
            }
            """u8.ToArray();
        var projected = OcrReviewService.ProjectReviewerObservations(pages, attempt, [], manifest);
        var fallback = OcrReviewService.ProjectReviewerObservations(pages, attempt, []);
        Check(projected.Select(row => row.Item).SequenceEqual(["抗原", "CRP", "血糖", "血鉀"]));
        Check(projected[0] is { Value: "陰性", ReferenceRange: "陰性", Flag: ReviewObservationFlag.Normal });
        Check(projected[1] is { Value: "<0.5", Unit: "mg/L", ReferenceRange: "≤ 1", SourceLineKey: "deid-p1-r1" });
        Check(projected[2] is { Value: "112", ReferenceRange: "≥ 120", Flag: ReviewObservationFlag.Low });
        Check(projected[3].Value == "4");
        Check(fallback[0].Value == "陰性" && fallback[1].Value.Replace(" ", "") == "<0.5");
        Check(projected.Select(row => row.Key).SequenceEqual(fallback.Select(row => row.Key)));

        var topLevel = """{"observations":[{"item":"血鉀","value":"4","unit":"mg/L","reference_range":"≤ 5","page":1}]}"""u8.ToArray();
        projected = OcrReviewService.ProjectReviewerObservations(pages, attempt, [], topLevel);
        Check(projected[3] is { ReferenceRange: "≤ 5", Flag: ReviewObservationFlag.Normal });
        var submitted = projected.Select(row => row with { }).ToList();
        submitted[3].Value = "6";
        var report = new ClinicalReport { ReportId = ReportId };
        Check(OcrReviewService.TryApplyReviewerObservations(report, projected, submitted, out var reviewed));
        Check(reviewed[3].Flag == ReviewObservationFlag.High);
        Check(report.ObservationResults.Single(row => row.TestName == "血鉀") is { ReferenceHigh: 5, ReferenceLow: null });
        Check(report.ObservationResults.Single(row => row.TestName == "CRP") is { ValueNumber: null });
        return Task.CompletedTask;
    }

    private static Task VerifyTextFallback()
    {
        ReviewDocPageDto[] pages =
        [
            new(1,
            [
                new("診斷結論：摘要", "deid-p1-r0"),
                new("心率：82 次/分", "deid-p1-r1"),
                new("主訴  不適", "deid-p1-r2"),
                new("體溫：37 °C", "deid-p1-r3"),
                new("檢查所見：", "deid-p1-r4"),
                new("描述：2025", "deid-p1-r5"),
                new("血糖：112 mg/dL 餐後備註（參考值：70～100 mg/dL）", "deid-p1-r6"),
                new("CRP: 1.2 mg/L (Ref: ≤ 1) 附註", "deid-p1-r7"),
                new("尿糖：陰性原文備註", "deid-p1-r8")
            ]),
            new(2, [new("體溫：37 °C 備註", "deid-p2-r0")])
        ];
        var observed = OcrReviewService.ProjectReviewerObservations(pages, Guid.NewGuid(), []);
        Check(observed.Select(row => row.Item).SequenceEqual(["血糖", "CRP", "體溫"]));
        Check(observed[0] is { Unit: "mg/dL", ReferenceRange: "70–100", Flag: ReviewObservationFlag.High });
        Check(observed[1] is { ReferenceRange: "≤ 1", Flag: ReviewObservationFlag.High });
        Check(observed[2] is { Unit: "°C", SourcePage: 2 });
        return Task.CompletedTask;
    }

    private static Task VerifyProjection()
    {
        var attempt = Guid.NewGuid();
        var observations = OcrReviewService.ProjectReviewerObservations(Pages, attempt, []);
        Check(observations.Select(row => row.Item).SequenceEqual(["血糖", "總心搏數", "血糖", "WBC", "CRP"]));
        Check(observations[0] is { Value: "112", Unit: "mg/dL", ReferenceRange: "70–100",
            SourcePage: 1, SourceLineKey: "deid-p1-r2", Flag: ReviewObservationFlag.High, CodeMapped: false });
        Check(observations[1] is { Value: "105,672", Unit: "次", ReferenceRange: "—" });
        Check(observations[2] is { SourcePage: 2, SourceLineKey: "deid-p2-r0", Flag: ReviewObservationFlag.Low });
        Check(observations[3] is { Unit: "10^9/L", Flag: ReviewObservationFlag.Normal });
        Check(observations[4] is { Unit: "mg/L", Flag: ReviewObservationFlag.High });
        Check(observations[0].Key != observations[2].Key);
        Check(OcrReviewService.ProjectReviewerObservations(Pages, attempt, []).Select(row => row.Key)
            .SequenceEqual(observations.Select(row => row.Key)));
        Check(OcrReviewService.ProjectReviewerObservations(Pages, Guid.NewGuid(), [])[0].Key != observations[0].Key);
        return Task.CompletedTask;
    }

    private static Task VerifyWrites()
    {
        var attempt = Guid.NewGuid();
        var report = new ClinicalReport { ReportId = ReportId };
        var coded = new ObservationResult
        {
            ReportId = ReportId, TestName = "WBC", UnitCode = "10^9/L", TestCode = "6690-2", CodingSystem = "http://loinc.org"
        };
        report.ObservationResults.Add(coded);
        var current = OcrReviewService.ProjectReviewerObservations(Pages, attempt, report.ObservationResults.ToArray());
        Check(current[3] is { TestCode: "6690-2", CodingSystem: "http://loinc.org", CodeMapped: true });
        var submitted = current.Select(row => row with { }).ToList();
        submitted[0].Value = "94";
        Check(OcrReviewService.CanApplyReviewerEdits(Detail(attempt, current), Detail(attempt, submitted)));
        var spoofed = submitted.ToList();
        spoofed[0] = spoofed[0] with { TestCode = "2339-0", CodingSystem = "http://loinc.org", CodeMapped = true };
        Check(!OcrReviewService.CanApplyReviewerEdits(Detail(attempt, current), Detail(attempt, spoofed)));
        Check(!OcrReviewService.TryApplyReviewerObservations(report, current, spoofed, out _));
        Check(report.ObservationResults.Count == 1);

        Check(OcrReviewService.TryApplyReviewerObservations(report, current, submitted, out var reviewed));
        Check(report.ObservationResults.Count == current.Count && reviewed[0].Flag == ReviewObservationFlag.Normal);
        var first = report.ObservationResults.Single(row => row.SourceLocation == current[0].Key);
        Check(first is { TestCode: null, CodingSystem: null, ValueText: "94", ValueNumber: 94,
            ReferenceLow: 70, ReferenceHigh: 100, AbnormalFlag: "N" });
        Check(coded.TestCode == "6690-2");
        var reloaded = OcrReviewService.ProjectReviewerObservations(Pages, attempt, report.ObservationResults.ToArray());
        Check(OcrReviewService.TryApplyReviewerObservations(report, reloaded, submitted, out _));
        Check(report.ObservationResults.Count == current.Count);
        Check(report.ObservationResults.Contains(first));

        report.ObservationResults.Add(new ObservationResult { ReportId = ReportId, TestName = "獨立既有檢驗" });
        Check(!OcrReviewService.TryApplyReviewerObservations(report, current, submitted, out _));
        Check(report.ObservationResults.Count == current.Count + 1);
        return Task.CompletedTask;
    }

    private static Task VerifyDrafts()
    {
        var attempt = Guid.NewGuid();
        var observations = OcrReviewService.ProjectReviewerObservations(Pages, attempt, []);
        var saved = observations.Select(row =>
            new OcrReviewService.ReviewerDraftObservation(row.Item, row.Unit, row.Value, false, row.Key)).ToList();
        saved[0] = saved[0] with { Value = "94", CodeMapped = true };
        var snapshot = new OcrReviewService.ReviewerDraftSnapshot(1, ReportId, ReviewerId, "publication", "fields",
            attempt, 2, DateTimeOffset.UtcNow, [], [], saved, "保留草稿");
        Check(Load(Detail(attempt, observations), snapshot));
        Check(observations[0] is { Value: "94", CodeMapped: false, Flag: ReviewObservationFlag.Normal });

        var fresh = OcrReviewService.ProjectReviewerObservations(Pages, attempt, []);
        var expanded = Detail(attempt,
            [fresh[0] with { Key = "new-verified-row" }, .. fresh.Select(row => row with { })]);
        Check(Load(expanded, snapshot));
        Check(expanded.Observations[0].Value == "112" &&
            expanded.Observations[1] is { Value: "94", Flag: ReviewObservationFlag.Normal });
        var previous = Detail(attempt, fresh);
        Check(Load(previous, snapshot with { Observations = [] }));
        Check(previous.Comment == "保留草稿" && fresh[0].Value == "112");
        saved[0] = saved[0] with { Key = saved[2].Key };
        Check(!Load(previous, snapshot));
        Check(fresh[0].Value == "112");
        return Task.CompletedTask;
    }

    private static CaseReviewDetailDto Detail(Guid attempt, List<ReviewObservationRowDto> observations) => new()
    {
        CaseId = "42", MaskedMrn = "未綁定病歷號", Status = ReviewCaseStatus.PendingReview,
        PublicationVersion = "publication", FieldSourceVersion = "fields", OcrAttemptId = attempt, Version = 2,
        Observations = observations
    };

    private static bool Load(CaseReviewDetailDto detail, OcrReviewService.ReviewerDraftSnapshot snapshot) =>
        OcrReviewService.TryApplyReviewerDraft(detail, ReportId, ReviewerId, 2, JsonSerializer.Serialize(snapshot, Json));

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Unexpected reviewer observation behavior.");
    }
}
