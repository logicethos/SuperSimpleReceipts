using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SSReceipts.Core.Data.Migrations;

/// <summary>
/// Append-only customer rule history. Existing overlay rows are copied in as version 1.
/// The default_rules table is not touched.
/// </summary>
[DbContext(typeof(SsReceiptsDbContext))]
[Migration("20261128230000_CustomerRuleVersions")]
public sealed class CustomerRuleVersions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "customer_rule_versions",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                customer_id = table.Column<string>(type: "TEXT", nullable: false),
                rule_key = table.Column<string>(type: "TEXT", nullable: false),
                version = table.Column<int>(type: "INTEGER", nullable: false),
                category = table.Column<string>(type: "TEXT", nullable: false),
                definition_json = table.Column<string>(type: "TEXT", nullable: true),
                disabled = table.Column<bool>(type: "INTEGER", nullable: false),
                deleted = table.Column<bool>(type: "INTEGER", nullable: false),
                source = table.Column<string>(type: "TEXT", nullable: false),
                overlay_mode = table.Column<string>(type: "TEXT", nullable: true),
                note = table.Column<string>(type: "TEXT", nullable: true),
                created_at = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_rule_versions", column => column.id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_customer_rule_versions_customer_id_rule_key_version",
            table: "customer_rule_versions",
            columns: new[] { "customer_id", "rule_key", "version" },
            unique: true);

        migrationBuilder.Sql("""
            INSERT INTO customer_rule_versions (customer_id, rule_key, version, category, definition_json, disabled, deleted, source, overlay_mode, note, created_at)
            SELECT customer_id, rule_key, 1, category, definition_json, disabled, 0, source, overlay_mode, note, updated_at
            FROM customer_rules;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "customer_rule_versions");
    }
}
