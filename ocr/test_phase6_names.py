"""Synthetic name layout, candidate provenance and mask coverage."""

from extract_report_fields import extract
from pii_block_detector import build_document_plans
from test_expected_pii import ATTEMPT, candidate, envelope
from expected_pii import parse_expected_pii
from test_patient_deid import DetectorTestBase, make_blocks
from verify_deid import build_review_items, find_known_residue, verify


def extract_fields(items):
    return extract({"total_pages": 1, "pages": [{"page": 1, "blocks": [
        {"text": text, "bbox": list(box), "confidence": 0.99} for text, *box in items
    ]}]})["fields"]


def name_evidence(field):
    return parse_expected_pii(envelope(*(
        candidate(row["value"], "PATIENT_NAME", page=row["page"], block_id=row["block_id"],
                  bbox=row["bbox"], confidence=row["confidence"]) for row in field["candidates"]
    )), ocr_attempt_id=ATTEMPT)


class Phase6NameTest(DetectorTestBase):
    def plan_candidates(self, items):
        field = extract_fields(items)["patient_name"]
        plan = build_document_plans({1: make_blocks(items)}, self.service, expected=name_evidence(field))[1]
        return field, plan

    def test_inline_names_keep_punctuation_and_both_language_orders(self):
        for alias, value in (
            ("病患姓名", "林樣本"),
            ("Patient Name", "Morgan J. Reed"),
            ("姓名 / Patient Name", "Reed, J. Anne-Marie"),
            ("Patient Name", "林樣本 Morgan Reed"),
            ("Patient Name", "Morgan Reed 林樣本"),
        ):
            with self.subTest(alias=alias, value=value):
                items = [(f"{alias}: {value}", 10, 20, 460, 45)]
                self.assertIn(value, [hit["value"] for hit in self.plan_for(items)["detections"]
                                      if hit["entity_type"] == "PATIENT_NAME"])
                field, plan = self.plan_candidates(items)
                self.assertEqual(field["value"], value)
                self.assertEqual(plan["status"], "READY")

    def test_adjacent_surname_initial_and_given_name_use_individual_evidence_and_pixels(self):
        from test_study_id_policy import StudyIdPolicyTest

        items = [
            ("姓名 / Patient Name:", 10, 20, 130, 45),
            ("Reed,", 140, 20, 175, 45),
            ("J.", 180, 20, 195, 45),
            ("Anne-Marie", 202, 20, 275, 45),
            ("主治醫師: 林樣本", 288, 20, 480, 45),
        ]
        field, plan = self.plan_candidates(items)
        self.assertIsNone(field["value"])
        self.assertEqual([(row["value"], row["block_id"]) for row in field["candidates"]],
                         [("Reed,", "block_0002"), ("J.", "block_0003"), ("Anne-Marie", "block_0004")])
        self.assertEqual(plan["status"], "READY")
        self.assertEqual({m["block_id"] for m in plan["masks"]},
                         {"block_0002", "block_0003", "block_0004"})
        for mask in plan["masks"]:
            mask["needs_review"] = True
        colored = [(tuple(item[1:]), "blue") for item in items[1:]]
        masks, image = StudyIdPolicyTest().render(plan, colored)
        with image:
            for box, _ in colored[:3]:
                self.assertEqual(image.crop(box).getextrema(), ((0, 0),) * 3)
            staff = image.crop(colored[3][0])
            self.assertEqual(staff.getextrema(), ((0, 0), (0, 0), (255, 255)))
        reviews = build_review_items(plan, {"masks": masks}, [], [])
        self.assertEqual({item["mask_id"]: item["region"] for item in reviews
                          if item["type"] == "MASKED_REGION"},
                         {mask["mask_id"]: mask["rect"] for mask in masks})
        self.assertTrue(find_known_residue(["J."], plan["known_values"]))
        result = verify(plan, {"masks": masks, "checks": [{"passed": True}]},
                        {"blocks": [], "source_image": "synthetic.png",
                         "image_size": {"width": 500, "height": 100}}, self.service)
        self.assertTrue(result["passed_automated_checks"])
        self.assertFalse(result["final"]["cloud_upload_allowed"])

    def test_bilingual_name_fragments_are_located_in_both_reading_orders(self):
        for first, second in (("林樣本", "Morgan Reed"), ("Morgan Reed", "林樣本")):
            with self.subTest(first=first):
                items = [("Patient Name", 10, 20, 125, 45),
                         (first, 140, 20, 260, 45), (second, 270, 20, 420, 45)]
                field, plan = self.plan_candidates(items)
                self.assertIsNone(field["value"])
                self.assertEqual([row["value"] for row in field["candidates"]], [first, second])
                self.assertEqual(plan["status"], "READY")
                self.assertEqual({m["block_id"] for m in plan["masks"]}, {"block_0002", "block_0003"})

    def test_unconfirmed_continuation_keeps_candidate_and_blocks(self):
        items = [
            ("Patient Name", 10, 20, 130, 45),
            ("Morgan", 140, 20, 200, 45),
            ("Reed", 245, 20, 290, 45),
        ]
        field, plan = self.plan_candidates(items)
        self.assertIsNone(field["value"])
        self.assertEqual([row["value"] for row in field["candidates"]], ["Morgan"])
        self.assertEqual(plan["status"], "HALTED")
        self.assertIn("PATIENT_NAME_CONTINUATION_UNVERIFIED", {h["reason"] for h in plan["halt_reasons"]})

    def test_overlapping_alternatives_do_not_choose_a_neighbor_by_ocr_order(self):
        items = [("Patient Name", 10, 20, 130, 45),
                 ("Morgan Reed", 140, 20, 270, 45),
                 ("Taylor Sample", 143, 20, 265, 45)]
        field, plan = self.plan_candidates(items)
        self.assertIsNone(field["value"])
        self.assertFalse(field["candidates"])
        self.assertEqual(plan["status"], "HALTED")
        self.assertIn("PATIENT_NAME_CONTINUATION_UNVERIFIED", {h["reason"] for h in plan["halt_reasons"]})

    def test_identical_and_conflicting_names_remain_individual_candidates(self):
        for second, status in (("Morgan Reed", "READY"), ("Taylor Sample", "HALTED")):
            items = [("Patient Name: Morgan Reed", 10, 20, 450, 45),
                     (f"Patient Name: {second}", 10, 70, 450, 95)]
            with self.subTest(status=status):
                field, plan = self.plan_candidates(items)
                self.assertEqual(len(field["candidates"]), 2)
                self.assertEqual(field["value"], "Morgan Reed" if status == "READY" else None)
                self.assertEqual(plan["status"], status)
                if status == "HALTED":
                    self.assertIn("PATIENT_NAME_CANDIDATES_CONFLICT", {h["reason"] for h in plan["halt_reasons"]})

    def test_single_character_chinese_fragment_keeps_evidence_and_blocks(self):
        items = [("Patient Name", 10, 20, 130, 45), ("林", 140, 20, 165, 45),
                 ("樣本", 170, 20, 218, 45)]
        field, plan = self.plan_candidates(items)
        self.assertIsNone(field["value"])
        self.assertEqual([row["value"] for row in field["candidates"]], ["林", "樣本"])
        self.assertEqual({m["block_id"] for m in plan["masks"]}, {"block_0002", "block_0003"})
        self.assertIn("PATIENT_NAME_FRAGMENT_UNVERIFIABLE", {h["reason"] for h in plan["halt_reasons"]})
        self.assertEqual(plan["status"], "HALTED")

    def test_aligned_surname_and_given_name_across_two_rows(self):
        items = [("Patient Name", 20, 10, 160, 30),
                 ("Morgan", 20, 35, 90, 55), ("Reed", 20, 60, 70, 80)]
        field, plan = self.plan_candidates(items)
        self.assertIsNone(field["value"])
        self.assertEqual([row["value"] for row in field["candidates"]], ["Morgan", "Reed"])
        self.assertEqual(plan["status"], "READY")
        self.assertEqual({mask["block_id"] for mask in plan["masks"]}, {"block_0002", "block_0003"})

    def test_staff_heading_and_neighbor_field_are_not_patient_candidates(self):
        items = [("醫療人員", 10, 20, 200, 50), ("姓名: 林樣本", 10, 65, 300, 90)]
        self.assertEqual(extract_fields(items)["patient_name"]["candidates"], [])
        items = [("Patient Name", 10, 20, 130, 45),
                 ("Morgan Reed Age: 45", 140, 20, 330, 45)]
        field, plan = self.plan_candidates(items)
        self.assertEqual(field["value"], "Morgan Reed")
        self.assertEqual(plan["status"], "READY")
        self.assertLess(plan["masks"][0]["bbox"][2], 330)

    def test_inline_staff_bed_time_and_measurement_end_the_name_span(self):
        for tail in ("Physician: Taylor Sample", "主治醫師: 林樣本", "Bed: A12",
                     "報告時間：14:35", "BP 120/80 mmHg", "Lab Results:"):
            with self.subTest(tail=tail):
                text = "Patient Name: Morgan Reed  " + tail
                field, plan = self.plan_candidates([(text, 10, 20, 470, 45)])
                self.assertEqual(field["value"], "Morgan Reed")
                self.assertEqual(plan["status"], "READY")
                self.assertEqual({d["value"] for d in plan["detections"]
                                  if d["entity_type"] == "PATIENT_NAME"}, {"Morgan Reed"})

    def test_parallel_fields_and_mrn_preserve_original_value(self):
        items = [("姓名 / Patient Name:", 10, 20, 130, 45), ("Morgan Reed", 145, 20, 260, 45),
                 ("病歷號 / MRN:", 275, 20, 350, 45), ("Ab/001_23", 360, 20, 460, 45)]
        fields = extract_fields(items)
        self.assertEqual(fields["patient_name"]["value"], "Morgan Reed")
        self.assertEqual(fields["mrn"]["value"], "Ab/001_23")
