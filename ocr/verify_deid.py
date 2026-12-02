"""
Step 6～7：驗證去識別化圖片的重新 OCR 結果，並產生最終去識別化 JSON（於 .venv-deid 執行）

驗證項目：
1. 圖片遮蔽檢查（尺寸、中繼資料、黑色不透明遮蔽）
2. 重新 OCR 結果不得出現已知個資（完整值與姓名片段）
3. 遮蔽區域內不得再辨識出文字
4. 以相同 Presidio 規則重新掃描，不得再偵測到個資
5. 醫療資訊保留比例
6. 最終 JSON 序列化後再次檢查已知個資

任何一項失敗：不輸出最終 JSON（避免誤送雲端），只輸出 private 驗證報告。
全部通過：仍為 PENDING_REVIEW，不可自動視為可上傳雲端。
"""

import argparse
import json
import re
import sys
import unicodedata
from pathlib import Path

from deid_diagnostics import diagnostics, failure, location
from expected_pii import load_expected_pii
from deid_rules import (
    CLINICAL_WEAK_ENTITIES, MASK_ENTITIES, MEDICAL_MEASUREMENT,
    find_medical_terms, is_name_initial, normalize_for_compare,
)
from pii_block_detector import Detector, Layout, to_blocks


PROJECT_ROOT = Path(__file__).resolve().parent.parent

PRIVATE_DIR = PROJECT_ROOT / "output" / "private"

FINAL_SCHEMA = "deid_ocr/v1"


# =====================================================
# 1. 已知個資殘留檢查
# =====================================================

def json_string_values(value):
    if isinstance(value, str):
        yield value
    elif isinstance(value, dict):
        for child in value.values():
            yield from json_string_values(child)
    elif isinstance(value, list):
        for child in value:
            yield from json_string_values(child)


def single_mrn_tokens(text):
    return re.findall(r"\w+", unicodedata.normalize("NFKC", text).lower())


GENERATED_JSON_KEYS = frozenset("""
    schema_version source_type source_file page_count image_size width height
    deid_method deid_status review_status cloud_upload_allowed verification
    passed_automated_checks checks name passed redacted_region_count redacted_entity_counts
    medical_retention expected_terms retained_terms original_block_count reocr_block_count
    pages page image_file blocks block_id text bbox confidence review_items
    mask_id region type reasons entity_types terms
""".split())
GENERATED_JSON_NUMBERS = frozenset("""
    page page_count width height confidence redacted_region_count expected_terms
    retained_terms original_block_count reocr_block_count
""".split())
GENERATED_JSON_CHECK_NAMES = frozenset("""
    image_redaction_checks no_known_pii_in_reocr_text no_text_inside_masked_regions
    no_pii_detected_on_rescan no_known_pii_in_final_json all_pages_passed_automated_checks
    no_known_pii_across_pages no_known_pii_in_merged_json
""".split())


def mrn_json_content(value, *, numeric, key=None):
    """Remove only known schema material. Keep user-derived strings and filenames searchable."""
    marker = "\u03a9"
    if isinstance(value, dict):
        if key == "redacted_entity_counts" and all(
            name in MASK_ENTITIES and type(count) is int and count >= 0 for name, count in value.items()
        ):
            return marker
        return [
            [marker if name in GENERATED_JSON_KEYS else name,
             mrn_json_content(child, numeric=numeric, key=name)]
            for name, child in value.items()
        ]
    if isinstance(value, list):
        if key in {"bbox", "region"} and len(value) == 4 and all(type(n) is int for n in value):
            return marker
        return [mrn_json_content(child, numeric=numeric, key=key) for child in value]
    if type(value) in (int, float) and key in GENERATED_JSON_NUMBERS:
        return marker
    if type(value) is bool and key in {"passed", "passed_automated_checks", "cloud_upload_allowed"}:
        return marker
    if isinstance(value, str):
        if key == "name" and value in GENERATED_JSON_CHECK_NAMES:
            return marker
        if key == "block_id" and re.fullmatch(r"(?:p[0-9]+_)?block_[0-9]+", value):
            return marker
        if key == "mask_id" and re.fullmatch(r"mask_[0-9]+", value):
            return marker
        if (key, value) in {
            ("schema_version", "deid_ocr/v1"), ("source_type", "pdf"), ("source_type", "image"),
            ("deid_method", "presidio_ocr_bbox_opaque_black_box"),
            ("deid_status", "AUTO_REDACTED_PENDING_REVIEW"), ("review_status", "PENDING_REVIEW"),
        }:
            return marker
        if numeric and key == "text" and MEDICAL_MEASUREMENT.fullmatch(value):
            return marker
    return value


def numeric_mrn_matches(value, texts, normalized_text):
    """A match is excluded only when contained in one complete labeled measurement."""
    chunks = [normalize_for_compare(text) for text in texts]
    excluded = []
    if "".join(chunks) == normalized_text:
        offset = 0
        for raw, chunk in zip(texts, chunks):
            end = offset + len(chunk)
            if MEDICAL_MEASUREMENT.fullmatch(raw):
                excluded.append((offset, end))
            offset = end
    return [
        match.start() for match in re.finditer(r"(?=" + re.escape(value) + r")", normalized_text)
        if not any(left <= match.start() and match.start() + len(value) <= right
                   for left, right in excluded)
    ]


def find_known_residue(texts, known_values, *, on_hit=None, serialized_json=False):
    """
    回傳殘留的 (個資類型, 比對方式)，不回傳個資內容。
    """

    normalized_text = normalize_for_compare("".join(texts))
    json_payload = json.loads(texts[0]) if serialized_json else None
    filtered_json = {}

    words = {
        normalize_for_compare(word)
        for text in texts
        for word in re.findall(r"[A-Za-z]+", text)
    }

    residue = []

    for item in known_values:

        if item["entity_type"] == "STUDY_ID":
            continue

        value = normalize_for_compare(item["value"])

        initial = item["entity_type"] == "PATIENT_NAME" and is_name_initial(item["value"])
        if not value or (len(value) == 1 and item["entity_type"] != "MRN" and not initial):
            continue

        short_mrn = item["entity_type"] == "MRN" and value.isascii() and len(value) <= 4
        numeric = short_mrn and value.isdecimal()
        match_offsets = None
        if (item["entity_type"] == "PHONE_NUMBER" and value.isdecimal() and len(value) <= 3
                and isinstance(json_payload, dict) and json_payload.get("schema_version") == FINAL_SCHEMA
                and isinstance(json_payload.get("blocks"), list)):
            scope = "short_phone"
            if scope not in filtered_json:
                content = mrn_json_content(json_payload, numeric=False)
                filtered_json[scope] = normalize_for_compare(json.dumps(content, ensure_ascii=False))
            hit = value in filtered_json[scope]
        elif len(value) == 1:
            values = json_string_values(json_payload) if serialized_json else texts
            hit = any(value in single_mrn_tokens(text) and not (
                numeric and MEDICAL_MEASUREMENT.fullmatch(text)
            ) for text in values)
        elif short_mrn and isinstance(json_payload, dict) and json_payload.get("schema_version") == FINAL_SCHEMA:
            if numeric not in filtered_json:
                filtered = mrn_json_content(json_payload, numeric=numeric)
                filtered_json[numeric] = normalize_for_compare(json.dumps(filtered, ensure_ascii=False))
            hit = value in filtered_json[numeric]
        elif numeric:
            match_offsets = numeric_mrn_matches(value, texts, normalized_text)
            hit = bool(match_offsets)
        elif item["kind"] == "name_part" and value.isascii():
            # 英文姓名片段需比對完整單字，避免 Lee ⊂ Sleep 誤判
            hit = value in words
        else:
            hit = value in normalized_text

        if hit:
            residue.append({
                "entity_type": item["entity_type"],
                "kind": item["kind"],
            })
            if on_hit is not None:
                on_hit(item, value, normalized_text, match_offsets)

    return residue


def residue_positions(texts, positions, value, kind, normalized_text, match_offsets=None):
    if positions is None:
        return []
    if kind == "name_part" and value.isascii():
        return [[pos] for text, pos in zip(texts, positions)
                if any(normalize_for_compare(word) == value for word in re.findall(r"[A-Za-z]+", text))]

    chunks = [normalize_for_compare(text) for text in texts]
    # Whole-string NFKC can compose across block boundaries. Keep such hits
    # without coordinates rather than infer an incorrect character mapping.
    if "".join(chunks) != normalized_text:
        return []
    spans = []
    offset = 0
    for chunk, pos in zip(chunks, positions):
        if chunk:
            spans.append((offset, offset + len(chunk), pos))
        offset += len(chunk)
    if match_offsets is None:
        match_offsets = (match.start() for match in re.finditer(r"(?=" + re.escape(value) + r")", normalized_text))
    return [[pos for start, end, pos in spans
             if end > offset and start < offset + len(value)]
            for offset in match_offsets]


def check_known_residue(texts, known_values, positions, name, stage, default_reason, failures,
                        *, serialized_json=False, clinical_texts=None, single_mrn_texts=None):
    if single_mrn_texts is not None:
        single = [item for item in known_values if item["entity_type"] == "MRN"
                  and re.fullmatch(r"[0-9]", normalize_for_compare(item["value"]))]
        return check_known_residue(
            texts, [item for item in known_values if item not in single],
            positions, name, stage, default_reason, failures, serialized_json=serialized_json,
            clinical_texts=clinical_texts,
        ) + check_known_residue(
            single_mrn_texts, single, positions, name, stage, default_reason, failures,
            serialized_json=serialized_json,
        )

    if clinical_texts is not None:
        return check_known_residue(
            texts, [item for item in known_values if item["entity_type"] not in CLINICAL_WEAK_ENTITIES],
            positions, name, stage, default_reason, failures, serialized_json=serialized_json,
        ) + check_known_residue(
            clinical_texts, [item for item in known_values if item["entity_type"] in CLINICAL_WEAK_ENTITIES],
            positions, name, stage, default_reason, failures, serialized_json=serialized_json,
        )

    def record(item, value, normalized_text, match_offsets):
        if len(value) == 1 and positions is not None:
            groups = [[pos] for text, pos in zip(texts, positions)
                      if value in single_mrn_tokens(text)
                      and not (value.isascii() and value.isdecimal() and MEDICAL_MEASUREMENT.fullmatch(text))]
        else:
            groups = residue_positions(texts, positions, value, item["kind"], normalized_text, match_offsets)
        for group in groups or [[]]:
            reason = default_reason
            scope = "SERIALIZED_JSON" if serialized_json else "UNKNOWN"
            if group:
                scope = "SINGLE_BLOCK"
                if len(group) > 1:
                    pages = {pos["page_number"] for pos in group} - {None}
                    cross_page = len(pages) > 1
                    scope = "CROSS_PAGE" if cross_page else "CROSS_BLOCK"
                    reason = f"KNOWN_VALUE_{scope}_MATCH"
            first = group[0] if len(group) == 1 else location(
                {}, None, "REOCR" if group else "UNKNOWN"
            )
            failures.append(failure(
                stage, reason, f"verification.{name}",
                **first, entity_type=item["entity_type"], match_scope=scope,
                known_value_source=item.get("known_value_source", "UNKNOWN"),
                expected_pii_sources=item.get("sources", []),
                normalized_length=len(value), numeric_only=value.isdecimal(),
                source_spans=group,
            ))

    return find_known_residue(texts, known_values, on_hit=record, serialized_json=serialized_json)


def supply_scan_texts(layout, blocks, texts, detections=()):
    detected_ids = {item["block_id"] for item in detections}
    return [
        "\u03a9" * len(text) if block["block_id"] in layout.supply_decimal_ids
        and block["block_id"] not in detected_ids else text
        for block, text in zip(blocks, texts, strict=True)
    ]


def clinical_page_texts(raw_blocks):
    blocks = to_blocks(raw_blocks)
    if len(blocks) != len(raw_blocks):
        texts = [block["text"] for block in raw_blocks]
        return texts, texts
    layout = Layout(blocks)
    texts = [layout.clinical_scan_text(block) for block in blocks]
    return texts, supply_scan_texts(layout, blocks, texts)


def clinical_json_text(payload, texts):
    return json.dumps({
        **payload,
        "blocks": [{**block, "text": text} for block, text in zip(payload["blocks"], texts, strict=True)],
    }, ensure_ascii=False)


# =====================================================
# 2. 遮蔽區域內的文字
# =====================================================

def overlap_ratio(rect, bbox):

    left = max(rect[0], bbox[0])
    top = max(rect[1], bbox[1])
    right = min(rect[2], bbox[2])
    bottom = min(rect[3], bbox[3])

    if right <= left or bottom <= top:
        return 0.0

    area = (bbox[2] - bbox[0]) * (bbox[3] - bbox[1])

    return (right - left) * (bottom - top) / area if area else 0.0


def text_inside_masks(blocks, masks):

    hits = []

    for block in blocks:
        for mask in masks:
            if overlap_ratio(mask["rect"], block["bbox"]) > 0.5:
                hits.append({
                    "block_id": block["block_id"],
                    "mask_id": mask["mask_id"],
                })

    return hits


# =====================================================
# 3. 驗證與最終 JSON
# =====================================================

def verify(plan, report, reocr, service, extra_known_values=None,
           source_type="image", page=1):

    blocks = to_blocks(reocr["blocks"])
    texts = [block["text"] for block in blocks]

    known_values = [
        {**item, "known_value_source": source}
        for items, source in ((plan["known_values"], "MASK_PLAN"), (extra_known_values or [], "EXPECTED_PII"))
        for item in items
    ]
    positions = [location(block, page, "REOCR") for block in blocks]
    positions_by_id = {pos["block_id"]: pos for pos in positions}
    layout, detections, review_items, _ = Detector(
        service, page_number=page, stage="redacted_reocr"
    ).detect(blocks)
    clinical_texts = [layout.clinical_scan_text(block, detections) for block in blocks]
    single_mrn_texts = supply_scan_texts(layout, blocks, clinical_texts, detections)

    checks = []
    failures = []

    # (1) 圖片遮蔽
    checks.append({
        "name": "image_redaction_checks",
        "passed": bool(report["checks"]) and all(c["passed"] for c in report["checks"]),
    })
    if not checks[-1]["passed"]:
        image_failures = report.get("diagnostics", {}).get("failures")
        failures.extend(image_failures or [failure(
            "IMAGE_REDACTION", "IMAGE_REDACTION_CHECK_FAILED", "verification.image_redaction_checks",
            page_number=page,
        )])

    # (2) 已知個資殘留
    residue = check_known_residue(
        texts, known_values, positions, "no_known_pii_in_reocr_text",
        "PAGE_VERIFICATION", "KNOWN_VALUE_MATCH", failures, clinical_texts=clinical_texts,
        single_mrn_texts=single_mrn_texts,
    )

    checks.append({
        "name": "no_known_pii_in_reocr_text",
        "passed": not residue,
        "detail": residue,
    })

    # (3) 遮蔽區域內不應有文字
    inside = text_inside_masks(blocks, report["masks"])
    failures.extend(failure(
        "PAGE_VERIFICATION", "TEXT_INSIDE_MASK", "verification.no_text_inside_masked_regions",
        **positions_by_id[item["block_id"]], mask_id=item["mask_id"],
    ) for item in inside)

    checks.append({
        "name": "no_text_inside_masked_regions",
        "passed": not inside,
        "detail": inside,
    })

    # (4) 以相同規則重新掃描
    for detection in detections:
        method = detection["detection_method"]
        reason = "LABEL_FALLBACK_MATCH" if method == "label_fallback" else "PRESIDIO_RESCAN_MATCH"
        failures.append(failure(
            "PAGE_VERIFICATION", reason, detection["rule_id"],
            **{key: detection[key] for key in (
                "page_number", "block_id", "bbox", "coordinate_source", "entity_type",
                "ocr_confidence", "score", "score_source", "detection_method",
                "recognizer_name", "source_spans",
            )},
        ))

    rescan = sorted({
        (detection["block_id"], detection["entity_type"])
        for detection in detections
    })

    checks.append({
        "name": "no_pii_detected_on_rescan",
        "passed": not rescan,
        "detail": [
            {"block_id": block_id, "entity_type": entity}
            for block_id, entity in rescan
        ],
    })

    # (5) 醫療資訊保留（不影響隱私，但缺少時需人工確認）
    expected_terms = plan.get("medical_terms_present", [])
    retained = find_medical_terms(texts)
    missing_terms = sorted(set(expected_terms) - set(retained))

    medical = {
        "expected_terms": len(expected_terms),
        "retained_terms": len(set(expected_terms) & set(retained)),
        "missing_terms": missing_terms,
        "original_block_count": plan.get("block_count"),
        "reocr_block_count": len(blocks),
    }

    privacy_passed = all(check["passed"] for check in checks)

    review = build_review_items(plan, report, review_items, missing_terms)

    final = None

    if privacy_passed:

        final = build_final_json(
            plan, report, reocr, blocks, checks, review, medical, source_type, page
        )

        # (6) 最終 JSON 序列化後再檢查一次
        serialized = json.dumps(final, ensure_ascii=False)

        final_residue = check_known_residue(
            [serialized], known_values, None, "no_known_pii_in_final_json",
            "PAGE_FINAL_JSON", "PAGE_FINAL_JSON_KNOWN_VALUE_MATCH", failures, serialized_json=True,
            clinical_texts=[clinical_json_text(final, clinical_texts)],
            single_mrn_texts=[clinical_json_text(final, single_mrn_texts)],
        )

        checks.append({
            "name": "no_known_pii_in_final_json",
            "passed": not final_residue,
            "detail": final_residue,
        })

        if final_residue:
            final = None

    passed = final is not None

    return {
        "passed_automated_checks": passed,
        "checks": checks,
        "medical_retention": medical,
        "review_items": review,
        # Private diagnostics: keep detected text out of checks and the published JSON.
        "rescan_detections": detections,
        "page_number": page,
        "image_size": reocr.get("image_size"),
        "diagnostics": diagnostics(
            checks, failures, not_run=() if privacy_passed else ("no_known_pii_in_final_json",)
        ),
        "final": final,
    }


def build_review_items(plan, report, rescan_review_items, missing_terms):
    """
    人工確認項目只記錄類型、原因與座標，不含個資內容。
    """

    items = []

    for mask in plan["masks"]:
        if mask["needs_review"]:
            applied = [item["rect"] for item in report["masks"]
                       if item.get("mask_id") == mask["mask_id"] and item.get("block_id") == mask["block_id"]
                       and item.get("bbox", mask["bbox"]) == mask["bbox"] and "rect" in item]
            rect = applied[0] if len(applied) == 1 else mask["bbox"]
            items.append({
                "type": "MASKED_REGION",
                "mask_id": mask["mask_id"],
                "region": rect,
                "entity_types": mask["entity_types"],
                "reasons": mask["review_reasons"],
            })

    for item in plan["review_items"]:
        items.append({
            "type": "ORIGINAL_SCAN",
            "reasons": [item["reason"]],
            "entity_types": [item["entity_type"]] if item.get("entity_type") else [],
            "region": item.get("bbox"),
        })

    for item in rescan_review_items:
        if item["reason"] == "LABEL_WITHOUT_VALUE":
            continue
        items.append({
            "type": "REOCR_SCAN",
            "reasons": [item["reason"]],
            "entity_types": [item["entity_type"]] if item.get("entity_type") else [],
            "region": item.get("bbox"),
        })

    for overlap in report.get("mask_overlaps_unmasked_blocks", []):
        items.append({
            "type": "MASK_OVERLAP",
            "mask_id": overlap["mask_id"],
            "reasons": ["MASK_OVERLAPS_UNMASKED_TEXT"],
        })

    if missing_terms:
        items.append({
            "type": "MEDICAL_RETENTION",
            "reasons": ["MEDICAL_TERMS_NOT_FOUND_AFTER_REDACTION"],
            "terms": missing_terms,
        })

    if plan.get("policy_pending_entities"):
        items.append({
            "type": "POLICY",
            "reasons": ["DEID_POLICY_NOT_DEFINED"],
            "entity_types": plan["policy_pending_entities"],
        })

    return items


def build_final_json(plan, report, reocr, blocks, checks, review, medical,
                     source_type="image", page=1):

    entity_counts = {}

    for mask in plan["masks"]:
        for entity in mask["entity_types"]:
            entity_counts[entity] = entity_counts.get(entity, 0) + 1

    return {
        "schema_version": FINAL_SCHEMA,
        "source_type": source_type,
        "source_file": reocr["source_image"],
        "page_count": 1,
        "image_size": reocr["image_size"],
        "deid_method": "presidio_ocr_bbox_opaque_black_box",
        # 未經人工確認前不得視為完全通過
        "deid_status": "AUTO_REDACTED_PENDING_REVIEW",
        "review_status": "PENDING_REVIEW",
        "cloud_upload_allowed": False,
        "verification": {
            "passed_automated_checks": True,
            "checks": [
                {"name": check["name"], "passed": check["passed"]}
                for check in checks
            ],
            "redacted_region_count": len(report["masks"]),
            "redacted_entity_counts": entity_counts,
            "medical_retention": {
                "expected_terms": medical["expected_terms"],
                "retained_terms": medical["retained_terms"],
            },
        },
        "review_items": review,
        "blocks": [
            {
                "block_id": block["block_id"],
                "page": page,
                "text": block["text"],
                "confidence": block["confidence"],
                "bbox": block["bbox"],
            }
            for block in blocks
        ],
    }


# =====================================================
# 4. 本機私密紀錄整併
# =====================================================

def write_private_record(record_path, source_file, pages, remove_paths, merge_checks=None,
                         merge_diagnostics=None):
    """
    驗證通過後，將遮蔽計畫（含原始個資）、遮蔽報告與驗證報告整併為一份本機紀錄，
    並刪除流程暫存檔（重新 OCR 原始結果、單頁最終 JSON 等，內容已在最終 JSON 中）。

    pages：[{page, mask_plan, redaction_report, verification_report}]
    """

    record = {
        "schema_version": "deid_private_record/v1",
        "warning": "含原始個資，僅供本機稽核與人工確認使用，禁止上傳或提供雲端 AI",
        "source_file": source_file,
        "pages": pages,
    }

    if merge_checks is not None:
        record["cross_page_checks"] = merge_checks
        record["cross_page_diagnostics"] = merge_diagnostics

    record_path.parent.mkdir(parents=True, exist_ok=True)

    with open(record_path, "w", encoding="utf-8") as file:
        json.dump(record, file, ensure_ascii=False, indent=2)

    removed = 0

    for path in remove_paths:
        if path.exists() and path.resolve() != record_path.resolve():
            path.unlink()
            removed += 1

    print(f"本機私密紀錄已保存（已整併 {removed} 個暫存檔）")


# =====================================================
# 5. 多頁 PDF：合併各頁結果並跨頁檢查
# =====================================================

def merge_pages(page_finals, plans, source_file, extra_known_values=None):
    """
    page_finals / plans：各頁驗證通過的最終 JSON 與遮蔽計畫（依頁碼排序）。

    某頁偵測到的個資（例如第 1 頁的病人姓名）可能在其他頁以無標籤形式出現，
    因此以所有頁的已知個資，再檢查一次全部頁面的文字。
    """

    known_values = [{**item, "known_value_source": "MASK_PLAN"}
                    for plan in plans for item in plan["known_values"]]
    known_values += [{**item, "known_value_source": "EXPECTED_PII"}
                     for item in (extra_known_values or [])]
    blocks = [block for final in page_finals for block in final["blocks"]]
    texts = [block["text"] for block in blocks]
    page_texts = [clinical_page_texts(final["blocks"]) for final in page_finals]
    clinical_texts = [text for clinical, _ in page_texts for text in clinical]
    single_mrn_texts = [text for _, single in page_texts for text in single]
    positions = [location(block, block.get("page"), "REOCR") for block in blocks]
    failures = []
    residue = check_known_residue(
        texts, known_values, positions, "no_known_pii_across_pages",
        "CROSS_PAGE_VERIFICATION", "KNOWN_VALUE_MATCH", failures, clinical_texts=clinical_texts,
        single_mrn_texts=single_mrn_texts,
    )

    checks = [
        {
            "name": "all_pages_passed_automated_checks",
            "passed": all(
                final["verification"]["passed_automated_checks"] for final in page_finals
            ),
        },
        {
            "name": "no_known_pii_across_pages",
            "passed": not residue,
            "detail": residue,
        },
    ]

    if not checks[0]["passed"]:
        failures.append(failure(
            "CROSS_PAGE_VERIFICATION", "PAGE_AUTOMATED_CHECKS_FAILED",
            "verification.all_pages_passed_automated_checks",
        ))

    merged = None
    merge_ready = all(check["passed"] for check in checks)
    if merge_ready:

        entity_counts = {}

        for final in page_finals:
            for entity, count in final["verification"]["redacted_entity_counts"].items():
                entity_counts[entity] = entity_counts.get(entity, 0) + count

        merged = {
            "schema_version": FINAL_SCHEMA,
            "source_type": "pdf",
            "source_file": source_file,
            "page_count": len(page_finals),
            "deid_method": "presidio_ocr_bbox_opaque_black_box",
            # 未經人工確認前不得視為完全通過
            "deid_status": "AUTO_REDACTED_PENDING_REVIEW",
            "review_status": "PENDING_REVIEW",
            "cloud_upload_allowed": False,
            "verification": {
                "passed_automated_checks": True,
                "checks": [
                    {"name": check["name"], "passed": check["passed"]}
                    for check in checks
                ],
                "redacted_region_count": sum(
                    final["verification"]["redacted_region_count"] for final in page_finals
                ),
                "redacted_entity_counts": entity_counts,
            },
            "pages": [
                {
                    "page": index,
                    "image_file": final["source_file"],
                    "image_size": final["image_size"],
                    "verification": final["verification"],
                    "review_items": final["review_items"],
                }
                for index, final in enumerate(page_finals, start=1)
            ],
            "blocks": [
                # 頁碼加入 block_id，確保整份文件唯一
                {**block, "block_id": f"p{block['page']:03d}_{block['block_id']}"}
                for final in page_finals
                for block in final["blocks"]
            ],
        }

        final_residue = check_known_residue(
            [json.dumps(merged, ensure_ascii=False)], known_values, None,
            "no_known_pii_in_merged_json", "MERGED_JSON",
            "MERGED_JSON_KNOWN_VALUE_MATCH", failures, serialized_json=True,
            clinical_texts=[clinical_json_text(merged, clinical_texts)],
            single_mrn_texts=[clinical_json_text(merged, single_mrn_texts)],
        )

        checks.append({
            "name": "no_known_pii_in_merged_json",
            "passed": not final_residue,
            "detail": final_residue,
        })

        if final_residue:
            merged = None

    return {
        "checks": checks,
        "diagnostics": diagnostics(
            checks, failures, not_run=() if merge_ready else ("no_known_pii_in_merged_json",)
        ),
        "page_image_sizes": [
            {"page_number": index, "image_size": final.get("image_size")}
            for index, final in enumerate(page_finals, start=1)
        ],
        "final": merged,
    }


def main_merge(args):

    def load(path):
        with open(path, "r", encoding="utf-8") as file:
            return json.load(file)

    if len(args.merge_pages) != len(args.merge_plans):
        print("❌ --merge-pages 與 --merge-plans 數量不一致")
        sys.exit(2)

    plans = [load(path) for path in args.merge_plans]
    extra = expected_for_plans(getattr(args, "expected_pii", None), plans)
    result = merge_pages([load(path) for path in args.merge_pages], plans, args.source_file, extra)

    print("\n========== 多頁合併驗證結果 ==========")

    for check in result["checks"]:
        detail = check.get("detail")
        suffix = f"（{len(detail)} 筆）" if detail else ""
        print(f"  {'✅' if check['passed'] else '❌'} {check['name']}{suffix}")

    if result["final"] is None:

        if args.output.exists():
            try:
                if load(args.output).get("schema_version") == FINAL_SCHEMA:
                    args.output.unlink()
                    print("已移除先前產生的最終 JSON（本次驗證失敗）")
            except (json.JSONDecodeError, OSError):
                pass

        private_dir = args.merge_plans[0].parent
        if args.private_record:
            private_dir = args.private_record.parent
        elif private_dir.name != "private":
            private_dir = args.output.parent / "private"
        report_path = private_dir / f"{args.output.stem}_merge_verification_report.json"
        try:
            private_dir.mkdir(parents=True, exist_ok=True)
            with report_path.open("w", encoding="utf-8") as file:
                json.dump({key: value for key, value in result.items() if key != "final"},
                          file, ensure_ascii=False, indent=2)
        except OSError:
            print("MERGE_DIAGNOSTIC_WRITE_FAILED")
        print("\n❌ 跨頁驗證未通過：不產生最終去識別化 JSON，請人工確認")
        sys.exit(2)

    with open(args.output, "w", encoding="utf-8") as file:
        json.dump(result["final"], file, ensure_ascii=False, indent=2)

    print(f"\n✅ 共 {result['final']['page_count']} 頁合併完成（狀態仍為 PENDING_REVIEW）")

    if args.private_record:

        reports = args.merge_reports or []
        verifications = args.merge_verifications or []

        pages = [
            {
                "page": index,
                "mask_plan": load(plan),
                "redaction_report": load(reports[index - 1]) if reports else None,
                "verification_report": load(verifications[index - 1]) if verifications else None,
            }
            for index, plan in enumerate(args.merge_plans, start=1)
        ]

        write_private_record(
            args.private_record,
            args.source_file,
            pages,
            list(args.merge_pages) + list(args.merge_plans) + list(reports)
            + list(verifications) + list(args.merge_reocr or []),
            merge_checks=result["checks"],
            merge_diagnostics=result["diagnostics"],
        )


# =====================================================
# 6. 主程式
# =====================================================

def expected_for_plans(path, plans):
    try:
        expected = load_expected_pii(path)
        if "ocr_attempt_id" in expected and any(
            Path(plan.get("source_ocr_json") or "").parent.name != expected["ocr_attempt_id"]
            for plan in plans
        ):
            raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
        return expected["known_values"]
    except ValueError:
        print("INVALID_EXPECTED_PII_CONTRACT")
        sys.exit(2)


def main():

    parser = argparse.ArgumentParser(description="去識別化驗證與最終 JSON 輸出")
    parser.add_argument("--plan", type=Path, default=PRIVATE_DIR / "patient_test_mask_plan.json")
    parser.add_argument("--report", type=Path, default=PRIVATE_DIR / "patient_test_redaction_report.json")
    parser.add_argument("--reocr-json", type=Path, default=PRIVATE_DIR / "patient_test_reocr_raw.json")
    parser.add_argument(
        "--output",
        type=Path,
        default=PROJECT_ROOT / "output" / "patient_test_deidentified.json",
    )
    parser.add_argument(
        "--verification-report",
        type=Path,
        default=PRIVATE_DIR / "patient_test_verification_report.json",
    )
    parser.add_argument(
        "--expected-pii",
        type=Path,
        default=None,
        help="測試用：額外的已知虛構個資清單（JSON）",
    )
    parser.add_argument("--source-type", default="image", choices=["image", "pdf"])
    parser.add_argument("--page", type=int, default=1)
    # 多頁 PDF 合併模式
    parser.add_argument("--merge-pages", type=Path, nargs="+", default=None)
    parser.add_argument("--merge-plans", type=Path, nargs="+", default=None)
    parser.add_argument("--source-file", default=None)
    parser.add_argument("--merge-reports", type=Path, nargs="+", default=None)
    parser.add_argument("--merge-verifications", type=Path, nargs="+", default=None)
    parser.add_argument("--merge-reocr", type=Path, nargs="+", default=None)
    # 驗證通過後整併暫存檔為單一本機紀錄（未指定則保留各暫存檔）
    parser.add_argument("--private-record", type=Path, default=None)
    args = parser.parse_args()

    if args.merge_pages:
        main_merge(args)
        return

    from presidio_service import PresidioService

    def load(path):
        with open(path, "r", encoding="utf-8") as file:
            return json.load(file)

    plan = load(args.plan)
    report = load(args.report)
    reocr = load(args.reocr_json)

    extra = expected_for_plans(args.expected_pii, [plan])

    result = verify(
        plan, report, reocr, PresidioService(), extra, args.source_type, args.page
    )

    private_report = {key: value for key, value in result.items() if key != "final"}

    report_saved = False
    try:
        args.verification_report.parent.mkdir(parents=True, exist_ok=True)
        with open(args.verification_report, "w", encoding="utf-8") as file:
            json.dump(private_report, file, ensure_ascii=False, indent=2)
        report_saved = True
    except OSError:
        print("PAGE_DIAGNOSTIC_WRITE_FAILED")
        if result["final"] is not None:
            sys.exit(1)

    print("\n========== 重新 OCR 驗證結果 ==========")

    for check in result["checks"]:
        detail = check.get("detail")
        suffix = f"（{len(detail)} 筆）" if detail else ""
        print(f"  {'✅' if check['passed'] else '❌'} {check['name']}{suffix}")

    medical = result["medical_retention"]

    print(
        f"醫療術語保留：{medical['retained_terms']}/{medical['expected_terms']}"
        f"，重新 OCR 區塊：{medical['reocr_block_count']}"
        f"（原始 {medical['original_block_count']}）"
    )

    print(f"需人工確認項目：{len(result['review_items'])} 項")

    if result["final"] is None:

        # 移除舊的最終輸出，避免誤用過期結果
        if args.output.exists():
            try:
                if load(args.output).get("schema_version") == FINAL_SCHEMA:
                    args.output.unlink()
                    print("已移除先前產生的最終 JSON（本次驗證失敗）")
            except (json.JSONDecodeError, OSError):
                pass

        print("\n❌ 驗證未通過：不產生最終去識別化 JSON，請人工確認")
        if report_saved:
            print("驗證報告已保存於私有目錄")
        sys.exit(2)

    with open(args.output, "w", encoding="utf-8") as file:
        json.dump(result["final"], file, ensure_ascii=False, indent=2)

    print("\n✅ 自動驗證通過（狀態仍為 PENDING_REVIEW，需人工確認後才可使用）")

    if args.private_record:
        write_private_record(
            args.private_record,
            reocr["source_image"],
            [{
                "page": args.page,
                "mask_plan": plan,
                "redaction_report": report,
                "verification_report": private_report,
            }],
            [args.plan, args.report, args.reocr_json, args.verification_report],
        )
    else:
        print("驗證報告已保存於私有目錄")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
