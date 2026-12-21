using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Branches;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Infrastructure.Branches;

namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed record BranchLedgerPickerItem(string Name, string ParentGroup);

public sealed class BranchTransactionRowViewModel : INotifyPropertyChanged
{
    private readonly Action<BranchTransactionRowViewModel>? _onSelectionChanged;
    private bool _isSelected;

    public InterBranchLinkRecord Link { get; }
    public InterBranchTallySyncStatus? TallySync { get; }

    public BranchTransactionRowViewModel(
        InterBranchLinkRecord link,
        InterBranchTallySyncStatus? tallySync = null,
        bool isSelected = false,
        Action<BranchTransactionRowViewModel>? onSelectionChanged = null)
    {
        Link = link;
        TallySync = tallySync;
        _isSelected = isSelected;
        _onSelectionChanged = onSelectionChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            _onSelectionChanged?.Invoke(this);
        }
    }

    public void SetSelectedSilent(bool value)
    {
        if (_isSelected == value) return;
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }

    public long Id => Link.Id;
    public DateTime TransactionDate => Link.TransactionDate;
    public string DateText => Link.TransactionDate.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public string KindLabel => Link.Kind switch
    {
        InterBranchTransactionKind.BankTransfer => "Bank Transfer",
        InterBranchTransactionKind.BankPayment => "Bank Payment",
        InterBranchTransactionKind.BankReceipt => "Bank Receipt",
        InterBranchTransactionKind.CashPayment => "Cash Payment",
        InterBranchTransactionKind.CashReceipt => "Cash Receipt",
        InterBranchTransactionKind.Journal => "Journal",
        _ => Link.Kind.ToString()
    };
    public string SourceBranchName => Link.SourceBranchName;
    public string TargetBranchName => Link.TargetBranchName;
    public string FlowLabel => $"{Link.SourceBranchName} → {Link.TargetBranchName}";
    public string SourceAccountOrVoucher => Link.SourceAccountOrVoucher;
    public string SourceLedgerDisplay => $"{Link.SourceDrCr} • {Link.SourceLedgerName}";
    public string CounterpartDisplay => Link.Status switch
    {
        InterBranchMatchStatus.AutoMatchedBankTransfer => Link.CounterpartLedgerName.Length > 0 ? Link.CounterpartLedgerName : "Matched Bank A/c",
        InterBranchMatchStatus.CounterpartJournalCreated => $"{Link.CounterpartLedgerName} ({Link.CounterpartJournalNumber})",
        InterBranchMatchStatus.CounterpartDrifted => $"⚠ Drifted • {Link.CounterpartLedgerName} ({Link.CounterpartJournalNumber})",
        InterBranchMatchStatus.SourceUnmappedOrphan => $"⚠ Orphan • {Link.CounterpartJournalNumber}",
        _ => "— Select counterpart —"
    };
    public decimal Amount => Link.Amount;
    public string AmountText => FormatInr(Link.Amount);
    public string ReferenceNumber => Link.ReferenceNumber;
    public string Narration => Link.Narration;
    public string StatusLabel => Link.Status switch
    {
        InterBranchMatchStatus.AutoMatchedBankTransfer => "Bank Transfer Matched",
        InterBranchMatchStatus.CounterpartJournalCreated => "Journal Created",
        InterBranchMatchStatus.CounterpartDrifted => "Counterpart Drifted",
        InterBranchMatchStatus.SourceUnmappedOrphan => "Source Unmapped",
        _ => "Pending Counterpart"
    };
    public string StatusCategory => Link.Status switch
    {
        InterBranchMatchStatus.AutoMatchedBankTransfer => "Matched",
        InterBranchMatchStatus.CounterpartJournalCreated => "Journal",
        InterBranchMatchStatus.CounterpartDrifted => "Attention",
        InterBranchMatchStatus.SourceUnmappedOrphan => "Attention",
        _ => "Pending"
    };
    public string TallySyncLabel => Link.Status switch
    {
        InterBranchMatchStatus.AutoMatchedBankTransfer => "Auto-Matched",
        InterBranchMatchStatus.CounterpartJournalCreated or InterBranchMatchStatus.CounterpartDrifted or InterBranchMatchStatus.SourceUnmappedOrphan =>
            TallySync?.IsSynced == true ? $"Synced ({TallySync.TallyVoucherNumber})" : "Pending Tally",
        _ => "—"
    };
    public string TallySyncCategory => Link.Status switch
    {
        InterBranchMatchStatus.AutoMatchedBankTransfer => "Matched",
        InterBranchMatchStatus.CounterpartJournalCreated or InterBranchMatchStatus.CounterpartDrifted or InterBranchMatchStatus.SourceUnmappedOrphan =>
            TallySync?.IsSynced == true ? "Synced" : "PendingTally",
        _ => "None"
    };
    public string TallySyncToolTip => TallySync?.IsSynced == true
        ? $"Tally {TallySync.TallyVoucherType} #{TallySync.TallyVoucherNumber} (Master ID: {TallySync.TallyMasterId})"
        : "Counterpart voucher is saved in AAH Books and not yet synced to Tally.";
    public string MatchReason => Link.MatchReason;
    public bool HasCounterpartJournal =>
        Link.CounterpartJournalId is > 0 &&
        Link.Status is InterBranchMatchStatus.CounterpartJournalCreated or InterBranchMatchStatus.CounterpartDrifted or InterBranchMatchStatus.SourceUnmappedOrphan;
    public bool CanMapCounterpart => Link.Status != InterBranchMatchStatus.AutoMatchedBankTransfer;
    public bool IsJournalCreated => Link.Status == InterBranchMatchStatus.CounterpartJournalCreated;
    public bool IsOrphanOrDrifted => Link.Status is InterBranchMatchStatus.SourceUnmappedOrphan or InterBranchMatchStatus.CounterpartDrifted;
    public string ActionButtonLabel => Link.Status switch
    {
        InterBranchMatchStatus.CounterpartJournalCreated => "Edit",
        InterBranchMatchStatus.CounterpartDrifted => "Fix Drift",
        InterBranchMatchStatus.SourceUnmappedOrphan => "Unlink",
        _ => "Map Counterpart"
    };
    public string ViewButtonLabel => HasCounterpartJournal
        ? "View Journal"
        : Link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer
            ? "View Match"
            : "View";

    internal static string FormatInr(decimal amount) =>
        "₹" + amount.ToString("N2", CultureInfo.GetCultureInfo("en-IN"));

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class BranchMirrorCardViewModel
{
    public string Title { get; init; } = string.Empty;
    public string BranchLedgerText { get; init; } = string.Empty;
    public string SiblingLedgerText { get; init; } = string.Empty;
    public string VarianceText { get; init; } = string.Empty;
    public bool IsBalanced { get; init; }
}

public sealed class JournalPreviewLineViewModel
{
    public string DrCr { get; init; } = string.Empty;
    public string LedgerName { get; init; } = string.Empty;
    public string AmountText { get; init; } = string.Empty;
    public string Tag { get; init; } = string.Empty;
}

public sealed class BranchDivisionsViewModel : PageViewModel, IDisposable
{
    private readonly ActiveClientContext _clientContext;
    private readonly BranchDivisionEngine _engine;
    private readonly AccountingLiveChangeHub _liveChangeHub;
    private readonly Func<bool> _canMutate;
    private readonly Action<long, long, string?>? _openBranchJournal;
    private readonly List<BranchTransactionRowViewModel> _allRows = [];
    private readonly List<MasterRecord> _targetLedgerPool = [];
    private readonly HashSet<long> _selectedLinkIds = [];
    private bool _disposed;
    private bool _suppressSelectionCallback;
    private bool _suppressModalSelectionSync;

    private bool _isBusy;
    private string _statusMessage = "Ready";
    private string _familySubtitle = "No multi-branch client active.";
    private string _searchText = string.Empty;
    private string _selectedStatusFilter = "All";
    private string _selectedBranchFilter = "All Branches";
    private string _selectedKindFilter = "All Types";
    private int _totalCount;
    private int _matchedTransferCount;
    private int _pendingCount;
    private int _journalCreatedCount;
    private int _orphanedOrDriftedCount;
    private int _siblingLedgerCount;
    private string _totalAmountText = "₹0.00";
    private string _lastCreatedNotice = string.Empty;

    // Counterpart edit / bulk map modal state
    private bool _isCounterpartModalOpen;
    private InterBranchLinkRecord? _editingLink;
    private List<InterBranchLinkRecord> _bulkEditingLinks = [];
    private bool _isBulkMappingModal;
    private string _modalTitle = "Map Counterpart Journal";
    private string _modalSourceSummary = string.Empty;
    private string _modalTargetBranchName = string.Empty;
    private string _modalMirrorLedgerName = string.Empty;
    private string _modalMirrorSide = "Cr";
    private string _modalCounterpartSide = "Dr";
    private string _modalLedgerSearch = string.Empty;
    private string _modalSelectedLedgerName = string.Empty;
    private bool _modalCreateNewLedger;
    private string _modalNewLedgerName = string.Empty;
    private string _modalNewLedgerGroup = "Sundry Creditors";
    private DateTime _modalVoucherDate = DateTime.Today;
    private string _modalNarration = string.Empty;
    private string _modalError = string.Empty;
    private bool _modalCanUnlink;
    private bool _modalApplyToSimilarRows;
    private int _modalSimilarPendingCount;

    // View Journal / Detail modal state
    private bool _isViewDetailModalOpen;
    private BranchTransactionRowViewModel? _viewingRow;
    private InterBranchCounterpartDetail? _viewDetail;
    private string _viewModalTitle = "Inter-Branch Transaction Detail";
    private string _viewModalSubtitle = string.Empty;
    private string _viewJournalHeader = string.Empty;
    private string _viewTallySyncBanner = string.Empty;
    private string _viewMatchTransferBanner = string.Empty;
    private string _viewNarration = string.Empty;
    private string _viewMatchReason = string.Empty;

    public BranchDivisionsViewModel(
        ActiveClientContext clientContext,
        BranchDivisionEngine engine,
        AccountingLiveChangeHub liveChangeHub,
        Func<bool> canMutate,
        Action<long, long, string?>? openBranchJournal = null)
        : base("Branch / Divisions", "Auto-created sibling branch ledgers, inter-branch bank transfer matching & counterpart Journals")
    {
        _clientContext = clientContext;
        _engine = engine;
        _liveChangeHub = liveChangeHub;
        _canMutate = canMutate;
        _openBranchJournal = openBranchJournal;

        _clientContext.PropertyChanged += OnClientContextPropertyChanged;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        SetStatusFilterCommand = new ObjectActionCommand(p =>
        {
            if (p is string filter && filter.Length > 0)
            {
                SelectedStatusFilter = filter;
                ApplyFilters();
            }
        });
        OpenMapModalCommand = new ObjectActionCommand(p =>
        {
            if (p is BranchTransactionRowViewModel row)
                OpenCounterpartModal(row);
        });
        OpenViewDetailCommand = new ObjectActionCommand(p =>
        {
            if (p is BranchTransactionRowViewModel row)
                OpenViewDetailModal(row);
        });
        OpenBulkMapModalCommand = new RelayCommand(OpenBulkCounterpartModal, () => CanBulkMapSelected);
        SelectAllPendingCommand = new RelayCommand(SelectAllFilteredPending, () => FilteredRows.Any(r => r.CanMapCounterpart));
        ClearSelectionCommand = new RelayCommand(ClearRowSelection, () => SelectedCount > 0);
        CloseModalCommand = new RelayCommand(CloseCounterpartModal);
        CloseViewDetailCommand = new RelayCommand(CloseViewDetailModal);
        OpenInBranchJournalCommand = new RelayCommand(OpenViewingVoucherInBranchJournal, () => CanOpenInBranchJournal);
        OpenEditFromViewDetailCommand = new RelayCommand(SwitchFromViewToEditModal, () => CanEditFromViewDetail);
        SaveCounterpartCommand = new AsyncRelayCommand(SaveCounterpartAsync, () => !IsBusy && (_editingLink is not null || _isBulkMappingModal));
        UnlinkCounterpartCommand = new AsyncRelayCommand(UnlinkCounterpartAsync, () => !IsBusy && _editingLink is not null && !_isBulkMappingModal && ModalCanUnlink);
    }

    public ObservableCollection<BranchTransactionRowViewModel> FilteredRows { get; } = [];
    public ObservableCollection<BranchMirrorCardViewModel> MirrorCards { get; } = [];
    public ObservableCollection<string> BranchFilterOptions { get; } = ["All Branches"];
    public ObservableCollection<string> KindFilterOptions { get; } = ["All Types", "Bank Transfer", "Bank Payment", "Bank Receipt", "Cash Payment", "Cash Receipt", "Journal"];
    public ObservableCollection<BranchLedgerPickerItem> ModalLedgerOptions { get; } = [];
    public ObservableCollection<string> ModalGroupOptions { get; } = [];
    public ObservableCollection<JournalPreviewLineViewModel> ModalJournalPreviewLines { get; } = [];
    public ObservableCollection<JournalPreviewLineViewModel> ViewJournalLines { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand SetStatusFilterCommand { get; }
    public ICommand OpenMapModalCommand { get; }
    public ICommand OpenViewDetailCommand { get; }
    public ICommand OpenBulkMapModalCommand { get; }
    public ICommand SelectAllPendingCommand { get; }
    public ICommand ClearSelectionCommand { get; }
    public ICommand CloseModalCommand { get; }
    public ICommand CloseViewDetailCommand { get; }
    public ICommand OpenInBranchJournalCommand { get; }
    public ICommand OpenEditFromViewDetailCommand { get; }
    public ICommand SaveCounterpartCommand { get; }
    public ICommand UnlinkCounterpartCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                (RefreshCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                (SaveCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNotBusy => !IsBusy;
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string FamilySubtitle { get => _familySubtitle; private set => SetProperty(ref _familySubtitle, value); }
    public string LastCreatedNotice { get => _lastCreatedNotice; private set => SetProperty(ref _lastCreatedNotice, value); }
    public bool HasCreatedNotice => !string.IsNullOrWhiteSpace(LastCreatedNotice);

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? string.Empty))
                ApplyFilters();
        }
    }

    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
            {
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterPending));
                OnPropertyChanged(nameof(IsFilterMatched));
                OnPropertyChanged(nameof(IsFilterJournal));
                OnPropertyChanged(nameof(IsFilterAttention));
            }
        }
    }

    public bool IsFilterAll => SelectedStatusFilter == "All";
    public bool IsFilterPending => SelectedStatusFilter == "Pending";
    public bool IsFilterMatched => SelectedStatusFilter == "Matched";
    public bool IsFilterJournal => SelectedStatusFilter == "Journal";
    public bool IsFilterAttention => SelectedStatusFilter == "Attention";

    public string SelectedBranchFilter
    {
        get => _selectedBranchFilter;
        set
        {
            if (SetProperty(ref _selectedBranchFilter, value ?? "All Branches"))
                ApplyFilters();
        }
    }

    public string SelectedKindFilter
    {
        get => _selectedKindFilter;
        set
        {
            if (SetProperty(ref _selectedKindFilter, value ?? "All Types"))
                ApplyFilters();
        }
    }

    public int TotalCount { get => _totalCount; private set => SetProperty(ref _totalCount, value); }
    public int MatchedTransferCount { get => _matchedTransferCount; private set => SetProperty(ref _matchedTransferCount, value); }
    public int PendingCount { get => _pendingCount; private set => SetProperty(ref _pendingCount, value); }
    public int JournalCreatedCount { get => _journalCreatedCount; private set => SetProperty(ref _journalCreatedCount, value); }
    public int OrphanedOrDriftedCount
    {
        get => _orphanedOrDriftedCount;
        private set
        {
            if (SetProperty(ref _orphanedOrDriftedCount, value))
                OnPropertyChanged(nameof(HasOrphanedOrDrifted));
        }
    }
    public bool HasOrphanedOrDrifted => OrphanedOrDriftedCount > 0;
    public int SiblingLedgerCount { get => _siblingLedgerCount; private set => SetProperty(ref _siblingLedgerCount, value); }
    public string TotalAmountText { get => _totalAmountText; private set => SetProperty(ref _totalAmountText, value); }
    public bool HasNoRows => FilteredRows.Count == 0;

    public int SelectedCount => _allRows.Count(r => r.IsSelected);
    public bool HasSelectedRows => SelectedCount > 0;
    public bool CanBulkMapSelected => !IsBusy && SelectedCount > 0 && _allRows.Any(r => r.IsSelected && r.CanMapCounterpart);
    public string BulkMapButtonText => SelectedCount > 0 ? $"Bulk Map Selected ({SelectedCount})" : "Bulk Map Selected";

    public bool IsCounterpartModalOpen { get => _isCounterpartModalOpen; private set => SetProperty(ref _isCounterpartModalOpen, value); }
    public bool IsBulkMappingModal
    {
        get => _isBulkMappingModal;
        private set
        {
            if (SetProperty(ref _isBulkMappingModal, value))
                OnPropertyChanged(nameof(IsSingleMappingModal));
        }
    }
    public bool IsSingleMappingModal => !IsBulkMappingModal;
    public string ModalTitle { get => _modalTitle; private set => SetProperty(ref _modalTitle, value); }
    public string ModalSourceSummary { get => _modalSourceSummary; private set => SetProperty(ref _modalSourceSummary, value); }
    public string ModalTargetBranchName { get => _modalTargetBranchName; private set => SetProperty(ref _modalTargetBranchName, value); }
    public string ModalMirrorLedgerName { get => _modalMirrorLedgerName; private set => SetProperty(ref _modalMirrorLedgerName, value); }
    public string ModalMirrorSide { get => _modalMirrorSide; private set => SetProperty(ref _modalMirrorSide, value); }
    public string ModalCounterpartSide { get => _modalCounterpartSide; private set => SetProperty(ref _modalCounterpartSide, value); }
    public bool ModalCanUnlink
    {
        get => _modalCanUnlink;
        private set
        {
            if (SetProperty(ref _modalCanUnlink, value))
            {
                OnPropertyChanged(nameof(ModalSaveButtonText));
                (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string ModalLedgerSearch
    {
        get => _modalLedgerSearch;
        set
        {
            if (SetProperty(ref _modalLedgerSearch, value ?? string.Empty))
                RefreshModalLedgerDropdown();
        }
    }

    public string ModalSelectedLedgerName
    {
        get => _modalSelectedLedgerName;
        set
        {
            if (_suppressModalSelectionSync) return;
            if (SetProperty(ref _modalSelectedLedgerName, value ?? string.Empty))
                RebuildModalPreview();
        }
    }

    public bool ModalCreateNewLedger
    {
        get => _modalCreateNewLedger;
        set
        {
            if (SetProperty(ref _modalCreateNewLedger, value))
            {
                if (value && string.IsNullOrWhiteSpace(ModalNewLedgerName))
                    ModalNewLedgerName = ModalSelectedLedgerName;
                RebuildModalPreview();
            }
        }
    }

    public string ModalNewLedgerName
    {
        get => _modalNewLedgerName;
        set
        {
            if (SetProperty(ref _modalNewLedgerName, value ?? string.Empty))
                RebuildModalPreview();
        }
    }

    public string ModalNewLedgerGroup
    {
        get => _modalNewLedgerGroup;
        set => SetProperty(ref _modalNewLedgerGroup, value ?? string.Empty);
    }

    public DateTime ModalVoucherDate
    {
        get => _modalVoucherDate;
        set => SetProperty(ref _modalVoucherDate, value);
    }

    public string ModalNarration
    {
        get => _modalNarration;
        set
        {
            if (SetProperty(ref _modalNarration, value ?? string.Empty))
                OnPropertyChanged(nameof(ModalEffectiveNarration));
        }
    }

    public bool ModalApplyToSimilarRows
    {
        get => _modalApplyToSimilarRows;
        set => SetProperty(ref _modalApplyToSimilarRows, value);
    }

    public int ModalSimilarPendingCount
    {
        get => _modalSimilarPendingCount;
        private set
        {
            if (SetProperty(ref _modalSimilarPendingCount, value))
                OnPropertyChanged(nameof(HasModalSimilarRows));
        }
    }
    public bool HasModalSimilarRows => !IsBulkMappingModal && ModalSimilarPendingCount > 0;
    public string ModalSimilarRowsLabel =>
        $"Also apply counterpart ledger to {ModalSimilarPendingCount} other pending row(s) with identical narration";

    public string ModalEffectiveNarration =>
        VoucherBeingPolicyRuntime.ApplyForNewOrUnbound(ModalNarration, "Journal");

    public string ModalError
    {
        get => _modalError;
        private set
        {
            if (SetProperty(ref _modalError, value ?? string.Empty))
                OnPropertyChanged(nameof(HasModalError));
        }
    }

    public bool HasModalError => !string.IsNullOrWhiteSpace(ModalError);
    public string ModalSaveButtonText => IsBulkMappingModal
        ? $"Create / Update {_bulkEditingLinks.Count} Journals"
        : ModalCanUnlink
            ? "Update Counterpart Journal"
            : "Create Counterpart Journal";

    // View Journal / Detail Modal Properties
    public bool IsViewDetailModalOpen
    {
        get => _isViewDetailModalOpen;
        private set => SetProperty(ref _isViewDetailModalOpen, value);
    }
    public string ViewModalTitle { get => _viewModalTitle; private set => SetProperty(ref _viewModalTitle, value); }
    public string ViewModalSubtitle { get => _viewModalSubtitle; private set => SetProperty(ref _viewModalSubtitle, value); }
    public string ViewJournalHeader { get => _viewJournalHeader; private set => SetProperty(ref _viewJournalHeader, value); }
    public string ViewTallySyncBanner { get => _viewTallySyncBanner; private set => SetProperty(ref _viewTallySyncBanner, value); }
    public string ViewMatchTransferBanner { get => _viewMatchTransferBanner; private set => SetProperty(ref _viewMatchTransferBanner, value); }
    public string ViewNarration { get => _viewNarration; private set => SetProperty(ref _viewNarration, value); }
    public string ViewMatchReason { get => _viewMatchReason; private set => SetProperty(ref _viewMatchReason, value); }
    public bool HasViewJournalLines => ViewJournalLines.Count > 0;
    public bool HasViewTallySyncBanner => !string.IsNullOrWhiteSpace(ViewTallySyncBanner);
    public bool HasViewMatchTransferBanner => !string.IsNullOrWhiteSpace(ViewMatchTransferBanner);
    public bool CanOpenInBranchJournal => _openBranchJournal is not null && _viewDetail is { HasJournalVoucher: true, JournalVoucherId: > 0 };
    public bool CanEditFromViewDetail => _viewingRow is { CanMapCounterpart: true };
    public string OpenInBranchJournalButtonText => _viewDetail is { HasJournalVoucher: true }
        ? $"Open in {_viewDetail.Link.TargetBranchName} Journal →"
        : "Open in Branch Journal →";

    public void PrepareForDisplay()
    {
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        var client = _clientContext.CurrentClient;
        if (client is null || client.Id <= 0)
        {
            ClearState("Select a client with branches.");
            return;
        }

        if (IsBusy) return;
        var requestedClientId = client.Id;
        IsBusy = true;
        StatusMessage = "Syncing sibling branch ledgers and inter-branch transactions…";
        try
        {
            var result = await Task.Run(() => _engine.DetectAndSyncInterBranchTransactions(requestedClientId, runBankTransferAutoMatch: true))
                .ConfigureAwait(true);

            if (_clientContext.CurrentClient?.Id != requestedClientId)
                return;

            ApplySyncResult(result);
        }
        catch (Exception ex)
        {
            StatusMessage = "Branch sync failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnClientContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ActiveClientContext.CurrentClient))
            return;

        CloseCounterpartModal();
        CloseViewDetailModal();
        _selectedLinkIds.Clear();

        if (_clientContext.CurrentClient is null)
            ClearState("Select a client with branches.");
        else
            _ = RefreshAsync();
    }

    private void ApplySyncResult(InterBranchSyncResult result)
    {
        _allRows.Clear();
        MirrorCards.Clear();
        BranchFilterOptions.Clear();
        BranchFilterOptions.Add("All Branches");

        if (!result.HasBranches || result.Family is null)
        {
            _selectedLinkIds.Clear();
            ClearState("This client does not have multiple branches configured.");
            return;
        }

        var branchNames = string.Join(", ", result.Family.Branches.Select(b => b.BranchName));
        FamilySubtitle = $"{result.Family.ParentClientName}  •  Branches: {branchNames}  •  FY {result.Family.FinancialYear}";
        foreach (var b in result.Family.Branches)
            BranchFilterOptions.Add(b.BranchName);
        if (!BranchFilterOptions.Contains(SelectedBranchFilter))
            _selectedBranchFilter = "All Branches";
        OnPropertyChanged(nameof(SelectedBranchFilter));

        var validIds = new HashSet<long>(result.Transactions.Select(t => t.Id));
        _selectedLinkIds.RemoveWhere(id => !validIds.Contains(id));

        var tallyMap = result.CounterpartTallySyncByLinkId;
        foreach (var link in result.Transactions)
        {
            InterBranchTallySyncStatus? syncStatus = null;
            if (tallyMap is not null)
                tallyMap.TryGetValue(link.Id, out syncStatus);
            _allRows.Add(new BranchTransactionRowViewModel(
                link,
                syncStatus,
                isSelected: _selectedLinkIds.Contains(link.Id),
                onSelectionChanged: OnRowSelectionChanged));
        }

        TotalCount = result.TotalTransactions;
        MatchedTransferCount = result.AutoMatchedBankTransfers;
        PendingCount = result.PendingCounterparts;
        JournalCreatedCount = result.CounterpartJournalsCreated;
        OrphanedOrDriftedCount = result.OrphanedOrDriftedCount;
        SiblingLedgerCount = result.Family.Branches.Count * (result.Family.Branches.Count - 1);
        TotalAmountText = BranchTransactionRowViewModel.FormatInr(result.Transactions.Sum(t => t.Amount));

        // Pairwise mirror balance cards
        var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in result.Summaries)
        {
            var minId = Math.Min(s.BranchClientId, s.SiblingClientId);
            var maxId = Math.Max(s.BranchClientId, s.SiblingClientId);
            var pairKey = $"{minId}|{maxId}";
            if (!seenPairs.Add(pairKey)) continue;

            var opposite = result.Summaries.FirstOrDefault(x =>
                x.BranchClientId == s.SiblingClientId && x.SiblingClientId == s.BranchClientId);
            var variance = s.NetBalance + (opposite?.NetBalance ?? 0m);
            var balanced = Math.Abs(variance) < 0.01m;
            MirrorCards.Add(new BranchMirrorCardViewModel
            {
                Title = $"{s.BranchName} ↔ {s.SiblingBranchName}",
                BranchLedgerText = $"{s.BranchName} • {s.LedgerName}: {s.NetBalanceLabel}",
                SiblingLedgerText = opposite is null
                    ? string.Empty
                    : $"{opposite.BranchName} • {opposite.LedgerName}: {opposite.NetBalanceLabel}",
                VarianceText = balanced
                    ? "Balanced (₹0.00)"
                    : $"Variance: {BranchTransactionRowViewModel.FormatInr(Math.Abs(variance))}",
                IsBalanced = balanced
            });
        }

        LastCreatedNotice = result.CreatedLedgerDescriptions.Count > 0
            ? "Auto-created: " + string.Join("; ", result.CreatedLedgerDescriptions)
            : string.Empty;
        OnPropertyChanged(nameof(HasCreatedNotice));

        ApplyFilters();
        NotifySelectionChanged();
        StatusMessage = result.TotalTransactions == 0
            ? $"Sibling branch ledgers verified ({SiblingLedgerCount}). No inter-branch transactions found yet — map any Bank, Cash, or Journal entry to a sibling branch ledger to track it here."
            : result.OrphanedOrDriftedCount > 0
                ? $"{result.TotalTransactions} inter-branch transaction(s) synced  •  {result.AutoMatchedBankTransfers} matched  •  {result.PendingCounterparts} pending  •  {result.CounterpartJournalsCreated} Journal(s)  •  ⚠ {result.OrphanedOrDriftedCount} orphan/drifted item(s) need attention."
                : $"{result.TotalTransactions} inter-branch transaction(s) synced  •  {result.AutoMatchedBankTransfers} bank transfer(s) matched  •  {result.PendingCounterparts} pending counterpart  •  {result.CounterpartJournalsCreated} Journal(s) created.";
    }

    private void ClearState(string message)
    {
        _allRows.Clear();
        FilteredRows.Clear();
        MirrorCards.Clear();
        FamilySubtitle = message;
        TotalCount = 0;
        MatchedTransferCount = 0;
        PendingCount = 0;
        JournalCreatedCount = 0;
        OrphanedOrDriftedCount = 0;
        SiblingLedgerCount = 0;
        TotalAmountText = "₹0.00";
        LastCreatedNotice = string.Empty;
        OnPropertyChanged(nameof(HasCreatedNotice));
        OnPropertyChanged(nameof(HasNoRows));
        NotifySelectionChanged();
        StatusMessage = message;
    }

    private void ApplyFilters()
    {
        var query = (SearchText ?? string.Empty).Trim();
        var branch = SelectedBranchFilter;
        var kindFilter = SelectedKindFilter;
        IEnumerable<BranchTransactionRowViewModel> q = _allRows;

        q = SelectedStatusFilter switch
        {
            "Pending" => q.Where(r => r.Link.Status == InterBranchMatchStatus.PendingCounterpart),
            "Matched" => q.Where(r => r.Link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer),
            "Journal" => q.Where(r => r.Link.Status == InterBranchMatchStatus.CounterpartJournalCreated),
            "Attention" => q.Where(r => r.IsOrphanOrDrifted),
            _ => q
        };

        if (!string.IsNullOrWhiteSpace(branch) && !branch.Equals("All Branches", StringComparison.OrdinalIgnoreCase))
        {
            q = q.Where(r =>
                r.SourceBranchName.Equals(branch, StringComparison.OrdinalIgnoreCase) ||
                r.TargetBranchName.Equals(branch, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(kindFilter) && !kindFilter.Equals("All Types", StringComparison.OrdinalIgnoreCase))
        {
            q = q.Where(r => r.KindLabel.Equals(kindFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (query.Length > 0)
        {
            q = q.Where(r =>
                r.Narration.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.ReferenceNumber.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.SourceBranchName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.TargetBranchName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.SourceLedgerDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.CounterpartDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.KindLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.AmountText.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        FilteredRows.Clear();
        foreach (var row in q.OrderByDescending(r => r.TransactionDate).ThenByDescending(r => r.Id))
            FilteredRows.Add(row);
        OnPropertyChanged(nameof(HasNoRows));
        (SelectAllPendingCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void OnRowSelectionChanged(BranchTransactionRowViewModel row)
    {
        if (_suppressSelectionCallback) return;
        if (row.IsSelected)
            _selectedLinkIds.Add(row.Id);
        else
            _selectedLinkIds.Remove(row.Id);
        NotifySelectionChanged();
    }

    private void SelectAllFilteredPending()
    {
        _suppressSelectionCallback = true;
        try
        {
            foreach (var row in FilteredRows.Where(r => r.CanMapCounterpart))
            {
                row.SetSelectedSilent(true);
                _selectedLinkIds.Add(row.Id);
            }
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
        NotifySelectionChanged();
    }

    private void ClearRowSelection()
    {
        _suppressSelectionCallback = true;
        try
        {
            foreach (var row in _allRows)
                row.SetSelectedSilent(false);
            _selectedLinkIds.Clear();
        }
        finally
        {
            _suppressSelectionCallback = false;
        }
        NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelectedRows));
        OnPropertyChanged(nameof(CanBulkMapSelected));
        OnPropertyChanged(nameof(BulkMapButtonText));
        (OpenBulkMapModalCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ClearSelectionCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SelectAllPendingCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void OpenViewDetailModal(BranchTransactionRowViewModel row)
    {
        _viewingRow = row;
        var detail = _engine.GetCounterpartDetail(row.Id);
        _viewDetail = detail;

        ViewJournalLines.Clear();
        ViewJournalHeader = string.Empty;
        ViewTallySyncBanner = string.Empty;
        ViewMatchTransferBanner = string.Empty;

        var link = detail?.Link ?? row.Link;
        ViewModalTitle = detail is { HasJournalVoucher: true }
            ? $"Branch Counterpart Journal #{detail.JournalVoucherNumber} — {link.TargetBranchName}"
            : $"{row.KindLabel} — {row.FlowLabel}";
        ViewModalSubtitle = $"{row.DateText}  •  {row.AmountText}  •  Source: {link.SourceAccountOrVoucher} ({link.SourceDrCr} {link.SourceLedgerName})";
        ViewNarration = detail is { HasJournalVoucher: true } ? detail.JournalNarration : link.Narration;
        ViewMatchReason = link.MatchReason;

        if (detail is { HasJournalVoucher: true })
        {
            var refPart = string.IsNullOrWhiteSpace(detail.JournalReferenceNumber)
                ? string.Empty
                : $"  •  Ref: {detail.JournalReferenceNumber}";
            ViewJournalHeader = $"{detail.Link.TargetBranchName} {detail.JournalVoucherType} #{detail.JournalVoucherNumber}  •  {detail.JournalVoucherDate:dd-MM-yyyy}  •  Status: {detail.JournalWorkflowStatus}{refPart}";
            foreach (var line in detail.JournalLines)
            {
                ViewJournalLines.Add(new JournalPreviewLineViewModel
                {
                    DrCr = line.DrCr,
                    LedgerName = line.LedgerName,
                    AmountText = BranchTransactionRowViewModel.FormatInr(line.Amount),
                    Tag = line.LineRole
                });
            }

            ViewTallySyncBanner = detail.CounterpartTallySync?.IsSynced == true
                ? $"Synced in Tally ({detail.CounterpartTallySync.TallyVoucherType} #{detail.CounterpartTallySync.TallyVoucherNumber} • Master ID {detail.CounterpartTallySync.TallyMasterId})"
                : "Not synced to Tally yet — saved in AAH Books.";
        }
        else if (detail is not null && !string.IsNullOrWhiteSpace(detail.MatchedTransferBankAccount))
        {
            var dateStr = detail.MatchedTransferDate?.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture) ?? row.DateText;
            ViewMatchTransferBanner = $"Auto-Matched Bank Transfer: {detail.MatchedTransferBankAccount} on {dateStr} — {detail.MatchedTransferNarration}";
        }
        else
        {
            ViewMatchTransferBanner = "Pending Counterpart Journal — click 'Map Counterpart' to create the counterpart Journal in the target branch.";
        }

        OnPropertyChanged(nameof(HasViewJournalLines));
        OnPropertyChanged(nameof(HasViewTallySyncBanner));
        OnPropertyChanged(nameof(HasViewMatchTransferBanner));
        OnPropertyChanged(nameof(CanOpenInBranchJournal));
        OnPropertyChanged(nameof(CanEditFromViewDetail));
        OnPropertyChanged(nameof(OpenInBranchJournalButtonText));
        (OpenInBranchJournalCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenEditFromViewDetailCommand as RelayCommand)?.RaiseCanExecuteChanged();

        IsViewDetailModalOpen = true;
    }

    private void CloseViewDetailModal()
    {
        IsViewDetailModalOpen = false;
        _viewingRow = null;
        _viewDetail = null;
        OnPropertyChanged(nameof(CanOpenInBranchJournal));
        OnPropertyChanged(nameof(CanEditFromViewDetail));
    }

    private void OpenViewingVoucherInBranchJournal()
    {
        if (_viewDetail is not { HasJournalVoucher: true, JournalVoucherId: > 0 } detail || _openBranchJournal is null)
            return;

        var targetClientId = detail.Link.TargetClientId;
        var voucherId = detail.JournalVoucherId;
        var voucherNumber = detail.JournalVoucherNumber;
        CloseViewDetailModal();
        _openBranchJournal(targetClientId, voucherId, voucherNumber);
    }

    private void SwitchFromViewToEditModal()
    {
        var row = _viewingRow;
        CloseViewDetailModal();
        if (row is not null)
            OpenCounterpartModal(row);
    }

    private void OpenCounterpartModal(BranchTransactionRowViewModel row)
    {
        if (!row.CanMapCounterpart) return;
        if (!_canMutate())
        {
            StatusMessage = "Read-only permission: cannot create or modify counterpart Journals.";
            return;
        }

        var link = row.Link;
        _isBulkMappingModal = false;
        OnPropertyChanged(nameof(IsBulkMappingModal));
        OnPropertyChanged(nameof(IsSingleMappingModal));
        _bulkEditingLinks = [];
        _editingLink = link;
        ModalError = string.Empty;

        var existingDetail = link.CounterpartJournalId is > 0 ? _engine.GetCounterpartDetail(link.Id) : null;
        var hasExistingJournal = existingDetail is { HasJournalVoucher: true };

        ModalTitle = link.Status switch
        {
            InterBranchMatchStatus.CounterpartJournalCreated => $"Edit Counterpart Journal ({link.CounterpartJournalNumber}) → {link.TargetBranchName}",
            InterBranchMatchStatus.CounterpartDrifted => $"Fix Drifted Counterpart Journal ({link.CounterpartJournalNumber}) → {link.TargetBranchName}",
            InterBranchMatchStatus.SourceUnmappedOrphan => $"Cleanup Orphan Journal ({link.CounterpartJournalNumber}) — {link.TargetBranchName}",
            _ => $"Create Counterpart Journal → {link.TargetBranchName}"
        };
        ModalSourceSummary = $"{link.SourceBranchName}  •  {row.KindLabel}  •  {row.DateText}  •  {row.AmountText}  •  Source: {link.SourceDrCr} {link.SourceLedgerName}";
        ModalTargetBranchName = link.TargetBranchName;
        ModalMirrorLedgerName = link.TargetMirrorBranchLedgerName;
        ModalMirrorSide = link.TargetMirrorDrCr;
        ModalCounterpartSide = link.TargetCounterpartDrCr;
        ModalVoucherDate = hasExistingJournal ? existingDetail!.JournalVoucherDate : link.TransactionDate;
        ModalNarration = hasExistingJournal ? existingDetail!.JournalNarration : link.Narration;
        ModalCanUnlink = link.Status is InterBranchMatchStatus.CounterpartJournalCreated
            or InterBranchMatchStatus.CounterpartDrifted
            or InterBranchMatchStatus.SourceUnmappedOrphan;
        ModalApplyToSimilarRows = false;
        ModalSimilarPendingCount = CountSimilarPendingRows(link);
        OnPropertyChanged(nameof(ModalSimilarRowsLabel));
        OnPropertyChanged(nameof(ModalSaveButtonText));
        OnPropertyChanged(nameof(ModalEffectiveNarration));

        PrepareModalLedgerAndGroupPickers(link.TargetClientId, link.FinancialYear, link.TargetMirrorBranchLedgerName, link.TargetCounterpartDrCr, link.CounterpartLedgerName);

        IsCounterpartModalOpen = true;
        (SaveCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private void OpenBulkCounterpartModal()
    {
        if (!_canMutate())
        {
            StatusMessage = "Read-only permission: cannot create or modify counterpart Journals.";
            return;
        }

        var selected = _allRows.Where(r => r.IsSelected && r.CanMapCounterpart).Select(r => r.Link).ToList();
        if (selected.Count == 0)
            return;

        if (selected.Select(l => l.TargetClientId).Distinct().Count() > 1)
        {
            StatusMessage = "Bulk map supports one target branch at a time. Filter or select rows for a single target branch.";
            return;
        }

        var first = selected[0];
        _isBulkMappingModal = true;
        OnPropertyChanged(nameof(IsBulkMappingModal));
        OnPropertyChanged(nameof(IsSingleMappingModal));
        _bulkEditingLinks = selected;
        _editingLink = first;
        ModalError = string.Empty;
        ModalTitle = $"Bulk Map {selected.Count} Transactions → {first.TargetBranchName}";
        ModalSourceSummary = $"{selected.Count} selected row(s)  •  Combined Total: {BranchTransactionRowViewModel.FormatInr(selected.Sum(x => x.Amount))}  •  Original Date & Narration kept per row";
        ModalTargetBranchName = first.TargetBranchName;
        ModalMirrorLedgerName = first.TargetMirrorBranchLedgerName;
        ModalMirrorSide = first.TargetMirrorDrCr;
        ModalCounterpartSide = first.TargetCounterpartDrCr;
        ModalVoucherDate = first.TransactionDate;
        ModalNarration = first.Narration;
        ModalCanUnlink = false;
        ModalApplyToSimilarRows = false;
        ModalSimilarPendingCount = 0;
        OnPropertyChanged(nameof(ModalSaveButtonText));
        OnPropertyChanged(nameof(ModalEffectiveNarration));

        PrepareModalLedgerAndGroupPickers(first.TargetClientId, first.FinancialYear, first.TargetMirrorBranchLedgerName, first.TargetCounterpartDrCr, string.Empty);

        IsCounterpartModalOpen = true;
        (SaveCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private void PrepareModalLedgerAndGroupPickers(
        long targetClientId,
        string financialYear,
        string mirrorLedgerName,
        string counterpartSide,
        string initialLedgerName)
    {
        _targetLedgerPool.Clear();
        _targetLedgerPool.AddRange(_engine.GetTargetLedgerOptions(targetClientId, financialYear, mirrorLedgerName));
        ModalGroupOptions.Clear();
        foreach (var grp in _engine.GetTargetGroupOptions(targetClientId, financialYear))
            ModalGroupOptions.Add(grp);

        ModalNewLedgerGroup = counterpartSide == "Dr"
            ? (ModalGroupOptions.FirstOrDefault(g => g.Equals("Sundry Creditors", StringComparison.OrdinalIgnoreCase)) ?? ModalGroupOptions.FirstOrDefault() ?? "Sundry Creditors")
            : (ModalGroupOptions.FirstOrDefault(g => g.Equals("Sundry Debtors", StringComparison.OrdinalIgnoreCase)) ?? ModalGroupOptions.FirstOrDefault() ?? "Sundry Debtors");

        ModalCreateNewLedger = false;
        ModalNewLedgerName = string.Empty;
        _modalLedgerSearch = string.Empty;
        OnPropertyChanged(nameof(ModalLedgerSearch));
        _modalSelectedLedgerName = initialLedgerName;
        RefreshModalLedgerDropdown();
        OnPropertyChanged(nameof(ModalSelectedLedgerName));
        RebuildModalPreview();
    }

    private int CountSimilarPendingRows(InterBranchLinkRecord anchor)
    {
        var anchorNarr = anchor.Narration.Trim();
        if (anchorNarr.Length < 4) return 0;
        return _allRows.Count(r =>
            r.Id != anchor.Id &&
            r.Link.TargetClientId == anchor.TargetClientId &&
            r.Link.Status == InterBranchMatchStatus.PendingCounterpart &&
            r.Narration.Trim().Equals(anchorNarr, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshModalLedgerDropdown()
    {
        var search = (ModalLedgerSearch ?? string.Empty).Trim();
        var filtered = _targetLedgerPool
            .Where(m => search.Length == 0 ||
                        m.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        m.Parent.Contains(search, StringComparison.OrdinalIgnoreCase))
            .GroupBy(m => m.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new BranchLedgerPickerItem(g.First().Name.Trim(), g.First().Parent.Trim()))
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var keep = _modalSelectedLedgerName;
        _suppressModalSelectionSync = true;
        try
        {
            ModalLedgerOptions.Clear();
            foreach (var item in filtered)
                ModalLedgerOptions.Add(item);
        }
        finally
        {
            _suppressModalSelectionSync = false;
        }
        OnPropertyChanged(nameof(ModalSelectedLedgerName));
        if (!string.IsNullOrWhiteSpace(keep) && !ModalLedgerOptions.Any(x => x.Name.Equals(keep, StringComparison.OrdinalIgnoreCase)))
        {
            // Keep underlying selection name intact when search temporarily hides it, so clearing search restores it cleanly.
        }
    }

    private void RebuildModalPreview()
    {
        ModalJournalPreviewLines.Clear();
        if (_editingLink is null) return;
        var amount = IsBulkMappingModal ? _bulkEditingLinks.Sum(x => x.Amount) : _editingLink.Amount;
        var amountText = BranchTransactionRowViewModel.FormatInr(amount);
        var counterpartName = ModalCreateNewLedger
            ? (string.IsNullOrWhiteSpace(ModalNewLedgerName) ? "— Enter new ledger name —" : ModalNewLedgerName.Trim())
            : (string.IsNullOrWhiteSpace(ModalSelectedLedgerName) ? "— Select counterpart ledger —" : ModalSelectedLedgerName.Trim());

        var branchLine = new JournalPreviewLineViewModel
        {
            DrCr = ModalMirrorSide,
            LedgerName = ModalMirrorLedgerName,
            AmountText = amountText,
            Tag = "Auto-filled (Branch)"
        };
        var counterpartLine = new JournalPreviewLineViewModel
        {
            DrCr = ModalCounterpartSide,
            LedgerName = counterpartName,
            AmountText = amountText,
            Tag = ModalCreateNewLedger ? "New Ledger" : "Counterpart"
        };

        if (ModalCounterpartSide == "Dr")
        {
            ModalJournalPreviewLines.Add(counterpartLine);
            ModalJournalPreviewLines.Add(branchLine);
        }
        else
        {
            ModalJournalPreviewLines.Add(branchLine);
            ModalJournalPreviewLines.Add(counterpartLine);
        }
    }

    private void CloseCounterpartModal()
    {
        IsCounterpartModalOpen = false;
        IsBulkMappingModal = false;
        _bulkEditingLinks = [];
        _editingLink = null;
        ModalError = string.Empty;
        (SaveCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private async Task SaveCounterpartAsync()
    {
        if (IsBusy || (_editingLink is null && !_isBulkMappingModal)) return;
        var targetLedger = ModalCreateNewLedger ? ModalNewLedgerName.Trim() : ModalSelectedLedgerName.Trim();
        if (string.IsNullOrWhiteSpace(targetLedger))
        {
            ModalError = ModalCreateNewLedger
                ? $"Enter a new ledger name for {ModalTargetBranchName}."
                : $"Select a counterpart ledger from {ModalTargetBranchName}.";
            return;
        }
        if (ModalCreateNewLedger && string.IsNullOrWhiteSpace(ModalNewLedgerGroup))
        {
            ModalError = "Select a Tally group for the new ledger.";
            return;
        }

        ModalError = string.Empty;
        IsBusy = true;
        try
        {
            if (IsBulkMappingModal)
            {
                var ids = _bulkEditingLinks.Select(x => x.Id).ToList();
                var batchOutcomes = await Task.Run(() => _engine.BatchCreateOrUpdateCounterparts(
                    ids, targetLedger, ModalCreateNewLedger, ModalNewLedgerGroup)).ConfigureAwait(true);

                if (batchOutcomes.Any(o => o.CreatedNewLedger))
                    _liveChangeHub.Publish(_editingLink!.TargetClientId, _editingLink.FinancialYear, AccountingLiveArea.Masters, "Branch counterpart ledger created");
                _liveChangeHub.Publish(_editingLink!.TargetClientId, _editingLink.FinancialYear, AccountingLiveArea.Journal, "Branch counterpart Journals batch saved");

                var targetName = _editingLink.TargetBranchName;
                ClearRowSelection();
                var client = _clientContext.CurrentClient;
                CloseCounterpartModal();
                if (client is not null)
                {
                    var sync = await Task.Run(() => _engine.DetectAndSyncInterBranchTransactions(client.Id, runBankTransferAutoMatch: false))
                        .ConfigureAwait(true);
                    ApplySyncResult(sync);
                }
                StatusMessage = $"Batch saved {batchOutcomes.Count} counterpart Journal(s) in {targetName}.";
            }
            else
            {
                var anchor = _editingLink!;
                var req = new InterBranchCounterpartRequest(
                    anchor.Id,
                    targetLedger,
                    CreateLedgerIfMissing: ModalCreateNewLedger,
                    NewLedgerParentGroup: ModalNewLedgerGroup,
                    OverrideNarration: ModalNarration,
                    OverrideDate: ModalVoucherDate);

                var similarIds = ModalApplyToSimilarRows && anchor.Narration.Trim().Length >= 4
                    ? _allRows
                        .Where(r => r.Id != anchor.Id &&
                                    r.Link.TargetClientId == anchor.TargetClientId &&
                                    r.Link.Status == InterBranchMatchStatus.PendingCounterpart &&
                                    r.Narration.Trim().Equals(anchor.Narration.Trim(), StringComparison.OrdinalIgnoreCase))
                        .Select(r => r.Id)
                        .ToList()
                    : [];

                var outcome = await Task.Run(() => _engine.CreateOrUpdateCounterpartJournal(req)).ConfigureAwait(true);
                IReadOnlyList<InterBranchCounterpartResult> similarOutcomes = [];
                if (similarIds.Count > 0)
                {
                    similarOutcomes = await Task.Run(() => _engine.BatchCreateOrUpdateCounterparts(
                        similarIds, targetLedger, createLedgerIfMissing: false, newLedgerParentGroup: ModalNewLedgerGroup)).ConfigureAwait(true);
                }

                if (outcome.CreatedNewLedger)
                    _liveChangeHub.Publish(outcome.Link.TargetClientId, outcome.Link.FinancialYear, AccountingLiveArea.Masters, "Branch counterpart ledger created");
                _liveChangeHub.Publish(outcome.Link.TargetClientId, outcome.Link.FinancialYear, AccountingLiveArea.Journal, "Branch counterpart Journal created");

                var client = _clientContext.CurrentClient;
                CloseCounterpartModal();
                if (client is not null)
                {
                    var sync = await Task.Run(() => _engine.DetectAndSyncInterBranchTransactions(client.Id, runBankTransferAutoMatch: false))
                        .ConfigureAwait(true);
                    ApplySyncResult(sync);
                }
                StatusMessage = similarOutcomes.Count > 0
                    ? $"Saved {outcome.Link.TargetBranchName} Journal #{outcome.JournalVoucher.VoucherNumber} + {similarOutcomes.Count} similar transaction(s)."
                    : $"Saved {outcome.Link.TargetBranchName} Journal #{outcome.JournalVoucher.VoucherNumber}: {outcome.JournalVoucher.Lines[0].DrCr} {outcome.JournalVoucher.Lines[0].LedgerName} / {outcome.JournalVoucher.Lines[1].DrCr} {outcome.JournalVoucher.Lines[1].LedgerName}.";
            }
        }
        catch (Exception ex)
        {
            ModalError = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UnlinkCounterpartAsync()
    {
        if (_editingLink is null || IsBusy || !ModalCanUnlink) return;
        var confirm = MessageBox.Show(
            $"Delete counterpart Journal {_editingLink.CounterpartJournalNumber} in {_editingLink.TargetBranchName} and reset this transaction to Pending Counterpart?",
            "Unlink Counterpart Journal",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            var updated = await Task.Run(() => _engine.UnlinkCounterpartJournal(_editingLink.Id, deleteJournal: true)).ConfigureAwait(true);
            _liveChangeHub.Publish(updated.TargetClientId, updated.FinancialYear, AccountingLiveArea.Journal, "Branch counterpart Journal unlinked");
            CloseCounterpartModal();
            var client = _clientContext.CurrentClient;
            if (client is not null)
            {
                var sync = await Task.Run(() => _engine.DetectAndSyncInterBranchTransactions(client.Id, runBankTransferAutoMatch: false))
                    .ConfigureAwait(true);
                ApplySyncResult(sync);
            }
            StatusMessage = "Counterpart Journal deleted and transaction returned to Pending Counterpart.";
        }
        catch (Exception ex)
        {
            ModalError = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clientContext.PropertyChanged -= OnClientContextPropertyChanged;
    }
}
