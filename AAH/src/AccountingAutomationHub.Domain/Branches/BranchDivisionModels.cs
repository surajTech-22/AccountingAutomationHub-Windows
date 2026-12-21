namespace AccountingAutomationHub.Domain.Branches;

public static class BranchDivisionDefaults
{
    public const string GroupName = "Branch / Divisions";
    public const string EngineSource = "Branch Engine";
    public const string CounterpartJournalSourceRunId = "BranchEngine";
    public const string DefaultLedgerSuffix = " Branch";
    public const string InterBankMatchIdPrefix = "IBTRF-";
}

public enum InterBranchSourceModule
{
    Bank = 0,
    Cash = 1,
    Journal = 2
}

public enum InterBranchTransactionKind
{
    BankTransfer = 0,
    BankPayment = 1,
    BankReceipt = 2,
    CashPayment = 3,
    CashReceipt = 4,
    Journal = 5
}

public enum InterBranchMatchStatus
{
    PendingCounterpart = 0,
    AutoMatchedBankTransfer = 1,
    CounterpartJournalCreated = 2,
    SourceUnmappedOrphan = 3,
    CounterpartDrifted = 4
}

public sealed record BranchSiblingInfo(
    long ParentClientId,
    string BranchId,
    long ClientId,
    string BranchName,
    string Gstin,
    string DefaultLedgerName);

public sealed record BranchFamily(
    long ParentClientId,
    string ParentClientName,
    string FinancialYear,
    IReadOnlyList<BranchSiblingInfo> Branches)
{
    public bool HasBranches => Branches.Count >= 2;

    public BranchSiblingInfo? FindSiblingByClientId(long clientId) =>
        Branches.FirstOrDefault(b => b.ClientId == clientId);
}

public sealed class InterBranchLinkRecord
{
    public long Id { get; set; }
    public long ParentClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public long SourceClientId { get; set; }
    public string SourceBranchName { get; set; } = string.Empty;
    public InterBranchSourceModule SourceModule { get; set; }
    public long SourceRecordId { get; set; }
    public string SourceDocumentKey { get; set; } = string.Empty;
    public DateTime TransactionDate { get; set; }
    public decimal Amount { get; set; }
    // Side ("Dr" or "Cr") posted to the sibling branch ledger on the SOURCE branch.
    // The TARGET branch's auto-filled mirror branch ledger ALWAYS takes the opposite side.
    public string SourceDrCr { get; set; } = "Dr";
    public string SourceLedgerName { get; set; } = string.Empty;
    public string SourceAccountOrVoucher { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public string Narration { get; set; } = string.Empty;
    public long TargetClientId { get; set; }
    public string TargetBranchName { get; set; } = string.Empty;
    public string TargetMirrorBranchLedgerName { get; set; } = string.Empty;
    public InterBranchTransactionKind Kind { get; set; }
    public InterBranchMatchStatus Status { get; set; }
    public long? MatchedBankTransactionId { get; set; }
    public string MatchId { get; set; } = string.Empty;
    public string MatchReason { get; set; } = string.Empty;
    public long? CounterpartJournalId { get; set; }
    public string CounterpartJournalNumber { get; set; } = string.Empty;
    public string CounterpartLedgerName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    public string TargetMirrorDrCr =>
        SourceDrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr";

    public string TargetCounterpartDrCr =>
        TargetMirrorDrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr";
}

public sealed record InterBranchCounterpartRequest(
    long LinkId,
    string CounterpartLedgerName,
    bool CreateLedgerIfMissing = false,
    string NewLedgerParentGroup = "",
    string? OverrideNarration = null,
    DateTime? OverrideDate = null);

public sealed record InterBranchLedgerSummary(
    long BranchClientId,
    string BranchName,
    long SiblingClientId,
    string SiblingBranchName,
    string LedgerName,
    decimal DebitTotal,
    decimal CreditTotal,
    decimal NetBalance,
    int TransactionCount,
    decimal OpeningBalance = 0m)
{
    public string NetBalanceLabel =>
        Math.Abs(NetBalance) < 0.005m
            ? "0.00"
            : NetBalance > 0m
                ? $"{NetBalance:N2} Dr"
                : $"{Math.Abs(NetBalance):N2} Cr";
}

public sealed record InterBranchTallySyncStatus(
    bool IsSynced,
    string TallyVoucherNumber,
    string TallyVoucherType,
    string TallyMasterId);

public sealed record InterBranchJournalLineSummary(
    int LineNumber,
    string DrCr,
    string LedgerName,
    decimal Amount,
    string LineRole);

public sealed record InterBranchCounterpartDetail(
    InterBranchLinkRecord Link,
    bool HasJournalVoucher,
    long JournalVoucherId,
    string JournalVoucherNumber,
    DateTime JournalVoucherDate,
    string JournalVoucherType,
    string JournalWorkflowStatus,
    string JournalNarration,
    string JournalReferenceNumber,
    IReadOnlyList<InterBranchJournalLineSummary> JournalLines,
    InterBranchTallySyncStatus? CounterpartTallySync,
    string? MatchedTransferBankAccount,
    DateTime? MatchedTransferDate,
    string? MatchedTransferNarration);

public sealed record InterBranchSyncResult(
    bool HasBranches,
    BranchFamily? Family,
    int CreatedGroups,
    int CreatedBranchLedgers,
    int TotalTransactions,
    int AutoMatchedBankTransfers,
    int PendingCounterparts,
    int CounterpartJournalsCreated,
    IReadOnlyList<InterBranchLinkRecord> Transactions,
    IReadOnlyList<InterBranchLedgerSummary> Summaries,
    IReadOnlyList<string> CreatedLedgerDescriptions,
    IReadOnlyDictionary<long, InterBranchTallySyncStatus>? CounterpartTallySyncByLinkId = null,
    int OrphanedOrDriftedCount = 0);
