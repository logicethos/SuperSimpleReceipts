using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.IO;

var builder = WebApplication.CreateBuilder(args);

// Load .env into configuration if exists
DotNetEnv.Env.Load();
builder.Configuration.AddEnvironmentVariables();

// Add services to the container.
builder.Services.AddControllers().AddNewtonsoftJson();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// DB Context
var dbPath = Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "kashflow_learning.db");
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// Custom Services
builder.Services.AddScoped<KashFlowClient>(sp => 
    new KashFlowClient(
        builder.Configuration["KASHFLOW_USERNAME"],
        builder.Configuration["KASHFLOW_PASSWORD"]
    ));
builder.Services.AddScoped<AiProcessor>();

// CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll",
        builder => builder.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
});

var app = builder.Build();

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
app.MapFallbackToFile("index.html");

app.Run();
