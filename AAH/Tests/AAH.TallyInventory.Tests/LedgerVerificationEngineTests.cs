using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using AccountingAutomationHub.Application.Banking;
using AccountingAutomationHub.Application.Clients;
using AccountingAutomationHub.Application.Journals;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Accounting;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Reconciliation;
using AccountingAutomationHub.Infrastructure.Spreadsheets;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class LedgerVerificationEngineTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("Ledger verification regression: " + message);
    }

    public static void Run()
    {
        TestMultiFormatParsersAndSelfLearningProfiles();
        Console.WriteLine("PASS: Self-learning PDF (SAP VendorMirror + trailing '-' + ODN vs Remarks + SPL GL), Excel .xlsx & CSV parsers verified.");

        TestTallyXmlSplitExtractionAnd3WayEngine();
        Console.WriteLine("PASS: 3-Way Verification Engine (Tally XML split <AMOUNT>, Contra Loops, +-1 Rounding, Cross-Ledger Scan, Monthly Timing, Bridge 0.00) verified.");

        TestDirectVoucherActionNarrationBeingPolicyAndCrossSideGate();
        Console.WriteLine("PASS: Direct Voucher Creator (verbatim narration, 'Being ' per-voucher setting, Dr/Cr natural filter & cross-side gate, whole-period auto-map, Bank remap & Green re-verify) verified.");

        TestFiveSheetWorkbookExport();
        Console.WriteLine("PASS: 5-sheet OpenXML Ledger Verification workbook export verified.");

        TestDocNoTdsTransferFixesAndWholePeriodBatch();
        Console.WriteLine("PASS: DocNo strong-key, strict TDS/PCC/SD matching, 0.05 rounding, MissingInTally, verbatim narration, whole-period batch & TO preservation verified.");

        TestAuditFixesEngineBooksActionsAndExport();
        Console.WriteLine("PASS: Full audit fixes (TRF_TO_SSD, TDS priority, honest OB variance, multi-cluster/Dr-Cr bridge split, counter-ledger sort, Cash remap isolation, SyncToTally, repo deletes, duplicate narration collapse) verified.");

        TestInlineNewLedgerAndDeferredBackgroundSync();
        Console.WriteLine("PASS: Inline new counter ledger creation (explicit Tally group + cross-side gate) and deferred background Tally sync verified.");

        TestHeartbeatAlterIdActiveLinkageAndAutoUpdate();
        Console.WriteLine("PASS: 5-second Tally heartbeat ALTERID progression & active Ledger Verification auto-update linkage verified.");

        TestManualMappingVoucherInspectorAlterDeleteAndTier3Features();
        Console.WriteLine("PASS: Tier 1-3 upgrades (Manual Pass 0 links, Row Resolutions, Voucher Inspector/Alter/Delete/Import, Whole-Client Remap, Multi-Line Split Journal, Detailed Sync Errors, Profile/Rule Inline Edit, Sub-Ledger & Overview Drift) verified.");

        TestHideableAndRearrangeableBlocksAndStatementVsTallyMode();
        Console.WriteLine("PASS: Hideable AAH block (default 2-Way Statement <-> Tally XML mode, SQLite layout persistence & core-block guard, 3-Way toggle parity, and XAML/code-behind placement contracts) verified.");

        TestUploadedCl017RealPdfsIfPresent();
    }

    private sealed class RepoBundle : IDisposable
    {
        public string DbPath { get; }
        public string ConnectionString { get; }
        public SqliteMasterRepository Masters { get; }
        public SqliteTallyRepository Tally { get; }
        public SqliteLedgerVerificationRepository VerificationRepo { get; }
        public IBankingRepository Banking { get; }
        public BankFake BankingState { get; }
        public IJournalRepository Journals { get; }
        public JournalFake JournalState { get; }
        public IPurchaseRecordRepository Purchases { get; }
        public PurchaseFake PurchaseState { get; }
        public ISalesRecordRepository Sales { get; }
        public SalesFake SalesState { get; }
        public IClientPreferenceRepository Preferences { get; }
        public LedgerTotalService LedgerTotals { get; }

        public RepoBundle(long clientId = 17, string fy = "2025-26")
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"AAH-LedgerVerify-{Guid.NewGuid():N}.db");
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = DbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            using (var conn = new SqliteConnection(ConnectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"""
                    CREATE TABLE IF NOT EXISTS Clients(Id INTEGER PRIMARY KEY, ClientCode TEXT DEFAULT '', ClientName TEXT DEFAULT '', FinancialYear TEXT DEFAULT '{fy}');
                    INSERT OR IGNORE INTO Clients(Id, ClientCode, ClientName, FinancialYear) VALUES ({clientId}, 'CL017', 'Demo Hardware Co', '{fy}');
                    """;
                cmd.ExecuteNonQuery();
            }

            Masters = new SqliteMasterRepository(ConnectionString);
            Masters.Initialize();
            Tally = new SqliteTallyRepository(ConnectionString);
            Tally.Initialize();
            VerificationRepo = new SqliteLedgerVerificationRepository(DbPath);
            VerificationRepo.Initialize();

            Banking = DispatchProxy.Create<IBankingRepository, BankFake>();
            BankingState = (BankFake)(object)Banking;
            Journals = DispatchProxy.Create<IJournalRepository, JournalFake>();
            JournalState = (JournalFake)(object)Journals;
            Purchases = DispatchProxy.Create<IPurchaseRecordRepository, PurchaseFake>();
            PurchaseState = (PurchaseFake)(object)Purchases;
            Sales = DispatchProxy.Create<ISalesRecordRepository, SalesFake>();
            SalesState = (SalesFake)(object)Sales;
            Preferences = DispatchProxy.Create<IClientPreferenceRepository, PreferenceFake>();

            LedgerTotals = new LedgerTotalService(Banking, Purchases, Sales, Journals, Masters, Preferences);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(DbPath)) File.Delete(DbPath); } catch { }
        }
    }

    private class BankFake : DispatchProxy
    {
        public List<BankAccountRecord> Accounts { get; } = [];
        public List<BankTransactionRecord> Transactions { get; } = [];
        public List<CashEntryRecord> CashEntries { get; } = [];
        public CashEntrySettings? CashSettings { get; set; }
        public int ApplyLedgerMappingCalls { get; private set; }
        public BankLedgerMapping? LastBankMapping { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(IBankingRepository.GetAccounts)) return Accounts.ToArray();
            if (name == nameof(IBankingRepository.GetTransactions)) return Transactions.Where(t => !t.RecordStatus.Equals("Deleted", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (name == nameof(IBankingRepository.GetCashEntries)) return CashEntries.ToArray();
            if (name == nameof(IBankingRepository.GetCashSettings)) return CashSettings ?? new CashEntrySettings();
            if (name == nameof(IBankingRepository.SaveCashEntry) && args is [CashEntryRecord c])
            {
                if (c.Id == 0)
                {
                    c.Id = CashEntries.Count == 0 ? 1 : CashEntries.Max(x => x.Id) + 1;
                    CashEntries.Add(c);
                }
                else
                {
                    var idx = CashEntries.FindIndex(x => x.Id == c.Id);
                    if (idx >= 0) CashEntries[idx] = c;
                    else CashEntries.Add(c);
                }
                return null;
            }
            if (name == nameof(IBankingRepository.DeleteCashEntry) && args is [long cashId])
            {
                CashEntries.RemoveAll(x => x.Id == cashId);
                return null;
            }
            if (name == nameof(IBankingRepository.SaveTransaction) && args is [BankTransactionRecord savedTx])
            {
                var idx = Transactions.FindIndex(x => x.Id == savedTx.Id);
                if (idx >= 0) Transactions[idx] = savedTx;
                else Transactions.Add(savedTx);
                return null;
            }
            if (name == nameof(IBankingRepository.ApplyLedgerMapping) && args is [long, string, BankLedgerMapping mapping])
            {
                ApplyLedgerMappingCalls++;
                LastBankMapping = mapping;
                var updated = 0;
                foreach (var tx in Transactions.Where(t => mapping.TransactionIds.Contains(t.Id)))
                {
                    tx.LedgerName = mapping.LedgerName;
                    tx.MappingStatus = mapping.Status;
                    updated++;
                }
                return updated;
            }
            return CreateDefaultReturn(targetMethod?.ReturnType);
        }
    }

    private class JournalFake : DispatchProxy
    {
        public List<JournalVoucher> Vouchers { get; } = [];
        private long _nextId = 100;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(IJournalRepository.GetSettings) && args is [long cid, string fy])
                return new JournalGenerationSettings { ClientId = cid, FinancialYear = fy };
            if (name == nameof(IJournalRepository.GetVouchers))
                return Vouchers.ToArray();
            if (name == nameof(IJournalRepository.SaveVoucher) && args is [JournalVoucher v])
            {
                if (v.PersistentId == 0)
                {
                    v.PersistentId = ++_nextId;
                    Vouchers.Add(v);
                }
                else
                {
                    var idx = Vouchers.FindIndex(x => x.PersistentId == v.PersistentId);
                    if (idx >= 0) Vouchers[idx] = v;
                    else Vouchers.Add(v);
                }
                return null;
            }
            if (name == nameof(IJournalRepository.DeleteVoucher) && args is [long jId])
            {
                Vouchers.RemoveAll(x => x.PersistentId == jId);
                return null;
            }
            return CreateDefaultReturn(targetMethod?.ReturnType);
        }
    }

    private class PurchaseFake : DispatchProxy
    {
        public List<PurchaseImportRecord> Records { get; } = [];
        public PurchaseManualImportResult? LastManualResult { get; private set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(IPurchaseRecordRepository.GetRecords)) return Records.ToArray();
            if (name == nameof(IPurchaseRecordRepository.SaveManualImport) && args is [long, string, PurchaseManualImportResult res, ..])
            {
                LastManualResult = res;
                Records.AddRange(res.Records);
                return res.Records.Count;
            }
            if (name == nameof(IPurchaseRecordRepository.DeleteRecords) && args is [long, string, IEnumerable<long> ids])
            {
                var set = ids.ToHashSet();
                return Records.RemoveAll(r => set.Contains(r.PersistentId));
            }
            return CreateDefaultReturn(targetMethod?.ReturnType);
        }
    }

    private class SalesFake : DispatchProxy
    {
        public List<SalesImportRecord> Records { get; } = [];
        public SalesManualImportResult? LastManualResult { get; private set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(ISalesRecordRepository.GetRecords)) return Records.ToArray();
            if (name == nameof(ISalesRecordRepository.SaveManualImport) && args is [long, string, SalesManualImportResult res, ..])
            {
                LastManualResult = res;
                Records.AddRange(res.Records);
                return res.Records.Count;
            }
            return CreateDefaultReturn(targetMethod?.ReturnType);
        }
    }

    private class PreferenceFake : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            CreateDefaultReturn(targetMethod?.ReturnType);
    }

    private static object? CreateDefaultReturn(Type? returnType)
    {
        if (returnType is null || returnType == typeof(void)) return null;
        if (returnType == typeof(string)) return string.Empty;
        if (returnType.IsValueType) return Activator.CreateInstance(returnType);
        if (returnType.IsGenericType)
        {
            var gen = returnType.GetGenericTypeDefinition();
            if (gen == typeof(IReadOnlyList<>) || gen == typeof(IEnumerable<>) || gen == typeof(IReadOnlyCollection<>))
                return Array.CreateInstance(returnType.GetGenericArguments()[0], 0);
            if (gen == typeof(IReadOnlySet<>))
                return Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(returnType.GetGenericArguments()[0]));
        }
        return null;
    }

    private static void TestMultiFormatParsersAndSelfLearningProfiles()
    {
        using var env = new RepoBundle();
        var parser = new PartyStatementFormatAnalyzer(repository: env.VerificationRepo);

        // 1. Minimal real tabular PDF mimicking SAP VendorMirror + trailing '-' + 3-dec quantity + wrapped row + SPL GL Security Deposit
        var pdfPath = Path.Combine(Path.GetTempPath(), $"AAH-Stmt-{Guid.NewGuid():N}.pdf");
        var xlsxPath = Path.Combine(Path.GetTempPath(), $"AAH-Stmt-{Guid.NewGuid():N}.xlsx");
        var csvPath = Path.Combine(Path.GetTempPath(), $"AAH-Stmt-{Guid.NewGuid():N}.csv");

        try
        {
            WriteMinimalPdf(pdfPath,
            [
                "Shree Cement Limited",
                "GSTIN: 29AABCS1234E1Z5",
                "Opening Balance : 95,608.77 (DR)",
                "Date       Type   DocNo      ODN             Qty     Remarks                            Debit      Credit      Balance",
                "10.04.2025 DZ     14000010   UTR1001         0.000   Payment Received RTGS                         20,000.00    75,608.77",
                "15.04.2025 RE     51000022   KA2502085141    10.000  Cement Bag Purchase Tax Inv        57,411.04              133,019.81",
                "20.04.2025 DG     17000033   CD2501          0.000   CD Aug 25 -KA2502085141                       1,200.00   131,819.81",
                "25.04.2025 DZ     14000044   PAY99           0.000   Excess Advance RTGS                          190,017.54    58,197.73-",
                "Total Debit : 57,411.04  Total Credit : 211,217.54  Closing Balance : 58,197.73-",
                "SPL GL Ind. Sec. Deposit",
                "Security Balance : 75,000.00-"
            ]);

            var pdfStmt = parser.ParseAsync(pdfPath).GetAwaiter().GetResult();
            Check(pdfStmt.Lines.Count == 4, $"Expected 4 lines in synthetic PDF, got {pdfStmt.Lines.Count}");
            Check(Math.Abs(pdfStmt.OpeningBalanceSigned - (-95608.77m)) < 0.05m, $"Opening should be -95608.77 Cr, got {pdfStmt.OpeningBalanceSigned}");
            Check(Math.Abs(pdfStmt.ClosingBalanceSigned - 58197.73m) < 0.05m, $"Closing with trailing '-' in VendorMirror should be +58197.73 Dr, got {pdfStmt.ClosingBalanceSigned}");
            Check(pdfStmt.SecurityDepositAmount == 75000m, $"Expected Security Deposit 75000 from SPL GL section, got {pdfStmt.SecurityDepositAmount}");
            Check(pdfStmt.Lines[1].OdnOrTaxDocNo == "KA2502085141" && !pdfStmt.Lines[2].OdnOrTaxDocNo.Contains("KA2502085141", StringComparison.OrdinalIgnoreCase),
                $"Strict ODN isolation failed (Remarks ODN must not leak into OdnOrTaxDocNo): L1='{pdfStmt.Lines[1].OdnOrTaxDocNo}', L2='{pdfStmt.Lines[2].OdnOrTaxDocNo}'");

            // Confirm learned FormatProfile persisted & re-hits on 2nd parse
            var pdfStmt2 = parser.ParseAsync(pdfPath).GetAwaiter().GetResult();
            var savedProfiles = env.VerificationRepo.GetFormatProfiles();
            Check(savedProfiles.Count >= 1 && pdfStmt2.FormatProfile.ConfirmedUseCount >= 2,
                $"Expected learned format profile persistence with ConfirmedUseCount>=2, got {pdfStmt2.FormatProfile.ConfirmedUseCount}");

            // 2. Excel .xlsx parsing
            WriteSimpleXlsx(xlsxPath,
            [
                ["Party Statement - VendorMirror"],
                ["Opening Balance", "", "", "", "", "-1000.00"],
                ["Date", "Type", "ODN", "Particulars", "Debit", "Credit", "Balance"],
                ["2025-05-01", "INV", "INV-101", "Supply of Steel", "5000.00", "", "4000.00"],
                ["2025-05-05", "PMT", "UTR-505", "NEFT Payment", "", "2500.00", "1500.00"],
                ["Closing Balance", "", "", "", "", "1500.00"]
            ]);
            var xlsxStmt = parser.ParseAsync(xlsxPath).GetAwaiter().GetResult();
            Check(xlsxStmt.Lines.Count == 2 && xlsxStmt.Lines[0].OdnOrTaxDocNo == "INV-101",
                $"Excel .xlsx parse failed: lines={xlsxStmt.Lines.Count}");

            // 3. CSV parsing
            File.WriteAllText(csvPath,
                "Date,Voucher Type,Ref No,Particulars,Debit,Credit,Balance\n" +
                "01.06.2025,Invoice,DOC-900,Goods Purchase,3000.00,0.00,3000.00\n" +
                "10.06.2025,Receipt,UTR-901,Bank Paid,0.00,3000.00,0.00\n",
                Encoding.UTF8);
            var csvStmt = parser.ParseAsync(csvPath, perspectiveOverride: StatementPerspective.DirectBooks).GetAwaiter().GetResult();
            Check(csvStmt.Lines.Count == 2 && csvStmt.Lines[0].BookDebit == 3000m && csvStmt.Lines[1].BookCredit == 3000m,
                "CSV DirectBooks parse failed.");
        }
        finally
        {
            foreach (var f in new[] { pdfPath, xlsxPath, csvPath })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    private static void TestTallyXmlSplitExtractionAnd3WayEngine()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "JSW Cement Ltd";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group", Source = "Live Tally", TallyMasterId = "10" },
            new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "11" },
            new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "12" },
            new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "13" },
            new MasterRecord { Name = "Deposits (Asset)", Parent = "Current Assets", Type = "Group", Source = "Live Tally", TallyMasterId = "14" },
            new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group", Source = "Live Tally", TallyMasterId = "15" },
            new MasterRecord { Name = "Capital Account", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "16" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = -10000m, Gstin = "29AAACC1234A1Z9", Source = "Live Tally", TallyMasterId = "201" },
            new MasterRecord { Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger", OpeningBalance = 500000m, Source = "Live Tally", TallyMasterId = "202" },
            new MasterRecord { Name = "Drawings", Parent = "Capital Account", Type = "Ledger", Source = "Live Tally", TallyMasterId = "203" },
            new MasterRecord { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "204" },
            new MasterRecord { Name = "Discount Received", Parent = "Indirect Incomes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "205" },
            new MasterRecord { Name = "JSW Security Deposit", Parent = "Deposits (Asset)", Type = "Ledger", OpeningBalance = 75000m, Source = "Live Tally", TallyMasterId = "206" },
            new MasterRecord { Name = "Round Off", Parent = "Indirect Expenses", Type = "Ledger", Source = "Live Tally", TallyMasterId = "207" }
        ], markUserEdited: false);

        // Link Tally company & seed multi-split Payment MasterId 7968 (-12000 + -1000 = 13000 Dr) and Multi-Party Journal #29 (+1094)
        var company = new TallyCompanyInfo
        {
            CompanyKey = "DEMO-CO-17",
            Name = "Demo Hardware Co",
            FinancialYear = fy
        };
        env.Tally.ConfirmLink(cid, company);

        env.BankingState.Accounts.Add(new BankAccountRecord
        {
            Id = 1, ClientId = cid, FinancialYear = fy, BankName = "HDFC Bank", AccountType = "Current", LedgerName = "HDFC Bank"
        });
        env.BankingState.Transactions.AddRange(
        [
            new BankTransactionRecord
            {
                Id = 501, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
                Mode = "Payment", LedgerName = party, MappingStatus = "Mapped",
                TransactionDate = new DateTime(2025, 4, 15), ReferenceNumber = "UTR7968",
                Narration = "NEFT JSW Cement", Debit = 13000m, RecordStatus = "Active"
            },
            // Cross-Ledger Misclassification: ₹5,000 paid to JSW mapped mistakenly to Drawings
            new BankTransactionRecord
            {
                Id = 502, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
                Mode = "Payment", LedgerName = "Drawings", MappingStatus = "Mapped",
                TransactionDate = new DateTime(2025, 5, 10), ReferenceNumber = "UTR-MISS-502",
                Narration = "JSW RTGS PAID", Debit = 5000m, RecordStatus = "Active"
            }
        ]);

        // Purchase with 1.00 rounding difference vs statement
        env.PurchaseState.Records.Add(new PurchaseImportRecord
        {
            PersistentId = 1, SupplierName = party, SupplierGstin = "29AAACC1234A1Z9", DocumentType = "Invoice",
            DocumentNumber = "KA2501001", DocumentDate = new DateTime(2025, 4, 10), GstDate = new DateTime(2025, 4, 10),
            TaxableValue = 18000m, Igst = 0m, Cgst = 0m, Sgst = 0m, DocumentValue = 18000m,
            PurchaseLedger = "Purchase @18%", Destination = "Purchase", ReconciliationStatus = "Matched"
        });

        // Multi-party Journal in AAH (cr 1094 -> match Tally #29)
        env.JournalState.Vouchers.Add(new JournalVoucher
        {
            PersistentId = 801, ClientId = cid, FinancialYear = fy, VoucherType = "Journal", VoucherNumber = "JV-29",
            VoucherDate = new DateTime(2025, 4, 20), Narration = "Debit/Credit Adj",
            Lines =
            [
                new JournalLine { LineNumber = 1, LedgerName = party, DrCr = "Cr", Amount = 1094m },
                new JournalLine { LineNumber = 2, LedgerName = "Round Off", DrCr = "Cr", Amount = 406m },
                new JournalLine { LineNumber = 3, LedgerName = "Purchase @18%", DrCr = "Dr", Amount = 1500m }
            ]
        });

        // Seed Tally XML index & OriginalXml authority
        var splitPayXml =
            "<VOUCHER><VOUCHERNUMBER>7968</VOUCHERNUMBER><VOUCHERTYPENAME>Payment</VOUCHERTYPENAME>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>-12000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>-1000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>HDFC Bank</LEDGERNAME><AMOUNT>13000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        var purXml =
            "<VOUCHER><VOUCHERNUMBER>KA2501001</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>18000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-18000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        var jvXml =
            "<VOUCHER><VOUCHERNUMBER>29</VOUCHERNUMBER><VOUCHERTYPENAME>Journal</VOUCHERTYPENAME>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>1094.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Round Off</LEDGERNAME><AMOUNT>406.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-1500.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";

        env.Tally.UpsertVoucherIndexRecords(company.CompanyKey, fy,
        [
            new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "7968", Guid = "G7968", VoucherDate = new DateTime(2025, 4, 15), VoucherType = "Payment", VoucherNumber = "7968", Reference = "UTR7968", PartyLedger = party, DebitLedgers = party, CreditLedgers = "HDFC Bank", Amount = 13000m, Narration = "NEFT JSW Cement" },
            new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "7969", Guid = "G7969", VoucherDate = new DateTime(2025, 4, 10), VoucherType = "Purchase", VoucherNumber = "KA2501001", Reference = "KA2501001", PartyLedger = party, DebitLedgers = "Purchase @18%", CreditLedgers = party, Amount = 18000m, Narration = "Cement Purchase" },
            new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "8425", Guid = "G8425", VoucherDate = new DateTime(2025, 4, 20), VoucherType = "Journal", VoucherNumber = "29", PartyLedger = party, DebitLedgers = "Purchase @18%", CreditLedgers = $"{party}, Round Off", Amount = 1500m, Narration = "Debit/Credit Adj" }
        ]);
        env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
        [
            new TallyVoucherXmlSnapshot("7968", "G7968", "Payment", new DateTime(2025, 4, 15), splitPayXml),
            new TallyVoucherXmlSnapshot("7969", "G7969", "Purchase", new DateTime(2025, 4, 10), purXml),
            new TallyVoucherXmlSnapshot("8425", "G8425", "Journal", new DateTime(2025, 4, 20), jvXml)
        ]);

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);

        Check(snap.TallyEntries.Any(t => t.MasterId == "7968" && t.Debit == 13000m), "Tally split <AMOUNT> -12000 + -1000 must sum to 13000 Dr.");
        Check(snap.TallyEntries.Any(t => t.MasterId == "8425" && t.Credit == 1094m), "Tally multi-party Journal #29 must extract JSW 1094 Cr only (not 1500 total).");
        Check(snap.SecurityDepositAssetBalance == 75000m, "Security Deposit Asset cross-check must pick up 75,000 balance.");
        Check(snap.OtherLedgerPaymentsAndReceipts.Any(o => o.MappedLedgerName == "Drawings" && o.Debit == 5000m),
            "Cross-ledger scan source must expose other ledger bank payments.");

        var statement = new ParsedPartyStatement
        {
            FileName = "JSW_Stmt.csv",
            SourceFormat = "CSV",
            PartyName = party,
            Perspective = StatementPerspective.VendorMirror,
            OpeningBalanceSigned = -10000m, // Cr
            ClosingBalanceSigned = -8595m, // -10000 -18001 +13000 -1094 +5000 +1500 -0 (contra 0) = -9595 -> let's compute exact!
            Lines =
            [
                // Inv KA2501001 (with +1.00 rounding diff vs books 18000!)
                new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 4, 12), StatementType = "RE", OdnOrTaxDocNo = "KA2501001", Particulars = "Cement Inv KA2501001", BookCredit = 18001m, StatementDebit = 18001m, StatementRunningBalance = -28001m },
                // Split Payment 13,000
                new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 4, 15), StatementType = "DZ", PaymentRef = "UTR7968", Particulars = "RTGS Receipt UTR7968", BookDebit = 13000m, StatementCredit = 13000m, StatementRunningBalance = -15001m },
                // Journal #29 1,094
                new ParsedStatementLine { LineNumber = 3, Date = new DateTime(2025, 4, 21), StatementType = "DR", DocNo = "JV29", Particulars = "Debit Note Adj", BookCredit = 1094m, StatementDebit = 1094m, StatementRunningBalance = -16095m },
                // Contra self-cancelling Parked A/C pair (+25000 / -25000 = 0 net)
                new ParsedStatementLine { LineNumber = 4, Date = new DateTime(2025, 4, 25), StatementType = "AB", DocNo = "PK1", Particulars = "Parked A/C Hold", BookCredit = 25000m, StatementDebit = 25000m, StatementRunningBalance = -41095m },
                new ParsedStatementLine { LineNumber = 5, Date = new DateTime(2025, 4, 28), StatementType = "AB", DocNo = "PK2", Particulars = "Parked A/C Release", BookDebit = 25000m, StatementCredit = 25000m, StatementRunningBalance = -16095m },
                // Cross-ledger hit in Drawings (5000)
                new ParsedStatementLine { LineNumber = 6, Date = new DateTime(2025, 5, 10), StatementType = "DZ", PaymentRef = "UTR-MISS-502", Particulars = "NEFT Receipt UTR-MISS-502", BookDebit = 5000m, StatementCredit = 5000m, StatementRunningBalance = -11095m },
                // Missing Cash/Commercial Discount in Books (1500)
                new ParsedStatementLine { LineNumber = 7, Date = new DateTime(2025, 5, 20), StatementType = "DG", DocNo = "CD-01", Particulars = "Cash Discount May 25", BookDebit = 1500m, StatementCredit = 1500m, StatementRunningBalance = -9595m }
            ]
        };
        statement.ClosingBalanceSigned = -9595m;

        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);
        var result = engine.Reconcile(statement, snap);

        Check(result.ContraLoopCount == 2, $"Expected 2 Contra loop lines collapsed, got {result.ContraLoopCount}");
        Check(result.MatchedRoundingCount == 1, $"Expected 1 rounding-matched invoice (+-1.00), got {result.MatchedRoundingCount}");
        Check(result.Matched3WayCount >= 2, $"Expected >=2 3-way matched entries, got {result.Matched3WayCount}");
        Check(result.CrossLedgerAlertCount == 1, $"Expected 1 Cross-Ledger Drawings alert, got {result.CrossLedgerAlertCount}");
        Check(result.ActionRequiredCount >= 2, $"Expected Drawings + CD missing items in ActionRequired, got {result.ActionRequiredCount}");
        Check(Math.Abs(result.UnexplainedDifference) < 0.05m,
            $"Waterfall bridge must prove UnexplainedDifference == 0.00 (AAH Closing {result.AahClosingBalance} -> Stmt Closing {result.StatementClosingBalance}), got {result.UnexplainedDifference}");
        Check(result.MonthlyRows.Any(m => m.YearMonth == "2025-04" && Math.Abs(m.StatementDebit + m.StatementCredit) > 0m),
            "Monthly closing breakdown for 2025-04 missing.");
    }

    private static void TestDirectVoucherActionNarrationBeingPolicyAndCrossSideGate()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "Shree Cement Co";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Current Assets", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = -10000m },
            new MasterRecord { Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger" },
            new MasterRecord { Name = "Drawings", Parent = "Capital Account", Type = "Ledger" },
            new MasterRecord { Name = "Discount Received", Parent = "Indirect Incomes", Type = "Ledger" },
            new MasterRecord { Name = "Bank Charges", Parent = "Indirect Expenses", Type = "Ledger" },
            new MasterRecord { Name = "Freight Inward", Parent = "Indirect Expenses", Type = "Ledger" }
        ], markUserEdited: false);

        env.BankingState.Accounts.Add(new BankAccountRecord { Id = 1, ClientId = cid, FinancialYear = fy, BankName = "HDFC Bank", LedgerName = "HDFC Bank" });
        env.BankingState.Transactions.Add(new BankTransactionRecord
        {
            Id = 901, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
            Mode = "Payment", LedgerName = "Drawings", MappingStatus = "Mapped",
            TransactionDate = new DateTime(2025, 6, 5), Narration = "SHREE PAYMENT", Debit = 4000m, RecordStatus = "Active"
        });

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var actionService = new AccountingPartyVoucherActionService(
            bookSource, env.VerificationRepo, env.Journals, env.Banking, env.Purchases, env.Sales, env.Masters, env.LedgerTotals);

        // 1. Dr / Cr Natural-Side Strict Filtering
        var drLedgers = actionService.GetFilteredCounterLedgers(cid, fy, counterIsDebit: true, includeCrossSide: false);
        Check(drLedgers.Any(l => l.Name == "Bank Charges") && !drLedgers.Any(l => l.Name == "Discount Received"),
            "Dr counter filter must include Expenses/Assets and exclude Liabilities/Incomes.");

        var crLedgers = actionService.GetFilteredCounterLedgers(cid, fy, counterIsDebit: false, includeCrossSide: false);
        Check(crLedgers.Any(l => l.Name == "Discount Received") && !crLedgers.Any(l => l.Name == "Bank Charges"),
            "Cr counter filter must include Liabilities/Incomes and exclude Expenses/Assets.");

        // 2. Narration Verbatim Default vs Global 'Being ' Per-Voucher Setting
        var prevPolicy = VoucherBeingPolicyRuntime.Current;
        try
        {
            VoucherBeingPolicyRuntime.Update(new VoucherBeingSettings { Journal = false, Purchase = false });
            Check(VoucherBeingPolicyRuntime.ApplyForNewOrUnbound("CD Aug 25 -KA2502085141", "Journal") == "CD Aug 25 -KA2502085141",
                "Default Journal narration must stay verbatim without adding 'Being '. ");

            // 3. Cross-Wise Confirmation Gate Halts Unconfirmed Cross-Side Mapping
            var crossReq = new DirectVoucherDraftRequest
            {
                ClientId = cid,
                FinancialYear = fy,
                PartyLedgerName = party,
                ActionKind = DirectVoucherActionKind.JournalVoucher,
                VoucherType = "Journal",
                VoucherDate = new DateTime(2025, 7, 1),
                CounterLedgerName = "Discount Received", // Income on Dr! -> Cross-side
                CounterIsDebit = true,
                Amount = 500m,
                Narration = "CD Reversal",
                CrossSideConfirmed = false
            };
            var halted = actionService.ExecuteAsync(crossReq).GetAwaiter().GetResult();
            Check(!halted.Success && halted.RequiresCrossSideConfirmation,
                "Cross-side Dr posting to an Income ledger must halt and request confirmation when CrossSideConfirmed=false.");

            // 4. Whole-Period Propagation + Learned Rule + Toggle Settings 'Being ' for Journal ONLY
            VoucherBeingPolicyRuntime.Update(new VoucherBeingSettings { Journal = true, Payment = false });
            var line1 = new LedgerVerificationLineMatch
            {
                RowKey = "L1", Date = new DateTime(2025, 8, 1),
                Status = LedgerMatchStatus.MissingInBooks,
                NormalizedClusterKey = "CD_AUGUST", OriginalNarration = "CD Aug 25 -KA2502085141",
                StatementLine = new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 8, 1), BookDebit = 1200m, DocNo = "CD-01", Particulars = "CD Aug 25 -KA2502085141" }
            };
            var line2 = new LedgerVerificationLineMatch
            {
                RowKey = "L2", Date = new DateTime(2025, 9, 1),
                Status = LedgerMatchStatus.MissingInBooks,
                NormalizedClusterKey = "CD_AUGUST", OriginalNarration = "CD Sep 25 -KA2502085999",
                StatementLine = new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 9, 1), BookDebit = 800m, DocNo = "CD-02", Particulars = "CD Sep 25 -KA2502085999" }
            };

            var okExec = actionService.ExecuteAsync(new DirectVoucherDraftRequest
            {
                ClientId = cid,
                FinancialYear = fy,
                PartyLedgerName = party,
                VendorGstinOrKey = party,
                ActionKind = DirectVoucherActionKind.JournalVoucher,
                VoucherType = "Journal",
                VoucherDate = line1.Date,
                CounterLedgerName = "Discount Received",
                CounterIsDebit = false, // Party Dr (1200), Discount Received Cr (1200) -> Natural Cr Side!
                Amount = 1200m,
                Narration = "CD Aug 25 -KA2502085141",
                PropagateToRelatedEntries = true,
                ConsolidateBatch = false,
                NormalizedClusterKey = "CD_AUGUST",
                LearnNarrationRule = true,
                TargetLines = [line1, line2]
            }).GetAwaiter().GetResult();

            Check(okExec.Success && okExec.CreatedVoucherCount == 2,
                $"Expected 2 propagated Journal vouchers across FY cluster, got Created={okExec.CreatedVoucherCount}");
            Check(env.JournalState.Vouchers.All(v => v.Narration.StartsWith("Being ", StringComparison.Ordinal)),
                "Enabled Journal 'Being ' policy must prepend 'Being ' automatically without double-prefixing.");
            Check(env.VerificationRepo.GetNarrationRules(party).Any(r => r.NormalizedPattern == "CD_AUGUST" && r.TargetLedger == "Discount Received"),
                "Narration rule must be saved into SQLite learning table.");

            // Verify Payment stays raw while Journal gets 'Being ' and never double-prefixes
            Check(VoucherBeingPolicyRuntime.ApplyForNewOrUnbound("Existing Bank Ref", "Payment") == "Existing Bank Ref",
                "Disabled Payment 'Being ' policy must preserve narration verbatim.");
            Check(VoucherBeingPolicyRuntime.ApplyForNewOrUnbound("Being Already Prefixed", "Journal") == "Being Already Prefixed",
                "Journal 'Being ' policy must never double-prefix 'Being Being '. ");

            // 5. Bank Ledger Re-Map from Drawings -> Party
            var remapExec = actionService.ExecuteAsync(new DirectVoucherDraftRequest
            {
                ClientId = cid,
                FinancialYear = fy,
                PartyLedgerName = party,
                ActionKind = DirectVoucherActionKind.BankLedgerRemap,
                BankRemapTarget = new CrossLedgerCandidateEntry { RecordId = 901, MappedLedgerName = "Drawings", Debit = 4000m }
            }).GetAwaiter().GetResult();
            Check(remapExec.Success && remapExec.RemappedBankCount == 1 && env.BankingState.Transactions[0].LedgerName == party,
                "Bank ledger re-map must re-point the Drawings transaction cleanly to Party Ledger.");
        }
        finally
        {
            VoucherBeingPolicyRuntime.Update(prevPolicy);
        }
    }

    private static void TestFiveSheetWorkbookExport()
    {
        var exporter = new PartyReconciliationWorkbookExporter();
        var path = Path.Combine(Path.GetTempPath(), $"AAH-Export-{Guid.NewGuid():N}.xlsx");
        try
        {
            var result = new LedgerVerificationResult
            {
                ClientId = 17,
                FinancialYear = "2025-26",
                PartyLedgerName = "JSW Cement Ltd",
                AahOpeningBalance = -10000m,
                AahClosingBalance = -25000m,
                TallyClosingBalance = -25000m,
                StatementOpeningBalance = -10000m,
                StatementClosingBalance = -25000m,
                Matched3WayCount = 1,
                LineMatches =
                [
                    new LedgerVerificationLineMatch
                    {
                        RowKey = "1",
                        Date = new DateTime(2025, 4, 15),
                        Status = LedgerMatchStatus.Matched3Way,
                        MatchRule = "Strong ODN",
                        StatementLine = new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 4, 15), OdnOrTaxDocNo = "INV-1", Particulars = "Matched Supply", BookCredit = 15000m }
                    }
                ],
                DailyRows =
                [
                    new DailyBalanceComparisonRow { Date = new DateTime(2025, 4, 15), StatementCredit = 15000m, StatementRunningBalance = -25000m, AahRunningBalance = -25000m, TallyRunningBalance = -25000m, Status = LedgerMatchStatus.Matched3Way }
                ],
                MonthlyRows =
                [
                    new MonthlyClosingVerificationRow { YearMonth = "2025-04", MonthLabel = "Apr 2025", StatementOpening = -10000m, StatementCredit = 15000m, StatementClosing = -25000m, AahOpening = -10000m, AahCredit = 15000m, AahClosing = -25000m, TallyClosing = -25000m, ClosingMatchedBetweenStmtAndAah = true, TallyMatchesAah = true, StatusBadge = "Exact Match" }
                ],
                BridgeBuckets = [],
                SimilarClusters = []
            };

            exporter.ExportWorkbook(path, result);
            Check(File.Exists(path), "Workbook file was not created.");
            var readBack = new FlexibleWorkbookReader().Read(path, CancellationToken.None);
            Check(readBack.Worksheets.Count == 5 &&
                  readBack.Worksheets.Values.Any(w => w.Name.Contains("Bridge Summary", StringComparison.OrdinalIgnoreCase)) &&
                  readBack.Worksheets.Values.Any(w => w.Name.Contains("Line-Wise", StringComparison.OrdinalIgnoreCase)) &&
                  readBack.Worksheets.Values.Any(w => w.Name.Contains("Monthly", StringComparison.OrdinalIgnoreCase)),
                $"Expected all 5 verification sheets, got [{string.Join(", ", readBack.Worksheets.Values.Select(w => w.Name))}]");
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    private static void TestUploadedCl017RealPdfsIfPresent()
    {
        const string jswPdf = @"C:\Users\welcome\.gemini\antigravity\brain\bcf6ca45-b076-432f-9c10-541c16c9c418\.user_uploaded\media_1797663424242_4fa7e026.pdf";
        const string shreePdf = @"C:\Users\welcome\.gemini\antigravity\brain\bcf6ca45-b076-432f-9c10-541c16c9c418\.user_uploaded\media_1797663424238_26747269.pdf";

        if (!File.Exists(jswPdf) || !File.Exists(shreePdf))
        {
            Console.WriteLine("INFO: Uploaded CL017 sample PDFs absent on CI host; skipped local PDF sample check cleanly.");
            return;
        }

        var parser = new PartyStatementFormatAnalyzer();
        var jsw = parser.ParseAsync(jswPdf).GetAwaiter().GetResult();
        var jswComputedClose = jsw.OpeningBalanceSigned + jsw.Lines.Sum(l => l.BookDebit - l.BookCredit);
        Check(jsw.Lines.Count == 152, $"Expected 152 lines from JSW Ledger.PDF, got {jsw.Lines.Count}");
        Check(Math.Abs(jsw.OpeningBalanceSigned - (-990556.10m)) < 1m,
            $"JSW Opening mismatch: expected -990556.10, got {jsw.OpeningBalanceSigned}");
        Check(Math.Abs(jsw.ClosingBalanceSigned - (-366493.90m)) < 1m,
            $"JSW Closing mismatch: expected -366493.90, got {jsw.ClosingBalanceSigned}");
        Check(Math.Abs(jswComputedClose - jsw.ClosingBalanceSigned) < 1m,
            $"JSW arithmetic continuity mismatch: Open+Dr-Cr={jswComputedClose:N2}, Reported={jsw.ClosingBalanceSigned:N2}");
        Check(jsw.Lines.Any(l =>
                l.Particulars.Contains("SSD TO TRADING TRF", StringComparison.OrdinalIgnoreCase) &&
                l.NormalizedClusterKey.Contains("SD_ADJUST_OR_TRF_OUT", StringComparison.OrdinalIgnoreCase)),
            "JSW 'SSD TO TRADING TRF' must preserve 'TO' and cluster into SD_ADJUST_OR_TRF_OUT.");
        Check(jsw.Lines.Any(l =>
                l.Particulars.Contains("QD-KA-Mar-26-TRF TO SSD", StringComparison.OrdinalIgnoreCase) &&
                l.NormalizedClusterKey.Contains("TRF_TO_SSD", StringComparison.OrdinalIgnoreCase)),
            "JSW 'QD-KA-Mar-26-TRF TO SSD' must preserve 'TO' and cluster into TRF_TO_SSD.");

        var shree = parser.ParseAsync(shreePdf).GetAwaiter().GetResult();
        var shreeComputedClose = shree.OpeningBalanceSigned + shree.Lines.Sum(l => l.BookDebit - l.BookCredit);
        Check(shree.Lines.Count == 96, $"Expected 96 lines from Shree PDF, got {shree.Lines.Count}");
        Check(Math.Abs(shree.OpeningBalanceSigned - (-95608.77m)) < 1m,
            $"Shree Opening mismatch: expected -95608.77, got {shree.OpeningBalanceSigned}");
        Check(Math.Abs(shree.ClosingBalanceSigned - 58197.73m) < 1m,
            $"Shree Closing mismatch: expected +58197.73, got {shree.ClosingBalanceSigned}");
        Check(Math.Abs(shreeComputedClose - shree.ClosingBalanceSigned) < 1m,
            $"Shree arithmetic continuity mismatch: Open+Dr-Cr={shreeComputedClose:N2}, Reported={shree.ClosingBalanceSigned:N2}");
        Check(shree.SecurityDepositAmount == 58000m,
            $"Shree Security Amt header (stripping date) expected 58,000, got {shree.SecurityDepositAmount}");
        Check(shree.SubLedgerSections.Count == 2 &&
              Math.Abs(shree.SubLedgerSections[0].ClosingBalance - 55000m) < 1m &&
              Math.Abs(shree.SubLedgerSections[1].OpeningBalance - (-15080m)) < 1m &&
              Math.Abs(shree.SubLedgerSections[1].ClosingBalance) < 1m,
            "Shree embedded Security Balance & SPL GL GST Hold subsections mismatch.");

        Console.WriteLine($"PASS: Real CL017 PDFs verified (JSW: {jsw.Lines.Count} lines, Close={jsw.ClosingBalanceSigned:N2}; Shree: {shree.Lines.Count} lines, Close={shree.ClosingBalanceSigned:N2}, SD={shree.SecurityDepositAmount:N2}, SubSections={shree.SubLedgerSections.Count}).");
    }

    private static void TestDocNoTdsTransferFixesAndWholePeriodBatch()
    {
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "JSW Cement Ltd";

        // 1. Engine fixes (a)-(e) + live Tally metadata + cache invalidation + LastStatementFile preservation
        using (var env = new RepoBundle(cid, fy))
        {
            env.Masters.Upsert(cid, fy,
            [
                new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group", Source = "Live Tally", TallyMasterId = "10" },
                new MasterRecord { Name = "Current Assets", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "11" },
                new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "12" },
                new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "13" },
                new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "14" },
                new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group", Source = "Live Tally", TallyMasterId = "15" },
                new MasterRecord { Name = "Capital Account", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "16" },
                new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = 0m, Gstin = "29AAACC1234A1Z9", Source = "Live Tally", TallyMasterId = "201" },
                new MasterRecord { Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger", OpeningBalance = 500000m, Source = "Live Tally", TallyMasterId = "202" },
                new MasterRecord { Name = "Drawings", Parent = "Capital Account", Type = "Ledger", Source = "Live Tally", TallyMasterId = "203" },
                new MasterRecord { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "204" },
                new MasterRecord { Name = "Discount Received", Parent = "Indirect Incomes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "205" },
                new MasterRecord { Name = "TDS Receivable", Parent = "Current Assets", Type = "Ledger", Source = "Live Tally", TallyMasterId = "206" }
            ], markUserEdited: false);

            var company = new TallyCompanyInfo
            {
                CompanyKey = "DEMO-CO-17",
                Name = "Demo Hardware Co",
                FinancialYear = fy
            };
            env.Tally.ConfirmLink(cid, company);

            env.BankingState.Accounts.Add(new BankAccountRecord
            {
                Id = 1, ClientId = cid, FinancialYear = fy, BankName = "HDFC Bank", AccountType = "Current", LedgerName = "HDFC Bank"
            });
            env.BankingState.Transactions.AddRange(
            [
                // Unrelated Payment 5,000 Dr on 2026-02-24 (must NOT fuzzy-match SD line)
                new BankTransactionRecord
                {
                    Id = 601, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
                    Mode = "Payment", LedgerName = party, MappingStatus = "Mapped",
                    TransactionDate = new DateTime(2026, 2, 24), ReferenceNumber = "UTR-UNREL-601",
                    Narration = "Advance Paid", Debit = 5000m, RecordStatus = "Active"
                },
                // Cross-ledger candidate mapped to Drawings (900 Dr)
                new BankTransactionRecord
                {
                    Id = 602, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
                    Mode = "Payment", LedgerName = "Drawings", MappingStatus = "Mapped",
                    TransactionDate = new DateTime(2025, 6, 12), ReferenceNumber = "UTR-XLEDGER-900",
                    Narration = "JSW RTGS Paid", Debit = 900m, RecordStatus = "Active"
                }
            ]);

            env.PurchaseState.Records.AddRange(
            [
                // Unrelated Purchase 3,600 Cr on 2026-02-23 (must NOT fuzzy-match PCC line)
                new PurchaseImportRecord
                {
                    PersistentId = 2, SupplierName = party, SupplierGstin = "29AAACC1234A1Z9", DocumentType = "Invoice",
                    DocumentNumber = "PUR-UNREL-3600", DocumentDate = new DateTime(2026, 2, 23), GstDate = new DateTime(2026, 2, 23),
                    TaxableValue = 3600m, DocumentValue = 3600m, PurchaseLedger = "Purchase @18%",
                    Destination = "Purchase", ReconciliationStatus = "Matched"
                },
                // Purchase with 0.05 difference vs Statement (1,000.00 vs 1,000.05)
                new PurchaseImportRecord
                {
                    PersistentId = 3, SupplierName = party, SupplierGstin = "29AAACC1234A1Z9", DocumentType = "Invoice",
                    DocumentNumber = "INV-RND-05", DocumentDate = new DateTime(2025, 5, 10), GstDate = new DateTime(2025, 5, 10),
                    TaxableValue = 1000.00m, DocumentValue = 1000.00m, PurchaseLedger = "Purchase @18%",
                    Destination = "Purchase", ReconciliationStatus = "Matched"
                }
            ]);

            // Warm LedgerTotalService cache BEFORE adding Journals to prove LoadPartyBookSnapshot/ListPartyLedgers invalidate cache!
            _ = env.LedgerTotals.GetAll(cid, fy);

            env.JournalState.Vouchers.AddRange(
            [
                // (a) AAH Journal with Ref=1900026376 (20,020 Dr)
                new JournalVoucher
                {
                    PersistentId = 901, ClientId = cid, FinancialYear = fy, VoucherType = "Journal",
                    VoucherNumber = "JV-DOCNO", ReferenceNumber = "1900026376",
                    VoucherDate = new DateTime(2025, 4, 10), Narration = "Quantity Disc Mar 25",
                    Lines =
                    [
                        new JournalLine { LineNumber = 1, LedgerName = party, DrCr = "Dr", Amount = 20020m },
                        new JournalLine { LineNumber = 2, LedgerName = "Discount Received", DrCr = "Cr", Amount = 20020m }
                    ]
                },
                // (d) AAH-only Journal (700 Dr) absent from Tally -> MissingInTally
                new JournalVoucher
                {
                    PersistentId = 902, ClientId = cid, FinancialYear = fy, VoucherType = "Journal",
                    VoucherNumber = "JV-ONLY-AAH", ReferenceNumber = "AAH7001",
                    VoucherDate = new DateTime(2026, 1, 15), Narration = "AAH Only Journal Entry",
                    Lines =
                    [
                        new JournalLine { LineNumber = 1, LedgerName = party, DrCr = "Dr", Amount = 700m },
                        new JournalLine { LineNumber = 2, LedgerName = "Discount Received", DrCr = "Cr", Amount = 700m }
                    ]
                }
            ]);

            var docNoXml =
                "<VOUCHER><VOUCHERNUMBER>JV-DOCNO</VOUCHERNUMBER><VOUCHERTYPENAME>Journal</VOUCHERTYPENAME>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>-20020.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Discount Received</LEDGERNAME><AMOUNT>20020.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
            var tdsXml =
                "<VOUCHER><VOUCHERNUMBER>JV-TDS</VOUCHERNUMBER><VOUCHERTYPENAME>Journal</VOUCHERTYPENAME>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>1094.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>TDS Receivable</LEDGERNAME><AMOUNT>-1094.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
            var purUnrelXml =
                "<VOUCHER><VOUCHERNUMBER>PUR-UNREL-3600</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>3600.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-3600.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
            var payUnrelXml =
                "<VOUCHER><VOUCHERNUMBER>PAY-601</VOUCHERNUMBER><VOUCHERTYPENAME>Payment</VOUCHERTYPENAME>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>-5000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>HDFC Bank</LEDGERNAME><AMOUNT>5000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
            var rndXml =
                "<VOUCHER><VOUCHERNUMBER>INV-RND-05</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>JSW Cement Ltd</LEDGERNAME><AMOUNT>1000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
                "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-1000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";

            env.Tally.UpsertVoucherIndexRecords(company.CompanyKey, fy,
            [
                new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "9101", Guid = "G9101", VoucherDate = new DateTime(2025, 4, 10), VoucherType = "Journal", VoucherNumber = "JV-DOCNO", Reference = "1900026376", PartyLedger = party, DebitLedgers = party, CreditLedgers = "Discount Received", Amount = 20020m, Narration = "Quantity Disc Mar 25" },
                new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "9102", Guid = "G9102", VoucherDate = new DateTime(2026, 3, 31), VoucherType = "Journal", VoucherNumber = "JV-TDS", PartyLedger = party, DebitLedgers = "TDS Receivable", CreditLedgers = party, Amount = 1094m, Narration = "TDS on SD FY 25-26" },
                new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "9103", Guid = "G9103", VoucherDate = new DateTime(2026, 2, 23), VoucherType = "Purchase", VoucherNumber = "PUR-UNREL-3600", Reference = "PUR-UNREL-3600", PartyLedger = party, DebitLedgers = "Purchase @18%", CreditLedgers = party, Amount = 3600m },
                new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "9104", Guid = "G9104", VoucherDate = new DateTime(2026, 2, 24), VoucherType = "Payment", VoucherNumber = "PAY-601", Reference = "UTR-UNREL-601", PartyLedger = party, DebitLedgers = party, CreditLedgers = "HDFC Bank", Amount = 5000m },
                new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "9105", Guid = "G9105", VoucherDate = new DateTime(2025, 5, 10), VoucherType = "Purchase", VoucherNumber = "INV-RND-05", Reference = "INV-RND-05", PartyLedger = party, DebitLedgers = "Purchase @18%", CreditLedgers = party, Amount = 1000.00m }
            ]);
            env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
            [
                new TallyVoucherXmlSnapshot("9101", "G9101", "Journal", new DateTime(2025, 4, 10), docNoXml),
                new TallyVoucherXmlSnapshot("9102", "G9102", "Journal", new DateTime(2026, 3, 31), tdsXml),
                new TallyVoucherXmlSnapshot("9103", "G9103", "Purchase", new DateTime(2026, 2, 23), purUnrelXml),
                new TallyVoucherXmlSnapshot("9104", "G9104", "Payment", new DateTime(2026, 2, 24), payUnrelXml),
                new TallyVoucherXmlSnapshot("9105", "G9105", "Purchase", new DateTime(2025, 5, 10), rndXml)
            ]);

            var defaultBookSource = new AccountingPartyLedgerBookSource(
                env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
            var defaultSnap = defaultBookSource.LoadPartyBookSnapshot(cid, fy, party);
            Check(!defaultSnap.IsTallyLiveConnected && !string.IsNullOrWhiteSpace(defaultSnap.TallyLiveStatusSummary),
                "Default bookSource without liveTallyStatusProvider must expose offline fallback status summary.");

            var bookSource = new AccountingPartyLedgerBookSource(
                env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo,
                id => id == cid ? (true, "Live connected (Demo Hardware Co)") : (false, "Offline"));
            var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);
            Check(snap.IsTallyLiveConnected && snap.TallyLiveStatusSummary == "Live connected (Demo Hardware Co)",
                $"Expected live Tally status summary propagation, got IsLive={snap.IsTallyLiveConnected}, Summary='{snap.TallyLiveStatusSummary}'");
            Check(snap.AahEntries.Any(e => e.ReferenceNumber == "1900026376"),
                "LoadPartyBookSnapshot must invalidate stale LedgerTotalService cache and read newly added Journal entries.");

            var fullStmtPath = Path.Combine(Path.GetTempPath(), $"AAH-StmtPath-{Guid.NewGuid():N}.pdf");
            var statement = new ParsedPartyStatement
            {
                FilePath = fullStmtPath,
                FileName = Path.GetFileName(fullStmtPath),
                SourceFormat = "PDF",
                PartyName = party,
                Perspective = StatementPerspective.VendorMirror,
                OpeningBalanceSigned = 0m,
                // +20020 -1094 -3600 +5000 -1000.05 +700 +900 = +20925.95
                ClosingBalanceSigned = 20925.95m,
                Lines =
                [
                    // (a) 18 days apart & RefTag=PCC so ONLY DocNo strong-key matches Ref=1900026376
                    new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 4, 28), StatementType = "CN", DocNo = "1900026376", RefTag = "PCC", Particulars = "Quantity Disc - Mar 25", BookDebit = 20020m, StatementCredit = 20020m },
                    // (b1) TDS line matching Tally Journal 1,094.00 Cr on 2026-03-31 -> TallyAahMismatch
                    new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2026, 3, 31), StatementType = "DN", DocNo = "1001439958", Particulars = "TDS ON SD-FY 25-26", BookCredit = 1094m, StatementDebit = 1094m },
                    // (b2) PCC line must NOT fuzzy-match Purchase PUR-UNREL-3600
                    new ParsedStatementLine { LineNumber = 3, Date = new DateTime(2026, 2, 23), StatementType = "DN", DocNo = "PCC-3600", RefTag = "PCC", Particulars = "PCC Scheme Reversal", BookCredit = 3600m, StatementDebit = 3600m },
                    // (b3) SD line must NOT fuzzy-match Payment PAY-601
                    new ParsedStatementLine { LineNumber = 4, Date = new DateTime(2026, 2, 24), StatementType = "CN", DocNo = "SD-5000", Particulars = "SSD TO TRADING TRF", BookDebit = 5000m, StatementCredit = 5000m },
                    // (c) 0.05 difference routes to MatchedRounding with RoundingDelta=-0.05
                    new ParsedStatementLine { LineNumber = 5, Date = new DateTime(2025, 5, 10), StatementType = "RE", OdnOrTaxDocNo = "INV-RND-05", Particulars = "Cement Supply INV-RND-05", BookCredit = 1000.05m, StatementDebit = 1000.05m },
                    // (d) Matched in AAH only (Tally linked) -> MissingInTally
                    new ParsedStatementLine { LineNumber = 6, Date = new DateTime(2026, 1, 15), StatementType = "CN", DocNo = "AAH7001", OdnOrTaxDocNo = "AAH7001", Particulars = "AAH Unsynced Credit Note", BookDebit = 700m, StatementCredit = 700m },
                    // Cross-ledger alert in Drawings
                    new ParsedStatementLine { LineNumber = 7, Date = new DateTime(2025, 6, 12), StatementType = "DZ", PaymentRef = "UTR-XLEDGER-900", Particulars = "RTGS Receipt UTR-XLEDGER-900", BookDebit = 900m, StatementCredit = 900m }
                ]
            };

            var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);
            var result = engine.Reconcile(statement, snap);

            // (a) DocNo strong-key match
            var docNoRow = result.LineMatches.Single(m => m.RowKey == "STMT-1");
            Check(docNoRow.Status == LedgerMatchStatus.Matched3Way &&
                  docNoRow.AahEntries.Any(e => e.ReferenceNumber == "1900026376") &&
                  docNoRow.MatchRule.Contains("DocNo", StringComparison.OrdinalIgnoreCase),
                $"DocNo strong-key match failed: Status={docNoRow.Status}, Rule='{docNoRow.MatchRule}'");

            // (b) Strict adjustment-voucher matching
            var tdsRow = result.LineMatches.Single(m => m.RowKey == "STMT-2");
            Check(tdsRow.Status == LedgerMatchStatus.TallyAahMismatch &&
                  tdsRow.Bucket == DiscrepancyBucketKind.TallyAahSyncDrift &&
                  tdsRow.TallyEntries.Count == 1 && tdsRow.TallyEntries[0].Credit == 1094m &&
                  tdsRow.SuggestedAction == DirectVoucherActionKind.JournalVoucher,
                $"TDS Tally Journal adjustment match failed: Status={tdsRow.Status}, Bucket={tdsRow.Bucket}, TallyCount={tdsRow.TallyEntries.Count}");
            Check(result.BridgeBuckets.Any(b => b.Bucket == DiscrepancyBucketKind.TallyAahSyncDrift && b.SignedAdjustmentDelta == -1094m),
                "TallyAahSyncDrift bridge bucket must explain the Tally-only TDS Journal (-1,094.00).");

            var pccRow = result.LineMatches.Single(m => m.RowKey == "STMT-3");
            var sdRow = result.LineMatches.Single(m => m.RowKey == "STMT-4");
            Check(pccRow.Status == LedgerMatchStatus.MissingInBooks && pccRow.AahEntries.Count == 0 && pccRow.TallyEntries.Count == 0,
                $"Unrelated Purchase must NOT fuzzy-match PCC line (got Status={pccRow.Status}).");
            Check(sdRow.Status == LedgerMatchStatus.MissingInBooks && sdRow.AahEntries.Count == 0 && sdRow.TallyEntries.Count == 0,
                $"Unrelated Payment must NOT fuzzy-match SD line (got Status={sdRow.Status}).");

            // (c) 0.05 diff -> MatchedRounding with RoundingDelta = -0.05 and UnexplainedDifference == 0
            var rndRow = result.LineMatches.Single(m => m.RowKey == "STMT-5");
            Check(rndRow.Status == LedgerMatchStatus.MatchedRounding && rndRow.RoundingDelta == -0.05m,
                $"Expected 0.05 diff to route to MatchedRounding with RoundingDelta=-0.05, got Status={rndRow.Status}, Delta={rndRow.RoundingDelta}");
            Check(result.UnexplainedDifference == 0m,
                $"Expected UnexplainedDifference == 0.00m with 0.05 rounding + TallyAahSyncDrift bridge, got {result.UnexplainedDifference}");

            // (d) MissingInTally + ActionRequiredCount across all 5 open statuses
            var missingTallyRow = result.LineMatches.Single(m => m.RowKey == "STMT-6");
            Check(missingTallyRow.Status == LedgerMatchStatus.MissingInTally &&
                  missingTallyRow.SuggestedAction == DirectVoucherActionKind.SyncToTally &&
                  missingTallyRow.AahEntries.Count == 1 && missingTallyRow.TallyEntries.Count == 0,
                $"Expected MissingInTally with SuggestedAction=SyncToTally for AAH-only matched entry when Tally linked, got Status={missingTallyRow.Status}, Action={missingTallyRow.SuggestedAction}");
            Check(result.LineMatches.Any(m => m.Status == LedgerMatchStatus.MissingInBooks) &&
                  result.LineMatches.Any(m => m.Status == LedgerMatchStatus.CrossLedgerAlert) &&
                  result.LineMatches.Any(m => m.Status == LedgerMatchStatus.MissingInStatement) &&
                  result.LineMatches.Any(m => m.Status == LedgerMatchStatus.TallyAahMismatch) &&
                  result.LineMatches.Any(m => m.Status == LedgerMatchStatus.MissingInTally) &&
                  result.ActionRequiredCount == 7,
                $"ActionRequiredCount must include all 5 open statuses (expected 7, got {result.ActionRequiredCount}).");

            // (e) BuildCleanOriginalNarration verbatim Particulars without (docPart, date)
            Check(docNoRow.OriginalNarration == "Quantity Disc - Mar 25" &&
                  tdsRow.OriginalNarration == "TDS ON SD-FY 25-26" &&
                  !tdsRow.OriginalNarration.Contains("31-03-2026", StringComparison.Ordinal) &&
                  !tdsRow.OriginalNarration.Contains('('),
                $"BuildCleanOriginalNarration must preserve Particulars verbatim without appending (doc, date), got '{tdsRow.OriginalNarration}'.");

            // Verify ListPartyLedgers preserves full Statement.FilePath
            env.VerificationRepo.SaveVerificationSnapshot(result);
            var overview = bookSource.ListPartyLedgers(cid, fy).Single(r => r.PartyLedgerName == party);
            Check(overview.LastStatementFile == fullStmtPath,
                $"ListPartyLedgers must preserve full Statement.FilePath '{fullStmtPath}', got '{overview.LastStatementFile}'.");
        }

        // 2. (f) Whole-period batch Journal creation skips already-matched lines and forwards DirectVoucherActionKind
        using (var batchEnv = new RepoBundle(cid, fy))
        {
            const string batchParty = "Shree Cement Co";
            batchEnv.Masters.Upsert(cid, fy,
            [
                new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
                new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group" },
                new MasterRecord { Name = batchParty, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = 0m },
                new MasterRecord { Name = "Discount Received", Parent = "Indirect Incomes", Type = "Ledger" }
            ], markUserEdited: false);

            var batchBookSource = new AccountingPartyLedgerBookSource(
                batchEnv.LedgerTotals, batchEnv.Masters, batchEnv.Banking, batchEnv.Tally, batchEnv.VerificationRepo);
            DirectVoucherActionKind? capturedSyncKind = null;
            DateTime? capturedFrom = null;
            DateTime? capturedTo = null;
            var syncCalls = 0;
            var actionService = new AccountingPartyVoucherActionService(
                batchBookSource, batchEnv.VerificationRepo, batchEnv.Journals, batchEnv.Banking,
                batchEnv.Purchases, batchEnv.Sales, batchEnv.Masters, batchEnv.LedgerTotals,
                (_, _, actionKind, fromDate, toDate, _) =>
                {
                    syncCalls++;
                    capturedSyncKind = actionKind;
                    capturedFrom = fromDate;
                    capturedTo = toDate;
                    return Task.FromResult(2);
                });

            var prevPolicy = VoucherBeingPolicyRuntime.Current;
            try
            {
                VoucherBeingPolicyRuntime.Update(new VoucherBeingSettings { Journal = false });
                var targets = new List<LedgerVerificationLineMatch>
                {
                    new()
                    {
                        RowKey = "U1", Date = new DateTime(2025, 4, 15), Status = LedgerMatchStatus.MissingInBooks,
                        NormalizedClusterKey = "CN|PCC_DISC", OriginalNarration = "PCC Scheme Apr",
                        StatementLine = new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 4, 15), BookDebit = 1500m, DocNo = "BATCH-1", Particulars = "PCC Scheme Apr" }
                    },
                    new()
                    {
                        RowKey = "U2", Date = new DateTime(2025, 5, 15), Status = LedgerMatchStatus.MissingInBooks,
                        NormalizedClusterKey = "CN|PCC_DISC", OriginalNarration = "PCC Scheme May",
                        StatementLine = new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 5, 15), BookDebit = 2200m, DocNo = "BATCH-2", Particulars = "PCC Scheme May" }
                    },
                    new()
                    {
                        RowKey = "SKIP-AAH", Date = new DateTime(2025, 6, 15), Status = LedgerMatchStatus.MissingInBooks,
                        AahEntries = [new PartyLedgerBookEntry { EntryId = "AAH-99", Debit = 900m }],
                        StatementLine = new ParsedStatementLine { LineNumber = 3, Date = new DateTime(2025, 6, 15), BookDebit = 900m, DocNo = "BATCH-3", Particulars = "Already in AAH" }
                    },
                    new()
                    {
                        RowKey = "SKIP-RES", Date = new DateTime(2025, 7, 15), Status = LedgerMatchStatus.MissingInBooks, IsResolved = true,
                        StatementLine = new ParsedStatementLine { LineNumber = 4, Date = new DateTime(2025, 7, 15), BookDebit = 400m, DocNo = "BATCH-4", Particulars = "Resolved Row" }
                    },
                    new()
                    {
                        RowKey = "SKIP-3WAY", Date = new DateTime(2025, 8, 15), Status = LedgerMatchStatus.Matched3Way,
                        StatementLine = new ParsedStatementLine { LineNumber = 5, Date = new DateTime(2025, 8, 15), BookDebit = 500m, DocNo = "BATCH-5", Particulars = "Matched 3Way" }
                    },
                    new()
                    {
                        RowKey = "SKIP-RND", Date = new DateTime(2025, 9, 15), Status = LedgerMatchStatus.MatchedRounding,
                        StatementLine = new ParsedStatementLine { LineNumber = 6, Date = new DateTime(2025, 9, 15), BookDebit = 600m, DocNo = "BATCH-6", Particulars = "Matched Rounding" }
                    },
                    new()
                    {
                        RowKey = "SKIP-TALLY", Date = new DateTime(2025, 10, 15), Status = LedgerMatchStatus.MissingInTally,
                        StatementLine = new ParsedStatementLine { LineNumber = 7, Date = new DateTime(2025, 10, 15), BookDebit = 700m, DocNo = "BATCH-7", Particulars = "Missing in Tally" }
                    }
                };

                var batchExec = actionService.ExecuteAsync(new DirectVoucherDraftRequest
                {
                    ClientId = cid,
                    FinancialYear = fy,
                    PartyLedgerName = batchParty,
                    ActionKind = DirectVoucherActionKind.JournalVoucher,
                    VoucherType = "Journal",
                    VoucherDate = new DateTime(2025, 4, 15),
                    CounterLedgerName = "Discount Received",
                    CounterIsDebit = false,
                    Amount = 1500m,
                    Narration = "PCC Scheme Apr",
                    PropagateToRelatedEntries = true,
                    ConsolidateBatch = false,
                    QueueOrExportToTally = true,
                    LearnNarrationRule = false,
                    TargetLines = targets
                }).GetAwaiter().GetResult();

                Check(batchExec.Success && batchExec.CreatedVoucherCount == 2 && batchExec.ExportedOrQueuedToTallyCount == 2,
                    $"Expected 2 vouchers created & synced in whole-period batch (skipping 5 matched/resolved), got Created={batchExec.CreatedVoucherCount}, Synced={batchExec.ExportedOrQueuedToTallyCount}");
                Check(syncCalls == 1 && capturedSyncKind == DirectVoucherActionKind.JournalVoucher &&
                      capturedFrom == new DateTime(2025, 4, 15) && capturedTo == new DateTime(2025, 5, 15),
                    $"Expected syncNewVouchersToTallyAsync called once with DirectVoucherActionKind.JournalVoucher and scoped range [2025-04-15..2025-05-15], got calls={syncCalls}, kind={capturedSyncKind}, range=[{capturedFrom:yyyy-MM-dd}..{capturedTo:yyyy-MM-dd}]");
                Check(batchEnv.JournalState.Vouchers.Count == 2 &&
                      batchEnv.JournalState.Vouchers.Select(v => v.ReferenceNumber).OrderBy(x => x).SequenceEqual(["BATCH-1", "BATCH-2"]),
                    "Whole-period batch must create vouchers only for unmatched target lines BATCH-1 and BATCH-2.");
            }
            finally
            {
                VoucherBeingPolicyRuntime.Update(prevPolicy);
            }
        }

        // 3. (g) PartyStatementFormatAnalyzer TO preservation vs 3-dec qty TO stripping + Shree AMT TRF TO SECURITY
        var pdfPath = Path.Combine(Path.GetTempPath(), $"AAH-ToCheck-{Guid.NewGuid():N}.pdf");
        try
        {
            WriteMinimalPdf(pdfPath,
            [
                "JSW Cement Limited",
                "GSTIN: 29AAACC1234A1Z9",
                "Opening Balance : 0.00",
                "Date       Type   DocNo      ODN             Qty     Remarks                            Debit      Credit      Balance",
                "10.04.2025 INV    5100001000 KA2502085100    35.000  TO Cement Bag Supply            50,000.00               50,000.00",
                "24.06.2025 CN     1000301929                 0.000   SSD TO TRADING TRF                              5,000.00  45,000.00",
                "31.03.2026 DN     1001436012                 0.000   QD-KA-Mar-26-TRF TO SSD          1,660.00                 46,660.00",
                "31.03.2026 JV     1001439999                 0.000   AMT TRF TO SECURITY              2,000.00                 48,660.00",
                "Closing Balance : 48,660.00"
            ]);

            var parsed = new PartyStatementFormatAnalyzer().ParseAsync(pdfPath).GetAwaiter().GetResult();
            Check(parsed.Lines.Count == 4, $"Expected 4 parsed lines in TO-preservation PDF, got {parsed.Lines.Count}");

            var qtyLine = parsed.Lines[0];
            var ssdTrfLine = parsed.Lines[1];
            var qdToSsdLine = parsed.Lines[2];
            var shreeSecLine = parsed.Lines[3];

            Check(qtyLine.Quantity == 35m &&
                  !qtyLine.Particulars.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("TO", StringComparer.OrdinalIgnoreCase) &&
                  qtyLine.Particulars.Contains("Cement Bag Supply", StringComparison.OrdinalIgnoreCase),
                $"Expected 'TO' right after 3-decimal qty 35.000 to be stripped, got Qty={qtyLine.Quantity}, Particulars='{qtyLine.Particulars}'");
            Check(ssdTrfLine.Particulars.Contains("SSD TO TRADING TRF", StringComparison.OrdinalIgnoreCase) &&
                  ssdTrfLine.NormalizedClusterKey.EndsWith("SD_ADJUST_OR_TRF_OUT", StringComparison.OrdinalIgnoreCase),
                $"Expected 'SSD TO TRADING TRF' to preserve 'TO' and cluster into SD_ADJUST_OR_TRF_OUT, got Particulars='{ssdTrfLine.Particulars}', Key='{ssdTrfLine.NormalizedClusterKey}'");
            Check(qdToSsdLine.Particulars.Contains("QD-KA-Mar-26-TRF TO SSD", StringComparison.OrdinalIgnoreCase) &&
                  qdToSsdLine.NormalizedClusterKey.EndsWith("TRF_TO_SSD", StringComparison.OrdinalIgnoreCase),
                $"Expected 'QD-KA-Mar-26-TRF TO SSD' to preserve 'TO' and cluster into TRF_TO_SSD, got Particulars='{qdToSsdLine.Particulars}', Key='{qdToSsdLine.NormalizedClusterKey}'");
            Check(shreeSecLine.Particulars.Contains("AMT TRF TO SECURITY", StringComparison.OrdinalIgnoreCase) &&
                  shreeSecLine.NormalizedClusterKey.EndsWith("SD_TRF_TO_DEPOSIT", StringComparison.OrdinalIgnoreCase) &&
                  PartyStatementClusterHelper.BuildClusterKey("AMT TRF TO SECURITY DEPOSIT", "JV", "") == "JV|SD_TRF_TO_DEPOSIT",
                $"Shree Cement 'AMT TRF TO SECURITY' must preserve 'TO' and stay SD_TRF_TO_DEPOSIT, got Particulars='{shreeSecLine.Particulars}', Key='{shreeSecLine.NormalizedClusterKey}'");
        }
        finally
        {
            try { if (File.Exists(pdfPath)) File.Delete(pdfPath); } catch { }
        }
    }

    private static void TestAuditFixesEngineBooksActionsAndExport()
    {
        TestTrfToSsdAndSingleDepositAssetMaster();
        TestTdsBeforeSdInterestAndShreeDepositClustering();
        TestHonestOpeningBalanceVarianceMonthlyDriftAndWorkbook();
        TestMultiClusterBridgeDirectionSplitRoundingAndCustomerClassification();
        TestCounterLedgerSortMultiLevelGroupHierarchyAndBankOd();
        TestCashCrossLedgerRemapIsolationAndContraExclusion();
        TestSyncToTallyDuplicateGuardVoucherDestinationsAndTallyXml();
        TestDeleteProfileRuleAndLearnedRuleGstinFallback();
        TestDuplicateNarrationTokenCollapse();
    }

    // (a) TRF_TO_SSD + JSW truncated Trf.t TRANSFER -> SecurityDepositTransfer + single SecurityDepositAssetLedgerName
    private static void TestTrfToSsdAndSingleDepositAssetMaster()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "JSW Cement Ltd";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Deposits (Asset)", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = 0m },
            new MasterRecord { Name = "JSW Security Deposit", Parent = "Deposits (Asset)", Type = "Ledger", OpeningBalance = 50000m },
            new MasterRecord { Name = "JSW Extra Deposit", Parent = "Deposits (Asset)", Type = "Ledger", OpeningBalance = 25000m },
            // Non-asset trap ledger must NOT match as Security Deposit asset!
            new MasterRecord { Name = "JSW Security Services Expense", Parent = "Indirect Expenses", Type = "Ledger", OpeningBalance = 12000m },
            new MasterRecord { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger" }
        ], markUserEdited: false);

        // Unrelated Purchase of 1,660 Cr on same day must NOT fuzzy-match TRF_TO_SSD
        env.PurchaseState.Records.Add(new PurchaseImportRecord
        {
            PersistentId = 10, SupplierName = party, DocumentType = "Invoice",
            DocumentNumber = "PUR-1660", DocumentDate = new DateTime(2026, 3, 31), GstDate = new DateTime(2026, 3, 31),
            TaxableValue = 1660m, DocumentValue = 1660m, PurchaseLedger = "Purchase @18%",
            Destination = "Purchase", ReconciliationStatus = "Matched"
        });

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);

        Check(snap.SecurityDepositAssetLedgerName == "JSW Security Deposit" && !snap.SecurityDepositAssetLedgerName.Contains(','),
            $"Expected single best SecurityDepositAssetLedgerName 'JSW Security Deposit' (never comma-joined), got '{snap.SecurityDepositAssetLedgerName}'.");
        Check(snap.SecurityDepositAssetBalance == 75000m,
            $"Expected summed asset deposit balance 75,000 (excluding Indirect Expense), got {snap.SecurityDepositAssetBalance}.");

        var stmt = new ParsedPartyStatement
        {
            FileName = "JSW_SD.pdf",
            PartyName = party,
            OpeningBalanceSigned = 0m,
            ClosingBalanceSigned = -2510m,
            Lines =
            [
                new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2026, 3, 31), StatementType = "DN", DocNo = "1001436012", Particulars = "QD-KA-Mar-26-TRF TO SSD", BookCredit = 1660m, StatementDebit = 1660m },
                new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 12, 31), StatementType = "DN", DocNo = "1001436013", RefTag = "TRANSFER", Particulars = "PD-KA-Dec-25(01-21)-Trf.t TRANSFER", BookCredit = 850m, StatementDebit = 850m }
            ]
        };

        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);
        var res = engine.Reconcile(stmt, snap);

        foreach (var rowKey in new[] { "STMT-1", "STMT-2" })
        {
            var m = res.LineMatches.Single(x => x.RowKey == rowKey);
            Check(m.Status == LedgerMatchStatus.MissingInBooks &&
                  m.NormalizedClusterKey.Contains("TRF_TO_SSD", StringComparison.OrdinalIgnoreCase) &&
                  m.Bucket == DiscrepancyBucketKind.SecurityDepositTransfer &&
                  m.SuggestedContraLedger == "JSW Security Deposit",
                $"Row {rowKey} must route TRF_TO_SSD to SecurityDepositTransfer + 'JSW Security Deposit' (never Discount Received or fuzzy Purchase), got Status={m.Status}, Key='{m.NormalizedClusterKey}', Bucket={m.Bucket}, Contra='{m.SuggestedContraLedger}'.");
        }
    }

    // (b) "TDS ON SD INT" classifies as TDS_ON_SD (before SD_INTEREST), Shree "AMT TRF TO SECURITY" stays SD_TRF_TO_DEPOSIT
    private static void TestTdsBeforeSdInterestAndShreeDepositClustering()
    {
        var tdsSdKey = PartyStatementClusterHelper.BuildClusterKey("TDS ON SD INT - FY 25-26", "dn", "");
        Check(tdsSdKey == "DN|TDS_ON_SD",
            $"Expected 'TDS ON SD INT - FY 25-26' to classify as 'DN|TDS_ON_SD' before SD_INTEREST, got '{tdsSdKey}'.");

        var sdIntKey = PartyStatementClusterHelper.BuildClusterKey("SD INT. - FY 25-26", "cn", "");
        Check(sdIntKey == "CN|SD_INTEREST",
            $"Expected 'SD INT. - FY 25-26' to classify as 'CN|SD_INTEREST', got '{sdIntKey}'.");

        var shreeTrfKey = PartyStatementClusterHelper.BuildClusterKey("AMT TRF TO SECURITY", "jv", "");
        Check(shreeTrfKey == "JV|SD_TRF_TO_DEPOSIT",
            $"Shree 'AMT TRF TO SECURITY' must remain 'JV|SD_TRF_TO_DEPOSIT', got '{shreeTrfKey}'.");

        var adjSpelledKey = PartyStatementClusterHelper.BuildClusterKey("SECURITY DEPOSIT ADJUSTED", "jv", "");
        Check(adjSpelledKey == "JV|SD_ADJUST_OR_TRF_OUT",
            $"Expected 'SECURITY DEPOSIT ADJUSTED' to classify as 'JV|SD_ADJUST_OR_TRF_OUT', got '{adjSpelledKey}'.");

        var jswTruncatedKey = PartyStatementClusterHelper.BuildClusterKey("PD-KA-Feb-26(01-20)-Trf.t TRANSFER", "DN", "TRANSFER");
        Check(jswTruncatedKey == "DN|TRF_TO_SSD",
            $"Expected JSW truncated 'Trf.t TRANSFER' to classify as 'DN|TRF_TO_SSD', got '{jswTruncatedKey}'.");
    }

    // (c) Honest Opening Balance variance (never concealed as 0.00) + Monthly Tally drift + Workbook export en-IN & XML sanitization
    private static void TestHonestOpeningBalanceVarianceAndMonthlyDrift(RepoBundle env)
    {
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "OB Variance Supplier";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = -10000m, Source = "Live Tally" }
        ], markUserEdited: false);

        var company = new TallyCompanyInfo { CompanyKey = "CO-OB", Name = "OB Demo Co", FinancialYear = fy };
        env.Tally.ConfirmLink(cid, company);

        env.JournalState.Vouchers.Add(new JournalVoucher
        {
            PersistentId = 501, ClientId = cid, FinancialYear = fy, VoucherType = "Journal",
            VoucherNumber = "JV-APR1", ReferenceNumber = "DOC-APR1",
            VoucherDate = new DateTime(2025, 4, 15), Narration = "Matched Apr Entry",
            Lines =
            [
                new JournalLine { LineNumber = 1, LedgerName = party, DrCr = "Dr", Amount = 2000m },
                new JournalLine { LineNumber = 2, LedgerName = "Discount Received", DrCr = "Cr", Amount = 2000m }
            ]
        });
        // Note: Tally has NO entry in April -> AAH vs Tally drifts by 2,000 in Apr 2025!

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        var stmt = new ParsedPartyStatement
        {
            FileName = "OB_Mismatch.pdf",
            PartyName = party,
            OpeningBalanceSigned = -15000m, // Differs from AAH -10,000 by +5,000!
            ClosingBalanceSigned = -13000m, // -15000 + 2000
            Lines =
            [
                new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 4, 15), StatementType = "CN", DocNo = "DOC-APR1", Particulars = "Matched Apr\u000B Entry", BookDebit = 2000m, StatementCredit = 2000m }
            ]
        };

        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);
        var result = engine.Reconcile(stmt, snap);

        Check(Math.Abs(result.UnexplainedDifference - 5000m) < 0.01m,
            $"Opening Balance variance (+5,000) must be reported honestly in UnexplainedDifference, got {result.UnexplainedDifference}.");
        Check(result.DailyRows.Count > 0 && result.DailyRows[0].Note == "Opening Balance Variance (Stmt vs AAH)",
            $"Daily OB row must report 'Opening Balance Variance (Stmt vs AAH)', got '{result.DailyRows.FirstOrDefault()?.Note}'.");
        Check(result.MonthlyRows.Count == 1 && !result.MonthlyRows[0].StatusBadge.Contains("Month Matched (Green)", StringComparison.OrdinalIgnoreCase),
            $"Month with Tally drift must NEVER be labeled 'Month Matched (Green)', got '{result.MonthlyRows.FirstOrDefault()?.StatusBadge}'.");

        // Verify en-IN balance formatter
        Check(LedgerBalanceTextFormatter.FormatSigned(123456.78m) == "1,23,456.78 Dr",
            $"Expected en-IN formatting '1,23,456.78 Dr', got '{LedgerBalanceTextFormatter.FormatSigned(123456.78m)}'.");

        // Export workbook and verify XML control-char stripping, Opening Balance Variance note, MissingInTally amber style, and unreconciled red proof style
        var outPath = Path.Combine(Path.GetTempPath(), $"AAH-OBExport-{Guid.NewGuid():N}.xlsx");
        try
        {
            new PartyReconciliationWorkbookExporter().ExportWorkbook(outPath, result);
            var wb = new FlexibleWorkbookReader().Read(outPath, CancellationToken.None);
            Check(wb.Worksheets.Count == 5, $"Expected 5 valid sheets after control-char sanitization, got {wb.Worksheets.Count}.");

            using var zip = ZipFile.OpenRead(outPath);
            using var bridgeReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var bridgeXml = bridgeReader.ReadToEnd();
            Check(bridgeXml.Contains("Opening Balance Variance", StringComparison.OrdinalIgnoreCase) &&
                  bridgeXml.Contains("CHECK VARIANCE", StringComparison.OrdinalIgnoreCase) &&
                  bridgeXml.Contains("s=\"5\"", StringComparison.Ordinal),
                "Bridge Summary sheet must show Opening Balance Variance row and Red (style 5) unreconciled proof.");

            using var lineReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet2.xml")!.Open());
            var lineXml = lineReader.ReadToEnd();
            Check(lineXml.Contains("MissingInTally", StringComparison.Ordinal) && lineXml.Contains("s=\"4\"", StringComparison.Ordinal),
                "Line-Wise sheet must style MissingInTally as Amber (style 4).");
        }
        finally
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }
    }

    private static void TestHonestOpeningBalanceVarianceMonthlyDriftAndWorkbook()
    {
        using var env = new RepoBundle();
        TestHonestOpeningBalanceVarianceAndMonthlyDrift(env);
    }

    // (d) Multi-cluster Bridge Bucket NormalizedClusterKey == "", Dr/Cr direction split, Rounding Off, BOOKS_ONLY, Sundry Debtors customer classification, TallyAahMismatch clusters, Tally-only rounding drift, CrossLedger single-use
    private static void TestMultiClusterBridgeDirectionSplitRoundingAndCustomerClassification()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string supplier = "Multi Cluster Supplier";
        const string customer = "Alpha Builders";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Sundry Debtors", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Capital Account", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = supplier, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = 0m },
            new MasterRecord { Name = customer, Parent = "Sundry Debtors", Type = "Ledger", OpeningBalance = 0m },
            new MasterRecord { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger" },
            new MasterRecord { Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger" },
            new MasterRecord { Name = "Drawings", Parent = "Capital Account", Type = "Ledger" }
        ], markUserEdited: false);

        var company = new TallyCompanyInfo { CompanyKey = "CO-MC", Name = "MC Co", FinancialYear = fy };
        env.Tally.ConfirmLink(cid, company);

        // Single Drawings payment (1,500) to verify CrossLedger single-use (cannot match two identical 1,500 lines!)
        env.BankingState.Accounts.Add(new BankAccountRecord { Id = 1, ClientId = cid, FinancialYear = fy, BankName = "HDFC Bank", LedgerName = "HDFC Bank" });
        env.BankingState.Transactions.Add(new BankTransactionRecord
        {
            Id = 701, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
            Mode = "Payment", LedgerName = "Drawings", MappingStatus = "Mapped",
            TransactionDate = new DateTime(2025, 6, 10), ReferenceNumber = "UTR-DUP1",
            Narration = "MULTI CLUSTER PAID", Debit = 1500m, RecordStatus = "Active"
        });

        // AAH Purchase for rounding test (1000 vs Stmt 1001 -> InvoiceRounding) + AAH Purchase for Tally-only drift (2000 vs Stmt 2000 vs Tally 2001) + AAH-only Purchase (4000 -> MissingInStatement)
        env.PurchaseState.Records.AddRange(
        [
            new PurchaseImportRecord
            {
                PersistentId = 1, SupplierName = supplier, DocumentType = "Invoice", DocumentNumber = "INV-R1",
                DocumentDate = new DateTime(2025, 5, 1), GstDate = new DateTime(2025, 5, 1),
                TaxableValue = 1000m, DocumentValue = 1000m, PurchaseLedger = "Purchase @18%", Destination = "Purchase"
            },
            new PurchaseImportRecord
            {
                PersistentId = 2, SupplierName = supplier, DocumentType = "Invoice", DocumentNumber = "INV-TD1",
                DocumentDate = new DateTime(2025, 5, 2), GstDate = new DateTime(2025, 5, 2),
                TaxableValue = 2000m, DocumentValue = 2000m, PurchaseLedger = "Purchase @18%", Destination = "Purchase"
            },
            new PurchaseImportRecord
            {
                PersistentId = 3, SupplierName = supplier, DocumentType = "Invoice", DocumentNumber = "INV-ONLY-AAH",
                DocumentDate = new DateTime(2025, 5, 3), GstDate = new DateTime(2025, 5, 3),
                TaxableValue = 4000m, DocumentValue = 4000m, PurchaseLedger = "Purchase @18%", Destination = "Purchase"
            }
        ]);

        // Tally has INV-R1 (1000), INV-TD1 (2001 -> Tally-only +1 rounding drift!), and Tally-only Purchase INV-TONLY (3000)
        var xmlR1 = $"<VOUCHER><VOUCHERNUMBER>INV-R1</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME><ALLLEDGERENTRIES.LIST><LEDGERNAME>{supplier}</LEDGERNAME><AMOUNT>1000.00</AMOUNT></ALLLEDGERENTRIES.LIST><ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-1000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        var xmlTd1 = $"<VOUCHER><VOUCHERNUMBER>INV-TD1</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME><ALLLEDGERENTRIES.LIST><LEDGERNAME>{supplier}</LEDGERNAME><AMOUNT>2001.00</AMOUNT></ALLLEDGERENTRIES.LIST><ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-2001.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        var xmlTOnly = $"<VOUCHER><VOUCHERNUMBER>INV-TONLY</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME><ALLLEDGERENTRIES.LIST><LEDGERNAME>{supplier}</LEDGERNAME><AMOUNT>3000.00</AMOUNT></ALLLEDGERENTRIES.LIST><ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-3000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        env.Tally.UpsertVoucherIndexRecords(company.CompanyKey, fy,
        [
            new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "M1", Guid = "G1", VoucherDate = new DateTime(2025, 5, 1), VoucherType = "Purchase", VoucherNumber = "INV-R1", Reference = "INV-R1", PartyLedger = supplier, Amount = 1000m },
            new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "M2", Guid = "G2", VoucherDate = new DateTime(2025, 5, 2), VoucherType = "Purchase", VoucherNumber = "INV-TD1", Reference = "INV-TD1", PartyLedger = supplier, Amount = 2001m },
            new TallyVoucherIndexRecord { CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "M3", Guid = "G3", VoucherDate = new DateTime(2025, 5, 4), VoucherType = "Purchase", VoucherNumber = "INV-TONLY", Reference = "INV-TONLY", PartyLedger = supplier, Amount = 3000m }
        ]);
        env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
        [
            new TallyVoucherXmlSnapshot("M1", "G1", "Purchase", new DateTime(2025, 5, 1), xmlR1),
            new TallyVoucherXmlSnapshot("M2", "G2", "Purchase", new DateTime(2025, 5, 2), xmlTd1),
            new TallyVoucherXmlSnapshot("M3", "G3", "Purchase", new DateTime(2025, 5, 4), xmlTOnly)
        ]);

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, supplier);

        var stmt = new ParsedPartyStatement
        {
            FileName = "MC.pdf",
            PartyName = supplier,
            OpeningBalanceSigned = 0m,
            // -1001 -2000 -3000 +1200 +800 -2000 +1500 +1500 = -3001
            ClosingBalanceSigned = -3001m,
            Lines =
            [
                new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 5, 1), StatementType = "INV", OdnOrTaxDocNo = "INV-R1", Particulars = "Inv R1", BookCredit = 1001m },
                new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 5, 2), StatementType = "INV", OdnOrTaxDocNo = "INV-TD1", Particulars = "Inv TD1", BookCredit = 2000m },
                new ParsedStatementLine { LineNumber = 3, Date = new DateTime(2025, 5, 4), StatementType = "INV", OdnOrTaxDocNo = "INV-TONLY", Particulars = "Inv Tally Only", BookCredit = 3000m },
                // Multi-cluster DR NonGstCommercialDiscount (+1200 + +800 = +2000)
                new ParsedStatementLine { LineNumber = 4, Date = new DateTime(2025, 5, 10), StatementType = "CN", DocNo = "D1", RefTag = "PCC", Particulars = "Quantity Disc May", BookDebit = 1200m },
                new ParsedStatementLine { LineNumber = 5, Date = new DateTime(2025, 5, 11), StatementType = "CN", DocNo = "D2", RefTag = "PCC", Particulars = "Rate Diff Post Sales May", BookDebit = 800m },
                // Opposite-sign CR NonGstCommercialDiscount (-2000) -> MUST NOT cancel out DR bucket!
                new ParsedStatementLine { LineNumber = 6, Date = new DateTime(2025, 5, 12), StatementType = "DN", DocNo = "D3", RefTag = "PCC", Particulars = "MOU Disc Reversal May", BookCredit = 2000m },
                // Two identical 1,500 lines on same date: only ONE may consume Drawings Id=701!
                new ParsedStatementLine { LineNumber = 7, Date = new DateTime(2025, 6, 10), StatementType = "BR", PaymentRef = "UTR-DUP1", Particulars = "RTGS Paid 1", BookDebit = 1500m },
                new ParsedStatementLine { LineNumber = 8, Date = new DateTime(2025, 6, 10), StatementType = "BR", PaymentRef = "UTR-DUP1", Particulars = "RTGS Paid 2", BookDebit = 1500m }
            ]
        };

        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);
        var res = engine.Reconcile(stmt, snap);

        // 1. Multi-cluster DR bucket has NormalizedClusterKey == "" and opposite CR bucket is separate (not cancelled to 0!)
        var discBuckets = res.BridgeBuckets.Where(b => b.Bucket == DiscrepancyBucketKind.NonGstCommercialDiscount).ToArray();
        Check(discBuckets.Length == 2, $"Expected 2 direction-split NonGstCommercialDiscount buckets (DR & CR), got {discBuckets.Length}.");
        var drDisc = discBuckets.Single(b => b.SignedAdjustmentDelta > 0m);
        var crDisc = discBuckets.Single(b => b.SignedAdjustmentDelta < 0m);
        Check(drDisc.SignedAdjustmentDelta == 2000m && drDisc.NormalizedClusterKey == string.Empty && drDisc.EntryCount == 2,
            $"Multi-cluster DR bucket must keep both clusters with NormalizedClusterKey == '', got Delta={drDisc.SignedAdjustmentDelta}, Key='{drDisc.NormalizedClusterKey}', Count={drDisc.EntryCount}.");
        Check(crDisc.SignedAdjustmentDelta == -2000m && crDisc.NormalizedClusterKey.Contains("MOU_DISC", StringComparison.OrdinalIgnoreCase),
            $"Single-cluster CR bucket must stay separate at -2000 with MOU_DISC key, got Delta={crDisc.SignedAdjustmentDelta}, Key='{crDisc.NormalizedClusterKey}'.");

        // 2. InvoiceRounding suggests "Rounding Off"
        var rndBucket = res.BridgeBuckets.Single(b => b.Bucket == DiscrepancyBucketKind.InvoiceRounding);
        Check(rndBucket.SuggestedContraLedger == "Rounding Off",
            $"InvoiceRounding bucket must suggest 'Rounding Off', got '{rndBucket.SuggestedContraLedger}'.");

        // 3. MissingInStatement separated into BOOKS_ONLY with non-zero GrossCredit (4,000)
        var booksOnlyBucket = res.BridgeBuckets.Single(b => b.BucketKey.Contains("BOOKS_ONLY", StringComparison.OrdinalIgnoreCase));
        Check(booksOnlyBucket.SignedAdjustmentDelta == 4000m && booksOnlyBucket.GrossCredit == 4000m,
            $"MissingInStatement bucket must be BOOKS_ONLY with GrossCredit=4000, got Key='{booksOnlyBucket.BucketKey}', Delta={booksOnlyBucket.SignedAdjustmentDelta}, GrossCr={booksOnlyBucket.GrossCredit}.");

        // 4. Tally-only rounding drift (INV-TD1) is NOT Matched3Way
        var tdRow = res.LineMatches.Single(m => m.RowKey == "STMT-2");
        Check(tdRow.Status == LedgerMatchStatus.TallyAahMismatch,
            $"Tally-only ±1 rounding drift must not be Marked Matched3Way, got {tdRow.Status}.");

        // 5. Tally-only Purchase (INV-TONLY) infers PurchaseOrDebitNote AND appears in SimilarClusters
        var tOnlyRow = res.LineMatches.Single(m => m.RowKey == "STMT-3");
        Check(tOnlyRow.Status == LedgerMatchStatus.TallyAahMismatch && tOnlyRow.SuggestedAction == DirectVoucherActionKind.PurchaseOrDebitNote,
            $"Tally-only Purchase must infer PurchaseOrDebitNote, got Status={tOnlyRow.Status}, Action={tOnlyRow.SuggestedAction}.");
        Check(res.SimilarClusters.Any(c => c.RowKeys.Contains("STMT-3")),
            "TallyAahMismatch with StatementLine != null must be included in SimilarClusters.");

        // 6. Cross-ledger single-use: only 1 of STMT-7 / STMT-8 can be CrossLedgerAlert
        Check(res.CrossLedgerAlertCount == 1,
            $"One bank transaction must never match multiple statement lines; expected CrossLedgerAlertCount=1, got {res.CrossLedgerAlertCount}.");

        // 7. Bridge reconciles to 0.00
        Check(res.UnexplainedDifference == 0m,
            $"Expected UnexplainedDifference == 0.00m, got {res.UnexplainedDifference}.");

        // 8. Sundry Debtors customer classification -> SalesOrCreditNote / "Sales Accounts"
        var custSnap = bookSource.LoadPartyBookSnapshot(cid, fy, customer);
        var custStmt = new ParsedPartyStatement
        {
            FileName = "Cust.pdf",
            PartyName = customer,
            OpeningBalanceSigned = 0m,
            ClosingBalanceSigned = 5000m,
            Lines = [new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 6, 1), StatementType = "INV", OdnOrTaxDocNo = "S-101", Particulars = "Sales Supply", BookDebit = 5000m }]
        };
        var custRes = engine.Reconcile(custStmt, custSnap);
        var custRow = custRes.LineMatches.Single(m => m.RowKey == "STMT-1");
        Check(custRow.SuggestedAction == DirectVoucherActionKind.SalesOrCreditNote && custRow.SuggestedContraLedger == "Sales Accounts",
            $"Sundry Debtors INV must suggest SalesOrCreditNote + 'Sales Accounts', got Action={custRow.SuggestedAction}, Contra='{custRow.SuggestedContraLedger}'.");
    }

    // (e) Counter-ledger sorting (Deposits/Expenses BEFORE Sundry Debtors) + multi-level custom Tally groups + Bank OD/OCC precedence
    private static void TestCounterLedgerSortMultiLevelGroupHierarchyAndBankOd()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Current Assets", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Deposits (Asset)", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Cement Deposits", Parent = "Deposits (Asset)", Type = "Group" },
            new MasterRecord { Name = "Sundry Debtors", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Loans (Liability)", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Bank OD A/c", Parent = "Loans (Liability)", Type = "Group" },
            new MasterRecord { Name = "Working Capital OD", Parent = "Bank OD A/c", Type = "Group" },
            new MasterRecord { Name = "A S Construction", Parent = "Sundry Debtors", Type = "Ledger" },
            new MasterRecord { Name = "JSW Security Deposit", Parent = "Cement Deposits", Type = "Ledger" },
            new MasterRecord { Name = "Zebra Indirect Expense", Parent = "Indirect Expenses", Type = "Ledger" },
            new MasterRecord { Name = "SBI Overdraft", Parent = "Working Capital OD", Type = "Ledger" }
        ], markUserEdited: false);

        // Bank OD / OCC precedence over generic "BANK"
        Check(AccountingPartyLedgerBookSource.ClassifyNaturalSide("Bank OD A/c") == LedgerNaturalSide.LiabilitiesOrIncomes &&
              AccountingPartyLedgerBookSource.ClassifyNaturalSide("Bank OCC A/c") == LedgerNaturalSide.LiabilitiesOrIncomes &&
              AccountingPartyLedgerBookSource.ClassifyNaturalSide("Overdraft Facility") == LedgerNaturalSide.LiabilitiesOrIncomes,
            "Bank OD / OCC / Overdraft must classify as LiabilitiesOrIncomes (never ExpensesOrAssets).");

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var catalog = bookSource.GetMasterLedgerCatalog(cid, fy);
        var odItem = catalog.Single(x => x.Name == "SBI Overdraft");
        var depItem = catalog.Single(x => x.Name == "JSW Security Deposit");
        Check(odItem.NaturalSide == LedgerNaturalSide.LiabilitiesOrIncomes && odItem.RootCategory == "Liability",
            $"Multi-level custom group 'Working Capital OD' -> 'Bank OD A/c' must resolve to Liability, got Side={odItem.NaturalSide}, Root={odItem.RootCategory}.");
        Check(depItem.NaturalSide == LedgerNaturalSide.ExpensesOrAssets && depItem.RootCategory == "Asset",
            $"Multi-level custom group 'Cement Deposits' -> 'Deposits (Asset)' must resolve to Asset, got Side={depItem.NaturalSide}, Root={depItem.RootCategory}.");

        var actionService = new AccountingPartyVoucherActionService(
            bookSource, env.VerificationRepo, env.Journals, env.Banking, env.Purchases, env.Sales, env.Masters, env.LedgerTotals);
        var drLedgers = actionService.GetFilteredCounterLedgers(cid, fy, counterIsDebit: true, includeCrossSide: false);
        var idxDep = Array.FindIndex(drLedgers.ToArray(), l => l.Name == "JSW Security Deposit");
        var idxExp = Array.FindIndex(drLedgers.ToArray(), l => l.Name == "Zebra Indirect Expense");
        var idxDebtor = Array.FindIndex(drLedgers.ToArray(), l => l.Name == "A S Construction");
        Check(idxDep >= 0 && idxExp >= 0 && idxDebtor >= 0 && idxDep < idxDebtor && idxExp < idxDebtor,
            $"Deposits (Asset) and Indirect Expenses must sort BEFORE Sundry Debtors ('A S Construction'), got indices Dep={idxDep}, Exp={idxExp}, Debtor={idxDebtor}.");
        Check(!drLedgers.Any(l => l.Name == "SBI Overdraft"),
            "Bank OD liability must be excluded from natural Dr counter ledgers.");
    }

    // (f) Cash cross-ledger hit NEVER sent to bankingRepository.ApplyLedgerMapping + Bank remap populates real keys + Contra excluded
    private static void TestCashCrossLedgerRemapIsolationAndContraExclusion()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "Shree Cement Ltd";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Capital Account", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger" },
            new MasterRecord { Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger" },
            new MasterRecord { Name = "Drawings", Parent = "Capital Account", Type = "Ledger" }
        ], markUserEdited: false);

        env.BankingState.Accounts.Add(new BankAccountRecord { Id = 1, ClientId = cid, FinancialYear = fy, BankName = "HDFC Bank", LedgerName = "HDFC Bank" });
        env.BankingState.Transactions.AddRange(
        [
            new BankTransactionRecord { Id = 88, ClientId = cid, FinancialYear = fy, BankAccountId = 1, Mode = "Payment", LedgerName = "Drawings", TransactionDate = new DateTime(2025, 7, 10), Narration = "NEFT SHREE CEMENT", Debit = 4200m, RecordStatus = "Active" },
            new BankTransactionRecord { Id = 89, ClientId = cid, FinancialYear = fy, BankAccountId = 1, Mode = "Contra", LedgerName = "Cash", TransactionDate = new DateTime(2025, 7, 11), Narration = "CASH DEPOSIT SHREE", Debit = 1000m, RecordStatus = "Active" }
        ]);
        env.BankingState.CashEntries.AddRange(
        [
            new CashEntryRecord { Id = 77, ClientId = cid, FinancialYear = fy, EntryDate = new DateTime(2025, 7, 12), EntryLedger = "Drawings", MappedMasterLedger = "Drawings", CommonLedger = "Cash", VoucherType = "Payment", Debit = 3500m, Narration = "SHREE CASH PAID", Status = "Ready" },
            new CashEntryRecord { Id = 78, ClientId = cid, FinancialYear = fy, EntryDate = new DateTime(2025, 7, 13), EntryLedger = "Drawings", MappedMasterLedger = "Drawings", CommonLedger = "Cash", VoucherType = "Payment", Debit = 1500m, Narration = "SHREE DRAFT CASH", Status = "Draft" }
        ]);

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);

        Check(snap.OtherLedgerPaymentsAndReceipts.Any(x => x.SourceModule == "Cash" && x.RecordId == 77) &&
              !snap.OtherLedgerPaymentsAndReceipts.Any(x => x.RecordId == 78) &&
              !snap.OtherLedgerPaymentsAndReceipts.Any(x => x.RecordId == 89),
            "Cross-ledger candidates must include Ready Cash (77) and exclude Draft Cash (78) and Bank Contra (89).");

        var actionService = new AccountingPartyVoucherActionService(
            bookSource, env.VerificationRepo, env.Journals, env.Banking, env.Purchases, env.Sales, env.Masters, env.LedgerTotals);

        // 1. Remap Cash hit -> NEVER calls ApplyLedgerMapping (Bank table)!
        var cashRemap = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid,
            FinancialYear = fy,
            PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.BankLedgerRemap,
            BankRemapTarget = new CrossLedgerCandidateEntry { SourceModule = "Cash", RecordId = 77, MappedLedgerName = "Drawings", Debit = 3500m, Date = new DateTime(2025, 7, 12) }
        }).GetAwaiter().GetResult();

        Check(cashRemap.Success && cashRemap.RemappedBankCount == 1 && env.BankingState.ApplyLedgerMappingCalls == 0,
            $"Cash cross-ledger remap must NEVER call bankingRepository.ApplyLedgerMapping (calls={env.BankingState.ApplyLedgerMappingCalls}).");
        var updatedCash = env.BankingState.CashEntries.Single(c => c.Id == 77);
        Check(updatedCash.EntryLedger == party && updatedCash.MappedMasterLedger == party,
            $"Cash entry 77 must be updated to '{party}', got EntryLedger='{updatedCash.EntryLedger}', Mapped='{updatedCash.MappedMasterLedger}'.");

        // 2. Remap Bank hit -> populates real non-blank BankLedgerMapping keys
        var bankRemap = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid,
            FinancialYear = fy,
            PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.BankLedgerRemap,
            BankRemapTarget = new CrossLedgerCandidateEntry { SourceModule = "Banking", RecordId = 88, MappedLedgerName = "Drawings", Debit = 4200m, Date = new DateTime(2025, 7, 10) }
        }).GetAwaiter().GetResult();

        Check(bankRemap.Success && env.BankingState.ApplyLedgerMappingCalls == 1 &&
              env.BankingState.LastBankMapping is { } m &&
              !string.IsNullOrWhiteSpace(m.BankFilter) &&
              !string.IsNullOrWhiteSpace(m.VoucherType) &&
              !string.IsNullOrWhiteSpace(m.SummaryName) &&
              !string.IsNullOrWhiteSpace(m.NarrationPattern) &&
              m.SourceLedgerName == "Drawings",
            "Bank remap must populate real non-blank BankFilter/VoucherType/SummaryName/NarrationPattern/SourceLedgerName keys.");
    }

    // (g) SyncToTally (no duplicate AAH journals, scoped dates), duplicate LV journal guard, singular destinations, and Tally XML 2x/cancelled/ISDEEMEDPOSITIVE hardening
    private static void TestSyncToTallyDuplicateGuardVoucherDestinationsAndTallyXml()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "Sync Guard Party";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Sales Accounts", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = -5000m, Source = "Live Tally" },
            new MasterRecord { Name = "Discount Received", Parent = "Indirect Incomes", Type = "Ledger" },
            new MasterRecord { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger" },
            new MasterRecord { Name = "Sales @18%", Parent = "Sales Accounts", Type = "Ledger" }
        ], markUserEdited: false);

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);

        // Unlinked client must report 0.00 Tally Opening & Closing
        var unlinkedSnap = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        Check(unlinkedSnap.TallyOpeningBalance == 0m && unlinkedSnap.TallyClosingBalance == 0m,
            $"Unlinked client must have TallyOpening=0 and TallyClosing=0, got Open={unlinkedSnap.TallyOpeningBalance}, Close={unlinkedSnap.TallyClosingBalance}.");

        // 1. SyncToTally: zero new AAH journals, zero narration rules, scoped (minDate, maxDate)
        DirectVoucherActionKind? syncKind = null;
        DateTime? syncMin = null;
        DateTime? syncMax = null;
        var syncReturn = 2;
        var actionService = new AccountingPartyVoucherActionService(
            bookSource, env.VerificationRepo, env.Journals, env.Banking, env.Purchases, env.Sales, env.Masters, env.LedgerTotals,
            (_, _, k, f, t, _) => { syncKind = k; syncMin = f; syncMax = t; return Task.FromResult(syncReturn); });

        var syncRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid,
            FinancialYear = fy,
            PartyLedgerName = party,
            VendorGstinOrKey = party,
            ActionKind = DirectVoucherActionKind.SyncToTally,
            NormalizedClusterKey = "CN|CASH_DISC",
            LearnNarrationRule = true,
            TargetLines =
            [
                new LedgerVerificationLineMatch { RowKey = "T1", Date = new DateTime(2025, 7, 10), AahEntries = [new PartyLedgerBookEntry { SourceModule = "JOURNAL|MANUAL|1", Date = new DateTime(2025, 7, 10), VoucherType = "Journal", Debit = 500m }] },
                new LedgerVerificationLineMatch { RowKey = "T2", Date = new DateTime(2025, 8, 20), AahEntries = [new PartyLedgerBookEntry { SourceModule = "JOURNAL|MANUAL|2", Date = new DateTime(2025, 8, 20), VoucherType = "Journal", Debit = 700m }] }
            ]
        }).GetAwaiter().GetResult();

        Check(syncRes.Success && syncRes.CreatedVoucherCount == 0 && syncRes.ExportedOrQueuedToTallyCount == 2 &&
              env.JournalState.Vouchers.Count == 0 && env.VerificationRepo.GetNarrationRules().Count == 0 &&
              syncKind == DirectVoucherActionKind.JournalVoucher &&
              syncMin == new DateTime(2025, 7, 10) && syncMax == new DateTime(2025, 8, 20) &&
              syncRes.Message == "Synced 2 voucher(s) to Tally.",
            $"SyncToTally contract failed: Success={syncRes.Success}, Created={syncRes.CreatedVoucherCount}, Kind={syncKind}, Range=[{syncMin:yyyy-MM-dd}..{syncMax:yyyy-MM-dd}], Msg='{syncRes.Message}'.");

        syncReturn = 0;
        var offlineSyncRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party, ActionKind = DirectVoucherActionKind.SyncToTally,
            VoucherDate = new DateTime(2025, 9, 1)
        }).GetAwaiter().GetResult();
        Check(!offlineSyncRes.Success && offlineSyncRes.Message.Contains("Tally is offline", StringComparison.OrdinalIgnoreCase),
            $"Offline SyncToTally must return Success=false with explicit offline message, got Success={offlineSyncRes.Success}, Msg='{offlineSyncRes.Message}'.");

        // 2. Duplicate LV Journal prevention + offline saved-in-AAH message
        var jvReq = new DirectVoucherDraftRequest
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party, VendorGstinOrKey = party,
            ActionKind = DirectVoucherActionKind.JournalVoucher, VoucherType = "Journal",
            VoucherDate = new DateTime(2025, 6, 15), CounterLedgerName = "Discount Received", CounterIsDebit = false,
            Amount = 950m, ReferenceNumber = "DUP-REF-1", Narration = "Dup Guard Test", QueueOrExportToTally = true
        };
        var firstJv = actionService.ExecuteAsync(jvReq).GetAwaiter().GetResult();
        var secondJv = actionService.ExecuteAsync(jvReq).GetAwaiter().GetResult();
        Check(firstJv.Success && firstJv.CreatedVoucherCount == 1 && firstJv.Message.Contains("queued for export", StringComparison.OrdinalIgnoreCase),
            $"First LV Journal should succeed with offline queued note, got Success={firstJv.Success}, Msg='{firstJv.Message}'.");
        Check(!secondJv.Success && secondJv.CreatedVoucherCount == 0 && env.JournalState.Vouchers.Count == 1,
            $"Duplicate LV Journal must be prevented (Success=false, Count=1), got Success={secondJv.Success}, Total={env.JournalState.Vouchers.Count}.");

        // 3. Self-posting & empty counter ledger (even with PreviewLines populated) must throw
        var selfThrew = false;
        try
        {
            actionService.ExecuteAsync(new DirectVoucherDraftRequest
            {
                ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
                ActionKind = DirectVoucherActionKind.JournalVoucher, CounterLedgerName = party, Amount = 100m, VoucherDate = DateTime.Today
            }).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException) { selfThrew = true; }
        Check(selfThrew, "Self-posting (CounterLedgerName == PartyLedgerName) must be rejected.");

        var emptyCounterThrew = false;
        try
        {
            actionService.ExecuteAsync(new DirectVoucherDraftRequest
            {
                ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
                ActionKind = DirectVoucherActionKind.JournalVoucher, CounterLedgerName = "", Amount = 100m, VoucherDate = DateTime.Today,
                PreviewLines = [new DirectVoucherLineDraft { DrCr = "Dr", LedgerName = party, Amount = 100m, IsAnchorParty = true }]
            }).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException) { emptyCounterThrew = true; }
        Check(emptyCounterThrew, "Empty CounterLedgerName must be rejected even when PreviewLines is non-empty.");

        // 4. PurchaseOrDebitNote & SalesOrCreditNote: strict ActionKind dispatch + singular destinations + ImportMode="Manual Import"
        var dnRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.PurchaseOrDebitNote,
            VoucherType = "Journal", // Default VoucherType must NOT hijack PurchaseOrDebitNote!
            VoucherDate = new DateTime(2025, 7, 1), CounterLedgerName = "Purchase @18%", CounterIsDebit = false, // Party Dr -> Debit Note
            Amount = 1100m, ReferenceNumber = "DN-01", Narration = "Supplier Return", CrossSideConfirmed = true, QueueOrExportToTally = false
        }).GetAwaiter().GetResult();
        Check(dnRes.Success && env.PurchaseState.Records.Count == 1 &&
              env.PurchaseState.Records[0].Destination == PurchaseTreatmentPolicy.DebitNoteDestination &&
              env.PurchaseState.Records[0].ImportMode == "Manual Import" &&
              env.PurchaseState.LastManualResult?.DebitNoteRows == 1,
            $"PurchaseOrDebitNote must dispatch strictly by ActionKind and use singular 'Debit Note' + ImportMode='Manual Import', got Dest='{env.PurchaseState.Records.FirstOrDefault()?.Destination}', Mode='{env.PurchaseState.Records.FirstOrDefault()?.ImportMode}'.");

        var cnRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.SalesOrCreditNote,
            VoucherType = "Credit Note",
            VoucherDate = new DateTime(2025, 7, 2), CounterLedgerName = "Sales @18%", CounterIsDebit = true, // Party Cr -> Credit Note
            Amount = 800m, ReferenceNumber = "CN-01", Narration = "Customer Return", CrossSideConfirmed = true, QueueOrExportToTally = false
        }).GetAwaiter().GetResult();
        Check(cnRes.Success && env.SalesState.Records.Count == 1 &&
              env.SalesState.Records[0].Destination == "Credit Note" &&
              env.SalesState.LastManualResult?.CreditNoteRows == 1,
            $"SalesOrCreditNote must use singular 'Credit Note' and populate CreditNoteRows=1, got Dest='{env.SalesState.Records.FirstOrDefault()?.Destination}', CreditNoteRows={env.SalesState.LastManualResult?.CreditNoteRows}.");

        // 5. Tally XML: ALLLEDGERENTRIES.LIST + LEDGERENTRIES.LIST no 2x double count, ISDEEMEDPOSITIVE respected, cancelled/optional skipped
        var partyKey = TallyMasterIdentity.Key(party);
        var dualListXml =
            $"<VOUCHER><ALLLEDGERENTRIES.LIST><LEDGERNAME>{party}</LEDGERNAME><ISDEEMEDPOSITIVE>Yes</ISDEEMEDPOSITIVE><AMOUNT>2500.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            $"<LEDGERENTRIES.LIST><LEDGERNAME>{party}</LEDGERNAME><ISDEEMEDPOSITIVE>Yes</ISDEEMEDPOSITIVE><AMOUNT>2500.00</AMOUNT></LEDGERENTRIES.LIST></VOUCHER>";
        Check(AccountingPartyLedgerBookSource.TryExtractLedgerAmountsFromTallyXml(dualListXml, partyKey, out var dr1, out var cr1, out _) &&
              dr1 == 2500m && cr1 == 0m,
            $"Tally XML with both ALLLEDGERENTRIES.LIST and LEDGERENTRIES.LIST + ISDEEMEDPOSITIVE=Yes must extract 1x Dr 2500 (not 5000), got Dr={dr1}, Cr={cr1}.");

        var cancelledXml =
            $"<VOUCHER><ISCANCELLED>Yes</ISCANCELLED><ALLLEDGERENTRIES.LIST><LEDGERNAME>{party}</LEDGERNAME><AMOUNT>-9000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        Check(!AccountingPartyLedgerBookSource.TryExtractLedgerAmountsFromTallyXml(cancelledXml, partyKey, out var dr2, out var cr2, out _) &&
              dr2 == 0m && cr2 == 0m,
            "Cancelled Tally XML voucher must be skipped completely.");
    }

    // (h) DeleteFormatProfile & DeleteNarrationRule + Learned rule lookup across BOTH PartyGstin & VendorNameKey (GSTIN prioritized)
    private static void TestDeleteProfileRuleAndLearnedRuleGstinFallback()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "Rule Lookup Supplier";
        const string gstin = "29AABCR1234F1Z5";

        // 1. DeleteFormatProfile & DeleteNarrationRule
        env.VerificationRepo.SaveFormatProfile(new PartyStatementFormatProfile
        {
            LayoutSignature = "SIG-DEL-TEST",
            VendorNameKey = "RULE_LOOKUP_SUPPLIER",
            VendorGstin = gstin,
            DisplayName = "Delete Test Profile",
            Perspective = StatementPerspective.VendorMirror
        });
        var savedProfile = env.VerificationRepo.GetFormatProfiles().Single(p => p.LayoutSignature == "SIG-DEL-TEST");
        Check(env.VerificationRepo.DeleteFormatProfile(savedProfile.PersistentId), "DeleteFormatProfile must return true when deleting existing row.");
        Check(!env.VerificationRepo.DeleteFormatProfile(savedProfile.PersistentId), "Second DeleteFormatProfile must return false.");
        Check(!env.VerificationRepo.GetFormatProfiles().Any(p => p.PersistentId == savedProfile.PersistentId), "Deleted format profile must no longer exist.");

        env.VerificationRepo.SaveNarrationRule(new PartyStatementNarrationRule
        {
            VendorGstinOrKey = "RULE_LOOKUP_SUPPLIER",
            NormalizedPattern = "CN|CUSTOM_SCHEME",
            StatementVoucherType = "CN",
            Bucket = DiscrepancyBucketKind.NonGstCommercialDiscount,
            ActionKind = DirectVoucherActionKind.JournalVoucher,
            TargetLedger = "Vendor Name Rule Ledger",
            IsUserConfirmed = true
        });
        var savedRule = env.VerificationRepo.GetNarrationRules("RULE_LOOKUP_SUPPLIER").Single(r => r.NormalizedPattern == "CN|CUSTOM_SCHEME");

        // 2. Engine finds rule saved under VendorNameKey even when books.PartyGstin is populated
        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", Gstin = gstin }
        ], markUserEdited: false);

        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);

        var stmt = new ParsedPartyStatement
        {
            FileName = "Rule.pdf",
            PartyName = party,
            OpeningBalanceSigned = 0m,
            ClosingBalanceSigned = 500m,
            FormatProfile = new PartyStatementFormatProfile { VendorNameKey = "RULE_LOOKUP_SUPPLIER" },
            Lines = [new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 8, 1), StatementType = "CN", NormalizedClusterKey = "CN|CUSTOM_SCHEME", Particulars = "Custom Scheme", BookDebit = 500m }]
        };

        var r1 = engine.Reconcile(stmt, snap);
        Check(r1.LineMatches[0].SuggestedContraLedger == "Vendor Name Rule Ledger",
            $"Learned rule saved under VendorNameKey must not be orphaned when PartyGstin is set, got '{r1.LineMatches[0].SuggestedContraLedger}'.");

        // 3. Adding a GSTIN-scoped rule takes priority over VendorNameKey rule
        env.VerificationRepo.SaveNarrationRule(new PartyStatementNarrationRule
        {
            VendorGstinOrKey = gstin,
            NormalizedPattern = "CN|CUSTOM_SCHEME",
            StatementVoucherType = "CN",
            Bucket = DiscrepancyBucketKind.NonGstCommercialDiscount,
            ActionKind = DirectVoucherActionKind.JournalVoucher,
            TargetLedger = "GSTIN Priority Ledger",
            IsUserConfirmed = true
        });
        var r2 = engine.Reconcile(stmt, snap);
        Check(r2.LineMatches[0].SuggestedContraLedger == "GSTIN Priority Ledger",
            $"GSTIN-matched narration rule must take priority over VendorNameKey rule, got '{r2.LineMatches[0].SuggestedContraLedger}'.");

        // 4. DeleteNarrationRule removes the rule cleanly
        Check(env.VerificationRepo.DeleteNarrationRule(savedRule.PersistentId), "DeleteNarrationRule must return true for existing rule.");
        Check(!env.VerificationRepo.DeleteNarrationRule(savedRule.PersistentId), "Second DeleteNarrationRule must return false.");
    }

    // (i) Duplicate narration tokens collapse cleanly
    private static void TestDuplicateNarrationTokenCollapse()
    {
        var csvPath = Path.Combine(Path.GetTempPath(), $"AAH-DupNarration-{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(csvPath,
                "Date,Type,DocNo,Particulars,Debit,Credit,Balance\n" +
                "31.03.2026,CN,1001,SD INT. - FY 25-26 SD INT. - FY 25-26,0.00,1094.00,1094.00\n" +
                "31.03.2026,DN,1002,TDS ON SD-FY 25-26 TDS ON SD-FY 25-26,109.00,0.00,985.00\n" +
                "10.05.2025,BR,1003,pay_QoAbq7E2G9Piz8 - pay_ pay_QoAbq7E2G9Piz8,0.00,5000.00,5985.00\n" +
                "12.05.2025,BR,1004,IDFB535456850530 - IDFB53 IDFB535456850530,0.00,3000.00,8985.00\n",
                Encoding.UTF8);

            var parsed = new PartyStatementFormatAnalyzer()
                .ParseAsync(csvPath, perspectiveOverride: StatementPerspective.DirectBooks)
                .GetAwaiter().GetResult();

            Check(parsed.Lines.Count == 4, $"Expected 4 lines in duplicate-narration CSV, got {parsed.Lines.Count}.");
            Check(parsed.Lines[0].Particulars == "SD INT. - FY 25-26",
                $"Expected collapsed 'SD INT. - FY 25-26', got '{parsed.Lines[0].Particulars}'.");
            Check(parsed.Lines[1].Particulars == "TDS ON SD-FY 25-26",
                $"Expected collapsed 'TDS ON SD-FY 25-26', got '{parsed.Lines[1].Particulars}'.");
            Check(parsed.Lines[2].Particulars == "pay_QoAbq7E2G9Piz8",
                $"Expected collapsed 'pay_QoAbq7E2G9Piz8', got '{parsed.Lines[2].Particulars}'.");
            Check(parsed.Lines[3].Particulars == "IDFB535456850530",
                $"Expected collapsed 'IDFB535456850530', got '{parsed.Lines[3].Particulars}'.");
        }
        finally
        {
            try { if (File.Exists(csvPath)) File.Delete(csvPath); } catch { }
        }
    }

    private static void TestInlineNewLedgerAndDeferredBackgroundSync()
    {
        using var env = new RepoBundle();
        var cid = 17L;
        var fy = "2025-26";
        var party = "Test Supply Co";
        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger" },
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group" }
        ]);

        var syncCalls = 0;
        DateTime? lastSyncMin = null;
        DateTime? lastSyncMax = null;
        var bookSource = new AccountingPartyLedgerBookSource(env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var actionService = new AccountingPartyVoucherActionService(
            bookSource, env.VerificationRepo, env.Journals, env.Banking, env.Purchases, env.Sales, env.Masters, env.LedgerTotals,
            (_, _, _, minDt, maxDt, _) =>
            {
                syncCalls++;
                lastSyncMin = minDt;
                lastSyncMax = maxDt;
                return Task.FromResult(1);
            });

        // 1) Cross-side check applies to inline new ledgers too (Income group on Dr side must halt unless confirmed)
        var crossNew = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid,
            FinancialYear = fy,
            PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.JournalVoucher,
            VoucherType = "Journal",
            VoucherDate = new DateTime(2025, 10, 12),
            CounterLedgerName = "Brand New Income Ledger",
            CreateCounterLedgerIfMissing = true,
            NewCounterLedgerParentGroup = "Indirect Incomes",
            CounterIsDebit = true,
            Amount = 750m,
            Narration = "Cross-side inline ledger test",
            CrossSideConfirmed = false
        }).GetAwaiter().GetResult();
        Check(!crossNew.Success && crossNew.RequiresCrossSideConfirmation,
            "Inline new ledger under Indirect Incomes on Dr side must require cross-side confirmation.");

        // 2) Natural Dr group ("Indirect Expenses") with QueueOrExportToTally=false creates master & skips Tally
        var createRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid,
            FinancialYear = fy,
            PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.JournalVoucher,
            VoucherType = "Journal",
            VoucherDate = new DateTime(2025, 10, 12),
            CounterLedgerName = "Freight & Coolie Charges",
            CreateCounterLedgerIfMissing = true,
            NewCounterLedgerParentGroup = "Indirect Expenses",
            CounterIsDebit = true,
            Amount = 750m,
            Narration = "Freight reimbursement",
            QueueOrExportToTally = false,
            DeferTallySyncToCaller = true
        }).GetAwaiter().GetResult();

        Check(createRes.Success && createRes.CreatedVoucherCount == 1 && createRes.CreatedNewCounterLedger && !createRes.TallySyncDeferredToBackground && syncCalls == 0,
            $"Expected inline master creation without Tally blocking, got success={createRes.Success}, newLedger={createRes.CreatedNewCounterLedger}, deferred={createRes.TallySyncDeferredToBackground}, syncCalls={syncCalls}.");
        var createdMaster = env.Masters.Get(cid, fy, includeArchived: false).FirstOrDefault(m => m.Name == "Freight & Coolie Charges");
        Check(createdMaster is not null && createdMaster.Parent == "Indirect Expenses",
            $"Expected new ledger parent 'Indirect Expenses', got '{createdMaster?.Parent ?? "null"}'.");

        // 3) Optional Tally sync + DeferTallySyncToCaller=true returns immediately and leaves actual sync to background runner
        var groups = actionService.GetAvailableLedgerGroups(cid, fy);
        Check(groups.Contains("Indirect Expenses", StringComparer.OrdinalIgnoreCase) && groups.Contains("Sundry Creditors", StringComparer.OrdinalIgnoreCase),
            "GetAvailableLedgerGroups must return standard + client Tally groups.");

        var deferRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid,
            FinancialYear = fy,
            PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.JournalVoucher,
            VoucherType = "Journal",
            VoucherDate = new DateTime(2025, 11, 5),
            CounterLedgerName = "Freight & Coolie Charges",
            CounterIsDebit = true,
            Amount = 1250m,
            ReferenceNumber = "FR-1105",
            Narration = "Deferred background sync check",
            QueueOrExportToTally = true,
            DeferTallySyncToCaller = true
        }).GetAwaiter().GetResult();

        Check(deferRes.Success && deferRes.CreatedVoucherCount == 1 && deferRes.TallySyncDeferredToBackground && syncCalls == 0,
            $"Expected deferred sync without blocking ExecuteAsync, got deferred={deferRes.TallySyncDeferredToBackground}, syncCalls={syncCalls}.");

        var bgSynced = actionService.SyncSavedActionToTallyAsync(
            cid, fy, DirectVoucherActionKind.JournalVoucher,
            deferRes.SyncMinDate, deferRes.SyncMaxDate,
            false, null, null, false, null, null).GetAwaiter().GetResult();
        Check(bgSynced == 1 && syncCalls == 1 && lastSyncMin == new DateTime(2025, 11, 5) && lastSyncMax == new DateTime(2025, 11, 5),
            $"SyncSavedActionToTallyAsync must run scoped background sync cleanly (synced={bgSynced}, calls={syncCalls}).");
    }

    private static void TestHeartbeatAlterIdActiveLinkageAndAutoUpdate()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "Sri Vinayaka Cement Agency";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group", Source = "Live Tally", TallyMasterId = "10" },
            new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "11" },
            new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group", Source = "Live Tally", TallyMasterId = "12" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger", OpeningBalance = 0m, Source = "Live Tally", TallyMasterId = "210" },
            new MasterRecord { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "211" },
            new MasterRecord { Name = "SBI Current", Parent = "Bank Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "212" }
        ], markUserEdited: false);

        var company = new TallyCompanyInfo
        {
            CompanyKey = "HEARTBEAT-CO-17",
            Name = "Demo Hardware Co",
            FinancialYear = fy
        };
        env.Tally.ConfirmLink(cid, company);

        env.BankingState.Accounts.Add(new BankAccountRecord
        {
            Id = 1, ClientId = cid, FinancialYear = fy, BankName = "SBI Current", AccountType = "Current", LedgerName = "SBI Current"
        });
        env.PurchaseState.Records.Add(new PurchaseImportRecord
        {
            PersistentId = 101,
            SupplierName = party,
            DocumentType = "Invoice",
            DocumentNumber = "INV-1001",
            DocumentDate = new DateTime(2025, 6, 10),
            GstDate = new DateTime(2025, 6, 10),
            TaxableValue = 10000m,
            DocumentValue = 10000m,
            PurchaseLedger = "Purchase @18%",
            Destination = "Purchase",
            ReconciliationStatus = "Matched"
        });
        env.BankingState.Transactions.Add(new BankTransactionRecord
        {
            Id = 201,
            ClientId = cid,
            FinancialYear = fy,
            BankAccountId = 1,
            Mode = "Payment",
            LedgerName = party,
            MappingStatus = "Mapped",
            TransactionDate = new DateTime(2025, 6, 20),
            ReferenceNumber = "UTR-1002",
            Narration = "NEFT Payment",
            Debit = 4000m,
            RecordStatus = "Active"
        });

        // Initial baseline at ALTERID 1000: only INV-1001 exists in Tally; payment UTR-1002 is still missing in Tally.
        var purXml =
            "<VOUCHER><VOUCHERNUMBER>INV-1001</VOUCHERNUMBER><VOUCHERTYPENAME>Purchase</VOUCHERTYPENAME>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Sri Vinayaka Cement Agency</LEDGERNAME><AMOUNT>10000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Purchase @18%</LEDGERNAME><AMOUNT>-10000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        env.Tally.UpsertVoucherIndexRecords(company.CompanyKey, fy,
        [
            new TallyVoucherIndexRecord
            {
                CompanyKey = company.CompanyKey,
                FinancialYear = fy,
                MasterId = "1001",
                Guid = "G1001",
                AlterId = "1000",
                VoucherDate = new DateTime(2025, 6, 10),
                VoucherType = "Purchase",
                VoucherNumber = "INV-1001",
                Reference = "INV-1001",
                PartyLedger = party,
                DebitLedgers = "Purchase @18%",
                CreditLedgers = party,
                Amount = 10000m
            }
        ]);
        env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
        [
            new TallyVoucherXmlSnapshot("1001", "G1001", "Purchase", new DateTime(2025, 6, 10), purXml)
        ]);
        env.Tally.UpsertBankSyncState(new TallyBankSyncState
        {
            ClientId = cid,
            FinancialYear = fy,
            CompanyKey = company.CompanyKey,
            LastTallyChangeToken = "1000:1",
            LastVoucherCount = 1,
            LastFyVoucherCount = 1,
            LastAlterId = 1000,
            LastFullSyncUtc = DateTime.UtcNow,
            LastIncrementalSyncUtc = DateTime.UtcNow,
            LastStatus = "Baseline ALTERID 1000"
        });

        var statement = new ParsedPartyStatement
        {
            FileName = "Vinayaka_Stmt.csv",
            SourceFormat = "CSV",
            PartyName = party,
            Perspective = StatementPerspective.VendorMirror,
            OpeningBalanceSigned = 0m,
            ClosingBalanceSigned = -6000m,
            Lines =
            [
                new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 6, 10), StatementType = "RE", OdnOrTaxDocNo = "INV-1001", Particulars = "Purchase INV-1001", BookCredit = 10000m, StatementDebit = 10000m, StatementRunningBalance = -10000m },
                new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 6, 20), StatementType = "DZ", PaymentRef = "UTR-1002", Particulars = "NEFT Payment", BookDebit = 4000m, StatementCredit = 4000m, StatementRunningBalance = -6000m }
            ]
        };

        var bookSource = new AccountingPartyLedgerBookSource(
            env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo);
        var engine = new LedgerVerificationEngine(
            new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);

        var initialBooks = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        var initialResult = engine.Reconcile(statement, initialBooks);
        Check(initialResult.TallyClosingBalance == -10000m,
            $"Expected initial Tally closing -10000 at ALTERID 1000, got {initialResult.TallyClosingBalance}.");
        Check(initialResult.LineMatches.Any(m => m.Status == LedgerMatchStatus.MissingInTally && m.StatementLine?.PaymentRef == "UTR-1002"),
            "Payment UTR-1002 must start as MissingInTally before heartbeat ALTERID 1001 arrives.");

        // Simulate 5-second heartbeat collecting ALTERID 1001 with newly added Tally payment voucher.
        var payXml =
            "<VOUCHER><VOUCHERNUMBER>PMT-1002</VOUCHERNUMBER><VOUCHERTYPENAME>Payment</VOUCHERTYPENAME>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Sri Vinayaka Cement Agency</LEDGERNAME><AMOUNT>-4000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>SBI Current</LEDGERNAME><AMOUNT>4000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        env.Tally.UpsertVoucherIndexRecords(company.CompanyKey, fy,
        [
            new TallyVoucherIndexRecord
            {
                CompanyKey = company.CompanyKey,
                FinancialYear = fy,
                MasterId = "1002",
                Guid = "G1002",
                AlterId = "1001",
                VoucherDate = new DateTime(2025, 6, 20),
                VoucherType = "Payment",
                VoucherNumber = "PMT-1002",
                Reference = "UTR-1002",
                PartyLedger = party,
                DebitLedgers = party,
                CreditLedgers = "SBI Current",
                Amount = 4000m
            }
        ]);
        env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
        [
            new TallyVoucherXmlSnapshot("1002", "G1002", "Payment", new DateTime(2025, 6, 20), payXml)
        ]);
        env.Tally.UpsertBankSyncState(new TallyBankSyncState
        {
            ClientId = cid,
            FinancialYear = fy,
            CompanyKey = company.CompanyKey,
            LastTallyChangeToken = "1001:2",
            LastVoucherCount = 2,
            LastFyVoucherCount = 2,
            LastAlterId = 1001,
            LastFullSyncUtc = DateTime.UtcNow,
            LastIncrementalSyncUtc = DateTime.UtcNow,
            LastStatus = "Heartbeat delta ALTERID 1001"
        });

        var catalogAt1001 = bookSource.ListPartyLedgers(cid, fy);
        var catalogRow1001 = catalogAt1001.FirstOrDefault(r => r.PartyLedgerName == party);
        Check(catalogRow1001 is not null && catalogRow1001.TallyClosingBalance == -6000m,
            $"Catalog must reflect updated Tally closing -6000 at ALTERID 1001, got {catalogRow1001?.TallyClosingBalance}.");
        var booksAt1001 = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        var resultAt1001 = engine.Reconcile(statement, booksAt1001);
        Check(resultAt1001.TallyClosingBalance == -6000m &&
              resultAt1001.Matched3WayCount == 2 &&
              resultAt1001.ActionRequiredCount == 0,
            $"ALTERID 1001 must flip both lines to Matched3Way cleanly (Tally={resultAt1001.TallyClosingBalance}, Matched={resultAt1001.Matched3WayCount}, Actions={resultAt1001.ActionRequiredCount}).");

        // Simulate Tally cancelling PMT-1002 at ALTERID 1002 (voucher count stays 2, only XML cancellation flag + ALTERID change).
        var cancelledPayXml =
            "<VOUCHER><ISCANCELLED>Yes</ISCANCELLED><VOUCHERNUMBER>PMT-1002</VOUCHERNUMBER><VOUCHERTYPENAME>Payment</VOUCHERTYPENAME>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Sri Vinayaka Cement Agency</LEDGERNAME><AMOUNT>-4000.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>SBI Current</LEDGERNAME><AMOUNT>4000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
        [
            new TallyVoucherXmlSnapshot("1002", "G1002", "Payment", new DateTime(2025, 6, 20), cancelledPayXml)
        ]);
        env.Tally.UpsertBankSyncState(new TallyBankSyncState
        {
            ClientId = cid,
            FinancialYear = fy,
            CompanyKey = company.CompanyKey,
            LastTallyChangeToken = "1002:2",
            LastVoucherCount = 2,
            LastFyVoucherCount = 2,
            LastAlterId = 1002,
            LastFullSyncUtc = DateTime.UtcNow,
            LastIncrementalSyncUtc = DateTime.UtcNow,
            LastStatus = "Heartbeat delta ALTERID 1002 (voucher cancelled)"
        });

        var booksAt1002 = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        var resultAt1002 = engine.Reconcile(statement, booksAt1002);
        Check(resultAt1002.TallyClosingBalance == -10000m &&
              resultAt1002.LineMatches.Any(m => m.Status == LedgerMatchStatus.MissingInTally && m.StatementLine?.PaymentRef == "UTR-1002"),
            $"ALTERID 1002 voucher cancellation must immediately update Ledger Verification back to MissingInTally (-10000), got {resultAt1002.TallyClosingBalance}.");

        // Source-level active heartbeat linkage contract checks
        DirectoryInfo? root = new(Environment.CurrentDirectory);
        while (root is not null &&
               !File.Exists(Path.Combine(root.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "ViewModels", "LedgerVerificationViewModel.cs")))
        {
            root = root.Parent;
        }
        Check(root is not null, "Desktop source root must be discoverable for active heartbeat contract verification.");

        var coordPath = Path.Combine(root!.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "Services", "TallyLiveConnectionCoordinator.cs");
        var vmPath = Path.Combine(root.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "ViewModels", "LedgerVerificationViewModel.cs");
        var mainVmPath = Path.Combine(root.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "ViewModels", "MainWindowViewModel.cs");

        var coordCode = File.ReadAllText(coordPath);
        var vmCode = File.ReadAllText(vmPath);
        var mainVmCode = File.ReadAllText(mainVmPath);

        Check(coordCode.Contains("public event EventHandler<TallyAuthoritySyncedEventArgs>? AuthoritySynchronized;", StringComparison.Ordinal) &&
              coordCode.Contains("public TallyClientAuthoritySnapshot? GetCurrentAuthoritySnapshot()", StringComparison.Ordinal) &&
              coordCode.Contains("public TallyClientAuthoritySnapshot? GetAuthoritySnapshotForClient(", StringComparison.Ordinal) &&
              coordCode.Contains("RaiseAuthoritySynchronized(", StringComparison.Ordinal),
            "TallyLiveConnectionCoordinator must expose AuthoritySynchronized, authority snapshot helpers, and RaiseAuthoritySynchronized.");

        var buildSigStart = vmCode.IndexOf("private string BuildTallyAuthoritySignature()", StringComparison.Ordinal);
        var buildSigEnd = vmCode.IndexOf("private long GetCurrentSyncedAlterId()", buildSigStart, StringComparison.Ordinal);
        Check(buildSigStart >= 0 && buildSigEnd > buildSigStart, "BuildTallyAuthoritySignature must be present in LedgerVerificationViewModel.");
        var buildSigBody = vmCode[buildSigStart..buildSigEnd];
        Check(buildSigBody.Contains("GetCurrentAuthoritySnapshot()", StringComparison.Ordinal) &&
              buildSigBody.Contains("snapshot.LastAlterId", StringComparison.Ordinal) &&
              !buildSigBody.Contains("IsBusy", StringComparison.Ordinal),
            "BuildTallyAuthoritySignature must track TallyBankSyncState LastAlterId via GetCurrentAuthoritySnapshot() without transient IsBusy churn.");

        Check(vmCode.Contains("_tallyCoordinator.AuthoritySynchronized += OnTallyAuthoritySynchronized;", StringComparison.Ordinal) &&
              vmCode.Contains("_tallyCoordinator.AuthoritySynchronized -= OnTallyAuthoritySynchronized;", StringComparison.Ordinal) &&
              vmCode.Contains("_lastAppliedTallyAuthoritySignature", StringComparison.Ordinal) &&
              vmCode.Contains("_pendingLiveRefreshAfterBusy", StringComparison.Ordinal) &&
              !vmCode.Contains("if (_allPartyCatalog.Count > 0 || _currentResult is not null || SelectedParty is not null)\n            ScheduleDebouncedLiveRefresh(delayMs: 800);", StringComparison.Ordinal),
            "LedgerVerificationViewModel must subscribe/unsubscribe AuthoritySynchronized, track applied vs pending-busy signatures, and not drop updates on empty catalog.");

        Check(mainVmCode.Contains("_tallyCoordinator.GetAuthoritySnapshotForClient(clientId)", StringComparison.Ordinal),
            "MainWindowViewModel.BuildLedgerVerificationLiveTallyStatus must use GetAuthoritySnapshotForClient.");
    }

    private static void TestManualMappingVoucherInspectorAlterDeleteAndTier3Features()
    {
        using var env = new RepoBundle();
        const long cid = 17;
        const string fy = "2025-26";
        const string party = "Apex Cement Works";

        env.Masters.Upsert(cid, fy,
        [
            new MasterRecord { Name = "Sundry Creditors", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Indirect Incomes", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Indirect Expenses", Parent = "Primary", Type = "Group" },
            new MasterRecord { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group" },
            new MasterRecord { Name = "Bank Accounts", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = "Cash-in-Hand", Parent = "Current Assets", Type = "Group" },
            new MasterRecord { Name = party, Parent = "Sundry Creditors", Type = "Ledger" },
            new MasterRecord { Name = "Discount Received", Parent = "Indirect Incomes", Type = "Ledger" },
            new MasterRecord { Name = "Input CGST", Parent = "Duties & Taxes", Type = "Ledger" },
            new MasterRecord { Name = "Input SGST", Parent = "Duties & Taxes", Type = "Ledger" },
            new MasterRecord { Name = "Misc Expense", Parent = "Indirect Expenses", Type = "Ledger" },
            new MasterRecord { Name = "Suspense Account", Parent = "Current Liabilities", Type = "Ledger" },
            new MasterRecord { Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger" },
            new MasterRecord { Name = "Cash", Parent = "Cash-in-Hand", Type = "Ledger" }
        ], markUserEdited: false);

        var company = new TallyCompanyInfo { CompanyKey = "TIER3-CO-17", Name = "Demo Hardware Co", FinancialYear = fy };
        env.Tally.ConfirmLink(cid, company);

        env.BankingState.Accounts.Add(new BankAccountRecord { Id = 1, ClientId = cid, FinancialYear = fy, BankName = "HDFC Bank", AccountType = "Current", LedgerName = "HDFC Bank" });
        // Bank entry mapped to Suspense Account (far from statement date so only whole-client remap finds it)
        env.BankingState.Transactions.Add(new BankTransactionRecord
        {
            Id = 501, ClientId = cid, FinancialYear = fy, BankAccountId = 1,
            Mode = "Payment", LedgerName = "Suspense Account", MappingStatus = "Mapped",
            TransactionDate = new DateTime(2025, 4, 25), ReferenceNumber = "UTR-FAR-99",
            Narration = "Old RTGS advance", Debit = 5000m, RecordStatus = "Active"
        });
        // Journal entry mapped to party with far date/different ref for Pass 0 Manual Link test + Inspector/Alter/Delete
        env.JournalState.Vouchers.Add(new JournalVoucher
        {
            PersistentId = 301, ClientId = cid, FinancialYear = fy,
            VoucherDate = new DateTime(2025, 5, 2), VoucherNumber = "JV-301", VoucherType = "Journal",
            ReferenceNumber = "OLD-REF", Narration = "Manual scheme credit",
            Lines =
            [
                new JournalLine { LineNumber = 1, LedgerName = party, DrCr = "Dr", Amount = 2400m },
                new JournalLine { LineNumber = 2, LedgerName = "Discount Received", DrCr = "Cr", Amount = 2400m }
            ]
        });
        // Cash entry for inline Alter & Delete
        env.BankingState.CashEntries.Add(new CashEntryRecord
        {
            Id = 401, ClientId = cid, FinancialYear = fy, EntryDate = new DateTime(2025, 5, 10),
            VoucherType = "Payment", CommonLedger = "Cash", EntryLedger = party, MappedMasterLedger = party,
            Debit = 750m, ReferenceNumber = "CASH-401", Narration = "Cash freight paid", Status = "Ready"
        });
        // Tally-only XML voucher (not in AAH) for Inspector + ImportTallyVoucherToAahAsync
        var tallyXml =
            "<VOUCHER><VOUCHERNUMBER>TLY-88</VOUCHERNUMBER><VOUCHERTYPENAME>Journal</VOUCHERTYPENAME><REFERENCE>REF-TLY-88</REFERENCE><NARRATION>Tally-side credit note</NARRATION>" +
            $"<ALLLEDGERENTRIES.LIST><LEDGERNAME>{party}</LEDGERNAME><AMOUNT>-1500.00</AMOUNT></ALLLEDGERENTRIES.LIST>" +
            "<ALLLEDGERENTRIES.LIST><LEDGERNAME>Discount Received</LEDGERNAME><AMOUNT>1500.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER>";
        env.Tally.UpsertVoucherIndexRecords(company.CompanyKey, fy,
        [
            new TallyVoucherIndexRecord
            {
                CompanyKey = company.CompanyKey, FinancialYear = fy, MasterId = "8801", Guid = "G8801", AlterId = "5001",
                VoucherDate = new DateTime(2025, 5, 18), VoucherType = "Journal", VoucherNumber = "TLY-88", Reference = "REF-TLY-88",
                PartyLedger = party, DebitLedgers = party, CreditLedgers = "Discount Received", Amount = 1500m
            }
        ]);
        env.Tally.UpsertVoucherXmlAuthority(company.CompanyKey, fy,
        [
            new TallyVoucherXmlSnapshot("8801", "G8801", "Journal", new DateTime(2025, 5, 18), tallyXml)
        ]);

        var deletedTallyQueue = new List<(string Kind, long Id, string Vno)>();
        var bookSource = new AccountingPartyLedgerBookSource(
            env.LedgerTotals, env.Masters, env.Banking, env.Tally, env.VerificationRepo,
            journalRepository: env.Journals, purchaseRepository: env.Purchases, salesRepository: env.Sales);
        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: env.VerificationRepo), bookSource, env.VerificationRepo);
        var actionService = new AccountingPartyVoucherActionService(
            bookSource, env.VerificationRepo, env.Journals, env.Banking, env.Purchases, env.Sales, env.Masters, env.LedgerTotals,
            syncNewVouchersToTallyAsync: null,
            queueDeletedAahVoucherInTally: (_, _, kind, id, vno) => deletedTallyQueue.Add((kind, id, vno)),
            syncDetailedToTallyAsync: (_, _, _, _, _, _) => Task.FromResult((0, "Tally rejected: Ledger 'Missing X' does not exist")));

        // 1) Book snapshot populates PersistentRecordId, CleanModuleName & Overview AahVsTallyDrift
        var snap = bookSource.LoadPartyBookSnapshot(cid, fy, party);
        var jrnEntry = snap.AahEntries.FirstOrDefault(e => e.PersistentRecordId == 301 && e.CleanModuleName == "Journal");
        var cashEntry = snap.AahEntries.FirstOrDefault(e => e.PersistentRecordId == 401 && e.CleanModuleName == "Cash");
        Check(jrnEntry is not null && jrnEntry.EntryId == "JRN:301", $"Expected deterministic Journal EntryId JRN:301, got '{jrnEntry?.EntryId}'.");
        Check(cashEntry is not null && cashEntry.EntryId == "CASH:401", $"Expected deterministic Cash EntryId CASH:401, got '{cashEntry?.EntryId}'.");
        var catalogRow = bookSource.ListPartyLedgers(cid, fy).Single(r => r.PartyLedgerName == party);
        Check(catalogRow.HasAahVsTallyDrift && catalogRow.AahVsTallyDrift != 0m,
            $"Overview row must compute AahVsTallyDrift when AAH != Tally, got Drift={catalogRow.AahVsTallyDrift}.");

        // 2) Voucher Inspector loads complete AAH & Tally Dr/Cr lines
        var aahDetail = bookSource.LoadAahVoucherDetail(cid, fy, jrnEntry!);
        Check(aahDetail is not null && aahDetail.Lines.Count == 2 && aahDetail.CanAlterInline && aahDetail.CanDeleteInAah && aahDetail.TotalDebit == 2400m && aahDetail.TotalCredit == 2400m,
            "LoadAahVoucherDetail must return full balanced Journal lines with CanAlterInline & CanDeleteInAah.");
        var tallyDetail = bookSource.LoadTallyVoucherDetail(cid, fy, "8801");
        Check(tallyDetail is not null && tallyDetail.Lines.Count == 2 && tallyDetail.CanImportFromTally && tallyDetail.TotalDebit == 1500m && tallyDetail.AlterId == "5001",
            "LoadTallyVoucherDetail must parse all <ALLLEDGERENTRIES.LIST> lines and expose MasterId/AlterId.");

        // 3) Pass 0 Persisted Manual Link + Row Resolution
        var stmt = new ParsedPartyStatement
        {
            FileName = "Apex.csv",
            PartyName = party,
            OpeningBalanceSigned = 0m,
            ClosingBalanceSigned = 3150m,
            Lines =
            [
                new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 6, 25), StatementType = "CN", DocNo = "STMT-DIFF-99", Particulars = "Late booked scheme", BookDebit = 2400m },
                new ParsedStatementLine { LineNumber = 2, Date = new DateTime(2025, 6, 28), StatementType = "JV", DocNo = "TIMING-1", Particulars = "Timing difference item", BookDebit = 750m }
            ]
        };
        var beforeLink = engine.Reconcile(stmt, snap);
        Check(beforeLink.LineMatches.Any(m => m.StatementLine?.DocNo == "STMT-DIFF-99" && m.Status == LedgerMatchStatus.MissingInBooks),
            "Far-dated statement line with different ref must start unmatched before Pass 0 manual link.");

        var stmtKey1 = LedgerVerificationEngine.BuildStatementLineKey(stmt.Lines[0], 1);
        var stmtKey2 = LedgerVerificationEngine.BuildStatementLineKey(stmt.Lines[1], 1);
        env.VerificationRepo.SaveManualLink(new PartyLedgerManualLink
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
            StatementKey = stmtKey1, TargetSystem = "AAH", TargetEntryKey = jrnEntry!.EntryId, Remark = "Manually matched late CN"
        });
        env.VerificationRepo.SaveRowResolution(new PartyLedgerRowResolution
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
            RowKey = stmtKey2, ResolutionKind = "Timing", Remark = "Clears in next quarter"
        });

        var afterLink = engine.Reconcile(stmt, snap);
        var linkedRow = afterLink.LineMatches.Single(m => m.StatementLine?.DocNo == "STMT-DIFF-99");
        Check(linkedRow.IsManualLink && linkedRow.AahEntries.Any(a => a.EntryId == "JRN:301"),
            $"Pass 0 manual link must persist and pair STMT-DIFF-99 with JRN:301, got IsManualLink={linkedRow.IsManualLink}, AahCount={linkedRow.AahEntries.Count}.");
        var resolvedRow = afterLink.LineMatches.Single(m => m.StatementLine?.DocNo == "TIMING-1");
        Check(resolvedRow.IsResolved && resolvedRow.ResolutionKind == "Timing",
            "Persisted row resolution must mark row as Resolved (Timing) across refreshes.");

        // Unlink & delete resolution cleanly
        env.VerificationRepo.DeleteManualLinksForStatementKey(cid, fy, party, stmtKey1);
        env.VerificationRepo.DeleteRowResolution(cid, fy, party, stmtKey2);
        Check(env.VerificationRepo.GetManualLinks(cid, fy, party).Count == 0 && env.VerificationRepo.GetRowResolutions(cid, fy, party).Count == 0,
            "Deleting manual links and resolutions must clean up persisted rows.");

        // 4) Whole-Client Re-Map Picker (no ±5 day lock) finds Suspense Bank entry + Journal re-map
        var wholeClientHits = bookSource.SearchAllClientVoucherCandidates(cid, fy, party, "UTR-FAR-99");
        Check(wholeClientHits.Any(h => h.RecordId == 501 && h.SourceModule == "Banking" && h.MappedLedgerName == "Suspense Account"),
            "SearchAllClientVoucherCandidates must find Bank entries across whole FY regardless of date/keyword window.");

        // 5) Multi-Line Split Journal creation (3 lines: Party Dr 1180 = Discount Cr 1000 + CGST Cr 90 + SGST Cr 90)
        var splitRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.JournalVoucher, VoucherType = "Journal",
            VoucherDate = new DateTime(2025, 7, 15), ReferenceNumber = "SPLIT-1", Narration = "GST Commercial CN Split",
            QueueOrExportToTally = false,
            CustomSplitLines =
            [
                new DirectVoucherLineDraft { DrCr = "Dr", LedgerName = party, Amount = 1180m, IsAnchorParty = true },
                new DirectVoucherLineDraft { DrCr = "Cr", LedgerName = "Discount Received", Amount = 1000m, LedgerNaturalSide = LedgerNaturalSide.LiabilitiesOrIncomes },
                new DirectVoucherLineDraft { DrCr = "Cr", LedgerName = "Input CGST", Amount = 90m, LedgerNaturalSide = LedgerNaturalSide.LiabilitiesOrIncomes },
                new DirectVoucherLineDraft { DrCr = "Cr", LedgerName = "Input SGST", Amount = 90m, LedgerNaturalSide = LedgerNaturalSide.LiabilitiesOrIncomes }
            ]
        }).GetAwaiter().GetResult();
        Check(splitRes.Success && splitRes.CreatedVoucherCount == 1 && env.JournalState.Vouchers.Any(v => v.ReferenceNumber == "SPLIT-1" && v.Lines.Count == 4),
            $"Multi-line Split Journal must save all 4 Dr/Cr lines cleanly, got Success={splitRes.Success}, Msg='{splitRes.Message}'.");

        // 6) Inline Alter Journal, Cash & Banking
        var alterJrn = actionService.AlterVoucherAsync(new VoucherAlterRequest
        {
            ClientId = cid, FinancialYear = fy, SourceModule = "Journal", PersistentRecordId = 301, PartyLedgerName = party,
            VoucherDate = new DateTime(2025, 5, 3), ReferenceNumber = "ALT-301", Narration = "Altered narration",
            Lines =
            [
                new VoucherDetailLine { DrCr = "Dr", LedgerName = party, Amount = 2600m },
                new VoucherDetailLine { DrCr = "Cr", LedgerName = "Discount Received", Amount = 2600m }
            ]
        }).GetAwaiter().GetResult();
        Check(alterJrn.Success && env.JournalState.Vouchers.Single(v => v.PersistentId == 301).Lines[0].Amount == 2600m,
            $"AlterVoucherAsync (Journal) must update lines and narration in place, got '{alterJrn.Message}'.");

        var alterCash = actionService.AlterVoucherAsync(new VoucherAlterRequest
        {
            ClientId = cid, FinancialYear = fy, SourceModule = "Cash", PersistentRecordId = 401, PartyLedgerName = party,
            VoucherDate = new DateTime(2025, 5, 11), ReferenceNumber = "CASH-401-ALT", Narration = "Altered cash",
            VoucherType = "Payment", CommonLedger = "Cash", NewMappedLedger = party, IsPartyDebit = true, Amount = 800m
        }).GetAwaiter().GetResult();
        Check(alterCash.Success && env.BankingState.CashEntries.Single(c => c.Id == 401).Debit == 800m,
            $"AlterVoucherAsync (Cash) must update cash entry amount/date cleanly, got '{alterCash.Message}'.");

        var alterBank = actionService.AlterVoucherAsync(new VoucherAlterRequest
        {
            ClientId = cid, FinancialYear = fy, SourceModule = "Banking", PersistentRecordId = 501, PartyLedgerName = party,
            NewMappedLedger = party, ReferenceNumber = "UTR-FAR-99-EDIT", Narration = "Re-mapped from Suspense"
        }).GetAwaiter().GetResult();
        Check(alterBank.Success && env.BankingState.Transactions.Single(t => t.Id == 501).LedgerName == party,
            $"AlterVoucherAsync (Banking) must re-map ledger to party without altering bank amount, got '{alterBank.Message}'.");

        // 7) Import / Mirror Tally XML Voucher to AAH + duplicate prevention
        var importRes = actionService.ImportTallyVoucherToAahAsync(cid, fy, party, "8801", confirmCrossSide: true).GetAwaiter().GetResult();
        var importDup = actionService.ImportTallyVoucherToAahAsync(cid, fy, party, "8801", confirmCrossSide: true).GetAwaiter().GetResult();
        Check(importRes.Success && !importDup.Success && env.JournalState.Vouchers.Any(v => v.VoucherNumber == "LV-TALLY-8801"),
            $"ImportTallyVoucherToAahAsync must mirror Tally XML once and block duplicates, got 1st={importRes.Success}, 2nd={importDup.Success}.");

        // 8) Delete Journal & Cash queues Tally exclusive-delete callback
        var delJrn = actionService.DeleteVoucherAsync(new VoucherDeleteRequest { ClientId = cid, FinancialYear = fy, SourceModule = "Journal", PersistentRecordId = 301, VoucherNumber = "JV-301" }).GetAwaiter().GetResult();
        var delCash = actionService.DeleteVoucherAsync(new VoucherDeleteRequest { ClientId = cid, FinancialYear = fy, SourceModule = "Cash", PersistentRecordId = 401, VoucherNumber = "CASH-401" }).GetAwaiter().GetResult();
        Check(delJrn.Success && delCash.Success && deletedTallyQueue.Count == 2 &&
              !env.JournalState.Vouchers.Any(v => v.PersistentId == 301) && !env.BankingState.CashEntries.Any(c => c.Id == 401),
            $"DeleteVoucherAsync must delete from AAH and invoke Tally exclusive delete callback for both Journal & Cash (queue={deletedTallyQueue.Count}).");

        // 9) SyncToTally surfaces exact Tally rejection error instead of swallowing exception
        var syncErrRes = actionService.ExecuteAsync(new DirectVoucherDraftRequest
        {
            ClientId = cid, FinancialYear = fy, PartyLedgerName = party,
            ActionKind = DirectVoucherActionKind.SyncToTally, VoucherType = "Journal", VoucherDate = new DateTime(2025, 7, 15)
        }).GetAwaiter().GetResult();
        Check(!syncErrRes.Success && syncErrRes.Message.Contains("Ledger 'Missing X' does not exist", StringComparison.OrdinalIgnoreCase),
            $"ExecuteSyncToTallyAsync must surface exact Tally error details, got '{syncErrRes.Message}'.");

        // 10) Tab 4 Inline Edit updates Format Profile & Narration Rule in SQLite
        env.VerificationRepo.SaveFormatProfile(new PartyStatementFormatProfile
        {
            LayoutSignature = "SIG-EDIT-1", VendorNameKey = "APEX_CEMENT", DisplayName = "Initial Profile", Perspective = StatementPerspective.Auto, DateFormat = "dd.MM.yyyy"
        });
        var prof = env.VerificationRepo.GetFormatProfiles().Single(p => p.LayoutSignature == "SIG-EDIT-1");
        prof.DisplayName = "Renamed Profile";
        prof.Perspective = StatementPerspective.VendorMirror;
        prof.DateFormat = "dd/MM/yyyy";
        Check(env.VerificationRepo.UpdateFormatProfile(prof), "UpdateFormatProfile must return true.");
        var reloadedProf = env.VerificationRepo.GetFormatProfiles().Single(p => p.PersistentId == prof.PersistentId);
        Check(reloadedProf.DisplayName == "Renamed Profile" && reloadedProf.Perspective == StatementPerspective.VendorMirror && reloadedProf.DateFormat == "dd/MM/yyyy",
            "Updated FormatProfile fields must persist cleanly.");

        env.VerificationRepo.SaveNarrationRule(new PartyStatementNarrationRule
        {
            VendorGstinOrKey = "APEX_CEMENT", NormalizedPattern = "CN|SCHEME_EDIT", Bucket = DiscrepancyBucketKind.OtherDifference,
            ActionKind = DirectVoucherActionKind.JournalVoucher, TargetLedger = "Old Ledger", IsUserConfirmed = true
        });
        var rule = env.VerificationRepo.GetNarrationRules("APEX_CEMENT").Single(r => r.NormalizedPattern == "CN|SCHEME_EDIT");
        rule.TargetLedger = "Discount Received";
        rule.Bucket = DiscrepancyBucketKind.NonGstCommercialDiscount;
        Check(env.VerificationRepo.UpdateNarrationRule(rule), "UpdateNarrationRule must return true.");
        var reloadedRule = env.VerificationRepo.GetNarrationRules("APEX_CEMENT").Single(r => r.PersistentId == rule.PersistentId);
        Check(reloadedRule.TargetLedger == "Discount Received" && reloadedRule.Bucket == DiscrepancyBucketKind.NonGstCommercialDiscount,
            "Updated NarrationRule fields must persist cleanly.");
    }

    // Minimal valid single-page PDF 1.4 generator with explicit Tm text positioning so PdfPig reads column words natively.
    private static void WriteMinimalPdf(string path, string[] lines)
    {
        var sb = new StringBuilder();
        sb.AppendLine("BT");
        sb.AppendLine("/F1 9 Tf");
        var y = 780;
        foreach (var line in lines)
        {
            var escaped = line.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
            sb.AppendLine($"1 0 0 1 30 {y} Tm ({escaped}) Tj");
            y -= 14;
        }
        sb.AppendLine("ET");

        var streamBytes = Encoding.ASCII.GetBytes(sb.ToString());
        var chunks = new List<string>();
        chunks.Add("1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n");
        chunks.Add("2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj\n");
        chunks.Add("3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 650 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >> endobj\n");
        chunks.Add($"4 0 obj << /Length {streamBytes.Length} >> stream\n{Encoding.ASCII.GetString(streamBytes)}endstream\nendobj\n");
        chunks.Add("5 0 obj << /Type /Font /Subtype /Type1 /BaseFont /Courier >> endobj\n");

        using var ms = new MemoryStream();
        var header = Encoding.ASCII.GetBytes("%PDF-1.4\n");
        ms.Write(header);
        var offsets = new List<long> { 0 };
        foreach (var chunk in chunks)
        {
            offsets.Add(ms.Position);
            ms.Write(Encoding.ASCII.GetBytes(chunk));
        }

        var xrefPos = ms.Position;
        var xref = new StringBuilder();
        xref.AppendLine($"xref\n0 {offsets.Count}");
        xref.AppendLine("0000000000 65535 f ");
        for (var i = 1; i < offsets.Count; i++)
            xref.AppendLine($"{offsets[i]:D10} 00000 n ");
        xref.AppendLine($"trailer << /Size {offsets.Count} /Root 1 0 R >>");
        xref.AppendLine($"startxref\n{xrefPos}");
        xref.AppendLine("%%EOF");
        ms.Write(Encoding.ASCII.GetBytes(xref.ToString()));
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static void WriteSimpleXlsx(string path, string[][] rows)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(zip, "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
        WriteZipEntry(zip, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
        WriteZipEntry(zip, "xl/workbook.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Statement\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");

        var sheetSb = new StringBuilder();
        sheetSb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (var r = 0; r < rows.Length; r++)
        {
            sheetSb.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < rows[r].Length; c++)
            {
                var cell = rows[r][c] ?? string.Empty;
                var cellRef = $"{(char)('A' + c)}{r + 1}";
                var esc = System.Security.SecurityElement.Escape(cell) ?? string.Empty;
                sheetSb.Append($"<c r=\"{cellRef}\" t=\"inlineStr\"><is><t>{esc}</t></is></c>");
            }
            sheetSb.Append("</row>");
        }
        sheetSb.Append("</sheetData></worksheet>");
        WriteZipEntry(zip, "xl/worksheets/sheet1.xml", sheetSb.ToString());
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void TestHideableAndRearrangeableBlocksAndStatementVsTallyMode()
    {
        using var bundle = new RepoBundle(clientId: 88, fy: "2025-26");

        // 1. Default layout: AAH hidden, order = Statement | Tally | Aah | Reconciliation
        var defaults = bundle.VerificationRepo.GetLayoutPreferences();
        Check(!defaults.ShowAahBlock, "ShowAahBlock should default to false (hidden).");
        Check(defaults.ShowStatementBlock && defaults.ShowTallyBlock && defaults.ShowReconciliationBlock,
            "Statement, Tally, and Reconciliation blocks should be visible by default.");
        Check(defaults.BlockOrder.SequenceEqual([
            LedgerVerificationBlockKind.Statement,
            LedgerVerificationBlockKind.Tally,
            LedgerVerificationBlockKind.Aah,
            LedgerVerificationBlockKind.Reconciliation
        ]), $"Unexpected default block order: {string.Join(", ", defaults.BlockOrder)}");

        // 2. Guard against hiding every core book block + custom order persistence
        bundle.VerificationRepo.SaveLayoutPreferences(new LedgerVerificationLayoutPreferences
        {
            ShowStatementBlock = false,
            ShowTallyBlock = false,
            ShowAahBlock = false,
            ShowReconciliationBlock = true,
            BlockOrder =
            [
                LedgerVerificationBlockKind.Reconciliation,
                LedgerVerificationBlockKind.Tally,
                LedgerVerificationBlockKind.Statement,
                LedgerVerificationBlockKind.Aah
            ]
        });

        var normalizedAllHidden = bundle.VerificationRepo.GetLayoutPreferences();
        Check(normalizedAllHidden.ShowStatementBlock || normalizedAllHidden.ShowTallyBlock || normalizedAllHidden.ShowAahBlock,
            "Repository normalization must keep at least one core book block visible.");
        Check(normalizedAllHidden.BlockOrder.SequenceEqual([
            LedgerVerificationBlockKind.Reconciliation,
            LedgerVerificationBlockKind.Tally,
            LedgerVerificationBlockKind.Statement,
            LedgerVerificationBlockKind.Aah
        ]), "Custom block order should persist in SQLite.");

        // 3. Reconcile in 2-Way Statement <-> Tally XML mode while AAH is hidden
        var statement = new ParsedPartyStatement
        {
            PartyName = "Kaveri Distributors",
            OpeningBalanceSigned = 0m,
            ClosingBalanceSigned = -25000m,
            StatementRawOpeningBalance = 0m,
            StatementRawClosingBalance = 25000m,
            Perspective = StatementPerspective.VendorMirror,
            Lines =
            [
                new ParsedStatementLine
                {
                    LineNumber = 1,
                    Date = new DateTime(2025, 4, 10),
                    StatementType = "Invoice",
                    DocNo = "INV-101",
                    OdnOrTaxDocNo = "INV-101",
                    Particulars = "Tax Invoice INV-101",
                    BookCredit = 15000m,
                    StatementDebit = 15000m
                },
                new ParsedStatementLine
                {
                    LineNumber = 2,
                    Date = new DateTime(2025, 4, 15),
                    StatementType = "Receipt",
                    DocNo = "PAY-202",
                    PaymentRef = "PAY-202",
                    Particulars = "NEFT Payment PAY-202",
                    BookDebit = 10000m,
                    StatementCredit = 10000m
                },
                new ParsedStatementLine
                {
                    LineNumber = 3,
                    Date = new DateTime(2025, 4, 20),
                    StatementType = "Invoice",
                    DocNo = "INV-303",
                    OdnOrTaxDocNo = "INV-303",
                    Particulars = "Missing Invoice INV-303",
                    BookCredit = 20000m,
                    StatementDebit = 20000m
                }
            ]
        };

        var snapshot = new PartyBookLedgerSnapshot
        {
            ClientId = 88,
            FinancialYear = "2025-26",
            PartyLedgerName = "Kaveri Distributors",
            PartyGroup = "Sundry Creditors",
            AahOpeningBalance = 0m,
            AahClosingBalance = 2500m,
            TallyOpeningBalance = 0m,
            TallyClosingBalance = -10000m,
            AahEntries =
            [
                new PartyLedgerBookEntry
                {
                    EntryId = "AAH-202",
                    SourceSystem = "AAH",
                    SourceModule = "Banking",
                    Date = new DateTime(2025, 4, 15),
                    VoucherType = "Payment",
                    VoucherNumber = "PAY-202",
                    ReferenceNumber = "PAY-202",
                    Narration = "NEFT Payment PAY-202",
                    Debit = 10000m
                },
                new PartyLedgerBookEntry
                {
                    EntryId = "AAH-EXTRA-ONLY",
                    SourceSystem = "AAH",
                    SourceModule = "Journal",
                    Date = new DateTime(2025, 4, 25),
                    VoucherType = "Journal",
                    VoucherNumber = "JV-999",
                    ReferenceNumber = "JV-999",
                    Narration = "AAH-only noise entry",
                    Credit = 7500m
                }
            ],
            TallyEntries =
            [
                new PartyLedgerBookEntry
                {
                    EntryId = "TM-101",
                    SourceSystem = "Tally",
                    SourceModule = "TallyXml",
                    MasterId = "TM-101",
                    Date = new DateTime(2025, 4, 10),
                    VoucherType = "Purchase",
                    VoucherNumber = "INV-101",
                    ReferenceNumber = "INV-101",
                    Narration = "Purchase INV-101",
                    Credit = 15000m
                },
                new PartyLedgerBookEntry
                {
                    EntryId = "TM-EXTRA-TALLY",
                    SourceSystem = "Tally",
                    SourceModule = "TallyXml",
                    MasterId = "TM-EXTRA-TALLY",
                    Date = new DateTime(2025, 4, 28),
                    VoucherType = "Payment",
                    VoucherNumber = "T-555",
                    ReferenceNumber = "T-555",
                    Narration = "Extra Tally Payment",
                    Debit = 5000m
                }
            ]
        };

        var bookSource = new AccountingPartyLedgerBookSource(bundle.LedgerTotals, bundle.Masters, bundle.Banking, bundle.Tally, bundle.VerificationRepo);
        var engine = new LedgerVerificationEngine(new PartyStatementFormatAnalyzer(repository: bundle.VerificationRepo), bookSource, bundle.VerificationRepo);
        var twoWay = engine.Reconcile(statement, snapshot, compareMode: LedgerVerificationCompareMode.StatementVsTally);

        Check(twoWay.CompareMode == LedgerVerificationCompareMode.StatementVsTally, "Result should record StatementVsTally mode.");
        Check(Math.Abs(twoWay.UnexplainedDifference) <= 0.01m,
            $"Statement <-> Tally bridge diff should close to 0.00 when all differences are explained, actual={twoWay.UnexplainedDifference}.");

        var inv101TwoWay = twoWay.LineMatches.FirstOrDefault(m => m.StatementLine?.DocNo == "INV-101");
        Check(inv101TwoWay is not null && inv101TwoWay.Status == LedgerMatchStatus.Matched3Way && inv101TwoWay.TallyEntries.Count == 1 && Math.Abs(inv101TwoWay.SignedDifference) <= 0.01m,
            $"INV-101 matching Statement <-> Tally should be Matched3Way (Green) with 0.00 diff even without AAH entry (status={inv101TwoWay?.Status}, diff={inv101TwoWay?.SignedDifference}).");

        var pay202TwoWay = twoWay.LineMatches.FirstOrDefault(m => m.StatementLine?.DocNo == "PAY-202");
        Check(pay202TwoWay is not null && pay202TwoWay.Status == LedgerMatchStatus.MissingInTally && pay202TwoWay.SuggestedAction == DirectVoucherActionKind.SyncToTally,
            $"PAY-202 present in AAH + Stmt but missing in Tally should surface MissingInTally / SyncToTally (status={pay202TwoWay?.Status}, action={pay202TwoWay?.SuggestedAction}).");

        var inv303TwoWay = twoWay.LineMatches.FirstOrDefault(m => m.StatementLine?.DocNo == "INV-303");
        Check(inv303TwoWay is not null && inv303TwoWay.Status == LedgerMatchStatus.MissingInBooks,
            $"INV-303 missing in both AAH and Tally should remain MissingInBooks (actual={inv303TwoWay?.Status}).");

        Check(!twoWay.LineMatches.Any(m => m.AahEntries.Any(a => a.EntryId == "AAH-EXTRA-ONLY")),
            "AAH-only orphan entry should not pollute Statement <-> Tally 2-Way mode.");

        var tallyExtraTwoWay = twoWay.LineMatches.FirstOrDefault(m => m.TallyEntries.Any(t => t.MasterId == "TM-EXTRA-TALLY"));
        Check(tallyExtraTwoWay is not null && tallyExtraTwoWay.Status == LedgerMatchStatus.MissingInStatement,
            "Extra Tally XML entry missing in Statement should appear as MissingInStatement.");

        var day10 = twoWay.DailyRows.FirstOrDefault(d => d.Date == new DateTime(2025, 4, 10));
        Check(day10 is not null && day10.Status == LedgerMatchStatus.Matched3Way && Math.Abs(day10.StatementVsTallyDifference) <= 0.01m,
            "Daily running balance for 10-Apr should match between Statement and Tally XML in 2-Way mode.");

        // 4. Toggle AAH back ON -> full 3-Way reconciliation catches AAH <-> Tally drift & AAH-only entry
        var threeWay = engine.Reconcile(statement, snapshot, compareMode: LedgerVerificationCompareMode.ThreeWay);
        Check(threeWay.CompareMode == LedgerVerificationCompareMode.ThreeWay, "Result should record ThreeWay mode.");

        var inv101ThreeWay = threeWay.LineMatches.First(m => m.StatementLine?.DocNo == "INV-101");
        Check(inv101ThreeWay.Status == LedgerMatchStatus.TallyAahMismatch,
            $"In 3-Way mode INV-101 missing AAH should flag TallyAahMismatch, actual={inv101ThreeWay.Status}.");
        Check(threeWay.LineMatches.Any(m => m.AahEntries.Any(a => a.EntryId == "AAH-EXTRA-ONLY")),
            "In 3-Way mode AAH-only entry should surface for audit.");

        // 5. View XAML & code-behind contract verification
        var xamlPath = ResolveRepoFile("AAH", "src", "AccountingAutomationHub.Desktop", "Views", "LedgerVerificationView.xaml");
        var codeBehindPath = ResolveRepoFile("AAH", "src", "AccountingAutomationHub.Desktop", "Views", "LedgerVerificationView.xaml.cs");
        Check(File.Exists(xamlPath) && File.Exists(codeBehindPath),
            $"Could not locate LedgerVerificationView XAML/code-behind at {xamlPath}");

        var xaml = File.ReadAllText(xamlPath);
        var codeBehind = File.ReadAllText(codeBehindPath);
        foreach (var requiredXamlToken in new[]
        {
            "x:Name=\"KpiCardsGrid\"",
            "views:LedgerBlockColumn.Kind=\"Statement\"",
            "views:LedgerBlockColumn.Kind=\"Tally\"",
            "views:LedgerBlockColumn.Kind=\"Aah\"",
            "views:LedgerBlockColumn.Kind=\"Reconciliation\"",
            "ItemsSource=\"{Binding OrderedBlockItems}\"",
            "ToggleBlockVisibilityCommand",
            "MoveBlockLeftCommand",
            "MoveBlockRightCommand",
            "ResetBlockLayoutCommand",
            "CanUserReorderColumns=\"True\"",
            "ColumnReordered=\"LineMatchDataGrid_ColumnReordered\"",
            "x:Name=\"SplitPanesGrid\"",
            "x:Name=\"DailyBalanceGrid\"",
            "x:Name=\"MonthlyClosingGrid\"",
            "x:Name=\"OverviewPartiesGrid\"",
            "x:Name=\"InspectorPanesGrid\""
        })
        {
            Check(xaml.Contains(requiredXamlToken, StringComparison.Ordinal),
                $"LedgerVerificationView.xaml missing required token: {requiredXamlToken}");
        }

        foreach (var requiredCsToken in new[]
        {
            "class LedgerBlockColumn",
            "ApplyBlockLayout()",
            "LineMatchDataGrid_ColumnReordered",
            "BlockChip_Drop"
        })
        {
            Check(codeBehind.Contains(requiredCsToken, StringComparison.Ordinal),
                $"LedgerVerificationView.xaml.cs missing required token: {requiredCsToken}");
        }
    }

    private static string ResolveRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return Path.Combine([Directory.GetCurrentDirectory(), .. parts]);
    }
}
