using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace AccountingAutomationHub.Domain.Reconciliation;

public enum StatementPerspective
{
    Auto = 0,
    /// <summary>
    /// Statement issued by Supplier/Customer: Statement Debit increases receivable from us
    /// (= our Credit / Liability), Statement Credit reduces receivable (= our Debit / Payment / CN).
    /// </summary>
    VendorMirror = 1,
    /// <summary>
    /// Exported ledger in the client's own Dr/Cr sign orientation (e.g. Tally ledger confirmation).
    /// </summary>
    DirectBooks = 2
}

public enum StatementColumnRole
{
    Unknown = 0,
    Date,
    VoucherType,
    DocNo,
    OdnOrTaxDocNo,
    PaymentRef,
    RefNo,
    Particulars,
    Quantity,
    Debit,
    Credit,
    Balance
}

public enum LedgerMatchStatus
{
    Matched3Way = 0,
    MatchedRounding = 1,
    ContraLoop = 2,
    CrossLedgerAlert = 3,
    TallyAahMismatch = 4,
    MissingInBooks = 5,
    MissingInTally = 6,
    MissingInStatement = 7
}

public enum DiscrepancyBucketKind
{
    Matched = 0,
    InvoiceRounding = 1,
    ContraSelfCancelling = 2,
    CrossLedgerMisclassification = 3,
    TallyAahSyncDrift = 4,
    NonGstCommercialDiscount = 5,
    ParkedGstHoldCarryover = 6,
    SecurityDepositTransfer = 7,
    SecurityDepositInterest = 8,
    TdsDeduction = 9,
    MissingPurchaseOrSale = 10,
    MissingPaymentOrReceipt = 11,
    OtherDifference = 12
}

public enum LedgerNaturalSide
{
    Unknown = 0,
    ExpensesOrAssets = 1,   // Natural Dr
    LiabilitiesOrIncomes = 2, // Natural Cr
    PartyOrNeutral = 3
}

public enum DirectVoucherActionKind
{
    None = 0,
    BankLedgerRemap = 1,
    JournalVoucher = 2,
    PurchaseOrDebitNote = 3,
    SalesOrCreditNote = 4,
    CashOrPaymentReceipt = 5,
    InspectTallyVoucher = 6,
    SyncToTally = 7,
    ManualLinkVoucher = 8
}

public enum LedgerVerificationCompareMode
{
    ThreeWay = 0,
    StatementVsTally = 1
}

public enum LedgerVerificationBlockKind
{
    Statement = 0,
    Tally = 1,
    Aah = 2,
    Reconciliation = 3
}

public sealed class LedgerVerificationLayoutPreferences
{
    public bool ShowStatementBlock { get; set; } = true;
    public bool ShowTallyBlock { get; set; } = true;
    public bool ShowAahBlock { get; set; }
    public bool ShowReconciliationBlock { get; set; } = true;
    public List<LedgerVerificationBlockKind> BlockOrder { get; set; } =
    [
        LedgerVerificationBlockKind.Statement,
        LedgerVerificationBlockKind.Tally,
        LedgerVerificationBlockKind.Aah,
        LedgerVerificationBlockKind.Reconciliation
    ];
}

public sealed class StatementColumnDefinition
{
    public StatementColumnRole Role { get; set; }
    public string HeaderText { get; set; } = string.Empty;
    public int ColumnIndex { get; set; } = -1;
    public double LeftX { get; set; }
    public double RightX { get; set; }
}

public sealed class PartyStatementFormatProfile
{
    public long PersistentId { get; set; }
    public string LayoutSignature { get; set; } = string.Empty;
    public string VendorNameKey { get; set; } = string.Empty;
    public string VendorGstin { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public StatementPerspective Perspective { get; set; } = StatementPerspective.Auto;
    public string DateFormat { get; set; } = "dd.MM.yyyy";
    public bool TrailingMinusMeansCredit { get; set; }
    public bool MultiLineWrappedRows { get; set; }
    public bool OpeningIncludedInTotalDebit { get; set; }
    public List<StatementColumnDefinition> Columns { get; set; } = [];
    public List<string> SubLedgerSectionMarkers { get; set; } = [];
    public int ConfirmedUseCount { get; set; }
    public decimal LastConfidence { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public sealed class PartyStatementNarrationRule
{
    public long PersistentId { get; set; }
    public string VendorGstinOrKey { get; set; } = string.Empty;
    public string NormalizedPattern { get; set; } = string.Empty;
    public string SampleRemarks { get; set; } = string.Empty;
    public string StatementVoucherType { get; set; } = string.Empty;
    public DiscrepancyBucketKind Bucket { get; set; } = DiscrepancyBucketKind.OtherDifference;
    public DirectVoucherActionKind ActionKind { get; set; } = DirectVoucherActionKind.JournalVoucher;
    public string TargetLedger { get; set; } = string.Empty;
    public int HitCount { get; set; } = 1;
    public bool IsUserConfirmed { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public sealed class ParsedStatementSubLedgerEntry
{
    public DateTime? Date { get; set; }
    public string DocumentNo { get; set; } = string.Empty;
    public string Narration { get; set; } = string.Empty;
    public decimal OpeningBalance { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal ClosingBalance { get; set; }
}

public sealed class ParsedStatementSubLedgerSection
{
    public string SectionTitle { get; set; } = string.Empty;
    public decimal OpeningBalance { get; set; }
    public decimal ClosingBalance { get; set; }
    public List<ParsedStatementSubLedgerEntry> Entries { get; set; } = [];
}

public sealed class ParsedStatementLine
{
    public int LineNumber { get; set; }
    public int PageNumber { get; set; }
    public DateTime Date { get; set; }
    public string StatementType { get; set; } = string.Empty;
    public string DocNo { get; set; } = string.Empty;
    public string OdnOrTaxDocNo { get; set; } = string.Empty;
    public string PaymentRef { get; set; } = string.Empty;
    public string RefTag { get; set; } = string.Empty;
    public string Particulars { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal StatementDebit { get; set; }
    public decimal StatementCredit { get; set; }
    public decimal StatementRunningBalance { get; set; }
    public decimal BookDebit { get; set; }
    public decimal BookCredit { get; set; }
    public string RawText { get; set; } = string.Empty;
    public string NormalizedClusterKey { get; set; } = string.Empty;
    public string ClusterLabel { get; set; } = string.Empty;

    public string BestDocumentKey =>
        OdnOrTaxDocNo.Trim().Length > 0 ? OdnOrTaxDocNo.Trim()
        : DocNo.Trim().Length > 0 ? DocNo.Trim()
        : PaymentRef.Trim();
}

public sealed class ParsedPartyStatement
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string SourceFormat { get; set; } = "PDF";
    public string PartyName { get; set; } = string.Empty;
    public string CustomerOrPartyCode { get; set; } = string.Empty;
    public string ClientGstin { get; set; } = string.Empty;
    public string ClientPan { get; set; } = string.Empty;
    public string PartyGstin { get; set; } = string.Empty;
    public DateTime? PeriodFrom { get; set; }
    public DateTime? PeriodTo { get; set; }
    public string SecurityDepositText { get; set; } = string.Empty;
    public decimal? SecurityDepositAmount { get; set; }
    /// <summary>
    /// Normalized in AAH/Tally books convention: positive = Dr, negative = Cr.
    /// </summary>
    public decimal OpeningBalanceSigned { get; set; }
    public decimal ClosingBalanceSigned { get; set; }
    public decimal StatementRawOpeningBalance { get; set; }
    public decimal StatementRawClosingBalance { get; set; }
    public decimal? ReportedTotalDebit { get; set; }
    public decimal? ReportedTotalCredit { get; set; }
    public StatementPerspective Perspective { get; set; } = StatementPerspective.VendorMirror;
    public PartyStatementFormatProfile FormatProfile { get; set; } = new();
    public List<ParsedStatementLine> Lines { get; set; } = [];
    public List<ParsedStatementSubLedgerSection> SubLedgerSections { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public sealed class PartyLedgerBookEntry
{
    public string EntryId { get; set; } = string.Empty;
    public string SourceSystem { get; set; } = "AAH"; // "AAH" or "Tally"
    public string SourceModule { get; set; } = string.Empty; // Purchase, Sales, Banking, Cash, Journal, TallyXml
    public string SourceKey { get; set; } = string.Empty; // Raw LedgerTotalService source key
    public string MasterId { get; set; } = string.Empty;
    public long PersistentRecordId { get; set; }
    public DateTime Date { get; set; }
    public string VoucherType { get; set; } = string.Empty;
    public string VoucherNumber { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public string DocumentKey { get; set; } = string.Empty;
    public string Narration { get; set; } = string.Empty;
    public string OtherLedgers { get; set; } = string.Empty;
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public bool CreatedByAah { get; set; }

    public string CleanModuleName
    {
        get
        {
            var raw = !string.IsNullOrWhiteSpace(SourceModule) ? SourceModule.Trim() : SourceKey.Trim();
            var upper = raw.ToUpperInvariant();
            if (upper.StartsWith("TALLY", StringComparison.Ordinal)) return "TallyXml";
            if (upper.StartsWith("JOURNAL", StringComparison.Ordinal)) return "Journal";
            if (upper.StartsWith("BANK", StringComparison.Ordinal)) return "Banking";
            if (upper.StartsWith("CASH", StringComparison.Ordinal)) return "Cash";
            if (upper.StartsWith("PURCHASE", StringComparison.Ordinal)) return "Purchase";
            if (upper.StartsWith("SALES", StringComparison.Ordinal) || upper.StartsWith("SALE", StringComparison.Ordinal)) return "Sales";
            return raw;
        }
    }

    public string DisplayDoc =>
        VoucherNumber.Trim().Length > 0 ? $"{VoucherType} #{VoucherNumber}".Trim()
        : !string.IsNullOrWhiteSpace(DocumentKey) ? $"{VoucherType} {DocumentKey}".Trim()
        : VoucherType;
}

public sealed class CrossLedgerCandidateEntry
{
    public string SourceSystem { get; set; } = "AAH";
    public string SourceModule { get; set; } = "Banking";
    public long RecordId { get; set; }
    public string MasterId { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public string MappedLedgerName { get; set; } = string.Empty;
    public string VoucherType { get; set; } = string.Empty;
    public string VoucherNumber { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public string Narration { get; set; } = string.Empty;
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }

    public string DisplaySummary
    {
        get
        {
            var culture = CultureInfo.GetCultureInfo("en-IN");
            var amtText = Debit > 0m
                ? $"Dr ₹{Debit.ToString("N2", culture)}"
                : $"Cr ₹{Credit.ToString("N2", culture)}";
            var refPart = !string.IsNullOrWhiteSpace(ReferenceNumber)
                ? ReferenceNumber.Trim()
                : (!string.IsNullOrWhiteSpace(VoucherNumber) ? $"#{VoucherNumber.Trim()}" : string.Empty);
            var narrPart = (Narration ?? string.Empty).Trim();
            if (narrPart.Length > 60) narrPart = narrPart[..60] + "…";
            var parts = new List<string>(5)
            {
                Date == default ? "-" : Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                $"[{SourceModule}] {MappedLedgerName}",
                amtText
            };
            if (refPart.Length > 0) parts.Add(refPart);
            if (narrPart.Length > 0) parts.Add(narrPart);
            return string.Join(" · ", parts);
        }
    }
}

public sealed class PartyBookLedgerSnapshot
{
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string PartyLedgerName { get; set; } = string.Empty;
    public string PartyGroup { get; set; } = string.Empty;
    public string PartyGstin { get; set; } = string.Empty;
    public string LinkedTallyCompany { get; set; } = string.Empty;
    public decimal AahOpeningBalance { get; set; }
    public decimal AahClosingBalance { get; set; }
    public decimal TallyOpeningBalance { get; set; }
    public decimal TallyClosingBalance { get; set; }
    public decimal SecurityDepositAssetBalance { get; set; }
    public string SecurityDepositAssetLedgerName { get; set; } = string.Empty;
    public DateTime? TallyLastSyncUtc { get; set; }
    public bool IsTallyLiveConnected { get; set; }
    public string TallyLiveStatusSummary { get; set; } = string.Empty;
    public List<PartyLedgerBookEntry> AahEntries { get; set; } = [];
    public List<PartyLedgerBookEntry> TallyEntries { get; set; } = [];
    public List<CrossLedgerCandidateEntry> OtherLedgerPaymentsAndReceipts { get; set; } = [];
}

public sealed class LedgerMasterSummaryItem
{
    public string Name { get; set; } = string.Empty;
    public string ParentGroup { get; set; } = string.Empty;
    public string RootCategory { get; set; } = string.Empty; // Asset, Expense, Liability, Income
    public LedgerNaturalSide NaturalSide { get; set; }
    public string Source { get; set; } = string.Empty;
    public string TallyMasterId { get; set; } = string.Empty;
}

public sealed class LedgerVerificationLineMatch
{
    public string RowKey { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public ParsedStatementLine? StatementLine { get; set; }
    public List<PartyLedgerBookEntry> AahEntries { get; set; } = [];
    public List<PartyLedgerBookEntry> TallyEntries { get; set; } = [];
    public CrossLedgerCandidateEntry? CrossLedgerHit { get; set; }
    public LedgerMatchStatus Status { get; set; }
    public DiscrepancyBucketKind Bucket { get; set; }
    public string MatchRule { get; set; } = string.Empty;
    public string ContraPairGroupId { get; set; } = string.Empty;
    public decimal RoundingDelta { get; set; }
    public decimal SignedDifference { get; set; }
    public string NormalizedClusterKey { get; set; } = string.Empty;
    public string ClusterLabel { get; set; } = string.Empty;
    public DirectVoucherActionKind SuggestedAction { get; set; }
    public string SuggestedContraLedger { get; set; } = string.Empty;
    public string OriginalNarration { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public bool IsResolved { get; set; }
    public bool IsManualLink { get; set; }
    public long ManualLinkId { get; set; }
    public string StatementLineKey { get; set; } = string.Empty;
    public string ResolutionKind { get; set; } = string.Empty;
    public string ResolutionRemark { get; set; } = string.Empty;

    public PartyLedgerBookEntry? PrimaryAahEntry => AahEntries.FirstOrDefault();
    public PartyLedgerBookEntry? PrimaryTallyEntry => TallyEntries.FirstOrDefault();
    public decimal AahDebitTotal => AahEntries.Sum(e => e.Debit);
    public decimal AahCreditTotal => AahEntries.Sum(e => e.Credit);
    public decimal TallyDebitTotal => TallyEntries.Sum(e => e.Debit);
    public decimal TallyCreditTotal => TallyEntries.Sum(e => e.Credit);
}

public sealed class DailyBalanceComparisonRow
{
    public DateTime Date { get; set; }
    public decimal StatementDebit { get; set; }
    public decimal StatementCredit { get; set; }
    public decimal StatementRunningBalance { get; set; }
    public decimal AahDebit { get; set; }
    public decimal AahCredit { get; set; }
    public decimal AahRunningBalance { get; set; }
    public decimal TallyDebit { get; set; }
    public decimal TallyCredit { get; set; }
    public decimal TallyRunningBalance { get; set; }
    public decimal DifferenceVsStatement => AahRunningBalance - StatementRunningBalance;
    public decimal StatementVsTallyDifference => TallyRunningBalance - StatementRunningBalance;
    public decimal AahVsTallyDifference => TallyRunningBalance - AahRunningBalance;
    public LedgerMatchStatus Status { get; set; }
    public string Note { get; set; } = string.Empty;
}

public sealed class MonthlyClosingVerificationRow
{
    public string YearMonth { get; set; } = string.Empty; // yyyy-MM
    public string MonthLabel { get; set; } = string.Empty;
    public decimal StatementOpening { get; set; }
    public decimal StatementDebit { get; set; }
    public decimal StatementCredit { get; set; }
    public decimal StatementClosing { get; set; }
    public decimal AahOpening { get; set; }
    public decimal AahDebit { get; set; }
    public decimal AahCredit { get; set; }
    public decimal AahClosing { get; set; }
    public decimal TallyOpening { get; set; }
    public decimal TallyDebit { get; set; }
    public decimal TallyCredit { get; set; }
    public decimal TallyClosing { get; set; }
    public bool MovementMatchedBetweenStmtAndAah { get; set; }
    public bool ClosingMatchedBetweenStmtAndAah { get; set; }
    public bool DateVarianceOnly { get; set; }
    public bool MovementMatchedBetweenStmtAndTally { get; set; }
    public bool ClosingMatchedBetweenStmtAndTally { get; set; }
    public bool DateVarianceBetweenStmtAndTallyOnly { get; set; }
    public bool TallyMatchesAah { get; set; }
    public string StatusBadge { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}

public sealed class ReconciliationBridgeBucket
{
    public string BucketKey { get; set; } = string.Empty;
    public DiscrepancyBucketKind Bucket { get; set; }
    public string Title { get; set; } = string.Empty;
    public string NormalizedClusterKey { get; set; } = string.Empty;
    public int EntryCount { get; set; }
    /// <summary>
    /// Signed adjustment (Dr positive / Cr negative) from AAH Closing toward Statement Closing.
    /// Sum(AAH Closing + Buckets) == Statement Closing when UnexplainedDifference == 0.
    /// </summary>
    public decimal SignedAdjustmentDelta { get; set; }
    public decimal GrossDebit { get; set; }
    public decimal GrossCredit { get; set; }
    public DirectVoucherActionKind SuggestedAction { get; set; }
    public string SuggestedContraLedger { get; set; } = string.Empty;
    public DateTime RepresentativeDate { get; set; }
    public string OriginalNarration { get; set; } = string.Empty;
    public List<string> RowKeys { get; set; } = [];
    public CrossLedgerCandidateEntry? CrossLedgerHit { get; set; }
    public bool IsResolved { get; set; }
}

public sealed class PeriodEntryCluster
{
    public string NormalizedKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DiscrepancyBucketKind Bucket { get; set; }
    public DirectVoucherActionKind SuggestedAction { get; set; }
    public string SuggestedContraLedger { get; set; } = string.Empty;
    public List<string> RowKeys { get; set; } = [];
    public int EntryCount => RowKeys.Count;
    public decimal TotalBookDebit { get; set; }
    public decimal TotalBookCredit { get; set; }
    public decimal NetSignedAmount => TotalBookDebit - TotalBookCredit;
    public string SampleNarration { get; set; } = string.Empty;
}

public sealed class LedgerVerificationResult
{
    public long PersistentId { get; set; }
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string PartyLedgerName { get; set; } = string.Empty;
    public string PartyGroup { get; set; } = string.Empty;
    public string LinkedTallyCompany { get; set; } = string.Empty;
    public DateTime VerifiedUtc { get; set; }
    public LedgerVerificationCompareMode CompareMode { get; set; } = LedgerVerificationCompareMode.ThreeWay;
    public ParsedPartyStatement Statement { get; set; } = new();
    public decimal AahOpeningBalance { get; set; }
    public decimal AahClosingBalance { get; set; }
    public decimal TallyOpeningBalance { get; set; }
    public decimal TallyClosingBalance { get; set; }
    public decimal StatementOpeningBalance { get; set; }
    public decimal StatementClosingBalance { get; set; }
    public decimal SecurityDepositBooksBalance { get; set; }
    public string SecurityDepositBooksLedger { get; set; } = string.Empty;
    public DateTime? TallyLastSyncUtc { get; set; }
    public bool IsTallyLiveConnected { get; set; }
    public string TallyLiveStatusSummary { get; set; } = string.Empty;
    public decimal ExplainedBridgeTotal { get; set; }
    public decimal UnexplainedDifference { get; set; }
    public int Matched3WayCount { get; set; }
    public int MatchedRoundingCount { get; set; }
    public int ContraLoopCount { get; set; }
    public int CrossLedgerAlertCount { get; set; }
    public int TallyAahMismatchCount { get; set; }
    public int ActionRequiredCount { get; set; }
    public List<LedgerVerificationLineMatch> LineMatches { get; set; } = [];
    public List<DailyBalanceComparisonRow> DailyRows { get; set; } = [];
    public List<MonthlyClosingVerificationRow> MonthlyRows { get; set; } = [];
    public List<ReconciliationBridgeBucket> BridgeBuckets { get; set; } = [];
    public List<PeriodEntryCluster> SimilarClusters { get; set; } = [];
}

public sealed class PartyVerificationOverviewRow : INotifyPropertyChanged
{
    private string _partyLedgerName = string.Empty;
    private string _parentGroup = string.Empty;
    private decimal _aahClosingBalance;
    private decimal _tallyClosingBalance;
    private decimal? _lastStatementClosingBalance;
    private decimal? _unexplainedDifference;
    private string _lastStatementFile = string.Empty;
    private DateTime? _lastVerifiedUtc;
    private string _statusBadge = "Awaiting Statement";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string PartyLedgerName
    {
        get => _partyLedgerName;
        set
        {
            if (string.Equals(_partyLedgerName, value, StringComparison.Ordinal)) return;
            _partyLedgerName = value;
            OnPropertyChanged();
        }
    }

    public string ParentGroup
    {
        get => _parentGroup;
        set
        {
            if (string.Equals(_parentGroup, value, StringComparison.Ordinal)) return;
            _parentGroup = value;
            OnPropertyChanged();
        }
    }

    public decimal AahClosingBalance
    {
        get => _aahClosingBalance;
        set
        {
            if (_aahClosingBalance == value) return;
            _aahClosingBalance = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AahClosingText));
            OnPropertyChanged(nameof(AahVsTallyDrift));
            OnPropertyChanged(nameof(AahVsTallyDriftText));
            OnPropertyChanged(nameof(HasAahVsTallyDrift));
        }
    }

    public decimal TallyClosingBalance
    {
        get => _tallyClosingBalance;
        set
        {
            if (_tallyClosingBalance == value) return;
            _tallyClosingBalance = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TallyClosingText));
            OnPropertyChanged(nameof(AahVsTallyDrift));
            OnPropertyChanged(nameof(AahVsTallyDriftText));
            OnPropertyChanged(nameof(HasAahVsTallyDrift));
        }
    }

    public decimal? LastStatementClosingBalance
    {
        get => _lastStatementClosingBalance;
        set
        {
            if (_lastStatementClosingBalance == value) return;
            _lastStatementClosingBalance = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LastStatementClosingText));
        }
    }

    public decimal? UnexplainedDifference
    {
        get => _unexplainedDifference;
        set
        {
            if (_unexplainedDifference == value) return;
            _unexplainedDifference = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UnexplainedDifferenceText));
        }
    }

    public string LastStatementFile
    {
        get => _lastStatementFile;
        set
        {
            if (string.Equals(_lastStatementFile, value, StringComparison.Ordinal)) return;
            _lastStatementFile = value;
            OnPropertyChanged();
        }
    }

    public DateTime? LastVerifiedUtc
    {
        get => _lastVerifiedUtc;
        set
        {
            if (_lastVerifiedUtc == value) return;
            _lastVerifiedUtc = value;
            OnPropertyChanged();
        }
    }

    public string StatusBadge
    {
        get => _statusBadge;
        set
        {
            if (string.Equals(_statusBadge, value, StringComparison.Ordinal)) return;
            _statusBadge = value;
            OnPropertyChanged();
        }
    }

    public string AahClosingText => LedgerBalanceTextFormatter.FormatSigned(AahClosingBalance);
    public string TallyClosingText => LedgerBalanceTextFormatter.FormatSigned(TallyClosingBalance);
    public decimal AahVsTallyDrift => Math.Round(TallyClosingBalance - AahClosingBalance, 2, MidpointRounding.AwayFromZero);
    public bool HasAahVsTallyDrift => Math.Abs(AahVsTallyDrift) >= 0.01m;
    public string AahVsTallyDriftText => Math.Abs(AahVsTallyDrift) < 0.01m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(AahVsTallyDrift);
    public string LastStatementClosingText => LastStatementClosingBalance.HasValue ? LedgerBalanceTextFormatter.FormatSigned(LastStatementClosingBalance.Value) : "-";
    public string UnexplainedDifferenceText => UnexplainedDifference.HasValue ? LedgerBalanceTextFormatter.FormatSigned(UnexplainedDifference.Value) : "-";

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class VoucherBeingSettings
{
    public bool Journal { get; set; }
    public bool Purchase { get; set; }
    public bool Sales { get; set; }
    public bool DebitNote { get; set; }
    public bool CreditNote { get; set; }
    public bool Payment { get; set; }
    public bool Receipt { get; set; }
    public bool Contra { get; set; }
    public bool CashEntry { get; set; }

    public bool IsEnabledForVoucherType(string? voucherType)
    {
        var key = (voucherType ?? string.Empty).Trim().ToUpperInvariant();
        return key switch
        {
            "JOURNAL" => Journal,
            "PURCHASE" or "RCM" or "RCM PURCHASE" => Purchase,
            "SALES" => Sales,
            "DEBIT NOTE" or "DEBITNOTE" or "DN" => DebitNote,
            "CREDIT NOTE" or "CREDITNOTE" or "CN" => CreditNote,
            "PAYMENT" or "BANK PAYMENT" => Payment,
            "RECEIPT" or "BANK RECEIPT" => Receipt,
            "CONTRA" => Contra,
            "CASH" or "CASH ENTRY" => CashEntry,
            _ => false
        };
    }

    public string FormatNarration(string? rawNarration, string? voucherType)
    {
        var clean = (rawNarration ?? string.Empty).Trim();
        if (clean.Length == 0 || !IsEnabledForVoucherType(voucherType))
            return clean;
        if (clean.StartsWith("Being ", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Being", StringComparison.OrdinalIgnoreCase))
            return clean;
        return $"Being {clean}";
    }
}

public sealed class DirectVoucherLineDraft
{
    public string DrCr { get; set; } = "Dr";
    public string LedgerName { get; set; } = string.Empty;
    public string ParentGroup { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public LedgerNaturalSide LedgerNaturalSide { get; set; }
    public bool IsAnchorParty { get; set; }
    public bool IsCrossSide =>
        !IsAnchorParty &&
        ((DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase) && LedgerNaturalSide == LedgerNaturalSide.LiabilitiesOrIncomes) ||
         (DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) && LedgerNaturalSide == LedgerNaturalSide.ExpensesOrAssets));

    public decimal DebitAmount => DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase) ? Amount : 0m;
    public decimal CreditAmount => DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? Amount : 0m;
    public string DebitText => DebitAmount > 0m ? DebitAmount.ToString("N2", CultureInfo.GetCultureInfo("en-IN")) : string.Empty;
    public string CreditText => CreditAmount > 0m ? CreditAmount.ToString("N2", CultureInfo.GetCultureInfo("en-IN")) : string.Empty;
    public string CrossSideBadge => IsCrossSide ? "Cross-Side" : string.Empty;
}

public sealed class DirectVoucherDraftRequest
{
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string PartyLedgerName { get; set; } = string.Empty;
    public string PartyGstin { get; set; } = string.Empty;
    public string VendorGstinOrKey { get; set; } = string.Empty;
    public DirectVoucherActionKind ActionKind { get; set; }
    public string VoucherType { get; set; } = "Journal";
    public DateTime VoucherDate { get; set; }
    public string CounterLedgerName { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public bool CounterIsDebit { get; set; }
    public string ReferenceNumber { get; set; } = string.Empty;
    public string Narration { get; set; } = string.Empty;
    public bool ConsolidateBatch { get; set; }
    public bool PropagateToRelatedEntries { get; set; }
    public string NormalizedClusterKey { get; set; } = string.Empty;
    public string SampleRemarks { get; set; } = string.Empty;
    public bool LearnNarrationRule { get; set; } = true;
    public bool CrossSideConfirmed { get; set; }
    public bool QueueOrExportToTally { get; set; }
    public bool DeferTallySyncToCaller { get; set; }
    public bool CreateCounterLedgerIfMissing { get; set; }
    public string NewCounterLedgerParentGroup { get; set; } = string.Empty;
    public DiscrepancyBucketKind Bucket { get; set; } = DiscrepancyBucketKind.OtherDifference;
    public CrossLedgerCandidateEntry? BankRemapTarget { get; set; }
    public List<LedgerVerificationLineMatch> TargetLines { get; set; } = [];
    public List<DirectVoucherLineDraft> PreviewLines { get; set; } = [];
    public List<DirectVoucherLineDraft> CustomSplitLines { get; set; } = [];
}

public sealed class PartyLedgerManualLink
{
    public long PersistentId { get; set; }
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string PartyLedgerName { get; set; } = string.Empty;
    public string StatementKey { get; set; } = string.Empty;
    public string TargetSystem { get; set; } = "AAH"; // "AAH" or "Tally"
    public string TargetEntryKey { get; set; } = string.Empty; // EntryId or Tally MasterId
    public string Remark { get; set; } = string.Empty;
    public DateTime UpdatedUtc { get; set; }
}

public sealed class PartyLedgerRowResolution
{
    public long PersistentId { get; set; }
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string PartyLedgerName { get; set; } = string.Empty;
    public string RowKey { get; set; } = string.Empty;
    public string ResolutionKind { get; set; } = "Reconciled"; // Reconciled | Timing | Ignored
    public string Remark { get; set; } = string.Empty;
    public DateTime UpdatedUtc { get; set; }
}

public sealed class VoucherDetailLine
{
    public string DrCr { get; set; } = "Dr";
    public string LedgerName { get; set; } = string.Empty;
    public string ParentGroup { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string LineRole { get; set; } = string.Empty;

    public decimal DebitAmount => DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase) ? Math.Abs(Amount) : 0m;
    public decimal CreditAmount => DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase) ? Math.Abs(Amount) : 0m;
    public string DebitText => DebitAmount > 0m ? DebitAmount.ToString("N2", CultureInfo.GetCultureInfo("en-IN")) : string.Empty;
    public string CreditText => CreditAmount > 0m ? CreditAmount.ToString("N2", CultureInfo.GetCultureInfo("en-IN")) : string.Empty;
}

public sealed class VoucherInspectionDetail
{
    public string SourceSystem { get; set; } = "AAH"; // "AAH" or "Tally"
    public string SourceModule { get; set; } = string.Empty; // Journal, Banking, Cash, Purchase, Sales, TallyXml
    public long PersistentRecordId { get; set; }
    public string MasterId { get; set; } = string.Empty;
    public string AlterId { get; set; } = string.Empty;
    public string Guid { get; set; } = string.Empty;
    public string VoucherType { get; set; } = string.Empty;
    public string VoucherNumber { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public string Narration { get; set; } = string.Empty;
    public string CommonLedger { get; set; } = string.Empty;
    public string PartyLedgerName { get; set; } = string.Empty;
    public bool CanAlterInline { get; set; }
    public bool CanDeleteInAah { get; set; }
    public bool CanImportFromTally { get; set; }
    public List<VoucherDetailLine> Lines { get; set; } = [];
    public string RawXmlSnippet { get; set; } = string.Empty;

    public decimal TotalDebit => Lines.Sum(l => l.DebitAmount);
    public decimal TotalCredit => Lines.Sum(l => l.CreditAmount);
}

public sealed class VoucherAlterRequest
{
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string SourceModule { get; set; } = string.Empty; // Journal, Cash, Banking
    public long PersistentRecordId { get; set; }
    public string PartyLedgerName { get; set; } = string.Empty;
    public DateTime VoucherDate { get; set; }
    public string VoucherNumber { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public string Narration { get; set; } = string.Empty;
    public string NewMappedLedger { get; set; } = string.Empty;
    public string CommonLedger { get; set; } = string.Empty;
    public string VoucherType { get; set; } = string.Empty;
    public bool IsPartyDebit { get; set; }
    public decimal Amount { get; set; }
    public List<VoucherDetailLine> Lines { get; set; } = [];
}

public sealed class VoucherDeleteRequest
{
    public long ClientId { get; set; }
    public string FinancialYear { get; set; } = string.Empty;
    public string SourceModule { get; set; } = string.Empty; // Journal, Cash, Purchase
    public long PersistentRecordId { get; set; }
    public string VoucherNumber { get; set; } = string.Empty;
}

public sealed class DirectVoucherExecutionResult
{
    public bool Success { get; set; }
    public bool RequiresCrossSideConfirmation { get; set; }
    public string CrossSideWarningMessage { get; set; } = string.Empty;
    public int CreatedVoucherCount { get; set; }
    public int RemappedBankCount { get; set; }
    public int ExportedOrQueuedToTallyCount { get; set; }
    public bool CreatedNewCounterLedger { get; set; }
    public bool TallySyncDeferredToBackground { get; set; }
    public DateTime? SyncMinDate { get; set; }
    public DateTime? SyncMaxDate { get; set; }
    public DateTime? BankSyncMinDate { get; set; }
    public DateTime? BankSyncMaxDate { get; set; }
    public DateTime? CashSyncMinDate { get; set; }
    public DateTime? CashSyncMaxDate { get; set; }
    public int RemappedBankOnlyCount { get; set; }
    public int RemappedCashOnlyCount { get; set; }
    public string Message { get; set; } = string.Empty;
}

public static class LedgerBalanceTextFormatter
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public static string FormatSigned(decimal balance)
    {
        if (Math.Abs(balance) < 0.005m) return "0.00";
        return $"{Math.Abs(balance).ToString("N2", IndianCulture)} {(balance > 0m ? "Dr" : "Cr")}";
    }
}
