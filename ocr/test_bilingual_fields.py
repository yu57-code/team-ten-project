"""Synthetic extraction and masking tests for slash-separated field aliases."""

from extract_report_fields import extract
from pii_block_detector import build_document_plans
from test_expected_pii import ATTEMPT, candidate, envelope, parse_expected_pii
from test_patient_deid import DetectorTestBase, make_blocks


MRN = "Ab/001_23"
NAME = "林樣本"
BOX = (10, 20, 490, 45)


def fields_for(*items):
    return extract({"total_pages": 1, "pages": [{"page": 1, "blocks": [
        {"text": text, "bbox": list(box), "confidence": 0.99} for text, *box in items
    ]}]})["fields"]


class BilingualFieldTest(DetectorTestBase):
    def test_same_field_alias_pairs_in_both_orders(self):
        for label in ("病歷號 / MRN:", "MRN / 病歷號碼：", "病歷號/MRN",
                      "MRN/Medical Record Number:", "病歷號碼:", "MRN:"):
            with self.subTest(label=label):
                field = fields_for((f"{label} {MRN}", *BOX))["mrn"]
                self.assertEqual(field["value"], MRN)
                self.assertEqual(field["candidates"], [
                    {"value": MRN, "page": 1, "block_id": "block_0001", "bbox": list(BOX),
                     "confidence": 0.99, "source": "PADDLEOCR", "review_status": "UNVERIFIED"}
                ])
        for label in ("姓名 / Patient Name:", "Patient Name / 病患姓名：", "病患姓名:", "Patient Name:"):
            with self.subTest(label=label):
                self.assertEqual(fields_for((f"{label} {NAME}", *BOX))["patient_name"]["value"], NAME)

    def test_multiple_fields_on_one_line_with_and_without_colons(self):
        for text in (
            f"姓名 / Patient Name: {NAME}  病歷號 / MRN: {MRN}",
            f"姓名/Patient Name {NAME}  MRN/病歷號碼 {MRN}",
        ):
            with self.subTest(text=text):
                fields = fields_for((text, *BOX))
                self.assertEqual(fields["patient_name"]["value"], NAME)
                self.assertEqual(fields["mrn"]["value"], MRN)

    def test_date_and_medical_slashes_are_not_split(self):
        text = ("出生日期 / Date of Birth: 2001/02/03  報告日期 / Report Date：2025/04/05"
                "  報告類型 / Report Type: BP 120/80")
        fields = fields_for((text, *BOX))
        self.assertEqual(fields["birth_date"]["value"], "2001/02/03")
        self.assertEqual(fields["report_date"]["value"], "2025/04/05")
        self.assertEqual(fields["report_type"]["value"], "BP 120/80")

    def test_unlike_aliases_and_english_partial_words_do_not_join(self):
        for text in ("性別 / 年齡: 42", "性別/年齡: 42", "Gender / Age: 42"):
            with self.subTest(text=text):
                fields = fields_for((text, *BOX))
                self.assertIsNone(fields["gender"]["value"])
                self.assertEqual(fields["age"]["value"], "42")
        self.assertIsNone(fields_for(("MRNish: Q1234", *BOX))["mrn"]["value"])
        self.assertIsNone(fields_for(("Patient Nameology: Synthetic", *BOX))["patient_name"]["value"])
        self.assertEqual(fields_for(("MRN: /AB001", *BOX))["mrn"]["value"], "/AB001")

    def test_missing_values_do_not_borrow_next_field(self):
        for text in (f"姓名 / Patient Name: 病歷號/MRN: {MRN}",
                     f"姓名 / Patient Name: {NAME} 病歷號/MRN:"):
            with self.subTest(text=text):
                fields = fields_for((text, 10, 20, 300, 45), ("Synthetic neighbor", 320, 20, 490, 45))
                self.assertEqual(fields["patient_name"]["value"], NAME if NAME in text else None)
                self.assertEqual(fields["mrn"]["value"], MRN if MRN in text else None)
        fields = fields_for(("病歷號 / MRN:", 10, 20, 200, 45), ("報告日期 / Report Date: 2025/04/05", 220, 20, 490, 45))
        self.assertIsNone(fields["mrn"]["value"])

    def test_expected_pii_and_pixel_masks_use_each_value_span(self):
        from test_study_id_policy import StudyIdPolicyTest
        from pii_block_detector import value_bbox

        text = (f"姓名 / Patient Name: {NAME}     報告類型 / Report Type: BP 120/80"
                f"     病歷號 / MRN: {MRN}     Study ID: EX8321")
        fields = fields_for((text, *BOX))
        self.assertEqual(fields["report_type"]["value"], "BP 120/80")
        blocks = make_blocks([(text, *BOX)])
        evidence = [candidate(MRN, bbox=list(BOX)), candidate(NAME, "PATIENT_NAME", bbox=list(BOX))]
        expected = parse_expected_pii(envelope(*evidence), ocr_attempt_id=ATTEMPT)
        plan = build_document_plans({1: blocks}, self.service, expected=expected)[1]
        self.assertEqual(plan["status"], "READY")
        locations = {(d["entity_type"], d["start"], d["end"]) for d in plan["detections"]
                     if d["method"] == "expected_pii_location"}
        self.assertEqual(locations, {("MRN", text.index(MRN), text.index(MRN) + len(MRN)),
                                     ("PATIENT_NAME", text.index(NAME), text.index(NAME) + len(NAME))})
        medical = tuple(value_bbox(blocks[0], text.index("120/80"), text.index("120/80") + 6, margin=0))
        study = tuple(value_bbox(blocks[0], text.index("EX8321"), margin=0))
        regions = [(medical, "red"), (study, "blue")]
        for value in (MRN, NAME):
            start = text.index(value)
            regions.append((tuple(value_bbox(blocks[0], start, start + len(value), margin=0)), "green"))
        masks, image = StudyIdPolicyTest().render(plan, regions)
        with image:
            self.assertEqual(len(masks), 2)
            self.assertEqual(image.crop(medical).getextrema(), ((255, 255), (0, 0), (0, 0)))
            self.assertEqual(image.crop(study).getextrema(), ((0, 0), (0, 0), (255, 255)))
            for region, _ in regions[2:]:
                self.assertEqual(image.crop(region).getextrema(), ((0, 0),) * 3)

    def test_full_slash_mrn_is_protected_without_expected_pii(self):
        text = f"病歷號 / MRN: {MRN}  檢查單號: EX8321"
        plan = self.plan_for([(text, *BOX)])
        spans = [(d["start"], d["end"]) for d in plan["detections"] if d["entity_type"] == "MRN"]
        self.assertIn((text.index(MRN), text.index(MRN) + len(MRN)), spans)
        self.assertEqual(plan["masks"][0]["entity_types"], ["MRN"])

    def test_redacted_labels_alone_pass_rescan_but_residue_fails(self):
        from verify_deid import verify

        plan = self.plan_for([(f"病歷號 / MRN: {MRN}", *BOX)])
        report = {"checks": [{"passed": True}], "masks": []}
        for text, passes in (("病歷號 / MRN:", True), (f"病歷號 / MRN: {MRN}", False)):
            with self.subTest(passes=passes):
                result = verify(plan, report, {
                    "blocks": [{"text": text, "confidence": 0.99, "bbox": list(BOX)}],
                    "source_image": "synthetic.png", "image_size": {"width": 500, "height": 100},
                }, self.service)
                self.assertEqual(result["passed_automated_checks"], passes)
                if passes:
                    self.assertFalse(result["final"]["cloud_upload_allowed"])

    def test_missing_paired_mrn_still_halts_before_neighboring_field(self):
        plan = self.plan_for([
            (f"姓名 / Patient Name: {NAME} 病歷號 / MRN:", 10, 20, 300, 45),
            ("報告類型 / Report Type: BP 120/80", 320, 20, 490, 45),
        ])
        self.assertEqual(plan["status"], "HALTED")
        self.assertIn("LABEL_WITHOUT_LOCATABLE_VALUE",
                      {item["reason"] for item in plan["halt_reasons"] if item["entity_type"] == "MRN"})
        self.assertNotIn("block_0002", {mask["block_id"] for mask in plan["masks"]})
