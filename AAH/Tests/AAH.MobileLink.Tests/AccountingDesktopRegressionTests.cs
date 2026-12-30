using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Desktop.Behaviors;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Converters;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Desktop.ViewModels;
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
using AccountingAutomationHub.Domain.Tax;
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
using AccountingAutomationHub.Infrastructure.Settings;
using AccountingAutomationHub.Infrastructure.Spreadsheets;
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
        TestV400722UnifiedBankOcrRemoteGpuAndPipeline();
        TestV400724BankOcrDuplicateHistoryAndErrorFormatting();
        TestV400725RemoteGpuRetryActiveBatchAndWorkspaceOverlayDesign();
        TestV400726DeleteSelectedStatementRowHeaderAndGroupedHistory();
        TestV400727DeleteFocusLossAndMultiPhotoParallelOcr();
        TestV400728BankOcrSettledFastPathAndSummaryDetection();
        TestV400729StandaloneAahGpuShareHostAndCoexistence();
        TestV400730AutomationFolderZipCopyProtectionAndVaultMove();
        TestV400731MoveFolderPreviousFyCarryForwardAndModernPanels();
        TestV400732CreateClientStudioModalAndOverlays();
        TestV400733GroupWisePreviousFyImportAll();
        TestV400734InvoiceVisionRemoteGpuParallelQueue();
        TestV400735IndianDatesAgentPhotoBackupAndDaemonRecycle();
        TestV400736UnifiedSalesPurchasePathAndManualMapping();
        TestV400737PartialTwoBOnlyInclusionSkipsInvalidAndAlreadyIncluded();
        TestV400738HeaderTotalsRecyclingIndianFormatAndGstBreakupUi();
        TestV400739WarmFromPreparedSnapshotPreservesOpenBreakupAndSkipsUnchanged();
        TestV400740BulkRcmTreatmentMultiRowSelectorsAndNoSelfSaveGridReset();
        TestV400741Row1SelectionGstLinkingPdfExcelAndTopBarCalculator();
        TestV400751UniversalRowHidingDraggableColumnsAndKpiDecks();
        TestV400752AppXamlAttachedPropertiesAndStyleSealing();
        Console.WriteLine("PASS all v4.0.0.752 Accounting desktop regression tests.");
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
            prefs.Set(ApplicationSettingKeys.BankOcrGpuHostApiKey, "secret-host-key-8082");
            prefs.Set(ApplicationSettingKeys.SecurityLanCertificateThumbprint, "THUMB-LAN-1");
            prefs.Set(ApplicationSettingKeys.SecurityLanCaCertificateThumbprint, "THUMB-CA-1");
            prefs.Set(ApplicationSettingKeys.SecurityServerSecretCertificateThumbprint, "THUMB-SRV-1");
            prefs.Set(ApplicationSettingKeys.BankOcrRemoteGpuUrl, "http://192.168.1.50:8082/v1");

            var exported = prefs.ExportKnownSettings();
            Check(exported.ContainsKey(ApplicationSettingKeys.BankOcrRemoteGpuUrl),
                "Non-secret setting URL missing from ExportKnownSettings.");
            Check(!exported.ContainsKey(ApplicationSettingKeys.BankOcrRemoteGpuApiKey) &&
                  !exported.ContainsKey(ApplicationSettingKeys.BankOcrGpuHostApiKey) &&
                  !exported.ContainsKey(ApplicationSettingKeys.SecurityLanCertificateThumbprint) &&
                  !exported.ContainsKey(ApplicationSettingKeys.SecurityLanCaCertificateThumbprint) &&
                  !exported.ContainsKey(ApplicationSettingKeys.SecurityServerSecretCertificateThumbprint),
                "ExportKnownSettings must redact secret API keys and certificate thumbprint keys.");

            prefs.ImportKnownSettings(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ApplicationSettingKeys.BankOcrRemoteGpuApiKey] = "overwritten-secret",
                [ApplicationSettingKeys.BankOcrGpuHostApiKey] = "overwritten-host-secret",
                [ApplicationSettingKeys.SecurityLanCertificateThumbprint] = "OVERWRITTEN-THUMB",
                [ApplicationSettingKeys.BankOcrRemoteGpuUrl] = "http://192.168.1.99:8082/v1"
            });

            Check(prefs.Get(ApplicationSettingKeys.BankOcrRemoteGpuApiKey) == "secret-api-key-999" &&
                  prefs.Get(ApplicationSettingKeys.BankOcrGpuHostApiKey) == "secret-host-key-8082" &&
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

    private static void TestV400722UnifiedBankOcrRemoteGpuAndPipeline()
    {
        // 1. New default setting keys & thread scaling for remote GPU client
        Check(ApplicationSettingKeys.Defaults[ApplicationSettingKeys.BankOcrAutoUseInvoiceVisionGpu] == "True",
            "BankOcrAutoUseInvoiceVisionGpu must default to True.");
        Check(ApplicationSettingKeys.Defaults[ApplicationSettingKeys.BankOcrSkipFlatImageUnwarping] == "True",
            "BankOcrSkipFlatImageUnwarping must default to True.");
        Check(BankImageOcrRecognitionService.NormalizeRemoteGpuBaseUrl("http://192.168.1.17:8081/bank-ocr/v1/") == "http://192.168.1.17:8081",
            "NormalizeRemoteGpuBaseUrl must strip /bank-ocr/v1.");
        Check(BankImageOcrRecognitionService.ResolveRemoteClientCpuThreads("Eco", 16) == 4 &&
              BankImageOcrRecognitionService.ResolveRemoteClientCpuThreads("Balanced", 16) == 10 &&
              BankImageOcrRecognitionService.ResolveRemoteClientCpuThreads("Turbo", 16) == 12,
            "Unexpected remote-GPU client CPU thread counts.");

        // 2. TryReadInvoiceVisionRemoteGpuConfig & SyncInvoiceVisionRemoteGpuConfig preserving extra keys
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-dt-v722-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "remote_gpu.json");
            File.WriteAllText(cfgPath, """
            {
              "enabled": true,
              "url": "http://192.168.1.17:8081",
              "apiKey": "k-123",
              "healthTimeoutSec": 2.5,
              "fallbackToLocalCpu": true
            }
            """, Encoding.UTF8);
            var read = BankImageOcrRecognitionService.TryReadInvoiceVisionRemoteGpuConfig(cfgPath);
            Check(read.Enabled && read.BaseUrl == "http://192.168.1.17:8081" && read.ApiKey == "k-123",
                $"Unexpected TryReadInvoiceVisionRemoteGpuConfig result: {read}");

            var sync = BankImageOcrRecognitionService.SyncInvoiceVisionRemoteGpuConfig(
                true, "http://192.168.1.17:8081/bank-ocr/v1", "k-456", cfgPath);
            Check(sync.Success, sync.Message);
            var node = JsonNode.Parse(File.ReadAllText(cfgPath))!;
            Check(node["url"]!.GetValue<string>() == "http://192.168.1.17:8081" &&
                  Math.Abs(node["healthTimeoutSec"]!.GetValue<double>() - 2.5) < 0.001 &&
                  node["fallbackToLocalCpu"]!.GetValue<bool>(),
                $"SyncInvoiceVisionRemoteGpuConfig must preserve healthTimeoutSec & fallbackToLocalCpu: {node.ToJsonString()}");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }

        // 3. Loopback HTTP probe test: unified GPU worker (ready, downloading, outdated v2.10.18) + standalone llama-server + /warmup
        using var listener = new HttpListener();
        var portListener = new TcpListener(IPAddress.Loopback, 0);
        portListener.Start();
        var port = ((IPEndPoint)portListener.LocalEndpoint).Port;
        portListener.Stop();
        var prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var currentHealthBody = """{"ok":true,"workerVersion":"2.10.19","gpuName":"RTX 3050 6GB","bankOcrModelReady":true,"bankOcrDownloading":false}""";
        var sawBearer = false;
        var sawApiKey = false;
        var sawWarmupBankOcr = false;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                try
                {
                    if ((ctx.Request.Headers["Authorization"] ?? string.Empty) == "Bearer tok-722")
                        sawBearer = true;
                    if ((ctx.Request.Headers["X-API-Key"] ?? string.Empty) == "tok-722")
                        sawApiKey = true;

                    var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                    if (path == "/health")
                    {
                        var bytes = Encoding.UTF8.GetBytes(currentHealthBody);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    }
                    else if (path == "/warmup" && ctx.Request.HttpMethod == "POST")
                    {
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        if (body.Contains("bank_ocr", StringComparison.Ordinal))
                            sawWarmupBankOcr = true;
                        var bytes = Encoding.UTF8.GetBytes("""{"ok":true,"warming":true,"role":"bank_ocr"}""");
                        ctx.Response.StatusCode = 202;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                }
                catch { }
            }
        });

        try
        {
            var readyProbe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync($"http://127.0.0.1:{port}", "tok-722", CancellationToken.None).GetAwaiter().GetResult();
            Check(readyProbe.IsHealthy &&
                  readyProbe.IsUnifiedGpuWorker &&
                  readyProbe.BankOcrModelReady &&
                  readyProbe.NormalizedV1Url == $"http://127.0.0.1:{port}/bank-ocr/v1" &&
                  readyProbe.GpuName == "RTX 3050 6GB",
                $"Expected unified GPU worker ready probe on /bank-ocr/v1, got: {readyProbe}");
            Check(sawBearer && sawApiKey, "Probe must send both Authorization: Bearer and X-API-Key headers.");

            BankImageOcrRecognitionService.TriggerRemoteWarmupAsync($"http://127.0.0.1:{port}", "tok-722", CancellationToken.None).GetAwaiter().GetResult();
            Check(sawWarmupBankOcr, "TriggerRemoteWarmupAsync must POST {\"role\":\"bank_ocr\"} to /warmup.");

            currentHealthBody = """{"ok":true,"workerVersion":"2.10.19","gpuName":"RTX 3050 6GB","bankOcrModelReady":false,"bankOcrDownloading":true}""";
            var dlProbe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync($"http://127.0.0.1:{port}", "tok-722", CancellationToken.None).GetAwaiter().GetResult();
            Check(!dlProbe.IsHealthy && dlProbe.IsUnifiedGpuWorker && dlProbe.BankOcrDownloading,
                $"Expected downloading worker to return IsHealthy=false + BankOcrDownloading=true, got: {dlProbe}");

            currentHealthBody = """{"ok":true,"workerVersion":"2.10.18","gpuName":"RTX 3050 6GB"}""";
            var oldProbe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync($"http://127.0.0.1:{port}", "tok-722", CancellationToken.None).GetAwaiter().GetResult();
            Check(!oldProbe.IsHealthy && oldProbe.IsUnifiedGpuWorker && oldProbe.Detail.Contains("v2.10.19", StringComparison.Ordinal),
                $"Expected older v2.10.18 worker without bank_ocr support to safely fall back, got: {oldProbe}");

            currentHealthBody = """{"status":"ok"}""";
            var standaloneProbe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync($"http://127.0.0.1:{port}", "tok-722", CancellationToken.None).GetAwaiter().GetResult();
            Check(standaloneProbe.IsHealthy && !standaloneProbe.IsUnifiedGpuWorker && standaloneProbe.NormalizedV1Url == $"http://127.0.0.1:{port}/v1",
                $"Expected standalone llama-server probe on /v1, got: {standaloneProbe}");
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverTask.Wait(1000); } catch { }
        }
    }

    private static void TestV400724BankOcrDuplicateHistoryAndErrorFormatting()
    {
        // 1. Secondary Duplicate rows on raster Bank OCR pages must be recognized as Bank history
        //    so deleting a Bank Statement clears them cleanly during Force Scan.
        var rasterDup = new AccountingAutomationHub.Domain.Automation.AutomationFileHistoryRecord
        {
            FileType = "Duplicate",
            Status = "Duplicate",
            FilePath = @"F:\Dummy\XYZ\WhatsApp Image 2026-08-12 at 12.25.25 PM (1).jpeg"
        };
        var bankPage = new AccountingAutomationHub.Domain.Automation.AutomationFileHistoryRecord
        {
            FileType = "Bank OCR Page",
            Status = "Imported",
            FilePath = @"F:\Dummy\XYZ\WhatsApp Image 2026-08-12 at 12.25.27 PM.jpeg"
        };
        var salesDup = new AccountingAutomationHub.Domain.Automation.AutomationFileHistoryRecord
        {
            FileType = "Duplicate",
            Status = "Duplicate",
            FilePath = @"F:\Dummy\XYZ\GSTR1_Sales.xlsx"
        };
        Check(BackgroundAutomationService.IsProcessedBankHistory(rasterDup),
            "Raster Duplicate observation row must be treated as Bank history for stale-statement cleanup.");
        Check(BackgroundAutomationService.IsProcessedBankHistory(bankPage),
            "Bank OCR Page row must be treated as Bank history.");
        Check(!BackgroundAutomationService.IsProcessedBankHistory(salesDup),
            "Non-raster spreadsheet Duplicate row must NOT be misclassified as Bank history.");

        // 2. BankStatementImportIssue.Message must include both friendly label and detailed verification reason
        var issue = BankStatementImportIssue.Create(
            "Advanced Bank OCR",
            "PaddleOCR-VL 1.6",
            BankImportErrorCode.E013_ReconciliationFailure,
            "The image batch produced 1 of 2 document(s) that did not pass complete AAH verification.");
        Check(issue.Message.Contains("Reconciliation Failed", StringComparison.Ordinal) &&
              issue.Message.Contains("1 of 2 document(s)", StringComparison.Ordinal) &&
              !issue.Message.Contains("OCR Table Detection Failed", StringComparison.Ordinal),
            $"Unexpected BankStatementImportIssue.Message: '{issue.Message}'.");
    }

    private static string FindDesktopSourceDir()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var probe = new DirectoryInfo(start);
            while (probe is not null)
            {
                var candidate = Path.Combine(probe.FullName, "AAH", "src", "AccountingAutomationHub.Desktop");
                if (File.Exists(Path.Combine(candidate, "MainWindow.xaml")))
                    return candidate;
                probe = probe.Parent;
            }
        }
        throw new InvalidOperationException("Could not locate AAH/src/AccountingAutomationHub.Desktop from test working directory.");
    }

    private static void TestV400725RemoteGpuRetryActiveBatchAndWorkspaceOverlayDesign()
    {
        // 1. Remote GPU Probe Retry + Direct LAN (UseProxy = false):
        //    First /health request returns HTTP 503; second /health returns unified worker v2.10.19 ready.
        using var listener = new HttpListener();
        var portListener = new TcpListener(IPAddress.Loopback, 0);
        portListener.Start();
        var port = ((IPEndPoint)portListener.LocalEndpoint).Port;
        portListener.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var healthHits = 0;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                try
                {
                    var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                    if (path == "/health")
                    {
                        var hit = Interlocked.Increment(ref healthHits);
                        if (hit == 1)
                        {
                            ctx.Response.StatusCode = 503;
                        }
                        else
                        {
                            var okJson = """{"ok":true,"workerVersion":"2.10.19","gpuName":"RTX 3050 6GB","bankOcrModelReady":true,"bankOcrDownloading":false}""";
                            var bytes = Encoding.UTF8.GetBytes(okJson);
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentType = "application/json";
                            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        }
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                }
                catch { }
            }
        });

        try
        {
            var probe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync(
                $"http://127.0.0.1:{port}", "retry-key", CancellationToken.None).GetAwaiter().GetResult();
            Check(probe.IsHealthy &&
                  probe.IsUnifiedGpuWorker &&
                  probe.NormalizedV1Url == $"http://127.0.0.1:{port}/bank-ocr/v1" &&
                  healthHits == 2,
                $"Expected ProbeRemoteGpuDetailedAsync to retry HTTP 503 and succeed on attempt 2, got healthHits={healthHits}, probe={probe}");
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverTask.Wait(1000); } catch { }
        }

        // 2. Direct LAN HttpClient contract + Workspace Selector / MainWindow UI design contracts
        //    + Active Bank OCR Batch protection during Force Scan.
        var desktopDir = FindDesktopSourceDir();
        var bankOcrSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BankImageOcrRecognitionService.cs"));
        Check(bankOcrSrc.Contains("UseProxy = false", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("CreateDirectLanHttpClient(", StringComparison.Ordinal),
            "BankImageOcrRecognitionService must bypass Windows proxy discovery (UseProxy = false) for LAN GPU probes and warmup.");

        var mainWindowXaml = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml"));
        var mainWindowCode = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml.cs"));
        Check(mainWindowXaml.Contains("<AdornerDecorator x:Name=\"AccountingShellContainer\">", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("<AdornerDecorator Panel.ZIndex=\"1000\">", StringComparison.Ordinal) &&
              mainWindowCode.Contains("AccountingShellContainer.Visibility = Visibility.Visible;", StringComparison.Ordinal) &&
              mainWindowCode.Contains("AccountingShellContainer.Visibility = Visibility.Collapsed;", StringComparison.Ordinal),
            "MainWindow must isolate adorner layers and collapse AccountingShellContainer when showing WorkspaceOverlayHost overlays.");

        var controlsXaml = File.ReadAllText(Path.Combine(desktopDir, "Themes", "Controls.xaml"));
        Check(controlsXaml.Contains("<DataTemplate x:Key=\"AahBrandMarkTemplate\">", StringComparison.Ordinal) &&
              controlsXaml.Contains("<Viewbox Stretch=\"Uniform\">", StringComparison.Ordinal) &&
              controlsXaml.Contains("<Setter Property=\"FocusVisualStyle\" Value=\"{x:Null}\" />", StringComparison.Ordinal),
            "Controls.xaml must scale AahBrandMarkTemplate inside Viewbox and suppress dotted FocusVisualStyle on window chrome buttons.");

        var selectorXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "WorkspaceSelectorView.xaml"));
        Check(selectorXaml.Contains("BorderThickness=\"0,4,0,0\"", StringComparison.Ordinal) &&
              selectorXaml.Contains("CornerRadius=\"13\"", StringComparison.Ordinal) &&
              selectorXaml.Contains("FocusVisualStyle", StringComparison.Ordinal),
            "WorkspaceSelectorView.xaml must render rounded inner accent caps and suppress dotted card focus visuals.");

        var automationSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
        Check(automationSrc.Contains("_activeBankOcrBatchPaths", StringComparison.Ordinal) &&
              automationSrc.Contains("MarkActiveBankOcrBatchPaths(orderedSources);", StringComparison.Ordinal) &&
              automationSrc.Contains("UnmarkActiveBankOcrBatchPaths(orderedSources);", StringComparison.Ordinal) &&
              automationSrc.Contains("IsPathInActiveBankOcrBatch(path)", StringComparison.Ordinal),
            "BackgroundAutomationService must track all active Bank OCR batch member paths so Force Scan skips them cleanly.");
    }

    private sealed class StaDelegateCommand(Action execute, Func<bool>? canExecute = null) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
        public void Execute(object? parameter) => execute();
        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class FakeStatementGridVm : System.ComponentModel.INotifyPropertyChanged
    {
        private BankStatementRecord? _selectedStatement;
        public System.Collections.ObjectModel.ObservableCollection<BankStatementRecord> Statements { get; } = [];
        public StaDelegateCommand DeleteStatementCommand { get; }
        public int DeleteCount { get; private set; }
        public BankStatementRecord? LastDeletedStatement { get; private set; }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public FakeStatementGridVm()
        {
            DeleteStatementCommand = new StaDelegateCommand(
                () =>
                {
                    DeleteCount++;
                    LastDeletedStatement = SelectedStatement;
                },
                () => SelectedStatement is not null);
        }

        public BankStatementRecord? SelectedStatement
        {
            get => _selectedStatement;
            set
            {
                if (ReferenceEquals(_selectedStatement, value)) return;
                _selectedStatement = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SelectedStatement)));
                DeleteStatementCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private static void TestV400726DeleteSelectedStatementRowHeaderAndGroupedHistory()
    {
        // 1. STA WPF DataGrid test: row-header selection must sync CurrentItem & ViewModel SelectedStatement
        //    so DeleteStatementCommand stays enabled and tracks full-row switches without breaking cell mode
        //    or reacting to bubbled ComboBox SelectionChanged events.
        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Windows.Window? hostWindow = null;
            try
            {
                var vm = new FakeStatementGridVm();
                var stmt1 = new BankStatementRecord { Id = 101, SourceFile = "Stmt1.jpeg" };
                var stmt2 = new BankStatementRecord { Id = 102, SourceFile = "Stmt2.jpeg" };
                vm.Statements.Add(stmt1);
                vm.Statements.Add(stmt2);

                var grid = new System.Windows.Controls.DataGrid
                {
                    SelectionUnit = System.Windows.Controls.DataGridSelectionUnit.CellOrRowHeader,
                    AutoGenerateColumns = false,
                    CanUserAddRows = false,
                    ItemsSource = vm.Statements,
                    DataContext = vm
                };
                var textCol = new System.Windows.Controls.DataGridTextColumn
                {
                    Header = "File",
                    IsReadOnly = true,
                    Binding = new System.Windows.Data.Binding("SourceFile")
                };
                grid.Columns.Add(textCol);

                var comboFactory = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ComboBox));
                comboFactory.SetValue(System.Windows.Controls.ItemsControl.ItemsSourceProperty, new[] { "Ledger A", "Ledger B" });
                var templateCol = new System.Windows.Controls.DataGridTemplateColumn
                {
                    Header = "Ledger",
                    CellTemplate = new System.Windows.DataTemplate { VisualTree = comboFactory }
                };
                grid.Columns.Add(templateCol);

                System.Windows.Data.BindingOperations.SetBinding(
                    grid,
                    System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                    new System.Windows.Data.Binding(nameof(FakeStatementGridVm.SelectedStatement)));
                DataGridCellSelectionBehavior.SetIsEnabled(grid, true);

                hostWindow = new System.Windows.Window
                {
                    Width = 480,
                    Height = 280,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Content = grid
                };
                hostWindow.Show();
                dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
                grid.UpdateLayout();

                Check(System.Windows.Data.BindingOperations.GetBinding(grid, DataGridCellSelectionBehavior.BoundActiveItemProperty) is not null,
                    "Expected DataGridCellSelectionBehavior.Grid_Loaded to migrate SelectedItem binding to BoundActiveItem.");

                // Full-row selection (simulating clicking Row Header 2) with initially null SelectedStatement
                grid.SelectedItems.Clear();
                grid.SelectedItems.Add(stmt2);
                Check(ReferenceEquals(grid.CurrentItem, stmt2) &&
                      ReferenceEquals(vm.SelectedStatement, stmt2) &&
                      grid.SelectedItems.Count == 1 &&
                      vm.DeleteStatementCommand.CanExecute(null),
                    $"Expected row-header selection of stmt2 to enable DeleteStatementCommand, got CurrentItem={grid.CurrentItem}, VM={vm.SelectedStatement}.");

                // Click a cell in row 1 -> updates CurrentItem & SelectedStatement, then row-header select row 2 -> must switch!
                grid.SelectedItems.Clear();
                grid.CurrentCell = new System.Windows.Controls.DataGridCellInfo(stmt1, textCol);
                Check(ReferenceEquals(vm.SelectedStatement, stmt1),
                    $"Expected cell selection on stmt1 to update SelectedStatement to stmt1, got {vm.SelectedStatement}.");

                grid.SelectedItems.Clear();
                grid.SelectedItems.Add(stmt2);
                Check(ReferenceEquals(grid.CurrentItem, stmt2) &&
                      ReferenceEquals(vm.SelectedStatement, stmt2),
                    $"Expected row-header switch to stmt2 after cell click on stmt1 to update SelectedStatement to stmt2, got {vm.SelectedStatement}.");

                // Bubbled ComboBox SelectionChanged from a cell must NOT overwrite grid selection/CurrentItem.
                if (grid.ItemContainerGenerator.ContainerFromItem(stmt1) is System.Windows.Controls.DataGridRow row1)
                {
                    row1.ApplyTemplate();
                    var cellContent = templateCol.GetCellContent(row1);
                    if (cellContent is System.Windows.Controls.ComboBox innerCombo)
                    {
                        innerCombo.RaiseEvent(new System.Windows.Controls.SelectionChangedEventArgs(
                            System.Windows.Controls.Primitives.Selector.SelectionChangedEvent,
                            Array.Empty<object>(),
                            new object[] { "Ledger A" }));
                        Check(ReferenceEquals(vm.SelectedStatement, stmt2),
                            "Bubbled child ComboBox SelectionChanged must not disturb SelectedStatement.");
                    }
                }
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                try { hostWindow?.Close(); } catch { }
                dispatcher.InvokeShutdown();
            }
        });
        staThread.SetApartmentState(System.Threading.ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staError is not null)
            throw new InvalidOperationException("v4.0.0.726 DataGrid row-header selection STA test failed: " + staError, staError);

        // 2. SQLite grouped Bank OCR history cleanup test:
        //    Deleting the primary statement path must also remove all OCR_GROUP_SOURCE=<primary> child rows
        //    and leave unrelated statements untouched (including wildcard characters % and _).
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-v726-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "V726",
                ClientName = "Bank Delete Test",
                FinancialYear = "2025-26"
            });

            var autoRepo = new SqliteAutomationRepository();
            autoRepo.Initialize();
            var folderPath = Path.Combine(tempRoot, "XYZ");
            Directory.CreateDirectory(folderPath);
            var reg = autoRepo.Register("FOLDER-V726", client.Id, client.FinancialYear, folderPath, client.ClientName);

            var primaryPath = Path.GetFullPath(Path.Combine(folderPath, "stmt_100%_page1.jpeg"));
            var page2Path = Path.GetFullPath(Path.Combine(folderPath, "stmt_page2.jpeg"));
            var page3Path = Path.GetFullPath(Path.Combine(folderPath, "stmt_page3.jpeg"));
            var unrelatedPath = Path.GetFullPath(Path.Combine(folderPath, "other_stmt.xls"));

            autoRepo.RecordFile(new AutomationFileHistoryRecord
            {
                FolderId = reg.FolderId, ClientId = client.Id, FinancialYear = client.FinancialYear,
                FilePath = primaryPath, FileHash = "H-PRI", FileType = "Bank", Status = "Imported",
                Detail = "Grouped imported statement.", RecordCount = 73, FileSize = 100,
                LastWriteUtc = DateTime.UtcNow, ProcessedUtc = DateTime.UtcNow
            });
            autoRepo.RecordFile(new AutomationFileHistoryRecord
            {
                FolderId = reg.FolderId, ClientId = client.Id, FinancialYear = client.FinancialYear,
                FilePath = page2Path, FileHash = "H-P2", FileType = "Bank OCR Page", Status = "Imported",
                Detail = $"OCR_GROUP_SOURCE={primaryPath}\nGrouped into verified AAH OCR document 1.",
                RecordCount = 0, FileSize = 100, LastWriteUtc = DateTime.UtcNow, ProcessedUtc = DateTime.UtcNow
            });
            autoRepo.RecordFile(new AutomationFileHistoryRecord
            {
                FolderId = reg.FolderId, ClientId = client.Id, FinancialYear = client.FinancialYear,
                FilePath = page3Path, FileHash = "H-P3", FileType = "Bank OCR Page", Status = "Imported",
                Detail = $"OCR_GROUP_SOURCE={primaryPath}\r\nGrouped into verified AAH OCR document 1.",
                RecordCount = 0, FileSize = 100, LastWriteUtc = DateTime.UtcNow, ProcessedUtc = DateTime.UtcNow
            });
            autoRepo.RecordFile(new AutomationFileHistoryRecord
            {
                FolderId = reg.FolderId, ClientId = client.Id, FinancialYear = client.FinancialYear,
                FilePath = unrelatedPath, FileHash = "H-OTHER", FileType = "Bank", Status = "Imported",
                Detail = "OCR_GROUP_SOURCE=other.xls\nUnrelated.", RecordCount = 10, FileSize = 100,
                LastWriteUtc = DateTime.UtcNow, ProcessedUtc = DateTime.UtcNow
            });

            var cleared = autoRepo.DeleteHistoryForSourceWithGroupedPaths(client.Id, client.FinancialYear, primaryPath);
            Check(cleared.Count == 3 &&
                  cleared.Contains(primaryPath, StringComparer.OrdinalIgnoreCase) &&
                  cleared.Contains(page2Path, StringComparer.OrdinalIgnoreCase) &&
                  cleared.Contains(page3Path, StringComparer.OrdinalIgnoreCase) &&
                  !cleared.Contains(unrelatedPath, StringComparer.OrdinalIgnoreCase),
                $"Expected all 3 grouped statement paths cleared, got Count={cleared.Count}: [{string.Join(", ", cleared)}].");

            var remaining = autoRepo.GetFileRegistry(reg.FolderId, client.Id);
            Check(remaining.Count == 1 && remaining.ContainsKey(unrelatedPath),
                $"Expected only unrelatedPath to remain in AutomationFileHistory, got Count={remaining.Count}.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }

        // 3. Desktop source wiring checks (grouped OCR claim clear + orphan account prune + IsBusy command refresh)
        var desktopDir = FindDesktopSourceDir();
        var automationSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
        Check(automationSrc.Contains("DeleteHistoryForSourceWithGroupedPaths(", StringComparison.Ordinal) &&
              automationSrc.Contains("ClearBankOcrClaimsForPath(path);", StringComparison.Ordinal),
            "NotifyBankStatementDeleted must clear grouped OCR page history rows and _bankOcrBatchHandled claims.");

        var bankingVmSrc = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "BankingViewModel.cs"));
        Check(bankingVmSrc.Contains("CompleteStatementDeletionUiUpdate(", StringComparison.Ordinal) &&
              bankingVmSrc.Contains("var orphanAccount = Accounts.FirstOrDefault(", StringComparison.Ordinal) &&
              bankingVmSrc.Contains("DeleteStatementCommand.RaiseCanExecuteChanged();", StringComparison.Ordinal) &&
              bankingVmSrc.Contains("DeleteObStatementCommand.RaiseCanExecuteChanged();", StringComparison.Ordinal),
            "BankingViewModel must prune orphaned BankAccounts after deleting statements and refresh statement command CanExecute on IsBusy.");
    }

    private static T? FindVisualChildOfType<T>(System.Windows.DependencyObject? root)
        where T : System.Windows.DependencyObject
    {
        if (root is null) return null;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindVisualChildOfType<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static void TestV400727DeleteFocusLossAndMultiPhotoParallelOcr()
    {
        // 1. Real WPF STA test reproducing File-cell / row-header selection -> Delete button focus shift -> Click:
        //    Moving keyboard focus from a DataGridCell to Delete Selected Statement clears WPF CurrentItem,
        //    which must NOT clear BoundActiveItem / ViewModel SelectedStatement mid-click.
        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Windows.Window? hostWindow = null;
            try
            {
                var vm = new FakeStatementGridVm();
                var stmt1 = new BankStatementRecord { Id = 201, SourceFile = "1779523.xls" };
                var stmt2 = new BankStatementRecord { Id = 202, SourceFile = "WhatsApp Image.jpeg + 5 page(s)" };
                vm.Statements.Add(stmt1);
                vm.Statements.Add(stmt2);

                var btn = new System.Windows.Controls.Button { Content = "Delete Selected Statement" };
                System.Windows.Data.BindingOperations.SetBinding(
                    btn,
                    System.Windows.Controls.Primitives.ButtonBase.CommandProperty,
                    new System.Windows.Data.Binding(nameof(FakeStatementGridVm.DeleteStatementCommand)));

                var grid = new System.Windows.Controls.DataGrid
                {
                    SelectionUnit = System.Windows.Controls.DataGridSelectionUnit.CellOrRowHeader,
                    HeadersVisibility = System.Windows.Controls.DataGridHeadersVisibility.All,
                    AutoGenerateColumns = false,
                    IsReadOnly = false,
                    CanUserAddRows = false,
                    CanUserDeleteRows = false,
                    ItemsSource = vm.Statements
                };
                grid.Columns.Add(new System.Windows.Controls.DataGridTextColumn
                {
                    Header = "File",
                    IsReadOnly = true,
                    Binding = new System.Windows.Data.Binding("SourceFile") { Mode = System.Windows.Data.BindingMode.OneWay }
                });
                System.Windows.Data.BindingOperations.SetBinding(
                    grid,
                    System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                    new System.Windows.Data.Binding(nameof(FakeStatementGridVm.SelectedStatement)));
                DataGridCellSelectionBehavior.SetIsEnabled(grid, true);

                var tab1Grid = new System.Windows.Controls.Grid();
                tab1Grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
                tab1Grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
                System.Windows.Controls.Grid.SetRow(btn, 0);
                System.Windows.Controls.Grid.SetRow(grid, 1);
                tab1Grid.Children.Add(btn);
                tab1Grid.Children.Add(grid);

                var tabs = new System.Windows.Controls.TabControl { DataContext = vm };
                tabs.Items.Add(new System.Windows.Controls.TabItem { Header = "Bank Statement", Content = new System.Windows.Controls.TextBlock { Text = "Other" } });
                tabs.Items.Add(new System.Windows.Controls.TabItem { Header = "Accounts & Statements", Content = tab1Grid });
                tabs.SelectedIndex = 1;

                hostWindow = new System.Windows.Window
                {
                    Width = 560,
                    Height = 360,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Content = tabs
                };
                static void PumpDispatcher(System.Windows.Threading.Dispatcher d)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    d.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => frame.Continue = false));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }

                hostWindow.Show();
                PumpDispatcher(dispatcher);
                grid.UpdateLayout();

                // Click/focus the File cell of stmt2, then shift focus to the Delete button before Click invokes
                var row2 = (System.Windows.Controls.DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(stmt2);
                row2.ApplyTemplate();
                var cell2 = FindVisualChildOfType<System.Windows.Controls.DataGridCell>(row2);
                Check(cell2 is not null, "Expected realized File DataGridCell on stmt2.");
                cell2!.Focus();
                System.Windows.Input.Keyboard.Focus(cell2);
                cell2.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.UIElement.PreviewMouseLeftButtonDownEvent,
                    Source = cell2
                });
                cell2.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.UIElement.MouseLeftButtonDownEvent,
                    Source = cell2
                });
                typeof(System.Windows.Controls.DataGrid)
                    .GetMethod("EndDragging", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
                    .Invoke(grid, null);
                PumpDispatcher(dispatcher);
                Check(ReferenceEquals(vm.SelectedStatement, stmt2) && btn.IsEnabled,
                    $"Expected File cell click to select stmt2 and enable Delete button; got {vm.SelectedStatement}, IsEnabled={btn.IsEnabled}.");

                btn.Focus();
                System.Windows.Input.Keyboard.Focus(btn);
                PumpDispatcher(dispatcher);
                Check(System.Windows.Data.BindingOperations.GetBindingExpression(grid, DataGridCellSelectionBehavior.BoundActiveItemProperty) is not null,
                    "Moving focus to Delete button must NOT clear the BoundActiveItem BindingExpression (UnsetValue guard).");
                Check(ReferenceEquals(vm.SelectedStatement, stmt2) && btn.IsEnabled,
                    $"Moving focus to Delete button must NOT clear SelectedStatement; got {vm.SelectedStatement}, IsEnabled={btn.IsEnabled}.");

                var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(btn);
                var invoke = peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke) as System.Windows.Automation.Provider.IInvokeProvider;
                Check(invoke is not null, "Expected IInvokeProvider on Delete Selected Statement button.");
                invoke!.Invoke();
                PumpDispatcher(dispatcher);
                Check(vm.DeleteCount == 1 && ReferenceEquals(vm.LastDeletedStatement, stmt2),
                    $"Expected Delete button Invoke to run on stmt2; DeleteCount={vm.DeleteCount}, Last={vm.LastDeletedStatement}.");

                // Click RowHeader of stmt1 -> focus Delete button -> Invoke
                var row1 = (System.Windows.Controls.DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(stmt1);
                row1.ApplyTemplate();
                var rh1 = FindVisualChildOfType<System.Windows.Controls.Primitives.DataGridRowHeader>(row1);
                Check(rh1 is not null, "Expected realized DataGridRowHeader on stmt1.");
                rh1!.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.UIElement.PreviewMouseLeftButtonDownEvent,
                    Source = rh1
                });
                typeof(System.Windows.Controls.Primitives.DataGridRowHeader)
                    .GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(rh1, null);
                typeof(System.Windows.Controls.DataGrid)
                    .GetMethod("EndDragging", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
                    .Invoke(grid, null);
                PumpDispatcher(dispatcher);
                Check(ReferenceEquals(vm.SelectedStatement, stmt1), "Expected RowHeader click to select stmt1.");

                btn.Focus();
                System.Windows.Input.Keyboard.Focus(btn);
                PumpDispatcher(dispatcher);
                invoke.Invoke();
                PumpDispatcher(dispatcher);
                Check(vm.DeleteCount == 2 && ReferenceEquals(vm.LastDeletedStatement, stmt1),
                    $"Expected Delete button Invoke to run on stmt1 after RowHeader click; DeleteCount={vm.DeleteCount}, Last={vm.LastDeletedStatement}.");

                // Switching tabs away and back must preserve SelectedStatement & keep grid sync intact
                tabs.SelectedIndex = 0;
                PumpDispatcher(dispatcher);
                Check(ReferenceEquals(vm.SelectedStatement, stmt1), "Tab switch away must preserve SelectedStatement.");
                tabs.SelectedIndex = 1;
                PumpDispatcher(dispatcher);
                Check(ReferenceEquals(vm.SelectedStatement, stmt1) && btn.IsEnabled, "Tab switch back must preserve SelectedStatement and Delete button state.");

                // ViewModel clearing SelectedStatement must clear visual grid selections
                vm.SelectedStatement = null;
                PumpDispatcher(dispatcher);
                Check(grid.SelectedItems.Count == 0 && grid.SelectedCells.Count == 0,
                    "Expected ViewModel SelectedStatement=null to clear grid selections.");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                try { hostWindow?.Close(); } catch { }
                dispatcher.InvokeShutdown();
            }
        });
        staThread.SetApartmentState(System.Threading.ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staError is not null)
            throw new InvalidOperationException("v4.0.0.727 WPF focus-loss Delete button STA test failed: " + staError, staError);

        // 2. Remote GPU /health advertises bankOcrParallelSlots -> parsed into RemoteGpuProbeResult.ParallelSlots
        using var listener = new HttpListener();
        var portListener = new TcpListener(IPAddress.Loopback, 0);
        portListener.Start();
        var port = ((IPEndPoint)portListener.LocalEndpoint).Port;
        portListener.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        using var cts = new CancellationTokenSource();
        var srvTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                try
                {
                    if ((ctx.Request.Url?.AbsolutePath ?? string.Empty) == "/health")
                    {
                        var body = Encoding.UTF8.GetBytes("""{"ok":true,"workerVersion":"2.10.20","gpuName":"NVIDIA GeForce RTX 3050 6GB Laptop GPU","bankOcrModelReady":true,"bankOcrDownloading":false,"bankOcrParallelSlots":3}""");
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.OutputStream.Write(body, 0, body.Length);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                }
                catch { }
            }
        });

        try
        {
            var probe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync(
                $"http://127.0.0.1:{port}", "k", CancellationToken.None).GetAwaiter().GetResult();
            Check(probe.IsHealthy && probe.ParallelSlots == 3 && probe.Detail.Contains("3 parallel GPU slots", StringComparison.Ordinal),
                $"Expected ParallelSlots=3 in probe result, got {probe}");
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { srvTask.Wait(1000); } catch { }
        }

        // 3. Banking View / ViewModel / Multi-Photo OCR contracts
        var desktopDir = FindDesktopSourceDir();
        var bankingXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "BankingView.xaml"));
        Check(bankingXaml.Contains("SelectedItem=\"{Binding SelectedStatement}\" AutoGenerateColumns=\"False\" IsReadOnly=\"False\" CanUserAddRows=\"False\" CanUserDeleteRows=\"False\"", StringComparison.Ordinal),
            "Statements DataGrid must set CanUserDeleteRows=\"False\".");

        var bankingVmSrc = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "BankingViewModel.cs"));
        Check(bankingVmSrc.Contains("Delete statement '{deletedStatement.SourceFile}' and all transactions imported from it?", StringComparison.Ordinal),
            "DeleteStatement confirmation dialog must name the selected statement file.");

        var bankOcrSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BankImageOcrRecognitionService.cs"));
        Check(bankOcrSrc.Contains("vl_rec_max_concurrency", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("AAH_BANK_OCR_GPU_PARALLEL_SLOTS", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("_compute_ram_wave_capacity", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("OCR_WAVE", StringComparison.Ordinal),
            "BankImageOcrRecognitionService must pass vl_rec_max_concurrency and schedule RAM-budgeted multi-photo OCR waves.");

        var automationSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
        Check(automationSrc.Contains("IsFileAlreadySettled(", StringComparison.Ordinal) &&
              automationSrc.Contains("AllRasterSiblingsAlreadySettled(", StringComparison.Ordinal),
            "BackgroundAutomationService must skip redundant stability waits for already-settled raster files.");
    }

    private static void TestV400728BankOcrSettledFastPathAndSummaryDetection()
    {
        var desktopDir = FindDesktopSourceDir();
        var automationSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
        var procIdx = automationSrc.IndexOf("if (IsRasterAlreadyHandledByBankOcrBatch(item.Path, item.PrecomputedHash))", StringComparison.Ordinal);
        var settledIdx = automationSrc.IndexOf("if (!IsFileAlreadySettled(item.Path, stableSeconds))", StringComparison.Ordinal);
        var waitIdx = automationSrc.IndexOf("if (!await WaitForStableFileAsync(item.Path, cancellationToken))", StringComparison.Ordinal);
        Check(procIdx > 0 && settledIdx > procIdx && waitIdx > settledIdx,
            "ProcessFileAsync must check IsRasterAlreadyHandledByBankOcrBatch and IsFileAlreadySettled BEFORE WaitForStableFileAsync.");

        var bankOcrSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BankImageOcrRecognitionService.cs"));
        Check(bankOcrSrc.Contains("'BROUGHT FORWARD'", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("def _plan_wave_groups(", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("def _pre_unwarp_items(", StringComparison.Ordinal) &&
              bankOcrSrc.Contains("force_unwarp=None", StringComparison.Ordinal),
            "BankImageOcrRecognitionService must recognize SBI Brought Forward printed summaries and unify under-filled unwarp tails into a single GPU pass.");
    }

    private static void TestV400729StandaloneAahGpuShareHostAndCoexistence()
    {
        static int ReservePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            try { return ((IPEndPoint)l.LocalEndpoint).Port; }
            finally { l.Stop(); }
        }

        // 1. VRAM slot & context scaling + multi-slot .bat launcher
        Check(BankOcrGpuShareHostService.ResolveParallelSlots(6.0) == 3 &&
              BankOcrGpuShareHostService.ResolveParallelSlots(8.0) == 4 &&
              BankOcrGpuShareHostService.ResolveParallelSlots(16.0) == 8 &&
              BankOcrGpuShareHostService.ResolveContextTokens(3) == 24576,
            "VRAM parallel slot and context math mismatch.");

        var bat = BankImageOcrRecognitionService.BuildRemoteGpuLauncherBatchScript(
            @"C:\Test\llama-server.exe",
            @"C:\Test\PaddleOCR-VL-1.6-GGUF.gguf",
            @"C:\Test\PaddleOCR-VL-1.6-GGUF-mmproj.gguf",
            port: 8082,
            apiKey: "k1",
            gpuLayers: 99,
            parallelSlots: 3);
        Check(bat.Contains("-np 3 -c 24576 -fa on -ctk q8_0 -ctv q8_0", StringComparison.Ordinal),
            "Generated GPU launcher .bat must include multi-slot flash-attention KV flags.");

        // 2. LAN GPU peer registry ordering, TTL expiry, and multi-candidate resolution priority
        BankOcrLanGpuPeerRegistry.Clear();
        try
        {
            var now = DateTime.UtcNow;
            BankOcrLanGpuPeerRegistry.RegisterOrUpdate("dev-stale", "OldPc", "http://192.168.1.90:8082", "RTX 3060", 4, true, "k-old", now.AddMinutes(-20));
            BankOcrLanGpuPeerRegistry.RegisterOrUpdate("dev-notready", "PendingPc", "http://192.168.1.91:8082", "RTX 4090", 8, false, "k-p", now);
            BankOcrLanGpuPeerRegistry.RegisterOrUpdate("dev-ready", "Suraj", "http://192.168.1.17:8082", "RTX 4050", 3, true, "k-s", now);

            var activePeers = BankOcrLanGpuPeerRegistry.GetActivePeers(now);
            Check(activePeers.Count == 2 && activePeers[0].DeviceId == "dev-ready" && activePeers[1].DeviceId == "dev-notready",
                $"Expected active ready peer first and stale peer expired; got {activePeers.Count}.");

            var candidates = AdvancedBankOcrSettings.BuildRemoteGpuCandidates(
                customEnabled: true,
                customUrl: "http://192.168.1.50:8082/v1",
                customApiKey: "k-custom",
                autoUseAahLanGpu: true,
                autoUseInvoiceVisionGpu: true,
                overrideLanPeers: activePeers,
                overrideInvoiceVisionGpu: (true, "http://192.168.1.17:8081", "k-iv"));
            Check(candidates.Count == 4 &&
                  candidates[0].SourceLabel == "Custom Remote GPU" && candidates[0].BaseUrl == "http://192.168.1.50:8082" &&
                  candidates[1].SourceLabel == "AAH LAN GPU (Suraj)" && candidates[1].BaseUrl == "http://192.168.1.17:8082" &&
                  candidates[3].SourceLabel == "InvoiceVision Unified GPU" && candidates[3].BaseUrl == "http://192.168.1.17:8081",
                "Unexpected Remote GPU candidate priority order.");

            BankOcrLanGpuPeerRegistry.Unregister("dev-ready");
            Check(BankOcrLanGpuPeerRegistry.GetActivePeers(now).All(p => p.DeviceId != "dev-ready"),
                "Unregister must immediately remove peer.");
        }
        finally
        {
            BankOcrLanGpuPeerRegistry.Clear();
        }

        // 3. Real in-process Kestrel AAH GPU Share Host: coexistence with local InvoiceVision + auth + standalone fallback
        var tempHostDir = Path.Combine(Path.GetTempPath(), $"aah-gpu-host-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHostDir);
        var ivPort = ReservePort();
        var hostPort = ReservePort();
        using var ivListener = new HttpListener();
        ivListener.Prefixes.Add($"http://127.0.0.1:{ivPort}/");
        ivListener.Start();
        using var ivCts = new CancellationTokenSource();
        var ivTask = Task.Run(async () =>
        {
            while (!ivCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await ivListener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                try
                {
                    var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                    byte[] payload;
                    if (path == "/health")
                    {
                        payload = Encoding.UTF8.GetBytes("""{"ok":true,"workerVersion":"2.10.20","gpuName":"NVIDIA GeForce RTX 4050 Laptop GPU","bankOcrModelReady":true,"bankOcrDownloading":false,"bankOcrParallelSlots":3,"activeRole":"bank_ocr"}""");
                        ctx.Response.StatusCode = 200;
                    }
                    else if (path == "/bank-ocr/v1/models")
                    {
                        payload = Encoding.UTF8.GetBytes("""{"object":"list","data":[{"id":"paddleocr-vl-1.6-via-iv"}]}""");
                        ctx.Response.StatusCode = 200;
                    }
                    else if (path == "/bank-ocr/v1/chat/completions")
                    {
                        payload = Encoding.UTF8.GetBytes("""{"id":"chatcmpl-iv","choices":[{"message":{"content":"proxied-via-iv"}}]}""");
                        ctx.Response.StatusCode = 200;
                    }
                    else
                    {
                        payload = Encoding.UTF8.GetBytes("""{"error":"not_found"}""");
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(payload, 0, payload.Length);
                    ctx.Response.Close();
                }
                catch { }
            }
        });

        using var host = BankOcrGpuShareHostService.CreateForTest($"http://127.0.0.1:{ivPort}", tempHostDir);
        try
        {
            var start = host.StartOrReconfigureAsync(hostPort, "aah-secret-8082", null, CancellationToken.None).GetAwaiter().GetResult();
            Check(start.Success && host.IsRunning && host.ListenPort == hostPort, $"AAH GPU Share Host failed to start: {start.Message}");
            Check(start.Message.Contains("Coexisting cleanly via InvoiceVision", StringComparison.Ordinal),
                $"Expected coexistence summary while mock InvoiceVision is running, got: {start.Message}");

            // ProbeRemoteGpuDetailedAsync must recognize aahGpuHost=true & deferred_to_invoicevision & 3 slots
            var probe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync(
                $"http://127.0.0.1:{hostPort}", "aah-secret-8082", CancellationToken.None).GetAwaiter().GetResult();
            Check(probe.IsHealthy &&
                  probe.IsUnifiedGpuWorker &&
                  probe.ParallelSlots == 3 &&
                  probe.NormalizedV1Url == $"http://127.0.0.1:{hostPort}/bank-ocr/v1" &&
                  probe.Detail.Contains("coexisting via InvoiceVision GPU Worker", StringComparison.Ordinal),
                $"Unexpected coexistence probe result: {probe}");

            // Missing/wrong API key must be rejected with 401
            using (var unauthHttp = BankImageOcrRecognitionService.CreateDirectLanHttpClient(TimeSpan.FromSeconds(3), "wrong-key"))
            {
                using var unauthResp = unauthHttp.GetAsync($"http://127.0.0.1:{hostPort}/bank-ocr/v1/models").GetAwaiter().GetResult();
                Check(unauthResp.StatusCode == HttpStatusCode.Unauthorized,
                    $"Expected 401 Unauthorized for wrong API key, got {(int)unauthResp.StatusCode}.");
            }

            // Valid API key must proxy both /bank-ocr/v1/models and /v1/chat/completions through mock InvoiceVision
            using (var authHttp = BankImageOcrRecognitionService.CreateDirectLanHttpClient(TimeSpan.FromSeconds(5), "aah-secret-8082"))
            {
                var modelsBody = authHttp.GetStringAsync($"http://127.0.0.1:{hostPort}/bank-ocr/v1/models").GetAwaiter().GetResult();
                Check(modelsBody.Contains("paddleocr-vl-1.6-via-iv", StringComparison.Ordinal),
                    $"Expected proxied models response from InvoiceVision, got: {modelsBody}");

                using var postContent = new StringContent("""{"model":"paddleocr-vl","messages":[]}""", Encoding.UTF8, "application/json");
                using var chatResp = authHttp.PostAsync($"http://127.0.0.1:{hostPort}/v1/chat/completions", postContent).GetAwaiter().GetResult();
                var chatBody = chatResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                Check(chatResp.IsSuccessStatusCode && chatBody.Contains("proxied-via-iv", StringComparison.Ordinal),
                    $"Expected proxied chat completion response, got HTTP {(int)chatResp.StatusCode}: {chatBody}");
            }

            // Stop InvoiceVision -> AAH GPU Share Host must immediately switch to standalone mode on /health
            ivCts.Cancel();
            try { ivListener.Stop(); } catch { }
            try { ivTask.Wait(1000); } catch { }

            using (var healthHttp = BankImageOcrRecognitionService.CreateDirectLanHttpClient(TimeSpan.FromSeconds(3), null))
            {
                var standaloneHealth = healthHttp.GetStringAsync($"http://127.0.0.1:{hostPort}/health").GetAwaiter().GetResult();
                Check(standaloneHealth.Contains("\"aahGpuHost\":true", StringComparison.Ordinal) &&
                      standaloneHealth.Contains("\"coexistenceMode\":\"standalone\"", StringComparison.Ordinal),
                    $"Expected standalone mode after InvoiceVision stopped, got: {standaloneHealth}");
            }
        }
        finally
        {
            ivCts.Cancel();
            try { ivListener.Stop(); } catch { }
            try { ivTask.Wait(1000); } catch { }
            try { host.StopAsync().GetAwaiter().GetResult(); } catch { }
            try { if (Directory.Exists(tempHostDir)) Directory.Delete(tempHostDir, true); } catch { }
        }

        // 4. Raw standalone llama-server /slots detection
        var rawPort = ReservePort();
        using var rawListener = new HttpListener();
        rawListener.Prefixes.Add($"http://127.0.0.1:{rawPort}/");
        rawListener.Start();
        using var rawCts = new CancellationTokenSource();
        var rawTask = Task.Run(async () =>
        {
            while (!rawCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await rawListener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                try
                {
                    var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                    var payload = path switch
                    {
                        "/health" => Encoding.UTF8.GetBytes("""{"status":"ok"}"""),
                        "/slots" => Encoding.UTF8.GetBytes("""[{"id":0},{"id":1},{"id":2}]"""),
                        _ => Encoding.UTF8.GetBytes("""{}""")
                    };
                    ctx.Response.StatusCode = (path is "/health" or "/slots") ? 200 : 404;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.OutputStream.Write(payload, 0, payload.Length);
                    ctx.Response.Close();
                }
                catch { }
            }
        });
        try
        {
            var rawProbe = BankImageOcrRecognitionService.ProbeRemoteGpuDetailedAsync(
                $"http://127.0.0.1:{rawPort}", string.Empty, CancellationToken.None).GetAwaiter().GetResult();
            Check(rawProbe.IsHealthy && !rawProbe.IsUnifiedGpuWorker && rawProbe.ParallelSlots == 3 &&
                  rawProbe.Detail.Contains("3 parallel GPU slots", StringComparison.Ordinal),
                $"Expected raw llama-server /slots probe to detect 3 slots, got: {rawProbe}");
        }
        finally
        {
            rawCts.Cancel();
            try { rawListener.Stop(); } catch { }
            try { rawTask.Wait(1000); } catch { }
        }

        // 5. Desktop lifecycle & Settings UI contracts (both Main PC and LAN Workstation)
        var desktopDir = FindDesktopSourceDir();
        var appSrc = File.ReadAllText(Path.Combine(desktopDir, "App.xaml.cs"));
        Check(appSrc.Contains("BankOcrGpuShareHostService.ApplyFromPreferencesAsync(Preferences)", StringComparison.Ordinal) &&
              appSrc.Contains("BankOcrGpuShareHostService.ShutdownAll()", StringComparison.Ordinal),
            "App.xaml.cs must start BankOcrGpuShareHostService from preferences and call ShutdownAll() on exit.");

        var settingsXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SettingsView.xaml"));
        var firstHostIdx = settingsXaml.IndexOf("BankOcrGpuHostEnabled", StringComparison.Ordinal);
        var lastHostIdx = settingsXaml.LastIndexOf("BankOcrGpuHostEnabled", StringComparison.Ordinal);
        Check(firstHostIdx > 0 && lastHostIdx > firstHostIdx &&
              settingsXaml.Contains("BankOcrAutoUseAahLanGpu", StringComparison.Ordinal),
            "SettingsView.xaml must expose BankOcrGpuHostEnabled in both Main PC and LAN Workstation settings, plus BankOcrAutoUseAahLanGpu.");
    }

    private static void TestV400730AutomationFolderZipCopyProtectionAndVaultMove()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-folder-protect-{Guid.NewGuid():N}");
        var xyzDir = Path.Combine(tempRoot, "ClientA", "XYZ");
        var appDataRoot = Path.Combine(tempRoot, "AppData");
        Directory.CreateDirectory(xyzDir);
        Directory.CreateDirectory(appDataRoot);

        try
        {
            ApplicationDataPaths.ConfigureRootOverride(appDataRoot);
            ApplicationDataPaths.EnsureFolders();

            var reg = new AutomationFolderRegistration
            {
                FolderId = "FLD-TEST-730",
                ClientId = 42,
                ClientName = "ClientA",
                FinancialYear = "2025-26",
                FolderPath = xyzDir,
                FolderName = "XYZ",
                IsPaused = false
            };

            // 1. Exclusive OS lock blocks ZipFile.CreateFromDirectory & File.Copy (same OS read path as Explorer Zip/Copy)
            using (var protection = new AutomationFolderProtectionService())
            {
                Check(protection.EnsureFolderLock(reg) && protection.IsFolderLocked(reg.FolderId),
                    "EnsureFolderLock must acquire exclusive lock on active Automation Folder.");

                var lockFile = Path.Combine(xyzDir, AutomationFolderProtectionService.LockFileName);
                Check(File.Exists(lockFile) && (File.GetAttributes(lockFile) & FileAttributes.Hidden) == 0,
                    "Guard lock file must exist and remain non-hidden so Explorer Compress-to-ZIP does not skip it.");

                var zipBlocked = false;
                var zipPath = Path.Combine(tempRoot, "ClientA.zip");
                try { ZipFile.CreateFromDirectory(Path.Combine(tempRoot, "ClientA"), zipPath); }
                catch (IOException) { zipBlocked = true; }
                Check(zipBlocked, "Zipping a parent folder containing a locked Automation Folder must throw IOException.");

                var copyBlocked = false;
                try { File.Copy(lockFile, Path.Combine(tempRoot, "copied.lock"), overwrite: true); }
                catch (IOException) { copyBlocked = true; }
                Check(copyBlocked, "Copying the active guard lock file must throw IOException.");

                protection.ReleaseFolderLock(reg.FolderId, deleteGuardFile: true);
                Check(!protection.IsFolderLocked(reg.FolderId) && !File.Exists(lockFile),
                    "ReleaseFolderLock(deleteGuardFile: true) must release handle and delete guard file.");
            }

            // 2. Verified Move-to-Protected-Vault removes imported files & PDF companions from XYZ while preserving exact bytes in Vault
            var jpgPath = Path.Combine(xyzDir, "sbi_page1.jpg");
            var jpgBytes = Encoding.UTF8.GetBytes("FAKE-JPEG-BANK-STATEMENT-PAGE-1-CONTENT");
            File.WriteAllBytes(jpgPath, jpgBytes);

            var pdfPath = Path.Combine(xyzDir, "hdfc_stmt.pdf");
            var pdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4 FAKE BANK PDF CONTENT");
            File.WriteAllBytes(pdfPath, pdfBytes);
            var companionPath = Path.Combine(xyzDir, "hdfc_stmt__CONFIRMED_LINED.pdf");
            File.WriteAllBytes(companionPath, Encoding.UTF8.GetBytes("%PDF-1.4 COMPANION"));

            var movedJpg = AutomationFolderProtectionService.TryMoveImportedFileToProtectedVault(
                reg, jpgPath, null, "Bank OCR", null, out var jpgVaultPath, out var jpgDetail);
            Check(movedJpg && !File.Exists(jpgPath) && File.Exists(jpgVaultPath) &&
                  File.ReadAllBytes(jpgVaultPath).SequenceEqual(jpgBytes),
                $"Expected verified vault move for JPG; moved={movedJpg}, detail={jpgDetail}");

            var movedPdf = AutomationFolderProtectionService.TryMoveImportedFileToProtectedVault(
                reg, pdfPath, null, "Bank PDF", null, out var pdfVaultPath, out var pdfDetail);
            Check(movedPdf && !File.Exists(pdfPath) && !File.Exists(companionPath) &&
                  File.Exists(pdfVaultPath) && File.ReadAllBytes(pdfVaultPath).SequenceEqual(pdfBytes),
                $"Expected verified vault move for PDF + companion cleanup; moved={movedPdf}, detail={pdfDetail}");

            // 3. Control files, Bank Suspense Mapping, and Hub-generated exports must NOT be moved out of XYZ
            Check(!AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, ".aah-folder"), "Other") &&
                  !AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, AutomationFolderProtectionService.LockFileName), "Other") &&
                  !AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, "Portal Login Credentials.lnk"), "Other") &&
                  !AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, "AAH_TALLY_LIVE_CURRENT.xml"), "Other") &&
                  !AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, "AAH_TALLY_REPORTS", "pack.zip"), "Other") &&
                  !AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, "suspense.xlsx"), "Bank Suspense Mapping") &&
                  !AutomationFolderProtectionService.IsVaultEligibleFile(reg, Path.Combine(xyzDir, "AAH_CL001_2025-26_Diagnostic.xlsx"), "Bank Statement"),
                "Control files, Tally artifacts, Bank Suspense sheets, and Hub diagnostics must stay excluded from auto-vault move.");

            // 4. NTFS Write-Only Drop-Box ACL apply & clean restore (never locks out current user)
            var aclApply = AutomationFolderProtectionService.ApplyNonAdminDropBoxAcl(xyzDir);
            Check(aclApply.Success, $"ApplyNonAdminDropBoxAcl failed: {aclApply.Message}");
            var probeFile = Path.Combine(xyzDir, "owner_still_has_access.txt");
            File.WriteAllText(probeFile, "ok");
            Check(File.ReadAllText(probeFile) == "ok", "Current AAH user must retain full read/write access after ApplyNonAdminDropBoxAcl.");
            File.Delete(probeFile);

            var aclRestore = AutomationFolderProtectionService.RestoreStandardNtfsAcl(xyzDir);
            Check(aclRestore.Success, $"RestoreStandardNtfsAcl failed: {aclRestore.Message}");

            // 5. Wiring & Settings UI contracts
            var desktopDir = FindDesktopSourceDir();
            var bgSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
            Check(bgSrc.Contains("_folderProtection.EnsureFolderLock(", StringComparison.Ordinal) &&
                  bgSrc.Contains("_folderProtection.ReleaseFolderLock(", StringComparison.Ordinal) &&
                  bgSrc.Contains("_folderProtection.Dispose()", StringComparison.Ordinal) &&
                  bgSrc.Contains("TryMoveImportedFileToProtectedVault(", StringComparison.Ordinal),
                "BackgroundAutomationService must wire folder lock lifecycle, cleanup, and auto-vault move.");

            var settingsXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SettingsView.xaml"));
            Check(settingsXaml.Contains("AutomationProtectBlockZipCopy", StringComparison.Ordinal) &&
                  settingsXaml.Contains("AutomationMoveImportedToVault", StringComparison.Ordinal) &&
                  settingsXaml.Contains("SweepImportedToVaultCommand", StringComparison.Ordinal) &&
                  settingsXaml.Contains("ApplyNtfsDropBoxCommand", StringComparison.Ordinal),
                "SettingsView.xaml must expose Automation Folder Protection toggles and actions.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { AutomationFolderProtectionService.RestoreStandardNtfsAcl(xyzDir); } catch { }
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400731MoveFolderPreviousFyCarryForwardAndModernPanels()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-v731-{Guid.NewGuid():N}");
        var appDataRoot = Path.Combine(tempRoot, "AppData");
        Directory.CreateDirectory(appDataRoot);

        try
        {
            // A. Automation Folder move with byte-exact copy, source cleanup & conflict safety
            var srcFolder = Path.Combine(tempRoot, "MoveSrc", "XYZ");
            var subFolder = Path.Combine(srcFolder, "2025-26");
            Directory.CreateDirectory(subFolder);
            var bankBytes = Encoding.UTF8.GetBytes("%PDF-1.4 MOVE-TEST-BANK-BYTES");
            var invBytes = Encoding.UTF8.GetBytes("INVOICE,AMOUNT\nINV-01,2500.00\n");
            File.WriteAllBytes(Path.Combine(srcFolder, "stmt.pdf"), bankBytes);
            File.WriteAllBytes(Path.Combine(subFolder, "sales.csv"), invBytes);

            var dstFolder = Path.Combine(tempRoot, "MoveDst", "XYZ");
            BackgroundAutomationService.MoveDirectoryCrossDriveWithRollback(srcFolder, dstFolder);
            Check(!Directory.Exists(srcFolder) &&
                  File.ReadAllBytes(Path.Combine(dstFolder, "stmt.pdf")).SequenceEqual(bankBytes) &&
                  File.ReadAllBytes(Path.Combine(dstFolder, "2025-26", "sales.csv")).SequenceEqual(invBytes),
                "MoveDirectoryCrossDriveWithRollback must relocate nested folder contents accurately and clean up source.");

            var srcConflict = Path.Combine(tempRoot, "ConflictSrc");
            Directory.CreateDirectory(srcConflict);
            File.WriteAllText(Path.Combine(srcConflict, "new.txt"), "new-data");
            var dstConflict = Path.Combine(tempRoot, "ConflictDst");
            Directory.CreateDirectory(dstConflict);
            File.WriteAllText(Path.Combine(dstConflict, "existing.txt"), "keep-me");
            var conflictRejected = false;
            try { BackgroundAutomationService.MoveDirectoryCrossDriveWithRollback(srcConflict, dstConflict); }
            catch (IOException) { conflictRejected = true; }
            Check(conflictRejected &&
                  File.ReadAllText(Path.Combine(dstConflict, "existing.txt")) == "keep-me" &&
                  File.ReadAllText(Path.Combine(srcConflict, "new.txt")) == "new-data",
                "MoveDirectoryCrossDriveWithRollback must refuse overwriting a non-empty destination without data loss.");

            var desktopDir = FindDesktopSourceDir();
            var bgSrc = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
            Check(bgSrc.Contains("MoveLinkedFolder(", StringComparison.Ordinal) &&
                  bgSrc.Contains("MoveDirectoryCrossDriveWithRollback(", StringComparison.Ordinal),
                "BackgroundAutomationService must expose MoveLinkedFolder and MoveDirectoryCrossDriveWithRollback.");
            Check(File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "SettingsViewModel.cs")).Contains("MoveSelectedFolderCommand", StringComparison.Ordinal) &&
                  File.ReadAllText(Path.Combine(desktopDir, "Views", "SettingsView.xaml")).Contains("MoveSelectedFolderCommand", StringComparison.Ordinal) &&
                  File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "DashboardViewModel.cs")).Contains("MoveLinkedFolderCommand", StringComparison.Ordinal) &&
                  File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml")).Contains("MoveLinkedFolderCommand", StringComparison.Ordinal),
                "Both Settings and Dashboard must wire Move Folder commands.");

            // B. Complete Previous FY carry-forward without leaking PY transactions/balances/Tally IDs
            ApplicationDataPaths.ConfigureRootOverride(appDataRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;
            var cs = $"Data Source={dbPath};Pooling=False;";

            var clients = new SqliteClientRepository(dbPath);
            clients.Initialize();
            var pyGstin = MakeValidGstin("29CARRY7311A1Z");
            var source = clients.Save(new ClientProfile { ClientCode = "PY731-24", ClientName = "Omega Trading Co", Gstin = pyGstin, FinancialYear = "2024-25" });
            var target = clients.Save(new ClientProfile { ClientCode = "CY731-25", ClientName = "Omega Trading Co", Gstin = pyGstin, FinancialYear = "2025-26" });

            var masters = new SqliteMasterRepository(cs);
            masters.Initialize();
            masters.Upsert(source.Id, source.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = source.Id, FinancialYear = source.FinancialYear,
                    Type = "Ledger", Name = "Cloud Hosting Vendors", Parent = "Sundry Creditors"
                }
            ]);

            var stock = new SqliteStockMasterRepository();
            stock.Initialize();
            stock.UpsertUnits(source.Id, source.FinancialYear,
            [
                new StockUnitRecord
                {
                    ClientId = source.Id, FinancialYear = source.FinancialYear,
                    Name = "NOS", FormalName = "Numbers", ReportingUqc = "NOS-NUMBERS"
                }
            ]);
            stock.UpsertStockItems(source.Id, source.FinancialYear,
            [
                new StockItemRecord
                {
                    ClientId = source.Id, FinancialYear = source.FinancialYear,
                    Name = "Steel Pipe", BaseUnit = "NOS", HsnSac = "7304"
                }
            ]);

            var banking = new SqliteBankingRepository(cs);
            banking.Initialize();
            var pyAcct = banking.UpsertAccount(new BankAccountRecord
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear,
                BankName = "HDFC Bank", AccountNumber = "502000123456", AccountType = "Current",
                IfscCode = "HDFC0000123", LedgerName = "HDFC Bank - 3456",
                TallyLedgerMasterId = "MID-OLD-731", TallyLedgerGuid = "GUID-OLD-731", TallyLedgerAlterId = 99
            });
            var pyStmtId = banking.SaveStatement(new BankStatementRecord
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear, BankAccountId = pyAcct.Id,
                SourceFile = "py_hdfc.pdf", FileHash = "HASH-PY-731", ImportedUtc = DateTime.UtcNow
            });
            banking.InsertTransactions(
            [
                new BankTransactionRecord
                {
                    ClientId = source.Id, FinancialYear = source.FinancialYear, StatementId = pyStmtId,
                    BankAccountId = pyAcct.Id, TransactionDate = new DateTime(2024, 9, 10),
                    Narration = "PY RENT TRANSFER", NormalizedNarration = "PY RENT TRANSFER",
                    Debit = 15000m, TransactionId = "TXN-PY-731", Fingerprint = "FP-PY-731",
                    ImportedUtc = DateTime.UtcNow
                }
            ]);
            banking.UpsertLedgerMapping(new BankLedgerMapping
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear,
                BankFilter = "All", VoucherType = "Payment", SummaryName = "CLOUD HOSTING",
                LedgerName = "Cloud Hosting Vendors", MasterGroup = "Sundry Creditors", Status = "Mapped"
            });
            banking.SaveCashSettings(new CashEntrySettings
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear,
                LayoutMode = "Single Amount", DefaultCommonLedger = "Petty Cash", OpeningBalance = 98765m
            });

            var partyRepo = new SqlitePartyLedgerMappingRepository(dbPath);
            partyRepo.Initialize();
            partyRepo.SaveRules(source.Id, source.FinancialYear, GstAccountLedgerModules.Purchase,
            [
                new PartyLedgerMappingRule(
                    0, source.Id, source.FinancialYear, GstAccountLedgerModules.Purchase,
                    "ABC SUPPLIER", "abcsupplier", "abcsupplier", MakeValidGstin("29ABCSU1234F1Z"),
                    "ABC Suppliers Pvt Ltd", "MID-PARTY-731", DateTime.UtcNow)
            ]);

            var salesMap = new SqliteSalesMappingRepository();
            salesMap.Initialize();
            salesMap.SaveProfile(source.Id, source.FinancialYear, new SalesMappingProfile
            {
                HeaderSignature = "SIG-SALES-731", SheetName = "Sales", HeaderRow = 2, DataStartRow = 3,
                GstTreatment = "AUTO", TaxColumnMode = "SINGLE",
                Mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Party"] = "Customer Name" }
            });

            var purchMap = new SqlitePurchaseMappingRepository();
            purchMap.Initialize();
            purchMap.Save(source.Id, source.FinancialYear, new PurchaseMappingProfile
            {
                HeaderSignature = "SIG-PURCH-731", SheetName = "Purchases", HeaderRow = 1, DataStartRow = 2,
                Mapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Vendor"] = "Supplier Name" }
            });

            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            journalRepo.SaveSettings(new JournalGenerationSettings
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear,
                FilingFrequency = "Monthly", SettlementLedgerMode = "Single",
                SingleSettlementLedger = "Electronic Credit Ledger",
                OpeningBooksBalance = 44000m, UpdatedUtc = DateTime.UtcNow
            });
            journalRepo.UpsertPendingLedgerMappings(source.Id, source.FinancialYear, ["Internet Charges"]);
            var srcJournalRow = journalRepo.GetLedgerMappings(source.Id, source.FinancialYear, pendingOnly: false).Single();
            journalRepo.ResolveLedgerMapping(srcJournalRow.PersistentId, "Indirect Expenses");

            var financeRepo = new SqliteFinanceControlRepository();
            financeRepo.Initialize();
            financeRepo.SaveFixedAssetPostingLedgerMapping(new FixedAssetPostingLedgerMappingRecord
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear,
                AssetLedgerName = "Laptop Computers", AssetLedgerMasterId = "MID-FA-731",
                AccumulatedLedgerName = "Accumulated Dep - Laptops", AccumulatedLedgerMasterId = "MID-AD-731",
                UpdatedUtc = DateTime.UtcNow
            });
            financeRepo.SaveFixedAssetDepreciationSettings(new FixedAssetDepreciationSettingsRecord
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear,
                DepreciationMethod = "WDV", CommonDepreciationRate = 40m, UpdatedUtc = DateTime.UtcNow
            });

            var governance = new SqliteGovernanceRepository();
            governance.Initialize();
            governance.SaveRecurringProfile(new RecurringTransactionProfile
            {
                ClientId = source.Id, FinancialYear = source.FinancialYear, Module = "Journal",
                ProfileName = "Monthly Audit Fee", Frequency = "Monthly", Interval = 1,
                StartDate = new DateTime(2024, 5, 1), NextRunDate = new DateTime(2025, 3, 1),
                AutoCreateAsDraft = true, TemplateJson = "{\"amt\":5000}", IsActive = true
            });
            governance.SetClientLanAvailable(source.Id, true);
            governance.SaveUser(new ApplicationUserRecord
            {
                WindowsUserName = "STAFF731", DisplayName = "Staff 731",
                RoleName = GovernanceRoles.Accountant, IsActive = true
            });
            governance.SetUserClientAccess("STAFF731", source.Id, source.FinancialYear, true, null);

            var prefs = new SqliteApplicationPreferenceRepository();
            prefs.Initialize();
            prefs.Set($"ClientSchedule.{source.Id}.{source.FinancialYear}.OverrideAdvancedRules", "True");
            new ClientAutoImportPolicyService().Set(source.Id, false);

            var carryResult = new ClientPreviousFyCarryForwardService(
                clients, masters, stock, banking, partyRepo, salesMap, purchMap, journalRepo, financeRepo, governance, prefs)
                .CarryForward(source, target);

            Check(carryResult.AccountingMasters >= 1 &&
                  masters.Get(target.Id, target.FinancialYear, false, "Cloud Hosting Vendors").Count == 1 &&
                  stock.GetStockItems(target.Id, target.FinancialYear).Any(s => s.Name == "Steel Pipe") &&
                  stock.GetUnits(target.Id, target.FinancialYear).Any(u => u.Name == "NOS"),
                "PY carry-forward must clone accounting Masters, Stock Items, and Units.");

            var cyAcct = banking.GetAccounts(target.Id, target.FinancialYear).Single(a => a.AccountNumber == "502000123456");
            Check(cyAcct.LedgerName == "HDFC Bank - 3456" &&
                  string.IsNullOrEmpty(cyAcct.TallyLedgerMasterId) &&
                  string.IsNullOrEmpty(cyAcct.TallyLedgerGuid) &&
                  cyAcct.TallyLedgerAlterId == 0 &&
                  banking.GetLedgerMappings(target.Id, target.FinancialYear, false)
                      .Any(m => m.SummaryName == "CLOUD HOSTING" && m.LedgerName == "Cloud Hosting Vendors" && m.Status == "Mapped"),
                "PY carry-forward must clone Bank Accounts (clearing Tally IDs) and confirmed Bank Ledger Mappings.");

            Check(banking.GetTransactions(target.Id, target.FinancialYear).Count == 0 &&
                  banking.GetStatements(target.Id, target.FinancialYear).Count == 0,
                "CRITICAL: PY carry-forward must NEVER copy prior-year bank statements or transactions.");

            var cyCash = banking.GetCashSettings(target.Id, target.FinancialYear);
            var cyJournal = journalRepo.GetSettings(target.Id, target.FinancialYear);
            Check(partyRepo.GetRules(target.Id, target.FinancialYear, GstAccountLedgerModules.Purchase).Count == 1 &&
                  salesMap.GetAllProfiles(target.Id, target.FinancialYear).Any(p => p.HeaderSignature == "SIG-SALES-731") &&
                  purchMap.GetAll(target.Id, target.FinancialYear).Any(p => p.HeaderSignature == "SIG-PURCH-731") &&
                  cyJournal.SingleSettlementLedger == "Electronic Credit Ledger" && cyJournal.OpeningBooksBalance == 0m &&
                  journalRepo.GetLedgerMappings(target.Id, target.FinancialYear, false).Any(m => m.LedgerName == "Internet Charges" && m.Status == "Resolved") &&
                  cyCash.DefaultCommonLedger == "Petty Cash" && cyCash.OpeningBalance == 0m &&
                  financeRepo.GetFixedAssetPostingLedgerMappings(target.Id, target.FinancialYear).Any(f => f.AssetLedgerName == "Laptop Computers" && string.IsNullOrEmpty(f.AssetLedgerMasterId)) &&
                  financeRepo.GetFixedAssetDepreciationSettings(target.Id, target.FinancialYear).CommonDepreciationRate == 40m &&
                  governance.GetRecurringProfiles(target.Id, target.FinancialYear, "Journal").Single().NextRunDate == new DateTime(2026, 3, 1) &&
                  prefs.Get($"ClientSchedule.{target.Id}.{target.FinancialYear}.OverrideAdvancedRules") == "True" &&
                  !new ClientAutoImportPolicyService().Get(target.Id).Enabled &&
                  governance.IsClientLanAvailable(target.Id) &&
                  governance.HasExplicitClientAccess("STAFF731", target.Id, target.FinancialYear),
                "PY carry-forward must transfer Party rules, Sales/Purchase maps, Journal/Cash/FA settings (zeroed balances), +1 yr Recurring profiles, schedule overrides, Auto-Import policy, LAN & User Access.");

            // C. Modern UI theme & Create Client revamp XAML contracts (Accounting & shared only)
            var controlsXaml = File.ReadAllText(Path.Combine(desktopDir, "Themes", "Controls.xaml"));
            Check(controlsXaml.Contains("DialogHeaderBorderStyle", StringComparison.Ordinal) &&
                  controlsXaml.Contains("DialogHeroCardStyle", StringComparison.Ordinal) &&
                  controlsXaml.Contains("DialogSectionCardStyle", StringComparison.Ordinal) &&
                  controlsXaml.Contains("DialogFooterBorderStyle", StringComparison.Ordinal),
                "Themes/Controls.xaml must define modern reusable dialog panel styles.");

            var clientViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "ClientManagementView.xaml"));
            Check(clientViewXaml.Contains("DialogHeaderBorderStyle", StringComparison.Ordinal) &&
                  clientViewXaml.Contains("DialogSectionCardStyle", StringComparison.Ordinal) &&
                  clientViewXaml.Contains("CarryForwardMastersAndStock", StringComparison.Ordinal) &&
                  clientViewXaml.Contains("CarryForwardBankAndPartyMappings", StringComparison.Ordinal) &&
                  clientViewXaml.Contains("CarryForwardSalesPurchaseJournalCash", StringComparison.Ordinal) &&
                  clientViewXaml.Contains("CarryForwardPortalAndAccess", StringComparison.Ordinal),
                "ClientManagementView.xaml must use modern dialog cards and expose all 4 PY carry-forward scope toggles.");

            var netCredXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "NetworkCredentialSetupWindow.xaml"));
            Check(!netCredXaml.Contains("WindowBackgroundBrush", StringComparison.Ordinal) &&
                  netCredXaml.Contains("{DynamicResource AppBackgroundBrush}", StringComparison.Ordinal),
                "NetworkCredentialSetupWindow.xaml must replace WindowBackgroundBrush with DynamicResource AppBackgroundBrush.");

            var revampedDialogs = new[]
            {
                "SalesHeaderMappingWindow.xaml", "PurchaseHeaderMappingWindow.xaml",
                "InventoryItemNameAssignmentWindow.xaml", "SalesStockToolsWindow.xaml",
                "SalesStockBulkReviewWindow.xaml", "SalesB2CCustomerNamesWindow.xaml",
                "SalesB2BCustomerNamesWindow.xaml", "AdvancedReconciliationWindow.xaml",
                "EmptyLedgerExportWindow.xaml", "LedgerMappingPreviewWindow.xaml",
                "AdvancedClosingEntryDetailsWindow.xaml", "BalanceClosingEntryWindow.xaml",
                "RecurringDateEditorWindow.xaml", "RecurringSetupWindow.xaml",
                "AccountingGroupBrowserWindow.xaml", "NewGroupMasterWindow.xaml",
                "NewLedgerMasterWindow.xaml", "MasterMergeWindow.xaml",
                "FolderRegistrationWindow.xaml", "PortalCredentialPromptWindow.xaml",
                "QuickLanUserWindow.xaml", "NetworkCredentialSetupWindow.xaml"
            };
            foreach (var dlgName in revampedDialogs)
            {
                var xaml = File.ReadAllText(Path.Combine(desktopDir, "Views", dlgName));
                Check(xaml.Contains("{DynamicResource AppBackgroundBrush}", StringComparison.Ordinal) &&
                      !xaml.Contains("Background=\"#F8FAFC\"", StringComparison.Ordinal) &&
                      !xaml.Contains("Background=\"#F1F5F9\"", StringComparison.Ordinal) &&
                      !xaml.Contains("Background=\"White\"", StringComparison.Ordinal),
                    $"{dlgName} must use DynamicResource AppBackgroundBrush and contain no legacy hardcoded backgrounds.");
            }
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400732CreateClientStudioModalAndOverlays()
    {
        var desktopDir = FindDesktopSourceDir();
        var vmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "ClientManagementViewModel.cs"));
        Check(vmCs.Contains("public bool IsEditingExistingClient => EditingId > 0;", StringComparison.Ordinal) &&
              vmCs.Contains("public bool IsCreatingNewClient => EditingId == 0;", StringComparison.Ordinal) &&
              vmCs.Contains("public bool IsFreshNewClientMode", StringComparison.Ordinal) &&
              vmCs.Contains("public string LivePreviewClientTitle =>", StringComparison.Ordinal),
            "ClientManagementViewModel.cs must expose Studio Modal helper properties for Fresh vs PY mode, New vs Edit footer, and live preview title.");

        var viewCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "ClientManagementView.xaml.cs"));
        Check(viewCs.Contains("viewModel.IsEditorOpen && viewModel.CloseEditorCommand.CanExecute(null)", StringComparison.Ordinal) &&
              viewCs.Contains("public void FocusClientCodeBox()", StringComparison.Ordinal),
            "ClientManagementView.xaml.cs must close Client Editor Studio Modal on Escape and keep FocusClientCodeBox().");

        var clientXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "ClientManagementView.xaml"));
        Check(clientXaml.Contains("MaxWidth=\"1060\"", StringComparison.Ordinal) &&
              clientXaml.Contains("IsFreshNewClientMode", StringComparison.Ordinal) &&
              clientXaml.Contains("Kind=\"DomainPlus\"", StringComparison.Ordinal) &&
              clientXaml.Contains("Kind=\"CardAccountDetailsOutline\"", StringComparison.Ordinal) &&
              clientXaml.Contains("Kind=\"SourceBranch\"", StringComparison.Ordinal) &&
              clientXaml.Contains("Kind=\"ShieldCheckOutline\"", StringComparison.Ordinal) &&
              clientXaml.Contains("IsEditingExistingClient", StringComparison.Ordinal) &&
              clientXaml.Contains("IsCreatingNewClient", StringComparison.Ordinal) &&
              clientXaml.Contains("MotionBehaviors.SlideInFromRight", StringComparison.Ordinal) &&
              clientXaml.Contains("x:Name=\"ClientCodeBox\"", StringComparison.Ordinal) &&
              clientXaml.Contains("x:Name=\"ClientEditorGroupButton\"", StringComparison.Ordinal),
            "ClientManagementView.xaml must render the centered 2-column Create/Edit Client Studio Modal and preserve User Access SlideInFromRight animation.");

        var folderRegXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "FolderRegistrationWindow.xaml"));
        Check(folderRegXaml.Contains("Kind=\"FolderPlusOutline\"", StringComparison.Ordinal),
            "FolderRegistrationWindow.xaml must display the modern header icon badge.");
    }

    private static void TestV400733GroupWisePreviousFyImportAll()
    {
        var desktopDir = FindDesktopSourceDir();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-v400733-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        ApplicationDataPaths.ConfigureRootOverride(tempRoot);
        try
        {
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;
            var cs = $"Data Source={dbPath};Pooling=False;";

            var clients = new SqliteClientRepository(dbPath);
            var masters = new SqliteMasterRepository(cs);
            var banking = new SqliteBankingRepository(cs);
            var governance = new SqliteGovernanceRepository();
            var prefs = new SqliteApplicationPreferenceRepository();
            clients.Initialize();
            masters.Initialize();
            banking.Initialize();
            governance.Initialize();
            prefs.Initialize();

            // Create nested Groups: CA / Santosh Kumar S -> Company Group / Branch Clients
            var grouping = new ClientGroupCatalogData();
            var caGroup = new ClientGroupFolderRecord { Id = "grp-ca-733", Name = "Santosh Kumar S", Type = "CA", ParentId = "" };
            var firmGroup = new ClientGroupFolderRecord { Id = "grp-cg-733", Name = "Branch Clients", Type = "Company Group", ParentId = caGroup.Id };
            grouping.Folders.Add(caGroup);
            grouping.Folders.Add(firmGroup);

            var alphaPy = clients.Save(new ClientProfile
            {
                ClientCode = "CL001", ClientName = "Alpha Traders", LegalName = "Alpha Traders", TradeName = "Alpha Traders",
                Gstin = "29ABCDE1234F1Z5", Pan = "ABCDE1234F", State = "Karnataka", FinancialYear = "2024-25"
            });
            var betaPy = clients.Save(new ClientProfile
            {
                ClientCode = "CL002", ClientName = "Beta Enterprises", LegalName = "Beta Enterprises", TradeName = "Beta Enterprises",
                Gstin = "29FGHIJ5678K1Z2", AdditionalGstins = ["29FGHIJ5678K2Z1"], Pan = "FGHIJ5678K", State = "Karnataka", FinancialYear = "2024-25"
            });
            var gammaPy = clients.Save(new ClientProfile
            {
                ClientCode = "CL003", ClientName = "Gamma Corp", LegalName = "Gamma Corp", TradeName = "Gamma Corp",
                Gstin = "29LMNOP9012Q1Z8", Pan = "LMNOP9012Q", State = "Karnataka", FinancialYear = "2024-25"
            });
            var gammaCy = clients.Save(new ClientProfile
            {
                ClientCode = "CL004", ClientName = "Gamma Corp", LegalName = "Gamma Corp", TradeName = "Gamma Corp",
                Gstin = "29LMNOP9012Q1Z8", Pan = "LMNOP9012Q", State = "Karnataka", FinancialYear = "2025-26"
            });
            var archivedPy = clients.Save(new ClientProfile
            {
                ClientCode = "CL005", ClientName = "Archived Old Co", LegalName = "Archived Old Co", TradeName = "Archived Old Co",
                Gstin = "29QRSTU3456V1Z1", Pan = "QRSTU3456V", State = "Karnataka", FinancialYear = "2024-25"
            });
            clients.Archive(archivedPy.Id);

            grouping.Assignments.Add(new ClientGroupAssignmentRecord { ClientId = alphaPy.Id, FolderId = caGroup.Id });
            grouping.Assignments.Add(new ClientGroupAssignmentRecord { ClientId = betaPy.Id, FolderId = firmGroup.Id });
            grouping.Assignments.Add(new ClientGroupAssignmentRecord { ClientId = gammaPy.Id, FolderId = caGroup.Id });
            grouping.Assignments.Add(new ClientGroupAssignmentRecord { ClientId = gammaCy.Id, FolderId = caGroup.Id });
            grouping.Assignments.Add(new ClientGroupAssignmentRecord { ClientId = archivedPy.Id, FolderId = firmGroup.Id });
            prefs.Set(ClientGroupingCatalog.PreferenceKey, ClientGroupingCatalog.Save(grouping));

            // Seed carry-forward data on Alpha (master, bank account + rule, AND PY statement/txn that must NOT be copied)
            masters.Upsert(alphaPy.Id, alphaPy.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = alphaPy.Id, FinancialYear = alphaPy.FinancialYear, Type = "Ledger",
                    Name = "Office Rent Expense", Parent = "Indirect Expenses"
                }
            ]);
            var bankAcct = banking.UpsertAccount(new BankAccountRecord
            {
                ClientId = alphaPy.Id, FinancialYear = alphaPy.FinancialYear, BankName = "ICICI Bank",
                AccountNumber = "000901234567", AccountType = "Current", LedgerName = "ICICI Current A/c",
                TallyLedgerMasterId = "TALLY-M-733", TallyLedgerGuid = "GUID-733", TallyLedgerAlterId = 77
            });
            banking.UpsertLedgerMapping(new BankLedgerMapping
            {
                ClientId = alphaPy.Id, FinancialYear = alphaPy.FinancialYear,
                BankFilter = "All", VoucherType = "Payment", SummaryName = "AWS CLOUD",
                LedgerName = "Cloud Hosting", MasterGroup = "Indirect Expenses", Status = "Mapped"
            });
            var pyStmtId = banking.SaveStatement(new BankStatementRecord
            {
                ClientId = alphaPy.Id, FinancialYear = alphaPy.FinancialYear, BankAccountId = bankAcct.Id,
                SourceFile = "py_733.pdf", FileHash = "HASH-PY-733", ImportedUtc = DateTime.UtcNow
            });
            banking.InsertTransactions(
            [
                new BankTransactionRecord
                {
                    ClientId = alphaPy.Id, FinancialYear = alphaPy.FinancialYear, BankAccountId = bankAcct.Id,
                    StatementId = pyStmtId, TransactionDate = new DateTime(2024, 6, 15),
                    Narration = "PY TXN NEVER COPY", NormalizedNarration = "PY TXN NEVER COPY",
                    Debit = 12000m, TransactionId = "TXN-PY-733", Fingerprint = "FP-PY-733",
                    ImportedUtc = DateTime.UtcNow
                }
            ]);

            // Seed Branch + separate branch books flag on Beta
            prefs.Set(ClientBranchCatalog.Key(betaPy.Id), ClientBranchCatalog.Serialize(new[]
            {
                new ClientBranchRecord { BranchId = "BR-BLR", Name = "Bengaluru HO", Gstin = betaPy.Gstin },
                new ClientBranchRecord { BranchId = "BR-MYS", Name = "Mysuru Branch", Gstin = "29FGHIJ5678K2Z1" }
            }));
            prefs.Set(BranchAccountingModePreference.Key(betaPy.Id), "true");

            string ResolvePath(ClientGroupCatalogData data, string folderId)
            {
                var names = new List<string>();
                var byId = data.Folders.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
                var cursor = folderId;
                var guard = 0;
                while (!string.IsNullOrWhiteSpace(cursor) && byId.TryGetValue(cursor, out var f) && guard++ < 16)
                {
                    names.Insert(0, f.Name);
                    cursor = f.ParentId;
                }
                return string.Join(" / ", names);
            }

            var allClients = clients.GetAll(includeArchived: true);
            var caPlan = ClientPreviousFyCarryForwardService.BuildGroupBatchPlan(
                grouping, allClients, caGroup.Id, "2024-25", ResolvePath);
            Check(caPlan.Count == 3, $"CA group 2024-25 plan must list 3 active clients (Alpha, Beta, Gamma) excluding archived; got {caPlan.Count}.");
            Check(caPlan.Count(x => x.IsEligible) == 2, "Only Alpha and Beta should be eligible; Gamma already exists in 2025-26.");
            Check(caPlan.Single(x => x.SourceClient.Id == gammaPy.Id).IsEligible == false &&
                  caPlan.Single(x => x.SourceClient.Id == gammaPy.Id).StatusText.Contains("2025-26", StringComparison.Ordinal),
                "Gamma must be marked ineligible as already existing in FY 2025-26.");
            Check(caPlan.Single(x => x.SourceClient.Id == betaPy.Id).GroupPath == "Santosh Kumar S / Branch Clients",
                "Nested child Group path must be preserved in batch plan.");

            var firmPlan = ClientPreviousFyCarryForwardService.BuildGroupBatchPlan(
                grouping, allClients, firmGroup.Id, "2024-25", ResolvePath);
            Check(firmPlan.Count == 1 && firmPlan[0].SourceClient.Id == betaPy.Id && firmPlan[0].IsEligible,
                "Child Firm group 2024-25 plan must contain only eligible Beta.");

            // Execute batch import for CA group (eligible items: Alpha + Beta)
            var carryService = new ClientPreviousFyCarryForwardService(
                clientRepository: clients, masterRepository: masters, bankingRepository: banking,
                governanceRepository: governance, preferenceRepository: prefs);
            var summary = carryService.ImportGroupBatch(
                caPlan.Where(x => x.IsEligible).ToArray(),
                new PreviousFyCarryForwardOptions(true, true, true, true));

            Check(summary.CreatedCount == 2 && summary.FailedCount == 0 && summary.SkippedExistingCount == 0,
                $"Expected 2 created, 0 skipped, 0 failed; got {summary.CreatedCount}/{summary.SkippedExistingCount}/{summary.FailedCount}.");
            Check(summary.CreatedClients.Select(c => c.ClientCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2 &&
                  summary.CreatedClients.All(c => c.FinancialYear == "2025-26"),
                "Created clients must have unique sequential CL### codes and target FY 2025-26.");

            var alphaCy = summary.CreatedClients.Single(c => c.ClientName == "Alpha Traders");
            var betaCy = summary.CreatedClients.Single(c => c.ClientName == "Beta Enterprises");

            // Group assignments preserved verbatim (Alpha -> CA, Beta -> nested Firm)
            var reloadedGrouping = ClientGroupingCatalog.Load(prefs.Get(ClientGroupingCatalog.PreferenceKey));
            Check(reloadedGrouping.Assignments.LastOrDefault(a => a.ClientId == alphaCy.Id)?.FolderId == caGroup.Id,
                "Alpha 2025-26 must retain original CA group assignment.");
            Check(reloadedGrouping.Assignments.LastOrDefault(a => a.ClientId == betaCy.Id)?.FolderId == firmGroup.Id,
                "Beta 2025-26 must retain original nested Firm sub-group assignment.");

            // Alpha carry-forward verified + zero PY vouchers/transactions
            Check(masters.Get(alphaCy.Id, "2025-26", false, "Office Rent Expense").Count == 1,
                "Alpha 2025-26 must inherit accounting Masters from PY.");
            var alphaCyAcct = banking.GetAccounts(alphaCy.Id, "2025-26").Single(a => a.AccountNumber == "000901234567");
            Check(string.IsNullOrEmpty(alphaCyAcct.TallyLedgerMasterId) && alphaCyAcct.TallyLedgerAlterId == 0 &&
                  banking.GetLedgerMappings(alphaCy.Id, "2025-26", false).Any(m => m.SummaryName == "AWS CLOUD" && m.Status == "Mapped"),
                "Alpha 2025-26 must inherit Bank Account (cleared Tally IDs) and confirmed Bank Ledger Mappings.");
            Check(banking.GetStatements(alphaCy.Id, "2025-26").Count == 0 &&
                  banking.GetTransactions(alphaCy.Id, "2025-26").Count == 0,
                "CRITICAL: Batch Group PY import must NEVER copy prior-year statements or transactions.");

            // Beta branch catalog & separate branch books flag preserved
            var betaCyBranches = ClientBranchCatalog.Resolve(betaCy, prefs.Get(ClientBranchCatalog.Key(betaCy.Id)));
            Check(betaCyBranches.Count == 2 &&
                  betaCyBranches.Any(b => b.Name == "Mysuru Branch") &&
                  BranchAccountingModePreference.IsEnabled(prefs.Get(BranchAccountingModePreference.Key(betaCy.Id))),
                "Beta 2025-26 must preserve branch list and EnableSeparateBranchBooks setting.");

            // Re-running plan must show 0 eligible left (all 3 now exist in 2025-26)
            var refreshedClients = clients.GetAll(includeArchived: true);
            var postPlan = ClientPreviousFyCarryForwardService.BuildGroupBatchPlan(
                reloadedGrouping, refreshedClients, caGroup.Id, "2024-25", ResolvePath);
            Check(postPlan.Count == 3 && postPlan.All(x => !x.IsEligible),
                "After batch import, re-planning CA group for 2024-25 must mark all 3 clients as already existing in 2025-26.");

            // XAML & code-behind contract checks
            var clientXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "ClientManagementView.xaml"));
            Check(clientXaml.Contains("x:Name=\"PreviousFyBrowserList\"", StringComparison.Ordinal) &&
                  clientXaml.Contains("PreviousFyGroupWise", StringComparison.Ordinal) &&
                  clientXaml.Contains("PreviousFyClientWise", StringComparison.Ordinal) &&
                  clientXaml.Contains("PreviousFySearchText", StringComparison.Ordinal) &&
                  clientXaml.Contains("NavigatePreviousFyUpCommand", StringComparison.Ordinal) &&
                  clientXaml.Contains("PreviousFyBrowseGroup_Click", StringComparison.Ordinal) &&
                  clientXaml.Contains("x:Name=\"PreviousFyGroupSourceFyCombo\"", StringComparison.Ordinal) &&
                  clientXaml.Contains("x:Name=\"PreviousFyGroupBatchGrid\"", StringComparison.Ordinal) &&
                  clientXaml.Contains("IsPreviousFyGroupBatchMode", StringComparison.Ordinal) &&
                  clientXaml.Contains("ShowSingleClientEditorForm", StringComparison.Ordinal) &&
                  clientXaml.Contains("SaveClientButtonText", StringComparison.Ordinal) &&
                  clientXaml.Contains("SelectAllPreviousFyBatchCommand", StringComparison.Ordinal) &&
                  clientXaml.Contains("ClearPreviousFyBatchCommand", StringComparison.Ordinal),
                "ClientManagementView.xaml must wire the Group-Wise PY Directory Browser and Batch Group Import Preview.");

            var viewCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "ClientManagementView.xaml.cs"));
            Check(viewCs.Contains("PreviousFyBrowserList_MouseDoubleClick", StringComparison.Ordinal) &&
                  viewCs.Contains("PreviousFyBrowseGroup_Click", StringComparison.Ordinal),
                "ClientManagementView.xaml.cs must support drilling into Groups via double-click and Browse button.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400734InvoiceVisionRemoteGpuParallelQueue()
    {
        // 1. Concurrency policy: local CPU strictly 1; remote GPU = ocrParallelSlots + 1 (clamped 2..8)
        var localStatus = new InvoiceOcrChildBridge.ComputeSystemStatus(
            false, "LOCAL-PC", "Local CPU", "", 0, "CPU", 16, "", "Local CPU", "CPU", 1);
        Check(InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(null) == 1 &&
              InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(localStatus) == 1,
            "Local CPU / offline remote GPU must stay strictly single-invoice concurrency (1).");

        var legacyRemote = new InvoiceOcrChildBridge.ComputeSystemStatus(
            true, "Suraj", "Remote CUDA GPU", "RTX 3050 6GB", 6.0, "Ryzen 7", 7.3, "http://127.0.0.1:8081", "Remote GPU", "Specs", 1);
        Check(InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(legacyRemote) == 2,
            "Remote GPU with 1 OCR slot must allow 2 in-flight invoices (1 GPU + 1 CPU prep overlap).");

        var multiSlotRemote = legacyRemote with { OcrParallelSlots = 3 };
        Check(InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(multiSlotRemote) == 4,
            "Remote GPU with 3 OCR slots (6 GB RTX 3050) must allow 4 in-flight invoices (3 GPU + 1 CPU prep).");

        var highVramRemote = legacyRemote with { OcrParallelSlots = 12 };
        Check(InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(highVramRemote) == 8,
            "Remote GPU concurrency must clamp safely at 8 in-flight invoices.");

        // 2. DynamicExtractionSlotGate concurrency, gating, dynamic resize, and cancellation safety
        var gate = new InvoiceOcrChildBridge.DynamicExtractionSlotGate();
        var entered = new Task[4];
        for (var i = 0; i < 4; i++)
            entered[i] = gate.WaitAsync(4, CancellationToken.None);
        Task.WaitAll(entered, TimeSpan.FromSeconds(2));
        Check(gate.InFlight == 4 && gate.CurrentLimit == 4,
            $"Expected 4 concurrent slots active in DynamicExtractionSlotGate, got {gate.InFlight}/{gate.CurrentLimit}.");

        var blocked5 = gate.WaitAsync(4, CancellationToken.None);
        Check(!blocked5.Wait(40), "5th waiter must stay gated while all 4 slots are in flight.");

        using var ctsCancel = new CancellationTokenSource();
        var blocked6 = gate.WaitAsync(4, ctsCancel.Token);
        ctsCancel.Cancel();
        var canceledOk = false;
        try { blocked6.GetAwaiter().GetResult(); } catch (OperationCanceledException) { canceledOk = true; }
        Check(canceledOk && gate.InFlight == 4,
            "Cancelled waiter must throw OperationCanceledException without leaking or corrupting InFlight count.");

        gate.Release();
        Check(blocked5.Wait(TimeSpan.FromSeconds(2)) && gate.InFlight == 4,
            "Releasing one slot must wake the 5th waiter and keep InFlight == 4.");
        for (var i = 0; i < 4; i++) gate.Release();
        Check(gate.InFlight == 0, $"All slots released must return InFlight to 0; got {gate.InFlight}.");

        // 3. GetComputeSystemStatusAsync parses ocrParallelSlots from /health and reflects it in SpecsText
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var prevEnvUrl = Environment.GetEnvironmentVariable("AAH_REMOTE_GPU_URL");
        var prevEnvKey = Environment.GetEnvironmentVariable("AAH_REMOTE_GPU_KEY");
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                using var stream = client.GetStream();
                var buf = new byte[2048];
                _ = await stream.ReadAsync(buf, serverCts.Token).ConfigureAwait(false);
                var json = "{\"ok\":true,\"workerVersion\":\"2.10.21\",\"hostName\":\"Suraj\",\"gpuName\":\"NVIDIA GeForce RTX 3050 6GB Laptop GPU\",\"vramGb\":6.0,\"cpuName\":\"AMD Ryzen 7 7840HS\",\"ramGb\":7.3,\"ocrModelReady\":true,\"qwenModelReady\":true,\"ocrParallelSlots\":3,\"ocrContextTokens\":18432,\"qwenContextTokens\":5120}";
                var bodyBytes = Encoding.UTF8.GetBytes(json);
                var hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, serverCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(serverCts.Token).ConfigureAwait(false);
            }
            catch { }
        }, serverCts.Token);

        try
        {
            Environment.SetEnvironmentVariable("AAH_REMOTE_GPU_URL", $"http://127.0.0.1:{port}");
            Environment.SetEnvironmentVariable("AAH_REMOTE_GPU_KEY", "");
            InvoiceOcrChildBridge.InvalidateComputeSystemStatusCache();
            var probed = InvoiceOcrChildBridge.GetComputeSystemStatusAsync(serverCts.Token).GetAwaiter().GetResult();
            Check(probed.IsRemoteGpu &&
                  probed.ActiveHostName == "Suraj" &&
                  probed.OcrParallelSlots == 3 &&
                  probed.SpecsText.Contains("3 parallel OCR slots", StringComparison.Ordinal) &&
                  InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(probed) == 4,
                $"Expected Remote GPU Suraj with 3 parallel OCR slots -> 4 in-flight; got IsRemote={probed.IsRemoteGpu}, Slots={probed.OcrParallelSlots}, Specs='{probed.SpecsText}'.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AAH_REMOTE_GPU_URL", prevEnvUrl);
            Environment.SetEnvironmentVariable("AAH_REMOTE_GPU_KEY", prevEnvKey);
            InvoiceOcrChildBridge.InvalidateComputeSystemStatusCache();
            try { listener.Stop(); } catch { }
            try { serverTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    private static void TestV400735IndianDatesAgentPhotoBackupAndDaemonRecycle()
    {
        // 1. Indian dd-MM-yyyy date parsing must NEVER flip day/month even when Windows thread culture is en-US
        var prevCulture = Thread.CurrentThread.CurrentCulture;
        var prevUiCulture = Thread.CurrentThread.CurrentUICulture;
        try
        {
            var enUs = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            Thread.CurrentThread.CurrentCulture = enUs;
            Thread.CurrentThread.CurrentUICulture = enUs;

            var purchaseUtilsType = typeof(SqlitePurchaseRecordRepository).Assembly
                .GetType("AccountingAutomationHub.Infrastructure.Purchases.PurchaseImportUtilities")!;
            var parsePurchaseDate = purchaseUtilsType.GetMethod("ParseExcelDate",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

            foreach (var raw in new[] { "5/8/2026", "5-8-2026", "05-08-2026", "05/08/2026", "05.08.2026", "5.8.2026", "2026-08-05", "5-Aug-2026" })
            {
                var parsed = MobileLinkViewModel.ParseInvoiceDate(raw);
                Check(parsed == new DateTime(2026, 8, 5),
                    $"MobileLinkViewModel.ParseInvoiceDate('{raw}') under en-US must be 2026-08-05, got {parsed:yyyy-MM-dd}.");

                var normalized = InvoiceOcrChildBridge.NormalizeInvoiceDateForAah(raw);
                Check(normalized == "05-08-2026",
                    $"InvoiceOcrChildBridge.NormalizeInvoiceDateForAah('{raw}') under en-US must be '05-08-2026', got '{normalized}'.");

                var purchaseParsed = (DateTime?)parsePurchaseDate.Invoke(null, [raw, false]);
                Check(purchaseParsed == new DateTime(2026, 8, 5),
                    $"PurchaseImportUtilities.ParseDate('{raw}') under en-US must be 2026-08-05, got {purchaseParsed:yyyy-MM-dd}.");
            }
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = prevCulture;
            Thread.CurrentThread.CurrentUICulture = prevUiCulture;
        }

        // 2. StopLocalWarmDaemons cleans up stale warm_daemon.json safely without touching non-Python PIDs
        var tempDaemonDir = Path.Combine(Path.GetTempPath(), $"aah-warm-daemon-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDaemonDir);
        try
        {
            var daemonJson = Path.Combine(tempDaemonDir, "warm_daemon.json");
            File.WriteAllText(daemonJson, $"{{\"pid\": {Environment.ProcessId}, \"port\": 59999}}", Encoding.UTF8);
            InvoiceVisionAutoUpdateService.StopLocalWarmDaemons(daemonJson);
            Check(!File.Exists(daemonJson), "StopLocalWarmDaemons must remove stale warm_daemon.json file safely.");
        }
        finally
        {
            try { if (Directory.Exists(tempDaemonDir)) Directory.Delete(tempDaemonDir, true); } catch { }
        }

        // 3. MobileQueueBackupEntry preserves ChildHandoff result.json & OCR metadata across serialization
        var entry = new MobileQueueBackupEntry
        {
            ScanId = "SCAN-84",
            ClientId = 1,
            FinancialYear = "2026-27",
            InvoiceNumber = "INV 7267",
            InvoiceDate = "14-08-2026",
            Counterparty = "SRI VENKATESHWARA AGENCIES",
            InvoiceTotal = "10500.00",
            PayloadJson = "{\"invoiceNumber\":\"INV 7267\",\"invoiceDate\":\"14-08-2026\"}",
            DocumentOcrState = "Ready",
            ChildResultJsonRelPath = Path.Combine("scan_001_SCAN-84", "ChildHandoff", "result.json"),
            ChildHandoffFlagRelPath = Path.Combine("scan_001_SCAN-84", "ChildHandoff", "handoff_updated.flag")
        };
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<MobileQueueBackupEntry>(
            System.Text.Json.JsonSerializer.Serialize(entry));
        Check(roundTrip is not null &&
              roundTrip.ChildResultJsonRelPath == entry.ChildResultJsonRelPath &&
              roundTrip.DocumentOcrState == "Ready" &&
              roundTrip.InvoiceNumber == "INV 7267" &&
              roundTrip.InvoiceDate == "14-08-2026" &&
              roundTrip.PayloadJson == entry.PayloadJson,
            "MobileQueueBackupEntry must preserve ChildHandoff result.json path and extracted OCR fields across restarts.");

        // 4. Desktop source wiring checks for en-IN culture, Agent Photo race guard, backup restore & warm-daemon recycle
        var desktopDir = FindDesktopSourceDir();
        var appCs = File.ReadAllText(Path.Combine(desktopDir, "App.xaml.cs"));
        Check(appCs.Contains("CultureInfo.GetCultureInfo(\"en-IN\")", StringComparison.Ordinal) &&
              appCs.Contains("FrameworkElement.LanguageProperty.OverrideMetadata", StringComparison.Ordinal),
            "App.xaml.cs must force en-IN thread culture and WPF XmlLanguage at startup.");

        var mobileVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MobileLinkViewModel.cs"));
        Check(mobileVmCs.Contains("ApplyVerifiedInvoiceVisionJson(handoffRaw, skipAgentPhotoRender: true)", StringComparison.Ordinal) &&
              mobileVmCs.Contains("var parsedInvDate = ParseInvoiceDate(invDateRaw);", StringComparison.Ordinal) &&
              mobileVmCs.Contains("var resolvedBmp = scanBmp ?? LoadBitmapNoLock(scanPath);", StringComparison.Ordinal),
            "MobileLinkViewModel must avoid Agent Photo async race, normalize invoiceDate to dd-MM-yyyy, and load scanBmp if null.");

        var lanCs = File.ReadAllText(Path.Combine(desktopDir, "Services", "SecureLanServerService.cs"));
        Check(lanCs.Contains("ChildResultJsonRelPath", StringComparison.Ordinal) &&
              lanCs.Contains("alreadyRestoredComplete", StringComparison.Ordinal),
            "SecureLanServerService must preserve ChildHandoff/result.json across restarts and skip redundant re-OCR.");

        var ivAutoCs = File.ReadAllText(Path.Combine(desktopDir, "Services", "InvoiceVisionAutoUpdateService.cs"));
        Check(ivAutoCs.Contains("StopLocalWarmDaemons();", StringComparison.Ordinal) &&
              ivAutoCs.Contains("InvoiceOcrChildBridge.RemoteGpuExtractionGate.InFlight", StringComparison.Ordinal),
            "InvoiceVisionAutoUpdateService must wait for active OCR extractions and recycle stale local warm daemons.");
    }

    private static void TestV400736UnifiedSalesPurchasePathAndManualMapping()
    {
        // 1. Classifier routes GSTR1 / GSTR2 workbooks deterministically without auto-mapping columns.
        var gstr1Class = AutomationFileClassifier.ClassifyGstReportWorkbook(["GSTR1 Report", "b2b,sez,de", "b2cs"]);
        var gstr1PortalClass = AutomationFileClassifier.ClassifyGstReportWorkbook(["b2b,sez,de", "b2cs"]);
        var gstr2Class = AutomationFileClassifier.ClassifyGstReportWorkbook(["GSTR2 Report", "b2b", "b2bur", "itcr"]);
        var gstr2TabsClass = AutomationFileClassifier.ClassifyGstReportWorkbook(["b2bur", "hsnsum"]);
        Check(gstr1Class?.Kind == AutomationFileKind.Sales && gstr1PortalClass?.Kind == AutomationFileKind.Sales,
            "AutomationFileClassifier must route GSTR1 Report and GSTR-1 portal workbooks to Sales.");
        Check(gstr2Class?.Kind == AutomationFileKind.Purchase && gstr2TabsClass?.Kind == AutomationFileKind.Purchase,
            "AutomationFileClassifier must route GSTR2 Report and GSTR-2 report workbooks to Purchase.");

        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-v736-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clients = new SqliteClientRepository();
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "V736",
                ClientName = "Mitansh Tech Pvt Ltd",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var salesMapRepo = new SqliteSalesMappingRepository();
            salesMapRepo.Initialize();
            var salesRecRepo = new SqliteSalesRecordRepository();
            salesRecRepo.Initialize();
            var purchMapRepo = new SqlitePurchaseMappingRepository();
            purchMapRepo.Initialize();
            var purchRecRepo = new SqlitePurchaseRecordRepository();
            purchRecRepo.Initialize();
            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var stockRepo = new SqliteStockMasterRepository();
            stockRepo.Initialize();
            var actionRepo = new SqliteActionRequiredRepository();
            actionRepo.Initialize();

            static IReadOnlyDictionary<int, string> Row(params string[] vals) =>
                vals.Select((v, idx) => (v, col: idx + 1)).ToDictionary(x => x.col, x => x.v);

            // 2. Sales multi-sheet GSTR1 workbook (blank-column summary tab + populated GSTR1 Report at row 9)
            var salesPath = Path.Combine(tempRoot, "gstr1_sample.xlsx");
            File.WriteAllBytes(salesPath, "gstr1-placeholder"u8.ToArray());

            var gstr1Rows = new Dictionary<int, IReadOnlyDictionary<int, string>>
            {
                [1] = Row("Period", "April 2025 - March 2026"),
                [9] = Row(
                    "GSTIN/UIN", "Party Name", "Transaction Type", "Invoice No.", "Invoice Date",
                    "Invoice Value", "Rate", "Cess Rate", "Taxable value",
                    "Integrated Tax Amount", "Central Tax Amount", "State/UT Tax Amount",
                    "Cess Amount", "Place of Supply(Name of state)")
            };
            // Repeated-gross 2-line invoice + 10 regular rows = 12 data rows
            gstr1Rows[11] = Row("29ABCDE1234F1Z5", "Alpha Buyer", "Sale", "MTIPL-56", "23/04/2025", "38000", "18", "0", "17288.14", "0", "1555.93", "1555.93", "0", "Karnataka");
            gstr1Rows[12] = Row("29ABCDE1234F1Z5", "Alpha Buyer", "Sale", "MTIPL-56", "23/04/2025", "38000", "18", "0", "14915.25", "2684.75", "0", "0", "0", "27");
            for (var n = 1; n <= 10; n++)
            {
                gstr1Rows[12 + n] = Row("29ABCDE1234F1Z5", $"Buyer {n}", "Sale", $"MTIPL-{100 + n}", "24/04/2025", "1180", "18", "0", "1000", "0", "90", "90", "0", "Karnataka");
            }

            var b2bGapSummaryRows = new Dictionary<int, IReadOnlyDictionary<int, string>>
            {
                // Intentionally include blank col 9 and blank col 10 -> BuildHeaders produces two string.Empty slots.
                [4] = new Dictionary<int, string>
                {
                    [1] = "GSTIN/UIN of Recipient", [2] = "Receiver Name", [3] = "Invoice Number",
                    [4] = "Invoice date", [5] = "Invoice Value", [6] = "Place Of Supply",
                    [7] = "Rate", [8] = "Taxable Value", [11] = "Cess Amount"
                },
                [5] = new Dictionary<int, string>
                {
                    [1] = "29ABCDE1234F1Z5", [2] = "Summary Row", [3] = "SUM-1",
                    [4] = "24-Apr-2025", [5] = "999999", [6] = "29-Karnataka",
                    [7] = "18", [8] = "847457", [11] = "0"
                }
            };

            var gstr1Workbook = new OpenXmlWorkbookData
            {
                FilePath = salesPath,
                Uses1904DateSystem = false,
                Worksheets = new Dictionary<string, OpenXmlWorksheetData>
                {
                    ["b2b,sez,de"] = new OpenXmlWorksheetData { Name = "b2b,sez,de", State = "visible", MaxRow = 7, Rows = b2bGapSummaryRows },
                    ["GSTR1 Report"] = new OpenXmlWorksheetData { Name = "GSTR1 Report", State = "visible", MaxRow = 22, Rows = gstr1Rows }
                }
            };

            var salesCoord = new SalesUnifiedImportCoordinator(
                new SalesManualImportService(),
                salesMapRepo,
                salesRecRepo,
                masterRepo,
                stockRepo,
                actionRepo);

            var sRes1 = salesCoord.ResolveProfileAndInspect(client.Id, client.FinancialYear, salesPath, gstr1Workbook);
            Check(sRes1.SavedProfile is null && sRes1.RequiresManualReview,
                "First GSTR1 inspection with unmapped GST/POS columns must require manual review.");
            Check(sRes1.Inspection.SheetName == "GSTR1 Report" && sRes1.Inspection.HeaderRow == 9,
                $"Expected GSTR1 Report row 9, got '{sRes1.Inspection.SheetName}' row {sRes1.Inspection.HeaderRow}.");
            foreach (var col in new[] { "Integrated Tax Amount", "Central Tax Amount", "State/UT Tax Amount", "Place of Supply(Name of state)" })
            {
                Check(sRes1.Inspection.UnmappedImportantHeaders.Contains(col, StringComparer.OrdinalIgnoreCase) &&
                      (!sRes1.Inspection.SuggestedMapping.TryGetValue(col, out var tgt) || string.IsNullOrWhiteSpace(tgt)),
                    $"Sales column '{col}' must stay unmapped and flagged for manual mapping.");
            }

            var manualSalesMap = new Dictionary<string, string>(sRes1.Inspection.SuggestedMapping, StringComparer.OrdinalIgnoreCase)
            {
                ["Integrated Tax Amount"] = "Igst",
                ["Central Tax Amount"] = "Cgst",
                ["State/UT Tax Amount"] = "Sgst",
                ["Place of Supply(Name of state)"] = "PlaceOfSupply",
                ["Transaction Type"] = "DocumentType"
            };
            var sExec = salesCoord.ExecuteImport(
                client.Id, client.Gstin, client.ClientName, client.FinancialYear, salesPath,
                sRes1.Inspection, mappingOverride: manualSalesMap, gstTreatmentOverride: "AUTO",
                selectedSheetName: sRes1.Inspection.SheetName, selectedHeaderRow: sRes1.Inspection.HeaderRow,
                selectedDataStartRow: sRes1.Inspection.DataStartRow, saveProfile: true,
                profileHeaderSignature: sRes1.Inspection.HeaderSignature,
                cachedWorkbook: gstr1Workbook, precomputedSourceHash: "V736SALES");

            Check(sExec.InsertedRows == 12 && !sExec.Result.Records.Any(r => r.DocumentNumber == "SUM-1"),
                $"Sales unified import must import only 12 'GSTR1 Report' rows without summary tab SUM-1, got {sExec.InsertedRows}.");
            var mtipl56 = sExec.Result.Records.Where(r => r.DocumentNumber == "MTIPL-56").ToArray();
            Check(mtipl56.Length == 2 && mtipl56.Sum(r => r.DocumentValue) == 38000m &&
                  Math.Abs(mtipl56.Sum(r => r.RoundOff)) <= 0.01m,
                "Sales multi-line repeated-gross MTIPL-56 must reconcile to 38000 with ~0 RoundOff.");

            var sRes2 = salesCoord.ResolveProfileAndInspect(client.Id, client.FinancialYear, salesPath, gstr1Workbook);
            Check(sRes2.SavedProfile is not null && !sRes2.RequiresManualReview &&
                  sRes2.Inspection.UnmappedImportantHeaders.Count == 0,
                "Saved Sales profile must auto-reuse on subsequent GSTR1 imports without manual review.");

            // 3. Purchase multi-sheet GSTR2 workbook (GSTR2 Report with repeated-gross multi-rate KC1000496 + b2b tab)
            var purchPath = Path.Combine(tempRoot, "gstr2_sample.xlsx");
            File.WriteAllBytes(purchPath, "gstr2-placeholder"u8.ToArray());

            var gstr2Rows = new Dictionary<int, IReadOnlyDictionary<int, string>>
            {
                [1] = Row("Period", "April 2025 - March 2026"),
                [9] = Row(
                    "GSTIN/UIN", "Party Name", "Transaction Type", "Invoice No.", "Invoice Date",
                    "Invoice Value", "Rate", "Cess Rate", "Taxable value",
                    "Integrated Tax Amount", "Central Tax Amount", "State/UT Tax Amount",
                    "Cess Amount", "Place of Supply(Name of state)"),
                [11] = Row("27AAACB1234C1Z1", "Vendor Alpha", "Purchase", "KC1000496", "10/05/2025", "71540", "18", "0", "53152.54", "9567.46", "0", "0", "0", "27-Maharashtra"),
                [12] = Row("27AAACB1234C1Z1", "Vendor Alpha", "Purchase", "KC1000496", "10/05/2025", "71540", "28", "0", "6890.63", "1929.38", "0", "0", "0", "27-Maharashtra"),
                [13] = Row("29AAAAB2222B1Z9", "Vendor Beta", "Purchase", "INV-202", "12/05/2025", "1180", "18", "0", "1000", "0", "90", "90", "0", "29-Karnataka")
            };
            var b2bPurchRows = new Dictionary<int, IReadOnlyDictionary<int, string>>
            {
                [4] = Row("GSTIN of Supplier", "Invoice Number", "Invoice date", "Invoice Value", "Place Of Supply", "Rate", "Taxable Value"),
                [5] = Row("27AAACB1234C1Z1", "KC1000496", "10-May-2025", "71540", "27-Maharashtra", "18", "60043.17")
            };

            var gstr2Workbook = new OpenXmlWorkbookData
            {
                FilePath = purchPath,
                Uses1904DateSystem = false,
                Worksheets = new Dictionary<string, OpenXmlWorksheetData>
                {
                    ["b2b"] = new OpenXmlWorksheetData { Name = "b2b", State = "visible", MaxRow = 5, Rows = b2bPurchRows },
                    ["GSTR2 Report"] = new OpenXmlWorksheetData { Name = "GSTR2 Report", State = "visible", MaxRow = 13, Rows = gstr2Rows }
                }
            };

            var purchCoord = new PurchaseUnifiedImportCoordinator(
                new PurchaseManualImportService(),
                purchMapRepo,
                purchRecRepo,
                stockRepo,
                actionRepo);

            var pRes1 = purchCoord.ResolveProfileAndInspect(client.Id, client.FinancialYear, purchPath, gstr2Workbook);
            Check(pRes1.SavedProfile is null && pRes1.RequiresManualReview,
                "First GSTR2 inspection with unmapped GST/POS columns must require manual review.");
            Check(pRes1.Inspection.SheetName == "GSTR2 Report" && pRes1.Inspection.HeaderRow == 9,
                $"Expected GSTR2 Report row 9, got '{pRes1.Inspection.SheetName}' row {pRes1.Inspection.HeaderRow}.");
            foreach (var col in new[] { "Integrated Tax Amount", "Central Tax Amount", "State/UT Tax Amount", "Place of Supply(Name of state)" })
            {
                Check(pRes1.Inspection.UnmappedImportantHeaders.Contains(col, StringComparer.OrdinalIgnoreCase) &&
                      (!pRes1.Inspection.SuggestedMapping.TryGetValue(col, out var tgt) || string.IsNullOrWhiteSpace(tgt)),
                    $"Purchase column '{col}' must stay unmapped and flagged for manual mapping.");
            }

            var manualPurchMap = new Dictionary<string, string>(pRes1.Inspection.SuggestedMapping, StringComparer.OrdinalIgnoreCase)
            {
                ["Integrated Tax Amount"] = "IGST",
                ["Central Tax Amount"] = "CGST",
                ["State/UT Tax Amount"] = "SGST",
                ["Place of Supply(Name of state)"] = "PlaceOfSupply",
                ["Transaction Type"] = "DocumentType"
            };
            // Deliberately pass selectedSheetName: null to prove PurchaseUnifiedImportCoordinator still pins GSTR2 Report.
            var pExec = purchCoord.ExecuteImport(
                client.Id, client.Gstin, client.ClientName, client.FinancialYear, purchPath,
                pRes1.Inspection, mappingOverride: manualPurchMap,
                selectedSheetName: null, selectedHeaderRow: pRes1.Inspection.HeaderRow,
                selectedDataStartRow: pRes1.Inspection.DataStartRow, saveProfile: true,
                profileHeaderSignature: pRes1.Inspection.HeaderSignature,
                cachedWorkbook: gstr2Workbook);

            Check(pExec.AppliedSheetName == "GSTR2 Report" && pExec.InsertedRows == 3,
                $"Purchase unified import must import only 3 'GSTR2 Report' rows without double-importing 'b2b', got {pExec.InsertedRows} from '{pExec.AppliedSheetName}'.");
            var kc = pExec.Result.Records.Where(r => r.DocumentNumber == "KC1000496").ToArray();
            Check(kc.Length == 2 && kc.Sum(r => r.DocumentValue) == 71540m &&
                  Math.Abs(kc.Sum(r => r.RoundOff)) <= 0.05m,
                $"KC1000496 multi-rate repeated-gross invoice must reconcile to 71540 with ~0 RoundOff, got {kc.Sum(r => r.DocumentValue)} / RO={kc.Sum(r => r.RoundOff)}.");

            var pRes2 = purchCoord.ResolveProfileAndInspect(client.Id, client.FinancialYear, purchPath, gstr2Workbook);
            Check(pRes2.SavedProfile is not null && !pRes2.RequiresManualReview &&
                  pRes2.Inspection.UnmappedImportantHeaders.Count == 0,
                "Saved Purchase profile must auto-reuse on subsequent GSTR2 imports without manual review.");

            // 4. Verify single-path coordinator wiring in ViewModels & BackgroundAutomationService
            var desktopDir = FindDesktopSourceDir();
            var salesVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "SalesImportViewModel.cs"));
            var purchVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "PurchaseImportViewModel.cs"));
            var bgAutoCs = File.ReadAllText(Path.Combine(desktopDir, "Services", "BackgroundAutomationService.cs"));
            Check(salesVmCs.Contains("CreateSalesUnifiedCoordinator()", StringComparison.Ordinal) &&
                  purchVmCs.Contains("CreatePurchaseUnifiedCoordinator()", StringComparison.Ordinal) &&
                  bgAutoCs.Contains("CreateSalesUnifiedCoordinator()", StringComparison.Ordinal) &&
                  bgAutoCs.Contains("CreatePurchaseUnifiedCoordinator()", StringComparison.Ordinal) &&
                  !bgAutoCs.Contains("ResolveSalesMappingProfile(", StringComparison.Ordinal) &&
                  !bgAutoCs.Contains("ResolvePurchaseMappingProfile(", StringComparison.Ordinal),
                "SalesImportViewModel, PurchaseImportViewModel, and BackgroundAutomationService must route through unified coordinators with no dead profile resolvers.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400737PartialTwoBOnlyInclusionSkipsInvalidAndAlreadyIncluded()
    {
        static PurchaseImportRecord Make2BOnly(
            long id,
            string gstin,
            string supplier,
            string docNo,
            DateTime date,
            string destination,
            decimal taxable,
            decimal igst,
            decimal cgst,
            decimal sgst,
            decimal rate,
            bool rateKnown) =>
            new()
            {
                PersistentId = id,
                ReconciliationStatus = "2B Only",
                Destination = destination,
                GstApplicability = destination == "2B Only"
                    ? PurchaseTreatmentPolicy.NotIncludedInPurchase
                    : PurchaseTreatmentPolicy.IncludedInPurchase,
                SupplierGstin = gstin,
                SupplierName = supplier,
                DocumentType = "Invoice",
                DocumentNumber = docNo,
                DocumentDate = date,
                GstDate = date,
                Rate = rate,
                RateKnown = rateKnown,
                TaxableValue = taxable,
                Igst = igst,
                Cgst = cgst,
                Sgst = sgst,
                SourceDocumentValue = taxable + igst + cgst + sgst,
                DocumentValue = taxable + igst + cgst + sgst,
                TwoBInvoiceValue = taxable + igst + cgst + sgst,
                TwoBTaxableValue = taxable,
                TwoBIgst = igst,
                TwoBCgst = cgst,
                TwoBSgst = sgst,
                ItemSequence = 1,
                Source2BFile = "gstr2b.json"
            };

        var alreadyIncluded = Make2BOnly(1, "24ASDPK3634P1ZI", "KRISHNA LAM", "4469", new DateTime(2026, 2, 3), "Purchase", 18728.81m, 3371.19m, 0m, 0m, 18m, true);
        var valid1 = Make2BOnly(2, "36CKVPR6310K1ZH", "KREATIV AND CREATIVE", "KC1002993", new DateTime(2026, 3, 24), "2B Only", 37644.07m, 6775.93m, 0m, 0m, 18m, true);
        var valid2 = Make2BOnly(3, "36CKVPR6310K1ZH", "KREATIV AND CREATIVE", "KC1003043", new DateTime(2026, 3, 28), "2B Only", 15542.37m, 2797.63m, 0m, 0m, 18m, true);
        var invalid1 = Make2BOnly(4, "29AISPL6370J1ZH", "GAYATRI HARDWARE", "GHS/9262/25-26", new DateTime(2026, 2, 14), "2B Only", 33532.58m, 0m, 2269.90m, 2269.90m, 0m, false);
        var invalid2 = Make2BOnly(5, "29AISPL6370J1ZH", "GAYATRI HARDWARE", "GHS/9507/25-26", new DateTime(2026, 2, 23), "2B Only", 17070.00m, 0m, 1025.55m, 1025.55m, 0m, false);

        var allRows = new[] { alreadyIncluded, valid1, valid2, invalid1, invalid2 };

        // Mixed selection: valid unpromoted rows must pass cleanly even when invalid or already-included rows are selected too.
        var mixed = PurchaseImportViewModel.PartitionTwoBInclusionCandidates("2025-26", allRows, allRows);
        Check(mixed.AlreadyIncludedInvoiceCount == 1, $"Expected AlreadyIncludedInvoiceCount == 1, got {mixed.AlreadyIncludedInvoiceCount}.");
        Check(mixed.ValidInvoiceCount == 2 && mixed.ValidRows.Count == 2, $"Expected 2 valid invoices/rows, got {mixed.ValidInvoiceCount}/{mixed.ValidRows.Count}.");
        Check(mixed.ValidRows.Select(r => r.DocumentNumber).SequenceEqual(["KC1002993", "KC1003043"]),
            "ValidRows must contain only KC1002993 and KC1003043.");
        Check(mixed.InvalidInvoiceCount == 2 &&
              mixed.ValidationErrors.Any(e => e.Contains("GHS/9262/25-26", StringComparison.Ordinal)) &&
              mixed.ValidationErrors.Any(e => e.Contains("GHS/9507/25-26", StringComparison.Ordinal)),
            "Mixed partition must still report GHS/9262/25-26 and GHS/9507/25-26 validation errors.");

        // Invalid-only selection: must keep blocking all rows.
        var invalidOnly = PurchaseImportViewModel.PartitionTwoBInclusionCandidates("2025-26", allRows, [invalid1, invalid2]);
        Check(invalidOnly.ValidRows.Count == 0 && invalidOnly.InvalidInvoiceCount == 2,
            "Invalid-only selection must produce 0 valid rows and 2 invalid invoices.");

        // Already-included-only selection: must cleanly report already-included and take no action.
        var includedOnly = PurchaseImportViewModel.PartitionTwoBInclusionCandidates("2025-26", allRows, [alreadyIncluded]);
        Check(includedOnly.ValidInvoiceCount == 0 && includedOnly.InvalidInvoiceCount == 0 && includedOnly.AlreadyIncludedInvoiceCount == 1,
            "Already-included-only selection must report AlreadyIncludedInvoiceCount == 1 with 0 valid/invalid.");
    }

    private static void TestV400738HeaderTotalsRecyclingIndianFormatAndGstBreakupUi()
    {
        // 1. Indian grouping for header totals regardless of OS culture.
        Check(DataGridColumnFilterBehavior.FormatHeaderTotal(1313404.86m) == "Σ 13,13,404.86",
            $"Expected Indian formatted header total 'Σ 13,13,404.86', got '{DataGridColumnFilterBehavior.FormatHeaderTotal(1313404.86m)}'.");
        Check(DataGridColumnFilterBehavior.FormatHeaderTotal(614457.41m) == "Σ 6,14,457.41",
            $"Expected Indian formatted header total 'Σ 6,14,457.41', got '{DataGridColumnFilterBehavior.FormatHeaderTotal(614457.41m)}'.");
        Check(DataGridColumnFilterBehavior.FormatHeaderTotal(100587.06m) == "Σ 1,00,587.06",
            $"Expected Indian formatted header total 'Σ 1,00,587.06', got '{DataGridColumnFilterBehavior.FormatHeaderTotal(100587.06m)}'.");

        // 2. Cumulative / point-in-time balance columns must NOT be summed across periods.
        Check(!DataGridColumnFilterBehavior.IsSummablePath(nameof(GstReconciliationRow.BooksNetWithOpening)),
            "BooksNetWithOpening is a cumulative running balance and must not be summed.");
        Check(!DataGridColumnFilterBehavior.IsSummablePath(nameof(GstReconciliationRow.PortalLedgerBalance)),
            "PortalLedgerBalance is a point-in-time balance and must not be summed.");
        Check(!DataGridColumnFilterBehavior.IsSummablePath(nameof(GstReconciliationRow.LedgerDifference)),
            "LedgerDifference is a point-in-time balance difference and must not be summed.");
        Check(!DataGridColumnFilterBehavior.IsSummablePath(nameof(GstLedgerPeriodBalance.ClosingTotal)),
            "ClosingTotal is a point-in-time balance and must not be summed.");
        Check(DataGridColumnFilterBehavior.IsSummablePath(nameof(GstReconciliationRow.BooksItc)),
            "BooksItc is a flow column and must remain summable.");
        Check(DataGridColumnFilterBehavior.IsSummablePath(nameof(GstReconciliationRow.BooksOutput)),
            "BooksOutput is a flow column and must remain summable.");

        // 3. Recycling-safe DataGridColumnHeaderTotalConverter must read the live header.Column.
        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            try
            {
                var sourceCol = new System.Windows.Controls.DataGridTextColumn { Header = "Source Value" };
                var dateCol = new System.Windows.Controls.DataGridTextColumn { Header = "Document Date" };
                DataGridColumnFilterBehavior.SetTotalText(sourceCol, "Σ 6,14,457.41");
                DataGridColumnFilterBehavior.SetTotalText(dateCol, string.Empty);

                var header = new System.Windows.Controls.Primitives.DataGridColumnHeader();
                var colField = typeof(System.Windows.Controls.Primitives.DataGridColumnHeader)
                    .GetField("_column", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("DataGridColumnHeader._column field not found.");
                var converter = new DataGridColumnHeaderTotalConverter();

                colField.SetValue(header, sourceCol);
                var firstText = converter.Convert([header, 9, "Source Value", 1], typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)?.ToString();
                var firstTip = converter.Convert([header, 9, "Source Value", 1], typeof(string), "ToolTip", System.Globalization.CultureInfo.InvariantCulture)?.ToString();
                Check(firstText == "Σ 6,14,457.41", $"Expected Source Value total, got '{firstText}'.");
                Check(firstTip?.Contains("6,14,457.41", StringComparison.Ordinal) == true, $"Expected Source Value tooltip, got '{firstTip}'.");

                // Simulate WPF recycling the same header container for Document Date.
                colField.SetValue(header, dateCol);
                var recycledText = converter.Convert([header, 7, "Document Date", 1], typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)?.ToString();
                var recycledTip = converter.Convert([header, 7, "Document Date", 1], typeof(string), "ToolTip", System.Globalization.CultureInfo.InvariantCulture);
                Check(string.IsNullOrEmpty(recycledText), $"Recycled Document Date header must NOT retain stale total, got '{recycledText}'.");
                Check(recycledTip is null, "Recycled Document Date header must have null ToolTip.");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staError is not null) throw new InvalidOperationException("STA header converter test failed.", staError);

        // 4. GST Reconciliation ViewModel live click/select tax-head breakup & hidden mismatch warning.
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-gstb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;
            new SqliteClientRepository(dbPath).Initialize();
            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();

            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var prefRepo = new SqliteApplicationPreferenceRepository();
            prefRepo.Initialize();
            var reconService = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var journalGen = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var masterSync = new MasterSynchronizationService(masterRepo, purchaseRepo, salesRepo, journalRepo);
            var refreshCoordinator = new AccountingRefreshCoordinator(masterSync, journalGen, reconService, gstRepo, journalRepo);
            var vm = new GstReconciliationViewModel(
                gstRepo,
                journalRepo,
                new Gstr3bPdfImportService(gstRepo),
                new GstLedgerImportService(gstRepo),
                new GstPortalAutoImportService(gstRepo, new Gstr3bPdfImportService(gstRepo), new GstLedgerImportService(gstRepo)),
                refreshCoordinator,
                reconService,
                new EReturnsRootContext(prefRepo),
                new ActiveClientContext(),
                new AccountingLiveChangeHub());

            var row = new GstReconciliationRow
            {
                PeriodKey = "202507",
                PeriodLabel = "Jul 2025",
                BooksOutput = 81453.04m,
                PortalOutput = 81453.06m,
                BooksItc = 143833.90m,
                PortalItc = 146863.70m,
                CashPaid = 586.70m,
                Status = "Mismatch",
                TaxBreakup = new GstReconciliationTaxBreakup
                {
                    IsPopulated = true,
                    BooksOutput = GstTaxHeadAmounts.Create(0m, 40726.52m, 40726.52m),
                    PortalOutput = GstTaxHeadAmounts.Create(26260.20m, 27596.43m, 27596.43m),
                    BooksNormalItc = GstTaxHeadAmounts.Create(123254.02m, 10049.84m, 10049.84m),
                    BooksRcmClaimedItc = GstTaxHeadAmounts.Create(480.20m, 0m, 0m),
                    BooksItc = GstTaxHeadAmounts.Create(123734.22m, 10049.84m, 10049.84m),
                    PortalItc = GstTaxHeadAmounts.Create(126764.02m, 10049.84m, 10049.84m),
                    CashPaid = GstTaxHeadAmounts.Create(586.70m, 0m, 0m)
                }
            };

            vm.ShowBreakupForSelection(row, nameof(GstReconciliationRow.BooksOutput));
            Check(vm.HasSelectedBreakup && vm.SelectedBreakupRows.Count == 3,
                $"Expected 3 Output breakup rows, got {vm.SelectedBreakupRows.Count}.");
            Check(vm.HasSelectedBreakupWarning,
                "Hidden ₹26,260.20 IGST vs CGST/SGST swap with consolidated diff -0.02 must surface head-mismatch warning.");
            var diffRow = vm.SelectedBreakupRows.Single(r => r.IsDifference);
            Check(diffRow.Igst == -26260.20m && diffRow.Cgst == 13130.09m && diffRow.Sgst == 13130.09m,
                $"Unexpected Output diff head breakup: IGST={diffRow.Igst}, CGST={diffRow.Cgst}, SGST={diffRow.Sgst}.");

            vm.ShowBreakupForSelection(row, nameof(GstReconciliationRow.BooksItc));
            Check(vm.SelectedBreakupRows.Any(r => r.Label == "Books Normal ITC") &&
                  vm.SelectedBreakupRows.Any(r => r.Label == "Books RCM Claimed ITC") &&
                  vm.SelectedBreakupRows.Single(r => r.IsDifference).Igst == -3029.80m,
                "Books ITC click must include Normal ITC + RCM Claimed ITC split and IGST diff -3029.80.");

            vm.ShowBreakupForSelection(row, nameof(GstReconciliationRow.CashPaid));
            Check(vm.SelectedBreakupRows.Any(r => r.Label == "6.1 Cash Paid" && r.IsHighlighted && r.Igst == 586.70m),
                "CashPaid click must highlight 6.1 Cash Paid with IGST 586.70.");

            vm.ShowBreakupForSelection(row, null);
            Check(vm.SelectedBreakupRows.Count >= 9, "Full-row selection must show complete period tax-head summary.");

            vm.CloseBreakupCommand.Execute(null);
            Check(!vm.HasSelectedBreakup && vm.SelectedBreakupRows.Count == 0,
                "CloseBreakupCommand must close and clear breakup rows.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400739WarmFromPreparedSnapshotPreservesOpenBreakupAndSkipsUnchanged()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-warm739-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clientRepo = new SqliteClientRepository(dbPath);
            clientRepo.Initialize();
            var clientA = clientRepo.Save(new ClientProfile { ClientCode = "W739A", ClientName = "Branch KA", Gstin = "29AAQCM7513B1ZC", FinancialYear = "2025-26" });
            var clientB = clientRepo.Save(new ClientProfile { ClientCode = "W739B", ClientName = "Branch GJ", Gstin = "24AAQCM7513B1ZM", FinancialYear = "2025-26" });

            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var stockRepo = new SqliteStockMasterRepository();
            stockRepo.Initialize();
            var prefRepo = new SqliteApplicationPreferenceRepository();
            prefRepo.Initialize();

            var clientContext = new ActiveClientContext();
            clientContext.SetCurrent(clientA);
            var liveChangeHub = new AccountingLiveChangeHub();
            var reconService = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var journalGen = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var masterSync = new MasterSynchronizationService(masterRepo, purchaseRepo, salesRepo, journalRepo);
            var refreshCoordinator = new AccountingRefreshCoordinator(masterSync, journalGen, reconService, gstRepo, journalRepo);

            // 1. GstReconciliationViewModel: unchanged snapshot skips ReplaceRange & keeps breakup open;
            //    changed same-client snapshot keeps breakup open and refreshes figures; client switch closes breakup.
            var gstVm = new GstReconciliationViewModel(
                gstRepo,
                journalRepo,
                new Gstr3bPdfImportService(gstRepo),
                new GstLedgerImportService(gstRepo),
                new GstPortalAutoImportService(gstRepo, new Gstr3bPdfImportService(gstRepo), new GstLedgerImportService(gstRepo)),
                refreshCoordinator,
                reconService,
                new EReturnsRootContext(prefRepo),
                clientContext,
                liveChangeHub);

            static GstReconciliationRow BuildGstRow(decimal booksItcIgst, decimal portalItcIgst) => new()
            {
                PeriodKey = "202507",
                PeriodLabel = "Jul 2025",
                BooksItc = booksItcIgst + 20099.68m,
                PortalItc = portalItcIgst + 20099.68m,
                Status = "Mismatch",
                TaxBreakup = new GstReconciliationTaxBreakup
                {
                    IsPopulated = true,
                    BooksNormalItc = GstTaxHeadAmounts.Create(booksItcIgst, 10049.84m, 10049.84m),
                    BooksItc = GstTaxHeadAmounts.Create(booksItcIgst, 10049.84m, 10049.84m),
                    PortalItc = GstTaxHeadAmounts.Create(portalItcIgst, 10049.84m, 10049.84m)
                }
            };

            var snap1 = new ClientWorkspaceSnapshot
            {
                ClientId = clientA.Id,
                FinancialYear = clientA.FinancialYear,
                GstReconciliation = [BuildGstRow(123734.22m, 126764.02m)]
            };
            gstVm.WarmFromPreparedSnapshot(snap1);
            Check(gstVm.Rows.Count == 1, "Expected 1 GST reconciliation row after initial warm.");
            var initialGstRowRef = gstVm.Rows[0];

            gstVm.ShowBreakupForSelection(initialGstRowRef, nameof(GstReconciliationRow.BooksItc));
            Check(gstVm.HasSelectedBreakup && gstVm.SelectedBreakupRows.Any(r => r.IsDifference && r.Igst == -3029.80m),
                "Expected open ITC breakup with IGST diff -3029.80.");

            // Re-warm with identical data (different object instances, same values): must be a complete no-op!
            var snapUnchanged = new ClientWorkspaceSnapshot
            {
                ClientId = clientA.Id,
                FinancialYear = clientA.FinancialYear,
                GstReconciliation = [BuildGstRow(123734.22m, 126764.02m)]
            };
            gstVm.WarmFromPreparedSnapshot(snapUnchanged);
            Check(gstVm.HasSelectedBreakup, "Unchanged WarmFromPreparedSnapshot must NOT close open GST breakup panel.");
            Check(ReferenceEquals(gstVm.Rows[0], initialGstRowRef),
                "Unchanged WarmFromPreparedSnapshot must NOT replace Rows collection instances.");

            // Re-warm with updated figures for SAME Client/FY: breakup stays open and updates to new diff!
            var snapUpdated = new ClientWorkspaceSnapshot
            {
                ClientId = clientA.Id,
                FinancialYear = clientA.FinancialYear,
                GstReconciliation = [BuildGstRow(130000.00m, 126764.02m)]
            };
            gstVm.WarmFromPreparedSnapshot(snapUpdated);
            Check(gstVm.HasSelectedBreakup, "Same-client updated WarmFromPreparedSnapshot must keep open GST breakup panel open.");
            Check(!ReferenceEquals(gstVm.Rows[0], initialGstRowRef), "Changed snapshot must update Rows.");
            Check(gstVm.SelectedBreakupRows.Any(r => r.IsDifference && r.Igst == 3235.98m),
                "Open GST breakup must refresh live to updated IGST diff +3235.98.");

            // Switching Client/FY must clear the breakup panel cleanly.
            clientContext.SetCurrent(clientB);
            Check(!gstVm.HasSelectedBreakup && gstVm.SelectedBreakupRows.Count == 0,
                "Client switch must clear open GST breakup panel.");
            clientContext.SetCurrent(clientA);

            // 2. StockMasterViewModel: unchanged snapshot skips collection rebuild and preserves row instances.
            var stockVm = new StockMasterViewModel(
                stockRepo,
                new TallyMasterImportService(),
                clientContext,
                liveChangeHub,
                null!);
            var stockSnap1 = new ClientWorkspaceSnapshot
            {
                ClientId = clientA.Id,
                FinancialYear = clientA.FinancialYear,
                StockItems = [new StockItemRecord { PersistentId = 11, ClientId = clientA.Id, FinancialYear = clientA.FinancialYear, Name = "Widget A", BaseUnit = "NOS" }]
            };
            stockVm.WarmFromPreparedSnapshot(stockSnap1);
            Check(stockVm.StockItems.Count == 1, "Expected 1 stock item after initial warm.");
            var stockRef = stockVm.StockItems[0];

            var stockSnapUnchanged = new ClientWorkspaceSnapshot
            {
                ClientId = clientA.Id,
                FinancialYear = clientA.FinancialYear,
                StockItems = [new StockItemRecord { PersistentId = 11, ClientId = clientA.Id, FinancialYear = clientA.FinancialYear, Name = "Widget A", BaseUnit = "NOS" }]
            };
            stockVm.WarmFromPreparedSnapshot(stockSnapUnchanged);
            Check(ReferenceEquals(stockVm.StockItems[0], stockRef),
                "StockMasterViewModel unchanged WarmFromPreparedSnapshot must NOT rebuild StockItems.");

            var stockSnapChanged = new ClientWorkspaceSnapshot
            {
                ClientId = clientA.Id,
                FinancialYear = clientA.FinancialYear,
                StockItems = [new StockItemRecord { PersistentId = 11, ClientId = clientA.Id, FinancialYear = clientA.FinancialYear, Name = "Widget B", BaseUnit = "NOS" }]
            };
            stockVm.WarmFromPreparedSnapshot(stockSnapChanged);
            Check(stockVm.StockItems[0].Name == "Widget B",
                "StockMasterViewModel changed WarmFromPreparedSnapshot must reflect updated item name.");

            // 3. Source-level fingerprint guard contracts across all 7 affected ViewModels + Purchase master deps.
            var desktopDir = FindDesktopSourceDir();
            var expectedGuards = new (string File, string Token)[]
            {
                ("GstReconciliationViewModel.cs", "_lastWarmGstFingerprint"),
                ("JournalViewModel.cs", "_lastWarmJournalFingerprint"),
                ("BankingViewModel.cs", "_loadedCashAuthorityFingerprint"),
                ("BankingViewModel.cs", "_loadedMastersAuthorityFingerprint"),
                ("StockMasterViewModel.cs", "_lastWarmStockFingerprint"),
                ("TaxCreditReconciliationViewModel.cs", "_lastWarmTaxCreditFingerprint"),
                ("AccountingStatementViewModel.cs", "_lastWarmStatementFingerprint"),
                ("ActionCenterViewModel.cs", "_lastWarmActionsFingerprint"),
                ("PurchaseImportViewModel.cs", "_lastWarmPurchaseMastersFingerprint")
            };
            foreach (var (file, token) in expectedGuards)
            {
                var content = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", file));
                Check(content.Contains(token, StringComparison.Ordinal),
                    $"{file} must retain unchanged-snapshot guard '{token}'.");
            }
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400740BulkRcmTreatmentMultiRowSelectorsAndNoSelfSaveGridReset()
    {
        // 1. STA test: SearchableComboBox unambiguous filtered prefix ('rev' -> 'Reversed') commits cleanly
        //    even with AllowCustomText=False & SelectFirstVisibleOnNoMatch=False, while ambiguous ('Claimed') restores safely.
        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Windows.Window? win = null;
            try
            {
                var combo = new AccountingAutomationHub.Desktop.Controls.SearchableComboBox
                {
                    SourceItems = new[] { "Claimed in Same Month", "Claimed in Next Month", "Reversed" },
                    Text = "Claimed in Same Month",
                    AllowCustomText = false,
                    SelectFirstVisibleOnNoMatch = false,
                    UpdateSourceWhileTyping = false
                };
                win = new System.Windows.Window
                {
                    Width = 300,
                    Height = 140,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Content = combo
                };
                win.Show();
                combo.ApplyTemplate();
                combo.UpdateLayout();

                combo.BeginTyping("rev");
                var commitMethod = typeof(AccountingAutomationHub.Desktop.Controls.SearchableComboBox)
                    .GetMethod("CommitCurrentText", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                commitMethod.Invoke(combo, null);
                Check(string.Equals(combo.Text, "Reversed", StringComparison.Ordinal),
                    $"Expected unambiguous prefix 'rev' to commit 'Reversed', got '{combo.Text}'.");

                combo.BeginTyping("Claimed");
                commitMethod.Invoke(combo, null);
                Check(string.Equals(combo.Text, "Reversed", StringComparison.Ordinal),
                    $"Expected ambiguous prefix 'Claimed' (2 matches) to restore last committed 'Reversed', got '{combo.Text}'.");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                try { win?.Close(); } catch { }
                dispatcher.InvokeShutdown();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        if (staError is not null)
            throw new InvalidOperationException("v4.0.0.740 SearchableComboBox STA test failed.", staError);

        // 2. Real PurchaseImportViewModel + SQLite test:
        //    Bulk-reversing 5 of 6 June RCM rows updates & persists ALL 5 in SQLite,
        //    and the subsequent WarmFromPreparedSnapshot does NOT ReplaceRange RcmRows.
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-dt-rcm740-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;

            var clientRepo = new SqliteClientRepository(dbPath);
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "RCM740",
                ClientName = "Bulk RCM Co",
                Gstin = "29AAQCM7513B1ZC",
                FinancialYear = "2025-26"
            });

            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath);
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath);
            salesRepo.Initialize();
            var gstRepo = new SqliteGstRepository(dbPath);
            gstRepo.Initialize();
            var journalRepo = new SqliteJournalRepository();
            journalRepo.Initialize();
            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var stockRepo = new SqliteStockMasterRepository();
            stockRepo.Initialize();
            var ledgerMapRepo = new SqliteGstAccountLedgerMappingRepository();
            ledgerMapRepo.Initialize();
            var activityRepo = new SqliteImportActivityRepository();
            activityRepo.Initialize();
            var actionRepo = new SqliteActionRequiredRepository();
            actionRepo.Initialize();
            var prefRepo = new SqliteApplicationPreferenceRepository();
            prefRepo.Initialize();

            var seedRecords = Enumerable.Range(1, 6).Select(i => new PurchaseImportRecord
            {
                Destination = "RCM",
                ReconciliationStatus = "Matched",
                GstApplicability = PurchaseTreatmentPolicy.RcmSameMonth,
                ReverseCharge = "Y",
                SupplierGstin = "29AABCV1234F1Z5",
                SupplierName = "VRL LOGISTICS LIMITED.",
                DocumentType = "Invoice",
                DocumentNumber = $"VRL-0{i}",
                DocumentDate = new DateTime(2025, 6, i * 4),
                GstDate = new DateTime(2025, 6, i * 4),
                TaxableValue = 1000m * i,
                Igst = 50m * i,
                DocumentValue = 1050m * i,
                Rate = 5m,
                RateKnown = true,
                SourceSection = "B2B"
            }).ToArray();

            purchaseRepo.SaveManualImport(client.Id, client.FinancialYear, new PurchaseManualImportResult
            {
                SourcePath = @"C:\temp\rcm-jun.xlsx",
                RcmRows = seedRecords.Length,
                Records = seedRecords
            }, replaceExisting: true);

            var clientContext = new ActiveClientContext();
            clientContext.SetCurrent(client);
            var liveChangeHub = new AccountingLiveChangeHub();
            var reconService = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var journalGen = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var masterSync = new MasterSynchronizationService(masterRepo, purchaseRepo, salesRepo, journalRepo);
            var refreshCoordinator = new AccountingRefreshCoordinator(masterSync, journalGen, reconService, gstRepo, journalRepo);
            var purchaseMapRepo = new SqlitePurchaseMappingRepository();
            purchaseMapRepo.Initialize();
            var clientPrefRepo = new SqliteClientPreferenceRepository();
            clientPrefRepo.Initialize();
            var purchaseVm = new PurchaseImportViewModel(
                null!,
                new PurchaseManualImportService(),
                null!,
                purchaseRepo,
                purchaseMapRepo,
                clientPrefRepo,
                prefRepo,
                new EReturnsRootContext(prefRepo),
                clientContext,
                activityRepo,
                new ImportActivityContext(),
                ledgerMapRepo);
            purchaseVm.AttachParityServices(
                masterRepo,
                refreshCoordinator,
                liveChangeHub: liveChangeHub,
                stockRepository: stockRepo);

            var persistedInitial = purchaseRepo.GetRecords(client.Id, client.FinancialYear);
            Check(persistedInitial.Count == 6, $"Expected 6 seeded RCM rows, got {persistedInitial.Count}.");

            purchaseVm.WarmFromPreparedSnapshot(new ClientWorkspaceSnapshot
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Purchases = persistedInitial
            });
            Check(purchaseVm.RcmRows.Count == 6, $"Expected 6 RcmRows after warm, got {purchaseVm.RcmRows.Count}.");
            var rowRefBeforeBulk = purchaseVm.RcmRows[0];

            // Select 5 entries (rows 2..6) and bulk-apply Reversed.
            var fiveRows = purchaseVm.RcmRows.Skip(1).Take(5).ToArray();
            var applied = purchaseVm.ApplyBulkGstTreatment(fiveRows, PurchaseTreatmentPolicy.RcmReversed);
            Check(applied == 5, $"Expected ApplyBulkGstTreatment to update all 5 selected RCM rows, got {applied}.");
            Check(fiveRows.All(r => r.GstApplicability == PurchaseTreatmentPolicy.RcmReversed),
                "All 5 selected RCM rows must immediately reflect 'Reversed' in memory.");
            Check(purchaseVm.RcmRows[0].GstApplicability == PurchaseTreatmentPolicy.RcmSameMonth,
                "Unselected row 1 must remain 'Claimed in Same Month'.");

            // While pending edits are queued, a stale WarmFromPreparedSnapshot MUST be ignored!
            purchaseVm.WarmFromPreparedSnapshot(new ClientWorkspaceSnapshot
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Purchases = persistedInitial
            });
            Check(fiveRows.All(r => r.GstApplicability == PurchaseTreatmentPolicy.RcmReversed),
                "Stale WarmFromPreparedSnapshot while _pendingLiveEditIds > 0 must NOT wipe pending edits.");

            // Execute OnLiveEditSaveTimerTick directly (same path as DispatcherTimer tick) and verify all 5 persist!
            var tickMethod = typeof(PurchaseImportViewModel)
                .GetMethod("OnLiveEditSaveTimerTick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            tickMethod.Invoke(purchaseVm, [null, EventArgs.Empty]);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var runningField = typeof(PurchaseImportViewModel)
                .GetField("_liveEditSaveRunning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            while ((bool)runningField.GetValue(purchaseVm)! && DateTime.UtcNow < deadline)
                Thread.Sleep(25);

            var persistedAfter = purchaseRepo.GetRecords(client.Id, client.FinancialYear);
            var reversedInDb = persistedAfter.Count(r => r.GstApplicability == PurchaseTreatmentPolicy.RcmReversed);
            Check(reversedInDb == 5, $"Expected ALL 5 selected RCM rows persisted as 'Reversed' in SQLite, got {reversedInDb}.");

            // Now simulate the self-triggered cache rebuild arriving via WarmFromPreparedSnapshot:
            // fingerprint was already synced post-save, so RcmRows must NOT ReplaceRange!
            purchaseVm.WarmFromPreparedSnapshot(new ClientWorkspaceSnapshot
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Purchases = persistedAfter
            });
            Check(ReferenceEquals(purchaseVm.RcmRows[0], rowRefBeforeBulk),
                "Self-save cache WarmFromPreparedSnapshot must NOT ReplaceRange RcmRows and disturb subsequent edits.");

            // 3. Source contracts across Purchase, Sales, Banking, and Cash Entry.
            var desktopDir = FindDesktopSourceDir();
            var purchaseGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseRecordsGrid.xaml"));
            Check(purchaseGridXaml.Contains("x:Name=\"BulkTreatmentBar\"", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("Click=\"ApplyBulkTreatment_Click\"", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("PreviewMouseLeftButtonDown=\"RecordsGrid_PreviewMouseLeftButtonDown\"", StringComparison.Ordinal),
                "PurchaseRecordsGrid.xaml must expose BulkTreatmentBar, ApplyBulkTreatment_Click, and PreviewMouseLeftButtonDown multi-select capture.");

            var purchaseGridCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseRecordsGrid.xaml.cs"));
            Check(purchaseGridCs.Contains("ReferenceEquals(state.Row, row)", StringComparison.Ordinal) &&
                  purchaseGridCs.Contains("QueueAutomaticSaveBatch(", StringComparison.Ordinal) &&
                  purchaseGridCs.Contains("ApplyBulkGstTreatment(", StringComparison.Ordinal),
                "PurchaseRecordsGrid.xaml.cs must bind selector edit state to exact row identity and support batch saves.");

            var salesGridCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesRecordsGrid.xaml.cs"));
            Check(salesGridCs.Contains("ReferenceEquals(state.Row, row)", StringComparison.Ordinal) &&
                  salesGridCs.Contains("QueueAutomaticSaveBatch(", StringComparison.Ordinal),
                "SalesRecordsGrid.xaml.cs must bind selector edit state to exact row identity and support batch saves.");

            var salesVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "SalesImportViewModel.cs"));
            Check(salesVmCs.Contains("if (_pendingLiveEditIds.Count > 0 || _liveEditSaveRunning) return;", StringComparison.Ordinal) &&
                  salesVmCs.Contains("public void QueueAutomaticSaveBatch(", StringComparison.Ordinal),
                "SalesImportViewModel must guard WarmFromPreparedSnapshot during live edits and support batch saves.");

            var bankingCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "BankingView.xaml.cs"));
            Check(bankingCs.Contains("BankStatementGrid_PreviewMouseLeftButtonDown", StringComparison.Ordinal) &&
                  bankingCs.Contains("SaveTransactionRecordsBatch(", StringComparison.Ordinal) &&
                  bankingCs.Contains("BankStatementLedger_DropDownOpened", StringComparison.Ordinal) &&
                  bankingCs.Contains("ApplyBankBulkLedger_Click", StringComparison.Ordinal),
                "BankingView must capture multi-selected rows, arm on DropDownOpened, and provide 1-click batch Ledger apply.");

            var bankingXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "BankingView.xaml"));
            Check(bankingXaml.Contains("x:Name=\"BankBulkLedgerApplyBanner\"", StringComparison.Ordinal) &&
                  bankingXaml.Contains("DropDownOpened=\"BankStatementLedger_DropDownOpened\"", StringComparison.Ordinal),
                "BankingView.xaml must expose BankBulkLedgerApplyBanner and DropDownOpened arming.");

            Check(purchaseGridXaml.Contains("x:Name=\"BulkLedgerApplyBanner\"", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("Click=\"ApplyBulkLedger_Click\"", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("DropDownOpened=\"CostLedger_DropDownOpened\"", StringComparison.Ordinal),
                "PurchaseRecordsGrid.xaml must expose 1-click BulkLedgerApplyBanner and DropDownOpened arming.");

            var salesGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesRecordsGrid.xaml"));
            Check(salesGridXaml.Contains("x:Name=\"BulkLedgerApplyBanner\"", StringComparison.Ordinal) &&
                  salesGridXaml.Contains("Click=\"ApplyBulkLedger_Click\"", StringComparison.Ordinal) &&
                  salesGridXaml.Contains("DropDownOpened=\"LedgerSelector_DropDownOpened\"", StringComparison.Ordinal),
                "SalesRecordsGrid.xaml must expose 1-click BulkLedgerApplyBanner and DropDownOpened arming.");

            var cashCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "CashEntryView.xaml.cs"));
            Check(cashCs.Contains("_pendingRowSaves", StringComparison.Ordinal),
                "CashEntryView must queue rapid row saves instead of dropping rows behind a single boolean flag.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void TestV400741Row1SelectionGstLinkingPdfExcelAndTopBarCalculator()
    {
        // 1. Period navigation helper (Monthly + Quarterly + reverse search parsing).
        Check(GstPeriodNavigationHelper.BuildModuleSearchFilterText("202505", "Monthly") == "May",
            "Monthly 202505 must map to 'May' filter text.");
        Check(GstPeriodNavigationHelper.BuildModuleSearchFilterText("202506", "Quarterly") == "April to June",
            "Quarterly 202506 must map to 'April to June' filter text.");
        Check(GstPeriodNavigationHelper.BuildModuleSearchFilterText("2025Q3", "Quarterly") == "October to December",
            "Quarterly 2025Q3 must map to 'October to December' filter text.");
        Check(GstPeriodNavigationHelper.BuildCompactButtonTag("202505", "Monthly") == "May" &&
              GstPeriodNavigationHelper.BuildCompactButtonTag("202506", "Quarterly") == "Q1",
            "Compact button tags must reflect Monthly ('May') and Quarterly ('Q1').");
        var q1Months = GstPeriodNavigationHelper.GetCoveredMonthKeys("202506", "Quarterly");
        Check(q1Months.SequenceEqual(["202504", "202505", "202506"]),
            "Quarterly Q1 covered months must be 202504, 202505, 202506.");
        Check(GstPeriodNavigationHelper.TryResolvePeriodKeyFromSearchText("May", "2025-26", out var mayKey) && mayKey == "202505",
            "Reverse search 'May' in FY 2025-26 must resolve to 202505.");
        Check(GstPeriodNavigationHelper.TryResolvePeriodKeyFromSearchText("January", "2025-26", out var janKey) && janKey == "202601",
            "Reverse search 'January' in FY 2025-26 must resolve to 202601.");
        Check(GstPeriodNavigationHelper.TryResolvePeriodKeyFromSearchText("April to June", "2025-26", out var q1Key) && q1Key == "202506",
            "Reverse search 'April to June' in FY 2025-26 must resolve to 202506.");

        // 2. Top-bar live multi-selection Calculator pill evaluator across all 8 functions.
        var inactiveEmpty = TopBarCalculatorEvaluator.Evaluate([], LiveCalculatorFunction.Sum);
        Check(!inactiveEmpty.IsActive && inactiveEmpty.DisplayText == "Calculator",
            "Empty selection must display plain 'Calculator' with inactive mode.");
        var inactiveSingle = TopBarCalculatorEvaluator.Evaluate([1234.50m], LiveCalculatorFunction.Sum);
        Check(!inactiveSingle.IsActive && inactiveSingle.DisplayText == "Calculator",
            "Single-cell selection must display plain 'Calculator' with inactive mode.");

        decimal[] sample = [1000m, 250.50m, 49.50m];
        var sumEval = TopBarCalculatorEvaluator.Evaluate(sample, LiveCalculatorFunction.Sum);
        Check(sumEval.IsActive && sumEval.DisplayText == "1,300.00" && sumEval.Symbol == "+",
            $"Expected Sum '1,300.00' (+), got '{sumEval.DisplayText}' ({sumEval.Symbol}).");
        var subEval = TopBarCalculatorEvaluator.Evaluate(sample, LiveCalculatorFunction.Subtract);
        Check(subEval.IsActive && subEval.DisplayText == "700.00" && subEval.Symbol == "−",
            $"Expected click-order Subtract '700.00' (−), got '{subEval.DisplayText}'.");
        var mulEval = TopBarCalculatorEvaluator.Evaluate([12m, 10m, 2m], LiveCalculatorFunction.Multiply);
        Check(mulEval.IsActive && mulEval.DisplayText == "240" && mulEval.Symbol == "×",
            $"Expected Multiply '240' (×), got '{mulEval.DisplayText}'.");
        var divEval = TopBarCalculatorEvaluator.Evaluate([1000m, 4m], LiveCalculatorFunction.Divide);
        Check(divEval.IsActive && divEval.DisplayText == "250" && divEval.Symbol == "÷",
            $"Expected Divide '250' (÷), got '{divEval.DisplayText}'.");
        var divZeroEval = TopBarCalculatorEvaluator.Evaluate([100m, 0m], LiveCalculatorFunction.Divide);
        Check(divZeroEval.IsActive && divZeroEval.DisplayText == "÷0",
            $"Expected divide-by-zero '÷0', got '{divZeroEval.DisplayText}'.");
        var avgEval = TopBarCalculatorEvaluator.Evaluate(sample, LiveCalculatorFunction.Average);
        Check(avgEval.IsActive && avgEval.DisplayText == "433.33" && avgEval.Symbol == "Avg",
            $"Expected Average '433.33' (Avg), got '{avgEval.DisplayText}'.");
        var minEval = TopBarCalculatorEvaluator.Evaluate(sample, LiveCalculatorFunction.Min);
        Check(minEval.IsActive && minEval.DisplayText == "49.50" && minEval.Symbol == "Min",
            $"Expected Min '49.50' (Min), got '{minEval.DisplayText}'.");
        var maxEval = TopBarCalculatorEvaluator.Evaluate(sample, LiveCalculatorFunction.Max);
        Check(maxEval.IsActive && maxEval.DisplayText == "1,000.00" && maxEval.Symbol == "Max",
            $"Expected Max '1,000.00' (Max), got '{maxEval.DisplayText}'.");
        var cntEval = TopBarCalculatorEvaluator.Evaluate(sample, LiveCalculatorFunction.Count);
        Check(cntEval.IsActive && cntEval.DisplayText == "3" && cntEval.Symbol == "#",
            $"Expected Count '3' (#), got '{cntEval.DisplayText}'.");

        // 3. Exact physical Excel row & cell locator for Credit & Cash Ledger CSVs (with blank Row 2!) + stale Downloads PDF recovery.
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-v400741-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        ApplicationDataPaths.ConfigureRootOverride(tempRoot);
        try
        {
            var creditCsv = Path.Combine(tempRoot, "ElectronicCreditLedger.csv");
            File.WriteAllLines(creditCsv,
            [
                "Electronic Credit Ledger",
                "",
                ",,,GSTIN,29ABCDE1234F1Z5",
                ",,,Legal Name,TEST CO",
                ",,,From,01/04/2025",
                ",,,To,31/03/2026",
                "Sr.No,Date,Reference No.,Tax Period if any,Description,Transaction Type,,,,Credit / Debit,,,,Balance Available",
                ",,,,,,Integrated Tax,Central Tax,State Tax,CESS,Total,Integrated Tax,Central Tax,State Tax,CESS,Total",
                "\"-\",\"-\",\"-\",\"-\",\"Opening Balance\",\"-\",\"-\",\"-\",\"-\",\"-\",\"-\",\"0\",\"0\",\"0\",\"0\",\"0\"",
                "\"1\",\"20/11/2025\",\"REF1\",\"Oct-25\",\"ITC accrued\",\"Credit\",\"701\",\"73001\",\"73001\",\"0\",\"146703\",\"701\",\"73001\",\"73001\",\"0\",\"146703\"",
                "\"2\",\"20/11/2025\",\"REF2\",\"Oct-25\",\"Other than reverse charge\",\"Debit\",\"701\",\"43131\",\"43832\",\"0\",\"87664\",\"0\",\"29870\",\"29169\",\"0\",\"59039\""
            ]);

            // Blank line on Row 2 -> Oct-25 Credit is Row 10, Oct-25 Debit (closing) is Row 11!
            var octClosingTotal = GstLedgerImportService.LocatePeriodBalanceCell(creditCsv, "Electronic Credit Ledger", "2025-26", "202510");
            Check(octClosingTotal is not null &&
                  octClosingTotal.RowNumber == 11 &&
                  octClosingTotal.PrimaryCellAddress == "P11" &&
                  octClosingTotal.RowRangeAddress == "L11:P11" &&
                  !octClosingTotal.IsCarriedForward,
                $"Expected Credit Ledger Oct-25 closing at P11 (L11:P11), got {octClosingTotal?.PrimaryCellAddress} ({octClosingTotal?.RowRangeAddress}).");

            var octClosingCgst = GstLedgerImportService.LocatePeriodBalanceCell(creditCsv, "Electronic Credit Ledger", "2025-26", "202510", taxHead: "CGST");
            Check(octClosingCgst is not null && octClosingCgst.PrimaryCellAddress == "M11",
                $"Expected Credit Ledger Oct-25 CGST at M11, got {octClosingCgst?.PrimaryCellAddress}.");

            var octOpeningTotal = GstLedgerImportService.LocatePeriodBalanceCell(creditCsv, "Electronic Credit Ledger", "2025-26", "202510", useOpeningRow: true);
            Check(octOpeningTotal is not null && octOpeningTotal.RowNumber == 10 && octOpeningTotal.PrimaryCellAddress == "P10",
                $"Expected Credit Ledger Oct-25 opening row at P10, got {octOpeningTotal?.PrimaryCellAddress}.");

            var novCarried = GstLedgerImportService.LocatePeriodBalanceCell(creditCsv, "Electronic Credit Ledger", "2025-26", "202511");
            Check(novCarried is not null && novCarried.IsCarriedForward && novCarried.PrimaryCellAddress == "P11" && novCarried.MatchedPeriodKey == "202510",
                "Zero-movement Nov-25 Credit Ledger must resolve to carried-forward Oct-25 row P11.");

            // Official Cash Ledger CSV (56 columns, blank Row 2 -> Jun-25 rows at Excel Row 10 & Row 11).
            var cashRow10 = new string[56];
            cashRow10[0] = "2"; cashRow10[1] = "22/07/2025"; cashRow10[5] = "Jun-25"; cashRow10[6] = "Other than reverse charge"; cashRow10[7] = "Debit";
            cashRow10[37] = "0"; cashRow10[43] = "662"; cashRow10[49] = "662"; cashRow10[55] = "0";
            var cashRow11 = new string[56];
            cashRow11[0] = "3"; cashRow11[1] = "22/07/2025"; cashRow11[5] = "Jun-25"; cashRow11[6] = "Reverse charge"; cashRow11[7] = "Debit";
            cashRow11[37] = "100"; cashRow11[43] = "250"; cashRow11[49] = "350"; cashRow11[55] = "0";
            var cashCsv = Path.Combine(tempRoot, "Electronic_Cash_Ledger.csv");
            File.WriteAllLines(cashCsv,
            [
                "Electronic Cash Ledger",
                "",
                ",,,,,,GSTIN,29ABCDE1234F1Z5",
                ",,,,,,Name,TEST CO",
                ",,,,,,From,01/04/2025",
                ",,,,,,To,31/03/2026",
                "Sr.No,Date,Time,Reporting,Ref,Tax Period,Description,Type",
                "Subheader",
                "1,-,-,-,-,-,Opening Balance,-",
                string.Join(",", cashRow10),
                string.Join(",", cashRow11)
            ]);
            var cashCgst = GstLedgerImportService.LocatePeriodBalanceCell(cashCsv, "Electronic Cash Ledger", "2025-26", "202506", taxHead: "CGST");
            var cashIgst = GstLedgerImportService.LocatePeriodBalanceCell(cashCsv, "Electronic Cash Ledger", "2025-26", "202506", taxHead: "IGST");
            var cashSgst = GstLedgerImportService.LocatePeriodBalanceCell(cashCsv, "Electronic Cash Ledger", "2025-26", "202506", taxHead: "SGST");
            var cashCess = GstLedgerImportService.LocatePeriodBalanceCell(cashCsv, "Electronic Cash Ledger", "2025-26", "202506", taxHead: "CESS");
            Check(cashIgst?.PrimaryCellAddress == "AL11" &&
                  cashCgst?.PrimaryCellAddress == "AR11" &&
                  cashSgst?.PrimaryCellAddress == "AX11" &&
                  cashCess?.PrimaryCellAddress == "BD11",
                $"Expected Cash Ledger Jun-25 closing at AL11/AR11/AX11/BD11, got {cashIgst?.PrimaryCellAddress}/{cashCgst?.PrimaryCellAddress}/{cashSgst?.PrimaryCellAddress}/{cashCess?.PrimaryCellAddress}.");

            // Stale Downloads PDF path recovery via GstPortalSourceState + Automation Folder fallback.
            var movedFolder = Path.Combine(tempRoot, "AutomationVault", "GST", "GSTR-3B");
            Directory.CreateDirectory(movedFolder);
            var movedPdf = Path.Combine(movedFolder, "GSTR3B_29ABCDE1234F1Z5_052025.pdf");
            File.WriteAllText(movedPdf, "%PDF-1.4 stub");
            var staleDownloadsPath = Path.Combine(tempRoot, "MissingDownloads", "GSTR3B_29ABCDE1234F1Z5_052025.pdf");

            var resolvedFromState = GstEvidenceLauncherService.ResolveExistingFilePaths(
                staleDownloadsPath,
                portalStatePaths: [movedPdf]);
            Check(resolvedFromState.Count == 1 && resolvedFromState[0].Equals(Path.GetFullPath(movedPdf), StringComparison.OrdinalIgnoreCase),
                "Stale Downloads PDF path must resolve to existing moved copy from GstPortalSourceState.");

            var resolvedFromFolder = GstEvidenceLauncherService.ResolveExistingFilePaths(
                staleDownloadsPath,
                portalStatePaths: [],
                searchFolders: [Path.Combine(tempRoot, "AutomationVault")],
                expectedGstin: "29ABCDE1234F1Z5",
                expectedPeriodMmYyyy: "052025");
            Check(resolvedFromFolder.Count == 1 && resolvedFromFolder[0].Equals(Path.GetFullPath(movedPdf), StringComparison.OrdinalIgnoreCase),
                "Stale Downloads PDF path must also recover from client Automation Folder scan.");

            // 4. Live ViewModel wiring: GstReconciliationViewModel period selection & PDF/Ledger resolution.
            ApplicationDataPaths.EnsureFolders();
            var dbPath = ApplicationDataPaths.DatabasePath;
            var clientRepo = new SqliteClientRepository(dbPath); clientRepo.Initialize();
            var gstRepo = new SqliteGstRepository(dbPath); gstRepo.Initialize();
            var journalRepo = new SqliteJournalRepository(); journalRepo.Initialize();
            var purchaseRepo = new SqlitePurchaseRecordRepository(dbPath); purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(dbPath); salesRepo.Initialize();
            var masterRepo = new SqliteMasterRepository(); masterRepo.Initialize();
            var prefRepo = new SqliteApplicationPreferenceRepository(); prefRepo.Initialize();
            var govRepo = new SqliteGovernanceRepository(); govRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "V741",
                ClientName = "V741 Test Co",
                FinancialYear = "2025-26",
                Gstin = "29ABCDE1234F1Z5"
            });
            gstRepo.ReplaceReturn(new Gstr3bReturnRecord
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                Gstin = client.Gstin,
                PeriodKey = "202505",
                PeriodLabel = "May-2025",
                FilingFrequency = "Monthly",
                SourcePath = staleDownloadsPath,
                ImportedUtc = DateTime.UtcNow
            });
            gstRepo.UpsertPortalSourceState(new GstPortalSourceState(
                client.Id, client.FinancialYear, client.Gstin, "GSTR-3B", movedPdf, "202505",
                12, DateTime.UtcNow, "meta", "HASH1", DateTime.UtcNow, DateTime.UtcNow, null, "Duplicate"));
            gstRepo.ReplaceLedgerPeriods(client.Id, client.FinancialYear, "Electronic Credit Ledger",
            [
                new GstLedgerPeriodBalance
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Gstin = client.Gstin,
                    LedgerType = "Electronic Credit Ledger",
                    PeriodKey = "202510",
                    PeriodLabel = "Oct 2025",
                    ClosingCgst = 29870m,
                    ClosingSgst = 29169m,
                    SourcePath = creditCsv,
                    ImportedUtc = DateTime.UtcNow
                }
            ], client.Gstin);

            var clientContext = new ActiveClientContext();
            clientContext.SetCurrent(client);
            var liveHub = new AccountingLiveChangeHub();
            var reconService = new GstReconciliationService(gstRepo, journalRepo, purchaseRepo);
            var journalGen = new GstJournalGenerationService(journalRepo, purchaseRepo, salesRepo);
            var masterSync = new MasterSynchronizationService(masterRepo, purchaseRepo, salesRepo, journalRepo);
            var refreshCoord = new AccountingRefreshCoordinator(masterSync, journalGen, reconService, gstRepo, journalRepo);
            var gstVm = new GstReconciliationViewModel(
                gstRepo, journalRepo,
                new Gstr3bPdfImportService(gstRepo),
                new GstLedgerImportService(gstRepo),
                new GstPortalAutoImportService(gstRepo, new Gstr3bPdfImportService(gstRepo), new GstLedgerImportService(gstRepo)),
                refreshCoord,
                reconService,
                new EReturnsRootContext(prefRepo),
                clientContext,
                liveHub);
            gstVm.WarmFromPreparedSnapshot(new ClientWorkspaceSnapshot
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                GstReturns = gstRepo.GetReturns(client.Id, client.FinancialYear),
                GstLedgerPeriods = gstRepo.GetLedgerPeriods(client.Id, client.FinancialYear),
                GstReconciliation =
                [
                    new GstReconciliationRow
                    {
                        ClientId = client.Id,
                        FinancialYear = client.FinancialYear,
                        PeriodKey = "202505",
                        PeriodLabel = "May 2025",
                        HasReturn = true,
                        TaxBreakup = new GstReconciliationTaxBreakup { IsPopulated = true }
                    },
                    new GstReconciliationRow
                    {
                        ClientId = client.Id,
                        FinancialYear = client.FinancialYear,
                        PeriodKey = "202510",
                        PeriodLabel = "Oct 2025",
                        HasCreditLedger = true,
                        TaxBreakup = new GstReconciliationTaxBreakup { IsPopulated = true }
                    }
                ]
            });

            gstVm.SelectReconciliationPeriod("202505");
            Check(gstVm.SelectedReconciliationRow?.PeriodKey == "202505" &&
                  gstVm.OpenSalesButtonLabel == "Open Sales (May)" &&
                  gstVm.OpenPurchaseButtonLabel == "Open Purchase (May)" &&
                  gstVm.OpenJournalButtonLabel == "Open Journal (May)",
                $"Expected GST buttons bound to May, got {gstVm.OpenSalesButtonLabel} / {gstVm.OpenPurchaseButtonLabel} / {gstVm.OpenJournalButtonLabel}.");

            var pdfOptions = gstVm.ResolveReturnPdfOptions("202505");
            Check(pdfOptions.Count == 1 && pdfOptions[0].FilePath.Equals(Path.GetFullPath(movedPdf), StringComparison.OrdinalIgnoreCase),
                "GstReconciliationViewModel must resolve moved GSTR-3B PDF even when Gstr3bReturns.SourcePath pointed to missing Downloads file.");

            var ledgerOptions = gstVm.ResolveLedgerJumpOptions("202510", "Electronic Credit Ledger", "CGST");
            Check(ledgerOptions.Count == 1 && ledgerOptions[0].Location.PrimaryCellAddress == "M11",
                $"Expected Credit Ledger Oct-25 CGST jump option M11, got {ledgerOptions.FirstOrDefault()?.Location.PrimaryCellAddress}.");

            // UpdateReturnSourcePath self-heal verification.
            gstRepo.UpdateReturnSourcePath(client.Id, client.FinancialYear, "202505", client.Gstin, movedPdf);
            var healedReturn = gstRepo.GetReturns(client.Id, client.FinancialYear).Single(r => r.PeriodKey == "202505");
            Check(healedReturn.SourcePath.Equals(Path.GetFullPath(movedPdf), StringComparison.OrdinalIgnoreCase),
                "UpdateReturnSourcePath must persist the recovered file path on Gstr3bReturns.");

            // 5. Source-level UI contracts across Row-1 fix, GST links/PDF/Excel jump, and Top-bar live Calculator pill.
            var desktopDir = FindDesktopSourceDir();
            var purchaseGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseRecordsGrid.xaml"));
            Check(purchaseGridXaml.Contains("Header=\"GST Treatment\" SortMemberPath=\"GstApplicability\"", StringComparison.Ordinal) &&
                  purchaseGridXaml.Contains("IsReadOnly=\"True\"", StringComparison.Ordinal),
                "PurchaseRecordsGrid GST Treatment template column must be IsReadOnly='True' to prevent phantom CellEditEnding re-saves.");
            var purchaseGridCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseRecordsGrid.xaml.cs"));
            Check(purchaseGridCs.Contains("SyncComboCellSelection(", StringComparison.Ordinal) &&
                  purchaseGridCs.Contains("GetSelectedOrActiveRows(", StringComparison.Ordinal),
                "PurchaseRecordsGrid.xaml.cs must sync SearchableComboBox cell selection and retain _lastActiveRow across toolbar focus transfer.");

            var gstViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "GstReconciliationView.xaml"));
            Check(gstViewXaml.Contains("Click=\"OpenSales_Click\"", StringComparison.Ordinal) &&
                  gstViewXaml.Contains("MouseDoubleClick=\"ReconciliationGrid_MouseDoubleClick\"", StringComparison.Ordinal) &&
                  gstViewXaml.Contains("MouseDoubleClick=\"BreakupGrid_MouseDoubleClick\"", StringComparison.Ordinal) &&
                  gstViewXaml.Contains("MouseDoubleClick=\"ReturnSummaryGrid_MouseDoubleClick\"", StringComparison.Ordinal) &&
                  gstViewXaml.Contains("MouseDoubleClick=\"PortalLedgersGrid_MouseDoubleClick\"", StringComparison.Ordinal),
                "GstReconciliationView.xaml must wire Open Sales and double-click PDF/Excel/Module drill-downs.");

            var mainWindowXaml = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml"));
            Check(mainWindowXaml.Contains("x:Name=\"CalculatorMainButton\"", StringComparison.Ordinal) &&
                  mainWindowXaml.Contains("x:Name=\"CalculatorModeButton\"", StringComparison.Ordinal) &&
                  mainWindowXaml.Contains("x:Name=\"CalculatorModeMenu\"", StringComparison.Ordinal) &&
                  mainWindowXaml.Contains("Click=\"CalculatorMode_Click\"", StringComparison.Ordinal),
                "MainWindow.xaml must render the live top-bar Calculator split pill with right-end function selector.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private sealed class V751SampleRow
    {
        public long PersistentId { get; init; }
        public DateTime Date { get; init; }
        public string Ledger { get; init; } = string.Empty;
        public string Narration { get; init; } = string.Empty;
        public decimal Amount { get; init; }
        public string RowType { get; init; } = "Ledger";
    }

    private static void TestV400751UniversalRowHidingDraggableColumnsAndKpiDecks()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-v751-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        Exception? staError = null;

        var staThread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Windows.Window? hostWindow = null;
            try
            {
                ApplicationDataPaths.ConfigureRootOverride(tempRoot);
                ApplicationDataPaths.EnsureFolders();

                var row1 = new V751SampleRow { PersistentId = 101L, Date = new DateTime(2025, 4, 1), Ledger = "Alpha Traders", Narration = "Invoice 1", Amount = 1000m };
                var row2 = new V751SampleRow { PersistentId = 102L, Date = new DateTime(2025, 4, 2), Ledger = "Beta Traders", Narration = "Unwanted Fee", Amount = 250m };
                var rowTotal = new V751SampleRow { PersistentId = 103L, Date = default, Ledger = "Total", Narration = "Total Summary", Amount = 1250m, RowType = "Total" };
                var rows = new System.Collections.ObjectModel.ObservableCollection<V751SampleRow>([row1, row2, rowTotal]);

                static System.Windows.Controls.DataGrid BuildSampleGrid(
                    System.Collections.ObjectModel.ObservableCollection<V751SampleRow> itemsSource,
                    out System.Windows.Controls.DataGridTextColumn dateCol,
                    out System.Windows.Controls.DataGridTextColumn ledgerCol,
                    out System.Windows.Controls.DataGridTextColumn narrationCol,
                    out System.Windows.Controls.DataGridTextColumn amountCol)
                {
                    var g = new System.Windows.Controls.DataGrid
                    {
                        AutoGenerateColumns = false,
                        CanUserAddRows = false,
                        CanUserDeleteRows = false,
                        CanUserReorderColumns = true,
                        FrozenColumnCount = 1,
                        HeadersVisibility = System.Windows.Controls.DataGridHeadersVisibility.All,
                        SelectionUnit = System.Windows.Controls.DataGridSelectionUnit.CellOrRowHeader,
                        ItemsSource = itemsSource
                    };
                    dateCol = new System.Windows.Controls.DataGridTextColumn
                    {
                        Header = "Date",
                        Binding = new System.Windows.Data.Binding(nameof(V751SampleRow.Date)) { StringFormat = "dd-MM-yyyy" }
                    };
                    ledgerCol = new System.Windows.Controls.DataGridTextColumn
                    {
                        Header = "Ledger",
                        Binding = new System.Windows.Data.Binding(nameof(V751SampleRow.Ledger))
                    };
                    narrationCol = new System.Windows.Controls.DataGridTextColumn
                    {
                        Header = "Narration",
                        Binding = new System.Windows.Data.Binding(nameof(V751SampleRow.Narration))
                    };
                    amountCol = new System.Windows.Controls.DataGridTextColumn
                    {
                        Header = "Amount",
                        Binding = new System.Windows.Data.Binding(nameof(V751SampleRow.Amount)) { StringFormat = "N2" }
                    };
                    DataGridColumnFilterBehavior.SetTotalPath(amountCol, nameof(V751SampleRow.Amount));
                    g.Columns.Add(dateCol);
                    g.Columns.Add(ledgerCol);
                    g.Columns.Add(narrationCol);
                    g.Columns.Add(amountCol);
                    DataGridColumnFilterBehavior.SetGridLayoutId(g, "V751::SampleGrid");
                    DataGridColumnFilterBehavior.SetRequiredColumns(g, "Date,Ledger");
                    DataGridColumnFilterBehavior.SetIsEnabled(g, true);
                    DataGridCellSelectionBehavior.SetIsEnabled(g, true);
                    return g;
                }

                static System.Windows.Controls.Primitives.UniformGrid BuildSampleDeck()
                {
                    var d = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
                    var c1 = new System.Windows.Controls.Border { Tag = "CardA", Child = new System.Windows.Controls.TextBlock { Text = "Alpha KPI" } };
                    var c2 = new System.Windows.Controls.Border { Tag = "CardB", Child = new System.Windows.Controls.TextBlock { Text = "Beta KPI" } };
                    var c3 = new System.Windows.Controls.Border { Tag = "CardC", Child = new System.Windows.Controls.TextBlock { Text = "Gamma KPI" } };
                    d.Children.Add(c1);
                    d.Children.Add(c2);
                    d.Children.Add(c3);
                    DraggableCardDeckBehavior.SetDeckId(d, "V751::SampleDeck");
                    return d;
                }

                static void PumpDispatcher(System.Windows.Threading.Dispatcher d, int waitMs = 30)
                {
                    if (waitMs > 0) Thread.Sleep(waitMs);
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    d.BeginInvoke(System.Windows.Threading.DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }

                static void WaitUntil(System.Windows.Threading.Dispatcher d, Func<bool> predicate, string failureMessage)
                {
                    var deadline = Environment.TickCount64 + 2500;
                    while (Environment.TickCount64 < deadline)
                    {
                        PumpDispatcher(d, 40);
                        if (predicate()) return;
                    }
                    throw new InvalidOperationException("ASSERTION FAILED: " + failureMessage);
                }

                var grid = BuildSampleGrid(rows, out var dateCol, out var ledgerCol, out var narrationCol, out var amountCol);
                var deck = BuildSampleDeck();
                var panel = new System.Windows.Controls.StackPanel();
                panel.Children.Add(deck);
                panel.Children.Add(grid);

                hostWindow = new System.Windows.Window
                {
                    Width = 800,
                    Height = 500,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Content = panel
                };
                hostWindow.Show();
                PumpDispatcher(dispatcher, 80);
                grid.UpdateLayout();

                WaitUntil(dispatcher, () => DataGridColumnFilterBehavior.GetTotalText(amountCol) == "Σ 2,500.00",
                    $"Initial Σ total expected 'Σ 2,500.00', got '{DataGridColumnFilterBehavior.GetTotalText(amountCol)}'.");

                // 1. Structural / Total row protection & regular row hide + Σ total exclusion
                Check(!DataGridColumnFilterBehavior.HideRows(grid, [rowTotal]),
                    "Structural RowType='Total' row must never be hidden.");
                Check(DataGridColumnFilterBehavior.HideRows(grid, [row2]),
                    "Regular transaction row must hide cleanly.");
                PumpDispatcher(dispatcher, 40);

                Check(grid.Items.Count == 2 && !grid.Items.Contains(row2),
                    $"Expected hidden row2 filtered out of grid.Items (count={grid.Items.Count}).");
                Check(DataGridColumnFilterBehavior.GetHiddenRowCount(grid) == 1 &&
                      DataGridColumnFilterBehavior.GetHasHiddenGridItems(grid),
                    "HiddenRowCount=1 and HasHiddenGridItems=true should update on DataGrid.");
                WaitUntil(dispatcher, () => DataGridColumnFilterBehavior.GetTotalText(amountCol) == "Σ 2,250.00",
                    $"Hidden row amount (250) must be excluded from Σ total -> expected 'Σ 2,250.00', got '{DataGridColumnFilterBehavior.GetTotalText(amountCol)}'.");

                // 2. Toggle ShowHiddenRows -> row returns dimmed -> Unhide restores clean state
                DataGridColumnFilterBehavior.ToggleShowHiddenRows(grid);
                PumpDispatcher(dispatcher, 40);
                grid.UpdateLayout();
                Check(DataGridColumnFilterBehavior.GetShowHiddenRows(grid) && grid.Items.Count == 3,
                    "ShowHiddenRows toggle must surface hidden row in-place.");
                var realizedHidden = (System.Windows.Controls.DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(row2);
                Check(DataGridColumnFilterBehavior.GetIsRowHidden(realizedHidden) && realizedHidden.Opacity < 0.9,
                    $"Hidden row container must be marked IsRowHidden=true and dimmed (Opacity={realizedHidden.Opacity}).");

                Check(DataGridColumnFilterBehavior.UnhideRows(grid, [row2]), "UnhideRows must restore row2.");
                PumpDispatcher(dispatcher, 40);
                Check(DataGridColumnFilterBehavior.GetHiddenRowCount(grid) == 0 && grid.Items.Count == 3,
                    "HiddenRowCount must return to 0 after unhiding row2.");

                // 3. Column hide/show + Frozen/Required protection + persistence + reset
                Check(!DataGridColumnFilterBehavior.TrySetColumnVisibility(grid, dateCol, false),
                    "Frozen column (FrozenColumnCount=1) must not be hideable.");
                Check(!DataGridColumnFilterBehavior.TrySetColumnVisibility(grid, ledgerCol, false),
                    "RequiredColumns entry ('Ledger') must not be hideable.");
                Check(DataGridColumnFilterBehavior.TrySetColumnVisibility(grid, narrationCol, false),
                    "Non-required unfrozen column ('Narration') must hide cleanly.");
                Check(narrationCol.Visibility == System.Windows.Visibility.Collapsed &&
                      DataGridColumnFilterBehavior.GetHiddenColumnCount(grid) == 1 &&
                      DataGridColumnFilterBehavior.GetHasHiddenGridItems(grid),
                    "Hiding Narration column must collapse it and update HiddenColumnCount=1.");

                DataGridColumnFilterBehavior.ApplyColumnOrderAndVisibility(
                    grid,
                    ["Date|Date", "Ledger|Ledger", "Amount|Amount", "Narration|Narration"],
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Narration|Narration" });
                Check(dateCol.DisplayIndex == 0 && amountCol.DisplayIndex < narrationCol.DisplayIndex,
                    $"Saved column order must keep Date frozen at DisplayIndex 0 and place Amount before Narration ({amountCol.DisplayIndex} vs {narrationCol.DisplayIndex}).");

                // Mount a second grid with identical GridLayoutId to verify persisted restore
                var restoredGrid = BuildSampleGrid(rows, out var rDate, out var rLedger, out var rNarration, out var rAmount);
                panel.Children.Add(restoredGrid);
                PumpDispatcher(dispatcher, 80);
                restoredGrid.UpdateLayout();
                Check(rDate.DisplayIndex == 0 && rAmount.DisplayIndex < rNarration.DisplayIndex &&
                      rNarration.Visibility == System.Windows.Visibility.Collapsed,
                    "Newly loaded DataGrid must restore saved column placement and hidden state automatically.");

                DataGridColumnFilterBehavior.ResetColumnLayout(grid);
                PumpDispatcher(dispatcher, 40);
                Check(dateCol.DisplayIndex == 0 && ledgerCol.DisplayIndex == 1 &&
                      narrationCol.DisplayIndex == 2 && amountCol.DisplayIndex == 3 &&
                      narrationCol.Visibility == System.Windows.Visibility.Visible &&
                      DataGridColumnFilterBehavior.GetHiddenColumnCount(grid) == 0,
                    "ResetColumnLayout must restore canonical DisplayIndex order and column visibility.");

                // 4. DraggableCardDeckBehavior reordering, hide/show, >=1 card guard, and persistence
                Check(DraggableCardDeckBehavior.GetVisibleCardKeys(deck).SequenceEqual(["CardA", "CardB", "CardC"]),
                    "Deck must start with default CardA, CardB, CardC order.");
                Check(DraggableCardDeckBehavior.MoveCardToTarget(deck, "CardC", "CardA"),
                    "MoveCardToTarget should move CardC to first slot.");
                Check(DraggableCardDeckBehavior.GetVisibleCardKeys(deck).SequenceEqual(["CardC", "CardA", "CardB"]),
                    "Unexpected card order after MoveCardToTarget.");
                Check(DraggableCardDeckBehavior.HideCard(deck, "CardB") && deck.Columns == 2,
                    "Hiding 1 card of 3 should shrink UniformGrid.Columns to 2.");
                Check(DraggableCardDeckBehavior.HideCard(deck, "CardC") && deck.Columns == 1,
                    "Hiding 2nd card of 3 should shrink UniformGrid.Columns to 1.");
                Check(!DraggableCardDeckBehavior.HideCard(deck, "CardA"),
                    "Must refuse hiding the last visible KPI card.");

                var restoredDeck = BuildSampleDeck();
                panel.Children.Add(restoredDeck);
                PumpDispatcher(dispatcher, 60);
                Check(DraggableCardDeckBehavior.GetVisibleCardKeys(restoredDeck).SequenceEqual(["CardA"]) &&
                      restoredDeck.Columns == 1 &&
                      DraggableCardDeckBehavior.GetHiddenCardKeys(restoredDeck).Count == 2,
                    "Newly loaded UniformGrid must restore persisted KPI card order, hidden cards, and Columns count.");

                DraggableCardDeckBehavior.ResetDeck(deck);
                PumpDispatcher(dispatcher, 40);
                Check(deck.Columns == 3 && DraggableCardDeckBehavior.GetVisibleCardKeys(deck).SequenceEqual(["CardA", "CardB", "CardC"]),
                    "ResetDeck must restore all 3 KPI cards and Columns=3.");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                hostWindow?.Close();
                dispatcher.InvokeShutdown();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        ApplicationDataPaths.ConfigureRootOverride(null);
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        if (staError is not null)
            throw new InvalidOperationException("WPF v4.0.0.751 regression failed: " + staError.Message, staError);
    }

    private static void TestV400752AppXamlAttachedPropertiesAndStyleSealing()
    {
        // 1. Assembly-wide guard: every DependencyProperty declared on a Desktop type must be registered
        // with its declaring type as OwnerType (prevents XamlParseException: Property can not be null on Trigger).
        var desktopAssembly = typeof(AccountingAutomationHub.Desktop.App).Assembly;
        foreach (var type in desktopAssembly.GetTypes())
        {
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.DeclaredOnly;
            foreach (var field in type.GetFields(flags))
            {
                if (field.FieldType != typeof(System.Windows.DependencyProperty)) continue;
                if (field.GetValue(null) is not System.Windows.DependencyProperty dp) continue;
                Check(dp.OwnerType == type,
                    $"DependencyProperty {type.FullName}.{field.Name} ('{dp.Name}') must be owned by {type.Name}, but OwnerType is {dp.OwnerType.Name}.");
                if (field.IsPublic && type.GetMethod("Get" + dp.Name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) is not null)
                {
                    var dpd = System.ComponentModel.DependencyPropertyDescriptor.FromName(dp.Name, type, typeof(System.Windows.DependencyObject));
                    Check(dpd is not null && ReferenceEquals(dpd.DependencyProperty, dp),
                        $"Public attached DependencyProperty {type.FullName}.{field.Name} ('{dp.Name}') failed DependencyPropertyDescriptor.FromName lookup.");
                }
            }
        }

        // 2. Load the real App.xaml ResourceDictionary, seal every Style & template, and render a live DataGrid
        // exercising DataGridRow, DataGridRowHeader, DataGridColumnHeader, DataGridCell, and DataGridSelectAllButtonStyleKey.
        var appXamlPath = Path.Combine(FindDesktopSourceDir(), "App.xaml");
        Check(File.Exists(appXamlPath), $"App.xaml not found at {appXamlPath}.");
        var appXamlText = File.ReadAllText(appXamlPath, Encoding.UTF8);
        appXamlText = System.Text.RegularExpressions.Regex.Replace(
            appXamlText,
            @"(xmlns:\w+=""clr-namespace:AccountingAutomationHub\.Desktop[^"";]*)""",
            "$1;assembly=AccountingAutomationHub\"");
        var doc = System.Xml.Linq.XDocument.Parse(appXamlText);
        var appRoot = doc.Root ?? throw new InvalidOperationException("App.xaml has no root element.");
        System.Xml.Linq.XNamespace presNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var resDictEl = appRoot.Element(presNs + "Application.Resources")?.Element(presNs + "ResourceDictionary")
                        ?? throw new InvalidOperationException("App.xaml has no Application.Resources/ResourceDictionary.");
        var dictClone = new System.Xml.Linq.XElement(resDictEl);
        foreach (var attr in appRoot.Attributes().Where(a => a.IsNamespaceDeclaration))
        {
            if (dictClone.Attribute(attr.Name) is null)
                dictClone.Add(new System.Xml.Linq.XAttribute(attr.Name, attr.Value));
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-v752-appxaml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        Exception? staError = null;
        var staThread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Windows.Window? hostWindow = null;
            try
            {
                ApplicationDataPaths.ConfigureRootOverride(tempRoot);
                ApplicationDataPaths.EnsureFolders();
                if (!UriParser.IsKnownScheme("pack"))
                    _ = System.IO.Packaging.PackUriHelper.UriSchemePack;

                var ctx = new System.Windows.Markup.ParserContext
                {
                    BaseUri = new Uri("pack://application:,,,/AccountingAutomationHub;component/App.xaml", UriKind.Absolute)
                };
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(dictClone.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)));
                var appResources = (System.Windows.ResourceDictionary)System.Windows.Markup.XamlReader.Load(ms, ctx);

                var sealedStyleCount = 0;
                void SealDictionary(System.Windows.ResourceDictionary rd)
                {
                    foreach (var merged in rd.MergedDictionaries)
                        SealDictionary(merged);
                    foreach (System.Collections.DictionaryEntry entry in rd)
                    {
                        if (entry.Value is System.Windows.Style style)
                        {
                            style.Seal();
                            sealedStyleCount++;
                        }
                        else if (entry.Value is System.Windows.FrameworkTemplate tmpl)
                        {
                            tmpl.Seal();
                        }
                    }
                }
                SealDictionary(appResources);
                Check(sealedStyleCount >= 6, $"Expected >=6 sealed styles from App.xaml, got {sealedStyleCount}.");

                var rowA = new V751SampleRow { PersistentId = 201L, Date = new DateTime(2025, 4, 1), Ledger = "Cash", Narration = "Opening", Amount = 1000m };
                var rowB = new V751SampleRow { PersistentId = 202L, Date = new DateTime(2025, 4, 2), Ledger = "Rent", Narration = "April rent", Amount = 250m };
                var sampleRows = new System.Collections.ObjectModel.ObservableCollection<V751SampleRow> { rowA, rowB };
                var grid = new System.Windows.Controls.DataGrid
                {
                    AutoGenerateColumns = false,
                    CanUserAddRows = false,
                    CanUserDeleteRows = false,
                    HeadersVisibility = System.Windows.Controls.DataGridHeadersVisibility.All,
                    ItemsSource = sampleRows
                };
                var c1 = new System.Windows.Controls.DataGridTextColumn
                {
                    Header = "Ledger",
                    Binding = new System.Windows.Data.Binding(nameof(V751SampleRow.Ledger))
                };
                var c2 = new System.Windows.Controls.DataGridTextColumn
                {
                    Header = "Narration",
                    Binding = new System.Windows.Data.Binding(nameof(V751SampleRow.Narration))
                };
                grid.Columns.Add(c1);
                grid.Columns.Add(c2);
                DataGridColumnFilterBehavior.SetGridLayoutId(grid, "V752::AppResourcesGrid");
                DataGridColumnFilterBehavior.SetIsEnabled(grid, true);

                hostWindow = new System.Windows.Window
                {
                    Width = 700,
                    Height = 400,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Resources = appResources,
                    Content = grid
                };
                hostWindow.Show();
                var frame = new System.Windows.Threading.DispatcherFrame();
                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                grid.UpdateLayout();

                Check(grid.ItemContainerGenerator.ContainerFromItem(rowA) is System.Windows.Controls.DataGridRow row0 &&
                      row0.Template is not null,
                    "DataGridRow must apply App.xaml ControlTemplate without XamlParseException.");
                Check(DataGridColumnFilterBehavior.HideRows(grid, [rowB]),
                    "HideRows must succeed under App.xaml styles.");
                DataGridColumnFilterBehavior.ToggleShowHiddenRows(grid);
                grid.UpdateLayout();
                Check(grid.ItemContainerGenerator.ContainerFromItem(rowB) is System.Windows.Controls.DataGridRow row1 &&
                      DataGridColumnFilterBehavior.GetIsRowHidden(row1) &&
                      row1.Opacity <= 0.55,
                    "App.xaml IsRowHidden trigger must apply cleanly on realized DataGridRow.");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                hostWindow?.Close();
                dispatcher.InvokeShutdown();
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        ApplicationDataPaths.ConfigureRootOverride(null);
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        if (staError is not null)
            throw new InvalidOperationException("WPF v4.0.0.752 App.xaml regression failed: " + staError.Message, staError);
    }
}
