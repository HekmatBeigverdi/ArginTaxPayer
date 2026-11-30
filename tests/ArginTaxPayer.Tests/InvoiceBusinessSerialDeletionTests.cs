using ArginTaxPayer.Infrastructure.Persistence.Invoices;
using Npgsql;
using Xunit;

namespace ArginTaxPayer.Tests;

public sealed class InvoiceBusinessSerialDeletionTests
{
    [Phase09PostgresFact]
    public async Task Releasing_deleted_invoice_serial_allows_reuse_without_touching_other_invoices()
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__ArginTaxPayerDb")!;
        Assert.Equal("argintaxpayer_test", new NpgsqlConnectionStringBuilder(cs).Database);
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using (var setup = new NpgsqlCommand("""
CREATE TEMP TABLE invoice_business_serials (
 taxpayer_id uuid NOT NULL, persian_year smallint NOT NULL, serial bigint NOT NULL,
 workspace_id uuid NOT NULL UNIQUE, assigned_at_utc timestamptz NOT NULL DEFAULT now(),
 PRIMARY KEY(taxpayer_id,persian_year,serial));
CREATE TEMP TABLE invoice_business_serial_retries (
 workspace_id uuid PRIMARY KEY, taxpayer_id uuid NOT NULL,
 persian_year smallint NOT NULL, serial bigint NOT NULL,
 FOREIGN KEY(taxpayer_id,persian_year,serial)
  REFERENCES invoice_business_serials(taxpayer_id,persian_year,serial));
""", connection)) await setup.ExecuteNonQueryAsync();

        var taxpayer = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var other = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var issueDate = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(45, await InvoiceBusinessSerialSequence.ReserveAsync(
            connection, transaction, taxpayer, deleted, issueDate, 45, default));
        Assert.Equal(46, await InvoiceBusinessSerialSequence.ReserveAsync(
            connection, transaction, taxpayer, other, issueDate, 46, default));

        await InvoiceBusinessSerialSequence.ReleaseAsync(
            connection, transaction, taxpayer, deleted, default);

        Assert.Equal(45, await InvoiceBusinessSerialSequence.ReserveAsync(
            connection, transaction, taxpayer, replacement, issueDate, 45, default));
        Assert.Equal(46, await InvoiceBusinessSerialSequence.ReserveAsync(
            connection, transaction, taxpayer, other, issueDate, 46, default));
        await transaction.RollbackAsync();
    }
}
