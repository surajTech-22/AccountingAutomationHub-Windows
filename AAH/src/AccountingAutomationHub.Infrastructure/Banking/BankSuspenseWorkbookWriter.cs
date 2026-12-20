using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Xml;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Infrastructure.Spreadsheets;

namespace AccountingAutomationHub.Infrastructure.Banking;

public sealed record BankSuspenseLedgerMasterEntry(
    string CurrentLedger,
    string RowsAndType,
    string Status,
    string RenameToAahLedger = "",
    string NewLedgerGroup = "");

public sealed record BankSuspenseInterBranchExportOptions(
    IReadOnlyList<string> SiblingBranchLedgerNames,
    IReadOnlyList<string> CounterpartLedgerNames);

/// <summary>
/// Pure OpenXML (.xlsx) writer for Bank Suspense workbooks, supporting both initial export
/// with active Master Ledger dropdowns and Auto Import / Manual Import round-trip injection
/// of the visible 'Ledger Master' worksheet with dropdowns for AAH Ledgers and Tally Groups.
/// </summary>
public static class BankSuspenseWorkbookWriter
{
    private const string SuspenseStylesXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
        "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
        "<numFmts count=\"2\"><numFmt numFmtId=\"164\" formatCode=\"dd.mm.yyyy\"/><numFmt numFmtId=\"165\" formatCode=\"#,##0.00\"/></numFmts>" +
        "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><color rgb=\"FFFFFFFF\"/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
        "<fills count=\"4\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>" +
        "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF1F4E78\"/><bgColor indexed=\"64\"/></patternFill></fill>" +
        "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFFF2CC\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
        "<borders count=\"2\"><border/><border><left style=\"thin\"><color rgb=\"FFD9E2F3\"/></left><right style=\"thin\"><color rgb=\"FFD9E2F3\"/></right><top style=\"thin\"><color rgb=\"FFD9E2F3\"/></top><bottom style=\"thin\"><color rgb=\"FFD9E2F3\"/></bottom><diagonal/></border></borders>" +
        "<cellStyleXfs count=\"1\"><xf/></cellStyleXfs>" +
        "<cellXfs count=\"6\">" +
        "<xf xfId=\"0\"/>" +
        "<xf xfId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
        "<xf xfId=\"0\" fillId=\"3\" borderId=\"1\" applyFill=\"1\" applyBorder=\"1\"/>" +
        "<xf xfId=\"0\" numFmtId=\"164\" borderId=\"1\" applyNumberFormat=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\"/></xf>" +
        "<xf xfId=\"0\" numFmtId=\"165\" borderId=\"1\" applyNumberFormat=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"right\"/></xf>" +
        "<xf xfId=\"0\" borderId=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment wrapText=\"1\" vertical=\"top\"/></xf>" +
        "</cellXfs>" +
        "</styleSheet>";

    private sealed record SheetSpec(string Name, string State, string Xml);

    public static void WriteExportWorkbook(
        string path,
        long clientId,
        string clientCode,
        string clientName,
        string financialYear,
        IReadOnlyList<BankTransactionRecord> rows,
        IEnumerable<BankAccountRecord> accounts,
        IEnumerable<string>? masterLedgerNames = null,
        BankSuspenseInterBranchExportOptions? interBranch = null)
    {
        var accountNames = accounts.ToDictionary(account => account.Id, account => account.AuthorityName);
        var hasInterBranch = interBranch is not null && interBranch.SiblingBranchLedgerNames.Count > 0;
        var mergedLedgers = hasInterBranch
            ? (masterLedgerNames ?? []).Concat(interBranch!.SiblingBranchLedgerNames)
            : masterLedgerNames;
        var cleanLedgers = NormalizeDropdownItems(mergedLedgers);
        var cleanBranchCounterparts = hasInterBranch
            ? NormalizeDropdownItems(interBranch!.CounterpartLedgerNames)
            : [];
        var headers = hasInterBranch
            ? new[] { "Date", "Narration", "Debit", "Credit", "Mode", "Ledger", "Branch Counterpart Ledger", "Bank", "Reference", "Remarks", "Transaction ID", "Transaction DB ID" }
            : new[] { "Date", "Narration", "Debit", "Credit", "Mode", "Ledger", "Bank", "Reference", "Remarks", "Transaction ID", "Transaction DB ID" };
        var lastCol = ColumnName(headers.Length);
        var visibleLastCol = hasInterBranch ? "J" : "I";
        var lastRow = Math.Max(1, rows.Count + 1);

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append($"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><dimension ref=\"A1:{lastCol}{lastRow}\"/>");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
        sb.Append("<sheetFormatPr defaultRowHeight=\"15\"/>");
        if (hasInterBranch)
            sb.Append("<cols><col min=\"1\" max=\"1\" width=\"13\" customWidth=\"1\"/><col min=\"2\" max=\"2\" width=\"60\" customWidth=\"1\"/><col min=\"3\" max=\"4\" width=\"15\" customWidth=\"1\"/><col min=\"5\" max=\"5\" width=\"12\" customWidth=\"1\"/><col min=\"6\" max=\"6\" width=\"30\" customWidth=\"1\"/><col min=\"7\" max=\"7\" width=\"36\" customWidth=\"1\"/><col min=\"8\" max=\"8\" width=\"30\" customWidth=\"1\"/><col min=\"9\" max=\"9\" width=\"24\" customWidth=\"1\"/><col min=\"10\" max=\"10\" width=\"34\" customWidth=\"1\"/><col min=\"11\" max=\"12\" width=\"2\" hidden=\"1\" customWidth=\"1\"/></cols>");
        else
            sb.Append("<cols><col min=\"1\" max=\"1\" width=\"13\" customWidth=\"1\"/><col min=\"2\" max=\"2\" width=\"60\" customWidth=\"1\"/><col min=\"3\" max=\"4\" width=\"15\" customWidth=\"1\"/><col min=\"5\" max=\"5\" width=\"12\" customWidth=\"1\"/><col min=\"6\" max=\"6\" width=\"34\" customWidth=\"1\"/><col min=\"7\" max=\"7\" width=\"34\" customWidth=\"1\"/><col min=\"8\" max=\"8\" width=\"24\" customWidth=\"1\"/><col min=\"9\" max=\"9\" width=\"30\" customWidth=\"1\"/><col min=\"10\" max=\"10\" width=\"2\" hidden=\"1\" customWidth=\"1\"/><col min=\"11\" max=\"11\" width=\"2\" hidden=\"1\" customWidth=\"1\"/></cols>");
        sb.Append("<sheetData>");
        sb.Append("<row r=\"1\" ht=\"24\" customHeight=\"1\">");
        for (var c = 0; c < headers.Length; c++)
            sb.Append(TextCell(c + 1, 1, headers[c], 1));
        sb.Append("</row>");

        for (var i = 0; i < rows.Count; i++)
        {
            var transaction = rows[i];
            var r = i + 2;
            var bank = accountNames.TryGetValue(transaction.BankAccountId, out var accountName) ? accountName : transaction.BankAccountName;
            sb.Append($"<row r=\"{r}\">");
            sb.Append(NumberCell(1, r, transaction.TransactionDate.Date.ToOADate(), 3));
            sb.Append(TextCell(2, r, transaction.Narration, 5));
            sb.Append(transaction.Debit > 0m ? DecimalCell(3, r, transaction.Debit, 4) : BlankCell(3, r, 4));
            sb.Append(transaction.Credit > 0m ? DecimalCell(4, r, transaction.Credit, 4) : BlankCell(4, r, 4));
            sb.Append(TextCell(5, r, transaction.Mode, 0));
            sb.Append(TextCell(6, r, string.Empty, 2));
            if (hasInterBranch)
            {
                sb.Append(TextCell(7, r, string.Empty, 2));
                sb.Append(TextCell(8, r, bank, 0));
                sb.Append(TextCell(9, r, transaction.ReferenceNumber, 0));
                sb.Append(TextCell(10, r, string.Empty, 0));
                sb.Append(TextCell(11, r, transaction.TransactionId, 0));
                sb.Append(TextCell(12, r, transaction.Id.ToString(CultureInfo.InvariantCulture), 0));
            }
            else
            {
                sb.Append(TextCell(7, r, bank, 0));
                sb.Append(TextCell(8, r, transaction.ReferenceNumber, 0));
                sb.Append(TextCell(9, r, string.Empty, 0));
                sb.Append(TextCell(10, r, transaction.TransactionId, 0));
                sb.Append(TextCell(11, r, transaction.Id.ToString(CultureInfo.InvariantCulture), 0));
            }
            sb.Append("</row>");
        }
        sb.Append($"</sheetData><autoFilter ref=\"A1:{visibleLastCol}{lastRow}\"/>");
        var validationCount = (cleanLedgers.Length > 0 ? 1 : 0) + (cleanBranchCounterparts.Length > 0 ? 1 : 0);
        if (validationCount > 0)
        {
            sb.Append($"<dataValidations count=\"{validationCount}\">");
            if (cleanLedgers.Length > 0)
            {
                var ledgerEndRow = cleanLedgers.Length + 1;
                var sqref = $"F2:F{Math.Max(2, lastRow)}";
                sb.Append($"<dataValidation type=\"list\" allowBlank=\"1\" errorStyle=\"information\" showInputMessage=\"0\" showErrorMessage=\"0\" sqref=\"{sqref}\">");
                sb.Append($"<formula1>'{XmlText(BankSuspenseWorkbookService.LedgerListSheetName)}'!$A$2:$A${ledgerEndRow}</formula1>");
                sb.Append("</dataValidation>");
            }
            if (cleanBranchCounterparts.Length > 0)
            {
                var branchEndRow = cleanBranchCounterparts.Length + 1;
                var sqref = $"G2:G{Math.Max(2, lastRow)}";
                sb.Append($"<dataValidation type=\"list\" allowBlank=\"1\" errorStyle=\"information\" showInputMessage=\"0\" showErrorMessage=\"0\" sqref=\"{sqref}\">");
                sb.Append($"<formula1>'{XmlText(BankSuspenseWorkbookService.BranchLedgerListSheetName)}'!$A$2:$A${branchEndRow}</formula1>");
                sb.Append("</dataValidation>");
            }
            sb.Append("</dataValidations>");
        }
        sb.Append("</worksheet>");

        var meta = new List<(string Key, string Value)>
        {
            ("Kind", BankSuspenseWorkbookService.WorkbookKind),
            ("SchemaVersion", hasInterBranch ? "3" : "2"),
            ("ClientId", clientId.ToString(CultureInfo.InvariantCulture)),
            ("ClientCode", clientCode ?? string.Empty),
            ("ClientName", clientName ?? string.Empty),
            ("FinancialYear", financialYear ?? string.Empty),
            ("ExportedRows", rows.Count.ToString(CultureInfo.InvariantCulture)),
            ("ExportedUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            ("EditRule", hasInterBranch
                ? "Fill the yellow Ledger column (and optionally Branch Counterpart Ledger when Ledger is a sibling branch like Gujarat Branch)."
                : "Fill only the yellow Ledger column. Unknown ledgers go to the Ledger Master sheet & Banking -> Ledger Mapping."),
            ("IdentityRule", "Transaction ID and Transaction DB ID are hidden authority columns and must not be edited.")
        };
        if (hasInterBranch)
            meta.Add(("InterBranchSupport", "True"));

        var sheets = new List<SheetSpec>
        {
            new(BankSuspenseWorkbookService.MappingSheetName, "visible", sb.ToString()),
            new(BankSuspenseWorkbookService.MetaSheetName, "hidden", BuildMetaWorksheetXml(meta))
        };
        if (cleanLedgers.Length > 0)
            sheets.Add(new(BankSuspenseWorkbookService.LedgerListSheetName, "hidden", BuildSingleListWorksheetXml("AAH Ledger", cleanLedgers)));
        if (cleanBranchCounterparts.Length > 0)
            sheets.Add(new(BankSuspenseWorkbookService.BranchLedgerListSheetName, "hidden", BuildSingleListWorksheetXml("Branch Counterpart Ledger", cleanBranchCounterparts)));

        WriteWorkbookArchiveAtomic(path, sheets);
    }

    public static bool WriteOrUpdateLedgerMasterSheet(
        string path,
        OpenXmlWorkbookData sourceWorkbook,
        IReadOnlyList<BankSuspenseLedgerMasterEntry> ledgerMasterRows,
        IReadOnlyList<string> activeMasterLedgerNames,
        IReadOnlyList<string> validMasterGroupNames,
        IReadOnlyList<string>? branchCounterpartLedgerNames = null)
    {
        if (!sourceWorkbook.TryGetWorksheet(BankSuspenseWorkbookService.MappingSheetName, out var mappingSheet))
            return false;

        var cleanLedgers = NormalizeDropdownItems(activeMasterLedgerNames);
        var cleanGroups = NormalizeDropdownItems(validMasterGroupNames);
        var cleanBranchCounterparts = NormalizeDropdownItems(branchCounterpartLedgerNames);

        var mappingXml = BuildPreservedMappingWorksheetXml(
            mappingSheet,
            sourceWorkbook.Uses1904DateSystem,
            cleanLedgers.Length,
            cleanBranchCounterparts.Length);

        var ledgerMasterXml = BuildLedgerMasterWorksheetXml(
            ledgerMasterRows,
            cleanLedgers.Length,
            cleanGroups.Length);

        var metaRows = ReadAllMetaRows(sourceWorkbook);
        var metaXml = BuildMetaWorksheetXml(metaRows);

        var sheets = new List<SheetSpec>
        {
            new(BankSuspenseWorkbookService.MappingSheetName, "visible", mappingXml),
            new(BankSuspenseWorkbookService.LedgerMasterSheetName, "visible", ledgerMasterXml),
            new(BankSuspenseWorkbookService.MetaSheetName, "hidden", metaXml)
        };
        if (cleanLedgers.Length > 0)
            sheets.Add(new(BankSuspenseWorkbookService.LedgerListSheetName, "hidden", BuildSingleListWorksheetXml("AAH Ledger", cleanLedgers)));
        if (cleanGroups.Length > 0)
            sheets.Add(new(BankSuspenseWorkbookService.GroupListSheetName, "hidden", BuildSingleListWorksheetXml("Tally Group", cleanGroups)));
        if (cleanBranchCounterparts.Length > 0)
            sheets.Add(new(BankSuspenseWorkbookService.BranchLedgerListSheetName, "hidden", BuildSingleListWorksheetXml("Branch Counterpart Ledger", cleanBranchCounterparts)));

        return TryWriteWorkbookArchiveAtomic(path, sheets);
    }

    private static string BuildPreservedMappingWorksheetXml(
        OpenXmlWorksheetData mappingSheet,
        bool uses1904DateSystem,
        int ledgerDropdownCount,
        int branchCounterpartDropdownCount = 0)
    {
        var maxRow = Math.Max(1, mappingSheet.MaxRow);
        var maxCol = 11;
        foreach (var row in mappingSheet.Rows.Values)
            if (row.Count > 0) maxCol = Math.Max(maxCol, row.Keys.Max());

        var headers = new Dictionary<int, string>();
        if (mappingSheet.Rows.TryGetValue(1, out var headerRow))
        {
            foreach (var kv in headerRow)
                headers[kv.Key] = kv.Value.Trim();
        }

        var ledgerCol = 6;
        var branchCounterpartCol = 0;
        var remarksCol = 9;
        var idCols = new HashSet<int>();
        foreach (var kv in headers)
        {
            if (kv.Value.Equals("Ledger", StringComparison.OrdinalIgnoreCase) ||
                kv.Value.Equals("New Ledger", StringComparison.OrdinalIgnoreCase))
            {
                ledgerCol = kv.Key;
            }
            else if (kv.Value.Equals("Branch Counterpart Ledger", StringComparison.OrdinalIgnoreCase) ||
                     kv.Value.Equals("Counterpart Ledger", StringComparison.OrdinalIgnoreCase) ||
                     kv.Value.Equals("Inter-Branch Ledger", StringComparison.OrdinalIgnoreCase))
            {
                branchCounterpartCol = kv.Key;
            }
            else if (kv.Value.Equals("Remarks", StringComparison.OrdinalIgnoreCase))
            {
                remarksCol = kv.Key;
            }
            else if (kv.Value.Equals("Transaction ID", StringComparison.OrdinalIgnoreCase) ||
                     kv.Value.Equals("Transaction DB ID", StringComparison.OrdinalIgnoreCase))
            {
                idCols.Add(kv.Key);
            }
        }
        if (idCols.Count == 0 && maxCol >= 11)
        {
            idCols.Add(10);
            idCols.Add(11);
        }

        var visibleMaxCol = Math.Min(maxCol, Math.Max(1, idCols.Count > 0 ? idCols.Min() - 1 : remarksCol));
        var lastColName = ColumnName(maxCol);
        var visibleLastColName = ColumnName(visibleMaxCol);

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append($"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><dimension ref=\"A1:{lastColName}{maxRow}\"/>");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
        sb.Append("<sheetFormatPr defaultRowHeight=\"15\"/><cols>");
        for (var col = 1; col <= maxCol; col++)
        {
            var header = headers.GetValueOrDefault(col, string.Empty);
            if (idCols.Contains(col))
            {
                sb.Append($"<col min=\"{col}\" max=\"{col}\" width=\"2\" hidden=\"1\" customWidth=\"1\"/>");
            }
            else
            {
                var width = header.ToLowerInvariant() switch
                {
                    "date" or "txn date" => 13,
                    "narration" => 60,
                    "debit" or "credit" or "amount" => 15,
                    "mode" => 12,
                    "ledger" or "new ledger" or "bank" => 34,
                    "reference" => 24,
                    _ => 28
                };
                sb.Append($"<col min=\"{col}\" max=\"{col}\" width=\"{width}\" customWidth=\"1\"/>");
            }
        }
        sb.Append("</cols><sheetData>");

        for (var r = 1; r <= maxRow; r++)
        {
            mappingSheet.Rows.TryGetValue(r, out var cells);
            if (r == 1)
            {
                sb.Append("<row r=\"1\" ht=\"24\" customHeight=\"1\">");
                for (var col = 1; col <= maxCol; col++)
                {
                    var value = cells is not null && cells.TryGetValue(col, out var v) ? v : string.Empty;
                    sb.Append(TextCell(col, 1, value, 1));
                }
                sb.Append("</row>");
                continue;
            }

            if (cells is null || cells.Count == 0) continue;

            sb.Append($"<row r=\"{r}\">");
            for (var col = 1; col <= maxCol; col++)
            {
                var header = headers.GetValueOrDefault(col, string.Empty);
                var raw = cells.TryGetValue(col, out var val) ? val : string.Empty;
                sb.Append(FormatPreservedMappingCell(col, r, header, raw, uses1904DateSystem));
            }
            sb.Append("</row>");
        }

        sb.Append($"</sheetData><autoFilter ref=\"A1:{visibleLastColName}{maxRow}\"/>");
        var validationCount = (ledgerDropdownCount > 0 ? 1 : 0) + (branchCounterpartDropdownCount > 0 && branchCounterpartCol > 0 ? 1 : 0);
        if (validationCount > 0)
        {
            sb.Append($"<dataValidations count=\"{validationCount}\">");
            if (ledgerDropdownCount > 0)
            {
                var ledgerEndRow = ledgerDropdownCount + 1;
                var colLetter = ColumnName(ledgerCol);
                var sqref = $"{colLetter}2:{colLetter}{Math.Max(2, maxRow)}";
                sb.Append($"<dataValidation type=\"list\" allowBlank=\"1\" errorStyle=\"information\" showInputMessage=\"0\" showErrorMessage=\"0\" sqref=\"{sqref}\">");
                sb.Append($"<formula1>'{XmlText(BankSuspenseWorkbookService.LedgerListSheetName)}'!$A$2:$A${ledgerEndRow}</formula1>");
                sb.Append("</dataValidation>");
            }
            if (branchCounterpartDropdownCount > 0 && branchCounterpartCol > 0)
            {
                var endRow = branchCounterpartDropdownCount + 1;
                var colLetter = ColumnName(branchCounterpartCol);
                var sqref = $"{colLetter}2:{colLetter}{Math.Max(2, maxRow)}";
                sb.Append($"<dataValidation type=\"list\" allowBlank=\"1\" errorStyle=\"information\" showInputMessage=\"0\" showErrorMessage=\"0\" sqref=\"{sqref}\">");
                sb.Append($"<formula1>'{XmlText(BankSuspenseWorkbookService.BranchLedgerListSheetName)}'!$A$2:$A${endRow}</formula1>");
                sb.Append("</dataValidation>");
            }
            sb.Append("</dataValidations>");
        }
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static string FormatPreservedMappingCell(int col, int row, string header, string raw, bool uses1904DateSystem)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (header.Equals("Date", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("Txn Date", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Length == 0) return BlankCell(col, row, 3);
            if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out var oa) &&
                oa >= 1d && oa < 2958466d)
            {
                if (uses1904DateSystem) oa += 1462d;
                return NumberCell(col, row, oa, 3);
            }
            if (DateTime.TryParseExact(
                    trimmed,
                    ["dd.MM.yyyy", "dd/MM/yyyy", "dd-MM-yyyy", "d.M.yyyy", "d/M/yyyy", "d-M-yyyy", "yyyy-MM-dd", "dd-MMM-yyyy", "M/d/yyyy"],
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsedDate))
            {
                return NumberCell(col, row, parsedDate.Date.ToOADate(), 3);
            }
            return TextCell(col, row, raw ?? string.Empty, 3);
        }

        if (header.Equals("Debit", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("Credit", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("Amount", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Length == 0) return BlankCell(col, row, 4);
            if (decimal.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out var dec))
                return DecimalCell(col, row, dec, 4);
            return TextCell(col, row, raw ?? string.Empty, 4);
        }

        if (header.Equals("Narration", StringComparison.OrdinalIgnoreCase))
            return trimmed.Length > 0 ? TextCell(col, row, raw ?? string.Empty, 5) : BlankCell(col, row, 5);

        if (header.Equals("Ledger", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("New Ledger", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("Branch Counterpart Ledger", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("Counterpart Ledger", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("Inter-Branch Ledger", StringComparison.OrdinalIgnoreCase))
            return trimmed.Length > 0 ? TextCell(col, row, raw ?? string.Empty, 2) : BlankCell(col, row, 2);

        return trimmed.Length > 0 ? TextCell(col, row, raw ?? string.Empty, 0) : BlankCell(col, row, 0);
    }

    private static string BuildLedgerMasterWorksheetXml(
        IReadOnlyList<BankSuspenseLedgerMasterEntry> entries,
        int ledgerDropdownCount,
        int groupDropdownCount)
    {
        var headers = new[]
        {
            "Current Ledger",
            "Rows / Type",
            "Status",
            "Rename / Map to AAH Ledger",
            "New Ledger Group"
        };
        var lastRow = Math.Max(1, entries.Count + 1);
        var validationEndRow = Math.Max(2, entries.Count + 10);

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append($"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><dimension ref=\"A1:E{lastRow}\"/>");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
        sb.Append("<sheetFormatPr defaultRowHeight=\"18\"/>");
        sb.Append("<cols><col min=\"1\" max=\"1\" width=\"32\" customWidth=\"1\"/><col min=\"2\" max=\"2\" width=\"46\" customWidth=\"1\"/><col min=\"3\" max=\"3\" width=\"28\" customWidth=\"1\"/><col min=\"4\" max=\"4\" width=\"34\" customWidth=\"1\"/><col min=\"5\" max=\"5\" width=\"28\" customWidth=\"1\"/></cols>");
        sb.Append("<sheetData>");
        sb.Append("<row r=\"1\" ht=\"26\" customHeight=\"1\">");
        for (var c = 0; c < headers.Length; c++)
            sb.Append(TextCell(c + 1, 1, headers[c], 1));
        sb.Append("</row>");

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var r = i + 2;
            sb.Append($"<row r=\"{r}\">");
            sb.Append(TextCell(1, r, entry.CurrentLedger, 0));
            sb.Append(TextCell(2, r, entry.RowsAndType, 5));
            sb.Append(TextCell(3, r, entry.Status, 0));
            sb.Append(string.IsNullOrWhiteSpace(entry.RenameToAahLedger)
                ? BlankCell(4, r, 2)
                : TextCell(4, r, entry.RenameToAahLedger, 2));
            sb.Append(string.IsNullOrWhiteSpace(entry.NewLedgerGroup)
                ? BlankCell(5, r, 2)
                : TextCell(5, r, entry.NewLedgerGroup, 2));
            sb.Append("</row>");
        }
        sb.Append($"</sheetData><autoFilter ref=\"A1:E{lastRow}\"/>");

        var validations = new List<string>();
        if (ledgerDropdownCount > 0)
        {
            var end = ledgerDropdownCount + 1;
            validations.Add(
                $"<dataValidation type=\"list\" allowBlank=\"1\" errorStyle=\"information\" showInputMessage=\"1\" promptTitle=\"AAH Master Ledger\" prompt=\"Pick an existing AAH Ledger to remap, or enter a new Ledger name and select a Tally Group in column E.\" showErrorMessage=\"0\" sqref=\"D2:D{validationEndRow}\">" +
                $"<formula1>'{XmlText(BankSuspenseWorkbookService.LedgerListSheetName)}'!$A$2:$A${end}</formula1></dataValidation>");
        }
        if (groupDropdownCount > 0)
        {
            var end = groupDropdownCount + 1;
            validations.Add(
                $"<dataValidation type=\"list\" allowBlank=\"1\" errorStyle=\"stop\" showInputMessage=\"1\" promptTitle=\"New Ledger Group\" prompt=\"Select the Tally Group to create this new Ledger under.\" showErrorMessage=\"1\" errorTitle=\"Invalid Group\" error=\"Select a valid Tally Group from the dropdown.\" sqref=\"E2:E{validationEndRow}\">" +
                $"<formula1>'{XmlText(BankSuspenseWorkbookService.GroupListSheetName)}'!$A$2:$A${end}</formula1></dataValidation>");
        }
        if (validations.Count > 0)
            sb.Append($"<dataValidations count=\"{validations.Count}\">{string.Concat(validations)}</dataValidations>");

        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static IReadOnlyList<(string Key, string Value)> ReadAllMetaRows(OpenXmlWorkbookData workbook)
    {
        var list = new List<(string Key, string Value)>();
        if (!workbook.TryGetWorksheet(BankSuspenseWorkbookService.MetaSheetName, out var meta))
            return list;

        for (var r = 1; r <= meta.MaxRow; r++)
        {
            var key = meta.GetCell(r, 1).Trim();
            var value = meta.GetCell(r, 2);
            if (key.Length > 0) list.Add((key, value));
        }
        return list;
    }

    private static string BuildMetaWorksheetXml(IReadOnlyList<(string Key, string Value)> meta)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (var i = 0; i < meta.Count; i++)
        {
            var r = i + 1;
            sb.Append($"<row r=\"{r}\">{TextCell(1, r, meta[i].Key, 1)}{TextCell(2, r, meta[i].Value, 0)}</row>");
        }
        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    private static string BuildSingleListWorksheetXml(string header, IReadOnlyList<string> items)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        sb.Append($"<row r=\"1\">{TextCell(1, 1, header, 1)}</row>");
        for (var i = 0; i < items.Count; i++)
        {
            var r = i + 2;
            sb.Append($"<row r=\"{r}\">{TextCell(1, r, items[i], 0)}</row>");
        }
        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    private static string[] NormalizeDropdownItems(IEnumerable<string>? items) =>
        (items ?? [])
        .Select(item => (item ?? string.Empty).Trim())
        .Where(item => item.Length > 0 &&
                       !item.Equals("Primary", StringComparison.OrdinalIgnoreCase) &&
                       !item.Equals("Suspense A/c", StringComparison.OrdinalIgnoreCase) &&
                       !item.Equals("Suspense A/C", StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static bool TryWriteWorkbookArchiveAtomic(string path, IReadOnlyList<SheetSpec> sheets)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory ?? Path.GetTempPath(), $".aah-tmp-{Guid.NewGuid():N}.xlsx");
        try
        {
            WriteWorkbookToPath(temp, sheets);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return true;
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(150);
                }
                catch (UnauthorizedAccessException) when (attempt < 2)
                {
                    Thread.Sleep(150);
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static void WriteWorkbookArchiveAtomic(string path, IReadOnlyList<SheetSpec> sheets)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory ?? Path.GetTempPath(), $".aah-tmp-{Guid.NewGuid():N}.xlsx");
        try
        {
            WriteWorkbookToPath(temp, sheets);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static void WriteWorkbookToPath(string targetPath, IReadOnlyList<SheetSpec> sheets)
    {
        if (File.Exists(targetPath)) File.Delete(targetPath);
        using var archive = ZipFile.Open(targetPath, ZipArchiveMode.Create);

        var contentTypes = new StringBuilder(
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (var i = 0; i < sheets.Count; i++)
            contentTypes.Append($"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        contentTypes.Append("</Types>");
        WriteEntry(archive, "[Content_Types].xml", contentTypes.ToString());

        WriteEntry(archive, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");

        var workbook = new StringBuilder(
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
        var rels = new StringBuilder(
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");

        for (var i = 0; i < sheets.Count; i++)
        {
            var sheet = sheets[i];
            var rid = $"rId{i + 1}";
            var stateAttr = string.Equals(sheet.State, "hidden", StringComparison.OrdinalIgnoreCase)
                ? " state=\"hidden\""
                : string.Empty;
            workbook.Append($"<sheet name=\"{XmlText(sheet.Name)}\" sheetId=\"{i + 1}\" r:id=\"{rid}\"{stateAttr}/>");
            rels.Append($"<Relationship Id=\"{rid}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
        }
        workbook.Append("</sheets></workbook>");
        rels.Append($"<Relationship Id=\"rId{sheets.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        rels.Append("</Relationships>");

        WriteEntry(archive, "xl/workbook.xml", workbook.ToString());
        WriteEntry(archive, "xl/_rels/workbook.xml.rels", rels.ToString());
        WriteEntry(archive, "xl/styles.xml", SuspenseStylesXml);

        for (var i = 0; i < sheets.Count; i++)
            WriteEntry(archive, $"xl/worksheets/sheet{i + 1}.xml", sheets[i].Xml);
    }

    private static string TextCell(int column, int row, string value, int style) =>
        $"<c r=\"{ColumnName(column)}{row}\" t=\"inlineStr\" s=\"{style}\"><is><t xml:space=\"preserve\">{XmlText(value)}</t></is></c>";

    private static string NumberCell(int column, int row, double value, int style) =>
        $"<c r=\"{ColumnName(column)}{row}\" s=\"{style}\" t=\"n\"><v>{value.ToString("0.###############", CultureInfo.InvariantCulture)}</v></c>";

    private static string DecimalCell(int column, int row, decimal value, int style) =>
        $"<c r=\"{ColumnName(column)}{row}\" s=\"{style}\" t=\"n\"><v>{decimal.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture)}</v></c>";

    private static string BlankCell(int column, int row, int style) =>
        $"<c r=\"{ColumnName(column)}{row}\" s=\"{style}\"/>";

    private static string ColumnName(int column)
    {
        var result = string.Empty;
        while (column > 0)
        {
            column--;
            result = (char)('A' + column % 26) + result;
            column /= 26;
        }
        return result;
    }

    private static string XmlText(string? value)
    {
        var source = value ?? string.Empty;
        var cleaned = new string(source.Where(XmlConvert.IsXmlChar).ToArray());
        return SecurityElement.Escape(cleaned) ?? string.Empty;
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }
}
