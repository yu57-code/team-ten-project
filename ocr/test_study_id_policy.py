"""Synthetic STUDY_ID policy tests. Run with .venv-deid and OCR venv Pillow."""

from pathlib import Path
from tempfile import TemporaryDirectory

from PIL import Image

from custom_recognizers import StudyIdRecognizer
from deid_rules import KEEP_ENTITIES, MASK_ENTITIES, match_field_label
from image_redactor import padded_rect, redact_image
from pii_block_detector import build_document_plans, build_mask_plan, field_segments
from test_patient_deid import DetectorTestBase, make_blocks
from verify_deid import merge_pages, verify


STUDY = "EX00281"
MRN = "AB002631"
NAME = "王測試"
NATIONAL_ID = "A123456789"  # Synthetic checksum test fixture.
PHONE = "0912345678"
ADDRESS = "測試市測試區範例路88號"
EMAIL = "fixture@example.invalid"
BOX = (20, 20, 460, 48)
STUDY_LABELS = (
    "檢查單號", "檢查編號", "檢查號碼", "Study ID", "Study Number",
    "Accession Number", "Exam Number",
)
DIRECT_FIELDS = (
    ("病患姓名", NAME, "PATIENT_NAME"),
    ("MRN", MRN, "MRN"),
    ("身分證字號", NATIONAL_ID, "TW_NATIONAL_ID"),
    ("電話", PHONE, "PHONE_NUMBER"),
    ("地址", ADDRESS, "ADDRESS"),
    ("Email", EMAIL, "EMAIL_ADDRESS"),
)


def known(value, entity):
    return {"value": value, "kind": "full", "entity_type": entity}


def checks(result):
    return {check["name"]: check["passed"] for check in result["checks"]}


class StudyIdPolicyTest(DetectorTestBase):
    def plan(self, *texts):
        return self.plan_for([
            (text, BOX[0], 20 + 50 * i, BOX[2], 48 + 50 * i)
            for i, text in enumerate(texts)
        ])

    def render(self, plan, colored_regions):
        with TemporaryDirectory() as directory:
            source = Path(directory) / "synthetic.png"
            target = Path(directory) / "redacted.png"
            with Image.new("RGB", (500, 100), "white") as image:
                for box, color in colored_regions:
                    image.paste(color, box)
                image.save(source)
            masks, _ = redact_image(source, plan, target)
            with Image.open(target) as saved:
                return masks, saved.copy()

    def verify_text(self, plan, *texts, extra=(), page=1):
        report = {"checks": [{"passed": True}], "masks": []}
        reocr = {
            "source_image": "synthetic.png",
            "image_size": {"width": 500, "height": 300},
            "blocks": [
                {"text": text, "confidence": 0.99, "bbox": [20, 20 + i * 40, 460, 48 + i * 40]}
                for i, text in enumerate(texts)
            ],
        }
        return verify(plan, report, reocr, self.service, extra, "pdf", page)

    def assert_span(self, plan, text, value, entity):
        start = text.index(value)
        self.assertEqual(
            {(d["start"], d["end"]) for d in plan["detections"] if d["entity_type"] == entity},
            {(start, start + len(value))},
        )
        self.assertEqual(plan["status"], "READY")

    def test_each_study_label_is_retained(self):
        self.assertIn("STUDY_ID", KEEP_ENTITIES)
        self.assertNotIn("STUDY_ID", MASK_ENTITIES)
        for label in STUDY_LABELS:
            with self.subTest(label=label):
                text = f"{label}: {STUDY}"
                self.assertEqual(match_field_label(text)[1], "STUDY_ID")
                self.assertTrue(StudyIdRecognizer().analyze(text, ["STUDY_ID"]))
                for value in (STUDY, "7"):  # Recognizer hit and would-be fallback.
                    plan = self.plan(f"{label}: {value}")
                    self.assertEqual(plan["masks"], [])
                    self.assertEqual(plan["known_values"], [])

    def test_repeated_study_values_are_retained_across_pages(self):
        pages = {
            1: make_blocks([(f"檢查單號: {STUDY}", *BOX), (f"編號: {STUDY}", 20, 60, 460, 88)]),
            2: make_blocks([(f"Study ID: {STUDY}", *BOX)]),
        }
        for page, plan in build_document_plans(pages, self.service).items():
            with self.subTest(page=page):
                self.assertEqual(plan["masks"], [])
                self.assertEqual(plan["known_values"], [])
                self.assertEqual(plan["detections"], [])

    def test_study_known_value_is_ignored(self):
        blocks = make_blocks([(f"編號: {STUDY}", *BOX)])
        plan = build_mask_plan(blocks, self.service, document_known_values=[known(STUDY, "STUDY_ID")])
        self.assertEqual(plan["detections"], [])
        self.assertEqual(plan["known_values"], [])
        self.assertEqual(plan["masks"], [])

    def test_generic_number_is_a_boundary_not_a_study_entity(self):
        for text in (f"編號: {STUDY}", "編號1234"):
            with self.subTest(text=text):
                self.assertEqual(match_field_label(text)[:2], (None, None))

    def test_direct_fields_keep_full_spans_and_pixel_coverage(self):
        for label, value, entity in DIRECT_FIELDS:
            with self.subTest(entity=entity):
                text = f"{label}: {value}"
                plan = self.plan(text)
                self.assert_span(plan, text, value, entity)
                masks, image = self.render(plan, [(BOX, "red")])
                with image:
                    left, top, right, bottom = masks[0]["bbox"]
                    self.assertLess(left, right)
                    self.assertEqual(right, BOX[2])
                    self.assertEqual(image.crop((left, top, right, bottom)).getextrema(), ((0, 0),) * 3)

    def test_direct_identifiers_win_on_both_study_and_generic_numbers(self):
        fixtures = (
            ("MRN", MRN, "MRN", "檢查單號"),
            ("MRN", MRN, "MRN", "編號"),
            ("身分證字號", NATIONAL_ID, "TW_NATIONAL_ID", "檢查單號"),
            ("電話", PHONE, "PHONE_NUMBER", "檢查單號"),
        )
        for origin, value, entity, label in fixtures:
            with self.subTest(entity=entity, label=label):
                pages = {
                    1: make_blocks([(f"{origin}: {value}", *BOX)]),
                    2: make_blocks([(f"{label}: {value}", *BOX)]),
                }
                second = build_document_plans(pages, self.service)[2]
                self.assertIn(entity, second["masks"][0]["entity_types"])
                self.assertIn(known(value, entity), second["known_values"])

    def test_mixed_fields_preserve_exact_offsets_and_number_pixels(self):
        fixtures = (
            (f"MRN: {MRN} 檢查單號: {STUDY}", MRN, "MRN"),
            (f"檢查單號: {STUDY} MRN: {MRN}", MRN, "MRN"),
            (f"病患姓名: {NAME} 編號: {STUDY}", NAME, "PATIENT_NAME"),
            (f"編號: {STUDY} 病患姓名: {NAME}", NAME, "PATIENT_NAME"),
            (f"MRN {MRN} 檢查單號 {STUDY}", MRN, "MRN"),
            (f"檢查單號 {STUDY} MRN {MRN}", MRN, "MRN"),
        )
        for text, value, entity in fixtures:
            with self.subTest(text=text):
                plan = self.plan(text)
                self.assert_span(plan, text, value, entity)
                self.assertTrue(plan["protected_number_regions"])
                region = tuple(plan["protected_number_regions"][0])
                masks, image = self.render(plan, [(region, "blue")])
                with image:
                    self.assertEqual(image.crop(region).getextrema(), ((0, 0), (0, 0), (255, 255)))
                    self.assertEqual(image.crop(tuple(masks[0]["bbox"])).getextrema(), ((0, 0),) * 3)

    def test_no_separator_between_mrn_and_study_label_keeps_boundary(self):
        text = f"MRN {MRN}檢查單號{STUDY}"
        plan = self.plan(text)
        self.assert_span(plan, text, MRN, "MRN")
        self.assertTrue(plan["protected_number_regions"])
        self.assertIn("NUMBER_FIELD_OVERLAPS_REQUIRED_MASK", plan["masks"][0]["review_reasons"])

    def test_joined_chinese_labels_and_english_word_boundaries(self):
        for label in ("檢查單號", "檢查編號", "檢查號碼", "編號"):
            with self.subTest(label=label):
                text = label + STUDY
                expected = None if label == "編號" else "STUDY_ID"
                self.assertEqual(match_field_label(text), (
                    None if expected is None else "Study Number", expected, len(label)
                ))
                self.assertEqual(field_segments(text), [(0, len(text), True)])
                self.assertEqual(self.plan(text)["masks"], [])
        for text in ("PreStudy ID", "Study Identity", "Exam Numbering", "Accession Number7"):
            with self.subTest(text=text):
                self.assertIsNone(match_field_label(text))
                self.assertEqual(field_segments(text), [(0, len(text), False)])

    def test_fallback_stops_at_same_block_number_boundary(self):
        for text, value, entity in (
            (f"MRN: 7 檢查單號: {STUDY}", "7", "MRN"),
            (f"病患姓名: 王 編號: {STUDY}", "王", "PATIENT_NAME"),
        ):
            with self.subTest(entity=entity):
                plan = self.plan(text)
                self.assert_span(plan, text, value, entity)
                self.assertEqual({d["method"] for d in plan["detections"]}, {"label_fallback"})

    def test_fallback_stops_at_adjacent_number_block(self):
        for label, value, number, entity in (
            ("MRN", "7", "檢查單號", "MRN"),
            ("病患姓名", "王", "編號", "PATIENT_NAME"),
        ):
            with self.subTest(entity=entity):
                plan = self.plan_for([
                    (label, 10, 20, 80, 45),
                    (value, 85, 20, 105, 45),
                    (f"{number}: {STUDY}", 110, 20, 350, 45),
                ])
                self.assertEqual(
                    {(d["block_id"], d["entity_type"], d["method"]) for d in plan["detections"]},
                    {("block_0002", entity, "label_fallback")},
                )

    def test_unlocatable_direct_field_still_halts(self):
        for label in ("MRN", "病患姓名", "身分證字號"):
            with self.subTest(label=label):
                plan = self.plan(f"{label}: 檢查單號: {STUDY}")
                self.assertEqual(plan["status"], "HALTED")
                self.assertEqual(plan["halt_reasons"][0]["reason"], "LABEL_WITHOUT_LOCATABLE_VALUE")

    def test_missing_mrn_after_study_without_colon_still_halts(self):
        self.assertEqual(self.plan(f"檢查單號 {STUDY} MRN")["status"], "HALTED")

    def test_inline_mrn_does_not_borrow_unconfirmed_text(self):
        for suffix in ("MRN:", "MRN unknown", f"MRN {MRN} notes"):
            with self.subTest(suffix=suffix):
                plan = self.plan_for([
                    (f"檢查單號 {STUDY} {suffix}", 20, 20, 400, 48),
                    ("ZZ000011", 410, 20, 480, 48),
                ])
                self.assertEqual(plan["status"], "HALTED")
                self.assertEqual(plan["halt_reasons"][0]["entity_type"], "MRN")
        for fragment in ("xMRN", "MRNValue", f"{STUDY}MRN"):
            with self.subTest(fragment=fragment):
                self.assertEqual(self.plan(f"檢查單號 {STUDY} {fragment}")["status"], "READY")

    def test_adjacent_number_padding_preserves_pixels(self):
        number_box = (111, 20, 350, 48)
        plan = self.plan_for([
            (f"MRN: {MRN}", 10, 20, 110, 48),
            (f"檢查單號: {STUDY}", *number_box),
        ])
        masks, image = self.render(plan, [(number_box, "blue")])
        with image:
            base = masks[0]["bbox"]
            self.assertGreater(padded_rect(base, (500, 100))[2], number_box[0])
            self.assertEqual(masks[0]["rect"][2], number_box[0])
            self.assertEqual(image.getpixel((109, 25)), (0, 0, 0))
            self.assertEqual(image.crop(number_box).getextrema(), ((0, 0), (0, 0), (255, 255)))

    def test_required_overlap_keeps_base_mask_and_marks_review(self):
        number_box = (100, 20, 350, 48)
        plan = self.plan_for([
            (f"MRN: {MRN}", 10, 20, 110, 48),
            (f"檢查單號: {STUDY}", *number_box),
        ])
        mask = plan["masks"][0]
        self.assertTrue(mask["needs_review"])
        self.assertIn("NUMBER_FIELD_OVERLAPS_REQUIRED_MASK", mask["review_reasons"])
        masks, image = self.render(plan, [(number_box, "blue")])
        with image:
            self.assertEqual(masks[0]["bbox"][2], 110)
            self.assertEqual(masks[0]["rect"][2], 110)
            self.assertEqual(image.getpixel((109, 25)), (0, 0, 0))
            self.assertEqual(image.getpixel((110, 25)), (0, 0, 255))
            self.assertEqual(image.getpixel((125, 25)), (0, 0, 255))

    def test_study_only_reocr_and_final_json_pass(self):
        plan = self.plan(f"檢查單號: {STUDY}")
        plan["known_values"] = [known(STUDY, "STUDY_ID")]  # Legacy plan.
        result = self.verify_text(plan, f"檢查單號: {STUDY}", f"編號: {STUDY}")
        self.assertTrue(result["passed_automated_checks"])
        self.assertTrue(checks(result)["no_pii_detected_on_rescan"])
        self.assertTrue(checks(result)["no_known_pii_in_final_json"])
        self.assertFalse(result["final"]["cloud_upload_allowed"])

    def test_residual_direct_pii_blocks_page(self):
        for label, value, entity in DIRECT_FIELDS[:4]:
            with self.subTest(entity=entity):
                text = f"{label}: {value}"
                result = self.verify_text(self.plan(text), text)
                self.assertFalse(checks(result)["no_known_pii_in_reocr_text"])
                self.assertFalse(checks(result)["no_pii_detected_on_rescan"])
                self.assertIsNone(result["final"])

    def test_expected_only_mrns_block_residue_without_source_masks(self):
        for provenance, value in (("upload", "UP000891"), ("confirmed", "CF000742")):
            with self.subTest(provenance=provenance):
                text = f"編號: {value}"
                plan = self.plan(text)
                self.assertEqual(plan["masks"], [])
                self.assertEqual(plan["known_values"], [])
                result = self.verify_text(plan, text, extra=[known(value, "MRN")])
                self.assertFalse(checks(result)["no_known_pii_in_reocr_text"])
                self.assertIsNone(result["final"])

    def test_study_and_direct_same_value_still_block(self):
        for value, entity in ((MRN, "MRN"), (NATIONAL_ID, "TW_NATIONAL_ID"), (PHONE, "PHONE_NUMBER")):
            with self.subTest(entity=entity):
                text = f"檢查單號: {value}"
                plan = self.plan(f"檢查單號: {STUDY}")
                plan["known_values"] = [known(value, entity), known(value, "STUDY_ID")]
                result = self.verify_text(plan, text)
                residue = next(c["detail"] for c in result["checks"] if c["name"] == "no_known_pii_in_reocr_text")
                self.assertEqual(residue, [{"entity_type": entity, "kind": "full"}])
                self.assertIsNone(result["final"])

    def test_cross_page_and_merged_json_keep_study_only(self):
        texts = (f"檢查單號: {STUDY}", f"編號: {STUDY}")
        plans = [self.plan(text) for text in texts]
        plans[0]["known_values"] = [known(STUDY, "STUDY_ID")]
        finals = [self.verify_text(plan, text, page=i)["final"]
                  for i, (plan, text) in enumerate(zip(plans, texts), 1)]
        result = merge_pages(finals, plans, "synthetic.pdf")
        self.assertEqual(checks(result), {
            "all_pages_passed_automated_checks": True,
            "no_known_pii_across_pages": True,
            "no_known_pii_in_merged_json": True,
        })
        self.assertFalse(result["final"]["cloud_upload_allowed"])
        plans[0]["known_values"].append(known(STUDY, "MRN"))
        self.assertFalse(checks(merge_pages(finals, plans, "synthetic.pdf"))["no_known_pii_across_pages"])
