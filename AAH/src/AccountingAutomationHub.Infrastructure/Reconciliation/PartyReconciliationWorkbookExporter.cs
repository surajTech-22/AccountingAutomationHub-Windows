using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Domain.Reconciliation;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

/// <summary>
/// Exports a multi-sheet OpenXML (.xlsx) 3-Way Party Ledger Verification Workbook
/// with styled headers and green/amber/red row highlighting using zero external dependencies.
/// </summary>
public sealed class PartyReconciliationWorkbookExporter : IPartyReconciliationWorkbookExporter
{
    private static readonly CultureInfo InCulture = CultureInfo.GetCultureInfo("en-IN");

    public void ExportWorkbook(string destinationPath, LedgerVerificationResult result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(result);

        var fullPath = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tempDir = !string.IsNullOrWhiteSpace(dir) ? dir : Path.GetTempPath();
        var tempPath = Path.Combine(tempDir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        var sheets = new (string Name, string Xml)[]
        {
            ("Bridge Summary", BuildBridgeSheet(result)),
            ("Line-Wise Green Match", BuildLineWiseSheet(result)),
            ("Daily Running Balance", BuildDailySheet(result)),
            ("Monthly Closing", BuildMonthlySheet(result)),
            ("Period Clusters", BuildClustersSheet(result))
        };

        try
        {
            using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                WriteContentTypes(archive, sheets.Length);
                WriteEntry(archive, "_rels/.rels", """
                    <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                    </Relationships>
                    """);
                WriteWorkbookXml(archive, sheets.Select(s => s.Name).ToArray());
                WriteWorkbookRels(archive, sheets.Length);
                WriteStyles(archive);

                for (var i = 0; i < sheets.Length; i++)
                    WriteEntry(archive, $"xl/worksheets/sheet{i + 1}.xml", sheets[i].Xml);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    // Styles: 0=Normal, 1=Bold Header (#E2E8F0), 2=Amount, 3=Green Match (#DCFCE7), 4=Amber Alert (#FEF3C7), 5=Red Action (#FEE2E2), 6=Green Amount
    private static string BuildBridgeSheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        var stmt = r.Statement;
        var buckets = r.BridgeBuckets ?? [];
        var obVariance = Math.Round(r.AahOpeningBalance - r.StatementOpeningBalance, 2, MidpointRounding.AwayFromZero);
        var isReconciled = Math.Abs(r.UnexplainedDifference) < 0.05m;
        var proofStyle = isReconciled ? 3 : 5;

        AddRow(sb, row++, 1, [$"3-Way Party Ledger Verification Bridge — {r.PartyLedgerName} ({r.FinancialYear})"]);
        AddRow(sb, row++, 0, ["Source Statement:", stmt?.FileName ?? string.Empty, "Security Deposit (Stmt):", stmt?.SecurityDepositText ?? string.Empty]);
        AddRow(sb, row++, 0, ["AAH Opening Balance:", LedgerBalanceTextFormatter.FormatSigned(r.AahOpeningBalance), "Tally Opening Balance:", LedgerBalanceTextFormatter.FormatSigned(r.TallyOpeningBalance)]);
        AddRow(sb, row++, 0, ["Statement Opening Balance:", LedgerBalanceTextFormatter.FormatSigned(r.StatementOpeningBalance), "SD Asset (Books):", LedgerBalanceTextFormatter.FormatSigned(r.SecurityDepositBooksBalance)]);
        if (Math.Abs(obVariance) > 0.005m)
        {
            AddRow(sb, row++, 4, [
                "Opening Balance Variance (AAH - Stmt):",
                LedgerBalanceTextFormatter.FormatSigned(obVariance),
                "Note:",
                "Opening balance differs between AAH Books and Party Statement; variance is reflected honestly in Unexplained Difference."
            ]);
        }
        row++;
        AddRow(sb, row++, 1, ["Step / Bucket", "Category", "Entries", "Signed Effect (Rs.)", "Suggested Ledger", "Status"]);
        AddRow(sb, row++, 0, ["AAH Books Closing Balance", "Books", "", FormatInAmount(r.AahClosingBalance), r.PartyLedgerName ?? string.Empty, "Baseline"]);
        AddRow(sb, row++, 0, ["Live Tally XML Closing Balance", "Tally Reference", "", FormatInAmount(r.TallyClosingBalance), r.LinkedTallyCompany ?? string.Empty, $"Diff vs AAH: {FormatInAmount(Math.Abs(r.TallyClosingBalance - r.AahClosingBalance))}"]);

        foreach (var b in buckets)
        {
            var st = b.IsResolved ? 3 : 4;
            AddRow(sb, row++, st, [
                b.Title ?? string.Empty,
                b.Bucket.ToString(),
                b.EntryCount.ToString(InCulture),
                FormatInAmount(b.SignedAdjustmentDelta),
                b.SuggestedContraLedger ?? string.Empty,
                b.IsResolved ? "Posted / Cleared" : "Open Action"
            ]);
        }

        AddRow(sb, row++, proofStyle, [
            "Explained Reconciled Balance",
            "Proof",
            "",
            FormatInAmount(r.AahClosingBalance + r.ExplainedBridgeTotal),
            "Target = Statement Closing",
            $"Unexplained Diff: {FormatInAmount(r.UnexplainedDifference)}"
        ]);
        AddRow(sb, row++, proofStyle, [
            "Statement Closing Balance",
            "External",
            "",
            FormatInAmount(r.StatementClosingBalance),
            stmt?.PartyName ?? string.Empty,
            isReconciled ? "RECONCILED 0.00" : "CHECK VARIANCE"
        ]);
        return EndSheet(sb);
    }

    private static string BuildLineWiseSheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Date", "Stmt Doc / ODN", "Stmt Remarks", "Stmt Book Dr", "Stmt Book Cr", "AAH Doc", "AAH Dr", "AAH Cr", "Tally XML Doc", "Tally Dr", "Tally Cr", "Status", "Bucket", "Note"]);
        foreach (var m in r.LineMatches ?? [])
        {
            var style = m.IsResolved || m.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop
                ? 3
                : m.Status is LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch or LedgerMatchStatus.MissingInTally
                    ? 4
                    : 5;
            var aahDocs = m.AahEntries is null ? string.Empty : string.Join("; ", m.AahEntries.Select(e => e.DisplayDoc));
            var tallyDocs = m.TallyEntries is null ? string.Empty : string.Join("; ", m.TallyEntries.Select(e => e.DisplayDoc));
            AddRow(sb, row++, style, [
                m.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                m.StatementLine?.BestDocumentKey ?? string.Empty,
                m.StatementLine?.Particulars ?? m.OriginalNarration ?? string.Empty,
                FormatInAmount(m.StatementLine?.BookDebit ?? 0m),
                FormatInAmount(m.StatementLine?.BookCredit ?? 0m),
                aahDocs,
                FormatInAmount(m.AahDebitTotal),
                FormatInAmount(m.AahCreditTotal),
                tallyDocs,
                FormatInAmount(m.TallyDebitTotal),
                FormatInAmount(m.TallyCreditTotal),
                m.IsResolved ? "Resolved (Green)" : m.Status.ToString(),
                m.Bucket.ToString(),
                m.Note ?? string.Empty
            ]);
        }
        return EndSheet(sb);
    }

    private static string BuildDailySheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Date", "Stmt Dr", "Stmt Cr", "Stmt Running Bal", "AAH Dr", "AAH Cr", "AAH Running Bal", "Tally Running Bal", "Diff (AAH - Stmt)", "Status", "Notes"]);
        foreach (var d in r.DailyRows ?? [])
        {
            var style = d.Status == LedgerMatchStatus.Matched3Way ? 3 : d.Status == LedgerMatchStatus.TallyAahMismatch ? 4 : 5;
            AddRow(sb, row++, style, [
                d.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                FormatInAmount(d.StatementDebit),
                FormatInAmount(d.StatementCredit),
                LedgerBalanceTextFormatter.FormatSigned(d.StatementRunningBalance),
                FormatInAmount(d.AahDebit),
                FormatInAmount(d.AahCredit),
                LedgerBalanceTextFormatter.FormatSigned(d.AahRunningBalance),
                LedgerBalanceTextFormatter.FormatSigned(d.TallyRunningBalance),
                FormatInAmount(d.DifferenceVsStatement),
                d.Status.ToString(),
                d.Note ?? string.Empty
            ]);
        }
        return EndSheet(sb);
    }

    private static string BuildMonthlySheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Month", "Stmt Dr", "Stmt Cr", "Stmt Closing", "AAH Dr", "AAH Cr", "AAH Closing", "Tally Closing", "Status", "Notes"]);
        foreach (var m in r.MonthlyRows ?? [])
        {
            var style = m.MovementMatchedBetweenStmtAndAah && m.ClosingMatchedBetweenStmtAndAah && m.TallyMatchesAah
                ? 3
                : !m.TallyMatchesAah
                    ? 4
                    : 5;
            AddRow(sb, row++, style, [
                m.MonthLabel ?? string.Empty,
                FormatInAmount(m.StatementDebit),
                FormatInAmount(m.StatementCredit),
                LedgerBalanceTextFormatter.FormatSigned(m.StatementClosing),
                FormatInAmount(m.AahDebit),
                FormatInAmount(m.AahCredit),
                LedgerBalanceTextFormatter.FormatSigned(m.AahClosing),
                LedgerBalanceTextFormatter.FormatSigned(m.TallyClosing),
                m.StatusBadge ?? string.Empty,
                m.Note ?? string.Empty
            ]);
        }
        return EndSheet(sb);
    }

    private static string BuildClustersSheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Cluster Name", "Entries", "Bucket", "Book Debit", "Book Credit", "Net Signed", "Suggested Action", "Target Ledger", "Sample Narration"]);
        foreach (var c in r.SimilarClusters ?? [])
        {
            AddRow(sb, row++, 4, [
                c.DisplayName ?? string.Empty,
                c.EntryCount.ToString(InCulture),
                c.Bucket.ToString(),
                FormatInAmount(c.TotalBookDebit),
                FormatInAmount(c.TotalBookCredit),
                FormatInAmount(c.NetSignedAmount),
                c.SuggestedAction.ToString(),
                c.SuggestedContraLedger ?? string.Empty,
                c.SampleNarration ?? string.Empty
            ]);
        }
        return EndSheet(sb);
    }

    private static string FormatInAmount(decimal value) =>
        value.ToString("N2", InCulture);

    private static string EscapeXml(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sanitized = Regex.Replace(value, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", string.Empty);
        return SecurityElement.Escape(sanitized) ?? string.Empty;
    }

    private static StringBuilder StartSheet() =>
        new("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");

    private static string EndSheet(StringBuilder sb)
    {
        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    private static void AddRow(StringBuilder sb, int rowIndex, int styleIndex, string[] values)
    {
        sb.Append("<row r=\"").Append(rowIndex).Append("\">");
        for (var c = 0; c < values.Length; c++)
        {
            var cellRef = ColName(c + 1) + rowIndex;
            var raw = values[c] ?? string.Empty;
            // Emit numeric Excel cells (<c t="n">) for formatted monetary/numeric amounts on data/total rows
            // so SUM(), numeric filters, and pivot tables work natively in Excel.
            if (rowIndex > 1 && TryParseExportNumber(raw, out var numericVal))
            {
                var numStyle = styleIndex == 0 ? 2 : styleIndex;
                sb.Append("<c r=\"").Append(cellRef).Append("\" s=\"").Append(numStyle)
                    .Append("\"><v>").Append(numericVal.ToString(CultureInfo.InvariantCulture)).Append("</v></c>");
            }
            else
            {
                sb.Append("<c r=\"").Append(cellRef).Append("\" t=\"inlineStr\" s=\"").Append(styleIndex)
                    .Append("\"><is><t xml:space=\"preserve\">").Append(EscapeXml(raw)).Append("</t></is></c>");
            }
        }
        sb.Append("</row>");
    }

    private static bool TryParseExportNumber(string raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        // Only treat formatted decimal currency values (e.g., 1,23,456.78 or -450.00) as numeric cells;
        // never convert voucher/invoice/phone/GSTIN numbers (no decimal point or leading zeros) into numbers.
        if (!trimmed.Contains('.')) return false;
        if (!Regex.IsMatch(trimmed, @"^-?(?:\d{1,3}(?:,\d{2,3})*|\d+)\.\d{2}$")) return false;
        var clean = trimmed.Replace(",", string.Empty, StringComparison.Ordinal);
        return decimal.TryParse(clean, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    private static string ColName(int col)
    {
        var name = string.Empty;
        while (col > 0) { col--; name = (char)('A' + col % 26) + name; col /= 26; }
        return name;
    }

    private static void WriteContentTypes(ZipArchive archive, int sheetCount)
    {
        var overrides = string.Join("", Enumerable.Range(1, sheetCount)
            .Select(i => $"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>"));
        WriteEntry(archive, "[Content_Types].xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>{overrides}<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>");
    }

    private static void WriteWorkbookXml(ZipArchive archive, string[] names)
    {
        var sheets = string.Join("", names.Select((n, i) =>
            $"<sheet name=\"{EscapeXml(n)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>"));
        WriteEntry(archive, "xl/workbook.xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>{sheets}</sheets></workbook>");
    }

    private static void WriteWorkbookRels(ZipArchive archive, int sheetCount)
    {
        var rels = string.Join("", Enumerable.Range(1, sheetCount)
            .Select(i => $"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>"));
        WriteEntry(archive, "xl/_rels/workbook.xml.rels",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{rels}<Relationship Id=\"rId{sheetCount + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
    }

    private static void WriteStyles(ZipArchive archive)
    {
        WriteEntry(archive, "xl/styles.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <numFmts count="1"><numFmt numFmtId="164" formatCode="#,##0.00"/></numFmts>
              <fonts count="2">
                <font><sz val="11"/><name val="Calibri"/></font>
                <font><b/><sz val="11"/><name val="Calibri"/></font>
              </fonts>
              <fills count="6">
                <fill><patternFill patternType="none"/></fill>
                <fill><patternFill patternType="gray125"/></fill>
                <fill><patternFill patternType="solid"><fgColor rgb="FFE2E8F0"/></patternFill></fill>
                <fill><patternFill patternType="solid"><fgColor rgb="FFDCFCE7"/></patternFill></fill>
                <fill><patternFill patternType="solid"><fgColor rgb="FFFEF3C7"/></patternFill></fill>
                <fill><patternFill patternType="solid"><fgColor rgb="FFFEE2E2"/></patternFill></fill>
              </fills>
              <borders count="1"><border/></borders>
              <cellStyleXfs count="1"><xf/></cellStyleXfs>
              <cellXfs count="7">
                <xf fontId="0" fillId="0" borderId="0" xfId="0"/>
                <xf fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>
                <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf fontId="0" fillId="3" borderId="0" xfId="0" applyFill="1"/>
                <xf fontId="0" fillId="4" borderId="0" xfId="0" applyFill="1"/>
                <xf fontId="0" fillId="5" borderId="0" xfId="0" applyFill="1"/>
                <xf numFmtId="164" fontId="0" fillId="3" borderId="0" xfId="0" applyNumberFormat="1" applyFill="1"/>
              </cellXfs>
            </styleSheet>
            """);
    }

    private static void WriteEntry(ZipArchive archive, string name, string text)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text.TrimStart());
    }
}
