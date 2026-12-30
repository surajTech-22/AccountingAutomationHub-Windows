using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Desktop.Views;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Masters;

namespace AccountingAutomationHub.Desktop.ViewModels;

/// <summary>
/// Fix137 R42 client/FY-specific phone invoice bridge. Presence is event-driven from the
/// existing authenticated mobile heartbeat; this page does not create another refresh timer.
/// </summary>
public sealed class MobileLinkViewModel : PageViewModel, IDisposable
{
    private readonly ActiveClientContext _clientContext;
    private readonly SecureLanServerService? _server;
    private readonly ApplicationPreferenceService? _preferences;
    private string _scannerAnimationStyle = "Optic Laser";
    private string _automaticMobileIdentityText = "Waiting for an authenticated Android heartbeat";
    private bool _showMappingHere;
    private string _presenceText = "Offline / Waiting";
    private bool _sameClientOnline;
    private bool _mobileOnline;
    private int _pendingCount;
    private int _batchCompletedCount;
    private int _totalCompletedCount;
    private int _batchRejectedCount;
    private bool _isBatchCompletedMode = true;
    private string? _batchScopeKey;
    private bool _queueBecameEmptyAfterBatch;
    private int _scanningCount;
    private int _readyCount;
    private int _errorCount;
    private int _reviewCount;
    private int _redErrorCount;
    private int _duplicateCount;
    private int _checkedCount;
    private bool _isGridViewMode;
    private bool _isGridVerificationOpen;
    private bool _isGridQuickPeekOpen;
    private bool _isSideBySidePhotoOpen;
    private bool _isBatchHistoryOpen;
    private int _batchHistoryTabIndex;
    private bool _quickPeekActualPixels;
    private bool _quickPeekShowAgentPhoto;
    private bool _autoNextInGridMode = true;
    private string _gridLayoutStyle = "Auto-Fit";
    private string _gridStatusFilter = "All";
    private string _gridSortMode = "Queue #";
    private int _gridManualCount;
    private string _gridManualCountText = "Auto-Fit";
    private int _gridPageIndex;
    private int _gridTotalPages = 1;
    private int _gridFilteredTotalCount;
    private double _gridViewportWidth = 1560.0;
    private double _verificationViewportWidth;
    private string _nextInLineText = string.Empty;
    private bool _hasNextInLine;
    private MobileInvoiceQueueItem? _selectedScan;
    private string _statusText = "Open this Client/FY on an authorised signed-in Android phone; Mobile Link matches it automatically.";
    private string _rawOcr = string.Empty;
    private string _payloadPreview = string.Empty;
    private string _scanImagePath = string.Empty;
    private ImageSource? _scanImageSource;
    private ImageSource? _agentPhotoSource;
    private string _agentPhotoStatusText = "No Agent Photo zones loaded yet.";
    private int _currentScanPageIndex;
    private string _verifiedCounterpartyAddress = string.Empty;
    private string _verifiedCounterpartyPincode = string.Empty;
    // R76: Review stays in the authenticated Phone/Mobile Link FIFO. No second
    // Purchase/Sales scanner, ZIP selector, XLSX intermediary or import exit.
    private string _verifiedDirection = string.Empty;
    private string _verifiedRecognitionMode = "Accounting Invoice";
    private string _invoiceSourceParties = string.Empty;
    private string _accountingReviewFocus = "Waiting for a Phone Link invoice.";
    private string _aiMemoryBadgeText = "AI Memory: select an invoice to see learned supplier rules.";
    private Visibility _aiAnalysisVisibility = Visibility.Collapsed;
    private string _aiAnalysisVerdictText = string.Empty;
    private string _aiAnalysisBodyText = string.Empty;
    private bool _isAiAnalyzing;

    private bool _loading;
    private bool _refreshPending;
    private bool _disposed;
    private int _scanImageLoadVersion;
    private int _agentPhotoLoadVersion;
    private bool _reconcilingMapping;
    private string _mappingValidationText = "Select a queued invoice to validate GST and totals.";
    private readonly HashSet<decimal> _recognizedSlabRates = new();
    private readonly Dictionary<decimal, MobileInvoiceTaxSlabRow> _authoritativeTaxSlabs = new();
    private bool _summaryLayoutAuthority;
    // R90 review is per selected scan; never persists across scans or Clients/FYs.
    private readonly List<string> _ocrSourceFlags = new();
    private bool _reviewedOcrDiscrepancies;
    private bool _allowDuplicateOverride;
    private string _liveEditedDuplicateKind = "None";
    private string _liveEditedDuplicateDetail = string.Empty;
    private bool _isOnnxReview;

    private string _documentOcrStatusText = "Windows document OCR has not started.";
    private static readonly decimal[] SupportedGstRates = [0m, 0.1m, 0.25m, 1m, 1.5m, 3m, 5m, 6m, 7.5m, 12m, 18m, 28m, 40m];
    private static readonly Brush RemoteBannerBgBrush = FreezeBrush("#ECFDF5");
    private static readonly Brush RemoteBannerBorderBrush = FreezeBrush("#A7F3D0");
    private static readonly Brush RemoteBannerFgBrush = FreezeBrush("#065F46");
    private static readonly Brush LocalBannerBgBrush = FreezeBrush("#FEF3C7");
    private static readonly Brush LocalBannerBorderBrush = FreezeBrush("#FDE68A");
    private static readonly Brush LocalBannerFgBrush = FreezeBrush("#92400E");

    private readonly DispatcherTimer _timingTimer;
    private string _queueSearchText = string.Empty;
    private System.IO.FileSystemWatcher? _handoffWatcher;
    private DispatcherTimer? _handoffDebounceTimer;
    private DispatcherTimer? _handoffPollTimer;
    private DispatcherTimer? _mobileLinkRefreshDebounceTimer;
    private string _watchedHandoffDir = string.Empty;
    private readonly object _handoffReloadLock = new();
    private DateTime _lastAppliedHandoffWriteUtc = DateTime.MinValue;
    // Snapshot of the exact scan state last materialized into HeaderFields/Lines so in-place queue
    // mutations (Processing -> Ready while the verification panel/popup is open) always trigger a live reload.
    private string _loadedScanId = string.Empty;
    private string _loadedScanOcrState = string.Empty;
    private string _loadedScanPayloadJson = string.Empty;
    private int _loadedScanRawOcrLength = -1;
    private string _computeSystemBadgeText = "Detecting compute engine...";
    private string _computeSystemSpecsText = "Checking local CPU / remote CUDA GPU specs...";
    private bool _isRemoteGpuActive;
    private int _remoteGpuParallelSlots = 1;
    private int _computeRefreshInFlight;
    private MobileInvoiceFieldRow? _counterpartyField;
    private MobileInvoiceFieldRow? _tallyPartyLedgerField;
    private MobileInvoiceFieldRow? _counterpartyGstinField;
    private MobileInvoiceFieldRow? _counterpartyPanField;
    private bool _userEditedTallyPartyLedger;
    private readonly AccountingLiveChangeHub? _liveChangeHub;
    private readonly Action<string>? _openPartyLedgerMapping;
    private Dictionary<string, string> _stockItemAliasMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(string Item, string Unit), string> _stockUnitAliasMap = new();
    private string _tallyPartyMatchBadgeText = string.Empty;
    private string _tallyPartyMatchTooltip = "Search and select the Live Tally or AAH party ledger to book this invoice under. Leave blank to use the Counterparty name.";
    private static readonly HashSet<string> AdditionalInfoKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "pos", "cessTotal", "otherCharges", "irn", "ackNo", "ackDate"
    };

    private static Brush FreezeBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    public MobileLinkViewModel(
        ActiveClientContext clientContext,
        SecureLanServerService? server,
        ApplicationPreferenceService? preferences = null,
        AccountingLiveChangeHub? liveChangeHub = null,
        Action<string>? openPartyLedgerMapping = null)
        : base("Mobile Link", "Client/FY-specific phone link, live presence and invoice verification queue")
    {
        _clientContext = clientContext;
        _server = server;
        _preferences = preferences;
        _liveChangeHub = liveChangeHub;
        _openPartyLedgerMapping = openPartyLedgerMapping;
        if (_preferences is not null)
        {
            _scannerAnimationStyle = NormalizeScannerAnimationStyle(
                _preferences.Get(ApplicationSettingKeys.ScannerAnimationStyle));
            _isGridViewMode = string.Equals(
                _preferences.Get(ApplicationSettingKeys.MobileLinkLayoutMode),
                "Grid",
                StringComparison.OrdinalIgnoreCase);
            _gridLayoutStyle = NormalizeGridLayoutStyle(
                _preferences.Get(ApplicationSettingKeys.MobileLinkGridStyle));
            if (int.TryParse(_preferences.Get(ApplicationSettingKeys.MobileLinkGridManualCount), out var savedManual) && savedManual > 0)
            {
                _gridManualCount = Math.Clamp(savedManual, 1, 200);
                _gridManualCountText = _gridManualCount.ToString(CultureInfo.InvariantCulture);
            }
            var savedAutoNext = _preferences.Get(ApplicationSettingKeys.MobileLinkAutoNext);
            _autoNextInGridMode = !string.Equals(savedAutoNext, "False", StringComparison.OrdinalIgnoreCase);
            _gridSortMode = NormalizeGridSortMode(_preferences.Get(ApplicationSettingKeys.MobileLinkGridSortMode));
            _isSideBySidePhotoOpen = string.Equals(
                _preferences.Get(ApplicationSettingKeys.MobileLinkSideBySidePhoto),
                "True",
                StringComparison.OrdinalIgnoreCase);
            _preferences.SettingChanged += OnPreferenceSettingChanged;
        }
        Queue = new ObservableCollection<MobileInvoiceQueueItem>();
        GridDisplayItems = new ObservableCollection<MobileInvoiceQueueItem>();
        BatchConfirmedHistory = new ObservableCollection<MobileBatchActionRecord>();
        BatchRejectedHistory = new ObservableCollection<MobileBatchActionRecord>();
        QueueView = System.Windows.Data.CollectionViewSource.GetDefaultView(Queue);
        QueueView.Filter = FilterQueueItem;
        HeaderFields = new ObservableCollection<MobileInvoiceFieldRow>();
        PrimaryHeaderFields = new ObservableCollection<MobileInvoiceFieldRow>();
        AdditionalInfoFields = new ObservableCollection<MobileInvoiceFieldRow>();
        TallyPartyLedgerOptions = new ObservableCollection<GstLedgerOptionItem>();
        Lines = new ObservableCollection<MobileInvoiceLineRow>();
        TaxSlabs = new ObservableCollection<MobileInvoiceTaxSlabRow>();
        LedgerOptions = new ObservableCollection<string>();
        StockItemOptions = new ObservableCollection<string>();
        UnitOptions = new ObservableCollection<string>();
        RefreshCommand = new RelayCommand(RefreshFromUi);
        OpenInInvoiceOcrCommand = new RelayCommand(OpenSelectedInInvoiceOcr,
            () => SelectedScan is { ImagePaths.Count: > 0 });
        ReloadFromInvoiceVisionCommand = new RelayCommand(ReloadFromInvoiceVision,
            () => SelectedScan is not null);
        AddLineRowCommand = new RelayCommand(AddLineRow, () => SelectedScan is not null);
        DeleteSelectedLineRowCommand = new RelayCommand(DeleteSelectedLineRow, () => SelectedLineRow is not null);
        RetryChildStage1Command = new RelayCommand(RetrySelectedChildStage1,
            () => SelectedScan is { ImagePaths.Count: > 0 } scan &&
            scan.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase));
        RetryOcrCommand = new RelayCommand(RetrySelectedOcr, () => SelectedScan is { } scan &&
            scan.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase) &&
            !scan.DocumentOcrState.Equals("Processing", StringComparison.OrdinalIgnoreCase));
        ConfirmAndNextCommand = new RelayCommand(() => CompleteCurrent(true), CanConfirmCurrent);
        PostNoteAdjustmentCommand = new RelayCommand(() => CompleteCurrent(true, allowNoteAdjustmentPosting: true), CanPostNoteAdjustment);
        OpenPartyLedgerMappingCommand = new RelayCommand(OpenPartyLedgerMapping, () => _clientContext.CurrentClient is not null && _openPartyLedgerMapping is not null);
        RejectAndNextCommand = new RelayCommand(() => CompleteCurrent(false), () => SelectedScan is not null);
        NextInvoiceCommand = new RelayCommand(() => NavigateInvoice(1), () => CanNavigateInvoice(1));
        PrevInvoiceCommand = new RelayCommand(() => NavigateInvoice(-1), () => CanNavigateInvoice(-1));
        LinkSelectedScansCommand = new RelayCommand(LinkCheckedScans, () => Queue.Count(x => x.IsCheckedForLink) >= 2);
        AutoLinkMultiPageCommand = new RelayCommand(AutoLinkMultiPage, () => Queue.Any(x => x.HasMultiPageHint));
        LinkSuggestedGroupCommand = new RelayCommand(LinkSuggestedGroup, () => SelectedScan is { HasMultiPageHint: true });
        UnlinkSelectedScanCommand = new RelayCommand(UnlinkSelectedScan, () => SelectedScan is { IsMultiPage: true } && SelectedScan.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase));
        RemoveDuplicateCommand = new RelayCommand(RemoveSelectedDuplicate, () => SelectedScan is not null && SelectedScan.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase) && (SelectedScan.IsDuplicate || HasLiveEditedDuplicate));
        PrevScanPageCommand = new RelayCommand(() => NavigateScanPage(-1), () => SelectedScanPageCount > 1 && _currentScanPageIndex > 0);
        NextScanPageCommand = new RelayCommand(() => NavigateScanPage(1), () => SelectedScanPageCount > 1 && _currentScanPageIndex < SelectedScanPageCount - 1);
        AnalyzeWithAiCommand = new RelayCommand(() => _ = AnalyzeSelectedWithAiAsync(), () => SelectedScan is not null && !IsAiAnalyzing);
        TeachAiMemoryCommand = new RelayCommand(TeachSelectedSupplierMemory, CanConfirmCurrent);
        CloseAiAnalysisCommand = new RelayCommand(() => AiAnalysisVisibility = Visibility.Collapsed);
        ImportLocalPhotosCommand = new RelayCommand(ImportLocalPhotos);
        SendToBankOcrCommand = new RelayCommand(SendCheckedOrSelectedToBankOcr,
            () => Queue.Any(x => x.IsCheckedForLink && x.ImagePaths.Count > 0) || SelectedScan is { ImagePaths.Count: > 0 });
        ClearQueueSearchCommand = new RelayCommand(() => QueueSearchText = string.Empty, () => !string.IsNullOrEmpty(_queueSearchText));
        BackupRemainingQueueCommand = new RelayCommand(BackupRemainingQueue, () => Queue.Any(q => q.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase)));
        ImportBackupQueueCommand = new RelayCommand(ImportBackupQueue);
        ToggleCompletedScopeCommand = new RelayCommand(ToggleCompletedScope);
        SwitchToSplitViewCommand = new RelayCommand(() => IsGridViewMode = false);
        SwitchToGridViewCommand = new RelayCommand(() => IsGridViewMode = true);
        CloseGridVerificationCommand = new RelayCommand(CloseGridVerification);
        CloseGridQuickPeekCommand = new RelayCommand(CloseGridQuickPeek);
        EditFromQuickPeekCommand = new RelayCommand(EditFromQuickPeek, () => SelectedScan is not null);
        ToggleQuickPeekZoomCommand = new RelayCommand(() => QuickPeekActualPixels = !QuickPeekActualPixels);
        ToggleQuickPeekAgentPhotoCommand = new RelayCommand(() => QuickPeekShowAgentPhoto = !QuickPeekShowAgentPhoto);
        SetGridFilterAllCommand = new RelayCommand(() => GridStatusFilter = "All");
        SetGridFilterReadyCommand = new RelayCommand(() => GridStatusFilter = "Ready");
        SetGridFilterReviewCommand = new RelayCommand(() => GridStatusFilter = "Review");
        SetGridFilterScanningCommand = new RelayCommand(() => GridStatusFilter = "Scanning");
        SetGridFilterErrorsCommand = new RelayCommand(() => GridStatusFilter = "Errors");
        BatchConfirmReadyCommand = new RelayCommand(() => ExecuteBatchConfirmReady(skipPrompt: false), CanBatchConfirmReady);
        BatchRemoveDuplicatesCommand = new RelayCommand(() => ExecuteBatchRemoveDuplicates(), CanBatchRemoveDuplicates);
        BatchRerunYellowOcrCommand = new RelayCommand(() => ExecuteBatchRerunYellowOcr(), CanBatchRerunYellowOcr);
        SelectAllQueueScansCommand = new RelayCommand(() => SetAllVisibleQueueChecked(true), () => Queue.Count > 0);
        ClearAllQueueScansCommand = new RelayCommand(() => SetAllVisibleQueueChecked(false), () => Queue.Any(x => x.IsCheckedForLink));
        ToggleSideBySidePhotoCommand = new RelayCommand(() => IsSideBySidePhotoOpen = !IsSideBySidePhotoOpen);
        OpenConfirmedHistoryCommand = new RelayCommand(() => { BatchHistoryTabIndex = 0; IsBatchHistoryOpen = true; });
        OpenRejectedHistoryCommand = new RelayCommand(() => { BatchHistoryTabIndex = 1; IsBatchHistoryOpen = true; });
        CloseBatchHistoryCommand = new RelayCommand(() => IsBatchHistoryOpen = false);
        UndoLastRejectCommand = new RelayCommand(UndoLastReject, () => BatchRejectedHistory.Any(r => r.CanRestore));
        ClearDuplicateLinkLineCommand = new RelayCommand(ClearDuplicateLinkLine, () => HasActiveDuplicateLink);
        JumpToDuplicateLinkTargetCommand = new RelayCommand(JumpToDuplicateLinkTarget, () => HasActiveDuplicateLink);
        PrevGridPageCommand = new RelayCommand(
            () => { if (_gridPageIndex > 0) { _gridPageIndex--; RebuildGridDisplayItems(); } },
            () => _gridManualCount > 0 && _gridPageIndex > 0);
        NextGridPageCommand = new RelayCommand(
            () => { if (_gridPageIndex + 1 < _gridTotalPages) { _gridPageIndex++; RebuildGridDisplayItems(); } },
            () => _gridManualCount > 0 && _gridPageIndex + 1 < _gridTotalPages);
        ClearGridManualCountCommand = new RelayCommand(
            () => GridManualCountText = "Auto-Fit",
            () => _gridManualCount > 0);
        if (_server is not null)
        {
            _server.MobileLinkChanged += OnMobileLinkChanged;
            _server.MobilePresenceChanged += OnMobilePresenceChanged;
        }
        if (_liveChangeHub is not null)
            _liveChangeHub.Changed += OnLiveAccountingChanged;
        _timingTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timingTimer.Tick += (_, _) => UpdateQueueTimingEstimates();
        _ = RefreshComputeSystemStatusAsync();
    }

    public long InvoiceVisionClientId => _clientContext.CurrentClient?.Id ?? 0L;
    public string InvoiceVisionFinancialYear => _clientContext.CurrentClient?.FinancialYear ?? string.Empty;

    public ObservableCollection<MobileInvoiceQueueItem> Queue { get; }
    public ObservableCollection<MobileInvoiceQueueItem> GridDisplayItems { get; }
    public ObservableCollection<MobileBatchActionRecord> BatchConfirmedHistory { get; }
    public ObservableCollection<MobileBatchActionRecord> BatchRejectedHistory { get; }
    public System.ComponentModel.ICollectionView QueueView { get; }
    public string QueueSearchText
    {
        get => _queueSearchText;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _queueSearchText, normalized)) return;
            QueueView.Refresh();
            _gridPageIndex = 0;
            RebuildGridDisplayItems();
            OnPropertyChanged(nameof(QueueSearchMatchSummaryText));
            ClearQueueSearchCommand.RaiseCanExecuteChanged();
            PrevInvoiceCommand.RaiseCanExecuteChanged();
            NextInvoiceCommand.RaiseCanExecuteChanged();
        }
    }
    public string QueueSearchMatchSummaryText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_queueSearchText)) return string.Empty;
            var matches = QueueView.Cast<object>().Count();
            return $"Showing {matches} of {Queue.Count} pending invoice(s)";
        }
    }
    public ObservableCollection<MobileInvoiceFieldRow> HeaderFields { get; }
    public ObservableCollection<MobileInvoiceFieldRow> PrimaryHeaderFields { get; }
    public ObservableCollection<MobileInvoiceFieldRow> AdditionalInfoFields { get; }
    public ObservableCollection<GstLedgerOptionItem> TallyPartyLedgerOptions { get; }
    public MobileInvoiceFieldRow? CounterpartyField
    {
        get => _counterpartyField;
        private set
        {
            if (!SetProperty(ref _counterpartyField, value)) return;
            OnPropertyChanged(nameof(CounterpartyRowVisibility));
            OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
        }
    }
    public MobileInvoiceFieldRow? TallyPartyLedgerField
    {
        get => _tallyPartyLedgerField;
        private set
        {
            if (!SetProperty(ref _tallyPartyLedgerField, value)) return;
            OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
        }
    }
    public string TallyPartyMatchBadgeText
    {
        get => _tallyPartyMatchBadgeText;
        private set
        {
            if (!SetProperty(ref _tallyPartyMatchBadgeText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(TallyPartyMatchBadgeVisibility));
        }
    }
    public Visibility TallyPartyMatchBadgeVisibility => string.IsNullOrWhiteSpace(_tallyPartyMatchBadgeText) ? Visibility.Collapsed : Visibility.Visible;
    public string TallyPartyMatchTooltip
    {
        get => _tallyPartyMatchTooltip;
        private set => SetProperty(ref _tallyPartyMatchTooltip, value ?? string.Empty);
    }
    public MobileInvoiceFieldRow? CounterpartyGstinField
    {
        get => _counterpartyGstinField;
        private set
        {
            if (!SetProperty(ref _counterpartyGstinField, value)) return;
            OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
        }
    }
    public MobileInvoiceFieldRow? CounterpartyPanField
    {
        get => _counterpartyPanField;
        private set
        {
            if (!SetProperty(ref _counterpartyPanField, value)) return;
            OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
        }
    }
    public Visibility CounterpartyRowVisibility => CounterpartyField is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AdditionalInfoVisibility => AdditionalInfoFields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string CounterpartyIdentityInfoText
    {
        get
        {
            var notes = new List<string>();
            if (!string.IsNullOrWhiteSpace(CounterpartyField?.RelationshipText))
                notes.Add("Counterparty: " + CounterpartyField.RelationshipText);
            if (!string.IsNullOrWhiteSpace(TallyPartyLedgerField?.SelectedValue))
                notes.Add($"Tally Name: {TallyPartyLedgerField.SelectedValue} ({_tallyPartyMatchBadgeText})");
            else
                notes.Add("Tally Name: (uses Counterparty name or search/select an existing Tally party ledger)");
            if (!string.IsNullOrWhiteSpace(CounterpartyGstinField?.RelationshipText))
                notes.Add("GSTIN: " + CounterpartyGstinField.RelationshipText);
            if (!string.IsNullOrWhiteSpace(CounterpartyPanField?.RelationshipText))
                notes.Add("PAN: " + CounterpartyPanField.RelationshipText);
            return notes.Count > 0
                ? string.Join("\n\n", notes)
                : "Verified opposite-party name, Tally ledger mapping, GSTIN, and PAN. Changing GSTIN automatically derives the 10-character PAN.";
        }
    }
    public ObservableCollection<MobileInvoiceLineRow> Lines { get; }
    public ObservableCollection<MobileInvoiceTaxSlabRow> TaxSlabs { get; }
    public ObservableCollection<string> LedgerOptions { get; }
    public ObservableCollection<string> StockItemOptions { get; }
    public ObservableCollection<string> UnitOptions { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenInInvoiceOcrCommand { get; }
    public RelayCommand ReloadFromInvoiceVisionCommand { get; }
    public RelayCommand AddLineRowCommand { get; }
    public RelayCommand DeleteSelectedLineRowCommand { get; }
    public RelayCommand RetryChildStage1Command { get; }
    public RelayCommand RetryOcrCommand { get; }
    public RelayCommand ConfirmAndNextCommand { get; }
    public RelayCommand PostNoteAdjustmentCommand { get; }
    public RelayCommand OpenPartyLedgerMappingCommand { get; }
    public RelayCommand RejectAndNextCommand { get; }
    public RelayCommand NextInvoiceCommand { get; }
    public RelayCommand PrevInvoiceCommand { get; }
    public RelayCommand LinkSelectedScansCommand { get; }
    public RelayCommand AutoLinkMultiPageCommand { get; }
    public RelayCommand LinkSuggestedGroupCommand { get; }
    public RelayCommand UnlinkSelectedScanCommand { get; }
    public RelayCommand RemoveDuplicateCommand { get; }
    public RelayCommand PrevScanPageCommand { get; }
    public RelayCommand NextScanPageCommand { get; }
    public RelayCommand AnalyzeWithAiCommand { get; }
    public RelayCommand TeachAiMemoryCommand { get; }
    public RelayCommand CloseAiAnalysisCommand { get; }
    public RelayCommand ImportLocalPhotosCommand { get; }
    public RelayCommand SendToBankOcrCommand { get; }
    public RelayCommand ClearQueueSearchCommand { get; }
    public RelayCommand BackupRemainingQueueCommand { get; }
    public RelayCommand ImportBackupQueueCommand { get; }
    public RelayCommand ToggleCompletedScopeCommand { get; }
    public RelayCommand SwitchToSplitViewCommand { get; }
    public RelayCommand SwitchToGridViewCommand { get; }
    public RelayCommand CloseGridVerificationCommand { get; }
    public RelayCommand CloseGridQuickPeekCommand { get; }
    public RelayCommand EditFromQuickPeekCommand { get; }
    public RelayCommand ToggleQuickPeekZoomCommand { get; }
    public RelayCommand ToggleQuickPeekAgentPhotoCommand { get; }
    public RelayCommand SetGridFilterAllCommand { get; }
    public RelayCommand SetGridFilterReadyCommand { get; }
    public RelayCommand SetGridFilterReviewCommand { get; }
    public RelayCommand SetGridFilterScanningCommand { get; }
    public RelayCommand SetGridFilterErrorsCommand { get; }
    public RelayCommand BatchConfirmReadyCommand { get; }
    public RelayCommand BatchRemoveDuplicatesCommand { get; }
    public RelayCommand BatchRerunYellowOcrCommand { get; }
    public RelayCommand SelectAllQueueScansCommand { get; }
    public RelayCommand ClearAllQueueScansCommand { get; }

    private void SetAllVisibleQueueChecked(bool isChecked)
    {
        IEnumerable<MobileInvoiceQueueItem> targets = isChecked
            ? (IsGridViewMode && GridDisplayItems.Count > 0
                ? GridDisplayItems
                : QueueView.Cast<object>().OfType<MobileInvoiceQueueItem>())
            : Queue;
        foreach (var item in targets.ToArray())
        {
            if (item.IsCheckedForLink != isChecked)
                item.IsCheckedForLink = isChecked;
        }
        CheckedCount = Queue.Count(x => x.IsCheckedForLink);
        SelectAllQueueScansCommand.RaiseCanExecuteChanged();
        ClearAllQueueScansCommand.RaiseCanExecuteChanged();
        LinkSelectedScansCommand.RaiseCanExecuteChanged();
        SendToBankOcrCommand.RaiseCanExecuteChanged();
        NotifyBatchActionStates();
    }
    public RelayCommand ToggleSideBySidePhotoCommand { get; }
    public RelayCommand OpenConfirmedHistoryCommand { get; }
    public RelayCommand OpenRejectedHistoryCommand { get; }
    public RelayCommand CloseBatchHistoryCommand { get; }
    public RelayCommand UndoLastRejectCommand { get; }
    public RelayCommand ClearDuplicateLinkLineCommand { get; }
    public RelayCommand JumpToDuplicateLinkTargetCommand { get; }
    public RelayCommand PrevGridPageCommand { get; }
    public RelayCommand NextGridPageCommand { get; }
    public RelayCommand ClearGridManualCountCommand { get; }

    public IReadOnlyList<string> GridLayoutStyleOptions { get; } =
        ["Auto-Fit", "Compact", "Comfortable", "Large", "List"];

    public IReadOnlyList<string> GridManualCountPresets { get; } =
        ["Auto-Fit", "4", "6", "8", "9", "10", "12", "15", "20", "25"];

    public IReadOnlyList<string> GridSortModeOptions { get; } =
        ["Queue #", "Supplier A–Z", "Amount High→Low", "Status", "Newest First"];

    private static string NormalizeGridSortMode(string? mode) =>
        mode?.Trim() switch
        {
            var s when string.Equals(s, "Supplier A–Z", StringComparison.OrdinalIgnoreCase) => "Supplier A–Z",
            var s when string.Equals(s, "Amount High→Low", StringComparison.OrdinalIgnoreCase) => "Amount High→Low",
            var s when string.Equals(s, "Status", StringComparison.OrdinalIgnoreCase) => "Status",
            var s when string.Equals(s, "Newest First", StringComparison.OrdinalIgnoreCase) => "Newest First",
            _ => "Queue #"
        };

    private static string NormalizeGridLayoutStyle(string? style) =>
        style?.Trim() switch
        {
            var s when string.Equals(s, "Compact", StringComparison.OrdinalIgnoreCase) => "Compact",
            var s when string.Equals(s, "Comfortable", StringComparison.OrdinalIgnoreCase) => "Comfortable",
            var s when string.Equals(s, "Large", StringComparison.OrdinalIgnoreCase) => "Large",
            var s when string.Equals(s, "List", StringComparison.OrdinalIgnoreCase) => "List",
            _ => "Auto-Fit"
        };

    public bool IsGridViewMode
    {
        get => _isGridViewMode;
        set
        {
            if (!SetProperty(ref _isGridViewMode, value)) return;
            if (!value)
            {
                IsGridVerificationOpen = false;
                IsGridQuickPeekOpen = false;
            }
            _preferences?.Set(ApplicationSettingKeys.MobileLinkLayoutMode, value ? "Grid" : "Split");
            OnPropertyChanged(nameof(IsSplitViewMode));
            OnPropertyChanged(nameof(SplitViewVisibility));
            OnPropertyChanged(nameof(GridViewVisibility));
            OnPropertyChanged(nameof(IsVerificationPanelVisible));
            OnPropertyChanged(nameof(VerificationPanelVisibility));
            OnPropertyChanged(nameof(GridVerificationOverlayVisibility));
            OnPropertyChanged(nameof(GridQuickPeekOverlayVisibility));
            OnPropertyChanged(nameof(GridAnyOverlayBackdropVisibility));
            OnPropertyChanged(nameof(FooterActionsVisibility));
            OnPropertyChanged(nameof(GridBottomHintVisibility));
            OnPropertyChanged(nameof(ConfirmButtonLabel));
            OnPropertyChanged(nameof(RejectButtonLabel));
            OnPropertyChanged(nameof(GridResponsiveColumns));
            OnPropertyChanged(nameof(MappingFieldColumns));
            OnPropertyChanged(nameof(QuickPeekFieldColumns));
            RebuildGridDisplayItems();
        }
    }

    public bool IsSplitViewMode => !_isGridViewMode;
    public Visibility SplitViewVisibility => _isGridViewMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility GridViewVisibility => _isGridViewMode ? Visibility.Visible : Visibility.Collapsed;

    public bool IsGridVerificationOpen
    {
        get => _isGridVerificationOpen;
        set
        {
            if (!SetProperty(ref _isGridVerificationOpen, value)) return;
            if (value && _isGridQuickPeekOpen)
                IsGridQuickPeekOpen = false;
            OnPropertyChanged(nameof(IsVerificationPanelVisible));
            OnPropertyChanged(nameof(VerificationPanelVisibility));
            OnPropertyChanged(nameof(GridVerificationOverlayVisibility));
            OnPropertyChanged(nameof(GridAnyOverlayBackdropVisibility));
            OnPropertyChanged(nameof(FooterActionsVisibility));
            OnPropertyChanged(nameof(GridBottomHintVisibility));
            OnPropertyChanged(nameof(VerificationOverlayHeaderText));
            OnPropertyChanged(nameof(MappingFieldColumns));
            OnPropertyChanged(nameof(SideBySidePhotoVisibility));
            OnPropertyChanged(nameof(ActiveDuplicateLinkVisibility));
        }
    }

    public bool IsSideBySidePhotoOpen
    {
        get => _isSideBySidePhotoOpen;
        set
        {
            if (!SetProperty(ref _isSideBySidePhotoOpen, value)) return;
            _preferences?.Set(ApplicationSettingKeys.MobileLinkSideBySidePhoto, value ? "True" : "False");
            OnPropertyChanged(nameof(SideBySidePhotoVisibility));
            OnPropertyChanged(nameof(SideBySideToggleLabel));
        }
    }

    public Visibility SideBySidePhotoVisibility =>
        (_isGridViewMode && _isGridVerificationOpen && _isSideBySidePhotoOpen) ? Visibility.Visible : Visibility.Collapsed;
    public string SideBySideToggleLabel => _isSideBySidePhotoOpen ? "◫ Hide Photo" : "◫ Side-by-Side Photo";

    public bool IsBatchHistoryOpen
    {
        get => _isBatchHistoryOpen;
        set
        {
            if (!SetProperty(ref _isBatchHistoryOpen, value)) return;
            OnPropertyChanged(nameof(BatchHistoryDrawerVisibility));
            OnPropertyChanged(nameof(GridAnyOverlayBackdropVisibility));
            OnPropertyChanged(nameof(ActiveDuplicateLinkVisibility));
        }
    }

    public int BatchHistoryTabIndex
    {
        get => _batchHistoryTabIndex;
        set => SetProperty(ref _batchHistoryTabIndex, value);
    }

    public Visibility BatchHistoryDrawerVisibility => _isBatchHistoryOpen ? Visibility.Visible : Visibility.Collapsed;

    public bool IsGridQuickPeekOpen
    {
        get => _isGridQuickPeekOpen;
        set
        {
            if (!SetProperty(ref _isGridQuickPeekOpen, value)) return;
            if (value && _isGridVerificationOpen)
                IsGridVerificationOpen = false;
            OnPropertyChanged(nameof(GridQuickPeekOverlayVisibility));
            OnPropertyChanged(nameof(GridAnyOverlayBackdropVisibility));
            OnPropertyChanged(nameof(GridBottomHintVisibility));
            OnPropertyChanged(nameof(VerificationOverlayHeaderText));
            OnPropertyChanged(nameof(QuickPeekFieldColumns));
            OnPropertyChanged(nameof(QuickPeekImageSource));
            OnPropertyChanged(nameof(ActiveDuplicateLinkVisibility));
        }
    }

    public bool QuickPeekActualPixels
    {
        get => _quickPeekActualPixels;
        set
        {
            if (!SetProperty(ref _quickPeekActualPixels, value)) return;
            OnPropertyChanged(nameof(QuickPeekZoomLabel));
            OnPropertyChanged(nameof(QuickPeekFitVisibility));
            OnPropertyChanged(nameof(QuickPeekActualVisibility));
        }
    }

    public bool QuickPeekShowAgentPhoto
    {
        get => _quickPeekShowAgentPhoto;
        set
        {
            if (!SetProperty(ref _quickPeekShowAgentPhoto, value)) return;
            OnPropertyChanged(nameof(QuickPeekPhotoModeLabel));
            OnPropertyChanged(nameof(QuickPeekImageSource));
        }
    }

    public string QuickPeekZoomLabel => _quickPeekActualPixels ? "Fit Page" : "100% Zoom";
    public string QuickPeekPhotoModeLabel => _quickPeekShowAgentPhoto ? "Original Photo" : "Agent Photo";
    public Visibility QuickPeekFitVisibility => _quickPeekActualPixels ? Visibility.Collapsed : Visibility.Visible;
    public Visibility QuickPeekActualVisibility => _quickPeekActualPixels ? Visibility.Visible : Visibility.Collapsed;
    public ImageSource? QuickPeekImageSource => (_quickPeekShowAgentPhoto && AgentPhotoSource is not null) ? AgentPhotoSource : ScanImageSource;

    public bool IsVerificationPanelVisible => !_isGridViewMode || _isGridVerificationOpen;
    public Visibility VerificationPanelVisibility => IsVerificationPanelVisible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridVerificationOverlayVisibility => (_isGridViewMode && _isGridVerificationOpen) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridQuickPeekOverlayVisibility => _isGridQuickPeekOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridAnyOverlayBackdropVisibility => ((_isGridViewMode && _isGridVerificationOpen) || _isGridQuickPeekOpen || _isBatchHistoryOpen) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FooterActionsVisibility => IsVerificationPanelVisible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridBottomHintVisibility => (_isGridViewMode && !_isGridVerificationOpen && !_isGridQuickPeekOpen) ? Visibility.Visible : Visibility.Collapsed;

    public bool AutoNextInGridMode
    {
        get => _autoNextInGridMode;
        set
        {
            if (!SetProperty(ref _autoNextInGridMode, value)) return;
            _preferences?.Set(ApplicationSettingKeys.MobileLinkAutoNext, value ? "True" : "False");
            OnPropertyChanged(nameof(ConfirmButtonLabel));
            OnPropertyChanged(nameof(RejectButtonLabel));
        }
    }

    public string ConfirmButtonLabel =>
        (_isGridViewMode && !_autoNextInGridMode) ? "Confirm & Close (Ctrl+Enter)" : "Confirm & Next (Ctrl+Enter)";

    public string RejectButtonLabel =>
        (_isGridViewMode && !_autoNextInGridMode) ? "Reject & Close (Alt+R)" : "Reject & Next (Alt+R)";

    public string VerificationOverlayHeaderText
    {
        get
        {
            if (SelectedScan is not { } s) return "Select an invoice to verify";
            var pos = s.QueuePosition > 0 ? $"#{s.QueuePosition} · " : string.Empty;
            var inv = string.IsNullOrWhiteSpace(s.InvoiceNumber) ? s.ScanId : s.InvoiceNumber;
            var party = string.IsNullOrWhiteSpace(s.Counterparty) ? string.Empty : $" — {s.Counterparty}";
            var amt = string.IsNullOrWhiteSpace(s.InvoiceTotal) ? string.Empty : $" · ₹{s.InvoiceTotal}";
            return $"{pos}{inv}{party}{amt}";
        }
    }

    public string GridLayoutStyle
    {
        get => _gridLayoutStyle;
        set
        {
            var norm = NormalizeGridLayoutStyle(value);
            if (!SetProperty(ref _gridLayoutStyle, norm)) return;
            _preferences?.Set(ApplicationSettingKeys.MobileLinkGridStyle, norm);
            OnPropertyChanged(nameof(IsGridListStyle));
            OnPropertyChanged(nameof(GridCardWidth));
            OnPropertyChanged(nameof(GridResponsiveColumns));
            OnPropertyChanged(nameof(GridComputedColumns));
            OnPropertyChanged(nameof(GridComputedRows));
        }
    }

    public bool IsGridListStyle => string.Equals(_gridLayoutStyle, "List", StringComparison.OrdinalIgnoreCase);

    public double GridCardWidth => _gridLayoutStyle switch
    {
        "Compact" => 188.0,
        "Comfortable" => 260.0,
        "Large" => 325.0,
        "List" => double.NaN,
        _ => 222.0
    };

    public int GridResponsiveColumns
    {
        get
        {
            if (IsGridListStyle) return 1;
            var target = double.IsNaN(GridCardWidth) ? 222.0 : GridCardWidth;
            var avail = Math.Max(260.0, _gridViewportWidth - 18.0);
            return Math.Clamp((int)Math.Floor(avail / target), 1, 10);
        }
    }

    public int MappingFieldColumns
    {
        get
        {
            var width = _verificationViewportWidth > 100.0
                ? _verificationViewportWidth
                : (_isGridViewMode ? _gridViewportWidth : 640.0);
            var usable = Math.Max(280.0, width - 32.0);
            return Math.Clamp((int)Math.Floor(usable / 335.0), 1, 8);
        }
    }

    public int QuickPeekFieldColumns
    {
        get
        {
            var rightPaneWidth = Math.Max(340.0, (_gridViewportWidth * 0.45) - 24.0);
            return Math.Clamp((int)Math.Floor(rightPaneWidth / 175.0), 2, 5);
        }
    }

    public void UpdateGridViewportWidth(double actualWidth)
    {
        if (actualWidth <= 100.0 || double.IsNaN(actualWidth) || double.IsInfinity(actualWidth)) return;
        var prevCols = GridResponsiveColumns;
        var prevMapCols = MappingFieldColumns;
        var prevPeekCols = QuickPeekFieldColumns;
        _gridViewportWidth = actualWidth;
        if (GridResponsiveColumns != prevCols)
            OnPropertyChanged(nameof(GridResponsiveColumns));
        if (MappingFieldColumns != prevMapCols)
            OnPropertyChanged(nameof(MappingFieldColumns));
        if (QuickPeekFieldColumns != prevPeekCols)
            OnPropertyChanged(nameof(QuickPeekFieldColumns));
    }

    public void UpdateVerificationViewportWidth(double actualWidth)
    {
        if (actualWidth <= 100.0 || double.IsNaN(actualWidth) || double.IsInfinity(actualWidth)) return;
        var prevMapCols = MappingFieldColumns;
        _verificationViewportWidth = actualWidth;
        if (MappingFieldColumns != prevMapCols)
            OnPropertyChanged(nameof(MappingFieldColumns));
    }

    public string GridStatusFilter
    {
        get => _gridStatusFilter;
        set
        {
            var norm = string.IsNullOrWhiteSpace(value) ? "All" : value.Trim();
            if (!SetProperty(ref _gridStatusFilter, norm)) return;
            _gridPageIndex = 0;
            QueueView.Refresh();
            RebuildGridDisplayItems();
            OnPropertyChanged(nameof(IsGridFilterAll));
            OnPropertyChanged(nameof(IsGridFilterReady));
            OnPropertyChanged(nameof(IsGridFilterReview));
            OnPropertyChanged(nameof(IsGridFilterScanning));
            OnPropertyChanged(nameof(IsGridFilterErrors));
            OnPropertyChanged(nameof(QueueSearchMatchSummaryText));
            NotifyBatchActionStates();
            PrevInvoiceCommand.RaiseCanExecuteChanged();
            NextInvoiceCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsGridFilterAll => _gridStatusFilter.Equals("All", StringComparison.OrdinalIgnoreCase);
    public bool IsGridFilterReady => _gridStatusFilter.Equals("Ready", StringComparison.OrdinalIgnoreCase);
    public bool IsGridFilterReview => _gridStatusFilter.Equals("Review", StringComparison.OrdinalIgnoreCase);
    public bool IsGridFilterScanning => _gridStatusFilter.Equals("Scanning", StringComparison.OrdinalIgnoreCase);
    public bool IsGridFilterErrors => _gridStatusFilter.Equals("Errors", StringComparison.OrdinalIgnoreCase);

    public string GridSortMode
    {
        get => _gridSortMode;
        set
        {
            var norm = NormalizeGridSortMode(value);
            if (!SetProperty(ref _gridSortMode, norm)) return;
            _preferences?.Set(ApplicationSettingKeys.MobileLinkGridSortMode, norm);
            _gridPageIndex = 0;
            RebuildGridDisplayItems();
        }
    }

    public int GridManualCount
    {
        get => _gridManualCount;
        private set
        {
            var clamped = value <= 0 ? 0 : Math.Clamp(value, 1, 200);
            if (!SetProperty(ref _gridManualCount, clamped)) return;
            _preferences?.Set(ApplicationSettingKeys.MobileLinkGridManualCount, clamped.ToString(CultureInfo.InvariantCulture));
            _gridPageIndex = 0;
            OnPropertyChanged(nameof(IsGridManualCountActive));
            OnPropertyChanged(nameof(GridManualPagerVisibility));
            OnPropertyChanged(nameof(GridAutoFitVisibility));
            OnPropertyChanged(nameof(GridManualUniformVisibility));
            OnPropertyChanged(nameof(GridComputedColumns));
            OnPropertyChanged(nameof(GridComputedRows));
            ClearGridManualCountCommand.RaiseCanExecuteChanged();
            RebuildGridDisplayItems();
        }
    }

    public string GridManualCountText
    {
        get => _gridManualCountText;
        set
        {
            var raw = (value ?? string.Empty).Trim();
            if (raw.Length == 0 ||
                raw.Equals("Auto", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("Auto-Fit", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("All", StringComparison.OrdinalIgnoreCase) ||
                raw == "0")
            {
                SetProperty(ref _gridManualCountText, "Auto-Fit");
                GridManualCount = 0;
                return;
            }
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                var clamped = Math.Clamp(parsed, 1, 200);
                SetProperty(ref _gridManualCountText, clamped.ToString(CultureInfo.InvariantCulture));
                GridManualCount = clamped;
            }
            else
            {
                SetProperty(ref _gridManualCountText, raw);
            }
        }
    }

    public bool IsGridManualCountActive => _gridManualCount > 0;
    public Visibility GridManualPagerVisibility => (_gridManualCount > 0 && _gridFilteredTotalCount > 0) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridAutoFitVisibility => _gridManualCount <= 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridManualUniformVisibility => _gridManualCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    public int GridComputedColumns
    {
        get
        {
            if (_gridManualCount <= 0) return GridResponsiveColumns;
            if (IsGridListStyle) return 1;
            return _gridManualCount switch
            {
                <= 1 => 1,
                <= 3 => _gridManualCount,
                4 => 2,
                5 => 5,
                6 => 3,
                <= 8 => 4,
                9 => 3,
                10 => 5,
                <= 12 => 4,
                <= 14 => 7,
                15 => 5,
                16 => 4,
                <= 18 => 6,
                <= 20 => 5,
                21 => 7,
                <= 24 => 6,
                25 => 5,
                <= 28 => 7,
                <= 30 => 6,
                _ => 7
            };
        }
    }

    public int GridComputedRows
    {
        get
        {
            if (_gridManualCount <= 0) return 0;
            var cols = Math.Max(1, GridComputedColumns);
            return Math.Max(1, (_gridManualCount + cols - 1) / cols);
        }
    }

    public string GridPageSummaryText
    {
        get
        {
            if (_gridManualCount <= 0 || _gridFilteredTotalCount <= 0)
                return $"Showing all {_gridFilteredTotalCount:N0} invoice(s) (Auto-Fit)";
            var start = (_gridPageIndex * _gridManualCount) + 1;
            var end = Math.Min(_gridFilteredTotalCount, start + _gridManualCount - 1);
            return $"Page {_gridPageIndex + 1} / {_gridTotalPages}  ({start}–{end} of {_gridFilteredTotalCount:N0})";
        }
    }

    public void OpenGridVerification(MobileInvoiceQueueItem? item)
    {
        if (item is null) return;
        var sameItem = ReferenceEquals(SelectedScan, item);
        SelectedScan = item;
        if (sameItem && HeaderFields.Count == 0 && item.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase))
            LoadSelectedScan();
        if (IsGridViewMode)
        {
            IsGridQuickPeekOpen = false;
            IsGridVerificationOpen = true;
        }
    }

    public void CloseGridVerification()
    {
        IsGridVerificationOpen = false;
    }

    public void OpenGridQuickPeek(MobileInvoiceQueueItem? item)
    {
        if (item is null) return;
        var sameItem = ReferenceEquals(SelectedScan, item);
        SelectedScan = item;
        if (sameItem && HeaderFields.Count == 0 && item.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase))
            LoadSelectedScan();
        QuickPeekActualPixels = false;
        QuickPeekShowAgentPhoto = false;
        IsGridVerificationOpen = false;
        IsGridQuickPeekOpen = true;
    }

    public void CloseGridQuickPeek()
    {
        IsGridQuickPeekOpen = false;
    }

    public void EditFromQuickPeek()
    {
        if (SelectedScan is null) return;
        IsGridQuickPeekOpen = false;
        if (IsGridViewMode)
            IsGridVerificationOpen = true;
    }

    public void QuickConfirmCard(MobileInvoiceQueueItem? item)
    {
        if (item is null) return;
        SelectedScan = item;
        CompleteCurrent(confirmed: true, allowNoteAdjustmentPosting: false, fromQuickCard: true);
    }

    public void QuickRejectCard(MobileInvoiceQueueItem? item)
    {
        if (item is null) return;
        SelectedScan = item;
        CompleteCurrent(confirmed: false, allowNoteAdjustmentPosting: false, fromQuickCard: true);
    }

    public void QuickRerunOcrCard(MobileInvoiceQueueItem? item)
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return;
        var target = item ?? SelectedScan;
        if (target is null) return;
        if (target.ImagePaths.Count == 0)
        {
            ActionNotice?.Invoke("Cannot Re-run OCR", "No image files attached to this queued scan.");
            return;
        }
        SelectedScan = target;
        var status = _server.RetryMobileInvoiceChildStage1(client.Id, client.FinancialYear, target.ScanId);
        Refresh();
        OnPropertyChanged(nameof(IsScannerProcessing));
        StatusText = status;
        var label = !string.IsNullOrWhiteSpace(target.InvoiceNumber) ? target.InvoiceNumber : target.ScanId;
        ActionNotice?.Invoke("↻ Re-running OCR", $"{label} — fresh deep InvoiceVision extraction queued");
    }

    public bool MoveGridSelection(int delta)
    {
        var list = IsGridViewMode ? GridDisplayItems.ToList() : GetSortedVisibleQueue();
        if (list.Count == 0) return false;
        if (SelectedScan is null)
        {
            SelectedScan = delta >= 0 ? list[0] : list[^1];
            return true;
        }
        var idx = list.IndexOf(SelectedScan);
        if (idx < 0)
        {
            SelectedScan = list[0];
            return true;
        }
        var nextIdx = Math.Clamp(idx + delta, 0, list.Count - 1);
        if (nextIdx == idx) return false;
        SelectedScan = list[nextIdx];
        return true;
    }

    private List<MobileInvoiceQueueItem> GetSortedVisibleQueue()
    {
        var filtered = QueueView.Cast<MobileInvoiceQueueItem>();
        return _gridSortMode switch
        {
            "Supplier A–Z" => filtered
                .OrderBy(x => string.IsNullOrWhiteSpace(x.Counterparty) ? "zzzz" : x.Counterparty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.InvoiceNumber, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            "Amount High→Low" => filtered
                .OrderByDescending(x => x.ParsedInvoiceTotalAmount)
                .ThenBy(x => x.QueuePosition)
                .ToList(),
            "Status" => filtered
                .OrderBy(x => x.IsReadyForReview ? 0 : x.NeedsReviewAttention ? 1 : x.IsScanning ? 2 : (x.IsOcrError || x.IsDuplicate) ? 3 : 4)
                .ThenBy(x => x.QueuePosition)
                .ToList(),
            "Newest First" => filtered
                .OrderByDescending(x => x.ReceivedUtc)
                .ThenBy(x => x.QueuePosition)
                .ToList(),
            _ => filtered.ToList()
        };
    }

    private List<MobileInvoiceQueueItem> GetBatchConfirmTargets()
    {
        var checkedReady = Queue.Where(x => x.IsCheckedForLink && x.IsReadyForReview).ToList();
        if (checkedReady.Count > 0) return checkedReady;
        return GetSortedVisibleQueue().Where(x => x.IsReadyForReview).ToList();
    }

    private List<MobileInvoiceQueueItem> GetBatchDuplicateTargets()
    {
        var checkedDups = Queue.Where(x => x.IsCheckedForLink && x.IsDuplicate).ToList();
        if (checkedDups.Count > 0) return checkedDups;
        return Queue.Where(x => x.IsDuplicate).ToList();
    }

    private List<MobileInvoiceQueueItem> GetBatchRerunTargets()
    {
        var checkedItems = Queue.Where(x => x.IsCheckedForLink && x.ImagePaths.Count > 0 && !x.IsScanning).ToList();
        if (checkedItems.Count > 0) return checkedItems;
        return Queue.Where(x => x.NeedsReviewAttention && x.ImagePaths.Count > 0 && !x.IsScanning).ToList();
    }

    private bool CanBatchConfirmReady() => GetBatchConfirmTargets().Count > 0;
    private bool CanBatchRemoveDuplicates() => GetBatchDuplicateTargets().Count > 0;
    private bool CanBatchRerunYellowOcr() => GetBatchRerunTargets().Count > 0;

    public string BatchConfirmButtonLabel
    {
        get
        {
            var checkedReady = Queue.Count(x => x.IsCheckedForLink && x.IsReadyForReview);
            if (checkedReady > 0) return $"✓ Confirm Checked ({checkedReady})";
            var visReady = GetSortedVisibleQueue().Count(x => x.IsReadyForReview);
            return $"✓ Confirm Ready ({visReady})";
        }
    }

    public string BatchRemoveDupsButtonLabel
    {
        get
        {
            var checkedDups = Queue.Count(x => x.IsCheckedForLink && x.IsDuplicate);
            return checkedDups > 0 ? $"✕ Remove Dups ({checkedDups})" : $"✕ Remove Dups ({_duplicateCount})";
        }
    }

    public string BatchRerunButtonLabel
    {
        get
        {
            var checkedCount = Queue.Count(x => x.IsCheckedForLink && x.ImagePaths.Count > 0 && !x.IsScanning);
            return checkedCount > 0 ? $"↻ Re-run Checked ({checkedCount})" : $"↻ Re-run Yellow ({_reviewCount})";
        }
    }

    private void NotifyBatchActionStates()
    {
        OnPropertyChanged(nameof(BatchConfirmButtonLabel));
        OnPropertyChanged(nameof(BatchRemoveDupsButtonLabel));
        OnPropertyChanged(nameof(BatchRerunButtonLabel));
        BatchConfirmReadyCommand.RaiseCanExecuteChanged();
        BatchRemoveDuplicatesCommand.RaiseCanExecuteChanged();
        BatchRerunYellowOcrCommand.RaiseCanExecuteChanged();
        SelectAllQueueScansCommand.RaiseCanExecuteChanged();
        ClearAllQueueScansCommand.RaiseCanExecuteChanged();
        UndoLastRejectCommand.RaiseCanExecuteChanged();
    }

    public (int Confirmed, int Skipped) ExecuteBatchConfirmReady(bool skipPrompt = false)
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return (0, 0);
        var targets = GetBatchConfirmTargets();
        if (targets.Count == 0) return (0, 0);

        var totalAmount = targets.Sum(x => x.ParsedInvoiceTotalAmount);
        if (!skipPrompt && System.Windows.Application.Current is not null)
        {
            var res = System.Windows.MessageBox.Show(
                $"Confirm and import {targets.Count} ready invoice(s) totaling ₹{totalAmount:N2} directly to Purchase / Sales?\n\nEvery invoice still passes full GST & math validation; any bill with an issue will be skipped safely.",
                "Confirm Ready Batch",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return (0, 0);
        }

        EnsureBatchScopeInitialized(client.Id, client.FinancialYear);
        var confirmedCount = 0;
        var skippedCount = 0;
        var confirmedTotal = 0m;
        string? firstSkipReason = null;

        foreach (var scan in targets)
        {
            try
            {
                SelectedScan = scan;
                ReconcileTaxEvidenceFromLines(isInitialLoad: true);
                RebuildTaxSlabs();
                var validation = ValidateCurrentMapping(allowNoteAdjustmentPosting: false);
                if (validation.Count > 0)
                {
                    skippedCount++;
                    firstSkipReason ??= $"{(string.IsNullOrWhiteSpace(scan.InvoiceNumber) ? scan.ScanId : scan.InvoiceNumber)}: {validation[0]}";
                    continue;
                }
                var mapped = BuildMappedResult(scan, allowNoteAdjustmentPosting: false);
                _server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scan.ScanId, confirmed: true, mapped);
                _server.SaveMobileInvoiceLearning(client.Id, client.FinancialYear, BuildLearningJson());
                BatchCompletedCount++;
                confirmedCount++;
                confirmedTotal += scan.ParsedInvoiceTotalAmount;
                RecordBatchHistory(scan, "Confirmed", canRestore: false);
            }
            catch (Exception ex)
            {
                skippedCount++;
                firstSkipReason ??= $"{(string.IsNullOrWhiteSpace(scan.InvoiceNumber) ? scan.ScanId : scan.InvoiceNumber)}: {ex.Message}";
            }
        }

        Refresh();
        if (confirmedCount > 0)
        {
            var summary = $"Batch confirmed {confirmedCount} invoice(s) · ₹{confirmedTotal:N2}" +
                          (skippedCount > 0 ? $" ({skippedCount} skipped for review)" : string.Empty);
            StatusText = summary;
            InvoiceConfirmed?.Invoke(summary, skippedCount > 0 ? (firstSkipReason ?? string.Empty) : "All posted to Purchase / Sales");
        }
        else if (skippedCount > 0)
        {
            var msg = firstSkipReason ?? $"{skippedCount} invoice(s) failed validation checks";
            StatusText = "Batch confirm skipped: " + msg;
            ActionNotice?.Invoke("Batch Confirm Skipped", msg);
        }
        return (confirmedCount, skippedCount);
    }

    public int ExecuteBatchRemoveDuplicates()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return 0;
        var targets = GetBatchDuplicateTargets();
        if (targets.Count == 0) return 0;

        EnsureBatchScopeInitialized(client.Id, client.FinancialYear);
        var removed = 0;
        foreach (var scan in targets)
        {
            try
            {
                _server.RemoveDuplicateMobileScan(client.Id, client.FinancialYear, scan.ScanId);
                BatchRejectedCount++;
                removed++;
                RecordBatchHistory(scan, "Rejected", canRestore: true);
            }
            catch { }
        }
        Refresh();
        if (removed > 0)
        {
            var msg = $"Removed {removed} duplicate invoice(s) from queue";
            StatusText = msg;
            InvoiceRejected?.Invoke(msg, "Click ✕ Rejected pill to undo / restore if needed");
        }
        return removed;
    }

    public int ExecuteBatchRerunYellowOcr()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return 0;
        var targets = GetBatchRerunTargets();
        if (targets.Count == 0) return 0;

        var queued = 0;
        foreach (var scan in targets)
        {
            try
            {
                _server.RetryMobileInvoiceChildStage1(client.Id, client.FinancialYear, scan.ScanId);
                scan.IsCheckedForLink = false;
                queued++;
            }
            catch { }
        }
        Refresh();
        OnPropertyChanged(nameof(IsScannerProcessing));
        if (queued > 0)
        {
            StatusText = $"Queued {queued} invoice(s) for fresh deep InvoiceVision OCR.";
            ActionNotice?.Invoke("↻ Re-running OCR", $"Queued {queued} invoice(s) onto GPU worker for fresh extraction");
        }
        return queued;
    }

    private void EnsureBatchScopeInitialized(long clientId, string financialYear)
    {
        var scopeKey = $"{clientId}|{financialYear}";
        if (!string.Equals(_batchScopeKey, scopeKey, StringComparison.OrdinalIgnoreCase))
        {
            _batchScopeKey = scopeKey;
            _queueBecameEmptyAfterBatch = false;
            BatchCompletedCount = 0;
            BatchRejectedCount = 0;
            BatchConfirmedHistory.Clear();
            BatchRejectedHistory.Clear();
        }
        else if (_queueBecameEmptyAfterBatch)
        {
            _queueBecameEmptyAfterBatch = false;
            BatchCompletedCount = 0;
            BatchRejectedCount = 0;
        }
    }

    private void RecordBatchHistory(MobileInvoiceQueueItem scan, string actionKind, bool canRestore)
    {
        var rec = new MobileBatchActionRecord(
            scan.ScanId,
            string.IsNullOrWhiteSpace(scan.InvoiceNumber) ? scan.ScanId : scan.InvoiceNumber,
            string.IsNullOrWhiteSpace(scan.Counterparty) ? "(Unknown Party)" : scan.Counterparty,
            scan.InvoiceTotal,
            actionKind,
            DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            canRestore);
        if (actionKind == "Confirmed")
            BatchConfirmedHistory.Insert(0, rec);
        else
            BatchRejectedHistory.Insert(0, rec);
        OnPropertyChanged(nameof(HasBatchHistoryConfirmed));
        OnPropertyChanged(nameof(HasBatchHistoryRejected));
        UndoLastRejectCommand.RaiseCanExecuteChanged();
    }

    public bool HasBatchHistoryConfirmed => BatchConfirmedHistory.Count > 0;
    public bool HasBatchHistoryRejected => BatchRejectedHistory.Count > 0;

    public bool RestoreRejectedRecord(MobileBatchActionRecord? rec)
    {
        if (rec is null || !rec.CanRestore || _server is null || _clientContext.CurrentClient is not { } client)
            return false;
        var restored = _server.RestoreRejectedMobileScan(client.Id, client.FinancialYear, rec.ScanId);
        if (restored is null)
        {
            ActionNotice?.Invoke("Restore Unavailable", $"Snapshot for {rec.InvoiceNumber} is no longer available.");
            return false;
        }
        BatchRejectedHistory.Remove(rec);
        if (BatchRejectedCount > 0) BatchRejectedCount--;
        OnPropertyChanged(nameof(HasBatchHistoryRejected));
        UndoLastRejectCommand.RaiseCanExecuteChanged();
        Refresh();
        var match = Queue.FirstOrDefault(x => string.Equals(x.ScanId, rec.ScanId, StringComparison.OrdinalIgnoreCase));
        if (match is not null) SelectedScan = match;
        StatusText = $"Restored rejected invoice {rec.InvoiceNumber} ({rec.Counterparty}) back to queue.";
        ActionNotice?.Invoke("↩ Restored to Queue", $"{rec.InvoiceNumber} · {rec.Counterparty}");
        return true;
    }

    public void UndoLastReject()
    {
        var latest = BatchRejectedHistory.FirstOrDefault(r => r.CanRestore);
        if (latest is not null)
            RestoreRejectedRecord(latest);
    }

    private void RebuildGridDisplayItems()
    {
        var filtered = GetSortedVisibleQueue();
        _gridFilteredTotalCount = filtered.Count;
        List<MobileInvoiceQueueItem> slice;
        if (_gridManualCount > 0)
        {
            _gridTotalPages = Math.Max(1, (filtered.Count + _gridManualCount - 1) / _gridManualCount);
            if (_gridPageIndex >= _gridTotalPages)
                _gridPageIndex = Math.Max(0, _gridTotalPages - 1);
            slice = filtered.Skip(_gridPageIndex * _gridManualCount).Take(_gridManualCount).ToList();
        }
        else
        {
            _gridTotalPages = 1;
            _gridPageIndex = 0;
            slice = filtered;
        }

        // Differential in-place sync so Grid ScrollViewer never jumps while refreshing
        var identical = GridDisplayItems.Count == slice.Count;
        if (identical)
        {
            for (var i = 0; i < slice.Count; i++)
            {
                if (!ReferenceEquals(GridDisplayItems[i], slice[i])) { identical = false; break; }
            }
        }
        if (!identical)
        {
            var nextSet = slice.ToHashSet();
            for (var i = GridDisplayItems.Count - 1; i >= 0; i--)
            {
                if (!nextSet.Contains(GridDisplayItems[i]))
                    GridDisplayItems.RemoveAt(i);
            }
            for (var i = 0; i < slice.Count; i++)
            {
                var target = slice[i];
                var curIdx = GridDisplayItems.IndexOf(target);
                if (curIdx < 0)
                {
                    if (i <= GridDisplayItems.Count) GridDisplayItems.Insert(i, target);
                    else GridDisplayItems.Add(target);
                }
                else if (curIdx != i)
                {
                    GridDisplayItems.Move(curIdx, i);
                }
            }
        }

        OnPropertyChanged(nameof(GridManualPagerVisibility));
        OnPropertyChanged(nameof(GridPageSummaryText));
        OnPropertyChanged(nameof(GridComputedRows));
        NotifyBatchActionStates();
        PrevGridPageCommand.RaiseCanExecuteChanged();
        NextGridPageCommand.RaiseCanExecuteChanged();
    }

    public string AutomaticMobileIdentityText { get => _automaticMobileIdentityText; private set => SetProperty(ref _automaticMobileIdentityText, value); }
    public bool ShowMappingHere
    {
        get => _showMappingHere;
        set
        {
            if (!SetProperty(ref _showMappingHere, value) || _loading || _disposed) return;
            // R46 R22: routing is Client/FY-specific, but mobile identity comes from the
            // authenticated Android heartbeat. There is no editable User-ID binding.
            if (_server is null || _clientContext.CurrentClient is not { } client) return;
            try
            {
                _server.SaveMobileLinkRoutingConfiguration(client.Id, client.FinancialYear, value);
                StatusText = value
                    ? "Show Mapping Here is ON. Authorised phone scans for this Client/FY will queue on Windows."
                    : "Show Mapping Here is OFF. New scans will stay in mobile review mode.";
            }
            catch (Exception exception)
            {
                _showMappingHere = !value;
                OnPropertyChanged(nameof(ShowMappingHere));
                StatusText = "Could not change Mobile Link routing: " + exception.Message;
            }
        }
    }
    public string PresenceText { get => _presenceText; private set => SetProperty(ref _presenceText, value); }
    public bool SameClientOnline
    {
        get => _sameClientOnline;
        private set
        {
            if (!SetProperty(ref _sameClientOnline, value)) return;
            OnPropertyChanged(nameof(PresenceBrush));
            OnPropertyChanged(nameof(PresenceDotText));
        }
    }
    public bool MobileOnline
    {
        get => _mobileOnline;
        private set
        {
            if (!SetProperty(ref _mobileOnline, value)) return;
            OnPropertyChanged(nameof(PresenceBrush));
            OnPropertyChanged(nameof(PresenceDotText));
        }
    }
    public Brush PresenceBrush => SameClientOnline ? Brushes.LimeGreen : MobileOnline ? Brushes.Orange : Brushes.Gray;
    public string PresenceDotText => SameClientOnline ? "ONLINE" : MobileOnline ? "OTHER CLIENT/FY" : "OFFLINE";
    public int PendingCount { get => _pendingCount; private set => SetProperty(ref _pendingCount, value); }
    public int InQueueCount => Queue.Count;
    public int BatchCompletedCount
    {
        get => _batchCompletedCount;
        private set
        {
            if (!SetProperty(ref _batchCompletedCount, value)) return;
            OnPropertyChanged(nameof(CompletedCount));
            OnPropertyChanged(nameof(CompletedScopeToolTip));
            OnPropertyChanged(nameof(QueueSummary));
        }
    }
    public int BatchRejectedCount
    {
        get => _batchRejectedCount;
        private set
        {
            if (!SetProperty(ref _batchRejectedCount, value)) return;
            OnPropertyChanged(nameof(HasRejectedCount));
            OnPropertyChanged(nameof(QueueSummary));
        }
    }
    public bool HasRejectedCount => _batchRejectedCount > 0;
    public int TotalCompletedCount
    {
        get => _totalCompletedCount;
        private set
        {
            if (!SetProperty(ref _totalCompletedCount, value)) return;
            OnPropertyChanged(nameof(CompletedCount));
            OnPropertyChanged(nameof(CompletedScopeToolTip));
            OnPropertyChanged(nameof(QueueSummary));
        }
    }
    public bool IsBatchCompletedMode
    {
        get => _isBatchCompletedMode;
        private set
        {
            if (!SetProperty(ref _isBatchCompletedMode, value)) return;
            OnPropertyChanged(nameof(CompletedCount));
            OnPropertyChanged(nameof(CompletedScopeLabel));
            OnPropertyChanged(nameof(CompletedScopeToolTip));
            OnPropertyChanged(nameof(QueueSummary));
        }
    }
    public int CompletedCount => IsBatchCompletedMode ? BatchCompletedCount : TotalCompletedCount;
    public string CompletedScopeLabel => IsBatchCompletedMode ? "Batch" : "Total";
    public string CompletedScopeToolTip => IsBatchCompletedMode
        ? $"Showing current batch completed ({BatchCompletedCount:N0}). Click to switch to Total ({TotalCompletedCount:N0})."
        : $"Showing Client/FY total completed ({TotalCompletedCount:N0}). Click to switch to Batch ({BatchCompletedCount:N0}).";
    private void ToggleCompletedScope() => IsBatchCompletedMode = !IsBatchCompletedMode;
    public int ScanningCount { get => _scanningCount; private set => SetProperty(ref _scanningCount, value); }
    public int ReadyCount { get => _readyCount; private set => SetProperty(ref _readyCount, value); }
    public int ReviewCount { get => _reviewCount; private set => SetProperty(ref _reviewCount, value); }
    public int RedErrorCount { get => _redErrorCount; private set => SetProperty(ref _redErrorCount, value); }
    public int DuplicateCount { get => _duplicateCount; private set => SetProperty(ref _duplicateCount, value); }
    public int CheckedCount { get => _checkedCount; private set => SetProperty(ref _checkedCount, value); }
    public int ErrorCount { get => _errorCount; private set => SetProperty(ref _errorCount, value); }
    public bool HasErrors => ErrorCount > 0;
    public bool HasReviewItems => ReviewCount > 0;
    public bool HasDuplicates => DuplicateCount > 0;
    public bool HasAnyQueueScanning => ScanningCount > 0;
    public string NextInLineText { get => _nextInLineText; private set => SetProperty(ref _nextInLineText, value); }
    public bool HasNextInLine { get => _hasNextInLine; private set => SetProperty(ref _hasNextInLine, value); }
    public event Action<string, string>? InvoiceConfirmed;
    public event Action<string, string>? InvoiceRejected;
    public event Action<string, string>? ActionNotice;
    public event EventHandler? DuplicateLinkChanged;

    private string _activeDuplicateLinkSourceScanId = string.Empty;
    private string _activeDuplicateLinkTargetScanId = string.Empty;
    public string ActiveDuplicateLinkSourceScanId => _activeDuplicateLinkSourceScanId;
    public string ActiveDuplicateLinkTargetScanId => _activeDuplicateLinkTargetScanId;
    public bool HasActiveDuplicateLink =>
        !string.IsNullOrEmpty(_activeDuplicateLinkSourceScanId) &&
        !string.IsNullOrEmpty(_activeDuplicateLinkTargetScanId);
    public Visibility ActiveDuplicateLinkVisibility =>
        (HasActiveDuplicateLink && !_isGridVerificationOpen && !_isGridQuickPeekOpen && !_isBatchHistoryOpen)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string ActiveDuplicateLinkBannerText
    {
        get
        {
            if (!HasActiveDuplicateLink) return string.Empty;
            var src = Queue.FirstOrDefault(x => x.ScanId.Equals(_activeDuplicateLinkSourceScanId, StringComparison.OrdinalIgnoreCase));
            var tgt = Queue.FirstOrDefault(x => x.ScanId.Equals(_activeDuplicateLinkTargetScanId, StringComparison.OrdinalIgnoreCase));
            if (src is null || tgt is null) return string.Empty;
            var invLabel = !string.IsNullOrWhiteSpace(tgt.InvoiceNumber) ? tgt.InvoiceNumber : tgt.ScanId;
            var party = string.IsNullOrWhiteSpace(tgt.Counterparty) ? string.Empty : $" · {tgt.Counterparty}";
            return $"Duplicate in queue: #{src.QueuePosition}  ──▶  #{tgt.QueuePosition} ({invLabel}{party})";
        }
    }

    public string JumpDuplicateLinkTargetLabel
    {
        get
        {
            var tgt = Queue.FirstOrDefault(x => x.ScanId.Equals(_activeDuplicateLinkTargetScanId, StringComparison.OrdinalIgnoreCase));
            return tgt is not null && tgt.QueuePosition > 0 ? $"Jump to #{tgt.QueuePosition}" : "Jump to Match";
        }
    }

    public MobileInvoiceQueueItem? ResolveDuplicatePartnerInQueue(MobileInvoiceQueueItem? dupItem)
    {
        if (dupItem is null || !dupItem.IsDuplicateInQueue) return null;
        if (!string.IsNullOrWhiteSpace(dupItem.DuplicateTargetId))
        {
            var direct = Queue.FirstOrDefault(x =>
                !ReferenceEquals(x, dupItem) &&
                string.Equals(x.ScanId, dupItem.DuplicateTargetId, StringComparison.OrdinalIgnoreCase));
            if (direct is not null) return direct;
        }
        var normInv = NormalizeDuplicateInvKey(dupItem.InvoiceNumber);
        if (normInv.Length >= 2)
        {
            var fallback = Queue
                .Where(x => !ReferenceEquals(x, dupItem) && NormalizeDuplicateInvKey(x.InvoiceNumber) == normInv)
                .OrderBy(x => x.IsDuplicate ? 1 : 0)
                .ThenBy(x => x.QueuePosition)
                .FirstOrDefault();
            if (fallback is not null) return fallback;
        }
        return null;
    }

    private static string NormalizeDuplicateInvKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var chars = raw.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray();
        return new string(chars);
    }

    public bool ToggleDuplicateLinkLine(MobileInvoiceQueueItem? dupItem)
    {
        if (dupItem is null || !dupItem.IsDuplicateInQueue)
        {
            ClearDuplicateLinkLine();
            return false;
        }
        if (string.Equals(_activeDuplicateLinkSourceScanId, dupItem.ScanId, StringComparison.OrdinalIgnoreCase))
        {
            ClearDuplicateLinkLine();
            return false;
        }
        var partner = ResolveDuplicatePartnerInQueue(dupItem);
        if (partner is null)
        {
            ClearDuplicateLinkLine();
            ActionNotice?.Invoke("Match Not Found in Queue", "The original invoice is no longer in the active queue.");
            return false;
        }

        _activeDuplicateLinkSourceScanId = dupItem.ScanId;
        _activeDuplicateLinkTargetScanId = partner.ScanId;

        // If Grid status filter or search hides the partner (e.g. user is on Errors/Dup filter while original is Ready),
        // reveal All so BOTH cards are on screen and connected by the live line!
        if (!IsGridFilterAll)
            GridStatusFilter = "All";
        if (!string.IsNullOrEmpty(_queueSearchText) && !QueueView.Cast<MobileInvoiceQueueItem>().Contains(partner))
            QueueSearchText = string.Empty;

        SelectedScan = dupItem;
        UpdateQueueStateMetadata();
        NotifyDuplicateLinkProperties();
        DuplicateLinkChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ClearDuplicateLinkLine()
    {
        if (string.IsNullOrEmpty(_activeDuplicateLinkSourceScanId) && string.IsNullOrEmpty(_activeDuplicateLinkTargetScanId))
            return;
        _activeDuplicateLinkSourceScanId = string.Empty;
        _activeDuplicateLinkTargetScanId = string.Empty;
        foreach (var item in Queue)
        {
            item.IsDuplicateLinkSource = false;
            item.IsDuplicateLinkTarget = false;
        }
        NotifyDuplicateLinkProperties();
        DuplicateLinkChanged?.Invoke(this, EventArgs.Empty);
    }

    public void JumpToDuplicateLinkTarget()
    {
        var partner = Queue.FirstOrDefault(x => x.ScanId.Equals(_activeDuplicateLinkTargetScanId, StringComparison.OrdinalIgnoreCase));
        if (partner is null)
        {
            ClearDuplicateLinkLine();
            return;
        }
        if (!IsGridFilterAll)
            GridStatusFilter = "All";
        if (_gridManualCount > 0)
        {
            var sorted = GetSortedVisibleQueue();
            var idx = sorted.IndexOf(partner);
            if (idx >= 0)
            {
                var targetPage = idx / _gridManualCount;
                if (targetPage != _gridPageIndex)
                {
                    _gridPageIndex = targetPage;
                    RebuildGridDisplayItems();
                }
            }
        }
        SelectedScan = partner;
        DuplicateLinkChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyDuplicateLinkProperties()
    {
        OnPropertyChanged(nameof(ActiveDuplicateLinkSourceScanId));
        OnPropertyChanged(nameof(ActiveDuplicateLinkTargetScanId));
        OnPropertyChanged(nameof(HasActiveDuplicateLink));
        OnPropertyChanged(nameof(ActiveDuplicateLinkVisibility));
        OnPropertyChanged(nameof(ActiveDuplicateLinkBannerText));
        OnPropertyChanged(nameof(JumpDuplicateLinkTargetLabel));
        ClearDuplicateLinkLineCommand.RaiseCanExecuteChanged();
        JumpToDuplicateLinkTargetCommand.RaiseCanExecuteChanged();
    }
    public string QueueSummary
    {
        get
        {
            var baseText = PendingCount == 1 ? "1 in queue" : $"{PendingCount:N0} in queue";
            var extra = new List<string>();
            if (ReadyCount > 0) extra.Add($"{ReadyCount} ready");
            if (ScanningCount > 0) extra.Add($"{ScanningCount} scanning");
            if (ErrorCount > 0) extra.Add($"{ErrorCount} error{(ErrorCount == 1 ? string.Empty : "s")}");
            if (CompletedCount > 0) extra.Add($"{CompletedCount:N0} confirmed ({CompletedScopeLabel.ToLowerInvariant()})");
            if (BatchRejectedCount > 0) extra.Add($"{BatchRejectedCount:N0} rejected");
            var linkable = Queue.Count(x => x.HasMultiPageHint);
            if (linkable > 0) extra.Add($"{linkable} linkable");
            return extra.Count > 0 ? baseText + " · " + string.Join(" · ", extra) : baseText;
        }
    }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ComputeSystemBadgeText { get => _computeSystemBadgeText; private set => SetProperty(ref _computeSystemBadgeText, value); }
    public string ComputeSystemSpecsText { get => _computeSystemSpecsText; private set => SetProperty(ref _computeSystemSpecsText, value); }
    public bool IsRemoteGpuActive
    {
        get => _isRemoteGpuActive;
        private set
        {
            if (!SetProperty(ref _isRemoteGpuActive, value)) return;
            OnPropertyChanged(nameof(ComputeBannerBackground));
            OnPropertyChanged(nameof(ComputeBannerBorder));
            OnPropertyChanged(nameof(ComputeBannerForeground));
        }
    }
    public Brush ComputeBannerBackground => IsRemoteGpuActive ? RemoteBannerBgBrush : LocalBannerBgBrush;
    public Brush ComputeBannerBorder => IsRemoteGpuActive ? RemoteBannerBorderBrush : LocalBannerBorderBrush;
    public Brush ComputeBannerForeground => IsRemoteGpuActive ? RemoteBannerFgBrush : LocalBannerFgBrush;
    public string MappingValidationText { get => _mappingValidationText; private set => SetProperty(ref _mappingValidationText, value); }
    public string DocumentOcrStatusText { get => _documentOcrStatusText; private set => SetProperty(ref _documentOcrStatusText, value); }
    private string _childStage1StatusText = "Invoice OCR Child: select a Phone Link invoice.";
    public string ChildStage1StatusText { get => _childStage1StatusText; private set => SetProperty(ref _childStage1StatusText, value); }
    public IReadOnlyList<string> ScannerAnimationStyleOptions { get; } =
        ["Optic Laser", "Neural Grid", "Minimal Glass", "Batch Rhythm"];
    public string ScannerAnimationStyle
    {
        get => _scannerAnimationStyle;
        set
        {
            var normalized = NormalizeScannerAnimationStyle(value);
            if (!SetProperty(ref _scannerAnimationStyle, normalized)) return;
            _preferences?.Set(ApplicationSettingKeys.ScannerAnimationStyle, normalized);
        }
    }
    public bool IsScannerProcessing
    {
        get
        {
            if (IsAiAnalyzing) return true;
            var scan = SelectedScan;
            if (scan is null) return false;
            var stage = scan.ChildStage1Status ?? string.Empty;
            var doc = scan.DocumentOcrState ?? string.Empty;
            return doc.Equals("Processing", StringComparison.OrdinalIgnoreCase) ||
                   stage.Contains("Queued", StringComparison.OrdinalIgnoreCase) ||
                   stage.Contains("Running", StringComparison.OrdinalIgnoreCase) ||
                   stage.Contains("Processing", StringComparison.OrdinalIgnoreCase) ||
                   stage.Contains("Extracting", StringComparison.OrdinalIgnoreCase);
        }
    }
    private static string NormalizeScannerAnimationStyle(string? style) =>
        style?.Trim() switch
        {
            var s when string.Equals(s, "Neural Grid", StringComparison.OrdinalIgnoreCase) => "Neural Grid",
            var s when string.Equals(s, "Minimal Glass", StringComparison.OrdinalIgnoreCase) => "Minimal Glass",
            var s when string.Equals(s, "Batch Rhythm", StringComparison.OrdinalIgnoreCase) => "Batch Rhythm",
            _ => "Optic Laser"
        };
    private void OnPreferenceSettingChanged(string key, string value)
    {
        if (!string.Equals(key, ApplicationSettingKeys.ScannerAnimationStyle, StringComparison.OrdinalIgnoreCase) || _disposed)
            return;
        var normalized = NormalizeScannerAnimationStyle(value);
        void Apply()
        {
            if (_disposed || string.Equals(_scannerAnimationStyle, normalized, StringComparison.Ordinal)) return;
            _scannerAnimationStyle = normalized;
            OnPropertyChanged(nameof(ScannerAnimationStyle));
        }
        var ui = System.Windows.Application.Current?.Dispatcher;
        if (ui is not null && !ui.CheckAccess())
            _ = ui.BeginInvoke(DispatcherPriority.Normal, new Action(Apply));
        else
            Apply();
    }
    public string RawOcr { get => _rawOcr; private set => SetProperty(ref _rawOcr, value); }
    public string PayloadPreview { get => _payloadPreview; private set => SetProperty(ref _payloadPreview, value); }
    public string ScanImagePath { get => _scanImagePath; private set => SetProperty(ref _scanImagePath, value); }
    public ImageSource? ScanImageSource
    {
        get => _scanImageSource;
        private set
        {
            if (SetProperty(ref _scanImageSource, value))
                OnPropertyChanged(nameof(QuickPeekImageSource));
        }
    }
    public ImageSource? AgentPhotoSource
    {
        get => _agentPhotoSource;
        private set
        {
            if (SetProperty(ref _agentPhotoSource, value))
                OnPropertyChanged(nameof(QuickPeekImageSource));
        }
    }
    public string AgentPhotoStatusText { get => _agentPhotoStatusText; private set => SetProperty(ref _agentPhotoStatusText, value); }
    internal string VerifiedCounterpartyAddress => _verifiedCounterpartyAddress;
    internal string VerifiedCounterpartyPincode => _verifiedCounterpartyPincode;
    public int SelectedScanPageCount => SelectedScan?.ImagePaths.Count ?? 0;
    public int CurrentScanPageNumber => SelectedScanPageCount > 0 ? _currentScanPageIndex + 1 : 0;
    public string ScanPageIndicatorText => SelectedScanPageCount > 1
        ? $"Page {CurrentScanPageNumber} of {SelectedScanPageCount}"
        : (SelectedScanPageCount == 1 ? "Page 1 of 1" : "No image");
    public Visibility MultiPageViewerToolbarVisibility => SelectedScanPageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
    public bool HasLiveEditedDuplicate => !string.Equals(_liveEditedDuplicateKind, "None", StringComparison.OrdinalIgnoreCase);
    public Visibility DuplicateBannerVisibility => (SelectedScan?.IsDuplicate == true || HasLiveEditedDuplicate) ? Visibility.Visible : Visibility.Collapsed;
    public bool IsSelectedScanNoteDocument => SelectedScan is not null && IsNoteDocumentType(ReadDocumentType(SelectedScan.PayloadJson));
    public Visibility NoteAdjustmentVisibility => IsSelectedScanNoteDocument ? Visibility.Visible : Visibility.Collapsed;
    public string DuplicateBannerText
    {
        get
        {
            if (SelectedScan?.IsDuplicate == true)
                return $"{SelectedScan.DuplicateBadgeText}: {SelectedScan.DuplicateDetail}";
            if (HasLiveEditedDuplicate)
            {
                var badge = _liveEditedDuplicateKind switch
                {
                    "AlreadyImported" => "ALREADY IMPORTED",
                    "AlreadyInTally" => "ALREADY IN TALLY",
                    "InvoiceInQueue" => "DUP IN QUEUE",
                    _ => "DUPLICATE"
                };
                return $"{badge}: {_liveEditedDuplicateDetail}";
            }
            return string.Empty;
        }
    }
    public Visibility MultiPageHintVisibility => SelectedScan?.HasMultiPageHint == true ? Visibility.Visible : Visibility.Collapsed;
    public string MultiPageHintText => SelectedScan?.HasMultiPageHint == true ? SelectedScan.MultiPageHint : string.Empty;
    public bool AllowDuplicateOverride
    {
        get => _allowDuplicateOverride;
        set
        {
            if (!SetProperty(ref _allowDuplicateOverride, value) || _loading) return;
            UpdateValidationState();
        }
    }
    public IReadOnlyList<string> InvoiceDirectionOptions { get; } = ["Purchase", "Sales"];
    public IReadOnlyList<string> InvoiceModeOptions { get; } = ["Accounting Invoice", "Item Invoice"];
    public string VerifiedDirection
    {
        get => _verifiedDirection;
        set
        {
            if (!SetProperty(ref _verifiedDirection, value ?? string.Empty) || _loading) return;
            _userEditedTallyPartyLedger = false;
            SyncCounterpartyFromVerifiedIdentity();
            RefreshAiMemoryBadge();
            RefreshLiveEditedDuplicateCheck();
            UpdateValidationState();
        }
    }
    public string VerifiedRecognitionMode
    {
        get => _verifiedRecognitionMode;
        set
        {
            var normalized = NormalizeRecognitionMode(value);
            if (!SetProperty(ref _verifiedRecognitionMode, normalized)) return;
            if (SelectedScan is not null)
                SelectedScan.RecognitionMode = normalized;
            OnPropertyChanged(nameof(IsAccountingInvoice));
            OnPropertyChanged(nameof(IsInventoryInvoice));
            OnPropertyChanged(nameof(AccountingRowsVisibility));
            OnPropertyChanged(nameof(InventoryRowsVisibility));
            OnPropertyChanged(nameof(PostingModePreviewText));
            if (!_loading)
            {
                if (!IsAccountingInvoice) ApplyStockAliasesToLines();
                UpdateValidationState();
            }
        }
    }
    public string PostingModePreviewText => IsAccountingInvoice
        ? $"Accounting Invoice mode · Imports {(TaxSlabs.Count > 0 ? TaxSlabs.Count : 1)} GST-slab ledger row(s) with ZERO inventory items."
        : $"Item Invoice mode · Imports {Lines.Count} inventory item row(s) with Qty, Unit & Rate.";
    public string AiMemoryBadgeText { get => _aiMemoryBadgeText; private set => SetProperty(ref _aiMemoryBadgeText, value); }
    public Visibility AiAnalysisVisibility { get => _aiAnalysisVisibility; set => SetProperty(ref _aiAnalysisVisibility, value); }
    public string AiAnalysisVerdictText { get => _aiAnalysisVerdictText; private set => SetProperty(ref _aiAnalysisVerdictText, value); }
    public string AiAnalysisBodyText { get => _aiAnalysisBodyText; private set => SetProperty(ref _aiAnalysisBodyText, value); }
    public bool IsAiAnalyzing
    {
        get => _isAiAnalyzing;
        private set
        {
            if (!SetProperty(ref _isAiAnalyzing, value)) return;
            AnalyzeWithAiCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsScannerProcessing));
        }
    }
    private static string NormalizeRecognitionMode(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) &&
        (mode.Trim().Equals("Item Invoice", StringComparison.OrdinalIgnoreCase) ||
         mode.Trim().Equals("Inventory Invoice", StringComparison.OrdinalIgnoreCase))
            ? "Item Invoice"
            : "Accounting Invoice";
    public string InvoiceSourceParties { get => _invoiceSourceParties; private set => SetProperty(ref _invoiceSourceParties, value); }
    public string AccountingReviewFocus { get => _accountingReviewFocus; private set => SetProperty(ref _accountingReviewFocus, value); }
    public Visibility OcrDiscrepancyVisibility => _ocrSourceFlags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string OcrDiscrepancyText => _ocrSourceFlags.Count > 0
        ? "Source OCR discrepancies (check the original image, correct the fields, then acknowledge): " + string.Join(" · ", _ocrSourceFlags.Take(7))
        : string.Empty;
    public bool ReviewedOcrDiscrepancies
    {
        get => _reviewedOcrDiscrepancies;
        set
        {
            if (!SetProperty(ref _reviewedOcrDiscrepancies, value) || _loading) return;
            UpdateValidationState();
        }
    }


    public bool IsAccountingInvoice =>
        !VerifiedRecognitionMode.Equals("Item Invoice", StringComparison.OrdinalIgnoreCase) &&
        !VerifiedRecognitionMode.Equals("Inventory Invoice", StringComparison.OrdinalIgnoreCase);
    public bool IsInventoryInvoice => !IsAccountingInvoice;
    public Visibility AccountingRowsVisibility => IsAccountingInvoice ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InventoryRowsVisibility => IsInventoryInvoice ? Visibility.Visible : Visibility.Collapsed;

    private MobileInvoiceLineRow? _selectedLineRow;
    public MobileInvoiceLineRow? SelectedLineRow
    {
        get => _selectedLineRow;
        set
        {
            if (!SetProperty(ref _selectedLineRow, value)) return;
            DeleteSelectedLineRowCommand.RaiseCanExecuteChanged();
        }
    }

    public MobileInvoiceQueueItem? SelectedScan
    {
        get => _selectedScan;
        set
        {
            if (!SetProperty(ref _selectedScan, value)) return;
            LoadSelectedScan();
            BindHandoffWatcher(value);
            ConfirmAndNextCommand.RaiseCanExecuteChanged();
            RejectAndNextCommand.RaiseCanExecuteChanged();
            EditFromQuickPeekCommand.RaiseCanExecuteChanged();
            PrevInvoiceCommand.RaiseCanExecuteChanged();
            NextInvoiceCommand.RaiseCanExecuteChanged();
            RetryOcrCommand.RaiseCanExecuteChanged();
            OpenInInvoiceOcrCommand.RaiseCanExecuteChanged();
            ReloadFromInvoiceVisionCommand.RaiseCanExecuteChanged();
            AddLineRowCommand.RaiseCanExecuteChanged();
            DeleteSelectedLineRowCommand.RaiseCanExecuteChanged();
            RetryChildStage1Command.RaiseCanExecuteChanged();
            AnalyzeWithAiCommand.RaiseCanExecuteChanged();
            TeachAiMemoryCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsAccountingInvoice));
            OnPropertyChanged(nameof(IsInventoryInvoice));
            OnPropertyChanged(nameof(AccountingRowsVisibility));
            OnPropertyChanged(nameof(InventoryRowsVisibility));
            OnPropertyChanged(nameof(PostingModePreviewText));
            OnPropertyChanged(nameof(VerificationOverlayHeaderText));
            UpdateQueueStateMetadata();
        }
    }

    public void PrepareForDisplay()
    {
        if (System.Windows.Application.Current?.Dispatcher is not null)
            RefreshFromUi();
        else
            Refresh();
    }

    private void RetrySelectedOcr()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client || SelectedScan is not { } scan)
            return;
        var result = _server.RetryMobileInvoiceDocumentOcr(client.Id, client.FinancialYear, scan.ScanId);
        StatusText = result;
        // A manual refresh reports the most recent recognition state. A retry must
        // not create a duplicate scan or bypass confirmation when OCR is unavailable.
        Refresh();
        OnPropertyChanged(nameof(IsScannerProcessing));
        if (result.StartsWith("Cannot retry", StringComparison.OrdinalIgnoreCase) ||
            result.Contains("missing", StringComparison.OrdinalIgnoreCase))
            StatusText = result;
    }

    private void RefreshFromUi() => _ = RefreshFromUiAsync(activateDeferred: true);

    private async Task RefreshFromUiAsync(bool activateDeferred = true)
    {
        if (_disposed) return;
        if (_loading)
        {
            _refreshPending = true;
            return;
        }
        var client = _clientContext.CurrentClient;
        if (client is null) return;
        if (_server is null)
        {
            StatusText = "Mobile Link is available on the Main Server Windows app only.";
            return;
        }
        _loading = true;
        try
        {
            var server = _server;
            var clientId = client.Id;
            var financialYear = client.FinancialYear;
            var snapshot = await Task.Run(() =>
            {
                if (activateDeferred)
                    server.ActivateDeferredQueueOcrForClient(clientId, financialYear);
                return FetchRefreshSnapshot(server, clientId, financialYear);
            });
            if (_disposed ||
                _clientContext.CurrentClient is not { } activeClient ||
                activeClient.Id != clientId ||
                !string.Equals(activeClient.FinancialYear, financialYear, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            ApplyRefreshSnapshot(snapshot.State, snapshot.Rows, snapshot.StockItems, snapshot.Units, snapshot.StockAliases, snapshot.UnitMappings);
        }
        catch (Exception exception) { StatusText = "Mobile Link refresh failed: " + exception.Message; }
        finally
        {
            _loading = false;
            if (_refreshPending && !_disposed)
            {
                _refreshPending = false;
                _ = RefreshFromUiAsync(activateDeferred: false);
            }
        }
    }

    public void Refresh()
    {
        if (_disposed || _loading) return;
        var client = _clientContext.CurrentClient;
        if (client is null) return;
        if (_server is null)
        {
            StatusText = "Mobile Link is available on the Main Server Windows app only.";
            return;
        }
        _loading = true;
        try
        {
            var snapshot = FetchRefreshSnapshot(_server, client.Id, client.FinancialYear);
            ApplyRefreshSnapshot(snapshot.State, snapshot.Rows, snapshot.StockItems, snapshot.Units, snapshot.StockAliases, snapshot.UnitMappings);
        }
        catch (Exception exception) { StatusText = "Mobile Link refresh failed: " + exception.Message; }
        finally { _loading = false; }
    }

    private static (
        MobileLinkClientState State,
        MobileInvoiceQueueItem[] Rows,
        IReadOnlyList<string> StockItems,
        IReadOnlyList<string> Units,
        IReadOnlyList<StockItemAliasRecord> StockAliases,
        IReadOnlyList<StockUnitMappingRecord> UnitMappings)
        FetchRefreshSnapshot(SecureLanServerService server, long clientId, string financialYear)
    {
        server.EnsureInitializedForUi();
        var state = server.GetMobileLinkPresenceState(clientId, financialYear);
        var rows = server.GetMobileInvoiceQueue(clientId, financialYear)
            .Where(x => x.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        state.PendingCount = rows.Length;
        state.CompletedCount = server.GetMobileConfirmedCount(clientId, financialYear);
        var stockItems = server.GetInvoiceStockItemNames(clientId, financialYear);
        var units = server.GetInvoiceUnitNames(clientId, financialYear);
        var stockAliases = server.GetInvoiceStockItemAliases(clientId, financialYear);
        var unitMappings = server.GetInvoiceUnitMappings(clientId, financialYear);
        return (state, rows, stockItems, units, stockAliases, unitMappings);
    }

    private void ApplyRefreshSnapshot(
        MobileLinkClientState state,
        MobileInvoiceQueueItem[] rows,
        IReadOnlyList<string> stockItems,
        IReadOnlyList<string> units,
        IReadOnlyList<StockItemAliasRecord> stockAliases,
        IReadOnlyList<StockUnitMappingRecord> unitMappings)
    {
        var nextItemAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in stockAliases ?? [])
        {
            var aliasKey = AccountingText.CleanWhitespace(alias.ImportedAlias);
            var itemVal = (alias.StockItemName ?? string.Empty).Trim();
            if (aliasKey.Length > 0 && itemVal.Length > 0)
                nextItemAliases[aliasKey] = itemVal;
        }
        _stockItemAliasMap = nextItemAliases;

        var nextUnitMappings = new Dictionary<(string Item, string Unit), string>();
        foreach (var umap in unitMappings ?? [])
        {
            var itemKey = AccountingText.CleanWhitespace(umap.StockItemName).ToUpperInvariant();
            var impUnit = (umap.ImportedUnit ?? string.Empty).Trim().ToUpperInvariant();
            var finUnit = (umap.FinalUnit ?? string.Empty).Trim();
            if (impUnit.Length > 0 && finUnit.Length > 0)
                nextUnitMappings[(itemKey, impUnit)] = finUnit;
        }
        _stockUnitAliasMap = nextUnitMappings;
        AutomaticMobileIdentityText = state.LinkedUserId.Length == 0 ? "Waiting for an authenticated Android heartbeat" : $"{state.LinkedUserId} · authenticated";
        ShowMappingHere = state.ShowMappingHere;
        SameClientOnline = state.SameClientOnline;
        MobileOnline = state.MobileOnline;
        PresenceText = state.PresenceText + (string.IsNullOrWhiteSpace(state.CurrentMobileModule) ? string.Empty : $" · {state.CurrentMobileModule}");
        // R93: a presence/queue refresh must not erase edits or re-acknowledge
        // a different photograph. Retain only while exact source/payload identity is unchanged.
        var previousScan = SelectedScan;
        var selectedId = previousScan?.ScanId;
        var previousHeaders = HeaderFields.ToDictionary(x => x.Key, x => x.SelectedValue, StringComparer.OrdinalIgnoreCase);
        var previousLines = Lines.Select(x => new[] { x.Description, x.HsnSac, x.Quantity, x.Unit,
            x.Rate, x.Discount, x.Taxable, x.GstRate, x.Cgst, x.Sgst, x.Igst, x.Cess,
            x.LineTotal, x.StockItem, x.Ledger }).ToArray();
        var previousDirection = VerifiedDirection;
        var previousReviewed = ReviewedOcrDiscrepancies;
        var checkedIds = Queue.Where(x => x.IsCheckedForLink).Select(x => x.ScanId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // v4.0.0.756: In-place differential sync of Queue (never Queue.Clear() on every OCR/heartbeat tick!)
        // so WPF's QueueListBox ScrollViewer never jumps back to top while the user is scrolled down.
        var sequenceIdentical = Queue.Count == rows.Length;
        if (sequenceIdentical)
        {
            for (var qi = 0; qi < rows.Length; qi++)
            {
                if (!ReferenceEquals(Queue[qi], rows[qi]))
                {
                    sequenceIdentical = false;
                    break;
                }
            }
        }
        if (!sequenceIdentical)
        {
            QueueRefreshStarting?.Invoke(this, EventArgs.Empty);
            try
            {
                var nextSet = rows.ToHashSet();
                for (var qi = Queue.Count - 1; qi >= 0; qi--)
                {
                    if (!nextSet.Contains(Queue[qi]))
                    {
                        Queue[qi].PropertyChanged -= OnQueueItemPropertyChanged;
                        Queue.RemoveAt(qi);
                    }
                }
                for (var qi = 0; qi < rows.Length; qi++)
                {
                    var targetRow = rows[qi];
                    targetRow.IsCheckedForLink = checkedIds.Contains(targetRow.ScanId);
                    var existingIdx = Queue.IndexOf(targetRow);
                    if (existingIdx < 0)
                    {
                        targetRow.PropertyChanged -= OnQueueItemPropertyChanged;
                        targetRow.PropertyChanged += OnQueueItemPropertyChanged;
                        if (qi <= Queue.Count) Queue.Insert(qi, targetRow);
                        else Queue.Add(targetRow);
                    }
                    else if (existingIdx != qi)
                    {
                        Queue.Move(existingIdx, qi);
                    }
                }
            }
            finally
            {
                QueueRefreshCompleted?.Invoke(this, EventArgs.Empty);
            }
        }
        var activeScopeClient = _clientContext.CurrentClient;
        var scopeKey = activeScopeClient is null ? string.Empty : $"{activeScopeClient.Id}|{activeScopeClient.FinancialYear}";
        if (!string.Equals(_batchScopeKey, scopeKey, StringComparison.OrdinalIgnoreCase))
        {
            _batchScopeKey = scopeKey;
            _queueBecameEmptyAfterBatch = false;
            BatchCompletedCount = 0;
        }
        else if (rows.Length == 0)
        {
            if (BatchCompletedCount > 0) _queueBecameEmptyAfterBatch = true;
        }
        else if (_queueBecameEmptyAfterBatch)
        {
            _queueBecameEmptyAfterBatch = false;
            BatchCompletedCount = 0;
        }
        PendingCount = rows.Length;
        TotalCompletedCount = state.CompletedCount;
        UpdateQueueStateMetadata();
        OnPropertyChanged(nameof(QueueSummary));
        RaiseQueueActionCanExecuteChanged();
        if (!string.IsNullOrWhiteSpace(QueueSearchText) || !_gridStatusFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            QueueRefreshStarting?.Invoke(this, EventArgs.Empty);
            try { QueueView.Refresh(); }
            finally { QueueRefreshCompleted?.Invoke(this, EventArgs.Empty); }
        }
        RebuildGridDisplayItems();
        OnPropertyChanged(nameof(QueueSearchMatchSummaryText));
        ClearQueueSearchCommand.RaiseCanExecuteChanged();
        BackupRemainingQueueCommand.RaiseCanExecuteChanged();
        // Fix137 R46 R3: Mobile Link verifies OCR/header evidence and Inventory Stock/Unit
        // choices only. Posting Ledger allocation belongs to Sales/Purchase and is not loaded here.
        StockItemOptions.ReplaceWith(stockItems);
        UnitOptions.ReplaceWith(units);
        MobileInvoiceQueueItem? nextSelected = null;
        if (!string.IsNullOrWhiteSpace(selectedId))
            nextSelected = rows.FirstOrDefault(x => x.ScanId.Equals(selectedId, StringComparison.OrdinalIgnoreCase));
        if (nextSelected is null && !string.IsNullOrWhiteSpace(_preferredNextVisibleScanId))
        {
            nextSelected = rows.FirstOrDefault(x => x.ScanId.Equals(_preferredNextVisibleScanId, StringComparison.OrdinalIgnoreCase));
        }
        _preferredNextVisibleScanId = string.Empty;
        if (nextSelected is null && _preferredQueueIndex >= 0 && rows.Length > 0)
        {
            var clamped = Math.Clamp(_preferredQueueIndex, 0, rows.Length - 1);
            nextSelected = rows[clamped];
        }
        _preferredQueueIndex = -1;
        nextSelected ??= rows.FirstOrDefault();

        var unchangedReadyScan = previousScan is not null &&
                                 nextSelected is not null &&
                                 HeaderFields.Count > 0 &&
                                 (ScanImageSource is not null || !string.IsNullOrWhiteSpace(ScanImagePath)) &&
                                 string.Equals(_loadedScanId, nextSelected.ScanId, StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(_loadedScanOcrState, "Ready", StringComparison.OrdinalIgnoreCase) &&
                                 previousScan.ScanId.Equals(nextSelected.ScanId, StringComparison.OrdinalIgnoreCase) &&
                                 previousScan.ClientId == nextSelected.ClientId &&
                                 previousScan.FinancialYear.Equals(nextSelected.FinancialYear, StringComparison.OrdinalIgnoreCase) &&
                                 previousScan.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase) &&
                                 nextSelected.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(_loadedScanPayloadJson, nextSelected.PayloadJson, StringComparison.Ordinal) &&
                                 _loadedScanRawOcrLength == (nextSelected.RawOcr?.Length ?? 0) &&
                                 string.Equals(previousScan.PayloadJson, nextSelected.PayloadJson, StringComparison.Ordinal) &&
                                 string.Equals(previousScan.RawOcr, nextSelected.RawOcr, StringComparison.Ordinal) &&
                                 previousScan.ImagePaths.SequenceEqual(nextSelected.ImagePaths, StringComparer.OrdinalIgnoreCase);

        if (unchangedReadyScan)
        {
            _selectedScan = nextSelected;
            OnPropertyChanged(nameof(SelectedScan));
            OnPropertyChanged(nameof(DuplicateBannerVisibility));
            OnPropertyChanged(nameof(DuplicateBannerText));
            OnPropertyChanged(nameof(MultiPageHintVisibility));
            OnPropertyChanged(nameof(MultiPageHintText));
            BindHandoffWatcher(nextSelected);
            ConfirmAndNextCommand.RaiseCanExecuteChanged();
            PostNoteAdjustmentCommand.RaiseCanExecuteChanged();
            OpenPartyLedgerMappingCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsSelectedScanNoteDocument));
            OnPropertyChanged(nameof(NoteAdjustmentVisibility));
            RejectAndNextCommand.RaiseCanExecuteChanged();
            PrevInvoiceCommand.RaiseCanExecuteChanged();
            NextInvoiceCommand.RaiseCanExecuteChanged();
            OpenInInvoiceOcrCommand.RaiseCanExecuteChanged();
            ReloadFromInvoiceVisionCommand.RaiseCanExecuteChanged();
            AddLineRowCommand.RaiseCanExecuteChanged();
            DeleteSelectedLineRowCommand.RaiseCanExecuteChanged();
            RetryChildStage1Command.RaiseCanExecuteChanged();
            AnalyzeWithAiCommand.RaiseCanExecuteChanged();
            TeachAiMemoryCommand.RaiseCanExecuteChanged();
            UpdateQueueStateMetadata();
        }
        else
        {
            if (ReferenceEquals(SelectedScan, nextSelected)) LoadSelectedScan();
            else SelectedScan = nextSelected;
            if (previousScan is not null && nextSelected is not null &&
                previousScan.ScanId.Equals(nextSelected.ScanId, StringComparison.OrdinalIgnoreCase) &&
                previousScan.ClientId == nextSelected.ClientId &&
                previousScan.FinancialYear.Equals(nextSelected.FinancialYear, StringComparison.OrdinalIgnoreCase) &&
                previousScan.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase) &&
                nextSelected.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(previousScan.PayloadJson, nextSelected.PayloadJson, StringComparison.Ordinal) &&
                previousLines.Length == Lines.Count)
            {
                foreach (var field in HeaderFields)
                    if (previousHeaders.TryGetValue(field.Key, out var edited)) field.SelectedValue = edited;
                for (var i = 0; i < Lines.Count; i++)
                {
                    var line = Lines[i]; var values = previousLines[i];
                    line.Description = values[0]; line.HsnSac = values[1]; line.Quantity = values[2];
                    line.Unit = values[3]; line.Rate = values[4]; line.Discount = values[5];
                    line.Taxable = values[6]; line.GstRate = values[7]; line.Cgst = values[8];
                    line.Sgst = values[9]; line.Igst = values[10]; line.Cess = values[11];
                    line.LineTotal = values[12]; line.StockItem = values[13]; line.Ledger = values[14];
                }
                VerifiedDirection = previousDirection;
                _reviewedOcrDiscrepancies = previousReviewed && _ocrSourceFlags.Count > 0;
                OnPropertyChanged(nameof(ReviewedOcrDiscrepancies));
                ReconcileTaxEvidenceFromLines();
                RebuildTaxSlabs();
                UpdateValidationState();
            }
        }
        RetryOcrCommand.RaiseCanExecuteChanged();
        UpdateQueueTimingEstimates();
        _ = RefreshComputeSystemStatusAsync();
        StatusText = state.SameClientOnline
            ? $"Mobile Link online automatically for this Client/FY · {QueueSummary}."
            : state.MobileOnline
                ? $"An authorised Android session is online on another Client/FY · {QueueSummary}."
                : $"Waiting for an authenticated Android heartbeat for this Client/FY · {QueueSummary}.";
    }

    private void RefreshPresence()
    {
        if (_disposed) return;
        var client = _clientContext.CurrentClient;
        if (client is null || _server is null) return;
        try
        {
            var state = _server.GetMobileLinkPresenceState(client.Id, client.FinancialYear);
            SameClientOnline = state.SameClientOnline;
            MobileOnline = state.MobileOnline;
            AutomaticMobileIdentityText = state.LinkedUserId.Length == 0 ? "Waiting for an authenticated Android heartbeat" : $"{state.LinkedUserId} · authenticated";
            PresenceText = state.PresenceText + (string.IsNullOrWhiteSpace(state.CurrentMobileModule) ? string.Empty : $" · {state.CurrentMobileModule}");
        }
        catch { /* Presence heartbeat must never disturb the mapping queue UI. */ }
    }

    private void RetrySelectedChildStage1()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client || SelectedScan is not { } scan)
            return;
        var status = _server.RetryMobileInvoiceChildStage1(client.Id, client.FinancialYear, scan.ScanId);
        Refresh();
        OnPropertyChanged(nameof(IsScannerProcessing));
        StatusText = status;
    }

    private void OpenSelectedInInvoiceOcr()
    {
        if (SelectedScan is not { } scan) return;
        try {
            if (_handoffWatcher is null || _handoffPollTimer is null || !_handoffPollTimer.IsEnabled)
                BindHandoffWatcher(scan);
            var active = _clientContext.CurrentClient;
            var verified = InvoiceOcrChildBridge.OpenReview(
                scan.ImagePaths, scan.ClientId, scan.FinancialYear, scan.ScanId,
                scan.ChildStage1Archive, scan.EvidenceFolder, active?.Gstin, active?.ClientName);
            StatusText = verified
                ? "Opened original photo AND InvoiceVision v2 extracted result side-by-side."
                : "Opened original Phone Link photo in InvoiceVision Child v2.";
        } catch (Exception ex) {
            StatusText = "InvoiceVision Child could not open: " + ex.Message;
        }
    }

    internal void AddLineRow()
    {
        if (SelectedScan is null) return;
        _summaryLayoutAuthority = false;
        _authoritativeTaxSlabs.Clear();
        var row = new MobileInvoiceLineRow();
        row.PropertyChanged += OnMappingValueChanged;
        Lines.Add(row);
        SelectedLineRow = row;
        RebuildTaxSlabs();
        UpdateValidationState();
        StatusText = $"Added row {Lines.Count}. Edit fields then tab out to recalculate.";
    }

    internal void DeleteSelectedLineRow()
    {
        if (SelectedLineRow is not { } row) return;
        _summaryLayoutAuthority = false;
        _authoritativeTaxSlabs.Clear();
        row.PropertyChanged -= OnMappingValueChanged;
        var idx = Lines.IndexOf(row);
        Lines.Remove(row);
        SelectedLineRow = Lines.Count > 0 ? Lines[Math.Clamp(idx, 0, Lines.Count - 1)] : null;
        ReconcileTaxEvidenceFromLines(lineCollectionChanged: true);
        RebuildTaxSlabs();
        UpdateValidationState();
        StatusText = "Removed selected row and recalculated totals.";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return string.Empty;
    }

    private bool FilterQueueItem(object obj)
    {
        if (obj is not MobileInvoiceQueueItem item) return false;
        if (_gridStatusFilter.Equals("Ready", StringComparison.OrdinalIgnoreCase) && !item.IsReadyForReview)
            return false;
        if (_gridStatusFilter.Equals("Review", StringComparison.OrdinalIgnoreCase) && !item.NeedsReviewAttention)
            return false;
        if (_gridStatusFilter.Equals("Scanning", StringComparison.OrdinalIgnoreCase) && !item.IsScanning)
            return false;
        if (_gridStatusFilter.Equals("Errors", StringComparison.OrdinalIgnoreCase) &&
            !(item.IsOcrError || item.IsDuplicate))
            return false;
        if (string.IsNullOrWhiteSpace(_queueSearchText)) return true;
        var terms = FlexibleFilterMatcher.SplitFilterTerms(_queueSearchText);
        if (terms.Count == 0) return true;

        var basicHaystack = string.Join(" ", new[]
        {
            item.Counterparty,
            item.InvoiceNumber,
            item.InvoiceDate,
            item.InvoiceTotal,
            item.ScanId,
            item.Direction,
            item.RecognitionMode,
            item.DocumentOcrState,
            string.Join(" ", item.ImagePaths.Select(p => Path.GetFileName(p) ?? string.Empty))
        });
        if (terms.All(term => MatchesQueueTerm(basicHaystack, term, item.InvoiceTotal)))
            return true;

        if (!string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            try
            {
                if (JsonNode.Parse(item.PayloadJson) is JsonObject payload)
                {
                    var extra = string.Join(" ", new[]
                    {
                        payload["counterparty"]?["name"]?.ToString() ?? string.Empty,
                        payload["counterparty"]?["gstin"]?.ToString() ?? string.Empty,
                        payload["counterparty"]?["pan"]?.ToString() ?? string.Empty,
                        payload["counterparty"]?["address"]?.ToString() ?? string.Empty,
                        payload["seller"]?["name"]?.ToString() ?? string.Empty,
                        payload["seller"]?["gstin"]?.ToString() ?? string.Empty,
                        payload["seller"]?["pan"]?.ToString() ?? string.Empty,
                        payload["buyer"]?["name"]?.ToString() ?? string.Empty,
                        payload["buyer"]?["gstin"]?.ToString() ?? string.Empty,
                        payload["buyer"]?["pan"]?.ToString() ?? string.Empty
                    });
                    var combined = basicHaystack + " " + extra;
                    return terms.All(term => MatchesQueueTerm(combined, term, item.InvoiceTotal));
                }
            }
            catch { /* Fall through when payload JSON cannot be parsed. */ }
        }
        return false;
    }

    private static bool MatchesQueueTerm(string haystack, string term, string invoiceTotalText)
    {
        if (haystack.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
        if (FlexibleFilterMatcher.IsComparisonQuery(term) || FlexibleFilterMatcher.TryParseAmount(term, out _))
        {
            if (decimal.TryParse((invoiceTotalText ?? string.Empty).Replace(",", string.Empty, StringComparison.Ordinal),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                    CultureInfo.InvariantCulture, out var parsedAmount) &&
                FlexibleFilterMatcher.MatchesAmount(parsedAmount, term))
                return true;
        }
        var words = term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length > 1 && words.All(word => haystack.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private void BackupRemainingQueue()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client)
        {
            StatusText = "Select an active Client/FY before backing up remaining queue photos.";
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose folder to save remaining pending queue backup",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        try
        {
            var (scans, files, manifestPath) = _server.BackupRemainingQueuePhotos(client.Id, client.FinancialYear, dialog.FolderName);
            StatusText = scans > 0
                ? $"Backed up {scans} remaining invoice(s) ({files} photo(s)) to {Path.GetDirectoryName(manifestPath)}."
                : "No remaining pending queue photos found to back up.";
        }
        catch (Exception ex)
        {
            StatusText = "Queue backup failed: " + ex.Message;
        }
    }

    private void ImportBackupQueue()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client)
        {
            StatusText = "Select an active Client/FY before importing a backed-up queue.";
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select backed-up queue folder to import",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        try
        {
            var (_, _, msg) = _server.ImportBackedUpQueuePhotos(client.Id, client.FinancialYear, dialog.FolderName, triggerOcr: true);
            Refresh();
            StatusText = msg;
        }
        catch (Exception ex)
        {
            StatusText = "Backup import failed: " + ex.Message;
        }
    }

    private void BindHandoffWatcher(MobileInvoiceQueueItem? scan)
    {
        lock (_handoffReloadLock)
        {
            _handoffDebounceTimer?.Stop();
            _handoffPollTimer?.Stop();
            if (_handoffWatcher is not null)
            {
                _handoffWatcher.EnableRaisingEvents = false;
                _handoffWatcher.Dispose();
                _handoffWatcher = null;
            }
            _watchedHandoffDir = string.Empty;
            _lastAppliedHandoffWriteUtc = DateTime.MinValue;

            if (_disposed || scan is null || string.IsNullOrWhiteSpace(scan.EvidenceFolder) || !Directory.Exists(scan.EvidenceFolder))
                return;

            var handoffDir = Path.Combine(scan.EvidenceFolder, "ChildHandoff");
            _watchedHandoffDir = handoffDir;
            var resultPath = Path.Combine(handoffDir, "result.json");
            var flagPath = Path.Combine(handoffDir, "handoff_updated.flag");
            if (File.Exists(resultPath))
                _lastAppliedHandoffWriteUtc = File.GetLastWriteTimeUtc(resultPath);
            if (File.Exists(flagPath))
            {
                var flagUtc = File.GetLastWriteTimeUtc(flagPath);
                if (flagUtc > _lastAppliedHandoffWriteUtc)
                    _lastAppliedHandoffWriteUtc = flagUtc;
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null) return;

            _handoffDebounceTimer ??= new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            _handoffDebounceTimer.Tick -= OnHandoffDebounceTick;
            _handoffDebounceTimer.Tick += OnHandoffDebounceTick;

            if (_handoffPollTimer is null)
            {
                _handoffPollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(1200)
                };
                _handoffPollTimer.Tick += (_, _) => TryAutoReloadSelectedHandoff();
            }
            _handoffPollTimer.Start();

            try
            {
                var watcher = new System.IO.FileSystemWatcher(scan.EvidenceFolder, "*.*")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = System.IO.NotifyFilters.LastWrite | System.IO.NotifyFilters.CreationTime | System.IO.NotifyFilters.FileName
                };
                watcher.Changed += OnHandoffFileEvent;
                watcher.Created += OnHandoffFileEvent;
                watcher.Renamed += OnHandoffFileEvent;
                watcher.EnableRaisingEvents = true;
                _handoffWatcher = watcher;
            }
            catch { /* Ignore watcher setup errors on restricted paths; poll timer + manual Reload remain active. */ }
        }
    }

    private void OnHandoffFileEvent(object sender, System.IO.FileSystemEventArgs e)
    {
        if (_disposed) return;
        var fileName = Path.GetFileName(e.FullPath);
        if (!fileName.Equals("handoff_updated.flag", StringComparison.OrdinalIgnoreCase) &&
            !fileName.Equals("result.json", StringComparison.OrdinalIgnoreCase))
            return;
        var parentDir = Path.GetFileName(Path.GetDirectoryName(e.FullPath) ?? string.Empty);
        if (!parentDir.Equals("ChildHandoff", StringComparison.OrdinalIgnoreCase))
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || _disposed) return;
        _ = dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed || _handoffDebounceTimer is null) return;
            _handoffDebounceTimer.Stop();
            _handoffDebounceTimer.Start();
        }), DispatcherPriority.Background);
    }

    private void OnHandoffDebounceTick(object? sender, EventArgs e)
    {
        _handoffDebounceTimer?.Stop();
        TryAutoReloadSelectedHandoff();
    }

    internal bool TryAutoReloadSelectedHandoff()
    {
        if (_disposed || SelectedScan is not { } scan || string.IsNullOrWhiteSpace(scan.EvidenceFolder))
            return false;

        var handoffDir = Path.Combine(scan.EvidenceFolder, "ChildHandoff");
        if (!string.IsNullOrWhiteSpace(_watchedHandoffDir) &&
            !handoffDir.Equals(_watchedHandoffDir, StringComparison.OrdinalIgnoreCase))
            return false;

        var resultPath = Path.Combine(handoffDir, "result.json");
        var flagPath = Path.Combine(handoffDir, "handoff_updated.flag");
        if (!File.Exists(resultPath))
            return false;

        var latestWriteUtc = File.GetLastWriteTimeUtc(resultPath);
        if (File.Exists(flagPath))
        {
            var flagUtc = File.GetLastWriteTimeUtc(flagPath);
            if (flagUtc > latestWriteUtc) latestWriteUtc = flagUtc;
        }
        if (latestWriteUtc <= _lastAppliedHandoffWriteUtc)
            return false;

        try
        {
            if (HeaderFields.Count == 0)
            {
                // Scan was opened while still Processing/Pending; once Ready (or result.json landed),
                // materialize the full Mapping fields live instead of letting ApplyVerifiedInvoiceVisionJson bail out!
                if (scan.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(scan.PayloadJson))
                {
                    LoadSelectedScan();
                    if (HeaderFields.Count > 0)
                    {
                        _lastAppliedHandoffWriteUtc = latestWriteUtc;
                        StatusText = "Live-loaded completed OCR result for this open invoice.";
                        return true;
                    }
                }
                else
                {
                    _ = RefreshFromUiAsync(activateDeferred: false);
                }
                return false;
            }
            var rawJson = File.ReadAllText(resultPath, System.Text.Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(rawJson)) return false;
            ApplyVerifiedInvoiceVisionJson(rawJson);
            _lastAppliedHandoffWriteUtc = latestWriteUtc;
            StatusText = "Auto-reloaded verified edits from InvoiceVision Child.";
            return true;
        }
        catch (IOException)
        {
            // Defer non-blocking reload through the debounce timer instead of stalling the UI thread.
            if (!_disposed && _handoffDebounceTimer is not null)
            {
                _handoffDebounceTimer.Stop();
                _handoffDebounceTimer.Start();
            }
            return false;
        }
        catch (Exception ex)
        {
            StatusText = "Auto-reload from InvoiceVision failed: " + ex.Message;
            return false;
        }
    }

    internal void ReloadFromInvoiceVision()
    {
        if (SelectedScan is not { } scan) return;
        var handoffPath = string.IsNullOrWhiteSpace(scan.EvidenceFolder)
            ? string.Empty
            : Path.Combine(scan.EvidenceFolder, "ChildHandoff", "result.json");
        var candidatePaths = new[]
        {
            handoffPath,
            scan.ChildStage1Archive
        }
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => File.GetLastWriteTimeUtc(p))
            .ToArray();

        if (candidatePaths.Length == 0)
        {
            StatusText = "No saved InvoiceVision result JSON found for this scan yet. Click 'Save & Pass to AAH' in InvoiceVision Child first.";
            return;
        }
        try
        {
            var rawJson = File.ReadAllText(candidatePaths[0], System.Text.Encoding.UTF8);
            ApplyVerifiedInvoiceVisionJson(rawJson);
            var latestWriteUtc = File.GetLastWriteTimeUtc(candidatePaths[0]);
            var handoffFlag = string.IsNullOrWhiteSpace(scan.EvidenceFolder)
                ? string.Empty
                : Path.Combine(scan.EvidenceFolder, "ChildHandoff", "handoff_updated.flag");
            if (!string.IsNullOrWhiteSpace(handoffFlag) && File.Exists(handoffFlag))
            {
                var flagUtc = File.GetLastWriteTimeUtc(handoffFlag);
                if (flagUtc > latestWriteUtc) latestWriteUtc = flagUtc;
            }
            if (latestWriteUtc > _lastAppliedHandoffWriteUtc)
                _lastAppliedHandoffWriteUtc = latestWriteUtc;
            StatusText = "Reloaded verified edits from " + Path.GetFileName(candidatePaths[0]) + ".";
        }
        catch (Exception ex)
        {
            StatusText = "Could not reload InvoiceVision edits: " + ex.Message;
        }
    }

    internal void ApplyVerifiedInvoiceVisionJson(string resultJson, bool skipAgentPhotoRender = false)
    {
        var doc = JsonNode.Parse(resultJson)?.AsObject();
        if (doc is null || HeaderFields.Count == 0) return;

        _summaryLayoutAuthority = false;
        _authoritativeTaxSlabs.Clear();
        var prevDir = _verifiedDirection;
        var prevCp = HeaderFields.FirstOrDefault(x => x.Key.Equals("counterparty", StringComparison.OrdinalIgnoreCase))?.SelectedValue ?? string.Empty;
        var prevGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(
            HeaderFields.FirstOrDefault(x => x.Key.Equals("counterpartyGstin", StringComparison.OrdinalIgnoreCase))?.SelectedValue ?? string.Empty);
        _reconcilingMapping = true;
        var clearOcrFlags = false;
        var distinctReloadedFlags = Array.Empty<string>();
        try
        {
            static string JStr(JsonNode? node) => node is null ? string.Empty : (node.ToString() ?? string.Empty).Trim();
            static string JAmt(JsonNode? node)
            {
                if (node is null) return "0.00";
                var raw = JStr(node);
                return decimal.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d)
                    ? d.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                    : raw;
            }
            void SetHeader(string key, string val)
            {
                var f = HeaderFields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (f is not null && !string.Equals(f.SelectedValue, val, StringComparison.Ordinal))
                    f.SelectedValue = val;
            }

            var dir = JStr(doc["direction"]);
            if (InvoiceDirectionOptions.Contains(dir, StringComparer.OrdinalIgnoreCase))
                _verifiedDirection = dir;

            var seller = doc["seller"] as JsonObject;
            var buyer = doc["buyer"] as JsonObject;
            var cp = dir.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? buyer : seller;
            var cpName = JStr(cp?["name"]);
            var cpGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(JStr(cp?["gstin"]));
            var cpPanRaw = JStr(cp?["pan"]).Trim().ToUpperInvariant();
            var resolvedPan = cpPanRaw.Length == 10
                ? cpPanRaw
                : (cpGstin.Length == 15 ? MobileInvoicePartyIdentityResolver.PanFromGstin(cpGstin) : string.Empty);
            var cpAddress = JStr(cp?["address"]);
            var cpPincode = JStr(cp?["pincode"]);
            if (cpName.Length > 0) SetHeader("counterparty", cpName);
            if (cpGstin.Length == 15) SetHeader("counterpartyGstin", cpGstin);
            if (resolvedPan.Length == 10) SetHeader("counterpartyPan", resolvedPan);
            if (cpAddress.Length > 0) _verifiedCounterpartyAddress = cpAddress;
            if (cpPincode.Length > 0) _verifiedCounterpartyPincode = cpPincode;
            if (seller is not null && buyer is not null)
            {
                var sDesc = $"{JStr(seller["name"])} / {MobileInvoicePartyIdentityResolver.NormalizeGstin(JStr(seller["gstin"]))}".Trim(' ', '/');
                var bDesc = $"{JStr(buyer["name"])} / {MobileInvoicePartyIdentityResolver.NormalizeGstin(JStr(buyer["gstin"]))}".Trim(' ', '/');
                InvoiceSourceParties = $"Supplier: {sDesc}     Buyer: {bDesc}";
            }
            if (!skipAgentPhotoRender)
                RenderAgentPhotoForCurrentPage();

            var invNo = JStr(doc["invoiceNumber"]);
            var invDateRaw = JStr(doc["invoiceDate"]);
            var parsedInvDate = ParseInvoiceDate(invDateRaw);
            var invDate = parsedInvDate?.ToString("dd-MM-yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? invDateRaw;
            var pos = JStr(doc["placeOfSupply"]);
            if (invNo.Length > 0) SetHeader("invoiceNo", invNo);
            if (invDate.Length > 0) SetHeader("invoiceDate", invDate);
            SetHeader("pos", pos);
            SetHeader("taxableTotal", JAmt(doc["taxableTotal"]));
            if (doc["discountTotal"] is not null) SetHeader("discountTotal", JAmt(doc["discountTotal"]));
            var reloadedPostTaxDisc = doc["postTaxDiscountTotal"];
            if (reloadedPostTaxDisc is null &&
                JStr(doc["discountMode"]).Equals("PostTax", StringComparison.OrdinalIgnoreCase))
            {
                reloadedPostTaxDisc = doc["invoiceDiscount"] ?? doc["discountTotal"];
            }
            var reloadedCnAmt = AmountOrZero(JStr(doc["creditNoteTotal"]));
            var reloadedPtdAmt = AmountOrZero(JStr(reloadedPostTaxDisc));
            var combinedReloadedDed = reloadedCnAmt > 0m && reloadedPtdAmt > 0m && Math.Abs(reloadedCnAmt - reloadedPtdAmt) > 0.01m
                ? reloadedCnAmt + reloadedPtdAmt
                : Math.Max(reloadedCnAmt, reloadedPtdAmt);
            SetHeader("cgstTotal", JAmt(doc["cgstTotal"]));
            SetHeader("sgstTotal", JAmt(doc["sgstTotal"]));
            SetHeader("igstTotal", JAmt(doc["igstTotal"]));
            SetHeader("cessTotal", JAmt(doc["cessTotal"]));
            if (doc["otherCharges"] is not null) SetHeader("otherCharges", JAmt(doc["otherCharges"]));
            SetHeader("creditNoteTotal", combinedReloadedDed.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            SetHeader("roundOff", JAmt(doc["roundOff"]));
            SetHeader("invoiceTotal", JAmt(doc["invoiceTotal"]));
            var qrObj = doc["qrEvidence"] as JsonObject;
            var reloadedIrn = FirstNonEmpty(JStr(doc["irn"]), JStr(qrObj?["irn"]));
            var reloadedAckNo = FirstNonEmpty(JStr(doc["ackNo"]), JStr(qrObj?["ackNo"]));
            var reloadedAckDateRaw = FirstNonEmpty(JStr(doc["ackDate"]), JStr(qrObj?["ackDate"]));
            var parsedAckDate = ParseInvoiceDate(reloadedAckDateRaw);
            var reloadedAckDate = parsedAckDate?.ToString("dd-MM-yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? reloadedAckDateRaw;
            SetHeader("irn", reloadedIrn);
            SetHeader("ackNo", reloadedAckNo);
            SetHeader("ackDate", reloadedAckDate);

            var reloadedStatus = JStr(doc["status"]);
            var hasUserApprovedProp = doc["userApproved"] is not null;
            var userApprovedFlag = bool.TryParse(doc["userApproved"]?.ToString(), out var uaFlag) && uaFlag;
            var reloadedBlockingFlags = new List<string>();
            if (doc["verification"]?["errors"] is JsonArray verr)
            {
                foreach (var eNode in verr)
                {
                    var et = eNode?.ToString().Trim() ?? string.Empty;
                    if (et.Length > 0) reloadedBlockingFlags.Add(et);
                }
            }
            if (doc["verification"]?["warnings"] is JsonArray vwarn)
            {
                foreach (var wNode in vwarn)
                {
                    var wt = wNode?.ToString().Trim() ?? string.Empty;
                    if (InvoiceOcrChildBridge.IsCriticalVerificationWarning(wt))
                        reloadedBlockingFlags.Add(wt);
                }
            }
            var isActionRequired = reloadedStatus.Equals("ActionRequired", StringComparison.OrdinalIgnoreCase);
            var explicitlyNotApproved = hasUserApprovedProp && !userApprovedFlag;
            var isVerifiedPass = (reloadedStatus.Equals("Verified", StringComparison.OrdinalIgnoreCase) || userApprovedFlag)
                && !isActionRequired && !explicitlyNotApproved;
            clearOcrFlags = isVerifiedPass && reloadedBlockingFlags.Count == 0;
            if (!clearOcrFlags && isActionRequired && reloadedBlockingFlags.Count == 0)
            {
                reloadedBlockingFlags.Add("InvoiceVision Child flagged ActionRequired — fix verification errors before confirming.");
            }
            distinctReloadedFlags = reloadedBlockingFlags.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            if (SelectedScan is not null)
            {
                try
                {
                    var existingPayload = string.IsNullOrWhiteSpace(SelectedScan.PayloadJson) ? "{}" : SelectedScan.PayloadJson;
                    if (JsonNode.Parse(existingPayload) is JsonObject payloadRoot)
                    {
                        // Preserve original pre-Child OCR baseline once so Confirm diffs capture Child UI edits!
                        if (payloadRoot["_originalOcrSnapshot"] is null)
                        {
                            var snap = new JsonObject
                            {
                                ["invoiceNumber"] = payloadRoot["invoiceNumber"]?.ToString() ?? string.Empty,
                                ["invoiceDate"] = payloadRoot["invoiceDate"]?.ToString() ?? string.Empty,
                                ["direction"] = payloadRoot["direction"]?.ToString() ?? string.Empty,
                                ["placeOfSupply"] = payloadRoot["placeOfSupply"]?.ToString() ?? string.Empty,
                                ["taxableTotal"] = payloadRoot["taxableTotal"]?.ToString() ?? "0.00",
                                ["cgstTotal"] = payloadRoot["cgstTotal"]?.ToString() ?? "0.00",
                                ["sgstTotal"] = payloadRoot["sgstTotal"]?.ToString() ?? "0.00",
                                ["igstTotal"] = payloadRoot["igstTotal"]?.ToString() ?? "0.00",
                                ["cessTotal"] = payloadRoot["cessTotal"]?.ToString() ?? "0.00",
                                ["creditNoteTotal"] = payloadRoot["creditNoteTotal"]?.ToString() ?? "0.00",
                                ["postTaxDiscountTotal"] = payloadRoot["postTaxDiscountTotal"]?.ToString() ?? "0.00",
                                ["otherCharges"] = payloadRoot["otherCharges"]?.ToString() ?? "0.00",
                                ["roundOff"] = payloadRoot["roundOff"]?.ToString() ?? "0.00",
                                ["invoiceTotal"] = payloadRoot["invoiceTotal"]?.ToString() ?? "0.00",
                                ["counterparty"] = payloadRoot["counterparty"] is JsonObject origCp ? JsonNode.Parse(origCp.ToJsonString()) : new JsonObject()
                            };
                            payloadRoot["_originalOcrSnapshot"] = snap;
                        }
                        var cpNode = payloadRoot["counterparty"] as JsonObject ?? new JsonObject();
                        if (cpName.Length > 0) cpNode["name"] = cpName;
                        if (cpGstin.Length == 15) cpNode["gstin"] = cpGstin;
                        if (resolvedPan.Length == 10) cpNode["pan"] = resolvedPan;
                        if (cpAddress.Length > 0) cpNode["address"] = cpAddress;
                        if (cpPincode.Length > 0) cpNode["pincode"] = cpPincode;
                        payloadRoot["counterparty"] = cpNode;
                        if (seller is not null) payloadRoot["seller"] = JsonNode.Parse(seller.ToJsonString());
                        if (buyer is not null) payloadRoot["buyer"] = JsonNode.Parse(buyer.ToJsonString());
                        if (InvoiceDirectionOptions.Contains(dir, StringComparer.OrdinalIgnoreCase)) payloadRoot["direction"] = dir;
                        if (invNo.Length > 0) payloadRoot["invoiceNumber"] = invNo;
                        if (invDate.Length > 0) payloadRoot["invoiceDate"] = invDate;
                        if (pos.Length > 0) payloadRoot["placeOfSupply"] = pos;
                        if (doc["irn"] is not null) payloadRoot["irn"] = JStr(doc["irn"]);
                        if (doc["ackNo"] is not null) payloadRoot["ackNo"] = JStr(doc["ackNo"]);
                        if (doc["ackDate"] is not null) payloadRoot["ackDate"] = JStr(doc["ackDate"]);
                        if (doc["taxBasis"] is not null) payloadRoot["taxBasis"] = JStr(doc["taxBasis"]);
                        if (doc["reverseCharge"] is not null) payloadRoot["reverseCharge"] = doc["reverseCharge"]!.GetValue<bool>();
                        if (doc["qrEvidence"] is JsonObject qrEvNode) payloadRoot["qrEvidence"] = JsonNode.Parse(qrEvNode.ToJsonString());
                        if (doc["verificationRoute"] is JsonObject vrNode) payloadRoot["verificationRoute"] = JsonNode.Parse(vrNode.ToJsonString());
                        if (doc["taxableTotal"] is not null) payloadRoot["taxableTotal"] = JAmt(doc["taxableTotal"]);
                        if (doc["discountTotal"] is not null) payloadRoot["discountTotal"] = JAmt(doc["discountTotal"]);
                        if (doc["invoiceDiscount"] is not null) payloadRoot["invoiceDiscount"] = JAmt(doc["invoiceDiscount"]);
                        if (doc["discountMode"] is not null) payloadRoot["discountMode"] = JStr(doc["discountMode"]);
                        if (doc["cgstTotal"] is not null) payloadRoot["cgstTotal"] = JAmt(doc["cgstTotal"]);
                        if (doc["sgstTotal"] is not null) payloadRoot["sgstTotal"] = JAmt(doc["sgstTotal"]);
                        if (doc["igstTotal"] is not null) payloadRoot["igstTotal"] = JAmt(doc["igstTotal"]);
                        if (doc["cessTotal"] is not null) payloadRoot["cessTotal"] = JAmt(doc["cessTotal"]);
                        if (doc["otherCharges"] is not null) payloadRoot["otherCharges"] = JAmt(doc["otherCharges"]);
                        if (doc["creditNoteTotal"] is not null || reloadedPostTaxDisc is not null)
                            payloadRoot["creditNoteTotal"] = combinedReloadedDed.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                        if (reloadedPostTaxDisc is not null)
                            payloadRoot["postTaxDiscountTotal"] = JAmt(reloadedPostTaxDisc);
                        if (doc["roundOff"] is not null) payloadRoot["roundOff"] = JAmt(doc["roundOff"]);
                        if (doc["invoiceTotal"] is not null) payloadRoot["invoiceTotal"] = JAmt(doc["invoiceTotal"]);
                        if (doc["rows"] is JsonArray syncRows)
                            payloadRoot["rows"] = JsonNode.Parse(syncRows.ToJsonString());
                        if (clearOcrFlags)
                        {
                            payloadRoot["ocrBlockingFlags"] = new JsonArray();
                            payloadRoot["ocrRequiresExplicitReconciliation"] = false;
                        }
                        else if (distinctReloadedFlags.Length > 0)
                        {
                            payloadRoot["ocrBlockingFlags"] = new JsonArray(distinctReloadedFlags.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                            payloadRoot["ocrRequiresExplicitReconciliation"] = true;
                        }
                        if (doc["pendingLearnedLabels"] is JsonArray pendingArr && pendingArr.Count > 0)
                            payloadRoot["pendingLearnedLabels"] = JsonNode.Parse(pendingArr.ToJsonString());
                        else
                            payloadRoot.Remove("pendingLearnedLabels");
                        SelectedScan.PayloadJson = payloadRoot.ToJsonString();
                        if (invNo.Length > 0) SelectedScan.InvoiceNumber = invNo;
                        if (invDate.Length > 0) SelectedScan.InvoiceDate = invDate;
                        if (cpName.Length > 0) SelectedScan.Counterparty = cpName;
                        if (InvoiceDirectionOptions.Contains(dir, StringComparer.OrdinalIgnoreCase)) SelectedScan.Direction = dir;
                        if (doc["invoiceTotal"] is not null) SelectedScan.InvoiceTotal = JAmt(doc["invoiceTotal"]);
                        SelectedScan.RaiseUiPropertiesChanged();
                        PayloadPreview = SelectedScan.PayloadJson;
                    }
                }
                catch { /* Keep existing payload JSON if non-JSON. */ }
            }

            if (doc["rows"] is JsonArray rowsArr)
            {
                foreach (var oldLine in Lines) oldLine.PropertyChanged -= OnMappingValueChanged;
                Lines.Clear();
                SelectedLineRow = null;
                _recognizedSlabRates.Clear();
                foreach (var rNode in rowsArr.OfType<JsonObject>())
                {
                    if (string.Equals(JStr(rNode["rowKind"]), "IgnoredSummary", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var line = new MobileInvoiceLineRow
                    {
                        Description = JStr(rNode["description"]),
                        HsnSac = JStr(rNode["hsnSac"]),
                        Quantity = JStr(rNode["quantity"]),
                        Unit = JStr(rNode["unit"]),
                        Rate = JStr(rNode["rate"]),
                        Discount = JStr(rNode["discount"]),
                        Taxable = JAmt(rNode["taxable"]),
                        GstRate = JStr(rNode["gstRate"]),
                        Cgst = JAmt(rNode["cgst"]),
                        Sgst = JAmt(rNode["sgst"]),
                        Igst = JAmt(rNode["igst"]),
                        Cess = JAmt(rNode["cess"]),
                        LineTotal = JAmt(rNode["lineTotal"])
                    };
                    if (TryAmount(line.GstRate, out var gRate) && IsSupportedGstRate(gRate))
                        _recognizedSlabRates.Add(gRate);
                    ApplyStockAliasesToLine(line);
                    line.PropertyChanged += OnMappingValueChanged;
                    Lines.Add(line);
                }
            }
        }
        finally
        {
            _reconcilingMapping = false;
        }
        var activeCp = HeaderFields.FirstOrDefault(x => x.Key.Equals("counterparty", StringComparison.OrdinalIgnoreCase))?.SelectedValue ?? string.Empty;
        var activeGstin = HeaderFields.FirstOrDefault(x => x.Key.Equals("counterpartyGstin", StringComparison.OrdinalIgnoreCase))?.SelectedValue ?? string.Empty;
        var reloadMappedHint = doc["counterparty"]?["mappedTallyLedgerName"]?.ToString().Trim() ?? string.Empty;
        var prevValidGstin = MobileInvoicePartyIdentityResolver.ValidGstin(prevGstin) ? prevGstin : string.Empty;
        var activeNormGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(activeGstin);
        var activeValidGstin = MobileInvoicePartyIdentityResolver.ValidGstin(activeNormGstin) ? activeNormGstin : string.Empty;
        var counterpartyOrDirectionChanged =
            !string.Equals(prevDir, _verifiedDirection, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(AccountingText.CleanWhitespace(prevCp), AccountingText.CleanWhitespace(activeCp), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(prevValidGstin, activeValidGstin, StringComparison.OrdinalIgnoreCase);
        var hasExplicitMappedHint = !string.IsNullOrWhiteSpace(reloadMappedHint);
        var shouldForceOverwrite = counterpartyOrDirectionChanged || hasExplicitMappedHint || !_userEditedTallyPartyLedger;
        if (counterpartyOrDirectionChanged || hasExplicitMappedHint)
            _userEditedTallyPartyLedger = false;
        RefreshTallyPartyLedgerBinding(activeCp, activeGstin, reloadMappedHint, forceOverwriteSelected: shouldForceOverwrite);
        if (clearOcrFlags && _ocrSourceFlags.Count > 0)
        {
            _ocrSourceFlags.Clear();
            OnPropertyChanged(nameof(OcrDiscrepancyVisibility));
            OnPropertyChanged(nameof(OcrDiscrepancyText));
        }
        else if (!clearOcrFlags && distinctReloadedFlags.Length > 0)
        {
            _ocrSourceFlags.Clear();
            _ocrSourceFlags.AddRange(distinctReloadedFlags);
            _reviewedOcrDiscrepancies = false;
            OnPropertyChanged(nameof(ReviewedOcrDiscrepancies));
            OnPropertyChanged(nameof(OcrDiscrepancyVisibility));
            OnPropertyChanged(nameof(OcrDiscrepancyText));
        }
        OnPropertyChanged(nameof(VerifiedDirection));
        RebuildTaxSlabs();
        RefreshAiMemoryBadge();
        UpdateQueueStateMetadata();
        UpdateValidationState();
    }

    private void LoadSelectedScan()
    {
        foreach (var oldLine in Lines) oldLine.PropertyChanged -= OnMappingValueChanged;
        SelectedLineRow = null;
        HeaderFields.Clear();
        PrimaryHeaderFields.Clear();
        AdditionalInfoFields.Clear();
        _userEditedTallyPartyLedger = false;
        CounterpartyField = null;
        TallyPartyLedgerField = null;
        CounterpartyGstinField = null;
        CounterpartyPanField = null;
        TallyPartyLedgerOptions.Clear();
        TallyPartyMatchBadgeText = string.Empty;
        OnPropertyChanged(nameof(AdditionalInfoVisibility));
        Lines.Clear(); TaxSlabs.Clear(); _recognizedSlabRates.Clear(); _authoritativeTaxSlabs.Clear(); _summaryLayoutAuthority = false; RawOcr = string.Empty; PayloadPreview = string.Empty; ScanImagePath = string.Empty; ScanImageSource = null; _currentScanPageIndex = 0;
        _ocrSourceFlags.Clear(); _reviewedOcrDiscrepancies = false; _allowDuplicateOverride = false; _liveEditedDuplicateKind = "None"; _liveEditedDuplicateDetail = string.Empty; _isOnnxReview = false;
        OnPropertyChanged(nameof(ReviewedOcrDiscrepancies));
        OnPropertyChanged(nameof(AllowDuplicateOverride));
        OnPropertyChanged(nameof(OcrDiscrepancyVisibility));
        OnPropertyChanged(nameof(OcrDiscrepancyText));
        OnPropertyChanged(nameof(DuplicateBannerVisibility));
        OnPropertyChanged(nameof(DuplicateBannerText));
        OnPropertyChanged(nameof(MultiPageHintVisibility));
        OnPropertyChanged(nameof(MultiPageHintText));
        OnPropertyChanged(nameof(SelectedScanPageCount));
        OnPropertyChanged(nameof(CurrentScanPageNumber));
        OnPropertyChanged(nameof(ScanPageIndicatorText));
        OnPropertyChanged(nameof(MultiPageViewerToolbarVisibility));
        RaiseQueueActionCanExecuteChanged();
        VerifiedDirection = string.Empty; _verifiedRecognitionMode = NormalizeRecognitionMode(SelectedScan?.RecognitionMode); OnPropertyChanged(nameof(VerifiedRecognitionMode)); OnPropertyChanged(nameof(IsAccountingInvoice)); OnPropertyChanged(nameof(IsInventoryInvoice)); OnPropertyChanged(nameof(AccountingRowsVisibility)); OnPropertyChanged(nameof(InventoryRowsVisibility)); OnPropertyChanged(nameof(PostingModePreviewText)); InvoiceSourceParties = string.Empty; AccountingReviewFocus = "Waiting for a Phone Link invoice."; AiAnalysisVisibility = Visibility.Collapsed;
        var scan = SelectedScan;
        _loadedScanId = scan?.ScanId ?? string.Empty;
        _loadedScanOcrState = scan?.DocumentOcrState ?? string.Empty;
        _loadedScanPayloadJson = scan?.PayloadJson ?? string.Empty;
        _loadedScanRawOcrLength = scan?.RawOcr?.Length ?? -1;
        if (scan is null) { DocumentOcrStatusText = "No invoice selected."; ChildStage1StatusText = "Invoice OCR Child: no scan selected."; AiMemoryBadgeText = "AI Memory: select an invoice to inspect."; OnPropertyChanged(nameof(IsScannerProcessing)); return; }
        ChildStage1StatusText = "Invoice OCR Child · " + scan.ChildStage1Status +
            (File.Exists(scan.ChildStage1Archive) ? "  |  Open in Invoice OCR Child to inspect Stage 1" : "");
        DocumentOcrStatusText = $"Document OCR: {scan.DocumentOcrState} · {scan.DocumentOcrMessage}";
        OnPropertyChanged(nameof(IsScannerProcessing));
        try
        {
            RawOcr = scan.RawOcr;
            LoadScanPageAt(0);
            PayloadPreview = scan.PayloadJson;

            // R46 R37: phone ML Kit is preview evidence only. Until the dedicated Windows invoice
            // OCR + geometry pass is Ready, do not materialize phone-derived accounting fields,
            // item rows or GST slabs into the Mapping authority. This prevents false 0%/5%/18%
            // accounting rows from appearing while Windows document OCR is unavailable.
            // R46 R39 historical proof literals (retired from visible R90 flow):
            // AAH Paddle Invoice OCR spatial document understanding is still processing
            // AAH Paddle Invoice OCR requires action
            if (scan.ImagePaths.Count > 0 && !scan.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase))
            {
                MappingValidationText = scan.DocumentOcrState.Equals("Processing", StringComparison.OrdinalIgnoreCase)
                    ? "Needs Review · independent ONNX invoice OCR is still processing. Phone ML Kit is visible only in Raw OCR preview."
                    : "Needs Review · independent ONNX invoice OCR requires action. Phone ML Kit is visible only in Raw OCR preview and is not accounting authority.";
                ConfirmAndNextCommand.RaiseCanExecuteChanged();
                return;
            }

            var candidates = LoadCandidates(scan.CandidatesJson);
            var root = JsonNode.Parse(scan.PayloadJson)?.AsObject(); if (root is null) return;
            var sourceDirection = (root["direction"]?.ToString() ?? scan.Direction).Trim();
            var sourceIdentity = MobileInvoicePartyIdentityResolver.Select(root,
                _clientContext.CurrentClient?.Gstin, sourceDirection);
            VerifiedDirection = sourceIdentity.Direction;
            var engineId = root["ocrEngine"]?.ToString();
            _isOnnxReview = engineId == "AAH-RAPIDOCR-ONNX-R90";
            if ((_isOnnxReview || engineId == "AAH-INVOICEVISION-V2") && root["ocrBlockingFlags"] is JsonArray reviewFlags)
            {
                foreach (var flag in reviewFlags)
                {
                    var value = flag?.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(value)) _ocrSourceFlags.Add(value);
                }
                OnPropertyChanged(nameof(OcrDiscrepancyVisibility));
                OnPropertyChanged(nameof(OcrDiscrepancyText));
            }

            string Role(string role)
            {
                if (root[role] is not JsonObject party) return "not identified";
                var sourceName = party["name"]?.ToString().Trim() ?? string.Empty;
                var gstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(party["gstin"]?.ToString());
                var active = _clientContext.CurrentClient;
                // The exact registered tax identity may provide the canonical AAH client
                // display spelling, without rewriting the photographed source evidence.
                var displayedName = active is not null &&
                    MobileInvoicePartyIdentityResolver.ValidGstin(gstin) &&
                    gstin == MobileInvoicePartyIdentityResolver.NormalizeGstin(active.Gstin)
                        ? active.ClientName : sourceName;
                return displayedName + " / " + gstin;
            }
            InvoiceSourceParties = "Supplier: " + Role("seller") + "     Buyer: " + Role("buyer");

            _summaryLayoutAuthority = bool.TryParse(root["summaryLayoutAuthority"]?.ToString(), out var layoutAuthority) && layoutAuthority;
            if (root["gstSlabs"] is JsonArray authoritativeSlabs)
            {
                foreach (var slabNode in authoritativeSlabs.OfType<JsonObject>())
                {
                    if (!TryAmount(MobileInvoiceGstRateTranslator.Translate(Text(slabNode, "gstRate")), out var rate) || rate < 0m || !IsSupportedGstRate(rate)) continue;
                    var slabTaxable = AmountOrZero(Text(slabNode, "taxable"));
                    var slabCgst = AmountOrZero(Text(slabNode, "cgst"));
                    var slabSgst = AmountOrZero(Text(slabNode, "sgst"));
                    var slabIgst = AmountOrZero(Text(slabNode, "igst"));
                    if (slabIgst <= 0m && (slabCgst > 0m || slabSgst > 0m) && Math.Abs(slabCgst - slabSgst) > 0.005m)
                    {
                        var expectedHalf = slabTaxable > 0m
                            ? Math.Round(slabTaxable * rate / 200m, 2, MidpointRounding.AwayFromZero)
                            : Math.Round((slabCgst + slabSgst) / 2m, 2, MidpointRounding.AwayFromZero);
                        slabCgst = expectedHalf;
                        slabSgst = expectedHalf;
                    }
                    var row = new MobileInvoiceTaxSlabRow(
                        rate,
                        slabTaxable,
                        slabCgst,
                        slabSgst,
                        slabIgst,
                        "AAH invoice geometry + GST summary authority");
                    _authoritativeTaxSlabs[rate] = row;
                    _recognizedSlabRates.Add(rate);
                }
            }
            // R92: the recognized opposite invoice party is the ONE counterparty authority.
            // Do not show stale buyer/phone OCR alternatives in Purchase party dropdown.
            AddHeader("counterparty", "Counterparty", sourceIdentity.CounterpartyName,
                new Dictionary<string, IReadOnlyList<MobileInvoiceCandidate>>(StringComparer.OrdinalIgnoreCase));
            AddHeader("tallyPartyName", "Tally Name", string.Empty,
                new Dictionary<string, IReadOnlyList<MobileInvoiceCandidate>>(StringComparer.OrdinalIgnoreCase));
            AddHeader("counterpartyPan", "Counterparty PAN", sourceIdentity.CounterpartyPan,
                new Dictionary<string, IReadOnlyList<MobileInvoiceCandidate>>(StringComparer.OrdinalIgnoreCase));
            AddHeader("counterpartyGstin", "Counterparty GSTIN", sourceIdentity.CounterpartyGstin,
                new Dictionary<string, IReadOnlyList<MobileInvoiceCandidate>>(StringComparer.OrdinalIgnoreCase));
            var initialCpAddress = root["counterparty"]?["address"]?.ToString()?.Trim()
                ?? (VerifiedDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase)
                    ? root["buyer"]?["address"]?.ToString()?.Trim()
                    : root["seller"]?["address"]?.ToString()?.Trim())
                ?? string.Empty;
            _verifiedCounterpartyAddress = initialCpAddress ?? string.Empty;
            _verifiedCounterpartyPincode = FirstNonEmpty(
                root["counterparty"]?["pincode"]?.ToString(),
                (VerifiedDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase)
                    ? root["buyer"]?["pincode"]?.ToString()
                    : root["seller"]?["pincode"]?.ToString())) ?? string.Empty;
            // Counterparty Address is routed silently straight to Master Creation without cluttering Mobile Link review.
            SyncCounterpartyFromVerifiedIdentity();
            AddHeader("invoiceNo", "Invoice / Document Number", root["invoiceNumber"]?.ToString() ?? string.Empty, candidates);
            AddHeader("invoiceDate", "Invoice / Document Date", root["invoiceDate"]?.ToString() ?? string.Empty, candidates);
            AddHeader("pos", "Place of Supply", root["placeOfSupply"]?.ToString() ?? string.Empty, candidates);
            AddHeader("taxableTotal", "Taxable Total", root["taxableTotal"]?.ToString() ?? string.Empty, candidates);
            AddHeader("discountTotal", "Pre-Tax Discount (review)", root["discountTotal"]?.ToString() ?? string.Empty, candidates);
            AddHeader("cgstTotal", "CGST Total", root["cgstTotal"]?.ToString() ?? string.Empty, candidates);
            AddHeader("sgstTotal", "SGST / UTGST Total", root["sgstTotal"]?.ToString() ?? string.Empty, candidates);
            AddHeader("igstTotal", "IGST Total", root["igstTotal"]?.ToString() ?? string.Empty, candidates);
            AddHeader("cessTotal", "Cess Total", root["cessTotal"]?.ToString() ?? string.Empty, candidates);
            AddHeader("otherCharges", "Other Charges", root["otherCharges"]?.ToString() ?? string.Empty, candidates);
            var initialCnVal = AmountOrZero(root["creditNoteTotal"]?.ToString() ?? string.Empty);
            var initialPtdVal = AmountOrZero(root["postTaxDiscountTotal"]?.ToString() ?? string.Empty);
            var combinedInitialDed = initialCnVal > 0m && initialPtdVal > 0m && Math.Abs(initialCnVal - initialPtdVal) > 0.01m
                ? initialCnVal + initialPtdVal
                : Math.Max(initialCnVal, initialPtdVal);
            var initialDedText = combinedInitialDed > 0m
                ? combinedInitialDed.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                : (root["creditNoteTotal"]?.ToString() ?? string.Empty);
            AddHeader("creditNoteTotal", "Credit Note / Deduction", initialDedText, candidates);
            AddHeader("roundOff", "Round Off", root["roundOff"]?.ToString() ?? string.Empty, candidates);
            AddHeader("invoiceTotal", "Invoice Total", root["invoiceTotal"]?.ToString() ?? string.Empty, candidates);
            var qrObj = root["qrEvidence"] as JsonObject;
            var initialIrn = FirstNonEmpty(root["irn"]?.ToString(), qrObj?["irn"]?.ToString());
            var initialAckNo = FirstNonEmpty(root["ackNo"]?.ToString(), qrObj?["ackNo"]?.ToString());
            var initialAckDateRaw = FirstNonEmpty(root["ackDate"]?.ToString(), qrObj?["ackDate"]?.ToString());
            var parsedInitialAckDate = ParseInvoiceDate(initialAckDateRaw);
            var initialAckDate = parsedInitialAckDate?.ToString("dd-MM-yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? initialAckDateRaw;
            AddHeader("irn", "e-Invoice IRN", initialIrn, candidates);
            AddHeader("ackNo", "e-Invoice Ack No.", initialAckNo, candidates);
            AddHeader("ackDate", "e-Invoice Ack Date", initialAckDate, candidates);
            OnPropertyChanged(nameof(CounterpartyRowVisibility));
            OnPropertyChanged(nameof(AdditionalInfoVisibility));
            OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
            if (root["rows"] is JsonArray rows)
            {
                foreach (var node in rows.OfType<JsonObject>())
                {
                    var row = new MobileInvoiceLineRow
                    {
                        Description = Text(node,"description"), HsnSac = Text(node,"hsnSac"), Quantity = Text(node,"quantity"), Unit = Text(node,"unit"),
                        Rate = Text(node,"rate"), Discount = Text(node,"discount"), Taxable = Text(node,"taxable"), GstRate = Text(node,"gstRate"),
                        Cgst = Text(node,"cgst"), Sgst = Text(node,"sgst"), Igst = Text(node,"igst"), Cess = Text(node,"cess"), LineTotal = Text(node,"lineTotal"),
                        StockItem = Text(node,"stockItem"), Ledger = Text(node,"ledger")
                    };
                    ApplyStockAliasesToLine(row);
                    row.PropertyChanged += OnMappingValueChanged;
                    Lines.Add(row);
                }
            }
            if (root["gstSlabRates"] is JsonArray slabRates)
            {
                foreach (var slab in slabRates)
                    if (TryAmount(MobileInvoiceGstRateTranslator.Translate(slab?.ToString()), out var rate) && IsSupportedGstRate(rate)) _recognizedSlabRates.Add(rate);
            }
            foreach (var line in Lines)
                if (TryAmount(line.GstRate, out var rate) && IsSupportedGstRate(rate)) _recognizedSlabRates.Add(rate);
            ReconcileTaxEvidenceFromLines(isInitialLoad: true);
            RebuildTaxSlabs();
            RefreshAiMemoryBadge();
            RefreshLiveEditedDuplicateCheck();
            var completeRows = Lines.Count(x => x.Description.Length > 0 && AmountOrZero(x.Taxable) > 0m);
            AccountingReviewFocus = $"Accounting fields: invoice number/date, supplier and buyer, {completeRows}/{Lines.Count} taxable item rows, HSN, quantities, rates, GST slabs and payable. QR, stamps and footer terms are non-posting evidence.";
            UpdateValidationState();

            if (!string.IsNullOrWhiteSpace(scan.EvidenceFolder))
            {
                var handoffResultPath = Path.Combine(scan.EvidenceFolder, "ChildHandoff", "result.json");
                var handoffFlagPath = Path.Combine(scan.EvidenceFolder, "ChildHandoff", "handoff_updated.flag");
                if (File.Exists(handoffResultPath))
                {
                    try
                    {
                        var handoffRaw = File.ReadAllText(handoffResultPath, System.Text.Encoding.UTF8);
                        var isUserSaved = File.Exists(handoffFlagPath);
                        if (!isUserSaved && !string.IsNullOrWhiteSpace(handoffRaw) &&
                            JsonNode.Parse(handoffRaw) is JsonObject hr &&
                            bool.TryParse(hr["userApproved"]?.ToString(), out var hrApproved) && hrApproved &&
                            !(hr["verification"]?["errors"] is JsonArray hrErr && hrErr.Count > 0))
                        {
                            isUserSaved = true;
                        }
                        if (isUserSaved && !string.IsNullOrWhiteSpace(handoffRaw))
                            ApplyVerifiedInvoiceVisionJson(handoffRaw, skipAgentPhotoRender: true);
                    }
                    catch { /* Ignore transient or malformed handoff JSON on initial scan load. */ }
                }
            }
        }
        catch (Exception exception) { StatusText = "Could not open the selected scan: " + exception.Message; MappingValidationText = "Mapping could not be validated."; }
    }

    private void SyncCounterpartyFromVerifiedIdentity()
    {
        var scan = SelectedScan;
        if (scan is null || HeaderFields.Count == 0 ||
            !InvoiceDirectionOptions.Contains(VerifiedDirection, StringComparer.OrdinalIgnoreCase)) return;
        try
        {
            var root = JsonNode.Parse(scan.PayloadJson)?.AsObject();
            if (root is null) return;
            var identity = MobileInvoicePartyIdentityResolver.Select(root, _clientContext.CurrentClient?.Gstin,
                VerifiedDirection);
            var partyName = identity.CounterpartyName;
            var ocrMappedHint = root["counterparty"]?["mappedTallyLedgerName"]?.ToString().Trim() ?? string.Empty;

            var cpNode = VerifiedDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase)
                ? root["buyer"] as JsonObject
                : root["seller"] as JsonObject;
            var fallbackCp = root["counterparty"] as JsonObject;
            var resolvedAddress = FirstNonEmpty(cpNode?["address"]?.ToString(), fallbackCp?["address"]?.ToString());
            var resolvedPincode = FirstNonEmpty(cpNode?["pincode"]?.ToString(), fallbackCp?["pincode"]?.ToString());
            var rawPan = FirstNonEmpty(cpNode?["pan"]?.ToString(), fallbackCp?["pan"]?.ToString()).ToUpperInvariant();
            var resolvedPan = rawPan.Length == 10 ? rawPan : identity.CounterpartyPan;
            void Set(string key, string value)
            {
                var row = HeaderFields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (row is null) return;
                row.AddCandidate(value, "Verified invoice party", "Source tax identity", 100);
                if (!string.Equals(row.SelectedValue, value, StringComparison.Ordinal)) row.SelectedValue = value;
            }
            _reconcilingMapping = true;
            try
            {
                var cpRow = HeaderFields.FirstOrDefault(x => x.Key.Equals("counterparty", StringComparison.OrdinalIgnoreCase));
                if (cpRow is not null)
                {
                    cpRow.AddCandidate(partyName, "Verified invoice party", "Source tax identity", 100);
                    if (!string.Equals(cpRow.SelectedValue, partyName, StringComparison.Ordinal))
                        cpRow.SelectedValue = partyName;
                }
                Set("counterpartyGstin", identity.CounterpartyGstin);
                Set("counterpartyPan", resolvedPan);
                if (!string.IsNullOrWhiteSpace(resolvedAddress))
                    _verifiedCounterpartyAddress = resolvedAddress ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(resolvedPincode))
                    _verifiedCounterpartyPincode = resolvedPincode ?? string.Empty;
            }
            finally { _reconcilingMapping = false; }

            RefreshTallyPartyLedgerBinding(partyName, identity.CounterpartyGstin, ocrMappedHint, forceOverwriteSelected: !_userEditedTallyPartyLedger);
            OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
        }
        catch (JsonException) { /* invalid source remains blocked by review validation */ }
        catch (InvalidOperationException) { /* data unavailable: do not guess a master */ }
    }

    private void RefreshTallyPartyLedgerBinding(
        string? invoicePartyName,
        string? gstin,
        string? ocrMappedHint,
        bool forceOverwriteSelected)
    {
        var partyName = AccountingText.CleanWhitespace(invoicePartyName);
        var module = VerifiedDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;
        var client = _clientContext.CurrentClient;
        var memoryMappedName = client is not null
            ? MobileSupplierMemoryStore.LookupMappedName(client.Id, client.FinancialYear, module, partyName, gstin)
            : string.Empty;

        PartyLedgerMatchResult? partyMatch = null;
        IReadOnlyList<PartyLedgerCandidate> partyCandidates = [];
        try
        {
            if (client is not null && client.Id > 0 && !string.IsNullOrWhiteSpace(client.FinancialYear))
            {
                var (rules, cachedCandidates) = GetCachedPartyLedgerContext(client.Id, client.FinancialYear, module);
                partyCandidates = cachedCandidates;
                partyMatch = PartyLedgerMatcher.Match(partyName, gstin, rules, partyCandidates);
            }
        }
        catch { /* Best-effort party mapping lookup must never block verified invoice identity. */ }

        var autoTallyName = string.Empty;
        var badge = partyCandidates.Any(c => c.IsLiveTally)
            ? "Tally: New Ledger (or pick)"
            : "Tally: No synced ledgers";
        var tooltip = "Search and select the Live Tally or AAH party ledger. Leave blank to book under Counterparty.";

        if (partyMatch is { Kind: PartyLedgerMatchKind.SavedRule or PartyLedgerMatchKind.ExactGstin or PartyLedgerMatchKind.ExactTallyName } &&
            !string.IsNullOrWhiteSpace(partyMatch.TargetLedgerName))
        {
            autoTallyName = partyMatch.TargetLedgerName.Trim();
            badge = partyMatch.Kind switch
            {
                PartyLedgerMatchKind.SavedRule => "Tally: Saved Rule",
                PartyLedgerMatchKind.ExactGstin => "Tally: GSTIN Match",
                PartyLedgerMatchKind.ExactTallyName => "Tally: Exact Live",
                _ => "Tally: Matched"
            };
            tooltip = $"Auto-matched to Tally ledger '{autoTallyName}' ({partyMatch.Kind}).";
        }
        else if (partyMatch is { Kind: PartyLedgerMatchKind.NormalizedBusinessName, MatchedCandidate.IsLiveTally: true } &&
                 !string.IsNullOrWhiteSpace(partyMatch.TargetLedgerName))
        {
            autoTallyName = partyMatch.TargetLedgerName.Trim();
            badge = "Tally: Name Match";
            tooltip = $"Auto-matched by business name to Live Tally ledger '{autoTallyName}'.";
        }
        else if (!string.IsNullOrWhiteSpace(memoryMappedName))
        {
            autoTallyName = memoryMappedName.Trim();
            badge = "Tally: Saved Alias";
            tooltip = $"Matched from InvoiceVision / Mobile Link alias memory -> '{autoTallyName}'.";
        }
        else if (!string.IsNullOrWhiteSpace(ocrMappedHint))
        {
            var hintClean = ocrMappedHint.Trim();
            autoTallyName = hintClean;
            badge = "Tally: InvoiceVision";
            tooltip = $"Suggested from InvoiceVision verified payload -> '{autoTallyName}'.";
        }
        else if (partyMatch is { Kind: PartyLedgerMatchKind.FuzzySuggestion } &&
                 !string.IsNullOrWhiteSpace(partyMatch.TargetLedgerName))
        {
            badge = $"Suggest: {partyMatch.TargetLedgerName.Trim()}";
            tooltip = $"Possible Tally match '{partyMatch.TargetLedgerName.Trim()}' ({(int)Math.Round(partyMatch.Score * 100)}%). Pick from dropdown if it's the same party.";
        }

        var orderedOptions = partyCandidates
            .Select(c => (
                Candidate: c,
                IsMatched: !string.IsNullOrWhiteSpace(partyMatch?.TargetLedgerName) &&
                           TallyMasterIdentity.Key(c.Name).Equals(TallyMasterIdentity.Key(partyMatch.TargetLedgerName), StringComparison.OrdinalIgnoreCase),
                Score: PartyLedgerMatcher.Match(partyName, gstin, [], [c]).Score))
            .OrderByDescending(x => x.IsMatched)
            .ThenByDescending(x => x.Candidate.IsLiveTally)
            .ThenByDescending(x => x.Score >= 0.60 ? x.Score : 0.0)
            .ThenBy(x => x.Candidate.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => new GstLedgerOptionItem
            {
                Name = x.Candidate.Name,
                ParentGroup = string.IsNullOrWhiteSpace(x.Candidate.Gstin)
                    ? x.Candidate.ParentGroup
                    : $"{x.Candidate.ParentGroup} · {x.Candidate.Gstin}",
                TallyMasterId = x.Candidate.TallyMasterId,
                IsLiveTally = x.Candidate.IsLiveTally,
                IsAahDefault = !x.Candidate.IsLiveTally,
                SourceLabel = x.Candidate.SourceBadge
            })
            .ToArray();

        if (forceOverwriteSelected && TallyPartyLedgerField is not null)
        {
            var wasReconciling = _reconcilingMapping;
            _reconcilingMapping = true;
            try
            {
                TallyPartyLedgerField.SelectedValue = autoTallyName;
                if (autoTallyName.Length > 0)
                    TallyPartyLedgerField.AddCandidate(autoTallyName, badge, "Party Ledger Mapping", 100);
            }
            finally
            {
                _reconcilingMapping = wasReconciling;
            }
        }

        // Update SourceItems AFTER TallyPartyLedgerField.SelectedValue so SearchableComboBox syncs to the new selection.
        TallyPartyLedgerOptions.ReplaceWith(orderedOptions);
        UpdateTallyPartyBadgeForCurrentValue(TallyPartyLedgerField?.SelectedValue ?? string.Empty, badge, tooltip);
        OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
    }

    private void UpdateTallyPartyBadgeForCurrentValue(
        string? typedLedger,
        string? fallbackBadge = null,
        string? fallbackTooltip = null)
    {
        var value = (typedLedger ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            TallyPartyMatchBadgeText = !string.IsNullOrWhiteSpace(fallbackBadge)
                ? fallbackBadge
                : "Tally: Uses Counterparty";
            TallyPartyMatchTooltip = !string.IsNullOrWhiteSpace(fallbackTooltip)
                ? fallbackTooltip
                : "Leave blank to book under the Counterparty name, or pick an existing Tally ledger.";
            return;
        }

        var matched = TallyPartyLedgerOptions.FirstOrDefault(o =>
            TallyMasterIdentity.Key(o.Name).Equals(TallyMasterIdentity.Key(value), StringComparison.OrdinalIgnoreCase));
        if (matched is not null)
        {
            TallyPartyMatchBadgeText = !string.IsNullOrWhiteSpace(fallbackBadge) && fallbackBadge.StartsWith("Tally:", StringComparison.Ordinal)
                ? fallbackBadge
                : (matched.IsLiveTally ? "Tally: Live Ledger" : "Tally: Local Ledger");
            TallyPartyMatchTooltip = !string.IsNullOrWhiteSpace(fallbackTooltip)
                ? fallbackTooltip
                : $"Selected {matched.SourceBadge} ledger '{matched.Name}'. Confirming saves this mapping for future imports.";
        }
        else
        {
            TallyPartyMatchBadgeText = "Tally: Custom / New";
            TallyPartyMatchTooltip = $"Books under '{value}' and learns this mapping for future imports.";
        }
    }

    private static string Text(JsonObject node, string key) => node[key]?.ToString() ?? string.Empty;

    private void AddHeader(string key, string label, string value, IReadOnlyDictionary<string, IReadOnlyList<MobileInvoiceCandidate>> candidates)
    {
        var row = new MobileInvoiceFieldRow(key, label, value);
        if (candidates.TryGetValue(key, out var found))
        {
            foreach (var candidate in found)
            {
                row.AddCandidate(candidate.Value, candidate.Label, candidate.Source, candidate.Confidence);
            }
        }
        row.AddCandidate(value, "Recognized value", "Current recognition", 100);
        row.PropertyChanged += OnMappingValueChanged;
        HeaderFields.Add(row);
        if (key.Equals("counterparty", StringComparison.OrdinalIgnoreCase))
            CounterpartyField = row;
        else if (key.Equals("tallyPartyName", StringComparison.OrdinalIgnoreCase))
            TallyPartyLedgerField = row;
        else if (key.Equals("counterpartyGstin", StringComparison.OrdinalIgnoreCase))
            CounterpartyGstinField = row;
        else if (key.Equals("counterpartyPan", StringComparison.OrdinalIgnoreCase))
            CounterpartyPanField = row;
        else if (AdditionalInfoKeys.Contains(key))
            AdditionalInfoFields.Add(row);
        else
            PrimaryHeaderFields.Add(row);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<MobileInvoiceCandidate>> LoadCandidates(string candidatesJson)
    {
        var result = new Dictionary<string, IReadOnlyList<MobileInvoiceCandidate>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (string.IsNullOrWhiteSpace(candidatesJson)) return result;
            using var doc = JsonDocument.Parse(candidatesJson);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Array) continue;
                var list = new List<MobileInvoiceCandidate>();
                foreach (var item in property.Value.EnumerateArray())
                    list.Add(new MobileInvoiceCandidate(item.TryGetProperty("label", out var l) ? l.GetString() ?? string.Empty : string.Empty,
                        item.TryGetProperty("value", out var v) ? v.GetString() ?? string.Empty : string.Empty,
                        item.TryGetProperty("source", out var s) ? s.GetString() ?? string.Empty : string.Empty,
                        item.TryGetProperty("confidence", out var c) && c.TryGetInt32(out var ci) ? ci : 0));
                result[property.Name] = list;
            }
        }
        catch { }
        return result;
    }

    private string _partyCacheKey = string.Empty;
    private DateTime _partyCacheUtc = DateTime.MinValue;
    private IReadOnlyList<PartyLedgerMappingRule> _cachedPartyRules = [];
    private IReadOnlyList<PartyLedgerCandidate> _cachedPartyCandidates = [];

    private (IReadOnlyList<PartyLedgerMappingRule> Rules, IReadOnlyList<PartyLedgerCandidate> Candidates) GetCachedPartyLedgerContext(
        long clientId,
        string financialYear,
        string module)
    {
        var key = $"{clientId}|{financialYear.Trim()}|{module}";
        var now = DateTime.UtcNow;
        if (string.Equals(_partyCacheKey, key, StringComparison.OrdinalIgnoreCase) &&
            (now - _partyCacheUtc).TotalSeconds < 15)
        {
            return (_cachedPartyRules, _cachedPartyCandidates);
        }
        var rules = new SqlitePartyLedgerMappingRepository().GetRules(clientId, financialYear, module);
        var masters = new SqliteMasterRepository().Get(clientId, financialYear, includeArchived: false);
        var candidates = PartyLedgerMatcher.FilterPartyCandidates(module, masters);
        _partyCacheKey = key;
        _partyCacheUtc = now;
        _cachedPartyRules = rules;
        _cachedPartyCandidates = candidates;
        return (rules, candidates);
    }

    private int _preferredQueueIndex = -1;
    private string _preferredNextVisibleScanId = string.Empty;

    private void CompleteCurrent(bool confirmed, bool allowNoteAdjustmentPosting = false, bool fromQuickCard = false)
    {
        var client = _clientContext.CurrentClient; var scan = SelectedScan; if (client is null || scan is null || _server is null) return;
        try
        {
            if (confirmed)
            {
                ReconcileTaxEvidenceFromLines(isInitialLoad: true);
                RebuildTaxSlabs();
                var validation = ValidateCurrentMapping(allowNoteAdjustmentPosting);
                if (validation.Count > 0)
                {
                    var reason = string.Join(" · ", validation.Take(8));
                    StatusText = "Cannot confirm this invoice yet: " + reason;
                    ActionNotice?.Invoke("Cannot Confirm Yet", reason);
                    return;
                }
            }
            var visibleBeforeComplete = GetSortedVisibleQueue();
            var visibleIdx = visibleBeforeComplete.IndexOf(scan);
            if (visibleIdx >= 0 && visibleBeforeComplete.Count > 1)
            {
                var nextVisible = visibleIdx + 1 < visibleBeforeComplete.Count
                    ? visibleBeforeComplete[visibleIdx + 1]
                    : visibleBeforeComplete[visibleIdx - 1];
                _preferredNextVisibleScanId = nextVisible.ScanId;
            }
            else
            {
                _preferredNextVisibleScanId = string.Empty;
            }
            _preferredQueueIndex = Queue.IndexOf(scan);
            var confirmedLabel = !string.IsNullOrWhiteSpace(scan.Counterparty) || !string.IsNullOrWhiteSpace(scan.InvoiceNumber)
                ? string.Join(" · ", new[] { scan.InvoiceNumber, scan.Counterparty, scan.InvoiceTotal }.Where(s => !string.IsNullOrWhiteSpace(s)))
                : scan.ScanId;
            var mapped = confirmed ? BuildMappedResult(scan, allowNoteAdjustmentPosting) : null;
            EnsureBatchScopeInitialized(client.Id, client.FinancialYear);
            _server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scan.ScanId, confirmed, mapped);
            if (confirmed)
            {
                _server.SaveMobileInvoiceLearning(client.Id, client.FinancialYear, BuildLearningJson());
                BatchCompletedCount++;
                RecordBatchHistory(scan, "Confirmed", canRestore: false);
            }
            else
            {
                BatchRejectedCount++;
                RecordBatchHistory(scan, "Rejected", canRestore: true);
            }
            var stayingInGrid = fromQuickCard || (IsGridViewMode && !AutoNextInGridMode);
            StatusText = confirmed
                ? (stayingInGrid ? $"Confirmed: {confirmedLabel} · handed directly to Sales/Purchase." : "Invoice verified and handed directly to Sales/Purchase · opening next queued scan.")
                : (stayingInGrid ? $"Rejected: {confirmedLabel} · removed from queue." : "Invoice rejected · opening next queued scan.");
            Refresh();
            if (!fromQuickCard && IsGridViewMode && IsGridVerificationOpen)
            {
                if (!AutoNextInGridMode || Queue.Count == 0 || SelectedScan is null)
                    IsGridVerificationOpen = false;
            }
            if (!fromQuickCard && IsGridQuickPeekOpen)
            {
                if (!AutoNextInGridMode || Queue.Count == 0 || SelectedScan is null)
                    IsGridQuickPeekOpen = false;
            }
            var nextLabel = (!fromQuickCard && AutoNextInGridMode && SelectedScan is { } next)
                ? (!string.IsNullOrWhiteSpace(next.Counterparty) || !string.IsNullOrWhiteSpace(next.InvoiceNumber)
                    ? string.Join(" · ", new[] { next.InvoiceNumber, next.Counterparty, next.InvoiceTotal }.Where(s => !string.IsNullOrWhiteSpace(s)))
                    : next.ScanId)
                : string.Empty;
            if (confirmed)
                InvoiceConfirmed?.Invoke(confirmedLabel, nextLabel);
            else
                InvoiceRejected?.Invoke(confirmedLabel, nextLabel);
        }
        catch (Exception exception)
        {
            StatusText = "Could not complete mobile invoice review: " + exception.Message;
            ActionNotice?.Invoke("Review Error", exception.Message);
        }
    }

    private List<string> ValidateCurrentMapping(bool allowNoteAdjustmentPosting = false)
    {
        var issues = new List<string>();
        if (SelectedScan is { IsDuplicate: true } dupScan && !AllowDuplicateOverride)
            issues.Add($"Duplicate detected ({dupScan.DuplicateDetail}) — remove duplicate or confirm override");
        else if (HasLiveEditedDuplicate && !AllowDuplicateOverride)
            issues.Add($"Duplicate detected ({_liveEditedDuplicateDetail}) — remove duplicate or confirm override");
        if (SelectedScan is { } scan && scan.ImagePaths.Count > 0 && !scan.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(scan.DocumentOcrState.Equals("Processing", StringComparison.OrdinalIgnoreCase)
                ? "Independent ONNX invoice OCR is still processing"
                : "Independent ONNX invoice OCR requires action: " + scan.DocumentOcrMessage);
        }
        string Header(string key) => HeaderFields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.SelectedValue.Trim() ?? string.Empty;
        // R90: OCR/geometry Ready does not mean source amount identity is reconciled.
        // A discrepancy cannot silently pass the earlier 0.25 tolerance. Only explicit
        // review together with a manually corrected exact sum can release it.
        if (_ocrSourceFlags.Count > 0 && !ReviewedOcrDiscrepancies)
            issues.Add("OCR source discrepancies require original-image review and explicit acknowledgement");
        if (_ocrSourceFlags.Count > 0 && VerifiedDirection.Length == 0)
            issues.Add("R89 seller/buyer identity and direction are unresolved");
        // Unlike R75, only the current authenticated Client/FY Phone Link queue can
        // supply a verified invoice. The reviewed direction determines which existing
        // Purchase/Sales repository receives the confirmed record.
        if (!InvoiceDirectionOptions.Contains(VerifiedDirection, StringComparer.OrdinalIgnoreCase))
            issues.Add("Select Purchase or Sales direction before confirmation");
        if (SelectedScan is { } selectedScan)
        {
            try
            {
                var source = JsonNode.Parse(selectedScan.PayloadJson)?.AsObject();
                var activeGstins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var primaryG = NormalizeGstin(_clientContext.CurrentClient?.Gstin ?? string.Empty);
                if (primaryG.Length == 15) activeGstins.Add(primaryG);
                if (_clientContext.CurrentClient?.AdditionalGstins is not null)
                {
                    foreach (var ag in _clientContext.CurrentClient.AdditionalGstins)
                    {
                        var ng = NormalizeGstin(ag ?? string.Empty);
                        if (ng.Length == 15) activeGstins.Add(ng);
                    }
                }
                if (source is not null && activeGstins.Count > 0)
                {
                    var sellerGstin = NormalizeGstin(source["seller"]?["gstin"]?.ToString() ?? string.Empty);
                    var buyerGstin = NormalizeGstin(source["buyer"]?["gstin"]?.ToString() ?? string.Empty);
                    if (sellerGstin.Length == 15 && buyerGstin.Length == 15)
                    {
                        var expected = VerifiedDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? sellerGstin : buyerGstin;
                        if (!activeGstins.Contains(expected))
                            issues.Add("Phone Link seller/buyer GSTIN disagrees with selected Client and Purchase/Sales direction; review document identity");
                        var opposite = VerifiedDirection.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ? sellerGstin : buyerGstin;
                        var entered = NormalizeGstin(HeaderFields.FirstOrDefault(x => x.Key == "counterpartyGstin")?.SelectedValue ?? string.Empty);
                        if (activeGstins.Contains(entered))
                            issues.Add("Counterparty GSTIN cannot be the active Client's own GSTIN");
                        else if (MobileInvoicePartyIdentityResolver.ValidGstin(opposite) && !MobileInvoicePartyIdentityResolver.ValidGstin(entered))
                            issues.Add("Counterparty GSTIN must be a valid 15-character GSTIN");
                    }
                }
            }
            catch (JsonException) { issues.Add("Phone Link invoice identity payload cannot be validated"); }
        }
        var documentType = SelectedScan is null ? "Tax Invoice" : ReadDocumentType(SelectedScan.PayloadJson);
        var billOfSupply = documentType.Equals("Bill of Supply", StringComparison.OrdinalIgnoreCase);
        var referenceDocument = documentType.Equals("Purchase Order", StringComparison.OrdinalIgnoreCase)
            || documentType.Equals("Proforma Invoice", StringComparison.OrdinalIgnoreCase)
            || documentType.Equals("Delivery Challan", StringComparison.OrdinalIgnoreCase)
            || documentType.Equals("Receipt Voucher", StringComparison.OrdinalIgnoreCase)
            || documentType.Equals("Refund Voucher", StringComparison.OrdinalIgnoreCase)
            || documentType.Equals("Payment Voucher", StringComparison.OrdinalIgnoreCase);
        var noteDocument = documentType.Equals("Credit Note", StringComparison.OrdinalIgnoreCase) || documentType.Equals("Debit Note", StringComparison.OrdinalIgnoreCase);
        if (referenceDocument) issues.Add($"{documentType} is a reference/non-invoice document and cannot be posted through normal Sales/Purchase Confirm Mapping");
        if (noteDocument && !allowNoteAdjustmentPosting) issues.Add($"{documentType} requires the dedicated note-adjustment posting workflow and cannot be posted as a normal invoice");
        void RequiredHeader(string key, string name) { if (Header(key).Length == 0) issues.Add(name + " is required"); }
        RequiredHeader("counterparty", "Counterparty");
        RequiredHeader("invoiceNo", "Invoice / Document Number");
        RequiredHeader("invoiceDate", "Invoice / Document Date");
        var parsedHdrDate = ParseInvoiceDate(Header("invoiceDate"));
        if (parsedHdrDate.HasValue && (parsedHdrDate.Value.Year < 2017 || parsedHdrDate.Value.Year > 2035))
            issues.Add($"Invoice Date ({parsedHdrDate.Value:yyyy-MM-dd}) is outside valid GST years (2017-2035)");
        else if (parsedHdrDate.HasValue && !string.IsNullOrWhiteSpace(_clientContext.CurrentClient?.FinancialYear))
        {
            var fyM = System.Text.RegularExpressions.Regex.Match(_clientContext.CurrentClient.FinancialYear, @"(20\d{2})\s*[-/]\s*(\d{2,4})");
            if (fyM.Success && int.TryParse(fyM.Groups[1].Value, out var fyY1))
            {
                var fyStart = new DateTime(fyY1, 4, 1);
                var fyEnd = new DateTime(fyY1 + 1, 3, 31);
                if (parsedHdrDate.Value.Date < fyStart || parsedHdrDate.Value.Date > fyEnd)
                    issues.Add($"Invoice Date ({parsedHdrDate.Value:yyyy-MM-dd}) is outside selected FY {_clientContext.CurrentClient.FinancialYear}");
            }
        }
        RequiredHeader("invoiceTotal", "Invoice Total");
        // R46 R23: GST % is compulsory evidence for every reconstructed taxable row, including
        // Accounting-mode evidence rows that are not posting/allocation controls on this page.
        for (var index = 0; index < Lines.Count; index++)
        {
            var line = Lines[index];
            if (!TryAmount(line.Taxable, out var rowTaxable) || rowTaxable <= 0m) continue;
            if (!TryAmount(line.GstRate, out var gstRate) || !IsSupportedGstRate(gstRate))
            {
                if (!billOfSupply) issues.Add($"Row {index + 1} GST % is compulsory and must be a supported GST slab");
                continue;
            }
            var rowCgst = AmountOrZero(line.Cgst);
            var rowSgst = AmountOrZero(line.Sgst);
            var rowIgst = AmountOrZero(line.Igst);
            if (gstRate == 0m && (rowCgst > 0m || rowSgst > 0m || rowIgst > 0m))
                issues.Add($"Row {index + 1} carries GST amount on 0% GST rate");
            var expectedTax = Math.Round(rowTaxable * gstRate / 100m, 2, MidpointRounding.AwayFromZero);
            var rowTaxTol = Math.Max(0.25m, Math.Round(rowTaxable * 0.005m, 2, MidpointRounding.AwayFromZero));
            if (rowIgst > 0m)
            {
                if (rowCgst > 0m || rowSgst > 0m) issues.Add($"Row {index + 1} mixes IGST with CGST/SGST");
                if (Math.Abs(rowIgst - expectedTax) > rowTaxTol) issues.Add($"Row {index + 1} IGST does not reconcile to Taxable × GST %");
            }
            else if (gstRate > 0m)
            {
                var expectedComponent = Math.Round(rowTaxable * gstRate / 200m, 2, MidpointRounding.AwayFromZero);
                var compTol = Math.Max(0.25m, Math.Round(rowTaxable * 0.0025m, 2, MidpointRounding.AwayFromZero));
                if (rowCgst <= 0m || rowSgst <= 0m) issues.Add($"Row {index + 1} local GST requires both CGST and SGST / UTGST");
                else
                {
                    if (Math.Abs(rowCgst - rowSgst) > 0.005m) issues.Add($"Row {index + 1} CGST and SGST / UTGST must reconcile equally");
                    if (Math.Abs(rowCgst - expectedComponent) > compTol || Math.Abs(rowSgst - expectedComponent) > compTol)
                        issues.Add($"Row {index + 1} CGST/SGST does not reconcile to Taxable × GST %");
                }
            }
        }
        // Fix137 R46 R3: Accounting-mode line reconstruction is evidence only. Sales/Purchase
        // owns item and Ledger allocation. Inventory mode still verifies the item evidence that
        // belongs to scanning, but no Mobile Link row ever requires or proposes a posting Ledger.
        if (IsInventoryInvoice)
        {
            if (Lines.Count == 0) issues.Add("At least one inventory row is required");
            for (var index = 0; index < Lines.Count; index++)
            {
                var line = Lines[index]; var prefix = $"Row {index + 1}";
                var isFree = IsZeroValueFreeLine(line);
                if (string.IsNullOrWhiteSpace(line.Description)) issues.Add(prefix + " description is required");
                if (!isFree && string.IsNullOrWhiteSpace(line.Quantity)) issues.Add(prefix + " Quantity is required");
                if (!isFree && string.IsNullOrWhiteSpace(line.Unit)) issues.Add(prefix + " Unit is required");
                if (!isFree && string.IsNullOrWhiteSpace(line.Rate)) issues.Add(prefix + " Rate is required");
                if (string.IsNullOrWhiteSpace(line.StockItem)) issues.Add(prefix + " Stock Item is required");
            }
        }
        // Do not force a balance by changing source amounts: a small printed rounding
        // residual is permissible; missing rows, rather than OCR word boxes, block review.
        if (Lines.Count > 0)
        {
            var rowsValidTaxable = Lines.Where(x => AmountOrZero(x.Taxable) > 0m || IsZeroValueFreeLine(x)).ToArray();
            if (rowsValidTaxable.Length != Lines.Count)
                issues.Add("Every extracted product row requires a verified taxable value");
            var summaryTaxable = AmountOrZero(Header("taxableTotal"));
            if (summaryTaxable > 0m && (_isOnnxReview
                ? rowsValidTaxable.Sum(x => AmountOrZero(x.Taxable)) != summaryTaxable
                : Math.Abs(rowsValidTaxable.Sum(x => AmountOrZero(x.Taxable)) - summaryTaxable) > 0.25m))
                issues.Add("Product-row taxable total does not match the printed invoice summary");
        }
        if (!TryAmount(Header("invoiceTotal"), out var invoiceTotal) || invoiceTotal <= 0m) issues.Add("Invoice Total must be a recognized positive amount");
        var taxable = AmountOrZero(Header("taxableTotal"));
        var cgst = AmountOrZero(Header("cgstTotal"));
        var sgst = AmountOrZero(Header("sgstTotal"));
        var igst = AmountOrZero(Header("igstTotal"));
        var cess = AmountOrZero(Header("cessTotal"));
        var charges = AmountOrZero(Header("otherCharges"));
        var creditNote = AmountOrZero(Header("creditNoteTotal"));
        var roundOff = SignedAmountOrZero(Header("roundOff"));

        if (igst <= 0m && (cgst > 0m || sgst > 0m))
        {
            if (cgst <= 0m || sgst <= 0m) issues.Add("Local invoice requires both CGST and SGST / UTGST");
            else if (Math.Abs(cgst - sgst) > 0.005m) issues.Add($"CGST and SGST / UTGST must reconcile equally for a local invoice ({cgst:0.00} vs {sgst:0.00})");
        }

        if (Lines.Count > 0)
        {
            var rowCgstSum = Lines.Sum(x => AmountOrZero(x.Cgst));
            var rowSgstSum = Lines.Sum(x => AmountOrZero(x.Sgst));
            var rowIgstSum = Lines.Sum(x => AmountOrZero(x.Igst));
            if ((rowCgstSum + rowSgstSum + rowIgstSum) > 0m && (cgst + sgst + igst) > 0m &&
                (Math.Abs(rowCgstSum - cgst) > 1.00m || Math.Abs(rowSgstSum - sgst) > 1.00m || Math.Abs(rowIgstSum - igst) > 1.00m))
            {
                issues.Add($"Product-row GST totals ({rowCgstSum:0.00}/{rowSgstSum:0.00}/{rowIgstSum:0.00}) do not match invoice tax totals ({cgst:0.00}/{sgst:0.00}/{igst:0.00})");
            }
        }

        var lineRates = Lines.Select(x => AmountOrZero(x.GstRate)).Where(IsSupportedGstRate).Where(x => x > 0m).ToHashSet();
        var requiredRates = _recognizedSlabRates.Where(x => x > 0m).ToHashSet();
        if (!billOfSupply && taxable > 0m && (cgst + sgst + igst) > 0m && requiredRates.Count == 0 && lineRates.Count == 0)
            issues.Add("GST % / slab is compulsory for a taxable GST invoice");
        if (requiredRates.Count > 1 && Lines.Count == 0)
            issues.Add("Multiple GST slabs were recognized but taxable item/slab rows were not reconstructed");
        foreach (var rate in requiredRates)
            if (Lines.Count > 0 && !lineRates.Contains(rate)) issues.Add($"Recognized GST slab {rate:0.##}% is missing from reconstructed taxable rows");

        if (invoiceTotal > 0m && (taxable > 0m || cgst > 0m || sgst > 0m || igst > 0m || cess > 0m || charges > 0m))
        {
            var reconciled = taxable + cgst + sgst + igst + cess + charges - creditNote + roundOff;
            if (Math.Abs(reconciled - invoiceTotal) > 0.25m)
                issues.Add($"Post-discount Taxable + GST + charges - post-tax discount/deduction + Round Off does not reconcile ({reconciled:0.00} vs invoice total {invoiceTotal:0.00})");

            var calculatedRoundOff = Math.Round(invoiceTotal - (taxable + cgst + sgst + igst + cess + charges - creditNote), 2, MidpointRounding.AwayFromZero);
            if (Math.Abs(calculatedRoundOff) <= 2m && Header("roundOff").Length > 0 && Math.Abs(calculatedRoundOff - roundOff) > 0.25m)
                issues.Add($"Round Off {roundOff:0.00} does not match calculated invoice residual {calculatedRoundOff:0.00}");
        }
        return issues;
    }

    private bool CanConfirmCurrent() => SelectedScan is not null && HeaderFields.Count > 0 && ValidateCurrentMapping().Count == 0;
    private bool CanPostNoteAdjustment() => IsSelectedScanNoteDocument && HeaderFields.Count > 0 && ValidateCurrentMapping(allowNoteAdjustmentPosting: true).Count == 0;

    private void OnMappingValueChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_loading || _reconcilingMapping) return;
        if (sender is MobileInvoiceFieldRow && !string.Equals(e.PropertyName, nameof(MobileInvoiceFieldRow.SelectedValue), StringComparison.Ordinal))
            return;
        string? changedHeaderKey = null;
        var editedLine = sender as MobileInvoiceLineRow;
        var editedLineProp = editedLine is not null ? e.PropertyName : null;
        if (sender is MobileInvoiceFieldRow field && e.PropertyName == nameof(MobileInvoiceFieldRow.SelectedValue))
        {
            changedHeaderKey = field.Key;
            if (field.Key == "counterpartyGstin")
            {
                var panField = HeaderFields.FirstOrDefault(x => x.Key == "counterpartyPan");
                var derived = MobileInvoicePartyIdentityResolver.PanFromGstin(field.SelectedValue);
                if (panField is not null && derived.Length > 0)
                {
                    _reconcilingMapping = true;
                    try { panField.SelectedValue = derived; }
                    finally { _reconcilingMapping = false; }
                }
            }
            if (field.Key == "tallyPartyName")
            {
                _userEditedTallyPartyLedger = true;
                UpdateTallyPartyBadgeForCurrentValue(field.SelectedValue);
                OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
            }
            else if (field.Key is "counterparty" or "counterpartyGstin" or "counterpartyPan")
            {
                if (field.Key is "counterparty" or "counterpartyGstin" && !_userEditedTallyPartyLedger)
                {
                    var curCp = HeaderFields.FirstOrDefault(x => x.Key == "counterparty")?.SelectedValue ?? string.Empty;
                    var curGstin = HeaderFields.FirstOrDefault(x => x.Key == "counterpartyGstin")?.SelectedValue ?? string.Empty;
                    RefreshTallyPartyLedgerBinding(curCp, curGstin, null, forceOverwriteSelected: true);
                }
                OnPropertyChanged(nameof(CounterpartyIdentityInfoText));
            }
        }
        ReconcileTaxEvidenceFromLines(changedHeaderKey, editedLine, editedLineProp);
        RebuildTaxSlabs();
        if (changedHeaderKey is "invoiceNo" or "counterpartyGstin" or "invoiceTotal" || editedLine is not null)
            RefreshLiveEditedDuplicateCheck();
        UpdateValidationState();
    }

    private void RefreshLiveEditedDuplicateCheck()
    {
        var nextKind = "None";
        var nextDetail = string.Empty;
        if (_server is not null &&
            _clientContext.CurrentClient is { } client &&
            SelectedScan is { } scan &&
            scan.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase) &&
            !scan.IsDuplicate)
        {
            var editedInv = HeaderFields.FirstOrDefault(x => x.Key.Equals("invoiceNo", StringComparison.OrdinalIgnoreCase))?.SelectedValue.Trim() ?? string.Empty;
            var editedGstin = HeaderFields.FirstOrDefault(x => x.Key.Equals("counterpartyGstin", StringComparison.OrdinalIgnoreCase))?.SelectedValue.Trim() ?? string.Empty;
            var editedTotal = AmountOrZero(HeaderFields.FirstOrDefault(x => x.Key.Equals("invoiceTotal", StringComparison.OrdinalIgnoreCase))?.SelectedValue ?? string.Empty);
            try
            {
                var hit = _server.CheckCandidateDuplicate(
                    client.Id,
                    client.FinancialYear,
                    scan.ScanId,
                    VerifiedDirection,
                    editedInv,
                    editedGstin,
                    editedTotal);
                nextKind = hit.DuplicateKind;
                nextDetail = hit.DuplicateDetail;
            }
            catch { /* Best-effort live edit duplicate check; ConfirmMobileInvoice also enforces authoritatively. */ }
        }
        var changed = !string.Equals(_liveEditedDuplicateKind, nextKind, StringComparison.Ordinal) ||
                      !string.Equals(_liveEditedDuplicateDetail, nextDetail, StringComparison.Ordinal);
        _liveEditedDuplicateKind = nextKind;
        _liveEditedDuplicateDetail = nextDetail;
        if (changed)
        {
            if (string.Equals(nextKind, "None", StringComparison.OrdinalIgnoreCase) && _allowDuplicateOverride)
            {
                _allowDuplicateOverride = false;
                OnPropertyChanged(nameof(AllowDuplicateOverride));
            }
            OnPropertyChanged(nameof(HasLiveEditedDuplicate));
            OnPropertyChanged(nameof(DuplicateBannerVisibility));
            OnPropertyChanged(nameof(DuplicateBannerText));
            RemoveDuplicateCommand.RaiseCanExecuteChanged();
        }
    }

    private void UpdateValidationState()
    {
        var issues = SelectedScan is null ? new List<string> { "No invoice selected" } : ValidateCurrentMapping();
        MappingValidationText = issues.Count == 0
            ? "✓ GST %, CGST/SGST/IGST, post-discount Taxable, Post-Tax Discount, Round Off and Invoice Total reconcile."
            : "Needs Review · " + string.Join(" · ", issues.Take(6));
        ConfirmAndNextCommand.RaiseCanExecuteChanged();
        RemoveDuplicateCommand.RaiseCanExecuteChanged();
        PostNoteAdjustmentCommand.RaiseCanExecuteChanged();
        TeachAiMemoryCommand.RaiseCanExecuteChanged();
        OpenPartyLedgerMappingCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(IsSelectedScanNoteDocument));
        OnPropertyChanged(nameof(NoteAdjustmentVisibility));
    }

    private static bool IsSupportedGstRate(decimal value) => SupportedGstRates.Any(x => Math.Abs(x - value) <= 0.01m);

    private static decimal SnapGstRate(decimal value)
    {
        var nearest = SupportedGstRates.OrderBy(x => Math.Abs(x - value)).First();
        return Math.Abs(nearest - value) <= 0.25m ? nearest : value;
    }

    private void SetHeaderAmount(string key, decimal value, bool signed = false)
    {
        var row = HeaderFields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (row is null) return;
        var next = (signed ? value : Math.Abs(value)).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        if (!row.SelectedValue.Equals(next, StringComparison.Ordinal)) row.SelectedValue = next;
    }

    internal static decimal? ComputeInvoiceTotalForAdjustmentEdit(
        decimal taxable,
        decimal cgst,
        decimal sgst,
        decimal igst,
        decimal cess,
        decimal otherCharges,
        decimal creditNote,
        string? rawRoundOff,
        bool editingRoundOff,
        decimal postTaxDiscount = 0m)
    {
        var trimmed = (rawRoundOff ?? string.Empty).Trim();
        if (editingRoundOff && trimmed.Length > 0 && (trimmed.EndsWith(".", StringComparison.Ordinal) || !TryAmount(trimmed, out _)))
            return null;
        var roundOff = SignedAmountOrZero(trimmed);
        return Math.Round(taxable + cgst + sgst + igst + cess + otherCharges - postTaxDiscount - creditNote + roundOff, 2, MidpointRounding.AwayFromZero);
    }

    internal void ReconcileTaxEvidenceFromLines(
        string? changedHeaderKey = null,
        MobileInvoiceLineRow? editedLine = null,
        string? editedLineProp = null,
        bool lineCollectionChanged = false,
        bool isInitialLoad = false)
    {
        if (_reconcilingMapping) return;
        var isRoundOffEdit = string.Equals(changedHeaderKey, "roundOff", StringComparison.OrdinalIgnoreCase);
        var isAdjustmentEdit = isRoundOffEdit ||
            string.Equals(changedHeaderKey, "otherCharges", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(changedHeaderKey, "creditNoteTotal", StringComparison.OrdinalIgnoreCase);
        var isSummaryAmountEdit = isAdjustmentEdit ||
            string.Equals(changedHeaderKey, "taxableTotal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(changedHeaderKey, "cgstTotal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(changedHeaderKey, "sgstTotal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(changedHeaderKey, "igstTotal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(changedHeaderKey, "cessTotal", StringComparison.OrdinalIgnoreCase);
        var isInvoiceTotalEdit = string.Equals(changedHeaderKey, "invoiceTotal", StringComparison.OrdinalIgnoreCase);

        if (Lines.Count == 0 && !isSummaryAmountEdit && !isInvoiceTotalEdit && !lineCollectionChanged) return;

        _reconcilingMapping = true;
        try
        {
            string Header(string key) => HeaderFields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.SelectedValue.Trim() ?? string.Empty;

            void SyncHeaderTotalOrRoundOff(decimal taxableSum, decimal cgstSum, decimal sgstSum, decimal igstSum, decimal cessSum, bool recomputeInvoiceTotal)
            {
                var chargesVal = AmountOrZero(Header("otherCharges"));
                var creditNoteVal = AmountOrZero(Header("creditNoteTotal"));
                if (recomputeInvoiceTotal)
                {
                    var nextTotal = ComputeInvoiceTotalForAdjustmentEdit(
                        taxableSum, cgstSum, sgstSum, igstSum, cessSum, chargesVal, creditNoteVal, Header("roundOff"), isRoundOffEdit);
                    if (nextTotal is > 0m)
                        SetHeaderAmount("invoiceTotal", nextTotal.Value);
                    return;
                }
                if (isInitialLoad) return;
                var curInvoiceTotal = AmountOrZero(Header("invoiceTotal"));
                if (curInvoiceTotal > 0m)
                {
                    var residualVal = Math.Round(curInvoiceTotal - (taxableSum + cgstSum + sgstSum + igstSum + cessSum + chargesVal - creditNoteVal), 2, MidpointRounding.AwayFromZero);
                    if (Math.Abs(residualVal) <= 2m) SetHeaderAmount("roundOff", residualVal, signed: true);
                }
            }

            if (Lines.Count == 0)
            {
                SyncHeaderTotalOrRoundOff(
                    AmountOrZero(Header("taxableTotal")),
                    AmountOrZero(Header("cgstTotal")),
                    AmountOrZero(Header("sgstTotal")),
                    AmountOrZero(Header("igstTotal")),
                    AmountOrZero(Header("cessTotal")),
                    recomputeInvoiceTotal: isSummaryAmountEdit && !isInvoiceTotalEdit);
                return;
            }

            var headerInterstate = AmountOrZero(Header("igstTotal")) > 0m && AmountOrZero(Header("cgstTotal")) == 0m && AmountOrZero(Header("sgstTotal")) == 0m;
            foreach (var line in Lines)
            {
                var taxable = AmountOrZero(line.Taxable);
                var rate = AmountOrZero(line.GstRate);
                var cgst = AmountOrZero(line.Cgst);
                var sgst = AmountOrZero(line.Sgst);
                var igst = AmountOrZero(line.Igst);

                var editingThisLine = ReferenceEquals(line, editedLine);
                var editingThisTaxable = editingThisLine && string.Equals(editedLineProp, nameof(MobileInvoiceLineRow.Taxable), StringComparison.Ordinal);
                var editingThisRate = editingThisLine && string.Equals(editedLineProp, nameof(MobileInvoiceLineRow.GstRate), StringComparison.Ordinal);
                var editingThisCgst = editingThisLine && string.Equals(editedLineProp, nameof(MobileInvoiceLineRow.Cgst), StringComparison.Ordinal);
                var editingThisSgst = editingThisLine && string.Equals(editedLineProp, nameof(MobileInvoiceLineRow.Sgst), StringComparison.Ordinal);
                var editingThisIgst = editingThisLine && string.Equals(editedLineProp, nameof(MobileInvoiceLineRow.Igst), StringComparison.Ordinal);

                var rateIsBlank = string.IsNullOrWhiteSpace(line.GstRate);
                if (!editingThisRate && taxable > 0m && (isInitialLoad ? rateIsBlank : (!IsSupportedGstRate(rate) || rate <= 0m)))
                {
                    var derived = igst > 0m ? igst * 100m / taxable : (cgst + sgst) > 0m ? (cgst + sgst) * 100m / taxable : 0m;
                    var snapped = SnapGstRate(derived);
                    if (IsSupportedGstRate(snapped) && snapped > 0m) { rate = snapped; line.GstRate = snapped.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture); }
                }
                if (isInitialLoad) continue;
                if (!editingThisTaxable && taxable <= 0m && IsSupportedGstRate(rate) && rate > 0m)
                {
                    if (igst > 0m) taxable = igst * 100m / rate;
                    else if (cgst > 0m && sgst > 0m && Math.Abs(cgst - sgst) <= 0.10m) taxable = (cgst + sgst) * 100m / rate;
                    if (taxable > 0m) line.Taxable = Math.Round(taxable, 2, MidpointRounding.AwayFromZero).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                }
                if (taxable <= 0m || !IsSupportedGstRate(rate) || rate <= 0m) continue;

                var interstate = igst > 0m || (headerInterstate && cgst == 0m && sgst == 0m);
                if (interstate)
                {
                    var expected = Math.Round(taxable * rate / 100m, 2, MidpointRounding.AwayFromZero);
                    if (!editingThisIgst && Math.Abs(igst - expected) > 0.10m) line.Igst = expected.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                    if (cgst > 0m) line.Cgst = "";
                    if (sgst > 0m) line.Sgst = "";
                }
                else
                {
                    var expected = Math.Round(taxable * rate / 200m, 2, MidpointRounding.AwayFromZero);
                    if (!editingThisCgst && !editingThisSgst && (Math.Abs(cgst - sgst) > 0.005m || Math.Abs(cgst - expected) > 0.10m || Math.Abs(sgst - expected) > 0.10m))
                    {
                        var equalHalf = expected;
                        if (Math.Abs(cgst - expected) <= 0.10m && Math.Abs(sgst - expected) <= 0.10m && Math.Abs(cgst - sgst) > 0.005m)
                            equalHalf = expected;
                        else if (Math.Abs(cgst - expected) <= 0.10m)
                            equalHalf = cgst;
                        else if (Math.Abs(sgst - expected) <= 0.10m)
                            equalHalf = sgst;
                        var textHalf = equalHalf.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                        if (Math.Abs(cgst - equalHalf) > 0.005m) line.Cgst = textHalf;
                        if (Math.Abs(sgst - equalHalf) > 0.005m) line.Sgst = textHalf;
                        if (AmountOrZero(line.LineTotal) > 0m)
                        {
                            var expectedTotal = Math.Round(taxable + equalHalf + equalHalf + AmountOrZero(line.Cess), 2, MidpointRounding.AwayFromZero);
                            if (Math.Abs(AmountOrZero(line.LineTotal) - expectedTotal) <= 0.25m)
                                line.LineTotal = expectedTotal.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                        }
                    }
                    if (!editingThisIgst && igst > 0m) line.Igst = "";
                }
            }

            if (isInitialLoad)
            {
                // Preserve extracted header totals so row-vs-header discrepancies surface as errors instead of being silently overwritten.
                var initialTaxableLines = Lines.Where(x => AmountOrZero(x.Taxable) > 0m).ToArray();
                if (initialTaxableLines.Length > 0 && AmountOrZero(Header("taxableTotal")) <= 0m)
                {
                    SetHeaderAmount("taxableTotal", initialTaxableLines.Sum(x => AmountOrZero(x.Taxable)));
                }
                return;
            }

            var taxableLines = Lines.Where(x => AmountOrZero(x.Taxable) > 0m).ToArray();
            if (taxableLines.Length == 0 || taxableLines.Any(x => !IsSupportedGstRate(AmountOrZero(x.GstRate))))
            {
                if (isAdjustmentEdit)
                {
                    SyncHeaderTotalOrRoundOff(
                        AmountOrZero(Header("taxableTotal")),
                        AmountOrZero(Header("cgstTotal")),
                        AmountOrZero(Header("sgstTotal")),
                        AmountOrZero(Header("igstTotal")),
                        AmountOrZero(Header("cessTotal")),
                        recomputeInvoiceTotal: true);
                }
                return;
            }
            if (_summaryLayoutAuthority && _authoritativeTaxSlabs.Count > 0)
            {
                var taxableAuthority = AmountOrZero(Header("taxableTotal"));
                var cgstAuthority = AmountOrZero(Header("cgstTotal"));
                var sgstAuthority = AmountOrZero(Header("sgstTotal"));
                var igstAuthority = AmountOrZero(Header("igstTotal"));
                if (igstAuthority <= 0m && (cgstAuthority > 0m || sgstAuthority > 0m) && Math.Abs(cgstAuthority - sgstAuthority) > 0.005m)
                {
                    cgstAuthority = taxableLines.Sum(x => AmountOrZero(x.Cgst));
                    sgstAuthority = taxableLines.Sum(x => AmountOrZero(x.Sgst));
                    if (Math.Abs(cgstAuthority - sgstAuthority) > 0.005m)
                    {
                        var equalHdr = Math.Round((cgstAuthority + sgstAuthority) / 2m, 2, MidpointRounding.AwayFromZero);
                        cgstAuthority = equalHdr;
                        sgstAuthority = equalHdr;
                    }
                    SetHeaderAmount("cgstTotal", cgstAuthority);
                    SetHeaderAmount("sgstTotal", sgstAuthority);
                }
                var cessAuthority = AmountOrZero(Header("cessTotal"));
                SyncHeaderTotalOrRoundOff(taxableAuthority, cgstAuthority, sgstAuthority, igstAuthority, cessAuthority, recomputeInvoiceTotal: isAdjustmentEdit);
                return;
            }
            if (isSummaryAmountEdit || isInvoiceTotalEdit)
            {
                SyncHeaderTotalOrRoundOff(
                    AmountOrZero(Header("taxableTotal")),
                    AmountOrZero(Header("cgstTotal")),
                    AmountOrZero(Header("sgstTotal")),
                    AmountOrZero(Header("igstTotal")),
                    AmountOrZero(Header("cessTotal")),
                    recomputeInvoiceTotal: isAdjustmentEdit);
                return;
            }
            var taxableTotal = taxableLines.Sum(x => AmountOrZero(x.Taxable));
            var cgstTotal = taxableLines.Sum(x => AmountOrZero(x.Cgst));
            var sgstTotal = taxableLines.Sum(x => AmountOrZero(x.Sgst));
            var igstTotal = taxableLines.Sum(x => AmountOrZero(x.Igst));
            var cessTotal = taxableLines.Sum(x => AmountOrZero(x.Cess));
            SetHeaderAmount("taxableTotal", taxableTotal);
            SetHeaderAmount("cgstTotal", cgstTotal);
            SetHeaderAmount("sgstTotal", sgstTotal);
            SetHeaderAmount("igstTotal", igstTotal);
            SetHeaderAmount("cessTotal", cessTotal);
            SyncHeaderTotalOrRoundOff(taxableTotal, cgstTotal, sgstTotal, igstTotal, cessTotal, recomputeInvoiceTotal: isAdjustmentEdit);
        }
        finally { _reconcilingMapping = false; }
    }

    private void RebuildTaxSlabs()
    {
        TaxSlabs.Clear();
        if (_summaryLayoutAuthority && _authoritativeTaxSlabs.Count > 0)
        {
            var rowsToShow = _authoritativeTaxSlabs.Values.ToList();
            if (!_authoritativeTaxSlabs.ContainsKey(0m))
            {
                var zeroLines = Lines
                    .Where(x => AmountOrZero(x.Taxable) > 0m && TryAmount(x.GstRate, out var r) && Math.Abs(r) <= 0.01m)
                    .ToArray();
                if (zeroLines.Length > 0)
                {
                    var zeroTx = zeroLines.Sum(x => AmountOrZero(x.Taxable));
                    var zeroCgst = zeroLines.Sum(x => AmountOrZero(x.Cgst));
                    var zeroSgst = zeroLines.Sum(x => AmountOrZero(x.Sgst));
                    var zeroIgst = zeroLines.Sum(x => AmountOrZero(x.Igst));
                    var authTx = rowsToShow.Sum(x => x.Taxable);
                    var hdrTxRaw = HeaderFields.FirstOrDefault(x => x.Key.Equals("taxableTotal", StringComparison.OrdinalIgnoreCase))?.SelectedValue ?? string.Empty;
                    var hdrTx = AmountOrZero(hdrTxRaw);
                    if (hdrTx <= 0m || Math.Abs((authTx + zeroTx) - hdrTx) <= 0.25m)
                    {
                        var status0 = (zeroCgst == 0m && zeroSgst == 0m && zeroIgst == 0m) ? "Reconciled" : "Needs review";
                        rowsToShow.Add(new MobileInvoiceTaxSlabRow(0m, zeroTx, zeroCgst, zeroSgst, zeroIgst, status0));
                    }
                }
            }
            foreach (var row in rowsToShow.OrderBy(x => x.GstRate)) TaxSlabs.Add(row);
            OnPropertyChanged(nameof(PostingModePreviewText));
            return;
        }
        var grouped = Lines.Where(x => AmountOrZero(x.Taxable) > 0m && IsSupportedGstRate(AmountOrZero(x.GstRate)))
            .GroupBy(x => AmountOrZero(x.GstRate)).OrderBy(x => x.Key);
        var seen = new HashSet<decimal>();
        foreach (var group in grouped)
        {
            var rate = group.Key; seen.Add(rate);
            var taxable = group.Sum(x => AmountOrZero(x.Taxable));
            var cgst = group.Sum(x => AmountOrZero(x.Cgst));
            var sgst = group.Sum(x => AmountOrZero(x.Sgst));
            var igst = group.Sum(x => AmountOrZero(x.Igst));
            var expected = Math.Round(taxable * rate / 100m, 2, MidpointRounding.AwayFromZero);
            var actual = cgst + sgst + igst;
            var status = Math.Abs(actual - expected) <= 0.20m && (igst > 0m || Math.Abs(cgst - sgst) <= 0.005m) ? "Reconciled" : "Needs review";
            TaxSlabs.Add(new MobileInvoiceTaxSlabRow(rate, taxable, cgst, sgst, igst, status));
        }
        foreach (var rate in _recognizedSlabRates.OrderBy(x => x))
            if (!seen.Contains(rate)) TaxSlabs.Add(new MobileInvoiceTaxSlabRow(rate, 0m, 0m, 0m, 0m, "Recognized slab · row allocation missing"));
        OnPropertyChanged(nameof(PostingModePreviewText));
    }

    private static string ReadDocumentType(string payloadJson)
    {
        try
        {
            var root = JsonNode.Parse(payloadJson)?.AsObject();
            return root?["documentType"]?.ToString().Trim() is { Length: > 0 } value ? value : "Tax Invoice";
        }
        catch { return "Tax Invoice"; }
    }

    private static bool IsZeroValueFreeLine(MobileInvoiceLineRow line)
    {
        if (string.IsNullOrWhiteSpace(line.Description)) return false;
        if (AmountOrZero(line.Taxable) != 0m || AmountOrZero(line.Cgst) != 0m || AmountOrZero(line.Sgst) != 0m ||
            AmountOrZero(line.Igst) != 0m || AmountOrZero(line.Cess) != 0m || AmountOrZero(line.LineTotal) != 0m)
            return false;
        var qty = AmountOrZero(line.Quantity);
        var rate = AmountOrZero(line.Rate);
        var disc = AmountOrZero(line.Discount);
        return qty == 0m || rate == 0m || (disc > 0m && disc >= qty * rate - 0.50m);
    }

    private static decimal AmountOrZero(string value) => TryAmount(value, out var amount) ? Math.Abs(amount) : 0m;
    private static decimal SignedAmountOrZero(string value) => TryAmount(value, out var amount) ? amount : 0m;
    private static string NormalizeGstin(string value) => new((value ?? string.Empty)
        .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool TryAmount(string value, out decimal amount)
    {
        var normalized = (value ?? string.Empty).Replace(",", string.Empty).Replace("₹", string.Empty).Replace("INR", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("Rs.", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("Rs", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        if (normalized.EndsWith("-", StringComparison.Ordinal) && normalized.Length > 1)
            normalized = "-" + normalized[..^1].Trim();
        return decimal.TryParse(normalized, System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out amount);
    }

    private MobileInvoiceMappedResult BuildMappedResult(MobileInvoiceQueueItem scan, bool allowNoteAdjustmentPosting = false)
    {
        string Header(string key) => HeaderFields.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.SelectedValue.Trim() ?? string.Empty;
        var root = JsonNode.Parse(scan.PayloadJson)?.AsObject() ?? new JsonObject();
        var direction = VerifiedDirection.Trim();
        var documentType = root["documentType"]?.ToString().Trim() ?? "Tax Invoice";
        var counterpartyGstin = Header("counterpartyGstin");
        if (string.IsNullOrWhiteSpace(counterpartyGstin))
            counterpartyGstin = root["counterparty"]?["gstin"]?.ToString().Trim() ?? string.Empty;
        var counterpartyPan = Header("counterpartyPan").Trim().ToUpperInvariant();
        if (counterpartyPan.Length != 10 && counterpartyGstin.Length == 15)
            counterpartyPan = MobileInvoicePartyIdentityResolver.PanFromGstin(counterpartyGstin);
        var cpNodeForPin = direction.Equals("Sales", StringComparison.OrdinalIgnoreCase)
            ? root["buyer"] as JsonObject
            : root["seller"] as JsonObject;
        var counterpartyPincode = FirstNonEmpty(
            _verifiedCounterpartyPincode,
            root["counterparty"]?["pincode"]?.ToString(),
            cpNodeForPin?["pincode"]?.ToString());
        var counterpartyAddress = FirstNonEmpty(
            _verifiedCounterpartyAddress,
            root["counterparty"]?["address"]?.ToString(),
            cpNodeForPin?["address"]?.ToString());
        var invoiceDate = ParseInvoiceDate(Header("invoiceDate"));
        var qrObj = root["qrEvidence"] as JsonObject;
        var irn = FirstNonEmpty(Header("irn"), root["irn"]?.ToString(), qrObj?["irn"]?.ToString());
        var ackNo = FirstNonEmpty(Header("ackNo"), root["ackNo"]?.ToString(), qrObj?["ackNo"]?.ToString());
        var ackDateStr = FirstNonEmpty(Header("ackDate"), root["ackDate"]?.ToString(), qrObj?["ackDate"]?.ToString());
        var result = new MobileInvoiceMappedResult
        {
            Direction = direction,
            RecognitionMode = IsAccountingInvoice ? "Accounting Invoice" : "Item Invoice",
            DocumentType = documentType,
            InvoiceNumber = Header("invoiceNo"),
            InvoiceDate = invoiceDate,
            CounterpartyName = Header("counterparty"),
            TallyPartyLedgerName = Header("tallyPartyName"),
            CounterpartyPan = counterpartyPan,
            CounterpartyGstin = counterpartyGstin,
            CounterpartyAddress = counterpartyAddress,
            CounterpartyPincode = counterpartyPincode,
            PlaceOfSupply = Header("pos"),
            Irn = irn,
            IrnAcknowledgementNumber = ackNo,
            IrnAcknowledgementDate = ParseInvoiceDate(ackDateStr),
            InvoiceTotal = AmountOrZero(Header("invoiceTotal")),
            TaxableTotal = AmountOrZero(Header("taxableTotal")),
            CgstTotal = AmountOrZero(Header("cgstTotal")),
            SgstTotal = AmountOrZero(Header("sgstTotal")),
            IgstTotal = AmountOrZero(Header("igstTotal")),
            CessTotal = AmountOrZero(Header("cessTotal")),
            OtherCharges = AmountOrZero(Header("otherCharges")),
            CreditNoteTotal = AmountOrZero(Header("creditNoteTotal")),
            PostTaxDiscountTotal = AmountOrZero(root["postTaxDiscountTotal"]?.ToString() ?? string.Empty),
            ReverseCharge = (root["reverseCharge"]?.GetValue<bool>() ?? false),
            RoundOff = SignedAmountOrZero(Header("roundOff")),
            SourceDiscrepanciesReviewed = ReviewedOcrDiscrepancies,
            DuplicateOverrideAcknowledged = AllowDuplicateOverride,
            AllowNoteAdjustmentPosting = allowNoteAdjustmentPosting,
            SourceImageSha256 = root["ocrSourceSha256"]?.ToString() ?? string.Empty,
            SourceImageSha256List = root["ocrSourceSha256List"] is JsonArray shaArr
                ? shaArr.Select(x => x?.ToString() ?? string.Empty).Where(x => x.Length > 0).ToList()
                : new List<string>()
        };
        foreach (var line in Lines)
        {
            result.Lines.Add(new MobileInvoiceMappedLine
            {
                Description = line.Description,
                HsnSac = line.HsnSac,
                Quantity = AmountOrZero(line.Quantity),
                Unit = line.Unit,
                Rate = AmountOrZero(line.Rate),
                // R46 R27: retain discount on the review screen only. Mobile imports use the
                // already post-discount Taxable authority and never hand a discount into Sales/Purchase/Tally.
                Discount = 0m,
                Taxable = AmountOrZero(line.Taxable),
                GstRate = AmountOrZero(line.GstRate),
                Cgst = AmountOrZero(line.Cgst),
                Sgst = AmountOrZero(line.Sgst),
                Igst = AmountOrZero(line.Igst),
                Cess = AmountOrZero(line.Cess),
                LineTotal = AmountOrZero(line.LineTotal),
                StockItem = IsAccountingInvoice ? string.Empty : line.StockItem
            });
        }
        return result;
    }

    internal static DateTime? ParseInvoiceDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        string[] formats =
        [
            "dd-MM-yyyy", "d-M-yyyy", "dd-M-yyyy", "d-MM-yyyy",
            "dd/MM/yyyy", "d/M/yyyy", "dd/M/yyyy", "d/MM/yyyy",
            "dd.MM.yyyy", "d.M.yyyy", "dd.M.yyyy", "d.MM.yyyy",
            "yyyy-MM-dd", "yyyy/MM/dd",
            "dd-MMM-yyyy", "d-MMM-yyyy", "dd/MMM/yyyy", "d/MMM/yyyy",
            "dd-MM-yy", "d-M-yy", "dd/MM/yy", "d/M/yy",
            "dd-MMM-yy", "d-MMM-yy"
        ];
        if (DateTime.TryParseExact(clean, formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var parsed))
            return parsed.Date;
        var enIn = System.Globalization.CultureInfo.GetCultureInfo("en-IN");
        return DateTime.TryParse(clean, enIn, System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var fallback) ? fallback.Date : null;
    }

    private string BuildConfirmedPayload(string original)
    {
        var root = JsonNode.Parse(original)?.AsObject() ?? new JsonObject();
        root["direction"] = VerifiedDirection.Trim();
        root["recognitionMode"] = IsAccountingInvoice ? "Accounting Invoice" : "Item Invoice";
        foreach (var field in HeaderFields)
        {
            switch (field.Key)
            {
                case "counterparty":
                    if (root["counterparty"] is not JsonObject party) { party = new JsonObject(); root["counterparty"] = party; }
                    party["name"] = field.SelectedValue; break;
                case "counterpartyPan":
                    if (root["counterparty"] is not JsonObject panParty) { panParty = new JsonObject(); root["counterparty"] = panParty; }
                    panParty["pan"] = field.SelectedValue; break;
                case "counterpartyGstin":
                    if (root["counterparty"] is not JsonObject gstParty) { gstParty = new JsonObject(); root["counterparty"] = gstParty; }
                    gstParty["gstin"] = MobileInvoicePartyIdentityResolver.NormalizeGstin(field.SelectedValue); break;
                case "counterpartyAddress":
                    if (root["counterparty"] is not JsonObject addrParty) { addrParty = new JsonObject(); root["counterparty"] = addrParty; }
                    addrParty["address"] = field.SelectedValue.Trim(); break;
                case "invoiceNo": root["invoiceNumber"] = field.SelectedValue; break;
                case "invoiceDate": root["invoiceDate"] = field.SelectedValue; break;
                case "pos": root["placeOfSupply"] = field.SelectedValue; break;
                default: root[field.Key] = field.SelectedValue; break;
            }
        }
        if (!string.IsNullOrWhiteSpace(_verifiedCounterpartyAddress) || !string.IsNullOrWhiteSpace(_verifiedCounterpartyPincode))
        {
            if (root["counterparty"] is not JsonObject cpOut) { cpOut = new JsonObject(); root["counterparty"] = cpOut; }
            if (!string.IsNullOrWhiteSpace(_verifiedCounterpartyAddress))
                cpOut["address"] = _verifiedCounterpartyAddress.Trim();
            if (!string.IsNullOrWhiteSpace(_verifiedCounterpartyPincode))
                cpOut["pincode"] = _verifiedCounterpartyPincode.Trim();
        }
        var rows = new JsonArray();
        foreach (var line in Lines)
        {
            rows.Add(new JsonObject
            {
                ["description"] = line.Description, ["hsnSac"] = line.HsnSac, ["quantity"] = IsAccountingInvoice ? "" : line.Quantity,
                ["unit"] = IsAccountingInvoice ? "" : line.Unit, ["rate"] = IsAccountingInvoice ? "" : line.Rate, ["discount"] = line.Discount,
                ["taxable"] = line.Taxable, ["gstRate"] = line.GstRate, ["cgst"] = line.Cgst, ["sgst"] = line.Sgst,
                ["igst"] = line.Igst, ["cess"] = line.Cess, ["lineTotal"] = line.LineTotal,
                ["stockItem"] = IsAccountingInvoice ? "" : line.StockItem, ["ledger"] = ""
            });
        }
        root["rows"] = rows;
        root["windowsVerifiedUtc"] = DateTime.UtcNow.ToString("O");
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private string BuildLearningJson()
    {
        var root = new JsonObject();
        foreach (var field in HeaderFields)
        {
            var labels = field.CandidateDetails.Where(x => x.Value.Equals(field.SelectedValue, StringComparison.OrdinalIgnoreCase) &&
                                                           !x.Label.Equals("Recognized value", StringComparison.OrdinalIgnoreCase) && x.Label.Length > 1)
                .Select(x => x.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (labels.Length == 0) continue;
            root[field.Key] = new JsonArray(labels.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private void OnMobilePresenceChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) RefreshPresence();
        else _ = dispatcher.BeginInvoke(new Action(RefreshPresence), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnMobileLinkChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            if (!_loading) Refresh();
            return;
        }

        _ = dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            _mobileLinkRefreshDebounceTimer ??= new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _mobileLinkRefreshDebounceTimer.Tick -= OnMobileLinkRefreshDebounceTick;
            _mobileLinkRefreshDebounceTimer.Tick += OnMobileLinkRefreshDebounceTick;
            _mobileLinkRefreshDebounceTimer.Stop();
            _mobileLinkRefreshDebounceTimer.Start();
        }), DispatcherPriority.Background);
    }

    private void OnMobileLinkRefreshDebounceTick(object? sender, EventArgs e)
    {
        _mobileLinkRefreshDebounceTimer?.Stop();
        if (!_disposed)
            _ = RefreshFromUiAsync(activateDeferred: false);
    }

    private void OnQueueItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileInvoiceQueueItem.IsCheckedForLink))
        {
            CheckedCount = Queue.Count(x => x.IsCheckedForLink);
            LinkSelectedScansCommand.RaiseCanExecuteChanged();
            SendToBankOcrCommand.RaiseCanExecuteChanged();
            NotifyBatchActionStates();
            return;
        }
        if ((e.PropertyName == nameof(MobileInvoiceQueueItem.DocumentOcrMessage) ||
             e.PropertyName == nameof(MobileInvoiceQueueItem.ChildStage1Status)) &&
            sender is MobileInvoiceQueueItem changedItem &&
            ReferenceEquals(changedItem, SelectedScan))
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            void UpdateSelectedStatus()
            {
                if (_disposed || !ReferenceEquals(changedItem, SelectedScan)) return;
                DocumentOcrStatusText = $"Document OCR: {changedItem.DocumentOcrState} · {changedItem.DocumentOcrMessage}";
                ChildStage1StatusText = changedItem.ChildStage1Status;
            }
            if (dispatcher is null || dispatcher.CheckAccess()) UpdateSelectedStatus();
            else _ = dispatcher.BeginInvoke(new Action(UpdateSelectedStatus), DispatcherPriority.Background);
        }
    }

    private void RaiseQueueActionCanExecuteChanged()
    {
        LinkSelectedScansCommand.RaiseCanExecuteChanged();
        SendToBankOcrCommand.RaiseCanExecuteChanged();
        AutoLinkMultiPageCommand.RaiseCanExecuteChanged();
        LinkSuggestedGroupCommand.RaiseCanExecuteChanged();
        UnlinkSelectedScanCommand.RaiseCanExecuteChanged();
        RemoveDuplicateCommand.RaiseCanExecuteChanged();
        PrevScanPageCommand.RaiseCanExecuteChanged();
        NextScanPageCommand.RaiseCanExecuteChanged();
        PrevInvoiceCommand.RaiseCanExecuteChanged();
        NextInvoiceCommand.RaiseCanExecuteChanged();
    }

    private bool CanNavigateInvoice(int delta)
    {
        var visible = GetSortedVisibleQueue();
        if (visible.Count == 0) return false;
        if (SelectedScan is null) return delta > 0;
        var idx = visible.IndexOf(SelectedScan);
        if (idx < 0) return true;
        var target = idx + delta;
        return target >= 0 && target < visible.Count;
    }

    private void NavigateInvoice(int delta)
    {
        var visible = GetSortedVisibleQueue();
        if (visible.Count == 0) return;
        if (SelectedScan is null)
        {
            SelectedScan = delta > 0 ? visible[0] : visible[^1];
            return;
        }
        var idx = visible.IndexOf(SelectedScan);
        if (idx < 0)
        {
            SelectedScan = visible[0];
            return;
        }
        var target = idx + delta;
        if (target >= 0 && target < visible.Count)
            SelectedScan = visible[target];
    }

    private sealed record AgentPhotoRegionData(
        string Name,
        double X1,
        double Y1,
        double X2,
        double Y2,
        bool Passed,
        bool IsModified,
        int OrientDeg);

    public event EventHandler? QueueRefreshStarting;
    public event EventHandler? QueueRefreshCompleted;

    private sealed record PreparedAgentPhotoData(
        bool HasImage,
        bool MissingHandoff,
        string? ErrorMessage,
        ImageSource? BaseBitmap,
        List<AgentPhotoRegionData> Regions,
        int PageOrientDeg,
        int RawFallbackRotateDeg = 0);

    private void NavigateScanPage(int delta) => LoadScanPageAt(_currentScanPageIndex + delta);

    private void LoadScanPageAt(int pageIndex)
    {
        var scan = SelectedScan;
        var paths = scan?.ImagePaths ?? [];
        var scanVersion = Interlocked.Increment(ref _scanImageLoadVersion);
        var agentVersion = Interlocked.Increment(ref _agentPhotoLoadVersion);

        if (scan is null || paths.Count == 0)
        {
            _currentScanPageIndex = 0;
            ScanImagePath = string.Empty;
            ScanImageSource = null;
            AgentPhotoSource = null;
            AgentPhotoStatusText = "No scan image selected.";
            OnPropertyChanged(nameof(SelectedScanPageCount));
            OnPropertyChanged(nameof(CurrentScanPageNumber));
            OnPropertyChanged(nameof(ScanPageIndicatorText));
            OnPropertyChanged(nameof(MultiPageViewerToolbarVisibility));
            PrevScanPageCommand.RaiseCanExecuteChanged();
            NextScanPageCommand.RaiseCanExecuteChanged();
            return;
        }

        _currentScanPageIndex = Math.Clamp(pageIndex, 0, paths.Count - 1);
        var resolvedPageIndex = _currentScanPageIndex;
        var candidate = ResolveExistingPagePath(paths, resolvedPageIndex);
        ScanImagePath = candidate;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ScanImageSource = LoadBitmapNoLock(candidate);
            OnPropertyChanged(nameof(SelectedScanPageCount));
            OnPropertyChanged(nameof(CurrentScanPageNumber));
            OnPropertyChanged(nameof(ScanPageIndicatorText));
            OnPropertyChanged(nameof(MultiPageViewerToolbarVisibility));
            PrevScanPageCommand.RaiseCanExecuteChanged();
            NextScanPageCommand.RaiseCanExecuteChanged();
            var prepared = PrepareAgentPhotoData(scan, resolvedPageIndex, candidate, ScanImageSource);
            ApplyPreparedAgentPhoto(prepared, resolvedPageIndex);
            return;
        }

        ScanImageSource = null;
        AgentPhotoSource = null;
        AgentPhotoStatusText = "Loading page preview...";
        OnPropertyChanged(nameof(SelectedScanPageCount));
        OnPropertyChanged(nameof(CurrentScanPageNumber));
        OnPropertyChanged(nameof(ScanPageIndicatorText));
        OnPropertyChanged(nameof(MultiPageViewerToolbarVisibility));
        PrevScanPageCommand.RaiseCanExecuteChanged();
        NextScanPageCommand.RaiseCanExecuteChanged();

        _ = Task.Run(() =>
        {
            var scanBmp = LoadBitmapNoLock(candidate);
            var prepared = PrepareAgentPhotoData(scan, resolvedPageIndex, candidate, scanBmp);
            return (Candidate: candidate, ScanBmp: scanBmp, Prepared: prepared);
        }).ContinueWith(t =>
        {
            if (_disposed) return;
            _ = dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed || scanVersion != Volatile.Read(ref _scanImageLoadVersion)) return;
                if (t.IsFaulted || t.IsCanceled)
                {
                    ScanImagePath = string.Empty;
                    ScanImageSource = null;
                    AgentPhotoSource = null;
                    AgentPhotoStatusText = "Could not load page preview.";
                    return;
                }
                var res = t.Result;
                ScanImagePath = res.Candidate;
                ScanImageSource = res.ScanBmp;
                if (agentVersion == Volatile.Read(ref _agentPhotoLoadVersion))
                    ApplyPreparedAgentPhoto(res.Prepared, resolvedPageIndex);
            }), DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private static string ResolveExistingPagePath(IReadOnlyList<string> paths, int pageIndex)
    {
        if (paths.Count == 0) return string.Empty;
        var candidate = paths[Math.Clamp(pageIndex, 0, paths.Count - 1)];
        if (!File.Exists(candidate))
            candidate = paths.FirstOrDefault(File.Exists) ?? string.Empty;
        return candidate;
    }

    private void RenderAgentPhotoForCurrentPage()
    {
        var scan = SelectedScan;
        var scanPath = ScanImagePath;
        var scanBmp = ScanImageSource;
        var pageIndex = _currentScanPageIndex;
        var agentVersion = Interlocked.Increment(ref _agentPhotoLoadVersion);

        if (scan is null || string.IsNullOrWhiteSpace(scanPath))
        {
            AgentPhotoSource = null;
            AgentPhotoStatusText = "No scan image selected.";
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            var resolvedBmp = scanBmp ?? LoadBitmapNoLock(scanPath);
            var prepared = PrepareAgentPhotoData(scan, pageIndex, scanPath, resolvedBmp);
            ApplyPreparedAgentPhoto(prepared, pageIndex);
            return;
        }

        _ = Task.Run(() =>
        {
            var resolvedBmp = scanBmp ?? LoadBitmapNoLock(scanPath);
            return PrepareAgentPhotoData(scan, pageIndex, scanPath, resolvedBmp);
        })
            .ContinueWith(t =>
            {
                if (_disposed) return;
                _ = dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_disposed || agentVersion != Volatile.Read(ref _agentPhotoLoadVersion)) return;
                    if (t.IsFaulted || t.IsCanceled)
                    {
                        AgentPhotoSource = ScanImageSource;
                        AgentPhotoStatusText = "Agent Photo render fallback.";
                        return;
                    }
                    ApplyPreparedAgentPhoto(t.Result, pageIndex);
                }), DispatcherPriority.Background);
            }, TaskScheduler.Default);
    }

    private static PreparedAgentPhotoData PrepareAgentPhotoData(
        MobileInvoiceQueueItem scan,
        int pageIndex,
        string scanImagePath,
        ImageSource? cachedScanBmp)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(scanImagePath))
                return new PreparedAgentPhotoData(false, false, null, null, [], 0);

            var handoffJsonPath = string.Empty;
            if (!string.IsNullOrWhiteSpace(scan.EvidenceFolder))
            {
                var resJson = Path.Combine(scan.EvidenceFolder, "ChildHandoff", "result.json");
                if (File.Exists(resJson))
                    handoffJsonPath = resJson;
                else
                {
                    var workRoot = Path.Combine(scan.EvidenceFolder, "ChildHandoff", "Work");
                    if (Directory.Exists(workRoot))
                    {
                        handoffJsonPath = Directory.GetFiles(workRoot, "worker_output.json", SearchOption.AllDirectories)
                            .OrderByDescending(File.GetLastWriteTimeUtc)
                            .FirstOrDefault() ?? string.Empty;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(handoffJsonPath) || !File.Exists(handoffJsonPath))
                return new PreparedAgentPhotoData(true, true, null, cachedScanBmp, [], 0);

            using var doc = JsonDocument.Parse(File.ReadAllText(handoffJsonPath));
            var root = doc.RootElement;

            var renderImagePath = scanImagePath;
            foreach (var propName in new[] { "preprocessedPageImages", "preprocessedImages", "renderedPageImages" })
            {
                if (root.TryGetProperty(propName, out var preArr) && preArr.ValueKind == JsonValueKind.Array)
                {
                    var idx = 0;
                    var resolved = false;
                    foreach (var item in preArr.EnumerateArray())
                    {
                        if (idx == pageIndex && item.ValueKind == JsonValueKind.String)
                        {
                            var p = item.GetString();
                            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                            {
                                renderImagePath = p;
                                resolved = true;
                            }
                            break;
                        }
                        idx++;
                    }
                    if (resolved) break;
                }
            }

            var usingPreprocessedImage = !renderImagePath.Equals(scanImagePath, StringComparison.OrdinalIgnoreCase);
            var baseBmp = !usingPreprocessedImage && cachedScanBmp is not null
                ? cachedScanBmp
                : LoadBitmapNoLock(renderImagePath);
            if (baseBmp is null)
                return new PreparedAgentPhotoData(true, false, "Could not load page image for Agent Photo overlay.", cachedScanBmp, [], 0);

            var preprocessOrientDeg = 0;
            if (root.TryGetProperty("pagePreprocessOrientations", out var ppoArr) && ppoArr.ValueKind == JsonValueKind.Array)
            {
                var pIdxCur = 0;
                foreach (var el in ppoArr.EnumerateArray())
                {
                    if (pIdxCur == pageIndex && el.TryGetInt32(out var dVal) && dVal is 90 or 180 or 270)
                    {
                        preprocessOrientDeg = dVal;
                        break;
                    }
                    pIdxCur++;
                }
            }
            if (preprocessOrientDeg == 0 && root.TryGetProperty("preprocessing", out var prepArr) && prepArr.ValueKind == JsonValueKind.Array)
            {
                var pIdxCur = 0;
                foreach (var el in prepArr.EnumerateArray())
                {
                    if (pIdxCur == pageIndex && el.ValueKind == JsonValueKind.Object &&
                        el.TryGetProperty("ori_label", out var olEl) &&
                        int.TryParse(olEl.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOri) &&
                        parsedOri is 90 or 180 or 270)
                    {
                        preprocessOrientDeg = parsedOri;
                        break;
                    }
                    pIdxCur++;
                }
            }

            var regionsToDraw = new List<AgentPhotoRegionData>();
            var pageOrientDeg = 0;
            if (root.TryGetProperty("agentRegions", out var regArr) && regArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in regArr.EnumerateArray())
                {
                    if (r.ValueKind != JsonValueKind.Object) continue;
                    var hasRegion = r.TryGetProperty("hasRegion", out var hr) && hr.ValueKind == JsonValueKind.True;
                    if (!hasRegion) continue;
                    var pIdx = r.TryGetProperty("pageIndex", out var pi) && pi.TryGetInt32(out var piVal) ? piVal : 0;
                    if (pIdx != pageIndex) continue;

                    var deg = r.TryGetProperty("detectedOrientationDeg", out var dEl) && dEl.TryGetInt32(out var dVal) ? dVal : 0;
                    if (deg != 0 && pageOrientDeg == 0) pageOrientDeg = deg;
                    if (preprocessOrientDeg == 0 && r.TryGetProperty("preprocessOrientationDeg", out var poEl) && poEl.TryGetInt32(out var poVal) && poVal is 90 or 180 or 270)
                        preprocessOrientDeg = poVal;

                    var name = r.TryGetProperty("agentName", out var nm) ? (nm.GetString() ?? "agent") : "agent";
                    var x1 = r.TryGetProperty("x1", out var x1e) ? x1e.GetDouble() : 0.0;
                    var y1 = r.TryGetProperty("y1", out var y1e) ? y1e.GetDouble() : 0.0;
                    var x2 = r.TryGetProperty("x2", out var x2e) ? x2e.GetDouble() : 0.0;
                    var y2 = r.TryGetProperty("y2", out var y2e) ? y2e.GetDouble() : 0.0;
                    var passed = !r.TryGetProperty("passed", out var pe) || pe.ValueKind != JsonValueKind.False;
                    var isMod = r.TryGetProperty("isModified", out var me) && me.ValueKind == JsonValueKind.True;
                    regionsToDraw.Add(new AgentPhotoRegionData(name, x1, y1, x2, y2, passed, isMod, deg));
                }
            }

            // If p2 image is missing and we fell back to raw original photo, rotate raw image to match p2 upright orientation
            var rawFallbackRotate = !usingPreprocessedImage && preprocessOrientDeg is 90 or 180 or 270
                ? (preprocessOrientDeg == 90 ? 270 : (preprocessOrientDeg == 270 ? 90 : 180))
                : 0;
            return new PreparedAgentPhotoData(true, false, null, baseBmp, regionsToDraw, pageOrientDeg, rawFallbackRotate);
        }
        catch (Exception ex)
        {
            return new PreparedAgentPhotoData(true, false, "Agent Photo render fallback: " + ex.Message, cachedScanBmp, [], 0);
        }
    }

    private void ApplyPreparedAgentPhoto(PreparedAgentPhotoData prepared, int pageIndex)
    {
        try
        {
            if (!prepared.HasImage)
            {
                AgentPhotoSource = null;
                AgentPhotoStatusText = "No scan image selected.";
                return;
            }
            if (prepared.MissingHandoff)
            {
                AgentPhotoSource = ScanImageSource ?? prepared.BaseBitmap;
                AgentPhotoStatusText = "Agent zones not generated yet — run InvoiceVision OCR or click Open in InvoiceVision to Edit.";
                return;
            }
            if (!string.IsNullOrWhiteSpace(prepared.ErrorMessage) || prepared.BaseBitmap is not BitmapSource baseBmp)
            {
                AgentPhotoSource = ScanImageSource ?? prepared.BaseBitmap;
                AgentPhotoStatusText = prepared.ErrorMessage ?? "Could not load page image for Agent Photo overlay.";
                return;
            }

            var rawFallbackRot = ((prepared.RawFallbackRotateDeg % 360) + 360) % 360;
            BitmapSource workingBmp = rawFallbackRot != 0
                ? new TransformedBitmap(baseBmp, new RotateTransform(rawFallbackRot))
                : baseBmp;
            var rotNorm = ((prepared.PageOrientDeg % 360) + 360) % 360;
            BitmapSource uprightBmp = rotNorm != 0
                ? new TransformedBitmap(workingBmp, new RotateTransform(rotNorm))
                : workingBmp;

            var maxDim = Math.Max(1, Math.Max(uprightBmp.PixelWidth, uprightBmp.PixelHeight));
            var scale = Math.Min(1.0, 2400.0 / maxDim);
            var outW = Math.Max(64, (int)Math.Round(uprightBmp.PixelWidth * scale));
            var outH = Math.Max(64, (int)Math.Round(uprightBmp.PixelHeight * scale));

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(uprightBmp, new Rect(0, 0, outW, outH));
                var placedPills = new List<Rect>();
                var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

                foreach (var reg in prepared.Regions)
                {
                    var deg = ((reg.OrientDeg % 360) + 360) % 360;
                    double ux1, uy1, ux2, uy2;
                    if (deg == 90)
                        (ux1, uy1, ux2, uy2) = (1.0 - reg.Y2, reg.X1, 1.0 - reg.Y1, reg.X2);
                    else if (deg == 180)
                        (ux1, uy1, ux2, uy2) = (1.0 - reg.X2, 1.0 - reg.Y2, 1.0 - reg.X1, 1.0 - reg.Y1);
                    else if (deg == 270)
                        (ux1, uy1, ux2, uy2) = (reg.Y1, 1.0 - reg.X2, reg.Y2, 1.0 - reg.X1);
                    else
                        (ux1, uy1, ux2, uy2) = (reg.X1, reg.Y1, reg.X2, reg.Y2);

                    var px1 = Math.Clamp(ux1, 0.0, 1.0) * outW;
                    var py1 = Math.Clamp(uy1, 0.0, 1.0) * outH;
                    var px2 = Math.Clamp(ux2, 0.0, 1.0) * outW;
                    var py2 = Math.Clamp(uy2, 0.0, 1.0) * outH;
                    if (px2 - px1 < 4 || py2 - py1 < 4) continue;

                    var col = reg.IsModified
                        ? Color.FromRgb(217, 119, 6)
                        : (reg.Passed ? Color.FromRgb(22, 163, 74) : Color.FromRgb(220, 38, 38));
                    var fillBrush = new SolidColorBrush(Color.FromArgb(26, col.R, col.G, col.B));
                    fillBrush.Freeze();
                    var strokeBrush = new SolidColorBrush(col);
                    strokeBrush.Freeze();
                    var pen = new Pen(strokeBrush, 2.2);
                    pen.Freeze();

                    dc.DrawRectangle(fillBrush, pen, new Rect(px1, py1, px2 - px1, py2 - py1));

                    var ft = new FormattedText(reg.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11.5, Brushes.White, 1.0);
                    var pillW = ft.Width + 10.0;
                    var pillH = ft.Height + 4.0;
                    var lx = Math.Clamp(px1 + 2.0, 2.0, Math.Max(2.0, outW - pillW - 2.0));
                    var ly = Math.Max(2.0, py1 - pillH - 1.0);
                    for (var attempt = 0; attempt < 10; attempt++)
                    {
                        var cand = new Rect(lx, ly, pillW, pillH);
                        if (!placedPills.Any(p => p.IntersectsWith(cand))) break;
                        ly = Math.Clamp(ly + pillH + 2.0, 2.0, Math.Max(2.0, outH - pillH - 2.0));
                    }
                    var pillRect = new Rect(lx, ly, pillW, pillH);
                    placedPills.Add(pillRect);
                    dc.DrawRoundedRectangle(strokeBrush, null, pillRect, 3.0, 3.0);
                    dc.DrawText(ft, new Point(lx + 5.0, ly + 2.0));
                }
            }

            var rtb = new RenderTargetBitmap(outW, outH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            AgentPhotoSource = rtb;
            AgentPhotoStatusText = prepared.Regions.Count > 0
                ? $"Page {pageIndex + 1}: {prepared.Regions.Count} agent zones rendered (upright {rotNorm}°). Use Open in InvoiceVision to adjust boxes."
                : $"Page {pageIndex + 1}: 0 agent zones on this page (upright {rotNorm}°). Click Open in InvoiceVision to draw/edit zones.";
        }
        catch (Exception ex)
        {
            AgentPhotoSource = ScanImageSource ?? prepared.BaseBitmap;
            AgentPhotoStatusText = "Agent Photo render fallback: " + ex.Message;
        }
    }

    internal static ImageSource? LoadBitmapNoLock(string path, int maxDecodeWidth = 1800)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decodeWidth = 0;
            var exifRotate = Rotation.Rotate0;
            try
            {
                var probe = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                if (probe.Frames.Count > 0)
                {
                    if (maxDecodeWidth > 0 && probe.Frames[0].PixelWidth > maxDecodeWidth)
                        decodeWidth = maxDecodeWidth;
                    if (probe.Frames[0].Metadata is BitmapMetadata meta &&
                        meta.ContainsQuery("System.Photo.Orientation") &&
                        meta.GetQuery("System.Photo.Orientation") is ushort orientVal)
                    {
                        exifRotate = orientVal switch
                        {
                            3 => Rotation.Rotate180,
                            6 => Rotation.Rotate90,
                            8 => Rotation.Rotate270,
                            _ => Rotation.Rotate0
                        };
                    }
                }
            }
            catch { /* Fall back to full decode if header probe is unsupported. */ }
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0)
                bitmap.DecodePixelWidth = decodeWidth;
            if (exifRotate != Rotation.Rotate0)
                bitmap.Rotation = exifRotate;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }

    private void LinkCheckedScans()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return;
        var checkedIds = Queue.Where(x => x.IsCheckedForLink).Select(x => x.ScanId).ToArray();
        if (checkedIds.Length < 2) return;
        try
        {
            var msg = _server.LinkMobileInvoiceScans(client.Id, client.FinancialYear, checkedIds);
            StatusText = msg;
            Refresh();
        }
        catch (Exception ex) { StatusText = "Could not link pages: " + ex.Message; }
    }

    private void AutoLinkMultiPage()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return;
        try
        {
            StatusText = _server.AutoLinkMultiPageCandidates(client.Id, client.FinancialYear);
            Refresh();
        }
        catch (Exception ex) { StatusText = "Auto-link failed: " + ex.Message; }
    }

    private void LinkSuggestedGroup()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client || SelectedScan is not { HasMultiPageHint: true } scan) return;
        try
        {
            StatusText = _server.LinkMobileInvoiceScans(client.Id, client.FinancialYear, scan.MultiPageCandidateScanIds);
            Refresh();
        }
        catch (Exception ex) { StatusText = "Could not link suggested pages: " + ex.Message; }
    }

    private void UnlinkSelectedScan()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client || SelectedScan is not { IsMultiPage: true } scan) return;
        try
        {
            StatusText = _server.UnlinkMobileInvoiceScan(client.Id, client.FinancialYear, scan.ScanId);
            Refresh();
        }
        catch (Exception ex) { StatusText = "Could not unlink pages: " + ex.Message; }
    }

    private void RemoveSelectedDuplicate()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client || SelectedScan is null) return;
        try
        {
            var targetScan = SelectedScan;
            _preferredQueueIndex = Queue.IndexOf(targetScan);
            EnsureBatchScopeInitialized(client.Id, client.FinancialYear);
            StatusText = _server.RemoveDuplicateMobileScan(client.Id, client.FinancialYear, targetScan.ScanId);
            BatchRejectedCount++;
            RecordBatchHistory(targetScan, "Rejected", canRestore: true);
            Refresh();
            var dupLabel = !string.IsNullOrWhiteSpace(targetScan.InvoiceNumber) ? $"{targetScan.InvoiceNumber} · {targetScan.Counterparty}" : targetScan.ScanId;
            InvoiceRejected?.Invoke(dupLabel, "Duplicate removed · click ✕ Rejected pill to restore if needed");
        }
        catch (Exception ex) { StatusText = "Could not remove scan: " + ex.Message; }
    }

    private void SendCheckedOrSelectedToBankOcr()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client) return;
        var checkedItems = Queue.Where(x => x.IsCheckedForLink && x.ImagePaths.Count > 0).ToArray();
        var selectedItems = checkedItems.Length > 0
            ? checkedItems
            : (SelectedScan is { ImagePaths.Count: > 0 } ? new[] { SelectedScan } : []);
        if (selectedItems.Length == 0) return;

        var scanIds = selectedItems.Select(x => x.ScanId).ToArray();
        IReadOnlyList<string>? orderedOverride = null;
        var pageEntries = selectedItems
            .SelectMany(scan => scan.ImagePaths
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                .Select(p => (FilePath: p, ScanLabel: string.IsNullOrWhiteSpace(scan.Counterparty) ? scan.ScanId : $"{scan.Counterparty} ({scan.ScanId})")))
            .ToArray();

        if (pageEntries.Length >= 2 &&
            System.Windows.Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            var orderWindow = new BankOcrPageOrderWindow(pageEntries) { Owner = owner };
            if (orderWindow.ShowDialog() != true)
            {
                StatusText = "Cancelled sending pages to Bank OCR.";
                return;
            }
            orderedOverride = orderWindow.OrderedIncludedPaths;
            if (orderedOverride.Count == 0)
            {
                StatusText = "No pages remained selected for Bank OCR.";
                return;
            }
        }

        try
        {
            var result = _server.SendScansToBankOcr(client.Id, client.FinancialYear, scanIds, orderedOverride);
            StatusText = result.Message;
            Refresh();
        }
        catch (Exception ex) { StatusText = "Could not send to Bank OCR: " + ex.Message; }
    }

    private void RefreshAiMemoryBadge()
    {
        var gstin = HeaderFields.FirstOrDefault(x => x.Key.Equals("counterpartyGstin", StringComparison.OrdinalIgnoreCase))?.SelectedValue;
        var mem = MobileSupplierMemoryStore.GetSupplierSummary(gstin);
        var baseBadge = mem.Found
            ? $"AI Memory Active: {mem.CanonicalName} ({mem.ConfirmedCount} confirmed bill(s), {mem.HsnRateCount} HSN rule(s), pref: {(string.IsNullOrWhiteSpace(mem.PreferredRecognitionMode) ? "Accounting Invoice" : mem.PreferredRecognitionMode)})"
            : "AI Memory: new supplier — confirming or clicking 'Teach AI' learns rules in 1 shot.";
        var pendingLabels = MobileSupplierMemoryStore.ExtractPendingLearnedLabels(SelectedScan?.PayloadJson)
            .Where(p => !MobileSupplierMemoryStore.IsConflictingCanonicalOwner(p.LabelText, p.AgentName, out _))
            .ToList();
        AiMemoryBadgeText = pendingLabels.Count > 0
            ? $"{baseBadge} · Pending AI labels ({pendingLabels.Count}): {string.Join(", ", pendingLabels.Select(p => p.LabelText))} (saved on Confirm)"
            : baseBadge;
    }

    private void TeachSelectedSupplierMemory()
    {
        if (SelectedScan is not { } scan || HeaderFields.Count == 0) return;
        if (!CanConfirmCurrent())
        {
            StatusText = "Cannot teach AI memory until all verification errors are resolved and Confirm is enabled.";
            return;
        }
        try
        {
            var mapped = BuildMappedResult(scan);
            var msg = MobileSupplierMemoryStore.RecordConfirmedInvoice(scan, mapped, _clientContext.CurrentClient?.Gstin);
            RefreshAiMemoryBadge();
            StatusText = msg;
        }
        catch (Exception ex)
        {
            StatusText = "Could not update AI Memory: " + ex.Message;
        }
    }

    private async Task AnalyzeSelectedWithAiAsync()
    {
        if (SelectedScan is not { } scan || _clientContext.CurrentClient is not { } client || IsAiAnalyzing) return;
        IsAiAnalyzing = true;
        AiAnalysisVerdictText = "Offline AI Analyst · Running GST audit & local Qwen3-VL-4B summary...";
        AiAnalysisBodyText = "Inspecting GSTIN checksums, state codes, tax slabs, Accounting-vs-Inventory posting mode, supplier memory, and OCR text...";
        AiAnalysisVisibility = Visibility.Visible;
        try
        {
            var mapped = BuildMappedResult(scan);
            var root = JsonNode.Parse(scan.PayloadJson)?.AsObject();
            var sellerName = root?["seller"]?["name"]?.ToString() ?? (mapped.Direction.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? client.ClientName : mapped.CounterpartyName);
            var sellerGstin = root?["seller"]?["gstin"]?.ToString() ?? (mapped.Direction.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? client.Gstin : mapped.CounterpartyGstin);
            var buyerName = root?["buyer"]?["name"]?.ToString() ?? (mapped.Direction.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ? client.ClientName : mapped.CounterpartyName);
            var buyerGstin = root?["buyer"]?["gstin"]?.ToString() ?? (mapped.Direction.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ? client.Gstin : mapped.CounterpartyGstin);

            var analysis = await InvoiceOcrChildBridge.AnalyzeForPhoneLinkAsync(
                scan, mapped, client, sellerName, sellerGstin, buyerName, buyerGstin,
                useLlm: true, CancellationToken.None).ConfigureAwait(true);

            AiAnalysisVerdictText = $"AI Analyst · {analysis.Verdict} · {analysis.LlmEngineUsed} ({analysis.ElapsedSec:0.0}s)";
            var sb = new System.Text.StringBuilder();
            if (!string.IsNullOrWhiteSpace(analysis.PostingPreview))
                sb.AppendLine("Posting Preview: " + analysis.PostingPreview);
            if (!string.IsNullOrWhiteSpace(analysis.SupplierMemoryStatus))
                sb.AppendLine("Self-Learning Memory: " + analysis.SupplierMemoryStatus);
            if (!string.IsNullOrWhiteSpace(analysis.LlmExplanation))
            {
                sb.AppendLine();
                sb.AppendLine("AI Explanation:");
                sb.AppendLine(analysis.LlmExplanation);
            }
            if (analysis.Findings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Audit Checks:");
                foreach (var f in analysis.Findings) sb.AppendLine(" • " + f);
            }
            if (analysis.Recommendations.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Recommendations:");
                foreach (var rec in analysis.Recommendations) sb.AppendLine(" → " + rec);
            }
            AiAnalysisBodyText = sb.ToString().Trim();
            StatusText = analysis.Summary;
        }
        catch (Exception ex)
        {
            AiAnalysisVerdictText = "AI Analyst · Error";
            AiAnalysisBodyText = ex.Message;
            StatusText = "AI analysis failed: " + ex.Message;
        }
        finally
        {
            IsAiAnalyzing = false;
        }
    }

    private void ImportLocalPhotos()
    {
        if (_server is null || _clientContext.CurrentClient is not { } client)
        {
            StatusText = "Select an active Client/FY before importing invoice photos.";
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select invoice photos or PDFs to import into Mobile Link queue",
            Multiselect = true,
            Filter = "Invoice images & PDFs|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tif;*.tiff;*.pdf|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true || dialog.FileNames.Length == 0) return;
        try
        {
            var (_, _, msg) = _server.ImportLocalInvoicePhotos(
                client.Id, client.FinancialYear, dialog.FileNames, VerifiedRecognitionMode, triggerOcr: true);
            Refresh();
            StatusText = msg;
        }
        catch (Exception ex)
        {
            StatusText = "Local photo import failed: " + ex.Message;
        }
    }

    private async Task RefreshComputeSystemStatusAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _computeRefreshInFlight, 1, 0) != 0)
            return;
        try
        {
            var status = await InvoiceOcrChildBridge.GetComputeSystemStatusAsync().ConfigureAwait(false);
            if (_disposed) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            void Apply()
            {
                if (_disposed) return;
                IsRemoteGpuActive = status.IsRemoteGpu;
                _remoteGpuParallelSlots = status.IsRemoteGpu ? Math.Clamp(status.OcrParallelSlots, 1, 8) : 1;
                ComputeSystemBadgeText = status.BadgeText;
                ComputeSystemSpecsText = status.SpecsText;
            }
            if (dispatcher is null || dispatcher.CheckAccess()) Apply();
            else _ = dispatcher.BeginInvoke(new Action(Apply), DispatcherPriority.Background);
        }
        catch { /* Hardware probe is advisory UI state only. */ }
        finally
        {
            Interlocked.Exchange(ref _computeRefreshInFlight, 0);
        }
    }

    private void UpdateQueueTimingEstimates()
    {
        if (_disposed)
        {
            if (_timingTimer.IsEnabled) _timingTimer.Stop();
            return;
        }
        var completed = Queue
            .Where(x => x.DocumentOcrState.Equals("Ready", StringComparison.OrdinalIgnoreCase) && x.DocumentOcrElapsedSeconds is > 1.0)
            .ToArray();
        var avgSecPerPage = _isRemoteGpuActive ? 28.0 : 120.0;
        if (completed.Length > 0)
        {
            var totalPages = completed.Sum(x => Math.Max(1, x.PageCount));
            var totalSec = completed.Sum(x => x.DocumentOcrElapsedSeconds ?? 0.0);
            if (totalPages > 0 && totalSec > 1.0)
                avgSecPerPage = Math.Clamp(totalSec / totalPages, 5.0, 900.0);
        }

        var maxWorkers = _isRemoteGpuActive ? Math.Clamp(_remoteGpuParallelSlots, 1, 8) : 1;
        var processing = Queue
            .Where(x => x.DocumentOcrState.Equals("Processing", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var p in processing)
        {
            var estTotal = Math.Max(8.0, avgSecPerPage * Math.Max(1, p.PageCount));
            var elapsed = p.DocumentOcrStartedUtc.HasValue
                ? Math.Max(0.0, (DateTime.UtcNow - p.DocumentOcrStartedUtc.Value).TotalSeconds)
                : 0.0;
            p.EstimatedTotalSeconds = estTotal;
            p.EstimatedRemainingSeconds = Math.Max(2.0, estTotal - elapsed);
            p.RaiseTimingChanged();
        }

        var slotFinish = new double[maxWorkers];
        for (var i = 0; i < Math.Min(maxWorkers, processing.Length); i++)
            slotFinish[i] = processing[i].EstimatedRemainingSeconds ?? 0.0;

        var pending = Queue
            .Where(x => x.DocumentOcrState.Equals("Pending", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var item in pending)
        {
            Array.Sort(slotFinish);
            var itemDur = Math.Max(8.0, avgSecPerPage * Math.Max(1, item.PageCount));
            var estFinishFromNow = slotFinish[0] + itemDur;
            slotFinish[0] = estFinishFromNow;
            item.EstimatedTotalSeconds = itemDur;
            item.EstimatedRemainingSeconds = estFinishFromNow;
            item.RaiseTimingChanged();
        }

        var anyActive = processing.Length > 0 || pending.Length > 0;
        UpdateQueueStateMetadata();
        if (anyActive)
        {
            if (!_timingTimer.IsEnabled) _timingTimer.Start();
        }
        else if (_timingTimer.IsEnabled)
        {
            _timingTimer.Stop();
        }
    }

    private void UpdateQueueStateMetadata()
    {
        var current = SelectedScan;
        var currentIndex = current is not null ? Queue.IndexOf(current) : -1;
        MobileInvoiceQueueItem? nextItem = null;
        if (Queue.Count > 0)
        {
            if (currentIndex >= 0 && currentIndex + 1 < Queue.Count)
                nextItem = Queue[currentIndex + 1];
            else if (currentIndex > 0)
                nextItem = Queue[0];
        }

        var byScanId = new Dictionary<string, MobileInvoiceQueueItem>(Queue.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Queue.Count; i++)
        {
            var item = Queue[i];
            item.QueuePosition = i + 1;
            item.IsCurrentSelection = ReferenceEquals(item, current);
            item.IsNextInLine = ReferenceEquals(item, nextItem);
            if (!string.IsNullOrWhiteSpace(item.ScanId))
                byScanId[item.ScanId] = item;
        }

        // Resolve live #N partner queue position for every DUP IN QUEUE card and validate active link endpoints
        if (HasActiveDuplicateLink &&
            (!byScanId.ContainsKey(_activeDuplicateLinkSourceScanId) || !byScanId.ContainsKey(_activeDuplicateLinkTargetScanId)))
        {
            _activeDuplicateLinkSourceScanId = string.Empty;
            _activeDuplicateLinkTargetScanId = string.Empty;
            NotifyDuplicateLinkProperties();
            DuplicateLinkChanged?.Invoke(this, EventArgs.Empty);
        }

        for (var i = 0; i < Queue.Count; i++)
        {
            var item = Queue[i];
            if (item.IsDuplicateInQueue)
            {
                MobileInvoiceQueueItem? partner = null;
                if (!string.IsNullOrWhiteSpace(item.DuplicateTargetId) &&
                    byScanId.TryGetValue(item.DuplicateTargetId, out var direct) &&
                    !ReferenceEquals(direct, item))
                {
                    partner = direct;
                }
                else
                {
                    partner = ResolveDuplicatePartnerInQueue(item);
                }
                item.DuplicateMatchQueuePosition = partner?.QueuePosition ?? 0;
            }
            else
            {
                item.DuplicateMatchQueuePosition = 0;
            }

            item.IsDuplicateLinkSource = HasActiveDuplicateLink &&
                item.ScanId.Equals(_activeDuplicateLinkSourceScanId, StringComparison.OrdinalIgnoreCase);
            item.IsDuplicateLinkTarget = HasActiveDuplicateLink &&
                item.ScanId.Equals(_activeDuplicateLinkTargetScanId, StringComparison.OrdinalIgnoreCase);
        }
        if (HasActiveDuplicateLink)
            NotifyDuplicateLinkProperties();

        PendingCount = Queue.Count;
        var nextScanning = Queue.Count(x => x.IsScanning);
        var nextReady = Queue.Count(x => x.IsReadyForReview);
        var nextReview = Queue.Count(x => x.NeedsReviewAttention);
        var nextRedErrors = Queue.Count(x => x.IsOcrError || x.IsDuplicate);
        var nextDuplicates = Queue.Count(x => x.IsDuplicate);
        var nextChecked = Queue.Count(x => x.IsCheckedForLink);
        var nextErrors = Queue.Count(x => x.IsOcrError || x.IsDuplicate || x.NeedsReviewAttention);
        var prevScanning = ScanningCount;

        ScanningCount = nextScanning;
        ReadyCount = nextReady;
        ReviewCount = nextReview;
        RedErrorCount = nextRedErrors;
        DuplicateCount = nextDuplicates;
        CheckedCount = nextChecked;
        ErrorCount = nextErrors;
        OnPropertyChanged(nameof(InQueueCount));
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasReviewItems));
        OnPropertyChanged(nameof(HasDuplicates));
        NotifyBatchActionStates();
        if (prevScanning != nextScanning)
            OnPropertyChanged(nameof(HasAnyQueueScanning));

        if (nextItem is not null)
        {
            var desc = string.Join(" · ", new[]
            {
                string.IsNullOrWhiteSpace(nextItem.InvoiceNumber) ? nextItem.ScanId : nextItem.InvoiceNumber,
                nextItem.Counterparty,
                nextItem.InvoiceTotal
            }.Where(s => !string.IsNullOrWhiteSpace(s)));
            NextInLineText = $"Next in line (#{nextItem.QueuePosition}): {desc}";
            HasNextInLine = true;
        }
        else
        {
            NextInLineText = Queue.Count <= 1 ? string.Empty : "End of queue";
            HasNextInLine = false;
        }

        OnPropertyChanged(nameof(QueueSummary));
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        _timingTimer.Stop();
        _mobileLinkRefreshDebounceTimer?.Stop();
        lock (_handoffReloadLock)
        {
            _handoffDebounceTimer?.Stop();
            _handoffPollTimer?.Stop();
            if (_handoffWatcher is not null)
            {
                _handoffWatcher.EnableRaisingEvents = false;
                _handoffWatcher.Dispose();
                _handoffWatcher = null;
            }
        }
        foreach (var item in Queue) item.PropertyChanged -= OnQueueItemPropertyChanged;
        if (_preferences is not null)
            _preferences.SettingChanged -= OnPreferenceSettingChanged;
        if (_server is not null)
        {
            _server.MobileLinkChanged -= OnMobileLinkChanged;
            _server.MobilePresenceChanged -= OnMobilePresenceChanged;
        }
        if (_liveChangeHub is not null)
            _liveChangeHub.Changed -= OnLiveAccountingChanged;
    }

    private void OnLiveAccountingChanged(object? sender, AccountingLiveChange change)
    {
        if (_disposed || _clientContext.CurrentClient is not { } client) return;
        if (change.ClientId != client.Id ||
            !string.Equals(change.FinancialYear, client.FinancialYear, StringComparison.OrdinalIgnoreCase))
            return;
        if (change.Area is not (AccountingLiveArea.Masters or AccountingLiveArea.StockMasters))
            return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            RefreshFromUi();
        else
            _ = dispatcher.BeginInvoke(new Action(RefreshFromUi), DispatcherPriority.Background);
    }

    private void OpenPartyLedgerMapping()
    {
        if (_clientContext.CurrentClient is null || _openPartyLedgerMapping is null) return;
        var module = VerifiedDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;
        _openPartyLedgerMapping(module);
    }

    private void ApplyStockAliasesToLines()
    {
        if (IsAccountingInvoice || Lines.Count == 0) return;
        var prevReconcile = _reconcilingMapping;
        _reconcilingMapping = true;
        try
        {
            foreach (var line in Lines)
                ApplyStockAliasesToLine(line);
        }
        finally
        {
            _reconcilingMapping = prevReconcile;
        }
    }

    private void ApplyStockAliasesToLine(MobileInvoiceLineRow line)
    {
        if (IsAccountingInvoice) return;
        var cleanDesc = AccountingText.CleanWhitespace(line.Description);
        if (string.IsNullOrWhiteSpace(line.StockItem) && cleanDesc.Length > 0 &&
            _stockItemAliasMap.TryGetValue(cleanDesc, out var mappedItem))
        {
            line.StockItem = mappedItem;
        }

        var rawUnit = (line.Unit ?? string.Empty).Trim();
        if (rawUnit.Length > 0)
        {
            var itemKey = AccountingText.CleanWhitespace(
                !string.IsNullOrWhiteSpace(line.StockItem) ? line.StockItem : line.Description).ToUpperInvariant();
            var unitUpper = rawUnit.ToUpperInvariant();
            if (itemKey.Length > 0 && _stockUnitAliasMap.TryGetValue((itemKey, unitUpper), out var itemUnit))
                line.Unit = itemUnit;
            else if (_stockUnitAliasMap.TryGetValue((string.Empty, unitUpper), out var globalUnit))
                line.Unit = globalUnit;
        }
    }

    private static bool IsNoteDocumentType(string? docType)
    {
        var clean = (docType ?? string.Empty).Trim();
        return clean.Equals("Credit Note", StringComparison.OrdinalIgnoreCase) ||
               clean.Equals("Debit Note", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class MobileInvoiceFieldRow : ViewModelBase
{
    private string _selectedValue;
    public MobileInvoiceFieldRow(string key, string label, string value) { Key = key; Label = label; _selectedValue = value; }
    public string Key { get; }
    public string Label { get; }
    public ObservableCollection<string> Candidates { get; } = new();
    public ObservableCollection<MobileInvoiceCandidate> CandidateDetails { get; } = new();
    public string SelectedValue { get => _selectedValue; set { if (SetProperty(ref _selectedValue, value ?? string.Empty)) OnPropertyChanged(nameof(RelationshipText)); } }
    public string RelationshipText => CandidateDetails.FirstOrDefault(x => x.Value.Equals(SelectedValue, StringComparison.OrdinalIgnoreCase)) is { } c ? $"{c.Label} · {c.Source} · {c.Confidence}%" : "Manual value · confirm to keep this mapping";
    public void AddCandidate(string value, string label, string source, int confidence)
    {
        value = (value ?? string.Empty).Trim(); if (value.Length == 0) return;
        if (!Candidates.Any(x => x.Equals(value, StringComparison.OrdinalIgnoreCase))) Candidates.Add(value);
        if (!CandidateDetails.Any(x => x.Value.Equals(value, StringComparison.OrdinalIgnoreCase) && x.Label.Equals(label, StringComparison.OrdinalIgnoreCase)))
            CandidateDetails.Add(new MobileInvoiceCandidate(label, value, source, confidence));
        OnPropertyChanged(nameof(RelationshipText));
    }
}

public sealed record MobileInvoiceCandidate(string Label, string Value, string Source, int Confidence);

public sealed class MobileInvoiceLineRow : ViewModelBase
{
    private string _description="",_hsnSac="",_quantity="",_unit="",_rate="",_discount="",_taxable="",_gstRate="",_cgst="",_sgst="",_igst="",_cess="",_lineTotal="",_stockItem="",_ledger="";
    public string Description{get=>_description;set=>SetProperty(ref _description,value??"");} public string HsnSac{get=>_hsnSac;set=>SetProperty(ref _hsnSac,value??"");}
    public string Quantity{get=>_quantity;set=>SetProperty(ref _quantity,value??"");} public string Unit{get=>_unit;set=>SetProperty(ref _unit,value??"");} public string Rate{get=>_rate;set=>SetProperty(ref _rate,value??"");}
    public string Discount{get=>_discount;set=>SetProperty(ref _discount,value??"");} public string Taxable{get=>_taxable;set=>SetProperty(ref _taxable,value??"");} public string GstRate{get=>_gstRate;set=>SetProperty(ref _gstRate,MobileInvoiceGstRateTranslator.Translate(value));}
    public string Cgst{get=>_cgst;set=>SetProperty(ref _cgst,value??"");} public string Sgst{get=>_sgst;set=>SetProperty(ref _sgst,value??"");} public string Igst{get=>_igst;set=>SetProperty(ref _igst,value??"");}
    public string Cess{get=>_cess;set=>SetProperty(ref _cess,value??"");} public string LineTotal{get=>_lineTotal;set=>SetProperty(ref _lineTotal,value??"");} public string StockItem{get=>_stockItem;set=>SetProperty(ref _stockItem,value??"");}
    public string Ledger{get=>_ledger;set=>SetProperty(ref _ledger,value??"");}
}

public sealed record MobileInvoiceTaxSlabRow(decimal GstRate, decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst, string Status)
{
    public string GstRateDisplay => GstRate.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "%";
}

// R92 R2: Numeric-format translator at the OCR -> Mobile Link mapping boundary only.
// Keep recognition, invoice party/direction, GST slab classification and source evidence unchanged.
// The source OCR text is still retained in the original document evidence/payload.
internal static class MobileInvoiceGstRateTranslator
{
    public static string Translate(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (!text.EndsWith('%')) return text;
        var number = text[..^1].Trim();
        return decimal.TryParse(number,
            System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out _)
            ? number : text;
    }
}

internal static class MobileLinkCollectionExtensions
{
    public static void ReplaceWith(this ObservableCollection<string> target, IEnumerable<string> source)
    {
        target.Clear(); foreach (var item in source) target.Add(item);
    }
}

public sealed record MobileBatchActionRecord(
    string ScanId,
    string InvoiceNumber,
    string Counterparty,
    string InvoiceTotal,
    string ActionKind,
    string TimestampText,
    bool CanRestore)
{
    public string SummaryText =>
        string.Join(" · ", new[] { InvoiceNumber, Counterparty, string.IsNullOrWhiteSpace(InvoiceTotal) ? string.Empty : $"₹{InvoiceTotal}" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
}
