using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.Controls;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Banking;

namespace AccountingAutomationHub.Desktop.Views;

public partial class CashEntryView : UserControl
{
    private readonly HashSet<CashEntryRecord> _pendingRowSaves = [];
    private bool _rowSaveFlushScheduled;

    public CashEntryView()
    {
        InitializeComponent();
        CashSearchFilterBar.Attach("EntryDate", CashDebitCreditGrid, CashSingleAmountGrid);
    }

    private void CashEntryGrid_RowEditEnding(
        object sender,
        DataGridRowEditEndingEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true }) return;
        if (e.EditAction != DataGridEditAction.Commit ||
            e.Row.Item is not CashEntryRecord entry)
        {
            return;
        }

        // A searchable Ledger popup is part of the current cell interaction even
        // though WPF hosts the Popup in a separate window. Do not validate/save the
        // row while that list is open; validation can publish live refresh work and
        // disturb the popup before its Ledger choice has committed.
        if (FindVisualChild<SearchableComboBox>(e.Row) is { IsDropDownOpen: true }) return;

        _pendingRowSaves.Add(entry);
        if (_rowSaveFlushScheduled) return;
        _rowSaveFlushScheduled = true;

        Dispatcher.BeginInvoke(
            () =>
            {
                try
                {
                    var batch = _pendingRowSaves.ToArray();
                    _pendingRowSaves.Clear();
                    _rowSaveFlushScheduled = false;
                    foreach (var pending in batch)
                        ViewModel?.SaveCashEntryRecord(pending);
                }
                finally
                {
                    _rowSaveFlushScheduled = false;
                }
            },
            DispatcherPriority.DataBind);
    }

    private void CashLedgerPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true }) return;
        if (sender is not LedgerPicker picker) return;
        var entry = picker.DataContext as CashEntryRecord;
        if (entry is null && ViewModel?.IsCashVoucherEditorOpen == true)
            entry = ViewModel.CashVoucherDraft;
        if (entry is null) return;

        // Wait for LedgerPicker to commit its exact Master selection before asking
        // the central Ledger Total service for balance/suggestion information.
        Dispatcher.BeginInvoke(
            () => ViewModel?.RefreshCashLedgerTotalFor(entry),
            DispatcherPriority.DataBind);
    }

    private void SelectAllCashEntries_Click(object sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null) return;
        var grid = vm.IsDebitCreditLayout ? CashDebitCreditGrid : CashSingleAmountGrid;
        AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.SelectAllRows(grid);
    }

    private void ClearCashSelection_Click(object sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null) return;
        var grid = vm.IsDebitCreditLayout ? CashDebitCreditGrid : CashSingleAmountGrid;
        AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.ClearRowSelection(grid);
    }

    private void BulkDeleteCashEntries_Click(object sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null) return;
        var grid = vm.IsDebitCreditLayout ? CashDebitCreditGrid : CashSingleAmountGrid;
        var selected = AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.GetSelectedOrCellItems<CashEntryRecord>(grid);
        vm.DeleteSelectedCashEntries(selected);
    }

    private void BulkApproveCashEntries_Click(object sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null) return;
        var grid = vm.IsDebitCreditLayout ? CashDebitCreditGrid : CashSingleAmountGrid;
        var selected = AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.GetSelectedOrCellItems<CashEntryRecord>(grid);
        vm.ApproveSelectedCashEntries(selected);
    }

    private void BulkReverseCashEntries_Click(object sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null) return;
        var grid = vm.IsDebitCreditLayout ? CashDebitCreditGrid : CashSingleAmountGrid;
        var selected = AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.GetSelectedOrCellItems<CashEntryRecord>(grid);
        vm.ReverseSelectedCashEntries(selected);
    }

    private void AdvancedCloneCash_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true }) return;
        var vm = ViewModel;
        var source = vm?.SelectedCashEntry;
        if (vm is null || source is null || source.Id <= 0) return;
        if (System.Windows.Application.Current is not App app || app.Preferences is null) return;
        var window = new AdvancedCloneWindow(source.ClientId, source.FinancialYear, source.Amount, source.EntryDate, app.Preferences)
        {
            Owner = Window.GetWindow(this)
        };
        if (window.ShowDialog() == true && window.Schedule.Count > 0)
            vm.CreateCashCloneSeries(window.Schedule);
    }

    private void RecurringCash_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true } vm || vm.RecurringClientId <= 0) return;
        if (System.Windows.Application.Current is not App app || app.Preferences is null) return;
        var window = new RecurringDirectWindow(
            vm.RecurringClientId, vm.RecurringFinancialYear, "Cash", app.Preferences,
            vm.RefreshCashAfterRecurring,
            initialPlanId: null,
            onRunDeleted: vm.NotifyRecurringCashRunDeleted)
        {
            Owner = System.Windows.Window.GetWindow(this)
        };
        window.ShowDialog();
    }

    private void EditRecurringCashBatch_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true } vm || vm.RecurringClientId <= 0) return;
        if (System.Windows.Application.Current is not App app || app.Preferences is null) return;
        var selectedRun = vm.SelectedCashEntry?.SourceRunId?.Trim() ?? string.Empty;
        var initialPlan = selectedRun.StartsWith("R23:", StringComparison.OrdinalIgnoreCase)
            ? selectedRun["R23:".Length..].Trim()
            : "__OPEN_MANAGE__";
        var window = new RecurringDirectWindow(
            vm.RecurringClientId, vm.RecurringFinancialYear, "Cash", app.Preferences,
            vm.RefreshCashAfterRecurring,
            initialPlanId: initialPlan,
            onRunDeleted: vm.NotifyRecurringCashRunDeleted)
        {
            Owner = Window.GetWindow(this)
        };
        window.ShowDialog();
    }

    private void BulkEditCashEntries_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true } vm) return;
        var grid = vm.IsDebitCreditLayout ? CashDebitCreditGrid : CashSingleAmountGrid;
        var selected = AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.GetSelectedOrCellItems<CashEntryRecord>(grid);
        if (selected.Length == 0)
        {
            MessageBox.Show(Window.GetWindow(this), "Select one or more Cash rows first (Ctrl/Shift or Select All).", "Bulk Edit Cash Entries", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var dialog = new Window
        {
            Title = $"Bulk Edit {selected.Length:N0} Selected Cash Entries",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MinWidth = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            Background = owner?.Background
        };

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = $"Apply updates to all {selected.Length:N0} selected Cash row(s). Only checked fields are modified.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            FontWeight = FontWeights.SemiBold
        });

        var chkNarr = new CheckBox { Content = "Update Narration (leave empty to clear blank)", Margin = new Thickness(0, 0, 0, 4) };
        var txtNarr = new TextBox { IsEnabled = false, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 0, 0, 10) };
        chkNarr.Checked += (_, _) => txtNarr.IsEnabled = true;
        chkNarr.Unchecked += (_, _) => txtNarr.IsEnabled = false;
        root.Children.Add(chkNarr);
        root.Children.Add(txtNarr);

        var chkLedger = new CheckBox { Content = "Update Entry Ledger", Margin = new Thickness(0, 0, 0, 4) };
        var cmbLedger = new ComboBox { IsEnabled = false, IsEditable = true, IsTextSearchEnabled = true, ItemsSource = vm.MasterLedgerNames, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 10) };
        chkLedger.Checked += (_, _) => cmbLedger.IsEnabled = true;
        chkLedger.Unchecked += (_, _) => cmbLedger.IsEnabled = false;
        root.Children.Add(chkLedger);
        root.Children.Add(cmbLedger);

        var chkCommon = new CheckBox { Content = "Update Cash / Common Ledger", Margin = new Thickness(0, 0, 0, 4) };
        var cmbCommon = new ComboBox { IsEnabled = false, IsEditable = false, ItemsSource = vm.CashInHandLedgerNames, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 10) };
        chkCommon.Checked += (_, _) => cmbCommon.IsEnabled = true;
        chkCommon.Unchecked += (_, _) => cmbCommon.IsEnabled = false;
        root.Children.Add(chkCommon);
        root.Children.Add(cmbCommon);

        var chkAmount = new CheckBox { Content = "Update Amount (keeps each row's Dr/Cr side)", Margin = new Thickness(0, 0, 0, 4) };
        var txtAmount = new TextBox { IsEnabled = false, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 0, 0, 14) };
        chkAmount.Checked += (_, _) => txtAmount.IsEnabled = true;
        chkAmount.Unchecked += (_, _) => txtAmount.IsEnabled = false;
        root.Children.Add(chkAmount);
        root.Children.Add(txtAmount);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var apply = new Button { Content = $"Apply to {selected.Length:N0} Row(s)", IsDefault = true, Padding = new Thickness(14, 6, 14, 6) };
        cancel.Click += (_, _) => dialog.DialogResult = false;
        apply.Click += (_, _) =>
        {
            try
            {
                var uNarr = chkNarr.IsChecked == true;
                var uLed = chkLedger.IsChecked == true;
                var uCom = chkCommon.IsChecked == true;
                var uAmt = chkAmount.IsChecked == true;
                if (!uNarr && !uLed && !uCom && !uAmt)
                    throw new InvalidOperationException("Check at least one field to update.");
                decimal? amt = null;
                if (uAmt)
                {
                    if (!decimal.TryParse((txtAmount.Text ?? string.Empty).Replace(",", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed < 0.01m)
                        throw new InvalidOperationException("Enter a valid positive amount.");
                    amt = parsed;
                }
                var updated = vm.BulkEditSelectedCashEntries(
                    selected,
                    uNarr, txtNarr.Text ?? string.Empty,
                    uLed, cmbLedger.Text ?? string.Empty,
                    uCom, cmbCommon.SelectedItem?.ToString() ?? cmbCommon.Text ?? string.Empty,
                    uAmt, amt);
                if (updated > 0) dialog.DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(dialog, ex.Message, "Bulk Edit Cash Entries", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        root.Children.Add(buttons);
        dialog.Content = root;
        dialog.ShowDialog();
    }

    private BankingViewModel? ViewModel =>
        (DataContext as CashEntryViewModel)?.Core;

    // Do not validate/save a Cash row merely because its Ledger popup closes or
    // moves keyboard focus. Popup focus is part of normal ComboBox selection and
    // the old lifecycle handlers could validate an incomplete row while the user
    // was still choosing a Ledger, making the list close/reopen and feel impossible
    // to select. RowEditEnding and Save Selected Row remain the persistence points.

    private void CashSelectorGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true }) return;
        if (sender is not DataGrid grid || !IsCashSelectorColumn(grid.CurrentColumn)) return;
        if (Keyboard.FocusedElement is DependencyObject focused &&
            FindVisualParent<SearchableComboBox>(focused) is not null) return;

        var open = e.Key is Key.F2 or Key.F4 ||
                   ((e.Key is Key.Down or Key.Up) && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
        if (!open) return;

        var selector = GetCurrentSelector(grid);
        if (selector is null)
            grid.Dispatcher.BeginInvoke(() => GetCurrentSelector(grid)?.ActivateSelector(true), DispatcherPriority.Input);
        else
            selector.ActivateSelector(true);
        e.Handled = true;
    }

    private void CashSelectorGrid_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (ViewModel is not { CanEditAccounting: true }) return;
        if (sender is not DataGrid grid || string.IsNullOrEmpty(e.Text) ||
            !IsCashSelectorColumn(grid.CurrentColumn)) return;
        if (Keyboard.FocusedElement is DependencyObject focused &&
            FindVisualParent<SearchableComboBox>(focused) is not null) return;

        var selector = GetCurrentSelector(grid);
        if (selector is null)
            grid.Dispatcher.BeginInvoke(() => GetCurrentSelector(grid)?.BeginTyping(e.Text), DispatcherPriority.Input);
        else
            selector.BeginTyping(e.Text);
        e.Handled = true;
    }

    private static bool IsCashSelectorColumn(DataGridColumn? column)
    {
        var header = column?.Header?.ToString() ?? string.Empty;
        return header.Equals("Ledger Name", StringComparison.OrdinalIgnoreCase) ||
               header.Equals("Map / Create As", StringComparison.OrdinalIgnoreCase) ||
               header.Equals("Parent Group", StringComparison.OrdinalIgnoreCase);
    }

    private static SearchableComboBox? GetCurrentSelector(DataGrid grid)
    {
        if (grid.CurrentItem is null || grid.CurrentColumn is null) return null;
        grid.ScrollIntoView(grid.CurrentItem, grid.CurrentColumn);
        grid.UpdateLayout();
        var content = grid.CurrentColumn.GetCellContent(grid.CurrentItem);
        return content as SearchableComboBox ?? FindVisualChild<SearchableComboBox>(content);
    }

    private static T? FindVisualChild<T>(DependencyObject? source) where T : DependencyObject
    {
        if (source is null) return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
        {
            var child = VisualTreeHelper.GetChild(source, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindVisualParent<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

}
