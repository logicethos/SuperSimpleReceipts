using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SSReceipts.Core.Data.Migrations;

[DbContext(typeof(SsReceiptsDbContext))]
[Migration("20261128180000_CustomerOverlayMode")]
public sealed class CustomerOverlayMode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "overlay_mode",
            table: "customer_rules",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "overlay_mode", table: "customer_rules");
    }
}
