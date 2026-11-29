using ArginTaxPayer.Application.Signing;
using ArginTaxPayer.Domain.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace ArginTaxPayer.Infrastructure.Persistence.Signing;

public sealed record SigningImportOnboardingState(SigningGenerationStatus Status,
    bool FreshLogin = false, Guid? OperationId = null, bool HasKey = false,
    string? FingerprintSha256 = null, short? LifecycleState = null,
    bool RecoveryAvailable = false, bool ReplacementApproved = false,
    Guid? GenerationOperationId = null, bool CanManagePrivateKey = false,
    bool CanReplaceWithoutReview = false, bool ReplacementReviewAvailable = false);

public sealed partial class EfSigningOperationRepository
{
    // Change requests need owner authorization, but do not depend on the import onboarding workflow.
    public async Task<Guid?> AuthorizeOwnerAsync(string? bearer, Guid taxpayerId,
        Guid memoryId, CancellationToken ct = default)
    {
        var actor = await identity.CurrentUserIdAsync(bearer, ct);
        if (actor is null) return null;
        var owner = await CustomerOwnerAsync(taxpayerId, ct);
        if (owner is null) return null;
        var scope = new SigningScope(owner.Value, taxpayerId, memoryId);
        return await AuthorizeAsync(bearer, scope, true, ct) is not null ? actor : null;
    }

    internal Task<SubscriptionPlanKind?> ReadActivePlanKindAsync(Guid customerId, DateTime now, CancellationToken ct) =>
        db.CustomerSubscriptions.AsNoTracking()
            .Where(s => s.CustomerUserId == customerId && s.State == SubscriptionLifecycle.Active &&
                s.ActivatedAtUtc <= now && s.ExpiresAtUtc > now)
            .OrderByDescending(s => s.ActivatedAtUtc).ThenByDescending(s => s.Id)
            .Select(s => (SubscriptionPlanKind?)s.Kind).FirstOrDefaultAsync(ct);

    private async Task<bool> CanReplaceWithoutReviewAsync(SigningScope scope, Guid actor, DateTime now, CancellationToken ct) =>
        actor == scope.CustomerUserId &&
        await ReadActivePlanKindAsync(scope.CustomerUserId, now, ct) == SubscriptionPlanKind.Quantity;

    public Task<SigningImportOnboardingState> ReadImportOnboardingAsync(
        string? bearer, Guid taxpayerId, Guid memoryId, CancellationToken ct = default) =>
        ReadImportOnboardingCoreAsync(bearer, taxpayerId, memoryId, true, ct);

    public Task<SigningImportOnboardingState> ReadImportOnboardingForViewerAsync(
        string? bearer, Guid taxpayerId, Guid memoryId, CancellationToken ct = default) =>
        ReadImportOnboardingCoreAsync(bearer, taxpayerId, memoryId, false, ct);

    private async Task<SigningImportOnboardingState> ReadImportOnboardingCoreAsync(
        string? bearer, Guid taxpayerId, Guid memoryId, bool ownerOnly, CancellationToken ct)
    {
        var actor = await identity.CurrentUserIdAsync(bearer, ct);
        if (actor is null) return new(SigningGenerationStatus.Unauthenticated);
        var owner = await CustomerOwnerAsync(taxpayerId, ct);
        if (owner is null) return new(SigningGenerationStatus.NotFound);
        var scope = new SigningScope(owner.Value, taxpayerId, memoryId);
        if (await AuthorizeAsync(bearer, scope, ownerOnly, ct) is null)
            return new(SigningGenerationStatus.Forbidden);
        var now = DateTime.UtcNow;
        var canManage = actor.Value == owner.Value;
        var plan = canManage ? await ReadActivePlanKindAsync(owner.Value, now, ct) : null;
        var fresh = canManage && await RecentLoginAsync(bearer, actor.Value, now, ct) is not null;
        var key = await db.SigningKeyVersions.AsNoTracking()
            .Where(k => k.CustomerUserId == owner.Value && k.TaxpayerId == taxpayerId && k.FiscalMemoryId == memoryId)
            .Where(k => k.LifecycleState == 2 || k.LifecycleState == 4)
            .OrderByDescending(k => k.VersionNumber).FirstOrDefaultAsync(ct);
        // Recover a claimed operation after a refresh/timeout; never allocate a replacement.
        var pendingKey = await db.SigningKeyVersions.AsNoTracking()
            .Where(k => k.CustomerUserId == owner.Value && k.TaxpayerId == taxpayerId &&
                k.FiscalMemoryId == memoryId && k.LifecycleState == 1)
            .OrderByDescending(k => k.VersionNumber).FirstOrDefaultAsync(ct);
        var originId = pendingKey?.OriginOperationRecordId;
        var operation = pendingKey is null ? null : await db.SigningOperations.AsNoTracking()
            .Where(o => o.CustomerUserId == owner.Value && o.TaxpayerId == taxpayerId &&
                o.FiscalMemoryId == memoryId && o.Id == originId)
            .OrderByDescending(o => o.CreatedAtUtc).FirstOrDefaultAsync(ct);
        var recoveryAvailable = pendingKey is not null &&
            operation is { State: 5, OperationKind: 2, SafeErrorCode: "PROVIDER_OUTCOME_UNKNOWN" } &&
            await db.DbSigningKeyEnvelopes.AsNoTracking().AnyAsync(e =>
                e.KeyVersionId == pendingKey.Id && e.CustomerUserId == owner.Value &&
                e.TaxpayerId == taxpayerId && e.FiscalMemoryId == memoryId &&
                e.OriginOperationRecordId == operation.Id, ct);
        var replacementApproved = canManage && key is { LifecycleState: 2 or 4 } &&
            await db.SigningChangeRequests.AsNoTracking().AnyAsync(r =>
                r.CustomerUserId == owner.Value && r.TaxpayerId == taxpayerId &&
                r.FiscalMemoryId == memoryId && (r.Kind == 2 || r.Kind == 3) && r.State == 2 &&
                r.CurrentKeyVersionId == key.Id && r.ExpectedKeyRevision == key.Revision &&
                r.ExpiresAtUtc > now &&
                r.ConsumedAtUtc == null && r.ConsumedByOperationRecordId == null, ct);
        return new(SigningGenerationStatus.Replayed, fresh, operation?.OperationKind == 2 ? operation.OperationId : null,
            key is not null, key?.PublicFingerprintSha256, key?.LifecycleState,
            recoveryAvailable, replacementApproved,
            operation is { OperationKind: 1, State: 5 } ? operation.OperationId : null,
            canManage, plan == SubscriptionPlanKind.Quantity,
            plan is { } kind && SubscriptionBindingPolicy.IsSingleTaxpayer(kind));
    }
}
