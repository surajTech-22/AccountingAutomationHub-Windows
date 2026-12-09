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
using AccountingAutomationHub.Infrastructure.Clients;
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
        var gstinLookupService = new GstinProfileLookupService();
        IReadOnlyList<PartyLedgerMappingRule> savedRules;
        try { savedRules = partyMappingRepository.GetRules(clientId, financialYear, normalizedModule); }
        catch { savedRules = []; }

        var allLedgers = (masters ?? [])
            .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.IsArchived)
            .ThenBy(m => MasterAuthority.IsTallySource(m.Source))
            .ThenBy(m => m.PersistentId)
            .ToArray();
        var ledgersByNameKey = allLedgers
            .ToLookup(m => TallyMasterIdentity.Key(m.Name), StringComparer.OrdinalIgnoreCase);
        var ledgersByGstin = allLedgers
            .Select(m => (Gstin: PartyLedgerMatcher.NormalizeGstin(m.Gstin), Master: m))
            .Where(x => PartyLedgerMatcher.IsValidGstin(x.Gstin))
            .ToLookup(x => x.Gstin, x => x.Master, StringComparer.OrdinalIgnoreCase);

        var accumulators = new Dictionary<string, PartyRowAccumulator>(StringComparer.OrdinalIgnoreCase);

        void AddEntry(
            string? rawName,
            string? rawGstin,
            string? origin,
            string? pos,
            string? pan = null,
            string? state = null,
            string? country = null,
            string? pincode = null,
            string? a1 = null,
            string? a2 = null,
            string? a3 = null)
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
            var resolvedState = FirstNonEmptyText(PartyLedgerMatcher.StateNameFromGstin(gstin), state, pos);
            acc.AddState(resolvedState);
            acc.AddMetadata(pan, resolvedState, country, pincode, a1, a2, a3);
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
                AddEntry(
                    row.SupplierName,
                    row.SupplierGstin,
                    origin,
                    row.PlaceOfSupply,
                    row.SupplierPan,
                    row.SupplierState,
                    "India",
                    row.SupplierPincode,
                    row.SupplierAddressLine1,
                    row.SupplierAddressLine2,
                    row.SupplierAddressLine3);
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
                AddEntry(
                    row.CustomerName,
                    row.CustomerGstin,
                    origin,
                    row.PlaceOfSupply,
                    row.CustomerPan,
                    row.PartyState,
                    row.PartyCountry,
                    row.PartyPincode,
                    row.PartyAddressLine1,
                    row.PartyAddressLine2,
                    row.PartyAddressLine3);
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
            acc.AddMetadata(cand.Pan, cand.State, cand.Country, cand.Pincode, cand.Address1, cand.Address2, cand.Address3);
            accumulators[$"{cKey}|{cand.Gstin}"] = acc;
        }

        var rows = new List<PartyLedgerMappingRow>(accumulators.Count);
        foreach (var acc in accumulators.Values)
        {
            var srcKey = TallyMasterIdentity.Key(acc.DisplayName);
            var evidenceBag = new List<PartyConfirmedMetadata>();

            if (!string.IsNullOrEmpty(acc.Gstin) ||
                !string.IsNullOrEmpty(acc.Pan) ||
                !string.IsNullOrEmpty(acc.State) ||
                !string.IsNullOrEmpty(acc.Pincode) ||
                !string.IsNullOrEmpty(acc.Address1) ||
                !string.IsNullOrEmpty(acc.Address2) ||
                !string.IsNullOrEmpty(acc.Address3))
            {
                evidenceBag.Add(new PartyConfirmedMetadata(
                    Gstin: acc.Gstin,
                    Pan: acc.Pan,
                    State: acc.State,
                    Country: string.IsNullOrWhiteSpace(acc.Country) ? "India" : acc.Country,
                    Pincode: acc.Pincode,
                    Address1: acc.Address1,
                    Address2: acc.Address2,
                    Address3: acc.Address3,
                    EvidenceLabel: acc.FormatOriginSummary()));
            }

            if (srcKey.Length > 0)
            {
                foreach (var matchedMaster in ledgersByNameKey[srcKey])
                {
                    if (HasAnyPartyMetadata(matchedMaster))
                        evidenceBag.Add(FromMaster(matchedMaster, acc.FormatOriginSummary()));
                }
            }

            var resolvedGstin = acc.Gstin;
            if (!PartyLedgerMatcher.IsValidGstin(resolvedGstin))
            {
                resolvedGstin = evidenceBag
                    .Select(e => PartyLedgerMatcher.NormalizeGstin(e.Gstin))
                    .FirstOrDefault(PartyLedgerMatcher.IsValidGstin) ?? string.Empty;
            }

            if (PartyLedgerMatcher.IsValidGstin(resolvedGstin))
            {
                foreach (var gstMaster in ledgersByGstin[resolvedGstin])
                {
                    if (HasAnyPartyMetadata(gstMaster))
                        evidenceBag.Add(FromMaster(gstMaster, acc.FormatOriginSummary()));
                }

                var (memAddress, memPan) = MobileSupplierMemoryStore.LookupSupplierContactByGstin(resolvedGstin);
                if (!string.IsNullOrWhiteSpace(memAddress) || PartyLedgerMatcher.IsValidPan(memPan))
                {
                    var (mA1, mA2, mA3, mPin) = SecureLanServerService.SplitAddressLines(memAddress, null);
                    evidenceBag.Add(new PartyConfirmedMetadata(
                        Gstin: resolvedGstin,
                        Pan: memPan,
                        State: PartyLedgerMatcher.StateNameFromGstin(resolvedGstin),
                        Country: "India",
                        Pincode: mPin,
                        Address1: mA1,
                        Address2: mA2,
                        Address3: mA3,
                        EvidenceLabel: "Supplier Memory"));
                }

                var cachedProfile = gstinLookupService.TryGetCachedProfile(resolvedGstin);
                if (cachedProfile is not null &&
                    (!string.IsNullOrWhiteSpace(cachedProfile.Pan) ||
                     !string.IsNullOrWhiteSpace(cachedProfile.State) ||
                     cachedProfile.WasFound))
                {
                    evidenceBag.Add(new PartyConfirmedMetadata(
                        Gstin: resolvedGstin,
                        Pan: cachedProfile.Pan ?? string.Empty,
                        State: !string.IsNullOrWhiteSpace(cachedProfile.State)
                            ? cachedProfile.State
                            : PartyLedgerMatcher.StateNameFromGstin(resolvedGstin),
                        Country: "India",
                        Pincode: string.Empty,
                        Address1: string.Empty,
                        Address2: string.Empty,
                        Address3: string.Empty,
                        EvidenceLabel: "GSTIN Cache"));
                }
            }

            var confirmed = CombineConfirmedEvidence(evidenceBag, resolvedGstin, acc.State, acc.FormatOriginSummary());
            var effectiveMatchGstin = !string.IsNullOrWhiteSpace(acc.Gstin) ? acc.Gstin : resolvedGstin;
            var match = PartyLedgerMatcher.Match(acc.DisplayName, effectiveMatchGstin, savedRules, candidates);
            rows.Add(new PartyLedgerMappingRow(
                acc.DisplayName,
                effectiveMatchGstin,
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

    private static bool HasAnyPartyMetadata(MasterRecord m) =>
        !string.IsNullOrWhiteSpace(m.Gstin) ||
        !string.IsNullOrWhiteSpace(m.Pan) ||
        !string.IsNullOrWhiteSpace(m.State) ||
        !string.IsNullOrWhiteSpace(m.Pincode) ||
        !string.IsNullOrWhiteSpace(m.Address1) ||
        !string.IsNullOrWhiteSpace(m.Address2) ||
        !string.IsNullOrWhiteSpace(m.Address3);

    private static PartyConfirmedMetadata FromMaster(MasterRecord m, string label) =>
        new(
            Gstin: m.Gstin ?? string.Empty,
            Pan: m.Pan ?? string.Empty,
            State: m.State ?? string.Empty,
            Country: string.IsNullOrWhiteSpace(m.Country) ? "India" : m.Country,
            Pincode: m.Pincode ?? string.Empty,
            Address1: m.Address1 ?? string.Empty,
            Address2: m.Address2 ?? string.Empty,
            Address3: m.Address3 ?? string.Empty,
            EvidenceLabel: label);

    private static PartyConfirmedMetadata? CombineConfirmedEvidence(
        IReadOnlyList<PartyConfirmedMetadata> items,
        string? fallbackGstin = null,
        string? fallbackState = null,
        string? fallbackLabel = null)
    {
        var evGstin = items
            .Select(i => PartyLedgerMatcher.NormalizeGstin(i.Gstin))
            .FirstOrDefault(PartyLedgerMatcher.IsValidGstin)
            ?? (PartyLedgerMatcher.IsValidGstin(fallbackGstin) ? PartyLedgerMatcher.NormalizeGstin(fallbackGstin) : string.Empty);

        var evPan = items
            .Select(i => PartyLedgerMatcher.NormalizePan(i.Pan))
            .FirstOrDefault(PartyLedgerMatcher.IsValidPan)
            ?? (evGstin.Length == 15 ? evGstin.Substring(2, 10) : string.Empty);

        var evState = FirstNonEmptyText(
            PartyLedgerMatcher.StateNameFromGstin(evGstin),
            items.Select(i => AccountingText.CleanWhitespace(i.State))
                .FirstOrDefault(s => !PartyMetadataMerger.IsImproperOrRandomText(s) && s.Any(char.IsLetter)),
            fallbackState);

        var evCountry = items
            .Select(i => AccountingText.CleanWhitespace(i.Country))
            .FirstOrDefault(c => !PartyMetadataMerger.IsImproperOrRandomText(c) && c.Any(char.IsLetter));
        if (string.IsNullOrWhiteSpace(evCountry))
            evCountry = "India";

        string[]? bestAddr = null;
        foreach (var item in items)
        {
            var lines = new[]
            {
                AccountingText.CleanWhitespace(item.Address1),
                AccountingText.CleanWhitespace(item.Address2),
                AccountingText.CleanWhitespace(item.Address3)
            }.Where(l => !PartyMetadataMerger.IsImproperOrRandomText(l, isAddress: true)).Take(3).ToArray();
            if (lines.Length > 0)
            {
                bestAddr = lines;
                break;
            }
        }

        var evA1 = bestAddr is { Length: > 0 } ? bestAddr[0] : string.Empty;
        var evA2 = bestAddr is { Length: > 1 } ? bestAddr[1] : string.Empty;
        var evA3 = bestAddr is { Length: > 2 } ? bestAddr[2] : string.Empty;

        var evPincode = items
            .Select(i => new string((i.Pincode ?? string.Empty).Where(char.IsDigit).ToArray()))
            .FirstOrDefault(PartyLedgerMatcher.IsValidPincode) ?? string.Empty;
        if (evPincode.Length == 0 && (evA1.Length > 0 || evA2.Length > 0 || evA3.Length > 0))
        {
            var (_, _, _, derivedPin) = SecureLanServerService.SplitAddressLines($"{evA1} {evA2} {evA3}", null);
            if (PartyLedgerMatcher.IsValidPincode(derivedPin))
                evPincode = derivedPin;
        }

        if (evGstin.Length == 0 && evPan.Length == 0 && evState.Length == 0 &&
            evPincode.Length == 0 && evA1.Length == 0 && evA2.Length == 0 && evA3.Length == 0)
        {
            return null;
        }

        var label = FirstNonEmptyText(
            items.Select(i => i.EvidenceLabel).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)),
            fallbackLabel,
            "Confirmed AAH / 2B / InvoiceVision");

        return new PartyConfirmedMetadata(
            Gstin: evGstin,
            Pan: evPan,
            State: evState,
            Country: evCountry,
            Pincode: evPincode,
            Address1: evA1,
            Address2: evA2,
            Address3: evA3,
            EvidenceLabel: label);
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
        public string Pan { get; private set; } = string.Empty;
        public string Country { get; private set; } = string.Empty;
        public string Pincode { get; private set; } = string.Empty;
        public string Address1 { get; private set; } = string.Empty;
        public string Address2 { get; private set; } = string.Empty;
        public string Address3 { get; private set; } = string.Empty;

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
            var clean = AccountingText.CleanWhitespace(state);
            if (State.Length == 0 && !PartyMetadataMerger.IsImproperOrRandomText(clean) && clean.Any(char.IsLetter))
                State = clean;
        }

        public void AddMetadata(
            string? pan,
            string? state,
            string? country,
            string? pincode,
            string? a1,
            string? a2,
            string? a3)
        {
            var normPan = PartyLedgerMatcher.NormalizePan(pan);
            if (Pan.Length == 0 && PartyLedgerMatcher.IsValidPan(normPan))
                Pan = normPan;

            AddState(state);

            var cleanCountry = AccountingText.CleanWhitespace(country);
            if (Country.Length == 0 && !PartyMetadataMerger.IsImproperOrRandomText(cleanCountry) && cleanCountry.Any(char.IsLetter))
                Country = cleanCountry;

            var digitsPin = new string((pincode ?? string.Empty).Where(char.IsDigit).ToArray());
            if (Pincode.Length == 0 && PartyLedgerMatcher.IsValidPincode(digitsPin))
                Pincode = digitsPin;

            if (Address1.Length == 0 && Address2.Length == 0 && Address3.Length == 0)
            {
                var lines = new[]
                {
                    AccountingText.CleanWhitespace(a1),
                    AccountingText.CleanWhitespace(a2),
                    AccountingText.CleanWhitespace(a3)
                }.Where(l => !PartyMetadataMerger.IsImproperOrRandomText(l, isAddress: true)).Take(3).ToArray();
                if (lines.Length > 0)
                {
                    Address1 = lines[0];
                    Address2 = lines.Length > 1 ? lines[1] : string.Empty;
                    Address3 = lines.Length > 2 ? lines[2] : string.Empty;
                    if (Pincode.Length == 0)
                    {
                        var (_, _, _, derivedPin) = SecureLanServerService.SplitAddressLines($"{Address1} {Address2} {Address3}", null);
                        if (PartyLedgerMatcher.IsValidPincode(derivedPin))
                            Pincode = derivedPin;
                    }
                }
            }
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
        var obsoleteEvidenceByTargetKey = new Dictionary<string, List<PartyConfirmedMetadata>>(StringComparer.OrdinalIgnoreCase);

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
                if (HasAnyPartyMetadata(obsolete))
                {
                    if (!obsoleteEvidenceByTargetKey.TryGetValue(targetKey, out var obList))
                    {
                        obList = [];
                        obsoleteEvidenceByTargetKey[targetKey] = obList;
                    }
                    obList.Add(FromMaster(obsolete, $"Merged ledger '{obsolete.Name}'"));
                }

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
            var groupedTargets = new Dictionary<long, (MasterRecord Target, List<PartyConfirmedMetadata> Evidences)>();

            foreach (var d in validDecisions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!d.ApplyMetadataRepair)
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

                if (targetMaster is null)
                    continue;

                if (!groupedTargets.TryGetValue(targetMaster.PersistentId, out var entry))
                {
                    entry = (targetMaster, []);
                    if (obsoleteEvidenceByTargetKey.TryGetValue(targetKey, out var obEvs))
                        entry.Evidences.AddRange(obEvs);
                    groupedTargets[targetMaster.PersistentId] = entry;
                }

                if (d.ConfirmedEvidence is not null)
                    entry.Evidences.Add(d.ConfirmedEvidence);
            }

            foreach (var (targetMaster, evidences) in groupedTargets.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mergedEvidence = CombineConfirmedEvidence(evidences);
                if (mergedEvidence is null)
                    continue;

                var preMergeTarget = mastersById.TryGetValue(targetMaster.PersistentId, out var origMaster)
                    ? origMaster
                    : targetMaster;
                var plan = PartyMetadataMerger.BuildPlan(preMergeTarget, mergedEvidence);
                if (!plan.NeedsUpdate)
                    continue;

                var enrichedForSync = new MasterRecord
                {
                    PersistentId = plan.EnrichedMaster.PersistentId,
                    ClientId = plan.EnrichedMaster.ClientId,
                    FinancialYear = plan.EnrichedMaster.FinancialYear,
                    Name = plan.EnrichedMaster.Name,
                    Parent = plan.EnrichedMaster.Parent,
                    Type = plan.EnrichedMaster.Type,
                    Company = plan.EnrichedMaster.Company,
                    Source = plan.EnrichedMaster.Source,
                    OpeningBalance = targetMaster.OpeningBalance,
                    IsArchived = plan.EnrichedMaster.IsArchived,
                    IsUserEdited = plan.EnrichedMaster.IsUserEdited,
                    TallyMasterId = plan.EnrichedMaster.TallyMasterId,
                    TallyGuid = plan.EnrichedMaster.TallyGuid,
                    TallyAlterId = plan.EnrichedMaster.TallyAlterId,
                    Gstin = plan.EnrichedMaster.Gstin,
                    Pan = plan.EnrichedMaster.Pan,
                    State = plan.EnrichedMaster.State,
                    Country = plan.EnrichedMaster.Country,
                    Pincode = plan.EnrichedMaster.Pincode,
                    Address1 = plan.EnrichedMaster.Address1,
                    Address2 = plan.EnrichedMaster.Address2,
                    Address3 = plan.EnrichedMaster.Address3
                };

                if (MasterAuthority.IsTallySource(targetMaster.Source) && tallyCoordinator is not null)
                {
                    var res = await tallyCoordinator.ApplyPartyLedgerMetadataUpdateAsync(
                        client, enrichedForSync, cancellationToken);
                    if (res.AppliedLive) tallyLiveUpdated++;
                    else if (res.Queued) tallyQueued++;
                    else localMetaUpdated++;
                    if (!string.IsNullOrWhiteSpace(res.Message))
                        notes.Add(res.Message);
                }
                else
                {
                    if (masterRepository.UpdatePartyMetadata(
                            client.Id, client.FinancialYear, targetMaster.PersistentId, enrichedForSync))
                    {
                        localMetaUpdated++;
                        if (MasterAuthority.IsTallySource(targetMaster.Source) &&
                            partyMappingRepository is SqlitePartyLedgerMappingRepository sqlitePartyRepo)
                        {
                            sqlitePartyRepo.QueuePendingTallyMetadataUpdateIfLinked(
                                client.Id, client.FinancialYear, enrichedForSync);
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
