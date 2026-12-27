using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AccountingAutomationHub.Desktop.Views;

public partial class UniversalCalculatorWindow : Window
{
    private decimal? _result;
    private decimal _memoryValue;
    private IReadOnlyList<decimal> _selectedValues = [];
    private string _selectionExpression = string.Empty;
    private bool _updatingSelectionExpression;
    private (decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst, decimal Total, decimal Rate, bool IsReverse)? _lastGstBreakdown;
    private string _lastTallyNarration = string.Empty;
    private int _checkIndex = -1;
    private readonly ObservableCollection<TapeEntry> _tape = [];
    private static readonly List<TapeEntry> SessionTape = [];

    private static readonly string[] OnesWords =
    [
        "", "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine",
        "Ten", "Eleven", "Twelve", "Thirteen", "Fourteen", "Fifteen", "Sixteen", "Seventeen", "Eighteen", "Nineteen"
    ];

    private static readonly string[] TensWords =
    [
        "", "", "Twenty", "Thirty", "Forty", "Fifty", "Sixty", "Seventy", "Eighty", "Ninety"
    ];

    public UniversalCalculatorWindow(
        string? seed = null,
        IReadOnlyList<decimal>? selectedValues = null,
        char initialOperator = '+')
    {
        InitializeComponent();
        TapeListBox.ItemsSource = _tape;
        foreach (var entry in SessionTape)
            _tape.Add(entry);
        UpdateTapeSummary();
        SetSeed(seed ?? string.Empty, selectedValues, initialOperator);
        Loaded += (_, _) =>
        {
            ExpressionBox.Focus();
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        };
    }

    public static void ClearSessionTape() => SessionTape.Clear();

    public static int SessionTapeCount => SessionTape.Count;

    public int TapeItemCount => _tape.Count;

    public decimal GrandTotalValue => _tape.Sum(t => t.Result);

    public void SetSeed(
        string seed,
        IReadOnlyList<decimal>? selectedValues = null,
        char initialOperator = '+')
    {
        _selectedValues = selectedValues?.ToArray() ?? [];
        if (_selectedValues.Count >= 2)
        {
            var effectiveOp = _selectedValues.Count > 2 && initialOperator is not ('+' or '-')
                ? '+'
                : initialOperator;
            ApplySelectionOperator(effectiveOp);
        }
        else
        {
            ExitSelectionMode();
            if (!string.IsNullOrWhiteSpace(seed))
                ExpressionBox.Text = seed;
        }

        UpdateGridStatsBanner();
        ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        ExpressionBox.Focus();
    }

    /// <summary>
    /// Fix12 live-grid mode. While Calculator remains open, changing the selection in
    /// any AAH DataGrid immediately replaces the selection expression with the current
    /// selected numeric values and applies the active operator. This intentionally does
    /// not focus the calculator window, so Ctrl/Shift multi-selection can continue in
    /// the source grid without the calculator stealing focus after every selected cell.
    /// </summary>
    public void SetLiveSelection(IReadOnlyList<decimal>? selectedValues, char initialOperator = '+')
    {
        var values = selectedValues?.ToArray() ?? [];
        if (values.Length >= 2)
        {
            _selectedValues = values;
            var effectiveOp = _selectedValues.Count > 2 && initialOperator is not ('+' or '-')
                ? '+'
                : initialOperator;
            ApplySelectionOperator(effectiveOp, focusExpression: false);
            UpdateGridStatsBanner();
            return;
        }

        ExitSelectionMode();
        _updatingSelectionExpression = true;
        try
        {
            ExpressionBox.Text = values.Length == 1
                ? FormatOperand(values[0])
                : string.Empty;
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        }
        finally
        {
            _updatingSelectionExpression = false;
        }

        UpdateGridStatsBanner();
        RefreshResult(false);
    }

    public static string FormatIndianNumber(decimal value, int minDecimals = 0)
    {
        var negative = value < 0m;
        var abs = Math.Abs(value);
        var rounded = Math.Round(abs, 6, MidpointRounding.AwayFromZero);
        var raw = rounded.ToString("0.######", CultureInfo.InvariantCulture);
        var parts = raw.Split('.');
        var intPart = parts[0];
        var fracPart = parts.Length > 1 ? parts[1] : string.Empty;
        if (minDecimals > 0 && fracPart.Length < minDecimals)
            fracPart = fracPart.PadRight(minDecimals, '0');

        string grouped;
        if (intPart.Length <= 3)
        {
            grouped = intPart;
        }
        else
        {
            var tail = intPart[^3..];
            var lead = intPart[..^3];
            var sb = new StringBuilder();
            for (var i = lead.Length; i > 0; i -= 2)
            {
                var start = Math.Max(0, i - 2);
                var segment = lead[start..i];
                if (sb.Length > 0) sb.Insert(0, ',');
                sb.Insert(0, segment);
            }
            grouped = $"{sb},{tail}";
        }

        var result = fracPart.Length > 0 ? $"{grouped}.{fracPart}" : grouped;
        return negative && abs > 0m ? "-" + result : result;
    }

    public static string AmountToIndianWords(decimal amount)
    {
        var rounded = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (rounded == 0m) return "Zero Rupees Only";

        var prefix = rounded < 0m ? "Minus " : string.Empty;
        var abs = Math.Abs(rounded);
        var rupees = (long)Math.Truncate(abs);
        var paise = (int)Math.Round((abs - rupees) * 100m, 0, MidpointRounding.AwayFromZero);

        var rupeeWords = rupees == 0 ? "Zero" : ConvertWholeIndianNumber(rupees);
        if (paise > 0)
        {
            var paiseWords = ConvertWholeIndianNumber(paise);
            return $"{prefix}Rupees {rupeeWords} and {paiseWords} Paise Only";
        }
        return $"{prefix}Rupees {rupeeWords} Only";
    }

    public static (decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst, decimal Total) ComputeGstForward(
        decimal taxable,
        decimal ratePercent)
    {
        var baseAmt = Math.Round(taxable, 2, MidpointRounding.AwayFromZero);
        var igst = Math.Round(baseAmt * ratePercent / 100m, 2, MidpointRounding.AwayFromZero);
        var cgst = Math.Round(igst / 2m, 2, MidpointRounding.AwayFromZero);
        var sgst = igst - cgst;
        return (baseAmt, cgst, sgst, igst, baseAmt + igst);
    }

    public static (decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst, decimal Total) ComputeGstReverse(
        decimal inclusiveTotal,
        decimal ratePercent)
    {
        var gross = Math.Round(inclusiveTotal, 2, MidpointRounding.AwayFromZero);
        var divisor = 1m + ratePercent / 100m;
        var baseAmt = divisor <= 0m ? gross : Math.Round(gross / divisor, 2, MidpointRounding.AwayFromZero);
        var igst = gross - baseAmt;
        var cgst = Math.Round(igst / 2m, 2, MidpointRounding.AwayFromZero);
        var sgst = igst - cgst;
        return (baseAmt, cgst, sgst, igst, gross);
    }

    public static (decimal Gross, decimal TdsAmount, decimal NetPayable) ComputeTds(
        decimal gross,
        decimal ratePercent)
    {
        var grossRounded = Math.Round(gross, 2, MidpointRounding.AwayFromZero);
        var tds = Math.Round(grossRounded * ratePercent / 100m, 2, MidpointRounding.AwayFromZero);
        return (grossRounded, tds, grossRounded - tds);
    }

    public static (decimal TaxAmount, int Days, decimal AnnualRate, decimal Interest, decimal TotalPayable) ComputeGstInterest(
        decimal taxAmount,
        int days,
        decimal annualRatePercent = 18m)
    {
        var safeDays = Math.Max(0, days);
        var safeRate = Math.Max(0m, annualRatePercent);
        var tax = Math.Round(taxAmount, 2, MidpointRounding.AwayFromZero);
        var interest = Math.Round(tax * (safeRate / 100m) * safeDays / 365m, 2, MidpointRounding.AwayFromZero);
        return (tax, safeDays, safeRate, interest, tax + interest);
    }

    public static string BuildTallyGstNarration(
        decimal taxable,
        decimal cgst,
        decimal sgst,
        decimal igst,
        decimal total,
        decimal ratePercent,
        bool isInterState)
    {
        if (isInterState)
        {
            return $"Taxable Rs. {FormatIndianNumber(taxable, 2)} + IGST @ {ratePercent:0.##}% Rs. {FormatIndianNumber(igst, 2)} = Total Rs. {FormatIndianNumber(total, 2)}";
        }

        var halfRate = ratePercent / 2m;
        return $"Taxable Rs. {FormatIndianNumber(taxable, 2)} + CGST @ {halfRate:0.##}% Rs. {FormatIndianNumber(cgst, 2)} + SGST @ {halfRate:0.##}% Rs. {FormatIndianNumber(sgst, 2)} = Total Rs. {FormatIndianNumber(total, 2)}";
    }

    public static (int Count, decimal Sum, decimal Average, decimal Min, decimal Max) ComputeGridStats(
        IReadOnlyList<decimal>? values)
    {
        if (values is null || values.Count == 0)
            return (0, 0m, 0m, 0m, 0m);

        var sum = 0m;
        var min = decimal.MaxValue;
        var max = decimal.MinValue;
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
        }
        return (values.Count, sum, sum / values.Count, min, max);
    }

    private static string ConvertWholeIndianNumber(long n)
    {
        if (n <= 0) return string.Empty;
        var parts = new List<string>();

        var crores = n / 10_000_000L;
        if (crores > 0)
        {
            parts.Add($"{ConvertWholeIndianNumber(crores)} Crore");
            n %= 10_000_000L;
        }

        var lakhs = n / 100_000L;
        if (lakhs > 0)
        {
            parts.Add($"{ConvertBelowHundred(lakhs)} Lakh");
            n %= 100_000L;
        }

        var thousands = n / 1_000L;
        if (thousands > 0)
        {
            parts.Add($"{ConvertBelowHundred(thousands)} Thousand");
            n %= 1_000L;
        }

        var hundreds = n / 100L;
        if (hundreds > 0)
        {
            parts.Add($"{OnesWords[hundreds]} Hundred");
            n %= 100L;
        }

        if (n > 0)
            parts.Add(ConvertBelowHundred(n));

        return string.Join(" ", parts);
    }

    private static string ConvertBelowHundred(long n)
    {
        if (n < 20) return OnesWords[n];
        var tens = TensWords[n / 10];
        var rem = n % 10;
        return rem > 0 ? $"{tens} {OnesWords[rem]}" : tens;
    }

    private bool IsSelectionMode => _selectedValues.Count >= 2;

    private void ExpressionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSelectionMode &&
            !_updatingSelectionExpression &&
            !string.Equals(ExpressionBox.Text, _selectionExpression, StringComparison.Ordinal))
        {
            ExitSelectionMode();
        }

        RefreshResult(false);
    }

    private void ExpressionBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RefreshResult(true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void ExpressionBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!IsSelectionMode || string.IsNullOrEmpty(e.Text)) return;

        var operation = e.Text switch
        {
            "+" => '+',
            "-" => '-',
            "*" or "×" when _selectedValues.Count == 2 => '*',
            "/" or "÷" when _selectedValues.Count == 2 => '/',
            _ => '\0'
        };

        if (operation != '\0')
        {
            ApplySelectionOperator(operation);
            e.Handled = true;
            return;
        }

        if (_selectedValues.Count > 2 && e.Text is ("*" or "/" or "×" or "÷" or "%"))
        {
            e.Handled = true;
            return;
        }

        ExitSelectionMode();
    }

    private void Input_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string text }) return;

        if (IsSelectionMode)
        {
            var selectionOperation = text switch
            {
                "+" => '+',
                "-" => '-',
                "×" when _selectedValues.Count == 2 => '*',
                "÷" when _selectedValues.Count == 2 => '/',
                _ => '\0'
            };

            if (selectionOperation != '\0')
            {
                ApplySelectionOperator(selectionOperation);
                return;
            }

            ExitSelectionMode();
        }

        InsertIntoExpression(text switch
        {
            "×" => "*",
            "÷" => "/",
            _ => text
        });
    }

    private void DoubleZero_Click(object sender, RoutedEventArgs e)
    {
        if (IsSelectionMode) ExitSelectionMode();
        InsertIntoExpression("00");
    }

    private void InsertIntoExpression(string insert)
    {
        var start = ExpressionBox.SelectionStart;
        ExpressionBox.Text = ExpressionBox.Text
            .Remove(start, ExpressionBox.SelectionLength)
            .Insert(start, insert);
        ExpressionBox.SelectionStart = start + insert.Length;
        ExpressionBox.Focus();
    }

    private void ApplySelectionOperator(char operation, bool focusExpression = true)
    {
        if (_selectedValues.Count < 2) return;
        if (_selectedValues.Count > 2 && operation is not ('+' or '-')) return;

        var separator = operation switch
        {
            '*' => "*",
            '/' => "/",
            '-' => "-",
            _ => "+"
        };

        _selectionExpression = string.Join(
            separator,
            _selectedValues.Select(FormatOperand));

        _updatingSelectionExpression = true;
        try
        {
            ExpressionBox.Text = _selectionExpression;
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        }
        finally
        {
            _updatingSelectionExpression = false;
        }

        UpdateSelectionOperatorAvailability();
        RefreshResult(false);
        if (focusExpression)
            ExpressionBox.Focus();
    }

    private static string FormatOperand(decimal value)
    {
        var formatted = value.ToString(
            "0.############################",
            CultureInfo.InvariantCulture);
        return value < 0 ? $"({formatted})" : formatted;
    }

    private void ExitSelectionMode()
    {
        _selectedValues = [];
        _selectionExpression = string.Empty;
        UpdateSelectionOperatorAvailability();
        UpdateGridStatsBanner();
    }

    private void UpdateGridStatsBanner()
    {
        if (GridStatsBorder is null || GridStatsText is null) return;
        if (_selectedValues.Count < 2)
        {
            GridStatsBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var stats = ComputeGridStats(_selectedValues);
        GridStatsText.Text =
            $"Selected: {stats.Count}   |   Sum: ₹ {FormatIndianNumber(stats.Sum, 2)}   |   " +
            $"Avg: ₹ {FormatIndianNumber(stats.Average, 2)}   |   " +
            $"Min: ₹ {FormatIndianNumber(stats.Min, 2)}   |   Max: ₹ {FormatIndianNumber(stats.Max, 2)}";
        GridStatsBorder.Visibility = Visibility.Visible;
    }

    private void UpdateSelectionOperatorAvailability()
    {
        if (MultiplyButton is null || DivideButton is null || PercentButton is null) return;
        var restricted = _selectedValues.Count > 2;
        MultiplyButton.IsEnabled = !restricted;
        DivideButton.IsEnabled = !restricted;
        PercentButton.IsEnabled = !restricted;
        MultiplyButton.ToolTip = restricted ? "For three or more selected values use + or -." : null;
        DivideButton.ToolTip = restricted ? "For three or more selected values use + or -." : null;
        PercentButton.ToolTip = restricted ? "For three or more selected values use + or -." : null;
        ModeBadgeText.Text = _checkIndex >= 0 && _checkIndex < _tape.Count
            ? $"CHECK {_checkIndex + 1}/{_tape.Count}"
            : IsSelectionMode
                ? $"LIVE SELECTION ({_selectedValues.Count})"
                : _lastGstBreakdown.HasValue ? "GST BREAKDOWN" : "STANDARD";
        Title = restricted
            ? $"Accounting Calculator — {_selectedValues.Count} selected (+ / -)"
            : _selectedValues.Count == 2
                ? "Accounting Calculator — 2 selected"
                : "Accounting Calculator";
    }

    private void Backspace_Click(object sender, RoutedEventArgs e)
    {
        if (IsSelectionMode) ExitSelectionMode();
        var start = ExpressionBox.SelectionStart;
        if (ExpressionBox.SelectionLength > 0)
            ExpressionBox.Text = ExpressionBox.Text.Remove(start, ExpressionBox.SelectionLength);
        else if (start > 0)
        {
            ExpressionBox.Text = ExpressionBox.Text.Remove(start - 1, 1);
            ExpressionBox.SelectionStart = start - 1;
        }
        ExpressionBox.Focus();
    }

    private void Equals_Click(object sender, RoutedEventArgs e)
    {
        ExitSelectionMode();
        RefreshResult(true);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ExitSelectionMode();
        _checkIndex = -1;
        _lastGstBreakdown = null;
        _lastTallyNarration = string.Empty;
        GstBreakdownBorder.Visibility = Visibility.Collapsed;
        ExpressionBox.Clear();
        ResultText.Text = "0";
        AmountInWordsText.Text = "Zero Rupees Only";
        _result = null;
        UpdateTapeSummary();
        UpdateSelectionOperatorAvailability();
        ExpressionBox.Focus();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_result.HasValue)
            Clipboard.SetText(_result.Value.ToString(
                "0.############################",
                CultureInfo.InvariantCulture));
    }

    private void CopyWords_Click(object sender, RoutedEventArgs e)
    {
        if (_result.HasValue)
            Clipboard.SetText(AmountToIndianWords(_result.Value));
    }

    private void AmountInWords_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_result.HasValue)
            Clipboard.SetText(AmountToIndianWords(_result.Value));
    }

    private void AddGst_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } ||
            !decimal.TryParse(tag, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate))
            return;
        if (!TryGetCurrentValue(out var current)) return;

        ExitSelectionMode();
        var gst = ComputeGstForward(current, rate);
        _lastGstBreakdown = (gst.Taxable, gst.Cgst, gst.Sgst, gst.Igst, gst.Total, rate, false);
        ShowGstBreakdown();
        CommitComputedValue($"{FormatOperand(current)} + {rate}% GST", gst.Total, $"+{rate}% GST");
    }

    private void ReverseGst_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } ||
            !decimal.TryParse(tag, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate))
            return;
        if (!TryGetCurrentValue(out var current)) return;

        ExitSelectionMode();
        var gst = ComputeGstReverse(current, rate);
        _lastGstBreakdown = (gst.Taxable, gst.Cgst, gst.Sgst, gst.Igst, gst.Total, rate, true);
        ShowGstBreakdown();
        var divisorText = (1m + rate / 100m).ToString("0.####", CultureInfo.InvariantCulture);
        CommitComputedValue($"{FormatOperand(current)} ÷ {divisorText} (Rev {rate:0.##}%)", gst.Taxable, $"Rev {rate:0.##}%");
    }

    private void AddCustomGst_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseCustomGstRate(out var rate) || !TryGetCurrentValue(out var current)) return;
        ExitSelectionMode();
        var gst = ComputeGstForward(current, rate);
        _lastGstBreakdown = (gst.Taxable, gst.Cgst, gst.Sgst, gst.Igst, gst.Total, rate, false);
        ShowGstBreakdown();
        CommitComputedValue($"{FormatOperand(current)} + {rate:0.##}% GST", gst.Total, $"+{rate:0.##}% GST");
    }

    private void ReverseCustomGst_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseCustomGstRate(out var rate) || !TryGetCurrentValue(out var current)) return;
        ExitSelectionMode();
        var gst = ComputeGstReverse(current, rate);
        _lastGstBreakdown = (gst.Taxable, gst.Cgst, gst.Sgst, gst.Igst, gst.Total, rate, true);
        ShowGstBreakdown();
        var divisorText = (1m + rate / 100m).ToString("0.####", CultureInfo.InvariantCulture);
        CommitComputedValue($"{FormatOperand(current)} ÷ {divisorText} (Rev {rate:0.##}%)", gst.Taxable, $"Rev {rate:0.##}%");
    }

    private bool TryParseCustomGstRate(out decimal rate)
    {
        rate = 0m;
        return CustomGstRateBox is not null &&
               decimal.TryParse(CustomGstRateBox.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out rate) &&
               rate >= 0m && rate <= 100m;
    }

    private void Tds_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } ||
            !decimal.TryParse(tag, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) ||
            !TryGetCurrentValue(out var current))
            return;

        ExitSelectionMode();
        _lastGstBreakdown = null;
        var res = ComputeTds(current, rate);
        GstBreakdownText.Text =
            $"Gross: ₹ {FormatIndianNumber(res.Gross, 2)}  |  " +
            $"TDS ({rate:0.##}%): ₹ {FormatIndianNumber(res.TdsAmount, 2)}  |  " +
            $"Net Payable: ₹ {FormatIndianNumber(res.NetPayable, 2)}";
        _lastTallyNarration =
            $"Gross Rs. {FormatIndianNumber(res.Gross, 2)} - TDS @ {rate:0.##}% Rs. {FormatIndianNumber(res.TdsAmount, 2)} = Net Payable Rs. {FormatIndianNumber(res.NetPayable, 2)}";
        GstBreakdownBorder.Visibility = Visibility.Visible;
        CommitComputedValue($"{FormatOperand(res.Gross)} - {rate:0.##}% TDS", res.NetPayable, $"TDS {rate:0.##}%");
        UpdateSelectionOperatorAvailability();
    }

    private void GstInterest_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var taxAmount)) return;
        if (!int.TryParse(GstInterestDaysBox?.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) || days < 0)
            days = 0;
        if (!decimal.TryParse(GstInterestRateBox?.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) || rate < 0m)
            rate = 18m;

        ExitSelectionMode();
        _lastGstBreakdown = null;
        var res = ComputeGstInterest(taxAmount, days, rate);
        GstBreakdownText.Text =
            $"Tax: ₹ {FormatIndianNumber(res.TaxAmount, 2)}  |  " +
            $"Int ({res.Days}d @ {res.AnnualRate:0.##}%): ₹ {FormatIndianNumber(res.Interest, 2)}  |  " +
            $"Total: ₹ {FormatIndianNumber(res.TotalPayable, 2)}";
        _lastTallyNarration =
            $"Tax Due Rs. {FormatIndianNumber(res.TaxAmount, 2)} + Sec 50 Interest ({res.Days} days @ {res.AnnualRate:0.##}% p.a.) Rs. {FormatIndianNumber(res.Interest, 2)} = Total Rs. {FormatIndianNumber(res.TotalPayable, 2)}";
        GstBreakdownBorder.Visibility = Visibility.Visible;
        CommitComputedValue($"Int({FormatOperand(res.TaxAmount)}, {res.Days}d @ {res.AnnualRate:0.##}%)", res.Interest, $"Int {res.Days}d");
        UpdateSelectionOperatorAvailability();
    }

    private void IgstModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_lastGstBreakdown.HasValue)
            ShowGstBreakdown();
    }

    private void ShowGstBreakdown()
    {
        if (_lastGstBreakdown is not { } g) return;
        var isInter = IgstModeToggle?.IsChecked == true;
        var halfRate = g.Rate / 2m;
        GstBreakdownText.Text = isInter
            ? $"Taxable: ₹ {FormatIndianNumber(g.Taxable, 2)}  |  IGST ({g.Rate:0.##}%): ₹ {FormatIndianNumber(g.Igst, 2)}  |  Total: ₹ {FormatIndianNumber(g.Total, 2)}"
            : $"Taxable: ₹ {FormatIndianNumber(g.Taxable, 2)}  |  CGST ({halfRate:0.##}%): ₹ {FormatIndianNumber(g.Cgst, 2)}  |  SGST ({halfRate:0.##}%): ₹ {FormatIndianNumber(g.Sgst, 2)}  |  Total: ₹ {FormatIndianNumber(g.Total, 2)}";
        _lastTallyNarration = BuildTallyGstNarration(g.Taxable, g.Cgst, g.Sgst, g.Igst, g.Total, g.Rate, isInter);
        GstBreakdownBorder.Visibility = Visibility.Visible;
        UpdateSelectionOperatorAvailability();
    }

    private void CopyGstBreakdown_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(GstBreakdownText.Text))
            Clipboard.SetText(GstBreakdownText.Text);
    }

    private void CopyTallyNarration_Click(object sender, RoutedEventArgs e)
    {
        var text = !string.IsNullOrWhiteSpace(_lastTallyNarration) ? _lastTallyNarration : GstBreakdownText.Text;
        if (!string.IsNullOrWhiteSpace(text))
            Clipboard.SetText(text);
    }

    private void DismissGstBreakdown_Click(object sender, RoutedEventArgs e)
    {
        _lastGstBreakdown = null;
        _lastTallyNarration = string.Empty;
        GstBreakdownBorder.Visibility = Visibility.Collapsed;
        UpdateSelectionOperatorAvailability();
    }

    private void Markup_Click(object sender, RoutedEventArgs e)
    {
        var raw = (ExpressionBox.Text ?? string.Empty).Trim();
        var commaParts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (commaParts.Length == 2 &&
            decimal.TryParse(commaParts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) &&
            decimal.TryParse(commaParts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var pct) &&
            pct < 100m)
        {
            var selling = Math.Round(cost / (1m - pct / 100m), 2, MidpointRounding.AwayFromZero);
            CommitComputedValue($"MU({FormatOperand(cost)}, {pct}%)", selling, $"MU {pct}%");
            return;
        }

        if (!TryGetCurrentValue(out var current)) return;
        const decimal defaultMarginPercent = 20m;
        var markedUp = Math.Round(current / (1m - defaultMarginPercent / 100m), 2, MidpointRounding.AwayFromZero);
        CommitComputedValue($"MU({FormatOperand(current)}, 20%)", markedUp, "MU 20%");
    }

    private void Round0_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        var rounded = Math.Round(current, 0, MidpointRounding.AwayFromZero);
        CommitComputedValue($"Round0({FormatOperand(current)})", rounded, "Round 0");
    }

    private void Round2_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        var rounded = Math.Round(current, 2, MidpointRounding.AwayFromZero);
        CommitComputedValue($"Round2({FormatOperand(current)})", rounded, "Round 2");
    }

    private void Negate_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        var negated = -current;
        ExpressionBox.Text = FormatOperand(negated);
        ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
    }

    private void Square_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        try
        {
            var squared = current * current;
            CommitComputedValue($"({FormatOperand(current)})²", squared, "x²");
        }
        catch (OverflowException)
        {
            ResultText.Text = "Overflow";
        }
    }

    private void Sqrt_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current) || current < 0m)
        {
            ResultText.Text = "Invalid √";
            return;
        }

        var root = (decimal)Math.Sqrt((double)current);
        CommitComputedValue($"√({FormatOperand(current)})", Math.Round(root, 6, MidpointRounding.AwayFromZero), "√x");
    }

    private void Reciprocal_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current) || current == 0m)
        {
            ResultText.Text = "÷ 0";
            return;
        }

        CommitComputedValue($"1 / ({FormatOperand(current)})", Math.Round(1m / current, 6, MidpointRounding.AwayFromZero), "1/x");
    }

    private void MemoryClear_Click(object sender, RoutedEventArgs e)
    {
        _memoryValue = 0m;
        UpdateMemoryBadge();
    }

    private void MemoryRecall_Click(object sender, RoutedEventArgs e)
    {
        ExitSelectionMode();
        ExpressionBox.Text = FormatOperand(_memoryValue);
        ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        ExpressionBox.Focus();
    }

    private void MemoryAdd_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        _memoryValue += current;
        UpdateMemoryBadge();
    }

    private void MemorySubtract_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        _memoryValue -= current;
        UpdateMemoryBadge();
    }

    private void MemoryStore_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetCurrentValue(out var current)) return;
        _memoryValue = current;
        UpdateMemoryBadge();
    }

    private void UpdateMemoryBadge()
    {
        if (_memoryValue == 0m)
        {
            MemoryBadgeBorder.Visibility = Visibility.Collapsed;
            return;
        }
        MemoryBadgeText.Text = $"M: {FormatIndianNumber(_memoryValue, 2)}";
        MemoryBadgeBorder.Visibility = Visibility.Visible;
    }

    private void PinToggle_Changed(object sender, RoutedEventArgs e) =>
        Topmost = PinToggle.IsChecked == true;

    private void TapeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (TapePanel is null || TapeSpacerColumn is null || TapeColumn is null) return;
        const double tapeColumnWidth = 215d;
        const double tapeSpacerWidth = 10d;
        const double tapeExtraWidth = tapeColumnWidth + tapeSpacerWidth;
        var show = TapeToggle.IsChecked == true;
        TapePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TapeSpacerColumn.Width = show ? new GridLength(tapeSpacerWidth) : new GridLength(0);
        TapeColumn.Width = show ? new GridLength(tapeColumnWidth) : new GridLength(0);

        if (!IsLoaded) return;
        var workArea = SystemParameters.WorkArea;
        if (show)
        {
            MinWidth = Math.Min(575d, Math.Max(350d, workArea.Width - 24d));
            Width = Math.Min(workArea.Width - 16d, Math.Max(Width + tapeExtraWidth, 610d));
            if (Left + Width > workArea.Right)
                Left = Math.Max(workArea.Left, workArea.Right - Width - 8d);
        }
        else
        {
            MinWidth = 350d;
            Width = Math.Max(385d, Width - tapeExtraWidth);
        }
    }

    private void TaxToolsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (TaxToolsPanel is null) return;
        const double taxDrawerExtraHeight = 108d;
        var show = TaxToolsToggle.IsChecked == true;
        TaxToolsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (!IsLoaded) return;
        if (show)
        {
            MinHeight = 540d;
            Height = Math.Max(Height + taxDrawerExtraHeight, 583d);
        }
        else
        {
            MinHeight = 435d;
            Height = Math.Max(475d, Height - taxDrawerExtraHeight);
        }
    }

    private void TapeStepUp_Click(object sender, RoutedEventArgs e)
    {
        if (_tape.Count == 0) return;
        var next = _checkIndex <= 0 ? _tape.Count - 1 : _checkIndex - 1;
        EnterTapeCheckStep(next);
    }

    private void TapeStepDown_Click(object sender, RoutedEventArgs e)
    {
        if (_tape.Count == 0) return;
        var next = _checkIndex < 0 || _checkIndex >= _tape.Count - 1 ? 0 : _checkIndex + 1;
        EnterTapeCheckStep(next);
    }

    private void EnterTapeCheckStep(int index)
    {
        if (index < 0 || index >= _tape.Count) return;
        _checkIndex = index;
        var entry = _tape[index];
        TapeListBox.SelectedIndex = index;
        TapeListBox.ScrollIntoView(entry);
        _updatingSelectionExpression = true;
        try
        {
            ExpressionBox.Text = entry.Expression;
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        }
        finally
        {
            _updatingSelectionExpression = false;
        }
        RefreshResult(false);
        UpdateTapeSummary();
        UpdateSelectionOperatorAvailability();
        ExpressionBox.Focus();
    }

    private void TapeApplyEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_checkIndex < 0 || _checkIndex >= _tape.Count) return;
        if (!TryUpdateTapeStep(_checkIndex, ExpressionBox.Text))
            ResultText.Text = "Check expr";
    }

    public bool TryUpdateTapeStep(int index, string newExpression)
    {
        if (index < 0 || index >= _tape.Count || string.IsNullOrWhiteSpace(newExpression))
            return false;
        decimal evaluated;
        var trimmed = newExpression.Trim();
        try
        {
            evaluated = new Parser(trimmed).Parse();
        }
        catch
        {
            return false;
        }

        var old = _tape[index];
        var updatedNote = string.IsNullOrWhiteSpace(old.Note)
            ? "Corrected"
            : old.Note.Contains("(Edited)", StringComparison.Ordinal) ? old.Note : $"{old.Note} (Edited)";
        var updated = new TapeEntry(trimmed, evaluated, $"₹ {FormatIndianNumber(evaluated, 2)}", updatedNote);
        _tape[index] = updated;
        if (index < SessionTape.Count)
            SessionTape[index] = updated;

        _checkIndex = -1;
        _result = evaluated;
        ResultText.Text = $"₹ {FormatIndianNumber(evaluated)}";
        AmountInWordsText.Text = AmountToIndianWords(evaluated);
        _updatingSelectionExpression = true;
        try
        {
            ExpressionBox.Text = evaluated.ToString("0.############################", CultureInfo.InvariantCulture);
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        }
        finally
        {
            _updatingSelectionExpression = false;
        }
        UpdateTapeSummary();
        UpdateSelectionOperatorAvailability();
        return true;
    }

    private void TapeListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TapeListBox.SelectedItem is not TapeEntry entry) return;
        ExitSelectionMode();
        ExpressionBox.Text = FormatOperand(entry.Result);
        ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        ExpressionBox.Focus();
    }

    private void RecallGrandTotal_Click(object sender, RoutedEventArgs e)
    {
        if (_tape.Count == 0) return;
        ExitSelectionMode();
        var gt = _tape.Sum(t => t.Result);
        ExpressionBox.Text = FormatOperand(gt);
        ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        ExpressionBox.Focus();
    }

    private void CopyTape_Click(object sender, RoutedEventArgs e)
    {
        if (_tape.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var entry in _tape)
        {
            sb.AppendLine($"{entry.Expression} = {entry.FormattedResult}" +
                          (string.IsNullOrEmpty(entry.Note) ? string.Empty : $" [{entry.Note}]"));
        }
        sb.AppendLine($"Grand Total = ₹ {FormatIndianNumber(_tape.Sum(t => t.Result), 2)}");
        Clipboard.SetText(sb.ToString());
    }

    private void ClearTape_Click(object sender, RoutedEventArgs e)
    {
        _tape.Clear();
        SessionTape.Clear();
        _checkIndex = -1;
        UpdateTapeSummary();
        UpdateSelectionOperatorAvailability();
    }

    private void UpdateTapeSummary()
    {
        TapeCountText.Text = _tape.Count == 1 ? "1 item" : $"{_tape.Count:N0} items";
        GrandTotalText.Text = $"₹ {FormatIndianNumber(_tape.Sum(t => t.Result), 2)}";
        if (TapeStepIndicator is not null)
        {
            TapeStepIndicator.Text = _checkIndex >= 0 && _checkIndex < _tape.Count
                ? $"Step {_checkIndex + 1}/{_tape.Count}"
                : $"Step 0/{_tape.Count}";
        }
        if (TapeApplyEditButton is not null)
            TapeApplyEditButton.IsEnabled = _checkIndex >= 0 && _checkIndex < _tape.Count;
    }

    private bool TryGetCurrentValue(out decimal value)
    {
        if (_result.HasValue)
        {
            value = _result.Value;
            return true;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(ExpressionBox.Text))
            {
                value = new Parser(ExpressionBox.Text).Parse();
                return true;
            }
        }
        catch { }

        value = 0m;
        return false;
    }

    private void CommitComputedValue(string tapeExpression, decimal value, string note)
    {
        _result = value;
        ResultText.Text = $"₹ {FormatIndianNumber(value)}";
        AmountInWordsText.Text = AmountToIndianWords(value);

        var entry = new TapeEntry(tapeExpression, value, $"₹ {FormatIndianNumber(value, 2)}", note);
        _tape.Add(entry);
        SessionTape.Add(entry);
        _checkIndex = -1;
        UpdateTapeSummary();

        var plain = value.ToString("0.############################", CultureInfo.InvariantCulture);
        _updatingSelectionExpression = true;
        try
        {
            ExpressionBox.Text = plain;
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        }
        finally
        {
            _updatingSelectionExpression = false;
        }
        ExpressionBox.Focus();
    }

    private void RefreshResult(bool replace)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ExpressionBox.Text))
            {
                ResultText.Text = "0";
                AmountInWordsText.Text = "Zero Rupees Only";
                _result = null;
                return;
            }

            var originalExpression = ExpressionBox.Text.Trim();
            var value = new Parser(originalExpression).Parse();
            _result = value;
            ResultText.Text = $"₹ {FormatIndianNumber(value)}";
            AmountInWordsText.Text = AmountToIndianWords(value);

            if (replace)
            {
                var entry = new TapeEntry(originalExpression, value, $"₹ {FormatIndianNumber(value, 2)}", string.Empty);
                _tape.Add(entry);
                SessionTape.Add(entry);
                _checkIndex = -1;
                UpdateTapeSummary();

                var plain = value.ToString("0.############################", CultureInfo.InvariantCulture);
                ExpressionBox.Text = plain;
                ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
            }
        }
        catch
        {
            _result = null;
            ResultText.Text = "…";
            AmountInWordsText.Text = string.Empty;
        }
    }

    private sealed record TapeEntry(string Expression, decimal Result, string FormattedResult, string Note);

    private sealed class Parser
    {
        private readonly string _text;
        private int _index;

        public Parser(string text) => _text = text.Replace('×', '*').Replace('÷', '/');

        public decimal Parse()
        {
            var value = Expression();
            Skip();
            if (_index != _text.Length) throw new FormatException();
            return value;
        }

        private decimal Expression()
        {
            var value = Term();
            while (true)
            {
                Skip();
                if (Take('+')) value += Term();
                else if (Take('-')) value -= Term();
                else return value;
            }
        }

        private decimal Term()
        {
            var value = Factor();
            while (true)
            {
                Skip();
                if (Take('*')) value *= Factor();
                else if (Take('/'))
                {
                    var divisor = Factor();
                    if (divisor == 0) throw new DivideByZeroException();
                    value /= divisor;
                }
                else return value;
            }
        }

        private decimal Factor()
        {
            Skip();
            decimal value;
            if (Take('+')) value = Factor();
            else if (Take('-')) value = -Factor();
            else if (Take('('))
            {
                value = Expression();
                Skip();
                if (!Take(')')) throw new FormatException();
            }
            else value = Number();
            Skip();
            while (Take('%'))
            {
                value /= 100m;
                Skip();
            }
            return value;
        }

        private decimal Number()
        {
            Skip();
            var start = _index;
            var dot = false;
            while (_index < _text.Length)
            {
                var c = _text[_index];
                if (char.IsDigit(c) || c == ',')
                {
                    _index++;
                    continue;
                }
                if (c == '.' && !dot)
                {
                    dot = true;
                    _index++;
                    continue;
                }
                break;
            }
            if (start == _index) throw new FormatException();
            return decimal.Parse(
                _text[start.._index].Replace(",", string.Empty),
                NumberStyles.Number,
                CultureInfo.InvariantCulture);
        }

        private void Skip()
        {
            while (_index < _text.Length && char.IsWhiteSpace(_text[_index])) _index++;
        }

        private bool Take(char c)
        {
            if (_index < _text.Length && _text[_index] == c)
            {
                _index++;
                return true;
            }
            return false;
        }
    }
}
