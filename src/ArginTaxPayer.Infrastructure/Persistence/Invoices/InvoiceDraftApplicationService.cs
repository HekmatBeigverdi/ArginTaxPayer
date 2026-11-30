using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ArginTaxPayer.Domain.Invoices;
using ArginTaxPayer.Infrastructure.Persistence.Taxpayers;
using ArginTaxPayer.Infrastructure.Persistence.Parties;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using System.Data;

namespace ArginTaxPayer.Infrastructure.Persistence.Invoices;

public enum InvoiceApiDecision
{
    Success, Unauthenticated, Forbidden, NotFound, Invalid, Conflict
}

public sealed record CreateInvoiceDraftRequest(
    DateTime IssueDateUtc, string SellerDisplayName, string? BuyerDisplayName, Guid? BuyerPartyId = null);

public sealed record InvoiceDraftView(
    Guid Id, Guid CustomerUserId, Guid TaxpayerId,
    long Revision, string State, string Subject, DateTime IssueDateUtc,
    DateTime UpdatedAtUtc, string? Kind = null, int? LastCompletedStep = null,
    string? ReviewState = null, string? SystemCode = null,
    string? SellerName = null, string? BuyerName = null, string? AuthorityStatus = null,
    Guid? EffectiveInvoiceId = null, bool CorrectionInProgress = false, bool CanDelete = false,
    long? BusinessInvoiceSerial = null, decimal? AmountRial = null);

public sealed record InvoiceDraftResult(InvoiceApiDecision Decision,
    InvoiceDraftView? Invoice = null);

/// <summary>
/// Phase07 safe application orchestration. Trusted live session and taxpayer
/// authorization are re-evaluated for every operation; no caller-provided
/// customer identity is accepted. Never issues or transmits tax invoices.
/// </summary>
public sealed class InvoiceDraftApplicationService(
    ArginTaxPayerDbContext db, TaxpayerScopeService scope,
    EfInvoiceAtomicWriter writer)
{
    private static readonly JsonSerializerOptions OverviewJsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record OverviewFinancialFields(long? BusinessInvoiceSerial, InvoiceEntryLine[]? Lines,
        decimal? OtherTaxAndLegalFeesRial, OverviewFinancialSummary? FinancialSummary);

    private sealed record OverviewFinancialSummary(decimal? PreviewGrandTotalRial);

    private sealed record BusinessSerialAssignment(Guid WorkspaceId, Guid TaxpayerId, long Serial);

    private async Task<(InvoiceApiDecision Decision, Guid CustomerId)> AuthorizeAsync(
        string? token, Guid taxpayerId, CancellationToken ct)
    {
        var actor = await scope.ResolveAsync(token, ct);
        if (actor.Decision == TaxpayerScopeDecision.Unauthenticated)
            return (InvoiceApiDecision.Unauthenticated, Guid.Empty);
        if (actor.Decision != TaxpayerScopeDecision.Allowed)
            return (InvoiceApiDecision.Forbidden, Guid.Empty);

        // SQL scope predicate checks live user role, MFA and current ownership.
        var owner = await scope.ScopedQuery(actor.ActorId, actor.Level1)
            .Where(p => p.Id == taxpayerId)
            .Select(p => p.CustomerUserId)
            .SingleOrDefaultAsync(ct);

        if (owner is null || owner == Guid.Empty)
            return (InvoiceApiDecision.NotFound, Guid.Empty);
        return (InvoiceApiDecision.Success, owner.Value);
    }

    public async Task<InvoiceApiDecision> DeleteAsync(string? token, Guid taxpayerId,
        Guid invoiceId, long expectedRevision, CancellationToken ct)
    {
        if (invoiceId == Guid.Empty || expectedRevision < 1)
            return InvoiceApiDecision.Invalid;

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                var access = await AuthorizeAsync(token, taxpayerId, ct);
                if (access.Decision != InvoiceApiDecision.Success) return access.Decision;
                var owner = access.CustomerId;

                // Use the same rows as save, promotion, and dispatch preparation.
                var args = new (string, object)[] { ("id", invoiceId), ("owner", owner), ("taxpayer", taxpayerId) };
                var connection = db.Database.GetDbConnection();
                var transaction = tx.GetDbTransaction();
                await Phase18ProductionInvoicePreparationService.Scalar(connection, transaction, """
SELECT id FROM invoice_entry_workspaces
WHERE id=@id AND customer_user_id=@owner AND taxpayer_id=@taxpayer FOR UPDATE
""", ct, args);
                await Phase18ProductionInvoicePreparationService.Scalar(connection, transaction, """
SELECT id FROM invoice_documents
WHERE id=@id AND customer_user_id=@owner AND taxpayer_id=@taxpayer FOR UPDATE
""", ct, args);
                // Read eligibility after the locks, so a retry workspace or
                // review that just committed is visible before marking deletion.
                var currentAccess = await AuthorizeAsync(token, taxpayerId, ct);
                if (currentAccess.Decision != InvoiceApiDecision.Success) return currentAccess.Decision;
                if (currentAccess.CustomerId != owner) return InvoiceApiDecision.Conflict;
                if (!await db.CustomerTaxpayerMemberships.AnyAsync(m => m.TaxpayerId == taxpayerId &&
                    m.CustomerUserId == owner && m.UnlinkedAtUtc == null, ct))
                    return InvoiceApiDecision.Forbidden;

                var documents = db.InvoiceDocuments.Where(d => d.Id == invoiceId &&
                    d.CustomerUserId == owner && d.TaxpayerId == taxpayerId);
                var workspaces = db.InvoiceEntryWorkspaces.Where(w => w.Id == invoiceId &&
                    w.CustomerUserId == owner && w.TaxpayerId == taxpayerId);
                var documentRevision = await documents.Select(d => (long?)d.Revision).SingleOrDefaultAsync(ct);
                var workspaceRevision = await workspaces.Select(w => (long?)w.Revision).SingleOrDefaultAsync(ct);
                if (documentRevision is null && workspaceRevision is null) return InvoiceApiDecision.NotFound;
                var returnedDraft = workspaceRevision is not null &&
                    await workspaces.AnyAsync(w => InvoiceJsonFields.Text(w.DraftJson, "BulkImportKey") ==
                        "unsent-return:" + invoiceId.ToString("N"), ct);
                var displayedRevision = returnedDraft ? workspaceRevision : documentRevision ?? workspaceRevision;
                if (displayedRevision != expectedRevision ||
                    (await InvoiceDeletionEligibility.ReadAsync(db, [invoiceId], [owner], [taxpayerId], ct)).Length == 0)
                    return InvoiceApiDecision.Conflict;

                var deletedAt = DateTime.UtcNow;
                await documents.ExecuteUpdateAsync(set => set
                    .SetProperty(d => d.DeletedAtUtc, deletedAt)
                    .SetProperty(d => d.Revision, d => d.Revision + 1), ct);
                await workspaces.ExecuteUpdateAsync(set => set
                    .SetProperty(w => w.DeletedAtUtc, deletedAt)
                    .SetProperty(w => w.Revision, w => w.Revision + 1), ct);
                await InvoiceBusinessSerialSequence.ReleaseAsync(connection, transaction,
                    taxpayerId, invoiceId, ct);
                await tx.CommitAsync(ct);
                return InvoiceApiDecision.Success;
            });
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.SerializationFailure
            or PostgresErrorCodes.DeadlockDetected)
        {
            return InvoiceApiDecision.Conflict;
        }
    }

    public async Task<InvoiceDraftResult> CreateAsync(
        string? token, Guid taxpayerId, CreateInvoiceDraftRequest? input,
        CancellationToken ct = default)
    {
        var access = await AuthorizeAsync(token, taxpayerId, ct);
        if (access.Decision != InvoiceApiDecision.Success)
            return new(access.Decision);

        if (input is null || input.BuyerPartyId is null ||
            input.BuyerPartyId == Guid.Empty || input.IssueDateUtc.Kind != DateTimeKind.Utc ||
            !ValidName(input.SellerDisplayName) ||
            input.BuyerDisplayName is not null && !ValidName(input.BuyerDisplayName))
            return new(InvoiceApiDecision.Invalid);

        var seller = await db.TaxpayerProfiles.AsNoTracking()
            .Where(x => x.Id == taxpayerId && x.CustomerUserId == access.CustomerId &&
                x.Status == ArginTaxPayer.Domain.Taxpayers.TaxpayerStatus.Active)
            .Select(x => x.DisplayName).SingleOrDefaultAsync(ct);
        if (seller is null) return new(InvoiceApiDecision.NotFound);
        // Seller is always the selected taxpayer. It must never be edited
        // independently of its fiscal taxpayer identity.
        if (input.SellerDisplayName != seller) return new(InvoiceApiDecision.Invalid);
        string? buyer = null;
        if (input.BuyerPartyId is { } buyerId && buyerId != Guid.Empty)
        {
            buyer = await (from link in db.CustomerPartyLinks.AsNoTracking()
                join party in db.Parties.AsNoTracking() on link.PartyId equals party.Id
                where link.CustomerUserId == access.CustomerId &&
                    link.UnlinkedAtUtc == null && party.Id == buyerId &&
                    party.Status == PartyStatus.Active
                select party.DisplayName).SingleOrDefaultAsync(ct);
            if (buyer is null || buyer != input.BuyerDisplayName)
                return new(InvoiceApiDecision.Invalid);
        }
        else if (input.BuyerDisplayName is not null)
            return new(InvoiceApiDecision.Invalid);

        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        // This invokes real Domain identity/date validation and serializes
        // server-owned fields, not a client-supplied lifecycle or tax ID.
        var aggregate = InvoiceAggregate.CreateDraft(
            id, access.CustomerId, taxpayerId, null, now,
            input.IssueDateUtc,
            new InvoicePartySnapshot(null, seller),
            buyer is null ? null :
                new InvoicePartySnapshot(null, buyer));

        var snapshot = JsonSerializer.Serialize(new
        {
            id = aggregate.Id,
            customerUserId = aggregate.CustomerUserId,
            taxpayerId = aggregate.TaxpayerId,
            revision = aggregate.Revision,
            state = (int)aggregate.State,
            subject = (int)aggregate.SubjectSelection.Subject,
            issueDateUtc = aggregate.IssueDateUtc,
            seller = aggregate.Seller.DisplayName,
            buyerPartyId = input.BuyerPartyId,
            buyer = aggregate.Buyer?.DisplayName,
            lines = Array.Empty<object>()
        });
        // Scoped IDs must be acquired from authorized query above. The
        // application makes no claims of legal invoice-rule readiness.
        var created = await writer.CreateDraftAsync(id, access.CustomerId,
            taxpayerId, input.IssueDateUtc, snapshot, now, ct);
        return created
            ? new(InvoiceApiDecision.Success, View(
                new StoredInvoice {
                    Id = id, CustomerUserId = access.CustomerId,
                    TaxpayerId = taxpayerId, Revision = 1,
                    State = InvoiceLifecycleState.Draft,
                    Subject = InvoiceSubject.Original,
                    IssueDateUtc = input.IssueDateUtc, UpdatedAtUtc = now
                }))
            : new(InvoiceApiDecision.Conflict);
    }

    public async Task<InvoiceDraftResult> GetAsync(
        string? token, Guid taxpayerId, Guid invoiceId,
        CancellationToken ct = default)
    {
        var access = await AuthorizeAsync(token, taxpayerId, ct);
        if (access.Decision != InvoiceApiDecision.Success)
            return new(access.Decision);
        invoiceId=await RejectedInvoiceReplacementQuery.ResolveAsync(db,access.CustomerId,
            taxpayerId,invoiceId,ct);
        var invoice = await db.InvoiceDocuments.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == invoiceId &&
                x.TaxpayerId == taxpayerId &&
                x.CustomerUserId == access.CustomerId, ct);
        if(invoice is null)return new(InvoiceApiDecision.NotFound);
        var codes=await RejectedInvoiceReplacementQuery.ReadEffectiveSystemCodesAsync(db,
            [invoice.Id],[access.CustomerId],[taxpayerId],ct);
        return new(InvoiceApiDecision.Success,View(invoice) with {
            SystemCode=codes.GetValueOrDefault(invoice.Id)});
    }

    public async Task<(InvoiceApiDecision Decision, InvoiceDraftView[] Data)> ListAsync(
        string? token, Guid taxpayerId, CancellationToken ct = default)
    {
        var access = await AuthorizeAsync(token, taxpayerId, ct);
        if (access.Decision != InvoiceApiDecision.Success)
            return (access.Decision, Array.Empty<InvoiceDraftView>());
        var replaced=db.Database.SqlQueryRaw<Guid>("SELECT predecessor_invoice_id AS \"Value\" FROM invoice_successful_rejection_replacements");
        var sandboxCorrectionDrafts=db.Database.SqlQueryRaw<Guid>("SELECT workspace_id AS \"Value\" FROM sandbox_invoice_correction_drafts");
        var pendingRejectedSuccessors=db.Database.SqlQueryRaw<Guid>("""
SELECT r.successor_invoice_id AS "Value"
FROM invoice_rejection_replacements r
WHERE NOT EXISTS(
 SELECT 1 FROM invoice_successful_rejection_replacements s
 WHERE s.successor_invoice_id=r.successor_invoice_id)
""");
        var invoices = await db.InvoiceDocuments.AsNoTracking()
            .Where(x => x.CustomerUserId == access.CustomerId &&
                x.TaxpayerId == taxpayerId && !replaced.Contains(x.Id) &&
                !sandboxCorrectionDrafts.Contains(x.Id) && !pendingRejectedSuccessors.Contains(x.Id))
            .OrderByDescending(x => x.UpdatedAtUtc)
            .ThenBy(x => x.Id)
            .Take(100)
            .ToArrayAsync(ct);
        var codes=await RejectedInvoiceReplacementQuery.ReadEffectiveSystemCodesAsync(db,
            invoices.Select(x=>x.Id).ToArray(),[access.CustomerId],[taxpayerId],ct);
        return (InvoiceApiDecision.Success, invoices.Select(x=>View(x) with {
            SystemCode=codes.GetValueOrDefault(x.Id)}).ToArray());
    }

    /// <summary>Read all visible invoices, optionally scoped to one customer or taxpayer.</summary>
    public async Task<(InvoiceApiDecision Decision, InvoiceDraftView[] Data)> ListVisibleAsync(
        string? token, Guid? customerId, Guid? taxpayerId,
        int page = 1, int pageSize = 50, CancellationToken ct = default,
        string? reviewState = null, string? search = null)
    {
        if (page < 1 || pageSize is < 1 or > 100 || page > 100000 ||
            search is { Length: > 128 } ||
            reviewState is not null && reviewState is not
                ("Draft" or "InReview" or "ChangesRequested" or "Approved" or "WorkingDraft"))
            return (InvoiceApiDecision.Invalid, []);
        var principal = await scope.ResolveAsync(token, ct);
        if (principal.Decision == TaxpayerScopeDecision.Unauthenticated)
            return (InvoiceApiDecision.Unauthenticated, []);
        if (principal.Decision != TaxpayerScopeDecision.Allowed)
            return (InvoiceApiDecision.Forbidden, []);

        // The scoped taxpayer SQL predicate independently enforces the live
        // customer relationship and current Level2 ownership / MFA. No client
        // supplied customer ID can extend its reach.
        var allowed = scope.ScopedQuery(principal.ActorId, principal.Level1)
            .Select(x => x.Id);
        var replaced=db.Database.SqlQueryRaw<Guid>("SELECT predecessor_invoice_id AS \"Value\" FROM invoice_successful_rejection_replacements");
        // Keep an in-flight rejected-invoice replacement under its predecessor's
        // human identifier. Once the authority confirms it, the existing
        // successful-replacement projection displays the successor as effective.
        var pendingRejectedSuccessors=db.Database.SqlQueryRaw<Guid>("""
SELECT r.successor_invoice_id AS "Value"
FROM invoice_rejection_replacements r
WHERE NOT EXISTS(
 SELECT 1 FROM invoice_successful_rejection_replacements s
 WHERE s.successor_invoice_id=r.successor_invoice_id)
""");
        // Sandbox correction drafts can be frozen into invoice_documents by the
        // normal internal-snapshot flow. Keep those linked documents attached to
        // their rejected predecessor in the register as well as while editable.
        var sandboxCorrectionDrafts=db.Database.SqlQueryRaw<Guid>("SELECT workspace_id AS \"Value\" FROM sandbox_invoice_correction_drafts");
        // A rejected original's editable correction workspace is a draft attached
        // to that invoice, not another invoice row. It is opened through the
        // predecessor's "return to draft" action and must not appear as a second
        // invoice row with its workspace-only system code while the predecessor
        // remains the root record.
        var rejectedCorrectionDrafts=db.Database.SqlQueryRaw<Guid>("""
SELECT workspace_id AS "Value" FROM sandbox_invoice_correction_drafts
UNION
SELECT successor_invoice_id AS "Value" FROM invoice_rejection_replacements
""");
        // Legal successor documents remain immutable, but the workspace overview
        // displays exactly one row for the root chain, before pagination.
        var legalSuccessors=db.Database.SqlQueryRaw<Guid>("""
SELECT successor_invoice_id AS "Value"
FROM sandbox_invoice_legal_relations
UNION
SELECT successor_invoice_id AS "Value"
FROM authority_invoice_legal_relations
""");
        // Show the same-ID workspace only until its current revision is frozen again.
        var returnedUnsentDrafts = ReturnedUnsentInvoiceDraftQuery.Read(db);
        // Hide old accidental copy workspaces created by the prior implementation.
        var obsoleteUnsentCopies = db.Database.SqlQueryRaw<Guid>("""
SELECT id AS "Value" FROM invoice_entry_workspaces
WHERE draft_json->>'BulkImportKey' LIKE 'unsent-return:%'
 AND draft_json->>'BulkImportKey' <> 'unsent-return:' || replace(id::text,'-','')
""");
        var documents = db.InvoiceDocuments.AsNoTracking()
            .Where(x => allowed.Contains(x.TaxpayerId) && !legalSuccessors.Contains(x.Id)
                && !replaced.Contains(x.Id) && !pendingRejectedSuccessors.Contains(x.Id)
                && !sandboxCorrectionDrafts.Contains(x.Id)
                && !returnedUnsentDrafts.Contains(x.Id))
            .Select(x => new {
                x.Id, x.CustomerUserId, x.TaxpayerId, x.Revision,
                x.IssueDateUtc, x.UpdatedAtUtc,
                Lifecycle = (int?)x.State, SubjectValue = (int?)x.Subject,
                Source = 0, Step = (int?)null,
                Review = db.InvoiceReviews.Where(v => v.InvoiceId == x.Id &&
                    v.CustomerUserId == x.CustomerUserId && v.TaxpayerId == x.TaxpayerId)
                    .Select(v => (int?)v.State).FirstOrDefault()
            });
        var working = db.InvoiceEntryWorkspaces.AsNoTracking()
            .Where(x => allowed.Contains(x.TaxpayerId) &&
                !rejectedCorrectionDrafts.Contains(x.Id) &&
                !db.InvoiceDocuments.Any(d => d.Id == x.Id &&
                    d.TaxpayerId == x.TaxpayerId && d.CustomerUserId == x.CustomerUserId) ||
                allowed.Contains(x.TaxpayerId) && returnedUnsentDrafts.Contains(x.Id))
            .Select(x => new {
                x.Id, x.CustomerUserId, x.TaxpayerId, x.Revision,
                x.IssueDateUtc, x.UpdatedAtUtc,
                Lifecycle = (int?)null, SubjectValue = (int?)null,
                Source = 1, Step = (int?)x.LastCompletedStep, Review = (int?)null
            });
        var query = documents.Concat(working);
        if (customerId.HasValue)
            query = query.Where(x => x.CustomerUserId == customerId.Value);
        if (taxpayerId.HasValue)
            query = query.Where(x => x.TaxpayerId == taxpayerId.Value);
        if (reviewState is not null)
            query = reviewState == "WorkingDraft"
                ? query.Where(x => x.Source == 1 &&
                    db.InvoiceEntryWorkspaces.Any(w => w.Id == x.Id &&
                        (InvoiceJsonFields.Text(w.DraftJson,"InternalReviewState") == null ||
                         InvoiceJsonFields.Text(w.DraftJson,"InternalReviewState") == "Draft")))
                : query.Where(x => x.Source == 0 &&
                    (x.Review ?? 1) == (reviewState == "Draft" ? 1 :
                     reviewState == "InReview" ? 2 :
                     reviewState == "ChangesRequested" ? 3 : 4) ||
                    x.Source == 1 && db.InvoiceEntryWorkspaces.Any(w => w.Id == x.Id &&
                        InvoiceJsonFields.Text(w.DraftJson,"InternalReviewState") == reviewState));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var value = search.Trim();
            var normalizedCode = value.ToUpperInvariant();
            var pattern = "%" + value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var codeTaxpayers=await allowed.ToArrayAsync(ct);
            var inheritedCodeMatches=await RejectedInvoiceReplacementQuery.FindBySystemCodeAsync(
                db,normalizedCode,codeTaxpayers,ct);
            var replacementSuccessors=db.Database.SqlQueryRaw<Guid>("SELECT successor_invoice_id AS \"Value\" FROM invoice_successful_rejection_replacements");
            query = query.Where(x => db.InvoiceHumanReferences.Any(r =>
                    r.SourceId == x.Id &&
                    r.SourceKind == (x.Source == 1 ? "workspace" : "document") &&
                    r.SystemCode == normalizedCode &&
                    (x.Source == 1 || !replacementSuccessors.Contains(x.Id))) ||
                inheritedCodeMatches.Contains(x.Id) ||
                db.TaxpayerProfiles.Any(t => t.Id == x.TaxpayerId &&
                    t.CustomerUserId == x.CustomerUserId &&
                    (EF.Functions.ILike(t.DisplayName, pattern) ||
                     EF.Functions.ILike(t.NormalizedIdentifier, pattern))) ||
                db.InvoiceParticipantDetails.Any(d =>
                    d.CustomerUserId == x.CustomerUserId && d.TaxpayerId == x.TaxpayerId &&
                    d.EconomicCode != null && EF.Functions.ILike(d.EconomicCode, pattern)) ||
                db.Parties.Any(p => p.OwnerCustomerUserId == x.CustomerUserId &&
                    (EF.Functions.ILike(p.DisplayName, pattern) ||
                     EF.Functions.ILike(p.NormalizedIdentifier, pattern) ||
                     db.InvoiceParticipantDetails.Any(d => d.CustomerUserId == x.CustomerUserId &&
                         d.PartyId == p.Id && d.EconomicCode != null &&
                         EF.Functions.ILike(d.EconomicCode, pattern))) &&
                    ((x.Source == 1 && db.InvoiceEntryWorkspaces.Any(w =>
                        w.Id == x.Id &&
                        InvoiceJsonFields.Text(w.DraftJson, "BuyerPartyId") == p.Id.ToString())) ||
                     (x.Source == 0 && db.InvoiceDocuments.Any(d =>
                        d.Id == x.Id &&
                        InvoiceJsonFields.Text(d.SnapshotJson, "buyerPartyId") == p.Id.ToString())))) ||
                (x.Source == 1 && db.InvoiceEntryWorkspaces.Any(w =>
                    w.Id == x.Id && EF.Functions.ILike(
                        InvoiceJsonFields.Text(w.DraftJson, "BuyerDisplayName") ?? "", pattern))) ||
                (x.Source == 0 && db.InvoiceDocuments.Any(d =>
                    d.Id == x.Id && EF.Functions.ILike(
                        InvoiceJsonFields.Text(d.SnapshotJson, "buyer") ?? "", pattern))));
        }
        var rows = await query.OrderByDescending(x => x.UpdatedAtUtc)
            .ThenBy(x => x.Id).Skip((page - 1) * pageSize)
            .Take(pageSize).ToArrayAsync(ct);
        var taxpayerIds = rows.Select(x => x.TaxpayerId).Distinct().ToArray();
        var names = await db.TaxpayerProfiles.AsNoTracking()
            .Where(t => taxpayerIds.Contains(t.Id))
            .Select(t => new { t.Id, t.DisplayName })
            .ToDictionaryAsync(t => t.Id, t => t.DisplayName, ct);
        var ids = rows.Select(x => x.Id).ToArray();
        var draftJson = await db.InvoiceEntryWorkspaces.AsNoTracking()
            .Where(w => ids.Contains(w.Id)).Select(w => new { w.Id, w.DraftJson })
            .ToDictionaryAsync(w => w.Id, w => w.DraftJson, ct);
        var documentJson = await db.InvoiceDocuments.AsNoTracking()
            .Where(w => ids.Contains(w.Id)).Select(w => new { w.Id, w.SnapshotJson })
            .ToDictionaryAsync(w => w.Id, w => w.SnapshotJson, ct);
        var referenceRows = await db.InvoiceHumanReferences.AsNoTracking()
            .Where(r => ids.Contains(r.SourceId))
            .Select(r => new { r.SourceId, r.SourceKind, r.SystemCode }).ToArrayAsync(ct);
        var referenceCodes = referenceRows.ToDictionary(
            r => (r.SourceKind, r.SourceId), r => r.SystemCode);
        var inheritedCodes=await RejectedInvoiceReplacementQuery.ReadEffectiveSystemCodesAsync(db,
            rows.Where(x=>x.Source==0).Select(x=>x.Id).ToArray(),
            rows.Select(x=>x.CustomerUserId).Distinct().ToArray(),taxpayerIds,ct);
        var internalSnapshots = new HashSet<Guid>();
        var workspaceReviews = new Dictionary<Guid,string>();
        var buyers = new Dictionary<Guid, string?>();
        var invoiceNumbers = new Dictionary<Guid, long?>();
        var invoiceAmounts = new Dictionary<Guid, decimal?>();
        var buyerPartyIdsByInvoice = new Dictionary<Guid, Guid>();
        foreach (var row in rows)
        {
            var json = row.Source == 1
                ? draftJson.GetValueOrDefault(row.Id) : documentJson.GetValueOrDefault(row.Id);
            if (string.IsNullOrEmpty(json)) continue;
            try
            {
                // Workspace drafts and frozen snapshots use different JSON casing.
                var entry = JsonSerializer.Deserialize<OverviewFinancialFields>(json, OverviewJsonOptions);
                if (entry is not null)
                {
                    if (entry.BusinessInvoiceSerial is >= 1 and <= InvoiceBusinessSerialSequence.Maximum)
                        invoiceNumbers[row.Id] = entry.BusinessInvoiceSerial;

                    if (row.Source == 0 && entry.FinancialSummary?.PreviewGrandTotalRial is { } frozenTotal)
                        invoiceAmounts[row.Id] = frozenTotal;
                    else if (entry.Lines is { Length: > 0 } lines && lines.All(line => line is not null))
                        invoiceAmounts[row.Id] = InvoiceDraftSettlementPolicy.Calculate(
                            lines, entry.OtherTaxAndLegalFeesRial ?? 0m).PreviewGrandTotalRial;
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException)
            {
                // An unreadable historical amount should not prevent listing other invoices.
            }
            try
            {
                using var parsed = JsonDocument.Parse(json);
                var root = parsed.RootElement;
                if (row.Source == 0 && root.TryGetProperty("sourceWorkspaceId",out var sourceId) &&
                    sourceId.ValueKind==JsonValueKind.String &&
                    sourceId.TryGetGuid(out var parsedSourceId) && parsedSourceId==row.Id)
                    internalSnapshots.Add(row.Id);
                if (row.Source == 1 && root.TryGetProperty("InternalReviewState",out var review) &&
                    review.ValueKind == JsonValueKind.String)
                    workspaceReviews[row.Id] = review.GetString() ?? "Draft";
                if (root.TryGetProperty("BuyerDisplayName", out var draftBuyer) &&
                    draftBuyer.ValueKind == JsonValueKind.String)
                    buyers[row.Id] = draftBuyer.GetString();
                else if (root.TryGetProperty("buyer", out var buyer) &&
                    buyer.ValueKind == JsonValueKind.String)
                    buyers[row.Id] = buyer.GetString();
                if (!buyers.ContainsKey(row.Id) &&
                    (root.TryGetProperty("buyerPartyId", out var buyerPartyId) ||
                     root.TryGetProperty("BuyerPartyId", out buyerPartyId)) &&
                    buyerPartyId.ValueKind == JsonValueKind.String &&
                    buyerPartyId.TryGetGuid(out var parsedBuyerPartyId))
                    buyerPartyIdsByInvoice[row.Id] = parsedBuyerPartyId;
            }
            catch (JsonException) { /* Historical malformed snapshot: no display name. */ }
        }
        // The serial migration backfilled the register without updating frozen snapshots.
        var missingSerialRows = rows.Where(row => !invoiceNumbers.ContainsKey(row.Id)).ToArray();
        if (missingSerialRows.Length > 0)
        {
            var missingIds = missingSerialRows.Select(row => row.Id).ToArray();
            var assignments = await db.Database.SqlQuery<BusinessSerialAssignment>($"""
SELECT workspace_id AS "WorkspaceId", taxpayer_id AS "TaxpayerId", serial AS "Serial"
FROM invoice_business_serials
WHERE workspace_id = ANY({missingIds}) AND taxpayer_id = ANY({taxpayerIds})
""").ToDictionaryAsync(row => (row.WorkspaceId, row.TaxpayerId), row => row.Serial, ct);
            foreach (var row in missingSerialRows)
                if (assignments.TryGetValue((row.Id, row.TaxpayerId), out var serial))
                    invoiceNumbers[row.Id] = serial;
        }
        if (buyerPartyIdsByInvoice.Count > 0)
        {
            var partyIds = buyerPartyIdsByInvoice.Values.Distinct().ToArray();
            var partyNames = await db.Parties.AsNoTracking()
                .Where(p => partyIds.Contains(p.Id))
                .Select(p => new { p.Id, p.DisplayName })
                .ToDictionaryAsync(p => p.Id, p => p.DisplayName, ct);
            foreach (var (invoiceId, partyId) in buyerPartyIdsByInvoice)
                if (partyNames.TryGetValue(partyId, out var partyName))
                    buyers[invoiceId] = partyName;
        }
        // Read only statuses belonging to the 15 scoped invoice rows.
        // The authority report is not interchangeable with the initial enqueue receipt.
        var authorityByInvoice = new Dictionary<Guid,string>();
        if(ids.Length>0)
        {
            var connection=db.Database.GetDbConnection();
            var opened=connection.State!=System.Data.ConnectionState.Open;
            if(opened)await connection.OpenAsync(ct);
            try
            {
                await using var productionTableCheck=connection.CreateCommand();
                productionTableCheck.CommandText="SELECT to_regclass('public.production_authority_inquiry_reports')::text";
                var productionReportTableExists=await productionTableCheck.ExecuteScalarAsync(ct) is not DBNull and not null;
                await using var sandboxTableCheck=connection.CreateCommand();
                sandboxTableCheck.CommandText="SELECT to_regclass('public.sandbox_authority_inquiry_reports')::text";
                var sandboxReportTableExists=await sandboxTableCheck.ExecuteScalarAsync(ct) is not DBNull and not null;
                var reportQueries=new List<string>();
                if(productionReportTableExists)reportQueries.Add("""
(SELECT r.report_json->>'Status' FROM production_authority_inquiry_reports r
 WHERE r.operation_id=d.id AND r.customer_user_id=d.customer_user_id
  AND r.taxpayer_id=d.taxpayer_id AND r.invoice_id=d.invoice_id
 ORDER BY r.observed_at_utc DESC,r.id DESC LIMIT 1)
""");
                if(sandboxReportTableExists)reportQueries.Add("""
(SELECT r.report_json->>'Status' FROM sandbox_authority_inquiry_reports r
 WHERE r.operation_id=d.id AND r.customer_user_id=d.customer_user_id
  AND r.taxpayer_id=d.taxpayer_id AND r.invoice_id=d.invoice_id
 ORDER BY r.observed_at_utc DESC,r.id DESC LIMIT 1)
""");
                var reportStatusExpression=reportQueries.Count==0?"NULL::text":$"COALESCE({string.Join(",",reportQueries)})";
                await using var command=connection.CreateCommand();
                command.CommandText=$"""
SELECT d.invoice_id, d.state, {reportStatusExpression} AS authority_status
FROM invoice_dispatch_operations d
WHERE d.invoice_id=ANY(@invoice_ids)
 AND d.customer_user_id=ANY(@owners)
 AND d.taxpayer_id=ANY(@taxpayers)
ORDER BY d.invoice_revision DESC,d.created_at_utc DESC
""";
                foreach(var (name,value) in new (string,object)[]{
                    ("invoice_ids",ids),("owners",rows.Select(x=>x.CustomerUserId).Distinct().ToArray()),
                    ("taxpayers",taxpayerIds)})
                {
                    var p=command.CreateParameter();p.ParameterName=name;p.Value=value;
                    command.Parameters.Add(p);
                }
                await using var reader=await command.ExecuteReaderAsync(ct);
                while(await reader.ReadAsync(ct))
                {
                    var id=reader.GetGuid(0);
                    if(authorityByInvoice.ContainsKey(id))continue;
                    var state=reader.GetInt32(1);
                    var reported=reader.IsDBNull(2)?null:reader.GetString(2);
                    authorityByInvoice[id]=reported is "SUCCESS" or "FAILED" or "PENDING" or "IN_PROGRESS"
                        ?reported:state switch{
                            5=>"ACKNOWLEDGED",6=>"INDETERMINATE",
                            4=>"SENDING",3=>"RESERVED",1=>"PREPARED",
                            _=>"UNKNOWN"};
                }
            }
            finally{if(opened)await connection.CloseAsync();}
        }
        var correctionInProgress=new HashSet<Guid>();
        if(ids.Length>0)
        {
            var conn=db.Database.GetDbConnection();
            var opened=conn.State!=System.Data.ConnectionState.Open;
            if(opened)await conn.OpenAsync(ct);
            try
            {
                await using var cmd=conn.CreateCommand();
                cmd.CommandText="""
SELECT predecessor_invoice_id
FROM sandbox_invoice_correction_workspaces
WHERE predecessor_invoice_id=ANY(@ids)
 AND customer_user_id=ANY(@owners) AND taxpayer_id=ANY(@taxpayers)
 AND state=1
""";
                foreach(var (name,value) in new (string,object)[]{
                    ("ids",ids),("owners",rows.Select(x=>x.CustomerUserId).Distinct().ToArray()),
                    ("taxpayers",taxpayerIds)})
                {var p=cmd.CreateParameter();p.ParameterName=name;p.Value=value;cmd.Parameters.Add(p);}
                await using var reader=await cmd.ExecuteReaderAsync(ct);
                while(await reader.ReadAsync(ct))correctionInProgress.Add(reader.GetGuid(0));
            }finally{if(opened)await conn.CloseAsync();}
        }
        // Overlay the newest related legal document on its original row, keeping
        // the original human reference and root invoice ID. Related documents
        // never appear as additional main-table rows.
        var effectiveByRoot = await Phase10EffectiveInvoiceQuery.ReadAsync(db, ids,
            rows.Select(x => x.CustomerUserId).Distinct().ToArray(), taxpayerIds, ct);
        var deletableIds = (await InvoiceDeletionEligibility.ReadAsync(db, ids,
            rows.Select(x => x.CustomerUserId).Distinct().ToArray(), taxpayerIds, ct)).ToHashSet();
        return (InvoiceApiDecision.Success, rows.Select(x =>
            new InvoiceDraftView(x.Id,x.CustomerUserId,x.TaxpayerId,x.Revision,
                x.Source == 1 ? "WorkingDraft" :
                    ((InvoiceLifecycleState)x.Lifecycle!.Value).ToString(),
                effectiveByRoot.TryGetValue(x.Id,out var effectiveSubject)?effectiveSubject.Subject:
                    x.Source == 1 ? "Original" : ((InvoiceSubject)x.SubjectValue!.Value).ToString(),
                effectiveByRoot.TryGetValue(x.Id,out var effectiveDate)?effectiveDate.Date:x.IssueDateUtc,x.UpdatedAtUtc,
                x.Source == 1 ? "workspace" :
                    internalSnapshots.Contains(x.Id) ? "internalSnapshot" : null, x.Step,
                x.Source == 1 ? workspaceReviews.GetValueOrDefault(x.Id,"WorkingDraft") :
                    ((InvoiceReviewState)(x.Review ?? 1)).ToString(),
                x.Source==0?inheritedCodes.GetValueOrDefault(x.Id,
                    referenceCodes.GetValueOrDefault(("document",x.Id))):
                    referenceCodes.GetValueOrDefault(("document",x.Id),
                        referenceCodes.GetValueOrDefault(("workspace",x.Id))),
                names.GetValueOrDefault(x.TaxpayerId),
                buyers.GetValueOrDefault(x.Id),
                effectiveByRoot.TryGetValue(x.Id,out var effectiveStatus)?effectiveStatus.Status:
                    authorityByInvoice.GetValueOrDefault(x.Id,"NOT_SENT"),
                effectiveByRoot.TryGetValue(x.Id,out var effectiveInvoice)?effectiveInvoice.InvoiceId:null,
                correctionInProgress.Contains(x.Id), deletableIds.Contains(x.Id),
                invoiceNumbers.GetValueOrDefault(x.Id), invoiceAmounts.GetValueOrDefault(x.Id))).ToArray());
    }

    private static InvoiceDraftView View(StoredInvoice invoice) =>
        new(invoice.Id, invoice.CustomerUserId, invoice.TaxpayerId,
            invoice.Revision, invoice.State.ToString(), invoice.Subject.ToString(),
            invoice.IssueDateUtc, invoice.UpdatedAtUtc);

    private static bool ValidName(string? value) =>
        value is { Length: > 0 and <= 256 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}
