#!/usr/bin/env python3
"""Strip credentials from data/seed-from-local.json for Cursor Apps publish."""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SEED = ROOT / "data" / "seed-from-local.json"

SENSITIVE_APP_KEYS = {
    "GoogleDrive_ClientId",
    "GoogleDrive_ClientSecret",
    "GoogleDrive_RefreshToken",
    "GoogleDrive_Token:user",
}


def main() -> None:
    payload = json.loads(SEED.read_text())
    tables = payload.setdefault("tables", {})
    for row in tables.get("ai_models", []):
        if "api_key" in row:
            row["api_key"] = ""
    tables["app_config"] = [
        row
        for row in tables.get("app_config", [])
        if row.get("key") not in SENSITIVE_APP_KEYS
    ]
    payload["secrets_redacted_for_cursor_app"] = True
    SEED.write_text(json.dumps(payload, separators=(",", ":"), ensure_ascii=False) + "\n")
    print(f"redacted secrets in {SEED}")


if __name__ == "__main__":
    main()
