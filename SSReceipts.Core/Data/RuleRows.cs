namespace SSReceipts.Core.Data;

/// <summary>
/// Shipped default rule. The app may update this row when a newer embedded version is installed.
/// Runtime code does not write it.
/// </summary>
public sealed class DefaultRuleRow
{
    public string RuleKey { get; set; } = "";
    public string Category { get; set; } = "";
    public string DefinitionJson { get; set; } = "";
    public int Version { get; set; }
    public DateTimeOffset SeededAt { get; set; }
}

/// <summary>
/// Per-customer overlay. Survives app upgrades because the seeder never touches this table.
/// </summary>
public sealed class CustomerRuleRow
{
    public string CustomerId { get; set; } = "";
    public string RuleKey { get; set; } = "";
    public string Category { get; set; } = "";
    public string? DefinitionJson { get; set; }
    public bool Disabled { get; set; }
    public string Source { get; set; } = "";
    public string? OverlayMode { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// One saved customer-layer revision. Rows are insert-only. A later edit adds a higher version.
/// </summary>
public sealed class CustomerRuleVersionRow
{
    public long Id { get; set; }
    public string CustomerId { get; set; } = "";
    public string RuleKey { get; set; } = "";
    public int Version { get; set; }
    public string Category { get; set; } = "";
    public string? DefinitionJson { get; set; }
    public bool Disabled { get; set; }
    public bool Deleted { get; set; }
    public string Source { get; set; } = "";
    public string? OverlayMode { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
