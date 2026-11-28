using Microsoft.EntityFrameworkCore;

namespace SSReceipts.Core.Data;

public sealed class SsReceiptsDbContext : DbContext
{
    public SsReceiptsDbContext(DbContextOptions<SsReceiptsDbContext> options) : base(options)
    {
    }

    public DbSet<DefaultRuleRow> DefaultRules => Set<DefaultRuleRow>();
    public DbSet<CustomerRuleRow> CustomerRules => Set<CustomerRuleRow>();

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
    }
}
