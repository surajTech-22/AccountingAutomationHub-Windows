using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Spreadsheets;
using Microsoft.Data.Sqlite;

internal static class ExcelHeaderMappingRegressionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("ExcelHeaderMappingRegressionTests FAILED: " + message);
    }

    public static void Run()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "AAH-ExcelMappingReg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var addedGlobalAliasIds = new List<long>();
        try
        {
            VerifyOpenXmlReaderMissingRefsAndSafeMerges(tempRoot);
            VerifyFlexibleReaderCsvMultilineAndHtmlColspanRowspan(tempRoot);
            VerifyPurchaseUtilitiesCurrencyRateAndDates(tempRoot);
            VerifySalesUnrecognizedHeadersInspectAndManualImport(tempRoot);
            VerifySalesAutoGstTreatmentAndManualMappingPrecedence(tempRoot);
            VerifySalesBannerLayoutFyValidationTaxableAccumulationAndTotalSkip(tempRoot);
            VerifyPurchaseCrossVoucherGstinDuplicateHeadersFieldsAndTotalSkip(tempRoot, addedGlobalAliasIds);
            VerifyCatalogRequiredFieldsGlobalDeleteAndCrossFyClientProfileReuse(tempRoot, addedGlobalAliasIds);
            Console.WriteLine("PASS: ExcelHeaderMappingRegressionTests (readers, Sales AUTO/layout/precedence, Purchase GSTIN reset/fields/duplicates, global delete, cross-FY/client profile reuse).");
        }
        finally
        {
            foreach (var aliasId in addedGlobalAliasIds)
            {
                try { ImportHeaderMappingRuntime.DeleteGlobalMapping(aliasId); } catch { }
            }
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void VerifyOpenXmlReaderMissingRefsAndSafeMerges(string tempRoot)
    {
        // Minimal workbook omitting row/cell 'r' attributes, plus a horizontal header merge,
        // a small header-band vertical merge, and a tall data-band vertical merge.
        var sheetXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row>
                  <c t="inlineStr"><is><t>Merged Banner</t></is></c>
                  <c t="inlineStr"><is><t></t></is></c>
                  <c t="inlineStr"><is><t>100</t></is></c>
                </row>
                <row>
                  <c t="inlineStr"><is><t>Invoice Date</t></is></c>
                  <c t="inlineStr"><is><t>Party</t></is></c>
                  <c><v>100</v></c>
                </row>
                <row>
                  <c t="inlineStr"><is><t></t></is></c>
                  <c t="inlineStr"><is><t>Alpha</t></is></c>
                  <c><v></v></c>
                </row>
              </sheetData>
              <mergeCells count="3">
                <mergeCell ref="A1:B1"/>
                <mergeCell ref="A2:A3"/>
                <mergeCell ref="C1:C2"/>
              </mergeCells>
            </worksheet>
            """;
        var path = Path.Combine(tempRoot, "missing-refs-merges.xlsx");
        WriteMinimalXlsx(path, [("Sheet1", sheetXml)]);

        var workbook = new OpenXmlWorkbookReader().Read(path, CancellationToken.None);
        var sheet = workbook.Worksheets["Sheet1"];
        Check(sheet.Rows[1][1] == "Merged Banner" && sheet.Rows[1][2] == "Merged Banner",
            "Horizontal header merge A1:B1 did not propagate across B1.");
        Check(sheet.Rows[2][1] == "Invoice Date" && sheet.Rows[3][1] == "Invoice Date",
            "Header-band non-numeric vertical merge A2:A3 did not propagate.");
        Check(!sheet.Rows[2].ContainsKey(3) || sheet.Rows[2][3] != "",
            "Unexpected blank C2 state.");
        // Numeric vertical merge C1:C2 when C1 is "100" must not overwrite C2 if C2 had 100, and numeric C1 must not propagate over a blank numeric slot.
        var numericMergeXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1"><c r="A1" t="inlineStr"><is><t>Header</t></is></c><c r="B1"><v>500</v></c></row>
                <row r="2"><c r="A2" t="inlineStr"><is><t></t></is></c></row>
              </sheetData>
              <mergeCells count="1">
                <mergeCell ref="B1:B2"/>
              </mergeCells>
            </worksheet>
            """;
        var numPath = Path.Combine(tempRoot, "numeric-merge.xlsx");
        WriteMinimalXlsx(numPath, [("Sheet1", numericMergeXml)]);
        var numWb = new OpenXmlWorkbookReader().Read(numPath, CancellationToken.None);
        Check(!numWb.Worksheets["Sheet1"].Rows.TryGetValue(2, out var numRow2) || !numRow2.ContainsKey(2),
            "Numeric cell B1 was erroneously duplicated vertically across merged row B2.");
    }

    private static void VerifyFlexibleReaderCsvMultilineAndHtmlColspanRowspan(string tempRoot)
    {
        var csvPath = Path.Combine(tempRoot, "multiline.csv");
        var csv = "\"Supplier Name\",Invoice No,Date,Taxable\r\n" +
                  "\"Alpha\nTraders Pvt Ltd\",INV-01,01-Apr-2025,1000\r\n";
        File.WriteAllText(csvPath, csv, Encoding.UTF8);

        var csvWb = new FlexibleWorkbookReader().Read(csvPath, CancellationToken.None);
        var csvSheet = csvWb.Worksheets.Values.First();
        Check(csvSheet.Rows.Count == 2, $"Expected 2 logical CSV rows with quoted newline, got {csvSheet.Rows.Count}.");
        Check(csvSheet.Rows[2][1].Contains("Alpha", StringComparison.Ordinal) &&
              csvSheet.Rows[2][1].Contains("Traders Pvt Ltd", StringComparison.Ordinal),
            $"Multi-line quoted CSV cell was split: '{csvSheet.Rows[2].GetValueOrDefault(1)}'.");
        Check(csvSheet.Rows[2][2] == "INV-01" && csvSheet.Rows[2][4] == "1000",
            "CSV columns shifted after multi-line quoted cell.");

        var htmlPath = Path.Combine(tempRoot, "spans.html");
        var html = """
            <html><body><table>
              <tr><th colspan="2">Supplier Info</th><th rowspan="2">Invoice Value</th></tr>
              <tr><th>GSTIN</th><th>Name</th></tr>
              <tr><td>29AAAAA1111A1Z5</td><td>Beta Co</td><td>1180</td></tr>
            </table></body></html>
            """;
        File.WriteAllText(htmlPath, html, Encoding.UTF8);
        var htmlWb = new FlexibleWorkbookReader().Read(htmlPath, CancellationToken.None);
        var htmlSheet = htmlWb.Worksheets.Values.First();
        Check(htmlSheet.Rows[1][1] == "Supplier Info" && htmlSheet.Rows[1][2] == "Supplier Info" && htmlSheet.Rows[1][3] == "Invoice Value",
            "HTML colspan/rowspan row 1 placement drifted.");
        Check(htmlSheet.Rows[2][1] == "GSTIN" && htmlSheet.Rows[2][2] == "Name",
            "HTML colspan/rowspan row 2 headers drifted.");
        Check(htmlSheet.Rows[3][1] == "29AAAAA1111A1Z5" && htmlSheet.Rows[3][2] == "Beta Co" && htmlSheet.Rows[3][3] == "1180",
            "HTML data row columns shifted under colspan/rowspan.");
    }

    private static void VerifyPurchaseUtilitiesCurrencyRateAndDates(string tempRoot)
    {
        var csvPath = Path.Combine(tempRoot, "purchase-utils-formats.csv");
        var csv = "Invoice Date,Invoice No,Supplier Name,Taxable Value,IGST,Invoice Value,GST Rate\r\n" +
                  "01-Apr-2025,U-1,Alpha Supply,\"₹1,000.00\",\"400\",\"₹1,400.00\",\"\"\r\n" +
                  "05.04.2025,U-2,Beta Supply,\"INR 500.00\",\"90\",\"₹590.00\",\"\"\r\n" +
                  "06-Apr-2025,U-3,Gamma Supply,\"₹2,000.00\",\"800\",\"₹2,800.00\",\"40%\"\r\n";
        File.WriteAllText(csvPath, csv, Encoding.UTF8);

        var result = new PurchaseManualImportService().Import(
            csvPath,
            clientId: 1,
            clientGstin: "29ZZZZZ9999Z1Z5",
            companyName: "Test Co",
            financialYear: "2025-26",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Invoice Date"] = "InvoiceDate",
                ["Invoice No"] = "InvoiceNo",
                ["Supplier Name"] = "SupplierName",
                ["Taxable Value"] = "TaxableValue",
                ["IGST"] = "IGST",
                ["Invoice Value"] = "InvoiceValue",
                ["GST Rate"] = "Rate"
            });

        Check(result.Records.Count == 3, $"Expected 3 Purchase records, got {result.Records.Count}.");
        var r1 = result.Records[0];
        var r2 = result.Records[1];
        var r3 = result.Records[2];
        Check(r1.DocumentDate == new DateTime(2025, 4, 1) && r1.TaxableValue == 1000.00m && r1.DocumentValue == 1400.00m && r1.Rate == 40m,
            $"Currency/date/40%-rate parse failed on r1: date={r1.DocumentDate}, tax={r1.TaxableValue}, val={r1.DocumentValue}, rate={r1.Rate}.");
        Check(r2.DocumentDate == new DateTime(2025, 4, 5) && r2.TaxableValue == 500.00m && r2.DocumentValue == 590.00m && r2.Rate == 18m,
            $"INR prefix/dot-date parse failed on r2: date={r2.DocumentDate}, tax={r2.TaxableValue}, val={r2.DocumentValue}, rate={r2.Rate}.");
        Check(r3.Rate == 40m && r3.TaxableValue == 2000.00m && r3.Igst == 800.00m,
            $"Explicit 40% GST rate token parse failed on r3: rate={r3.Rate}, tax={r3.TaxableValue}, igst={r3.Igst}.");
    }

    private static void VerifySalesUnrecognizedHeadersInspectAndManualImport(string tempRoot)
    {
        var xlsx = Path.Combine(tempRoot, "sales-unknown-headers.xlsx");
        WriteRowsXlsx(xlsx, "Register",
        [
            ["Foo Alpha", "Foo Beta", "Foo Gamma", " ", "Foo Amount"],
            ["05-04-2025", "Alpha Customer", "29ABCDE1234F1Z5", "INV-900", "1000"]
        ]);

        var svc = new SalesManualImportService();
        var inspection = svc.Inspect(xlsx);
        Check(!inspection.HeaderDetected && !inspection.IsComplete,
            "Unrecognized headers should not crash Inspect and should report HeaderDetected=false, IsComplete=false.");
        Check(inspection.Headers.Contains("Column D"),
            $"Expected blank column D header to be exposed as 'Column D', got [{string.Join(", ", inspection.Headers)}].");
        Check(inspection.SampleValues.GetValueOrDefault("Column D") == "INV-900",
            "Sample value for blank header Column D did not capture 'INV-900'.");

        var manualMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Foo Alpha"] = "DocumentDate",
            ["Foo Beta"] = "CustomerName",
            ["Foo Gamma"] = "CustomerGstin",
            ["Column D"] = "DocumentNumber",
            ["Foo Amount"] = "TaxableValue"
        };
        var result = svc.Import(
            xlsx,
            clientId: 1,
            clientGstin: "29ZZZZZ9999Z1Z5",
            companyName: "Test Client",
            financialYear: "2025-26",
            manualMapping,
            gstTreatment: "AUTO",
            taxColumnMode: "SINGLE",
            selectedSheetName: inspection.SheetName,
            selectedHeaderRow: inspection.HeaderRow,
            selectedDataStartRow: inspection.DataStartRow);
        Check(result.Records.Count == 1 && result.Records[0].DocumentNumber == "INV-900" && result.Records[0].TaxableValue == 1000m,
            "Sales manual import from blank header Column D + custom headers failed.");
    }

    private static void VerifySalesAutoGstTreatmentAndManualMappingPrecedence(string tempRoot)
    {
        var xlsx = Path.Combine(tempRoot, "sales-auto-gst.xlsx");
        WriteRowsXlsx(xlsx, "Sales",
        [
            ["Voucher Date", "Voucher No", "Party Name", "Place of Supply", "Taxable", "IGST", "CGST", "SGST", "Rate"],
            ["10-04-2025", "INV-IGST", "Interstate Buyer", "27-Maharashtra", "1000", "180", "0", "0", "450"],
            ["11-04-2025", "INV-LOCAL", "Local Buyer", "29-Karnataka", "1000", "0", "90", "90", "325"]
        ]);

        var svc = new SalesManualImportService();
        // Explicitly map "Rate" -> "ItemRate" so ApplyContextAwareHeaderRules must not rewrite it to GST Rate.
        var mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Voucher Date"] = "DocumentDate",
            ["Voucher No"] = "DocumentNumber",
            ["Party Name"] = "CustomerName",
            ["Place of Supply"] = "PlaceOfSupply",
            ["Taxable"] = "TaxableValue",
            ["IGST"] = "Igst",
            ["CGST"] = "Cgst",
            ["SGST"] = "Sgst",
            ["Rate"] = "ItemRate"
        };
        var result = svc.Import(xlsx, 1, "29ZZZZZ9999Z1Z5", "Test Co", "2025-26", mapping, "AUTO", "SINGLE");
        Check(result.Records.Count == 2, $"Expected 2 Sales rows, got {result.Records.Count}.");

        var igstRow = result.Records.Single(r => r.DocumentNumber == "INV-IGST");
        var localRow = result.Records.Single(r => r.DocumentNumber == "INV-LOCAL");
        Check(igstRow.Igst == 180m && igstRow.Cgst == 0m && igstRow.Sgst == 0m,
            $"AUTO GST treatment corrupted interstate IGST row: IGST={igstRow.Igst}, CGST={igstRow.Cgst}, SGST={igstRow.Sgst}.");
        Check(localRow.Igst == 0m && localRow.Cgst == 90m && localRow.Sgst == 90m,
            $"AUTO GST treatment corrupted local CGST/SGST row: IGST={localRow.Igst}, CGST={localRow.Cgst}, SGST={localRow.Sgst}.");
        Check(igstRow.ItemRate == 450m && localRow.ItemRate == 325m,
            $"Manual mapping Rate->ItemRate was overwritten by context-aware rules: got {igstRow.ItemRate} / {localRow.ItemRate}.");
    }

    private static void VerifySalesBannerLayoutFyValidationTaxableAccumulationAndTotalSkip(string tempRoot)
    {
        var xlsx = Path.Combine(tempRoot, "sales-banner-layout.xlsx");
        WriteSheetsXlsx(xlsx,
        [
            ("Summary", new[] { new[] { "Summary Only", "Value" }, new[] { "Nothing", "0" } }),
            ("Register", new[]
            {
                new[] { "ABC TRADERS - SALES REPORT" },
                new[] { "Period: 01-04-2025 to 31-03-2026" },
                Array.Empty<string>(),
                new[] { "Bill Date", "Bill No", "Party", "Taxable Part 1", "Taxable Part 2", "IGST Amount" },
                new[] { "Opening balance note (skip row 5)" },
                new[] { "15-04-2025", "S-101", "Party One", "600", "400", "180" },
                new[] { "15-02-2024", "S-OLD", "Old FY Party", "500", "0", "90" },
                new[] { "Sub Total", "", "", "1100", "400", "270" }
            })
        ]);

        var svc = new SalesManualImportService();
        var mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Bill Date"] = "DocumentDate",
            ["Bill No"] = "DocumentNumber",
            ["Party"] = "CustomerName",
            ["Taxable Part 1"] = "TaxableValue",
            ["Taxable Part 2"] = "TaxableValue",
            ["IGST Amount"] = "Igst"
        };
        var inspected = svc.Inspect(xlsx, mapping, sheetName: "Register", headerRow: 4, dataStartRow: 6);
        Check(inspected.SheetName == "Register" && inspected.HeaderRow == 4 && inspected.DataStartRow == 6 && inspected.IsComplete,
            $"Forced layout inspection failed: Sheet={inspected.SheetName}, HeaderRow={inspected.HeaderRow}, DataStart={inspected.DataStartRow}, IsComplete={inspected.IsComplete}.");

        var result = svc.Import(
            xlsx,
            clientId: 1,
            clientGstin: "29ZZZZZ9999Z1Z5",
            companyName: "ABC TRADERS",
            financialYear: "2025-26",
            mapping,
            gstTreatment: "AUTO",
            taxColumnMode: "SINGLE",
            selectedSheetName: "Register",
            selectedHeaderRow: 4,
            selectedDataStartRow: 6);

        Check(result.Records.All(r => !r.DocumentNumber.Contains("Sub Total", StringComparison.OrdinalIgnoreCase) &&
                                      !r.CustomerName.Contains("Sub Total", StringComparison.OrdinalIgnoreCase)),
            "Sub Total summary row was not skipped.");
        var s101 = result.Records.SingleOrDefault(r => r.DocumentNumber == "S-101");
        Check(s101 is not null && s101.TaxableValue == 1000m,
            $"Multiple columns mapped to TaxableValue should accumulate to 1000, got {s101?.TaxableValue}.");
        Check(result.Issues.Any(i => i.Message.Contains("FY", StringComparison.OrdinalIgnoreCase) ||
                                     i.Message.Contains("2025-26", StringComparison.OrdinalIgnoreCase)),
            "Expected out-of-FY date warning for 15-02-2024 against FY 2025-26.");
    }

    private static void VerifyPurchaseCrossVoucherGstinDuplicateHeadersFieldsAndTotalSkip(
        string tempRoot,
        List<long> addedGlobalAliasIds)
    {
        var customInvAlias = "RegInv_" + Guid.NewGuid().ToString("N")[..8];
        var addRes = ImportHeaderMappingRuntime.AddGlobalMapping(ImportHeaderMappingCatalog.Purchase, "InvoiceNo", customInvAlias);
        if (addRes.Added)
        {
            var rec = ImportHeaderMappingRuntime.GetAllGlobalMappings()
                .FirstOrDefault(r => r.Module.Equals(ImportHeaderMappingCatalog.Purchase, StringComparison.OrdinalIgnoreCase) &&
                                     r.SourceHeader.Equals(customInvAlias, StringComparison.OrdinalIgnoreCase));
            if (rec is not null) addedGlobalAliasIds.Add(rec.Id);
        }

        // Row 1 = report title banner, Row 2 = forced headers with duplicate 'Taxable Value' + global alias + extra fields.
        var xlsx = Path.Combine(tempRoot, "purchase-complex.xlsx");
        WriteRowsXlsx(xlsx, "Purchases",
        [
            ["Purchase Register Report - Monthly"],
            [
                "Invoice Date", customInvAlias, "Vendor Name", "Vendor GSTIN",
                "Taxable Value", "Taxable Value", "IGST", "Round Off",
                "Purchase Ledger", "IGST Ledger", "Narration", "GST Date",
                "Orig Note No", "Orig Note Date", "Return Period", "Item Name"
            ],
            [
                "05-04-2025", "PINV-01", "Alpha Suppliers", "29AAAAA1111A1Z5",
                "1000", "200", "180", "-0.40",
                "Custom Material Purchase", "Custom Input IGST", "Office goods", "01-05-2025",
                "ORG-99", "01-04-2025", "042025", "Paper Reams"
            ],
            [
                "", "", "", "",
                "500", "0", "90", "0",
                "", "", "", "",
                "", "", "", "Toners"
            ],
            [
                "06-04-2025", "PINV-02", "Cash Unregistered", "",
                "300", "0", "0", "0",
                "Local Exempt", "", "Local buy", "",
                "", "", "", "Consumables"
            ],
            [
                "Sub Total", "", "", "",
                "2000", "200", "306", "-0.40",
                "", "", "", "",
                "", "", "", ""
            ]
        ]);

        var svc = new PurchaseManualImportService();
        var inspection = svc.Inspect(xlsx, savedMapping: null, sheetName: "Purchases", headerRow: 2, dataStartRow: 3);
        Check(inspection.Headers.Contains("Taxable Value") && inspection.Headers.Contains("Taxable Value [2]"),
            $"Expected duplicate headers disambiguated as [2], got [{string.Join(", ", inspection.Headers)}].");
        Check(inspection.SuggestedMapping.GetValueOrDefault(customInvAlias) == "InvoiceNo",
            $"Forced header row did not resolve global alias '{customInvAlias}' -> 'InvoiceNo'.");

        var mapping = new Dictionary<string, string>(inspection.SuggestedMapping, StringComparer.OrdinalIgnoreCase)
        {
            ["Orig Note No"] = "OriginalNoteNo",
            ["Orig Note Date"] = "OriginalNoteDate",
            ["Return Period"] = "ReturnPeriod",
            ["Round Off"] = "RoundOff",
            ["Purchase Ledger"] = "PurchaseLedger",
            ["IGST Ledger"] = "IgstLedger",
            ["Narration"] = "Narration",
            ["GST Date"] = "GstDate"
        };

        var result = svc.Import(
            xlsx,
            clientId: 1,
            clientGstin: "29ZZZZZ9999Z1Z5",
            companyName: "ABC TRADERS",
            financialYear: "2025-26",
            mapping,
            selectedSheetName: "Purchases",
            selectedHeaderRow: 2,
            selectedDataStartRow: 3);

        Check(result.Records.All(r => !r.DocumentNumber.Contains("Sub Total", StringComparison.OrdinalIgnoreCase) &&
                                      !r.SupplierName.Contains("Sub Total", StringComparison.OrdinalIgnoreCase)),
            "Purchase Sub Total row was not skipped.");
        Check(result.Records.Count == 3,
            $"Expected 3 imported Purchase item/invoice rows (2 under PINV-01 + 1 under PINV-02), got {result.Records.Count}.");

        var inv1Item1 = result.Records[0];
        var inv1Cont = result.Records[1];
        var inv2 = result.Records[2];

        Check(inv1Cont.SupplierGstin == "29AAAAA1111A1Z5",
            $"Continuation row under PINV-01 should inherit GSTIN, got '{inv1Cont.SupplierGstin}'.");
        Check(string.IsNullOrEmpty(inv2.SupplierGstin),
            $"Cross-voucher GSTIN bled into unregistered PINV-02: got '{inv2.SupplierGstin}'.");
        Check(inv1Item1.RoundOff == -0.40m &&
              inv1Item1.PurchaseLedger == "Custom Material Purchase" &&
              inv1Item1.IgstLedger == "Custom Input IGST" &&
              inv1Item1.Narration == "Office goods" &&
              inv1Item1.GstDate == new DateTime(2025, 5, 1) &&
              inv1Item1.OriginalDocumentNumber == "ORG-99" &&
              inv1Item1.OriginalDocumentDate == new DateTime(2025, 4, 1) &&
              inv1Item1.TwoBReturnPeriod == "042025",
            $"Newly wired Purchase fields failed: RoundOff={inv1Item1.RoundOff}, Ledger='{inv1Item1.PurchaseLedger}', Orig='{inv1Item1.OriginalDocumentNumber}', Period='{inv1Item1.TwoBReturnPeriod}'.");
    }

    private static void VerifyCatalogRequiredFieldsGlobalDeleteAndCrossFyClientProfileReuse(
        string tempRoot,
        List<long> addedGlobalAliasIds)
    {
        var missingWithInvoiceValue = ImportHeaderMappingCatalog.GetMissingRequiredDescriptions(
            ImportHeaderMappingCatalog.Purchase,
            ["InvoiceNo", "SupplierName", "InvoiceValue"]);
        Check(missingWithInvoiceValue.Count == 1,
            $"Expected only Document Date missing when InvoiceNo/SupplierName/InvoiceValue present, got [{string.Join(", ", missingWithInvoiceValue)}].");

        var missingWithAll = ImportHeaderMappingCatalog.GetMissingRequiredDescriptions(
            ImportHeaderMappingCatalog.Purchase,
            ["NoteDate", "NoteNo", "GSTIN", "NoteValue"]);
        Check(missingWithAll.Count == 0,
            $"Expected Debit Note required combination to pass, got [{string.Join(", ", missingWithAll)}].");

        // Global alias Add -> GetAll -> Delete lifecycle
        var aliasText = "DeleteMeHdr_" + Guid.NewGuid().ToString("N")[..8];
        var added = ImportHeaderMappingRuntime.AddGlobalMapping(ImportHeaderMappingCatalog.Sales, "CustomerName", aliasText);
        Check(added.Added, $"Failed to add global mapping '{aliasText}': {added.Message}");
        var created = ImportHeaderMappingRuntime.GetAllGlobalMappings()
            .FirstOrDefault(r => r.Module.Equals(ImportHeaderMappingCatalog.Sales, StringComparison.OrdinalIgnoreCase) &&
                                 r.SourceHeader.Equals(aliasText, StringComparison.OrdinalIgnoreCase));
        Check(created is not null, "Newly added global mapping missing from GetAllGlobalMappings().");
        addedGlobalAliasIds.Add(created!.Id);
        Check(ImportHeaderMappingRuntime.Resolve(ImportHeaderMappingCatalog.Sales, aliasText) == "CustomerName",
            "Global mapping did not resolve after AddGlobalMapping.");
        Check(ImportHeaderMappingRuntime.DeleteGlobalMapping(created.Id),
            "DeleteGlobalMapping returned false.");
        addedGlobalAliasIds.Remove(created.Id);
        Check(ImportHeaderMappingRuntime.GetAllGlobalMappings().All(r => r.Id != created.Id),
            "Deleted global mapping still present in GetAllGlobalMappings().");
        Check(string.IsNullOrEmpty(ImportHeaderMappingRuntime.Resolve(ImportHeaderMappingCatalog.Sales, aliasText)),
            "Deleted global mapping still resolved after removal.");

        // Cross-FY & Cross-Client profile reuse priority order
        var dbRoot = Path.Combine(tempRoot, "ProfileDbRoot");
        Directory.CreateDirectory(dbRoot);
        ApplicationDataPaths.ConfigureRootOverride(dbRoot);
        SqliteConnection.ClearAllPools();

        var clientsRepo = new SqliteClientRepository();
        clientsRepo.Initialize();
        var clientA = clientsRepo.Save(new ClientProfile
        {
            ClientCode = "C-A",
            ClientName = "Client A",
            Gstin = "29AAAAA1111A1Z5",
            Pan = "AAAAA1111A",
            FinancialYear = "2025-26"
        });
        var clientB = clientsRepo.Save(new ClientProfile
        {
            ClientCode = "C-B",
            ClientName = "Client B",
            Gstin = "27BBBBB2222B1Z5",
            Pan = "BBBBB2222B",
            FinancialYear = "2025-26"
        });

        var salesRepo = new SqliteSalesMappingRepository();
        salesRepo.Initialize();
        salesRepo.SaveProfile(clientB.Id, "2025-26", new SalesMappingProfile
        {
            HeaderSignature = "SIG-OTHER-CLIENT",
            SheetName = "Sheet1",
            HeaderRow = 1,
            DataStartRow = 2,
            GstTreatment = "AUTO",
            Mapping = new Dictionary<string, string> { ["A"] = "DocumentDate" }
        });
        salesRepo.SaveProfile(clientA.Id, "2024-25", new SalesMappingProfile
        {
            HeaderSignature = "SIG-SAME-CLIENT-OLD-FY",
            SheetName = "Sheet1",
            HeaderRow = 2,
            DataStartRow = 3,
            GstTreatment = "AUTO",
            Mapping = new Dictionary<string, string> { ["A"] = "DocumentDate" }
        });
        salesRepo.SaveProfile(clientA.Id, "2025-26", new SalesMappingProfile
        {
            HeaderSignature = "SIG-CURRENT",
            SheetName = "Sheet1",
            HeaderRow = 3,
            DataStartRow = 4,
            GstTreatment = "AUTO",
            Mapping = new Dictionary<string, string> { ["A"] = "DocumentDate" }
        });

        var reusableSales = salesRepo.GetReusableProfiles(clientA.Id, "2025-26");
        Check(reusableSales.Count == 3 &&
              reusableSales[0].HeaderSignature == "SIG-CURRENT" &&
              reusableSales[1].HeaderSignature == "SIG-SAME-CLIENT-OLD-FY" &&
              reusableSales[2].HeaderSignature == "SIG-OTHER-CLIENT",
            $"Sales GetReusableProfiles order wrong: [{string.Join(", ", reusableSales.Select(p => p.HeaderSignature))}].");

        var purchaseRepo = new SqlitePurchaseMappingRepository();
        purchaseRepo.Initialize();
        purchaseRepo.Save(clientB.Id, "2025-26", new PurchaseMappingProfile
        {
            HeaderSignature = "PSIG-OTHER-CLIENT",
            SheetName = "P",
            HeaderRow = 1,
            DataStartRow = 2,
            Mapping = new Dictionary<string, string> { ["A"] = "InvoiceDate" }
        });
        purchaseRepo.Save(clientA.Id, "2024-25", new PurchaseMappingProfile
        {
            HeaderSignature = "PSIG-OLD-FY",
            SheetName = "P",
            HeaderRow = 2,
            DataStartRow = 3,
            Mapping = new Dictionary<string, string> { ["A"] = "InvoiceDate" }
        });
        purchaseRepo.Save(clientA.Id, "2025-26", new PurchaseMappingProfile
        {
            HeaderSignature = "PSIG-CURRENT",
            SheetName = "P",
            HeaderRow = 3,
            DataStartRow = 4,
            Mapping = new Dictionary<string, string> { ["A"] = "InvoiceDate" }
        });

        var reusablePurchase = purchaseRepo.GetReusableProfiles(clientA.Id, "2025-26");
        Check(reusablePurchase.Count == 3 &&
              reusablePurchase[0].HeaderSignature == "PSIG-CURRENT" &&
              reusablePurchase[1].HeaderSignature == "PSIG-OLD-FY" &&
              reusablePurchase[2].HeaderSignature == "PSIG-OTHER-CLIENT",
            $"Purchase GetReusableProfiles order wrong: [{string.Join(", ", reusablePurchase.Select(p => p.HeaderSignature))}].");
    }

    private static void WriteRowsXlsx(string path, string sheetName, string[][] rows) =>
        WriteSheetsXlsx(path, [(sheetName, rows)]);

    private static void WriteSheetsXlsx(string path, (string SheetName, string[][] Rows)[] sheets)
    {
        var converted = new (string SheetName, string WorksheetXml)[sheets.Length];
        XNamespace ss = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        for (var s = 0; s < sheets.Length; s++)
        {
            var sheetData = new XElement(ss + "sheetData");
            for (var r = 0; r < sheets[s].Rows.Length; r++)
            {
                var rowElem = new XElement(ss + "row", new XAttribute("r", r + 1));
                var cols = sheets[s].Rows[r];
                for (var c = 0; c < cols.Length; c++)
                {
                    var cellRef = ImportHeaderMappingCatalog.GetExcelColumnLabel(c + 1) + (r + 1);
                    rowElem.Add(new XElement(
                        ss + "c",
                        new XAttribute("r", cellRef),
                        new XAttribute("t", "inlineStr"),
                        new XElement(ss + "is", new XElement(ss + "t", cols[c] ?? string.Empty))));
                }
                sheetData.Add(rowElem);
            }
            var doc = new XDocument(new XElement(ss + "worksheet", sheetData));
            converted[s] = (sheets[s].SheetName, doc.ToString(SaveOptions.DisableFormatting));
        }
        WriteMinimalXlsx(path, converted);
    }

    private static void WriteMinimalXlsx(string path, (string SheetName, string WorksheetXml)[] sheets)
    {
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteZipEntry(zip, "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "</Types>");

        WriteZipEntry(zip, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
            "</Relationships>");

        var sheetElements = new StringBuilder();
        var relElements = new StringBuilder();
        for (var i = 0; i < sheets.Length; i++)
        {
            var id = i + 1;
            var fileName = $"worksheets/sheet{id}.xml";
            sheetElements.Append($"<sheet name=\"{System.Security.SecurityElement.Escape(sheets[i].SheetName)}\" sheetId=\"{id}\" r:id=\"rId{id}\"/>");
            relElements.Append($"<Relationship Id=\"rId{id}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"{fileName}\"/>");
            WriteZipEntry(zip, "xl/" + fileName, sheets[i].WorksheetXml);
        }

        WriteZipEntry(zip, "xl/workbook.xml",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
            "<sheets>" + sheetElements + "</sheets></workbook>");

        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            relElements + "</Relationships>");
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
