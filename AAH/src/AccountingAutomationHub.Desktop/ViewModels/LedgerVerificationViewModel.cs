using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Services;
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

public sealed class LedgerLineMatchDisplayRow
{
    public required LedgerVerificationLineMatch Model { get; init; }
    public string DateText => Model.Date == default ? "-" : Model.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public string StatementRefText => Model.StatementLine is { } s
        ? (!string.IsNullOrWhiteSpace(s.OdnOrTaxDocNo) ? s.OdnOrTaxDocNo
            : !string.IsNullOrWhiteSpace(s.DocNo) ? s.DocNo
            : !string.IsNullOrWhiteSpace(s.PaymentRef) ? s.PaymentRef
            : s.StatementType)
        : "-";
    public string StatementTypeText => Model.StatementLine?.StatementType ?? "-";
    public string StatementParticulars => Model.StatementLine?.Particulars ?? (Model.OriginalNarration.Length > 0 ? Model.OriginalNarration : Model.Note);
    public string StatementBookDrText => Model.StatementLine is { BookDebit: > 0m } s ? s.BookDebit.ToString("N2", CultureInfo.InvariantCulture) : "";
    public string StatementBookCrText => Model.StatementLine is { BookCredit: > 0m } s ? s.BookCredit.ToString("N2", CultureInfo.InvariantCulture) : "";
    public string AahVoucherText => Model.AahEntries.Count > 0
        ? string.Join(" + ", Model.AahEntries.Select(e => e.DisplayDoc))
        : "-";
    public string AahDrText => Model.AahDebitTotal > 0m ? Model.AahDebitTotal.ToString("N2", CultureInfo.InvariantCulture) : "";
    public string AahCrText => Model.AahCreditTotal > 0m ? Model.AahCreditTotal.ToString("N2", CultureInfo.InvariantCulture) : "";
    public string TallyVoucherText => Model.TallyEntries.Count > 0
        ? string.Join(" + ", Model.TallyEntries.Select(e => e.DisplayDoc))
        : "-";
    public string TallyDrText => Model.TallyDebitTotal > 0m ? Model.TallyDebitTotal.ToString("N2", CultureInfo.InvariantCulture) : "";
    public string TallyCrText => Model.TallyCreditTotal > 0m ? Model.TallyCreditTotal.ToString("N2", CultureInfo.InvariantCulture) : "";
    public string SignedDiffText => Math.Abs(Model.SignedDifference) < 0.005m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(Model.SignedDifference);
    public string StatusBadge => Model.Status switch
    {
        LedgerMatchStatus.Matched3Way => "MATCHED (GREEN)",
        LedgerMatchStatus.MatchedRounding => $"MATCHED +-RND ({Model.RoundingDelta:0.00})",
        LedgerMatchStatus.ContraLoop => "CONTRA LOOP",
        LedgerMatchStatus.CrossLedgerAlert => "CROSS-LEDGER ALERT",
        LedgerMatchStatus.TallyAahMismatch => "AAH <-> TALLY DRIFT",
        LedgerMatchStatus.MissingInBooks => "MISSING IN BOOKS",
        LedgerMatchStatus.MissingInTally => "MISSING IN TALLY",
        LedgerMatchStatus.MissingInStatement => "EXTRA IN BOOKS",
        _ => Model.Status.ToString()
    };
    public string StatusCategory => Model.Status switch
    {
        LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding => "Green",
        LedgerMatchStatus.ContraLoop => "Blue",
        LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch => "Amber",
        _ => "Red"
    };
    public string BucketText => Model.Bucket.ToString();
    public string ClusterLabel => Model.ClusterLabel;
    public string MatchRule => Model.MatchRule;
    public string Note => Model.Note;
    public bool CanTakeAction => Model.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop);
    public string ActionButtonLabel => Model.Status switch
    {
        LedgerMatchStatus.CrossLedgerAlert => "Re-Map",
        LedgerMatchStatus.TallyAahMismatch => "Inspect / Sync",
        LedgerMatchStatus.MissingInBooks => "Create Voucher",
        _ => "Fix / Voucher"
    };
}

public sealed class DailyBalanceDisplayRow
{
    public required DailyBalanceComparisonRow Model { get; init; }
    public string DateText => Model.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public string StatementMovementText => $"Dr {Model.StatementDebit:N2} / Cr {Model.StatementCredit:N2}";
    public string StatementBalanceText => LedgerBalanceTextFormatter.FormatSigned(Model.StatementRunningBalance);
    public string AahBalanceText => LedgerBalanceTextFormatter.FormatSigned(Model.AahRunningBalance);
    public string TallyBalanceText => LedgerBalanceTextFormatter.FormatSigned(Model.TallyRunningBalance);
    public string DiffVsStmtText => Math.Abs(Model.DifferenceVsStatement) < 0.01m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(Model.DifferenceVsStatement);
    public string AahVsTallyText => Math.Abs(Model.AahVsTallyDifference) < 0.01m ? "0.00" : LedgerBalanceTextFormatter.FormatSigned(Model.AahVsTallyDifference);
    public string StatusCategory => Math.Abs(Model.DifferenceVsStatement) < 0.50m && Math.Abs(Model.AahVsTallyDifference) < 0.50m ? "Green" : "Red";
    public string StatusBadge => StatusCategory == "Green" ? "DAILY MATCHED" : "VARIANCE";
    public string Note => Model.Note;
}

public sealed class MonthlyClosingDisplayRow
{
    public required MonthlyClosingVerificationRow Model { get; init; }
    public string MonthLabel => Model.MonthLabel;
    public string StatementOpeningText => LedgerBalanceTextFormatter.FormatSigned(Model.StatementOpening);
    public string StatementMovementText => $"Dr {Model.StatementDebit:N2} / Cr {Model.StatementCredit:N2}";
    public string StatementClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.StatementClosing);
    public string AahOpeningText => LedgerBalanceTextFormatter.FormatSigned(Model.AahOpening);
    public string AahMovementText => $"Dr {Model.AahDebit:N2} / Cr {Model.AahCredit:N2}";
    public string AahClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.AahClosing);
    public string TallyClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.TallyClosing);
    public string StatusBadge => Model.StatusBadge;
    public string StatusCategory => Model.ClosingMatchedBetweenStmtAndAah && Model.TallyMatchesAah
        ? "Green"
        : (Model.DateVarianceOnly || Model.MovementMatchedBetweenStmtAndAah ? "Amber" : "Red");
    public string Note => Model.Note;
}

public sealed class BridgeBucketDisplayRow
{
    public required ReconciliationBridgeBucket Model { get; init; }
    public string Title => Model.Title;
    public string BucketName => Model.Bucket.ToString();
    public int EntryCount => Model.EntryCount;
    public string GrossDrCrText => $"Dr {Model.GrossDebit:N2} / Cr {Model.GrossCredit:N2}";
    public string SignedDeltaText => LedgerBalanceTextFormatter.FormatSigned(Model.SignedAdjustmentDelta);
    public string SuggestedActionText => Model.SuggestedAction.ToString();
    public string SuggestedContraLedger => string.IsNullOrWhiteSpace(Model.SuggestedContraLedger) ? "(Select Counter Ledger)" : Model.SuggestedContraLedger;
    public string StatusText => Model.IsResolved ? "Resolved" : "Pending";
}

public sealed class PeriodClusterDisplayRow
{
    public required PeriodEntryCluster Model { get; init; }
    public string DisplayName => Model.DisplayName;
    public int EntryCount => Model.EntryCount;
    public string TotalDrCrText => $"Dr {Model.TotalBookDebit:N2} / Cr {Model.TotalBookCredit:N2}";
    public string NetSignedText => LedgerBalanceTextFormatter.FormatSigned(Model.NetSignedAmount);
    public string SuggestedContraLedger => string.IsNullOrWhiteSpace(Model.SuggestedContraLedger) ? "(Select Counter Ledger)" : Model.SuggestedContraLedger;
    public string SampleNarration => Model.SampleNarration;
}

public sealed class LedgerVerificationViewModel : PageViewModel, IDisposable
{
    private readonly ActiveClientContext _clientContext;
    private readonly IPartyLedgerVerificationService _verificationService;
    private readonly IPartyLedgerBookSource _bookSource;
    private readonly ILedgerVerificationRepository _verificationRepository;
    private readonly IPartyVoucherActionService _actionService;
    private readonly IPartyReconciliationWorkbookExporter _workbookExporter;
    private readonly AccountingLiveChangeHub _liveChangeHub;

    private PartyVerificationOverviewRow? _selectedParty;
    private string _selectedPartyName = string.Empty;
    private string _partySearchText = string.Empty;
    private string _statementFilePath = string.Empty;
    private StatementPerspectiveChoice _selectedPerspective;
    private LedgerVerificationResult? _currentResult;
    private bool _isBusy;
    private string _statusMessage = "Select a Party Ledger and upload its PDF / Excel / CSV / Scanned Statement to run 3-Way Verification.";
    private int _selectedTabIndex;
    private string _lineFilterMode = "All";
    private string _lineSearchText = string.Empty;

    // Direct Action & Voucher Creator modal state
    private bool _isActionModalOpen;
    private string _actionTitle = string.Empty;
    private string _actionSubtitle = string.Empty;
    private ActionKindChoice _selectedActionKind;
    private string _selectedVoucherType = "Journal";
    private DateTime _actionDate = DateTime.Today;
    private decimal _actionAmount;
    private bool _counterIsDebit = true;
    private bool _allowCrossSideLedgers;
    private string _counterLedgerSearchText = string.Empty;
    private LedgerMasterSummaryItem? _selectedCounterLedger;
    private string _actionReference = string.Empty;
    private string _rawNarration = string.Empty;
    private bool _propagateToRelatedEntries = true;
    private bool _consolidateBatch;
    private bool _learnRuleOnApply = true;
    private bool _queueOrExportToTally = true;
    private bool _isCrossSideConfirmationVisible;
    private string _crossSideWarningText = string.Empty;
    private DiscrepancyBucketKind _actionBucket = DiscrepancyBucketKind.OtherDifference;
    private string _actionClusterKey = string.Empty;
    private string _actionSampleRemarks = string.Empty;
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
        AccountingLiveChangeHub liveChangeHub)
        : base("Ledger Verification", "3-Way Statement <-> AAH Books <-> Tally XML Verification, Whole-Period Mapping & Direct Voucher Creator")
    {
        _clientContext = clientContext;
        _verificationService = verificationService;
        _bookSource = bookSource;
        _verificationRepository = verificationRepository;
        _actionService = actionService;
        _workbookExporter = workbookExporter;
        _liveChangeHub = liveChangeHub;

        PerspectiveOptions =
        [
            new StatementPerspectiveChoice(StatementPerspective.Auto, "Auto-Detect Perspective"),
            new StatementPerspectiveChoice(StatementPerspective.VendorMirror, "Party Statement (Vendor/Customer Mirror)"),
            new StatementPerspectiveChoice(StatementPerspective.DirectBooks, "Client Tally Ledger Orientation")
        ];
        _selectedPerspective = PerspectiveOptions[0];

        ActionKindOptions =
        [
            new ActionKindChoice(DirectVoucherActionKind.BankLedgerRemap, "Re-Map Existing Bank / Cash Entry"),
            new ActionKindChoice(DirectVoucherActionKind.JournalVoucher, "Create Journal Voucher"),
            new ActionKindChoice(DirectVoucherActionKind.CashOrPaymentReceipt, "Create Cash Payment / Receipt"),
            new ActionKindChoice(DirectVoucherActionKind.PurchaseOrDebitNote, "Create Purchase / Debit Note"),
            new ActionKindChoice(DirectVoucherActionKind.SalesOrCreditNote, "Create Sales / Credit Note")
        ];
        _selectedActionKind = ActionKindOptions[1];

        VoucherTypeOptions = ["Journal", "Payment", "Receipt", "Purchase", "Debit Note", "Sales", "Credit Note"];

        RefreshPartiesCommand = new RelayCommand(RefreshCatalog);
        BrowseAndVerifyCommand = new AsyncRelayCommand(BrowseAndVerifyAsync, () => !IsBusy && SelectedParty is not null);
        ReVerifyCommand = new AsyncRelayCommand(ReVerifyCurrentAsync, () => !IsBusy && SelectedParty is not null && File.Exists(StatementFilePath));
        ExportWorkbookCommand = new RelayCommand(ExportWorkbook, () => _currentResult is not null);

        SetLineFilterCommand = new ObjectActionCommand(param =>
        {
            if (param is string mode && !string.IsNullOrWhiteSpace(mode))
            {
                LineFilterMode = mode;
            }
        });

        OpenActionForLineCommand = new ObjectActionCommand(param =>
        {
            if (param is LedgerLineMatchDisplayRow row)
                OpenDirectActionForLines([row.Model], null);
        });

        OpenActionForBucketCommand = new ObjectActionCommand(param =>
        {
            if (param is BridgeBucketDisplayRow bucket && _currentResult is not null)
            {
                var matchedLines = _currentResult.LineMatches
                    .Where(l => bucket.Model.RowKeys.Contains(l.RowKey, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                OpenDirectActionForLines(matchedLines, bucket.Model);
            }
        });

        OpenActionForClusterCommand = new ObjectActionCommand(param =>
        {
            if (param is PeriodClusterDisplayRow cluster && _currentResult is not null)
            {
                var matchedLines = _currentResult.LineMatches
                    .Where(l => cluster.Model.RowKeys.Contains(l.RowKey, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                OpenDirectActionForLines(matchedLines, null, cluster.Model);
            }
        });

        SelectOverviewPartyCommand = new ObjectActionCommand(param =>
        {
            if (param is PartyVerificationOverviewRow row)
            {
                SelectedParty = row;
                SelectedTabIndex = 0;
            }
        });

        CloseActionModalCommand = new RelayCommand(CloseActionModal);
        ApplyDirectActionCommand = new AsyncRelayCommand(() => ExecuteDirectActionAsync(confirmCrossSide: false), () => !IsBusy && IsActionModalOpen);
        ConfirmCrossSideAndApplyCommand = new AsyncRelayCommand(() => ExecuteDirectActionAsync(confirmCrossSide: true), () => !IsBusy && IsActionModalOpen);
        CancelCrossSideConfirmationCommand = new RelayCommand(() =>
        {
            IsCrossSideConfirmationVisible = false;
            CrossSideWarningText = string.Empty;
        });

        _liveChangeHub.Changed += OnLiveChange;
    }

    public IReadOnlyList<StatementPerspectiveChoice> PerspectiveOptions { get; }
    public IReadOnlyList<ActionKindChoice> ActionKindOptions { get; }
    public IReadOnlyList<string> VoucherTypeOptions { get; }

    public ObservableCollection<PartyVerificationOverviewRow> PartyCatalog { get; } = [];
    public ObservableCollection<LedgerLineMatchDisplayRow> FilteredLineMatches { get; } = [];
    public ObservableCollection<DailyBalanceDisplayRow> DailyRows { get; } = [];
    public ObservableCollection<MonthlyClosingDisplayRow> MonthlyRows { get; } = [];
    public ObservableCollection<BridgeBucketDisplayRow> BridgeBuckets { get; } = [];
    public ObservableCollection<PeriodClusterDisplayRow> PeriodClusters { get; } = [];
    public ObservableCollection<PartyStatementFormatProfile> SavedFormatProfiles { get; } = [];
    public ObservableCollection<PartyStatementNarrationRule> SavedNarrationRules { get; } = [];
    public ObservableCollection<LedgerMasterSummaryItem> CounterLedgerOptions { get; } = [];
    public ObservableCollection<DirectVoucherLineDraft> LiveDrCrPreview { get; } = [];

    public ICommand RefreshPartiesCommand { get; }
    public AsyncRelayCommand BrowseAndVerifyCommand { get; }
    public AsyncRelayCommand ReVerifyCommand { get; }
    public RelayCommand ExportWorkbookCommand { get; }
    public ICommand SetLineFilterCommand { get; }
    public ICommand OpenActionForLineCommand { get; }
    public ICommand OpenActionForBucketCommand { get; }
    public ICommand OpenActionForClusterCommand { get; }
    public ICommand SelectOverviewPartyCommand { get; }
    public ICommand CloseActionModalCommand { get; }
    public AsyncRelayCommand ApplyDirectActionCommand { get; }
    public AsyncRelayCommand ConfirmCrossSideAndApplyCommand { get; }
    public ICommand CancelCrossSideConfirmationCommand { get; }

    public PartyVerificationOverviewRow? SelectedParty
    {
        get => _selectedParty;
        set
        {
            if (SetProperty(ref _selectedParty, value))
            {
                _selectedPartyName = value?.PartyLedgerName ?? string.Empty;
                OnPropertyChanged(nameof(SelectedPartyName));
                if (value is not null && !string.IsNullOrWhiteSpace(value.LastStatementFile) && File.Exists(value.LastStatementFile))
                {
                    StatementFilePath = value.LastStatementFile;
                }
                LoadSavedSnapshotForSelectedParty();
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
            if (SetProperty(ref _statementFilePath, value))
            {
                OnPropertyChanged(nameof(StatementFileName));
                ReVerifyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatementFileName => string.IsNullOrWhiteSpace(StatementFilePath)
        ? "No statement loaded"
        : Path.GetFileName(StatementFilePath);

    public StatementPerspectiveChoice SelectedPerspective
    {
        get => _selectedPerspective;
        set => SetProperty(ref _selectedPerspective, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                BrowseAndVerifyCommand.RaiseCanExecuteChanged();
                ReVerifyCommand.RaiseCanExecuteChanged();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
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

    public bool HasActiveResult => _currentResult is not null;
    public string CompanyCaption => _clientContext.CurrentClient is { } c
        ? $"{(string.IsNullOrWhiteSpace(c.LegalName) ? c.ClientName : c.LegalName)}  •  FY {c.FinancialYear}"
        : "No Client Selected";

    public string DetectedFormatSummary => _currentResult?.Statement is { } s
        ? $"{s.SourceFormat} ({s.FormatProfile.DisplayName})  •  {s.Perspective}  •  {s.Lines.Count} line(s)  •  Confidence {s.FormatProfile.LastConfidence:P0}"
        : "Awaiting PDF / Excel / CSV / Scan";

    public string StatementClosingText => _currentResult is not null
        ? LedgerBalanceTextFormatter.FormatSigned(_currentResult.StatementClosingBalance)
        : "0.00";

    public string AahClosingText => _currentResult is not null
        ? LedgerBalanceTextFormatter.FormatSigned(_currentResult.AahClosingBalance)
        : "0.00";

    public string TallyClosingText => _currentResult is not null
        ? LedgerBalanceTextFormatter.FormatSigned(_currentResult.TallyClosingBalance)
        : "0.00";

    public string TallyVsAahStatusText
    {
        get
        {
            if (_currentResult is null) return "-";
            var drift = _currentResult.TallyClosingBalance - _currentResult.AahClosingBalance;
            return Math.Abs(drift) < 0.01m
                ? "Tally <-> AAH Exact Match (0.00)"
                : $"Tally Drift: {LedgerBalanceTextFormatter.FormatSigned(drift)}";
        }
    }

    public string UnexplainedDifferenceText => _currentResult is not null
        ? (Math.Abs(_currentResult.UnexplainedDifference) < 0.01m
            ? "0.00 (100% Bridged)"
            : LedgerBalanceTextFormatter.FormatSigned(_currentResult.UnexplainedDifference))
        : "0.00";

    public bool IsZeroUnexplained => _currentResult is not null && Math.Abs(_currentResult.UnexplainedDifference) < 0.05m;

    public string MatchedCountText => _currentResult is null
        ? "0"
        : (_currentResult.Matched3WayCount + _currentResult.MatchedRoundingCount).ToString(CultureInfo.InvariantCulture);

    public string ContraLoopCountText => _currentResult is null ? "0" : _currentResult.ContraLoopCount.ToString(CultureInfo.InvariantCulture);
    public string CrossLedgerCountText => _currentResult is null ? "0" : _currentResult.CrossLedgerAlertCount.ToString(CultureInfo.InvariantCulture);
    public string ActionRequiredCountText => _currentResult is null ? "0" : _currentResult.ActionRequiredCount.ToString(CultureInfo.InvariantCulture);

    public string SecurityDepositCompareText
    {
        get
        {
            if (_currentResult is null) return "-";
            var stmtSd = _currentResult.Statement.SecurityDepositAmount;
            if (!stmtSd.HasValue && _currentResult.SecurityDepositBooksBalance == 0m)
                return "No SPL Security Deposit detected";
            return $"Stmt SD: {(stmtSd?.ToString("N2", CultureInfo.InvariantCulture) ?? "0.00")}  |  Books ({_currentResult.SecurityDepositBooksLedger}): {LedgerBalanceTextFormatter.FormatSigned(_currentResult.SecurityDepositBooksBalance)}";
        }
    }

    // =========================================================================
    // Direct Action Modal Properties
    // =========================================================================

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

    public ActionKindChoice SelectedActionKind
    {
        get => _selectedActionKind;
        set
        {
            if (SetProperty(ref _selectedActionKind, value) && value is not null)
            {
                SelectedVoucherType = value.Value switch
                {
                    DirectVoucherActionKind.BankLedgerRemap => "Payment",
                    DirectVoucherActionKind.CashOrPaymentReceipt => CounterIsDebit ? "Receipt" : "Payment",
                    DirectVoucherActionKind.PurchaseOrDebitNote => "Debit Note",
                    DirectVoucherActionKind.SalesOrCreditNote => "Credit Note",
                    _ => "Journal"
                };
                RebuildLiveDrCrPreview();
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
                OnPropertyChanged(nameof(EffectiveNarrationPreview));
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
                RebuildLiveDrCrPreview();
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
                ReloadCounterLedgerOptions();
                RebuildLiveDrCrPreview();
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
                RebuildLiveDrCrPreview();
                IsCrossSideConfirmationVisible = false;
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
            }
        }
    }

    public string EffectiveNarrationPreview => VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(RawNarration, SelectedVoucherType);

    public string BeingPolicyHint => VoucherBeingPolicyRuntime.Current.IsEnabledForVoucherType(SelectedVoucherType)
        ? $"Settings 'Add Being' is ON for {SelectedVoucherType} -> will post with 'Being ' prefix automatically."
        : $"Settings 'Add Being' is OFF for {SelectedVoucherType} -> original statement narration pastes verbatim.";

    public bool PropagateToRelatedEntries
    {
        get => _propagateToRelatedEntries;
        set
        {
            if (SetProperty(ref _propagateToRelatedEntries, value))
            {
                OnPropertyChanged(nameof(BatchTargetSummary));
                RebuildLiveDrCrPreview();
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
                RebuildLiveDrCrPreview();
            }
        }
    }

    public bool LearnRuleOnApply { get => _learnRuleOnApply; set => SetProperty(ref _learnRuleOnApply, value); }
    public bool QueueOrExportToTally { get => _queueOrExportToTally; set => SetProperty(ref _queueOrExportToTally, value); }

    public string BatchTargetSummary => _relatedClusterLines.Count > 1 && PropagateToRelatedEntries
        ? $"Whole-Period Map: Will apply across all {_relatedClusterLines.Count} similar entries in FY ({_relatedClusterLines.Sum(l => Math.Max(l.StatementLine?.BookDebit ?? 0m, l.StatementLine?.BookCredit ?? 0m)):N2})"
        : $"Single Target: {_actionTargetLines.Count} selected item(s)";

    public bool IsCrossSideConfirmationVisible
    {
        get => _isCrossSideConfirmationVisible;
        private set => SetProperty(ref _isCrossSideConfirmationVisible, value);
    }

    public string CrossSideWarningText
    {
        get => _crossSideWarningText;
        private set => SetProperty(ref _crossSideWarningText, value);
    }

    // =========================================================================
    // Public Entry Points
    // =========================================================================

    public void PrepareForDisplay()
    {
        OnPropertyChanged(nameof(CompanyCaption));
        RefreshCatalog();
        RefreshLearnedLists();
        if (_currentResult is null && SelectedParty is not null)
        {
            LoadSavedSnapshotForSelectedParty();
        }
    }

    public void OpenParty(string partyLedgerName, string? statementFilePath = null)
    {
        PrepareForDisplay();
        if (string.IsNullOrWhiteSpace(partyLedgerName))
            return;

        var key = TallyMasterIdentity.Key(partyLedgerName);
        var match = _allPartyCatalog.FirstOrDefault(p =>
            TallyMasterIdentity.Key(p.PartyLedgerName).Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? _allPartyCatalog.FirstOrDefault(p =>
                p.PartyLedgerName.Contains(partyLedgerName, StringComparison.OrdinalIgnoreCase));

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

    public void RefreshCatalog()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            _allPartyCatalog = [];
            PartyCatalog.Clear();
            return;
        }

        _allPartyCatalog = _bookSource.ListPartyLedgers(client.Id, client.FinancialYear).ToList();
        ApplyPartyCatalogFilter();

        if (SelectedParty is null && _allPartyCatalog.Count > 0)
        {
            var firstVerified = _allPartyCatalog.FirstOrDefault(p => p.LastVerifiedUtc.HasValue)
                ?? _allPartyCatalog[0];
            SelectedParty = firstVerified;
        }
        else if (SelectedParty is not null)
        {
            var reselect = _allPartyCatalog.FirstOrDefault(p =>
                p.PartyLedgerName.Equals(SelectedParty.PartyLedgerName, StringComparison.OrdinalIgnoreCase));
            if (reselect is not null)
                SelectedParty = reselect;
        }
    }

    // =========================================================================
    // Verification Execution
    // =========================================================================

    private async Task BrowseAndVerifyAsync()
    {
        if (SelectedParty is null || _clientContext.CurrentClient is null)
            return;

        var dialog = new OpenFileDialog
        {
            Title = $"Select Party Statement for {SelectedParty.PartyLedgerName}",
            Filter = "All Statement Formats|*.pdf;*.xlsx;*.xls;*.xlsb;*.csv;*.txt;*.png;*.jpg;*.jpeg;*.tif;*.tiff|PDF Statements|*.pdf|Excel & CSV Statements|*.xlsx;*.xls;*.xlsb;*.csv|Images (OCR)|*.png;*.jpg;*.jpeg;*.tif;*.tiff"
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        StatementFilePath = dialog.FileName;
        await ReVerifyCurrentAsync();
    }

    private async Task ReVerifyCurrentAsync()
    {
        var client = _clientContext.CurrentClient;
        if (client is null || SelectedParty is null || string.IsNullOrWhiteSpace(StatementFilePath) || !File.Exists(StatementFilePath))
            return;

        IsBusy = true;
        StatusMessage = $"Parsing & running 3-Way Verification for {SelectedParty.PartyLedgerName}...";
        try
        {
            var partyName = SelectedParty.PartyLedgerName;
            var filePath = StatementFilePath;
            var perspective = SelectedPerspective.Value;

            var result = await Task.Run(() =>
                _verificationService.VerifyAsync(
                    client.Id,
                    client.FinancialYear,
                    partyName,
                    filePath,
                    profileOverride: null,
                    perspectiveOverride: perspective == StatementPerspective.Auto ? null : perspective,
                    CancellationToken.None));

            ApplyVerificationResult(result);
            RefreshCatalog();
            RefreshLearnedLists();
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

    private void LoadSavedSnapshotForSelectedParty()
    {
        var client = _clientContext.CurrentClient;
        if (client is null || SelectedParty is null)
            return;

        var saved = _verificationRepository.GetLatestVerificationSnapshot(client.Id, client.FinancialYear, SelectedParty.PartyLedgerName);
        if (saved is not null)
        {
            ApplyVerificationResult(saved);
            if (!string.IsNullOrWhiteSpace(saved.Statement.FilePath))
                StatementFilePath = saved.Statement.FilePath;
            StatusMessage = $"Loaded saved verification snapshot for {SelectedParty.PartyLedgerName} ({saved.VerifiedUtc.ToLocalTime():dd-MMM HH:mm}).";
        }
        else
        {
            ClearCurrentResult();
            StatusMessage = $"Ready for {SelectedParty.PartyLedgerName} — upload PDF / Excel / CSV / Scan statement to verify.";
        }
    }

    private void ApplyVerificationResult(LedgerVerificationResult result)
    {
        _currentResult = result;
        DailyRows.Clear();
        foreach (var d in result.DailyRows) DailyRows.Add(new DailyBalanceDisplayRow { Model = d });

        MonthlyRows.Clear();
        foreach (var m in result.MonthlyRows) MonthlyRows.Add(new MonthlyClosingDisplayRow { Model = m });

        BridgeBuckets.Clear();
        foreach (var b in result.BridgeBuckets) BridgeBuckets.Add(new BridgeBucketDisplayRow { Model = b });

        PeriodClusters.Clear();
        foreach (var c in result.SimilarClusters) PeriodClusters.Add(new PeriodClusterDisplayRow { Model = c });

        ApplyLineMatchFilter();
        NotifyResultSummaryProperties();
        ExportWorkbookCommand.RaiseCanExecuteChanged();
    }

    private void ClearCurrentResult()
    {
        _currentResult = null;
        FilteredLineMatches.Clear();
        DailyRows.Clear();
        MonthlyRows.Clear();
        BridgeBuckets.Clear();
        PeriodClusters.Clear();
        NotifyResultSummaryProperties();
        ExportWorkbookCommand.RaiseCanExecuteChanged();
    }

    private void NotifyResultSummaryProperties()
    {
        OnPropertyChanged(nameof(HasActiveResult));
        OnPropertyChanged(nameof(DetectedFormatSummary));
        OnPropertyChanged(nameof(StatementClosingText));
        OnPropertyChanged(nameof(AahClosingText));
        OnPropertyChanged(nameof(TallyClosingText));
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
        PartyCatalog.Clear();
        var q = (PartySearchText ?? string.Empty).Trim();
        var items = q.Length == 0
            ? _allPartyCatalog
            : _allPartyCatalog.Where(p =>
                p.PartyLedgerName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.ParentGroup.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.StatusBadge.Contains(q, StringComparison.OrdinalIgnoreCase));
        foreach (var item in items)
            PartyCatalog.Add(item);
    }

    private void ApplyLineMatchFilter()
    {
        FilteredLineMatches.Clear();
        if (_currentResult is null) return;

        var q = (LineSearchText ?? string.Empty).Trim();
        var filtered = _currentResult.LineMatches.Where(l =>
        {
            var modeOk = LineFilterMode switch
            {
                "Matched" => l.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding,
                "ActionRequired" => l.Status is LedgerMatchStatus.MissingInBooks or LedgerMatchStatus.MissingInTally or LedgerMatchStatus.MissingInStatement or LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch,
                "TallyDiff" => l.Status is LedgerMatchStatus.TallyAahMismatch or LedgerMatchStatus.MissingInTally,
                "Contra" => l.Status == LedgerMatchStatus.ContraLoop,
                "CrossLedger" => l.Status == LedgerMatchStatus.CrossLedgerAlert,
                _ => true
            };
            if (!modeOk) return false;
            if (q.Length == 0) return true;

            return (l.StatementLine?.Particulars?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (l.StatementLine?.OdnOrTaxDocNo?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (l.StatementLine?.DocNo?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (l.StatementLine?.PaymentRef?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || l.AahEntries.Any(a => a.VoucherNumber.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Narration.Contains(q, StringComparison.OrdinalIgnoreCase))
                || l.TallyEntries.Any(t => t.VoucherNumber.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Narration.Contains(q, StringComparison.OrdinalIgnoreCase))
                || l.ClusterLabel.Contains(q, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var l in filtered)
            FilteredLineMatches.Add(new LedgerLineMatchDisplayRow { Model = l });
    }

    private void RefreshLearnedLists()
    {
        SavedFormatProfiles.Clear();
        foreach (var p in _verificationRepository.GetFormatProfiles())
            SavedFormatProfiles.Add(p);

        SavedNarrationRules.Clear();
        foreach (var r in _verificationRepository.GetNarrationRules())
            SavedNarrationRules.Add(r);
    }

    private void ExportWorkbook()
    {
        if (_currentResult is null) return;
        var dlg = new SaveFileDialog
        {
            Title = "Export Ledger Verification Workbook",
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = $"LedgerVerification_{SanitizeFileName(_currentResult.PartyLedgerName)}_{_currentResult.FinancialYear}.xlsx"
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        try
        {
            _workbookExporter.ExportWorkbook(dlg.FileName, _currentResult);
            StatusMessage = $"Exported 5-sheet verification workbook -> {dlg.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Export failed: {ex.Message}";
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
        if (targetLines.Count == 0 && bucket is null) return;

        _actionTargetLines = targetLines;
        var first = targetLines.FirstOrDefault();
        var clusterKey = cluster?.NormalizedKey
            ?? bucket?.NormalizedClusterKey
            ?? first?.NormalizedClusterKey
            ?? string.Empty;

        _relatedClusterLines = _currentResult is not null && !string.IsNullOrWhiteSpace(clusterKey)
            ? _currentResult.LineMatches
                .Where(l => !l.IsResolved
                    && l.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop)
                    && l.NormalizedClusterKey.Equals(clusterKey, StringComparison.OrdinalIgnoreCase))
                .ToList()
            : targetLines;

        if (_relatedClusterLines.Count == 0)
            _relatedClusterLines = targetLines;

        var desiredKind = bucket?.SuggestedAction
            ?? cluster?.SuggestedAction
            ?? first?.SuggestedAction
            ?? DirectVoucherActionKind.JournalVoucher;
        if (desiredKind is DirectVoucherActionKind.None or DirectVoucherActionKind.InspectTallyVoucher)
            desiredKind = DirectVoucherActionKind.JournalVoucher;

        _actionBucket = bucket?.Bucket ?? cluster?.Bucket ?? first?.Bucket ?? DiscrepancyBucketKind.OtherDifference;
        _actionClusterKey = clusterKey;
        _bankRemapTarget = bucket?.CrossLedgerHit ?? first?.CrossLedgerHit;
        _actionSampleRemarks = cluster?.SampleNarration
            ?? bucket?.OriginalNarration
            ?? first?.OriginalNarration
            ?? first?.StatementLine?.Particulars
            ?? string.Empty;

        ActionTitle = desiredKind == DirectVoucherActionKind.BankLedgerRemap
            ? $"Re-Map Cross-Ledger Entry ({_bankRemapTarget?.MappedLedgerName ?? "Other Ledger"})"
            : $"Create / Map Voucher -> {SelectedPartyName}";
        ActionSubtitle = bucket?.Title ?? cluster?.DisplayName ?? first?.ClusterLabel ?? "Direct Ledger Resolution";

        SelectedActionKind = ActionKindOptions.FirstOrDefault(o => o.Value == desiredKind) ?? ActionKindOptions[1];
        ActionDate = bucket?.RepresentativeDate != default
            ? bucket!.RepresentativeDate
            : (first?.Date != default ? first!.Date : DateTime.Today);

        var signedDelta = bucket is not null
            ? bucket.SignedAdjustmentDelta
            : targetLines.Sum(l => (l.StatementLine?.BookDebit ?? 0m) - (l.StatementLine?.BookCredit ?? 0m));

        // Positive delta -> books need Debit to Party -> Counter ledger is Cr.
        // Negative delta -> books need Credit to Party -> Counter ledger is Dr.
        _allowCrossSideLedgers = false;
        OnPropertyChanged(nameof(AllowCrossSideLedgers));
        _counterIsDebit = signedDelta <= 0m;
        OnPropertyChanged(nameof(CounterIsDebit));
        OnPropertyChanged(nameof(CounterIsCredit));
        OnPropertyChanged(nameof(DrCrSideBanner));

        ActionAmount = Math.Round(Math.Abs(signedDelta) > 0.01m
            ? Math.Abs(signedDelta)
            : targetLines.Sum(l => Math.Max(l.StatementLine?.BookDebit ?? 0m, l.StatementLine?.BookCredit ?? 0m)), 2, MidpointRounding.AwayFromZero);

        ActionReference = first?.StatementLine?.BestDocumentKey ?? string.Empty;
        // Paste original statement narration verbatim by default — never add "Being " unless Settings specifies it.
        RawNarration = !string.IsNullOrWhiteSpace(first?.OriginalNarration)
            ? first.OriginalNarration
            : _actionSampleRemarks;

        PropagateToRelatedEntries = _relatedClusterLines.Count > 1;
        ConsolidateBatch = _actionBucket == DiscrepancyBucketKind.InvoiceRounding || _relatedClusterLines.Count > 2;
        LearnRuleOnApply = true;
        QueueOrExportToTally = true;
        IsCrossSideConfirmationVisible = false;
        CrossSideWarningText = string.Empty;

        ReloadCounterLedgerOptions();

        var suggestedLedger = bucket?.SuggestedContraLedger
            ?? cluster?.SuggestedContraLedger
            ?? first?.SuggestedContraLedger
            ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(suggestedLedger))
        {
            var matched = CounterLedgerOptions.FirstOrDefault(l =>
                l.Name.Equals(suggestedLedger, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                SelectedCounterLedger = matched;
        }
        SelectedCounterLedger ??= CounterLedgerOptions.FirstOrDefault();

        RebuildLiveDrCrPreview();
        OnPropertyChanged(nameof(BatchTargetSummary));
        OnPropertyChanged(nameof(BeingPolicyHint));
        IsActionModalOpen = true;
    }

    private void ReloadCounterLedgerOptions()
    {
        var client = _clientContext.CurrentClient;
        CounterLedgerOptions.Clear();
        if (client is null) return;

        var items = _actionService.GetFilteredCounterLedgers(
            client.Id,
            client.FinancialYear,
            CounterIsDebit,
            AllowCrossSideLedgers);

        var q = (CounterLedgerSearchText ?? string.Empty).Trim();
        var filtered = q.Length == 0
            ? items
            : items.Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.ParentGroup.Contains(q, StringComparison.OrdinalIgnoreCase));

        var prevName = SelectedCounterLedger?.Name;
        foreach (var item in filtered)
            CounterLedgerOptions.Add(item);

        if (!string.IsNullOrWhiteSpace(prevName))
            SelectedCounterLedger = CounterLedgerOptions.FirstOrDefault(c => c.Name.Equals(prevName, StringComparison.OrdinalIgnoreCase))
                ?? CounterLedgerOptions.FirstOrDefault();
    }

    private void RebuildLiveDrCrPreview()
    {
        LiveDrCrPreview.Clear();
        if (string.IsNullOrWhiteSpace(SelectedPartyName) || ActionAmount <= 0m)
            return;

        if (SelectedActionKind.Value == DirectVoucherActionKind.BankLedgerRemap)
        {
            LiveDrCrPreview.Add(new DirectVoucherLineDraft
            {
                DrCr = CounterIsDebit ? "Cr" : "Dr",
                LedgerName = SelectedPartyName,
                ParentGroup = "Re-Mapped Party",
                Amount = ActionAmount,
                LedgerNaturalSide = LedgerNaturalSide.PartyOrNeutral,
                IsAnchorParty = true
            });
            return;
        }

        var counter = SelectedCounterLedger;
        var counterLine = new DirectVoucherLineDraft
        {
            DrCr = CounterIsDebit ? "Dr" : "Cr",
            LedgerName = counter?.Name ?? "(Select Counter Ledger)",
            ParentGroup = counter?.ParentGroup ?? string.Empty,
            Amount = ActionAmount,
            LedgerNaturalSide = counter?.NaturalSide ?? LedgerNaturalSide.Unknown,
            IsAnchorParty = false
        };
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
            LiveDrCrPreview.Add(counterLine);
            LiveDrCrPreview.Add(partyLine);
        }
        else
        {
            LiveDrCrPreview.Add(partyLine);
            LiveDrCrPreview.Add(counterLine);
        }
    }

    private async Task ExecuteDirectActionAsync(bool confirmCrossSide)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || string.IsNullOrWhiteSpace(SelectedPartyName))
            return;

        if (SelectedActionKind.Value != DirectVoucherActionKind.BankLedgerRemap && SelectedCounterLedger is null)
        {
            StatusMessage = "Select a Counter Ledger before applying.";
            return;
        }

        var targetBatch = PropagateToRelatedEntries && _relatedClusterLines.Count > 0
            ? _relatedClusterLines
            : _actionTargetLines;

        var request = new DirectVoucherDraftRequest
        {
            ClientId = client.Id,
            FinancialYear = client.FinancialYear,
            PartyLedgerName = SelectedPartyName,
            PartyGstin = _currentResult?.Statement.PartyGstin ?? string.Empty,
            VendorGstinOrKey = !string.IsNullOrWhiteSpace(_currentResult?.Statement.PartyGstin)
                ? _currentResult.Statement.PartyGstin
                : (_currentResult?.Statement.FormatProfile.VendorNameKey ?? SelectedPartyName),
            ActionKind = SelectedActionKind.Value,
            VoucherType = SelectedVoucherType,
            VoucherDate = ActionDate,
            CounterLedgerName = SelectedCounterLedger?.Name ?? string.Empty,
            Amount = ActionAmount,
            CounterIsDebit = CounterIsDebit,
            ReferenceNumber = ActionReference,
            Narration = RawNarration,
            ConsolidateBatch = ConsolidateBatch,
            PropagateToRelatedEntries = PropagateToRelatedEntries,
            NormalizedClusterKey = _actionClusterKey,
            SampleRemarks = _actionSampleRemarks,
            LearnNarrationRule = LearnRuleOnApply,
            CrossSideConfirmed = confirmCrossSide,
            QueueOrExportToTally = QueueOrExportToTally,
            Bucket = _actionBucket,
            BankRemapTarget = _bankRemapTarget,
            TargetLines = targetBatch.ToList(),
            PreviewLines = LiveDrCrPreview.ToList()
        };

        if (!confirmCrossSide)
        {
            var warning = _actionService.ValidateCrossSide(client.Id, client.FinancialYear, request);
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
            var exec = await _actionService.ExecuteAsync(request, CancellationToken.None);
            if (exec.RequiresCrossSideConfirmation)
            {
                CrossSideWarningText = exec.CrossSideWarningMessage;
                IsCrossSideConfirmationVisible = true;
                return;
            }

            if (!exec.Success)
            {
                StatusMessage = exec.Message;
                return;
            }

            IsActionModalOpen = false;
            IsCrossSideConfirmationVisible = false;

            var liveArea = request.ActionKind switch
            {
                DirectVoucherActionKind.BankLedgerRemap or DirectVoucherActionKind.CashOrPaymentReceipt => AccountingLiveArea.Banking,
                DirectVoucherActionKind.PurchaseOrDebitNote => AccountingLiveArea.Purchase,
                DirectVoucherActionKind.SalesOrCreditNote => AccountingLiveArea.Sales,
                _ => AccountingLiveArea.Journal
            };
            _liveChangeHub.Publish(client.Id, client.FinancialYear, liveArea, $"Ledger Verification: {exec.Message}");
            _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Statements, $"Ledger Verification updated '{SelectedPartyName}'.");

            if (_currentResult?.Statement is { Lines.Count: > 0 } stmt)
            {
                var refreshedBooks = await Task.Run(() => _bookSource.LoadPartyBookSnapshot(client.Id, client.FinancialYear, SelectedPartyName));
                var updated = _verificationService.Reconcile(stmt, refreshedBooks);
                _verificationRepository.SaveVerificationSnapshot(updated);
                ApplyVerificationResult(updated);
            }

            RefreshCatalog();
            RefreshLearnedLists();
            StatusMessage = exec.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Direct voucher action failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CloseActionModal()
    {
        IsActionModalOpen = false;
        IsCrossSideConfirmationVisible = false;
        CrossSideWarningText = string.Empty;
    }

    private void OnLiveChange(object? sender, AccountingLiveChange change)
    {
        var current = _clientContext.CurrentClient;
        if (current is null || current.Id != change.ClientId ||
            !current.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase))
            return;

        if (change.Area is AccountingLiveArea.Settings)
        {
            OnPropertyChanged(nameof(EffectiveNarrationPreview));
            OnPropertyChanged(nameof(BeingPolicyHint));
        }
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
        _liveChangeHub.Changed -= OnLiveChange;
    }
}
