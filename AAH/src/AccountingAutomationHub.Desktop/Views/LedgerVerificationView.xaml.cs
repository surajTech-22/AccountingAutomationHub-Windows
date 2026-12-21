using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Reconciliation;

namespace AccountingAutomationHub.Desktop.Views;

public partial class LedgerVerificationView : UserControl
{
    public LedgerVerificationView()
    {
        InitializeComponent();
    }

    public bool FocusSearchBox(string? searchText = null)
    {
        TextBox? target = null;

        if (DataContext is LedgerVerificationViewModel { IsActionModalOpen: true } vm)
        {
            if (vm.IsManualLinkMode && ManualLinkSearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
                target = ManualLinkSearchBox;
            else if (vm.IsBankRemapMode && RemapSearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
                target = RemapSearchBox;
            else if (CounterLedgerSearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
                target = CounterLedgerSearchBox;
        }
        else if (LineSearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
        {
            target = LineSearchBox;
        }
        else if (PartySearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
        {
            target = PartySearchBox;
        }

        if (target is null)
            return false;

        if (searchText is not null)
            target.Text = searchText;

        target.Focus();
        target.SelectAll();
        return true;
    }

    private void LineMatchDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm || sender is not DataGrid grid)
            return;

        var rows = grid.SelectedItems.OfType<LedgerLineMatchDisplayRow>().ToList();
        vm.UpdateSelectedLineRows(rows);
    }

    private void LineMatchDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm || sender is not DataGrid grid)
            return;
        if (!IsClickOnDataGridRow(e.OriginalSource as DependencyObject))
            return;
        if (grid.SelectedItem is LedgerLineMatchDisplayRow row)
            vm.HandleLineDoubleClick(row);
    }

    private void SplitBookDataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm || sender is not DataGrid grid)
            return;
        if (!IsClickOnDataGridRow(e.OriginalSource as DependencyObject))
            return;
        if (grid.SelectedItem is SplitBookDisplayRow && vm.InspectSelectedSplitBookCommand.CanExecute(null))
            vm.InspectSelectedSplitBookCommand.Execute(null);
    }

    private void DailyGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm || sender is not DataGrid grid)
            return;
        if (!IsClickOnDataGridRow(e.OriginalSource as DependencyObject))
            return;
        if (grid.SelectedItem is DailyBalanceDisplayRow row)
            vm.DrillDownToDate(row);
    }

    private void MonthlyGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm || sender is not DataGrid grid)
            return;
        if (!IsClickOnDataGridRow(e.OriginalSource as DependencyObject))
            return;
        if (grid.SelectedItem is MonthlyClosingDisplayRow row)
            vm.DrillDownToMonth(row);
    }

    private void OverviewGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm || sender is not DataGrid grid)
            return;
        if (!IsClickOnDataGridRow(e.OriginalSource as DependencyObject))
            return;
        if (grid.SelectedItem is PartyVerificationOverviewRow row)
            vm.OpenOverviewPartyOnDoubleClick(row);
    }

    private static bool IsClickOnDataGridRow(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is DataGridRow)
                return true;
            if (source is System.Windows.Controls.Primitives.DataGridColumnHeader or Button)
                return false;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
}
