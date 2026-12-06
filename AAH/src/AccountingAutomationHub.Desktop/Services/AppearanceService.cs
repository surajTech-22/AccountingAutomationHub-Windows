using System.Windows;
using System.Windows.Media;

namespace AccountingAutomationHub.Desktop.Services;

public static class AppearanceService
{
    public static void Apply(ApplicationPreferenceService settings)
    {
        var application = System.Windows.Application.Current;
        if (application is null) return;
        ApplyToResources(application.Resources, settings);
    }

    public static void ApplyToResources(ResourceDictionary resources, ApplicationPreferenceService settings)
    {
        var clickEffect = settings.Get(ApplicationSettingKeys.ButtonActionEffect);
        Behaviors.MotionBehaviors.ButtonActionEffect = string.IsNullOrWhiteSpace(clickEffect)
            ? "Text Scramble"
            : clickEffect.Trim();
        var theme = (settings.Get(ApplicationSettingKeys.Theme) ?? "Light").Trim();
        var highContrast = theme.Equals("High Contrast", StringComparison.OrdinalIgnoreCase)
                           || theme.Equals("HighContrast", StringComparison.OrdinalIgnoreCase)
                           || (theme.Equals("System", StringComparison.OrdinalIgnoreCase) && SafeSystemHighContrast());
        var dark = !highContrast && (
            theme.Equals("Dark", StringComparison.OrdinalIgnoreCase)
            || (theme.Equals("System", StringComparison.OrdinalIgnoreCase) && IsWindowsDarkMode()));

        if (highContrast)
        {
            SetBrush(resources, "AppBackgroundBrush", "#000000");
            SetBrush(resources, "SurfaceBrush", "#0A0A0A");
            SetBrush(resources, "SurfaceAltBrush", "#161616");
            SetBrush(resources, "HoverSurfaceBrush", "#262626");
            SetBrush(resources, "SidebarBrush", "#000000");
            SetBrush(resources, "SidebarGradientStartBrush", "#000000");
            SetBrush(resources, "SidebarGradientEndBrush", "#0A0A0A");
            SetBrush(resources, "SidebarHoverBrush", "#262626");
            SetBrush(resources, "SidebarBorderBrush", "#FFFFFF");
            SetBrush(resources, "InfoBrush", "#38BDF8");
            SetBrush(resources, "InfoSoftBrush", "#0C4A6E");
            SetBrush(resources, "RowHoverBrush", "#262626");
            SetBrush(resources, "TextPrimaryBrush", "#FFFFFF");
            SetBrush(resources, "TextSecondaryBrush", "#E2E8F0");
            SetBrush(resources, "BorderBrush", "#FFFFFF");
            SetBrush(resources, "BorderStrongBrush", "#FFFFFF");
            SetBrush(resources, "SuccessBrush", "#4ADE80");
            SetBrush(resources, "SuccessSoftBrush", "#052E16");
            SetBrush(resources, "SuccessTextBrush", "#4ADE80");
            SetBrush(resources, "WarningBrush", "#FACC15");
            SetBrush(resources, "WarningSoftBrush", "#422006");
            SetBrush(resources, "WarningTextBrush", "#FACC15");
            SetBrush(resources, "NeutralTileBrush", "#161616");
            SetBrush(resources, "NeutralTileBorderBrush", "#FFFFFF");
            SetBrush(resources, "InputBackgroundBrush", "#000000");
            SetBrush(resources, "InputBorderBrush", "#FFFFFF");
            SetBrush(resources, "ControlTrackBrush", "#525252");
        }
        else if (dark)
        {
            SetBrush(resources, "AppBackgroundBrush", "#0B1220");
            SetBrush(resources, "SurfaceBrush", "#111A2B");
            SetBrush(resources, "SurfaceAltBrush", "#182338");
            SetBrush(resources, "HoverSurfaceBrush", "#1E2C46");
            SetBrush(resources, "SidebarBrush", "#090F1A");
            SetBrush(resources, "SidebarGradientStartBrush", "#070C16");
            SetBrush(resources, "SidebarGradientEndBrush", "#0F1A2E");
            SetBrush(resources, "SidebarHoverBrush", "#172338");
            SetBrush(resources, "SidebarBorderBrush", "#24324A");
            SetBrush(resources, "InfoBrush", "#818CF8");
            SetBrush(resources, "InfoSoftBrush", "#1E1B4B");
            SetBrush(resources, "RowHoverBrush", "#192740");
            SetBrush(resources, "TextPrimaryBrush", "#F1F5F9");
            SetBrush(resources, "TextSecondaryBrush", "#94A3B8");
            SetBrush(resources, "BorderBrush", "#25344E");
            SetBrush(resources, "BorderStrongBrush", "#475569");
            SetBrush(resources, "SuccessBrush", "#22C55E");
            SetBrush(resources, "SuccessSoftBrush", "#123526");
            SetBrush(resources, "SuccessTextBrush", "#86EFAC");
            SetBrush(resources, "WarningBrush", "#F59E0B");
            SetBrush(resources, "WarningSoftBrush", "#3B2810");
            SetBrush(resources, "WarningTextBrush", "#FDE68A");
            SetBrush(resources, "NeutralTileBrush", "#1A263C");
            SetBrush(resources, "NeutralTileBorderBrush", "#334155");
            SetBrush(resources, "InputBackgroundBrush", "#0F172A");
            SetBrush(resources, "InputBorderBrush", "#334155");
            SetBrush(resources, "ControlTrackBrush", "#334155");
        }
        else
        {
            SetBrush(resources, "AppBackgroundBrush", "#F4F7FB");
            SetBrush(resources, "SurfaceBrush", "#FFFFFF");
            SetBrush(resources, "SurfaceAltBrush", "#F8FAFC");
            SetBrush(resources, "HoverSurfaceBrush", "#EEF4FF");
            SetBrush(resources, "SidebarBrush", "#0F172A");
            SetBrush(resources, "SidebarGradientStartBrush", "#0B1220");
            SetBrush(resources, "SidebarGradientEndBrush", "#142138");
            SetBrush(resources, "SidebarHoverBrush", "#1E293B");
            SetBrush(resources, "SidebarBorderBrush", "#334155");
            SetBrush(resources, "InfoBrush", "#4F46E5");
            SetBrush(resources, "InfoSoftBrush", "#EEF2FF");
            SetBrush(resources, "RowHoverBrush", "#F1F6FF");
            SetBrush(resources, "TextPrimaryBrush", "#0F172A");
            SetBrush(resources, "TextSecondaryBrush", "#475569");
            SetBrush(resources, "BorderBrush", "#D8E2EE");
            SetBrush(resources, "BorderStrongBrush", "#94A3B8");
            SetBrush(resources, "SuccessBrush", "#16A34A");
            SetBrush(resources, "SuccessSoftBrush", "#DCFCE7");
            SetBrush(resources, "SuccessTextBrush", "#166534");
            SetBrush(resources, "WarningBrush", "#D97706");
            SetBrush(resources, "WarningSoftBrush", "#FEF3C7");
            SetBrush(resources, "WarningTextBrush", "#92400E");
            SetBrush(resources, "NeutralTileBrush", "#F3F4F6");
            SetBrush(resources, "NeutralTileBorderBrush", "#CBD5E1");
            SetBrush(resources, "InputBackgroundBrush", "#FFFFFF");
            SetBrush(resources, "InputBorderBrush", "#CBD5E1");
            SetBrush(resources, "ControlTrackBrush", "#CBD5E1");
        }

        var defaultAccent = highContrast ? "#38BDF8" : dark ? "#3B82F6" : "#2563EB";
        var rawAccent = NormalizeColor(settings.Get(ApplicationSettingKeys.AccentColor), defaultAccent);
        if (highContrast && rawAccent.Equals("#2563EB", StringComparison.OrdinalIgnoreCase))
            rawAccent = "#38BDF8";
        else if (dark && rawAccent.Equals("#2563EB", StringComparison.OrdinalIgnoreCase))
            rawAccent = "#3B82F6";

        var actionDefault = highContrast ? "#FF6B6B" : dark ? "#F87171" : "#EF4444";
        var action = NormalizeColor(settings.Get(ApplicationSettingKeys.ActionRequiredColor), actionDefault);
        if (highContrast && action.Equals("#EF4444", StringComparison.OrdinalIgnoreCase))
            action = "#FF6B6B";
        else if (dark && action.Equals("#EF4444", StringComparison.OrdinalIgnoreCase))
            action = "#F87171";

        var tallyDefault = highContrast ? "#4ADE80" : dark ? "#22C55E" : "#16A34A";
        var tallySelected = NormalizeColor(settings.Get(ApplicationSettingKeys.TallySelectedPeriodColor), tallyDefault);
        if (highContrast && tallySelected.Equals("#16A34A", StringComparison.OrdinalIgnoreCase))
            tallySelected = "#4ADE80";
        else if (dark && tallySelected.Equals("#16A34A", StringComparison.OrdinalIgnoreCase))
            tallySelected = "#22C55E";

        SetBrush(resources, "AccentBrush", rawAccent);
        SetBrush(resources, "AccentHoverBrush", highContrast ? "#7DD3FC" : dark ? "#60A5FA" : "#1D4ED8");
        SetBrush(resources, "AccentSoftBrush", highContrast ? "#0C4A6E" : dark ? "#1E3A5F" : WithOpacity(rawAccent, 0.14));
        SetBrush(resources, "ActionRequiredBrush", action);
        SetBrush(resources, "ActionRequiredSoftBrush", highContrast ? "#450A0A" : dark ? "#3D1A21" : WithOpacity(action, 0.14));
        SetBrush(resources, "ActionRequiredTextBrush", highContrast ? "#FF6B6B" : dark ? "#FCA5A5" : "#B91C1C");
        SetBrush(resources, "TallySelectedPeriodBrush", highContrast ? "#052E16" : dark ? "#123526" : WithOpacity(tallySelected, 0.24));
        SetBrush(resources, "TallySelectedPeriodBorderBrush", tallySelected);

        var density = (settings.Get(ApplicationSettingKeys.GridDensity) ?? "Comfortable").Trim();
        resources["GridRowHeight"] = density.Equals("Compact", StringComparison.OrdinalIgnoreCase)
            ? 28d
            : density.Equals("Spacious", StringComparison.OrdinalIgnoreCase)
                ? 40d
                : 34d;
    }

    private static void SetBrush(ResourceDictionary resources, string key, string colorText)
    {
        var color = (Color)ColorConverter.ConvertFromString(colorText)!;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static bool SafeSystemHighContrast()
    {
        try { return SystemParameters.HighContrast; }
        catch { return false; }
    }

    private static string NormalizeColor(string value, string fallback)
    {
        try
        {
            _ = (Color)ColorConverter.ConvertFromString(value)!;
            return value;
        }
        catch
        {
            return fallback;
        }
    }

    private static string WithOpacity(string value, double opacity)
    {
        var color = (Color)ColorConverter.ConvertFromString(value)!;
        return $"#{(byte)Math.Clamp(opacity * 255d, 0d, 255d):X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int number && number == 0;
        }
        catch
        {
            return false;
        }
    }
}
