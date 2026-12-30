using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Gst;

namespace AccountingAutomationHub.Desktop.Views;

public partial class GstReconciliationView : UserControl
{
    public GstReconciliationView() => InitializeComponent();

    private void ReconciliationGrid_SelectedCellsChanged(object sender, SelectedCellsChangedEventArgs e) =>
        UpdateTaxBreakupFromGrid();

    private void ReconciliationGrid_CurrentCellChanged(object? sender, EventArgs e) =>
        UpdateTaxBreakupFromGrid();

    private void ReconciliationGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateTaxBreakupFromGrid();

    private void ReconciliationGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (FindVisualParent<DataGridCell>(source) is null &&
            FindVisualParent<DataGridRowHeader>(source) is null)
            return;

        Dispatcher.BeginInvoke(UpdateTaxBreakupFromGrid, DispatcherPriority.Input);
    }

    private async void ReconciliationGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not GstReconciliationViewModel viewModel ||
            e.OriginalSource is not DependencyObject source)
            return;

        var cell = FindVisualParent<DataGridCell>(source);
        var visualRow = FindVisualParent<DataGridRow>(source);
        if (cell is null && visualRow is null) return;
        var row = cell?.DataContext as GstReconciliationRow
            ?? visualRow?.Item as GstReconciliationRow;
        if (row is null) return;

        var columnKey = ExtractColumnPropertyKey(cell?.Column ?? ReconciliationGrid.CurrentCell.Column) ?? string.Empty;
        switch (columnKey)
        {
            // Books columns -> month-linked Sales / Purchase / RCM / Journal
            case nameof(GstReconciliationRow.BooksOutput):
            case nameof(GstReconciliationRow.OutputDifference):
                NavigateFromPeriod("Sales", row.PeriodKey, viewModel.ReportingFrequency, targetTabIndex: 0);
                e.Handled = true;
                return;

            case nameof(GstReconciliationRow.BooksRcmTaxable):
            case nameof(GstReconciliationRow.RcmTaxableDifference):
            case nameof(GstReconciliationRow.BooksRcmLiabilityGst):
            case nameof(GstReconciliationRow.RcmGstDifference):
                NavigateFromPeriod("Purchase", row.PeriodKey, viewModel.ReportingFrequency, targetTabIndex: 1);
                e.Handled = true;
                return;

            case nameof(GstReconciliationRow.BooksItc):
            case nameof(GstReconciliationRow.ItcDifference):
                NavigateFromPeriod("Purchase", row.PeriodKey, viewModel.ReportingFrequency, targetTabIndex: 0);
                e.Handled = true;
                return;

            // 3B columns -> open matching month/quarter GSTR-3B PDF directly
            case nameof(GstReconciliationRow.PortalOutput):
            case nameof(GstReconciliationRow.PortalRcmTaxable):
            case nameof(GstReconciliationRow.PortalRcmGst):
            case nameof(GstReconciliationRow.PortalItc):
            case nameof(GstReconciliationRow.PortalNet):
            case nameof(GstReconciliationRow.TaxPayable):
            case nameof(GstReconciliationRow.ItcUsed):
            case nameof(GstReconciliationRow.CashPaid):
            case nameof(GstReconciliationRow.Interest):
            case nameof(GstReconciliationRow.LateFee):
            case nameof(GstReconciliationRow.RcmCash):
            case nameof(GstReconciliationRow.OffsetTotal):
            case nameof(GstReconciliationRow.PaymentDifference):
                OpenReturnPdfForPeriod(viewModel, row.PeriodKey, row.PeriodLabel, cell ?? (UIElement)ReconciliationGrid);
                e.Handled = true;
                return;

            // Cash + Credit Ledger columns -> jump directly to exact Excel cell(s)
            case nameof(GstReconciliationRow.PortalLedgerBalance):
            case nameof(GstReconciliationRow.LedgerDifference):
                await OpenLedgerExcelForPeriodAsync(
                    viewModel,
                    row.PeriodKey,
                    row.PeriodLabel,
                    ledgerTypeFilter: null,
                    taxHead: null,
                    useOpeningRow: false,
                    anchor: cell ?? (UIElement)ReconciliationGrid);
                e.Handled = true;
                return;

            // Period / Books Net / Books Position / Status -> linked Journal period
            default:
                NavigateFromPeriod("Journal", row.PeriodKey, viewModel.ReportingFrequency, targetTabIndex: null);
                e.Handled = true;
                return;
        }
    }

    private async void BreakupGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not GstReconciliationViewModel viewModel ||
            e.OriginalSource is not DependencyObject source)
            return;

        var cell = FindVisualParent<DataGridCell>(source);
        var breakupRow = cell?.DataContext as GstBreakupDisplayRow
            ?? FindVisualParent<DataGridRow>(source)?.Item as GstBreakupDisplayRow;
        var periodKey = viewModel.ActivePeriodKey;
        if (breakupRow is null || string.IsNullOrWhiteSpace(periodKey))
            return;

        var label = breakupRow.Label ?? string.Empty;
        var columnKey = ExtractColumnPropertyKey(cell?.Column ?? BreakupGrid.CurrentCell.Column) ?? string.Empty;
        var taxHead = columnKey switch
        {
            nameof(GstBreakupDisplayRow.Igst) => "IGST",
            nameof(GstBreakupDisplayRow.Cgst) => "CGST",
            nameof(GstBreakupDisplayRow.Sgst) => "SGST",
            nameof(GstBreakupDisplayRow.Cess) => "CESS",
            nameof(GstBreakupDisplayRow.Total) => "TOTAL",
            _ => null
        };

        if (label.Contains("Credit Ledger", StringComparison.OrdinalIgnoreCase) &&
            !label.Contains("Cash + Credit", StringComparison.OrdinalIgnoreCase))
        {
            await OpenLedgerExcelForPeriodAsync(
                viewModel, periodKey, periodKey, "Electronic Credit Ledger", taxHead, false, cell ?? (UIElement)BreakupGrid);
            e.Handled = true;
            return;
        }

        if (label.Contains("Cash Ledger", StringComparison.OrdinalIgnoreCase) &&
            !label.Contains("Cash + Credit", StringComparison.OrdinalIgnoreCase))
        {
            await OpenLedgerExcelForPeriodAsync(
                viewModel, periodKey, periodKey, "Electronic Cash Ledger", taxHead, false, cell ?? (UIElement)BreakupGrid);
            e.Handled = true;
            return;
        }

        if (label.Contains("Cash + Credit", StringComparison.OrdinalIgnoreCase))
        {
            await OpenLedgerExcelForPeriodAsync(
                viewModel, periodKey, periodKey, null, taxHead, false, cell ?? (UIElement)BreakupGrid);
            e.Handled = true;
            return;
        }

        if (label.StartsWith("3B ", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("6.1 ", StringComparison.OrdinalIgnoreCase) ||
            label.Equals("RCM Cash", StringComparison.OrdinalIgnoreCase) ||
            label.Equals("Payment Diff", StringComparison.OrdinalIgnoreCase))
        {
            OpenReturnPdfForPeriod(viewModel, periodKey, periodKey, cell ?? (UIElement)BreakupGrid);
            e.Handled = true;
            return;
        }

        if (label.Contains("Output", StringComparison.OrdinalIgnoreCase))
        {
            NavigateFromPeriod("Sales", periodKey, viewModel.ReportingFrequency, targetTabIndex: 0);
            e.Handled = true;
            return;
        }

        if (label.Contains("RCM", StringComparison.OrdinalIgnoreCase))
        {
            NavigateFromPeriod("Purchase", periodKey, viewModel.ReportingFrequency, targetTabIndex: 1);
            e.Handled = true;
            return;
        }

        if (label.Contains("ITC", StringComparison.OrdinalIgnoreCase))
        {
            NavigateFromPeriod("Purchase", periodKey, viewModel.ReportingFrequency, targetTabIndex: 0);
            e.Handled = true;
            return;
        }

        NavigateFromPeriod("Journal", periodKey, viewModel.ReportingFrequency, targetTabIndex: null);
        e.Handled = true;
    }

    private void ReturnSummaryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not GstReconciliationViewModel viewModel ||
            e.OriginalSource is not DependencyObject source)
            return;

        var cell = FindVisualParent<DataGridCell>(source);
        var visualRow = FindVisualParent<DataGridRow>(source);
        if (cell is null && visualRow is null) return;
        var record = cell?.DataContext as Gstr3bReturnRecord
            ?? visualRow?.Item as Gstr3bReturnRecord;
        if (record is null) return;

        OpenReturnPdfForPeriod(viewModel, record.PeriodKey, record.PeriodLabel, cell ?? (UIElement)ReturnSummaryGrid);
        e.Handled = true;
    }

    private async void PortalLedgersGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not GstReconciliationViewModel viewModel ||
            e.OriginalSource is not DependencyObject source)
            return;

        var cell = FindVisualParent<DataGridCell>(source);
        var record = cell?.DataContext as GstLedgerPeriodBalance
            ?? FindVisualParent<DataGridRow>(source)?.Item as GstLedgerPeriodBalance;
        if (record is null) return;

        var columnKey = ExtractColumnPropertyKey(cell?.Column ?? PortalLedgersGrid.CurrentCell.Column) ?? string.Empty;
        var useOpening = columnKey.StartsWith("Opening", StringComparison.OrdinalIgnoreCase);
        var taxHead = columnKey.EndsWith("Igst", StringComparison.OrdinalIgnoreCase) ? "IGST"
            : columnKey.EndsWith("Cgst", StringComparison.OrdinalIgnoreCase) ? "CGST"
            : columnKey.EndsWith("Sgst", StringComparison.OrdinalIgnoreCase) ? "SGST"
            : columnKey.EndsWith("Cess", StringComparison.OrdinalIgnoreCase) ? "CESS"
            : columnKey.EndsWith("Total", StringComparison.OrdinalIgnoreCase) ? "TOTAL"
            : null;

        await OpenLedgerExcelForPeriodAsync(
            viewModel,
            record.PeriodKey,
            record.PeriodLabel,
            record.LedgerType,
            taxHead,
            useOpening,
            cell ?? (UIElement)PortalLedgersGrid);
        e.Handled = true;
    }

    private void OpenReturnPdfForPeriod(
        GstReconciliationViewModel viewModel,
        string periodKey,
        string periodLabel,
        UIElement anchor)
    {
        var pdfOptions = viewModel.ResolveReturnPdfOptions(periodKey);
        if (pdfOptions.Count == 0)
        {
            viewModel.ReportEvidenceStatus($"No GSTR-3B PDF file was found on disk for {periodLabel}. Reimport or check the Automation Folder.");
            return;
        }

        if (pdfOptions.Count == 1)
        {
            viewModel.OpenGstr3bPdf(pdfOptions[0]);
            return;
        }

        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, PlacementTarget = anchor };
        foreach (var option in pdfOptions)
        {
            var item = new MenuItem { Header = $"Open {option.PeriodLabel} PDF ({option.FileName})" };
            var captured = option;
            item.Click += (_, _) => viewModel.OpenGstr3bPdf(captured);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task OpenLedgerExcelForPeriodAsync(
        GstReconciliationViewModel viewModel,
        string periodKey,
        string periodLabel,
        string? ledgerTypeFilter,
        string? taxHead,
        bool useOpeningRow,
        UIElement anchor)
    {
        var options = viewModel.ResolveLedgerJumpOptions(periodKey, ledgerTypeFilter, taxHead, useOpeningRow);
        if (options.Count == 0)
        {
            var scope = string.IsNullOrWhiteSpace(ledgerTypeFilter) ? "Cash/Credit Ledger" : ledgerTypeFilter;
            viewModel.ReportEvidenceStatus($"No {scope} Excel/CSV file was found on disk for {periodLabel}.");
            return;
        }

        if (options.Count == 1)
        {
            await viewModel.OpenLedgerJumpOptionAsync(options[0]);
            return;
        }

        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, PlacementTarget = anchor };
        foreach (var option in options)
        {
            var item = new MenuItem { Header = option.DisplayLabel };
            var captured = option;
            item.Click += async (_, _) => await viewModel.OpenLedgerJumpOptionAsync(captured);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        var current = child;
        while (current is not null)
        {
            if (current is T match) return match;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void UpdateTaxBreakupFromGrid()
    {
        if (DataContext is not GstReconciliationViewModel viewModel || ReconciliationGrid is null)
            return;

        // If full rows are selected (via row header click / Shift+Space), show complete period summary.
        if (ReconciliationGrid.SelectedItems.Count > 0 &&
            ReconciliationGrid.SelectedItems[0] is GstReconciliationRow selectedRow)
        {
            viewModel.ShowBreakupForSelection(selectedRow, null);
            return;
        }

        if (ReconciliationGrid.CurrentCell.IsValid &&
            ReconciliationGrid.CurrentCell.Item is GstReconciliationRow currentRow)
        {
            viewModel.ShowBreakupForSelection(currentRow, ExtractColumnPropertyKey(ReconciliationGrid.CurrentCell.Column));
            return;
        }

        var firstCell = ReconciliationGrid.SelectedCells.FirstOrDefault(cell => cell.IsValid && cell.Item is GstReconciliationRow);
        if (firstCell.IsValid && firstCell.Item is GstReconciliationRow cellRow)
        {
            viewModel.ShowBreakupForSelection(cellRow, ExtractColumnPropertyKey(firstCell.Column));
            return;
        }
    }

    private static string? ExtractColumnPropertyKey(DataGridColumn? column)
    {
        if (column is DataGridBoundColumn { Binding: Binding binding } &&
            binding.Path?.Path is { Length: > 0 } path)
        {
            return path.Trim();
        }
        return column?.SortMemberPath?.Trim();
    }

    private async void NilSalesSelection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox)
            checkBox.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateSource();

        if (DataContext is GstReconciliationViewModel viewModel)
            await viewModel.AutoSaveNilSalesSelectionsAsync();
    }

    private async void SelectAllNilSales_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not GstReconciliationViewModel viewModel || !viewModel.CanControlGst) return;
        var changed = false;
        foreach (var option in viewModel.NilSalesOptions)
        {
            if (option.CanSelect && !option.IsSelected)
            {
                option.IsSelected = true;
                changed = true;
            }
        }
        if (changed)
            await viewModel.AutoSaveNilSalesSelectionsAsync();
    }

    private async void ClearAllNilSales_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not GstReconciliationViewModel viewModel || !viewModel.CanControlGst) return;
        var changed = false;
        foreach (var option in viewModel.NilSalesOptions)
        {
            if (option.CanSelect && option.IsSelected)
            {
                option.IsSelected = false;
                changed = true;
            }
        }
        if (changed)
            await viewModel.AutoSaveNilSalesSelectionsAsync();
    }

    private void OpenSales_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm)
            NavigateFromPeriod("Sales", vm.ActivePeriodKey, vm.ReportingFrequency, targetTabIndex: 0);
    }

    private void OpenPurchase_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm)
            NavigateFromPeriod("Purchase", vm.ActivePeriodKey, vm.ReportingFrequency, targetTabIndex: 0);
    }

    private void OpenJournal_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm)
            NavigateFromPeriod("Journal", vm.ActivePeriodKey, vm.ReportingFrequency, targetTabIndex: null);
    }

    private void BreakupOpenSales_Click(object sender, RoutedEventArgs e) => OpenSales_Click(sender, e);

    private void BreakupOpenPurchase_Click(object sender, RoutedEventArgs e) => OpenPurchase_Click(sender, e);

    private void BreakupOpenRcm_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm)
            NavigateFromPeriod("Purchase", vm.ActivePeriodKey, vm.ReportingFrequency, targetTabIndex: 1);
    }

    private void BreakupOpenJournal_Click(object sender, RoutedEventArgs e) => OpenJournal_Click(sender, e);

    private void BreakupOpen3bPdf_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm && !string.IsNullOrWhiteSpace(vm.ActivePeriodKey))
            OpenReturnPdfForPeriod(vm, vm.ActivePeriodKey, vm.ActivePeriodKey, sender as UIElement ?? this);
    }

    private async void BreakupOpenCreditExcel_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm && !string.IsNullOrWhiteSpace(vm.ActivePeriodKey))
            await OpenLedgerExcelForPeriodAsync(vm, vm.ActivePeriodKey, vm.ActivePeriodKey, "Electronic Credit Ledger", null, false, sender as UIElement ?? this);
    }

    private async void BreakupOpenCashExcel_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is GstReconciliationViewModel vm && !string.IsNullOrWhiteSpace(vm.ActivePeriodKey))
            await OpenLedgerExcelForPeriodAsync(vm, vm.ActivePeriodKey, vm.ActivePeriodKey, "Electronic Cash Ledger", null, false, sender as UIElement ?? this);
    }

    private void NavigateFromPeriod(string targetModule, string? periodKey, string? reportingFrequency, int? targetTabIndex)
    {
        if (Window.GetWindow(this)?.DataContext is MainWindowViewModel main)
        {
            main.NavigateFromGstPeriod(targetModule, periodKey, reportingFrequency, targetTabIndex);
        }
    }
}
