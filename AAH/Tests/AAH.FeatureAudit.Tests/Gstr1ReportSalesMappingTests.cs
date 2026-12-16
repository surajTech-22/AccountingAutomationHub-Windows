using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Spreadsheets;

internal static class Gstr1ReportSalesMappingTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        const string registration = "29AAQCM7513B1ZC";
        var rows = new Dictionary<int, IReadOnlyDictionary<int, string>>
        {
            [1] = new Dictionary<int, string> { [1] = "Period", [2] = "April 2025 - April 2025" },
            [3] = new Dictionary<int, string> { [1] = "1. GSTIN", [2] = registration },
            [9] = Indexed(
                "GSTIN/UIN", "Party Name", "Transaction Type", "Invoice No.", "Invoice Date",
                "Invoice Value", "Rate", "Cess Rate", "Taxable value",
                "Integrated Tax Amount", "Central Tax Amount", "State/UT Tax Amount",
                "Cess Amount", "Place of Supply(Name of state)"),
            // The portal's April "Cess Amount" is an effective GST% formula.
            [11] = Indexed(
                "24", "Customer A", "Sale", "MTIPL-1", "23/04/2025",
                "1000", "18", "0", "847.46", "0", "76.27", "76.27", "18.000013", "Karnataka"),
            // One invoice represented by two same-rate tax lines: one voucher.
            [12] = Indexed(
                "24", "Customer B", "Sale", "MTIPL-2", "24/04/2025",
                "1000", "18", "0", "600", "0", "54", "54", "0", "Karnataka"),
            [13] = Indexed(
                "24", "Customer B", "Sale", "MTIPL-2", "24/04/2025",
                "1000", "18", "0", "247.46", "0", "22.27", "22.27", "0", "Karnataka"),
            // Verify that the generic UI's LOCAL setting does not rewrite an
            // interstate IGST invoice into local CGST/SGST.
            [14] = Indexed(
                "24", "Customer C", "Sale", "MTIPL-3", "25/04/2025",
                "1180", "18", "0", "1000", "180", "0", "0", "0", "23"),
            [15] = new Dictionary<int, string> { [1] = "Total", [4] = "24", [5] = "24", [6] = "3180" }
        };
        var workbook = new OpenXmlWorkbookData
        {
            FilePath = "fixture-GSTR1-Report.xlsx",
            Uses1904DateSystem = false,
            Worksheets = new Dictionary<string, OpenXmlWorksheetData>
            {
                ["GSTR1 Report"] = new OpenXmlWorksheetData
                {
                    Name = "GSTR1 Report", State = "visible", MaxRow = 15, Rows = rows
                },
                // Must NOT be imported as a second Sales document stream.
                ["b2cs"] = new OpenXmlWorksheetData
                {
                    Name = "b2cs", State = "visible", MaxRow = 3,
                    Rows = new Dictionary<int, IReadOnlyDictionary<int, string>>
                    {
                        [1] = Indexed("Month", "Rate", "Taxable Value", "Place of Supply"),
                        [2] = Indexed("Apr-25", "18", "1000", "Karnataka")
                    }
                }
            }
        };

        var service = new SalesManualImportService();
        var inspection = service.Inspect(workbook, workbook.FilePath);
        Check(inspection.HeaderDetected && inspection.IsComplete,
            "GSTR1 Report core Sales columns were not detected.");
        Check(inspection.SheetName.Equals("GSTR1 Report", StringComparison.OrdinalIgnoreCase) &&
              inspection.HeaderRow == 9,
            $"Expected 'GSTR1 Report' row 9, got '{inspection.SheetName}' row {inspection.HeaderRow}.");
        Check(inspection.NeedsManualMappingReview,
            "GSTR1 Report with unmapped GST tax and POS columns must require manual mapping review.");
        foreach (var expectedUnmapped in new[]
                 {
                     "Integrated Tax Amount",
                     "Central Tax Amount",
                     "State/UT Tax Amount",
                     "Place of Supply(Name of state)"
                 })
        {
            Check(!inspection.SuggestedMapping.TryGetValue(expectedUnmapped, out var mapped) ||
                  string.IsNullOrWhiteSpace(mapped),
                $"Column '{expectedUnmapped}' must NOT be auto-mapped before manual review.");
            Check(inspection.UnmappedImportantHeaders.Contains(expectedUnmapped, StringComparer.OrdinalIgnoreCase),
                $"Column '{expectedUnmapped}' must appear in UnmappedImportantHeaders.");
        }

        // Apply manual mapping as the user would in Header Mapping UI and import only 'GSTR1 Report'.
        var manualMapping = new Dictionary<string, string>(inspection.SuggestedMapping, StringComparer.OrdinalIgnoreCase)
        {
            ["Integrated Tax Amount"] = "Igst",
            ["Central Tax Amount"] = "Cgst",
            ["State/UT Tax Amount"] = "Sgst",
            ["Place of Supply(Name of state)"] = "PlaceOfSupply",
            ["Transaction Type"] = "DocumentType",
            ["Cess Amount"] = string.Empty
        };

        var result = service.Import(
            workbook,
            workbook.FilePath,
            1,
            registration,
            "Fixture Co",
            "2025-26",
            manualMapping,
            "AUTO",
            "SINGLE",
            "fixturehash",
            selectedSheetName: "GSTR1 Report",
            selectedHeaderRow: 9,
            selectedDataStartRow: 10);

        Check(result.Records.Count == 4,
            $"Expected 4 raw invoice lines from 'GSTR1 Report' only (excluding 'b2cs'), got {result.Records.Count}.");
        var first = result.Records.Single(record => record.DocumentNumber == "MTIPL-1");
        Check(first.Cess == 0m && first.TaxableValue == 847.46m &&
              first.Cgst == 76.27m && first.Sgst == 76.27m &&
              first.DocumentValue == 1000m,
            "Manual Cess exclusion and MTIPL-1 GST values must import accurately.");
        Check(first.CustomerGstin.Length == 0, "Portal's '24' placeholder must stay blank for CustomerGstin.");

        var secondLines = result.Records.Where(record => record.DocumentNumber == "MTIPL-2").ToArray();
        Check(secondLines.Length == 2 &&
              secondLines.Sum(record => record.TaxableValue) == 847.46m &&
              secondLines.Sum(record => record.Cgst) == 76.27m &&
              secondLines.Sum(record => record.Sgst) == 76.27m &&
              secondLines.Sum(record => record.DocumentValue) == 1000m &&
              Math.Abs(secondLines.Sum(record => record.RoundOff)) <= 0.01m,
            "Repeated-gross multi-line voucher MTIPL-2 must reconcile without doubling DocumentValue.");

        var interstate = result.Records.Single(record => record.DocumentNumber == "MTIPL-3");
        Check(interstate.Igst == 180m && interstate.Cgst == 0m && interstate.Sgst == 0m &&
              interstate.PlaceOfSupply == "23",
              "Inter-state IGST and Place of Supply must be preserved accurately.");

        // Verify direct Gstr1ReportWorksheetNormalizer GSTIN and FY guards still enforce branch/period locks.
        var refused = false;
        try
        {
            Gstr1ReportWorksheetNormalizer.TryNormalize(workbook, out _, "27AAQCM7513B1ZC", "2025-26");
        }
        catch (InvalidDataException) { refused = true; }
        Check(refused, "A GSTR1 Report from another GSTIN must still be rejected by Gstr1ReportWorksheetNormalizer.");

        refused = false;
        try
        {
            Gstr1ReportWorksheetNormalizer.TryNormalize(workbook, out _, registration, "2026-27");
        }
        catch (InvalidDataException) { refused = true; }
        Check(refused, "A GSTR1 Report from another FY must still be rejected by Gstr1ReportWorksheetNormalizer.");

        Console.WriteLine("PASS GSTR1 manual-mapping detection, single-sheet import, repeated-gross reconciliation, and normalizer GSTIN/FY guards.");
    }

    private static IReadOnlyDictionary<int, string> Indexed(params string[] values) =>
        values.Select((value, index) => (value, column: index + 1))
            .ToDictionary(item => item.column, item => item.value);
}
