using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AccountingAutomationHub.Application.Banking;
using AccountingAutomationHub.Application.Journals;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Accounting;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Accounting;
using AccountingAutomationHub.Infrastructure.Tally;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

/// <summary>
/// Accounting-module implementation of IPartyLedgerBookSource.
/// Reads BOTH AAH Books (LedgerTotalService + Banking + Cash + Purchases/Sales/Journals)
/// AND Live/Synced Tally XML (TallyVoucherXmlAuthority.OriginalXml + TallyVoucherIndex)
/// so split lines and Tally-only vouchers are captured with 100% precision.
/// </summary>
public sealed class AccountingPartyLedgerBookSource(
    LedgerTotalService ledgerTotalService,
    IMasterRepository masterRepository,
    IBankingRepository bankingRepository,
    SqliteTallyRepository tallyRepository,
    ILedgerVerificationRepository verificationRepository,
    Func<long, (bool IsLive, string StatusText)>? liveTallyStatusProvider = null,
    IJournalRepository? journalRepository = null,
    IPurchaseRecordRepository? purchaseRepository = null,
    ISalesRecordRepository? salesRepository = null) : IPartyLedgerBookSource
{
    private static readonly HashSet<string> ExpenseOrAssetRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "PURCHASE ACCOUNTS", "DIRECT EXPENSES", "DIRECT EXPENSE", "INDIRECT EXPENSES", "INDIRECT EXPENSE",
        "EXPENSES", "FIXED ASSETS", "INVESTMENTS", "CURRENT ASSETS", "BANK ACCOUNTS", "CASH IN HAND",
        "DEPOSITS ASSET", "LOANS ADVANCES ASSET", "STOCK IN HAND", "MISC EXPENSES ASSET", "SUNDRY DEBTORS"
    };

    private static readonly HashSet<string> LiabilityOrIncomeRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "SALES ACCOUNTS", "DIRECT INCOMES", "DIRECT INCOME", "INDIRECT INCOMES", "INDIRECT INCOME",
        "CAPITAL ACCOUNT", "LOANS LIABILITY", "CURRENT LIABILITIES", "DUTIES TAXES", "PROVISIONS",
        "RESERVES SURPLUS", "SECURED LOANS", "UNSECURED LOANS", "BANK OD A C", "BANK OCC A C", "SUNDRY CREDITORS"
    };

    private static readonly HashSet<string> PartyGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "SUNDRY CREDITORS", "SUNDRY DEBTORS"
    };

    public IReadOnlyList<PartyVerificationOverviewRow> ListPartyLedgers(long clientId, string financialYear)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear)) return [];
        var fy = financialYear.Trim();
        ledgerTotalService.Invalidate(clientId, fy);
        var masters = masterRepository.Get(clientId, fy, includeArchived: false);
        var groupParents = BuildGroupParentMap(masters);
        var snapshots = ledgerTotalService.GetAll(clientId, fy)
            .ToDictionary(s => TallyMasterIdentity.Key(s.LedgerName), StringComparer.OrdinalIgnoreCase);
        var savedVerifications = verificationRepository.GetLatestSnapshotsByClient(clientId, fy);

        var link = tallyRepository.GetLinkForClient(clientId);
        var (fromDate, toDate) = ResolveFyBounds(fy);
        Dictionary<string, decimal>? tallyNetMovementsByLedger = null;
        if (link is not null && !string.IsNullOrWhiteSpace(link.CompanyKey))
        {
            tallyNetMovementsByLedger = ComputeAllTallyLedgerNetMovements(link.CompanyKey, fy, fromDate, toDate);
        }

        var rows = new List<PartyVerificationOverviewRow>();
        var authoritativeLedgers = SelectAuthoritativeLedgers(masters);

        foreach (var m in authoritativeLedgers)
        {
            var name = (m.Name ?? string.Empty).Trim();
            if (name.Length == 0) continue;

            var root = ResolveRootGroup(m.Parent, groupParents);
            if (!IsPartyOverviewCandidate(m.Parent, root)) continue;

            var key = TallyMasterIdentity.Key(name);
            var aahSnap = snapshots.GetValueOrDefault(key);
            var aahClose = aahSnap?.ClosingBalance ?? m.OpeningBalance ?? 0m;

            decimal tallyClose = 0m;
            if (tallyNetMovementsByLedger is not null)
            {
                tallyClose = tallyNetMovementsByLedger.TryGetValue(key, out var net)
                    ? Math.Round((m.OpeningBalance ?? 0m) + net, 2, MidpointRounding.AwayFromZero)
                    : Math.Round(m.OpeningBalance ?? 0m, 2, MidpointRounding.AwayFromZero);
            }

            savedVerifications.TryGetValue(name, out var prev);
            var badge = prev is null
                ? "Awaiting Statement"
                : Math.Abs(prev.UnexplainedDifference) < 0.05m && prev.ActionRequiredCount == 0
                    ? "Verified Green"
                    : Math.Abs(prev.UnexplainedDifference) < 0.05m
                        ? $"Bridge Proven ({prev.ActionRequiredCount} Action)"
                        : $"Diff {LedgerBalanceTextFormatter.FormatSigned(prev.UnexplainedDifference)}";

            rows.Add(new PartyVerificationOverviewRow
            {
                PartyLedgerName = name,
                ParentGroup = (m.Parent ?? string.Empty).Trim(),
                AahClosingBalance = aahClose,
                TallyClosingBalance = tallyClose,
                LastStatementClosingBalance = prev?.StatementClosingBalance,
                UnexplainedDifference = prev?.UnexplainedDifference,
                LastStatementFile = !string.IsNullOrWhiteSpace(prev?.Statement?.FilePath)
                    ? prev!.Statement.FilePath
                    : (prev?.Statement?.FileName ?? string.Empty),
                LastVerifiedUtc = prev?.VerifiedUtc,
                StatusBadge = badge
            });
        }

        return rows
            .OrderByDescending(r => r.LastVerifiedUtc.HasValue)
            .ThenByDescending(r => Math.Abs(r.AahClosingBalance) + Math.Abs(r.TallyClosingBalance))
            .ThenBy(r => r.PartyLedgerName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public PartyBookLedgerSnapshot LoadPartyBookSnapshot(
        long clientId,
        string financialYear,
        string partyLedgerName)
    {
        var fy = (financialYear ?? string.Empty).Trim();
        ledgerTotalService.Invalidate(clientId, fy);
        var partyName = (partyLedgerName ?? string.Empty).Trim();
        var partyKey = TallyMasterIdentity.Key(partyName);
        var (fromDate, toDate) = ResolveFyBounds(fy);

        var masters = masterRepository.Get(clientId, fy, includeArchived: false);
        var groupParents = BuildGroupParentMap(masters);
        var authoritativeLedgers = SelectAuthoritativeLedgers(masters);
        var partyMaster = authoritativeLedgers.FirstOrDefault(m =>
            TallyMasterIdentity.Key(m.Name).Equals(partyKey, StringComparison.OrdinalIgnoreCase));

        var aahSummary = ledgerTotalService.Get(clientId, fy, partyName);
        var aahMovements = ledgerTotalService.GetMovements(clientId, fy, partyName, fromDate, toDate);
        var link = tallyRepository.GetLinkForClient(clientId);

        DateTime? tallyLastSyncUtc = link is null
            ? null
            : link.LastMasterSyncUtc > DateTime.MinValue
                ? link.LastMasterSyncUtc
                : link.LastSeenUtc > DateTime.MinValue
                    ? link.LastSeenUtc
                    : null;

        var liveStatus = liveTallyStatusProvider?.Invoke(clientId);
        var isTallyLiveConnected = liveStatus?.IsLive ?? false;
        var hasLink = link is not null && !string.IsNullOrWhiteSpace(link.CompanyKey);
        string tallyLiveStatusSummary;
        if (liveStatus is { StatusText: var rawStatus } && !string.IsNullOrWhiteSpace(rawStatus))
        {
            tallyLiveStatusSummary = rawStatus.Trim();
        }
        else if (isTallyLiveConnected)
        {
            tallyLiveStatusSummary = hasLink
                ? $"Tally live connected ({link!.CompanyName})"
                : "Tally live connected";
        }
        else if (!hasLink)
        {
            tallyLiveStatusSummary = "No Tally company linked — offline";
        }
        else if (tallyLastSyncUtc.HasValue)
        {
            tallyLiveStatusSummary = $"Tally offline — cached snapshot (last sync {tallyLastSyncUtc.Value.ToLocalTime():dd-MMM-yyyy HH:mm})";
        }
        else
        {
            tallyLiveStatusSummary = $"Tally offline — cached snapshot ({link!.CompanyName})";
        }

        var snapshot = new PartyBookLedgerSnapshot
        {
            ClientId = clientId,
            FinancialYear = fy,
            PartyLedgerName = partyMaster?.Name?.Trim() ?? aahSummary?.LedgerName ?? partyName,
            PartyGroup = partyMaster?.Parent?.Trim() ?? string.Empty,
            PartyGstin = partyMaster?.Gstin?.Trim() ?? string.Empty,
            LinkedTallyCompany = link?.CompanyName ?? string.Empty,
            TallyLastSyncUtc = tallyLastSyncUtc,
            IsTallyLiveConnected = isTallyLiveConnected,
            TallyLiveStatusSummary = tallyLiveStatusSummary,
            AahOpeningBalance = aahSummary?.OpeningBalance ?? partyMaster?.OpeningBalance ?? 0m,
            AahClosingBalance = aahSummary?.ClosingBalance ?? partyMaster?.OpeningBalance ?? 0m,
            TallyOpeningBalance = hasLink ? (partyMaster?.OpeningBalance ?? 0m) : 0m
        };

        // Security Deposit Asset cross-check (Asset groups only; pick SINGLE best ledger name, sum balances across matched deposit asset ledgers)
        var partyKeywords = ExtractSignificantTokens(snapshot.PartyLedgerName);
        var depositMasters = authoritativeLedgers.Where(m =>
        {
            var mKey = TallyMasterIdentity.Key(m.Name);
            if (mKey.Length == 0 || mKey.Equals(partyKey, StringComparison.OrdinalIgnoreCase))
                return false;
            var root = ResolveRootGroup(m.Parent, groupParents);
            if (!IsAssetGroup(m.Parent, root))
                return false;
            var isDepositRelated =
                (m.Parent ?? string.Empty).Contains("Deposit", StringComparison.OrdinalIgnoreCase) ||
                root.Contains("DEPOSIT", StringComparison.OrdinalIgnoreCase) ||
                (m.Name ?? string.Empty).Contains("Security", StringComparison.OrdinalIgnoreCase) ||
                (m.Name ?? string.Empty).Contains("Deposit", StringComparison.OrdinalIgnoreCase);
            return isDepositRelated &&
                   partyKeywords.Any(k => (m.Name ?? string.Empty).Contains(k, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
        if (depositMasters.Length > 0)
        {
            var bestDeposit = depositMasters
                .OrderByDescending(d => (d.Name ?? string.Empty).Contains("Security", StringComparison.OrdinalIgnoreCase) &&
                                        (d.Name ?? string.Empty).Contains("Deposit", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => (d.Parent ?? string.Empty).Contains("Deposit", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => partyKeywords.Count(k => (d.Name ?? string.Empty).Contains(k, StringComparison.OrdinalIgnoreCase)))
                .ThenByDescending(d => Math.Abs(ledgerTotalService.Get(clientId, fy, d.Name)?.ClosingBalance ?? d.OpeningBalance ?? 0m))
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .First();
            snapshot.SecurityDepositAssetLedgerName = bestDeposit.Name.Trim();
            snapshot.SecurityDepositAssetBalance = depositMasters.Sum(d =>
                ledgerTotalService.Get(clientId, fy, d.Name)?.ClosingBalance ?? d.OpeningBalance ?? 0m);
        }

        // Pre-index source records so every AAH movement carries its exact PersistentRecordId, clean SourceModule & stable EntryId
        var cashByEntryId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var cashIds = new HashSet<long>();
        try
        {
            foreach (var ce in bankingRepository.GetCashEntries(clientId, fy) ?? [])
            {
                if (ce.Id > 0) cashIds.Add(ce.Id);
                if (!string.IsNullOrWhiteSpace(ce.EntryId) && ce.Id > 0)
                    cashByEntryId.TryAdd(ce.EntryId.Trim(), ce.Id);
            }
        }
        catch { /* non-fatal */ }

        var journalByNumber = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var journalIds = new HashSet<long>();
        try
        {
            foreach (var jv in journalRepository?.GetVouchers(clientId, fy) ?? [])
            {
                if (jv.PersistentId > 0) journalIds.Add(jv.PersistentId);
                if (!string.IsNullOrWhiteSpace(jv.VoucherNumber) && jv.PersistentId > 0)
                    journalByNumber.TryAdd(jv.VoucherNumber.Trim(), jv.PersistentId);
            }
        }
        catch { /* non-fatal */ }

        var purchaseByDocDate = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var pr in purchaseRepository?.GetRecords(clientId, fy) ?? [])
            {
                if (pr.PersistentId <= 0 || string.IsNullOrWhiteSpace(pr.DocumentNumber)) continue;
                var d = (pr.GstDate ?? pr.DocumentDate ?? default).Date;
                var key = $"{d:yyyyMMdd}|{NormalizeDocKey(pr.DocumentNumber)}|{TallyMasterIdentity.Key(pr.SupplierName)}";
                purchaseByDocDate.TryAdd(key, pr.PersistentId);
            }
        }
        catch { /* non-fatal */ }

        var salesByDocDate = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var sr in salesRepository?.GetRecords(clientId, fy) ?? [])
            {
                if (sr.PersistentId <= 0 || string.IsNullOrWhiteSpace(sr.DocumentNumber)) continue;
                var d = (sr.GstDate ?? sr.DocumentDate ?? default).Date;
                var key = $"{d:yyyyMMdd}|{NormalizeDocKey(sr.DocumentNumber)}|{TallyMasterIdentity.Key(sr.CustomerName)}";
                salesByDocDate.TryAdd(key, sr.PersistentId);
            }
        }
        catch { /* non-fatal */ }

        // Convert AAH movements with stable EntryId + PersistentRecordId + Clean SourceModule
        var usedEntryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seq = 1;
        foreach (var mv in aahMovements)
        {
            var rawSource = (mv.Source ?? string.Empty).Trim();
            var (cleanModule, recordId, baseEntryId) = ResolveAahMovementIdentity(
                rawSource, mv, partyKey, cashByEntryId, cashIds, journalByNumber, journalIds, purchaseByDocDate, salesByDocDate, seq++);

            var finalEntryId = baseEntryId;
            var dupSuffix = 2;
            while (!usedEntryIds.Add(finalEntryId))
                finalEntryId = $"{baseEntryId}#{dupSuffix++}";

            snapshot.AahEntries.Add(new PartyLedgerBookEntry
            {
                EntryId = finalEntryId,
                SourceSystem = "AAH",
                SourceModule = cleanModule,
                SourceKey = rawSource,
                PersistentRecordId = recordId,
                Date = mv.Date.Date,
                VoucherType = mv.VoucherType,
                VoucherNumber = mv.VoucherNumber,
                ReferenceNumber = mv.ReferenceNumber,
                DocumentKey = NormalizeDocKey(mv.VoucherOrReference),
                Narration = mv.Narration,
                OtherLedgers = mv.Particulars,
                Debit = mv.Debit,
                Credit = mv.Credit,
                CreatedByAah = true
            });
        }

        // Load exact per-ledger Tally entries using TallyVoucherXmlAuthority (with fallback to TallyVoucherIndex)
        if (hasLink)
        {
            snapshot.TallyEntries = LoadTallyEntriesForParty(link!.CompanyKey, fy, fromDate, toDate, partyKey);
            snapshot.TallyClosingBalance = Math.Round(
                snapshot.TallyOpeningBalance + snapshot.TallyEntries.Sum(e => e.Debit - e.Credit),
                2,
                MidpointRounding.AwayFromZero);
        }
        else
        {
            snapshot.TallyOpeningBalance = 0m;
            snapshot.TallyClosingBalance = 0m;
        }

        // Scan other ledgers in AAH Banking & Cash so misclassified entries (e.g. "Drawings") are surfaced!
        try
        {
            var bankTxs = bankingRepository.GetTransactions(clientId, fy, includeArchived: false);
            foreach (var tx in bankTxs)
            {
                if (tx.TransactionDate.Date < fromDate || tx.TransactionDate.Date > toDate) continue;
                var mode = (tx.Mode ?? string.Empty).Trim();
                if (mode.Equals("CONTRA", StringComparison.OrdinalIgnoreCase) ||
                    mode.Equals("ARCHIVED", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TallyMasterIdentity.Key(tx.LedgerName).Equals(partyKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (tx.Amount <= 0.005m) continue;

                var isPayment = mode.Equals("PAYMENT", StringComparison.OrdinalIgnoreCase) || tx.Debit > 0m;
                snapshot.OtherLedgerPaymentsAndReceipts.Add(new CrossLedgerCandidateEntry
                {
                    SourceSystem = "AAH",
                    SourceModule = "Banking",
                    RecordId = tx.Id,
                    Date = tx.TransactionDate.Date,
                    MappedLedgerName = string.IsNullOrWhiteSpace(tx.LedgerName) ? "(Unmapped)" : tx.LedgerName.Trim(),
                    VoucherType = isPayment ? "Payment" : "Receipt",
                    ReferenceNumber = tx.ReferenceNumber,
                    Narration = tx.Narration,
                    Debit = isPayment ? tx.Amount : 0m,
                    Credit = isPayment ? 0m : tx.Amount
                });
            }

            var cashRows = bankingRepository.GetCashEntries(clientId, fy);
            foreach (var ce in cashRows)
            {
                if (!ce.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase)) continue;
                if (ce.EntryDate.Date < fromDate || ce.EntryDate.Date > toDate) continue;
                var vType = (ce.VoucherType ?? string.Empty).Trim();
                if (vType.Equals("CONTRA", StringComparison.OrdinalIgnoreCase)) continue;
                var effectiveLedger = !string.IsNullOrWhiteSpace(ce.MappedMasterLedger)
                    ? ce.MappedMasterLedger.Trim()
                    : (ce.EntryLedger ?? string.Empty).Trim();
                if (TallyMasterIdentity.Key(effectiveLedger).Equals(partyKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (ce.Amount <= 0.005m) continue;
                snapshot.OtherLedgerPaymentsAndReceipts.Add(new CrossLedgerCandidateEntry
                {
                    SourceSystem = "AAH",
                    SourceModule = "Cash",
                    RecordId = ce.Id,
                    Date = ce.EntryDate.Date,
                    MappedLedgerName = effectiveLedger.Length > 0 ? effectiveLedger : "(Unmapped)",
                    VoucherType = vType,
                    ReferenceNumber = ce.ReferenceNumber,
                    Narration = ce.Narration,
                    Debit = ce.Debit,
                    Credit = ce.Credit
                });
            }
        }
        catch
        {
            // Non-fatal if Bank/Cash table not populated yet
        }

        return snapshot;
    }

    public IReadOnlyList<LedgerMasterSummaryItem> GetMasterLedgerCatalog(long clientId, string financialYear)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear)) return [];
        var masters = masterRepository.Get(clientId, financialYear.Trim(), includeArchived: false);
        var groupParents = BuildGroupParentMap(masters);
        var result = new List<LedgerMasterSummaryItem>();
        foreach (var m in SelectAuthoritativeLedgers(masters))
        {
            var name = (m.Name ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            var root = ResolveRootGroup(m.Parent, groupParents);
            var side = ClassifyNaturalSide(m.Parent, root);
            var rootCategory = side switch
            {
                LedgerNaturalSide.ExpensesOrAssets when IsAssetGroup(m.Parent, root) => "Asset",
                LedgerNaturalSide.ExpensesOrAssets => "Expense",
                LedgerNaturalSide.LiabilitiesOrIncomes when IsIncomeGroup(m.Parent, root) => "Income",
                LedgerNaturalSide.LiabilitiesOrIncomes => "Liability",
                _ => "Party / General"
            };
            result.Add(new LedgerMasterSummaryItem
            {
                Name = name,
                ParentGroup = (m.Parent ?? string.Empty).Trim(),
                RootCategory = rootCategory,
                NaturalSide = side,
                Source = (m.Source ?? string.Empty).Trim(),
                TallyMasterId = (m.TallyMasterId ?? string.Empty).Trim()
            });
        }

        return result.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public VoucherInspectionDetail? LoadAahVoucherDetail(
        long clientId,
        string financialYear,
        PartyLedgerBookEntry entry)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || entry is null)
            return null;

        var fy = financialYear.Trim();
        var module = entry.CleanModuleName;
        var masters = masterRepository.Get(clientId, fy, includeArchived: false) ?? [];
        var groupByLedger = SelectAuthoritativeLedgers(masters)
            .ToDictionary(m => TallyMasterIdentity.Key(m.Name), m => (m.Parent ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase);

        string LookupGroup(string? ledgerName) =>
            string.IsNullOrWhiteSpace(ledgerName)
                ? string.Empty
                : groupByLedger.GetValueOrDefault(TallyMasterIdentity.Key(ledgerName), string.Empty);

        if (module.Equals("Journal", StringComparison.OrdinalIgnoreCase))
        {
            var vouchers = journalRepository?.GetVouchers(clientId, fy) ?? [];
            JournalVoucher? jv = null;
            if (entry.PersistentRecordId > 0)
                jv = vouchers.FirstOrDefault(v => v.PersistentId == entry.PersistentRecordId);
            if (jv is null && !string.IsNullOrWhiteSpace(entry.VoucherNumber))
                jv = vouchers.FirstOrDefault(v =>
                    v.VoucherNumber.Equals(entry.VoucherNumber.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    v.VoucherDate.Date == entry.Date.Date);
            if (jv is null)
                jv = vouchers.FirstOrDefault(v =>
                    v.VoucherDate.Date == entry.Date.Date &&
                    (v.Lines ?? []).Any(l => Math.Abs(l.Amount - Math.Max(entry.Debit, entry.Credit)) <= 0.01m));

            if (jv is not null)
            {
                return new VoucherInspectionDetail
                {
                    SourceSystem = "AAH",
                    SourceModule = "Journal",
                    PersistentRecordId = jv.PersistentId,
                    VoucherType = string.IsNullOrWhiteSpace(jv.VoucherType) ? "Journal" : jv.VoucherType,
                    VoucherNumber = jv.VoucherNumber ?? string.Empty,
                    ReferenceNumber = jv.ReferenceNumber ?? string.Empty,
                    Date = jv.VoucherDate.Date,
                    Narration = jv.Narration ?? string.Empty,
                    CanAlterInline = jv.PersistentId > 0,
                    CanDeleteInAah = jv.PersistentId > 0,
                    Lines = (jv.Lines ?? [])
                        .OrderBy(l => l.LineNumber)
                        .Select(l => new VoucherDetailLine
                        {
                            DrCr = l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr",
                            LedgerName = l.LedgerName ?? string.Empty,
                            ParentGroup = LookupGroup(l.LedgerName),
                            Amount = Math.Abs(l.Amount),
                            LineRole = l.LineRole ?? string.Empty
                        })
                        .ToList()
                };
            }
        }
        else if (module.Equals("Cash", StringComparison.OrdinalIgnoreCase))
        {
            var cashEntries = bankingRepository.GetCashEntries(clientId, fy) ?? [];
            CashEntryRecord? ce = null;
            if (entry.PersistentRecordId > 0)
                ce = cashEntries.FirstOrDefault(c => c.Id == entry.PersistentRecordId);
            if (ce is null && !string.IsNullOrWhiteSpace(entry.VoucherNumber))
                ce = cashEntries.FirstOrDefault(c =>
                    c.EntryId.Equals(entry.VoucherNumber.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    c.ReferenceNumber.Equals(entry.VoucherNumber.Trim(), StringComparison.OrdinalIgnoreCase));
            if (ce is null)
                ce = cashEntries.FirstOrDefault(c =>
                    c.EntryDate.Date == entry.Date.Date &&
                    Math.Abs(c.Amount - Math.Max(entry.Debit, entry.Credit)) <= 0.01m);

            if (ce is not null)
            {
                var partyName = !string.IsNullOrWhiteSpace(ce.MappedMasterLedger) ? ce.MappedMasterLedger.Trim() : (ce.EntryLedger ?? string.Empty).Trim();
                var commonName = (ce.CommonLedger ?? string.Empty).Trim();
                var isPartyDr = ce.Debit > 0m;
                var amt = Math.Abs(ce.Amount);
                return new VoucherInspectionDetail
                {
                    SourceSystem = "AAH",
                    SourceModule = "Cash",
                    PersistentRecordId = ce.Id,
                    VoucherType = string.IsNullOrWhiteSpace(ce.VoucherType) ? (isPartyDr ? "Payment" : "Receipt") : ce.VoucherType,
                    VoucherNumber = !string.IsNullOrWhiteSpace(ce.EntryId) ? ce.EntryId : ce.Id.ToString(CultureInfo.InvariantCulture),
                    ReferenceNumber = ce.ReferenceNumber ?? string.Empty,
                    Date = ce.EntryDate.Date,
                    Narration = ce.Narration ?? string.Empty,
                    CommonLedger = commonName,
                    PartyLedgerName = partyName,
                    CanAlterInline = ce.Id > 0,
                    CanDeleteInAah = ce.Id > 0,
                    Lines =
                    [
                        new VoucherDetailLine
                        {
                            DrCr = isPartyDr ? "Dr" : "Cr",
                            LedgerName = partyName,
                            ParentGroup = LookupGroup(partyName),
                            Amount = amt,
                            LineRole = "Party"
                        },
                        new VoucherDetailLine
                        {
                            DrCr = isPartyDr ? "Cr" : "Dr",
                            LedgerName = commonName,
                            ParentGroup = LookupGroup(commonName),
                            Amount = amt,
                            LineRole = "Cash"
                        }
                    ]
                };
            }
        }
        else if (module.Equals("Banking", StringComparison.OrdinalIgnoreCase))
        {
            var accounts = (bankingRepository.GetAccounts(clientId, fy) ?? [])
                .GroupBy(a => a.Id)
                .ToDictionary(g => g.Key, g => g.First());
            var txs = bankingRepository.GetTransactions(clientId, fy, includeArchived: false) ?? [];
            BankTransactionRecord? tx = null;
            if (entry.PersistentRecordId > 0)
                tx = txs.FirstOrDefault(t => t.Id == entry.PersistentRecordId);
            if (tx is null)
                tx = txs.FirstOrDefault(t =>
                    t.TransactionDate.Date == entry.Date.Date &&
                    Math.Abs(t.Amount - Math.Max(entry.Debit, entry.Credit)) <= 0.01m &&
                    (string.IsNullOrWhiteSpace(entry.ReferenceNumber) ||
                     (t.ReferenceNumber ?? string.Empty).Equals(entry.ReferenceNumber.Trim(), StringComparison.OrdinalIgnoreCase)));

            if (tx is not null)
            {
                var bankLedger = accounts.TryGetValue(tx.BankAccountId, out var acc)
                    ? acc.AuthorityName
                    : (!string.IsNullOrWhiteSpace(tx.BankAccountName) ? tx.BankAccountName.Trim() : "Bank Account");
                var mappedLedger = string.IsNullOrWhiteSpace(tx.LedgerName) ? "(Unmapped)" : tx.LedgerName.Trim();
                var isPayment = (tx.Mode ?? string.Empty).Equals("PAYMENT", StringComparison.OrdinalIgnoreCase) || tx.Debit > 0m;
                var amt = Math.Abs(tx.Amount);
                return new VoucherInspectionDetail
                {
                    SourceSystem = "AAH",
                    SourceModule = "Banking",
                    PersistentRecordId = tx.Id,
                    VoucherType = string.IsNullOrWhiteSpace(tx.Mode) ? (isPayment ? "Payment" : "Receipt") : tx.Mode,
                    VoucherNumber = !string.IsNullOrWhiteSpace(tx.ReferenceNumber) ? tx.ReferenceNumber : $"BANK-{tx.Id}",
                    ReferenceNumber = tx.ReferenceNumber ?? string.Empty,
                    Date = tx.TransactionDate.Date,
                    Narration = tx.Narration ?? string.Empty,
                    CommonLedger = bankLedger,
                    PartyLedgerName = mappedLedger,
                    CanAlterInline = tx.Id > 0,
                    CanDeleteInAah = false,
                    Lines =
                    [
                        new VoucherDetailLine
                        {
                            DrCr = isPayment ? "Dr" : "Cr",
                            LedgerName = mappedLedger,
                            ParentGroup = LookupGroup(mappedLedger),
                            Amount = amt,
                            LineRole = "Mapped Ledger"
                        },
                        new VoucherDetailLine
                        {
                            DrCr = isPayment ? "Cr" : "Dr",
                            LedgerName = bankLedger,
                            ParentGroup = LookupGroup(bankLedger),
                            Amount = amt,
                            LineRole = "Bank Account"
                        }
                    ]
                };
            }
        }
        else if (module.Equals("Purchase", StringComparison.OrdinalIgnoreCase))
        {
            var records = purchaseRepository?.GetRecords(clientId, fy) ?? [];
            var docKey = NormalizeDocKey(entry.VoucherNumber.Length > 0 ? entry.VoucherNumber : entry.DocumentKey);
            var matched = records.Where(r =>
                (entry.PersistentRecordId > 0 && r.PersistentId == entry.PersistentRecordId) ||
                (docKey.Length > 0 &&
                 NormalizeDocKey(r.DocumentNumber).Equals(docKey, StringComparison.OrdinalIgnoreCase) &&
                 ((r.GstDate ?? r.DocumentDate ?? default).Date == entry.Date.Date))).ToList();
            if (matched.Count > 0)
            {
                var first = matched[0];
                var isDebitNote = (first.Destination ?? string.Empty).Contains("Debit", StringComparison.OrdinalIgnoreCase);
                var lines = new List<VoucherDetailLine>();
                var partyTotal = matched.Sum(r => Math.Abs(r.DocumentValue));
                lines.Add(new VoucherDetailLine
                {
                    DrCr = isDebitNote ? "Dr" : "Cr",
                    LedgerName = first.SupplierName ?? string.Empty,
                    ParentGroup = LookupGroup(first.SupplierName),
                    Amount = partyTotal,
                    LineRole = "Supplier"
                });
                foreach (var r in matched)
                {
                    if (Math.Abs(r.TaxableValue) > 0.005m)
                    {
                        lines.Add(new VoucherDetailLine
                        {
                            DrCr = isDebitNote ? "Cr" : "Dr",
                            LedgerName = string.IsNullOrWhiteSpace(r.PurchaseLedger) ? "Purchase Accounts" : r.PurchaseLedger,
                            ParentGroup = LookupGroup(r.PurchaseLedger),
                            Amount = Math.Abs(r.TaxableValue),
                            LineRole = "Taxable"
                        });
                    }
                    if (Math.Abs(r.Igst) > 0.005m) lines.Add(new VoucherDetailLine { DrCr = isDebitNote ? "Cr" : "Dr", LedgerName = "Input IGST", Amount = Math.Abs(r.Igst), LineRole = "Tax" });
                    if (Math.Abs(r.Cgst) > 0.005m) lines.Add(new VoucherDetailLine { DrCr = isDebitNote ? "Cr" : "Dr", LedgerName = "Input CGST", Amount = Math.Abs(r.Cgst), LineRole = "Tax" });
                    if (Math.Abs(r.Sgst) > 0.005m) lines.Add(new VoucherDetailLine { DrCr = isDebitNote ? "Cr" : "Dr", LedgerName = "Input SGST", Amount = Math.Abs(r.Sgst), LineRole = "Tax" });
                }
                return new VoucherInspectionDetail
                {
                    SourceSystem = "AAH",
                    SourceModule = "Purchase",
                    PersistentRecordId = first.PersistentId,
                    VoucherType = string.IsNullOrWhiteSpace(entry.VoucherType) ? (first.Destination ?? "Purchase") : entry.VoucherType,
                    VoucherNumber = first.DocumentNumber ?? string.Empty,
                    ReferenceNumber = first.DocumentNumber ?? string.Empty,
                    Date = (first.GstDate ?? first.DocumentDate ?? entry.Date).Date,
                    Narration = first.DifferenceDetails ?? entry.Narration ?? string.Empty,
                    PartyLedgerName = first.SupplierName ?? string.Empty,
                    CanAlterInline = false,
                    CanDeleteInAah = first.PersistentId > 0,
                    Lines = lines
                };
            }
        }
        else if (module.Equals("Sales", StringComparison.OrdinalIgnoreCase))
        {
            var records = salesRepository?.GetRecords(clientId, fy) ?? [];
            var docKey = NormalizeDocKey(entry.VoucherNumber.Length > 0 ? entry.VoucherNumber : entry.DocumentKey);
            var matched = records.Where(r =>
                (entry.PersistentRecordId > 0 && r.PersistentId == entry.PersistentRecordId) ||
                (docKey.Length > 0 &&
                 NormalizeDocKey(r.DocumentNumber).Equals(docKey, StringComparison.OrdinalIgnoreCase) &&
                 ((r.GstDate ?? r.DocumentDate ?? default).Date == entry.Date.Date))).ToList();
            if (matched.Count > 0)
            {
                var first = matched[0];
                var isCreditNote = (first.Destination ?? string.Empty).Contains("Credit", StringComparison.OrdinalIgnoreCase);
                var lines = new List<VoucherDetailLine>();
                var partyTotal = matched.Sum(r => Math.Abs(r.DocumentValue));
                lines.Add(new VoucherDetailLine
                {
                    DrCr = isCreditNote ? "Cr" : "Dr",
                    LedgerName = first.CustomerName ?? string.Empty,
                    ParentGroup = LookupGroup(first.CustomerName),
                    Amount = partyTotal,
                    LineRole = "Customer"
                });
                foreach (var r in matched)
                {
                    if (Math.Abs(r.TaxableValue) > 0.005m)
                    {
                        lines.Add(new VoucherDetailLine
                        {
                            DrCr = isCreditNote ? "Dr" : "Cr",
                            LedgerName = string.IsNullOrWhiteSpace(r.SalesLedger) ? "Sales Accounts" : r.SalesLedger,
                            ParentGroup = LookupGroup(r.SalesLedger),
                            Amount = Math.Abs(r.TaxableValue),
                            LineRole = "Taxable"
                        });
                    }
                    if (Math.Abs(r.Igst) > 0.005m) lines.Add(new VoucherDetailLine { DrCr = isCreditNote ? "Dr" : "Cr", LedgerName = "Output IGST", Amount = Math.Abs(r.Igst), LineRole = "Tax" });
                    if (Math.Abs(r.Cgst) > 0.005m) lines.Add(new VoucherDetailLine { DrCr = isCreditNote ? "Dr" : "Cr", LedgerName = "Output CGST", Amount = Math.Abs(r.Cgst), LineRole = "Tax" });
                    if (Math.Abs(r.Sgst) > 0.005m) lines.Add(new VoucherDetailLine { DrCr = isCreditNote ? "Dr" : "Cr", LedgerName = "Output SGST", Amount = Math.Abs(r.Sgst), LineRole = "Tax" });
                }
                return new VoucherInspectionDetail
                {
                    SourceSystem = "AAH",
                    SourceModule = "Sales",
                    PersistentRecordId = first.PersistentId,
                    VoucherType = string.IsNullOrWhiteSpace(entry.VoucherType) ? (first.Destination ?? "Sales") : entry.VoucherType,
                    VoucherNumber = first.DocumentNumber ?? string.Empty,
                    ReferenceNumber = first.DocumentNumber ?? string.Empty,
                    Date = (first.GstDate ?? first.DocumentDate ?? entry.Date).Date,
                    Narration = first.Narration ?? entry.Narration ?? string.Empty,
                    PartyLedgerName = first.CustomerName ?? string.Empty,
                    CanAlterInline = false,
                    CanDeleteInAah = false,
                    Lines = lines
                };
            }
        }

        // Fallback summary detail from entry snapshot itself
        var fallbackAmt = Math.Max(entry.Debit, entry.Credit);
        var fallbackLines = new List<VoucherDetailLine>();
        if (fallbackAmt > 0m)
        {
            fallbackLines.Add(new VoucherDetailLine
            {
                DrCr = entry.Debit >= entry.Credit ? "Dr" : "Cr",
                LedgerName = !string.IsNullOrWhiteSpace(entry.OtherLedgers) ? entry.OtherLedgers : entry.DisplayDoc,
                Amount = fallbackAmt
            });
        }
        return new VoucherInspectionDetail
        {
            SourceSystem = "AAH",
            SourceModule = module,
            PersistentRecordId = entry.PersistentRecordId,
            VoucherType = entry.VoucherType,
            VoucherNumber = entry.VoucherNumber,
            ReferenceNumber = entry.ReferenceNumber,
            Date = entry.Date,
            Narration = entry.Narration,
            CanAlterInline = false,
            CanDeleteInAah = false,
            Lines = fallbackLines
        };
    }

    public VoucherInspectionDetail? LoadTallyVoucherDetail(
        long clientId,
        string financialYear,
        string masterId)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(masterId))
            return null;

        var fy = financialYear.Trim();
        var cleanMasterId = masterId.Trim();
        var link = tallyRepository.GetLinkForClient(clientId);
        if (link is null || string.IsNullOrWhiteSpace(link.CompanyKey))
            return null;

        var (fromDate, toDate) = ResolveFyBounds(fy);
        var idx = tallyRepository.GetVoucherIndexRange(link.CompanyKey, fy, fromDate, toDate)
            .FirstOrDefault(v => v.MasterId.Equals(cleanMasterId, StringComparison.OrdinalIgnoreCase));
        var xmlSnap = tallyRepository
            .GetVoucherXmlAuthorityByMasterIds(link.CompanyKey, fy, [cleanMasterId])
            .FirstOrDefault();

        var masters = masterRepository.Get(clientId, fy, includeArchived: false) ?? [];
        var groupByLedger = SelectAuthoritativeLedgers(masters)
            .ToDictionary(m => TallyMasterIdentity.Key(m.Name), m => (m.Parent ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase);

        var lines = new List<VoucherDetailLine>();
        var voucherType = idx?.VoucherType ?? string.Empty;
        var voucherNumber = idx?.VoucherNumber ?? string.Empty;
        var reference = idx?.Reference ?? string.Empty;
        var narration = idx?.Narration ?? string.Empty;
        var guid = idx?.Guid ?? xmlSnap?.Guid ?? string.Empty;
        var alterId = idx?.AlterId ?? string.Empty;
        var voucherDate = (idx?.VoucherDate ?? xmlSnap?.VoucherDate ?? fromDate).Date;
        var rawXml = xmlSnap?.OriginalXml ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(rawXml))
        {
            try
            {
                var voucherElem = ParseTallyVoucherRoot(rawXml);
                if (voucherElem is not null)
                {
                    var vt = voucherElem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("VOUCHERTYPENAME", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                    var vn = voucherElem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("VOUCHERNUMBER", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                    var rf = voucherElem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("REFERENCE", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                    var nr = voucherElem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("NARRATION", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                    var al = voucherElem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("ALTERID", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                    var gd = voucherElem.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("GUID", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(vt)) voucherType = vt;
                    if (!string.IsNullOrWhiteSpace(vn)) voucherNumber = vn;
                    if (!string.IsNullOrWhiteSpace(rf)) reference = rf;
                    if (!string.IsNullOrWhiteSpace(nr)) narration = nr;
                    if (!string.IsNullOrWhiteSpace(al)) alterId = al;
                    if (!string.IsNullOrWhiteSpace(gd)) guid = gd;

                    foreach (var le in SelectVoucherLedgerEntryElements(voucherElem))
                    {
                        var name = le.Elements().FirstOrDefault(x => x.Name.LocalName.Equals("LEDGERNAME", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
                        var amtText = le.Elements().FirstOrDefault(x => x.Name.LocalName.Equals("AMOUNT", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
                        if (name.Length == 0 || !decimal.TryParse(amtText, NumberStyles.Any, CultureInfo.InvariantCulture, out var rawAmt) || rawAmt == 0m)
                            continue;
                        var isDr = ResolveTallyEntryIsDebit(le, rawAmt);
                        lines.Add(new VoucherDetailLine
                        {
                            DrCr = isDr ? "Dr" : "Cr",
                            LedgerName = name,
                            ParentGroup = groupByLedger.GetValueOrDefault(TallyMasterIdentity.Key(name), string.Empty),
                            Amount = Math.Abs(rawAmt)
                        });
                    }
                }
            }
            catch
            {
                // Ignore XML snippet parse failure; metadata from index still shown
            }
        }

        if (idx is null && xmlSnap is null)
            return null;

        return new VoucherInspectionDetail
        {
            SourceSystem = "Tally",
            SourceModule = "TallyXml",
            MasterId = cleanMasterId,
            AlterId = alterId,
            Guid = guid,
            VoucherType = voucherType,
            VoucherNumber = voucherNumber,
            ReferenceNumber = reference,
            Date = voucherDate,
            Narration = narration,
            PartyLedgerName = idx?.PartyLedger ?? string.Empty,
            CanAlterInline = false,
            CanDeleteInAah = false,
            CanImportFromTally = lines.Count >= 2,
            Lines = lines,
            RawXmlSnippet = rawXml.Length > 4000 ? rawXml[..4000] + "…" : rawXml
        };
    }

    public IReadOnlyList<CrossLedgerCandidateEntry> SearchAllClientVoucherCandidates(
        long clientId,
        string financialYear,
        string excludePartyLedgerName,
        string? searchText = null)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return [];

        var fy = financialYear.Trim();
        var (fromDate, toDate) = ResolveFyBounds(fy);
        var excludeKey = TallyMasterIdentity.Key(excludePartyLedgerName ?? string.Empty);
        var q = (searchText ?? string.Empty).Trim();
        var normalizedQ = q.Replace(",", string.Empty, StringComparison.Ordinal);
        var inCulture = CultureInfo.GetCultureInfo("en-IN");

        bool MatchesQuery(DateTime dt, string ledger, string voucherNo, string refNo, string narr, decimal dr, decimal cr)
        {
            if (q.Length == 0) return true;
            if (ledger.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                voucherNo.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                refNo.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                narr.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                dt.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture).Contains(q, StringComparison.OrdinalIgnoreCase))
                return true;

            var amt = Math.Max(dr, cr);
            return amt > 0m &&
                   (amt.ToString("N2", inCulture).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    amt.ToString("0.00", CultureInfo.InvariantCulture).Contains(normalizedQ, StringComparison.OrdinalIgnoreCase) ||
                    amt.ToString("0.##", CultureInfo.InvariantCulture).Contains(normalizedQ, StringComparison.OrdinalIgnoreCase));
        }

        var list = new List<CrossLedgerCandidateEntry>();

        try
        {
            foreach (var tx in bankingRepository.GetTransactions(clientId, fy, includeArchived: false) ?? [])
            {
                if (tx.TransactionDate.Date < fromDate || tx.TransactionDate.Date > toDate) continue;
                var mode = (tx.Mode ?? string.Empty).Trim();
                if (mode.Equals("CONTRA", StringComparison.OrdinalIgnoreCase) || mode.Equals("ARCHIVED", StringComparison.OrdinalIgnoreCase)) continue;
                if (tx.Amount <= 0.005m) continue;
                var mapped = string.IsNullOrWhiteSpace(tx.LedgerName) ? "(Unmapped)" : tx.LedgerName.Trim();
                if (excludeKey.Length > 0 && TallyMasterIdentity.Key(mapped).Equals(excludeKey, StringComparison.OrdinalIgnoreCase)) continue;
                var isPayment = mode.Equals("PAYMENT", StringComparison.OrdinalIgnoreCase) || tx.Debit > 0m;
                var dr = isPayment ? tx.Amount : 0m;
                var cr = isPayment ? 0m : tx.Amount;
                if (!MatchesQuery(tx.TransactionDate.Date, mapped, string.Empty, tx.ReferenceNumber ?? string.Empty, tx.Narration ?? string.Empty, dr, cr))
                    continue;
                list.Add(new CrossLedgerCandidateEntry
                {
                    SourceSystem = "AAH",
                    SourceModule = "Banking",
                    RecordId = tx.Id,
                    Date = tx.TransactionDate.Date,
                    MappedLedgerName = mapped,
                    VoucherType = isPayment ? "Payment" : "Receipt",
                    ReferenceNumber = tx.ReferenceNumber ?? string.Empty,
                    Narration = tx.Narration ?? string.Empty,
                    Debit = dr,
                    Credit = cr
                });
            }
        }
        catch { /* non-fatal */ }

        try
        {
            foreach (var ce in bankingRepository.GetCashEntries(clientId, fy) ?? [])
            {
                if (!ce.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase)) continue;
                if (ce.EntryDate.Date < fromDate || ce.EntryDate.Date > toDate) continue;
                if ((ce.VoucherType ?? string.Empty).Trim().Equals("CONTRA", StringComparison.OrdinalIgnoreCase)) continue;
                if (ce.Amount <= 0.005m) continue;
                var mapped = !string.IsNullOrWhiteSpace(ce.MappedMasterLedger) ? ce.MappedMasterLedger.Trim() : (ce.EntryLedger ?? string.Empty).Trim();
                if (mapped.Length == 0) mapped = "(Unmapped)";
                if (excludeKey.Length > 0 && TallyMasterIdentity.Key(mapped).Equals(excludeKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (!MatchesQuery(ce.EntryDate.Date, mapped, ce.EntryId ?? string.Empty, ce.ReferenceNumber ?? string.Empty, ce.Narration ?? string.Empty, ce.Debit, ce.Credit))
                    continue;
                list.Add(new CrossLedgerCandidateEntry
                {
                    SourceSystem = "AAH",
                    SourceModule = "Cash",
                    RecordId = ce.Id,
                    Date = ce.EntryDate.Date,
                    MappedLedgerName = mapped,
                    VoucherType = ce.VoucherType ?? string.Empty,
                    VoucherNumber = ce.EntryId ?? string.Empty,
                    ReferenceNumber = ce.ReferenceNumber ?? string.Empty,
                    Narration = ce.Narration ?? string.Empty,
                    Debit = ce.Debit,
                    Credit = ce.Credit
                });
            }
        }
        catch { /* non-fatal */ }

        try
        {
            foreach (var jv in journalRepository?.GetVouchers(clientId, fy) ?? [])
            {
                if (jv.PersistentId <= 0 || jv.VoucherDate.Date < fromDate || jv.VoucherDate.Date > toDate) continue;
                var lines = jv.Lines ?? [];
                if (excludeKey.Length > 0 && lines.Any(l => TallyMasterIdentity.Key(l.LedgerName).Equals(excludeKey, StringComparison.OrdinalIgnoreCase)))
                    continue;
                foreach (var line in lines)
                {
                    if (Math.Abs(line.Amount) <= 0.005m || string.IsNullOrWhiteSpace(line.LedgerName)) continue;
                    var isDr = line.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase);
                    var dr = isDr ? Math.Abs(line.Amount) : 0m;
                    var cr = isDr ? 0m : Math.Abs(line.Amount);
                    if (!MatchesQuery(jv.VoucherDate.Date, line.LedgerName.Trim(), jv.VoucherNumber ?? string.Empty, jv.ReferenceNumber ?? string.Empty, jv.Narration ?? string.Empty, dr, cr))
                        continue;
                    list.Add(new CrossLedgerCandidateEntry
                    {
                        SourceSystem = "AAH",
                        SourceModule = "Journal",
                        RecordId = jv.PersistentId,
                        Date = jv.VoucherDate.Date,
                        MappedLedgerName = line.LedgerName.Trim(),
                        VoucherType = string.IsNullOrWhiteSpace(jv.VoucherType) ? "Journal" : jv.VoucherType,
                        VoucherNumber = jv.VoucherNumber ?? string.Empty,
                        ReferenceNumber = jv.ReferenceNumber ?? string.Empty,
                        Narration = jv.Narration ?? string.Empty,
                        Debit = dr,
                        Credit = cr
                    });
                }
            }
        }
        catch { /* non-fatal */ }

        return list
            .OrderByDescending(x => x.Date)
            .ThenByDescending(x => Math.Max(x.Debit, x.Credit))
            .Take(250)
            .ToArray();
    }

    private static (string CleanModule, long RecordId, string BaseEntryId) ResolveAahMovementIdentity(
        string rawSource,
        LedgerMovementDetail mv,
        string partyKey,
        Dictionary<string, long> cashByEntryId,
        HashSet<long> cashIds,
        Dictionary<string, long> journalByNumber,
        HashSet<long> journalIds,
        Dictionary<string, long> purchaseByDocDate,
        Dictionary<string, long> salesByDocDate,
        int fallbackSeq)
    {
        var parts = rawSource.Split('|', StringSplitOptions.None);
        var prefix = parts.Length > 0 ? parts[0].Trim().ToUpperInvariant() : string.Empty;

        if (prefix == "BANK")
        {
            long id = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0L;
            var entryId = id > 0 ? $"BANK:{id}" : $"BANK:{mv.Date:yyyyMMdd}:{Math.Max(mv.Debit, mv.Credit):0.00}:{fallbackSeq}";
            return ("Banking", id, entryId);
        }

        if (prefix == "CASH")
        {
            var token = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            long id = 0L;
            if (token.Length > 0 && cashByEntryId.TryGetValue(token, out var foundByEntry))
                id = foundByEntry;
            else if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) && cashIds.Contains(parsedId))
                id = parsedId;
            else if (!string.IsNullOrWhiteSpace(mv.VoucherNumber) && cashByEntryId.TryGetValue(mv.VoucherNumber.Trim(), out var foundByVNo))
                id = foundByVNo;

            var entryId = id > 0
                ? $"CASH:{id}"
                : token.Length > 0
                    ? $"CASH:{token}"
                    : $"CASH:{mv.Date:yyyyMMdd}:{Math.Max(mv.Debit, mv.Credit):0.00}:{fallbackSeq}";
            return ("Cash", id, entryId);
        }

        if (prefix == "JOURNAL")
        {
            long id = 0L;
            var vNo = (mv.VoucherNumber ?? string.Empty).Trim();
            if (vNo.Length > 0 && journalByNumber.TryGetValue(vNo, out var foundByNum))
                id = foundByNum;
            else if (parts.Length > 2 && parts[1].Equals("MANUAL", StringComparison.OrdinalIgnoreCase))
            {
                var token = parts[2].Trim();
                if (journalByNumber.TryGetValue(token, out var foundByTok))
                    id = foundByTok;
                else if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) && journalIds.Contains(parsedId))
                    id = parsedId;
            }

            var entryId = id > 0
                ? $"JRN:{id}"
                : vNo.Length > 0
                    ? $"JRN:{NormalizeDocKey(vNo)}:{mv.Date:yyyyMMdd}"
                    : $"JRN:{mv.Date:yyyyMMdd}:{Math.Max(mv.Debit, mv.Credit):0.00}:{fallbackSeq}";
            return ("Journal", id, entryId);
        }

        if (prefix == "PURCHASE")
        {
            var docKey = NormalizeDocKey(!string.IsNullOrWhiteSpace(mv.VoucherNumber) ? mv.VoucherNumber : mv.ReferenceNumber);
            var lookup = $"{mv.Date:yyyyMMdd}|{docKey}|{partyKey}";
            var id = purchaseByDocDate.GetValueOrDefault(lookup, 0L);
            var entryId = id > 0
                ? $"PUR:{id}:{docKey}"
                : $"PUR:{docKey}:{mv.Date:yyyyMMdd}:{Math.Max(mv.Debit, mv.Credit):0.00}";
            return ("Purchase", id, entryId);
        }

        if (prefix == "SALES")
        {
            var docKey = NormalizeDocKey(!string.IsNullOrWhiteSpace(mv.VoucherNumber) ? mv.VoucherNumber : mv.ReferenceNumber);
            var lookup = $"{mv.Date:yyyyMMdd}|{docKey}|{partyKey}";
            var id = salesByDocDate.GetValueOrDefault(lookup, 0L);
            var entryId = id > 0
                ? $"SLS:{id}:{docKey}"
                : $"SLS:{docKey}:{mv.Date:yyyyMMdd}:{Math.Max(mv.Debit, mv.Credit):0.00}";
            return ("Sales", id, entryId);
        }

        return (rawSource.Length > 0 ? rawSource : "AAH", 0L, $"AAH:{fallbackSeq}");
    }

    private List<PartyLedgerBookEntry> LoadTallyEntriesForParty(
        string companyKey,
        string fy,
        DateTime fromDate,
        DateTime toDate,
        string partyKey)
    {
        var indexRecords = tallyRepository.GetVoucherIndexRange(companyKey, fy, fromDate, toDate)
            .Where(v => VoucherTouchesParty(v, partyKey))
            .ToArray();
        if (indexRecords.Length == 0) return [];

        var xmlByMasterId = tallyRepository
            .GetVoucherXmlAuthorityByMasterIds(companyKey, fy, indexRecords.Select(v => v.MasterId))
            .ToDictionary(x => x.MasterId, StringComparer.OrdinalIgnoreCase);

        var list = new List<PartyLedgerBookEntry>(indexRecords.Length);
        foreach (var idx in indexRecords)
        {
            decimal dr = 0m;
            decimal cr = 0m;
            var otherLedgers = new List<string>();
            var parsedXml = false;

            if (xmlByMasterId.TryGetValue(idx.MasterId, out var xmlSnap) && !string.IsNullOrWhiteSpace(xmlSnap.OriginalXml))
            {
                if (IsCancelledOrOptionalVoucherXml(xmlSnap.OriginalXml))
                    continue;
                if (TryExtractLedgerAmountsFromTallyXml(xmlSnap.OriginalXml, partyKey, out dr, out cr, out otherLedgers))
                    parsedXml = true;
            }

            if (!parsedXml)
            {
                // Fallback to index sign if XML authority unavailable
                var vt = (idx.VoucherType ?? string.Empty).Trim().ToUpperInvariant();
                var inDebit = ContainsLedgerToken(idx.DebitLedgers, partyKey);
                var inCredit = ContainsLedgerToken(idx.CreditLedgers, partyKey);
                if (inDebit && !inCredit) dr = Math.Abs(idx.Amount);
                else if (inCredit && !inDebit) cr = Math.Abs(idx.Amount);
                else if (vt is "PAYMENT" or "DEBIT NOTE" or "SALES") dr = Math.Abs(idx.Amount);
                else cr = Math.Abs(idx.Amount);
                otherLedgers = [inDebit ? idx.CreditLedgers : idx.DebitLedgers];
            }

            if (dr == 0m && cr == 0m) continue;

            list.Add(new PartyLedgerBookEntry
            {
                EntryId = $"TALLY-{idx.MasterId}",
                SourceSystem = "Tally",
                SourceModule = "TallyXml",
                MasterId = idx.MasterId,
                Date = (idx.VoucherDate ?? fromDate).Date,
                VoucherType = idx.VoucherType ?? string.Empty,
                VoucherNumber = idx.VoucherNumber ?? string.Empty,
                ReferenceNumber = idx.Reference ?? string.Empty,
                DocumentKey = NormalizeDocKey(!string.IsNullOrWhiteSpace(idx.Reference) ? idx.Reference : idx.VoucherNumber),
                Narration = idx.Narration ?? string.Empty,
                OtherLedgers = string.Join(", ", otherLedgers.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)),
                Debit = dr,
                Credit = cr
            });
        }

        return list.OrderBy(e => e.Date).ThenBy(e => e.VoucherType).ThenBy(e => e.VoucherNumber).ToList();
    }

    private Dictionary<string, decimal> ComputeAllTallyLedgerNetMovements(string companyKey, string fy, DateTime fromDate, DateTime toDate)
    {
        var totals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var indexRecords = tallyRepository.GetVoucherIndexRange(companyKey, fy, fromDate, toDate);
        if (indexRecords.Count == 0) return totals;

        var xmlByMasterId = tallyRepository
            .GetVoucherXmlAuthorityByMasterIds(companyKey, fy, indexRecords.Select(v => v.MasterId))
            .ToDictionary(x => x.MasterId, StringComparer.OrdinalIgnoreCase);

        foreach (var idx in indexRecords)
        {
            if (xmlByMasterId.TryGetValue(idx.MasterId, out var xmlSnap) && !string.IsNullOrWhiteSpace(xmlSnap.OriginalXml))
            {
                if (IsCancelledOrOptionalVoucherXml(xmlSnap.OriginalXml))
                    continue;
                foreach (var (ledgerKey, netSigned) in ExtractAllLedgerSignedTotals(xmlSnap.OriginalXml))
                {
                    totals[ledgerKey] = totals.GetValueOrDefault(ledgerKey) + netSigned;
                }
            }
            else if (!string.IsNullOrWhiteSpace(idx.PartyLedger))
            {
                var pKey = TallyMasterIdentity.Key(idx.PartyLedger);
                var vt = (idx.VoucherType ?? string.Empty).Trim().ToUpperInvariant();
                var sign = vt is "PAYMENT" or "DEBIT NOTE" or "SALES" ? 1m : -1m;
                totals[pKey] = totals.GetValueOrDefault(pKey) + (Math.Abs(idx.Amount) * sign);
            }
        }
        return totals;
    }

    public static bool TryExtractLedgerAmountsFromTallyXml(
        string xml,
        string targetPartyKey,
        out decimal debit,
        out decimal credit,
        out List<string> otherLedgers)
    {
        debit = 0m;
        credit = 0m;
        otherLedgers = [];

        try
        {
            var voucher = ParseTallyVoucherRoot(xml);
            if (voucher is null || IsCancelledOrOptionalTallyVoucher(voucher))
                return false;

            var entries = SelectVoucherLedgerEntryElements(voucher);
            if (entries.Length == 0) return false;

            foreach (var entry in entries)
            {
                var name = entry.Elements().FirstOrDefault(x => x.Name.LocalName.Equals("LEDGERNAME", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
                var amtText = entry.Elements().FirstOrDefault(x => x.Name.LocalName.Equals("AMOUNT", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
                if (name.Length == 0 || !decimal.TryParse(amtText, NumberStyles.Any, CultureInfo.InvariantCulture, out var rawAmt) || rawAmt == 0m)
                    continue;

                var isDebit = ResolveTallyEntryIsDebit(entry, rawAmt);
                var absAmt = Math.Abs(rawAmt);

                if (TallyMasterIdentity.Key(name).Equals(targetPartyKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (isDebit) debit += absAmt;
                    else credit += absAmt;
                }
                else
                {
                    otherLedgers.Add(name);
                }
            }
            return debit > 0m || credit > 0m;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<(string LedgerKey, decimal NetSigned)> ExtractAllLedgerSignedTotals(string xml)
    {
        Dictionary<string, decimal> map = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var voucher = ParseTallyVoucherRoot(xml);
            if (voucher is null || IsCancelledOrOptionalTallyVoucher(voucher))
                return [];

            foreach (var entry in SelectVoucherLedgerEntryElements(voucher))
            {
                var name = entry.Elements().FirstOrDefault(x => x.Name.LocalName.Equals("LEDGERNAME", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
                var amtText = entry.Elements().FirstOrDefault(x => x.Name.LocalName.Equals("AMOUNT", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
                if (name.Length == 0 || !decimal.TryParse(amtText, NumberStyles.Any, CultureInfo.InvariantCulture, out var rawAmt) || rawAmt == 0m)
                    continue;

                var isDebit = ResolveTallyEntryIsDebit(entry, rawAmt);
                var absAmt = Math.Abs(rawAmt);
                // Signed model: Dr positive (+), Cr negative (-)
                var signed = isDebit ? absAmt : -absAmt;
                var k = TallyMasterIdentity.Key(name);
                map[k] = map.GetValueOrDefault(k) + signed;
            }
        }
        catch
        {
            // Ignore malformed snippet
        }
        return map.Select(kvp => (kvp.Key, kvp.Value));
    }

    private static XElement? ParseTallyVoucherRoot(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        var sanitized = Regex.Replace(xml, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", "");
        var doc = XDocument.Parse(sanitized, LoadOptions.None);
        if (doc.Root is null) return null;
        if (doc.Root.Name.LocalName.Equals("VOUCHER", StringComparison.OrdinalIgnoreCase))
            return doc.Root;
        return doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("VOUCHER", StringComparison.OrdinalIgnoreCase))
               ?? doc.Root;
    }

    private static bool IsCancelledOrOptionalVoucherXml(string xml)
    {
        try
        {
            var voucher = ParseTallyVoucherRoot(xml);
            return voucher is not null && IsCancelledOrOptionalTallyVoucher(voucher);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCancelledOrOptionalTallyVoucher(XElement voucher)
    {
        static bool IsYes(string? value) =>
            (value ?? string.Empty).Trim().Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
            (value ?? string.Empty).Trim().Equals("1", StringComparison.Ordinal);

        foreach (var flag in new[] { "ISCANCELLED", "ISOPTIONAL", "ISDELETED" })
        {
            var attr = voucher.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(flag, StringComparison.OrdinalIgnoreCase));
            if (attr is not null && IsYes(attr.Value)) return true;
            var elem = voucher.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(flag, StringComparison.OrdinalIgnoreCase));
            if (elem is not null && IsYes(elem.Value)) return true;
        }
        return false;
    }

    private static XElement[] SelectVoucherLedgerEntryElements(XElement voucher)
    {
        var allEntries = voucher.Descendants()
            .Where(e => e.Name.LocalName.Equals("ALLLEDGERENTRIES.LIST", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (allEntries.Length > 0)
            return allEntries;

        return voucher.Descendants()
            .Where(e => e.Name.LocalName.Equals("LEDGERENTRIES.LIST", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static bool ResolveTallyEntryIsDebit(XElement entry, decimal rawAmt)
    {
        var deemedPositive = entry.Elements()
            .FirstOrDefault(x => x.Name.LocalName.Equals("ISDEEMEDPOSITIVE", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim() ?? string.Empty;
        if (deemedPositive.Equals("Yes", StringComparison.OrdinalIgnoreCase))
            return true;
        if (deemedPositive.Equals("No", StringComparison.OrdinalIgnoreCase))
            return false;
        return rawAmt < 0m;
    }

    private static IReadOnlyList<MasterRecord> SelectAuthoritativeLedgers(IReadOnlyList<MasterRecord> masters) =>
        masters
            .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
                        !m.IsArchived &&
                        !string.IsNullOrWhiteSpace(m.Name))
            .GroupBy(m => TallyMasterIdentity.Key(m.Name), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0)
            .Select(g => g
                .OrderByDescending(m => (m.Source ?? string.Empty).Contains("Tally", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(m => m.OpeningBalance.HasValue)
                .ThenBy(m => m.PersistentId)
                .First())
            .ToArray();

    private static bool VoucherTouchesParty(TallyVoucherIndexRecord v, string partyKey) =>
        TallyMasterIdentity.Key(v.PartyLedger).Equals(partyKey, StringComparison.OrdinalIgnoreCase) ||
        ContainsLedgerToken(v.DebitLedgers, partyKey) ||
        ContainsLedgerToken(v.CreditLedgers, partyKey);

    private static bool ContainsLedgerToken(string pipeList, string targetKey) =>
        (pipeList ?? string.Empty)
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(token => TallyMasterIdentity.Key(token).Equals(targetKey, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeDocKey(string? raw) =>
        new((raw ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static (DateTime From, DateTime To) ResolveFyBounds(string fy)
    {
        var parts = (fy ?? string.Empty).Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 1 && int.TryParse(parts[0], out var y) && y >= 1900 && y <= 9998)
            return (new DateTime(y, 4, 1), new DateTime(y + 1, 3, 31));
        var now = DateTime.Today;
        var sy = now.Month >= 4 ? now.Year : now.Year - 1;
        return (new DateTime(sy, 4, 1), new DateTime(sy + 1, 3, 31));
    }

    private static Dictionary<string, string> BuildGroupParentMap(IReadOnlyList<MasterRecord> masters)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in masters.Where(m => m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase) && !m.IsArchived))
        {
            var gk = NormalizeGroupWords(g.Name);
            var pk = NormalizeGroupWords(g.Parent);
            if (gk.Length > 0 && !map.ContainsKey(gk))
                map[gk] = pk;
        }
        return map;
    }

    private static string ResolveRootGroup(string? parentGroup, Dictionary<string, string> groupParents)
    {
        var initial = NormalizeGroupWords(parentGroup);
        var current = initial;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (current.Length > 0 && visited.Add(current))
        {
            if (ExpenseOrAssetRoots.Contains(current) || LiabilityOrIncomeRoots.Contains(current))
                return current;
            if (!groupParents.TryGetValue(current, out var next) || next.Length == 0 || next.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
                break;
            current = next;
        }
        return current.Length > 0 ? current : initial;
    }

    private static string NormalizeGroupWords(string? group) =>
        Regex.Replace(Regex.Replace((group ?? string.Empty).ToUpperInvariant(), @"[^A-Z0-9]+", " ").Trim(), @"\s+", " ");

    private static bool IsPartyOverviewCandidate(string? parent, string root)
    {
        var n = NormalizeGroupWords(parent);
        return PartyGroups.Contains(n) || PartyGroups.Contains(root) || (n.Contains("DEPOSIT") && IsAssetGroup(parent, root));
    }

    public static LedgerNaturalSide ClassifyNaturalSide(string? parentGroup, string? rootGroup = null)
    {
        var n = NormalizeGroupWords(parentGroup);
        var r = string.IsNullOrWhiteSpace(rootGroup) ? n : NormalizeGroupWords(rootGroup);
        if (PartyGroups.Contains(n) || PartyGroups.Contains(r))
        {
            return n.Contains("DEBTOR") || r.Contains("DEBTOR")
                ? LedgerNaturalSide.ExpensesOrAssets
                : LedgerNaturalSide.LiabilitiesOrIncomes;
        }
        if (LiabilityOrIncomeRoots.Contains(n) || LiabilityOrIncomeRoots.Contains(r) ||
            n.Contains("BANK OD") || r.Contains("BANK OD") ||
            n.Contains("BANK OCC") || r.Contains("BANK OCC") ||
            n.Contains("OVERDRAFT") || r.Contains("OVERDRAFT"))
            return LedgerNaturalSide.LiabilitiesOrIncomes;
        if (ExpenseOrAssetRoots.Contains(n) || ExpenseOrAssetRoots.Contains(r))
            return LedgerNaturalSide.ExpensesOrAssets;
        if (n.Contains("INCOME") || n.Contains("SALES") || n.Contains("LIABILITY") || n.Contains("LIABILITIES") ||
            n.Contains("DUTIES") || n.Contains("CAPITAL") || n.Contains("PAYABLE") ||
            (n.Contains("LOAN") && !n.Contains("ADVANCE") && !n.Contains("ASSET")))
            return LedgerNaturalSide.LiabilitiesOrIncomes;
        if (n.Contains("EXPENSE") || n.Contains("PURCHASE") || n.Contains("ASSET") || n.Contains("DEPOSIT") ||
            n.Contains("RECEIVABLE") || n.Contains("BANK") || n.Contains("CASH"))
            return LedgerNaturalSide.ExpensesOrAssets;
        return LedgerNaturalSide.Unknown;
    }

    private static bool IsAssetGroup(string? parent, string root)
    {
        var n = NormalizeGroupWords(parent);
        var r = string.IsNullOrWhiteSpace(root) ? n : NormalizeGroupWords(root);
        if (LiabilityOrIncomeRoots.Contains(n) || LiabilityOrIncomeRoots.Contains(r) ||
            n.Contains("LIABILITY") || n.Contains("LIABILITIES") || n.Contains("PAYABLE") ||
            n.Contains("BANK OD") || n.Contains("BANK OCC") || n.Contains("OVERDRAFT") ||
            n.Contains("EXPENSE") || n.Contains("PURCHASE") || n.Contains("INCOME") || n.Contains("SALES"))
            return false;
        var text = $"{n} {r}";
        return text.Contains("ASSET") || text.Contains("DEPOSIT") || text.Contains("INVESTMENT") ||
               text.Contains("BANK") || text.Contains("CASH") || text.Contains("DEBTOR") ||
               text.Contains("STOCK") || text.Contains("LOANS ADVANCES");
    }

    private static bool IsIncomeGroup(string? parent, string root)
    {
        var text = $"{parent} {root}".ToUpperInvariant();
        return text.Contains("INCOME") || text.Contains("SALES");
    }

    private static string[] ExtractSignificantTokens(string name) =>
        (name ?? string.Empty)
            .Split([' ', '-', '_', '.', '&', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 3 && !t.Equals("LIMITED", StringComparison.OrdinalIgnoreCase) && !t.Equals("LTD", StringComparison.OrdinalIgnoreCase) && !t.Equals("PVT", StringComparison.OrdinalIgnoreCase) && !t.Equals("CEMENT", StringComparison.OrdinalIgnoreCase) && !t.Equals("CEMENTS", StringComparison.OrdinalIgnoreCase) && !t.Equals("TRADERS", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
