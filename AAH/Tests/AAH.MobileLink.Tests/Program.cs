using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

internal static class Program
{
    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }

    private static string Sha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static string BuildPayloadJson(
        string sellerGstin,
        string buyerGstin,
        string invNo,
        string invDate,
        decimal total,
        string[] shaList)
    {
        return JsonSerializer.Serialize(new
        {
            ocrEngine = "AAH-INVOICEVISION-V2",
            ocrSourceSha256 = shaList[0],
            ocrSourceSha256List = shaList,
            ocrBlockingFlags = Array.Empty<string>(),
            direction = "Purchase",
            documentType = "Tax Invoice",
            invoiceNumber = invNo,
            invoiceDate = invDate,
            invoiceTotal = total.ToString("0.00"),
            taxableTotal = total.ToString("0.00"),
            cgstTotal = "0.00",
            sgstTotal = "0.00",
            igstTotal = "0.00",
            cessTotal = "",
            roundOff = "0.00",
            seller = new { name = "ALPHA FOODS PVT LTD", gstin = sellerGstin, pan = sellerGstin[2..12] },
            buyer = new { name = "BALAJI TRADING CO", gstin = buyerGstin, pan = buyerGstin[2..12] },
            counterparty = new { name = "ALPHA FOODS PVT LTD", gstin = sellerGstin, pan = sellerGstin[2..12] },
            rows = Array.Empty<object>()
        });
    }

    private static async Task<int> Main(string[] args)
    {
        if (args.Length >= 2 && args[0].Equals("--verify-5-photos", StringComparison.OrdinalIgnoreCase))
            return await VerifyRealPhotosEndToEndAsync(args[1]);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah_mobilelink_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNMOB01",
                ClientName = "BALAJI TRADING CO",
                Gstin = "29ABZPB5530G1ZE",
                FinancialYear = "2026-27"
            });

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            var sampleDir = Path.Combine(tempRoot, "samples");
            Directory.CreateDirectory(sampleDir);
            var imgP1 = Path.Combine(sampleDir, "p1.jpg");
            var imgP1Dup = Path.Combine(sampleDir, "p1_dup.jpg");
            var imgP2 = Path.Combine(sampleDir, "p2.jpg");
            File.WriteAllBytes(imgP1, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-PAGE-1-CONTENT"));
            File.WriteAllBytes(imgP1Dup, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-PAGE-1-CONTENT"));
            File.WriteAllBytes(imgP2, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-PAGE-2-DIFFERENT-BYTES"));

            var sellerGstin = "29ABACA5056C1ZY";
            var buyerGstin = "29ABZPB5530G1ZE";
            var sha1 = Sha256Hex(imgP1);
            var sha2 = Sha256Hex(imgP2);

            // 1. Test Exact Photo Duplicate Detection + RemoveDuplicateMobileScan
            var p1Json = BuildPayloadJson(sellerGstin, buyerGstin, "INV-MULTI-1", "2026-11-20", 0m, [sha1]);
            var scan1 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "SCAN-1", [imgP1], p1Json, "Page 1 of 2\nCarry Forward", "Ready", DateTime.UtcNow);
            var scanDup = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "SCAN-DUP", [imgP1Dup], p1Json, "Page 1 of 2", "Ready", DateTime.UtcNow.AddSeconds(5));
            Check(scanDup.DuplicateKind == "ExactPhotoInQueue" && scanDup.IsDuplicate, $"Expected ExactPhotoInQueue, got {scanDup.DuplicateKind}");
            server.RemoveDuplicateMobileScan(client.Id, client.FinancialYear, "SCAN-DUP");
            Check(server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Count == 1, "Expected duplicate scan removed from queue.");

            // 2. Test Multi-Page Detection + Link + Unlink
            var p2Json = BuildPayloadJson(sellerGstin, buyerGstin, "INV-MULTI-1", "2026-11-20", 2170m, [sha2]);
            var scan2 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "SCAN-2", [imgP2], p2Json, "Page 2 of 2\nBrought Forward\nNet Payable 2170.00", "Ready", DateTime.UtcNow.AddSeconds(10));
            Check(scan1.HasMultiPageHint && scan2.HasMultiPageHint, "Expected both pages flagged as MultiPageCandidate.");
            var linkMsg = server.AutoLinkMultiPageCandidates(client.Id, client.FinancialYear, triggerOcr: false);
            var afterLink = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear);
            Check(afterLink.Count == 1 && afterLink[0].ImagePaths.Count == 2 && afterLink[0].IsMultiPage, $"Expected 1 linked scan with 2 pages ({linkMsg}).");

            var unlinkMsg = server.UnlinkMobileInvoiceScan(client.Id, client.FinancialYear, afterLink[0].ScanId, triggerOcr: false);
            var afterUnlink = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear);
            Check(afterUnlink.Count == 2 && afterUnlink.All(x => x.ImagePaths.Count == 1), $"Expected 2 unlinked 1-page scans ({unlinkMsg}).");

            // 3. Relink, simulate multi-page OCR payload, verify tampered Page 2 fails, then confirm cleanly
            server.LinkMobileInvoiceScans(client.Id, client.FinancialYear, [afterUnlink[0].ScanId, afterUnlink[1].ScanId], triggerOcr: false);
            var linked = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single();
            var h1 = Sha256Hex(linked.ImagePaths[0]);
            var h2 = Sha256Hex(linked.ImagePaths[1]);
            linked.PayloadJson = BuildPayloadJson(sellerGstin, buyerGstin, "INV-MULTI-1", "2026-11-20", 2170m, [h1, h2]);
            linked.DocumentOcrState = "Ready";
            linked.InvoiceNumber = "INV-MULTI-1";
            linked.InvoiceTotal = "2170.00";
            server.RecomputeQueueLinkAndDuplicateFlags(client.Id, client.FinancialYear);

            // Tamper test: backup byte of page 2, mutate page 2, verify CompleteMobileInvoiceReview rejects
            var origPage2Bytes = File.ReadAllBytes(linked.ImagePaths[1]);
            File.WriteAllBytes(linked.ImagePaths[1], Encoding.UTF8.GetBytes("TAMPERED"));
            bool tamperBlocked = false;
            var mapped = new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-MULTI-1",
                InvoiceDate = new DateTime(2026, 11, 20),
                CounterpartyName = "ALPHA FOODS PVT LTD",
                CounterpartyGstin = sellerGstin,
                InvoiceTotal = 2170m,
                TaxableTotal = 2170m,
                SourceImageSha256 = h1,
                SourceImageSha256List = [h1, h2]
            };
            try { server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, linked.ScanId, true, mapped); }
            catch (InvalidOperationException) { tamperBlocked = true; }
            Check(tamperBlocked, "Expected tampered Page 2 in multi-page scan to block confirmation.");
            File.WriteAllBytes(linked.ImagePaths[1], origPage2Bytes);

            // Clean confirm succeeds and writes to SQLite PurchaseRecords
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, linked.ScanId, true, mapped);
            Check(server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Count == 0, "Expected confirmed scan removed from queue.");

            // 4. Semantic Duplicate vs AlreadyImported SQLite DB
            var imgP3 = Path.Combine(sampleDir, "p3.jpg");
            File.WriteAllBytes(imgP3, Encoding.UTF8.GetBytes("DIFFERENT-PHOTO-SAME-INVOICE-INV-MULTI-1"));
            var sha3 = Sha256Hex(imgP3);
            var p3Json = BuildPayloadJson(sellerGstin, buyerGstin, "INV-MULTI-1", "2026-11-20", 2170m, [sha3]);
            var scanReupload = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "SCAN-REUP", [imgP3], p3Json, "Net Payable 2170.00", "Ready");
            Check(scanReupload.DuplicateKind == "AlreadyImported" && scanReupload.IsDuplicate, $"Expected AlreadyImported, got {scanReupload.DuplicateKind}: {scanReupload.DuplicateDetail}");

            var mappedDup = new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-MULTI-1",
                InvoiceDate = new DateTime(2026, 11, 20),
                CounterpartyName = "ALPHA FOODS PVT LTD",
                CounterpartyGstin = sellerGstin,
                InvoiceTotal = 2170m,
                TaxableTotal = 2170m,
                SourceImageSha256 = sha3,
                DuplicateOverrideAcknowledged = false
            };
            bool dupBlocked = false;
            try { server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanReupload.ScanId, true, mappedDup); }
            catch (InvalidOperationException) { dupBlocked = true; }
            Check(dupBlocked, "Expected AlreadyImported duplicate to be blocked unless DuplicateOverrideAcknowledged = true.");

            mappedDup.DuplicateOverrideAcknowledged = true;
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanReupload.ScanId, true, mappedDup);

            // 4b. Live hub bidirectional sync & Purchase ClearModule/Delete clears stale duplicates
            var liveHub = new AccountingLiveChangeHub();
            var publishedAreas = new System.Collections.Generic.List<(AccountingLiveArea Area, string Reason)>();
            liveHub.Changed += (_, ev) => publishedAreas.Add((ev.Area, ev.Reason));
            server.AttachLiveChangeHub(liveHub);

            var purRepoSync = new SqlitePurchaseRecordRepository();
            purRepoSync.Initialize();
            purRepoSync.ClearModule(client.Id, client.FinancialYear);
            liveHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Purchase, "Purchase module cleared");

            var scanSamePhotoAfterDelete = server.RegisterQueuedMobileScanForTest(
                client.Id, client.FinancialYear, "SCAN-AFTER-DEL-PHOTO", [imgP1Dup],
                BuildPayloadJson(sellerGstin, buyerGstin, "INV-MULTI-1", "2026-11-20", 2170m, [sha1]),
                "Net Payable 2170.00", "Ready");
            Check(scanSamePhotoAfterDelete.DuplicateKind == "None" && !scanSamePhotoAfterDelete.IsDuplicate,
                $"Expected deleted Purchase bill photo NOT to flag duplicate, got {scanSamePhotoAfterDelete.DuplicateKind}: {scanSamePhotoAfterDelete.DuplicateDetail}");

            var mappedAfterDelete = new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-MULTI-1",
                InvoiceDate = new DateTime(2026, 11, 20),
                CounterpartyName = "ALPHA FOODS PVT LTD",
                CounterpartyGstin = sellerGstin,
                InvoiceTotal = 2170m,
                TaxableTotal = 2170m,
                SourceImageSha256 = sha1,
                DuplicateOverrideAcknowledged = false
            };
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanSamePhotoAfterDelete.ScanId, true, mappedAfterDelete);
            Check(publishedAreas.Any(x => x.Area == AccountingLiveArea.Purchase && x.Reason.Contains("Mobile Link confirmed", StringComparison.OrdinalIgnoreCase)),
                "Expected confirming a Mobile Link Purchase invoice to publish AccountingLiveArea.Purchase.");
            var scanDupAfterReconfirm = server.RegisterQueuedMobileScanForTest(
                client.Id, client.FinancialYear, "SCAN-RECONF-DUP", [imgP1Dup],
                BuildPayloadJson(sellerGstin, buyerGstin, "INV-MULTI-1", "2026-11-20", 2170m, [sha1]),
                "Net Payable 2170.00", "Ready");
            Check(scanDupAfterReconfirm.DuplicateKind == "ExactPhotoConfirmed" && scanDupAfterReconfirm.IsDuplicate,
                $"Expected re-confirmed Purchase bill photo to flag ExactPhotoConfirmed, got {scanDupAfterReconfirm.DuplicateKind}");
            server.RemoveDuplicateMobileScan(client.Id, client.FinancialYear, scanDupAfterReconfirm.ScanId);

            // 5. Batch Mixed Scans + Cont. Page 2 Auto-Link Isolation (only matching invoice auto-links, unrelated scan stays separate)
            var imgV1 = Path.Combine(sampleDir, "v1.jpg");
            var imgV2 = Path.Combine(sampleDir, "v2.jpg");
            var imgOther = Path.Combine(sampleDir, "other.jpg");
            File.WriteAllBytes(imgV1, Encoding.UTF8.GetBytes("VENKATESHWARA-PAGE-1"));
            File.WriteAllBytes(imgV2, Encoding.UTF8.GetBytes("VENKATESHWARA-PAGE-2"));
            File.WriteAllBytes(imgOther, Encoding.UTF8.GetBytes("SRI-RAMA-SEPARATE-BILL"));
            var vSeller = "29AGFPL5940F1ZA";
            var rSeller = "29DEZPR3879Q2ZN";
            var sv1 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "BATCH-P01", [imgV1],
                BuildPayloadJson(vSeller, buyerGstin, "INV 12222", "2026-11-13", 0m, [Sha256Hex(imgV1)]), "Cont. Page 2", "Ready", DateTime.UtcNow);
            // Simulate Page 2 where only client's Buyer GSTIN appeared at top of page 2
            var sv2 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "BATCH-P02", [imgV2],
                BuildPayloadJson(buyerGstin, buyerGstin, "INV 12222", "2026-11-13", 9315m, [Sha256Hex(imgV2)]), "NET AMT 9315.00", "Ready", DateTime.UtcNow.AddMilliseconds(10));
            var sOther = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "BATCH-P03", [imgOther],
                BuildPayloadJson(rSeller, buyerGstin, "A001532", "2026-10-29", 3210m, [Sha256Hex(imgOther)]), "GRAND TOTAL 3210.00", "Ready", DateTime.UtcNow.AddMilliseconds(20));

            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var batchAfter = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear);
            Check(batchAfter.Count == 2, $"Expected 2 scans after auto-linking INV 12222 (got {batchAfter.Count})");
            Check(batchAfter.Any(x => x.InvoiceNumber == "INV 12222" && x.ImagePaths.Count == 2), "Expected INV 12222 to have 2 linked pages.");
            Check(batchAfter.Any(x => x.InvoiceNumber == "A001532" && x.ImagePaths.Count == 1), "Expected A001532 to stay unlinked (1 page).");

            // 6. Multi-Photo Ingest Split + Immediate Exact Duplicate Detection (no file-lock crash)
            var b1 = Encoding.UTF8.GetBytes("BATCH-UPLOAD-BILL-1");
            var b2 = Encoding.UTF8.GetBytes("BATCH-UPLOAD-BILL-2");
            await using var ms1 = new MemoryStream(b1);
            await using var ms2 = new MemoryStream(b2);
            await using var ms3 = new MemoryStream(b1);
            var formFiles = new IFormFile[]
            {
                new FormFile(ms1, 0, b1.Length, "page1", "bill1.jpg"),
                new FormFile(ms2, 0, b2.Length, "page2", "bill2.jpg"),
                new FormFile(ms3, 0, b1.Length, "page3", "bill1_dup.jpg")
            };
            var (added, anyDup) = await server.IngestMobileInvoiceUploadFilesAsync(
                client,
                "welcome",
                "test-device",
                "SCAN-BATCH-UPLOAD",
                $"{{\"clientId\":{client.Id},\"financialYear\":\"{client.FinancialYear}\",\"direction\":\"Auto\"}}",
                string.Empty,
                "{}",
                "{}",
                formFiles,
                triggerOcr: false,
                CancellationToken.None);
            Check(added.Count == 3 && anyDup, $"Expected 3 split rows and anyDup=true, got count={added.Count} anyDup={anyDup}");
            Check(added.Select(x => x.ScanId).SequenceEqual(new[] { "SCAN-BATCH-UPLOAD-P01", "SCAN-BATCH-UPLOAD-P02", "SCAN-BATCH-UPLOAD-P03" }),
                "Unexpected split scan IDs: " + string.Join(",", added.Select(x => x.ScanId)));
            Check(added[0].DocumentOcrState == "Processing" && !added[0].IsDuplicate && added[0].PageSha256List.Count == 1 && !string.IsNullOrWhiteSpace(added[0].PageSha256List[0]) && File.Exists(added[0].ImagePaths[0]),
                "Expected -P01 cleanly written, hashed, and queued for OCR.");
            Check(added[1].DocumentOcrState == "Processing" && !added[1].IsDuplicate && added[1].PageSha256List.Count == 1 && !string.IsNullOrWhiteSpace(added[1].PageSha256List[0]) && File.Exists(added[1].ImagePaths[0]),
                "Expected -P02 cleanly written, hashed, and queued for OCR.");
            Check(added[2].IsDuplicate && added[2].DuplicateKind == "ExactPhotoInQueue" && added[2].DocumentOcrState == "NeedsAction",
                $"Expected -P03 flagged ExactPhotoInQueue with NeedsAction, got kind={added[2].DuplicateKind} state={added[2].DocumentOcrState}");

            // 7. Smart Page Ordering When Page 2 Is Uploaded Before Page 1 ("Cont. Page 2")
            var revP2Img = Path.Combine(sampleDir, "rev_p2.jpg");
            var revP1Img = Path.Combine(sampleDir, "rev_p1.jpg");
            File.WriteAllBytes(revP2Img, Encoding.UTF8.GetBytes("REV-ORDER-PAGE-2"));
            File.WriteAllBytes(revP1Img, Encoding.UTF8.GetBytes("REV-ORDER-PAGE-1"));
            var shaRev2 = Sha256Hex(revP2Img);
            var shaRev1 = Sha256Hex(revP1Img);
            var revP2Scan = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "REV-P01", [revP2Img],
                BuildPayloadJson(vSeller, buyerGstin, "INV 99999", "2026-11-22", 5000m, [shaRev2]), "Brought Forward\nNet Payable 5000.00", "Ready", DateTime.UtcNow.AddSeconds(30));
            var revP1Scan = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "REV-P02", [revP1Img],
                BuildPayloadJson(vSeller, buyerGstin, "INV 99999", "2026-11-22", 0m, [shaRev1]), "Cont. Page 2\nCarry Forward", "Ready", DateTime.UtcNow.AddSeconds(35));
            server.LinkMobileInvoiceScans(client.Id, client.FinancialYear, [revP2Scan.ScanId, revP1Scan.ScanId], triggerOcr: false);
            var revLinked = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "INV 99999");
            Check(revLinked.LinkedScanIds.SequenceEqual(new[] { "REV-P02", "REV-P01" }),
                "Expected Cont. Page 2 (REV-P02) ordered before Page 2 (REV-P01), got: " + string.Join(",", revLinked.LinkedScanIds));
            Check(Sha256Hex(revLinked.ImagePaths[0]) == shaRev1 && Sha256Hex(revLinked.ImagePaths[1]) == shaRev2,
                "Expected ImagePaths[0] == Page 1 and ImagePaths[1] == Page 2.");

            // 8. Accounting Invoice vs Item Invoice Mode Import Proof (Purchase + Sales)
            var imgAcc = Path.Combine(sampleDir, "acc_mode.jpg");
            var imgAccSales = Path.Combine(sampleDir, "acc_sales_mode.jpg");
            var imgItem = Path.Combine(sampleDir, "item_mode.jpg");
            File.WriteAllBytes(imgAcc, Encoding.UTF8.GetBytes("ACCOUNTING-MODE-PURCHASE-BILL"));
            File.WriteAllBytes(imgAccSales, Encoding.UTF8.GetBytes("ACCOUNTING-MODE-SALES-BILL"));
            File.WriteAllBytes(imgItem, Encoding.UTF8.GetBytes("ITEM-MODE-PURCHASE-BILL"));

            var accLines = new[]
            {
                new MobileInvoiceMappedLine { Description = "BISCUITS PACK A", HsnSac = "19053100", Quantity = 10m, Unit = "PCS", Rate = 10m, Taxable = 100m, GstRate = 5m, Cgst = 2.5m, Sgst = 2.5m, LineTotal = 105m },
                new MobileInvoiceMappedLine { Description = "BISCUITS PACK B", HsnSac = "19053100", Quantity = 5m, Unit = "PCS", Rate = 20m, Taxable = 100m, GstRate = 5m, Cgst = 2.5m, Sgst = 2.5m, LineTotal = 105m },
                new MobileInvoiceMappedLine { Description = "SHAMPOO BOTTLE", HsnSac = "33051090", Quantity = 2m, Unit = "BTL", Rate = 100m, Taxable = 200m, GstRate = 18m, Cgst = 18m, Sgst = 18m, LineTotal = 236m }
            };

            var accPurchaseScan = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "ACC-PUR-1", [imgAcc],
                BuildPayloadJson(sellerGstin, buyerGstin, "INV-ACC-01", "2026-11-24", 446m, [Sha256Hex(imgAcc)]), "Accounting Purchase", "Ready", DateTime.UtcNow.AddSeconds(40));
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, accPurchaseScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-ACC-01",
                InvoiceDate = new DateTime(2026, 11, 24),
                CounterpartyName = "ALPHA FOODS PVT LTD",
                CounterpartyGstin = sellerGstin,
                TaxableTotal = 400m,
                CgstTotal = 23m,
                SgstTotal = 23m,
                InvoiceTotal = 446m,
                SourceImageSha256 = Sha256Hex(imgAcc),
                Lines = accLines.ToList()
            });

            var purRepo = new SqlitePurchaseRecordRepository();
            purRepo.Initialize();
            var accPurRows = purRepo.GetRecords(client.Id, client.FinancialYear).Where(x => x.DocumentNumber == "INV-ACC-01").OrderBy(x => x.Rate).ToArray();
            Check(accPurRows.Length == 2, $"Accounting Invoice Purchase must collapse 3 items into 2 GST-slab rows, got {accPurRows.Length}.");
            Check(accPurRows.All(r => !r.HasInventory && string.IsNullOrEmpty(r.ItemName) && string.IsNullOrEmpty(r.HsnCode) && string.IsNullOrEmpty(r.Unit) && r.ActualQuantity == 0m && r.BilledQuantity == 0m && r.ItemRate == 0m && r.ItemAmount == 0m),
                "Accounting Invoice Purchase rows must have ZERO inventory fields.");
            Check(accPurRows[0].Rate == 5m && accPurRows[0].TaxableValue == 200m && accPurRows[0].Cgst == 5m && accPurRows[0].Sgst == 5m,
                $"Unexpected 5% slab sums: {accPurRows[0].TaxableValue} / {accPurRows[0].Cgst}");
            Check(accPurRows[1].Rate == 18m && accPurRows[1].TaxableValue == 200m && accPurRows[1].Cgst == 18m && accPurRows[1].Sgst == 18m,
                $"Unexpected 18% slab sums: {accPurRows[1].TaxableValue} / {accPurRows[1].Cgst}");

            var accSalesScan = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "ACC-SLS-1", [imgAccSales],
                BuildPayloadJson(buyerGstin, sellerGstin, "SLS-ACC-01", "2026-11-24", 446m, [Sha256Hex(imgAccSales)]), "Accounting Sales", "Ready", DateTime.UtcNow.AddSeconds(41));
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, accSalesScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Sales",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "SLS-ACC-01",
                InvoiceDate = new DateTime(2026, 11, 24),
                CounterpartyName = "ALPHA FOODS PVT LTD",
                CounterpartyGstin = sellerGstin,
                TaxableTotal = 400m,
                CgstTotal = 23m,
                SgstTotal = 23m,
                InvoiceTotal = 446m,
                SourceImageSha256 = Sha256Hex(imgAccSales),
                Lines = accLines.ToList()
            });
            var slsRepo = new SqliteSalesRecordRepository();
            slsRepo.Initialize();
            var accSlsRows = slsRepo.GetRecords(client.Id, client.FinancialYear).Where(x => x.DocumentNumber == "SLS-ACC-01").OrderBy(x => x.Rate).ToArray();
            Check(accSlsRows.Length == 2 && accSlsRows.All(r => !r.HasInventory && string.IsNullOrEmpty(r.ItemName) && r.ActualQuantity == 0m && r.ImportMode == "Accounting Invoice"),
                "Accounting Invoice Sales must also emit slab-only non-inventory rows.");

            var itemPurScan = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "ITEM-PUR-1", [imgItem],
                BuildPayloadJson(sellerGstin, buyerGstin, "INV-ITEM-01", "2026-11-24", 446m, [Sha256Hex(imgItem)]), "Item Purchase", "Ready", DateTime.UtcNow.AddSeconds(42));
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, itemPurScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Item Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-ITEM-01",
                InvoiceDate = new DateTime(2026, 11, 24),
                CounterpartyName = "ALPHA FOODS PVT LTD",
                CounterpartyGstin = sellerGstin,
                TaxableTotal = 400m,
                CgstTotal = 23m,
                SgstTotal = 23m,
                InvoiceTotal = 446m,
                SourceImageSha256 = Sha256Hex(imgItem),
                Lines = accLines.ToList()
            });
            var itemPurRows = purRepo.GetRecords(client.Id, client.FinancialYear).Where(x => x.DocumentNumber == "INV-ITEM-01").ToArray();
            Check(itemPurRows.Length == 3 && itemPurRows.All(r => r.ItemName.Length > 0 && r.ActualQuantity > 0m && r.Unit.Length > 0),
                $"Item Invoice mode must preserve all 3 inventory rows with ItemName/Qty/Unit (got {itemPurRows.Length}).");

            // 9. Offline Self-Learning Supplier Memory Auto-Training Verification
            var memInfo = MobileSupplierMemoryStore.GetSupplierSummary(sellerGstin);
            Check(memInfo.Found && memInfo.ConfirmedCount >= 1 && memInfo.HsnRateCount >= 2,
                $"Expected supplier_memory.db auto-learned after confirm: Found={memInfo.Found}, Count={memInfo.ConfirmedCount}, HSN={memInfo.HsnRateCount}");

            // 10. AutoImportInbox Local Photo Ingestion & Archival Verification
            var inboxDir = SecureLanServerService.MobileAutoImportInboxFolder(client.Id, client.FinancialYear);
            Directory.CreateDirectory(inboxDir);
            var inboxImg = Path.Combine(inboxDir, "inbox_sample.jpg");
            File.WriteAllBytes(inboxImg, Encoding.UTF8.GetBytes("AUTO-IMPORT-INBOX-SAMPLE-JPG"));
            var swept = server.SweepLocalAutoImportInbox(client.Id, client.FinancialYear, triggerOcr: false);
            Check(swept == 1 && !File.Exists(inboxImg), $"Expected 1 file swept and archived from AutoImportInbox (swept={swept}).");
            var inboxQueue = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Where(x => x.ScanId.StartsWith("LOCAL-", StringComparison.Ordinal)).ToArray();
            Check(inboxQueue.Length == 1 && inboxQueue[0].RecognitionMode == "Accounting Invoice",
                $"Expected queued item in Accounting Invoice mode, got {inboxQueue.Length}.");
            var reswept = server.SweepLocalAutoImportInbox(client.Id, client.FinancialYear, triggerOcr: false);
            Check(reswept == 0, "Second AutoImportInbox sweep must be an idempotent no-op.");

            // 11. Strict Intra-State CGST == SGST Server Gate
            var imgCgSg = Path.Combine(sampleDir, "cg_sg_gate.jpg");
            File.WriteAllBytes(imgCgSg, Encoding.UTF8.GetBytes("CGST-SGST-EQUALITY-GATE-TEST"));
            var shaCgSg = Sha256Hex(imgCgSg);
            var scanCgSg = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "CG-SG-1", [imgCgSg],
                BuildPayloadJson(sellerGstin, buyerGstin, "INV-CGSG-01", "2026-11-26", 2750.00m, [shaCgSg]), "CGST 65.48 SGST 65.47", "Ready", DateTime.UtcNow.AddSeconds(50));
            var unequalMapped = new MobileInvoiceMappedResult
            {
                Direction = "Purchase", RecognitionMode = "Accounting Invoice", DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-CGSG-01", InvoiceDate = new DateTime(2026, 11, 26),
                CounterpartyName = "ALPHA FOODS PVT LTD", CounterpartyGstin = sellerGstin,
                TaxableTotal = 2619.05m, CgstTotal = 65.48m, SgstTotal = 65.47m, RoundOff = 0.00m, InvoiceTotal = 2750.00m,
                SourceImageSha256 = shaCgSg,
                Lines = [new MobileInvoiceMappedLine { Description = "ITEM", HsnSac = "090422", Taxable = 2619.05m, GstRate = 5m, Cgst = 65.48m, Sgst = 65.47m, LineTotal = 2750.00m }]
            };
            bool cgsgBlocked = false;
            try { server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanCgSg.ScanId, true, unequalMapped); }
            catch (InvalidOperationException) { cgsgBlocked = true; }
            Check(cgsgBlocked, "Expected unequal CGST (65.48) != SGST (65.47) to be blocked by server gate.");

            unequalMapped.CgstTotal = 65.48m;
            unequalMapped.SgstTotal = 65.48m;
            unequalMapped.RoundOff = -0.01m;
            unequalMapped.Lines[0].Cgst = 65.48m;
            unequalMapped.Lines[0].Sgst = 65.48m;
            unequalMapped.Lines[0].LineTotal = 2750.01m;
            server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanCgSg.ScanId, true, unequalMapped);
            var savedCgSg = purRepo.GetRecords(client.Id, client.FinancialYear).Single(x => x.DocumentNumber == "INV-CGSG-01");
            Check(savedCgSg.Cgst == 65.48m && savedCgSg.Sgst == 65.48m, "Expected equalized CGST=65.48 and SGST=65.48 persisted.");

            // 12. Mobile Link Purchase default GST Treatment = Shown in 2B, visible selector, ClientGstin populated & self-healing
            Check(savedCgSg.GstApplicability == PurchaseTreatmentPolicy.ShownInTwoB,
                $"Mobile Link Purchase row must default to 'Shown in 2B', got '{savedCgSg.GstApplicability}'.");
            Check(savedCgSg.CgstLedger == "Input CGST @ 2.5%" && savedCgSg.SgstLedger == "Input SGST @ 2.5%",
                $"Mobile Link Purchase row must use claimable tax ledgers without '- Not shown in 2B', got CGST='{savedCgSg.CgstLedger}', SGST='{savedCgSg.SgstLedger}'.");
            Check(savedCgSg.ClientGstin == client.Gstin && savedCgSg.CompanyName == client.ClientName,
                $"Mobile Link Purchase row must carry ClientGstin and CompanyName, got GSTIN='{savedCgSg.ClientGstin}', Company='{savedCgSg.CompanyName}'.");
            Check(!savedCgSg.HideAccountingGstTreatmentSelector,
                "Mobile Link Purchase row must NOT hide the GST Treatment selector.");
            Check(savedCgSg.AccountingGstTreatmentOptions.Contains(PurchaseTreatmentPolicy.ShownInTwoB) &&
                  savedCgSg.AccountingGstTreatmentOptions.Contains(PurchaseTreatmentPolicy.NotShownInTwoB) &&
                  savedCgSg.AccountingGstTreatmentOptions.Contains(PurchaseTreatmentPolicy.GstIncludedInCost),
                "Mobile Link Purchase row selector must offer Shown in 2B, Not shown in 2B, and GST included in cost.");

            // User override persists via UpdateRecords and is NOT overwritten on reload
            savedCgSg.GstApplicability = PurchaseTreatmentPolicy.NotShownInTwoB;
            PurchaseTreatmentPolicy.ApplyAccountingShape(savedCgSg);
            var updatedRows = purRepo.UpdateRecords(client.Id, [savedCgSg]);
            Check(updatedRows == 1, $"Expected UpdateRecords to update Mobile Link row, updated={updatedRows}.");
            var reloadedEdited = purRepo.GetRecords(client.Id, client.FinancialYear).Single(x => x.DocumentNumber == "INV-CGSG-01");
            Check(reloadedEdited.IsUserEdited && reloadedEdited.GstApplicability == PurchaseTreatmentPolicy.NotShownInTwoB &&
                  reloadedEdited.CgstLedger == "Input CGST @ 2.5% - Not shown in 2B",
                $"User-edited Mobile Link treatment must persist on reload, got IsUserEdited={reloadedEdited.IsUserEdited}, Treatment='{reloadedEdited.GstApplicability}', CgstLedger='{reloadedEdited.CgstLedger}'.");

            // Legacy unedited Mobile Link row with 'Not shown in 2B' and blank ClientGstin self-heals on read while keeping IsUserEdited=false
            using (var healConn = new SqliteConnection($"Data Source={ApplicationDataPaths.DatabasePath}"))
            {
                healConn.Open();
                using var cmd = healConn.CreateCommand();
                cmd.CommandText =
                    """
                    UPDATE PurchaseRecords
                    SET ClientGstin='', CompanyName='', GstApplicability='Not shown in 2B',
                        CgstLedger='Input CGST @ 2.5% - Not shown in 2B', SgstLedger='Input SGST @ 2.5% - Not shown in 2B',
                        IsUserEdited=0, RecordJson=''
                    WHERE Id=$Id;
                    """;
                cmd.Parameters.AddWithValue("$Id", savedCgSg.PersistentId);
                cmd.ExecuteNonQuery();
            }
            var selfHealed = purRepo.GetRecords(client.Id, client.FinancialYear).Single(x => x.DocumentNumber == "INV-CGSG-01");
            Check(!selfHealed.IsUserEdited &&
                  selfHealed.GstApplicability == PurchaseTreatmentPolicy.ShownInTwoB &&
                  selfHealed.CgstLedger == "Input CGST @ 2.5%" &&
                  selfHealed.ClientGstin == client.Gstin,
                $"Expected unedited legacy Mobile Link row to self-heal to Shown in 2B + ClientGstin, got Treatment='{selfHealed.GstApplicability}', Cgst='{selfHealed.CgstLedger}', ClientGstin='{selfHealed.ClientGstin}'.");

            // Non-Mobile-Link Manual Purchase Register rows keep Fix116 R1 blank/hidden GST Treatment
            var manualBooksRow = new PurchaseImportRecord
            {
                ImportMode = "Manual Import",
                SourceSection = "Manual Purchase Register • B2B",
                ReconciliationStatus = "Manual Purchase Register - Books",
                Rate = 18m,
                TaxableValue = 1000m,
                Cgst = 90m,
                Sgst = 90m,
                GstApplicability = PurchaseTreatmentPolicy.ShownInTwoB
            };
            PurchaseTreatmentPolicy.ApplyAccountingShape(manualBooksRow);
            Check(PurchaseTreatmentPolicy.IsManualBooksImport(manualBooksRow) &&
                  manualBooksRow.HideAccountingGstTreatmentSelector &&
                  manualBooksRow.GstApplicability == string.Empty &&
                  manualBooksRow.CgstLedger == "Input CGST @ 9%",
                "Non-Mobile-Link Manual Purchase Register must preserve Fix116 R1 blank hidden GST Treatment.");

            MobileSupplierMemoryStore.RecordConfirmedInvoice(
                new MobileInvoiceQueueItem { ScanId = "SELF-SCAN-01", PayloadJson = "{}" },
                new MobileInvoiceMappedResult
                {
                    CounterpartyName = "SELF POISONED NAME",
                    CounterpartyGstin = buyerGstin,
                    InvoiceNumber = "SELF-01",
                    InvoiceTotal = 500m
                },
                clientGstin: buyerGstin);
            var selfPoisoned = MobileSupplierMemoryStore.GetSupplierSummary(buyerGstin);
            Check(!selfPoisoned.Found, "MobileSupplierMemoryStore must refuse recording client's own GSTIN as a supplier profile.");

            // 11. Unlimited N-Page Auto-Merge: 5-page INV group (including OCR-fallback invoice no), Fuzzy Nandi (E72032/ET2032), 3-page ADJ continuation, and true duplicate guard
            var baseTs = DateTime.UtcNow.AddHours(1);
            var uImgs = Enumerable.Range(1, 5).Select(i =>
            {
                var p = Path.Combine(sampleDir, $"u5_p{i}.jpg");
                File.WriteAllBytes(p, Encoding.UTF8.GetBytes($"UNLIMITED-5PAGE-CONTENT-{i}"));
                return p;
            }).ToArray();
            for (var pIdx = 0; pIdx < 5; pIdx++)
            {
                var pJson = BuildPayloadJson(vSeller, buyerGstin, pIdx == 2 ? "" : "UNLIM/26-27/005", "2026-11-25", pIdx == 4 ? 15000m : 0m, [Sha256Hex(uImgs[pIdx])]);
                var rawOcr = pIdx == 2
                    ? $"Page {pIdx + 1} of 5\nInvoice No.: UNLIM/26-27/005\nCont."
                    : $"Page {pIdx + 1} of 5\n" + (pIdx == 4 ? "Net Payable 15000.00" : "Carry Forward");
                server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, $"U5-P{pIdx + 1}", [uImgs[pIdx]], pJson, rawOcr, "Ready", baseTs.AddSeconds(pIdx * 5));
            }
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var merged5 = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "UNLIM/26-27/005");
            Check(merged5.ImagePaths.Count == 5 && merged5.LinkedScanIds.Count == 5,
                $"Expected unlimited 5-page auto-merge, got pages={merged5.ImagePaths.Count} linked={merged5.LinkedScanIds.Count}");

            // Fuzzy 1-char Nandi Enterprises match (E72032 vs ET2032)
            var nf1 = Path.Combine(sampleDir, "nandi1.jpg");
            var nf2 = Path.Combine(sampleDir, "nandi2.jpg");
            File.WriteAllBytes(nf1, Encoding.UTF8.GetBytes("NANDI-E72032-PAGE-1"));
            File.WriteAllBytes(nf2, Encoding.UTF8.GetBytes("NANDI-ET2032-PAGE-2"));
            var nandiGstin = "29AAQFM2308H1Z3";
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "NANDI-P1", [nf1],
                BuildPayloadJson(nandiGstin, buyerGstin, "E72032", "2026-11-25", 0m, [Sha256Hex(nf1)]), "Page 1 of 2", "Ready", baseTs.AddMinutes(5));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "NANDI-P2", [nf2],
                BuildPayloadJson(nandiGstin, buyerGstin, "ET2032", "2026-11-25", 8420m, [Sha256Hex(nf2)]), "Page 2 of 2\nNet Payable 8420.00", "Ready", baseTs.AddMinutes(5).AddSeconds(8));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var nandiLinked = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.ScanId is "NANDI-P1" or "NANDI-P2");
            Check(nandiLinked.ImagePaths.Count == 2, $"Expected fuzzy Nandi E72032/ET2032 auto-merge, got {nandiLinked.ImagePaths.Count} pages.");

            // 3-page ADJ continuation without repeated invoice numbers on pages 2 & 3
            var adjImgs = Enumerable.Range(1, 3).Select(i =>
            {
                var p = Path.Combine(sampleDir, $"adj3_p{i}.jpg");
                File.WriteAllBytes(p, Encoding.UTF8.GetBytes($"ADJ-3PAGE-CONT-{i}"));
                return p;
            }).ToArray();
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "ADJ3-P1", [adjImgs[0]],
                BuildPayloadJson(rSeller, buyerGstin, "ADJ-MAIN-99", "2026-11-26", 0m, [Sha256Hex(adjImgs[0])]), "Page 1 of 3\nCarry Forward", "Ready", baseTs.AddMinutes(10));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "ADJ3-P2", [adjImgs[1]],
                BuildPayloadJson(rSeller, buyerGstin, "", "2026-11-26", 0m, [Sha256Hex(adjImgs[1])]), "Page 2 of 3", "Ready", baseTs.AddMinutes(10).AddSeconds(5));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "ADJ3-P3", [adjImgs[2]],
                BuildPayloadJson(rSeller, buyerGstin, "", "2026-11-26", 6400m, [Sha256Hex(adjImgs[2])]), "Page 3 of 3\nNet Payable 6400.00", "Ready", baseTs.AddMinutes(10).AddSeconds(10));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var adjLinked = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "ADJ-MAIN-99");
            Check(adjLinked.ImagePaths.Count == 3, $"Expected 3-page ADJ continuation auto-merge, got {adjLinked.ImagePaths.Count} pages.");

            // True single-page duplicate (different photo bytes, same inv#, same positive total, empty/identical rows, no multipage marker) still flagged InvoiceInQueue
            var dupA = Path.Combine(sampleDir, "sdup_a.jpg");
            var dupB = Path.Combine(sampleDir, "sdup_b.jpg");
            File.WriteAllBytes(dupA, Encoding.UTF8.GetBytes("SINGLE-PAGE-REPHOTO-A"));
            File.WriteAllBytes(dupB, Encoding.UTF8.GetBytes("SINGLE-PAGE-REPHOTO-B"));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "SDUP-1", [dupA],
                BuildPayloadJson(rSeller, buyerGstin, "SINGLE-DUP-777", "2026-11-26", 1250m, [Sha256Hex(dupA)]), "Grand Total 1250.00", "Ready", baseTs.AddMinutes(20));
            var sdup2 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "SDUP-2", [dupB],
                BuildPayloadJson(rSeller, buyerGstin, "SINGLE-DUP-777", "2026-11-26", 1250m, [Sha256Hex(dupB)]), "Grand Total 1250.00", "Ready", baseTs.AddMinutes(21));
            Check(sdup2.DuplicateKind == "InvoiceInQueue" && sdup2.IsDuplicate && !sdup2.HasMultiPageHint,
                $"Expected true single-page duplicate to stay InvoiceInQueue, got dup={sdup2.DuplicateKind}, hint={sdup2.HasMultiPageHint}");

            // Nandi 3-page duplicate Page-1 exclusion: 2 scans of Page 1 of 2 + 1 scan of Page 2 of 2 -> merges as 2 pages only, duplicate flagged InvoiceInQueue
            var n3p1a = Path.Combine(sampleDir, "nandi3_p1a.jpg");
            var n3p1b = Path.Combine(sampleDir, "nandi3_p1b.jpg");
            var n3p2 = Path.Combine(sampleDir, "nandi3_p2.jpg");
            File.WriteAllBytes(n3p1a, Encoding.UTF8.GetBytes("NANDI-E72032-P1-A"));
            File.WriteAllBytes(n3p1b, Encoding.UTF8.GetBytes("NANDI-E72032-P1-B-RESHOT"));
            File.WriteAllBytes(n3p2, Encoding.UTF8.GetBytes("NANDI-E72032-P2"));
            var nandi3Gstin = "29AAQFM2308H1Z3";
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "NANDI3-P1A", [n3p1a],
                BuildPayloadJson(nandi3Gstin, buyerGstin, "E72032-DUP", "2026-11-26", 26096.90m, [Sha256Hex(n3p1a)]),
                "Page 1 of 2\nSub Total 26096.90", "Ready", baseTs.AddMinutes(25));
            var n3dup = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "NANDI3-P1B", [n3p1b],
                BuildPayloadJson(nandi3Gstin, buyerGstin, "E72032-DUP", "2026-11-26", 26097.00m, [Sha256Hex(n3p1b)]),
                "Page 1 of 2", "Ready", baseTs.AddMinutes(25).AddSeconds(4));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "NANDI3-P2", [n3p2],
                BuildPayloadJson(nandi3Gstin, buyerGstin, "E72032-DUP", "2026-11-26", 55342.83m, [Sha256Hex(n3p2)]),
                "Page 2 of 2\nNet Payable 55342.83", "Ready", baseTs.AddMinutes(25).AddSeconds(9));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var nandi3Queue = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear);
            var nandi3Merged = nandi3Queue.Single(x => x.InvoiceNumber == "E72032-DUP" && x.ImagePaths.Count == 2);
            var nandi3DupScan = nandi3Queue.Single(x => x.ScanId == n3dup.ScanId);
            Check(nandi3Merged.ImagePaths.Count == 2 && nandi3DupScan.DuplicateKind == "InvoiceInQueue" && !nandi3DupScan.HasMultiPageHint,
                $"Expected Nandi 3-page duplicate Page 1 excluded (merged pages={nandi3Merged.ImagePaths.Count}, dup={nandi3DupScan.DuplicateKind})");

            // >2-page incremental out-of-order INV: merge (Page 1 + Page 3 first -> 2p, then Page 2 arrives -> 3p ordered [1,2,3])
            var incInvImgs = Enumerable.Range(1, 3).Select(i =>
            {
                var p = Path.Combine(sampleDir, $"inc_inv_p{i}.jpg");
                File.WriteAllBytes(p, Encoding.UTF8.GetBytes($"INCR-INV-PAGE-{i}"));
                return p;
            }).ToArray();
            var incShas = incInvImgs.Select(Sha256Hex).ToArray();
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "INC3-P1", [incInvImgs[0]],
                BuildPayloadJson(rSeller, buyerGstin, "INC-INV-301", "2026-11-27", 0m, [incShas[0]]), "Page 1 of 3\nCarry Forward", "Ready", baseTs.AddMinutes(30));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "INC3-P3", [incInvImgs[2]],
                BuildPayloadJson(rSeller, buyerGstin, "INC-INV-301", "2026-11-27", 9950m, [incShas[2]]), "Page 3 of 3\nNet Payable 9950.00", "Ready", baseTs.AddMinutes(30).AddSeconds(4));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var inc2 = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "INC-INV-301");
            Check(inc2.ImagePaths.Count == 2, $"Expected Page 1 + Page 3 initial merge = 2 pages, got {inc2.ImagePaths.Count}");
            inc2.DocumentOcrState = "Ready";
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "INC3-P2", [incInvImgs[1]],
                BuildPayloadJson(rSeller, buyerGstin, "INC-INV-301", "2026-11-27", 0m, [incShas[1]]), "Page 2 of 3", "Ready", baseTs.AddMinutes(30).AddSeconds(9));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var inc3 = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "INC-INV-301");
            var actualIncShas = inc3.ImagePaths.Select(Sha256Hex).ToArray();
            Check(inc3.ImagePaths.Count == 3 && actualIncShas.SequenceEqual(incShas),
                $"Expected incremental 3-page out-of-order INV merge in [P1,P2,P3] order, got count={inc3.ImagePaths.Count}");

            // >2-page incremental ADJ continuation auto-merge (Page 1+2 first, then Page 3 without inv#)
            var incAdjImgs = Enumerable.Range(1, 3).Select(i =>
            {
                var p = Path.Combine(sampleDir, $"inc_adj_p{i}.jpg");
                File.WriteAllBytes(p, Encoding.UTF8.GetBytes($"INCR-ADJ-PAGE-{i}"));
                return p;
            }).ToArray();
            var incAdjShas = incAdjImgs.Select(Sha256Hex).ToArray();
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "INCADJ-P1", [incAdjImgs[0]],
                BuildPayloadJson(rSeller, buyerGstin, "INC-ADJ-401", "2026-11-27", 0m, [incAdjShas[0]]), "Page 1 of 3\nCarry Forward", "Ready", baseTs.AddMinutes(40));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "INCADJ-P2", [incAdjImgs[1]],
                BuildPayloadJson(rSeller, buyerGstin, "", "2026-11-27", 0m, [incAdjShas[1]]), "Page 2 of 3", "Ready", baseTs.AddMinutes(40).AddSeconds(4));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var incAdj2 = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "INC-ADJ-401");
            Check(incAdj2.ImagePaths.Count == 2, $"Expected ADJ Page 1+2 initial merge = 2 pages, got {incAdj2.ImagePaths.Count}");
            incAdj2.DocumentOcrState = "Ready";
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "INCADJ-P3", [incAdjImgs[2]],
                BuildPayloadJson(rSeller, buyerGstin, "", "2026-11-27", 7120m, [incAdjShas[2]]), "Page 3 of 3\nNet Payable 7120.00", "Ready", baseTs.AddMinutes(40).AddSeconds(9));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var incAdj3 = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "INC-ADJ-401");
            Check(incAdj3.ImagePaths.Count == 3 && incAdj3.ImagePaths.Select(Sha256Hex).SequenceEqual(incAdjShas),
                $"Expected incremental 3-page ADJ continuation merge, got count={incAdj3.ImagePaths.Count}");

            // Duplicate Page 2 rejected against already-merged [Page 1, Page 2] scan
            var dupP1 = Path.Combine(sampleDir, "mdup_p1.jpg");
            var dupP2 = Path.Combine(sampleDir, "mdup_p2.jpg");
            var dupP2Reshot = Path.Combine(sampleDir, "mdup_p2_reshot.jpg");
            File.WriteAllBytes(dupP1, Encoding.UTF8.GetBytes("MDUP-PAGE-1"));
            File.WriteAllBytes(dupP2, Encoding.UTF8.GetBytes("MDUP-PAGE-2-ORIG"));
            File.WriteAllBytes(dupP2Reshot, Encoding.UTF8.GetBytes("MDUP-PAGE-2-RESHOT"));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "MDUP-P1", [dupP1],
                BuildPayloadJson(rSeller, buyerGstin, "MDUP-501", "2026-11-27", 0m, [Sha256Hex(dupP1)]), "Page 1 of 2\nCarry Forward", "Ready", baseTs.AddMinutes(50));
            server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "MDUP-P2A", [dupP2],
                BuildPayloadJson(rSeller, buyerGstin, "MDUP-501", "2026-11-27", 4100m, [Sha256Hex(dupP2)]), "Page 2 of 2\nGrand Total 4100.00", "Ready", baseTs.AddMinutes(50).AddSeconds(4));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var mdup2 = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear).Single(x => x.InvoiceNumber == "MDUP-501");
            mdup2.DocumentOcrState = "Ready";
            var mdupReshot = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "MDUP-P2B", [dupP2Reshot],
                BuildPayloadJson(rSeller, buyerGstin, "MDUP-501", "2026-11-27", 4100m, [Sha256Hex(dupP2Reshot)]), "Page 2 of 2\nGrand Total 4100.00", "Ready", baseTs.AddMinutes(50).AddSeconds(9));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, client.FinancialYear, triggerOcr: false);
            var mdupQueue = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear);
            var mdupKept = mdupQueue.Single(x => x.InvoiceNumber == "MDUP-501" && x.ImagePaths.Count == 2);
            var mdupFlagged = mdupQueue.Single(x => x.ScanId == mdupReshot.ScanId);
            Check(mdupKept.ImagePaths.Count == 2 && mdupFlagged.DuplicateKind == "InvoiceInQueue" && !mdupFlagged.HasMultiPageHint,
                $"Expected duplicate Page 2 against [P1,P2] rejected (kept pages={mdupKept.ImagePaths.Count}, dup={mdupFlagged.DuplicateKind})");

            // InvoiceVisionAutoUpdateService validation guards (version normalization, trusted URLs, protocol manifest)
            Check(InvoiceVisionAutoUpdateService.IsNewer("v2.9.5", "2.9.4.0") &&
                  !InvoiceVisionAutoUpdateService.IsNewer("v2.9.5", "2.9.5.0") &&
                  !InvoiceVisionAutoUpdateService.IsNewer("v2.9.4", "2.9.5"),
                "InvoiceVisionAutoUpdateService.IsNewer version comparison mismatch.");
            Check(InvoiceVisionAutoUpdateService.IsTrustedAssetUrl("https://github.com/surajTech-22/InvoiceVision-Child/releases/download/v2.9.5/InvoiceVisionChild-v2.9.5-win-x64.zip", "v2.9.5", "InvoiceVisionChild-v2.9.5-win-x64.zip") &&
                  !InvoiceVisionAutoUpdateService.IsTrustedAssetUrl("https://evil.example.com/v2.9.5/InvoiceVisionChild-v2.9.5-win-x64.zip", "v2.9.5", "InvoiceVisionChild-v2.9.5-win-x64.zip") &&
                  !InvoiceVisionAutoUpdateService.IsTrustedAssetUrl("https://github.com/surajTech-22/Other/releases/download/v2.9.5/a.zip", "v2.9.5", "a.zip"),
                "InvoiceVisionAutoUpdateService.IsTrustedAssetUrl allowed untrusted asset URL.");
            var validIvManifest = "{\"protocol\":\"AAH-INVOICEVISION-AUTOUPDATE-v1\",\"repository\":\"surajTech-22/InvoiceVision-Child\",\"verification\":\"github-release-sha256-v1\",\"release\":\"v2.9.5\",\"asset\":\"InvoiceVisionChild-v2.9.5-win-x64.zip\",\"sha256\":\"" + new string('a', 64) + "\",\"automatic_install_allowed\":true}";
            Check(InvoiceVisionAutoUpdateService.IsProtocolAccepted(validIvManifest, "v2.9.5", out var ivAsset, out var ivSha) &&
                  ivAsset == "InvoiceVisionChild-v2.9.5-win-x64.zip" && ivSha == new string('a', 64) &&
                  !InvoiceVisionAutoUpdateService.IsProtocolAccepted(validIvManifest, "v2.9.4", out _, out _),
                "InvoiceVisionAutoUpdateService.IsProtocolAccepted failed validation check.");
            Check(InvoiceVisionAutoUpdateService.PeriodicGitHubCheckInterval == TimeSpan.FromMinutes(15) &&
                  InvoiceVisionAutoUpdateService.ShouldSendConditionalEtag("\"abc\"", "v2.10.1", "2.10.1.0", true, "2.10.1") &&
                  !InvoiceVisionAutoUpdateService.ShouldSendConditionalEtag("\"abc\"", "v2.10.1", "2.10.1.0", true, "2.9.7") &&
                  !InvoiceVisionAutoUpdateService.ShouldSendConditionalEtag("\"abc\"", "v2.10.1", "2.10.0.0", false, ""),
                "InvoiceVisionAutoUpdateService periodic ETag conditional cache guard mismatch.");

            // Round Off / Other Charges / Credit Note -> Invoice Total live linkage math
            Check(MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(1000m, 90m, 90m, 0m, 0m, 0m, 0m, "+0.50", true) == 1180.50m,
                "RoundOff +0.50 did not update Invoice Total to 1180.50.");
            Check(MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(6847.05m, 171.18m, 171.18m, 0m, 0m, 0m, 0m, "-0.41", true) == 7189.00m,
                "RoundOff -0.41 did not update Invoice Total to 7189.00.");
            Check(MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(6847.05m, 171.18m, 171.18m, 0m, 0m, 0m, 0m, "0.41-", true) == 7189.00m,
                "Trailing-minus RoundOff 0.41- did not update Invoice Total to 7189.00.");
            Check(MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(1000m, 90m, 90m, 0m, 0m, 0m, 0m, "", true) == 1180.00m,
                "Cleared RoundOff did not reset Invoice Total to 1180.00.");
            Check(MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(1000m, 90m, 90m, 0m, 0m, 0m, 0m, "-", true) is null &&
                  MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(1000m, 90m, 90m, 0m, 0m, 0m, 0m, "-0.", true) is null,
                "Intermediate RoundOff typing should preserve current text without resetting Invoice Total.");
            Check(MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(23707.81m, 1846.04m, 1846.04m, 0m, 0m, 50.00m, 1303.00m, "+0.11", false) == 26147.00m,
                "OtherCharges +50.00 and CreditNote 1303.00 with RoundOff +0.11 did not compute 26147.00.");

            // Isolated LAN rate-limit buckets so general traffic never exhausts auth endpoints
            Check(SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/heartbeat")) == ("general", 300),
                "Expected /api/v1/heartbeat to map to general bucket (limit 300).");
            Check(SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/auth/session")) == ("auth-session", 120),
                "Expected /api/v1/auth/session to map to auth-session bucket (limit 120).");
            Check(SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/auth/trusted-login")) == ("auth", 40),
                "Expected /api/v1/auth/trusted-login to map to auth bucket (limit 40).");
            Check(SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/remote/assist/frame")) == ("assist", 900),
                "Expected /api/v1/remote/assist/frame to map to assist bucket (limit 900).");

            // LAN package version detection must inspect package payload rather than spoofing Main Server assembly version
            var pkgTestDir = Path.Combine(tempRoot, "lan-pkg-tests");
            Directory.CreateDirectory(pkgTestDir);
            var markerOnlyZip = Path.Combine(pkgTestDir, "marker-only.zip");
            using (var za = new System.IO.Compression.ZipArchive(File.Create(markerOnlyZip), System.IO.Compression.ZipArchiveMode.Create))
            {
                using (var sw = new StreamWriter(za.CreateEntry("AccountingAutomationHub.exe").Open(), Encoding.UTF8))
                    sw.Write("NON-PE-TEST-FIXTURE");
                using (var sw = new StreamWriter(za.CreateEntry("AAH_LAN_SHARE_PACKAGE").Open(), Encoding.UTF8))
                    sw.Write("MainServer-4.0.0.675");
            }
            var markerVer = ServerStorageService.ResolvePackageVersion("Windows", markerOnlyZip);
            Check(markerVer == "4.0.0.675",
                $"Expected ResolvePackageVersion to read 4.0.0.675 from stale LAN package instead of server assembly version, got '{markerVer}'.");

            var peSource = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(peSource) && File.Exists(peSource) &&
                Version.TryParse(System.Diagnostics.FileVersionInfo.GetVersionInfo(peSource).FileVersion?.Trim().Split(' ')[0], out var peParsed))
            {
                var expectedPeVer = peParsed.Revision >= 0 ? peParsed.ToString(4) : peParsed.ToString();
                var realExeZip = Path.Combine(pkgTestDir, "real-exe.zip");
                using (var za = new System.IO.Compression.ZipArchive(File.Create(realExeZip), System.IO.Compression.ZipArchiveMode.Create))
                {
                    using (var src = File.OpenRead(peSource))
                    using (var dst = za.CreateEntry("AccountingAutomationHub.exe").Open())
                        src.CopyTo(dst);
                    using (var sw = new StreamWriter(za.CreateEntry("AAH_LAN_SHARE_PACKAGE").Open(), Encoding.UTF8))
                        sw.Write("MainServer-4.0.0.1");
                }
                var actualPeVer = ServerStorageService.ResolvePackageVersion("Windows", realExeZip);
                Check(actualPeVer == expectedPeVer,
                    $"Expected zipped PE FileVersion '{expectedPeVer}' to take precedence over marker, got '{actualPeVer}'.");
            }

            Check(SecureLanServerService.IsVersionOlder("4.0.0.675", "4.0.0.677"),
                "Expected 4.0.0.675 < 4.0.0.677.");
            Check(!SecureLanServerService.IsVersionOlder("4.0.0.677", "4.0.0.677") &&
                  !SecureLanServerService.IsVersionOlder("4.0.0.678", "4.0.0.677"),
                "Expected same or newer LAN version not to trigger downgrade/update loop.");

            var helperScript = NetworkClientSelfUpdateService.BuildUpdaterScript(1234, @"C:\stage", @"C:\target", @"C:\stage\done", @"C:\stage\fail", @"C:\update.log");
            Check(helperScript.Contains("/R:15 /W:2", StringComparison.Ordinal) &&
                  helperScript.Contains("timeout /t 1 /nobreak >NUL", StringComparison.Ordinal),
                "Expected hardened robocopy retries (/R:15 /W:2) and settle pause in LAN self-update helper.");

            // MobileLinkViewModel interactive row/header editing, add/delete row, and InvoiceVision reload
            using (var vm = new MobileLinkViewModel(new ActiveClientContext(), null))
            {
                var editScan = new MobileInvoiceQueueItem
                {
                    ScanId = "EDIT-TEST-1",
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Direction = "Purchase",
                    InvoiceNumber = "IV-EDIT-1",
                    DocumentOcrState = "Ready",
                    PayloadJson = BuildPayloadJson("29AAACH1004N1ZT", buyerGstin, "IV-EDIT-1", "2026-11-28", 1000m, [Sha256Hex(dupP1)]),
                    ImagePaths = [dupP1]
                };
                vm.SelectedScan = editScan;
                Check(vm.HeaderFields.Any(x => x.Key == "taxableTotal"), "Expected HeaderFields populated when selecting Ready scan.");

                vm.AddLineRow();
                Check(vm.Lines.Count == 1 && ReferenceEquals(vm.SelectedLineRow, vm.Lines[0]),
                    "Expected AddLineRow to insert and select a blank editable line row.");
                var r0 = vm.Lines[0];
                r0.Description = "Test Product";
                r0.HsnSac = "1001";
                r0.Taxable = "1000.00";
                r0.GstRate = "18";
                vm.ReconcileTaxEvidenceFromLines(editedLine: r0, editedLineProp: nameof(MobileInvoiceLineRow.Taxable));
                Check(r0.Taxable == "1000.00" && r0.Cgst == "90.00" && r0.Sgst == "90.00",
                    $"Expected manual line Taxable edit preserved and CGST/SGST computed (got Taxable={r0.Taxable}, CGST={r0.Cgst}, SGST={r0.Sgst}).");

                // Editing a header summary amount directly must NOT overwrite back from line sums
                var hdrTx = vm.HeaderFields.First(x => x.Key == "taxableTotal");
                hdrTx.SelectedValue = "1005.00";
                vm.ReconcileTaxEvidenceFromLines(changedHeaderKey: "taxableTotal");
                Check(hdrTx.SelectedValue == "1005.00",
                    $"Expected manual header taxableTotal edit '1005.00' to stay preserved, got '{hdrTx.SelectedValue}'.");

                vm.AddLineRow();
                Check(vm.Lines.Count == 2, "Expected second AddLineRow to produce 2 rows.");
                vm.DeleteSelectedLineRow();
                Check(vm.Lines.Count == 1 && ReferenceEquals(vm.SelectedLineRow, r0),
                    "Expected DeleteSelectedLineRow to remove second row and re-select remaining row.");

                var ivReloadJson = JsonSerializer.Serialize(new
                {
                    invoiceNumber = "IV-RELOAD-9",
                    invoiceDate = "2026-11-28",
                    taxableTotal = 2000.00,
                    cgstTotal = 50.00,
                    sgstTotal = 50.00,
                    igstTotal = 0.00,
                    roundOff = 0.00,
                    invoiceTotal = 2100.00,
                    seller = new { name = "RELOADED SUPPLIER", gstin = "29AAACH1004N1ZT" },
                    rows = new[]
                    {
                        new { description = "Reloaded Item A", hsnSac = "09023020", quantity = 10.0, unit = "PCS", rate = 200.0, taxable = 2000.0, gstRate = 5.0, cgst = 50.0, sgst = 50.0, igst = 0.0, cess = 0.0, lineTotal = 2100.0 }
                    }
                });
                vm.ApplyVerifiedInvoiceVisionJson(ivReloadJson);
                Check(vm.Lines.Count == 1 && vm.Lines[0].Description == "Reloaded Item A" && vm.Lines[0].Taxable == "2000.00" &&
                      vm.HeaderFields.First(x => x.Key == "invoiceTotal").SelectedValue == "2100.00",
                    "Expected ApplyVerifiedInvoiceVisionJson to reload edited lines and header totals from saved JSON.");
            }

            Console.WriteLine("PASS AAH.MobileLink.Tests: exact photo duplicate, auto multi-page link/unlink, page-2 SHA-256 tamper gate, AlreadyImported DB gate, Cont. Page 2 isolated auto-link, multi-photo ingest split, reverse-upload ordering, Accounting-vs-Item invoice posting, supplier self-learning memory, AutoImportInbox, strict CGST==SGST equality gate, Mobile Link Shown in 2B + ClientGstin, unlimited N-page + incremental >2-page out-of-order + fuzzy auto-merge, InvoiceVisionAutoUpdateService guards, RoundOff->InvoiceTotal linkage, isolated LAN rate-limit buckets, LAN package version/self-update guards, and MobileLinkViewModel interactive editing/reload.");
            return 0;
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static async Task<int> VerifyRealPhotosEndToEndAsync(string fixturesDir)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah_real5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL015",
                ClientName = "Balaji Trading Co",
                Gstin = "29ABZPB5530G1ZE",
                FinancialYear = "2026-27"
            });

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            var photos = Directory.EnumerateFiles(fixturesDir, "*.jpg", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Check(photos.Length == 5, $"Expected 5 .jpg photos in {fixturesDir}, found {photos.Length}.");

            var inbox = SecureLanServerService.MobileAutoImportInboxFolder(client.Id, client.FinancialYear);
            Directory.CreateDirectory(inbox);
            foreach (var p in photos)
                File.Copy(p, Path.Combine(inbox, Path.GetFileName(p)), overwrite: true);

            var swept = server.SweepLocalAutoImportInbox(client.Id, client.FinancialYear, triggerOcr: false);
            Check(swept == 5, $"Expected 5 files swept from AutoImportInbox, got {swept}.");
            var queue = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear);
            Check(queue.Count == 5, $"Expected 5 queued scans, got {queue.Count}.");

            var purRepo = new SqlitePurchaseRecordRepository();
            purRepo.Initialize();
            var totalPurchaseRows = 0;

            foreach (var scan in queue)
            {
                var (status, docRes) = await InvoiceOcrChildBridge.ExtractForPhoneLinkAsync(
                    scan.ImagePaths, client, scan.ScanId, scan.EvidenceFolder, scan.PayloadJson, "", null, CancellationToken.None);
                Check(status.Stage1Succeeded && docRes is { WasSuccessful: true },
                    $"InvoiceVision extraction failed for {scan.ScanId}: {status.Message}");

                server.ApplyPhoneLinkOcrResultForTest(scan, docRes!);
                using var doc = JsonDocument.Parse(docRes!.PayloadJson);
                var r = doc.RootElement;
                decimal D(string prop) => r.TryGetProperty(prop, out var v) && decimal.TryParse(v.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0m;
                var lines = new System.Collections.Generic.List<MobileInvoiceMappedLine>();
                if (r.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rowEl in rowsEl.EnumerateArray())
                    {
                        decimal RD(string p) => rowEl.TryGetProperty(p, out var v) && decimal.TryParse(v.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0m;
                        string RS(string p) => rowEl.TryGetProperty(p, out var v) ? (v.GetString() ?? "") : "";
                        lines.Add(new MobileInvoiceMappedLine
                        {
                            Description = RS("description"), HsnSac = RS("hsnSac"),
                            Quantity = RD("quantity"), Unit = RS("unit"), Rate = RD("rate"),
                            Taxable = RD("taxable"), GstRate = RD("gstRate"),
                            Cgst = RD("cgst"), Sgst = RD("sgst"), Igst = RD("igst"), Cess = RD("cess"), LineTotal = RD("lineTotal")
                        });
                    }
                }
                var mapped = new MobileInvoiceMappedResult
                {
                    Direction = docRes.Direction,
                    RecognitionMode = "Accounting Invoice",
                    DocumentType = r.TryGetProperty("documentType", out var dtEl) ? (dtEl.GetString() ?? "Tax Invoice") : "Tax Invoice",
                    InvoiceNumber = docRes.InvoiceNumber,
                    InvoiceDate = DateTime.TryParseExact(docRes.InvoiceDate, new[] { "dd-MM-yyyy", "yyyy-MM-dd", "dd/MM/yyyy" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt) ? dt : new DateTime(2026, 10, 29),
                    CounterpartyName = docRes.CounterpartyName,
                    CounterpartyGstin = docRes.CounterpartyGstin,
                    TaxableTotal = D("taxableTotal"),
                    CgstTotal = D("cgstTotal"),
                    SgstTotal = D("sgstTotal"),
                    IgstTotal = D("igstTotal"),
                    CessTotal = D("cessTotal"),
                    RoundOff = D("roundOff"),
                    InvoiceTotal = D("invoiceTotal"),
                    SourceDiscrepanciesReviewed = true,
                    SourceImageSha256 = r.GetProperty("ocrSourceSha256").GetString() ?? "",
                    Lines = lines
                };

                server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scan.ScanId, true, mapped);
                var saved = purRepo.GetRecords(client.Id, client.FinancialYear).Where(x => x.DocumentNumber == mapped.InvoiceNumber).ToArray();
                totalPurchaseRows += saved.Length;
                var slabSum = saved.Sum(x => x.TaxableValue + x.Cgst + x.Sgst + x.Igst + x.Cess + x.RoundOff);
                Check(saved.Length >= 1 && saved.All(x => !x.HasInventory && string.IsNullOrEmpty(x.ItemName) && x.ActualQuantity == 0m && string.IsNullOrEmpty(x.Unit) && x.ItemRate == 0m && (x.Igst > 0m || Math.Abs(x.Cgst - x.Sgst) <= 0.005m)),
                    $"Accounting Invoice / CGST==SGST check failed for {mapped.InvoiceNumber}: rows={saved.Length}");
                Check(Math.Abs(slabSum - mapped.InvoiceTotal) <= 0.25m,
                    $"Slab sum mismatch for {mapped.InvoiceNumber}: {slabSum:0.00} vs {mapped.InvoiceTotal:0.00}");
                var mem = MobileSupplierMemoryStore.GetSupplierSummary(mapped.CounterpartyGstin);
                Check(mem.Found && mem.ConfirmedCount >= 1, $"Supplier memory missing for {mapped.CounterpartyGstin}");
                Console.WriteLine($"[5-PHOTO PASS] {mapped.InvoiceNumber} | {mapped.CounterpartyName} | Items={lines.Count} -> AccountingRows={saved.Length} | Total={mapped.InvoiceTotal:0.00} | InvFields=0 | Memory=ON");
            }
            Console.WriteLine($"ALL 5 REAL PHOTOS PASSED END-TO-END (Total Accounting Rows={totalPurchaseRows}, Zero Inventory Rows)");
            return 0;
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
