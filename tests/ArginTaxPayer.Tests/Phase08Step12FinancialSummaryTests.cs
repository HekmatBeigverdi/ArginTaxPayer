using System.Text.Json;
using ArginTaxPayer.Infrastructure.Persistence.Invoices;
using Xunit;

namespace ArginTaxPayer.Tests;

public sealed class Phase08Step12FinancialSummaryTests
{
    [Fact]
    public void Explicit_row_discount_survives_draft_storage_and_reconciles_final_settlement()
    {
        var line = new InvoiceEntryLine(null, "کالا", 5480m, 527272m,
            52727.2m, 10m, RowDiscountRial: 288945056m);
        var draft = new SaveInvoiceEntryRequest(null, Guid.NewGuid(), 0, 2,
            new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), Guid.NewGuid(),
            1, 1, [line], SettlementMethod: InvoiceDraftSettlementMethod.Cash,
            CashAmountRial: 2860556054m, CreditAmountRial: 0m);
        var resumed = JsonSerializer.Deserialize<SaveInvoiceEntryRequest>(JsonSerializer.Serialize(draft))!;

        Assert.True(InvoiceEntryWorkspaceService.Valid(resumed));
        Assert.Equal(new InvoiceDraftFinancialSummary(2889450560m, 288945056m,
            2600505504m, 260050550m, 2860556054m),
            InvoiceDraftSettlementPolicy.Calculate(resumed.Lines!));
        Assert.False(InvoiceEntryWorkspaceService.Valid(resumed with
        {
            Lines = [line with { RowDiscountRial = 2889450561m }]
        }));
        Assert.False(InvoiceEntryWorkspaceService.Valid(resumed with
        {
            Lines = [line with { RowDiscountRial = -0.5m }]
        }));
    }

    [Fact]
    public void Preview_uses_the_same_rial_truncation_as_the_submission_calculator()
    {
        var lines = new[] { new InvoiceEntryLine(null, "کالا", 2m, 50.25m, 5.25m, 10m) };

        var result = InvoiceDraftSettlementPolicy.Calculate(lines);

        Assert.Equal(100m, result.GrossRial);
        Assert.Equal(10m, result.DiscountRial);
        Assert.Equal(90m, result.AfterDiscountRial);
        Assert.Equal(9m, result.PreviewVatRial);
        Assert.Equal(99m, result.PreviewGrandTotalRial);
    }

    [Fact]
    public void Calculates_discount_vat_and_total_from_decimal_lines()
    {
        var lines = new[] { new InvoiceEntryLine(null, "کالا", 2m, 50.25m, 5.25m, 10m) };
        var result = InvoiceDraftSettlementPolicy.Calculate(lines);
        Assert.Equal(100m, result.GrossRial);
        Assert.Equal(10m, result.DiscountRial);
        Assert.Equal(90m, result.AfterDiscountRial);
        Assert.Equal(9m, result.PreviewVatRial);
        Assert.Equal(99m, result.PreviewGrandTotalRial);
    }

    [Fact]
    public void Truncates_each_line_before_aggregation()
    {
        var lines = new[] {
            new InvoiceEntryLine(null, "اول", 1m, 0.005m, 0m, 0m),
            new InvoiceEntryLine(null, "دوم", 1m, 0.005m, 0m, 0m)
        };
        var result = InvoiceDraftSettlementPolicy.Calculate(lines);
        Assert.Equal(0m, result.GrossRial);
        Assert.Equal(0m, result.PreviewGrandTotalRial);
    }

    [Fact]
    public void Settlement_consistency_uses_canonical_total()
    {
        var result = InvoiceDraftSettlementPolicy.Calculate(
            [new InvoiceEntryLine(null, "خدمت", 1m, 9100m, 0m, 10m)]);
        Assert.Equal(10010m, result.PreviewGrandTotalRial);
        Assert.True(InvoiceDraftSettlementPolicy.IsConsistent(
            InvoiceDraftSettlementMethod.CashAndCredit, 5000m, 5010m,
            result.PreviewGrandTotalRial));
        Assert.False(InvoiceDraftSettlementPolicy.IsConsistent(
            InvoiceDraftSettlementMethod.CashAndCredit, 5000m, 5009m,
            result.PreviewGrandTotalRial));
    }
}
