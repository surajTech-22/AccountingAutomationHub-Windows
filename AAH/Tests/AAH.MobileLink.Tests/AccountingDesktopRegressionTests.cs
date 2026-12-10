using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

internal static class AccountingDesktopRegressionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("ASSERTION FAILED: " + message);
    }

    public static void Run()
    {
        TestNumericExcelExport();
        TestRedactedPreferencesExportImport();
        TestGstr1JsonClassifierNotPurchase();
        TestPreviousFyMasterClonePreservesIdentity();
        TestMobileInvoiceAdditionalGstins();
        TestBankOcrRemoteGpuRuntimeInspect();
        TestLanPollingRateLimitBucket();
        TestCashNegativeDaySummaryAndFaDeletionBase();
        TestNetworkSnapshotLruCache8Slots();
        Console.WriteLine("PASS all v4.0.0.721 Accounting desktop regression tests.");
    }

    private static void TestNumericExcelExport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-dt-xlsx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var xlsxPath = Path.Combine(tempDir, "report.xlsx");
            var rows = new[]
            {
                new AccountingReportRow
                {
                    Particulars = "Sales A/c",
                    Debit = 1234.56m,
                    Credit = 0m,
                    Count = 7
                }
            };
            var cols = new[]
            {
                new AccountingReportExportService.Column("Particulars", nameof(AccountingReportRow.Particulars)),
                new AccountingReportExportService.Column("Debit", nameof(AccountingReportRow.Debit)),
                new AccountingReportExportService.Column("Credit", nameof(AccountingReportRow.Credit)),
                new AccountingReportExportService.Column("Count", nameof(AccountingReportRow.Count))
            };
            AccountingReportExportService.ExportXlsx(xlsxPath, "Trial Balance", rows, cols);

            using var zip = ZipFile.OpenRead(xlsxPath);
            using var stylesReader = new StreamReader(zip.GetEntry("xl/styles.xml")!.Open());
            var stylesXml = stylesReader.ReadToEnd();
            Check(stylesXml.Contains("numFmtId=\"164\"") && stylesXml.Contains("#,##0.00") &&
                  stylesXml.Contains("numFmtId=\"165\"") && stylesXml.Contains("#,##0"),
                "xl/styles.xml missing numeric format styles 164/165.");

            using var sheetReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var doc = XDocument.Parse(sheetReader.ReadToEnd());
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var row3 = doc.Descendants(ns + "row").First(r => r.Attribute("r")?.Value == "3");
            var cells = row3.Elements(ns + "c").ToDictionary(c => c.Attribute("r")!.Value, c => c);

            Check(cells["A3"].Attribute("t")?.Value == "inlineStr", "String cell A3 should remain inlineStr.");
            Check(cells["B3"].Attribute("t")?.Value == "n" && cells["B3"].Attribute("s")?.Value == "2" &&
                  cells["B3"].Element(ns + "v")?.Value == "1234.56",
                $"Debit decimal cell B3 expected t=n s=2 v=1234.56, got {cells["B3"]}");
            Check(cells["D3"].Attribute("t")?.Value == "n" && cells["D3"].Attribute("s")?.Value == "3" &&
                  cells["D3"].Element(ns + "v")?.Value == "7",
                $"Count integer cell D3 expected t=n s=3 v=7, got {cells["D3"]}");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void TestRedactedPreferencesExportImport()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-pref-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var repo = new SqliteApplicationPreferenceRepository();
            repo.Initialize();
            var prefs = new ApplicationPreferenceService(repo);

            prefs.Set(ApplicationSettingKeys.BankOcrRemoteGpuApiKey, "secret-api-key-999");
            prefs.Set(ApplicationSettingKeys.SecurityLanCertificateThumbprint, "THUMB-LAN-1");
            prefs.Set(ApplicationSettingKeys.SecurityLanCaCertificateThumbprint, "THUMB-CA-1");
            prefs.Set(ApplicationSettingKeys.SecurityServerSecretCertificateThumbprint, "THUMB-SRV-1");
            prefs.Set(ApplicationSettingKeys.BankOcrRemoteGpuUrl, "http://192.168.1.50:8082/v1");

            var exported = prefs.ExportKnownSettings();
            Check(exported.ContainsKey(ApplicationSettingKeys.BankOcrRemoteGpuUrl),
                "Non-secret setting URL missing from ExportKnownSettings.");
            Check(!exported.ContainsKey(ApplicationSettingKeys.BankOcrRemoteGpuApiKey) &&
                  !exported.ContainsKey(ApplicationSettingKeys.SecurityLanCertificateThumbprint) &&
                  !exported.ContainsKey(ApplicationSettingKeys.SecurityLanCaCertificateThumbprint) &&
                  !exported.ContainsKey(ApplicationSettingKeys.SecurityServerSecretCertificateThumbprint),
                "ExportKnownSettings must redact secret API key and certificate thumbprint keys.");

            prefs.ImportKnownSettings(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ApplicationSettingKeys.BankOcrRemoteGpuApiKey] = "overwritten-secret",
                [ApplicationSettingKeys.SecurityLanCertificateThumbprint] = "OVERWRITTEN-THUMB",
                [ApplicationSettingKeys.BankOcrRemoteGpuUrl] = "http://192.168.1.99:8082/v1"
            });

            Check(prefs.Get(ApplicationSettingKeys.BankOcrRemoteGpuApiKey) == "secret-api-key-999" &&
                  prefs.Get(ApplicationSettingKeys.SecurityLanCertificateThumbprint) == "THUMB-LAN-1",
                "ImportKnownSettings must never overwrite secret keys.");
            Check(prefs.Get(ApplicationSettingKeys.BankOcrRemoteGpuUrl) == "http://192.168.1.99:8082/v1",
                "ImportKnownSettings must import allowed non-secret keys.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestGstr1JsonClassifierNotPurchase()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-dt-cls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var gstr1Path = Path.Combine(tempDir, "portal_return.json");
            File.WriteAllText(gstr1Path, "{\"gstin\":\"29ABCDE1234F1Z5\",\"fp\":\"052026\",\"b2cs\":[{\"sply_ty\":\"INTRA\",\"rt\":18,\"txval\":1000}],\"doc_issue\":{\"doc_det\":[]}}");

            var classifier = new AutomationFileClassifier();
            var classified = classifier.Classify(gstr1Path);
            Check(classified.Kind == AutomationFileKind.Sales,
                $"Expected GSTR-1 b2cs/doc_issue JSON to classify as Sales, got {classified.Kind} ({classified.Reason}).");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void TestPreviousFyMasterClonePreservesIdentity()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-prevfy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;
            var cs = $"Data Source={dbPath};Pooling=False;";

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            clients.Save(new ClientProfile { ClientCode = "CLONE721-24", ClientName = "Carry Fwd Co", Gstin = "29CLONE1234F1Z5", FinancialYear = "2024-25" });
            var target = clients.Save(new ClientProfile { ClientCode = "CLONE721-25", ClientName = "Carry Fwd Co", Gstin = "29CLONE1234F1Z5", FinancialYear = "2025-26" });

            var masters = new SqliteMasterRepository(cs);
            masters.Initialize();
            var prev = clients.GetAll(includeArchived: false).Single(c => c.ClientCode == "CLONE721-24");
            masters.Upsert(prev.Id, prev.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = prev.Id, FinancialYear = prev.FinancialYear, Type = "Ledger",
                    Name = "Sunrise Supplies", Parent = "Sundry Creditors",
                    Gstin = "29AAACS1234F1Z5", Pan = "AAACS1234F", State = "Karnataka",
                    Country = "India", Pincode = "560001",
                    Address1 = "No 12 MG Road", Address2 = "Indiranagar", Address3 = "Bengaluru"
                }
            ]);

            var stock = new SqliteStockMasterRepository();
            stock.Initialize();
            var importer = new PreviousFinancialYearMasterImportService(clients, masters, stock);
            var res = importer.Import(target);
            Check(res.AccountingMasters >= 1, $"Expected at least 1 carried-forward master, got {res.AccountingMasters}.");

            var cloned = masters.Get(target.Id, target.FinancialYear, false, "Sunrise Supplies").Single();
            Check(cloned.Gstin == "29AAACS1234F1Z5" && cloned.Pan == "AAACS1234F" &&
                  cloned.State == "Karnataka" && cloned.Country == "India" &&
                  cloned.Pincode == "560001" && cloned.Address1 == "No 12 MG Road" &&
                  cloned.Address2 == "Indiranagar" && cloned.Address3 == "Bengaluru",
                $"CloneMaster failed to preserve identity fields: GSTIN={cloned.Gstin}, PAN={cloned.Pan}, Pin={cloned.Pincode}, Addr1={cloned.Address1}.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static string MakeValidGstin(string prefix14)
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var sum = 0;
        for (var i = 0; i < 14; i++)
        {
            var code = alphabet.IndexOf(prefix14[13 - i]);
            var product = code * (i % 2 == 0 ? 2 : 1);
            sum += product / 36 + product % 36;
        }
        return prefix14 + alphabet[(36 - sum % 36) % 36];
    }

    private static void TestMobileInvoiceAdditionalGstins()
    {
        var primaryClient = MakeValidGstin("29ABCDE1234F1Z");
        var branchClient = MakeValidGstin("27ABCDE1234F1Z");
        var buyerGstin = MakeValidGstin("33ZZZZZ9999Z1Z");

        var selection = MobileInvoicePartyIdentityResolver.Select(
            clientGstin: primaryClient,
            additionalClientGstins: [branchClient],
            supplierName: "Mumbai Branch Self",
            supplierGstin: branchClient,
            buyerName: "Southern Customer",
            buyerGstin: buyerGstin,
            requestedDirection: null);

        Check(selection.Direction == "Sales" &&
              selection.ClientIdentityMatched &&
              selection.CounterpartyGstin == buyerGstin,
            $"Expected client's additional GSTIN {branchClient} to resolve direction=Sales & Buyer={buyerGstin}, got {selection.Direction}/{selection.ClientIdentityMatched}/{selection.CounterpartyGstin}.");
    }

    private static void TestBankOcrRemoteGpuRuntimeInspect()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-dt-ocr-{Guid.NewGuid():N}");
        var pythonDir = Path.Combine(tempDir, "_runtime", "Python313");
        Directory.CreateDirectory(pythonDir);
        try
        {
            File.WriteAllBytes(Path.Combine(pythonDir, "python.exe"), [0x4D, 0x5A]);
            var info = BankAdvancedOcrRuntimeLocator.Inspect(tempDir);
            Check(!info.IsReady && info.IsRemoteGpuClientReady,
                $"Expected Python-only folder IsReady=false, IsRemoteGpuClientReady=true; got IsReady={info.IsReady}, IsRemoteGpuClientReady={info.IsRemoteGpuClientReady}.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void TestLanPollingRateLimitBucket()
    {
        Check(SecureLanServerService.ClassifyRateLimitBucket(new PathString("/api/v1/full-ui/status")) == ("polling", 1200),
            "/api/v1/full-ui/status must map to polling bucket (1200).");
        Check(SecureLanServerService.ClassifyRateLimitBucket(new PathString("/api/v1/remote/state")) == ("polling", 1200),
            "/api/v1/remote/* must map to polling bucket (1200).");
        Check(SecureLanServerService.ClassifyRateLimitBucket(new PathString("/api/v1/team/messages")) == ("polling", 1200),
            "/api/v1/team/* must map to polling bucket (1200).");
        Check(SecureLanServerService.ClassifyRateLimitBucket(new PathString("/api/v1/work/tasks")) == ("polling", 1200),
            "/api/v1/work/* must map to polling bucket (1200).");
        Check(SecureLanServerService.ClassifyRateLimitBucket(new PathString("/api/v1/remote/assist/heartbeat")) == ("assist", 900),
            "/api/v1/remote/assist must preserve assist bucket (900).");
    }

    private static void TestCashNegativeDaySummaryAndFaDeletionBase()
    {
        var summary = BankingViewModel.ComputeNegativeCashSummary(
            openingBalance: 1000m,
            entries:
            [
                new CashEntryRecord { EntryDate = new DateTime(2026, 5, 1), VoucherType = "Payment", Debit = 1500m },
                new CashEntryRecord { EntryDate = new DateTime(2026, 5, 2), VoucherType = "Receipt", Credit = 2000m }
            ]);
        Check(summary.NegativeDays == 1 && summary.WorstBalance == -500m && summary.WorstDate == new DateTime(2026, 5, 1),
            $"Negative cash detection mismatch: days={summary.NegativeDays}, worst={summary.WorstBalance}, date={summary.WorstDate}");

        var wdvBase = FixedAssetsViewModel.ComputeDepreciableExistingBase("WDV", 100000m, 0m, 25000m, 0m, isTransientTallyRow: false);
        var slmBase = FixedAssetsViewModel.ComputeDepreciableExistingBase("SLM", 80000m, 100000m, 20000m, 5000m, isTransientTallyRow: false);
        Check(wdvBase == 75000m && slmBase == 75000m,
            $"Expected deletion-adjusted bases (75000, 75000), got WDV={wdvBase}, SLM={slmBase}.");
    }

    private static void TestNetworkSnapshotLruCache8Slots()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-lru-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var clients = new SqliteClientRepository();
            clients.Initialize();
            for (var i = 1; i <= 9; i++)
                clients.Save(new ClientProfile { ClientCode = $"LRU{i}", ClientName = $"Client {i}", FinancialYear = "2026-27" });
            var allIds = clients.GetAll(includeArchived: false).Select(c => c.Id).OrderBy(x => x).ToArray();

            var service = new NetworkReadOnlySnapshotService();
            DisposableSnapshotFile? heldKey1 = service.BuildToFile([allIds[0]], revision: 1);
            var key1Path = heldKey1.FilePath;
            Check(File.Exists(key1Path), "Key 1 snapshot file must exist.");

            for (var i = 1; i < 8; i++)
            {
                using var snap = service.BuildToFile([allIds[i]], revision: 1);
            }
            Check(service.CachedSnapshotCount == 8, $"Expected 8 cached snapshot slots, got {service.CachedSnapshotCount}.");

            // Adding 9th distinct key evicts key 1 (LRU), but file must stay while heldKey1 is still open
            using (var snap9 = service.BuildToFile([allIds[8]], revision: 1))
            {
                Check(service.CachedSnapshotCount == 8, $"Expected cache capped at 8 slots, got {service.CachedSnapshotCount}.");
                Check(File.Exists(key1Path), "Evicted LRU snapshot must remain on disk while active reader holds it.");
            }

            heldKey1.Dispose();
            heldKey1 = null;
            Check(!File.Exists(key1Path), "Evicted LRU snapshot file must be deleted once final reader disposes.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
