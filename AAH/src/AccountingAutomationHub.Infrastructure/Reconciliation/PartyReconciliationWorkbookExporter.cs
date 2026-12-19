using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Domain.Reconciliation;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

/// <summary>
/// Exports a multi-sheet OpenXML (.xlsx) 3-Way Party Ledger Verification Workbook
/// with styled headers and green/amber/red row highlighting using zero external dependencies.
/// </summary>
public sealed class PartyReconciliationWorkbookExporter : IPartyReconciliationWorkbookExporter
{
    public void ExportWorkbook(string destinationPath, LedgerVerificationResult result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(result);

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(destinationPath)) File.Delete(destinationPath);

        var sheets = new (string Name, string Xml)[]
        {
            ("Bridge Summary", BuildBridgeSheet(result)),
            ("Line-Wise Green Match", BuildLineWiseSheet(result)),
            ("Daily Running Balance", BuildDailySheet(result)),
            ("Monthly Closing", BuildMonthlySheet(result)),
            ("Period Clusters", BuildClustersSheet(result))
        };

        using var archive = ZipFile.Open(destinationPath, ZipArchiveMode.Create);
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

    // Styles: 0=Normal, 1=Bold Header (#E2E8F0), 2=Amount, 3=Green Match (#DCFCE7), 4=Amber Alert (#FEF3C7), 5=Red Action (#FEE2E2), 6=Green Amount
    private static string BuildBridgeSheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, [$"3-Way Party Ledger Verification Bridge — {r.PartyLedgerName} ({r.FinancialYear})"]);
        AddRow(sb, row++, 0, ["Source Statement:", r.Statement.FileName, "Security Deposit (Stmt):", r.Statement.SecurityDepositText]);
        AddRow(sb, row++, 0, ["AAH Opening Balance:", LedgerBalanceTextFormatter.FormatSigned(r.AahOpeningBalance), "Tally Opening Balance:", LedgerBalanceTextFormatter.FormatSigned(r.TallyOpeningBalance)]);
        AddRow(sb, row++, 0, ["Statement Opening Balance:", LedgerBalanceTextFormatter.FormatSigned(r.StatementOpeningBalance), "SD Asset (Books):", LedgerBalanceTextFormatter.FormatSigned(r.SecurityDepositBooksBalance)]);
        row++;
        AddRow(sb, row++, 1, ["Step / Bucket", "Category", "Entries", "Signed Effect (Rs.)", "Suggested Ledger", "Status"]);
        AddRow(sb, row++, 0, ["AAH Books Closing Balance", "Books", "", r.AahClosingBalance.ToString("0.00", CultureInfo.InvariantCulture), r.PartyLedgerName, "Baseline"]);
        AddRow(sb, row++, 0, ["Live Tally XML Closing Balance", "Tally Reference", "", r.TallyClosingBalance.ToString("0.00", CultureInfo.InvariantCulture), r.LinkedTallyCompany, $"Diff vs AAH: {Math.Abs(r.TallyClosingBalance - r.AahClosingBalance):N2}"]);

        foreach (var b in r.BridgeBuckets)
        {
            var st = b.IsResolved ? 3 : 4;
            AddRow(sb, row++, st, [b.Title, b.Bucket.ToString(), b.EntryCount.ToString(), b.SignedAdjustmentDelta.ToString("0.00", CultureInfo.InvariantCulture), b.SuggestedContraLedger, b.IsResolved ? "Posted / Cleared" : "Open Action"]);
        }

        AddRow(sb, row++, 3, ["Explained Reconciled Balance", "Proof", "", (r.AahClosingBalance + r.ExplainedBridgeTotal).ToString("0.00", CultureInfo.InvariantCulture), "Target = Statement Closing", $"Unexplained Diff: {r.UnexplainedDifference:N2}"]);
        AddRow(sb, row++, 3, ["Statement Closing Balance", "External", "", r.StatementClosingBalance.ToString("0.00", CultureInfo.InvariantCulture), r.Statement.PartyName, Math.Abs(r.UnexplainedDifference) < 0.05m ? "RECONCILED 0.00" : "CHECK VARIANCE"]);
        return EndSheet(sb);
    }

    private static string BuildLineWiseSheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Date", "Stmt Doc / ODN", "Stmt Remarks", "Stmt Book Dr", "Stmt Book Cr", "AAH Doc", "AAH Dr", "AAH Cr", "Tally XML Doc", "Tally Dr", "Tally Cr", "Status", "Bucket", "Note"]);
        foreach (var m in r.LineMatches)
        {
            var style = m.IsResolved || m.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop
                ? 3
                : m.Status is LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch
                    ? 4
                    : 5;
            AddRow(sb, row++, style, [
                m.Date.ToString("dd-MM-yyyy"),
                m.StatementLine?.BestDocumentKey ?? string.Empty,
                m.StatementLine?.Particulars ?? m.OriginalNarration,
                m.StatementLine?.BookDebit.ToString("N2", CultureInfo.InvariantCulture) ?? "0.00",
                m.StatementLine?.BookCredit.ToString("N2", CultureInfo.InvariantCulture) ?? "0.00",
                string.Join("; ", m.AahEntries.Select(e => e.DisplayDoc)),
                m.AahDebitTotal.ToString("N2", CultureInfo.InvariantCulture),
                m.AahCreditTotal.ToString("N2", CultureInfo.InvariantCulture),
                string.Join("; ", m.TallyEntries.Select(e => e.DisplayDoc)),
                m.TallyDebitTotal.ToString("N2", CultureInfo.InvariantCulture),
                m.TallyCreditTotal.ToString("N2", CultureInfo.InvariantCulture),
                m.IsResolved ? "Resolved (Green)" : m.Status.ToString(),
                m.Bucket.ToString(),
                m.Note
            ]);
        }
        return EndSheet(sb);
    }

    private static string BuildDailySheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Date", "Stmt Dr", "Stmt Cr", "Stmt Running Bal", "AAH Dr", "AAH Cr", "AAH Running Bal", "Tally Running Bal", "Diff (AAH - Stmt)", "Status", "Notes"]);
        foreach (var d in r.DailyRows)
        {
            var style = d.Status == LedgerMatchStatus.Matched3Way ? 3 : d.Status == LedgerMatchStatus.TallyAahMismatch ? 4 : 5;
            AddRow(sb, row++, style, [
                d.Date.ToString("dd-MM-yyyy"),
                d.StatementDebit.ToString("N2", CultureInfo.InvariantCulture),
                d.StatementCredit.ToString("N2", CultureInfo.InvariantCulture),
                LedgerBalanceTextFormatter.FormatSigned(d.StatementRunningBalance),
                d.AahDebit.ToString("N2", CultureInfo.InvariantCulture),
                d.AahCredit.ToString("N2", CultureInfo.InvariantCulture),
                LedgerBalanceTextFormatter.FormatSigned(d.AahRunningBalance),
                LedgerBalanceTextFormatter.FormatSigned(d.TallyRunningBalance),
                d.DifferenceVsStatement.ToString("N2", CultureInfo.InvariantCulture),
                d.Status.ToString(),
                d.Note
            ]);
        }
        return EndSheet(sb);
    }

    private static string BuildMonthlySheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Month", "Stmt Dr", "Stmt Cr", "Stmt Closing", "AAH Dr", "AAH Cr", "AAH Closing", "Tally Closing", "Status", "Notes"]);
        foreach (var m in r.MonthlyRows)
        {
            var style = m.MovementMatchedBetweenStmtAndAah && m.TallyMatchesAah ? 3 : !m.TallyMatchesAah ? 4 : 5;
            AddRow(sb, row++, style, [
                m.MonthLabel,
                m.StatementDebit.ToString("N2", CultureInfo.InvariantCulture),
                m.StatementCredit.ToString("N2", CultureInfo.InvariantCulture),
                LedgerBalanceTextFormatter.FormatSigned(m.StatementClosing),
                m.AahDebit.ToString("N2", CultureInfo.InvariantCulture),
                m.AahCredit.ToString("N2", CultureInfo.InvariantCulture),
                LedgerBalanceTextFormatter.FormatSigned(m.AahClosing),
                LedgerBalanceTextFormatter.FormatSigned(m.TallyClosing),
                m.StatusBadge,
                m.Note
            ]);
        }
        return EndSheet(sb);
    }

    private static string BuildClustersSheet(LedgerVerificationResult r)
    {
        var sb = StartSheet();
        var row = 1;
        AddRow(sb, row++, 1, ["Cluster Name", "Entries", "Bucket", "Book Debit", "Book Credit", "Net Signed", "Suggested Action", "Target Ledger", "Sample Narration"]);
        foreach (var c in r.SimilarClusters)
        {
            AddRow(sb, row++, 4, [
                c.DisplayName,
                c.EntryCount.ToString(),
                c.Bucket.ToString(),
                c.TotalBookDebit.ToString("N2", CultureInfo.InvariantCulture),
                c.TotalBookCredit.ToString("N2", CultureInfo.InvariantCulture),
                c.NetSignedAmount.ToString("N2", CultureInfo.InvariantCulture),
                c.SuggestedAction.ToString(),
                c.SuggestedContraLedger,
                c.SampleNarration
            ]);
        }
        return EndSheet(sb);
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
            sb.Append("<c r=\"").Append(cellRef).Append("\" t=\"inlineStr\" s=\"").Append(styleIndex)
                .Append("\"><is><t xml:space=\"preserve\">").Append(SecurityElement.Escape(values[c] ?? string.Empty)).Append("</t></is></c>");
        }
        sb.Append("</row>");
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
            $"<sheet name=\"{SecurityElement.Escape(n)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>"));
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
