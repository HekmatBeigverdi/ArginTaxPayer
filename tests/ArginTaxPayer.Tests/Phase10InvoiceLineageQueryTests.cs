using System.IO;
using ArginTaxPayer.Domain.Taxpayers;
using ArginTaxPayer.Infrastructure.Persistence;
using ArginTaxPayer.Infrastructure.Persistence.Identity;
using ArginTaxPayer.Infrastructure.Persistence.Invoices;
using ArginTaxPayer.Infrastructure.Persistence.Migrations;
using ArginTaxPayer.Infrastructure.Persistence.Taxpayers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace ArginTaxPayer.Tests;

public sealed class Phase10InvoiceLineageQueryTests
{
    [Fact]
    public void Related_node_query_projects_the_relation_columns_read_by_the_mapper()
    {
        var source = File.ReadAllText(FindService());
        var queryStart = source.IndexOf("related.CommandText=$\"\"\"", StringComparison.Ordinal);
        Assert.True(queryStart >= 0);
        var queryEnd = source.IndexOf("\"\"\";", queryStart, StringComparison.Ordinal);
        Assert.True(queryEnd > queryStart);
        var query = source[queryStart..queryEnd];

        Assert.Contains("lineage.is_production", query);
        Assert.Contains("lineage.state", query);
        Assert.Contains("next.GetBoolean(7)", source);
        Assert.Contains("next.GetInt32(8)", source);
    }

    [Fact]
    public void Related_node_query_walks_the_full_chain_with_cycle_protection()
    {
        var source = File.ReadAllText(FindService());
        var queryStart = source.IndexOf("related.CommandText=$\"\"\"", StringComparison.Ordinal);
        var queryEnd = source.IndexOf("\"\"\";", queryStart, StringComparison.Ordinal);
        var query = source[queryStart..queryEnd];

        Assert.Contains("WITH RECURSIVE {SandboxRetryLineageQuery.Ctes}, lineage", query);
        Assert.Contains("lineage.depth<100", query);
        Assert.Contains("NOT r.successor_invoice_id=ANY(lineage.visited)", query);
        Assert.Contains("ORDER BY lineage.depth,lineage.created_at_utc,lineage.id", query);
    }

    [Phase09PostgresFact]
    public async Task Only_latest_submitted_original_retry_is_visible_and_legal_successor_is_retained()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__ArginTaxPayerDb")!;
        Assert.Equal("argintaxpayer_test", new NpgsqlConnectionStringBuilder(connection).Database);
        await using var db = new ArginTaxPayerDbContext(new DbContextOptionsBuilder<ArginTaxPayerDbContext>()
            .UseNpgsql(connection).Options);
        await db.Database.OpenConnectionAsync();
        var admin = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var taxpayer = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.IdentityUsers.AddRange(
            new() { Id = admin, NormalizedEmail = admin + "@example.test", CreatedAtUtc = now },
            new() { Id = owner, NormalizedEmail = owner + "@example.test", CreatedAtUtc = now });
        db.IdentityUserRoles.AddRange(
            new() { UserId = admin, Role = IdentityRoleNames.Level1, AssignedAtUtc = now },
            new() { UserId = owner, Role = IdentityRoleNames.Customer, AssignedAtUtc = now });
        db.IdentityMfaStates.Add(new() { UserId = admin, EnabledAtUtc = now, EncryptedSecret = "test" });
        db.TaxpayerProfiles.Add(new() { Id = taxpayer, CustomerUserId = owner, Kind = TaxpayerKind.LegalEntity,
            NormalizedIdentifier = "12345678901", DisplayName = "Test taxpayer", CreatedAtUtc = now, UpdatedAtUtc = now });
        await db.SaveChangesAsync();
        var sessions = new IdentitySessionService(db);
        var token = Assert.IsType<SessionTokens>(await sessions.CreateMfaSessionAsync(admin)).AccessToken;
        var service = new Phase10InvoiceLineageReadService(db, new(db, new(db, sessions), new(db)));
        await db.Database.ExecuteSqlRawAsync("""
CREATE TEMP TABLE invoice_documents(id uuid PRIMARY KEY,customer_user_id uuid,taxpayer_id uuid,subject int,issue_date_utc timestamptz,deleted_at_utc timestamptz);
CREATE TEMP TABLE invoice_support_references(source_kind text,source_id uuid,system_code text);
CREATE TEMP TABLE invoice_dispatch_operations(id uuid PRIMARY KEY,invoice_id uuid,customer_user_id uuid,
 taxpayer_id uuid,invoice_revision bigint,created_at_utc timestamptz,state int);
CREATE TEMP TABLE invoice_rejection_replacements(id uuid,customer_user_id uuid,taxpayer_id uuid,
 predecessor_invoice_id uuid,predecessor_operation_id uuid,successor_invoice_id uuid,created_at_utc timestamptz);
CREATE TEMP TABLE production_authority_inquiry_reports(id uuid,operation_id uuid,invoice_id uuid,
 customer_user_id uuid,taxpayer_id uuid,report_json jsonb,observed_at_utc timestamptz);
CREATE TEMP TABLE authority_invoice_legal_relations(id uuid,predecessor_invoice_id uuid,successor_invoice_id uuid,
 predecessor_fiscal_tax_id varchar,customer_user_id uuid,taxpayer_id uuid,created_at_utc timestamptz,subject int,state int);
""");
        await db.Database.ExecuteSqlRawAsync(AddRejectedInvoiceReplacements.SuccessfulReplacementsViewSql
            .Replace("CREATE VIEW ", "CREATE TEMP VIEW "));

        var root = Guid.NewGuid();
        var earlyRetry = Guid.NewGuid();
        var latestRetry = Guid.NewGuid();
        var draft = Guid.NewGuid();
        var rootOperation = await InsertInvoice(root, 1, now, "FAILED");
        var earlyOperation = await InsertInvoice(earlyRetry, 1, now.AddMinutes(1), "FAILED");
        var latestOperation = await InsertInvoice(latestRetry, 1, now.AddMinutes(2), "FAILED");
        await InsertInvoice(draft, 1, now.AddMinutes(4), null);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
INSERT INTO invoice_support_references VALUES ('document',{root},'00040-05-TEST');
INSERT INTO invoice_rejection_replacements VALUES
 ({Guid.NewGuid()},{owner},{taxpayer},{root},{rootOperation},{earlyRetry},{now.AddSeconds(20)}),
 ({Guid.NewGuid()},{owner},{taxpayer},{root},{rootOperation},{latestRetry},{now.AddSeconds(10)}),
 ({Guid.NewGuid()},{owner},{taxpayer},{root},{rootOperation},{draft},{now.AddMinutes(3)});
""");

        foreach (var openedId in new[] { root, earlyRetry, latestRetry })
        {
            var view = (await service.ReadAsync(token, taxpayer, openedId, default)).Value!;
            var visible = Assert.Single(view.Nodes);
            Assert.Equal(latestRetry, visible.InvoiceId);
            Assert.Equal("FAILED", visible.AuthorityStatus);
            Assert.Equal("00040-05-TEST", visible.SystemCode);
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
UPDATE production_authority_inquiry_reports SET report_json=jsonb_build_object('Status','SUCCESS') WHERE operation_id={earlyOperation};
""");
        var correction = Guid.NewGuid();
        await InsertInvoice(correction, 2, now.AddMinutes(5), "SUCCESS");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
INSERT INTO authority_invoice_legal_relations VALUES
 ({Guid.NewGuid()},{earlyRetry},{correction},NULL,{owner},{taxpayer},{now.AddMinutes(5)},2,2);
""");
        var accepted = (await service.ReadAsync(token, taxpayer, latestRetry, default)).Value!;
        Assert.Equal(new[] { earlyRetry, correction }, accepted.Nodes.Select(n => n.InvoiceId));
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM invoice_dispatch_operations WHERE id={latestOperation}").SingleAsync());

        async Task<Guid> InsertInvoice(Guid invoice, int subject, DateTime time, string? outcome)
        {
            var operation = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
INSERT INTO invoice_documents VALUES ({invoice},{owner},{taxpayer},{subject},{time});
INSERT INTO invoice_dispatch_operations VALUES
 ({operation},{invoice},{owner},{taxpayer},1,{time},{(outcome is null ? 1 : 5)});
""");
            if (outcome is not null)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
INSERT INTO production_authority_inquiry_reports VALUES
 ({Guid.NewGuid()},{operation},{invoice},{owner},{taxpayer},jsonb_build_object('Status',{outcome}),{time});
""");
            return operation;
        }
    }

    private static string FindService()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "src", "ArginTaxPayer.Infrastructure",
                "Persistence", "Invoices", "Phase10InvoiceLineageReadService.cs");
            if (File.Exists(candidate)) return candidate;
            current = current.Parent;
        }
        throw new FileNotFoundException("Phase10InvoiceLineageReadService.cs");
    }
}
