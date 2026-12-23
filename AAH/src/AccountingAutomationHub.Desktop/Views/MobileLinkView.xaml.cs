using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Desktop.Services;

namespace AccountingAutomationHub.Desktop.Views;

public partial class MobileLinkView : UserControl
{
    private readonly DispatcherTimer _scannerAnimTimer;
    private readonly DateTime _animEpochUtc = DateTime.UtcNow;
    private DateTime _previewBurstUntilUtc = DateTime.MinValue;
    private MobileLinkViewModel? _observedVm;
    private int _confirmAnimVersion;

    private static readonly Brush LaserEdgeBrush = FreezeBrush("#10B981");
    private static readonly Brush GridStrokeBrush = FreezeBrush("#6638BDF8");
    private static readonly Brush GridNodeBrush = FreezeBrush("#3B82F6");
    private static readonly Brush GlassShadeBrush = FreezeBrush("#52020617");
    private static readonly Brush GlassArcBrush = FreezeBrush("#E2E8F0");
    private static readonly Brush BatchBadgeBgBrush = FreezeBrush("#CC059669");
    private static readonly Brush BatchBadgeBorderBrush = FreezeBrush("#6EE7B7");

    private static Brush FreezeBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    public MobileLinkView()
    {
        InitializeComponent();
        _scannerAnimTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _scannerAnimTimer.Tick += OnScannerAnimationTick;
        Loaded += (_, _) => UpdateScannerAnimationTimer(triggerBurst: true);
        Unloaded += (_, _) =>
        {
            StopScannerAnimation();
            ResetConfirmedOverlay();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) UpdateScannerAnimationTimer(triggerBurst: true);
            else StopScannerAnimation();
        };
        DataContextChanged += OnViewModelDataContextChanged;
    }

    private double? _savedQueueScrollOffset;
    private bool _isQueueRefreshing;
    private string _lastScrolledScanId = string.Empty;

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is ScrollViewer sv) return sv;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindDescendantScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    private void OnVmQueueRefreshStarting(object? sender, EventArgs e)
    {
        _isQueueRefreshing = true;
        var sv = FindDescendantScrollViewer(QueueListBox);
        _savedQueueScrollOffset = sv?.VerticalOffset;
    }

    private void OnVmQueueRefreshCompleted(object? sender, EventArgs e)
    {
        var savedOffset = _savedQueueScrollOffset;
        _savedQueueScrollOffset = null;
        _isQueueRefreshing = false;
        if (savedOffset is { } off && off > 0.0)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var sv = FindDescendantScrollViewer(QueueListBox);
                if (sv is not null)
                    sv.ScrollToVerticalOffset(Math.Min(off, sv.ScrollableHeight));
            }), DispatcherPriority.Loaded);
        }
    }

    private void OnViewModelDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnObservedViewModelPropertyChanged;
            _observedVm.InvoiceConfirmed -= OnVmInvoiceConfirmed;
            _observedVm.InvoiceRejected -= OnVmInvoiceRejected;
            _observedVm.ActionNotice -= OnVmActionNotice;
            _observedVm.QueueRefreshStarting -= OnVmQueueRefreshStarting;
            _observedVm.QueueRefreshCompleted -= OnVmQueueRefreshCompleted;
        }
        _observedVm = DataContext as MobileLinkViewModel;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnObservedViewModelPropertyChanged;
            _observedVm.InvoiceConfirmed += OnVmInvoiceConfirmed;
            _observedVm.InvoiceRejected += OnVmInvoiceRejected;
            _observedVm.ActionNotice += OnVmActionNotice;
            _observedVm.QueueRefreshStarting += OnVmQueueRefreshStarting;
            _observedVm.QueueRefreshCompleted += OnVmQueueRefreshCompleted;
        }
        UpdateScannerAnimationTimer(triggerBurst: true);
    }

    private void OnObservedViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileLinkViewModel.ScannerAnimationStyle) or
            nameof(MobileLinkViewModel.ScanImageSource) or
            nameof(MobileLinkViewModel.AgentPhotoSource))
        {
            UpdateScannerAnimationTimer(triggerBurst: true);
        }
        else if (e.PropertyName is nameof(MobileLinkViewModel.IsScannerProcessing) or
                 nameof(MobileLinkViewModel.HasAnyQueueScanning))
        {
            UpdateScannerAnimationTimer(triggerBurst: false);
        }
    }

    private void UpdateScannerAnimationTimer(bool triggerBurst)
    {
        if (triggerBurst)
            _previewBurstUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
        if (!IsLoaded || !IsVisible || _observedVm is null)
        {
            StopScannerAnimation();
            return;
        }
        if (_observedVm.IsScannerProcessing || _observedVm.HasAnyQueueScanning || DateTime.UtcNow < _previewBurstUntilUtc)
        {
            if (!_scannerAnimTimer.IsEnabled)
                _scannerAnimTimer.Start();
            RenderScannerOverlays();
        }
        else
        {
            StopScannerAnimation();
        }
    }

    private void StopScannerAnimation()
    {
        _scannerAnimTimer.Stop();
        ScannerOverlayCanvas?.Children.Clear();
        AgentPhotoOverlayCanvas?.Children.Clear();
        ClearQueueScannerCanvases();
    }

    private void OnScannerAnimationTick(object? sender, EventArgs e)
    {
        if (!IsLoaded || !IsVisible || _observedVm is null ||
            (!_observedVm.IsScannerProcessing && !_observedVm.HasAnyQueueScanning && DateTime.UtcNow >= _previewBurstUntilUtc))
        {
            StopScannerAnimation();
            return;
        }
        RenderScannerOverlays();
    }

    private void RenderScannerOverlays()
    {
        if (_observedVm is null) return;
        var t = (DateTime.UtcNow - _animEpochUtc).TotalSeconds;
        var style = _observedVm.ScannerAnimationStyle;
        if (_observedVm.ScanImageSource is not null && ScannerOverlayCanvas is not null)
            DrawScannerStyle(ScannerOverlayCanvas, style, t, _observedVm.IsScannerProcessing);
        else
            ScannerOverlayCanvas?.Children.Clear();

        if (_observedVm.AgentPhotoSource is not null && AgentPhotoOverlayCanvas is not null)
            DrawScannerStyle(AgentPhotoOverlayCanvas, style, t, _observedVm.IsScannerProcessing);
        else
            AgentPhotoOverlayCanvas?.Children.Clear();

        RenderQueueScannerCanvases(style, t);
    }

    private void RenderQueueScannerCanvases(string style, double t)
    {
        static void RenderForItemsControl(ItemsControl? ic, string st, double timeSec)
        {
            if (ic is null || !ic.IsVisible) return;
            for (var i = 0; i < ic.Items.Count; i++)
            {
                if (ic.ItemContainerGenerator.ContainerFromIndex(i) is not DependencyObject container)
                    continue;
                var canvas = FindTaggedCanvas(container, "QueueScannerCanvas");
                if (canvas is null) continue;

                var item = ic.Items[i] as AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem;
                if (item is { IsScanning: true })
                    DrawScannerStyle(canvas, st, timeSec, activeOcr: true, compactCard: true);
                else
                    canvas.Children.Clear();
            }
        }

        RenderForItemsControl(QueueListBox, style, t);
        RenderForItemsControl(GridAutoFitItems, style, t);
        RenderForItemsControl(GridManualUniformItems, style, t);
    }

    private void ClearQueueScannerCanvases()
    {
        static void ClearForItemsControl(ItemsControl? ic)
        {
            if (ic is null) return;
            for (var i = 0; i < ic.Items.Count; i++)
            {
                if (ic.ItemContainerGenerator.ContainerFromIndex(i) is DependencyObject container)
                    FindTaggedCanvas(container, "QueueScannerCanvas")?.Children.Clear();
            }
        }

        ClearForItemsControl(QueueListBox);
        ClearForItemsControl(GridAutoFitItems);
        ClearForItemsControl(GridManualUniformItems);
    }

    private static Canvas? FindTaggedCanvas(DependencyObject root, string tag)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Canvas c && string.Equals(c.Tag?.ToString(), tag, StringComparison.Ordinal))
                return c;
            var nested = FindTaggedCanvas(child, tag);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static void DrawScannerStyle(Canvas canvas, string style, double t, bool activeOcr, bool compactCard = false)
    {
        canvas.Children.Clear();
        var w = canvas.ActualWidth;
        var h = canvas.ActualHeight;
        if (w < 40 || h < 40) return;

        var padX = compactCard ? 4.0 : Math.Clamp(w * 0.06, 12, 34);
        var padY = compactCard ? 4.0 : Math.Clamp(h * 0.06, 12, 34);
        var left = padX;
        var top = padY;
        var width = Math.Max(20, w - padX * 2);
        var height = Math.Max(20, h - padY * 2);
        var arm = compactCard ? 10.0 : Math.Clamp(Math.Min(width, height) * 0.08, 14, 34);
        var strokeThick = compactCard ? 1.8 : 2.4;
        var sweep = 0.5 - 0.5 * Math.Cos(t * (compactCard ? 3.0 : 2.4));

        if (style == "Minimal Glass")
        {
            var outer = new RectangleGeometry(new Rect(0, 0, w, h));
            var inner = new RectangleGeometry(new Rect(left, top, width, height), compactCard ? 6 : 10, compactCard ? 6 : 10);
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(outer);
            group.Children.Add(inner);
            canvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = group,
                Fill = GlassShadeBrush,
                Opacity = compactCard ? 0.38 : 1.0
            });
            AddCornerBrackets(canvas, left, top, width, height, arm, GlassArcBrush, strokeThick + 0.4 * Math.Sin(t * 3.0));
            return;
        }

        if (style == "Neural Grid")
        {
            var gridLines = compactCard ? 3 : 4;
            for (var i = 1; i < gridLines; i++)
            {
                var x = left + (width * i / gridLines);
                var y = top + (height * i / gridLines);
                canvas.Children.Add(new Line { X1 = x, Y1 = top, X2 = x, Y2 = top + height, Stroke = GridStrokeBrush, StrokeThickness = 1 });
                canvas.Children.Add(new Line { X1 = left, Y1 = y, X2 = left + width, Y2 = y, Stroke = GridStrokeBrush, StrokeThickness = 1 });
            }
            var pulseFrac = (t * 0.75) % 1.0;
            var r = Math.Min(width, height) * (0.08 + 0.34 * pulseFrac);
            var radar = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = GridNodeBrush,
                StrokeThickness = 1.5,
                Opacity = 1.0 - pulseFrac
            };
            Canvas.SetLeft(radar, left + width * 0.5 - r);
            Canvas.SetTop(radar, top + height * 0.5 - r);
            canvas.Children.Add(radar);
            AddCornerBrackets(canvas, left, top, width, height, arm, GridNodeBrush, strokeThick);
            return;
        }

        // Optic Laser & Batch Rhythm share the laser beam + corner brackets
        var beamHeight = compactCard ? Math.Clamp(height * 0.24, 12, 22) : Math.Clamp(height * 0.14, 24, 56);
        var beamY = top + (height - beamHeight) * sweep;
        var beamBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 16, 185, 129), 0.0));
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(compactCard ? 60 : 95), 16, 185, 129), 0.5));
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(compactCard ? 165 : 220), 52, 211, 153), 0.92));
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 16, 185, 129), 1.0));
        beamBrush.Freeze();

        var beam = new Rectangle
        {
            Width = width,
            Height = beamHeight,
            Fill = beamBrush,
            RadiusX = 3,
            RadiusY = 3
        };
        Canvas.SetLeft(beam, left);
        Canvas.SetTop(beam, beamY);
        canvas.Children.Add(beam);

        AddCornerBrackets(canvas, left, top, width, height, arm, LaserEdgeBrush, strokeThick);

        if (style == "Batch Rhythm" && !compactCard)
        {
            var badge = new Border
            {
                Background = BatchBadgeBgBrush,
                BorderBrush = BatchBadgeBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 3, 8, 3),
                Opacity = 0.8 + 0.2 * Math.Sin(t * 4.5),
                Child = new TextBlock
                {
                    Text = activeOcr ? "BATCH · EXTRACTING" : "BATCH · READY",
                    Foreground = Brushes.White,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold
                }
            };
            Canvas.SetRight(badge, padX + 8);
            Canvas.SetTop(badge, padY + 8);
            canvas.Children.Add(badge);
        }
    }

    private static readonly Brush ConfirmedBgBrush = FreezeBrush("#F5ECFDF5");
    private static readonly Brush ConfirmedBorderBrush = FreezeBrush("#16A34A");
    private static readonly Brush ConfirmedTitleBrush = FreezeBrush("#065F46");
    private static readonly Brush ConfirmedSubBrush = FreezeBrush("#047857");
    private static readonly Brush ConfirmedPillBorderBrush = FreezeBrush("#A7F3D0");
    private static readonly Brush RejectedBgBrush = FreezeBrush("#F5FEF2F2");
    private static readonly Brush RejectedBorderBrush = FreezeBrush("#DC2626");
    private static readonly Brush RejectedTitleBrush = FreezeBrush("#991B1B");
    private static readonly Brush RejectedSubBrush = FreezeBrush("#B91C1C");
    private static readonly Brush RejectedPillBorderBrush = FreezeBrush("#FECACA");
    private static readonly Brush NoticeBgBrush = FreezeBrush("#F5FFFBEB");
    private static readonly Brush NoticeBorderBrush = FreezeBrush("#D97706");
    private static readonly Brush NoticeTitleBrush = FreezeBrush("#92400E");
    private static readonly Brush NoticeSubBrush = FreezeBrush("#B45309");
    private static readonly Brush NoticePillBorderBrush = FreezeBrush("#FDE68A");

    private void OnVmInvoiceConfirmed(string confirmedSummary, string nextSummary) =>
        ShowFeedbackOverlay(
            kind: "confirmed",
            title: "Invoice Confirmed!",
            detail: string.IsNullOrWhiteSpace(confirmedSummary) ? "Handed to Purchase / Sales" : confirmedSummary,
            footer: string.IsNullOrWhiteSpace(nextSummary) ? "Returned to queue · handed directly to Purchase / Sales" : $"Next in line: {nextSummary}",
            holdMs: 650);

    private void OnVmInvoiceRejected(string rejectedSummary, string nextSummary) =>
        ShowFeedbackOverlay(
            kind: "rejected",
            title: "Invoice Rejected!",
            detail: string.IsNullOrWhiteSpace(rejectedSummary) ? "Removed from queue" : rejectedSummary,
            footer: string.IsNullOrWhiteSpace(nextSummary) ? "Removed from queue" : $"Next in line: {nextSummary}",
            holdMs: 650);

    private void OnVmActionNotice(string title, string detail) =>
        ShowFeedbackOverlay(
            kind: "notice",
            title: string.IsNullOrWhiteSpace(title) ? "Review Required" : title,
            detail: detail,
            footer: "Click the card or 👁 Eye Quick View to inspect details",
            holdMs: 1800);

    private void ShowFeedbackOverlay(string kind, string title, string detail, string footer, int holdMs)
    {
        if (!IsLoaded || !IsVisible || InvoiceConfirmedOverlay is null) return;
        _confirmAnimVersion++;
        var version = _confirmAnimVersion;

        if (kind == "rejected")
        {
            InvoiceConfirmedOverlay.Background = RejectedBgBrush;
            InvoiceConfirmedOverlay.BorderBrush = RejectedBorderBrush;
            FeedbackIconCircle.Background = RejectedBorderBrush;
            FeedbackIconPath.Data = Geometry.Parse("M 18,18 L 50,50 M 50,18 L 18,50");
            ConfirmedOverlayTitleText.Foreground = RejectedTitleBrush;
            ConfirmedInvoiceDetailText.Foreground = RejectedSubBrush;
            ConfirmedNextLineBorder.BorderBrush = RejectedPillBorderBrush;
            ConfirmedNextLineText.Foreground = RejectedTitleBrush;
        }
        else if (kind == "notice")
        {
            InvoiceConfirmedOverlay.Background = NoticeBgBrush;
            InvoiceConfirmedOverlay.BorderBrush = NoticeBorderBrush;
            FeedbackIconCircle.Background = NoticeBorderBrush;
            FeedbackIconPath.Data = Geometry.Parse("M 34,14 L 34,40 M 34,50 L 34,53");
            ConfirmedOverlayTitleText.Foreground = NoticeTitleBrush;
            ConfirmedInvoiceDetailText.Foreground = NoticeSubBrush;
            ConfirmedNextLineBorder.BorderBrush = NoticePillBorderBrush;
            ConfirmedNextLineText.Foreground = NoticeTitleBrush;
        }
        else
        {
            InvoiceConfirmedOverlay.Background = ConfirmedBgBrush;
            InvoiceConfirmedOverlay.BorderBrush = ConfirmedBorderBrush;
            FeedbackIconCircle.Background = ConfirmedBorderBrush;
            FeedbackIconPath.Data = Geometry.Parse("M 14,34 L 28,48 L 54,20");
            ConfirmedOverlayTitleText.Foreground = ConfirmedTitleBrush;
            ConfirmedInvoiceDetailText.Foreground = ConfirmedSubBrush;
            ConfirmedNextLineBorder.BorderBrush = ConfirmedPillBorderBrush;
            ConfirmedNextLineText.Foreground = ConfirmedTitleBrush;
        }

        ConfirmedOverlayTitleText.Text = title;
        ConfirmedInvoiceDetailText.Text = detail;
        ConfirmedNextLineText.Text = footer;

        InvoiceConfirmedOverlay.BeginAnimation(OpacityProperty, null);
        ConfirmedOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ConfirmedOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ConfirmedOverlaySlide.BeginAnimation(TranslateTransform.XProperty, null);
        InvoiceReviewContentHost.BeginAnimation(OpacityProperty, null);
        InvoiceReviewSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);

        InvoiceConfirmedOverlay.Opacity = 0;
        ConfirmedOverlayScale.ScaleX = 0.86;
        ConfirmedOverlayScale.ScaleY = 0.86;
        ConfirmedOverlaySlide.X = 0;
        InvoiceConfirmedOverlay.Visibility = Visibility.Visible;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var popEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        InvoiceConfirmedOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = easeOut });
        ConfirmedOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = popEase });
        ConfirmedOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = popEase });

        var slideReview = kind != "notice" && InvoiceReviewContentHost.IsVisible;
        var holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(holdMs) };
        holdTimer.Tick += (_, _) =>
        {
            holdTimer.Stop();
            if (version != _confirmAnimVersion || !IsLoaded) return;

            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = easeOut };
            fadeOut.Completed += (_, _) =>
            {
                if (version == _confirmAnimVersion)
                    ResetConfirmedOverlay();
            };
            InvoiceConfirmedOverlay.BeginAnimation(OpacityProperty, fadeOut);
            ConfirmedOverlaySlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -40, TimeSpan.FromMilliseconds(220)) { EasingFunction = easeOut });

            if (slideReview)
            {
                InvoiceReviewSlideTransform.X = 36;
                InvoiceReviewContentHost.Opacity = 0.25;
                InvoiceReviewSlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(36, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = easeOut });
                InvoiceReviewContentHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = easeOut });
            }
        };
        holdTimer.Start();
    }

    private void ResetConfirmedOverlay()
    {
        if (InvoiceConfirmedOverlay is null) return;
        InvoiceConfirmedOverlay.BeginAnimation(OpacityProperty, null);
        ConfirmedOverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ConfirmedOverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ConfirmedOverlaySlide.BeginAnimation(TranslateTransform.XProperty, null);
        InvoiceReviewContentHost.BeginAnimation(OpacityProperty, null);
        InvoiceReviewSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        InvoiceConfirmedOverlay.Opacity = 1;
        ConfirmedOverlayScale.ScaleX = 1;
        ConfirmedOverlayScale.ScaleY = 1;
        ConfirmedOverlaySlide.X = 0;
        InvoiceReviewSlideTransform.X = 0;
        InvoiceReviewContentHost.Opacity = 1;
        InvoiceConfirmedOverlay.Visibility = Visibility.Collapsed;
    }

    private void MappingTabScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || MappingTabScrollViewer is null)
            return;

        var src = e.OriginalSource as DependencyObject;
        if (src is null || FindVisualAncestor<ComboBoxItem>(src) is not null)
            return;

        // If scrolling inside an inner DataGrid, let that grid scroll smoothly while it has range;
        // at its top/bottom edge (or when it doesn't overflow), scroll the outer Mapping ScrollViewer.
        var grid = FindVisualAncestor<DataGrid>(src);
        if (grid is not null)
        {
            var gridScroll = FindVisualDescendant<ScrollViewer>(grid);
            if (gridScroll is not null)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && gridScroll.ScrollableWidth > 0.5)
                {
                    var nextH = Math.Clamp(gridScroll.HorizontalOffset - e.Delta * 0.65, 0d, gridScroll.ScrollableWidth);
                    gridScroll.ScrollToHorizontalOffset(nextH);
                    e.Handled = true;
                    return;
                }

                var canScrollGridV = gridScroll.ScrollableHeight > 0.5 &&
                                     ((e.Delta > 0 && gridScroll.VerticalOffset > 0.5) ||
                                      (e.Delta < 0 && gridScroll.VerticalOffset < gridScroll.ScrollableHeight - 0.5));
                if (canScrollGridV)
                {
                    var nextGridV = Math.Clamp(gridScroll.VerticalOffset - e.Delta * 0.65, 0d, gridScroll.ScrollableHeight);
                    gridScroll.ScrollToVerticalOffset(nextGridV);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (MappingTabScrollViewer.ScrollableHeight > 0.5)
        {
            var next = Math.Clamp(MappingTabScrollViewer.VerticalOffset - e.Delta * 0.65, 0d, MappingTabScrollViewer.ScrollableHeight);
            if (Math.Abs(next - MappingTabScrollViewer.VerticalOffset) >= 0.5)
            {
                MappingTabScrollViewer.ScrollToVerticalOffset(next);
                e.Handled = true;
            }
        }
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindVisualDescendant<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private static void AddCornerBrackets(
        Canvas canvas, double left, double top, double width, double height, double arm, Brush stroke, double thickness)
    {
        var right = left + width;
        var bottom = top + height;
        void Line(double x1, double y1, double x2, double y2) => canvas.Children.Add(new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = stroke, StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
        Line(left, top, left + arm, top);
        Line(left, top, left, top + arm);
        Line(right, top, right - arm, top);
        Line(right, top, right, top + arm);
        Line(left, bottom, left + arm, bottom);
        Line(left, bottom, left, bottom - arm);
        Line(right, bottom, right - arm, bottom);
        Line(right, bottom, right, bottom - arm);
    }

    private void InfoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var message = button.Tag?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(message)) return;
        TransientInfoPopupService.Show(button, "Information", message);
    }

    private void CopyPayload_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MobileLinkViewModel viewModel || string.IsNullOrWhiteSpace(viewModel.PayloadPreview))
            return;

        Clipboard.SetText(viewModel.PayloadPreview);
    }

    private void QueueListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isQueueRefreshing) return;
        if (QueueListBox.SelectedItem is AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem selected)
        {
            if (string.Equals(_lastScrolledScanId, selected.ScanId, StringComparison.OrdinalIgnoreCase))
                return;
            _lastScrolledScanId = selected.ScanId;
            QueueListBox.ScrollIntoView(selected);
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var current = start;
        while (current is not null)
        {
            if (current is T match)
                return match;
            if (current is not Visual && current is not System.Windows.Media.Media3D.Visual3D)
                return null;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static void CommitActiveEdits()
    {
        if (Keyboard.FocusedElement is not DependencyObject focused)
            return;

        if (focused is TextBox textBox)
            BindingOperations.GetBindingExpression(textBox, TextBox.TextProperty)?.UpdateSource();

        var combo = FindVisualAncestor<ComboBox>(focused);
        if (combo is not null)
            BindingOperations.GetBindingExpression(combo, ComboBox.TextProperty)?.UpdateSource();

        var grid = FindVisualAncestor<DataGrid>(focused);
        if (grid is not null)
        {
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);
        }
    }

    private void EnsureFocusInsideView()
    {
        if (Keyboard.FocusedElement is Visual focused && IsAncestorOf(focused))
            return;
        if (ReviewTabControl is not null)
            ReviewTabControl.Focus();
        else
            Focus();
    }

    private void GridCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Ignore clicks on the multi-select CheckBox or top-right card quick-action buttons (Eye, ✓, ✕)
        if (e.OriginalSource is DependencyObject dep &&
            (FindVisualAncestor<CheckBox>(dep) is not null || FindVisualAncestor<Button>(dep) is not null))
            return;
        if (DataContext is MobileLinkViewModel vm &&
            sender is FrameworkElement fe &&
            fe.DataContext is AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem item)
        {
            vm.OpenGridVerification(item);
            e.Handled = true;
        }
    }

    private void CardQuickPeek_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MobileLinkViewModel vm &&
            sender is FrameworkElement fe &&
            fe.DataContext is AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem item)
        {
            vm.OpenGridQuickPeek(item);
        }
    }

    private void CardQuickConfirm_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MobileLinkViewModel vm &&
            sender is FrameworkElement fe &&
            fe.DataContext is AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem item)
        {
            vm.QuickConfirmCard(item);
        }
    }

    private void CardQuickReject_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MobileLinkViewModel vm &&
            sender is FrameworkElement fe &&
            fe.DataContext is AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem item)
        {
            vm.QuickRejectCard(item);
        }
    }

    private void CardQuickRerunOcr_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MobileLinkViewModel vm &&
            sender is FrameworkElement fe &&
            fe.DataContext is AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem item)
        {
            vm.QuickRerunOcrCard(item);
        }
    }

    private void QuickPeekRerunOcr_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MobileLinkViewModel vm && vm.SelectedScan is { } scan)
            vm.QuickRerunOcrCard(scan);
    }

    private void ConfirmedPill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindVisualAncestor<Button>(dep) is not null)
            return;
        if (DataContext is MobileLinkViewModel vm)
        {
            vm.OpenConfirmedHistoryCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void RejectedPill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MobileLinkViewModel vm)
        {
            vm.OpenRejectedHistoryCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void RestoreRejectedRecord_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MobileLinkViewModel vm &&
            sender is FrameworkElement fe &&
            fe.DataContext is MobileBatchActionRecord rec)
        {
            vm.RestoreRejectedRecord(rec);
        }
    }

    private void GridBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MobileLinkViewModel vm)
        {
            if (vm.IsBatchHistoryOpen)
            {
                vm.CloseBatchHistoryCommand.Execute(null);
                e.Handled = true;
            }
            else if (vm.IsGridQuickPeekOpen)
            {
                vm.CloseGridQuickPeek();
                e.Handled = true;
            }
            else if (vm.IsGridVerificationOpen)
            {
                vm.CloseGridVerification();
                e.Handled = true;
            }
        }
    }

    private void BringSelectedGridCardIntoView(AccountingAutomationHub.Desktop.Services.MobileInvoiceQueueItem? item)
    {
        if (item is null) return;
        var host = _observedVm is { IsGridManualCountActive: true } ? GridManualUniformItems : GridAutoFitItems;
        if (host is null || !host.IsVisible) return;
        if (host.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement fe)
            fe.BringIntoView();
    }

    private void VerificationMappingPane_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is MobileLinkViewModel vm && e.NewSize.Width > 100.0)
            vm.UpdateVerificationViewportWidth(e.NewSize.Width);
    }

    private void GridManualCountCombo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is ComboBox cb)
        {
            BindingOperations.GetBindingExpression(cb, ComboBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
    }

    private void GridAutoFitScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is MobileLinkViewModel vm && e.NewSize.Width > 100.0)
            vm.UpdateGridViewportWidth(e.NewSize.Width);
    }

    private void VerificationWorkspaceCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is MobileLinkViewModel vm && e.NewSize.Width > 100.0)
            vm.UpdateVerificationViewportWidth(e.NewSize.Width);
    }

    private void MobileLinkView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MobileLinkViewModel vm)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        if (mods == ModifierKeys.None && key == Key.Escape)
        {
            if (vm.IsBatchHistoryOpen)
            {
                vm.CloseBatchHistoryCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (vm.IsGridQuickPeekOpen)
            {
                vm.CloseGridQuickPeek();
                e.Handled = true;
                return;
            }
            if (vm.IsGridViewMode && vm.IsGridVerificationOpen)
            {
                CommitActiveEdits();
                vm.CloseGridVerification();
                e.Handled = true;
                return;
            }
        }

        // Grid Keyboard Speed-Verify (only when NOT typing in a TextBox / editable ComboBox)
        var isTypingInInput = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox;
        if (!isTypingInInput && vm.IsGridViewMode && !vm.IsGridVerificationOpen && !vm.IsBatchHistoryOpen)
        {
            if (mods == ModifierKeys.None && key == Key.Space)
            {
                if (vm.IsGridQuickPeekOpen)
                    vm.CloseGridQuickPeek();
                else if (vm.SelectedScan is { } scan)
                    vm.OpenGridQuickPeek(scan);
                e.Handled = true;
                return;
            }
            if (!vm.IsGridQuickPeekOpen)
            {
                var cols = Math.Max(1, vm.IsGridManualCountActive ? vm.GridComputedColumns : vm.GridResponsiveColumns);
                if (mods == ModifierKeys.None && key == Key.Right)
                {
                    if (vm.MoveGridSelection(1)) { BringSelectedGridCardIntoView(vm.SelectedScan); e.Handled = true; }
                    return;
                }
                if (mods == ModifierKeys.None && key == Key.Left)
                {
                    if (vm.MoveGridSelection(-1)) { BringSelectedGridCardIntoView(vm.SelectedScan); e.Handled = true; }
                    return;
                }
                if (mods == ModifierKeys.None && key == Key.Down)
                {
                    if (vm.MoveGridSelection(cols)) { BringSelectedGridCardIntoView(vm.SelectedScan); e.Handled = true; }
                    return;
                }
                if (mods == ModifierKeys.None && key == Key.Up)
                {
                    if (vm.MoveGridSelection(-cols)) { BringSelectedGridCardIntoView(vm.SelectedScan); e.Handled = true; }
                    return;
                }
                if (mods == ModifierKeys.None && key == Key.Enter && vm.SelectedScan is { } openScan)
                {
                    vm.OpenGridVerification(openScan);
                    e.Handled = true;
                    return;
                }
                if (mods == ModifierKeys.None && key == Key.Delete && vm.SelectedScan is { } delScan)
                {
                    vm.QuickRejectCard(delScan);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (!isTypingInInput && mods == ModifierKeys.Control && key == Key.Z && vm.UndoLastRejectCommand.CanExecute(null))
        {
            vm.UndoLastRejectCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && key == Key.O && vm.SelectedScan is { } rerunScan)
        {
            vm.QuickRerunOcrCard(rerunScan);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && key == Key.S && vm.IsGridViewMode && vm.IsGridVerificationOpen)
        {
            vm.ToggleSideBySidePhotoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Control && key == Key.Enter)
        {
            CommitActiveEdits();
            if (vm.ConfirmAndNextCommand.CanExecute(null))
                vm.ConfirmAndNextCommand.Execute(null);
            EnsureFocusInsideView();
            e.Handled = true;
            return;
        }

        if ((mods == ModifierKeys.Alt && key == Key.R) ||
            (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.R))
        {
            CommitActiveEdits();
            if (vm.RejectAndNextCommand.CanExecute(null))
                vm.RejectAndNextCommand.Execute(null);
            EnsureFocusInsideView();
            e.Handled = true;
            return;
        }

        if ((mods == ModifierKeys.Alt && (key == Key.N || key == Key.Down)) ||
            (mods == ModifierKeys.Control && key == Key.PageDown))
        {
            CommitActiveEdits();
            if (vm.NextInvoiceCommand.CanExecute(null))
                vm.NextInvoiceCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if ((mods == ModifierKeys.Alt && (key == Key.P || key == Key.Up)) ||
            (mods == ModifierKeys.Control && key == Key.PageUp))
        {
            CommitActiveEdits();
            if (vm.PrevInvoiceCommand.CanExecute(null))
                vm.PrevInvoiceCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && key == Key.Left)
        {
            if (vm.PrevScanPageCommand.CanExecute(null))
                vm.PrevScanPageCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && key == Key.Right)
        {
            if (vm.NextScanPageCommand.CanExecute(null))
                vm.NextScanPageCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt)
        {
            int? targetTab = key switch
            {
                Key.D1 or Key.NumPad1 => 0,
                Key.D2 or Key.NumPad2 => 1,
                Key.D3 or Key.NumPad3 => 2,
                Key.D4 or Key.NumPad4 => 3,
                _ => null
            };
            if (targetTab is int tabIndex && ReviewTabControl is not null)
            {
                ReviewTabControl.SelectedIndex = tabIndex;
                ReviewTabControl.Focus();
                e.Handled = true;
                return;
            }

            if (key == Key.A && ReviewTabControl is not null && ScanImageSubTabControl is not null)
            {
                ReviewTabControl.SelectedIndex = 1;
                ScanImageSubTabControl.SelectedIndex = 2;
                ScanImageSubTabControl.Focus();
                e.Handled = true;
                return;
            }

            if (key == Key.Q)
            {
                var targetSearch = vm.IsGridViewMode ? GridSearchBox : QueueSearchBox;
                if (targetSearch is not null)
                {
                    targetSearch.Focus();
                    targetSearch.SelectAll();
                    e.Handled = true;
                }
            }
        }
    }
}
