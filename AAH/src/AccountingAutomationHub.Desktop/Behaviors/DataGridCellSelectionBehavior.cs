using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace AccountingAutomationHub.Desktop.Behaviors;

/// <summary>
/// Application-wide DataGrid cell-and-row selection bridge for SelectionUnit="CellOrRowHeader".
/// Keeps cell clicks focused on single/multi cells (with clean single-cell Ctrl+C copy),
/// keeps row-header clicks and Shift+Space on full-row selection with Up/Down row navigation,
/// and migrates existing Selector.SelectedItem bindings to DataGrid.CurrentItem so ViewModel
/// active-row tracking never forces full-row highlight on cell clicks.
/// </summary>
public static class DataGridCellSelectionBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(DataGridCellSelectionBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty BoundActiveItemProperty = DependencyProperty.RegisterAttached(
        "BoundActiveItem",
        typeof(object),
        typeof(DataGridCellSelectionBehavior),
        new FrameworkPropertyMetadata(
            null,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnBoundActiveItemChanged));

    private static readonly ConditionalWeakTable<DataGrid, SelectionState> States = new();

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetBoundActiveItem(DependencyObject element, object? value) => element.SetValue(BoundActiveItemProperty, value);
    public static object? GetBoundActiveItem(DependencyObject element) => element.GetValue(BoundActiveItemProperty);

    private static bool IsValidItem(object? item) =>
        item is not null &&
        !ReferenceEquals(item, CollectionView.NewItemPlaceholder) &&
        !ReferenceEquals(item, DependencyProperty.UnsetValue);

    public static bool IsRowSelectionActive(DataGrid? grid) =>
        grid is not null && grid.SelectedItems.Count > 0;

    public static int SelectAllRows(DataGrid? grid)
    {
        if (grid is null || grid.SelectionMode == DataGridSelectionMode.Single) return 0;
        if (grid.Items.Count == 0) return 0;

        var prevUnit = grid.SelectionUnit;
        try
        {
            grid.SelectedCells.Clear();
            grid.SelectedItems.Clear();
            var count = 0;
            foreach (var item in grid.Items)
            {
                if (!IsValidItem(item)) continue;
                grid.SelectedItems.Add(item);
                count++;
            }
            if (count > 0 && grid.SelectedItems.Count > 0)
            {
                var first = grid.SelectedItems[0];
                if (IsValidItem(first) && !Equals(grid.CurrentItem, first))
                    grid.SetCurrentValue(DataGrid.CurrentItemProperty, first);
            }
            return count;
        }
        catch
        {
            try
            {
                grid.SelectAll();
                return grid.SelectedItems.Count;
            }
            catch
            {
                return 0;
            }
        }
        finally
        {
            if (grid.SelectionUnit != prevUnit)
                grid.SelectionUnit = prevUnit;
        }
    }

    public static void ClearRowSelection(DataGrid? grid)
    {
        if (grid is null) return;
        try
        {
            grid.SelectedItems.Clear();
            grid.SelectedCells.Clear();
        }
        catch { }
    }

    public static object? GetActiveRawItem(DataGrid? grid)
    {
        if (grid is null) return null;
        if (IsValidItem(grid.SelectedItem))
            return grid.SelectedItem;
        if (IsValidItem(grid.CurrentItem))
            return grid.CurrentItem;
        foreach (var cell in grid.SelectedCells)
        {
            if (cell.IsValid && IsValidItem(cell.Item))
                return cell.Item;
        }
        if (GetBoundActiveItem(grid) is { } active && IsValidItem(active))
            return active;
        return null;
    }

    public static T? GetActiveItem<T>(DataGrid? grid) where T : class =>
        GetActiveRawItem(grid) as T;

    public static T[] GetSelectedOrCellItems<T>(DataGrid? grid) where T : class
    {
        if (grid is null) return [];
        if (grid.SelectedItems.Count > 0)
        {
            var rows = grid.SelectedItems.OfType<T>().Distinct().ToArray();
            if (rows.Length > 0) return rows;
        }
        if (grid.SelectedCells.Count > 0)
        {
            var fromCells = grid.SelectedCells
                .Select(cell => cell.Item)
                .OfType<T>()
                .Distinct()
                .ToArray();
            if (fromCells.Length > 0) return fromCells;
        }
        return grid.CurrentItem is T current ? [current] : [];
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid) return;
        if ((bool)e.NewValue) Attach(grid);
        else Detach(grid);
    }

    private static void Attach(DataGrid grid)
    {
        if (States.TryGetValue(grid, out _)) return;
        States.Add(grid, new SelectionState());
        grid.Loaded += Grid_Loaded;
        grid.PreviewKeyDown += Grid_PreviewKeyDown;
        grid.PreviewMouseLeftButtonDown += Grid_PreviewMouseLeftButtonDown;
        grid.SelectionChanged += Grid_SelectionChanged;
        grid.CurrentCellChanged += Grid_CurrentCellChanged;
        grid.SelectedCellsChanged += Grid_SelectedCellsChanged;
    }

    private static void Detach(DataGrid grid)
    {
        if (!States.TryGetValue(grid, out _)) return;
        grid.Loaded -= Grid_Loaded;
        grid.PreviewKeyDown -= Grid_PreviewKeyDown;
        grid.PreviewMouseLeftButtonDown -= Grid_PreviewMouseLeftButtonDown;
        grid.SelectionChanged -= Grid_SelectionChanged;
        grid.CurrentCellChanged -= Grid_CurrentCellChanged;
        grid.SelectedCellsChanged -= Grid_SelectedCellsChanged;
        States.Remove(grid);
    }

    private static void Grid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (grid.SelectionUnit != DataGridSelectionUnit.CellOrRowHeader)
            return;

        if (!state.Configured)
        {
            state.Configured = true;

            if (grid.HeadersVisibility == DataGridHeadersVisibility.Column)
                grid.HeadersVisibility = DataGridHeadersVisibility.All;

            if (grid.HeadersVisibility.HasFlag(DataGridHeadersVisibility.Row) &&
                (grid.RowHeaderWidth == 0d || double.IsNaN(grid.RowHeaderWidth)))
            {
                grid.RowHeaderWidth = DataGridColumnFilterBehavior.GetAllowRowHiding(grid) ? 24d : 16d;
            }

            // Migrate SelectedItem binding -> BoundActiveItemProperty (NOT DataGrid.CurrentItem)
            // so clicking a cell/row updates ViewModels without forcing full-row highlight AND
            // moving focus to a toolbar Button (which clears DataGrid.CurrentItem via LostFocus)
            // never wipes ViewModel Selected* mid-click before the button Click command fires.
            var existingSelectedItemBinding = BindingOperations.GetBinding(grid, Selector.SelectedItemProperty);
            var existingActiveBinding = BindingOperations.GetBinding(grid, BoundActiveItemProperty);
            if (existingSelectedItemBinding is not null && existingActiveBinding is null)
            {
                var cloned = CloneBindingForActiveItem(existingSelectedItemBinding);
                BindingOperations.ClearBinding(grid, Selector.SelectedItemProperty);
                BindingOperations.SetBinding(grid, BoundActiveItemProperty, cloned);
                state.HasMigratedBinding = true;
            }
        }

        if (state.HasMigratedBinding &&
            GetBoundActiveItem(grid) is { } initial &&
            IsValidItem(initial) &&
            grid.CurrentItem is null &&
            grid.Items.Contains(initial))
        {
            state.SyncingFromBoundActiveItem = true;
            try
            {
                grid.SetCurrentValue(DataGrid.CurrentItemProperty, initial);
            }
            finally
            {
                state.SyncingFromBoundActiveItem = false;
            }
        }
    }

    private static Binding CloneBindingForActiveItem(Binding original)
    {
        var cloned = new Binding
        {
            Path = original.Path,
            Mode = original.Mode == BindingMode.Default ? BindingMode.TwoWay : original.Mode,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            Converter = original.Converter,
            ConverterParameter = original.ConverterParameter,
            ConverterCulture = original.ConverterCulture,
            TargetNullValue = original.TargetNullValue,
            FallbackValue = original.FallbackValue,
            StringFormat = original.StringFormat,
            ValidatesOnDataErrors = original.ValidatesOnDataErrors,
            ValidatesOnExceptions = original.ValidatesOnExceptions,
            NotifyOnValidationError = original.NotifyOnValidationError,
            IsAsync = original.IsAsync
        };
        if (original.Source is not null) cloned.Source = original.Source;
        else if (original.RelativeSource is not null) cloned.RelativeSource = original.RelativeSource;
        else if (!string.IsNullOrEmpty(original.ElementName)) cloned.ElementName = original.ElementName;
        return cloned;
    }

    private static void OnBoundActiveItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (state.SyncingFromGrid) return;

        state.SyncingFromBoundActiveItem = true;
        try
        {
            var next = IsValidItem(e.NewValue) ? e.NewValue : null;
            if (next is null)
            {
                if (grid.SelectedItems.Count > 0)
                    grid.SelectedItems.Clear();
                if (grid.SelectedCells.Count > 0)
                    grid.SelectedCells.Clear();
            }
            if (!Equals(grid.CurrentItem, next))
                grid.SetCurrentValue(DataGrid.CurrentItemProperty, next);
        }
        finally
        {
            state.SyncingFromBoundActiveItem = false;
        }
    }

    private static void SyncActiveItemFromGrid(DataGrid grid, SelectionState state, object? candidate, bool allowClear)
    {
        if (!state.HasMigratedBinding && BindingOperations.GetBinding(grid, BoundActiveItemProperty) is null)
            return;
        if (!IsValidItem(candidate))
            candidate = null;
        if (candidate is null && !allowClear)
            return;
        if (Equals(GetBoundActiveItem(grid), candidate))
            return;

        state.SyncingFromGrid = true;
        try
        {
            grid.SetCurrentValue(BoundActiveItemProperty, candidate);
        }
        finally
        {
            state.SyncingFromGrid = false;
        }
    }

    private static void Grid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (e.OriginalSource is not DependencyObject source) return;

        var rowHeader = FindVisualParent<DataGridRowHeader>(source);
        if (rowHeader is not null)
        {
            if (FindVisualParent<Button>(source) is not null)
                return;

            var row = FindVisualParent<DataGridRow>(rowHeader);
            if (row is not null)
            {
                var idx = row.GetIndex();
                if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || state.RowSelectionAnchorIndex < 0)
                    state.RowSelectionAnchorIndex = idx;
                if (row.Item is { } rowItem && IsValidItem(rowItem))
                {
                    SyncActiveItemFromGrid(grid, state, rowItem, allowClear: false);
                    if (!Equals(grid.CurrentItem, rowItem))
                        grid.SetCurrentValue(DataGrid.CurrentItemProperty, rowItem);
                }
            }
        }
        else if (FindVisualParent<DataGridCell>(source) is { } cell)
        {
            state.RowSelectionAnchorIndex = -1;
            var rowItem = FindVisualParent<DataGridRow>(cell)?.Item ?? cell.DataContext;
            if (IsValidItem(rowItem))
                SyncActiveItemFromGrid(grid, state, rowItem, allowClear: false);
        }
    }

    private static void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not DataGrid grid || !ReferenceEquals(e.OriginalSource, grid)) return;
        if (!States.TryGetValue(grid, out var state)) return;
        if (grid.SelectionUnit != DataGridSelectionUnit.CellOrRowHeader) return;

        if (grid.SelectedItems.Count == 0)
        {
            if (!state.SyncingFromBoundActiveItem &&
                e.RemovedItems.Count > 0 &&
                e.AddedItems.Count == 0 &&
                grid.SelectedCells.Count == 0 &&
                grid.CurrentItem is null &&
                grid.IsKeyboardFocusWithin)
            {
                SyncActiveItemFromGrid(grid, state, null, allowClear: true);
            }
            return;
        }

        // When a row header or Shift+Space full-row selection changes DataGrid.SelectedItems
        // without changing CurrentCell, sync BoundActiveItem and CurrentItem via SetCurrentValue
        // without breaking full-row highlight.
        object? target = null;
        if (e.AddedItems is { Count: > 0 })
        {
            for (var i = e.AddedItems.Count - 1; i >= 0; i--)
            {
                var candidate = e.AddedItems[i];
                if (IsValidItem(candidate))
                {
                    target = candidate;
                    break;
                }
            }
        }

        if (target is null)
        {
            for (var i = grid.SelectedItems.Count - 1; i >= 0; i--)
            {
                var candidate = grid.SelectedItems[i];
                if (IsValidItem(candidate))
                {
                    target = candidate;
                    break;
                }
            }
        }

        if (target is not null)
        {
            SyncActiveItemFromGrid(grid, state, target, allowClear: false);
            if (!Equals(grid.CurrentItem, target))
                grid.SetCurrentValue(DataGrid.CurrentItemProperty, target);
        }
    }

    private static void Grid_SelectedCellsChanged(object sender, SelectedCellsChangedEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (grid.SelectionUnit != DataGridSelectionUnit.CellOrRowHeader || state.SyncingFromBoundActiveItem) return;

        object? target = null;
        if (e.AddedCells is { Count: > 0 })
        {
            for (var i = e.AddedCells.Count - 1; i >= 0; i--)
            {
                var cellInfo = e.AddedCells[i];
                if (cellInfo.IsValid && IsValidItem(cellInfo.Item))
                {
                    target = cellInfo.Item;
                    break;
                }
            }
        }

        if (target is null && grid.SelectedCells.Count > 0)
        {
            for (var i = grid.SelectedCells.Count - 1; i >= 0; i--)
            {
                var cellInfo = grid.SelectedCells[i];
                if (cellInfo.IsValid && IsValidItem(cellInfo.Item))
                {
                    target = cellInfo.Item;
                    break;
                }
            }
        }

        if (target is not null)
            SyncActiveItemFromGrid(grid, state, target, allowClear: false);
    }

    private static void Grid_CurrentCellChanged(object? sender, EventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (grid.SelectionUnit != DataGridSelectionUnit.CellOrRowHeader || state.SyncingFromBoundActiveItem) return;

        // Never clear BoundActiveItem when CurrentCell/CurrentItem resets to null/UnsetValue on LostFocus or tab switch.
        var candidate = IsValidItem(grid.CurrentItem)
            ? grid.CurrentItem
            : (grid.CurrentCell.IsValid && IsValidItem(grid.CurrentCell.Item) ? grid.CurrentCell.Item : null);
        if (candidate is not null)
            SyncActiveItemFromGrid(grid, state, candidate, allowClear: false);
    }

    private static void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;

        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            if (FindVisualParent<TextBoxBase>(focused) is { } textBoxBase)
            {
                if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && !textBoxBase.IsReadOnly)
                    return;
                if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control &&
                    textBoxBase is TextBox tb && tb.SelectedText.Length > 0)
                    return;
                if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Space)
                    return;
            }
            if (focused is PasswordBox || FindVisualParent<PasswordBox>(focused) is not null)
                return;
        }

        // Ctrl+A selects all visible full rows cleanly on any multi-select DataGrid.
        if (e.Key == Key.A &&
            Keyboard.Modifiers == ModifierKeys.Control &&
            grid.SelectionMode != DataGridSelectionMode.Single)
        {
            SelectAllRows(grid);
            e.Handled = true;
            return;
        }

        // Shift+Space explicitly selects the full current row (matching Excel).
        if (e.Key == Key.Space &&
            Keyboard.Modifiers == ModifierKeys.Shift &&
            grid.SelectionUnit == DataGridSelectionUnit.CellOrRowHeader &&
            grid.CurrentItem is { } current &&
            !ReferenceEquals(current, CollectionView.NewItemPlaceholder))
        {
            var rowIndex = grid.Items.IndexOf(current);
            state.RowSelectionAnchorIndex = rowIndex;
            SelectSingleFullRow(grid, current, grid.CurrentColumn);
            e.Handled = true;
            return;
        }

        // Navigation depends on active selection:
        //  - If whole row(s) are selected, Up/Down (and Shift+Up/Down) continue full-row selection.
        //  - If cell(s) are selected, native WPF CellOrRowHeader moves cell-by-cell.
        if ((e.Key == Key.Up || e.Key == Key.Down) &&
            grid.SelectionUnit == DataGridSelectionUnit.CellOrRowHeader &&
            IsRowSelectionActive(grid) &&
            !Keyboard.Modifiers.HasFlag(ModifierKeys.Control) &&
            !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            if (HandleRowSelectionUpDown(grid, state, e.Key == Key.Up ? -1 : 1, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
                e.Handled = true;
            return;
        }

        // Switching from full-row selection into Left/Right arrow moves to cell selection cleanly.
        if ((e.Key == Key.Left || e.Key == Key.Right) &&
            grid.SelectionUnit == DataGridSelectionUnit.CellOrRowHeader &&
            IsRowSelectionActive(grid) &&
            !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            grid.SelectedItems.Clear();
            state.RowSelectionAnchorIndex = -1;
            return;
        }

        // Ctrl+C when individual cell(s) are selected (no full rows selected) copies ONLY the selected cells.
        if (e.Key == Key.C &&
            Keyboard.Modifiers == ModifierKeys.Control &&
            grid.SelectedItems.Count == 0 &&
            grid.SelectedCells.Count > 0)
        {
            var copied = BuildSelectedCellsClipboardText(grid);
            if (copied is not null)
            {
                TrySetClipboardText(copied);
                e.Handled = true;
            }
        }
    }

    private static bool HandleRowSelectionUpDown(DataGrid grid, SelectionState state, int delta, bool extend)
    {
        var count = grid.Items.Count;
        if (count == 0) return false;

        var currentIndex = grid.CurrentItem is { } current && !ReferenceEquals(current, CollectionView.NewItemPlaceholder)
            ? grid.Items.IndexOf(current)
            : -1;
        if (currentIndex < 0 && grid.SelectedItems.Count > 0)
            currentIndex = grid.Items.IndexOf(grid.SelectedItems[grid.SelectedItems.Count - 1]);
        if (currentIndex < 0) currentIndex = 0;

        var targetIndex = currentIndex + delta;
        while (targetIndex >= 0 && targetIndex < count &&
               ReferenceEquals(grid.Items[targetIndex], CollectionView.NewItemPlaceholder))
        {
            targetIndex += delta;
        }
        if (targetIndex < 0 || targetIndex >= count) return true;

        var targetItem = grid.Items[targetIndex];
        var targetCol = grid.CurrentColumn ?? grid.Columns.FirstOrDefault(c => c.Visibility == Visibility.Visible);

        if (extend && grid.SelectionMode == DataGridSelectionMode.Extended)
        {
            if (state.RowSelectionAnchorIndex < 0 || state.RowSelectionAnchorIndex >= count)
                state.RowSelectionAnchorIndex = currentIndex;

            var from = Math.Min(state.RowSelectionAnchorIndex, targetIndex);
            var to = Math.Max(state.RowSelectionAnchorIndex, targetIndex);
            grid.SelectedCells.Clear();
            grid.SelectedItems.Clear();
            for (var i = from; i <= to && i < count; i++)
            {
                var item = grid.Items[i];
                if (!ReferenceEquals(item, CollectionView.NewItemPlaceholder))
                    grid.SelectedItems.Add(item);
            }
            if (targetCol is not null)
                grid.CurrentCell = new DataGridCellInfo(targetItem, targetCol);
            else
                grid.SetCurrentValue(DataGrid.CurrentItemProperty, targetItem);
            grid.ScrollIntoView(targetItem, targetCol);
            SyncActiveItemFromGrid(grid, state, targetItem, allowClear: false);
            return true;
        }

        state.RowSelectionAnchorIndex = targetIndex;
        SelectSingleFullRow(grid, targetItem, targetCol);
        SyncActiveItemFromGrid(grid, state, targetItem, allowClear: false);
        return true;
    }

    private static void SelectSingleFullRow(DataGrid grid, object item, DataGridColumn? preferredColumn)
    {
        var col = preferredColumn ?? grid.Columns.FirstOrDefault(c => c.Visibility == Visibility.Visible);
        grid.SelectedCells.Clear();
        grid.SelectedItems.Clear();
        grid.SelectedItems.Add(item);
        if (col is not null)
            grid.CurrentCell = new DataGridCellInfo(item, col);
        else
            grid.SetCurrentValue(DataGrid.CurrentItemProperty, item);
        grid.ScrollIntoView(item, col);
    }

    private static string? BuildSelectedCellsClipboardText(DataGrid grid)
    {
        var validCells = grid.SelectedCells
            .Where(cell => cell.IsValid &&
                           IsValidItem(cell.Item) &&
                           cell.Column is not null)
            .ToArray();
        if (validCells.Length == 0) return null;

        var byRow = validCells
            .GroupBy(cell => grid.Items.IndexOf(cell.Item))
            .Where(group => group.Key >= 0)
            .OrderBy(group => group.Key);

        var rowLines = new List<string>();
        foreach (var rowGroup in byRow)
        {
            var cols = rowGroup
                .OrderBy(cell => cell.Column.DisplayIndex)
                .DistinctBy(cell => cell.Column)
                .Select(cell => ExtractCellText(grid, cell));
            rowLines.Add(string.Join("\t", cols));
        }
        return rowLines.Count > 0 ? string.Join("\r\n", rowLines) : null;
    }

    private static string ExtractCellText(DataGrid grid, DataGridCellInfo cell)
    {
        if (cell.Column is DataGridBoundColumn or DataGridComboBoxColumn or DataGridCheckBoxColumn)
        {
            var clipboardValue = cell.Column.OnCopyingCellClipboardContent(cell.Item);
            if (clipboardValue is not null)
                return Convert.ToString(clipboardValue, System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;
        }

        // Template columns or complex cells: inspect realized cell visuals when available.
        if (grid.ItemContainerGenerator.ContainerFromItem(cell.Item) is DataGridRow row)
        {
            var cellContainer = GetVisualCell(row, cell.Column);
            if (cellContainer is not null)
            {
                var visualText = CollectVisualText(cellContainer);
                if (!string.IsNullOrWhiteSpace(visualText))
                    return visualText.Trim();
            }
        }

        // Virtualized fallback via SortMemberPath / Binding path.
        var path = cell.Column.SortMemberPath?.Trim();
        if (string.IsNullOrWhiteSpace(path) &&
            cell.Column is DataGridBoundColumn bound &&
            bound.Binding is Binding binding)
        {
            path = binding.Path?.Path;
        }
        if (!string.IsNullOrWhiteSpace(path))
        {
            object? value = cell.Item;
            foreach (var segment in path.Split('.'))
            {
                if (value is null) break;
                value = value.GetType()
                    .GetProperty(segment, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                    ?.GetValue(value);
            }
            if (value is not null)
                return Convert.ToString(value, System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;
        }

        return string.Empty;
    }

    private static DataGridCell? GetVisualCell(DataGridRow row, DataGridColumn column)
    {
        var cells = new List<DataGridCell>();
        FindVisualChildren(row, cells);
        return cells.FirstOrDefault(c => ReferenceEquals(c.Column, column));
    }

    private static string CollectVisualText(DependencyObject root)
    {
        if (root is TextBlock tb && tb.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(tb.Text))
            return tb.Text;
        if (root is TextBox edit && !string.IsNullOrWhiteSpace(edit.Text))
            return edit.Text;
        if (root is ComboBox combo && !string.IsNullOrWhiteSpace(combo.Text))
            return combo.Text;
        if (root is CheckBox check)
            return check.IsChecked == true ? "True" : "False";

        var parts = new List<string>();
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button) continue;
            var text = CollectVisualText(child);
            if (!string.IsNullOrWhiteSpace(text))
                parts.Add(text.Trim());
        }
        return string.Join(" ", parts.Distinct(StringComparer.Ordinal));
    }

    private static void TrySetClipboardText(string text)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return;
            }
            catch
            {
                if (attempt == 2) return;
                System.Threading.Thread.Sleep(25);
            }
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            if (child is Visual or System.Windows.Media.Media3D.Visual3D)
                child = VisualTreeHelper.GetParent(child);
            else
                child = LogicalTreeHelper.GetParent(child);
        }
        return null;
    }

    private static void FindVisualChildren<T>(DependencyObject parent, ICollection<T> results) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) results.Add(match);
            FindVisualChildren(child, results);
        }
    }

    private sealed class SelectionState
    {
        public bool Configured { get; set; }
        public bool HasMigratedBinding { get; set; }
        public bool SyncingFromGrid { get; set; }
        public bool SyncingFromBoundActiveItem { get; set; }
        public int RowSelectionAnchorIndex { get; set; } = -1;
    }
}
