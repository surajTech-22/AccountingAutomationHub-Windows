using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Desktop.Collections;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Reconciliation;
using Microsoft.Win32;

namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed class ObjectActionCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => execute(parameter);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed record StatementPerspectiveChoice(StatementPerspective Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ActionKindChoice(DirectVoucherActionKind Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class BatchPreviewEntryRow
{
    public string DateText { get; init; } = string.Empty;
    public string RefText { get; init; } = string.Empty;
    public string DrCr { get; init; } = string.Empty;
    public string AmountText { get; init; } = string.Empty;
    public string Narration { get; init; } = string.Empty;
}

public sealed class LedgerLineMatchDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required LedgerVerificationLineMatch Model { get; init; }
    public bool IsTwoWayTallyMode { get; init; }
    public DateTime SortDate => Model.Date;
    public decimal StatementBookDebit => Model.StatementLine?.BookDebit ?? 0m;
    public decimal StatementBookCredit => Model.StatementLine?.BookCredit ?? 0m;
    public string DateText => Model.Date == default ? "-" : Model.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public string StmtDateText => Model.StatementLine is { Date: var d } && d != default
        ? d.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)
        : "";
    public string StatementRefText => Model.StatementLine is { } s
        ? (!string.IsNullOrWhiteSpace(s.OdnOrTaxDocNo) ? s.OdnOrTaxDocNo
            : !string.IsNullOrWhiteSpace(s.DocNo) ? s.DocNo
            : !string.IsNullOrWhiteSpace(s.PaymentRef) ? s.PaymentRef
            : s.StatementType)
        : "-";
    public string StatementTypeText => Model.StatementLine?.StatementType ?? "-";
    public string StatementParticulars
    {
        get
        {
            if (Model.StatementLine is not null)
            {
                return !string.IsNullOrWhiteSpace(Model.StatementLine.Particulars)
                    ? Model.StatementLine.Particulars
                    : (Model.OriginalNarration.Length > 0 ? Model.OriginalNarration : Model.Note);
            }
            return "— (Not on Statement)";
        }
    }
    public string StatementBookDrText => Model.StatementLine is { BookDebit: > 0m } s ? s.BookDebit.ToString("N2", IndianCulture) : "";
    public string StatementBookCrText => Model.StatementLine is { BookCredit: > 0m } s ? s.BookCredit.ToString("N2", IndianCulture) : "";
    public string AahDateText => Model.PrimaryAahEntry is { Date: var d } && d != default
        ? d.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)
        : "";
    public string AahVoucherText => Model.AahEntries.Count > 0
        ? string.Join(" + ", Model.AahEntries.Select(e => e.DisplayDoc))
        : "-";
    public string AahDetailText
    {
        get
        {
            if (Model.AahEntries.Count == 0) return "";
            var first = Model.AahEntries[0];
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(first.OtherLedgers)) parts.Add(first.OtherLedgers.Trim());
            if (!string.IsNullOrWhiteSpace(first.Narration)) parts.Add(first.Narration.Trim());
            return string.Join(" · ", parts);
        }
    }
    public string AahDrText => Model.AahDebitTotal > 0m ? Model.AahDebitTotal.ToString("N2", IndianCulture) : "";
    public string AahCrText => Model.AahCreditTotal > 0m ? Model.AahCreditTotal.ToString("N2", IndianCulture) : "";
    public string TallyDateText => Model.PrimaryTallyEntry is { Date: var d } && d != default
        ? d.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)
        : "";
    public string TallyVoucherText => Model.TallyEntries.Count > 0
        ? string.Join(" + ", Model.TallyEntries.Select(e => e.DisplayDoc))
        : "-";
    public string TallyDetailText
    {
        get
        {
            if (Model.TallyEntries.Count == 0) return "";
            var first = Model.TallyEntries[0];
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(first.OtherLedgers)) parts.Add(first.OtherLedgers.Trim());
            if (!string.IsNullOrWhiteSpace(first.Narration)) parts.Add(first.Narration.Trim());
            return string.Join(" · ", parts);
        }
    }
    public string TallyDrText => Model.TallyDebitTotal > 0m ? Model.TallyDebitTotal.ToString("N2", IndianCulture) : "";
    public string TallyCrText => Model.TallyCreditTotal > 0m ? Model.TallyCreditTotal.ToString("N2", IndianCulture) : "";
    public string SignedDiffText => Math.Abs(Model.SignedDifference) < 0.005m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(Model.SignedDifference);
    public string StatusBadge
    {
        get
        {
            if (Model.IsResolved && !string.IsNullOrWhiteSpace(Model.ResolutionKind))
                return $"RESOLVED ({Model.ResolutionKind.ToUpperInvariant()})";
            if (Model.IsManualLink && Model.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding)
                return "MANUAL PAIR (GREEN)";
            if (IsTwoWayTallyMode)
            {
                return Model.Status switch
                {
                    LedgerMatchStatus.Matched3Way => "MATCHED (GREEN)",
                    LedgerMatchStatus.MatchedRounding => $"MATCHED ±RND ({Model.RoundingDelta.ToString("0.00", IndianCulture)})",
                    LedgerMatchStatus.ContraLoop => "CONTRA LOOP",
                    LedgerMatchStatus.CrossLedgerAlert => "CROSS-LEDGER ALERT",
                    LedgerMatchStatus.MissingInTally => "MISSING IN TALLY",
                    LedgerMatchStatus.MissingInBooks => "MISSING IN TALLY",
                    LedgerMatchStatus.MissingInStatement => "EXTRA IN TALLY",
                    _ => Model.Status.ToString()
                };
            }
            return Model.Status switch
            {
                LedgerMatchStatus.Matched3Way => "MATCHED (GREEN)",
                LedgerMatchStatus.MatchedRounding => $"MATCHED ±RND ({Model.RoundingDelta.ToString("0.00", IndianCulture)})",
                LedgerMatchStatus.ContraLoop => "CONTRA LOOP",
                LedgerMatchStatus.CrossLedgerAlert => "CROSS-LEDGER ALERT",
                LedgerMatchStatus.TallyAahMismatch => "AAH ↔ TALLY DRIFT",
                LedgerMatchStatus.MissingInBooks => "MISSING IN BOOKS",
                LedgerMatchStatus.MissingInTally => "MISSING IN TALLY",
                LedgerMatchStatus.MissingInStatement => "EXTRA IN BOOKS",
                _ => Model.Status.ToString()
            };
        }
    }
    public string StatusCategory
    {
        get
        {
            if (Model.IsResolved) return "Green";
            return Model.Status switch
            {
                LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding => "Green",
                LedgerMatchStatus.ContraLoop => "Blue",
                LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch => "Amber",
                _ => "Red"
            };
        }
    }
    public string BucketText => Model.Bucket.ToString();
    public string ClusterLabel => Model.ClusterLabel;
    public string MatchRule => Model.MatchRule;
    public string Note => Model.Note;
    public string RowToolTip
    {
        get
        {
            var parts = new List<string>(8);
            if (Model.StatementLine is not null)
                parts.Add($"Statement ({DateText}): {StatementParticulars}");
            if (!IsTwoWayTallyMode && Model.PrimaryAahEntry is { } aah)
                parts.Add($"AAH Books ({AahDateText} · {aah.CleanModuleName}): {aah.DisplayDoc} | {aah.OtherLedgers} | {aah.Narration}");
            if (Model.PrimaryTallyEntry is { } tally)
                parts.Add($"Tally XML ({TallyDateText} · MasterID {tally.MasterId}): {tally.DisplayDoc} | {tally.OtherLedgers} | {tally.Narration}");
            if (!string.IsNullOrWhiteSpace(MatchRule))
                parts.Add($"Rule: {MatchRule}");
            if (!string.IsNullOrWhiteSpace(Note))
                parts.Add($"Note: {Note}");
            if (Model.CrossLedgerHit is { } hit && !string.IsNullOrWhiteSpace(hit.MappedLedgerName))
                parts.Add($"Cross-Ledger Hit: {hit.MappedLedgerName} ({hit.SourceModule})");
            return string.Join(Environment.NewLine, parts);
        }
    }
    public bool HasAahEntry => Model.AahEntries.Count > 0;
    public bool HasTallyEntry => Model.TallyEntries.Count > 0;
    public bool HasAahOrTallyEntry => Model.AahEntries.Count > 0 || Model.TallyEntries.Count > 0;
    public bool CanImportFromTally => Model.TallyEntries.Count > 0 && Model.AahEntries.Count == 0;
    public bool CanUnlinkOrUnresolve => Model.IsManualLink || Model.IsResolved;
    public bool CanTakeAction => !Model.IsResolved && Model.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop);
    public string ActionButtonLabel => IsTwoWayTallyMode && Model.Status == LedgerMatchStatus.MissingInStatement
        ? "Inspect / Import"
        : Model.Status switch
        {
            LedgerMatchStatus.CrossLedgerAlert => "Re-Map",
            LedgerMatchStatus.MissingInTally => "Sync to Tally",
            LedgerMatchStatus.TallyAahMismatch => Model.AahEntries.Count == 0 ? "Import / Map" : "Inspect / Fix",
            LedgerMatchStatus.MissingInStatement => "Alter / Fix",
            LedgerMatchStatus.MissingInBooks => "Create / Map",
            _ => "Fix / Voucher"
        };
}

public sealed class DailyBalanceDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required DailyBalanceComparisonRow Model { get; init; }
    public bool IsTwoWayTallyMode { get; init; }
    public string DateText => Model.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public bool IsOpeningRow =>
        Model.StatementDebit == 0m && Model.StatementCredit == 0m &&
        Model.AahDebit == 0m && Model.AahCredit == 0m &&
        Model.TallyDebit == 0m && Model.TallyCredit == 0m &&
        Model.Note.Contains("Opening", StringComparison.OrdinalIgnoreCase);
    public string StatementMovementText => IsOpeningRow
        ? "Opening B/F"
        : $"Dr {Model.StatementDebit.ToString("N2", IndianCulture)} / Cr {Model.StatementCredit.ToString("N2", IndianCulture)}";
    public string AahMovementText => IsOpeningRow
        ? "Opening B/F"
        : $"Dr {Model.AahDebit.ToString("N2", IndianCulture)} / Cr {Model.AahCredit.ToString("N2", IndianCulture)}";
    public string TallyMovementText => IsOpeningRow
        ? "Opening B/F"
        : $"Dr {Model.TallyDebit.ToString("N2", IndianCulture)} / Cr {Model.TallyCredit.ToString("N2", IndianCulture)}";
    public string StatementBalanceText => LedgerBalanceTextFormatter.FormatSigned(Model.StatementRunningBalance);
    public string AahBalanceText => LedgerBalanceTextFormatter.FormatSigned(Model.AahRunningBalance);
    public string TallyBalanceText => LedgerBalanceTextFormatter.FormatSigned(Model.TallyRunningBalance);
    public string DiffVsStmtText
    {
        get
        {
            var diff = IsTwoWayTallyMode ? Model.StatementVsTallyDifference : Model.DifferenceVsStatement;
            return Math.Abs(diff) < 0.01m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(diff);
        }
    }
    public string AahVsTallyText => Math.Abs(Model.AahVsTallyDifference) < 0.01m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(Model.AahVsTallyDifference);
    public string StatusCategory => IsTwoWayTallyMode
        ? (Math.Abs(Model.StatementVsTallyDifference) < 0.05m ? "Green" : "Red")
        : (Math.Abs(Model.DifferenceVsStatement) < 0.05m && Math.Abs(Model.AahVsTallyDifference) < 0.05m ? "Green" : "Red");
    public string StatusBadge => StatusCategory == "Green" ? "DAILY MATCHED" : "VARIANCE";
    public string Note => Model.Note;
}

public sealed class MonthlyClosingDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required MonthlyClosingVerificationRow Model { get; init; }
    public bool IsTwoWayTallyMode { get; init; }
    public string MonthLabel => Model.MonthLabel;
    public string StatementOpeningText => LedgerBalanceTextFormatter.FormatSigned(Model.StatementOpening);
    public string StatementMovementText => $"Dr {Model.StatementDebit.ToString("N2", IndianCulture)} / Cr {Model.StatementCredit.ToString("N2", IndianCulture)}";
    public string StatementClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.StatementClosing);
    public string AahOpeningText => LedgerBalanceTextFormatter.FormatSigned(Model.AahOpening);
    public string AahMovementText => $"Dr {Model.AahDebit.ToString("N2", IndianCulture)} / Cr {Model.AahCredit.ToString("N2", IndianCulture)}";
    public string AahClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.AahClosing);
    public string TallyOpeningText => LedgerBalanceTextFormatter.FormatSigned(Model.TallyOpening);
    public string TallyMovementText => $"Dr {Model.TallyDebit.ToString("N2", IndianCulture)} / Cr {Model.TallyCredit.ToString("N2", IndianCulture)}";
    public string TallyClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.TallyClosing);
    public string StatusBadge => Model.StatusBadge;
    public string StatusCategory => IsTwoWayTallyMode
        ? (Model.ClosingMatchedBetweenStmtAndTally
            ? "Green"
            : (Model.DateVarianceBetweenStmtAndTallyOnly || Model.MovementMatchedBetweenStmtAndTally ? "Amber" : "Red"))
        : (Model.ClosingMatchedBetweenStmtAndAah && Model.TallyMatchesAah
            ? "Green"
            : (Model.DateVarianceOnly || Model.MovementMatchedBetweenStmtAndAah ? "Amber" : "Red"));
    public string Note => Model.Note;
}

public sealed class BridgeBucketDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required ReconciliationBridgeBucket Model { get; init; }
    public string Title => Model.Title;
    public string BucketName => Model.Bucket.ToString();
    public int EntryCount => Model.EntryCount;
    public string GrossDrCrText => $"Dr {Model.GrossDebit.ToString("N2", IndianCulture)} / Cr {Model.GrossCredit.ToString("N2", IndianCulture)}";
    public string SignedDeltaText => LedgerBalanceTextFormatter.FormatSigned(Model.SignedAdjustmentDelta);
    public string SuggestedActionText => Model.SuggestedAction.ToString();
    public string SuggestedContraLedger => string.IsNullOrWhiteSpace(Model.SuggestedContraLedger) ? "(Select Counter Ledger)" : Model.SuggestedContraLedger;
    public string StatusText => Model.IsResolved ? "Resolved" : "Pending";
    public bool CanResolve => !Model.IsResolved;
}

public sealed class PeriodClusterDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required PeriodEntryCluster Model { get; init; }
    public string DisplayName => Model.DisplayName;
    public int EntryCount => Model.EntryCount;
    public string TotalDrCrText => $"Dr {Model.TotalBookDebit.ToString("N2", IndianCulture)} / Cr {Model.TotalBookCredit.ToString("N2", IndianCulture)}";
    public string NetSignedText => LedgerBalanceTextFormatter.FormatSigned(Model.NetSignedAmount);
    public string SuggestedContraLedger => string.IsNullOrWhiteSpace(Model.SuggestedContraLedger) ? "(Select Counter Ledger)" : Model.SuggestedContraLedger;
    public string SampleNarration => Model.SampleNarration;
}

public sealed partial class LedgerVerificationViewModel : PageViewModel, IDisposable
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    private readonly ActiveClientContext _clientContext;
    private readonly IPartyLedgerVerificationService _verificationService;
    private readonly IPartyLedgerBookSource _bookSource;
    private readonly ILedgerVerificationRepository _verificationRepository;
    private readonly IPartyVoucherActionService _actionService;
    private readonly IPartyReconciliationWorkbookExporter _workbookExporter;
    private readonly AccountingLiveChangeHub _liveChangeHub;
    private readonly Func<long, string, IReadOnlyDictionary<string, string>>? _partyGstinLookupProvider;
    private readonly Func<bool> _canWriteProvider;
    private readonly Action<string, long, string?, string?>? _navigateToVoucherModule;
    private readonly Action<string>? _openLedgerMasterForParty;

    private TallyLiveConnectionCoordinator? _tallyCoordinator;
    private PartyVerificationOverviewRow? _selectedParty;
    private string _selectedPartyName = string.Empty;
    private string _partySearchText = string.Empty;
    private string _statementFilePath = string.Empty;
    private bool _statementFileExists;
    private StatementPerspectiveChoice _selectedPerspective;
    private LedgerVerificationResult? _currentResult;
    private bool _isBusy;
    private string _statusMessage = "Select a Party Ledger and upload its PDF / Excel / CSV / Scanned Statement to run 3-Way Verification.";
    private bool _isTallyLiveConnected;
    private string _tallyLiveStatusText = "Checking Tally link…";
    private string _lastLiveRefreshText = "Awaiting live sync";
    private int _selectedTabIndex;
    private string _lineFilterMode = "All";
    private string _lineSideFilter = "All Sides";
    private string _lineSearchText = string.Empty;
    private string _filteredLineCountText = "-";
    private bool _isBackgroundTallySyncRunning;
    private string _backgroundTallySyncText = string.Empty;
    private int _liveReconcileVersion;
    private string _lastAppliedTallyAuthoritySignature = string.Empty;
    private bool _suppressPartySelectionReload;
    private bool _suppressPerspectiveReload;
    private bool _syncingVoucherTypeSide;
    private bool _isPageActive;
    private bool _isDirty = true;
    private bool _pendingLiveRefreshAfterModal;
    private bool _pendingLiveRefreshAfterBusy;
    private long _preparedClientId;
    private string _preparedFinancialYear = string.Empty;
    private string? _pendingOpenPartyName;
    private string? _pendingOpenStatementPath;
    private volatile bool _isInternalPublish;
    private CancellationTokenSource? _liveDebounceCts;

    // Direct Action & Voucher Creator modal state
    private bool _isActionModalOpen;
    private string _actionTitle = string.Empty;
    private string _actionSubtitle = string.Empty;
    private ActionKindChoice? _selectedActionKind;
    private string _selectedVoucherType = "Journal";
    private DateTime _actionDate = DateTime.Today;
    private decimal _actionAmount;
    private decimal _batchNetTotalAmount;
    private bool _counterIsDebit = true;
    private bool _allowCrossSideLedgers;
    private string _counterLedgerSearchText = string.Empty;
    private LedgerMasterSummaryItem? _selectedCounterLedger;
    private bool _createNewCounterLedger;
    private string _newCounterLedgerName = string.Empty;
    private string _newCounterLedgerGroup = "Indirect Expenses";
    private string _actionReference = string.Empty;
    private string _rawNarration = string.Empty;
    private bool _propagateToRelatedEntries = true;
    private bool _consolidateBatch;
    private bool _learnRuleOnApply = true;
    private bool _queueOrExportToTally;
    private bool _isCrossSideConfirmationVisible;
    private string _crossSideWarningText = string.Empty;
    private string _actionErrorMessage = string.Empty;
    private string _counterLedgerSelectionHint = string.Empty;
    private string _previewTotalDebitText = "0.00";
    private string _previewTotalCreditText = "0.00";
    private DiscrepancyBucketKind _actionBucket = DiscrepancyBucketKind.OtherDifference;
    private string _actionClusterKey = string.Empty;
    private string _actionSampleRemarks = string.Empty;
    private string _actionSuggestedContraLedger = string.Empty;
    private ReconciliationBridgeBucket? _actionSourceBucket;
    private CrossLedgerCandidateEntry? _bankRemapTarget;
    private List<LedgerVerificationLineMatch> _actionTargetLines = [];
    private List<LedgerVerificationLineMatch> _relatedClusterLines = [];
    private List<PartyVerificationOverviewRow> _allPartyCatalog = [];
    private bool _disposed;

    public LedgerVerificationViewModel(
        ActiveClientContext clientContext,
        IPartyLedgerVerificationService verificationService,
        IPartyLedgerBookSource bookSource,
        ILedgerVerificationRepository verificationRepository,
        IPartyVoucherActionService actionService,
        IPartyReconciliationWorkbookExporter workbookExporter,
        AccountingLiveChangeHub liveChangeHub,
        Func<long, string, IReadOnlyDictionary<string, string>>? partyGstinLookupProvider = null,
        Func<bool>? canWriteProvider = null,
        Action<string, long, string?, string?>? navigateToVoucherModule = null,
        Action<string>? openLedgerMasterForParty = null)
        : base("Ledger Verification", "3-Way Statement ↔ AAH Books ↔ Tally XML Verification, Whole-Period Mapping & Direct Voucher Creator")
    {
        _clientContext = clientContext;
        _verificationService = verificationService;
        _bookSource = bookSource;
        _verificationRepository = verificationRepository;
        _actionService = actionService;
        _workbookExporter = workbookExporter;
        _liveChangeHub = liveChangeHub;
        _partyGstinLookupProvider = partyGstinLookupProvider;
        _canWriteProvider = canWriteProvider ?? (() => !NetworkClientRuntime.IsNetworkClient);
        _navigateToVoucherModule = navigateToVoucherModule;
        _openLedgerMasterForParty = openLedgerMasterForParty;

        PerspectiveOptions =
        [
            new StatementPerspectiveChoice(StatementPerspective.Auto, "Auto-Detect Perspective"),
            new StatementPerspectiveChoice(StatementPerspective.VendorMirror, "Party Statement (Vendor/Customer Mirror)"),
            new StatementPerspectiveChoice(StatementPerspective.DirectBooks, "Client Tally Ledger Orientation")
        ];
        _selectedPerspective = PerspectiveOptions[0];

        ActionKindOptions.ReplaceRange(
        [
            new ActionKindChoice(DirectVoucherActionKind.JournalVoucher, "Create Journal Voucher"),
            new ActionKindChoice(DirectVoucherActionKind.CashOrPaymentReceipt, "Create Cash Payment / Receipt"),
            new ActionKindChoice(DirectVoucherActionKind.PurchaseOrDebitNote, "Create Purchase / Debit Note"),
            new ActionKindChoice(DirectVoucherActionKind.SalesOrCreditNote, "Create Sales / Credit Note")
        ]);
        _selectedActionKind = ActionKindOptions[0];
        VoucherTypeOptions.ReplaceRange(["Journal"]);

        RefreshPartiesCommand = new AsyncRelayCommand(RefreshLiveAsync, () => !IsBusy);
        BrowseAndVerifyCommand = new AsyncRelayCommand(
            BrowseAndVerifyAsync,
            () => !IsBusy && CanWriteData && _clientContext.CurrentClient is not null && (SelectedParty is not null || _allPartyCatalog.Count > 0));
        ReVerifyCommand = new AsyncRelayCommand(
            ReVerifyCurrentAsync,
            () => !IsBusy && CanWriteData && SelectedParty is not null && _statementFileExists);
        OpenStatementFileCommand = new RelayCommand(OpenStatementFile, () => CanOpenStatementFile);
        ExportWorkbookCommand = new AsyncRelayCommand(
            ExportWorkbookAsync,
            () => !IsBusy && _currentResult is not null);
        ClearLineFiltersCommand = new RelayCommand(ClearLineFilters, () => HasActiveResult);

        SetLineFilterCommand = new ObjectActionCommand(param =>
        {
            if (param is string mode && !string.IsNullOrWhiteSpace(mode))
            {
                LineFilterMode = mode;
            }
        });

        OpenActionForLineCommand = new ObjectActionCommand(
            param =>
            {
                if (param is LedgerLineMatchDisplayRow row)
                    HandlePrimaryActionForRow(row);
            },
            param => !IsBusy && CanWriteData && param is LedgerLineMatchDisplayRow row && row.CanTakeAction);

        OpenActionForBucketCommand = new ObjectActionCommand(
            param =>
            {
                if (param is BridgeBucketDisplayRow bucket && !bucket.Model.IsResolved && _currentResult is not null)
                {
                    var matchedLines = _currentResult.LineMatches
                        .Where(l => bucket.Model.RowKeys.Contains(l.RowKey, StringComparer.OrdinalIgnoreCase))
                        .ToList();
                    OpenDirectActionForLines(matchedLines, bucket.Model);
                }
            },
            param => !IsBusy && CanWriteData && param is BridgeBucketDisplayRow bucket && !bucket.Model.IsResolved && _currentResult is not null);

        OpenActionForClusterCommand = new ObjectActionCommand(
            param =>
            {
                if (param is PeriodClusterDisplayRow cluster && _currentResult is not null)
                {
                    var matchedLines = _currentResult.LineMatches
                        .Where(l => cluster.Model.RowKeys.Contains(l.RowKey, StringComparer.OrdinalIgnoreCase))
                        .ToList();
                    OpenDirectActionForLines(matchedLines, null, cluster.Model);
                }
            },
            param => !IsBusy && CanWriteData && param is PeriodClusterDisplayRow && _currentResult is not null);

        DeleteFormatProfileCommand = new ObjectActionCommand(
            param =>
            {
                if (param is PartyStatementFormatProfile profile)
                    _ = DeleteFormatProfileAsync(profile);
            },
            param => CanWriteData && !IsBusy && param is PartyStatementFormatProfile { PersistentId: > 0 });

        DeleteNarrationRuleCommand = new ObjectActionCommand(
            param =>
            {
                if (param is PartyStatementNarrationRule rule)
                    _ = DeleteNarrationRuleAsync(rule);
            },
            param => CanWriteData && !IsBusy && param is PartyStatementNarrationRule { PersistentId: > 0 });

        SelectOverviewPartyCommand = new ObjectActionCommand(
            param =>
            {
                if (param is PartyVerificationOverviewRow row)
                {
                    SelectedParty = row;
                    SelectedTabIndex = 0;
                }
            },
            param => !IsBusy && param is PartyVerificationOverviewRow);

        CloseActionModalCommand = new RelayCommand(() => CloseActionModal());
        ApplyDirectActionCommand = new AsyncRelayCommand(
            () => ExecuteDirectActionAsync(confirmCrossSide: false),
            CanExecuteApplyDirectAction);
        ConfirmCrossSideAndApplyCommand = new AsyncRelayCommand(
            () => ExecuteDirectActionAsync(confirmCrossSide: true),
            CanExecuteConfirmCrossSide);
        CancelCrossSideConfirmationCommand = new RelayCommand(() =>
        {
            IsCrossSideConfirmationVisible = false;
            CrossSideWarningText = string.Empty;
        });

        _liveChangeHub.Changed += OnLiveChange;
        _clientContext.PropertyChanged += OnClientContextPropertyChanged;
        VoucherBeingPolicyRuntime.Changed += OnVoucherBeingPolicyChanged;
        InitializeWorkspaceExtensions();
    }

    public IReadOnlyList<StatementPerspectiveChoice> PerspectiveOptions { get; }
    public BulkObservableCollection<ActionKindChoice> ActionKindOptions { get; } = [];
    public BulkObservableCollection<string> VoucherTypeOptions { get; } = [];

    public BulkObservableCollection<PartyVerificationOverviewRow> PartyCatalog { get; } = [];
    public BulkObservableCollection<LedgerLineMatchDisplayRow> FilteredLineMatches { get; } = [];
    public BulkObservableCollection<DailyBalanceDisplayRow> DailyRows { get; } = [];
    public BulkObservableCollection<MonthlyClosingDisplayRow> MonthlyRows { get; } = [];
    public BulkObservableCollection<BridgeBucketDisplayRow> BridgeBuckets { get; } = [];
    public BulkObservableCollection<PeriodClusterDisplayRow> PeriodClusters { get; } = [];
    public BulkObservableCollection<PartyStatementFormatProfile> SavedFormatProfiles { get; } = [];
    public BulkObservableCollection<PartyStatementNarrationRule> SavedNarrationRules { get; } = [];
    public BulkObservableCollection<LedgerMasterSummaryItem> CounterLedgerOptions { get; } = [];
    public BulkObservableCollection<string> NewLedgerGroupOptions { get; } = [];
    public IReadOnlyList<string> LineSideFilterOptions { get; } = ["All Sides", "Debit (Dr)", "Credit (Cr)"];
    public BulkObservableCollection<DirectVoucherLineDraft> LiveDrCrPreview { get; } = [];
    public BulkObservableCollection<BatchPreviewEntryRow> BatchEntriesPreview { get; } = [];

    public AsyncRelayCommand RefreshPartiesCommand { get; }
    public AsyncRelayCommand BrowseAndVerifyCommand { get; }
    public AsyncRelayCommand ReVerifyCommand { get; }
    public RelayCommand OpenStatementFileCommand { get; }
    public AsyncRelayCommand ExportWorkbookCommand { get; }
    public RelayCommand ClearLineFiltersCommand { get; }
    public ObjectActionCommand SetLineFilterCommand { get; }
    public ObjectActionCommand OpenActionForLineCommand { get; }
    public ObjectActionCommand OpenActionForBucketCommand { get; }
    public ObjectActionCommand OpenActionForClusterCommand { get; }
    public ObjectActionCommand DeleteFormatProfileCommand { get; }
    public ObjectActionCommand DeleteNarrationRuleCommand { get; }
    public ObjectActionCommand SelectOverviewPartyCommand { get; }
    public ICommand CloseActionModalCommand { get; }
    public AsyncRelayCommand ApplyDirectActionCommand { get; }
    public AsyncRelayCommand ConfirmCrossSideAndApplyCommand { get; }
    public ICommand CancelCrossSideConfirmationCommand { get; }

    public bool CanWriteData => _canWriteProvider();
    public bool IsNotBusy => !IsBusy;

    public void AttachTallyCoordinator(TallyLiveConnectionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        if (ReferenceEquals(_tallyCoordinator, coordinator))
            return;
        if (_tallyCoordinator is not null)
        {
            _tallyCoordinator.Changed -= OnTallyCoordinatorChanged;
            _tallyCoordinator.AuthoritySynchronized -= OnTallyAuthoritySynchronized;
        }

        _tallyCoordinator = coordinator;
        _tallyCoordinator.Changed += OnTallyCoordinatorChanged;
        _tallyCoordinator.AuthoritySynchronized += OnTallyAuthoritySynchronized;
        UpdateTallyStatusFromCoordinator();

        if (_clientContext.CurrentClient is not null)
        {
            var currentSignature = BuildTallyAuthoritySignature();
            if (!string.Equals(currentSignature, _lastAppliedTallyAuthoritySignature, StringComparison.Ordinal))
            {
                if (!_isPageActive)
                    _isDirty = true;
                else if (IsActionModalOpen)
                    _pendingLiveRefreshAfterModal = true;
                else if (IsBusy || _tallyCoordinator.IsBusy)
                    _pendingLiveRefreshAfterBusy = true;
                else
                    ScheduleDebouncedLiveRefresh(delayMs: 250);
            }
        }
    }

    public PartyVerificationOverviewRow? SelectedParty
    {
        get => _selectedParty;
        set
        {
            if (SetProperty(ref _selectedParty, value))
            {
                _selectedPartyName = value?.PartyLedgerName ?? string.Empty;
                OnPropertyChanged(nameof(SelectedPartyName));
                if (!_suppressPartySelectionReload)
                {
                    _suppressPerspectiveReload = true;
                    try
                    {
                        _selectedPerspective = PerspectiveOptions[0];
                        OnPropertyChanged(nameof(SelectedPerspective));
                    }
                    finally
                    {
                        _suppressPerspectiveReload = false;
                    }

                    if (value is not null && !string.IsNullOrWhiteSpace(value.LastStatementFile) && File.Exists(value.LastStatementFile))
                    {
                        StatementFilePath = value.LastStatementFile;
                    }
                    else
                    {
                        StatementFilePath = string.Empty;
                    }

                    if (value is not null)
                        _ = LoadSavedSnapshotAndReconcileAsync(value.PartyLedgerName);
                    else
                        ClearCurrentResult();

                    if (_currentResult is null)
                        NotifyResultSummaryProperties();
                }
                BrowseAndVerifyCommand.RaiseCanExecuteChanged();
                ReVerifyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedPartyName => _selectedPartyName;

    public string PartySearchText
    {
        get => _partySearchText;
        set
        {
            if (SetProperty(ref _partySearchText, value))
            {
                ApplyPartyCatalogFilter();
            }
        }
    }

    public string StatementFilePath
    {
        get => _statementFilePath;
        set
        {
            var normalized = value ?? string.Empty;
            if (SetProperty(ref _statementFilePath, normalized))
            {
                _statementFileExists = !string.IsNullOrWhiteSpace(normalized) && File.Exists(normalized);
                OnPropertyChanged(nameof(StatementFileName));
                OnPropertyChanged(nameof(CanOpenStatementFile));
                ReVerifyCommand.RaiseCanExecuteChanged();
                OpenStatementFileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanOpenStatementFile => _statementFileExists && !string.IsNullOrWhiteSpace(StatementFilePath);

    public string StatementFileName => string.IsNullOrWhiteSpace(StatementFilePath)
        ? "No statement loaded"
        : Path.GetFileName(StatementFilePath);

    public StatementPerspectiveChoice SelectedPerspective
    {
        get => _selectedPerspective;
        set
        {
            if (SetProperty(ref _selectedPerspective, value) && value is not null && !_suppressPerspectiveReload)
            {
                if (_isPageActive && !IsBusy && CanWriteData && SelectedParty is not null && _statementFileExists)
                {
                    _ = ReVerifyCurrentAsync();
                }
                else if (SelectedParty is not null && _currentResult is not null)
                {
                    StatusMessage = $"Perspective changed to '{value.Label}'. Click 'Re-Verify' or upload the statement file to re-parse.";
                }
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                RaiseAllCommandCanExecuteChanged();
                if (!value &&
                    _pendingLiveRefreshAfterBusy &&
                    _isPageActive &&
                    !_disposed &&
                    !IsActionModalOpen &&
                    !IsVoucherInspectorOpen &&
                    _tallyCoordinator is not { IsBusy: true })
                {
                    _pendingLiveRefreshAfterBusy = false;
                    ScheduleDebouncedLiveRefresh(delayMs: 150);
                }
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsTallyLiveConnected
    {
        get => _isTallyLiveConnected;
        private set => SetProperty(ref _isTallyLiveConnected, value);
    }

    public string TallyLiveStatusText
    {
        get => _tallyLiveStatusText;
        private set => SetProperty(ref _tallyLiveStatusText, value);
    }

    public string LastLiveRefreshText
    {
        get => _lastLiveRefreshText;
        private set => SetProperty(ref _lastLiveRefreshText, value);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public string LineFilterMode
    {
        get => _lineFilterMode;
        set
        {
            if (SetProperty(ref _lineFilterMode, value))
            {
                ApplyLineMatchFilter();
            }
        }
    }

    public string LineSideFilter
    {
        get => _lineSideFilter;
        set
        {
            if (SetProperty(ref _lineSideFilter, value ?? "All Sides"))
            {
                ApplyLineMatchFilter();
            }
        }
    }

    public string LineSearchText
    {
        get => _lineSearchText;
        set
        {
            if (SetProperty(ref _lineSearchText, value))
            {
                ApplyLineMatchFilter();
            }
        }
    }

    public string FilteredLineCountText
    {
        get => _filteredLineCountText;
        private set => SetProperty(ref _filteredLineCountText, value);
    }

    public bool IsBackgroundTallySyncRunning
    {
        get => _isBackgroundTallySyncRunning;
        private set => SetProperty(ref _isBackgroundTallySyncRunning, value);
    }

    public string BackgroundTallySyncText
    {
        get => _backgroundTallySyncText;
        private set => SetProperty(ref _backgroundTallySyncText, value);
    }

    public bool HasActiveResult => _currentResult is not null;

    public string CompanyCaption => _clientContext.CurrentClient is { } c
        ? $"{(string.IsNullOrWhiteSpace(c.LegalName) ? c.ClientName : c.LegalName)}  •  FY {c.FinancialYear}"
        : "No Client Selected";

    public string DetectedFormatSummary => _currentResult?.Statement is { } s
        ? $"{s.SourceFormat} ({s.FormatProfile.DisplayName})  •  {s.Perspective}  •  {s.Lines.Count.ToString("N0", IndianCulture)} line(s)  •  Confidence {s.FormatProfile.LastConfidence:P0}"
        : "Awaiting PDF / Excel / CSV / Scan";

    public string StatementClosingText => _currentResult is not null
        ? LedgerBalanceTextFormatter.FormatSigned(_currentResult.StatementClosingBalance)
        : "0.00";

    public string AahClosingText => _currentResult is not null
        ? LedgerBalanceTextFormatter.FormatSigned(_currentResult.AahClosingBalance)
        : SelectedParty is not null
            ? LedgerBalanceTextFormatter.FormatSigned(SelectedParty.AahClosingBalance)
            : "0.00";

    public string TallyClosingText => _currentResult is not null
        ? LedgerBalanceTextFormatter.FormatSigned(_currentResult.TallyClosingBalance)
        : SelectedParty is not null
            ? LedgerBalanceTextFormatter.FormatSigned(SelectedParty.TallyClosingBalance)
            : "0.00";

    public string StatementVsAahDiffText
    {
        get
        {
            if (_currentResult is null) return "-";
            var diff = _currentResult.StatementClosingBalance - _currentResult.AahClosingBalance;
            return Math.Abs(diff) < 0.01m
                ? "Stmt ↔ AAH: Exact Match (0.00)"
                : $"Stmt − AAH: {LedgerBalanceTextFormatter.FormatSigned(diff)}";
        }
    }

    public bool HasStatementVsAahDiff =>
        _currentResult is not null && Math.Abs(_currentResult.StatementClosingBalance - _currentResult.AahClosingBalance) >= 0.01m;

    public string StatementVsTallyDiffText
    {
        get
        {
            if (_currentResult is null) return "-";
            var diff = _currentResult.StatementClosingBalance - _currentResult.TallyClosingBalance;
            return Math.Abs(diff) < 0.01m
                ? "Stmt ↔ Tally: Exact Match (0.00)"
                : $"Stmt − Tally: {LedgerBalanceTextFormatter.FormatSigned(diff)}";
        }
    }

    public bool HasStatementVsTallyDiff =>
        _currentResult is not null && Math.Abs(_currentResult.StatementClosingBalance - _currentResult.TallyClosingBalance) >= 0.01m;

    public string TallyVsAahStatusText
    {
        get
        {
            if (_currentResult is null)
            {
                if (SelectedParty is null)
                    return "-";
                var selectedDrift = SelectedParty.TallyClosingBalance - SelectedParty.AahClosingBalance;
                return Math.Abs(selectedDrift) < 0.01m
                    ? "Tally ↔ AAH Exact Match (0.00)"
                    : $"Tally Drift: {LedgerBalanceTextFormatter.FormatSigned(selectedDrift)}";
            }
            var drift = _currentResult.TallyClosingBalance - _currentResult.AahClosingBalance;
            return Math.Abs(drift) < 0.01m
                ? "Tally ↔ AAH Exact Match (0.00)"
                : $"Tally Drift: {LedgerBalanceTextFormatter.FormatSigned(drift)}";
        }
    }

    public string UnexplainedDifferenceText => _currentResult is not null
        ? (Math.Abs(_currentResult.UnexplainedDifference) < 0.01m
            ? "0.00 (100% Bridged)"
            : LedgerBalanceTextFormatter.FormatSigned(_currentResult.UnexplainedDifference))
        : "0.00";

    public bool IsZeroUnexplained => _currentResult is not null && Math.Abs(_currentResult.UnexplainedDifference) < 0.01m;

    public string MatchedCountText => _currentResult is null
        ? "0"
        : (_currentResult.Matched3WayCount + _currentResult.MatchedRoundingCount).ToString("N0", IndianCulture);

    public string ContraLoopCountText => _currentResult is null ? "0" : _currentResult.ContraLoopCount.ToString("N0", IndianCulture);
    public string CrossLedgerCountText => _currentResult is null ? "0" : _currentResult.CrossLedgerAlertCount.ToString("N0", IndianCulture);
    public string ActionRequiredCountText => _currentResult is null ? "0" : _currentResult.ActionRequiredCount.ToString("N0", IndianCulture);

    public string SecurityDepositCompareText
    {
        get
        {
            if (_currentResult is null) return "-";
            var stmtSd = _currentResult.Statement.SecurityDepositAmount;
            if (!stmtSd.HasValue && _currentResult.SecurityDepositBooksBalance == 0m)
                return "No SPL Security Deposit detected";
            return $"Stmt SD: {(stmtSd?.ToString("N2", IndianCulture) ?? "0.00")}  |  Books ({_currentResult.SecurityDepositBooksLedger}): {LedgerBalanceTextFormatter.FormatSigned(_currentResult.SecurityDepositBooksBalance)}";
        }
    }

    // =========================================================================
    // Direct Action Modal Properties
    // =========================================================================

    private List<LedgerVerificationLineMatch> ActiveBatchLines =>
        PropagateToRelatedEntries && _relatedClusterLines.Count > 0
            ? _relatedClusterLines
            : _actionTargetLines;

    public int ActiveBatchLineCount => ActiveBatchLines.Count;

    public bool IsVoucherFieldsVisible =>
        SelectedActionKind?.Value is not (DirectVoucherActionKind.BankLedgerRemap
            or DirectVoucherActionKind.SyncToTally
            or DirectVoucherActionKind.ManualLinkVoucher);

    public bool IsMultiVoucherIndividualMode =>
        IsVoucherFieldsVisible && !UseMultiLineSplitJournal && ActiveBatchLineCount > 1 && !ConsolidateBatch;

    public bool IsAmountEditable => !IsMultiVoucherIndividualMode && !UseMultiLineSplitJournal;

    public string AmountFieldLabel => IsMultiVoucherIndividualMode
        ? "This Entry Amount (INR)"
        : (ConsolidateBatch && ActiveBatchLineCount > 1 ? "Consolidated Total (INR)" : "Amount (INR)");

    public bool CanPropagateBatch => IsVoucherFieldsVisible && !UseMultiLineSplitJournal && _relatedClusterLines.Count > 1;
    public bool CanConsolidateBatch => IsVoucherFieldsVisible && !UseMultiLineSplitJournal && ActiveBatchLineCount > 1;
    public bool IsBatchEntriesPreviewVisible => IsMultiVoucherIndividualMode && BatchEntriesPreview.Count > 0;
    public bool ShowQueueToTallyOption =>
        SelectedActionKind?.Value is not (DirectVoucherActionKind.SyncToTally or DirectVoucherActionKind.ManualLinkVoucher);
    public bool ShowPreviewTotalsBar => IsVoucherFieldsVisible && LiveDrCrPreview.Count > 0;
    public bool HasLiveDrCrPreview => LiveDrCrPreview.Count > 0;

    public string LivePreviewHeaderText => SelectedActionKind?.Value switch
    {
        DirectVoucherActionKind.ManualLinkVoucher => "Manual Pairing Effect (Persisted Across Live Syncs)",
        DirectVoucherActionKind.SyncToTally => "Existing AAH Voucher(s) Queued for Tally Sync",
        DirectVoucherActionKind.BankLedgerRemap => "Bank / Cash / Journal Ledger Re-Mapping Effect",
        _ when IsMultiVoucherIndividualMode => $"Sample Voucher Accounting Effect (1st of {ActiveBatchLineCount} Entries — Verify Before Posting)",
        _ => "Live Accounting Effect Preview (Verify Before Posting)"
    };

    public string ApplyButtonLabel => SelectedActionKind?.Value switch
    {
        DirectVoucherActionKind.ManualLinkVoucher => "Link Voucher",
        DirectVoucherActionKind.SyncToTally => "Sync to Tally",
        DirectVoucherActionKind.BankLedgerRemap => "Re-Map Entry",
        _ when UseMultiLineSplitJournal => "Create Split Journal",
        _ when IsMultiVoucherIndividualMode => $"Create {ActiveBatchLineCount} Vouchers",
        _ => "Apply & Process"
    };

    public bool IsActionModalOpen
    {
        get => _isActionModalOpen;
        private set
        {
            if (SetProperty(ref _isActionModalOpen, value))
            {
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ActionTitle { get => _actionTitle; private set => SetProperty(ref _actionTitle, value); }
    public string ActionSubtitle { get => _actionSubtitle; private set => SetProperty(ref _actionSubtitle, value); }

    public ActionKindChoice? SelectedActionKind
    {
        get => _selectedActionKind;
        set
        {
            if (SetProperty(ref _selectedActionKind, value) && value is not null)
            {
                UpdateVoucherTypeOptionsForActionKind(value.Value);
                IsCrossSideConfirmationVisible = false;
                CrossSideWarningText = string.Empty;
                ActionErrorMessage = string.Empty;

                if (IsActionModalOpen)
                {
                    if (IsVoucherFieldsVisible)
                    {
                        if (CounterLedgerOptions.Count == 0)
                            ReloadCounterLedgerOptions();
                        if (_selectedCounterLedger is null)
                        {
                            var fy = _clientContext.CurrentClient?.FinancialYear ?? string.Empty;
                            var bestMatch = FindBestMatchingCounterLedger(_actionSuggestedContraLedger, _actionBucket, fy);
                            if (bestMatch is not null)
                            {
                                _selectedCounterLedger = bestMatch;
                                OnPropertyChanged(nameof(SelectedCounterLedger));
                            }
                        }
                    }
                    RebuildBatchEntriesPreview();
                    OnActionKindChangedExtension(value.Value);
                }

                UpdateCounterLedgerSelectionHint();
                RebuildLiveDrCrPreview();
                NotifyModalLayoutProperties();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedVoucherType
    {
        get => _selectedVoucherType;
        set
        {
            if (SetProperty(ref _selectedVoucherType, value))
            {
                if (!_syncingVoucherTypeSide && SelectedActionKind is not null)
                {
                    bool? expectedCounterIsDebit = SelectedActionKind.Value switch
                    {
                        DirectVoucherActionKind.CashOrPaymentReceipt => value.Equals("Receipt", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : value.Equals("Payment", StringComparison.OrdinalIgnoreCase) ? false : null,
                        DirectVoucherActionKind.PurchaseOrDebitNote => value.Equals("Purchase", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : value.Equals("Debit Note", StringComparison.OrdinalIgnoreCase) ? false : null,
                        DirectVoucherActionKind.SalesOrCreditNote => value.Equals("Credit Note", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : value.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? false : null,
                        _ => null
                    };
                    if (expectedCounterIsDebit.HasValue && _counterIsDebit != expectedCounterIsDebit.Value)
                    {
                        _syncingVoucherTypeSide = true;
                        try
                        {
                            CounterIsDebit = expectedCounterIsDebit.Value;
                        }
                        finally
                        {
                            _syncingVoucherTypeSide = false;
                        }
                    }
                }

                OnPropertyChanged(nameof(EffectiveNarrationPreview));
                OnPropertyChanged(nameof(HasEffectiveNarrationPreview));
                OnPropertyChanged(nameof(BeingPolicyHint));
                RebuildLiveDrCrPreview();
            }
        }
    }

    public DateTime ActionDate
    {
        get => _actionDate;
        set => SetProperty(ref _actionDate, value);
    }

    public decimal ActionAmount
    {
        get => _actionAmount;
        set
        {
            if (SetProperty(ref _actionAmount, value))
            {
                ActionErrorMessage = string.Empty;
                OnPropertyChanged(nameof(BatchTargetSummary));
                RebuildLiveDrCrPreview();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public bool CounterIsDebit
    {
        get => _counterIsDebit;
        set
        {
            if (SetProperty(ref _counterIsDebit, value))
            {
                OnPropertyChanged(nameof(CounterIsCredit));
                OnPropertyChanged(nameof(DrCrSideBanner));
                IsCrossSideConfirmationVisible = false;
                CrossSideWarningText = string.Empty;
                ActionErrorMessage = string.Empty;

                if (!_syncingVoucherTypeSide && SelectedActionKind is not null)
                {
                    _syncingVoucherTypeSide = true;
                    try
                    {
                        SyncVoucherTypeForCurrentSide(SelectedActionKind.Value);
                    }
                    finally
                    {
                        _syncingVoucherTypeSide = false;
                    }
                }

                ReloadCounterLedgerOptions();
                if (!CreateNewCounterLedger && SelectedActionKind is not null)
                    _newCounterLedgerGroup = PickDefaultNewLedgerGroup(SelectedActionKind.Value, _counterIsDebit);
                OnPropertyChanged(nameof(NewCounterLedgerGroup));
                RebuildLiveDrCrPreview();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CounterIsCredit
    {
        get => !_counterIsDebit;
        set
        {
            if (value == _counterIsDebit)
                CounterIsDebit = !value;
        }
    }

    public bool AllowCrossSideLedgers
    {
        get => _allowCrossSideLedgers;
        set
        {
            if (SetProperty(ref _allowCrossSideLedgers, value))
            {
                OnPropertyChanged(nameof(DrCrSideBanner));
                IsCrossSideConfirmationVisible = false;
                CrossSideWarningText = string.Empty;
                ActionErrorMessage = string.Empty;
                ReloadCounterLedgerOptions();
            }
        }
    }

    public string DrCrSideBanner => CounterIsDebit
        ? (AllowCrossSideLedgers
            ? "Dr Side (Cross-Side Unlocked): Showing All Ledgers — cross-side selections trigger confirmation"
            : "Dr Side Strict Filter: Showing Expenses & Assets ledgers only")
        : (AllowCrossSideLedgers
            ? "Cr Side (Cross-Side Unlocked): Showing All Ledgers — cross-side selections trigger confirmation"
            : "Cr Side Strict Filter: Showing Liabilities & Incomes ledgers only");

    public string CounterLedgerSearchText
    {
        get => _counterLedgerSearchText;
        set
        {
            if (SetProperty(ref _counterLedgerSearchText, value))
            {
                ReloadCounterLedgerOptions();
            }
        }
    }

    public LedgerMasterSummaryItem? SelectedCounterLedger
    {
        get => _selectedCounterLedger;
        set
        {
            if (SetProperty(ref _selectedCounterLedger, value))
            {
                IsCrossSideConfirmationVisible = false;
                CrossSideWarningText = string.Empty;
                ActionErrorMessage = string.Empty;
                UpdateCounterLedgerSelectionHint();
                RebuildLiveDrCrPreview();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public bool CreateNewCounterLedger
    {
        get => _createNewCounterLedger;
        set
        {
            if (SetProperty(ref _createNewCounterLedger, value))
            {
                OnPropertyChanged(nameof(IsExistingCounterLedgerPickerVisible));
                if (value && string.IsNullOrWhiteSpace(NewCounterLedgerName) && !string.IsNullOrWhiteSpace(CounterLedgerSearchText))
                    NewCounterLedgerName = CounterLedgerSearchText.Trim();
                IsCrossSideConfirmationVisible = false;
                CrossSideWarningText = string.Empty;
                ActionErrorMessage = string.Empty;
                UpdateCounterLedgerSelectionHint();
                RebuildLiveDrCrPreview();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public bool IsExistingCounterLedgerPickerVisible => !CreateNewCounterLedger;

    public string NewCounterLedgerName
    {
        get => _newCounterLedgerName;
        set
        {
            if (SetProperty(ref _newCounterLedgerName, value ?? string.Empty))
            {
                ActionErrorMessage = string.Empty;
                UpdateCounterLedgerSelectionHint();
                RebuildLiveDrCrPreview();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public string NewCounterLedgerGroup
    {
        get => _newCounterLedgerGroup;
        set
        {
            if (SetProperty(ref _newCounterLedgerGroup, value ?? string.Empty))
            {
                IsCrossSideConfirmationVisible = false;
                CrossSideWarningText = string.Empty;
                RebuildLiveDrCrPreview();
            }
        }
    }

    public string ActionReference { get => _actionReference; set => SetProperty(ref _actionReference, value); }

    public string RawNarration
    {
        get => _rawNarration;
        set
        {
            if (SetProperty(ref _rawNarration, value))
            {
                OnPropertyChanged(nameof(EffectiveNarrationPreview));
                OnPropertyChanged(nameof(HasEffectiveNarrationPreview));
            }
        }
    }

    public string EffectiveNarrationPreview => VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(RawNarration, SelectedVoucherType);
    public bool HasEffectiveNarrationPreview => !string.IsNullOrWhiteSpace(EffectiveNarrationPreview);

    public string BeingPolicyHint => VoucherBeingPolicyRuntime.Current.IsEnabledForVoucherType(SelectedVoucherType)
        ? $"Settings 'Add Being' is ON for {SelectedVoucherType} → will post with 'Being ' prefix automatically."
        : $"Settings 'Add Being' is OFF for {SelectedVoucherType} → original statement narration pastes verbatim.";

    public bool PropagateToRelatedEntries
    {
        get => _propagateToRelatedEntries;
        set
        {
            if (SetProperty(ref _propagateToRelatedEntries, value))
            {
                RecalculateDirectActionBatchState();
            }
        }
    }

    public bool ConsolidateBatch
    {
        get => _consolidateBatch;
        set
        {
            if (SetProperty(ref _consolidateBatch, value))
            {
                RecalculateDirectActionBatchState();
            }
        }
    }

    public bool LearnRuleOnApply { get => _learnRuleOnApply; set => SetProperty(ref _learnRuleOnApply, value); }
    public bool QueueOrExportToTally { get => _queueOrExportToTally; set => SetProperty(ref _queueOrExportToTally, value); }

    public string BatchTargetSummary
    {
        get
        {
            if (SelectedActionKind?.Value == DirectVoucherActionKind.ManualLinkVoucher)
            {
                return SelectedManualLinkCandidate is { } cand
                    ? $"Will link statement line to {cand.SourceSystem} {cand.DisplayDoc} ({cand.DateText}, {cand.AmountText}) — persisted across live syncs."
                    : "Select an unmatched AAH or Tally voucher below to manually pair with this statement line.";
            }

            if (SelectedActionKind?.Value == DirectVoucherActionKind.SyncToTally)
            {
                return $"Will sync {Math.Max(1, ActiveBatchLineCount)} existing AAH voucher(s) to Tally without creating duplicate AAH entries.";
            }

            if (SelectedActionKind?.Value == DirectVoucherActionKind.BankLedgerRemap)
            {
                var target = SelectedRemapCandidate ?? _bankRemapTarget;
                return target is not null
                    ? $"Will re-map existing [{target.SourceModule}] entry ({target.Date:dd-MM-yyyy}, {target.DisplaySummary}) from '{target.MappedLedgerName}' to '{SelectedPartyName}'."
                    : $"Search and select any Bank, Cash, or Journal entry above to re-map to '{SelectedPartyName}'.";
            }

            if (SelectedActionKind?.Value == DirectVoucherActionKind.JournalVoucher && UseMultiLineSplitJournal)
            {
                return $"Multi-Line Split Journal: {CustomSplitJournalLines.Count} line(s) · {CustomSplitBalanceStatusText}";
            }

            if (IsMultiVoucherIndividualMode)
            {
                return $"Will create {ActiveBatchLineCount} separate vouchers across FY (each with its own date, ref, narration & amount) · Total = ₹{_batchNetTotalAmount.ToString("N2", IndianCulture)}";
            }

            if (ConsolidateBatch && ActiveBatchLineCount > 1)
            {
                return $"Consolidated Batch: 1 combined voucher across {ActiveBatchLineCount} entries in FY · Total = ₹{ActionAmount.ToString("N2", IndianCulture)}";
            }

            return $"Single Voucher: {Math.Max(1, ActiveBatchLineCount)} entry · Amount = ₹{ActionAmount.ToString("N2", IndianCulture)}";
        }
    }

    public bool IsCrossSideConfirmationVisible
    {
        get => _isCrossSideConfirmationVisible;
        private set
        {
            if (SetProperty(ref _isCrossSideConfirmationVisible, value))
            {
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public string CrossSideWarningText
    {
        get => _crossSideWarningText;
        private set => SetProperty(ref _crossSideWarningText, value);
    }

    public string ActionErrorMessage
    {
        get => _actionErrorMessage;
        private set
        {
            if (SetProperty(ref _actionErrorMessage, value))
                OnPropertyChanged(nameof(HasActionErrorMessage));
        }
    }

    public bool HasActionErrorMessage => !string.IsNullOrWhiteSpace(_actionErrorMessage);

    public string CounterLedgerSelectionHint
    {
        get => _counterLedgerSelectionHint;
        private set
        {
            if (SetProperty(ref _counterLedgerSelectionHint, value))
                OnPropertyChanged(nameof(HasCounterLedgerSelectionHint));
        }
    }

    public bool HasCounterLedgerSelectionHint => !string.IsNullOrWhiteSpace(_counterLedgerSelectionHint);

    public string PreviewTotalDebitText
    {
        get => _previewTotalDebitText;
        private set => SetProperty(ref _previewTotalDebitText, value);
    }

    public string PreviewTotalCreditText
    {
        get => _previewTotalCreditText;
        private set => SetProperty(ref _previewTotalCreditText, value);
    }

    // =========================================================================
    // Public Entry Points & Lifecycle
    // =========================================================================

    public void PrepareForDisplay()
    {
        if (_disposed) return;

        _isPageActive = true;
        OnPropertyChanged(nameof(CompanyCaption));
        OnPropertyChanged(nameof(CanWriteData));
        RaiseAllCommandCanExecuteChanged();
        UpdateTallyStatusFromCoordinator();
        var currentAuthoritySignature = BuildTallyAuthoritySignature();
        if (!string.Equals(currentAuthoritySignature, _lastAppliedTallyAuthoritySignature, StringComparison.Ordinal) ||
            _pendingLiveRefreshAfterBusy)
        {
            _isDirty = true;
            _pendingLiveRefreshAfterBusy = false;
        }

        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            _isDirty = false;
            _preparedClientId = 0;
            _preparedFinancialYear = string.Empty;
            ClearCatalogForNullClient();
            return;
        }

        var clientChanged = _preparedClientId != client.Id ||
                            !_preparedFinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase);

        if (!_isDirty && !clientChanged && _allPartyCatalog.Count > 0)
        {
            ApplyPendingOpenPartyIfAny();
            return;
        }

        _isDirty = false;
        _preparedClientId = client.Id;
        _preparedFinancialYear = client.FinancialYear;
        _ = PrepareCatalogAndReconcileAsync(client.Id, client.FinancialYear);
    }

    public void ReleaseForNavigation()
    {
        _isPageActive = false;
        CancelLiveDebounce();
        Interlocked.Increment(ref _liveReconcileVersion);
    }

    public void OpenParty(string partyLedgerName, string? statementFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(partyLedgerName))
        {
            _pendingOpenPartyName = partyLedgerName;
            _pendingOpenStatementPath = statementFilePath;
        }

        PrepareForDisplay();

        if (!string.IsNullOrWhiteSpace(_pendingOpenPartyName) && _allPartyCatalog.Count > 0)
        {
            var client = _clientContext.CurrentClient;
            if (client is not null &&
                _preparedClientId == client.Id &&
                _preparedFinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase))
            {
                ApplyPendingOpenPartyIfAny();
            }
        }
    }

    public void RefreshCatalog()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            ClearCatalogForNullClient();
            return;
        }
        _ = PrepareCatalogAndReconcileAsync(client.Id, client.FinancialYear);
    }

    private void ClearCatalogForNullClient()
    {
        _suppressPartySelectionReload = true;
        try
        {
            _allPartyCatalog = [];
            PartyCatalog.ReplaceRange([]);
            _selectedParty = null;
            _selectedPartyName = string.Empty;
            OnPropertyChanged(nameof(SelectedParty));
            OnPropertyChanged(nameof(SelectedPartyName));
            StatementFilePath = string.Empty;
        }
        finally
        {
            _suppressPartySelectionReload = false;
        }
        ClearCurrentResult();
        RaiseAllCommandCanExecuteChanged();
    }

    private async Task PrepareCatalogAndReconcileAsync(long clientId, string fy)
    {
        if (_disposed) return;

        var version = Interlocked.Increment(ref _liveReconcileVersion);
        var targetAuthoritySignature = BuildTallyAuthoritySignature();
        try
        {
            var (catalog, profiles, rules) = await Task.Run(() =>
            {
                var cat = _bookSource.ListPartyLedgers(clientId, fy).ToList();
                var profs = _verificationRepository.GetFormatProfiles().ToList();
                var nRules = _verificationRepository.GetNarrationRules().ToList();
                return (cat, profs, nRules);
            });

            if (_disposed) return;
            if (!_isPageActive)
            {
                _isDirty = true;
                return;
            }
            if (version != Volatile.Read(ref _liveReconcileVersion))
                return;

            var activeClient = _clientContext.CurrentClient;
            if (activeClient is null || activeClient.Id != clientId ||
                !activeClient.FinancialYear.Equals(fy, StringComparison.OrdinalIgnoreCase))
                return;

            SavedFormatProfiles.ReplaceRange(profiles);
            SavedNarrationRules.ReplaceRange(rules);

            var versionBeforeSelection = Volatile.Read(ref _liveReconcileVersion);
            var hasPendingOpen = !string.IsNullOrWhiteSpace(_pendingOpenPartyName);
            ApplyPartyCatalogSnapshot(catalog, allowInitialSelection: !hasPendingOpen);
            _lastAppliedTallyAuthoritySignature = targetAuthoritySignature;
            UpdateTallyStatusFromCoordinator();

            if (hasPendingOpen)
            {
                ApplyPendingOpenPartyIfAny();
                return;
            }

            if (SelectedParty is null)
            {
                LastLiveRefreshText = FormatLiveRefreshStamp("Live books synced");
                return;
            }

            // If ApplyPartyCatalogSnapshot triggered initial selection, its async load/reconcile already started.
            if (Volatile.Read(ref _liveReconcileVersion) != versionBeforeSelection)
                return;

            if (_currentResult is null ||
                _currentResult.ClientId != clientId ||
                !_currentResult.FinancialYear.Equals(fy, StringComparison.OrdinalIgnoreCase) ||
                !_currentResult.PartyLedgerName.Equals(SelectedParty.PartyLedgerName, StringComparison.OrdinalIgnoreCase))
            {
                await LoadSavedSnapshotAndReconcileAsync(SelectedParty.PartyLedgerName);
            }
            else
            {
                await ReconcileCurrentLiveAsync();
            }

            if (!_disposed &&
                _isPageActive &&
                !string.Equals(BuildTallyAuthoritySignature(), targetAuthoritySignature, StringComparison.Ordinal))
            {
                if (IsActionModalOpen || IsVoucherInspectorOpen)
                    _pendingLiveRefreshAfterModal = true;
                else if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
                    _pendingLiveRefreshAfterBusy = true;
                else
                    ScheduleDebouncedLiveRefresh(delayMs: 250);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && _isPageActive)
                StatusMessage = $"Could not load party catalog: {ex.Message}";
        }
    }

    private void ApplyPendingOpenPartyIfAny()
    {
        var partyLedgerName = _pendingOpenPartyName;
        var statementFilePath = _pendingOpenStatementPath;
        if (string.IsNullOrWhiteSpace(partyLedgerName))
            return;

        _pendingOpenPartyName = null;
        _pendingOpenStatementPath = null;

        var key = TallyMasterIdentity.Key(partyLedgerName);
        var match = _allPartyCatalog.FirstOrDefault(p =>
            TallyMasterIdentity.Key(p.PartyLedgerName).Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? _allPartyCatalog.FirstOrDefault(p =>
                p.PartyLedgerName.Contains(partyLedgerName, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(PartySearchText) &&
            (match is null || !PartyCatalog.Any(p => p.PartyLedgerName.Equals(match.PartyLedgerName, StringComparison.OrdinalIgnoreCase))))
        {
            _partySearchText = string.Empty;
            OnPropertyChanged(nameof(PartySearchText));
            ApplyPartyCatalogFilter();
        }

        if (match is not null)
        {
            SelectedParty = match;
        }
        else
        {
            var fallback = new PartyVerificationOverviewRow { PartyLedgerName = partyLedgerName };
            _allPartyCatalog.Insert(0, fallback);
            ApplyPartyCatalogFilter();
            SelectedParty = fallback;
        }

        if (!string.IsNullOrWhiteSpace(statementFilePath) && File.Exists(statementFilePath))
        {
            StatementFilePath = statementFilePath;
            _ = ReVerifyCurrentAsync();
        }
    }

    private void ApplyPartyCatalogSnapshot(List<PartyVerificationOverviewRow> catalog, bool allowInitialSelection)
    {
        var previousSelectedName = _selectedParty?.PartyLedgerName;
        _allPartyCatalog = catalog;

        _suppressPartySelectionReload = true;
        try
        {
            ApplyPartyCatalogFilter();

            if (!string.IsNullOrWhiteSpace(previousSelectedName))
            {
                var reselect = _allPartyCatalog.FirstOrDefault(p =>
                    p.PartyLedgerName.Equals(previousSelectedName, StringComparison.OrdinalIgnoreCase));
                if (reselect is not null)
                {
                    _selectedParty = reselect;
                    _selectedPartyName = reselect.PartyLedgerName;
                    OnPropertyChanged(nameof(SelectedParty));
                    OnPropertyChanged(nameof(SelectedPartyName));
                    if (_currentResult is null)
                        NotifyResultSummaryProperties();
                    BrowseAndVerifyCommand.RaiseCanExecuteChanged();
                    ReVerifyCommand.RaiseCanExecuteChanged();
                    return;
                }

                _selectedParty = null;
                _selectedPartyName = string.Empty;
                OnPropertyChanged(nameof(SelectedParty));
                OnPropertyChanged(nameof(SelectedPartyName));
            }
        }
        finally
        {
            _suppressPartySelectionReload = false;
        }

        if (allowInitialSelection && SelectedParty is null && _allPartyCatalog.Count > 0)
        {
            var firstVerified = _allPartyCatalog.FirstOrDefault(p => p.LastVerifiedUtc.HasValue)
                ?? _allPartyCatalog[0];
            SelectedParty = firstVerified;
        }

        BrowseAndVerifyCommand.RaiseCanExecuteChanged();
        ReVerifyCommand.RaiseCanExecuteChanged();
    }

    private async Task RefreshLiveAsync()
    {
        if (_disposed)
            return;

        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            ClearCatalogForNullClient();
            UpdateTallyStatusFromCoordinator();
            StatusMessage = "Open a client workspace before refreshing Ledger Verification.";
            return;
        }

        IsBusy = true;
        var version = Interlocked.Increment(ref _liveReconcileVersion);
        try
        {
            string? tallyNotice = null;
            if (_tallyCoordinator is not null && !NetworkClientRuntime.IsNetworkClient)
            {
                StatusMessage = "Syncing live Tally delta and refreshing AAH Books...";
                try
                {
                    await _tallyCoordinator.RefreshNowAsync(
                        forceLinkedSynchronization: true,
                        forceFullBaseline: false);
                }
                catch (OperationCanceledException)
                {
                    tallyNotice = "Tally sync cancelled; refreshed live AAH Books";
                }
                catch (Exception ex)
                {
                    tallyNotice = $"Tally offline/unavailable ({ex.Message}); refreshed live AAH Books";
                }

                UpdateTallyStatusFromCoordinator();
                CancelLiveDebounce();

                if (tallyNotice is null && !IsTallyLiveConnected)
                    tallyNotice = $"{TallyLiveStatusText}; refreshed live AAH Books";
            }

            if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            var targetAuthoritySignature = BuildTallyAuthoritySignature();
            StatusMessage = $"Refreshing live party balances for {client.ClientCode}...";
            var (catalog, profiles, rules) = await Task.Run(() =>
            {
                var cat = _bookSource.ListPartyLedgers(client.Id, client.FinancialYear).ToList();
                var profs = _verificationRepository.GetFormatProfiles().ToList();
                var nRules = _verificationRepository.GetNarrationRules().ToList();
                return (cat, profs, nRules);
            });
            if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            var current = _clientContext.CurrentClient;
            if (current is null || current.Id != client.Id ||
                !current.FinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase))
                return;

            SavedFormatProfiles.ReplaceRange(profiles);
            SavedNarrationRules.ReplaceRange(rules);
            _preparedClientId = client.Id;
            _preparedFinancialYear = client.FinancialYear;
            _isDirty = false;
            _lastAppliedTallyAuthoritySignature = targetAuthoritySignature;

            var hadSelectedBefore = SelectedParty is not null;
            ApplyPartyCatalogSnapshot(catalog, allowInitialSelection: false);
            if (!hadSelectedBefore && _allPartyCatalog.Count > 0)
            {
                var initial = _allPartyCatalog.FirstOrDefault(p => p.LastVerifiedUtc.HasValue) ?? _allPartyCatalog[0];
                _suppressPartySelectionReload = true;
                try
                {
                    SelectedParty = initial;
                }
                finally
                {
                    _suppressPartySelectionReload = false;
                }
                if (!string.IsNullOrWhiteSpace(initial.LastStatementFile) && File.Exists(initial.LastStatementFile))
                    StatementFilePath = initial.LastStatementFile;

                var saved = await Task.Run(() =>
                    _verificationRepository.GetLatestVerificationSnapshot(client.Id, client.FinancialYear, initial.PartyLedgerName));
                if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                    return;
                if (saved is not null)
                    ApplyVerificationResult(saved);
            }

            var party = SelectedParty;
            var filePath = !string.IsNullOrWhiteSpace(_currentResult?.Statement.FilePath) && File.Exists(_currentResult.Statement.FilePath)
                ? _currentResult.Statement.FilePath
                : (!string.IsNullOrWhiteSpace(StatementFilePath) && File.Exists(StatementFilePath)
                    ? StatementFilePath
                    : string.Empty);

            var compareMode = CurrentCompareMode;
            if (party is not null && !string.IsNullOrWhiteSpace(filePath))
            {
                var partyName = party.PartyLedgerName;
                var perspective = SelectedPerspective.Value;
                var liveResult = await Task.Run(() =>
                    _verificationService.VerifyAsync(
                        client.Id,
                        client.FinancialYear,
                        partyName,
                        filePath,
                        profileOverride: null,
                        perspectiveOverride: perspective == StatementPerspective.Auto ? null : perspective,
                        CancellationToken.None,
                        compareMode));

                if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                    return;

                ApplyVerificationResult(liveResult);
                if (!string.IsNullOrWhiteSpace(liveResult.Statement.FilePath))
                    StatementFilePath = liveResult.Statement.FilePath;
                UpdateCatalogRowFromResult(liveResult);
                LastLiveRefreshText = FormatLiveRefreshStamp("Live verified");
                var summary = $"Verified {partyName}: {liveResult.Matched3WayCount + liveResult.MatchedRoundingCount} matched, {liveResult.ContraLoopCount} contra loop(s), {liveResult.ActionRequiredCount} action item(s). Unexplained Diff = {UnexplainedDifferenceText}.";
                StatusMessage = tallyNotice is not null ? $"{tallyNotice} — {summary}" : summary;
            }
            else if (party is not null && _currentResult?.Statement is { Lines.Count: > 0 } currentStatement)
            {
                var partyName = party.PartyLedgerName;
                var liveResult = await Task.Run(() =>
                {
                    var books = _bookSource.LoadPartyBookSnapshot(client.Id, client.FinancialYear, partyName);
                    var reconciled = _verificationService.Reconcile(currentStatement, books, compareMode);
                    try { _verificationRepository.SaveVerificationSnapshot(reconciled); } catch { /* best-effort snapshot cache */ }
                    return reconciled;
                });

                if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                    return;

                ApplyVerificationResult(liveResult);
                UpdateCatalogRowFromResult(liveResult);
                LastLiveRefreshText = FormatLiveRefreshStamp("Live reconciled");
                var summary = $"Live reconciled {partyName}: {liveResult.Matched3WayCount + liveResult.MatchedRoundingCount} matched, {liveResult.ContraLoopCount} contra loop(s), {liveResult.ActionRequiredCount} action item(s). Unexplained Diff = {UnexplainedDifferenceText}.";
                StatusMessage = tallyNotice is not null ? $"{tallyNotice} — {summary}" : summary;
            }
            else
            {
                LastLiveRefreshText = FormatLiveRefreshStamp("Live books refreshed");
                StatusMessage = tallyNotice is not null
                    ? $"{tallyNotice} ({_allPartyCatalog.Count} party ledger(s))."
                    : $"Refreshed live AAH & Tally party balances ({_allPartyCatalog.Count} party ledger(s)).";
            }

            if (!_disposed &&
                !string.Equals(BuildTallyAuthoritySignature(), _lastAppliedTallyAuthoritySignature, StringComparison.Ordinal))
            {
                if (_isPageActive)
                    _pendingLiveRefreshAfterBusy = true;
                else
                    _isDirty = true;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Live refresh failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadSavedSnapshotAndReconcileAsync(string partyName)
    {
        var client = _clientContext.CurrentClient;
        if (_disposed || client is null || string.IsNullOrWhiteSpace(partyName))
            return;

        var clientId = client.Id;
        var fy = client.FinancialYear;
        var version = Interlocked.Increment(ref _liveReconcileVersion);

        try
        {
            var saved = await Task.Run(() =>
                _verificationRepository.GetLatestVerificationSnapshot(clientId, fy, partyName));

            if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            var activeClient = _clientContext.CurrentClient;
            if (activeClient is null || activeClient.Id != clientId ||
                !activeClient.FinancialYear.Equals(fy, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(SelectedParty?.PartyLedgerName, partyName, StringComparison.OrdinalIgnoreCase))
                return;

            if (saved is not null)
            {
                if (saved.CompareMode != CurrentCompareMode && saved.Statement is { Lines.Count: > 0 })
                {
                    var compareMode = CurrentCompareMode;
                    saved = await Task.Run(() =>
                    {
                        var books = _bookSource.LoadPartyBookSnapshot(clientId, fy, partyName);
                        return _verificationService.Reconcile(saved.Statement, books, compareMode);
                    });
                    if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                        return;
                }
                ApplyVerificationResult(saved);
                if (!string.IsNullOrWhiteSpace(saved.Statement.FilePath))
                    StatementFilePath = saved.Statement.FilePath;
                LastLiveRefreshText = $"Saved snapshot ({AppTime.ToLocal(saved.VerifiedUtc):dd-MMM HH:mm}) • syncing live…";
                StatusMessage = $"Loaded saved verification snapshot for {partyName} ({AppTime.ToLocal(saved.VerifiedUtc):dd-MMM HH:mm}) — checking live books…";
            }
            else
            {
                ClearCurrentResult();
                LastLiveRefreshText = "Awaiting statement / live sync";
                StatusMessage = $"Ready for {partyName} — upload PDF / Excel / CSV / Scan statement to verify.";
            }

            if (_isPageActive)
                await ReconcileCurrentLiveAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed && version == Volatile.Read(ref _liveReconcileVersion))
                StatusMessage = $"Could not load saved snapshot for {partyName}: {ex.Message}";
        }
    }

    private async Task ReconcileCurrentLiveAsync()
    {
        var client = _clientContext.CurrentClient;
        var party = SelectedParty;
        if (_disposed || !_isPageActive || client is null || party is null)
            return;

        var clientId = client.Id;
        var fy = client.FinancialYear;
        var partyName = party.PartyLedgerName;
        var perspective = SelectedPerspective.Value;

        var existingResult = _currentResult is not null &&
                             _currentResult.ClientId == clientId &&
                             _currentResult.FinancialYear.Equals(fy, StringComparison.OrdinalIgnoreCase) &&
                             _currentResult.PartyLedgerName.Equals(partyName, StringComparison.OrdinalIgnoreCase)
            ? _currentResult
            : null;
        var hasStatementLines = existingResult?.Statement is { Lines.Count: > 0 };
        var filePath = !string.IsNullOrWhiteSpace(existingResult?.Statement.FilePath) && File.Exists(existingResult.Statement.FilePath)
            ? existingResult.Statement.FilePath
            : (_statementFileExists ? StatementFilePath : string.Empty);

        if (!hasStatementLines && string.IsNullOrWhiteSpace(filePath))
        {
            UpdateTallyStatusFromCoordinator();
            NotifyResultSummaryProperties();
            LastLiveRefreshText = FormatLiveRefreshStamp("Live books synced");
            return;
        }

        var compareMode = CurrentCompareMode;
        var version = Interlocked.Increment(ref _liveReconcileVersion);
        try
        {
            LedgerVerificationResult liveResult;
            if (hasStatementLines)
            {
                var stmt = existingResult!.Statement;
                liveResult = await Task.Run(() =>
                {
                    var books = _bookSource.LoadPartyBookSnapshot(clientId, fy, partyName);
                    var reconciled = _verificationService.Reconcile(stmt, books, compareMode);
                    try { _verificationRepository.SaveVerificationSnapshot(reconciled); } catch { /* best-effort snapshot cache */ }
                    return reconciled;
                });
            }
            else
            {
                liveResult = await Task.Run(() =>
                    _verificationService.VerifyAsync(
                        clientId,
                        fy,
                        partyName,
                        filePath,
                        profileOverride: null,
                        perspectiveOverride: perspective == StatementPerspective.Auto ? null : perspective,
                        CancellationToken.None,
                        compareMode));
            }

            if (_disposed || !_isPageActive || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            var activeClient = _clientContext.CurrentClient;
            if (activeClient is null || activeClient.Id != clientId ||
                !activeClient.FinancialYear.Equals(fy, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(SelectedParty?.PartyLedgerName, partyName, StringComparison.OrdinalIgnoreCase))
                return;

            ApplyVerificationResult(liveResult);
            if (!string.IsNullOrWhiteSpace(liveResult.Statement.FilePath))
                StatementFilePath = liveResult.Statement.FilePath;
            UpdateCatalogRowFromResult(liveResult);
            LastLiveRefreshText = FormatLiveRefreshStamp("Live synced");
            StatusMessage = $"Live verified {partyName}: {liveResult.Matched3WayCount + liveResult.MatchedRoundingCount} matched, {liveResult.ContraLoopCount} contra loop(s), {liveResult.ActionRequiredCount} action item(s). Unexplained Diff = {UnexplainedDifferenceText}.";
        }
        catch (Exception ex)
        {
            if (!_disposed && _isPageActive && version == Volatile.Read(ref _liveReconcileVersion))
                StatusMessage = $"Live reconciliation warning for {partyName}: {ex.Message}";
        }
    }

    // =========================================================================
    // Verification Execution
    // =========================================================================

    private async Task BrowseAndVerifyAsync()
    {
        var client = _clientContext.CurrentClient;
        if (!CanWriteData || client is null || (SelectedParty is null && _allPartyCatalog.Count == 0))
            return;

        var dialogTitleParty = SelectedParty?.PartyLedgerName ?? "Party";
        var dialog = new OpenFileDialog
        {
            Title = $"Select Party Statement for {dialogTitleParty}",
            Filter = "All Statement Formats|*.pdf;*.xlsx;*.xls;*.xlsb;*.csv;*.txt;*.png;*.jpg;*.jpeg;*.tif;*.tiff|PDF Statements|*.pdf|Excel & CSV Statements|*.xlsx;*.xls;*.xlsb;*.csv|Images (OCR)|*.png;*.jpg;*.jpeg;*.tif;*.tiff"
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        var filePath = dialog.FileName;
        var perspective = SelectedPerspective.Value;
        var perspectiveOverride = perspective == StatementPerspective.Auto ? (StatementPerspective?)null : perspective;

        IsBusy = true;
        var version = Interlocked.Increment(ref _liveReconcileVersion);
        StatusMessage = $"Parsing statement ({Path.GetFileName(filePath)})...";
        try
        {
            var parsed = await Task.Run(() =>
                _verificationService.ParseStatementAsync(
                    client.Id,
                    filePath,
                    profileOverride: null,
                    perspectiveOverride: perspectiveOverride,
                    CancellationToken.None));

            if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            string? autoSwitchNotice = null;
            var matchedParty = FindMatchingPartyInCatalog(parsed, client);
            if (matchedParty is not null &&
                !string.Equals(matchedParty.PartyLedgerName, SelectedParty?.PartyLedgerName, StringComparison.OrdinalIgnoreCase))
            {
                var previousParty = SelectedParty?.PartyLedgerName;
                if (!PartyCatalog.Any(p => p.PartyLedgerName.Equals(matchedParty.PartyLedgerName, StringComparison.OrdinalIgnoreCase)))
                {
                    _partySearchText = string.Empty;
                    OnPropertyChanged(nameof(PartySearchText));
                    ApplyPartyCatalogFilter();
                }

                _suppressPartySelectionReload = true;
                try
                {
                    SelectedParty = matchedParty;
                }
                finally
                {
                    _suppressPartySelectionReload = false;
                }

                autoSwitchNotice = !string.IsNullOrWhiteSpace(previousParty)
                    ? $"Auto-switched party from '{previousParty}' to '{matchedParty.PartyLedgerName}' (matched statement)."
                    : $"Auto-selected party '{matchedParty.PartyLedgerName}' from statement.";
            }

            if (SelectedParty is null)
            {
                StatusMessage = "Select a Party Ledger before verifying.";
                return;
            }

            StatementFilePath = filePath;
            var partyName = SelectedParty.PartyLedgerName;
            StatusMessage = $"Running 3-Way Verification for {partyName}...";

            // Reuse the already-parsed statement instead of parsing/OCR-ing the file a second time!
            var compareMode = CurrentCompareMode;
            var (result, catalog, profiles, rules) = await Task.Run(() =>
            {
                var books = _bookSource.LoadPartyBookSnapshot(client.Id, client.FinancialYear, partyName);
                var reconciled = _verificationService.Reconcile(parsed, books, compareMode);
                try { _verificationRepository.SaveVerificationSnapshot(reconciled); } catch { /* best-effort snapshot cache */ }
                var cat = _bookSource.ListPartyLedgers(client.Id, client.FinancialYear).ToList();
                var profs = _verificationRepository.GetFormatProfiles().ToList();
                var nRules = _verificationRepository.GetNarrationRules().ToList();
                return (reconciled, cat, profs, nRules);
            });

            if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            ApplyVerificationResult(result);
            ApplyPartyCatalogSnapshot(catalog, allowInitialSelection: false);
            UpdateCatalogRowFromResult(result);
            SavedFormatProfiles.ReplaceRange(profiles);
            SavedNarrationRules.ReplaceRange(rules);
            LastLiveRefreshText = FormatLiveRefreshStamp("Live verified");
            var summary = $"Verified {partyName}: {result.Matched3WayCount + result.MatchedRoundingCount} matched, {result.ContraLoopCount} contra loop(s), {result.ActionRequiredCount} action item(s). Unexplained Diff = {UnexplainedDifferenceText}.";
            StatusMessage = !string.IsNullOrWhiteSpace(autoSwitchNotice) ? $"{autoSwitchNotice} {summary}" : summary;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Verification failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReVerifyCurrentAsync()
    {
        var client = _clientContext.CurrentClient;
        if (!CanWriteData || client is null || SelectedParty is null || !_statementFileExists || !File.Exists(StatementFilePath))
            return;

        IsBusy = true;
        var version = Interlocked.Increment(ref _liveReconcileVersion);
        StatusMessage = $"Parsing & running 3-Way Verification for {SelectedParty.PartyLedgerName}...";
        try
        {
            var partyName = SelectedParty.PartyLedgerName;
            var filePath = StatementFilePath;
            var perspective = SelectedPerspective.Value;

            var compareMode = CurrentCompareMode;
            var (result, catalog, profiles, rules) = await Task.Run(async () =>
            {
                var verified = await _verificationService.VerifyAsync(
                    client.Id,
                    client.FinancialYear,
                    partyName,
                    filePath,
                    profileOverride: null,
                    perspectiveOverride: perspective == StatementPerspective.Auto ? null : perspective,
                    CancellationToken.None,
                    compareMode).ConfigureAwait(false);
                var cat = _bookSource.ListPartyLedgers(client.Id, client.FinancialYear).ToList();
                var profs = _verificationRepository.GetFormatProfiles().ToList();
                var nRules = _verificationRepository.GetNarrationRules().ToList();
                return (verified, cat, profs, nRules);
            });

            if (_disposed || version != Volatile.Read(ref _liveReconcileVersion))
                return;

            ApplyVerificationResult(result);
            ApplyPartyCatalogSnapshot(catalog, allowInitialSelection: false);
            UpdateCatalogRowFromResult(result);
            SavedFormatProfiles.ReplaceRange(profiles);
            SavedNarrationRules.ReplaceRange(rules);
            LastLiveRefreshText = FormatLiveRefreshStamp("Live verified");
            StatusMessage = $"Verified {partyName}: {result.Matched3WayCount + result.MatchedRoundingCount} matched, {result.ContraLoopCount} contra loop(s), {result.ActionRequiredCount} action item(s). Unexplained Diff = {UnexplainedDifferenceText}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Verification failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyVerificationResult(LedgerVerificationResult result)
    {
        _currentResult = result;
        var twoWayTally = !ShowAahBlock || result.CompareMode == LedgerVerificationCompareMode.StatementVsTally;
        DailyRows.ReplaceRange(result.DailyRows.Select(d => new DailyBalanceDisplayRow { Model = d, IsTwoWayTallyMode = twoWayTally }));
        MonthlyRows.ReplaceRange(result.MonthlyRows.Select(m => new MonthlyClosingDisplayRow { Model = m, IsTwoWayTallyMode = twoWayTally }));
        BridgeBuckets.ReplaceRange(result.BridgeBuckets.Select(b => new BridgeBucketDisplayRow { Model = b }));
        PeriodClusters.ReplaceRange(result.SimilarClusters.Select(c => new PeriodClusterDisplayRow { Model = c }));

        ApplyLineMatchFilter();
        RefreshWorkspaceExtensionsFromResult(result);
        NotifyResultSummaryProperties();
        if (_tallyCoordinator is null || NetworkClientRuntime.IsNetworkClient)
        {
            if (!string.IsNullOrWhiteSpace(result.TallyLiveStatusSummary))
            {
                IsTallyLiveConnected = result.IsTallyLiveConnected;
                TallyLiveStatusText = result.TallyLiveStatusSummary;
            }
        }
        else
        {
            UpdateTallyStatusFromCoordinator();
        }
        RaiseAllCommandCanExecuteChanged();
    }

    private void ClearCurrentResult()
    {
        _currentResult = null;
        FilteredLineMatches.ReplaceRange([]);
        DailyRows.ReplaceRange([]);
        MonthlyRows.ReplaceRange([]);
        BridgeBuckets.ReplaceRange([]);
        PeriodClusters.ReplaceRange([]);
        ClearWorkspaceExtensions();
        NotifyResultSummaryProperties();
        RaiseAllCommandCanExecuteChanged();
    }

    private void NotifyResultSummaryProperties()
    {
        OnPropertyChanged(nameof(HasActiveResult));
        OnPropertyChanged(nameof(DetectedFormatSummary));
        OnPropertyChanged(nameof(StatementClosingText));
        OnPropertyChanged(nameof(AahClosingText));
        OnPropertyChanged(nameof(TallyClosingText));
        OnPropertyChanged(nameof(StatementVsAahDiffText));
        OnPropertyChanged(nameof(HasStatementVsAahDiff));
        OnPropertyChanged(nameof(StatementVsTallyDiffText));
        OnPropertyChanged(nameof(HasStatementVsTallyDiff));
        OnPropertyChanged(nameof(TallyVsAahStatusText));
        OnPropertyChanged(nameof(UnexplainedDifferenceText));
        OnPropertyChanged(nameof(IsZeroUnexplained));
        OnPropertyChanged(nameof(MatchedCountText));
        OnPropertyChanged(nameof(ContraLoopCountText));
        OnPropertyChanged(nameof(CrossLedgerCountText));
        OnPropertyChanged(nameof(ActionRequiredCountText));
        OnPropertyChanged(nameof(SecurityDepositCompareText));
    }

    private void ApplyPartyCatalogFilter()
    {
        var savedSelected = _selectedParty;
        var prevSuppress = _suppressPartySelectionReload;
        _suppressPartySelectionReload = true;
        try
        {
            var q = (PartySearchText ?? string.Empty).Trim();
            var items = q.Length == 0
                ? _allPartyCatalog.ToList()
                : _allPartyCatalog.Where(p =>
                    p.PartyLedgerName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.ParentGroup.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.StatusBadge.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

            PartyCatalog.ReplaceRange(items);
            ApplyOverviewPartyFilter();

            if (savedSelected is not null && !ReferenceEquals(_selectedParty, savedSelected))
            {
                _selectedParty = savedSelected;
                _selectedPartyName = savedSelected.PartyLedgerName;
                OnPropertyChanged(nameof(SelectedParty));
                OnPropertyChanged(nameof(SelectedPartyName));
            }
        }
        finally
        {
            _suppressPartySelectionReload = prevSuppress;
        }
    }

    private void ApplyLineMatchFilter()
    {
        if (_currentResult is null)
        {
            FilteredLineMatches.ReplaceRange([]);
            FilteredLineCountText = "-";
            return;
        }

        var q = (LineSearchText ?? string.Empty).Trim();
        var twoWayTally = !ShowAahBlock || _currentResult.CompareMode == LedgerVerificationCompareMode.StatementVsTally;
        var filtered = _currentResult.LineMatches
            .Where(l => MatchesLineFilterMode(l, LineFilterMode, twoWayTally)
                        && MatchesSideFilter(l, LineSideFilter, twoWayTally)
                        && MatchesPeriodDrilldownFilter(l)
                        && MatchesLineSearch(l, q, twoWayTally))
            .Select(l => new LedgerLineMatchDisplayRow { Model = l, IsTwoWayTallyMode = twoWayTally })
            .ToList();

        FilteredLineMatches.ReplaceRange(filtered);
        FilteredLineCountText = $"Showing {filtered.Count.ToString("N0", IndianCulture)} of {_currentResult.LineMatches.Count.ToString("N0", IndianCulture)} line(s)";
        RefreshSplitPanesFromResult();
    }

    private static bool MatchesSideFilter(LedgerVerificationLineMatch l, string side, bool twoWayTally = false) => side switch
    {
        "Debit (Dr)" => (l.StatementLine?.BookDebit ?? 0m) > 0m || (!twoWayTally && l.AahDebitTotal > 0m) || l.TallyDebitTotal > 0m,
        "Credit (Cr)" => (l.StatementLine?.BookCredit ?? 0m) > 0m || (!twoWayTally && l.AahCreditTotal > 0m) || l.TallyCreditTotal > 0m,
        _ => true
    };

    private static bool MatchesLineFilterMode(LedgerVerificationLineMatch l, string mode, bool twoWayTally = false) => mode switch
    {
        "Matched" => l.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding,
        "NonMatched" => l.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding),
        "MissingInBooks" => l.Status == LedgerMatchStatus.MissingInBooks,
        "MissingInTally" => twoWayTally
            ? l.Status is LedgerMatchStatus.MissingInTally or LedgerMatchStatus.MissingInBooks
            : l.Status == LedgerMatchStatus.MissingInTally,
        "MissingInStatement" => l.Status == LedgerMatchStatus.MissingInStatement,
        "ActionRequired" => l.Status is LedgerMatchStatus.MissingInBooks or LedgerMatchStatus.MissingInTally or LedgerMatchStatus.MissingInStatement or LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch,
        "TallyDiff" => l.Status is LedgerMatchStatus.TallyAahMismatch or LedgerMatchStatus.MissingInTally,
        "Contra" => l.Status == LedgerMatchStatus.ContraLoop,
        "CrossLedger" => l.Status == LedgerMatchStatus.CrossLedgerAlert,
        _ => true
    };

    private static bool MatchesLineSearch(LedgerVerificationLineMatch l, string q, bool twoWayTally = false)
    {
        if (q.Length == 0) return true;

        if ((l.StatementLine?.Particulars?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (l.StatementLine?.OdnOrTaxDocNo?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (l.StatementLine?.DocNo?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (l.StatementLine?.PaymentRef?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (l.StatementLine?.RefTag?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (l.StatementLine?.StatementType?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (!twoWayTally && l.AahEntries.Any(a =>
                a.VoucherNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.ReferenceNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.DocumentKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Narration.Contains(q, StringComparison.OrdinalIgnoreCase)))
            || l.TallyEntries.Any(t =>
                t.VoucherNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.ReferenceNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.DocumentKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Narration.Contains(q, StringComparison.OrdinalIgnoreCase))
            || l.ClusterLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
            || l.MatchRule.Contains(q, StringComparison.OrdinalIgnoreCase)
            || l.Note.Contains(q, StringComparison.OrdinalIgnoreCase)
            || l.OriginalNarration.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (l.CrossLedgerHit?.MappedLedgerName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (l.CrossLedgerHit?.ReferenceNumber?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return true;
        }

        if (q.Any(char.IsDigit))
        {
            var normalizedQ = q.Replace(",", string.Empty, StringComparison.Ordinal);
            decimal[] amounts =
            [
                l.StatementLine?.BookDebit ?? 0m,
                l.StatementLine?.BookCredit ?? 0m,
                l.AahDebitTotal,
                l.AahCreditTotal,
                l.TallyDebitTotal,
                l.TallyCreditTotal,
                Math.Abs(l.SignedDifference)
            ];
            foreach (var amt in amounts)
            {
                if (amt <= 0m) continue;
                if (amt.ToString("N2", IndianCulture).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    amt.ToString("0.00", CultureInfo.InvariantCulture).Contains(normalizedQ, StringComparison.OrdinalIgnoreCase) ||
                    amt.ToString("0.##", CultureInfo.InvariantCulture).Contains(normalizedQ, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task RefreshLearnedListsAsync()
    {
        var (profiles, rules) = await Task.Run(() =>
            (_verificationRepository.GetFormatProfiles().ToList(),
             _verificationRepository.GetNarrationRules().ToList()));
        if (_disposed) return;
        SavedFormatProfiles.ReplaceRange(profiles);
        SavedNarrationRules.ReplaceRange(rules);
    }

    private async Task DeleteFormatProfileAsync(PartyStatementFormatProfile profile)
    {
        if (!CanWriteData || IsBusy || profile.PersistentId <= 0)
            return;

        IsBusy = true;
        try
        {
            var deleted = await Task.Run(() => _verificationRepository.DeleteFormatProfile(profile.PersistentId));
            await RefreshLearnedListsAsync();
            StatusMessage = deleted
                ? $"Deleted learned format profile '{profile.DisplayName}'."
                : $"Format profile '{profile.DisplayName}' was already removed.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not delete format profile: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteNarrationRuleAsync(PartyStatementNarrationRule rule)
    {
        if (!CanWriteData || IsBusy || rule.PersistentId <= 0)
            return;

        IsBusy = true;
        try
        {
            var deleted = await Task.Run(() => _verificationRepository.DeleteNarrationRule(rule.PersistentId));
            await RefreshLearnedListsAsync();
            StatusMessage = deleted
                ? $"Deleted learned narration rule '{rule.NormalizedPattern}'."
                : $"Narration rule '{rule.NormalizedPattern}' was already removed.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not delete narration rule: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ExportWorkbookAsync()
    {
        var result = _currentResult;
        if (result is null || IsBusy) return;

        var dlg = new SaveFileDialog
        {
            Title = "Export Ledger Verification Workbook",
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = $"LedgerVerification_{SanitizeFileName(result.PartyLedgerName)}_{result.FinancialYear}.xlsx"
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        var destPath = dlg.FileName;
        IsBusy = true;
        StatusMessage = $"Exporting 5-sheet verification workbook for {result.PartyLedgerName}...";
        try
        {
            await Task.Run(() => _workbookExporter.ExportWorkbook(destPath, result));
            StatusMessage = $"Exported 5-sheet verification workbook → {destPath}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Export failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // =========================================================================
    // Direct Action & Voucher Creator Modal Workflow
    // =========================================================================

    private void OpenDirectActionForLines(
        List<LedgerVerificationLineMatch> targetLines,
        ReconciliationBridgeBucket? bucket = null,
        PeriodEntryCluster? cluster = null)
    {
        if (IsBusy || !CanWriteData) return;
        if (bucket is { IsResolved: true }) return;
        if (targetLines.Count == 0 && bucket is null) return;

        // Always reset transient modal state cleanly before opening.
        _counterLedgerSearchText = string.Empty;
        OnPropertyChanged(nameof(CounterLedgerSearchText));
        _selectedCounterLedger = null;
        OnPropertyChanged(nameof(SelectedCounterLedger));
        ActionErrorMessage = string.Empty;
        CounterLedgerSelectionHint = string.Empty;
        IsCrossSideConfirmationVisible = false;
        CrossSideWarningText = string.Empty;
        _allowCrossSideLedgers = false;
        OnPropertyChanged(nameof(AllowCrossSideLedgers));

        _actionTargetLines = targetLines.ToList();
        _actionSourceBucket = bucket;
        var first = targetLines.FirstOrDefault();
        var clusterKey = cluster?.NormalizedKey
            ?? bucket?.NormalizedClusterKey
            ?? first?.NormalizedClusterKey
            ?? string.Empty;

        // Preserve ALL targetLines when opening from a BridgeBucket (never shrink below targetLines).
        if (bucket is not null && targetLines.Count > 0)
        {
            var merged = new List<LedgerVerificationLineMatch>(targetLines);
            if (_currentResult is not null && !string.IsNullOrWhiteSpace(bucket.NormalizedClusterKey))
            {
                var seenKeys = new HashSet<string>(targetLines.Select(l => l.RowKey), StringComparer.OrdinalIgnoreCase);
                foreach (var extra in _currentResult.LineMatches.Where(l =>
                    !l.IsResolved &&
                    l.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop) &&
                    l.NormalizedClusterKey.Equals(bucket.NormalizedClusterKey, StringComparison.OrdinalIgnoreCase) &&
                    seenKeys.Add(l.RowKey)))
                {
                    merged.Add(extra);
                }
            }
            _relatedClusterLines = merged;
        }
        else
        {
            var related = _currentResult is not null && !string.IsNullOrWhiteSpace(clusterKey)
                ? _currentResult.LineMatches
                    .Where(l => !l.IsResolved
                        && l.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop)
                        && l.NormalizedClusterKey.Equals(clusterKey, StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : new List<LedgerVerificationLineMatch>();

            if (targetLines.Count > 0)
            {
                var seenKeys = new HashSet<string>(related.Select(l => l.RowKey), StringComparer.OrdinalIgnoreCase);
                foreach (var t in targetLines)
                {
                    if (seenKeys.Add(t.RowKey))
                        related.Add(t);
                }
            }
            _relatedClusterLines = related.Count > 0 ? related : targetLines.ToList();
        }

        _actionBucket = bucket?.Bucket ?? cluster?.Bucket ?? first?.Bucket ?? DiscrepancyBucketKind.OtherDifference;
        _actionClusterKey = clusterKey;
        _bankRemapTarget = bucket?.CrossLedgerHit ?? first?.CrossLedgerHit;
        _actionSampleRemarks = cluster?.SampleNarration
            ?? bucket?.OriginalNarration
            ?? first?.OriginalNarration
            ?? first?.StatementLine?.Particulars
            ?? string.Empty;
        _actionSuggestedContraLedger = bucket?.SuggestedContraLedger
            ?? cluster?.SuggestedContraLedger
            ?? first?.SuggestedContraLedger
            ?? string.Empty;

        var allMissingInTally = targetLines.Count > 0 && targetLines.All(l => l.Status == LedgerMatchStatus.MissingInTally);
        var anyMissingInTally = targetLines.Any(l => l.Status == LedgerMatchStatus.MissingInTally);
        var hasStatementTarget = targetLines.Any(l => l.StatementLine is not null);

        var desiredKind = allMissingInTally
            ? DirectVoucherActionKind.SyncToTally
            : (bucket?.SuggestedAction
                ?? cluster?.SuggestedAction
                ?? first?.SuggestedAction
                ?? DirectVoucherActionKind.JournalVoucher);
        if (desiredKind is DirectVoucherActionKind.None or DirectVoucherActionKind.InspectTallyVoucher)
            desiredKind = DirectVoucherActionKind.JournalVoucher;
        if (desiredKind == DirectVoucherActionKind.BankLedgerRemap && _bankRemapTarget is null)
            desiredKind = DirectVoucherActionKind.BankLedgerRemap;

        var actionChoices = new List<ActionKindChoice>(8);
        if (hasStatementTarget)
            actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.ManualLinkVoucher, "Map / Link to Existing Voucher"));
        actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.BankLedgerRemap, "Re-Map Existing Bank / Cash / Journal Entry"));
        if (desiredKind == DirectVoucherActionKind.SyncToTally || anyMissingInTally)
            actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.SyncToTally, "Sync Existing AAH Voucher to Tally"));
        actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.JournalVoucher, "Create Journal Voucher"));
        actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.CashOrPaymentReceipt, "Create Cash Payment / Receipt"));
        actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.PurchaseOrDebitNote, "Create Purchase / Debit Note"));
        actionChoices.Add(new ActionKindChoice(DirectVoucherActionKind.SalesOrCreditNote, "Create Sales / Credit Note"));
        ActionKindOptions.ReplaceRange(actionChoices);

        ActionTitle = desiredKind switch
        {
            DirectVoucherActionKind.BankLedgerRemap => $"Re-Map Cross-Ledger Entry ({_bankRemapTarget?.MappedLedgerName ?? "Other Ledger"})",
            DirectVoucherActionKind.SyncToTally => $"Sync Existing AAH Voucher to Tally → {SelectedPartyName}",
            _ => $"Create / Map Voucher → {SelectedPartyName}"
        };
        ActionSubtitle = bucket?.Title ?? cluster?.DisplayName ?? first?.ClusterLabel ?? "Direct Ledger Resolution";

        ActionDate = bucket is { RepresentativeDate: var bd } && bd != default
            ? bd
            : (first is { Date: var fd } && fd != default ? fd : DateTime.Today);

        ActionReference = first?.StatementLine?.BestDocumentKey
            ?? first?.PrimaryTallyEntry?.VoucherNumber
            ?? first?.PrimaryAahEntry?.VoucherNumber
            ?? string.Empty;
        // Paste original statement narration verbatim by default — never add "Being " unless Settings specifies it.
        RawNarration = !string.IsNullOrWhiteSpace(first?.OriginalNarration)
            ? first.OriginalNarration
            : _actionSampleRemarks;

        _propagateToRelatedEntries = _relatedClusterLines.Count > 1;
        _consolidateBatch = _actionBucket == DiscrepancyBucketKind.InvoiceRounding;
        OnPropertyChanged(nameof(PropagateToRelatedEntries));
        OnPropertyChanged(nameof(ConsolidateBatch));

        LearnRuleOnApply = desiredKind is not (DirectVoucherActionKind.BankLedgerRemap or DirectVoucherActionKind.SyncToTally);
        // Tally sync is strictly optional (and always non-blocking background) — never force Tally export while saving local AAH vouchers.
        QueueOrExportToTally = desiredKind == DirectVoucherActionKind.SyncToTally || !ShowAahBlock;

        _createNewCounterLedger = false;
        _newCounterLedgerName = string.Empty;
        OnPropertyChanged(nameof(CreateNewCounterLedger));
        OnPropertyChanged(nameof(IsExistingCounterLedgerPickerVisible));
        OnPropertyChanged(nameof(NewCounterLedgerName));
        if (_clientContext.CurrentClient is { } activeCli)
            NewLedgerGroupOptions.ReplaceRange(_actionService.GetAvailableLedgerGroups(activeCli.Id, activeCli.FinancialYear));
        else
            NewLedgerGroupOptions.ReplaceRange(["Indirect Expenses", "Indirect Incomes", "Current Assets", "Current Liabilities"]);

        var chosenKind = ActionKindOptions.FirstOrDefault(o => o.Value == desiredKind)
            ?? ActionKindOptions.First(o => o.Value == DirectVoucherActionKind.JournalVoucher);
        _selectedActionKind = chosenKind;
        OnPropertyChanged(nameof(SelectedActionKind));
        UpdateVoucherTypeOptionsForActionKind(chosenKind.Value);

        RecalculateDirectActionBatchState(forceSuggestedCounterSelection: true);
        _newCounterLedgerGroup = PickDefaultNewLedgerGroup(chosenKind.Value, _counterIsDebit);
        OnPropertyChanged(nameof(NewCounterLedgerGroup));

        OnPropertyChanged(nameof(DrCrSideBanner));
        OnPropertyChanged(nameof(BeingPolicyHint));
        OnPropertyChanged(nameof(EffectiveNarrationPreview));
        OnPropertyChanged(nameof(HasEffectiveNarrationPreview));
        PrepareActionModalExtensionState(chosenKind.Value);
        IsActionModalOpen = true;
    }

    private void UpdateVoucherTypeOptionsForActionKind(DirectVoucherActionKind kind)
    {
        string[] types = kind switch
        {
            DirectVoucherActionKind.JournalVoucher => ["Journal"],
            DirectVoucherActionKind.CashOrPaymentReceipt => ["Payment", "Receipt"],
            DirectVoucherActionKind.PurchaseOrDebitNote => ["Purchase", "Debit Note"],
            DirectVoucherActionKind.SalesOrCreditNote => ["Sales", "Credit Note"],
            DirectVoucherActionKind.BankLedgerRemap => ["Payment", "Receipt"],
            DirectVoucherActionKind.SyncToTally => ["Sync Existing"],
            _ => ["Journal"]
        };

        VoucherTypeOptions.ReplaceRange(types);
        _syncingVoucherTypeSide = true;
        try
        {
            SyncVoucherTypeForCurrentSide(kind);
        }
        finally
        {
            _syncingVoucherTypeSide = false;
        }
    }

    private void SyncVoucherTypeForCurrentSide(DirectVoucherActionKind kind)
    {
        var nextType = kind switch
        {
            DirectVoucherActionKind.JournalVoucher => "Journal",
            DirectVoucherActionKind.CashOrPaymentReceipt => _counterIsDebit ? "Receipt" : "Payment",
            DirectVoucherActionKind.PurchaseOrDebitNote => _counterIsDebit ? "Purchase" : "Debit Note",
            DirectVoucherActionKind.SalesOrCreditNote => _counterIsDebit ? "Credit Note" : "Sales",
            DirectVoucherActionKind.BankLedgerRemap => _counterIsDebit ? "Receipt" : "Payment",
            DirectVoucherActionKind.SyncToTally => "Sync Existing",
            _ => "Journal"
        };
        if (_selectedVoucherType != nextType)
        {
            _selectedVoucherType = nextType;
            OnPropertyChanged(nameof(SelectedVoucherType));
            OnPropertyChanged(nameof(EffectiveNarrationPreview));
            OnPropertyChanged(nameof(HasEffectiveNarrationPreview));
            OnPropertyChanged(nameof(BeingPolicyHint));
        }
    }

    private void NotifyModalLayoutProperties()
    {
        OnPropertyChanged(nameof(ActiveBatchLineCount));
        OnPropertyChanged(nameof(IsVoucherFieldsVisible));
        OnPropertyChanged(nameof(IsMultiVoucherIndividualMode));
        OnPropertyChanged(nameof(IsAmountEditable));
        OnPropertyChanged(nameof(AmountFieldLabel));
        OnPropertyChanged(nameof(CanPropagateBatch));
        OnPropertyChanged(nameof(CanConsolidateBatch));
        OnPropertyChanged(nameof(IsBatchEntriesPreviewVisible));
        OnPropertyChanged(nameof(ShowQueueToTallyOption));
        OnPropertyChanged(nameof(ShowPreviewTotalsBar));
        OnPropertyChanged(nameof(LivePreviewHeaderText));
        OnPropertyChanged(nameof(ApplyButtonLabel));
        OnPropertyChanged(nameof(BatchTargetSummary));
        NotifyActionModalExtensionProperties();
    }

    private void RecalculateDirectActionBatchState(bool forceSuggestedCounterSelection = false)
    {
        var activeLines = ActiveBatchLines;

        var signedDelta = activeLines.Count > 0
            ? activeLines.Sum(ComputeLineSignedDelta)
            : (_actionSourceBucket?.SignedAdjustmentDelta ?? 0m);

        var absDelta = Math.Abs(signedDelta);
        var grossSum = activeLines.Count > 0
            ? activeLines.Sum(ComputeLineGrossAmount)
            : absDelta;
        _batchNetTotalAmount = Math.Round(absDelta > 0.005m ? absDelta : grossSum, 2, MidpointRounding.AwayFromZero);

        var primaryLine = _actionTargetLines.FirstOrDefault() ?? activeLines.FirstOrDefault();
        var primaryAbs = primaryLine is not null ? Math.Abs(ComputeLineSignedDelta(primaryLine)) : 0m;
        var primaryGross = primaryLine is not null ? ComputeLineGrossAmount(primaryLine) : 0m;
        var primaryAmount = Math.Round(primaryAbs > 0.005m ? primaryAbs : primaryGross, 2, MidpointRounding.AwayFromZero);

        var computedAmount = IsMultiVoucherIndividualMode
            ? (primaryAmount > 0.005m ? primaryAmount : _batchNetTotalAmount)
            : _batchNetTotalAmount;

        // Positive delta -> books need Debit to Party -> Counter ledger is Cr.
        // Negative delta -> books need Credit to Party -> Counter ledger is Dr.
        var newCounterIsDebit = signedDelta <= 0m;
        var sideChanged = _counterIsDebit != newCounterIsDebit;
        if (sideChanged || forceSuggestedCounterSelection)
        {
            _counterIsDebit = newCounterIsDebit;
            OnPropertyChanged(nameof(CounterIsDebit));
            OnPropertyChanged(nameof(CounterIsCredit));
            OnPropertyChanged(nameof(DrCrSideBanner));

            if (SelectedActionKind is not null)
            {
                _syncingVoucherTypeSide = true;
                try
                {
                    SyncVoucherTypeForCurrentSide(SelectedActionKind.Value);
                }
                finally
                {
                    _syncingVoucherTypeSide = false;
                }
            }

            ReloadCounterLedgerOptions();

            if (IsVoucherFieldsVisible)
            {
                var fy = _clientContext.CurrentClient?.FinancialYear ?? string.Empty;
                var bestMatch = FindBestMatchingCounterLedger(_actionSuggestedContraLedger, _actionBucket, fy);
                if (!ReferenceEquals(_selectedCounterLedger, bestMatch))
                {
                    _selectedCounterLedger = bestMatch;
                    OnPropertyChanged(nameof(SelectedCounterLedger));
                }
            }
            UpdateCounterLedgerSelectionHint();
        }

        _actionAmount = computedAmount;
        OnPropertyChanged(nameof(ActionAmount));

        RebuildBatchEntriesPreview();
        RebuildLiveDrCrPreview();
        NotifyModalLayoutProperties();
        ApplyDirectActionCommand.RaiseCanExecuteChanged();
        ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
    }

    private void RebuildBatchEntriesPreview()
    {
        if (!IsMultiVoucherIndividualMode)
        {
            BatchEntriesPreview.ReplaceRange([]);
            return;
        }

        var previewRows = ActiveBatchLines.Select(line =>
        {
            var lineDelta = ComputeLineSignedDelta(line);
            var lineAmt = Math.Round(
                Math.Abs(lineDelta) > 0.005m ? Math.Abs(lineDelta) : ComputeLineGrossAmount(line),
                2,
                MidpointRounding.AwayFromZero);
            var refText = !string.IsNullOrWhiteSpace(line.StatementLine?.BestDocumentKey)
                ? line.StatementLine.BestDocumentKey
                : (!string.IsNullOrWhiteSpace(line.PrimaryTallyEntry?.VoucherNumber)
                    ? line.PrimaryTallyEntry.VoucherNumber
                    : (!string.IsNullOrWhiteSpace(line.PrimaryAahEntry?.VoucherNumber)
                        ? line.PrimaryAahEntry.VoucherNumber
                        : "-"));
            var narration = !string.IsNullOrWhiteSpace(line.OriginalNarration)
                ? line.OriginalNarration
                : (!string.IsNullOrWhiteSpace(line.StatementLine?.Particulars)
                    ? line.StatementLine.Particulars
                    : line.Note);
            return new BatchPreviewEntryRow
            {
                DateText = line.Date == default ? "-" : line.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                RefText = refText,
                DrCr = lineDelta >= 0m ? "Party Dr" : "Party Cr",
                AmountText = lineAmt.ToString("N2", IndianCulture),
                Narration = narration
            };
        }).ToList();
        BatchEntriesPreview.ReplaceRange(previewRows);
    }

    private LedgerMasterSummaryItem? FindBestMatchingCounterLedger(
        string suggestedName,
        DiscrepancyBucketKind bucket,
        string fy)
    {
        if (CounterLedgerOptions.Count == 0)
            return null;

        var cleanSuggested = (suggestedName ?? string.Empty).Trim();
        if (cleanSuggested.Length > 0)
        {
            // (1) Exact name / identity key match in CounterLedgerOptions
            var exact = CounterLedgerOptions.FirstOrDefault(l =>
                l.Name.Equals(cleanSuggested, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;

            var suggestedKey = TallyMasterIdentity.Key(cleanSuggested);
            if (suggestedKey.Length > 0)
            {
                var keyMatch = CounterLedgerOptions.FirstOrDefault(l =>
                    TallyMasterIdentity.Key(l.Name).Equals(suggestedKey, StringComparison.OrdinalIgnoreCase));
                if (keyMatch is not null)
                    return keyMatch;
            }
        }

        // (2) Smart semantic match against client's actual non-party masters
        var nonPartyCandidates = CounterLedgerOptions
            .Where(l => !IsPartyLedgerGroup(l.ParentGroup))
            .ToList();
        if (nonPartyCandidates.Count == 0)
            return null;

        var partyTokens = ExtractPartyMatchTokens(SelectedPartyName);

        switch (bucket)
        {
            case DiscrepancyBucketKind.SecurityDepositTransfer:
            {
                var deposits = nonPartyCandidates.Where(l =>
                    l.Name.Contains("Deposit", StringComparison.OrdinalIgnoreCase) ||
                    l.ParentGroup.Contains("Deposit", StringComparison.OrdinalIgnoreCase) ||
                    ContainsStandaloneToken(l.Name, "SD") ||
                    ContainsStandaloneToken(l.Name, "SSD")).ToList();

                if (deposits.Count > 0)
                {
                    if (partyTokens.Length > 0)
                    {
                        var partyDeposit = deposits
                            .OrderByDescending(l => partyTokens.Count(tok => l.Name.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                            .ThenByDescending(l => l.Name.Contains("Security", StringComparison.OrdinalIgnoreCase))
                            .FirstOrDefault(l => partyTokens.Any(tok => l.Name.Contains(tok, StringComparison.OrdinalIgnoreCase)));
                        if (partyDeposit is not null)
                            return partyDeposit;
                    }

                    return deposits
                        .OrderByDescending(l => l.Name.Contains("Security", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(l => l.ParentGroup.Contains("Deposit", StringComparison.OrdinalIgnoreCase))
                        .First();
                }
                break;
            }

            case DiscrepancyBucketKind.TdsDeduction:
            {
                var tdsLedgers = nonPartyCandidates
                    .Where(l => l.Name.Contains("TDS", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (tdsLedgers.Count > 0)
                {
                    var fyVariants = BuildFinancialYearVariants(fy);
                    if (fyVariants.Count > 0)
                    {
                        var fyMatch = tdsLedgers
                            .Where(l => fyVariants.Any(v => l.Name.Contains(v, StringComparison.OrdinalIgnoreCase)))
                            .OrderByDescending(l => l.Name.Contains("Receivable", StringComparison.OrdinalIgnoreCase) || l.Name.Contains("Fy", StringComparison.OrdinalIgnoreCase))
                            .ThenBy(l => l.Name.Contains("Payable", StringComparison.OrdinalIgnoreCase))
                            .FirstOrDefault();
                        if (fyMatch is not null)
                            return fyMatch;
                    }

                    var receivable = tdsLedgers.FirstOrDefault(l =>
                        l.Name.Contains("Receivable", StringComparison.OrdinalIgnoreCase));
                    if (receivable is not null)
                        return receivable;

                    var nonPayable = tdsLedgers.FirstOrDefault(l =>
                        !l.Name.Contains("Payable", StringComparison.OrdinalIgnoreCase));
                    if (nonPayable is not null)
                        return nonPayable;

                    return tdsLedgers[0];
                }
                break;
            }

            case DiscrepancyBucketKind.SecurityDepositInterest:
            {
                var sdInterest = nonPartyCandidates.Where(l =>
                    (l.Name.Contains("Interest", StringComparison.OrdinalIgnoreCase) ||
                     l.Name.Contains("Interset", StringComparison.OrdinalIgnoreCase)) &&
                    (l.Name.Contains("Deposit", StringComparison.OrdinalIgnoreCase) ||
                     l.Name.Contains("Security", StringComparison.OrdinalIgnoreCase) ||
                     ContainsStandaloneToken(l.Name, "SD") ||
                     ContainsStandaloneToken(l.Name, "SSD"))).ToList();

                if (sdInterest.Count > 0)
                {
                    if (partyTokens.Length > 0)
                    {
                        var partyMatch = sdInterest.FirstOrDefault(l =>
                            partyTokens.Any(tok => l.Name.Contains(tok, StringComparison.OrdinalIgnoreCase)));
                        if (partyMatch is not null)
                            return partyMatch;
                    }
                    return sdInterest[0];
                }

                var generalInterest = nonPartyCandidates.FirstOrDefault(l =>
                    (l.Name.Contains("Interest Received", StringComparison.OrdinalIgnoreCase) ||
                     l.Name.Contains("Interset Received", StringComparison.OrdinalIgnoreCase) ||
                     l.Name.Contains("Interest Income", StringComparison.OrdinalIgnoreCase)));
                if (generalInterest is not null)
                    return generalInterest;
                break;
            }

            case DiscrepancyBucketKind.NonGstCommercialDiscount:
            case DiscrepancyBucketKind.ParkedGstHoldCarryover:
            {
                var preferred = CounterIsDebit ? "Discount Allowed" : "Discount Received";
                var match = nonPartyCandidates.FirstOrDefault(l =>
                        l.Name.Contains(preferred, StringComparison.OrdinalIgnoreCase))
                    ?? nonPartyCandidates.FirstOrDefault(l =>
                        l.Name.Contains("Discount Received", StringComparison.OrdinalIgnoreCase))
                    ?? nonPartyCandidates.FirstOrDefault(l =>
                        l.Name.Contains("Discount", StringComparison.OrdinalIgnoreCase) ||
                        l.Name.Contains("Rebate", StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    return match;
                break;
            }

            case DiscrepancyBucketKind.InvoiceRounding:
            {
                var round = nonPartyCandidates.FirstOrDefault(l =>
                    l.Name.Contains("Round", StringComparison.OrdinalIgnoreCase));
                if (round is not null)
                    return round;
                break;
            }

            case DiscrepancyBucketKind.MissingPurchaseOrSale:
            {
                if (cleanSuggested.Contains("Sales", StringComparison.OrdinalIgnoreCase))
                {
                    return nonPartyCandidates.FirstOrDefault(l =>
                        l.ParentGroup.Contains("Sales", StringComparison.OrdinalIgnoreCase) ||
                        l.Name.Contains("Sales", StringComparison.OrdinalIgnoreCase));
                }
                if (cleanSuggested.Contains("Purchase", StringComparison.OrdinalIgnoreCase))
                {
                    return nonPartyCandidates.FirstOrDefault(l =>
                        l.ParentGroup.Contains("Purchase", StringComparison.OrdinalIgnoreCase) ||
                        l.Name.Contains("Purchase", StringComparison.OrdinalIgnoreCase));
                }
                break;
            }

            case DiscrepancyBucketKind.MissingPaymentOrReceipt:
            {
                if (cleanSuggested.Equals("Cash", StringComparison.OrdinalIgnoreCase))
                {
                    return nonPartyCandidates.FirstOrDefault(l =>
                        l.Name.Equals("Cash", StringComparison.OrdinalIgnoreCase) ||
                        l.ParentGroup.Contains("Cash", StringComparison.OrdinalIgnoreCase));
                }
                break;
            }
        }

        // (3) No confident semantic match — NEVER auto-pick an arbitrary customer/ledger.
        return null;
    }

    private static bool IsPartyLedgerGroup(string? parentGroup)
    {
        if (string.IsNullOrWhiteSpace(parentGroup)) return false;
        return parentGroup.Contains("Sundry Debtor", StringComparison.OrdinalIgnoreCase) ||
               parentGroup.Contains("Sundry Creditor", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsStandaloneToken(string text, string token)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(token))
            return false;
        var tokens = text.Split([' ', '-', '_', '.', ',', '/', '(', ')', '&'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => t.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> BuildFinancialYearVariants(string fy)
    {
        var list = new List<string>(4);
        var clean = (fy ?? string.Empty).Trim();
        if (clean.Length == 0) return list;

        list.Add(clean);
        var parts = clean.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && parts[0].Length == 4)
        {
            var y1Short = parts[0][^2..];
            var y2Short = parts[1].Length >= 2 ? parts[1][^2..] : parts[1];
            var y2Full = parts[1].Length == 2 ? parts[0][..2] + parts[1] : parts[1];
            list.Add($"{y1Short}-{y2Short}");
            list.Add($"{parts[0]}-{y2Full}");
            list.Add($"{y1Short}/{y2Short}");
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void UpdateCounterLedgerSelectionHint()
    {
        if (!IsVoucherFieldsVisible)
        {
            CounterLedgerSelectionHint = string.Empty;
            return;
        }

        if (CreateNewCounterLedger)
        {
            CounterLedgerSelectionHint = string.IsNullOrWhiteSpace(NewCounterLedgerName)
                ? "Enter a new ledger name and select its Tally group — it will be created in Masters and mapped automatically."
                : $"Will create new ledger '{NewCounterLedgerName.Trim()}' under '{NewCounterLedgerGroup}'.";
            return;
        }

        if (SelectedCounterLedger is not null)
        {
            CounterLedgerSelectionHint = string.Empty;
            return;
        }

        CounterLedgerSelectionHint = !string.IsNullOrWhiteSpace(_actionSuggestedContraLedger)
            ? $"No exact ledger match for '{_actionSuggestedContraLedger}' — select an existing counter ledger or toggle '+ Create New Ledger'."
            : "Select a counter ledger or toggle '+ Create New Ledger' before applying.";
    }

    private string PickDefaultNewLedgerGroup(DirectVoucherActionKind actionKind, bool counterIsDebit)
    {
        var preferred = actionKind switch
        {
            DirectVoucherActionKind.CashOrPaymentReceipt => "Cash-in-Hand",
            DirectVoucherActionKind.PurchaseOrDebitNote => "Purchase Accounts",
            DirectVoucherActionKind.SalesOrCreditNote => "Sales Accounts",
            _ => counterIsDebit ? "Indirect Expenses" : "Indirect Incomes"
        };
        return NewLedgerGroupOptions.FirstOrDefault(g => g.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            ?? NewLedgerGroupOptions.FirstOrDefault()
            ?? preferred;
    }

    private static decimal ComputeLineSignedDelta(LedgerVerificationLineMatch line)
    {
        if (line.Status == LedgerMatchStatus.MatchedRounding)
            return Math.Abs(line.RoundingDelta) > 0.0001m ? line.RoundingDelta : line.SignedDifference;
        if (Math.Abs(line.SignedDifference) > 0.0001m)
            return line.SignedDifference;
        if (line.StatementLine is not null)
            return line.StatementLine.BookDebit - line.StatementLine.BookCredit;
        if (line.TallyEntries.Count > 0 && line.AahEntries.Count == 0)
            return line.TallyDebitTotal - line.TallyCreditTotal;
        if (line.AahEntries.Count > 0)
            return -(line.AahDebitTotal - line.AahCreditTotal);
        return 0m;
    }

    private static decimal ComputeLineGrossAmount(LedgerVerificationLineMatch line)
    {
        if (line.Status == LedgerMatchStatus.MatchedRounding)
            return Math.Abs(Math.Abs(line.RoundingDelta) > 0.0001m ? line.RoundingDelta : line.SignedDifference);
        if (line.StatementLine is not null)
            return Math.Max(line.StatementLine.BookDebit, line.StatementLine.BookCredit);
        if (line.TallyEntries.Count > 0 && line.AahEntries.Count == 0)
            return Math.Max(line.TallyDebitTotal, line.TallyCreditTotal);
        if (line.AahEntries.Count > 0)
            return Math.Max(line.AahDebitTotal, line.AahCreditTotal);
        return Math.Abs(line.SignedDifference);
    }

    private void ReloadCounterLedgerOptions()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            CounterLedgerOptions.ReplaceRange([]);
            if (_selectedCounterLedger is not null)
            {
                _selectedCounterLedger = null;
                OnPropertyChanged(nameof(SelectedCounterLedger));
            }
            UpdateCounterLedgerSelectionHint();
            return;
        }

        var items = _actionService.GetFilteredCounterLedgers(
            client.Id,
            client.FinancialYear,
            CounterIsDebit,
            AllowCrossSideLedgers);

        var partyKey = TallyMasterIdentity.Key(SelectedPartyName);
        var q = (CounterLedgerSearchText ?? string.Empty).Trim();
        var filtered = items.Where(i =>
            (partyKey.Length == 0 || !TallyMasterIdentity.Key(i.Name).Equals(partyKey, StringComparison.OrdinalIgnoreCase)) &&
            (q.Length == 0 ||
             i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             i.ParentGroup.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var prevName = _selectedCounterLedger?.Name;
        CounterLedgerOptions.ReplaceRange(filtered);

        if (!string.IsNullOrWhiteSpace(prevName))
        {
            var preserved = CounterLedgerOptions.FirstOrDefault(c =>
                c.Name.Equals(prevName, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(_selectedCounterLedger, preserved))
            {
                _selectedCounterLedger = preserved;
                OnPropertyChanged(nameof(SelectedCounterLedger));
            }
        }

        UpdateCounterLedgerSelectionHint();
        ApplyDirectActionCommand.RaiseCanExecuteChanged();
        ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
    }

    private void RebuildLiveDrCrPreview()
    {
        var preview = new List<DirectVoucherLineDraft>(4);

        if (SelectedActionKind?.Value == DirectVoucherActionKind.ManualLinkVoucher)
        {
            if (SelectedManualLinkCandidate is not null)
            {
                var cand = SelectedManualLinkCandidate;
                preview.Add(new DirectVoucherLineDraft
                {
                    DrCr = cand.Debit >= cand.Credit ? "Dr" : "Cr",
                    LedgerName = $"{cand.DisplayDoc} ({cand.SourceSystem})",
                    ParentGroup = $"Manual Pair → {cand.DateText}",
                    Amount = Math.Max(cand.Debit, cand.Credit),
                    LedgerNaturalSide = LedgerNaturalSide.PartyOrNeutral,
                    IsAnchorParty = true
                });
            }
        }
        else if (SelectedActionKind?.Value == DirectVoucherActionKind.SyncToTally)
        {
            foreach (var aah in ActiveBatchLines.SelectMany(l => l.AahEntries).Take(8))
            {
                var isDr = aah.Debit >= aah.Credit;
                var amt = isDr ? aah.Debit : aah.Credit;
                if (amt <= 0m) continue;
                preview.Add(new DirectVoucherLineDraft
                {
                    DrCr = isDr ? "Dr" : "Cr",
                    LedgerName = $"{SelectedPartyName} ({aah.DisplayDoc})",
                    ParentGroup = aah.SourceModule,
                    Amount = amt,
                    LedgerNaturalSide = LedgerNaturalSide.PartyOrNeutral,
                    IsAnchorParty = true
                });
            }
        }
        else if (SelectedActionKind?.Value == DirectVoucherActionKind.BankLedgerRemap)
        {
            var remapTarget = SelectedRemapCandidate ?? _bankRemapTarget;
            var remapAmt = remapTarget is not null ? Math.Max(remapTarget.Debit, remapTarget.Credit) : ActionAmount;
            if (!string.IsNullOrWhiteSpace(SelectedPartyName) && remapAmt > 0m)
            {
                var isDr = remapTarget is not null ? remapTarget.Debit >= remapTarget.Credit : !CounterIsDebit;
                preview.Add(new DirectVoucherLineDraft
                {
                    DrCr = isDr ? "Dr" : "Cr",
                    LedgerName = SelectedPartyName,
                    ParentGroup = $"Re-Mapped [{remapTarget?.SourceModule ?? "Banking"}] from {remapTarget?.MappedLedgerName ?? "Other Ledger"}",
                    Amount = remapAmt,
                    LedgerNaturalSide = LedgerNaturalSide.PartyOrNeutral,
                    IsAnchorParty = true
                });
            }
        }
        else if (SelectedActionKind?.Value == DirectVoucherActionKind.JournalVoucher && UseMultiLineSplitJournal)
        {
            foreach (var line in BuildCustomSplitLinesDraft())
            {
                if (string.IsNullOrWhiteSpace(line.LedgerName) && line.Amount <= 0m) continue;
                preview.Add(line);
            }
        }
        else if (!string.IsNullOrWhiteSpace(SelectedPartyName) && ActionAmount > 0m)
        {
            DirectVoucherLineDraft counterLine;
            if (CreateNewCounterLedger)
            {
                var typedName = string.IsNullOrWhiteSpace(NewCounterLedgerName)
                    ? "-- Enter New Ledger Name --"
                    : NewCounterLedgerName.Trim();
                var grp = NewCounterLedgerGroup ?? string.Empty;
                counterLine = new DirectVoucherLineDraft
                {
                    DrCr = CounterIsDebit ? "Dr" : "Cr",
                    LedgerName = typedName,
                    ParentGroup = grp.Length > 0 ? $"New: {grp}" : "New Ledger",
                    Amount = ActionAmount,
                    LedgerNaturalSide = _actionService.ClassifyGroupNaturalSide(grp),
                    IsAnchorParty = false
                };
            }
            else
            {
                var counter = SelectedCounterLedger;
                counterLine = new DirectVoucherLineDraft
                {
                    DrCr = CounterIsDebit ? "Dr" : "Cr",
                    LedgerName = counter?.Name ?? "-- Select Counter Ledger --",
                    ParentGroup = counter?.ParentGroup ?? string.Empty,
                    Amount = ActionAmount,
                    LedgerNaturalSide = counter?.NaturalSide ?? LedgerNaturalSide.Unknown,
                    IsAnchorParty = false
                };
            }
            var partyLine = new DirectVoucherLineDraft
            {
                DrCr = CounterIsDebit ? "Cr" : "Dr",
                LedgerName = SelectedPartyName,
                ParentGroup = _currentResult?.PartyGroup ?? "Party Ledger",
                Amount = ActionAmount,
                LedgerNaturalSide = LedgerNaturalSide.PartyOrNeutral,
                IsAnchorParty = true
            };

            if (CounterIsDebit)
            {
                preview.Add(counterLine);
                preview.Add(partyLine);
            }
            else
            {
                preview.Add(partyLine);
                preview.Add(counterLine);
            }
        }

        LiveDrCrPreview.ReplaceRange(preview);
        PreviewTotalDebitText = preview.Sum(x => x.DebitAmount).ToString("N2", IndianCulture);
        PreviewTotalCreditText = preview.Sum(x => x.CreditAmount).ToString("N2", IndianCulture);
        OnPropertyChanged(nameof(HasLiveDrCrPreview));
        OnPropertyChanged(nameof(ShowPreviewTotalsBar));
    }

    private bool HasValidCounterSelection() => CreateNewCounterLedger
        ? !string.IsNullOrWhiteSpace(NewCounterLedgerName) && !string.IsNullOrWhiteSpace(NewCounterLedgerGroup)
        : SelectedCounterLedger is not null;

    private bool CanExecuteApplyDirectAction() =>
        !IsBusy &&
        IsActionModalOpen &&
        !IsCrossSideConfirmationVisible &&
        CanWriteData &&
        CanExecuteApplyDirectActionForCurrentMode();

    private bool CanExecuteConfirmCrossSide() =>
        !IsBusy &&
        IsActionModalOpen &&
        IsCrossSideConfirmationVisible &&
        CanWriteData &&
        CanExecuteApplyDirectActionForCurrentMode();

    private async Task ExecuteDirectActionAsync(bool confirmCrossSide)
    {
        var client = _clientContext.CurrentClient;
        if (!CanWriteData)
        {
            ActionErrorMessage = "Write permission is required to post or sync vouchers.";
            return;
        }
        if (client is null || string.IsNullOrWhiteSpace(SelectedPartyName) || SelectedActionKind is null)
            return;

        var actionKind = SelectedActionKind.Value;
        if (actionKind == DirectVoucherActionKind.ManualLinkVoucher)
        {
            await ExecuteManualLinkFromModalAsync();
            return;
        }

        var useCustomSplit = actionKind == DirectVoucherActionKind.JournalVoucher && UseMultiLineSplitJournal;
        var resolvedCounterName = string.Empty;
        if (actionKind is not (DirectVoucherActionKind.BankLedgerRemap or DirectVoucherActionKind.SyncToTally) && !useCustomSplit)
        {
            if (CreateNewCounterLedger)
            {
                resolvedCounterName = (NewCounterLedgerName ?? string.Empty).Trim();
                if (resolvedCounterName.Length == 0)
                {
                    ActionErrorMessage = "Enter a name for the new Counter Ledger.";
                    StatusMessage = ActionErrorMessage;
                    return;
                }
                if (string.IsNullOrWhiteSpace(NewCounterLedgerGroup))
                {
                    ActionErrorMessage = "Select a Tally Group for the new Counter Ledger.";
                    StatusMessage = ActionErrorMessage;
                    return;
                }
            }
            else
            {
                if (SelectedCounterLedger is null)
                {
                    ActionErrorMessage = "Select a Counter Ledger or create a new one before applying.";
                    StatusMessage = ActionErrorMessage;
                    return;
                }
                resolvedCounterName = SelectedCounterLedger.Name;
            }

            if (ActionAmount <= 0.005m)
            {
                ActionErrorMessage = "Voucher amount must be greater than ₹0.00.";
                StatusMessage = ActionErrorMessage;
                return;
            }
        }

        ActionErrorMessage = string.Empty;
        var targetBatch = ActiveBatchLines;
        var effectivePropagate = PropagateToRelatedEntries || (!ConsolidateBatch && targetBatch.Count > 1);

        var request = new DirectVoucherDraftRequest
        {
            ClientId = client.Id,
            FinancialYear = client.FinancialYear,
            PartyLedgerName = SelectedPartyName,
            PartyGstin = _currentResult?.Statement.PartyGstin ?? string.Empty,
            VendorGstinOrKey = !string.IsNullOrWhiteSpace(_currentResult?.Statement.PartyGstin)
                ? _currentResult.Statement.PartyGstin
                : (_currentResult?.Statement.FormatProfile.VendorNameKey ?? SelectedPartyName),
            ActionKind = actionKind,
            VoucherType = SelectedVoucherType,
            VoucherDate = ActionDate,
            CounterLedgerName = resolvedCounterName,
            Amount = ActionAmount,
            CounterIsDebit = CounterIsDebit,
            ReferenceNumber = ActionReference,
            Narration = RawNarration,
            ConsolidateBatch = ConsolidateBatch,
            PropagateToRelatedEntries = effectivePropagate,
            NormalizedClusterKey = _actionClusterKey,
            SampleRemarks = _actionSampleRemarks,
            LearnNarrationRule = LearnRuleOnApply && actionKind is not (DirectVoucherActionKind.BankLedgerRemap or DirectVoucherActionKind.SyncToTally),
            CrossSideConfirmed = confirmCrossSide,
            QueueOrExportToTally = QueueOrExportToTally || actionKind == DirectVoucherActionKind.SyncToTally,
            DeferTallySyncToCaller = true,
            CreateCounterLedgerIfMissing = CreateNewCounterLedger,
            NewCounterLedgerParentGroup = NewCounterLedgerGroup ?? string.Empty,
            Bucket = _actionBucket,
            BankRemapTarget = actionKind == DirectVoucherActionKind.BankLedgerRemap
                ? (SelectedRemapCandidate ?? _bankRemapTarget)
                : _bankRemapTarget,
            TargetLines = targetBatch.ToList(),
            PreviewLines = LiveDrCrPreview.ToList(),
            CustomSplitLines = useCustomSplit ? BuildCustomSplitLinesDraft() : []
        };

        if (actionKind == DirectVoucherActionKind.SyncToTally)
        {
            request.DeferTallySyncToCaller = false;
            CloseActionModal(skipPendingRefresh: true);
            StatusMessage = $"Queued {SelectedPartyName} sync to Tally in background (AAH stays responsive)…";
            _ = RunDirectSyncToTallyInBackgroundAsync(request);
            return;
        }

        if (!confirmCrossSide && actionKind != DirectVoucherActionKind.BankLedgerRemap)
        {
            var warning = await Task.Run(() => _actionService.ValidateCrossSide(client.Id, client.FinancialYear, request));
            if (!string.IsNullOrWhiteSpace(warning))
            {
                CrossSideWarningText = warning;
                IsCrossSideConfirmationVisible = true;
                return;
            }
        }

        IsBusy = true;
        try
        {
            var exec = await Task.Run(() => _actionService.ExecuteAsync(request, CancellationToken.None));
            if (exec.RequiresCrossSideConfirmation)
            {
                CrossSideWarningText = exec.CrossSideWarningMessage;
                IsCrossSideConfirmationVisible = true;
                return;
            }

            if (!exec.Success)
            {
                ActionErrorMessage = exec.Message;
                StatusMessage = exec.Message;
                return;
            }

            CloseActionModal(skipPendingRefresh: true);

            var version = Interlocked.Increment(ref _liveReconcileVersion);
            if (exec.CreatedVoucherCount > 0 || exec.RemappedBankCount > 0 || exec.CreatedNewCounterLedger)
            {
                var liveArea = request.ActionKind switch
                {
                    DirectVoucherActionKind.BankLedgerRemap or DirectVoucherActionKind.CashOrPaymentReceipt => AccountingLiveArea.Banking,
                    DirectVoucherActionKind.PurchaseOrDebitNote => AccountingLiveArea.Purchase,
                    DirectVoucherActionKind.SalesOrCreditNote => AccountingLiveArea.Sales,
                    _ => AccountingLiveArea.Journal
                };
                _isInternalPublish = true;
                try
                {
                    if (exec.CreatedNewCounterLedger)
                        _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Masters, $"Ledger Verification created ledger '{resolvedCounterName}'.");
                    _liveChangeHub.Publish(client.Id, client.FinancialYear, liveArea, $"Ledger Verification: {exec.Message}");
                    _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Statements, $"Ledger Verification updated '{SelectedPartyName}'.");
                }
                finally
                {
                    _isInternalPublish = false;
                }
            }

            var currentStmt = _currentResult?.Statement is { Lines.Count: > 0 } s ? s : null;
            var activeParty = SelectedPartyName;
            var compareMode = CurrentCompareMode;

            var (updated, catalog, profiles, rules) = await Task.Run(() =>
            {
                LedgerVerificationResult? rec = null;
                if (currentStmt is not null)
                {
                    var refreshedBooks = _bookSource.LoadPartyBookSnapshot(client.Id, client.FinancialYear, activeParty);
                    rec = _verificationService.Reconcile(currentStmt, refreshedBooks, compareMode);
                    try { _verificationRepository.SaveVerificationSnapshot(rec); } catch { /* best-effort snapshot cache */ }
                }
                var cat = _bookSource.ListPartyLedgers(client.Id, client.FinancialYear).ToList();
                var profs = _verificationRepository.GetFormatProfiles().ToList();
                var nRules = _verificationRepository.GetNarrationRules().ToList();
                return (rec, cat, profs, nRules);
            });

            if (!_disposed && version == Volatile.Read(ref _liveReconcileVersion))
            {
                if (updated is not null)
                {
                    ApplyVerificationResult(updated);
                    LastLiveRefreshText = FormatLiveRefreshStamp("Live reconciled");
                }
                else
                {
                    LastLiveRefreshText = FormatLiveRefreshStamp("Live books synced");
                }
                ApplyPartyCatalogSnapshot(catalog, allowInitialSelection: false);
                if (updated is not null)
                    UpdateCatalogRowFromResult(updated);
                SavedFormatProfiles.ReplaceRange(profiles);
                SavedNarrationRules.ReplaceRange(rules);
                _lastAppliedTallyAuthoritySignature = BuildTallyAuthoritySignature();
            }

            StatusMessage = exec.Message;

            if (exec.TallySyncDeferredToBackground)
                _ = RunDeferredTallySyncInBackgroundAsync(client.Id, client.FinancialYear, actionKind, exec);
        }
        catch (Exception ex)
        {
            ActionErrorMessage = $"Direct voucher action failed: {ex.Message}";
            StatusMessage = ActionErrorMessage;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CloseActionModal(bool skipPendingRefresh = false)
    {
        IsActionModalOpen = false;
        IsCrossSideConfirmationVisible = false;
        CrossSideWarningText = string.Empty;
        ActionErrorMessage = string.Empty;
        CounterLedgerSelectionHint = string.Empty;
        _counterLedgerSearchText = string.Empty;
        OnPropertyChanged(nameof(CounterLedgerSearchText));
        _selectedCounterLedger = null;
        OnPropertyChanged(nameof(SelectedCounterLedger));
        _createNewCounterLedger = false;
        OnPropertyChanged(nameof(CreateNewCounterLedger));
        OnPropertyChanged(nameof(IsExistingCounterLedgerPickerVisible));
        _newCounterLedgerName = string.Empty;
        OnPropertyChanged(nameof(NewCounterLedgerName));
        _actionSourceBucket = null;
        BatchEntriesPreview.ReplaceRange([]);
        LiveDrCrPreview.ReplaceRange([]);
        PreviewTotalDebitText = "0.00";
        PreviewTotalCreditText = "0.00";
        OnPropertyChanged(nameof(HasLiveDrCrPreview));
        OnPropertyChanged(nameof(ShowPreviewTotalsBar));
        OnPropertyChanged(nameof(IsBatchEntriesPreviewVisible));

        var needsRefresh = _pendingLiveRefreshAfterModal ||
                           _pendingLiveRefreshAfterBusy ||
                           !string.Equals(BuildTallyAuthoritySignature(), _lastAppliedTallyAuthoritySignature, StringComparison.Ordinal);
        if (!skipPendingRefresh && needsRefresh && _isPageActive && !_disposed && !IsVoucherInspectorOpen)
        {
            _pendingLiveRefreshAfterModal = false;
            if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
            {
                _pendingLiveRefreshAfterBusy = true;
            }
            else
            {
                _pendingLiveRefreshAfterBusy = false;
                ScheduleDebouncedLiveRefresh(delayMs: 150);
            }
        }
        else if (skipPendingRefresh)
        {
            _pendingLiveRefreshAfterModal = false;
        }
    }

    private void OnVoucherBeingPolicyChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;

        void RefreshBeing()
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(EffectiveNarrationPreview));
            OnPropertyChanged(nameof(HasEffectiveNarrationPreview));
            OnPropertyChanged(nameof(BeingPolicyHint));
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(new Action(RefreshBeing));
        else
            RefreshBeing();
    }

    private void OnClientContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || e.PropertyName != nameof(ActiveClientContext.CurrentClient))
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(HandleClientChangedOnUi));
            return;
        }

        HandleClientChangedOnUi();
    }

    private void HandleClientChangedOnUi()
    {
        if (_disposed) return;

        CancelLiveDebounce();
        Interlocked.Increment(ref _liveReconcileVersion);
        _lastAppliedTallyAuthoritySignature = string.Empty;
        _isDirty = true;
        _pendingLiveRefreshAfterModal = false;
        _pendingLiveRefreshAfterBusy = false;
        _preparedClientId = 0;
        _preparedFinancialYear = string.Empty;

        if (IsActionModalOpen)
            CloseActionModal(skipPendingRefresh: true);
        ResetWorkspaceModalEditorsForClientSwitch();

        _suppressPartySelectionReload = true;
        _suppressPerspectiveReload = true;
        try
        {
            _partySearchText = string.Empty;
            OnPropertyChanged(nameof(PartySearchText));
            _lineSearchText = string.Empty;
            OnPropertyChanged(nameof(LineSearchText));
            _lineFilterMode = "All";
            OnPropertyChanged(nameof(LineFilterMode));
            _lineSideFilter = "All Sides";
            OnPropertyChanged(nameof(LineSideFilter));
            FilteredLineCountText = "-";
            _selectedPerspective = PerspectiveOptions[0];
            OnPropertyChanged(nameof(SelectedPerspective));

            _allPartyCatalog = [];
            PartyCatalog.ReplaceRange([]);
            _selectedParty = null;
            _selectedPartyName = string.Empty;
            OnPropertyChanged(nameof(SelectedParty));
            OnPropertyChanged(nameof(SelectedPartyName));
            StatementFilePath = string.Empty;
        }
        finally
        {
            _suppressPerspectiveReload = false;
            _suppressPartySelectionReload = false;
        }

        ClearCurrentResult();
        LastLiveRefreshText = "Awaiting live sync";
        OnPropertyChanged(nameof(CompanyCaption));
        OnPropertyChanged(nameof(CanWriteData));
        UpdateTallyStatusFromCoordinator();
        RaiseAllCommandCanExecuteChanged();

        if (_isPageActive && _clientContext.CurrentClient is not null)
            PrepareForDisplay();
    }

    private void OnTallyAuthoritySynchronized(object? sender, TallyAuthoritySyncedEventArgs e)
    {
        if (_disposed)
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(() => OnTallyAuthoritySynchronized(sender, e)));
            return;
        }

        if (_disposed)
            return;

        var client = _clientContext.CurrentClient;
        if (client is null || client.Id != e.ClientId ||
            !client.FinancialYear.Equals(e.FinancialYear, StringComparison.OrdinalIgnoreCase))
            return;

        if (_isPageActive)
            UpdateTallyStatusFromCoordinator();

        if (!_isPageActive)
        {
            _isDirty = true;
            return;
        }

        if (IsActionModalOpen || IsVoucherInspectorOpen)
        {
            _pendingLiveRefreshAfterModal = true;
            return;
        }

        if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
        {
            _pendingLiveRefreshAfterBusy = true;
            return;
        }

        _pendingLiveRefreshAfterBusy = false;
        ScheduleDebouncedLiveRefresh(delayMs: 200);
    }

    private void OnTallyCoordinatorChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(new Action(() => OnTallyCoordinatorChanged(sender, e)));
            return;
        }

        if (_disposed)
            return;

        var nextSignature = BuildTallyAuthoritySignature();
        if (_isPageActive)
            UpdateTallyStatusFromCoordinator();

        var authorityChanged = !string.Equals(
            nextSignature, _lastAppliedTallyAuthoritySignature, StringComparison.Ordinal);
        if (!authorityChanged && !_pendingLiveRefreshAfterBusy)
            return;

        if (!_isPageActive)
        {
            _isDirty = true;
            return;
        }

        if (_tallyCoordinator is { IsBusy: true } || IsBusy)
        {
            _pendingLiveRefreshAfterBusy = true;
            return;
        }

        if (IsActionModalOpen || IsVoucherInspectorOpen)
        {
            _pendingLiveRefreshAfterModal = true;
            return;
        }

        _pendingLiveRefreshAfterBusy = false;
        if (_clientContext.CurrentClient is not null)
            ScheduleDebouncedLiveRefresh(delayMs: 300);
    }

    private void OnLiveChange(object? sender, AccountingLiveChange change)
    {
        if (_disposed)
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (_isInternalPublish && (dispatcher is null || dispatcher.CheckAccess()))
            return;

        var current = _clientContext.CurrentClient;
        if (current is null || current.Id != change.ClientId ||
            !current.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase))
            return;

        if (dispatcher is not null)
            _ = dispatcher.BeginInvoke(new Action(() => HandleLiveChangeOnUi(change)));
        else
            HandleLiveChangeOnUi(change);
    }

    private void HandleLiveChangeOnUi(AccountingLiveChange change)
    {
        if (_disposed)
            return;

        var current = _clientContext.CurrentClient;
        if (current is null || current.Id != change.ClientId ||
            !current.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase))
            return;

        if (change.Area is AccountingLiveArea.Settings)
        {
            OnPropertyChanged(nameof(EffectiveNarrationPreview));
            OnPropertyChanged(nameof(HasEffectiveNarrationPreview));
            OnPropertyChanged(nameof(BeingPolicyHint));
            return;
        }

        if (change.Area is AccountingLiveArea.Banking or AccountingLiveArea.Cash or
            AccountingLiveArea.Purchase or AccountingLiveArea.Sales or
            AccountingLiveArea.Journal or AccountingLiveArea.Masters or
            AccountingLiveArea.Statements or AccountingLiveArea.Gst)
        {
            if (!_isPageActive)
            {
                _isDirty = true;
                return;
            }

            if (IsActionModalOpen || IsVoucherInspectorOpen)
            {
                _pendingLiveRefreshAfterModal = true;
                return;
            }

            if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
            {
                _pendingLiveRefreshAfterBusy = true;
                return;
            }

            if (_clientContext.CurrentClient is not null)
                ScheduleDebouncedLiveRefresh(delayMs: 450);
        }
    }

    private void CancelLiveDebounce()
    {
        var previous = Interlocked.Exchange(ref _liveDebounceCts, null);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }
    }

    private void ScheduleDebouncedLiveRefresh(int delayMs)
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _liveDebounceCts, next);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }
        _ = RunDebouncedLiveRefreshAsync(delayMs, next.Token);
    }

    private async Task RunDebouncedLiveRefreshAsync(int delayMs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct);
            if (ct.IsCancellationRequested || _disposed)
                return;

            if (!_isPageActive)
            {
                _isDirty = true;
                return;
            }

            if (IsActionModalOpen || IsVoucherInspectorOpen)
            {
                _pendingLiveRefreshAfterModal = true;
                return;
            }

            if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
            {
                _pendingLiveRefreshAfterBusy = true;
                return;
            }

            var client = _clientContext.CurrentClient;
            if (client is null)
                return;

            var targetAuthoritySignature = BuildTallyAuthoritySignature();
            var (catalog, profiles, rules) = await Task.Run(() =>
            {
                var cat = _bookSource.ListPartyLedgers(client.Id, client.FinancialYear).ToList();
                var profs = _verificationRepository.GetFormatProfiles().ToList();
                var nRules = _verificationRepository.GetNarrationRules().ToList();
                return (cat, profs, nRules);
            }, ct);

            if (ct.IsCancellationRequested || _disposed)
                return;

            if (!_isPageActive)
            {
                _isDirty = true;
                return;
            }

            if (IsActionModalOpen || IsVoucherInspectorOpen)
            {
                _pendingLiveRefreshAfterModal = true;
                return;
            }

            if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
            {
                _pendingLiveRefreshAfterBusy = true;
                return;
            }

            var current = _clientContext.CurrentClient;
            if (current is null || current.Id != client.Id ||
                !current.FinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase))
                return;

            _preparedClientId = client.Id;
            _preparedFinancialYear = client.FinancialYear;
            _isDirty = false;
            ApplyPartyCatalogSnapshot(catalog, allowInitialSelection: SelectedParty is null);
            SavedFormatProfiles.ReplaceRange(profiles);
            SavedNarrationRules.ReplaceRange(rules);

            if (SelectedParty is not null)
            {
                await ReconcileCurrentLiveAsync();
            }
            else
            {
                LastLiveRefreshText = FormatLiveRefreshStamp("Live books synced");
            }

            UpdateTallyStatusFromCoordinator();
            _lastAppliedTallyAuthoritySignature = targetAuthoritySignature;
            _pendingLiveRefreshAfterBusy = false;

            if (!_disposed &&
                _isPageActive &&
                !string.Equals(BuildTallyAuthoritySignature(), _lastAppliedTallyAuthoritySignature, StringComparison.Ordinal))
            {
                if (IsActionModalOpen || IsVoucherInspectorOpen)
                    _pendingLiveRefreshAfterModal = true;
                else if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
                    _pendingLiveRefreshAfterBusy = true;
                else
                    ScheduleDebouncedLiveRefresh(delayMs: 250);
            }
        }
        catch (OperationCanceledException)
        {
            // Coalesced by newer change notification or navigation/disposal.
        }
        catch (Exception ex)
        {
            if (!_disposed && _isPageActive)
                StatusMessage = $"Live refresh warning: {ex.Message}";
        }
    }

    private async Task RunDeferredTallySyncInBackgroundAsync(
        long clientId,
        string financialYear,
        DirectVoucherActionKind actionKind,
        DirectVoucherExecutionResult exec)
    {
        if (_disposed) return;
        IsBackgroundTallySyncRunning = true;
        BackgroundTallySyncText = "Syncing saved voucher(s) to Tally in background…";
        try
        {
            var synced = await Task.Run(() => _actionService.SyncSavedActionToTallyAsync(
                clientId,
                financialYear,
                actionKind,
                exec.SyncMinDate,
                exec.SyncMaxDate,
                exec.RemappedBankOnlyCount > 0,
                exec.BankSyncMinDate,
                exec.BankSyncMaxDate,
                exec.RemappedCashOnlyCount > 0,
                exec.CashSyncMinDate,
                exec.CashSyncMaxDate,
                CancellationToken.None)).ConfigureAwait(true);

            if (_disposed) return;
            StatusMessage = synced > 0
                ? $"Background Tally sync completed ({synced} item(s) exported)."
                : "Saved in AAH; Tally is offline or linked company is not open — item remains queued for export.";
            if (synced > 0)
            {
                if (!_isPageActive)
                    _isDirty = true;
                else if (IsActionModalOpen || IsVoucherInspectorOpen)
                    _pendingLiveRefreshAfterModal = true;
                else if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
                    _pendingLiveRefreshAfterBusy = true;
                else
                    ScheduleDebouncedLiveRefresh(delayMs: 250);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                StatusMessage = $"Saved in AAH; background Tally sync skipped: {ex.Message}";
        }
        finally
        {
            if (!_disposed)
            {
                IsBackgroundTallySyncRunning = false;
                BackgroundTallySyncText = string.Empty;
            }
        }
    }

    private async Task RunDirectSyncToTallyInBackgroundAsync(DirectVoucherDraftRequest request)
    {
        if (_disposed) return;
        IsBackgroundTallySyncRunning = true;
        BackgroundTallySyncText = $"Syncing '{request.PartyLedgerName}' vouchers to Tally…";
        try
        {
            var res = await Task.Run(() => _actionService.ExecuteAsync(request, CancellationToken.None)).ConfigureAwait(true);
            if (_disposed) return;
            StatusMessage = res.Message;
            if (res.ExportedOrQueuedToTallyCount > 0)
            {
                _liveChangeHub.Publish(request.ClientId, request.FinancialYear, AccountingLiveArea.Journal, $"Ledger Verification synced '{request.PartyLedgerName}' to Tally.");
                if (!_isPageActive)
                    _isDirty = true;
                else if (IsActionModalOpen || IsVoucherInspectorOpen)
                    _pendingLiveRefreshAfterModal = true;
                else if (IsBusy || (_tallyCoordinator is { IsBusy: true }))
                    _pendingLiveRefreshAfterBusy = true;
                else
                    ScheduleDebouncedLiveRefresh(delayMs: 250);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                StatusMessage = $"Tally sync error (AAH unaffected): {ex.Message}";
        }
        finally
        {
            if (!_disposed)
            {
                IsBackgroundTallySyncRunning = false;
                BackgroundTallySyncText = string.Empty;
            }
        }
    }

    private void OpenStatementFile()
    {
        if (!CanOpenStatementFile)
        {
            StatusMessage = "No statement PDF / Excel file is loaded for the selected party.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(StatementFilePath)
            {
                UseShellExecute = true
            });
            StatusMessage = $"Opened statement file '{Path.GetFileName(StatementFilePath)}'.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open statement file '{StatementFilePath}': {ex.Message}";
        }
    }

    private void ClearLineFilters()
    {
        _lineFilterMode = "All";
        OnPropertyChanged(nameof(LineFilterMode));
        _lineSideFilter = "All Sides";
        OnPropertyChanged(nameof(LineSideFilter));
        _lineSearchText = string.Empty;
        OnPropertyChanged(nameof(LineSearchText));
        ClearPeriodDrilldownFilter(refresh: false);
        ApplyLineMatchFilter();
    }

    private void RaiseAllCommandCanExecuteChanged()
    {
        RefreshPartiesCommand.RaiseCanExecuteChanged();
        BrowseAndVerifyCommand.RaiseCanExecuteChanged();
        ReVerifyCommand.RaiseCanExecuteChanged();
        OpenStatementFileCommand.RaiseCanExecuteChanged();
        ExportWorkbookCommand.RaiseCanExecuteChanged();
        ClearLineFiltersCommand.RaiseCanExecuteChanged();
        OpenActionForLineCommand.RaiseCanExecuteChanged();
        OpenActionForBucketCommand.RaiseCanExecuteChanged();
        OpenActionForClusterCommand.RaiseCanExecuteChanged();
        DeleteFormatProfileCommand.RaiseCanExecuteChanged();
        DeleteNarrationRuleCommand.RaiseCanExecuteChanged();
        SelectOverviewPartyCommand.RaiseCanExecuteChanged();
        ApplyDirectActionCommand.RaiseCanExecuteChanged();
        ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
        RaiseExtensionCommandCanExecuteChanged();
    }

    private void UpdateTallyStatusFromCoordinator()
    {
        if (NetworkClientRuntime.IsNetworkClient)
        {
            IsTallyLiveConnected = _currentResult?.IsTallyLiveConnected ?? false;
            TallyLiveStatusText = !string.IsNullOrWhiteSpace(_currentResult?.TallyLiveStatusSummary)
                ? _currentResult.TallyLiveStatusSummary
                : "LAN read-only snapshot (Main Server Tally)";
            return;
        }

        if (_tallyCoordinator is null)
        {
            if (_currentResult is not null && !string.IsNullOrWhiteSpace(_currentResult.TallyLiveStatusSummary))
            {
                IsTallyLiveConnected = _currentResult.IsTallyLiveConnected;
                TallyLiveStatusText = _currentResult.TallyLiveStatusSummary;
            }
            else
            {
                IsTallyLiveConnected = false;
                TallyLiveStatusText = "Tally link status unavailable";
            }
            return;
        }

        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            IsTallyLiveConnected = false;
            TallyLiveStatusText = "No client selected";
            return;
        }

        var snapshot = _tallyCoordinator.GetCurrentAuthoritySnapshot();
        if (snapshot is null)
        {
            IsTallyLiveConnected = false;
            TallyLiveStatusText = _tallyCoordinator.IsConnected
                ? "Tally connected • client not linked"
                : "Tally offline • client not linked";
            return;
        }

        var alterPart = snapshot.LastAlterId > 0
            ? $" • ALTERID {snapshot.LastAlterId.ToString("N0", IndianCulture)}"
            : string.Empty;

        if (!snapshot.IsConnected)
        {
            var syncSuffix = snapshot.LastSyncUtc != DateTime.MinValue
                ? $" • last sync {AppTime.ToLocal(snapshot.LastSyncUtc):dd-MMM HH:mm}"
                : string.Empty;
            IsTallyLiveConnected = false;
            TallyLiveStatusText = $"Tally Offline ({snapshot.CompanyName}){alterPart}{syncSuffix}";
            return;
        }

        if (!snapshot.IsLinkedCompanyOpen)
        {
            IsTallyLiveConnected = false;
            TallyLiveStatusText = $"Tally connected • '{snapshot.CompanyName}' not open";
            return;
        }

        IsTallyLiveConnected = true;
        if (snapshot.IsBusy)
        {
            TallyLiveStatusText = $"Live Syncing • {snapshot.CompanyName}{alterPart}";
            return;
        }

        var syncedPart = snapshot.LastSyncUtc != DateTime.MinValue
            ? $" • synced {AppTime.ToLocal(snapshot.LastSyncUtc):dd-MMM HH:mm:ss}"
            : string.Empty;
        var pausedPart = !snapshot.IsAutoTallyImportEnabled
            ? " • Auto Tally Sync paused"
            : string.Empty;
        TallyLiveStatusText = $"Live Connected • {snapshot.CompanyName}{alterPart}{syncedPart}{pausedPart}";
    }

    private string BuildTallyAuthoritySignature()
    {
        if (_tallyCoordinator is null || NetworkClientRuntime.IsNetworkClient)
            return string.Empty;

        var client = _clientContext.CurrentClient;
        if (client is null)
            return "NO_CLIENT";

        var snapshot = _tallyCoordinator.GetCurrentAuthoritySnapshot();
        if (snapshot is null)
            return $"{client.Id}|{client.FinancialYear}|UNLINKED|{_tallyCoordinator.IsConnected}";

        return $"{snapshot.ClientId}|{snapshot.FinancialYear}|{snapshot.CompanyKey}|{snapshot.IsConnected}|{snapshot.IsLinkedCompanyOpen}|{snapshot.LastAlterId}|{snapshot.LastTallyChangeToken}|{snapshot.LastFyVoucherCount}|{snapshot.LastVoucherCount}|{snapshot.MasterCount}|{snapshot.LastSyncUtc.Ticks}";
    }

    private long GetCurrentSyncedAlterId() =>
        _tallyCoordinator?.GetCurrentAuthoritySnapshot()?.LastAlterId ?? 0L;

    private string FormatLiveRefreshStamp(string prefix)
    {
        var alterId = GetCurrentSyncedAlterId();
        return alterId > 0
            ? $"{prefix} • ALTERID {alterId.ToString("N0", IndianCulture)} • {DateTime.Now:dd-MMM HH:mm:ss}"
            : $"{prefix} {DateTime.Now:dd-MMM HH:mm:ss}";
    }

    private void UpdateCatalogRowFromResult(LedgerVerificationResult result)
    {
        var row = _allPartyCatalog.FirstOrDefault(p =>
            p.PartyLedgerName.Equals(result.PartyLedgerName, StringComparison.OrdinalIgnoreCase));
        if (row is null)
            return;

        row.AahClosingBalance = result.AahClosingBalance;
        row.TallyClosingBalance = result.TallyClosingBalance;
        row.LastStatementClosingBalance = result.StatementClosingBalance;
        row.UnexplainedDifference = result.UnexplainedDifference;
        row.LastVerifiedUtc = result.VerifiedUtc;
        if (!string.IsNullOrWhiteSpace(result.Statement.FilePath))
            row.LastStatementFile = result.Statement.FilePath;
        row.StatusBadge = Math.Abs(result.UnexplainedDifference) < 0.01m && result.ActionRequiredCount == 0
            ? "Verified Green"
            : Math.Abs(result.UnexplainedDifference) < 0.01m
                ? $"Bridge Proven ({result.ActionRequiredCount} Action)"
                : $"Diff {LedgerBalanceTextFormatter.FormatSigned(result.UnexplainedDifference)}";
        ApplyOverviewPartyFilter();
    }

    private PartyVerificationOverviewRow? FindMatchingPartyInCatalog(ParsedPartyStatement parsed, ClientProfile client)
    {
        if (_allPartyCatalog.Count == 0)
            return null;

        var candidateGstin = NormalizeGstin(parsed.PartyGstin);
        if (candidateGstin.Length == 0 && !IsClientOwnGstin(client, parsed.ClientGstin))
            candidateGstin = NormalizeGstin(parsed.ClientGstin);

        if (candidateGstin.Length == 15 && _partyGstinLookupProvider is not null)
        {
            try
            {
                var gstinByLedgerKey = _partyGstinLookupProvider(client.Id, client.FinancialYear);
                var gstinMatches = _allPartyCatalog
                    .Where(p => gstinByLedgerKey.TryGetValue(TallyMasterIdentity.Key(p.PartyLedgerName), out var ledgerGstin) &&
                                NormalizeGstin(ledgerGstin).Equals(candidateGstin, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (gstinMatches.Count == 1)
                    return gstinMatches[0];
                if (gstinMatches.Count > 1)
                {
                    var nameKey = NormalizePartyCompanyKey(parsed.PartyName);
                    return gstinMatches.FirstOrDefault(p =>
                               nameKey.Length > 0 && NormalizePartyCompanyKey(p.PartyLedgerName).Equals(nameKey, StringComparison.OrdinalIgnoreCase))
                           ?? gstinMatches.FirstOrDefault(p => PartyCatalog.Contains(p))
                           ?? gstinMatches[0];
                }
            }
            catch
            {
                // Fall back to PartyName matching cleanly if GSTIN lookup fails.
            }
        }

        if (string.IsNullOrWhiteSpace(parsed.PartyName))
            return null;

        var searchPool = PartyCatalog.Count > 0
            ? PartyCatalog.Concat(_allPartyCatalog.Where(p => !PartyCatalog.Contains(p))).ToList()
            : _allPartyCatalog;

        var exactKey = TallyMasterIdentity.Key(parsed.PartyName);
        var exactMatch = searchPool.FirstOrDefault(p =>
            TallyMasterIdentity.Key(p.PartyLedgerName).Equals(exactKey, StringComparison.OrdinalIgnoreCase));
        if (exactMatch is not null)
            return exactMatch;

        var normalizedStmtName = NormalizePartyCompanyKey(parsed.PartyName);
        if (normalizedStmtName.Length >= 4)
        {
            var normalizedMatch = searchPool.FirstOrDefault(p =>
                NormalizePartyCompanyKey(p.PartyLedgerName).Equals(normalizedStmtName, StringComparison.OrdinalIgnoreCase));
            if (normalizedMatch is not null)
                return normalizedMatch;
        }

        var stmtTokens = ExtractPartyMatchTokens(parsed.PartyName);
        if (stmtTokens.Length >= 2)
        {
            var tokenMatches = searchPool.Where(p =>
            {
                var ledgerTokens = ExtractPartyMatchTokens(p.PartyLedgerName);
                return ledgerTokens.Length > 0 &&
                       (stmtTokens.All(t => ledgerTokens.Contains(t, StringComparer.OrdinalIgnoreCase)) ||
                        ledgerTokens.All(t => stmtTokens.Contains(t, StringComparer.OrdinalIgnoreCase)));
            }).ToList();

            if (tokenMatches.Count == 1)
                return tokenMatches[0];
        }

        return null;
    }

    private static bool IsClientOwnGstin(ClientProfile client, string? gstin)
    {
        var norm = NormalizeGstin(gstin);
        if (norm.Length == 0)
            return false;
        if (NormalizeGstin(client.Gstin).Equals(norm, StringComparison.OrdinalIgnoreCase))
            return true;
        return client.AdditionalGstins is { Count: > 0 } &&
               client.AdditionalGstins.Any(g => NormalizeGstin(g).Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeGstin(string? gstin)
    {
        var norm = new string((gstin ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return norm.Length == 15 ? norm : string.Empty;
    }

    private static string NormalizePartyCompanyKey(string? name)
    {
        var tokens = ExtractPartyMatchTokens(name);
        return string.Concat(tokens).ToUpperInvariant();
    }

    private static string[] ExtractPartyMatchTokens(string? name)
    {
        return (name ?? string.Empty)
            .Split([' ', '-', '_', '.', ',', '&', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2 &&
                        !t.Equals("LIMITED", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("LTD", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("PRIVATE", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("PVT", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("LLP", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("CO", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("COMPANY", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("M/S", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("MS", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isPageActive = false;
        CancelLiveDebounce();
        _liveChangeHub.Changed -= OnLiveChange;
        _clientContext.PropertyChanged -= OnClientContextPropertyChanged;
        VoucherBeingPolicyRuntime.Changed -= OnVoucherBeingPolicyChanged;
        if (_tallyCoordinator is not null)
        {
            _tallyCoordinator.Changed -= OnTallyCoordinatorChanged;
            _tallyCoordinator.AuthoritySynchronized -= OnTallyAuthoritySynchronized;
        }
    }
}
