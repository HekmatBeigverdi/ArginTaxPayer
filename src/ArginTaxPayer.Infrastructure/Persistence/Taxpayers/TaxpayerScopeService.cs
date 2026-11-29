using ArginTaxPayer.Infrastructure.Persistence.Identity;
using ArginTaxPayer.Infrastructure.Persistence.Parties;
using ArginTaxPayer.Domain.Taxpayers;
using ArginTaxPayer.Domain.Invoices;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ArginTaxPayer.Infrastructure.Persistence.Taxpayers;

public enum TaxpayerScopeDecision { Allowed, Unauthenticated, Forbidden, NotFound, Conflict, Invalid }
public sealed record ScopedTaxpayerResult(TaxpayerScopeDecision Decision, TaxpayerProfileView? Profile = null);
public sealed record ScopedRenameRequest(string? DisplayName, long ExpectedRevision);
public sealed record ScopedIdentifierRequest(string? Identifier, long ExpectedRevision);
public sealed record ScopedArchiveRequest(long ExpectedRevision);
public sealed record ScopedTaxpayerListResult(TaxpayerScopeDecision Decision, TaxpayerProfileView[]? Profiles = null);

/// <summary>
/// Re-evaluates the live session, active role and non-revoked grants in every DB query.
/// Caller-controlled taxpayer IDs never become implicit access grants.
/// </summary>
public sealed class TaxpayerScopeService(ArginTaxPayerDbContext db, IdentityAuthorizationService identity,
    ParticipantScopeService participantScope)
{
    public async Task<(TaxpayerScopeDecision Decision, Guid ActorId, bool Level1)> ResolveAsync(
        string? token, CancellationToken ct = default)
    {
        var id = await identity.CurrentUserIdAsync(token, ct);
        if (id is null) return (TaxpayerScopeDecision.Unauthenticated, Guid.Empty, false);
        var roles = await db.IdentityUsers.AsNoTracking().Where(u =>
            u.Id == id.Value && u.IsActive)
            .Select(u => new
            {
                Root = u.Roles.Any(r => r.Role == IdentityRoleNames.Level1),
                Delegate = u.Roles.Any(r => r.Role == IdentityRoleNames.Level2),
                Customer = u.Roles.Any(r => r.Role == IdentityRoleNames.Customer),
                Mfa = db.IdentityMfaStates.Any(m => m.UserId == u.Id && m.EnabledAtUtc != null)
            }).SingleOrDefaultAsync(ct);
        if (roles is null || !(roles.Customer || roles.Mfa && (roles.Root || roles.Delegate)))
            return (TaxpayerScopeDecision.Forbidden, Guid.Empty, false);
        return (TaxpayerScopeDecision.Allowed, id.Value, roles.Root);
    }

    /// <summary>One live SQL predicate for customer, Level1 and Level2 scope.
    /// Level1 has global customer access with current MFA; Level2 requires current
    /// commercial ownership for every read and mutation.</summary>
    private IQueryable<TaxpayerProfile> ScopedProfiles(Guid actorId) =>
        db.TaxpayerProfiles.Where(p => p.CustomerUserId.HasValue &&
            db.IdentityUsers.Any(customer => customer.Id == p.CustomerUserId &&
                customer.IsActive && customer.Roles.Any(r => r.Role == IdentityRoleNames.Customer) &&
                !customer.Roles.Any(r => r.Role == IdentityRoleNames.Level1 || r.Role == IdentityRoleNames.Level2)) &&
            db.IdentityUsers.Any(u => u.Id == actorId && u.IsActive &&
                (u.Id == p.CustomerUserId &&
                    u.Roles.Any(r => r.Role == IdentityRoleNames.Customer) &&
                    !u.Roles.Any(r => r.Role == IdentityRoleNames.Level1 || r.Role == IdentityRoleNames.Level2) ||
                 u.Id != p.CustomerUserId && db.IdentityMfaStates.Any(m => m.UserId == actorId && m.EnabledAtUtc != null) &&
                 (u.Roles.Any(r => r.Role == IdentityRoleNames.Level1) ||
                 db.CustomerCommercialOwners.Any(o => o.CustomerUserId == p.CustomerUserId &&
                      u.Roles.Any(r => r.Role == IdentityRoleNames.Level2) &&
                         o.PartnerLevel2UserId == actorId)))));

    public IQueryable<TaxpayerProfile> ScopedQuery(Guid actorId, bool level1) =>
        ScopedProfiles(actorId).AsNoTracking();

    public async Task<ScopedTaxpayerListResult> ListAsync(string? token, CancellationToken ct = default)
    {
        var principal = await ResolveAsync(token, ct);
        if (principal.Decision != TaxpayerScopeDecision.Allowed)
            return new(principal.Decision);
        var profiles = await ScopedQuery(principal.ActorId, principal.Level1)
            .Where(p => p.Status != TaxpayerStatus.Archived)
            .OrderBy(p => p.DisplayName).ThenBy(p => p.Id)
            .Select(p => new TaxpayerProfileView(p.Id, p.Kind, p.NormalizedIdentifier,
                p.DisplayName, p.Status, p.Revision)).ToArrayAsync(ct);
        return new(TaxpayerScopeDecision.Allowed, profiles);
    }

    public async Task<ScopedTaxpayerResult> GetAsync(
        string? token, Guid taxpayerId, CancellationToken ct = default)
    {
        var principal = await ResolveAsync(token, ct);
        if (principal.Decision != TaxpayerScopeDecision.Allowed)
            return new(principal.Decision);
        var profile = await ScopedQuery(principal.ActorId, principal.Level1)
            .Where(p => p.Id == taxpayerId)
            .Select(p => new TaxpayerProfileView(p.Id, p.Kind, p.NormalizedIdentifier,
                p.DisplayName, p.Status, p.Revision)).SingleOrDefaultAsync(ct);
        return profile is null ? new(TaxpayerScopeDecision.NotFound) :
            new(TaxpayerScopeDecision.Allowed, profile);
    }

    public Task<ScopedTaxpayerResult> ArchiveAsync(string? token, Guid taxpayerId,
        ScopedArchiveRequest? request, CancellationToken ct = default) =>
        ChangeArchiveStatusAsync(token, taxpayerId, request, TaxpayerStatus.Archived, ct);

    public Task<ScopedTaxpayerResult> RestoreAsync(string? token, Guid taxpayerId,
        ScopedArchiveRequest? request, CancellationToken ct = default) =>
        ChangeArchiveStatusAsync(token, taxpayerId, request, TaxpayerStatus.Active, ct);

    private async Task<ScopedTaxpayerResult> ChangeArchiveStatusAsync(
        string? token, Guid taxpayerId, ScopedArchiveRequest? request,
        TaxpayerStatus target, CancellationToken ct)
    {
        var actorId = await identity.CurrentUserIdAsync(token, ct);
        if (actorId is null) return new(TaxpayerScopeDecision.Unauthenticated);
        if (taxpayerId == Guid.Empty || request is null || request.ExpectedRevision < 1)
            return new(TaxpayerScopeDecision.Invalid);
        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                if (await identity.CurrentUserIdAsync(token, ct) != actorId)
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Unauthenticated);
                var scoped = ScopedCommandQuery(actorId.Value, false).Where(p => p.Id == taxpayerId);
                var taxpayer = await scoped.AsNoTracking().SingleOrDefaultAsync(ct);
                if (taxpayer?.CustomerUserId is not { } customerId ||
                    !await participantScope.CanManageAsync(actorId.Value, customerId, ct))
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Forbidden);
                if (taxpayer.Revision != request.ExpectedRevision ||
                    (target == TaxpayerStatus.Active && taxpayer.Status != TaxpayerStatus.Archived) ||
                    !TaxpayerLifecyclePolicy.CanTransition(taxpayer.Status, target))
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);

                var now = DateTime.UtcNow;
                var changed = await scoped
                    .Where(p => p.Revision == request.ExpectedRevision && p.Status == taxpayer.Status)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, target)
                        .SetProperty(p => p.Revision, p => p.Revision + 1)
                        .SetProperty(p => p.UpdatedAtUtc, now), ct);
                if (changed != 1) return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
                db.TaxpayerProfileChanges.Add(new TaxpayerProfileChange
                {
                    Id = Guid.NewGuid(), TaxpayerId = taxpayerId, ActorUserId = actorId.Value,
                    FromRevision = taxpayer.Revision, ToRevision = taxpayer.Revision + 1,
                    PriorDisplayName = taxpayer.DisplayName, NewDisplayName = taxpayer.DisplayName,
                    PriorNormalizedIdentifier = taxpayer.NormalizedIdentifier,
                    NewNormalizedIdentifier = taxpayer.NormalizedIdentifier,
                    PriorStatus = taxpayer.Status, NewStatus = target, ChangedAtUtc = now
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Allowed, new TaxpayerProfileView(
                    taxpayerId, taxpayer.Kind, taxpayer.NormalizedIdentifier, taxpayer.DisplayName,
                    target, taxpayer.Revision + 1));
            });
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            db.ChangeTracker.Clear();
            return new(TaxpayerScopeDecision.Conflict);
        }
    }

    /// <summary>
    /// Delegate can edit only a non-identity display name, not legal identifier,
    /// taxpayer status, fiscal-memory bindings or any subscription/authority data.
    /// Live grant scope is part of the atomic SQL UPDATE predicate.
    /// </summary>
    public async Task<ScopedTaxpayerResult> RenameAsync(
        string? token, Guid taxpayerId, ScopedRenameRequest? request, CancellationToken ct = default)
    {
        var actor = await ResolveAsync(token, ct);
        if (actor.Decision != TaxpayerScopeDecision.Allowed) return new(actor.Decision);
        if (request is null || request.ExpectedRevision < 1 ||
            string.IsNullOrWhiteSpace(request.DisplayName))
            return new(TaxpayerScopeDecision.Invalid);
        var name = request.DisplayName.Trim().Normalize(System.Text.NormalizationForm.FormC);
        if (name.Length > 256 || name.Any(char.IsControl))
            return new(TaxpayerScopeDecision.Invalid);

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
            // Serializable checks prevent a former partner's edit from committing
            // using a grant that changed concurrently in another transaction.
            await using var tx = await db.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.Serializable, ct);
            var ownerId = await db.TaxpayerProfiles.AsNoTracking()
                .Where(p => p.Id == taxpayerId).Select(p => p.CustomerUserId).SingleOrDefaultAsync(ct);
            if (ownerId is null || !await participantScope.CanManageAsync(actor.ActorId, ownerId.Value, ct))
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Forbidden);
            var previous = await ScopedQuery(actor.ActorId, actor.Level1).Where(p => p.Id == taxpayerId)
                .Select(p => new { p.Kind, p.NormalizedIdentifier, p.DisplayName, p.Status, p.Revision })
                .SingleOrDefaultAsync(ct);
            if (previous is null) return new ScopedTaxpayerResult(TaxpayerScopeDecision.NotFound);
            if (previous.Revision != request.ExpectedRevision)
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
            if (previous.DisplayName == name || previous.Status == TaxpayerStatus.Archived)
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Invalid);
            var now = DateTime.UtcNow;
            // Recheck current authorization inside same transaction and enforce current grant
            // on UPDATE. No check-then-act unscoped taxpayer mutation is permitted.
            var current = await ResolveAsync(token, ct);
            if (current.Decision != TaxpayerScopeDecision.Allowed ||
                current.ActorId != actor.ActorId)
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Forbidden);
            if (!await participantScope.CanManageAsync(actor.ActorId, ownerId.Value, ct))
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Forbidden);
            var updated = await ScopedCommandQuery(actor.ActorId, current.Level1)
                .Where(p => p.Id == taxpayerId && p.Revision == request.ExpectedRevision &&
                    p.Status == previous.Status && p.DisplayName == previous.DisplayName)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.DisplayName, name)
                    .SetProperty(p => p.Revision, p => p.Revision + 1)
                    .SetProperty(p => p.UpdatedAtUtc, now), ct);
            if (updated != 1)
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
            db.TaxpayerProfileChanges.Add(new TaxpayerProfileChange
            {
                Id = Guid.NewGuid(), TaxpayerId = taxpayerId, ActorUserId = actor.ActorId,
                FromRevision = previous.Revision, ToRevision = previous.Revision + 1,
                PriorDisplayName = previous.DisplayName, NewDisplayName = name,
                PriorStatus = previous.Status, NewStatus = previous.Status,
                ChangedAtUtc = now
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ScopedTaxpayerResult(TaxpayerScopeDecision.Allowed,
                new TaxpayerProfileView(taxpayerId, previous.Kind, previous.NormalizedIdentifier,
                    name, previous.Status, previous.Revision + 1));
            });
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            db.ChangeTracker.Clear();
            return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.SerializationFailure })
        {
            db.ChangeTracker.Clear();
            return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
        }
    }

    public async Task<ScopedTaxpayerResult> ChangeIdentifierAsync(
        string? token, Guid taxpayerId, ScopedIdentifierRequest? request, CancellationToken ct = default)
    {
        var actor = await ResolveAsync(token, ct);
        if (actor.Decision != TaxpayerScopeDecision.Allowed) return new(actor.Decision);
        if (request is null || request.ExpectedRevision < 1 || taxpayerId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Identifier))
            return new(TaxpayerScopeDecision.Invalid);
        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, ct);
                var previous = await ScopedQuery(actor.ActorId, actor.Level1)
                    .Where(p => p.Id == taxpayerId)
                    .Select(p => new { p.CustomerUserId, p.Kind, p.NormalizedIdentifier,
                        p.DisplayName, p.Status, p.Revision })
                    .SingleOrDefaultAsync(ct);
                if (previous is null || previous.CustomerUserId is null)
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.NotFound);
                if (!await participantScope.CanManageAsync(actor.ActorId, previous.CustomerUserId.Value, ct))
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Forbidden);
                if (previous.Revision != request.ExpectedRevision || previous.Status == TaxpayerStatus.Archived)
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
                if (!IranianTaxpayerIdentifier.TryNormalize(previous.Kind, request.Identifier, out var identifier))
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Invalid);
                if (identifier == previous.NormalizedIdentifier)
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Invalid);
                if (await db.TaxpayerProfiles.AnyAsync(p => p.Id != taxpayerId &&
                    p.CustomerUserId == previous.CustomerUserId && p.Kind == previous.Kind &&
                    p.NormalizedIdentifier == identifier, ct))
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
                if (await db.InvoiceDocuments.AnyAsync(i => i.TaxpayerId == taxpayerId &&
                    i.State != InvoiceLifecycleState.Draft, ct))
                    return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
                var now = DateTime.UtcNow;
                var changed = await ScopedCommandQuery(actor.ActorId, actor.Level1)
                    .Where(p => p.Id == taxpayerId && p.Revision == request.ExpectedRevision &&
                        p.NormalizedIdentifier == previous.NormalizedIdentifier && p.Status == previous.Status)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.NormalizedIdentifier, identifier)
                        .SetProperty(p => p.Revision, p => p.Revision + 1)
                        .SetProperty(p => p.UpdatedAtUtc, now), ct);
                if (changed != 1) return new ScopedTaxpayerResult(TaxpayerScopeDecision.Conflict);
                db.TaxpayerProfileChanges.Add(new TaxpayerProfileChange
                {
                    Id = Guid.NewGuid(), TaxpayerId = taxpayerId, ActorUserId = actor.ActorId,
                    FromRevision = previous.Revision, ToRevision = previous.Revision + 1,
                    PriorDisplayName = previous.DisplayName, NewDisplayName = previous.DisplayName,
                    PriorNormalizedIdentifier = previous.NormalizedIdentifier,
                    NewNormalizedIdentifier = identifier,
                    PriorStatus = previous.Status, NewStatus = previous.Status, ChangedAtUtc = now
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new ScopedTaxpayerResult(TaxpayerScopeDecision.Allowed,
                    new TaxpayerProfileView(taxpayerId, previous.Kind, identifier,
                        previous.DisplayName, previous.Status, previous.Revision + 1));
            });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return new(TaxpayerScopeDecision.Conflict);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            db.ChangeTracker.Clear();
            return new(TaxpayerScopeDecision.Conflict);
        }
    }

    /// <summary>
    /// Server-enforced predicate for future mutations. Use inside the same SQL
    /// UPDATE/transaction; do NOT authorize once then perform an unscoped write.
    /// </summary>
    public IQueryable<TaxpayerProfile> ScopedCommandQuery(Guid actorId, bool level1) =>
        ScopedProfiles(actorId);
}
