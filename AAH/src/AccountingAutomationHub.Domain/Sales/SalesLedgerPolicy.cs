using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;

namespace AccountingAutomationHub.Domain.Sales;

public static class SalesLedgerPolicy
{
    public static bool IsAutomaticSalesLedger(string? ledgerName)
    {
        var value = (ledgerName ?? string.Empty).Trim();
        return value.Length == 0 ||
               value.Equals("Exempted Sales", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Sales", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Local Sales", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Interstate Sales", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("Sales @ ", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAutomaticOutputTaxLedger(string? ledgerName, string taxType)
    {
        var value = (ledgerName ?? string.Empty).Trim();
        if (value.Length == 0) return true;
        var prefix = $"Output {taxType}";
        return value.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith(prefix + " @ ", StringComparison.OrdinalIgnoreCase);
    }

    public static string DefaultSalesLedger(decimal rate) =>
        rate == 0m
            ? "Exempted Sales"
            : $"Sales @ {PurchaseTreatmentPolicy.FormatRate(rate)}%";

    public static void ApplyLedgerMappings(
        SalesImportRecord row,
        GstAccountLedgerMappingProfile? profile,
        bool forceReplaceCurrent = false)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (!row.Destination.Equals("Sales", StringComparison.OrdinalIgnoreCase) &&
            !row.Destination.Equals("Credit Note", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var hasInterstateGstin =
            row.CustomerGstin.Trim().Length >= 2 &&
            row.ClientGstin.Trim().Length >= 2 &&
            !row.CustomerGstin.Trim()[..2].Equals(row.ClientGstin.Trim()[..2], StringComparison.OrdinalIgnoreCase);
        var isInterstate = Math.Abs(row.Igst) > 0.005m ||
                           (Math.Abs(row.Cgst) <= 0.005m && Math.Abs(row.Sgst) <= 0.005m && hasInterstateGstin);

        var previousSalesLedger = (row.SalesLedger ?? string.Empty).Trim();
        if (forceReplaceCurrent || IsAutomaticSalesLedger(row.SalesLedger))
        {
            var mappedSales = profile?.ResolveSalesBusinessLedger(row.Rate, row.Igst, isInterstate)
                              ?? DefaultSalesLedger(row.Rate);
            row.SalesLedger = mappedSales;
            if (row.HasInventory &&
                (string.IsNullOrWhiteSpace(row.ItemSalesLedger) ||
                 row.ItemSalesLedger.Trim().Equals(previousSalesLedger, StringComparison.OrdinalIgnoreCase)))
            {
                row.ItemSalesLedger = mappedSales;
            }
        }

        if (Math.Abs(row.Igst) > 0.005m)
        {
            if (forceReplaceCurrent || IsAutomaticOutputTaxLedger(row.IgstLedger, "IGST"))
            {
                row.IgstLedger = profile?.ResolveSalesTaxLedger("IGST", row.Rate)
                                 ?? $"Output IGST @ {PurchaseTreatmentPolicy.FormatRate(row.Rate)}%";
            }
            if (Math.Abs(row.Cgst) <= 0.005m) row.CgstLedger = string.Empty;
            if (Math.Abs(row.Sgst) <= 0.005m) row.SgstLedger = string.Empty;
            return;
        }

        if (Math.Abs(row.Igst) <= 0.005m)
            row.IgstLedger = string.Empty;

        var halfRate = PurchaseTreatmentPolicy.FormatRate(row.Rate / 2m);
        if (Math.Abs(row.Cgst) > 0.005m)
        {
            if (forceReplaceCurrent || IsAutomaticOutputTaxLedger(row.CgstLedger, "CGST"))
                row.CgstLedger = profile?.ResolveSalesTaxLedger("CGST", row.Rate) ?? $"Output CGST @ {halfRate}%";
        }
        else
        {
            row.CgstLedger = string.Empty;
        }

        if (Math.Abs(row.Sgst) > 0.005m)
        {
            if (forceReplaceCurrent || IsAutomaticOutputTaxLedger(row.SgstLedger, "SGST"))
                row.SgstLedger = profile?.ResolveSalesTaxLedger("SGST", row.Rate) ?? $"Output SGST @ {halfRate}%";
        }
        else
        {
            row.SgstLedger = string.Empty;
        }
    }
}
