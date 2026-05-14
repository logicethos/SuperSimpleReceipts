using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace SuperSimpleReceipts.Api.Models
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<ProcessedInvoice> ProcessedInvoices { get; set; }
        public DbSet<SupplierAlias> SupplierAliases { get; set; }
        public DbSet<SupplierDefault> SupplierDefaults { get; set; }
        public DbSet<AppConfig> AppConfigs { get; set; }
        public DbSet<InboxItem> InboxItems { get; set; }
        public DbSet<PromptConfig> PromptConfigs { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ProcessedInvoice>().HasKey(p => p.FileHash);
            modelBuilder.Entity<SupplierAlias>().HasKey(s => s.AliasName);
            modelBuilder.Entity<SupplierDefault>().HasKey(s => s.SupplierId);
            modelBuilder.Entity<AppConfig>().HasKey(a => a.Key);
            modelBuilder.Entity<InboxItem>().HasKey(i => i.Id);
            modelBuilder.Entity<PromptConfig>().HasKey(p => p.FieldKey);
        }
    }

    [Table("processed_invoices")]
    public class ProcessedInvoice
    {
        [Column("file_hash")]
        public string FileHash { get; set; } = string.Empty;
        
        [Column("filename")]
        public string? Filename { get; set; }
        
        [Column("kashflow_receipt_id")]
        public int KashflowReceiptId { get; set; }
        
        [Column("extracted_data")]
        public string? ExtractedData { get; set; }
        
        [Column("processed_at")]
        public DateTime ProcessedAt { get; set; } = DateTime.UtcNow;
    }

    [Table("supplier_aliases")]
    public class SupplierAlias
    {
        [Column("alias_name")]
        public string AliasName { get; set; } = string.Empty;
        
        [Column("supplier_id")]
        public int SupplierId { get; set; }
    }

    [Table("supplier_defaults")]
    public class SupplierDefault
    {
        [Column("supplier_id")]
        public int SupplierId { get; set; }
        
        [Column("default_nominal_id")]
        public int DefaultNominalId { get; set; }
        
        [Column("default_description")]
        public string? DefaultDescription { get; set; }
        
        [Column("usage_count")]
        public int UsageCount { get; set; } = 1;
    }

    [Table("app_config")]
    public class AppConfig
    {
        [Column("key")]
        public string Key { get; set; } = string.Empty;
        
        [Column("value")]
        public string? Value { get; set; }
    }

    [Table("inbox_items")]
    public class InboxItem
    {
        [Column("id")]
        public string Id { get; set; } = string.Empty;
        
        [Column("filename")]
        public string? Filename { get; set; }
        
        [Column("data")]
        public string? Data { get; set; } // Base64 PDF
        
        [Column("mime_type")]
        public string? MimeType { get; set; }
        
        [Column("file_hash")]
        public string? FileHash { get; set; }
        
        [Column("extracted_data")]
        public string? ExtractedData { get; set; }
        
        [Column("date_added")]
        public DateTime DateAdded { get; set; } = DateTime.UtcNow;
    }

    [Table("prompt_configs")]
    public class PromptConfig
    {
        [Column("field_key")]
        public string FieldKey { get; set; } = string.Empty;
        
        [Column("field_label")]
        public string? FieldLabel { get; set; }
        
        [Column("prompt")]
        public string? Prompt { get; set; }
        
        [Column("updated_at")]
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
