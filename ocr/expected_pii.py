"""Validate the private worker-to-OCR known-value envelope."""

import json
import math
import re


SCHEMA = "expected_pii/v1"
OCR_SOURCES = {
    "OCR_MRN_CANDIDATE": "MRN",
    "OCR_PATIENT_NAME_CANDIDATE": "PATIENT_NAME",
}
SOURCES = {**OCR_SOURCES, "UPLOAD_MRN": "MRN", "MANUAL_CONFIRMED_MRN": "MRN"}
ATTEMPT = re.compile(r"[a-f0-9]{32}")
BLOCK = re.compile(r"block_[0-9]{4,}")
REQUEST_ID = re.compile(r"[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}")


def valid_reference(item):
    return (
        isinstance(item, dict)
        and type(item.get("page")) is int and item["page"] >= 1
        and isinstance(item.get("block_id"), str) and BLOCK.fullmatch(item["block_id"])
    )


def parse_expected_pii(data, *, ocr_attempt_id=None):
    if not isinstance(data, dict) or not isinstance(data.get("known_values"), list):
        raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
    known = data["known_values"]
    for item in known:
        if (
            not isinstance(item, dict)
            or not isinstance(item.get("value"), str) or not item["value"].strip()
            or not isinstance(item.get("entity_type"), str)
            or item.get("kind") not in ("full", "name_part")
        ):
            raise ValueError("INVALID_EXPECTED_PII_CONTRACT")

    if "schema_version" not in data:
        if "evidence" in data or "ocr_attempt_id" in data:
            raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
        return {"known_values": [
            {key: item[key] for key in ("value", "entity_type", "kind")} for item in known
        ], "evidence": []}

    attempt = data.get("ocr_attempt_id")
    evidence = data.get("evidence")
    if (
        data["schema_version"] != SCHEMA or not isinstance(evidence, list)
        or not isinstance(attempt, str) or not ATTEMPT.fullmatch(attempt)
        or (ocr_attempt_id is not None and ocr_attempt_id != attempt)
    ):
        raise ValueError("INVALID_EXPECTED_PII_CONTRACT")

    source_sets = {(item["value"], item["entity_type"], item["kind"]): set() for item in known}
    for item in evidence:
        if not isinstance(item, dict):
            raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
        source = item.get("source")
        entity = item.get("entity_type")
        value = item.get("value")
        if (
            not isinstance(source, str) or source not in SOURCES or SOURCES[source] != entity
            or not isinstance(value, str) or (value, entity, "full") not in source_sets
        ):
            raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
        source_sets[(value, entity, "full")].add(source)
        if source in OCR_SOURCES:
            box, confidence = item.get("bbox"), item.get("confidence")
            if (
                not valid_reference(item) or item.get("review_status") != "UNVERIFIED"
                or not isinstance(box, list) or len(box) != 4
                or not all(type(n) is int and n >= 0 for n in box)
                or box[0] >= box[2] or box[1] >= box[3]
                or type(confidence) not in (int, float) or not 0 <= confidence <= 1
                or not math.isfinite(confidence)
            ):
                raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
        elif source == "MANUAL_CONFIRMED_MRN":
            refs = item.get("references")
            version = item.get("correction_version")
            request_id = item.get("correction_request_id")
            if (
                item.get("review_status") != "REVALIDATED"
                or item.get("correction_reason") not in ("UPLOAD_MRN_INPUT_ERROR", "OCR_RECOGNITION_ERROR")
                or type(version) is not int or version < 1
                or not isinstance(request_id, str) or not REQUEST_ID.fullmatch(request_id)
                or not isinstance(refs, list) or not refs or not all(valid_reference(ref) for ref in refs)
            ):
                raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
        elif item.get("review_status") != "UNVERIFIED":
            raise ValueError("INVALID_EXPECTED_PII_CONTRACT")

    if any(not sources for sources in source_sets.values()):
        raise ValueError("INVALID_EXPECTED_PII_CONTRACT")
    return {
        "ocr_attempt_id": attempt,
        "known_values": [
            {"value": value, "entity_type": entity, "kind": kind, "sources": sorted(sources)}
            for (value, entity, kind), sources in source_sets.items()
        ],
        "evidence": evidence,
    }


def load_expected_pii(path, *, ocr_attempt_id=None):
    if path is None:
        return {"known_values": [], "evidence": []}
    try:
        return parse_expected_pii(
            json.loads(path.read_text(encoding="utf-8")), ocr_attempt_id=ocr_attempt_id
        )
    except (OSError, ValueError, RecursionError):
        raise ValueError("INVALID_EXPECTED_PII_CONTRACT") from None
