using System.Collections;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.Controls;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Purchases;

namespace AccountingAutomationHub.Desktop.Views;

public partial class PurchaseRecordsGrid :
    UserControl
{
    private readonly ConditionalWeakTable<SearchableComboBox, SelectorEditState> _selectorEditStates = new();
    private PurchaseImportRecord[] _pendingMultiSelectRows = [];
    private PurchaseImportRecord? _pendingMultiSelectAnchor;
    private PurchaseImportRecord? _lastActiveRow;
    private PendingBulkFieldApply? _pendingBulkApply;
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(IEnumerable),
            typeof(PurchaseRecordsGrid),
            new PropertyMetadata(null));

    public static readonly DependencyProperty FinancialYearStartProperty =
        DependencyProperty.Register(nameof(FinancialYearStart), typeof(DateTime?), typeof(PurchaseRecordsGrid), new PropertyMetadata(null));
    public static readonly DependencyProperty FinancialYearEndProperty =
        DependencyProperty.Register(nameof(FinancialYearEnd), typeof(DateTime?), typeof(PurchaseRecordsGrid), new PropertyMetadata(null));

    public static readonly DependencyProperty ShowTwoBOnlyActionProperty =
        DependencyProperty.Register(nameof(ShowTwoBOnlyAction), typeof(bool), typeof(PurchaseRecordsGrid), new PropertyMetadata(false, OnBulkTreatmentConfigChanged));

    public static readonly DependencyProperty BulkTreatmentModeProperty =
        DependencyProperty.Register(nameof(BulkTreatmentMode), typeof(string), typeof(PurchaseRecordsGrid), new PropertyMetadata(string.Empty, OnBulkTreatmentConfigChanged));

    public PurchaseRecordsGrid()
    {
        InitializeComponent();
        SearchFilterBar.Attach("GstDate", RecordsGrid);
        Loaded += (_, _) => UpdateBulkTreatmentBar();
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(
            ItemsSourceProperty);
        set => SetValue(
            ItemsSourceProperty,
            value);
    }
    public DateTime? FinancialYearStart
    {
        get => (DateTime?)GetValue(FinancialYearStartProperty);
        set => SetValue(FinancialYearStartProperty, value);
    }
    public DateTime? FinancialYearEnd
    {
        get => (DateTime?)GetValue(FinancialYearEndProperty);
        set => SetValue(FinancialYearEndProperty, value);
    }
    public bool ShowTwoBOnlyAction
    {
        get => (bool)GetValue(ShowTwoBOnlyActionProperty);
        set => SetValue(ShowTwoBOnlyActionProperty, value);
    }
    public string BulkTreatmentMode
    {
        get => (string)GetValue(BulkTreatmentModeProperty);
        set => SetValue(BulkTreatmentModeProperty, value);
    }

    private static void OnBulkTreatmentConfigChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PurchaseRecordsGrid grid)
            grid.UpdateBulkTreatmentBar();
    }

    private void UpdateBulkTreatmentBar()
    {
        if (BulkTreatmentBar is null || BulkTreatmentSelector is null) return;
        var mode = (BulkTreatmentMode ?? string.Empty).Trim();
        if (ShowTwoBOnlyAction || mode.Length == 0)
        {
            BulkTreatmentBar.Visibility = Visibility.Collapsed;
            return;
        }

        string[] options = mode.Equals("RCM", StringComparison.OrdinalIgnoreCase)
            ?
            [
                PurchaseTreatmentPolicy.RcmReversed,
                PurchaseTreatmentPolicy.RcmSameMonth,
                PurchaseTreatmentPolicy.RcmNextMonth
            ]
            :
            [
                PurchaseTreatmentPolicy.GstIncludedInCost,
                PurchaseTreatmentPolicy.ShownInTwoB,
                PurchaseTreatmentPolicy.NotShownInTwoB
            ];

        var current = BulkTreatmentSelector.SelectedItem as string;
        BulkTreatmentSelector.ItemsSource = options;
        BulkTreatmentSelector.SelectedItem = current is not null && options.Contains(current, StringComparer.OrdinalIgnoreCase)
            ? options.First(opt => opt.Equals(current, StringComparison.OrdinalIgnoreCase))
            : options[0];
        BulkTreatmentBar.Visibility = Visibility.Visible;
    }

    private PurchaseImportRecord[] GetSelectedRows() =>
        RecordsGrid.SelectedItems
            .OfType<PurchaseImportRecord>()
            .Concat(RecordsGrid.SelectedCells.Select(cell => cell.Item).OfType<PurchaseImportRecord>())
            .GroupBy(row => row.PersistentId > 0 ? $"ID:{row.PersistentId}" : $"REF:{RuntimeHelpers.GetHashCode(row)}")
            .Select(group => group.First())
            .ToArray();

    private void SelectAllRows_Click(object sender, RoutedEventArgs e) =>
        AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.SelectAllRows(RecordsGrid);

    private void ClearSelection_Click(object sender, RoutedEventArgs e) =>
        AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.ClearRowSelection(RecordsGrid);

    private PurchaseImportRecord[] GetSelectedOrActiveRows()
    {
        var selected = GetSelectedRows();
        if (selected.Length > 0) return selected;
        if (RecordsGrid.CurrentItem is PurchaseImportRecord current && RecordsGrid.Items.Contains(current))
            return [current];
        if (_lastActiveRow is not null && RecordsGrid.Items.Contains(_lastActiveRow))
            return [_lastActiveRow];
        return [];
    }

    private void ApplyBulkTreatment_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true } viewModel) return;
        var treatment = (BulkTreatmentSelector?.SelectedItem as string ?? string.Empty).Trim();
        if (treatment.Length == 0) return;
        var selected = GetSelectedOrActiveRows();
        viewModel.ApplyBulkGstTreatment(selected, treatment);
    }

    private void RecordsGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            ClearPendingMultiSelect();
            return;
        }

        var combo = FindVisualParent<SearchableComboBox>(source);
        var clickedCell = FindVisualParent<DataGridCell>(source);
        PurchaseImportRecord? clickedRow = combo?.DataContext as PurchaseImportRecord
            ?? clickedCell?.DataContext as PurchaseImportRecord
            ?? FindVisualParent<DataGridRow>(source)?.Item as PurchaseImportRecord;
        var previousActiveRow = _lastActiveRow;
        if (clickedRow is not null)
            _lastActiveRow = clickedRow;

        var isSelectorHit = combo is not null ||
            (clickedCell is not null && IsSelectorColumn(clickedCell.Column));
        if (clickedRow is not null && isSelectorHit)
        {
            var selected = GetSelectedRows();
            if (selected.Length > 1 &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Control) &&
                selected.Any(r => ReferenceEquals(r, clickedRow) || (r.PersistentId > 0 && r.PersistentId == clickedRow.PersistentId)))
            {
                _pendingMultiSelectRows = selected;
                _pendingMultiSelectAnchor = clickedRow;
                if (combo is not null)
                    ArmSelectorFromControl(combo, clickedRow, selected);
                return;
            }

            if (combo is not null &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                ArmSelectorFromControl(combo, clickedRow);
            }

            // SearchableComboBox's inner TextBox handles MouseLeftButtonDown before DataGridCell
            // sees it, which previously left the clicked row out of SelectedCells (causing Row 1
            // to be missed by Shift-selection and Apply to Selected). Sync cell selection explicitly.
            if (combo is not null && clickedCell?.Column is not null)
            {
                SyncComboCellSelection(clickedRow, clickedCell.Column, previousActiveRow);
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        ClearPendingMultiSelect();
    }

    public PurchaseImportRecord? GetActiveRowForNavigation() =>
        GetSelectedOrActiveRows().FirstOrDefault();

    private void SyncComboCellSelection(PurchaseImportRecord clickedRow, DataGridColumn column, PurchaseImportRecord? anchorRow)
    {
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var targetInfo = new DataGridCellInfo(clickedRow, column);

        if (shift && anchorRow is not null)
        {
            var startIdx = RecordsGrid.Items.IndexOf(anchorRow);
            var endIdx = RecordsGrid.Items.IndexOf(clickedRow);
            if (startIdx >= 0 && endIdx >= 0)
            {
                var from = Math.Min(startIdx, endIdx);
                var to = Math.Max(startIdx, endIdx);
                RecordsGrid.SelectedItems.Clear();
                RecordsGrid.SelectedCells.Clear();
                for (var i = from; i <= to; i++)
                {
                    if (RecordsGrid.Items[i] is PurchaseImportRecord item)
                        RecordsGrid.SelectedCells.Add(new DataGridCellInfo(item, column));
                }
                RecordsGrid.CurrentCell = targetInfo;
                return;
            }
        }

        if (ctrl)
        {
            if (RecordsGrid.SelectedCells.Contains(targetInfo))
                RecordsGrid.SelectedCells.Remove(targetInfo);
            else
                RecordsGrid.SelectedCells.Add(targetInfo);
            RecordsGrid.CurrentCell = targetInfo;
            return;
        }

        RecordsGrid.SelectedItems.Clear();
        RecordsGrid.SelectedCells.Clear();
        RecordsGrid.SelectedCells.Add(targetInfo);
        RecordsGrid.CurrentCell = targetInfo;
    }

    private void ClearPendingMultiSelect()
    {
        _pendingMultiSelectRows = [];
        _pendingMultiSelectAnchor = null;
    }

    private PurchaseImportRecord[] CaptureSelectorTargetRows(PurchaseImportRecord anchor)
    {
        if (_pendingMultiSelectRows.Length > 1 &&
            _pendingMultiSelectAnchor is not null &&
            (ReferenceEquals(_pendingMultiSelectAnchor, anchor) ||
             (_pendingMultiSelectAnchor.PersistentId > 0 && _pendingMultiSelectAnchor.PersistentId == anchor.PersistentId)))
        {
            var captured = _pendingMultiSelectRows;
            ClearPendingMultiSelect();
            return captured;
        }

        var selected = GetSelectedRows();
        if (selected.Length > 1 &&
            selected.Any(r => ReferenceEquals(r, anchor) || (r.PersistentId > 0 && r.PersistentId == anchor.PersistentId)))
        {
            return selected;
        }

        return [anchor];
    }

    private void DeleteSelectedRows_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanDeletePurchase: true }) return;
        var selected = GetSelectedOrActiveRows();

        if (DataContext is PurchaseImportViewModel viewModel)
            viewModel.DeleteRows(selected);
    }

    private void IncludeTwoBOnlyRows_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true } viewModel) return;
        var selected = RecordsGrid.SelectedItems
            .OfType<PurchaseImportRecord>()
            .Concat(RecordsGrid.SelectedCells.Select(cell => cell.Item).OfType<PurchaseImportRecord>())
            .Where(row => row.ReconciliationStatus.Equals("2B Only", StringComparison.OrdinalIgnoreCase))
            .GroupBy(row => row.PersistentId > 0 ? $"ID:{row.PersistentId}" : $"REF:{RuntimeHelpers.GetHashCode(row)}")
            .Select(group => group.First())
            .ToArray();
        viewModel.IncludeTwoBOnlyRows(selected);
    }

    private void AddTwoBRateLine_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true } viewModel) return;
        var selected = RecordsGrid.SelectedItems
            .OfType<PurchaseImportRecord>()
            .Concat(RecordsGrid.SelectedCells.Select(cell => cell.Item).OfType<PurchaseImportRecord>())
            .FirstOrDefault(row => row.IsTwoBOnlyEvidence);
        viewModel.AddTwoBRateLine(selected);
    }

    private void RecordsGrid_CellEditEnding(
        object sender,
        DataGridCellEditEndingEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true }) return;
        if (e.EditAction != DataGridEditAction.Commit ||
            e.Row.Item is not PurchaseImportRecord row)
            return;

        var header = e.Column.Header?.ToString() ?? string.Empty;
        var recalculateTax = header.Equals("Rate %", StringComparison.OrdinalIgnoreCase) ||
                             header.Equals("Taxable", StringComparison.OrdinalIgnoreCase);
        ScheduleAutomaticSave(row, recalculateTax);
    }

    private void GstTreatment_GotKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, row.GstApplicability);
    }

    private void GstTreatment_DropDownOpened(
        object? sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, row.GstApplicability);
    }

    private void GstTreatment_DropDownClosed(
        object sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                "GST Treatment",
                () => row.GstApplicability,
                ApplyGstTreatmentToTargetRow,
                finalizeIfUnchanged: false);
    }

    private void GstTreatment_LostKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                "GST Treatment",
                () => row.GstApplicability,
                ApplyGstTreatmentToTargetRow,
                finalizeIfUnchanged: true);
    }

    private static bool ApplyGstTreatmentToTargetRow(PurchaseImportRecord target, string value)
    {
        if (target.HideAccountingGstTreatmentSelector) return false;
        var matched = target.AccountingGstTreatmentOptions.FirstOrDefault(opt =>
            opt.Equals(value, StringComparison.OrdinalIgnoreCase));
        if (matched is null) return false;
        if (string.Equals(target.GstApplicability, matched, StringComparison.Ordinal)) return false;
        target.AccountingGstApplicability = matched;
        return true;
    }

    private void TwoBReconciliationTreatment_GotKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, row.ReconciliationGstApplicability);
    }

    private void TwoBReconciliationTreatment_DropDownClosed(
        object sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            CommitTwoBReconciliationTreatment(combo, row, finalizeIfUnchanged: false);
    }

    private void TwoBReconciliationTreatment_LostKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            CommitTwoBReconciliationTreatment(combo, row, finalizeIfUnchanged: true);
    }

    private void CommitTwoBReconciliationTreatment(
        SearchableComboBox combo,
        PurchaseImportRecord row,
        bool finalizeIfUnchanged)
    {
        if (!_selectorEditStates.TryGetValue(combo, out var state) || !state.IsArmed || !ReferenceEquals(state.Row, row))
            return;

        Dispatcher.BeginInvoke(
            () =>
            {
                if (!_selectorEditStates.TryGetValue(combo, out var deferredState) ||
                    !deferredState.IsArmed ||
                    !ReferenceEquals(deferredState.Row, row))
                    return;

                combo.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                // Read the user's committed selector text. For retained 2B evidence the
                // derived reconciliation getter intentionally reflects Destination, so it
                // cannot expose the requested Included state until validation promotes
                // the invoice. The control text is the authoritative user intent here.
                var current = (combo.Text ?? string.Empty).Trim();
                if (string.Equals(deferredState.OriginalValue, current, StringComparison.OrdinalIgnoreCase))
                {
                    if (finalizeIfUnchanged) deferredState.IsArmed = false;
                    return;
                }

                var targets = deferredState.TargetRows.Length > 0 ? deferredState.TargetRows : [row];
                deferredState.IsArmed = false;
                if (DataContext is PurchaseImportViewModel { CanEditPurchase: true } viewModel)
                {
                    if (row.IsTwoBOnlyEvidence)
                    {
                        if (targets.Length > 1 && PurchaseTreatmentPolicy.IsTwoBIncluded(current))
                        {
                            var twoBTargets = targets.Where(r => r.IsTwoBOnlyEvidence).ToArray();
                            if (twoBTargets.Length > 1)
                            {
                                viewModel.IncludeTwoBOnlyRows(twoBTargets);
                                return;
                            }
                        }
                        viewModel.SetTwoBInclusionState(row, current);
                    }
                    else
                    {
                        var modified = new List<PurchaseImportRecord> { row };
                        row.GstApplicability = current;
                        foreach (var extra in targets)
                        {
                            if (ReferenceEquals(extra, row) || extra.IsTwoBOnlyEvidence) continue;
                            if (ApplyGstTreatmentToTargetRow(extra, current))
                                modified.Add(extra);
                        }
                        viewModel.QueueAutomaticSaveBatch(modified);
                    }
                }
            },
            DispatcherPriority.DataBind);
    }

    private void CostLedger_GotKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, row.PurchaseLedger);
    }

    private void CostLedger_DropDownOpened(
        object? sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, row.PurchaseLedger);
    }

    private void CostLedger_DropDownClosed(
        object sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                "Purchase / Cost Ledger",
                () => row.PurchaseLedger,
                (target, value) =>
                {
                    if (string.Equals(target.PurchaseLedger, value, StringComparison.Ordinal)) return false;
                    target.PurchaseLedger = value;
                    return true;
                },
                finalizeIfUnchanged: false);
    }

    private void CostLedger_LostKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                "Purchase / Cost Ledger",
                () => row.PurchaseLedger,
                (target, value) =>
                {
                    if (string.Equals(target.PurchaseLedger, value, StringComparison.Ordinal)) return false;
                    target.PurchaseLedger = value;
                    return true;
                },
                finalizeIfUnchanged: true);
    }

    private void TaxLedger_GotKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, ReadTaxLedgerValue(row, combo.Tag?.ToString()));
    }

    private void TaxLedger_DropDownOpened(
        object? sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
            ArmSelectorEdit(combo, row, ReadTaxLedgerValue(row, combo.Tag?.ToString()));
    }

    private void TaxLedger_DropDownClosed(
        object sender,
        EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
        {
            var tag = combo.Tag?.ToString();
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                ResolveTaxLedgerFieldLabel(tag),
                () => ReadTaxLedgerValue(row, tag),
                (target, value) => WriteTaxLedgerValue(target, tag, value),
                finalizeIfUnchanged: false);
        }
    }

    private void TaxLedger_LostKeyboardFocus(
        object sender,
        System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PurchaseImportRecord row } combo)
        {
            var tag = combo.Tag?.ToString();
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                ResolveTaxLedgerFieldLabel(tag),
                () => ReadTaxLedgerValue(row, tag),
                (target, value) => WriteTaxLedgerValue(target, tag, value),
                finalizeIfUnchanged: true);
        }
    }

    private static string ResolveTaxLedgerFieldLabel(string? taxTag) =>
        taxTag?.ToUpperInvariant() switch
        {
            "IGST" => "IGST Ledger",
            "CGST" => "CGST Ledger",
            "SGST" => "SGST Ledger",
            _ => "Tax Ledger"
        };

    private void ArmSelectorFromControl(
        SearchableComboBox combo,
        PurchaseImportRecord row,
        PurchaseImportRecord[]? explicitTargets = null)
    {
        var tag = combo.Tag?.ToString();
        if (!string.IsNullOrWhiteSpace(tag))
        {
            ArmSelectorEdit(combo, row, ReadTaxLedgerValue(row, tag), explicitTargets);
            return;
        }

        if (string.Equals(combo.Name, "PurchaseLedgerSelector", StringComparison.Ordinal))
        {
            ArmSelectorEdit(combo, row, row.PurchaseLedger, explicitTargets);
            return;
        }

        if (string.Equals(combo.Name, "AccountingGstTreatmentSelector", StringComparison.Ordinal))
            ArmSelectorEdit(combo, row, row.GstApplicability, explicitTargets);
    }

    private static string ReadTaxLedgerValue(PurchaseImportRecord row, string? taxTag) =>
        taxTag?.ToUpperInvariant() switch
        {
            "IGST" => row.IgstLedger,
            "CGST" => row.CgstLedger,
            "SGST" => row.SgstLedger,
            _ => string.Empty
        };

    private static bool WriteTaxLedgerValue(PurchaseImportRecord row, string? taxTag, string value)
    {
        switch (taxTag?.ToUpperInvariant())
        {
            case "IGST":
                if (string.Equals(row.IgstLedger, value, StringComparison.Ordinal)) return false;
                row.IgstLedger = value;
                return true;
            case "CGST":
                if (string.Equals(row.CgstLedger, value, StringComparison.Ordinal)) return false;
                row.CgstLedger = value;
                return true;
            case "SGST":
                if (string.Equals(row.SgstLedger, value, StringComparison.Ordinal)) return false;
                row.SgstLedger = value;
                return true;
            default:
                return false;
        }
    }

    private void ArmSelectorEdit(
        SearchableComboBox combo,
        PurchaseImportRecord row,
        string value,
        PurchaseImportRecord[]? explicitTargets = null)
    {
        _lastActiveRow = row;
        var state = _selectorEditStates.GetValue(combo, _ => new SelectorEditState());
        if (state.IsArmed && ReferenceEquals(state.Row, row))
        {
            if (explicitTargets is { Length: > 1 })
                state.TargetRows = explicitTargets;
            else
            {
                var refreshed = CaptureSelectorTargetRows(row);
                if (refreshed.Length > 1) state.TargetRows = refreshed;
            }
            return;
        }
        state.Row = row;
        state.OriginalValue = (value ?? string.Empty).Trim();
        state.TargetRows = explicitTargets is { Length: > 1 }
            ? explicitTargets
            : CaptureSelectorTargetRows(row);
        state.IsArmed = true;
    }

    private void ScheduleAutomaticSaveIfValueChanged(
        SearchableComboBox combo,
        PurchaseImportRecord row,
        string fieldLabel,
        Func<string> readCurrentValue,
        Func<PurchaseImportRecord, string, bool> applyToTargetRow,
        bool finalizeIfUnchanged)
    {
        if (!_selectorEditStates.TryGetValue(combo, out var state) ||
            !state.IsArmed ||
            !ReferenceEquals(state.Row, row))
            return;

        Dispatcher.BeginInvoke(
            () =>
            {
                if (!_selectorEditStates.TryGetValue(combo, out var deferredState) ||
                    !deferredState.IsArmed ||
                    !ReferenceEquals(deferredState.Row, row))
                    return;

                var current = (readCurrentValue() ?? string.Empty).Trim();
                var targets = deferredState.TargetRows.Length > 1
                    ? deferredState.TargetRows
                    : CaptureSelectorTargetRows(row);

                if (string.Equals(deferredState.OriginalValue, current, StringComparison.Ordinal))
                {
                    if (targets.Length > 1 && current.Length > 0)
                        ShowBulkLedgerApplyPrompt(fieldLabel, current, row, targets, applyToTargetRow);
                    if (finalizeIfUnchanged) deferredState.IsArmed = false;
                    return;
                }

                deferredState.OriginalValue = current;
                if (finalizeIfUnchanged) deferredState.IsArmed = false;

                if (DataContext is PurchaseImportViewModel { CanEditPurchase: true } viewModel)
                {
                    RecordsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                    RecordsGrid.CommitEdit(DataGridEditingUnit.Row, true);
                    viewModel.QueueAutomaticSaveBatch([row]);
                }

                if (targets.Length > 1 && current.Length > 0)
                    ShowBulkLedgerApplyPrompt(fieldLabel, current, row, targets, applyToTargetRow);
                else
                    HideBulkLedgerApplyPrompt();
            },
            DispatcherPriority.DataBind);
    }

    private void ShowBulkLedgerApplyPrompt(
        string fieldLabel,
        string value,
        PurchaseImportRecord editedRow,
        PurchaseImportRecord[] targets,
        Func<PurchaseImportRecord, string, bool> applyToTargetRow)
    {
        if (BulkLedgerApplyBanner is null || BulkLedgerApplyText is null || BulkLedgerApplyButton is null)
            return;

        var remaining = targets.Count(extra =>
            !ReferenceEquals(extra, editedRow) &&
            !string.Equals(ReadFieldValueForBulk(extra, fieldLabel), value, StringComparison.Ordinal));
        if (remaining <= 0)
        {
            HideBulkLedgerApplyPrompt();
            return;
        }

        _pendingBulkApply = new PendingBulkFieldApply(fieldLabel, value, targets, applyToTargetRow);
        BulkLedgerApplyText.Text =
            $"{targets.Length:N0} rows selected · {fieldLabel} set to \"{value}\" — apply to all {targets.Length:N0} selected rows ({remaining:N0} remaining)?";
        BulkLedgerApplyButton.Content = $"Apply to All {targets.Length:N0} Selected";
        BulkLedgerApplyBanner.Visibility = Visibility.Visible;
    }

    private static string ReadFieldValueForBulk(PurchaseImportRecord row, string fieldLabel) =>
        fieldLabel switch
        {
            "Purchase / Cost Ledger" => (row.PurchaseLedger ?? string.Empty).Trim(),
            "IGST Ledger" => (row.IgstLedger ?? string.Empty).Trim(),
            "CGST Ledger" => (row.CgstLedger ?? string.Empty).Trim(),
            "SGST Ledger" => (row.SgstLedger ?? string.Empty).Trim(),
            "GST Treatment" => (row.GstApplicability ?? string.Empty).Trim(),
            _ => string.Empty
        };

    private void HideBulkLedgerApplyPrompt()
    {
        _pendingBulkApply = null;
        if (BulkLedgerApplyBanner is not null)
            BulkLedgerApplyBanner.Visibility = Visibility.Collapsed;
    }

    private void ApplyBulkLedger_Click(object sender, RoutedEventArgs e)
    {
        var pending = _pendingBulkApply;
        HideBulkLedgerApplyPrompt();
        if (pending is null || DataContext is not PurchaseImportViewModel { CanEditPurchase: true } viewModel)
            return;

        var modified = new List<PurchaseImportRecord>();
        foreach (var target in pending.Targets)
        {
            if (pending.ApplyToTargetRow(target, pending.Value))
                modified.Add(target);
        }

        if (modified.Count > 0)
        {
            RecordsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            RecordsGrid.CommitEdit(DataGridEditingUnit.Row, true);
            viewModel.QueueAutomaticSaveBatch(modified, immediate: true);
        }
    }

    private void DismissBulkLedger_Click(object sender, RoutedEventArgs e) =>
        HideBulkLedgerApplyPrompt();

    private sealed record PendingBulkFieldApply(
        string FieldLabel,
        string Value,
        PurchaseImportRecord[] Targets,
        Func<PurchaseImportRecord, string, bool> ApplyToTargetRow);

    private sealed class SelectorEditState
    {
        public PurchaseImportRecord? Row { get; set; }
        public string OriginalValue { get; set; } = string.Empty;
        public PurchaseImportRecord[] TargetRows { get; set; } = [];
        public bool IsArmed { get; set; }
    }

    private void ScheduleAutomaticSave(PurchaseImportRecord row, bool recalculateTwoBRate = false)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true }) return;
        Dispatcher.BeginInvoke(
            () =>
            {
                RecordsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                RecordsGrid.CommitEdit(DataGridEditingUnit.Row, true);

                if (DataContext is PurchaseImportViewModel viewModel)
                {
                    if (recalculateTwoBRate)
                        viewModel.RecalculateTwoBRateLine(row);
                    viewModel.QueueAutomaticSave(row);
                }
            },
            DispatcherPriority.Background);
    }

    private void RecordsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true }) return;
        if (sender is not DataGrid grid || !IsSelectorColumn(grid.CurrentColumn)) return;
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

    private void RecordsGrid_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (DataContext is not PurchaseImportViewModel { CanEditPurchase: true }) return;
        if (sender is not DataGrid grid || string.IsNullOrEmpty(e.Text) ||
            !IsSelectorColumn(grid.CurrentColumn)) return;
        if (Keyboard.FocusedElement is DependencyObject focused &&
            FindVisualParent<SearchableComboBox>(focused) is not null) return;
        var selector = GetCurrentSelector(grid);
        if (selector is null)
            grid.Dispatcher.BeginInvoke(() => GetCurrentSelector(grid)?.BeginTyping(e.Text), DispatcherPriority.Input);
        else
            selector.BeginTyping(e.Text);
        e.Handled = true;
    }

    private static bool IsSelectorColumn(DataGridColumn? column)
    {
        var header = column?.Header?.ToString() ?? string.Empty;
        return header.Equals("GST Treatment", StringComparison.OrdinalIgnoreCase) ||
               header.Equals("Purchase / Cost Ledger", StringComparison.OrdinalIgnoreCase) ||
               header.Equals("IGST Ledger", StringComparison.OrdinalIgnoreCase) ||
               header.Equals("CGST Ledger", StringComparison.OrdinalIgnoreCase) ||
               header.Equals("SGST Ledger", StringComparison.OrdinalIgnoreCase);
    }

    private static SearchableComboBox? GetCurrentSelector(DataGrid grid)
    {
        if (grid.CurrentItem is null || grid.CurrentColumn is null) return null;
        grid.ScrollIntoView(grid.CurrentItem, grid.CurrentColumn);
        grid.UpdateLayout();
        var content = grid.CurrentColumn.GetCellContent(grid.CurrentItem);
        if (content is SearchableComboBox direct && direct.IsVisible) return direct;
        return FindVisibleVisualChild<SearchableComboBox>(content);
    }

    private static T? FindVisibleVisualChild<T>(DependencyObject? source) where T : FrameworkElement
    {
        if (source is null) return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
        {
            var child = VisualTreeHelper.GetChild(source, i);
            if (child is T match && match.IsVisible) return match;
            var nested = FindVisibleVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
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
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

}
