using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AccountingAutomationHub.Desktop.Behaviors;
using AccountingAutomationHub.Infrastructure.Settings;

namespace AccountingAutomationHub.Desktop.Views;

public partial class GridColumnsAndRowsDialog : Window
{
    private const string ColumnDragFormat = "AAH.GridColumnDialog.Item";

    private readonly DataGrid _grid;
    private readonly bool _manageColumns;
    private readonly bool _allowColumnHiding;
    private readonly bool _allowRowHiding;
    private Point? _dragStartPoint;
    private ColumnDialogRow? _dragSourceItem;

    public sealed class ColumnDialogRow : INotifyPropertyChanged
    {
        private bool _isVisible;
        private bool _canToggleVisibility;
        private bool _canMoveUp;
        private bool _canMoveDown;

        public required string Key { get; init; }
        public required string Header { get; init; }
        public required bool IsFrozen { get; init; }
        public required bool IsRequired { get; init; }

        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                if (_isVisible != value)
                {
                    _isVisible = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
                    OnVisibilityChanged?.Invoke();
                }
            }
        }

        public bool CanToggleVisibility
        {
            get => _canToggleVisibility;
            set
            {
                if (_canToggleVisibility != value)
                {
                    _canToggleVisibility = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanToggleVisibility)));
                }
            }
        }

        public bool CanMoveUp
        {
            get => _canMoveUp;
            set
            {
                if (_canMoveUp != value)
                {
                    _canMoveUp = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanMoveUp)));
                }
            }
        }

        public bool CanMoveDown
        {
            get => _canMoveDown;
            set
            {
                if (_canMoveDown != value)
                {
                    _canMoveDown = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanMoveDown)));
                }
            }
        }

        public string BadgeText => IsFrozen ? "Frozen" : IsRequired ? "Required" : string.Empty;
        public bool HasBadge => BadgeText.Length > 0;
        public Action? OnVisibilityChanged { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class HiddenRowEntry
    {
        public required string Key { get; init; }
        public required string Summary { get; init; }
    }

    public ObservableCollection<ColumnDialogRow> ColumnItems { get; } = [];
    public ObservableCollection<HiddenRowEntry> HiddenRowItems { get; } = [];
    public bool ColumnsResetRequested { get; private set; }

    public GridColumnsAndRowsDialog(
        DataGrid grid,
        IReadOnlyList<ColumnDialogRow> columns,
        IReadOnlyList<HiddenRowEntry> hiddenRows,
        bool manageColumns,
        bool allowColumnHiding,
        bool allowRowHiding,
        bool showHiddenRows,
        bool initialSelectHiddenRowsTab = false)
    {
        _grid = grid;
        _manageColumns = manageColumns;
        _allowColumnHiding = allowColumnHiding;
        _allowRowHiding = allowRowHiding;

        InitializeComponent();

        ColumnsTab.Visibility = manageColumns ? Visibility.Visible : Visibility.Collapsed;
        HiddenRowsTab.Visibility = allowRowHiding ? Visibility.Visible : Visibility.Collapsed;

        foreach (var col in columns)
        {
            col.OnVisibilityChanged = RefreshColumnCapabilities;
            ColumnItems.Add(col);
        }

        ColumnsListBox.ItemsSource = ColumnItems;
        RefreshColumnCapabilities();

        foreach (var row in hiddenRows)
            HiddenRowItems.Add(row);

        HiddenRowsListBox.ItemsSource = HiddenRowItems;
        ShowHiddenRowsCheckBox.IsChecked = showHiddenRows;
        RefreshHiddenRowsUi();

        if (!manageColumns && allowRowHiding)
            MainTabs.SelectedItem = HiddenRowsTab;
        else if (initialSelectHiddenRowsTab && allowRowHiding)
            MainTabs.SelectedItem = HiddenRowsTab;

        if (!manageColumns)
        {
            ApplyButton.Content = "Close";
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshColumnCapabilities()
    {
        var visibleCount = ColumnItems.Count(c => c.IsVisible);
        for (var i = 0; i < ColumnItems.Count; i++)
        {
            var item = ColumnItems[i];
            var locked = !_allowColumnHiding || item.IsFrozen || item.IsRequired;
            item.CanToggleVisibility = !locked && (!item.IsVisible || visibleCount > 1);
            item.CanMoveUp = i > 0 && ColumnItems[i - 1].IsFrozen == item.IsFrozen;
            item.CanMoveDown = i < ColumnItems.Count - 1 && ColumnItems[i + 1].IsFrozen == item.IsFrozen;
        }
    }

    private void RefreshHiddenRowsUi()
    {
        HiddenRowsTab.Header = HiddenRowItems.Count > 0
            ? $"Hidden Rows ({HiddenRowItems.Count})"
            : "Hidden Rows";
        UnhideAllButton.Content = HiddenRowItems.Count > 0
            ? $"Unhide All ({HiddenRowItems.Count})"
            : "Unhide All";
        UnhideAllButton.IsEnabled = HiddenRowItems.Count > 0;
        NoHiddenRowsText.Visibility = HiddenRowItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenRowsListBox.Visibility = HiddenRowItems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MoveColumnUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ColumnDialogRow row }) return;
        var idx = ColumnItems.IndexOf(row);
        if (idx > 0 && ColumnItems[idx - 1].IsFrozen == row.IsFrozen)
        {
            ColumnItems.Move(idx, idx - 1);
            RefreshColumnCapabilities();
        }
    }

    private void MoveColumnDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ColumnDialogRow row }) return;
        var idx = ColumnItems.IndexOf(row);
        if (idx >= 0 && idx < ColumnItems.Count - 1 && ColumnItems[idx + 1].IsFrozen == row.IsFrozen)
        {
            ColumnItems.Move(idx, idx + 1);
            RefreshColumnCapabilities();
        }
    }

    private void ColumnsListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveChild(dep))
        {
            _dragStartPoint = null;
            _dragSourceItem = null;
            return;
        }

        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is ColumnDialogRow item)
        {
            _dragStartPoint = e.GetPosition(ColumnsListBox);
            _dragSourceItem = item;
        }
    }

    private void ColumnsListBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStartPoint is null || _dragSourceItem is null)
            return;

        var pos = e.GetPosition(ColumnsListBox);
        var diff = pos - _dragStartPoint.Value;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var item = _dragSourceItem;
        _dragStartPoint = null;
        _dragSourceItem = null;
        DragDrop.DoDragDrop(ColumnsListBox, new DataObject(ColumnDragFormat, item), DragDropEffects.Move);
    }

    private void ColumnsListBox_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(ColumnDragFormat) &&
            e.Data.GetData(ColumnDragFormat) is ColumnDialogRow source)
        {
            var targetItem = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as ColumnDialogRow;
            e.Effects = targetItem is not null && targetItem.IsFrozen == source.IsFrozen && !ReferenceEquals(targetItem, source)
                ? DragDropEffects.Move
                : DragDropEffects.None;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void ColumnsListBox_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(ColumnDragFormat) ||
            e.Data.GetData(ColumnDragFormat) is not ColumnDialogRow source)
        {
            return;
        }

        var target = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as ColumnDialogRow;
        if (target is null || ReferenceEquals(source, target) || source.IsFrozen != target.IsFrozen)
            return;

        var srcIdx = ColumnItems.IndexOf(source);
        var dstIdx = ColumnItems.IndexOf(target);
        if (srcIdx >= 0 && dstIdx >= 0 && srcIdx != dstIdx)
        {
            ColumnItems.Move(srcIdx, dstIdx);
            RefreshColumnCapabilities();
        }
        e.Handled = true;
    }

    private void ResetColumns_Click(object sender, RoutedEventArgs e)
    {
        ColumnsResetRequested = true;
        DataGridColumnFilterBehavior.ResetColumnLayout(_grid);
        DialogResult = true;
        Close();
    }

    private void ShowHiddenRowsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        DataGridColumnFilterBehavior.SetShowHiddenRowsState(_grid, ShowHiddenRowsCheckBox.IsChecked == true);
    }

    private void UnhideSingleRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: HiddenRowEntry entry }) return;
        DataGridColumnFilterBehavior.UnhideRowKeys(_grid, [entry.Key]);
        HiddenRowItems.Remove(entry);
        RefreshHiddenRowsUi();
    }

    private void UnhideAllRows_Click(object sender, RoutedEventArgs e)
    {
        DataGridColumnFilterBehavior.UnhideAllRows(_grid);
        HiddenRowItems.Clear();
        ShowHiddenRowsCheckBox.IsChecked = false;
        RefreshHiddenRowsUi();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_manageColumns && !ColumnsResetRequested)
        {
            var orderedKeys = ColumnItems.Select(c => c.Key).ToArray();
            var hiddenKeys = ColumnItems.Where(c => !c.IsVisible).Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            DataGridColumnFilterBehavior.ApplyColumnOrderAndVisibility(_grid, orderedKeys, hiddenKeys);
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static bool IsInsideInteractiveChild(DependencyObject? dep)
    {
        while (dep is not null)
        {
            if (dep is ButtonBase or CheckBox)
                return true;
            if (dep is ListBoxItem)
                return false;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
                return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }
}
