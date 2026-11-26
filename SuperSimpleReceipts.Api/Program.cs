using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Middleware;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;

var builder = WebApplication.CreateBuilder(args);

// Load .env into configuration if exists (local only; ignored in cloud)
DotNetEnv.Env.Load();
builder.Configuration.AddEnvironmentVariables();

builder.Services.AddControllers().AddNewtonsoftJson();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpClient("cursor-identity", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton<CursorIdentityService>();

// Dual DB: Postgres when DATABASE_URL / ConnectionStrings:Default is set; else local SQLite (preserved fallback).
var postgres = FirstNonEmpty(
    builder.Configuration.GetConnectionString("Default"),
    builder.Configuration["DATABASE_URL"],
    Environment.GetEnvironmentVariable("DATABASE_URL"),
    Environment.GetEnvironmentVariable("POSTGRES_URL"));

var sqlitePath = Path.GetFullPath(
    builder.Configuration["SQLITE_PATH"]
    ?? Environment.GetEnvironmentVariable("SQLITE_PATH")
    ?? Path.Combine(Directory.GetCurrentDirectory(), "kashflow_learning.db"));

if (!string.IsNullOrWhiteSpace(postgres))
{
    var cs = NormalizePostgresConnectionString(postgres);
    Console.WriteLine("🗄️ DB: Using PostgreSQL");
    builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(cs));
}
else
{
    Console.WriteLine($"🗄️ DB: Using local SQLite at {sqlitePath} (fallback / primary local store)");
    builder.Services.AddDbContext<AppDbContext>(options =>
        options.UseSqlite($"Data Source={sqlitePath}"));
}

builder.Services.AddScoped<KashFlowClient>(sp =>
    new KashFlowClient(
        builder.Configuration["KASHFLOW_USERNAME"] ?? "",
        builder.Configuration["KASHFLOW_PASSWORD"] ?? ""
    ));
builder.Services.AddScoped<AiProcessor>();
builder.Services.AddScoped<GoogleDriveService>();
builder.Services.AddScoped<ReceiptIngestService>();

// Printer spool is local-only. Off in cloud (Postgres) unless ENABLE_PRINT_SPOOL=true.
var printSpoolSetting = builder.Configuration["ENABLE_PRINT_SPOOL"]
    ?? Environment.GetEnvironmentVariable("ENABLE_PRINT_SPOOL");
var enablePrintSpool = printSpoolSetting switch
{
    not null when printSpoolSetting.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
    not null when printSpoolSetting.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
    _ => string.IsNullOrWhiteSpace(postgres), // local SQLite default ON; Postgres default OFF
};
if (enablePrintSpool)
{
    builder.Services.AddHostedService<PrintSpoolWatcher>();
    Console.WriteLine("🖨️ Print spool watcher enabled");
}
else
{
    Console.WriteLine("🖨️ Print spool watcher disabled (cloud / ENABLE_PRINT_SPOOL=false)");
}

builder.Services.AddCors(options =>
{
    // Same-origin SPA + Cursor Apps gate; no wildcard origins.
    options.AddPolicy("AllowAll",
        policy => policy
            .SetIsOriginAllowed(origin =>
            {
                if (string.IsNullOrEmpty(origin)) return false;
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
                if (uri.Host is "localhost" or "127.0.0.1") return true;
                return uri.Host.EndsWith(".cursor.app", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".cursor.com", StringComparison.OrdinalIgnoreCase);
            })
            .AllowAnyMethod()
            .AllowAnyHeader());
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
    db.Database.EnsureCreated();

    if (string.IsNullOrWhiteSpace(postgres))
    {
        ApplySqliteColumnPatches(db);
    }

    await LearningDbSeedImporter.ImportIfNeededAsync(db, builder.Configuration, logger);

    if (!string.IsNullOrWhiteSpace(postgres))
    {
        await FixPostgresAiModelSequenceAsync(db, logger);
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowAll");
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseMiddleware<CursorIdentityMiddleware>();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapControllers();
app.MapFallbackToFile("index.html");

app.Run();

static string? FirstNonEmpty(params string?[] values)
    => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

static string NormalizePostgresConnectionString(string raw)
{
    // Cursor / Heroku-style: postgres://user:pass@host:5432/db
    if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
        || raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(raw);
        var userInfo = uri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(userInfo[0]);
        var pass = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "";
        var dbName = uri.AbsolutePath.Trim('/');
        return $"Host={uri.Host};Port={(uri.Port > 0 ? uri.Port : 5432)};Database={dbName};Username={user};Password={pass};SSL Mode=Prefer;Trust Server Certificate=true";
    }
    return raw;
}

static void ApplySqliteColumnPatches(AppDbContext db)
{
    try
    {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        void EnsureColumn(string table, string column, string sqlType)
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                Console.WriteLine($"🛠️ DB: Adding '{column}' column...");
                cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {sqlType};";
                cmd.ExecuteNonQuery();
            }
        }
        EnsureColumn("processed_invoices", "google_drive_file_id", "TEXT");
        EnsureColumn("processed_invoices", "invoice_date", "TEXT");
        EnsureColumn("processed_invoices", "supplier_name", "TEXT");
        conn.Close();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"⚠️ DB Migration Warning: {ex.Message}");
    }
}

static async Task FixPostgresAiModelSequenceAsync(AppDbContext db, ILogger logger)
{
    try
    {
        var max = await db.AiModels.MaxAsync(m => (int?)m.Id).ConfigureAwait(false) ?? 0;
        if (max <= 0) return;
        await db.Database.ExecuteSqlAsync(
            $"SELECT setval(pg_get_serial_sequence('ai_models', 'id'), {max})").ConfigureAwait(false);
        logger.LogInformation("Postgres: ai_models sequence set to {Max}", max);
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Postgres: could not adjust ai_models sequence");
    }
}
