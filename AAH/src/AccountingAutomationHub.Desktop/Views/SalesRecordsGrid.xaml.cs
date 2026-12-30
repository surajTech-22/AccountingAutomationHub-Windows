using System.Collections;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.Behaviors;
using AccountingAutomationHub.Desktop.Controls;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Domain.Gst;

namespace AccountingAutomationHub.Desktop.Views;

public partial class SalesRecordsGrid : UserControl
{
    private static readonly IReadOnlyDictionary<string, PropertyInfo> SalesProperties =
        typeof(SalesImportRecord)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .ToDictionary(p => p.Name, StringComparer.Ordinal);

    private INotifyCollectionChanged? _observableSource;
    private readonly List<(ColumnDescriptor Descriptor, DataGridColumn Column)> _builtColumns = [];
    private readonly ConditionalWeakTable<SearchableComboBox, SelectorEditState> _selectorEditStates = new();
    private SalesImportRecord[] _pendingMultiSelectRows = [];
    private SalesImportRecord? _pendingMultiSelectAnchor;
    private SalesImportRecord? _lastActiveRow;
    private PendingSalesBulkFieldApply? _pendingBulkApply;
    private decimal[] _lastRateOptions = [];
    private DispatcherOperation? _pendingRebuild;

    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(IEnumerable),
            typeof(SalesRecordsGrid),
            new PropertyMetadata(null, OnItemsSourceChanged));

    public SalesRecordsGrid()
    {
        InitializeComponent();
        SearchFilterBar.Attach("GstDate", RecordsGrid);
        Loaded += (_, _) => RebuildColumns();
    }

    private void SelectAllRows_Click(object sender, RoutedEventArgs e) =>
        DataGridCellSelectionBehavior.SelectAllRows(RecordsGrid);

    private void ClearSelection_Click(object sender, RoutedEventArgs e) =>
        DataGridCellSelectionBehavior.ClearRowSelection(RecordsGrid);

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (SalesRecordsGrid)d;
        if (control._observableSource is not null)
            control._observableSource.CollectionChanged -= control.OnCollectionChanged;
        control._observableSource = e.NewValue as INotifyCollectionChanged;
        if (control._observableSource is not null)
            control._observableSource.CollectionChanged += control.OnCollectionChanged;
        control.RebuildColumns();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_pendingRebuild is { Status: DispatcherOperationStatus.Pending }) return;
        _pendingRebuild = Dispatcher.BeginInvoke(new Action(() =>
        {
            _pendingRebuild = null;
            RebuildColumns();
        }), DispatcherPriority.Background);
    }

    private void RebuildColumns()
    {
        if (RecordsGrid is null) return;
        var rows = ItemsSource?.Cast<object>().OfType<SalesImportRecord>().ToArray() ?? [];

        var rateOptions = GstRateCatalog.AllowedRates
            .Concat(rows.Select(row => decimal.Round(row.Rate, 4, MidpointRounding.AwayFromZero)))
            .Distinct()
            .OrderBy(rate => rate)
            .ToArray();

        if (_builtColumns.Count == 0)
        {
            RecordsGrid.Columns.Clear();
            foreach (var descriptor in ColumnDescriptors)
            {
                var column = CreateColumn(descriptor, rateOptions);
                _builtColumns.Add((descriptor, column));
                RecordsGrid.Columns.Add(column);
            }
            _lastRateOptions = rateOptions;
        }
        else if (!rateOptions.SequenceEqual(_lastRateOptions))
        {
            foreach (var (descriptor, column) in _builtColumns)
            {
                if (descriptor.Kind == ColumnKind.GstRate && column is DataGridComboBoxColumn comboCol)
                    comboCol.ItemsSource = rateOptions;
            }
            _lastRateOptions = rateOptions;
        }

        var visibilityChanged = false;
        foreach (var (descriptor, column) in _builtColumns)
        {
            var visible = descriptor.Core || rows.Any(row => HasValue(row, descriptor.PropertyName));
            var targetVisibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (column.Visibility != targetVisibility)
            {
                column.Visibility = targetVisibility;
                visibilityChanged = true;
            }
        }
        DataGridColumnFilterBehavior.ReapplySavedColumnLayout(RecordsGrid);
        SearchFilterBar.RefreshFields();
        if (!string.IsNullOrWhiteSpace(SearchFilterBar.SearchText))
            SearchFilterBar.ReapplySearch();
        if (visibilityChanged)
            DataGridColumnFilterBehavior.RefreshTotals(RecordsGrid);
    }

    public SalesImportRecord? GetActiveRowForNavigation()
    {
        var selected = GetSelectedRows();
        if (selected.Length > 0) return selected[0];
        if (RecordsGrid?.CurrentItem is SalesImportRecord current) return current;
        if (_lastActiveRow is not null && RecordsGrid?.Items.Contains(_lastActiveRow) == true)
            return _lastActiveRow;
        return null;
    }

    private DataGridColumn CreateColumn(ColumnDescriptor descriptor, IReadOnlyList<decimal> rateOptions)
    {
        if (descriptor.Kind == ColumnKind.LedgerSelector && !string.IsNullOrWhiteSpace(descriptor.TemplateKey))
        {
            return new DataGridTemplateColumn
            {
                Header = descriptor.Header,
                SortMemberPath = descriptor.PropertyName,
                Width = descriptor.Width,
                IsReadOnly = true,
                CellTemplate = TryFindResource(descriptor.TemplateKey) as DataTemplate
            };
        }

        if (descriptor.Kind == ColumnKind.GstRate)
        {
            return new DataGridComboBoxColumn
            {
                Header = descriptor.Header,
                Width = descriptor.Width,
                ItemsSource = rateOptions,
                SelectedItemBinding = new Binding(descriptor.PropertyName)
                {
                    Mode = descriptor.ReadOnly ? BindingMode.OneWay : BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                },
                IsReadOnly = descriptor.ReadOnly
            };
        }

        if (descriptor.Kind == ColumnKind.Boolean)
        {
            return new DataGridCheckBoxColumn
            {
                Header = descriptor.Header,
                Width = descriptor.Width,
                Binding = new Binding(descriptor.PropertyName)
                {
                    Mode = descriptor.ReadOnly ? BindingMode.OneWay : BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                },
                IsReadOnly = descriptor.ReadOnly
            };
        }

        if (descriptor.Kind == ColumnKind.Date && !descriptor.ReadOnly)
        {
            var displayFactory = new FrameworkElementFactory(typeof(TextBlock));
            displayFactory.SetBinding(TextBlock.TextProperty, new Binding(descriptor.PropertyName) { StringFormat = "dd-MM-yyyy" });
            displayFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            displayFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0));

            var editFactory = new FrameworkElementFactory(typeof(DatePicker));
            editFactory.SetBinding(DatePicker.SelectedDateProperty, new Binding(descriptor.PropertyName)
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            editFactory.SetValue(DatePicker.SelectedDateFormatProperty, DatePickerFormat.Short);

            return new DataGridTemplateColumn
            {
                Header = descriptor.Header,
                SortMemberPath = descriptor.PropertyName,
                Width = descriptor.Width,
                CellTemplate = new DataTemplate { VisualTree = displayFactory },
                CellEditingTemplate = new DataTemplate { VisualTree = editFactory }
            };
        }

        var binding = new Binding(descriptor.PropertyName)
        {
            Mode = descriptor.ReadOnly ? BindingMode.OneWay : BindingMode.TwoWay,
            UpdateSourceTrigger = descriptor.ReadOnly ? UpdateSourceTrigger.Default : UpdateSourceTrigger.LostFocus
        };
        if (descriptor.Kind == ColumnKind.Date)
            binding.StringFormat = "dd-MM-yyyy";
        else if (descriptor.Kind == ColumnKind.Decimal)
            binding.StringFormat = descriptor.Format ?? "N2";

        return new DataGridTextColumn
        {
            Header = descriptor.Header,
            Width = descriptor.Width,
            Binding = binding,
            IsReadOnly = descriptor.ReadOnly
        };
    }

    private static bool HasValue(SalesImportRecord row, string propertyName)
    {
        if (!SalesProperties.TryGetValue(propertyName, out var property)) return false;
        var value = property.GetValue(row);
        return value switch
        {
            null => false,
            string text => !string.IsNullOrWhiteSpace(text),
            decimal number => Math.Abs(number) > 0.000001m,
            int number => number != 0,
            long number => number != 0,
            bool flag => flag,
            DateTime date => date != default,
            _ => true
        };
    }


    private void RecordsGrid_CellEditEnding(
        object sender,
        DataGridCellEditEndingEventArgs e)
    {
        if (DataContext is not SalesImportViewModel { CanEditSales: true }) return;
        if (e.EditAction != DataGridEditAction.Commit ||
            e.Row.Item is not SalesImportRecord row)
            return;

        Dispatcher.BeginInvoke(
            () =>
            {
                RecordsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                RecordsGrid.CommitEdit(DataGridEditingUnit.Row, true);

                if (DataContext is SalesImportViewModel viewModel)
                    viewModel.QueueAutomaticSave(row);
            },
            DispatcherPriority.Background);
    }

    private SalesImportRecord[] GetSelectedRows() =>
        RecordsGrid.SelectedItems
            .OfType<SalesImportRecord>()
            .Concat(RecordsGrid.SelectedCells.Select(cell => cell.Item).OfType<SalesImportRecord>())
            .GroupBy(row => row.PersistentId > 0 ? $"ID:{row.PersistentId}" : $"REF:{RuntimeHelpers.GetHashCode(row)}")
            .Select(group => group.First())
            .ToArray();

    private void DeleteSelectedRows_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SalesImportViewModel viewModel) return;
        RecordsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RecordsGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var selected = GetSelectedRows();
        if (selected.Length == 0 && RecordsGrid.CurrentItem is SalesImportRecord current)
            selected = [current];
        viewModel.DeleteRows(selected);
    }

    private void RecordsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not SalesImportViewModel { CanEditSales: true }) return;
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
        if (DataContext is not SalesImportViewModel { CanEditSales: true }) return;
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
        return header.Equals("Sales Ledger", StringComparison.OrdinalIgnoreCase) ||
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

    private void RecordsGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            ClearPendingMultiSelect();
            return;
        }

        var combo = FindVisualParent<SearchableComboBox>(source);
        var clickedCell = FindVisualParent<DataGridCell>(source);
        SalesImportRecord? clickedRow = combo?.DataContext as SalesImportRecord
            ?? clickedCell?.DataContext as SalesImportRecord
            ?? FindVisualParent<DataGridRow>(source)?.Item as SalesImportRecord;
        var previousActiveRow = _lastActiveRow;
        if (clickedRow is not null)
            _lastActiveRow = clickedRow;

        var isSelectorHit = combo is not null ||
            (clickedCell is not null && (clickedCell.Column?.Header?.ToString()?.EndsWith("Ledger", StringComparison.OrdinalIgnoreCase) ?? false));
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
                    ArmSelectorEdit(combo, clickedRow, ReadLedgerSelectorValue(clickedRow, combo.Tag?.ToString()), selected);
                return;
            }

            if (combo is not null &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                ArmSelectorEdit(combo, clickedRow, ReadLedgerSelectorValue(clickedRow, combo.Tag?.ToString()));
            }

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

    private void SyncComboCellSelection(SalesImportRecord clickedRow, DataGridColumn column, SalesImportRecord? anchorRow)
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
                    if (RecordsGrid.Items[i] is SalesImportRecord item)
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

    private SalesImportRecord[] CaptureSelectorTargetRows(SalesImportRecord anchor)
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

    private static T? FindVisualParent<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private void LedgerSelector_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: SalesImportRecord row } combo)
            ArmSelectorEdit(combo, row, ReadLedgerSelectorValue(row, combo.Tag?.ToString()));
    }

    private void LedgerSelector_DropDownOpened(object? sender, EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: SalesImportRecord row } combo)
            ArmSelectorEdit(combo, row, ReadLedgerSelectorValue(row, combo.Tag?.ToString()));
    }

    private void LedgerSelector_DropDownClosed(object sender, EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: SalesImportRecord row } combo)
        {
            var tag = combo.Tag?.ToString();
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                ResolveLedgerFieldLabel(tag),
                () => ReadLedgerSelectorValue(row, tag),
                (target, value) => WriteLedgerSelectorValue(target, tag, value),
                finalizeIfUnchanged: false);
        }
    }

    private void LedgerSelector_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: SalesImportRecord row } combo)
        {
            var tag = combo.Tag?.ToString();
            ScheduleAutomaticSaveIfValueChanged(
                combo,
                row,
                ResolveLedgerFieldLabel(tag),
                () => ReadLedgerSelectorValue(row, tag),
                (target, value) => WriteLedgerSelectorValue(target, tag, value),
                finalizeIfUnchanged: true);
        }
    }

    private static string ResolveLedgerFieldLabel(string? tag) =>
        tag?.ToUpperInvariant() switch
        {
            "IGST" => "IGST Ledger",
            "CGST" => "CGST Ledger",
            "SGST" => "SGST Ledger",
            _ => "Sales Ledger"
        };

    private static string ReadLedgerSelectorValue(SalesImportRecord row, string? tag) =>
        tag?.ToUpperInvariant() switch
        {
            "IGST" => row.IgstLedger,
            "CGST" => row.CgstLedger,
            "SGST" => row.SgstLedger,
            _ => row.SalesLedger
        };

    private static bool WriteLedgerSelectorValue(SalesImportRecord row, string? tag, string value)
    {
        switch (tag?.ToUpperInvariant())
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
                if (string.Equals(row.SalesLedger, value, StringComparison.Ordinal)) return false;
                row.SalesLedger = value;
                return true;
        }
    }

    private void ArmSelectorEdit(
        SearchableComboBox combo,
        SalesImportRecord row,
        string value,
        SalesImportRecord[]? explicitTargets = null)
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
        SalesImportRecord row,
        string fieldLabel,
        Func<string> readCurrentValue,
        Func<SalesImportRecord, string, bool> applyToTargetRow,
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

                if (DataContext is SalesImportViewModel { CanEditSales: true } viewModel)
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
        SalesImportRecord editedRow,
        SalesImportRecord[] targets,
        Func<SalesImportRecord, string, bool> applyToTargetRow)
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

        _pendingBulkApply = new PendingSalesBulkFieldApply(fieldLabel, value, targets, applyToTargetRow);
        BulkLedgerApplyText.Text =
            $"{targets.Length:N0} rows selected · {fieldLabel} set to \"{value}\" — apply to all {targets.Length:N0} selected rows ({remaining:N0} remaining)?";
        BulkLedgerApplyButton.Content = $"Apply to All {targets.Length:N0} Selected";
        BulkLedgerApplyBanner.Visibility = Visibility.Visible;
    }

    private static string ReadFieldValueForBulk(SalesImportRecord row, string fieldLabel) =>
        fieldLabel switch
        {
            "IGST Ledger" => (row.IgstLedger ?? string.Empty).Trim(),
            "CGST Ledger" => (row.CgstLedger ?? string.Empty).Trim(),
            "SGST Ledger" => (row.SgstLedger ?? string.Empty).Trim(),
            _ => (row.SalesLedger ?? string.Empty).Trim()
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
        if (pending is null || DataContext is not SalesImportViewModel { CanEditSales: true } viewModel)
            return;

        var modified = new List<SalesImportRecord>();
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

    private sealed record PendingSalesBulkFieldApply(
        string FieldLabel,
        string Value,
        SalesImportRecord[] Targets,
        Func<SalesImportRecord, string, bool> ApplyToTargetRow);

    private sealed class SelectorEditState
    {
        public SalesImportRecord? Row { get; set; }
        public string OriginalValue { get; set; } = string.Empty;
        public SalesImportRecord[] TargetRows { get; set; } = [];
        public bool IsArmed { get; set; }
    }

    private enum ColumnKind { Text, Decimal, Date, Boolean, GstRate, LedgerSelector }
    private sealed record ColumnDescriptor(string Header, string PropertyName, double Width, bool Core = false, bool ReadOnly = false, ColumnKind Kind = ColumnKind.Text, string? Format = null, string? TemplateKey = null);

    private static readonly IReadOnlyList<ColumnDescriptor> ColumnDescriptors =
    [
        new("Destination", nameof(SalesImportRecord.Destination), 105, true, true),
        new("Client GSTIN", nameof(SalesImportRecord.ClientGstin), 145, true, true),
        new("GSTIN", nameof(SalesImportRecord.CustomerGstin), 145, true),
        new("Customer", nameof(SalesImportRecord.CustomerName), 220, true),
        new("Document Type", nameof(SalesImportRecord.DocumentType), 120, true),
        new("Document No.", nameof(SalesImportRecord.DocumentNumber), 150, true),
        new("Document Date", nameof(SalesImportRecord.DocumentDate), 112, true, false, ColumnKind.Date),
        new("GST Date", nameof(SalesImportRecord.GstDate), 108, false, false, ColumnKind.Date),
        new("Document Value", nameof(SalesImportRecord.DocumentValue), 110, true, false, ColumnKind.Decimal),
        new("Rate %", nameof(SalesImportRecord.Rate), 82, true, false, ColumnKind.GstRate, "0.##"),
        new("Mixed GST", nameof(SalesImportRecord.IsEffectiveMixedGstRate), 86, false, true, ColumnKind.Boolean),
        new("Rate Source", nameof(SalesImportRecord.GstRateEvidence), 240, false, true),
        new("Taxable", nameof(SalesImportRecord.TaxableValue), 105, true, false, ColumnKind.Decimal),
        new("IGST", nameof(SalesImportRecord.Igst), 86, false, false, ColumnKind.Decimal),
        new("CGST", nameof(SalesImportRecord.Cgst), 86, false, false, ColumnKind.Decimal),
        new("SGST", nameof(SalesImportRecord.Sgst), 86, false, false, ColumnKind.Decimal),
        new("Cess", nameof(SalesImportRecord.Cess), 82, false, false, ColumnKind.Decimal),
        new("Post-Tax Disc", nameof(SalesImportRecord.PostTaxDiscount), 100, false, false, ColumnKind.Decimal),
        new("Round Off", nameof(SalesImportRecord.RoundOff), 88, false, false, ColumnKind.Decimal),
        new("Sales Ledger", nameof(SalesImportRecord.SalesLedger), 205, true, false, ColumnKind.LedgerSelector, null, "SalesLedgerCellTemplate"),
        new("IGST Ledger", nameof(SalesImportRecord.IgstLedger), 200, false, false, ColumnKind.LedgerSelector, null, "SalesIgstLedgerCellTemplate"),
        new("CGST Ledger", nameof(SalesImportRecord.CgstLedger), 200, false, false, ColumnKind.LedgerSelector, null, "SalesCgstLedgerCellTemplate"),
        new("SGST Ledger", nameof(SalesImportRecord.SgstLedger), 200, false, false, ColumnKind.LedgerSelector, null, "SalesSgstLedgerCellTemplate"),

        new("Item Name", nameof(SalesImportRecord.ItemName), 190),
        new("HSN Code", nameof(SalesImportRecord.HsnCode), 100),
        new("Actual Quantity", nameof(SalesImportRecord.ActualQuantity), 110, false, false, ColumnKind.Decimal, "0.####"),
        new("Unit", nameof(SalesImportRecord.Unit), 80),
        new("Item Rate", nameof(SalesImportRecord.ItemRate), 100, false, false, ColumnKind.Decimal, "0.####"),
        new("Billed Quantity", nameof(SalesImportRecord.BilledQuantity), 110, false, false, ColumnKind.Decimal, "0.####"),
        new("Item Amount", nameof(SalesImportRecord.ItemAmount), 110, false, false, ColumnKind.Decimal),
        new("Item Sales Ledger", nameof(SalesImportRecord.ItemSalesLedger), 165),
        new("Accounting Amount", nameof(SalesImportRecord.AccountingAmount), 125, false, false, ColumnKind.Decimal),
        new("Godown", nameof(SalesImportRecord.Godown), 110),
        new("Batch Name", nameof(SalesImportRecord.BatchName), 120),
        new("Batch Actual Qty", nameof(SalesImportRecord.BatchActualQuantity), 115, false, false, ColumnKind.Decimal, "0.####"),
        new("Batch Billed Qty", nameof(SalesImportRecord.BatchBilledQuantity), 115, false, false, ColumnKind.Decimal, "0.####"),
        new("Batch Amount", nameof(SalesImportRecord.BatchAmount), 105, false, false, ColumnKind.Decimal),
        new("Discount %", nameof(SalesImportRecord.DiscountPercent), 90, false, false, ColumnKind.Decimal, "0.####"),
        new("Discount Amount", nameof(SalesImportRecord.DiscountAmount), 110, false, false, ColumnKind.Decimal),
        new("Order No", nameof(SalesImportRecord.OrderNumber), 110),
        new("Tracking No", nameof(SalesImportRecord.TrackingNumber), 115),
        new("Manufacturing Date", nameof(SalesImportRecord.ManufacturingDate), 125, false, false, ColumnKind.Date),
        new("Expiry Date", nameof(SalesImportRecord.ExpiryDate), 112, false, false, ColumnKind.Date),
        new("Item Description", nameof(SalesImportRecord.ItemDescription), 190),
        new("Part No / SKU", nameof(SalesImportRecord.PartNumberSku), 120),
        new("MRP", nameof(SalesImportRecord.Mrp), 90, false, false, ColumnKind.Decimal),
        new("Serial / Lot No", nameof(SalesImportRecord.SerialLotNumber), 120),
        new("Cost Centre", nameof(SalesImportRecord.CostCentre), 120),
        new("Price Level", nameof(SalesImportRecord.PriceLevel), 100),
        new("Alternate Quantity", nameof(SalesImportRecord.AlternateQuantity), 120, false, false, ColumnKind.Decimal, "0.####"),
        new("Alternate Unit", nameof(SalesImportRecord.AlternateUnit), 100),
        new("Cess Rate %", nameof(SalesImportRecord.CessRate), 90, false, false, ColumnKind.Decimal, "0.####"),
        new("Free Quantity", nameof(SalesImportRecord.FreeQuantity), 100, false, false, ColumnKind.Decimal, "0.####"),
        new("Delivery Note No", nameof(SalesImportRecord.DeliveryNoteNumber), 125),
        new("Buyer Order No", nameof(SalesImportRecord.BuyerOrderNumber), 125),
        new("Buyer Order Date", nameof(SalesImportRecord.BuyerOrderDate), 120, false, false, ColumnKind.Date),
        new("Place of Supply", nameof(SalesImportRecord.PlaceOfSupply), 130, true),
        new("Narration", nameof(SalesImportRecord.Narration), 220),
        new("Import Source", nameof(SalesImportRecord.ImportSource), 120),

        new("Party Mailing Name", nameof(SalesImportRecord.PartyMailingName), 170),
        new("Party State", nameof(SalesImportRecord.PartyState), 115),
        new("Party Country", nameof(SalesImportRecord.PartyCountry), 115),
        new("Party Pincode", nameof(SalesImportRecord.PartyPincode), 100),
        new("Party Address 1", nameof(SalesImportRecord.PartyAddressLine1), 180),
        new("Party Address 2", nameof(SalesImportRecord.PartyAddressLine2), 180),
        new("Party Address 3", nameof(SalesImportRecord.PartyAddressLine3), 180),
        new("Buyer Name", nameof(SalesImportRecord.BuyerName), 160),
        new("Buyer Address 1", nameof(SalesImportRecord.BuyerAddressLine1), 180),
        new("Buyer Address 2", nameof(SalesImportRecord.BuyerAddressLine2), 180),
        new("Buyer Address 3", nameof(SalesImportRecord.BuyerAddressLine3), 180),
        new("Consignee Name", nameof(SalesImportRecord.ConsigneeName), 160),
        new("Consignee GSTIN", nameof(SalesImportRecord.ConsigneeGstin), 145),
        new("Consignee State", nameof(SalesImportRecord.ConsigneeState), 120),
        new("Consignee Country", nameof(SalesImportRecord.ConsigneeCountry), 120),
        new("Consignee Pincode", nameof(SalesImportRecord.ConsigneePincode), 115),
        new("Consignee Address 1", nameof(SalesImportRecord.ConsigneeAddressLine1), 180),
        new("Consignee Address 2", nameof(SalesImportRecord.ConsigneeAddressLine2), 180),
        new("Consignee Address 3", nameof(SalesImportRecord.ConsigneeAddressLine3), 180),
        new("Payment Due Days", nameof(SalesImportRecord.PaymentDueDays), 105, false, false, ColumnKind.Decimal, "0"),
        new("Delivery Note Date", nameof(SalesImportRecord.DeliveryNoteDate), 120, false, false, ColumnKind.Date),
        new("Delivery Note No 2", nameof(SalesImportRecord.DeliveryNoteNumber2), 130),
        new("Delivery Note Date 2", nameof(SalesImportRecord.DeliveryNoteDate2), 125, false, false, ColumnKind.Date),
        new("Buyer Order Reference", nameof(SalesImportRecord.BuyerOrderReference), 145),
        new("Buyer Order Terms", nameof(SalesImportRecord.BuyerOrderTerms), 145),
        new("Dispatch Document No", nameof(SalesImportRecord.DispatchDocumentNumber), 145),
        new("Dispatch Through", nameof(SalesImportRecord.DispatchThrough), 120),
        new("Final Destination", nameof(SalesImportRecord.FinalDestination), 135),
        new("Destination Country", nameof(SalesImportRecord.DestinationCountry), 125),
        new("Vehicle / Vessel No", nameof(SalesImportRecord.VehicleVesselNumber), 130),
        new("LR / Bill of Lading No", nameof(SalesImportRecord.LrBillOfLadingNumber), 150),
        new("LR / Bill of Lading Date", nameof(SalesImportRecord.LrBillOfLadingDate), 145, false, false, ColumnKind.Date),
        new("Place of Receipt", nameof(SalesImportRecord.PlaceOfReceipt), 125),
        new("Port of Loading", nameof(SalesImportRecord.PortOfLoading), 120),
        new("Port of Discharge", nameof(SalesImportRecord.PortOfDischarge), 125),
        new("Shipping Bill No", nameof(SalesImportRecord.ShippingBillNumber), 125),
        new("Shipping Bill Date", nameof(SalesImportRecord.ShippingBillDate), 125, false, false, ColumnKind.Date),
        new("Port Code", nameof(SalesImportRecord.PortCode), 100),
        new("Check Post", nameof(SalesImportRecord.CheckPost), 100),

        new("Company GST Registration", nameof(SalesImportRecord.CompanyGstRegistration), 165),
        new("Company GST Registration Type", nameof(SalesImportRecord.CompanyGstRegistrationType), 180),
        new("Company GST State", nameof(SalesImportRecord.CompanyGstState), 135),
        new("Tax Unit Name", nameof(SalesImportRecord.TaxUnitName), 110),
        new("Invoice Date Time", nameof(SalesImportRecord.InvoiceDateTime), 135, false, false, ColumnKind.Date),
        new("IRN", nameof(SalesImportRecord.Irn), 250),
        new("IRN Ack No", nameof(SalesImportRecord.IrnAcknowledgementNumber), 150),
        new("IRN Ack Date", nameof(SalesImportRecord.IrnAcknowledgementDate), 120, false, false, ColumnKind.Date),
        new("Bill To Place", nameof(SalesImportRecord.BillToPlace), 115),
        new("Ship To Place", nameof(SalesImportRecord.ShipToPlace), 115),
        new("Dispatch From Name", nameof(SalesImportRecord.DispatchFromName), 150),
        new("Dispatch From Address 1", nameof(SalesImportRecord.DispatchFromAddressLine1), 180),
        new("Dispatch From Address 2", nameof(SalesImportRecord.DispatchFromAddressLine2), 180),
        new("Dispatch From Address 3", nameof(SalesImportRecord.DispatchFromAddressLine3), 180),
        new("Dispatch From State", nameof(SalesImportRecord.DispatchFromState), 130),
        new("Dispatch From Pincode", nameof(SalesImportRecord.DispatchFromPincode), 130),
        new("Dispatch From Place", nameof(SalesImportRecord.DispatchFromPlace), 130),
        new("E-Way Bill Number", nameof(SalesImportRecord.EWayBillNumber), 140),
        new("E-Way Bill Date", nameof(SalesImportRecord.EWayBillDate), 120, false, false, ColumnKind.Date),
        new("Transporter ID", nameof(SalesImportRecord.TransporterId), 120),
        new("Transporter Name", nameof(SalesImportRecord.TransporterName), 150),
        new("Transport Mode", nameof(SalesImportRecord.TransportMode), 110),
        new("Transport Document No", nameof(SalesImportRecord.TransportDocumentNumber), 145),
        new("Transport Document Date", nameof(SalesImportRecord.TransportDocumentDate), 145, false, false, ColumnKind.Date),
        new("E-Way Vehicle Number", nameof(SalesImportRecord.EWayVehicleNumber), 145),
        new("Vehicle Type", nameof(SalesImportRecord.VehicleType), 105),
        new("Type of Goods Gold", nameof(SalesImportRecord.TypeOfGoodsGold), 125),
        new("Exclude From E-Way Bill", nameof(SalesImportRecord.ExcludeFromEWayBill), 130, false, false, ColumnKind.Boolean),

        new("Section", nameof(SalesImportRecord.SourceSection), 95),
        new("Amendment", nameof(SalesImportRecord.IsAmendment), 85, false, false, ColumnKind.Boolean),
        new("Original Document", nameof(SalesImportRecord.OriginalDocumentNumber), 145),
        new("Return Period", nameof(SalesImportRecord.ReturnPeriod), 100),
        new("Source File", nameof(SalesImportRecord.SourceFile), 210, true, true)
    ];
}
