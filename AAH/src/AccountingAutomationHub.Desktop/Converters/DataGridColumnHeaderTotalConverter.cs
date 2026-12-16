using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using AccountingAutomationHub.Desktop.Behaviors;

namespace AccountingAutomationHub.Desktop.Converters;

/// <summary>
/// Virtualization- and recycling-safe reader for column-header totals.
/// Because DataGridColumnHeader.Column is a plain CLR property (not a DependencyProperty),
/// binding directly to Column.(TotalText) goes stale whenever WPF recycles a header container
/// during horizontal scrolling, tab switches, or column reordering. Binding to
/// (Header, DisplayIndex, Content, DataGrid.TotalsVersion) forces re-evaluation whenever a
/// header container is recycled or the grid's totals refresh.
/// </summary>
public sealed class DataGridColumnHeaderTotalConverter : IMultiValueConverter
{
    public object? Convert(
        object[] values,
        Type targetType,
        object? parameter,
        CultureInfo culture)
    {
        var wantsToolTip = string.Equals(
            parameter?.ToString(),
            "ToolTip",
            StringComparison.OrdinalIgnoreCase);

        if (values is null || values.Length == 0 || values[0] is not DataGridColumnHeader header)
            return wantsToolTip ? null : string.Empty;

        var column = header.Column;
        if (column is null)
            return wantsToolTip ? null : string.Empty;

        if (wantsToolTip)
        {
            var tip = DataGridColumnFilterBehavior.GetTotalToolTip(column);
            return string.IsNullOrWhiteSpace(tip) ? null : tip;
        }

        return DataGridColumnFilterBehavior.GetTotalText(column) ?? string.Empty;
    }

    public object[] ConvertBack(
        object value,
        Type[] targetTypes,
        object parameter,
        CultureInfo culture) =>
        throw new NotSupportedException();
}
