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
}
