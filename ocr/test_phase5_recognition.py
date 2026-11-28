"""Synthetic regressions for MRN semantics, conservative residue, and review masks."""

from types import SimpleNamespace
import unittest

from presidio_analyzer import RecognizerResult

from custom_recognizers import MRNRecognizer
from extract_report_fields import extract
from presidio_service import PresidioService
from test_patient_deid import DetectorTestBase
from verify_deid import build_review_items, find_known_residue, merge_pages, verify


def mrn(value):
    return {"value": value, "kind": "full", "entity_type": "MRN"}


class MrnRecognizerTest(unittest.TestCase):
    def test_complete_labeled_mrns_include_short_unicode_and_punctuation_values(self):
        service = MRNRecognizer()
        for value in ("A", "AB", "7", "零Ａ٠", "0008", "AB/001_23.-", "Z" * 50):
            for label in ("MRN:", "病歷號碼：", "病歷號 / MRN:", "MRN "):
                with self.subTest(length=len(value), label=label):
                    text = label + " " + value
                    hits = service.analyze(text, ["MRN"])
                    self.assertEqual([(text[d.start:d.end]) for d in hits], [value])

    def test_invalid_long_fragment_and_unlabeled_values_never_match(self):
        service = MRNRecognizer()
        for text in (
            "MRN: " + "Z" * 51, "MRN: /AB001", "MRN: AB@005", "MRN: AB 005",
            "MRN: A²", "MRN unknown", "MRN Height 180", "xMRN: AB001",
            "Pressure 120/80", "Study ID: AB001", "AB001",
        ):
            with self.subTest(text=text):
                self.assertEqual(service.analyze(text, ["MRN"]), [])


class Phase5IsolationTest(DetectorTestBase):
    def test_short_and_numeric_residue_needs_proven_measurement_to_exclude(self):
        for text in ("BP 120/80 mmHg", "血壓：120/80"):
            self.assertEqual(find_known_residue([text], [mrn("20")]), [])
        for texts in (
            ["MRN: 20"], ["值 120/80"], ["120/80"], ["Study ID: 20"], ["2", "0"],
            ["MRN: 20", "BP 120/80"], ["BP 120/80", "5"],
        ):
            with self.subTest(texts=texts):
                value = "805" if texts == ["BP 120/80", "5"] else "20"
                self.assertTrue(find_known_residue(texts, [mrn(value)]))
        self.assertTrue(find_known_residue(["LAD 007"], [mrn("007")]))

    def test_short_mrn_does_not_match_generated_numbers_or_keys_but_filename_blocks(self):
        plan = {"known_values": [], "masks": [], "review_items": []}
        report = {"checks": [{"passed": True}], "masks": []}
        reocr = {"blocks": [{"text": "BP 120/80", "bbox": [20, 20, 200, 48], "confidence": 0.99}],
                 "source_image": "synthetic.png", "image_size": {"width": 200, "height": 48}}
        known = [mrn("20"), mrn("ID")]
        result = verify(plan, report, reocr, self.service, known, page=20)
        self.assertTrue(result["passed_automated_checks"])
        self.assertFalse(result["final"]["cloud_upload_allowed"])
        merged = merge_pages([result["final"]], [plan], "asset-20.pdf", known)
        self.assertIsNone(merged["final"])
        self.assertFalse(next(check["passed"] for check in merged["checks"]
                              if check["name"] == "no_known_pii_in_merged_json"))
        reocr["source_image"] = "asset-20.png"
        self.assertIsNone(verify(plan, report, reocr, self.service, known)["final"])

    def test_name_fallback_respects_clear_measurement_bed_and_time_boundaries(self):
        for description in ("床號 A12", "Bed No. A12", "14:35", "時間：14:35", "HR 72 bpm", "BP 120/80"):
            with self.subTest(description=description):
                plan = self.plan_for([("Patient Name", 20, 20, 140, 48),
                                      (description, 150, 20, 350, 48)])
                self.assertEqual(plan["status"], "HALTED")
                self.assertFalse(any(d["entity_type"] == "PATIENT_NAME" for d in plan["detections"]))
        plan = self.plan_for([("Patient Name: 林樣本", 20, 20, 200, 48),
                              ("HR 72 bpm", 210, 20, 345, 48)])
        self.assertEqual({mask["block_id"] for mask in plan["masks"]}, {"block_0001"})
        mixed = self.plan_for([("Bed: A12 Patient Name: 林樣本", 20, 20, 345, 48)])
        self.assertTrue(any(d["entity_type"] == "PATIENT_NAME" for d in mixed["detections"]))

    def test_person_heading_filter_preserves_a_person_with_similar_word(self):
        service = object.__new__(PresidioService)
        service.analyzer = SimpleNamespace(analyze=lambda text, **_: [RecognizerResult("PERSON", 0, len(text), .9)])
        self.assertEqual(service.analyze("Radiology Report:"), [])
        self.assertEqual(len(service.analyze("Casey Report")), 1)

    def test_unlabeled_neighbor_cannot_be_shared_by_different_fields(self):
        blocks = [
            {"text": text, "bbox": box, "confidence": .99}
            for text, box in [("病歷號 / MRN:", [20, 20, 150, 48]),
                              ("姓名 / Patient Name:", [20, 21, 150, 49]),
                              ("Synthetic Value", [160, 21, 350, 49])]
        ]
        fields = extract({"total_pages": 1, "pages": [{"page": 1, "blocks": blocks}]})["fields"]
        self.assertIsNone(fields["mrn"]["value"])
        self.assertIsNone(fields["patient_name"]["value"])

    def test_review_rectangles_are_joined_by_mask_identity_and_span_bbox(self):
        plans = [{"mask_id": name, "block_id": "block_0001", "bbox": box, "needs_review": True,
                  "review_reasons": ["PARTIAL_MASK_ESTIMATED"], "entity_types": ["MRN"]}
                 for name, box in (("mask_001", [30, 20, 50, 35]), ("mask_002", [200, 20, 220, 35]))]
        applied = [{**mask, "rect": rect} for mask, rect in zip(
            plans, ([27, 17, 53, 38], [197, 17, 223, 38])
        )]
        report = {"masks": applied[::-1]}
        review = build_review_items({"masks": plans, "review_items": []}, report, [], [])
        self.assertEqual([item["region"] for item in review], [item["rect"] for item in applied])
        applied[0]["bbox"] = applied[1]["bbox"]
        review = build_review_items({"masks": plans, "review_items": []}, report, [], [])
        self.assertEqual(review[0]["region"], plans[0]["bbox"])
