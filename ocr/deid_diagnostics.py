"""Structured metadata for private de-identification reports."""

from functools import lru_cache
from hashlib import sha256
from pathlib import Path


@lru_cache(maxsize=1)
def rule_version():
    """Fingerprint the deployed first-party rule sources, never patient data."""
    digest = sha256()
    for name in ("custom_recognizers.py", "deid_rules.py", "presidio_service.py",
                 "pii_block_detector.py", "text_organizer.py", "image_redactor.py", "verify_deid.py"):
        source = Path(__file__).with_name(name).read_bytes().replace(b"\r\n", b"\n")
        digest.update(name.encode("ascii") + b"\0" + sha256(source).digest())
    return "sha256:" + digest.hexdigest()


def failure(stage, reason, rule_id, **details):
    return {
        "failure_stage": stage,
        "failure_reason_code": reason,
        "rule_id": rule_id,
        **details,
    }


def diagnostics(checks, failures, *, not_run=()):
    return {
        "schema_version": "deid_diagnostics/v1",
        "rule_version": rule_version(),
        "checks": [
            {"name": item["name"], "status": "PASS" if item["passed"] else "FAIL"}
            for item in checks
        ] + [{"name": name, "status": "NOT_RUN"} for name in not_run],
        "failures": failures,
    }


def location(block, page, coordinate_source):
    return {
        "page_number": page,
        "block_id": block.get("block_id"),
        "bbox": block.get("bbox"),
        "coordinate_source": coordinate_source,
    }
