#!/usr/bin/env python3
"""Accept CUPS socket print jobs and save them as PDFs for Super Simple Receipts."""
import os
import re
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HOST = os.environ.get("SSRECEIPTS_PRINT_HOST", "127.0.0.1")
PORT = int(os.environ.get("SSRECEIPTS_PRINT_PORT", "9109"))
SPOOL = Path(os.environ.get("SSRECEIPTS_SPOOL", str(Path.home() / ".local/share/ssreceipts/spool")))
GS = os.environ.get("GS", "/usr/bin/gs")


def log(msg: str) -> None:
    print(f"ssreceipts-listener: {msg}", file=sys.stderr, flush=True)


def ensure_spool() -> None:
    for sub in ("", "processed", "failed"):
        (SPOOL / sub if sub else SPOOL).mkdir(parents=True, exist_ok=True)


def is_pdf(data: bytes) -> bool:
    return data.lstrip().startswith(b"%PDF")


def safe_name(title: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9._-]+", "_", title).strip("._")[:80]
    return cleaned or "receipt"


def to_pdf(raw: bytes, dest: Path) -> None:
    if is_pdf(raw):
        dest.write_bytes(raw)
        return
    if not os.access(GS, os.X_OK):
        raise RuntimeError("Ghostscript not found; cannot convert print job to PDF")
    with tempfile.NamedTemporaryFile(prefix="ssreceipts-", suffix=".raw", delete=False) as tmp:
        tmp.write(raw)
        raw_path = tmp.name
    try:
        result = subprocess.run(
            [GS, "-q", "-dSAFER", "-dNOPAUSE", "-dBATCH", "-sDEVICE=pdfwrite", f"-sOutputFile={dest}", raw_path],
            capture_output=True,
            text=True,
            check=False,
        )
        if result.returncode != 0 or not dest.exists() or dest.stat().st_size == 0:
            err = (result.stderr or result.stdout or "ghostscript failed").strip()
            raise RuntimeError(err)
    finally:
        try:
            os.unlink(raw_path)
        except OSError:
            pass


def handle(conn: socket.socket) -> None:
    chunks = []
    while True:
        data = conn.recv(1024 * 256)
        if not data:
            break
        chunks.append(data)
    raw = b"".join(chunks)
    if not raw:
        log("empty job ignored")
        return
    stamp = time.strftime("%Y%m%d-%H%M%S")
    dest = SPOOL / f"print-{stamp}.pdf"
    to_pdf(raw, dest)
    dest.chmod(0o664)
    log(f"queued {dest} ({dest.stat().st_size} bytes)")


def main() -> int:
    ensure_spool()
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind((HOST, PORT))
    sock.listen(8)
    log(f"listening on {HOST}:{PORT}, spool={SPOOL}")
    while True:
        conn, addr = sock.accept()
        try:
            log(f"job from {addr[0]}:{addr[1]}")
            handle(conn)
        except Exception as ex:
            log(f"failed: {ex}")
        finally:
            try:
                conn.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            conn.close()


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except KeyboardInterrupt:
        raise SystemExit(0)
