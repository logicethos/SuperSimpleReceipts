using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SSReceipts.Core.Data.Migrations;

/// <summary>
/// Creates the two rule tables. Default rows are not inserted here.
/// <see cref="DefaultRuleSeeder"/> upserts them from the embedded JSON after migrate,
/// so an app update can raise a default version without a new migration.
/// Customer rows are never rewritten by that seeder.
/// </summary>
[DbContext(typeof(SsReceiptsDbContext))]
[Migration("20261128140000_InitialRules")]
public sealed class InitialRules : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "default_rules",
            columns: table => new
            {
                rule_key = table.Column<string>(type: "TEXT", nullable: false),
                category = table.Column<string>(type: "TEXT", nullable: false),
                definition_json = table.Column<string>(type: "TEXT", nullable: false),
                version = table.Column<int>(type: "INTEGER", nullable: false),
                seeded_at = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_default_rules", column => column.rule_key);
            });

        migrationBuilder.CreateTable(
            name: "customer_rules",
            columns: table => new
            {
                customer_id = table.Column<string>(type: "TEXT", nullable: false),
                rule_key = table.Column<string>(type: "TEXT", nullable: false),
                category = table.Column<string>(type: "TEXT", nullable: false),
                definition_json = table.Column<string>(type: "TEXT", nullable: true),
                disabled = table.Column<bool>(type: "INTEGER", nullable: false),
                source = table.Column<string>(type: "TEXT", nullable: false),
                note = table.Column<string>(type: "TEXT", nullable: true),
                created_at = table.Column<string>(type: "TEXT", nullable: false),
                updated_at = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_customer_rules", x => new { x.customer_id, x.rule_key });
            });

        migrationBuilder.CreateIndex(
            name: "IX_customer_rules_customer_id",
            table: "customer_rules",
            column: "customer_id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "customer_rules");
        migrationBuilder.DropTable(name: "default_rules");
    }
}
