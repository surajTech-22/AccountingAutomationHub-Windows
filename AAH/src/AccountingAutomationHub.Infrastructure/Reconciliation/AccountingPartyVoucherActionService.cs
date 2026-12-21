using System.Globalization;
using AccountingAutomationHub.Application.Banking;
using AccountingAutomationHub.Application.Journals;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Infrastructure.Accounting;
using AccountingAutomationHub.Infrastructure.Banking;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

/// <summary>
/// Preview-first direct voucher creation, Tally sync & bank/cash ledger re-mapping service invoked
/// directly from the Ledger Verification module. Enforces Dr=Expenses/Assets & Cr=Liabilities/Incomes
/// with a mandatory Cross-Side confirmation gate before persisting or syncing to Tally.
/// </summary>
public sealed class AccountingPartyVoucherActionService(
    IPartyLedgerBookSource bookSource,
    ILedgerVerificationRepository verificationRepository,
    IJournalRepository journalRepository,
    IBankingRepository bankingRepository,
    IPurchaseRecordRepository purchaseRepository,
    ISalesRecordRepository salesRepository,
    IMasterRepository masterRepository,
    LedgerTotalService ledgerTotalService,
    Func<long, string, DirectVoucherActionKind, DateTime?, DateTime?, CancellationToken, Task<int>>? syncNewVouchersToTallyAsync = null,
    Action<long, string, string, long, string>? queueDeletedAahVoucherInTally = null,
    Func<long, string, DirectVoucherActionKind, DateTime?, DateTime?, CancellationToken, Task<(int Synced, string ErrorMessage)>>? syncDetailedToTallyAsync = null) : IPartyVoucherActionService
{
    private const decimal MinAmountTolerance = 0.005m;

    private sealed record BatchVoucherItem(
        DateTime Date,
        decimal Amount,
        bool PartyIsDebit,
        string ReferenceNumber,
        string Narration);

    public IReadOnlyList<LedgerMasterSummaryItem> GetFilteredCounterLedgers(
        long clientId,
        string financialYear,
        bool counterIsDebit,
        bool includeCrossSide)
    {
        var all = bookSource.GetMasterLedgerCatalog(clientId, financialYear);
        var wantedSide = counterIsDebit
            ? LedgerNaturalSide.ExpensesOrAssets
            : LedgerNaturalSide.LiabilitiesOrIncomes;

        if (includeCrossSide)
        {
            return all
                .OrderByDescending(m => m.NaturalSide == wantedSide)
                .ThenBy(m => IsPartyGroup(m.ParentGroup))
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        return all
            .Where(m => m.NaturalSide == wantedSide)
            .OrderBy(m => IsPartyGroup(m.ParentGroup))
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<string> GetAvailableLedgerGroups(
        long clientId,
        string financialYear)
    {
        string[] standardGroups =
        [
            "Indirect Expenses",
            "Direct Expenses",
            "Indirect Incomes",
            "Direct Incomes",
            "Current Assets",
            "Current Liabilities",
            "Sundry Debtors",
            "Sundry Creditors",
            "Deposits (Asset)",
            "Duties & Taxes",
            "Cash-in-Hand",
            "Bank Accounts",
            "Purchase Accounts",
            "Sales Accounts",
            "Fixed Assets",
            "Loans (Liability)",
            "Provisions",
            "Branch / Divisions",
            "Suspense A/c"
        ];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(32);

        foreach (var g in standardGroups)
        {
            if (seen.Add(g))
                ordered.Add(g);
        }

        if (clientId > 0 && !string.IsNullOrWhiteSpace(financialYear))
        {
            var masters = masterRepository.Get(clientId, financialYear, includeArchived: false) ?? [];
            foreach (var name in masters
                .Where(m => m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Name))
                .Select(m => m.Name.Trim())
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (seen.Add(name))
                    ordered.Add(name);
            }
            foreach (var parent in masters
                .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Parent))
                .Select(m => m.Parent.Trim())
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (seen.Add(parent))
                    ordered.Add(parent);
            }
        }

        return ordered;
    }

    public LedgerNaturalSide ClassifyGroupNaturalSide(string? parentGroup) =>
        AccountingPartyLedgerBookSource.ClassifyNaturalSide(parentGroup);

    public string ValidateCrossSide(long clientId, string financialYear, DirectVoucherDraftRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ActionKind is DirectVoucherActionKind.BankLedgerRemap
            or DirectVoucherActionKind.SyncToTally
            or DirectVoucherActionKind.InspectTallyVoucher
            or DirectVoucherActionKind.ManualLinkVoucher
            or DirectVoucherActionKind.None)
            return string.Empty;

        var catalog = bookSource.GetMasterLedgerCatalog(clientId, financialYear)
            .ToDictionary(m => TallyMasterIdentity.Key(m.Name), StringComparer.OrdinalIgnoreCase);
        var partyKey = TallyMasterIdentity.Key(request.PartyLedgerName);

        var linesToCheck = new List<DirectVoucherLineDraft>();
        if (request.CustomSplitLines is { Count: >= 2 })
            linesToCheck.AddRange(request.CustomSplitLines);
        else if (request.PreviewLines.Count > 0)
            linesToCheck.AddRange(request.PreviewLines);
        else
            linesToCheck.AddRange(BuildDraftLines(request, catalog));

        // When batch-propagating individual vouchers, validate ALL distinct Dr/Cr polarities present in TargetLines
        if (request.PropagateToRelatedEntries && !request.ConsolidateBatch && request.TargetLines.Count > 1)
        {
            var counterName = (request.CounterLedgerName ?? string.Empty).Trim();
            if (counterName.Length > 0)
            {
                var counterMeta = catalog.GetValueOrDefault(TallyMasterIdentity.Key(counterName));
                var fallbackGroup = counterMeta?.ParentGroup
                    ?? (request.CreateCounterLedgerIfMissing ? request.NewCounterLedgerParentGroup.Trim() : string.Empty);
                var fallbackSide = counterMeta?.NaturalSide
                    ?? (fallbackGroup.Length > 0
                        ? AccountingPartyLedgerBookSource.ClassifyNaturalSide(fallbackGroup)
                        : LedgerNaturalSide.Unknown);
                var batchItems = ExtractEligibleBatchItems(request);
                var distinctCounterPolarities = batchItems
                    .Select(item => !item.PartyIsDebit)
                    .Distinct()
                    .ToArray();

                foreach (var counterDr in distinctCounterPolarities)
                {
                    var drCr = counterDr ? "Dr" : "Cr";
                    var alreadyPresent = linesToCheck.Any(l =>
                        !l.IsAnchorParty &&
                        TallyMasterIdentity.Key(l.LedgerName).Equals(TallyMasterIdentity.Key(counterName), StringComparison.OrdinalIgnoreCase) &&
                        l.DrCr.Equals(drCr, StringComparison.OrdinalIgnoreCase));
                    if (!alreadyPresent)
                    {
                        linesToCheck.Add(new DirectVoucherLineDraft
                        {
                            DrCr = drCr,
                            LedgerName = counterName,
                            ParentGroup = fallbackGroup,
                            LedgerNaturalSide = fallbackSide,
                            Amount = request.Amount,
                            IsAnchorParty = false
                        });
                    }
                }
            }
        }

        var crossWarnings = new List<string>();
        var seenWarnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in linesToCheck)
        {
            if (line.IsAnchorParty || TallyMasterIdentity.Key(line.LedgerName).Equals(partyKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var side = line.LedgerNaturalSide;
            var group = line.ParentGroup;
            var rootCat = string.Empty;
            if (catalog.TryGetValue(TallyMasterIdentity.Key(line.LedgerName), out var meta))
            {
                side = meta.NaturalSide;
                group = meta.ParentGroup;
                rootCat = meta.RootCategory;
            }
            else if (request.CreateCounterLedgerIfMissing &&
                     !string.IsNullOrWhiteSpace(request.NewCounterLedgerParentGroup) &&
                     TallyMasterIdentity.Key(line.LedgerName).Equals(TallyMasterIdentity.Key(request.CounterLedgerName), StringComparison.OrdinalIgnoreCase))
            {
                group = request.NewCounterLedgerParentGroup.Trim();
                side = AccountingPartyLedgerBookSource.ClassifyNaturalSide(group);
            }

            var isDr = line.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase);
            var isCr = line.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase);
            if (isDr && side == LedgerNaturalSide.LiabilitiesOrIncomes)
            {
                var msg = $"'{line.LedgerName}' ({group} • {rootCat}) is being posted on Debit (Dr), whereas normal Dr entries expect Expenses or Assets.";
                if (seenWarnings.Add(msg)) crossWarnings.Add(msg);
            }
            else if (isCr && side == LedgerNaturalSide.ExpensesOrAssets)
            {
                var msg = $"'{line.LedgerName}' ({group} • {rootCat}) is being posted on Credit (Cr), whereas normal Cr entries expect Liabilities or Incomes.";
                if (seenWarnings.Add(msg)) crossWarnings.Add(msg);
            }
        }

        return string.Join("\n", crossWarnings);
    }

    public async Task<DirectVoucherExecutionResult> ExecuteAsync(
        DirectVoucherDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ClientId <= 0 || string.IsNullOrWhiteSpace(request.FinancialYear))
            throw new InvalidOperationException("Select a valid Client and Financial Year first.");

        var clientId = request.ClientId;
        var fy = request.FinancialYear.Trim();
        var partyLedger = (request.PartyLedgerName ?? string.Empty).Trim();
        if (partyLedger.Length == 0 && request.ActionKind != DirectVoucherActionKind.SyncToTally)
            throw new InvalidOperationException("Select a valid Party Ledger first.");

        // -------------------------------------------------------------------------
        // Dedicated SyncToTally flow: never creates any AAH voucher or narration rule
        // -------------------------------------------------------------------------
        if (request.ActionKind == DirectVoucherActionKind.SyncToTally)
        {
            return await ExecuteSyncToTallyAsync(clientId, fy, request, cancellationToken).ConfigureAwait(false);
        }

        var counterLedger = (request.CounterLedgerName ?? string.Empty).Trim();

        // Resolve Cash default counter ledger from CashEntrySettings when blank
        if (request.ActionKind == DirectVoucherActionKind.CashOrPaymentReceipt && counterLedger.Length == 0)
        {
            var settings = bankingRepository.GetCashSettings(clientId, fy);
            if (!string.IsNullOrWhiteSpace(settings?.DefaultCommonLedger))
                counterLedger = settings.DefaultCommonLedger.Trim();
        }

        var isVoucherCreation = request.ActionKind is DirectVoucherActionKind.JournalVoucher
            or DirectVoucherActionKind.CashOrPaymentReceipt
            or DirectVoucherActionKind.PurchaseOrDebitNote
            or DirectVoucherActionKind.SalesOrCreditNote;

        var isCustomSplitJournal = request.ActionKind == DirectVoucherActionKind.JournalVoucher &&
                                   request.CustomSplitLines is { Count: >= 2 };

        if (isVoucherCreation)
        {
            if (isCustomSplitJournal)
            {
                var validLines = request.CustomSplitLines
                    .Where(l => !string.IsNullOrWhiteSpace(l.LedgerName) && Math.Abs(l.Amount) > MinAmountTolerance)
                    .ToList();
                if (validLines.Count < 2)
                    throw new InvalidOperationException("Split Journal requires at least 2 valid lines with ledger and non-zero amount.");
                var totalDr = Math.Round(validLines.Sum(l => l.DebitAmount), 2, MidpointRounding.AwayFromZero);
                var totalCr = Math.Round(validLines.Sum(l => l.CreditAmount), 2, MidpointRounding.AwayFromZero);
                if (totalDr <= MinAmountTolerance || Math.Abs(totalDr - totalCr) > 0.01m)
                    throw new InvalidOperationException($"Split Journal must balance (Total Dr ₹{totalDr:N2} vs Total Cr ₹{totalCr:N2}).");

                var crossWarning = ValidateCrossSide(clientId, fy, request);
                if (crossWarning.Length > 0 && !request.CrossSideConfirmed)
                {
                    return new DirectVoucherExecutionResult
                    {
                        Success = false,
                        RequiresCrossSideConfirmation = true,
                        CrossSideWarningMessage = crossWarning,
                        Message = "Cross-wise Dr/Cr mapping requires confirmation before applying."
                    };
                }
            }
            else
            {
                if (counterLedger.Length == 0)
                    throw new InvalidOperationException("Select a Counter / Target Ledger before creating the voucher.");

                if (TallyMasterIdentity.Key(counterLedger).Equals(TallyMasterIdentity.Key(partyLedger), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Counter Ledger cannot be the same as the Party Ledger (self-posting is not allowed).");

                var isMultiLineBatch = request.PropagateToRelatedEntries && !request.ConsolidateBatch && request.TargetLines.Count > 1;
                if (!isMultiLineBatch && Math.Abs(request.Amount) <= MinAmountTolerance)
                    throw new InvalidOperationException("Voucher amount must be greater than zero.");

                // Validate cross-side using resolved counterLedger (including batch polarities)
                var validationRequest = counterLedger.Equals((request.CounterLedgerName ?? string.Empty).Trim(), StringComparison.Ordinal)
                    ? request
                    : CloneWithCounterLedger(request, counterLedger);

                var crossWarning = ValidateCrossSide(clientId, fy, validationRequest);
                if (crossWarning.Length > 0 && !request.CrossSideConfirmed)
                {
                    return new DirectVoucherExecutionResult
                    {
                        Success = false,
                        RequiresCrossSideConfirmation = true,
                        CrossSideWarningMessage = crossWarning,
                        Message = "Cross-wise Dr/Cr mapping requires confirmation before applying."
                    };
                }
            }
        }

        var createdCount = 0;
        var remappedBankOnly = 0;
        var remappedCashOnly = 0;
        var remappedJournalOnly = 0;
        var syncedCount = 0;
        var createdNewCounterLedger = false;
        var explicitNewParentGroup = request.CreateCounterLedgerIfMissing
            ? request.NewCounterLedgerParentGroup?.Trim()
            : null;
        var effectiveVoucherTypeLabel = string.IsNullOrWhiteSpace(request.VoucherType) ? request.ActionKind.ToString() : request.VoucherType.Trim();

        DateTime? minDate = null;
        DateTime? maxDate = null;
        DateTime? bankMinDate = null;
        DateTime? bankMaxDate = null;
        DateTime? cashMinDate = null;
        DateTime? cashMaxDate = null;

        void TrackDate(DateTime dt)
        {
            if (dt == default) return;
            var d = dt.Date;
            if (!minDate.HasValue || d < minDate.Value) minDate = d;
            if (!maxDate.HasValue || d > maxDate.Value) maxDate = d;
        }

        void TrackBankDate(DateTime dt)
        {
            if (dt == default) return;
            var d = dt.Date;
            if (!bankMinDate.HasValue || d < bankMinDate.Value) bankMinDate = d;
            if (!bankMaxDate.HasValue || d > bankMaxDate.Value) bankMaxDate = d;
            TrackDate(d);
        }

        void TrackCashDate(DateTime dt)
        {
            if (dt == default) return;
            var d = dt.Date;
            if (!cashMinDate.HasValue || d < cashMinDate.Value) cashMinDate = d;
            if (!cashMaxDate.HasValue || d > cashMaxDate.Value) cashMaxDate = d;
            TrackDate(d);
        }

        switch (request.ActionKind)
        {
            case DirectVoucherActionKind.BankLedgerRemap:
            {
                var bankHits = new Dictionary<long, CrossLedgerCandidateEntry>();
                var cashHits = new Dictionary<long, CrossLedgerCandidateEntry>();
                var journalHits = new Dictionary<string, CrossLedgerCandidateEntry>(StringComparer.OrdinalIgnoreCase);

                void CollectHit(CrossLedgerCandidateEntry? hit)
                {
                    if (hit is null || hit.RecordId <= 0) return;
                    var mod = (hit.SourceModule ?? string.Empty).Trim();
                    if (mod.Equals("Cash", StringComparison.OrdinalIgnoreCase))
                        cashHits.TryAdd(hit.RecordId, hit);
                    else if (mod.Equals("Journal", StringComparison.OrdinalIgnoreCase))
                        journalHits.TryAdd($"{hit.RecordId}|{TallyMasterIdentity.Key(hit.MappedLedgerName)}", hit);
                    else
                        bankHits.TryAdd(hit.RecordId, hit);
                }

                CollectHit(request.BankRemapTarget);
                foreach (var line in request.TargetLines)
                    CollectHit(line.CrossLedgerHit);

                if (bankHits.Count == 0 && cashHits.Count == 0 && journalHits.Count == 0)
                    throw new InvalidOperationException("No Bank, Cash, or Journal entry was selected to re-map.");

                if (bankHits.Count > 0)
                {
                    var masterGroup = bookSource.GetMasterLedgerCatalog(clientId, fy)
                        .FirstOrDefault(m => TallyMasterIdentity.Key(m.Name).Equals(TallyMasterIdentity.Key(partyLedger), StringComparison.OrdinalIgnoreCase))?.ParentGroup
                        ?? "Sundry Creditors";

                    var accounts = (bankingRepository.GetAccounts(clientId, fy) ?? [])
                        .GroupBy(a => a.Id)
                        .ToDictionary(g => g.Key, g => g.First());
                    var existingBankTxs = (bankingRepository.GetTransactions(clientId, fy, includeArchived: false) ?? [])
                        .GroupBy(t => t.Id)
                        .ToDictionary(g => g.Key, g => g.First());

                    var groupedMappings = bankHits.Values
                        .Select(hit =>
                        {
                            existingBankTxs.TryGetValue(hit.RecordId, out var tx);
                            var bankFilter = tx is not null && accounts.TryGetValue(tx.BankAccountId, out var acc)
                                ? acc.AuthorityName
                                : !string.IsNullOrWhiteSpace(tx?.BankAccountName)
                                    ? tx!.BankAccountName.Trim()
                                    : "All Banks";
                            var voucherType = !string.IsNullOrWhiteSpace(tx?.Mode)
                                ? tx!.Mode.Trim()
                                : !string.IsNullOrWhiteSpace(hit.VoucherType)
                                    ? hit.VoucherType.Trim()
                                    : (hit.Debit > 0m ? "Payment" : "Receipt");
                            var rawNarration = !string.IsNullOrWhiteSpace(tx?.Narration)
                                ? tx!.Narration
                                : (hit.Narration ?? string.Empty);
                            var summaryName = ExcelLedgerMappingParser.GetSummaryName(rawNarration, voucherType);
                            var pattern = ExcelLedgerMappingParser.BuildNormalizedSummary(rawNarration, voucherType);
                            if (string.IsNullOrWhiteSpace(summaryName))
                                summaryName = !string.IsNullOrWhiteSpace(pattern) ? pattern : (!string.IsNullOrWhiteSpace(rawNarration) ? rawNarration.Trim() : $"LV-REMAP-{hit.RecordId}");
                            if (string.IsNullOrWhiteSpace(pattern))
                                pattern = summaryName;
                            var sourceLedger = tx is not null
                                ? (tx.LedgerName ?? string.Empty).Trim()
                                : (hit.MappedLedgerName ?? string.Empty).Trim();
                            var txDate = tx is not null && tx.TransactionDate != default
                                ? tx.TransactionDate.Date
                                : (hit.Date != default ? hit.Date.Date : request.VoucherDate.Date);
                            var isPayment = voucherType.Equals("Payment", StringComparison.OrdinalIgnoreCase) || (tx?.Debit ?? hit.Debit) > 0m;
                            return new
                            {
                                hit.RecordId,
                                BankFilter = bankFilter,
                                VoucherType = voucherType,
                                SummaryName = summaryName,
                                NarrationPattern = pattern,
                                SourceLedgerName = sourceLedger,
                                Date = txDate,
                                IsPayment = isPayment
                            };
                        })
                        .GroupBy(x => $"{x.BankFilter}|{x.VoucherType}|{x.NarrationPattern}|{x.SourceLedgerName}", StringComparer.OrdinalIgnoreCase);

                    foreach (var grp in groupedMappings)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var items = grp.ToArray();
                        var first = items[0];
                        var paymentCount = items.Count(x => x.IsPayment);
                        var receiptCount = items.Length - paymentCount;

                        var updated = bankingRepository.ApplyLedgerMapping(clientId, fy, new BankLedgerMapping
                        {
                            ClientId = clientId,
                            FinancialYear = fy,
                            BankFilter = first.BankFilter,
                            VoucherType = first.VoucherType,
                            SummaryName = first.SummaryName,
                            NarrationPattern = first.NarrationPattern,
                            SourceLedgerName = first.SourceLedgerName,
                            LedgerName = partyLedger,
                            MasterGroup = masterGroup,
                            MatchCount = items.Length,
                            PaymentMatchCount = paymentCount,
                            ReceiptMatchCount = receiptCount,
                            Status = "Mapped",
                            TransactionIds = items.Select(x => x.RecordId).Distinct().ToList()
                        });
                        if (updated > 0)
                        {
                            remappedBankOnly += updated;
                            foreach (var item in items)
                                TrackBankDate(item.Date);
                        }
                    }
                }

                if (cashHits.Count > 0)
                {
                    var cashById = (bankingRepository.GetCashEntries(clientId, fy) ?? [])
                        .GroupBy(c => c.Id)
                        .ToDictionary(g => g.Key, g => g.First());
                    foreach (var hit in cashHits.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!cashById.TryGetValue(hit.RecordId, out var cashEntry))
                            continue;

                        cashEntry.EntryLedger = partyLedger;
                        cashEntry.MappedMasterLedger = partyLedger;
                        cashEntry.IsUserEdited = true;
                        cashEntry.UpdatedUtc = DateTime.UtcNow;
                        bankingRepository.SaveCashEntry(cashEntry);
                        remappedCashOnly++;
                        TrackCashDate(cashEntry.EntryDate != default ? cashEntry.EntryDate : hit.Date);
                    }
                }

                if (journalHits.Count > 0)
                {
                    var journalsById = (journalRepository.GetVouchers(clientId, fy) ?? [])
                        .GroupBy(j => j.PersistentId)
                        .ToDictionary(g => g.Key, g => g.First());
                    foreach (var hit in journalHits.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!journalsById.TryGetValue(hit.RecordId, out var jv))
                            continue;

                        var fromKey = TallyMasterIdentity.Key(hit.MappedLedgerName);
                        var changedAny = false;
                        foreach (var line in jv.Lines ?? [])
                        {
                            if (TallyMasterIdentity.Key(line.LedgerName).Equals(fromKey, StringComparison.OrdinalIgnoreCase))
                            {
                                line.LedgerName = partyLedger;
                                changedAny = true;
                            }
                        }
                        if (!changedAny) continue;

                        jv.IsUserEdited = true;
                        jv.UpdatedUtc = DateTime.UtcNow;
                        journalRepository.SaveVoucher(jv);
                        remappedJournalOnly++;
                        TrackDate(jv.VoucherDate != default ? jv.VoucherDate : hit.Date);
                    }
                }

                break;
            }

            case DirectVoucherActionKind.JournalVoucher:
            {
                effectiveVoucherTypeLabel = "Journal";
                if (isCustomSplitJournal)
                {
                    var validLines = request.CustomSplitLines
                        .Where(l => !string.IsNullOrWhiteSpace(l.LedgerName) && Math.Abs(l.Amount) > MinAmountTolerance)
                        .ToList();
                    foreach (var sl in validLines)
                    {
                        if (!sl.IsAnchorParty)
                        {
                            createdNewCounterLedger |= EnsureCounterMasterExists(
                                clientId, fy, sl.LedgerName.Trim(),
                                sl.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase),
                                request.ActionKind, request.Bucket,
                                string.IsNullOrWhiteSpace(sl.ParentGroup) ? null : sl.ParentGroup.Trim());
                        }
                    }

                    var vDate = request.VoucherDate != default ? request.VoucherDate.Date : DateTime.Today;
                    var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(request.Narration, "Journal");
                    var lineNum = 1;
                    var voucher = new JournalVoucher
                    {
                        ClientId = clientId,
                        FinancialYear = fy,
                        PeriodKey = vDate.ToString("yyyyMM", CultureInfo.InvariantCulture),
                        PeriodLabel = vDate.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
                        VoucherDate = vDate,
                        VoucherNumber = $"LV-{vDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                        VoucherType = "Journal",
                        Narration = effectiveNarration.Trim(),
                        ReferenceNumber = (request.ReferenceNumber ?? string.Empty).Trim(),
                        GenerationMode = "Manual",
                        WorkflowStatus = "Ready",
                        CreatedBy = Environment.UserName,
                        IsUserEdited = true,
                        CreatedUtc = DateTime.UtcNow,
                        UpdatedUtc = DateTime.UtcNow,
                        Lines = validLines.Select(sl => new JournalLine
                        {
                            LineNumber = lineNum++,
                            LedgerName = sl.LedgerName.Trim(),
                            Amount = Math.Round(Math.Abs(sl.Amount), 2, MidpointRounding.AwayFromZero),
                            DrCr = sl.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr",
                            LineRole = sl.IsAnchorParty ? "Party" : "Adjustment"
                        }).ToList()
                    };
                    journalRepository.SaveVoucher(voucher);
                    createdCount = 1;
                    TrackDate(vDate);
                    break;
                }

                createdNewCounterLedger |= EnsureCounterMasterExists(
                    clientId, fy, counterLedger, request.CounterIsDebit, request.ActionKind, request.Bucket, explicitNewParentGroup);

                var existingLvKeys = BuildExistingLvJournalDupKeys(clientId, fy, partyLedger);
                var items = BuildActionItems(request);

                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Amount <= MinAmountTolerance) continue;

                    var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(item.Narration, "Journal");
                    var dupKey = BuildJournalDupKey(item.Date, item.ReferenceNumber, partyLedger, counterLedger, item.PartyIsDebit, item.Amount, effectiveNarration);
                    if (!existingLvKeys.Add(dupKey))
                        continue;

                    SaveSingleJournalVoucher(
                        clientId, fy, item.Date, partyLedger, counterLedger, item.Amount,
                        partyIsDebit: item.PartyIsDebit,
                        referenceNumber: item.ReferenceNumber,
                        narration: effectiveNarration);
                    createdCount++;
                    TrackDate(item.Date);
                }

                break;
            }

            case DirectVoucherActionKind.CashOrPaymentReceipt:
            {
                createdNewCounterLedger |= EnsureCounterMasterExists(
                    clientId, fy, counterLedger, request.CounterIsDebit, request.ActionKind, request.Bucket, explicitNewParentGroup);

                var existingCashKeys = BuildExistingCashDupKeys(clientId, fy, partyLedger);
                var items = BuildActionItems(request);
                var beingPolicy = VoucherBeingPolicyRuntime.Current;
                var explicitCashType = request.VoucherType.Trim().Equals("Payment", StringComparison.OrdinalIgnoreCase)
                    ? "Payment"
                    : request.VoucherType.Trim().Equals("Receipt", StringComparison.OrdinalIgnoreCase)
                        ? "Receipt"
                        : string.Empty;
                var isBatch = request.PropagateToRelatedEntries && !request.ConsolidateBatch && request.TargetLines.Count > 1;

                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Amount <= MinAmountTolerance) continue;

                    var partyIsDebit = !isBatch && explicitCashType.Length > 0
                        ? explicitCashType.Equals("Payment", StringComparison.OrdinalIgnoreCase)
                        : item.PartyIsDebit;
                    var vType = partyIsDebit ? "Payment" : "Receipt";
                    effectiveVoucherTypeLabel = vType;

                    var effectiveNarration = beingPolicy.CashEntry
                        ? beingPolicy.FormatNarration(item.Narration, "Cash Entry")
                        : beingPolicy.FormatNarration(item.Narration, vType);

                    var dupKey = BuildCashDupKey(item.Date, item.ReferenceNumber, partyLedger, partyIsDebit, item.Amount, effectiveNarration);
                    if (!existingCashKeys.Add(dupKey))
                        continue;

                    var roundedAmt = Math.Round(item.Amount, 2, MidpointRounding.AwayFromZero);
                    bankingRepository.SaveCashEntry(new CashEntryRecord
                    {
                        ClientId = clientId,
                        FinancialYear = fy,
                        EntryDate = item.Date.Date,
                        EntryLedger = partyLedger,
                        CommonLedger = counterLedger,
                        MappedMasterLedger = partyLedger,
                        Debit = partyIsDebit ? roundedAmt : 0m,
                        Credit = partyIsDebit ? 0m : roundedAmt,
                        VoucherType = vType,
                        Narration = effectiveNarration,
                        ReferenceNumber = item.ReferenceNumber.Trim(),
                        Status = "Ready",
                        WorkflowStatus = "Ready",
                        CreatedBy = Environment.UserName,
                        IsUserEdited = true,
                        UpdatedUtc = DateTime.UtcNow
                    });
                    createdCount++;
                    TrackDate(item.Date);
                }

                break;
            }

            case DirectVoucherActionKind.PurchaseOrDebitNote:
            {
                createdNewCounterLedger |= EnsureCounterMasterExists(
                    clientId, fy, counterLedger, request.CounterIsDebit, request.ActionKind, request.Bucket, explicitNewParentGroup);

                var existingPurchaseKeys = BuildExistingPurchaseDupKeys(clientId, fy, partyLedger);
                var items = BuildActionItems(request);
                var purchaseRecords = new List<PurchaseImportRecord>();
                var purchaseRowCount = 0;
                var debitNoteRowCount = 0;

                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Amount <= MinAmountTolerance) continue;

                    // Align Destination/DocumentType with Dr/Cr polarity so LedgerTotalService signs never invert:
                    // Party Dr (Counter Cr) => Debit Note; Party Cr (Counter Dr) => Purchase
                    var isNote = item.PartyIsDebit;
                    var destination = isNote ? PurchaseTreatmentPolicy.DebitNoteDestination : "Purchase";
                    var docType = isNote ? "Note" : "Invoice";
                    effectiveVoucherTypeLabel = isNote ? "Debit Note" : "Purchase";
                    var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(
                        item.Narration,
                        effectiveVoucherTypeLabel);
                    var docNumber = string.IsNullOrWhiteSpace(item.ReferenceNumber)
                        ? $"LV-{item.Date:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}"
                        : item.ReferenceNumber.Trim();
                    var roundedAmt = Math.Round(item.Amount, 2, MidpointRounding.AwayFromZero);

                    var dupKey = BuildInvoiceDupKey(item.Date, docNumber, partyLedger, destination, roundedAmt);
                    if (!existingPurchaseKeys.Add(dupKey))
                        continue;

                    purchaseRecords.Add(new PurchaseImportRecord
                    {
                        SupplierName = partyLedger,
                        SupplierGstin = request.PartyGstin ?? string.Empty,
                        DocumentType = docType,
                        DocumentNumber = docNumber,
                        DocumentDate = item.Date.Date,
                        GstDate = item.Date.Date,
                        DocumentValue = roundedAmt,
                        TaxableValue = roundedAmt,
                        PurchaseLedger = counterLedger,
                        ImportMode = "Manual Import",
                        Destination = destination,
                        ReconciliationStatus = "Manual Entry",
                        GstApplicability = PurchaseTreatmentPolicy.NotShownInTwoB,
                        DifferenceDetails = effectiveNarration,
                        IsUserEdited = true
                    });

                    if (isNote) debitNoteRowCount++;
                    else purchaseRowCount++;
                    TrackDate(item.Date);
                }

                if (purchaseRecords.Count > 0)
                {
                    createdCount = purchaseRepository.SaveManualImport(clientId, fy, new PurchaseManualImportResult
                    {
                        Records = purchaseRecords,
                        Issues = [],
                        PurchaseRows = purchaseRowCount,
                        DebitNoteRows = debitNoteRowCount
                    }, replaceExisting: false);
                }

                break;
            }

            case DirectVoucherActionKind.SalesOrCreditNote:
            {
                createdNewCounterLedger |= EnsureCounterMasterExists(
                    clientId, fy, counterLedger, request.CounterIsDebit, request.ActionKind, request.Bucket, explicitNewParentGroup);

                var existingSalesKeys = BuildExistingSalesDupKeys(clientId, fy, partyLedger);
                var items = BuildActionItems(request);
                var salesRecords = new List<SalesImportRecord>();
                var salesRowCount = 0;
                var creditNoteRowCount = 0;

                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Amount <= MinAmountTolerance) continue;

                    // Align Destination/DocumentType with Dr/Cr polarity so LedgerTotalService signs never invert:
                    // Party Dr (Counter Cr) => Sales; Party Cr (Counter Dr) => Credit Note
                    var isNote = !item.PartyIsDebit;
                    var destination = isNote ? "Credit Note" : "Sales";
                    var docType = isNote ? "Note" : "Invoice";
                    effectiveVoucherTypeLabel = isNote ? "Credit Note" : "Sales";
                    var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(
                        item.Narration,
                        effectiveVoucherTypeLabel);
                    var docNumber = string.IsNullOrWhiteSpace(item.ReferenceNumber)
                        ? $"LV-{item.Date:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}"
                        : item.ReferenceNumber.Trim();
                    var roundedAmt = Math.Round(item.Amount, 2, MidpointRounding.AwayFromZero);

                    var dupKey = BuildInvoiceDupKey(item.Date, docNumber, partyLedger, destination, roundedAmt);
                    if (!existingSalesKeys.Add(dupKey))
                        continue;

                    salesRecords.Add(new SalesImportRecord
                    {
                        CustomerName = partyLedger,
                        CustomerGstin = request.PartyGstin ?? string.Empty,
                        DocumentType = docType,
                        DocumentNumber = docNumber,
                        DocumentDate = item.Date.Date,
                        GstDate = item.Date.Date,
                        DocumentValue = roundedAmt,
                        TaxableValue = roundedAmt,
                        SalesLedger = counterLedger,
                        ImportMode = "Manual Import",
                        Destination = destination,
                        Narration = effectiveNarration,
                        SourceOrigin = "Ledger Verification",
                        IsUserEdited = true
                    });

                    if (isNote) creditNoteRowCount++;
                    else salesRowCount++;
                    TrackDate(item.Date);
                }

                if (salesRecords.Count > 0)
                {
                    createdCount = salesRepository.SaveManualImport(clientId, fy, new SalesManualImportResult
                    {
                        Records = salesRecords,
                        Issues = [],
                        SalesRows = salesRowCount,
                        CreditNoteRows = creditNoteRowCount
                    }, replaceExisting: false);
                }

                break;
            }

            default:
                return new DirectVoucherExecutionResult
                {
                    Success = false,
                    Message = $"Unsupported voucher action mode '{request.ActionKind}'."
                };
        }

        var totalRemapped = remappedBankOnly + remappedCashOnly + remappedJournalOnly;
        if (createdCount == 0 && totalRemapped == 0)
        {
            return new DirectVoucherExecutionResult
            {
                Success = false,
                CreatedVoucherCount = 0,
                RemappedBankCount = 0,
                ExportedOrQueuedToTallyCount = 0,
                Message = "No new vouchers were created or re-mapped (all selected entries already exist or are matched in AAH)."
            };
        }

        // Persist Self-Learning Narration Rule ONLY for real voucher creation with non-empty vendor key,
        // non-degenerate cluster key, and non-cross-side-override entries!
        var normalizedClusterKey = (request.NormalizedClusterKey ?? string.Empty).Trim();
        var vendorRuleKey = (request.VendorGstinOrKey ?? string.Empty).Trim();
        if (request.LearnNarrationRule &&
            isVoucherCreation &&
            !request.CrossSideConfirmed &&
            vendorRuleKey.Length > 0 &&
            normalizedClusterKey.Length > 0 &&
            !normalizedClusterKey.Equals("EMPTY", StringComparison.OrdinalIgnoreCase) &&
            !normalizedClusterKey.EndsWith("|EMPTY", StringComparison.OrdinalIgnoreCase) &&
            counterLedger.Length > 0)
        {
            try
            {
                verificationRepository.SaveNarrationRule(new PartyStatementNarrationRule
                {
                    VendorGstinOrKey = vendorRuleKey,
                    NormalizedPattern = normalizedClusterKey,
                    SampleRemarks = !string.IsNullOrWhiteSpace(request.SampleRemarks) ? request.SampleRemarks : request.Narration,
                    StatementVoucherType = request.TargetLines.FirstOrDefault()?.StatementLine?.StatementType ?? string.Empty,
                    Bucket = request.Bucket,
                    ActionKind = request.ActionKind,
                    TargetLedger = counterLedger,
                    IsUserConfirmed = true,
                    HitCount = Math.Max(1, request.TargetLines.Count),
                    UpdatedUtc = DateTime.UtcNow
                });
            }
            catch
            {
                // Best-effort rule learning
            }
        }

        ledgerTotalService.Invalidate(clientId, fy);

        var deferToBackground = request.QueueOrExportToTally && request.DeferTallySyncToCaller && syncNewVouchersToTallyAsync is not null;
        if (request.QueueOrExportToTally && !deferToBackground && syncNewVouchersToTallyAsync is not null)
        {
            syncedCount = await SyncSavedActionToTallyAsync(
                clientId,
                fy,
                request.ActionKind,
                minDate,
                maxDate,
                remappedBankOnly > 0,
                bankMinDate,
                bankMaxDate,
                remappedCashOnly > 0,
                cashMinDate,
                cashMaxDate,
                cancellationToken).ConfigureAwait(false);
        }

        string message;
        if (totalRemapped > 0)
        {
            var remapParts = new List<string>(3);
            if (remappedBankOnly > 0) remapParts.Add($"{remappedBankOnly} bank row(s)");
            if (remappedCashOnly > 0) remapParts.Add($"{remappedCashOnly} cash entry(ies)");
            if (remappedJournalOnly > 0) remapParts.Add($"{remappedJournalOnly} journal voucher(s)");
            var remapBase = $"Re-mapped {string.Join(" and ", remapParts)} to '{partyLedger}'.";

            message = deferToBackground
                ? $"{remapBase} (Saved in AAH; syncing to Tally in background…)"
                : syncedCount > 0
                    ? $"{remapBase} Synced {syncedCount} item(s) to Tally."
                    : request.QueueOrExportToTally
                        ? $"{remapBase} (Saved in AAH; Tally offline/not synced — queued for export)"
                        : remapBase;
        }
        else
        {
            var createdBase = $"Created {createdCount} {effectiveVoucherTypeLabel} voucher(s) cleanly";
            if (createdNewCounterLedger)
                createdBase += $" + new ledger '{counterLedger}'";
            message = deferToBackground
                ? $"{createdBase}. (Saved in AAH; syncing to Tally in background…)"
                : syncedCount > 0
                    ? $"{createdBase} and synced {syncedCount} item(s) to Tally."
                    : request.QueueOrExportToTally
                        ? $"{createdBase}. (Saved in AAH; Tally offline/not synced — queued for export)"
                        : $"{createdBase}.";
        }

        return new DirectVoucherExecutionResult
        {
            Success = true,
            CreatedVoucherCount = createdCount,
            RemappedBankCount = totalRemapped,
            ExportedOrQueuedToTallyCount = syncedCount,
            CreatedNewCounterLedger = createdNewCounterLedger,
            TallySyncDeferredToBackground = deferToBackground,
            SyncMinDate = minDate,
            SyncMaxDate = maxDate,
            BankSyncMinDate = bankMinDate,
            BankSyncMaxDate = bankMaxDate,
            CashSyncMinDate = cashMinDate,
            CashSyncMaxDate = cashMaxDate,
            RemappedBankOnlyCount = remappedBankOnly,
            RemappedCashOnlyCount = remappedCashOnly,
            Message = message
        };
    }

    public async Task<int> SyncSavedActionToTallyAsync(
        long clientId,
        string financialYear,
        DirectVoucherActionKind actionKind,
        DateTime? minDate,
        DateTime? maxDate,
        bool includeBankRemap,
        DateTime? bankMinDate,
        DateTime? bankMaxDate,
        bool includeCashRemap,
        DateTime? cashMinDate,
        DateTime? cashMaxDate,
        CancellationToken cancellationToken = default)
    {
        if (syncNewVouchersToTallyAsync is null)
            return 0;

        var syncedCount = 0;
        try
        {
            if (actionKind == DirectVoucherActionKind.BankLedgerRemap)
            {
                if (includeBankRemap)
                    syncedCount += await syncNewVouchersToTallyAsync(clientId, financialYear, DirectVoucherActionKind.BankLedgerRemap, bankMinDate, bankMaxDate, cancellationToken).ConfigureAwait(false);
                if (includeCashRemap)
                    syncedCount += await syncNewVouchersToTallyAsync(clientId, financialYear, DirectVoucherActionKind.CashOrPaymentReceipt, cashMinDate, cashMaxDate, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                syncedCount = await syncNewVouchersToTallyAsync(clientId, financialYear, actionKind, minDate, maxDate, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            return 0;
        }

        return syncedCount;
    }

    public async Task<DirectVoucherExecutionResult> AlterVoucherAsync(
        VoucherAlterRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ClientId <= 0 || string.IsNullOrWhiteSpace(request.FinancialYear))
            throw new InvalidOperationException("Select a valid Client and Financial Year first.");

        var clientId = request.ClientId;
        var fy = request.FinancialYear.Trim();
        var module = (request.SourceModule ?? string.Empty).Trim();

        if (module.Equals("Journal", StringComparison.OrdinalIgnoreCase))
        {
            var vouchers = journalRepository.GetVouchers(clientId, fy) ?? [];
            var voucher = vouchers.FirstOrDefault(v => v.PersistentId == request.PersistentRecordId);
            if (voucher is null)
                return new DirectVoucherExecutionResult { Success = false, Message = "Journal voucher was not found in AAH." };

            var validLines = (request.Lines ?? [])
                .Where(l => !string.IsNullOrWhiteSpace(l.LedgerName) && Math.Abs(l.Amount) > MinAmountTolerance)
                .ToList();
            if (validLines.Count < 2)
                return new DirectVoucherExecutionResult { Success = false, Message = "Journal voucher must have at least 2 valid lines." };

            var totalDr = Math.Round(validLines.Sum(l => l.DebitAmount), 2, MidpointRounding.AwayFromZero);
            var totalCr = Math.Round(validLines.Sum(l => l.CreditAmount), 2, MidpointRounding.AwayFromZero);
            if (totalDr <= MinAmountTolerance || Math.Abs(totalDr - totalCr) > 0.01m)
                return new DirectVoucherExecutionResult { Success = false, Message = $"Journal voucher is unbalanced (Dr ₹{totalDr:N2} vs Cr ₹{totalCr:N2})." };

            var date = request.VoucherDate != default ? request.VoucherDate.Date : voucher.VoucherDate.Date;
            voucher.VoucherDate = date;
            voucher.PeriodKey = date.ToString("yyyyMM", CultureInfo.InvariantCulture);
            voucher.PeriodLabel = date.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
            voucher.ReferenceNumber = (request.ReferenceNumber ?? string.Empty).Trim();
            voucher.Narration = (request.Narration ?? string.Empty).Trim();
            voucher.IsUserEdited = true;
            voucher.UpdatedUtc = DateTime.UtcNow;
            var lineNo = 1;
            voucher.Lines = validLines.Select(l => new JournalLine
            {
                LineNumber = lineNo++,
                LedgerName = l.LedgerName.Trim(),
                Amount = Math.Round(Math.Abs(l.Amount), 2, MidpointRounding.AwayFromZero),
                DrCr = l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr",
                LineRole = string.IsNullOrWhiteSpace(l.LineRole) ? "Adjustment" : l.LineRole.Trim()
            }).ToList();

            journalRepository.SaveVoucher(voucher);
            ledgerTotalService.Invalidate(clientId, fy);
            return new DirectVoucherExecutionResult
            {
                Success = true,
                CreatedVoucherCount = 1,
                Message = $"Updated Journal voucher {voucher.VoucherNumber} cleanly."
            };
        }

        if (module.Equals("Cash", StringComparison.OrdinalIgnoreCase))
        {
            var entries = bankingRepository.GetCashEntries(clientId, fy) ?? [];
            var entry = entries.FirstOrDefault(c => c.Id == request.PersistentRecordId);
            if (entry is null)
                return new DirectVoucherExecutionResult { Success = false, Message = "Cash entry was not found in AAH." };

            var amt = Math.Round(Math.Abs(request.Amount), 2, MidpointRounding.AwayFromZero);
            if (amt <= MinAmountTolerance)
                return new DirectVoucherExecutionResult { Success = false, Message = "Cash entry amount must be greater than zero." };

            var partyName = !string.IsNullOrWhiteSpace(request.NewMappedLedger)
                ? request.NewMappedLedger.Trim()
                : (!string.IsNullOrWhiteSpace(request.PartyLedgerName) ? request.PartyLedgerName.Trim() : entry.EntryLedger);
            var commonName = !string.IsNullOrWhiteSpace(request.CommonLedger) ? request.CommonLedger.Trim() : entry.CommonLedger;
            var vType = !string.IsNullOrWhiteSpace(request.VoucherType)
                ? request.VoucherType.Trim()
                : (request.IsPartyDebit ? "Payment" : "Receipt");

            entry.EntryDate = request.VoucherDate != default ? request.VoucherDate.Date : entry.EntryDate;
            entry.EntryLedger = partyName;
            entry.MappedMasterLedger = partyName;
            entry.CommonLedger = commonName;
            entry.VoucherType = vType;
            entry.Debit = request.IsPartyDebit ? amt : 0m;
            entry.Credit = request.IsPartyDebit ? 0m : amt;
            entry.ReferenceNumber = (request.ReferenceNumber ?? string.Empty).Trim();
            entry.Narration = (request.Narration ?? string.Empty).Trim();
            entry.IsUserEdited = true;
            entry.UpdatedUtc = DateTime.UtcNow;

            bankingRepository.SaveCashEntry(entry);
            ledgerTotalService.Invalidate(clientId, fy);
            return new DirectVoucherExecutionResult
            {
                Success = true,
                CreatedVoucherCount = 1,
                Message = $"Updated Cash {vType} entry cleanly."
            };
        }

        if (module.Equals("Banking", StringComparison.OrdinalIgnoreCase))
        {
            var txs = bankingRepository.GetTransactions(clientId, fy, includeArchived: false) ?? [];
            var tx = txs.FirstOrDefault(t => t.Id == request.PersistentRecordId);
            if (tx is null)
                return new DirectVoucherExecutionResult { Success = false, Message = "Bank transaction was not found in AAH." };

            var newLedger = (request.NewMappedLedger ?? string.Empty).Trim();
            var remapped = 0;
            if (newLedger.Length > 0 && !TallyMasterIdentity.Key(newLedger).Equals(TallyMasterIdentity.Key(tx.LedgerName), StringComparison.OrdinalIgnoreCase))
            {
                var masterGroup = bookSource.GetMasterLedgerCatalog(clientId, fy)
                    .FirstOrDefault(m => TallyMasterIdentity.Key(m.Name).Equals(TallyMasterIdentity.Key(newLedger), StringComparison.OrdinalIgnoreCase))?.ParentGroup
                    ?? "Sundry Creditors";
                var accounts = (bankingRepository.GetAccounts(clientId, fy) ?? []).GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
                var bankFilter = accounts.TryGetValue(tx.BankAccountId, out var acc) ? acc.AuthorityName : (tx.BankAccountName ?? "All Banks");
                var vType = string.IsNullOrWhiteSpace(tx.Mode) ? (tx.Debit > 0m ? "Payment" : "Receipt") : tx.Mode.Trim();
                var summary = ExcelLedgerMappingParser.GetSummaryName(tx.Narration ?? string.Empty, vType);
                var pattern = ExcelLedgerMappingParser.BuildNormalizedSummary(tx.Narration ?? string.Empty, vType);
                if (string.IsNullOrWhiteSpace(summary)) summary = $"LV-ALTER-{tx.Id}";
                if (string.IsNullOrWhiteSpace(pattern)) pattern = summary;
                var isPayment = vType.Equals("Payment", StringComparison.OrdinalIgnoreCase) || tx.Debit > 0m;

                remapped = bankingRepository.ApplyLedgerMapping(clientId, fy, new BankLedgerMapping
                {
                    ClientId = clientId,
                    FinancialYear = fy,
                    BankFilter = bankFilter,
                    VoucherType = vType,
                    SummaryName = summary,
                    NarrationPattern = pattern,
                    SourceLedgerName = (tx.LedgerName ?? string.Empty).Trim(),
                    LedgerName = newLedger,
                    MasterGroup = masterGroup,
                    MatchCount = 1,
                    PaymentMatchCount = isPayment ? 1 : 0,
                    ReceiptMatchCount = isPayment ? 0 : 1,
                    Status = "Mapped",
                    TransactionIds = [tx.Id]
                });
                tx.LedgerName = newLedger;
            }

            var newRef = (request.ReferenceNumber ?? string.Empty).Trim();
            var newNarr = (request.Narration ?? string.Empty).Trim();
            if (!string.Equals(tx.ReferenceNumber ?? string.Empty, newRef, StringComparison.Ordinal) ||
                !string.Equals(tx.Narration ?? string.Empty, newNarr, StringComparison.Ordinal))
            {
                tx.ReferenceNumber = newRef;
                tx.Narration = newNarr;
                bankingRepository.SaveTransaction(tx);
            }

            ledgerTotalService.Invalidate(clientId, fy);
            return new DirectVoucherExecutionResult
            {
                Success = true,
                RemappedBankCount = Math.Max(remapped, 1),
                Message = newLedger.Length > 0
                    ? $"Updated Banking entry → mapped to '{newLedger}'."
                    : "Updated Banking entry details."
            };
        }

        await Task.CompletedTask;
        return new DirectVoucherExecutionResult
        {
            Success = false,
            Message = $"Inline alter is not supported for '{module}' — use 'Open in Module' to edit it there."
        };
    }

    public Task<DirectVoucherExecutionResult> DeleteVoucherAsync(
        VoucherDeleteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ClientId <= 0 || string.IsNullOrWhiteSpace(request.FinancialYear) || request.PersistentRecordId <= 0)
        {
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = false,
                Message = "Cannot delete: missing voucher record identifier."
            });
        }

        var clientId = request.ClientId;
        var fy = request.FinancialYear.Trim();
        var module = (request.SourceModule ?? string.Empty).Trim();

        if (module.Equals("Journal", StringComparison.OrdinalIgnoreCase))
        {
            journalRepository.DeleteVoucher(request.PersistentRecordId);
            queueDeletedAahVoucherInTally?.Invoke(clientId, fy, "Manual Journal", request.PersistentRecordId, request.VoucherNumber ?? string.Empty);
            ledgerTotalService.Invalidate(clientId, fy);
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = true,
                Message = $"Deleted Journal voucher {(string.IsNullOrWhiteSpace(request.VoucherNumber) ? $"#{request.PersistentRecordId}" : request.VoucherNumber)} from AAH."
            });
        }

        if (module.Equals("Cash", StringComparison.OrdinalIgnoreCase))
        {
            bankingRepository.DeleteCashEntry(request.PersistentRecordId);
            queueDeletedAahVoucherInTally?.Invoke(clientId, fy, "Cash Entry", request.PersistentRecordId, request.VoucherNumber ?? string.Empty);
            ledgerTotalService.Invalidate(clientId, fy);
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = true,
                Message = $"Deleted Cash entry {(string.IsNullOrWhiteSpace(request.VoucherNumber) ? $"#{request.PersistentRecordId}" : request.VoucherNumber)} from AAH."
            });
        }

        if (module.Equals("Purchase", StringComparison.OrdinalIgnoreCase))
        {
            var deleted = purchaseRepository.DeleteRecords(clientId, fy, [request.PersistentRecordId]);
            ledgerTotalService.Invalidate(clientId, fy);
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = deleted > 0,
                Message = deleted > 0
                    ? $"Deleted Purchase record {(string.IsNullOrWhiteSpace(request.VoucherNumber) ? $"#{request.PersistentRecordId}" : request.VoucherNumber)} from AAH."
                    : "Purchase record was not found."
            });
        }

        return Task.FromResult(new DirectVoucherExecutionResult
        {
            Success = false,
            Message = $"Delete from Ledger Verification is not enabled for '{module}'; open the source module to manage it."
        });
    }

    public Task<DirectVoucherExecutionResult> ImportTallyVoucherToAahAsync(
        long clientId,
        string financialYear,
        string partyLedgerName,
        string tallyMasterId,
        bool confirmCrossSide = false,
        CancellationToken cancellationToken = default)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(tallyMasterId))
        {
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = false,
                Message = "Select a valid Tally voucher (MasterID) to import."
            });
        }

        var fy = financialYear.Trim();
        var cleanMasterId = tallyMasterId.Trim();
        var detail = bookSource.LoadTallyVoucherDetail(clientId, fy, cleanMasterId);
        if (detail is null || detail.Lines.Count < 2)
        {
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = false,
                Message = $"Could not load full Tally XML lines for MasterID {cleanMasterId}."
            });
        }

        if (Math.Abs(detail.TotalDebit - detail.TotalCredit) > 0.05m)
        {
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = false,
                Message = $"Tally XML voucher MasterID {cleanMasterId} is unbalanced (Dr ₹{detail.TotalDebit:N2} vs Cr ₹{detail.TotalCredit:N2})."
            });
        }

        var targetVoucherNo = $"LV-TALLY-{cleanMasterId}";
        var existing = (journalRepository.GetVouchers(clientId, fy) ?? [])
            .Any(v => v.VoucherNumber.Equals(targetVoucherNo, StringComparison.OrdinalIgnoreCase));
        if (existing)
        {
            return Task.FromResult(new DirectVoucherExecutionResult
            {
                Success = false,
                Message = $"Tally voucher MasterID {cleanMasterId} has already been imported into AAH ({targetVoucherNo})."
            });
        }

        var createdNewMaster = false;
        foreach (var line in detail.Lines)
        {
            createdNewMaster |= EnsureCounterMasterExists(
                clientId,
                fy,
                line.LedgerName,
                line.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase),
                DirectVoucherActionKind.JournalVoucher,
                DiscrepancyBucketKind.TallyAahSyncDrift,
                string.IsNullOrWhiteSpace(line.ParentGroup) ? null : line.ParentGroup);
        }

        var vDate = detail.Date != default ? detail.Date.Date : DateTime.Today;
        var refNo = !string.IsNullOrWhiteSpace(detail.ReferenceNumber) ? detail.ReferenceNumber.Trim() : detail.VoucherNumber.Trim();
        var rawNarr = !string.IsNullOrWhiteSpace(detail.Narration)
            ? detail.Narration.Trim()
            : $"Mirrored from Tally {detail.VoucherType} #{detail.VoucherNumber} (MasterID {cleanMasterId})";
        var effectiveNarr = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(rawNarr, "Journal");
        var partyKey = TallyMasterIdentity.Key(partyLedgerName ?? string.Empty);

        var lineNo = 1;
        var voucher = new JournalVoucher
        {
            ClientId = clientId,
            FinancialYear = fy,
            PeriodKey = vDate.ToString("yyyyMM", CultureInfo.InvariantCulture),
            PeriodLabel = vDate.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            VoucherDate = vDate,
            VoucherNumber = targetVoucherNo,
            VoucherType = "Journal",
            ReferenceNumber = refNo,
            Narration = effectiveNarr,
            GenerationMode = "Manual",
            WorkflowStatus = "Ready",
            CreatedBy = Environment.UserName,
            IsUserEdited = true,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
            Lines = detail.Lines.Select(l => new JournalLine
            {
                LineNumber = lineNo++,
                LedgerName = l.LedgerName.Trim(),
                Amount = Math.Round(Math.Abs(l.Amount), 2, MidpointRounding.AwayFromZero),
                DrCr = l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr",
                LineRole = partyKey.Length > 0 && TallyMasterIdentity.Key(l.LedgerName).Equals(partyKey, StringComparison.OrdinalIgnoreCase)
                    ? "Party"
                    : "Adjustment"
            }).ToList()
        };

        journalRepository.SaveVoucher(voucher);
        ledgerTotalService.Invalidate(clientId, fy);
        return Task.FromResult(new DirectVoucherExecutionResult
        {
            Success = true,
            CreatedVoucherCount = 1,
            CreatedNewCounterLedger = createdNewMaster,
            Message = $"Imported Tally {detail.VoucherType} #{detail.VoucherNumber} (MasterID {cleanMasterId}) into AAH as {targetVoucherNo}."
        });
    }

    private async Task<DirectVoucherExecutionResult> ExecuteSyncToTallyAsync(
        long clientId,
        string fy,
        DirectVoucherDraftRequest request,
        CancellationToken cancellationToken)
    {
        var syncedCount = 0;
        var errorDetails = new List<string>();

        async Task RunOneSyncAsync(DirectVoucherActionKind kind, DateTime? minDt, DateTime? maxDt)
        {
            try
            {
                if (syncDetailedToTallyAsync is not null)
                {
                    var (count, err) = await syncDetailedToTallyAsync(clientId, fy, kind, minDt, maxDt, cancellationToken).ConfigureAwait(false);
                    syncedCount += count;
                    if (count == 0 && !string.IsNullOrWhiteSpace(err))
                        errorDetails.Add(err.Trim());
                }
                else if (syncNewVouchersToTallyAsync is not null)
                {
                    syncedCount += await syncNewVouchersToTallyAsync(clientId, fy, kind, minDt, maxDt, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorDetails.Add(ex.Message);
            }
        }

        if (syncDetailedToTallyAsync is not null || syncNewVouchersToTallyAsync is not null)
        {
            var aahEntries = request.TargetLines
                .SelectMany(l => l.AahEntries ?? [])
                .ToArray();

            if (aahEntries.Length > 0)
            {
                var groups = aahEntries
                    .GroupBy(InferSyncActionKind)
                    .ToArray();
                foreach (var grp in groups)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dates = grp.Select(e => e.Date).Where(d => d != default).Select(d => d.Date).ToArray();
                    DateTime? grpMin = dates.Length > 0 ? dates.Min() : (request.VoucherDate != default ? request.VoucherDate.Date : null);
                    DateTime? grpMax = dates.Length > 0 ? dates.Max() : (request.VoucherDate != default ? request.VoucherDate.Date : null);
                    await RunOneSyncAsync(grp.Key, grpMin, grpMax).ConfigureAwait(false);
                }
            }
            else
            {
                var fallbackKind = InferSyncActionKindFromVoucherType(request.VoucherType);
                DateTime? fallbackDate = request.VoucherDate != default ? request.VoucherDate.Date : null;
                await RunOneSyncAsync(fallbackKind, fallbackDate, fallbackDate).ConfigureAwait(false);
            }
        }

        var distinctErrors = errorDetails.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var message = syncedCount > 0
            ? $"Synced {syncedCount} voucher(s) to Tally."
            : distinctErrors.Length > 0
                ? $"Tally sync did not export any voucher: {string.Join(" | ", distinctErrors)}"
                : "Tally is offline or linked company is not open — voucher remains queued in AAH.";

        return new DirectVoucherExecutionResult
        {
            Success = syncedCount > 0,
            CreatedVoucherCount = 0,
            RemappedBankCount = 0,
            ExportedOrQueuedToTallyCount = syncedCount,
            Message = message
        };
    }

    private static DirectVoucherActionKind InferSyncActionKind(PartyLedgerBookEntry entry)
    {
        var mod = (entry.SourceModule ?? string.Empty).Trim().ToUpperInvariant();
        if (mod.StartsWith("JOURNAL", StringComparison.Ordinal)) return DirectVoucherActionKind.JournalVoucher;
        if (mod.StartsWith("CASH", StringComparison.Ordinal)) return DirectVoucherActionKind.CashOrPaymentReceipt;
        if (mod.StartsWith("BANK", StringComparison.Ordinal)) return DirectVoucherActionKind.BankLedgerRemap;
        if (mod.StartsWith("PURCHASE", StringComparison.Ordinal)) return DirectVoucherActionKind.PurchaseOrDebitNote;
        if (mod.StartsWith("SALES", StringComparison.Ordinal)) return DirectVoucherActionKind.SalesOrCreditNote;
        return InferSyncActionKindFromVoucherType(entry.VoucherType);
    }

    private static DirectVoucherActionKind InferSyncActionKindFromVoucherType(string? voucherType)
    {
        var vt = (voucherType ?? string.Empty).Trim().ToUpperInvariant();
        if (vt.Contains("PURCHASE") || vt.Contains("DEBIT NOTE") || vt == "DEBITNOTE" || vt == "RCM")
            return DirectVoucherActionKind.PurchaseOrDebitNote;
        if (vt.Contains("SALES") || vt.Contains("SALE") || vt.Contains("CREDIT NOTE") || vt == "CREDITNOTE")
            return DirectVoucherActionKind.SalesOrCreditNote;
        if (vt.Contains("PAYMENT") || vt.Contains("RECEIPT") || vt.Contains("CASH"))
            return DirectVoucherActionKind.CashOrPaymentReceipt;
        return DirectVoucherActionKind.JournalVoucher;
    }

    private static List<BatchVoucherItem> BuildActionItems(DirectVoucherDraftRequest request)
    {
        if (request.PropagateToRelatedEntries && !request.ConsolidateBatch && request.TargetLines.Count > 1)
            return ExtractEligibleBatchItems(request);

        return
        [
            new BatchVoucherItem(
                request.VoucherDate != default ? request.VoucherDate.Date : DateTime.Today,
                Math.Abs(request.Amount),
                PartyIsDebit: !request.CounterIsDebit,
                (request.ReferenceNumber ?? string.Empty).Trim(),
                request.Narration ?? string.Empty)
        ];
    }

    private static List<BatchVoucherItem> ExtractEligibleBatchItems(DirectVoucherDraftRequest request)
    {
        var list = new List<BatchVoucherItem>();
        foreach (var target in request.TargetLines)
        {
            if (target.AahEntries.Count > 0 ||
                target.IsResolved ||
                target.Status is LedgerMatchStatus.Matched3Way
                    or LedgerMatchStatus.MatchedRounding
                    or LedgerMatchStatus.MissingInTally
                    or LedgerMatchStatus.ContraLoop)
            {
                continue;
            }

            if (target.StatementLine is not null)
            {
                var line = target.StatementLine;
                var amt = Math.Abs(line.BookDebit > 0m ? line.BookDebit : line.BookCredit);
                if (amt <= MinAmountTolerance) continue;
                var date = line.Date != default ? line.Date.Date : (target.Date != default ? target.Date.Date : request.VoucherDate.Date);
                var rawNarr = !string.IsNullOrWhiteSpace(target.OriginalNarration)
                    ? target.OriginalNarration
                    : !string.IsNullOrWhiteSpace(line.Particulars)
                        ? line.Particulars
                        : request.Narration;
                list.Add(new BatchVoucherItem(date, amt, line.BookDebit > 0m, line.BestDocumentKey, rawNarr));
            }
            else if (target.TallyEntries.Count > 0)
            {
                var firstTally = target.TallyEntries[0];
                var net = target.TallyDebitTotal - target.TallyCreditTotal;
                var amt = Math.Abs(net);
                if (amt <= MinAmountTolerance) continue;
                var date = firstTally.Date != default ? firstTally.Date.Date : (target.Date != default ? target.Date.Date : request.VoucherDate.Date);
                var refNo = !string.IsNullOrWhiteSpace(firstTally.ReferenceNumber)
                    ? firstTally.ReferenceNumber.Trim()
                    : !string.IsNullOrWhiteSpace(firstTally.VoucherNumber)
                        ? firstTally.VoucherNumber.Trim()
                        : firstTally.DocumentKey;
                var rawNarr = !string.IsNullOrWhiteSpace(target.OriginalNarration)
                    ? target.OriginalNarration
                    : !string.IsNullOrWhiteSpace(firstTally.Narration)
                        ? firstTally.Narration
                        : request.Narration;
                list.Add(new BatchVoucherItem(date, amt, net > 0m, refNo, rawNarr));
            }
        }
        return list;
    }

    private HashSet<string> BuildExistingLvJournalDupKeys(long clientId, string fy, string partyLedger)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partyKey = TallyMasterIdentity.Key(partyLedger);
        var existing = journalRepository.GetVouchers(clientId, fy) ?? [];
        foreach (var v in existing)
        {
            if (!(v.VoucherNumber ?? string.Empty).StartsWith("LV-", StringComparison.OrdinalIgnoreCase))
                continue;
            var partyLine = v.Lines?.FirstOrDefault(l => TallyMasterIdentity.Key(l.LedgerName).Equals(partyKey, StringComparison.OrdinalIgnoreCase));
            if (partyLine is null) continue;
            var counterLine = v.Lines?.FirstOrDefault(l => !TallyMasterIdentity.Key(l.LedgerName).Equals(partyKey, StringComparison.OrdinalIgnoreCase));
            var partyDr = partyLine.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase);
            keys.Add(BuildJournalDupKey(v.VoucherDate, v.ReferenceNumber, partyLedger, counterLine?.LedgerName ?? string.Empty, partyDr, partyLine.Amount, v.Narration));
        }
        return keys;
    }

    private static string BuildJournalDupKey(
        DateTime date,
        string? referenceNumber,
        string partyLedger,
        string counterLedger,
        bool partyIsDebit,
        decimal amount,
        string? narration)
    {
        var refKey = NormalizeRefKey(referenceNumber);
        var partyKey = TallyMasterIdentity.Key(partyLedger);
        var side = partyIsDebit ? "DR" : "CR";
        var amt = Math.Round(Math.Abs(amount), 2, MidpointRounding.AwayFromZero);
        if (refKey.Length > 0)
            return $"{date:yyyyMMdd}|REF:{refKey}|{partyKey}|{side}|{amt:0.00}";
        var counterKey = TallyMasterIdentity.Key(counterLedger);
        var narrKey = (narration ?? string.Empty).Trim().ToUpperInvariant();
        return $"{date:yyyyMMdd}|NARR:{narrKey}|{partyKey}|{counterKey}|{side}|{amt:0.00}";
    }

    private HashSet<string> BuildExistingCashDupKeys(long clientId, string fy, string partyLedger)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partyKey = TallyMasterIdentity.Key(partyLedger);
        var existing = bankingRepository.GetCashEntries(clientId, fy) ?? [];
        foreach (var ce in existing)
        {
            var ledger = !string.IsNullOrWhiteSpace(ce.MappedMasterLedger) ? ce.MappedMasterLedger : ce.EntryLedger;
            if (!TallyMasterIdentity.Key(ledger).Equals(partyKey, StringComparison.OrdinalIgnoreCase))
                continue;
            keys.Add(BuildCashDupKey(ce.EntryDate, ce.ReferenceNumber, partyLedger, ce.Debit > 0m, ce.Amount, ce.Narration));
        }
        return keys;
    }

    private static string BuildCashDupKey(
        DateTime date,
        string? referenceNumber,
        string partyLedger,
        bool partyIsDebit,
        decimal amount,
        string? narration)
    {
        var refKey = NormalizeRefKey(referenceNumber);
        var partyKey = TallyMasterIdentity.Key(partyLedger);
        var side = partyIsDebit ? "DR" : "CR";
        var amt = Math.Round(Math.Abs(amount), 2, MidpointRounding.AwayFromZero);
        if (refKey.Length > 0)
            return $"{date:yyyyMMdd}|REF:{refKey}|{partyKey}|{side}|{amt:0.00}";
        return $"{date:yyyyMMdd}|NARR:{(narration ?? string.Empty).Trim().ToUpperInvariant()}|{partyKey}|{side}|{amt:0.00}";
    }

    private HashSet<string> BuildExistingPurchaseDupKeys(long clientId, string fy, string partyLedger)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partyKey = TallyMasterIdentity.Key(partyLedger);
        var existing = purchaseRepository.GetRecords(clientId, fy) ?? [];
        foreach (var r in existing)
        {
            if (!TallyMasterIdentity.Key(r.SupplierName).Equals(partyKey, StringComparison.OrdinalIgnoreCase))
                continue;
            var dt = r.DocumentDate ?? r.GstDate ?? default;
            keys.Add(BuildInvoiceDupKey(dt, r.DocumentNumber, partyLedger, r.Destination, r.DocumentValue));
        }
        return keys;
    }

    private HashSet<string> BuildExistingSalesDupKeys(long clientId, string fy, string partyLedger)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partyKey = TallyMasterIdentity.Key(partyLedger);
        var existing = salesRepository.GetRecords(clientId, fy) ?? [];
        foreach (var r in existing)
        {
            if (!TallyMasterIdentity.Key(r.CustomerName).Equals(partyKey, StringComparison.OrdinalIgnoreCase))
                continue;
            var dt = r.DocumentDate ?? r.GstDate ?? default;
            keys.Add(BuildInvoiceDupKey(dt, r.DocumentNumber, partyLedger, r.Destination, r.DocumentValue));
        }
        return keys;
    }

    private static string BuildInvoiceDupKey(DateTime date, string? docNumber, string partyLedger, string destination, decimal amount) =>
        $"{date:yyyyMMdd}|{NormalizeRefKey(docNumber)}|{TallyMasterIdentity.Key(partyLedger)}|{(destination ?? string.Empty).Trim().ToUpperInvariant()}|{Math.Round(Math.Abs(amount), 2, MidpointRounding.AwayFromZero):0.00}";

    private static string NormalizeRefKey(string? raw) =>
        new((raw ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool IsPartyGroup(string? parentGroup)
    {
        var g = (parentGroup ?? string.Empty).Trim();
        return g.Contains("Sundry Debtor", StringComparison.OrdinalIgnoreCase) ||
               g.Contains("Sundry Creditor", StringComparison.OrdinalIgnoreCase);
    }

    private static DirectVoucherDraftRequest CloneWithCounterLedger(DirectVoucherDraftRequest src, string counterLedger) =>
        new()
        {
            ClientId = src.ClientId,
            FinancialYear = src.FinancialYear,
            PartyLedgerName = src.PartyLedgerName,
            PartyGstin = src.PartyGstin,
            VendorGstinOrKey = src.VendorGstinOrKey,
            ActionKind = src.ActionKind,
            VoucherType = src.VoucherType,
            VoucherDate = src.VoucherDate,
            CounterLedgerName = counterLedger,
            Amount = src.Amount,
            CounterIsDebit = src.CounterIsDebit,
            ReferenceNumber = src.ReferenceNumber,
            Narration = src.Narration,
            ConsolidateBatch = src.ConsolidateBatch,
            PropagateToRelatedEntries = src.PropagateToRelatedEntries,
            NormalizedClusterKey = src.NormalizedClusterKey,
            SampleRemarks = src.SampleRemarks,
            LearnNarrationRule = src.LearnNarrationRule,
            CrossSideConfirmed = src.CrossSideConfirmed,
            QueueOrExportToTally = src.QueueOrExportToTally,
            DeferTallySyncToCaller = src.DeferTallySyncToCaller,
            CreateCounterLedgerIfMissing = src.CreateCounterLedgerIfMissing,
            NewCounterLedgerParentGroup = src.NewCounterLedgerParentGroup,
            Bucket = src.Bucket,
            BankRemapTarget = src.BankRemapTarget,
            TargetLines = src.TargetLines,
            PreviewLines = []
        };

    private void SaveSingleJournalVoucher(
        long clientId,
        string fy,
        DateTime date,
        string partyLedger,
        string counterLedger,
        decimal amount,
        bool partyIsDebit,
        string referenceNumber,
        string narration)
    {
        var voucher = new JournalVoucher
        {
            ClientId = clientId,
            FinancialYear = fy,
            PeriodKey = date.ToString("yyyyMM", CultureInfo.InvariantCulture),
            PeriodLabel = date.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            VoucherDate = date.Date,
            VoucherNumber = $"LV-{date:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
            VoucherType = "Journal",
            Narration = narration.Trim(),
            ReferenceNumber = referenceNumber.Trim(),
            GenerationMode = "Manual",
            WorkflowStatus = "Ready",
            CreatedBy = Environment.UserName,
            IsUserEdited = true,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
            Lines =
            [
                new JournalLine
                {
                    LineNumber = 1,
                    LedgerName = partyIsDebit ? partyLedger : counterLedger,
                    Amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero),
                    DrCr = "Dr",
                    LineRole = partyIsDebit ? "Party" : "Adjustment"
                },
                new JournalLine
                {
                    LineNumber = 2,
                    LedgerName = partyIsDebit ? counterLedger : partyLedger,
                    Amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero),
                    DrCr = "Cr",
                    LineRole = partyIsDebit ? "Adjustment" : "Party"
                }
            ]
        };
        journalRepository.SaveVoucher(voucher);
    }

    private bool EnsureCounterMasterExists(
        long clientId,
        string fy,
        string ledgerName,
        bool naturalIsDebit,
        DirectVoucherActionKind actionKind,
        DiscrepancyBucketKind bucket,
        string? explicitParentGroup = null)
    {
        var name = (ledgerName ?? string.Empty).Trim();
        if (name.Length == 0) return false;

        var masters = masterRepository.Get(clientId, fy, includeArchived: true);
        var exists = masters.Any(m =>
            m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
            TallyMasterIdentity.Key(m.Name).Equals(TallyMasterIdentity.Key(name), StringComparison.OrdinalIgnoreCase));
        if (exists) return false;

        if (name.Contains(','))
            throw new InvalidOperationException($"Counter ledger '{name}' appears to be a comma-joined list and does not exist in Masters. Select a single valid ledger.");

        var parentGroup = !string.IsNullOrWhiteSpace(explicitParentGroup)
            ? explicitParentGroup.Trim()
            : ResolveNewCounterParentGroup(name, naturalIsDebit, actionKind, bucket);
        masterRepository.Upsert(
            clientId,
            fy,
            [new MasterRecord
            {
                Name = name,
                Parent = parentGroup,
                Type = "Ledger",
                Source = "Ledger Verification Manual",
                IsUserEdited = true
            }],
            markUserEdited: true);
        return true;
    }

    private static string ResolveNewCounterParentGroup(
        string ledgerName,
        bool naturalIsDebit,
        DirectVoucherActionKind actionKind,
        DiscrepancyBucketKind bucket)
    {
        var upper = (ledgerName ?? string.Empty).Trim().ToUpperInvariant();
        if (actionKind == DirectVoucherActionKind.CashOrPaymentReceipt ||
            upper == "CASH" || upper.Contains("PETTY CASH") || upper.Contains("CASH IN HAND"))
            return "Cash-in-Hand";
        if (actionKind == DirectVoucherActionKind.PurchaseOrDebitNote)
            return "Purchase Accounts";
        if (actionKind == DirectVoucherActionKind.SalesOrCreditNote)
            return "Sales Accounts";
        if (bucket == DiscrepancyBucketKind.SecurityDepositTransfer ||
            upper.Contains("SECURITY DEPOSIT") || upper.Contains("DEPOSIT"))
            return "Deposits (Asset)";
        if (bucket == DiscrepancyBucketKind.TdsDeduction || upper.Contains("TDS"))
            return upper.Contains("PAYABLE") || !naturalIsDebit ? "Duties & Taxes" : "Current Assets";
        return naturalIsDebit ? "Indirect Expenses" : "Indirect Incomes";
    }

    private static List<DirectVoucherLineDraft> BuildDraftLines(
        DirectVoucherDraftRequest request,
        Dictionary<string, LedgerMasterSummaryItem> catalog)
    {
        var counterMeta = catalog.GetValueOrDefault(TallyMasterIdentity.Key(request.CounterLedgerName));
        var partyDr = !request.CounterIsDebit;
        return
        [
            new DirectVoucherLineDraft
            {
                DrCr = partyDr ? "Dr" : "Cr",
                LedgerName = request.PartyLedgerName,
                Amount = request.Amount,
                IsAnchorParty = true
            },
            new DirectVoucherLineDraft
            {
                DrCr = request.CounterIsDebit ? "Dr" : "Cr",
                LedgerName = request.CounterLedgerName,
                ParentGroup = counterMeta?.ParentGroup ?? string.Empty,
                LedgerNaturalSide = counterMeta?.NaturalSide ?? LedgerNaturalSide.Unknown,
                Amount = request.Amount,
                IsAnchorParty = false
            }
        ];
    }
}
