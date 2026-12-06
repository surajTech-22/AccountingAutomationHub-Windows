using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using AccountingAutomationHub.Infrastructure.Persistence;

namespace AccountingAutomationHub.Infrastructure.Clients;

/// <summary>
/// Read-only snapshot of precisely scoped bank/sales/purchase/cash/journal
/// row counts. A consolidated Dashboard must never show parent historical
/// rows as if they came from one of the private branches. Unassigned legacy
/// parent records remain visible as their own reconciliation bucket.
/// </summary>
public sealed class SqliteConsolidatedBranchReadbackRepository
{
    private readonly string _connectionString;
    public SqliteConsolidatedBranchReadbackRepository() : this(ApplicationDataPaths.DatabasePath) { }
    public SqliteConsolidatedBranchReadbackRepository(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException("Accounting database required.", nameof(dbPath));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private
        }.ToString();
    }
    public ConsolidatedBranchReadback Read(long parentClientId, string financialYear)
    {
        if (parentClientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            throw new InvalidOperationException("Saved parent Client and financial year required.");
        using var db = SqliteConnectionPolicy.Open(_connectionString);
        using var parent = db.CreateCommand();
        parent.CommandText =
            "SELECT FinancialYear FROM Clients WHERE Id=$Id AND IsArchived=0 AND NOT EXISTS (" +
            "SELECT 1 FROM InternalBranchAccounts WHERE ChildClientId=Clients.Id);";
        parent.Parameters.AddWithValue("$Id", parentClientId);
        var parentFy = parent.ExecuteScalar()?.ToString() ?? "";
        if (!parentFy.Equals(financialYear, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Parent Client/FY identity is not valid for consolidation.");

        var children = new List<(long ClientId, string BranchId, string Name)>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT m.ChildClientId, m.BranchId, COALESCE(NULLIF(TRIM(c.TradeName), ''), c.ClientName)
                FROM InternalBranchAccounts m JOIN Clients c ON c.Id=m.ChildClientId
                WHERE m.ParentClientId=$P AND c.FinancialYear=$FY COLLATE NOCASE AND c.IsArchived=0
                ORDER BY c.ClientName COLLATE NOCASE;
                """;
            cmd.Parameters.AddWithValue("$P", parentClientId);
            cmd.Parameters.AddWithValue("$FY", financialYear.Trim());
            using var read = cmd.ExecuteReader();
            while (read.Read()) children.Add((read.GetInt64(0), read.GetString(1), read.GetString(2)));
        }

        BranchLedgerReadbackRow BuildRow(long clientId, string scopeId, string name, bool legacy) => new(
            clientId, scopeId, name, legacy,
            Count(db, "SalesRecords", clientId, financialYear),
            Count(db, "PurchaseRecords", clientId, financialYear),
            Count(db, "BankTransactions", clientId, financialYear),
            Count(db, "CashEntries", clientId, financialYear),
            Count(db, "JournalVouchers", clientId, financialYear));

        var rows = new List<BranchLedgerReadbackRow>();
        foreach (var child in children)
            rows.Add(BuildRow(child.ClientId, child.BranchId, child.Name, false));
        var unassignedParent = BuildRow(parentClientId, "LEGACY-UNASSIGNED",
            "Parent historical records — not assigned to a branch", true);
        if (unassignedParent.HasAnyRecords || children.Count == 0)
            rows.Add(unassignedParent);

        return new ConsolidatedBranchReadback(parentClientId, financialYear, rows,
            rows.Any(row => row.IsLegacyUnassigned && row.HasAnyRecords)
                ? "Historical parent records remain unassigned. Do not include them in branch totals until reconciled."
                : "Verified saved branch Client/FY ownership only. Counts are not Tally ledger balances or a profit calculation.");
    }

    private static int? Count(SqliteConnection db, string table, long clientId, string financialYear)
    {
        // Fixed internal whitelist. Never accept a table name from user data.
        if (table is not ("SalesRecords" or "PurchaseRecords" or "BankTransactions" or
                         "CashEntries" or "JournalVouchers"))
            throw new InvalidOperationException("Unknown accounting readback table.");
        using (var exists = db.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$T;";
            exists.Parameters.AddWithValue("$T", table);
            if (exists.ExecuteScalar() is null) return null;
        }
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + table +
                              " WHERE ClientId=$C AND FinancialYear=$FY COLLATE NOCASE;";
        command.Parameters.AddWithValue("$C", clientId);
        command.Parameters.AddWithValue("$FY", financialYear.Trim());
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads detailed financial, GST, treasury, monthly-trend, party, and action-exception analytics
    /// across all verified child branches of a consolidated client/FY. Legacy unassigned parent rows
    /// remain isolated in BaseReadback and never pollute verified branch totals.
    /// </summary>
    public ConsolidatedDetailedReport ReadDetailedReport(long parentClientId, string financialYear)
    {
        var baseReadback = Read(parentClientId, financialYear);
        var fy = financialYear.Trim();
        using var db = SqliteConnectionPolicy.Open(_connectionString);

        var branchMeta = ReadVerifiedBranchMetadata(db, parentClientId, fy);
        var branchDetails = new List<ConsolidatedBranchDetailRow>(branchMeta.Count);
        var gstBranches = new List<ConsolidatedGstBranchReportRow>(branchMeta.Count);
        var treasuryRows = new List<ConsolidatedTreasuryReportRow>(branchMeta.Count);
        var monthlyAcc = new Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket>();
        var slabAcc = new Dictionary<(string ScopeId, decimal Rate), SlabBucket>();
        var partyAcc = new Dictionary<(string Category, string ScopeId, string PartyKey), PartyBucket>();
        var exceptions = new List<ConsolidatedExceptionReportRow>();

        var hasSales = TableExists(db, "SalesRecords");
        var hasPurchases = TableExists(db, "PurchaseRecords");
        var hasBankAccounts = TableExists(db, "BankAccounts");
        var hasBankTxns = TableExists(db, "BankTransactions");
        var hasCash = TableExists(db, "CashEntries");
        var hasJournalVouchers = TableExists(db, "JournalVouchers");
        var hasJournalLines = TableExists(db, "JournalLines");
        var hasGstr3b = TableExists(db, "Gstr3bReturns");
        var hasGstRecon = TableExists(db, "GstReconciliation");
        var hasActions = TableExists(db, "ActionRequired");

        foreach (var b in branchMeta)
        {
            var sales = hasSales
                ? ReadSalesBranchStats(db, b.ClientId, fy, b.ScopeId, b.Name, monthlyAcc, slabAcc, partyAcc)
                : SalesBranchStats.Empty;
            var purchases = hasPurchases
                ? ReadPurchaseBranchStats(db, b.ClientId, fy, b.ScopeId, b.Name, monthlyAcc, slabAcc, partyAcc)
                : PurchaseBranchStats.Empty;
            var bank = ReadBankBranchStats(db, b.ClientId, fy, b.ScopeId, hasBankAccounts, hasBankTxns, monthlyAcc);
            var cash = hasCash
                ? ReadCashBranchStats(db, b.ClientId, fy, b.ScopeId, monthlyAcc)
                : CashBranchStats.Empty;
            var journal = ReadJournalBranchStats(db, b.ClientId, fy, b.ScopeId, hasJournalVouchers, hasJournalLines, monthlyAcc);
            var gstReturn = hasGstr3b
                ? ReadGstr3bBranchStats(db, b.ClientId, fy)
                : Gstr3bBranchStats.Empty;
            var gstRecon = hasGstRecon
                ? ReadGstReconBranchStats(db, b.ClientId, fy)
                : GstReconBranchStats.Empty;
            var openActions = hasActions
                ? ReadBranchOpenActions(db, b.ClientId, fy, b.ScopeId, b.Name, b.Gstin, exceptions)
                : 0;

            var totalActivity = sales.TotalRows + purchases.TotalRows + bank.TxnCount + cash.Count + journal.Count;
            var issueUnits = openActions + bank.PendingMappingCount + cash.PendingCount +
                             purchases.MismatchCount + gstRecon.ReviewPeriods;
            var readiness = totalActivity == 0
                ? 0
                : Math.Clamp(
                    100 - (openActions * 8) - (bank.PendingMappingCount * 2) -
                    (cash.PendingCount * 3) - (purchases.MismatchCount * 4) - (gstRecon.ReviewPeriods * 6),
                    15, 100);
            if (totalActivity > 0 && issueUnits == 0)
                readiness = 100;

            var healthState = totalActivity == 0 ? "Grey" : issueUnits == 0 ? "Green" : "Amber";
            var healthLabel = totalActivity == 0 ? "No Activity" : issueUnits == 0 ? "Ready" : "Review Needed";

            var salesTotalGst = sales.Igst + sales.Cgst + sales.Sgst + sales.Cess;
            var purchaseTotalGst = purchases.Igst + purchases.Cgst + purchases.Sgst + purchases.Cess;
            var margin = sales.Taxable - purchases.Taxable;
            var netGst = salesTotalGst - purchaseTotalGst;

            branchDetails.Add(new ConsolidatedBranchDetailRow(
                b.ClientId, b.ScopeId, b.Name, b.Gstin, b.State,
                sales.TotalRows, sales.CreditNoteCount, sales.Taxable, sales.Value,
                sales.Igst, sales.Cgst, sales.Sgst, sales.Cess, salesTotalGst,
                purchases.TotalRows, purchases.DebitNoteCount, purchases.Taxable, purchases.Value,
                purchases.Igst, purchases.Cgst, purchases.Sgst, purchases.Cess, purchaseTotalGst,
                purchases.RcmCount, purchases.RcmGst, purchases.MismatchCount,
                margin, netGst,
                bank.AccountCount, bank.TxnCount, bank.Credit, bank.Debit, bank.Credit - bank.Debit, bank.PendingMappingCount,
                cash.Count, cash.Debit, cash.Credit, cash.Debit - cash.Credit, cash.PendingCount,
                journal.Count, journal.TotalDr, journal.OutputGst, journal.InputGst,
                gstReturn.FiledPeriods, gstReturn.OutwardTaxable, gstReturn.OutwardGst, gstReturn.NetItc,
                gstRecon.MatchedPeriods, gstRecon.ReviewPeriods, openActions,
                readiness, healthState, healthLabel));

            var reconStatus = gstRecon.ReviewPeriods > 0
                ? $"Review ({gstRecon.ReviewPeriods})"
                : gstRecon.MatchedPeriods > 0
                    ? $"Matched ({gstRecon.MatchedPeriods})"
                    : gstReturn.FiledPeriods > 0
                        ? $"Filed ({gstReturn.FiledPeriods})"
                        : "Not Filed";

            gstBranches.Add(new ConsolidatedGstBranchReportRow(
                b.ClientId, b.ScopeId, b.Name, b.Gstin, b.State,
                sales.Taxable, sales.Igst, sales.Cgst, sales.Sgst, salesTotalGst,
                purchases.Taxable, purchases.Igst, purchases.Cgst, purchases.Sgst, purchaseTotalGst,
                netGst,
                gstReturn.FiledPeriods, gstReturn.OutwardTaxable, gstReturn.OutwardGst, gstReturn.NetItc,
                salesTotalGst - gstReturn.OutwardGst, purchaseTotalGst - gstReturn.NetItc,
                reconStatus));

            var bankMappedPercent = bank.TxnCount == 0
                ? 0
                : (int)Math.Round(((bank.TxnCount - bank.PendingMappingCount) * 100.0) / bank.TxnCount);

            treasuryRows.Add(new ConsolidatedTreasuryReportRow(
                b.ClientId, b.ScopeId, b.Name, b.Gstin,
                bank.AccountCount, bank.TxnCount, bank.Credit, bank.Debit, bank.Credit - bank.Debit,
                bankMappedPercent, bank.PendingMappingCount,
                cash.Count, cash.Debit, cash.Credit, cash.Debit - cash.Credit, cash.PendingCount));

            if (bank.PendingMappingCount > 0)
            {
                exceptions.Add(new ConsolidatedExceptionReportRow(
                    b.ClientId, b.ScopeId, b.Name, b.Gstin,
                    "Banking", "Medium", "Pending Bank Ledger Mappings",
                    $"{bank.PendingMappingCount:N0} of {bank.TxnCount:N0} transaction(s) need ledger mapping.",
                    "Pending"));
            }
            if (cash.PendingCount > 0)
            {
                exceptions.Add(new ConsolidatedExceptionReportRow(
                    b.ClientId, b.ScopeId, b.Name, b.Gstin,
                    "Cash", "Medium", "Pending Cash Reviews",
                    $"{cash.PendingCount:N0} cash entry(s) awaiting review.",
                    "Pending"));
            }
            if (purchases.MismatchCount > 0)
            {
                exceptions.Add(new ConsolidatedExceptionReportRow(
                    b.ClientId, b.ScopeId, b.Name, b.Gstin,
                    "Purchase", "High", "2A/2B Reconciliation Differences",
                    $"{purchases.MismatchCount:N0} purchase invoice(s) have 2A/2B value or status mismatch.",
                    "Mismatch"));
            }
            if (gstRecon.ReviewPeriods > 0)
            {
                exceptions.Add(new ConsolidatedExceptionReportRow(
                    b.ClientId, b.ScopeId, b.Name, b.Gstin,
                    "GST", "High", "GSTR-3B Books vs Portal Review",
                    $"{gstRecon.ReviewPeriods:N0} GST period(s) marked for review.",
                    "Review"));
            }
        }

        var fyPeriods = BuildFinancialYearPeriodKeys(fy);
        var branchMonthlyRows = new List<ConsolidatedBranchMonthlyRow>();
        foreach (var b in branchMeta)
        {
            foreach (var pk in fyPeriods)
            {
                if (!monthlyAcc.TryGetValue((b.ScopeId, pk), out var m)) continue;
                branchMonthlyRows.Add(ToBranchMonthlyRow(b.ScopeId, pk, m));
            }
            foreach (var extra in monthlyAcc.Where(kv => kv.Key.ScopeId.Equals(b.ScopeId, StringComparison.OrdinalIgnoreCase) && !fyPeriods.Contains(kv.Key.PeriodKey, StringComparer.OrdinalIgnoreCase)).OrderBy(kv => kv.Key.PeriodKey))
                branchMonthlyRows.Add(ToBranchMonthlyRow(b.ScopeId, extra.Key.PeriodKey, extra.Value));
        }

        var monthlyRows = BuildAggregateMonthlyRows(fyPeriods, branchMonthlyRows);

        var branchSlabRows = slabAcc
            .Select(kv => new ConsolidatedGstSlabReportRow(
                kv.Key.ScopeId,
                kv.Key.Rate,
                FormatRateLabel(kv.Key.Rate),
                kv.Value.SalesCount, kv.Value.SalesTaxable, kv.Value.SalesGst,
                kv.Value.PurchaseCount, kv.Value.PurchaseTaxable, kv.Value.PurchaseGst,
                kv.Value.SalesTaxable - kv.Value.PurchaseTaxable,
                kv.Value.SalesGst - kv.Value.PurchaseGst))
            .OrderBy(r => r.Rate)
            .ThenBy(r => r.ScopeId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var slabRows = AggregateSlabs(branchSlabRows);

        var branchPartyRows = partyAcc.Values
            .Select(p => new ConsolidatedBranchPartyContribution(
                p.Category, p.ScopeId, p.BranchName, p.PartyName, p.PartyGstin,
                p.InvoiceCount, p.TaxableValue, p.TotalGst, p.TotalValue))
            .ToList();

        var topParties = AggregateTopParties(branchPartyRows);

        var sortedExceptions = exceptions
            .OrderBy(e => e.Severity switch { "High" => 0, "Medium" => 1, _ => 2 })
            .ThenBy(e => e.BranchName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Module, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ConsolidatedDetailedReport(
            baseReadback,
            branchDetails,
            monthlyRows,
            branchMonthlyRows,
            gstBranches,
            slabRows,
            branchSlabRows,
            treasuryRows,
            topParties,
            branchPartyRows,
            sortedExceptions);
    }

    public static IReadOnlyList<ConsolidatedMonthlyReportRow> AggregateMonthlyRowsForScope(
        string financialYear,
        IEnumerable<ConsolidatedBranchMonthlyRow> branchRows,
        string? scopeId = null)
    {
        var fyPeriods = BuildFinancialYearPeriodKeys(financialYear);
        var scoped = string.IsNullOrWhiteSpace(scopeId)
            ? branchRows
            : branchRows.Where(r => r.ScopeId.Equals(scopeId, StringComparison.OrdinalIgnoreCase));
        return BuildAggregateMonthlyRows(fyPeriods, scoped.ToList());
    }

    public static IReadOnlyList<ConsolidatedGstSlabReportRow> AggregateGstSlabsForScope(
        IEnumerable<ConsolidatedGstSlabReportRow> branchSlabs,
        string? scopeId = null)
    {
        var scoped = string.IsNullOrWhiteSpace(scopeId)
            ? branchSlabs
            : branchSlabs.Where(r => r.ScopeId.Equals(scopeId, StringComparison.OrdinalIgnoreCase));
        return AggregateSlabs(scoped);
    }

    public static IReadOnlyList<ConsolidatedPartyReportRow> AggregatePartiesForScope(
        IEnumerable<ConsolidatedBranchPartyContribution> branchParties,
        string? scopeId = null)
    {
        var scoped = string.IsNullOrWhiteSpace(scopeId)
            ? branchParties
            : branchParties.Where(r => r.ScopeId.Equals(scopeId, StringComparison.OrdinalIgnoreCase));
        return AggregateTopParties(scoped);
    }

    private static List<ConsolidatedMonthlyReportRow> BuildAggregateMonthlyRows(
        IReadOnlyList<string> fyPeriods,
        IReadOnlyList<ConsolidatedBranchMonthlyRow> source)
    {
        var byPeriod = source
            .GroupBy(r => r.PeriodKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);

        var result = new List<ConsolidatedMonthlyReportRow>(fyPeriods.Count);
        foreach (var pk in fyPeriods)
        {
            var (label, shortLabel) = FormatPeriodLabels(pk);
            if (!byPeriod.TryGetValue(pk, out var rows))
            {
                result.Add(new ConsolidatedMonthlyReportRow(
                    pk, label, shortLabel,
                    0, 0m, 0m, 0m,
                    0, 0m, 0m, 0m,
                    0m, 0m,
                    0m, 0m, 0m,
                    0m, 0m, 0));
                continue;
            }
            var salesTaxable = rows.Sum(r => r.SalesTaxable);
            var salesGst = rows.Sum(r => r.SalesGst);
            var purchaseTaxable = rows.Sum(r => r.PurchaseTaxable);
            var purchaseGst = rows.Sum(r => r.PurchaseGst);
            var bankReceipts = rows.Sum(r => r.BankReceipts);
            var bankPayments = rows.Sum(r => r.BankPayments);
            result.Add(new ConsolidatedMonthlyReportRow(
                pk, label, shortLabel,
                rows.Sum(r => r.SalesCount), salesTaxable, salesGst, rows.Sum(r => r.SalesValue),
                rows.Sum(r => r.PurchaseCount), purchaseTaxable, purchaseGst, rows.Sum(r => r.PurchaseValue),
                salesTaxable - purchaseTaxable,
                salesGst - purchaseGst,
                bankReceipts, bankPayments, bankReceipts - bankPayments,
                rows.Sum(r => r.CashInflow), rows.Sum(r => r.CashOutflow),
                rows.Sum(r => r.JournalCount)));
        }
        return result;
    }

    private static List<ConsolidatedGstSlabReportRow> AggregateSlabs(IEnumerable<ConsolidatedGstSlabReportRow> rows) =>
        rows
            .GroupBy(r => r.Rate)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var st = g.Sum(x => x.SalesTaxable);
                var sg = g.Sum(x => x.SalesGst);
                var pt = g.Sum(x => x.PurchaseTaxable);
                var pg = g.Sum(x => x.PurchaseGst);
                return new ConsolidatedGstSlabReportRow(
                    string.Empty,
                    g.Key,
                    FormatRateLabel(g.Key),
                    g.Sum(x => x.SalesCount), st, sg,
                    g.Sum(x => x.PurchaseCount), pt, pg,
                    st - pt, sg - pg);
            })
            .ToList();

    private static List<ConsolidatedPartyReportRow> AggregateTopParties(IEnumerable<ConsolidatedBranchPartyContribution> rows) =>
        rows
            .GroupBy(r => (r.Category, Key: NormalizePartyKey(r.PartyName, r.PartyGstin)))
            .Select(g =>
            {
                var first = g.OrderByDescending(x => x.TotalValue).First();
                var branchNames = g.Select(x => x.BranchName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                return new ConsolidatedPartyReportRow(
                    first.Category,
                    first.PartyName,
                    first.PartyGstin,
                    string.Join(", ", branchNames),
                    branchNames.Length,
                    g.Sum(x => x.InvoiceCount),
                    g.Sum(x => x.TaxableValue),
                    g.Sum(x => x.TotalGst),
                    g.Sum(x => x.TotalValue));
            })
            .OrderByDescending(r => r.TotalValue)
            .ThenBy(r => r.PartyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string NormalizePartyKey(string partyName, string partyGstin) =>
        !string.IsNullOrWhiteSpace(partyGstin)
            ? partyGstin.Trim().ToUpperInvariant()
            : partyName.Trim().ToUpperInvariant();

    private static ConsolidatedBranchMonthlyRow ToBranchMonthlyRow(string scopeId, string periodKey, MonthlyBucket m) =>
        new(scopeId, periodKey,
            m.SalesCount, m.SalesTaxable, m.SalesGst, m.SalesValue,
            m.PurchaseCount, m.PurchaseTaxable, m.PurchaseGst, m.PurchaseValue,
            m.BankReceipts, m.BankPayments, m.CashInflow, m.CashOutflow, m.JournalCount);

    private static List<BranchMeta> ReadVerifiedBranchMetadata(SqliteConnection db, long parentClientId, string financialYear)
    {
        var list = new List<BranchMeta>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.ChildClientId, m.BranchId, COALESCE(NULLIF(TRIM(c.TradeName), ''), c.ClientName),
                   COALESCE(c.Gstin, ''), COALESCE(c.State, '')
            FROM InternalBranchAccounts m
            JOIN Clients c ON c.Id = m.ChildClientId
            WHERE m.ParentClientId = $P AND c.FinancialYear = $FY COLLATE NOCASE AND c.IsArchived = 0
            ORDER BY c.ClientName COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$P", parentClientId);
        cmd.Parameters.AddWithValue("$FY", financialYear);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BranchMeta(
                r.GetInt64(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4)));
        }
        return list;
    }

    private static SalesBranchStats ReadSalesBranchStats(
        SqliteConnection db, long clientId, string fy, string scopeId, string branchName,
        Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket> monthlyAcc,
        Dictionary<(string ScopeId, decimal Rate), SlabBucket> slabAcc,
        Dictionary<(string Category, string ScopeId, string PartyKey), PartyBucket> partyAcc)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Destination, DocumentType, CustomerGstin, CustomerName,
                   COALESCE(NULLIF(TRIM(DocumentDate), ''), GstDate) AS EffectiveDate,
                   DocumentValue, Rate, TaxableValue, Igst, Cgst, Sgst, Cess
            FROM SalesRecords
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);

        var stats = new SalesBranchStats();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var dest = r.IsDBNull(0) ? string.Empty : r.GetString(0);
            var docType = r.IsDBNull(1) ? string.Empty : r.GetString(1);
            var custGstin = r.IsDBNull(2) ? string.Empty : r.GetString(2).Trim();
            var custName = r.IsDBNull(3) ? string.Empty : r.GetString(3).Trim();
            var rawDate = r.IsDBNull(4) ? string.Empty : r.GetString(4);
            var docVal = ReadDecimal(r, 5);
            var rate = NormalizeRate(ReadDecimal(r, 6));
            var taxable = ReadDecimal(r, 7);
            var igst = ReadDecimal(r, 8);
            var cgst = ReadDecimal(r, 9);
            var sgst = ReadDecimal(r, 10);
            var cess = ReadDecimal(r, 11);

            var isCreditNote = dest.Equals("Credit Note", StringComparison.OrdinalIgnoreCase) ||
                               docType.Contains("Credit Note", StringComparison.OrdinalIgnoreCase);
            var sign = isCreditNote ? -1m : 1m;

            stats.TotalRows++;
            if (isCreditNote) stats.CreditNoteCount++;
            stats.Taxable += sign * taxable;
            stats.Value += sign * docVal;
            stats.Igst += sign * igst;
            stats.Cgst += sign * cgst;
            stats.Sgst += sign * sgst;
            stats.Cess += sign * cess;

            var rowGst = sign * (igst + cgst + sgst + cess);
            if (TryExtractYearMonth(rawDate, out var pk))
            {
                var mb = GetOrAddMonthly(monthlyAcc, scopeId, pk);
                mb.SalesCount++;
                mb.SalesTaxable += sign * taxable;
                mb.SalesGst += rowGst;
                mb.SalesValue += sign * docVal;
            }

            var sb = GetOrAddSlab(slabAcc, scopeId, rate);
            sb.SalesCount++;
            sb.SalesTaxable += sign * taxable;
            sb.SalesGst += rowGst;

            if (!string.IsNullOrWhiteSpace(custName) || !string.IsNullOrWhiteSpace(custGstin))
            {
                var displayName = !string.IsNullOrWhiteSpace(custName) ? custName : custGstin;
                var pkParty = NormalizePartyKey(displayName, custGstin);
                var pb = GetOrAddParty(partyAcc, "Customer", scopeId, pkParty, displayName, custGstin, branchName);
                pb.InvoiceCount++;
                pb.TaxableValue += sign * taxable;
                pb.TotalGst += rowGst;
                pb.TotalValue += sign * docVal;
            }
        }
        return stats;
    }

    private static PurchaseBranchStats ReadPurchaseBranchStats(
        SqliteConnection db, long clientId, string fy, string scopeId, string branchName,
        Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket> monthlyAcc,
        Dictionary<(string ScopeId, decimal Rate), SlabBucket> slabAcc,
        Dictionary<(string Category, string ScopeId, string PartyKey), PartyBucket> partyAcc)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Destination, DocumentType, ReconciliationStatus, ReverseCharge,
                   SupplierGstin, SupplierName,
                   COALESCE(NULLIF(TRIM(DocumentDate), ''), GstDate) AS EffectiveDate,
                   DocumentValue, Rate, TaxableValue, Igst, Cgst, Sgst, Cess,
                   COALESCE(DifferenceTaxableValue, 0), COALESCE(DifferenceIgst, 0),
                   COALESCE(DifferenceCgst, 0), COALESCE(DifferenceSgst, 0)
            FROM PurchaseRecords
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);

        var stats = new PurchaseBranchStats();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var dest = r.IsDBNull(0) ? string.Empty : r.GetString(0);
            var docType = r.IsDBNull(1) ? string.Empty : r.GetString(1);
            var recon = r.IsDBNull(2) ? string.Empty : r.GetString(2);
            var rcm = r.IsDBNull(3) ? string.Empty : r.GetString(3);
            var supGstin = r.IsDBNull(4) ? string.Empty : r.GetString(4).Trim();
            var supName = r.IsDBNull(5) ? string.Empty : r.GetString(5).Trim();
            var rawDate = r.IsDBNull(6) ? string.Empty : r.GetString(6);
            var docVal = ReadDecimal(r, 7);
            var rate = NormalizeRate(ReadDecimal(r, 8));
            var taxable = ReadDecimal(r, 9);
            var igst = ReadDecimal(r, 10);
            var cgst = ReadDecimal(r, 11);
            var sgst = ReadDecimal(r, 12);
            var cess = ReadDecimal(r, 13);
            var diffTaxable = Math.Abs(ReadDecimal(r, 14));
            var diffGst = Math.Abs(ReadDecimal(r, 15)) + Math.Abs(ReadDecimal(r, 16)) + Math.Abs(ReadDecimal(r, 17));

            var isDebitNote = dest.Equals("Debit Note", StringComparison.OrdinalIgnoreCase) ||
                              docType.Contains("Debit Note", StringComparison.OrdinalIgnoreCase);
            var sign = isDebitNote ? -1m : 1m;

            stats.TotalRows++;
            if (isDebitNote) stats.DebitNoteCount++;
            stats.Taxable += sign * taxable;
            stats.Value += sign * docVal;
            stats.Igst += sign * igst;
            stats.Cgst += sign * cgst;
            stats.Sgst += sign * sgst;
            stats.Cess += sign * cess;

            var rowGst = sign * (igst + cgst + sgst + cess);
            if (rcm.Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
                rcm.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                rcm.Equals("True", StringComparison.OrdinalIgnoreCase) ||
                dest.Contains("RCM", StringComparison.OrdinalIgnoreCase))
            {
                stats.RcmCount++;
                stats.RcmGst += Math.Abs(rowGst);
            }

            if (recon.Contains("Mismatch", StringComparison.OrdinalIgnoreCase) ||
                recon.Contains("Diff", StringComparison.OrdinalIgnoreCase) ||
                recon.Contains("Missing", StringComparison.OrdinalIgnoreCase) ||
                diffTaxable > 1m || diffGst > 1m)
            {
                stats.MismatchCount++;
            }

            if (TryExtractYearMonth(rawDate, out var pk))
            {
                var mb = GetOrAddMonthly(monthlyAcc, scopeId, pk);
                mb.PurchaseCount++;
                mb.PurchaseTaxable += sign * taxable;
                mb.PurchaseGst += rowGst;
                mb.PurchaseValue += sign * docVal;
            }

            var sb = GetOrAddSlab(slabAcc, scopeId, rate);
            sb.PurchaseCount++;
            sb.PurchaseTaxable += sign * taxable;
            sb.PurchaseGst += rowGst;

            if (!string.IsNullOrWhiteSpace(supName) || !string.IsNullOrWhiteSpace(supGstin))
            {
                var displayName = !string.IsNullOrWhiteSpace(supName) ? supName : supGstin;
                var pkParty = NormalizePartyKey(displayName, supGstin);
                var pb = GetOrAddParty(partyAcc, "Supplier", scopeId, pkParty, displayName, supGstin, branchName);
                pb.InvoiceCount++;
                pb.TaxableValue += sign * taxable;
                pb.TotalGst += rowGst;
                pb.TotalValue += sign * docVal;
            }
        }
        return stats;
    }

    private static BankBranchStats ReadBankBranchStats(
        SqliteConnection db, long clientId, string fy, string scopeId,
        bool hasBankAccounts, bool hasBankTxns,
        Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket> monthlyAcc)
    {
        var stats = new BankBranchStats();
        if (hasBankAccounts)
        {
            using var accCmd = db.CreateCommand();
            accCmd.CommandText = "SELECT COUNT(*) FROM BankAccounts WHERE ClientId=$C AND FinancialYear=$FY COLLATE NOCASE;";
            accCmd.Parameters.AddWithValue("$C", clientId);
            accCmd.Parameters.AddWithValue("$FY", fy);
            stats.AccountCount = Convert.ToInt32(accCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (!hasBankTxns) return stats;

        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT TransactionDate, Debit, Credit, LedgerName, MappingStatus
            FROM BankTransactions
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE
              AND COALESCE(RecordStatus, 'Active') <> 'Deleted';
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var rawDate = r.IsDBNull(0) ? string.Empty : r.GetString(0);
            var debit = ReadDecimal(r, 1);
            var credit = ReadDecimal(r, 2);
            var ledgerName = r.IsDBNull(3) ? string.Empty : r.GetString(3).Trim();
            var mappingStatus = r.IsDBNull(4) ? string.Empty : r.GetString(4).Trim();

            stats.TxnCount++;
            stats.Debit += debit;
            stats.Credit += credit;
            if (string.IsNullOrWhiteSpace(ledgerName) ||
                mappingStatus.Contains("Required", StringComparison.OrdinalIgnoreCase) ||
                mappingStatus.Contains("Pending", StringComparison.OrdinalIgnoreCase))
            {
                stats.PendingMappingCount++;
            }

            if (TryExtractYearMonth(rawDate, out var pk))
            {
                var mb = GetOrAddMonthly(monthlyAcc, scopeId, pk);
                mb.BankReceipts += credit;
                mb.BankPayments += debit;
            }
        }
        return stats;
    }

    private static CashBranchStats ReadCashBranchStats(
        SqliteConnection db, long clientId, string fy, string scopeId,
        Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket> monthlyAcc)
    {
        var stats = new CashBranchStats();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EntryDate, Debit, Credit, Status
            FROM CashEntries
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var rawDate = r.IsDBNull(0) ? string.Empty : r.GetString(0);
            var debit = ReadDecimal(r, 1);
            var credit = ReadDecimal(r, 2);
            var status = r.IsDBNull(3) ? string.Empty : r.GetString(3);

            stats.Count++;
            stats.Debit += debit;
            stats.Credit += credit;
            if (status.Contains("Review", StringComparison.OrdinalIgnoreCase) ||
                status.Contains("Pending", StringComparison.OrdinalIgnoreCase))
            {
                stats.PendingCount++;
            }

            if (TryExtractYearMonth(rawDate, out var pk))
            {
                var mb = GetOrAddMonthly(monthlyAcc, scopeId, pk);
                mb.CashInflow += debit;
                mb.CashOutflow += credit;
            }
        }
        return stats;
    }

    private static JournalBranchStats ReadJournalBranchStats(
        SqliteConnection db, long clientId, string fy, string scopeId,
        bool hasVouchers, bool hasLines,
        Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket> monthlyAcc)
    {
        var stats = new JournalBranchStats();
        if (!hasVouchers) return stats;

        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT VoucherDate, OutputIgst, OutputCgst, OutputSgst, InputIgst, InputCgst, InputSgst
                FROM JournalVouchers
                WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE;
                """;
            cmd.Parameters.AddWithValue("$C", clientId);
            cmd.Parameters.AddWithValue("$FY", fy);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var rawDate = r.IsDBNull(0) ? string.Empty : r.GetString(0);
                stats.Count++;
                stats.OutputGst += ReadDecimal(r, 1) + ReadDecimal(r, 2) + ReadDecimal(r, 3);
                stats.InputGst += ReadDecimal(r, 4) + ReadDecimal(r, 5) + ReadDecimal(r, 6);
                if (TryExtractYearMonth(rawDate, out var pk))
                {
                    var mb = GetOrAddMonthly(monthlyAcc, scopeId, pk);
                    mb.JournalCount++;
                }
            }
        }

        if (hasLines)
        {
            using var drCmd = db.CreateCommand();
            drCmd.CommandText = """
                SELECT COALESCE(SUM(l.Amount), 0)
                FROM JournalLines l
                JOIN JournalVouchers v ON v.Id = l.VoucherId
                WHERE v.ClientId = $C AND v.FinancialYear = $FY COLLATE NOCASE
                  AND UPPER(TRIM(l.DrCr)) = 'DR';
                """;
            drCmd.Parameters.AddWithValue("$C", clientId);
            drCmd.Parameters.AddWithValue("$FY", fy);
            stats.TotalDr = Convert.ToDecimal(drCmd.ExecuteScalar() ?? 0m, CultureInfo.InvariantCulture);
        }

        return stats;
    }

    private static Gstr3bBranchStats ReadGstr3bBranchStats(SqliteConnection db, long clientId, string fy)
    {
        var stats = new Gstr3bBranchStats();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT PeriodKey, OutwardTaxable, OutwardIgst, OutwardCgst, OutwardSgst, OutwardCess,
                   NetItcIgst, NetItcCgst, NetItcSgst, NetItcCess
            FROM Gstr3bReturns
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);
        var periods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var pk = r.IsDBNull(0) ? string.Empty : r.GetString(0).Trim();
            if (!string.IsNullOrEmpty(pk)) periods.Add(pk);
            stats.OutwardTaxable += ReadDecimal(r, 1);
            stats.OutwardGst += ReadDecimal(r, 2) + ReadDecimal(r, 3) + ReadDecimal(r, 4) + ReadDecimal(r, 5);
            stats.NetItc += ReadDecimal(r, 6) + ReadDecimal(r, 7) + ReadDecimal(r, 8) + ReadDecimal(r, 9);
        }
        stats.FiledPeriods = periods.Count;
        return stats;
    }

    private static GstReconBranchStats ReadGstReconBranchStats(SqliteConnection db, long clientId, string fy)
    {
        var stats = new GstReconBranchStats();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Status
            FROM GstReconciliation
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var status = r.IsDBNull(0) ? string.Empty : r.GetString(0).Trim();
            if (string.IsNullOrEmpty(status)) continue;
            if (status.Contains("Match", StringComparison.OrdinalIgnoreCase) &&
                !status.Contains("Mismatch", StringComparison.OrdinalIgnoreCase))
                stats.MatchedPeriods++;
            else
                stats.ReviewPeriods++;
        }
        return stats;
    }

    private static int ReadBranchOpenActions(
        SqliteConnection db, long clientId, string fy, string scopeId, string branchName, string gstin,
        List<ConsolidatedExceptionReportRow> exceptions)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Module, ActionType, Title, Detail, Status
            FROM ActionRequired
            WHERE ClientId = $C AND FinancialYear = $FY COLLATE NOCASE
              AND Status = 'Open' COLLATE NOCASE
            ORDER BY UpdatedUtc DESC, Id DESC
            LIMIT 40;
            """;
        cmd.Parameters.AddWithValue("$C", clientId);
        cmd.Parameters.AddWithValue("$FY", fy);

        var count = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            count++;
            var module = r.IsDBNull(0) ? "Action" : r.GetString(0);
            var actionType = r.IsDBNull(1) ? string.Empty : r.GetString(1);
            var title = r.IsDBNull(2) ? actionType : r.GetString(2);
            var detail = r.IsDBNull(3) ? string.Empty : r.GetString(3);
            var status = r.IsDBNull(4) ? "Open" : r.GetString(4);
            var severity = actionType.Contains("Mismatch", StringComparison.OrdinalIgnoreCase) ||
                           actionType.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                           module.Equals("GST", StringComparison.OrdinalIgnoreCase)
                ? "High"
                : "Medium";

            exceptions.Add(new ConsolidatedExceptionReportRow(
                clientId, scopeId, branchName, gstin, module, severity,
                string.IsNullOrWhiteSpace(title) ? actionType : title,
                detail, status));
        }
        return count;
    }

    private static bool TableExists(SqliteConnection db, string tableName)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$N LIMIT 1;";
        cmd.Parameters.AddWithValue("$N", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static decimal ReadDecimal(SqliteDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) ? 0m : Convert.ToDecimal(r.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static decimal NormalizeRate(decimal rate) =>
        rate <= 0m ? 0m : Math.Round(rate, 2, MidpointRounding.AwayFromZero);

    private static string FormatRateLabel(decimal rate) =>
        rate == Math.Truncate(rate)
            ? $"{rate.ToString("0", CultureInfo.InvariantCulture)}%"
            : $"{rate.ToString("0.##", CultureInfo.InvariantCulture)}%";

    private static IReadOnlyList<string> BuildFinancialYearPeriodKeys(string financialYear)
    {
        var digits = new string(financialYear.Where(char.IsDigit).ToArray());
        var startYear = digits.Length >= 4 && int.TryParse(digits[..4], out var parsedYear) && parsedYear is >= 2000 and <= 2100
            ? parsedYear
            : DateTime.Today.Month >= 4 ? DateTime.Today.Year : DateTime.Today.Year - 1;
        var keys = new List<string>(12);
        for (var i = 0; i < 12; i++)
        {
            var month = ((3 + i) % 12) + 1;
            var year = month >= 4 ? startYear : startYear + 1;
            keys.Add($"{year:0000}-{month:00}");
        }
        return keys;
    }

    private static (string MonthLabel, string ShortMonth) FormatPeriodLabels(string periodKey)
    {
        if (periodKey.Length == 7 &&
            int.TryParse(periodKey[..4], out var y) &&
            int.TryParse(periodKey[5..7], out var m) &&
            m is >= 1 and <= 12)
        {
            var dt = new DateTime(y, m, 1);
            return (dt.ToString("MMM yyyy", CultureInfo.InvariantCulture), dt.ToString("MMM", CultureInfo.InvariantCulture));
        }
        return (periodKey, periodKey);
    }

    private static bool TryExtractYearMonth(string rawDate, out string periodKey)
    {
        periodKey = string.Empty;
        if (string.IsNullOrWhiteSpace(rawDate)) return false;
        var trimmed = rawDate.Trim();
        var tIdx = trimmed.IndexOf('T');
        if (tIdx > 0) trimmed = trimmed[..tIdx];
        var spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx > 0) trimmed = trimmed[..spaceIdx];

        if (trimmed.Length >= 7 && char.IsDigit(trimmed[0]) && char.IsDigit(trimmed[1]) &&
            char.IsDigit(trimmed[2]) && char.IsDigit(trimmed[3]) && trimmed[4] is '-' or '/')
        {
            if (int.TryParse(trimmed[..4], out var y) &&
                int.TryParse(trimmed.AsSpan(5, 2), out var m) &&
                y is >= 2000 and <= 2100 && m is >= 1 and <= 12)
            {
                periodKey = $"{y:0000}-{m:00}";
                return true;
            }
        }

        string[] formats =
        [
            "dd-MM-yyyy", "dd/MM/yyyy", "dd.MM.yyyy",
            "d-M-yyyy", "d/M/yyyy", "d.M.yyyy",
            "yyyy-MM-dd", "yyyy/MM/dd",
            "dd-MMM-yyyy", "dd-MMM-yy"
        ];
        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            periodKey = $"{exact.Year:0000}-{exact.Month:00}";
            return true;
        }
        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            periodKey = $"{parsed.Year:0000}-{parsed.Month:00}";
            return true;
        }
        return false;
    }

    private static MonthlyBucket GetOrAddMonthly(Dictionary<(string ScopeId, string PeriodKey), MonthlyBucket> map, string scopeId, string pk)
    {
        if (!map.TryGetValue((scopeId, pk), out var b))
        {
            b = new MonthlyBucket();
            map[(scopeId, pk)] = b;
        }
        return b;
    }

    private static SlabBucket GetOrAddSlab(Dictionary<(string ScopeId, decimal Rate), SlabBucket> map, string scopeId, decimal rate)
    {
        if (!map.TryGetValue((scopeId, rate), out var b))
        {
            b = new SlabBucket();
            map[(scopeId, rate)] = b;
        }
        return b;
    }

    private static PartyBucket GetOrAddParty(
        Dictionary<(string Category, string ScopeId, string PartyKey), PartyBucket> map,
        string category, string scopeId, string partyKey,
        string partyName, string partyGstin, string branchName)
    {
        if (!map.TryGetValue((category, scopeId, partyKey), out var b))
        {
            b = new PartyBucket(category, scopeId, branchName, partyName, partyGstin);
            map[(category, scopeId, partyKey)] = b;
        }
        else
        {
            if (b.PartyName.Length < partyName.Length && !partyName.Equals(partyGstin, StringComparison.OrdinalIgnoreCase))
                b.PartyName = partyName;
            if (string.IsNullOrEmpty(b.PartyGstin) && !string.IsNullOrEmpty(partyGstin))
                b.PartyGstin = partyGstin;
        }
        return b;
    }

    private sealed record BranchMeta(long ClientId, string ScopeId, string Name, string Gstin, string State);

    private sealed class SalesBranchStats
    {
        public static readonly SalesBranchStats Empty = new();
        public int TotalRows;
        public int CreditNoteCount;
        public decimal Taxable;
        public decimal Value;
        public decimal Igst;
        public decimal Cgst;
        public decimal Sgst;
        public decimal Cess;
    }

    private sealed class PurchaseBranchStats
    {
        public static readonly PurchaseBranchStats Empty = new();
        public int TotalRows;
        public int DebitNoteCount;
        public decimal Taxable;
        public decimal Value;
        public decimal Igst;
        public decimal Cgst;
        public decimal Sgst;
        public decimal Cess;
        public int RcmCount;
        public decimal RcmGst;
        public int MismatchCount;
    }

    private sealed class BankBranchStats
    {
        public int AccountCount;
        public int TxnCount;
        public decimal Debit;
        public decimal Credit;
        public int PendingMappingCount;
    }

    private sealed class CashBranchStats
    {
        public static readonly CashBranchStats Empty = new();
        public int Count;
        public decimal Debit;
        public decimal Credit;
        public int PendingCount;
    }

    private sealed class JournalBranchStats
    {
        public int Count;
        public decimal TotalDr;
        public decimal OutputGst;
        public decimal InputGst;
    }

    private sealed class Gstr3bBranchStats
    {
        public static readonly Gstr3bBranchStats Empty = new();
        public int FiledPeriods;
        public decimal OutwardTaxable;
        public decimal OutwardGst;
        public decimal NetItc;
    }

    private sealed class GstReconBranchStats
    {
        public static readonly GstReconBranchStats Empty = new();
        public int MatchedPeriods;
        public int ReviewPeriods;
    }

    private sealed class MonthlyBucket
    {
        public int SalesCount;
        public decimal SalesTaxable;
        public decimal SalesGst;
        public decimal SalesValue;
        public int PurchaseCount;
        public decimal PurchaseTaxable;
        public decimal PurchaseGst;
        public decimal PurchaseValue;
        public decimal BankReceipts;
        public decimal BankPayments;
        public decimal CashInflow;
        public decimal CashOutflow;
        public int JournalCount;
    }

    private sealed class SlabBucket
    {
        public int SalesCount;
        public decimal SalesTaxable;
        public decimal SalesGst;
        public int PurchaseCount;
        public decimal PurchaseTaxable;
        public decimal PurchaseGst;
    }

    private sealed class PartyBucket(string category, string scopeId, string branchName, string partyName, string partyGstin)
    {
        public string Category { get; } = category;
        public string ScopeId { get; } = scopeId;
        public string BranchName { get; } = branchName;
        public string PartyName { get; set; } = partyName;
        public string PartyGstin { get; set; } = partyGstin;
        public int InvoiceCount;
        public decimal TaxableValue;
        public decimal TotalGst;
        public decimal TotalValue;
    }
}

public static class ConsolidatedMoneyFormat
{
    private static readonly CultureInfo InCulture = CultureInfo.GetCultureInfo("en-IN");

    public static string Currency(decimal value)
    {
        var rounded = Math.Round(value, 0, MidpointRounding.AwayFromZero);
        if (rounded < 0m)
            return $"-₹{Math.Abs(rounded).ToString("#,##0", InCulture)}";
        return $"₹{rounded.ToString("#,##0", InCulture)}";
    }

    public static string CurrencyWithPaise(decimal value)
    {
        if (value < 0m)
            return $"-₹{Math.Abs(value).ToString("#,##0.00", InCulture)}";
        return $"₹{value.ToString("#,##0.00", InCulture)}";
    }
}

public sealed record BranchLedgerReadbackRow(
    long ClientId, string ScopeId, string Name, bool IsLegacyUnassigned,
    int? Sales, int? Purchases, int? Banking, int? Cash, int? Journals)
{
    public bool HasAnyRecords => (Sales ?? 0) + (Purchases ?? 0) + (Banking ?? 0) +
                                 (Cash ?? 0) + (Journals ?? 0) > 0;
    public string SalesDisplay => Sales?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string PurchaseDisplay => Purchases?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string BankDisplay => Banking?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string CashDisplay => Cash?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string JournalDisplay => Journals?.ToString(CultureInfo.InvariantCulture) ?? "—";
}

public sealed record ConsolidatedBranchReadback(
    long ParentClientId, string FinancialYear,
    IReadOnlyList<BranchLedgerReadbackRow> Branches, string Warning);

public sealed record ConsolidatedBranchDetailRow(
    long ClientId, string ScopeId, string Name, string Gstin, string State,
    int SalesCount, int SalesCreditNoteCount, decimal SalesTaxable, decimal SalesValue,
    decimal SalesIgst, decimal SalesCgst, decimal SalesSgst, decimal SalesCess, decimal SalesTotalGst,
    int PurchaseCount, int PurchaseDebitNoteCount, decimal PurchaseTaxable, decimal PurchaseValue,
    decimal PurchaseIgst, decimal PurchaseCgst, decimal PurchaseSgst, decimal PurchaseCess, decimal PurchaseTotalGst,
    int PurchaseRcmCount, decimal PurchaseRcmGst, int PurchaseMismatchCount,
    decimal EstimatedGrossMargin, decimal NetGstLiability,
    int BankAccountCount, int BankTxnCount, decimal BankTotalCredit, decimal BankTotalDebit, decimal BankNetFlow, int BankPendingMappingCount,
    int CashCount, decimal CashTotalDebit, decimal CashTotalCredit, decimal CashNetFlow, int CashPendingCount,
    int JournalCount, decimal JournalTotalDr, decimal JournalOutputGst, decimal JournalInputGst,
    int Gstr3bFiledPeriods, decimal Gstr3bOutwardTaxable, decimal Gstr3bOutwardGst, decimal Gstr3bNetItc,
    int GstReconMatchedPeriods, int GstReconReviewPeriods, int OpenActionCount,
    int ReadinessPercent, string HealthState, string HealthLabel)
{
    public string SalesTaxableDisplay => ConsolidatedMoneyFormat.Currency(SalesTaxable);
    public string SalesTotalGstDisplay => ConsolidatedMoneyFormat.Currency(SalesTotalGst);
    public string SalesValueDisplay => ConsolidatedMoneyFormat.Currency(SalesValue);
    public string PurchaseTaxableDisplay => ConsolidatedMoneyFormat.Currency(PurchaseTaxable);
    public string PurchaseTotalGstDisplay => ConsolidatedMoneyFormat.Currency(PurchaseTotalGst);
    public string PurchaseValueDisplay => ConsolidatedMoneyFormat.Currency(PurchaseValue);
    public string MarginDisplay => ConsolidatedMoneyFormat.Currency(EstimatedGrossMargin);
    public string NetGstDisplay => ConsolidatedMoneyFormat.Currency(NetGstLiability);
    public string BankNetFlowDisplay => ConsolidatedMoneyFormat.Currency(BankNetFlow);
    public string CashNetFlowDisplay => ConsolidatedMoneyFormat.Currency(CashNetFlow);
    public string JournalTotalDrDisplay => ConsolidatedMoneyFormat.Currency(JournalTotalDr);
    public string ReadinessDisplay => $"{ReadinessPercent}%";
}

public sealed record ConsolidatedMonthlyReportRow(
    string PeriodKey, string MonthLabel, string ShortMonth,
    int SalesCount, decimal SalesTaxable, decimal SalesGst, decimal SalesValue,
    int PurchaseCount, decimal PurchaseTaxable, decimal PurchaseGst, decimal PurchaseValue,
    decimal NetMargin, decimal NetGst,
    decimal BankReceipts, decimal BankPayments, decimal BankNetFlow,
    decimal CashInflow, decimal CashOutflow, int JournalCount)
{
    public string SalesTaxableDisplay => ConsolidatedMoneyFormat.Currency(SalesTaxable);
    public string SalesGstDisplay => ConsolidatedMoneyFormat.Currency(SalesGst);
    public string PurchaseTaxableDisplay => ConsolidatedMoneyFormat.Currency(PurchaseTaxable);
    public string PurchaseGstDisplay => ConsolidatedMoneyFormat.Currency(PurchaseGst);
    public string NetMarginDisplay => ConsolidatedMoneyFormat.Currency(NetMargin);
    public string NetGstDisplay => ConsolidatedMoneyFormat.Currency(NetGst);
    public string BankReceiptsDisplay => ConsolidatedMoneyFormat.Currency(BankReceipts);
    public string BankPaymentsDisplay => ConsolidatedMoneyFormat.Currency(BankPayments);
    public string BankNetFlowDisplay => ConsolidatedMoneyFormat.Currency(BankNetFlow);
    public string CashNetFlowDisplay => ConsolidatedMoneyFormat.Currency(CashInflow - CashOutflow);
}

public sealed record ConsolidatedBranchMonthlyRow(
    string ScopeId, string PeriodKey,
    int SalesCount, decimal SalesTaxable, decimal SalesGst, decimal SalesValue,
    int PurchaseCount, decimal PurchaseTaxable, decimal PurchaseGst, decimal PurchaseValue,
    decimal BankReceipts, decimal BankPayments,
    decimal CashInflow, decimal CashOutflow, int JournalCount);

public sealed record ConsolidatedGstBranchReportRow(
    long ClientId, string ScopeId, string BranchName, string Gstin, string State,
    decimal BooksSalesTaxable, decimal BooksOutputIgst, decimal BooksOutputCgst, decimal BooksOutputSgst, decimal BooksOutputTotal,
    decimal BooksPurchaseTaxable, decimal BooksInputIgst, decimal BooksInputCgst, decimal BooksInputSgst, decimal BooksInputTotal,
    decimal NetGstPosition,
    int Gstr3bFiledCount, decimal Gstr3bOutwardTaxable, decimal Gstr3bOutwardGst, decimal Gstr3bNetItc,
    decimal OutputVariance, decimal ItcVariance, string ReconStatus)
{
    public string BooksSalesTaxableDisplay => ConsolidatedMoneyFormat.Currency(BooksSalesTaxable);
    public string BooksOutputTotalDisplay => ConsolidatedMoneyFormat.Currency(BooksOutputTotal);
    public string BooksPurchaseTaxableDisplay => ConsolidatedMoneyFormat.Currency(BooksPurchaseTaxable);
    public string BooksInputTotalDisplay => ConsolidatedMoneyFormat.Currency(BooksInputTotal);
    public string NetGstPositionDisplay => ConsolidatedMoneyFormat.Currency(NetGstPosition);
    public string Gstr3bOutwardGstDisplay => ConsolidatedMoneyFormat.Currency(Gstr3bOutwardGst);
    public string Gstr3bNetItcDisplay => ConsolidatedMoneyFormat.Currency(Gstr3bNetItc);
    public string OutputVarianceDisplay => ConsolidatedMoneyFormat.Currency(OutputVariance);
    public string ItcVarianceDisplay => ConsolidatedMoneyFormat.Currency(ItcVariance);
}

public sealed record ConsolidatedGstSlabReportRow(
    string ScopeId, decimal Rate, string RateLabel,
    int SalesCount, decimal SalesTaxable, decimal SalesGst,
    int PurchaseCount, decimal PurchaseTaxable, decimal PurchaseGst,
    decimal NetTaxable, decimal NetGst)
{
    public string SalesTaxableDisplay => ConsolidatedMoneyFormat.Currency(SalesTaxable);
    public string SalesGstDisplay => ConsolidatedMoneyFormat.Currency(SalesGst);
    public string PurchaseTaxableDisplay => ConsolidatedMoneyFormat.Currency(PurchaseTaxable);
    public string PurchaseGstDisplay => ConsolidatedMoneyFormat.Currency(PurchaseGst);
    public string NetTaxableDisplay => ConsolidatedMoneyFormat.Currency(NetTaxable);
    public string NetGstDisplay => ConsolidatedMoneyFormat.Currency(NetGst);
}

public sealed record ConsolidatedTreasuryReportRow(
    long ClientId, string ScopeId, string BranchName, string Gstin,
    int BankAccountCount, int BankTxnCount, decimal BankTotalCredit, decimal BankTotalDebit, decimal BankNetFlow,
    int BankMappedPercent, int BankPendingMappingCount,
    int CashCount, decimal CashTotalDebit, decimal CashTotalCredit, decimal CashNetFlow, int CashPendingCount)
{
    public string BankTotalCreditDisplay => ConsolidatedMoneyFormat.Currency(BankTotalCredit);
    public string BankTotalDebitDisplay => ConsolidatedMoneyFormat.Currency(BankTotalDebit);
    public string BankNetFlowDisplay => ConsolidatedMoneyFormat.Currency(BankNetFlow);
    public string BankMappedDisplay => $"{BankMappedPercent}%";
    public string CashTotalDebitDisplay => ConsolidatedMoneyFormat.Currency(CashTotalDebit);
    public string CashTotalCreditDisplay => ConsolidatedMoneyFormat.Currency(CashTotalCredit);
    public string CashNetFlowDisplay => ConsolidatedMoneyFormat.Currency(CashNetFlow);
}

public sealed record ConsolidatedBranchPartyContribution(
    string Category, string ScopeId, string BranchName, string PartyName, string PartyGstin,
    int InvoiceCount, decimal TaxableValue, decimal TotalGst, decimal TotalValue);

public sealed record ConsolidatedPartyReportRow(
    string Category, string PartyName, string PartyGstin, string BranchSpread, int BranchCount,
    int InvoiceCount, decimal TaxableValue, decimal TotalGst, decimal TotalValue)
{
    public string TaxableValueDisplay => ConsolidatedMoneyFormat.Currency(TaxableValue);
    public string TotalGstDisplay => ConsolidatedMoneyFormat.Currency(TotalGst);
    public string TotalValueDisplay => ConsolidatedMoneyFormat.Currency(TotalValue);
}

public sealed record ConsolidatedExceptionReportRow(
    long ClientId, string ScopeId, string BranchName, string Gstin,
    string Module, string Severity, string Title, string Detail, string Status);

public sealed record ConsolidatedDetailedReport(
    ConsolidatedBranchReadback BaseReadback,
    IReadOnlyList<ConsolidatedBranchDetailRow> BranchDetails,
    IReadOnlyList<ConsolidatedMonthlyReportRow> MonthlyRows,
    IReadOnlyList<ConsolidatedBranchMonthlyRow> BranchMonthlyRows,
    IReadOnlyList<ConsolidatedGstBranchReportRow> GstBranchRows,
    IReadOnlyList<ConsolidatedGstSlabReportRow> GstSlabRows,
    IReadOnlyList<ConsolidatedGstSlabReportRow> BranchGstSlabRows,
    IReadOnlyList<ConsolidatedTreasuryReportRow> TreasuryRows,
    IReadOnlyList<ConsolidatedPartyReportRow> TopParties,
    IReadOnlyList<ConsolidatedBranchPartyContribution> BranchPartyContributions,
    IReadOnlyList<ConsolidatedExceptionReportRow> Exceptions);
