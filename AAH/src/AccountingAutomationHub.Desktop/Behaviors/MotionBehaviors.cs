using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AccountingAutomationHub.Desktop.Behaviors;

/// <summary>
/// GPU-composited and Adorner-backed motion behaviors for AAH WPF controls:
/// HoverLift, SlideInFromRight, EntranceStaggerIndex, SpinOnClick, OverlayFadeIn,
/// ScrambleOnChange, ScrambleOnHover, RollNumber, ShakeOnClick, ShakeOnError,
/// HoverWiggle, SpringPop, ClickRipple, HoverShimmer, RevealGlow, and PulseBeacon.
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

    public static bool RespectReducedMotion { get; set; } = false;

    public static bool IsReducedMotionActive =>
        RespectReducedMotion && !SystemParameters.ClientAreaAnimation;

    public static string ButtonActionEffect { get; set; } = "Text Scramble";

    public static readonly DependencyProperty SpinOnClickProperty =
        DependencyProperty.RegisterAttached(
            "SpinOnClick",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnSpinOnClickChanged));

    public static readonly DependencyProperty ClickEffectProperty =
        DependencyProperty.RegisterAttached(
            "ClickEffect",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnSpinOnClickChanged));

    public static readonly DependencyProperty OverlayFadeInProperty =
        DependencyProperty.RegisterAttached(
            "OverlayFadeIn",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnOverlayFadeInChanged));

    public static readonly DependencyProperty ScrambleOnChangeProperty =
        DependencyProperty.RegisterAttached(
            "ScrambleOnChange",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnScrambleOnChangeChanged));

    public static readonly DependencyProperty ScrambleOnHoverProperty =
        DependencyProperty.RegisterAttached(
            "ScrambleOnHover",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnScrambleOnHoverChanged));

    public static readonly DependencyProperty RollNumberProperty =
        DependencyProperty.RegisterAttached(
            "RollNumber",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnRollNumberChanged));

    public static readonly DependencyProperty ShakeOnClickProperty =
        DependencyProperty.RegisterAttached(
            "ShakeOnClick",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnShakeOnClickChanged));

    public static readonly DependencyProperty ShakeOnErrorProperty =
        DependencyProperty.RegisterAttached(
            "ShakeOnError",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnShakeOnErrorChanged));

    public static readonly DependencyProperty HoverWiggleProperty =
        DependencyProperty.RegisterAttached(
            "HoverWiggle",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnHoverWiggleChanged));

    public static readonly DependencyProperty SpringPopProperty =
        DependencyProperty.RegisterAttached(
            "SpringPop",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnSpringPopChanged));

    public static readonly DependencyProperty ClickRippleProperty =
        DependencyProperty.RegisterAttached(
            "ClickRipple",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnClickRippleChanged));

    public static readonly DependencyProperty HoverShimmerProperty =
        DependencyProperty.RegisterAttached(
            "HoverShimmer",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnHoverShimmerChanged));

    public static readonly DependencyProperty RevealGlowProperty =
        DependencyProperty.RegisterAttached(
            "RevealGlow",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnRevealGlowChanged));

    public static readonly DependencyProperty PulseBeaconProperty =
        DependencyProperty.RegisterAttached(
            "PulseBeacon",
            typeof(bool),
            typeof(MotionBehaviors),
            new PropertyMetadata(false, OnPulseBeaconChanged));

    private static readonly DependencyProperty WasVisibleStateProperty =
        DependencyProperty.RegisterAttached("WasVisibleState", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false));

    private static readonly DependencyProperty IsTextAnimatingProperty =
        DependencyProperty.RegisterAttached("IsTextAnimating", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false));

    private static readonly DependencyProperty OriginalRealTextProperty =
        DependencyProperty.RegisterAttached("OriginalRealText", typeof(string), typeof(MotionBehaviors), new PropertyMetadata(string.Empty));

    private static readonly DependencyProperty OriginalButtonLabelProperty =
        DependencyProperty.RegisterAttached("OriginalButtonLabel", typeof(string), typeof(MotionBehaviors), new PropertyMetadata(string.Empty));

    private static readonly DependencyProperty OriginalButtonMinWidthProperty =
        DependencyProperty.RegisterAttached("OriginalButtonMinWidth", typeof(object), typeof(MotionBehaviors), new PropertyMetadata(null));

    private static readonly DependencyProperty ButtonMinWidthLockedProperty =
        DependencyProperty.RegisterAttached("ButtonMinWidthLocked", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false));

    private static readonly DependencyProperty ActiveButtonTextTimerProperty =
        DependencyProperty.RegisterAttached("ActiveButtonTextTimer", typeof(DispatcherTimer), typeof(MotionBehaviors), new PropertyMetadata(null));

    private static readonly DependencyProperty IsButtonLabelScramblingProperty =
        DependencyProperty.RegisterAttached("IsButtonLabelScrambling", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false));

    private static readonly DependencyProperty ActiveTextTimerProperty =
        DependencyProperty.RegisterAttached("ActiveTextTimer", typeof(DispatcherTimer), typeof(MotionBehaviors), new PropertyMetadata(null));

    private static readonly DependencyProperty ActiveShimmerTimestampProperty =
        DependencyProperty.RegisterAttached("ActiveShimmerTimestamp", typeof(long), typeof(MotionBehaviors), new PropertyMetadata(0L));

    private static readonly DependencyProperty ActiveRevealAdornerProperty =
        DependencyProperty.RegisterAttached("ActiveRevealAdorner", typeof(RevealGlowAdorner), typeof(MotionBehaviors), new PropertyMetadata(null));

    private static readonly DependencyProperty ActivePulseAdornerProperty =
        DependencyProperty.RegisterAttached("ActivePulseAdorner", typeof(PulseBeaconAdorner), typeof(MotionBehaviors), new PropertyMetadata(null));

    private static readonly DependencyProperty ScrambleDescriptorAttachedProperty =
        DependencyProperty.RegisterAttached("ScrambleDescriptorAttached", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false));

    private static readonly DependencyProperty RollDescriptorAttachedProperty =
        DependencyProperty.RegisterAttached("RollDescriptorAttached", typeof(bool), typeof(MotionBehaviors), new PropertyMetadata(false));

    private static readonly CubicEase EaseOut = new() { EasingMode = EasingMode.EaseOut };
    private static readonly DependencyPropertyDescriptor? TextPropertyDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
    private static readonly DependencyPropertyDescriptor? TextBoxTextPropertyDescriptor =
        DependencyPropertyDescriptor.FromProperty(TextBox.TextProperty, typeof(TextBox));

    private static readonly EventHandler ScrambleTextChangedHandler = OnScrambleTextPropertyChanged;
    private static readonly EventHandler ScrambleTextBoxChangedHandler = OnScrambleTextBoxPropertyChanged;
    private static readonly EventHandler RollTextChangedHandler = OnRollTextPropertyChanged;

    private const int MaxScrambleLength = 160;
    private const string ScrambleUpperGlyphs = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string ScrambleLowerGlyphs = "abcdefghjkmnpqrstuvwxyz23456789";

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

    public static bool GetClickEffect(DependencyObject obj) => (bool)obj.GetValue(ClickEffectProperty);
    public static void SetClickEffect(DependencyObject obj, bool value) => obj.SetValue(ClickEffectProperty, value);

    public static bool GetOverlayFadeIn(DependencyObject obj) => (bool)obj.GetValue(OverlayFadeInProperty);
    public static void SetOverlayFadeIn(DependencyObject obj, bool value) => obj.SetValue(OverlayFadeInProperty, value);

    public static bool GetScrambleOnChange(DependencyObject obj) => (bool)obj.GetValue(ScrambleOnChangeProperty);
    public static void SetScrambleOnChange(DependencyObject obj, bool value) => obj.SetValue(ScrambleOnChangeProperty, value);

    public static bool GetScrambleOnHover(DependencyObject obj) => (bool)obj.GetValue(ScrambleOnHoverProperty);
    public static void SetScrambleOnHover(DependencyObject obj, bool value) => obj.SetValue(ScrambleOnHoverProperty, value);

    public static bool GetRollNumber(DependencyObject obj) => (bool)obj.GetValue(RollNumberProperty);
    public static void SetRollNumber(DependencyObject obj, bool value) => obj.SetValue(RollNumberProperty, value);

    public static bool GetShakeOnClick(DependencyObject obj) => (bool)obj.GetValue(ShakeOnClickProperty);
    public static void SetShakeOnClick(DependencyObject obj, bool value) => obj.SetValue(ShakeOnClickProperty, value);

    public static bool GetShakeOnError(DependencyObject obj) => (bool)obj.GetValue(ShakeOnErrorProperty);
    public static void SetShakeOnError(DependencyObject obj, bool value) => obj.SetValue(ShakeOnErrorProperty, value);

    public static bool GetHoverWiggle(DependencyObject obj) => (bool)obj.GetValue(HoverWiggleProperty);
    public static void SetHoverWiggle(DependencyObject obj, bool value) => obj.SetValue(HoverWiggleProperty, value);

    public static bool GetSpringPop(DependencyObject obj) => (bool)obj.GetValue(SpringPopProperty);
    public static void SetSpringPop(DependencyObject obj, bool value) => obj.SetValue(SpringPopProperty, value);

    public static bool GetClickRipple(DependencyObject obj) => (bool)obj.GetValue(ClickRippleProperty);
    public static void SetClickRipple(DependencyObject obj, bool value) => obj.SetValue(ClickRippleProperty, value);

    public static bool GetHoverShimmer(DependencyObject obj) => (bool)obj.GetValue(HoverShimmerProperty);
    public static void SetHoverShimmer(DependencyObject obj, bool value) => obj.SetValue(HoverShimmerProperty, value);

    public static bool GetRevealGlow(DependencyObject obj) => (bool)obj.GetValue(RevealGlowProperty);
    public static void SetRevealGlow(DependencyObject obj, bool value) => obj.SetValue(RevealGlowProperty, value);

    public static bool GetPulseBeacon(DependencyObject obj) => (bool)obj.GetValue(PulseBeaconProperty);
    public static void SetPulseBeacon(DependencyObject obj, bool value) => obj.SetValue(PulseBeaconProperty, value);

    #region HoverLift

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
        Animate(translate, TranslateTransform.YProperty, -2.0, 125);
    }

    private static void OnHoverLiftMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element) return;
        var (scale, translate, _) = EnsureTransformGroup(element);
        Animate(translate, TranslateTransform.YProperty, 0.0, 140);
        Animate(scale, ScaleTransform.ScaleXProperty, 1.0, 115);
        Animate(scale, ScaleTransform.ScaleYProperty, 1.0, 115);
    }

    private static void OnHoverLiftMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element || !element.IsEnabled) return;
        var (scale, translate, _) = EnsureTransformGroup(element);
        Animate(translate, TranslateTransform.YProperty, 0.0, 65);
        Animate(scale, ScaleTransform.ScaleXProperty, 0.985, 65);
        Animate(scale, ScaleTransform.ScaleYProperty, 0.985, 65);
    }

    private static void OnHoverLiftMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element) return;
        var (scale, translate, _) = EnsureTransformGroup(element);
        Animate(scale, ScaleTransform.ScaleXProperty, 1.0, 110);
        Animate(scale, ScaleTransform.ScaleYProperty, 1.0, 110);
        Animate(translate, TranslateTransform.YProperty, element.IsMouseOver ? -2.0 : 0.0, 110);
    }

    #endregion

    #region SlideInFromRight / Stagger / SpinOnClick / OverlayFadeIn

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
        if (e.NewValue is true)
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

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = EaseOut };
        var slide = new DoubleAnimation(44, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut };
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

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { BeginTime = delay, EasingFunction = EaseOut };
        var rise = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(210)) { BeginTime = delay, EasingFunction = EaseOut };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, rise);
    }

    private static void OnSpinOnClickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button) return;
        button.Click -= OnSpinButtonClick;
        button.Unloaded -= OnActionButtonUnloaded;
        if (GetSpinOnClick(button) || GetClickEffect(button))
        {
            button.Click += OnSpinButtonClick;
            button.Unloaded += OnActionButtonUnloaded;
        }
    }

    private static void OnActionButtonUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ButtonBase button)
            StopAndRestoreButtonLabel(button);
    }

    private static void OnSpinButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase button) return;
        RunButtonActionEffect(button);
    }

    public static void RunButtonActionEffect(ButtonBase button)
    {
        if (IsReducedMotionActive)
            return;
        var effect = (ButtonActionEffect ?? "Text Scramble").Trim();
        if (effect.Equals("None", StringComparison.OrdinalIgnoreCase))
            return;

        if (effect.Equals("Icon Spin", StringComparison.OrdinalIgnoreCase))
        {
            var target = FindSpinTarget(button);
            var (_, _, rotate) = EnsureTransformGroup(target);
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(420)) { EasingFunction = EaseOut };
            rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
            return;
        }

        if (effect.Equals("Pulse Ripple", StringComparison.OrdinalIgnoreCase))
        {
            var (scale, _, _) = EnsureTransformGroup(button);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            var px = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(240) };
            px.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.0)));
            px.KeyFrames.Add(new LinearDoubleKeyFrame(0.94, KeyTime.FromPercent(0.28)));
            px.KeyFrames.Add(new LinearDoubleKeyFrame(1.04, KeyTime.FromPercent(0.68)));
            px.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, px);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, px.Clone());
            return;
        }

        // Default: "Text Scramble" — scrambles letters cleanly and reassembles back to the real label
        if (button.Content is string labelText && !string.IsNullOrWhiteSpace(labelText) && labelText.Length <= 64)
        {
            StartButtonContentScramble(button, labelText, 280);
            return;
        }

        if (button.Content is DependencyObject root)
        {
            var tb = FindFirstTextBlock(root);
            if (tb is not null)
            {
                var realText = (tb.GetValue(ActiveTextTimerProperty) is DispatcherTimer t && t.IsEnabled)
                    ? (string)tb.GetValue(OriginalRealTextProperty)
                    : (tb.Text ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(realText) && realText.Length <= 64)
                {
                    tb.SetValue(OriginalRealTextProperty, realText);
                    StartScrambleTimer(tb, realText, 280);
                    return;
                }
            }
        }

        var (fallbackScale, _, _) = EnsureTransformGroup(button);
        var pop = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(200) };
        pop.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.35)));
        pop.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0)));
        fallbackScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        fallbackScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop.Clone());
    }

    private static void StartButtonContentScramble(ButtonBase button, string currentContent, int durationMs)
    {
        var isAlreadyActive = button.GetValue(ActiveButtonTextTimerProperty) is DispatcherTimer active && active.IsEnabled;
        var realText = isAlreadyActive
            ? (string)button.GetValue(OriginalButtonLabelProperty)
            : currentContent;
        if (string.IsNullOrWhiteSpace(realText))
            realText = currentContent;

        StopAndRestoreButtonLabel(button);
        button.SetValue(OriginalButtonLabelProperty, realText);

        var localMinWidth = button.ReadLocalValue(FrameworkElement.MinWidthProperty);
        button.SetValue(OriginalButtonMinWidthProperty, localMinWidth == DependencyProperty.UnsetValue ? null : localMinWidth);
        button.SetValue(ButtonMinWidthLockedProperty, true);
        if (button.ActualWidth > 0)
        {
            var currentMin = double.IsNaN(button.MinWidth) ? 0.0 : button.MinWidth;
            button.SetCurrentValue(FrameworkElement.MinWidthProperty, Math.Max(currentMin, button.ActualWidth));
        }

        // Render Frame 0 synchronously at 0ms so the user sees immediate scramble feedback on click,
        // while keeping the progress clock anchored to the first rendered timer tick.
        long startTicks = 0;
        var renderedFrames = 1;
        var minFrames = Math.Max(6, durationMs / 40);
        var durationTicks = durationMs * Stopwatch.Frequency / 1000.0;
        var timer = new DispatcherTimer(DispatcherPriority.Render, button.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(18)
        };
        var frameSeed = 0;
        var buffer = new StringBuilder(realText.Length);

        void RenderScrambleFrame(int revealCount)
        {
            frameSeed++;
            BuildScrambleFrame(realText, revealCount, frameSeed, buffer);

            button.SetValue(IsButtonLabelScramblingProperty, true);
            try
            {
                button.SetCurrentValue(ContentControl.ContentProperty, buffer.ToString());
            }
            finally
            {
                button.SetValue(IsButtonLabelScramblingProperty, false);
            }
        }

        timer.Tick += (_, _) =>
        {
            if (!button.IsLoaded || !button.IsVisible)
            {
                StopAndRestoreButtonLabel(button);
                return;
            }

            if (startTicks == 0)
                startTicks = Stopwatch.GetTimestamp();

            var elapsed = Stopwatch.GetTimestamp() - startTicks;
            var timeProgress = Math.Clamp(elapsed / durationTicks, 0.0, 1.0);
            var frameProgress = Math.Clamp(renderedFrames / (double)minFrames, 0.0, 1.0);
            var progress = Math.Min(timeProgress, frameProgress);
            if (progress >= 1.0)
            {
                StopAndRestoreButtonLabel(button);
                return;
            }

            renderedFrames++;
            RenderScrambleFrame((int)Math.Floor(progress * realText.Length));
        };

        button.SetValue(ActiveButtonTextTimerProperty, timer);
        RenderScrambleFrame(0);
        timer.Start();
    }

    private static void StopAndRestoreButtonLabel(ButtonBase button)
    {
        if (button.GetValue(ActiveButtonTextTimerProperty) is DispatcherTimer timer)
        {
            timer.Stop();
            button.ClearValue(ActiveButtonTextTimerProperty);
        }
        var realText = (string)button.GetValue(OriginalButtonLabelProperty);
        if (!string.IsNullOrEmpty(realText))
        {
            button.SetValue(IsButtonLabelScramblingProperty, true);
            try
            {
                button.SetCurrentValue(ContentControl.ContentProperty, realText);
            }
            finally
            {
                button.SetValue(IsButtonLabelScramblingProperty, false);
            }
        }
        button.ClearValue(OriginalButtonLabelProperty);
        if ((bool)button.GetValue(ButtonMinWidthLockedProperty))
        {
            var origMinWidth = button.GetValue(OriginalButtonMinWidthProperty);
            if (origMinWidth is double d)
                button.SetValue(FrameworkElement.MinWidthProperty, d);
            else
                button.ClearValue(FrameworkElement.MinWidthProperty);
            button.ClearValue(OriginalButtonMinWidthProperty);
            button.ClearValue(ButtonMinWidthLockedProperty);
        }
    }

    private static TextBlock? FindFirstTextBlock(DependencyObject parent)
    {
        if (parent is TextBlock tb) return tb;
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            var hit = FindFirstTextBlock(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    private static UIElement FindSpinTarget(ButtonBase button)
    {
        if (button.Content is UIElement direct && direct is not Panel)
            return direct;
        if (button.Content is Panel panel && panel.Children.Count > 0)
            return panel.Children[0];
        return button;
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

    #endregion

    #region ScrambleOnChange / ScrambleOnHover / RollNumber

    private static void OnScrambleOnChangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock tb)
        {
            tb.Loaded -= OnScrambleLoaded;
            tb.Unloaded -= OnTextBehaviorUnloaded;
            DetachScrambleDescriptor(tb);

            if (e.NewValue is true)
            {
                tb.Loaded += OnScrambleLoaded;
                tb.Unloaded += OnTextBehaviorUnloaded;
                if (tb.IsLoaded)
                {
                    AttachScrambleDescriptor(tb);
                    tb.SetValue(OriginalRealTextProperty, tb.Text ?? string.Empty);
                }
            }
            return;
        }

        if (d is TextBox box)
        {
            box.Loaded -= OnScrambleTextBoxLoaded;
            DetachScrambleTextBoxDescriptor(box);
            SyncTextBoxInteractionHooks(box);

            if (e.NewValue is true)
            {
                box.Loaded += OnScrambleTextBoxLoaded;
                if (box.IsLoaded)
                {
                    AttachScrambleTextBoxDescriptor(box);
                    box.SetValue(OriginalRealTextProperty, box.Text ?? string.Empty);
                }
            }
        }
    }

    private static void OnScrambleLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock tb) return;
        AttachScrambleDescriptor(tb);
        var current = tb.Text ?? string.Empty;
        tb.SetValue(OriginalRealTextProperty, current);
    }

    private static void OnScrambleTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        AttachScrambleTextBoxDescriptor(box);
        var current = box.Text ?? string.Empty;
        box.SetValue(OriginalRealTextProperty, current);
    }

    private static void AttachScrambleDescriptor(TextBlock tb)
    {
        if (TextPropertyDescriptor is null || (bool)tb.GetValue(ScrambleDescriptorAttachedProperty)) return;
        tb.SetValue(ScrambleDescriptorAttachedProperty, true);
        TextPropertyDescriptor.AddValueChanged(tb, ScrambleTextChangedHandler);
    }

    private static void DetachScrambleDescriptor(TextBlock tb)
    {
        if (TextPropertyDescriptor is null || !(bool)tb.GetValue(ScrambleDescriptorAttachedProperty)) return;
        TextPropertyDescriptor.RemoveValueChanged(tb, ScrambleTextChangedHandler);
        tb.SetValue(ScrambleDescriptorAttachedProperty, false);
    }

    private static void AttachScrambleTextBoxDescriptor(TextBox box)
    {
        if (TextBoxTextPropertyDescriptor is null || (bool)box.GetValue(ScrambleDescriptorAttachedProperty)) return;
        box.SetValue(ScrambleDescriptorAttachedProperty, true);
        TextBoxTextPropertyDescriptor.AddValueChanged(box, ScrambleTextBoxChangedHandler);
    }

    private static void DetachScrambleTextBoxDescriptor(TextBox box)
    {
        if (TextBoxTextPropertyDescriptor is null || !(bool)box.GetValue(ScrambleDescriptorAttachedProperty)) return;
        TextBoxTextPropertyDescriptor.RemoveValueChanged(box, ScrambleTextBoxChangedHandler);
        box.SetValue(ScrambleDescriptorAttachedProperty, false);
    }

    private static void SyncTextBoxInteractionHooks(TextBox box)
    {
        box.Unloaded -= OnTextBoxBehaviorUnloaded;
        box.GotKeyboardFocus -= OnScrambleTextBoxInteractionStart;
        box.PreviewMouseLeftButtonDown -= OnScrambleTextBoxInteractionStart;
        if (GetScrambleOnChange(box) || GetScrambleOnHover(box))
        {
            box.Unloaded += OnTextBoxBehaviorUnloaded;
            box.GotKeyboardFocus += OnScrambleTextBoxInteractionStart;
            box.PreviewMouseLeftButtonDown += OnScrambleTextBoxInteractionStart;
        }
    }

    private static bool HasScrambleGlyph(string text)
    {
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    private static void BuildScrambleFrame(string realText, int revealCount, int frameSeed, StringBuilder buffer)
    {
        buffer.Clear();
        for (var i = 0; i < realText.Length; i++)
        {
            var c = realText[i];
            if (i < revealCount || !char.IsLetterOrDigit(c))
            {
                buffer.Append(c);
            }
            else
            {
                var palette = char.IsLower(c) ? ScrambleLowerGlyphs : ScrambleUpperGlyphs;
                var glyphIdx = Math.Abs((i * 17 + frameSeed * 13 + c) % palette.Length);
                if (palette[glyphIdx] == c)
                    glyphIdx = (glyphIdx + 1) % palette.Length;
                buffer.Append(palette[glyphIdx]);
            }
        }
    }

    private static void OnScrambleTextPropertyChanged(object? sender, EventArgs e)
    {
        if (sender is not TextBlock tb) return;
        if ((bool)tb.GetValue(IsTextAnimatingProperty)) return;

        var nextText = tb.Text ?? string.Empty;
        var prevReal = (string)tb.GetValue(OriginalRealTextProperty);
        if (string.Equals(nextText, prevReal, StringComparison.Ordinal)) return;

        tb.SetValue(OriginalRealTextProperty, nextText);
        if (!tb.IsVisible || string.IsNullOrWhiteSpace(nextText) || nextText.Length > MaxScrambleLength || !HasScrambleGlyph(nextText))
        {
            StopActiveTextTimer(tb);
            return;
        }

        StartScrambleTimer(tb, nextText, 240);
    }

    private static void OnScrambleTextBoxPropertyChanged(object? sender, EventArgs e)
    {
        if (sender is not TextBox box) return;
        if ((bool)box.GetValue(IsTextAnimatingProperty)) return;

        var nextText = box.Text ?? string.Empty;
        var prevReal = (string)box.GetValue(OriginalRealTextProperty);
        if (string.Equals(nextText, prevReal, StringComparison.Ordinal)) return;

        box.SetValue(OriginalRealTextProperty, nextText);
        if (!box.IsReadOnly || !box.IsVisible || box.IsKeyboardFocused || box.SelectionLength > 0 ||
            string.IsNullOrWhiteSpace(nextText) || nextText.Length > MaxScrambleLength || !HasScrambleGlyph(nextText))
        {
            StopActiveTextBoxTimer(box);
            return;
        }

        StartTextBoxScrambleTimer(box, nextText, 240);
    }

    private static void OnScrambleOnHoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock tb)
        {
            tb.MouseEnter -= OnScrambleHoverEnter;
            tb.Unloaded -= OnTextBehaviorUnloaded;

            if (e.NewValue is true)
            {
                tb.MouseEnter += OnScrambleHoverEnter;
                tb.Unloaded += OnTextBehaviorUnloaded;
            }
            return;
        }

        if (d is TextBox box)
        {
            box.MouseEnter -= OnScrambleTextBoxHoverEnter;
            SyncTextBoxInteractionHooks(box);

            if (e.NewValue is true)
                box.MouseEnter += OnScrambleTextBoxHoverEnter;
            return;
        }

        if (d is FrameworkElement container)
        {
            container.MouseEnter -= OnContainerScrambleHoverEnter;
            if (container is ListBoxItem)
                container.PreviewMouseLeftButtonDown -= OnContainerScrambleClick;

            if (e.NewValue is true)
            {
                container.MouseEnter += OnContainerScrambleHoverEnter;
                if (container is ListBoxItem)
                    container.PreviewMouseLeftButtonDown += OnContainerScrambleClick;
            }
        }
    }

    private static void OnScrambleHoverEnter(object sender, MouseEventArgs e)
    {
        if (sender is not TextBlock tb) return;
        TryStartTextBlockHoverScramble(tb, 210);
    }

    private static void OnScrambleTextBoxHoverEnter(object sender, MouseEventArgs e)
    {
        if (sender is not TextBox box) return;
        TryStartTextBoxHoverScramble(box, 210);
    }

    private static void OnContainerScrambleHoverEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement container && container.IsEnabled)
            TriggerDescendantScramble(container, 210);
    }

    private static void OnContainerScrambleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement container || !container.IsEnabled) return;

        // Do not scramble nav item labels when the user is clicking a nested toggle button.
        var cur = e.OriginalSource as DependencyObject;
        while (cur is not null && !ReferenceEquals(cur, container))
        {
            if (cur is ButtonBase) return;
            cur = VisualTreeHelper.GetParent(cur);
        }

        TriggerDescendantScramble(container, 210);
    }

    private static void TryStartTextBlockHoverScramble(TextBlock tb, int durationMs, bool skipCompactIconBadge = false)
    {
        if (tb.GetValue(ActiveTextTimerProperty) is DispatcherTimer running && running.IsEnabled)
            return;

        var realText = tb.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(realText) || realText.Length > MaxScrambleLength || !HasScrambleGlyph(realText))
            return;
        if (skipCompactIconBadge && realText.Trim().Length <= 2 && tb.ActualWidth > 0 && tb.ActualWidth <= 28)
            return;

        tb.SetValue(OriginalRealTextProperty, realText);
        StartScrambleTimer(tb, realText, durationMs);
    }

    private static void TryStartTextBoxHoverScramble(TextBox box, int durationMs)
    {
        if (!box.IsReadOnly || box.IsKeyboardFocused || box.SelectionLength > 0) return;
        if (box.GetValue(ActiveTextTimerProperty) is DispatcherTimer running && running.IsEnabled)
            return;

        var realText = box.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(realText) || realText.Length > MaxScrambleLength || !HasScrambleGlyph(realText))
            return;

        box.SetValue(OriginalRealTextProperty, realText);
        StartTextBoxScrambleTimer(box, realText, durationMs);
    }

    private static void TriggerDescendantScramble(DependencyObject root, int durationMs)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement ui && ui.Visibility != Visibility.Visible)
                continue;
            if (child is ToggleButton || child is ButtonBase)
                continue;

            if (child is TextBlock tb)
            {
                TryStartTextBlockHoverScramble(tb, durationMs, skipCompactIconBadge: true);
                continue;
            }

            if (child is TextBox box)
            {
                TryStartTextBoxHoverScramble(box, durationMs);
                continue;
            }

            TriggerDescendantScramble(child, durationMs);
        }
    }

    private static void StartScrambleTimer(TextBlock tb, string realText, int durationMs)
    {
        StopActiveTextTimer(tb);

        // Render Frame 0 synchronously at 0ms while anchoring elapsed progress on the first rendered tick.
        long startTicks = 0;
        var renderedFrames = 1;
        var minFrames = Math.Max(5, durationMs / 40);
        var durationTicks = durationMs * Stopwatch.Frequency / 1000.0;
        var timer = new DispatcherTimer(DispatcherPriority.Render, tb.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(18)
        };

        var frameSeed = 0;
        var buffer = new StringBuilder(realText.Length);

        void RenderFrame(int revealCount)
        {
            frameSeed++;
            BuildScrambleFrame(realText, revealCount, frameSeed, buffer);

            tb.SetValue(IsTextAnimatingProperty, true);
            try
            {
                tb.SetCurrentValue(TextBlock.TextProperty, buffer.ToString());
            }
            finally
            {
                tb.SetValue(IsTextAnimatingProperty, false);
            }
        }

        timer.Tick += (_, _) =>
        {
            if (!tb.IsLoaded || !tb.IsVisible)
            {
                StopAndRestoreRealText(tb, timer, realText);
                return;
            }

            if (startTicks == 0)
                startTicks = Stopwatch.GetTimestamp();

            var elapsed = Stopwatch.GetTimestamp() - startTicks;
            var timeProgress = Math.Clamp(elapsed / durationTicks, 0.0, 1.0);
            var frameProgress = Math.Clamp(renderedFrames / (double)minFrames, 0.0, 1.0);
            var progress = Math.Min(timeProgress, frameProgress);
            if (progress >= 1.0)
            {
                StopAndRestoreRealText(tb, timer, realText);
                return;
            }

            renderedFrames++;
            RenderFrame((int)Math.Floor(progress * realText.Length));
        };

        tb.SetValue(ActiveTextTimerProperty, timer);
        RenderFrame(0);
        timer.Start();
    }

    private static void StartTextBoxScrambleTimer(TextBox box, string realText, int durationMs)
    {
        StopActiveTextBoxTimer(box);

        // Render Frame 0 synchronously at 0ms while keeping SetCurrentValue non-destructive to OneWay bindings.
        long startTicks = 0;
        var renderedFrames = 1;
        var minFrames = Math.Max(5, durationMs / 40);
        var durationTicks = durationMs * Stopwatch.Frequency / 1000.0;
        var timer = new DispatcherTimer(DispatcherPriority.Render, box.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(18)
        };

        var frameSeed = 0;
        var buffer = new StringBuilder(realText.Length);

        void RenderFrame(int revealCount)
        {
            frameSeed++;
            BuildScrambleFrame(realText, revealCount, frameSeed, buffer);

            box.SetValue(IsTextAnimatingProperty, true);
            try
            {
                box.SetCurrentValue(TextBox.TextProperty, buffer.ToString());
            }
            finally
            {
                box.SetValue(IsTextAnimatingProperty, false);
            }
        }

        timer.Tick += (_, _) =>
        {
            if (!box.IsLoaded || !box.IsVisible || !box.IsReadOnly || box.IsKeyboardFocused || box.SelectionLength > 0)
            {
                StopAndRestoreRealTextBox(box, timer, realText);
                return;
            }

            if (startTicks == 0)
                startTicks = Stopwatch.GetTimestamp();

            var elapsed = Stopwatch.GetTimestamp() - startTicks;
            var timeProgress = Math.Clamp(elapsed / durationTicks, 0.0, 1.0);
            var frameProgress = Math.Clamp(renderedFrames / (double)minFrames, 0.0, 1.0);
            var progress = Math.Min(timeProgress, frameProgress);
            if (progress >= 1.0)
            {
                StopAndRestoreRealTextBox(box, timer, realText);
                return;
            }

            renderedFrames++;
            RenderFrame((int)Math.Floor(progress * realText.Length));
        };

        box.SetValue(ActiveTextTimerProperty, timer);
        RenderFrame(0);
        timer.Start();
    }

    private static void OnRollNumberChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Loaded -= OnRollLoaded;
        tb.IsVisibleChanged -= OnRollIsVisibleChanged;
        tb.Unloaded -= OnTextBehaviorUnloaded;
        DetachRollDescriptor(tb);

        if (e.NewValue is true)
        {
            tb.Loaded += OnRollLoaded;
            tb.IsVisibleChanged += OnRollIsVisibleChanged;
            tb.Unloaded += OnTextBehaviorUnloaded;
            if (tb.IsLoaded)
                AttachRollDescriptor(tb);
        }
    }

    private static void AttachRollDescriptor(TextBlock tb)
    {
        if (TextPropertyDescriptor is null || (bool)tb.GetValue(RollDescriptorAttachedProperty)) return;
        tb.SetValue(RollDescriptorAttachedProperty, true);
        TextPropertyDescriptor.AddValueChanged(tb, RollTextChangedHandler);
    }

    private static void DetachRollDescriptor(TextBlock tb)
    {
        if (TextPropertyDescriptor is null || !(bool)tb.GetValue(RollDescriptorAttachedProperty)) return;
        TextPropertyDescriptor.RemoveValueChanged(tb, RollTextChangedHandler);
        tb.SetValue(RollDescriptorAttachedProperty, false);
    }

    private static void OnRollLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock tb) return;
        AttachRollDescriptor(tb);
        var current = tb.Text ?? string.Empty;
        tb.SetValue(OriginalRealTextProperty, current);
        if (tb.IsVisible)
            TryStartRollNumber(tb, current);
    }

    private static void OnRollIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBlock tb) return;
        if (e.NewValue is true)
        {
            var target = tb.Text ?? string.Empty;
            if (!string.IsNullOrEmpty(target))
            {
                tb.SetValue(OriginalRealTextProperty, target);
                TryStartRollNumber(tb, target);
            }
        }
        else
        {
            StopActiveTextTimerAndRestore(tb);
        }
    }

    private static void OnRollTextPropertyChanged(object? sender, EventArgs e)
    {
        if (sender is not TextBlock tb) return;
        if ((bool)tb.GetValue(IsTextAnimatingProperty)) return;

        var nextText = tb.Text ?? string.Empty;
        var prevReal = (string)tb.GetValue(OriginalRealTextProperty);
        if (string.Equals(nextText, prevReal, StringComparison.Ordinal)) return;

        tb.SetValue(OriginalRealTextProperty, nextText);
        if (tb.IsVisible)
            TryStartRollNumber(tb, nextText);
        else
            StopActiveTextTimer(tb);
    }

    private static void TryStartRollNumber(TextBlock tb, string realText)
    {
        StopActiveTextTimer(tb);

        var trimmed = realText.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 18) return;

        if (!decimal.TryParse(trimmed, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var targetVal))
            return;

        if (targetVal <= 0 || targetVal > 1_000_000_000m) return;

        var useThousands = trimmed.Contains(',', StringComparison.Ordinal);
        var startTicks = Stopwatch.GetTimestamp();
        var durationTicks = 300.0 * Stopwatch.Frequency / 1000.0;
        var timer = new DispatcherTimer(DispatcherPriority.Render, tb.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };

        timer.Tick += (_, _) =>
        {
            if (!tb.IsLoaded || !tb.IsVisible)
            {
                StopAndRestoreRealText(tb, timer, realText);
                return;
            }

            var elapsed = Stopwatch.GetTimestamp() - startTicks;
            var t = Math.Clamp(elapsed / durationTicks, 0.0, 1.0);
            if (t >= 1.0)
            {
                StopAndRestoreRealText(tb, timer, realText);
                return;
            }

            var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            var stepValue = (long)Math.Round((double)targetVal * eased);
            var display = useThousands
                ? stepValue.ToString("N0", CultureInfo.InvariantCulture)
                : stepValue.ToString("F0", CultureInfo.InvariantCulture);

            tb.SetValue(IsTextAnimatingProperty, true);
            try
            {
                tb.SetCurrentValue(TextBlock.TextProperty, display);
            }
            finally
            {
                tb.SetValue(IsTextAnimatingProperty, false);
            }
        };

        tb.SetValue(ActiveTextTimerProperty, timer);
        timer.Start();
    }

    private static void OnTextBehaviorUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock tb) return;
        StopActiveTextTimerAndRestore(tb);
        DetachScrambleDescriptor(tb);
        DetachRollDescriptor(tb);
    }

    private static void OnTextBoxBehaviorUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        StopActiveTextBoxTimerAndRestore(box);
        DetachScrambleTextBoxDescriptor(box);
    }

    private static void OnScrambleTextBoxInteractionStart(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
            StopActiveTextBoxTimerAndRestore(box);
    }

    private static void StopActiveTextTimer(TextBlock tb)
    {
        if (tb.GetValue(ActiveTextTimerProperty) is DispatcherTimer timer)
        {
            timer.Stop();
            tb.ClearValue(ActiveTextTimerProperty);
        }
    }

    private static void StopActiveTextBoxTimer(TextBox box)
    {
        if (box.GetValue(ActiveTextTimerProperty) is DispatcherTimer timer)
        {
            timer.Stop();
            box.ClearValue(ActiveTextTimerProperty);
        }
    }

    private static void StopActiveTextTimerAndRestore(TextBlock tb)
    {
        if (tb.GetValue(ActiveTextTimerProperty) is DispatcherTimer timer)
        {
            var realText = (string)tb.GetValue(OriginalRealTextProperty);
            StopAndRestoreRealText(tb, timer, realText);
        }
    }

    private static void StopActiveTextBoxTimerAndRestore(TextBox box)
    {
        if (box.GetValue(ActiveTextTimerProperty) is DispatcherTimer timer)
        {
            var realText = (string)box.GetValue(OriginalRealTextProperty);
            StopAndRestoreRealTextBox(box, timer, realText);
        }
    }

    private static void StopAndRestoreRealText(TextBlock tb, DispatcherTimer timer, string realText)
    {
        timer.Stop();
        tb.ClearValue(ActiveTextTimerProperty);
        if (string.IsNullOrEmpty(realText)) return;

        tb.SetValue(IsTextAnimatingProperty, true);
        try
        {
            tb.SetCurrentValue(TextBlock.TextProperty, realText);
        }
        finally
        {
            tb.SetValue(IsTextAnimatingProperty, false);
        }
    }

    private static void StopAndRestoreRealTextBox(TextBox box, DispatcherTimer timer, string realText)
    {
        timer.Stop();
        box.ClearValue(ActiveTextTimerProperty);
        if (string.IsNullOrEmpty(realText)) return;

        box.SetValue(IsTextAnimatingProperty, true);
        try
        {
            box.SetCurrentValue(TextBox.TextProperty, realText);
        }
        finally
        {
            box.SetValue(IsTextAnimatingProperty, false);
        }
    }

    #endregion

    #region ShakeOnClick / ShakeOnError / HoverWiggle / SpringPop

    private static void OnShakeOnClickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.PreviewMouseLeftButtonDown -= OnShakeClickDown;
        if (e.NewValue is true)
            element.PreviewMouseLeftButtonDown += OnShakeClickDown;
    }

    private static void OnShakeClickDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement element && element.IsEnabled)
            PlayHorizontalShake(element, 4, 230);
    }

    private static void OnShakeOnErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.Loaded -= OnShakeErrorLoaded;
        element.IsVisibleChanged -= OnShakeErrorVisibleChanged;
        if (e.NewValue is true)
        {
            element.Loaded += OnShakeErrorLoaded;
            element.IsVisibleChanged += OnShakeErrorVisibleChanged;
        }
    }

    private static void OnShakeErrorLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsVisible && !(bool)element.GetValue(WasVisibleStateProperty))
        {
            element.SetValue(WasVisibleStateProperty, true);
            PlayHorizontalShake(element, 6, 320);
        }
    }

    private static void OnShakeErrorVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (e.NewValue is true)
        {
            element.SetValue(WasVisibleStateProperty, true);
            PlayHorizontalShake(element, 6, 320);
        }
        else
        {
            element.SetValue(WasVisibleStateProperty, false);
        }
    }

    private static void PlayHorizontalShake(UIElement element, double amplitude, int durationMs)
    {
        var (_, translate, _) = EnsureTransformGroup(element);
        translate.BeginAnimation(TranslateTransform.XProperty, null);

        var kf = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(durationMs) };
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0.0)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(-amplitude, KeyTime.FromPercent(0.18)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(amplitude, KeyTime.FromPercent(0.38)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(-Math.Round(amplitude * 0.65), KeyTime.FromPercent(0.58)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(Math.Round(amplitude * 0.4), KeyTime.FromPercent(0.78)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
        translate.BeginAnimation(TranslateTransform.XProperty, kf);
    }

    private static void OnHoverWiggleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.MouseEnter -= OnHoverWiggleEnter;
        if (e.NewValue is true)
            element.MouseEnter += OnHoverWiggleEnter;
    }

    private static void OnHoverWiggleEnter(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element || !element.IsEnabled) return;
        var (_, _, rotate) = EnsureTransformGroup(element);
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);

        var kf = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(340) };
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0.0)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(-8, KeyTime.FromPercent(0.2)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(8, KeyTime.FromPercent(0.45)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(-4, KeyTime.FromPercent(0.7)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(3, KeyTime.FromPercent(0.85)));
        kf.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
        rotate.BeginAnimation(RotateTransform.AngleProperty, kf);
    }

    private static void OnSpringPopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element) return;
        element.PreviewMouseLeftButtonUp -= OnSpringPopUp;
        if (e.NewValue is true)
            element.PreviewMouseLeftButtonUp += OnSpringPopUp;
    }

    private static void OnSpringPopUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not UIElement element || !element.IsEnabled) return;
        var (scale, _, _) = EnsureTransformGroup(element);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var popX = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(210) };
        popX.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.0)));
        popX.KeyFrames.Add(new LinearDoubleKeyFrame(1.04, KeyTime.FromPercent(0.48)));
        popX.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0)));

        var popY = popX.Clone();
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, popX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, popY);
    }

    #endregion

    #region ClickRipple / HoverShimmer / RevealGlow / PulseBeacon (Adorners)

    private static void OnClickRippleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.PreviewMouseLeftButtonDown -= OnRippleMouseDown;
        if (e.NewValue is true)
            element.PreviewMouseLeftButtonDown += OnRippleMouseDown;
    }

    private static void OnRippleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsEnabled || !element.IsVisible) return;
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer is null) return;

        var center = e.GetPosition(element);
        var color = ResolveEffectColor(element, preferWhiteForAccentSurface: true);
        var cornerRadius = ResolveCornerRadius(element);
        var adorner = new RippleAdorner(element, layer, center, color, cornerRadius);
        layer.Add(adorner);
    }

    private static void OnHoverShimmerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.MouseEnter -= OnShimmerMouseEnter;
        if (e.NewValue is true)
            element.MouseEnter += OnShimmerMouseEnter;
    }

    private static void OnShimmerMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsEnabled || !element.IsVisible) return;
        var now = Stopwatch.GetTimestamp();
        var last = (long)element.GetValue(ActiveShimmerTimestampProperty);
        if (last != 0 && (now - last) * 1000.0 / Stopwatch.Frequency < 320)
            return;

        element.SetValue(ActiveShimmerTimestampProperty, now);
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer is null) return;

        var adorner = new ShimmerAdorner(element, layer, ResolveCornerRadius(element));
        layer.Add(adorner);
    }

    private static void OnRevealGlowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.MouseEnter -= OnRevealMouseEnter;
        element.MouseMove -= OnRevealMouseMove;
        element.MouseLeave -= OnRevealMouseLeave;
        element.Unloaded -= OnRevealUnloaded;

        if (e.NewValue is true)
        {
            element.MouseEnter += OnRevealMouseEnter;
            element.MouseMove += OnRevealMouseMove;
            element.MouseLeave += OnRevealMouseLeave;
            element.Unloaded += OnRevealUnloaded;
        }
        else
        {
            DetachRevealAdorner(element);
        }
    }

    private static void OnRevealMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsVisible) return;
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer is null) return;

        DetachRevealAdorner(element);
        var color = ResolveEffectColor(element, preferWhiteForAccentSurface: false);
        var adorner = new RevealGlowAdorner(element, layer, color, ResolveCornerRadius(element), e.GetPosition(element));
        element.SetValue(ActiveRevealAdornerProperty, adorner);
        layer.Add(adorner);
    }

    private static void OnRevealMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (element.GetValue(ActiveRevealAdornerProperty) is RevealGlowAdorner adorner)
            adorner.UpdatePointer(e.GetPosition(element));
    }

    private static void OnRevealMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement element)
            DetachRevealAdorner(element);
    }

    private static void OnRevealUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            DetachRevealAdorner(element);
    }

    private static void DetachRevealAdorner(FrameworkElement element)
    {
        if (element.GetValue(ActiveRevealAdornerProperty) is RevealGlowAdorner adorner)
        {
            adorner.Detach();
            element.ClearValue(ActiveRevealAdornerProperty);
        }
    }

    private static void OnPulseBeaconChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.Loaded -= OnPulseLoaded;
        element.IsVisibleChanged -= OnPulseIsVisibleChanged;
        element.Unloaded -= OnPulseUnloaded;

        if (e.NewValue is true)
        {
            element.Loaded += OnPulseLoaded;
            element.IsVisibleChanged += OnPulseIsVisibleChanged;
            element.Unloaded += OnPulseUnloaded;
            if (element.IsLoaded && element.IsVisible)
                AttachPulseAdorner(element);
        }
        else
        {
            DetachPulseAdorner(element);
        }
    }

    private static void OnPulseLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsVisible)
            AttachPulseAdorner(element);
    }

    private static void OnPulseIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (e.NewValue is true && element.IsLoaded)
            AttachPulseAdorner(element);
        else
            DetachPulseAdorner(element);
    }

    private static void OnPulseUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            DetachPulseAdorner(element);
    }

    private static void AttachPulseAdorner(FrameworkElement element)
    {
        if (element.GetValue(ActivePulseAdornerProperty) is not null) return;
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer is null) return;

        var color = ResolveDotColor(element);
        var adorner = new PulseBeaconAdorner(element, layer, color);
        element.SetValue(ActivePulseAdornerProperty, adorner);
        layer.Add(adorner);
    }

    private static void DetachPulseAdorner(FrameworkElement element)
    {
        if (element.GetValue(ActivePulseAdornerProperty) is PulseBeaconAdorner adorner)
        {
            adorner.Detach();
            element.ClearValue(ActivePulseAdornerProperty);
        }
    }

    private static Color ResolveEffectColor(FrameworkElement element, bool preferWhiteForAccentSurface)
    {
        if (preferWhiteForAccentSurface)
        {
            var bg = (element as Control)?.Background ?? (element as Border)?.Background;
            if (bg is SolidColorBrush scb)
            {
                var luma = 0.2126 * scb.Color.R + 0.7152 * scb.Color.G + 0.0722 * scb.Color.B;
                if (scb.Color.A > 180 && luma < 145)
                    return Colors.White;
            }
        }

        if (element.TryFindResource("AccentBrush") is SolidColorBrush accent)
            return accent.Color;
        return Color.FromRgb(0x25, 0x63, 0xEB);
    }

    private static Color ResolveDotColor(FrameworkElement element)
    {
        if (element is Shape shape && shape.Fill is SolidColorBrush fill)
            return fill.Color;
        if (element.TryFindResource("AccentBrush") is SolidColorBrush accent)
            return accent.Color;
        return Color.FromRgb(0x22, 0xC5, 0x5E);
    }

    private static double ResolveCornerRadius(FrameworkElement element)
    {
        if (element is Border border)
            return Math.Max(border.CornerRadius.TopLeft, 4);
        return 8;
    }

    private sealed class RippleAdorner : Adorner
    {
        private readonly AdornerLayer _layer;
        private readonly Point _center;
        private readonly Color _color;
        private readonly double _cornerRadius;
        private readonly double _maxRadius;
        private readonly long _startTimestamp;
        private readonly double _durationTicks;
        private bool _detached;

        public RippleAdorner(FrameworkElement adorned, AdornerLayer layer, Point center, Color color, double cornerRadius)
            : base(adorned)
        {
            _layer = layer;
            _center = center;
            _color = color;
            _cornerRadius = cornerRadius;
            IsHitTestVisible = false;

            var size = adorned.RenderSize;
            var dx = Math.Max(center.X, Math.Max(0, size.Width - center.X));
            var dy = Math.Max(center.Y, Math.Max(0, size.Height - center.Y));
            _maxRadius = Math.Max(24, Math.Sqrt(dx * dx + dy * dy) + 6);
            _startTimestamp = Stopwatch.GetTimestamp();
            _durationTicks = 0.36 * Stopwatch.Frequency;

            CompositionTarget.Rendering += OnRendering;
            adorned.Unloaded += OnAdornedUnloaded;
        }

        private void OnAdornedUnloaded(object sender, RoutedEventArgs e) => Detach();

        private void OnRendering(object? sender, EventArgs e)
        {
            if (_detached) return;
            if (AdornedElement is not FrameworkElement fe || !fe.IsVisible || !fe.IsLoaded)
            {
                Detach();
                return;
            }

            if (Stopwatch.GetTimestamp() - _startTimestamp >= _durationTicks)
            {
                Detach();
                return;
            }

            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_detached) return;
            var size = AdornedElement.RenderSize;
            if (!(size.Width > 0 && size.Height > 0)) return;

            var t = Math.Clamp((Stopwatch.GetTimestamp() - _startTimestamp) / _durationTicks, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            var radius = _maxRadius * eased;
            var alpha = (byte)(66 * (1.0 - t));
            if (alpha <= 1) return;

            var brush = new SolidColorBrush(Color.FromArgb(alpha, _color.R, _color.G, _color.B));
            brush.Freeze();

            drawingContext.PushClip(new RectangleGeometry(new Rect(new Point(0, 0), size), _cornerRadius, _cornerRadius));
            drawingContext.DrawEllipse(brush, null, _center, radius, radius);
            drawingContext.Pop();
        }

        public void Detach()
        {
            if (_detached) return;
            _detached = true;
            CompositionTarget.Rendering -= OnRendering;
            if (AdornedElement is FrameworkElement fe)
                fe.Unloaded -= OnAdornedUnloaded;
            _layer.Remove(this);
        }
    }

    private sealed class ShimmerAdorner : Adorner
    {
        private readonly AdornerLayer _layer;
        private readonly double _cornerRadius;
        private readonly long _startTimestamp;
        private readonly double _durationTicks;
        private bool _detached;

        public ShimmerAdorner(FrameworkElement adorned, AdornerLayer layer, double cornerRadius)
            : base(adorned)
        {
            _layer = layer;
            _cornerRadius = cornerRadius;
            IsHitTestVisible = false;
            _startTimestamp = Stopwatch.GetTimestamp();
            _durationTicks = 0.40 * Stopwatch.Frequency;

            CompositionTarget.Rendering += OnRendering;
            adorned.Unloaded += OnAdornedUnloaded;
        }

        private void OnAdornedUnloaded(object sender, RoutedEventArgs e) => Detach();

        private void OnRendering(object? sender, EventArgs e)
        {
            if (_detached) return;
            if (AdornedElement is not FrameworkElement fe || !fe.IsVisible || !fe.IsLoaded)
            {
                Detach();
                return;
            }

            if (Stopwatch.GetTimestamp() - _startTimestamp >= _durationTicks)
            {
                Detach();
                return;
            }

            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_detached) return;
            var size = AdornedElement.RenderSize;
            if (!(size.Width > 0 && size.Height > 0)) return;

            var t = Math.Clamp((Stopwatch.GetTimestamp() - _startTimestamp) / _durationTicks, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 2.4);
            var sweepOffset = -0.35 + (1.70 * eased);

            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0.25)
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), sweepOffset - 0.22));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(44, 255, 255, 255), sweepOffset));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), sweepOffset + 0.22));
            brush.Freeze();

            drawingContext.PushClip(new RectangleGeometry(new Rect(new Point(0, 0), size), _cornerRadius, _cornerRadius));
            drawingContext.DrawRectangle(brush, null, new Rect(new Point(0, 0), size));
            drawingContext.Pop();
        }

        public void Detach()
        {
            if (_detached) return;
            _detached = true;
            CompositionTarget.Rendering -= OnRendering;
            if (AdornedElement is FrameworkElement fe)
                fe.Unloaded -= OnAdornedUnloaded;
            _layer.Remove(this);
        }
    }

    private sealed class RevealGlowAdorner : Adorner
    {
        private readonly AdornerLayer _layer;
        private readonly Color _color;
        private readonly double _cornerRadius;
        private Point _pointer;
        private bool _detached;

        public RevealGlowAdorner(FrameworkElement adorned, AdornerLayer layer, Color color, double cornerRadius, Point initialPointer)
            : base(adorned)
        {
            _layer = layer;
            _color = color;
            _cornerRadius = cornerRadius;
            _pointer = initialPointer;
            IsHitTestVisible = false;
        }

        public void UpdatePointer(Point pt)
        {
            if (_detached) return;
            _pointer = pt;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_detached) return;
            var size = AdornedElement.RenderSize;
            if (!(size.Width > 0 && size.Height > 0)) return;

            var rx = 115.0 / size.Width;
            var ry = 115.0 / size.Height;
            var rel = new Point(_pointer.X / size.Width, _pointer.Y / size.Height);

            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                Center = rel,
                GradientOrigin = rel,
                RadiusX = rx,
                RadiusY = ry
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(32, _color.R, _color.G, _color.B), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, _color.R, _color.G, _color.B), 1.0));
            brush.Freeze();

            drawingContext.PushClip(new RectangleGeometry(new Rect(new Point(0, 0), size), _cornerRadius, _cornerRadius));
            drawingContext.DrawRectangle(brush, null, new Rect(new Point(0, 0), size));
            drawingContext.Pop();
        }

        public void Detach()
        {
            if (_detached) return;
            _detached = true;
            _layer.Remove(this);
        }
    }

    private sealed class PulseBeaconAdorner : Adorner
    {
        private readonly AdornerLayer _layer;
        private readonly VisualCollection _visuals;
        private readonly Ellipse _ring;
        private readonly ScaleTransform _scale;
        private bool _detached;

        public PulseBeaconAdorner(FrameworkElement adorned, AdornerLayer layer, Color color)
            : base(adorned)
        {
            _layer = layer;
            // Initialize _visuals before IsHitTestVisible so WPF's force-inherit property
            // walk never observes VisualChildrenCount with a null collection.
            _visuals = new VisualCollection(this);
            IsHitTestVisible = false;

            _scale = new ScaleTransform(1, 1);
            var stroke = new SolidColorBrush(color);
            stroke.Freeze();

            _ring = new Ellipse
            {
                IsHitTestVisible = false,
                Stroke = stroke,
                StrokeThickness = 1.4,
                Fill = Brushes.Transparent,
                Opacity = 0.6,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _scale
            };
            _visuals.Add(_ring);

            var duration = TimeSpan.FromMilliseconds(1800);
            var sx = new DoubleAnimation(1.0, 2.5, duration) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = EaseOut };
            var sy = new DoubleAnimation(1.0, 2.5, duration) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = EaseOut };
            var op = new DoubleAnimation(0.65, 0.0, duration) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = EaseOut };
            Timeline.SetDesiredFrameRate(sx, 12);
            Timeline.SetDesiredFrameRate(sy, 12);
            Timeline.SetDesiredFrameRate(op, 12);

            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
            _ring.BeginAnimation(OpacityProperty, op);
        }

        protected override int VisualChildrenCount => _visuals?.Count ?? 0;
        protected override Visual GetVisualChild(int index) => _visuals[index];

        protected override Size MeasureOverride(Size constraint)
        {
            var raw = AdornedElement.RenderSize;
            var size = new Size(raw.Width > 0 ? raw.Width : 0, raw.Height > 0 ? raw.Height : 0);
            _ring.Measure(size);
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var raw = AdornedElement.RenderSize;
            var size = new Size(raw.Width > 0 ? raw.Width : 0, raw.Height > 0 ? raw.Height : 0);
            _ring.Arrange(new Rect(new Point(0, 0), size));
            return finalSize;
        }

        public void Detach()
        {
            if (_detached) return;
            _detached = true;
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _ring.BeginAnimation(OpacityProperty, null);
            _visuals.Clear();
            _layer.Remove(this);
        }
    }

    #endregion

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
