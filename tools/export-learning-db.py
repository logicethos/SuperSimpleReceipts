#!/usr/bin/env python3
"""Export local SQLite learning DB to data/seed-from-local.json for Postgres import."""
from __future__ import annotations

import json
import os
import sqlite3
import sys
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DB = Path(os.environ.get("SQLITE_PATH", ROOT / "SuperSimpleReceipts.Api" / "kashflow_learning.db"))
OUT = Path(os.environ.get("SEED_OUT", ROOT / "data" / "seed-from-local.json"))
TABLES = [
    "ai_models",
    "app_config",
    "inbox_items",
    "processed_invoices",
    "prompt_configs",
    "supplier_aliases",
    "supplier_defaults",
]


def main() -> int:
    if not DB.is_file():
        print(f"Missing DB: {DB}", file=sys.stderr)
        return 1
    OUT.parent.mkdir(parents=True, exist_ok=True)
    con = sqlite3.connect(DB)
    con.row_factory = sqlite3.Row
    cur = con.cursor()
    payload = {
        "exported_at": datetime.now(timezone.utc).isoformat(),
        "source": str(DB.name),
        "tables": {},
    }
    for t in TABLES:
        rows = cur.execute(f'SELECT * FROM "{t}"').fetchall()
        payload["tables"][t] = [dict(r) for r in rows]
        print(f"{t}: {len(rows)}")
    OUT.write_text(json.dumps(payload, separators=(",", ":"), default=str), encoding="utf-8")
    print(f"Wrote {OUT} ({OUT.stat().st_size / 1024:.1f} KiB)")
    print("Local SQLite was not modified.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
