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

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(IBankingRepository.GetAccounts)) return Accounts.ToArray();
            if (name == nameof(IBankingRepository.GetTransactions)) return Transactions.Where(t => !t.RecordStatus.Equals("Deleted", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (name == nameof(IBankingRepository.GetCashEntries)) return CashEntries.ToArray();
            if (name == nameof(IBankingRepository.SaveCashEntry) && args is [CashEntryRecord c])
            {
                if (c.Id == 0) c.Id = CashEntries.Count + 1;
                CashEntries.Add(c);
                return null;
            }
            if (name == nameof(IBankingRepository.ApplyLedgerMapping) && args is [long, string, BankLedgerMapping mapping])
            {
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
                if (v.PersistentId == 0) v.PersistentId = ++_nextId;
                Vouchers.Add(v);
                return null;
            }
            return CreateDefaultReturn(targetMethod?.ReturnType);
        }
    }

    private class PurchaseFake : DispatchProxy
    {
        public List<PurchaseImportRecord> Records { get; } = [];
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(IPurchaseRecordRepository.GetRecords)) return Records.ToArray();
            if (name == nameof(IPurchaseRecordRepository.SaveManualImport) && args is [long, string, PurchaseManualImportResult res, ..])
            {
                Records.AddRange(res.Records);
                return res.Records.Count;
            }
            return CreateDefaultReturn(targetMethod?.ReturnType);
        }
    }

    private class SalesFake : DispatchProxy
    {
        public List<SalesImportRecord> Records { get; } = [];
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? string.Empty;
            if (name == nameof(ISalesRecordRepository.GetRecords)) return Records.ToArray();
            if (name == nameof(ISalesRecordRepository.SaveManualImport) && args is [long, string, SalesManualImportResult res, ..])
            {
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
                NormalizedClusterKey = "CD_AUGUST", OriginalNarration = "CD Aug 25 -KA2502085141",
                StatementLine = new ParsedStatementLine { LineNumber = 1, Date = new DateTime(2025, 8, 1), BookDebit = 1200m, DocNo = "CD-01", Particulars = "CD Aug 25 -KA2502085141" }
            };
            var line2 = new LedgerVerificationLineMatch
            {
                RowKey = "L2", Date = new DateTime(2025, 9, 1),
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
}
