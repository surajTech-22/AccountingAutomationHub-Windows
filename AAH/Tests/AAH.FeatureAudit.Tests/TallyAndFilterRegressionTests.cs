using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Masters;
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
              selectorXaml.Contains("Height=\"46\"", StringComparison.Ordinal) &&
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
              serverStorageCode.Contains("4.0.0.702-mobile47", StringComparison.Ordinal),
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
              gradleKts.Contains("4.0.0.702-mobile47", StringComparison.Ordinal),
            "Android source bundle must include all 4 animated scanner styles, ShutterProgressRingView, Settings switcher, and version 4.0.0.702-mobile47.");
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
