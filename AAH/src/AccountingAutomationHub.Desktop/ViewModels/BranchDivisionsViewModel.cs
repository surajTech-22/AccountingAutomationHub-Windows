using System.Collections.ObjectModel;
using System.Globalization;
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

public sealed class BranchTransactionRowViewModel
{
    public InterBranchLinkRecord Link { get; }

    public BranchTransactionRowViewModel(InterBranchLinkRecord link) => Link = link;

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
        _ => "Pending Counterpart"
    };
    public string StatusCategory => Link.Status switch
    {
        InterBranchMatchStatus.AutoMatchedBankTransfer => "Matched",
        InterBranchMatchStatus.CounterpartJournalCreated => "Journal",
        _ => "Pending"
    };
    public string MatchReason => Link.MatchReason;
    public bool CanMapCounterpart => Link.Status != InterBranchMatchStatus.AutoMatchedBankTransfer;
    public bool IsJournalCreated => Link.Status == InterBranchMatchStatus.CounterpartJournalCreated;
    public string ActionButtonLabel => Link.Status == InterBranchMatchStatus.CounterpartJournalCreated ? "Edit" : "Map Counterpart";

    internal static string FormatInr(decimal amount) =>
        "₹" + amount.ToString("N2", CultureInfo.GetCultureInfo("en-IN"));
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

public sealed class BranchDivisionsViewModel : PageViewModel
{
    private readonly ActiveClientContext _clientContext;
    private readonly BranchDivisionEngine _engine;
    private readonly AccountingLiveChangeHub _liveChangeHub;
    private readonly Func<bool> _canMutate;
    private readonly List<BranchTransactionRowViewModel> _allRows = [];
    private readonly List<MasterRecord> _targetLedgerPool = [];

    private bool _isBusy;
    private string _statusMessage = "Ready";
    private string _familySubtitle = "No multi-branch client active.";
    private string _searchText = string.Empty;
    private string _selectedStatusFilter = "All";
    private string _selectedBranchFilter = "All Branches";
    private int _totalCount;
    private int _matchedTransferCount;
    private int _pendingCount;
    private int _journalCreatedCount;
    private int _siblingLedgerCount;
    private string _totalAmountText = "₹0.00";
    private string _lastCreatedNotice = string.Empty;

    // Modal state
    private bool _isCounterpartModalOpen;
    private InterBranchLinkRecord? _editingLink;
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

    public BranchDivisionsViewModel(
        ActiveClientContext clientContext,
        BranchDivisionEngine engine,
        AccountingLiveChangeHub liveChangeHub,
        Func<bool> canMutate)
        : base("Branch / Divisions", "Auto-created sibling branch ledgers, inter-branch bank transfer matching & counterpart Journals")
    {
        _clientContext = clientContext;
        _engine = engine;
        _liveChangeHub = liveChangeHub;
        _canMutate = canMutate;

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
        CloseModalCommand = new RelayCommand(CloseCounterpartModal);
        SaveCounterpartCommand = new AsyncRelayCommand(SaveCounterpartAsync, () => !IsBusy && _editingLink is not null);
        UnlinkCounterpartCommand = new AsyncRelayCommand(UnlinkCounterpartAsync, () => !IsBusy && _editingLink is not null && ModalCanUnlink);
    }

    public ObservableCollection<BranchTransactionRowViewModel> FilteredRows { get; } = [];
    public ObservableCollection<BranchMirrorCardViewModel> MirrorCards { get; } = [];
    public ObservableCollection<string> BranchFilterOptions { get; } = ["All Branches"];
    public ObservableCollection<string> ModalLedgerOptions { get; } = [];
    public ObservableCollection<string> ModalGroupOptions { get; } = [];
    public ObservableCollection<JournalPreviewLineViewModel> ModalJournalPreviewLines { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand SetStatusFilterCommand { get; }
    public ICommand OpenMapModalCommand { get; }
    public ICommand CloseModalCommand { get; }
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
            }
        }
    }

    public bool IsFilterAll => SelectedStatusFilter == "All";
    public bool IsFilterPending => SelectedStatusFilter == "Pending";
    public bool IsFilterMatched => SelectedStatusFilter == "Matched";
    public bool IsFilterJournal => SelectedStatusFilter == "Journal";

    public string SelectedBranchFilter
    {
        get => _selectedBranchFilter;
        set
        {
            if (SetProperty(ref _selectedBranchFilter, value ?? "All Branches"))
                ApplyFilters();
        }
    }

    public int TotalCount { get => _totalCount; private set => SetProperty(ref _totalCount, value); }
    public int MatchedTransferCount { get => _matchedTransferCount; private set => SetProperty(ref _matchedTransferCount, value); }
    public int PendingCount { get => _pendingCount; private set => SetProperty(ref _pendingCount, value); }
    public int JournalCreatedCount { get => _journalCreatedCount; private set => SetProperty(ref _journalCreatedCount, value); }
    public int SiblingLedgerCount { get => _siblingLedgerCount; private set => SetProperty(ref _siblingLedgerCount, value); }
    public string TotalAmountText { get => _totalAmountText; private set => SetProperty(ref _totalAmountText, value); }
    public bool HasNoRows => FilteredRows.Count == 0;

    public bool IsCounterpartModalOpen { get => _isCounterpartModalOpen; private set => SetProperty(ref _isCounterpartModalOpen, value); }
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
                (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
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
    public string ModalSaveButtonText => ModalCanUnlink ? "Update Counterpart Journal" : "Create Counterpart Journal";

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
        IsBusy = true;
        StatusMessage = "Syncing sibling branch ledgers and inter-branch transactions…";
        try
        {
            var result = await Task.Run(() => _engine.DetectAndSyncInterBranchTransactions(client.Id, runBankTransferAutoMatch: true))
                .ConfigureAwait(true);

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

    private void ApplySyncResult(InterBranchSyncResult result)
    {
        _allRows.Clear();
        MirrorCards.Clear();
        BranchFilterOptions.Clear();
        BranchFilterOptions.Add("All Branches");

        if (!result.HasBranches || result.Family is null)
        {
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

        foreach (var link in result.Transactions)
            _allRows.Add(new BranchTransactionRowViewModel(link));

        TotalCount = result.TotalTransactions;
        MatchedTransferCount = result.AutoMatchedBankTransfers;
        PendingCount = result.PendingCounterparts;
        JournalCreatedCount = result.CounterpartJournalsCreated;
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
        StatusMessage = result.TotalTransactions == 0
            ? $"Sibling branch ledgers verified ({SiblingLedgerCount}). No inter-branch transactions found yet — map any Bank, Cash, or Journal entry to a sibling branch ledger to track it here."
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
        SiblingLedgerCount = 0;
        TotalAmountText = "₹0.00";
        LastCreatedNotice = string.Empty;
        OnPropertyChanged(nameof(HasCreatedNotice));
        OnPropertyChanged(nameof(HasNoRows));
        StatusMessage = message;
    }

    private void ApplyFilters()
    {
        var query = (SearchText ?? string.Empty).Trim();
        var branch = SelectedBranchFilter;
        IEnumerable<BranchTransactionRowViewModel> q = _allRows;

        q = SelectedStatusFilter switch
        {
            "Pending" => q.Where(r => r.Link.Status == InterBranchMatchStatus.PendingCounterpart),
            "Matched" => q.Where(r => r.Link.Status == InterBranchMatchStatus.AutoMatchedBankTransfer),
            "Journal" => q.Where(r => r.Link.Status == InterBranchMatchStatus.CounterpartJournalCreated),
            _ => q
        };

        if (!string.IsNullOrWhiteSpace(branch) && !branch.Equals("All Branches", StringComparison.OrdinalIgnoreCase))
        {
            q = q.Where(r =>
                r.SourceBranchName.Equals(branch, StringComparison.OrdinalIgnoreCase) ||
                r.TargetBranchName.Equals(branch, StringComparison.OrdinalIgnoreCase));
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
        _editingLink = link;
        ModalError = string.Empty;
        ModalTitle = link.Status == InterBranchMatchStatus.CounterpartJournalCreated
            ? $"Edit Counterpart Journal ({link.CounterpartJournalNumber}) → {link.TargetBranchName}"
            : $"Create Counterpart Journal → {link.TargetBranchName}";
        ModalSourceSummary = $"{link.SourceBranchName}  •  {row.KindLabel}  •  {row.DateText}  •  {row.AmountText}  •  Source: {link.SourceDrCr} {link.SourceLedgerName}";
        ModalTargetBranchName = link.TargetBranchName;
        ModalMirrorLedgerName = link.TargetMirrorBranchLedgerName;
        ModalMirrorSide = link.TargetMirrorDrCr;
        ModalCounterpartSide = link.TargetCounterpartDrCr;
        ModalVoucherDate = link.TransactionDate;
        ModalNarration = link.Narration;
        ModalCanUnlink = link.Status == InterBranchMatchStatus.CounterpartJournalCreated;
        OnPropertyChanged(nameof(ModalSaveButtonText));
        OnPropertyChanged(nameof(ModalEffectiveNarration));

        _targetLedgerPool.Clear();
        _targetLedgerPool.AddRange(_engine.GetTargetLedgerOptions(link.TargetClientId, link.FinancialYear, link.TargetMirrorBranchLedgerName));
        ModalGroupOptions.Clear();
        foreach (var grp in _engine.GetTargetGroupOptions(link.TargetClientId, link.FinancialYear))
            ModalGroupOptions.Add(grp);

        ModalNewLedgerGroup = link.TargetCounterpartDrCr == "Dr"
            ? (ModalGroupOptions.FirstOrDefault(g => g.Equals("Sundry Creditors", StringComparison.OrdinalIgnoreCase)) ?? ModalGroupOptions.FirstOrDefault() ?? "Sundry Creditors")
            : (ModalGroupOptions.FirstOrDefault(g => g.Equals("Sundry Debtors", StringComparison.OrdinalIgnoreCase)) ?? ModalGroupOptions.FirstOrDefault() ?? "Sundry Debtors");

        ModalCreateNewLedger = false;
        ModalNewLedgerName = string.Empty;
        ModalLedgerSearch = string.Empty;
        RefreshModalLedgerDropdown();
        ModalSelectedLedgerName = link.CounterpartLedgerName;
        RebuildModalPreview();

        IsCounterpartModalOpen = true;
        (SaveCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private void RefreshModalLedgerDropdown()
    {
        var search = (ModalLedgerSearch ?? string.Empty).Trim();
        var filtered = _targetLedgerPool
            .Where(m => search.Length == 0 ||
                        m.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        m.Parent.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

        var keep = ModalSelectedLedgerName;
        ModalLedgerOptions.Clear();
        foreach (var name in filtered)
            ModalLedgerOptions.Add(name);
        if (!string.IsNullOrWhiteSpace(keep) && !ModalLedgerOptions.Contains(keep))
            ModalSelectedLedgerName = string.Empty;
    }

    private void RebuildModalPreview()
    {
        ModalJournalPreviewLines.Clear();
        if (_editingLink is null) return;
        var amountText = BranchTransactionRowViewModel.FormatInr(_editingLink.Amount);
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
        _editingLink = null;
        ModalError = string.Empty;
        (SaveCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UnlinkCounterpartCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private async Task SaveCounterpartAsync()
    {
        if (_editingLink is null || IsBusy) return;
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
            var req = new InterBranchCounterpartRequest(
                _editingLink.Id,
                targetLedger,
                CreateLedgerIfMissing: ModalCreateNewLedger,
                NewLedgerParentGroup: ModalNewLedgerGroup,
                OverrideNarration: ModalNarration,
                OverrideDate: ModalVoucherDate);

            var outcome = await Task.Run(() => _engine.CreateOrUpdateCounterpartJournal(req)).ConfigureAwait(true);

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
            StatusMessage = $"Saved {outcome.Link.TargetBranchName} Journal #{outcome.JournalVoucher.VoucherNumber}: {outcome.JournalVoucher.Lines[0].DrCr} {outcome.JournalVoucher.Lines[0].LedgerName} / {outcome.JournalVoucher.Lines[1].DrCr} {outcome.JournalVoucher.Lines[1].LedgerName}.";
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
}
