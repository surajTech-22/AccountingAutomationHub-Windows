using System.Globalization;
using AccountingAutomationHub.Desktop.Views;

namespace AccountingAutomationHub.Desktop.Services;

public enum LiveCalculatorFunction
{
    Sum,
    Subtract,
    Multiply,
    Divide,
    Average,
    Min,
    Max,
    Count
}

public sealed record TopBarCalculatorEvaluation(
    bool IsActive,
    string DisplayText,
    string Symbol,
    string TooltipText,
    decimal? NumericValue,
    char? ArithmeticOperator);

/// <summary>
/// Evaluates live multi-cell DataGrid selections for the top-bar Calculator pill
/// without requiring the full UniversalCalculatorWindow to be open.
/// </summary>
public static class TopBarCalculatorEvaluator
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public static string GetSymbol(LiveCalculatorFunction function) => function switch
    {
        LiveCalculatorFunction.Sum => "+",
        LiveCalculatorFunction.Subtract => "−",
        LiveCalculatorFunction.Multiply => "×",
        LiveCalculatorFunction.Divide => "÷",
        LiveCalculatorFunction.Average => "Avg",
        LiveCalculatorFunction.Min => "Min",
        LiveCalculatorFunction.Max => "Max",
        LiveCalculatorFunction.Count => "#",
        _ => "+"
    };

    public static string GetFunctionName(LiveCalculatorFunction function) => function switch
    {
        LiveCalculatorFunction.Sum => "Sum",
        LiveCalculatorFunction.Subtract => "Subtract",
        LiveCalculatorFunction.Multiply => "Multiply",
        LiveCalculatorFunction.Divide => "Divide",
        LiveCalculatorFunction.Average => "Average",
        LiveCalculatorFunction.Min => "Min",
        LiveCalculatorFunction.Max => "Max",
        LiveCalculatorFunction.Count => "Count",
        _ => "Sum"
    };

    public static char? GetArithmeticOperator(LiveCalculatorFunction function) => function switch
    {
        LiveCalculatorFunction.Sum => '+',
        LiveCalculatorFunction.Subtract => '-',
        LiveCalculatorFunction.Multiply => '*',
        LiveCalculatorFunction.Divide => '/',
        _ => null
    };

    public static TopBarCalculatorEvaluation Evaluate(
        IReadOnlyList<decimal>? values,
        LiveCalculatorFunction function)
    {
        var symbol = GetSymbol(function);
        if (values is null || values.Count < 2)
        {
            return new TopBarCalculatorEvaluation(
                false,
                "Calculator",
                symbol,
                "Open the universal calculator (Ctrl+Alt+C)",
                null,
                null);
        }

        var stats = UniversalCalculatorWindow.ComputeGridStats(values);
        var anyFractionalInput = values.Any(v => v != decimal.Truncate(v));
        decimal? computed = null;
        string displayText;

        switch (function)
        {
            case LiveCalculatorFunction.Sum:
                computed = stats.Sum;
                displayText = FormatCompactValue(computed.Value, anyFractionalInput);
                break;

            case LiveCalculatorFunction.Subtract:
            {
                var diff = values[0];
                for (var i = 1; i < values.Count; i++)
                    diff -= values[i];
                computed = diff;
                displayText = FormatCompactValue(diff, anyFractionalInput);
                break;
            }

            case LiveCalculatorFunction.Multiply:
            {
                try
                {
                    var product = values[0];
                    for (var i = 1; i < values.Count; i++)
                        product *= values[i];
                    computed = product;
                    displayText = FormatCompactValue(product, anyFractionalInput);
                }
                catch (OverflowException)
                {
                    displayText = "Overflow";
                }
                break;
            }

            case LiveCalculatorFunction.Divide:
            {
                var divByZero = false;
                var quotient = values[0];
                for (var i = 1; i < values.Count; i++)
                {
                    if (values[i] == 0m)
                    {
                        divByZero = true;
                        break;
                    }
                    quotient /= values[i];
                }

                if (divByZero)
                {
                    displayText = "÷0";
                }
                else
                {
                    computed = quotient;
                    displayText = FormatCompactValue(quotient, anyFractionalInput || quotient != decimal.Truncate(quotient));
                }
                break;
            }

            case LiveCalculatorFunction.Average:
                computed = stats.Average;
                displayText = FormatCompactValue(stats.Average, anyFractionalInput || stats.Average != decimal.Truncate(stats.Average));
                break;

            case LiveCalculatorFunction.Min:
                computed = stats.Min;
                displayText = FormatCompactValue(stats.Min, anyFractionalInput);
                break;

            case LiveCalculatorFunction.Max:
                computed = stats.Max;
                displayText = FormatCompactValue(stats.Max, anyFractionalInput);
                break;

            case LiveCalculatorFunction.Count:
                computed = stats.Count;
                displayText = stats.Count.ToString("N0", IndianCulture);
                break;

            default:
                computed = stats.Sum;
                displayText = FormatCompactValue(stats.Sum, anyFractionalInput);
                break;
        }

        var tooltip =
            $"{GetFunctionName(function)} ({symbol}): {displayText}  ·  {stats.Count:N0} selected\n" +
            $"Sum: {FormatCompactValue(stats.Sum, anyFractionalInput)}  |  " +
            $"Avg: {FormatCompactValue(stats.Average, true)}  |  " +
            $"Min: {FormatCompactValue(stats.Min, anyFractionalInput)}  |  " +
            $"Max: {FormatCompactValue(stats.Max, anyFractionalInput)}\n" +
            "Click value to open full Calculator (Ctrl+Alt+C) · Click right symbol to change function";

        return new TopBarCalculatorEvaluation(
            true,
            displayText,
            symbol,
            tooltip,
            computed,
            GetArithmeticOperator(function));
    }

    private static string FormatCompactValue(decimal value, bool preferTwoDecimals)
    {
        var rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        var hasFraction = rounded != decimal.Truncate(rounded);
        return UniversalCalculatorWindow.FormatIndianNumber(rounded, preferTwoDecimals || hasFraction ? 2 : 0);
    }
}
