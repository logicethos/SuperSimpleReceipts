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
      "has_extraction": true
    }
  ]
}
```

`has_extraction` is true when the row has stored extraction JSON.

### `submit_purchase_invoice`

Same ingest path as `POST /api/receipts/analyze`.

| Parameter | Required | Description |
| --- | --- | --- |
| `filename` | yes | Original PDF file name. |
| `pdf_base64` | yes | Base64-encoded PDF bytes. |
| `force_reprocess` | no | Default `false`. When `true`, extraction runs again if the file is already in the inbox. |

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

Same deletion as `DELETE /api/receipts/inbox/{id}`: the row is removed from `inbox_items` and nothing in KashFlow is touched.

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
