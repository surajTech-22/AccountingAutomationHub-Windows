using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Infrastructure.Masters;

namespace AccountingAutomationHub.Desktop.Services;

public sealed record PartyLedgerMappingDecision(
    string SourceName,
    string SourceGstin,
    string TargetLedgerName,
    string TargetTallyMasterId,
    long TargetMasterPersistentId,
    bool TargetIsLiveTally,
    PartyConfirmedMetadata? ConfirmedEvidence,
    bool ApplyMetadataRepair = true);

public sealed record PartyLedgerConsolidationOptions(
    bool UpdateTallyLedgerMetadata = true,
    bool ArchiveAndDeleteZeroEntryLedgers = true);

public sealed record PartyLedgerConsolidationSummary(
    int RulesSaved,
    int RecordsUpdated,
    int MastersMerged,
    int ZeroEntryLedgersRetired,
    int TallyMetadataUpdatedLive,
    int TallyMetadataQueued,
    int LocalMetadataUpdated,
    int InvoiceVisionAliasesSynced,
    IReadOnlyList<string> Notes);

public sealed record PartyLedgerBuildResult(
    IReadOnlyList<PartyLedgerMappingRow> Rows,
    IReadOnlyList<PartyLedgerCandidate> Candidates,
    IReadOnlyList<PartyLedgerMappingRule> SavedRules);

public static class PartyLedgerConsolidationService
{
    public static PartyLedgerBuildResult BuildPartyMappingRows(
        long clientId,
        string financialYear,
        string module,
        IReadOnlyList<MasterRecord> masters,
        IReadOnlyCollection<PurchaseImportRecord>? purchaseRows = null,
        IReadOnlyCollection<SalesImportRecord>? salesRows = null,
        string? linkedTallyCompany = null,
        IPartyLedgerMappingRepository? partyMappingRepository = null)
    {
        var normalizedModule = string.Equals(module, GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;
        var activeMasters = (masters ?? []).Where(m => !m.IsArchived).ToArray();
        var candidates = PartyLedgerMatcher.FilterPartyCandidates(normalizedModule, activeMasters, linkedTallyCompany);
        var mastersById = activeMasters.ToDictionary(m => m.PersistentId);

        partyMappingRepository ??= new SqlitePartyLedgerMappingRepository();
        IReadOnlyList<PartyLedgerMappingRule> savedRules;
        try { savedRules = partyMappingRepository.GetRules(clientId, financialYear, normalizedModule); }
        catch { savedRules = []; }

        var partyMastersByKey = candidates
            .GroupBy(c => TallyMasterIdentity.Key(c.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.IsLiveTally).ThenBy(x => x.PersistentId).First(),
                StringComparer.OrdinalIgnoreCase);

        var accumulators = new Dictionary<string, PartyRowAccumulator>(StringComparer.OrdinalIgnoreCase);

        void AddEntry(string? rawName, string? rawGstin, string? origin, string? pos)
        {
            var name = AccountingText.CleanWhitespace(rawName);
            var gstin = PartyLedgerMatcher.NormalizeGstin(rawGstin);
            if (!PartyLedgerMatcher.IsValidGstin(gstin)) gstin = string.Empty;
            var key = TallyMasterIdentity.Key(name);
            if (key.Length == 0 && gstin.Length == 0) return;

            var bucketKey = $"{key}|{gstin}";
            if (!accumulators.TryGetValue(bucketKey, out var acc))
            {
                acc = new PartyRowAccumulator(name, gstin);
                accumulators[bucketKey] = acc;
            }
            acc.Count++;
            acc.AddOrigin(origin);
            acc.AddState(FirstNonEmptyText(PartyLedgerMatcher.StateNameFromGstin(gstin), pos));
            if (name.Length > 0 && acc.DisplayName.Length == 0)
                acc.DisplayName = name;
        }

        if (normalizedModule == GstAccountLedgerModules.Purchase && purchaseRows is not null)
        {
            foreach (var row in purchaseRows)
            {
                var origin = row.ImportMode.Contains("Manual", StringComparison.OrdinalIgnoreCase) &&
                             row.Source2BFile.Contains("MobileLink", StringComparison.OrdinalIgnoreCase)
                    ? "Mobile Link"
                    : !string.IsNullOrWhiteSpace(row.Source2BFile) && !string.IsNullOrWhiteSpace(row.Source2AFile)
                        ? "2A + 2B"
                        : !string.IsNullOrWhiteSpace(row.Source2BFile)
                            ? "GSTR-2B"
                            : !string.IsNullOrWhiteSpace(row.Source2AFile)
                                ? "GSTR-2A"
                                : string.IsNullOrWhiteSpace(row.ImportMode) ? "Purchase" : row.ImportMode;
                AddEntry(row.SupplierName, row.SupplierGstin, origin, row.PlaceOfSupply);
            }
        }
        else if (normalizedModule == GstAccountLedgerModules.Sales && salesRows is not null)
        {
            foreach (var row in salesRows)
            {
                var origin = !string.IsNullOrWhiteSpace(row.SourceOrigin)
                    ? row.SourceOrigin
                    : !string.IsNullOrWhiteSpace(row.SourceSection)
                        ? row.SourceSection
                        : "Sales";
                AddEntry(row.CustomerName, row.CustomerGstin, origin, row.PlaceOfSupply);
            }
        }

        // Also surface party Masters that currently have 0 rows so users can repair info or merge/delete duplicates.
        var representedKeys = accumulators.Values
            .Select(a => TallyMasterIdentity.Key(a.DisplayName))
            .Where(k => k.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var cand in candidates)
        {
            var cKey = TallyMasterIdentity.Key(cand.Name);
            if (cKey.Length == 0 || representedKeys.Contains(cKey))
                continue;

            var acc = new PartyRowAccumulator(cand.Name, cand.Gstin);
            acc.AddOrigin(cand.IsLiveTally ? "Tally Master (0 entries)" : "Local Master (0 entries)");
            acc.AddState(cand.State);
            accumulators[$"{cKey}|{cand.Gstin}"] = acc;
        }

        var rows = new List<PartyLedgerMappingRow>(accumulators.Count);
        foreach (var acc in accumulators.Values)
        {
            var srcKey = TallyMasterIdentity.Key(acc.DisplayName);
            MasterRecord? localMaster = null;
            if (srcKey.Length > 0 && partyMastersByKey.TryGetValue(srcKey, out var candMatch) &&
                mastersById.TryGetValue(candMatch.PersistentId, out var matchedMaster))
            {
                localMaster = matchedMaster;
            }

            var evGstin = PartyLedgerMatcher.IsValidGstin(acc.Gstin)
                ? acc.Gstin
                : (localMaster is not null && PartyLedgerMatcher.IsValidGstin(PartyLedgerMatcher.NormalizeGstin(localMaster.Gstin))
                    ? PartyLedgerMatcher.NormalizeGstin(localMaster.Gstin)
                    : string.Empty);
            var evPan = localMaster is not null && PartyLedgerMatcher.IsValidPan(localMaster.Pan)
                ? localMaster.Pan.Trim().ToUpperInvariant()
                : (evGstin.Length == 15 ? evGstin.Substring(2, 10) : string.Empty);
            var evState = FirstNonEmptyText(
                PartyLedgerMatcher.StateNameFromGstin(evGstin),
                acc.State,
                localMaster?.State);

            PartyConfirmedMetadata? confirmed = null;
            if (evGstin.Length > 0 || evPan.Length > 0 || evState.Length > 0 ||
                (localMaster is not null && (!string.IsNullOrWhiteSpace(localMaster.Address1) || !string.IsNullOrWhiteSpace(localMaster.Pincode))))
            {
                confirmed = new PartyConfirmedMetadata(
                    Gstin: evGstin,
                    Pan: evPan,
                    State: evState,
                    Country: string.IsNullOrWhiteSpace(localMaster?.Country) ? "India" : localMaster.Country,
                    Pincode: localMaster?.Pincode ?? string.Empty,
                    Address1: localMaster?.Address1 ?? string.Empty,
                    Address2: localMaster?.Address2 ?? string.Empty,
                    Address3: localMaster?.Address3 ?? string.Empty,
                    EvidenceLabel: acc.FormatOriginSummary());
            }

            var match = PartyLedgerMatcher.Match(acc.DisplayName, acc.Gstin, savedRules, candidates);
            rows.Add(new PartyLedgerMappingRow(
                acc.DisplayName,
                acc.Gstin,
                acc.Count,
                acc.FormatOriginSummary(),
                confirmed,
                candidates,
                mastersById,
                match));
        }

        var ordered = rows
            .OrderByDescending(r => r.VoucherCount > 0)
            .ThenByDescending(r => r.VoucherCount)
            .ThenBy(r => r.TargetIsLiveTally)
            .ThenBy(r => r.SourceDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new PartyLedgerBuildResult(ordered, candidates, savedRules);
    }

    private static string FirstNonEmptyText(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return string.Empty;
    }

    private sealed class PartyRowAccumulator
    {
        private readonly HashSet<string> _origins = new(StringComparer.OrdinalIgnoreCase);
        public string DisplayName { get; set; }
        public string Gstin { get; }
        public int Count { get; set; }
        public string State { get; private set; } = string.Empty;

        public PartyRowAccumulator(string displayName, string gstin)
        {
            DisplayName = displayName;
            Gstin = gstin;
        }

        public void AddOrigin(string? origin)
        {
            if (!string.IsNullOrWhiteSpace(origin))
                _origins.Add(origin.Trim());
        }

        public void AddState(string? state)
        {
            if (State.Length == 0 && !string.IsNullOrWhiteSpace(state))
                State = state.Trim();
        }

        public string FormatOriginSummary() =>
            _origins.Count == 0 ? "AAH Party" : string.Join(", ", _origins.Take(2));
    }
    public static async Task<PartyLedgerConsolidationSummary> ApplyAsync(
        ClientProfile client,
        string module,
        IReadOnlyList<PartyLedgerMappingDecision> decisions,
        PartyLedgerConsolidationOptions options,
        IMasterRepository masterRepository,
        IPurchaseRecordRepository? purchaseRepository,
        ISalesRecordRepository? salesRepository,
        TallyLiveConnectionCoordinator? tallyCoordinator = null,
        IPartyLedgerMappingRepository? partyMappingRepository = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(masterRepository);

        var isSales = string.Equals(module, GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase);
        var normalizedModule = isSales ? GstAccountLedgerModules.Sales : GstAccountLedgerModules.Purchase;
        var notes = new List<string>();

        partyMappingRepository ??= masterRepository is SqliteMasterRepository sqlMasterRepo
            ? SqlitePartyLedgerMappingRepository.FromConnectionString(sqlMasterRepo.ConnectionString)
            : new SqlitePartyLedgerMappingRepository();

        var validDecisions = decisions
            .Where(d =>
                !string.IsNullOrWhiteSpace(d.TargetLedgerName) &&
                (!string.IsNullOrWhiteSpace(d.SourceName) || !string.IsNullOrWhiteSpace(d.SourceGstin)))
            .ToArray();

        if (validDecisions.Length == 0)
        {
            return new PartyLedgerConsolidationSummary(0, 0, 0, 0, 0, 0, 0, 0, notes);
        }

        // 1. Rewrite existing Sales/Purchase rows & B2B/B2C overrides & cross-module references
        //    BEFORE saving GSTIN rules so GetRecords() returns original rows and UpdateRecords counts them.
        var recordsUpdated = 0;
        if (!isSales && purchaseRepository is not null)
        {
            recordsUpdated += RewritePurchaseRows(client, purchaseRepository, validDecisions);
        }
        else if (isSales && salesRepository is not null)
        {
            recordsUpdated += RewriteSalesRows(client, salesRepository, validDecisions);
        }

        foreach (var d in validDecisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(d.SourceName) &&
                !TallyMasterIdentity.Key(d.SourceName).Equals(TallyMasterIdentity.Key(d.TargetLedgerName), StringComparison.OrdinalIgnoreCase))
            {
                if (isSales)
                {
                    recordsUpdated += masterRepository.RepairMergedSalesCustomerOverrides(
                        client.Id, client.FinancialYear, d.SourceName, d.TargetLedgerName.Trim());
                }
                recordsUpdated += masterRepository.ApplyVerifiedLedgerRenameReferences(
                    client.Id, client.FinancialYear, d.SourceName, d.TargetLedgerName.Trim());
            }
        }

        // 2. Save persistent mapping rules for future imports & exports.
        var rules = validDecisions
            .Select(d =>
            {
                var normGstin = PartyLedgerMatcher.NormalizeGstin(d.SourceGstin);
                if (!PartyLedgerMatcher.IsValidGstin(normGstin)) normGstin = string.Empty;
                return new PartyLedgerMappingRule(
                    Id: 0,
                    ClientId: client.Id,
                    FinancialYear: client.FinancialYear,
                    Module: normalizedModule,
                    SourceName: AccountingText.CleanWhitespace(d.SourceName),
                    SourceNormalizedKey: TallyMasterIdentity.Key(d.SourceName),
                    SourceBusinessKey: PartyLedgerMatcher.NormalizeBusinessName(d.SourceName),
                    SourceGstin: normGstin,
                    TargetLedgerName: d.TargetLedgerName.Trim(),
                    TargetTallyMasterId: (d.TargetTallyMasterId ?? string.Empty).Trim(),
                    UpdatedUtc: DateTime.UtcNow);
            })
            .ToArray();

        partyMappingRepository.SaveRules(client.Id, client.FinancialYear, normalizedModule, rules);

        // 3. Sync aliases to InvoiceVision & Mobile Link supplier memory store.
        var aliasTuples = validDecisions
            .Select(d => (d.SourceName, d.SourceGstin, d.TargetLedgerName.Trim()))
            .ToArray();
        MobileSupplierMemoryStore.SyncPartyLedgerMapping(client.Id, client.FinancialYear, normalizedModule, aliasTuples);
        var invoiceVisionAliases = aliasTuples.Length;

        // 4. Consolidate Masters & archive/delete zero-entry replaced ledgers.
        var activeMasters = masterRepository.Get(client.Id, client.FinancialYear, includeArchived: false);
        var partyCandidateIds = PartyLedgerMatcher.FilterPartyCandidates(normalizedModule, activeMasters)
            .Select(c => c.PersistentId)
            .ToHashSet();

        var mastersById = activeMasters.ToDictionary(m => m.PersistentId);
        var mastersMerged = 0;
        var zeroEntryRetired = 0;
        var handledObsoleteIds = new HashSet<long>();

        foreach (var d in validDecisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetName = d.TargetLedgerName.Trim();
            var sourceKey = TallyMasterIdentity.Key(d.SourceName);
            var targetKey = TallyMasterIdentity.Key(targetName);
            if (sourceKey.Length == 0 || sourceKey.Equals(targetKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var targetMaster = d.TargetMasterPersistentId > 0 && mastersById.TryGetValue(d.TargetMasterPersistentId, out var tm)
                ? tm
                : activeMasters.FirstOrDefault(m =>
                    m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
                    TallyMasterIdentity.Key(m.Name).Equals(targetKey, StringComparison.OrdinalIgnoreCase));

            var obsoleteMatches = activeMasters
                .Where(m =>
                    m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
                    partyCandidateIds.Contains(m.PersistentId) &&
                    TallyMasterIdentity.Key(m.Name).Equals(sourceKey, StringComparison.OrdinalIgnoreCase) &&
                    (targetMaster is null || m.PersistentId != targetMaster.PersistentId))
                .ToArray();

            foreach (var obsolete in obsoleteMatches)
            {
                if (!handledObsoleteIds.Add(obsolete.PersistentId))
                    continue;

                if (targetMaster is not null &&
                    masterRepository is SqliteMasterRepository sqliteMasters &&
                    obsolete.IsLocalEditableSource)
                {
                    try
                    {
                        var mergeRes = sqliteMasters.MergeLocalDuplicatePair(
                            client.Id, client.FinancialYear, obsolete.PersistentId, targetMaster.PersistentId,
                            allowTallySourceArchive: false);
                        mastersMerged += Math.Max(1, mergeRes.MastersArchived);
                    }
                    catch (Exception ex)
                    {
                        notes.Add($"Merge '{obsolete.Name}' -> '{targetMaster.Name}' note: {ex.Message}");
                    }
                }

                if (options.ArchiveAndDeleteZeroEntryLedgers)
                {
                    if (MasterAuthority.IsTallySource(obsolete.Source) && tallyCoordinator is not null)
                    {
                        var retire = await tallyCoordinator.RetireZeroEntryPartyLedgerInTallyAsync(
                            client, obsolete, cancellationToken);
                        if (retire.Retired)
                            zeroEntryRetired++;
                        if (!string.IsNullOrWhiteSpace(retire.Message))
                            notes.Add(retire.Message);
                    }
                    else
                    {
                        if (masterRepository.ArchiveAndDeleteZeroEntryLocalMaster(
                                client.Id, client.FinancialYear, obsolete.PersistentId))
                        {
                            zeroEntryRetired++;
                        }
                    }
                }
            }
        }

        // 5. Enrich / repair target Ledger metadata (when missing or improper in Tally/AAH).
        var tallyLiveUpdated = 0;
        var tallyQueued = 0;
        var localMetaUpdated = 0;

        if (options.UpdateTallyLedgerMetadata)
        {
            var refreshedMasters = masterRepository.Get(client.Id, client.FinancialYear, includeArchived: false);
            var processedTargetIds = new HashSet<long>();

            foreach (var d in validDecisions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!d.ApplyMetadataRepair || d.ConfirmedEvidence is null)
                    continue;

                var targetKey = TallyMasterIdentity.Key(d.TargetLedgerName);
                var targetMaster = d.TargetMasterPersistentId > 0
                    ? refreshedMasters.FirstOrDefault(m => m.PersistentId == d.TargetMasterPersistentId)
                    : null;
                targetMaster ??= refreshedMasters
                    .Where(m =>
                        m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
                        TallyMasterIdentity.Key(m.Name).Equals(targetKey, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m => MasterAuthority.IsTallySource(m.Source))
                    .ThenBy(m => m.PersistentId)
                    .FirstOrDefault();

                if (targetMaster is null || !processedTargetIds.Add(targetMaster.PersistentId))
                    continue;

                var plan = PartyMetadataMerger.BuildPlan(targetMaster, d.ConfirmedEvidence);
                if (!plan.NeedsUpdate)
                    continue;

                if (MasterAuthority.IsTallySource(targetMaster.Source) && tallyCoordinator is not null)
                {
                    var res = await tallyCoordinator.ApplyPartyLedgerMetadataUpdateAsync(
                        client, plan.EnrichedMaster, cancellationToken);
                    if (res.AppliedLive) tallyLiveUpdated++;
                    else if (res.Queued) tallyQueued++;
                    else localMetaUpdated++;
                    if (!string.IsNullOrWhiteSpace(res.Message))
                        notes.Add(res.Message);
                }
                else
                {
                    if (masterRepository.UpdatePartyMetadata(
                            client.Id, client.FinancialYear, targetMaster.PersistentId, plan.EnrichedMaster))
                    {
                        localMetaUpdated++;
                        if (MasterAuthority.IsTallySource(targetMaster.Source) &&
                            partyMappingRepository is SqlitePartyLedgerMappingRepository sqlitePartyRepo)
                        {
                            sqlitePartyRepo.QueuePendingTallyMetadataUpdateIfLinked(
                                client.Id, client.FinancialYear, plan.EnrichedMaster);
                            tallyQueued++;
                        }
                    }
                }
            }
        }

        return new PartyLedgerConsolidationSummary(
            RulesSaved: rules.Length,
            RecordsUpdated: recordsUpdated,
            MastersMerged: mastersMerged,
            ZeroEntryLedgersRetired: zeroEntryRetired,
            TallyMetadataUpdatedLive: tallyLiveUpdated,
            TallyMetadataQueued: tallyQueued,
            LocalMetadataUpdated: localMetaUpdated,
            InvoiceVisionAliasesSynced: invoiceVisionAliases,
            Notes: notes);
    }

    private static int RewritePurchaseRows(
        ClientProfile client,
        IPurchaseRecordRepository purchaseRepository,
        IReadOnlyList<PartyLedgerMappingDecision> decisions)
    {
        var all = purchaseRepository.GetRecords(client.Id, client.FinancialYear);
        if (all.Count == 0) return 0;

        var changed = new List<PurchaseImportRecord>();
        foreach (var row in all)
        {
            var matched = FindMatchingDecision(row.SupplierName, row.SupplierGstin, decisions);
            if (matched is null) continue;
            var target = matched.TargetLedgerName.Trim();
            if (!string.Equals(row.SupplierName.Trim(), target, StringComparison.Ordinal))
            {
                row.SupplierName = target;
                changed.Add(row);
            }
        }

        return changed.Count > 0 ? purchaseRepository.UpdateRecords(client.Id, changed) : 0;
    }

    private static int RewriteSalesRows(
        ClientProfile client,
        ISalesRecordRepository salesRepository,
        IReadOnlyList<PartyLedgerMappingDecision> decisions)
    {
        var all = salesRepository.GetRecords(client.Id, client.FinancialYear);
        if (all.Count == 0) return 0;

        var changed = new List<SalesImportRecord>();
        foreach (var row in all)
        {
            var matched = FindMatchingDecision(row.CustomerName, row.CustomerGstin, decisions);
            if (matched is null) continue;
            var target = matched.TargetLedgerName.Trim();
            if (!string.Equals(row.CustomerName.Trim(), target, StringComparison.Ordinal))
            {
                row.CustomerName = target;
                row.CustomerNameSource = "Party Ledger Mapping";
                changed.Add(row);
            }
        }

        return changed.Count > 0 ? salesRepository.UpdateRecords(client.Id, changed) : 0;
    }

    private static PartyLedgerMappingDecision? FindMatchingDecision(
        string? rowPartyName,
        string? rowGstin,
        IReadOnlyList<PartyLedgerMappingDecision> decisions)
    {
        var rowKey = TallyMasterIdentity.Key(rowPartyName);
        var normRowGstin = PartyLedgerMatcher.NormalizeGstin(rowGstin);
        var validRowGstin = PartyLedgerMatcher.IsValidGstin(normRowGstin);

        foreach (var d in decisions)
        {
            var dGstin = PartyLedgerMatcher.NormalizeGstin(d.SourceGstin);
            var validDGstin = PartyLedgerMatcher.IsValidGstin(dGstin);

            if (rowKey.Length > 0 && TallyMasterIdentity.Key(d.SourceName).Equals(rowKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!validRowGstin || !validDGstin || dGstin.Equals(normRowGstin, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
        }

        if (validRowGstin)
        {
            foreach (var d in decisions)
            {
                if (string.IsNullOrWhiteSpace(d.SourceName) &&
                    PartyLedgerMatcher.NormalizeGstin(d.SourceGstin).Equals(normRowGstin, StringComparison.OrdinalIgnoreCase))
                {
                    return d;
                }
            }
        }

        return null;
    }
}
