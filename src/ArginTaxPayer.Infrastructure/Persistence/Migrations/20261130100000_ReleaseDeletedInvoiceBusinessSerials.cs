using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ArginTaxPayer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(ArginTaxPayerDbContext))]
[Migration("20261130100000_ReleaseDeletedInvoiceBusinessSerials")]
public sealed class ReleaseDeletedInvoiceBusinessSerials : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
DELETE FROM invoice_business_serials serial
WHERE (
 EXISTS (SELECT 1 FROM invoice_documents document
  WHERE document.id=serial.workspace_id AND document.taxpayer_id=serial.taxpayer_id
   AND document.deleted_at_utc IS NOT NULL)
 OR EXISTS (SELECT 1 FROM invoice_entry_workspaces workspace
  WHERE workspace.id=serial.workspace_id AND workspace.taxpayer_id=serial.taxpayer_id
   AND workspace.deleted_at_utc IS NOT NULL)
)
AND NOT EXISTS (SELECT 1 FROM invoice_documents document
 WHERE document.id=serial.workspace_id AND document.taxpayer_id=serial.taxpayer_id
  AND document.deleted_at_utc IS NULL)
AND NOT EXISTS (SELECT 1 FROM invoice_entry_workspaces workspace
 WHERE workspace.id=serial.workspace_id AND workspace.taxpayer_id=serial.taxpayer_id
  AND workspace.deleted_at_utc IS NULL)
AND NOT EXISTS (SELECT 1 FROM invoice_business_serial_retries retry
 WHERE retry.taxpayer_id=serial.taxpayer_id AND retry.persian_year=serial.persian_year
  AND retry.serial=serial.serial);
""");

    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException(
        "Released business serials may already have been reassigned.");
}
