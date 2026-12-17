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
        Console.WriteLine("PASS all v4.0.0.739 Accounting module infrastructure regression tests.");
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
}
