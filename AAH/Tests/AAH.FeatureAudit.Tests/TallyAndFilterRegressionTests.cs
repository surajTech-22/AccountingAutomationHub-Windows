using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Gst;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class TallyAndFilterRegressionTests
{
    public static void Run()
    {
        TestFlexibleFilterCommaAndNumbers();
        TestAuthorityPulseParsing();
        TestVoucherAlterIdentityStripping();
        TestDuplicateCleanupPlanner();
        TestBankLedgerMappingKeySwap();
        TestMasterMergeUpdatesSalesOverrides();
        TestSnapshotMasterIdObjectCountValidation();
        TestRoundOffDuplicateTolerance();
        TestCancelledMergeCleanupAliases();
        TestAuthorityPulseSeparateMasterAlterIdAndDeltaFilter();
        TestSelfAliasesDoNotBlockCancelledMergeDuplicateCleanup();
        TestSameNameMergePreservesArchiveAndReorientsCleanLedger();
        TestBankExactNameDisambiguationHelper();
        TestClearStaleSyncErrorWhenCurrent();
        TestConsolidatedWrapperParityAndTopBarUnclippedContracts();
        TestWorkspaceSelectorSettingsAndScannerAnimations();
        TestPurchaseSalesGstLedgerMappingAndViceVersa();
        TestPreviousFyCarryForwardLiveTallySyncNoUniqueCollision();
        TestLeftPanelClientScrambleDustbinAndConsolidatedContracts();
        TestConsolidatedDetailedReportSqliteEndToEnd();
        TestServerReliabilityAndTallyDeltaRepairContracts();
        TestV400717LagDedupUniversalDumpRemoteGpuAndChatContracts();
        Console.WriteLine("PASS all Tally sync/alter/cleanup/merge, Bank mapping swap, and comma multi-filter regression tests.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void TestFlexibleFilterCommaAndNumbers()
    {
        Check(FlexibleFilterMatcher.SplitFilterTerms("1,00,000").SequenceEqual(["1,00,000"]), "Indian grouped number split unexpectedly.");
        Check(FlexibleFilterMatcher.SplitFilterTerms("1,234,567.89").SequenceEqual(["1,234,567.89"]), "Western grouped decimal split unexpectedly.");
        Check(FlexibleFilterMatcher.SplitFilterTerms(">=10,000, <=1,00,000").SequenceEqual([">=10,000", "<=1,00,000"]), "Grouped range comparison split incorrectly.");
        Check(FlexibleFilterMatcher.SplitFilterTerms("sbi, 1,00,000").SequenceEqual(["sbi", "1,00,000"]), "Mixed text and grouped number split incorrectly.");
        Check(FlexibleFilterMatcher.SplitFilterTerms("ms, sales, march").SequenceEqual(["ms", "sales", "march"]), "Text multi-term split failed.");
        Check(FlexibleFilterMatcher.SplitFilterTerms("1000,2000").SequenceEqual(["1000", "2000"]), "Separate plain numbers did not split on comma.");

        var rowMatched = FlexibleFilterMatcher.MatchesMultiTermQuery(
            "sbi, 1,00,000",
            term => "SBI Main Operating".Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    FlexibleFilterMatcher.MatchesAmount(100000m, term));
        Check(rowMatched, "Multi-term AND query with formatted Indian amount failed.");

        var rowRejected = FlexibleFilterMatcher.MatchesMultiTermQuery(
            "sbi, 2,00,000",
            term => "SBI Main Operating".Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    FlexibleFilterMatcher.MatchesAmount(100000m, term));
        Check(!rowRejected, "Multi-term AND query matched when second term differed.");

        Check(FlexibleFilterMatcher.MatchesAmount(50000m, ">=10,000, <=1,00,000"), "Grouped comparison range should match 50000.");
        Check(!FlexibleFilterMatcher.MatchesAmount(5000m, ">=10,000, <=1,00,000"), "Grouped comparison range should reject 5000.");
    }

    private static void TestAuthorityPulseParsing()
    {
        const string pulseXml =
            """
            <ENVELOPE>
              <BODY>
                <DATA>
                  <COLLECTION>
                    <COMPANY NAME="Test Co">
                      <ALTVCHID TYPE="Number">12505</ALTVCHID>
                      <ALTMSTID TYPE="Number">412</ALTMSTID>
                      <AAHVOUCHERCOUNT TYPE="Number">836</AAHVOUCHERCOUNT>
                      <AAHLEDGERCOUNT TYPE="Number">240</AAHLEDGERCOUNT>
                      <AAHGROUPCOUNT TYPE="Number">34</AAHGROUPCOUNT>
                    </COMPANY>
                  </COLLECTION>
                  <CMPINFO>
                    <AAHVOUCHERCOUNT>99999</AAHVOUCHERCOUNT>
                  </CMPINFO>
                </DATA>
              </BODY>
            </ENVELOPE>
            """;

        var marker = TallyHttpService.ParseAuthorityPulseMarker("test-co-key", pulseXml, "Test Co");
        Check(marker.HasReliableAlterId, "Authority pulse marker did not mark ALTVCHID as reliable.");
        Check(marker.LastAlterId == 12505, $"Expected ALTVCHID 12505, got {marker.LastAlterId}.");
        Check(marker.VoucherCount == 836, $"Expected AAHVOUCHERCOUNT 836 (ignoring CMPINFO 99999), got {marker.VoucherCount}.");
        Check(marker.LedgerCount == 240, $"Expected AAHLEDGERCOUNT 240, got {marker.LedgerCount}.");
        Check(marker.GroupCount == 34, $"Expected AAHGROUPCOUNT 34, got {marker.GroupCount}.");
    }

    private static void TestVoucherAlterIdentityStripping()
    {
        var rawVoucher = XElement.Parse(
            """
            <VOUCHER REMOTEID="r1" VCHKEY="k1" RESERVEDNAME="" ACTION="Create" VCHTYPE="Payment">
              <GUID>g1</GUID>
              <MASTERID>441</MASTERID>
              <ALTERID>900</ALTERID>
              <VOUCHERKEY>vk1</VOUCHERKEY>
              <VOUCHERRETAINKEY>vrk1</VOUCHERRETAINKEY>
              <REMOTEGUID>rg1</REMOTEGUID>
              <REMOTEALTGUID>rag1</REMOTEALTGUID>
              <OBJECTUPDATEACTION>Alter</OBJECTUPDATEACTION>
              <TYPEOFUPDATEACTIVITY>Alter</TYPEOFUPDATEACTIVITY>
              <DATE>20250401</DATE>
              <NARRATION>Test payment alter</NARRATION>
            </VOUCHER>
            """);

        var snapshot = new TallyVoucherXmlSnapshot(
            "441",
            "g1",
            "Payment",
            new DateTime(2025, 4, 1),
            rawVoucher.ToString(SaveOptions.DisableFormatting));

        var prepare = typeof(TallyHttpService).GetMethod(
            "PrepareVoucherForAlter",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("PrepareVoucherForAlter method not found.");
        prepare.Invoke(null, [rawVoucher, snapshot]);

        Check(rawVoucher.Attribute("ACTION")?.Value == "Alter", "PrepareVoucherForAlter did not set ACTION=Alter.");
        Check(rawVoucher.Attribute("TAGNAME")?.Value == "MASTER ID", "PrepareVoucherForAlter did not set TAGNAME=MASTER ID.");
        Check(rawVoucher.Attribute("TAGVALUE")?.Value == "441", "PrepareVoucherForAlter did not set TAGVALUE=441.");

        string[] forbiddenAttrs = ["REMOTEID", "VCHKEY", "RESERVEDNAME"];
        foreach (var attr in forbiddenAttrs)
            Check(rawVoucher.Attributes().All(a => !a.Name.LocalName.Equals(attr, StringComparison.OrdinalIgnoreCase)),
                $"PrepareVoucherForAlter left forbidden attribute {attr}.");

        string[] forbiddenElements =
        [
            "GUID", "MASTERID", "ALTERID", "VOUCHERKEY", "VOUCHERRETAINKEY",
            "REMOTEGUID", "REMOTEALTGUID", "OBJECTUPDATEACTION", "TYPEOFUPDATEACTIVITY"
        ];
        foreach (var childName in forbiddenElements)
            Check(rawVoucher.Elements().All(e => !e.Name.LocalName.Equals(childName, StringComparison.OrdinalIgnoreCase)),
                $"PrepareVoucherForAlter left forbidden child element {childName}.");

        const string rawContra =
            """
            <VOUCHER REMOTEID="rc1" VCHKEY="kc1" RESERVEDNAME="" ACTION="Create" VCHTYPE="Payment">
              <GUID>gc1</GUID>
              <MASTERID>442</MASTERID>
              <ALTERID>901</ALTERID>
              <VOUCHERKEY>vkc1</VOUCHERKEY>
              <VOUCHERRETAINKEY>vrkc1</VOUCHERRETAINKEY>
              <DATE>20250402</DATE>
              <VOUCHERTYPENAME>Payment</VOUCHERTYPENAME>
              <VOUCHERNUMBER>12</VOUCHERNUMBER>
              <REFERENCE>UTR-99</REFERENCE>
              <NARRATION>Self transfer</NARRATION>
              <ALLLEDGERENTRIES.LIST>
                <LEDGERNAME>HDFC Bank</LEDGERNAME>
                <ISDEEMEDPOSITIVE>No</ISDEEMEDPOSITIVE>
                <AMOUNT>5000.00</AMOUNT>
              </ALLLEDGERENTRIES.LIST>
            </VOUCHER>
            """;
        var contraSnapshot = new TallyVoucherXmlSnapshot("442", "gc1", "Payment", new DateTime(2025, 4, 2), rawContra);
        var builderType = typeof(TallyHttpService).Assembly.GetType(
            "AccountingAutomationHub.Infrastructure.Tally.TallyBankContraAlterXmlBuilder")
            ?? throw new InvalidOperationException("TallyBankContraAlterXmlBuilder type not found.");
        var buildMethod = builderType.GetMethod(
            "BuildFromCachedVoucher",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("BuildFromCachedVoucher method not found.");
        var contraXml = (string)(buildMethod.Invoke(null, ["Test Co", contraSnapshot, "HDFC Bank", "SBI Bank", 5000m])
            ?? throw new InvalidOperationException("BuildFromCachedVoucher returned null."));

        var contraDoc = XDocument.Parse(contraXml);
        var contraVoucher = contraDoc.Descendants().First(e => e.Name.LocalName.Equals("VOUCHER", StringComparison.OrdinalIgnoreCase));
        Check(contraVoucher.Attribute("ACTION")?.Value == "Alter", "Contra builder did not set ACTION=Alter.");
        Check(contraVoucher.Attribute("TAGNAME")?.Value == "MASTER ID", "Contra builder did not set TAGNAME=MASTER ID.");
        Check(contraVoucher.Attribute("TAGVALUE")?.Value == "442", "Contra builder did not set TAGVALUE=442.");
        foreach (var attr in forbiddenAttrs)
            Check(contraVoucher.Attributes().All(a => !a.Name.LocalName.Equals(attr, StringComparison.OrdinalIgnoreCase)),
                $"Contra builder left forbidden attribute {attr}.");
        foreach (var childName in forbiddenElements)
            Check(contraVoucher.Elements().All(e => !e.Name.LocalName.Equals(childName, StringComparison.OrdinalIgnoreCase)),
                $"Contra builder left forbidden child element {childName}.");
    }

    private static void TestDuplicateCleanupPlanner()
    {
        var d1 = new DateTime(2025, 5, 10);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TallyMasterIdentity.Key("M/S. KISAN SEVA")] = "M/S KISAN SEVA",
            [TallyMasterIdentity.Key("KISAN SEVA OLD")] = "KISAN SEVA NEW"
        };

        var boundIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "500", "600", "8122", "8123" };
        var vouchers = new List<TallyVoucherIndexRecord>
        {
            // Scenario 1: Merge-alias duplicate (bound 500 retains, unbound newer 900 deleted).
            new()
            {
                MasterId = "500",
                VoucherDate = d1,
                VoucherType = "Payment",
                Amount = 1500m,
                Reference = "REF-100",
                Narration = "Paid to party",
                PartyLedger = "M/S. KISAN SEVA",
                DebitLedgers = "M/S. KISAN SEVA",
                CreditLedgers = "SBI Bank"
            },
            new()
            {
                MasterId = "900",
                VoucherDate = d1,
                VoucherType = "Payment",
                Amount = 1500m,
                Reference = "REF-100",
                Narration = "Paid to party",
                PartyLedger = "M/S KISAN SEVA",
                DebitLedgers = "M/S KISAN SEVA",
                CreditLedgers = "SBI Bank"
            },

            // Scenario 2: Unbound merge-alias duplicate with blank Reference and unique Narration "UPI-12345".
            new()
            {
                MasterId = "700",
                VoucherDate = d1,
                VoucherType = "Payment",
                Amount = 775m,
                Reference = "",
                Narration = "UPI-12345",
                PartyLedger = "KISAN SEVA OLD",
                DebitLedgers = "KISAN SEVA OLD",
                CreditLedgers = "SBI Bank"
            },
            new()
            {
                MasterId = "950",
                VoucherDate = d1,
                VoucherType = "Payment",
                Amount = 775m,
                Reference = "",
                Narration = "UPI-12345",
                PartyLedger = "KISAN SEVA NEW",
                DebitLedgers = "KISAN SEVA NEW",
                CreditLedgers = "SBI Bank"
            },

            // Scenario 3: Exact raw duplicate when older is bound (600 retained, 960 deleted; never delete bound).
            new()
            {
                MasterId = "600",
                VoucherDate = d1,
                VoucherType = "Receipt",
                Amount = 2200m,
                Reference = "INV-22",
                Narration = "Received",
                PartyLedger = "Customer Alpha",
                DebitLedgers = "SBI Bank",
                CreditLedgers = "Customer Alpha"
            },
            new()
            {
                MasterId = "960",
                VoucherDate = d1,
                VoucherType = "Receipt",
                Amount = 2200m,
                Reference = "INV-22",
                Narration = "Received",
                PartyLedger = "Customer Alpha",
                DebitLedgers = "SBI Bank",
                CreditLedgers = "Customer Alpha"
            },

            // Scenario 4: Split GST charges (CGST 8122 vs SGST 8123 at 41.94) must NEVER be marked duplicates.
            new()
            {
                MasterId = "8122",
                VoucherDate = d1,
                VoucherType = "Payment",
                Amount = 41.94m,
                Reference = "CHG-1",
                Narration = "CGST charges",
                DebitLedgers = "CGST Input",
                CreditLedgers = "SBI Bank"
            },
            new()
            {
                MasterId = "8123",
                VoucherDate = d1,
                VoucherType = "Payment",
                Amount = 41.94m,
                Reference = "CHG-1",
                Narration = "SGST charges",
                DebitLedgers = "SGST Input",
                CreditLedgers = "SBI Bank"
            },

            // Scenario 5: Two unbound vouchers with blank Reference, different VoucherNumber, same generic narration.
            new()
            {
                MasterId = "1001",
                VoucherDate = d1,
                VoucherType = "Payment",
                VoucherNumber = "V-10",
                Amount = 250m,
                Reference = "",
                Narration = "Cash Expense",
                DebitLedgers = "Office Expense",
                CreditLedgers = "Cash"
            },
            new()
            {
                MasterId = "1002",
                VoucherDate = d1,
                VoucherType = "Payment",
                VoucherNumber = "V-11",
                Amount = 250m,
                Reference = "",
                Narration = "Cash Expense",
                DebitLedgers = "Office Expense",
                CreditLedgers = "Cash"
            }
        };

        var plans = TallyDuplicateVoucherCleanupPlanner.Build(vouchers, boundIds, aliases);
        var plannedIds = plans.Select(p => p.MasterId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Check(plannedIds.SequenceEqual(["900", "950", "960"]),
            $"Unexpected duplicate cleanup plan MASTERIDs: [{string.Join(", ", plannedIds)}].");
        Check(plans.All(p => !boundIds.Contains(p.MasterId)), "Planner targeted a bound MASTERID for deletion.");
        Check(plans.Any(p => p.MasterId == "900" && p.RetainedMasterId == "500"), "Merge-alias duplicate did not retain MASTERID 500.");
    }

    private static void SeedClient(string connectionString, long clientId)
    {
        using var conn = new SqliteConnection(connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS Clients(
                Id INTEGER PRIMARY KEY,
                ClientCode TEXT NOT NULL DEFAULT '',
                ClientName TEXT NOT NULL DEFAULT ''
            );
            INSERT OR IGNORE INTO Clients(Id, ClientCode, ClientName) VALUES($Id, 'CLTEST', 'Test Client');
            """;
        cmd.Parameters.AddWithValue("$Id", clientId);
        cmd.ExecuteNonQuery();
    }

    private static void DeleteTempDb(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix);
        }
    }

    private static void TestBankLedgerMappingKeySwap()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-bank-swap-{Guid.NewGuid():N}.db");
        try
        {
            const long clientId = 7;
            const string fy = "2025-26";
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();
            SeedClient(connStr, clientId);
            var repo = new SqliteBankingRepository(connStr);
            repo.Initialize();

            using (var seedConn = new SqliteConnection(connStr))
            {
                seedConn.Open();
                using var seedCmd = seedConn.CreateCommand();
                seedCmd.CommandText =
                    """
                    INSERT INTO BankAccounts(Id, ClientId, FinancialYear, BankName, AccountNumber, CreatedUtc, UpdatedUtc)
                    VALUES(1, $ClientId, $Fy, 'SBI', '1234', '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');
                    INSERT INTO BankStatements(Id, ClientId, FinancialYear, BankAccountId, FileHash, ImportedUtc)
                    VALUES(1, $ClientId, $Fy, 1, 'hash-1', '2025-04-01T00:00:00Z');
                    INSERT INTO BankTransactions(Id, ClientId, FinancialYear, StatementId, BankAccountId, TransactionDate, Narration, Fingerprint, ImportedUtc)
                    VALUES
                        (101, $ClientId, $Fy, 1, 1, '2025-04-01', 'NEFT TEST', 'fp-101', '2025-04-01T00:00:00Z'),
                        (102, $ClientId, $Fy, 1, 1, '2025-04-02', 'NEFT TEST', 'fp-102', '2025-04-01T00:00:00Z');
                    """;
                seedCmd.Parameters.AddWithValue("$ClientId", clientId);
                seedCmd.Parameters.AddWithValue("$Fy", fy);
                seedCmd.ExecuteNonQuery();
            }

            repo.ReplaceLedgerMappings(clientId, fy,
            [
                new BankLedgerMapping
                {
                    ClientId = clientId,
                    FinancialYear = fy,
                    BankFilter = "SBI",
                    VoucherType = "Payment",
                    NarrationPattern = "NEFT TEST",
                    SourceLedgerName = "Ledger A",
                    LedgerName = "Vendor A",
                    Status = "Mapped",
                    TransactionIds = [101]
                },
                new BankLedgerMapping
                {
                    ClientId = clientId,
                    FinancialYear = fy,
                    BankFilter = "SBI",
                    VoucherType = "Payment",
                    NarrationPattern = "NEFT TEST",
                    SourceLedgerName = "Ledger B",
                    LedgerName = "Vendor B",
                    Status = "Mapped",
                    TransactionIds = [102]
                }
            ]);

            var seeded = repo.GetLedgerMappings(clientId, fy).OrderBy(x => x.SourceLedgerName, StringComparer.Ordinal).ToArray();
            Check(seeded.Length == 2, $"Expected 2 seeded mappings, got {seeded.Length}.");
            var idA = seeded[0].Id;
            var idB = seeded[1].Id;
            Check(idA > 0 && idB > 0 && idA != idB, "Seeded mapping IDs were invalid.");

            seeded[0].SourceLedgerName = "Ledger B";
            seeded[1].SourceLedgerName = "Ledger A";
            repo.ReplaceLedgerMappings(clientId, fy, seeded);

            var reloaded = repo.GetLedgerMappings(clientId, fy).ToDictionary(x => x.Id);
            Check(reloaded.Count == 2, $"Expected 2 reloaded mappings, got {reloaded.Count}.");
            Check(reloaded[idA].SourceLedgerName == "Ledger B", "Swapped SourceLedgerName on idA did not persist.");
            Check(reloaded[idB].SourceLedgerName == "Ledger A", "Swapped SourceLedgerName on idB did not persist.");
        }
        finally
        {
            DeleteTempDb(dbPath);
        }
    }

    private static void TestMasterMergeUpdatesSalesOverrides()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-master-merge-{Guid.NewGuid():N}.db");
        try
        {
            const long clientId = 11;
            const string fy = "2025-26";
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            SeedClient(connStr, clientId);
            var masterRepo = new SqliteMasterRepository(connStr);
            masterRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            masterRepo.Upsert(clientId, fy,
            [
                new MasterRecord
                {
                    ClientId = clientId,
                    FinancialYear = fy,
                    Name = "Old Party",
                    Parent = "Sundry Debtors",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "101"
                },
                new MasterRecord
                {
                    ClientId = clientId,
                    FinancialYear = fy,
                    Name = "New Party",
                    Parent = "Sundry Debtors",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "102"
                }
            ]);

            var masters = masterRepo.Get(clientId, fy, includeArchived: true);
            var oldMasterId = masters.First(m => m.Name == "Old Party").PersistentId;
            var newMasterId = masters.First(m => m.Name == "New Party").PersistentId;

            var b2b = new SalesImportRecord
            {
                Destination = "Sales",
                CustomerGstin = "29ABCDE1234F1Z5",
                CustomerName = "Old Party",
                DocumentNumber = "INV-B2B-1",
                DocumentDate = new DateTime(2025, 5, 1),
                TaxableValue = 1000m,
                Igst = 180m,
                DocumentValue = 1180m
            };
            var b2c = new SalesImportRecord
            {
                Destination = "Sales",
                CustomerGstin = string.Empty,
                SourceSection = "B2CS",
                PlaceOfSupply = "29-Karnataka",
                CustomerName = "Old Party",
                OriginalCustomerName = "B2C Counter",
                DocumentNumber = "INV-B2C-1",
                DocumentDate = new DateTime(2025, 5, 2),
                TaxableValue = 500m,
                Cgst = 45m,
                Sgst = 45m,
                DocumentValue = 590m
            };

            salesRepo.SaveManualImport(
                clientId,
                fy,
                new AccountingAutomationHub.Application.Sales.SalesManualImportResult
                {
                    Records = [b2b, b2c],
                    SalesRows = 2
                },
                replaceExisting: false);

            salesRepo.SaveB2BCustomerNameOverride(clientId, fy, "29ABCDE1234F1Z5", "Old Party");
            salesRepo.SaveB2CCustomerNameOverride(clientId, fy, "B2CS|29-KARNATAKA", "Old Party");

            masterRepo.MergeLocalDuplicatePair(clientId, fy, oldMasterId, newMasterId, allowTallySourceArchive: true);

            var b2bOverrides = salesRepo.GetB2BCustomerNameOverrides(clientId, fy);
            var b2cOverrides = salesRepo.GetB2CCustomerNameOverrides(clientId, fy);
            Check(b2bOverrides.TryGetValue("29ABCDE1234F1Z5", out var b2bName) && b2bName == "New Party",
                $"Expected B2B override 'New Party', got '{b2bName}'.");
            Check(b2cOverrides.TryGetValue("B2CS|29-KARNATAKA", out var b2cName) && b2cName == "New Party",
                $"Expected B2C override 'New Party', got '{b2cName}'.");

            var savedRecords = salesRepo.GetRecords(clientId, fy);
            Check(savedRecords.Count == 2, $"Expected 2 sales records, got {savedRecords.Count}.");
            Check(savedRecords.All(r => r.CustomerName == "New Party"),
                $"Sales record CustomerName reverted after GetRecords: [{string.Join(", ", savedRecords.Select(r => r.CustomerName))}].");
        }
        finally
        {
            DeleteTempDb(dbPath);
        }
    }

    private static void TestSnapshotMasterIdObjectCountValidation()
    {
        string[] requiredGroups =
        [
            "Capital Account", "Bank Accounts", "Cash-in-Hand", "Sundry Debtors",
            "Sundry Creditors", "Indirect Expenses", "Purchase Accounts", "Sales Accounts"
        ];
        var groupsXml = string.Join("\n", requiredGroups.Select((g, i) =>
            $"<GROUP NAME=\"{g}\"><MASTERID>{i + 10}</MASTERID><PARENT>Primary</PARENT></GROUP>"));
        var snapshotXml = $"""
            <ENVELOPE>
              <HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER>
              <BODY>
                <DESC>
                  <CMPINFO><LEDGER>573</LEDGER></CMPINFO>
                </DESC>
                <DATA>
                  <COLLECTION>
                    <COMPANY NAME="Test Co"><MASTERID>1</MASTERID></COMPANY>
                    {groupsXml}
                    <LEDGER NAME="APOORVA CONSTRUCTION&#13;&#10;"><MASTERID>186</MASTERID><PARENT>Sundry Debtors</PARENT></LEDGER>
                    <LEDGER NAME="APOORVA CONSTRUCTION"><MASTERID>367</MASTERID><PARENT>Sundry Debtors</PARENT></LEDGER>
                    <LEDGER NAME="Cash"><MASTERID>100</MASTERID><PARENT>Cash-in-Hand</PARENT></LEDGER>
                  </COLLECTION>
                </DATA>
              </BODY>
            </ENVELOPE>
            """;

        var parseMethod = typeof(TallyHttpService).GetMethod(
            "ParseAndValidateNativeMasterAuthoritySnapshot",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ParseAndValidateNativeMasterAuthoritySnapshot not found.");

        var companyOk = new TallyCompanyInfo
        {
            CompanyKey = "test-co-key",
            Name = "Test Co",
            FinancialYear = "2025-26",
            GroupCount = requiredGroups.Length,
            LedgerCount = 3
        };
        var snapshot = (TallyFullCompanySnapshot)(parseMethod.Invoke(
            null,
            [snapshotXml, companyOk, new DateTime(2025, 4, 1), new DateTime(2026, 3, 31)])
            ?? throw new InvalidOperationException("Snapshot parser returned null."));
        Check(snapshot.DeclaredGroupCount == requiredGroups.Length,
            $"Expected DeclaredGroupCount={requiredGroups.Length}, got {snapshot.DeclaredGroupCount}.");
        Check(snapshot.DeclaredLedgerCount == 3,
            $"Expected DeclaredLedgerCount=3 (distinct MASTERIDs including newline duplicate), got {snapshot.DeclaredLedgerCount}.");

        var companyIncomplete = new TallyCompanyInfo
        {
            CompanyKey = "test-co-key",
            Name = "Test Co",
            FinancialYear = "2025-26",
            GroupCount = requiredGroups.Length,
            LedgerCount = 4
        };
        var rejected = false;
        try
        {
            parseMethod.Invoke(
                null,
                [snapshotXml, companyIncomplete, new DateTime(2025, 4, 1), new DateTime(2026, 3, 31)]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException inner)
        {
            rejected = inner.Message.Contains("Discovery reported 4; snapshot returned 3.", StringComparison.Ordinal);
        }
        Check(rejected, "Expected incomplete Ledger authority exception when Discovery=4 and snapshot=3.");
    }

    private static void TestRoundOffDuplicateTolerance()
    {
        var d1 = new DateTime(2026, 2, 26);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TallyMasterIdentity.Key("Ms Constructions")] = "M.S.CONSULTANTS"
        };
        var boundIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "7821" };
        var vouchers = new List<TallyVoucherIndexRecord>
        {
            new()
            {
                MasterId = "7821",
                VoucherDate = d1,
                VoucherType = "Sales",
                VoucherNumber = "415",
                Reference = "2778",
                Narration = "Sales 2778",
                Amount = 43831m,
                PartyLedger = "Ms Constructions",
                DebitLedgers = "Ms Constructions",
                CreditLedgers = "Sales @ 18% | Output CGST @ 9% | Output SGST @ 9%"
            },
            new()
            {
                MasterId = "8524",
                VoucherDate = d1,
                VoucherType = "Sales",
                VoucherNumber = "528",
                Reference = "2778",
                Narration = "Sales 2778",
                Amount = 43831m,
                PartyLedger = "M.S.CONSULTANTS",
                DebitLedgers = "M.S.CONSULTANTS",
                CreditLedgers = "Sales @ 18% | Output CGST @ 9% | Output SGST @ 9% | Round Off"
            }
        };

        var plans = TallyDuplicateVoucherCleanupPlanner.Build(vouchers, boundIds, aliases);
        Check(plans.Count == 1 && plans[0].MasterId == "8524" && plans[0].RetainedMasterId == "7821",
            $"Expected only MASTERID 8524 deleted retaining 7821, got [{string.Join(", ", plans.Select(p => p.MasterId))}].");
    }

    private static void TestCancelledMergeCleanupAliases()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-cancelled-merge-{Guid.NewGuid():N}.db");
        try
        {
            const long clientId = 20;
            const string fy = "2025-26";
            const string companyKey = "COMPANY-KEY-1";
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            SeedClient(connStr, clientId);
            var masterRepo = new SqliteMasterRepository(connStr);
            masterRepo.Initialize();

            using (var conn = new SqliteConnection(connStr))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO PendingTallyMasterMerges
                        (ClientId, FinancialYear, CompanyKey, SourcePersistentId, SourceType, SourceName, SourceParent, SourceOpeningBalance, TargetPersistentId, TargetType, TargetName, TargetParent, TargetOriginalOpeningBalance, MergedOpeningBalance, Status, LastError, CreatedUtc, UpdatedUtc, SourceLocalUsageCount, SkipSourceDelete)
                    VALUES
                        ($ClientId, $Fy, $Key, 1, 'Ledger', 'Ms Constructions', 'Sundry Debtors', 0, 2, 'Ledger', 'M.S.CONSULTANTS', 'Sundry Debtors', 0, 0, 'Cancelled', '', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z', 107, 0),
                        ($ClientId, $Fy, $Key, 3, 'Ledger', 'Unused Old', 'Sundry Debtors', 0, 4, 'Ledger', 'Unused New', 'Sundry Debtors', 0, 0, 'Cancelled', '', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z', 0, 0),
                        ($ClientId, $Fy, $Key, 5, 'Ledger', 'APOORVA CONSTRUCTION', 'Sundry Debtors', 0, 6, 'Ledger', 'APOORVA CONSTRUCTION', 'Sundry Debtors', 0, 0, 'Cancelled', '', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z', 12, 0);
                    """;
                cmd.Parameters.AddWithValue("$ClientId", clientId);
                cmd.Parameters.AddWithValue("$Fy", fy);
                cmd.Parameters.AddWithValue("$Key", companyKey);
                cmd.ExecuteNonQuery();
            }

            var aliases = masterRepo.GetCancelledLedgerMergeCleanupAliases(clientId, fy, companyKey);
            Check(aliases.Count == 1 &&
                  aliases.TryGetValue(TallyMasterIdentity.Key("Ms Constructions"), out var target) &&
                  target == "M.S.CONSULTANTS",
                $"Unexpected cancelled merge aliases returned: [{string.Join(", ", aliases.Select(kv => kv.Key + "->" + kv.Value))}].");
        }
        finally
        {
            DeleteTempDb(dbPath);
        }
    }

    private static void TestAuthorityPulseSeparateMasterAlterIdAndDeltaFilter()
    {
        const string pulse1 =
            """
            <ENVELOPE>
              <BODY>
                <DATA>
                  <COLLECTION>
                    <COMPANY NAME="Test Co">
                      <ALTVCHID TYPE="Number">12505</ALTVCHID>
                      <ALTMSTID TYPE="Number">2997</ALTMSTID>
                      <AAHVOUCHERCOUNT TYPE="Number">836</AAHVOUCHERCOUNT>
                      <AAHLEDGERCOUNT TYPE="Number">240</AAHLEDGERCOUNT>
                      <AAHGROUPCOUNT TYPE="Number">34</AAHGROUPCOUNT>
                    </COMPANY>
                  </COLLECTION>
                </DATA>
              </BODY>
            </ENVELOPE>
            """;
        var pulse2 = pulse1.Replace("<ALTMSTID TYPE=\"Number\">2997</ALTMSTID>", "<ALTMSTID TYPE=\"Number\">2998</ALTMSTID>", StringComparison.Ordinal);

        var marker1 = TallyHttpService.ParseAuthorityPulseMarker("test-co-key", pulse1, "Test Co");
        var marker2 = TallyHttpService.ParseAuthorityPulseMarker("test-co-key", pulse2, "Test Co");
        Check(marker1.LastAlterId == 12505 && marker1.LastMasterAlterId == 2997,
            $"Unexpected marker1 AlterIDs: LastAlterId={marker1.LastAlterId}, LastMasterAlterId={marker1.LastMasterAlterId}.");
        Check(marker2.LastAlterId == 12505 && marker2.LastMasterAlterId == 2998,
            $"Unexpected marker2 AlterIDs: LastAlterId={marker2.LastAlterId}, LastMasterAlterId={marker2.LastMasterAlterId}.");
        Check(!string.Equals(marker1.Token, marker2.Token, StringComparison.Ordinal),
            "Changing ALTMSTID while ALTVCHID stayed 12505 did not change pulse Token.");

        var buildDelta = typeof(TallyHttpService).GetMethod(
            "BuildAuthorityDeltaRequest",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("BuildAuthorityDeltaRequest method not found.");
        var xml = (string)(buildDelta.Invoke(null,
            ["Test Co", new DateTime(2025, 4, 1), new DateTime(2026, 3, 31), 12505L, false, 2996L])
            ?? throw new InvalidOperationException("BuildAuthorityDeltaRequest returned null."));

        Check(xml.Contains("<SYSTEM TYPE=\"Formulae\" NAME=\"AAHDeltaMasterFilter\">$AlterID &gt; 2996</SYSTEM>", StringComparison.Ordinal),
            "Master delta filter did not use separate afterMasterAlterId=2996.");
        Check(xml.Contains("<SYSTEM TYPE=\"Formulae\" NAME=\"AAHDeltaVoucherFilter\">$Date &gt;= ##SVFromDate AND $Date &lt;= ##SVToDate AND $AlterID &gt; 12505</SYSTEM>", StringComparison.Ordinal),
            "Voucher delta filter did not use afterAlterId=12505.");
    }

    private static void TestSelfAliasesDoNotBlockCancelledMergeDuplicateCleanup()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-self-alias-cleanup-{Guid.NewGuid():N}.db");
        try
        {
            const long clientId = 20;
            const string fy = "2025-26";
            const string companyKey = "COMPANY-KEY-20";
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            SeedClient(connStr, clientId);
            var masterRepo = new SqliteMasterRepository(connStr);
            masterRepo.Initialize();

            using (var conn = new SqliteConnection(connStr))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO MasterMergeAliases(ClientId, FinancialYear, Type, NormalizedKey, CanonicalName, CreatedUtc, UpdatedUtc)
                    VALUES
                        ($ClientId, $Fy, 'Ledger', 'MSCONSTRUCTIONS', 'Ms Constructions', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z'),
                        ($ClientId, $Fy, 'Ledger', 'JSWCEMENTLTD', 'JSW Cement Limited', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z');
                    INSERT INTO PendingTallyMasterMerges
                        (ClientId, FinancialYear, CompanyKey, SourcePersistentId, SourceType, SourceName, SourceParent, SourceOpeningBalance, TargetPersistentId, TargetType, TargetName, TargetParent, TargetOriginalOpeningBalance, MergedOpeningBalance, Status, LastError, CreatedUtc, UpdatedUtc, SourceLocalUsageCount, SkipSourceDelete)
                    VALUES
                        ($ClientId, $Fy, $Key, 1, 'Ledger', 'Ms Constructions', 'Sundry Debtors', 0, 2, 'Ledger', 'M.S.CONSULTANTS', 'Sundry Debtors', 0, 0, 'Cancelled', '', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z', 107, 0);
                    """;
                cmd.Parameters.AddWithValue("$ClientId", clientId);
                cmd.Parameters.AddWithValue("$Fy", fy);
                cmd.Parameters.AddWithValue("$Key", companyKey);
                cmd.ExecuteNonQuery();
            }

            var aliases = new Dictionary<string, string>(
                masterRepo.GetLedgerMergeAliases(clientId, fy),
                StringComparer.OrdinalIgnoreCase);
            Check(!aliases.ContainsKey("MSCONSTRUCTIONS"),
                "GetLedgerMergeAliases returned self-alias MSCONSTRUCTIONS -> Ms Constructions.");
            Check(aliases.TryGetValue("JSWCEMENTLTD", out var jswTarget) && jswTarget == "JSW Cement Limited",
                "GetLedgerMergeAliases dropped non-self alias JSWCEMENTLTD.");

            foreach (var pair in masterRepo.GetCancelledLedgerMergeCleanupAliases(clientId, fy, companyKey))
                aliases[pair.Key] = pair.Value;

            var boundIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "7821" };
            var vouchers = new List<TallyVoucherIndexRecord>
            {
                new()
                {
                    MasterId = "7821",
                    VoucherDate = new DateTime(2026, 2, 26),
                    VoucherType = "Sales",
                    VoucherNumber = "415",
                    Reference = "2778",
                    Narration = "Sales 2778",
                    Amount = 43831m,
                    PartyLedger = "Ms Constructions",
                    DebitLedgers = "Ms Constructions",
                    CreditLedgers = "Sales @ 18% | Output CGST @ 9% | Output SGST @ 9%"
                },
                new()
                {
                    MasterId = "8524",
                    VoucherDate = new DateTime(2026, 2, 26),
                    VoucherType = "Sales",
                    VoucherNumber = "528",
                    Reference = "2778",
                    Narration = "Sales 2778",
                    Amount = 43831m,
                    PartyLedger = "M.S.CONSULTANTS",
                    DebitLedgers = "M.S.CONSULTANTS",
                    CreditLedgers = "Sales @ 18% | Output CGST @ 9% | Output SGST @ 9% | Round Off"
                }
            };
            var plans = TallyDuplicateVoucherCleanupPlanner.Build(vouchers, boundIds, aliases);
            Check(plans.Count == 1 && plans[0].MasterId == "8524" && plans[0].RetainedMasterId == "7821",
                $"Cancelled-merge duplicate cleanup failed when self-alias existed in DB: [{string.Join(", ", plans.Select(p => p.MasterId))}].");
        }
        finally
        {
            DeleteTempDb(dbPath);
        }
    }

    private static void TestSameNameMergePreservesArchiveAndReorientsCleanLedger()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-same-name-merge-{Guid.NewGuid():N}.db");
        try
        {
            const long clientId = 20;
            const string fy = "2025-26";
            const string companyKey = "COMPANY-KEY-20";
            const string bookGuid = "8b142646-7c32-fa61-4dfa-330684958c46";
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            SeedClient(connStr, clientId);
            var masterRepo = new SqliteMasterRepository(connStr);
            masterRepo.Initialize();

            var cleanLedger = new MasterRecord
            {
                ClientId = clientId,
                FinancialYear = fy,
                Company = "Mailaralingeshwara Traders",
                Name = "APOORVA CONSTRUCTION",
                Parent = "Sundry Debtors",
                Type = "Ledger",
                Source = "Live Tally",
                OpeningBalance = 806259.16m,
                TallyMasterId = "367",
                TallyGuid = bookGuid + "-0000016f",
                TallyAlterId = 2951
            };
            var ghostLedger = new MasterRecord
            {
                ClientId = clientId,
                FinancialYear = fy,
                Company = "Mailaralingeshwara Traders",
                Name = "APOORVA CONSTRUCTION",
                Parent = "Sundry Debtors",
                Type = "Ledger",
                Source = "Live Tally",
                OpeningBalance = 0m,
                TallyMasterId = "186",
                TallyGuid = bookGuid + "-000000ba",
                TallyAlterId = 2681
            };
            var archivedGroup = new MasterRecord
            {
                ClientId = clientId,
                FinancialYear = fy,
                Company = "Mailaralingeshwara Traders",
                Name = "Legacy Group",
                Parent = "Primary",
                Type = "Group",
                Source = "Live Tally",
                TallyMasterId = "50",
                TallyGuid = bookGuid + "-00000032",
                TallyAlterId = 100
            };

            masterRepo.Upsert(clientId, fy, [cleanLedger, ghostLedger, archivedGroup]);
            var saved = masterRepo.Get(clientId, fy, includeArchived: true);
            var cleanSaved = saved.Single(m => m.TallyMasterId == "367");
            var ghostSaved = saved.Single(m => m.TallyMasterId == "186");
            var groupSaved = saved.Single(m => m.TallyMasterId == "50");

            long mergeId;
            using (var conn = new SqliteConnection(connStr))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    UPDATE Masters SET IsArchived=1 WHERE Id IN ($CleanId, $GroupId);
                    INSERT INTO PendingTallyMasterMerges
                        (ClientId, FinancialYear, CompanyKey, SourcePersistentId, SourceType, SourceName, SourceParent, SourceOpeningBalance,
                         TargetPersistentId, TargetType, TargetName, TargetParent, TargetOriginalOpeningBalance, MergedOpeningBalance,
                         Status, LastError, CreatedUtc, UpdatedUtc, SourceLocalUsageCount, SkipSourceDelete)
                    VALUES
                        ($ClientId, $Fy, $Key, $CleanId, 'Ledger', 'APOORVA CONSTRUCTION', 'Sundry Debtors', 806259.16,
                         $GhostId, 'Ledger', 'APOORVA CONSTRUCTION', 'Sundry Debtors', 0, 806259.16,
                         'Watching', '', '2026-10-16T00:00:00Z', '2026-10-16T00:00:00Z', 0, 0),
                        ($ClientId, $Fy, $Key, $GroupId, 'Group', 'Legacy Group', 'Primary', 0,
                         $CleanId, 'Group', 'Sundry Debtors', 'Primary', 0, 0,
                         'Pending', '', '2026-10-16T00:00:00Z', '2026-10-16T00:00:00Z', 0, 0);
                    SELECT Id FROM PendingTallyMasterMerges
                    WHERE ClientId=$ClientId AND FinancialYear=$Fy AND SourcePersistentId=$CleanId;
                    """;
                cmd.Parameters.AddWithValue("$ClientId", clientId);
                cmd.Parameters.AddWithValue("$Fy", fy);
                cmd.Parameters.AddWithValue("$Key", companyKey);
                cmd.Parameters.AddWithValue("$CleanId", cleanSaved.PersistentId);
                cmd.Parameters.AddWithValue("$GhostId", ghostSaved.PersistentId);
                cmd.Parameters.AddWithValue("$GroupId", groupSaved.PersistentId);
                mergeId = Convert.ToInt64(cmd.ExecuteScalar());
            }

            // First prove even before reorientation, Upsert & Reconcile preserve the PendingTallyMasterMerges archive.
            masterRepo.Upsert(clientId, fy, [cleanLedger, ghostLedger]);
            Check(masterRepo.Get(clientId, fy, includeArchived: true).Single(m => m.PersistentId == cleanSaved.PersistentId).IsArchived,
                "Upsert wrongly unarchived unresolved same-name merge source.");

            // Now reorient reversed CR/LF merge: ghost MID 186 becomes archived Source; clean MID 367 stays active Target.
            var reoriented = masterRepo.ReorientSameNamePendingMergeToCleanTarget(
                mergeId, clientId, fy, companyKey,
                ghostSaved.PersistentId, ghostSaved.OpeningBalance,
                cleanSaved.PersistentId, cleanSaved.OpeningBalance,
                "Reoriented CR/LF duplicate.");
            Check(reoriented, "ReorientSameNamePendingMergeToCleanTarget returned false.");

            masterRepo.Upsert(clientId, fy, [cleanLedger, ghostLedger]);
            masterRepo.ReconcileLedgerAuthorityWithTally(clientId, fy, [cleanLedger, ghostLedger]);
            masterRepo.ReconcileGroupAuthorityWithTally(clientId, fy, [archivedGroup]);

            var after = masterRepo.Get(clientId, fy, includeArchived: true);
            var afterClean = after.Single(m => m.TallyMasterId == "367");
            var afterGhost = after.Single(m => m.TallyMasterId == "186");
            var afterGroup = after.Single(m => m.TallyMasterId == "50");

            Check(!afterClean.IsArchived && afterClean.OpeningBalance == 806259.16m,
                $"Clean balance ledger MID 367 was archived or lost balance: Arch={afterClean.IsArchived}, OB={afterClean.OpeningBalance}.");
            Check(afterGhost.IsArchived,
                "Trailing-CR/LF ghost ledger MID 186 was unarchived by Upsert or ReconcileLedgerAuthorityWithTally.");
            Check(afterGroup.IsArchived,
                "Archived merge Group MID 50 was unarchived by ReconcileGroupAuthorityWithTally.");
        }
        finally
        {
            DeleteTempDb(dbPath);
        }
    }

    private static void TestBankExactNameDisambiguationHelper()
    {
        var method = typeof(TallyBankVoucherImportService).GetMethod(
            "TryResolveExactLedgerMasterId",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("TryResolveExactLedgerMasterId method not found.");

        TallyLedgerNameAuthority[] authorities =
        [
            new() { MasterId = "186", ExactName = "APOORVA CONSTRUCTION\r\n", DisplayName = "APOORVA CONSTRUCTION", AlterId = 2681 },
            new() { MasterId = "367", ExactName = "APOORVA CONSTRUCTION", DisplayName = "APOORVA CONSTRUCTION", AlterId = 2951 },
            new() { MasterId = "501", ExactName = "DUPE EXACT", DisplayName = "DUPE EXACT", AlterId = 10 },
            new() { MasterId = "502", ExactName = "DUPE EXACT", DisplayName = "DUPE EXACT", AlterId = 11 }
        ];
        IReadOnlyCollection<string> activeBoundIds = new HashSet<string>(["186", "367", "501", "502"], StringComparer.OrdinalIgnoreCase);

        object?[] argsClean = ["APOORVA CONSTRUCTION", activeBoundIds, authorities, null];
        var okClean = (bool)(method.Invoke(null, argsClean) ?? false);
        Check(okClean && (string?)argsClean[3] == "367",
            $"Expected APOORVA CONSTRUCTION -> MASTERID 367, got ok={okClean}, id='{argsClean[3]}'.");

        object?[] argsCrLf = ["APOORVA CONSTRUCTION\r\n", activeBoundIds, authorities, null];
        var okCrLf = (bool)(method.Invoke(null, argsCrLf) ?? false);
        Check(okCrLf && (string?)argsCrLf[3] == "186",
            $"Expected APOORVA CONSTRUCTION\\r\\n -> MASTERID 186, got ok={okCrLf}, id='{argsCrLf[3]}'.");

        object?[] argsDupe = ["DUPE EXACT", activeBoundIds, authorities, null];
        var okDupe = (bool)(method.Invoke(null, argsDupe) ?? false);
        Check(!okDupe, "Expected genuinely identical ExactName MASTERIDs [501, 502] to remain unresolved (fail-closed).");
    }

    private static void TestClearStaleSyncErrorWhenCurrent()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-clear-stale-error-{Guid.NewGuid():N}.db");
        try
        {
            const long clientId = 20;
            const string companyKey = "COMPANY-KEY-20";
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            SeedClient(connStr, clientId);
            var tallyRepo = new SqliteTallyRepository(connStr);
            tallyRepo.Initialize();

            tallyRepo.ConfirmLink(clientId, new TallyCompanyInfo
            {
                CompanyKey = companyKey,
                Name = "Mailaralingeshwara Traders",
                LedgerCount = 242,
                GroupCount = 34,
                VoucherCount = 746
            });
            tallyRepo.UpdateSyncError(clientId, companyKey,
                "Tally returned an incomplete bounded Company/Master/Voucher authority snapshot. Native Ledger authority is incomplete. Discovery reported 242; snapshot returned 241.");

            var broken = tallyRepo.GetLinkForClient(clientId)
                ?? throw new InvalidOperationException("Saved TallyClientLink not found.");
            Check(broken.LastSyncStatus == "Synchronization failed." && broken.LastError.Contains("242", StringComparison.Ordinal),
                "Seeded sync error was not persisted.");

            var marker = new TallyVoucherChangeMarker
            {
                Token = $"{companyKey}|746|241|34|26|0|0|1|12988|3000",
                LedgerCount = 241,
                GroupCount = 34,
                VoucherTypeCount = 26,
                GodownCount = 1,
                VoucherCount = 746,
                LastAlterId = 12988,
                LastMasterAlterId = 3000,
                HasReliableAlterId = true
            };

            var clearedRows = tallyRepo.ClearStaleSyncErrorWhenCurrent(clientId, companyKey, marker, 12988);
            Check(clearedRows == 1, $"Expected 1 cleared TallyClientLinks row, got {clearedRows}.");

            var recovered = tallyRepo.GetLinkForClient(clientId)
                ?? throw new InvalidOperationException("Updated TallyClientLink not found.");
            Check(string.IsNullOrEmpty(recovered.LastError) &&
                  recovered.LedgerCount == 241 &&
                  recovered.LastSyncStatus == "Tally authority current at ALTERID 12,988 (verified).",
                $"Stale sync error did not clear properly: Status='{recovered.LastSyncStatus}', Error='{recovered.LastError}', Ledgers={recovered.LedgerCount}.");

            var repeatRows = tallyRepo.ClearStaleSyncErrorWhenCurrent(clientId, companyKey, marker, 12988);
            Check(repeatRows == 0, $"Expected 0 rows touched when already current/clean, got {repeatRows}.");
        }
        finally
        {
            DeleteTempDb(dbPath);
        }
    }

    private static void TestConsolidatedWrapperParityAndTopBarUnclippedContracts()
    {
        var readMasterAuthority = typeof(TallyConsolidatedVoucherImportService).GetMethod(
            "ReadMasterAuthorityFromXml",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ReadMasterAuthorityFromXml method not found.");

        const string dirtyFirstXml =
            """
            <ENVELOPE>
              <LEDGER NAME="ABC Traders">
                <NAME>ABC Traders&#13;&#10;</NAME>
                <PARENT>Suspense A/c</PARENT>
                <MASTERID>202</MASTERID>
              </LEDGER>
              <LEDGER NAME="ABC Traders">
                <NAME>ABC Traders</NAME>
                <PARENT>Sundry Debtors</PARENT>
                <MASTERID>101</MASTERID>
              </LEDGER>
            </ENVELOPE>
            """;
        const string cleanFirstXml =
            """
            <ENVELOPE>
              <LEDGER NAME="ABC Traders">
                <NAME>ABC Traders</NAME>
                <PARENT>Sundry Debtors</PARENT>
                <MASTERID>101</MASTERID>
              </LEDGER>
              <LEDGER NAME="ABC Traders">
                <NAME>ABC Traders&#13;&#10;</NAME>
                <PARENT>Suspense A/c</PARENT>
                <MASTERID>202</MASTERID>
              </LEDGER>
            </ENVELOPE>
            """;

        foreach (var xml in new[] { dirtyFirstXml, cleanFirstXml })
        {
            var dict = (IReadOnlyDictionary<string, XElement>)(readMasterAuthority.Invoke(null, [xml, "<ENVELOPE/>"])
                ?? throw new InvalidOperationException("ReadMasterAuthorityFromXml returned null."));
            Check(dict.TryGetValue("LEDGER|ABC TRADERS", out var kept) &&
                  string.Equals(kept.Element("PARENT")?.Value.Trim(), "Sundry Debtors", StringComparison.OrdinalIgnoreCase),
                "Consolidated ReadMasterAuthorityFromXml must prefer clean Ledger over CR/LF duplicate.");
        }

        const string conflictingCleanXml =
            """
            <ENVELOPE>
              <LEDGER NAME="ABC Traders">
                <NAME>ABC Traders</NAME>
                <PARENT>Sundry Debtors</PARENT>
              </LEDGER>
              <LEDGER NAME="ABC Traders">
                <NAME>ABC Traders</NAME>
                <PARENT>Sundry Creditors</PARENT>
              </LEDGER>
            </ENVELOPE>
            """;
        var threwParentConflict = false;
        try
        {
            readMasterAuthority.Invoke(null, [conflictingCleanXml, "<ENVELOPE/>"]);
        }
        catch (TargetInvocationException ex) when (
            ex.InnerException is InvalidOperationException inner &&
            inner.Message.Contains("conflicting Master parents", StringComparison.Ordinal))
        {
            threwParentConflict = true;
        }
        Check(threwParentConflict, "Clean consolidated masters with conflicting parents must still throw.");

        const string liveMastersWithDirtyDup =
            """
            <AAHMASTEREXPORT>
              <RESPONSE>
                <LEDGER NAME="ABC Traders">
                  <NAME>ABC Traders&#13;&#10;</NAME>
                  <PARENT>Suspense A/c</PARENT>
                  <MASTERID>202</MASTERID>
                </LEDGER>
                <LEDGER NAME="ABC Traders">
                  <NAME>ABC Traders</NAME>
                  <PARENT>Sundry Debtors</PARENT>
                  <MASTERID>101</MASTERID>
                </LEDGER>
              </RESPONSE>
            </AAHMASTEREXPORT>
            """;
        var parsedMasters = TallyBranchConsolidationImportService.ReadLiveMasters(liveMastersWithDirtyDup);
        Check(parsedMasters.Count == 1 &&
              parsedMasters[0].TallyMasterId == "101" &&
              parsedMasters[0].Parent == "Sundry Debtors",
            "ReadLiveMasters must prefer clean Ledger MASTERID/Parent over trailing-newline duplicate.");

        const string conflictingCleanLiveMasters =
            """
            <AAHMASTEREXPORT>
              <RESPONSE>
                <LEDGER NAME="ABC Traders">
                  <NAME>ABC Traders</NAME>
                  <PARENT>Sundry Debtors</PARENT>
                  <MASTERID>101</MASTERID>
                </LEDGER>
                <LEDGER NAME="ABC Traders">
                  <NAME>ABC Traders</NAME>
                  <PARENT>Sundry Debtors</PARENT>
                  <MASTERID>999</MASTERID>
                </LEDGER>
              </RESPONSE>
            </AAHMASTEREXPORT>
            """;
        var threwIdentityConflict = false;
        try
        {
            TallyBranchConsolidationImportService.ReadLiveMasters(conflictingCleanLiveMasters);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("conflicting Master identities", StringComparison.Ordinal))
        {
            threwIdentityConflict = true;
        }
        Check(threwIdentityConflict, "Clean live masters with conflicting MASTERIDs must still throw.");

        var root = FindRepoRootForTallyTests();
        var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
        var dashboardCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml.cs"));
        var wrapperCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "TallyConsolidatedPreImportAuthorityWrapper.cs"));
        var mainVmCode = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MainWindowViewModel.cs"));
        var auditViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "AuditWorkspaceView.xaml"));

        Check(dashboardCode.Contains("Dispatcher.CheckAccess()", StringComparison.Ordinal) &&
              dashboardCode.Contains("Dispatcher.BeginInvoke(", StringComparison.Ordinal) &&
              dashboardCode.Contains("ScheduleRefreshInstalledTallyLogo", StringComparison.Ordinal),
            "DashboardView.xaml.cs must marshal SharedAuthorityChanged logo refreshes onto the Dispatcher.");
        Check(wrapperCode.Contains("LastMasterAlterId = liveMarker.LastMasterAlterId", StringComparison.Ordinal),
            "TallyConsolidatedPreImportAuthorityWrapper must forward LastMasterAlterId from liveMarker.");
        Check(mainVmCode.Contains("imported.CreatedGroups > 0 || imported.CreatedCashLedgers > 0 || imported.CreatedVoucherTypes > 0", StringComparison.Ordinal) &&
              mainVmCode.Contains("result.ImportedVouchers > 0 || result.CreatedMasters > 0", StringComparison.Ordinal) &&
              mainVmCode.Contains("FormatTallyConnectionBadge(", StringComparison.Ordinal),
            "MainWindowViewModel must refresh Tally coordinator after consolidated master creation and expose FormatTallyConnectionBadge.");
        Check(!auditViewXaml.Contains("Width=\"560\"", StringComparison.Ordinal) &&
              auditViewXaml.Contains("TextTrimming=\"CharacterEllipsis\"", StringComparison.Ordinal),
            "AuditWorkspaceView.xaml must use responsive top Tally column sizing and CharacterEllipsis trimming.");
    }

    private static void TestWorkspaceSelectorSettingsAndScannerAnimations()
    {
        var root = FindRepoRootForTallyTests();
        var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
        var selectorXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "WorkspaceSelectorView.xaml"));
        var selectorCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "WorkspaceSelectorView.xaml.cs"));
        var settingsXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SettingsView.xaml"));
        var settingsVmCode = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "SettingsViewModel.cs"));
        var settingKeysCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "ApplicationSettingKeys.cs"));
        var prefServiceCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "ApplicationPreferenceService.cs"));
        var netPrefCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "NetworkLocalPreferenceService.cs"));
        var mobileViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "MobileLinkView.xaml"));
        var mobileViewCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "MobileLinkView.xaml.cs"));
        var mobileVmCode = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MobileLinkViewModel.cs"));
        var motionCode = File.ReadAllText(Path.Combine(desktopDir, "Behaviors", "MotionBehaviors.cs"));
        var appearanceCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "AppearanceService.cs"));
        var serverStorageCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "ServerStorageService.cs"));

        Check(!selectorXaml.Contains("Width=\"1180\"", StringComparison.Ordinal) &&
              selectorXaml.Contains("MaxWidth=\"1140\"", StringComparison.Ordinal) &&
              (selectorXaml.Contains("Height=\"50\"", StringComparison.Ordinal) || selectorXaml.Contains("Height=\"46\"", StringComparison.Ordinal)) &&
              selectorXaml.Contains("AahBrandMarkTemplate", StringComparison.Ordinal) &&
              selectorXaml.Contains("MotionBehaviors.HoverLift", StringComparison.Ordinal) &&
              selectorXaml.Contains("MotionBehaviors.EntranceStaggerIndex", StringComparison.Ordinal) &&
              selectorXaml.Contains("ExitCompletely_Click", StringComparison.Ordinal) &&
              selectorCode.Contains("ExitCompletely_Click", StringComparison.Ordinal) &&
              selectorCode.Contains("app.CancelWorkspaceSelectorFromHost();", StringComparison.Ordinal),
            "WorkspaceSelectorView must use responsive Fluent hero layout, animations, Exit button, and close-to-tray contract.");

        var serverDistCount = (settingsXaml.Length - settingsXaml.Replace("ServerDistributionText", string.Empty, StringComparison.Ordinal).Length)
            / "ServerDistributionText".Length;
        Check(settingsXaml.Contains("x:Name=\"SettingsCategoryList\"", StringComparison.Ordinal) &&
              settingsXaml.Contains("ScannerAnimationStyleOptions", StringComparison.Ordinal) &&
              settingsXaml.Contains("CurrentAppVersion", StringComparison.Ordinal) &&
              settingsXaml.Contains("x:Name=\"MappingHeaderFieldsGrid\"", StringComparison.Ordinal) &&
              !settingsXaml.Contains("v4.0.0.485 Fix 94", StringComparison.Ordinal) &&
              serverDistCount == 1,
            "SettingsView.xaml must use left rail navigation, scanner animation switcher, live CurrentAppVersion, and no stale/duplicate blocks.");

        Check(settingKeysCode.Contains("ScannerAnimationStyle", StringComparison.Ordinal) &&
              prefServiceCode.Contains("event Action<string, string>? SettingChanged;", StringComparison.Ordinal) &&
              netPrefCode.Contains("ScannerAnimationStyle", StringComparison.Ordinal) &&
              settingsVmCode.Contains("\"Optic Laser\"", StringComparison.Ordinal) &&
              settingsVmCode.Contains("\"Neural Grid\"", StringComparison.Ordinal) &&
              settingsVmCode.Contains("\"Minimal Glass\"", StringComparison.Ordinal) &&
              settingsVmCode.Contains("\"Batch Rhythm\"", StringComparison.Ordinal),
            "Settings & preferences must expose all 4 switchable ScannerAnimationStyle modes with live SettingChanged notifications.");

        Check(mobileViewXaml.Contains("x:Name=\"ScannerOverlayCanvas\"", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("x:Name=\"AgentPhotoOverlayCanvas\"", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("x:Name=\"OcrScanProgressBar\"", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("ScannerAnimationStyle", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("MotionBehaviors.PulseBeacon", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("InQueueCount", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("ScanningCount", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("ReadyCount", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("ErrorCount", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("CompletedCount", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("IsNextInLine", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("Tag=\"QueueScannerCanvas\"", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("x:Name=\"InvoiceConfirmedOverlay\"", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("MappingTabScrollViewer_PreviewMouseWheel", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("VirtualizingPanel.ScrollUnit=\"Pixel\"", StringComparison.Ordinal) &&
              mobileViewXaml.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Auto\"", StringComparison.Ordinal) &&
              mobileViewCode.Contains("DrawScannerStyle", StringComparison.Ordinal) &&
              mobileViewCode.Contains("RenderQueueScannerCanvases", StringComparison.Ordinal) &&
              mobileViewCode.Contains("OnVmInvoiceConfirmed", StringComparison.Ordinal) &&
              mobileViewCode.Contains("MappingTabScrollViewer_PreviewMouseWheel", StringComparison.Ordinal) &&
              mobileVmCode.Contains("IsScannerProcessing", StringComparison.Ordinal) &&
              mobileVmCode.Contains("InvoiceConfirmed", StringComparison.Ordinal),
            "Desktop MobileLinkView must provide live 4-style scanner animations on both image & queue cards, KPI counts, Next-in-Line, green-tick confirmation transition, and smooth DataGrid scrolling.");

        Check(settingKeysCode.Contains("ButtonActionEffect", StringComparison.Ordinal) &&
              settingKeysCode.Contains("\"Text Scramble\"", StringComparison.Ordinal) &&
              settingsXaml.Contains("ButtonActionEffectOptions", StringComparison.Ordinal) &&
              netPrefCode.Contains("ButtonActionEffect", StringComparison.Ordinal) &&
              appearanceCode.Contains("ButtonActionEffect", StringComparison.Ordinal) &&
              motionCode.Contains("RunButtonActionEffect", StringComparison.Ordinal) &&
              motionCode.Contains("\"Text Scramble\"", StringComparison.Ordinal) &&
              motionCode.Contains("\"Icon Spin\"", StringComparison.Ordinal) &&
              motionCode.Contains("\"Pulse Ripple\"", StringComparison.Ordinal),
            "MotionBehaviors & Settings must expose switchable ButtonActionEffect modes with Text Scramble default and Icon Spin / Pulse Ripple / None options.");

        Check(serverStorageCode.Contains("CompareAndroidPackageVersions", StringComparison.Ordinal) &&
              serverStorageCode.Contains("sourceSidecarVersion", StringComparison.Ordinal) &&
              serverStorageCode.Contains("4.0.0.719-mobile48", StringComparison.Ordinal),
            "ServerStorageService must prefer matching/newer bundled signed AAHMobile.apk + .version sidecar.");

        var bundleDir = Path.Combine(root, "source-bundle", "components");
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(bundleDir, "MANIFEST.json")));
        var expectedSha = manifest.RootElement.GetProperty("sha256").GetString() ?? string.Empty;
        var expectedLen = manifest.RootElement.GetProperty("byte_length").GetInt32();
        var expectedFiles = manifest.RootElement.GetProperty("file_count").GetInt32();
        var parts = Directory.GetFiles(bundleDir, "part*.b64").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        var b64 = string.Concat(parts.Select(p => File.ReadAllText(p).Trim()));
        var zipBytes = Convert.FromBase64String(b64);
        Check(zipBytes.Length == expectedLen, $"Component bundle length mismatch: {zipBytes.Length} != {expectedLen}.");
        var actualSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zipBytes)).ToLowerInvariant();
        Check(string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase),
            $"Component bundle SHA256 mismatch: {actualSha} != {expectedSha}.");

        using var ms = new MemoryStream(zipBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        var entries = zip.Entries.Where(e => !e.FullName.EndsWith("/", StringComparison.Ordinal)).ToArray();
        Check(entries.Length == expectedFiles, $"Expected {expectedFiles} archived component files, found {entries.Length}.");

        string ReadZipText(string entryName)
        {
            var entry = entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(entryName, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Missing entry in component bundle: {entryName}");
            using var s = entry.Open();
            using var r = new StreamReader(s, System.Text.Encoding.UTF8);
            return r.ReadToEnd();
        }

        var prefsKt = ReadZipText("AAH/AndroidSource/AccountingAutomationHubAndroid/app/src/main/java/com/accountingautomationhub/android/AppPrefs.kt");
        var overlayKt = ReadZipText("AAH/AndroidSource/AccountingAutomationHubAndroid/app/src/main/java/com/accountingautomationhub/android/SmartDocumentOverlayView.kt");
        var scannerKt = ReadZipText("AAH/AndroidSource/AccountingAutomationHubAndroid/app/src/main/java/com/accountingautomationhub/android/SmartAutoScannerActivity.kt");
        var rendererKt = ReadZipText("AAH/AndroidSource/AccountingAutomationHubAndroid/app/src/main/java/com/accountingautomationhub/android/AahSectionRenderer.kt");
        var gradleKts = ReadZipText("AAH/AndroidSource/AccountingAutomationHubAndroid/app/build.gradle.kts");

        Check(prefsKt.Contains("smartScannerAnimationStyle", StringComparison.Ordinal) &&
              overlayKt.Contains("OPTIC_LASER", StringComparison.Ordinal) &&
              overlayKt.Contains("NEURAL_GRID", StringComparison.Ordinal) &&
              overlayKt.Contains("MINIMAL_GLASS", StringComparison.Ordinal) &&
              overlayKt.Contains("BATCH_RHYTHM", StringComparison.Ordinal) &&
              scannerKt.Contains("ShutterProgressRingView", StringComparison.Ordinal) &&
              rendererKt.Contains("Scanner Animation", StringComparison.Ordinal) &&
              gradleKts.Contains("4.0.0.719-mobile48", StringComparison.Ordinal),
            "Android source bundle must include all 4 animated scanner styles, ShutterProgressRingView, Settings switcher, and version 4.0.0.719-mobile48.");
    }

    private static void TestPurchaseSalesGstLedgerMappingAndViceVersa()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-gst-ledger-map-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            const string fy = "2025-26";
            const string clientGstin = "29ABCDE1234F1Z5";

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "MAP01",
                ClientName = "Ledger Mapping Test Traders",
                Gstin = clientGstin,
                Pan = "ABCDE1234F",
                FinancialYear = fy
            });

            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var mappingRepo = new SqliteGstAccountLedgerMappingRepository();
            mappingRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();

            // 1. Vice-versa ordering & live Tally match suggestion catalog tests
            IReadOnlyList<MasterRecord> catalogMasters =
            [
                new() { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "10" },
                new() { Name = "Sales Accounts", Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "11" },
                new() { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group", Source = "Live Tally", TallyMasterId = "12" },
                new() { Name = "Purchases @ 18% Tally", Parent = "Purchase Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "101" },
                new() { Name = "Local Purchase GST 18%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "102" },
                new() { Name = "OMS Interstate Purchase 18%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "103" },
                new() { Name = "Tally Sales 18%", Parent = "Sales Accounts", Type = "Ledger", Source = "Live Tally", TallyMasterId = "201" },
                new() { Name = "CGST", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "301" },
                new() { Name = "SGST", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "302" },
                new() { Name = "IGST", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "303" },
                new() { Name = "Input CGST @ 9%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Purchase sync", TallyMasterId = "" }
            ];

            // When current selection is AAH ("Purchase @ 18%"), strict vice-versa returns ONLY Tally candidates.
            var whenAah = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase,
                GstAccountLedgerRoles.Purchase,
                "18",
                GstAccountLedgerScopes.Any,
                GstLedgerVariants.Normal,
                "Purchase @ 18%",
                catalogMasters);
            Check(whenAah.Count > 0 && whenAah.All(c => c.IsLiveTally),
                "Strict vice-versa catalog must show ONLY Live Tally ledgers when current ledger is an AAH default.");

            // When current selection is Live Tally ("Purchases @ 18% Tally"), strict vice-versa returns ONLY AAH candidates (AAH Default first).
            var whenTally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase,
                GstAccountLedgerRoles.Purchase,
                "18",
                GstAccountLedgerScopes.Any,
                GstLedgerVariants.Normal,
                "Purchases @ 18% Tally",
                catalogMasters);
            Check(whenTally.Count > 0 &&
                  whenTally.All(c => !c.IsLiveTally) &&
                  whenTally[0].IsAahDefault &&
                  whenTally[0].Name == "Purchase @ 18%",
                "Strict vice-versa catalog must show ONLY AAH ledgers (with AAH default first) when current ledger is a Live Tally ledger.");

            // SuggestLiveTallyMatch: local vs interstate scope, ambiguous tie rejection, and Not-shown-in-2B isolation
            var suggestedLocal = GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                GstAccountLedgerModules.Purchase,
                GstAccountLedgerRoles.Purchase,
                "18",
                GstAccountLedgerScopes.Local,
                GstLedgerVariants.Normal,
                catalogMasters);
            Check(suggestedLocal?.Name == "Local Purchase GST 18%",
                $"Expected Local Tally suggestion 'Local Purchase GST 18%', got '{suggestedLocal?.Name}'.");

            var suggestedInterstate = GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                GstAccountLedgerModules.Purchase,
                GstAccountLedgerRoles.Purchase,
                "18",
                GstAccountLedgerScopes.Interstate,
                GstLedgerVariants.Normal,
                catalogMasters);
            Check(suggestedInterstate?.Name == "OMS Interstate Purchase 18%",
                $"Expected Interstate Tally suggestion 'OMS Interstate Purchase 18%', got '{suggestedInterstate?.Name}'.");

            var suggestedNotIn2B = GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                GstAccountLedgerModules.Purchase,
                GstAccountLedgerRoles.Cgst,
                "9",
                GstAccountLedgerScopes.Any,
                GstLedgerVariants.NotShownIn2B,
                catalogMasters);
            Check(suggestedNotIn2B is null,
                $"NotShownIn2B slot must not auto-suggest ordinary Tally CGST ledger '{suggestedNotIn2B?.Name}'.");

            IReadOnlyList<MasterRecord> tiedMasters =
            [
                new() { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group", Source = "Live Tally", TallyMasterId = "12" },
                new() { Name = "CGST @ 9% A", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "401" },
                new() { Name = "CGST @ 9% B", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "402" }
            ];
            Check(GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "9",
                      GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, tiedMasters) is null,
                "Ambiguous equal-score Tally tax candidates must return null instead of guessing.");

            // 1b. Previous FY carry-forward & Local / Unbound book Tally ledger recognition (Balaji Trading Co names)
            IReadOnlyList<MasterRecord> carryAndBookMasters =
            [
                new() { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Purchase @0%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Igst Purchase @5%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Igst Input @5%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "CGST Input @ 2.5%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Central Tax", Parent = "Duties & Taxes", Type = "Ledger", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "State Tax", Parent = "Duties & Taxes", Type = "Ledger", Source = "Local / Unbound", TallyMasterId = "" }
            ];
            Check(carryAndBookMasters.Where(m => m.Type == "Ledger").All(GstAccountLedgerCatalog.IsTallyMaster),
                "All Previous FY carry-forward and Local / Unbound ledgers must be recognized as Tally masters.");
            Check(GstAccountLedgerCatalog.IsLiveTallyLedger("Purchase @0%", carryAndBookMasters) &&
                  GstAccountLedgerCatalog.IsLiveTallyLedger("State Tax", carryAndBookMasters),
                "IsLiveTallyLedger must recognize carried-forward and book Tally ledgers.");
            Check(GstAccountLedgerCatalog.ResolveTallySourceLabel("Purchase @0%", carryAndBookMasters) == "Prev FY Tally" &&
                  GstAccountLedgerCatalog.ResolveTallySourceLabel("Igst Purchase @5%", carryAndBookMasters) == "Prev FY Tally" &&
                  GstAccountLedgerCatalog.ResolveTallySourceLabel("Igst Input @5%", carryAndBookMasters) == "Prev FY Tally" &&
                  GstAccountLedgerCatalog.ResolveTallySourceLabel("CGST Input @ 2.5%", carryAndBookMasters) == "Prev FY Tally" &&
                  GstAccountLedgerCatalog.ResolveTallySourceLabel("Central Tax", carryAndBookMasters) == "Prev FY Tally" &&
                  GstAccountLedgerCatalog.ResolveTallySourceLabel("State Tax", carryAndBookMasters) == "Tally Book",
                "ResolveTallySourceLabel must distinguish 'Prev FY Tally' and 'Tally Book'.");
            Check(GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "0",
                      GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, carryAndBookMasters)?.Name == "Purchase @0%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "5",
                      GstAccountLedgerScopes.Interstate, GstLedgerVariants.Normal, carryAndBookMasters)?.Name == "Igst Purchase @5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Igst, "5",
                      GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, carryAndBookMasters)?.Name == "Igst Input @5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "2.5",
                      GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, carryAndBookMasters)?.Name == "CGST Input @ 2.5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, GstAccountLedgerRateKeys.All,
                      GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, carryAndBookMasters)?.Name == "Central Tax" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(
                      GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, GstAccountLedgerRateKeys.All,
                      GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, carryAndBookMasters)?.Name == "State Tax",
                "SuggestLiveTallyMatch must match carried-forward and book Tally ledgers for Purchase/IGST/CGST/SGST slots.");

            // 1c. Balaji Trading Co 26-27: Live Tally bound ledgers supersede stale Previous FY carry-forward,
            // exclude Indirect Expenses, distinguish exact spacing ("Purchase @5%" vs "Purchase @ 5%"), strictly separate vice-versa dropdowns,
            // and strictly isolate IGST / CGST / SGST dropdowns (no Output, Refundable, VAT, CST, or cross-tax clutter).
            const string balajiCompany = "Balaji Trading Co 26-27";
            IReadOnlyList<MasterRecord> balajiMixedMasters =
            [
                new() { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "10" },
                new() { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "12" },
                new() { Name = "Indirect Expenses", Parent = "Primary", Type = "Group", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "13" },
                new() { Name = "Purchase @0%", Parent = "Purchase Accounts", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "611" },
                new() { Name = "Purchase @5%", Parent = "Purchase Accounts", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "613" },
                new() { Name = "Credit Note", Parent = "Purchase Accounts", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "648" },
                new() { Name = "Igst Purchase@5%", Parent = "Purchase Accounts", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "670" },
                new() { Name = "Purchase @18%", Parent = "Purchase Accounts", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "620" },
                new() { Name = "Igst Input@5%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "671" },
                new() { Name = "Cgst Input@2.5%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "614" },
                new() { Name = "Cgst Input @9%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "621" },
                new() { Name = "Sgst Input@2.5%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "615" },
                new() { Name = "Sgst Input @9%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "622" },
                new() { Name = "Output CGST @ 9%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "690" },
                new() { Name = "CGST Refundable", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "691" },
                new() { Name = "GST Paid", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "692" },
                new() { Name = "Input VAT 14.5%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "693" },
                new() { Name = "C S T PaidTax@2%", Parent = "Duties & Taxes", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "694" },
                new() { Name = "Round Off", Parent = "Indirect Expenses", Type = "Ledger", Company = balajiCompany, Source = "Live Tally", TallyMasterId = "617" },
                // Stale Previous FY carry-forward ledgers (must be ignored once Live Tally ledgers are bound)
                new() { Name = "Purchase @ 12%", Parent = "Purchase Accounts", Type = "Ledger", Company = "Balaji Trading Co", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Central Tax", Parent = "Duties & Taxes", Type = "Ledger", Company = "Balaji Trading Co", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Professional Tax", Parent = "Indirect Expenses", Type = "Ledger", Company = "Balaji Trading Co", Source = "Previous FY carry-forward", TallyMasterId = "" },
                new() { Name = "Salary Expenses", Parent = "Indirect Expenses", Type = "Ledger", Company = "Balaji Trading Co", Source = "Previous FY carry-forward", TallyMasterId = "" },
                // Genuine AAH local ledgers
                new() { Name = "Purchase @ 5%", Parent = "Purchase Accounts", Type = "Ledger", Company = "Balaji Trading Co", Source = "Purchase sync", TallyMasterId = "" },
                new() { Name = "Exempted Purchase", Parent = "Purchase Accounts", Type = "Ledger", Company = "Balaji Trading Co", Source = "Purchase sync", TallyMasterId = "" },
                new() { Name = "Input CGST @ 2.5%", Parent = "Duties & Taxes", Type = "Ledger", Company = "Balaji Trading Co", Source = "Purchase sync", TallyMasterId = "" },
                new() { Name = "Input CGST @ 9%", Parent = "Duties & Taxes", Type = "Ledger", Company = "Balaji Trading Co", Source = "Purchase sync", TallyMasterId = "" },
                new() { Name = "Input SGST @ 2.5%", Parent = "Duties & Taxes", Type = "Ledger", Company = "Balaji Trading Co", Source = "Purchase sync", TallyMasterId = "" },
                new() { Name = "Input IGST @ 5%", Parent = "Duties & Taxes", Type = "Ledger", Company = "Balaji Trading Co", Source = "Purchase sync", TallyMasterId = "" }
            ];

            Check(!GstAccountLedgerCatalog.IsLiveTallyLedger("Purchase @ 5%", balajiMixedMasters, balajiCompany) &&
                  GstAccountLedgerCatalog.IsLiveTallyLedger("Purchase @5%", balajiMixedMasters, balajiCompany),
                "Exact name distinction must keep AAH 'Purchase @ 5%' distinct from Live Tally 'Purchase @5%'.");

            var balajiWhenAah = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "5",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Purchase @ 5%", balajiMixedMasters, balajiCompany);
            Check(balajiWhenAah.Count == 5 &&
                  balajiWhenAah.All(c => c.IsLiveTally) &&
                  balajiWhenAah[0].Name == "Purchase @5%" &&
                  !balajiWhenAah.Any(c => c.Name is "Purchase @ 5%" or "Exempted Purchase" or "Purchase @ 12%" or "Round Off" or "Professional Tax" or "Salary Expenses"),
                $"When current is AAH 'Purchase @ 5%', dropdown must show ONLY Live Tally Purchase ledgers (got: [{string.Join(", ", balajiWhenAah.Select(x => x.Name))}]).");

            var balajiWhenTally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "5",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Purchase @5%", balajiMixedMasters, balajiCompany);
            Check(balajiWhenTally.Count >= 1 &&
                  balajiWhenTally.All(c => !c.IsLiveTally) &&
                  balajiWhenTally[0].Name == "Purchase @ 5%" &&
                  balajiWhenTally[0].IsAahDefault &&
                  !balajiWhenTally.Any(c => c.Name is "Purchase @5%" or "Purchase @ 12%" or "Round Off" or "Salary Expenses"),
                $"When current is Live Tally 'Purchase @5%', dropdown must show ONLY AAH ledgers (got: [{string.Join(", ", balajiWhenTally.Select(x => x.Name))}]).");

            // Purchase & RCM Grid dropdown (GetOptionsForGrid) and RCM Mapping dropdown (GetViceVersaCandidates with Rcm variant)
            // MUST allow Indirect Expenses (e.g. Round Off, Freight, Professional Fees) while keeping Purchase Accounts first and preserving SuggestLiveTallyMatch!
            var gridPurchase = GstAccountLedgerCatalog.GetOptionsForGrid(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, balajiMixedMasters, null, balajiCompany);
            Check(gridPurchase.Any(c => c.Name == "Round Off") &&
                  gridPurchase.Any(c => c.Name == "Purchase @5%") &&
                  Array.FindIndex(gridPurchase.ToArray(), c => c.Name == "Purchase @5%") < Array.FindIndex(gridPurchase.ToArray(), c => c.Name == "Round Off"),
                "Purchase & RCM grid dropdown must include Indirect Expenses ledgers ranked after Purchase Accounts.");

            var rcmCandidates = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, GstAccountLedgerRateKeys.All,
                GstAccountLedgerScopes.Any, GstLedgerVariants.Rcm, string.Empty, balajiMixedMasters, balajiCompany);
            Check(rcmCandidates.Any(c => c.Name == "Round Off") && rcmCandidates.Any(c => c.Name == "Purchase @5%"),
                "RCM ledger mapping dropdown must include Indirect Expenses ledgers.");

            // Strict per-tax-head isolation in vice-versa & grid dropdowns (CGST/SGST/IGST)
            var cgst25Tally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "2.5",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input CGST @ 2.5%", balajiMixedMasters, balajiCompany);
            Check(cgst25Tally.Select(c => c.Name).SequenceEqual(["Cgst Input@2.5%", "Cgst Input @9%"]),
                $"CGST 2.5% Tally dropdown must contain ONLY Input CGST ledgers with 2.5% first (got: [{string.Join(", ", cgst25Tally.Select(x => x.Name))}]).");

            var cgst9Tally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "9",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input CGST @ 9%", balajiMixedMasters, balajiCompany);
            Check(cgst9Tally.Select(c => c.Name).SequenceEqual(["Cgst Input @9%", "Cgst Input@2.5%"]),
                $"CGST 9% Tally dropdown must contain ONLY Input CGST ledgers with 9% first (got: [{string.Join(", ", cgst9Tally.Select(x => x.Name))}]).");

            var sgst25Tally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, "2.5",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input SGST @ 2.5%", balajiMixedMasters, balajiCompany);
            Check(sgst25Tally.Select(c => c.Name).SequenceEqual(["Sgst Input@2.5%", "Sgst Input @9%"]),
                $"SGST 2.5% Tally dropdown must contain ONLY Input SGST ledgers with 2.5% first (got: [{string.Join(", ", sgst25Tally.Select(x => x.Name))}]).");

            var igst5Tally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Igst, "5",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input IGST @ 5%", balajiMixedMasters, balajiCompany);
            Check(igst5Tally.Select(c => c.Name).SequenceEqual(["Igst Input@5%"]),
                $"IGST 5% Tally dropdown must contain ONLY Input IGST ledgers (got: [{string.Join(", ", igst5Tally.Select(x => x.Name))}]).");

            var cgstWhenTally = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "2.5",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Cgst Input@2.5%", balajiMixedMasters, balajiCompany);
            Check(cgstWhenTally.Select(c => c.Name).SequenceEqual(["Input CGST @ 2.5%", "Input CGST @ 9%"]),
                $"When current is Live Tally CGST, dropdown must show ONLY AAH CGST ledgers (got: [{string.Join(", ", cgstWhenTally.Select(x => x.Name))}]).");

            var gridCgst = GstAccountLedgerCatalog.GetOptionsForGrid(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, balajiMixedMasters, null, balajiCompany);
            var gridSgst = GstAccountLedgerCatalog.GetOptionsForGrid(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, balajiMixedMasters, null, balajiCompany);
            var gridIgst = GstAccountLedgerCatalog.GetOptionsForGrid(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Igst, balajiMixedMasters, null, balajiCompany);
            Check(gridCgst.Count == 4 && gridCgst.All(c => c.Name.Contains("CGST", StringComparison.OrdinalIgnoreCase) && !c.Name.Contains("Output", StringComparison.OrdinalIgnoreCase) && !c.Name.Contains("Refund", StringComparison.OrdinalIgnoreCase)) &&
                  gridSgst.Count == 3 && gridSgst.All(c => c.Name.Contains("SGST", StringComparison.OrdinalIgnoreCase)) &&
                  gridIgst.Count == 2 && gridIgst.All(c => c.Name.Contains("IGST", StringComparison.OrdinalIgnoreCase)),
                $"Inline Purchase grid tax dropdowns must isolate CGST/SGST/IGST strictly (CGST={gridCgst.Count}, SGST={gridSgst.Count}, IGST={gridIgst.Count}).");

            Check(GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name != "Credit Note",
                "SuggestLiveTallyMatch must never auto-suggest 'Credit Note' as the common Purchase ledger.");

            Check(GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "0", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Purchase @0%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "5", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Purchase @5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "5", GstAccountLedgerScopes.Interstate, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Igst Purchase@5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "18", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Purchase @18%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Igst, "5", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Igst Input@5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "2.5", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Cgst Input@2.5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "9", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Cgst Input @9%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, "2.5", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Sgst Input@2.5%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, "9", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, balajiMixedMasters, balajiCompany)?.Name == "Sgst Input @9%",
                "SuggestLiveTallyMatch failed to match Balaji Trading Co 26-27 Live Tally ledgers cleanly.");

            // 1d. Extended Tally naming patterns: C-GST / S-GST / I-GST, 20%/40% slab, Cgst Reverse (RCM only), full-slab half-tax naming, Refundable exclusion
            IReadOnlyList<MasterRecord> extendedTaxMasters =
            [
                new() { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group", Source = "Live Tally", TallyMasterId = "12" },
                new() { Name = "C-GST", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "701" },
                new() { Name = "S-GST", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "702" },
                new() { Name = "I-GST", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "703" },
                new() { Name = "CGST Input @ 20%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "704" },
                new() { Name = "Cgst Reverse", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "705" },
                new() { Name = "Input CGST @ 18%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "706" },
                new() { Name = "CGST Refundable", Parent = "Duties & Taxes", Type = "Ledger", Source = "Live Tally", TallyMasterId = "707" }
            ];
            Check(GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, extendedTaxMasters)?.Name == "C-GST" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, extendedTaxMasters)?.Name == "S-GST" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Igst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, extendedTaxMasters)?.Name == "I-GST" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "20", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, extendedTaxMasters)?.Name == "CGST Input @ 20%" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Rcm, extendedTaxMasters)?.Name == "Cgst Reverse" &&
                  GstAccountLedgerCatalog.SuggestLiveTallyMatch(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "9", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, extendedTaxMasters)?.Name == "Input CGST @ 18%",
                "Extended Tally tax matching (C-GST/S-GST/I-GST, 20% half-rate, Cgst Reverse RCM, 18% slab-labeled 9% CGST) failed.");
            var normalExtendedCgst = GstAccountLedgerCatalog.GetViceVersaCandidates(
                GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "9",
                GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input CGST @ 9%", extendedTaxMasters);
            Check(!normalExtendedCgst.Any(c => c.Name is "CGST Refundable" or "Cgst Reverse"),
                "CGST Refundable and Cgst Reverse must not appear in Normal CGST Tally dropdown.");

            // 2. Repository round-trip & split/common resolution tests
            var purchaseProfile = new GstAccountLedgerMappingProfile(
                GstAccountLedgerModules.Purchase,
                new GstAccountLedgerMappingSettings(
                    SplitLocalInterstate: true,
                    UseCommonBusinessLedger: false,
                    UseCommonTaxLedgers: true),
                [
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "18", GstAccountLedgerScopes.Local, GstLedgerVariants.Normal, "Local Purchase GST 18%", "102", "Live Tally"),
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "18", GstAccountLedgerScopes.Interstate, GstLedgerVariants.Normal, "OMS Interstate Purchase 18%", "103", "Live Tally"),
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Igst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "IGST", "303", "Live Tally"),
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "CGST", "301", "Live Tally"),
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "SGST", "302", "Live Tally")
                ]);
            mappingRepo.SaveProfile(client.Id, fy, purchaseProfile);
            var reloadedProfile = mappingRepo.GetProfile(client.Id, fy, GstAccountLedgerModules.Purchase);
            Check(reloadedProfile.Settings.SplitLocalInterstate &&
                  !reloadedProfile.Settings.UseCommonBusinessLedger &&
                  reloadedProfile.Settings.UseCommonTaxLedgers &&
                  reloadedProfile.Rules.Count == 5,
                "Purchase ledger mapping profile did not round-trip settings and rules accurately.");

            // Business rule falls back from NotShownIn2B/RCM to Normal, while tax rules remain strictly isolated per variant.
            Check(reloadedProfile.ResolvePurchaseBusinessLedger(18m, 0m, GstLedgerVariants.NotShownIn2B, isInterstate: false) == "Local Purchase GST 18%" &&
                  reloadedProfile.ResolvePurchaseBusinessLedger(18m, 180m, GstLedgerVariants.Rcm, isInterstate: true) == "OMS Interstate Purchase 18%" &&
                  reloadedProfile.ResolvePurchaseTaxLedger("CGST", 18m, GstLedgerVariants.Normal) == "CGST" &&
                  reloadedProfile.ResolvePurchaseTaxLedger("CGST", 5m, GstLedgerVariants.Normal) == "CGST" &&
                  reloadedProfile.ResolvePurchaseTaxLedger("CGST", 18m, GstLedgerVariants.NotShownIn2B) is null &&
                  reloadedProfile.ResolvePurchaseTaxLedger("CGST", 18m, GstLedgerVariants.Rcm) is null,
                "Purchase business fallback or tax variant isolation behaved incorrectly.");

            // Common business ledger check
            var commonBizProfile = new GstAccountLedgerMappingProfile(
                GstAccountLedgerModules.Purchase,
                new GstAccountLedgerMappingSettings(UseCommonBusinessLedger: true),
                [new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Purchases @ 18% Tally", "101", "Live Tally")]);
            Check(commonBizProfile.ResolvePurchaseBusinessLedger(5m, 0m) == "Purchases @ 18% Tally" &&
                  commonBizProfile.ResolvePurchaseBusinessLedger(28m, 280m) == "Purchases @ 18% Tally",
                "UseCommonBusinessLedger did not resolve ALL rule across different slabs.");

            // 3. Purchase persistence, reimport retention, Cost/2B guards, and bulk revert to AAH
            var importMonth = new DateTime(2025, 5, 1);
            PurchaseAutoImportResult BuildPurchaseBatch(string fingerprint) => new()
            {
                ClientGstin = clientGstin,
                FinancialYear = fy,
                CompanyName = client.ClientName,
                SourceFingerprint = fingerprint,
                Verification = new PurchaseSourceVerification
                {
                    TwoA = new PurchaseFormVerification { Form = "2A" },
                    TwoB = new PurchaseFormVerification { Form = "2B" }
                },
                SourceManifest = [],
                Issues = [],
                Warnings = [],
                Summary = new(),
                Records =
                [
                    new PurchaseImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        Destination = "Purchase",
                        ReconciliationStatus = "Matched",
                        GstApplicability = PurchaseTreatmentPolicy.ShownInTwoB,
                        SupplierGstin = "29SUPPL1234F1Z5",
                        SupplierName = "Local Vendor",
                        DocumentNumber = "PUR-LOC-1",
                        DocumentDate = new DateTime(2025, 5, 10),
                        GstDate = new DateTime(2025, 5, 10),
                        Rate = 18m,
                        TaxableValue = 1000m,
                        Cgst = 90m,
                        Sgst = 90m,
                        DocumentValue = 1180m,
                        Source2AFile = "2a.json",
                        Source2BFile = "2b.json"
                    },
                    new PurchaseImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        Destination = "Purchase",
                        ReconciliationStatus = "Matched",
                        GstApplicability = PurchaseTreatmentPolicy.GstIncludedInCost,
                        SupplierGstin = "29COSTV1234F1Z5",
                        SupplierName = "Cafe Vendor",
                        DocumentNumber = "PUR-COST-1",
                        DocumentDate = new DateTime(2025, 5, 11),
                        GstDate = new DateTime(2025, 5, 11),
                        Rate = 18m,
                        TaxableValue = 500m,
                        Cgst = 45m,
                        Sgst = 45m,
                        DocumentValue = 590m,
                        PurchaseLedger = "Tea & Refreshments",
                        Source2AFile = "2a.json",
                        Source2BFile = "2b.json"
                    },
                    new PurchaseImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        Destination = "2B Only",
                        ReconciliationStatus = "2B Only",
                        GstApplicability = PurchaseTreatmentPolicy.NotIncludedInPurchase,
                        SupplierGstin = "29TWOBV1234F1Z5",
                        SupplierName = "TwoB Vendor",
                        DocumentNumber = "PUR-2B-1",
                        DocumentDate = new DateTime(2025, 5, 12),
                        GstDate = new DateTime(2025, 5, 12),
                        Rate = 18m,
                        TaxableValue = 300m,
                        Cgst = 27m,
                        Sgst = 27m,
                        DocumentValue = 354m,
                        Source2BFile = "2b.json"
                    }
                ]
            };

            purchaseRepo.ReplaceAutomaticImportMonth(client.Id, fy, BuildPurchaseBatch("P-FP-1"), importMonth);
            purchaseRepo.ReplaceAutomaticImportMonth(client.Id, fy, BuildPurchaseBatch("P-FP-2"), importMonth);

            purchaseRepo.SaveManualImport(client.Id, fy, new PurchaseManualImportResult
            {
                SourcePath = @"C:\temp\manual-pur.xlsx",
                PurchaseRows = 1,
                Records =
                [
                    new PurchaseImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        ImportMode = "Manual Import",
                        Destination = "Purchase",
                        ReconciliationStatus = "Manual Purchase Register - Books",
                        SupplierGstin = "27MANUL1234F1Z5",
                        SupplierName = "Interstate Manual Vendor",
                        DocumentNumber = "MAN-PUR-1",
                        DocumentDate = new DateTime(2025, 5, 13),
                        GstDate = new DateTime(2025, 5, 13),
                        Rate = 18m,
                        TaxableValue = 500m,
                        Igst = 90m,
                        DocumentValue = 590m
                    }
                ]
            }, replaceExisting: false);

            var savedPurchases = purchaseRepo.GetRecords(client.Id, fy);
            var purLocal = savedPurchases.Single(r => r.DocumentNumber == "PUR-LOC-1");
            var purCost = savedPurchases.Single(r => r.DocumentNumber == "PUR-COST-1");
            var purTwoB = savedPurchases.Single(r => r.DocumentNumber == "PUR-2B-1");
            var purManual = savedPurchases.Single(r => r.DocumentNumber == "MAN-PUR-1");

            Check(purLocal.PurchaseLedger == "Local Purchase GST 18%" && purLocal.CgstLedger == "CGST" && purLocal.SgstLedger == "SGST",
                $"Normal Purchase did not retain mapped Tally ledgers after reimport: '{purLocal.PurchaseLedger}' / '{purLocal.CgstLedger}' / '{purLocal.SgstLedger}'.");
            Check(purManual.PurchaseLedger == "OMS Interstate Purchase 18%" && purManual.IgstLedger == "IGST",
                $"Manual Purchase did not receive mapped interstate Tally ledgers: '{purManual.PurchaseLedger}' / '{purManual.IgstLedger}'.");
            Check(purCost.PurchaseLedger == "Tea & Refreshments" && string.IsNullOrEmpty(purCost.CgstLedger) && string.IsNullOrEmpty(purCost.SgstLedger),
                $"GST included in cost row must keep Indirect Expense ledger and blank GST ledgers (got Dest='{purCost.Destination}', App='{purCost.GstApplicability}', Ledger='{purCost.PurchaseLedger}', IgstL='{purCost.IgstLedger}', CgstL='{purCost.CgstLedger}', SgstL='{purCost.SgstLedger}').");
            Check(purTwoB.Destination == "2B Only" && string.IsNullOrEmpty(purTwoB.PurchaseLedger) && string.IsNullOrEmpty(purTwoB.CgstLedger),
                "Unpromoted 2B Only row must remain empty and unposted.");

            // Vice-versa bulk flip back to AAH defaults on active rows must NOT disturb Cost / 2B Only
            var revertPurchaseToAah = new GstAccountLedgerMappingProfile(
                GstAccountLedgerModules.Purchase,
                new GstAccountLedgerMappingSettings(),
                [
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "18", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Purchase @ 18%"),
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Cgst, "9", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input CGST @ 9%"),
                    new(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Sgst, "9", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Input SGST @ 9%")
                ]);
            foreach (var r in new[] { purLocal, purCost, purTwoB })
                PurchaseTreatmentPolicy.ApplyAccountingShape(r, revertPurchaseToAah, forceReplaceMappedLedgers: true);
            Check(purLocal.PurchaseLedger == "Purchase @ 18%" && purLocal.CgstLedger == "Input CGST @ 9%" && purLocal.SgstLedger == "Input SGST @ 9%",
                $"Vice-versa force flip back to AAH failed: '{purLocal.PurchaseLedger}' / '{purLocal.CgstLedger}'.");
            Check(purCost.PurchaseLedger == "Tea & Refreshments" && string.IsNullOrEmpty(purCost.CgstLedger) &&
                  purTwoB.Destination == "2B Only" && string.IsNullOrEmpty(purTwoB.PurchaseLedger),
                "Bulk ApplyAccountingShape violated Cost or 2B-only safety guard.");

            // Re-apply Tally profile before UpdateRecords + Sales/Journal/MasterSync end-to-end verification
            PurchaseTreatmentPolicy.ApplyAccountingShape(purLocal, purchaseProfile, forceReplaceMappedLedgers: true);
            Check(purchaseRepo.UpdateRecords(client.Id, [purLocal, purManual]) == 2,
                "UpdateRecords failed for combined auto + manual Purchase records.");

            // 4. Sales mapping profile, manual/auto persistence & Tally Voucher XML protection
            var salesProfile = new GstAccountLedgerMappingProfile(
                GstAccountLedgerModules.Sales,
                new GstAccountLedgerMappingSettings(UseCommonTaxLedgers: true),
                [
                    new(GstAccountLedgerModules.Sales, GstAccountLedgerRoles.Sales, "18", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "Tally Sales 18%", "201", "Live Tally"),
                    new(GstAccountLedgerModules.Sales, GstAccountLedgerRoles.Igst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "IGST", "303", "Live Tally"),
                    new(GstAccountLedgerModules.Sales, GstAccountLedgerRoles.Cgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "CGST", "301", "Live Tally"),
                    new(GstAccountLedgerModules.Sales, GstAccountLedgerRoles.Sgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal, "SGST", "302", "Live Tally")
                ]);
            mappingRepo.SaveProfile(client.Id, fy, salesProfile);

            salesRepo.ReplaceAutomaticImportMonth(client.Id, fy, new SalesAutoImportResult
            {
                ClientGstin = clientGstin,
                FinancialYear = fy,
                CompanyName = client.ClientName,
                SourceFingerprint = "S-FP-1",
                Records =
                [
                    new SalesImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        Destination = "Sales",
                        CustomerGstin = "29CUSTM1234F1Z5",
                        CustomerName = "Customer Alpha",
                        DocumentNumber = "SAL-1",
                        DocumentDate = new DateTime(2025, 5, 15),
                        GstDate = new DateTime(2025, 5, 15),
                        Rate = 18m,
                        TaxableValue = 2000m,
                        Cgst = 180m,
                        Sgst = 180m,
                        DocumentValue = 2360m,
                        AccountingAmount = 2000m
                    },
                    new SalesImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        Destination = "Sales",
                        SourceOrigin = "Tally Voucher XML",
                        CustomerGstin = "29CUSTM1234F1Z5",
                        CustomerName = "Customer Alpha",
                        DocumentNumber = "SAL-XML-1",
                        DocumentDate = new DateTime(2025, 5, 16),
                        GstDate = new DateTime(2025, 5, 16),
                        Rate = 18m,
                        TaxableValue = 100m,
                        Igst = 18m,
                        DocumentValue = 118m,
                        AccountingAmount = 100m,
                        SalesLedger = "Original XML Sales",
                        IgstLedger = "Original XML IGST"
                    }
                ]
            }, importMonth);

            salesRepo.SaveManualImport(client.Id, fy, new SalesManualImportResult
            {
                SourcePath = @"C:\temp\manual-sal.xlsx",
                SalesRows = 1,
                Records =
                [
                    new SalesImportRecord
                    {
                        ClientGstin = clientGstin,
                        CompanyName = client.ClientName,
                        ImportMode = "Manual Import",
                        Destination = "Sales",
                        CustomerGstin = "29CUSTM1234F1Z5",
                        CustomerName = "Customer Alpha",
                        DocumentNumber = "MAN-SAL-1",
                        DocumentDate = new DateTime(2025, 5, 18),
                        GstDate = new DateTime(2025, 5, 18),
                        Rate = 18m,
                        TaxableValue = 1000m,
                        Cgst = 90m,
                        Sgst = 90m,
                        DocumentValue = 1180m,
                        AccountingAmount = 1000m
                    }
                ]
            }, replaceExisting: false);

            var savedSales = salesRepo.GetRecords(client.Id, fy);
            var autoSale = savedSales.Single(r => r.DocumentNumber == "SAL-1");
            var xmlSale = savedSales.Single(r => r.DocumentNumber == "SAL-XML-1");
            var manualSale = savedSales.Single(r => r.DocumentNumber == "MAN-SAL-1");
            Check(autoSale.SalesLedger == "Tally Sales 18%" && autoSale.CgstLedger == "CGST" && autoSale.SgstLedger == "SGST",
                $"Automatic Sales did not receive mapped Tally ledgers: '{autoSale.SalesLedger}' / '{autoSale.CgstLedger}'.");
            Check(manualSale.SalesLedger == "Tally Sales 18%" && manualSale.CgstLedger == "CGST" && manualSale.SgstLedger == "SGST",
                "Manual Sales did not receive mapped Tally ledgers.");
            Check(xmlSale.SalesLedger == "Original XML Sales" && xmlSale.IgstLedger == "Original XML IGST",
                "Tally Voucher XML row was unexpectedly overwritten on import.");

            // May 2025 combines Auto Sales (SAL-1: CGST/SGST=180), XML Sales (SAL-XML-1: IGST=18),
            // and Manual Sales (MAN-SAL-1: CGST/SGST=90) against PUR-LOC-1 (CGST/SGST=90) & MAN-PUR-1 (IGST=90):
            // Shared Tally CGST/SGST ledgers net cleanly: (180 + 90) - 90 = 180 Dr.
            var journalService = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var generatedCount = journalService.Generate(client.Id, fy);
            Check(generatedCount == 1, $"Expected 1 monthly GST journal voucher for May 2025, generated {generatedCount}.");
            var voucher = journalRepo.GetVouchers(client.Id, fy).Single();
            var totalDr = voucher.Lines.Sum(l => l.DebitAmount);
            var totalCr = voucher.Lines.Sum(l => l.CreditAmount);
            Check(totalDr > 0m && totalDr == totalCr,
                $"GST Journal voucher out of balance: Dr={totalDr}, Cr={totalCr}.");

            var cgstLines = voucher.Lines.Where(l => l.LedgerName.Equals("CGST", StringComparison.OrdinalIgnoreCase)).ToArray();
            var sgstLines = voucher.Lines.Where(l => l.LedgerName.Equals("SGST", StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(cgstLines.Length == 1 && cgstLines[0].DrCr == "Dr" && cgstLines[0].Amount == 180m &&
                  sgstLines.Length == 1 && sgstLines[0].DrCr == "Dr" && sgstLines[0].Amount == 180m,
                $"Shared Tally CGST/SGST ledgers were not netted cleanly (270 - 90 = 180 Dr): CGST=[{string.Join(", ", cgstLines.Select(l => l.DrCr + ":" + l.Amount))}].");

            // 6. MasterSynchronizationService: preserve Live Tally MASTERID, protect user-edited, archive obsolete auto slot ledgers
            masterRepo.Upsert(client.Id, fy,
            [
                new MasterRecord { Name = "Purchase Accounts", Parent = "Primary", Type = "Group", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "10" },
                new MasterRecord { Name = "Sales Accounts", Parent = "Primary", Type = "Group", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "11" },
                new MasterRecord { Name = "Duties & Taxes", Parent = "Current Liabilities", Type = "Group", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "12" },
                new MasterRecord { Name = "Local Purchase GST 18%", Parent = "Purchase Accounts", Type = "Ledger", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "102" },
                new MasterRecord { Name = "OMS Interstate Purchase 18%", Parent = "Purchase Accounts", Type = "Ledger", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "103" },
                new MasterRecord { Name = "Tally Sales 18%", Parent = "Sales Accounts", Type = "Ledger", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "201" },
                new MasterRecord { Name = "CGST", Parent = "Duties & Taxes", Type = "Ledger", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "301" },
                new MasterRecord { Name = "SGST", Parent = "Duties & Taxes", Type = "Ledger", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "302" },
                new MasterRecord { Name = "IGST", Parent = "Duties & Taxes", Type = "Ledger", Company = client.ClientName, Source = "Live Tally", TallyMasterId = "303" },
                new MasterRecord { Name = "Input CGST @ 9%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Purchase sync", TallyMasterId = "" },
                new MasterRecord { Name = "Purchase @ 18%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Purchase sync", TallyMasterId = "" },
                new MasterRecord { Name = "Output CGST @ 9%", Parent = "Duties & Taxes", Type = "Ledger", Source = "Sales sync", TallyMasterId = "" }
            ]);
            masterRepo.Upsert(client.Id, fy,
            [
                new MasterRecord { Name = "Purchase @ 5%", Parent = "Purchase Accounts", Type = "Ledger", Source = "Purchase sync", TallyMasterId = "", IsUserEdited = true }
            ], markUserEdited: true);

            var syncService = new MasterSynchronizationService(masterRepo, purchaseRepo, salesRepo, journalRepo);
            syncService.Synchronize(client.Id, fy, client.ClientName);

            var allMastersAfter = masterRepo.Get(client.Id, fy, includeArchived: true);
            Check(allMastersAfter.Count(m => m.Type == "Ledger" && m.Name == "CGST" && !m.IsArchived && m.TallyMasterId == "301") == 1,
                "Live Tally 'CGST' master must stay unique and keep TallyMasterId '301'.");
            Check(allMastersAfter.Single(m => m.Name == "Input CGST @ 9%").IsArchived &&
                  allMastersAfter.Single(m => m.Name == "Purchase @ 18%").IsArchived &&
                  allMastersAfter.Single(m => m.Name == "Output CGST @ 9%").IsArchived,
                "Obsolete unused auto-generated Purchase/Sales slot ledgers were not archived.");
            var pur5Matches = allMastersAfter.Where(m => m.Name == "Purchase @ 5%").ToArray();
            var cgstMatches = allMastersAfter.Where(m => m.Name == "CGST").ToArray();
            Check(pur5Matches.Length == 1 && !pur5Matches[0].IsArchived &&
                  cgstMatches.Length == 1 && !cgstMatches[0].IsArchived,
                $"MasterSynchronizationService unexpectedly duplicated or archived user-edited / Live Tally master. Pur5=[{string.Join("; ", pur5Matches.Select(m => $"{m.Type}:{m.Source}:{m.TallyMasterId}:Arch={m.IsArchived}"))}], CGST=[{string.Join("; ", cgstMatches.Select(m => $"{m.Type}:{m.Source}:{m.TallyMasterId}:Arch={m.IsArchived}"))}].");

            // Clear profile check
            mappingRepo.ClearProfile(client.Id, fy, GstAccountLedgerModules.Purchase);
            Check(!mappingRepo.GetProfile(client.Id, fy, GstAccountLedgerModules.Purchase).HasRules,
                "ClearProfile did not remove saved Purchase ledger mapping rules.");

            // 7. UI & XAML wiring contracts
            var root = FindRepoRootForTallyTests();
            var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
            var purchaseViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseImportView.xaml"));
            var salesViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesImportView.xaml"));
            var purchaseGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseRecordsGrid.xaml"));
            var salesGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesRecordsGrid.xaml"));
            var salesGridCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesRecordsGrid.xaml.cs"));
            var mappingWinXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "GstAccountLedgerMappingWindow.xaml"));

            Check(purchaseViewXaml.Contains("LedgerMappingCommand", StringComparison.Ordinal) &&
                  purchaseViewXaml.Contains("Ledger Mapping", StringComparison.Ordinal) &&
                  salesViewXaml.Contains("LedgerMappingCommand", StringComparison.Ordinal) &&
                  salesViewXaml.Contains("Ledger Mapping", StringComparison.Ordinal),
                "PurchaseImportView and SalesImportView must expose Ledger Mapping toolbar buttons bound to LedgerMappingCommand.");

            Check(purchaseGridXaml.Contains("PurchaseAccountLedgerOptions", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("PurchaseIgstLedgerOptions", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("PurchaseCgstLedgerOptions", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("PurchaseSgstLedgerOptions", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("TaxLedger_DropDownClosed", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("<DataTrigger Binding=\"{Binding IsGstIncludedInCost}\" Value=\"True\">", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("IndirectExpenseLedgerNames", StringComparison.Ordinal),
                "PurchaseRecordsGrid must use per-tax-head PurchaseIgstLedgerOptions/PurchaseCgstLedgerOptions/PurchaseSgstLedgerOptions and preserve IndirectExpenseLedgerNames.");

            Check(salesGridXaml.Contains("SalesAccountLedgerOptions", StringComparison.Ordinal) &&
                  salesGridXaml.Contains("SalesIgstLedgerOptions", StringComparison.Ordinal) &&
                  salesGridXaml.Contains("SalesCgstLedgerOptions", StringComparison.Ordinal) &&
                  salesGridXaml.Contains("SalesSgstLedgerOptions", StringComparison.Ordinal) &&
                  salesGridXaml.Contains("LedgerSelector_DropDownClosed", StringComparison.Ordinal) &&
                  salesGridCode.Contains("ColumnKind.LedgerSelector", StringComparison.Ordinal),
                "SalesRecordsGrid must expose per-tax-head searchable Sales & Output GST ledger selectors.");

            Check(mappingWinXaml.Contains("SplitLocalInterstate", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("UseCommonBusinessLedger", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("UseCommonTaxLedgers", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("ShowUnusedSlabs", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("Show unused slabs", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("Width=\"90\"", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("SuggestFromTally_Click", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("ResetDefaults_Click", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("SwitchRow_Click", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("TargetCombo_DropDownClosed", StringComparison.Ordinal) &&
                  mappingWinXaml.Contains("QuickFlipLabel", StringComparison.Ordinal),
                "GstAccountLedgerMappingWindow must expose all 4 toggles, Suggest, Reset, Rows width 90, and vice-versa QuickFlip actions.");

            Check(purchaseViewXaml.Contains("<WrapPanel", StringComparison.Ordinal) &&
                  salesViewXaml.Contains("<WrapPanel", StringComparison.Ordinal),
                "PurchaseImportView and SalesImportView must use WrapPanel for action toolbars so Ledger Mapping and Clear Module never clip.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            ApplicationDataPaths.ConfigureRootOverride(null);
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void TestPreviousFyCarryForwardLiveTallySyncNoUniqueCollision()
    {
        var dbPath = Path.Combine(Path.GetTempPath(),
            "AAH-PrevFy-LiveSync-" + Guid.NewGuid().ToString("N") + ".db");
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();

        const long clientId = 18;
        const string fy = "2026-27";
        const string aahClientCompany = "Balaji Trading Co";
        const string liveTallyCompany = "Balaji Trading Co 26-27";
        const string bookGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        static MasterRecord CarryRow(string name, string type, string parent, string source = "Previous FY carry-forward") => new()
        {
            ClientId = clientId,
            FinancialYear = fy,
            Name = name,
            Type = type,
            Parent = parent,
            Company = aahClientCompany,
            Source = source,
            TallyMasterId = string.Empty,
            TallyGuid = string.Empty
        };

        static MasterRecord LiveRow(string name, string type, string parent, string masterId) => new()
        {
            ClientId = clientId,
            FinancialYear = fy,
            Name = name,
            Type = type,
            Parent = parent,
            Company = liveTallyCompany,
            Source = "Live Tally",
            TallyMasterId = masterId,
            TallyGuid = $"{bookGuid}-{int.Parse(masterId, CultureInfo.InvariantCulture):x8}",
            TallyAlterId = int.Parse(masterId, CultureInfo.InvariantCulture)
        };

        try
        {
            using (var sql = new SqliteConnection(cs))
            {
                sql.Open();
                using var setup = sql.CreateCommand();
                setup.CommandText =
                    """
                    CREATE TABLE Clients (Id INTEGER PRIMARY KEY);
                    INSERT INTO Clients(Id) VALUES (18);
                    CREATE TABLE TallyClientLinks (
                        ClientId INTEGER NOT NULL,
                        CompanyName TEXT NOT NULL,
                        FinancialYear TEXT NOT NULL
                    );
                    INSERT INTO TallyClientLinks(ClientId, CompanyName, FinancialYear)
                    VALUES (18, 'Balaji Trading Co 26-27', '2026-27');
                    """;
                setup.ExecuteNonQuery();
            }

            var repo = new SqliteMasterRepository(cs);
            repo.Initialize();

            // Pre-seed Standard hierarchy + Previous FY carry-forward masters under client company ("Balaji Trading Co")
            MasterRecord[] carrySeed =
            [
                CarryRow("Purchase Accounts", "Group", "Primary", "Standard hierarchy"),
                CarryRow("Duties & Taxes", "Group", "Current Liabilities", "Standard hierarchy"),
                CarryRow("Attendance", "Voucher Type", "Attendance"),
                CarryRow("Purchase", "Voucher Type", "Purchase"),
                CarryRow("Sales", "Voucher Type", "Sales"),
                CarryRow("Custom Branch Group", "Group", "Sundry Debtors"),
                CarryRow("Purchase @0%", "Ledger", "Purchase Accounts"),
                CarryRow("Igst Purchase @5%", "Ledger", "Purchase Accounts"),
                CarryRow("CGST Input @ 2.5%", "Ledger", "Duties & Taxes"),
                CarryRow("Edited Parent Carry Ledger", "Ledger", "Current Liabilities"),
                CarryRow("Only In Prev FY Party", "Ledger", "Sundry Creditors"),
                CarryRow("Manual Local Ledger", "Ledger", "Duties & Taxes", "Manual")
            ];
            repo.Upsert(clientId, fy, carrySeed);

            // Live Tally syncs under book name "Balaji Trading Co 26-27" with live MASTERIDs & GUIDs.
            // Must NOT throw SQLite Error 19 on Voucher Types, and must retire duplicate carry-forward shadows.
            MasterRecord[] liveSync =
            [
                LiveRow("Attendance", "Voucher Type", "Attendance", "1"),
                LiveRow("Purchase", "Voucher Type", "Purchase", "2"),
                LiveRow("Sales", "Voucher Type", "Sales", "3"),
                LiveRow("Purchase Accounts", "Group", "Primary", "10"),
                LiveRow("Duties & Taxes", "Group", "Current Liabilities", "11"),
                LiveRow("Custom Branch Group", "Group", "Sundry Debtors", "12"),
                LiveRow("Purchase @0%", "Ledger", "Purchase Accounts", "614"),
                LiveRow("Purchase @ 5%", "Ledger", "Purchase Accounts", "613"),
                LiveRow("Igst Purchase @5%", "Ledger", "Purchase Accounts", "794"),
                LiveRow("CGST Input @ 2.5%", "Ledger", "Duties & Taxes", "617"),
                LiveRow("Edited Parent Carry Ledger", "Ledger", "Duties & Taxes", "801"),
                LiveRow("Manual Local Ledger", "Ledger", "Duties & Taxes", "802")
            ];
            repo.Upsert(clientId, fy, liveSync);

            var all = repo.Get(clientId, fy, includeArchived: true);

            // 1. Voucher Types updated in-place to Live Tally ("Balaji Trading Co 26-27"), never duplicated
            foreach (var vtName in new[] { "Attendance", "Purchase", "Sales" })
            {
                var matches = all.Where(m => m.Type == "Voucher Type" && m.Name.Equals(vtName, StringComparison.OrdinalIgnoreCase)).ToArray();
                Check(matches.Length == 1 && !matches[0].IsArchived &&
                      matches[0].Source == "Live Tally" &&
                      matches[0].Company == liveTallyCompany &&
                      matches[0].TallyMasterId.Length > 0,
                    $"Voucher Type '{vtName}' was not cleanly updated in-place to Live Tally.");
            }

            // 2. Matched carry-forward Ledgers & Group retired in favor of Live Tally (zero duplicate active rows)
            foreach (var ledgerName in new[] { "Purchase @0%", "Igst Purchase @5%", "CGST Input @ 2.5%" })
            {
                var matches = all.Where(m => m.Type == "Ledger" && m.Name.Equals(ledgerName, StringComparison.OrdinalIgnoreCase)).ToArray();
                Check(matches.Count(m => !m.IsArchived) == 1 &&
                      matches.Single(m => !m.IsArchived).Source == "Live Tally" &&
                      matches.Single(m => !m.IsArchived).TallyMasterId.Length > 0 &&
                      matches.Count(m => m.IsArchived && m.Source == "Previous FY carry-forward") == 1,
                    $"Carry-forward Ledger '{ledgerName}' was not cleanly retired once Live Tally synced.");
            }

            var customGroupMatches = all.Where(m => m.Type == "Group" && m.Name == "Custom Branch Group").ToArray();
            Check(customGroupMatches.Count(m => !m.IsArchived) == 1 &&
                  customGroupMatches.Single(m => !m.IsArchived).TallyMasterId == "12" &&
                  customGroupMatches.Count(m => m.IsArchived && m.Source == "Previous FY carry-forward") == 1,
                "Carry-forward Group 'Custom Branch Group' was not retired when Live Tally synced matching group.");

            // 3. Mismatched parent, carry-forward-only party, and Manual ledger all remain active
            var editedParent = all.Where(m => m.Type == "Ledger" && m.Name == "Edited Parent Carry Ledger").ToArray();
            Check(editedParent.Count(m => !m.IsArchived) == 2,
                "Parent-mismatched Previous FY carry-forward ledger must remain active for review.");
            Check(all.Count(m => !m.IsArchived && m.Name == "Only In Prev FY Party") == 1,
                "Carry-forward ledger absent from Live Tally must remain active.");
            var manual = all.Where(m => m.Type == "Ledger" && m.Name == "Manual Local Ledger").ToArray();
            Check(manual.Count(m => !m.IsArchived) == 2 &&
                  manual.Any(m => !m.IsArchived && m.Source == "Manual") &&
                  manual.Any(m => !m.IsArchived && m.Source == "Live Tally"),
                "User Manual ledger must remain unretired alongside Live Tally.");

            // 4. Re-running Previous FY carry-forward upsert must NOT overwrite Live Tally Voucher Types or revive retired Ledgers
            repo.Upsert(clientId, fy, carrySeed);
            var afterReimport = repo.Get(clientId, fy, includeArchived: true);
            foreach (var vtName in new[] { "Attendance", "Purchase", "Sales" })
            {
                var vt = afterReimport.Single(m => m.Type == "Voucher Type" && m.Name == vtName);
                Check(vt.Source == "Live Tally" && vt.Company == liveTallyCompany,
                    $"Re-running Previous FY carry-forward overwrote Live Tally Voucher Type '{vtName}'.");
            }
            foreach (var ledgerName in new[] { "Purchase @0%", "Igst Purchase @5%", "CGST Input @ 2.5%" })
            {
                var active = afterReimport.Where(m => !m.IsArchived && m.Type == "Ledger" && m.Name == ledgerName).ToArray();
                Check(active.Length == 1 && active[0].Source == "Live Tally",
                    $"Re-running Previous FY carry-forward revived retired duplicate ledger '{ledgerName}'.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(dbPath); } catch (IOException) { }
            try { File.Delete(dbPath + "-wal"); } catch (IOException) { }
            try { File.Delete(dbPath + "-shm"); } catch (IOException) { }
        }
    }

    private static void TestLeftPanelClientScrambleDustbinAndConsolidatedContracts()
    {
        var root = FindRepoRootForTallyTests();
        var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
        var controlsXaml = File.ReadAllText(Path.Combine(desktopDir, "Themes", "Controls.xaml"));
        var mainWindowXaml = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml"));
        var dashboardXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml"));
        var dashboardCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml.cs"));
        var dumpWindowXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "UniversalDumpWindow.xaml"));
        var dumpWindowCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "UniversalDumpWindow.xaml.cs"));
        var consolidatedXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "ConsolidatedBranchDashboardView.xaml"));
        var consolidatedCode = File.ReadAllText(Path.Combine(desktopDir, "Views", "ConsolidatedBranchDashboardView.xaml.cs"));
        var consolidatedVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "ConsolidatedBranchDashboardViewModel.cs"));
        var consolidatedExport = File.ReadAllText(Path.Combine(desktopDir, "Services", "ConsolidatedReportExportService.cs"));

        var navStyleStart = controlsXaml.IndexOf("<Style x:Key=\"NavigationItemStyle\"", StringComparison.Ordinal);
        var navStyleEnd = controlsXaml.IndexOf("</Style>", navStyleStart, StringComparison.Ordinal);
        var navStyleSlice = controlsXaml[navStyleStart..navStyleEnd];
        Check(navStyleSlice.Contains("MotionBehaviors.ScrambleOnHover", StringComparison.Ordinal) &&
              !controlsXaml.Contains("ColorAnimation", StringComparison.Ordinal),
            "NavigationItemStyle must enable ScrambleOnHover without ColorAnimation.");

        Check(mainWindowXaml.Contains("Command=\"{Binding CloseWorkspaceCommand}\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("behaviors:MotionBehaviors.ScrambleOnHover=\"True\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("WorkspaceButtonText", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("SidebarBranchWorkspaces", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("OpenSettingsCommand", StringComparison.Ordinal),
            "MainWindow.xaml must wire left-panel scramble across workspace, branches, and Settings.");

        Check(dashboardXaml.Contains("Text=\"Client Identity\" behaviors:MotionBehaviors.ScrambleOnHover=\"True\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("Text=\"{Binding ClientName, Mode=OneWay}\" behaviors:MotionBehaviors.ScrambleOnHover=\"True\" behaviors:MotionBehaviors.ScrambleOnChange=\"True\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("x:Name=\"UniversalDumpCard\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("x:Name=\"UniversalDumpDropBay\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("x:Name=\"DumpBinLidGroup\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("x:Name=\"DumpBinBody\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("AllowDrop=\"True\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("Drop=\"UniversalDumpTile_Drop\"", StringComparison.Ordinal) &&
              dashboardXaml.Contains("UniversalDumpBrowseFiles_Click", StringComparison.Ordinal) &&
              dashboardXaml.Contains("UniversalDumpBrowseFolder_Click", StringComparison.Ordinal) &&
              dashboardXaml.Contains("x:Name=\"UniversalDumpStatusBanner\"", StringComparison.Ordinal) &&
              dashboardCode.Contains("AnimateDumpBinLid(", StringComparison.Ordinal) &&
              dashboardCode.Contains("BrowseAndStageUniversalDumpFiles(", StringComparison.Ordinal),
            "DashboardView must wire Client Identity scramble and redesigned Dustbin Universal Dump with direct drop and browse.");

        Check(dumpWindowXaml.Contains("AllowDrop=\"True\"", StringComparison.Ordinal) &&
              dumpWindowXaml.Contains("Review in InvoiceVision", StringComparison.Ordinal) &&
              dumpWindowCode.Contains("Window_Drop", StringComparison.Ordinal),
            "UniversalDumpWindow must allow direct file drop while preserving InvoiceVision review.");

        XDocument.Parse(consolidatedXaml);
        Check(!consolidatedXaml.Contains("BranchLedger", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ConsolidatedKpiCardStyle", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("lvc:CartesianChart", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("Consolidated Reports", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding BranchDetailRows}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding FilteredMonthlyRows}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding GstBranchRows}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding FilteredGstSlabRows}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding TreasuryRows}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding FilteredTopCustomers}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding FilteredTopSuppliers}\"", StringComparison.Ordinal) &&
              consolidatedXaml.Contains("ItemsSource=\"{Binding FilteredExceptionRows}\"", StringComparison.Ordinal) &&
              consolidatedCode.Contains("OpenBranch_Click", StringComparison.Ordinal) &&
              consolidatedVm.Contains("ExportCompleteWorkbook", StringComparison.Ordinal) &&
              consolidatedExport.Contains("ExportCompleteWorkbookXlsx", StringComparison.Ordinal),
            "ConsolidatedBranchDashboardView must expose KPI cards, LiveCharts analytics, 7 report tabs, branch drill-down, and Excel/CSV/PDF exports.");
    }

    private static void TestConsolidatedDetailedReportSqliteEndToEnd()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"aah-cons-detail-{Guid.NewGuid():N}.db");
        try
        {
            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var branches = new SqliteInternalBranchAccountRepository(dbPath);
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var bankingRepo = new SqliteBankingRepository($"Data Source={dbPath};Pooling=False;");
            bankingRepo.Initialize();
            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();

            var parent = clients.Save(new ClientProfile
            {
                ClientCode = "PARENT01",
                ClientName = "Balaji Holdings",
                FinancialYear = "2026-27",
                Pan = "ABCDE1234F",
                Gstin = "29ABCDE1234F1Z5",
                AdditionalGstins = ["27ABCDE1234F1Z5"]
            });
            var kaBranch = branches.GetOrCreate(parent.Id, "KA-29", "Karnataka Branch", "29ABCDE1234F1Z5");
            var mhBranch = branches.GetOrCreate(parent.Id, "MH-27", "Maharashtra Branch", "27ABCDE1234F1Z5");

            // Unassigned parent legacy sale MUST stay isolated from verified branch totals
            salesRepo.ReplaceAutomaticImport(parent.Id, "2026-27", new SalesAutoImportResult
            {
                ClientGstin = parent.Gstin,
                FinancialYear = "2026-27",
                SourceFingerprint = "LEGACY-PARENT",
                Records =
                [
                    new SalesImportRecord
                    {
                        Destination = "Sales",
                        ClientGstin = parent.Gstin,
                        CustomerName = "Legacy Unassigned Buyer",
                        DocumentNumber = "LEG-1",
                        DocumentDate = new DateTime(2026, 5, 10),
                        Rate = 18m,
                        TaxableValue = 40000m,
                        Cgst = 3600m,
                        Sgst = 3600m,
                        DocumentValue = 47200m
                    }
                ]
            });

            // Karnataka Branch: 1 Sale (1,00,000 taxable, 18% GST) + 1 Credit Note (10,000 taxable, 18% GST)
            salesRepo.ReplaceAutomaticImport(kaBranch.Id, "2026-27", new SalesAutoImportResult
            {
                ClientGstin = kaBranch.Gstin,
                FinancialYear = "2026-27",
                SourceFingerprint = "KA-SALES-1",
                Records =
                [
                    new SalesImportRecord
                    {
                        Destination = "Sales",
                        DocumentType = "Tax Invoice",
                        ClientGstin = kaBranch.Gstin,
                        CustomerName = "Beta Retail",
                        CustomerGstin = "29BBBBB1111B1Z1",
                        DocumentNumber = "KA-001",
                        DocumentDate = new DateTime(2026, 6, 15),
                        Rate = 18m,
                        TaxableValue = 100000m,
                        Cgst = 9000m,
                        Sgst = 9000m,
                        DocumentValue = 118000m
                    },
                    new SalesImportRecord
                    {
                        Destination = "Credit Note",
                        DocumentType = "Credit Note",
                        ClientGstin = kaBranch.Gstin,
                        CustomerName = "Beta Retail",
                        CustomerGstin = "29BBBBB1111B1Z1",
                        DocumentNumber = "KA-CN-1",
                        DocumentDate = new DateTime(2026, 7, 5),
                        Rate = 18m,
                        TaxableValue = 10000m,
                        Cgst = 900m,
                        Sgst = 900m,
                        DocumentValue = 11800m
                    }
                ]
            });

            // Maharashtra Branch: 1 Purchase (50,000 taxable, 18% IGST) marked Mismatch
            purchaseRepo.ReplaceAutomaticImport(mhBranch.Id, "2026-27", new PurchaseAutoImportResult
            {
                ClientGstin = mhBranch.Gstin,
                FinancialYear = "2026-27",
                SourceFingerprint = "MH-PUR-1",
                Records =
                [
                    new PurchaseImportRecord
                    {
                        Destination = "Purchase",
                        DocumentType = "Tax Invoice",
                        ReconciliationStatus = "Mismatch",
                        ClientGstin = mhBranch.Gstin,
                        SupplierName = "Alpha Wholesale",
                        SupplierGstin = "29AAAAA1111A1Z1",
                        DocumentNumber = "MH-PUR-1",
                        DocumentDate = new DateTime(2026, 6, 20),
                        Rate = 18m,
                        TaxableValue = 50000m,
                        Igst = 9000m,
                        DocumentValue = 59000m
                    }
                ],
                Issues = [],
                Warnings = [],
                Summary = new PurchaseImportSummary { PurchaseRows = 1 },
                Verification = new PurchaseSourceVerification
                {
                    TwoA = new PurchaseFormVerification(),
                    TwoB = new PurchaseFormVerification()
                },
                SourceManifest = []
            });

            // Use BankStatements + CashEntries + Gstr3bReturns via SQLite cleanly
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    INSERT INTO BankAccounts(ClientId, FinancialYear, BankName, AccountNumber, AccountType, CreatedUtc, UpdatedUtc)
                    VALUES ({kaBranch.Id}, '2026-27', 'HDFC', '1001', 'Current', '2026-06-01', '2026-06-01');
                    INSERT INTO BankStatements(ClientId, FinancialYear, BankAccountId, SourceFile, FileHash, ImportedUtc)
                    SELECT {kaBranch.Id}, '2026-27', Id, 'stmt.xlsx', 'HASH1', '2026-06-30'
                    FROM BankAccounts WHERE ClientId={kaBranch.Id};
                    INSERT INTO BankTransactions(ClientId, FinancialYear, StatementId, BankAccountId, TransactionDate, Narration, Debit, Credit, LedgerName, MappingStatus, Fingerprint, RecordStatus, ImportedUtc)
                    SELECT {kaBranch.Id}, '2026-27', s.Id, a.Id, '2026-06-16', 'NEFT BETA', 0, 150000, 'Beta Retail', 'Mapped', 'FP-1', 'Active', '2026-06-16'
                    FROM BankAccounts a JOIN BankStatements s ON s.BankAccountId=a.Id WHERE a.ClientId={kaBranch.Id};
                    INSERT INTO BankTransactions(ClientId, FinancialYear, StatementId, BankAccountId, TransactionDate, Narration, Debit, Credit, LedgerName, MappingStatus, Fingerprint, RecordStatus, ImportedUtc)
                    SELECT {kaBranch.Id}, '2026-27', s.Id, a.Id, '2026-06-17', 'NEFT RENT', 40000, 0, '', 'Mapping Required', 'FP-2', 'Active', '2026-06-17'
                    FROM BankAccounts a JOIN BankStatements s ON s.BankAccountId=a.Id WHERE a.ClientId={kaBranch.Id};
                    INSERT INTO CashEntries(ClientId, FinancialYear, EntryDate, EntryLedger, Debit, Credit, Status, EntryId, UpdatedUtc)
                    VALUES ({kaBranch.Id}, '2026-27', '2026-06-18', 'Cash Sales', 10000, 0, 'Ready', 'C1', '2026-06-18'),
                           ({kaBranch.Id}, '2026-27', '2026-06-19', 'Conveyance', 0, 2500, 'Review Required', 'C2', '2026-06-19');
                    INSERT INTO Gstr3bReturns(ClientId, FinancialYear, Gstin, PeriodKey, OutwardTaxable, OutwardCgst, OutwardSgst, NetItcIgst, ImportedUtc)
                    VALUES ({kaBranch.Id}, '2026-27', '{kaBranch.Gstin}', '2026-06', 100000, 9000, 9000, 0, '2026-07-15');
                    """;
                cmd.ExecuteNonQuery();
            }

            var readback = new SqliteConsolidatedBranchReadbackRepository(dbPath);
            var report = readback.ReadDetailedReport(parent.Id, "2026-27");

            Check(report.BranchDetails.Count == 2, $"Expected 2 verified branches, got {report.BranchDetails.Count}.");
            var ka = report.BranchDetails.Single(b => b.ClientId == kaBranch.Id);
            var mh = report.BranchDetails.Single(b => b.ClientId == mhBranch.Id);

            Check(ka.SalesCount == 2 && ka.SalesCreditNoteCount == 1 &&
                  ka.SalesTaxable == 90000m && ka.SalesTotalGst == 16200m &&
                  ka.BankNetFlow == 110000m && ka.BankPendingMappingCount == 1 &&
                  ka.CashNetFlow == 7500m && ka.CashPendingCount == 1 &&
                  ka.Gstr3bFiledPeriods == 1,
                $"KA branch detailed metrics mismatch: SalesTax={ka.SalesTaxable}, BankNet={ka.BankNetFlow}, CashNet={ka.CashNetFlow}.");

            Check(mh.PurchaseCount == 1 && mh.PurchaseTaxable == 50000m && mh.PurchaseTotalGst == 9000m &&
                  mh.PurchaseMismatchCount == 1,
                $"MH branch detailed metrics mismatch: PurchTax={mh.PurchaseTaxable}, Mismatch={mh.PurchaseMismatchCount}.");

            var totalSalesTaxable = report.BranchDetails.Sum(b => b.SalesTaxable);
            var totalPurchaseTaxable = report.BranchDetails.Sum(b => b.PurchaseTaxable);
            var netMargin = report.BranchDetails.Sum(b => b.EstimatedGrossMargin);
            var netGst = report.BranchDetails.Sum(b => b.NetGstLiability);
            Check(totalSalesTaxable == 90000m && totalPurchaseTaxable == 50000m && netMargin == 40000m && netGst == 7200m,
                $"Expected legacy-isolated totals Sales=90000, Purch=50000, Margin=40000, NetGST=7200; got {totalSalesTaxable}/{totalPurchaseTaxable}/{netMargin}/{netGst}.");

            Check(report.MonthlyRows.Count == 12 &&
                  report.MonthlyRows.Single(m => m.PeriodKey == "2026-06").SalesTaxable == 100000m &&
                  report.MonthlyRows.Single(m => m.PeriodKey == "2026-06").PurchaseTaxable == 50000m &&
                  report.MonthlyRows.Single(m => m.PeriodKey == "2026-07").SalesTaxable == -10000m,
                "Expected chronological 12-month Apr-Mar breakdown with Credit Note in Jul 2026.");

            var slab18 = report.GstSlabRows.Single(s => s.Rate == 18m);
            Check(slab18.NetTaxable == 40000m && slab18.NetGst == 7200m,
                $"Expected 18% GST slab net taxable=40000 and GST=7200, got {slab18.NetTaxable}/{slab18.NetGst}.");

            Check(report.TopParties.Any(p => p.Category == "Customer" && p.PartyName == "Beta Retail" && p.TaxableValue == 90000m) &&
                  report.TopParties.Any(p => p.Category == "Supplier" && p.PartyName == "Alpha Wholesale" && p.TaxableValue == 50000m),
                "Expected TopParties to aggregate net customer and supplier totals.");

            Check(report.Exceptions.Any(e => e.Module == "Banking" && e.ScopeId == "KA-29") &&
                  report.Exceptions.Any(e => e.Module == "Cash" && e.ScopeId == "KA-29") &&
                  report.Exceptions.Any(e => e.Module == "Purchase" && e.ScopeId == "MH-27"),
                "Expected Exceptions report to surface Banking, Cash, and 2A/2B Mismatch reviews across branches.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(dbPath); } catch (IOException) { }
            try { File.Delete(dbPath + "-wal"); } catch (IOException) { }
            try { File.Delete(dbPath + "-shm"); } catch (IOException) { }
        }
    }

    private static void TestServerReliabilityAndTallyDeltaRepairContracts()
    {
        var root = FindRepoRootForTallyTests();
        var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
        var tallyCoord = File.ReadAllText(Path.Combine(desktopDir, "Services", "TallyLiveConnectionCoordinator.cs"));
        var storageCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "ServerStorageService.cs"));
        var snapshotCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "NetworkReadOnlySnapshotService.cs"));
        var lanCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "SecureLanServerService.cs"));

        Check(tallyCoord.Contains("delta mismatch baseline repair", StringComparison.Ordinal) &&
              tallyCoord.Contains("forceFullBaseline: true", StringComparison.Ordinal),
            "TallyLiveConnectionCoordinator must auto-recover incomplete ALTERID delta via single-pass full baseline repair.");
        Check(storageCode.Contains("_packageSyncGate", StringComparison.Ordinal) &&
              !storageCode.Contains("var temp = managedFull + \".tmp\"", StringComparison.Ordinal) &&
              !storageCode.Contains("var temp = output + \".tmp\"", StringComparison.Ordinal),
            "ServerStorageService must serialize package staging and use unique GUID temp filenames instead of shared .tmp paths.");
        Check(snapshotCode.Contains("BuildToFile", StringComparison.Ordinal) &&
              snapshotCode.Contains("_buildGate", StringComparison.Ordinal) &&
              snapshotCode.Contains("Compact disposable snapshot skipped", StringComparison.Ordinal),
            "NetworkReadOnlySnapshotService must serialize builds, stream from disk via BuildToFile, and skip transient VACUUM disk I/O errors.");
        Check(lanCode.Contains("Results.Stream", StringComparison.Ordinal) &&
              lanCode.Contains("AutoReplicationMinInterval", StringComparison.Ordinal) &&
              lanCode.Contains("GetRevisionForClients", StringComparison.Ordinal),
            "SecureLanServerService must stream snapshots, coalesce/rate-limit auto backups, and scope revisions per client.");
    }

    private static void TestV400717LagDedupUniversalDumpRemoteGpuAndChatContracts()
    {
        // 1. UniversalPdfContentInspector text classifier must distinguish Tax Invoice vs Bank Statement.
        var invoiceInspection = UniversalPdfContentInspector.ClassifyText(
            "TAX INVOICE\nSupplier GSTIN: 29AAACB1234F1Z5\nBuyer: Demo Co\nHSN 8481 Taxable Value 1000.00 CGST 90.00 SGST 90.00 Grand Total 1180.00");
        Check(invoiceInspection.Kind == UniversalPdfContentInspector.Invoice,
            $"Expected Tax Invoice text classified as Invoice, got {invoiceInspection.Kind} ({invoiceInspection.Reason}).");

        var bankInspection = UniversalPdfContentInspector.ClassifyText(
            "STATEMENT OF ACCOUNT\nIFSC: HDFC0000123\nOpening Balance 50000.00\nValue Date Narration Withdrawal Deposit Closing Balance");
        Check(bankInspection.Kind == UniversalPdfContentInspector.BankStatement,
            $"Expected Bank Statement text classified as BankStatement, got {bankInspection.Kind} ({bankInspection.Reason}).");

        var root = FindRepoRootForTallyTests();
        var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
        var tallyCoord = File.ReadAllText(Path.Combine(desktopDir, "Services", "TallyLiveConnectionCoordinator.cs"));
        var cacheCode = File.ReadAllText(Path.Combine(desktopDir, "Services", "ClientWorkspaceStateCache.cs"));
        var mainVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MainWindowViewModel.cs"));
        var tallyHttp = File.ReadAllText(Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Infrastructure", "Tally", "TallyHttpService.cs"));
        var bgAuto = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
        var dashVm = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "DashboardViewModel.cs"));
        var dashXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml"));
        var dashCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml.cs"));
        var mainCs = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml.cs"));

        // 2. Lag fix contracts
        Check(tallyCoord.Contains("_partyMetadataFlushInFlight", StringComparison.Ordinal) &&
              tallyCoord.Contains("_lastErp9IdleXmlProbeUtc", StringComparison.Ordinal) &&
              tallyCoord.Contains("isUnchangedIdleHeartbeat", StringComparison.Ordinal),
            "TallyLiveConnectionCoordinator must guard party metadata flush single-flight, back off ERP 9 idle XML probes, and skip unchanged heartbeat UI broadcasts.");
        Check(mainVm.Contains("ShouldFlushPartyMetadataForMasterChange", StringComparison.Ordinal),
            "MainWindowViewModel must ignore inbound Tally sync Master changes before flushing party metadata back to Tally.");
        Check(cacheCode.Contains("MarkModulesDirtyWithoutRefresh", StringComparison.Ordinal) &&
              cacheCode.Contains("change.Area == AccountingLiveArea.Masters", StringComparison.Ordinal),
            "ClientWorkspaceStateCache must mark heavy dependent modules lazily dirty on Masters changes instead of rebuilding all 11 modules eagerly.");
        Check(tallyHttp.Contains("IsErp9TransportOrTimeoutFailure", StringComparison.Ordinal) &&
              tallyHttp.Contains("collectionName: \"AAH ERP9 Ledgers\",", StringComparison.Ordinal) &&
              tallyHttp.Contains("PinCode,MailingName\",", StringComparison.Ordinal),
            "TallyHttpService ERP 9 Ledger fetch must avoid repeating Address sub-collection and skip fallback cascades on timeout/transport failure.");

        // 3. Auto Import deduplication & busy lock contracts
        Check(bgAuto.Contains("_manualFolderScansInFlight", StringComparison.Ordinal) &&
              bgAuto.Contains("GetFileRegistry(folder.FolderId, folder.ClientId)", StringComparison.Ordinal) &&
              bgAuto.Contains("IsUnchangedRegisteredSource(folder, path, fileRegistry)", StringComparison.Ordinal),
            "ManualImportClientFolders must enforce in-flight scan guard and file-registry deduplication.");
        Check(dashVm.Contains("IsAutoImportFolderScanning", StringComparison.Ordinal) &&
              dashVm.Contains("ManualAutoImportFromFolderAsync", StringComparison.Ordinal),
            "DashboardViewModel AutoImportFromFolderCommand must be async with busy guard.");

        // 4. Universal Dump dustbin click removal + Chat popup
        Check(!dashXaml.Contains("UniversalDumpBin_Click", StringComparison.Ordinal) &&
              !dashCs.Contains("UniversalDumpBin_Click", StringComparison.Ordinal) &&
              !dashCs.Contains("UniversalDumpTile_Click", StringComparison.Ordinal),
            "Universal Dump dustbin must accept drops without opening file dialog on tile click.");
        Check(mainCs.Contains("OpenTeamChatPopup", StringComparison.Ordinal) &&
              mainCs.Contains("_chatWindow", StringComparison.Ordinal) &&
              mainCs.Contains("new TeamView", StringComparison.Ordinal),
            "MainWindow Chat_Click must open/activate floating Team & Chat popup window.");
    }

    private static string FindRepoRootForTallyTests()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "AAH", "src")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate AAH repository root.");
    }
}
