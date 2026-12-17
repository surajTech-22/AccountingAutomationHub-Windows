using System.Globalization;
using System.Text.RegularExpressions;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Maps GST Reconciliation reporting periods (Monthly YYYYMM or Quarterly quarter-end YYYYMM / YYYYQ1..Q4)
/// to Purchase/Sales MultiSearchFilterBar date terms (GstDate) and reverse-maps active Purchase/Sales/Journal
/// filters or row dates back to the corresponding GST period key.
/// </summary>
public static class GstPeriodNavigationHelper
{
    private static readonly Dictionary<string, int> MonthLookup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["january"] = 1,
        ["feb"] = 2, ["february"] = 2,
        ["mar"] = 3, ["march"] = 3,
        ["apr"] = 4, ["april"] = 4,
        ["may"] = 5,
        ["jun"] = 6, ["june"] = 6,
        ["jul"] = 7, ["july"] = 7,
        ["aug"] = 8, ["august"] = 8,
        ["sep"] = 9, ["sept"] = 9, ["september"] = 9,
        ["oct"] = 10, ["october"] = 10,
        ["nov"] = 11, ["november"] = 11,
        ["dec"] = 12, ["december"] = 12
    };

    private static readonly string[] FullMonthNames =
    [
        string.Empty,
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December"
    ];

    private static readonly string[] ShortMonthNames =
    [
        string.Empty,
        "Jan", "Feb", "Mar", "Apr", "May", "Jun",
        "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
    ];

    public static bool IsQuarterly(string? reportingFrequency) =>
        !string.IsNullOrWhiteSpace(reportingFrequency) &&
        reportingFrequency.Contains("Quarter", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Converts a GST period key (e.g. "202505" or "202506" in Quarterly mode or "2025Q1")
    /// into a filter expression understood by MultiSearchFilterBar / DataGridColumnFilterBehavior.TryParseMonthRange.
    /// </summary>
    public static string BuildModuleSearchFilterText(string? periodKey, string? reportingFrequency)
    {
        if (!TryParsePeriodKey(periodKey, out _, out var month, out var explicitQuarter))
            return string.Empty;

        if (explicitQuarter || IsQuarterly(reportingFrequency))
        {
            return month switch
            {
                4 or 5 or 6 => "April to June",
                7 or 8 or 9 => "July to September",
                10 or 11 or 12 => "October to December",
                _ => "January to March"
            };
        }

        return FullMonthNames[month];
    }

    public static string BuildPeriodShortLabel(string? periodKey, string? reportingFrequency)
    {
        if (!TryParsePeriodKey(periodKey, out var year, out var month, out var explicitQuarter))
            return (periodKey ?? string.Empty).Trim();

        if (explicitQuarter || IsQuarterly(reportingFrequency))
        {
            return month switch
            {
                4 or 5 or 6 => $"Q1 Apr–Jun {year}",
                7 or 8 or 9 => $"Q2 Jul–Sep {year}",
                10 or 11 or 12 => $"Q3 Oct–Dec {year}",
                _ => $"Q4 Jan–Mar {year}"
            };
        }

        return $"{ShortMonthNames[month]} {year}";
    }

    public static string BuildCompactButtonTag(string? periodKey, string? reportingFrequency)
    {
        if (!TryParsePeriodKey(periodKey, out _, out var month, out var explicitQuarter))
            return string.Empty;

        if (explicitQuarter || IsQuarterly(reportingFrequency))
        {
            return month switch
            {
                4 or 5 or 6 => "Q1",
                7 or 8 or 9 => "Q2",
                10 or 11 or 12 => "Q3",
                _ => "Q4"
            };
        }

        return ShortMonthNames[month];
    }

    /// <summary>
    /// Returns the ordered list of YYYYMM calendar months covered by a GST reporting period.
    /// For Monthly returns this is a single month; for Quarterly returns this is all 3 months of that quarter.
    /// </summary>
    public static IReadOnlyList<string> GetCoveredMonthKeys(string? periodKey, string? reportingFrequency)
    {
        if (!TryParsePeriodKey(periodKey, out var year, out var month, out var explicitQuarter))
            return [];

        if (explicitQuarter || IsQuarterly(reportingFrequency))
        {
            var quarterStartMonth = month switch
            {
                4 or 5 or 6 => 4,
                7 or 8 or 9 => 7,
                10 or 11 or 12 => 10,
                _ => 1
            };
            return
            [
                $"{year:0000}{quarterStartMonth:00}",
                $"{year:0000}{quarterStartMonth + 1:00}",
                $"{year:0000}{quarterStartMonth + 2:00}"
            ];
        }

        return [$"{year:0000}{month:00}"];
    }

    public static string ResolvePeriodKeyFromDate(DateTime? date) =>
        date.HasValue ? $"{date.Value.Year:0000}{date.Value.Month:00}" : string.Empty;

    /// <summary>
    /// Extracts a YYYYMM period key from a Purchase/Sales search box string such as
    /// "May", "May 2025", "April to June", "Oct", or "202505".
    /// </summary>
    public static bool TryResolvePeriodKeyFromSearchText(
        string? searchText,
        string? financialYear,
        out string periodKey)
    {
        periodKey = string.Empty;
        var text = (searchText ?? string.Empty).Trim();
        if (text.Length == 0) return false;

        var fyStartYear = ParseFinancialYearStartYear(financialYear);
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rawTerm in parts)
        {
            var term = rawTerm.Trim();
            if (term.Length == 0) continue;

            // Direct YYYYMM
            if (term.Length == 6 &&
                int.TryParse(term[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var directYear) &&
                int.TryParse(term[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var directMonth) &&
                directMonth is >= 1 and <= 12)
            {
                periodKey = $"{directYear:0000}{directMonth:00}";
                return true;
            }

            // Month range like "April to June" -> quarter-end / end month
            var rangeParts = Regex.Split(term, @"\s+to\s+", RegexOptions.IgnoreCase);
            if (rangeParts.Length == 2 &&
                TryParseMonthToken(rangeParts[0], out _) &&
                TryParseMonthToken(rangeParts[1], out var endMonth))
            {
                var resolvedYear = ResolveYearForMonth(endMonth, fyStartYear);
                if (resolvedYear > 0)
                {
                    periodKey = $"{resolvedYear:0000}{endMonth:00}";
                    return true;
                }
            }

            // Single month token like "May" or "May 2025" or "May-2025"
            var monthYearMatch = Regex.Match(term, @"^([A-Za-z]{3,9})(?:[\s\-/]+(\d{2,4}))?$");
            if (monthYearMatch.Success &&
                MonthLookup.TryGetValue(monthYearMatch.Groups[1].Value, out var matchedMonth))
            {
                var resolvedYear = 0;
                if (monthYearMatch.Groups[2].Success &&
                    int.TryParse(monthYearMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var explicitYear))
                {
                    resolvedYear = explicitYear < 100 ? 2000 + explicitYear : explicitYear;
                }
                else
                {
                    resolvedYear = ResolveYearForMonth(matchedMonth, fyStartYear);
                }

                if (resolvedYear > 0)
                {
                    periodKey = $"{resolvedYear:0000}{matchedMonth:00}";
                    return true;
                }
            }
        }

        return false;
    }

    public static bool TryParsePeriodKey(
        string? periodKey,
        out int year,
        out int month,
        out bool explicitQuarter)
    {
        year = 0;
        month = 0;
        explicitQuarter = false;
        var text = (periodKey ?? string.Empty).Trim().ToUpperInvariant();
        if (text.Length == 6 &&
            int.TryParse(text[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out year) &&
            int.TryParse(text[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out month) &&
            month is >= 1 and <= 12)
        {
            return true;
        }

        // Quarter shorthand like "2025Q1" (Q1=Apr-Jun of FY 2025-26 -> 2025-06, Q4=Jan-Mar -> 2026-03)
        var qMatch = Regex.Match(text, @"^(\d{4})Q([1-4])$");
        if (qMatch.Success &&
            int.TryParse(qMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fyStart) &&
            int.TryParse(qMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quarter))
        {
            explicitQuarter = true;
            (year, month) = quarter switch
            {
                1 => (fyStart, 6),
                2 => (fyStart, 9),
                3 => (fyStart, 12),
                _ => (fyStart + 1, 3)
            };
            return true;
        }

        return false;
    }

    private static bool TryParseMonthToken(string token, out int month) =>
        MonthLookup.TryGetValue((token ?? string.Empty).Trim(), out month);

    private static int ParseFinancialYearStartYear(string? financialYear)
    {
        if (string.IsNullOrWhiteSpace(financialYear)) return 0;
        var digits = new string(financialYear
            .Trim()
            .TakeWhile(character => character != '-')
            .Where(char.IsDigit)
            .ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var startYear)
            ? startYear
            : 0;
    }

    private static int ResolveYearForMonth(int month, int fyStartYear)
    {
        if (fyStartYear <= 0) return DateTime.Today.Year;
        return month >= 4 ? fyStartYear : fyStartYear + 1;
    }
}
