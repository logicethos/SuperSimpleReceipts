using Microsoft.EntityFrameworkCore;

namespace SSReceipts.Core.Data;

public sealed class SsReceiptsDbContext : DbContext
{
    public SsReceiptsDbContext(DbContextOptions<SsReceiptsDbContext> options) : base(options)
    {
    }

    public DbSet<DefaultRuleRow> DefaultRules => Set<DefaultRuleRow>();
    public DbSet<CustomerRuleRow> CustomerRules => Set<CustomerRuleRow>();
    public DbSet<CustomerRuleVersionRow> CustomerRuleVersions => Set<CustomerRuleVersionRow>();
    public DbSet<BankFeedRow> BankFeeds => Set<BankFeedRow>();
    public DbSet<BankTransactionRow> BankTransactions => Set<BankTransactionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DefaultRuleRow>(entity =>
        {
            entity.ToTable("default_rules");
            entity.HasKey(row => row.RuleKey);
            entity.Property(row => row.RuleKey).HasColumnName("rule_key");
            entity.Property(row => row.Category).HasColumnName("category").IsRequired();
            entity.Property(row => row.DefinitionJson).HasColumnName("definition_json").IsRequired();
            entity.Property(row => row.Version).HasColumnName("version");
            entity.Property(row => row.SeededAt).HasColumnName("seeded_at");
        });

        modelBuilder.Entity<CustomerRuleRow>(entity =>
        {
            entity.ToTable("customer_rules");
            entity.HasKey(row => new { row.CustomerId, row.RuleKey });
            entity.Property(row => row.CustomerId).HasColumnName("customer_id");
            entity.Property(row => row.RuleKey).HasColumnName("rule_key");
            entity.Property(row => row.Category).HasColumnName("category").IsRequired();
            entity.Property(row => row.DefinitionJson).HasColumnName("definition_json");
            entity.Property(row => row.Disabled).HasColumnName("disabled");
            entity.Property(row => row.Source).HasColumnName("source").IsRequired();
            entity.Property(row => row.OverlayMode).HasColumnName("overlay_mode");
            entity.Property(row => row.Note).HasColumnName("note");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.UpdatedAt).HasColumnName("updated_at");
            entity.HasIndex(row => row.CustomerId);
        });

        modelBuilder.Entity<CustomerRuleVersionRow>(entity =>
        {
            entity.ToTable("customer_rule_versions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id").ValueGeneratedOnAdd();
            entity.Property(row => row.CustomerId).HasColumnName("customer_id");
            entity.Property(row => row.RuleKey).HasColumnName("rule_key");
            entity.Property(row => row.Version).HasColumnName("version");
            entity.Property(row => row.Category).HasColumnName("category");
            entity.Property(row => row.DefinitionJson).HasColumnName("definition_json");
            entity.Property(row => row.Disabled).HasColumnName("disabled");
            entity.Property(row => row.Deleted).HasColumnName("deleted");
            entity.Property(row => row.Source).HasColumnName("source");
            entity.Property(row => row.OverlayMode).HasColumnName("overlay_mode");
            entity.Property(row => row.Note).HasColumnName("note");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(row => new { row.CustomerId, row.RuleKey, row.Version }).IsUnique();
        });

        modelBuilder.Entity<BankFeedRow>(entity =>
        {
            entity.ToTable("bank_feeds");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.DisplayName).HasColumnName("display_name");
            entity.Property(row => row.Provider).HasColumnName("provider");
            entity.Property(row => row.Currency).HasColumnName("currency");
            entity.Property(row => row.Balance).HasColumnName("balance");
            entity.Property(row => row.LastSyncedAt).HasColumnName("last_synced_at");
        });

        modelBuilder.Entity<BankTransactionRow>(entity =>
        {
            entity.ToTable("bank_transactions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.FeedId).HasColumnName("feed_id");
            entity.Property(row => row.Date).HasColumnName("date");
            entity.Property(row => row.Payee).HasColumnName("payee");
            entity.Property(row => row.Description).HasColumnName("description");
            entity.Property(row => row.Amount).HasColumnName("amount");
            entity.Property(row => row.Currency).HasColumnName("currency");
            entity.Property(row => row.Status).HasColumnName("status");
            entity.Property(row => row.LinkedReceiptId).HasColumnName("linked_receipt_id");
            entity.HasIndex(row => row.FeedId);
        });
    }
}
