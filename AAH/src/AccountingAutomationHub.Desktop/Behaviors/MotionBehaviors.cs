using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AccountingAutomationHub.Desktop.Behaviors;

/// <summary>
/// Reusable GPU-composited motion behaviors (Opacity + TransformGroup only,
/// never ColorAnimation on frozen theme brushes) for cards, buttons,
/// slide-out panels, staggered tiles, spin-on-click icons, and overlays.
/// </summary>
public static class MotionBehaviors
{
    public static readonly DependencyProperty HoverLiftProperty =
        DependencyProperty.RegisterAttached(
            "HoverLift",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnHoverLiftChanged));

    public static readonly DependencyProperty SlideInFromRightProperty =
        DependencyProperty.RegisterAttached(
            "SlideInFromRight",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnSlideInFromRightChanged));

    public static readonly DependencyProperty EntranceStaggerIndexProperty =
        DependencyProperty.RegisterAttached(
            "EntranceStaggerIndex",
            typeof(int),
            typeof(MotionBehaviors),
            new PropertyMetadata(-1, OnEntranceStaggerIndexChanged));

    public static readonly DependencyProperty SpinOnClickProperty =
        DependencyProperty.RegisterAttached(
            "SpinOnClick",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnSpinOnClickChanged));

    public static readonly DependencyProperty OverlayFadeInProperty =
        DependencyProperty.RegisterAttached(
            "OverlayFadeIn",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnOverlayFadeInChanged));

    private static readonly DependencyProperty WasVisibleStateProperty =
        DependencyProperty.RegisterAttached(
            "WasVisibleState",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false));

    private static readonly CubicEase EaseOut = new() { EasingMode = EasingMode.EaseOut };

    static MotionBehaviors()
    {
        EaseOut.Freeze();
    }

    public static bool GetHoverLift(DependencyObject obj) => (bool)obj.GetValue(HoverLiftProperty);
    public static void SetHoverLift(DependencyObject obj, bool value) => obj.SetValue(HoverLiftProperty, value);

    public static bool GetSlideInFromRight(DependencyObject obj) => (bool)obj.GetValue(SlideInFromRightProperty);
    public static void SetSlideInFromRight(DependencyObject obj, bool value) => obj.SetValue(SlideInFromRightProperty, value);

    public static int GetEntranceStaggerIndex(DependencyObject obj) => (int)obj.GetValue(EntranceStaggerIndexProperty);
    public static void SetEntranceStaggerIndex(DependencyObject obj, int value) => obj.SetValue(EntranceStaggerIndexProperty, value);

    public static bool GetSpinOnClick(DependencyObject obj) => (bool)obj.GetValue(SpinOnClickProperty);
    public static void SetSpinOnClick(DependencyObject obj, bool value) => obj.SetValue(SpinOnClickProperty, value);

    public static bool GetOverlayFadeIn(DependencyObject obj) => (bool)obj.GetValue(OverlayFadeInProperty);
    public static void SetOverlayFadeIn(DependencyObject obj, bool value) => obj.SetValue(OverlayFadeInProperty, value);

    private static void OnHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.MouseEnter -= OnHoverLiftMouseEnter;
        element.MouseLeave -= OnHoverLiftMouseLeave;
        element.PreviewMouseLeftButtonDown -= OnHoverLiftMouseDown;
        element.PreviewMouseLeftButtonUp -= OnHoverLiftMouseUp;

        if (e.NewValue is true)
        {
            element.MouseEnter += OnHoverLiftMouseEnter;
            element.MouseLeave += OnHoverLiftMouseLeave;
            element.PreviewMouseLeftButtonDown += OnHoverLiftMouseDown;
            element.PreviewMouseLeftButtonUp += OnHoverLiftMouseUp;
        }
    }

    private static void OnHoverLiftMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element || !element.IsEnabled) return;
        var (_, translate, _) = EnsureTransformGroup(element);
        Animate(translate, TranslateTransform.YProperty, -2.5, 130);
    }

    private static void OnHoverLiftMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element) return;
        var (scale, translate, _) = EnsureTransformGroup(element);
        Animate(translate, TranslateTransform.YProperty, 0, 150);
        Animate(scale, ScaleTransform.ScaleXProperty, 1.0, 120);
        Animate(scale, ScaleTransform.ScaleYProperty, 1.0, 120);
    }

    private static void OnHoverLiftMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element || !element.IsEnabled) return;
        var (scale, translate, _) = EnsureTransformGroup(element);
        Animate(translate, TranslateTransform.YProperty, -0.5, 70);
        Animate(scale, ScaleTransform.ScaleXProperty, 0.985, 70);
        Animate(scale, ScaleTransform.ScaleYProperty, 0.985, 70);
    }

    private static void OnHoverLiftMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element) return;
        var (scale, translate, _) = EnsureTransformGroup(element);
        Animate(scale, ScaleTransform.ScaleXProperty, 1.0, 110);
        Animate(scale, ScaleTransform.ScaleYProperty, 1.0, 110);
        Animate(translate, TranslateTransform.YProperty, element.IsMouseOver ? -2.5 : 0, 110);
    }

    private static void OnSlideInFromRightChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.IsVisibleChanged -= OnSlideInIsVisibleChanged;
        element.Loaded -= OnSlideInLoaded;

        if (e.NewValue is true)
        {
            element.IsVisibleChanged += OnSlideInIsVisibleChanged;
            element.Loaded += OnSlideInLoaded;
        }
    }

    private static void OnSlideInLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsVisible && !(bool)element.GetValue(WasVisibleStateProperty))
            PlaySlideInFromRight(element);
    }

    private static void OnSlideInIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var visible = e.NewValue is true;
        if (visible)
            PlaySlideInFromRight(element);
        else
            element.SetValue(WasVisibleStateProperty, false);
    }

    private static void PlaySlideInFromRight(FrameworkElement element)
    {
        element.SetValue(WasVisibleStateProperty, true);
        var (_, translate, _) = EnsureTransformGroup(element);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.XProperty, null);

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = EaseOut
        };
        var slide = new DoubleAnimation(44, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = EaseOut
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private static void OnEntranceStaggerIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.Loaded -= OnStaggerLoaded;
        element.IsVisibleChanged -= OnStaggerIsVisibleChanged;

        if (e.NewValue is int idx && idx >= 0)
        {
            element.Loaded += OnStaggerLoaded;
            element.IsVisibleChanged += OnStaggerIsVisibleChanged;
        }
    }

    private static void OnStaggerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsVisible && !(bool)element.GetValue(WasVisibleStateProperty))
            PlayStaggerEntrance(element);
    }

    private static void OnStaggerIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (e.NewValue is true)
            PlayStaggerEntrance(element);
        else
            element.SetValue(WasVisibleStateProperty, false);
    }

    private static void PlayStaggerEntrance(FrameworkElement element)
    {
        var idx = GetEntranceStaggerIndex(element);
        if (idx < 0) return;

        element.SetValue(WasVisibleStateProperty, true);
        var (_, translate, _) = EnsureTransformGroup(element);
        var delay = TimeSpan.FromMilliseconds(Math.Min(idx, 8) * 38);

        element.BeginAnimation(UIElement.OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        element.Opacity = 0;
        translate.Y = 12;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        };
        var rise = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(210))
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    private static void OnSpinOnClickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button) return;
        button.Click -= OnSpinButtonClick;
        if (e.NewValue is true)
            button.Click += OnSpinButtonClick;
    }

    private static void OnSpinButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase button) return;
        var target = button.Content as UIElement ?? button;
        var (_, _, rotate) = EnsureTransformGroup(target);
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(420))
        {
            EasingFunction = EaseOut
        };
        rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private static void OnOverlayFadeInChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.IsVisibleChanged -= OnOverlayIsVisibleChanged;
        if (e.NewValue is true)
            element.IsVisibleChanged += OnOverlayIsVisibleChanged;
    }

    private static void OnOverlayIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || e.NewValue is not true) return;
        var (scale, _, _) = EnsureTransformGroup(element);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(175)) { EasingFunction = EaseOut };
        var sx = new DoubleAnimation(0.985, 1.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = EaseOut };
        var sy = new DoubleAnimation(0.985, 1.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = EaseOut };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
    }

    private static (ScaleTransform Scale, TranslateTransform Translate, RotateTransform Rotate) EnsureTransformGroup(UIElement element)
    {
        if (element.RenderTransformOrigin == default)
            element.RenderTransformOrigin = new Point(0.5, 0.5);

        if (element.RenderTransform is TransformGroup existingGroup && !existingGroup.IsFrozen)
        {
            ScaleTransform? existingScale = null;
            TranslateTransform? existingTranslate = null;
            RotateTransform? existingRotate = null;

            foreach (var child in existingGroup.Children)
            {
                if (child is ScaleTransform s && !s.IsFrozen && existingScale is null) existingScale = s;
                else if (child is TranslateTransform t && !t.IsFrozen && existingTranslate is null) existingTranslate = t;
                else if (child is RotateTransform r && !r.IsFrozen && existingRotate is null) existingRotate = r;
            }

            if (existingScale is null)
            {
                existingScale = new ScaleTransform(1, 1);
                existingGroup.Children.Add(existingScale);
            }
            if (existingTranslate is null)
            {
                existingTranslate = new TranslateTransform(0, 0);
                existingGroup.Children.Add(existingTranslate);
            }
            if (existingRotate is null)
            {
                existingRotate = new RotateTransform(0);
                existingGroup.Children.Add(existingRotate);
            }

            return (existingScale, existingTranslate, existingRotate);
        }

        var prior = element.RenderTransform;
        var group = new TransformGroup();
        if (prior is not null && prior != Transform.Identity)
            group.Children.Add(prior.IsFrozen ? prior.Clone() : prior);

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform(0, 0);
        var rotate = new RotateTransform(0);
        group.Children.Add(scale);
        group.Children.Add(translate);
        group.Children.Add(rotate);
        element.RenderTransform = group;
        return (scale, translate, rotate);
    }

    private static void Animate(Animatable target, DependencyProperty property, double to, int durationMs)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = EaseOut
        };
        target.BeginAnimation(property, anim);
    }
}
