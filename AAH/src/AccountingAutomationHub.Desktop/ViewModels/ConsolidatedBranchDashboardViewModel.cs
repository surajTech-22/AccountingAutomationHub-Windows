using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using Microsoft.Win32;
using SkiaSharp;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Infrastructure.Clients;

namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed record ConsolidatedBranchFilterOption(string ScopeId, string DisplayName)
{
    public bool IsAll => string.IsNullOrWhiteSpace(ScopeId);
    public override string ToString() => DisplayName;
}

/// <summary>
/// Reads database-owned child scopes asynchronously without importing or moving
/// source records. The embedded original Dashboard Tally panel separately owns
/// its existing link and export commands; this viewmodel never creates a second
/// Tally link or combines unreviewed parent and private-branch vouchers.
/// </summary>
public sealed class ConsolidatedBranchDashboardViewModel : PageViewModel
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    private readonly long _parentClientId;
    private readonly string _financialYear;
    private readonly SqliteConsolidatedBranchReadbackRepository _readback = new();
    private readonly Func<string> _tallyProgressReader;
    private readonly Action<string>? _openBranchWorkspace;

    private string _tallyImportProgressStatus = "Reading durable consolidated Tally import verification...";
    private int _progressRefreshGeneration;
    private string _status = "Reading saved branch accounting records...";
    private string _warning = string.Empty;
    private string _lastRefreshedText = "Refreshing...";
    private string _reportExportStatus = string.Empty;
    private string _partySearchText = string.Empty;
    private int _selectedReportTabIndex;
    private ConsolidatedBranchFilterOption _selectedBranchFilter = new(string.Empty, "All Verified Branches");

    private IReadOnlyList<ConsolidatedBranchMonthlyRow> _rawBranchMonthlyRows = [];
    private IReadOnlyList<ConsolidatedGstSlabReportRow> _rawBranchSlabRows = [];
    private IReadOnlyList<ConsolidatedBranchPartyContribution> _rawBranchParties = [];
    private IReadOnlyList<ConsolidatedExceptionReportRow> _rawExceptions = [];

    private ISeries[] _monthlySalesPurchaseChartSeries = Array.Empty<ISeries>();
    private Axis[] _monthlyChartXAxes = Array.Empty<Axis>();
    private Axis[] _monthlyChartYAxes = Array.Empty<Axis>();
    private ISeries[] _branchComparisonChartSeries = Array.Empty<ISeries>();
    private Axis[] _branchChartXAxes = Array.Empty<Axis>();
    private Axis[] _branchChartYAxes = Array.Empty<Axis>();

    public ConsolidatedBranchDashboardViewModel(
        ClientProfile parent,
        DashboardViewModel existingDashboardWorkspace,
        Func<string> tallyProgressReader,
        Action<string>? openBranchWorkspace = null)
        : base("Dashboard", "Executive consolidated multi-branch intelligence, financials & reports")
    {
        if (parent is null) throw new ArgumentNullException(nameof(parent));
        // Reuse the SAME dashboard Tally controls and export authority as a
        // normal client. The dedicated Tally Import page is not the dashboard.
        ExistingDashboardWorkspace = existingDashboardWorkspace
            ?? throw new ArgumentNullException(nameof(existingDashboardWorkspace));
        _tallyProgressReader = tallyProgressReader
            ?? throw new ArgumentNullException(nameof(tallyProgressReader));
        _openBranchWorkspace = openBranchWorkspace;
        _parentClientId = parent.Id;
        _financialYear = parent.FinancialYear;
        ClientName = parent.ClientName;
        Pan = parent.Pan ?? string.Empty;
        PrimaryGstin = parent.Gstin ?? string.Empty;
        State = parent.State ?? string.Empty;

        BranchFilterChoices.Add(_selectedBranchFilter);

        RefreshConsolidatedCommand = new RelayCommand(() =>
        {
            RefreshTallyImportProgress();
            _ = RefreshAsync();
        });
        ExportConsolidatedWorkbookCommand = new RelayCommand(ExportCompleteWorkbook, () => BranchDetailRows.Count > 0);
        ExportConsolidatedCsvCommand = new RelayCommand(ExportActiveTabCsv, () => BranchDetailRows.Count > 0);
        ExportConsolidatedPdfCommand = new RelayCommand(ExportActiveTabPdf, () => BranchDetailRows.Count > 0);

        RefreshTallyImportProgress();
        _ = RefreshAsync();
    }

    public string ClientName { get; }
    public string Pan { get; }
    public string PrimaryGstin { get; }
    public string State { get; }
    public DashboardViewModel ExistingDashboardWorkspace { get; }

    // The dashboard and the Tally Import tab must project ONE existing
    // consolidated importer; never create a second link or export path.
    private ConsolidatedTallyImportViewModel? _consolidatedImportWorkspace;
    public ConsolidatedTallyImportViewModel? ConsolidatedImportWorkspace
    {
        get => _consolidatedImportWorkspace;
        private set => SetProperty(ref _consolidatedImportWorkspace, value);
    }

    public void AttachExistingConsolidatedImport(ConsolidatedTallyImportViewModel importer)
    {
        if (importer is null || importer.ParentClientId != ParentClientId ||
            !importer.FinancialYear.Equals(FinancialYear, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Consolidated Tally importer must match this Client/FY.");
        ConsolidatedImportWorkspace = importer;
    }

    public RelayCommand RefreshConsolidatedCommand { get; }
    public RelayCommand ExportConsolidatedWorkbookCommand { get; }
    public RelayCommand ExportConsolidatedCsvCommand { get; }
    public RelayCommand ExportConsolidatedPdfCommand { get; }

    public string TallyImportProgressStatus
    {
        get => _tallyImportProgressStatus;
        private set => SetProperty(ref _tallyImportProgressStatus, value);
    }

    public void RefreshTallyImportProgress()
    {
        var generation = Interlocked.Increment(ref _progressRefreshGeneration);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        _ = Task.Run(() =>
        {
            string status;
            try { status = _tallyProgressReader(); }
            catch (Exception ex) { status = "Tally progress unavailable: " + ex.Message; }
            if (dispatcher.HasShutdownStarted) return;
            _ = dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() =>
                {
                    if (generation == Volatile.Read(ref _progressRefreshGeneration))
                        TallyImportProgressStatus = status;
                }));
        });
    }

    public string BranchSummary => $"{BranchCount} verified branch books · FY {_financialYear}";

    public ObservableCollection<BranchLedgerReadbackRow> Branches { get; } = [];
    public ObservableCollection<BranchLedgerReadbackRow> VerifiedBranches { get; } = [];

    public ObservableCollection<ConsolidatedBranchDetailRow> BranchDetailRows { get; } = [];
    public ObservableCollection<ConsolidatedBranchFilterOption> BranchFilterChoices { get; } = [];
    public ObservableCollection<ConsolidatedMonthlyReportRow> FilteredMonthlyRows { get; } = [];
    public ObservableCollection<ConsolidatedGstBranchReportRow> GstBranchRows { get; } = [];
    public ObservableCollection<ConsolidatedGstSlabReportRow> FilteredGstSlabRows { get; } = [];
    public ObservableCollection<ConsolidatedTreasuryReportRow> TreasuryRows { get; } = [];
    public ObservableCollection<ConsolidatedPartyReportRow> FilteredTopCustomers { get; } = [];
    public ObservableCollection<ConsolidatedPartyReportRow> FilteredTopSuppliers { get; } = [];
    public ObservableCollection<ConsolidatedExceptionReportRow> FilteredExceptionRows { get; } = [];

    public ConsolidatedBranchFilterOption SelectedBranchFilter
    {
        get => _selectedBranchFilter;
        set
        {
            var next = value ?? BranchFilterChoices.FirstOrDefault() ?? new(string.Empty, "All Verified Branches");
            if (ReferenceEquals(_selectedBranchFilter, next)) return;
            _selectedBranchFilter = next;
            OnPropertyChanged();
            ApplyScopeFiltersAndRebuildCharts();
        }
    }

    public int SelectedReportTabIndex
    {
        get => _selectedReportTabIndex;
        set => SetProperty(ref _selectedReportTabIndex, value);
    }

    public string PartySearchText
    {
        get => _partySearchText;
        set
        {
            if (SetProperty(ref _partySearchText, value ?? string.Empty))
                RebuildFilteredParties();
        }
    }

    public string LastRefreshedText
    {
        get => _lastRefreshedText;
        private set => SetProperty(ref _lastRefreshedText, value);
    }

    public string ReportExportStatus
    {
        get => _reportExportStatus;
        private set => SetProperty(ref _reportExportStatus, value);
    }

    public ISeries[] MonthlySalesPurchaseChartSeries
    {
        get => _monthlySalesPurchaseChartSeries;
        private set => SetProperty(ref _monthlySalesPurchaseChartSeries, value);
    }

    public Axis[] MonthlyChartXAxes
    {
        get => _monthlyChartXAxes;
        private set => SetProperty(ref _monthlyChartXAxes, value);
    }

    public Axis[] MonthlyChartYAxes
    {
        get => _monthlyChartYAxes;
        private set => SetProperty(ref _monthlyChartYAxes, value);
    }

    public ISeries[] BranchComparisonChartSeries
    {
        get => _branchComparisonChartSeries;
        private set => SetProperty(ref _branchComparisonChartSeries, value);
    }

    public Axis[] BranchChartXAxes
    {
        get => _branchChartXAxes;
        private set => SetProperty(ref _branchChartXAxes, value);
    }

    public Axis[] BranchChartYAxes
    {
        get => _branchChartYAxes;
        private set => SetProperty(ref _branchChartYAxes, value);
    }

    public string HistoricalParentSummary
    {
        get
        {
            var parent = Branches.FirstOrDefault(x => x.IsLegacyUnassigned);
            if (parent is null || !parent.HasAnyRecords)
                return "No unassigned historical parent transactions were found.";
            return $"Historical parent (reconciliation only): Sales {parent.Sales ?? 0}, Purchase {parent.Purchases ?? 0}, Banking {parent.Banking ?? 0}, Cash {parent.Cash ?? 0}, Journal {parent.Journals ?? 0}. These may overlap manually imported branch records; never add them to the branch totals without source-level verification.";
        }
    }

    public long ParentClientId => _parentClientId;
    public string FinancialYear => _financialYear;
    public int BranchCount => Branches.Count(x => !x.IsLegacyUnassigned);
    public int VerifiedSalesCount => Branches.Where(x => !x.IsLegacyUnassigned).Sum(x => x.Sales ?? 0);
    public int VerifiedPurchaseCount => Branches.Where(x => !x.IsLegacyUnassigned).Sum(x => x.Purchases ?? 0);
    public int VerifiedBankingCount => Branches.Where(x => !x.IsLegacyUnassigned).Sum(x => x.Banking ?? 0);
    public int VerifiedJournalCount => Branches.Where(x => !x.IsLegacyUnassigned).Sum(x => x.Journals ?? 0);
    public int VerifiedCashCount => Branches.Where(x => !x.IsLegacyUnassigned).Sum(x => x.Cash ?? 0);
    public bool HasUnassignedHistory => Branches.Any(x => x.IsLegacyUnassigned && x.HasAnyRecords);

    public string ConsolidationNotice => HasUnassignedHistory
        ? "Verified branch figures exclude the unassigned historical parent bucket to guarantee zero double counting."
        : "Consolidated metrics and reports reflect strictly verified source-owned branch records across all enabled scopes.";

    // Executive KPI properties (strictly derived from verified branches)
    public decimal TotalSalesTaxable => BranchDetailRows.Sum(b => b.SalesTaxable);
    public decimal TotalSalesValue => BranchDetailRows.Sum(b => b.SalesValue);
    public decimal TotalSalesGst => BranchDetailRows.Sum(b => b.SalesTotalGst);
    public string TotalSalesTaxableDisplay => ConsolidatedMoneyFormat.Currency(TotalSalesTaxable);
    public string TotalSalesValueDisplay => ConsolidatedMoneyFormat.Currency(TotalSalesValue);
    public string TotalSalesGstDisplay => ConsolidatedMoneyFormat.Currency(TotalSalesGst);
    public string SalesBreakdownSubtext => $"Invoice Total: {TotalSalesValueDisplay} · Output GST: {TotalSalesGstDisplay} · {VerifiedSalesCount:N0} rows";

    public decimal TotalPurchaseTaxable => BranchDetailRows.Sum(b => b.PurchaseTaxable);
    public decimal TotalPurchaseValue => BranchDetailRows.Sum(b => b.PurchaseValue);
    public decimal TotalPurchaseGst => BranchDetailRows.Sum(b => b.PurchaseTotalGst);
    public string TotalPurchaseTaxableDisplay => ConsolidatedMoneyFormat.Currency(TotalPurchaseTaxable);
    public string TotalPurchaseValueDisplay => ConsolidatedMoneyFormat.Currency(TotalPurchaseValue);
    public string TotalPurchaseGstDisplay => ConsolidatedMoneyFormat.Currency(TotalPurchaseGst);
    public string PurchaseBreakdownSubtext => $"Invoice Total: {TotalPurchaseValueDisplay} · Input ITC: {TotalPurchaseGstDisplay} · {VerifiedPurchaseCount:N0} rows";

    public decimal EstimatedGrossMargin => TotalSalesTaxable - TotalPurchaseTaxable;
    public string EstimatedGrossMarginDisplay => ConsolidatedMoneyFormat.Currency(EstimatedGrossMargin);
    public string GrossMarginSubtext
    {
        get
        {
            if (TotalSalesTaxable <= 0m) return "Sales taxable base vs Purchase taxable base";
            var pct = Math.Round((EstimatedGrossMargin * 100m) / TotalSalesTaxable, 1);
            return $"Margin Ratio: {pct.ToString("0.0", IndianCulture)}% of net taxable sales";
        }
    }

    public decimal NetGstPosition => TotalSalesGst - TotalPurchaseGst;
    public bool IsNetGstPayable => NetGstPosition >= 0m;
    public string NetGstPositionDisplay => ConsolidatedMoneyFormat.Currency(Math.Abs(NetGstPosition));
    public string NetGstPositionLabel => IsNetGstPayable ? "Net GST Payable (Books)" : "Net ITC Credit Balance (Books)";
    public string NetGstSubtext => $"Output {TotalSalesGstDisplay} vs Input {TotalPurchaseGstDisplay}";

    public decimal TotalBankInflow => BranchDetailRows.Sum(b => b.BankTotalCredit);
    public decimal TotalBankOutflow => BranchDetailRows.Sum(b => b.BankTotalDebit);
    public decimal TotalBankNetFlow => TotalBankInflow - TotalBankOutflow;
    public int TotalPendingBankMappings => BranchDetailRows.Sum(b => b.BankPendingMappingCount);
    public decimal TotalCashNetFlow => BranchDetailRows.Sum(b => b.CashNetFlow);
    public string TotalBankNetFlowDisplay => ConsolidatedMoneyFormat.Currency(TotalBankNetFlow);
    public string TreasurySubtext => $"Bank In {ConsolidatedMoneyFormat.Currency(TotalBankInflow)} · Out {ConsolidatedMoneyFormat.Currency(TotalBankOutflow)} · Pending Maps: {TotalPendingBankMappings:N0}";

    public int TotalOpenActions => BranchDetailRows.Sum(b => b.OpenActionCount);
    public int OverallReadinessPercent
    {
        get
        {
            var active = BranchDetailRows.Where(b => b.ReadinessPercent > 0).ToArray();
            return active.Length == 0 ? 0 : (int)Math.Round(active.Average(b => b.ReadinessPercent));
        }
    }
    public string OverallReadinessDisplay => $"{OverallReadinessPercent}%";
    public string Gstr3bFiledSummaryText =>
        $"3B Returns: {BranchDetailRows.Sum(b => b.Gstr3bFiledPeriods):N0} · Open Actions: {TotalOpenActions:N0} · Alerts: {FilteredExceptionRows.Count:N0}";
    public bool HasOpenExceptions => FilteredExceptionRows.Count > 0;
    public string ExceptionBadgeText => FilteredExceptionRows.Count == 0
        ? "All Clear"
        : $"{FilteredExceptionRows.Count:N0} Review Item(s)";

    public string MonthlySummaryFooterText
    {
        get
        {
            var s = FilteredMonthlyRows.Sum(m => m.SalesTaxable);
            var p = FilteredMonthlyRows.Sum(m => m.PurchaseTaxable);
            var b = FilteredMonthlyRows.Sum(m => m.BankNetFlow);
            return $"{SelectedBranchFilter.DisplayName} Totals — Sales: {ConsolidatedMoneyFormat.Currency(s)} · Purchases: {ConsolidatedMoneyFormat.Currency(p)} · Margin: {ConsolidatedMoneyFormat.Currency(s - p)} · Bank Net: {ConsolidatedMoneyFormat.Currency(b)}";
        }
    }

    public string GstSummaryFooterText
    {
        get
        {
            var outGst = GstBranchRows.Sum(g => g.BooksOutputTotal);
            var inGst = GstBranchRows.Sum(g => g.BooksInputTotal);
            var g3bOut = GstBranchRows.Sum(g => g.Gstr3bOutwardGst);
            var g3bItc = GstBranchRows.Sum(g => g.Gstr3bNetItc);
            return $"Consolidated GST — Books Output: {ConsolidatedMoneyFormat.Currency(outGst)} (3B: {ConsolidatedMoneyFormat.Currency(g3bOut)}) · Books Input ITC: {ConsolidatedMoneyFormat.Currency(inGst)} (3B: {ConsolidatedMoneyFormat.Currency(g3bItc)})";
        }
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public string Warning
    {
        get => _warning;
        private set => SetProperty(ref _warning, value);
    }

    public void OpenBranch(string? scopeId)
    {
        if (string.IsNullOrWhiteSpace(scopeId)) return;
        _openBranchWorkspace?.Invoke(scopeId);
    }

    // Only committed module data changes request a branch readback; a
    // Tally connection status pulse must never call this or reload the page.
    public void RefreshAfterCommittedAccountingChange() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        try
        {
            var report = await Task.Run(() => _readback.ReadDetailedReport(_parentClientId, _financialYear));
            var baseSnapshot = report.BaseReadback;

            Branches.Clear();
            VerifiedBranches.Clear();
            foreach (var row in baseSnapshot.Branches)
            {
                Branches.Add(row);
                if (!row.IsLegacyUnassigned) VerifiedBranches.Add(row);
            }

            BranchDetailRows.Clear();
            foreach (var b in report.BranchDetails)
                BranchDetailRows.Add(b);

            GstBranchRows.Clear();
            foreach (var g in report.GstBranchRows)
                GstBranchRows.Add(g);

            TreasuryRows.Clear();
            foreach (var t in report.TreasuryRows)
                TreasuryRows.Add(t);

            _rawBranchMonthlyRows = report.BranchMonthlyRows;
            _rawBranchSlabRows = report.BranchGstSlabRows;
            _rawBranchParties = report.BranchPartyContributions;
            _rawExceptions = report.Exceptions;

            SyncBranchFilterChoices();
            ApplyScopeFiltersAndRebuildCharts();
            NotifyExecutiveSummaryProperties();

            LastRefreshedText = $"Updated {DateTime.Now:HH:mm:ss}";
            Status = $"{BranchCount} verified branch book(s) · FY {_financialYear}";
            Warning = baseSnapshot.Warning;

            ExportConsolidatedWorkbookCommand.RaiseCanExecuteChanged();
            ExportConsolidatedCsvCommand.RaiseCanExecuteChanged();
            ExportConsolidatedPdfCommand.RaiseCanExecuteChanged();
        }
        catch (Exception e)
        {
            Status = "Consolidated accounting readback could not be verified.";
            Warning = e.Message;
        }
    }

    private void SyncBranchFilterChoices()
    {
        var previousScope = _selectedBranchFilter.ScopeId;
        var nextChoices = new List<ConsolidatedBranchFilterOption>(BranchDetailRows.Count + 1)
        {
            new(string.Empty, "All Verified Branches")
        };
        foreach (var branch in BranchDetailRows)
            nextChoices.Add(new(branch.ScopeId, branch.Name));

        BranchFilterChoices.Clear();
        foreach (var item in nextChoices)
            BranchFilterChoices.Add(item);

        _selectedBranchFilter = nextChoices.FirstOrDefault(x =>
            x.ScopeId.Equals(previousScope, StringComparison.OrdinalIgnoreCase)) ?? nextChoices[0];
        OnPropertyChanged(nameof(SelectedBranchFilter));
    }

    private void ApplyScopeFiltersAndRebuildCharts()
    {
        var scopeId = _selectedBranchFilter.ScopeId;

        var monthly = SqliteConsolidatedBranchReadbackRepository.AggregateMonthlyRowsForScope(
            _financialYear, _rawBranchMonthlyRows, scopeId);
        FilteredMonthlyRows.Clear();
        foreach (var m in monthly)
            FilteredMonthlyRows.Add(m);

        var slabs = SqliteConsolidatedBranchReadbackRepository.AggregateGstSlabsForScope(
            _rawBranchSlabRows, scopeId);
        FilteredGstSlabRows.Clear();
        foreach (var s in slabs)
            FilteredGstSlabRows.Add(s);

        RebuildFilteredParties();

        FilteredExceptionRows.Clear();
        var scopedExceptions = string.IsNullOrWhiteSpace(scopeId)
            ? _rawExceptions
            : _rawExceptions.Where(x => x.ScopeId.Equals(scopeId, StringComparison.OrdinalIgnoreCase));
        foreach (var ex in scopedExceptions)
            FilteredExceptionRows.Add(ex);

        RebuildCharts();

        OnPropertyChanged(nameof(MonthlySummaryFooterText));
        OnPropertyChanged(nameof(GstSummaryFooterText));
        OnPropertyChanged(nameof(HasOpenExceptions));
        OnPropertyChanged(nameof(ExceptionBadgeText));
        OnPropertyChanged(nameof(Gstr3bFiledSummaryText));
    }

    private void RebuildFilteredParties()
    {
        var scopeId = _selectedBranchFilter.ScopeId;
        var search = (_partySearchText ?? string.Empty).Trim();
        var parties = SqliteConsolidatedBranchReadbackRepository.AggregatePartiesForScope(_rawBranchParties, scopeId);
        if (search.Length > 0)
        {
            parties = parties
                .Where(p => p.PartyName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                            p.PartyGstin.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                            p.BranchSpread.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        FilteredTopCustomers.Clear();
        foreach (var cust in parties.Where(p => p.Category.Equals("Customer", StringComparison.OrdinalIgnoreCase)).Take(50))
            FilteredTopCustomers.Add(cust);

        FilteredTopSuppliers.Clear();
        foreach (var sup in parties.Where(p => p.Category.Equals("Supplier", StringComparison.OrdinalIgnoreCase)).Take(50))
            FilteredTopSuppliers.Add(sup);
    }

    private void RebuildCharts()
    {
        if (FilteredMonthlyRows.Count == 0)
        {
            MonthlySalesPurchaseChartSeries = Array.Empty<ISeries>();
            MonthlyChartXAxes = Array.Empty<Axis>();
            MonthlyChartYAxes = Array.Empty<Axis>();
        }
        else
        {
            MonthlySalesPurchaseChartSeries =
            [
                new ColumnSeries<double>
                {
                    Name = "Sales (Taxable)",
                    Values = FilteredMonthlyRows.Select(r => (double)r.SalesTaxable).ToArray(),
                    Fill = new SolidColorPaint(SKColor.Parse("#2563EB")),
                    MaxBarWidth = 22
                },
                new ColumnSeries<double>
                {
                    Name = "Purchases (Taxable)",
                    Values = FilteredMonthlyRows.Select(r => (double)r.PurchaseTaxable).ToArray(),
                    Fill = new SolidColorPaint(SKColor.Parse("#F59E0B")),
                    MaxBarWidth = 22
                }
            ];
            MonthlyChartXAxes =
            [
                new Axis
                {
                    Labels = FilteredMonthlyRows.Select(r => r.ShortMonth).ToArray(),
                    MinStep = 1,
                    ForceStepToMin = true
                }
            ];
            MonthlyChartYAxes = [new Axis { Labeler = FormatChartMoney, MinLimit = 0 }];
        }

        if (BranchDetailRows.Count == 0)
        {
            BranchComparisonChartSeries = Array.Empty<ISeries>();
            BranchChartXAxes = Array.Empty<Axis>();
            BranchChartYAxes = Array.Empty<Axis>();
        }
        else
        {
            BranchComparisonChartSeries =
            [
                new ColumnSeries<double>
                {
                    Name = "Sales (Taxable)",
                    Values = BranchDetailRows.Select(b => (double)b.SalesTaxable).ToArray(),
                    Fill = new SolidColorPaint(SKColor.Parse("#16A34A")),
                    MaxBarWidth = 26
                },
                new ColumnSeries<double>
                {
                    Name = "Purchases (Taxable)",
                    Values = BranchDetailRows.Select(b => (double)b.PurchaseTaxable).ToArray(),
                    Fill = new SolidColorPaint(SKColor.Parse("#4F46E5")),
                    MaxBarWidth = 26
                }
            ];
            BranchChartXAxes =
            [
                new Axis
                {
                    Labels = BranchDetailRows.Select(b => CompactBranchLabel(b.Name)).ToArray(),
                    MinStep = 1,
                    ForceStepToMin = true
                }
            ];
            BranchChartYAxes = [new Axis { Labeler = FormatChartMoney, MinLimit = 0 }];
        }
    }

    private void NotifyExecutiveSummaryProperties()
    {
        OnPropertyChanged(nameof(HistoricalParentSummary));
        OnPropertyChanged(nameof(BranchCount));
        OnPropertyChanged(nameof(VerifiedSalesCount));
        OnPropertyChanged(nameof(VerifiedPurchaseCount));
        OnPropertyChanged(nameof(VerifiedBankingCount));
        OnPropertyChanged(nameof(VerifiedJournalCount));
        OnPropertyChanged(nameof(VerifiedCashCount));
        OnPropertyChanged(nameof(BranchSummary));
        OnPropertyChanged(nameof(HasUnassignedHistory));
        OnPropertyChanged(nameof(ConsolidationNotice));

        OnPropertyChanged(nameof(TotalSalesTaxable));
        OnPropertyChanged(nameof(TotalSalesValue));
        OnPropertyChanged(nameof(TotalSalesGst));
        OnPropertyChanged(nameof(TotalSalesTaxableDisplay));
        OnPropertyChanged(nameof(TotalSalesValueDisplay));
        OnPropertyChanged(nameof(TotalSalesGstDisplay));
        OnPropertyChanged(nameof(SalesBreakdownSubtext));

        OnPropertyChanged(nameof(TotalPurchaseTaxable));
        OnPropertyChanged(nameof(TotalPurchaseValue));
        OnPropertyChanged(nameof(TotalPurchaseGst));
        OnPropertyChanged(nameof(TotalPurchaseTaxableDisplay));
        OnPropertyChanged(nameof(TotalPurchaseValueDisplay));
        OnPropertyChanged(nameof(TotalPurchaseGstDisplay));
        OnPropertyChanged(nameof(PurchaseBreakdownSubtext));

        OnPropertyChanged(nameof(EstimatedGrossMargin));
        OnPropertyChanged(nameof(EstimatedGrossMarginDisplay));
        OnPropertyChanged(nameof(GrossMarginSubtext));

        OnPropertyChanged(nameof(NetGstPosition));
        OnPropertyChanged(nameof(IsNetGstPayable));
        OnPropertyChanged(nameof(NetGstPositionDisplay));
        OnPropertyChanged(nameof(NetGstPositionLabel));
        OnPropertyChanged(nameof(NetGstSubtext));

        OnPropertyChanged(nameof(TotalBankInflow));
        OnPropertyChanged(nameof(TotalBankOutflow));
        OnPropertyChanged(nameof(TotalBankNetFlow));
        OnPropertyChanged(nameof(TotalPendingBankMappings));
        OnPropertyChanged(nameof(TotalCashNetFlow));
        OnPropertyChanged(nameof(TotalBankNetFlowDisplay));
        OnPropertyChanged(nameof(TreasurySubtext));

        OnPropertyChanged(nameof(TotalOpenActions));
        OnPropertyChanged(nameof(OverallReadinessPercent));
        OnPropertyChanged(nameof(OverallReadinessDisplay));
        OnPropertyChanged(nameof(Gstr3bFiledSummaryText));
        OnPropertyChanged(nameof(HasOpenExceptions));
        OnPropertyChanged(nameof(ExceptionBadgeText));
    }

    private void ExportCompleteWorkbook()
    {
        var safeClient = SanitizeFileToken(ClientName);
        var dialog = new SaveFileDialog
        {
            Title = "Export Consolidated Reports Workbook (Excel)",
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = $"AAH-Consolidated-Reports-{safeClient}-{_financialYear}.xlsx"
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        try
        {
            var data = BuildExportWorkbookData();
            ConsolidatedReportExportService.ExportCompleteWorkbookXlsx(dialog.FileName, data);
            ReportExportStatus = $"Exported 8-sheet Excel workbook → {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            ReportExportStatus = $"Excel export failed: {ex.Message}";
        }
    }

    private void ExportActiveTabCsv()
    {
        var (_, slug, rows, columns) = GetActiveTabExportPayload();
        var safeClient = SanitizeFileToken(ClientName);
        var dialog = new SaveFileDialog
        {
            Title = $"Export Consolidated {slug} Report (CSV)",
            Filter = "CSV File (*.csv)|*.csv",
            FileName = $"AAH-Consolidated-{slug}-{safeClient}-{_financialYear}.csv"
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        try
        {
            ConsolidatedReportExportService.ExportActiveTabCsv(dialog.FileName, rows, columns);
            ReportExportStatus = $"Exported CSV → {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            ReportExportStatus = $"CSV export failed: {ex.Message}";
        }
    }

    private void ExportActiveTabPdf()
    {
        var (title, slug, rows, columns) = GetActiveTabExportPayload();
        var safeClient = SanitizeFileToken(ClientName);
        var dialog = new SaveFileDialog
        {
            Title = $"Export Consolidated {slug} Report (PDF)",
            Filter = "PDF Document (*.pdf)|*.pdf",
            FileName = $"AAH-Consolidated-{slug}-{safeClient}-{_financialYear}.pdf"
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        try
        {
            ConsolidatedReportExportService.ExportActiveTabPdf(
                dialog.FileName,
                $"{ClientName} ({_financialYear}) — {title} [{_selectedBranchFilter.DisplayName}]",
                rows,
                columns);
            ReportExportStatus = $"Exported PDF → {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            ReportExportStatus = $"PDF export failed: {ex.Message}";
        }
    }

    private ConsolidatedExportWorkbookData BuildExportWorkbookData()
    {
        var summaryRows = new List<(string Metric, string Value, string Detail)>
        {
            ("Verified Branch Books", BranchCount.ToString(IndianCulture), string.Join(", ", BranchDetailRows.Select(b => b.Name))),
            ("Consolidated Sales (Taxable)", TotalSalesTaxableDisplay, SalesBreakdownSubtext),
            ("Consolidated Purchases (Taxable)", TotalPurchaseTaxableDisplay, PurchaseBreakdownSubtext),
            ("Estimated Gross Margin", EstimatedGrossMarginDisplay, GrossMarginSubtext),
            (NetGstPositionLabel, NetGstPositionDisplay, NetGstSubtext),
            ("Bank Net Cash Flow", TotalBankNetFlowDisplay, TreasurySubtext),
            ("Cash Book Net Flow", ConsolidatedMoneyFormat.Currency(TotalCashNetFlow), $"{VerifiedCashCount:N0} entries"),
            ("Journal Vouchers", VerifiedJournalCount.ToString(IndianCulture), $"Dr Total {ConsolidatedMoneyFormat.Currency(BranchDetailRows.Sum(b => b.JournalTotalDr))}"),
            ("Compliance Readiness", OverallReadinessDisplay, Gstr3bFiledSummaryText)
        };

        var combinedParties = FilteredTopCustomers.Concat(FilteredTopSuppliers).ToList();
        return new ConsolidatedExportWorkbookData(
            ClientName,
            _financialYear,
            PrimaryGstin,
            Pan,
            _selectedBranchFilter.DisplayName,
            DateTime.Now,
            summaryRows,
            BranchDetailRows.ToList(),
            FilteredMonthlyRows.ToList(),
            GstBranchRows.ToList(),
            FilteredGstSlabRows.ToList(),
            TreasuryRows.ToList(),
            combinedParties,
            FilteredExceptionRows.ToList(),
            HistoricalParentSummary);
    }

    private (string Title, string Slug, IEnumerable<object> Rows, IReadOnlyList<AccountingReportExportService.Column> Columns) GetActiveTabExportPayload()
    {
        return SelectedReportTabIndex switch
        {
            1 => (
                "Monthly Trends (Apr-Mar)",
                "MonthlyTrends",
                FilteredMonthlyRows.Cast<object>(),
                [
                    new("Month", nameof(ConsolidatedMonthlyReportRow.MonthLabel)),
                    new("Sales Txns", nameof(ConsolidatedMonthlyReportRow.SalesCount)),
                    new("Sales Taxable", nameof(ConsolidatedMonthlyReportRow.SalesTaxable)),
                    new("Purchase Txns", nameof(ConsolidatedMonthlyReportRow.PurchaseCount)),
                    new("Purchase Taxable", nameof(ConsolidatedMonthlyReportRow.PurchaseTaxable)),
                    new("Margin", nameof(ConsolidatedMonthlyReportRow.NetMargin)),
                    new("Net GST", nameof(ConsolidatedMonthlyReportRow.NetGst)),
                    new("Bank Net", nameof(ConsolidatedMonthlyReportRow.BankNetFlow))
                ]),
            2 => (
                "GST & GSTR-3B Compliance",
                "GstCompliance",
                GstBranchRows.Cast<object>(),
                [
                    new("Branch", nameof(ConsolidatedGstBranchReportRow.BranchName)),
                    new("GSTIN", nameof(ConsolidatedGstBranchReportRow.Gstin)),
                    new("Output GST", nameof(ConsolidatedGstBranchReportRow.BooksOutputTotal)),
                    new("Input ITC", nameof(ConsolidatedGstBranchReportRow.BooksInputTotal)),
                    new("Net GST", nameof(ConsolidatedGstBranchReportRow.NetGstPosition)),
                    new("3B Out GST", nameof(ConsolidatedGstBranchReportRow.Gstr3bOutwardGst)),
                    new("3B Net ITC", nameof(ConsolidatedGstBranchReportRow.Gstr3bNetItc)),
                    new("Recon Status", nameof(ConsolidatedGstBranchReportRow.ReconStatus))
                ]),
            3 => (
                "GST Rate Slabs",
                "GstSlabs",
                FilteredGstSlabRows.Cast<object>(),
                [
                    new("Slab", nameof(ConsolidatedGstSlabReportRow.RateLabel)),
                    new("Sales #", nameof(ConsolidatedGstSlabReportRow.SalesCount)),
                    new("Sales Taxable", nameof(ConsolidatedGstSlabReportRow.SalesTaxable)),
                    new("Sales GST", nameof(ConsolidatedGstSlabReportRow.SalesGst)),
                    new("Purch #", nameof(ConsolidatedGstSlabReportRow.PurchaseCount)),
                    new("Purch Taxable", nameof(ConsolidatedGstSlabReportRow.PurchaseTaxable)),
                    new("Purch GST", nameof(ConsolidatedGstSlabReportRow.PurchaseGst)),
                    new("Net GST", nameof(ConsolidatedGstSlabReportRow.NetGst))
                ]),
            4 => (
                "Banking & Cash Treasury",
                "Treasury",
                TreasuryRows.Cast<object>(),
                [
                    new("Branch", nameof(ConsolidatedTreasuryReportRow.BranchName)),
                    new("Bank Accts", nameof(ConsolidatedTreasuryReportRow.BankAccountCount)),
                    new("Bank Txns", nameof(ConsolidatedTreasuryReportRow.BankTxnCount)),
                    new("Bank Inflow", nameof(ConsolidatedTreasuryReportRow.BankTotalCredit)),
                    new("Bank Outflow", nameof(ConsolidatedTreasuryReportRow.BankTotalDebit)),
                    new("Bank Net", nameof(ConsolidatedTreasuryReportRow.BankNetFlow)),
                    new("Pending Map", nameof(ConsolidatedTreasuryReportRow.BankPendingMappingCount)),
                    new("Cash Net", nameof(ConsolidatedTreasuryReportRow.CashNetFlow))
                ]),
            5 => (
                "Top Customers & Suppliers",
                "TopParties",
                FilteredTopCustomers.Concat(FilteredTopSuppliers).Cast<object>(),
                [
                    new("Type", nameof(ConsolidatedPartyReportRow.Category)),
                    new("Party Name", nameof(ConsolidatedPartyReportRow.PartyName)),
                    new("GSTIN", nameof(ConsolidatedPartyReportRow.PartyGstin)),
                    new("Branches", nameof(ConsolidatedPartyReportRow.BranchSpread)),
                    new("Invoices", nameof(ConsolidatedPartyReportRow.InvoiceCount)),
                    new("Taxable", nameof(ConsolidatedPartyReportRow.TaxableValue)),
                    new("Total GST", nameof(ConsolidatedPartyReportRow.TotalGst)),
                    new("Total Value", nameof(ConsolidatedPartyReportRow.TotalValue))
                ]),
            6 => (
                "Exceptions & Open Actions",
                "Exceptions",
                FilteredExceptionRows.Cast<object>(),
                [
                    new("Branch", nameof(ConsolidatedExceptionReportRow.BranchName)),
                    new("Module", nameof(ConsolidatedExceptionReportRow.Module)),
                    new("Severity", nameof(ConsolidatedExceptionReportRow.Severity)),
                    new("Issue", nameof(ConsolidatedExceptionReportRow.Title)),
                    new("Details", nameof(ConsolidatedExceptionReportRow.Detail)),
                    new("Status", nameof(ConsolidatedExceptionReportRow.Status))
                ]),
            _ => (
                "Branch Executive Matrix",
                "BranchMatrix",
                BranchDetailRows.Cast<object>(),
                [
                    new("Branch", nameof(ConsolidatedBranchDetailRow.Name)),
                    new("GSTIN", nameof(ConsolidatedBranchDetailRow.Gstin)),
                    new("Sales Taxable", nameof(ConsolidatedBranchDetailRow.SalesTaxable)),
                    new("Purch Taxable", nameof(ConsolidatedBranchDetailRow.PurchaseTaxable)),
                    new("Gross Margin", nameof(ConsolidatedBranchDetailRow.EstimatedGrossMargin)),
                    new("Net GST", nameof(ConsolidatedBranchDetailRow.NetGstLiability)),
                    new("Bank Net", nameof(ConsolidatedBranchDetailRow.BankNetFlow)),
                    new("Health", nameof(ConsolidatedBranchDetailRow.HealthLabel))
                ])
        };
    }

    private static string CompactBranchLabel(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Branch";
        var trimmed = name.Trim();
        return trimmed.Length <= 18 ? trimmed : trimmed[..16] + "…";
    }

    private static string FormatChartMoney(double value)
    {
        var amount = Math.Abs(value);
        if (amount >= 10_000_000d) return $"₹{(value / 10_000_000d).ToString("0.##", IndianCulture)} Cr";
        if (amount >= 100_000d) return $"₹{(value / 100_000d).ToString("0.##", IndianCulture)} L";
        if (amount >= 1_000d) return $"₹{(value / 1_000d).ToString("0.#", IndianCulture)} K";
        return $"₹{Math.Round(value).ToString("0", IndianCulture)}";
    }

    private static string SanitizeFileToken(string value)
    {
        var cleaned = new string((value ?? "Client")
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')
            .ToArray())
            .Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "Client" : cleaned;
    }
}

