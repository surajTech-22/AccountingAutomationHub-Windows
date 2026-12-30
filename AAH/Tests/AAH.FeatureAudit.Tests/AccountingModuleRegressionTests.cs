using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Automation;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Finance;
using AccountingAutomationHub.Domain.Governance;
using AccountingAutomationHub.Domain.Gst;
using AccountingAutomationHub.Domain.Imports;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Automation;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Finance;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Gst;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class AccountingModuleRegressionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        TestGstJournalManualSalesCessAndRule88ASetOff();
        TestGstReconciliationCreditPlusCashAndCashPaid();
        TestGstLedgerImportZeroMovementGapMonths();
        TestGstPortalAutoImportExcludesPdf();
        TestPurchaseTwoBIneligibleAndGstinChecksum();
        TestAdvancedBankReconciliationNegativeAdjustment();
        TestBankTransferReconciliationLagAndManualLink7Days();
        TestManualJournalBulkImportFlexibleXls();
        TestFixedAssetExpenseGroupHierarchy();
        TestFinanceControlInventoryAndCashFlow();
        TestPortalChromeProfilePruning();
        TestV400738GstTaxBreakupPersistenceAndHydration();
        TestV400739NonAccountingHeartbeatsDoNotInvalidateWorkspaceCache();
        TestV400784Gstr3bTable311Section95AndNilFilingSelection();
        TestV400785CombinedYearEndMultiLedgerJournalAndCashClosure();
        TestV400787TallyToBalanceSheetLiveLinkageAndRenameSync();
        TestV400788DuplicateShadowDisambiguationAndAtomicCombinedCash();
        TestV400789DashboardVerifiedCountsAndMonthlyWeeklyClosure();
        TestV400790MonthlyFutureSafeAllocationAndCombinedCashFixes();
        TestV400791RecurringBulkEditAndClosureNarrationToggle();
        Console.WriteLine("PASS all v4.0.0.791 Accounting module infrastructure regression tests.");
    }

    private static void TestGstJournalManualSalesCessAndRule88ASetOff()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-gstj-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "GSTJ721",
                ClientName = "Rule88A Trading Co",
                Gstin = "29ABCDE1234F1Z5",
                FinancialYear = "2026-27"
            });

            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();

            purchaseRepo.SaveManualImport(
                client.Id,
                client.FinancialYear,
                new PurchaseManualImportResult
                {
                    SourcePath = @"C:\temp\manual-pur.xlsx",
                    PurchaseRows = 1,
                    Records =
                    [
                        new PurchaseImportRecord
                        {
                            Destination = "Purchase",
                            DocumentType = "Tax Invoice",
                            SupplierName = "IGST Vendor",
                            SupplierGstin = "27AAAAA1111A1Z1",
                            DocumentNumber = "PUR-88A-1",
                            DocumentDate = new DateTime(2026, 5, 10),
                            GstDate = new DateTime(2026, 5, 10),
                            TaxableValue = 1000m,
                            Igst = 100m,
                            Cess = 25m,
                            DocumentValue = 1125m
                        }
                    ]
                },
                replaceExisting: false);

            salesRepo.SaveManualImport(
                client.Id,
                client.FinancialYear,
                new SalesManualImportResult
                {
                    SourcePath = @"C:\temp\manual-sal.xlsx",
                    SalesRows = 2,
                    Records =
                    [
                        new SalesImportRecord
                        {
                            Destination = "Sales",
                            DocumentType = "Tax Invoice",
                            CustomerName = "Mix Buyer",
                            CustomerGstin = "29BBBBB1111B1Z1",
                            DocumentNumber = "MAN-SAL-88A",
                            DocumentDate = new DateTime(2026, 5, 12),
                            GstDate = new DateTime(2026, 5, 12),
                            TaxableValue = 1000m,
                            Igst = 20m,
                            Cgst = 40m,
                            Sgst = 40m,
                            Cess = 40m,
                            DocumentValue = 1140m
                        },
                        new SalesImportRecord
                        {
                            Destination = "2B Only",
                            DocumentType = "Tax Invoice",
                            CustomerName = "Ignored 2B Only",
                            CustomerGstin = "29BBBBB1111B1Z1",
                            DocumentNumber = "EXCL-2B-1",
                            DocumentDate = new DateTime(2026, 5, 14),
                            GstDate = new DateTime(2026, 5, 14),
                            TaxableValue = 5000m,
                            Igst = 900m,
                            DocumentValue = 5900m
                        }
                    ]
                },
                replaceExisting: false);

            var settings = journalRepo.GetSettings(client.Id, client.FinancialYear);
            settings.SettlementLedgerMode = "Separate Ledgers";
            journalRepo.SaveSettings(settings);

            var service = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var count = service.Generate(client.Id, client.FinancialYear);
            Check(count == 1, $"Expected 1 generated GST journal voucher, got {count}.");

            var voucher = journalRepo.GetVouchers(client.Id, client.FinancialYear).Single();
            var totalDr = voucher.Lines.Sum(l => l.DebitAmount);
            var totalCr = voucher.Lines.Sum(l => l.CreditAmount);
            Check(totalDr > 0m && totalDr == totalCr,
                $"Rule 88A GST Journal did not balance: Dr={totalDr}, Cr={totalCr}.");

            // Manual Sales Cess (40 Dr) minus Purchase Cess (25 Cr) => GST Cess Payable / Receivable 15 Cr.
            var cessPayable = voucher.Lines.FirstOrDefault(l =>
                l.LedgerName.Equals("GST Cess Payable / Receivable", StringComparison.OrdinalIgnoreCase));
            Check(cessPayable is not null && cessPayable.DrCr == "Cr" && cessPayable.Amount == 15m,
                $"Expected GST Cess Payable / Receivable 15 Cr, got {cessPayable?.Amount} {cessPayable?.DrCr}.");

            // Under Sec 49(5) + Rule 88A, Input IGST (100) covers Output IGST (20) + CGST (40) + SGST (40) => 0 net payable.
            var igstNet = voucher.Lines.FirstOrDefault(l =>
                l.LedgerName.Equals(settings.IgstSettlementLedger, StringComparison.OrdinalIgnoreCase));
            var cgstNet = voucher.Lines.FirstOrDefault(l =>
                l.LedgerName.Equals(settings.CgstSettlementLedger, StringComparison.OrdinalIgnoreCase));
            var sgstNet = voucher.Lines.FirstOrDefault(l =>
                l.LedgerName.Equals(settings.SgstSettlementLedger, StringComparison.OrdinalIgnoreCase));
            Check(igstNet is null && cgstNet is null && sgstNet is null,
                "Expected Rule 88A IGST cross-head set-off to extinguish Output IGST(20)+CGST(40)+SGST(40) without payable lines.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestGstReconciliationCreditPlusCashAndCashPaid()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-gstr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "GSTR721",
                ClientName = "Recon Plus Co",
                Gstin = "29ABCDE1234F1Z5",
                FinancialYear = "2026-27"
            });

            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();

            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202604",
                PeriodLabel = "April 2026",
                OutwardIgst = 200m,
                PaymentRows =
                [
                    new Gstr3bPaymentRow
                    {
                        Section = "Tax payable",
                        TaxHead = "IGST",
                        TaxPayable = 200m,
                        NetTaxPayable = 200m,
                        PaidCash = 200m
                    }
                ]
            });

            gstRepo.ReplaceLedgerPeriods(client.Id, client.FinancialYear, "Electronic Credit Ledger",
            [
                new GstLedgerPeriodBalance
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Gstin = client.Gstin,
                    LedgerType = "Electronic Credit Ledger",
                    PeriodKey = "202604",
                    PeriodLabel = "April 2026",
                    OpeningIgst = 50m,
                    ClosingIgst = 120m
                }
            ]);

            gstRepo.ReplaceLedgerPeriods(client.Id, client.FinancialYear, "Electronic Cash Ledger",
            [
                new GstLedgerPeriodBalance
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Gstin = client.Gstin,
                    LedgerType = "Electronic Cash Ledger",
                    PeriodKey = "202604",
                    PeriodLabel = "April 2026",
                    OpeningIgst = 20m,
                    ClosingIgst = 30m
                }
            ]);

            var reconService = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var count = reconService.Reconcile(client.Id, client.FinancialYear);
            Check(count == 1, $"Expected 1 GST reconciliation row, got {count}.");

            var row = gstRepo.GetReconciliation(client.Id, client.FinancialYear).Single();
            Check(row.PortalOpening == 70m, $"Expected PortalOpening=70 (50 Credit + 20 Cash), got {row.PortalOpening}.");
            Check(row.PortalLedgerBalance == 150m, $"Expected PortalLedgerBalance=150 (120 Credit + 30 Cash), got {row.PortalLedgerBalance}.");
            Check(row.CashPaid == 200m, $"Expected CashPaid=200, got {row.CashPaid}.");
            Check(row.BooksNetWithOpening == 200m, $"Expected BooksNetWithOpening=200 (cash paid credited), got {row.BooksNetWithOpening}.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestGstLedgerImportZeroMovementGapMonths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-gstl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();

            var csvPath = Path.Combine(tempRoot, "credit-ledger.csv");
            var csv = string.Join(Environment.NewLine,
            [
                "GSTIN,29ABCDE1234F1Z5",
                "TO,31/07/2025",
                "DATE,TRANSACTIONTYPE,IGST,CGST,SGST,CESS,IGSTBALANCE,CGSTBALANCE,SGSTBALANCE,CESSBALANCE,TOTALBALANCE",
                "10/04/2025,Credit claimed,100,0,0,0,100,0,0,0,100",
                "15/06/2025,Credit claimed,50,0,0,0,150,0,0,0,150"
            ]);
            File.WriteAllText(csvPath, csv);

            var gstRepo = new SqliteGstRepository(ApplicationDataPaths.DatabasePath);
            gstRepo.Initialize();
            var importer = new GstLedgerImportService(gstRepo);
            var periods = importer.Parse(csvPath, "Electronic Credit Ledger", 1, "2025-26", "29ABCDE1234F1Z5");

            var byKey = periods.ToDictionary(p => p.PeriodKey, StringComparer.OrdinalIgnoreCase);
            Check(byKey.ContainsKey("202504") && byKey.ContainsKey("202505") && byKey.ContainsKey("202506") && byKey.ContainsKey("202507"),
                $"Expected April-July gap months filled, got keys: {string.Join(",", byKey.Keys)}.");
            Check(byKey["202505"].OpeningTotal == 100m && byKey["202505"].ClosingTotal == 100m,
                $"Expected May gap month Opening=Closing=100, got Open={byKey["202505"].OpeningTotal}, Close={byKey["202505"].ClosingTotal}.");
            Check(byKey["202507"].OpeningTotal == 150m && byKey["202507"].ClosingTotal == 150m,
                $"Expected July trailing TO month Opening=Closing=150, got Open={byKey["202507"].OpeningTotal}, Close={byKey["202507"].ClosingTotal}.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestGstPortalAutoImportExcludesPdf()
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var creditMethod = typeof(GstPortalAutoImportService).GetMethod("IsCreditLedgerCandidate", flags)
            ?? throw new InvalidOperationException("IsCreditLedgerCandidate not found.");
        var cashMethod = typeof(GstPortalAutoImportService).GetMethod("IsCashLedgerCandidate", flags)
            ?? throw new InvalidOperationException("IsCashLedgerCandidate not found.");

        Check((bool)creditMethod.Invoke(null, ["C:\\tmp\\credit_ledger.pdf"])! == false, "Credit candidate should exclude .pdf files.");
        Check((bool)creditMethod.Invoke(null, ["C:\\tmp\\credit_ledger.json"])!, "Credit candidate should accept .json files.");
        Check((bool)cashMethod.Invoke(null, ["C:\\tmp\\cash_ledger.pdf"])! == false, "Cash candidate should exclude .pdf files.");
        Check((bool)cashMethod.Invoke(null, ["C:\\tmp\\cash_ledger.xlsx"])!, "Cash candidate should accept .xlsx files.");
    }

    private static void TestPurchaseTwoBIneligibleAndGstinChecksum()
    {
        var rec = new PurchaseImportRecord
        {
            Destination = "Purchase",
            ReconciliationStatus = "Shown in 2B",
            ItcAvailability = "N",
            DifferenceDetails = "Ineligible in 2B"
        };
        Check(PurchaseTreatmentPolicy.IsTwoBItcIneligible(rec),
            "Expected IsTwoBItcIneligible to return true when ItcAvailability='N'.");
        Check(PurchaseTreatmentPolicy.IsGstIncludedInCost(
                PurchaseTreatmentPolicy.SourceBasedPurchaseTreatment(rec)),
            "Expected 2B Ineligible ITC treatment to stay 'GST included in cost'.");
        Check(PurchaseTreatmentPolicy.GetAllowedPurchaseTreatments(rec)
                .All(PurchaseTreatmentPolicy.IsGstIncludedInCost),
            "Allowed purchase treatments for 2B Ineligible (itcavl=N) must only permit GST included in cost.");

        var utilType = typeof(PurchaseAutoImportService).Assembly.GetType(
            "AccountingAutomationHub.Infrastructure.Purchases.PurchaseImportUtilities")
            ?? throw new InvalidOperationException("PurchaseImportUtilities type not found.");
        var isValidGstin = utilType.GetMethod("IsValidGstin", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var hasValidChecksum = utilType.GetMethod("HasValidGstinChecksum", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        Check(!(bool)isValidGstin.Invoke(null, ["00ABCDE1234F1Z5"])!,
            "IsValidGstin must reject state code 00.");
        Check((bool)isValidGstin.Invoke(null, ["29ABCDE1234F1Z5"])!,
            "IsValidGstin must remain compatible with synthetic test fixtures.");

        var validMod36 = ComputeValidGstin("29AABCU9603R1Z");
        Check((bool)hasValidChecksum.Invoke(null, [validMod36])!,
            $"HasValidGstinChecksum rejected valid checksum GSTIN {validMod36}.");
        var badCheckChar = validMod36[..14] + (validMod36[14] == '0' ? '1' : '0');
        Check(!(bool)hasValidChecksum.Invoke(null, [badCheckChar])!,
            $"HasValidGstinChecksum accepted corrupted check digit GSTIN {badCheckChar}.");
        Check(!(bool)hasValidChecksum.Invoke(null, ["00AABCU9603R1Z0"])!,
            "HasValidGstinChecksum must reject state code 00.");
    }

    private static string ComputeValidGstin(string prefix14)
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var sum = 0;
        for (var i = 0; i < 14; i++)
        {
            var code = alphabet.IndexOf(prefix14[i]);
            var factor = (i % 2) + 1;
            var product = code * factor;
            sum += (product / 36) + (product % 36);
        }
        var checkCode = (36 - (sum % 36)) % 36;
        return prefix14 + alphabet[checkCode];
    }

    private static void TestAdvancedBankReconciliationNegativeAdjustment()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-advrec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();
            var clients = new SqliteClientRepository(ApplicationDataPaths.DatabasePath);
            var client = clients.Save(new ClientProfile { ClientCode = "ADV721", ClientName = "Adv Rec Co", FinancialYear = "2026-27" });
            var governance = new SqliteGovernanceRepository();
            governance.Initialize();
            var service = new AdvancedBankReconciliationService(governance);

            var preview = service.Preview(
                [new BankTransactionRecord { Id = 11, ClientId = client.Id, FinancialYear = client.FinancialYear, Debit = 980m, Narration = "Vendor NEFT minus short charge" }],
                bookAmount: 1000m,
                bookReferences: ["INV-980"],
                adjustmentAmount: -20m,
                adjustmentLedger: "Round Off");
            Check(preview.AdjustmentAmount == -20m && preview.BankAmount == 980m && preview.BookAmount == 1000m &&
                  preview.Detail.Contains("difference after adjustment 0.00", StringComparison.OrdinalIgnoreCase),
                $"Expected balanced negative adjustment preview, got adj={preview.AdjustmentAmount}, detail='{preview.Detail}'.");

            var committed = service.Commit(client.Id, client.FinancialYear, preview);
            Check(committed.Status == "Committed" && committed.AdjustmentAmount == -20m,
                "Negative adjustment Commit failed to preserve signed adjustment.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestBankTransferReconciliationLagAndManualLink7Days()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-btr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();
            var dbPath = ApplicationDataPaths.DatabasePath;
            var cs = $"Data Source={dbPath};Pooling=False;";

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "BTR721",
                ClientName = "Bank Lag Traders",
                FinancialYear = "2026-27"
            });

            var bankingRepo = new SqliteBankingRepository(cs);
            bankingRepo.Initialize();
            var masterRepo = new SqliteMasterRepository(cs);
            masterRepo.Initialize();

            var hdfc = bankingRepo.UpsertAccount(new BankAccountRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, BankName = "HDFC", AccountNumber = "1111", LedgerName = "HDFC Bank" });
            var sbi = bankingRepo.UpsertAccount(new BankAccountRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, BankName = "SBI", AccountNumber = "2222", LedgerName = "SBI Bank" });
            var hdfcId = hdfc.Id;
            var sbiId = sbi.Id;

            var stmt1 = bankingRepo.SaveStatement(new BankStatementRecord
            {
                ClientId = client.Id, FinancialYear = client.FinancialYear, BankAccountId = hdfcId,
                SourceFile = "hdfc.xlsx", SourceSheet = "Sheet1", FileHash = "h1",
                PeriodFrom = new DateTime(2026, 5, 1), PeriodTo = new DateTime(2026, 7, 31)
            });
            var stmt2 = bankingRepo.SaveStatement(new BankStatementRecord
            {
                ClientId = client.Id, FinancialYear = client.FinancialYear, BankAccountId = sbiId,
                SourceFile = "sbi.xlsx", SourceSheet = "Sheet1", FileHash = "h2",
                PeriodFrom = new DateTime(2026, 5, 1), PeriodTo = new DateTime(2026, 7, 31)
            });

            bankingRepo.InsertTransactions(
            [
                // Pair 1: T+2 clearing lag
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt1, BankAccountId = hdfcId,
                    TransactionDate = new DateTime(2026, 5, 10), Narration = "NEFT-UTR77889900-TO SBI", ReferenceNumber = "UTR77889900",
                    Debit = 50000m, Mode = "Payment", TransactionId = "BTR-D1", Fingerprint = "fp-btr-d1"
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt2, BankAccountId = sbiId,
                    TransactionDate = new DateTime(2026, 5, 12), Narration = "NEFT-UTR77889900-FROM HDFC", ReferenceNumber = "UTR77889900",
                    Credit = 50000m, Mode = "Receipt", TransactionId = "BTR-C1", Fingerprint = "fp-btr-c1"
                },
                // Pair 2: T+0 and T+1 both match; T+0 must rank first
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt1, BankAccountId = hdfcId,
                    TransactionDate = new DateTime(2026, 6, 1), Narration = "NEFT-UTR44556611-TO SBI", ReferenceNumber = "UTR44556611",
                    Debit = 25000m, Mode = "Payment", TransactionId = "BTR-D2", Fingerprint = "fp-btr-d2"
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt2, BankAccountId = sbiId,
                    TransactionDate = new DateTime(2026, 6, 1), Narration = "NEFT-UTR44556611-FROM HDFC", ReferenceNumber = "UTR44556611",
                    Credit = 25000m, Mode = "Receipt", TransactionId = "BTR-C2-T0", Fingerprint = "fp-btr-c2-t0"
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt2, BankAccountId = sbiId,
                    TransactionDate = new DateTime(2026, 6, 2), Narration = "NEFT-UTR44556611-FROM HDFC", ReferenceNumber = "UTR44556611",
                    Credit = 25000m, Mode = "Receipt", TransactionId = "BTR-C2-T1", Fingerprint = "fp-btr-c2-t1"
                },
                // ManualLink <= 7 days allowed, 8 days rejected
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt1, BankAccountId = hdfcId,
                    TransactionDate = new DateTime(2026, 7, 1), Narration = "CHQ 1", Debit = 7000m, Mode = "Payment", TransactionId = "BTR-MD1", Fingerprint = "fp-btr-md1"
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt2, BankAccountId = sbiId,
                    TransactionDate = new DateTime(2026, 7, 7), Narration = "CHQ CLG 6D", Credit = 7000m, Mode = "Receipt", TransactionId = "BTR-MC6", Fingerprint = "fp-btr-mc6"
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, StatementId = stmt2, BankAccountId = sbiId,
                    TransactionDate = new DateTime(2026, 7, 9), Narration = "CHQ CLG 8D", Credit = 7000m, Mode = "Receipt", TransactionId = "BTR-MC8", Fingerprint = "fp-btr-mc8"
                }
            ]);

            var service = new BankTransferReconciliationService(bankingRepo, masterRepo);
            var matches = service.Reconcile(client.Id, client.FinancialYear);
            var allTx = bankingRepo.GetTransactions(client.Id, client.FinancialYear, includeArchived: true).ToDictionary(t => t.TransactionId);

            Check(matches.Any(m => m.SourceTransactionId == allTx["BTR-D1"].Id && m.TargetTransactionId == allTx["BTR-C1"].Id),
                "Expected T+2 NEFT clearing lag match to succeed.");
            var rankedMatch = matches.FirstOrDefault(m => m.SourceTransactionId == allTx["BTR-D2"].Id);
            Check(rankedMatch is not null && rankedMatch.TargetTransactionId == allTx["BTR-C2-T0"].Id,
                "Expected T+0 exact date match to outrank T+1 candidate.");

            var manual6 = service.ManualLink(client.Id, client.FinancialYear, allTx["BTR-MD1"], allTx["BTR-MC6"]);
            Check(manual6.Status == "Matched", "ManualLink within 6 days (<=7) should succeed.");

            var rejected8 = false;
            try { service.ManualLink(client.Id, client.FinancialYear, allTx["BTR-MD1"], allTx["BTR-MC8"]); }
            catch (InvalidOperationException) { rejected8 = true; }
            Check(rejected8, "ManualLink across 8 days (>7) should throw InvalidOperationException.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestManualJournalBulkImportFlexibleXls()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-mjxls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var xlsPath = Path.Combine(tempRoot, "journal-import.xls");
            var content = string.Join("\r\n",
            [
                "Voucher No\tDate\tLedger\tAmount\tDr/Cr\tNarration\tTax Head\tRole\tVoucher Type",
                "JV-721\t15.05.2026\tOffice Rent\t5000.00\tDr\tMay Rent\t\tExpense\tJournal",
                "\t\tRent Payable\t5000.00\tCr\t\t\tPayable\t"
            ]);
            File.WriteAllText(xlsPath, content);

            var service = new ManualJournalBulkImportService();
            var result = service.ParseFile(xlsPath, 1, "2026-27", "Monthly");
            Check(result.Warnings.Count == 0 && result.Vouchers.Count == 1 && result.Vouchers[0].Lines.Count == 2,
                $"Expected 1 balanced voucher from flexible .xls import, got {result.Vouchers.Count} vouchers, warnings: {string.Join("; ", result.Warnings)}");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestFixedAssetExpenseGroupHierarchy()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-fahier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile { ClientCode = "FA721", ClientName = "Asset Hierarchy Co", FinancialYear = "2026-27" });

            var masterRepo = new SqliteMasterRepository($"Data Source={dbPath};Pooling=False;");
            masterRepo.Initialize();
            masterRepo.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Type = "Group", Name = "Indirect Expenses", Parent = "Primary" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Type = "Group", Name = "Office Maintenance", Parent = "Indirect Expenses" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Type = "Ledger", Name = "Depreciation", Parent = "Indirect Expenses" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Type = "Ledger", Name = "IT Upkeep Exp", Parent = "Office Maintenance" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Type = "Ledger", Name = "Cash", Parent = "Cash-in-Hand" }
            ]);

            var tallyRepo = new SqliteTallyRepository($"Data Source={dbPath};Pooling=False;");
            var discovery = new FixedAssetDiscoveryService(masterRepo, tallyRepo);
            var options = discovery.GetExpenseLedgerOptions(client.Id, client.FinancialYear);
            Check(options.Any(o => o.Name == "Depreciation") && options.Any(o => o.Name == "IT Upkeep Exp"),
                $"Expected nested expense subgroup ledger in options, got: {string.Join(", ", options.Select(o => o.Name))}");
            Check(!options.Any(o => o.Name == "Cash"),
                "GetExpenseLedgerOptions must not return non-expense Cash-in-Hand ledger.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestFinanceControlInventoryAndCashFlow()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-fcc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            new SqliteClientRepository(ApplicationDataPaths.DatabasePath).Initialize();
            var dbPath = ApplicationDataPaths.DatabasePath;
            var cs = $"Data Source={dbPath};Pooling=False;";

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile { ClientCode = "FCC721", ClientName = "Control Center Co", FinancialYear = "2024-25" });

            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var bankingRepo = new SqliteBankingRepository(cs);
            bankingRepo.Initialize();
            var fcc = new SqliteFinanceControlRepository(dbPath);
            fcc.Initialize();

            fcc.SaveInventoryPolicy(new InventoryPolicyRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                StockItemName = "Steel Rod",
                OpeningQuantity = 10m
            });
            purchaseRepo.SaveManualImport(
                client.Id,
                client.FinancialYear,
                new PurchaseManualImportResult
                {
                    SourcePath = @"C:\temp\p.xlsx",
                    PurchaseRows = 1,
                    Records =
                    [
                        new PurchaseImportRecord
                        {
                            Destination = "Purchase", DocumentType = "Tax Invoice",
                            SupplierName = "Mill", SupplierGstin = "29AAAAA1111A1Z1", DocumentNumber = "P1", DocumentDate = new DateTime(2024, 5, 1),
                            ItemName = "Steel Rod", ActualQuantity = 5m, TaxableValue = 500m, DocumentValue = 500m
                        }
                    ]
                },
                replaceExisting: false);
            salesRepo.SaveManualImport(
                client.Id,
                client.FinancialYear,
                new SalesManualImportResult
                {
                    SourcePath = @"C:\temp\s.xlsx",
                    SalesRows = 1,
                    Records =
                    [
                        new SalesImportRecord
                        {
                            Destination = "Sales", DocumentType = "Tax Invoice",
                            CustomerName = "Buyer", CustomerGstin = "29BBBBB1111B1Z1", DocumentNumber = "S1", DocumentDate = new DateTime(2024, 5, 2),
                            ItemName = "Steel Rod", ActualQuantity = 20m, TaxableValue = 2000m, DocumentValue = 2000m
                        }
                    ]
                },
                replaceExisting: false);

            var inv = fcc.GetInventoryIntelligence(client.Id, client.FinancialYear);
            var steel = inv.Single(r => r.StockItemName == "Steel Rod");
            Check(steel.OpeningQuantity == 10m && steel.PurchaseQuantity == 5m && steel.SalesQuantity == 20m && steel.EstimatedAvailable == -5m,
                $"Inventory math wrong: Open={steel.OpeningQuantity}, Pur={steel.PurchaseQuantity}, Sal={steel.SalesQuantity}, Avail={steel.EstimatedAvailable}");
            Check(steel.Alert.Contains("Negative stock", StringComparison.OrdinalIgnoreCase),
                $"Expected Negative stock alert, got '{steel.Alert}'.");

            // Seed CashOpening=1000, Cash Receipt=+500, Matched Inter-Bank (must exclude!), Unmatched Bank Outflow=-200, Expired Recurring=9999
            fcc.SaveCashEntrySettingsOpening(client.Id, client.FinancialYear, 1000m); // Helper below uses SQL or SaveCashSettings
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void SaveCashEntrySettingsOpening(this SqliteFinanceControlRepository _, long clientId, string fy, decimal opening)
    {
        var cs = $"Data Source={ApplicationDataPaths.DatabasePath};Pooling=False;";
        var banking = new SqliteBankingRepository(cs);
        banking.SaveCashSettings(new CashEntrySettings { ClientId = clientId, FinancialYear = fy, OpeningBalance = opening });
        var a1 = banking.UpsertAccount(new BankAccountRecord { ClientId = clientId, FinancialYear = fy, BankName = "SBI", AccountNumber = "1", LedgerName = "SBI" }).Id;
        var a2 = banking.UpsertAccount(new BankAccountRecord { ClientId = clientId, FinancialYear = fy, BankName = "HDFC", AccountNumber = "2", LedgerName = "HDFC" }).Id;

        var s1 = banking.SaveStatement(new BankStatementRecord
        {
            ClientId = clientId, FinancialYear = fy, BankAccountId = a1,
            SourceFile = "sbi-fcc.xlsx", SourceSheet = "Sheet1", FileHash = "fcc-h1",
            PeriodFrom = new DateTime(2024, 5, 1), PeriodTo = new DateTime(2024, 5, 31)
        });
        var s2 = banking.SaveStatement(new BankStatementRecord
        {
            ClientId = clientId, FinancialYear = fy, BankAccountId = a2,
            SourceFile = "hdfc-fcc.xlsx", SourceSheet = "Sheet1", FileHash = "fcc-h2",
            PeriodFrom = new DateTime(2024, 5, 1), PeriodTo = new DateTime(2024, 5, 31)
        });

        banking.InsertTransactions(
        [
            new BankTransactionRecord
            {
                ClientId = clientId, FinancialYear = fy, StatementId = s1, BankAccountId = a1, TransactionDate = new DateTime(2024, 5, 5),
                Narration = "Transfer Out", Debit = 400m, Mode = "Contra", TransactionId = "MATCHED-1", Fingerprint = "fp-fcc-m1", RecordStatus = "Active"
            },
            new BankTransactionRecord
            {
                ClientId = clientId, FinancialYear = fy, StatementId = s2, BankAccountId = a2, TransactionDate = new DateTime(2024, 5, 5),
                Narration = "Transfer In", Credit = 400m, Mode = "Contra", TransactionId = "MATCHED-2", Fingerprint = "fp-fcc-m2", RecordStatus = "Active"
            },
            new BankTransactionRecord
            {
                ClientId = clientId, FinancialYear = fy, StatementId = s1, BankAccountId = a1, TransactionDate = new DateTime(2024, 5, 6),
                Narration = "Rent Paid", Debit = 200m, Mode = "Payment", TransactionId = "REAL-OUT", Fingerprint = "fp-fcc-out", RecordStatus = "Active"
            }
        ]);
        var txs = banking.GetTransactions(clientId, fy).ToDictionary(t => t.TransactionId);
        banking.ReplaceTransferMatches(clientId, fy,
        [
            new BankTransferMatch
            {
                ClientId = clientId, FinancialYear = fy, SourceTransactionId = txs["MATCHED-1"].Id,
                TargetTransactionId = txs["MATCHED-2"].Id, MatchId = "TRF-FCC", MatchDate = new DateTime(2024, 5, 5),
                Amount = 400m, Status = "Matched"
            }
        ]);
        banking.SaveCashEntry(new CashEntryRecord
        {
            ClientId = clientId, FinancialYear = fy, EntryDate = new DateTime(2024, 5, 8),
            VoucherType = "Receipt", EntryLedger = "Sales", Credit = 500m, EntryId = "CR-1"
        });

        var fcc = new SqliteFinanceControlRepository(ApplicationDataPaths.DatabasePath);
        fcc.SaveRecurringTemplate(new RecurringCashFlowTemplate
        {
            ClientId = clientId, FinancialYear = fy, Name = "Expired Past", Direction = "Outflow",
            Amount = 9999m, DayOfMonth = 15, StartDate = new DateTime(2024, 4, 1), EndDate = new DateTime(2025, 3, 31), IsActive = true
        });

        var rows = fcc.GetCashFlow(clientId, fy, monthsForward: 0);
        var may = rows.Single(r => r.Period == "May 2024");
        Check(may.ActualInflow == 500m && may.ActualOutflow == 200m && may.Net == 300m && may.Closing == 1300m,
            $"CashFlow May 2024 mismatch: In={may.ActualInflow}, Out={may.ActualOutflow}, Net={may.Net}, Close={may.Closing}");
        Check(rows.All(r => r.PlannedOutflow == 0m),
            "Past FY 2024-25 recurring template must not apply projected outflow to closed historical months.");
    }

    private static void TestPortalChromeProfilePruning()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-fa-chrome-{Guid.NewGuid():N}");
        var stale = Path.Combine(tempDir, "stale-profile");
        var fresh = Path.Combine(tempDir, "fresh-profile");
        try
        {
            Directory.CreateDirectory(stale);
            Directory.CreateDirectory(fresh);
            File.WriteAllText(Path.Combine(stale, "dummy.txt"), "old");
            File.WriteAllText(Path.Combine(fresh, "dummy.txt"), "new");
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-30));
            Directory.SetLastWriteTimeUtc(fresh, DateTime.UtcNow.AddHours(-1));

            var method = typeof(ApplicationStorageMaintenanceService).GetMethod(
                "PruneStalePortalChromeProfiles",
                BindingFlags.NonPublic | BindingFlags.Static,
                null,
                [typeof(string), typeof(TimeSpan)],
                null) ?? throw new InvalidOperationException("PruneStalePortalChromeProfiles(string, TimeSpan) not found.");

            var deleted = (int)method.Invoke(null, [tempDir, TimeSpan.FromHours(24)])!;
            Check(deleted == 1 && !Directory.Exists(stale) && Directory.Exists(fresh),
                $"Expected only stale PortalChrome dir deleted (deleted={deleted}).");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void TestV400738GstTaxBreakupPersistenceAndHydration()
    {
        Check(!AccountingRefreshCoordinator.IsQuarterlyPeriodLabel("Apr-2025"),
            "Monthly period label 'Apr-2025' must NOT be misclassified as Quarterly.");
        Check(AccountingRefreshCoordinator.IsQuarterlyPeriodLabel("Apr-Jun 2025"),
            "Quarterly period label 'Apr-Jun 2025' must be detected as Quarterly.");
        Check(AccountingRefreshCoordinator.IsQuarterlyPeriodLabel("Oct to Dec 2025"),
            "Quarterly period label 'Oct to Dec 2025' must be detected as Quarterly.");

        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-gstb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "GSTB738",
                ClientName = "Head Breakup Co",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();

            journalRepo.SaveVoucher(new JournalVoucher
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                PeriodKey = "202507",
                PeriodLabel = "Jul 2025",
                VoucherDate = new DateTime(2025, 7, 31),
                VoucherNumber = "JV-202507",
                OutputIgst = 0m,
                OutputCgst = 40726.52m,
                OutputSgst = 40726.52m,
                RcmIgst = 586.70m,
                NormalInputIgst = 103258.97m,
                NormalInputCgst = 0.90m,
                NormalInputSgst = 0.90m,
                RcmClaimIgst = 586.70m,
                InputIgst = 103845.67m,
                InputCgst = 0.90m,
                InputSgst = 0.90m
            });

            purchaseRepo.SaveManualImport(client.Id, client.FinancialYear, new PurchaseManualImportResult
            {
                SourcePath = @"C:\temp\rcm-jul.xlsx",
                PurchaseRows = 1,
                Records =
                [
                    new PurchaseImportRecord
                    {
                        Destination = "RCM",
                        GstApplicability = PurchaseTreatmentPolicy.RcmSameMonth,
                        SupplierGstin = "27AABCU9603R1ZM",
                        SupplierName = "GTA Carrier",
                        DocumentType = "Invoice",
                        DocumentNumber = "RCM-01",
                        DocumentDate = new DateTime(2025, 7, 10),
                        GstDate = new DateTime(2025, 7, 10),
                        TaxableValue = 11734m,
                        Igst = 586.70m,
                        DocumentValue = 12320.70m,
                        Rate = 5m,
                        RateKnown = true
                    }
                ]
            }, replaceExisting: true);

            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202507",
                PeriodLabel = "Jul-2025",
                FilingFrequency = "Monthly",
                OutwardIgst = 26260.20m,
                OutwardCgst = 27596.43m,
                OutwardSgst = 27596.43m,
                RcmTaxable = 11734m,
                RcmIgst = 586.70m,
                NetItcIgst = 103845.67m,
                NetItcCgst = 0.90m,
                NetItcSgst = 0.90m,
                ParseValid = true,
                PaymentRows =
                [
                    new Gstr3bPaymentRow { Section = "Other than reverse charge", TaxHead = "IGST", NetTaxPayable = 26260.20m, ItcIntegrated = 26260.20m },
                    new Gstr3bPaymentRow { Section = "Other than reverse charge", TaxHead = "CGST", NetTaxPayable = 27596.43m, ItcIntegrated = 27595.53m, ItcCentral = 0.90m },
                    new Gstr3bPaymentRow { Section = "Other than reverse charge", TaxHead = "SGST", NetTaxPayable = 27596.43m, ItcIntegrated = 27595.53m, ItcState = 0.90m },
                    new Gstr3bPaymentRow { Section = "Reverse charge", TaxHead = "IGST", NetTaxPayable = 586.70m, PaidCash = 586.70m }
                ]
            });

            var reconService = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var count = reconService.Reconcile(client.Id, client.FinancialYear);
            Check(count == 1, $"Expected 1 reconciliation row, got {count}.");

            var row = gstRepo.GetReconciliation(client.Id, client.FinancialYear).Single();
            Check(row.TaxBreakup.IsPopulated, "Persisted GstReconciliationRow must retain populated TaxBreakup.");
            Check(row.TaxBreakup.BooksOutput.Igst == 0m && row.TaxBreakup.BooksOutput.Cgst == 40726.52m && row.TaxBreakup.BooksOutput.Sgst == 40726.52m,
                "BooksOutput head-wise breakup mismatch.");
            Check(row.TaxBreakup.PortalOutput.Igst == 26260.20m && row.TaxBreakup.PortalOutput.Cgst == 27596.43m && row.TaxBreakup.PortalOutput.Sgst == 27596.43m,
                "PortalOutput head-wise breakup mismatch.");
            Check(row.TaxBreakup.BooksNormalItc.Igst == 103258.97m && row.TaxBreakup.BooksRcmClaimedItc.Igst == 586.70m && row.TaxBreakup.BooksItc.Igst == 103845.67m,
                "Books ITC Normal + RCM Claimed head-wise split mismatch.");
            Check(row.TaxBreakup.RcmCash.Igst == 586.70m && row.TaxBreakup.CashPaid.Igst == 586.70m,
                "Table 6.1 CashPaid / RcmCash head-wise breakup mismatch.");

            // Legacy row without TaxBreakupJson must hydrate identically via BuildTaxBreakupsByPeriod.
            var hydrated = reconService.BuildTaxBreakupsByPeriod(client.Id, client.FinancialYear, "Monthly");
            Check(hydrated.TryGetValue("202507", out var liveBreakup) && liveBreakup is { IsPopulated: true },
                "BuildTaxBreakupsByPeriod must hydrate period 202507.");
            Check(liveBreakup!.PortalOutput.Igst == 26260.20m && liveBreakup.BooksOutput.Cgst == 40726.52m,
                "Hydrated TaxBreakup values must match reconciled values.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400739NonAccountingHeartbeatsDoNotInvalidateWorkspaceCache()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-hb739-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "HB739",
                ClientName = "Heartbeat Guard Co",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var tallyRepo = new SqliteTallyRepository();
            tallyRepo.Initialize();
            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var autoRepo = new SqliteAutomationRepository();
            autoRepo.Initialize();
            var importActivityRepo = new SqliteImportActivityRepository();
            importActivityRepo.Initialize();
            var govRepo = new SqliteGovernanceRepository();
            govRepo.Initialize();
            var securityRepo = new ServerSecurityRepository();
            securityRepo.Initialize();

            var company = new TallyCompanyInfo
            {
                CompanyKey = "KEY-HB739",
                Name = "Heartbeat Guard Pvt Ltd",
                CompanyNumber = "10001",
                Gstin = client.Gstin,
                StateName = "Karnataka",
                FinancialYear = client.FinancialYear,
                GroupCount = 42,
                LedgerCount = 120,
                VoucherCount = 500
            };
            tallyRepo.ConfirmLink(client.Id, company);
            var watchDir = Path.Combine(tempRoot, "AutoWatch");
            Directory.CreateDirectory(watchDir);
            var folder = autoRepo.Register("F-HB739", client.Id, client.FinancialYear, watchDir, client.ClientName);

            // Establish baseline logical accounting source stamp.
            var baselineStamp = SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath);

            // 1. Tally heartbeat UpdateCompanySeen: first call persists, second identical call within 30s is throttled,
            //    third call with changed LedgerCount writes immediately — NONE may advance logical accounting stamp.
            tallyRepo.UpdateCompanySeen(company);
            var seenAfterFirst = tallyRepo.GetLinkForClient(client.Id)?.LastSeenUtc;
            Check(seenAfterFirst.HasValue, "First UpdateCompanySeen must persist LastSeenUtc.");
            Check(SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath) == baselineStamp,
                "UpdateCompanySeen heartbeat must NOT invalidate workspace logical source stamp.");

            Thread.Sleep(25);
            tallyRepo.UpdateCompanySeen(company);
            var seenAfterThrottled = tallyRepo.GetLinkForClient(client.Id)?.LastSeenUtc;
            Check(seenAfterThrottled == seenAfterFirst,
                "Identical UpdateCompanySeen heartbeat within 30s must be throttled without rewriting SQLite.");

            var updatedCompany = new TallyCompanyInfo
            {
                CompanyKey = company.CompanyKey,
                Name = company.Name,
                CompanyNumber = company.CompanyNumber,
                Gstin = company.Gstin,
                StateName = company.StateName,
                FinancialYear = company.FinancialYear,
                GroupCount = company.GroupCount,
                LedgerCount = company.LedgerCount + 1,
                VoucherCount = company.VoucherCount
            };
            tallyRepo.UpdateCompanySeen(updatedCompany);
            var linkAfterChange = tallyRepo.GetLinkForClient(client.Id);
            Check(linkAfterChange is not null && linkAfterChange.LedgerCount == 121,
                "Changed UpdateCompanySeen metadata must bypass throttle and update immediately.");
            Check(SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath) == baselineStamp,
                "Changed UpdateCompanySeen heartbeat must NOT invalidate workspace logical source stamp.");

            // 2. Other Tally status / checkpoint / sync-state writes.
            tallyRepo.UpdateErp9CoreLiveStatus(client.Id, company.CompanyKey, "Live linked");
            tallyRepo.UpdateAuthorityCheckpoint(client.Id, updatedCompany, new TallyVoucherChangeMarker
            {
                Token = "ALT-100",
                GroupCount = 42,
                LedgerCount = 121,
                VoucherCount = 500
            }, "Current");
            tallyRepo.UpsertBankSyncState(new TallyBankSyncState
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                CompanyKey = company.CompanyKey,
                LastTallyChangeToken = "ALT-100",
                LastVoucherCount = 500,
                LastFyVoucherCount = 500,
                LastAlterId = 100
            });
            Check(SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath) == baselineStamp,
                "Tally checkpoint/status/bank-sync-state writes must NOT invalidate workspace logical source stamp.");

            // 3. GST portal scan / bootstrap fingerprint writes.
            var utcNow = DateTime.UtcNow;
            gstRepo.UpsertPortalSourceState(new GstPortalSourceState(
                client.Id,
                client.FinancialYear,
                client.Gstin,
                "GSTR3B",
                Path.Combine(tempRoot, "gstr3b.pdf"),
                "202507",
                2048L,
                utcNow,
                "FP-1",
                "HASH-1",
                utcNow,
                utcNow,
                null,
                "Scanned"));
            gstRepo.UpsertBootstrapState(new GstBootstrapState(
                client.Id,
                client.FinancialYear,
                client.Gstin,
                "DISC-1",
                utcNow,
                utcNow));
            Check(SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath) == baselineStamp,
                "GST portal source/bootstrap scan state writes must NOT invalidate workspace logical source stamp.");

            // 4. Automation history / pause, ImportActivity log, ServerPackage, Governance Backup record.
            autoRepo.SetPaused(folder.FolderId, true);
            autoRepo.SetPaused(folder.FolderId, false);
            autoRepo.RecordFile(new AutomationFileHistoryRecord
            {
                FolderId = folder.FolderId,
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                FilePath = Path.Combine(watchDir, "sample.xlsx"),
                FileHash = "HASH-HB739",
                FileType = "Bank",
                Status = "Duplicate",
                Detail = "No change",
                LastWriteUtc = DateTime.UtcNow,
                ProcessedUtc = DateTime.UtcNow
            });
            importActivityRepo.Record(new ImportActivity
            {
                ClientId = client.Id,
                ImportType = "GSTR-3B",
                PeriodLabel = "Jul 2025",
                RecordCount = 1,
                Status = "Checked",
                Details = "Heartbeat test"
            });
            securityRepo.SavePackage(new ServerPackageRecord
            {
                PackageKind = "desktop",
                FilePath = Path.Combine(tempRoot, "AAH.exe"),
                Sha256 = "ABC123",
                Version = "4.0.0.739"
            });
            govRepo.SaveBackupRecord(new VerifiedBackupRecord
            {
                BackupPath = Path.Combine(tempRoot, "backup.db"),
                Sha256 = "DEF456",
                FileSize = 1024,
                IntegrityResult = "ok",
                ScheduleClass = "Daily",
                CreatedUtc = DateTime.UtcNow,
                VerifiedUtc = DateTime.UtcNow,
                IsVerified = true
            });
            Check(SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath) == baselineStamp,
                "Automation/ImportActivity/ServerSecurity/Governance metadata writes must NOT invalidate workspace logical source stamp.");

            // 5. Real accounting write MUST advance logical source stamp so workspace caches DO refresh on real edits!
            Thread.Sleep(25);
            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202507",
                PeriodLabel = "Jul-2025",
                FilingFrequency = "Monthly",
                OutwardCgst = 1000m,
                OutwardSgst = 1000m,
                ParseValid = true
            });
            var afterAccountingStamp = SqliteNonAccountingWriteTracker.GetLogicalSourceStamp(dbPath);
            Check(afterAccountingStamp != baselineStamp,
                "Real accounting write (ReplaceReturn) MUST advance workspace logical source stamp.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400784Gstr3bTable311Section95AndNilFilingSelection()
    {
        // 1. Filed GSTR-3B Table 3.1.1(ii): "u/s 9(5)" must NEVER be parsed as 9.00 taxable value.
        const string filedZeroText = """
            (ii) Taxable supplies made by registered person through electronic commerce
            operator, on which electronic commerce operator is required to pay tax u/s 9(5)
            [to be furnished by registered person making supplies through electronic
            commerce operator]
            0.00 - - - -
            3.2 Out of supplies made in 3.1 (a) and 3.1.1 (i) above
            """;
        var zeroVec = Gstr3bPdfImportService.ExtractTable311SupplierVector(filedZeroText);
        Check(zeroVec.Length == 5 && zeroVec.All(v => v == 0m),
            $"Expected all zeros for filed Table 3.1.1(ii), got [{string.Join(", ", zeroVec)}].");

        const string filedNonZeroText = """
            (ii) Taxable supplies made by registered person through electronic commerce
            operator, on which electronic commerce operator is required to pay tax u/s 9(5)
            [to be furnished by registered person making supplies through electronic
            commerce operator]
            1,250.50 - - - -
            3.2 Out of supplies made in 3.1 (a) and 3.1.1 (i) above
            """;
        var nonZeroVec = Gstr3bPdfImportService.ExtractTable311SupplierVector(filedNonZeroText);
        Check(nonZeroVec[0] == 1250.50m && nonZeroVec[1] == 0m && nonZeroVec[2] == 0m && nonZeroVec[3] == 0m && nonZeroVec[4] == 0m,
            $"Expected [1250.50, 0, 0, 0, 0] for non-zero Table 3.1.1(ii), got [{string.Join(", ", nonZeroVec)}].");

        // 2. System Generated GSTR-3B with page break [1] before u/s 9(5) and "C. Table 3.2" end marker.
        const string sysGenText = """
            (ii) Taxable supplies made by registered person through electronic commerce
            System Generated FORM GSTR-3B
            [1]
            operator is required to pay tax u/s 9(5) [to be furnished by registered person
            making supplies through electronic commerce operator]
            0.00
            C. Table 3.2 of FORM GSTR-3B : Of the supplies shown in 3.1(a) above
            """;
        var sysGenVec = Gstr3bPdfImportService.ExtractTable311SupplierVector(sysGenText);
        Check(sysGenVec.Length == 5 && sysGenVec.All(v => v == 0m),
            $"Expected all zeros for system-generated Table 3.1.1(ii), got [{string.Join(", ", sysGenVec)}].");

        // 3. Startup DB repair in SqliteGstRepository + AccountingRefreshCoordinator automatic & manual Nil Filing preservation.
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-nil784-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "NIL784",
                ClientName = "Mitansh Gujarat Test",
                Gstin = "24AAQCM7513B1ZM",
                FinancialYear = "2025-26"
            });

            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();

            // Seed Purchase ITC in Oct 2025 (zero sales), Nov 2025 (zero sales), and Jan 2026 (has portal outward supplies).
            purchaseRepo.SaveManualImport(
                client.Id,
                client.FinancialYear,
                new PurchaseManualImportResult
                {
                    SourcePath = @"C:\temp\pur-oct.xlsx",
                    PurchaseRows = 3,
                    Records =
                    [
                        new PurchaseImportRecord
                        {
                            Destination = "Purchase",
                            DocumentType = "Tax Invoice",
                            SupplierName = "Gujarat Vendor",
                            SupplierGstin = "27AAAAA1111A1Z1",
                            DocumentNumber = "INV-OCT-1",
                            DocumentDate = new DateTime(2025, 10, 15),
                            GstDate = new DateTime(2025, 10, 15),
                            TaxableValue = 6610.17m,
                            Igst = 1189.83m,
                            DocumentValue = 7800.00m
                        },
                        new PurchaseImportRecord
                        {
                            Destination = "Purchase",
                            DocumentType = "Tax Invoice",
                            SupplierName = "Gujarat Vendor",
                            SupplierGstin = "27AAAAA1111A1Z1",
                            DocumentNumber = "INV-NOV-1",
                            DocumentDate = new DateTime(2025, 11, 15),
                            GstDate = new DateTime(2025, 11, 15),
                            TaxableValue = 11694.92m,
                            Cgst = 1052.54m,
                            Sgst = 1052.54m,
                            DocumentValue = 13800.00m
                        },
                        new PurchaseImportRecord
                        {
                            Destination = "Purchase",
                            DocumentType = "Tax Invoice",
                            SupplierName = "Gujarat Vendor",
                            SupplierGstin = "27AAAAA1111A1Z1",
                            DocumentNumber = "INV-JAN-1",
                            DocumentDate = new DateTime(2026, 1, 15),
                            GstDate = new DateTime(2026, 1, 15),
                            TaxableValue = 10000.00m,
                            Cgst = 900.00m,
                            Sgst = 900.00m,
                            DocumentValue = 11800.00m
                        }
                    ]
                },
                replaceExisting: false);

            // Seed corrupted pre-v4.0.0.784 GSTR-3B return for 202510 (taxable_value="9.00", is_nil_sales_period="NO")
            // AND a valid outward-supplies return for 202601 (OutwardTaxable=50000).
            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202510",
                PeriodLabel = "Oct-2025",
                FilingFrequency = "Monthly",
                ParseValid = true,
                RawText = filedZeroText,
                RawFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["period_end_key"] = "202510",
                    ["filing_frequency"] = "Monthly",
                    ["parse_valid"] = "YES",
                    ["is_nil_sales_period"] = "NO",
                    ["table_3_1.zero_rated.taxable_value"] = "0.00",
                    ["table_3_1.nil_exempted.taxable_value"] = "0.00",
                    ["table_3_1.non_gst_outward.taxable_value"] = "0.00",
                    ["table_3_1_1.ecommerce_operator_9_5.taxable_value"] = "0.00",
                    ["table_3_1_1.registered_supplier_9_5.taxable_value"] = "9.00",
                    ["table_3_1_1.registered_supplier_9_5.igst"] = "5.00"
                }
            });
            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202601",
                PeriodLabel = "Jan-2026",
                FilingFrequency = "Monthly",
                OutwardTaxable = 50000m,
                OutwardCgst = 4500m,
                OutwardSgst = 4500m,
                ParseValid = true,
                RawText = filedZeroText,
                RawFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["period_end_key"] = "202601",
                    ["filing_frequency"] = "Monthly",
                    ["parse_valid"] = "YES",
                    ["is_nil_sales_period"] = "NO",
                    ["table_3_1_1.registered_supplier_9_5.taxable_value"] = "9.00"
                }
            });

            // Re-run InitializeCore() (simulating next app launch) to trigger RepairTable311Section95NilSales startup migration.
            typeof(SqliteGstRepository)
                .GetMethod("InitializeCore", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(new SqliteGstRepository(dbPath), null);

            var repairedReturns = gstRepo.GetReturns(client.Id, client.FinancialYear)
                .ToDictionary(r => r.PeriodKey, StringComparer.OrdinalIgnoreCase);
            Check(repairedReturns["202510"].RawFields["table_3_1_1.registered_supplier_9_5.taxable_value"] == "0.00",
                "Startup repair failed to fix 202510 Table 3.1.1(ii) taxable_value from 9.00 to 0.00.");
            Check(repairedReturns["202510"].RawFields["is_nil_sales_period"] == "YES",
                "Startup repair failed to reclassify zero-outward 202510 as is_nil_sales_period=YES.");
            Check(repairedReturns["202601"].RawFields["table_3_1_1.registered_supplier_9_5.taxable_value"] == "0.00",
                "Startup repair failed to fix 202601 Table 3.1.1(ii) taxable_value from 9.00 to 0.00.");
            Check(repairedReturns["202601"].RawFields["is_nil_sales_period"] == "NO",
                "Startup repair must keep positive-outward 202601 as is_nil_sales_period=NO.");

            // Verify AccountingRefreshCoordinator auto-selects 202510 as Nil Sales and preserves manual Nil Sales
            // for zero-outward 202511 (even if a valid GSTR-3B return exists with is_nil_sales_period=NO and 0 outward).
            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202511",
                PeriodLabel = "Nov-2025",
                FilingFrequency = "Monthly",
                ParseValid = true,
                RawFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["period_end_key"] = "202511",
                    ["filing_frequency"] = "Monthly",
                    ["parse_valid"] = "YES",
                    ["is_nil_sales_period"] = "NO",
                    ["nil_parser_version"] = "FIX44-311-95"
                }
            });

            var journalGen = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var masterSync = new MasterSynchronizationService(masterRepo, purchaseRepo, salesRepo, journalRepo);
            var gstRecon = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var coordinator = new AccountingRefreshCoordinator(masterSync, journalGen, gstRecon, gstRepo, journalRepo);

            coordinator.SaveNilSalesSelectionsAsync(client, ["202511", "202601"]).GetAwaiter().GetResult();

            var settings = journalRepo.GetSettings(client.Id, client.FinancialYear);
            var savedPeriods = GstJournalGenerationService.ParsePipePeriodSet(settings.NilSalesPeriods);
            Check(savedPeriods.Contains("202510"), "Auto-detected Nil Sales period 202510 should be selected.");
            Check(savedPeriods.Contains("202511"), "Manual Nil Filing selection on zero-outward 202511 must NOT be erased on refresh.");
            Check(!savedPeriods.Contains("202601"), "Period 202601 with portal outward supplies must NOT remain selected as Nil Sales.");

            var options = coordinator.GetNilSalesOptions(client).ToDictionary(o => o.PeriodKey, StringComparer.OrdinalIgnoreCase);
            Check(options["202510"].IsSelected && options["202510"].IsAutomatic,
                "202510 option should appear selected and automatic.");
            Check(options["202511"].IsSelected && !options["202511"].IsAutomatic,
                "202511 manual Nil Filing option should remain selected and user-editable.");
            Check(!options["202601"].IsSelected && options["202601"].IsAutomatic &&
                  options["202601"].Source == "GSTR-3B has outward supplies",
                $"202601 with portal outward supplies should be automatic/locked unselected, got Selected={options["202601"].IsSelected}, Auto={options["202601"].IsAutomatic}, Source='{options["202601"].Source}'.");

            // 4. TallyAuthorityLedgerBookBuilder: verify Balance Sheet & P&L linkage to TallyVoucherXmlAuthority
            // (includes Tally-only Journals, direct Tally edits, opening balances, ignores cancelled/optional, zero double-counting).
            var tallyMasters = new[]
            {
                new MasterRecord { Type = "Group", Name = "Capital Account", Parent = "Primary" },
                new MasterRecord { Type = "Group", Name = "Current Assets", Parent = "Primary" },
                new MasterRecord { Type = "Group", Name = "Current Liabilities", Parent = "Primary" },
                new MasterRecord { Type = "Group", Name = "Indirect Expenses", Parent = "Primary" },
                new MasterRecord { Type = "Group", Name = "Sales Accounts", Parent = "Primary" },
                new MasterRecord { Type = "Ledger", Name = "Owners Capital", Parent = "Capital Account", OpeningBalance = -100000m, Source = "Live Tally" },
                new MasterRecord { Type = "Ledger", Name = "HDFC Bank", Parent = "Current Assets", OpeningBalance = 100000m, Source = "Live Tally" },
                new MasterRecord { Type = "Ledger", Name = "Professional Fees", Parent = "Indirect Expenses", OpeningBalance = 0m, Source = "Live Tally" },
                new MasterRecord { Type = "Ledger", Name = "CA Santoshkumar", Parent = "Current Liabilities", OpeningBalance = 0m, Source = "Live Tally" },
                new MasterRecord { Type = "Ledger", Name = "Sales @ 18%", Parent = "Sales Accounts", OpeningBalance = 0m, Source = "Live Tally" }
            };
            var tallyVouchers = new[]
            {
                // Tally-only Journal (Professional Fees Dr 15,000 / CA Santoshkumar Cr 15,000)
                new TallyVoucherXmlSnapshot(
                    "2394", "GUID-2394", "Journal", new DateTime(2025, 7, 5),
                    """
                    <VOUCHER VCHTYPE="Journal">
                      <DATE>20250705</DATE>
                      <VOUCHERTYPENAME>Journal</VOUCHERTYPENAME>
                      <VOUCHERNUMBER>82</VOUCHERNUMBER>
                      <PARTYLEDGERNAME>CA Santoshkumar</PARTYLEDGERNAME>
                      <NARRATION>Audit &amp; Professional fees</NARRATION>
                      <ALLLEDGERENTRIES.LIST><LEDGERNAME>Professional Fees</LEDGERNAME><AMOUNT>-15000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                      <ALLLEDGERENTRIES.LIST><LEDGERNAME>CA Santoshkumar</LEDGERNAME><AMOUNT>15000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                    </VOUCHER>
                    """),
                // Sales voucher using LEDGERENTRIES.LIST + ALLINVENTORYENTRIES.LIST/ACCOUNTINGALLOCATIONS.LIST
                new TallyVoucherXmlSnapshot(
                    "1662", "GUID-1662", "Sales", new DateTime(2026, 1, 1),
                    """
                    <VOUCHER VCHTYPE="Sales">
                      <DATE>20260101</DATE>
                      <VOUCHERTYPENAME>Sales</VOUCHERTYPENAME>
                      <VOUCHERNUMBER>199</VOUCHERNUMBER>
                      <LEDGERENTRIES.LIST><LEDGERNAME>HDFC Bank</LEDGERNAME><AMOUNT>-50000.00</AMOUNT></LEDGERENTRIES.LIST>
                      <ALLINVENTORYENTRIES.LIST>
                        <ACCOUNTINGALLOCATIONS.LIST><LEDGERNAME>Sales @ 18%</LEDGERNAME><AMOUNT>50000.00</AMOUNT></ACCOUNTINGALLOCATIONS.LIST>
                      </ALLINVENTORYENTRIES.LIST>
                    </VOUCHER>
                    """),
                // Cancelled voucher must be excluded
                new TallyVoucherXmlSnapshot(
                    "9999", "GUID-9999", "Journal", new DateTime(2025, 8, 1),
                    """
                    <VOUCHER VCHTYPE="Journal">
                      <DATE>20250801</DATE>
                      <ISCANCELLED>Yes</ISCANCELLED>
                      <ALLLEDGERENTRIES.LIST><LEDGERNAME>Professional Fees</LEDGERNAME><AMOUNT>-99999.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                      <ALLLEDGERENTRIES.LIST><LEDGERNAME>HDFC Bank</LEDGERNAME><AMOUNT>99999.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                    </VOUCHER>
                    """)
            };
            var tallyBook = AccountingAutomationHub.Infrastructure.Accounting.TallyAuthorityLedgerBookBuilder.Build(
                client.Id, client.FinancialYear, "Mitansh Test Co", tallyMasters, tallyVouchers);
            Check(tallyBook.VoucherCount == 2, $"Expected 2 active Tally vouchers (excluding cancelled), got {tallyBook.VoucherCount}.");
            Check(tallyBook.Get("HDFC Bank")?.ClosingBalance == 150000m,
                $"Expected HDFC Bank closing 150,000 Dr, got {tallyBook.Get("HDFC Bank")?.ClosingBalance}.");
            Check(tallyBook.Get("Professional Fees")?.ClosingBalance == 15000m,
                $"Expected Professional Fees closing 15,000 Dr, got {tallyBook.Get("Professional Fees")?.ClosingBalance}.");
            Check(tallyBook.Get("CA Santoshkumar")?.ClosingBalance == -15000m,
                $"Expected CA Santoshkumar closing 15,000 Cr (-15000), got {tallyBook.Get("CA Santoshkumar")?.ClosingBalance}.");
            Check(tallyBook.Get("Sales @ 18%")?.ClosingBalance == -50000m,
                $"Expected Sales @ 18% closing 50,000 Cr (-50000), got {tallyBook.Get("Sales @ 18%")?.ClosingBalance}.");
            Check(tallyBook.Snapshots.Sum(s => s.ClosingBalance) == 0m,
                $"Tally-linked Trial Balance must sum to 0.00, got {tallyBook.Snapshots.Sum(s => s.ClosingBalance)}.");
            Check(tallyBook.GetMovements("Professional Fees").Count == 1,
                "Expected 1 Tally movement for Professional Fees.");

            Console.WriteLine("PASS v4.0.0.784 GSTR-3B Table 3.1.1(ii) u/s 9(5), Nil Filing guard & Tally-linked Balance Sheet authority.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400785CombinedYearEndMultiLedgerJournalAndCashClosure()
    {
        var fyEnd = new DateTime(2026, 3, 31);

        // 1. Combined Year-End Journal with opposite sides (Dr & Cr) + Net Auto-Balance
        var mixedCandidates = new[]
        {
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor Alpha", "Sundry Debtors", 15000m),     // Dr -> reversed Cr 15,000
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor Beta", "Sundry Debtors", 10000m),      // Dr -> reversed Cr 10,000
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Creditor Gamma", "Sundry Creditors", -20000m), // Cr -> reversed Dr 20,000
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Zero Party", "Sundry Debtors", 0m)
        };
        var journalPlan = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", fyEnd, isJournalMode: true, balancingLedger: "Capital Account", mixedCandidates);
        Check(string.IsNullOrEmpty(journalPlan.Error), $"Unexpected journalPlan error: {journalPlan.Error}");
        Check(journalPlan.Legs.Count == 3 && journalPlan.Skipped.Count == 1,
            $"Expected 3 legs + 1 skipped, got {journalPlan.Legs.Count}/{journalPlan.Skipped.Count}.");
        Check(journalPlan.TotalDr == 20000m && journalPlan.TotalCr == 25000m,
            $"Expected Dr 20,000 / Cr 25,000, got Dr {journalPlan.TotalDr} / Cr {journalPlan.TotalCr}.");
        Check(journalPlan.NeedsBalancingLedger && journalPlan.BalancingAmount == 5000m && journalPlan.BalancingDrCr == "Dr",
            $"Expected net auto-balance 5,000 Dr, got {journalPlan.BalancingAmount} {journalPlan.BalancingDrCr}.");

        var journalVoucher = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildJournalVoucher(
            1, "2025-26", fyEnd, journalPlan, "Capital Account", "TestUser");
        Check(journalVoucher.Lines.Count == 4, $"Expected 4 lines in combined Journal, got {journalVoucher.Lines.Count}.");
        Check(journalVoucher.Lines.Where(l => l.DrCr == "Dr").Sum(l => l.Amount) == 25000m &&
              journalVoucher.Lines.Where(l => l.DrCr == "Cr").Sum(l => l.Amount) == 25000m,
            "Combined Year-End Journal must balance exactly at 25,000 Dr == 25,000 Cr.");

        // 2. Self-Balanced Combined Year-End Journal (Dr == Cr => NO balancing ledger needed!)
        var exactCandidates = new[]
        {
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor Alpha", "Sundry Debtors", 20000m),
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Creditor Gamma", "Sundry Creditors", -20000m)
        };
        var exactJournalPlan = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", fyEnd, isJournalMode: true, balancingLedger: "", exactCandidates);
        Check(string.IsNullOrEmpty(exactJournalPlan.Error) && !exactJournalPlan.NeedsBalancingLedger,
            $"Self-balanced combined Journal should require no balancing ledger, got error='{exactJournalPlan.Error}'.");
        var exactVoucher = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildJournalVoucher(
            1, "2025-26", fyEnd, exactJournalPlan, "", "TestUser");
        Check(exactVoucher.Lines.Count == 2, $"Expected 2 lines for self-balanced Journal, got {exactVoucher.Lines.Count}.");

        // 3. Combined Year-End Cash with opposite sides:
        //    (a) Net Outflow (Dr 20,000 > Cr 12,000 => Payment, net Cr Cash 8,000); skips Bank/Cash safely!
        var cashOutflowCandidates = new[]
        {
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Creditor Gamma", "Sundry Creditors", -20000m), // Cr -> Dr 20,000
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor Alpha", "Sundry Debtors", 12000m),      // Dr -> Cr 12,000
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("HDFC Bank", "Bank Accounts", 50000m)          // Bank skipped in Cash mode
        };
        var cashPayPlan = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", fyEnd, isJournalMode: false, balancingLedger: "Cash", cashOutflowCandidates);
        Check(string.IsNullOrEmpty(cashPayPlan.Error) && cashPayPlan.UsesCashNetting &&
              cashPayPlan.EffectiveVoucherType == "Payment" && cashPayPlan.BalancingAmount == 8000m && cashPayPlan.BalancingDrCr == "Cr",
            $"Expected combined Cash Payment 8,000 Cr Cash, got {cashPayPlan.EffectiveVoucherType} {cashPayPlan.BalancingAmount} {cashPayPlan.BalancingDrCr} err='{cashPayPlan.Error}'.");
        Check(cashPayPlan.Skipped.Any(s => s.LedgerName == "HDFC Bank"), "Bank Accounts must be skipped in Cash combined mode.");

        //    (b) Net Inflow (Cr 25,000 > Dr 20,000 => Receipt, net Dr Cash 5,000)
        var cashRecPlan = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", fyEnd, isJournalMode: false, balancingLedger: "Cash", mixedCandidates);
        Check(string.IsNullOrEmpty(cashRecPlan.Error) && cashRecPlan.UsesCashNetting &&
              cashRecPlan.EffectiveVoucherType == "Receipt" && cashRecPlan.BalancingAmount == 5000m && cashRecPlan.BalancingDrCr == "Dr",
            $"Expected combined Cash Receipt 5,000 Dr Cash, got {cashRecPlan.EffectiveVoucherType} {cashRecPlan.BalancingAmount} {cashRecPlan.BalancingDrCr}.");

        //    (c) Exact Zero Net Cash (Dr == Cr => auto-routes to self-balanced Journal, never 0.00 Cash line)
        var cashZeroNetPlan = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", fyEnd, isJournalMode: false, balancingLedger: "Cash", exactCandidates);
        Check(string.IsNullOrEmpty(cashZeroNetPlan.Error) && !cashZeroNetPlan.UsesCashNetting && cashZeroNetPlan.EffectiveVoucherType == "Journal",
            "Zero-net combined Cash selection must route to self-balanced Journal instead of 0.00 Cash voucher.");

        // 4. End-to-end Tally XML Export for grouped ACLOSE-MULTI-CASH Payment voucher (1 voucher, 3 lines incl. net Cr Cash 8,000!)
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-ac785-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "AC785",
                ClientName = "Combined Cash Export Test",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            masterRepo.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Cash", Parent = "Cash-in-Hand", Type = "Ledger", Source = "Live Tally" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Creditor Gamma", Parent = "Sundry Creditors", Type = "Ledger", Source = "Live Tally" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Debtor Alpha", Parent = "Sundry Debtors", Type = "Ledger", Source = "Live Tally" }
            ], markUserEdited: false);

            var bankRepo = new SqliteBankingRepository();
            bankRepo.Initialize();
            var cashService = new CashEntryService(bankRepo, masterRepo);
            var cashSettings = cashService.EnsureSettings(client.Id, client.FinancialYear);
            var cashRows = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildCashRecords(
                client.Id, client.FinancialYear, fyEnd, cashPayPlan, "Cash", "TestUser");
            Check(cashRows.Count == 2, $"Expected 2 combined Cash rows, got {cashRows.Count}.");
            foreach (var row in cashRows)
            {
                var saved = cashService.ValidateAndSave(row, cashSettings);
                Check(saved.Status == "Ready", $"Expected Ready saved combined Cash row, got '{saved.Status}'.");
            }

            // Verify LedgerTotalService computes exact net Cash (-8,000 Cr) and closes both parties cleanly!
            var purRepo = new SqlitePurchaseRecordRepository(dbPath); purRepo.Initialize();
            var salRepo = new SqliteSalesRecordRepository(dbPath); salRepo.Initialize();
            var jrnRepo = new SqliteJournalRepository(); jrnRepo.Initialize();
            var prefRepo = new SqliteClientPreferenceRepository(); prefRepo.Initialize();
            var ledgerTotals = new AccountingAutomationHub.Infrastructure.Accounting.LedgerTotalService(
                bankRepo, purRepo, salRepo, jrnRepo, masterRepo, prefRepo);
            Check(ledgerTotals.Get(client.Id, client.FinancialYear, "Cash")?.ClosingBalance == -8000m,
                $"Expected net Cash closing -8,000 Cr, got {ledgerTotals.Get(client.Id, client.FinancialYear, "Cash")?.ClosingBalance}.");
            Check(ledgerTotals.Get(client.Id, client.FinancialYear, "Creditor Gamma")?.ClosingBalance == 20000m,
                "Expected Creditor Gamma +20,000 Dr leg.");
            Check(ledgerTotals.Get(client.Id, client.FinancialYear, "Debtor Alpha")?.ClosingBalance == -12000m,
                "Expected Debtor Alpha -12,000 Cr leg.");

            // Verify TallyAccountingVoucherExportService exports ONE grouped multi-ledger Payment voucher (not 2 separate vouchers)!
            var tallyRepo = new SqliteTallyRepository(); tallyRepo.Initialize();
            var stockRepo = new SqliteStockMasterRepository(); stockRepo.Initialize();
            var http = new TallyHttpService();
            var liveMasterSync = new TallyLiveMasterSynchronizationService(masterRepo, stockRepo, new TallyMasterImportService());
            var exporter = new TallyAccountingVoucherExportService(
                bankRepo, purRepo, salRepo, jrnRepo, masterRepo, stockRepo, tallyRepo, http, liveMasterSync);
            var company = new TallyCompanyInfo { CompanyKey = "TEST-KEY-785", Name = "Combined Cash Co", StartingFrom = "20250401" };
            var ranges = new[] { new TallyVoucherExportRange { FromDate = new DateTime(2025, 4, 1), ToDate = new DateTime(2026, 3, 31) } };
            var ledgerParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Cash"] = "Cash-in-Hand",
                ["Creditor Gamma"] = "Sundry Creditors",
                ["Debtor Alpha"] = "Sundry Debtors"
            };
            var prepared = exporter.PreviewCashVouchers(client, company, ranges, ledgerParents);
            Check(prepared.Count == 1, $"Expected 1 grouped multi-ledger Tally Cash voucher, got {prepared.Count}.");
            Check(prepared[0].VoucherType == "Payment" && prepared[0].EntryCount == 3 &&
                  prepared[0].TotalDr == 20000m && prepared[0].TotalCr == 20000m,
                $"Expected 1 Payment voucher with 3 entries balancing 20,000 Dr == 20,000 Cr, got {prepared[0].VoucherType} with {prepared[0].EntryCount} entries (Dr={prepared[0].TotalDr}, Cr={prepared[0].TotalCr}).");

            Console.WriteLine("PASS v4.0.0.785 Combined Year-End multi-ledger Journal & Cash Closure (+ grouped Tally export).");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400787TallyToBalanceSheetLiveLinkageAndRenameSync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-bs787-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "BS787",
                ClientName = "Tally Balance Sheet Live Sync Test",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var stockRepo = new SqliteStockMasterRepository();
            stockRepo.Initialize();
            var tallyRepo = new SqliteTallyRepository();
            tallyRepo.Initialize();
            var masterImport = new TallyMasterImportService();
            var liveMasterSync = new TallyLiveMasterSynchronizationService(masterRepo, stockRepo, masterImport);

            const string companyKey = "TEST-COMPANY-KEY-787";
            const string companyName = "Mitansh Test Co";

            // 1. Seed initial Live Tally Masters with a non-zero opening balance on Alpha Traders (MID 501)
            const string initialMasterXml = """
                <ENVELOPE><BODY><DATA><COLLECTION>
                  <GROUP NAME="Sundry Debtors"><NAME>Sundry Debtors</NAME><PARENT>Current Assets</PARENT><MASTERID>10</MASTERID><GUID>g-grp-10</GUID><ALTERID>10</ALTERID></GROUP>
                  <GROUP NAME="Sundry Creditors"><NAME>Sundry Creditors</NAME><PARENT>Current Liabilities</PARENT><MASTERID>11</MASTERID><GUID>g-grp-11</GUID><ALTERID>11</ALTERID></GROUP>
                  <GROUP NAME="Bank Accounts"><NAME>Bank Accounts</NAME><PARENT>Current Assets</PARENT><MASTERID>12</MASTERID><GUID>g-grp-12</GUID><ALTERID>12</ALTERID></GROUP>
                  <LEDGER NAME="Alpha Traders"><NAME>Alpha Traders</NAME><PARENT>Sundry Debtors</PARENT><OPENINGBALANCE>-50000.00</OPENINGBALANCE><MASTERID>501</MASTERID><GUID>g-led-501</GUID><ALTERID>100</ALTERID></LEDGER>
                  <LEDGER NAME="HDFC Bank"><NAME>HDFC Bank</NAME><PARENT>Bank Accounts</PARENT><OPENINGBALANCE>-10000.00</OPENINGBALANCE><MASTERID>502</MASTERID><GUID>g-led-502</GUID><ALTERID>101</ALTERID></LEDGER>
                </COLLECTION></DATA></BODY></ENVELOPE>
                """;
            liveMasterSync.Synchronize(initialMasterXml, client.Id, client.FinancialYear, companyName);

            var alphaInitial = masterRepo.Get(client.Id, client.FinancialYear, false, string.Empty)
                .Single(m => m.TallyMasterId == "501");
            Check(alphaInitial.Name == "Alpha Traders" && alphaInitial.Parent == "Sundry Debtors" && alphaInitial.OpeningBalance == 50000m,
                $"Expected initial Alpha Traders under Sundry Debtors with OB=50,000 Dr, got Name={alphaInitial.Name} Parent={alphaInitial.Parent} OB={alphaInitial.OpeningBalance}.");

            // 2. Seed historical TallyVoucherXmlAuthority + TallyVoucherIndex referencing "Alpha Traders"
            const string histVoucherXml = """
                <VOUCHER VCHTYPE="Receipt">
                  <DATE>20250615</DATE>
                  <VOUCHERTYPENAME>Receipt</VOUCHERTYPENAME>
                  <VOUCHERNUMBER>R-101</VOUCHERNUMBER>
                  <PARTYLEDGERNAME>Alpha Traders</PARTYLEDGERNAME>
                  <ALLLEDGERENTRIES.LIST><LEDGERNAME>HDFC Bank</LEDGERNAME><AMOUNT>-15000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                  <ALLLEDGERENTRIES.LIST><LEDGERNAME>Alpha Traders</LEDGERNAME><AMOUNT>15000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                </VOUCHER>
                """;
            tallyRepo.ReplaceVoucherXmlAuthority(companyKey, client.FinancialYear,
            [
                new TallyVoucherXmlSnapshot("9001", "v-guid-9001", "Receipt", new DateTime(2025, 6, 15), histVoucherXml)
                {
                    AlterId = "500"
                }
            ]);
            tallyRepo.ReplaceVoucherIndex(companyKey, client.FinancialYear,
            [
                new TallyVoucherIndexRecord
                {
                    CompanyKey = companyKey,
                    FinancialYear = client.FinancialYear,
                    MasterId = "9001",
                    AlterId = "500",
                    Guid = "v-guid-9001",
                    VoucherDate = new DateTime(2025, 6, 15),
                    VoucherType = "Receipt",
                    VoucherNumber = "R-101",
                    PartyLedger = "Alpha Traders",
                    DebitLedgers = "HDFC Bank",
                    CreditLedgers = "Alpha Traders",
                    Amount = 15000m
                }
            ]);

            // 3. Simulate Tally delta where Alpha Traders (MID 501) is RENAMED to "Alpha Retail Pvt Ltd",
            //    moved to Sundry Creditors, and its OpeningBalance is CLEARED to empty (<OPENINGBALANCE/> = 0)!
            const string deltaXml = """
                <ENVELOPE><BODY><DATA><COLLECTION>
                  <LEDGER NAME="Alpha Retail Pvt Ltd"><NAME>Alpha Retail Pvt Ltd</NAME><PARENT>Sundry Creditors</PARENT><OPENINGBALANCE></OPENINGBALANCE><MASTERID>501</MASTERID><GUID>g-led-501</GUID><ALTERID>102</ALTERID></LEDGER>
                </COLLECTION></DATA></BODY></ENVELOPE>
                """;
            liveMasterSync.SynchronizeDelta(deltaXml, client.Id, client.FinancialYear, companyName);

            var alphaAfter = masterRepo.Get(client.Id, client.FinancialYear, false, string.Empty)
                .Single(m => m.TallyMasterId == "501");
            Check(alphaAfter.Name == "Alpha Retail Pvt Ltd",
                $"Expected renamed ledger 'Alpha Retail Pvt Ltd', got '{alphaAfter.Name}'.");
            Check(alphaAfter.Parent == "Sundry Creditors",
                $"Expected updated parent 'Sundry Creditors', got '{alphaAfter.Parent}'.");
            Check(alphaAfter.OpeningBalance == 0m,
                $"Expected cleared OpeningBalance 0m (not stale 50,000m), got {alphaAfter.OpeningBalance}.");

            // 4. Propagate renamed ledger into TallyVoucherXmlAuthority + TallyVoucherIndex
            var rewritten = tallyRepo.PropagateRenamedLedgersInVoucherAuthority(
                companyKey,
                client.FinancialYear,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Alpha Traders"] = "Alpha Retail Pvt Ltd" });
            Check(rewritten == 1, $"Expected 1 rewritten voucher XML row, got {rewritten}.");

            var updatedIndex = tallyRepo.GetVoucherIndexRange(
                companyKey, client.FinancialYear, new DateTime(2025, 4, 1), new DateTime(2026, 3, 31));
            Check(updatedIndex.Count == 1 &&
                  updatedIndex[0].PartyLedger == "Alpha Retail Pvt Ltd" &&
                  updatedIndex[0].CreditLedgers == "Alpha Retail Pvt Ltd",
                $"Expected TallyVoucherIndex updated to renamed ledger, got Party='{updatedIndex[0].PartyLedger}' Cr='{updatedIndex[0].CreditLedgers}'.");

            // 5. Build Balance Sheet TallyAuthorityLedgerBook and verify NO orphan old name, exact new group & balance!
            var refreshedMasters = masterRepo.Get(client.Id, client.FinancialYear, false, string.Empty);
            var refreshedVouchers = tallyRepo.GetAllVoucherXmlAuthority(companyKey, client.FinancialYear);
            var book = AccountingAutomationHub.Infrastructure.Accounting.TallyAuthorityLedgerBookBuilder.Build(
                client.Id, client.FinancialYear, companyName, refreshedMasters, refreshedVouchers);
            Check(book.Get("Alpha Traders") is null,
                "Old renamed ledger name 'Alpha Traders' must NOT appear as an orphan in Tally Balance Sheet book.");
            var newSnap = book.Get("Alpha Retail Pvt Ltd");
            Check(newSnap is not null &&
                  newSnap.ParentGroup == "Sundry Creditors" &&
                  newSnap.OpeningBalance == 0m &&
                  newSnap.TotalCredit == 15000m &&
                  newSnap.ClosingBalance == -15000m,
                $"Expected renamed ledger under Sundry Creditors with OB=0 and Closing=-15,000 Cr, got Parent='{newSnap?.ParentGroup}' OB={newSnap?.OpeningBalance} Cr={newSnap?.TotalCredit} Cl={newSnap?.ClosingBalance}.");

            // 6. Verify source-level wiring contracts for immediate Tally sync & Balance Sheet live refresh
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "AAH", "src")))
                dir = dir.Parent;
            Check(dir is not null, "Could not locate repository root for v4.0.0.787 contracts.");
            var desktopDir = Path.Combine(dir!.FullName, "AAH", "src", "AccountingAutomationHub.Desktop");
            var mainVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MainWindowViewModel.cs"));
            var coord = File.ReadAllText(Path.Combine(desktopDir, "Services", "TallyLiveConnectionCoordinator.cs"));
            var stmtVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "AccountingStatementViewModel.cs"));

            Check(!mainVm.Contains("_workspaceStateCache.IsStartupPreparationComplete && _automationService.IsInitialLocalPreparationComplete", StringComparison.Ordinal),
                "Tally coordinator must not be blocked behind the multi-minute AutoImport startup disk scan.");
            var forceIdx = coord.IndexOf("if (forceLinkedSynchronization)", StringComparison.Ordinal);
            var prepIdx = coord.IndexOf("else if (!IsInitialLocalPreparationReady())", StringComparison.Ordinal);
            Check(forceIdx > 0 && prepIdx > forceIdx,
                "Manual/forced Tally refresh must be evaluated before IsInitialLocalPreparationReady deferral.");
            Check(coord.Contains("RefreshLiveAuthorityDeltaAsync", StringComparison.Ordinal) &&
                  coord.Contains("PropagateRenamedLedgersInVoucherAuthority", StringComparison.Ordinal),
                "TallyLiveConnectionCoordinator must expose live delta refresh and propagate renamed ledgers.");
            Check(stmtVm.Contains("PullLiveTallyDeltaAndRefreshAsync", StringComparison.Ordinal) &&
                  stmtVm.Contains("RefreshLiveAuthorityDeltaAsync", StringComparison.Ordinal),
                "AccountingStatementViewModel Refresh must trigger live Tally delta sync.");

            Console.WriteLine("PASS v4.0.0.787 Tally-to-Balance-Sheet live linkage, rename propagation, and zero opening balance sync.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400788DuplicateShadowDisambiguationAndAtomicCombinedCash()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-dup788-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "DUP788",
                ClientName = "Duplicate Shadow Disambiguation Test",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var bankRepo = new SqliteBankingRepository();
            bankRepo.Initialize();

            // 1. Seed unbound local Banking shadow first (under AAH client company), then Live Tally master
            //    with different Company & Parent — exact scenario of Amaresh Yalburga in live DB!
            masterRepo.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Amaresh Yalburga", Parent = "Suspense A/c", Type = "Ledger", Source = "Banking", Company = "Mitansh Technology India Private Limited", IsUserEdited = true }
            ], markUserEdited: true);
            masterRepo.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Cash", Parent = "Cash-in-Hand", Type = "Ledger", Source = "Live Tally", Company = "Mitansh KA", TallyMasterId = "10", TallyGuid = "g-10" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Amaresh Yalburga", Parent = "Sundry Debtors", Type = "Ledger", Source = "Live Tally", Company = "Mitansh KA", TallyMasterId = "235", TallyGuid = "g-235" },
                // Genuine duplicate: TWO distinct bound Live Tally ledgers of the same name must STILL be rejected!
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Real Tally Dup", Parent = "Sundry Debtors", Type = "Ledger", Source = "Live Tally", TallyMasterId = "301", TallyGuid = "g-301", Company = "Book A" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Real Tally Dup", Parent = "Sundry Debtors", Type = "Ledger", Source = "Live Tally", TallyMasterId = "302", TallyGuid = "g-302", Company = "Book B" }
            ], markUserEdited: false);

            var activeAmaresh = masterRepo.Get(client.Id, client.FinancialYear, false, string.Empty)
                .Where(m => m.Name.Equals("Amaresh Yalburga", StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(activeAmaresh.Length == 2, $"Expected 2 active rows (1 bound Tally + 1 unbound shadow), got {activeAmaresh.Length}.");

            var cashService = new CashEntryService(bankRepo, masterRepo);
            var settings = cashService.EnsureSettings(client.Id, client.FinancialYear);

            // Bound Live Tally + unbound shadow must disambiguate cleanly to Ready!
            var okEntry = cashService.ValidateAndSave(new CashEntryRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                EntryDate = new DateTime(2026, 3, 31),
                EntryLedger = "Amaresh Yalburga",
                Credit = 30669m,
                CommonLedger = "Cash",
                Narration = "Cash Receipt"
            }, settings, save: false);
            Check(okEntry.Status == "Ready" && okEntry.VoucherType == "Receipt",
                $"Expected bound Live Tally shadow disambiguation to succeed as Ready Receipt, got Status='{okEntry.Status}' Type='{okEntry.VoucherType}'.");
            Check(bankRepo.GetCashEntries(client.Id, client.FinancialYear).Count == 0,
                "save: false dry-run validation must not write to CashEntries.");

            // Genuine duplicate (2 distinct bound Tally MASTERIDs) must STILL be rejected!
            var dupEntry = cashService.ValidateAndSave(new CashEntryRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                EntryDate = new DateTime(2026, 3, 31),
                EntryLedger = "Real Tally Dup",
                Credit = 5000m,
                CommonLedger = "Cash",
                Narration = "Cash Receipt"
            }, settings, save: false);
            Check(dupEntry.Status.Contains("duplicate Masters", StringComparison.OrdinalIgnoreCase),
                $"Expected genuine duplicate bound Tally Masters to be rejected, got Status='{dupEntry.Status}'.");

            // Verify atomic pre-validation contract in AdvancedClosingEntryWindow.xaml.cs
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "AAH", "src")))
                dir = dir.Parent;
            Check(dir is not null, "Could not locate repository root for v4.0.0.788 contracts.");
            var closingCs = File.ReadAllText(Path.Combine(dir!.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "Views", "AdvancedClosingEntryWindow.xaml.cs"));
            Check(closingCs.Contains("save: false", StringComparison.Ordinal) &&
                  closingCs.Contains("brokenPartialIds", StringComparison.Ordinal),
                "AdvancedClosingEntryWindow must pre-validate all combined cash rows atomically (save: false) and clean up broken partial batches.");

            Console.WriteLine("PASS v4.0.0.788 Duplicate shadow disambiguation and atomic combined Year-End Cash save.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400789DashboardVerifiedCountsAndMonthlyWeeklyClosure()
    {
        // 1. Verify Monthly & Weekly periodic combined multi-ledger builder (running balance reset, zero-period skip, exact total closure)
        var fyFrom = new DateTime(2025, 4, 1);
        var fyTo = new DateTime(2026, 3, 31);
        var monthCutoffs = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPeriodCutoffs(fyFrom, fyTo, "Monthly");
        Check(monthCutoffs.Count == 12 && monthCutoffs[0].PeriodEnd == new DateTime(2025, 4, 30) && monthCutoffs[^1].PeriodEnd == fyTo,
            $"Expected 12 Monthly cutoffs Apr 2025..Mar 2026, got {monthCutoffs.Count}.");
        var weekCutoffs = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPeriodCutoffs(fyFrom, fyTo, "Weekly");
        Check(weekCutoffs.Count >= 52 && weekCutoffs.Count <= 54 && weekCutoffs[0].PeriodEnd.DayOfWeek == DayOfWeek.Sunday && weekCutoffs[^1].PeriodEnd == fyTo,
            $"Expected 52-54 Weekly cutoffs ending Sundays + 31-Mar, got {weekCutoffs.Count}.");

        // Ledger A: Opening 10,000 Dr + Apr-10 5,000 Dr + Jun-15 8,000 Dr (May is zero!)
        // Ledger B: Opening 0 + Apr-20 4,000 Cr + Jun-18 12,000 Cr (opposite side!)
        var series = new[]
        {
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.PeriodicLedgerSeries(
                "Debtor A", "Sundry Debtors", 10000m,
                [(new DateTime(2025, 4, 10), 5000m), (new DateTime(2025, 6, 15), 8000m)]),
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.PeriodicLedgerSeries(
                "Creditor B", "Sundry Creditors", 0m,
                [(new DateTime(2025, 4, 20), -4000m), (new DateTime(2025, 6, 18), -12000m)])
        };

        // Monthly Combined Cash:
        // - Apr 30: Debtor A (15,000 Dr -> Cr 15,000) & Creditor B (-4,000 Cr -> Dr 4,000) => Receipt, Net Cash 11,000 Dr
        // - May 31: 0 balance on both -> SKIPPED!
        // - Jun 30: ONLY incremental Jun balances: Debtor A (8,000 Dr -> Cr 8,000) & Creditor B (-12,000 Cr -> Dr 12,000) => Payment, Net Cash 4,000 Cr
        var monthlyPlans = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPeriodicPlans(
            1, "2025-26", fyFrom, fyTo, "Monthly", isJournalMode: false, balancingLedger: "Cash", series);
        Check(monthlyPlans.Count == 2, $"Expected exactly 2 non-zero Monthly vouchers (Apr + Jun), got {monthlyPlans.Count}.");
        Check(monthlyPlans[0].Cutoff.PeriodEnd == new DateTime(2025, 4, 30) &&
              monthlyPlans[0].Plan.EffectiveVoucherType == "Receipt" &&
              monthlyPlans[0].Plan.TotalCr == 15000m && monthlyPlans[0].Plan.TotalDr == 4000m &&
              monthlyPlans[0].Plan.BalancingAmount == 11000m && monthlyPlans[0].Plan.BalancingDrCr == "Dr",
            $"Unexpected Apr Monthly plan: {monthlyPlans[0].Plan.EffectiveVoucherType} Dr={monthlyPlans[0].Plan.TotalDr} Cr={monthlyPlans[0].Plan.TotalCr} Bal={monthlyPlans[0].Plan.BalancingAmount} {monthlyPlans[0].Plan.BalancingDrCr}.");
        Check(monthlyPlans[1].Cutoff.PeriodEnd == new DateTime(2025, 6, 30) &&
              monthlyPlans[1].Plan.EffectiveVoucherType == "Payment" &&
              monthlyPlans[1].Plan.TotalCr == 8000m && monthlyPlans[1].Plan.TotalDr == 12000m &&
              monthlyPlans[1].Plan.BalancingAmount == 4000m && monthlyPlans[1].Plan.BalancingDrCr == "Cr",
            $"Unexpected Jun Monthly plan (running balance must reset after Apr!): {monthlyPlans[1].Plan.EffectiveVoucherType} Dr={monthlyPlans[1].Plan.TotalDr} Cr={monthlyPlans[1].Plan.TotalCr} Bal={monthlyPlans[1].Plan.BalancingAmount} {monthlyPlans[1].Plan.BalancingDrCr}.");

        // Weekly Combined Journal:
        // Apr 6 (OB 10,000), Apr 13 (+5,000), Apr 20 (-4,000), Jun 15 (+8,000), Jun 22 (-12,000) => 5 distinct non-zero weeks!
        var weeklyPlans = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPeriodicPlans(
            1, "2025-26", fyFrom, fyTo, "Weekly", isJournalMode: true, balancingLedger: "Capital Account", series);
        Check(weeklyPlans.Count == 5, $"Expected 5 non-zero Weekly vouchers, got {weeklyPlans.Count}.");
        var sumDebtorAClosed = weeklyPlans.SelectMany(p => p.Plan.Legs).Where(l => l.LedgerName == "Debtor A").Sum(l => l.DrCr == "Cr" ? l.Amount : -l.Amount);
        var sumCreditorBClosed = weeklyPlans.SelectMany(p => p.Plan.Legs).Where(l => l.LedgerName == "Creditor B").Sum(l => l.DrCr == "Dr" ? l.Amount : -l.Amount);
        Check(sumDebtorAClosed == 23000m && sumCreditorBClosed == 16000m,
            $"Weekly reversals must sum to exact FY balances (23,000 & 16,000), got {sumDebtorAClosed} & {sumCreditorBClosed}.");

        // 2. Verify SqliteTallyRepository.GetDashboardVerifiedOrImportedSourceKeys union & deletion exclusion
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-dash789-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "DASH789",
                ClientName = "Dashboard Verified Count Test",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var tallyRepo = new SqliteTallyRepository();
            tallyRepo.Initialize();
            new SqliteBankingRepository().Initialize();
            var clientId = client.Id;
            const string fy = "2025-26";
            const string ck = "COMP-KEY-789";

            // Seed: 1 Fingerprint-only, 1 TallySourceBindings Verified (no fingerprint!), 1 BankTallyExportLinks split (no binding!), 1 DeletedInTally
            using (var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private }.ToString()))
            {
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = $"""
                    INSERT INTO TallyImportFingerprints(ClientId,FinancialYear,CompanyKey,EntityType,SourceKey,ContentHash,Status,ResponseSummary,FirstSeenUtc,LastSeenUtc,SeenCount)
                    VALUES
                      ({clientId},'2025-26','COMP-KEY-789','Sales Voucher','AAH|SALES|789|2025-26|SALES|20250410||INV-1','h1','Imported','ok','2026-12-30T00:00:00Z','2026-12-30T00:00:00Z',1),
                      ({clientId},'2025-26','COMP-KEY-789','Sales Voucher','AAH|SALES|789|2025-26|SALES|20250412||INV-DEL','h3','Imported','ok','2026-12-30T00:00:00Z','2026-12-30T00:00:00Z',1);
                    INSERT INTO TallySourceBindings(ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,TallyGuid,LastContentHash,State,LastResponse,UpdatedUtc)
                    VALUES
                      ({clientId},'2025-26','COMP-KEY-789','Sales Voucher','AAH|SALES|789|2025-26|PID:2','AAH|SALES|789|2025-26|SALES|20250411||INV-2','501','g-501','h2','Verified','matched','2026-12-30T00:00:00Z'),
                      ({clientId},'2025-26','COMP-KEY-789','Sales Voucher','AAH|SALES|789|2025-26|PID:3','AAH|SALES|789|2025-26|SALES|20250412||INV-DEL','502','g-502','h3','DeletedInTally','deleted','2026-12-30T00:00:00Z'),
                      ({clientId},'2025-26','COMP-KEY-789','Bank Voucher','AAH-BANK:789:2025-26:BTX-1','AAH-BANK:789:2025-26:BTX-1','601','g-601','hb1','Verified','matched','2026-12-30T00:00:00Z');
                    INSERT INTO BankTallyExportLinks(ClientId,FinancialYear,TransactionId,SourceKey,CompanyKey,TallyMasterId,VerifiedUtc,LastVoucherType,LastBankLedger,LastCounterpartLedger)
                    VALUES
                      ({clientId},'2025-26',9002,'AAH-BANK:789:2025-26:BTX-SPLIT','COMP-KEY-789','602','2026-12-30T00:00:00Z','Payment','HDFC','__TALLY_SPLIT__:A | B');
                    """;
                cmd.ExecuteNonQuery();
            }

            var salesKeys = tallyRepo.GetDashboardVerifiedOrImportedSourceKeys(clientId, fy, ck, "Sales Voucher");
            Check(salesKeys.Contains("AAH|SALES|789|2025-26|SALES|20250410||INV-1") &&
                  salesKeys.Contains("AAH|SALES|789|2025-26|SALES|20250411||INV-2") &&
                  !salesKeys.Contains("AAH|SALES|789|2025-26|SALES|20250412||INV-DEL"),
                $"Sales dashboard keys mismatch: count={salesKeys.Count} keys=[{string.Join(", ", salesKeys)}].");

            var bankKeys = tallyRepo.GetDashboardVerifiedOrImportedSourceKeys(clientId, fy, ck, "Bank Voucher");
            Check(bankKeys.Contains("AAH-BANK:789:2025-26:BTX-1") &&
                  bankKeys.Contains("AAH-BANK:789:2025-26:BTX-SPLIT"),
                $"Bank dashboard keys must include both Verified bindings and Tally-split BankTallyExportLinks; got [{string.Join(", ", bankKeys)}].");

            // 3. Verify DashboardViewModel & AdvancedClosingEntryWindow contracts
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "AAH", "src")))
                dir = dir.Parent;
            Check(dir is not null, "Could not locate repository root for v4.0.0.789 contracts.");
            var desktopDir = Path.Combine(dir!.FullName, "AAH", "src", "AccountingAutomationHub.Desktop");
            var dashVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "DashboardViewModel.cs"));
            var closingXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "AdvancedClosingEntryWindow.xaml"));
            Check(dashVm.Contains("GetDashboardVerifiedOrImportedSourceKeys", StringComparison.Ordinal) &&
                  dashVm.Contains("CombinedCashJobPrefix", StringComparison.Ordinal),
                "DashboardViewModel must use GetDashboardVerifiedOrImportedSourceKeys and group CombinedCashJobPrefix rows.");
            Check(closingXaml.Contains("<ComboBoxItem Content=\"Monthly\"/>", StringComparison.Ordinal) &&
                  closingXaml.Contains("<ComboBoxItem Content=\"Weekly\"/>", StringComparison.Ordinal),
                "AdvancedClosingEntryWindow MethodBox must expose Monthly and Weekly closure options.");

            Console.WriteLine("PASS v4.0.0.789 Dashboard verified counts (incl. grouped Cash) and Monthly/Weekly Combined & Separate Closure.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400790MonthlyFutureSafeAllocationAndCombinedCashFixes()
    {
        var fyFrom = new DateTime(2025, 4, 1);
        var fyTo = new DateTime(2026, 3, 31);

        // 1. Future-safe Monthly allocation:
        //  - Manjula Karatagi: May +1,85,120 Dr, Jun +9,250 Dr, Jul -3,00,000 Cr (Bank receipt) => net -1,05,630 Cr.
        //    Must NOT create fake May/Jun Cash receipts + Jul 3,00,000 refund; must ONLY close 1,05,630 Dr in Jul!
        //  - Settled Party: Apr +50,000 Dr, May -50,000 Cr => 0.00 FY closing. Must be SKIPPED completely!
        //  - Partial Bank Debtor: Apr +1,00,000 Dr, May +50,000 Dr, Jun -1,20,000 Cr, Jul +40,000 Dr => net +70,000 Dr.
        //    Must close Apr 30,000 Cr (never reversed), skip May/Jun, close Jul 40,000 Cr; sum = 70,000 exact!
        var series = new[]
        {
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.PeriodicLedgerSeries(
                "Manjula Karatagi", "Sundry Debtors", 0m,
                [
                    (new DateTime(2025, 5, 13), 69950m),
                    (new DateTime(2025, 5, 20), 115170m),
                    (new DateTime(2025, 6, 2), 9250m),
                    (new DateTime(2025, 7, 15), -300000m)
                ]),
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.PeriodicLedgerSeries(
                "Settled Zero Party", "Sundry Debtors", 0m,
                [
                    (new DateTime(2025, 4, 10), 50000m),
                    (new DateTime(2025, 5, 10), -50000m)
                ]),
            new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.PeriodicLedgerSeries(
                "Partial Bank Debtor", "Sundry Debtors", 0m,
                [
                    (new DateTime(2025, 4, 12), 100000m),
                    (new DateTime(2025, 5, 15), 50000m),
                    (new DateTime(2025, 6, 20), -120000m),
                    (new DateTime(2025, 7, 5), 40000m)
                ])
        };

        var monthlyPlans = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPeriodicPlans(
            23, "2025-26", fyFrom, fyTo, "Monthly", isJournalMode: false, balancingLedger: "Cash", series);

        // Expect ONLY 2 monthly vouchers: Apr 2025 (Partial Bank Debtor 30,000 Cr) and Jul 2025 (Manjula 1,05,630 Dr + Partial Bank Debtor 40,000 Cr).
        Check(monthlyPlans.Count == 2, $"Expected 2 future-safe Monthly vouchers (Apr & Jul), got {monthlyPlans.Count}.");
        Check(monthlyPlans[0].Cutoff.PeriodEnd == new DateTime(2025, 4, 30) &&
              monthlyPlans[1].Cutoff.PeriodEnd == new DateTime(2025, 7, 31),
            $"Expected cutoffs 2025-04-30 and 2025-07-31, got {monthlyPlans[0].Cutoff.PeriodEnd:yyyy-MM-dd} & {monthlyPlans[1].Cutoff.PeriodEnd:yyyy-MM-dd}.");

        var allLegs = monthlyPlans.SelectMany(p => p.Plan.Legs).ToArray();
        Check(!allLegs.Any(l => l.LedgerName == "Settled Zero Party"),
            "Already-zero FY closing ledger must never be included in Monthly/Weekly closure.");

        var manjulaLegs = allLegs.Where(l => l.LedgerName == "Manjula Karatagi").ToArray();
        Check(manjulaLegs.Length == 1 && manjulaLegs[0].DrCr == "Dr" && manjulaLegs[0].Amount == 105630m,
            $"Manjula Karatagi must have exactly 1 Dr leg of 1,05,630 in Jul (no fake May/Jun receipts or 3L refund), got {manjulaLegs.Length} leg(s).");

        var partialLegs = allLegs.Where(l => l.LedgerName == "Partial Bank Debtor").ToArray();
        Check(partialLegs.Length == 2 && partialLegs.All(l => l.DrCr == "Cr") && partialLegs.Sum(l => l.Amount) == 70000m,
            $"Partial Bank Debtor must have 2 Cr legs summing to 70,000 (30,000 Apr + 40,000 Jul), got {partialLegs.Length} legs totaling {partialLegs.Sum(l => l.Amount)}.");

        // 2. Verify CashEntryService preserves Combined Cash VoucherType across both Dr & Cr offset rows
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-v790-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "V790",
                ClientName = "Combined Cash Type Preservation Test",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var bankRepo = new SqliteBankingRepository();
            bankRepo.Initialize();
            masterRepo.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Cash", Parent = "Cash-in-Hand", Type = "Ledger", Source = "Live Tally", TallyMasterId = "10" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Debtor Big", Parent = "Sundry Debtors", Type = "Ledger", Source = "Live Tally", TallyMasterId = "11" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Creditor Small", Parent = "Sundry Creditors", Type = "Ledger", Source = "Live Tally", TallyMasterId = "12" }
            ], markUserEdited: false);

            var cashService = new CashEntryService(bankRepo, masterRepo);
            var settings = cashService.EnsureSettings(client.Id, client.FinancialYear);
            var plan = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
                client.Id, client.FinancialYear, new DateTime(2025, 6, 30), isJournalMode: false, "Cash",
                [
                    new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor Big", "Sundry Debtors", 50000m),
                    new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Creditor Small", "Sundry Creditors", -10000m)
                ]);
            Check(plan.EffectiveVoucherType == "Receipt", $"Expected net Receipt, got {plan.EffectiveVoucherType}.");
            var records = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildCashRecords(
                client.Id, client.FinancialYear, new DateTime(2025, 6, 30), plan, "Cash", "tester", "Jun 2025");
            foreach (var rec in records)
            {
                var saved = cashService.ValidateAndSave(rec, settings, save: true);
                Check(saved.Status == "Ready" && saved.VoucherType == "Receipt",
                    $"Combined Receipt row '{saved.EntryLedger}' must keep VoucherType='Receipt', got '{saved.VoucherType}' (Status='{saved.Status}').");
            }

            // 3. Verify DashboardViewModel newly-populated month auto-selection & BankingViewModel Tally delete propagation
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "AAH", "src")))
                dir = dir.Parent;
            Check(dir is not null, "Could not locate repository root for v4.0.0.790 contracts.");
            var desktopDir = Path.Combine(dir!.FullName, "AAH", "src", "AccountingAutomationHub.Desktop");
            var dashVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "DashboardViewModel.cs"));
            var bankVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "BankingViewModel.cs"));
            Check(dashVm.Contains("ShouldSelectExportMonth", StringComparison.Ordinal) &&
                  dashVm.Contains("previousPopulatedCashKeys", StringComparison.Ordinal),
                "DashboardViewModel must auto-select newly populated export months (e.g. April).");
            Check(bankVm.Contains("CombinedCashJobPrefix", StringComparison.Ordinal) &&
                  bankVm.Contains("Delete the entire combined voucher", StringComparison.Ordinal),
                "BankingViewModel must propagate ACLOSE-MULTI-CASH deletes to Tally and delete full combined batches.");

            Console.WriteLine("PASS v4.0.0.790 Future-safe Monthly/Weekly allocation, newly populated export month selection, and Combined Cash delete/type fixes.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400791RecurringBulkEditAndClosureNarrationToggle()
    {
        // 1. Closure Entry Auto Narration toggle (blank, custom, and auto) for Combined Journal & Cash
        var planJrn = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", new DateTime(2026, 3, 31), isJournalMode: true, "Capital Account",
            [new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor A", "Sundry Debtors", 25000m)]);
        var jrnBlank = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildJournalVoucher(
            1, "2025-26", new DateTime(2026, 3, 31), planJrn, "Capital Account", "tester", "Year End", "YE",
            autoNarration: false, customNarration: "");
        var jrnCustom = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildJournalVoucher(
            1, "2025-26", new DateTime(2026, 3, 31), planJrn, "Capital Account", "tester", "Year End", "YE",
            autoNarration: false, customNarration: "  Custom Closure Note  ");
        var jrnAuto = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildJournalVoucher(
            1, "2025-26", new DateTime(2026, 3, 31), planJrn, "Capital Account", "tester", "Year End", "YE",
            autoNarration: true);
        Check(jrnBlank.Narration == string.Empty, $"Expected blank Journal narration when AutoNarration=false, got '{jrnBlank.Narration}'.");
        Check(jrnCustom.Narration == "Custom Closure Note", $"Expected custom Journal narration, got '{jrnCustom.Narration}'.");
        Check(jrnAuto.Narration.Contains("combined closing adjustment", StringComparison.OrdinalIgnoreCase),
            $"Expected automatic Journal narration, got '{jrnAuto.Narration}'.");

        var planCash = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildPlan(
            1, "2025-26", new DateTime(2026, 3, 31), isJournalMode: false, "Cash",
            [new AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.CombinedClosureCandidate("Debtor A", "Sundry Debtors", 25000m)]);
        var cashBlank = AccountingAutomationHub.Infrastructure.Accounting.AdvancedClosingCombinedBuilder.BuildCashRecords(
            1, "2025-26", new DateTime(2026, 3, 31), planCash, "Cash", "tester", "Year End",
            autoNarration: false, customNarration: "");
        Check(cashBlank.All(r => r.Narration == string.Empty), "Combined Cash closure rows must have blank narration when AutoNarration=false.");

        // 2. RecurringDirectService BulkEditRun & DeleteRunEntries for BOTH Cash and Journal
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-fa-v791-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "V791",
                ClientName = "Recurring Bulk Edit Test",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var banking = new SqliteBankingRepository();
            var masters = new SqliteMasterRepository();
            var journals = new SqliteJournalRepository();
            var governance = new SqliteGovernanceRepository();
            var recService = new AccountingAutomationHub.Infrastructure.Governance.RecurringDirectService(banking, masters, journals, governance);

            masters.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Cash", Parent = "Cash-in-Hand", Type = "Ledger", Source = "Live Tally", TallyMasterId = "10" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Rent Expense", Parent = "Indirect Expenses", Type = "Ledger", Source = "Live Tally", TallyMasterId = "11" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Office Rent", Parent = "Indirect Expenses", Type = "Ledger", Source = "Live Tally", TallyMasterId = "12" },
                new MasterRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Outstanding Rent", Parent = "Current Liabilities", Type = "Ledger", Source = "Live Tally", TallyMasterId = "13" }
            ], markUserEdited: false);

            var allMasters = masters.Get(client.Id, client.FinancialYear, false, string.Empty);
            long MasterId(string name) => allMasters.Single(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).PersistentId;

            // Create 3-month Cash Recurring run
            var cashPlanId = "PLAN791CASH";
            var cashDates = new[] { new DateTime(2025, 4, 5), new DateTime(2025, 5, 5), new DateTime(2025, 6, 5) };
            var cashPlan = new AccountingAutomationHub.Application.Governance.RecurringDirectPlan(
                cashPlanId, client.Id, client.FinancialYear, "Cash", "Fixed Amount", 5000m, cashDates,
                [new AccountingAutomationHub.Application.Governance.RecurringDirectLine("Rent Expense", "Indirect Expenses", "Dr", 5000m, "Cash", false, MasterId("Rent Expense"), MasterId("Cash"))],
                "Old Rent Narration", [5000m, 5000m, 5000m]);
            var cashCreated = recService.Create(cashPlan);
            Check(cashCreated.Created == 3, $"Expected 3 recurring Cash entries, got {cashCreated.Created}.");

            var cashRuns = recService.GetCompletedRuns(client.Id, client.FinancialYear, "Cash");
            Check(cashRuns.Count == 1 && cashRuns[0].PlanId == cashPlanId && cashRuns[0].EntryCount == 3 && cashRuns[0].TotalAmount == 15000m,
                $"GetCompletedRuns Cash mismatch: count={cashRuns.Count}");

            var beforeRows = banking.GetCashEntries(client.Id, client.FinancialYear).OrderBy(r => r.EntryDate).ToArray();
            var beforeIds = beforeRows.Select(r => (r.Id, r.EntryId, r.SourceJobId)).ToArray();

            var editCashRes = recService.BulkEditRun(client.Id, client.FinancialYear, "Cash",
                new AccountingAutomationHub.Infrastructure.Governance.RecurringDirectBatchEditRequest(
                    PlanId: cashPlanId,
                    UpdateNarration: true, NewNarration: "",
                    UpdateLedger: true, SourceLedgerName: "Rent Expense", NewLedgerMasterId: MasterId("Office Rent"), NewLedgerName: "Office Rent",
                    UpdateAmount: true, NewLumpSumTotal: 18000m,
                    ShiftDays: 2));
            Check(editCashRes.UpdatedCount == 3 && editCashRes.TotalAmount == 18000m,
                $"BulkEditRun Cash result mismatch: updated={editCashRes.UpdatedCount} total={editCashRes.TotalAmount}");

            var afterRows = banking.GetCashEntries(client.Id, client.FinancialYear).OrderBy(r => r.EntryDate).ToArray();
            Check(afterRows.Length == 3 &&
                  afterRows.Select(r => (r.Id, r.EntryId, r.SourceJobId)).SequenceEqual(beforeIds) &&
                  afterRows.All(r => r.EntryLedger == "Office Rent" && r.Narration == string.Empty && r.Status == "Ready") &&
                  afterRows[0].EntryDate == new DateTime(2025, 4, 7) &&
                  afterRows.Sum(r => r.Amount) == 18000m,
                "BulkEditRun Cash must preserve IDs/SourceJobIds, clear narration, switch ledger, shift dates +2d, and total 18,000 exact.");

            // Create 2-month Journal Recurring run & bulk edit
            var jrnPlanId = "PLAN791JRN";
            var jrnDates = new[] { new DateTime(2025, 7, 10), new DateTime(2025, 8, 10) };
            var jrnPlan = new AccountingAutomationHub.Application.Governance.RecurringDirectPlan(
                jrnPlanId, client.Id, client.FinancialYear, "Journal", "Fixed Amount", 10000m, jrnDates,
                [
                    new AccountingAutomationHub.Application.Governance.RecurringDirectLine("Rent Expense", "Indirect Expenses", "Dr", 10000m, "", false, MasterId("Rent Expense"), 0),
                    new AccountingAutomationHub.Application.Governance.RecurringDirectLine("Outstanding Rent", "Current Liabilities", "Cr", 10000m, "", true, MasterId("Outstanding Rent"), 0)
                ],
                "Old Jrn", [10000m, 10000m]);
            var jrnCreated = recService.Create(jrnPlan);
            Check(jrnCreated.Created == 2, $"Expected 2 recurring Journal vouchers, got {jrnCreated.Created}.");
            var beforeJrnIds = journals.GetVouchers(client.Id, client.FinancialYear).OrderBy(v => v.VoucherDate).Select(v => v.PersistentId).ToArray();

            var editJrnRes = recService.BulkEditRun(client.Id, client.FinancialYear, "Journal",
                new AccountingAutomationHub.Infrastructure.Governance.RecurringDirectBatchEditRequest(
                    PlanId: jrnPlanId,
                    UpdateNarration: true, NewNarration: "Revised Rent",
                    UpdateLedger: true, SourceLedgerName: "Rent Expense", NewLedgerMasterId: MasterId("Office Rent"), NewLedgerName: "Office Rent",
                    UpdateAmount: true, NewFixedAmountPerEntry: 12500m));
            Check(editJrnRes.UpdatedCount == 2 && editJrnRes.TotalAmount == 25000m,
                $"BulkEditRun Journal mismatch: updated={editJrnRes.UpdatedCount} total={editJrnRes.TotalAmount}");

            var afterJrns = journals.GetVouchers(client.Id, client.FinancialYear).OrderBy(v => v.VoucherDate).ToArray();
            Check(afterJrns.Select(v => v.PersistentId).SequenceEqual(beforeJrnIds) &&
                  afterJrns.All(v => v.Narration == "Revised Rent" &&
                                     v.Lines.Any(l => l.LedgerName == "Office Rent" && l.DrCr == "Dr" && l.Amount == 12500m) &&
                                     v.Lines.Any(l => l.LedgerName == "Outstanding Rent" && l.DrCr == "Cr" && l.Amount == 12500m)),
                "BulkEditRun Journal must preserve PersistentIds and update ledger, amount, and narration cleanly.");

            var delCash = recService.DeleteRunEntries(client.Id, client.FinancialYear, "Cash", cashPlanId);
            var delJrn = recService.DeleteRunEntries(client.Id, client.FinancialYear, "Journal", jrnPlanId);
            Check(delCash.DeletedCount == 3 && delCash.DeletedCashEntries.Count == 3 &&
                  delJrn.DeletedCount == 2 && delJrn.DeletedJournalVouchers.Count == 2 &&
                  banking.GetCashEntries(client.Id, client.FinancialYear).Count == 0 &&
                  journals.GetVouchers(client.Id, client.FinancialYear).Count == 0,
                "DeleteRunEntries must delete all entries of the recurring run and return deleted records for Tally sync.");

            // 3. UI contracts
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "AAH", "src")))
                dir = dir.Parent;
            Check(dir is not null, "Could not locate repository root for v4.0.0.791 contracts.");
            var desktopDir = Path.Combine(dir!.FullName, "AAH", "src", "AccountingAutomationHub.Desktop");
            var closingXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "AdvancedClosingEntryWindow.xaml"));
            var recXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "RecurringDirectWindow.xaml"));
            var cashXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "CashEntryView.xaml"));
            var jrnXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "JournalView.xaml"));
            var tallyHttp = File.ReadAllText(Path.Combine(dir!.FullName, "AAH", "src", "AccountingAutomationHub.Infrastructure", "Tally", "TallyHttpService.cs"));
            Check(closingXaml.Contains("AutoNarrationBox", StringComparison.Ordinal) &&
                  closingXaml.Contains("CustomNarrationBox", StringComparison.Ordinal),
                "AdvancedClosingEntryWindow must expose AutoNarrationBox and CustomNarrationBox.");
            Check(recXaml.Contains("ManageRunsTab", StringComparison.Ordinal) &&
                  recXaml.Contains("ApplyBatchEdit_Click", StringComparison.Ordinal) &&
                  cashXaml.Contains("EditRecurringCashBatch_Click", StringComparison.Ordinal) &&
                  cashXaml.Contains("BulkEditCashEntries_Click", StringComparison.Ordinal) &&
                  jrnXaml.Contains("EditRecurringJournalBatch_Click", StringComparison.Ordinal),
                "Recurring/Cash/Journal views must expose batch edit controls.");
            Check(!tallyHttp.Contains("AAH Product Family Probe", StringComparison.Ordinal) &&
                  tallyHttp.Contains("AAH Product Info Collection", StringComparison.Ordinal),
                "TallyHttpService must NOT send custom DATA REPORT 'AAH Product Family Probe' (which overwrites TallyPrime PDF/print headers); must use pure Collection probe.");

            Console.WriteLine("PASS v4.0.0.791 Recurring Bulk Edit All (Cash & Journal), Cash Bulk Edit Selected, Closure Auto-Narration toggle, and TallyPrime PDF title fix.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
