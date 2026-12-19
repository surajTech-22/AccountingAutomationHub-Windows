using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class TallyExclusiveAahVoucherDeleteTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("AAH-exclusive Tally delete regression: " + message);
    }

    public static void Run()
    {
        TestExplicitCreatedByAahDeletesAndXmlLifecycle();
        Console.WriteLine("PASS: Explicit CreatedByAah deletes queue safely, build valid MASTERID XML, and mark DeletedFromAah.");
        TestLegacyCl019OrphanVsMixedBatchFailClosed();
        Console.WriteLine("PASS: Legacy Created=N;Altered=0 orphan cleanup works while mixed Created/Altered batches fail closed.");
        TestTallyExtractedAdoptedAndBankLinkProtection();
        Console.WriteLine("PASS: Tally-extracted, Fix80 adopted, TallyBankStatementLinks, Consolidated, GST Journal, and unbound vouchers stay protected.");
        TestReimportedPurchaseSalesAndRecurringCashAndClearModuleCircuitBreaker();
        Console.WriteLine("PASS: Re-imported Purchase/Sales, R23-CASH SourceJobId recurring groups, and Clear-Module 0-row circuit breaker stay protected.");
    }

    private static (string ConnectionString, string DbPath) CreateTestDb()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "AAH-ExclusiveDelete-" + Guid.NewGuid().ToString("N") + ".db");
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();

        using (var db = new SqliteConnection(cs))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText =
                """
                CREATE TABLE Clients(Id INTEGER PRIMARY KEY);
                INSERT INTO Clients(Id) VALUES (23);
                CREATE TABLE PurchaseRecords(
                    Id INTEGER PRIMARY KEY,
                    ClientId INTEGER NOT NULL,
                    FinancialYear TEXT NOT NULL,
                    SupplierGstin TEXT NOT NULL DEFAULT '',
                    DocumentNumber TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE SalesRecords(
                    Id INTEGER PRIMARY KEY,
                    ClientId INTEGER NOT NULL,
                    FinancialYear TEXT NOT NULL,
                    CustomerGstin TEXT NOT NULL DEFAULT '',
                    DocumentNumber TEXT NOT NULL DEFAULT '',
                    SourceOrigin TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE BankTransactions(
                    Id INTEGER PRIMARY KEY,
                    ClientId INTEGER NOT NULL,
                    FinancialYear TEXT NOT NULL,
                    TransactionId TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE CashEntries(
                    Id INTEGER PRIMARY KEY,
                    ClientId INTEGER NOT NULL,
                    FinancialYear TEXT NOT NULL,
                    EntryId TEXT NOT NULL DEFAULT '',
                    SourceJobId TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE JournalVouchers(
                    Id INTEGER PRIMARY KEY,
                    ClientId INTEGER NOT NULL,
                    FinancialYear TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }

        var repo = new SqliteTallyRepository(cs);
        repo.Initialize();
        return (cs, path);
    }

    private static void CleanupDb(string path)
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void Exec(string cs, string sql)
    {
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void InsertLiveIndex(
        SqliteTallyRepository repo,
        string companyKey,
        string fy,
        string masterId,
        DateTime date,
        string vchType,
        string reference,
        string party,
        decimal amount)
    {
        repo.UpsertVoucherIndexRecords(companyKey, fy, new[]
        {
            new TallyVoucherIndexRecord
            {
                CompanyKey = companyKey,
                FinancialYear = fy,
                MasterId = masterId,
                AlterId = "100",
                Guid = "guid-" + masterId,
                VoucherDate = date,
                VoucherType = vchType,
                VoucherNumber = masterId,
                Reference = reference,
                PartyLedger = party,
                Amount = amount,
                Narration = "Test " + reference
            }
        });
    }

    private static void TestExplicitCreatedByAahDeletesAndXmlLifecycle()
    {
        var (cs, path) = CreateTestDb();
        try
        {
            var repo = new SqliteTallyRepository(cs);
            const long cid = 23;
            const string fy = "2025-26";
            const string ck = "COMP-AAH-1";

            // Seed one active Purchase row and delete targets across Purchase, Bank, Cash, Manual Journal
            Exec(cs,
                """
                INSERT INTO PurchaseRecords VALUES (9999, 23, '2025-26', '29ABCDE1234F1Z5', 'ACTIVE-P');
                """);

            InsertLiveIndex(repo, ck, fy, "1001", new DateTime(2025, 6, 30), "Purchase", "PUR-DEL-1", "HDFC Bank Limited", 17.70m);
            InsertLiveIndex(repo, ck, fy, "1002", new DateTime(2025, 7, 5), "Payment", "BANK-DEL-1", "Vendor A", 500m);
            InsertLiveIndex(repo, ck, fy, "1003", new DateTime(2025, 7, 6), "Payment", "CASH-DEL-1", "Expense A", 120m);
            InsertLiveIndex(repo, ck, fy, "1004", new DateTime(2025, 7, 7), "Journal", "MJ-1", "Adj Ledger", 250m);
            InsertLiveIndex(repo, ck, fy, "1005", new DateTime(2025, 7, 8), "Purchase", "ACTIVE-P", "Active Vendor", 999m);

            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:101", "AAH|PURCHASE|23|2025-26|PURCHASE|20250630|29AAAAA0000A1Z5|PUR-DEL-1",
                "1001", "guid-1001", "h1", "v1", 10, "Alter preserved", createdByAah: true);
            // Subsequent ALTER verify without createdByAah flag must preserve CreatedByAah = 1!
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:101", "AAH|PURCHASE|23|2025-26|PURCHASE|20250630|29AAAAA0000A1Z5|PUR-DEL-1",
                "1001", "guid-1001", "h1b", "v1b", 11, "Bound MASTERID already equals desired version.");

            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Bank Voucher",
                "AAH-BANK:23:2025-26:BTX-DEL-1", "AAH-BANK:23:2025-26:BTX-DEL-1",
                "1002", "guid-1002", "h2", "v2", 12, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Cash Voucher",
                "AAH|CASH|23|2025-26|CE-DEL-1", "AAH|CASH|23|2025-26|CE-DEL-1|20250706",
                "1003", "guid-1003", "h3", "v3", 13, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Manual Journal",
                "AAH|JOURNAL|23|2025-26|PID:701", "AAH|JOURNAL|23|2025-26|MJ-1|20250707",
                "1004", "guid-1004", "h4", "v4", 14, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:9999", "AAH|PURCHASE|23|2025-26|PURCHASE|20250708|29ABCDE1234F1Z5|ACTIVE-P",
                "1005", "guid-1005", "h5", "v5", 15, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);

            Check(repo.IsMasterIdExclusivelyCreatedByAah(cid, fy, ck, "1001"), "1001 should preserve CreatedByAah=1 across re-verification.");
            Check(repo.QueueExclusiveAahVoucherDeletesForAnchors(cid, fy, "Purchase Voucher",
                new[] { "AAH|PURCHASE|23|2025-26|PID:101", "AAH|PURCHASE|23|2025-26|PID:9999" }, "Purchase delete") == 1,
                "Only deleted Purchase 1001 should queue; active 1005 must be skipped.");
            Check(repo.QueueExclusiveAahVoucherDeletesForAnchors(cid, fy, "Bank Voucher",
                new[] { "AAH-BANK:23:2025-26:BTX-DEL-1" }, "Bank statement delete") == 1,
                "Deleted Bank 1002 should queue.");
            Check(repo.QueueExclusiveAahVoucherDeletesForAnchors(cid, fy, "Cash Voucher",
                new[] { "AAH|CASH|23|2025-26|CE-DEL-1" }, "Cash delete") == 1,
                "Deleted Cash 1003 should queue.");
            Check(repo.QueueExclusiveAahVoucherDeletesForAnchors(cid, fy, "Manual Journal",
                new[] { "AAH|JOURNAL|23|2025-26|PID:701" }, "Journal delete") == 1,
                "Deleted Manual Journal 1004 should queue.");

            Check(repo.HasPendingTallyVoucherDeletes(cid, fy, ck), "Pending deletes flag should be true.");
            var pending = repo.GetPendingTallyVoucherDeletes(cid, fy, ck);
            Check(pending.Count == 4, $"Expected 4 pending deletes, got {pending.Count}.");

            var xmlItems = pending
                .Select(p => new TallyVoucherDeleteItem(DateTime.Parse(p.VoucherDate), p.VoucherType, p.TallyMasterId))
                .ToArray();
            var deleteXml = TallyVoucherDeleteXmlBuilder.Build("Mitansh Test Co", xmlItems);
            TallyVoucherDeleteXmlValidator.Validate(deleteXml, "Mitansh Test Co", xmlItems);

            var deletedMids = new[] { "1001", "1002", "1003", "1004" };
            repo.DeleteVoucherIndexByMasterIds(ck, fy, deletedMids);
            repo.MarkPendingTallyVoucherDeletesCompleted(cid, fy, ck, deletedMids, "Deleted in test Tally");

            Check(!repo.HasPendingTallyVoucherDeletes(cid, fy, ck), "Pending queue should be empty after completion.");
            var remainingBound = repo.GetAllBoundVoucherMasterIds(cid, fy, ck);
            Check(!remainingBound.Contains("1001") && remainingBound.Contains("1005"),
                "DeletedFromAah MasterId should be excluded from active bound IDs while 1005 remains.");

            var recon = repo.ReconcileMissingVoucherBindingAuthority(cid, fy, ck, new[] { "1005" });
            Check(recon.Missing == 0 && recon.MissingCandidates == 0 && recon.Conflicts == 0,
                $"DeletedFromAah bindings must not trigger missing/conflict errors (got Missing={recon.Missing}).");
        }
        finally
        {
            CleanupDb(path);
        }
    }

    private static void TestLegacyCl019OrphanVsMixedBatchFailClosed()
    {
        var (cs, path) = CreateTestDb();
        try
        {
            var repo = new SqliteTallyRepository(cs);
            const long cid = 23;
            const string fy = "2025-26";
            const string ck = "COMP-CL019";

            Exec(cs,
                "INSERT INTO PurchaseRecords VALUES (10779, 23, '2025-26', '24AABCV3609C1ZT', '2666052033');");

            InsertLiveIndex(repo, ck, fy, "2272", new DateTime(2026, 2, 25), "Purchase", "EPR2606125264274", "HDFC Bank Limited", 5.90m);
            InsertLiveIndex(repo, ck, fy, "2297", new DateTime(2026, 3, 18), "Purchase", "2666052033", "Active Vendor", 500m);
            InsertLiveIndex(repo, ck, fy, "2298", new DateTime(2026, 3, 19), "Purchase", "MIXED-ORPHAN", "Mixed Vendor", 300m);

            // Legacy pre-v4.0.0.742: CreatedByAah = 0, but Created=36; Altered=0; ... LiveVerified=Yes
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:10763", "AAH|PURCHASE|23|2025-26|PURCHASE|20260225|29AAACH2702H1ZW|EPR2606125264274",
                "2272", "guid-2272", "h1", "v1", 200,
                "Created=36; Altered=0; Ignored=0; Errors=0; LineError=; AdaptiveBatches=1; LiveVerified=Yes; Previous->Desired version committed.");

            // Active row PID:10779
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:10779", "AAH|PURCHASE|23|2025-26|PURCHASE|20260318|24AABCV3609C1ZT|2666052033",
                "2297", "guid-2297", "h2", "v2", 201,
                "Created=36; Altered=0; Ignored=0; Errors=0; LineError=; AdaptiveBatches=1; LiveVerified=Yes");

            // Legacy MIXED Create+Alter batch (Altered=3) WITHOUT CreatedByAah=1 or History CREATE Verified -> FAIL-CLOSED!
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:10780", "AAH|PURCHASE|23|2025-26|PURCHASE|20260319|24AABCV3609C1ZT|MIXED-ORPHAN",
                "2298", "guid-2298", "h3", "v3", 202,
                "Created=5; Altered=3; Ignored=0; Errors=0; LineError=; AdaptiveBatches=1; LiveVerified=Yes");

            var queued = repo.EnqueueOrphanedExclusiveAahVoucherDeletes(cid, fy, ck);
            Check(queued == 1, $"Expected exactly 1 legacy CL019 orphan queued (got {queued}).");
            var pending = repo.GetPendingTallyVoucherDeletes(cid, fy, ck);
            Check(pending.Count == 1 && pending[0].TallyMasterId == "2272",
                "Only MID 2272 should be queued; active 2297 and ambiguous mixed batch 2298 must not be queued.");
        }
        finally
        {
            CleanupDb(path);
        }
    }

    private static void TestTallyExtractedAdoptedAndBankLinkProtection()
    {
        var (cs, path) = CreateTestDb();
        try
        {
            var repo = new SqliteTallyRepository(cs);
            const long cid = 23;
            const string fy = "2025-26";
            const string ck = "COMP-PROTECT";

            Exec(cs,
                """
                INSERT INTO PurchaseRecords VALUES (1, 23, '2025-26', '29AAAAA0000A1Z5', 'KEEP');
                INSERT INTO BankTransactions VALUES (1, 23, '2025-26', 'BTX-KEEP');
                """);

            InsertLiveIndex(repo, ck, fy, "3001", new DateTime(2025, 8, 1), "Purchase", "DUP-ADOPT", "V1", 100m);
            InsertLiveIndex(repo, ck, fy, "3002", new DateTime(2025, 8, 2), "Payment", "FIX80", "V2", 200m);
            InsertLiveIndex(repo, ck, fy, "3003", new DateTime(2025, 8, 3), "Payment", "BANKLINK", "V3", 300m);
            InsertLiveIndex(repo, ck, fy, "3004", new DateTime(2025, 8, 4), "Journal", "UNBOUND-VRL", "VRL", 400m);
            InsertLiveIndex(repo, ck, fy, "3005", new DateTime(2025, 8, 5), "Journal", "GSTJ-MAY", "GST", 500m);

            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:201", "AAH|PURCHASE|23|2025-26|PURCHASE|20250801|29AAAAA0000A1Z5|DUP-ADOPT",
                "3001", "guid-3001", "h1", "v1", 1,
                "Fresh strict duplicate check bound exact live Tally voucher and complete verified version with Tally Voucher Number preserved.");

            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Bank Voucher",
                "AAH-BANK:23:2025-26:BTX-3002", "AAH-BANK:23:2025-26:BTX-3002",
                "3002", "guid-3002", "h2", "v2", 2,
                "Fix80 adopted verified external Tally Bank treatment on the same Voucher MASTERID; no write sent.");

            // Even if CreatedByAah somehow got marked on a Bank Voucher in TallyBankStatementLinks, hard deny!
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Bank Voucher",
                "AAH-BANK:23:2025-26:BTX-3003", "AAH-BANK:23:2025-26:BTX-3003",
                "3003", "guid-3003", "h3", "v3", 3,
                "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);
            Exec(cs,
                """
                INSERT INTO TallyBankStatementLinks
                (ClientId,FinancialYear,CompanyKey,TransferMatchId,SourceTransactionId,TargetTransactionId,TallyMasterId,CreatedUtc,UpdatedUtc)
                VALUES (23,'2025-26','COMP-PROTECT','TM-1',10,11,'3003','now','now');
                """);

            repo.ConfirmSourceBindingVersion(cid, fy, ck, "GST Journal",
                "AAH|GSTJ|23|2025-26|202505", "AAH|GSTJ|23|2025-26|202505",
                "3005", "guid-3005", "h5", "v5", 5,
                "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);

            Check(!repo.IsMasterIdExclusivelyCreatedByAah(cid, fy, ck, "3001"), "Strict duplicate bound Tally voucher must return false.");
            Check(!repo.IsMasterIdExclusivelyCreatedByAah(cid, fy, ck, "3002"), "Fix80 adopted Tally voucher must return false.");
            Check(!repo.IsMasterIdExclusivelyCreatedByAah(cid, fy, ck, "3003"), "Voucher in TallyBankStatementLinks must return false.");
            Check(!repo.IsMasterIdExclusivelyCreatedByAah(cid, fy, ck, "3004"), "Unbound Tally voucher must return false.");
            Check(!repo.IsMasterIdExclusivelyCreatedByAah(cid, fy, ck, "3005"), "GST Journal must be excluded from auto-delete.");

            Check(repo.EnqueueOrphanedExclusiveAahVoucherDeletes(cid, fy, ck) == 0,
                "Zero protected/extracted Tally vouchers may be queued.");
            Check(repo.QueueExclusiveAahVoucherDeletesForAnchors(cid, fy, "Purchase Voucher",
                new[] { "AAH|PURCHASE|23|2025-26|PID:201" }, "Test") == 0,
                "Explicit delete on Tally-extracted Purchase binding must NOT queue in Tally.");
        }
        finally
        {
            CleanupDb(path);
        }
    }

    private static void TestReimportedPurchaseSalesAndRecurringCashAndClearModuleCircuitBreaker()
    {
        var (cs, path) = CreateTestDb();
        try
        {
            var repo = new SqliteTallyRepository(cs);
            const long cid = 23;
            const string fy = "2025-26";
            const string ck = "COMP-SAFETY";

            Exec(cs,
                """
                INSERT INTO PurchaseRecords VALUES (10508, 23, '2025-26', '29AAACH2702H1ZW', 'REIMP-1');
                INSERT INTO PurchaseRecords VALUES (10509, 23, '2025-26', '29AAACH2702H1ZW', 'REIMP-2');
                INSERT INTO SalesRecords VALUES (40501, 23, '2025-26', '29BBBBB1111B1Z1', 'SLS-REIMP-1', 'Manual');
                INSERT INTO CashEntries VALUES (2604, 23, '2025-26', 'R23-row-1', 'R23-CASH:3f3d11ad:20250402:BE37');
                """);

            InsertLiveIndex(repo, ck, fy, "4001", new DateTime(2025, 6, 30), "Purchase", "REIMP-1", "HDFC Bank", 17.70m);
            InsertLiveIndex(repo, ck, fy, "4002", new DateTime(2025, 7, 1), "Purchase", "REIMP-2", "HDFC Bank", 35.40m);
            InsertLiveIndex(repo, ck, fy, "4003", new DateTime(2025, 7, 2), "Sales", "SLS-REIMP-1", "Cust A", 1180m);
            InsertLiveIndex(repo, ck, fy, "4004", new DateTime(2025, 4, 2), "Payment", "R23-CASH:3f3d11ad:20250402:BE37", "Exp", 900m);

            // Case 1: Old PID:9575 deleted, new PID:10508 shares MasterId 4001
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:9575", "AAH|PURCHASE|23|2025-26|PURCHASE|20250630|29AAACH2702H1ZW|REIMP-1",
                "4001", "guid-4001", "h1", "v1", 1, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:10508", "AAH|PURCHASE|23|2025-26|PURCHASE|20250630|29AAACH2702H1ZW|REIMP-1",
                "4001", "guid-4001", "h1", "v1", 1, "Bound MASTERID already equals desired version.");

            // Case 2: Old PID:9576 deleted and reimported as PID:10509 with same GSTIN+DocNo (not yet rebound)
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:9576", "AAH|PURCHASE|23|2025-26|PURCHASE|20250701|29AAACH2702H1ZW|REIMP-2",
                "4002", "guid-4002", "h2", "v2", 2, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);

            // Case 3: Sales reimported as PID:40501 while old PID:40100 points to 4003
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Sales Voucher",
                "AAH|SALES|23|2025-26|PID:40100", "AAH|SALES|23|2025-26|SALES|20250702|29BBBBB1111B1Z1|SLS-REIMP-1",
                "4003", "guid-4003", "h3", "v3", 3, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);

            // Case 4: Recurring Cash R23-CASH grouped by SourceJobId
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Cash Voucher",
                "AAH|CASH|23|2025-26|R23-CASH:3f3d11ad:20250402:BE37",
                "AAH|CASH|23|2025-26|R23-CASH:3f3d11ad:20250402:BE37|20250402",
                "4004", "guid-4004", "h4", "v4", 4, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);

            Check(repo.IsMasterIdOwnedByAnyActiveAahRecord(cid, fy, ck, "4001"), "4001 active via PID 10508.");
            Check(repo.IsMasterIdOwnedByAnyActiveAahRecord(cid, fy, ck, "4002"), "4002 active via reimported Purchase GSTIN+DocNo.");
            Check(repo.IsMasterIdOwnedByAnyActiveAahRecord(cid, fy, ck, "4003"), "4003 active via reimported Sales GSTIN+DocNo.");
            Check(repo.IsMasterIdOwnedByAnyActiveAahRecord(cid, fy, ck, "4004"), "4004 active via CashEntries.SourceJobId.");
            Check(repo.EnqueueOrphanedExclusiveAahVoucherDeletes(cid, fy, ck) == 0,
                "Re-imported records and R23-CASH groups must never be queued as orphans.");

            // Case 5: Clear Module circuit breaker -> wipe PurchaseRecords to 0 rows, add true orphan Purchase 4005 -> must enqueue 0!
            Exec(cs, "DELETE FROM PurchaseRecords WHERE ClientId = 23;");
            InsertLiveIndex(repo, ck, fy, "4005", new DateTime(2025, 7, 3), "Purchase", "CLR-TEST", "Clear Vendor", 100m);
            repo.ConfirmSourceBindingVersion(cid, fy, ck, "Purchase Voucher",
                "AAH|PURCHASE|23|2025-26|PID:9577", "AAH|PURCHASE|23|2025-26|PURCHASE|20250703|29AAACH2702H1ZW|CLR-TEST",
                "4005", "guid-4005", "h5", "v5", 5, "Created=1; Altered=0; LiveVerified=Yes", createdByAah: true);
            Check(repo.EnqueueOrphanedExclusiveAahVoucherDeletes(cid, fy, ck) == 0,
                "Clear-Module circuit breaker must skip automatic orphan queuing when PurchaseRecords has 0 rows.");
        }
        finally
        {
            CleanupDb(path);
        }
    }
}
