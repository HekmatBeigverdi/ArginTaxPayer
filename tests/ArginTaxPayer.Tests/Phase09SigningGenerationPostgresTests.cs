using System.Security.Cryptography;
using ArginTaxPayer.Application.Signing;
using ArginTaxPayer.Domain.Signing;
using ArginTaxPayer.Domain.Subscriptions;
using ArginTaxPayer.Domain.Taxpayers;
using ArginTaxPayer.Infrastructure.Persistence;
using ArginTaxPayer.Infrastructure.Persistence.Identity;
using ArginTaxPayer.Infrastructure.Persistence.Parties;
using ArginTaxPayer.Infrastructure.Persistence.Signing;
using ArginTaxPayer.Infrastructure.Persistence.Taxpayers;
using ArginTaxPayer.Infrastructure.Persistence.Subscriptions;
using ArginTaxPayer.Infrastructure.Signing.Import;
using ArginTaxPayer.Infrastructure.Signing.Review;
using ArginTaxPayer.Infrastructure.Signing.Generation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace ArginTaxPayer.Tests;

// Real PostgreSQL journal tests with synthetic custody only. Does not prove a deployed Vault.
public sealed class Phase09SigningGenerationPostgresTests
{
    private sealed record Fixture(DbContextOptions<ArginTaxPayerDbContext> Options,
        SigningScope Scope, string Token)
    {
        public ReserveSigningOperation Request(Guid? id = null) =>
            new(Scope, id ?? Guid.NewGuid(), SigningOperationKind.Generate,
                SigningOperationPolicy.LegacyProfile, SigningOperationPolicy.ConsentVersion, true);
    }

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__ArginTaxPayerDb")
            ?? throw new InvalidOperationException("An explicit test DB configuration is required.");
        if (new NpgsqlConnectionStringBuilder(cs).Database != "argintaxpayer_test")
            throw new InvalidOperationException("Refusing non-test database.");
        var options = new DbContextOptionsBuilder<ArginTaxPayerDbContext>()
            .UseNpgsql(cs, p => p.EnableRetryOnFailure(3)).Options;
        await using var db = new ArginTaxPayerDbContext(options);
        await db.Database.OpenConnectionAsync();
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = "SELECT current_database();";
            Assert.Equal("argintaxpayer_test", (string?)await command.ExecuteScalarAsync());
        }
        Assert.Contains("20261020181500_AddPhase09SigningMetadata",
            await db.Database.GetAppliedMigrationsAsync());

        var now = DateTime.UtcNow;
        var customer = Guid.NewGuid();
        var taxpayer = Guid.NewGuid();
        var memory = Guid.NewGuid();
        var email = customer.ToString("N") + "@example.invalid";
        const string password = "Synthetic-signing-fixture-only-2026!";
        db.IdentityUsers.Add(new IdentityUser
        {
            Id = customer, NormalizedEmail = InitialAdministratorBootstrap.NormalizeEmail(email), IsActive = true,
            CreatedAtUtc = now, PasswordChangedAtUtc = now,
            PasswordHash = IdentityPasswordHasher.Hash(password),
            Roles = [new() { UserId = customer, Role = IdentityRoleNames.Customer, AssignedAtUtc = now }]
        });
        db.SoftwareUserProfiles.Add(new SoftwareUserProfile
        {
            UserId = customer, FirstName = "Synthetic", LastName = "Signing",
            Address = "Isolated test account", CompletedAtUtc = now, UpdatedAtUtc = now
        });
        db.TaxpayerProfiles.Add(new TaxpayerProfile
        {
            Id = taxpayer, CustomerUserId = customer, Kind = TaxpayerKind.LegalEntity,
            NormalizedIdentifier = customer.ToString("N"), DisplayName = "Synthetic signing fixture",
            Status = TaxpayerStatus.Active, Revision = 1, CreatedAtUtc = now, UpdatedAtUtc = now
        });
        db.FiscalMemories.Add(new FiscalMemory
        {
            Id = memory, TaxpayerId = taxpayer, MemoryIdentifier = memory.ToString("N").ToUpperInvariant(),
            Status = FiscalMemoryStatus.PendingVerification, Revision = 1,
            CreatedAtUtc = now, UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();
        var token = await new IdentitySessionService(db).LoginAsync(email, password);
        Assert.NotNull(token);
        return new(options, new(customer, taxpayer, memory), token!.AccessToken);
    }


    private static GenerateSigningKeyRequest Request(Fixture f, Guid? operation = null) =>
        new(f.Scope.TaxpayerId, f.Scope.FiscalMemoryId, operation ?? Guid.NewGuid(),
            SigningOperationPolicy.LegacyProfile, SigningOperationPolicy.ConsentVersion, true);

    private static SigningKeyGenerationService Service(ArginTaxPayerDbContext db,
        Phase09SigningKeyGenerationTests.Custody custody, Phase09SigningKeyGenerationTests.Factory factory) =>
        new((ISigningGenerationJournal)new EfSigningOperationRepository(db), custody, factory);

    [Phase09PostgresFact]
    public async Task Quantity_plan_can_import_a_different_key_for_its_second_memory_without_review()
    {
        var f = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        await AddPlanAndAnotherMemoryAsync(db, f, SubscriptionPlanKind.Quantity);
        var authorization = new IdentityAuthorizationService(db, new(db));
        var participantScope = new ParticipantScopeService(db);
        var registration = new FiscalMemoryManagementService(db, authorization, participantScope,
            new(db, authorization, participantScope));
        for (var i = 0; i < 2; i++)
        {
            var registered = await registration.RegisterAsync(f.Token, f.Scope.TaxpayerId,
                new(Guid.NewGuid().ToString("N"), FiscalConnectionEnvironment.Production));
            Assert.Equal(FiscalMemoryOperationStatus.Success, registered.Status);
            Assert.Equal(FiscalMemoryStatus.PendingVerification, registered.Memory!.Status);
        }
        var custody = new Phase09SigningKeyGenerationTests.Custody();
        var generator = Service(db, custody, new Phase09SigningKeyGenerationTests.Factory());
        var prior = await generator.GenerateAsync(f.Token, Request(f));
        Assert.Equal(SigningGenerationStatus.Created, prior.Status);

        var journal = new EfSigningOperationRepository(db);
        var state = await journal.ReadImportOnboardingAsync(f.Token, f.Scope.TaxpayerId, f.Scope.FiscalMemoryId);
        Assert.True(state.CanReplaceWithoutReview);
        Assert.False(state.ReplacementReviewAvailable);
        var submission = new EfSigningChangeRequestSubmission(db, journal);
        var review = await submission.SubmitAsync(f.Token, f.Scope.TaxpayerId, f.Scope.FiscalMemoryId,
            new(Guid.NewGuid(), prior.PublicKey!.Revision, (SigningChangeKind)3, "technical_issue", "Synthetic key review"));
        Assert.Equal(SigningChangeSubmissionStatus.ReviewUnavailableForPlan, review.Status);

        var importer = new SigningKeyImportService(journal, custody, new Pkcs8SigningKeyParser());
        using var replacement = RSA.Create(2048);
        var result = await importer.ImportAsync(f.Token, new(f.Scope.TaxpayerId, f.Scope.FiscalMemoryId,
            Guid.NewGuid(), SigningOperationPolicy.LegacyProfile, SigningOperationPolicy.ConsentVersion, true, null),
            new(SigningPrivateKeyFormat.Pkcs8Der, replacement.ExportPkcs8PrivateKey()));
        Assert.Equal(SigningGenerationStatus.Created, result.Status);
        Assert.Equal(result.PublicKey!.KeyVersionId, await db.SigningKeySelections
            .Where(s => s.FiscalMemoryId == f.Scope.FiscalMemoryId).Select(s => s.KeyVersionId).SingleAsync());
        Assert.Equal(3, await db.SigningKeyVersions.Where(k => k.Id == prior.PublicKey!.KeyVersionId)
            .Select(k => k.LifecycleState).SingleAsync());
        Assert.False(await db.SigningChangeRequests.AnyAsync(r => r.FiscalMemoryId == f.Scope.FiscalMemoryId));
    }

    [Phase09PostgresFact]
    public async Task Timed_plan_can_request_review_for_a_specific_memory_even_with_another_memory()
    {
        var f = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        await AddPlanAndAnotherMemoryAsync(db, f, SubscriptionPlanKind.AnnualSingleTaxpayer);
        var generator = Service(db, new Phase09SigningKeyGenerationTests.Custody(),
            new Phase09SigningKeyGenerationTests.Factory());
        var key = await generator.GenerateAsync(f.Token, Request(f));
        Assert.Equal(SigningGenerationStatus.Created, key.Status);
        Assert.Equal(SigningGenerationStatus.Conflict, (await generator.GenerateAsync(f.Token, Request(f))).Status);

        var journal = new EfSigningOperationRepository(db);
        var state = await journal.ReadImportOnboardingAsync(f.Token, f.Scope.TaxpayerId, f.Scope.FiscalMemoryId);
        Assert.False(state.CanReplaceWithoutReview);
        Assert.True(state.ReplacementReviewAvailable);
        var submission = new EfSigningChangeRequestSubmission(db, journal);
        var result = await submission.SubmitAsync(f.Token, f.Scope.TaxpayerId, f.Scope.FiscalMemoryId,
            new(Guid.NewGuid(), key.PublicKey!.Revision, (SigningChangeKind)3, "technical_issue", "Synthetic key review"));
        Assert.Equal(SigningChangeSubmissionStatus.Created, result.Status);
        Assert.Equal(f.Scope.FiscalMemoryId, result.Request!.FiscalMemoryId);
    }

    [Phase09PostgresFact]
    public async Task Administrator_can_view_signing_status_but_cannot_start_an_owner_key_write()
    {
        var f = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        var now = DateTime.UtcNow;
        var admin = new IdentityUser { Id = Guid.NewGuid(), NormalizedEmail = Guid.NewGuid() + "@example.invalid", CreatedAtUtc = now };
        db.IdentityUsers.Add(admin);
        db.IdentityUserRoles.Add(new() { UserId = admin.Id, Role = IdentityRoleNames.Level1, AssignedAtUtc = now });
        db.IdentityMfaStates.Add(new() { UserId = admin.Id, EnabledAtUtc = now, EncryptedSecret = "test" });
        await db.SaveChangesAsync();

        var token = (await new IdentitySessionService(db).CreateMfaSessionAsync(admin.Id))!.AccessToken;
        var journal = new EfSigningOperationRepository(db);
        var status = await journal.ReadImportOnboardingForViewerAsync(token, f.Scope.TaxpayerId, f.Scope.FiscalMemoryId);
        Assert.Equal(SigningGenerationStatus.Replayed, status.Status);
        Assert.False(status.CanManagePrivateKey);
        var generator = Service(db, new Phase09SigningKeyGenerationTests.Custody(),
            new Phase09SigningKeyGenerationTests.Factory());
        Assert.Equal(SigningGenerationStatus.Forbidden, (await generator.GenerateAsync(token, Request(f))).Status);
        Assert.False(await db.SigningOperations.AnyAsync(o => o.FiscalMemoryId == f.Scope.FiscalMemoryId));
    }

    private static async Task AddPlanAndAnotherMemoryAsync(ArginTaxPayerDbContext db, Fixture f, SubscriptionPlanKind kind)
    {
        var now = DateTime.UtcNow.AddMinutes(-1);
        var root = Guid.NewGuid();
        db.IdentityUsers.Add(new() { Id = root, NormalizedEmail = root + "@example.invalid", CreatedAtUtc = now });
        var plan = new StoredSubscriptionPlan { Id = Guid.NewGuid(), Code = Guid.NewGuid().ToString("N"),
            Kind = kind, ValidityDays = 365, InvoiceUnitLimit = kind == SubscriptionPlanKind.Quantity ? 100 : null,
            IsActive = true, CreatedAtUtc = now };
        var price = new StoredSubscriptionPrice { Id = Guid.NewGuid(), PlanId = plan.Id, RootAdminUserId = root,
            Audience = PriceAudience.RootDirect, PriceIrr = 1000, EffectiveFromUtc = now, CreatedAtUtc = now };
        db.SubscriptionPlans.Add(plan);
        db.SubscriptionPrices.Add(price);
        db.CustomerSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerUserId = f.Scope.CustomerUserId,
            PlanId = plan.Id, PriceVersionId = price.Id, Kind = kind, RootAdminUserId = root,
            ValidityDays = plan.ValidityDays, InvoiceUnitLimit = plan.InvoiceUnitLimit, PriceIrr = price.PriceIrr,
            State = SubscriptionLifecycle.Active, PurchasedAtUtc = now, ActivatedAtUtc = now, ExpiresAtUtc = now.AddDays(365) });
        db.FiscalMemories.Add(new() { Id = Guid.NewGuid(), TaxpayerId = f.Scope.TaxpayerId,
            MemoryIdentifier = Guid.NewGuid().ToString("N"), AuthorityEnvironment = FiscalConnectionEnvironment.Production,
            Status = FiscalMemoryStatus.Active, CreatedAtUtc = now, UpdatedAtUtc = now });
        await db.SaveChangesAsync();
    }

    [Phase09PostgresFact]
    public async Task Approved_replacement_resumes_pending_generation_and_consumes_approval_with_selection_audit()
    {
        var f = await CreateFixtureAsync();
        var reviewer = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        var custody = new Phase09SigningKeyGenerationTests.Custody { RecoverHandoff = true };
        var factory = new Phase09SigningKeyGenerationTests.Factory();
        var service = Service(db, custody, factory);
        Assert.Equal(SigningGenerationStatus.Created, (await service.GenerateAsync(f.Token, Request(f))).Status);
        var prior = await db.SigningKeyVersions.SingleAsync(k => k.FiscalMemoryId == f.Scope.FiscalMemoryId);
        var now = DateTime.UtcNow;
        var approval = new SigningChangeRequest
        {
            Id = Guid.NewGuid(), CustomerUserId = f.Scope.CustomerUserId,
            TaxpayerId = f.Scope.TaxpayerId, FiscalMemoryId = f.Scope.FiscalMemoryId,
            CurrentKeyVersionId = prior.Id, ExpectedKeyRevision = prior.Revision,
            Kind = 3, State = 2, ReasonCode = "technical_issue", Explanation = "Synthetic replacement test",
            RequestedByUserId = f.Scope.CustomerUserId, RequestedAtUtc = now,
            ReviewedByUserId = reviewer.Scope.CustomerUserId, ReviewedAtUtc = now,
            DecisionReason = "Synthetic approval", ExpiresAtUtc = now.AddHours(24), Revision = 1
        };
        db.SigningChangeRequests.Add(approval);
        db.SigningAuditEvents.Add(new SigningAuditEvent
        {
            Id = Guid.NewGuid(), CustomerUserId = f.Scope.CustomerUserId,
            TaxpayerId = f.Scope.TaxpayerId, FiscalMemoryId = f.Scope.FiscalMemoryId,
            OperationRecordId = prior.OriginOperationRecordId, ActorUserId = reviewer.Scope.CustomerUserId,
            SubjectKind = 4, SubjectId = approval.Id, Revision = 1,
            ActionCode = "synthetic_approval", OutcomeCode = "Approved", OccurredAtUtc = now
        });
        await db.SaveChangesAsync();
        custody.LoseAcknowledgement = true;
        var replacement = Request(f);
        using var interrupted = await service.GenerateWithInitialHandoffAsync(f.Token, replacement);
        Assert.Equal(SigningGenerationStatus.RecoveryRequired, interrupted.Result.Status);
        var state = await new EfSigningOperationRepository(db).ReadImportOnboardingAsync(f.Token,
            f.Scope.TaxpayerId, f.Scope.FiscalMemoryId);
        Assert.True(state.ReplacementApproved);
        Assert.Equal(replacement.OperationId, state.GenerationOperationId);
        Assert.Null(state.OperationId);
        using var recovered = await service.GenerateWithInitialHandoffAsync(f.Token, replacement);
        Assert.Equal(SigningGenerationStatus.Created, recovered.Result.Status);
        Assert.NotNull(recovered.Handoff);
        Assert.Equal(2, factory.Calls);
        db.ChangeTracker.Clear();
        Assert.Equal(4, (await db.SigningChangeRequests.SingleAsync(r => r.Id == approval.Id)).State);
        var selected = await db.SigningKeySelections.SingleAsync(s => s.FiscalMemoryId == f.Scope.FiscalMemoryId);
        Assert.Equal(recovered.Result.PublicKey!.KeyVersionId, selected.KeyVersionId);
        Assert.True(await db.SigningAuditEvents.AnyAsync(e => e.SubjectKind == 3 &&
            e.SubjectId == selected.FiscalMemoryId && e.Revision == selected.Revision));
        using var replay = await service.GenerateWithInitialHandoffAsync(f.Token, replacement);
        Assert.Null(replay.Handoff);
    }

    [Phase09PostgresFact]
    public async Task Initial_generation_seals_with_atomic_audit_and_public_replay_without_selection()
    {
        var f = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        var custody = new Phase09SigningKeyGenerationTests.Custody();
        var factory = new Phase09SigningKeyGenerationTests.Factory();
        var service = Service(db, custody, factory);
        var request = Request(f);
        var first = await service.GenerateAsync(f.Token, request);
        Assert.Equal(SigningGenerationStatus.Created, first.Status);
        Assert.NotNull(first.PublicKey);
        Assert.False(first.PublicKey!.PortalUploadApproved);
        Assert.Equal(SigningGenerationStatus.Replayed, (await service.GenerateAsync(f.Token, request)).Status);
        Assert.Equal(1, factory.Calls);
        var key = await db.SigningKeyVersions.AsNoTracking().SingleAsync(k => k.CustomerUserId == f.Scope.CustomerUserId);
        Assert.Equal(2, key.LifecycleState);
        Assert.Equal(2, key.Revision);
        Assert.Equal(1, key.PortalState);
        var op = await db.SigningOperations.AsNoTracking().SingleAsync(o => o.Id == key.OriginOperationRecordId);
        Assert.Equal(3, op.State);
        Assert.Equal(3, op.Revision);
        Assert.Equal(6, await db.SigningAuditEvents.CountAsync(e => e.OperationRecordId == op.Id));
        Assert.False(await db.SigningKeySelections.AnyAsync(s => s.FiscalMemoryId == f.Scope.FiscalMemoryId));
        Assert.Equal(FiscalMemoryStatus.PendingVerification,
            (await db.FiscalMemories.AsNoTracking().SingleAsync(m => m.Id == f.Scope.FiscalMemoryId)).Status);
        Assert.Equal(SigningGenerationStatus.Replayed, (await service.ReadPublicAsync(f.Token,
            f.Scope.TaxpayerId, f.Scope.FiscalMemoryId, key.Id)).Status);
        var outsider = await CreateFixtureAsync();
        Assert.Equal(SigningGenerationStatus.Forbidden, (await service.ReadPublicAsync(outsider.Token,
            f.Scope.TaxpayerId, f.Scope.FiscalMemoryId, key.Id)).Status);
        Assert.Equal(SigningGenerationStatus.Conflict, (await service.GenerateAsync(f.Token, Request(f))).Status);
        Assert.Equal(1, factory.Calls); // A new OperationId must not bypass the future rotation review.
    }

    [Phase09PostgresFact]
    public async Task Concurrent_calls_have_one_crypto_winner_and_one_persisted_key()
    {
        var f = await CreateFixtureAsync();
        await using var one = new ArginTaxPayerDbContext(f.Options);
        await using var two = new ArginTaxPayerDbContext(f.Options);
        var custody = new Phase09SigningKeyGenerationTests.Custody();
        var factory = new Phase09SigningKeyGenerationTests.Factory();
        var request = Request(f);
        var results = await Task.WhenAll(Service(one, custody, factory).GenerateAsync(f.Token, request),
            Service(two, custody, factory).GenerateAsync(f.Token, request));
        Assert.All(results, r => Assert.Contains(r.Status, new[] { SigningGenerationStatus.Created,
            SigningGenerationStatus.Replayed, SigningGenerationStatus.RecoveryRequired, SigningGenerationStatus.Conflict }));
        await using var check = new ArginTaxPayerDbContext(f.Options);
        Assert.Equal(SigningGenerationStatus.Replayed,
            (await Service(check, custody, factory).GenerateAsync(f.Token, request)).Status);
        Assert.Equal(1, factory.Calls);
        Assert.Equal(1, custody.Stages);
        Assert.Equal(1, await check.SigningKeyVersions.CountAsync(k => k.FiscalMemoryId == f.Scope.FiscalMemoryId));
    }

    [Phase09PostgresFact]
    public async Task Lost_provider_acknowledgement_retains_intent_and_recovers_same_key()
    {
        var f = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        var custody = new Phase09SigningKeyGenerationTests.Custody { LoseAcknowledgement = true };
        var factory = new Phase09SigningKeyGenerationTests.Factory();
        var service = Service(db, custody, factory);
        var request = Request(f);
        Assert.Equal(SigningGenerationStatus.RecoveryRequired, (await service.GenerateAsync(f.Token, request)).Status);
        var staged = await db.SigningKeyVersions.AsNoTracking().SingleAsync(k => k.FiscalMemoryId == f.Scope.FiscalMemoryId);
        Assert.Equal(1, staged.LifecycleState);
        Assert.Null(staged.PublicSpkiDer);
        Assert.Equal(5, (await db.SigningOperations.AsNoTracking()
            .SingleAsync(o => o.Id == staged.OriginOperationRecordId)).State);
        var recovered = await service.GenerateAsync(f.Token, request);
        Assert.Equal(SigningGenerationStatus.Replayed, recovered.Status);
        Assert.Equal(staged.Id, recovered.PublicKey!.KeyVersionId);
        Assert.Equal(1, factory.Calls);
    }

    [Phase09PostgresFact]
    public async Task Foreign_owner_stale_login_and_revoked_session_cannot_generate()
    {
        var a = await CreateFixtureAsync();
        var b = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(a.Options);
        var custody = new Phase09SigningKeyGenerationTests.Custody();
        var factory = new Phase09SigningKeyGenerationTests.Factory();
        var service = Service(db, custody, factory);
        Assert.Equal(SigningGenerationStatus.Forbidden, (await service.GenerateAsync(b.Token, Request(a))).Status);
        db.IdentityUserRoles.Add(new IdentityUserRole
        {
            UserId = b.Scope.CustomerUserId, Role = IdentityRoleNames.Level1, AssignedAtUtc = DateTime.UtcNow
        });
        db.IdentityMfaStates.Add(new IdentityMfaState
        {
            UserId = b.Scope.CustomerUserId, EncryptedSecret = "synthetic-only",
            EnabledAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        Assert.Equal(SigningGenerationStatus.Forbidden, (await service.GenerateAsync(b.Token, Request(a))).Status);
        await db.IdentitySessions.Where(s => s.UserId == a.Scope.CustomerUserId).ExecuteUpdateAsync(
            setters => setters.SetProperty(s => s.CreatedAtUtc, DateTime.UtcNow.AddMinutes(-6)));
        Assert.Equal(SigningGenerationStatus.Forbidden, (await service.GenerateAsync(a.Token, Request(a))).Status);
        await db.IdentitySessions.Where(s => s.UserId == a.Scope.CustomerUserId).ExecuteUpdateAsync(
            setters => setters.SetProperty(s => s.RevokedAtUtc, DateTime.UtcNow));
        Assert.Equal(SigningGenerationStatus.Unauthenticated, (await service.GenerateAsync(a.Token, Request(a))).Status);
        Assert.Equal(0, factory.Calls);
        Assert.False(await db.SigningKeyVersions.AnyAsync(k => k.CustomerUserId == a.Scope.CustomerUserId));
    }

    [Phase09PostgresFact]
    public async Task Revocation_after_custody_blocks_commit_then_fresh_owner_recovers_without_regeneration()
    {
        var f = await CreateFixtureAsync();
        await using var db = new ArginTaxPayerDbContext(f.Options);
        var custody = new Phase09SigningKeyGenerationTests.Custody();
        custody.AfterStage = async () =>
        {
            await using var revoke = new ArginTaxPayerDbContext(f.Options);
            await revoke.IdentitySessions.Where(s => s.UserId == f.Scope.CustomerUserId).ExecuteUpdateAsync(
                setters => setters.SetProperty(s => s.RevokedAtUtc, DateTime.UtcNow));
        };
        var factory = new Phase09SigningKeyGenerationTests.Factory();
        var service = Service(db, custody, factory);
        var request = Request(f);
        Assert.Equal(SigningGenerationStatus.Unauthenticated, (await service.GenerateAsync(f.Token, request)).Status);
        var key = await db.SigningKeyVersions.AsNoTracking().SingleAsync(k => k.FiscalMemoryId == f.Scope.FiscalMemoryId);
        Assert.Equal(1, key.LifecycleState);
        Assert.Null(key.PublicSpkiDer);
        var email = await db.IdentityUsers.Where(u => u.Id == f.Scope.CustomerUserId)
            .Select(u => u.NormalizedEmail).SingleAsync();
        var session = await new IdentitySessionService(db).LoginAsync(email, "Synthetic-signing-fixture-only-2026!");
        Assert.NotNull(session);
        var recovered = await service.GenerateAsync(session!.AccessToken, request);
        Assert.Equal(SigningGenerationStatus.Replayed, recovered.Status);
        Assert.Equal(key.Id, recovered.PublicKey!.KeyVersionId);
        Assert.Equal(1, factory.Calls);
    }
}
