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
    private readonly ObservableCollection<TapeEntry> _tape = [];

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
        IReadOnlyList<decimal>? selectedValues = null)
    {
        InitializeComponent();
        TapeListBox.ItemsSource = _tape;
        SetSeed(seed ?? string.Empty, selectedValues);
        Loaded += (_, _) =>
        {
            ExpressionBox.Focus();
            ExpressionBox.SelectionStart = ExpressionBox.Text.Length;
        };
    }

    public void SetSeed(
        string seed,
        IReadOnlyList<decimal>? selectedValues = null)
    {
        _selectedValues = selectedValues?.ToArray() ?? [];
        if (_selectedValues.Count >= 2)
        {
            ApplySelectionOperator('+');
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
    /// selected numeric values and defaults back to addition. This intentionally does
    /// not focus the calculator window, so Ctrl/Shift multi-selection can continue in
    /// the source grid without the calculator stealing focus after every selected cell.
    /// </summary>
    public void SetLiveSelection(IReadOnlyList<decimal>? selectedValues)
    {
        var values = selectedValues?.ToArray() ?? [];
        if (values.Length >= 2)
        {
            _selectedValues = values;
            ApplySelectionOperator('+', focusExpression: false);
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
        ModeBadgeText.Text = IsSelectionMode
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
        _lastGstBreakdown = null;
        GstBreakdownBorder.Visibility = Visibility.Collapsed;
        ExpressionBox.Clear();
        ResultText.Text = "0";
        AmountInWordsText.Text = "Zero Rupees Only";
        _result = null;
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
        CommitComputedValue($"{FormatOperand(current)} ÷ 1.{rate:00} (Rev {rate}%)", gst.Taxable, $"Rev {rate}%");
    }

    private void ShowGstBreakdown()
    {
        if (_lastGstBreakdown is not { } g) return;
        var halfRate = g.Rate / 2m;
        GstBreakdownText.Text =
            $"Taxable: ₹ {FormatIndianNumber(g.Taxable, 2)}  |  " +
            $"CGST ({halfRate:0.##}%): ₹ {FormatIndianNumber(g.Cgst, 2)}  |  " +
            $"SGST ({halfRate:0.##}%): ₹ {FormatIndianNumber(g.Sgst, 2)}  |  " +
            $"IGST ({g.Rate:0.##}%): ₹ {FormatIndianNumber(g.Igst, 2)}  |  " +
            $"Total: ₹ {FormatIndianNumber(g.Total, 2)}";
        GstBreakdownBorder.Visibility = Visibility.Visible;
        UpdateSelectionOperatorAvailability();
    }

    private void CopyGstBreakdown_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(GstBreakdownText.Text))
            Clipboard.SetText(GstBreakdownText.Text);
    }

    private void DismissGstBreakdown_Click(object sender, RoutedEventArgs e)
    {
        _lastGstBreakdown = null;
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
        var show = TapeToggle.IsChecked == true;
        TapePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TapeSpacerColumn.Width = show ? new GridLength(12) : new GridLength(0);
        TapeColumn.Width = show ? new GridLength(240) : new GridLength(0);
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
        UpdateTapeSummary();
    }

    private void UpdateTapeSummary()
    {
        TapeCountText.Text = _tape.Count == 1 ? "1 item" : $"{_tape.Count:N0} items";
        GrandTotalText.Text = $"₹ {FormatIndianNumber(_tape.Sum(t => t.Result), 2)}";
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

        _tape.Add(new TapeEntry(tapeExpression, value, $"₹ {FormatIndianNumber(value, 2)}", note));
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
                _tape.Add(new TapeEntry(originalExpression, value, $"₹ {FormatIndianNumber(value, 2)}", string.Empty));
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
