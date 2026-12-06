using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Xml;
using AccountingAutomationHub.Infrastructure.Clients;

namespace AccountingAutomationHub.Desktop.Services;

public sealed record ConsolidatedExportWorkbookData(
    string ClientName,
    string FinancialYear,
    string PrimaryGstin,
    string Pan,
    string ScopeLabel,
    DateTime GeneratedLocalTime,
    IReadOnlyList<(string Metric, string Value, string Detail)> SummaryRows,
    IReadOnlyList<ConsolidatedBranchDetailRow> BranchDetails,
    IReadOnlyList<ConsolidatedMonthlyReportRow> MonthlyRows,
    IReadOnlyList<ConsolidatedGstBranchReportRow> GstBranchRows,
    IReadOnlyList<ConsolidatedGstSlabReportRow> GstSlabRows,
    IReadOnlyList<ConsolidatedTreasuryReportRow> TreasuryRows,
    IReadOnlyList<ConsolidatedPartyReportRow> TopParties,
    IReadOnlyList<ConsolidatedExceptionReportRow> Exceptions,
    string HistoricalParentSummary);

/// <summary>
/// Exports complete multi-sheet Consolidated Excel workbooks as well as
/// tab-scoped CSV and PDF reports using verified branch readback data.
/// </summary>
public static class ConsolidatedReportExportService
{
    public static void ExportCompleteWorkbookXlsx(string path, ConsolidatedExportWorkbookData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sheets = new List<ReportSheet>(8)
        {
            BuildSummarySheet(data),
            BuildBranchComparisonSheet(data.BranchDetails),
            BuildMonthlyTrendsSheet(data.MonthlyRows),
            BuildGstComplianceSheet(data.GstBranchRows),
            BuildGstSlabsSheet(data.GstSlabRows),
            BuildTreasurySheet(data.TreasuryRows),
            BuildTopPartiesSheet(data.TopParties),
            BuildExceptionsSheet(data.Exceptions)
        };

        ConsolidatedXlsxWriter.Write(path, sheets);
    }

    public static void ExportActiveTabCsv(
        string path,
        IEnumerable<object> rows,
        IReadOnlyList<AccountingReportExportService.Column> columns) =>
        AccountingReportExportService.ExportCsv(path, rows, columns);

    public static void ExportActiveTabPdf(
        string path,
        string title,
        IEnumerable<object> rows,
        IReadOnlyList<AccountingReportExportService.Column> columns) =>
        AccountingReportExportService.ExportPdf(path, title, rows, columns);

    private static ReportSheet BuildSummarySheet(ConsolidatedExportWorkbookData data)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[] { "Metric", "Value", "Notes / Breakdown" },
            new[] { "Client Name", data.ClientName, $"PAN: {data.Pan} | Primary GSTIN: {data.PrimaryGstin}" },
            new[] { "Financial Year", data.FinancialYear, $"Filter Scope: {data.ScopeLabel}" },
            new[] { "Generated At", data.GeneratedLocalTime.ToString("dd-MMM-yyyy HH:mm", CultureInfo.InvariantCulture), "Verified source-owned branch readback only" }
        };

        foreach (var item in data.SummaryRows)
            rows.Add([item.Metric, item.Value, item.Detail]);

        rows.Add(["Historical Parent Buckets", "Isolated", data.HistoricalParentSummary]);
        return new ReportSheet("Executive Summary", rows);
    }

    private static ReportSheet BuildBranchComparisonSheet(IReadOnlyList<ConsolidatedBranchDetailRow> branchRows)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[]
            {
                "Branch", "GSTIN", "State",
                "Sales Txns", "Credit Notes", "Sales Taxable", "Sales GST", "Sales Total Value",
                "Purchase Txns", "Debit Notes", "Purchase Taxable", "Purchase GST", "Purchase Total Value",
                "Gross Margin", "Net GST Position",
                "Bank Txns", "Bank Net Flow", "Pending Bank Map",
                "Cash Txns", "Cash Net Flow",
                "Journals", "Journal Dr Total", "RCM Count", "2A/2B Mismatches",
                "GSTR-3B Filed", "Open Actions", "Readiness %", "Health"
            }
        };

        foreach (var b in branchRows)
        {
            rows.Add(
            [
                b.Name, b.Gstin, b.State,
                IntStr(b.SalesCount), IntStr(b.SalesCreditNoteCount), DecStr(b.SalesTaxable), DecStr(b.SalesTotalGst), DecStr(b.SalesValue),
                IntStr(b.PurchaseCount), IntStr(b.PurchaseDebitNoteCount), DecStr(b.PurchaseTaxable), DecStr(b.PurchaseTotalGst), DecStr(b.PurchaseValue),
                DecStr(b.EstimatedGrossMargin), DecStr(b.NetGstLiability),
                IntStr(b.BankTxnCount), DecStr(b.BankNetFlow), IntStr(b.BankPendingMappingCount),
                IntStr(b.CashCount), DecStr(b.CashNetFlow),
                IntStr(b.JournalCount), DecStr(b.JournalTotalDr), IntStr(b.PurchaseRcmCount), IntStr(b.PurchaseMismatchCount),
                IntStr(b.Gstr3bFiledPeriods), IntStr(b.OpenActionCount), $"{b.ReadinessPercent}%", b.HealthLabel
            ]);
        }

        return new ReportSheet("Branch Comparison", rows);
    }

    private static ReportSheet BuildMonthlyTrendsSheet(IReadOnlyList<ConsolidatedMonthlyReportRow> monthlyRows)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[]
            {
                "Period", "Month", "Sales Txns", "Sales Taxable", "Sales GST", "Sales Value",
                "Purchase Txns", "Purchase Taxable", "Purchase GST", "Purchase Value",
                "Estimated Margin", "Net GST", "Bank Receipts", "Bank Payments", "Bank Net Flow",
                "Cash Inflow", "Cash Outflow", "Journals"
            }
        };

        foreach (var m in monthlyRows)
        {
            rows.Add(
            [
                m.PeriodKey, m.MonthLabel, IntStr(m.SalesCount), DecStr(m.SalesTaxable), DecStr(m.SalesGst), DecStr(m.SalesValue),
                IntStr(m.PurchaseCount), DecStr(m.PurchaseTaxable), DecStr(m.PurchaseGst), DecStr(m.PurchaseValue),
                DecStr(m.NetMargin), DecStr(m.NetGst), DecStr(m.BankReceipts), DecStr(m.BankPayments), DecStr(m.BankNetFlow),
                DecStr(m.CashInflow), DecStr(m.CashOutflow), IntStr(m.JournalCount)
            ]);
        }

        return new ReportSheet("Monthly Trends", rows);
    }

    private static ReportSheet BuildGstComplianceSheet(IReadOnlyList<ConsolidatedGstBranchReportRow> gstRows)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[]
            {
                "Branch", "GSTIN", "State",
                "Books Sales Taxable", "Output IGST", "Output CGST", "Output SGST", "Total Output GST",
                "Books Purchase Taxable", "Input IGST", "Input CGST", "Input SGST", "Total Input ITC",
                "Net GST Position", "GSTR-3B Filed", "GSTR-3B Outward Taxable", "GSTR-3B Outward GST",
                "GSTR-3B Net ITC", "Output Variance", "ITC Variance", "Recon Status"
            }
        };

        foreach (var g in gstRows)
        {
            rows.Add(
            [
                g.BranchName, g.Gstin, g.State,
                DecStr(g.BooksSalesTaxable), DecStr(g.BooksOutputIgst), DecStr(g.BooksOutputCgst), DecStr(g.BooksOutputSgst), DecStr(g.BooksOutputTotal),
                DecStr(g.BooksPurchaseTaxable), DecStr(g.BooksInputIgst), DecStr(g.BooksInputCgst), DecStr(g.BooksInputSgst), DecStr(g.BooksInputTotal),
                DecStr(g.NetGstPosition), IntStr(g.Gstr3bFiledCount), DecStr(g.Gstr3bOutwardTaxable), DecStr(g.Gstr3bOutwardGst),
                DecStr(g.Gstr3bNetItc), DecStr(g.OutputVariance), DecStr(g.ItcVariance), g.ReconStatus
            ]);
        }

        return new ReportSheet("GST & GSTR-3B", rows);
    }

    private static ReportSheet BuildGstSlabsSheet(IReadOnlyList<ConsolidatedGstSlabReportRow> slabRows)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[]
            {
                "GST Slab", "Sales Count", "Sales Taxable", "Sales GST",
                "Purchase Count", "Purchase Taxable", "Purchase GST",
                "Net Taxable", "Net GST"
            }
        };

        foreach (var s in slabRows)
        {
            rows.Add(
            [
                s.RateLabel, IntStr(s.SalesCount), DecStr(s.SalesTaxable), DecStr(s.SalesGst),
                IntStr(s.PurchaseCount), DecStr(s.PurchaseTaxable), DecStr(s.PurchaseGst),
                DecStr(s.NetTaxable), DecStr(s.NetGst)
            ]);
        }

        return new ReportSheet("GST Rate Slabs", rows);
    }

    private static ReportSheet BuildTreasurySheet(IReadOnlyList<ConsolidatedTreasuryReportRow> treasuryRows)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[]
            {
                "Branch", "GSTIN", "Bank Accounts", "Bank Txns",
                "Bank Inflow (Credit)", "Bank Outflow (Debit)", "Bank Net Flow",
                "Bank Mapped %", "Pending Bank Maps",
                "Cash Entries", "Cash Inflow (Dr)", "Cash Outflow (Cr)", "Cash Net Flow", "Pending Cash"
            }
        };

        foreach (var t in treasuryRows)
        {
            rows.Add(
            [
                t.BranchName, t.Gstin, IntStr(t.BankAccountCount), IntStr(t.BankTxnCount),
                DecStr(t.BankTotalCredit), DecStr(t.BankTotalDebit), DecStr(t.BankNetFlow),
                $"{t.BankMappedPercent}%", IntStr(t.BankPendingMappingCount),
                IntStr(t.CashCount), DecStr(t.CashTotalDebit), DecStr(t.CashTotalCredit), DecStr(t.CashNetFlow), IntStr(t.CashPendingCount)
            ]);
        }

        return new ReportSheet("Banking & Cash", rows);
    }

    private static ReportSheet BuildTopPartiesSheet(IReadOnlyList<ConsolidatedPartyReportRow> partyRows)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[] { "Type", "Party Name", "GSTIN", "Branches", "Branch Count", "Invoices", "Taxable Value", "Total GST", "Total Value" }
        };

        foreach (var p in partyRows)
        {
            rows.Add(
            [
                p.Category, p.PartyName, p.PartyGstin, p.BranchSpread,
                IntStr(p.BranchCount), IntStr(p.InvoiceCount),
                DecStr(p.TaxableValue), DecStr(p.TotalGst), DecStr(p.TotalValue)
            ]);
        }

        return new ReportSheet("Top Parties", rows);
    }

    private static ReportSheet BuildExceptionsSheet(IReadOnlyList<ConsolidatedExceptionReportRow> exceptions)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[] { "Branch", "GSTIN", "Module", "Severity", "Issue", "Details", "Status" }
        };

        foreach (var e in exceptions)
            rows.Add([e.BranchName, e.Gstin, e.Module, e.Severity, e.Title, e.Detail, e.Status]);

        return new ReportSheet("Exceptions & Actions", rows);
    }

    private static string IntStr(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string DecStr(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private sealed record ReportSheet(string Name, IReadOnlyList<IReadOnlyList<string>> Rows);

    private static class ConsolidatedXlsxWriter
    {
        public static void Write(string path, IReadOnlyList<ReportSheet> sheets)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            if (File.Exists(path)) File.Delete(path);
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            WriteEntry(archive, "[Content_Types].xml", ContentTypes(sheets.Count));
            WriteEntry(archive, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            WriteEntry(archive, "xl/workbook.xml", Workbook(sheets));
            WriteEntry(archive, "xl/_rels/workbook.xml.rels", WorkbookRelationships(sheets.Count));
            WriteEntry(archive, "xl/styles.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts><fills count=\"1\"><fill><patternFill patternType=\"none\"/></fill></fills><borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf/></cellStyleXfs><cellXfs count=\"2\"><xf xfId=\"0\"/><xf xfId=\"0\" fontId=\"1\" applyFont=\"1\"/></cellXfs></styleSheet>");
            for (var i = 0; i < sheets.Count; i++)
                WriteEntry(archive, $"xl/worksheets/sheet{i + 1}.xml", Worksheet(sheets[i]));
        }

        private static string ContentTypes(int count)
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
            for (var i = 1; i <= count; i++)
                sb.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            return sb.Append("</Types>").ToString();
        }

        private static string Workbook(IReadOnlyList<ReportSheet> sheets)
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
            for (var i = 0; i < sheets.Count; i++)
                sb.Append($"<sheet name=\"{Xml(sheets[i].Name)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
            return sb.Append("</sheets></workbook>").ToString();
        }

        private static string WorkbookRelationships(int count)
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            for (var i = 1; i <= count; i++)
                sb.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
            sb.Append($"<Relationship Id=\"rId{count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
            return sb.Append("</Relationships>").ToString();
        }

        private static string Worksheet(ReportSheet sheet)
        {
            var rows = sheet.Rows;
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            for (var r = 0; r < rows.Count; r++)
            {
                sb.Append($"<row r=\"{r + 1}\">");
                for (var c = 0; c < rows[r].Count; c++)
                {
                    var cellRef = ColumnName(c + 1) + (r + 1).ToString(CultureInfo.InvariantCulture);
                    var style = r == 0 ? " s=\"1\"" : string.Empty;
                    sb.Append($"<c r=\"{cellRef}\" t=\"inlineStr\"{style}><is><t xml:space=\"preserve\">{Xml(rows[r][c])}</t></is></c>");
                }
                sb.Append("</row>");
            }
            return sb.Append("</sheetData></worksheet>").ToString();
        }

        private static string ColumnName(int column)
        {
            var name = string.Empty;
            while (column > 0)
            {
                column--;
                name = (char)('A' + column % 26) + name;
                column /= 26;
            }
            return name;
        }

        private static string Xml(string? value)
        {
            var text = value ?? string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text) sb.Append(XmlConvert.IsXmlChar(ch) ? ch : ' ');
            return SecurityElement.Escape(sb.ToString()) ?? string.Empty;
        }

        private static void WriteEntry(ZipArchive archive, string name, string content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }
}
