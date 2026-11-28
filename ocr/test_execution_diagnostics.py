"""Run the PowerShell pipeline against synthetic child processes and temporary files."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest


SECRET = "SYNTHETIC_PII_DO_NOT_EMIT_0912345678"
MOCK = r'''
import json
import os
from pathlib import Path
import sys

mode = os.environ["SYNTHETIC_EXECUTION_CASE"]
secret = os.environ["SYNTHETIC_EXECUTION_SECRET"]
print(secret)
print("Exception: " + secret, file=sys.stderr)

def arg(name):
    return Path(sys.argv[sys.argv.index(name) + 1])

def save(path, value):
    path.write_text(json.dumps(value), encoding="utf-8")

detail = {
    "rule_version": "synthetic-rule-version",
    "failures": [{"failure_stage": "PAGE_VERIFICATION", "failure_reason_code": "FIRST",
                  "rule_id": "synthetic-rule", "bbox": [1, 2, 3, 4], "page_number": 1},
                 {"failure_stage": "PAGE_VERIFICATION", "failure_reason_code": "SECOND",
                  "rule_id": "second-rule", "coordinate_source": "REOCR"}],
    "synthetic_raw": secret,
}
name = Path(__file__).stem
if mode == "expected_contract" and name != "image_redactor":
    assert json.loads(arg("--expected-pii").read_text(encoding="utf-8"))["known_values"] == []
if mode == "invalid_contract" and name == "pii_block_detector":
    print("INVALID_EXPECTED_PII_CONTRACT")
    sys.exit(2)
if name == "test_pdf":
    save(arg("--output"), {"total_pages": 2})
    arg("--image-dir").mkdir()
    sys.exit(0)
if name == "pii_block_detector":
    for page in (1, 2) if "--all-pages" in sys.argv else (1,):
        path = Path(str(arg("--plan")).replace("{page}", f"{page:03d}"))
        save(path, {"status": "HALTED" if mode == "halt" else "READY", "diagnostics": detail})
    sys.exit(2 if mode == "halt" else 0)
if name == "image_redactor":
    if mode == "redaction":
        sys.exit(2)
    arg("--output").write_bytes(b"synthetic image")
    if mode in ("pixel", "pixel_reocr"):
        save(arg("--report"), {"checks": [{"passed": False}], "diagnostics": detail})
    print("開始對去識別化圖片重新 OCR...")
    if mode in ("reocr", "pixel_reocr"):
        sys.exit(7)
    save(arg("--reocr-json"), {"blocks": []})
    if mode != "pixel":
        save(arg("--report"), {"checks": [{"passed": True}], "diagnostics": detail})
    sys.exit(2 if mode == "pixel" else 0)
if "--merge-pages" not in sys.argv:
    report = arg("--verification-report")
    if mode == "summary_write":
        summary = report.parent / "execution_diagnostics.json"
        summary.rename(report.parent / "snapshot.json")
        summary.mkdir()  # Forces the next atomic replace to fail without changing ACLs.
    if mode in ("page_write", "page_fail_write"):
        print("PAGE_DIAGNOSTIC_WRITE_FAILED")
        sys.exit(1 if mode == "page_write" else 2)
    if mode == "unreadable":
        report.write_text(secret, encoding="utf-8")
        sys.exit(2)
    failed = mode in ("page", "summary_write")
    save(report, {"passed_automated_checks": not failed, "diagnostics": detail})
    if failed:
        sys.exit(2)
    save(arg("--output"), {"verification": {"passed_automated_checks": True}, "cloud_upload_allowed": False})
    if "--private-record" in sys.argv:
        save(arg("--private-record"), {"pages": [{"verification_report": {"passed_automated_checks": True}}]})
    sys.exit(0)

checks = [
    {"name": "all_pages_passed_automated_checks", "passed": True},
    {"name": "no_known_pii_across_pages", "passed": mode != "cross"},
]
if mode != "cross":
    checks.append({"name": "no_known_pii_in_merged_json", "passed": mode != "merge"})
if mode in ("cross", "merge"):
    report = arg("--private-record").parent / "result_deidentified_merge_verification_report.json"
    save(report, {"checks": checks, "diagnostics": detail})
    sys.exit(2)
save(arg("--private-record"), {"cross_page_checks": checks, "cross_page_diagnostics": detail})
if mode != "missing":
    save(arg("--output"), {"cloud_upload_allowed": False})
'''


class ExecutionDiagnosticsTest(unittest.TestCase):
    shell = shutil.which("powershell.exe") or shutil.which("pwsh")
    script = Path(__file__).with_name("run_image_deid.ps1")

    def setUp(self):
        self.directory = TemporaryDirectory(prefix="Synthetic OCR ")
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        ocr = self.root / "ocr"
        ocr.mkdir()
        self.runner = ocr / self.script.name
        shutil.copyfile(self.script, self.runner)
        for name in ("test_pdf", "pii_block_detector", "image_redactor", "verify_deid"):
            (ocr / f"{name}.py").write_text(MOCK, encoding="utf-8")
        self.input = self.root / "synthetic.json"
        self.input.write_text('{"total_pages": 2}', encoding="utf-8")

    def invoke(self, mode, expected_exit, attempt=None, *, pdf=True, launcher=None, initial_ocr=False):
        output = self.root / (attempt or mode)
        args = [self.shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", str(self.runner), "-Name", "result", "-ResultDirectory", str(output),
                "-OcrPython", launcher or sys.executable, "-DeidPython", sys.executable]
        if pdf:
            args.extend(["-Pdf", "synthetic.pdf"])
            if initial_ocr:
                args.append("-RunInitialOcr")
            else:
                args.extend(["-PdfOcrJsonPath", str(self.input), "-PdfPageImageDir", str(self.root)])
        else:
            args.extend(["-OcrJson", str(self.input)])
        if mode == "expected_contract":
            expected = self.root / "synthetic expected.json"
            expected.write_text('{"known_values":[]}', encoding="utf-8")
            args.extend(["-ExpectedPii", str(expected)])
        env = dict(os.environ, SYNTHETIC_EXECUTION_CASE=mode, SYNTHETIC_EXECUTION_SECRET=SECRET)
        result = subprocess.run(args, env=env, capture_output=True, timeout=30)
        terminal = (result.stdout + result.stderr).decode("utf-8", errors="replace")
        self.assertNotIn(SECRET, terminal)
        self.assertNotIn(str(self.root), terminal)
        self.assertEqual(result.returncode, expected_exit, terminal)
        return output / "private", terminal

    def summary(self, private, name="execution_diagnostics.json"):
        data = (private / name).read_text(encoding="utf-8")
        self.assertNotIn(SECRET, data)
        self.assertNotIn(str(self.root), data)
        self.assertNotIn("rule_version", data)
        self.assertEqual(list(private.glob(".execution_*.tmp")), [])
        result = json.loads(data)
        stages = {(stage["stage"], stage["page_number"]): stage for stage in result["stages"]}
        return stages, result["diagnostic_issues"]

    def assert_stage(self, stages, name, status, reason=None, page=None, exit_code=None):
        entry = stages[(name, page)]
        self.assertEqual(entry["status"], status)
        self.assertEqual(entry["failure_reason_code"], reason)
        self.assertEqual(entry["exit_code"], exit_code)
        if status == "NOT_RUN":
            self.assertIsNone(entry["started_at"])
            self.assertIsNone(entry["finished_at"])
        return entry

    def test_success_and_separate_attempts(self):
        first, _ = self.invoke("ok", 0, "first")
        before = (first / "execution_diagnostics.json").read_bytes()
        second, _ = self.invoke("ok", 0, "second")
        self.assertEqual((first / "execution_diagnostics.json").read_bytes(), before)
        for private in (first, second):
            stages, issues = self.summary(private)
            self.assertEqual(issues, [])
            self.assert_stage(stages, "INITIAL_OCR", "NOT_RUN")
            plan = self.assert_stage(stages, "MASK_PLAN", "PASS", exit_code=0)
            self.assertLessEqual(plan["started_at"], plan["finished_at"])
            for page in (1, 2):
                for name in ("IMAGE_REDACTION", "REOCR", "PAGE_VERIFICATION"):
                    self.assert_stage(stages, name, "PASS", page=page, exit_code=0)
            for name in ("CROSS_PAGE_VERIFICATION", "MERGED_JSON"):
                self.assert_stage(stages, name, "PASS", exit_code=0)
            self.assert_stage(stages, "REQUIRED_ARTIFACTS", "PASS")

    def test_single_image_does_not_run_cross_page_or_merge(self):
        private, _ = self.invoke("ok", 0, pdf=False)
        stages, issues = self.summary(private)
        self.assertEqual(issues, [])
        self.assert_stage(stages, "PAGE_VERIFICATION", "PASS", page=1, exit_code=0)
        self.assert_stage(stages, "CROSS_PAGE_VERIFICATION", "NOT_RUN")
        self.assert_stage(stages, "MERGED_JSON", "NOT_RUN")
        self.assert_stage(stages, "REQUIRED_ARTIFACTS", "PASS")

    def test_optional_initial_ocr_records_result(self):
        private, _ = self.invoke("ok", 0, initial_ocr=True)
        stages, _ = self.summary(private)
        self.assert_stage(stages, "INITIAL_OCR", "PASS", exit_code=0)
        self.assert_stage(stages, "REQUIRED_ARTIFACTS", "PASS")

    def test_expected_pii_reaches_plan_page_and_merge_without_logging(self):
        private, terminal = self.invoke("expected_contract", 0)
        stages, issues = self.summary(private)
        self.assertEqual(issues, [])
        self.assert_stage(stages, "MASK_PLAN", "PASS", exit_code=0)
        self.assert_stage(stages, "PAGE_VERIFICATION", "PASS", page=2, exit_code=0)
        self.assert_stage(stages, "MERGED_JSON", "PASS", exit_code=0)
        self.assertNotIn("synthetic expected.json", terminal)

    def test_invalid_expected_pii_blocks_before_redaction(self):
        private, _ = self.invoke("invalid_contract", 2)
        stages, _ = self.summary(private)
        self.assert_stage(stages, "MASK_PLAN", "FAIL", "INVALID_EXPECTED_PII_CONTRACT", exit_code=2)
        self.assert_stage(stages, "IMAGE_REDACTION", "NOT_RUN", page=1)

    def test_repeated_manual_output_directory_preserves_first_summary(self):
        private, _ = self.invoke("ok", 0, "manual")
        before = (private / "execution_diagnostics.json").read_bytes()
        self.invoke("redaction", 2, "manual")
        self.assertEqual((private / "execution_diagnostics.json").read_bytes(), before)
        [second] = list(private.glob("execution_diagnostics_*.json"))
        stages, _ = self.summary(private, second.name)
        self.assert_stage(stages, "IMAGE_REDACTION", "FAIL", "PROCESS_EXECUTION_FAILED", 1, 2)
        self.assert_stage(stages, "REOCR", "NOT_RUN", page=1)

    def test_mask_plan_halted(self):
        private, _ = self.invoke("halt", 2)
        stages, _ = self.summary(private)
        self.assert_stage(stages, "MASK_PLAN", "FAIL", "MASK_PLAN_HALTED", exit_code=2)
        self.assert_stage(stages, "IMAGE_REDACTION", "NOT_RUN", page=1)
        self.assert_stage(stages, "PAGE_VERIFICATION", "NOT_RUN", page=2)
        self.assert_stage(stages, "MERGED_JSON", "NOT_RUN")

    def test_redaction_failure_and_native_launch_failure(self):
        for mode, launcher, code, native_exit in (
            ("redaction", None, 2, 2), ("launch", str(self.root / "missing.exe"), 1, None),
        ):
            with self.subTest(mode=mode):
                private, _ = self.invoke(mode, code, launcher=launcher)
                stages, _ = self.summary(private)
                self.assert_stage(stages, "IMAGE_REDACTION", "FAIL", "PROCESS_EXECUTION_FAILED", 1, native_exit)
                self.assert_stage(stages, "REOCR", "NOT_RUN", page=1)

    def test_reocr_failure_and_pixel_evidence_are_independent(self):
        for mode in ("reocr", "pixel_reocr", "pixel"):
            with self.subTest(mode=mode):
                code = 2 if mode == "pixel" else 7
                private, _ = self.invoke(mode, code)
                stages, _ = self.summary(private)
                self.assert_stage(stages, "PAGE_VERIFICATION", "NOT_RUN", page=1)
                if mode == "reocr":
                    self.assert_stage(stages, "IMAGE_REDACTION", "PASS", page=1, exit_code=code)
                else:
                    self.assert_stage(stages, "IMAGE_REDACTION", "FAIL", "PIXEL_VERIFICATION_FAILED", 1, code)
                    report = json.loads((private / "result_p001_redaction_report.json").read_text())
                    self.assertEqual(report["diagnostics"]["rule_version"], "synthetic-rule-version")
                if mode == "pixel":
                    self.assert_stage(stages, "REOCR", "PASS", page=1, exit_code=code)
                else:
                    self.assert_stage(stages, "REOCR", "FAIL", "PROCESS_EXECUTION_FAILED", 1, code)

    def test_page_verification_preserves_python_detail(self):
        private, _ = self.invoke("page", 2)
        stages, _ = self.summary(private)
        self.assert_stage(stages, "PAGE_VERIFICATION", "FAIL", "PII_VERIFICATION_FAILED", 1, 2)
        self.assert_stage(stages, "PAGE_VERIFICATION", "NOT_RUN", page=2)
        report = json.loads((private / "result_p001_verification_report.json").read_text())
        self.assertEqual(report["diagnostics"]["rule_version"], "synthetic-rule-version")
        self.assertEqual([f["failure_reason_code"] for f in report["diagnostics"]["failures"]], ["FIRST", "SECOND"])
        self.assertEqual(report["diagnostics"]["failures"][0]["bbox"], [1, 2, 3, 4])
        self.assertEqual(report["diagnostics"]["synthetic_raw"], SECRET)

    def test_cross_page_failure_and_merged_json_failure(self):
        for mode in ("cross", "merge"):
            with self.subTest(mode=mode):
                private, _ = self.invoke(mode, 2)
                stages, _ = self.summary(private)
                if mode == "cross":
                    self.assert_stage(stages, "CROSS_PAGE_VERIFICATION", "FAIL", "PII_VERIFICATION_FAILED", exit_code=2)
                    self.assert_stage(stages, "MERGED_JSON", "NOT_RUN")
                else:
                    self.assert_stage(stages, "CROSS_PAGE_VERIFICATION", "PASS", exit_code=2)
                    self.assert_stage(stages, "MERGED_JSON", "FAIL", "PII_VERIFICATION_FAILED", exit_code=2)
                self.assert_stage(stages, "REQUIRED_ARTIFACTS", "NOT_RUN")
                self.assertTrue((private / "result_deidentified_merge_verification_report.json").exists())

    def test_required_artifact_missing_is_observational(self):
        private, terminal = self.invoke("missing", 0)
        stages, _ = self.summary(private)
        self.assert_stage(stages, "MERGED_JSON", "FAIL", "REQUIRED_ARTIFACT_MISSING", exit_code=0)
        self.assert_stage(stages, "REQUIRED_ARTIFACTS", "FAIL", "REQUIRED_ARTIFACT_MISSING")
        self.assertIn("REQUIRED_ARTIFACT_MISSING", terminal)

    def test_python_diagnostic_save_and_read_failures(self):
        for mode, code, reason, issue in (
            ("page_write", 1, "PYTHON_DIAGNOSTIC_WRITE_FAILED", "PYTHON_DIAGNOSTIC_WRITE_FAILED"),
            ("page_fail_write", 2, "PII_VERIFICATION_FAILED", "PYTHON_DIAGNOSTIC_WRITE_FAILED"),
            ("unreadable", 2, "PROCESS_EXECUTION_FAILED", "DIAGNOSTIC_REPORT_UNREADABLE"),
        ):
            with self.subTest(mode=mode):
                private, _ = self.invoke(mode, code)
                stages, issues = self.summary(private)
                self.assert_stage(stages, "PAGE_VERIFICATION", "FAIL", reason, 1, code)
                self.assertIn({"stage": "PAGE_VERIFICATION", "page_number": 1, "failure_reason_code": issue}, issues)

    def test_execution_summary_write_failure_preserves_exit_and_snapshot(self):
        private, terminal = self.invoke("summary_write", 2)
        self.assertIn("EXECUTION_DIAGNOSTIC_WRITE_FAILED", terminal)
        stages, _ = self.summary(private, "snapshot.json")
        self.assert_stage(stages, "REOCR", "PASS", page=1, exit_code=0)
        self.assert_stage(stages, "PAGE_VERIFICATION", "NOT_RUN", page=1)
        self.assertTrue((private / "result_p001_verification_report.json").exists())
