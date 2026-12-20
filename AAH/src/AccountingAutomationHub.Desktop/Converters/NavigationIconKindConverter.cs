using System.Globalization;
using System.Windows.Data;
using MahApps.Metro.IconPacks;

namespace AccountingAutomationHub.Desktop.Converters;

/// <summary>
/// Maps sidebar navigation titles to crisp Material vector icons while preserving
/// NavigationItem's original single-letter fallback property and ToString contract.
/// </summary>
public sealed class NavigationIconKindConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var title = value?.ToString()?.Trim() ?? string.Empty;
        return title switch
        {
            "Dashboard" => PackIconMaterialKind.ViewDashboardOutline,
            "Banking" => PackIconMaterialKind.BankOutline,
            "Cash Entry" => PackIconMaterialKind.CashRegister,
            "Purchase" => PackIconMaterialKind.CartArrowDown,
            "Sales" => PackIconMaterialKind.ReceiptTextOutline,
            "Ledger Master" => PackIconMaterialKind.BookOpenVariant,
            "Stock Master" => PackIconMaterialKind.PackageVariantClosed,
            "Journal" => PackIconMaterialKind.NotebookEditOutline,
            "Balance Sheet" => PackIconMaterialKind.ScaleBalance,
            "P&L" => PackIconMaterialKind.ChartLineVariant,
            "Financial Statements" => PackIconMaterialKind.FileChartOutline,
            "Income Tax" => PackIconMaterialKind.CalculatorVariantOutline,
            "GST" => PackIconMaterialKind.FilePercentOutline,
            "Portal Logins" => PackIconMaterialKind.ShieldKeyOutline,
            "26AS" => PackIconMaterialKind.FileDocumentCheckOutline,
            "Ledger Verification" => PackIconMaterialKind.FileDocumentCheckOutline,
            "Branch / Divisions" => PackIconMaterialKind.SourceBranch,
            "Tally" => PackIconMaterialKind.SyncCircle,
            "Tally Import" => PackIconMaterialKind.DatabaseImportOutline,
            "Mobile Link" => PackIconMaterialKind.CellphoneLink,
            "Nil Returns" => PackIconMaterialKind.CheckboxMarkedCircleOutline,
            "Fixed Assets" => PackIconMaterialKind.Domain,
            "Finance Center" => PackIconMaterialKind.Finance,
            "Action Center" => PackIconMaterialKind.LightningBoltOutline,
            "Team" => PackIconMaterialKind.AccountGroupOutline,
            "Work" => PackIconMaterialKind.ClipboardCheckOutline,
            "Notifications" => PackIconMaterialKind.BellOutline,
            "Remote Assist" => PackIconMaterialKind.RemoteDesktop,
            "Administration" => PackIconMaterialKind.ShieldAccountOutline,
            "Settings" => PackIconMaterialKind.CogOutline,
            _ => PackIconMaterialKind.CircleMedium
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
