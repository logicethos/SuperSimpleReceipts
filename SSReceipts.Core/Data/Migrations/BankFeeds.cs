using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SSReceipts.Core.Data.Migrations;

[DbContext(typeof(SsReceiptsDbContext))]
[Migration("20261128190000_BankFeeds")]
public sealed class BankFeeds : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "bank_feeds",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", nullable: false),
                display_name = table.Column<string>(type: "TEXT", nullable: false),
                provider = table.Column<string>(type: "TEXT", nullable: false),
                currency = table.Column<string>(type: "TEXT", nullable: false),
                balance = table.Column<decimal>(type: "TEXT", nullable: false),
                last_synced_at = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_bank_feeds", column => column.id));

        migrationBuilder.CreateTable(
            name: "bank_transactions",
            columns: table => new
            {
                id = table.Column<string>(type: "TEXT", nullable: false),
                feed_id = table.Column<string>(type: "TEXT", nullable: false),
                date = table.Column<string>(type: "TEXT", nullable: false),
                payee = table.Column<string>(type: "TEXT", nullable: false),
                description = table.Column<string>(type: "TEXT", nullable: false),
                amount = table.Column<decimal>(type: "TEXT", nullable: false),
                currency = table.Column<string>(type: "TEXT", nullable: false),
                status = table.Column<string>(type: "TEXT", nullable: false),
                linked_receipt_id = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_bank_transactions", column => column.id));

        migrationBuilder.CreateIndex(
            name: "IX_bank_transactions_feed_id",
            table: "bank_transactions",
            column: "feed_id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("bank_transactions");
        migrationBuilder.DropTable("bank_feeds");
    }
}
