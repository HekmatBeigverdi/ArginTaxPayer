using ArginTaxPayer.Domain.Taxpayers;
using ArginTaxPayer.Infrastructure.Persistence;
using ArginTaxPayer.Infrastructure.Persistence.Identity;
using ArginTaxPayer.Infrastructure.Persistence.Parties;
using ArginTaxPayer.Infrastructure.Persistence.Taxpayers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace ArginTaxPayer.Tests;

public sealed class FiscalRecordLifecyclePostgresTests
{
    [FiscalRecordPostgresFact]
    public async Task Registers_another_production_memory_and_preserves_both_active_memories_when_archiving()
    {
        await using var db = OpenDatabase();
        var (customer, token, authorization, scope) = await CreateScopeAsync(db);
        var now = DateTime.UtcNow;
        var taxpayer = new TaxpayerProfile
        {
            Id = Guid.NewGuid(), CustomerUserId = customer, Kind = TaxpayerKind.LegalEntity,
            NormalizedIdentifier = "12345678901", DisplayName = "Test taxpayer",
            CreatedAtUtc = now, UpdatedAtUtc = now
        };
        var previous = new FiscalMemory
        {
            Id = Guid.NewGuid(), Taxpayer = taxpayer, MemoryIdentifier = Guid.NewGuid().ToString("N"),
            AuthorityEnvironment = FiscalConnectionEnvironment.Production, Status = FiscalMemoryStatus.Active,
            CreatedAtUtc = now, UpdatedAtUtc = now
        };
        db.FiscalMemories.Add(previous);
        await db.SaveChangesAsync();

        var taxpayerService = new TaxpayerScopeService(db, authorization, scope);
        var memories = new FiscalMemoryManagementService(db, authorization, scope, taxpayerService);
        var requestedCode = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var added = await memories.RegisterAsync(token, taxpayer.Id,
            new(requestedCode, FiscalConnectionEnvironment.Production));
        Assert.Equal(FiscalMemoryOperationStatus.Success, added.Status);
        Assert.NotNull(added.Memory);
        Assert.NotEqual(previous.Id, added.Memory.Id);
        Assert.Equal(requestedCode, added.Memory.MemoryIdentifier);

        // Simulate the status write after successful authority verification without contacting the authority.
        Assert.Equal(1, await db.FiscalMemories.Where(m => m.Id == added.Memory.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.Status, FiscalMemoryStatus.Active)));
        var archived = await taxpayerService.ArchiveAsync(token, taxpayer.Id, new(1));
        Assert.Equal(TaxpayerStatus.Archived, archived.Profile!.Status);
        var directory = new FiscalParticipantDirectoryService(db, authorization);
        var archivedPage = await directory.ListAsync(token, 1, 20, "taxpayer", null, null, customerId: customer);
        Assert.Equal((int)TaxpayerStatus.Archived, Assert.Single(archivedPage.Items).Status);
        Assert.Equal(FiscalMemoryOperationStatus.NotFound, (await memories.ListAsync(token, taxpayer.Id)).Status);

        Assert.Equal(TaxpayerScopeDecision.Conflict, (await taxpayerService.RestoreAsync(token, taxpayer.Id, new(1))).Decision);
        var restored = await taxpayerService.RestoreAsync(token, taxpayer.Id, new(archived.Profile.Revision));
        Assert.Equal(TaxpayerStatus.Active, restored.Profile!.Status);
        var listed = (await memories.ListAsync(token, taxpayer.Id)).Memories!;
        Assert.Equal(2, listed.Length);
        Assert.All(listed, memory => Assert.Equal(FiscalMemoryStatus.Active, memory.Status));
        Assert.Contains(listed, memory => memory.Id == previous.Id);
        Assert.Contains(listed, memory => memory.Id == added.Memory.Id);
        Assert.Equal(2, await db.TaxpayerProfileChanges.CountAsync(change => change.TaxpayerId == taxpayer.Id));
    }

    [FiscalRecordPostgresFact]
    public async Task Restores_archived_buyers_without_revalidating_legacy_identity_or_losing_links()
    {
        await using var db = OpenDatabase();
        var (customer, token, authorization, scope) = await CreateScopeAsync(db);
        var now = DateTime.UtcNow;
        var buyer = new Party
        {
            Id = Guid.NewGuid(), OwnerCustomerUserId = customer, Kind = PartyKind.LegalEntity,
            NormalizedIdentifier = "legacy-id", DisplayName = "Legacy buyer",
            CreatedAtUtc = now, UpdatedAtUtc = now
        };
        db.Parties.Add(buyer);
        db.CustomerPartyLinks.Add(new() { Id = Guid.NewGuid(), CustomerUserId = customer,
            PartyId = buyer.Id, LinkedAtUtc = now });
        await db.SaveChangesAsync();
        var service = new PartyIdentityEditService(db, authorization, scope);
        Assert.Equal(PartyIdentityEditStatus.Success, await service.SetArchivedAsync(token, customer, buyer.Id, 1, true));
        Assert.Equal(PartyIdentityEditStatus.Conflict, await service.SetArchivedAsync(token, customer, buyer.Id, 1, false));
        var directory = new FiscalParticipantDirectoryService(db, authorization);
        var archivedPage = await directory.ListAsync(token, 1, 20, "buyer", null, null, customerId: customer);
        Assert.Equal((int)PartyStatus.Archived, Assert.Single(archivedPage.Items).Status);

        Assert.Equal(PartyIdentityEditStatus.Success, await service.SetArchivedAsync(token, customer, buyer.Id, 2, false));
        var restored = await db.Parties.AsNoTracking().SingleAsync(p => p.Id == buyer.Id);
        Assert.Equal(PartyStatus.Active, restored.Status);
        Assert.Equal(buyer.NormalizedIdentifier, restored.NormalizedIdentifier);
        Assert.Equal(buyer.DisplayName, restored.DisplayName);
        Assert.Equal(3, restored.Revision);
        Assert.True(await db.CustomerPartyLinks.AnyAsync(link => link.PartyId == buyer.Id && link.UnlinkedAtUtc == null));
    }

    private static ArginTaxPayerDbContext OpenDatabase()
    {
        var connection = Environment.GetEnvironmentVariable("ARGIN_FISCAL_RECORD_TEST_DB")!;
        Assert.Equal("argintaxpayer_test", new NpgsqlConnectionStringBuilder(connection).Database);
        return new(new DbContextOptionsBuilder<ArginTaxPayerDbContext>()
            .UseNpgsql(connection, options => options.EnableRetryOnFailure(3)).Options);
    }

    private static async Task<(Guid Customer, string Token, IdentityAuthorizationService Authorization,
        ParticipantScopeService Scope)> CreateScopeAsync(ArginTaxPayerDbContext db)
    {
        await db.Database.MigrateAsync();
        var now = DateTime.UtcNow;
        var admin = new IdentityUser { Id = Guid.NewGuid(), CreatedAtUtc = now, NormalizedEmail = Guid.NewGuid() + "@example.test" };
        var customer = new IdentityUser { Id = Guid.NewGuid(), CreatedAtUtc = now, NormalizedEmail = Guid.NewGuid() + "@example.test" };
        db.IdentityUsers.AddRange(admin, customer);
        db.IdentityUserRoles.AddRange(
            new() { UserId = admin.Id, Role = IdentityRoleNames.Level1, AssignedAtUtc = now },
            new() { UserId = customer.Id, Role = IdentityRoleNames.Customer, AssignedAtUtc = now });
        db.IdentityMfaStates.Add(new() { UserId = admin.Id, EnabledAtUtc = now, EncryptedSecret = "test" });
        await db.SaveChangesAsync();
        var sessions = new IdentitySessionService(db);
        var tokens = await sessions.CreateMfaSessionAsync(admin.Id);
        Assert.NotNull(tokens);
        return (customer.Id, tokens.AccessToken, new(db, sessions), new(db));
    }
}

internal sealed class FiscalRecordPostgresFactAttribute : FactAttribute
{
    public FiscalRecordPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ARGIN_FISCAL_RECORD_TEST_DB")))
            Skip = "Requires a disposable argintaxpayer_test PostgreSQL database.";
    }
}
