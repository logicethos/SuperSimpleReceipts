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

## Updating an existing database

Startup adds `inbox_items.instructions` with `ALTER TABLE` when that column is missing. It does not delete or rebuild `kashflow_learning.db`. Restart the API after updating the code. The UI is the React build in `SuperSimpleReceipts.Api/wwwroot`; rebuild `frontend` into that folder when serving the app from the API.
