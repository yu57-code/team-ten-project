"""Synthetic diagnostics tests. No PaddleOCR model or patient files."""

import io
import json
import sys
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import patch

from PIL import Image

import image_redactor
import verify_deid
from pii_block_detector import build_mask_plan, to_blocks


BOX = [4, 4, 20, 12]
SIZE = {"width": 40, "height": 30}
VALUE = "SYNTHFIXTURE77"
REPORT = {"checks": [{"name": "legacy_pixels", "passed": True}], "masks": [],
          "mask_overlaps_unmasked_blocks": []}
EMPTY_SERVICE = SimpleNamespace(analyze=lambda text: [])


def known(value=VALUE):
    return {"value": value, "entity_type": "MRN", "kind": "full"}


def reocr(*texts, source="fixture.png"):
    return {"source_image": source, "image_size": SIZE, "blocks": [
        {"text": value, "confidence": 0.91, "bbox": [4, 4 + index * 10, 20, 12 + index * 10]}
        for index, value in enumerate(texts)
    ]}


def page_result(*texts, page=1, plan=None, report=REPORT, service=EMPTY_SERVICE,
                extra=None, source="fixture.png"):
    return verify_deid.verify(
        {"known_values": [], "masks": [], "review_items": [], **(plan or {})},
        report, reocr(*texts, source=source), service, extra, page=page,
    )


def failures(result):
    return result["diagnostics"]["failures"]


def statuses(result):
    return {item["name"]: item["status"] for item in result["diagnostics"]["checks"]}


class DeidDiagnosticsTests(unittest.TestCase):
    def test_halted_plan_identifies_original_label(self):
        blocks = to_blocks(reocr("Patient Name")["blocks"])
        plan = build_mask_plan(blocks, EMPTY_SERVICE, page_number=3)
        self.assertEqual(plan["status"], "HALTED")
        self.assertEqual(statuses(plan), {"mask_plan_ready": "FAIL"})
        hit, = failures(plan)
        self.assertEqual((hit["failure_reason_code"], hit["coordinate_source"], hit["bbox"]),
                         ("MASK_PLAN_HALTED", "ORIGINAL_OCR", BOX))
        self.assertEqual((hit["page_number"], hit["block_id"]), (3, "block_0001"))
        self.assertRegex(plan["diagnostics"]["rule_version"], r"^sha256:[0-9a-f]{64}$")

    def test_pixel_and_coverage_failures_saved_before_reocr_failure(self):
        mask = {"mask_id": "mask_001", "block_id": "block_0001",
                "rect": [4, 4, 10, 10], "bbox": BOX}
        with TemporaryDirectory() as directory:
            path = Path(directory)
            image = path / "image.png"
            Image.new("RGB", (40, 30), "white").save(image)
            plan = path / "plan.json"
            plan.write_text(json.dumps({"page_number": 2}), encoding="utf-8")
            report = path / "report.json"
            argv = ["image_redactor", "--image", str(image), "--output", str(image),
                    "--plan", str(plan), "--report", str(report)]
            with patch.object(sys, "argv", argv), redirect_stdout(io.StringIO()), \
                 patch.object(image_redactor, "redact_image", return_value=([mask], (40, 30))), \
                 patch.object(image_redactor, "rerun_ocr", side_effect=RuntimeError()):
                with self.assertRaises(RuntimeError):
                    image_redactor.main()
            saved = json.loads(report.read_text(encoding="utf-8"))
            self.assertEqual({hit["failure_reason_code"] for hit in failures(saved)},
                             {"MASK_PIXELS_NOT_BLACK", "MASK_COVERAGE_INSUFFICIENT"})
            self.assertTrue(all(hit["mask_id"] == "mask_001" for hit in failures(saved)))
            self.assertEqual(saved["checks"][-1]["detail"], ["mask_001", "mask_001"])
            self.assertEqual(saved["image_size"], SIZE)

    def test_mask_text_and_known_sources_are_preserved_together(self):
        report = {**REPORT, "masks": [{"mask_id": "mask_001", "rect": BOX, "block_id": "block_0001"}]}
        result = page_result(VALUE, page=2, plan={"known_values": [known()], "masks": []},
                             report=report, extra=[known()])
        hits = failures(result)
        self.assertEqual({hit["failure_reason_code"] for hit in hits},
                         {"TEXT_INSIDE_MASK", "KNOWN_VALUE_MATCH"})
        self.assertEqual({hit.get("known_value_source") for hit in hits},
                         {None, "MASK_PLAN", "EXPECTED_PII"})
        self.assertTrue(all(hit["bbox"] == BOX and hit["coordinate_source"] == "REOCR" for hit in hits))
        self.assertEqual(statuses(result)["no_known_pii_in_final_json"], "NOT_RUN")
        self.assertNotIn(VALUE, json.dumps(result["diagnostics"]))

    def test_rescan_distinguishes_fallback_confidence_and_recognizer_score(self):
        fixture = "Zzsynthetic"

        def analyze(text):
            start = text.find(fixture)
            if start >= 0:
                return [SimpleNamespace(start=start, end=start + len(fixture),
                                        entity_type="MRN", score=0.82,
                                        recognition_metadata={"recognizer_name": "FixtureRecognizer"})]
            return []

        result = page_result("Patient Name: Qqfixture", fixture,
                             service=SimpleNamespace(analyze=analyze))
        hits = {hit["failure_reason_code"]: hit for hit in failures(result)}
        recognized = hits["PRESIDIO_RESCAN_MATCH"]
        fallback = hits["LABEL_FALLBACK_MATCH"]
        self.assertEqual((recognized["ocr_confidence"], recognized["score"], recognized["score_source"]),
                         (0.91, 0.82, "PRESIDIO"))
        self.assertTrue(recognized["rule_id"].endswith(".FixtureRecognizer"))
        self.assertEqual((fallback["recognizer_name"], fallback["score_source"]), (None, "HEURISTIC"))
        safe_json = json.dumps(result["diagnostics"])
        self.assertNotIn(fixture, safe_json)
        self.assertNotIn("Qqfixture", safe_json)

    def test_cross_block_and_unmappable_normalized_hits(self):
        result = page_result("SYNTH", "FIXTURE77", extra=[known()])
        hit, = failures(result)
        self.assertEqual(hit["failure_reason_code"], "KNOWN_VALUE_CROSS_BLOCK_MATCH")
        self.assertIsNone(hit["bbox"])
        self.assertEqual([pos["block_id"] for pos in hit["source_spans"]], ["block_0001", "block_0002"])
        unlocated, = failures(page_result("cafe", "\u0301x", extra=[known("caf\u00e9x")]))
        self.assertEqual(unlocated["coordinate_source"], "UNKNOWN")
        self.assertIsNone(unlocated["bbox"])
        self.assertEqual(unlocated["source_spans"], [])

    def test_final_json_has_no_invented_coordinates(self):
        result = page_result("fixture", extra=[known()], source=VALUE + ".png")
        hit, = failures(result)
        self.assertEqual(hit["failure_reason_code"], "PAGE_FINAL_JSON_KNOWN_VALUE_MATCH")
        self.assertEqual(statuses(result)["no_known_pii_in_final_json"], "FAIL")
        self.assertIsNone(hit["block_id"])
        self.assertEqual(hit["coordinate_source"], "UNKNOWN")

    def test_legacy_report_keeps_success_and_final_contract(self):
        result = page_result("fixture")
        self.assertTrue(result["passed_automated_checks"])
        self.assertEqual(result["final"]["review_status"], "PENDING_REVIEW")
        self.assertFalse(result["final"]["cloud_upload_allowed"])
        self.assertEqual(statuses(result)["no_known_pii_in_final_json"], "PASS")
        self.assertNotIn("diagnostics", result["final"])

    def test_page_failure_saves_private_report_and_stays_failed_on_write_error(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            output = root / "result.json"
            report = root / "private" / "verification.json"
            files = {"plan": {"known_values": [known()], "masks": [], "review_items": []},
                     "report": REPORT, "reocr-json": reocr(VALUE)}
            argv = ["verify_deid", "--output", str(output), "--verification-report", str(report)]
            for name, data in files.items():
                path = root / f"{name}.json"
                path.write_text(json.dumps(data), encoding="utf-8")
                argv.extend([f"--{name}", str(path)])
            with patch.object(sys, "argv", argv), \
                 patch("presidio_service.PresidioService", return_value=EMPTY_SERVICE):
                with redirect_stdout(io.StringIO()) as stdout, self.assertRaises(SystemExit) as exit_info:
                    verify_deid.main()
                self.assertEqual(exit_info.exception.code, 2)
                self.assertNotIn(VALUE, stdout.getvalue())
                saved = json.loads(report.read_text(encoding="utf-8"))
                self.assertNotIn(VALUE, json.dumps(saved["diagnostics"]))
                self.assertFalse(output.exists())

                report.unlink()
                report.mkdir()
                with redirect_stdout(io.StringIO()) as stdout, self.assertRaises(SystemExit) as exit_info:
                    verify_deid.main()
                self.assertEqual(exit_info.exception.code, 2)
                self.assertIn("PAGE_DIAGNOSTIC_WRITE_FAILED", stdout.getvalue())
                self.assertNotIn(str(root), stdout.getvalue())
                self.assertFalse(output.exists())

    def test_cross_page_and_merged_json_failures_write_private_report(self):
        for split in (True, False):
            with self.subTest(split=split), TemporaryDirectory() as directory:
                root = Path(directory)
                private = root / "private"
                private.mkdir()
                texts = ("SYNTH", "FIXTURE77") if split else ("first", "second")
                pages = [page_result(t, page=i)["final"] for i, t in enumerate(texts, 1)]
                page_paths, plan_paths = [], []
                for index, page in enumerate(pages):
                    page_path = private / f"page{index}.json"
                    plan_path = private / f"plan{index}.json"
                    page_path.write_text(json.dumps(page), encoding="utf-8")
                    plan_path.write_text(json.dumps({"known_values": [] if index else [known()]}),
                                         encoding="utf-8")
                    page_paths.append(page_path)
                    plan_paths.append(plan_path)
                args = SimpleNamespace(merge_pages=page_paths, merge_plans=plan_paths,
                                       source_file=VALUE + ".pdf", output=root / "result.json",
                                       private_record=private / "record.json")
                with redirect_stdout(io.StringIO()) as stdout, self.assertRaises(SystemExit) as exit_info:
                    verify_deid.main_merge(args)
                self.assertEqual(exit_info.exception.code, 2)
                self.assertNotIn(VALUE, stdout.getvalue())
                self.assertFalse(args.output.exists())
                saved = (private / "result_merge_verification_report.json").read_text(encoding="utf-8")
                self.assertNotIn(VALUE, saved)
                result = json.loads(saved)
                hit, = failures(result)
                expected = "KNOWN_VALUE_CROSS_PAGE_MATCH" if split else "MERGED_JSON_KNOWN_VALUE_MATCH"
                self.assertEqual(hit["failure_reason_code"], expected)
                self.assertEqual(statuses(result)["no_known_pii_in_merged_json"],
                                 "NOT_RUN" if split else "FAIL")
                if split:
                    self.assertEqual([pos["page_number"] for pos in hit["source_spans"]], [1, 2])

    def test_image_exception_has_fixed_output_and_original_exit(self):
        with TemporaryDirectory() as directory:
            plan = Path(directory) / "plan.json"
            plan.write_text("{}", encoding="utf-8")
            with patch.object(sys, "argv", ["image_redactor", "--plan", str(plan)]), \
                 patch.object(image_redactor, "redact_image", side_effect=RuntimeError(VALUE)), \
                 redirect_stdout(io.StringIO()) as stdout, self.assertRaises(SystemExit) as exit_info:
                image_redactor.main()
            self.assertEqual(exit_info.exception.code, 2)
            self.assertEqual(stdout.getvalue().strip(), "IMAGE_REDACTION_ERROR")
