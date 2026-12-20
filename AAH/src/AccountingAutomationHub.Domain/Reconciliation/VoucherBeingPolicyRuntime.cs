namespace AccountingAutomationHub.Domain.Reconciliation;

/// <summary>
/// Thread-safe process-wide policy reflecting the user's Settings preference
/// for prefixing "Being " on newly created / unbound exported voucher narrations.
/// Default is false across all voucher types (original narration preserved verbatim).
/// </summary>
public static class VoucherBeingPolicyRuntime
{
    private static readonly Lock SyncRoot = new();
    private static VoucherBeingSettings _current = new();

    public static event EventHandler? Changed;

    public static VoucherBeingSettings Current
    {
        get { lock (SyncRoot) return Clone(_current); }
    }

    public static void Update(VoucherBeingSettings? settings)
    {
        lock (SyncRoot)
        {
            _current = settings is null ? new VoucherBeingSettings() : Clone(settings);
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static string ApplyForNewOrUnbound(string? narration, string? voucherType) =>
        Current.FormatNarration(narration, voucherType);

    private static VoucherBeingSettings Clone(VoucherBeingSettings src) => new()
    {
        Journal = src.Journal,
        Purchase = src.Purchase,
        Sales = src.Sales,
        DebitNote = src.DebitNote,
        CreditNote = src.CreditNote,
        Payment = src.Payment,
        Receipt = src.Receipt,
        Contra = src.Contra,
        CashEntry = src.CashEntry
    };
}
