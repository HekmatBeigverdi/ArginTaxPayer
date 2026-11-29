using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ArginTaxPayer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(ArginTaxPayerDbContext))]
[Migration("20261129130000_AllowMultipleActiveFiscalMemories")]
public sealed class AllowMultipleActiveFiscalMemories : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("ux_fiscal_memories_active_taxpayer", "fiscal_memories");
        migrationBuilder.CreateIndex("ix_fiscal_memories_taxpayer", "fiscal_memories", "taxpayer_id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("ix_fiscal_memories_taxpayer", "fiscal_memories");
        migrationBuilder.CreateIndex("ux_fiscal_memories_active_taxpayer", "fiscal_memories", "taxpayer_id",
            unique: true, filter: "status = 2");
    }
}
