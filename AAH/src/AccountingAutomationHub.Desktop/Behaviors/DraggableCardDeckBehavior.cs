using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AccountingAutomationHub.Infrastructure.Settings;

namespace AccountingAutomationHub.Desktop.Behaviors;

/// <summary>
/// Attached behavior enabling drag-and-drop card reordering, right-click Move Left/Right,
/// card hide/show, and persistent layout storage on module KPI UniformGrid / Panel strips.
/// Interactive clicks (navigation / filter tiles) remain intact until drag exceeds threshold.
/// </summary>
public static class DraggableCardDeckBehavior
{
    private const string DragDataFormat = "AAH.DraggableCardDeck.CardKey";
    private const string MenuItemTag = "AAH_CARD_DECK_MENU_ITEM";

    public static readonly DependencyProperty DeckIdProperty = DependencyProperty.RegisterAttached(
        "DeckId",
        typeof(string),
        typeof(DraggableCardDeckBehavior),
        new PropertyMetadata(string.Empty, OnDeckIdChanged));

    private static readonly ConditionalWeakTable<Panel, DeckState> States = new();

    public static void SetDeckId(DependencyObject element, string value) => element.SetValue(DeckIdProperty, value ?? string.Empty);
    public static string GetDeckId(DependencyObject element) => (string)element.GetValue(DeckIdProperty);

    private static void OnDeckIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel panel) return;
        var hasId = !string.IsNullOrWhiteSpace(e.NewValue as string);
        if (hasId) Attach(panel);
        else Detach(panel);
    }

    private static void Attach(Panel panel)
    {
        if (States.TryGetValue(panel, out _)) return;
        States.Add(panel, new DeckState());
        panel.AllowDrop = true;
        panel.Loaded += Panel_Loaded;
        panel.PreviewMouseLeftButtonDown += Panel_PreviewMouseLeftButtonDown;
        panel.PreviewMouseMove += Panel_PreviewMouseMove;
        panel.PreviewMouseLeftButtonUp += Panel_PreviewMouseLeftButtonUp;
        panel.DragOver += Panel_DragOver;
        panel.Drop += Panel_Drop;
        panel.ContextMenuOpening += Panel_ContextMenuOpening;
    }

    private static void Detach(Panel panel)
    {
        if (!States.TryGetValue(panel, out _)) return;
        panel.Loaded -= Panel_Loaded;
        panel.PreviewMouseLeftButtonDown -= Panel_PreviewMouseLeftButtonDown;
        panel.PreviewMouseMove -= Panel_PreviewMouseMove;
        panel.PreviewMouseLeftButtonUp -= Panel_PreviewMouseLeftButtonUp;
        panel.DragOver -= Panel_DragOver;
        panel.Drop -= Panel_Drop;
        panel.ContextMenuOpening -= Panel_ContextMenuOpening;
        States.Remove(panel);
    }

    private static void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Panel panel && States.TryGetValue(panel, out var state))
        {
            InitializeOrRefreshDeck(panel, state);
        }
    }

    public static void RefreshDeck(Panel? panel)
    {
        if (panel is null) return;
        Attach(panel);
        if (States.TryGetValue(panel, out var state))
            InitializeOrRefreshDeck(panel, state);
    }

    public static bool MoveCardToTarget(Panel? panel, string sourceKey, string targetKey)
    {
        if (panel is null || string.IsNullOrWhiteSpace(sourceKey) || string.IsNullOrWhiteSpace(targetKey))
            return false;
        Attach(panel);
        if (!States.TryGetValue(panel, out var state)) return false;
        InitializeOrRefreshDeck(panel, state);

        if (string.Equals(sourceKey, targetKey, StringComparison.OrdinalIgnoreCase))
            return false;

        var srcIdx = state.CurrentOrder.FindIndex(k => k.Equals(sourceKey, StringComparison.OrdinalIgnoreCase));
        var dstIdx = state.CurrentOrder.FindIndex(k => k.Equals(targetKey, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0 || dstIdx < 0) return false;

        var item = state.CurrentOrder[srcIdx];
        state.CurrentOrder.RemoveAt(srcIdx);
        state.CurrentOrder.Insert(dstIdx, item);
        ApplyOrderAndVisibility(panel, state, persist: true);
        return true;
    }

    public static bool NudgeVisibleCard(Panel? panel, string cardKey, int delta)
    {
        if (panel is null || string.IsNullOrWhiteSpace(cardKey) || delta == 0) return false;
        Attach(panel);
        if (!States.TryGetValue(panel, out var state)) return false;
        InitializeOrRefreshDeck(panel, state);

        var visibleOrder = state.CurrentOrder.Where(k => !state.HiddenKeys.Contains(k)).ToList();
        var visibleIdx = visibleOrder.FindIndex(k => k.Equals(cardKey, StringComparison.OrdinalIgnoreCase));
        var targetVisibleIdx = visibleIdx + delta;
        if (visibleIdx < 0 || targetVisibleIdx < 0 || targetVisibleIdx >= visibleOrder.Count)
            return false;

        return MoveCardToTarget(panel, cardKey, visibleOrder[targetVisibleIdx]);
    }

    public static bool HideCard(Panel? panel, string cardKey)
    {
        if (panel is null || string.IsNullOrWhiteSpace(cardKey)) return false;
        Attach(panel);
        if (!States.TryGetValue(panel, out var state)) return false;
        InitializeOrRefreshDeck(panel, state);

        var visibleCount = state.CurrentOrder.Count(k => !state.HiddenKeys.Contains(k));
        if (visibleCount <= 1 || !state.CardsByKey.ContainsKey(cardKey))
            return false;

        if (!state.HiddenKeys.Add(cardKey))
            return false;

        ApplyOrderAndVisibility(panel, state, persist: true);
        return true;
    }

    public static bool ShowCard(Panel? panel, string cardKey)
    {
        if (panel is null || string.IsNullOrWhiteSpace(cardKey)) return false;
        Attach(panel);
        if (!States.TryGetValue(panel, out var state)) return false;
        InitializeOrRefreshDeck(panel, state);

        if (!state.HiddenKeys.Remove(cardKey))
            return false;

        ApplyOrderAndVisibility(panel, state, persist: true);
        return true;
    }

    public static void ResetDeck(Panel? panel)
    {
        if (panel is null) return;
        Attach(panel);
        if (!States.TryGetValue(panel, out var state)) return;
        InitializeOrRefreshDeck(panel, state);

        var deckId = GetDeckId(panel).Trim();
        if (deckId.Length > 0)
            UiGridLayoutStore.Default.ClearCardDeckLayout(deckId);

        state.CurrentOrder.Clear();
        state.CurrentOrder.AddRange(state.DefaultOrder);
        state.HiddenKeys.Clear();
        ApplyOrderAndVisibility(panel, state, persist: false);
    }

    public static IReadOnlyList<string> GetVisibleCardKeys(Panel? panel)
    {
        if (panel is null || !States.TryGetValue(panel, out var state)) return [];
        InitializeOrRefreshDeck(panel, state);
        return state.CurrentOrder.Where(k => !state.HiddenKeys.Contains(k)).ToArray();
    }

    public static IReadOnlyList<string> GetHiddenCardKeys(Panel? panel)
    {
        if (panel is null || !States.TryGetValue(panel, out var state)) return [];
        InitializeOrRefreshDeck(panel, state);
        return state.CurrentOrder.Where(k => state.HiddenKeys.Contains(k)).ToArray();
    }

    private static void InitializeOrRefreshDeck(Panel panel, DeckState state)
    {
        if (!state.Initialized && panel.Children.Count > 0)
        {
            state.Initialized = true;
            if (panel is UniformGrid ug)
                state.DefaultUniformColumns = ug.Columns;

            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < panel.Children.Count; i++)
            {
                if (panel.Children[i] is not FrameworkElement fe) continue;

                var title = ExtractCardTitle(fe, i);
                var rawKey = !string.IsNullOrWhiteSpace(fe.Tag as string) ? ((string)fe.Tag).Trim()
                    : !string.IsNullOrWhiteSpace(fe.Name) ? fe.Name.Trim()
                    : title;

                seen.TryGetValue(rawKey, out var count);
                count++;
                seen[rawKey] = count;
                var uniqueKey = count == 1 ? rawKey : $"{rawKey}#{count}";

                state.DefaultOrder.Add(uniqueKey);
                state.CardsByKey[uniqueKey] = new CardDescriptor(fe, uniqueKey, title, fe.Margin);
            }

            state.HasTrailingZeroMargin = state.DefaultOrder.Count >= 2 &&
                state.CardsByKey[state.DefaultOrder[0]].OriginalMargin.Right > 0d &&
                Math.Abs(state.CardsByKey[state.DefaultOrder[^1]].OriginalMargin.Right) < 0.01d;
            state.CardGapRight = state.HasTrailingZeroMargin
                ? state.CardsByKey[state.DefaultOrder[0]].OriginalMargin.Right
                : 0d;

            state.CurrentOrder.Clear();
            state.CurrentOrder.AddRange(state.DefaultOrder);

            var deckId = GetDeckId(panel).Trim();
            if (deckId.Length > 0)
            {
                var saved = UiGridLayoutStore.Default.GetCardDeckLayout(deckId);
                if (saved is not null)
                {
                    var reordered = new List<string>(state.DefaultOrder.Count);
                    foreach (var k in saved.CardOrder)
                    {
                        if (state.CardsByKey.ContainsKey(k) && !reordered.Contains(k, StringComparer.OrdinalIgnoreCase))
                            reordered.Add(k);
                    }
                    foreach (var k in state.DefaultOrder)
                    {
                        if (!reordered.Contains(k, StringComparer.OrdinalIgnoreCase))
                            reordered.Add(k);
                    }
                    state.CurrentOrder.Clear();
                    state.CurrentOrder.AddRange(reordered);

                    state.HiddenKeys.Clear();
                    foreach (var h in saved.HiddenCards)
                    {
                        if (state.CardsByKey.ContainsKey(h))
                            state.HiddenKeys.Add(h);
                    }

                    // Keep at least one card visible.
                    if (state.HiddenKeys.Count >= state.CurrentOrder.Count && state.CurrentOrder.Count > 0)
                        state.HiddenKeys.Remove(state.CurrentOrder[0]);
                }
            }
        }

        if (state.Initialized)
            ApplyOrderAndVisibility(panel, state, persist: false);
    }

    private static void ApplyOrderAndVisibility(Panel panel, DeckState state, bool persist)
    {
        if (state.CurrentOrder.Count == 0) return;

        var visibleElements = new List<FrameworkElement>(state.CurrentOrder.Count);
        var orderedElements = new List<FrameworkElement>(state.CurrentOrder.Count);
        foreach (var key in state.CurrentOrder)
        {
            if (!state.CardsByKey.TryGetValue(key, out var card)) continue;
            var visible = !state.HiddenKeys.Contains(key);
            card.Element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            orderedElements.Add(card.Element);
            if (visible) visibleElements.Add(card.Element);
        }

        if (panel.Children.Count == orderedElements.Count)
        {
            var needsChildReorder = false;
            for (var i = 0; i < orderedElements.Count; i++)
            {
                if (!ReferenceEquals(panel.Children[i], orderedElements[i]))
                {
                    needsChildReorder = true;
                    break;
                }
            }

            if (needsChildReorder)
            {
                panel.Children.Clear();
                foreach (var el in orderedElements)
                    panel.Children.Add(el);
            }
        }

        if (state.HasTrailingZeroMargin && visibleElements.Count > 0)
        {
            for (var i = 0; i < state.CurrentOrder.Count; i++)
            {
                var card = state.CardsByKey[state.CurrentOrder[i]];
                if (card.Element.Visibility != Visibility.Visible) continue;
                var m = card.OriginalMargin;
                var isLastVisible = ReferenceEquals(card.Element, visibleElements[^1]);
                card.Element.Margin = new Thickness(m.Left, m.Top, isLastVisible ? 0d : state.CardGapRight, m.Bottom);
            }
        }

        if (panel is UniformGrid uniformGrid)
        {
            uniformGrid.Columns = state.DefaultUniformColumns > 0
                ? Math.Min(state.DefaultUniformColumns, Math.Max(1, visibleElements.Count))
                : Math.Max(1, visibleElements.Count);
        }

        if (persist)
        {
            var deckId = GetDeckId(panel).Trim();
            if (deckId.Length > 0)
                UiGridLayoutStore.Default.SaveCardDeckLayout(deckId, state.CurrentOrder, state.HiddenKeys.ToArray());
        }
    }

    private static void Panel_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Panel panel || !States.TryGetValue(panel, out var state)) return;
        InitializeOrRefreshDeck(panel, state);
        var card = FindDirectCard(panel, state, e.OriginalSource as DependencyObject);
        if (card is null)
        {
            state.DragStartPoint = null;
            state.DragSourceKey = null;
            return;
        }

        state.DragStartPoint = e.GetPosition(panel);
        state.DragSourceKey = card.Key;
    }

    private static void Panel_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Panel panel || !States.TryGetValue(panel, out var state)) return;
        if (e.LeftButton != MouseButtonState.Pressed || state.DragStartPoint is null || state.DragSourceKey is null)
            return;

        var pos = e.GetPosition(panel);
        var diff = pos - state.DragStartPoint.Value;
        var minH = Math.Max(8d, SystemParameters.MinimumHorizontalDragDistance * 2d);
        var minV = Math.Max(8d, SystemParameters.MinimumVerticalDragDistance * 2d);
        if (Math.Abs(diff.X) < minH && Math.Abs(diff.Y) < minV)
            return;

        var sourceKey = state.DragSourceKey;
        state.DragStartPoint = null;
        state.DragSourceKey = null;

        if (state.CardsByKey.TryGetValue(sourceKey, out var card))
            DragDrop.DoDragDrop(card.Element, new DataObject(DragDataFormat, sourceKey), DragDropEffects.Move);
    }

    private static void Panel_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Panel panel && States.TryGetValue(panel, out var state))
        {
            state.DragStartPoint = null;
            state.DragSourceKey = null;
        }
    }

    private static void Panel_DragOver(object sender, DragEventArgs e)
    {
        if (sender is not Panel panel || !States.TryGetValue(panel, out var state) || !e.Data.GetDataPresent(DragDataFormat))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var target = FindDirectCard(panel, state, e.OriginalSource as DependencyObject);
        var sourceKey = e.Data.GetData(DragDataFormat) as string;
        e.Effects = target is not null && !string.IsNullOrWhiteSpace(sourceKey) && !target.Key.Equals(sourceKey, StringComparison.OrdinalIgnoreCase)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private static void Panel_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Panel panel || !States.TryGetValue(panel, out var state) || !e.Data.GetDataPresent(DragDataFormat))
            return;

        var target = FindDirectCard(panel, state, e.OriginalSource as DependencyObject);
        var sourceKey = e.Data.GetData(DragDataFormat) as string;
        if (target is not null && !string.IsNullOrWhiteSpace(sourceKey))
        {
            MoveCardToTarget(panel, sourceKey, target.Key);
            e.Handled = true;
        }
    }

    private static void Panel_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Panel panel || !States.TryGetValue(panel, out var state)) return;
        InitializeOrRefreshDeck(panel, state);
        var clickedCard = FindDirectCard(panel, state, e.OriginalSource as DependencyObject);

        var existingMenu = clickedCard?.Element.ContextMenu ?? panel.ContextMenu;
        var menu = existingMenu ?? new ContextMenu { PlacementTarget = (UIElement?)clickedCard?.Element ?? panel };
        if (existingMenu is not null)
            StripTaggedMenuItems(existingMenu);
        else if (menu.Items.Count > 0)
            menu.Items.Clear();

        if (existingMenu is not null && menu.Items.Count > 0)
            menu.Items.Add(TagItem(new Separator()));

        var visibleOrder = state.CurrentOrder.Where(k => !state.HiddenKeys.Contains(k)).ToList();
        if (clickedCard is not null)
        {
            var idx = visibleOrder.FindIndex(k => k.Equals(clickedCard.Key, StringComparison.OrdinalIgnoreCase));

            var moveLeft = new MenuItem { Header = $"Move '{clickedCard.Title}' Left  ◀", IsEnabled = idx > 0 };
            moveLeft.Click += (_, _) => NudgeVisibleCard(panel, clickedCard.Key, -1);
            menu.Items.Add(TagItem(moveLeft));

            var moveRight = new MenuItem { Header = $"Move '{clickedCard.Title}' Right  ▶", IsEnabled = idx >= 0 && idx < visibleOrder.Count - 1 };
            moveRight.Click += (_, _) => NudgeVisibleCard(panel, clickedCard.Key, 1);
            menu.Items.Add(TagItem(moveRight));

            var hideItem = new MenuItem
            {
                Header = $"Hide '{clickedCard.Title}' Card",
                IsEnabled = visibleOrder.Count > 1
            };
            hideItem.Click += (_, _) => HideCard(panel, clickedCard.Key);
            menu.Items.Add(TagItem(hideItem));
        }

        if (state.HiddenKeys.Count > 0)
        {
            var showSubmenu = new MenuItem { Header = $"Show Hidden Cards ({state.HiddenKeys.Count})" };
            foreach (var hiddenKey in state.CurrentOrder.Where(k => state.HiddenKeys.Contains(k)).ToArray())
            {
                if (!state.CardsByKey.TryGetValue(hiddenKey, out var hiddenCard)) continue;
                var showSingle = new MenuItem { Header = $"Show '{hiddenCard.Title}'" };
                showSingle.Click += (_, _) => ShowCard(panel, hiddenKey);
                showSubmenu.Items.Add(showSingle);
            }
            showSubmenu.Items.Add(new Separator());
            var showAll = new MenuItem { Header = "Show All Cards", FontWeight = FontWeights.SemiBold };
            showAll.Click += (_, _) =>
            {
                state.HiddenKeys.Clear();
                ApplyOrderAndVisibility(panel, state, persist: true);
            };
            showSubmenu.Items.Add(showAll);
            menu.Items.Add(TagItem(showSubmenu));
        }

        menu.Items.Add(TagItem(new Separator()));
        var resetItem = new MenuItem { Header = "Reset Card Placement" };
        resetItem.Click += (_, _) => ResetDeck(panel);
        menu.Items.Add(TagItem(resetItem));

        if (existingMenu is null)
        {
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private static CardDescriptor? FindDirectCard(Panel panel, DeckState state, DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null && !ReferenceEquals(current, panel))
        {
            var parent = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
            if (ReferenceEquals(parent, panel) && current is FrameworkElement fe)
                return state.CardsByKey.Values.FirstOrDefault(c => ReferenceEquals(c.Element, fe));
            current = parent;
        }
        return null;
    }

    private static string ExtractCardTitle(FrameworkElement element, int index)
    {
        var texts = new List<string>();
        CollectTextBlocks(element, texts);
        foreach (var text in texts)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0 || IsLikelyNumericMetric(trimmed))
                continue;
            return trimmed.Length > 40 ? trimmed[..40] + "…" : trimmed;
        }

        if (element.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
            return tag.Trim();

        return $"Card {index + 1}";
    }

    private static void CollectTextBlocks(DependencyObject node, List<string> output)
    {
        if (node is TextBlock tb)
        {
            if (!string.IsNullOrWhiteSpace(tb.Text))
                output.Add(tb.Text);
            return;
        }

        var childCount = node is Visual ? VisualTreeHelper.GetChildrenCount(node) : 0;
        if (childCount > 0)
        {
            for (var i = 0; i < childCount; i++)
                CollectTextBlocks(VisualTreeHelper.GetChild(node, i), output);
            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dep)
                CollectTextBlocks(dep, output);
        }
    }

    private static bool IsLikelyNumericMetric(string text)
    {
        var clean = text.Replace("₹", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace("%", string.Empty, StringComparison.Ordinal)
            .Replace("Dr", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Cr", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();
        if (clean.Length == 0 || clean == "-") return true;
        return decimal.TryParse(clean, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    private static T TagItem<T>(T item) where T : FrameworkElement
    {
        item.Tag = MenuItemTag;
        return item;
    }

    private static void StripTaggedMenuItems(ContextMenu menu)
    {
        for (var i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is FrameworkElement fe && Equals(fe.Tag, MenuItemTag))
                menu.Items.RemoveAt(i);
        }
    }

    private sealed class DeckState
    {
        public bool Initialized { get; set; }
        public int DefaultUniformColumns { get; set; }
        public bool HasTrailingZeroMargin { get; set; }
        public double CardGapRight { get; set; }
        public List<string> DefaultOrder { get; } = [];
        public List<string> CurrentOrder { get; } = [];
        public HashSet<string> HiddenKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CardDescriptor> CardsByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Point? DragStartPoint { get; set; }
        public string? DragSourceKey { get; set; }
    }

    private sealed record CardDescriptor(FrameworkElement Element, string Key, string Title, Thickness OriginalMargin);
}
