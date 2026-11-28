"""Synthetic coverage of versioned known values, scoped masks, and residue."""

import unittest

from expected_pii import parse_expected_pii
from pii_block_detector import build_document_plans
from test_patient_deid import DetectorTestBase, make_blocks
from verify_deid import merge_pages, verify


ATTEMPT = "a" * 32
BOX = (20, 20, 420, 45)


def candidate(value, entity="MRN", **overrides):
    source = "OCR_MRN_CANDIDATE" if entity == "MRN" else "OCR_PATIENT_NAME_CANDIDATE"
    return {"source": source, "entity_type": entity, "value": value, "review_status": "UNVERIFIED",
            "page": 1, "block_id": "block_0001", "bbox": list(BOX), "confidence": 0.99, **overrides}


def upload(value):
    return {"source": "UPLOAD_MRN", "entity_type": "MRN", "value": value, "review_status": "UNVERIFIED"}


def manual(value, reason, **overrides):
    return {"source": "MANUAL_CONFIRMED_MRN", "entity_type": "MRN", "value": value,
            "review_status": "REVALIDATED", "correction_reason": reason, "correction_version": 1,
            "correction_request_id": "00000000-0000-0000-0000-000000000123",
            "references": [{"page": 1, "block_id": "block_0001"}], **overrides}


def envelope(*entries):
    pairs = dict.fromkeys((entry["value"], entry["entity_type"]) for entry in entries)
    return {"schema_version": "expected_pii/v1", "ocr_attempt_id": ATTEMPT, "evidence": list(entries),
            "known_values": [{"value": value, "entity_type": entity, "kind": "full"}
                             for value, entity in pairs]}


def check_status(result, name):
    return next(check["passed"] for check in result["checks"] if check["name"] == name)


class ExpectedPiiTest(DetectorTestBase):
    def plans(self, entries, *pages):
        expected = parse_expected_pii(envelope(*entries), ocr_attempt_id=ATTEMPT)
        return build_document_plans(
            {i: make_blocks(page) for i, page in enumerate(pages, 1)}, self.service, expected=expected
        )

    def check_page(self, texts, expected=(), *, image="synthetic.png", page=1):
        return verify({"known_values": [], "masks": [], "review_items": []},
                      {"checks": [{"passed": True}], "masks": []},
                      {"source_image": image, "image_size": {"width": 500, "height": 100},
                       "blocks": [{"text": t, "bbox": list(BOX), "confidence": 0.99} for t in texts]},
                      self.service, expected, source_type="pdf", page=page)

    def test_exact_match_preserves_both_sources_and_only_mrn_span(self):
        value = "AB00428"
        data = envelope(upload(value), candidate(value))
        parsed = parse_expected_pii(data)
        self.assertEqual(parsed["known_values"][0]["sources"], ["OCR_MRN_CANDIDATE", "UPLOAD_MRN"])
        plan = self.plans(data["evidence"], [(f"MRN: {value} Study ID: EX8492", *BOX)])[1]
        spans = [(d["start"], d["end"]) for d in plan["detections"]
                 if d["method"] == "expected_pii_location"]
        self.assertEqual(spans, [(5, 5 + len(value))])
        self.assertGreater(plan["protected_number_regions"][0][0], plan["masks"][0]["bbox"][0])
        self.assertLessEqual(plan["masks"][0]["bbox"][2], plan["protected_number_regions"][0][0])

    def test_correction_reasons_scope_the_original_ocr_value(self):
        for reason, original, uploaded, confirmed in (
            ("UPLOAD_MRN_INPUT_ERROR", "OCR0028", "UPL0028", "OCR0028"),
            ("OCR_RECOGNITION_ERROR", "OCR0028", "FIX0028", "FIX0028"),
        ):
            with self.subTest(reason=reason):
                entries = [candidate(original), upload(uploaded), manual(confirmed, reason)]
                plan = self.plans(entries, [(f"MRN: {original}", *BOX),
                                            (f"編號: {confirmed}", 20, 55, 420, 80)])[1]
                self.assertEqual(plan["status"], "READY")
                self.assertEqual({mask["block_id"] for mask in plan["masks"]}, {"block_0001"})
                self.assertEqual([d["value"] for d in plan["detections"]
                                  if d["method"] == "expected_pii_location"], [original])
                expected = parse_expected_pii(envelope(*entries))["known_values"]
                self.assertFalse(check_status(self.check_page([f"編號: {confirmed}"], expected),
                                              "no_known_pii_in_reocr_text"))

    def test_name_candidate_uses_unique_labeled_span(self):
        value = "林樣本"
        plan = self.plans([candidate(value, "PATIENT_NAME")],
                          [(f"病患姓名: {value} 性別: F", *BOX)])[1]
        hit = next(d for d in plan["detections"] if d["method"] == "expected_pii_location")
        self.assertEqual((hit["start"], hit["end"]), (6, 6 + len(value)))
        self.assertEqual(hit["known_value_source"], "OCR_PATIENT_NAME_CANDIDATE")

    def test_wrong_page_block_bbox_confidence_or_ambiguous_span_halts(self):
        value = "AB00428"
        for changes, text in (
            ({"page": 2}, f"MRN: {value}"),
            ({"block_id": "block_7777"}, f"MRN: {value}"),
            ({"bbox": [1, 1, 5, 5]}, f"MRN: {value}"),
            ({"confidence": 0.25}, f"MRN: {value}"),
            ({}, f"MRN: {value} MRN: {value}"),
            ({}, f"Study ID: {value}"),
        ):
            with self.subTest(changes=changes, text=text):
                plan = self.plans([candidate(value, **changes)], [(text, *BOX)])[1]
                self.assertEqual(plan["status"], "HALTED")
                self.assertNotIn("expected_pii_location", {d["method"] for d in plan["detections"]})

    def test_invalid_manual_reference_halts(self):
        value = "AB00428"
        entry = manual(value, "UPLOAD_MRN_INPUT_ERROR", references=[{"page": 2, "block_id": "block_0001"}])
        plan = self.plans([candidate(value), entry], [(f"MRN: {value}", *BOX)])[1]
        self.assertEqual(plan["status"], "HALTED")

    def test_short_mrns_keep_study_number_and_medical_number_pixels_unmasked(self):
        from test_study_id_policy import StudyIdPolicyTest

        render = StudyIdPolicyTest().render
        for value in ("7", "07", "00428", "AB00428"):
            with self.subTest(value=value):
                plans = self.plans([candidate(value)], [(f"MRN: {value}", *BOX)],
                                   [(f"Study ID: {value}", *BOX),
                                    (f"編號: {value}", 20, 55, 420, 80),
                                    (f"Pressure {value} mmHg", 20, 85, 420, 99)])
                self.assertEqual(plans[1]["status"], "READY")
                self.assertTrue(plans[1]["masks"])
                self.assertEqual(plans[2]["masks"], [])
                regions = [(BOX, "blue"), ((20, 55, 420, 80), "red"), ((20, 85, 420, 99), "green")]
                _, image = render(plans[2], regions)
                with image:
                    for box, color in zip((box for box, _ in regions),
                                          ((0, 0, 255), (255, 0, 0), (0, 128, 0))):
                        self.assertEqual(image.crop(box).getextrema(), tuple((n, n) for n in color))

    def test_labeled_neighbor_candidate_is_located(self):
        value = "07"
        box = (130, 20, 185, 45)
        entry = candidate(value, block_id="block_0002", bbox=list(box))
        plan = self.plans([entry], [("MRN:", 20, 20, 100, 45), (value, *box)])[1]
        self.assertEqual(plan["status"], "READY")
        hit = next(d for d in plan["detections"] if d["method"] == "expected_pii_location")
        self.assertEqual((hit["block_id"], hit["label_block_id"], hit["start"], hit["end"]),
                         ("block_0002", "block_0001", 0, 2))

    def test_one_character_candidate_resolves_inline_mrn_without_using_study_value(self):
        text = "Study ID: EX8492 MRN: 7"
        plan = self.plans([candidate("7")], [(text, *BOX)])[1]
        self.assertEqual(plan["status"], "READY")
        self.assertEqual(plan["halt_reasons"], [])
        self.assertEqual(plan["known_values"], [{"value": "7", "kind": "full", "entity_type": "MRN"}])
        hit = next(d for d in plan["detections"] if d["method"] == "expected_pii_location")
        self.assertEqual((hit["start"], hit["end"]), (len(text) - 1, len(text)))

    def test_single_character_checks_text_and_json_strings_without_structural_collisions(self):
        extra = parse_expected_pii(envelope(upload("7")))["known_values"]
        clean = self.check_page(["LAD stenosis"], extra, page=7)
        self.assertTrue(clean["passed_automated_checks"])
        self.assertFalse(clean["final"]["cloud_upload_allowed"])
        self.assertNotIn("expected_pii_sources", str(clean["final"]))
        for text in ("MRN: 7", "MRN: ７"):
            with self.subTest(text=text):
                self.assertFalse(check_status(self.check_page([text], extra), "no_known_pii_in_reocr_text"))
        self.assertFalse(check_status(self.check_page(["LAD stenosis"], extra, image="asset-7.png"),
                                      "no_known_pii_in_final_json"))

    def test_expected_only_cross_block_cross_page_and_merged_json(self):
        value = "AB00428"
        extra = parse_expected_pii(envelope(upload(value)))["known_values"]
        result = self.check_page(["AB00", "428"], extra)
        failure = next(f for f in result["diagnostics"]["failures"] if f["entity_type"] == "MRN")
        self.assertEqual(failure["match_scope"], "CROSS_BLOCK")
        self.assertEqual(failure["expected_pii_sources"], ["UPLOAD_MRN"])
        self.assertNotIn(value, str(failure))
        first = self.check_page(["AB00"], extra)["final"]
        second = self.check_page(["428"], extra, page=2)["final"]
        plans = [{"known_values": []}, {"known_values": []}]
        result = merge_pages([first, second], plans, "synthetic.pdf", extra)
        self.assertFalse(check_status(result, "no_known_pii_across_pages"))
        self.assertEqual(result["diagnostics"]["failures"][0]["match_scope"], "CROSS_PAGE")
        clean = self.check_page(["LAD stenosis"], extra)["final"]
        result = merge_pages([clean], plans[:1], f"file-{value}.pdf", extra)
        self.assertFalse(check_status(result, "no_known_pii_in_merged_json"))
        self.assertIsNone(result["final"])

    def test_legacy_contract_and_malformed_versioned_inputs(self):
        legacy = {"known_values": envelope(upload("AB00428"))["known_values"]}
        self.assertEqual(parse_expected_pii(legacy)["evidence"], [])
        for data, attempt in (
            ({**legacy, "evidence": []}, ATTEMPT),
            (envelope(candidate("AB00428")), "b" * 32),
            (envelope(candidate("AB00428", bbox=[1, 2])), ATTEMPT),
            ({**envelope(upload("AB00428")), "schema_version": "unsupported"}, ATTEMPT),
        ):
            with self.subTest(data=data):
                with self.assertRaisesRegex(ValueError, "^INVALID_EXPECTED_PII_CONTRACT$"):
                    parse_expected_pii(data, ocr_attempt_id=attempt)
