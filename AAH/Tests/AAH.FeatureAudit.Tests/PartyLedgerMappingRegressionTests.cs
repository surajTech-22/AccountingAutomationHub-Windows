using System.Text;
using System.Xml.Linq;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Imports;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class PartyLedgerMappingRegressionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("PartyLedgerMappingRegressionTests FAILED: " + message);
    }

    public static void Run()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "AAH-PartyMappingReg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        ApplicationDataPaths.ConfigureRootOverride(tempRoot);
        try
        {
            VerifyTallyMasterXmlPartyMetadataParsing(tempRoot);
            VerifyNameFirstAndGstinMatchingRules();
            VerifyPartyMetadataMergerPreservationAndRepair();
            VerifyFutureImportsAndXmlSkipBehavior();
            VerifyZeroEntryArchiveAndDeleteProtection();
            VerifyPendingTallyMetadataUpdateQueue();
            VerifyMasterMergeCarriesPartyMetadata();
            VerifyTallyUpsertApplicableFromXml();
            VerifyV400716CrossModuleInfraLinks(tempRoot);
            Console.WriteLine("PASS: PartyLedgerMappingRegressionTests (Tally party XML ingestion, Name-first & GSTIN matching, metadata repair, Master merge metadata carry, future Sales/Purchase imports, 0-entry deletion guard, pending Tally queue).");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void VerifyTallyMasterXmlPartyMetadataParsing(string tempRoot)
    {
        var xmlPath = Path.Combine(tempRoot, "tally-party-masters.xml");
        var xml = """
            <ENVELOPE>
              <BODY>
                <IMPORTDATA>
                  <REQUESTDATA>
                    <TALLYMESSAGE>
                      <LEDGER NAME="Bharat Electricals Pvt Ltd">
                        <NAME>Bharat Electricals Pvt Ltd</NAME>
                        <PARENT>Sundry Creditors</PARENT>
                        <MASTERID>9001</MASTERID>
                        <GUID>guid-9001</GUID>
                        <ALTERID>45</ALTERID>
                        <COUNTRYOFRESIDENCE>India</COUNTRYOFRESIDENCE>
                        <LEDSTATENAME>Karnataka</LEDSTATENAME>
                        <PINCODE>560001</PINCODE>
                        <INCOMETAXNUMBER>AAACB1234F</INCOMETAXNUMBER>
                        <ADDRESS.LIST>
                          <ADDRESS>42 MG Road</ADDRESS>
                          <ADDRESS>Bengaluru</ADDRESS>
                        </ADDRESS.LIST>
                        <LEDGSTREGDETAILS.LIST>
                          <APPLICABLEFROM>20250401</APPLICABLEFROM>
                          <GSTIN>29AAACB1234F1Z5</GSTIN>
                        </LEDGSTREGDETAILS.LIST>
                      </LEDGER>
                    </TALLYMESSAGE>
                    <TALLYMESSAGE>
                      <LEDGER NAME="Sri Lakshmi Agencies">
                        <NAME>Sri Lakshmi Agencies</NAME>
                        <PARENT>Sundry Debtors</PARENT>
                        <MASTERID>9002</MASTERID>
                        <GUID>guid-9002</GUID>
                        <ALTERID>12</ALTERID>
                        <ADDRESS.LIST>
                          <ADDRESS>NA</ADDRESS>
                        </ADDRESS.LIST>
                      </LEDGER>
                    </TALLYMESSAGE>
                  </REQUESTDATA>
                </IMPORTDATA>
              </BODY>
            </ENVELOPE>
            """;
        File.WriteAllText(xmlPath, xml, Encoding.UTF8);

        var parsed = new TallyMasterImportService().Parse(xmlPath, 1, "2025-26", "Fixture Co");
        var bharat = parsed.Records.FirstOrDefault(m => m.Name == "Bharat Electricals Pvt Ltd");
        var lakshmi = parsed.Records.FirstOrDefault(m => m.Name == "Sri Lakshmi Agencies");
        Check(bharat is not null &&
              bharat.Gstin == "29AAACB1234F1Z5" &&
              bharat.Pan == "AAACB1234F" &&
              bharat.State == "Karnataka" &&
              bharat.Country == "India" &&
              bharat.Pincode == "560001" &&
              bharat.Address1 == "42 MG Road" &&
              bharat.Address2 == "Bengaluru",
            $"Expected full party metadata parsed from Tally XML, got GSTIN={bharat?.Gstin}, State={bharat?.State}, Pin={bharat?.Pincode}, Addr1={bharat?.Address1}.");
        Check(lakshmi is not null && string.IsNullOrEmpty(lakshmi.Gstin) && lakshmi.Address1 == "NA",
            "Expected no-GSTIN Tally ledger parsed cleanly with placeholder address.");
    }

    private static void VerifyNameFirstAndGstinMatchingRules()
    {
        PartyLedgerCandidate[] candidates =
        [
            new(10, "Sri Ganesh Traders Private Limited", "Sundry Creditors", "TM-10", "", "", "", "", "", "", "", "", true, null),
            new(11, "Alpha Industrial Corp", "Sundry Creditors", "TM-11", "29AAACA1111A1Z5", "AAACA1111A", "Karnataka", "India", "560001", "10 Park Rd", "", "", true, null),
            new(12, "Ambiguous Co", "Sundry Creditors", "TM-12", "", "", "", "", "", "", "", "", true, null),
            new(13, "Ambiguous Company", "Sundry Creditors", "TM-13", "", "", "", "", "", "", "", "", true, null),
            new(14, "Sunrise Hardware Mart", "Sundry Creditors", "TM-14", "", "", "", "", "", "", "", "", true, null)
        ];

        // 1. Name-first match when Tally ledger has NO GSTIN
        var m1 = PartyLedgerMatcher.Match("M/s. Shree Ganesh Traders Pvt. Ltd.", "29AAACS9999K1Z2", [], candidates);
        Check(m1.Kind == PartyLedgerMatchKind.NormalizedBusinessName &&
              m1.TargetLedgerName == "Sri Ganesh Traders Private Limited" &&
              PartyLedgerMatcher.IsAutoApplicable(m1.Kind),
            $"Expected unique business-name match to no-GSTIN Tally ledger, got {m1.Kind} -> '{m1.TargetLedgerName}'.");

        // 2. GSTIN match across completely different trade name vs legal name
        var m2 = PartyLedgerMatcher.Match("Alpha Store BLR", "29AAACA1111A1Z5", [], candidates);
        Check(m2.Kind == PartyLedgerMatchKind.ExactGstin && m2.TargetLedgerName == "Alpha Industrial Corp",
            $"Expected ExactGstin match, got {m2.Kind} -> '{m2.TargetLedgerName}'.");

        // 3. Different valid GSTIN conflict guard must block silent auto-match on same name
        var m3 = PartyLedgerMatcher.Match("Alpha Industrial Corp", "27BBBBB2222B1Z5", [], candidates);
        Check(m3.Kind != PartyLedgerMatchKind.ExactTallyName && !PartyLedgerMatcher.IsAutoApplicable(m3.Kind),
            "Expected conflicting 15-char GSTINs never to auto-match.");

        // 4. Ambiguous normalized name must not auto-apply (returns fuzzy suggestion or unmatched)
        var m4 = PartyLedgerMatcher.Match("M/s Ambiguous Co", "", [], candidates);
        Check(!PartyLedgerMatcher.IsAutoApplicable(m4.Kind),
            $"Expected ambiguous normalized candidates not to auto-apply, got {m4.Kind}.");

        // 5. Fuzzy typo only produces non-auto FuzzySuggestion
        var m5 = PartyLedgerMatcher.Match("Sunrise Hardwre Marts", "", [], candidates);
        Check(m5.Kind == PartyLedgerMatchKind.FuzzySuggestion && !PartyLedgerMatcher.IsAutoApplicable(m5.Kind),
            $"Expected typo match to stay FuzzySuggestion (review only), got {m5.Kind}.");

        // 6. Explicit SavedRule always overrides heuristics
        PartyLedgerMappingRule[] rules =
        [
            new(1, 1, "2025-26", "Purchase", "Custom Portal Vendor", "customportalvendor", "CUSTOMPORTALVENDOR", "", "Sunrise Hardware Mart", "TM-14", DateTime.UtcNow)
        ];
        var m6 = PartyLedgerMatcher.Match("Custom Portal Vendor", "", rules, candidates);
        Check(m6.Kind == PartyLedgerMatchKind.SavedRule && m6.TargetLedgerName == "Sunrise Hardware Mart",
            $"Expected SavedRule match, got {m6.Kind} -> '{m6.TargetLedgerName}'.");
    }

    private static void VerifyPartyMetadataMergerPreservationAndRepair()
    {
        var liveTally = new MasterRecord
        {
            PersistentId = 100,
            ClientId = 1,
            FinancialYear = "2025-26",
            Name = "LIVE TALLY PARTNER",
            Parent = "Sundry Creditors",
            Type = "Ledger",
            Source = "Live Tally",
            Gstin = "",
            Pan = "1234",
            State = "NA",
            Country = "",
            Pincode = "000000",
            Address1 = "LIVE TALLY ADDRESS"
        };

        var confirmed = new PartyConfirmedMetadata(
            Gstin: "29AAACL1234F1Z5",
            Pan: "AAACL1234F",
            State: "Karnataka",
            Country: "India",
            Pincode: "560001",
            Address1: "SHOULD NOT OVERWRITE VALID ADDRESS",
            Address2: "Line 2",
            Address3: "",
            EvidenceLabel: "2B + InvoiceVision");

        var plan = PartyMetadataMerger.BuildPlan(liveTally, confirmed);
        Check(plan.NeedsUpdate &&
              plan.EnrichedMaster.Gstin == "29AAACL1234F1Z5" &&
              plan.EnrichedMaster.Pan == "AAACL1234F" &&
              plan.EnrichedMaster.State == "Karnataka" &&
              plan.EnrichedMaster.Country == "India" &&
              plan.EnrichedMaster.Pincode == "560001" &&
              plan.EnrichedMaster.Address1 == "LIVE TALLY ADDRESS",
            $"Expected improper fields repaired while valid Address1 preserved, got Addr1='{plan.EnrichedMaster.Address1}', GSTIN='{plan.EnrichedMaster.Gstin}'.");

        // Confirm valid Country='India' is NOT treated as placeholder when already complete
        var secondPlan = PartyMetadataMerger.BuildPlan(plan.EnrichedMaster, confirmed);
        Check(!secondPlan.NeedsUpdate,
            $"Expected second merge plan to report no updates needed, got '{secondPlan.Summary}'.");

        // Confirm junk/placeholder address IS repaired
        var junkAddrMaster = new MasterRecord
        {
            PersistentId = 101,
            Name = "JUNK MASTER",
            Parent = "Sundry Creditors",
            Type = "Ledger",
            Source = "Live Tally",
            Address1 = "NA"
        };
        var junkPlan = PartyMetadataMerger.BuildPlan(junkAddrMaster, confirmed);
        Check(junkPlan.NeedsUpdate && junkPlan.EnrichedMaster.Address1 == "SHOULD NOT OVERWRITE VALID ADDRESS",
            $"Expected placeholder address 'NA' repaired from confirmed info, got '{junkPlan.EnrichedMaster.Address1}'.");
    }

    private static void VerifyFutureImportsAndXmlSkipBehavior()
    {
        var clients = new SqliteClientRepository();
        clients.Initialize();
        var client = clients.Save(new ClientProfile
        {
            ClientCode = "PLM-01",
            ClientName = "Party Mapping Test Co",
            Gstin = "29ZZZZZ9999Z1Z5",
            Pan = "ZZZZZ9999Z",
            FinancialYear = "2025-26"
        });

        var masters = new SqliteMasterRepository();
        masters.Initialize();
        masters.Upsert(client.Id, "2025-26",
        [
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Sri Balaji Enterprises Pvt Ltd",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Live Tally",
                TallyMasterId = "TM-501",
                Gstin = ""
            },
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Southern Retail Mart",
                Parent = "Sundry Debtors",
                Type = "Ledger",
                Source = "Live Tally",
                TallyMasterId = "TM-502",
                Gstin = "29AAACS4444D1Z5"
            },
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Tally Matched Customer",
                Parent = "Sundry Debtors",
                Type = "Ledger",
                Source = "Live Tally",
                TallyMasterId = "TM-503",
                Gstin = "29AAACT5555E1Z5"
            }
        ], markUserEdited: false);

        var mappingRepo = new SqlitePartyLedgerMappingRepository();
        mappingRepo.Initialize();
        mappingRepo.SaveRules(client.Id, "2025-26", GstAccountLedgerModules.Purchase,
        [
            new PartyLedgerMappingRule(
                0, client.Id, "2025-26", GstAccountLedgerModules.Purchase,
                "Portal Alias Vendor", "portalaliasvendor", "PORTALALIASVENDOR", "",
                "Sri Balaji Enterprises Pvt Ltd", "TM-501", DateTime.UtcNow)
        ]);

        var purchaseRepo = new SqlitePurchaseRecordRepository(ApplicationDataPaths.DatabasePath);
        purchaseRepo.Initialize();
        purchaseRepo.SaveManualImport(client.Id, "2025-26", new PurchaseManualImportResult
        {
            SourcePath = "manual-pur.xlsx",
            PurchaseRows = 2,
            Records =
            [
                new PurchaseImportRecord
                {
                    ClientGstin = client.Gstin!, CompanyName = client.ClientName,
                    SupplierName = "Portal Alias Vendor", SupplierGstin = "29AAACB5555B1Z5",
                    DocumentNumber = "P-101", DocumentDate = new DateTime(2025, 5, 1), GstDate = new DateTime(2025, 5, 1),
                    TaxableValue = 1000m, DocumentValue = 1180m, Destination = "Purchase"
                },
                new PurchaseImportRecord
                {
                    ClientGstin = client.Gstin!, CompanyName = client.ClientName,
                    SupplierName = "M/s. Shree Balaji Enterprises", SupplierGstin = "",
                    DocumentNumber = "P-102", DocumentDate = new DateTime(2025, 5, 2), GstDate = new DateTime(2025, 5, 2),
                    TaxableValue = 500m, DocumentValue = 590m, Destination = "Purchase"
                }
            ]
        }, false);

        var savedPurchases = purchaseRepo.GetRecords(client.Id, "2025-26");
        Check(savedPurchases.Count == 2 &&
              savedPurchases.All(r => r.SupplierName == "Sri Balaji Enterprises Pvt Ltd"),
            $"Expected both Purchase rows auto-mapped to Live Tally supplier, got [{string.Join(", ", savedPurchases.Select(r => r.SupplierName))}].");

        var salesRepo = new SqliteSalesRecordRepository(ApplicationDataPaths.DatabasePath);
        salesRepo.Initialize();
        salesRepo.SaveManualImport(client.Id, "2025-26", new SalesManualImportResult
        {
            SourcePath = "manual-sal.xlsx",
            SalesRows = 2,
            Records =
            [
                new SalesImportRecord
                {
                    ClientGstin = client.Gstin!, CompanyName = client.ClientName,
                    CustomerName = "Different Retail Name", CustomerGstin = "29AAACS4444D1Z5",
                    DocumentNumber = "S-101", DocumentDate = new DateTime(2025, 5, 3), GstDate = new DateTime(2025, 5, 3),
                    TaxableValue = 2000m, DocumentValue = 2360m, Destination = "Sales", SourceOrigin = "GSTR-1"
                },
                new SalesImportRecord
                {
                    ClientGstin = client.Gstin!, CompanyName = client.ClientName,
                    CustomerName = "Untouched Tally XML Party", CustomerGstin = "29AAACT5555E1Z5",
                    DocumentNumber = "S-102", DocumentDate = new DateTime(2025, 5, 4), GstDate = new DateTime(2025, 5, 4),
                    TaxableValue = 2000m, DocumentValue = 2360m, Destination = "Sales", SourceOrigin = "Tally Voucher XML"
                }
            ]
        }, false);

        var savedSales = salesRepo.GetRecords(client.Id, "2025-26");
        var gstr1Row = savedSales.First(r => r.DocumentNumber == "S-101");
        var tallyXmlRow = savedSales.First(r => r.DocumentNumber == "S-102");
        Check(gstr1Row.CustomerName == "Southern Retail Mart" &&
              tallyXmlRow.CustomerName == "Untouched Tally XML Party",
            $"Expected GSTIN-matched GSTR-1 row updated ('{gstr1Row.CustomerName}') and Tally XML row untouched ('{tallyXmlRow.CustomerName}').");
    }

    private static void VerifyZeroEntryArchiveAndDeleteProtection()
    {
        var clients = new SqliteClientRepository();
        var client = clients.GetAll(includeArchived: false).First();
        var masters = new SqliteMasterRepository();

        masters.Upsert(client.Id, "2025-26",
        [
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Unused Zero Entry Vendor",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Manual"
            }
        ], markUserEdited: false);

        var unused = masters.Get(client.Id, "2025-26", includeArchived: true)
            .First(m => m.Name == "Unused Zero Entry Vendor");
        Check(masters.ArchiveAndDeleteZeroEntryLocalMaster(client.Id, "2025-26", unused.PersistentId),
            "Expected 0-entry local master to be archived and deleted.");
        Check(masters.Get(client.Id, "2025-26", includeArchived: true)
            .All(m => m.PersistentId != unused.PersistentId),
            "Deleted 0-entry master still present in Masters table.");

        // Now insert a master that IS referenced by a Purchase row -> must refuse deletion!
        masters.Upsert(client.Id, "2025-26",
        [
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Referenced Vendor Ledger",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Manual"
            }
        ], markUserEdited: false);
        var purchaseRepo = new SqlitePurchaseRecordRepository(ApplicationDataPaths.DatabasePath);
        purchaseRepo.SaveManualImport(client.Id, "2025-26", new PurchaseManualImportResult
        {
            SourcePath = "ref-pur.xlsx",
            PurchaseRows = 1,
            Records =
            [
                new PurchaseImportRecord
                {
                    ClientGstin = client.Gstin!, CompanyName = client.ClientName,
                    SupplierName = "Referenced Vendor Ledger", SupplierGstin = "",
                    DocumentNumber = "REF-1", DocumentDate = new DateTime(2025, 6, 1), GstDate = new DateTime(2025, 6, 1),
                    TaxableValue = 100m, DocumentValue = 118m, Destination = "Purchase"
                }
            ]
        }, false);

        var usedMaster = masters.Get(client.Id, "2025-26", includeArchived: false)
            .First(m => m.Name == "Referenced Vendor Ledger");
        Check(!masters.ArchiveAndDeleteZeroEntryLocalMaster(client.Id, "2025-26", usedMaster.PersistentId),
            "Expected referenced ledger NOT to be deleted.");
    }

    private static void VerifyPendingTallyMetadataUpdateQueue()
    {
        var repo = new SqlitePartyLedgerMappingRepository();
        var pendingId = repo.QueuePendingTallyMetadataUpdate(
            1, "2025-26", "COMP-KEY-1",
            new MasterRecord
            {
                PersistentId = 777,
                ClientId = 1,
                FinancialYear = "2025-26",
                Name = "Sri Balaji Enterprises Pvt Ltd",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Gstin = "29AAACB7777K1Z5",
                Pan = "AAACB7777K",
                State = "Karnataka",
                Country = "India",
                Pincode = "560002",
                Address1 = "12 MG Road"
            });
        var pending = repo.GetPendingTallyMetadataUpdates(1, "2025-26", "COMP-KEY-1");
        Check(pending.Count == 1 && pending[0].Id == pendingId && pending[0].Gstin == "29AAACB7777K1Z5",
            "Expected queued Tally metadata update row.");
        repo.MarkPendingTallyMetadataUpdateStatus(pendingId, "Completed");
        Check(repo.GetPendingTallyMetadataUpdates(1, "2025-26", "COMP-KEY-1").Count == 0,
            "Completed pending update should no longer appear in active queue.");
    }

    private static void VerifyMasterMergeCarriesPartyMetadata()
    {
        var clients = new SqliteClientRepository();
        var client = clients.GetAll(includeArchived: false).First();
        var masters = new SqliteMasterRepository();

        masters.Upsert(client.Id, "2025-26",
        [
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Metro Cash & Carry",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Manual",
                Gstin = "29AACCM4684P1ZN",
                Pan = "AACCM4684P",
                State = "Karnataka",
                Country = "India",
                Pincode = "560001",
                Address1 = "Plot 5, Industrial Area",
                Address2 = "Yeshwanthpur, Bengaluru"
            },
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Metro",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Manual",
                Address1 = "NA"
            },
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Valid Preserve Source",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Manual",
                Gstin = "29AAACV1234K1Z5",
                Pincode = "560099",
                Address1 = "Overwrite Attempt"
            },
            new MasterRecord
            {
                ClientId = client.Id,
                FinancialYear = "2025-26",
                Name = "Valid Preserve Target",
                Parent = "Sundry Creditors",
                Type = "Ledger",
                Source = "Manual",
                Pincode = "560002",
                Address1 = "Existing Valid Address"
            }
        ], markUserEdited: false);

        var all = masters.Get(client.Id, "2025-26", includeArchived: false);
        var fromMetro = all.First(m => m.Name == "Metro Cash & Carry");
        var intoMetro = all.First(m => m.Name == "Metro");
        masters.MergeLocalDuplicatePair(client.Id, "2025-26", fromMetro.PersistentId, intoMetro.PersistentId);

        var mergedMetro = masters.Get(client.Id, "2025-26", includeArchived: false)
            .First(m => m.PersistentId == intoMetro.PersistentId);
        Check(mergedMetro.Gstin == "29AACCM4684P1ZN" &&
              mergedMetro.Pan == "AACCM4684P" &&
              mergedMetro.State == "Karnataka" &&
              mergedMetro.Pincode == "560001" &&
              mergedMetro.Address1 == "Plot 5, Industrial Area" &&
              mergedMetro.Address2 == "Yeshwanthpur, Bengaluru",
            $"Expected Master merge to carry full Address/Pincode/GSTIN/PAN/State from FROM to INTO, got Gstin={mergedMetro.Gstin}, Pin={mergedMetro.Pincode}, Addr1={mergedMetro.Address1}, Addr2={mergedMetro.Address2}.");

        var fromPreserve = all.First(m => m.Name == "Valid Preserve Source");
        var intoPreserve = all.First(m => m.Name == "Valid Preserve Target");
        masters.MergeLocalDuplicatePair(client.Id, "2025-26", fromPreserve.PersistentId, intoPreserve.PersistentId);

        var preserved = masters.Get(client.Id, "2025-26", includeArchived: false)
            .First(m => m.PersistentId == intoPreserve.PersistentId);
        Check(preserved.Gstin == "29AAACV1234K1Z5" &&
              preserved.Pincode == "560002" &&
              preserved.Address1 == "Existing Valid Address",
            $"Expected Master merge to fill missing GSTIN while preserving valid INTO Address/Pincode, got Gstin={preserved.Gstin}, Pin={preserved.Pincode}, Addr1={preserved.Address1}.");
    }

    private static void VerifyTallyUpsertApplicableFromXml()
    {
        var company = new AccountingAutomationHub.Domain.Tally.TallyCompanyInfo
        {
            Name = "Fixture Co",
            StartingFrom = "20250401"
        };
        var master = new MasterRecord
        {
            Name = "Test Party",
            Parent = "Sundry Creditors",
            Type = "Ledger",
            Gstin = "29AAACT1111A1Z5",
            State = "Karnataka",
            Country = "India",
            Address1 = "Line 1",
            Address2 = "Bengaluru",
            Pincode = "560001"
        };
        var xml = TallyHttpService.BuildUpsertAccountingMasterXml(company, master, "Alter");
        var topAddrIdx = xml.IndexOf("<ADDRESS.LIST TYPE=\"String\">", StringComparison.Ordinal);
        var nameIdx = xml.IndexOf("<NAME>Test Party</NAME>", StringComparison.Ordinal);
        var mailingIdx = xml.IndexOf("<LEDMAILINGDETAILS.LIST>", StringComparison.Ordinal);
        var mailingAddrIdx = mailingIdx >= 0
            ? xml.IndexOf("<ADDRESS.LIST TYPE=\"String\">", mailingIdx, StringComparison.Ordinal)
            : -1;
        Check(xml.Contains("<APPLICABLEFROM>20250401</APPLICABLEFROM>", StringComparison.Ordinal) &&
              xml.Contains("<PARTYGSTIN>29AAACT1111A1Z5</PARTYGSTIN>", StringComparison.Ordinal) &&
              xml.Contains("<STATENAME>Karnataka</STATENAME>", StringComparison.Ordinal) &&
              xml.Contains("<STATE>Karnataka</STATE>", StringComparison.Ordinal) &&
              xml.Contains("<PINCODE>560001</PINCODE>", StringComparison.Ordinal) &&
              xml.Contains("<ADDRESS>Line 1</ADDRESS>", StringComparison.Ordinal) &&
              xml.Contains("<ADDRESS>Bengaluru</ADDRESS>", StringComparison.Ordinal) &&
              topAddrIdx >= 0 && nameIdx > topAddrIdx && mailingAddrIdx > mailingIdx,
            $"Expected Tally Alter XML to include <ADDRESS.LIST TYPE=\"String\"> before <NAME> and inside <LEDMAILINGDETAILS.LIST>, plus PINCODE/GSTIN/STATE, got: {xml}");
    }

    private static void VerifyV400716CrossModuleInfraLinks(string tempRoot)
    {
        // Fix #3: TallyExcelParityXmlWriter emits ADDRESS.LIST TYPE="String".
        var infraAsm = typeof(TallyHttpService).Assembly;
        var writerType = infraAsm.GetType("AccountingAutomationHub.Infrastructure.Tally.TallyExcelParityXmlWriter")!;
        var specType = infraAsm.GetType("AccountingAutomationHub.Infrastructure.Tally.TallyExcelLedgerMaster")!;
        var spec = Activator.CreateInstance(
            specType,
            "Parity Party", "Sundry Creditors", new DateTime(2025, 4, 1), "Create",
            "29AAACP1234K1Z5", "Karnataka", "India", "560001", "Parity Party",
            "No 10, Residency Rd", "Bengaluru", "",
            false, "", "", "", "", "", null, null, "AAACP1234K")!;
        var parityBuilder = new StringBuilder();
        writerType.GetMethod("AppendLedgerMaster", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [parityBuilder, spec]);
        var parityXml = parityBuilder.ToString();
        Check(parityXml.Contains("<ADDRESS.LIST TYPE=\"String\">", StringComparison.Ordinal),
            "Expected TallyExcelParityXmlWriter to emit <ADDRESS.LIST TYPE=\"String\">.");

        // Fix #5: RewriteLedgerReferences updates GstAccountLedgerMappings, PartyLedgerMappings, PendingTallyPartyMetadataUpdates.
        var clients = new SqliteClientRepository();
        var client = clients.GetAll(includeArchived: false).First();
        var masters = new SqliteMasterRepository();
        masters.Upsert(client.Id, "2025-26",
        [
            new MasterRecord
            {
                ClientId = client.Id, FinancialYear = "2025-26", Name = "Old Vendor Pvt Ltd",
                Parent = "Sundry Creditors", Type = "Ledger", Source = "Manual"
            },
            new MasterRecord
            {
                ClientId = client.Id, FinancialYear = "2025-26", Name = "Canonical Vendor Pvt Ltd",
                Parent = "Sundry Creditors", Type = "Ledger", Source = "Manual"
            }
        ], markUserEdited: false);

        var gstRepo = new SqliteGstAccountLedgerMappingRepository();
        gstRepo.Initialize();
        gstRepo.SaveProfile(client.Id, "2025-26", new GstAccountLedgerMappingProfile(
            GstAccountLedgerModules.Purchase,
            new GstAccountLedgerMappingSettings(),
            [new GstAccountLedgerMappingRule(GstAccountLedgerModules.Purchase, GstAccountLedgerRoles.Purchase, "18", "Any", "Normal", "Old Vendor Pvt Ltd")]));

        var partyRepo = SqlitePartyLedgerMappingRepository.FromConnectionString(masters.ConnectionString);
        partyRepo.UpsertRule(client.Id, "2025-26", GstAccountLedgerModules.Purchase, new PartyLedgerMappingRule(
            0, client.Id, "2025-26", GstAccountLedgerModules.Purchase,
            "OLD VENDOR", "OLDVENDOR", "OLDVENDOR", string.Empty, "Old Vendor Pvt Ltd", string.Empty, DateTime.UtcNow));

        var allAfterUpsert = masters.Get(client.Id, "2025-26", includeArchived: false);
        var oldMaster = allAfterUpsert.First(m => m.Name == "Old Vendor Pvt Ltd");
        var newMaster = allAfterUpsert.First(m => m.Name == "Canonical Vendor Pvt Ltd");
        partyRepo.QueuePendingTallyMetadataUpdate(client.Id, "2025-26", "COMP-716", new MasterRecord
        {
            PersistentId = oldMaster.PersistentId, ClientId = client.Id, FinancialYear = "2025-26",
            Name = "Old Vendor Pvt Ltd", Parent = "Sundry Creditors", Type = "Ledger", Gstin = "29AAACO9999K1Z5"
        });

        masters.MergeLocalDuplicatePair(client.Id, "2025-26", oldMaster.PersistentId, newMaster.PersistentId);
        var mergedProfile = gstRepo.GetProfile(client.Id, "2025-26", GstAccountLedgerModules.Purchase);
        Check(mergedProfile.Rules.Any(r => r.TargetLedgerName == "Canonical Vendor Pvt Ltd"),
            "Expected RewriteLedgerReferences to update GstAccountLedgerMappings.TargetLedgerName.");
        var mergedPartyRules = partyRepo.GetRules(client.Id, "2025-26", GstAccountLedgerModules.Purchase);
        Check(mergedPartyRules.Any(r => r.TargetLedgerName == "Canonical Vendor Pvt Ltd"),
            "Expected RewriteLedgerReferences to update PartyLedgerMappings.TargetLedgerName.");
        var mergedPending = partyRepo.GetPendingTallyMetadataUpdates(client.Id, "2025-26", "COMP-716");
        Check(mergedPending.Any(p => p.LedgerName == "Canonical Vendor Pvt Ltd"),
            "Expected RewriteLedgerReferences to update PendingTallyPartyMetadataUpdates.LedgerName.");

        // Fix #6 (Infra): Banking Suggested Match & Cash Entry consult PartyLedgerMappings without auto-filling Final Ledger.
        var bankingRepo = new SqliteBankingRepository();
        bankingRepo.Initialize();
        var govRepo = new SqliteGovernanceRepository();
        govRepo.Initialize();
        var bankMappingSvc = new BankLedgerMappingService(bankingRepo, masters, govRepo);
        var suggestion = bankMappingSvc.ResolveSuggestionEvidence(client.Id, "2025-26", "OLD VENDOR", string.Empty);
        Check(suggestion.SuggestedLedger == "Canonical Vendor Pvt Ltd" && suggestion.Source == "PartyMapping",
            $"Expected Banking ResolveSuggestionEvidence to suggest Canonical Vendor Pvt Ltd via PartyMapping, got {suggestion.SuggestedLedger} ({suggestion.Source}).");

        var cashService = new CashEntryService(bankingRepo, masters);
        var cashSettings = cashService.EnsureSettings(client.Id, "2025-26");
        var cashEntry = cashService.ValidateAndSave(new CashEntryRecord
        {
            ClientId = client.Id, FinancialYear = "2025-26",
            EntryDate = new DateTime(2025, 5, 10),
            EntryLedger = "OLD VENDOR",
            CommonLedger = cashSettings.DefaultCommonLedger,
            Credit = 500m,
            Narration = "Cash payment to old vendor alias"
        }, cashSettings, save: false);
        Check(cashEntry.Status == "Ready" && cashEntry.EntryLedger == "Canonical Vendor Pvt Ltd",
            $"Expected CashEntryService to resolve party alias to Canonical Vendor Pvt Ltd, got Status={cashEntry.Status}, Ledger={cashEntry.EntryLedger}.");

        // Fix #7 (Infra): ImportHeaderMappingCatalog recognizes new Purchase metadata & IRN columns; Sales Tally XML reads Pincode/PAN.
        var purchaseHeaders = new[] { "Supplier PAN", "Supplier State", "Supplier Pincode", "Supplier Address 1", "Supplier Address 2", "Supplier Address 3", "IRN", "IRN Ack No", "IRN Ack Date" };
        var mappedPurchase = purchaseHeaders.ToDictionary(
            h => h,
            h => ImportHeaderMappingCatalog.ResolveBuiltIn(ImportHeaderMappingCatalog.Purchase, h));
        Check(mappedPurchase["Supplier PAN"] == "SupplierPan" &&
              mappedPurchase["Supplier State"] == "SupplierState" &&
              mappedPurchase["Supplier Pincode"] == "SupplierPincode" &&
              mappedPurchase["Supplier Address 1"] == "SupplierAddressLine1" &&
              mappedPurchase["Supplier Address 2"] == "SupplierAddressLine2" &&
              mappedPurchase["Supplier Address 3"] == "SupplierAddressLine3" &&
              mappedPurchase["IRN"] == "Irn" &&
              mappedPurchase["IRN Ack No"] == "IrnAcknowledgementNumber" &&
              mappedPurchase["IRN Ack Date"] == "IrnAcknowledgementDate",
            "Expected ImportHeaderMappingCatalog Purchase mapping to recognize all 9 new metadata/IRN fields.");

        var xmlSalesPath = Path.Combine(tempRoot, "tally-sales-pin-pan.xml");
        File.WriteAllText(xmlSalesPath, """
            <ENVELOPE>
              <HEADER>
                <TALLYREQUEST>Import Data</TALLYREQUEST>
                <TYPE>Data</TYPE>
                <ID>Vouchers</ID>
              </HEADER>
              <BODY>
                <IMPORTDATA>
                  <REQUESTDATA>
                    <TALLYMESSAGE>
                      <LEDGER NAME="Omega Customers Pvt Ltd">
                        <PARENT>Sundry Debtors</PARENT>
                        <PARTYGSTIN>29AAACO1234F1Z5</PARTYGSTIN>
                        <INCOMETAXNUMBER>AAACO1234F</INCOMETAXNUMBER>
                        <STATENAME>Karnataka</STATENAME>
                        <PINCODE>560042</PINCODE>
                        <ADDRESS.LIST TYPE="String"><ADDRESS>Suite 9</ADDRESS></ADDRESS.LIST>
                      </LEDGER>
                    </TALLYMESSAGE>
                    <TALLYMESSAGE>
                      <VOUCHER VCHTYPE="Sales">
                        <DATE>20250515</DATE>
                        <VOUCHERTYPENAME>Sales</VOUCHERTYPENAME>
                        <VOUCHERNUMBER>SL-716</VOUCHERNUMBER>
                        <ALLLEDGERENTRIES.LIST>
                          <LEDGERNAME>Omega Customers Pvt Ltd</LEDGERNAME>
                          <ISDEEMEDPOSITIVE>Yes</ISDEEMEDPOSITIVE>
                          <AMOUNT>-1180.00</AMOUNT>
                        </ALLLEDGERENTRIES.LIST>
                        <ALLLEDGERENTRIES.LIST>
                          <LEDGERNAME>Sales @ 18%</LEDGERNAME>
                          <ISDEEMEDPOSITIVE>No</ISDEEMEDPOSITIVE>
                          <AMOUNT>1000.00</AMOUNT>
                        </ALLLEDGERENTRIES.LIST>
                        <ALLLEDGERENTRIES.LIST>
                          <LEDGERNAME>CGST</LEDGERNAME>
                          <ISDEEMEDPOSITIVE>No</ISDEEMEDPOSITIVE>
                          <AMOUNT>90.00</AMOUNT>
                        </ALLLEDGERENTRIES.LIST>
                        <ALLLEDGERENTRIES.LIST>
                          <LEDGERNAME>SGST</LEDGERNAME>
                          <ISDEEMEDPOSITIVE>No</ISDEEMEDPOSITIVE>
                          <AMOUNT>90.00</AMOUNT>
                        </ALLLEDGERENTRIES.LIST>
                      </VOUCHER>
                    </TALLYMESSAGE>
                  </REQUESTDATA>
                </IMPORTDATA>
              </BODY>
            </ENVELOPE>
            """, Encoding.UTF8);
        var xmlSalesResult = new SalesManualImportService().Import(
            xmlSalesPath, client.Id, "29AAACF0001A1Z5", "Fixture Co", "2025-26",
            new Dictionary<string, string>(), "Regular", "Auto");
        Check(xmlSalesResult.Records.Count == 1 &&
              xmlSalesResult.Records[0].CustomerPan == "AAACO1234F" &&
              xmlSalesResult.Records[0].PartyPincode == "560042",
            $"Expected Sales Tally XML import to preserve CustomerPan and PartyPincode, got PAN={xmlSalesResult.Records.FirstOrDefault()?.CustomerPan}, Pin={xmlSalesResult.Records.FirstOrDefault()?.PartyPincode}.");

        // Fix #11: GstinProfileLookupService.TryGetCachedProfile returns cached profile synchronously.
        var gstLookup = new GstinProfileLookupService();
        gstLookup.Initialize();
        using (var conn = SqliteConnectionPolicy.Open(masters.ConnectionString))
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = """
                INSERT OR REPLACE INTO GstinProfileCache(Gstin, LegalName, TradeName, Pan, State, SourceType, UpdatedUtc)
                VALUES ('29AAACW8888M1Z5', 'Wingate Logistics Ltd', 'Wingate Logistics', 'AAACW8888M', 'Karnataka', 'Cache', $u);
                """;
            ins.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            ins.ExecuteNonQuery();
        }
        var cachedProfile = gstLookup.TryGetCachedProfile("29AAACW8888M1Z5");
        Check(cachedProfile is not null && cachedProfile.Pan == "AAACW8888M" && cachedProfile.State == "Karnataka",
            "Expected TryGetCachedProfile to return cached GSTIN profile PAN and State synchronously.");

        // Fix #8: ClientYearDataResetService clears all 5 mapping/pending tables.
        var tallyRepo = new SqliteTallyRepository(masters.ConnectionString);
        tallyRepo.Initialize();
        masters.QueuePendingTallyMasterMerge(client.Id, "2025-26", "COMP-716", oldMaster, newMaster, 0m);
        new ClientYearDataResetService().Clear(client.Id, "2025-26");
        Check(partyRepo.GetRules(client.Id, "2025-26", GstAccountLedgerModules.Purchase).Count == 0 &&
              partyRepo.GetPendingTallyMetadataUpdates(client.Id, "2025-26", "COMP-716").Count == 0 &&
              gstRepo.GetProfile(client.Id, "2025-26", GstAccountLedgerModules.Purchase).Rules.Count == 0 &&
              masters.GetUnresolvedPendingTallyMasterMerges(client.Id, "2025-26", "COMP-716").Count == 0,
            "Expected ClientYearDataResetService.Clear to clear PartyLedgerMappings, PendingTallyPartyMetadataUpdates, PendingTallyMasterMerges, and GstAccountLedgerMappings.");

        Console.WriteLine("PASS: v4.0.0.716 Infrastructure cross-module link checks (Fixes #3, #5, #6-Infra, #7, #8, #11-Cache).");
    }
}
