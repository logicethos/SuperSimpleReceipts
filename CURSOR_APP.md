# SSReceipts as a Cursor App

## Goals

- Host the web app (inbox → KashFlow) on Cursor Apps.
- Keep the local SQLite file (`SuperSimpleReceipts.Api/kashflow_learning.db`) as the fallback store — never delete or reset it.
- On first cloud boot, import `data/seed-from-local.json` into the provisioned Postgres database.

## Local (fallback)

- No `DATABASE_URL` → SQLite at `kashflow_learning.db`.
- Printer spool watcher stays enabled unless `ENABLE_PRINT_SPOOL=false`.

## Cloud / Cursor App

- `cursor-app.json` declares `{ "database": "postgres" }` so the platform sets `DATABASE_URL`.
- `ENABLE_PRINT_SPOOL=false` (Dockerfile default).
- Secrets (Apps secrets UI — never hardcode):
  - Required for KashFlow: `KASHFLOW_USERNAME`, `KASHFLOW_PASSWORD`
  - Google Drive: `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `GOOGLE_REFRESH_TOKEN`
  - Optional AI: `GEMINI_API_KEY`, `XAI_API_KEY`
- Seed: `data/seed-from-local.json` is copied into the image; import runs when the DB is empty. Force with `SEED_IMPORT_FORCE=true`.
- **Cloud seed redaction:** API keys and Google OAuth tokens are stripped from the seed so Cursor Apps security checks pass. Learning tables (suppliers, prompts, processed invoices, AI model *names*) stay. Overlay keys from secrets at runtime.

## Refresh the seed from local

```bash
python3 tools/export-learning-db.py
# Then re-redact secrets before committing for cloud:
python3 tools/redact-seed-secrets.py
```

Local SQLite is read-only for the export script.

## Deploy

Use a **cloud agent** (Apps are not created from local agents):

> Deploy this repo as a Cursor App. Use the Dockerfile. Provision Postgres. Do not enable the printer. On first boot import `data/seed-from-local.json`. Keep the app private. Ask for KashFlow and Google secrets via the Apps secrets UI.

## Security (publish)

- `/api/*` requires Cursor Apps identity on the published host.
- AI model APIs never return raw API keys (`apiKeySet` only).
- Outbound AI hosts are allowlisted (Google / xAI / OpenAI / Anthropic).
