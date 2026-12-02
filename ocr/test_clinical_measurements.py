"""Targeted synthetic tests for clinical values and nearby identifiers."""

from pii_block_detector import build_mask_plan
from test_patient_deid import DetectorTestBase, make_blocks
import test_study_id_policy
from test_study_id_policy import known
from verify_deid import merge_pages, verify


class ClinicalMeasurementTest(DetectorTestBase):
    def test_bilingual_patient_name_in_one_value_block_is_fully_masked(self):
        value = "王測試 Chen, K-Lin"
        plan = self.plan_for([
            ("Patient Name", 10, 10, 130, 30), (value, 180, 10, 340, 30),
            ("Age", 360, 10, 395, 30), ("64", 420, 10, 450, 30),
        ])
        self.assertEqual(plan["status"], "READY")
        self.assertEqual(set(self.masked(plan)), {"block_0002"})
        self.assertTrue(any(d["entity_type"] == "PATIENT_NAME" and d["value"] == value
                            for d in plan["detections"]))
        missing = self.plan_for([("Patient Name", 10, 10, 130, 30), ("Age", 360, 10, 395, 30)])
        self.assertEqual(missing["status"], "HALTED")

    def test_supply_decimal_only_exempts_one_digit_mrn_in_confirmed_row(self):
        def row(values, y):
            return [(value, x, y, x + 85, y + 12)
                    for value, x in zip(values, (20, 120, 220, 320, 420))]

        header = row(("Time", "Size", "Manufacturer", "Item Name", "Comment"), 25)
        items = [("Supplies Summary", 20, 8, 165, 20), *header,
                 *row(("10:04", "6 Fr", "Acme", "Device", "2.7"), 45)]
        report = {"checks": [{"passed": True}], "masks": []}
        for blocks, value, passed in ((items, "7", True), (items, "2.7", False),
                                      (items[1:], "7", False), ([*items, ("MRN: 7", 20, 70, 120, 84)], "7", False)):
            with self.subTest(value=value, passed=passed):
                plan = {"known_values": [known(value, "MRN")], "masks": [], "review_items": []}
                raw = {"source_image": "synthetic.png", "image_size": {"width": 520, "height": 100},
                       "blocks": make_blocks(blocks)}
                result = verify(plan, report, raw, self.service)
                self.assertEqual(result["passed_automated_checks"], passed, result["diagnostics"]["failures"])
                if passed:
                    self.assertIsNotNone(merge_pages([result["final"]], [plan], "synthetic.pdf")["final"])

    def test_inline_clinical_aliases_and_units(self):
        from deid_rules import clinical_field, is_clinical_value

        examples = {
            "體重": "65 kg", "體表面積／BSA": "1.8 m²", "體溫": "36.6 ℃",
            "呼吸頻率": "18 次/分", "收縮壓": "112 mmHg", "舒張壓": "71",
            "平均壓": "84", "Insp CO2": "0.3 %", "Exp CO2": "33 mmHg",
            "A Wave": "7 mmHg", "V Wave": "9", "Max dp/dt": "1850 mmHg/sec",
        }
        for label, value in examples.items():
            with self.subTest(label=label):
                text = f"{label}：{value}"
                field, end = clinical_field(text)
                self.assertTrue(is_clinical_value(field, text[end:]))

    def test_clinical_pixels_and_direct_pii(self):
        mrn_box = (110, 0, 135, 7)
        height_box = (110, 12, 146, 19)
        vital_boxes = [(20, 48, 55, 55), (119, 48, 140, 55),
                       (221, 48, 240, 55), (310, 48, 356, 55)]
        pressure_boxes = [(118, 87, 142, 94), (220, 87, 244, 94)]
        items = [
            ("MRN", 20, 0, 104, 7), ("72", *mrn_box),
            ("身高 / Height", 20, 12, 104, 19), ("172 cm", *height_box),
            ("Vital Signs", 20, 24, 112, 31),
            ("Time", 20, 36, 55, 43), ("SpO2 (%)", 109, 36, 150, 43),
            ("HR (bpm)", 207, 36, 255, 43), ("BP", 316, 36, 345, 43),
            *[(value, *box) for value, box in zip(("10:04", "98", "72", "122/78"), vital_boxes)],
            ("Pressure Summary", 20, 61, 125, 68),
            ("Site", 20, 73, 53, 80), ("HR", 115, 73, 145, 80), ("Mean", 214, 73, 249, 80),
            ("LV", 20, 87, 43, 94), ("72", *pressure_boxes[0]), ("89", *pressure_boxes[1]),
        ]
        plan = build_mask_plan(make_blocks(items), self.service, document_known_values=[
            known("72", "MRN"), known("98", "PHONE_NUMBER"), known("89", "PHONE_NUMBER"),
        ])
        self.assertEqual(plan["status"], "READY")
        self.assertEqual(set(self.masked(plan)), {"block_0002"})
        all_clinical = [height_box, *vital_boxes, *pressure_boxes]
        _, image = test_study_id_policy.StudyIdPolicyTest().render(
            plan, [(box, "blue") for box in [mrn_box, *all_clinical]]
        )
        with image:
            self.assertEqual(image.crop(mrn_box).getextrema(), ((0, 0),) * 3)
            for box in all_clinical:
                self.assertEqual(image.crop(box).getextrema(), ((0, 0), (0, 0), (255, 255)))

        def verify_blocks(items):
            return verify(plan, {"checks": [{"passed": True}], "masks": []}, {
                "source_image": "synthetic.png",
                "image_size": {"width": 500, "height": 100},
                "blocks": make_blocks(items),
            }, self.service, [known("98", "PHONE_NUMBER"), known("89", "PHONE_NUMBER")], "pdf")

        redacted = items[2:]
        result = verify_blocks(redacted)
        self.assertTrue(result["passed_automated_checks"], result["diagnostics"]["failures"])
        merged = merge_pages([result["final"]], [plan], "synthetic.pdf")
        self.assertIsNotNone(merged["final"], merged["diagnostics"]["failures"])
        result = verify_blocks(items)
        self.assertFalse(result["passed_automated_checks"])

    def test_short_phone_in_metadata_only_and_unlabeled_numbers(self):
        plan = {"known_values": [known("98", "PHONE_NUMBER")], "masks": [], "review_items": []}
        report = {"checks": [{"passed": True}], "masks": []}
        raw = {"source_image": "synthetic.png", "image_size": {"width": 500, "height": 98}}
        for text, expected in (("BP 122/78", True), ("98", False)):
            with self.subTest(expected=expected):
                reocr = {**raw, "blocks": make_blocks([(text, 20, 24, 150, 35)])}
                result = verify(plan, report, reocr, self.service)
                self.assertEqual(result["passed_automated_checks"], expected)
