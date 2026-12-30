using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AccountingAutomationHub.Desktop.Views;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Infrastructure.Settings;

namespace AccountingAutomationHub.Desktop.Behaviors;

/// <summary>
/// Application-wide, virtualization-safe DataGrid column value filters.
/// It layers its predicate on top of any filter already owned by the source view,
/// so page-specific filtering remains authoritative. Date columns are presented as
/// Year -> Month -> Date rather than one long alphabetic string list.
/// </summary>
public static class DataGridColumnFilterBehavior
{
    public static readonly RoutedUICommand OpenFilterCommand = new(
        "Open column filter",
        nameof(OpenFilterCommand),
        typeof(DataGridColumnFilterBehavior));

    public static readonly RoutedUICommand ToggleRowVisibilityCommand = new(
        "Hide or show row",
        nameof(ToggleRowVisibilityCommand),
        typeof(DataGridColumnFilterBehavior));

    public static readonly RoutedUICommand OpenGridLayoutMenuCommand = new(
        "Open columns and hidden rows menu",
        nameof(OpenGridLayoutMenuCommand),
        typeof(DataGridColumnFilterBehavior));

    private const string LayoutMenuItemTag = "AAH_GRID_LAYOUT_MENU_ITEM";

    private static readonly HashSet<string> GlobalScopeOwnerViews = new(StringComparer.OrdinalIgnoreCase)
    {
        "ClientManagementView",
        "AuditClientManagementView",
        "TeamView",
        "WorkView",
        "AdministrationView",
        "SettingsView",
        "NotificationCenterView",
        "RemoteAssistView"
    };

    public static event EventHandler<DataGrid>? RowVisibilityStateChanged;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty TotalTextProperty = DependencyProperty.RegisterAttached(
        "TotalText",
        typeof(string),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TotalToolTipProperty = DependencyProperty.RegisterAttached(
        "TotalToolTip",
        typeof(string),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TotalPathProperty = DependencyProperty.RegisterAttached(
        "TotalPath",
        typeof(string),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(string.Empty));

    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public static readonly DependencyProperty ShowTotalsProperty = DependencyProperty.RegisterAttached(
        "ShowTotals",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(true, OnShowTotalsChanged));

    public static readonly DependencyProperty ExcludeFromTotalsProperty = DependencyProperty.RegisterAttached(
        "ExcludeFromTotals",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(false));

    public static readonly DependencyProperty TotalsVersionProperty = DependencyProperty.RegisterAttached(
        "TotalsVersion",
        typeof(int),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(0));

    public static readonly DependencyProperty GridLayoutIdProperty = DependencyProperty.RegisterAttached(
        "GridLayoutId",
        typeof(string),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ManageColumnLayoutProperty = DependencyProperty.RegisterAttached(
        "ManageColumnLayout",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(true));

    public static readonly DependencyProperty AllowColumnHidingProperty = DependencyProperty.RegisterAttached(
        "AllowColumnHiding",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(true));

    public static readonly DependencyProperty AllowRowHidingProperty = DependencyProperty.RegisterAttached(
        "AllowRowHiding",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(true, OnAllowRowHidingChanged));

    public static readonly DependencyProperty RequiredColumnsProperty = DependencyProperty.RegisterAttached(
        "RequiredColumns",
        typeof(string),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty HiddenRowCountProperty = DependencyProperty.RegisterAttached(
        "HiddenRowCount",
        typeof(int),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(0));

    public static readonly DependencyProperty HiddenColumnCountProperty = DependencyProperty.RegisterAttached(
        "HiddenColumnCount",
        typeof(int),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(0));

    public static readonly DependencyProperty HasHiddenGridItemsProperty = DependencyProperty.RegisterAttached(
        "HasHiddenGridItems",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(false));

    public static readonly DependencyProperty ShowHiddenRowsProperty = DependencyProperty.RegisterAttached(
        "ShowHiddenRows",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(false));

    public static readonly DependencyProperty IsRowHiddenProperty = DependencyProperty.RegisterAttached(
        "IsRowHidden",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(false));

    public static readonly DependencyProperty CanHideRowProperty = DependencyProperty.RegisterAttached(
        "CanHideRow",
        typeof(bool),
        typeof(DataGridColumnFilterBehavior),
        new PropertyMetadata(true));

    private static readonly ConditionalWeakTable<DataGrid, GridFilterState> States = new();
    private static readonly ConditionalWeakTable<object, PersistedGridFilterState> PersistedStates = new();

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetTotalText(DependencyObject element, string value)
    {
        var normalized = value ?? string.Empty;
        element.SetValue(TotalTextProperty, normalized);
        var tip = normalized.Length == 0
            ? string.Empty
            : $"Sum (Σ) of visible rows in this column: {normalized.TrimStart('Σ', ' ')}";
        element.SetValue(TotalToolTipProperty, tip);
    }
    public static string GetTotalText(DependencyObject element) => (string)element.GetValue(TotalTextProperty);
    public static void SetTotalToolTip(DependencyObject element, string value) => element.SetValue(TotalToolTipProperty, value ?? string.Empty);
    public static string GetTotalToolTip(DependencyObject element) => (string)element.GetValue(TotalToolTipProperty);
    public static void SetTotalPath(DependencyObject element, string value) => element.SetValue(TotalPathProperty, value ?? string.Empty);
    public static string GetTotalPath(DependencyObject element) => (string)element.GetValue(TotalPathProperty);
    public static void SetShowTotals(DependencyObject element, bool value) => element.SetValue(ShowTotalsProperty, value);
    public static bool GetShowTotals(DependencyObject element) => (bool)element.GetValue(ShowTotalsProperty);
    public static void SetExcludeFromTotals(DependencyObject element, bool value) => element.SetValue(ExcludeFromTotalsProperty, value);
    public static bool GetExcludeFromTotals(DependencyObject element) => (bool)element.GetValue(ExcludeFromTotalsProperty);
    public static void SetTotalsVersion(DependencyObject element, int value) => element.SetValue(TotalsVersionProperty, value);
    public static int GetTotalsVersion(DependencyObject element) => (int)element.GetValue(TotalsVersionProperty);
    public static void SetGridLayoutId(DependencyObject element, string value) => element.SetValue(GridLayoutIdProperty, value ?? string.Empty);
    public static string GetGridLayoutId(DependencyObject element) => (string)element.GetValue(GridLayoutIdProperty);
    public static void SetManageColumnLayout(DependencyObject element, bool value) => element.SetValue(ManageColumnLayoutProperty, value);
    public static bool GetManageColumnLayout(DependencyObject element) => (bool)element.GetValue(ManageColumnLayoutProperty);
    public static void SetAllowColumnHiding(DependencyObject element, bool value) => element.SetValue(AllowColumnHidingProperty, value);
    public static bool GetAllowColumnHiding(DependencyObject element) => (bool)element.GetValue(AllowColumnHidingProperty);
    public static void SetAllowRowHiding(DependencyObject element, bool value) => element.SetValue(AllowRowHidingProperty, value);
    public static bool GetAllowRowHiding(DependencyObject element) => (bool)element.GetValue(AllowRowHidingProperty);
    public static void SetRequiredColumns(DependencyObject element, string value) => element.SetValue(RequiredColumnsProperty, value ?? string.Empty);
    public static string GetRequiredColumns(DependencyObject element) => (string)element.GetValue(RequiredColumnsProperty);
    public static void SetHiddenRowCount(DependencyObject element, int value) => element.SetValue(HiddenRowCountProperty, value);
    public static int GetHiddenRowCount(DependencyObject element) => (int)element.GetValue(HiddenRowCountProperty);
    public static void SetHiddenColumnCount(DependencyObject element, int value) => element.SetValue(HiddenColumnCountProperty, value);
    public static int GetHiddenColumnCount(DependencyObject element) => (int)element.GetValue(HiddenColumnCountProperty);
    public static void SetHasHiddenGridItems(DependencyObject element, bool value) => element.SetValue(HasHiddenGridItemsProperty, value);
    public static bool GetHasHiddenGridItems(DependencyObject element) => (bool)element.GetValue(HasHiddenGridItemsProperty);
    public static void SetShowHiddenRows(DependencyObject element, bool value) => element.SetValue(ShowHiddenRowsProperty, value);
    public static bool GetShowHiddenRows(DependencyObject element) => (bool)element.GetValue(ShowHiddenRowsProperty);
    public static void SetIsRowHidden(DependencyObject element, bool value) => element.SetValue(IsRowHiddenProperty, value);
    public static bool GetIsRowHidden(DependencyObject element) => (bool)element.GetValue(IsRowHiddenProperty);
    public static void SetCanHideRow(DependencyObject element, bool value) => element.SetValue(CanHideRowProperty, value);
    public static bool GetCanHideRow(DependencyObject element) => (bool)element.GetValue(CanHideRowProperty);

    public static string FormatHeaderTotal(decimal total) =>
        $"Σ {total.ToString("N2", IndianCulture)}";

    public static void RefreshTotals(DataGrid? grid)
    {
        if (grid is null) return;
        Attach(grid);
        QueueTotalsRefresh(grid);
    }

    /// <summary>
    /// Applies one or more module-level search terms without replacing Excel-style
    /// column filters. Every non-empty term must be found somewhere on the row; a
    /// term searches all simple public row properties so dynamically hidden columns
    /// and template columns are still included.
    /// </summary>
    public static void SetGlobalSearchTerms(
        DataGrid grid,
        IEnumerable<string>? terms,
        string? defaultDatePath = null)
    {
        ArgumentNullException.ThrowIfNull(grid);
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        state.SearchTerms.Clear();
        state.DefaultDatePath = (defaultDatePath ?? string.Empty).Trim();
        RebuildSearchFieldAliases(grid, state);
        if (terms is not null)
        {
            foreach (var term in terms
                         .Select(value => (value ?? string.Empty).Trim())
                         .Where(value => value.Length > 0)
                         .Distinct(StringComparer.CurrentCultureIgnoreCase))
            {
                state.SearchTerms.Add(term);
            }
        }

        BindView(grid, state);
        ApplySearchSortCommands(grid, state);
        if (state.View?.CanFilter == true) ApplyFilters(grid, state);
        else QueueTotalsRefresh(grid);
    }

    /// <summary>
    /// Fix13 common reset used by every module that participates in the global DataGrid
    /// sort/filter behavior. Clears global search terms, all column filters, persisted
    /// filter state and sort descriptions without replacing the page-owned base filter.
    /// </summary>
    public static void ClearAllSortAndFilters(DataGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        BindView(grid, state);
        Interlocked.Increment(ref state.FilterGeneration);
        state.PreparedMatches = null;
        state.PreparedSource = null;
        state.Filters.Clear();
        state.SearchTerms.Clear();

        var persistenceSource = GetPersistenceSource(grid);
        if (persistenceSource is not null && PersistedStates.TryGetValue(persistenceSource, out var persisted))
            persisted.Filters.Clear();

        if (state.View is { } view)
        {
            if (view.CanSort) view.SortDescriptions.Clear();
            foreach (var column in grid.Columns) column.SortDirection = null;
            if (GetAllowRowHiding(grid) && !state.ShowHiddenRows && state.HiddenRowKeys.Count > 0 && view.CanFilter)
            {
                ApplyFilters(grid, state);
            }
            else
            {
                if (view.CanFilter) view.Filter = state.OriginalFilter;
                SafeRefreshView(grid, view);
                QueueTotalsRefresh(grid);
            }
            return;
        }

        foreach (var column in grid.Columns) column.SortDirection = null;
        QueueTotalsRefresh(grid);
    }

    public static void ReapplySavedColumnLayout(DataGrid? grid)
    {
        if (grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;
        EnsureDefaultColumnSnapshot(grid, state);
        ApplySavedColumnLayoutIfEnabled(grid, state);
        RefreshLayoutFlags(grid, state);
    }

    public static bool HideRows(DataGrid? grid, IEnumerable<object>? items)
    {
        if (grid is null || items is null) return false;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state) || !GetAllowRowHiding(grid)) return false;

        var keys = new List<string>();
        foreach (var item in items)
        {
            if (!IsRealItem(item) || UiGridRowKeyResolver.IsStructuralOrProtectedRow(item))
                continue;
            var key = UiGridRowKeyResolver.ResolveStableRowKey(item);
            if (!string.IsNullOrWhiteSpace(key))
                keys.Add(key);
        }

        if (keys.Count == 0) return false;

        var scope = ResolveRowVisibilityScopeKey(grid, state);
        UiGridLayoutStore.Default.HideRows(scope, keys);
        SyncRowVisibilityScopeFromStore(grid, state);
        BindView(grid, state);
        ApplyFilters(grid, state);
        RefreshLayoutFlags(grid, state);
        UpdateRealizedRowStates(grid, state);
        RowVisibilityStateChanged?.Invoke(null, grid);
        return true;
    }

    public static bool UnhideRows(DataGrid? grid, IEnumerable<object>? items)
    {
        if (grid is null || items is null) return false;
        var keys = items
            .Where(IsRealItem)
            .Select(UiGridRowKeyResolver.ResolveStableRowKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .ToArray();
        return UnhideRowKeys(grid, keys);
    }

    public static bool UnhideRowKeys(DataGrid? grid, IEnumerable<string>? rowKeys)
    {
        if (grid is null || rowKeys is null) return false;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return false;

        var keys = rowKeys.Where(k => !string.IsNullOrWhiteSpace(k)).ToArray();
        if (keys.Length == 0) return false;

        var scope = ResolveRowVisibilityScopeKey(grid, state);
        UiGridLayoutStore.Default.UnhideRows(scope, keys);
        SyncRowVisibilityScopeFromStore(grid, state);
        BindView(grid, state);
        ApplyFilters(grid, state);
        RefreshLayoutFlags(grid, state);
        UpdateRealizedRowStates(grid, state);
        RowVisibilityStateChanged?.Invoke(null, grid);
        return true;
    }

    public static void UnhideAllRows(DataGrid? grid)
    {
        if (grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        var scope = ResolveRowVisibilityScopeKey(grid, state);
        UiGridLayoutStore.Default.UnhideAllRows(scope);
        SyncRowVisibilityScopeFromStore(grid, state);
        BindView(grid, state);
        ApplyFilters(grid, state);
        RefreshLayoutFlags(grid, state);
        UpdateRealizedRowStates(grid, state);
        RowVisibilityStateChanged?.Invoke(null, grid);
    }

    public static void ToggleShowHiddenRows(DataGrid? grid)
    {
        if (grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;
        SetShowHiddenRowsState(grid, !state.ShowHiddenRows);
    }

    public static void SetShowHiddenRowsState(DataGrid? grid, bool showHidden)
    {
        if (grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        var scope = ResolveRowVisibilityScopeKey(grid, state);
        UiGridLayoutStore.Default.SetShowHiddenRows(scope, showHidden);
        SyncRowVisibilityScopeFromStore(grid, state);
        BindView(grid, state);
        ApplyFilters(grid, state);
        RefreshLayoutFlags(grid, state);
        UpdateRealizedRowStates(grid, state);
        RowVisibilityStateChanged?.Invoke(null, grid);
    }

    public static bool TrySetColumnVisibility(DataGrid? grid, DataGridColumn? column, bool visible)
    {
        if (grid is null || column is null) return false;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state) || !GetManageColumnLayout(grid))
            return false;

        var keyMap = BuildColumnKeyMap(grid);
        if (!keyMap.ColumnToKey.TryGetValue(column, out var key))
            return false;

        if (!visible)
        {
            if (!GetAllowColumnHiding(grid) || IsColumnLocked(grid, state, column))
                return false;

            var visibleOthers = grid.Columns.Count(c => !ReferenceEquals(c, column) && c.Visibility == Visibility.Visible);
            if (visibleOthers < 1)
                return false;

            state.UserHiddenColumns.Add(key);
            column.Visibility = Visibility.Collapsed;
        }
        else
        {
            state.UserHiddenColumns.Remove(key);
            column.Visibility = Visibility.Visible;
        }

        PersistCurrentColumnLayout(grid, state);
        RefreshLayoutFlags(grid, state);
        QueueTotalsRefresh(grid);
        return true;
    }

    public static void ApplyColumnOrderAndVisibility(
        DataGrid? grid,
        IReadOnlyList<string> orderedKeys,
        IReadOnlySet<string> hiddenKeys)
    {
        if (grid is null || orderedKeys.Count == 0) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state) || !GetManageColumnLayout(grid))
            return;

        EnsureDefaultColumnSnapshot(grid, state);
        var keyMap = BuildColumnKeyMap(grid);
        var allowHiding = GetAllowColumnHiding(grid);
        var previouslyHidden = new HashSet<string>(state.UserHiddenColumns, StringComparer.OrdinalIgnoreCase);

        if (allowHiding)
        {
            state.UserHiddenColumns.Clear();
            foreach (var col in grid.Columns)
            {
                if (!keyMap.ColumnToKey.TryGetValue(col, out var key)) continue;
                var shouldHide = hiddenKeys.Contains(key) && !IsColumnLocked(grid, state, col);
                if (shouldHide) state.UserHiddenColumns.Add(key);
            }

            // Guarantee at least one visible column always remains.
            var wouldHaveVisible = grid.Columns.Any(c =>
                keyMap.ColumnToKey.TryGetValue(c, out var k) && !state.UserHiddenColumns.Contains(k));
            if (!wouldHaveVisible && grid.Columns.Count > 0 && keyMap.ColumnToKey.TryGetValue(grid.Columns[0], out var firstKey))
                state.UserHiddenColumns.Remove(firstKey);
        }

        ApplyColumnSequenceInternal(grid, state, keyMap, orderedKeys, applyVisibility: allowHiding, unhideColumns: previouslyHidden);
        PersistCurrentColumnLayout(grid, state);
        RefreshLayoutFlags(grid, state);
        QueueTotalsRefresh(grid);
    }

    public static void ResetColumnLayout(DataGrid? grid)
    {
        if (grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        EnsureDefaultColumnSnapshot(grid, state);
        var gridId = ResolveGridLayoutId(grid, state);
        UiGridLayoutStore.Default.ClearGridColumnLayout(gridId);
        state.UserHiddenColumns.Clear();

        var keyMap = BuildColumnKeyMap(grid);
        if (GetAllowColumnHiding(grid))
        {
            foreach (var col in grid.Columns)
            {
                if (keyMap.ColumnToKey.TryGetValue(col, out var key))
                {
                    col.Visibility = state.DefaultHiddenColumns.Contains(key)
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                }
            }
        }

        if (state.DefaultColumnOrder.Count > 0)
            ApplyColumnSequenceInternal(grid, state, keyMap, state.DefaultColumnOrder, applyVisibility: false);

        RefreshLayoutFlags(grid, state);
        QueueTotalsRefresh(grid);
    }

    public static void OpenColumnsAndRowsDialog(DataGrid? grid, bool initialSelectHiddenRowsTab = false)
    {
        if (grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        EnsureDefaultColumnSnapshot(grid, state);
        SyncRowVisibilityScopeFromStore(grid, state);

        var keyMap = BuildColumnKeyMap(grid);
        var manageCols = GetManageColumnLayout(grid);
        var allowColHiding = GetAllowColumnHiding(grid);
        var allowRowHiding = GetAllowRowHiding(grid);

        var colRows = grid.Columns
            .OrderBy(c => c.DisplayIndex)
            .Select(c =>
            {
                var key = keyMap.ColumnToKey.TryGetValue(c, out var k) ? k : c.Header?.ToString() ?? string.Empty;
                var header = FormatColumnDisplayLabel(c);
                return new GridColumnsAndRowsDialog.ColumnDialogRow
                {
                    Key = key,
                    Header = header,
                    IsFrozen = IsColumnFrozenInGrid(grid, state, c),
                    IsRequired = IsColumnExplicitlyRequired(grid, c),
                    IsVisible = c.Visibility == Visibility.Visible
                };
            })
            .ToList();

        var sourceByKey = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in GetSourceItems(grid))
        {
            var key = UiGridRowKeyResolver.ResolveStableRowKey(item);
            if (!string.IsNullOrWhiteSpace(key) && !sourceByKey.ContainsKey(key))
                sourceByKey[key] = item;
        }

        var hiddenEntries = state.HiddenRowKeys
            .Select(key => new GridColumnsAndRowsDialog.HiddenRowEntry
            {
                Key = key,
                Summary = sourceByKey.TryGetValue(key, out var match)
                    ? UiGridRowKeyResolver.BuildRowSummary(match)
                    : key
            })
            .ToList();

        var dialog = new GridColumnsAndRowsDialog(
            grid,
            colRows,
            hiddenEntries,
            manageCols,
            allowColHiding,
            allowRowHiding,
            state.ShowHiddenRows,
            initialSelectHiddenRowsTab)
        {
            Owner = Window.GetWindow(grid)
        };
        dialog.ShowDialog();
    }

    public static void AppendLayoutAndRowMenuItems(
        ItemsControl menu,
        DataGrid grid,
        DataGridColumn? column,
        bool addSeparatorIfNonEmpty = true,
        bool includeSelectAll = false)
    {
        if (menu is null || grid is null) return;
        Attach(grid);
        if (!States.TryGetValue(grid, out var state)) return;

        EnsureDefaultColumnSnapshot(grid, state);
        SyncRowVisibilityScopeFromStore(grid, state);

        var manageCols = GetManageColumnLayout(grid);
        var allowColHide = GetAllowColumnHiding(grid);
        var allowRowHide = GetAllowRowHiding(grid);
        if (!manageCols && !allowRowHide && !includeSelectAll)
            return;

        if (addSeparatorIfNonEmpty && menu.Items.Count > 0)
            menu.Items.Add(TagMenuItem(new Separator()));

        if (manageCols && column is not null && allowColHide)
        {
            var label = FormatColumnDisplayLabel(column);
            var isVisible = column.Visibility == Visibility.Visible;
            var canToggle = isVisible
                ? (!IsColumnLocked(grid, state, column) && grid.Columns.Count(c => c.Visibility == Visibility.Visible) > 1)
                : true;
            var toggleColItem = new MenuItem
            {
                Header = isVisible ? $"Hide Column '{label}'" : $"Show Column '{label}'",
                IsEnabled = canToggle
            };
            if (!canToggle && isVisible)
                toggleColItem.ToolTip = "This column is frozen or required and cannot be hidden.";
            toggleColItem.Click += (_, _) => TrySetColumnVisibility(grid, column, !isVisible);
            menu.Items.Add(TagMenuItem(toggleColItem));
        }

        if (manageCols || (allowRowHide && state.HiddenRowKeys.Count > 0))
        {
            var dialogItem = new MenuItem
            {
                Header = manageCols ? "Columns & Hidden Rows…" : "Hidden Rows…",
                FontWeight = FontWeights.SemiBold
            };
            dialogItem.Click += (_, _) => OpenColumnsAndRowsDialog(grid);
            menu.Items.Add(TagMenuItem(dialogItem));
        }

        if (manageCols)
        {
            var resetColsItem = new MenuItem { Header = "Reset Column Layout" };
            resetColsItem.Click += (_, _) => ResetColumnLayout(grid);
            menu.Items.Add(TagMenuItem(resetColsItem));
        }

        if (allowRowHide && state.HiddenRowKeys.Count > 0)
        {
            menu.Items.Add(TagMenuItem(new Separator()));
            var matchingCount = GetHiddenCountForCurrentSource(grid, state);
            var displayCount = matchingCount > 0 ? matchingCount : state.HiddenRowKeys.Count;

            var showHiddenItem = new MenuItem
            {
                Header = $"Show Hidden Rows ({displayCount})",
                IsCheckable = true,
                IsChecked = state.ShowHiddenRows
            };
            showHiddenItem.Click += (_, _) => ToggleShowHiddenRows(grid);
            menu.Items.Add(TagMenuItem(showHiddenItem));

            var unhideAllItem = new MenuItem
            {
                Header = $"Unhide All Rows ({displayCount})"
            };
            unhideAllItem.Click += (_, _) => UnhideAllRows(grid);
            menu.Items.Add(TagMenuItem(unhideAllItem));
        }

        if (includeSelectAll)
        {
            menu.Items.Add(TagMenuItem(new Separator()));
            var selectAllItem = new MenuItem { Header = "Select All Visible Rows" };
            selectAllItem.Click += (_, _) =>
            {
                try { grid.SelectAll(); } catch { /* Single-selection grids do not support SelectAll */ }
            };
            menu.Items.Add(TagMenuItem(selectAllItem));
        }
    }

    private static void OnShowTotalsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DataGrid grid) QueueTotalsRefresh(grid);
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

        var state = new GridFilterState();
        state.CommandBinding = new CommandBinding(OpenFilterCommand, OpenFilterExecuted, OpenFilterCanExecute);
        state.ToggleRowVisibilityBinding = new CommandBinding(ToggleRowVisibilityCommand, ToggleRowVisibilityExecuted, ToggleRowVisibilityCanExecute);
        state.OpenGridLayoutMenuBinding = new CommandBinding(OpenGridLayoutMenuCommand, OpenGridLayoutMenuExecuted, OpenGridLayoutMenuCanExecute);
        grid.CommandBindings.Add(state.CommandBinding);
        grid.CommandBindings.Add(state.ToggleRowVisibilityBinding);
        grid.CommandBindings.Add(state.OpenGridLayoutMenuBinding);
        grid.Loaded += Grid_Loaded;
        grid.Unloaded += Grid_Unloaded;
        grid.DataContextChanged += Grid_DataContextChanged;
        grid.CellEditEnding += Grid_CellEditEnding;
        grid.RowEditEnding += Grid_RowEditEnding;
        grid.ColumnReordered += Grid_ColumnReordered;
        grid.LoadingRow += Grid_LoadingRow;
        grid.ContextMenuOpening += Grid_ContextMenuOpening;
        grid.PreviewKeyDown += Grid_PreviewKeyDown;
        grid.Columns.CollectionChanged += state.ColumnsChangedHandler = (_, _) =>
        {
            if (grid.IsLoaded && !state.IsApplyingSavedLayout)
            {
                RefreshLayoutFlags(grid, state);
                QueueTotalsRefresh(grid);
            }
        };
        States.Add(grid, state);
    }

    private static void Detach(DataGrid grid)
    {
        if (!States.TryGetValue(grid, out var state)) return;
        RestoreOriginalViewFilter(state);
        if (state.CommandBinding is not null) grid.CommandBindings.Remove(state.CommandBinding);
        if (state.ToggleRowVisibilityBinding is not null) grid.CommandBindings.Remove(state.ToggleRowVisibilityBinding);
        if (state.OpenGridLayoutMenuBinding is not null) grid.CommandBindings.Remove(state.OpenGridLayoutMenuBinding);
        grid.Loaded -= Grid_Loaded;
        grid.Unloaded -= Grid_Unloaded;
        grid.DataContextChanged -= Grid_DataContextChanged;
        grid.CellEditEnding -= Grid_CellEditEnding;
        grid.RowEditEnding -= Grid_RowEditEnding;
        grid.ColumnReordered -= Grid_ColumnReordered;
        grid.LoadingRow -= Grid_LoadingRow;
        grid.ContextMenuOpening -= Grid_ContextMenuOpening;
        grid.PreviewKeyDown -= Grid_PreviewKeyDown;
        if (state.ColumnsChangedHandler is not null)
        {
            grid.Columns.CollectionChanged -= state.ColumnsChangedHandler;
            state.ColumnsChangedHandler = null;
        }
        UnsubscribeViewCollectionChanged(state);
        Interlocked.Increment(ref state.FilterGeneration);
        state.PreparedMatches = null;
        state.PreparedSource = null;
        States.Remove(grid);
    }

    private static void OnAllowRowHidingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DataGrid grid && States.TryGetValue(grid, out var state))
        {
            UpdateRealizedRowStates(grid, state);
            if (grid.IsLoaded)
            {
                ApplyFilters(grid, state);
                RefreshLayoutFlags(grid, state);
            }
        }
    }

    private static void Grid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is DataGrid grid && States.TryGetValue(grid, out var state))
        {
            state.OwningTabControl = FindOwningTabControl(grid);
            EnsureDefaultColumnSnapshot(grid, state);
            ApplySavedColumnLayoutIfEnabled(grid, state);
            SyncRowVisibilityScopeFromStore(grid, state);
            BindView(grid, state);
            RefreshLayoutFlags(grid, state);
            UpdateRealizedRowStates(grid, state);
        }
    }

    private static void Grid_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;

        PersistFilters(grid, state);
        Interlocked.Increment(ref state.TotalsGeneration);

        // R8 Repair 8 inner-tab safety bar: a normal WPF TabControl selection unloads
        // the outgoing DataGrid even though the owning module remains loaded. Do not tear
        // down and immediately rebuild the same ICollectionView/filter state in that case.
        // When the whole module closes, the TabControl is no longer loaded and the normal
        // cleanup path still restores the page-owned filter and removes subscriptions.
        if (state.OwningTabControl?.TryGetTarget(out var owner) == true && owner.IsLoaded && owner.IsVisible)
            return;

        RestoreOriginalViewFilter(state);
        state.OwningTabControl = null;
    }

    private static void Grid_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is DataGrid grid && States.TryGetValue(grid, out var state))
        {
            SyncRowVisibilityScopeFromStore(grid, state);
            BindView(grid, state);
            RefreshLayoutFlags(grid, state);
            UpdateRealizedRowStates(grid, state);
        }
    }

    private static void Grid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        InvalidateSearchProjection(e.Row.Item);
        QueueFilterOrTotalsRefresh(sender as DataGrid);
    }

    private static void Grid_RowEditEnding(object? sender, DataGridRowEditEndingEventArgs e)
    {
        InvalidateSearchProjection(e.Row.Item);
        QueueFilterOrTotalsRefresh(sender as DataGrid);
    }

    private static void QueueFilterOrTotalsRefresh(DataGrid? grid)
    {
        if (grid is null) return;
        _ = grid.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!States.TryGetValue(grid, out var state)) return;
            if (state.Filters.Count > 0 || state.SearchTerms.Count > 0) ApplyFilters(grid, state);
            else QueueTotalsRefresh(grid);
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private static void QueueTotalsRefresh(DataGrid? grid)
    {
        if (grid is null || !States.TryGetValue(grid, out var state)) return;
        var generation = Interlocked.Increment(ref state.TotalsGeneration);

        // R8 R6 navigation safety bar: DataGrid Loaded/Unloaded and ReplaceRange can fire
        // several times while the user is rapidly switching modules or inner tabs. Header
        // totals are presentation-only, so coalesce that burst and calculate only for the
        // grid that is still loaded after the UI settles. The exact total rules are retained.
        _ = Task.Run(async () =>
        {
            await Task.Delay(120).ConfigureAwait(false);
            if (generation != Volatile.Read(ref state.TotalsGeneration)) return;
            _ = grid.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation != Volatile.Read(ref state.TotalsGeneration) ||
                    !States.TryGetValue(grid, out var current) || !ReferenceEquals(current, state) ||
                    !grid.IsLoaded) return;
                UpdateHeaderTotals(grid, state, generation);
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        });
    }

    private static void OpenFilterCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = false;
        if (sender is not DataGrid grid || e.Parameter is not DataGridColumnHeader header)
            return;

        // WPF can query a header command while a virtualized/recycled header has not yet
        // been associated with its DataGridColumn. Treat that transient state as
        // non-filterable instead of dereferencing a null Column during command requery.
        var column = header.Column;
        if (column is null)
        {
            e.Handled = true;
            return;
        }

        e.CanExecute = GetPropertyPath(column).Length > 0 && GetView(grid)?.CanFilter == true;
        e.Handled = true;
    }

    private static void OpenFilterExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (sender is not DataGrid grid || e.Parameter is not DataGridColumnHeader header) return;
        if (!States.TryGetValue(grid, out var state)) return;

        var column = header.Column;
        if (column is null) return;

        BindView(grid, state);
        var path = GetPropertyPath(column);
        if (path.Length == 0 || state.View?.CanFilter != true) return;

        var values = GetSourceItems(grid)
            .Select(item => new ValueRow(item, ReadPath(item, path)))
            .ToArray();

        var menu = BuildMenu(grid, state, column, path, values);
        var filterButton = FindFilterButton(header);
        menu.PlacementTarget = filterButton is not null ? (UIElement)filterButton : header;
        menu.Placement = PlacementMode.Bottom;
        menu.MaxHeight = 560;
        menu.MaxWidth = 600;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static ContextMenu BuildMenu(
        DataGrid grid,
        GridFilterState state,
        DataGridColumn column,
        string path,
        IReadOnlyList<ValueRow> rows)
    {
        var menu = new ContextMenu();
        var label = column.Header?.ToString()?.Trim() ?? path;

        var sortAscending = new MenuItem { Header = "Sort ascending" };
        sortAscending.Click += (_, _) => ApplySort(grid, state, path, ListSortDirection.Ascending);
        menu.Items.Add(sortAscending);
        var sortDescending = new MenuItem { Header = "Sort descending" };
        sortDescending.Click += (_, _) => ApplySort(grid, state, path, ListSortDirection.Descending);
        menu.Items.Add(sortDescending);
        var clearSort = new MenuItem { Header = "Clear sort" };
        clearSort.Click += (_, _) => { if (state.View?.CanSort == true) { state.View.SortDescriptions.Clear(); foreach (var gridColumn in grid.Columns) gridColumn.SortDirection = null; SafeRefreshView(grid, state.View); } };
        menu.Items.Add(clearSort);
        var clearAllSortAndFilters = new MenuItem { Header = "Clear all sort & filters", FontWeight = FontWeights.SemiBold };
        clearAllSortAndFilters.Click += (_, _) => ClearAllSortAndFilters(grid);
        menu.Items.Add(clearAllSortAndFilters);

        if (GetManageColumnLayout(grid) || (GetAllowRowHiding(grid) && GetHiddenRowCount(grid) > 0))
        {
            var layoutSubMenu = new MenuItem { Header = "Columns & Hidden Rows" };
            AppendLayoutAndRowMenuItems(layoutSubMenu, grid, column);
            if (layoutSubMenu.Items.Count > 0)
                menu.Items.Add(layoutSubMenu);
        }

        menu.Items.Add(new Separator());

        var chooseValues = new MenuItem { Header = "Choose Values…", FontWeight = FontWeights.SemiBold };
        chooseValues.Click += (_, _) =>
        {
            var options = rows.GroupBy(row => IsBlank(row.Value) ? "(Blanks)" : FormatValue(row.Value), StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(group => (group.Key, group.Count())).ToArray();
            var initialSelected = state.Filters.TryGetValue(column, out var activeFilter) &&
                                  activeFilter.Kind == FilterKind.Multi
                ? activeFilter.SelectedValues
                : null;
            var window = new ColumnValueFilterWindow(label, options, initialSelected) { Owner = Window.GetWindow(grid) };
            if (window.ShowDialog() != true) return;
            if (window.SelectedValues.Count == options.Length) state.Filters.Remove(column);
            else state.Filters[column] = ColumnFilter.Multi(path, window.SelectedValues);
            ApplyFilters(grid, state);
        };
        menu.Items.Add(chooseValues);

        var advanced = new MenuItem { Header = "Search / Advanced Filter…", FontWeight = FontWeights.SemiBold };
        advanced.Click += (_, _) =>
        {
            var window = new AdvancedColumnFilterWindow(label) { Owner = Window.GetWindow(grid) };
            if (window.ShowDialog() != true) return;
            if (window.ClearRequested) state.Filters.Remove(column);
            else state.Filters[column] = ColumnFilter.Advanced(path, window.FilterOperator, window.Value1, window.Value2);
            ApplyFilters(grid, state);
        };
        menu.Items.Add(advanced);
        var nonBlanksItem = new MenuItem { Header = "(Non-Blanks)" };
        nonBlanksItem.Click += (_, _) => { state.Filters[column] = ColumnFilter.NonBlank(path); ApplyFilters(grid, state); };
        menu.Items.Add(nonBlanksItem);
        menu.Items.Add(new Separator());

        var clearThis = new MenuItem { Header = $"All {label}", FontWeight = FontWeights.SemiBold };
        clearThis.Click += (_, _) =>
        {
            state.Filters.Remove(column);
            ApplyFilters(grid, state);
        };
        menu.Items.Add(clearThis);

        if (state.Filters.Count > 0)
        {
            var clearAll = new MenuItem { Header = "Clear all column filters" };
            clearAll.Click += (_, _) =>
            {
                state.Filters.Clear();
                ApplyFilters(grid, state);
            };
            menu.Items.Add(clearAll);
        }
        menu.Items.Add(new Separator());

        var nonBlank = rows.Where(row => !IsBlank(row.Value)).ToArray();
        if (rows.Any(row => IsBlank(row.Value)))
        {
            var blanks = new MenuItem { Header = "(Blanks)" };
            blanks.Click += (_, _) =>
            {
                state.Filters[column] = ColumnFilter.Blank(path);
                ApplyFilters(grid, state);
            };
            menu.Items.Add(blanks);
            if (nonBlank.Length > 0) menu.Items.Add(new Separator());
        }

        if (TryBuildDateRows(nonBlank, out var dateRows))
        {
            AddDateMenus(menu, grid, state, column, path, dateRows);
            return menu;
        }

        if (TryBuildNumericRows(nonBlank, out var numericRows))
        {
            foreach (var group in numericRows.GroupBy(item => item.Number).OrderBy(group => group.Key))
            {
                var sample = group.First().Raw;
                var item = new MenuItem
                {
                    Header = $"{FormatValue(sample)}  ({group.Count():N0})",
                    ToolTip = FormatValue(sample)
                };
                item.Click += (_, _) =>
                {
                    state.Filters[column] = ColumnFilter.Exact(path, sample);
                    ApplyFilters(grid, state);
                };
                menu.Items.Add(item);
            }
            return menu;
        }

        foreach (var group in nonBlank
                     .GroupBy(row => FormatValue(row.Value), StringComparer.CurrentCultureIgnoreCase)
                     .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var sample = group.First().Value;
            var full = group.Key;
            var display = full.Length > 110 ? full[..110] + "…" : full;
            var item = new MenuItem { Header = $"{display}  ({group.Count():N0})", ToolTip = full };
            item.Click += (_, _) =>
            {
                state.Filters[column] = ColumnFilter.Exact(path, sample);
                ApplyFilters(grid, state);
            };
            menu.Items.Add(item);
        }

        return menu;
    }

    private static void AddDateMenus(
        ContextMenu menu,
        DataGrid grid,
        GridFilterState state,
        DataGridColumn column,
        string path,
        IReadOnlyList<DateValueRow> rows)
    {
        foreach (var yearGroup in rows.GroupBy(row => row.Date.Year).OrderByDescending(group => group.Key))
        {
            var yearMenu = new MenuItem { Header = $"{yearGroup.Key}  ({yearGroup.Count():N0})" };
            var allYear = new MenuItem { Header = $"All {yearGroup.Key}" };
            allYear.Click += (_, _) =>
            {
                var start = new DateTime(yearGroup.Key, 1, 1);
                state.Filters[column] = ColumnFilter.DateRange(path, start, start.AddYears(1));
                ApplyFilters(grid, state);
            };
            yearMenu.Items.Add(allYear);
            yearMenu.Items.Add(new Separator());

            foreach (var monthGroup in yearGroup.GroupBy(row => row.Date.Month).OrderBy(group => group.Key))
            {
                var monthName = CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(monthGroup.Key);
                var monthMenu = new MenuItem { Header = $"{monthName}  ({monthGroup.Count():N0})" };
                var allMonth = new MenuItem { Header = $"All {monthName} {yearGroup.Key}" };
                allMonth.Click += (_, _) =>
                {
                    var start = new DateTime(yearGroup.Key, monthGroup.Key, 1);
                    state.Filters[column] = ColumnFilter.DateRange(path, start, start.AddMonths(1));
                    ApplyFilters(grid, state);
                };
                monthMenu.Items.Add(allMonth);
                monthMenu.Items.Add(new Separator());

                foreach (var dateGroup in monthGroup.GroupBy(row => row.Date.Date).OrderBy(group => group.Key))
                {
                    var date = dateGroup.Key;
                    var dateItem = new MenuItem { Header = $"{date:dd.MM.yyyy}  ({dateGroup.Count():N0})" };
                    dateItem.Click += (_, _) =>
                    {
                        state.Filters[column] = ColumnFilter.DateRange(path, date, date.AddDays(1));
                        ApplyFilters(grid, state);
                    };
                    monthMenu.Items.Add(dateItem);
                }
                yearMenu.Items.Add(monthMenu);
            }
            menu.Items.Add(yearMenu);
        }
    }

    private static void ApplySort(DataGrid? grid, GridFilterState state, string path, ListSortDirection direction)
    {
        if (state.View?.CanSort != true || string.IsNullOrWhiteSpace(path)) return;
        state.View.SortDescriptions.Clear();
        state.View.SortDescriptions.Add(new SortDescription(path, direction));
        SafeRefreshView(grid, state.View);
    }

    private static void SafeRefreshView(DataGrid? grid, ICollectionView view)
    {
        if (grid is not null)
        {
            try
            {
                grid.CommitEdit(DataGridEditingUnit.Cell, true);
                grid.CommitEdit(DataGridEditingUnit.Row, true);
            }
            catch
            {
                // Ignore commit rejections when no edit is active.
            }
        }

        if (view is IEditableCollectionView editable)
        {
            if (editable.IsEditingItem) { try { editable.CommitEdit(); } catch { } }
            if (editable.IsAddingNew) { try { editable.CommitNew(); } catch { } }
        }

        view.Refresh();
    }

    private static void ApplyFilters(DataGrid grid, GridFilterState state)
    {
        BindView(grid, state);
        var view = state.View;
        if (view?.CanFilter != true) return;
        PersistFilters(grid, state);

        var allowRowHiding = GetAllowRowHiding(grid);
        var showHiddenRows = state.ShowHiddenRows;
        var hiddenKeysSnapshot = allowRowHiding && !showHiddenRows && state.HiddenRowKeys.Count > 0
            ? new HashSet<string>(state.HiddenRowKeys, StringComparer.OrdinalIgnoreCase)
            : null;

        // Fast synchronous path when no column/search filters are active:
        // row hiding/unhiding applies immediately on the same frame and recalculates totals.
        if (state.Filters.Count == 0 && state.SearchTerms.Count == 0)
        {
            Interlocked.Increment(ref state.FilterGeneration);
            state.PreparedMatches = null;
            state.PreparedSource = null;
            if (hiddenKeysSnapshot is null)
            {
                view.Filter = state.OriginalFilter;
            }
            else
            {
                view.Filter = item =>
                {
                    if (state.OriginalFilter is not null && !state.OriginalFilter(item)) return false;
                    return !IsHiddenByRowSnapshot(item, hiddenKeysSnapshot);
                };
            }
            SafeRefreshView(grid, view);
            QueueTotalsRefresh(grid);
            return;
        }

        // Completion 61: capture only row references on the dispatcher, then perform the
        // expensive column/date/numeric/global-search evaluation on a worker. The WPF
        // ICollectionView receives an O(1) membership predicate when that result is ready.
        var rows = GetSourceItems(grid).ToArray();
        var filters = state.Filters.Values.ToArray();
        var terms = state.SearchTerms.ToArray();
        var aliases = state.FieldAliases.ToArray();
        var defaultDatePath = state.DefaultDatePath;
        var generation = Interlocked.Increment(ref state.FilterGeneration);

        var context = new GridFilterState { DefaultDatePath = defaultDatePath };
        context.SearchTerms.AddRange(terms);
        foreach (var pair in aliases) context.FieldAliases[pair.Key] = pair.Value;

        _ = Task.Run(() =>
        {
            var matched = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var source = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var item in rows)
            {
                source.Add(item);
                if (hiddenKeysSnapshot is not null && IsHiddenByRowSnapshot(item, hiddenKeysSnapshot)) continue;
                if (!filters.All(filter => filter.Matches(ReadPath(item, filter.Path)))) continue;
                if (!MatchesGlobalSearch(item, context)) continue;
                matched.Add(item);
            }
            return (Matched: matched, Source: source);
        }).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully || generation != Volatile.Read(ref state.FilterGeneration)) return;
            _ = grid.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation != Volatile.Read(ref state.FilterGeneration) ||
                    !States.TryGetValue(grid, out var current) || !ReferenceEquals(current, state) ||
                    state.View?.CanFilter != true || !ReferenceEquals(state.View, view)) return;

                state.PreparedMatches = task.Result.Matched;
                state.PreparedSource = task.Result.Source;
                state.View.Filter = item =>
                {
                    if (state.OriginalFilter is not null && !state.OriginalFilter(item)) return false;
                    if (hiddenKeysSnapshot is not null && IsHiddenByRowSnapshot(item, hiddenKeysSnapshot)) return false;
                    if (state.PreparedMatches?.Contains(item) == true) return true;
                    // A row added after the worker captured its snapshot is evaluated once
                    // until the next filter generation instead of being incorrectly hidden.
                    if (state.PreparedSource?.Contains(item) != true)
                    {
                        if (!filters.All(filter => filter.Matches(ReadPath(item, filter.Path)))) return false;
                        return MatchesGlobalSearch(item, context);
                    }
                    return false;
                };
                SafeRefreshView(grid, state.View);
                QueueTotalsRefresh(grid);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private static void BindView(DataGrid grid, GridFilterState state)
    {
        var view = GetView(grid);
        if (view is null) return;
        if (ReferenceEquals(view, state.View))
        {
            // A cached inner tab is returning to the same live collection view. If no
            // collection/column shape changed while hidden, its totals and filter state
            // are already current and no rebuild is required.
            if (state.LastTotalsCollectionVersion != Volatile.Read(ref state.CollectionVersion) ||
                state.LastTotalsColumnCount != grid.Columns.Count)
                QueueTotalsRefresh(grid);
            return;
        }
        RestoreOriginalViewFilter(state);
        state.View = view;
        state.OriginalFilter = view.CanFilter ? view.Filter : null;
        state.CollectionVersion = 0;
        state.LastTotalsCollectionVersion = -1;
        state.LastTotalsColumnCount = -1;
        SubscribeViewCollectionChanged(grid, state, view);
        RestorePersistedFilters(grid, state);
        if ((state.Filters.Count > 0 || state.SearchTerms.Count > 0 ||
             (GetAllowRowHiding(grid) && !state.ShowHiddenRows && state.HiddenRowKeys.Count > 0)) &&
            view.CanFilter)
        {
            ApplyFilters(grid, state);
        }
        else
        {
            QueueTotalsRefresh(grid);
        }
    }

    private static void SubscribeViewCollectionChanged(DataGrid grid, GridFilterState state, ICollectionView view)
    {
        UnsubscribeViewCollectionChanged(state);
        if (view is not INotifyCollectionChanged notify) return;
        NotifyCollectionChangedEventHandler handler = (_, _) =>
        {
            Interlocked.Increment(ref state.CollectionVersion);
            if (grid.IsLoaded)
            {
                RefreshLayoutFlags(grid, state);
                UpdateRealizedRowStates(grid, state);
                QueueTotalsRefresh(grid);
            }
            else
            {
                Interlocked.Increment(ref state.TotalsGeneration);
            }
        };
        notify.CollectionChanged += handler;
        state.CollectionChangedSource = notify;
        state.CollectionChangedHandler = handler;
    }

    private static void UnsubscribeViewCollectionChanged(GridFilterState state)
    {
        if (state.CollectionChangedSource is not null && state.CollectionChangedHandler is not null)
            state.CollectionChangedSource.CollectionChanged -= state.CollectionChangedHandler;
        state.CollectionChangedSource = null;
        state.CollectionChangedHandler = null;
    }

    private static void UpdateHeaderTotals(DataGrid grid, GridFilterState state, int generation)
    {
        if (!grid.IsLoaded || state.View is null) return;
        var collectionVersion = Volatile.Read(ref state.CollectionVersion);
        if (!GetShowTotals(grid))
        {
            foreach (var column in grid.Columns) SetTotalText(column, string.Empty);
            NotifyHeaderTotalsChanged(grid);
            state.LastTotalsCollectionVersion = collectionVersion;
            state.LastTotalsColumnCount = grid.Columns.Count;
            return;
        }

        // Capture only UI-owned column metadata and row references on the dispatcher.
        // Numeric reflection/summing runs on a worker, matching the existing background
        // filtering contract and keeping tab/module input responsive.
        var rows = state.View.Cast<object>().Where(IsRealItem).ToArray();
        var plans = grid.Columns.Select(column => new TotalColumnPlan(
            column,
            column.Visibility == Visibility.Visible && !GetExcludeFromTotals(column)
                ? GetTotalCandidatePaths(column)
                : Array.Empty<string>()))
            .ToArray();

        _ = Task.Run(() =>
        {
            var results = new string[plans.Length];
            for (var i = 0; i < plans.Length; i++)
            {
                var text = string.Empty;
                foreach (var path in plans[i].CandidatePaths)
                {
                    if (!IsAllowedPurchaseTotal(rows, path)) continue;
                    if (TrySumPurchaseInvoiceLevel(rows, path, out var total) ||
                        TrySumVisibleRows(rows, path, out total))
                    {
                        text = FormatHeaderTotal(total);
                        break;
                    }
                }
                results[i] = text;
            }
            return results;
        }).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully ||
                generation != Volatile.Read(ref state.TotalsGeneration) ||
                collectionVersion != Volatile.Read(ref state.CollectionVersion)) return;
            _ = grid.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation != Volatile.Read(ref state.TotalsGeneration) ||
                    collectionVersion != Volatile.Read(ref state.CollectionVersion) ||
                    !States.TryGetValue(grid, out var current) || !ReferenceEquals(current, state) ||
                    !grid.IsLoaded) return;
                for (var i = 0; i < plans.Length; i++) SetTotalText(plans[i].Column, task.Result[i]);
                NotifyHeaderTotalsChanged(grid);
                state.LastTotalsCollectionVersion = collectionVersion;
                state.LastTotalsColumnCount = plans.Length;
            }), System.Windows.Threading.DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private static void NotifyHeaderTotalsChanged(DataGrid grid)
    {
        SetTotalsVersion(grid, unchecked(GetTotalsVersion(grid) + 1));
        FindVisualDescendant<DataGridColumnHeadersPresenter>(grid)?.InvalidateMeasure();
    }

    private static T? FindVisualDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindVisualDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static WeakReference<TabControl>? FindOwningTabControl(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current is not null)
        {
            if (current is TabControl tabs) return new WeakReference<TabControl>(tabs);
            var visualParent = current is Visual ? VisualTreeHelper.GetParent(current) : null;
            current = visualParent ?? LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private static string[] GetTotalCandidatePaths(DataGridColumn column)
    {
        var paths = new List<string>(3);
        static void Add(List<string> target, string? value)
        {
            var path = (value ?? string.Empty).Trim();
            if (path.Length > 0 && !target.Contains(path, StringComparer.OrdinalIgnoreCase)) target.Add(path);
        }

        Add(paths, GetTotalPath(column));
        if (column is DataGridBoundColumn bound && bound.Binding is Binding binding) Add(paths, binding.Path?.Path);
        Add(paths, column.SortMemberPath);
        return paths.ToArray();
    }

    private static bool TrySumDisplayedColumn(IReadOnlyCollection<object> rows, DataGridColumn column, out decimal total)
    {
        total = 0m;

        // Purchase grids declare their monetary total path explicitly on the same
        // DataGridColumn. This removes every display-index/header-order dependency:
        // reordering, hiding, freezing or horizontal scrolling can never move a total
        // under a neighbouring heading.
        var explicitPath = GetTotalPath(column).Trim();
        if (explicitPath.Length > 0)
        {
            return IsAllowedPurchaseTotal(rows, explicitPath) &&
                   IsAllowedSalesTotal(rows, explicitPath) &&
                   (TrySumPurchaseInvoiceLevel(rows, explicitPath, out total) ||
                    TrySumSalesInvoiceLevel(rows, explicitPath, out total) ||
                    TrySumVisibleRows(rows, explicitPath, out total));
        }

        // A total belongs to the value actually displayed by this column. SortMemberPath can
        // legitimately point at a different backing property, so never use it ahead of the
        // bound value. It is only a fallback for formatted display text (for example
        // OpeningBalanceText -> OpeningBalance) and template columns.
        if (column is DataGridBoundColumn bound && bound.Binding is Binding binding &&
            binding.Path?.Path is { Length: > 0 } boundPath)
        {
            var path = boundPath.Trim();
            if (IsAllowedPurchaseTotal(rows, path) &&
                IsAllowedSalesTotal(rows, path) &&
                (TrySumPurchaseInvoiceLevel(rows, path, out total) ||
                 TrySumSalesInvoiceLevel(rows, path, out total) ||
                 TrySumVisibleRows(rows, path, out total)))
                return true;
        }

        var sortPath = column.SortMemberPath?.Trim() ?? string.Empty;
        if (sortPath.Length > 0 &&
            IsAllowedPurchaseTotal(rows, sortPath) &&
            IsAllowedSalesTotal(rows, sortPath) &&
            (TrySumPurchaseInvoiceLevel(rows, sortPath, out total) ||
             TrySumSalesInvoiceLevel(rows, sortPath, out total) ||
             TrySumVisibleRows(rows, sortPath, out total)))
            return true;

        total = 0m;
        return false;
    }

    private static readonly HashSet<string> PurchaseInvoiceLevelTotalPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(PurchaseImportRecord.SourceDocumentValue),
        nameof(PurchaseImportRecord.DocumentValue),
        nameof(PurchaseImportRecord.TwoBInvoiceValue),
        nameof(PurchaseImportRecord.TwoBTaxableValue),
        nameof(PurchaseImportRecord.TwoBIgst),
        nameof(PurchaseImportRecord.TwoBCgst),
        nameof(PurchaseImportRecord.TwoBSgst),
        nameof(PurchaseImportRecord.DifferenceInvoiceValue),
        nameof(PurchaseImportRecord.DifferenceTaxableValue),
        nameof(PurchaseImportRecord.DifferenceIgst),
        nameof(PurchaseImportRecord.DifferenceCgst),
        nameof(PurchaseImportRecord.DifferenceSgst)
    };

    private static readonly HashSet<string> PurchaseMonetaryTotalPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(PurchaseImportRecord.SourceDocumentValue),
        nameof(PurchaseImportRecord.DocumentValue),
        nameof(PurchaseImportRecord.TaxableValue),
        nameof(PurchaseImportRecord.Igst),
        nameof(PurchaseImportRecord.Cgst),
        nameof(PurchaseImportRecord.Sgst),
        nameof(PurchaseImportRecord.Cess),
        nameof(PurchaseImportRecord.RoundOff),
        nameof(PurchaseImportRecord.ActualQuantity),
        nameof(PurchaseImportRecord.BilledQuantity),
        nameof(PurchaseImportRecord.ItemAmount),
        nameof(PurchaseImportRecord.PostTaxDiscount),
        nameof(PurchaseImportRecord.TwoBInvoiceValue),
        nameof(PurchaseImportRecord.TwoBTaxableValue),
        nameof(PurchaseImportRecord.TwoBIgst),
        nameof(PurchaseImportRecord.TwoBCgst),
        nameof(PurchaseImportRecord.TwoBSgst),
        nameof(PurchaseImportRecord.DifferenceInvoiceValue),
        nameof(PurchaseImportRecord.DifferenceTaxableValue),
        nameof(PurchaseImportRecord.DifferenceIgst),
        nameof(PurchaseImportRecord.DifferenceCgst),
        nameof(PurchaseImportRecord.DifferenceSgst)
    };

    private static readonly HashSet<string> SalesInvoiceLevelTotalPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(SalesImportRecord.DocumentValue)
    };

    private static readonly HashSet<string> SalesMonetaryTotalPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(SalesImportRecord.DocumentValue),
        nameof(SalesImportRecord.TaxableValue),
        nameof(SalesImportRecord.Igst),
        nameof(SalesImportRecord.Cgst),
        nameof(SalesImportRecord.Sgst),
        nameof(SalesImportRecord.Cess),
        nameof(SalesImportRecord.RoundOff),
        nameof(SalesImportRecord.ActualQuantity),
        nameof(SalesImportRecord.BilledQuantity),
        nameof(SalesImportRecord.ItemAmount),
        nameof(SalesImportRecord.AccountingAmount),
        nameof(SalesImportRecord.DiscountAmount)
    };

    private static bool IsPurchaseGridRows(IReadOnlyCollection<object> rows) =>
        rows.Count > 0 && rows.All(row => row is PurchaseImportRecord);

    private static bool IsSalesGridRows(IReadOnlyCollection<object> rows) =>
        rows.Count > 0 && rows.All(row => row is SalesImportRecord);

    private static bool IsAllowedPurchaseTotal(IReadOnlyCollection<object> rows, string path) =>
        !IsPurchaseGridRows(rows) || PurchaseMonetaryTotalPaths.Contains(path);

    private static bool IsAllowedSalesTotal(IReadOnlyCollection<object> rows, string path) =>
        !IsSalesGridRows(rows) || SalesMonetaryTotalPaths.Contains(path);

    private static bool TrySumSalesInvoiceLevel(
        IReadOnlyCollection<object> rows,
        string path,
        out decimal total)
    {
        total = 0m;
        if (!SalesInvoiceLevelTotalPaths.Contains(path) ||
            rows.Count == 0 ||
            rows.Any(row => row is not SalesImportRecord))
            return false;

        var any = false;
        foreach (var group in rows
                     .Cast<SalesImportRecord>()
                     .GroupBy(BuildSalesDocumentTotalKey, StringComparer.OrdinalIgnoreCase))
        {
            var value = ReadPath(group.First(), path);
            if (value is null) continue;
            try
            {
                if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
                {
                    total += Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    any = true;
                }
            }
            catch
            {
                total = 0m;
                return false;
            }
        }

        total = Math.Round(total, 2, MidpointRounding.AwayFromZero);
        return any;
    }

    private static string BuildSalesDocumentTotalKey(SalesImportRecord row) =>
        string.Join(
            "\u001f",
            (row.ClientGstin ?? string.Empty).Trim(),
            (row.CustomerGstin ?? string.Empty).Trim(),
            (row.CustomerName ?? string.Empty).Trim(),
            (row.DocumentType ?? string.Empty).Trim(),
            (row.DocumentNumber ?? string.Empty).Trim(),
            row.DocumentDate?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? string.Empty);

    private static bool TrySumPurchaseInvoiceLevel(
        IReadOnlyCollection<object> rows,
        string path,
        out decimal total)
    {
        total = 0m;
        if (!PurchaseInvoiceLevelTotalPaths.Contains(path) ||
            rows.Count == 0 ||
            rows.Any(row => row is not PurchaseImportRecord))
            return false;

        var any = false;
        foreach (var group in rows
                     .Cast<PurchaseImportRecord>()
                     .GroupBy(BuildPurchaseDocumentTotalKey, StringComparer.OrdinalIgnoreCase))
        {
            var value = ReadPath(group.First(), path);
            if (value is null) continue;
            try
            {
                if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
                {
                    total += Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    any = true;
                }
            }
            catch
            {
                total = 0m;
                return false;
            }
        }

        total = Math.Round(total, 2, MidpointRounding.AwayFromZero);
        return any;
    }

    private static string BuildPurchaseDocumentTotalKey(PurchaseImportRecord row)
    {
        var source = !string.IsNullOrWhiteSpace(row.Source2APath)
            ? row.Source2APath
            : row.Source2BPath;
        return string.Join(
            "\u001f",
            (source ?? string.Empty).Trim(),
            (row.SupplierGstin ?? string.Empty).Trim(),
            (row.DocumentType ?? string.Empty).Trim(),
            (row.DocumentNumber ?? string.Empty).Trim(),
            row.DocumentDate?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? string.Empty,
            (row.OriginalDocumentNumber ?? string.Empty).Trim(),
            row.OriginalDocumentDate?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static bool MatchesGlobalSearch(object item, GridFilterState state)
    {
        if (state.SearchTerms.Count == 0) return true;
        return state.SearchTerms.All(term => MatchesSearchCommand(item, term, state));
    }

    private static bool MatchesSearchCommand(object item, string rawTerm, GridFilterState state)
    {
        var term = (rawTerm ?? string.Empty).Trim();
        if (term.Length == 0) return true;
        if (TryParseSortCommand(term, state, out _, out _)) return true;

        if (TryParseMonthRange(term, out var startMonth, out var endMonth) &&
            state.DefaultDatePath.Length > 0)
        {
            return MatchesMonthRange(ReadPath(item, state.DefaultDatePath), startMonth, endMonth);
        }

        if (TryParseNumericFieldCommand(term, state, out var numericPath, out var op, out var number))
            return TryReadDecimal(ReadPath(item, numericPath), out var actual) && CompareNumber(actual, op, number);

        if (TrySplitFieldQuery(term, state, out var fieldPath, out var query))
        {
            var value = ReadPath(item, fieldPath);
            if (TryParseMonthRange(query, out startMonth, out endMonth))
                return MatchesMonthRange(value, startMonth, endMonth);
            if (TryParseDateRange(query, out var startDate, out var endDate))
                return TryReadDate(value, out var actualDate) && actualDate.Date >= startDate.Date && actualDate.Date <= endDate.Date;
            if (TryReadDate(value, out var actualFieldDate))
                return FlexibleFilterMatcher.MatchesDate(actualFieldDate, query);
            if (FlexibleFilterMatcher.TryExtractAmountQuery(query, out _, out _) && TryReadDecimal(value, out var valueNumber))
                return FlexibleFilterMatcher.MatchesAmount(valueNumber, query);
            return FormatValue(value).Contains(query, StringComparison.CurrentCultureIgnoreCase);
        }

        if (TryParseQueryDate(term, out var dateTerm) && state.DefaultDatePath.Length > 0)
            return TryReadDate(ReadPath(item, state.DefaultDatePath), out var rowDate) && rowDate.Date == dateTerm.Date;

        // Plain numbers and flexible dates (e.g. 1000000 -> 1,000,000.00; 5-11-25 -> 05.11.2025)
        // must match typed column values rather than only strict pre-formatted strings.
        if (term.IndexOfAny(['.', '-', '/']) >= 0)
        {
            foreach (var property in GetSearchableProperties(item.GetType()))
            {
                object? value;
                try { value = property.GetValue(item); }
                catch { continue; }
                if (TryConvertDate(value, out var propDate) && FlexibleFilterMatcher.MatchesDate(propDate, term))
                    return true;
            }
        }

        if (FlexibleFilterMatcher.TryExtractAmountQuery(term, out _, out _))
        {
            foreach (var property in GetSearchableProperties(item.GetType()))
            {
                object? value;
                try { value = property.GetValue(item); }
                catch { continue; }
                if (TryReadDecimal(value, out var numberValue) && FlexibleFilterMatcher.MatchesAmount(numberValue, term))
                    return true;
            }
        }

        var values = GetSearchablePropertyValues(item);
        return values.Any(value => value.Contains(term, StringComparison.CurrentCultureIgnoreCase));
    }

    private static void RebuildSearchFieldAliases(DataGrid grid, GridFilterState state)
    {
        state.FieldAliases.Clear();
        foreach (var column in grid.Columns)
        {
            var path = GetDisplayedPropertyPath(column);
            if (path.Length == 0) continue;
            AddSearchAlias(state, path, path);
            var header = column.Header?.ToString()?.Trim() ?? string.Empty;
            if (header.Length > 0) AddSearchAlias(state, header, path);
        }
    }

    private static void AddSearchAlias(GridFilterState state, string alias, string path)
    {
        var key = alias.Trim();
        if (key.Length == 0 || path.Length == 0) return;
        state.FieldAliases[key] = path;
        state.FieldAliases[NormalizeFieldName(key)] = path;
    }

    private static string GetDisplayedPropertyPath(DataGridColumn column)
    {
        if (column is DataGridBoundColumn { Binding: Binding binding } &&
            binding.Path?.Path is { Length: > 0 } path)
            return path.Trim();
        return (column.SortMemberPath ?? string.Empty).Trim();
    }

    private static string NormalizeFieldName(string value) =>
        Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), "[^a-z0-9]+", string.Empty);

    private static bool TryResolveField(GridFilterState state, string field, out string path)
    {
        field = (field ?? string.Empty).Trim();
        if (state.FieldAliases.TryGetValue(field, out var exactPath))
        {
            path = exactPath;
            return true;
        }

        var normalized = NormalizeFieldName(field);
        if (state.FieldAliases.TryGetValue(normalized, out var normalizedPath))
        {
            path = normalizedPath;
            return true;
        }

        path = string.Empty;
        return false;
    }

    private static bool TrySplitFieldQuery(string term, GridFilterState state, out string path, out string query)
    {
        foreach (var alias in state.FieldAliases.Keys
                     .Where(key => key.Any(char.IsLetter) && key.Contains(' '))
                     .OrderByDescending(key => key.Length))
        {
            if (!term.StartsWith(alias + " ", StringComparison.CurrentCultureIgnoreCase)) continue;
            if (!TryResolveField(state, alias, out path)) continue;
            query = term[(alias.Length + 1)..].Trim();
            return query.Length > 0;
        }

        // Also allow property-like/single-word headers: "supplier taluka", "cgst 1000".
        var firstSpace = term.IndexOf(' ');
        if (firstSpace > 0 && TryResolveField(state, term[..firstSpace], out path))
        {
            query = term[(firstSpace + 1)..].Trim();
            return query.Length > 0;
        }

        path = query = string.Empty;
        return false;
    }

    private static bool TryParseNumericFieldCommand(
        string term,
        GridFilterState state,
        out string path,
        out string op,
        out decimal number)
    {
        path = op = string.Empty;
        number = 0m;
        var match = Regex.Match(
            term,
            @"^(?<op>>=|<=|==|!=|<>|>|<|=|≥|≤)\s*(?<number>[-+]?\d[\d,]*(?:\.\d+)?)\s+(?:in|on)\s+(?<field>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success &&
            TryResolveField(state, match.Groups["field"].Value, out path) &&
            TryReadDecimalText(match.Groups["number"].Value, out number))
        {
            op = match.Groups["op"].Value;
            return true;
        }

        match = Regex.Match(
            term,
            @"^(?<field>.+?)\s*(?<op>>=|<=|==|!=|<>|>|<|=|≥|≤)\s*(?<number>[-+]?\d[\d,]*(?:\.\d+)?)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success ||
            !TryResolveField(state, match.Groups["field"].Value, out path) ||
            !TryReadDecimalText(match.Groups["number"].Value, out number))
            return false;
        op = match.Groups["op"].Value;
        return true;
    }

    private static bool CompareNumber(decimal actual, string op, decimal expected) => op switch
    {
        ">" => actual > expected,
        ">=" or "≥" => actual >= expected,
        "<" => actual < expected,
        "<=" or "≤" => actual <= expected,
        "!=" or "<>" => actual != expected,
        _ => actual == expected
    };

    private static bool TryReadDecimal(object? value, out decimal number)
    {
        number = 0m;
        if (value is null) return false;
        try
        {
            if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            {
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            }
        }
        catch { return false; }
        return TryReadDecimalText(Convert.ToString(value, CultureInfo.CurrentCulture), out number);
    }

    private static bool TryReadDecimalText(string? value, out decimal number)
    {
        var text = (value ?? string.Empty).Trim().Replace(",", string.Empty, StringComparison.Ordinal);
        return decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number) ||
               decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.CurrentCulture, out number);
    }

    private static bool TryReadDate(object? value, out DateTime date)
    {
        if (value is DateTime direct) { date = direct; return true; }
        if (value is DateTimeOffset offset) { date = offset.DateTime; return true; }
        return TryParseQueryDate(Convert.ToString(value, CultureInfo.CurrentCulture), out date);
    }

    private static bool TryParseQueryDate(string? text, out DateTime date)
    {
        if (FlexibleFilterMatcher.TryParseFlexibleDate(text, out date))
            return true;
        var formats = new[]
        {
            "dd.MM.yyyy", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd",
            "d.M.yyyy", "d-M-yyyy", "d/M/yyyy", "dd-MMM-yyyy", "d-MMM-yyyy"
        };
        return DateTime.TryParseExact((text ?? string.Empty).Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date) ||
               DateTime.TryParseExact((text ?? string.Empty).Trim(), formats, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out date);
    }

    private static bool TryParseDateRange(string text, out DateTime start, out DateTime end)
    {
        start = end = default;
        var parts = Regex.Split(text.Trim(), @"\s+to\s+", RegexOptions.IgnoreCase);
        return parts.Length == 2 && TryParseQueryDate(parts[0], out start) && TryParseQueryDate(parts[1], out end);
    }

    private static readonly Dictionary<string, int> SearchMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["january"] = 1,
        ["feb"] = 2, ["february"] = 2,
        ["mar"] = 3, ["march"] = 3,
        ["apr"] = 4, ["april"] = 4,
        ["may"] = 5,
        ["jun"] = 6, ["june"] = 6,
        ["jul"] = 7, ["july"] = 7,
        ["aug"] = 8, ["august"] = 8,
        ["sep"] = 9, ["sept"] = 9, ["september"] = 9,
        ["oct"] = 10, ["october"] = 10,
        ["nov"] = 11, ["november"] = 11,
        ["dec"] = 12, ["december"] = 12
    };

    private static bool TryParseMonthRange(string text, out int startMonth, out int endMonth)
    {
        startMonth = endMonth = 0;
        var parts = Regex.Split((text ?? string.Empty).Trim(), @"\s+to\s+", RegexOptions.IgnoreCase);
        if (parts.Length == 1 && SearchMonths.TryGetValue(parts[0].Trim(), out startMonth))
        {
            endMonth = startMonth;
            return true;
        }
        if (parts.Length == 2 &&
            SearchMonths.TryGetValue(parts[0].Trim(), out startMonth) &&
            SearchMonths.TryGetValue(parts[1].Trim(), out endMonth))
            return true;
        return false;
    }

    private static bool MatchesMonthRange(object? value, int startMonth, int endMonth)
    {
        if (!TryReadDate(value, out var date)) return false;
        var order = new[] { 4, 5, 6, 7, 8, 9, 10, 11, 12, 1, 2, 3 };
        var start = Array.IndexOf(order, startMonth);
        var end = Array.IndexOf(order, endMonth);
        var actual = Array.IndexOf(order, date.Month);
        if (start < 0 || end < 0 || actual < 0) return false;
        return start <= end
            ? actual >= start && actual <= end
            : actual >= start || actual <= end;
    }

    private static bool TryParseSortCommand(
        string term,
        GridFilterState state,
        out string path,
        out ListSortDirection direction)
    {
        path = string.Empty;
        direction = ListSortDirection.Ascending;
        var match = Regex.Match(
            term,
            @"^sort\s+(?<field>.+?)\s+(?<direction>ascending|asc|up|↑|descending|desc|down|↓)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !TryResolveField(state, match.Groups["field"].Value, out path)) return false;
        var value = match.Groups["direction"].Value;
        direction = value.Equals("descending", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("desc", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("down", StringComparison.OrdinalIgnoreCase) ||
                    value == "↓"
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        return true;
    }

    private static void ApplySearchSortCommands(DataGrid grid, GridFilterState state)
    {
        foreach (var term in state.SearchTerms)
        {
            if (TryParseSortCommand(term, state, out var path, out var direction))
                ApplySort(grid, state, path, direction);
        }
    }

    private static readonly Dictionary<Type, PropertyInfo[]> SearchableProperties = new();
    private static readonly object SearchablePropertiesLock = new();
    private static readonly ConditionalWeakTable<object, SearchProjection> SearchProjectionCache = new();

    /// <summary>
    /// Completion 61 cache-side filter preparation. Module workers call this while rows are
    /// already on a background thread, so the first search does not perform reflection and
    /// string formatting for every row on WPF's dispatcher. The weak table follows row
    /// lifetime and therefore cannot keep old client caches alive.
    /// </summary>
    public static void PrewarmSearchProjection(IEnumerable<object>? rows)
    {
        if (rows is null) return;
        foreach (var row in rows)
        {
            if (row is null) continue;
            _ = GetSearchProjection(row);
        }
    }

    public static void InvalidateSearchProjection(object? row)
    {
        if (row is not null) SearchProjectionCache.Remove(row);
    }

    private static PropertyInfo[] GetSearchableProperties(Type type)
    {
        lock (SearchablePropertiesLock)
        {
            if (SearchableProperties.TryGetValue(type, out var cached)) return cached;
            cached = type
                .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
                .Where(property => IsSearchablePropertyType(property.PropertyType))
                .ToArray();
            SearchableProperties[type] = cached;
            return cached;
        }
    }

    private static IReadOnlyList<string> GetSearchablePropertyValues(object item) =>
        GetSearchProjection(item).Values;

    private static SearchProjection GetSearchProjection(object item) =>
        SearchProjectionCache.GetValue(item, static row =>
        {
            var properties = GetSearchableProperties(row.GetType());
            var result = new List<string>(properties.Length);
            foreach (var property in properties)
            {
                object? value;
                try { value = property.GetValue(row); }
                catch { continue; }
                var formatted = FormatValue(value);
                if (formatted.Length > 0) result.Add(formatted);
            }
            return new SearchProjection(result.ToArray());
        });

    private static bool IsSearchablePropertyType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(string) ||
               type == typeof(DateTime) ||
               type == typeof(DateTimeOffset) ||
               type == typeof(bool) ||
               type.IsEnum ||
               type == typeof(byte) || type == typeof(sbyte) ||
               type == typeof(short) || type == typeof(ushort) ||
               type == typeof(int) || type == typeof(uint) ||
               type == typeof(long) || type == typeof(ulong) ||
               type == typeof(float) || type == typeof(double) || type == typeof(decimal);
    }

    private static bool TrySumVisibleRows(IReadOnlyCollection<object> rows, string path, out decimal total)
    {
        total = 0m;
        if (rows.Count == 0 || !IsSummablePath(path)) return false;
        var any = false;
        foreach (var row in rows)
        {
            var value = ReadPath(row, path);
            if (value is null) continue;
            try
            {
                if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
                {
                    total += Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    any = true;
                }
            }
            catch
            {
                return false;
            }
        }
        total = Math.Round(total, 2, MidpointRounding.AwayFromZero);
        return any;
    }

    public static bool IsSummablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var leaf = path.Split('.').Last();
        var excluded = new[]
        {
            "Id", "PersistentId", "BatchId", "StatementId", "AccountId",
            "SourceRow", "Sequence", "LineNumber", "Rate", "Percent", "Percentage",
            "Days", "Age", "DecimalPlaces", "ConversionFactor", "RunningBalance",
            "BooksNetWithOpening", "PortalLedgerBalance", "PortalOpening", "PortalClosing",
            "BooksClosing", "LedgerDifference", "ClosingDifference",
            "OpeningIgst", "OpeningCgst", "OpeningSgst", "OpeningCess", "OpeningTotal",
            "ClosingIgst", "ClosingCgst", "ClosingSgst", "ClosingCess", "ClosingTotal",
            "Opening", "Closing", "ClosingBalance", "OpeningBalance",
            "EntryCount", "HitCount", "UseCount", "ConfirmedUseCount",
            "UnexplainedDifference", "DifferenceVsStatement", "AahVsTallyDifference",
            "Mrp"
        };
        return !excluded.Any(token => leaf.Equals(token, StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(token, StringComparison.OrdinalIgnoreCase));
    }

    private static void PersistFilters(DataGrid grid, GridFilterState state)
    {
        var source = GetPersistenceSource(grid);
        if (source is null) return;
        var persisted = PersistedStates.GetValue(source, _ => new PersistedGridFilterState());
        persisted.Filters.Clear();
        foreach (var filter in state.Filters.Values)
            persisted.Filters[filter.Path] = filter;
    }

    private static void RestorePersistedFilters(DataGrid grid, GridFilterState state)
    {
        if (state.Filters.Count > 0) return;
        var source = GetPersistenceSource(grid);
        if (source is null || !PersistedStates.TryGetValue(source, out var persisted) || persisted.Filters.Count == 0)
            return;
        foreach (var column in grid.Columns)
        {
            var path = GetPropertyPath(column);
            if (path.Length > 0 && persisted.Filters.TryGetValue(path, out var filter))
                state.Filters[column] = filter;
        }
    }

    private static object? GetPersistenceSource(DataGrid grid)
    {
        if (grid.ItemsSource is ICollectionView collectionView && collectionView.SourceCollection is object source)
            return source;
        return grid.ItemsSource;
    }

    private static ICollectionView? GetView(DataGrid grid)
    {
        if (grid.ItemsSource is null) return null;
        return CollectionViewSource.GetDefaultView(grid.ItemsSource);
    }

    private static void RestoreOriginalViewFilter(GridFilterState state)
    {
        UnsubscribeViewCollectionChanged(state);
        if (state.View?.CanFilter == true)
        {
            try
            {
                state.View.Filter = state.OriginalFilter;
                state.View.Refresh();
            }
            catch
            {
                // A disposed/replaced view should never block navigation.
            }
        }
        state.View = null;
        state.OriginalFilter = null;
    }

    private static IEnumerable<object> GetSourceItems(DataGrid grid)
    {
        if (grid.ItemsSource is ICollectionView view && view.SourceCollection is IEnumerable source)
            return source.Cast<object>().Where(IsRealItem).ToArray();
        if (grid.ItemsSource is IEnumerable enumerable)
            return enumerable.Cast<object>().Where(IsRealItem).ToArray();
        return [];
    }

    private static bool IsRealItem(object item) =>
        item is not CollectionViewGroup && !ReferenceEquals(item, CollectionView.NewItemPlaceholder);

    private static string GetPropertyPath(DataGridColumn? column)
    {
        if (column is null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(column.SortMemberPath)) return column.SortMemberPath.Trim();
        if (column is DataGridBoundColumn bound && bound.Binding is Binding binding && binding.Path?.Path is { Length: > 0 } path)
            return path.Trim();
        return string.Empty;
    }

    private static object? ReadPath(object? source, string path)
    {
        if (source is null || path.Length == 0) return source;
        object? value = source;
        foreach (var segment in path.Split('.'))
        {
            if (value is null) return null;
            var property = value.GetType().GetProperty(segment, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
            if (property is null) return null;
            value = property.GetValue(value);
        }
        return value;
    }

    private static bool TryBuildDateRows(IReadOnlyList<ValueRow> rows, out IReadOnlyList<DateValueRow> dates)
    {
        var result = new List<DateValueRow>(rows.Count);
        foreach (var row in rows)
        {
            if (!TryConvertDate(row.Value, out var date))
            {
                dates = [];
                return false;
            }
            result.Add(new DateValueRow(row.Value, date));
        }
        dates = result;
        return result.Count > 0;
    }

    private static bool TryConvertDate(object? value, out DateTime date)
    {
        if (value is DateTime dt) { date = dt; return true; }
        if (value is DateTimeOffset dto) { date = dto.DateTime; return true; }
        if (value is string text)
        {
            if (FlexibleFilterMatcher.TryParseFlexibleDate(text, out date))
                return true;
            var trimmed = text.Trim();
            var formats = new[] { "dd.MM.yyyy", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "dd-MMM-yyyy", "d.M.yyyy", "d-M-yyyy", "d/M/yyyy" };
            if (DateTime.TryParseExact(trimmed, formats, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out date) ||
                DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date))
                return true;
        }
        date = default;
        return false;
    }

    private static bool TryBuildNumericRows(IReadOnlyList<ValueRow> rows, out IReadOnlyList<NumericValueRow> numbers)
    {
        var result = new List<NumericValueRow>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Value is null)
            {
                numbers = [];
                return false;
            }
            try
            {
                if (row.Value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
                    result.Add(new NumericValueRow(row.Value, Convert.ToDecimal(row.Value, CultureInfo.InvariantCulture)));
                else
                {
                    numbers = [];
                    return false;
                }
            }
            catch
            {
                numbers = [];
                return false;
            }
        }
        numbers = result;
        return result.Count > 0;
    }

    private static string FormatValue(object? value) => value switch
    {
        null => string.Empty,
        DateTime date => date.ToString("dd.MM.yyyy", IndianCulture),
        DateTimeOffset date => date.ToString("dd.MM.yyyy", IndianCulture),
        decimal number => number.ToString("N2", IndianCulture),
        double number => number.ToString("N2", IndianCulture),
        float number => number.ToString("N2", IndianCulture),
        byte or sbyte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("N0", IndianCulture),
        bool flag => flag ? "Yes" : "No",
        _ => Convert.ToString(value, IndianCulture)?.Trim() ?? string.Empty
    };

    private static bool IsBlank(object? value) =>
        value is null ||
        value == DBNull.Value ||
        (value is string text && string.IsNullOrWhiteSpace(text));

    private static Button? FindFilterButton(DependencyObject header)
    {
        if (header is Button button) return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(header); i++)
        {
            var child = VisualTreeHelper.GetChild(header, i);
            if (child is Button found) return found;
            var nested = FindFilterButton(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private sealed class SearchProjection
    {
        public SearchProjection(string[] values) => Values = values;
        public IReadOnlyList<string> Values { get; }
    }

    private sealed class PersistedGridFilterState
    {
        public Dictionary<string, ColumnFilter> Filters { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class GridFilterState
    {
        public Dictionary<DataGridColumn, ColumnFilter> Filters { get; } = new();
        public List<string> SearchTerms { get; } = [];
        public Dictionary<string, string> FieldAliases { get; } = new(StringComparer.CurrentCultureIgnoreCase);
        public string DefaultDatePath { get; set; } = string.Empty;
        public ICollectionView? View { get; set; }
        public Predicate<object>? OriginalFilter { get; set; }
        public CommandBinding? CommandBinding { get; set; }
        public CommandBinding? ToggleRowVisibilityBinding { get; set; }
        public CommandBinding? OpenGridLayoutMenuBinding { get; set; }
        public INotifyCollectionChanged? CollectionChangedSource { get; set; }
        public NotifyCollectionChangedEventHandler? CollectionChangedHandler { get; set; }
        public NotifyCollectionChangedEventHandler? ColumnsChangedHandler { get; set; }
        public int FilterGeneration;
        public int TotalsGeneration;
        public int CollectionVersion;
        public int LastTotalsCollectionVersion = -1;
        public int LastTotalsColumnCount = -1;
        public WeakReference<TabControl>? OwningTabControl { get; set; }
        public HashSet<object>? PreparedMatches { get; set; }
        public HashSet<object>? PreparedSource { get; set; }

        // Column placement/visibility + non-destructive row hiding state
        public bool ColumnSnapshotCaptured { get; set; }
        public bool IsApplyingSavedLayout { get; set; }
        public string? CachedAutoLayoutId { get; set; }
        public List<string> DefaultColumnOrder { get; } = [];
        public HashSet<string> DefaultHiddenColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<DataGridColumn> InitialFrozenColumns { get; } = [];
        public HashSet<string> UserHiddenColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> HiddenRowKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ShowHiddenRows { get; set; }
    }

    private sealed class ColumnKeyMapping
    {
        public Dictionary<DataGridColumn, string> ColumnToKey { get; } = new();
        public Dictionary<string, DataGridColumn> KeyToColumn { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsHiddenByRowSnapshot(object? item, HashSet<string> hiddenKeysSnapshot)
    {
        if (item is null || UiGridRowKeyResolver.IsStructuralOrProtectedRow(item))
            return false;
        var key = UiGridRowKeyResolver.ResolveStableRowKey(item);
        return key is not null && hiddenKeysSnapshot.Contains(key);
    }

    private static void ToggleRowVisibilityCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = false;
        if (sender is not DataGrid grid || !GetAllowRowHiding(grid))
            return;

        var item = e.Parameter is DataGridRow dgr ? dgr.Item : e.Parameter;
        if (!IsRealItem(item) || UiGridRowKeyResolver.IsStructuralOrProtectedRow(item))
            return;

        e.CanExecute = UiGridRowKeyResolver.ResolveStableRowKey(item) is not null;
        e.Handled = true;
    }

    private static void ToggleRowVisibilityExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state))
            return;

        var item = e.Parameter is DataGridRow dgr ? dgr.Item : e.Parameter;
        if (!IsRealItem(item) || UiGridRowKeyResolver.IsStructuralOrProtectedRow(item))
            return;

        var key = UiGridRowKeyResolver.ResolveStableRowKey(item);
        if (string.IsNullOrWhiteSpace(key))
            return;

        if (state.ShowHiddenRows && state.HiddenRowKeys.Contains(key))
            UnhideRows(grid, [item]);
        else
            HideRows(grid, [item]);

        e.Handled = true;
    }

    private static void OpenGridLayoutMenuCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = sender is DataGrid;
        e.Handled = true;
    }

    private static void OpenGridLayoutMenuExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (sender is not DataGrid grid) return;
        var menu = new ContextMenu();
        AppendLayoutAndRowMenuItems(menu, grid, column: null, addSeparatorIfNonEmpty: false, includeSelectAll: true);
        if (menu.Items.Count == 0) return;
        menu.PlacementTarget = e.Parameter as UIElement ?? (e.OriginalSource as UIElement) ?? grid;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static void Grid_ColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (state.IsApplyingSavedLayout || !GetManageColumnLayout(grid)) return;

        EnsureDefaultColumnSnapshot(grid, state);
        PersistCurrentColumnLayout(grid, state);
        RefreshLayoutFlags(grid, state);
        QueueTotalsRefresh(grid);
    }

    private static void Grid_LoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        ApplyRowVisibilityMetadata(grid, state, e.Row);
    }

    private static void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not DataGrid grid || !GetAllowRowHiding(grid)) return;
        if (Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift) &&
            Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Alt))
            return;

        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            if (FindVisualAncestor<TextBoxBase>(focused) is not null ||
                focused is PasswordBox ||
                FindVisualAncestor<PasswordBox>(focused) is not null ||
                FindVisualAncestor<ComboBox>(focused) is { IsEditable: true })
            {
                return;
            }
        }

        if (e.Key == Key.H && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (!States.TryGetValue(grid, out var state)) return;
            var targets = GetActiveOrSelectedItems(grid)
                .Where(t => IsRealItem(t) && !UiGridRowKeyResolver.IsStructuralOrProtectedRow(t))
                .ToArray();
            if (targets.Length == 0) return;

            var keys = targets.Select(UiGridRowKeyResolver.ResolveStableRowKey)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k!)
                .ToArray();
            if (keys.Length == 0) return;

            if (state.ShowHiddenRows && keys.All(k => state.HiddenRowKeys.Contains(k)))
                UnhideRowKeys(grid, keys);
            else
                HideRows(grid, targets);
            e.Handled = true;
        }
        else if (e.Key == Key.H && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            ToggleShowHiddenRows(grid);
            e.Handled = true;
        }
    }

    private static void Grid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not DataGrid grid || !States.TryGetValue(grid, out var state)) return;
        if (e.OriginalSource is not DependencyObject source) return;

        // Preserve text Cut/Copy/Paste context menu inside active text editors.
        if (FindVisualAncestor<TextBoxBase>(source) is { IsReadOnly: false })
            return;

        var header = FindVisualAncestor<DataGridColumnHeader>(source);
        if (header is not null)
        {
            if (header.Column is null) return;
            if (!GetManageColumnLayout(grid) && !(GetAllowRowHiding(grid) && GetHiddenRowCount(grid) > 0))
                return;

            if (header.ContextMenu is { } existingHeaderMenu)
            {
                StripTaggedMenuItems(existingHeaderMenu);
                AppendLayoutAndRowMenuItems(existingHeaderMenu, grid, header.Column, addSeparatorIfNonEmpty: true);
                return;
            }

            var transientHeaderMenu = new ContextMenu { PlacementTarget = header };
            AppendLayoutAndRowMenuItems(transientHeaderMenu, grid, header.Column, addSeparatorIfNonEmpty: false);
            if (transientHeaderMenu.Items.Count > 0)
            {
                transientHeaderMenu.IsOpen = true;
                e.Handled = true;
            }
            return;
        }

        var row = FindVisualAncestor<DataGridRow>(source);
        if (row is null || !IsRealItem(row.Item))
        {
            if (FindVisualAncestor<Button>(source) is { } cornerButton &&
                (Equals(cornerButton.Command, DataGrid.SelectAllCommand) || Equals(cornerButton.Command, OpenGridLayoutMenuCommand)))
            {
                var cornerMenu = new ContextMenu { PlacementTarget = cornerButton, Placement = PlacementMode.Bottom };
                AppendLayoutAndRowMenuItems(cornerMenu, grid, column: null, addSeparatorIfNonEmpty: false, includeSelectAll: true);
                if (cornerMenu.Items.Count > 0)
                {
                    cornerMenu.IsOpen = true;
                    e.Handled = true;
                }
            }
            return;
        }

        var allowRowHide = GetAllowRowHiding(grid);
        var manageCols = GetManageColumnLayout(grid);
        var isMultiSelect = grid.SelectionMode != DataGridSelectionMode.Single;
        if (!allowRowHide && !manageCols && !isMultiSelect)
            return;

        var selected = GetActiveOrSelectedItems(grid);
        var targets = selected.Length > 1 && selected.Any(x => ReferenceEquals(x, row.Item))
            ? selected
            : [row.Item];
        var hideableTargets = targets
            .Where(t => IsRealItem(t) && !UiGridRowKeyResolver.IsStructuralOrProtectedRow(t))
            .ToArray();

        var existingMenu = row.ContextMenu ?? grid.ContextMenu;
        var targetMenu = existingMenu ?? new ContextMenu { PlacementTarget = row };
        if (existingMenu is not null)
            StripTaggedMenuItems(existingMenu);

        var itemsAdded = 0;
        if (isMultiSelect && grid.Items.Count > 0)
        {
            if (existingMenu is not null && targetMenu.Items.Count > 0)
                targetMenu.Items.Add(TagMenuItem(new Separator()));

            var selectAllItem = new MenuItem { Header = "Select All Rows  (Ctrl+A)" };
            selectAllItem.Click += (_, _) => DataGridCellSelectionBehavior.SelectAllRows(grid);
            targetMenu.Items.Add(TagMenuItem(selectAllItem));
            itemsAdded++;

            if (grid.SelectedItems.Count > 0 || grid.SelectedCells.Count > 0)
            {
                var clearSelItem = new MenuItem { Header = "Clear Selection" };
                clearSelItem.Click += (_, _) => DataGridCellSelectionBehavior.ClearRowSelection(grid);
                targetMenu.Items.Add(TagMenuItem(clearSelItem));
                itemsAdded++;
            }
        }

        if (allowRowHide && hideableTargets.Length > 0)
        {
            var hideableKeys = hideableTargets
                .Select(UiGridRowKeyResolver.ResolveStableRowKey)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k!)
                .ToArray();
            var anyCurrentlyHidden = hideableKeys.Any(k => state.HiddenRowKeys.Contains(k));
            var anyCurrentlyVisible = hideableKeys.Any(k => !state.HiddenRowKeys.Contains(k));

            if (itemsAdded > 0 || (existingMenu is not null && targetMenu.Items.Count > 0))
                targetMenu.Items.Add(TagMenuItem(new Separator()));

            if (anyCurrentlyHidden)
            {
                var unhideItem = new MenuItem
                {
                    Header = hideableTargets.Length > 1 ? $"Show / Unhide {hideableTargets.Length} Selected Rows" : "Show / Unhide Row"
                };
                unhideItem.Click += (_, _) => UnhideRows(grid, hideableTargets);
                targetMenu.Items.Add(TagMenuItem(unhideItem));
                itemsAdded++;
            }

            if (anyCurrentlyVisible)
            {
                var hideItem = new MenuItem
                {
                    Header = hideableTargets.Length > 1 ? $"Hide {hideableTargets.Length} Selected Rows  (Ctrl+Shift+H)" : "Hide Row  (Ctrl+Shift+H)"
                };
                hideItem.Click += (_, _) => HideRows(grid, hideableTargets);
                targetMenu.Items.Add(TagMenuItem(hideItem));
                itemsAdded++;
            }
        }

        if (manageCols || (allowRowHide && state.HiddenRowKeys.Count > 0))
        {
            AppendLayoutAndRowMenuItems(targetMenu, grid, column: null, addSeparatorIfNonEmpty: itemsAdded > 0 || (existingMenu is not null && targetMenu.Items.Count > 0));
            itemsAdded++;
        }

        if (existingMenu is null && targetMenu.Items.Count > 0)
        {
            targetMenu.IsOpen = true;
            e.Handled = true;
        }
    }

    private static object[] GetActiveOrSelectedItems(DataGrid grid)
    {
        var items = DataGridCellSelectionBehavior.GetSelectedOrCellItems<object>(grid);
        if (items.Length > 0) return items;
        if (grid.SelectedItems.Count > 0) return grid.SelectedItems.Cast<object>().Where(IsRealItem).ToArray();
        return IsRealItem(grid.CurrentItem) ? [grid.CurrentItem] : [];
    }

    private static void EnsureDefaultColumnSnapshot(DataGrid grid, GridFilterState state)
    {
        if (state.ColumnSnapshotCaptured || grid.Columns.Count == 0)
            return;

        state.ColumnSnapshotCaptured = true;
        state.DefaultColumnOrder.Clear();
        state.DefaultHiddenColumns.Clear();
        state.InitialFrozenColumns.Clear();

        var keyMap = BuildColumnKeyMap(grid);
        var frozenCount = Math.Clamp(grid.FrozenColumnCount, 0, grid.Columns.Count);
        var ordered = grid.Columns.OrderBy(c => c.DisplayIndex).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var col = ordered[i];
            if (i < frozenCount)
                state.InitialFrozenColumns.Add(col);
            if (keyMap.ColumnToKey.TryGetValue(col, out var key))
            {
                state.DefaultColumnOrder.Add(key);
                if (col.Visibility != Visibility.Visible)
                    state.DefaultHiddenColumns.Add(key);
            }
        }
    }

    private static void ApplySavedColumnLayoutIfEnabled(DataGrid grid, GridFilterState state)
    {
        if (!GetManageColumnLayout(grid) || grid.Columns.Count == 0)
            return;

        var gridId = ResolveGridLayoutId(grid, state);
        var saved = UiGridLayoutStore.Default.GetGridColumnLayout(gridId);
        if (saved is null)
            return;

        var keyMap = BuildColumnKeyMap(grid);
        var allowColHiding = GetAllowColumnHiding(grid);
        state.UserHiddenColumns.Clear();

        if (allowColHiding)
        {
            foreach (var hiddenKey in saved.HiddenColumns)
            {
                if (keyMap.KeyToColumn.TryGetValue(hiddenKey, out var col) && !IsColumnLocked(grid, state, col))
                    state.UserHiddenColumns.Add(hiddenKey);
            }

            // Guarantee at least one visible column stays present.
            var hasVisible = grid.Columns.Any(c =>
                keyMap.ColumnToKey.TryGetValue(c, out var k) &&
                !state.UserHiddenColumns.Contains(k) &&
                c.Visibility == Visibility.Visible);
            if (!hasVisible && grid.Columns.Count > 0 && keyMap.ColumnToKey.TryGetValue(grid.Columns[0], out var firstKey))
                state.UserHiddenColumns.Remove(firstKey);
        }

        ApplyColumnSequenceInternal(grid, state, keyMap, saved.ColumnOrder, applyVisibility: allowColHiding);
    }

    private static void ApplyColumnSequenceInternal(
        DataGrid grid,
        GridFilterState state,
        ColumnKeyMapping keyMap,
        IReadOnlyList<string> requestedOrder,
        bool applyVisibility,
        HashSet<string>? unhideColumns = null)
    {
        if (grid.Columns.Count == 0) return;

        var orderRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < requestedOrder.Count; i++)
            orderRank.TryAdd(requestedOrder[i], i);

        var defaultRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < state.DefaultColumnOrder.Count; i++)
            defaultRank.TryAdd(state.DefaultColumnOrder[i], i);

        int RankOf(DataGridColumn col, int declarationIdx)
        {
            if (keyMap.ColumnToKey.TryGetValue(col, out var k))
            {
                if (orderRank.TryGetValue(k, out var r)) return r;
                if (defaultRank.TryGetValue(k, out var d)) return 10_000 + d;
            }
            return 20_000 + declarationIdx;
        }

        var indexed = grid.Columns.Select((col, idx) => (Col: col, Idx: idx)).ToList();
        var frozen = indexed.Where(x => IsColumnFrozenInGrid(grid, state, x.Col))
            .OrderBy(x => RankOf(x.Col, x.Idx))
            .ThenBy(x => x.Idx)
            .Select(x => x.Col);
        var unfrozen = indexed.Where(x => !IsColumnFrozenInGrid(grid, state, x.Col))
            .OrderBy(x => RankOf(x.Col, x.Idx))
            .ThenBy(x => x.Idx)
            .Select(x => x.Col);
        var finalOrder = frozen.Concat(unfrozen).ToList();

        state.IsApplyingSavedLayout = true;
        try
        {
            if (applyVisibility)
            {
                foreach (var col in finalOrder)
                {
                    if (!keyMap.ColumnToKey.TryGetValue(col, out var k))
                        continue;

                    if (state.UserHiddenColumns.Contains(k) && !IsColumnLocked(grid, state, col))
                    {
                        col.Visibility = Visibility.Collapsed;
                    }
                    else if (unhideColumns is not null && unhideColumns.Contains(k))
                    {
                        col.Visibility = Visibility.Visible;
                    }
                }
            }

            for (var i = 0; i < finalOrder.Count; i++)
            {
                if (finalOrder[i].DisplayIndex != i)
                    finalOrder[i].DisplayIndex = i;
            }
        }
        finally
        {
            state.IsApplyingSavedLayout = false;
        }
    }

    private static void PersistCurrentColumnLayout(DataGrid grid, GridFilterState state)
    {
        if (!GetManageColumnLayout(grid) || grid.Columns.Count == 0) return;

        var keyMap = BuildColumnKeyMap(grid);
        var orderedKeys = grid.Columns
            .OrderBy(c => c.DisplayIndex)
            .Select(c => keyMap.ColumnToKey.TryGetValue(c, out var k) ? k : null)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .ToArray();

        var gridId = ResolveGridLayoutId(grid, state);
        UiGridLayoutStore.Default.SaveGridColumnLayout(gridId, orderedKeys, state.UserHiddenColumns.ToArray());
    }

    private static void SyncRowVisibilityScopeFromStore(DataGrid grid, GridFilterState state)
    {
        var scope = ResolveRowVisibilityScopeKey(grid, state);
        var rowState = UiGridLayoutStore.Default.GetRowVisibility(scope);
        state.HiddenRowKeys.Clear();
        foreach (var k in rowState.HiddenRowKeys)
            state.HiddenRowKeys.Add(k);
        state.ShowHiddenRows = rowState.ShowHiddenRows;
    }

    private static void RefreshLayoutFlags(DataGrid grid, GridFilterState state)
    {
        var hiddenRows = GetAllowRowHiding(grid) ? GetHiddenCountForCurrentSource(grid, state) : 0;
        var hiddenCols = GetManageColumnLayout(grid) && GetAllowColumnHiding(grid) ? state.UserHiddenColumns.Count : 0;
        SetHiddenRowCount(grid, hiddenRows);
        SetHiddenColumnCount(grid, hiddenCols);
        SetShowHiddenRows(grid, state.ShowHiddenRows);
        SetHasHiddenGridItems(grid, hiddenRows > 0 || hiddenCols > 0);
    }

    private static int GetHiddenCountForCurrentSource(DataGrid grid, GridFilterState state)
    {
        if (state.HiddenRowKeys.Count == 0) return 0;
        var items = GetSourceItems(grid).ToArray();
        if (items.Length == 0) return state.HiddenRowKeys.Count;

        var count = 0;
        foreach (var item in items)
        {
            if (UiGridRowKeyResolver.IsStructuralOrProtectedRow(item)) continue;
            var key = UiGridRowKeyResolver.ResolveStableRowKey(item);
            if (key is not null && state.HiddenRowKeys.Contains(key))
                count++;
        }
        return count;
    }

    private static void UpdateRealizedRowStates(DataGrid grid, GridFilterState state)
    {
        if (grid.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated &&
            grid.Items.Count == 0)
            return;

        for (var i = 0; i < grid.Items.Count; i++)
        {
            if (grid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow row)
                ApplyRowVisibilityMetadata(grid, state, row);
        }
    }

    private static void ApplyRowVisibilityMetadata(DataGrid grid, GridFilterState state, DataGridRow row)
    {
        var item = row.Item;
        var canHide = GetAllowRowHiding(grid) &&
                      IsRealItem(item) &&
                      !UiGridRowKeyResolver.IsStructuralOrProtectedRow(item) &&
                      UiGridRowKeyResolver.ResolveStableRowKey(item) is not null;
        var isHidden = canHide &&
                       UiGridRowKeyResolver.ResolveStableRowKey(item) is { } key &&
                       state.HiddenRowKeys.Contains(key);

        SetCanHideRow(row, canHide);
        SetIsRowHidden(row, isHidden);
        row.Opacity = isHidden ? 0.50 : 1.0;
    }

    private static ColumnKeyMapping BuildColumnKeyMap(DataGrid grid)
    {
        var mapping = new ColumnKeyMapping();
        var usedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < grid.Columns.Count; i++)
        {
            var col = grid.Columns[i];
            var header = (col.Header?.ToString() ?? string.Empty).Trim();
            var path = GetDisplayedPropertyPath(col);
            var baseKey = header.Length > 0 && path.Length > 0 ? $"{header}|{path}"
                : header.Length > 0 ? header
                : path.Length > 0 ? path
                : $"Column#{i}";

            usedCounts.TryGetValue(baseKey, out var seen);
            seen++;
            usedCounts[baseKey] = seen;
            var uniqueKey = seen == 1 ? baseKey : $"{baseKey}#{seen}";
            mapping.ColumnToKey[col] = uniqueKey;
            mapping.KeyToColumn[uniqueKey] = col;
        }
        return mapping;
    }

    private static string FormatColumnDisplayLabel(DataGridColumn col)
    {
        var header = (col.Header?.ToString() ?? string.Empty).Trim();
        if (header.Length > 0) return header;
        var path = GetDisplayedPropertyPath(col);
        return path.Length > 0 ? path : "Column";
    }

    private static bool IsColumnFrozenInGrid(DataGrid grid, GridFilterState state, DataGridColumn col) =>
        state.InitialFrozenColumns.Contains(col) || col.DisplayIndex < grid.FrozenColumnCount;

    private static bool IsColumnExplicitlyRequired(DataGrid grid, DataGridColumn col)
    {
        var required = GetRequiredColumns(grid);
        if (string.IsNullOrWhiteSpace(required)) return false;

        var header = (col.Header?.ToString() ?? string.Empty).Trim();
        var path = GetDisplayedPropertyPath(col);
        foreach (var token in required.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Equals(header, StringComparison.OrdinalIgnoreCase) ||
                (path.Length > 0 && token.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsColumnLocked(DataGrid grid, GridFilterState state, DataGridColumn col) =>
        IsColumnFrozenInGrid(grid, state, col) || IsColumnExplicitlyRequired(grid, col);

    private static string ResolveGridLayoutId(DataGrid grid, GridFilterState state)
    {
        var explicitId = GetGridLayoutId(grid).Trim();
        if (explicitId.Length > 0)
            return explicitId;

        if (!string.IsNullOrEmpty(state.CachedAutoLayoutId))
            return state.CachedAutoLayoutId;

        var ownerName = FindOwningViewTypeName(grid) ?? "DataGrid";
        var gridToken = !string.IsNullOrWhiteSpace(grid.Name)
            ? grid.Name.Trim()
            : BindingOperations.GetBinding(grid, ItemsControl.ItemsSourceProperty)?.Path?.Path?.Trim();

        if (string.IsNullOrWhiteSpace(gridToken))
        {
            var sig = string.Join("|", grid.Columns.Select(c => c.Header?.ToString()?.Trim() ?? GetDisplayedPropertyPath(c)));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sig)), 0, 4).ToLowerInvariant();
            gridToken = $"Grid_{hash}";
        }

        state.CachedAutoLayoutId = $"{ownerName}::{gridToken}";
        return state.CachedAutoLayoutId;
    }

    private static string ResolveRowVisibilityScopeKey(DataGrid grid, GridFilterState state)
    {
        var gridId = ResolveGridLayoutId(grid, state);
        var ownerName = FindOwningViewTypeName(grid);
        if (ownerName is not null && GlobalScopeOwnerViews.Contains(ownerName))
            return $"{gridId}||GLOBAL";

        var clientToken = "GLOBAL";
        var fyToken = "ALL";

        var windowDc = Window.GetWindow(grid)?.DataContext;
        if (windowDc is not null)
            TryExtractClientAndFy(windowDc, ref clientToken, ref fyToken);
        if (grid.DataContext is not null && !ReferenceEquals(grid.DataContext, windowDc))
            TryExtractClientAndFy(grid.DataContext, ref clientToken, ref fyToken);

        return $"{gridId}||{clientToken}||{fyToken}";
    }

    private static void TryExtractClientAndFy(object vm, ref string clientToken, ref string fyToken)
    {
        var type = vm.GetType();
        if (clientToken == "GLOBAL")
        {
            foreach (var propName in new[] { "ActiveClient", "SelectedClient", "SelectedTopClientChoice" })
            {
                var clientObj = type.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(vm);
                if (clientObj is null) continue;
                var ct = clientObj.GetType();
                var code = ct.GetProperty("ClientCode")?.GetValue(clientObj)?.ToString()?.Trim()
                    ?? ct.GetProperty("Code")?.GetValue(clientObj)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(code))
                {
                    clientToken = code;
                    break;
                }
                var idVal = ct.GetProperty("Id")?.GetValue(clientObj);
                if (idVal is long l && l > 0)
                {
                    clientToken = l.ToString(CultureInfo.InvariantCulture);
                    break;
                }
            }
        }

        if (clientToken == "GLOBAL")
        {
            foreach (var idProp in new[] { "SelectedClientId", "ClientId" })
            {
                var idVal = type.GetProperty(idProp, BindingFlags.Instance | BindingFlags.Public)?.GetValue(vm);
                if (idVal is long l && l > 0)
                {
                    clientToken = l.ToString(CultureInfo.InvariantCulture);
                    break;
                }
            }
        }

        if (fyToken == "ALL")
        {
            foreach (var fyProp in new[] { "SelectedTopFinancialYearChoice", "SelectedFinancialYear", "ActiveFinancialYear", "FinancialYear" })
            {
                var fyVal = type.GetProperty(fyProp, BindingFlags.Instance | BindingFlags.Public)?.GetValue(vm);
                if (fyVal is null) continue;
                if (fyVal is string fyStr && !string.IsNullOrWhiteSpace(fyStr))
                {
                    fyToken = fyStr.Trim();
                    break;
                }
                var ft = fyVal.GetType();
                var nested = ft.GetProperty("FinancialYear")?.GetValue(fyVal)?.ToString()?.Trim()
                    ?? ft.GetProperty("DisplayText")?.GetValue(fyVal)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    fyToken = nested;
                    break;
                }
            }
        }
    }

    private static string? FindOwningViewTypeName(DependencyObject start)
    {
        DependencyObject? current = start;
        while (current is not null)
        {
            if (current is UserControl or Window)
                return current.GetType().Name;
            var parent = current is Visual ? VisualTreeHelper.GetParent(current) : null;
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            var parent = source is Visual ? VisualTreeHelper.GetParent(source) : null;
            source = parent ?? LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private static T TagMenuItem<T>(T item) where T : FrameworkElement
    {
        item.Tag = LayoutMenuItemTag;
        return item;
    }

    private static void StripTaggedMenuItems(ItemsControl menu)
    {
        for (var i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is FrameworkElement fe && Equals(fe.Tag, LayoutMenuItemTag))
                menu.Items.RemoveAt(i);
        }
    }

    private readonly record struct ValueRow(object Item, object? Value);
    private readonly record struct DateValueRow(object? Raw, DateTime Date);
    private readonly record struct NumericValueRow(object Raw, decimal Number);
    private readonly record struct TotalColumnPlan(DataGridColumn Column, IReadOnlyList<string> CandidatePaths);

    private sealed record ColumnFilter(string Path, FilterKind Kind, object? ExactValue, DateTime? Start, DateTime? End, string Operator = "", string Query1 = "", string Query2 = "", IReadOnlySet<string>? SelectedValues = null)
    {
        public static ColumnFilter Blank(string path) => new(path, FilterKind.Blank, null, null, null);
        public static ColumnFilter NonBlank(string path) => new(path, FilterKind.NonBlank, null, null, null);
        public static ColumnFilter Exact(string path, object? value) => new(path, FilterKind.Exact, value, null, null);
        public static ColumnFilter DateRange(string path, DateTime start, DateTime end) => new(path, FilterKind.DateRange, null, start, end);
        public static ColumnFilter Advanced(string path, string op, string value1, string value2) => new(path, FilterKind.Advanced, null, null, null, op, value1, value2);
        public static ColumnFilter Multi(string path, IEnumerable<string> values) => new(path, FilterKind.Multi, null, null, null, SelectedValues: values.ToHashSet(StringComparer.CurrentCultureIgnoreCase));

        public bool Matches(object? value)
        {
            return Kind switch
            {
                FilterKind.Blank => IsBlank(value),
                FilterKind.NonBlank => !IsBlank(value),
                FilterKind.DateRange => TryDate(value, out var date) && date >= Start!.Value && date < End!.Value,
                FilterKind.Advanced => AdvancedMatches(value),
                FilterKind.Multi => SelectedValues?.Contains(IsBlank(value) ? "(Blanks)" : FormatValue(value)) == true,
                _ => ValuesEqual(value, ExactValue)
            };
        }

        private bool AdvancedMatches(object? value)
        {
            var op = Operator.Trim().ToUpperInvariant();
            var text = Convert.ToString(value, CultureInfo.CurrentCulture)?.Trim() ?? string.Empty;
            if (op == "CONTAINS") return ContainsFlexible(value, text, Query1);
            if (op == "DOES NOT CONTAIN") return !ContainsFlexible(value, text, Query1);
            if (op == "STARTS WITH") return text.StartsWith(Query1, StringComparison.CurrentCultureIgnoreCase);
            if (op == "ENDS WITH") return text.EndsWith(Query1, StringComparison.CurrentCultureIgnoreCase);

            DateTime secondDate = default;
            if (TryDate(value, out var valueDate) && TryQueryDate(Query1, out var firstDate) &&
                (!op.Equals("BETWEEN", StringComparison.OrdinalIgnoreCase) || TryQueryDate(Query2, out secondDate)))
            {
                var compareDate = valueDate.Date.CompareTo(firstDate.Date);
                return op switch
                {
                    "EQUALS" => compareDate == 0,
                    "NOT EQUAL" => compareDate != 0,
                    "GREATER THAN" => compareDate > 0,
                    "GREATER OR EQUAL" => compareDate >= 0,
                    "LESS THAN" => compareDate < 0,
                    "LESS OR EQUAL" => compareDate <= 0,
                    "BETWEEN" => compareDate >= 0 && valueDate.Date <= secondDate.Date,
                    _ => false
                };
            }

            decimal q2 = 0m;
            if (TryComparable(value, Query1, out var first, out var q1) &&
                (!op.Equals("BETWEEN", StringComparison.OrdinalIgnoreCase) || TryComparable(value, Query2, out _, out q2)))
            {
                var compare1 = first.CompareTo(q1);
                return op switch
                {
                    "EQUALS" => compare1 == 0,
                    "NOT EQUAL" => compare1 != 0,
                    "GREATER THAN" => compare1 > 0,
                    "GREATER OR EQUAL" => compare1 >= 0,
                    "LESS THAN" => compare1 < 0,
                    "LESS OR EQUAL" => compare1 <= 0,
                    "BETWEEN" => compare1 >= 0 && first.CompareTo(q2) <= 0,
                    _ => false
                };
            }

            var compareText = string.Compare(text, Query1, StringComparison.CurrentCultureIgnoreCase);
            return op switch
            {
                "EQUALS" => compareText == 0,
                "NOT EQUAL" => compareText != 0,
                "GREATER THAN" => compareText > 0,
                "GREATER OR EQUAL" => compareText >= 0,
                "LESS THAN" => compareText < 0,
                "LESS OR EQUAL" => compareText <= 0,
                "BETWEEN" => compareText >= 0 && string.Compare(text, Query2, StringComparison.CurrentCultureIgnoreCase) <= 0,
                _ => false
            };
        }

        private static bool ContainsFlexible(object? value, string text, string query)
        {
            if (text.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                return true;
            if (TryDate(value, out var dateValue) && FlexibleFilterMatcher.MatchesDate(dateValue, query))
                return true;
            if (DataGridColumnFilterBehavior.TryReadDecimal(value, out var numberValue) &&
                FlexibleFilterMatcher.MatchesAmount(numberValue, query))
                return true;
            return false;
        }

        private static bool TryQueryDate(string query, out DateTime date)
        {
            if (FlexibleFilterMatcher.TryParseFlexibleDate(query, out date))
                return true;
            var formats = new[] { "dd.MM.yyyy", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy-MM-dd", "dd-MMM-yyyy", "d.M.yyyy", "d-M-yyyy", "d/M/yyyy" };
            return DateTime.TryParseExact(query?.Trim(), formats, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out date) ||
                   DateTime.TryParseExact(query?.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date) ||
                   DateTime.TryParse(query, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out date);
        }

        private static bool TryComparable(object? value, string query, out decimal valueNumber, out decimal queryNumber)
        {
            valueNumber = queryNumber = 0m;
            try
            {
                if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
                    valueNumber = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                else if (!FlexibleFilterMatcher.TryParseAmount(Convert.ToString(value, CultureInfo.InvariantCulture), out valueNumber))
                    return false;
                return FlexibleFilterMatcher.TryParseAmount(query, out queryNumber) ||
                       decimal.TryParse((query ?? string.Empty).Replace(",", string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out queryNumber) ||
                       decimal.TryParse(query, NumberStyles.Number, CultureInfo.CurrentCulture, out queryNumber);
            }
            catch { return false; }
        }

        private static bool ValuesEqual(object? first, object? second)
        {
            if (ReferenceEquals(first, second)) return true;
            if (first is null || second is null) return false;
            if (first is string || second is string)
                return string.Equals(Convert.ToString(first)?.Trim(), Convert.ToString(second)?.Trim(), StringComparison.CurrentCultureIgnoreCase);
            if (first is DateTime firstDate && second is DateTime secondDate) return firstDate == secondDate;
            return first.Equals(second);
        }

        private static bool TryDate(object? value, out DateTime date) => DataGridColumnFilterBehavior.TryConvertDate(value, out date);
    }

    private enum FilterKind
    {
        Exact,
        Blank,
        NonBlank,
        DateRange,
        Advanced,
        Multi
    }
}
