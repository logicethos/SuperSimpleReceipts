using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Mcp;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using ModelContextProtocol.AspNetCore;
using System.IO;

var builder = WebApplication.CreateBuilder(args);

// Load .env into configuration if exists
DotNetEnv.Env.Load();
builder.Configuration.AddEnvironmentVariables();

// Add services to the container.
builder.Services.AddControllers().AddNewtonsoftJson();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// DB Context. Database:Path overrides the default file so tests can use a throwaway database.
var dbPath = builder.Configuration["Database:Path"];
if (string.IsNullOrWhiteSpace(dbPath))
    dbPath = Path.Combine(Directory.GetCurrentDirectory(), "kashflow_learning.db");
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// Custom Services
builder.Services.AddHttpClient(FrankfurterExchangeRateSource.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("SuperSimpleReceipts/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
});
builder.Services.AddScoped<IReceiptExchangeRateSource>(sp =>
    new FrankfurterExchangeRateSource(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(FrankfurterExchangeRateSource.HttpClientName),
        builder.Configuration["ExchangeRates:BaseUrl"],
        builder.Configuration["ExchangeRates:Provider"]));
builder.Services.AddScoped<KashFlowClient>(sp =>
    new KashFlowClient(
        builder.Configuration["KASHFLOW_USERNAME"] ?? "",
        builder.Configuration["KASHFLOW_PASSWORD"] ?? "",
        sp.GetRequiredService<IReceiptExchangeRateSource>()
    ));
builder.Services.AddScoped<AiProcessor>();
builder.Services.AddScoped<GoogleDriveService>();
builder.Services.AddScoped<ReceiptIngestService>();
builder.Services.AddScoped<InboxService>();
builder.Services.AddHostedService<PrintSpoolWatcher>();

builder.Services.AddHttpClient(WebhookHttpTransport.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<WebhookSettingsStore>();
builder.Services.AddSingleton<IWebhookTransport, WebhookHttpTransport>();
builder.Services.AddSingleton<PurchaseInvoiceWebhook>();
builder.Services.AddSingleton<IPurchaseInvoiceWebhook>(sp => sp.GetRequiredService<PurchaseInvoiceWebhook>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<PurchaseInvoiceWebhook>());

builder.Services.AddMcpServer()
    .WithHttpTransport(options =>
    {
        // Stateless Streamable HTTP: each POST to /mcp is its own request.
        options.SessionMode = HttpServerSessionMode.Stateless;
    })
    .WithTools<ReceiptMcpTools>(ReceiptMcpTools.SerializerOptions)
    .WithTools<WebhookMcpTools>(ReceiptMcpTools.SerializerOptions);

// CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll",
        builder => builder.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
});

var app = builder.Build();

// Auto-initialize Database
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    // 🛡️ MANUAL SCHEMA UPDATES (To follow GEMINI.md mandate: Never Reset Database)
    try {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        using (var cmd = conn.CreateCommand()) {
            // Check for google_drive_file_id
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('processed_invoices') WHERE name='google_drive_file_id';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) {
                Console.WriteLine("🛠️ DB: Adding 'google_drive_file_id' column...");
                cmd.CommandText = "ALTER TABLE processed_invoices ADD COLUMN google_drive_file_id TEXT;";
                cmd.ExecuteNonQuery();
            }

            // Check for invoice_date
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('processed_invoices') WHERE name='invoice_date';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) {
                Console.WriteLine("🛠️ DB: Adding 'invoice_date' column...");
                cmd.CommandText = "ALTER TABLE processed_invoices ADD COLUMN invoice_date TEXT;";
                cmd.ExecuteNonQuery();
            }

            // Check for supplier_name
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('processed_invoices') WHERE name='supplier_name';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) {
                Console.WriteLine("🛠️ DB: Adding 'supplier_name' column...");
                cmd.CommandText = "ALTER TABLE processed_invoices ADD COLUMN supplier_name TEXT;";
                cmd.ExecuteNonQuery();
            }

            // Optional submitter instructions on inbox rows. New databases get the column from the model.
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('inbox_items') WHERE name='instructions';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) {
                Console.WriteLine("🛠️ DB: Adding 'instructions' column...");
                cmd.CommandText = "ALTER TABLE inbox_items ADD COLUMN instructions TEXT;";
                cmd.ExecuteNonQuery();
            }

            // Webhook URL and secret saved by set_webhook. New databases already have app_config.
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='app_config';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) {
                Console.WriteLine("🛠️ DB: Creating 'app_config' table...");
                cmd.CommandText = "CREATE TABLE app_config (key TEXT NOT NULL CONSTRAINT PK_app_config PRIMARY KEY, value TEXT);";
                cmd.ExecuteNonQuery();
            }
        }
        conn.Close();
    } catch (Exception ex) {
        Console.WriteLine($"⚠️ DB Migration Warning: {ex.Message}");
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowAll");
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthorization();
app.MapControllers();
app.MapMcp("/mcp");
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program { }
