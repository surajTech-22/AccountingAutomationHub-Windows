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
/// Preview-first direct voucher creation & bank ledger re-mapping service invoked directly
/// from the Ledger Verification module. Enforces Dr=Expenses/Assets & Cr=Liabilities/Incomes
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
    Func<long, string, DirectVoucherActionKind, CancellationToken, Task<int>>? syncNewVouchersToTallyAsync = null) : IPartyVoucherActionService
{
    public IReadOnlyList<LedgerMasterSummaryItem> GetFilteredCounterLedgers(
        long clientId,
        string financialYear,
        bool counterIsDebit,
        bool includeCrossSide)
    {
        var all = bookSource.GetMasterLedgerCatalog(clientId, financialYear);
        if (includeCrossSide)
        {
            var desiredSide = counterIsDebit
                ? LedgerNaturalSide.ExpensesOrAssets
                : LedgerNaturalSide.LiabilitiesOrIncomes;
            return all
                .OrderByDescending(m => m.NaturalSide == desiredSide)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var wantedSide = counterIsDebit
            ? LedgerNaturalSide.ExpensesOrAssets
            : LedgerNaturalSide.LiabilitiesOrIncomes;
        return all
            .Where(m => m.NaturalSide == wantedSide)
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string ValidateCrossSide(long clientId, string financialYear, DirectVoucherDraftRequest request)
    {
        if (request.ActionKind == DirectVoucherActionKind.BankLedgerRemap)
            return string.Empty;

        var catalog = bookSource.GetMasterLedgerCatalog(clientId, financialYear)
            .ToDictionary(m => TallyMasterIdentity.Key(m.Name), StringComparer.OrdinalIgnoreCase);
        var partyKey = TallyMasterIdentity.Key(request.PartyLedgerName);

        var linesToCheck = request.PreviewLines.Count > 0
            ? request.PreviewLines
            : BuildDraftLines(request, catalog);

        var crossWarnings = new List<string>();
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

            var isDr = line.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase);
            var isCr = line.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase);
            if (isDr && side == LedgerNaturalSide.LiabilitiesOrIncomes)
            {
                crossWarnings.Add(
                    $"'{line.LedgerName}' ({group} • {rootCat}) is being posted on Debit (Dr), whereas normal Dr entries expect Expenses or Assets.");
            }
            else if (isCr && side == LedgerNaturalSide.ExpensesOrAssets)
            {
                crossWarnings.Add(
                    $"'{line.LedgerName}' ({group} • {rootCat}) is being posted on Credit (Cr), whereas normal Cr entries expect Liabilities or Incomes.");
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

        var crossWarning = ValidateCrossSide(request.ClientId, request.FinancialYear, request);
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

        var clientId = request.ClientId;
        var fy = request.FinancialYear.Trim();
        var partyLedger = request.PartyLedgerName.Trim();
        var counterLedger = request.CounterLedgerName.Trim();
        var createdCount = 0;
        var remappedBank = 0;
        var syncedCount = 0;

        if (request.ActionKind == DirectVoucherActionKind.BankLedgerRemap)
        {
            var remapIds = new HashSet<long>();
            if (request.BankRemapTarget is { RecordId: > 0 } singleHit)
                remapIds.Add(singleHit.RecordId);
            foreach (var line in request.TargetLines)
            {
                if (line.CrossLedgerHit is { RecordId: > 0 } hit)
                    remapIds.Add(hit.RecordId);
            }

            if (remapIds.Count == 0)
                throw new InvalidOperationException("No Bank transaction was found to re-map.");

            var masterGroup = bookSource.GetMasterLedgerCatalog(clientId, fy)
                .FirstOrDefault(m => TallyMasterIdentity.Key(m.Name).Equals(TallyMasterIdentity.Key(partyLedger), StringComparison.OrdinalIgnoreCase))?.ParentGroup
                ?? "Sundry Creditors";

            remappedBank = bankingRepository.ApplyLedgerMapping(clientId, fy, new BankLedgerMapping
            {
                ClientId = clientId,
                FinancialYear = fy,
                LedgerName = partyLedger,
                MasterGroup = masterGroup,
                Status = "Mapped",
                TransactionIds = remapIds.ToList()
            });
        }
        else if (request.ActionKind == DirectVoucherActionKind.JournalVoucher || request.VoucherType.Equals("Journal", StringComparison.OrdinalIgnoreCase))
        {
            if (counterLedger.Length == 0 && request.PreviewLines.Count == 0)
                throw new InvalidOperationException("Select a Counter / Target Ledger before creating the Journal voucher.");

            EnsureCounterMasterExists(clientId, fy, counterLedger, request.CounterIsDebit);

            if (request.PropagateToRelatedEntries && !request.ConsolidateBatch && request.TargetLines.Count > 1)
            {
                foreach (var target in request.TargetLines.Where(t => t.StatementLine is not null))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (target.AahEntries.Count > 0 ||
                        target.IsResolved ||
                        target.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.MissingInTally)
                    {
                        continue;
                    }
                    var line = target.StatementLine!;
                    var amt = Math.Abs(line.BookDebit > 0 ? line.BookDebit : line.BookCredit);
                    if (amt <= 0.005m) continue;
                    var partyDr = line.BookDebit > 0m;
                    var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(
                        !string.IsNullOrWhiteSpace(target.OriginalNarration) ? target.OriginalNarration : request.Narration,
                        "Journal");

                    SaveSingleJournalVoucher(
                        clientId, fy, line.Date, partyLedger, counterLedger, amt,
                        partyIsDebit: partyDr,
                        referenceNumber: line.BestDocumentKey,
                        narration: effectiveNarration);
                    createdCount++;
                }
            }
            else
            {
                var amt = Math.Abs(request.Amount);
                if (amt <= 0.005m)
                    throw new InvalidOperationException("Voucher amount must be greater than zero.");
                var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(request.Narration, "Journal");
                var partyIsDebit = !request.CounterIsDebit;
                SaveSingleJournalVoucher(
                    clientId, fy, request.VoucherDate, partyLedger, counterLedger, amt,
                    partyIsDebit: partyIsDebit,
                    referenceNumber: request.ReferenceNumber,
                    narration: effectiveNarration);
                createdCount = 1;
            }
        }
        else if (request.ActionKind == DirectVoucherActionKind.CashOrPaymentReceipt)
        {
            if (counterLedger.Length == 0) counterLedger = "Cash";
            EnsureCounterMasterExists(clientId, fy, counterLedger, request.CounterIsDebit);
            var settings = bankingRepository.GetCashSettings(clientId, fy);
            var amt = Math.Abs(request.Amount);
            var vType = request.CounterIsDebit ? "Receipt" : "Payment";
            var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(request.Narration, vType);
            bankingRepository.SaveCashEntry(new CashEntryRecord
            {
                ClientId = clientId,
                FinancialYear = fy,
                EntryDate = request.VoucherDate.Date,
                EntryLedger = partyLedger,
                CommonLedger = counterLedger,
                MappedMasterLedger = partyLedger,
                Debit = request.CounterIsDebit ? 0m : amt,
                Credit = request.CounterIsDebit ? amt : 0m,
                VoucherType = vType,
                Narration = effectiveNarration,
                ReferenceNumber = request.ReferenceNumber.Trim(),
                Status = "Ready",
                WorkflowStatus = "Ready",
                CreatedBy = Environment.UserName,
                IsUserEdited = true,
                UpdatedUtc = DateTime.UtcNow
            });
            createdCount = 1;
        }
        else if (request.ActionKind == DirectVoucherActionKind.PurchaseOrDebitNote)
        {
            if (counterLedger.Length == 0) counterLedger = "Purchase Accounts";
            var isNote = request.VoucherType.Contains("Note", StringComparison.OrdinalIgnoreCase);
            var docType = isNote ? "Note" : "Invoice";
            var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(
                request.Narration,
                isNote ? "Debit Note" : "Purchase");

            var rec = new PurchaseImportRecord
            {
                SupplierName = partyLedger,
                SupplierGstin = request.PartyGstin,
                DocumentType = docType,
                DocumentNumber = string.IsNullOrWhiteSpace(request.ReferenceNumber) ? $"LV-{request.VoucherDate:yyyyMMdd}-{DateTime.UtcNow:HHmmss}" : request.ReferenceNumber.Trim(),
                DocumentDate = request.VoucherDate.Date,
                GstDate = request.VoucherDate.Date,
                DocumentValue = Math.Abs(request.Amount),
                TaxableValue = Math.Abs(request.Amount),
                PurchaseLedger = counterLedger,
                ImportMode = "Manual",
                Destination = isNote ? "Debit Notes" : "Purchase",
                ReconciliationStatus = "Manual Entry",
                GstApplicability = PurchaseTreatmentPolicy.NotShownInTwoB,
                DifferenceDetails = effectiveNarration,
                IsUserEdited = true
            };
            createdCount = purchaseRepository.SaveManualImport(clientId, fy, new PurchaseManualImportResult
            {
                Records = [rec],
                Issues = [],
                PurchaseRows = isNote ? 0 : 1,
                DebitNoteRows = isNote ? 1 : 0
            }, replaceExisting: false);
        }
        else if (request.ActionKind == DirectVoucherActionKind.SalesOrCreditNote)
        {
            if (counterLedger.Length == 0) counterLedger = "Sales Accounts";
            var isNote = request.VoucherType.Contains("Note", StringComparison.OrdinalIgnoreCase);
            var effectiveNarration = VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(
                request.Narration,
                isNote ? "Credit Note" : "Sales");

            var rec = new SalesImportRecord
            {
                CustomerName = partyLedger,
                CustomerGstin = request.PartyGstin,
                DocumentType = isNote ? "Note" : "Invoice",
                DocumentNumber = string.IsNullOrWhiteSpace(request.ReferenceNumber) ? $"LV-{request.VoucherDate:yyyyMMdd}-{DateTime.UtcNow:HHmmss}" : request.ReferenceNumber.Trim(),
                DocumentDate = request.VoucherDate.Date,
                GstDate = request.VoucherDate.Date,
                DocumentValue = Math.Abs(request.Amount),
                TaxableValue = Math.Abs(request.Amount),
                SalesLedger = counterLedger,
                Destination = isNote ? "Credit Notes" : "Sales",
                Narration = effectiveNarration,
                SourceOrigin = "Ledger Verification",
                IsUserEdited = true
            };
            createdCount = salesRepository.SaveManualImport(clientId, fy, new SalesManualImportResult
            {
                Records = [rec],
                Issues = []
            }, replaceExisting: false);
        }

        // Persist Self-Learning Narration Rule automatically upon confirmation!
        if (request.LearnNarrationRule && !string.IsNullOrWhiteSpace(request.NormalizedClusterKey) && counterLedger.Length > 0)
        {
            try
            {
                verificationRepository.SaveNarrationRule(new PartyStatementNarrationRule
                {
                    VendorGstinOrKey = request.VendorGstinOrKey,
                    NormalizedPattern = request.NormalizedClusterKey,
                    SampleRemarks = request.SampleRemarks.Length > 0 ? request.SampleRemarks : request.Narration,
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

        if (request.QueueOrExportToTally && syncNewVouchersToTallyAsync is not null && (createdCount > 0 || remappedBank > 0))
        {
            try
            {
                syncedCount = await syncNewVouchersToTallyAsync(clientId, fy, request.ActionKind, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                syncedCount = 0;
            }
        }

        return new DirectVoucherExecutionResult
        {
            Success = true,
            CreatedVoucherCount = createdCount,
            RemappedBankCount = remappedBank,
            ExportedOrQueuedToTallyCount = syncedCount,
            Message = remappedBank > 0
                ? $"Re-mapped {remappedBank} bank row(s) to '{partyLedger}'."
                : $"Created {createdCount} {request.VoucherType} voucher(s) cleanly" +
                  (syncedCount > 0 ? $" and synced {syncedCount} item(s) to Tally." : ".")
        };
    }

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

    private void EnsureCounterMasterExists(long clientId, string fy, string ledgerName, bool naturalIsDebit)
    {
        var name = (ledgerName ?? string.Empty).Trim();
        if (name.Length == 0) return;
        var masters = masterRepository.Get(clientId, fy, includeArchived: false);
        var exists = masters.Any(m =>
            m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
            !m.IsArchived &&
            TallyMasterIdentity.Key(m.Name).Equals(TallyMasterIdentity.Key(name), StringComparison.OrdinalIgnoreCase));
        if (exists) return;

        masterRepository.Upsert(
            clientId,
            fy,
            [new MasterRecord
            {
                Name = name,
                Parent = naturalIsDebit ? "Indirect Expenses" : "Indirect Incomes",
                Type = "Ledger",
                Source = "Ledger Verification Manual",
                IsUserEdited = true
            }],
            markUserEdited: true);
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
