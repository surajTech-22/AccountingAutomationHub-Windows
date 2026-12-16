namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed class GstBreakupDisplayRow
{
    public string Label { get; init; } = string.Empty;
    public decimal Igst { get; init; }
    public decimal Cgst { get; init; }
    public decimal Sgst { get; init; }
    public decimal Cess { get; init; }
    public decimal Total { get; init; }
    public bool IsHighlighted { get; init; }
    public bool IsDifference { get; init; }

    public bool HasNonZeroDifference =>
        IsDifference &&
        (Math.Abs(Igst) > 0.005m ||
         Math.Abs(Cgst) > 0.005m ||
         Math.Abs(Sgst) > 0.005m ||
         Math.Abs(Cess) > 0.005m);
}
