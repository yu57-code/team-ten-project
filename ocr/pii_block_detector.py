"""
Step 3：Presidio 個資辨識 + OCR 座標對應（於 .venv-deid 執行）

讀取第一階段 OCR JSON，結合下列資訊判斷需要遮蔽的 OCR 區塊：
1. 單一區塊文字（Patient Name: 王小明）
2. 標籤與右側／下方相鄰區塊（Patient Name | 王小明）
3. 同一行合併文字（跨區塊的電話、日期等）
4. 區段上下文（Patient Information 底下的 Name）

輸出遮蔽計畫（含原始個資，僅存放於 output/private/，不可上傳雲端）。
"""

import argparse
import json
import re
import sys
from datetime import datetime
from pathlib import Path
from statistics import median

from deid_diagnostics import diagnostics, failure, location
from deid_rules import (
    CLINICAL_TABLE,
    CLINICAL_WEAK_ENTITIES,
    CRITICAL_LABEL_ENTITIES,
    INLINE_PII_FIELD_RE,
    KEEP_ENTITIES,
    MEDICAL_MEASUREMENT,
    NATIONAL_ID_LABEL,
    NUMBER_FIELD_RE,
    PATIENT_SECTION_RE,
    POLICY_PENDING_ENTITIES,
    SECTION_TITLE_RE,
    clinical_field,
    find_medical_terms,
    is_clinical_value,
    is_mrn_placeholder,
    is_mrn_value,
    is_name_initial,
    is_report_heading,
    match_field_label,
    normalize_for_compare,
)
from expected_pii import OCR_SOURCES, load_expected_pii
from text_organizer import group_into_lines, normalize_blocks


PROJECT_ROOT = Path(__file__).resolve().parent.parent

# 只在同一行合併掃描中採用的類型（不含 spaCy PERSON 與地址，避免跨欄誤遮）
LINE_SCAN_ENTITIES = {
    "PATIENT_NAME",
    "MRN",
    "TW_NATIONAL_ID",
    "EMAIL_ADDRESS",
    "PHONE_NUMBER",
    "DATE_OF_BIRTH",
    "VISIT_DATE",
    "MEDICAL_STAFF_NAME",
}

LOW_DETECTION_SCORE = 0.7
LOW_OCR_CONFIDENCE = 0.8

EXACT_NATIONAL_ID_FIELD = re.compile(
    rf"^\s*(?P<label>{NATIONAL_ID_LABEL})"
    r"\s*[:：]\s*(?P<value>[A-Z][0-9]{9})\s*$", re.IGNORECASE,
)

BED_LABEL = r"(?:床[號号]|病床[號号]|bed(?:\s+(?:number|no\.?))?)"
BED_FIELD_LABEL = re.compile(
    rf"^\s*{BED_LABEL}"
    r"(?=\s*[:：]|\s*$|\s+[A-Za-z]?[0-9]{1,5}\s*$)", re.IGNORECASE,
)
BED_FIELD_VALUE = re.compile(
    rf"\s*{BED_LABEL}(?:(?:\s*[:：]\s*|\s+)[A-Za-z]?[0-9]{{1,5}}|\s*[:：]?)\s*", re.I,
)
STANDALONE_TIMESTAMP = re.compile(
    r"(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)/(\d{1,2})/(\d{4})"
    r"\s+(AM|PM)\s+(\d{1,2}):(\d{2})", re.IGNORECASE,
)
STAFF_LABEL = (r"(?:(?:attending|referring)\s+)?(?:doctor|physician|operator|surgeon)"
               r"|(?:主治|報告|檢查|操作)?醫師")
STAFF_NAME_FIELD = re.compile(rf"\s*(?:{STAFF_LABEL})\s*[:：]|\s*Dr\.?\s+", re.I)
STAFF_SECTION = re.compile(r"(?:staff|medical staff|physicians|醫療人員|醫師|醫療團隊)\s*[:：]?", re.I)
CHINESE_NAME_FRAGMENT = re.compile(r"[一-鿿](?:[ \t]*[一-鿿]){0,3}")
ENGLISH_NAME_FRAGMENT = re.compile(
    r"(?:[A-Z][a-zA-Z'’]+(?:-[A-Z][a-zA-Z'’]+)*|[A-Z]\.)"
    r"(?:[ \t,]+(?:[A-Z][a-zA-Z'’]+(?:-[A-Z][a-zA-Z'’]+)*|[A-Z]\.|[A-Z]-[A-Z][a-z]+)){0,3},?"
)
BILINGUAL_NAME_FRAGMENT = re.compile(
    rf"(?:{CHINESE_NAME_FRAGMENT.pattern})[ \t]+(?:{ENGLISH_NAME_FRAGMENT.pattern})"
)


def is_confirmed_non_name(text):
    if BED_FIELD_VALUE.fullmatch(text) or MEDICAL_MEASUREMENT.fullmatch(text) or is_report_heading(text):
        return True
    if re.fullmatch(r"\s*(?:(?:(?:(?:exam|report)\s+)?time|(?:檢查|報告)?時間)\s*[:：]\s*)?"
                    r"(?:[01][0-9]|2[0-3]):[0-5][0-9](?::[0-5][0-9])?\s*", text, re.I):
        return True
    timestamp = STANDALONE_TIMESTAMP.fullmatch(text.strip())
    if not timestamp:
        return False
    month, day, year, _, hour, minute = timestamp.groups()
    if not 1 <= int(hour) <= 12 or int(minute) > 59:
        return False
    try:
        month_number = ("jan", "feb", "mar", "apr", "may", "jun", "jul", "aug",
                        "sep", "oct", "nov", "dec").index(month.lower()) + 1
        datetime(int(year), month_number, int(day))
    except ValueError:
        return False
    return True


def is_name_field_boundary(text):
    return (bool(BED_FIELD_LABEL.match(text) or STAFF_NAME_FIELD.match(text))
            or is_confirmed_non_name(text))


def name_fragment_kind(text):
    if CHINESE_NAME_FRAGMENT.fullmatch(text):
        return "zh"
    if ENGLISH_NAME_FRAGMENT.fullmatch(text):
        return "en"
    if BILINGUAL_NAME_FRAGMENT.fullmatch(text):
        return "bilingual"
    return None


def patient_name_fragment_end(text):
    from extract_report_fields import field_sections

    return next(field_sections(text))[1]


# =====================================================
# 1. 讀取 OCR JSON（相容 box / bbox 與多種結構）
# =====================================================

def load_ocr_blocks(file_path, page=None):
    """
    page：多頁 PDF OCR JSON（test_pdf.py 輸出）要處理的頁碼（從 1 開始）。
    """

    with open(file_path, "r", encoding="utf-8") as file:
        data = json.load(file)

    if isinstance(data, dict):
        raw_blocks = data.get("blocks")

        if raw_blocks is None and data.get("pages"):
            pages = data["pages"]

            if page is None:
                if len(pages) != 1:
                    raise ValueError("多頁 OCR JSON 請以 --page 指定頁碼")
                page = pages[0].get("page", 1)

            matched = [item for item in pages if item.get("page") == page]

            if len(matched) != 1:
                raise ValueError(f"OCR JSON 中找不到第 {page} 頁")

            raw_blocks = matched[0].get("blocks", [])
    else:
        raw_blocks = data

    if not isinstance(raw_blocks, list):
        raise ValueError("無法辨識 OCR JSON 結構")

    return to_blocks(raw_blocks)


def to_blocks(raw_blocks):
    """
    轉成 text_organizer.normalize_blocks 使用的格式，並保留原始順序編號。
    """

    prepared = []

    for block in raw_blocks:

        bbox = block.get("bbox", block.get("box"))

        prepared.append({
            "text": block.get("text", ""),
            "confidence": block.get("confidence"),
            "bbox": [int(round(v)) for v in bbox] if bbox else None,
        })

    blocks = normalize_blocks(prepared)

    if len(blocks) != len(prepared):
        skipped = len(prepared) - len(blocks)
        print(f"⚠️ 有 {skipped} 個 OCR 區塊缺少文字或座標，已略過")

    return blocks


# =====================================================
# 2. 版面分析：行、區段標題、相鄰區塊
# =====================================================

def vertical_overlap(a, b):

    top = max(a["bbox"][1], b["bbox"][1])
    bottom = min(a["bbox"][3], b["bbox"][3])

    return max(0, bottom - top) / min(a["height"], b["height"])


def horizontal_overlap(a, b):

    left = max(a["bbox"][0], b["bbox"][0])
    right = min(a["bbox"][2], b["bbox"][2])

    return max(0, right - left) / min(a["width"], b["width"])


class Layout:

    def __init__(self, blocks):

        self.blocks = blocks
        self.by_id = {block["block_id"]: block for block in blocks}
        self.lines = group_into_lines(blocks)
        self.median_height = median(b["height"] for b in blocks) if blocks else 0

        self.labels = {
            block["block_id"]: match_field_label(block["text"])
            for block in blocks
        }

        self.headers = self._find_section_headers()
        self.clinical_spans = self._find_clinical_spans()
        self.supply_decimal_ids = self._find_supply_decimals()

    def _find_supply_decimals(self):
        # The optional Comment cell is free text. Only standalone decimals in an
        # aligned device row qualify for the single-digit MRN check.
        headers = ("time", "size", "manufacturer", "item name", "comment")
        state = None
        decimals = set()
        for line in self.lines:
            row = sorted(line["blocks"], key=lambda block: block["bbox"][0])
            texts = tuple(block["text"].strip().casefold() for block in row)
            if texts == ("supplies summary",):
                state = []
            elif state == [] and texts == headers:
                state = row
            elif state and texts == ("(model)",):
                continue
            elif (state and len(row) in (4, 5)
                    and is_clinical_value("time", texts[0])
                    and all(horizontal_overlap(cell, heading) >= 0.5 for cell, heading in zip(row, state))
                    and all((self.labels[cell["block_id"]] or (None, None))[1] is None for cell in row)):
                if (len(row) == 5 and re.fullmatch(r"\d+(?:\.\d+)?\s*f(?:r)?(?:\s+\d+\s*cm)?", texts[1])
                        and re.fullmatch(r"\d+\.\d+", texts[-1])):
                    decimals.add(row[-1]["block_id"])
            else:
                state = None
        return decimals

    def _find_clinical_spans(self):
        spans = {}
        columns = []
        in_table = False
        previous_row_bottom = None
        for line in self.lines:
            row = sorted(line["blocks"], key=lambda block: block["bbox"][0])
            labels = [(block, clinical_field(block["text"])) for block in row]
            for index, (block, label) in enumerate(labels):
                if label is None or (self.labels[block["block_id"]] or (None, None))[1] is not None:
                    continue
                field, end = label
                tail = block["text"][end:]
                if is_clinical_value(field, tail):
                    spans[block["block_id"]] = (end, len(block["text"]))
                elif not tail and index + 1 < len(row) and not in_table:
                    value = row[index + 1]
                    gap = value["bbox"][0] - block["bbox"][2]
                    if (0 <= gap <= 3 * max(block["height"], value["height"])
                            and vertical_overlap(block, value) >= 0.5
                            and (self.labels[value["block_id"]] or (None, None))[1] is None
                            and is_clinical_value(field, value["text"])):
                        spans[value["block_id"]] = (0, len(value["text"]))

            if len(row) == 1 and CLINICAL_TABLE.fullmatch(row[0]["text"]):
                in_table, columns = True, []
                previous_row_bottom = row[0]["bbox"][3]
                continue
            if not in_table:
                continue
            if (any((self.labels[block["block_id"]] or (None, None))[1] is not None for block in row)
                    or min(block["bbox"][1] for block in row) - previous_row_bottom > 4 * self.median_height):
                in_table, columns = False, []
                continue
            previous_row_bottom = max(block["bbox"][3] for block in row)
            headings = [
                (block, label[0]) for block, label in labels
                if label is not None and not block["text"][label[1]:].strip()
            ]
            if len(headings) >= 2 and (len(headings) == len(row) or
                                       (len(headings) == len(row) - 1 and row[0] is not headings[0][0])):
                columns = headings
                continue
            if not columns:
                in_table = False
                continue

            centers = [(b["bbox"][0] + b["bbox"][2]) / 2 for b, _ in columns]
            matches = {}
            for block in row:
                x1, _, x2, _ = block["bbox"]
                center = (x1 + x2) / 2
                for i, (header, field) in enumerate(columns):
                    left = (centers[i - 1] + centers[i]) / 2 if i else centers[0] - (centers[1] - centers[0]) / 2
                    right = (centers[i] + centers[i + 1]) / 2 if i + 1 < len(columns) else (
                        centers[-1] + (centers[-1] - centers[-2]) / 2)
                    if (left <= center < right and left <= x1 and x2 <= right
                            and vertical_overlap(header, block) == 0
                            and block["bbox"][1] >= header["bbox"][3]
                            and is_clinical_value(field, block["text"])):
                        matches.setdefault(i, []).append(block)
            cells = [values[0] for values in matches.values() if len(values) == 1]
            if len(cells) >= 2 and len(cells) >= len(row) - 1:
                for block in cells:
                    spans[block["block_id"]] = (0, len(block["text"]))
            else:
                in_table, columns = False, []
        return spans

    def is_clinical_span(self, block_id, start, end):
        span = self.clinical_spans.get(block_id)
        return span is not None and span[0] <= start < end <= span[1]

    def clinical_scan_text(self, block, detections=()):
        text = block["text"]
        block_id = block["block_id"]
        span = self.clinical_spans.get(block_id)
        if span is None or any(item["block_id"] == block_id and
                               item["start"] < span[1] and span[0] < item["end"] for item in detections):
            return text
        start, end = span
        return text[:start] + "\u03a9" * (end - start) + text[end:]

    def is_label(self, block):

        return self.labels.get(block["block_id"]) is not None

    def is_pure_label(self, block):

        label = self.labels.get(block["block_id"])

        return label is not None and not block["text"][label[2]:].strip()

    def _find_section_headers(self):

        headers = []

        for line in self.lines:

            if len(line["blocks"]) != 1:
                continue

            block = line["blocks"][0]
            text = block["text"].strip()

            if self.is_label(block):
                continue

            is_patient = bool(PATIENT_SECTION_RE.match(text))
            is_staff = bool(STAFF_SECTION.fullmatch(text))

            if (
                is_patient
                or is_staff
                or SECTION_TITLE_RE.search(text)
                or block["height"] >= self.median_height * 1.2
            ):
                headers.append({
                    "block_id": block["block_id"],
                    "y": block["bbox"][1],
                    "is_patient": is_patient,
                    "is_staff": is_staff,
                })

        return sorted(headers, key=lambda header: header["y"])

    def section_at(self, block):
        current = None

        for header in self.headers:

            if header["y"] <= block["bbox"][1] and header["block_id"] != block["block_id"]:
                current = header

        return current or {}

    def in_patient_section(self, block):
        return self.section_at(block).get("is_patient", False)

    def name_fallback_is_other_column(self, anchor, chain):
        # Apply only to a bare, generic Name label without a recognizer-confirmed value.
        label = self.labels[anchor["block_id"]]
        if label[1] != "PERSON" or anchor["text"][label[2]:].strip():
            return False
        first = chain[0]
        height = max(anchor["height"], self.median_height)
        if (first["bbox"][0] - anchor["bbox"][2] < 3 * height
                or anchor["center_y"] - first["center_y"] < anchor["height"] * 0.35
                or not re.fullmatch(r"\d+[.,][A-Za-z]", first["text"].strip())):
            return False

        # Require evidence of a distinct numeric column both above and below the fragment.
        neighbors = [
            block for block in self.blocks
            if block not in chain and not self.is_label(block)
            and horizontal_overlap(first, block) >= 0.5
            and re.search(r"\d", block["text"])
            and abs(block["center_y"] - first["center_y"]) <= 3 * height
        ]
        return (
            any(block["bbox"][3] <= first["bbox"][1] for block in neighbors)
            and any(block["bbox"][1] >= first["bbox"][3] for block in neighbors)
        )

    def right_chain(self, anchor, max_blocks=3, *, name_field=False):
        """
        標籤右側同一列的欄位值，遇到下一個標籤或間距過大即停止。
        """

        row_height = anchor["height"]

        candidates = sorted(
            (
                block for block in self.blocks
                if block is not anchor
                and block["bbox"][0] >= anchor["bbox"][2] - row_height * 0.3
                and vertical_overlap(anchor, block) >= 0.5
            ),
            key=lambda block: block["bbox"][0],
        )

        chain = []
        previous_right = anchor["bbox"][2]

        for block in candidates:

            if self.is_label(block) or (name_field and is_name_field_boundary(block["text"])):
                break

            # 標籤與欄位值之間可能有欄位對齊空白；欄位值之間必須緊鄰
            max_gap = row_height * (10 if not chain else 3)

            if block["bbox"][0] - previous_right > max_gap:
                break

            chain.append(block)
            previous_right = block["bbox"][2]

            if len(chain) >= max_blocks:
                break

        return chain

    def below_chain(self, anchor, max_blocks=2, *, name_field=False):
        """
        標籤正下方的欄位值（表格欄位或換行的姓名）。
        """

        # 同列已有下一個欄位時，不把下一列的內容當成目前欄位的值。
        if any(
            block is not anchor
            and (self.is_label(block) or (name_field and is_name_field_boundary(block["text"])))
            and 0 <= block["bbox"][0] - anchor["bbox"][2] <= anchor["height"] * 10
            and vertical_overlap(anchor, block) >= 0.5
            for block in self.blocks
        ):
            return []

        chain = []
        current = anchor

        while len(chain) < max_blocks:

            candidates = [
                block for block in self.blocks
                if block is not anchor
                and block not in chain
                and block["bbox"][1] >= current["bbox"][1] + current["height"] * 0.5
                and block["bbox"][1] - current["bbox"][3] <= current["height"] * 1.0
                and (
                    horizontal_overlap(anchor, block) >= 0.3
                    or abs(block["bbox"][0] - anchor["bbox"][0]) <= anchor["height"]
                )
            ]

            if not candidates:
                break

            block = min(candidates, key=lambda b: b["bbox"][1])

            if self.is_label(block) or (name_field and is_name_field_boundary(block["text"])):
                break

            chain.append(block)
            current = block

        return chain

    def patient_name_chain(self, anchor, head=""):
        """Confirm continuations conservatively; each returned block keeps its own evidence."""
        candidates = self.right_chain(anchor, max_blocks=3, name_field=True)
        below = not candidates and not head
        if below:
            candidates = self.below_chain(anchor, name_field=True)

        confirmed = []
        previous, prior_value = anchor, head.strip()
        for candidate in candidates:
            end = patient_name_fragment_end(candidate["text"])
            value = candidate["text"][:end].strip()
            kind = name_fragment_kind(value)
            if kind and any(
                other is not candidate and other is not anchor
                and other["text"].strip() != candidate["text"].strip()
                and vertical_overlap(candidate, other) >= 0.75
                and horizontal_overlap(candidate, other) >= 0.5
                and not self.is_label(other) and not is_name_field_boundary(other["text"])
                and name_fragment_kind(other["text"][:patient_name_fragment_end(other["text"])].strip())
                for other in self.blocks
            ):
                return confirmed, True
            height = min(previous["height"], candidate["height"])
            if not prior_value:
                if not kind:
                    return confirmed, len(candidates) > 1
                if below:
                    aligned = abs(candidate["bbox"][0] - anchor["bbox"][0]) <= height * 0.65
                else:
                    aligned = (0 <= candidate["bbox"][0] - anchor["bbox"][2] <= height * 6
                               and vertical_overlap(anchor, candidate) >= 0.6)
                if not aligned:
                    return confirmed, True
            else:
                prior_kind = name_fragment_kind(prior_value)
                if below:
                    close = (0 <= candidate["bbox"][1] - previous["bbox"][3] <= height * 0.35
                             and abs(candidate["bbox"][0] - previous["bbox"][0]) <= height * 0.25
                             and horizontal_overlap(previous, candidate) >= 0.5)
                else:
                    close = (0 <= candidate["bbox"][0] - previous["bbox"][2] <= height
                             and vertical_overlap(previous, candidate) >= 0.75)
                bilingual = {prior_kind, kind} == {"zh", "en"}
                english_split = (prior_kind == kind == "en"
                                 and min(len(prior_value.split()), len(value.split())) == 1)
                chinese_split = (prior_kind == kind == "zh"
                                 and min(len(prior_value), len(value)) == 1
                                 and len(prior_value) + len(value) <= 4)
                vertical_english = english_split and (
                    prior_value.endswith(",") or len(prior_value.split()) == len(value.split()) == 1
                )
                if not close or not (bilingual or (not below and (english_split or chinese_split))
                                     or (below and vertical_english)):
                    return confirmed, bool(kind or close)
            confirmed.append(candidate)
            if end < len(candidate["text"]):
                break
            previous, prior_value = candidate, value
        return confirmed, False


# =====================================================
# 3. 文字組合與位置對應
# =====================================================

def compose(parts):
    """
    parts: [(block_id 或 None, 文字, 區塊內起始位置)]
    回傳組合文字與各片段位置。
    """

    text = ""
    segments = []

    for block_id, part, local_offset in parts:

        if text:
            text += " "

        start = len(text)
        text += part

        if block_id is not None:
            segments.append((block_id, start, len(text), local_offset))

    return text, segments


def is_reliable_ner_name(value):
    """
    沒有欄位上下文時，只接受至少兩個大寫開頭英文字的人名（John Smith）。
    """

    if re.search(r"[一-鿿]", value):
        return False

    words = re.findall(r"[A-Za-z][A-Za-z'’-]*", value)

    return len(words) >= 2 and all(word[0].isupper() for word in words)


def map_span(start, end, segments):

    mapped = []

    for block_id, seg_start, seg_end, local_offset in segments:

        overlap_start = max(start, seg_start)
        overlap_end = min(end, seg_end)

        if overlap_start < overlap_end:
            mapped.append((
                block_id,
                overlap_start - seg_start + local_offset,
                overlap_end - seg_start + local_offset,
            ))

    return mapped


def field_segments(text):
    """Split mixed identifier fields while retaining source character offsets."""
    from extract_report_fields import PAIR_AT_START, field_sections

    sections = list(field_sections(text))
    pairs = [match.span() for start, end in sections
             if (match := PAIR_AT_START.match(text, start, end))]
    numbers = {match.start() for match in NUMBER_FIELD_RE.finditer(text)}
    name_boundary = any(start > 0 and is_name_field_boundary(text[start:end]) for start, end in sections)
    if not numbers and not pairs and not name_boundary:
        return [(0, len(text), False)]
    boundaries = sorted({0, len(text)} | numbers | {
        match.start() for match in INLINE_PII_FIELD_RE.finditer(text)
        if not any(left < match.start() < right for left, right in pairs)
    } | ({offset for section in sections for offset in section} if pairs or name_boundary else set()))
    return [(start, end, start in numbers)
            for start, end in zip(boundaries, boundaries[1:])
            if text[start:end].strip()]


def line_segments(blocks, labels, segments_by_block):
    parts = []
    for block in blocks:
        block_id = block["block_id"]
        label = labels.get(block_id)
        segments = segments_by_block[block_id]
        if STAFF_NAME_FIELD.match(block["text"]):
            yield parts
            parts = []
            continue
        if label is not None and label[1] is None and not any(
            is_number for _, _, is_number in segments
        ):
            yield parts
            parts = []
            continue
        for start, end, is_number in segments:
            if start or is_number:
                yield parts
                parts = []
            parts.append((block_id, block["text"][start:end], start))
    yield parts


def is_krt_measurement_match(layout, row, source_spans):
    if len(source_spans) != 3 or any(
        (layout.labels.get(block["block_id"]) or (None, None))[1] == "PHONE_NUMBER"
        for block in row
    ):
        return False

    values = [layout.by_id[block_id] for block_id, _, _ in source_spans]
    if any(start != 0 or end != len(block["text"])
           for (_, start, end), block in zip(source_spans, values)):
        return False
    if not all(re.fullmatch(r"[+-]?\d{1,3}\.\d{2}", block["text"].strip()) for block in values[:2]):
        return False
    axis = values[2]["text"].strip()
    if not re.fullmatch(r"[0-9]{1,3}", axis) or int(axis) > 180:
        return False

    height = max(layout.median_height, *(block["height"] for block in values))
    top = min(block["bbox"][1] for block in values)
    left = values[0]["bbox"][0]
    for header_line in layout.lines:
        headers = [next((
            header for header in header_line["blocks"]
            if (
            header["text"].strip().upper() == expected
            and value["bbox"][0] <= header["center_x"] <= value["bbox"][2]
            and 0 < top - header["bbox"][1] <= 4 * height
            )
        ), None) for expected, value in zip(("D", "MM", "A"), values)]
        if any(header is None for header in headers):
            continue
        header_top = min(header["bbox"][1] for header in headers)
        if any(
            re.fullmatch(r"KRT[.\s]+DATA", anchor["text"].strip(), re.IGNORECASE)
            and 0 < header_top - anchor["bbox"][1] <= 3 * height
            and 0 < left - anchor["bbox"][0] <= 5 * height
            for anchor in layout.blocks
        ):
            return True
    return False


# =====================================================
# 4. 個資區塊偵測
# =====================================================

class Detector:

    def __init__(self, service, *, page_number=1, stage="original_ocr"):

        self.service = service
        self.page_number = page_number
        self.stage = stage

    def detect(self, blocks):
        from extract_report_fields import PAIR_AT_START

        layout = Layout(blocks)

        detections = []
        review_items = []
        halt_reasons = []

        anchors = set()
        segments_by_block = {b["block_id"]: field_segments(b["text"]) for b in blocks}
        sections = [(b, start, end) for b in blocks
                    for start, end, _ in segments_by_block[b["block_id"]]]

        # ---------- (1) 標籤 + 相鄰區塊 ----------
        for block, start, end in sections:

            label = match_field_label(block["text"][start:end])

            if not label or label[1] is None:
                continue

            # 依專案規則保留的欄位（出生日期、就診日期）不遮蔽
            if label[1] in KEEP_ENTITIES:
                continue

            anchors.add((block["block_id"], start, end))

            canonical, label_entity, label_end = label
            label_end += start

            in_patient = layout.in_patient_section(block)

            if label_entity == "PERSON" and in_patient:
                canonical, label_entity = "Patient Name", "PATIENT_NAME"

            remainder = block["text"][label_end:end].rstrip()
            name_field = label_entity in {"PERSON", "PATIENT_NAME"}
            paired = PAIR_AT_START.match(block["text"], start, end) is not None
            paired_mrn_value = paired and label_entity == "MRN" and is_mrn_value(remainder)
            inline_mrn = label_entity == "MRN" and start > 0 and any(
                is_number and field_start < start
                for field_start, _, is_number in segments_by_block[block["block_id"]]
            )
            ambiguous_inline_mrn = inline_mrn and not any(
                colon in block["text"][start:label_end] for colon in ":："
            ) and (is_mrn_placeholder(remainder) or bool(match_field_label(remainder)))

            parts = [(None, f"{canonical}:", 0)]
            confirmed_chain = False

            if name_field and is_name_field_boundary(remainder):
                remainder, chain = "", []
            elif (label_entity == "PATIENT_NAME" and start == 0 and end == len(block["text"])
                  and not is_name_field_boundary(remainder)):
                chain, uncertain = layout.patient_name_chain(block, remainder)
                confirmed_chain = True
                if remainder:
                    parts.append((block["block_id"], remainder, label_end))
                if uncertain:
                    halt_reasons.append({
                        "reason": "PATIENT_NAME_CONTINUATION_UNVERIFIED",
                        "entity_type": label_entity, "label_block_id": block["block_id"],
                        "label_bbox": block["bbox"],
                    })
            elif (inline_mrn or end < len(block["text"])
                    or (paired and (start > 0 or remainder))):
                chain = []
                if remainder:
                    parts.append((block["block_id"], remainder, label_end))
            elif remainder:
                parts.append((block["block_id"], remainder, label_end))
                chain = layout.right_chain(block, max_blocks=2, name_field=name_field)
            else:
                chain = layout.right_chain(block, name_field=name_field) or layout.below_chain(
                    block, name_field=name_field
                )

            for index, value_block in enumerate(chain):
                value_id = value_block["block_id"]
                value_end = segments_by_block[value_id][0][1]
                if confirmed_chain:
                    value_end = min(value_end, patient_name_fragment_end(value_block["text"]))
                parts.append((value_id, value_block["text"][:value_end], 0))
                if value_end < len(value_block["text"]):
                    chain = chain[:index + 1]
                    break

            text, segments = compose(parts)

            results = self.service.analyze(text)
            mrn_span = [(block["block_id"], label_end, label_end + len(remainder))]
            exact_mrn = (inline_mrn or paired_mrn_value) and any(
                result.entity_type == "MRN"
                and map_span(result.start, result.end, segments) == mrn_span
                for result in results
            )
            if inline_mrn and (ambiguous_inline_mrn or (not paired_mrn_value and not exact_mrn)):
                halt_reasons.append({
                    "reason": "LABEL_WITHOUT_LOCATABLE_VALUE",
                    "entity_type": label_entity,
                    "label_block_id": block["block_id"],
                    "label_bbox": block["bbox"],
                })
                continue

            found = False
            if paired_mrn_value and not exact_mrn:
                # A labeled, bounded token can contain punctuation omitted by
                # Presidio's MRN pattern. Protect the entire token.
                detections.append(self._detection(
                    layout, block["block_id"], "MRN", 0.5, "label_fallback",
                    label_end, label_end + len(remainder), ["LABEL_CONTEXT_ONLY"],
                    label_block_id=block["block_id"],
                ))
                found = True

            for result in results:

                source_spans = map_span(result.start, result.end, segments)
                for block_id, start, end in source_spans:

                    found = True

                    entity = result.entity_type
                    reasons = []

                    if (
                        label_entity == "PERSON"
                        and entity == "PATIENT_NAME"
                    ):
                        entity = "PERSON"
                        reasons.append("NAME_LABEL_OUTSIDE_PATIENT_SECTION")

                    # Keep the existing review treatment for short labeled MRNs.
                    short_mrn = entity == "MRN" and sum(b - a for _, a, b in source_spans) < 4
                    detections.append(self._detection(
                        layout, block_id, entity, 0.5 if short_mrn else result.score,
                        "label_fallback" if short_mrn else "label_context", start, end,
                        [*reasons, "LABEL_CONTEXT_ONLY"] if short_mrn else reasons,
                        label_block_id=block["block_id"],
                        result=result, source_spans=source_spans,
                    ))

            if confirmed_chain and (len(parts) > 2 or any(
                    name_fragment_kind(part.strip()) == "bilingual" for _, part, _ in parts[1:])):
                fragments = []
                for source_id, part, offset in parts[1:]:
                    left = offset + len(part) - len(part.lstrip())
                    right = offset + len(part.rstrip())
                    fragments.append((source_id, left, right))
                if any(
                    len(normalize_for_compare(layout.by_id[source_id]["text"][left:right])) < 2
                    and not is_name_initial(layout.by_id[source_id]["text"][left:right])
                    for source_id, left, right in fragments
                ):
                    halt_reasons.append({
                        "reason": "PATIENT_NAME_FRAGMENT_UNVERIFIABLE",
                        "entity_type": label_entity, "label_block_id": block["block_id"],
                        "label_bbox": block["bbox"],
                    })
                for source_id, left, right in fragments:
                    if any(d["block_id"] == source_id and d["entity_type"] == label_entity
                           and d["start"] <= left and d["end"] >= right for d in detections):
                        continue
                    detections.append(self._detection(
                        layout, source_id, label_entity, 0.5, "label_fallback", left, right,
                        ["LABEL_CONTEXT_ONLY"], label_block_id=block["block_id"], source_spans=fragments,
                    ))
                found = True

            if found:
                continue

            # 有標籤但 Presidio 無法確認欄位值：保守遮蔽並標記人工確認
            if remainder.strip():
                exact_id = EXACT_NATIONAL_ID_FIELD.fullmatch(block["text"]) if label_entity == "TW_NATIONAL_ID" else None
                start, end = exact_id.span("value") if exact_id else (label_end, label_end + len(remainder))
                detections.append(self._detection(
                    layout, block["block_id"], label_entity, 0.5,
                    "label_fallback", start, end,
                    ["LABEL_CONTEXT_ONLY"],
                    label_block_id=block["block_id"],
                ))

            elif chain:
                # 姓名可能跨多個區塊；其他欄位只取第一個欄位值
                targets = (
                    chain if label_entity in {"PATIENT_NAME", "PERSON"}
                    else chain[:1]
                )
                if name_field and layout.name_fallback_is_other_column(block, chain):
                    targets = chain[1:]

                for value_block in targets:
                    value_id = value_block["block_id"]
                    value_end = segments_by_block[value_id][0][1]
                    if confirmed_chain:
                        value_end = min(value_end, patient_name_fragment_end(value_block["text"]))
                    detections.append(self._detection(
                        layout, value_id, label_entity, 0.5,
                        "label_fallback", 0, len(value_block["text"][:value_end].rstrip()),
                        ["LABEL_CONTEXT_ONLY"],
                        label_block_id=block["block_id"],
                    ))

            elif label_entity in CRITICAL_LABEL_ENTITIES:
                # 必要個資標籤找不到欄位值：無法確認個資位置
                halt_reasons.append({
                    "reason": "LABEL_WITHOUT_LOCATABLE_VALUE",
                    "entity_type": label_entity,
                    "label_block_id": block["block_id"],
                    "label_bbox": block["bbox"],
                })

            else:
                review_items.append({
                    "reason": "LABEL_WITHOUT_VALUE",
                    "entity_type": label_entity,
                    "block_ids": [block["block_id"]],
                })

        # ---------- (2) 單一區塊 ----------
        for block, start, end in sections:

            if (block["block_id"], start, end) in anchors:
                continue

            for result in self.service.analyze(block["text"][start:end]):

                reasons = []
                if (result.entity_type in {"PERSON", "PATIENT_NAME"}
                        and is_confirmed_non_name(block["text"][start:end])):
                    continue

                if result.entity_type == "PERSON":

                    value = block["text"][start + result.start:start + result.end]

                    # 英文 spaCy 對單字或中文判斷不可靠：只標記人工確認，不自動遮蔽
                    if not is_reliable_ner_name(value):
                        review_items.append({
                            "reason": "POSSIBLE_NAME_UNVERIFIED",
                            "entity_type": "PERSON",
                            "block_ids": [block["block_id"]],
                            "bbox": block["bbox"],
                        })
                        continue

                    reasons.append("NER_ONLY")

                detections.append(self._detection(
                    layout, block["block_id"], result.entity_type,
                    result.score, "block", start + result.start, start + result.end, reasons,
                    result=result,
                ))

        # ---------- (3) 同一行合併文字（跨區塊） ----------
        located_name_labels = set()
        missing_name_labels = {item["label_block_id"] for item in halt_reasons
                               if item["reason"] == "LABEL_WITHOUT_LOCATABLE_VALUE"
                               and item["entity_type"] == "PATIENT_NAME"}
        ambiguous_name_anchors = {item["label_block_id"] for item in halt_reasons
                                  if item["reason"] == "PATIENT_NAME_CONTINUATION_UNVERIFIED"}
        for line in layout.lines:
            ambiguous_name_line = any(b["block_id"] in ambiguous_name_anchors for b in line["blocks"])
            for parts in line_segments(line["blocks"], layout.labels, segments_by_block):
                if len(parts) < 2:
                    continue

                text, segments = compose(parts)

                for result in self.service.analyze(text):

                    if (result.entity_type not in LINE_SCAN_ENTITIES
                            or (result.entity_type == "PATIENT_NAME" and ambiguous_name_line)):
                        continue

                    source_spans = map_span(result.start, result.end, segments)
                    if result.entity_type == "PHONE_NUMBER" and is_krt_measurement_match(
                        layout, line["blocks"], source_spans
                    ):
                        continue
                    for block_id, start, end in source_spans:
                        if (result.entity_type == "PATIENT_NAME"
                                and is_confirmed_non_name(layout.by_id[block_id]["text"])):
                            continue
                        if result.entity_type == "MRN" and any(
                            detection["entity_type"] == "MRN"
                            and detection["method"] == "label_fallback"
                            and (detection["block_id"], detection["start"], detection["end"])
                            == (block_id, start, end)
                            for detection in detections
                        ):
                            continue
                        label_block_id = None
                        value_block = layout.by_id[block_id]
                        if (result.entity_type == "PATIENT_NAME"
                                and len(source_spans) == 1
                                and start == 0 and end == len(value_block["text"])):
                            for previous, current in zip(parts, parts[1:]):
                                if current != (block_id, value_block["text"], 0):
                                    continue
                                anchor = layout.by_id[previous[0]]
                                label = layout.labels[anchor["block_id"]]
                                if (anchor["block_id"] in missing_name_labels
                                        and previous == (anchor["block_id"], anchor["text"], 0)
                                        and label and label[1] == "PATIENT_NAME"
                                        and layout.is_pure_label(anchor)
                                        and layout.right_chain(anchor, max_blocks=2, name_field=True)
                                        == [value_block]
                                        and vertical_overlap(anchor, value_block) >= 0.6
                                        and 0 <= value_block["bbox"][0] - anchor["bbox"][2]
                                        <= 6 * min(anchor["height"], value_block["height"])):
                                    label_block_id = anchor["block_id"]
                                    located_name_labels.add(label_block_id)
                                break
                        detections.append(self._detection(
                            layout, block_id, result.entity_type, result.score,
                            "line_context", start, end, [],
                            label_block_id=label_block_id, result=result, source_spans=source_spans,
                        ))

        halt_reasons = [
            item for item in halt_reasons
            if not (item["reason"] == "LABEL_WITHOUT_LOCATABLE_VALUE"
                    and item["entity_type"] == "PATIENT_NAME"
                    and item["label_block_id"] in located_name_labels)
        ]
        detections = [
            item for item in detections
            if item["entity_type"] not in CLINICAL_WEAK_ENTITIES
            or item["label_block_id"] is not None
            or not all(layout.is_clinical_span(span["block_id"], span["start"], span["end"])
                       for span in item["source_spans"])
        ]
        return layout, detections, review_items, halt_reasons

    def _detection(
        self, layout, block_id, entity, score, method,
        start, end, reasons, label_block_id=None, *, result=None, source_spans=None,
    ):

        block = layout.by_id[block_id]

        reasons = list(reasons)

        if score < LOW_DETECTION_SCORE:
            reasons.append("LOW_DETECTION_SCORE")

        if entity in POLICY_PENDING_ENTITIES:
            reasons.append("POLICY_PENDING")

        confidence = block.get("confidence")

        if confidence is not None and confidence < LOW_OCR_CONFIDENCE:
            reasons.append("LOW_OCR_CONFIDENCE")

        metadata = getattr(result, "recognition_metadata", None) or {}
        recognizer_name = metadata.get("recognizer_name")
        recognizer_name = recognizer_name if isinstance(recognizer_name, str) else None
        coordinate_source = {"original_ocr": "ORIGINAL_OCR", "redacted_reocr": "REOCR"}.get(
            self.stage, "UNKNOWN"
        )
        rule_id = f"detector.{method}"
        if recognizer_name:
            rule_id += f".{recognizer_name}"
        detected_text = block["text"][start:end]
        return {
            "block_id": block_id,
            "entity_type": entity,
            "score": round(float(score), 4),
            "method": method,
            "start": start,
            "end": end,
            "value": detected_text,
            "label_block_id": label_block_id,
            "review_reasons": reasons,
            "page_number": self.page_number,
            "stage": self.stage,
            "detected_text": detected_text,
            "recognizer_name": recognizer_name,
            "detection_method": method,
            "rule_id": rule_id,
            "coordinate_source": coordinate_source,
            "ocr_confidence": confidence,
            "score_source": "HEURISTIC" if result is None else "PRESIDIO",
            "bbox": block["bbox"],
            "source_spans": [
                {"block_id": source_id, "start": source_start, "end": source_end,
                 "bbox": layout.by_id[source_id]["bbox"]}
                for source_id, source_start, source_end in (source_spans or [(block_id, start, end)])
            ],
        }


# =====================================================
# 5. 建立遮蔽計畫
# =====================================================

def residual_has_other_data(block, ranges, label_end):
    """
    遮蔽整個區塊時，檢查區塊內是否還有個資以外的資料（可能誤遮醫療資訊）。
    """

    keep = [True] * len(block["text"])

    for start, end in ranges:
        for index in range(max(0, start), min(len(keep), end)):
            keep[index] = False

    for index in range(min(label_end, len(keep))):
        keep[index] = False

    residual = "".join(
        char for char, flag in zip(block["text"], keep) if flag
    )

    residual = re.sub(r"[\s,，:：;；()（）\-–—/|.]+", "", residual)

    return bool(residual)


def char_width(char):
    """
    估計字元相對寬度（中文全形 = 1）。
    """

    if re.match(r"[⺀-鿿＀-￯　-〿]", char):
        return 1.0
    if char.isspace() or char in ":;,.'|!":
        return 0.3
    if char.isupper() or char.isdigit():
        return 0.6
    return 0.5


def value_bbox(block, start, end=None, *, margin=0.5):
    """
    依字元寬度推算 block["text"][start:end] 的位置，只遮蔽個資（保留前方標籤或標題）。
    兩側各多留半個字寬，避免推算誤差造成漏遮；個資在區塊結尾時遮到區塊右緣。
    """

    x1, y1, x2, y2 = block["bbox"]

    text = block["text"]

    if end is None or not text[end:].strip():
        end = len(text)

    widths = [char_width(char) for char in text]
    total = sum(widths)

    if total <= 0:
        return block["bbox"]

    unit = (x2 - x1) / total

    value_x1 = x1 + sum(widths[:start]) * unit - unit * margin

    value_x2 = x2 if end >= len(text) else x1 + sum(widths[:end]) * unit + unit * margin

    return [max(x1, int(value_x1)), y1, min(x2, int(value_x2 + 0.999)), y2]


def limit_mask_at_number_separator(block, bbox, start, end, number_spans):
    """Use a known blank separator for the safety margin within the same OCR box."""
    text = block["text"]
    glyph_box = value_bbox(block, start, end, margin=0)
    for number_start, number_end, region in number_spans:
        if (end < number_start and text[end:number_start].isspace()
                and glyph_box[2] <= region[0]):
            bbox[2] = min(bbox[2], region[0])
        elif (number_end < start and text[number_end:start].isspace()
                and glyph_box[0] >= region[2]):
            bbox[0] = max(bbox[0], region[2])
    return bbox


def known_value_pattern(item):
    """
    與 verify_deid.find_known_residue 相同的比對規則：
    英文姓名片段比對完整單字，其餘允許中間有空白或標點。
    """

    value = item["value"].strip()

    if item["kind"] == "name_part" and value.isascii():
        return re.compile(rf"(?<![A-Za-z]){re.escape(value)}(?![A-Za-z])", re.IGNORECASE)

    chars = [re.escape(char) for char in re.sub(r"[\W_]+", "", value)]

    if len(chars) < 2:
        return None

    return re.compile(r"[\W_]*".join(chars), re.IGNORECASE)


def find_document_known_values(detector, layout, blocks, detections, known_values):
    """
    多頁文件：其他頁已確認的個資值（例如第 1 頁的醫師姓名），
    在本頁沒有標籤時也必須遮蔽，並標記待人工確認。
    """

    found = []

    covered = {}

    for detection in detections:
        covered.setdefault(detection["block_id"], []).append(
            (detection["start"], detection["end"])
        )

    for item in known_values:
        if item["entity_type"] == "STUDY_ID":
            continue
        pattern = known_value_pattern(item)

        if pattern is None:
            continue

        for block in blocks:

            for match in pattern.finditer(block["text"]):
                if (item["entity_type"] in CLINICAL_WEAK_ENTITIES
                        and layout.is_clinical_span(block["block_id"], match.start(), match.end())):
                    continue

                ranges = covered.setdefault(block["block_id"], [])

                if any(match.start() < end and match.end() > start for start, end in ranges):
                    continue

                ranges.append((match.start(), match.end()))

                found.append(detector._detection(
                    layout, block["block_id"], item["entity_type"], 0.9,
                    "document_known_value", match.start(), match.end(),
                    ["KNOWN_VALUE_FROM_OTHER_PAGE"],
                ))

    return found


def locate_expected_candidate(layout, item):
    from extract_report_fields import field_sections

    candidate = layout.by_id.get(item["block_id"])
    if (candidate is None or candidate["bbox"] != item["bbox"]
            or candidate["confidence"] != item["confidence"]):
        return None

    value, entity = item["value"], item["entity_type"]
    if entity == "PATIENT_NAME" and is_name_field_boundary(value):
        return None
    candidate_text = candidate["text"]
    if entity == "PATIENT_NAME":
        candidate_text = candidate_text[:patient_name_fragment_end(candidate_text)]
    matches = set()
    for anchor in layout.blocks:
        text = anchor["text"]
        for start, end, is_number in field_segments(text):
            if is_number:
                continue
            for left, right in field_sections(text, start, end):
                if anchor is not candidate and (left != 0 or right != len(text)):
                    continue
                label = match_field_label(text[left:right])
                if not label:
                    continue
                _, label_entity, label_end = label
                if label_entity == "PERSON" and layout.in_patient_section(anchor):
                    label_entity = "PATIENT_NAME"
                if label_entity != entity:
                    continue
                raw_value = text[left + label_end:right].rstrip()
                if anchor is candidate and raw_value == value:
                    offset = left + label_end
                    matches.add((anchor["block_id"], left, offset, offset + len(value)))
                elif anchor is not candidate and candidate_text.strip() == value:
                    if entity == "PATIENT_NAME" and not is_name_field_boundary(raw_value):
                        neighbors, _ = layout.patient_name_chain(anchor, raw_value)
                    elif not raw_value:
                        neighbors = layout.right_chain(anchor, max_blocks=1) or layout.below_chain(anchor, max_blocks=1)
                    else:
                        neighbors = []
                    if any(neighbor is candidate for neighbor in neighbors):
                        offset = len(candidate["text"]) - len(candidate["text"].lstrip())
                        matches.add((anchor["block_id"], left, offset, offset + len(value)))
    return next(iter(matches)) if len(matches) == 1 else None


def locate_expected_values(detector, layout, evidence):
    detections, halts = [], []
    resolved = set()
    for item in evidence:
        span = locate_expected_candidate(layout, item)
        if span is None:
            halts.append({"reason": "EXPECTED_PII_LOCATION_UNVERIFIED", "entity_type": item["entity_type"],
                          "label_block_id": item["block_id"]})
            continue
        anchor, _, start, end = span
        resolved.add((anchor, item["entity_type"]))
        detection = detector._detection(
            layout, item["block_id"], item["entity_type"], item["confidence"], "expected_pii_location",
            start, end, [], label_block_id=anchor,
        )
        detection["known_value_source"] = item["source"]
        detections.append(detection)
    return detections, halts, resolved


def build_mask_plan(blocks, service, source_ocr_json=None, document_known_values=None, *,
                    page_number=1, expected_evidence=(), expected_halts=(), scoped_mrns=None):

    detector = Detector(service, page_number=page_number)

    layout, detections, review_items, halt_reasons = detector.detect(blocks)

    localized, unresolved, resolved = locate_expected_values(detector, layout, expected_evidence)
    halt_reasons = [
        item for item in halt_reasons
        if not (item["reason"] == "LABEL_WITHOUT_LOCATABLE_VALUE"
                and (item["label_block_id"], item["entity_type"]) in resolved)
    ] + unresolved + list(expected_halts)

    if document_known_values:
        detections += find_document_known_values(
            detector, layout, blocks, detections + localized, document_known_values
        )
    propagation_values = collect_known_values(detections)
    if scoped_mrns is not None:
        propagation_values = [
            item for item in propagation_values
            if item["entity_type"] != "MRN" or normalize_for_compare(item["value"]) not in scoped_mrns
        ]
    detections += localized

    masks = []

    detections_by_block = {}

    for detection in detections:
        if detection["entity_type"] != "STUDY_ID":
            detections_by_block.setdefault(detection["block_id"], []).append(detection)

    protected_number_regions = []
    number_spans_by_block = {}
    for block in blocks:
        block_id = block["block_id"]
        clinical = layout.clinical_spans.get(block_id)
        if clinical and not any(item["start"] < clinical[1] and clinical[0] < item["end"]
                                for item in detections_by_block.get(block_id, [])):
            start, end = clinical
            region = value_bbox(block, start, end, margin=0)
            protected_number_regions.append(region)
            number_spans_by_block.setdefault(block_id, []).append((start, end, region))
        for start, end, is_number in field_segments(block["text"]):
            if not is_number:
                continue
            if any(item["start"] < end and start < item["end"]
                   for item in detections_by_block.get(block_id, [])):
                continue
            end = start + len(block["text"][start:end].rstrip())
            region = value_bbox(block, start, end, margin=0)
            protected_number_regions.append(region)
            number_spans_by_block.setdefault(block_id, []).append((start, end, region))

        label = layout.labels.get(block_id)
        if (label and layout.is_pure_label(block)
                and NUMBER_FIELD_RE.match(block["text"].lstrip())):
            neighbors = layout.right_chain(block, max_blocks=1) or layout.below_chain(block, max_blocks=1)
            if neighbors and neighbors[0]["block_id"] not in detections_by_block:
                protected_number_regions.append(neighbors[0]["bbox"])

    from extract_report_fields import PAIR_AT_START, field_sections

    mask_groups = []
    for block_id, items in sorted(detections_by_block.items()):
        text = layout.by_id[block_id]["text"]
        sections = list(field_sections(text))
        if len(sections) > 1 and any(PAIR_AT_START.match(text, left, right) for left, right in sections):
            grouped = [
                [item for item in items if left <= item["start"] < item["end"] <= right]
                for left, right in sections
            ]
            if sum(map(len, grouped)) == len(items):
                mask_groups.extend((block_id, group) for group in grouped if group)
                continue
        mask_groups.append((block_id, items))

    for index, (block_id, items) in enumerate(mask_groups, start=1):

        block = layout.by_id[block_id]

        # 同類型已有高分偵測（例如標籤上下文）時，不因其他方法的低分而標記
        confident_entities = {
            item["entity_type"]
            for item in items
            if item["score"] >= LOW_DETECTION_SCORE
        }

        reasons = sorted({
            reason
            for item in items
            for reason in item["review_reasons"]
            if not (
                reason == "LOW_DETECTION_SCORE"
                and item["entity_type"] in confident_entities
            )
        })

        label = layout.labels.get(block_id)
        label_end = label[2] if label else 0

        mask_bbox = block["bbox"]

        ranges = [(item["start"], item["end"]) for item in items]
        span_start = min(start for start, _ in ranges)
        span_end = max(end for _, end in ranges)

        if residual_has_other_data(block, ranges, label_end):

            # 只遮蔽個資所在範圍；範圍內仍夾雜其他文字時才需特別確認
            inner = {"text": block["text"][span_start:span_end]}

            if residual_has_other_data(
                inner, [(s - span_start, e - span_start) for s, e in ranges], 0
            ):
                reasons.append("MASKED_BLOCK_CONTAINS_OTHER_TEXT")

            mask_bbox = value_bbox(block, span_start, span_end)
            reasons.append("PARTIAL_MASK_ESTIMATED")

        elif label_end and span_start >= label_end:
            # 標籤與欄位值在同一區塊：只遮蔽欄位值
            mask_bbox = value_bbox(block, span_start, span_end)
            reasons.append("PARTIAL_MASK_ESTIMATED")

        if "PARTIAL_MASK_ESTIMATED" in reasons and block_id in number_spans_by_block:
            mask_bbox = limit_mask_at_number_separator(
                block, mask_bbox, span_start, span_end, number_spans_by_block[block_id]
            )

        if any(
            max(mask_bbox[0], region[0]) < min(mask_bbox[2], region[2])
            and max(mask_bbox[1], region[1]) < min(mask_bbox[3], region[3])
            for region in protected_number_regions
        ):
            reasons.append("NUMBER_FIELD_OVERLAPS_REQUIRED_MASK")

        exact_id = EXACT_NATIONAL_ID_FIELD.fullmatch(block["text"])
        protected_left_edge = None
        if (exact_id and {item["entity_type"] for item in items} == {"TW_NATIONAL_ID"}
                and (span_start, span_end) == exact_id.span("value")):
            widths = [char_width(char) for char in block["text"]]
            x1, _, x2, _ = block["bbox"]
            protected_left_edge = min(mask_bbox[0], round(
                x1 + (x2 - x1) * sum(widths[:exact_id.end("label")]) / sum(widths)
            ))

        masks.append({
            "mask_id": f"mask_{index:03d}",
            "block_id": block_id,
            "block_bbox": block["bbox"],
            "bbox": mask_bbox,
            "entity_types": sorted({item["entity_type"] for item in items}),
            "methods": sorted({item["method"] for item in items}),
            "max_score": max(item["score"] for item in items),
            "needs_review": bool(reasons),
            "review_reasons": sorted(set(reasons)),
            **({"padding_left_limit": protected_left_edge} if protected_left_edge is not None else {}),
        })

    if not masks:
        review_items.append({"reason": "NO_PII_DETECTED", "block_ids": []})

    if not any("PATIENT_NAME" in mask["entity_types"] for mask in masks):
        review_items.append({"reason": "NO_PATIENT_NAME_DETECTED", "block_ids": []})

    entity_counts = {}

    for mask in masks:
        for entity in mask["entity_types"]:
            entity_counts[entity] = entity_counts.get(entity, 0) + 1

    masked_ids = {mask["block_id"] for mask in masks}

    # 已遮蔽區塊不需重複列為疑似個資
    review_items = [
        item for item in review_items
        if item["reason"] != "POSSIBLE_NAME_UNVERIFIED"
        or not set(item["block_ids"]) <= masked_ids
    ]

    plan = {
        "schema_version": "mask_plan/v1",
        "warning": "含原始個資，僅供本機驗證使用，禁止上傳或提供雲端 AI",
        "source_ocr_json": str(source_ocr_json) if source_ocr_json else None,
        "status": "HALTED" if halt_reasons else "READY",
        "page_number": page_number,
        "diagnostics": diagnostics(
            [{"name": "mask_plan_ready", "passed": not halt_reasons}],
            [
                failure(
                    "MASK_PLAN", "MASK_PLAN_HALTED", f"mask_plan.{item['reason']}",
                    **location(layout.by_id.get(item["label_block_id"], {}), page_number,
                               "ORIGINAL_OCR" if item["label_block_id"] in layout.by_id else "UNKNOWN"),
                    entity_type=item["entity_type"],
                    ocr_confidence=layout.by_id.get(item["label_block_id"], {}).get("confidence"),
                )
                for item in halt_reasons
            ],
        ),
        "halt_reasons": halt_reasons,
        "block_count": len(blocks),
        "masks": masks,
        "entity_counts_by_block": entity_counts,
        "review_items": review_items,
        "policy_pending_entities": sorted(
            set(entity_counts) & POLICY_PENDING_ENTITIES
        ),
        "detections": detections,
        "known_values": collect_known_values(detections),
        **({"_propagation_values": propagation_values} if scoped_mrns is not None else {}),
        "protected_number_regions": protected_number_regions,
        "unmasked_blocks": [
            {"block_id": block["block_id"], "bbox": block["bbox"]}
            for block in blocks
            if block["block_id"] not in masked_ids
        ],
        "medical_terms_present": find_medical_terms(
            block["text"]
            for block in blocks
            if block["block_id"] not in masked_ids
        ),
    }

    return plan


def collect_known_values(detections):
    """
    建立驗證用的已知個資清單（完整值與姓名片段）。
    """

    values = set()

    for detection in detections:

        if detection["entity_type"] == "STUDY_ID":
            continue
        value = detection["value"].strip()

        if len(value) < 2 and (not value or detection["entity_type"] != "MRN"):
            continue

        entity = detection["entity_type"]

        values.add((value, "full", entity))

        if entity in {"PATIENT_NAME", "PERSON", "MEDICAL_STAFF_NAME"}:

            for part in re.findall(r"[一-鿿]{2,}", value):
                values.add((part, "name_part", entity))

            for part in re.findall(r"[A-Za-z]{3,}", value):
                values.add((part, "name_part", entity))

    return [
        {"value": value, "kind": kind, "entity_type": entity}
        for value, kind, entity in sorted(values)
    ]


# =====================================================
# 6. 主程式
# =====================================================

def main():

    parser = argparse.ArgumentParser(description="Presidio 個資區塊偵測")
    parser.add_argument(
        "--ocr-json",
        default=PROJECT_ROOT / "output" / "private" / "patient_test_ocr_result.json",
        type=Path,
    )
    parser.add_argument(
        "--plan",
        default=PROJECT_ROOT / "output" / "private" / "patient_test_mask_plan.json",
        type=Path,
    )
    parser.add_argument(
        "--page",
        type=int,
        default=None,
        help="多頁 PDF OCR JSON 要處理的頁碼",
    )
    parser.add_argument(
        "--all-pages",
        action="store_true",
        help="多頁 PDF：一次偵測所有頁面並跨頁比對已知個資；--plan 需含 {page}",
    )
    parser.add_argument("--expected-pii", type=Path)
    args = parser.parse_args()

    try:
        expected = load_expected_pii(args.expected_pii, ocr_attempt_id=args.ocr_json.parent.name)
    except ValueError:
        print("INVALID_EXPECTED_PII_CONTRACT")
        sys.exit(2)

    from presidio_service import PresidioService

    if args.all_pages:
        main_all_pages(args, PresidioService(), expected)
        return

    blocks = load_ocr_blocks(args.ocr_json, args.page)

    print(f"讀取 OCR 區塊：{len(blocks)} 個")

    page = args.page or 1
    plan = build_document_plans({page: blocks}, PresidioService(), args.ocr_json,
                                max_rounds=0, expected=expected)[page]

    args.plan.parent.mkdir(parents=True, exist_ok=True)

    with open(args.plan, "w", encoding="utf-8") as file:
        json.dump(plan, file, ensure_ascii=False, indent=2)

    print_summary(plan)

    print("\n遮蔽計畫已保存於私有目錄")

    if plan["status"] != "READY":
        print("\n❌ 無法可靠判斷個資位置，已停止自動遮蔽，請人工確認。")
        sys.exit(2)


def build_document_plans(pages, service, source_ocr_json=None, max_rounds=3, *, expected=None):
    """
    pages：{頁碼: OCR 區塊}。先逐頁偵測，再以全部頁面的已知個資重新建立各頁計畫，
    直到已知個資不再增加。
    """

    evidence = (expected or {}).get("evidence", [])
    scoped_mrns = None
    if "ocr_attempt_id" in (expected or {}):
        scoped_mrns = {normalize_for_compare(item["value"]) for item in expected["known_values"]
                       if item["entity_type"] == "MRN"}
    by_page = {page: [] for page in pages}
    reference_failures = []
    for item in evidence:
        if item["source"] in OCR_SOURCES:
            if item["page"] not in by_page:
                reference_failures.append(item)
            else:
                by_page[item["page"]].append(item)
    mrn_candidates = {(item["page"], item["block_id"], item["value"])
                      for items in by_page.values() for item in items if item["entity_type"] == "MRN"}
    candidate_refs = {(page, block_id) for page, block_id, _ in mrn_candidates}
    for item in evidence:
        if item["source"] != "MANUAL_CONFIRMED_MRN":
            continue
        refs = {(ref["page"], ref["block_id"]) for ref in item["references"]}
        matching = {(page, block_id) for page, block_id, value in mrn_candidates
                    if item["correction_reason"] == "OCR_RECOGNITION_ERROR" or value == item["value"]}
        if not refs <= candidate_refs or not refs & matching:
            reference_failures.append(item)

    first_page = min(pages, default=None)
    names_by_anchor = {}
    for page, items in by_page.items():
        candidates = [item for item in items if item["entity_type"] == "PATIENT_NAME"]
        if not candidates:
            continue
        layout = Layout(pages[page])
        for item in candidates:
            span = locate_expected_candidate(layout, item)
            if span is not None:
                anchor, anchor_offset, left, right = span
                fragments = names_by_anchor.setdefault((page, anchor, anchor_offset), {})
                fragments[(item["block_id"], left, right)] = item["value"]

    name_conflict = len({
        normalize_for_compare("".join(fragments.values())) for fragments in names_by_anchor.values()
    }) > 1
    halts_by_page = {
        page: [{"reason": "EXPECTED_PII_REFERENCE_UNVERIFIED",
                "entity_type": item["entity_type"], "label_block_id": None}
               for item in reference_failures] if page == first_page else []
        for page in pages
    }
    if name_conflict:
        for page, anchor in {(page, anchor) for page, anchor, _ in names_by_anchor}:
            halts_by_page[page].append({
                "reason": "PATIENT_NAME_CANDIDATES_CONFLICT", "entity_type": "PATIENT_NAME",
                "label_block_id": anchor,
            })

    def make_plans(known_values=None):
        return {
            page: build_mask_plan(
                blocks, service, source_ocr_json, known_values, page_number=page,
                expected_evidence=by_page[page], scoped_mrns=scoped_mrns,
                expected_halts=halts_by_page[page],
            )
            for page, blocks in pages.items()
        }

    plans = make_plans()

    def collect(plans):
        return {
            (item["value"], item["kind"], item["entity_type"]): item
            for plan in plans.values()
            for item in plan.get("_propagation_values", plan["known_values"])
        }

    known = collect(plans)

    for _ in range(max_rounds):

        plans = make_plans(list(known.values()))

        updated = collect(plans)

        if set(updated) <= set(known):
            break

        known.update(updated)

    for page, plan in plans.items():
        plan.pop("_propagation_values", None)
        plan["page"] = page

    return plans


def main_all_pages(args, service, expected=None):

    if "{page}" not in str(args.plan):
        print("❌ --all-pages 模式的 --plan 需包含 {page}，例如 sample_p{page}_mask_plan.json")
        sys.exit(2)

    with open(args.ocr_json, "r", encoding="utf-8") as file:
        page_numbers = [item["page"] for item in json.load(file)["pages"]]

    pages = {page: load_ocr_blocks(args.ocr_json, page) for page in page_numbers}

    plans = build_document_plans(pages, service, args.ocr_json, expected=expected)

    halted = []

    for page, plan in plans.items():

        path = Path(str(args.plan).replace("{page}", f"{page:03d}"))
        path.parent.mkdir(parents=True, exist_ok=True)

        with open(path, "w", encoding="utf-8") as file:
            json.dump(plan, file, ensure_ascii=False, indent=2)

        print(f"\n---------- 第 {page} 頁（{len(pages[page])} 個區塊）----------")
        print_summary(plan)

        if plan["status"] != "READY":
            halted.append(page)

    print("\n遮蔽計畫已保存於私有目錄")

    if halted:
        print(f"\n❌ 第 {halted} 頁無法可靠判斷個資位置，已停止自動遮蔽，請人工確認。")
        sys.exit(2)


def print_summary(plan):
    """
    只顯示類型、數量與區塊編號，不顯示個資內容。
    """

    print("\n========== 個資偵測摘要 ==========")
    print(f"狀態：{plan['status']}")
    print(f"需遮蔽區塊：{len(plan['masks'])} 個")

    for entity, count in sorted(plan["entity_counts_by_block"].items()):
        print(f"  {entity}: {count} 個區塊")

    review_masks = [mask for mask in plan["masks"] if mask["needs_review"]]

    print(f"需人工確認的遮蔽區塊：{len(review_masks)} 個")

    for mask in review_masks:
        print(
            f"  {mask['mask_id']} ({mask['block_id']}) "
            f"{','.join(mask['entity_types'])} → {','.join(mask['review_reasons'])}"
        )

    for item in plan["review_items"]:
        print(f"  待確認：{item['reason']} {item.get('entity_type', '')}")

    for item in plan["halt_reasons"]:
        print(f"  ⛔ {item['reason']} {item['entity_type']} ({item['label_block_id']})")

    if plan["policy_pending_entities"]:
        print(
            "處理規則待確認的類型（已先保守遮蔽）："
            + ", ".join(plan["policy_pending_entities"])
        )


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
