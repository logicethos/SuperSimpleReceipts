#!/bin/bash
# Install a user-level CUPS printer that feeds Super Simple Receipts.
# Does not require root. The listener runs in the current login session.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
LISTENER="$ROOT/printer/ssreceipts-listener.py"
UNIT_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
SPOOL="${SSRECEIPTS_SPOOL:-$HOME/.local/share/ssreceipts/spool}"
PORT="${SSRECEIPTS_PRINT_PORT:-9109}"
PRINTER_NAME="SSReceipts"

mkdir -p "$SPOOL/processed" "$SPOOL/failed" "$UNIT_DIR" "$HOME/.local/bin"
chmod 755 "$LISTENER"
ln -sfn "$LISTENER" "$HOME/.local/bin/ssreceipts-listener"

cat > "$UNIT_DIR/ssreceipts-printer.service" <<EOF
[Unit]
Description=Super Simple Receipts virtual printer listener
After=network.target

[Service]
ExecStart=/usr/bin/python3 $LISTENER
Restart=always
RestartSec=2
Environment=SSRECEIPTS_SPOOL=$SPOOL
Environment=SSRECEIPTS_PRINT_PORT=$PORT
Environment=SSRECEIPTS_PRINT_HOST=127.0.0.1

[Install]
WantedBy=default.target
EOF

systemctl --user daemon-reload
systemctl --user enable --now ssreceipts-printer.service

# Wait for the port to come up
for _ in 1 2 3 4 5 6 7 8; do
  if ss -tln | grep -q ":$PORT"; then
    break
  fi
  sleep 0.25
done

if lpstat -p "$PRINTER_NAME" >/dev/null 2>&1; then
  echo "Updating existing printer $PRINTER_NAME"
else
  echo "Creating printer $PRINTER_NAME"
fi

PPD="/usr/share/ppd/cupsfilters/Generic-PDF_Printer-PDF.ppd"
if [ -f "$PPD" ]; then
  lpadmin -p "$PRINTER_NAME" -P "$PPD" -v "socket://127.0.0.1:$PORT" -D "Super Simple Receipts" -L "Inbox" -E \
    -o printer-error-policy=retry-job -o printer-is-shared=false -o PageSize=A4
else
  lpadmin -p "$PRINTER_NAME" -v "socket://127.0.0.1:$PORT" -D "Super Simple Receipts" -L "Inbox" -E \
    -o printer-error-policy=retry-job -o printer-is-shared=false
fi

cupsenable "$PRINTER_NAME" 2>/dev/null || true
cupsaccept "$PRINTER_NAME" 2>/dev/null || true

echo
echo "Installed printer '$PRINTER_NAME'."
echo "Print to it from any app. PDFs land in:"
echo "  $SPOOL"
echo "and appear in Super Simple Receipts when the app is running."
echo
systemctl --user --no-pager --full status ssreceipts-printer.service | head -20
lpstat -p "$PRINTER_NAME" -v
