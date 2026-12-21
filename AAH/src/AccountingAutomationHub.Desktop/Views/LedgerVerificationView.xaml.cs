using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.Behaviors;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Reconciliation;

namespace AccountingAutomationHub.Desktop.Views;

public static class LedgerBlockColumn
{
    public static readonly DependencyProperty KindProperty =
        DependencyProperty.RegisterAttached(
            "Kind",
            typeof(LedgerVerificationBlockKind?),
            typeof(LedgerBlockColumn),
            new PropertyMetadata(null));

    public static void SetKind(DependencyObject element, LedgerVerificationBlockKind? value) =>
        element.SetValue(KindProperty, value);

    public static LedgerVerificationBlockKind? GetKind(DependencyObject element) =>
        (LedgerVerificationBlockKind?)element.GetValue(KindProperty);
}

public partial class LedgerVerificationView : UserControl
{
    private const string BlockDragDataFormat = "AAH.LedgerVerification.BlockKind";

    private LedgerVerificationViewModel? _subscribedVm;
    private bool _isApplyingColumnLayout;
    private Point? _blockDragStartPoint;
    private LedgerVerificationBlockKind? _draggingBlockKind;
    private List<(LedgerVerificationBlockKind Kind, int StartIndex, int EndIndex)> _lastLineGridBlockRanges = [];

    public LedgerVerificationView()
    {
        InitializeComponent();
        Loaded += LedgerVerificationView_Loaded;
        Unloaded += LedgerVerificationView_Unloaded;
        DataContextChanged += LedgerVerificationView_DataContextChanged;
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

    private void LedgerVerificationView_Loaded(object sender, RoutedEventArgs e)
    {
        AttachVmSubscription(DataContext as LedgerVerificationViewModel);
        DataGridColumnFilterBehavior.RowVisibilityStateChanged -= Grid_RowVisibilityStateChanged;
        DataGridColumnFilterBehavior.RowVisibilityStateChanged += Grid_RowVisibilityStateChanged;
        ApplyBlockLayout();
        RefreshHiddenRowsPill();
    }

    private void LedgerVerificationView_Unloaded(object sender, RoutedEventArgs e)
    {
        DataGridColumnFilterBehavior.RowVisibilityStateChanged -= Grid_RowVisibilityStateChanged;
        AttachVmSubscription(null);
    }

    private void LedgerVerificationView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachVmSubscription(e.NewValue as LedgerVerificationViewModel);
        ApplyBlockLayout();
        RefreshHiddenRowsPill();
    }

    private void Grid_RowVisibilityStateChanged(object? sender, DataGrid grid)
    {
        if (ReferenceEquals(grid, LineMatchDataGrid))
            RefreshHiddenRowsPill();
    }

    private void RefreshHiddenRowsPill()
    {
        if (HiddenRowsStatusBorder is null || LineMatchDataGrid is null)
            return;

        var hiddenCount = DataGridColumnFilterBehavior.GetHiddenRowCount(LineMatchDataGrid);
        HiddenRowsStatusBorder.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (HiddenRowsCountText is not null)
            HiddenRowsCountText.Text = hiddenCount == 1 ? "1 hidden row" : $"{hiddenCount} hidden rows";
        if (ToggleShowHiddenRowsButton is not null)
            ToggleShowHiddenRowsButton.Content = DataGridColumnFilterBehavior.GetShowHiddenRows(LineMatchDataGrid)
                ? "Hide Dimmed"
                : "Show Hidden";
    }

    private void ToggleShowHiddenRows_Click(object sender, RoutedEventArgs e)
    {
        if (LineMatchDataGrid is not null)
            DataGridColumnFilterBehavior.ToggleShowHiddenRows(LineMatchDataGrid);
    }

    private void UnhideAllRows_Click(object sender, RoutedEventArgs e)
    {
        if (LineMatchDataGrid is not null)
            DataGridColumnFilterBehavior.UnhideAllRows(LineMatchDataGrid);
    }

    private void AttachVmSubscription(LedgerVerificationViewModel? vm)
    {
        if (ReferenceEquals(_subscribedVm, vm))
            return;
        if (_subscribedVm is not null)
            _subscribedVm.BlockLayoutChanged -= Vm_BlockLayoutChanged;
        _subscribedVm = vm;
        if (_subscribedVm is not null)
            _subscribedVm.BlockLayoutChanged += Vm_BlockLayoutChanged;
    }

    private void Vm_BlockLayoutChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
            ApplyBlockLayout();
        else
            Dispatcher.BeginInvoke(ApplyBlockLayout);
    }

    private void ApplyBlockLayout()
    {
        if (DataContext is not LedgerVerificationViewModel vm)
            return;

        if (DiffReconColumn is not null)
            DiffReconColumn.Header = vm.DiffColumnHeaderText;

        ApplyKpiCardsLayout(vm);
        ApplyGridBlockLayout(LineMatchDataGrid, vm, applySectionStyles: true, captureRanges: true);
        ApplyGridBlockLayout(DailyBalanceGrid, vm, applySectionStyles: true, captureRanges: false);
        ApplyGridBlockLayout(MonthlyClosingGrid, vm, applySectionStyles: true, captureRanges: false);
        ApplyGridBlockLayout(OverviewPartiesGrid, vm, applySectionStyles: true, captureRanges: false);
        ApplySplitViewLayout(vm);
        ApplyInspectorLayout(vm);
    }

    private static bool IsBlockKindVisible(LedgerVerificationViewModel vm, LedgerVerificationBlockKind kind) => kind switch
    {
        LedgerVerificationBlockKind.Statement => vm.ShowStatementBlock,
        LedgerVerificationBlockKind.Tally => vm.ShowTallyBlock,
        LedgerVerificationBlockKind.Aah => vm.ShowAahBlock,
        LedgerVerificationBlockKind.Reconciliation => vm.ShowReconciliationBlock,
        _ => true
    };

    private void ApplyKpiCardsLayout(LedgerVerificationViewModel vm)
    {
        if (KpiCardsGrid is null)
            return;

        var visibleCards = new List<FrameworkElement>(5);
        FrameworkElement?[] allCards = [KpiStatementCard, KpiTallyCard, KpiAahCard, KpiBreakdownCard, KpiBridgeCard];

        foreach (var card in allCards)
        {
            if (card is not null)
                card.Visibility = Visibility.Collapsed;
        }

        foreach (var kind in vm.OrderedBlockKinds)
        {
            if (!IsBlockKindVisible(vm, kind))
                continue;

            switch (kind)
            {
                case LedgerVerificationBlockKind.Statement when KpiStatementCard is not null:
                    visibleCards.Add(KpiStatementCard);
                    break;
                case LedgerVerificationBlockKind.Tally when KpiTallyCard is not null:
                    visibleCards.Add(KpiTallyCard);
                    break;
                case LedgerVerificationBlockKind.Aah when KpiAahCard is not null:
                    visibleCards.Add(KpiAahCard);
                    break;
                case LedgerVerificationBlockKind.Reconciliation:
                    if (KpiBreakdownCard is not null) visibleCards.Add(KpiBreakdownCard);
                    if (KpiBridgeCard is not null) visibleCards.Add(KpiBridgeCard);
                    break;
            }
        }

        KpiCardsGrid.ColumnDefinitions.Clear();
        for (var i = 0; i < visibleCards.Count; i++)
        {
            KpiCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var card = visibleCards[i];
            card.Visibility = Visibility.Visible;
            card.Margin = i == visibleCards.Count - 1 ? new Thickness(0) : new Thickness(0, 0, 8, 0);
            Grid.SetColumn(card, i);
        }
    }

    private void ApplyGridBlockLayout(
        DataGrid? grid,
        LedgerVerificationViewModel vm,
        bool applySectionStyles,
        bool captureRanges)
    {
        if (grid is null || grid.Columns.Count == 0)
            return;

        _isApplyingColumnLayout = true;
        try
        {
            var pinned = new List<DataGridColumn>();
            var byKind = new Dictionary<LedgerVerificationBlockKind, List<DataGridColumn>>();
            foreach (var col in grid.Columns)
            {
                var kind = LedgerBlockColumn.GetKind(col);
                if (kind is null)
                {
                    pinned.Add(col);
                }
                else
                {
                    if (!byKind.TryGetValue(kind.Value, out var list))
                    {
                        list = [];
                        byKind[kind.Value] = list;
                    }
                    list.Add(col);
                }
            }

            var orderedVisible = new List<DataGridColumn>(grid.Columns.Count);
            var hidden = new List<DataGridColumn>();
            var ranges = new List<(LedgerVerificationBlockKind Kind, int StartIndex, int EndIndex)>();

            foreach (var col in pinned)
            {
                col.Visibility = Visibility.Visible;
                orderedVisible.Add(col);
            }

            var visibleBlockSequence = 0;
            foreach (var kind in vm.OrderedBlockKinds)
            {
                if (!byKind.TryGetValue(kind, out var cols) || cols.Count == 0)
                    continue;

                if (!IsBlockKindVisible(vm, kind))
                {
                    foreach (var col in cols)
                    {
                        col.Visibility = Visibility.Collapsed;
                        hidden.Add(col);
                    }
                    continue;
                }

                var startIdx = orderedVisible.Count;
                var addDivider = applySectionStyles && visibleBlockSequence > 0;

                for (var i = 0; i < cols.Count; i++)
                {
                    var col = cols[i];
                    col.Visibility = Visibility.Visible;

                    if (applySectionStyles)
                    {
                        var isSectionStart = addDivider && i == 0;
                        col.HeaderStyle = ResolveSectionHeaderStyle(kind, isSectionStart);
                        col.CellStyle = isSectionStart ? ResolveSectionCellStyle(kind) : null;
                    }

                    orderedVisible.Add(col);
                }

                ranges.Add((kind, startIdx, orderedVisible.Count - 1));
                visibleBlockSequence++;
            }

            var finalOrder = new List<DataGridColumn>(orderedVisible.Count + hidden.Count);
            finalOrder.AddRange(orderedVisible);
            finalOrder.AddRange(hidden);

            for (var i = 0; i < finalOrder.Count; i++)
            {
                if (finalOrder[i].DisplayIndex != i)
                    finalOrder[i].DisplayIndex = i;
            }

            if (captureRanges)
                _lastLineGridBlockRanges = ranges;
        }
        finally
        {
            _isApplyingColumnLayout = false;
        }

        DataGridColumnFilterBehavior.RefreshTotals(grid);
    }

    private Style? ResolveSectionHeaderStyle(LedgerVerificationBlockKind kind, bool isSectionStart)
    {
        var key = (kind, isSectionStart) switch
        {
            (LedgerVerificationBlockKind.Statement, true) => "StmtSectionStartHeaderStyle",
            (LedgerVerificationBlockKind.Statement, false) => "StmtColumnHeaderStyle",
            (LedgerVerificationBlockKind.Aah, true) => "AahSectionStartHeaderStyle",
            (LedgerVerificationBlockKind.Aah, false) => "AahColumnHeaderStyle",
            (LedgerVerificationBlockKind.Tally, true) => "TallySectionStartHeaderStyle",
            (LedgerVerificationBlockKind.Tally, false) => "TallyColumnHeaderStyle",
            (LedgerVerificationBlockKind.Reconciliation, true) => "ReconSectionStartHeaderStyle",
            _ => "ReconColumnHeaderStyle"
        };
        return TryFindResource(key) as Style;
    }

    private Style? ResolveSectionCellStyle(LedgerVerificationBlockKind kind)
    {
        var key = kind switch
        {
            LedgerVerificationBlockKind.Statement => "StmtSectionStartCellStyle",
            LedgerVerificationBlockKind.Aah => "AahSectionStartCellStyle",
            LedgerVerificationBlockKind.Tally => "TallySectionStartCellStyle",
            LedgerVerificationBlockKind.Reconciliation => "ReconSectionStartCellStyle",
            _ => null
        };
        return key is null ? null : TryFindResource(key) as Style;
    }

    private void ApplySplitViewLayout(LedgerVerificationViewModel vm)
    {
        if (SplitPanesGrid is null || SplitStatementPane is null || SplitBookPane is null)
            return;

        if (SplitBookAahCol is not null)
            SplitBookAahCol.Visibility = vm.ShowAahBlock ? Visibility.Visible : Visibility.Collapsed;
        if (SplitBookTallyCol is not null)
            SplitBookTallyCol.Visibility = vm.ShowTallyBlock ? Visibility.Visible : Visibility.Collapsed;

        var showStmt = vm.ShowStatementBlock;
        var showBook = vm.ShowTallyBlock || vm.ShowAahBlock;

        if (showStmt && !showBook)
        {
            SplitStatementPane.Visibility = Visibility.Visible;
            SplitBookPane.Visibility = Visibility.Collapsed;
            if (SplitPaneSplitter is not null) SplitPaneSplitter.Visibility = Visibility.Collapsed;
            Grid.SetColumn(SplitStatementPane, 0);
            SplitCol0.Width = new GridLength(1, GridUnitType.Star);
            SplitColSep.Width = new GridLength(0);
            SplitCol2.Width = new GridLength(0);
            return;
        }

        if (!showStmt && showBook)
        {
            SplitStatementPane.Visibility = Visibility.Collapsed;
            SplitBookPane.Visibility = Visibility.Visible;
            if (SplitPaneSplitter is not null) SplitPaneSplitter.Visibility = Visibility.Collapsed;
            Grid.SetColumn(SplitBookPane, 2);
            SplitCol0.Width = new GridLength(0);
            SplitColSep.Width = new GridLength(0);
            SplitCol2.Width = new GridLength(1, GridUnitType.Star);
            return;
        }

        SplitStatementPane.Visibility = showStmt ? Visibility.Visible : Visibility.Collapsed;
        SplitBookPane.Visibility = showBook ? Visibility.Visible : Visibility.Collapsed;
        if (SplitPaneSplitter is not null)
            SplitPaneSplitter.Visibility = showStmt && showBook ? Visibility.Visible : Visibility.Collapsed;

        SplitCol0.Width = new GridLength(1, GridUnitType.Star);
        SplitColSep.Width = new GridLength(8);
        SplitCol2.Width = new GridLength(1, GridUnitType.Star);

        var order = vm.OrderedBlockKinds.ToList();
        var stmtIdx = order.IndexOf(LedgerVerificationBlockKind.Statement);
        var bookIndices = new List<int>(2);
        if (vm.ShowTallyBlock) bookIndices.Add(order.IndexOf(LedgerVerificationBlockKind.Tally));
        if (vm.ShowAahBlock) bookIndices.Add(order.IndexOf(LedgerVerificationBlockKind.Aah));
        var firstBookIdx = bookIndices.Where(i => i >= 0).DefaultIfEmpty(int.MaxValue).Min();

        if (firstBookIdx < stmtIdx)
        {
            Grid.SetColumn(SplitBookPane, 0);
            Grid.SetColumn(SplitStatementPane, 2);
        }
        else
        {
            Grid.SetColumn(SplitStatementPane, 0);
            Grid.SetColumn(SplitBookPane, 2);
        }
    }

    private void ApplyInspectorLayout(LedgerVerificationViewModel vm)
    {
        if (InspectorPanesGrid is null || InspectorAahPane is null || InspectorTallyPane is null)
            return;

        var showAah = vm.ShouldShowAahInInspector;
        var showTally = vm.ShowTallyBlock || vm.HasInspectedTallyDetail || !showAah;

        if (showAah && !showTally)
        {
            InspectorAahPane.Visibility = Visibility.Visible;
            InspectorTallyPane.Visibility = Visibility.Collapsed;
            Grid.SetColumn(InspectorAahPane, 0);
            InspectorCol0.Width = new GridLength(1, GridUnitType.Star);
            InspectorColSep.Width = new GridLength(0);
            InspectorCol2.Width = new GridLength(0);
            return;
        }

        if (!showAah)
        {
            InspectorAahPane.Visibility = Visibility.Collapsed;
            InspectorTallyPane.Visibility = Visibility.Visible;
            Grid.SetColumn(InspectorTallyPane, 2);
            InspectorCol0.Width = new GridLength(0);
            InspectorColSep.Width = new GridLength(0);
            InspectorCol2.Width = new GridLength(1, GridUnitType.Star);
            return;
        }

        InspectorAahPane.Visibility = Visibility.Visible;
        InspectorTallyPane.Visibility = Visibility.Visible;
        InspectorCol0.Width = new GridLength(1, GridUnitType.Star);
        InspectorColSep.Width = new GridLength(12);
        InspectorCol2.Width = new GridLength(1, GridUnitType.Star);

        var order = vm.OrderedBlockKinds.ToList();
        var aahIdx = order.IndexOf(LedgerVerificationBlockKind.Aah);
        var tallyIdx = order.IndexOf(LedgerVerificationBlockKind.Tally);
        if (tallyIdx >= 0 && aahIdx >= 0 && tallyIdx < aahIdx)
        {
            Grid.SetColumn(InspectorTallyPane, 0);
            Grid.SetColumn(InspectorAahPane, 2);
        }
        else
        {
            Grid.SetColumn(InspectorAahPane, 0);
            Grid.SetColumn(InspectorTallyPane, 2);
        }
    }

    private void LineMatchDataGrid_ColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (_isApplyingColumnLayout || DataContext is not LedgerVerificationViewModel vm)
            return;

        var movedKind = LedgerBlockColumn.GetKind(e.Column);
        if (movedKind is null || _lastLineGridBlockRanges.Count == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyBlockLayout);
            return;
        }

        var prevIndex = _lastLineGridBlockRanges.FindIndex(r => r.Kind == movedKind.Value);
        if (prevIndex < 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyBlockLayout);
            return;
        }

        var prevRange = _lastLineGridBlockRanges[prevIndex];
        var newIdx = e.Column.DisplayIndex;
        if (newIdx >= prevRange.StartIndex && newIdx <= prevRange.EndIndex)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyBlockLayout);
            return;
        }

        LedgerVerificationBlockKind? targetKind = null;
        if (newIdx < prevRange.StartIndex)
        {
            for (var i = 0; i < prevIndex; i++)
            {
                if (newIdx <= _lastLineGridBlockRanges[i].EndIndex)
                {
                    targetKind = _lastLineGridBlockRanges[i].Kind;
                    break;
                }
            }
            targetKind ??= _lastLineGridBlockRanges[0].Kind;
        }
        else
        {
            for (var i = _lastLineGridBlockRanges.Count - 1; i > prevIndex; i--)
            {
                if (newIdx >= _lastLineGridBlockRanges[i].StartIndex)
                {
                    targetKind = _lastLineGridBlockRanges[i].Kind;
                    break;
                }
            }
            targetKind ??= _lastLineGridBlockRanges[^1].Kind;
        }

        if (targetKind.HasValue && targetKind.Value != movedKind.Value)
            vm.MoveBlockToTarget(movedKind.Value, targetKind.Value);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyBlockLayout);
    }

    private void BlockChip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButtonBase(dep))
        {
            _blockDragStartPoint = null;
            _draggingBlockKind = null;
            return;
        }

        if (sender is FrameworkElement { DataContext: VerificationBlockLayoutItem item })
        {
            _blockDragStartPoint = e.GetPosition(this);
            _draggingBlockKind = item.Kind;
        }
    }

    private void BlockChip_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _blockDragStartPoint is null || _draggingBlockKind is null || sender is not DependencyObject dragSource)
            return;

        var pos = e.GetPosition(this);
        var diff = pos - _blockDragStartPoint.Value;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var kind = _draggingBlockKind.Value;
        _blockDragStartPoint = null;
        _draggingBlockKind = null;
        DragDrop.DoDragDrop(dragSource, new DataObject(BlockDragDataFormat, kind), DragDropEffects.Move);
    }

    private void BlockChip_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(BlockDragDataFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void BlockChip_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not LedgerVerificationViewModel vm ||
            sender is not FrameworkElement { DataContext: VerificationBlockLayoutItem targetItem } ||
            !e.Data.GetDataPresent(BlockDragDataFormat))
        {
            return;
        }

        if (e.Data.GetData(BlockDragDataFormat) is LedgerVerificationBlockKind sourceKind && sourceKind != targetItem.Kind)
            vm.MoveBlockToTarget(sourceKind, targetItem.Kind);

        e.Handled = true;
    }

    private static bool IsInsideButtonBase(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
                return true;
            if (source is Border)
                return false;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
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
