"""Extract unverified candidates from a private, page-based OCR result."""

import argparse
import json
import math
import re
from pathlib import Path

from deid_rules import CHINESE_NUMBER_LABEL, ENGLISH_ORDER_LABEL, STUDY_ID_LABEL, match_field_label, paired_label
from pii_block_detector import (
    BED_LABEL, STAFF_LABEL, Layout, is_confirmed_non_name, is_name_field_boundary,
    patient_name_fragment_end, to_blocks,
)


LABELS = {
    "patient_name": r"patient\s*name|(?:病人|病患|患者)?姓名",
    "mrn": r"mrn|medical\s+record\s+(?:number|no\.?)|病歷(?:號碼|號)",
    "gender": r"gender|sex|性[別别]",
    "national_id": r"national\s+id(?:\s+(?:number|no\.?))?|身[分份][證证](?:字[號号]|[號号]碼)?",
    "birth_date": r"date\s+of\s+birth|birth\s*date|dob|出生日期|出生年月日",
    "age": r"age|年[齡龄]",
    "report_date": r"report\s+date|報告日期",
    "report_type": r"report\s+type|報告類型|報告種類",
}
FIELD_LABELS = {
    field: re.compile(rf"^\s*(?:{paired_label(pattern)}|(?:{pattern})(?![A-Za-z]))\s*[:：]?\s*", re.I)
    for field, pattern in LABELS.items()
}
PAIRS = "|".join(paired_label(pattern) for pattern in LABELS.values())
SINGLES = "|".join((*LABELS.values(), r"就診日期|檢查日期", STUDY_ID_LABEL,
                    CHINESE_NUMBER_LABEL, ENGLISH_ORDER_LABEL, BED_LABEL, STAFF_LABEL,
                    r"(?:(?:exam|report)\s+)?time|(?:檢查|報告)?時間"))
LEADING_LABEL = re.compile(rf"\s*(?:{PAIRS}|(?:{SINGLES})(?![A-Za-z]))(?:\s*[:：])?", re.I)
NEXT_LABEL = re.compile(
    rf"\s+(?P<label>(?:{PAIRS})(?:\s*[:：])?|(?:{SINGLES})(?![A-Za-z])\s*[:：])", re.I
)
PAIR_AT_START = re.compile(rf"\s*(?:{PAIRS})", re.I)
SLASH = re.compile(r"\s*/\s*")


def labeled_sections(text, start=0, end=None):
    """Return source slices without splitting an alias pair or a slash in a value."""
    end = len(text) if end is None else end
    leading = LEADING_LABEL.match(text, start, end)
    cursor = leading.end() if leading else start

    # A slash immediately after a complete label can introduce a *different*
    # empty/valued field. Leave slashes within field values untouched.
    separator = (SLASH.match(text, cursor, end)
                 if leading and not leading[0].endswith((":", "：")) else None)
    following = LEADING_LABEL.match(text, separator.end(), end) if separator else None
    if following:
        yield start, cursor
        start, cursor = separator.end(), following.end()

    for match in NEXT_LABEL.finditer(text, cursor, end):
        yield start, match.start()
        start = match.start("label")
    yield start, end


def field_sections(text, start=0, end=None):
    for left, right in labeled_sections(text, start, end):
        part = text[left:right]
        label = FIELD_LABELS["patient_name"].match(part)
        if label:
            for gap in re.finditer(r"\s+", part[label.end():]):
                split = label.end() + gap.start()
                next_value = label.end() + gap.end()
                if part[label.end():split].strip() and is_confirmed_non_name(part[next_value:]):
                    yield left, left + split
                    left += next_value
                    break
        yield left, right


def validated_pages(document):
    if not isinstance(document, dict):
        raise ValueError("Invalid OCR document")
    pages = document.get("pages")
    total = document.get("total_pages")
    if type(total) is not int or total < 1 or not isinstance(pages, list) or total != len(pages):
        raise ValueError("Invalid OCR page count")
    for number, page in enumerate(pages, 1):
        if not isinstance(page, dict) or type(page.get("page")) is not int or page["page"] != number:
            raise ValueError("Invalid OCR page number")
        blocks = page.get("blocks")
        if not isinstance(blocks, list):
            raise ValueError("Invalid OCR blocks")
        for block in blocks:
            if not isinstance(block, dict):
                raise ValueError("Invalid OCR block")
            text, box, confidence = (block.get(key) for key in ("text", "bbox", "confidence"))
            if (
                not isinstance(text, str) or not text.strip()
                or not isinstance(box, list) or len(box) != 4
                or not all(type(value) is int and value >= 0 for value in box)
                or not (box[0] < box[2] and box[1] < box[3])
                or type(confidence) not in (int, float)
                or not 0 <= confidence <= 1 or not math.isfinite(confidence)
            ):
                raise ValueError("Invalid OCR block")
        yield number, to_blocks(blocks)


def extract(document):
    fields = {field: {"value": None, "candidates": []} for field in LABELS}
    unresolved_name = False
    for page, blocks in validated_pages(document):
        layout = Layout(blocks)
        anchors = []
        for block in blocks:
            for field, pattern in FIELD_LABELS.items():
                match = pattern.match(block["text"])
                if match:
                    layout.labels[block["block_id"]] = (field, field, match.end())
                    parts = [block["text"][start:end] for start, end in field_sections(block["text"])]
                    for part in parts:
                        for candidate_field, candidate_pattern in FIELD_LABELS.items():
                            candidate_match = candidate_pattern.match(part)
                            if candidate_match:
                                anchors.append((candidate_field, block,
                                                part[candidate_match.end():].strip(), len(parts) == 1))
                                break
                    break
        located = []
        neighbor_fields = {}
        for field, block, value, allow_neighbor in anchors:
            source = block
            if field == "patient_name":
                if is_name_field_boundary(value):
                    continue
                label = match_field_label(block["text"])
                if label and label[1] == "PERSON" and layout.section_at(block).get("is_staff"):
                    continue
                if allow_neighbor and label and (
                    label[1] == "PATIENT_NAME" or (label[1] == "PERSON" and layout.in_patient_section(block))
                ):
                    neighbors, uncertain = layout.patient_name_chain(block, value)
                    unresolved_name |= uncertain or len(neighbors) + bool(value) > 1
                    if value:
                        located.append((field, block, block, value))
                    for neighbor in neighbors:
                        neighbor_fields.setdefault(neighbor["block_id"], set()).add((field, block["block_id"]))
                        end = patient_name_fragment_end(neighbor["text"])
                        located.append((field, block, neighbor, neighbor["text"][:end].strip()))
                    continue
            if not value:
                if not allow_neighbor:
                    continue
                name_field = field == "patient_name"
                neighbors = layout.right_chain(block, max_blocks=1, name_field=name_field)
                if not neighbors:
                    neighbors = layout.below_chain(block, max_blocks=1, name_field=name_field)
                if not neighbors:
                    continue
                source = neighbors[0]
                value = source["text"].strip()
                _, end = next(field_sections(value))
                value = value[:end].strip()
                neighbor_fields.setdefault(source["block_id"], set()).add((field, block["block_id"]))
            if not value:
                continue
            located.append((field, block, source, value))
        for field, block, source, value in located:
            if source is not block:
                claims = neighbor_fields[source["block_id"]]
                if len(claims) > 1:
                    if {candidate_field for candidate_field, _ in claims} != {"patient_name"}:
                        continue
                    unresolved_name = True
            fields[field]["candidates"].append({
                "value": value,
                "source": "PADDLEOCR",
                "page": page,
                "block_id": source["block_id"],
                "bbox": source["bbox"],
                "confidence": source["confidence"],
                "review_status": "UNVERIFIED",
            })
    for key, field in fields.items():
        distinct = {candidate["value"] for candidate in field["candidates"]}
        if len(distinct) == 1 and not (key == "patient_name" and unresolved_name):
            field["value"] = next(iter(distinct))
    return {"schema_version": "ocr_extracted_fields/v1", "review_status": "UNVERIFIED", "fields": fields}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    result = extract(json.loads(args.input.read_text(encoding="utf-8")))
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(result, output, ensure_ascii=False, indent=2)
