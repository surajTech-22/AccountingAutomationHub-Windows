using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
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
        Unloaded += (_, _) => StopScannerAnimation();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) UpdateScannerAnimationTimer(triggerBurst: true);
            else StopScannerAnimation();
        };
        DataContextChanged += OnViewModelDataContextChanged;
    }

    private void OnViewModelDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_observedVm is not null)
            _observedVm.PropertyChanged -= OnObservedViewModelPropertyChanged;
        _observedVm = DataContext as MobileLinkViewModel;
        if (_observedVm is not null)
            _observedVm.PropertyChanged += OnObservedViewModelPropertyChanged;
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
        else if (e.PropertyName == nameof(MobileLinkViewModel.IsScannerProcessing))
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
        if (_observedVm.IsScannerProcessing || DateTime.UtcNow < _previewBurstUntilUtc)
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
    }

    private void OnScannerAnimationTick(object? sender, EventArgs e)
    {
        if (!IsLoaded || !IsVisible || _observedVm is null ||
            (!_observedVm.IsScannerProcessing && DateTime.UtcNow >= _previewBurstUntilUtc))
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
    }

    private static void DrawScannerStyle(Canvas canvas, string style, double t, bool activeOcr)
    {
        canvas.Children.Clear();
        var w = canvas.ActualWidth;
        var h = canvas.ActualHeight;
        if (w < 40 || h < 40) return;

        var padX = Math.Clamp(w * 0.06, 12, 34);
        var padY = Math.Clamp(h * 0.06, 12, 34);
        var left = padX;
        var top = padY;
        var width = Math.Max(20, w - padX * 2);
        var height = Math.Max(20, h - padY * 2);
        var arm = Math.Clamp(Math.Min(width, height) * 0.08, 14, 34);
        var sweep = 0.5 - 0.5 * Math.Cos(t * 2.4);

        if (style == "Minimal Glass")
        {
            var outer = new RectangleGeometry(new Rect(0, 0, w, h));
            var inner = new RectangleGeometry(new Rect(left, top, width, height), 10, 10);
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(outer);
            group.Children.Add(inner);
            canvas.Children.Add(new System.Windows.Shapes.Path { Data = group, Fill = GlassShadeBrush });
            AddCornerBrackets(canvas, left, top, width, height, arm, GlassArcBrush, 2.2 + 0.6 * Math.Sin(t * 3.0));
            return;
        }

        if (style == "Neural Grid")
        {
            for (var i = 1; i < 4; i++)
            {
                var x = left + (width * i / 4.0);
                var y = top + (height * i / 4.0);
                canvas.Children.Add(new Line { X1 = x, Y1 = top, X2 = x, Y2 = top + height, Stroke = GridStrokeBrush, StrokeThickness = 1 });
                canvas.Children.Add(new Line { X1 = left, Y1 = y, X2 = left + width, Y2 = y, Stroke = GridStrokeBrush, StrokeThickness = 1 });
            }
            var pulseFrac = (t * 0.65) % 1.0;
            var r = Math.Min(width, height) * (0.08 + 0.34 * pulseFrac);
            var radar = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Stroke = GridNodeBrush,
                StrokeThickness = 1.6,
                Opacity = 1.0 - pulseFrac
            };
            Canvas.SetLeft(radar, left + width * 0.5 - r);
            Canvas.SetTop(radar, top + height * 0.5 - r);
            canvas.Children.Add(radar);
            AddCornerBrackets(canvas, left, top, width, height, arm, GridNodeBrush, 2.4);
            return;
        }

        // Optic Laser & Batch Rhythm share the laser beam + corner brackets
        var beamHeight = Math.Clamp(height * 0.14, 24, 56);
        var beamY = top + (height - beamHeight) * sweep;
        var beamBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 16, 185, 129), 0.0));
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb(95, 16, 185, 129), 0.5));
        beamBrush.GradientStops.Add(new GradientStop(Color.FromArgb(220, 52, 211, 153), 0.92));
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

        AddCornerBrackets(canvas, left, top, width, height, arm, LaserEdgeBrush, 2.4);

        if (style == "Batch Rhythm")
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
        if (QueueListBox.SelectedItem is { } selected)
            QueueListBox.ScrollIntoView(selected);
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

    private void MobileLinkView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MobileLinkViewModel vm)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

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

            if (key == Key.Q && QueueSearchBox is not null)
            {
                QueueSearchBox.Focus();
                QueueSearchBox.SelectAll();
                e.Handled = true;
            }
        }
    }
}
