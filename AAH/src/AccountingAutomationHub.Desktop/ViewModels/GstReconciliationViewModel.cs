using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Collections;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Gst;
using AccountingAutomationHub.Domain.Governance;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Infrastructure.Automation;
using AccountingAutomationHub.Infrastructure.Gst;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Journals;

namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed class GstReconciliationViewModel : PageViewModel
{
    private readonly SqliteGstRepository _repository;
    private readonly SqliteJournalRepository _journalRepository;
    private readonly Gstr3bPdfImportService _gstr3bImportService;
    private readonly GstLedgerImportService _ledgerImportService;
    private readonly GstPortalAutoImportService _autoImportService;
    private readonly AccountingRefreshCoordinator _refreshCoordinator;
    private readonly GstReconciliationService _reconciliationService;
    private readonly EReturnsRootContext _eReturnsRootContext;
    private readonly ActiveClientContext _clientContext;
    private readonly AccountingLiveChangeHub _liveChangeHub;
    private readonly BackgroundAutomationService? _automationService;
    private readonly SqliteGovernanceRepository _governanceRepository;

    private string _statusText = "GSTR-3B reconciliation ready.";
    private int _selectedTabIndex;
    private bool _isBusy;
    private string _reportingFrequency = "Monthly";
    private Gstr3bReturnRecord? _selectedReturn;
    private Gstr3bReturnRecord? _selectedSourceReturn;
    private string _selectedRawText = string.Empty;
    private bool _hasSelectedBreakup;
    private string _selectedBreakupTitle = string.Empty;
    private string _selectedBreakupSubtitle = string.Empty;
    private string _selectedBreakupWarning = string.Empty;
    private string _selectedBreakupPeriodKey = string.Empty;
    private string _selectedBreakupColumnKey = string.Empty;
    private GstReconciliationRow? _selectedReconciliationRow;
    private string _pendingPeriodSelectionKey = string.Empty;
    private bool _taxBreakupsHydrated;
    private bool _isPageActive;
    private long _preparedClientId;
    private string _preparedFinancialYear = string.Empty;
    private string _lastWarmGstFingerprint = string.Empty;

    public GstReconciliationViewModel(
        SqliteGstRepository repository,
        SqliteJournalRepository journalRepository,
        Gstr3bPdfImportService gstr3bImportService,
        GstLedgerImportService ledgerImportService,
        GstPortalAutoImportService autoImportService,
        AccountingRefreshCoordinator refreshCoordinator,
        GstReconciliationService reconciliationService,
        EReturnsRootContext eReturnsRootContext,
        ActiveClientContext clientContext,
        AccountingLiveChangeHub liveChangeHub,
        BackgroundAutomationService? automationService = null)
        : base(
            "GSTR-3B Reconciliation",
            "Workbook-parity reconciliation for GSTR-3B, Table 5/5.1, Table 6.1 and portal ledgers")
    {
        _repository = repository;
        _journalRepository = journalRepository;
        _gstr3bImportService = gstr3bImportService;
        _ledgerImportService = ledgerImportService;
        _autoImportService = autoImportService;
        _refreshCoordinator = refreshCoordinator;
        _reconciliationService = reconciliationService;
        _eReturnsRootContext = eReturnsRootContext;
        _clientContext = clientContext;
        _liveChangeHub = liveChangeHub;
        _automationService = automationService;
        _governanceRepository = new SqliteGovernanceRepository();
        _governanceRepository.Initialize();
        _clientContext.PropertyChanged += OnClientContextPropertyChanged;
        _eReturnsRootContext.PropertyChanged += OnEReturnsRootContextPropertyChanged;

        RefreshCommand = new AsyncRelayCommand(RefreshAccountingAsync, () => CurrentClientId > 0 && CanViewGst);
        AutoImportCommand = new AsyncRelayCommand(
            () => AutoImportPortalAsync(true),
            () => CurrentClientId > 0 && CanImportGst);
        ImportGstr3bCommand = new AsyncRelayCommand(ImportGstr3bAsync, () => CurrentClientId > 0 && CanImportGst);
        ImportCreditLedgerCommand = new AsyncRelayCommand(
            () => ImportLedgerAsync("Electronic Credit Ledger"),
            () => CurrentClientId > 0 && CanImportGst);
        ImportCashLedgerCommand = new AsyncRelayCommand(
            () => ImportLedgerAsync("Electronic Cash Ledger"),
            () => CurrentClientId > 0 && CanImportGst);
        ReconcileCommand = new AsyncRelayCommand(
            () => AutoImportPortalAsync(false),
            () => CurrentClientId > 0 && CanImportGst);
        ApplyNilSalesCommand = new AsyncRelayCommand(
            ApplyNilSalesSelectionsAsync,
            () => CurrentClientId > 0 && !IsBusy && CanControlGst);
        EditPeriodCommand = new AsyncRelayCommand(
            EditSelectedPeriodAsync,
            () => SelectedSourceReturn is not null && CurrentClientId > 0 && !IsBusy && CanControlGst);
        CloseBreakupCommand = new RelayCommand(ClearSelectedBreakup);
        ExportReconciliationCsvCommand = new RelayCommand(ExportReconciliationCsv, () => Rows.Count > 0 && !IsBusy);
        // Hidden module construction must be passive. BackgroundAutomationService
        // owns automatic folder/Downloads processing; this ViewModel imports only
        // from explicit GST commands while the page is active.
    }

    public void PrepareForDisplay()
    {
        _isPageActive = true;
        var client = _clientContext.CurrentClient;
        if (client is not null && (_preparedClientId != client.Id ||
            !_preparedFinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase)))
            StatusText = "GST stream is preparing in the background…";
    }

    public void WarmFromPreparedSnapshot(ClientWorkspaceSnapshot snapshot)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || client.Id != snapshot.ClientId ||
            !client.FinancialYear.Equals(snapshot.FinancialYear, StringComparison.OrdinalIgnoreCase)) return;

        var detectedFrequency = snapshot.GstReturns.Any(record =>
                record.FilingFrequency.Contains("Quarter", StringComparison.OrdinalIgnoreCase) ||
                AccountingRefreshCoordinator.IsQuarterlyPeriodLabel(record.PeriodLabel) ||
                (record.RawFields.TryGetValue("period", out var rawPeriod) &&
                 AccountingRefreshCoordinator.IsQuarterlyPeriodLabel(rawPeriod)))
            ? "Quarterly"
            : snapshot.GstReturns.Any(record => record.FilingFrequency.Contains("Month", StringComparison.OrdinalIgnoreCase))
                ? "Monthly"
                : string.Empty;
        var settingsFrequency = snapshot.GstJournalSettings?.FilingFrequency ?? string.Empty;
        var resolvedFrequency = detectedFrequency.Length > 0
            ? detectedFrequency
            : string.IsNullOrWhiteSpace(settingsFrequency) ? "Monthly" : settingsFrequency;

        var fingerprint = ComputeGstSnapshotFingerprint(
            resolvedFrequency,
            snapshot.GstReconciliation,
            snapshot.GstReturns,
            snapshot.GstLedgerPeriods,
            snapshot.GstNilSalesOptions);
        var sameScope = _preparedClientId == client.Id &&
            _preparedFinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase);
        if (sameScope && string.Equals(_lastWarmGstFingerprint, fingerprint, StringComparison.Ordinal))
            return;

        var priorBreakupPeriodKey = sameScope && HasSelectedBreakup ? _selectedBreakupPeriodKey : string.Empty;
        var priorBreakupColumnKey = sameScope && HasSelectedBreakup ? _selectedBreakupColumnKey : string.Empty;
        var priorReturnPeriodKey = sameScope ? SelectedReturn?.PeriodKey : null;
        var priorSourceReturnId = sameScope ? SelectedSourceReturn?.PersistentId : null;

        PaymentRows.Clear(); LiabilityBreakupRows.Clear(); RawFields.Clear();
        ReportingFrequency = resolvedFrequency;

        _taxBreakupsHydrated = false;
        Rows.ReplaceRange(snapshot.GstReconciliation);
        SourceReturns.ReplaceRange(snapshot.GstReturns);
        Returns.ReplaceRange(GstReconciliationService.AggregateReturns(snapshot.GstReturns, ReportingFrequency));
        NilSalesOptions.ReplaceRange(snapshot.GstNilSalesOptions);
        LedgerPeriods.ReplaceRange(GstReconciliationService.AggregateLedgerPeriods(snapshot.GstLedgerPeriods, ReportingFrequency));
        SelectedReturn = !string.IsNullOrWhiteSpace(priorReturnPeriodKey)
            ? Returns.FirstOrDefault(row => row.PeriodKey.Equals(priorReturnPeriodKey, StringComparison.OrdinalIgnoreCase)) ?? Returns.FirstOrDefault()
            : Returns.FirstOrDefault();
        SelectedSourceReturn = priorSourceReturnId is > 0
            ? SourceReturns.FirstOrDefault(row => row.PersistentId == priorSourceReturnId.Value) ?? SourceReturns.FirstOrDefault()
            : SourceReturns.FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(_pendingPeriodSelectionKey))
        {
            var pending = _pendingPeriodSelectionKey;
            _pendingPeriodSelectionKey = string.Empty;
            ApplyReconciliationPeriodSelection(pending);
        }
        else if (priorBreakupPeriodKey.Length > 0)
        {
            var matchedRow = Rows.FirstOrDefault(row =>
                row.PeriodKey.Equals(priorBreakupPeriodKey, StringComparison.OrdinalIgnoreCase));
            if (matchedRow is not null)
                ShowBreakupForSelection(matchedRow, priorBreakupColumnKey.Length > 0 ? priorBreakupColumnKey : null);
            else
                ClearSelectedBreakup();
        }
        else if (!sameScope)
        {
            ClearSelectedBreakup();
        }

        _preparedClientId = client.Id;
        _preparedFinancialYear = client.FinancialYear;
        _lastWarmGstFingerprint = fingerprint;
        StatusText = $"GSTR-3B ready • {Rows.Count:N0} reconciliation period(s) prepared in its own cache stream.";
        NotifySummary();
    }

    public void ReleaseForNavigation()
    {
        _isPageActive = false;
        // Completion 59: keep the last reconciled snapshot visible and warm.
    }

    public BulkObservableCollection<GstReconciliationRow> Rows { get; } = [];
    public BulkObservableCollection<Gstr3bReturnRecord> Returns { get; } = [];
    public BulkObservableCollection<Gstr3bReturnRecord> SourceReturns { get; } = [];
    public BulkObservableCollection<GstLedgerPeriodBalance> LedgerPeriods { get; } = [];
    public BulkObservableCollection<Gstr3bPaymentRow> PaymentRows { get; } = [];
    public BulkObservableCollection<Gstr3bLiabilityBreakupRow> LiabilityBreakupRows { get; } = [];
    public BulkObservableCollection<GstRawFieldRow> RawFields { get; } = [];
    public BulkObservableCollection<GstBreakupDisplayRow> SelectedBreakupRows { get; } = [];
    public RelayCommand CloseBreakupCommand { get; }

    public bool HasSelectedBreakup
    {
        get => _hasSelectedBreakup;
        private set => SetProperty(ref _hasSelectedBreakup, value);
    }

    public string SelectedBreakupTitle
    {
        get => _selectedBreakupTitle;
        private set => SetProperty(ref _selectedBreakupTitle, value);
    }

    public string SelectedBreakupSubtitle
    {
        get => _selectedBreakupSubtitle;
        private set => SetProperty(ref _selectedBreakupSubtitle, value);
    }

    public string SelectedBreakupWarning
    {
        get => _selectedBreakupWarning;
        private set
        {
            if (SetProperty(ref _selectedBreakupWarning, value))
            {
                OnPropertyChanged(nameof(HasSelectedBreakupWarning));
            }
        }
    }

    public bool HasSelectedBreakupWarning => !string.IsNullOrWhiteSpace(_selectedBreakupWarning);

    public GstReconciliationRow? SelectedReconciliationRow
    {
        get => _selectedReconciliationRow;
        set
        {
            if (SetProperty(ref _selectedReconciliationRow, value))
                NotifySelectedPeriodLinksChanged();
        }
    }

    public string ActivePeriodKey =>
        !string.IsNullOrWhiteSpace(_selectedBreakupPeriodKey)
            ? _selectedBreakupPeriodKey
            : SelectedReconciliationRow?.PeriodKey ?? string.Empty;

    public string ActivePeriodTag =>
        GstPeriodNavigationHelper.BuildCompactButtonTag(ActivePeriodKey, ReportingFrequency);

    public string OpenSalesButtonLabel =>
        ActivePeriodTag.Length > 0 ? $"Open Sales ({ActivePeriodTag})" : "Open Sales";

    public string OpenPurchaseButtonLabel =>
        ActivePeriodTag.Length > 0 ? $"Open Purchase ({ActivePeriodTag})" : "Open Purchase";

    public string OpenJournalButtonLabel =>
        ActivePeriodTag.Length > 0 ? $"Open Journal ({ActivePeriodTag})" : "Open Journal";

    public bool HasActiveReturnPdf =>
        ActivePeriodKey.Length > 0 &&
        (SelectedReconciliationRow?.HasReturn == true ||
         Rows.FirstOrDefault(r => r.PeriodKey.Equals(ActivePeriodKey, StringComparison.OrdinalIgnoreCase))?.HasReturn == true ||
         SourceReturns.Count > 0);

    public bool HasActiveCreditLedger =>
        ActivePeriodKey.Length > 0 &&
        (SelectedReconciliationRow?.HasCreditLedger == true ||
         Rows.FirstOrDefault(r => r.PeriodKey.Equals(ActivePeriodKey, StringComparison.OrdinalIgnoreCase))?.HasCreditLedger == true);

    public bool HasActiveCashLedger =>
        ActivePeriodKey.Length > 0 &&
        (SelectedReconciliationRow?.HasCashLedger == true ||
         Rows.FirstOrDefault(r => r.PeriodKey.Equals(ActivePeriodKey, StringComparison.OrdinalIgnoreCase))?.HasCashLedger == true);

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, Math.Max(0, value));
    }

    public BulkObservableCollection<GstNilSalesPeriodOption> NilSalesOptions { get; } = [];

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand AutoImportCommand { get; }
    public AsyncRelayCommand ImportGstr3bCommand { get; }
    public AsyncRelayCommand ImportCreditLedgerCommand { get; }
    public AsyncRelayCommand ImportCashLedgerCommand { get; }
    public AsyncRelayCommand ReconcileCommand { get; }
    public AsyncRelayCommand ApplyNilSalesCommand { get; }
    public AsyncRelayCommand EditPeriodCommand { get; }
    public RelayCommand ExportReconciliationCsvCommand { get; }

    private void ExportReconciliationCsv()
    {
        var client = _clientContext.CurrentClient;
        if (client is null || Rows.Count == 0) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export GSTR-3B Reconciliation",
            Filter = "CSV File (*.csv)|*.csv",
            FileName = $"GSTR3B_Reconciliation_{client.ClientCode}_{client.FinancialYear}.csv"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            static string Csv(object? v)
            {
                var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                return s.Contains(',') || s.Contains('"') || s.Contains('\n')
                    ? "\"" + s.Replace("\"", "\"\"") + "\""
                    : s;
            }
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Period,Books Output,Portal Output,Output Diff,Books RCM Taxable,Portal RCM Taxable,RCM Taxable Diff,Books RCM GST,Portal RCM GST,RCM GST Diff,Books ITC,Portal ITC,ITC Diff,Books Net With Opening,Portal Ledger Balance,Ledger Diff,Tax Payable,ITC Used,Cash Paid,Books Position");
            foreach (var r in Rows)
            {
                sb.AppendLine(string.Join(",",
                    Csv(r.PeriodLabel),
                    Csv(r.BooksOutput.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.PortalOutput.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.OutputDifference.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.BooksRcmTaxable.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.PortalRcmTaxable.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.RcmTaxableDifference.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.BooksRcmLiabilityGst.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.PortalRcmGst.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.RcmGstDifference.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.BooksItc.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.PortalItc.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.ItcDifference.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.BooksNetWithOpening.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.PortalLedgerBalance.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.LedgerDifference.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.TaxPayable.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.ItcUsed.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.CashPaid.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    Csv(r.BooksPosition)));
            }
            File.WriteAllText(dlg.FileName, sb.ToString(), new System.Text.UTF8Encoding(false));
            StatusText = $"Exported {Rows.Count:N0} GSTR-3B reconciliation period(s) to {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex)
        {
            StatusText = "Could not export GSTR-3B reconciliation: " + ex.Message;
        }
    }

    public bool CanViewGst => DesktopPermissionService.HasPermission(_governanceRepository, GovernancePermissions.GstView);
    public bool CanImportGst => (!NetworkClientRuntime.IsNetworkClient || !NetworkClientRuntime.AccountingAccessSuspended)
        && CanViewGst
        && DesktopPermissionService.HasPermission(_governanceRepository, GovernancePermissions.Import)
        && DesktopPermissionService.HasPermission(_governanceRepository, GovernancePermissions.GstImport);
    public bool CanControlGst => DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.GstControl);
    public bool IsGstReadOnly => !CanControlGst;
    public string GstPermissionSummary => $"{DesktopPermissionService.EffectiveRoleName(_governanceRepository)} · {(NetworkClientRuntime.IsNetworkClient ? "Windows processing node · " : string.Empty)}GST view { (CanViewGst ? "allowed" : "denied") } · import { (CanImportGst ? "allowed" : "denied") } · controls { (CanControlGst ? "allowed" : "denied") }";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                ApplyNilSalesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReportingFrequency
    {
        get => _reportingFrequency;
        private set
        {
            if (SetProperty(ref _reportingFrequency, value))
            {
                OnPropertyChanged(nameof(ReportingPeriodDescription));
            }
        }
    }

    public string ReportingPeriodDescription => ReportingFrequency.Contains("Quarter", StringComparison.OrdinalIgnoreCase)
        ? "Quarterly view · return, books, payment and ledger evidence is grouped to the quarter-end period"
        : "Monthly view · each source month is reconciled separately";

    public Gstr3bReturnRecord? SelectedReturn
    {
        get => _selectedReturn;
        set
        {
            if (SetProperty(ref _selectedReturn, value))
            {
                RebuildSelectedReturnDetails();
            }
        }
    }

    public Gstr3bReturnRecord? SelectedSourceReturn
    {
        get => _selectedSourceReturn;
        set
        {
            if (SetProperty(ref _selectedSourceReturn, value))
            {
                RebuildSelectedSourceDetails();
                EditPeriodCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedRawText
    {
        get => _selectedRawText;
        private set => SetProperty(ref _selectedRawText, value);
    }

    public int MatchedCount => Rows.Count(row => row.Status.StartsWith("Matched", StringComparison.OrdinalIgnoreCase));
    public int DifferenceCount => Rows.Count(row => row.Status == "Mismatch");
    public int MissingCount => Rows.Count(row =>
        !row.HasReturn || !row.HasCreditLedger || !row.HasCashLedger);
    public int NilSalesSelectedCount => NilSalesOptions.Count(row => row.IsSelected && !row.IsConflict);
    public int NilSalesConflictCount => NilSalesOptions.Count(row => row.IsConflict);

    private long CurrentClientId => _clientContext.CurrentClient?.Id ?? 0;

    public void Refresh()
    {
        var client = _clientContext.CurrentClient;
        var sameScope = client is not null &&
            _preparedClientId == client.Id &&
            _preparedFinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase);
        var priorBreakupPeriodKey = sameScope && HasSelectedBreakup ? _selectedBreakupPeriodKey : string.Empty;
        var priorBreakupColumnKey = sameScope && HasSelectedBreakup ? _selectedBreakupColumnKey : string.Empty;
        var priorReturnPeriodKey = sameScope ? SelectedReturn?.PeriodKey : null;
        var priorSourceReturnId = sameScope ? SelectedSourceReturn?.PersistentId : null;

        Rows.Clear();
        Returns.Clear();
        SourceReturns.Clear();
        LedgerPeriods.Clear();
        PaymentRows.Clear();
        LiabilityBreakupRows.Clear();
        RawFields.Clear();
        NilSalesOptions.Clear();
        SelectedReturn = null;
        SelectedSourceReturn = null;
        _taxBreakupsHydrated = false;
        if (!sameScope)
            ClearSelectedBreakup();

        if (client is null)
        {
            _preparedClientId = 0;
            _preparedFinancialYear = string.Empty;
            _lastWarmGstFingerprint = string.Empty;
            StatusText = "Open a client to use GSTR-3B reconciliation.";
            NotifySummary();
            return;
        }

        var detectedFrequency = _refreshCoordinator.DetectFilingFrequency(client);
        var settings = _journalRepository.GetSettings(client.Id, client.FinancialYear);
        ReportingFrequency = detectedFrequency.Length > 0
            ? detectedFrequency
            : string.IsNullOrWhiteSpace(settings.FilingFrequency)
                ? "Monthly"
                : settings.FilingFrequency;

        var frequencyChanged = detectedFrequency.Length > 0 &&
            !settings.FilingFrequency.Equals(detectedFrequency, StringComparison.OrdinalIgnoreCase);
        if (frequencyChanged)
        {
            settings.FilingFrequency = detectedFrequency;
            _journalRepository.SaveSettings(settings);
        }

        var nilSalesOptions = _refreshCoordinator.GetNilSalesOptions(client).ToArray();
        foreach (var option in nilSalesOptions)
        {
            NilSalesOptions.Add(option);
        }

        var storedRows = _repository.GetReconciliation(client.Id, client.FinancialYear);
        if (frequencyChanged || NeedsRegrouping(storedRows, ReportingFrequency))
        {
            _reconciliationService.Reconcile(client.Id, client.FinancialYear);
            storedRows = _repository.GetReconciliation(client.Id, client.FinancialYear);
        }

        foreach (var row in storedRows)
        {
            Rows.Add(row);
        }
        EnsureTaxBreakupsHydrated();

        var sourceReturns = _repository.GetReturns(client.Id, client.FinancialYear);
        foreach (var row in sourceReturns)
        {
            SourceReturns.Add(row);
        }
        foreach (var row in GstReconciliationService.AggregateReturns(sourceReturns, ReportingFrequency))
        {
            Returns.Add(row);
        }

        var rawLedgers = _repository.GetLedgerPeriods(client.Id, client.FinancialYear);
        foreach (var row in GstReconciliationService.AggregateLedgerPeriods(rawLedgers, ReportingFrequency))
        {
            LedgerPeriods.Add(row);
        }

        SelectedReturn = !string.IsNullOrWhiteSpace(priorReturnPeriodKey)
            ? Returns.FirstOrDefault(row => row.PeriodKey.Equals(priorReturnPeriodKey, StringComparison.OrdinalIgnoreCase)) ?? Returns.FirstOrDefault()
            : Returns.FirstOrDefault();
        SelectedSourceReturn = priorSourceReturnId is > 0
            ? SourceReturns.FirstOrDefault(row => row.PersistentId == priorSourceReturnId.Value) ?? SourceReturns.FirstOrDefault()
            : SourceReturns.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(_pendingPeriodSelectionKey))
        {
            var pending = _pendingPeriodSelectionKey;
            _pendingPeriodSelectionKey = string.Empty;
            ApplyReconciliationPeriodSelection(pending);
        }
        else if (priorBreakupPeriodKey.Length > 0)
        {
            var matchedRow = Rows.FirstOrDefault(row =>
                row.PeriodKey.Equals(priorBreakupPeriodKey, StringComparison.OrdinalIgnoreCase));
            if (matchedRow is not null)
                ShowBreakupForSelection(matchedRow, priorBreakupColumnKey.Length > 0 ? priorBreakupColumnKey : null);
            else
                ClearSelectedBreakup();
        }
        StatusText =
            $"{ReportingFrequency} workbook-parity reconciliation: {Rows.Count:N0} periods, " +
            $"{MatchedCount:N0} matched, {DifferenceCount:N0} mismatches and " +
            $"{MissingCount:N0} missing-return/ledger periods. " +
            "Tables 3.1, 3.1.1, 3.2, all Table 4 rows, Tables 5/5.1, the full Table 6.1 matrix and liability breakup are retained from each imported PDF.";
        _preparedClientId = client.Id;
        _preparedFinancialYear = client.FinancialYear;
        _lastWarmGstFingerprint = ComputeGstSnapshotFingerprint(
            ReportingFrequency,
            storedRows,
            sourceReturns,
            rawLedgers,
            nilSalesOptions);
        NotifySummary();
    }

    public void SelectPeriod(string monthPeriodKey)
    {
        if (string.IsNullOrWhiteSpace(monthPeriodKey)) return;
        var target = monthPeriodKey.Trim();
        var aggregateKey = target;
        if (target.Length == 6 && DateTime.TryParseExact(target + "01", "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var month))
            aggregateKey = GstJournalGenerationService.PeriodKey(month, ReportingFrequency);

        var source = SourceReturns.FirstOrDefault(row => row.PeriodKey.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (source is null && ReportingFrequency.Contains("Quarter", StringComparison.OrdinalIgnoreCase))
        {
            source = SourceReturns
                .Where(row => row.PeriodKey.Length == 6 && DateTime.TryParseExact(
                    row.PeriodKey + "01", "yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
                .Where(row =>
                {
                    _ = DateTime.TryParseExact(row.PeriodKey + "01", "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var sourceMonth);
                    return GstJournalGenerationService.PeriodKey(sourceMonth, ReportingFrequency)
                        .Equals(aggregateKey, StringComparison.OrdinalIgnoreCase);
                })
                .OrderByDescending(row => row.PeriodKey, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        if (source is not null) SelectedSourceReturn = source;

        var aggregate = Returns.FirstOrDefault(row => row.PeriodKey.Equals(aggregateKey, StringComparison.OrdinalIgnoreCase));
        if (aggregate is not null) SelectedReturn = aggregate;
    }

    public void SelectReconciliationPeriod(string? monthPeriodKey)
    {
        if (string.IsNullOrWhiteSpace(monthPeriodKey)) return;
        var target = monthPeriodKey.Trim();
        SelectedTabIndex = 0;
        if (Rows.Count == 0)
        {
            _pendingPeriodSelectionKey = target;
            return;
        }

        _pendingPeriodSelectionKey = string.Empty;
        ApplyReconciliationPeriodSelection(target);
    }

    private void ApplyReconciliationPeriodSelection(string periodKey)
    {
        var aggregateKey = periodKey.Trim();
        if (aggregateKey.Length == 6 &&
            DateTime.TryParseExact(
                aggregateKey + "01",
                "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var month))
        {
            aggregateKey = GstJournalGenerationService.PeriodKey(month, ReportingFrequency);
        }

        SelectPeriod(periodKey);
        var matchedRow = Rows.FirstOrDefault(row =>
                row.PeriodKey.Equals(aggregateKey, StringComparison.OrdinalIgnoreCase))
            ?? Rows.FirstOrDefault(row =>
                row.PeriodKey.Equals(periodKey, StringComparison.OrdinalIgnoreCase));
        if (matchedRow is not null)
        {
            SelectedReconciliationRow = matchedRow;
            ShowBreakupForSelection(matchedRow, null);
        }
    }

    public sealed record GstPdfOption(string PeriodKey, string PeriodLabel, string FilePath, string FileName);

    public sealed record GstLedgerJumpOption(
        string LedgerType,
        string DisplayLabel,
        GstLedgerImportService.GstLedgerCellLocation Location);

    public IReadOnlyList<GstPdfOption> ResolveReturnPdfOptions(string? periodKey)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || string.IsNullOrWhiteSpace(periodKey))
            return [];

        var coveredKeys = GstPeriodNavigationHelper.GetCoveredMonthKeys(periodKey, ReportingFrequency);
        if (coveredKeys.Count == 0) coveredKeys = [periodKey.Trim()];

        var searchFolders = GetEvidenceSearchFolders(client);
        var options = new List<GstPdfOption>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var monthKey in coveredKeys)
        {
            var matchingSources = SourceReturns
                .Where(row => row.PeriodKey.Equals(monthKey, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var portalStatePaths = SafeGetPortalSourcePaths(client.Id, client.FinancialYear, "GSTR-3B", monthKey, client.Gstin);
            var mmYyyy = monthKey.Length == 6 ? $"{monthKey[4..6]}{monthKey[..4]}" : string.Empty;

            if (matchingSources.Length > 0)
            {
                foreach (var src in matchingSources)
                {
                    var resolved = GstEvidenceLauncherService.ResolveExistingFilePaths(
                        src.SourcePath,
                        portalStatePaths,
                        searchFolders,
                        string.IsNullOrWhiteSpace(src.Gstin) ? client.Gstin : src.Gstin,
                        mmYyyy);
                    foreach (var filePath in resolved)
                    {
                        if (!seenPaths.Add(filePath)) continue;
                        var label = !string.IsNullOrWhiteSpace(src.PeriodLabel)
                            ? src.PeriodLabel
                            : GstPeriodNavigationHelper.BuildPeriodShortLabel(monthKey, "Monthly");
                        options.Add(new GstPdfOption(monthKey, label, filePath, System.IO.Path.GetFileName(filePath)));
                    }
                }
            }
            else
            {
                var resolved = GstEvidenceLauncherService.ResolveExistingFilePaths(
                    null,
                    portalStatePaths,
                    searchFolders,
                    client.Gstin,
                    mmYyyy);
                foreach (var filePath in resolved)
                {
                    if (!seenPaths.Add(filePath)) continue;
                    var label = GstPeriodNavigationHelper.BuildPeriodShortLabel(monthKey, "Monthly");
                    options.Add(new GstPdfOption(monthKey, label, filePath, System.IO.Path.GetFileName(filePath)));
                }
            }
        }

        if (options.Count == 0)
        {
            var agg = Returns.FirstOrDefault(r => r.PeriodKey.Equals(periodKey.Trim(), StringComparison.OrdinalIgnoreCase));
            if (agg is not null)
            {
                var portalStatePaths = SafeGetPortalSourcePaths(client.Id, client.FinancialYear, "GSTR-3B", agg.PeriodKey, client.Gstin);
                var resolved = GstEvidenceLauncherService.ResolveExistingFilePaths(
                    agg.SourcePath,
                    portalStatePaths,
                    searchFolders,
                    string.IsNullOrWhiteSpace(agg.Gstin) ? client.Gstin : agg.Gstin,
                    agg.PeriodKey.Length == 6 ? $"{agg.PeriodKey[4..6]}{agg.PeriodKey[..4]}" : string.Empty);
                foreach (var filePath in resolved)
                {
                    if (!seenPaths.Add(filePath)) continue;
                    options.Add(new GstPdfOption(agg.PeriodKey, agg.PeriodLabel, filePath, System.IO.Path.GetFileName(filePath)));
                }
            }
        }

        return options;
    }

    public GstEvidenceLauncherService.LaunchResult OpenGstr3bPdf(GstPdfOption option)
    {
        var result = GstEvidenceLauncherService.OpenFileWithDefaultApp(option.FilePath, $"GSTR-3B ({option.PeriodLabel})");
        StatusText = result.Message;
        return result;
    }

    public IReadOnlyList<GstLedgerJumpOption> ResolveLedgerJumpOptions(
        string? periodKey,
        string? ledgerTypeFilter = null,
        string? taxHead = null,
        bool useOpeningRow = false)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || string.IsNullOrWhiteSpace(periodKey))
            return [];

        var coveredKeys = GstPeriodNavigationHelper.GetCoveredMonthKeys(periodKey, ReportingFrequency);
        var effectiveTargetMonth = useOpeningRow
            ? (coveredKeys.FirstOrDefault() ?? periodKey.Trim())
            : (coveredKeys.LastOrDefault() ?? periodKey.Trim());

        var searchFolders = GetEvidenceSearchFolders(client);
        var rawLedgers = _repository.GetLedgerPeriods(client.Id, client.FinancialYear);
        var requestedTypes = string.IsNullOrWhiteSpace(ledgerTypeFilter)
            ? new[] { "Electronic Credit Ledger", "Electronic Cash Ledger" }
            : new[] { ledgerTypeFilter };

        var options = new List<GstLedgerJumpOption>();
        foreach (var ledgerType in requestedTypes)
        {
            var matchedRecord = rawLedgers
                .Where(row => row.LedgerType.Equals(ledgerType, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(row => row.PeriodKey.Equals(effectiveTargetMonth, StringComparison.OrdinalIgnoreCase) ? 2 :
                    coveredKeys.Contains(row.PeriodKey, StringComparer.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(row => row.PeriodKey, StringComparer.Ordinal)
                .FirstOrDefault()
                ?? LedgerPeriods.FirstOrDefault(row =>
                    row.LedgerType.Equals(ledgerType, StringComparison.OrdinalIgnoreCase) &&
                    row.PeriodKey.Equals(periodKey.Trim(), StringComparison.OrdinalIgnoreCase));

            var portalStatePaths = SafeGetPortalSourcePaths(client.Id, client.FinancialYear, ledgerType, null, client.Gstin);
            var resolvedFiles = GstEvidenceLauncherService.ResolveExistingFilePaths(
                matchedRecord?.SourcePath,
                portalStatePaths,
                searchFolders);

            foreach (var filePath in resolvedFiles)
            {
                var location = GstLedgerImportService.LocatePeriodBalanceCell(
                    filePath,
                    ledgerType,
                    client.FinancialYear,
                    effectiveTargetMonth,
                    taxHead,
                    useOpeningRow);
                if (location is null) continue;

                var shortLedger = ledgerType.Contains("Credit", StringComparison.OrdinalIgnoreCase)
                    ? "Credit Ledger"
                    : "Cash Ledger";
                var cellLabel = string.IsNullOrWhiteSpace(location.SheetName)
                    ? location.PrimaryCellAddress
                    : $"{location.SheetName}!{location.PrimaryCellAddress}";
                var carryTag = location.IsCarriedForward
                    ? $" · carried from {GstPeriodNavigationHelper.BuildPeriodShortLabel(location.MatchedPeriodKey, "Monthly")}"
                    : string.Empty;
                options.Add(new GstLedgerJumpOption(
                    ledgerType,
                    $"Open {shortLedger} in Excel ({cellLabel}{carryTag})",
                    location));
                break;
            }
        }

        return options;
    }

    public async Task<GstEvidenceLauncherService.LaunchResult> OpenLedgerJumpOptionAsync(GstLedgerJumpOption option)
    {
        var loc = option.Location;
        var note = loc.IsCarriedForward
            ? $"zero movement this month; carried from {GstPeriodNavigationHelper.BuildPeriodShortLabel(loc.MatchedPeriodKey, "Monthly")}"
            : null;
        StatusText = $"Opening {System.IO.Path.GetFileName(loc.SourcePath)} at {loc.PrimaryCellAddress}…";
        var result = await GstEvidenceLauncherService.OpenExcelAtCellAsync(
            loc.SourcePath,
            loc.SheetName,
            loc.PrimaryCellAddress,
            loc.RowRangeAddress,
            note);
        StatusText = result.Message;
        return result;
    }

    public void ReportEvidenceStatus(string message) => StatusText = message;

    private IReadOnlyList<string> SafeGetPortalSourcePaths(
        long clientId,
        string financialYear,
        string sourceType,
        string? periodKey,
        string? gstin)
    {
        try
        {
            return _repository.GetPortalSourcePaths(clientId, financialYear, sourceType, periodKey, gstin);
        }
        catch
        {
            return [];
        }
    }

    private IReadOnlyList<string> GetEvidenceSearchFolders(AccountingAutomationHub.Domain.Clients.ClientProfile client)
    {
        var folders = new List<string>();
        try
        {
            var autoRepo = new SqliteAutomationRepository();
            autoRepo.Initialize();
            foreach (var folder in autoRepo.GetFolders())
            {
                if (folder.ClientId == client.Id &&
                    folder.FinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(folder.FolderPath))
                {
                    folders.Add(folder.FolderPath);
                }
            }
        }
        catch
        {
            // Ignore when running isolated tests without automation DB.
        }

        if (!string.IsNullOrWhiteSpace(_eReturnsRootContext.RootPath))
            folders.Add(_eReturnsRootContext.RootPath);

        return folders;
    }

    private void NotifySelectedPeriodLinksChanged()
    {
        OnPropertyChanged(nameof(ActivePeriodKey));
        OnPropertyChanged(nameof(ActivePeriodTag));
        OnPropertyChanged(nameof(OpenSalesButtonLabel));
        OnPropertyChanged(nameof(OpenPurchaseButtonLabel));
        OnPropertyChanged(nameof(OpenJournalButtonLabel));
        OnPropertyChanged(nameof(HasActiveReturnPdf));
        OnPropertyChanged(nameof(HasActiveCreditLedger));
        OnPropertyChanged(nameof(HasActiveCashLedger));
    }

    private static bool NeedsRegrouping(
        IReadOnlyCollection<GstReconciliationRow> rows,
        string filingFrequency)
    {
        if (rows.Count == 0)
        {
            return false;
        }

        var quarterly = filingFrequency.Contains("Quarter", StringComparison.OrdinalIgnoreCase);
        return quarterly
            ? rows.Any(row => row.PeriodKey.Length == 6 &&
                int.TryParse(row.PeriodKey.AsSpan(4, 2), out var month) &&
                month is not (3 or 6 or 9 or 12))
            : false;
    }

    private void RebuildSelectedReturnDetails()
    {
        PaymentRows.Clear();
        LiabilityBreakupRows.Clear();
        var row = SelectedReturn;
        if (row is null)
        {
            return;
        }

        foreach (var payment in row.PaymentRows)
        {
            PaymentRows.Add(payment);
        }
        foreach (var liability in row.LiabilityBreakup)
        {
            LiabilityBreakupRows.Add(liability);
        }
    }

    private void RebuildSelectedSourceDetails()
    {
        RawFields.Clear();
        var row = SelectedSourceReturn;
        if (row is null)
        {
            SelectedRawText = string.Empty;
            return;
        }

        if (row.RawFields.Count > 0)
        {
            foreach (var field in row.RawFields)
            {
                AddRaw(SectionForRawField(field.Key), field.Key, field.Value);
            }
        }
        else
        {
            // Compatibility fallback for records imported before v3.0.5.
            AddRaw("Identity", "period", row.PeriodLabel);
            AddRaw("Identity", "month_key", row.PeriodKey);
            AddRaw("Identity", "gstin", row.Gstin);
            AddRaw("Identity", "legal_name", row.LegalName);
            AddRaw("Identity", "trade_name", row.TradeName);
            AddRaw("Identity", "year", row.FinancialYear);
            AddRaw("Identity", "arn", row.Arn);
            AddRaw("Identity", "arn_date", row.ArnDate?.ToString("dd-MM-yyyy") ?? string.Empty);
            AddRaw("Identity", "file_path", row.SourcePath);
            AddRaw("Table 3.1(a)", "table_3_1.outward_taxable.taxable_value", row.OutwardTaxable);
            AddRaw("Table 3.1(a)", "table_3_1.outward_taxable.igst", row.OutwardIgst);
            AddRaw("Table 3.1(a)", "table_3_1.outward_taxable.cgst", row.OutwardCgst);
            AddRaw("Table 3.1(a)", "table_3_1.outward_taxable.sgst", row.OutwardSgst);
            AddRaw("Table 3.1(a)", "table_3_1.outward_taxable.cess", row.OutwardCess);
            AddRaw("Table 3.1(d)", "table_3_1.inward_rcm.taxable_value", row.RcmTaxable);
            AddRaw("Table 3.1(d)", "table_3_1.inward_rcm.igst", row.RcmIgst);
            AddRaw("Table 3.1(d)", "table_3_1.inward_rcm.cgst", row.RcmCgst);
            AddRaw("Table 3.1(d)", "table_3_1.inward_rcm.sgst", row.RcmSgst);
            AddRaw("Table 3.1(d)", "table_3_1.inward_rcm.cess", row.RcmCess);
            AddRaw("Table 4(C)", "table_4_itc.net_itc.igst", row.NetItcIgst);
            AddRaw("Table 4(C)", "table_4_itc.net_itc.cgst", row.NetItcCgst);
            AddRaw("Table 4(C)", "table_4_itc.net_itc.sgst", row.NetItcSgst);
            AddRaw("Table 4(C)", "table_4_itc.net_itc.cess", row.NetItcCess);
        }

        AddRaw("Parser", "parse_valid", row.ParseValid ? "Yes" : "No");
        AddRaw("Parser", "parse_notes", row.ParseNotes);
        SelectedRawText = row.RawText;
    }

    private static string SectionForRawField(string key)
    {
        if (key.StartsWith("table_3_1_1", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 3.1.1";
        }
        if (key.StartsWith("table_3_1", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 3.1";
        }
        if (key.StartsWith("table_3_2", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 3.2";
        }
        if (key.StartsWith("table_4", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 4";
        }
        if (key.StartsWith("table_5_1", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 5.1";
        }
        if (key.StartsWith("table_5", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 5";
        }
        if (key.StartsWith("table_6_1", StringComparison.OrdinalIgnoreCase))
        {
            return "Table 6.1";
        }
        if (key.StartsWith("liability_breakup", StringComparison.OrdinalIgnoreCase))
        {
            return "Liability Breakup";
        }
        if (key.StartsWith("raw_", StringComparison.OrdinalIgnoreCase))
        {
            return "Parser";
        }
        return "Identity";
    }

    private void AddRaw(string section, string field, decimal value) =>
        AddRaw(section, field, value.ToString("N2"));

    private void AddRaw(string section, string field, string value) =>
        RawFields.Add(new GstRawFieldRow
        {
            Section = section,
            Field = field,
            Value = value
        });

    private async Task RefreshAccountingAsync()
    {
        var client = _clientContext.CurrentClient;
        if (client is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "Rebuilding GST Journal and GSTR-3B books reconciliation from current Purchase/Sales data...";
            var refreshStatus = await _refreshCoordinator.RefreshAsync(client);
            if (_clientContext.CurrentClient?.Id != client.Id || !_isPageActive)
            {
                return;
            }
            Refresh();
            StatusText = refreshStatus;
        }
        catch (Exception exception)
        {
            StatusText = $"GST books refresh failed: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AutoImportPortalAsync(bool force)
    {
        if (!CanImportGst)
        {
            StatusText = DesktopPermissionService.DeniedMessage(_governanceRepository, GovernancePermissions.GstImport, "import or refresh GST portal evidence");
            return;
        }
        var client = _clientContext.CurrentClient;
        if (client is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "Scanning E-returns and Windows Downloads for GSTR-3B, Credit Ledger and Cash Ledger files…";
            var result = await Task.Run(() => _autoImportService.ImportAvailable(
                client,
                _eReturnsRootContext.RootPath,
                force));

            if (_clientContext.CurrentClient?.Id != client.Id)
            {
                return;
            }

            if (!force && result.CacheHit)
            {
                StatusText = "Portal source cache checked. No source version changed, so nothing was re-imported.";
                return;
            }

            // Current Excel applies automatic filing-frequency / Nil-Sales controls
            // when fresh GSTR-3B store rows are loaded, not on every ordinary refresh.
            _refreshCoordinator.ApplyAutomaticNilSalesControls(client);
            var refreshStatus = await _refreshCoordinator.RefreshAsync(client);
            PublishCommittedGstImport(
                client.Id,
                client.FinancialYear,
                result.Gstr3bPeriods + result.CreditLedgerPeriods + result.CashLedgerPeriods,
                _eReturnsRootContext.RootPath,
                force ? "Manual Portal Rescan" : "Automatic GST Import");
            if (!_isPageActive) return;
            Refresh();
            StatusText =
                $"Automatic portal import completed: {result.Gstr3bPeriods:N0} GSTR-3B periods, " +
                $"{result.CreditLedgerPeriods:N0} Credit Ledger periods and " +
                $"{result.CashLedgerPeriods:N0} Cash Ledger periods. " +
                $"{result.Warnings.Count:N0} files require review. {refreshStatus}";
        }
        catch (Exception exception)
        {
            StatusText = $"Automatic GST portal import failed: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ImportGstr3bAsync()
    {
        if (!CanImportGst)
        {
            StatusText = DesktopPermissionService.DeniedMessage(_governanceRepository, GovernancePermissions.GstImport, "import GSTR-3B");
            return;
        }
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Manual fallback: import GSTR-3B PDF files",
            Filter = "PDF files (*.pdf)|*.pdf",
            Multiselect = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = _gstr3bImportService.Import(
                dialog.FileNames,
                client.Id,
                client.FinancialYear,
                client.Gstin,
                client.AdditionalGstins);
            _refreshCoordinator.ApplyAutomaticNilSalesControls(client);
            await _refreshCoordinator.RefreshAsync(client);
            if (result.PeriodsImported > 0)
                PublishCommittedGstImport(client.Id, client.FinancialYear, result.PeriodsImported, dialog.FileNames.FirstOrDefault() ?? string.Empty, "Manual Import");
            if (_isPageActive) Refresh();
            StatusText =
                $"Manual fallback imported {result.PeriodsImported:N0} GSTR-3B periods; " +
                $"{result.Warnings.Count:N0} files require review.";
        }
        catch (Exception exception)
        {
            StatusText = $"GSTR-3B import failed: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task EditSelectedPeriodAsync()
    {
        if (!CanControlGst)
        {
            StatusText = DesktopPermissionService.DeniedMessage(
                _governanceRepository,
                GovernancePermissions.GstControl,
                "edit a GSTR-3B period");
            return;
        }

        var client = _clientContext.CurrentClient;
        var row = SelectedSourceReturn;
        if (client is null || row is null || row.PersistentId <= 0) return;

        var periodBox = new TextBox
        {
            Text = row.PeriodKey,
            MinWidth = 180,
            Margin = new Thickness(0, 4, 0, 10)
        };
        var labelBox = new TextBox
        {
            Text = row.PeriodLabel,
            MinWidth = 260,
            Margin = new Thickness(0, 4, 0, 10)
        };
        var frequencyBox = new ComboBox
        {
            ItemsSource = new[] { "Monthly", "Quarterly" },
            SelectedItem = row.FilingFrequency.Contains("Quarter", StringComparison.OrdinalIgnoreCase)
                ? "Quarterly"
                : "Monthly",
            MinWidth = 180,
            Margin = new Thickness(0, 4, 0, 10)
        };

        var saveButton = new Button
        {
            Content = "Save",
            MinWidth = 90,
            Padding = new Thickness(12, 6, 12, 6),
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var cancelButton = new Button
        {
            Content = "Cancel",
            MinWidth = 90,
            Padding = new Thickness(12, 6, 12, 6),
            IsCancel = true
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "Month Key (YYYYMM)",
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(periodBox);
        panel.Children.Add(new TextBlock
        {
            Text = "Period Label",
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(labelBox);
        panel.Children.Add(new TextBlock
        {
            Text = "Filing Frequency",
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(frequencyBox);
        panel.Children.Add(new TextBlock
        {
            Text = $"Last Edited: {row.LastEditedDisplay}",
            Margin = new Thickness(0, 2, 0, 14),
            Foreground = System.Windows.Media.Brushes.DimGray
        });
        panel.Children.Add(buttons);

        var editor = new Window
        {
            Title = $"Edit GST Period - {row.SourceFileName}",
            Content = panel,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = System.Windows.Application.Current?.MainWindow
        };
        saveButton.Click += (_, _) => editor.DialogResult = true;

        if (editor.ShowDialog() != true) return;

        var periodKey = periodBox.Text.Trim();
        if (!IsValidPeriodForFinancialYear(periodKey, client.FinancialYear))
        {
            MessageBox.Show(
                editor.Owner,
                $"Enter a valid YYYYMM period inside FY {client.FinancialYear}.",
                "Invalid GST Period",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var label = labelBox.Text.Trim();
        if (label.Length == 0 &&
            DateTime.TryParseExact(
                periodKey + "01",
                "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var month))
        {
            label = month.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        }

        var frequency = frequencyBox.SelectedItem?.ToString() ?? "Monthly";
        IsBusy = true;
        try
        {
            var editedUtc = await Task.Run(() =>
                _repository.UpdateReturnPeriod(
                    row.PersistentId,
                    periodKey,
                    label,
                    frequency));

            if (!editedUtc.HasValue)
            {
                StatusText = "Period information is unchanged. Nothing was written and the cached source remains valid.";
                return;
            }

            // Manual edits do not invalidate the source fingerprint. Background checking
            // therefore preserves the edit until a genuinely newer/different source version
            // appears or the user explicitly chooses Reimport Portal Files.
            await Task.Run(() => _reconciliationService.Reconcile(client.Id, client.FinancialYear));
            var refreshed = await Task.Run(() => _repository.GetReturns(client.Id, client.FinancialYear));
            SourceReturns.ReplaceRange(refreshed);
            Returns.ReplaceRange(GstReconciliationService.AggregateReturns(refreshed, ReportingFrequency));
            SelectedSourceReturn = SourceReturns.FirstOrDefault(item => item.PersistentId == row.PersistentId)
                ?? SourceReturns.FirstOrDefault(item => item.PeriodKey.Equals(periodKey, StringComparison.OrdinalIgnoreCase));
            SelectedReturn = Returns.FirstOrDefault(item =>
                item.PeriodKey.Equals(
                    GstJournalGenerationService.PeriodKey(
                        new DateTime(int.Parse(periodKey[..4]), int.Parse(periodKey[4..]), 1),
                        ReportingFrequency),
                    StringComparison.OrdinalIgnoreCase));

            _liveChangeHub.Publish(
                client.Id,
                client.FinancialYear,
                AccountingLiveArea.Gst,
                $"GSTR-3B period edited to {periodKey}; Last Edited {editedUtc.Value.ToLocalTime():dd-MM-yyyy HH:mm:ss}");

            StatusText =
                $"GST period saved. Last Edited: {editedUtc.Value.ToLocalTime():dd-MM-yyyy HH:mm:ss}. " +
                "The same cached source will not re-import; a newer/different source version will auto-import.";
        }
        catch (Exception exception)
        {
            StatusText = $"GST period edit failed: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
            EditPeriodCommand.RaiseCanExecuteChanged();
        }
    }

    private static bool IsValidPeriodForFinancialYear(string periodKey, string financialYear)
    {
        if (periodKey.Length != 6 ||
            !int.TryParse(periodKey[..4], out var year) ||
            !int.TryParse(periodKey[4..], out var month) ||
            month is < 1 or > 12)
            return false;

        var startText = new string(financialYear
            .TakeWhile(character => character != '-')
            .Where(char.IsDigit)
            .ToArray());
        if (!int.TryParse(startText, out var startYear)) return false;
        return month >= 4 ? year == startYear : year == startYear + 1;
    }

    public async Task AutoSaveNilSalesSelectionsAsync()
    {
        if (IsBusy) return;
        await ApplyNilSalesSelectionsAsync(autoTriggered: true);
    }

    private Task ApplyNilSalesSelectionsAsync() => ApplyNilSalesSelectionsAsync(autoTriggered: false);

    private async Task ApplyNilSalesSelectionsAsync(bool autoTriggered)
    {
        if (!CanControlGst)
        {
            StatusText = DesktopPermissionService.DeniedMessage(_governanceRepository, GovernancePermissions.GstControl, "change GST Nil Sales controls");
            return;
        }
        var client = _clientContext.CurrentClient;
        if (client is null) return;

        IsBusy = true;
        try
        {
            var selected = NilSalesOptions
                .Where(row => row.IsSelected && !row.IsConflict)
                .Select(row => row.PeriodKey)
                .ToArray();
            var refreshStatus = await _refreshCoordinator.SaveNilSalesSelectionsAsync(client, selected);
            if (_isPageActive) Refresh();
            StatusText = autoTriggered
                ? $"Nil Return/Nil Sales selection auto-saved and applied. Selected: {selected.Length:N0}. " +
                  $"Portal/books conflicts: {NilSalesConflictCount:N0}. {refreshStatus}"
                : $"Nil Sales periods saved: {selected.Length:N0}. " +
                  $"Portal/books conflicts: {NilSalesConflictCount:N0}. {refreshStatus}";
        }
        catch (Exception exception)
        {
            StatusText = $"Nil Sales periods were not saved: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ImportLedgerAsync(string ledgerType)
    {
        if (!CanImportGst)
        {
            StatusText = DesktopPermissionService.DeniedMessage(_governanceRepository, GovernancePermissions.GstImport, $"import {ledgerType}");
            return;
        }
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = $"Manual fallback: import {ledgerType}",
            Filter = "GST ledger files (*.xlsx;*.xlsm;*.csv)|*.xlsx;*.xlsm;*.csv|Excel files (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|CSV files (*.csv)|*.csv",
            Multiselect = false
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = _ledgerImportService.Import(
                dialog.FileName,
                ledgerType,
                client.Id,
                client.FinancialYear,
                client.Gstin,
                client.AdditionalGstins);
            await _refreshCoordinator.RefreshAsync(client);
            if (result.PeriodsImported > 0)
                PublishCommittedGstImport(client.Id, client.FinancialYear, result.PeriodsImported, dialog.FileName, "Manual Import");
            if (_isPageActive) Refresh();
            StatusText = $"Manual fallback imported {result.PeriodsImported:N0} {ledgerType} periods.";
        }
        catch (Exception exception)
        {
            StatusText = $"{ledgerType} import failed: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void PublishCommittedGstImport(
        long clientId,
        string financialYear,
        int recordCount,
        string sourcePath,
        string importMethod)
    {
        if (recordCount <= 0) return;
        if (_automationService is not null)
        {
            _automationService.PublishCommittedAccountingImport(
                clientId, financialYear, "GST", recordCount, sourcePath, importMethod);
            return;
        }

        _liveChangeHub.Publish(clientId, financialYear, AccountingLiveArea.Gst, $"{importMethod} committed GST");
    }

    private void OnClientContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ActiveClientContext.CurrentClient))
        {
            _preparedClientId = 0;
            _preparedFinancialYear = string.Empty;
            _lastWarmGstFingerprint = string.Empty;
            _taxBreakupsHydrated = false;
            ClearSelectedBreakup();
            if (_isPageActive) StatusText = "GSTR-3B is preparing in the background.";
            OnPropertyChanged(nameof(CanViewGst));
            OnPropertyChanged(nameof(CanImportGst));
            OnPropertyChanged(nameof(CanControlGst));
            OnPropertyChanged(nameof(IsGstReadOnly));
            OnPropertyChanged(nameof(GstPermissionSummary));
            RefreshCommand.RaiseCanExecuteChanged();
            ExportReconciliationCsvCommand.RaiseCanExecuteChanged();
            AutoImportCommand.RaiseCanExecuteChanged();
            ImportGstr3bCommand.RaiseCanExecuteChanged();
            ImportCreditLedgerCommand.RaiseCanExecuteChanged();
            ImportCashLedgerCommand.RaiseCanExecuteChanged();
            ReconcileCommand.RaiseCanExecuteChanged();
            ApplyNilSalesCommand.RaiseCanExecuteChanged();
        }
    }

    private void OnEReturnsRootContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EReturnsRootContext.RootPath))
        {
            if (_isPageActive) Refresh();
        }
    }

    public void ShowBreakupForSelection(GstReconciliationRow? row, string? columnKey)
    {
        if (row is null)
        {
            ClearSelectedBreakup();
            return;
        }

        EnsureTaxBreakupsHydrated();

        var breakup = row.TaxBreakup ?? new GstReconciliationTaxBreakup();
        var key = (columnKey ?? string.Empty).Trim();
        var items = new List<GstBreakupDisplayRow>();
        var title = string.Empty;
        var subtitle = string.Empty;
        var warning = string.Empty;

        switch (key)
        {
            case nameof(GstReconciliationRow.BooksOutput):
            case nameof(GstReconciliationRow.PortalOutput):
            case nameof(GstReconciliationRow.OutputDifference):
            {
                title = $"{row.PeriodLabel} · Output Tax Breakup (Table 3.1a)";
                subtitle = $"Selected: {FriendlyColumnName(key)} · IGST, CGST, SGST & Cess split";
                var diff = GstTaxHeadAmounts.Subtract(breakup.BooksOutput, breakup.PortalOutput);
                items.Add(BuildBreakupRow("Books Output", breakup.BooksOutput, useAllHeads: breakup.BooksOutput.HasCess, isHighlighted: key == nameof(GstReconciliationRow.BooksOutput)));
                items.Add(BuildBreakupRow("3B Output", breakup.PortalOutput, useAllHeads: breakup.PortalOutput.HasCess, isHighlighted: key == nameof(GstReconciliationRow.PortalOutput)));
                items.Add(BuildBreakupRow("Output Diff (Books - 3B)", diff, useAllHeads: diff.HasCess, isHighlighted: key == nameof(GstReconciliationRow.OutputDifference), isDifference: true));
                warning = BuildHiddenHeadMismatchWarning("Output", row.OutputDifference, diff);
                break;
            }
            case nameof(GstReconciliationRow.BooksRcmTaxable):
            case nameof(GstReconciliationRow.PortalRcmTaxable):
            case nameof(GstReconciliationRow.RcmTaxableDifference):
            case nameof(GstReconciliationRow.BooksRcmLiabilityGst):
            case nameof(GstReconciliationRow.PortalRcmGst):
            case nameof(GstReconciliationRow.RcmGstDifference):
            {
                title = $"{row.PeriodLabel} · RCM Tax Breakup (Table 3.1d)";
                subtitle = $"Selected: {FriendlyColumnName(key)} · Books RCM Taxable {FormatInr(row.BooksRcmTaxable)} vs 3B RCM Taxable {FormatInr(row.PortalRcmTaxable)}";
                var diff = GstTaxHeadAmounts.Subtract(breakup.BooksRcmLiability, breakup.PortalRcmGst);
                items.Add(BuildBreakupRow("Books RCM Liability GST", breakup.BooksRcmLiability, useAllHeads: breakup.BooksRcmLiability.HasCess, isHighlighted: key == nameof(GstReconciliationRow.BooksRcmLiabilityGst)));
                items.Add(BuildBreakupRow("3B RCM GST", breakup.PortalRcmGst, useAllHeads: breakup.PortalRcmGst.HasCess, isHighlighted: key == nameof(GstReconciliationRow.PortalRcmGst)));
                items.Add(BuildBreakupRow("RCM GST Diff (Books - 3B)", diff, useAllHeads: diff.HasCess, isHighlighted: key == nameof(GstReconciliationRow.RcmGstDifference), isDifference: true));
                if (breakup.BooksRcmClaimedItc.HasAny)
                {
                    items.Add(BuildBreakupRow("Books RCM ITC Claimed", breakup.BooksRcmClaimedItc, useAllHeads: breakup.BooksRcmClaimedItc.HasCess));
                }
                warning = BuildHiddenHeadMismatchWarning("RCM GST", row.RcmGstDifference, diff);
                break;
            }
            case nameof(GstReconciliationRow.BooksItc):
            case nameof(GstReconciliationRow.PortalItc):
            case nameof(GstReconciliationRow.ItcDifference):
            {
                title = $"{row.PeriodLabel} · Input Tax Credit Breakup (Table 4C)";
                subtitle = $"Selected: {FriendlyColumnName(key)} · Books Normal + RCM Claimed ITC vs 3B Net ITC";
                var diff = GstTaxHeadAmounts.Subtract(breakup.BooksItc, breakup.PortalItc);
                if (breakup.BooksRcmClaimedItc.HasAny)
                {
                    items.Add(BuildBreakupRow("Books Normal ITC", breakup.BooksNormalItc, useAllHeads: breakup.BooksNormalItc.HasCess));
                    items.Add(BuildBreakupRow("Books RCM Claimed ITC", breakup.BooksRcmClaimedItc, useAllHeads: breakup.BooksRcmClaimedItc.HasCess));
                }
                items.Add(BuildBreakupRow("Books ITC Total", breakup.BooksItc, useAllHeads: breakup.BooksItc.HasCess, isHighlighted: key == nameof(GstReconciliationRow.BooksItc)));
                items.Add(BuildBreakupRow("3B Net ITC", breakup.PortalItc, useAllHeads: breakup.PortalItc.HasCess, isHighlighted: key == nameof(GstReconciliationRow.PortalItc)));
                items.Add(BuildBreakupRow("ITC Diff (Books - 3B)", diff, useAllHeads: diff.HasCess, isHighlighted: key == nameof(GstReconciliationRow.ItcDifference), isDifference: true));
                warning = BuildHiddenHeadMismatchWarning("ITC", row.ItcDifference, diff);
                break;
            }
            case nameof(GstReconciliationRow.PortalNet):
            case nameof(GstReconciliationRow.BooksNetWithOpening):
            case nameof(GstReconciliationRow.PortalLedgerBalance):
            case nameof(GstReconciliationRow.LedgerDifference):
            case nameof(GstReconciliationRow.BooksPosition):
            {
                title = $"{row.PeriodLabel} · Period Net & Portal Ledger Breakup";
                subtitle = $"Selected: {FriendlyColumnName(key)} · Cumulative Books Net incl. Opening: {FormatInr(row.BooksNetWithOpening)} ({row.BooksPosition})";
                var netDiff = GstTaxHeadAmounts.Subtract(breakup.BooksPeriodNet, breakup.PortalNet);
                items.Add(BuildBreakupRow("Books Period Net (ITC - Output - RCM)", breakup.BooksPeriodNet, useAllHeads: breakup.BooksPeriodNet.HasCess, isHighlighted: key == nameof(GstReconciliationRow.BooksNetWithOpening)));
                items.Add(BuildBreakupRow("3B Period Net (ITC - Output - RCM)", breakup.PortalNet, useAllHeads: breakup.PortalNet.HasCess, isHighlighted: key == nameof(GstReconciliationRow.PortalNet)));
                items.Add(BuildBreakupRow("Period Net Diff (Books - 3B)", netDiff, useAllHeads: netDiff.HasCess, isDifference: true));
                items.Add(BuildBreakupRow("Electronic Credit Ledger Closing", breakup.CreditLedgerClosing, useAllHeads: true));
                items.Add(BuildBreakupRow("Electronic Cash Ledger Closing", breakup.CashLedgerClosing, useAllHeads: true));
                items.Add(BuildBreakupRow("Cash + Credit Ledger Balance", breakup.PortalLedgerClosing, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.PortalLedgerBalance) || key == nameof(GstReconciliationRow.LedgerDifference)));
                warning = BuildHiddenHeadMismatchWarning("Period Net", breakup.BooksPeriodNet.ThreeHeadTotal - breakup.PortalNet.ThreeHeadTotal, netDiff);
                break;
            }
            case nameof(GstReconciliationRow.TaxPayable):
            case nameof(GstReconciliationRow.ItcUsed):
            case nameof(GstReconciliationRow.CashPaid):
            case nameof(GstReconciliationRow.Interest):
            case nameof(GstReconciliationRow.LateFee):
            case nameof(GstReconciliationRow.RcmCash):
            case nameof(GstReconciliationRow.OffsetTotal):
            case nameof(GstReconciliationRow.PaymentDifference):
            {
                title = $"{row.PeriodLabel} · Table 6.1 Payment & Utilisation Breakup";
                subtitle = $"Selected: {FriendlyColumnName(key)} · Tax-head split from GSTR-3B Table 6.1";
                items.Add(BuildBreakupRow("6.1 Tax Payable", breakup.TaxPayable, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.TaxPayable)));
                items.Add(BuildBreakupRow("6.1 ITC Used", breakup.ItcUsed, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.ItcUsed)));
                items.Add(BuildBreakupRow("6.1 Cash Paid", breakup.CashPaid, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.CashPaid)));
                if (breakup.Interest.HasAny || key == nameof(GstReconciliationRow.Interest))
                    items.Add(BuildBreakupRow("6.1 Interest", breakup.Interest, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.Interest)));
                if (breakup.LateFee.HasAny || key == nameof(GstReconciliationRow.LateFee))
                    items.Add(BuildBreakupRow("6.1 Late Fee", breakup.LateFee, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.LateFee)));
                if (breakup.RcmCash.HasAny || key == nameof(GstReconciliationRow.RcmCash))
                    items.Add(BuildBreakupRow("RCM Cash", breakup.RcmCash, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.RcmCash)));
                items.Add(BuildBreakupRow("6.1 Offset Total", breakup.OffsetTotal, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.OffsetTotal)));
                items.Add(BuildBreakupRow("Payment Diff", breakup.PaymentDifference, useAllHeads: true, isHighlighted: key == nameof(GstReconciliationRow.PaymentDifference), isDifference: true));
                break;
            }
            default:
            {
                title = $"{row.PeriodLabel} · Complete Tax-Head Summary";
                subtitle = $"Status: {row.Status} · Click any specific tax column to focus its Books vs 3B comparison";
                var outDiff = GstTaxHeadAmounts.Subtract(breakup.BooksOutput, breakup.PortalOutput);
                var itcDiff = GstTaxHeadAmounts.Subtract(breakup.BooksItc, breakup.PortalItc);
                items.Add(BuildBreakupRow("Books Output", breakup.BooksOutput, useAllHeads: breakup.BooksOutput.HasCess));
                items.Add(BuildBreakupRow("3B Output", breakup.PortalOutput, useAllHeads: breakup.PortalOutput.HasCess));
                items.Add(BuildBreakupRow("Output Diff", outDiff, useAllHeads: outDiff.HasCess, isDifference: true));
                items.Add(BuildBreakupRow("Books RCM Liability", breakup.BooksRcmLiability, useAllHeads: breakup.BooksRcmLiability.HasCess));
                items.Add(BuildBreakupRow("3B RCM GST", breakup.PortalRcmGst, useAllHeads: breakup.PortalRcmGst.HasCess));
                items.Add(BuildBreakupRow("Books ITC (incl. RCM)", breakup.BooksItc, useAllHeads: breakup.BooksItc.HasCess));
                items.Add(BuildBreakupRow("3B Net ITC", breakup.PortalItc, useAllHeads: breakup.PortalItc.HasCess));
                items.Add(BuildBreakupRow("ITC Diff", itcDiff, useAllHeads: itcDiff.HasCess, isDifference: true));
                items.Add(BuildBreakupRow("3B Period Net", breakup.PortalNet, useAllHeads: breakup.PortalNet.HasCess));
                if (breakup.PortalLedgerClosing.HasAny)
                    items.Add(BuildBreakupRow("Cash + Credit Ledger", breakup.PortalLedgerClosing, useAllHeads: true));
                if (breakup.CashPaid.HasAny)
                    items.Add(BuildBreakupRow("6.1 Cash Paid", breakup.CashPaid, useAllHeads: true));
                var outWarn = BuildHiddenHeadMismatchWarning("Output", row.OutputDifference, outDiff);
                var itcWarn = BuildHiddenHeadMismatchWarning("ITC", row.ItcDifference, itcDiff);
                warning = string.Join("  ", new[] { outWarn, itcWarn }.Where(text => text.Length > 0));
                break;
            }
        }

        SelectedBreakupRows.ReplaceRange(items);
        SelectedBreakupTitle = title;
        SelectedBreakupSubtitle = subtitle;
        SelectedBreakupWarning = warning;
        _selectedBreakupPeriodKey = items.Count > 0 ? (row.PeriodKey ?? string.Empty) : string.Empty;
        _selectedBreakupColumnKey = items.Count > 0 ? key : string.Empty;
        SelectedReconciliationRow = row;
        HasSelectedBreakup = items.Count > 0;
        NotifySelectedPeriodLinksChanged();
    }

    public void ClearSelectedBreakup()
    {
        SelectedBreakupRows.Clear();
        SelectedBreakupTitle = string.Empty;
        SelectedBreakupSubtitle = string.Empty;
        SelectedBreakupWarning = string.Empty;
        _selectedBreakupPeriodKey = string.Empty;
        _selectedBreakupColumnKey = string.Empty;
        HasSelectedBreakup = false;
        NotifySelectedPeriodLinksChanged();
    }

    private static string ComputeGstSnapshotFingerprint(
        string reportingFrequency,
        IReadOnlyList<GstReconciliationRow> rows,
        IReadOnlyList<Gstr3bReturnRecord> returns,
        IReadOnlyList<GstLedgerPeriodBalance> ledgerPeriods,
        IReadOnlyList<GstNilSalesPeriodOption> nilSalesOptions) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            reportingFrequency,
            rows,
            returns,
            ledgerPeriods,
            nilSalesOptions
        })));

    private void EnsureTaxBreakupsHydrated()
    {
        if (_taxBreakupsHydrated || Rows.Count == 0) return;
        if (Rows.All(row => row.TaxBreakup is { IsPopulated: true }))
        {
            _taxBreakupsHydrated = true;
            return;
        }

        var client = _clientContext.CurrentClient;
        if (client is null) return;
        try
        {
            var hydrated = _reconciliationService.BuildTaxBreakupsByPeriod(
                client.Id,
                client.FinancialYear,
                ReportingFrequency);
            foreach (var row in Rows)
            {
                if (row.TaxBreakup is not { IsPopulated: true } &&
                    hydrated.TryGetValue(row.PeriodKey, out var computed))
                {
                    row.TaxBreakup = computed;
                }
            }
            _taxBreakupsHydrated = true;
        }
        catch
        {
            // Keep existing rows intact if read-only hydration cannot run yet.
        }
    }

    private static GstBreakupDisplayRow BuildBreakupRow(
        string label,
        GstTaxHeadAmounts amounts,
        bool useAllHeads,
        bool isHighlighted = false,
        bool isDifference = false) =>
        new()
        {
            Label = label,
            Igst = amounts.Igst,
            Cgst = amounts.Cgst,
            Sgst = amounts.Sgst,
            Cess = amounts.Cess,
            Total = useAllHeads ? amounts.Total : amounts.ThreeHeadTotal,
            IsHighlighted = isHighlighted,
            IsDifference = isDifference
        };

    private static string BuildHiddenHeadMismatchWarning(
        string section,
        decimal consolidatedDiff,
        GstTaxHeadAmounts headDiff)
    {
        var maxHeadDiff = Math.Max(
            Math.Abs(headDiff.Igst),
            Math.Max(Math.Abs(headDiff.Cgst), Math.Abs(headDiff.Sgst)));
        if (maxHeadDiff > 1m && Math.Abs(consolidatedDiff) < maxHeadDiff - 1m)
        {
            return $"Head-wise {section} mismatch hidden by consolidated total: consolidated diff is {FormatInr(consolidatedDiff)}, while IGST/CGST/SGST differ by up to {FormatInr(maxHeadDiff)}.";
        }
        return string.Empty;
    }

    private static string FormatInr(decimal value) =>
        value.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("en-IN"));

    private static string FriendlyColumnName(string key) => key switch
    {
        nameof(GstReconciliationRow.BooksOutput) => "Books Output",
        nameof(GstReconciliationRow.PortalOutput) => "3B Output",
        nameof(GstReconciliationRow.OutputDifference) => "Output Diff",
        nameof(GstReconciliationRow.BooksRcmTaxable) => "Books RCM Taxable",
        nameof(GstReconciliationRow.PortalRcmTaxable) => "3B RCM Taxable",
        nameof(GstReconciliationRow.RcmTaxableDifference) => "RCM Taxable Diff",
        nameof(GstReconciliationRow.BooksRcmLiabilityGst) => "Books RCM Liability GST",
        nameof(GstReconciliationRow.PortalRcmGst) => "3B RCM GST",
        nameof(GstReconciliationRow.RcmGstDifference) => "RCM GST Diff",
        nameof(GstReconciliationRow.BooksItc) => "Books ITC incl. Claimed RCM",
        nameof(GstReconciliationRow.PortalItc) => "3B ITC",
        nameof(GstReconciliationRow.ItcDifference) => "ITC Diff",
        nameof(GstReconciliationRow.PortalNet) => "3B Net",
        nameof(GstReconciliationRow.BooksNetWithOpening) => "Books Net incl. Opening",
        nameof(GstReconciliationRow.PortalLedgerBalance) => "Cash + Credit Ledger Balance",
        nameof(GstReconciliationRow.LedgerDifference) => "Ledger Diff",
        nameof(GstReconciliationRow.BooksPosition) => "Books Position",
        nameof(GstReconciliationRow.TaxPayable) => "6.1 Tax Payable",
        nameof(GstReconciliationRow.ItcUsed) => "6.1 ITC Used",
        nameof(GstReconciliationRow.CashPaid) => "6.1 Cash Paid",
        nameof(GstReconciliationRow.Interest) => "6.1 Interest",
        nameof(GstReconciliationRow.LateFee) => "6.1 Late Fee",
        nameof(GstReconciliationRow.RcmCash) => "RCM Cash",
        nameof(GstReconciliationRow.OffsetTotal) => "6.1 Offset Total",
        nameof(GstReconciliationRow.PaymentDifference) => "Payment Diff",
        _ => "Period Summary"
    };

    private void NotifySummary()
    {
        OnPropertyChanged(nameof(MatchedCount));
        OnPropertyChanged(nameof(DifferenceCount));
        OnPropertyChanged(nameof(MissingCount));
        OnPropertyChanged(nameof(NilSalesSelectedCount));
        OnPropertyChanged(nameof(NilSalesConflictCount));
    }
}
