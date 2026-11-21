using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services;

/// <summary>
/// One-shot import of a JSON dump produced from the local SQLite learning DB.
/// Upserts by primary key so re-running is safe. Never deletes local SQLite.
/// </summary>
public static class LearningDbSeedImporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static async Task ImportIfNeededAsync(AppDbContext db, IConfiguration config, ILogger logger)
    {
        var force = string.Equals(config["SEED_IMPORT_FORCE"], "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("SEED_IMPORT_FORCE"), "true", StringComparison.OrdinalIgnoreCase);

        var path = config["SEED_IMPORT_PATH"]
            ?? Environment.GetEnvironmentVariable("SEED_IMPORT_PATH")
            ?? FindDefaultSeedPath();

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            logger.LogInformation("Seed import: no seed file at {Path}; skipping.", path ?? "(null)");
            return;
        }

        var existing = await db.ProcessedInvoices.CountAsync().ConfigureAwait(false)
            + await db.SupplierAliases.CountAsync().ConfigureAwait(false)
            + await db.SupplierDefaults.CountAsync().ConfigureAwait(false)
            + await db.PromptConfigs.CountAsync().ConfigureAwait(false)
            + await db.AiModels.CountAsync().ConfigureAwait(false)
            + await db.AppConfigs.CountAsync().ConfigureAwait(false)
            + await db.InboxItems.CountAsync().ConfigureAwait(false);

        if (existing > 0 && !force)
        {
            logger.LogInformation("Seed import: database already has {Count} rows; set SEED_IMPORT_FORCE=true to re-import.", existing);
            return;
        }

        logger.LogInformation("Seed import: loading {Path}...", path);
        await using var stream = File.OpenRead(path);
        var payload = await JsonSerializer.DeserializeAsync<SeedPayload>(stream, JsonOptions).ConfigureAwait(false);
        if (payload?.Tables == null)
        {
            logger.LogWarning("Seed import: empty or invalid payload.");
            return;
        }

        var imported = 0;
        imported += await UpsertAsync(db, payload.Tables, "ai_models", MapAiModel, async (e) =>
        {
            var existingRow = await db.AiModels.FindAsync(e.Id).ConfigureAwait(false);
            if (existingRow == null)
            {
                db.AiModels.Add(e);
                // Keep exported identity values (Postgres/SQLite).
                db.Entry(e).Property(x => x.Id).IsTemporary = false;
            }
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        imported += await UpsertAsync(db, payload.Tables, "app_config", MapAppConfig, async (e) =>
        {
            var existingRow = await db.AppConfigs.FindAsync(e.Key).ConfigureAwait(false);
            if (existingRow == null) db.AppConfigs.Add(e);
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        imported += await UpsertAsync(db, payload.Tables, "prompt_configs", MapPrompt, async (e) =>
        {
            var existingRow = await db.PromptConfigs.FindAsync(e.FieldKey).ConfigureAwait(false);
            if (existingRow == null) db.PromptConfigs.Add(e);
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        imported += await UpsertAsync(db, payload.Tables, "supplier_aliases", MapAlias, async (e) =>
        {
            var existingRow = await db.SupplierAliases.FindAsync(e.AliasName).ConfigureAwait(false);
            if (existingRow == null) db.SupplierAliases.Add(e);
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        imported += await UpsertAsync(db, payload.Tables, "supplier_defaults", MapDefault, async (e) =>
        {
            var existingRow = await db.SupplierDefaults.FindAsync(e.SupplierId).ConfigureAwait(false);
            if (existingRow == null) db.SupplierDefaults.Add(e);
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        imported += await UpsertAsync(db, payload.Tables, "processed_invoices", MapInvoice, async (e) =>
        {
            var existingRow = await db.ProcessedInvoices.FindAsync(e.FileHash).ConfigureAwait(false);
            if (existingRow == null) db.ProcessedInvoices.Add(e);
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        imported += await UpsertAsync(db, payload.Tables, "inbox_items", MapInbox, async (e) =>
        {
            var existingRow = await db.InboxItems.FindAsync(e.Id).ConfigureAwait(false);
            if (existingRow == null) db.InboxItems.Add(e);
            else db.Entry(existingRow).CurrentValues.SetValues(e);
        }).ConfigureAwait(false);

        await db.SaveChangesAsync().ConfigureAwait(false);
        logger.LogInformation("Seed import: upserted {Count} rows from {Source}.", imported, payload.Source ?? path);
    }

    private static string? FindDefaultSeedPath()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "data", "seed-from-local.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "data", "seed-from-local.json"),
            Path.Combine(AppContext.BaseDirectory, "data", "seed-from-local.json"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "data", "seed-from-local.json"),
        };
        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }

    private static async Task<int> UpsertAsync<T>(
        AppDbContext db,
        Dictionary<string, List<JsonElement>> tables,
        string tableName,
        Func<JsonElement, T?> map,
        Func<T, Task> upsert) where T : class
    {
        if (!tables.TryGetValue(tableName, out var rows) || rows.Count == 0) return 0;
        var count = 0;
        foreach (var row in rows)
        {
            var entity = map(row);
            if (entity == null) continue;
            await upsert(entity).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    private static AiModelConfig? MapAiModel(JsonElement e) => new()
    {
        Id = GetInt(e, "id"),
        ProviderName = GetString(e, "provider_name") ?? "",
        HostUrl = GetString(e, "host_url") ?? "",
        ApiKey = GetString(e, "api_key") ?? "",
        ModelName = GetString(e, "model_name") ?? "",
        IsDefault = GetBool(e, "is_default"),
        UseReasoning = GetBool(e, "use_reasoning"),
    };

    private static AppConfig? MapAppConfig(JsonElement e)
    {
        var key = GetString(e, "key");
        if (string.IsNullOrEmpty(key)) return null;
        return new AppConfig { Key = key, Value = GetString(e, "value") };
    }

    private static PromptConfig? MapPrompt(JsonElement e)
    {
        var key = GetString(e, "field_key");
        if (string.IsNullOrEmpty(key)) return null;
        return new PromptConfig
        {
            FieldKey = key,
            FieldLabel = GetString(e, "field_label"),
            Prompt = GetString(e, "prompt"),
            UpdatedAt = GetDate(e, "updated_at") ?? DateTime.UtcNow,
        };
    }

    private static SupplierAlias? MapAlias(JsonElement e)
    {
        var name = GetString(e, "alias_name");
        if (string.IsNullOrEmpty(name)) return null;
        return new SupplierAlias { AliasName = name, SupplierId = GetInt(e, "supplier_id") };
    }

    private static SupplierDefault? MapDefault(JsonElement e) => new()
    {
        SupplierId = GetInt(e, "supplier_id"),
        DefaultNominalId = GetInt(e, "default_nominal_id"),
        DefaultDescription = GetString(e, "default_description"),
        UsageCount = GetInt(e, "usage_count", 1),
    };

    private static ProcessedInvoice? MapInvoice(JsonElement e)
    {
        var hash = GetString(e, "file_hash");
        if (string.IsNullOrEmpty(hash)) return null;
        return new ProcessedInvoice
        {
            FileHash = hash,
            Filename = GetString(e, "filename"),
            KashflowReceiptId = GetInt(e, "kashflow_receipt_id"),
            ExtractedData = GetString(e, "extracted_data"),
            ExtractedModel = GetString(e, "extracted_model"),
            GoogleDriveFileId = GetString(e, "google_drive_file_id"),
            InvoiceDate = GetDate(e, "invoice_date"),
            SupplierName = GetString(e, "supplier_name"),
            ProcessedAt = GetDate(e, "processed_at") ?? DateTime.UtcNow,
        };
    }

    private static InboxItem? MapInbox(JsonElement e)
    {
        var id = GetString(e, "id");
        if (string.IsNullOrEmpty(id)) return null;
        return new InboxItem
        {
            Id = id,
            Filename = GetString(e, "filename"),
            Data = GetString(e, "data"),
            MimeType = GetString(e, "mime_type"),
            FileHash = GetString(e, "file_hash"),
            ExtractedData = GetString(e, "extracted_data"),
            ExtractedModel = GetString(e, "extracted_model"),
            DateAdded = GetDate(e, "date_added") ?? DateTime.UtcNow,
        };
    }

    private static string? GetString(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return null;
        return p.ValueKind == JsonValueKind.String ? p.GetString() : p.ToString();
    }

    private static int GetInt(JsonElement e, string name, int fallback = 0)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return fallback;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n)) return n;
        return int.TryParse(p.ToString(), out var parsed) ? parsed : fallback;
    }

    private static bool GetBool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return false;
        if (p.ValueKind is JsonValueKind.True or JsonValueKind.False) return p.GetBoolean();
        if (p.ValueKind == JsonValueKind.Number) return p.GetInt32() != 0;
        return bool.TryParse(p.ToString(), out var b) && b
            || p.ToString() == "1";
    }

    private static DateTime? GetDate(JsonElement e, string name)
    {
        var s = GetString(e, name);
        if (string.IsNullOrWhiteSpace(s)) return null;
        return DateTime.TryParse(s, out var dt) ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;
    }

    private sealed class SeedPayload
    {
        public string? ExportedAt { get; set; }
        public string? Source { get; set; }
        public Dictionary<string, List<JsonElement>>? Tables { get; set; }
    }
}
