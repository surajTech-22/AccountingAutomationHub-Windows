using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Infrastructure.Persistence;

namespace AccountingAutomationHub.Desktop.Controls;

public sealed class CachedPageHost : Grid
{
    private static readonly IEasingFunction EntryEase = CreateFrozenEase(EasingMode.EaseOut);
    private static readonly IEasingFunction ExitEase = CreateFrozenEase(EasingMode.EaseIn);

    private readonly Dictionary<object, ContentPresenter> _cache =
        new(ReferenceEqualityComparer.Instance);
    private object? _activePage;
    private ContentPresenter? _activePresenter;
    private int _transitionGeneration;

    public static readonly DependencyProperty ContentProperty =
        DependencyProperty.Register(
            nameof(Content),
            typeof(object),
            typeof(CachedPageHost),
            new PropertyMetadata(null, OnContentChanged));

    public object? Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    // Fix137 R46 R9: shell shortcuts must inspect only the currently visible page.
    // CachedPageHost intentionally retains light page visual trees, so searching the whole
    // host can otherwise discover a hidden Dashboard search control from an older page.
    public DependencyObject? ActiveVisualRoot => _activePresenter;
    public object? ActivePage => _activePage;

    private static void OnContentChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not CachedPageHost host) return;
        host.Show(args.NewValue);
    }

    private void Show(object? page)
    {
        var stopwatch = Stopwatch.StartNew();
        var generation = ++_transitionGeneration;
        var previousPresenter = _activePresenter;
        var previousPage = _activePage;

        // Journal, GST and Purchase are the three heaviest accounting workspaces.
        // Keeping all three WPF visual trees alive at once retains DataGrid containers,
        // popup/search controls and their collection subscriptions.  The ViewModels are
        // already long-lived in MainWindowViewModel, so release only the old visual tree
        // when navigating away; data/edit state in the ViewModel remains authoritative.
        var releasedPrevious = ReleaseTransientActiveVisualIfNeeded(page);
        if (releasedPrevious)
            previousPresenter = null;

        if (!_cache.TryGetValue(page ?? new object(), out var incomingLookup))
            incomingLookup = null;

        foreach (var cached in _cache.Values)
        {
            if (ReferenceEquals(cached, previousPresenter) || ReferenceEquals(cached, incomingLookup))
                continue;
            ResetAndCollapse(cached);
        }

        _activePage = page;
        _activePresenter = null;

        if (page is null)
        {
            if (previousPresenter is not null)
                ResetAndCollapse(previousPresenter);
            stopwatch.Stop();
            return;
        }

        if (!_cache.TryGetValue(page, out var presenter))
        {
            presenter = new ContentPresenter
            {
                Content = page,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Visibility = Visibility.Collapsed
            };
            _cache[page] = presenter;
            Children.Add(presenter);
        }

        _activePresenter = presenter;
        var isSamePage = ReferenceEquals(previousPage, page) && ReferenceEquals(previousPresenter, presenter);
        if (previousPresenter is not null && !isSamePage && Children.Contains(previousPresenter))
            AnimateExit(previousPresenter, generation);

        var translate = EnsureTranslateTransform(presenter);
        presenter.BeginAnimation(OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        presenter.IsHitTestVisible = true;
        presenter.Visibility = Visibility.Visible;

        if (!isSamePage && IsLoaded)
        {
            presenter.Opacity = 0;
            translate.Y = 10;
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(185)) { EasingFunction = EntryEase };
            var slideIn = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(185)) { EasingFunction = EntryEase };
            presenter.BeginAnimation(OpacityProperty, fadeIn);
            translate.BeginAnimation(TranslateTransform.YProperty, slideIn);
        }
        else
        {
            presenter.Opacity = 1;
            translate.Y = 0;
        }

        stopwatch.Stop();
        WriteTiming(page.GetType().Name, stopwatch.ElapsedMilliseconds, _cache.Count);
    }

    private void AnimateExit(ContentPresenter outgoing, int expectedGeneration)
    {
        if (!IsLoaded || outgoing.Visibility != Visibility.Visible)
        {
            ResetAndCollapse(outgoing);
            return;
        }

        var translate = EnsureTranslateTransform(outgoing);
        outgoing.IsHitTestVisible = false;
        outgoing.BeginAnimation(OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);

        var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(90)) { EasingFunction = ExitEase };
        var slideOut = new DoubleAnimation(-6, TimeSpan.FromMilliseconds(90)) { EasingFunction = ExitEase };
        fadeOut.Completed += (_, _) =>
        {
            if (_transitionGeneration == expectedGeneration || !ReferenceEquals(_activePresenter, outgoing))
                ResetAndCollapse(outgoing);
        };
        outgoing.BeginAnimation(OpacityProperty, fadeOut);
        translate.BeginAnimation(TranslateTransform.YProperty, slideOut);
    }

    private static void ResetAndCollapse(ContentPresenter presenter)
    {
        presenter.BeginAnimation(OpacityProperty, null);
        var translate = EnsureTranslateTransform(presenter);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        presenter.Opacity = 1;
        translate.Y = 0;
        presenter.IsHitTestVisible = true;
        presenter.Visibility = Visibility.Collapsed;
    }

    private static TranslateTransform EnsureTranslateTransform(ContentPresenter presenter)
    {
        if (presenter.RenderTransform is TranslateTransform t && !t.IsFrozen)
            return t;
        var created = new TranslateTransform(0, 0);
        presenter.RenderTransform = created;
        return created;
    }

    private static IEasingFunction CreateFrozenEase(EasingMode mode)
    {
        var ease = new QuadraticEase { EasingMode = mode };
        ease.Freeze();
        return ease;
    }

    private bool ReleaseTransientActiveVisualIfNeeded(object? nextPage)
    {
        if (_activePage is null || _activePresenter is null || ReferenceEquals(_activePage, nextPage))
            return false;
        if (!IsTransientHeavyPage(_activePage))
            return false;

        ResetAndCollapse(_activePresenter);
        Children.Remove(_activePresenter);
        _activePresenter.Content = null;
        _cache.Remove(_activePage);
        _activePresenter = null;
        _activePage = null;
        return true;
    }

    private static bool IsTransientHeavyPage(object page) =>
        page is JournalViewModel or GstReconciliationViewModel or PurchaseImportViewModel;

    private static void WriteTiming(string pageName, long elapsedMilliseconds, int cachedPages)
    {
        try
        {
            var logFolder = Path.Combine(ApplicationDataPaths.RootFolder, "Logs");
            Directory.CreateDirectory(logFolder);
            var line = $"{DateTime.Now:O}\t{pageName}\t{elapsedMilliseconds} ms\tcache={cachedPages}{Environment.NewLine}";
            _ = Task.Run(() => File.AppendAllText(Path.Combine(logFolder, "navigation-performance.log"), line));
        }
        catch
        {
            // Navigation must never fail because diagnostic logging failed.
        }
    }

    private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
    {
        public static ReferenceEqualityComparer Instance { get; } = new();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
