# Super Simple Receipts

ASP.NET Core API and React UI for reviewing purchase invoices before they are posted to KashFlow. The API listens on port 5270 (`http://0.0.0.0:5270` with the `http` launch profile).

```bash
dotnet run --project SuperSimpleReceipts.Api --launch-profile http
```

## MCP endpoint

The API hosts a [Model Context Protocol](https://modelcontextprotocol.io) server on Streamable HTTP at `/mcp`, using `ModelContextProtocol.AspNetCore`. A client on the same machine connects to `http://localhost:5270/mcp`. The endpoint is stateless: each request is a POST, and the server does not keep an MCP session.

The tools call the same inbox and ingest services as the HTTP API. They queue or remove inbox rows only. They do not post invoices to KashFlow. Review and posting stay in the UI (`POST /api/receipts/confirm`).

### `list_inbox`

Same queue as `GET /api/receipts/inbox`, without the PDF bytes.

```json
{
  "count": 1,
  "items": [
    {
      "id": "…",
      "filename": "invoice.pdf",
      "date_added": "2026-11-24T17:21:00Z",
      "model_used": "gemini-3-flash-preview",
      "has_extraction": true,
      "instructions": "Enter as -£118.30 in GBP, same supplier and nominal as the original Cursor Pro receipt."
    }
  ]
}
```

`has_extraction` is true when the row has stored extraction JSON. `instructions` is the submitter's note, or `null` when they did not send one. The review UI shows that note in the header of the receipt form, in the space that used to hold the KashFlow logo, and hides it when it is empty. The note is not included in the KashFlow receipt.

### `submit_purchase_invoice`

Same ingest path as `POST /api/receipts/analyze`.

| Parameter | Required | Description |
| --- | --- | --- |
| `filename` | yes | Original PDF file name. |
| `pdf_base64` | yes | Base64-encoded PDF bytes. |
| `force_reprocess` | no | Default `false`. When `true`, extraction runs again if the file is already in the inbox. |
| `instructions` | no | Free-text note stored on the inbox row and shown in the review UI. Omit the field to leave an existing note unchanged. A blank string clears it. Not sent to KashFlow. |

`POST /api/receipts/analyze` accepts the same optional `instructions` string. Callers that omit it behave as before.

A newly queued or already-inbox file returns:

```json
{
  "status": "queued",
  "inbox_id": "…",
  "filename": "invoice.pdf",
  "extracted": true,
  "message": "Queued in the inbox for review."
}
```

`extracted` is true when extraction finished without an error. A file that is already in the processed history is not added to the inbox again (the same rule as analyze). That call returns the same fields with `status` set to `already_processed` and `inbox_id` null.

### `remove_inbox_item`

Same deletion as `DELETE /api/receipts/inbox/{id}`: the row is removed from `inbox_items` and nothing in KashFlow is touched. `remove_inbox` is the same operation, kept so existing callers of that name still work.

| Parameter | Required | Description |
| --- | --- | --- |
| `id` | yes | Inbox item id from `list_inbox` or `submit_purchase_invoice`. |

```json
{
  "status": "removed",
  "id": "…",
  "filename": "invoice.pdf"
}
```

An unknown id is a tool error: `Inbox item '{id}' was not found.` The HTTP delete endpoint still returns `{ "status": "success" }` when the id is missing; only the MCP tool reports not-found.

## Outgoing webhook

When a reviewer approves an inbox item and KashFlow accepts the receipt (`POST /api/receipts/confirm` returns success), the API queues a JSON POST to the configured webhook. The confirm call does not wait for that POST. A webhook failure is logged and retried, and it does not change the confirm response.

Deleting an inbox item (`DELETE /api/receipts/inbox/{id}`, `remove_inbox`, or `remove_inbox_item`) queues `purchase_invoice.removed`. That delete still does not call KashFlow.

If the effective URL is empty, the API does not send anything.

### Configuration

`Webhook:Url` and `Webhook:Secret` in appsettings, or the environment variables `WEBHOOK__URL` and `WEBHOOK__SECRET` (including in `.env`). A URL and secret saved with `set_webhook` are stored in the `app_config` table and override those values until `clear_webhook`.

The secret is sent only as the `Authorization` header and as the HMAC key. `get_webhook` reports whether a secret is set and does not return it. The API does not log the secret.

### Request

`Content-Type: application/json`

`Authorization: Bearer <secret>`

`X-Hub-Signature-256: sha256=<lowercase hex HMAC-SHA256 of the raw body, keyed with the secret>`

The signature covers the exact bytes of the body. Delivery tries three times (immediately, then after 250ms, then after 1s) and logs the host, event name, and HTTP status.

`kashflow_receipt_number` is the integer KashFlow's InsertReceipt2 call returns. This API also stores that integer as `processed_invoices.kashflow_receipt_id`. `kashflow_receipt_id` in the payload is null because the insert call does not return `ReceiptDBId`. Other unknown fields are null.

```json
{
  "event": "purchase_invoice.accepted",
  "inbox_id": "3f1c0c2e-6b4a-4f0e-9c1a-8a0e5d2b7c41",
  "filename": "cursor-pro-credit.pdf",
  "kashflow_receipt_number": 4821,
  "kashflow_receipt_id": null,
  "supplier_code": "CURSOR",
  "supplier_name": "Cursor",
  "invoice_date": "2026-11-24",
  "invoice_reference": "INV-1042",
  "net": 98.58,
  "vat": 19.72,
  "gross": 118.30,
  "currency": "GBP",
  "instructions": "Enter as -£118.30 in GBP, same supplier and nominal as the original Cursor Pro receipt.",
  "accepted_at": "2026-11-26T01:03:00.000Z"
}
```

`purchase_invoice.removed` uses the same fields. Amounts and supplier name come from the stored extraction when it has them. `accepted_at` is null and `removed_at` is the UTC time of the delete. `instructions` is the reviewer note from the inbox row.

### MCP tools

These are on the same `/mcp` endpoint.

| Tool | Description |
| --- | --- |
| `set_webhook(url, secret)` | Save an absolute `http` or `https` URL and the secret. Both are required. An empty secret clears the secret while still overriding configuration. |
| `get_webhook()` | `{ "url", "secret_set", "source" }`. `source` is `stored`, `appsettings`, or `none`. |
| `clear_webhook()` | Delete the saved URL and secret so configuration applies again. |
| `test_webhook()` | POST one `webhook.test` event, signed the same way, and return `{ "event": "webhook.test", "http_status": 204 }`. One attempt, no retry. |

`webhook.test` body:

```json
{ "event": "webhook.test", "sent_at": "2026-11-26T01:03:00.000Z" }
```

## Foreign-currency receipts

KashFlow stores purchase-receipt line amounts in GBP. This API still sends line net and VAT in the **document currency**. For a non-GBP receipt it sets `ExchangeRate` to **foreign currency units per £1** (USD 1.3123 means £1 = $1.3123, and £ = foreign ÷ rate). The KashFlow library (`InsertReceipt2Async`) divides the lines. GBP receipts are sent with rate 1.

The rate comes from the invoice when extraction or the reviewer supplied one (`exchange_rate` on the confirm payload). A value of 1 is the old "rate not printed" placeholder and is ignored. A value below 1 for a currency that is normally weaker than sterling (USD, EUR, and the same set the library uses) is read as £ per 1 foreign unit and inverted. When the invoice has no usable rate, the API looks up the European Central Bank reference rate for the invoice date and fails the post if that lookup fails. It does not invent a rate, and it does not call KashFlow until a rate is in hand.

ECB rates are read from Frankfurter (`GET {BaseUrl}/v2/rate/GBP/{currency}?date=yyyy-MM-dd&providers={Provider}`).

| Setting | Environment variable | Default |
| --- | --- | --- |
| `ExchangeRates:BaseUrl` | `ExchangeRates__BaseUrl` | `https://api.frankfurter.dev` |
| `ExchangeRates:Provider` | `ExchangeRates__Provider` | `ECB` |

ECB does not publish on weekends or TARGET holidays. Frankfurter returns the previous business day's rate, and that rate is used when it is on or before the invoice date and no more than 7 days earlier. An empty URL or provider, an unknown currency, or a rate outside that window rejects the post.

The review form shows the rate for a non-GBP invoice. Leave it blank to use the ECB rate. The KashFlow library is a sibling project reference, not a NuGet package or a git submodule. Clone [KashflowConnector](https://github.com/logicethos/KashflowConnector) next to this repository (`../../KashflowConnector/src/KashflowDLL/KashflowDLL.csproj`). That checkout has to include [pull request 13](https://github.com/logicethos/KashflowConnector/pull/13) (branch `cursor/foreign-receipt-gbp-lines-1814`, or `main` after it merges). Pass `/p:KashFlowProject=` if the clone lives elsewhere. The older `../../KashFlowDLL/src/KashFlow/KashFlow.csproj` path is still accepted when it is the only checkout.

Build and deploy this API against that library in one step. Merging pull request 13 without this change makes a foreign post fail (the library rejects a missing rate). Building this change against the library from before that pull request does not convert the lines, so the foreign amount would still be booked as sterling. The KashFlow MCP server is a separate deploy of the same library and does not post these receipts.

## Updating an existing database

Startup adds `inbox_items.instructions` with `ALTER TABLE` when that column is missing, and creates `app_config` when that table is missing. It does not delete or rebuild `kashflow_learning.db`. Restart the API after updating the code. The UI is the React build in `SuperSimpleReceipts.Api/wwwroot`; rebuild `frontend` into that folder when serving the app from the API. A webhook URL saved with `set_webhook` is read on each delivery, so changing it does not require a restart.

## Desktop app

The Avalonia app is `SSReceipts.Desktop` (assembly name `SSReceipts`). It targets .NET 11. The existing API and tests stay on .NET 10.

```bash
dotnet run --project SSReceipts.Desktop
```

Sign in with a Cursor user or service-account API key (Dashboard → API Keys). Team Admin keys are not supported. The key is stored in the OS credential store. `CURSOR_API_KEY` is also read and is not copied into that store.

The assistant talks to Cursor through the pinned SDK bridge (`cursor-sdk-bridge` 1.5.2). Fetch the binaries with `SSReceipts.Desktop/publish/fetch-bridge.sh`. A blank model id uses Cursor Auto: the catalog entry whose id is `default` or `auto`, or whose display name is Auto. If Auto is not in the catalog, the first listed model is used. Set a model id in Sign in, or `SSRECEIPTS_MODEL`, to override that.

`SSRECEIPTS_AGENT_TRANSPORT=http` and `SSRECEIPTS_AGENT_URL` select the alternate Agent SDK HTTP client instead of the bridge. Without a key, or without the bridge binary, the Assistant tab uses the stub client.

The 57 anonymised reconciliation defaults are seeded from `SSReceipts.Core/Data/Seed/ssreceipts-rules-defaults.json`. Customer overlays are not shipped. Import one with:

```bash
dotnet run --project SSReceipts.Desktop -- --import-overlay path/to/overlay.json --customer local
```

`extend` merges parameters and the overlay wins. `data` fills a default parameter whose value is `customer_overlay`. Files named `ssreceipts-rules-overlay-*.json` are gitignored.

Settings has Reconciliation rules. The dialog edits the merged book (defaults plus the customer overlay). Save appends a new customer version and does not change shipped defaults. Import and export use the rules JSON format. Export a customer overlay as `ssreceipts-rules-overlay-*.json` so it stays gitignored. The Assistant can list and read rules. Add, edit, disable, and delete are proposals: the chat shows a before/after card, and Approve writes a customer version marked as coming from the assistant. Reject writes nothing.

The main window keeps Assistant and Receipts, and adds To Reconcile plus one tab per connected bank feed. Those tabs sit in a compact strip under the title bar: 12.5px type, 28px high, with a thin indigo underline on the selected tab. Feeds are `IBankFeed` rows in the local SQLite database. With no live feed configured, the app seeds sample Starling and Revolut Business tabs. Each feed is a sortable, searchable grid (date, payee, description, amount, currency, status, linked receipt) with a column chooser and a status bar for last sync, unmatched count, and balance. `+ Add feed` stores another sample feed. To Reconcile lists bank lines with no purchase invoice beside invoices with no payment. TransactionMatcher suggestions have Approve and Reject. Approve writes the link in SQLite only. It does not call KashFlow. Reject hides the suggestion for the session and writes nothing.

Publish self-contained builds with `SSReceipts.Desktop/publish/publish-all.sh` (or `publish-all.ps1` on Windows). The database file is created on first run under `%APPDATA%\SSReceipts` (Windows), `~/Library/Application Support/SSReceipts` (macOS), or `$XDG_DATA_HOME/SSReceipts` / `~/.local/share/SSReceipts` (Linux). It is not inside the executable. macOS output is wrapped as `SSReceipts.app`.

