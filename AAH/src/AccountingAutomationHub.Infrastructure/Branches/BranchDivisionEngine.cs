using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Branches;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Branches;

public sealed class BranchDivisionEngine
{
    private const decimal AmountTolerance = 0.01m;
    private const int MaxClearingLagDays = 3;

    private readonly string _databasePath;
    private readonly SqliteInternalBranchAccountRepository _branchAccounts;
    private readonly SqliteClientRepository _clients;
    private readonly SqliteMasterRepository _masters;
    private readonly SqliteBankingRepository _banking;
    private readonly SqliteJournalRepository _journals;
    private readonly SqliteBranchDivisionRepository _links;
    private readonly Action<long, string>? _onBooksChanged;
    private readonly Action<long, string, long, string>? _onCounterpartJournalDeleted;

    public BranchDivisionEngine(
        string databasePath,
        Action<long, string>? onBooksChanged = null,
        Action<long, string, long, string>? onCounterpartJournalDeleted = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        _databasePath = databasePath;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
        _branchAccounts = new SqliteInternalBranchAccountRepository(databasePath);
        _clients = new SqliteClientRepository(databasePath);
        _masters = new SqliteMasterRepository(connectionString);
        _banking = new SqliteBankingRepository(connectionString);
        _journals = new SqliteJournalRepository(connectionString);
        _links = new SqliteBranchDivisionRepository(databasePath);
        _onBooksChanged = onBooksChanged;
        _onCounterpartJournalDeleted = onCounterpartJournalDeleted;
    }

    public BranchDivisionEngine(
        SqliteInternalBranchAccountRepository branchAccounts,
        SqliteClientRepository clients,
        SqliteMasterRepository masters,
        SqliteBankingRepository banking,
        SqliteJournalRepository journals,
        SqliteBranchDivisionRepository links,
        Action<long, string>? onBooksChanged = null,
        Action<long, string, long, string>? onCounterpartJournalDeleted = null,
        string databasePath = "")
    {
        _databasePath = databasePath;
        _branchAccounts = branchAccounts ?? throw new ArgumentNullException(nameof(branchAccounts));
        _clients = clients ?? throw new ArgumentNullException(nameof(clients));
        _masters = masters ?? throw new ArgumentNullException(nameof(masters));
        _banking = banking ?? throw new ArgumentNullException(nameof(banking));
        _journals = journals ?? throw new ArgumentNullException(nameof(journals));
        _links = links ?? throw new ArgumentNullException(nameof(links));
        _onBooksChanged = onBooksChanged;
        _onCounterpartJournalDeleted = onCounterpartJournalDeleted;
    }

    public bool HasBranches(long clientId) => GetBranchFamily(clientId) is not null;

    public BranchFamily? GetBranchFamily(long clientId)
    {
        if (clientId <= 0) return null;
        var owner = _branchAccounts.FindByChild(clientId);
        var parentId = owner?.ParentClientId ?? clientId;
        var parent = _clients.GetById(parentId);
        if (parent is null || parent.IsArchived || string.IsNullOrWhiteSpace(parent.FinancialYear))
            return null;

        var rawLinks = _branchAccounts.FindByParent(parentId);
        if (rawLinks.Count < 2) return null;

        var siblings = new List<BranchSiblingInfo>();
        foreach (var link in rawLinks)
        {
            var child = _clients.GetById(link.ChildClientId);
            if (child is null || child.IsArchived ||
                !child.FinancialYear.Equals(parent.FinancialYear, StringComparison.OrdinalIgnoreCase))
                continue;

            var branchName = ResolveBranchDisplayName(parent, child, link.BranchId);
            siblings.Add(new BranchSiblingInfo(
                parentId,
                link.BranchId,
                child.Id,
                branchName,
                child.Gstin ?? string.Empty,
                BuildDefaultBranchLedgerName(branchName)));
        }

        if (siblings.Count < 2) return null;
        return new BranchFamily(
            parentId,
            parent.ClientName,
            parent.FinancialYear.Trim(),
            siblings.OrderBy(s => s.BranchName, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public SiblingLedgerEnsureResult EnsureSiblingBranchLedgers(BranchFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);
        var createdGroups = 0;
        var createdLedgers = 0;
        var descriptions = new List<string>();
        var ledgerMap = new Dictionary<long, Dictionary<long, string>>();

        foreach (var branch in family.Branches)
        {
            _masters.Initialize();
            var branchMasters = _masters.Get(branch.ClientId, family.FinancialYear, includeArchived: false);
            var branchChanged = false;
            var siblingMap = new Dictionary<long, string>();
            ledgerMap[branch.ClientId] = siblingMap;

            var hasBranchGroup = branchMasters.Any(m =>
                m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase) &&
                m.Name.Trim().Equals(BranchDivisionDefaults.GroupName, StringComparison.OrdinalIgnoreCase));
            if (!hasBranchGroup)
            {
                _masters.Upsert(branch.ClientId, family.FinancialYear,
                [
                    new MasterRecord
                    {
                        ClientId = branch.ClientId,
                        FinancialYear = family.FinancialYear,
                        Name = BranchDivisionDefaults.GroupName,
                        Parent = "Primary",
                        Type = "Group",
                        Source = BranchDivisionDefaults.EngineSource,
                        IsUserEdited = true
                    }
                ], markUserEdited: true);
                createdGroups++;
                branchChanged = true;
                descriptions.Add($"{branch.BranchName}: Created group '{BranchDivisionDefaults.GroupName}'");
                branchMasters = _masters.Get(branch.ClientId, family.FinancialYear, includeArchived: false);
            }

            var activeLedgers = branchMasters
                .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
                .ToArray();

            foreach (var sibling in family.Branches)
            {
                if (sibling.ClientId == branch.ClientId) continue;

                var existing = FindExistingSiblingLedger(activeLedgers, sibling);
                if (existing is not null)
                {
                    siblingMap[sibling.ClientId] = existing.Name.Trim();
                    continue;
                }

                var newLedgerName = sibling.DefaultLedgerName;
                _masters.Upsert(branch.ClientId, family.FinancialYear,
                [
                    new MasterRecord
                    {
                        ClientId = branch.ClientId,
                        FinancialYear = family.FinancialYear,
                        Name = newLedgerName,
                        Parent = BranchDivisionDefaults.GroupName,
                        Type = "Ledger",
                        Source = BranchDivisionDefaults.EngineSource,
                        IsUserEdited = true
                    }
                ], markUserEdited: true);
                createdLedgers++;
                branchChanged = true;
                siblingMap[sibling.ClientId] = newLedgerName;
                descriptions.Add($"{branch.BranchName}: Created ledger '{newLedgerName}' under '{BranchDivisionDefaults.GroupName}'");
                activeLedgers = _masters.Get(branch.ClientId, family.FinancialYear, includeArchived: false)
                    .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
                    .ToArray();
            }

            if (branchChanged)
                _onBooksChanged?.Invoke(branch.ClientId, family.FinancialYear);
        }

        return new SiblingLedgerEnsureResult(createdGroups, createdLedgers, descriptions, ledgerMap);
    }

    public InterBranchSyncResult DetectAndSyncInterBranchTransactions(long clientId, bool runBankTransferAutoMatch = true)
    {
        var family = GetBranchFamily(clientId);
        if (family is null || !family.HasBranches)
        {
            return new InterBranchSyncResult(
                false, null, 0, 0, 0, 0, 0, 0, [], [], []);
        }

        _banking.Initialize();
        _journals.Initialize();
        _links.Initialize();

        var ensured = EnsureSiblingBranchLedgers(family);
        var siblingById = family.Branches.ToDictionary(b => b.ClientId);
        var mutatedBranches = new HashSet<long>();

        var existingLinks = _links.GetByParent(family.ParentClientId, family.FinancialYear).ToList();
        var existingByKey = existingLinks.ToDictionary(BuildLinkKey, StringComparer.OrdinalIgnoreCase);

        var accountsByBranch = new Dictionary<long, Dictionary<long, BankAccountRecord>>();
        var bankRowsByBranch = new Dictionary<long, List<BankTransactionRecord>>();
        var sameBranchMatchedBankIds = new Dictionary<long, HashSet<long>>();
        var cashRowsByBranch = new Dictionary<long, List<CashEntryRecord>>();
        var journalRowsByBranch = new Dictionary<long, List<JournalVoucher>>();
        var liveEngineJournalIdsByBranch = new Dictionary<long, Dictionary<long, JournalVoucher>>();
        var branchMastersByBranch = new Dictionary<long, IReadOnlyList<MasterRecord>>();

        foreach (var branch in family.Branches)
        {
            var masters = _masters.Get(branch.ClientId, family.FinancialYear, includeArchived: false);
            branchMastersByBranch[branch.ClientId] = masters;
            accountsByBranch[branch.ClientId] = _banking.GetAccounts(branch.ClientId, family.FinancialYear)
                .ToDictionary(a => a.Id);
            bankRowsByBranch[branch.ClientId] = _banking.GetTransactions(branch.ClientId, family.FinancialYear, includeArchived: false)
                .Where(IsEligibleBankTransaction)
                .ToList();
            sameBranchMatchedBankIds[branch.ClientId] = _banking.GetTransferMatches(branch.ClientId, family.FinancialYear)
                .SelectMany(m => new[] { m.SourceTransactionId, m.TargetTransactionId })
                .Where(id => id > 0)
                .ToHashSet();
            cashRowsByBranch[branch.ClientId] = _banking.GetCashEntries(branch.ClientId, family.FinancialYear)
                .Where(c => !IsInactiveStatus(c.Status) && !IsInactiveStatus(c.WorkflowStatus) && c.Amount > AmountTolerance)
                .ToList();
            var allJournals = _journals.GetVouchers(branch.ClientId, family.FinancialYear)
                .Where(j => !IsInactiveStatus(j.WorkflowStatus))
                .ToList();
            journalRowsByBranch[branch.ClientId] = allJournals;
            liveEngineJournalIdsByBranch[branch.ClientId] = allJournals
                .Where(j => j.PersistentId > 0)
                .ToDictionary(j => j.PersistentId);
        }

        // Track existing bank source rows that already own a live counterpart journal.
        // Never overwrite them as bank transfers.
        var bankRowsWithLiveCounterpart = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in existingLinks)
        {
            if (link.Status is not (InterBranchMatchStatus.CounterpartJournalCreated
                or InterBranchMatchStatus.CounterpartDrifted
                or InterBranchMatchStatus.SourceUnmappedOrphan))
                continue;
            var hasLiveJournal = link.CounterpartJournalId.HasValue &&
                                 liveEngineJournalIdsByBranch.TryGetValue(link.TargetClientId, out var targetJournals) &&
                                 targetJournals.ContainsKey(link.CounterpartJournalId.Value);
            if (!hasLiveJournal)
            {
                link.Status = InterBranchMatchStatus.PendingCounterpart;
                link.CounterpartJournalId = null;
                link.CounterpartJournalNumber = string.Empty;
                link.MatchReason = "Counterpart journal was removed; map counterpart again.";
                _links.Upsert(link);
            }
            else if (link.SourceModule == InterBranchSourceModule.Bank)
            {
                bankRowsWithLiveCounterpart.Add(BankKey(link.SourceClientId, link.SourceRecordId));
            }
        }

        var activeLinkKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedBankKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Step A: Inter-branch bank transfer auto-matching (same rules as BankTransferReconciliationService)
        if (runBankTransferAutoMatch)
        {
            var transferCandidates = new List<CrossBranchBankCandidate>();
            foreach (var branch in family.Branches)
            {
                var accounts = accountsByBranch[branch.ClientId];
                var sameMatched = sameBranchMatchedBankIds[branch.ClientId];
                var ledgers = branchMastersByBranch[branch.ClientId]
                    .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
                    .ToArray();

                foreach (var tx in bankRowsByBranch[branch.ClientId])
                {
                    if (tx.Id <= 0 || sameMatched.Contains(tx.Id)) continue;
                    var key = BankKey(branch.ClientId, tx.Id);
                    if (bankRowsWithLiveCounterpart.Contains(key)) continue;
                    if (!accounts.TryGetValue(tx.BankAccountId, out var account)) continue;

                    var mappedSibling = ResolveMappedSibling(branch.ClientId, tx.LedgerName, family, ensured.LedgerMap, ledgers);
                    transferCandidates.Add(new CrossBranchBankCandidate(branch, tx, account, mappedSibling));
                }
            }

            var debits = transferCandidates
                .Where(c => c.Row.Debit > AmountTolerance && c.Row.Credit <= AmountTolerance)
                .OrderBy(c => c.Row.TransactionDate.Date)
                .ThenBy(c => c.Branch.ClientId)
                .ThenBy(c => c.Row.Id)
                .ToArray();

            var creditsByDate = transferCandidates
                .Where(c => c.Row.Credit > AmountTolerance && c.Row.Debit <= AmountTolerance)
                .GroupBy(c => c.Row.TransactionDate.Date)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var src in debits)
            {
                var srcKey = BankKey(src.Branch.ClientId, src.Row.Id);
                if (matchedBankKeys.Contains(srcKey)) continue;

                // Skip rows intentionally mapped to a non-branch party ledger.
                if (IsMappedToNonBranchLedger(src.Row, src.MappedSibling)) continue;

                var windowCredits = Enumerable.Range(0, MaxClearingLagDays + 1)
                    .Select(offset => src.Row.TransactionDate.Date.AddDays(offset))
                    .Where(creditsByDate.ContainsKey)
                    .SelectMany(d => creditsByDate[d])
                    .ToList();
                if (windowCredits.Count == 0) continue;

                var srcMethod = BankNarrationParser.DetectExplicitMethod(src.Row.Narration);
                var srcRefs = BankNarrationParser.ExtractReferenceGroups(
                    BuildRefText(src.Row.ReferenceNumber, src.Row.Narration),
                    srcMethod,
                    src.Row.Debit,
                    src.Row.TransactionDate);

                var matches = new List<(CrossBranchBankCandidate Target, string Reason, string SharedRef)>();
                foreach (var tgt in windowCredits)
                {
                    if (tgt.Branch.ClientId == src.Branch.ClientId) continue;
                    var tgtKey = BankKey(tgt.Branch.ClientId, tgt.Row.Id);
                    if (matchedBankKeys.Contains(tgtKey)) continue;
                    if (IsMappedToNonBranchLedger(tgt.Row, tgt.MappedSibling)) continue;
                    if (SameBankAccountNumber(src.Account, tgt.Account)) continue;
                    if (Math.Abs(src.Row.Debit - tgt.Row.Credit) > AmountTolerance) continue;

                    var tgtMethod = BankNarrationParser.DetectExplicitMethod(tgt.Row.Narration);
                    if (srcMethod.Length > 0 && tgtMethod.Length > 0 &&
                        !srcMethod.Equals(tgtMethod, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var tgtRefs = BankNarrationParser.ExtractReferenceGroups(
                        BuildRefText(tgt.Row.ReferenceNumber, tgt.Row.Narration),
                        tgtMethod,
                        tgt.Row.Credit,
                        tgt.Row.TransactionDate);
                    var methodHint = srcMethod.Length > 0 ? srcMethod : tgtMethod;

                    var sharedRef = string.Empty;
                    if (srcRefs.Count > 0 && tgtRefs.Count > 0)
                    {
                        sharedRef = BankNarrationParser.SelectSharedReference(
                            srcRefs, tgtRefs, methodHint, src.Row.TransactionDate);
                        if (sharedRef.Length == 0 && tgt.Row.TransactionDate.Date != src.Row.TransactionDate.Date)
                        {
                            sharedRef = BankNarrationParser.SelectSharedReference(
                                srcRefs, tgtRefs, methodHint, tgt.Row.TransactionDate);
                        }
                    }

                    var explicitlyMappedPair = src.MappedSibling?.ClientId == tgt.Branch.ClientId &&
                                               tgt.MappedSibling?.ClientId == src.Branch.ClientId;
                    var conflictingRefs = srcRefs.Count > 0 && tgtRefs.Count > 0 && sharedRef.Length == 0;
                    if (sharedRef.Length == 0 && (!explicitlyMappedPair || conflictingRefs))
                        continue;

                    var lagDays = (tgt.Row.TransactionDate.Date - src.Row.TransactionDate.Date).Days;
                    var lagLabel = lagDays == 0
                        ? "Exact date"
                        : $"Clearing lag T+{lagDays} ({src.Row.TransactionDate:dd-MM} → {tgt.Row.TransactionDate:dd-MM})";
                    var refReason = sharedRef.Length > 0
                        ? $"shared ref {sharedRef}"
                        : "both sides mapped to sibling branch ledgers";
                    var reason = $"{lagLabel}, exact amount, {refReason}: {src.Branch.BranchName} ({src.Account.AuthorityName}) → {tgt.Branch.BranchName} ({tgt.Account.AuthorityName})";
                    matches.Add((tgt, reason, sharedRef));
                }

                if (matches.Count == 0) continue;
                var minLag = matches.Min(m => (m.Target.Row.TransactionDate.Date - src.Row.TransactionDate.Date).Days);
                var best = matches
                    .Where(m => (m.Target.Row.TransactionDate.Date - src.Row.TransactionDate.Date).Days == minLag)
                    .ToList();
                if (best.Count != 1) continue; // Ambiguous tie: leave pending instead of guessing.

                var chosen = best[0];
                var target = chosen.Target;
                var srcLedger = ensured.LedgerMap[src.Branch.ClientId][target.Branch.ClientId];
                var tgtLedger = ensured.LedgerMap[target.Branch.ClientId][src.Branch.ClientId];
                var matchId = $"{BranchDivisionDefaults.InterBankMatchIdPrefix}{src.Row.TransactionDate:yyyyMMdd}-{src.Branch.ClientId}-{src.Row.Id}-{target.Branch.ClientId}-{target.Row.Id}";

                if (ApplyInterBranchBankTransferTag(src.Row, srcLedger, matchId))
                    mutatedBranches.Add(src.Branch.ClientId);
                if (ApplyInterBranchBankTransferTag(target.Row, tgtLedger, matchId))
                    mutatedBranches.Add(target.Branch.ClientId);

                matchedBankKeys.Add(srcKey);
                matchedBankKeys.Add(BankKey(target.Branch.ClientId, target.Row.Id));

                var link = new InterBranchLinkRecord
                {
                    ParentClientId = family.ParentClientId,
                    FinancialYear = family.FinancialYear,
                    SourceClientId = src.Branch.ClientId,
                    SourceBranchName = src.Branch.BranchName,
                    SourceModule = InterBranchSourceModule.Bank,
                    SourceRecordId = src.Row.Id,
                    SourceDocumentKey = string.IsNullOrWhiteSpace(src.Row.TransactionId) ? $"BANK-{src.Row.Id}" : src.Row.TransactionId,
                    TransactionDate = src.Row.TransactionDate.Date,
                    Amount = Math.Round(src.Row.Debit, 2),
                    SourceDrCr = "Dr",
                    SourceLedgerName = srcLedger,
                    SourceAccountOrVoucher = $"{src.Account.AuthorityName} → {target.Account.AuthorityName}",
                    ReferenceNumber = chosen.SharedRef.Length > 0 ? chosen.SharedRef : src.Row.ReferenceNumber,
                    Narration = src.Row.Narration,
                    TargetClientId = target.Branch.ClientId,
                    TargetBranchName = target.Branch.BranchName,
                    TargetMirrorBranchLedgerName = tgtLedger,
                    Kind = InterBranchTransactionKind.BankTransfer,
                    Status = InterBranchMatchStatus.AutoMatchedBankTransfer,
                    MatchedBankTransactionId = target.Row.Id,
                    MatchId = matchId,
                    MatchReason = chosen.Reason,
                    CounterpartJournalId = null,
                    CounterpartJournalNumber = string.Empty,
                    CounterpartLedgerName = target.Account.AuthorityName
                };
                _links.Upsert(link);
                activeLinkKeys.Add(BuildLinkKey(link));
            }
        }

        // Step B: All other inter-branch transactions (Bank Payment/Receipt, Cash, Manual Journals)
        foreach (var branch in family.Branches)
        {
            var accounts = accountsByBranch[branch.ClientId];
            var ledgers = branchMastersByBranch[branch.ClientId]
                .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
                .ToArray();

            // 1. Bank rows mapped to a sibling branch ledger (not auto-matched as bank transfer)
            foreach (var tx in bankRowsByBranch[branch.ClientId])
            {
                if (tx.Id <= 0) continue;
                var bKey = BankKey(branch.ClientId, tx.Id);
                if (matchedBankKeys.Contains(bKey)) continue;

                var sibling = ResolveMappedSibling(branch.ClientId, tx.LedgerName, family, ensured.LedgerMap, ledgers);
                if (sibling is null) continue;

                var isDebit = ResolveBankCounterpartIsDebit(tx);
                var amount = tx.Debit > AmountTolerance ? tx.Debit : tx.Credit;
                if (amount <= AmountTolerance) continue;

                var accountLabel = accounts.TryGetValue(tx.BankAccountId, out var acc)
                    ? acc.AuthorityName
                    : (string.IsNullOrWhiteSpace(tx.BankAccountName) ? "Bank Account" : tx.BankAccountName);

                var candidate = new InterBranchLinkRecord
                {
                    ParentClientId = family.ParentClientId,
                    FinancialYear = family.FinancialYear,
                    SourceClientId = branch.ClientId,
                    SourceBranchName = branch.BranchName,
                    SourceModule = InterBranchSourceModule.Bank,
                    SourceRecordId = tx.Id,
                    SourceDocumentKey = string.IsNullOrWhiteSpace(tx.TransactionId) ? $"BANK-{tx.Id}" : tx.TransactionId,
                    TransactionDate = tx.TransactionDate.Date,
                    Amount = Math.Round(amount, 2),
                    SourceDrCr = isDebit ? "Dr" : "Cr",
                    SourceLedgerName = tx.LedgerName.Trim(),
                    SourceAccountOrVoucher = accountLabel,
                    ReferenceNumber = tx.ReferenceNumber ?? string.Empty,
                    Narration = tx.Narration ?? string.Empty,
                    TargetClientId = sibling.ClientId,
                    TargetBranchName = sibling.BranchName,
                    TargetMirrorBranchLedgerName = ensured.LedgerMap[sibling.ClientId][branch.ClientId],
                    Kind = isDebit ? InterBranchTransactionKind.BankPayment : InterBranchTransactionKind.BankReceipt,
                    Status = InterBranchMatchStatus.PendingCounterpart,
                    MatchReason = $"Inter-branch {(isDebit ? "bank payment" : "bank receipt")}; map counterpart ledger in {sibling.BranchName} to create Journal."
                };
                PreserveExistingCounterpartLink(candidate, existingByKey, liveEngineJournalIdsByBranch);
                _links.Upsert(candidate);
                activeLinkKeys.Add(BuildLinkKey(candidate));
            }

            // 2. Cash entries mapped to a sibling branch ledger
            foreach (var entry in cashRowsByBranch[branch.ClientId])
            {
                if (entry.Id <= 0) continue;
                var effectiveLedger = string.IsNullOrWhiteSpace(entry.MappedMasterLedger) ? entry.EntryLedger : entry.MappedMasterLedger;
                var sibling = ResolveMappedSibling(branch.ClientId, effectiveLedger, family, ensured.LedgerMap, ledgers);
                if (sibling is null) continue;

                var isDebit = entry.Debit > AmountTolerance ||
                              (entry.Debit <= AmountTolerance && entry.Credit <= AmountTolerance &&
                               entry.SingleDrCr.StartsWith("D", StringComparison.OrdinalIgnoreCase));
                var amount = entry.Amount;
                if (amount <= AmountTolerance) continue;

                var candidate = new InterBranchLinkRecord
                {
                    ParentClientId = family.ParentClientId,
                    FinancialYear = family.FinancialYear,
                    SourceClientId = branch.ClientId,
                    SourceBranchName = branch.BranchName,
                    SourceModule = InterBranchSourceModule.Cash,
                    SourceRecordId = entry.Id,
                    SourceDocumentKey = string.IsNullOrWhiteSpace(entry.EntryId) ? $"CASH-{entry.Id}" : entry.EntryId,
                    TransactionDate = entry.EntryDate.Date,
                    Amount = Math.Round(amount, 2),
                    SourceDrCr = isDebit ? "Dr" : "Cr",
                    SourceLedgerName = effectiveLedger.Trim(),
                    SourceAccountOrVoucher = string.IsNullOrWhiteSpace(entry.CommonLedger) ? "Cash" : entry.CommonLedger,
                    ReferenceNumber = entry.ReferenceNumber ?? string.Empty,
                    Narration = entry.Narration ?? string.Empty,
                    TargetClientId = sibling.ClientId,
                    TargetBranchName = sibling.BranchName,
                    TargetMirrorBranchLedgerName = ensured.LedgerMap[sibling.ClientId][branch.ClientId],
                    Kind = isDebit ? InterBranchTransactionKind.CashPayment : InterBranchTransactionKind.CashReceipt,
                    Status = InterBranchMatchStatus.PendingCounterpart,
                    MatchReason = $"Inter-branch {(isDebit ? "cash payment" : "cash receipt")}; map counterpart ledger in {sibling.BranchName} to create Journal."
                };
                PreserveExistingCounterpartLink(candidate, existingByKey, liveEngineJournalIdsByBranch);
                _links.Upsert(candidate);
                activeLinkKeys.Add(BuildLinkKey(candidate));
            }

            // 3. Manual / non-engine Journals referencing a sibling branch ledger
            foreach (var voucher in journalRowsByBranch[branch.ClientId])
            {
                if (voucher.PersistentId <= 0) continue;
                if ((voucher.SourceRunId ?? string.Empty).Equals(BranchDivisionDefaults.CounterpartJournalSourceRunId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var groupedBySibling = voucher.Lines
                    .Where(l => l.Amount > AmountTolerance && !string.IsNullOrWhiteSpace(l.LedgerName))
                    .Select(l => (Line: l, Sibling: ResolveMappedSibling(branch.ClientId, l.LedgerName, family, ensured.LedgerMap, ledgers)))
                    .Where(x => x.Sibling is not null)
                    .GroupBy(x => x.Sibling!.ClientId);

                foreach (var group in groupedBySibling)
                {
                    var sibling = siblingById[group.Key];
                    var netSigned = group.Sum(x => x.Line.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase) ? x.Line.Amount : -x.Line.Amount);
                    if (Math.Abs(netSigned) <= AmountTolerance) continue;
                    var isDebit = netSigned > 0m;
                    var firstLine = group.First().Line;
                    var candidate = new InterBranchLinkRecord
                    {
                        ParentClientId = family.ParentClientId,
                        FinancialYear = family.FinancialYear,
                        SourceClientId = branch.ClientId,
                        SourceBranchName = branch.BranchName,
                        SourceModule = InterBranchSourceModule.Journal,
                        SourceRecordId = voucher.PersistentId,
                        SourceDocumentKey = string.IsNullOrWhiteSpace(voucher.VoucherNumber) ? $"JRN-{voucher.PersistentId}" : voucher.VoucherNumber,
                        TransactionDate = voucher.VoucherDate.Date,
                        Amount = Math.Round(Math.Abs(netSigned), 2),
                        SourceDrCr = isDebit ? "Dr" : "Cr",
                        SourceLedgerName = firstLine.LedgerName.Trim(),
                        SourceAccountOrVoucher = string.IsNullOrWhiteSpace(voucher.VoucherNumber) ? $"Journal #{voucher.PersistentId}" : $"Journal #{voucher.VoucherNumber}",
                        ReferenceNumber = voucher.ReferenceNumber ?? string.Empty,
                        Narration = voucher.Narration ?? string.Empty,
                        TargetClientId = sibling.ClientId,
                        TargetBranchName = sibling.BranchName,
                        TargetMirrorBranchLedgerName = ensured.LedgerMap[sibling.ClientId][branch.ClientId],
                        Kind = InterBranchTransactionKind.Journal,
                        Status = InterBranchMatchStatus.PendingCounterpart,
                        MatchReason = $"Inter-branch Journal; map counterpart ledger in {sibling.BranchName} to create counterpart Journal."
                    };
                    PreserveExistingCounterpartLink(candidate, existingByKey, liveEngineJournalIdsByBranch);
                    _links.Upsert(candidate);
                    activeLinkKeys.Add(BuildLinkKey(candidate));
                }
            }
        }

        // Handle stale links whose source row is no longer mapped to a sibling branch.
        // Never silently delete a live counterpart journal without operator awareness:
        // flag it explicitly as SourceUnmappedOrphan so the user can Unlink & Delete cleanly.
        foreach (var stale in existingLinks)
        {
            var key = BuildLinkKey(stale);
            if (activeLinkKeys.Contains(key)) continue;
            if (stale.CounterpartJournalId.HasValue &&
                liveEngineJournalIdsByBranch.TryGetValue(stale.TargetClientId, out var tgtJournals) &&
                tgtJournals.ContainsKey(stale.CounterpartJournalId.Value))
            {
                if (stale.Status != InterBranchMatchStatus.SourceUnmappedOrphan)
                {
                    stale.Status = InterBranchMatchStatus.SourceUnmappedOrphan;
                    stale.MatchReason = $"Source transaction in {stale.SourceBranchName} is no longer mapped to {stale.SourceLedgerName}; Unlink & Delete Journal #{stale.CounterpartJournalNumber} in {stale.TargetBranchName} to clear mirror variance.";
                    _links.Upsert(stale);
                }
                continue;
            }
            _links.Delete(stale.Id);
        }

        foreach (var branchId in mutatedBranches)
            _onBooksChanged?.Invoke(branchId, family.FinancialYear);

        var finalLinks = _links.GetByParent(family.ParentClientId, family.FinancialYear);
        var summaries = ComputeBranchSummaries(family, ensured.LedgerMap, bankRowsByBranch, cashRowsByBranch, journalRowsByBranch, branchMastersByBranch);
        var tallySyncMap = BuildTallySyncMap(family, finalLinks, liveEngineJournalIdsByBranch);

        return new InterBranchSyncResult(
            true,
            family,
            ensured.CreatedGroups,
            ensured.CreatedLedgers,
            finalLinks.Count,
            finalLinks.Count(l => l.Status == InterBranchMatchStatus.AutoMatchedBankTransfer),
            finalLinks.Count(l => l.Status == InterBranchMatchStatus.PendingCounterpart),
            finalLinks.Count(l => l.Status is InterBranchMatchStatus.CounterpartJournalCreated or InterBranchMatchStatus.CounterpartDrifted),
            finalLinks,
            summaries,
            ensured.Descriptions,
            tallySyncMap,
            finalLinks.Count(l => l.Status is InterBranchMatchStatus.SourceUnmappedOrphan or InterBranchMatchStatus.CounterpartDrifted));
    }

    public InterBranchCounterpartResult CreateOrUpdateCounterpartJournal(InterBranchCounterpartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var link = _links.GetById(request.LinkId)
            ?? throw new InvalidOperationException("Inter-branch transaction link was not found.");
        if (link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer)
            throw new InvalidOperationException("Auto-matched inter-branch bank transfers do not require a counterpart Journal.");

        var family = GetBranchFamily(link.SourceClientId)
            ?? throw new InvalidOperationException("Branch family no longer exists for this transaction.");
        var ensured = EnsureSiblingBranchLedgers(family);

        var mirrorLedger = ensured.LedgerMap[link.TargetClientId][link.SourceClientId];
        var counterpartName = AccountingText.DisplayName(request.CounterpartLedgerName);
        if (string.IsNullOrWhiteSpace(counterpartName))
            throw new InvalidOperationException($"Select a counterpart ledger in {link.TargetBranchName}.");
        if (counterpartName.Equals(mirrorLedger, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Counterpart ledger cannot be the same as the auto-filled branch ledger '{mirrorLedger}'.");

        var targetMasters = _masters.Get(link.TargetClientId, link.FinancialYear, includeArchived: false);
        var existingLedger = targetMasters.FirstOrDefault(m =>
            m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
            !m.IsArchived &&
            m.Name.Trim().Equals(counterpartName, StringComparison.OrdinalIgnoreCase));

        var createdNewLedger = false;
        if (existingLedger is null)
        {
            if (!request.CreateLedgerIfMissing)
                throw new InvalidOperationException($"Ledger '{counterpartName}' does not exist in {link.TargetBranchName}. Enable '+ New Ledger' to create it.");

            var parentGroup = AccountingText.DisplayName(request.NewLedgerParentGroup);
            if (string.IsNullOrWhiteSpace(parentGroup))
                throw new InvalidOperationException("Select a Tally group for the new counterpart ledger.");

            _masters.Upsert(link.TargetClientId, link.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = link.TargetClientId,
                    FinancialYear = link.FinancialYear,
                    Name = counterpartName,
                    Parent = parentGroup,
                    Type = "Ledger",
                    Source = "Manual",
                    IsUserEdited = true
                }
            ], markUserEdited: true);
            createdNewLedger = true;
        }
        else
        {
            counterpartName = existingLedger.Name.Trim();
        }

        var voucherDate = (request.OverrideDate ?? link.TransactionDate).Date;
        var periodKey = voucherDate.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        var periodLabel = voucherDate.ToString("MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var rawNarration = request.OverrideNarration is not null ? request.OverrideNarration : link.Narration;
        var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(rawNarration, "Journal");

        var mirrorSide = link.TargetMirrorDrCr;
        var counterpartSide = link.TargetCounterpartDrCr;
        var voucherNumber = string.IsNullOrWhiteSpace(link.CounterpartJournalNumber)
            ? $"IBJ-{link.Id:D4}"
            : link.CounterpartJournalNumber;

        JournalVoucher? existingVoucher = null;
        if (link.CounterpartJournalId.HasValue && link.CounterpartJournalId.Value > 0)
        {
            existingVoucher = _journals.GetVouchers(link.TargetClientId, link.FinancialYear)
                .FirstOrDefault(v => v.PersistentId == link.CounterpartJournalId.Value &&
                                     (v.SourceRunId ?? string.Empty).Equals(BranchDivisionDefaults.CounterpartJournalSourceRunId, StringComparison.OrdinalIgnoreCase));
        }

        var wasUpdated = existingVoucher is not null;
        var voucher = existingVoucher ?? new JournalVoucher
        {
            ClientId = link.TargetClientId,
            FinancialYear = link.FinancialYear,
            CreatedBy = "Branch Engine",
            CreatedUtc = DateTime.UtcNow
        };
        voucher.PeriodKey = periodKey;
        voucher.PeriodLabel = periodLabel;
        voucher.VoucherDate = voucherDate;
        voucher.VoucherNumber = voucherNumber;
        voucher.VoucherType = "Journal";
        voucher.Narration = effectiveNarration;
        voucher.WorkflowStatus = "Ready";
        voucher.ReferenceNumber = link.ReferenceNumber ?? string.Empty;
        voucher.SourceRunId = BranchDivisionDefaults.CounterpartJournalSourceRunId;
        voucher.SourceJobId = $"{link.SourceClientId}:{link.SourceModule}:{link.SourceRecordId}";
        voucher.IsUserEdited = true;
        voucher.UpdatedUtc = DateTime.UtcNow;

        // First line Dr, second line Cr for textbook double-entry display.
        var branchLine = new JournalLine
        {
            LedgerName = mirrorLedger,
            DrCr = mirrorSide,
            Amount = Math.Round(link.Amount, 2),
            LineRole = "InterBranchMirror"
        };
        var counterpartLine = new JournalLine
        {
            LedgerName = counterpartName,
            DrCr = counterpartSide,
            Amount = Math.Round(link.Amount, 2),
            LineRole = "InterBranchCounterpart"
        };
        var orderedLines = counterpartSide == "Dr"
            ? new[] { counterpartLine, branchLine }
            : new[] { branchLine, counterpartLine };
        for (var i = 0; i < orderedLines.Length; i++)
            orderedLines[i].LineNumber = i + 1;
        voucher.Lines = [.. orderedLines];

        _journals.SaveVoucher(voucher);

        link.TargetMirrorBranchLedgerName = mirrorLedger;
        link.CounterpartLedgerName = counterpartName;
        link.CounterpartJournalId = voucher.PersistentId;
        link.CounterpartJournalNumber = voucher.VoucherNumber;
        link.Status = InterBranchMatchStatus.CounterpartJournalCreated;
        link.MatchReason = $"{link.TargetBranchName} Journal #{voucher.VoucherNumber}: {orderedLines[0].DrCr} {orderedLines[0].LedgerName} / {orderedLines[1].DrCr} {orderedLines[1].LedgerName}";
        _links.Upsert(link);

        _onBooksChanged?.Invoke(link.SourceClientId, link.FinancialYear);
        _onBooksChanged?.Invoke(link.TargetClientId, link.FinancialYear);

        return new InterBranchCounterpartResult(link, voucher, createdNewLedger, wasUpdated);
    }

    public IReadOnlyList<InterBranchCounterpartResult> BatchCreateOrUpdateCounterparts(
        IReadOnlyList<long> linkIds,
        string counterpartLedgerName,
        bool createLedgerIfMissing = false,
        string newLedgerParentGroup = "")
    {
        ArgumentNullException.ThrowIfNull(linkIds);
        var results = new List<InterBranchCounterpartResult>();
        var pendingCreate = createLedgerIfMissing;
        foreach (var id in linkIds.Where(x => x > 0).Distinct())
        {
            var outcome = CreateOrUpdateCounterpartJournal(new InterBranchCounterpartRequest(
                id,
                counterpartLedgerName,
                CreateLedgerIfMissing: pendingCreate,
                NewLedgerParentGroup: newLedgerParentGroup));
            results.Add(outcome);
            if (outcome.CreatedNewLedger)
                pendingCreate = false;
        }
        return results;
    }

    public InterBranchLinkRecord UnlinkCounterpartJournal(long linkId, bool deleteJournal = true)
    {
        var link = _links.GetById(linkId)
            ?? throw new InvalidOperationException("Inter-branch transaction link was not found.");
        if (link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer)
            throw new InvalidOperationException("Auto-matched bank transfers cannot be unlinked as a counterpart Journal.");

        var wasOrphan = link.Status == InterBranchMatchStatus.SourceUnmappedOrphan;
        long deletedVoucherId = 0;
        var deletedVoucherNumber = string.Empty;
        if (deleteJournal && link.CounterpartJournalId.HasValue && link.CounterpartJournalId.Value > 0)
        {
            var targetVoucher = _journals.GetVouchers(link.TargetClientId, link.FinancialYear)
                .FirstOrDefault(v => v.PersistentId == link.CounterpartJournalId.Value);
            if (targetVoucher is not null &&
                (targetVoucher.SourceRunId ?? string.Empty).Equals(BranchDivisionDefaults.CounterpartJournalSourceRunId, StringComparison.OrdinalIgnoreCase))
            {
                deletedVoucherId = targetVoucher.PersistentId;
                deletedVoucherNumber = targetVoucher.VoucherNumber ?? string.Empty;
                _journals.DeleteVoucher(targetVoucher.PersistentId);
            }
        }

        if (deletedVoucherId > 0)
            _onCounterpartJournalDeleted?.Invoke(link.TargetClientId, link.FinancialYear, deletedVoucherId, deletedVoucherNumber);

        if (wasOrphan)
        {
            _links.Delete(link.Id);
            link.CounterpartJournalId = null;
            link.CounterpartJournalNumber = string.Empty;
            link.CounterpartLedgerName = string.Empty;
            link.Status = InterBranchMatchStatus.PendingCounterpart;
            link.MatchReason = "Orphaned counterpart Journal deleted and removed.";
        }
        else
        {
            link.CounterpartJournalId = null;
            link.CounterpartJournalNumber = string.Empty;
            link.CounterpartLedgerName = string.Empty;
            link.Status = InterBranchMatchStatus.PendingCounterpart;
            link.MatchReason = $"Unlinked; map counterpart ledger in {link.TargetBranchName} to recreate Journal.";
            _links.Upsert(link);
        }

        _onBooksChanged?.Invoke(link.SourceClientId, link.FinancialYear);
        _onBooksChanged?.Invoke(link.TargetClientId, link.FinancialYear);
        return link;
    }

    public InterBranchCounterpartDetail? GetCounterpartDetail(long linkId)
    {
        var link = _links.GetById(linkId);
        if (link is null) return null;

        JournalVoucher? voucher = null;
        if (link.CounterpartJournalId.HasValue && link.CounterpartJournalId.Value > 0)
        {
            voucher = _journals.GetVouchers(link.TargetClientId, link.FinancialYear)
                .FirstOrDefault(v => v.PersistentId == link.CounterpartJournalId.Value);
        }

        string? matchedBankAccount = null;
        DateTime? matchedDate = null;
        string? matchedNarration = null;
        if (link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer &&
            link.MatchedBankTransactionId.HasValue && link.MatchedBankTransactionId.Value > 0)
        {
            var tgtBank = _banking.GetTransactions(link.TargetClientId, link.FinancialYear, includeArchived: false)
                .FirstOrDefault(t => t.Id == link.MatchedBankTransactionId.Value);
            if (tgtBank is not null)
            {
                var acc = _banking.GetAccounts(link.TargetClientId, link.FinancialYear)
                    .FirstOrDefault(a => a.Id == tgtBank.BankAccountId);
                matchedBankAccount = acc?.AuthorityName ?? tgtBank.BankAccountName;
                matchedDate = tgtBank.TransactionDate;
                matchedNarration = tgtBank.Narration;
            }
        }

        InterBranchTallySyncStatus? cpSync = null;
        if (voucher is not null)
        {
            var fam = GetBranchFamily(link.SourceClientId);
            if (fam is not null)
            {
                var map = BuildTallySyncMap(
                    fam,
                    [link],
                    new Dictionary<long, Dictionary<long, JournalVoucher>>
                    {
                        [link.TargetClientId] = new() { [voucher.PersistentId] = voucher }
                    });
                map.TryGetValue(link.Id, out cpSync);
            }
        }

        var lines = voucher is null
            ? Array.Empty<InterBranchJournalLineSummary>()
            : voucher.Lines
                .OrderBy(l => l.LineNumber)
                .Select(l => new InterBranchJournalLineSummary(
                    l.LineNumber,
                    l.DrCr,
                    l.LedgerName,
                    l.Amount,
                    l.LineRole))
                .ToArray();

        return new InterBranchCounterpartDetail(
            link,
            voucher is not null,
            voucher?.PersistentId ?? 0,
            voucher?.VoucherNumber ?? link.CounterpartJournalNumber,
            voucher?.VoucherDate ?? link.TransactionDate,
            voucher?.VoucherType ?? "Journal",
            voucher?.WorkflowStatus ?? string.Empty,
            voucher?.Narration ?? link.Narration,
            voucher?.ReferenceNumber ?? link.ReferenceNumber,
            lines,
            cpSync,
            matchedBankAccount,
            matchedDate,
            matchedNarration);
    }

    public IReadOnlyList<MasterRecord> GetTargetLedgerOptions(long targetClientId, string financialYear, string excludeLedgerName)
    {
        return _masters.Get(targetClientId, financialYear, includeArchived: false)
            .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
            .Where(m => !m.Name.Trim().Equals(excludeLedgerName.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<string> GetTargetGroupOptions(long targetClientId, string financialYear)
    {
        var defaults = new[]
        {
            "Sundry Creditors", "Sundry Debtors", "Indirect Expenses", "Direct Expenses",
            "Indirect Incomes", "Direct Incomes", "Current Assets", "Current Liabilities",
            "Loans & Advances (Asset)", "Unsecured Loans", "Duties & Taxes", "Fixed Assets",
            "Branch / Divisions", "Capital Account"
        };
        var existing = _masters.Get(targetClientId, financialYear, includeArchived: false)
            .Where(m => m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
            .Select(m => m.Name.Trim())
            .Where(n => n.Length > 0);
        return existing
            .Concat(defaults)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private bool ApplyInterBranchBankTransferTag(BankTransactionRecord row, string siblingLedger, string matchId)
    {
        var changed = false;
        if (string.IsNullOrWhiteSpace(row.LedgerName) ||
            row.MappingStatus.Equals("Mapping Required", StringComparison.OrdinalIgnoreCase))
        {
            row.LedgerName = siblingLedger;
            row.MappingStatus = "Mapped";
            changed = true;
        }
        // In separate branch books, a sibling branch ledger lives under 'Branch / Divisions'
        // (not Bank Accounts / Cash-in-Hand). Tally rejects Contra vouchers referencing a
        // Branch / Divisions ledger, so outflow stays Payment (Dr Sibling Branch / Cr Bank)
        // and inflow stays Receipt (Dr Bank / Cr Sibling Branch).
        var expectedMode = row.Credit > AmountTolerance && row.Debit <= AmountTolerance
            ? "Receipt"
            : "Payment";
        if (!row.Mode.Equals(expectedMode, StringComparison.OrdinalIgnoreCase))
        {
            row.Mode = expectedMode;
            changed = true;
        }
        if (!row.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase))
        {
            row.MatchId = matchId;
            changed = true;
        }
        if (changed)
            _banking.SaveTransaction(row);
        return changed;
    }

    private static bool ResolveBankCounterpartIsDebit(BankTransactionRecord tx)
    {
        var mode = (tx.Mode ?? string.Empty).Trim().ToUpperInvariant();
        if (mode == "PAYMENT") return true;
        if (mode == "RECEIPT") return false;
        return tx.Debit > AmountTolerance;
    }

    private static IReadOnlyList<InterBranchLedgerSummary> ComputeBranchSummaries(
        BranchFamily family,
        Dictionary<long, Dictionary<long, string>> ledgerMap,
        Dictionary<long, List<BankTransactionRecord>> bankRowsByBranch,
        Dictionary<long, List<CashEntryRecord>> cashRowsByBranch,
        Dictionary<long, List<JournalVoucher>> journalRowsByBranch,
        Dictionary<long, IReadOnlyList<MasterRecord>> mastersByBranch)
    {
        var summaries = new List<InterBranchLedgerSummary>();
        foreach (var branch in family.Branches)
        {
            var activeLedgers = mastersByBranch[branch.ClientId]
                .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived)
                .ToArray();

            foreach (var sibling in family.Branches)
            {
                if (sibling.ClientId == branch.ClientId) continue;
                var ledgerName = ledgerMap[branch.ClientId][sibling.ClientId];
                var opening = activeLedgers
                    .Where(m => m.Name.Trim().Equals(ledgerName, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(m => (m.Source ?? string.Empty).Contains("Tally", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(m => m.OpeningBalance.HasValue)
                    .Select(m => m.OpeningBalance ?? 0m)
                    .FirstOrDefault();

                decimal dr = 0m, cr = 0m;
                var count = 0;

                foreach (var tx in bankRowsByBranch[branch.ClientId])
                {
                    if (!MatchesSiblingLedgerName(tx.LedgerName, sibling, ledgerName, activeLedgers)) continue;
                    var amount = tx.Debit > AmountTolerance ? tx.Debit : tx.Credit;
                    if (amount <= AmountTolerance) continue;
                    if (ResolveBankCounterpartIsDebit(tx)) { dr += amount; count++; }
                    else { cr += amount; count++; }
                }

                foreach (var entry in cashRowsByBranch[branch.ClientId])
                {
                    var effective = string.IsNullOrWhiteSpace(entry.MappedMasterLedger) ? entry.EntryLedger : entry.MappedMasterLedger;
                    if (!MatchesSiblingLedgerName(effective, sibling, ledgerName, activeLedgers)) continue;
                    if (entry.Debit > AmountTolerance) { dr += entry.Debit; count++; }
                    else if (entry.Credit > AmountTolerance) { cr += entry.Credit; count++; }
                    else if (entry.Amount > AmountTolerance)
                    {
                        if (entry.SingleDrCr.StartsWith("D", StringComparison.OrdinalIgnoreCase)) { dr += entry.Amount; count++; }
                        else if (entry.SingleDrCr.StartsWith("C", StringComparison.OrdinalIgnoreCase)) { cr += entry.Amount; count++; }
                    }
                }

                foreach (var voucher in journalRowsByBranch[branch.ClientId])
                {
                    foreach (var line in voucher.Lines)
                    {
                        if (line.Amount <= AmountTolerance) continue;
                        if (!MatchesSiblingLedgerName(line.LedgerName, sibling, ledgerName, activeLedgers)) continue;
                        if (line.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)) dr += line.Amount;
                        else cr += line.Amount;
                        count++;
                    }
                }

                summaries.Add(new InterBranchLedgerSummary(
                    branch.ClientId,
                    branch.BranchName,
                    sibling.ClientId,
                    sibling.BranchName,
                    ledgerName,
                    Math.Round(dr, 2),
                    Math.Round(cr, 2),
                    Math.Round(opening + dr - cr, 2),
                    count,
                    Math.Round(opening, 2)));
            }
        }
        return summaries;
    }

    private static void PreserveExistingCounterpartLink(
        InterBranchLinkRecord candidate,
        Dictionary<string, InterBranchLinkRecord> existingByKey,
        Dictionary<long, Dictionary<long, JournalVoucher>> liveJournalsByBranch)
    {
        if (!existingByKey.TryGetValue(BuildLinkKey(candidate), out var prior)) return;
        if (prior.Status is not (InterBranchMatchStatus.CounterpartJournalCreated
                or InterBranchMatchStatus.CounterpartDrifted
                or InterBranchMatchStatus.SourceUnmappedOrphan) ||
            !prior.CounterpartJournalId.HasValue)
            return;

        candidate.CounterpartJournalId = prior.CounterpartJournalId;
        candidate.CounterpartJournalNumber = prior.CounterpartJournalNumber;
        candidate.CounterpartLedgerName = prior.CounterpartLedgerName;

        if (liveJournalsByBranch.TryGetValue(candidate.TargetClientId, out var tgtJournals) &&
            tgtJournals.TryGetValue(prior.CounterpartJournalId.Value, out var liveVoucher))
        {
            var mirrorLine = liveVoucher.Lines.FirstOrDefault(l =>
                l.LedgerName.Trim().Equals(candidate.TargetMirrorBranchLedgerName.Trim(), StringComparison.OrdinalIgnoreCase));
            var drifted = mirrorLine is null ||
                          Math.Abs(mirrorLine.Amount - candidate.Amount) > AmountTolerance ||
                          !mirrorLine.DrCr.Equals(candidate.TargetMirrorDrCr, StringComparison.OrdinalIgnoreCase);
            if (drifted)
            {
                candidate.Status = InterBranchMatchStatus.CounterpartDrifted;
                var actualDesc = mirrorLine is null
                    ? "branch mirror line missing"
                    : $"{mirrorLine.DrCr} {mirrorLine.Amount:N2}";
                candidate.MatchReason = $"Drift detected on {candidate.TargetBranchName} Journal #{liveVoucher.VoucherNumber}: expected {candidate.TargetMirrorDrCr} {candidate.Amount:N2} on {candidate.TargetMirrorBranchLedgerName}, found {actualDesc}. Open Edit & Update to re-sync.";
                return;
            }
        }

        candidate.Status = InterBranchMatchStatus.CounterpartJournalCreated;
        candidate.MatchReason = prior.MatchReason;
    }

    private Dictionary<long, InterBranchTallySyncStatus> BuildTallySyncMap(
        BranchFamily family,
        IReadOnlyList<InterBranchLinkRecord> links,
        Dictionary<long, Dictionary<long, JournalVoucher>> liveJournalsByBranch)
    {
        var map = new Dictionary<long, InterBranchTallySyncStatus>();
        if (string.IsNullOrWhiteSpace(_databasePath) || !File.Exists(_databasePath) || links.Count == 0)
            return map;

        try
        {
            var roConn = new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private
            }.ToString();
            using var connection = SqliteConnectionPolicy.Open(roConn);

            var companyKeyByClient = new Dictionary<long, string>();
            using (var linkCmd = connection.CreateCommand())
            {
                var ids = string.Join(",", family.Branches.Select(b => b.ClientId));
                linkCmd.CommandText = $"SELECT ClientId, CompanyKey FROM TallyClientLinks WHERE ClientId IN ({ids}) AND TRIM(COALESCE(CompanyKey,'')) <> '';";
                using var r = linkCmd.ExecuteReader();
                while (r.Read())
                    companyKeyByClient[r.GetInt64(0)] = r.GetString(1).Trim();
            }

            if (companyKeyByClient.Count == 0)
                return map;

            var indexedByClient = new Dictionary<long, List<(string Date, string VchNo, string VchType, string MasterId, string Dr, string Cr, decimal Amt)>>();
            foreach (var (branchClientId, companyKey) in companyKeyByClient)
            {
                var rows = new List<(string, string, string, string, string, string, decimal)>();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    SELECT VoucherDate, VoucherNumber, VoucherType, MasterId, DebitLedgers, CreditLedgers, Amount
                    FROM TallyVoucherIndex
                    WHERE CompanyKey = $Key AND FinancialYear = $Fy;
                    """;
                cmd.Parameters.AddWithValue("$Key", companyKey);
                cmd.Parameters.AddWithValue("$Fy", family.FinancialYear);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    rows.Add((
                        r.IsDBNull(0) ? string.Empty : r.GetString(0),
                        r.IsDBNull(1) ? string.Empty : r.GetString(1),
                        r.IsDBNull(2) ? string.Empty : r.GetString(2),
                        r.IsDBNull(3) ? string.Empty : r.GetString(3),
                        r.IsDBNull(4) ? string.Empty : r.GetString(4),
                        r.IsDBNull(5) ? string.Empty : r.GetString(5),
                        r.IsDBNull(6) ? 0m : Convert.ToDecimal(r.GetValue(6), System.Globalization.CultureInfo.InvariantCulture)));
                }
                indexedByClient[branchClientId] = rows;
            }

            foreach (var link in links)
            {
                if (!link.CounterpartJournalId.HasValue || link.CounterpartJournalId.Value <= 0)
                    continue;
                if (!indexedByClient.TryGetValue(link.TargetClientId, out var tallyRows))
                {
                    map[link.Id] = new InterBranchTallySyncStatus(false, string.Empty, "Journal", string.Empty);
                    continue;
                }

                liveJournalsByBranch.TryGetValue(link.TargetClientId, out var targetJ);
                JournalVoucher? voucher = null;
                targetJ?.TryGetValue(link.CounterpartJournalId.Value, out voucher);
                var expectedDate = (voucher?.VoucherDate ?? link.TransactionDate).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                var mirrorName = link.TargetMirrorBranchLedgerName.Trim();
                var cpName = link.CounterpartLedgerName.Trim();
                var amt = Math.Round(link.Amount, 2);

                var hit = tallyRows.FirstOrDefault(t =>
                    t.VchType.Contains("Journal", StringComparison.OrdinalIgnoreCase) &&
                    t.Date.Equals(expectedDate, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(Math.Abs(t.Amt) - amt) <= AmountTolerance &&
                    (t.Dr.Contains(mirrorName, StringComparison.OrdinalIgnoreCase) || t.Cr.Contains(mirrorName, StringComparison.OrdinalIgnoreCase)) &&
                    (cpName.Length == 0 || t.Dr.Contains(cpName, StringComparison.OrdinalIgnoreCase) || t.Cr.Contains(cpName, StringComparison.OrdinalIgnoreCase)));

                if (!string.IsNullOrEmpty(hit.MasterId) || !string.IsNullOrEmpty(hit.VchNo))
                    map[link.Id] = new InterBranchTallySyncStatus(true, hit.VchNo, hit.VchType, hit.MasterId);
                else
                    map[link.Id] = new InterBranchTallySyncStatus(false, string.Empty, "Journal", string.Empty);
            }
        }
        catch
        {
            // Non-fatal read-only enrichment; never block branch sync if Tally tables aren't present yet.
        }

        return map;
    }

    private static bool MatchesSiblingLedgerName(
        string? rawLedgerName,
        BranchSiblingInfo sibling,
        string resolvedLedgerName,
        IReadOnlyList<MasterRecord> branchLedgers)
    {
        var name = (rawLedgerName ?? string.Empty).Trim();
        if (name.Length == 0) return false;
        if (name.Equals(resolvedLedgerName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(sibling.DefaultLedgerName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(sibling.BranchName, StringComparison.OrdinalIgnoreCase))
            return true;
        var norm = NormalizeToken(name);
        var branchNorm = NormalizeToken(sibling.BranchName);
        if (branchNorm.Length == 0) return false;
        if (norm == branchNorm + "branch" || norm == branchNorm + "division" || norm == branchNorm + "ac")
            return true;
        return branchLedgers.Any(m =>
            m.Parent.Trim().Equals(BranchDivisionDefaults.GroupName, StringComparison.OrdinalIgnoreCase) &&
            m.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) &&
            NormalizeToken(m.Name).StartsWith(branchNorm, StringComparison.OrdinalIgnoreCase));
    }

    private static BranchSiblingInfo? ResolveMappedSibling(
        long currentBranchClientId,
        string? rawLedgerName,
        BranchFamily family,
        Dictionary<long, Dictionary<long, string>> ledgerMap,
        IReadOnlyList<MasterRecord> activeLedgers)
    {
        var name = (rawLedgerName ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        foreach (var sibling in family.Branches)
        {
            if (sibling.ClientId == currentBranchClientId) continue;
            if (MatchesSiblingLedgerName(name, sibling, ledgerMap[currentBranchClientId][sibling.ClientId], activeLedgers))
                return sibling;
        }
        return null;
    }

    private static MasterRecord? FindExistingSiblingLedger(IReadOnlyList<MasterRecord> activeLedgers, BranchSiblingInfo sibling)
    {
        var branchNorm = NormalizeToken(sibling.BranchName);
        var underBranchGroup = activeLedgers
            .Where(m => m.Parent.Trim().Equals(BranchDivisionDefaults.GroupName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // Exact preferred name under Branch / Divisions
        var exact = underBranchGroup.FirstOrDefault(m =>
            m.Name.Trim().Equals(sibling.DefaultLedgerName, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        // Recognized alias under Branch / Divisions
        var alias = underBranchGroup.FirstOrDefault(m =>
        {
            var norm = NormalizeToken(m.Name);
            return norm == branchNorm || norm == branchNorm + "branch" || norm == branchNorm + "division" || norm == branchNorm + "ac";
        });
        if (alias is not null) return alias;

        // Exact match anywhere in active ledgers to avoid duplicate-name creation failure.
        return activeLedgers.FirstOrDefault(m =>
            m.Name.Trim().Equals(sibling.DefaultLedgerName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsEligibleBankTransaction(BankTransactionRecord row) =>
        !row.RecordStatus.Equals("Archived Tally Reconciled", StringComparison.OrdinalIgnoreCase) &&
        !row.RecordStatus.StartsWith("Duplicate", StringComparison.OrdinalIgnoreCase) &&
        !row.RecordStatus.Equals("Generated Transfer Charge", StringComparison.OrdinalIgnoreCase) &&
        (row.Debit > AmountTolerance || row.Credit > AmountTolerance);

    private static bool IsMappedToNonBranchLedger(BankTransactionRecord row, BranchSiblingInfo? mappedSibling) =>
        mappedSibling is null &&
        !string.IsNullOrWhiteSpace(row.LedgerName) &&
        !row.MappingStatus.Equals("Mapping Required", StringComparison.OrdinalIgnoreCase);

    private static bool SameBankAccountNumber(BankAccountRecord a, BankAccountRecord b)
    {
        var numA = NormalizeToken(a.AccountNumber);
        var numB = NormalizeToken(b.AccountNumber);
        return numA.Length > 0 && numB.Length > 0 && numA.Equals(numB, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildRefText(string? refNo, string? narration) =>
        !string.IsNullOrWhiteSpace(refNo) ? refNo.Trim() + " " + (narration ?? string.Empty) : (narration ?? string.Empty);

    private static bool IsInactiveStatus(string? status)
    {
        var value = (status ?? string.Empty).Trim();
        return value.Equals("Archived", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Deleted", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Cancelled", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Void", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveBranchDisplayName(ClientProfile parent, ClientProfile child, string branchId)
    {
        var trade = (child.TradeName ?? string.Empty).Trim();
        if (trade.Length > 0 && !trade.Equals(parent.ClientName.Trim(), StringComparison.OrdinalIgnoreCase))
            return trade;

        var idx = child.ClientName.LastIndexOf(" / ", StringComparison.Ordinal);
        if (idx >= 0 && idx + 3 < child.ClientName.Length)
            return child.ClientName[(idx + 3)..].Trim();

        var state = (child.State ?? string.Empty).Trim();
        if (state.Length > 0) return state;

        return branchId;
    }

    private static string BuildDefaultBranchLedgerName(string branchName)
    {
        var clean = branchName.Trim();
        if (clean.EndsWith(" Branch", StringComparison.OrdinalIgnoreCase) ||
            clean.EndsWith(" Division", StringComparison.OrdinalIgnoreCase))
            return clean;
        return clean + BranchDivisionDefaults.DefaultLedgerSuffix;
    }

    private static string NormalizeToken(string? text) =>
        new((text ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string BankKey(long clientId, long txId) => $"{clientId}|{txId}";

    private static string BuildLinkKey(InterBranchLinkRecord r) =>
        $"{r.ParentClientId}|{r.FinancialYear.Trim().ToUpperInvariant()}|{r.SourceClientId}|{(int)r.SourceModule}|{r.SourceRecordId}|{r.TargetClientId}";

    public sealed record SiblingLedgerEnsureResult(
        int CreatedGroups,
        int CreatedLedgers,
        IReadOnlyList<string> Descriptions,
        Dictionary<long, Dictionary<long, string>> LedgerMap);

    private sealed record CrossBranchBankCandidate(
        BranchSiblingInfo Branch,
        BankTransactionRecord Row,
        BankAccountRecord Account,
        BranchSiblingInfo? MappedSibling);
}

public sealed record InterBranchCounterpartResult(
    InterBranchLinkRecord Link,
    JournalVoucher JournalVoucher,
    bool CreatedNewLedger,
    bool WasUpdated = false);
