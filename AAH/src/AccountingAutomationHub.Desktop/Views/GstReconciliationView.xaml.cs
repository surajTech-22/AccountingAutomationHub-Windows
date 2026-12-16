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

    private void OpenJournal_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this)?.DataContext is MainWindowViewModel main)
        {
            main.NavigateFromAccountingActivity("Journal");
        }
    }

    private void OpenPurchase_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this)?.DataContext is MainWindowViewModel main)
            main.NavigateFromAccountingActivity("Purchase");
    }
}
