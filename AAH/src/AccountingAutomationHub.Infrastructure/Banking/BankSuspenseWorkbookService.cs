using System.Globalization;
using AccountingAutomationHub.Application.Banking;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Branches;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Branches;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Spreadsheets;

namespace AccountingAutomationHub.Infrastructure.Banking;

/// <summary>
/// Controlled importer for AAH Bank Suspense Mapping workbooks. The workbook is
/// identified by its hidden metadata sheet and may change only the Ledger mapping
/// of an existing Bank Statement transaction. Unknown ledgers are safely kept off
/// Bank transactions, routed into Banking -&gt; Ledger Mapping, and surfaced via an
/// auto-generated 'Ledger Master' worksheet with AAH Ledger &amp; Group dropdowns.
/// </summary>
public sealed class BankSuspenseWorkbookService
{
    public const string MappingSheetName = "Suspense Mapping";
    public const string LedgerMasterSheetName = "Ledger Master";
    public const string MetaSheetName = "__AAH_SUSPENSE_META";
    public const string LedgerListSheetName = "__AAH_LEDGER_LIST";
    public const string BranchLedgerListSheetName = "__AAH_BRANCH_LEDGER_LIST";
    public const string GroupListSheetName = "__AAH_GROUP_LIST";
    public const string WorkbookKind = "Accounting Automation Hub Bank Suspense Mapping";
    public const string SuspenseAliasKeyPrefix = "SUSPENSE_ALIAS:";

    private readonly IBankingRepository _repository;
    private readonly IMasterRepository _masterRepository;
    private readonly BankLedgerMappingService _mappingService;
    private readonly SqliteGovernanceRepository? _governanceRepository;
    private readonly IPartyLedgerMappingRepository? _partyLedgerMappingRepository;
    private readonly BranchDivisionEngine? _branchEngine;

    public BankSuspenseWorkbookService(
        IBankingRepository repository,
        IMasterRepository masterRepository,
        BankLedgerMappingService mappingService,
        SqliteGovernanceRepository? governanceRepository = null,
        IPartyLedgerMappingRepository? partyLedgerMappingRepository = null,
        BranchDivisionEngine? branchEngine = null)
    {
        _repository = repository;
        _masterRepository = masterRepository;
        _mappingService = mappingService;
        _governanceRepository = governanceRepository;
        _partyLedgerMappingRepository = partyLedgerMappingRepository;
        _branchEngine = branchEngine;
    }

    public static BankSuspenseInterBranchExportOptions? BuildInterBranchExportOptions(
        long clientId,
        string financialYear,
        BranchDivisionEngine? branchEngine,
        IMasterRepository masterRepository)
    {
        if (branchEngine is null || clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return null;
        var family = branchEngine.GetBranchFamily(clientId);
        if (family is null || !family.HasBranches) return null;

        var ensured = branchEngine.EnsureSiblingBranchLedgers(family);
        if (!ensured.LedgerMap.TryGetValue(clientId, out var mySiblingLedgers) || mySiblingLedgers.Count == 0)
            return null;

        var siblingBranchNames = mySiblingLedgers.Values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var counterpartLedgers = new List<string>();
        foreach (var sibling in family.Branches)
        {
            if (sibling.ClientId == clientId) continue;
            var mirrorToExclude = ensured.LedgerMap.TryGetValue(sibling.ClientId, out var sibMap) &&
                                  sibMap.TryGetValue(clientId, out var m)
                ? m
                : string.Empty;
            counterpartLedgers.AddRange(
                masterRepository.Get(sibling.ClientId, family.FinancialYear, includeArchived: false, string.Empty)
                    .Where(master => master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !master.IsArchived)
                    .Select(master => master.Name.Trim())
                    .Where(name => name.Length > 0 && !name.Equals(mirrorToExclude, StringComparison.OrdinalIgnoreCase)));
        }

        return new BankSuspenseInterBranchExportOptions(
            siblingBranchNames,
            counterpartLedgers
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    public static bool IsSuspenseWorkbook(string path)
    {
        try
        {
            var workbook = new FlexibleWorkbookReader().Read(path, CancellationToken.None);
            return ReadWorkbookMeta(workbook, MetaSheetName, "Kind")
                .Equals(WorkbookKind, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public BankSuspenseImportResult Import(
        string path,
        long clientId,
        string financialYear,
        bool syncLedgerMasterSheetInWorkbook = false)
    {
        if (clientId <= 0) throw new InvalidOperationException("A valid client is required for Suspense import.");
        if (string.IsNullOrWhiteSpace(financialYear)) throw new InvalidOperationException("Financial Year is required for Suspense import.");

        var reader = new FlexibleWorkbookReader();
        var workbook = reader.Read(path, CancellationToken.None);
        if (!workbook.TryGetWorksheet(MappingSheetName, out var sheet))
            throw new InvalidOperationException("Suspense Mapping sheet is missing.");

        var kind = ReadWorkbookMeta(workbook, MetaSheetName, "Kind");
        var clientIdText = ReadWorkbookMeta(workbook, MetaSheetName, "ClientId");
        var workbookFinancialYear = ReadWorkbookMeta(workbook, MetaSheetName, "FinancialYear");
        if (!kind.Equals(WorkbookKind, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This is not an AAH Bank Suspense Mapping workbook.");
        if (!long.TryParse(clientIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var workbookClientId) ||
            workbookClientId != clientId ||
            !workbookFinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This Suspense workbook belongs to a different Client/FY.");

        var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (sheet.Rows.TryGetValue(1, out var headerRow))
        {
            foreach (var pair in headerRow)
            {
                var header = pair.Value.Trim();
                if (header.Length > 0 && !headers.ContainsKey(header)) headers[header] = pair.Key;
            }
        }

        string Cell(int row, string name) =>
            headers.TryGetValue(name, out var col) ? sheet.GetCell(row, col).Trim() : string.Empty;

        var ledgerColumn = headers.ContainsKey("Ledger")
            ? "Ledger"
            : headers.ContainsKey("New Ledger")
                ? "New Ledger"
                : string.Empty;
        var branchCounterpartColumn = headers.ContainsKey("Branch Counterpart Ledger")
            ? "Branch Counterpart Ledger"
            : headers.ContainsKey("Counterpart Ledger")
                ? "Counterpart Ledger"
                : headers.ContainsKey("Inter-Branch Ledger")
                    ? "Inter-Branch Ledger"
                    : string.Empty;
        if (!headers.ContainsKey("Transaction DB ID") || ledgerColumn.Length == 0)
            throw new InvalidOperationException("Required Transaction DB ID / Ledger columns are missing.");

        var branchFamily = _branchEngine?.GetBranchFamily(clientId);
        var siblingBranchLedgerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var branchExportOptions = (BankSuspenseInterBranchExportOptions?)null;
        if (branchFamily is not null && branchFamily.HasBranches && _branchEngine is not null)
        {
            var ensured = _branchEngine.EnsureSiblingBranchLedgers(branchFamily);
            if (ensured.LedgerMap.TryGetValue(clientId, out var mySibs))
            {
                foreach (var name in mySibs.Values)
                    siblingBranchLedgerNames.Add(name.Trim());
            }
            branchExportOptions = BuildInterBranchExportOptions(clientId, financialYear, _branchEngine, _masterRepository);
        }

        var currentTransactionsList = _repository.GetTransactions(clientId, financialYear, includeArchived: false)
            .Where(row => row.Id > 0)
            .ToArray();
        var currentTransactions = currentTransactionsList.ToDictionary(row => row.Id);

        var allActiveMasters = _masterRepository.Get(clientId, financialYear, includeArchived: false, string.Empty)
            .Where(master => !master.IsArchived && !string.IsNullOrWhiteSpace(master.Name))
            .ToArray();
        var companyName = allActiveMasters.Select(m => m.Company?.Trim() ?? string.Empty).FirstOrDefault(c => c.Length > 0) ?? string.Empty;
        var activeGroupRecords = allActiveMasters
            .Where(master => master.Type.Equals("Group", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var ledgerMasters = BuildActiveLedgerMap(allActiveMasters);
        var masterMergeAliases = _masterRepository.GetLedgerMergeAliases(clientId, financialYear);
        var partyRules = LoadPartyRules(clientId, financialYear);

        var updated = 0;
        var unchanged = 0;
        var conflicts = 0;
        var createdMasters = 0;
        var aliasesLearned = 0;
        var errors = new List<string>();

        var ledgerMasterResolutions = new Dictionary<string, MasterRecord>(StringComparer.OrdinalIgnoreCase);
        var pendingRenameBySourceKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resolvedSheetEntries = new List<BankSuspenseLedgerMasterEntry>();
        var reviewErrorSheetEntries = new Dictionary<string, BankSuspenseLedgerMasterEntry>(StringComparer.OrdinalIgnoreCase);
        var hadLedgerMasterSheet = workbook.TryGetWorksheet(LedgerMasterSheetName, out var ledgerMasterSheet);

        if (hadLedgerMasterSheet && ledgerMasterSheet is not null)
        {
            ProcessLedgerMasterSheet(
                ledgerMasterSheet,
                clientId,
                financialYear,
                companyName,
                activeGroupRecords,
                ref ledgerMasters,
                masterMergeAliases,
                ledgerMasterResolutions,
                pendingRenameBySourceKey,
                resolvedSheetEntries,
                reviewErrorSheetEntries,
                errors,
                ref createdMasters,
                ref aliasesLearned);
        }

        var unknownByTransactionId = new Dictionary<long, string>();
        var unknownStats = new Dictionary<string, UnknownLedgerTracker>(StringComparer.OrdinalIgnoreCase);
        var interBranchCounterparts = new List<(long TxId, string CounterpartLedger, int RowNumber)>();
        var touchedInterBranch = false;

        for (var rowNumber = 2; rowNumber <= sheet.MaxRow; rowNumber++)
        {
            var idText = Cell(rowNumber, "Transaction DB ID");
            var requested = AccountingText.DisplayName(Cell(rowNumber, ledgerColumn));
            var branchCounterpart = branchCounterpartColumn.Length > 0
                ? AccountingText.DisplayName(Cell(rowNumber, branchCounterpartColumn))
                : string.Empty;
            if (idText.Length == 0 && requested.Length == 0) continue;
            if (requested.Length == 0) { unchanged++; continue; }

            if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
                !currentTransactions.TryGetValue(id, out var transaction))
            {
                errors.Add($"row {rowNumber}: transaction ID is not valid for this Client/FY");
                continue;
            }

            var exportedTransactionId = Cell(rowNumber, "Transaction ID");
            if (exportedTransactionId.Length > 0 &&
                !exportedTransactionId.Equals(transaction.TransactionId, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"row {rowNumber}: permanent Transaction ID no longer matches");
                continue;
            }

            var requestedKey = TallyMasterIdentity.Key(requested);
            MasterRecord? resolvedMaster = null;
            var resolutionAmbiguous = false;

            if (requestedKey.Length > 0 && ledgerMasterResolutions.TryGetValue(requestedKey, out var lmMaster))
            {
                resolvedMaster = lmMaster;
            }
            else if (requestedKey.Length > 0)
            {
                if (TryResolveUniqueMasterLedger(requested, ledgerMasters, out var directMaster, out var dupDirect))
                {
                    resolvedMaster = directMaster;
                }
                else if (dupDirect)
                {
                    resolutionAmbiguous = true;
                }
                else if (TryResolveAliasToUniqueMasterLedger(
                             clientId,
                             financialYear,
                             requested,
                             requestedKey,
                             ledgerMasters,
                             masterMergeAliases,
                             partyRules,
                             out var aliasMaster))
                {
                    resolvedMaster = aliasMaster;
                }
            }

            // A later in-app mapping always wins over an older exported workbook.
            if (!IsEmptyLedgerForExport(transaction))
            {
                var compareName = resolvedMaster?.Name ?? requested;
                if (TallyMasterIdentity.Equivalent(transaction.LedgerName, compareName))
                {
                    unchanged++;
                    if (branchCounterpart.Length > 0 && siblingBranchLedgerNames.Contains(transaction.LedgerName.Trim()))
                    {
                        interBranchCounterparts.Add((transaction.Id, branchCounterpart, rowNumber));
                        touchedInterBranch = true;
                    }
                }
                else conflicts++;
                continue;
            }

            if (resolutionAmbiguous)
            {
                errors.Add($"row {rowNumber}: Ledger '{requested}' has duplicate Master identities and was not guessed");
                continue;
            }

            if (resolvedMaster is null)
            {
                if (requestedKey.Length == 0 || IsSuspenseGroupName(requested) || requested.Equals("Suspense", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"row {rowNumber}: choose a non-Suspense Ledger");
                    continue;
                }

                var stagedDisplayName = pendingRenameBySourceKey.TryGetValue(requestedKey, out var renamedPending)
                    ? renamedPending
                    : requested;

                unknownByTransactionId[transaction.Id] = stagedDisplayName;
                if (!unknownStats.TryGetValue(requestedKey, out var tracker))
                {
                    tracker = new UnknownLedgerTracker(requested);
                    unknownStats[requestedKey] = tracker;
                }
                tracker.Add(transaction);
                continue;
            }

            var canonical = resolvedMaster.Name.Trim();
            if (canonical.Length == 0 || IsSuspenseGroupName(canonical))
            {
                errors.Add($"row {rowNumber}: choose a non-Suspense Ledger");
                continue;
            }

            transaction.LedgerName = canonical;
            transaction.MappingStatus = "Mapped";
            _repository.SaveTransaction(transaction);
            updated++;
            if (siblingBranchLedgerNames.Contains(canonical))
            {
                touchedInterBranch = true;
                if (branchCounterpart.Length > 0)
                    interBranchCounterparts.Add((transaction.Id, branchCounterpart, rowNumber));
            }
        }

        var interBranchSynced = 0;
        var interBranchJournalsCreated = 0;
        var interBranchJournalsUpdated = 0;
        var interBranchTargetClients = new HashSet<long>();
        if (_branchEngine is not null && branchFamily is not null && branchFamily.HasBranches &&
            (touchedInterBranch || interBranchCounterparts.Count > 0))
        {
            var ibSync = _branchEngine.DetectAndSyncInterBranchTransactions(clientId, runBankTransferAutoMatch: true);
            interBranchSynced = ibSync.TotalTransactions;
            foreach (var (txId, counterpartName, rowNo) in interBranchCounterparts)
            {
                var link = ibSync.Transactions.FirstOrDefault(t =>
                    t.SourceClientId == clientId &&
                    t.SourceModule == InterBranchSourceModule.Bank &&
                    t.SourceRecordId == txId);
                if (link is null)
                {
                    errors.Add($"row {rowNo}: Inter-branch link not found for counterpart '{counterpartName}'.");
                    continue;
                }
                if (link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer)
                    continue;
                var hadExistingJournal = link.CounterpartJournalId.HasValue && link.CounterpartJournalId.Value > 0;
                if (hadExistingJournal &&
                    link.Status == InterBranchMatchStatus.CounterpartJournalCreated &&
                    TallyMasterIdentity.Equivalent(link.CounterpartLedgerName, counterpartName))
                    continue;

                try
                {
                    _branchEngine.CreateOrUpdateCounterpartJournal(new InterBranchCounterpartRequest(link.Id, counterpartName));
                    if (hadExistingJournal) interBranchJournalsUpdated++;
                    else interBranchJournalsCreated++;
                    interBranchTargetClients.Add(link.TargetClientId);
                }
                catch (Exception ex)
                {
                    errors.Add($"row {rowNo}: Mapped to {link.SourceLedgerName}, but counterpart Journal in {link.TargetBranchName} ('{counterpartName}') was not created: {ex.Message}");
                }
            }
        }

        var routedToLedgerMapping = 0;
        if (updated > 0 || unknownByTransactionId.Count > 0)
            _mappingService.Rebuild(clientId, financialYear);

        if (unknownByTransactionId.Count > 0)
            routedToLedgerMapping = StageUnknownLedgersIntoLedgerMapping(clientId, financialYear, unknownByTransactionId, currentTransactions);

        var unknownSummaries = unknownStats.Values
            .OrderByDescending(u => u.Count)
            .ThenBy(u => u.OriginalName, StringComparer.OrdinalIgnoreCase)
            .Select(u => $"{u.OriginalName} ({u.Count:N0} row{(u.Count == 1 ? string.Empty : "s")})")
            .ToArray();

        var workbookUpdatedWithLedgerMaster = false;
        if (syncLedgerMasterSheetInWorkbook &&
            Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase) &&
            (unknownStats.Count > 0 || hadLedgerMasterSheet))
        {
            var entries = BuildLedgerMasterSheetEntries(
                unknownStats,
                reviewErrorSheetEntries,
                resolvedSheetEntries,
                pendingRenameBySourceKey);

            // Refresh latest Master names in case new ledgers were created above.
            var latestMasters = _masterRepository.Get(clientId, financialYear, includeArchived: false, string.Empty)
                .Where(master => !master.IsArchived && !string.IsNullOrWhiteSpace(master.Name))
                .ToArray();
            var ledgerNames = latestMasters
                .Where(master => master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase))
                .Select(master => master.Name.Trim())
                .ToArray();
            var groupNames = BuildValidGroupDropdownNames(latestMasters);

            workbookUpdatedWithLedgerMaster = BankSuspenseWorkbookWriter.WriteOrUpdateLedgerMasterSheet(
                path,
                workbook,
                entries,
                ledgerNames,
                groupNames,
                branchExportOptions?.CounterpartLedgerNames);
        }

        return new BankSuspenseImportResult(
            updated,
            unchanged,
            conflicts,
            errors,
            createdMasters,
            aliasesLearned,
            routedToLedgerMapping,
            unknownSummaries,
            workbookUpdatedWithLedgerMaster,
            interBranchSynced,
            interBranchJournalsCreated,
            interBranchTargetClients.ToArray(),
            interBranchJournalsUpdated);
    }

    private void ProcessLedgerMasterSheet(
        OpenXmlWorksheetData sheet,
        long clientId,
        string financialYear,
        string companyName,
        MasterRecord[] activeGroupRecords,
        ref Dictionary<string, MasterRecord[]> ledgerMasters,
        IReadOnlyDictionary<string, string> masterMergeAliases,
        Dictionary<string, MasterRecord> ledgerMasterResolutions,
        Dictionary<string, string> pendingRenameBySourceKey,
        List<BankSuspenseLedgerMasterEntry> resolvedSheetEntries,
        Dictionary<string, BankSuspenseLedgerMasterEntry> reviewErrorSheetEntries,
        List<string> errors,
        ref int createdMasters,
        ref int aliasesLearned)
    {
        var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (sheet.Rows.TryGetValue(1, out var headerRow))
        {
            foreach (var pair in headerRow)
            {
                var header = pair.Value.Trim();
                if (header.Length > 0 && !headers.ContainsKey(header)) headers[header] = pair.Key;
            }
        }

        string CellOrDefault(int row, string headerName, int fallbackCol)
        {
            var col = headers.TryGetValue(headerName, out var found) ? found : fallbackCol;
            return col > 0 ? sheet.GetCell(row, col).Trim() : string.Empty;
        }

        for (var r = 2; r <= sheet.MaxRow; r++)
        {
            var currentLedger = AccountingText.DisplayName(CellOrDefault(r, "Current Ledger", 1));
            var rowsAndType = CellOrDefault(r, "Rows / Type", 2);
            var renameTarget = AccountingText.DisplayName(CellOrDefault(r, "Rename / Map to AAH Ledger", 4));
            var newGroup = AccountingText.DisplayName(CellOrDefault(r, "New Ledger Group", 5));
            if (currentLedger.Length == 0) continue;

            var currentKey = TallyMasterIdentity.Key(currentLedger);
            if (currentKey.Length == 0) continue;
            if (renameTarget.Length == 0 && newGroup.Length == 0) continue;

            var requestedName = renameTarget.Length > 0 ? renameTarget : currentLedger;
            if (IsSuspenseGroupName(requestedName) || requestedName.Equals("Suspense", StringComparison.OrdinalIgnoreCase))
            {
                var err = $"Ledger Master row {r}: choose a non-Suspense Ledger name for '{currentLedger}'.";
                errors.Add(err);
                reviewErrorSheetEntries[currentKey] = new BankSuspenseLedgerMasterEntry(
                    currentLedger,
                    rowsAndType,
                    "Review: Invalid Ledger",
                    renameTarget,
                    newGroup);
                continue;
            }

            if (newGroup.Length > 0)
            {
                if (!TryResolveValidGroupName(newGroup, activeGroupRecords, out var canonicalGroup, out var groupError))
                {
                    errors.Add($"Ledger Master row {r}: '{newGroup}' {groupError}");
                    reviewErrorSheetEntries[currentKey] = new BankSuspenseLedgerMasterEntry(
                        currentLedger,
                        rowsAndType,
                        "Review: Invalid Group",
                        renameTarget,
                        newGroup);
                    continue;
                }

                var targetKey = TallyMasterIdentity.Key(requestedName);
                MasterRecord? targetMaster = null;
                var wasCreated = false;
                if (ledgerMasters.TryGetValue(targetKey, out var existingMatches))
                {
                    if (existingMatches.Length > 1)
                    {
                        errors.Add($"Ledger Master row {r}: Ledger '{requestedName}' has duplicate Master identities and was not guessed.");
                        reviewErrorSheetEntries[currentKey] = new BankSuspenseLedgerMasterEntry(
                            currentLedger,
                            rowsAndType,
                            "Review: Duplicate Master",
                            renameTarget,
                            newGroup);
                        continue;
                    }
                    targetMaster = existingMatches[0];
                }
                else
                {
                    var created = new MasterRecord
                    {
                        ClientId = clientId,
                        FinancialYear = financialYear,
                        Name = requestedName,
                        Parent = canonicalGroup,
                        Company = companyName,
                        Type = "Ledger",
                        Source = "Bank Suspense Workbook",
                        IsUserEdited = true
                    };
                    _masterRepository.Save(created);
                    createdMasters++;
                    wasCreated = true;

                    var refreshed = _masterRepository.Get(clientId, financialYear, includeArchived: false, string.Empty)
                        .Where(master => !master.IsArchived && !string.IsNullOrWhiteSpace(master.Name))
                        .ToArray();
                    ledgerMasters = BuildActiveLedgerMap(refreshed);
                    if (TryResolveUniqueMasterLedger(requestedName, ledgerMasters, out var fetched, out _))
                        targetMaster = fetched;
                    else
                        targetMaster = created;
                }

                if (targetMaster is not null)
                {
                    ledgerMasterResolutions[currentKey] = targetMaster;
                    if (!TallyMasterIdentity.Equivalent(currentLedger, targetMaster.Name))
                    {
                        RecordSuspenseAlias(clientId, financialYear, currentLedger, targetMaster);
                        aliasesLearned++;
                    }
                    resolvedSheetEntries.Add(new BankSuspenseLedgerMasterEntry(
                        currentLedger,
                        rowsAndType,
                        wasCreated ? "Created in Master" : "Mapped to AAH Ledger",
                        targetMaster.Name.Trim(),
                        wasCreated ? canonicalGroup : string.Empty));
                }
                continue;
            }

            // Rename / Map to AAH Ledger without creating a new group -> must match an existing active AAH Master ledger.
            if (TryResolveUniqueMasterLedger(renameTarget, ledgerMasters, out var matchedExisting, out var duplicateMatched))
            {
                ledgerMasterResolutions[currentKey] = matchedExisting!;
                if (!TallyMasterIdentity.Equivalent(currentLedger, matchedExisting!.Name))
                {
                    RecordSuspenseAlias(clientId, financialYear, currentLedger, matchedExisting);
                    aliasesLearned++;
                }
                resolvedSheetEntries.Add(new BankSuspenseLedgerMasterEntry(
                    currentLedger,
                    rowsAndType,
                    "Mapped to AAH Ledger",
                    matchedExisting.Name.Trim(),
                    string.Empty));
                continue;
            }

            if (!duplicateMatched)
            {
                var renameKey = TallyMasterIdentity.Key(renameTarget);
                if (masterMergeAliases.TryGetValue(renameKey, out var mergedTarget) &&
                    TryResolveUniqueMasterLedger(mergedTarget, ledgerMasters, out var mergedMaster, out _))
                {
                    ledgerMasterResolutions[currentKey] = mergedMaster!;
                    if (!TallyMasterIdentity.Equivalent(currentLedger, mergedMaster!.Name))
                    {
                        RecordSuspenseAlias(clientId, financialYear, currentLedger, mergedMaster);
                        aliasesLearned++;
                    }
                    resolvedSheetEntries.Add(new BankSuspenseLedgerMasterEntry(
                        currentLedger,
                        rowsAndType,
                        "Mapped to AAH Ledger",
                        mergedMaster.Name.Trim(),
                        string.Empty));
                    continue;
                }
            }

            if (duplicateMatched)
            {
                errors.Add($"Ledger Master row {r}: Ledger '{renameTarget}' has duplicate Master identities and was not guessed.");
                reviewErrorSheetEntries[currentKey] = new BankSuspenseLedgerMasterEntry(
                    currentLedger,
                    rowsAndType,
                    "Review: Duplicate Master",
                    renameTarget,
                    string.Empty);
            }
            else
            {
                errors.Add($"Ledger Master row {r}: Ledger '{renameTarget}' does not exist in Master — select 'New Ledger Group' in column E to create it.");
                pendingRenameBySourceKey[currentKey] = renameTarget;
                reviewErrorSheetEntries[currentKey] = new BankSuspenseLedgerMasterEntry(
                    currentLedger,
                    rowsAndType,
                    "Review: Select Group",
                    renameTarget,
                    string.Empty);
            }
        }
    }

    private void RecordSuspenseAlias(
        long clientId,
        string financialYear,
        string rawSourceName,
        MasterRecord targetMaster)
    {
        var raw = AccountingText.DisplayName(rawSourceName);
        var key = TallyMasterIdentity.Key(raw);
        var canonical = targetMaster.Name?.Trim() ?? string.Empty;
        var parent = targetMaster.Parent?.Trim() ?? string.Empty;
        if (key.Length == 0 || canonical.Length == 0) return;

        _governanceRepository?.RecordLedgerSuggestionDecision(
            clientId,
            financialYear,
            SuspenseAliasKeyPrefix + key,
            canonical,
            parent,
            accepted: true,
            reason: "Suspense Ledger Master remap");

        if (_partyLedgerMappingRepository is not null &&
            (parent.Equals("Sundry Creditors", StringComparison.OrdinalIgnoreCase) ||
             parent.Equals("Sundry Debtors", StringComparison.OrdinalIgnoreCase)))
        {
            var module = parent.Equals("Sundry Debtors", StringComparison.OrdinalIgnoreCase)
                ? GstAccountLedgerModules.Sales
                : GstAccountLedgerModules.Purchase;
            var rule = new PartyLedgerMappingRule(
                0,
                clientId,
                financialYear.Trim(),
                module,
                raw,
                key,
                PartyLedgerMatcher.NormalizeBusinessName(raw),
                string.Empty,
                canonical,
                targetMaster.TallyMasterId?.Trim() ?? string.Empty,
                DateTime.UtcNow);
            _partyLedgerMappingRepository.SaveRules(clientId, financialYear, module, [rule]);
        }
    }

    private bool TryResolveAliasToUniqueMasterLedger(
        long clientId,
        string financialYear,
        string rawName,
        string requestedKey,
        IReadOnlyDictionary<string, MasterRecord[]> ledgerMasters,
        IReadOnlyDictionary<string, string> masterMergeAliases,
        IReadOnlyList<PartyLedgerMappingRule> partyRules,
        out MasterRecord? target)
    {
        target = null;
        if (masterMergeAliases.TryGetValue(requestedKey, out var mergeTarget) &&
            TryResolveUniqueMasterLedger(mergeTarget, ledgerMasters, out target, out _))
        {
            return true;
        }

        var learned = _governanceRepository?.GetLearnedLedger(clientId, financialYear, SuspenseAliasKeyPrefix + requestedKey);
        if (learned is not null &&
            !string.IsNullOrWhiteSpace(learned.Value.Ledger) &&
            TryResolveUniqueMasterLedger(learned.Value.Ledger, ledgerMasters, out target, out _))
        {
            return true;
        }

        if (partyRules.Count > 0)
        {
            var bizKey = PartyLedgerMatcher.NormalizeBusinessName(rawName);
            var matchedTargets = partyRules
                .Where(rule => !string.IsNullOrWhiteSpace(rule.TargetLedgerName))
                .Where(rule =>
                    (requestedKey.Length > 0 && rule.SourceNormalizedKey.Equals(requestedKey, StringComparison.OrdinalIgnoreCase)) ||
                    (bizKey.Length > 0 && rule.SourceBusinessKey.Equals(bizKey, StringComparison.OrdinalIgnoreCase)))
                .Select(rule => rule.TargetLedgerName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (matchedTargets.Length == 1 &&
                TryResolveUniqueMasterLedger(matchedTargets[0], ledgerMasters, out target, out _))
            {
                return true;
            }
        }

        target = null;
        return false;
    }

    private IReadOnlyList<PartyLedgerMappingRule> LoadPartyRules(long clientId, string financialYear)
    {
        if (_partyLedgerMappingRepository is null) return [];
        try
        {
            var purchase = _partyLedgerMappingRepository.GetRules(clientId, financialYear, GstAccountLedgerModules.Purchase);
            var sales = _partyLedgerMappingRepository.GetRules(clientId, financialYear, GstAccountLedgerModules.Sales);
            return purchase.Concat(sales).ToArray();
        }
        catch
        {
            return [];
        }
    }

    private int StageUnknownLedgersIntoLedgerMapping(
        long clientId,
        string financialYear,
        IReadOnlyDictionary<long, string> unknownByTransactionId,
        IReadOnlyDictionary<long, BankTransactionRecord> transactionsById)
    {
        var mappings = _repository.GetLedgerMappings(clientId, financialYear, pendingOnly: false);
        if (mappings.Count == 0) return 0;

        var updatedMappings = new List<BankLedgerMapping>(mappings.Count);
        var stagedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mapping in mappings)
        {
            var ids = mapping.TransactionIds.Where(id => id > 0).Distinct().ToList();
            if (mapping.Status.Equals("Mapped", StringComparison.OrdinalIgnoreCase) ||
                ids.Count == 0 ||
                !ids.Any(unknownByTransactionId.ContainsKey))
            {
                updatedMappings.Add(mapping);
                continue;
            }

            var perUnknownIds = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
            var unknownDisplayByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var remainingIds = new List<long>();

            foreach (var txId in ids)
            {
                if (unknownByTransactionId.TryGetValue(txId, out var unknownDisplay))
                {
                    var uKey = TallyMasterIdentity.Key(unknownDisplay);
                    if (!perUnknownIds.TryGetValue(uKey, out var list))
                    {
                        list = [];
                        perUnknownIds[uKey] = list;
                        unknownDisplayByKey[uKey] = unknownDisplay;
                    }
                    list.Add(txId);
                }
                else
                {
                    remainingIds.Add(txId);
                }
            }

            if (remainingIds.Count == 0 && perUnknownIds.Count == 1)
            {
                var uName = unknownDisplayByKey.Values.First();
                mapping.LedgerName = uName;
                mapping.MasterGroup = string.Empty;
                mapping.Status = "Suggested";
                mapping.UpdatedUtc = DateTime.UtcNow;
                updatedMappings.Add(mapping);
                stagedKeys.Add(TallyMasterIdentity.Key(uName));
                continue;
            }

            if (remainingIds.Count > 0)
            {
                ApplyCounts(mapping, remainingIds, transactionsById);
                updatedMappings.Add(mapping);
            }

            var usedOriginalRow = remainingIds.Count > 0;
            foreach (var pair in perUnknownIds)
            {
                var uName = unknownDisplayByKey[pair.Key];
                var subsetIds = pair.Value;
                stagedKeys.Add(pair.Key);

                if (!usedOriginalRow)
                {
                    usedOriginalRow = true;
                    mapping.LedgerName = uName;
                    mapping.MasterGroup = string.Empty;
                    mapping.Status = "Suggested";
                    mapping.UpdatedUtc = DateTime.UtcNow;
                    ApplyCounts(mapping, subsetIds, transactionsById);
                    updatedMappings.Add(mapping);
                }
                else
                {
                    var split = new BankLedgerMapping
                    {
                        ClientId = mapping.ClientId,
                        FinancialYear = mapping.FinancialYear,
                        BankFilter = mapping.BankFilter,
                        VoucherType = ResolveVoucherType(subsetIds, transactionsById, mapping.VoucherType),
                        SummaryName = mapping.SummaryName,
                        NarrationPattern = $"{mapping.NarrationPattern} · {uName}",
                        SourceLedgerName = mapping.SourceLedgerName,
                        LedgerName = uName,
                        MasterGroup = string.Empty,
                        Status = "Suggested",
                        UpdatedUtc = DateTime.UtcNow
                    };
                    ApplyCounts(split, subsetIds, transactionsById);
                    updatedMappings.Add(split);
                }
            }
        }

        _repository.ReplaceLedgerMappings(clientId, financialYear, updatedMappings);
        return stagedKeys.Count;
    }

    private static void ApplyCounts(
        BankLedgerMapping mapping,
        List<long> ids,
        IReadOnlyDictionary<long, BankTransactionRecord> transactionsById)
    {
        mapping.TransactionIds = ids;
        mapping.MatchCount = ids.Count;
        mapping.PaymentMatchCount = ids.Count(id =>
            transactionsById.TryGetValue(id, out var tx) &&
            tx.Mode.Equals("Payment", StringComparison.OrdinalIgnoreCase));
        mapping.ReceiptMatchCount = ids.Count(id =>
            transactionsById.TryGetValue(id, out var tx) &&
            tx.Mode.Equals("Receipt", StringComparison.OrdinalIgnoreCase));
    }

    private static string ResolveVoucherType(
        IReadOnlyList<long> ids,
        IReadOnlyDictionary<long, BankTransactionRecord> transactionsById,
        string fallback)
    {
        var modes = ids
            .Select(id => transactionsById.TryGetValue(id, out var tx) ? tx.Mode?.Trim() ?? string.Empty : string.Empty)
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return modes.Length == 1 ? modes[0] : fallback;
    }

    private static IReadOnlyList<BankSuspenseLedgerMasterEntry> BuildLedgerMasterSheetEntries(
        IReadOnlyDictionary<string, UnknownLedgerTracker> unknownStats,
        IReadOnlyDictionary<string, BankSuspenseLedgerMasterEntry> reviewErrorEntries,
        IReadOnlyList<BankSuspenseLedgerMasterEntry> resolvedEntries,
        IReadOnlyDictionary<string, string> pendingRenameBySourceKey)
    {
        var entries = new List<BankSuspenseLedgerMasterEntry>();
        var addedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in unknownStats.OrderByDescending(x => x.Value.Count).ThenBy(x => x.Value.OriginalName, StringComparer.OrdinalIgnoreCase))
        {
            addedKeys.Add(pair.Key);
            var tracker = pair.Value;
            var rowsAndType = tracker.FormatSummary();
            if (reviewErrorEntries.TryGetValue(pair.Key, out var reviewEntry))
            {
                entries.Add(new BankSuspenseLedgerMasterEntry(
                    tracker.OriginalName,
                    rowsAndType,
                    reviewEntry.Status,
                    reviewEntry.RenameToAahLedger,
                    reviewEntry.NewLedgerGroup));
            }
            else
            {
                var pendingRename = pendingRenameBySourceKey.TryGetValue(pair.Key, out var r) ? r : string.Empty;
                entries.Add(new BankSuspenseLedgerMasterEntry(
                    tracker.OriginalName,
                    rowsAndType,
                    "Pending (In Ledger Mapping)",
                    pendingRename,
                    string.Empty));
            }
        }

        foreach (var pair in reviewErrorEntries)
        {
            if (addedKeys.Add(pair.Key))
                entries.Add(pair.Value);
        }

        foreach (var resolved in resolvedEntries)
        {
            var key = TallyMasterIdentity.Key(resolved.CurrentLedger);
            if (addedKeys.Add(key))
                entries.Add(resolved);
        }

        return entries;
    }

    private static Dictionary<string, MasterRecord[]> BuildActiveLedgerMap(IEnumerable<MasterRecord> masters) =>
        masters
            .Where(master => master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !master.IsArchived)
            .Where(master => !string.IsNullOrWhiteSpace(master.Name))
            .GroupBy(master => TallyMasterIdentity.Key(master.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

    private static bool TryResolveUniqueMasterLedger(
        string requestedName,
        IReadOnlyDictionary<string, MasterRecord[]> ledgerMasters,
        out MasterRecord? master,
        out bool isDuplicate)
    {
        master = null;
        isDuplicate = false;
        var key = TallyMasterIdentity.Key(requestedName);
        if (key.Length == 0 || !ledgerMasters.TryGetValue(key, out var matches) || matches.Length == 0)
            return false;

        var distinctMasterIds = matches
            .Select(m => !string.IsNullOrWhiteSpace(m.TallyMasterId) ? m.TallyMasterId.Trim() : m.PersistentId.ToString(CultureInfo.InvariantCulture))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (matches.Length > 1 && distinctMasterIds > 1)
        {
            isDuplicate = true;
            return false;
        }

        master = matches[0];
        return true;
    }

    private static bool TryResolveValidGroupName(
        string requestedGroup,
        MasterRecord[] activeGroups,
        out string canonicalGroup,
        out string errorReason)
    {
        canonicalGroup = string.Empty;
        errorReason = string.Empty;

        var trimmed = AccountingText.DisplayName(requestedGroup);
        if (trimmed.Length == 0 || IsSuspenseGroupName(trimmed) || trimmed.Equals("Primary", StringComparison.OrdinalIgnoreCase))
        {
            errorReason = "cannot be Primary or Suspense A/c.";
            return false;
        }

        if (MasterSynchronizationService.TryResolveTallyPrebuiltLedgerGroup(trimmed, out var prebuilt))
        {
            canonicalGroup = prebuilt;
            return true;
        }

        var key = AccountingText.DuplicateKey(trimmed);
        var matches = activeGroups
            .Where(g => AccountingText.DuplicateKey(g.Name) == key)
            .ToArray();
        if (matches.Length == 1)
        {
            canonicalGroup = matches[0].Name.Trim();
            return true;
        }
        if (matches.Length > 1)
        {
            errorReason = "matches duplicate Groups and was not guessed.";
            return false;
        }

        errorReason = "does not exist as a Tally Group.";
        return false;
    }

    private static string[] BuildValidGroupDropdownNames(IEnumerable<MasterRecord> masters)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var group in MasterSynchronizationService.TallyPrebuiltLedgerGroupNames
                     .Concat(masters.Where(m => m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase)).Select(m => m.Name)))
        {
            var trimmed = (group ?? string.Empty).Trim();
            if (trimmed.Length == 0 ||
                trimmed.Equals("Primary", StringComparison.OrdinalIgnoreCase) ||
                IsSuspenseGroupName(trimmed))
            {
                continue;
            }
            if (set.Add(trimmed))
                list.Add(trimmed);
        }
        return list.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string ReadWorkbookMeta(OpenXmlWorkbookData workbook, string sheetName, string key)
    {
        if (!workbook.TryGetWorksheet(sheetName, out var meta)) return string.Empty;
        for (var row = 1; row <= meta.MaxRow; row++)
            if (meta.GetCell(row, 1).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return meta.GetCell(row, 2).Trim();
        return string.Empty;
    }

    private static bool IsEmptyLedgerForExport(BankTransactionRecord row)
    {
        var ledger = row.LedgerName?.Trim() ?? string.Empty;
        return ledger.Length == 0 || IsSuspenseGroupName(ledger);
    }

    private static bool IsSuspenseGroupName(string value) =>
        value.Equals("Suspense A/c", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("Suspense A/C", StringComparison.OrdinalIgnoreCase);

    private sealed class UnknownLedgerTracker(string originalName)
    {
        public string OriginalName { get; } = originalName;
        public int Count { get; private set; }
        public int PaymentCount { get; private set; }
        public int ReceiptCount { get; private set; }
        public string SampleNarration { get; private set; } = string.Empty;

        public void Add(BankTransactionRecord tx)
        {
            Count++;
            if (tx.Mode.Equals("Payment", StringComparison.OrdinalIgnoreCase)) PaymentCount++;
            else if (tx.Mode.Equals("Receipt", StringComparison.OrdinalIgnoreCase)) ReceiptCount++;
            if (SampleNarration.Length == 0 && !string.IsNullOrWhiteSpace(tx.Narration))
            {
                var clean = AccountingText.CleanWhitespace(tx.Narration);
                SampleNarration = clean.Length > 55 ? clean[..52] + "..." : clean;
            }
        }

        public string FormatSummary()
        {
            var parts = new List<string>();
            if (PaymentCount > 0) parts.Add($"{PaymentCount} Payment");
            if (ReceiptCount > 0) parts.Add($"{ReceiptCount} Receipt");
            var other = Count - PaymentCount - ReceiptCount;
            if (other > 0) parts.Add($"{other} Other");
            var typeText = parts.Count > 0 ? $" ({string.Join(", ", parts)})" : string.Empty;
            var sample = SampleNarration.Length > 0 ? $" • {SampleNarration}" : string.Empty;
            return $"{Count:N0} row{(Count == 1 ? string.Empty : "s")}{typeText}{sample}";
        }
    }
}

public sealed record BankSuspenseImportResult(
    int Updated,
    int Unchanged,
    int Conflicts,
    IReadOnlyList<string> Errors,
    int CreatedMasters = 0,
    int AliasesLearned = 0,
    int RoutedToLedgerMapping = 0,
    IReadOnlyList<string>? UnknownLedgers = null,
    bool WorkbookUpdatedWithLedgerMaster = false,
    int InterBranchSynced = 0,
    int InterBranchJournalsCreated = 0,
    IReadOnlyList<long>? InterBranchTargetClientIds = null,
    int InterBranchJournalsUpdated = 0)
{
    public IReadOnlyList<string> UnknownLedgerList => UnknownLedgers ?? [];
    public IReadOnlyList<long> InterBranchTargetClients => InterBranchTargetClientIds ?? [];
    public int InterBranchJournalsTotal => InterBranchJournalsCreated + InterBranchJournalsUpdated;
    public bool HasReview => Conflicts > 0 || Errors.Count > 0 || UnknownLedgerList.Count > 0;

    public string Summary
    {
        get
        {
            var extras = new List<string>();
            if (CreatedMasters > 0) extras.Add($"created {CreatedMasters:N0} master(s)");
            if (AliasesLearned > 0) extras.Add($"learned {AliasesLearned:N0} alias(es)");
            if (InterBranchJournalsCreated > 0) extras.Add($"created {InterBranchJournalsCreated:N0} inter-branch Journal(s)");
            if (InterBranchJournalsUpdated > 0) extras.Add($"updated {InterBranchJournalsUpdated:N0} inter-branch Journal(s)");
            if (UnknownLedgerList.Count > 0) extras.Add($"routed {UnknownLedgerList.Count:N0} unknown ledger(s) to Ledger Mapping");
            var extraText = extras.Count > 0 ? ", " + string.Join(", ", extras) : string.Empty;
            return $"Suspense import • mapped {Updated:N0}, unchanged {Unchanged:N0}, conflicts {Conflicts:N0}, errors {Errors.Count:N0}{extraText}.";
        }
    }
}
