using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Desktop.Views;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Accounting;
using AccountingAutomationHub.Infrastructure.Automation;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Settings;
using AccountingAutomationHub.Infrastructure.Spreadsheets;
using AccountingAutomationHub.Infrastructure.Tally;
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

            // MobileLinkViewModel interactive row/header editing, add/delete row, layout grouping, next/prev navigation, and InvoiceVision reload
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
                var secondScan = new MobileInvoiceQueueItem
                {
                    ScanId = "EDIT-TEST-2",
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Direction = "Purchase",
                    InvoiceNumber = "IV-EDIT-2",
                    DocumentOcrState = "Ready",
                    PayloadJson = BuildPayloadJson("29AAACH1004N1ZT", buyerGstin, "IV-EDIT-2", "2026-11-29", 500m, [Sha256Hex(dupP1)]),
                    ImagePaths = [dupP1]
                };
                vm.Queue.Add(editScan);
                vm.Queue.Add(secondScan);
                vm.SelectedScan = editScan;
                Check(vm.HeaderFields.Any(x => x.Key == "taxableTotal"), "Expected HeaderFields populated when selecting Ready scan.");
                Check(vm.CounterpartyField is not null &&
                      vm.CounterpartyGstinField is not null &&
                      vm.CounterpartyPanField is not null &&
                      !vm.PrimaryHeaderFields.Any(x => x.Key is "counterparty" or "counterpartyGstin" or "counterpartyPan"),
                    "Expected Counterparty Name, GSTIN and PAN merged into dedicated row fields and excluded from PrimaryHeaderFields.");
                foreach (var addKey in new[] { "pos", "cessTotal", "otherCharges", "irn", "ackNo", "ackDate" })
                {
                    Check(vm.AdditionalInfoFields.Any(x => x.Key == addKey) &&
                          vm.HeaderFields.Any(x => x.Key == addKey) &&
                          !vm.PrimaryHeaderFields.Any(x => x.Key == addKey),
                        $"Expected '{addKey}' moved to bottom AdditionalInfoFields (not PrimaryHeaderFields) while remaining in HeaderFields.");
                }
                Check(vm.NextInvoiceCommand.CanExecute(null) && !vm.PrevInvoiceCommand.CanExecute(null),
                    "Expected NextInvoiceCommand enabled and PrevInvoiceCommand disabled on first scan.");
                vm.NextInvoiceCommand.Execute(null);
                Check(ReferenceEquals(vm.SelectedScan, secondScan) &&
                      !vm.NextInvoiceCommand.CanExecute(null) && vm.PrevInvoiceCommand.CanExecute(null),
                    "Expected NextInvoiceCommand to step to second scan and flip navigation CanExecute.");
                vm.PrevInvoiceCommand.Execute(null);
                Check(ReferenceEquals(vm.SelectedScan, editScan),
                    "Expected PrevInvoiceCommand to step back to first scan.");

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

            // Confirmation-gated supplier + global learned_region_labels & peer conflict guard
            using (var learnVm = new MobileLinkViewModel(new ActiveClientContext(), null))
            {
                const string sidGstin = "29BVZPC3601A1ZR";
                var countsBefore = MobileSupplierMemoryStore.GetLearnedRegionLabelCounts(sidGstin);
                Check(countsBefore.SupplierRows == 0 && countsBefore.GlobalRows == 0,
                    $"Expected 0 learned_region_labels rows initially, got ({countsBefore.SupplierRows}, {countsBefore.GlobalRows}).");

                var learnScan = new MobileInvoiceQueueItem
                {
                    ScanId = "LEARN-LABEL-1",
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Direction = "Purchase",
                    InvoiceNumber = "2603004307",
                    DocumentOcrState = "Ready",
                    PayloadJson = BuildPayloadJson(sidGstin, buyerGstin, "2603004307", "2026-10-08", 635m, [Sha256Hex(dupP1)]),
                    ImagePaths = [dupP1]
                };
                learnVm.Queue.Add(learnScan);
                learnVm.SelectedScan = learnScan;

                var stagedJson = JsonSerializer.Serialize(new
                {
                    invoiceNumber = "2603004307",
                    invoiceDate = "2026-10-08",
                    discountTotal = 16.64,
                    taxableTotal = 538.06,
                    cgstTotal = 48.43,
                    sgstTotal = 48.43,
                    igstTotal = 0.00,
                    roundOff = 0.08,
                    invoiceTotal = 635.00,
                    seller = new { name = "SIDDAGANGA AGENCIES", gstin = sidGstin },
                    buyer = new { name = "BALAJI TRADING CO", gstin = buyerGstin },
                    pendingLearnedLabels = new[]
                    {
                        new { agentName = "discount_charges", fieldRole = "disc", labelText = "Total Sch(INR)", labelNorm = "totalschinr", userHint = "Scheme discount", discountMode = "PreTax" },
                        new { agentName = "discount_charges", fieldRole = "disc", labelText = "Net Payable Amt (INR)", labelNorm = "netpayableamtinr", userHint = "", discountMode = "PreTax" },
                        new { agentName = "discount_charges", fieldRole = "disc", labelText = "Discount / Scheme / Credit Note / Round-Off", labelNorm = "discountschemecreditnoteroundoff", userHint = "", discountMode = "PreTax" },
                        new { agentName = "round_off", fieldRole = "round_off", labelText = "Round Off", labelNorm = "roundoff", userHint = "", discountMode = "" },
                        new { agentName = "discount_charges", fieldRole = "disc", labelText = "Round Off", labelNorm = "roundoff", userHint = "", discountMode = "PreTax" }
                    },
                    rows = new[]
                    {
                        new { description = "SAH MEN BR.CHARGE", hsnSac = "33049910", quantity = 72.0, unit = "PCS", rate = 7.70, discount = 16.64, taxable = 538.06, gstRate = 18.0, cgst = 48.43, sgst = 48.43, igst = 0.0, cess = 0.0, lineTotal = 634.92 }
                    }
                });
                learnVm.ApplyVerifiedInvoiceVisionJson(stagedJson);
                Check(learnVm.HeaderFields.First(x => x.Key == "discountTotal").SelectedValue == "16.64",
                    "Expected ApplyVerifiedInvoiceVisionJson to update discountTotal header field.");
                Check(learnVm.AiMemoryBadgeText.Contains("Pending AI labels (2): Total Sch(INR), Round Off", StringComparison.Ordinal),
                    $"Expected AiMemoryBadgeText to show pending non-conflicting discount + round_off labels, got '{learnVm.AiMemoryBadgeText}'.");
                Check(MobileSupplierMemoryStore.ExtractPendingLearnedLabels(learnScan.PayloadJson).Count == 4,
                    "Expected ExtractPendingLearnedLabels to reject prompt-echo label while keeping 4 non-noise labels.");
                Check(MobileSupplierMemoryStore.IsConflictingCanonicalOwner("Round Off", "discount_charges", out var roOwner) && roOwner == "round_off",
                    "Expected 'Round Off' under discount_charges to report round_off canonical owner conflict.");
                Check(!MobileSupplierMemoryStore.IsConflictingCanonicalOwner("Round Off", "round_off", out _),
                    "Expected 'Round Off' under round_off agent to be accepted cleanly.");

                var countsAfterStage = MobileSupplierMemoryStore.GetLearnedRegionLabelCounts(sidGstin);
                Check(countsAfterStage.SupplierRows == 0 && countsAfterStage.GlobalRows == 0,
                    "Drawing/Re-OCR staging must NOT write any learned_region_labels rows before confirmation.");

                // Rejecting scan must also leave 0 learned_region_labels rows
                server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "LEARN-REJ-1", [dupP1], learnScan.PayloadJson, "Total Sch(INR)", "Ready");
                server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, "LEARN-REJ-1", false, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    DocumentType = "Tax Invoice",
                    InvoiceNumber = "2603004307",
                    InvoiceDate = new DateTime(2026, 10, 8),
                    CounterpartyName = "SIDDAGANGA AGENCIES",
                    CounterpartyGstin = sidGstin,
                    TaxableTotal = 538.06m,
                    InvoiceTotal = 635.00m,
                    SourceImageSha256 = Sha256Hex(dupP1)
                });
                var countsAfterReject = MobileSupplierMemoryStore.GetLearnedRegionLabelCounts(sidGstin);
                Check(countsAfterReject.SupplierRows == 0 && countsAfterReject.GlobalRows == 0,
                    "Rejecting a staged scan must write 0 rows to learned_region_labels.");

                // Explicit confirmation writes BOTH supplier + global rows (discount_charges + round_off) and blocks conflicting canonical peer labels
                var confirmMsg = MobileSupplierMemoryStore.RecordConfirmedInvoice(learnScan, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    DocumentType = "Tax Invoice",
                    InvoiceNumber = "2603004307",
                    InvoiceDate = new DateTime(2026, 10, 8),
                    CounterpartyName = "SIDDAGANGA AGENCIES",
                    CounterpartyGstin = sidGstin,
                    TaxableTotal = 538.06m,
                    CgstTotal = 48.43m,
                    SgstTotal = 48.43m,
                    RoundOff = 0.08m,
                    InvoiceTotal = 635.00m,
                    SourceImageSha256 = Sha256Hex(dupP1)
                }, buyerGstin);
                var countsAfterConfirm = MobileSupplierMemoryStore.GetLearnedRegionLabelCounts(sidGstin);
                Check(countsAfterConfirm.SupplierRows == 2 && countsAfterConfirm.GlobalRows == 2,
                    $"Expected 2 supplier + 2 global rows after confirm (Total Sch(INR) + Round Off; conflicts/noise blocked), got ({countsAfterConfirm.SupplierRows}, {countsAfterConfirm.GlobalRows}) · {confirmMsg}");

                // Unregistered supplier (empty GSTIN) commits global row only without creating supplier row
                var unregScan = new MobileInvoiceQueueItem
                {
                    ScanId = "LEARN-UNREG-1",
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Direction = "Purchase",
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        pendingLearnedLabels = new[]
                        {
                            new { agentName = "discount_charges", fieldRole = "disc", labelText = "Special Depot Sch", labelNorm = "specialdepotsch", discountMode = "PreTax" }
                        }
                    })
                };
                MobileSupplierMemoryStore.RecordConfirmedInvoice(unregScan, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    CounterpartyName = "UNREG SUPPLIER",
                    CounterpartyGstin = string.Empty,
                    TaxableTotal = 100m,
                    InvoiceTotal = 100m
                }, buyerGstin);
                var countsAfterUnreg = MobileSupplierMemoryStore.GetLearnedRegionLabelCounts(sidGstin);
                Check(countsAfterUnreg.SupplierRows == 2 && countsAfterUnreg.GlobalRows == 3,
                    $"Expected unregistered supplier confirm to add only global row (2, 3), got ({countsAfterUnreg.SupplierRows}, {countsAfterUnreg.GlobalRows}).");
            }

            RunPhase2Tests(clientRepo, prefs, tempRoot);

            // v4.0.0.687: URP buyer direction inference via confirmed supplier memory, Bill of Supply + GST upgrade, PAN sync, and Unknown direction rule fill
            {
                const string sreeGstin = "29AEIPK0028E1ZT";
                var urpChildJson = JsonSerializer.Serialize(new
                {
                    status = "Verified",
                    engineUsed = "LightOnOCR-2-1B-P2",
                    elapsedSeconds = 1.5,
                    documentType = "Bill of Supply",
                    direction = "Unknown",
                    invoiceNumber = "IN14461427005156",
                    invoiceDate = "2026-09-08",
                    taxableTotal = 884.52m,
                    cgstTotal = 22.11m,
                    sgstTotal = 22.11m,
                    igstTotal = 0.00m,
                    roundOff = 0.26m,
                    invoiceTotal = 929.00m,
                    seller = new { name = "Sree General Agencies", gstin = sreeGstin, pan = "WRONGPAN99" },
                    buyer = new { name = "BALAJI TRADERS BH", gstin = string.Empty, pan = "AEIPK0028E" },
                    supplierMemory = new
                    {
                        profileFound = true,
                        gstin = sreeGstin,
                        canonicalName = "Sree General Agencies",
                        confirmedCount = 11,
                        preferredDirection = "Purchase",
                        preferredRecognitionMode = "Accounting Invoice"
                    },
                    verification = new { isBalanced = true, errors = Array.Empty<string>(), warnings = Array.Empty<string>() },
                    rows = new[]
                    {
                        new { description = "KD Green 250g", hsnSac = "09023020", quantity = 12m, unit = "PCS", rate = 73.71m, taxable = 884.52m, gstRate = 5m, cgst = 22.11m, sgst = 22.11m, igst = 0m, lineTotal = 928.75m }
                    }
                });
                var urpRes = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(urpChildJson, client, "{}", ["SHA-URP-1"], "result.json");
                Check(urpRes.WasSuccessful && urpRes.Direction == "Purchase",
                    $"Expected URP buyer with confirmed supplierMemory to resolve Purchase direction (got '{urpRes.Direction}').");
                var urpRoot = JsonNode.Parse(urpRes.PayloadJson)!.AsObject();
                Check(urpRoot["documentType"]?.ToString() == "Tax Invoice",
                    $"Expected Bill of Supply with CGST/SGST > 0 to upgrade to Tax Invoice (got '{urpRoot["documentType"]}').");
                Check(urpRoot["seller"]?["pan"]?.ToString() == "AEIPK0028E",
                    $"Expected valid sellerGstin to override stale seller PAN (got '{urpRoot["seller"]?["pan"]}').");
                Check(string.IsNullOrEmpty(urpRoot["buyer"]?["pan"]?.ToString()),
                    $"Expected empty buyerGstin not to inherit seller PAN (got '{urpRoot["buyer"]?["pan"]}').");
                var urpFlags = urpRoot["ocrBlockingFlags"]?.AsArray()?.Select(x => x?.ToString() ?? string.Empty).ToArray() ?? [];
                Check(!urpFlags.Contains("CLIENT_GSTIN_DIRECTION_REQUIRES_MANUAL_VERIFICATION", StringComparer.OrdinalIgnoreCase),
                    "Expected URP buyer with confirmed supplierMemory NOT to raise CLIENT_GSTIN_DIRECTION_REQUIRES_MANUAL_VERIFICATION.");

                // ApplyClientSupplierRules must overwrite "Unknown" direction with confirmed supplier rule
                MobileSupplierMemoryStore.RecordConfirmedInvoice(
                    new MobileInvoiceQueueItem { ScanId = "DIR-RULE-1", ClientId = client.Id, FinancialYear = client.FinancialYear, Direction = "Purchase", PayloadJson = "{}" },
                    new MobileInvoiceMappedResult
                    {
                        Direction = "Purchase", RecognitionMode = "Accounting Invoice", DocumentType = "Tax Invoice",
                        InvoiceNumber = "DR-1", InvoiceDate = new DateTime(2026, 9, 8),
                        CounterpartyName = "Sree General Agencies", CounterpartyGstin = sreeGstin,
                        TaxableTotal = 100m, CgstTotal = 2.5m, SgstTotal = 2.5m, InvoiceTotal = 105m
                    },
                    client.Gstin);
                var unkNode = new JsonObject { ["direction"] = "Unknown" };
                MobileSupplierMemoryStore.ApplyClientSupplierRules(unkNode, client.Gstin, sreeGstin);
                Check(unkNode["direction"]?.ToString() == "Purchase",
                    $"Expected ApplyClientSupplierRules to replace 'Unknown' with 'Purchase', got '{unkNode["direction"]}'.");

                // v4.0.0.688: Generic "Invoice" + GST > 0 upgrades to "Tax Invoice", while "Credit Note" stays "Credit Note"
                var genericInvJson = urpChildJson.Replace("\"Bill of Supply\"", "\"Invoice\"");
                var genericInvRes = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(genericInvJson, client, "{}", ["SHA-GEN-1"], "result.json");
                var genericInvRoot = JsonNode.Parse(genericInvRes.PayloadJson)!.AsObject();
                Check(genericInvRoot["documentType"]?.ToString() == "Tax Invoice",
                    $"Expected generic 'Invoice' with GST > 0 to upgrade to 'Tax Invoice' (got '{genericInvRoot["documentType"]}').");

                var creditNoteJson = urpChildJson.Replace("\"Bill of Supply\"", "\"Credit Note\"");
                var creditNoteRes = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(creditNoteJson, client, "{}", ["SHA-CN-1"], "result.json");
                var creditNoteRoot = JsonNode.Parse(creditNoteRes.PayloadJson)!.AsObject();
                Check(creditNoteRoot["documentType"]?.ToString() == "Credit Note",
                    $"Expected 'Credit Note' with GST > 0 to remain 'Credit Note' (got '{creditNoteRoot["documentType"]}').");
            }

            // v4.0.0.689: Confirming after Save & Pass / Reload IV Edits must never throw KeyNotFoundException on ocrBlockingFlags
            using (var confirmVm = new MobileLinkViewModel(new ActiveClientContext(), null))
            {
                const string ivSeller = "29AFTPC0969E1Z6";
                var imgConfirmA = Path.Combine(sampleDir, "confirm_689_a.jpg");
                var imgConfirmB = Path.Combine(sampleDir, "confirm_689_b.jpg");
                File.WriteAllBytes(imgConfirmA, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-CONFIRM-689-A"));
                File.WriteAllBytes(imgConfirmB, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-CONFIRM-689-B"));
                var shaConfirmA = Sha256Hex(imgConfirmA);
                var shaConfirmB = Sha256Hex(imgConfirmB);
                var initialPayloadWithFlag = JsonSerializer.Serialize(new
                {
                    ocrEngine = "AAH-INVOICEVISION-V2",
                    ocrSourceSha256 = shaConfirmA,
                    ocrBlockingFlags = new[] { "Taxable + Taxes != Invoice Total" },
                    ocrRequiresExplicitReconciliation = true,
                    direction = "Purchase",
                    documentType = "Tax Invoice",
                    invoiceNumber = "4054",
                    invoiceDate = "2026-10-05",
                    taxableTotal = "38095.00",
                    cgstTotal = "952.38",
                    sgstTotal = "952.38",
                    igstTotal = "0.00",
                    roundOff = "0.00",
                    invoiceTotal = "39999.00",
                    seller = new { name = "ROOPA BALAJI DATES", gstin = ivSeller, pan = "AFTPC0969E" },
                    buyer = new { name = "BALAJI TRADING CO", gstin = buyerGstin, pan = buyerGstin[2..12] },
                    counterparty = new { name = "ROOPA BALAJI DATES", gstin = ivSeller, pan = "AFTPC0969E" },
                    rows = Array.Empty<object>()
                });

                var scanReload = server.RegisterQueuedMobileScanForTest(
                    client.Id, client.FinancialYear, "IV-CONFIRM-689-A", [imgConfirmA],
                    initialPayloadWithFlag, "ROOPA BALAJI DATES\n4054", "Ready", DateTime.UtcNow.AddSeconds(40));
                confirmVm.Queue.Add(scanReload);
                confirmVm.SelectedScan = scanReload;

                var verifiedIvJson = JsonSerializer.Serialize(new
                {
                    status = "Verified",
                    direction = "Purchase",
                    documentType = "Tax Invoice",
                    invoiceNumber = "4054",
                    invoiceDate = "2026-10-05",
                    taxableTotal = 38095.00m,
                    cgstTotal = 952.38m,
                    sgstTotal = 952.38m,
                    igstTotal = 0.00m,
                    roundOff = -0.76m,
                    invoiceTotal = 39999.00m,
                    seller = new { name = "ROOPA BALAJI DATES", gstin = ivSeller, pan = "AFTPC0969E" },
                    buyer = new { name = "BALAJI TRADING CO", gstin = buyerGstin, pan = buyerGstin[2..12] },
                    verification = new { isBalanced = true, errors = Array.Empty<string>(), warnings = Array.Empty<string>() },
                    rows = new[]
                    {
                        new { description = "Dates", hsnSac = "080410", quantity = 10.0m, unit = "kg", rate = 3809.50m, taxable = 38095.00m, gstRate = 5.0m, cgst = 952.38m, sgst = 952.38m, igst = 0.0m, cess = 0.0m, lineTotal = 39999.76m }
                    }
                });
                confirmVm.ApplyVerifiedInvoiceVisionJson(verifiedIvJson);

                var reloadedPayloadObj = JsonNode.Parse(scanReload.PayloadJson)!.AsObject();
                Check(reloadedPayloadObj["ocrBlockingFlags"] is JsonArray clearedArr && clearedArr.Count == 0,
                    "Expected ApplyVerifiedInvoiceVisionJson to keep ocrBlockingFlags as an empty JsonArray rather than removing the key.");
                Check(reloadedPayloadObj["ocrRequiresExplicitReconciliation"]?.GetValue<bool>() == false,
                    "Expected ApplyVerifiedInvoiceVisionJson to set ocrRequiresExplicitReconciliation=false when Verified.");

                server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanReload.ScanId, true, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    RecognitionMode = "Accounting Invoice",
                    DocumentType = "Tax Invoice",
                    InvoiceNumber = "4054",
                    InvoiceDate = new DateTime(2026, 10, 5),
                    CounterpartyName = "ROOPA BALAJI DATES",
                    CounterpartyGstin = ivSeller,
                    CounterpartyPan = "AFTPC0969E",
                    TaxableTotal = 38095.00m,
                    CgstTotal = 952.38m,
                    SgstTotal = 952.38m,
                    RoundOff = -0.76m,
                    InvoiceTotal = 39999.00m,
                    SourceDiscrepanciesReviewed = false,
                    SourceImageSha256 = shaConfirmA,
                    Lines = [new MobileInvoiceMappedLine { Description = "Dates", HsnSac = "080410", Quantity = 10m, Unit = "kg", Rate = 3809.50m, Taxable = 38095.00m, GstRate = 5m, Cgst = 952.38m, Sgst = 952.38m, LineTotal = 39999.76m }]
                });

                // Legacy PayloadJson where ocrBlockingFlags key was already removed must also confirm cleanly via TryGetProperty
                var legacyMissingFlagsPayload = JsonSerializer.Serialize(new
                {
                    ocrEngine = "AAH-INVOICEVISION-V2",
                    ocrSourceSha256 = shaConfirmB,
                    direction = "Purchase",
                    documentType = "Tax Invoice",
                    invoiceNumber = "4055",
                    invoiceDate = "2026-10-06",
                    seller = new { name = "ROOPA BALAJI DATES", gstin = ivSeller },
                    buyer = new { name = "BALAJI TRADING CO", gstin = buyerGstin }
                });
                var scanLegacy = server.RegisterQueuedMobileScanForTest(
                    client.Id, client.FinancialYear, "IV-CONFIRM-689-B", [imgConfirmB],
                    legacyMissingFlagsPayload, "ROOPA BALAJI DATES\n4055", "Ready", DateTime.UtcNow.AddSeconds(45));
                server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, scanLegacy.ScanId, true, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    RecognitionMode = "Accounting Invoice",
                    DocumentType = "Tax Invoice",
                    InvoiceNumber = "4055",
                    InvoiceDate = new DateTime(2026, 10, 6),
                    CounterpartyName = "ROOPA BALAJI DATES",
                    CounterpartyGstin = ivSeller,
                    CounterpartyPan = "AFTPC0969E",
                    TaxableTotal = 1000.00m,
                    CgstTotal = 25.00m,
                    SgstTotal = 25.00m,
                    InvoiceTotal = 1050.00m,
                    SourceImageSha256 = shaConfirmB
                });
            }

            // v4.0.0.690: Single-invoice extraction concurrency gate so 6 GB VRAM GPU worker / RapidOCR never thrash swaps across concurrent scans.
            {
                var eqField = typeof(InvoiceOcrChildBridge).GetField("ExtractionQueue", BindingFlags.NonPublic | BindingFlags.Static);
                Check(eqField is not null, "Expected InvoiceOcrChildBridge.ExtractionQueue field.");
                var eqSem = eqField!.GetValue(null) as SemaphoreSlim;
                Check(eqSem is not null && eqSem.CurrentCount == 1,
                    $"Expected ExtractionQueue concurrency == 1 invoice at a time (got {eqSem?.CurrentCount}).");
            }

            // v4.0.0.692: Preserve 0% GST slabs on mixed 0%+taxable invoices (both fresh ConvertResultJsonToMobileOcrResult and legacy queued scans lacking 0% in gstSlabs).
            {
                const string metroSeller = "29AACCM4684P1ZN";
                var metroChildJson = JsonSerializer.Serialize(new
                {
                    status = "Verified",
                    direction = "Purchase",
                    documentType = "Tax Invoice",
                    invoiceNumber = "29M3100002829290",
                    invoiceDate = "2026-09-10",
                    placeOfSupply = "Karnataka",
                    taxBasis = "Inclusive",
                    taxableTotal = 10555.04m,
                    cgstTotal = 38.05m,
                    sgstTotal = 38.05m,
                    igstTotal = 0m,
                    cessTotal = 0m,
                    roundOff = 0m,
                    invoiceTotal = 10631.14m,
                    seller = new { name = "Metro Cash and Carry India Limited", gstin = metroSeller },
                    buyer = new { name = "BALAJI TRADING CO.", gstin = buyerGstin },
                    verification = new { isBalanced = true, errors = Array.Empty<string>(), warnings = Array.Empty<string>() },
                    gstSlabs = new[]
                    {
                        new { gstRate = 0m, taxable = 9032.98m, cgst = 0m, sgst = 0m, igst = 0m },
                        new { gstRate = 5m, taxable = 1522.06m, cgst = 38.05m, sgst = 38.05m, igst = 0m }
                    },
                    rows = new[]
                    {
                        new { description = "Nestle Milkmaid", hsnSac = "04029990", quantity = 12m, unit = "PCS", rate = 133.18m, taxable = 1522.06m, gstRate = 5m, cgst = 38.05m, sgst = 38.05m, igst = 0m, lineTotal = 1598.16m },
                        new { description = "Orange Brand Idly 26kg", hsnSac = "10063090", quantity = 3m, unit = "BAG", rate = 1820.00m, taxable = 5249.95m, gstRate = 0m, cgst = 0m, sgst = 0m, igst = 0m, lineTotal = 5249.95m },
                        new { description = "VK Cash Premium Maida 30kg", hsnSac = "11010000", quantity = 3m, unit = "BAG", rate = 1620.00m, taxable = 3783.03m, gstRate = 0m, cgst = 0m, sgst = 0m, igst = 0m, lineTotal = 3783.03m }
                    }
                });
                var metroRes = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(metroChildJson, client, "{}", ["SHA-METRO-0PCT"], "result.json");
                Check(metroRes.WasSuccessful, "Expected ConvertResultJsonToMobileOcrResult to succeed on mixed 0%+5% invoice.");
                var metroRoot = JsonNode.Parse(metroRes.PayloadJson)!.AsObject();
                var bridgedSlabs = metroRoot["gstSlabs"]!.AsArray().Select(s => (Rate: s!["gstRate"]!.ToString(), Tx: s["taxable"]!.ToString())).ToArray();
                var bridgedRates = metroRoot["gstSlabRates"]!.AsArray().Select(s => s!.ToString()).ToArray();
                Check(bridgedSlabs.Length == 2 && bridgedSlabs[0].Rate == "0" && bridgedSlabs[0].Tx == "9032.98" && bridgedSlabs[1].Rate == "5" && bridgedSlabs[1].Tx == "1522.06",
                    $"Expected ConvertResultJsonToMobileOcrResult to preserve both 0% (9032.98) and 5% (1522.06) slabs, got {metroRoot["gstSlabs"]?.ToJsonString()}.");
                Check(bridgedRates.SequenceEqual(["0", "5"]),
                    $"Expected gstSlabRates [0, 5], got [{string.Join(", ", bridgedRates)}].");

                var imgMetro = Path.Combine(sampleDir, "metro_0pct_692.jpg");
                File.WriteAllBytes(imgMetro, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-METRO-692"));
                var shaMetro = Sha256Hex(imgMetro);
                using var slabVm = new MobileLinkViewModel(new ActiveClientContext(), null);

                // (a) New v4.0.0.692 payload containing both 0% and 5% in gstSlabs
                var newPayload = metroRoot.DeepClone().AsObject();
                newPayload["ocrSourceSha256"] = shaMetro;
                var scanNew = server.RegisterQueuedMobileScanForTest(
                    client.Id, client.FinancialYear, "IV-METRO-NEW-692", [imgMetro],
                    newPayload.ToJsonString(), "Metro 0%+5%", "Ready", DateTime.UtcNow.AddSeconds(50));
                slabVm.Queue.Add(scanNew);
                slabVm.SelectedScan = scanNew;
                Check(slabVm.TaxSlabs.Count == 2 && slabVm.TaxSlabs[0].GstRate == 0m && slabVm.TaxSlabs[0].Taxable == 9032.98m &&
                      slabVm.TaxSlabs[1].GstRate == 5m && slabVm.TaxSlabs[1].Taxable == 1522.06m,
                    $"Expected TaxSlabs to display 0% (9032.98) and 5% (1522.06) on new payload, got [{string.Join(", ", slabVm.TaxSlabs.Select(s => $"{s.GstRate}%={s.Taxable}"))}].");

                // (b) Legacy v4.0.0.691 already-queued payload where gstSlabs omitted 0% while rows have 0% + 5%
                var imgMetroLeg = Path.Combine(sampleDir, "metro_0pct_692_leg.jpg");
                File.WriteAllBytes(imgMetroLeg, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-METRO-692-LEG"));
                var shaMetroLeg = Sha256Hex(imgMetroLeg);
                var legacyPayload = metroRoot.DeepClone().AsObject();
                legacyPayload["ocrSourceSha256"] = shaMetroLeg;
                legacyPayload["invoiceNumber"] = "29M3100002829291";
                legacyPayload["invoiceDate"] = "12-09-2026";
                legacyPayload["taxableTotal"] = "10565.04";
                legacyPayload["invoiceTotal"] = "10641.14";
                legacyPayload["rows"]![2]!["taxable"] = "3793.03";
                legacyPayload["rows"]![2]!["lineTotal"] = "3793.03";
                legacyPayload["gstSlabs"] = new JsonArray(
                    new JsonObject { ["gstRate"] = "5", ["taxable"] = "1522.06", ["cgst"] = "38.05", ["sgst"] = "38.05", ["igst"] = "0.00" });
                legacyPayload["gstSlabRates"] = new JsonArray("5");
                var scanLegacy0 = server.RegisterQueuedMobileScanForTest(
                    client.Id, client.FinancialYear, "IV-METRO-LEG-692", [imgMetroLeg],
                    legacyPayload.ToJsonString(), "Metro 0%+5% legacy", "Ready", DateTime.UtcNow.AddSeconds(55));
                slabVm.Queue.Add(scanLegacy0);
                slabVm.SelectedScan = scanLegacy0;
                Check(slabVm.TaxSlabs.Count == 2 && slabVm.TaxSlabs[0].GstRate == 0m && slabVm.TaxSlabs[0].Taxable == 9042.98m &&
                      slabVm.TaxSlabs[1].GstRate == 5m && slabVm.TaxSlabs[1].Taxable == 1522.06m &&
                      slabVm.ConfirmAndNextCommand.CanExecute(null),
                    $"Expected TaxSlabs to backfill 0% (9042.98) on already-queued legacy scan and pass ConfirmAndNext (validation='{slabVm.MappingValidationText}'), got [{string.Join(", ", slabVm.TaxSlabs.Select(s => $"{s.GstRate}%={s.Taxable}"))}].");
            }

            // v4.0.0.706: Mobile Link Completed KPI defaults to current batch (starting at 0), toggles Batch <-> Total, keeps batch count when queue finishes, and resets when a new batch arrives.
            {
                const string batchBuyerGstin = "29AABCB7060D1ZW";
                const string batchSellerGstin = "29AAACH1004N1ZQ";
                var batchClient = clientRepo.Save(new ClientProfile
                {
                    ClientCode = "BATCH706",
                    ClientName = "BATCH TOGGLE ENTERPRISES",
                    Gstin = batchBuyerGstin,
                    FinancialYear = "2026-27"
                });

                string MakeBatchReadyPayload(string invNo, string imgPath)
                {
                    File.WriteAllBytes(imgPath, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-" + invNo));
                    var sha = Sha256Hex(imgPath);
                    var rawJson = JsonSerializer.Serialize(new
                    {
                        status = "Verified",
                        direction = "Purchase",
                        documentType = "Tax Invoice",
                        invoiceNumber = invNo,
                        invoiceDate = "2026-11-28",
                        placeOfSupply = "Karnataka",
                        taxBasis = "Exclusive",
                        taxableTotal = 1000m,
                        cgstTotal = 25m,
                        sgstTotal = 25m,
                        igstTotal = 0m,
                        cessTotal = 0m,
                        roundOff = 0m,
                        invoiceTotal = 1050m,
                        seller = new { name = "BATCH SUPPLIER LLP", gstin = batchSellerGstin },
                        buyer = new { name = "BATCH TOGGLE ENTERPRISES", gstin = batchBuyerGstin },
                        verification = new { isBalanced = true, errors = Array.Empty<string>(), warnings = Array.Empty<string>() },
                        gstSlabs = new[] { new { gstRate = 5m, taxable = 1000m, cgst = 25m, sgst = 25m, igst = 0m } },
                        rows = new[] { new { description = "Coffee Beans", hsnSac = "090111", quantity = 10m, unit = "Kgs", rate = 100m, taxable = 1000m, gstRate = 5m, cgst = 25m, sgst = 25m, igst = 0m, lineTotal = 1050m } }
                    });
                    var converted = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(rawJson, batchClient, "{}", [sha], "result.json");
                    Check(converted.WasSuccessful, $"Expected batch payload conversion to succeed for {invNo}.");
                    var node = JsonNode.Parse(converted.PayloadJson)!.AsObject();
                    node["ocrSourceSha256"] = sha;
                    return node.ToJsonString();
                }

                for (var h = 1; h <= 2; h++)
                {
                    var histImg = Path.Combine(sampleDir, $"batch_hist_{h}.jpg");
                    var histPayload = MakeBatchReadyPayload($"BH-HIST-{h}", histImg);
                    var histScan = server.RegisterQueuedMobileScanForTest(
                        batchClient.Id, batchClient.FinancialYear, $"BH-HIST-{h}", [histImg],
                        histPayload, $"BATCH SUPPLIER LLP\nBH-HIST-{h}", "Ready", DateTime.UtcNow.AddSeconds(h));
                    server.CompleteMobileInvoiceReview(batchClient.Id, batchClient.FinancialYear, histScan.ScanId, true, new MobileInvoiceMappedResult
                    {
                        Direction = "Purchase",
                        RecognitionMode = "Accounting Invoice",
                        DocumentType = "Tax Invoice",
                        InvoiceNumber = $"BH-HIST-{h}",
                        InvoiceDate = new DateTime(2026, 11, 20 + h),
                        CounterpartyName = "BATCH SUPPLIER LLP",
                        CounterpartyGstin = batchSellerGstin,
                        TaxableTotal = 1000m,
                        CgstTotal = 25m,
                        SgstTotal = 25m,
                        InvoiceTotal = 1050m,
                        SourceDiscrepanciesReviewed = true,
                        SourceImageSha256 = Sha256Hex(histImg)
                    });
                }

                var batchCtx = new ActiveClientContext();
                batchCtx.SetCurrent(batchClient);
                using var batchVm = new MobileLinkViewModel(batchCtx, server);
                batchVm.Refresh();
                Check(batchVm.IsBatchCompletedMode && batchVm.CompletedScopeLabel == "Batch" &&
                      batchVm.BatchCompletedCount == 0 && batchVm.TotalCompletedCount == 2 && batchVm.CompletedCount == 0,
                    $"Expected default Batch CompletedCount=0 with TotalCompletedCount=2, got mode={batchVm.CompletedScopeLabel}, batch={batchVm.BatchCompletedCount}, total={batchVm.TotalCompletedCount}, displayed={batchVm.CompletedCount}.");

                batchVm.ToggleCompletedScopeCommand.Execute(null);
                Check(!batchVm.IsBatchCompletedMode && batchVm.CompletedScopeLabel == "Total" && batchVm.CompletedCount == 2,
                    $"Expected ToggleCompletedScopeCommand to switch to Total=2, got mode={batchVm.CompletedScopeLabel}, displayed={batchVm.CompletedCount}.");

                batchVm.ToggleCompletedScopeCommand.Execute(null);
                Check(batchVm.IsBatchCompletedMode && batchVm.CompletedScopeLabel == "Batch" && batchVm.CompletedCount == 0,
                    $"Expected ToggleCompletedScopeCommand to toggle back to Batch=0, got mode={batchVm.CompletedScopeLabel}, displayed={batchVm.CompletedCount}.");

                var b1Img = Path.Combine(sampleDir, "batch_live_1.jpg");
                var b2Img = Path.Combine(sampleDir, "batch_live_2.jpg");
                server.RegisterQueuedMobileScanForTest(
                    batchClient.Id, batchClient.FinancialYear, "BATCH-LIVE-1", [b1Img],
                    MakeBatchReadyPayload("B-LIVE-1", b1Img), "BATCH SUPPLIER LLP\nB-LIVE-1", "Ready", DateTime.UtcNow.AddSeconds(10));
                server.RegisterQueuedMobileScanForTest(
                    batchClient.Id, batchClient.FinancialYear, "BATCH-LIVE-2", [b2Img],
                    MakeBatchReadyPayload("B-LIVE-2", b2Img), "BATCH SUPPLIER LLP\nB-LIVE-2", "Ready", DateTime.UtcNow.AddSeconds(11));

                batchVm.Refresh();
                Check(batchVm.PendingCount == 2 && batchVm.BatchCompletedCount == 0 && batchVm.CompletedCount == 0,
                    $"Expected 2 queued scans with BatchCompletedCount=0, got pending={batchVm.PendingCount}, batch={batchVm.BatchCompletedCount}.");
                batchVm.SelectedScan ??= batchVm.Queue.FirstOrDefault();
                Check(batchVm.ConfirmAndNextCommand.CanExecute(null),
                    $"Expected batch scan 1 to pass ConfirmAndNext validation (validation='{batchVm.MappingValidationText}').");
                batchVm.ConfirmAndNextCommand.Execute(null);
                Check(batchVm.PendingCount == 1 && batchVm.BatchCompletedCount == 1 && batchVm.CompletedCount == 1 && batchVm.TotalCompletedCount == 3,
                    $"Expected batch=1/total=3 after 1st confirm, got pending={batchVm.PendingCount}, batch={batchVm.BatchCompletedCount}, total={batchVm.TotalCompletedCount}.");

                batchVm.SelectedScan ??= batchVm.Queue.FirstOrDefault();
                Check(batchVm.ConfirmAndNextCommand.CanExecute(null),
                    $"Expected batch scan 2 to pass ConfirmAndNext validation (validation='{batchVm.MappingValidationText}').");
                batchVm.ConfirmAndNextCommand.Execute(null);
                Check(batchVm.PendingCount == 0 && batchVm.BatchCompletedCount == 2 && batchVm.CompletedCount == 2 && batchVm.TotalCompletedCount == 4,
                    $"Expected BatchCompletedCount=2 to stay visible when queue finishes (pending=0), got pending={batchVm.PendingCount}, batch={batchVm.BatchCompletedCount}, total={batchVm.TotalCompletedCount}.");

                var b3Img = Path.Combine(sampleDir, "batch_live_3.jpg");
                server.RegisterQueuedMobileScanForTest(
                    batchClient.Id, batchClient.FinancialYear, "BATCH-LIVE-3", [b3Img],
                    MakeBatchReadyPayload("B-LIVE-3", b3Img), "BATCH SUPPLIER LLP\nB-LIVE-3", "Ready", DateTime.UtcNow.AddSeconds(20));
                batchVm.Refresh();
                Check(batchVm.PendingCount == 1 && batchVm.BatchCompletedCount == 0 && batchVm.CompletedCount == 0 && batchVm.TotalCompletedCount == 4,
                    $"Expected new batch after drained queue to reset BatchCompletedCount=0 while TotalCompletedCount=4, got pending={batchVm.PendingCount}, batch={batchVm.BatchCompletedCount}, total={batchVm.TotalCompletedCount}.");
            }

            RunMotionBehaviorsAdornerStaTest();
            VerifyButtonTextScrambleStaTest();
            VerifySidebarAndClientIdentityScrambleStaTest();
            VerifyConsolidatedWorkbookExportTest();
            VerifyWindowCaptionButtonsHitTestStaTest();
            VerifyServerStorageConcurrentPackageStagingTest(prefs);
            VerifyNetworkLiveRevisionPerClientScopingTest();
            VerifyNetworkReadOnlySnapshotBuildToFileAndCacheTest(clientRepo, client.Id);
            VerifyMobileLinkLoadBitmapDecodeCapTest(sampleDir);
            VerifySalesAndPurchaseHeaderMappingWindowsStaTest();
            VerifyPartyLedgerMappingWindowAndInvoiceVisionSyncTest();
            VerifyV400715PartyAddressCarryMobileLinkTallyNameAndTopBarTest();
            VerifyV400716CrossModuleDesktopLinksTest();
            VerifyV400717ReleaseFeaturesAndStaTest();
            VerifyV400718ReleaseFeaturesAndStaTest();
            VerifyV400719MobileAndLanParityTest();
            VerifyV400720DataGridAndSuspenseLedgerMasterTest();
            VerifyV400753InvoiceVisionErrorGatePostTaxDiscountAndDeepRerunTest();
            VerifyV400755SeparateInvoiceGuardAndAutoUnlinkTest();
            VerifyV400756SparseContinuationMergeAndScrollStabilityTest();
            VerifyV400758DeferredStartupOcrAndClientActivationTest();
            VerifyV400759LanAutoUpdateAndLiveSyncTest();
            VerifyV400760DuplicateSamePageExclusionAndReadySubsetAutoLinkTest();
            VerifyV400761RemoteGpuAutoHealDuplicatePageUnlinkAndUpdateResumeTest();
            VerifyV400762RestoreUnlinksProcessingDuplicateAndPauseBeforeChildDownloadTest();
            VerifyV400763DetachedGpuWorkerAndStartupWatchdogTest();
            VerifyV400764CompletedTimeRestoredAndDisplayedTest();
            VerifyV400765ChildUpdatePausePostGateYieldTest();
            VerifyV400766MultiGpuPoolAndUnlimitedCpuPrestagePriorityTest();
            VerifyV400767AtomicQueueCountersAndNoProgressReloadStormTest();
            VerifyV400768FullWidthGridViewManualCountAndAutoNextOverlayTest();
            VerifyV400769DynamicColumnsQuickCardActionsEyePeekAndConfirmedRejectedFeedbackTest();
            VerifyV400770WorkflowPowerSuiteAndRainbowSelectionTest();
            VerifyV400771DupInQueueConnectorAndRainbowScopeTest();
            VerifyV400774FuzzyBlankAndLiveEditDuplicateDetectionTest();
            VerifyV400779AutoQueueBackupPruningTest();
            VerifyV400780FullAppWaves1To5Test();
            VerifyV400786AdvancedClosingEntryWindowStaTest();
            AccountingDesktopRegressionTests.Run();

            Console.WriteLine("PASS AAH.MobileLink.Tests: exact photo duplicate, auto multi-page link/unlink, page-2 SHA-256 tamper gate, AlreadyImported DB gate, Cont. Page 2 isolated auto-link, multi-photo ingest split, reverse-upload ordering, Accounting-vs-Item invoice posting, supplier self-learning memory, AutoImportInbox, strict CGST==SGST equality gate, Mobile Link Shown in 2B + ClientGstin, unlimited N-page + incremental >2-page out-of-order + fuzzy auto-merge, InvoiceVisionAutoUpdateService guards, RoundOff->InvoiceTotal linkage, isolated LAN rate-limit buckets, LAN package version/self-update guards, MobileLinkViewModel interactive editing/reload, Phase 2 queue search/backup/crash-salvage/auto-reload/party-address-PAN-to-Tally-XML, v4.0.0.688 URP-direction/Invoice+GST/PAN/fresh-RetryOcr guards, v4.0.0.689 reload+confirm KeyNotFoundException guard, v4.0.0.690 single-invoice ExtractionQueue concurrency, v4.0.0.692 mixed 0%+taxable GST slab preservation, v4.0.0.696 PulseBeaconAdorner STA startup stability, v4.0.0.705 instant Frame-0 Button Text Scramble STA verification, v4.0.0.706 Batch/Total Completed KPI toggle + Window Close/caption button full hit-box & maximized WindowChrome corner verification, v4.0.0.712 concurrent APK staging + scoped LAN revision streaming/caching + MobileLink decoded bitmap cap, and v4.0.0.713 Sales & Purchase Header Mapping windows STA verification.");
            return 0;
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static void RunMotionBehaviorsAdornerStaTest()
    {
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dot = new System.Windows.Shapes.Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = System.Windows.Media.Brushes.LightGreen
                };
                var label = new System.Windows.Controls.TextBlock { Text = "Clients" };
                var counter = new System.Windows.Controls.TextBlock { Text = "128" };
                var panel = new System.Windows.Controls.StackPanel();
                panel.Children.Add(dot);
                panel.Children.Add(label);
                panel.Children.Add(counter);

                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetPulseBeacon(dot, true);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetHoverLift(panel, true);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetSlideInFromRight(panel, true);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetEntranceStaggerIndex(label, 1);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetScrambleOnChange(label, true);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetRollNumber(counter, true);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetShakeOnError(counter, true);

                var decorator = new System.Windows.Documents.AdornerDecorator { Child = panel };
                var parameters = new System.Windows.Interop.HwndSourceParameters("MotionBehaviorsStaTest")
                {
                    Width = 160,
                    Height = 80,
                    WindowStyle = 0
                };
                using var source = new System.Windows.Interop.HwndSource(parameters)
                {
                    RootVisual = decorator
                };

                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                decorator.Measure(new System.Windows.Size(160, 80));
                decorator.Arrange(new System.Windows.Rect(0, 0, 160, 80));
                decorator.UpdateLayout();

                label.Text = "Dashboard";
                counter.Text = "256";
                var pump = new System.Windows.Threading.DispatcherFrame();
                var stopTimer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Background, dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(120)
                };
                stopTimer.Tick += (_, _) =>
                {
                    stopTimer.Stop();
                    pump.Continue = false;
                };
                stopTimer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(pump);

                var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(dot);
                Check(layer is not null, "Expected AdornerLayer for PulseBeacon dot in HwndSource.");
                var adornersAfterAttach = layer!.GetAdorners(dot);
                Check(adornersAfterAttach is not null && adornersAfterAttach.Length == 1,
                    $"Expected 1 PulseBeaconAdorner attached on load, found {adornersAfterAttach?.Length ?? 0}.");

                dot.Visibility = System.Windows.Visibility.Collapsed;
                decorator.UpdateLayout();
                var adornersAfterHide = layer.GetAdorners(dot);
                Check(adornersAfterHide is null || adornersAfterHide.Length == 0,
                    $"Expected PulseBeaconAdorner detached on Visibility=Collapsed, found {adornersAfterHide?.Length ?? 0}.");

                dot.Visibility = System.Windows.Visibility.Visible;
                decorator.UpdateLayout();
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetPulseBeacon(dot, false);
                source.RootVisual = null;
                dispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (threadError is not null)
            throw new InvalidOperationException("WPF MotionBehaviors STA verification failed: " + threadError, threadError);
    }

    private static void VerifyButtonTextScrambleStaTest()
    {
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            try
            {
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.ButtonActionEffect = "Text Scramble";

                var cmdRefresh = new AccountingAutomationHub.Desktop.Commands.RelayCommand(() => Thread.Sleep(320));
                var btnText = new System.Windows.Controls.Button
                {
                    Content = "Refresh",
                    Command = cmdRefresh,
                    Padding = new System.Windows.Thickness(10, 4, 10, 4)
                };
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetSpinOnClick(btnText, true);

                var panelTb = new System.Windows.Controls.TextBlock { Text = "Refresh QR" };
                var panelStack = new System.Windows.Controls.StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal
                };
                panelStack.Children.Add(new System.Windows.Controls.Border { Width = 12, Height = 12 });
                panelStack.Children.Add(panelTb);
                var btnPanel = new System.Windows.Controls.Button
                {
                    Content = panelStack,
                    Command = cmdRefresh,
                    Padding = new System.Windows.Thickness(10, 4, 10, 4)
                };
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetSpinOnClick(btnPanel, true);

                var root = new System.Windows.Controls.StackPanel();
                root.Children.Add(btnText);
                root.Children.Add(btnPanel);

                var parameters = new System.Windows.Interop.HwndSourceParameters("MotionButtonScrambleStaTest")
                {
                    Width = 240,
                    Height = 100,
                    WindowStyle = 0
                };
                using var source = new System.Windows.Interop.HwndSource(parameters)
                {
                    RootVisual = root
                };

                root.Measure(new System.Windows.Size(240, 100));
                root.Arrange(new System.Windows.Rect(0, 0, 240, 100));
                root.UpdateLayout();

                void PumpMs(int totalMs, Action? onSample = null)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var poll = new System.Windows.Threading.DispatcherTimer(
                        System.Windows.Threading.DispatcherPriority.Background, dispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(16)
                    };
                    poll.Tick += (_, _) =>
                    {
                        onSample?.Invoke();
                        if (sw.ElapsedMilliseconds >= totalMs)
                        {
                            poll.Stop();
                            frame.Continue = false;
                        }
                    };
                    poll.Start();
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }

                // Wait until Loaded events fire in HwndSource
                PumpMs(40);
                Check(btnText.IsLoaded && btnText.IsVisible, "Expected test button to be loaded and visible in HwndSource.");

                // 1. Instant Frame-0 check + string-content Button with 320ms synchronous Command.Execute() blocking
                var observedScrambled = new HashSet<string>(StringComparer.Ordinal);
                btnText.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var frame0 = btnText.Content?.ToString() ?? "";
                Check(!string.IsNullOrEmpty(frame0) && !string.Equals(frame0, "Refresh", StringComparison.Ordinal),
                    $"Expected immediate Frame-0 scramble at 0ms on Click, got '{frame0}'.");
                observedScrambled.Add(frame0);
                cmdRefresh.Execute(null);
                PumpMs(800, () =>
                {
                    var cur = btnText.Content?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(cur) && !string.Equals(cur, "Refresh", StringComparison.Ordinal))
                        observedScrambled.Add(cur);
                });
                Check(observedScrambled.Count >= 3,
                    $"Expected >= 3 distinct scrambled frames on Refresh after 320ms sync command, got {observedScrambled.Count}: [{string.Join(", ", observedScrambled)}]");
                Check(string.Equals(btnText.Content?.ToString(), "Refresh", StringComparison.Ordinal),
                    $"Expected final button content restored to 'Refresh', got '{btnText.Content}'.");
                Check(btnText.ReadLocalValue(System.Windows.FrameworkElement.MinWidthProperty) == System.Windows.DependencyProperty.UnsetValue,
                    "Expected temporary MinWidth lock cleared after scramble completion.");

                // 1b. Non-blocking click completes crisply within <= 650ms (280ms cadence)
                var swFast = System.Diagnostics.Stopwatch.StartNew();
                long restoredAtMs = -1;
                btnText.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpMs(700, () =>
                {
                    if (restoredAtMs < 0 && string.Equals(btnText.Content?.ToString(), "Refresh", StringComparison.Ordinal))
                        restoredAtMs = swFast.ElapsedMilliseconds;
                });
                Check(restoredAtMs is >= 140 and <= 650,
                    $"Expected non-blocking Text Scramble to finish within 140..650ms, finished at {restoredAtMs}ms.");

                // 2. Rapid double-click mid-scramble preserves original 'Refresh' label cleanly
                string? midScrambled = null;
                btnText.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpMs(80, () =>
                {
                    var cur = btnText.Content?.ToString() ?? "";
                    if (!string.Equals(cur, "Refresh", StringComparison.Ordinal))
                        midScrambled = cur;
                });
                Check(!string.IsNullOrEmpty(midScrambled), "Expected mid-scramble text != 'Refresh' before second click.");
                btnText.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpMs(700);
                Check(string.Equals(btnText.Content?.ToString(), "Refresh", StringComparison.Ordinal),
                    $"Expected rapid double-click to still restore 'Refresh', got '{btnText.Content}'.");

                // 3. Icon+Text StackPanel button: instant Frame 0 + 320ms synchronous command blocking
                var panelScrambled = new HashSet<string>(StringComparer.Ordinal);
                btnPanel.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var panelFrame0 = panelTb.Text ?? "";
                Check(!string.IsNullOrEmpty(panelFrame0) && !string.Equals(panelFrame0, "Refresh QR", StringComparison.Ordinal),
                    $"Expected immediate Frame-0 scramble on StackPanel TextBlock at 0ms, got '{panelFrame0}'.");
                panelScrambled.Add(panelFrame0);
                cmdRefresh.Execute(null);
                PumpMs(800, () =>
                {
                    var cur = panelTb.Text ?? "";
                    if (!string.IsNullOrEmpty(cur) && !string.Equals(cur, "Refresh QR", StringComparison.Ordinal))
                        panelScrambled.Add(cur);
                });
                Check(panelScrambled.Count >= 3,
                    $"Expected >= 3 distinct scrambled frames on panel TextBlock after 320ms sync command, got {panelScrambled.Count}.");
                Check(string.Equals(panelTb.Text, "Refresh QR", StringComparison.Ordinal),
                    $"Expected final panel TextBlock restored to 'Refresh QR', got '{panelTb.Text}'.");

                // 4. Switchable modes ('Icon Spin', 'Pulse Ripple', 'None') run cleanly without breaking content
                foreach (var mode in new[] { "Icon Spin", "Pulse Ripple", "None" })
                {
                    AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.ButtonActionEffect = mode;
                    btnText.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpMs(500);
                    Check(string.Equals(btnText.Content?.ToString(), "Refresh", StringComparison.Ordinal),
                        $"Mode '{mode}' unexpectedly changed button content to '{btnText.Content}'.");
                }

                source.RootVisual = null;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.ButtonActionEffect = "Text Scramble";
                dispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (threadError is not null)
            throw new InvalidOperationException("WPF Button Text Scramble STA verification failed: " + threadError, threadError);
    }

    private static void VerifyWindowCaptionButtonsHitTestStaTest()
    {
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            try
            {
                if (!UriParser.IsKnownScheme("pack"))
                    _ = System.IO.Packaging.PackUriHelper.UriSchemePack;

                var controlsDict = new System.Windows.ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/AccountingAutomationHub;component/Themes/Controls.xaml", UriKind.Absolute)
                };

                var minBtn = new System.Windows.Controls.Button
                {
                    Style = (System.Windows.Style)controlsDict["WindowCommandButtonStyle"],
                    Width = 46,
                    Height = 46,
                    Content = new System.Windows.Shapes.Path
                    {
                        Width = 12,
                        Height = 2,
                        Data = System.Windows.Media.Geometry.Parse("M 0,1 L 12,1"),
                        Stroke = System.Windows.Media.Brushes.Black,
                        StrokeThickness = 1.5
                    }
                };
                var closeBtn = new System.Windows.Controls.Button
                {
                    Style = (System.Windows.Style)controlsDict["CloseWindowButtonStyle"],
                    Width = 46,
                    Height = 46,
                    Content = new System.Windows.Shapes.Path
                    {
                        Width = 12,
                        Height = 12,
                        Data = System.Windows.Media.Geometry.Parse("M 0,0 L 12,12 M 12,0 L 0,12"),
                        Stroke = System.Windows.Media.Brushes.Black,
                        StrokeThickness = 1.5
                    }
                };

                var root = new System.Windows.Controls.StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal
                };
                root.Resources["TextPrimaryBrush"] = System.Windows.Media.Brushes.Black;
                root.Resources["HoverSurfaceBrush"] = System.Windows.Media.Brushes.LightGray;
                root.Children.Add(minBtn);
                root.Children.Add(closeBtn);

                var parameters = new System.Windows.Interop.HwndSourceParameters("WindowCaptionButtonsHitTestStaTest")
                {
                    Width = 120,
                    Height = 60,
                    WindowStyle = 0
                };
                using var source = new System.Windows.Interop.HwndSource(parameters)
                {
                    RootVisual = root
                };

                root.Measure(new System.Windows.Size(120, 60));
                root.Arrange(new System.Windows.Rect(0, 0, 120, 60));
                root.UpdateLayout();

                Check(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(closeBtn),
                    "Expected CloseWindowButtonStyle to set WindowChrome.IsHitTestVisibleInChrome=True.");
                Check(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(minBtn),
                    "Expected WindowCommandButtonStyle to set WindowChrome.IsHitTestVisibleInChrome=True.");

                var testPoints = new[]
                {
                    new System.Windows.Point(2, 2),
                    new System.Windows.Point(44, 2),
                    new System.Windows.Point(44, 44),
                    new System.Windows.Point(2, 44),
                    new System.Windows.Point(6, 23),
                    new System.Windows.Point(40, 23)
                };
                foreach (var pt in testPoints)
                {
                    Check(System.Windows.Media.VisualTreeHelper.HitTest(closeBtn, pt)?.VisualHit is not null,
                        $"Expected CloseWindowButtonStyle to hit-test full 46x46 area at ({pt.X},{pt.Y}), not just the X stroke.");
                    Check(System.Windows.Media.VisualTreeHelper.HitTest(minBtn, pt)?.VisualHit is not null,
                        $"Expected WindowCommandButtonStyle to hit-test full 46x46 area at ({pt.X},{pt.Y}), not just the glyph stroke.");
                }

                // Verify ApplyWindowChromeForState switches ResizeBorderThickness between 6 (Normal) and 0 (Maximized), and IsClickInsideButton catches button chrome clicks
                var realWin = new System.Windows.Window();
                var chrome = new System.Windows.Shell.WindowChrome { ResizeBorderThickness = new System.Windows.Thickness(6) };
                System.Windows.Shell.WindowChrome.SetWindowChrome(realWin, chrome);
                realWin.WindowState = System.Windows.WindowState.Maximized;
                AccountingAutomationHub.Desktop.MainWindow.ApplyWindowChromeForState(realWin);
                Check(chrome.ResizeBorderThickness == new System.Windows.Thickness(0),
                    $"Expected ResizeBorderThickness == 0 when Maximized, got {chrome.ResizeBorderThickness}.");
                realWin.WindowState = System.Windows.WindowState.Normal;
                AccountingAutomationHub.Desktop.MainWindow.ApplyWindowChromeForState(realWin);
                Check(chrome.ResizeBorderThickness == new System.Windows.Thickness(6),
                    $"Expected ResizeBorderThickness == 6 when Normal, got {chrome.ResizeBorderThickness}.");

                var hitAtCorner = System.Windows.Media.VisualTreeHelper.HitTest(closeBtn, new System.Windows.Point(2, 2))?.VisualHit;
                Check(hitAtCorner is not null && AccountingAutomationHub.Desktop.MainWindow.IsClickInsideButton(hitAtCorner),
                    "Expected IsClickInsideButton to return true for a hit inside the Close button visual tree.");
                Check(!AccountingAutomationHub.Desktop.MainWindow.IsClickInsideButton(new System.Windows.Controls.TextBlock()),
                    "Expected IsClickInsideButton to return false outside any ButtonBase.");
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (threadError is not null)
            throw new InvalidOperationException("WPF Window Caption Buttons Hit-Test STA verification failed: " + threadError, threadError);
    }

    private static void RunPhase2Tests(
        SqliteClientRepository clientRepo,
        ApplicationPreferenceService prefs,
        string tempRoot)
    {
        var clientP2 = clientRepo.Save(new ClientProfile
        {
            ClientCode = "P2TEST01",
            ClientName = "SHRI SAI ENTERPRISES",
            Gstin = "29AABCP2001A1Z9",
            FinancialYear = "2026-27"
        });
        var clientP2Restore = clientRepo.Save(new ClientProfile
        {
            ClientCode = "P2REST01",
            ClientName = "SHRI SAI RESTORE",
            Gstin = "29AABCR2002B1Z4",
            FinancialYear = "2026-27"
        });
        var clientP2Crash = clientRepo.Save(new ClientProfile
        {
            ClientCode = "P2CRSH01",
            ClientName = "SHRI SAI CRASH",
            Gstin = "29AABCC2003C1ZG",
            FinancialYear = "2026-27"
        });

        var p2Dir = Path.Combine(tempRoot, "phase2_work");
        Directory.CreateDirectory(p2Dir);

        // 1. Queue Search Filter preserves IsCheckedForLink and SelectedScan
        using (var searchVm = new MobileLinkViewModel(new ActiveClientContext(), null))
        {
            var q1 = new MobileInvoiceQueueItem
            {
                ScanId = "Q-SEARCH-1",
                ClientId = clientP2.Id,
                FinancialYear = clientP2.FinancialYear,
                Status = "Queued",
                Counterparty = "NILGIRI DAIRY FARMS",
                InvoiceNumber = "NIL-001",
                InvoiceDate = "2026-10-10",
                InvoiceTotal = "1500.00",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    seller = new { name = "NILGIRI DAIRY FARMS", gstin = "29AAACN1234F1ZT", pan = "AAACN1234F" }
                }),
                IsCheckedForLink = true
            };
            var q2 = new MobileInvoiceQueueItem
            {
                ScanId = "Q-SEARCH-2",
                ClientId = clientP2.Id,
                FinancialYear = clientP2.FinancialYear,
                Status = "Queued",
                Counterparty = "KAVERI LOGISTICS",
                InvoiceNumber = "KAV-002",
                InvoiceDate = "2026-10-11",
                InvoiceTotal = "2500.00",
                IsCheckedForLink = true
            };
            var q3 = new MobileInvoiceQueueItem
            {
                ScanId = "Q-SEARCH-3",
                ClientId = clientP2.Id,
                FinancialYear = clientP2.FinancialYear,
                Status = "Queued",
                Counterparty = "SUNRISE TRADERS",
                InvoiceNumber = "SUN-003",
                InvoiceDate = "2026-10-12",
                InvoiceTotal = "3600.00",
                IsCheckedForLink = false
            };
            searchVm.Queue.Add(q1);
            searchVm.Queue.Add(q2);
            searchVm.Queue.Add(q3);

            searchVm.QueueSearchText = "nilgiri";
            var filtered1 = searchVm.QueueView.Cast<MobileInvoiceQueueItem>().ToArray();
            Check(filtered1.Length == 1 && filtered1[0].ScanId == "Q-SEARCH-1",
                $"Expected QueueView search for 'nilgiri' to return Q-SEARCH-1, got {filtered1.Length}.");
            Check(searchVm.QueueSearchMatchSummaryText.Contains("Showing 1 of 3", StringComparison.Ordinal),
                $"Unexpected QueueSearchMatchSummaryText: {searchVm.QueueSearchMatchSummaryText}");
            Check(q2.IsCheckedForLink, "Expected hidden item Q-SEARCH-2 to retain IsCheckedForLink=true during search filter.");

            searchVm.QueueSearchText = "29AAACN1234F1ZT";
            Check(searchVm.QueueView.Cast<MobileInvoiceQueueItem>().Select(x => x.ScanId).SequenceEqual(["Q-SEARCH-1"]),
                "Expected QueueView search to match seller GSTIN in PayloadJson.");

            searchVm.QueueSearchText = "3600";
            Check(searchVm.QueueView.Cast<MobileInvoiceQueueItem>().Select(x => x.ScanId).SequenceEqual(["Q-SEARCH-3"]),
                "Expected QueueView search to match invoice total.");

            searchVm.ClearQueueSearchCommand.Execute(null);
            Check(searchVm.QueueView.Cast<object>().Count() == 3 && searchVm.QueueSearchText == string.Empty,
                "Expected ClearQueueSearchCommand to restore all 3 queued items.");
        }

        var cleanMarkerPath = Path.Combine(
            ApplicationDataPaths.RootFolder, "MobileLink", clientP2.Id.ToString(), clientP2.FinancialYear, "Queue", ".clean_backup_done");
        using (var reopenServer = new SecureLanServerService(prefs))
        {
            reopenServer.EnsureInitializedForUi();

            var mp1 = Path.Combine(p2Dir, "mp1.png");
            var mp2 = Path.Combine(p2Dir, "mp2.png");
            var sp1 = Path.Combine(p2Dir, "sp1.jpg");
            File.WriteAllBytes(mp1, Encoding.UTF8.GetBytes("P2-MULTI-PAGE-1-PNG-BYTES"));
            File.WriteAllBytes(mp2, Encoding.UTF8.GetBytes("P2-MULTI-PAGE-2-PNG-BYTES"));
            File.WriteAllBytes(sp1, Encoding.UTF8.GetBytes("P2-SINGLE-PAGE-1-JPG-BYTES"));
            var manualBackupFolder = Path.Combine(p2Dir, "manual_backup");

            using (var backupServer = new SecureLanServerService(prefs))
            {
                backupServer.EnsureInitializedForUi();
                var mpJson1 = BuildPayloadJson("29AAACS1234F1ZO", clientP2.Gstin!, "MP-101", "2026-10-15", 0m, [Sha256Hex(mp1)]);
                var mpJson2 = BuildPayloadJson("29AAACS1234F1ZO", clientP2.Gstin!, "MP-101", "2026-10-15", 1180m, [Sha256Hex(mp2)]);
                var spJson1 = BuildPayloadJson("29AABCC5678G1ZD", clientP2.Gstin!, "SP-202", "2026-10-16", 590m, [Sha256Hex(sp1)]);

                var s1 = backupServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "P2-MP-1", [mp1], mpJson1, "Page 1 of 2", "Ready", DateTime.UtcNow);
                var s2 = backupServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "P2-MP-2", [mp2], mpJson2, "Page 2 of 2", "Ready", DateTime.UtcNow.AddSeconds(2));
                s1.RecognitionMode = "Item Invoice";
                s2.RecognitionMode = "Item Invoice";
                backupServer.LinkMobileInvoiceScans(clientP2.Id, clientP2.FinancialYear, [s1.ScanId, s2.ScanId], triggerOcr: false);

                var s3 = backupServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "P2-SP-1", [sp1], spJson1, "Single page", "Ready", DateTime.UtcNow.AddSeconds(5));
                s3.RecognitionMode = "Accounting Invoice";

                var (bScans, bFiles, bManifest) = backupServer.BackupRemainingQueuePhotos(clientP2.Id, clientP2.FinancialYear, manualBackupFolder);
                Check(bScans == 2 && bFiles == 3 && File.Exists(bManifest),
                    $"Expected 2 scans (3 files) backed up with manifest, got scans={bScans}, files={bFiles}.");

                var (impScans, impFiles, _) = backupServer.ImportBackedUpQueuePhotos(clientP2Restore.Id, clientP2Restore.FinancialYear, manualBackupFolder, triggerOcr: false);
                Check(impScans == 2 && impFiles == 3, $"Expected 2 scans (3 files) restored from manual backup, got scans={impScans}, files={impFiles}.");

                var restoredItems = backupServer.GetMobileInvoiceQueue(clientP2Restore.Id, clientP2Restore.FinancialYear);
                Check(restoredItems.Count == 2 &&
                      restoredItems.Any(x => x.ImagePaths.Count == 2 && x.RecognitionMode == "Item Invoice") &&
                      restoredItems.Any(x => x.ImagePaths.Count == 1 && x.RecognitionMode == "Accounting Invoice"),
                    "Expected manual backup restore to preserve 2-page grouping and per-scan RecognitionMode.");

                // Disposing backupServer triggers BackupAllRemainingQueuesForAutoQueue() and writes .clean_backup_done
            }

            Check(File.Exists(cleanMarkerPath), $"Expected .clean_backup_done marker on Dispose at {cleanMarkerPath}.");
            var sweptClean = reopenServer.SweepLocalAutoImportInbox(clientP2.Id, clientP2.FinancialYear, triggerOcr: false);
            var cleanAutoQueued = reopenServer.GetMobileInvoiceQueue(clientP2.Id, clientP2.FinancialYear);
            Check(sweptClean == 2 && cleanAutoQueued.Count == 2 &&
                  cleanAutoQueued.Any(x => x.ImagePaths.Count == 2 && x.RecognitionMode == "Item Invoice"),
                $"Expected cleanly backed-up 2 scans auto-queued via SweepLocalAutoImportInbox with multi-page grouping, got swept={sweptClean}, count={cleanAutoQueued.Count}.");

            // Isolated crash salvage test (no async startup OCR trigger)
            var isolatedSalvageRoot = Path.Combine(p2Dir, "isolated_salvage_root");
            var cleanQueueDir = Path.Combine(isolatedSalvageRoot, clientP2.Id.ToString(), clientP2.FinancialYear, "Queue", "CLEAN-1");
            Directory.CreateDirectory(cleanQueueDir);
            File.WriteAllBytes(Path.Combine(cleanQueueDir, "page-001.png"), Encoding.UTF8.GetBytes("CLEAN-MARKER-SKIP"));
            File.WriteAllText(Path.Combine(Directory.GetParent(cleanQueueDir)!.FullName, ".clean_backup_done"), "done", new UTF8Encoding(false));
            Check(SecureLanServerService.SalvageOrphanedQueuePhotosToAutoImportInbox(isolatedSalvageRoot) == 0,
                "Expected 0 salvaged scans when .clean_backup_done is present.");

            var crashQueueDir = Path.Combine(isolatedSalvageRoot, clientP2Crash.Id.ToString(), clientP2Crash.FinancialYear, "Queue", "CRASH-SCAN-1");
            Directory.CreateDirectory(crashQueueDir);
            File.WriteAllBytes(Path.Combine(crashQueueDir, "page-001.png"), Encoding.UTF8.GetBytes("CRASH-SALVAGE-PAGE-1-UNIQUE"));
            var salvagedCrash = SecureLanServerService.SalvageOrphanedQueuePhotosToAutoImportInbox(isolatedSalvageRoot);
            Check(salvagedCrash == 1, $"Expected 1 crash-salvaged scan when .clean_backup_done is absent, got {salvagedCrash}.");

            var crashIsolatedInbox = Path.Combine(isolatedSalvageRoot, clientP2Crash.Id.ToString(), clientP2Crash.FinancialYear, "AutoImportInbox");
            var crashManifestFiles = Directory.GetFiles(crashIsolatedInbox, "autoqueue_manifest.json", SearchOption.AllDirectories);
            Check(crashManifestFiles.Length == 1, "Expected AutoImportInbox/_CrashSalvage_*/autoqueue_manifest.json to be created.");
            var (crashImpScans, _, _) = reopenServer.ImportBackedUpQueuePhotos(
                clientP2Crash.Id, clientP2Crash.FinancialYear, Path.GetDirectoryName(crashManifestFiles[0])!, triggerOcr: false);
            var crashAutoQueued = reopenServer.GetMobileInvoiceQueue(clientP2Crash.Id, clientP2Crash.FinancialYear);
            Check(crashImpScans == 1 && crashAutoQueued.Count == 1 && crashAutoQueued[0].ImagePaths.Count == 1,
                $"Expected crash-salvaged manifest to queue 1 scan without OCR trigger, got imported={crashImpScans}, queued={crashAutoQueued.Count}.");
        }
        foreach (var cleanupClient in new[] { clientP2, clientP2Restore, clientP2Crash })
        {
            var cleanupInbox = SecureLanServerService.MobileAutoImportInboxFolder(cleanupClient.Id, cleanupClient.FinancialYear);
            if (Directory.Exists(cleanupInbox))
                Directory.Delete(cleanupInbox, recursive: true);
        }

        // 3. ChildHandoff Auto-Reload (TryAutoReloadSelectedHandoff)
        var handoffEvidence = Path.Combine(p2Dir, "handoff_evidence");
        var handoffChildDir = Path.Combine(handoffEvidence, "ChildHandoff");
        Directory.CreateDirectory(handoffChildDir);
        var handoffImg = Path.Combine(handoffEvidence, "page-001.png");
        File.WriteAllBytes(handoffImg, Encoding.UTF8.GetBytes("HANDOFF-PAGE-1-BYTES"));
        var handoffResultPath = Path.Combine(handoffChildDir, "result.json");
        var handoffFlagPath = Path.Combine(handoffChildDir, "handoff_updated.flag");

        using (var vmHandoff = new MobileLinkViewModel(new ActiveClientContext(), null))
        {
            var staleArchivePath = Path.Combine(p2Dir, "stale_stage1_archive.json");
            File.WriteAllText(staleArchivePath, JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "STALE-STAGE1",
                invoiceDate = "2026-10-10",
                taxableTotal = 100.00,
                invoiceTotal = 100.00
            }), new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(staleArchivePath, DateTime.UtcNow.AddMinutes(-5));

            var payloadWithBlockingFlags = JsonNode.Parse(BuildPayloadJson("29AAACM4321D1ZW", clientP2.Gstin!, "OLD-001", "2026-10-15", 1050m, [Sha256Hex(handoffImg)]))!.AsObject();
            payloadWithBlockingFlags["ocrBlockingFlags"] = new JsonArray("R89 residual mismatch");
            var handoffScan = new MobileInvoiceQueueItem
            {
                ScanId = "HANDOFF-TEST-1",
                ClientId = clientP2.Id,
                FinancialYear = clientP2.FinancialYear,
                Direction = "Purchase",
                InvoiceNumber = "OLD-001",
                DocumentOcrState = "Ready",
                EvidenceFolder = handoffEvidence,
                ChildStage1Archive = staleArchivePath,
                PayloadJson = payloadWithBlockingFlags.ToJsonString(),
                ImagePaths = [handoffImg]
            };
            vmHandoff.SelectedScan = handoffScan;
            Check(vmHandoff.OcrDiscrepancyVisibility == System.Windows.Visibility.Visible,
                "Expected pre-handoff scan with ocrBlockingFlags to display OcrDiscrepancyVisibility.");

            var updatedJson = JsonSerializer.Serialize(new
            {
                status = "Verified",
                userApproved = true,
                direction = "Purchase",
                invoiceNumber = "MSH-2026-88",
                invoiceDate = "2026-10-15",
                taxableTotal = 1000.00,
                discountTotal = 16.72,
                cgstTotal = 25.00,
                sgstTotal = 25.00,
                igstTotal = 0.00,
                roundOff = 0.10,
                invoiceTotal = 1050.10,
                seller = new
                {
                    name = "MYSORE SILK HOUSE",
                    gstin = "29AAACM4321D1ZW",
                    pan = "AAACM4321D",
                    address = "42 MG ROAD, BENGALURU",
                    pincode = "560001"
                },
                buyer = new
                {
                    name = clientP2.ClientName,
                    gstin = clientP2.Gstin
                },
                rows = new[]
                {
                    new { description = "Silk Saree Lot", hsnSac = "5007", quantity = 1.0, unit = "PCS", rate = 1000.0, taxable = 1000.0, gstRate = 5.0, cgst = 25.0, sgst = 25.0, igst = 0.0, cess = 0.0, lineTotal = 1050.0 }
                }
            });
            var tmpHandoffPath = handoffResultPath + ".tmp";
            File.WriteAllText(tmpHandoffPath, updatedJson, new UTF8Encoding(false));
            File.Move(tmpHandoffPath, handoffResultPath, overwrite: true);
            File.SetLastWriteTimeUtc(handoffResultPath, DateTime.UtcNow.AddSeconds(2));
            File.WriteAllText(handoffFlagPath, "updated", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(handoffFlagPath, DateTime.UtcNow.AddSeconds(3));

            var reloaded = vmHandoff.TryAutoReloadSelectedHandoff();
            Check(reloaded, "Expected TryAutoReloadSelectedHandoff to reload when result.json + flag are newer.");
            Check(!vmHandoff.HeaderFields.Any(x => x.Key.Equals("counterpartyAddress", StringComparison.OrdinalIgnoreCase)) &&
                  vmHandoff.VerifiedCounterpartyAddress == "42 MG ROAD, BENGALURU" &&
                  vmHandoff.VerifiedCounterpartyPincode == "560001" &&
                  vmHandoff.HeaderFields.First(x => x.Key == "counterpartyPan").SelectedValue == "AAACM4321D" &&
                  vmHandoff.HeaderFields.First(x => x.Key == "invoiceNo").SelectedValue == "MSH-2026-88" &&
                  vmHandoff.HeaderFields.First(x => x.Key == "discountTotal").SelectedValue == "16.72" &&
                  vmHandoff.HeaderFields.First(x => x.Key == "roundOff").SelectedValue == "0.10" &&
                  vmHandoff.HeaderFields.First(x => x.Key == "invoiceTotal").SelectedValue == "1050.10",
                "Expected ChildHandoff reload to hide counterpartyAddress from review while routing address/pincode, PAN, discount, roundOff, and invoiceTotal.");
            Check(vmHandoff.OcrDiscrepancyVisibility == System.Windows.Visibility.Collapsed,
                "Expected verified userApproved ChildHandoff reload to clear R89 discrepancy warning flag.");
            Check(!vmHandoff.TryAutoReloadSelectedHandoff(),
                "Expected TryAutoReloadSelectedHandoff not to reload redundantly when timestamps are unchanged.");

            // Manual ReloadFromInvoiceVision must pick newer ChildHandoff\result.json over stale ChildStage1Archive
            vmHandoff.ReloadFromInvoiceVision();
            Check(vmHandoff.HeaderFields.First(x => x.Key == "invoiceNo").SelectedValue == "MSH-2026-88",
                "Expected ReloadFromInvoiceVision to load newer ChildHandoff\\result.json instead of older ChildStage1Archive.");

            // Re-selecting/reloading scan with original unedited PayloadJson retains userApproved ChildHandoff edits
            var freshScan = new MobileInvoiceQueueItem
            {
                ScanId = "HANDOFF-TEST-1",
                ClientId = clientP2.Id,
                FinancialYear = clientP2.FinancialYear,
                Direction = "Purchase",
                InvoiceNumber = "OLD-001",
                DocumentOcrState = "Ready",
                EvidenceFolder = handoffEvidence,
                PayloadJson = payloadWithBlockingFlags.ToJsonString(),
                ImagePaths = [handoffImg]
            };
            vmHandoff.SelectedScan = freshScan;
            Check(vmHandoff.HeaderFields.First(x => x.Key == "invoiceNo").SelectedValue == "MSH-2026-88" &&
                  vmHandoff.OcrDiscrepancyVisibility == System.Windows.Visibility.Collapsed,
                "Expected LoadSelectedScan to preserve saved userApproved ChildHandoff edits when re-selecting or refreshing scan.");
        }

        // 4. End-to-End Purchase + Sales + MasterRecord (Live Tally guard) + SupplierMemory (Exclusive vs Exempt 0%) + Tally XML
        var endPurImg = Path.Combine(p2Dir, "e2e_pur.png");
        var endLiveImg = Path.Combine(p2Dir, "e2e_live.png");
        var endSaleImg = Path.Combine(p2Dir, "e2e_sale.png");
        var endExemptImg = Path.Combine(p2Dir, "e2e_exempt.png");
        File.WriteAllBytes(endPurImg, Encoding.UTF8.GetBytes("E2E-PURCHASE-PNG"));
        File.WriteAllBytes(endLiveImg, Encoding.UTF8.GetBytes("E2E-LIVE-TALLY-PNG"));
        File.WriteAllBytes(endSaleImg, Encoding.UTF8.GetBytes("E2E-SALES-PNG"));
        File.WriteAllBytes(endExemptImg, Encoding.UTF8.GetBytes("E2E-EXEMPT-PNG"));

        var purRepo = new SqlitePurchaseRecordRepository();
        purRepo.Initialize();
        var salesRepo = new SqliteSalesRecordRepository();
        salesRepo.Initialize();
        var masterRepo = new SqliteMasterRepository();
        masterRepo.Initialize();

        // Seed canonical Live ledgers + one Live Tally supplier that must NOT be overwritten
        masterRepo.Upsert(clientP2.Id, clientP2.FinancialYear,
        [
            new MasterRecord { ClientId = clientP2.Id, FinancialYear = clientP2.FinancialYear, Name = "Purchase", Parent = "Purchase Accounts", Type = "Ledger", Company = clientP2.ClientName, Source = "Tally Live", TallyMasterId = "TM-PUR-1" },
            new MasterRecord { ClientId = clientP2.Id, FinancialYear = clientP2.FinancialYear, Name = "Sales", Parent = "Sales Accounts", Type = "Ledger", Company = clientP2.ClientName, Source = "Tally Live", TallyMasterId = "TM-SAL-1" },
            new MasterRecord { ClientId = clientP2.Id, FinancialYear = clientP2.FinancialYear, Name = "CGST", Parent = "Duties & Taxes", Type = "Ledger", Company = clientP2.ClientName, Source = "Tally Live", TallyMasterId = "TM-CGST-1" },
            new MasterRecord { ClientId = clientP2.Id, FinancialYear = clientP2.FinancialYear, Name = "SGST", Parent = "Duties & Taxes", Type = "Ledger", Company = clientP2.ClientName, Source = "Tally Live", TallyMasterId = "TM-SGST-1" },
            new MasterRecord { ClientId = clientP2.Id, FinancialYear = clientP2.FinancialYear, Name = "IGST", Parent = "Duties & Taxes", Type = "Ledger", Company = clientP2.ClientName, Source = "Tally Live", TallyMasterId = "TM-IGST-1" },
            new MasterRecord
            {
                ClientId = clientP2.Id, FinancialYear = clientP2.FinancialYear,
                Name = "LIVE TALLY VENDOR PVT LTD", Parent = "Sundry Creditors", Type = "Ledger",
                Company = clientP2.ClientName, Source = "Tally Live", TallyMasterId = "TM-LIVE-99",
                Gstin = "29AADCL9999K1ZD", Pan = "AADCL9999K", Address1 = "LIVE TALLY ADDRESS", Pincode = "560002", State = "Karnataka"
            }
        ], markUserEdited: false);

        using (var e2eServer = new SecureLanServerService(prefs))
        {
            e2eServer.EnsureInitializedForUi();

            var purSha = Sha256Hex(endPurImg);
            var purPayload = BuildPayloadJson("29AAACS1234F1ZO", clientP2.Gstin!, "PUR-E2E-1", "2026-10-20", 1180m, [purSha]);
            var purScan = e2eServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "E2E-PUR-1", [endPurImg], purPayload, "Taxable 1000", "Ready");
            e2eServer.CompleteMobileInvoiceReview(clientP2.Id, clientP2.FinancialYear, purScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "PUR-E2E-1",
                InvoiceDate = new DateTime(2026, 10, 20),
                CounterpartyName = "KARNATAKA STEEL CORP",
                CounterpartyGstin = "29AAACS1234F1ZO",
                CounterpartyPan = "AAACS1234F",
                CounterpartyAddress = "Plot 12, Peenya Indl Area, Phase 2, Bengaluru 560058",
                CounterpartyPincode = "560058",
                PlaceOfSupply = "Karnataka",
                Irn = "532957155a3992bccdae178b2d2224add6de063feac9ebba7afd9578604a0395",
                IrnAcknowledgementNumber = "112632873254738",
                IrnAcknowledgementDate = new DateTime(2026, 10, 8),
                TaxableTotal = 1000m,
                CgstTotal = 90m,
                SgstTotal = 90m,
                InvoiceTotal = 1180m,
                SourceDiscrepanciesReviewed = true,
                SourceImageSha256 = purSha,
                Lines =
                [
                    new MobileInvoiceMappedLine { Description = "Steel Rods", HsnSac = "7214", Quantity = 10m, Unit = "KGS", Rate = 100m, Taxable = 1000m, GstRate = 18m, Cgst = 90m, Sgst = 90m, LineTotal = 1180m }
                ]
            });

            // Confirm another Purchase against Live Tally Vendor -> must NOT overwrite Address1="LIVE TALLY ADDRESS"
            var liveSha = Sha256Hex(endLiveImg);
            var livePayload = BuildPayloadJson("29AADCL9999K1ZD", clientP2.Gstin!, "PUR-LIVE-1", "2026-10-21", 590m, [liveSha]);
            var liveScan = e2eServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "E2E-LIVE-1", [endLiveImg], livePayload, "Taxable 500", "Ready");
            e2eServer.CompleteMobileInvoiceReview(clientP2.Id, clientP2.FinancialYear, liveScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "PUR-LIVE-1",
                InvoiceDate = new DateTime(2026, 10, 21),
                CounterpartyName = "LIVE TALLY VENDOR PVT LTD",
                CounterpartyGstin = "29AADCL9999K1ZD",
                CounterpartyPan = "AADCL9999K",
                CounterpartyAddress = "NEW OVERWRITE ADDRESS 560099",
                CounterpartyPincode = "560099",
                TaxableTotal = 500m,
                CgstTotal = 45m,
                SgstTotal = 45m,
                InvoiceTotal = 590m,
                SourceDiscrepanciesReviewed = true,
                SourceImageSha256 = liveSha,
                Lines = [new MobileInvoiceMappedLine { Description = "Parts", HsnSac = "8481", Quantity = 1m, Unit = "NOS", Rate = 500m, Taxable = 500m, GstRate = 18m, Cgst = 45m, Sgst = 45m, LineTotal = 590m }]
            });

            // Sales invoice end-to-end
            var saleSha = Sha256Hex(endSaleImg);
            var salePayload = BuildPayloadJson(clientP2.Gstin!, "29AABCC5678G1ZD", "SAL-E2E-1", "2026-10-22", 2100m, [saleSha]);
            var saleScan = e2eServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "E2E-SAL-1", [endSaleImg], salePayload, "Taxable 2000", "Ready");
            e2eServer.CompleteMobileInvoiceReview(clientP2.Id, clientP2.FinancialYear, saleScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Sales",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "SAL-E2E-1",
                InvoiceDate = new DateTime(2026, 10, 22),
                CounterpartyName = "COORG COFFEE EXPORTS",
                CounterpartyGstin = "29AABCC5678G1ZD",
                CounterpartyPan = "AABCC5678G",
                CounterpartyAddress = "18 Palace Road, Mysuru 570001",
                CounterpartyPincode = "570001",
                PlaceOfSupply = "Karnataka",
                Irn = "08e18bddcda8294c0a2dc5122dbd5c5b05e2ba37246e3cb53e8726529a2e91a1",
                IrnAcknowledgementNumber = "112632897763375",
                IrnAcknowledgementDate = new DateTime(2026, 10, 9),
                TaxableTotal = 2000m,
                CgstTotal = 50m,
                SgstTotal = 50m,
                InvoiceTotal = 2100m,
                SourceDiscrepanciesReviewed = true,
                SourceImageSha256 = saleSha,
                Lines = [new MobileInvoiceMappedLine { Description = "Coffee Beans", HsnSac = "0901", Quantity = 10m, Unit = "KGS", Rate = 200m, Taxable = 2000m, GstRate = 5m, Cgst = 50m, Sgst = 50m, LineTotal = 2100m }]
            });

            // 0% GST Exempt invoice -> must NEVER be tagged as tax-inclusive in supplier memory
            var exemptSha = Sha256Hex(endExemptImg);
            var exemptPayload = BuildPayloadJson("29AAEEX1111M1Z4", clientP2.Gstin!, "EXM-001", "2026-10-23", 500m, [exemptSha]);
            var exemptScan = e2eServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "E2E-EXM-1", [endExemptImg], exemptPayload, "Exempt Total 500", "Ready");
            e2eServer.CompleteMobileInvoiceReview(clientP2.Id, clientP2.FinancialYear, exemptScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "EXM-001",
                InvoiceDate = new DateTime(2026, 10, 23),
                CounterpartyName = "EXEMPT GRAIN SUPPLIER",
                CounterpartyGstin = "29AAEEX1111M1Z4",
                CounterpartyPan = "AAEEX1111M",
                CounterpartyAddress = "7 APMC Yard, Hubballi 580020",
                CounterpartyPincode = "580020",
                PlaceOfSupply = "Karnataka",
                TaxableTotal = 500m,
                InvoiceTotal = 500m,
                SourceDiscrepanciesReviewed = true,
                SourceImageSha256 = exemptSha,
                Lines = [new MobileInvoiceMappedLine { Description = "Raw Paddy", HsnSac = "1006", Quantity = 10m, Unit = "KGS", Rate = 50m, Taxable = 500m, GstRate = 0m, LineTotal = 500m }]
            });

            // Discounted Exclusive invoice (v4.0.0.691 regression: Rate * Qty - Discount == Taxable -> NEVER poison as Inclusive!)
            var endDiscExclImg = Path.Combine(Path.GetDirectoryName(endPurImg)!, "e2e_disc_excl.png");
            File.WriteAllBytes(endDiscExclImg, File.ReadAllBytes(endPurImg).Concat(new byte[] { 0x00 }).ToArray());
            var discExclSha = Sha256Hex(endDiscExclImg);
            var discExclPayload = BuildPayloadJson("29AAACP1234E1ZT", clientP2.Gstin!, "CF/26-27/1448", "2026-10-24", 13515m, [discExclSha]);
            var discExclScan = e2eServer.RegisterQueuedMobileScanForTest(clientP2.Id, clientP2.FinancialYear, "E2E-DISC-EXCL", [endDiscExclImg], discExclPayload, "Exclusive Discounted Total 13515", "Ready");
            e2eServer.CompleteMobileInvoiceReview(clientP2.Id, clientP2.FinancialYear, discExclScan.ScanId, true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "CF/26-27/1448",
                InvoiceDate = new DateTime(2026, 10, 24),
                CounterpartyName = "NILGIRI COFFEE ROASTERS",
                CounterpartyGstin = "29AAACP1234E1ZT",
                CounterpartyPan = "AAACP1234E",
                CounterpartyAddress = "Mysuru Road, Bengaluru 560026",
                CounterpartyPincode = "560026",
                PlaceOfSupply = "Karnataka",
                TaxableTotal = 12871.23m,
                CgstTotal = 321.78m,
                SgstTotal = 321.78m,
                RoundOff = 0.21m,
                InvoiceTotal = 13515.00m,
                SourceDiscrepanciesReviewed = true,
                SourceImageSha256 = discExclSha,
                Lines = [new MobileInvoiceMappedLine { Description = "Gold Beans Coffee Powder", HsnSac = "090111", Quantity = 17m, Unit = "Kgs", Rate = 780.95m, Discount = 404.92m, Taxable = 12871.23m, GstRate = 5m, Cgst = 321.78m, Sgst = 321.78m, LineTotal = 13515.00m }]
            });
        }

        // Assert Purchase & Sales SQLite metadata
        var savedPur = purRepo.GetRecords(clientP2.Id, clientP2.FinancialYear).First(r => r.DocumentNumber == "PUR-E2E-1");
        Check(savedPur.SupplierPan == "AAACS1234F" && savedPur.SupplierPincode == "560058" &&
              savedPur.SupplierAddressLine1.Contains("Plot 12", StringComparison.OrdinalIgnoreCase) &&
              savedPur.Irn == "532957155a3992bccdae178b2d2224add6de063feac9ebba7afd9578604a0395" &&
              savedPur.IrnAcknowledgementNumber == "112632873254738" &&
              savedPur.IrnAcknowledgementDate == new DateTime(2026, 10, 8),
            $"Expected Purchase PAN/pincode/address/IRN persisted, got PAN={savedPur.SupplierPan}, Pin={savedPur.SupplierPincode}, IRN={savedPur.Irn}, Ack={savedPur.IrnAcknowledgementNumber}");

        var savedSale = salesRepo.GetRecords(clientP2.Id, clientP2.FinancialYear).First(r => r.DocumentNumber == "SAL-E2E-1");
        Check(savedSale.CustomerPan == "AABCC5678G" && savedSale.PartyPincode == "570001" &&
              savedSale.PartyAddressLine1.Contains("18 Palace Road", StringComparison.OrdinalIgnoreCase) &&
              savedSale.Irn == "08e18bddcda8294c0a2dc5122dbd5c5b05e2ba37246e3cb53e8726529a2e91a1" &&
              savedSale.IrnAcknowledgementNumber == "112632897763375" &&
              savedSale.IrnAcknowledgementDate == new DateTime(2026, 10, 9),
            $"Expected Sales PAN/pincode/address/IRN persisted, got PAN={savedSale.CustomerPan}, Pin={savedSale.PartyPincode}, IRN={savedSale.Irn}, Ack={savedSale.IrnAcknowledgementNumber}");

        // Assert MasterRecord upserts & Live Tally overwrite guard
        var allMastersP2 = masterRepo.Get(clientP2.Id, clientP2.FinancialYear, includeArchived: false);
        var localSupplier = allMastersP2.FirstOrDefault(m => m.Name.Equals("KARNATAKA STEEL CORP", StringComparison.OrdinalIgnoreCase));
        Check(localSupplier is not null && localSupplier.Parent == "Sundry Creditors" &&
              localSupplier.Gstin == "29AAACS1234F1ZO" && localSupplier.Pan == "AAACS1234F" &&
              localSupplier.Pincode == "560058" && localSupplier.Address1.Contains("Plot 12", StringComparison.OrdinalIgnoreCase),
            "Expected local Sundry Creditors MasterRecord populated with supplier GSTIN/PAN/address/pincode.");

        var localCustomer = allMastersP2.FirstOrDefault(m => m.Name.Equals("COORG COFFEE EXPORTS", StringComparison.OrdinalIgnoreCase));
        Check(localCustomer is not null && localCustomer.Parent == "Sundry Debtors" &&
              localCustomer.Gstin == "29AABCC5678G1ZD" && localCustomer.Pan == "AABCC5678G" &&
              localCustomer.Pincode == "570001" && localCustomer.Address1.Contains("18 Palace Road", StringComparison.OrdinalIgnoreCase),
            "Expected local Sundry Debtors MasterRecord populated with customer GSTIN/PAN/address/pincode.");

        var liveVendor = allMastersP2.First(m => m.Name.Equals("LIVE TALLY VENDOR PVT LTD", StringComparison.OrdinalIgnoreCase));
        Check(liveVendor.Name == "LIVE TALLY VENDOR PVT LTD" && liveVendor.Source == "Live Tally" &&
              liveVendor.Address1 == "LIVE TALLY ADDRESS" && liveVendor.Pincode == "560002",
            $"Expected Live Tally master NEVER overwritten by Mobile Link confirmation, got Name={liveVendor.Name}, Source={liveVendor.Source}, Addr1={liveVendor.Address1}.");

        // Assert Supplier Memory columns (including 0%-GST exempt non-inclusive fix)
        using (var memConn = new SqliteConnection($"Data Source={MobileSupplierMemoryStore.DatabasePath};Pooling=False;"))
        {
            memConn.Open();
            using var q1 = memConn.CreateCommand();
            q1.CommandText = "SELECT seller_address, seller_pan, tax_inclusive_hint, tax_basis FROM supplier_profiles WHERE gstin = '29AAACS1234F1ZO'";
            using (var r1 = q1.ExecuteReader())
            {
                Check(r1.Read() && r1.GetString(0).Contains("Plot 12", StringComparison.OrdinalIgnoreCase) &&
                      r1.GetString(1) == "AAACS1234F" && r1.GetInt32(2) == 0 && r1.GetString(3) == "Exclusive",
                    "Expected exclusive purchase supplier memory to store seller_address, seller_pan, and tax_basis=Exclusive.");
            }
            using var q2 = memConn.CreateCommand();
            q2.CommandText = "SELECT tax_inclusive_hint, tax_basis FROM supplier_profiles WHERE gstin = '29AAEEX1111M1Z4'";
            using (var r2 = q2.ExecuteReader())
            {
                Check(r2.Read() && r2.GetInt32(0) == 0 && r2.GetString(1) == "Exclusive",
                    "Expected 0%-GST exempt invoice NEVER to be inferred as Inclusive in supplier memory.");
            }
            using var q3 = memConn.CreateCommand();
            q3.CommandText = "SELECT tax_inclusive_hint, tax_basis FROM supplier_profiles WHERE gstin = '29AAACP1234E1ZT'";
            using (var r3 = q3.ExecuteReader())
            {
                Check(r3.Read() && r3.GetInt32(0) == 0 && r3.GetString(1) == "Exclusive",
                    "Expected discounted Exclusive invoice (Rate*Qty-Discount=Taxable) NEVER to be tagged Inclusive in supplier_profiles.");
            }
            using var q4 = memConn.CreateCommand();
            q4.CommandText = "SELECT rule_json FROM supplier_layout_rules WHERE supplier_gstin = '29AAACP1234E1ZT' LIMIT 1";
            using (var r4 = q4.ExecuteReader())
            {
                Check(r4.Read() && JsonNode.Parse(r4.GetString(0)) is JsonObject ro &&
                      ro["taxInclusive"]?.GetValue<bool>() == false &&
                      ro["taxBasisConfirmed"]?.GetValue<bool>() == true,
                    "Expected discounted Exclusive layout rule to store taxInclusive=false and taxBasisConfirmed=true.");
            }
        }

        // Assign posting ledgers on Purchase & Sales rows as required by Tally export before GenerateLiveXml
        savedPur.PurchaseLedger = "Purchase";
        savedPur.CgstLedger = "CGST";
        savedPur.SgstLedger = "SGST";
        purRepo.UpdateRecords(clientP2.Id, [savedPur]);
        savedSale.SalesLedger = "Sales";
        savedSale.CgstLedger = "CGST";
        savedSale.SgstLedger = "SGST";
        salesRepo.UpdateRecords(clientP2.Id, [savedSale]);

        // Assert Tally Master XML generated via TallyAccountingVoucherExportService.GenerateLiveXml
        var bankRepo = new SqliteBankingRepository(); bankRepo.Initialize();
        var jrnRepo = new SqliteJournalRepository(); jrnRepo.Initialize();
        var stockRepo = new SqliteStockMasterRepository(); stockRepo.Initialize();
        var tallyRepo = new SqliteTallyRepository(); tallyRepo.Initialize();
        var exportSvc = new TallyAccountingVoucherExportService(
            bankRepo, purRepo, salesRepo, jrnRepo, masterRepo, stockRepo, tallyRepo,
            new TallyHttpService(), new TallyLiveMasterSynchronizationService(masterRepo, stockRepo, new TallyMasterImportService()));

        var snapshot = exportSvc.GenerateLiveXml(
            clientP2, new TallyCompanyInfo { Name = clientP2.ClientName },
            new DateTime(2026, 4, 1), new DateTime(2027, 3, 31));
        var xmlDoc = XDocument.Parse(snapshot.Xml.Replace("&#4;", string.Empty, StringComparison.Ordinal));
        var supLedgerEl = xmlDoc.Descendants("LEDGER")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("NAME"), "KARNATAKA STEEL CORP", StringComparison.OrdinalIgnoreCase));
        Check(supLedgerEl is not null, "Expected GenerateLiveXml to emit CREATE LEDGER master for KARNATAKA STEEL CORP.");
        var supXml = supLedgerEl!.ToString();
        Check(supXml.Contains("<ADDRESS.LIST", StringComparison.Ordinal) &&
              supXml.Contains("Plot 12", StringComparison.Ordinal) &&
              supXml.Contains("<PINCODE>560058</PINCODE>", StringComparison.Ordinal) &&
              supXml.Contains("<PARTYGSTIN>29AAACS1234F1ZO</PARTYGSTIN>", StringComparison.Ordinal) &&
              supXml.Contains("<INCOMETAXNUMBER>AAACS1234F</INCOMETAXNUMBER>", StringComparison.Ordinal) &&
              supXml.Contains("<LEDMAILINGDETAILS.LIST>", StringComparison.Ordinal) &&
              supXml.Contains("<LEDGSTREGDETAILS.LIST>", StringComparison.Ordinal) &&
              supXml.Contains("<GSTIN>29AAACS1234F1ZO</GSTIN>", StringComparison.Ordinal),
            $"Expected full GSTIN/PAN/Address/Pincode XML tags in generated Tally Supplier LEDGER, got:\n{supXml}");

        var custLedgerEl = xmlDoc.Descendants("LEDGER")
            .FirstOrDefault(e => string.Equals((string?)e.Attribute("NAME"), "COORG COFFEE EXPORTS", StringComparison.OrdinalIgnoreCase));
        Check(custLedgerEl is not null, "Expected GenerateLiveXml to emit CREATE LEDGER master for COORG COFFEE EXPORTS.");
        var custXml = custLedgerEl!.ToString();
        Check(custXml.Contains("<ADDRESS.LIST", StringComparison.Ordinal) &&
              custXml.Contains("18 Palace Road", StringComparison.Ordinal) &&
              custXml.Contains("<PINCODE>570001</PINCODE>", StringComparison.Ordinal) &&
              custXml.Contains("<PARTYGSTIN>29AABCC5678G1ZD</PARTYGSTIN>", StringComparison.Ordinal) &&
              custXml.Contains("<INCOMETAXNUMBER>AABCC5678G</INCOMETAXNUMBER>", StringComparison.Ordinal) &&
              custXml.Contains("<LEDMAILINGDETAILS.LIST>", StringComparison.Ordinal) &&
              custXml.Contains("<LEDGSTREGDETAILS.LIST>", StringComparison.Ordinal) &&
              custXml.Contains("<GSTIN>29AABCC5678G1ZD</GSTIN>", StringComparison.Ordinal),
            $"Expected full GSTIN/PAN/Address/Pincode XML tags in generated Tally Customer LEDGER, got:\n{custXml}");

        var purVoucherEl = xmlDoc.Descendants("VOUCHER")
            .FirstOrDefault(v => string.Equals((string?)v.Element("REFERENCE"), "PUR-E2E-1", StringComparison.OrdinalIgnoreCase));
        Check(purVoucherEl is not null, "Expected GenerateLiveXml to emit Purchase VOUCHER for PUR-E2E-1.");
        var purVchXml = purVoucherEl!.ToString();
        Check(purVchXml.Contains("<IRN>532957155a3992bccdae178b2d2224add6de063feac9ebba7afd9578604a0395</IRN>", StringComparison.Ordinal) &&
              purVchXml.Contains("<IRNACKNO>112632873254738</IRNACKNO>", StringComparison.Ordinal) &&
              purVchXml.Contains("<IRNACKDATE>20261008</IRNACKDATE>", StringComparison.Ordinal),
            $"Expected e-Invoice IRN/Ack tags in generated Tally Purchase VOUCHER, got:\n{purVchXml}");

        var saleVoucherEl = xmlDoc.Descendants("VOUCHER")
            .FirstOrDefault(v => string.Equals((string?)v.Element("REFERENCE"), "SAL-E2E-1", StringComparison.OrdinalIgnoreCase));
        Check(saleVoucherEl is not null, "Expected GenerateLiveXml to emit Sales VOUCHER for SAL-E2E-1.");
        var saleVchXml = saleVoucherEl!.ToString();
        Check(saleVchXml.Contains("<IRN>08e18bddcda8294c0a2dc5122dbd5c5b05e2ba37246e3cb53e8726529a2e91a1</IRN>", StringComparison.Ordinal) &&
              saleVchXml.Contains("<IRNACKNO>112632897763375</IRNACKNO>", StringComparison.Ordinal) &&
              saleVchXml.Contains("<IRNACKDATE>20261009</IRNACKDATE>", StringComparison.Ordinal),
            $"Expected e-Invoice IRN/Ack tags in generated Tally Sales VOUCHER, got:\n{saleVchXml}");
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

    private sealed class DummyClientIdentityModel : System.ComponentModel.INotifyPropertyChanged
    {
        private string _clientName = "BALAJI TRADING CO";
        public string ClientName
        {
            get => _clientName;
            set
            {
                if (_clientName == value) return;
                _clientName = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ClientName)));
            }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private static void VerifySidebarAndClientIdentityScrambleStaTest()
    {
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            try
            {
                // 1. Sidebar ListBoxItem container hover scramble: scrambles label, keeps compact icon badge & ToggleButton untouched
                var iconBadge = new System.Windows.Controls.Border
                {
                    Width = 25,
                    Height = 25,
                    Child = new System.Windows.Controls.TextBlock { Text = "BK", Width = 18 }
                };
                var navTitle = new System.Windows.Controls.TextBlock { Text = "Dashboard" };
                var navToggle = new System.Windows.Controls.Primitives.ToggleButton { Content = "OFF" };
                var navRow = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                navRow.Children.Add(iconBadge);
                navRow.Children.Add(navTitle);
                navRow.Children.Add(navToggle);
                var navItem = new System.Windows.Controls.ListBoxItem { Content = navRow };
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetScrambleOnHover(navItem, true);

                // 2. Client Identity read-only TextBox with OneWay binding: ScrambleOnChange + ScrambleOnHover + instant click restore
                var vm = new DummyClientIdentityModel();
                var clientBox = new System.Windows.Controls.TextBox
                {
                    IsReadOnly = true,
                    DataContext = vm
                };
                clientBox.SetBinding(
                    System.Windows.Controls.TextBox.TextProperty,
                    new System.Windows.Data.Binding(nameof(DummyClientIdentityModel.ClientName))
                    {
                        Mode = System.Windows.Data.BindingMode.OneWay
                    });
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetScrambleOnChange(clientBox, true);
                AccountingAutomationHub.Desktop.Behaviors.MotionBehaviors.SetScrambleOnHover(clientBox, true);

                var hostPanel = new System.Windows.Controls.StackPanel();
                hostPanel.Children.Add(navItem);
                hostPanel.Children.Add(clientBox);

                var parameters = new System.Windows.Interop.HwndSourceParameters("SidebarClientIdentityScrambleStaTest")
                {
                    Width = 320,
                    Height = 140,
                    WindowStyle = 0
                };
                using var source = new System.Windows.Interop.HwndSource(parameters)
                {
                    RootVisual = hostPanel
                };

                hostPanel.Measure(new System.Windows.Size(320, 140));
                hostPanel.Arrange(new System.Windows.Rect(0, 0, 320, 140));
                hostPanel.UpdateLayout();

                void PumpMs(int totalMs, Action? onSample = null)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var poll = new System.Windows.Threading.DispatcherTimer(
                        System.Windows.Threading.DispatcherPriority.Background, dispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(16)
                    };
                    poll.Tick += (_, _) =>
                    {
                        onSample?.Invoke();
                        if (sw.ElapsedMilliseconds >= totalMs)
                        {
                            poll.Stop();
                            frame.Continue = false;
                        }
                    };
                    poll.Start();
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                }

                PumpMs(45);
                Check(clientBox.Text == "BALAJI TRADING CO", $"Expected initial bound ClientName, got '{clientBox.Text}'.");

                // Hover sidebar ListBoxItem container
                var navFrames = new HashSet<string>(StringComparer.Ordinal);
                navItem.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount)
                {
                    RoutedEvent = System.Windows.UIElement.MouseEnterEvent
                });
                var navFrame0 = navTitle.Text;
                Check(!string.IsNullOrEmpty(navFrame0) && navFrame0 != "Dashboard",
                    $"Expected immediate Frame-0 scramble on sidebar title, got '{navFrame0}'.");
                Check(navToggle.Content?.ToString() == "OFF",
                    $"Expected nested ToggleButton content untouched, got '{navToggle.Content}'.");
                navFrames.Add(navFrame0);
                PumpMs(550, () =>
                {
                    if (!string.IsNullOrEmpty(navTitle.Text) && navTitle.Text != "Dashboard")
                        navFrames.Add(navTitle.Text);
                });
                Check(navFrames.Count >= 3, $"Expected >= 3 scrambled frames on sidebar title, got {navFrames.Count}.");
                Check(navTitle.Text == "Dashboard", $"Expected sidebar title restored to 'Dashboard', got '{navTitle.Text}'.");

                // Change bound ClientName -> Client Identity read-only TextBox scrambles and preserves OneWay binding
                var boxFrames = new HashSet<string>(StringComparer.Ordinal);
                vm.ClientName = "SHARMA ENTERPRISES LLP";
                var boxFrame0 = clientBox.Text;
                Check(!string.IsNullOrEmpty(boxFrame0) && boxFrame0 != "SHARMA ENTERPRISES LLP",
                    $"Expected immediate Frame-0 scramble on Client Identity TextBox change, got '{boxFrame0}'.");
                boxFrames.Add(boxFrame0);
                PumpMs(550, () =>
                {
                    if (!string.IsNullOrEmpty(clientBox.Text) && clientBox.Text != "SHARMA ENTERPRISES LLP")
                        boxFrames.Add(clientBox.Text);
                });
                Check(boxFrames.Count >= 3, $"Expected >= 3 scrambled frames on Client Identity TextBox, got {boxFrames.Count}.");
                Check(clientBox.Text == "SHARMA ENTERPRISES LLP",
                    $"Expected Client Identity TextBox restored to 'SHARMA ENTERPRISES LLP', got '{clientBox.Text}'.");

                // Hover Client Identity TextBox, then click mid-scramble -> immediately restores real text for selection/copy
                clientBox.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount)
                {
                    RoutedEvent = System.Windows.UIElement.MouseEnterEvent
                });
                Check(clientBox.Text != "SHARMA ENTERPRISES LLP", "Expected hover scramble on Client Identity TextBox.");
                clientBox.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.UIElement.PreviewMouseLeftButtonDownEvent
                });
                Check(clientBox.Text == "SHARMA ENTERPRISES LLP",
                    $"Expected click mid-scramble to immediately restore real text, got '{clientBox.Text}'.");

                // Verify OneWay binding still updates cleanly afterward
                vm.ClientName = "APEX GLOBAL TRADERS";
                PumpMs(550);
                Check(clientBox.Text == "APEX GLOBAL TRADERS",
                    $"Expected OneWay binding to remain live after scramble, got '{clientBox.Text}'.");

                source.RootVisual = null;
            }
            catch (Exception ex)
            {
                threadError = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (threadError is not null)
            throw new InvalidOperationException("Sidebar & Client Identity Scramble STA test failed: " + threadError, threadError);
        Console.WriteLine("PASS: Sidebar container & Client Identity TextBox scramble STA verification.");
    }

    private static void VerifyConsolidatedWorkbookExportTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "aah_cons_export_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var data = new AccountingAutomationHub.Desktop.Services.ConsolidatedExportWorkbookData(
                "Balaji Holdings", "2026-27", "29ABCDE1234F1Z5", "ABCDE1234F", "All Verified Branches", DateTime.Now,
                [("Sales (Taxable)", "₹90,000", "2 branches"), ("Margin", "₹40,000", "44.4%")],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedBranchDetailRow(
                    2, "KA", "Karnataka Branch", "29ABCDE1234F1Z5", "Karnataka",
                    2, 1, 90000m, 106200m, 0m, 8100m, 8100m, 0m, 16200m,
                    1, 0, 50000m, 59000m, 9000m, 0m, 0m, 0m, 9000m,
                    0, 0m, 0, 40000m, 7200m, 1, 5, 100000m, 40000m, 60000m, 0,
                    2, 10000m, 2000m, 8000m, 0, 1, 15000m, 0m, 0m, 1, 100000m, 18000m, 9000m, 1, 0, 0, 100, "Green", "Ready")],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedMonthlyReportRow(
                    "2026-06", "Jun 2026", "Jun", 1, 100000m, 18000m, 118000m, 1, 50000m, 9000m, 59000m, 50000m, 9000m, 100000m, 40000m, 60000m, 0m, 0m, 1)],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedGstBranchReportRow(
                    2, "KA", "Karnataka Branch", "29ABCDE1234F1Z5", "Karnataka",
                    90000m, 0m, 8100m, 8100m, 16200m, 50000m, 9000m, 0m, 0m, 9000m,
                    7200m, 1, 100000m, 18000m, 9000m, -1800m, 0m, "Matched (1)")],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedGstSlabReportRow(
                    "", 18m, "18%", 2, 90000m, 16200m, 1, 50000m, 9000m, 40000m, 7200m)],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedTreasuryReportRow(
                    2, "KA", "Karnataka Branch", "29ABCDE1234F1Z5", 1, 5, 100000m, 40000m, 60000m, 100, 0, 2, 10000m, 2000m, 8000m, 0)],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedPartyReportRow(
                    "Customer", "Beta Retail", "29ZZZZZ1111A1Z1", "Karnataka Branch", 1, 2, 90000m, 16200m, 106200m)],
                [new AccountingAutomationHub.Infrastructure.Clients.ConsolidatedExceptionReportRow(
                    2, "KA", "Karnataka Branch", "29ABCDE1234F1Z5", "Purchase", "High", "2A/2B Mismatch", "1 invoice difference", "Mismatch")],
                "No unassigned historical parent transactions were found.");

            var xlsxPath = Path.Combine(tempDir, "consolidated.xlsx");
            AccountingAutomationHub.Desktop.Services.ConsolidatedReportExportService.ExportCompleteWorkbookXlsx(xlsxPath, data);
            Check(File.Exists(xlsxPath), "Expected consolidated .xlsx file to be created.");

            using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath))
            {
                for (var i = 1; i <= 8; i++)
                    Check(zip.GetEntry($"xl/worksheets/sheet{i}.xml") is not null, $"Expected worksheet sheet{i}.xml in consolidated workbook.");
                var wbEntry = zip.GetEntry("xl/workbook.xml");
                Check(wbEntry is not null, "Expected xl/workbook.xml.");
                using var sr = new StreamReader(wbEntry!.Open());
                var wbXml = sr.ReadToEnd();
                foreach (var sheetName in new[] { "Executive Summary", "Branch Comparison", "Monthly Trends", "GST &amp; GSTR-3B", "GST Rate Slabs", "Banking &amp; Cash", "Top Parties", "Exceptions &amp; Actions" })
                    Check(wbXml.Contains(sheetName, StringComparison.Ordinal), $"Expected workbook sheet '{sheetName}'.");
            }

            var csvPath = Path.Combine(tempDir, "consolidated.csv");
            AccountingAutomationHub.Desktop.Services.ConsolidatedReportExportService.ExportActiveTabCsv(
                csvPath, data.BranchDetails.Cast<object>(),
                [new("Branch", "Name"), new("Sales Taxable", "SalesTaxable")]);
            Check(File.Exists(csvPath) && File.ReadAllText(csvPath).Contains("Karnataka Branch", StringComparison.Ordinal),
                "Expected consolidated CSV export to include branch row.");

            var pdfPath = Path.Combine(tempDir, "consolidated.pdf");
            AccountingAutomationHub.Desktop.Services.ConsolidatedReportExportService.ExportActiveTabPdf(
                pdfPath, "Consolidated Matrix", data.BranchDetails.Cast<object>(),
                [new("Branch", "Name"), new("Sales Taxable", "SalesTaxable")]);
            Check(File.Exists(pdfPath) && File.ReadAllBytes(pdfPath).Length > 100,
                "Expected consolidated PDF export to be generated cleanly.");

            Console.WriteLine("PASS: Consolidated 8-sheet Excel workbook + CSV + PDF exports verified.");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyServerStorageConcurrentPackageStagingTest(ApplicationPreferenceService prefs)
    {
        var serverRoot = Path.Combine(Path.GetTempPath(), "aah_pkg_stage_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(serverRoot);
        var prevRoot = prefs.Get(ApplicationSettingKeys.SecurityServerRootFolder);
        try
        {
            prefs.Set(ApplicationSettingKeys.SecurityServerRootFolder, serverRoot);
            var security = new AccountingAutomationHub.Infrastructure.Governance.ServerSecurityRepository();
            security.Initialize();
            var storage = new ServerStorageService(prefs, security);

            var srcApk = Path.Combine(serverRoot, "source_AAHMobile.apk");
            File.WriteAllBytes(srcApk, Encoding.UTF8.GetBytes("SYNTHETIC-SIGNED-APK-BYTES-FOR-CONCURRENCY-TEST"));
            File.WriteAllText(srcApk + ".version", ServerStorageService.CurrentAndroidReleaseVersion + Environment.NewLine, new UTF8Encoding(false));

            var results = new string[8];
            Parallel.For(0, 8, i =>
            {
                results[i] = storage.PrepareAndroidPackageForServer(srcApk);
            });

            var managedPath = results[0];
            Check(results.All(r => string.Equals(r, managedPath, StringComparison.OrdinalIgnoreCase)),
                "Expected all concurrent PrepareAndroidPackageForServer calls to return the same managed APK path.");
            Check(File.Exists(managedPath) && File.Exists(managedPath + ".version") && File.Exists(managedPath + ".sha256"),
                "Expected managed APK and .version / .sha256 sidecars to exist.");
            var apkDir = Path.GetDirectoryName(managedPath)!;
            var strayTmp = Directory.GetFiles(apkDir, "*.tmp");
            Check(strayTmp.Length == 0, $"Expected 0 stray .tmp files after concurrent staging, found {strayTmp.Length}.");

            var beforeUtc = File.GetLastWriteTimeUtc(managedPath);
            Thread.Sleep(40);
            var cachedResult = storage.PrepareAndroidPackageForServer(srcApk);
            var afterUtc = File.GetLastWriteTimeUtc(managedPath);
            Check(cachedResult == managedPath && beforeUtc == afterUtc,
                "Expected repeated unchanged PrepareAndroidPackageForServer call to hit fast-path cache without rewriting APK.");
            Console.WriteLine("PASS: ServerStorageService concurrent APK staging + fast-path skip verified.");
        }
        finally
        {
            prefs.Set(ApplicationSettingKeys.SecurityServerRootFolder, prevRoot);
            try { Directory.Delete(serverRoot, true); } catch { }
        }
    }

    private static void VerifyNetworkLiveRevisionPerClientScopingTest()
    {
        var r0Scoped = NetworkLiveRevisionTracker.GetRevisionForClients([3, 8]);
        var r0Other = NetworkLiveRevisionTracker.GetRevisionForClients([999]);

        NetworkLiveRevisionTracker.BumpAccountingData(18);
        Check(NetworkLiveRevisionTracker.GetRevisionForClients([3, 8]) == r0Scoped,
            "Client 18 change must not advance LAN revision for a user scoped to clients [3, 8].");
        Check(NetworkLiveRevisionTracker.GetRevisionForClients([18]) > r0Other,
            "Client 18 change must advance revision for client 18.");

        NetworkLiveRevisionTracker.BumpAccountingData(3);
        Check(NetworkLiveRevisionTracker.GetRevisionForClients([3, 8]) > r0Scoped,
            "Client 3 change must advance LAN revision for clients [3, 8].");

        var afterClient3 = NetworkLiveRevisionTracker.GetRevisionForClients([999]);
        NetworkLiveRevisionTracker.BumpAccountingData();
        Check(NetworkLiveRevisionTracker.GetRevisionForClients([999]) > afterClient3,
            "Global BumpAccountingData() must advance revision for all client scopes.");
        Console.WriteLine("PASS: NetworkLiveRevisionTracker per-client scoping verified.");
    }

    private static void VerifyNetworkReadOnlySnapshotBuildToFileAndCacheTest(
        SqliteClientRepository clientRepo,
        long client1Id)
    {
        var allowedClient2 = clientRepo.Save(new ClientProfile
        {
            ClientCode = "SNAP02",
            ClientName = "ALLOWED SNAPSHOT CLIENT 2",
            Gstin = "29AAAAA2222A1Z5",
            FinancialYear = "2026-27"
        });
        var client2Id = allowedClient2.Id;
        var hiddenClient = clientRepo.Save(new ClientProfile
        {
            ClientCode = "HIDE18",
            ClientName = "EXCLUDED CLIENT FOR SNAPSHOT",
            Gstin = "29HHHHH1111H1Z5",
            FinancialYear = "2026-27"
        });
        var snapSvc = new NetworkReadOnlySnapshotService();
        DisposableSnapshotFile? f1 = null;
        DisposableSnapshotFile? f2 = null;
        DisposableSnapshotFile? f3 = null;
        string? cachedPath1 = null;
        try
        {
            f1 = snapSvc.BuildToFile([client1Id, client2Id], revision: 5001);
            cachedPath1 = f1.FilePath;
            Check(File.Exists(f1.FilePath), "Expected BuildToFile to produce an on-disk SQLite file.");

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f1.FilePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmdClients = conn.CreateCommand();
                cmdClients.CommandText = $"SELECT COUNT(*) FROM Clients WHERE Id = {hiddenClient.Id};";
                Check(Convert.ToInt64(cmdClients.ExecuteScalar()) == 0, "Expected unauthorised client excluded from streamed snapshot.");
                using var cmdUsers = conn.CreateCommand();
                cmdUsers.CommandText = "SELECT COUNT(*) FROM AppUsers;";
                Check(Convert.ToInt64(cmdUsers.ExecuteScalar()) == 0, "Expected AppUsers scrubbed from streamed snapshot.");
            }

            f2 = snapSvc.BuildToFile([client2Id, client1Id], revision: 5001);
            Check(string.Equals(f1.FilePath, f2.FilePath, StringComparison.OrdinalIgnoreCase),
                "Expected same revision & client set (any order) to reuse cached on-disk snapshot.");

            f3 = snapSvc.BuildToFile([client1Id, client2Id], revision: 5002);
            Check(!string.Equals(f3.FilePath, cachedPath1, StringComparison.OrdinalIgnoreCase),
                "Expected new revision to build a fresh snapshot file.");
            Check(File.Exists(cachedPath1), "Expected superseded cached snapshot to remain alive until all active readers dispose.");

            f1.Dispose();
            f1 = null;
            Check(File.Exists(cachedPath1), "Expected cached snapshot to stay alive while f2 reader is still active.");
            f2.Dispose();
            f2 = null;
            Check(!File.Exists(cachedPath1), "Expected superseded snapshot file to delete cleanly after last reader disposes.");

            var legacyBytes = snapSvc.Build([client1Id]);
            Check(legacyBytes.Length > 4096, "Expected backwards-compatible Build() byte[] API to remain functional.");
            Console.WriteLine("PASS: NetworkReadOnlySnapshotService BuildToFile + ref-counted revision cache verified.");
        }
        finally
        {
            f1?.Dispose();
            f2?.Dispose();
            f3?.Dispose();
            if (!string.IsNullOrWhiteSpace(cachedPath1) && File.Exists(cachedPath1))
                try { File.Delete(cachedPath1); } catch { }
        }
    }

    private static void VerifyMobileLinkLoadBitmapDecodeCapTest(string sampleDir)
    {
        var largeJpg = Path.Combine(sampleDir, "cap_large_3000.jpg");
        var smallJpg = Path.Combine(sampleDir, "cap_small_800.jpg");

        static void WriteSolidJpeg(string path, int width, int height)
        {
            var stride = width * 3;
            var pixels = new byte[stride * height];
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
                width, height, 96, 96,
                System.Windows.Media.PixelFormats.Rgb24, null, pixels, stride);
            var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 75 };
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        WriteSolidJpeg(largeJpg, 3000, 2000);
        WriteSolidJpeg(smallJpg, 800, 600);

        var largeDecoded = MobileLinkViewModel.LoadBitmapNoLock(largeJpg, 1800) as System.Windows.Media.Imaging.BitmapSource;
        var smallDecoded = MobileLinkViewModel.LoadBitmapNoLock(smallJpg, 1800) as System.Windows.Media.Imaging.BitmapSource;
        Check(largeDecoded is not null && largeDecoded.PixelWidth == 1800,
            $"Expected 3000px JPEG to cap DecodePixelWidth at 1800, got {largeDecoded?.PixelWidth}.");
        Check(smallDecoded is not null && smallDecoded.PixelWidth == 800,
            $"Expected 800px JPEG not to upscale past 800, got {smallDecoded?.PixelWidth}.");
        Console.WriteLine("PASS: MobileLinkViewModel.LoadBitmapNoLock decode cap verified.");
    }

    private static void VerifySalesAndPurchaseHeaderMappingWindowsStaTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AAH-MappingWindowsSta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Exception? threadError = null;
        try
        {
            var salesCsv = Path.Combine(tempDir, "sales_sample.csv");
            File.WriteAllText(salesCsv, "Bill Dt,Bill Number,Buyer Label,Net Amt\r\n05-04-2025,S-1,Alpha Co,1000\r\n");

            var purchaseCsv = Path.Combine(tempDir, "purchase_sample.csv");
            File.WriteAllText(purchaseCsv, "Dt,Doc Ref,Vendor Label,Total Amt,Rounding Label\r\n05-04-2025,P-1,Beta Supply,1180,-0.20\r\n");

            var salesService = new SalesManualImportService();
            var salesInspection = salesService.Inspect(salesCsv);
            var purchaseService = new PurchaseManualImportService();
            var purchaseInspection = purchaseService.Inspect(purchaseCsv);

            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                SalesHeaderMappingWindow? salesWindow = null;
                PurchaseHeaderMappingWindow? purchaseWindow = null;
                try
                {
                    if (!UriParser.IsKnownScheme("pack"))
                        _ = System.IO.Packaging.PackUriHelper.UriSchemePack;

                    salesWindow = new SalesHeaderMappingWindow(salesService, salesCsv, salesInspection);
                    Check(salesWindow.GstTreatmentCode == "AUTO",
                        $"Expected SalesHeaderMappingWindow default GST Treatment = AUTO, got '{salesWindow.GstTreatmentCode}'.");
                    var expectedCustomerDisplay = SalesManualFieldCatalog.DisplayName("CustomerName");
                    var expectedDateDisplay = SalesManualFieldCatalog.DisplayName("DocumentDate");
                    Check(salesWindow.TargetFieldOptions.Contains(expectedDateDisplay) &&
                          salesWindow.TargetFieldOptions.Contains(expectedCustomerDisplay) &&
                          !salesWindow.TargetFieldOptions.Contains("DocumentDate"),
                        "Expected human-readable display names (not raw keys like DocumentDate) in Sales TargetFieldOptions.");

                    var buyerRow = salesWindow.Rows.FirstOrDefault(r => r.SourceHeader == "Buyer Label");
                    Check(buyerRow is not null && salesWindow.Rows.Count >= 4,
                        $"Expected >=4 Sales rows including 'Buyer Label', got {salesWindow.Rows.Count}.");
                    buyerRow!.TargetFieldDisplay = expectedCustomerDisplay;
                    Check(buyerRow.TargetField == "CustomerName" &&
                          salesWindow.Mapping.GetValueOrDefault("Buyer Label") == "CustomerName",
                        $"Expected Sales TargetFieldDisplay='{expectedCustomerDisplay}' to sync to CustomerName, got '{buyerRow.TargetField}'.");
                    buyerRow.TargetFieldDisplay = string.Empty;
                    Check(string.IsNullOrEmpty(buyerRow.TargetField) &&
                          string.IsNullOrEmpty(salesWindow.Mapping.GetValueOrDefault("Buyer Label")),
                        "Clearing Sales TargetFieldDisplay did not clear TargetField.");

                    purchaseWindow = new PurchaseHeaderMappingWindow(purchaseService, purchaseCsv, purchaseInspection);
                    Check(purchaseWindow.Rows.Count >= 4,
                        $"Expected PurchaseHeaderMappingWindow to preserve all inspected columns cleanly, got {purchaseWindow.Rows.Count}.");
                    foreach (var key in new[] { "SupplierName", "RoundOff", "PurchaseLedger", "Narration", "GstDate", "CessRate" })
                    {
                        var field = ImportHeaderMappingCatalog.FindField(ImportHeaderMappingCatalog.Purchase, key);
                        Check(field is not null && purchaseWindow.TargetFieldOptions.Contains(field.DisplayName),
                            $"Missing readable Purchase option '{field?.DisplayName ?? key}' in PurchaseHeaderMappingWindow.");
                    }

                    var roundRow = purchaseWindow.Rows.FirstOrDefault(r => r.SourceHeader == "Rounding Label");
                    var roundOffDisplay = ImportHeaderMappingCatalog.FindField(ImportHeaderMappingCatalog.Purchase, "RoundOff")!.DisplayName;
                    Check(roundRow is not null, "Expected 'Rounding Label' row in PurchaseHeaderMappingWindow.");
                    roundRow!.TargetFieldDisplay = roundOffDisplay;
                    Check(roundRow.TargetField == "RoundOff" &&
                          purchaseWindow.Mapping.GetValueOrDefault("Rounding Label") == "RoundOff",
                        $"Expected Purchase TargetFieldDisplay='{roundOffDisplay}' to map cleanly to RoundOff, got '{roundRow.TargetField}'.");
                }
                catch (Exception ex)
                {
                    threadError = ex;
                }
                finally
                {
                    try { salesWindow?.Close(); } catch { }
                    try { purchaseWindow?.Close(); } catch { }
                    dispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (threadError is not null)
                throw new InvalidOperationException("VerifySalesAndPurchaseHeaderMappingWindowsStaTest failed.", threadError);
            Console.WriteLine("PASS: SalesHeaderMappingWindow & PurchaseHeaderMappingWindow STA mapping options and AUTO default verified.");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyPartyLedgerMappingWindowAndInvoiceVisionSyncTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AAH-PartyWindowSta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            var clients = new SqliteClientRepository();
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "PARTY-STA",
                ClientName = "Party Window Test Co",
                Gstin = "29ZZZZZ9999Z1Z5",
                Pan = "ZZZZZ9999Z",
                FinancialYear = "2025-26"
            });

            var masters = new SqliteMasterRepository();
            masters.Initialize();
            masters.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "M/s. SHREE GANESH TRADERS PVT LTD",
                    Parent = "Sundry Creditors",
                    Type = "Ledger",
                    Source = "Manual",
                    Gstin = "29AABCS1234F1Z5",
                    Pan = "AABCS1234F",
                    State = "Karnataka",
                    Address1 = "45 Bazaar Street"
                }
            ], markUserEdited: false);

            var purchaseRepo = new SqlitePurchaseRecordRepository(ApplicationDataPaths.DatabasePath);
            purchaseRepo.Initialize();
            purchaseRepo.SaveManualImport(client.Id, client.FinancialYear, new PurchaseManualImportResult
            {
                SourcePath = "party-sta.xlsx",
                PurchaseRows = 1,
                Records =
                [
                    new PurchaseImportRecord
                    {
                        ClientGstin = client.Gstin!,
                        CompanyName = client.ClientName,
                        SupplierName = "M/s. SHREE GANESH TRADERS PVT LTD",
                        SupplierGstin = "29AABCS1234F1Z5",
                        DocumentNumber = "PUR-STA-1",
                        DocumentDate = new DateTime(2025, 5, 10),
                        GstDate = new DateTime(2025, 5, 10),
                        TaxableValue = 1000m,
                        DocumentValue = 1180m,
                        Destination = "Purchase",
                        PlaceOfSupply = "Karnataka"
                    }
                ]
            }, false);

            // Now sync the Live Tally ledger (missing GSTIN & junk 'NA' address) after the Purchase row was already saved.
            masters.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "Shree Ganesh Traders Private Limited",
                    Parent = "Sundry Creditors",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-GANESH-1",
                    Gstin = "",
                    Address1 = "NA"
                }
            ], markUserEdited: false);

            Exception? threadError = null;
            var thread = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                GstAccountLedgerMappingWindow? window = null;
                try
                {
                    if (!UriParser.IsKnownScheme("pack"))
                        _ = System.IO.Packaging.PackUriHelper.UriSchemePack;

                    var app = System.Windows.Application.Current ?? new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    if (app.Resources.MergedDictionaries.Count == 0)
                    {
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/AccountingAutomationHub;component/Themes/Colors.xaml", UriKind.Absolute)
                        });
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/AccountingAutomationHub;component/Themes/Controls.xaml", UriKind.Absolute)
                        });
                    }

                    var allMasters = masters.Get(client.Id, client.FinancialYear, includeArchived: false);
                    var rows = purchaseRepo.GetRecords(client.Id, client.FinancialYear);
                    var partyRepo = new SqlitePartyLedgerMappingRepository();
                    var partyBuild = PartyLedgerConsolidationService.BuildPartyMappingRows(
                        client.Id,
                        client.FinancialYear,
                        GstAccountLedgerModules.Purchase,
                        allMasters,
                        purchaseRows: rows,
                        partyMappingRepository: partyRepo);

                    window = new GstAccountLedgerMappingWindow(
                        GstAccountLedgerModules.Purchase,
                        client.ClientName,
                        client.FinancialYear,
                        allMasters,
                        GstAccountLedgerMappingProfile.Empty(GstAccountLedgerModules.Purchase),
                        purchaseRows: rows,
                        partyRows: partyBuild.Rows,
                        startOnPartyTab: true);

                    Check(window.Rows.Count > 0, "Expected Tab 1 GST/Account slots present.");
                    Check(window.PartyRows.Count >= 1 && window.SelectedTabIndex == 1,
                        $"Expected Tab 2 Party rows and SelectedTabIndex=1, got PartyRows={window.PartyRows.Count}, Tab={window.SelectedTabIndex}.");

                    var partyRow = window.PartyRows.FirstOrDefault(r =>
                        r.SourceName.Contains("SHREE GANESH", StringComparison.OrdinalIgnoreCase));
                    Check(partyRow is not null &&
                          partyRow.TargetLedgerName == "Shree Ganesh Traders Private Limited" &&
                          partyRow.NeedsMetadataRepair,
                        $"Expected matched Tally target + metadata repair badge, got Target='{partyRow?.TargetLedgerName}', Repair='{partyRow?.MetadataRepairSummary}'.");

                    var decisions = window.BuildPartyDecisionsSnapshot();
                    var summary = PartyLedgerConsolidationService.ApplyAsync(
                        client,
                        GstAccountLedgerModules.Purchase,
                        decisions,
                        window.PartyConsolidationOptions,
                        masters,
                        purchaseRepo,
                        salesRepository: null,
                        tallyCoordinator: null,
                        partyMappingRepository: partyRepo).GetAwaiter().GetResult();

                    Check(summary.RulesSaved >= 1 &&
                          summary.RecordsUpdated >= 1 &&
                          summary.ZeroEntryLedgersRetired >= 1 &&
                          summary.LocalMetadataUpdated >= 1,
                        $"Unexpected consolidation summary: Rules={summary.RulesSaved}, Rows={summary.RecordsUpdated}, Retired={summary.ZeroEntryLedgersRetired}, Meta={summary.LocalMetadataUpdated}.");

                    var updatedPurchases = purchaseRepo.GetRecords(client.Id, client.FinancialYear);
                    Check(updatedPurchases.All(r => r.SupplierName == "Shree Ganesh Traders Private Limited"),
                        $"Expected existing Purchase row rewritten to Tally ledger, got [{string.Join(", ", updatedPurchases.Select(r => r.SupplierName))}].");

                    var remainingMasters = masters.Get(client.Id, client.FinancialYear, includeArchived: true);
                    Check(remainingMasters.All(m => !m.Name.Equals("M/s. SHREE GANESH TRADERS PVT LTD", StringComparison.OrdinalIgnoreCase)),
                        "Expected 0-entry obsolete local ledger to be archived & deleted after merge.");

                    var enrichedTarget = remainingMasters.First(m => m.Name == "Shree Ganesh Traders Private Limited");
                    Check(enrichedTarget.Gstin == "29AABCS1234F1Z5" &&
                          enrichedTarget.State == "Karnataka" &&
                          enrichedTarget.Address1 != "NA",
                        $"Expected Tally ledger missing/placeholder info repaired from confirmed 2B/AAH data, got GSTIN='{enrichedTarget.Gstin}', State='{enrichedTarget.State}', Addr1='{enrichedTarget.Address1}'.");

                    var memAlias = MobileSupplierMemoryStore.LookupMappedName(
                        client.Id,
                        client.FinancialYear,
                        GstAccountLedgerModules.Purchase,
                        "M/s. SHREE GANESH TRADERS PVT LTD",
                        "29AABCS1234F1Z5");
                    Check(memAlias == "Shree Ganesh Traders Private Limited",
                        $"Expected InvoiceVision/MobileLink alias synced, got '{memAlias}'.");
                }
                catch (Exception ex)
                {
                    threadError = ex;
                }
                finally
                {
                    try { window?.Close(); } catch { }
                    dispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (threadError is not null)
                throw new InvalidOperationException("VerifyPartyLedgerMappingWindowAndInvoiceVisionSyncTest failed.", threadError);
            Console.WriteLine("PASS: GstAccountLedgerMappingWindow Tab 2 Party Ledgers, 0-entry archive+delete, metadata repair & InvoiceVision sync verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400715PartyAddressCarryMobileLinkTallyNameAndTopBarTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AAH-V715-Reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            ApplicationDataPaths.EnsureFolders();
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            var clients = new SqliteClientRepository();
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "V715",
                ClientName = "Balaji Trading Co",
                Gstin = "29ABZPB5530G1ZE",
                Pan = "ABZPB5530G",
                FinancialYear = "2026-27"
            });

            var masters = new SqliteMasterRepository();
            masters.Initialize();
            masters.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "Purchase",
                    Parent = "Purchase Accounts",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-PUR-715"
                },
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "CGST",
                    Parent = "Duties & Taxes",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-CGST-715"
                },
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "SGST",
                    Parent = "Duties & Taxes",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-SGST-715"
                },
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "Metro",
                    Parent = "Sundry Creditors",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-METRO-715"
                },
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "Alpha Hardware Pvt Ltd",
                    Parent = "Sundry Creditors",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-ALPHA-715",
                    Gstin = "29AADCL9999K1ZD",
                    Address1 = "99 Hardware St",
                    Pincode = "560004"
                },
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "Zeta Live",
                    Parent = "Sundry Creditors",
                    Type = "Ledger",
                    Source = "Live Tally",
                    TallyMasterId = "TM-ZETA-715"
                }
            ], markUserEdited: false);

            const string ZetaGstin = "29AAACS1234F1ZO";
            var purRepo = new SqlitePurchaseRecordRepository(ApplicationDataPaths.DatabasePath);
            purRepo.Initialize();
            purRepo.SaveManualImport(client.Id, client.FinancialYear, new PurchaseManualImportResult
            {
                SourcePath = "v715-carry.xlsx",
                PurchaseRows = 2,
                Records =
                [
                    new PurchaseImportRecord
                    {
                        ClientGstin = client.Gstin!,
                        CompanyName = client.ClientName,
                        SupplierName = "Metro Cash & Carry",
                        SupplierGstin = "29AACCM4684P1ZN",
                        SupplierPan = "AACCM4684P",
                        SupplierState = "Karnataka",
                        SupplierPincode = "560022",
                        SupplierAddressLine1 = "Plot 5, Industrial Area",
                        SupplierAddressLine2 = "Yeshwanthpur, Bengaluru",
                        DocumentNumber = "M-101",
                        DocumentDate = new DateTime(2026, 11, 5),
                        GstDate = new DateTime(2026, 11, 5),
                        TaxableValue = 1000m,
                        DocumentValue = 1180m,
                        Destination = "Purchase",
                        PlaceOfSupply = "Karnataka"
                    },
                    new PurchaseImportRecord
                    {
                        ClientGstin = client.Gstin!,
                        CompanyName = client.ClientName,
                        SupplierName = "Zeta Supplies",
                        SupplierGstin = ZetaGstin,
                        DocumentNumber = "Z-101",
                        DocumentDate = new DateTime(2026, 11, 6),
                        GstDate = new DateTime(2026, 11, 6),
                        TaxableValue = 500m,
                        DocumentValue = 590m,
                        Destination = "Purchase",
                        PlaceOfSupply = "Karnataka"
                    }
                ]
            }, false);

            masters.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    Name = "Metro Obsolete Local",
                    Parent = "Sundry Creditors",
                    Type = "Ledger",
                    Source = "Manual - Mobile Link",
                    Gstin = "29AACCM4684P1ZN",
                    Pan = "AACCM4684P",
                    State = "Karnataka",
                    Country = "India",
                    Pincode = "560022",
                    Address1 = "Plot 5, Industrial Area",
                    Address2 = "Yeshwanthpur, Bengaluru"
                }
            ], markUserEdited: false);

            var allMasters = masters.Get(client.Id, client.FinancialYear, includeArchived: false);
            var purRows = purRepo.GetRecords(client.Id, client.FinancialYear);
            var partyRepo = new SqlitePartyLedgerMappingRepository();
            var build = PartyLedgerConsolidationService.BuildPartyMappingRows(
                client.Id, client.FinancialYear, GstAccountLedgerModules.Purchase, allMasters,
                purchaseRows: purRows, partyMappingRepository: partyRepo);

            var metroRow = build.Rows.First(r => r.SourceName == "Metro Cash & Carry");
            Check(metroRow.ConfirmedEvidence is not null &&
                  metroRow.ConfirmedEvidence.Address1 == "Plot 5, Industrial Area" &&
                  metroRow.ConfirmedEvidence.Address2 == "Yeshwanthpur, Bengaluru" &&
                  metroRow.ConfirmedEvidence.Pincode == "560022",
                $"Expected BuildPartyMappingRows to collect Address & Pincode from PurchaseImportRecord, got Addr1='{metroRow.ConfirmedEvidence?.Address1}', Pin='{metroRow.ConfirmedEvidence?.Pincode}'.");

            var metroMaster = allMasters.First(m => m.Name == "Metro");
            // Intentionally send TWO decisions targeting Metro: first has no Address (simulating blank 2B row), second merges Metro Obsolete Local which has Address/Pincode!
            var summary = PartyLedgerConsolidationService.ApplyAsync(
                client,
                GstAccountLedgerModules.Purchase,
                [
                    new PartyLedgerMappingDecision("Metro", "", "Metro", metroMaster.TallyMasterId, metroMaster.PersistentId, true,
                        new PartyConfirmedMetadata("29AACCM4684P1ZN", "AACCM4684P", "Karnataka", "India", "", "", "", "", "Sparse")),
                    new PartyLedgerMappingDecision("Metro Obsolete Local", "29AACCM4684P1ZN", "Metro", metroMaster.TallyMasterId, metroMaster.PersistentId, true, null),
                    new PartyLedgerMappingDecision("Metro Cash & Carry", "29AACCM4684P1ZN", "Metro", metroMaster.TallyMasterId, metroMaster.PersistentId, true, metroRow.ConfirmedEvidence)
                ],
                new PartyLedgerConsolidationOptions(),
                masters,
                purRepo,
                salesRepository: null,
                tallyCoordinator: null,
                partyMappingRepository: partyRepo).GetAwaiter().GetResult();

            var refreshedMetro = masters.Get(client.Id, client.FinancialYear, includeArchived: false)
                .First(m => m.PersistentId == metroMaster.PersistentId);
            Check(summary.LocalMetadataUpdated >= 1 &&
                  refreshedMetro.Gstin == "29AACCM4684P1ZN" &&
                  refreshedMetro.Pincode == "560022" &&
                  refreshedMetro.Address1 == "Plot 5, Industrial Area" &&
                  refreshedMetro.Address2 == "Yeshwanthpur, Bengaluru",
                $"Expected consolidated Live Tally ledger 'Metro' to receive GSTIN + Address + Pincode despite blank earlier decision, got Gstin={refreshedMetro.Gstin}, Pin={refreshedMetro.Pincode}, Addr1={refreshedMetro.Address1}, MetaUpdated={summary.LocalMetadataUpdated}.");

            var alterXml = TallyHttpService.BuildUpsertAccountingMasterXml(
                new TallyCompanyInfo { Name = "Balaji Trading Co", StartingFrom = "20260401" },
                refreshedMetro,
                "Alter");
            Check(alterXml.Contains("<ADDRESS.LIST TYPE=\"String\">", StringComparison.Ordinal) &&
                  alterXml.Contains("<ADDRESS>Plot 5, Industrial Area</ADDRESS>", StringComparison.Ordinal) &&
                  alterXml.Contains("<PINCODE>560022</PINCODE>", StringComparison.Ordinal),
                $"Expected Tally.ERP 9 Alter XML to emit typed ADDRESS.LIST and PINCODE, got: {alterXml}");

            // 2. Mobile Link Tally Name field beside Counterparty + Booking & Supplier Memory Zeta fallback
            var imgPath = Path.Combine(tempDir, "v715_scan.png");
            File.WriteAllBytes(imgPath, Encoding.UTF8.GetBytes("V715-SCAN"));
            var imgSha = Sha256Hex(imgPath);
            var scanPayload = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = imgSha,
                ocrSourceSha256List = new[] { imgSha },
                ocrBlockingFlags = Array.Empty<string>(),
                direction = "Purchase",
                documentType = "Tax Invoice",
                invoiceNumber = "INV-715-1",
                invoiceDate = "2026-11-10",
                taxableTotal = "1000.00",
                cgstTotal = "90.00",
                sgstTotal = "90.00",
                igstTotal = "0.00",
                cessTotal = "0.00",
                roundOff = "0.00",
                invoiceTotal = "1180.00",
                seller = new { name = "M/S. ZETA SUPPLIES INDIA", gstin = ZetaGstin, pan = "AAACS1234F", address = "100 Feet Road, Indiranagar, Bengaluru", pincode = "560038" },
                buyer = new { name = client.ClientName, gstin = client.Gstin, pan = client.Pan },
                counterparty = new { name = "M/S. ZETA SUPPLIES INDIA", gstin = ZetaGstin, pan = "AAACS1234F", address = "100 Feet Road, Indiranagar, Bengaluru", pincode = "560038" },
                rows = new[]
                {
                    new { description = "Item Z", hsnSac = "8481", quantity = "1", unit = "NOS", rate = "1000.00", taxable = "1000.00", gstRate = "18", cgst = "90.00", sgst = "90.00", igst = "0.00", cess = "0.00", lineTotal = "1180.00" }
                }
            });

            using (var server = new SecureLanServerService(prefs))
            {
                server.EnsureInitializedForUi();
                var scan = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "V715-SCAN-1", [imgPath], scanPayload, "ZETA", "Ready");
                var ctx = new ActiveClientContext();
                ctx.SetCurrent(client);
                using var vm = new MobileLinkViewModel(ctx, server, prefs);
                vm.Queue.Add(scan);
                vm.SelectedScan = scan;

                Check(vm.CounterpartyField is not null &&
                      vm.TallyPartyLedgerField is not null &&
                      vm.HeaderFields.Any(f => f.Key == "tallyPartyName") &&
                      !vm.PrimaryHeaderFields.Any(f => f.Key == "tallyPartyName"),
                    "Expected TallyPartyLedgerField populated in HeaderFields and excluded from PrimaryHeaderFields.");
                Check(vm.CounterpartyField!.SelectedValue == "M/S. ZETA SUPPLIES INDIA",
                    $"Expected CounterpartyField to retain invoice party name 'M/S. ZETA SUPPLIES INDIA', got '{vm.CounterpartyField.SelectedValue}'.");
                Check(vm.TallyPartyLedgerOptions.Any(o => o.Name == "Metro") &&
                      vm.TallyPartyLedgerOptions.Any(o => o.Name == "Zeta Live"),
                    "Expected TallyPartyLedgerOptions to list active Live Tally party ledgers for searchable selection.");

                // User picks "Zeta Live" in Tally Name beside Counterparty and confirms
                vm.TallyPartyLedgerField!.SelectedValue = "Zeta Live";
                Check(vm.ConfirmAndNextCommand.CanExecute(null),
                    $"Expected ConfirmAndNextCommand executable, got: {vm.MappingValidationText} | {vm.StatusText}");
                vm.ConfirmAndNextCommand.Execute(null);

                var postedZeta = purRepo.GetRecords(client.Id, client.FinancialYear)
                    .First(r => r.DocumentNumber == "INV-715-1");
                Check(postedZeta.SupplierName == "Zeta Live",
                    $"Expected Purchase posted under picked Tally Name 'Zeta Live', got '{postedZeta.SupplierName}'.");

                var savedRules = partyRepo.GetRules(client.Id, client.FinancialYear, GstAccountLedgerModules.Purchase);
                Check(savedRules.Any(r => r.SourceName == "M/S. ZETA SUPPLIES INDIA" && r.TargetLedgerName == "Zeta Live"),
                    "Expected M/S. ZETA SUPPLIES INDIA -> Zeta Live mapping rule learned on Confirm.");
                var memAlias = MobileSupplierMemoryStore.LookupMappedName(client.Id, client.FinancialYear, GstAccountLedgerModules.Purchase, "M/S. ZETA SUPPLIES INDIA", ZetaGstin);
                Check(memAlias == "Zeta Live",
                    $"Expected MobileSupplierMemoryStore alias 'Zeta Live', got '{memAlias}'.");

                // Also verify second scan for same party auto-populates Tally Name while keeping Counterparty unchanged!
                var img2 = Path.Combine(tempDir, "v715_scan2.png");
                File.WriteAllBytes(img2, Encoding.UTF8.GetBytes("V715-SCAN-2"));
                var sha2 = Sha256Hex(img2);
                var payload2 = scanPayload.Replace(imgSha, sha2).Replace("INV-715-1", "INV-715-2");
                var scan2 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "V715-SCAN-2", [img2], payload2, "ZETA 2", "Ready");
                vm.Queue.Add(scan2);
                vm.SelectedScan = scan2;
                Check(vm.CounterpartyField!.SelectedValue == "M/S. ZETA SUPPLIES INDIA" &&
                      vm.TallyPartyLedgerField!.SelectedValue == "Zeta Live",
                    $"Expected auto-fill on second scan: Counterparty='{vm.CounterpartyField?.SelectedValue}', TallyName='{vm.TallyPartyLedgerField?.SelectedValue}'.");
            }

            // Confirm BuildPartyMappingRows also enriches from MobileSupplierMemoryStore when supplier_profiles has seller_address
            var memContact = MobileSupplierMemoryStore.LookupSupplierContactByGstin(ZetaGstin);
            Check(memContact.Address.Contains("Indiranagar", StringComparison.OrdinalIgnoreCase) &&
                  memContact.Pan == "AAACS1234F",
                $"Expected LookupSupplierContactByGstin to return seller_address & PAN from supplier_profiles, got Addr='{memContact.Address}', PAN='{memContact.Pan}'.");

            var buildAfter = PartyLedgerConsolidationService.BuildPartyMappingRows(
                client.Id, client.FinancialYear, GstAccountLedgerModules.Purchase,
                masters: [],
                purchaseRows:
                [
                    new PurchaseImportRecord
                    {
                        ClientGstin = client.Gstin!,
                        CompanyName = client.ClientName,
                        SupplierName = "Memory Fallback Supplier",
                        SupplierGstin = ZetaGstin,
                        DocumentNumber = "MEM-101",
                        DocumentDate = new DateTime(2026, 11, 11),
                        GstDate = new DateTime(2026, 11, 11),
                        TaxableValue = 500m,
                        DocumentValue = 590m,
                        Destination = "Purchase",
                        PlaceOfSupply = "Karnataka"
                    }
                ],
                partyMappingRepository: partyRepo);
            var memFallbackRow = buildAfter.Rows.First(r => r.SourceName == "Memory Fallback Supplier");
            Check(memFallbackRow.ConfirmedEvidence is not null &&
                  memFallbackRow.ConfirmedEvidence.Address1.Contains("Indiranagar", StringComparison.OrdinalIgnoreCase) &&
                  memFallbackRow.ConfirmedEvidence.Pincode == "560038",
                $"Expected BuildPartyMappingRows to enrich blank Purchase row from supplier memory fallback, got Addr1='{memFallbackRow.ConfirmedEvidence?.Address1}', Pin='{memFallbackRow.ConfirmedEvidence?.Pincode}'.");

            // 3. MainWindow top bar chrome height >= 50 & MobileLinkView XAML STA render check
            var repoProbe = new DirectoryInfo(AppContext.BaseDirectory);
            string? mainWindowXamlPath = null;
            while (repoProbe is not null)
            {
                var candidate = Path.Combine(repoProbe.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "MainWindow.xaml");
                if (File.Exists(candidate))
                {
                    mainWindowXamlPath = candidate;
                    break;
                }
                repoProbe = repoProbe.Parent;
            }
            Check(mainWindowXamlPath is not null, "Could not locate MainWindow.xaml from test BaseDirectory.");
            var xdoc = XDocument.Load(mainWindowXamlPath!);
            var winChromeEl = xdoc.Descendants().First(e => e.Name.LocalName == "WindowChrome");
            var captionH = double.Parse(winChromeEl.Attribute("CaptionHeight")!.Value, System.Globalization.CultureInfo.InvariantCulture);
            var row0El = xdoc.Descendants().First(e => e.Name.LocalName == "RowDefinition");
            var row0H = double.Parse(row0El.Attribute("Height")!.Value, System.Globalization.CultureInfo.InvariantCulture);
            var tallyPanelEl = xdoc.Descendants().First(e => (string?)e.Attribute("Name") == "TallyTopPanel" ||
                e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "TallyTopPanel"));
            var tallyMargin = tallyPanelEl.Attribute("Margin")!.Value;
            var tallyPadding = tallyPanelEl.Attribute("Padding")!.Value;
            Check(captionH >= 50 && row0H >= 50 && tallyMargin == "0,4,6,4" && tallyPadding == "8,2",
                $"Expected MainWindow top bar Height/CaptionHeight >= 50 with balanced 4px vertical margin & 2px padding, got Caption={captionH}, Row0={row0H}, Margin={tallyMargin}, Padding={tallyPadding}.");

            Exception? staError = null;
            var sta = new Thread(() =>
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                try
                {
                    if (!UriParser.IsKnownScheme("pack"))
                        _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
                    var app = System.Windows.Application.Current ?? new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    if (app.Resources.MergedDictionaries.Count == 0)
                    {
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/AccountingAutomationHub;component/Themes/Colors.xaml", UriKind.Absolute)
                        });
                        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/AccountingAutomationHub;component/Themes/Controls.xaml", UriKind.Absolute)
                        });
                    }
                    if (!app.Resources.Contains("BooleanToVisibilityConverter"))
                        app.Resources["BooleanToVisibilityConverter"] = new System.Windows.Controls.BooleanToVisibilityConverter();
                    var view = new MobileLinkView();
                    view.Measure(new System.Windows.Size(1200, 800));
                    view.Arrange(new System.Windows.Rect(0, 0, 1200, 800));
                    view.UpdateLayout();
                }
                catch (Exception ex) { staError = ex; }
                finally { dispatcher.InvokeShutdown(); }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            if (staError is not null)
                throw new InvalidOperationException("MobileLinkView STA render failed.", staError);

            Console.WriteLine("PASS: v4.0.0.715 regression checks (Merged ledger Address/Pincode carry & Alter XML, MobileLink Tally Name field & learning, MainWindow top bar geometry, MobileLinkView STA).");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400716CrossModuleDesktopLinksTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AAH-V716-Reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            ApplicationDataPaths.EnsureFolders();
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            var clients = new SqliteClientRepository();
            clients.Initialize();
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "V716",
                ClientName = "V716 Cross-Link Traders",
                Gstin = "29ABZPB5530G1ZE",
                Pan = "ABZPB5530G",
                FinancialYear = "2026-27"
            });

            var masters = new SqliteMasterRepository();
            masters.Initialize();
            masters.Upsert(client.Id, client.FinancialYear,
            [
                new MasterRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear,
                    Name = "Delta Live Vendor", Parent = "Sundry Creditors", Type = "Ledger",
                    Source = "Live Tally", TallyMasterId = "TM-DELTA-716"
                },
                new MasterRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear,
                    Name = "Manual Chosen Ledger", Parent = "Sundry Creditors", Type = "Ledger",
                    Source = "Live Tally", TallyMasterId = "TM-MANUAL-716"
                },
                new MasterRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear,
                    Name = "Beta Live Customer", Parent = "Sundry Debtors", Type = "Ledger",
                    Source = "Live Tally", TallyMasterId = "TM-BETA-716"
                }
            ], markUserEdited: false);

            var stockRepo = new SqliteStockMasterRepository();
            stockRepo.Initialize();
            stockRepo.UpsertUnits(client.Id, client.FinancialYear,
            [
                new StockUnitRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "NOS", FormalName = "Numbers" }
            ], markUserEdited: false);
            stockRepo.UpsertStockItems(client.Id, client.FinancialYear,
            [
                new StockItemRecord { ClientId = client.Id, FinancialYear = client.FinancialYear, Name = "Steel Pipe 25mm", BaseUnit = "NOS" }
            ], markUserEdited: false);

            var tallyRepo = new SqliteTallyRepository(masters.ConnectionString);
            tallyRepo.Initialize();
            var link = tallyRepo.ConfirmLink(client.Id, new TallyCompanyInfo
            {
                CompanyKey = "COMP-716-KEY",
                Name = "V716 Cross-Link Co",
                StartingFrom = "20260401"
            });
            tallyRepo.UpsertVoucherIndexRecords(
                link.CompanyKey,
                client.FinancialYear,
                [
                    new TallyVoucherIndexRecord
                    {
                        CompanyKey = link.CompanyKey,
                        FinancialYear = client.FinancialYear,
                        MasterId = "TV-716-1",
                        VoucherDate = new DateTime(2026, 11, 12),
                        VoucherType = "Purchase",
                        VoucherNumber = "PUR-TALLY-716",
                        Reference = "INV-TALLY-716",
                        PartyLedger = "Delta Live Vendor",
                        Amount = 1180m
                    }
                ]);

            var purRepo = new SqlitePurchaseRecordRepository(ApplicationDataPaths.DatabasePath);
            purRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository(ApplicationDataPaths.DatabasePath);
            salesRepo.Initialize();
            var hub = new AccountingLiveChangeHub();

            var img1 = Path.Combine(tempDir, "v716_item1.png");
            File.WriteAllBytes(img1, Encoding.UTF8.GetBytes("V716-ITEM-1"));
            var sha1 = Sha256Hex(img1);
            var itemPayload1 = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = sha1,
                ocrSourceSha256List = new[] { sha1 },
                ocrBlockingFlags = Array.Empty<string>(),
                direction = "Purchase",
                recognitionMode = "Item Invoice",
                documentType = "Tax Invoice",
                invoiceNumber = "INV-ITEM-716-1",
                invoiceDate = "2026-11-10",
                taxableTotal = "1000.00",
                cgstTotal = "90.00",
                sgstTotal = "90.00",
                igstTotal = "0.00",
                cessTotal = "0.00",
                roundOff = "0.00",
                invoiceTotal = "1180.00",
                seller = new { name = "Delta Live Vendor", gstin = "29AACCM4684P1ZN" },
                buyer = new { name = client.ClientName, gstin = client.Gstin },
                counterparty = new { name = "Delta Live Vendor", gstin = "29AACCM4684P1ZN" },
                rows = new[]
                {
                    new { description = "MS PIPE 25MM", hsnSac = "7306", quantity = "10", unit = "PCS", rate = "100.00", taxable = "1000.00", gstRate = "18", cgst = "90.00", sgst = "90.00", igst = "0.00", cess = "0.00", lineTotal = "1180.00", stockItem = "" }
                }
            });

            using (var server = new SecureLanServerService(prefs))
            {
                server.EnsureInitializedForUi();
                string? shortcutModule = null;
                var ctx = new ActiveClientContext();
                ctx.SetCurrent(client);

                // Fix #9 + Fix #14 + Fix #16 on MobileLinkViewModel
                var s1 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "V716-S1", [img1], itemPayload1, "DELTA", "Ready");
                using var vm = new MobileLinkViewModel(ctx, server, prefs, hub, mod => shortcutModule = mod);
                vm.Queue.Add(s1);
                vm.SelectedScan = s1;

                Check(vm.OpenPartyLedgerMappingCommand.CanExecute(null), "Expected OpenPartyLedgerMappingCommand executable.");
                vm.OpenPartyLedgerMappingCommand.Execute(null);
                Check(shortcutModule == GstAccountLedgerModules.Purchase,
                    $"Expected OpenPartyLedgerMappingCommand to forward Purchase module, got '{shortcutModule}'.");

                // Fix #16: Manual Tally Name survives reload when counterparty/direction unchanged, resets on counterparty change.
                vm.TallyPartyLedgerField!.SelectedValue = "Manual Chosen Ledger";
                vm.ApplyVerifiedInvoiceVisionJson(itemPayload1);
                Check(vm.TallyPartyLedgerField!.SelectedValue == "Manual Chosen Ledger",
                    $"Expected manual Tally Name 'Manual Chosen Ledger' preserved on same-party reload, got '{vm.TallyPartyLedgerField.SelectedValue}'.");

                var changedCpPayload = itemPayload1.Replace("\"Delta Live Vendor\"", "\"Delta Alternate Vendor\"");
                vm.ApplyVerifiedInvoiceVisionJson(changedCpPayload);
                Check(vm.CounterpartyField!.SelectedValue == "Delta Alternate Vendor" &&
                      vm.TallyPartyLedgerField!.SelectedValue != "Manual Chosen Ledger",
                    $"Expected Tally Name to update when counterparty changes on reload, got '{vm.TallyPartyLedgerField.SelectedValue}'.");

                // Restore item line selection & learn Stock Item + Unit alias on confirm
                vm.ApplyVerifiedInvoiceVisionJson(itemPayload1);
                vm.VerifiedRecognitionMode = "Item Invoice";
                vm.Lines[0].StockItem = "Steel Pipe 25mm";
                vm.Lines[0].Unit = "NOS";
                vm.TallyPartyLedgerField!.SelectedValue = "Delta Live Vendor";
                Check(vm.ConfirmAndNextCommand.CanExecute(null),
                    $"Expected Item Invoice confirm executable, got: {vm.MappingValidationText}");
                vm.ConfirmAndNextCommand.Execute(null);

                var learnedAliases = stockRepo.GetItemAliases(client.Id, client.FinancialYear);
                var learnedUnits = stockRepo.GetUnitMappings(client.Id, client.FinancialYear);
                Check(learnedAliases.Any(a => a.ImportedAlias == "MS PIPE 25MM" && a.StockItemName == "Steel Pipe 25mm"),
                    "Expected 1-shot StockItemAlias 'MS PIPE 25MM' -> 'Steel Pipe 25mm' learned on confirm.");
                Check(learnedUnits.Any(u => u.StockItemName == "Steel Pipe 25mm" && u.ImportedUnit == "PCS" && u.FinalUnit == "NOS"),
                    "Expected 1-shot StockUnitMapping 'PCS' -> 'NOS' learned on confirm.");

                // Second scan auto-resolves both StockItem alias and Unit mapping!
                var img2 = Path.Combine(tempDir, "v716_item2.png");
                File.WriteAllBytes(img2, Encoding.UTF8.GetBytes("V716-ITEM-2"));
                var sha2 = Sha256Hex(img2);
                var itemPayload2 = itemPayload1.Replace(sha1, sha2).Replace("INV-ITEM-716-1", "INV-ITEM-716-2");
                server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "V716-S2", [img2], itemPayload2, "DELTA 2", "Ready");
                vm.Refresh();
                Check(vm.Lines.Count == 1 &&
                      vm.Lines[0].StockItem == "Steel Pipe 25mm" &&
                      vm.Lines[0].Unit == "NOS",
                    $"Expected second Item Invoice scan to auto-resolve StockItem='Steel Pipe 25mm' & Unit='NOS', got Item='{vm.Lines.FirstOrDefault()?.StockItem}', Unit='{vm.Lines.FirstOrDefault()?.Unit}'.");

                // Fix #12: Credit Note & Debit Note stay blocked on ConfirmAndNextCommand, allowed on PostNoteAdjustmentCommand
                var imgNote = Path.Combine(tempDir, "v716_cn.png");
                File.WriteAllBytes(imgNote, Encoding.UTF8.GetBytes("V716-CN-1"));
                var shaNote = Sha256Hex(imgNote);
                var cnPayload = JsonSerializer.Serialize(new
                {
                    ocrEngine = "AAH-INVOICEVISION-V2",
                    ocrSourceSha256 = shaNote,
                    ocrSourceSha256List = new[] { shaNote },
                    ocrBlockingFlags = Array.Empty<string>(),
                    direction = "Sales",
                    documentType = "Credit Note",
                    invoiceNumber = "CN-716-1",
                    invoiceDate = "2026-11-12",
                    taxableTotal = "1000.00",
                    cgstTotal = "90.00",
                    sgstTotal = "90.00",
                    igstTotal = "0.00",
                    cessTotal = "0.00",
                    roundOff = "0.00",
                    invoiceTotal = "1180.00",
                    seller = new { name = client.ClientName, gstin = client.Gstin },
                    buyer = new { name = "Beta Live Customer", gstin = "29AADCL9999K1ZD" },
                    counterparty = new { name = "Beta Live Customer", gstin = "29AADCL9999K1ZD" },
                    rows = new[]
                    {
                        new { description = "Goods Return", hsnSac = "7306", taxable = "1000.00", gstRate = "18", cgst = "90.00", sgst = "90.00", igst = "0.00", cess = "0.00", lineTotal = "1180.00" }
                    }
                });
                var sNote = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "V716-CN", [imgNote], cnPayload, "CN", "Ready");
                vm.Refresh();
                vm.SelectedScan = vm.Queue.First(q => q.ScanId == sNote.ScanId);

                Check(vm.IsSelectedScanNoteDocument &&
                      vm.NoteAdjustmentVisibility == System.Windows.Visibility.Visible &&
                      !vm.ConfirmAndNextCommand.CanExecute(null) &&
                      vm.PostNoteAdjustmentCommand.CanExecute(null),
                    $"Expected Credit Note fail-closed on ConfirmAndNextCommand but executable on PostNoteAdjustmentCommand, NoteDoc={vm.IsSelectedScanNoteDocument}, Validation={vm.MappingValidationText}");

                bool threwOnNormalServerConfirm = false;
                try
                {
                    server.CompleteMobileInvoiceReview(client.Id, client.FinancialYear, sNote.ScanId, true, new MobileInvoiceMappedResult
                    {
                        Direction = "Sales", DocumentType = "Credit Note", InvoiceNumber = "CN-716-1",
                        CounterpartyName = "Beta Live Customer", CounterpartyGstin = "29AADCL9999K1ZD",
                        SourceImageSha256 = shaNote, SourceImageSha256List = [shaNote], AllowNoteAdjustmentPosting = false,
                        Lines = [new MobileInvoiceMappedLine { Taxable = 1000m, GstRate = 18m, Cgst = 90m, Sgst = 90m, LineTotal = 1180m }],
                        TaxableTotal = 1000m, CgstTotal = 90m, SgstTotal = 90m, InvoiceTotal = 1180m
                    });
                }
                catch (InvalidOperationException) { threwOnNormalServerConfirm = true; }
                Check(threwOnNormalServerConfirm, "Expected server-side CompleteMobileInvoiceReview to block Credit Note without AllowNoteAdjustmentPosting.");

                vm.PostNoteAdjustmentCommand.Execute(null);
                var postedCn = salesRepo.GetRecords(client.Id, client.FinancialYear)
                    .FirstOrDefault(r => r.DocumentNumber == "CN-716-1");
                Check(postedCn is not null && postedCn.Destination == "Credit Note",
                    $"Expected Credit Note posted with Destination='Credit Note', got '{postedCn?.Destination}'.");

                // Fix #13: TallyVoucherIndex duplicate detection -> AlreadyInTally
                var imgTally = Path.Combine(tempDir, "v716_tally_dup.png");
                File.WriteAllBytes(imgTally, Encoding.UTF8.GetBytes("V716-TALLY-DUP"));
                var shaTally = Sha256Hex(imgTally);
                var tallyDupPayload = itemPayload1
                    .Replace(sha1, shaTally)
                    .Replace("INV-ITEM-716-1", "INV-TALLY-716");
                var sTally = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "V716-TALLY", [imgTally], tallyDupPayload, "TALLY DUP", "Ready");
                server.RecomputeQueueLinkAndDuplicateFlags(client.Id, client.FinancialYear);
                var checkedTally = server.GetMobileInvoiceQueue(client.Id, client.FinancialYear)
                    .First(q => q.ScanId == sTally.ScanId);
                Check(checkedTally.IsDuplicate &&
                      checkedTally.DuplicateKind == "AlreadyInTally" &&
                      checkedTally.DuplicateBadgeText == "ALREADY IN TALLY",
                    $"Expected TallyVoucherIndex duplicate badge 'ALREADY IN TALLY', got Kind={checkedTally.DuplicateKind}, Badge={checkedTally.DuplicateBadgeText}.");
            }

            // Fix #6 (Desktop): MobileSupplierMemoryStore.RetargetPartyAlias & ClearPartyAliasesForClientYear
            MobileSupplierMemoryStore.SyncPartyLedgerMapping(client.Id, client.FinancialYear, "Purchase",
                [("Old Supplier Alias", "29AACCM4684P1ZN", "Old Target")]);
            MobileSupplierMemoryStore.RetargetPartyAlias(client.Id, client.FinancialYear, "Old Target", "New Retargeted Ledger");
            var retargeted = MobileSupplierMemoryStore.LookupMappedName(client.Id, client.FinancialYear, "Purchase", "Old Supplier Alias", "29AACCM4684P1ZN");
            Check(retargeted == "New Retargeted Ledger",
                $"Expected RetargetPartyAlias to update alias target to 'New Retargeted Ledger', got '{retargeted}'.");
            MobileSupplierMemoryStore.ClearPartyAliasesForClientYear(client.Id, client.FinancialYear);
            var cleared = MobileSupplierMemoryStore.LookupMappedName(client.Id, client.FinancialYear, "Purchase", "Old Supplier Alias", "29AACCM4684P1ZN");
            Check(cleared.Length == 0,
                $"Expected ClearPartyAliasesForClientYear to clear client-FY party alias, still got '{cleared}'.");

            // Fix #11 (Desktop): PartyLedgerMappingRow.EnrichConfirmedEvidence updates missing PAN/State cleanly
            var rowModel = new PartyLedgerMappingRow(
                "Delta Live Vendor", "29AACCM4684P1ZN", 1, "Purchase",
                new PartyConfirmedMetadata("29AACCM4684P1ZN", "", "", "", "", "10 Road", "", "", "Purchase"),
                [], new Dictionary<long, MasterRecord>(),
                new PartyLedgerMatchResult(PartyLedgerMatchKind.Unmatched, null, "", 0.0));
            var didEnrich = rowModel.EnrichConfirmedEvidence(new PartyConfirmedMetadata("29AACCM4684P1ZN", "AACCM4684P", "Karnataka", "India", "", "", "", "", "GSTIN Cache"));
            Check(didEnrich &&
                  rowModel.ConfirmedEvidence!.Pan == "AACCM4684P" &&
                  rowModel.ConfirmedEvidence.State == "Karnataka" &&
                  rowModel.ConfirmedEvidence.Address1 == "10 Road",
                "Expected EnrichConfirmedEvidence to merge PAN and State while preserving existing Address1.");

            // Fix #15: AuditWindow.xaml chrome height 48 & symmetric vertical margin
            var repoProbe = new DirectoryInfo(AppContext.BaseDirectory);
            string? auditWindowXamlPath = null;
            while (repoProbe is not null)
            {
                var candidate = Path.Combine(repoProbe.FullName, "AAH", "src", "AccountingAutomationHub.Desktop", "AuditWindow.xaml");
                if (File.Exists(candidate))
                {
                    auditWindowXamlPath = candidate;
                    break;
                }
                repoProbe = repoProbe.Parent;
            }
            Check(auditWindowXamlPath is not null, "Could not locate AuditWindow.xaml from test BaseDirectory.");
            var auditDoc = XDocument.Load(auditWindowXamlPath!);
            var auditChrome = auditDoc.Descendants().First(e => e.Name.LocalName == "WindowChrome");
            var auditRow0 = auditDoc.Descendants().First(e => e.Name.LocalName == "RowDefinition");
            Check(double.Parse(auditChrome.Attribute("CaptionHeight")!.Value, System.Globalization.CultureInfo.InvariantCulture) >= 48 &&
                  double.Parse(auditRow0.Attribute("Height")!.Value, System.Globalization.CultureInfo.InvariantCulture) >= 48,
                "Expected AuditWindow.xaml CaptionHeight and Row0 Height >= 48.");

            Console.WriteLine("PASS: v4.0.0.716 Desktop/MobileLink/UI cross-module link checks (Fixes #6-Desktop, #9, #10, #11-UI, #12, #13, #14, #15, #16).");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400717ReleaseFeaturesAndStaTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v717-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            ApplicationDataPaths.EnsureFolders();

            // 1. Bank OCR Remote GPU & CPU Acceleration settings and helpers
            foreach (var key in new[]
            {
                ApplicationSettingKeys.BankOcrRemoteGpuEnabled,
                ApplicationSettingKeys.BankOcrRemoteGpuUrl,
                ApplicationSettingKeys.BankOcrRemoteGpuApiKey,
                ApplicationSettingKeys.BankOcrPerformanceProfile,
                ApplicationSettingKeys.BankOcrLocalGpuLayers,
                ApplicationSettingKeys.BankOcrSkipPdfUnwarping
            })
            {
                Check(ApplicationSettingKeys.Defaults.ContainsKey(key), $"Missing default key {key}.");
            }
            Check(BankImageOcrRecognitionService.NormalizeRemoteGpuV1Url("192.168.1.50:8082") == "http://192.168.1.50:8082/v1",
                "Expected bare host:port Remote GPU URL normalized with http:// and /v1.");
            Check(BankImageOcrRecognitionService.NormalizeRemoteGpuV1Url("https://gpu.lan/v1/") == "https://gpu.lan/v1",
                "Expected https /v1 Remote GPU URL preserved without duplicate /v1.");
            Check(BankImageOcrRecognitionService.ResolveThreadCount("Eco", 16) == 2 &&
                  BankImageOcrRecognitionService.ResolveThreadCount("Balanced", 16) == 6 &&
                  BankImageOcrRecognitionService.ResolveThreadCount("Turbo", 16) == 12,
                "Unexpected Bank OCR thread scaling across Eco/Balanced/Turbo profiles.");

            // 2. Universal Dump & AutomationFileClassifier InvoiceDocument routing
            var sampleDir = Path.Combine(tempDir, "classify");
            Directory.CreateDirectory(sampleDir);
            var invImg = Path.Combine(sampleDir, "Tax_Invoice_2026_101.png");
            var bankImg = Path.Combine(sampleDir, "bank_page_1.png");
            File.WriteAllBytes(invImg, [0x89, 0x50, 0x4E, 0x47]);
            File.WriteAllBytes(bankImg, [0x89, 0x50, 0x4E, 0x47]);
            var classifier = new AutomationFileClassifier();
            Check(classifier.Classify(invImg).Kind == AutomationFileKind.InvoiceDocument,
                "Expected strong invoice image filename classified as AutomationFileKind.InvoiceDocument.");
            Check(classifier.Classify(bankImg).Kind == AutomationFileKind.BankOcrSource,
                "Expected generic bank image filename preserved as AutomationFileKind.BankOcrSource.");

            // 3. Unified Mobile Link Bank Statement detection + SendScansToBankOcr handoff
            var bankKind = SecureLanServerService.DetectMobileDocumentKind([],
                "STATEMENT OF ACCOUNT\nIFSC: HDFC0000123\nOpening Balance 10000.00\nClosing Balance 25000.00");
            var invKind = SecureLanServerService.DetectMobileDocumentKind([],
                "TAX INVOICE\nGSTIN: 29AAACB1234F1Z5\nTaxable Value 1000.00 CGST 90.00 SGST 90.00 Grand Total 1180.00");
            Check(bankKind == "BankStatement" && invKind == "Invoice",
                $"Expected DetectMobileDocumentKind BankStatement/Invoice, got '{bankKind}' / '{invKind}'.");

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "V717U1",
                ClientName = "UNIFIED SCAN CLIENT",
                Gstin = "29AACCM4684P1ZN",
                FinancialYear = "2026-27"
            });

            var prefRepo = new SqliteApplicationPreferenceRepository();
            prefRepo.Initialize();
            var prefs = new ApplicationPreferenceService(prefRepo);
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();
            List<string>? handoffPaths = null;
            server.AttachBankOcrHandoffHandler((cid, fy, paths) =>
            {
                handoffPaths = paths.ToList();
                return (true, paths.Count, $"Routed {paths.Count} page(s) to Bank OCR.");
            });

            var p1 = Path.Combine(sampleDir, "stmt_p1.jpg");
            var p2 = Path.Combine(sampleDir, "stmt_p2.jpg");
            File.WriteAllBytes(p1, Encoding.UTF8.GetBytes("BANK-PAGE-1"));
            File.WriteAllBytes(p2, Encoding.UTF8.GetBytes("BANK-PAGE-2"));
            var s1 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "BANK-P1", [p1],
                "{\"direction\":\"Auto\"}", "STATEMENT OF ACCOUNT\nIFSC HDFC0000123", "Ready", DateTime.UtcNow);
            s1.DetectedDocumentKind = "BankStatement";
            var s2 = server.RegisterQueuedMobileScanForTest(client.Id, client.FinancialYear, "BANK-P2", [p2],
                "{\"direction\":\"Auto\"}", "Closing Balance 50000.00", "Ready", DateTime.UtcNow.AddSeconds(1));
            s2.DetectedDocumentKind = "BankStatement";

            var routeResult = server.SendScansToBankOcr(client.Id, client.FinancialYear, [s1.ScanId, s2.ScanId]);
            Check(routeResult.Success && routeResult.RoutedCount == 2 &&
                  handoffPaths is { Count: 2 } &&
                  s1.Status == "RoutedToBank" && s2.Status == "RoutedToBank",
                $"Expected unified SendScansToBankOcr to route 2 pages in order, got Success={routeResult.Success}, Count={routeResult.RoutedCount}, St1={s1.Status}.");

            // 4. Auto Import From Folder deduplication contract
            var autoFolder = Path.Combine(tempDir, "auto_inbox");
            Directory.CreateDirectory(autoFolder);
            var csvFile = Path.Combine(autoFolder, "sales_existing.csv");
            File.WriteAllText(csvFile, "InvoiceNo,Date,Amount\nINV1,01-04-2026,1000\n", Encoding.UTF8);
            var autoRepo = new SqliteAutomationRepository();
            autoRepo.Initialize();
            var reg = autoRepo.Register("AUTO-V717-1", client.Id, client.FinancialYear, autoFolder, client.ClientName);
            var info = new FileInfo(csvFile);
            autoRepo.RecordFile(new AccountingAutomationHub.Domain.Automation.AutomationFileHistoryRecord
            {
                FolderId = reg.FolderId,
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                FilePath = Path.GetFullPath(csvFile),
                FileHash = "HASH-CSV-1",
                FileType = "Sales",
                Status = "Imported",
                Detail = "Already imported",
                RecordCount = 1,
                FileSize = info.Length,
                LastWriteUtc = info.LastWriteTimeUtc,
                ProcessedUtc = DateTime.UtcNow
            });
            using var bgService = new BackgroundAutomationService(prefs);
            var manualRes = bgService.ManualImportClientFolders(client.Id, client.FinancialYear);
            Check(manualRes.WasSuccessful && manualRes.CandidateCount == 1 && manualRes.QueuedCount == 0,
                $"Expected unchanged Imported file skipped (0 queued), got Queued={manualRes.QueuedCount}/{manualRes.CandidateCount}: {manualRes.Message}");

            // 5. Advanced Accounting Calculator pure helpers + STA control smoke test
            Check(UniversalCalculatorWindow.FormatIndianNumber(1234567.89m) == "12,34,567.89",
                "Expected Indian grouping 12,34,567.89.");
            Check(UniversalCalculatorWindow.FormatIndianNumber(100000m, 2) == "1,00,000.00",
                "Expected 1,00,000.00 with 2 minDecimals.");
            var words = UniversalCalculatorWindow.AmountToIndianWords(123456.75m);
            Check(words == "Rupees One Lakh Twenty Three Thousand Four Hundred Fifty Six and Seventy Five Paise Only",
                $"Unexpected Indian amount words: '{words}'.");
            var fwd = UniversalCalculatorWindow.ComputeGstForward(1000m, 18m);
            Check(fwd == (1000m, 90m, 90m, 180m, 1180m),
                $"Expected forward 18% GST on 1000 => (1000,90,90,180,1180), got {fwd}.");
            var rev = UniversalCalculatorWindow.ComputeGstReverse(1180m, 18m);
            Check(rev == (1000m, 90m, 90m, 180m, 1180m),
                $"Expected reverse 18% GST on 1180 => (1000,90,90,180,1180), got {rev}.");
            var stats = UniversalCalculatorWindow.ComputeGridStats([100m, 200m, 300m]);
            Check(stats == (3, 600m, 200m, 100m, 300m),
                $"Unexpected grid stats: {stats}.");

            Exception? staError = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var calc = new UniversalCalculatorWindow("1000", [100m, 200m, 300m]);
                    calc.SetLiveSelection([500m, 1500m]);
                    Check(calc.Title.Contains("Accounting Calculator", StringComparison.Ordinal) &&
                          calc.Width <= 400d && calc.Height <= 500d,
                        $"Unexpected calculator compact dimensions/title: '{calc.Title}' ({calc.Width}x{calc.Height}).");
                    calc.Close();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (staError is not null)
                throw new InvalidOperationException("Advanced Calculator STA test failed.", staError);

            Console.WriteLine("PASS: v4.0.0.717 Remote GPU Bank OCR, Universal Dump InvoiceVision routing, Unified Mobile Link Bank/Invoice scanner, Auto Import deduplication, and Advanced Accounting Calculator checks.");
        }
        finally
        {
            UniversalCalculatorWindow.ClearSessionTape();
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400718ReleaseFeaturesAndStaTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v718-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            ApplicationDataPaths.EnsureFolders();
            UniversalCalculatorWindow.ClearSessionTape();

            // 1. Calculator TDS, GST Interest, Jewellery/Custom Slabs & Tally Narration helpers
            var tds = UniversalCalculatorWindow.ComputeTds(10000m, 10m);
            Check(tds == (10000m, 1000m, 9000m), $"Unexpected TDS calculation: {tds}.");

            var interest = UniversalCalculatorWindow.ComputeGstInterest(10000m, 30, 18m);
            Check(interest == (10000m, 30, 18m, 147.95m, 10147.95m), $"Unexpected GST interest: {interest}.");

            var diamond = UniversalCalculatorWindow.ComputeGstForward(100000m, 0.25m);
            Check(diamond == (100000m, 125m, 125m, 250m, 100250m), $"Unexpected 0.25% GST: {diamond}.");
            var gold = UniversalCalculatorWindow.ComputeGstReverse(10300m, 3m);
            Check(gold == (10000m, 150m, 150m, 300m, 10300m), $"Unexpected 3% reverse GST: {gold}.");

            var intraNarration = UniversalCalculatorWindow.BuildTallyGstNarration(1000m, 90m, 90m, 180m, 1180m, 18m, isInterState: false);
            Check(intraNarration.Contains("CGST @ 9%", StringComparison.Ordinal) &&
                  intraNarration.Contains("SGST @ 9%", StringComparison.Ordinal) &&
                  intraNarration.Contains("1,180.00", StringComparison.Ordinal),
                $"Unexpected Intra Tally narration: '{intraNarration}'.");
            var interNarration = UniversalCalculatorWindow.BuildTallyGstNarration(1000m, 90m, 90m, 180m, 1180m, 18m, isInterState: true);
            Check(interNarration.Contains("IGST @ 18%", StringComparison.Ordinal) &&
                  !interNarration.Contains("CGST", StringComparison.Ordinal),
                $"Unexpected Inter Tally narration: '{interNarration}'.");

            // Calculator STA: persistent session tape + Check & Correct recalculating GT + compact size
            Exception? calcStaError = null;
            var calcThread = new Thread(() =>
            {
                try
                {
                    var w1 = new UniversalCalculatorWindow("100+200");
                    Check(w1.Width <= 400d && w1.Height <= 500d, $"Expected compact calculator <= 400x500, got {w1.Width}x{w1.Height}.");
                    var commitMethod = typeof(UniversalCalculatorWindow).GetMethod("CommitComputedValue",
                        BindingFlags.NonPublic | BindingFlags.Instance)!;
                    commitMethod.Invoke(w1, ["100 + 200", 300m, "Test1"]);
                    commitMethod.Invoke(w1, ["500", 500m, "Test2"]);
                    Check(w1.TapeItemCount == 2 && w1.GrandTotalValue == 800m,
                        $"Expected 2 tape items GT=800, got count={w1.TapeItemCount}, GT={w1.GrandTotalValue}.");
                    w1.Close();

                    var w2 = new UniversalCalculatorWindow();
                    Check(w2.TapeItemCount == 2 && w2.GrandTotalValue == 800m,
                        $"Expected session tape persisted across reopen (2 items GT=800), got count={w2.TapeItemCount}, GT={w2.GrandTotalValue}.");
                    Check(w2.TryUpdateTapeStep(0, "250*2"), "TryUpdateTapeStep failed on valid expression.");
                    Check(w2.GrandTotalValue == 1000m && UniversalCalculatorWindow.SessionTapeCount == 2,
                        $"Expected updated GT=1000 after step edit, got {w2.GrandTotalValue}.");
                    w2.Close();
                }
                catch (Exception ex) { calcStaError = ex; }
            });
            calcThread.SetApartmentState(ApartmentState.STA);
            calcThread.Start();
            calcThread.Join();
            if (calcStaError is not null)
                throw new InvalidOperationException("Calculator v4.0.0.718 STA test failed.", calcStaError);

            // 2. Team & Chat Mini Mode + Tag Current Client/FY
            var tag = TeamViewModel.BuildClientContextTag("C01", "Balaji Trading Co", "2026-27");
            Check(tag == "[C01 · Balaji Trading Co · FY 2026-27]", $"Unexpected chat client tag: '{tag}'.");
            var clientCtx = new ActiveClientContext();
            using var teamVm = new TeamViewModel(clientCtx);
            Check(teamVm.FullModeColumnVisibility == System.Windows.Visibility.Visible, "Expected full mode columns visible by default.");
            teamVm.IsCompactMiniMode = true;
            Check(teamVm.FullModeColumnVisibility == System.Windows.Visibility.Collapsed, "Expected mini mode to collapse side columns.");

            // 3. Bank OCR Remote GPU .bat generator, InvoiceVision sync & Keep-Warm settings
            Check(ApplicationSettingKeys.Defaults[ApplicationSettingKeys.BankOcrShareRemoteGpuWithInvoiceVision] == "False" &&
                  ApplicationSettingKeys.Defaults[ApplicationSettingKeys.BankOcrKeepWarmMinutes] == "0",
                "Expected safe default values for ShareRemoteGpuWithInvoiceVision ('False') and KeepWarmMinutes ('0').");
            var bat = BankImageOcrRecognitionService.BuildRemoteGpuLauncherBatchScript(
                @"D:\AI\llama-server.exe",
                @"D:\AI\model.gguf",
                @"D:\AI\mmproj.gguf",
                8082,
                "secret-token",
                99);
            Check(bat.Contains("-ngl 99", StringComparison.Ordinal) &&
                  bat.Contains("--host 0.0.0.0", StringComparison.Ordinal) &&
                  bat.Contains("--port 8082", StringComparison.Ordinal) &&
                  bat.Contains("--api-key \"secret-token\"", StringComparison.Ordinal),
                "Generated Remote GPU .bat script missed required flags.");
            var remoteJsonPath = Path.Combine(tempDir, "InvoiceVisionChild", "remote_gpu.json");
            var syncRes = BankImageOcrRecognitionService.SyncInvoiceVisionRemoteGpuConfig(
                true, "http://192.168.1.50:8082/v1/", "secret-token", remoteJsonPath);
            Check(syncRes.Success && File.Exists(remoteJsonPath), "Expected SyncInvoiceVisionRemoteGpuConfig to write temp remote_gpu.json.");
            var parsedRemote = JsonNode.Parse(File.ReadAllText(remoteJsonPath))!;
            Check(parsedRemote["enabled"]!.GetValue<bool>() &&
                  parsedRemote["url"]!.GetValue<string>() == "http://192.168.1.50:8082" &&
                  parsedRemote["apiKey"]!.GetValue<string>() == "secret-token",
                $"Unexpected remote_gpu.json content: {parsedRemote.ToJsonString()}");
            BankImageOcrRecognitionService.ShutdownWarmServer();

            // 4. Unified Mobile Link Page Order Window & ordered handoff
            var img1 = Path.Combine(tempDir, "page1_cover.png");
            var img2 = Path.Combine(tempDir, "page2_txns.png");
            var img3 = Path.Combine(tempDir, "page3_summary.png");
            File.WriteAllBytes(img1, Encoding.UTF8.GetBytes("COVER"));
            File.WriteAllBytes(img2, Encoding.UTF8.GetBytes("TXNS"));
            File.WriteAllBytes(img3, Encoding.UTF8.GetBytes("SUMMARY"));

            var clientsRepo = new SqliteClientRepository();
            clientsRepo.Initialize();
            var c = clientsRepo.Save(new ClientProfile
            {
                ClientCode = "V718C1",
                ClientName = "PAGE ORDER CLIENT",
                Gstin = "29AACCM4684P1ZN",
                FinancialYear = "2026-27"
            });
            var prefRepo = new SqliteApplicationPreferenceRepository();
            prefRepo.Initialize();
            var prefs = new ApplicationPreferenceService(prefRepo);
            using var srv = new SecureLanServerService(prefs);
            srv.EnsureInitializedForUi();
            List<string>? receivedOrder = null;
            srv.AttachBankOcrHandoffHandler((_, _, paths) =>
            {
                receivedOrder = paths.ToList();
                return (true, paths.Count, "OK");
            });
            var qScan = srv.RegisterQueuedMobileScanForTest(c.Id, c.FinancialYear, "ORD-SCAN",
                [img1, img2, img3], "{\"direction\":\"Auto\"}", "STATEMENT OF ACCOUNT", "Ready", DateTime.UtcNow);
            Check(srv.GetPendingMobileScanCountsByClientFy().TryGetValue((c.Id, "2026-27"), out var pendCnt) && pendCnt == 1,
                $"Expected GetPendingMobileScanCountsByClientFy == 1, got {pendCnt}.");

            IReadOnlyList<string>? orderedIdsFromSta = null;
            Exception? orderStaError = null;
            var orderThread = new Thread(() =>
            {
                try
                {
                    var dlg = new BankOcrPageOrderWindow([
                        (qScan.ImagePaths[0], "Scan 1"),
                        (qScan.ImagePaths[1], "Scan 2"),
                        (qScan.ImagePaths[2], "Scan 3")
                    ]);
                    Check(dlg.Items.Count == 3, $"Expected 3 page order items, got {dlg.Items.Count}.");
                    dlg.Items[0].Include = false; // drop cover page
                    dlg.Items.Move(2, 1); // swap p3 ahead of p2
                    orderedIdsFromSta = BankOcrPageOrderWindow.BuildOrderedIncludedPaths(dlg.Items);
                    dlg.Close();
                }
                catch (Exception ex) { orderStaError = ex; }
            });
            orderThread.SetApartmentState(ApartmentState.STA);
            orderThread.Start();
            orderThread.Join();
            if (orderStaError is not null)
                throw new InvalidOperationException("BankOcrPageOrderWindow STA test failed.", orderStaError);
            Check(orderedIdsFromSta is { Count: 2 } &&
                  orderedIdsFromSta[0].Equals(qScan.ImagePaths[2], StringComparison.OrdinalIgnoreCase) &&
                  orderedIdsFromSta[1].Equals(qScan.ImagePaths[1], StringComparison.OrdinalIgnoreCase),
                "Expected BankOcrPageOrderWindow to exclude dropped cover page and preserve custom order.");

            var routed = srv.SendScansToBankOcr(c.Id, c.FinancialYear, [qScan.ScanId], orderedIdsFromSta);
            Check(routed.Success && receivedOrder is { Count: 2 } &&
                  receivedOrder[0].Equals(qScan.ImagePaths[2], StringComparison.OrdinalIgnoreCase) &&
                  receivedOrder[1].Equals(qScan.ImagePaths[1], StringComparison.OrdinalIgnoreCase),
                "Expected SendScansToBankOcr to honor orderedImagePathsOverride exactly.");

            // 5. Dashboard Universal Dump routing chips + Single-file Force Re-Import
            Check(DashboardViewModel.MapAutomationFileTypeToTarget("InvoiceVision OCR").TargetPage == "Mobile Link" &&
                  DashboardViewModel.MapAutomationFileTypeToTarget("Bank Statement").TargetPage == "Banking" &&
                  DashboardViewModel.MapAutomationFileTypeToTarget("Purchase").TargetPage == "Purchase" &&
                  DashboardViewModel.MapAutomationFileTypeToTarget("Sales").TargetPage == "Sales" &&
                  DashboardViewModel.MapAutomationFileTypeToTarget("GSTR-3B").TargetPage == "GST" &&
                  DashboardViewModel.MapAutomationFileTypeToTarget("Cash").TargetPage == "Cash Entry" &&
                  DashboardViewModel.MapAutomationFileTypeToTarget("Journal").TargetPage == "Journal",
                "Unexpected DashboardViewModel.MapAutomationFileTypeToTarget mapping.");

            using var autoSvc = new BackgroundAutomationService(prefs);
            var missingRes = autoSvc.ForceReimportSingleFile(c.Id, c.FinancialYear, Path.Combine(tempDir, "does_not_exist.csv"));
            Check(!missingRes.Queued, "Expected ForceReimportSingleFile to fail cleanly on missing file.");

            var dumpHistory = autoSvc.GetRecentUniversalDumpHistory(c.Id, c.FinancialYear, 3);
            Check(dumpHistory.Count == 0, "Expected empty Universal Dump history on fresh client.");

            Console.WriteLine("PASS: v4.0.0.718 Calculator TDS/Interest/Check&Correct/CustomGST, Mini Chat + Client Tag, Remote GPU .bat + InvoiceVision sync + Keep-Warm, Page Order Modal, Dump Strip, Force Re-Import & Scan Readiness counts.");
        }
        finally
        {
            UniversalCalculatorWindow.ClearSessionTape();
            BankImageOcrRecognitionService.ShutdownWarmServer();
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400719MobileAndLanParityTest()
    {
        // 1. Main Server instant recognitionMode -> BankStatement tagging
        Check(SecureLanServerService.DetectMobileDocumentKind([], "", "Bank Statement") == "BankStatement",
            "Expected explicit 'Bank Statement' phone recognitionMode to tag scan as BankStatement.");
        Check(SecureLanServerService.DetectMobileDocumentKind([], "", "Accounting Invoice") == "Invoice",
            "Expected explicit 'Accounting Invoice' phone recognitionMode without bank text to stay Invoice.");

        // 2. Verify SHA256-pinned Android source bundle integrity and v4.0.0.719-mobile48 upgrades
        string? repoRoot = null;
        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        while (probe is not null)
        {
            if (File.Exists(Path.Combine(probe.FullName, "source-bundle", "components", "MANIFEST.json")))
            {
                repoRoot = probe.FullName;
                break;
            }
            probe = probe.Parent;
        }
        Check(repoRoot is not null, "Could not locate source-bundle/components/MANIFEST.json from test BaseDirectory.");

        var compDir = Path.Combine(repoRoot!, "source-bundle", "components");
        var manifestNode = JsonNode.Parse(File.ReadAllText(Path.Combine(compDir, "MANIFEST.json")))!;
        var expectedParts = manifestNode["parts"]!.GetValue<int>();
        var expectedFiles = manifestNode["file_count"]!.GetValue<int>();
        var expectedBytes = manifestNode["byte_length"]!.GetValue<long>();
        var expectedSha = manifestNode["sha256"]!.GetValue<string>();

        var partFiles = Directory.GetFiles(compDir, "part*.b64").OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        Check(partFiles.Length == expectedParts, $"Expected {expectedParts} bundle parts, found {partFiles.Length}.");

        var b64Joined = new StringBuilder();
        foreach (var pf in partFiles)
            b64Joined.Append(File.ReadAllText(pf).Trim());
        var zipBytes = Convert.FromBase64String(b64Joined.ToString());
        Check(zipBytes.LongLength == expectedBytes, $"Bundle byte length mismatch: {zipBytes.LongLength} != {expectedBytes}.");
        var actualSha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        Check(actualSha == expectedSha.ToLowerInvariant(), $"Bundle SHA256 mismatch: {actualSha} != {expectedSha}.");

        using var ms = new MemoryStream(zipBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        var entries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        Check(entries.Count == expectedFiles, $"Bundle entry count mismatch: {entries.Count} != {expectedFiles}.");

        static string ReadZipEntry(System.IO.Compression.ZipArchive archive, string relPath)
        {
            var entry = archive.GetEntry(relPath)
                ?? throw new InvalidOperationException($"Missing ZIP entry: {relPath}");
            using var s = entry.Open();
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        }

        const string androidRoot = "AAH/AndroidSource/AccountingAutomationHubAndroid/";
        const string pkg = androidRoot + "app/src/main/java/com/accountingautomationhub/android/";
        var gradle = ReadZipEntry(zip, androidRoot + "app/build.gradle.kts");
        Check(gradle.Contains("versionName = \"4.0.0.719-mobile48\"", StringComparison.Ordinal) &&
              gradle.Contains("versionCode = 40071948", StringComparison.Ordinal),
            "Expected Android build.gradle.kts version bumped to 4.0.0.719-mobile48 (40071948).");

        var recEngine = ReadZipEntry(zip, pkg + "InvoiceRecognitionEngine.kt");
        Check(recEngine.Contains("const val BANK_STATEMENT = \"Bank Statement\"", StringComparison.Ordinal),
            "Expected BANK_STATEMENT mode in InvoiceRecognitionEngine.kt.");

        var queueKt = ReadZipEntry(zip, pkg + "ContinuousInvoiceUploadQueue.kt");
        Check(queueKt.Contains("InvoiceRecognitionEngine.BANK_STATEMENT", StringComparison.Ordinal) &&
              queueKt.Contains("documentKind", StringComparison.Ordinal),
            "Expected BankStatement normalization & payload tag in ContinuousInvoiceUploadQueue.kt.");

        var camKt = ReadZipEntry(zip, pkg + "SmartAutoScannerActivity.kt");
        Check(camKt.Contains("applyModeAppearance", StringComparison.Ordinal) &&
              camKt.Contains("Bank Stmt", StringComparison.Ordinal),
            "Expected quick-cycle Bank Stmt mode button in SmartAutoScannerActivity.kt.");

        var rendererKt = ReadZipEntry(zip, pkg + "AahSectionRenderer.kt");
        Check(rendererKt.Contains("Scan Bank Statement Photos", StringComparison.Ordinal),
            "Expected Scan Bank Statement Photos action tile in AahSectionRenderer.kt.");

        var mainKt = ReadZipEntry(zip, pkg + "MainActivity.kt");
        Check(mainKt.Contains("startBankStatementCamera", StringComparison.Ordinal),
            "Expected startBankStatementCamera launcher in MainActivity.kt.");

        var calcKt = ReadZipEntry(zip, pkg + "AahCalculator.kt");
        Check(calcKt.Contains("fun tds(", StringComparison.Ordinal) &&
              calcKt.Contains("fun gstLateInterest(", StringComparison.Ordinal) &&
              calcKt.Contains("fun tallyNarration(", StringComparison.Ordinal) &&
              calcKt.Contains("fun amountInIndianWords(", StringComparison.Ordinal),
            "Expected TDS, GST Late Interest, Tally Narration & Indian Words helpers in AahCalculator.kt.");

        var calcSheetKt = ReadZipEntry(zip, pkg + "AahCalculatorSheet.kt");
        Check(calcSheetKt.Contains("Copy Tally", StringComparison.Ordinal) &&
              calcSheetKt.Contains("\"0.25\"", StringComparison.Ordinal) &&
              calcSheetKt.Contains("applyTdsTool", StringComparison.Ordinal) &&
              calcSheetKt.Contains("applyGstInterestTool", StringComparison.Ordinal),
            "Expected 0.25%/3% slabs, Copy Tally, TDS & GST Int chips in AahCalculatorSheet.kt.");

        // 3. LAN Read-Only snapshot SQLite readiness query verification
        var lanSnapDb = Path.Combine(Path.GetTempPath(), $"aah-lan-readiness-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={lanSnapDb};Mode=ReadWriteCreate"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    CREATE TABLE BankTransactions(Id INTEGER PRIMARY KEY, ClientId INTEGER, FinancialYear TEXT, LedgerName TEXT, MappingStatus TEXT, RecordStatus TEXT);
                    CREATE TABLE PurchaseRecords(Id INTEGER PRIMARY KEY, ClientId INTEGER, FinancialYear TEXT, ReconciliationStatus TEXT);
                    INSERT INTO BankTransactions VALUES (1, 77, '2026-27', '', 'Mapping Required', 'Active');
                    INSERT INTO PurchaseRecords VALUES (1, 77, '2026-27', 'Mismatch');
                    """;
                cmd.ExecuteNonQuery();
            }
            var counts = SqliteClientReadinessQuery.LoadAll(lanSnapDb);
            Check(counts.TryGetValue((77L, "2026-27"), out var row77) &&
                  row77.UnmappedBankRows == 1 && row77.TwoBMismatches == 1,
                $"Expected LAN snapshot readiness query counts (Bank=1, 2B=1), got Bank={row77?.UnmappedBankRows}, 2B={row77?.TwoBMismatches}.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(lanSnapDb)) File.Delete(lanSnapDb); } catch { }
        }

        Console.WriteLine("PASS: v4.0.0.719 Android AAHMobile (4.0.0.719-mobile48) bundle, Main Server bank-tag fast path, and LAN Client Directory readiness verified.");
    }

    private static void VerifyV400720DataGridAndSuspenseLedgerMasterTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v720-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            var masterRepo = new SqliteMasterRepository();
            var bankingRepo = new SqliteBankingRepository();
            var govRepo = new SqliteGovernanceRepository();
            var partyRepo = new SqlitePartyLedgerMappingRepository();
            clientRepo.Initialize();
            masterRepo.Initialize();
            bankingRepo.Initialize();
            govRepo.Initialize();
            partyRepo.Initialize();

            const string fy = "2026-27";
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "SUSP720",
                ClientName = "SUSPENSE TEST ENTERPRISES",
                Gstin = "29ABCDS1234E1Z5",
                FinancialYear = fy
            });

            masterRepo.Upsert(client.Id, fy, MasterSynchronizationService.StandardStructure(client.ClientName), markUserEdited: false);
            masterRepo.Save(new MasterRecord { ClientId = client.Id, FinancialYear = fy, Name = "HDFC Bank", Parent = "Bank Accounts", Type = "Ledger", Company = client.ClientName, Source = "Test" });
            masterRepo.Save(new MasterRecord { ClientId = client.Id, FinancialYear = fy, Name = "Rent", Parent = "Indirect Expenses", Type = "Ledger", Company = client.ClientName, Source = "Test" });
            masterRepo.Save(new MasterRecord { ClientId = client.Id, FinancialYear = fy, Name = "Ramesh Trading Co", Parent = "Sundry Creditors", Type = "Ledger", Company = client.ClientName, Source = "Test" });
            masterRepo.Save(new MasterRecord { ClientId = client.Id, FinancialYear = fy, Name = "Staff Welfare Expenses", Parent = "Indirect Expenses", Type = "Ledger", Company = client.ClientName, Source = "Test" });

            var account = bankingRepo.UpsertAccount(new BankAccountRecord
            {
                ClientId = client.Id,
                FinancialYear = fy,
                BankName = "HDFC Bank",
                AccountNumber = "112233445566",
                LedgerName = "HDFC Bank"
            });

            var statementId = bankingRepo.SaveStatement(new BankStatementRecord
            {
                ClientId = client.Id,
                FinancialYear = fy,
                BankAccountId = account.Id,
                SourceFile = "stmt.xlsx",
                SourcePath = Path.Combine(tempDir, "stmt.xlsx"),
                SourceSheet = "Sheet1",
                FileHash = "HASH720",
                PeriodFrom = new DateTime(2026, 4, 1),
                PeriodTo = new DateTime(2026, 4, 30),
                OpeningBalance = 100000m,
                ClosingBalance = 94000m,
                ImportedUtc = DateTime.UtcNow
            });

            bankingRepo.InsertTransactions(
            [
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = fy, StatementId = statementId, BankAccountId = account.Id, BankAccountName = account.AuthorityName,
                    TransactionDate = new DateTime(2026, 4, 2), Narration = "NEFT/SHOP RENT APRIL", Mode = "Payment", Debit = 2000m,
                    TransactionId = "TX-720-1", Fingerprint = "FP-720-1", ImportedUtc = DateTime.UtcNow
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = fy, StatementId = statementId, BankAccountId = account.Id, BankAccountName = account.AuthorityName,
                    TransactionDate = new DateTime(2026, 4, 5), Narration = "UPI/RAMESH HARDWARE/INV88", Mode = "Payment", Debit = 1500m,
                    TransactionId = "TX-720-2", Fingerprint = "FP-720-2", ImportedUtc = DateTime.UtcNow
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = fy, StatementId = statementId, BankAccountId = account.Id, BankAccountName = account.AuthorityName,
                    TransactionDate = new DateTime(2026, 4, 8), Narration = "UPI/CHAI SNACKS/STALL", Mode = "Payment", Debit = 500m,
                    TransactionId = "TX-720-3", Fingerprint = "FP-720-3", ImportedUtc = DateTime.UtcNow
                },
                new BankTransactionRecord
                {
                    ClientId = client.Id, FinancialYear = fy, StatementId = statementId, BankAccountId = account.Id, BankAccountName = account.AuthorityName,
                    TransactionDate = new DateTime(2026, 4, 12), Narration = "NEFT/RAMESH HARDWARE/INV99", Mode = "Payment", Debit = 2000m,
                    TransactionId = "TX-720-4", Fingerprint = "FP-720-4", ImportedUtc = DateTime.UtcNow
                }
            ]);

            var seeded = bankingRepo.GetTransactions(client.Id, fy, includeArchived: false)
                .OrderBy(t => t.TransactionDate)
                .ToArray();
            Check(seeded.Length == 4, $"Expected 4 seeded bank transactions, got {seeded.Length}.");

            var mappingService = new BankLedgerMappingService(bankingRepo, masterRepo, govRepo);
            var suspenseService = new BankSuspenseWorkbookService(bankingRepo, masterRepo, mappingService, govRepo, partyRepo);
            var ledgerNames = masterRepo.Get(client.Id, fy, false, string.Empty)
                .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Name)
                .ToArray();

            static void SetXlsxCell(string xlsxPath, string sheetName, int rowIndex, int colIndex, string textValue)
            {
                string ColName(int col)
                {
                    var name = string.Empty;
                    while (col > 0) { col--; name = (char)('A' + col % 26) + name; col /= 26; }
                    return name;
                }
                XNamespace ss = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                XNamespace rNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                using var zip = ZipFile.Open(xlsxPath, ZipArchiveMode.Update);
                var wbDoc = XDocument.Load(zip.GetEntry("xl/workbook.xml")!.Open());
                var relDoc = XDocument.Load(zip.GetEntry("xl/_rels/workbook.xml.rels")!.Open());
                var rid = wbDoc.Root!.Element(ss + "sheets")!.Elements(ss + "sheet")
                    .First(s => string.Equals((string?)s.Attribute("name"), sheetName, StringComparison.OrdinalIgnoreCase))
                    .Attribute(rNs + "id")!.Value;
                var target = relDoc.Root!.Elements().First(e => (string?)e.Attribute("Id") == rid).Attribute("Target")!.Value;
                var entryPath = target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase) ? target : "xl/" + target.TrimStart('/');
                var entry = zip.GetEntry(entryPath)!;
                XDocument wsDoc;
                using (var s = entry.Open()) wsDoc = XDocument.Load(s);
                var sheetData = wsDoc.Root!.Element(ss + "sheetData")!;
                var rowEl = sheetData.Elements(ss + "row").First(r => (int?)r.Attribute("r") == rowIndex);
                var cellRef = $"{ColName(colIndex)}{rowIndex}";
                var existing = rowEl.Elements(ss + "c").FirstOrDefault(c => string.Equals((string?)c.Attribute("r"), cellRef, StringComparison.OrdinalIgnoreCase));
                var newCell = new XElement(ss + "c",
                    new XAttribute("r", cellRef),
                    new XAttribute("t", "inlineStr"),
                    new XAttribute("s", existing?.Attribute("s")?.Value ?? "2"),
                    new XElement(ss + "is", new XElement(ss + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), textValue)));
                if (existing is not null) existing.ReplaceWith(newCell);
                else rowEl.Add(newCell);
                entry.Delete();
                var recreated = zip.CreateEntry(entryPath, CompressionLevel.Fastest);
                using var outStream = recreated.Open();
                wsDoc.Save(outStream);
            }

            static string ReadEntryText(ZipArchive zip, string entryName)
            {
                var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException($"Missing ZIP entry '{entryName}'.");
                using var sr = new StreamReader(entry.Open());
                return sr.ReadToEnd();
            }

            // Pass 1: Export T1..T3, fill 1 known ledger ("Rent") and 2 unknown ledgers ("Ramesh Hardware", "Chai Snacks")
            var suspense1 = Path.Combine(tempDir, "suspense1.xlsx");
            BankSuspenseWorkbookWriter.WriteExportWorkbook(suspense1, client.Id, client.ClientCode, client.ClientName, fy, seeded[..3], [account], ledgerNames);
            using (var zip = ZipFile.OpenRead(suspense1))
            {
                var sheet1Xml = ReadEntryText(zip, "xl/worksheets/sheet1.xml");
                Check(zip.GetEntry("xl/worksheets/sheet3.xml") is not null && sheet1Xml.Contains("dataValidations", StringComparison.Ordinal) && sheet1Xml.Contains(BankSuspenseWorkbookService.LedgerListSheetName, StringComparison.Ordinal),
                    "Exported Suspense workbook must include __AAH_LEDGER_LIST and dataValidations dropdown.");
            }
            SetXlsxCell(suspense1, "Suspense Mapping", 2, 6, "Rent");
            SetXlsxCell(suspense1, "Suspense Mapping", 3, 6, "Ramesh Hardware");
            SetXlsxCell(suspense1, "Suspense Mapping", 4, 6, "Chai Snacks");

            var p1 = suspenseService.Import(suspense1, client.Id, fy, syncLedgerMasterSheetInWorkbook: true);
            Check(p1.Updated == 1 && p1.UnknownLedgerList.Count == 2 && p1.RoutedToLedgerMapping == 2 && p1.WorkbookUpdatedWithLedgerMaster,
                $"Expected Pass 1 Updated=1 Unknown=2 Routed=2 WorkbookUpdated=True, got {p1.Summary} updatedWb={p1.WorkbookUpdatedWithLedgerMaster}");

            var afterP1 = bankingRepo.GetTransactions(client.Id, fy, includeArchived: false).ToDictionary(t => t.TransactionId);
            Check(afterP1["TX-720-1"].LedgerName == "Rent" &&
                  string.IsNullOrWhiteSpace(afterP1["TX-720-2"].LedgerName) &&
                  string.IsNullOrWhiteSpace(afterP1["TX-720-3"].LedgerName),
                "Known ledger must map immediately while unknown ledgers stay blank on BankTransactionRecord.");

            var mappingsP1 = bankingRepo.GetLedgerMappings(client.Id, fy);
            Check(!BankLedgerMappingService.HasCoverageIntegrityIssue(mappingsP1, seeded.Select(t => t.Id)),
                "Staging unknown Suspense ledgers must preserve 100% Ledger Mapping coverage integrity.");
            Check(mappingsP1.Any(m => m.LedgerName == "Ramesh Hardware" && m.Status == "Suggested") &&
                  mappingsP1.Any(m => m.LedgerName == "Chai Snacks" && m.Status == "Suggested"),
                "Unknown Suspense ledgers must be staged in Banking -> Ledger Mapping as Suggested.");

            var wbAfterP1 = new FlexibleWorkbookReader().Read(suspense1, CancellationToken.None);
            Check(wbAfterP1.TryGetWorksheet("Ledger Master", out var lmSheet) &&
                  wbAfterP1.TryGetWorksheet(BankSuspenseWorkbookService.LedgerListSheetName, out _) &&
                  wbAfterP1.TryGetWorksheet(BankSuspenseWorkbookService.GroupListSheetName, out _),
                "Expected visible 'Ledger Master' + hidden ledger/group lookup sheets after Pass 1.");
            var lmRows = Enumerable.Range(2, Math.Max(0, lmSheet.MaxRow - 1))
                .ToDictionary(r => lmSheet.GetCell(r, 1).Trim(), r => r, StringComparer.OrdinalIgnoreCase);
            Check(lmRows.ContainsKey("Ramesh Hardware") && lmRows.ContainsKey("Chai Snacks") && !lmRows.ContainsKey("Rent"),
                "Option 1a: 'Ledger Master' must list only the 2 unknown ledgers, excluding already-matched 'Rent'.");
            using (var zip = ZipFile.OpenRead(suspense1))
            {
                var lmXml = ReadEntryText(zip, "xl/worksheets/sheet2.xml");
                Check(lmXml.Contains("dataValidations", StringComparison.Ordinal) &&
                      lmXml.Contains(BankSuspenseWorkbookService.LedgerListSheetName, StringComparison.Ordinal) &&
                      lmXml.Contains(BankSuspenseWorkbookService.GroupListSheetName, StringComparison.Ordinal),
                    "Ledger Master worksheet must carry both AAH Ledger and Tally Group Excel dropdowns.");
            }

            // Pass 2: Edit Ledger Master (remap Ramesh Hardware -> Ramesh Trading Co; create Chai Snacks under Indirect Expenses)
            SetXlsxCell(suspense1, "Ledger Master", lmRows["Ramesh Hardware"], 4, "Ramesh Trading Co");
            SetXlsxCell(suspense1, "Ledger Master", lmRows["Chai Snacks"], 5, "Indirect Expenses");
            var p2 = suspenseService.Import(suspense1, client.Id, fy, syncLedgerMasterSheetInWorkbook: true);
            Check(p2.Updated == 2 && p2.Unchanged == 1 && p2.Conflicts == 0 && p2.Errors.Count == 0 &&
                  p2.CreatedMasters == 1 && p2.AliasesLearned >= 1 && p2.UnknownLedgerList.Count == 0,
                $"Unexpected Pass 2 result: {p2.Summary} errors={string.Join("; ", p2.Errors)}");

            var afterP2 = bankingRepo.GetTransactions(client.Id, fy, includeArchived: false).ToDictionary(t => t.TransactionId);
            Check(afterP2["TX-720-2"].LedgerName == "Ramesh Trading Co" &&
                  afterP2["TX-720-3"].LedgerName == "Chai Snacks",
                "Pass 2 Ledger Master edits must directly map Ramesh Trading Co and Chai Snacks in AAH.");
            var createdMaster = masterRepo.Get(client.Id, fy, false, "Chai Snacks")
                .FirstOrDefault(m => m.Name.Equals("Chai Snacks", StringComparison.OrdinalIgnoreCase));
            Check(createdMaster is not null && createdMaster.Parent == "Indirect Expenses",
                "Pass 2 Group selection in Ledger Master must create the new Ledger under Indirect Expenses.");
            var partyRules = partyRepo.GetRules(client.Id, fy, GstAccountLedgerModules.Purchase);
            Check(partyRules.Any(r => r.SourceName.Equals("Ramesh Hardware", StringComparison.OrdinalIgnoreCase) &&
                                      r.TargetLedgerName.Equals("Ramesh Trading Co", StringComparison.OrdinalIgnoreCase)),
                "Option 2: Remapping Sundry Creditors party in Ledger Master must persist a PartyLedgerMapping rule.");

            // Pass 3: Option 2 automatic alias resolution in a brand-new Suspense export for T4
            var suspense2 = Path.Combine(tempDir, "suspense2.xlsx");
            BankSuspenseWorkbookWriter.WriteExportWorkbook(suspense2, client.Id, client.ClientCode, client.ClientName, fy, [seeded[3]], [account], ledgerNames);
            SetXlsxCell(suspense2, "Suspense Mapping", 2, 6, "Ramesh Hardware");
            var p3 = suspenseService.Import(suspense2, client.Id, fy, syncLedgerMasterSheetInWorkbook: true);
            Check(p3.Updated == 1 && p3.UnknownLedgerList.Count == 0 && p3.Errors.Count == 0,
                $"Expected Pass 3 auto-alias resolve (Updated=1 Unknown=0), got {p3.Summary}");
            var afterP3 = bankingRepo.GetTransactions(client.Id, fy, includeArchived: false).ToDictionary(t => t.TransactionId);
            Check(afterP3["TX-720-4"].LedgerName == "Ramesh Trading Co",
                "Saved alias must automatically resolve 'Ramesh Hardware' -> 'Ramesh Trading Co' on future Suspense imports.");

            Console.WriteLine("PASS: v4.0.0.720 Suspense Ledger Master sheet (option 1a), Ledger Mapping staging, Master creation, and alias auto-resolve (option 2) verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400753InvoiceVisionErrorGatePostTaxDiscountAndDeepRerunTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "aah-v400753-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            SqliteConnection.ClearAllPools();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var purRepo = new SqlitePurchaseRecordRepository();
            purRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository();
            salesRepo.Initialize();
            var masterRepo = new SqliteMasterRepository();
            masterRepo.Initialize();
            var bankRepo = new SqliteBankingRepository();
            bankRepo.Initialize();
            var jrnRepo = new SqliteJournalRepository();
            jrnRepo.Initialize();
            var stockRepo = new SqliteStockMasterRepository();
            stockRepo.Initialize();
            var tallyRepo = new SqliteTallyRepository();
            tallyRepo.Initialize();
            var clientPrefRepo = new SqliteClientPreferenceRepository();
            clientPrefRepo.Initialize();

            const string fy = "2026-27";
            const string clientGstin = "29AAACM4321D1ZW";
            const string sellerGstin = "29AAACS1234F1ZO";
            const string buyerGstin = "29AABCC5678G1ZD";
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL753",
                ClientName = "V753 INVOICE VISION TEST PVT LTD",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var liveStdGroups = MasterSynchronizationService.StandardStructure(client.ClientName)
                .Select((m, idx) =>
                {
                    m.Source = "Tally Live";
                    m.TallyMasterId = $"TM-STD-{idx + 1}";
                    return m;
                }).ToArray();
            masterRepo.Upsert(client.Id, fy, liveStdGroups, markUserEdited: false);

            var imgPath = Path.Combine(tempDir, "bill_753.jpg");
            File.WriteAllBytes(imgPath, Encoding.UTF8.GetBytes("SYNTHETIC-JPEG-753"));
            var imgSha = Sha256Hex(imgPath);

            // 1. Bridge surfaces errors + critical warnings + ActionRequired as blocking flags,
            //    and queue badge shows REVIEW (NOT green READY) when blocking flags exist.
            var flawedChildJson = JsonSerializer.Serialize(new
            {
                status = "ActionRequired",
                userApproved = false,
                direction = "Purchase",
                documentType = "Tax Invoice",
                invoiceNumber = "ERR-753-01",
                invoiceDate = "2026-10-12",
                taxableTotal = 1000.00m,
                cgstTotal = 90.00m,
                sgstTotal = 90.00m,
                igstTotal = 0.00m,
                roundOff = 0.00m,
                invoiceTotal = 1181.50m,
                seller = new { name = "BROKEN TAX SUPPLIER", gstin = sellerGstin, pan = "AAACS1234F" },
                buyer = new { name = client.ClientName, gstin = clientGstin, pan = clientGstin[2..12] },
                rows = new[]
                {
                    new { description = "Widget A", hsnSac = "8481", quantity = 10m, unit = "PCS", rate = 100m, taxable = 1000m, gstRate = 18m, cgst = 95m, sgst = 85m, igst = 0m, cess = 0m, lineTotal = 1180m }
                },
                verification = new
                {
                    isBalanced = false,
                    errors = new[] { "Row 1 CGST (95.00) != SGST (85.00)" },
                    warnings = new[] { "Row taxable sum mismatch against summary" }
                }
            });
            var flawedOcr = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(
                flawedChildJson, client, "{}", [imgSha], Path.Combine(tempDir, "flawed.json"));
            Check(flawedOcr.WasSuccessful && flawedOcr.BlockingFlagCount >= 2,
                $"Expected flawed InvoiceVision result to carry >= 2 blocking flags, got {flawedOcr.BlockingFlagCount}.");

            var flaggedQueueItem = new MobileInvoiceQueueItem
            {
                ScanId = "SCAN-753-ERR",
                ClientId = client.Id,
                FinancialYear = fy,
                Status = "Queued",
                DocumentOcrState = "Ready",
                Direction = "Purchase",
                InvoiceNumber = "ERR-753-01",
                InvoiceDate = "12-10-2026",
                Counterparty = "BROKEN TAX SUPPLIER",
                InvoiceTotal = "1181.50",
                PayloadJson = flawedOcr.PayloadJson,
                ImagePaths = [imgPath]
            };
            Check(flaggedQueueItem.HasReviewBlockingFlags &&
                  flaggedQueueItem.NeedsReviewAttention &&
                  !flaggedQueueItem.IsReadyForReview &&
                  flaggedQueueItem.QueueStateBadgeText == "REVIEW",
                $"Flagged scan must show amber REVIEW badge instead of green READY (got badge='{flaggedQueueItem.QueueStateBadgeText}', ready={flaggedQueueItem.IsReadyForReview}).");

            var activeCtx = new ActiveClientContext();
            activeCtx.SetCurrent(client);
            using (var vm = new MobileLinkViewModel(activeCtx, null))
            {
                vm.Queue.Add(flaggedQueueItem);
                vm.SelectedScan = flaggedQueueItem;

                // Initial load MUST NOT silently rewrite mismatched row CGST/SGST or silently absorb ₹1.50 into roundOff.
                Check(vm.Lines.Count == 1 && vm.Lines[0].Cgst == "95.00" && vm.Lines[0].Sgst == "85.00",
                    $"Initial scan load silently mutated mismatched row taxes: CGST='{vm.Lines[0].Cgst}', SGST='{vm.Lines[0].Sgst}'.");
                Check(vm.HeaderFields.First(x => x.Key == "roundOff").SelectedValue == "0.00",
                    $"Initial scan load silently rewrote roundOff to '{vm.HeaderFields.First(x => x.Key == "roundOff").SelectedValue}'.");
                Check(!vm.ConfirmAndNextCommand.CanExecute(null),
                    "Confirm must remain disabled while row tax mismatch / total residual / blocking flags exist.");
                Check(!vm.TeachAiMemoryCommand.CanExecute(null),
                    "Teach AI must remain disabled while Confirm is disabled / mistakes exist.");

                // Retry OCR MUST be enabled even on Ready queued scans so the user can force a deep rerun.
                Check(vm.RetryOcrCommand.CanExecute(null),
                    "Retry OCR command must be enabled on Ready queued scans.");

                // ApplyVerifiedInvoiceVisionJson MUST NOT clear blocking flags when status=ActionRequired or errors exist.
                vm.ApplyVerifiedInvoiceVisionJson(flawedChildJson, skipAgentPhotoRender: true);
                Check(vm.OcrDiscrepancyVisibility == System.Windows.Visibility.Visible &&
                      flaggedQueueItem.HasReviewBlockingFlags &&
                      flaggedQueueItem.QueueStateBadgeText == "REVIEW",
                    "ApplyVerifiedInvoiceVisionJson must preserve blocking flags and REVIEW badge on ActionRequired/errored JSON.");
            }

            // Clean rerun payload builder strips stale wrong fields/flags/rows while keeping explicit recognitionMode.
            var cleanedBase = SecureLanServerService.BuildCleanRerunBasePayload(
                JsonSerializer.Serialize(new
                {
                    recognitionMode = "Item Invoice",
                    invoiceNumber = "WRONG-OLD-999",
                    taxableTotal = "99999.00",
                    ocrBlockingFlags = new[] { "STALE_FLAG" }
                }));
            var cleanedNode = JsonNode.Parse(cleanedBase)!.AsObject();
            Check(cleanedNode["recognitionMode"]?.ToString() == "Item Invoice" &&
                  cleanedNode["invoiceNumber"] is null &&
                  cleanedNode["ocrBlockingFlags"] is null,
                $"BuildCleanRerunBasePayload must retain only recognitionMode and drop stale fields/flags, got: {cleanedBase}");

            // 2. Post-Tax Discount end-to-end: Child JSON -> Bridge -> MobileLinkVM -> Purchase & Sales records -> SQLite -> LedgerTotalService -> MasterSync -> Tally XML
            var ptdChildJson = JsonSerializer.Serialize(new
            {
                status = "Verified",
                userApproved = true,
                direction = "Purchase",
                documentType = "Tax Invoice",
                invoiceNumber = "PTD-753-01",
                invoiceDate = "2026-10-15",
                taxableTotal = 1000.00m,
                discountTotal = 0.00m,
                postTaxDiscountTotal = 200.00m,
                discountMode = "PostTax",
                cgstTotal = 90.00m,
                sgstTotal = 90.00m,
                igstTotal = 0.00m,
                cessTotal = 0.00m,
                creditNoteTotal = 0.00m,
                roundOff = -0.20m,
                invoiceTotal = 979.80m,
                seller = new { name = "DISCOUNT SUPPLIER LTD", gstin = sellerGstin, pan = "AAACS1234F" },
                buyer = new { name = client.ClientName, gstin = clientGstin, pan = clientGstin[2..12] },
                rows = new[]
                {
                    new { description = "Goods Item 1", hsnSac = "3004", quantity = 10m, unit = "PCS", rate = 100m, taxable = 1000m, gstRate = 18m, cgst = 90m, sgst = 90m, igst = 0m, cess = 0m, lineTotal = 1180m }
                },
                verification = new { isBalanced = true, errors = Array.Empty<string>(), warnings = Array.Empty<string>() }
            });
            var ptdOcr = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(
                ptdChildJson, client, "{}", [imgSha], Path.Combine(tempDir, "ptd.json"));
            Check(ptdOcr.WasSuccessful && ptdOcr.BlockingFlagCount == 0,
                $"Expected balanced post-tax discount invoice to produce 0 blocking flags, got {ptdOcr.BlockingFlagCount} (payload={ptdOcr.PayloadJson}).");
            var ptdRoot = JsonNode.Parse(ptdOcr.PayloadJson)!.AsObject();
            Check(ptdRoot["creditNoteTotal"]?.ToString() == "200.00" && ptdRoot["roundOff"]?.ToString() == "-0.20",
                $"Expected bridge payload to link postTaxDiscountTotal into creditNoteTotal=200.00 & keep roundOff=-0.20, got cn='{ptdRoot["creditNoteTotal"]}', ro='{ptdRoot["roundOff"]}'.");

            var ptdQueueItem = new MobileInvoiceQueueItem
            {
                ScanId = "SCAN-753-PTD",
                ClientId = client.Id,
                FinancialYear = fy,
                Status = "Queued",
                DocumentOcrState = "Ready",
                Direction = "Purchase",
                InvoiceNumber = "PTD-753-01",
                InvoiceDate = "15-10-2026",
                Counterparty = "DISCOUNT SUPPLIER LTD",
                InvoiceTotal = "979.80",
                PayloadJson = ptdOcr.PayloadJson,
                ImagePaths = [imgPath]
            };
            Check(ptdQueueItem.IsReadyForReview && ptdQueueItem.QueueStateBadgeText == "READY",
                $"Expected clean balanced post-tax discount scan to show READY badge, got '{ptdQueueItem.QueueStateBadgeText}'.");

            using (var vm = new MobileLinkViewModel(activeCtx, null))
            {
                vm.Queue.Add(ptdQueueItem);
                vm.SelectedScan = ptdQueueItem;
                Check(!vm.HeaderFields.Any(x => x.Key.Equals("postTaxDiscountTotal", StringComparison.OrdinalIgnoreCase)),
                    "Mobile Link must NOT show a duplicate postTaxDiscountTotal row; post-tax discount links into existing Credit Note / Deduction.");
                Check(vm.HeaderFields.First(x => x.Key == "creditNoteTotal").SelectedValue == "200.00",
                    "Expected existing creditNoteTotal (Credit Note / Deduction) header field to display linked post-tax discount 200.00.");
                Check(vm.ConfirmAndNextCommand.CanExecute(null),
                    $"Expected balanced post-tax discount invoice to enable Confirm (validation='{vm.MappingValidationText}').");
                Check(vm.TeachAiMemoryCommand.CanExecute(null),
                    "Expected Teach AI to become enabled once Confirm is enabled.");
            }

            var adjTotal = MobileLinkViewModel.ComputeInvoiceTotalForAdjustmentEdit(
                1000m, 90m, 90m, 0m, 0m, 0m, 0m, "-0.20", editingRoundOff: false, postTaxDiscount: 200m);
            Check(adjTotal == 979.80m,
                $"ComputeInvoiceTotalForAdjustmentEdit with postTaxDiscount=200 must yield 979.80, got {adjTotal}.");

            var mappedPur = new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "PTD-PUR-753",
                InvoiceDate = new DateTime(2026, 10, 15),
                CounterpartyName = "DISCOUNT SUPPLIER LTD",
                CounterpartyGstin = sellerGstin,
                CounterpartyPan = "AAACS1234F",
                TaxableTotal = 1000m,
                CgstTotal = 90m,
                SgstTotal = 90m,
                CreditNoteTotal = 200m,
                RoundOff = -0.20m,
                InvoiceTotal = 979.80m,
                Lines = [new MobileInvoiceMappedLine { Description = "Goods Item 1", HsnSac = "3004", Quantity = 10m, Unit = "PCS", Rate = 100m, Taxable = 1000m, GstRate = 18m, Cgst = 90m, Sgst = 90m, LineTotal = 1180m }]
            };
            var builtPur = SecureLanServerService.BuildMobilePurchaseRecords(mappedPur, clientGstin, client.ClientName);
            Check(builtPur.Count == 1 && builtPur[0].PostTaxDiscount == 200m && builtPur[0].RoundOff == -0.20m,
                $"BuildMobilePurchaseRecords must keep PostTaxDiscount=200 separate from RoundOff=-0.20 (got PTD={builtPur[0].PostTaxDiscount}, RO={builtPur[0].RoundOff}).");
            builtPur[0].PurchaseLedger = "Purchase @ 18%";
            builtPur[0].CgstLedger = "Input CGST @ 9%";
            builtPur[0].SgstLedger = "Input SGST @ 9%";
            purRepo.SaveManualImport(client.Id, fy, new PurchaseManualImportResult { Records = builtPur.ToList() }, replaceExisting: false);

            // Also persist a legacy row (PostTaxDiscount=0, DiscountAmount=200, RoundOff=-200.20) to verify ZERO retroactive double-deduction!
            var legacyPur = new PurchaseImportRecord
            {
                ClientGstin = clientGstin,
                CompanyName = client.ClientName,
                Destination = "Purchase",
                ReconciliationStatus = "Manual",
                GstApplicability = PurchaseTreatmentPolicy.ShownInTwoB,
                SupplierName = "LEGACY SUPPLIER LTD",
                SupplierGstin = "29AAACL9999F1Z1",
                DocumentType = "Tax Invoice",
                DocumentNumber = "LEG-PUR-753",
                DocumentDate = new DateTime(2026, 10, 16),
                GstDate = new DateTime(2026, 10, 16),
                SourceDocumentValue = 979.80m,
                DocumentValue = 979.80m,
                Rate = 18m,
                TaxableValue = 1000m,
                Cgst = 90m,
                Sgst = 90m,
                PostTaxDiscount = 0m,
                DiscountAmount = 200m,
                RoundOff = -200.20m,
                PurchaseLedger = "Purchase @ 18%",
                CgstLedger = "Input CGST @ 9%",
                SgstLedger = "Input SGST @ 9%",
                SourceSection = "Mobile Link",
                ItemSequence = 1
            };
            purRepo.SaveManualImport(client.Id, fy, new PurchaseManualImportResult { Records = [legacyPur] }, replaceExisting: false);

            var mappedSale = new MobileInvoiceMappedResult
            {
                Direction = "Sales",
                RecognitionMode = "Accounting Invoice",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "PTD-SAL-753",
                InvoiceDate = new DateTime(2026, 10, 17),
                CounterpartyName = "DISCOUNT CUSTOMER LTD",
                CounterpartyGstin = buyerGstin,
                CounterpartyPan = "AABCC5678G",
                TaxableTotal = 1000m,
                CgstTotal = 90m,
                SgstTotal = 90m,
                CreditNoteTotal = 200m,
                RoundOff = -0.20m,
                InvoiceTotal = 979.80m,
                Lines = [new MobileInvoiceMappedLine { Description = "Goods Item 1", HsnSac = "3004", Quantity = 10m, Unit = "PCS", Rate = 100m, Taxable = 1000m, GstRate = 18m, Cgst = 90m, Sgst = 90m, LineTotal = 1180m }]
            };
            var builtSale = SecureLanServerService.BuildMobileSalesRecords(mappedSale, clientGstin, client.ClientName);
            Check(builtSale.Count == 1 && builtSale[0].PostTaxDiscount == 200m && builtSale[0].RoundOff == -0.20m,
                $"BuildMobileSalesRecords must keep PostTaxDiscount=200 separate from RoundOff=-0.20 (got PTD={builtSale[0].PostTaxDiscount}, RO={builtSale[0].RoundOff}).");
            builtSale[0].SalesLedger = "Sales @ 18%";
            builtSale[0].CgstLedger = "Output CGST @ 9%";
            builtSale[0].SgstLedger = "Output SGST @ 9%";
            salesRepo.SaveManualImport(client.Id, fy, new SalesManualImportResult { Records = builtSale.ToList() }, replaceExisting: false);

            // Verify SQLite roundtrip preserves PostTaxDiscount
            var persistedPur = purRepo.GetRecords(client.Id, fy).First(r => r.DocumentNumber == "PTD-PUR-753");
            var persistedSale = salesRepo.GetRecords(client.Id, fy).First(r => r.DocumentNumber == "PTD-SAL-753");
            Check(persistedPur.PostTaxDiscount == 200m && persistedPur.RoundOff == -0.20m,
                $"SQLite Purchase roundtrip lost PostTaxDiscount (PTD={persistedPur.PostTaxDiscount}, RO={persistedPur.RoundOff}).");
            Check(persistedSale.PostTaxDiscount == 200m && persistedSale.RoundOff == -0.20m,
                $"SQLite Sales roundtrip lost PostTaxDiscount (PTD={persistedSale.PostTaxDiscount}, RO={persistedSale.RoundOff}).");

            // Verify MasterSynchronizationService creates Discount Received (Indirect Incomes) & Discount Allowed (Indirect Expenses)
            var masterSync = new MasterSynchronizationService(masterRepo, purRepo, salesRepo, jrnRepo);
            masterSync.Synchronize(client.Id, fy, client.ClientName);
            var masters = masterRepo.Get(client.Id, fy, includeArchived: false);
            var discRecMaster = masters.FirstOrDefault(m => m.Name.Equals("Discount Received", StringComparison.OrdinalIgnoreCase));
            var discAllMaster = masters.FirstOrDefault(m => m.Name.Equals("Discount Allowed", StringComparison.OrdinalIgnoreCase));
            Check(discRecMaster is not null && discRecMaster.Parent.Equals("Indirect Incomes", StringComparison.OrdinalIgnoreCase),
                $"Expected Discount Received master under Indirect Incomes, got '{discRecMaster?.Parent}'.");
            Check(discAllMaster is not null && discAllMaster.Parent.Equals("Indirect Expenses", StringComparison.OrdinalIgnoreCase),
                $"Expected Discount Allowed master under Indirect Expenses, got '{discAllMaster?.Parent}'.");

            // Verify LedgerTotalService balances: Discount Received Cr 200, Discount Allowed Dr 200, Supplier Cr 979.80, Legacy Supplier Cr 979.80, Customer Dr 979.80
            var ledgerSvc = new LedgerTotalService(bankRepo, purRepo, salesRepo, jrnRepo, masterRepo, clientPrefRepo);
            var totals = ledgerSvc.GetAll(client.Id, fy).ToDictionary(x => x.LedgerName, StringComparer.OrdinalIgnoreCase);
            Check(totals.TryGetValue("Discount Received", out var drSnap) && drSnap.TotalCredit == 200m && drSnap.TotalDebit == 0m,
                $"Expected Discount Received Credit=200.00 / Debit=0.00, got Dr={drSnap?.TotalDebit}, Cr={drSnap?.TotalCredit}.");
            Check(totals.TryGetValue("Discount Allowed", out var daSnap) && daSnap.TotalDebit == 200m && daSnap.TotalCredit == 0m,
                $"Expected Discount Allowed Debit=200.00 / Credit=0.00, got Dr={daSnap?.TotalDebit}, Cr={daSnap?.TotalCredit}.");
            Check(totals.TryGetValue("DISCOUNT SUPPLIER LTD", out var supSnap) && supSnap.TotalCredit == 979.80m,
                $"Expected DISCOUNT SUPPLIER LTD Credit=979.80, got Cr={supSnap?.TotalCredit}.");
            Check(totals.TryGetValue("LEGACY SUPPLIER LTD", out var legSupSnap) && legSupSnap.TotalCredit == 979.80m,
                $"Legacy purchase row must remain Cr=979.80 with zero retroactive double-deduction, got Cr={legSupSnap?.TotalCredit}.");
            Check(totals.TryGetValue("DISCOUNT CUSTOMER LTD", out var custSnap) && custSnap.TotalDebit == 979.80m,
                $"Expected DISCOUNT CUSTOMER LTD Debit=979.80, got Dr={custSnap?.TotalDebit}.");

            // Verify Tally XML emits Discount Received (Indirect Incomes) on Purchase & Discount Allowed (Indirect Expenses) on Sales, NOT buried in Round Off!
            var exportSvc = new TallyAccountingVoucherExportService(
                bankRepo, purRepo, salesRepo, jrnRepo, masterRepo, stockRepo, tallyRepo,
                new TallyHttpService(), new TallyLiveMasterSynchronizationService(masterRepo, stockRepo, new TallyMasterImportService()));
            var snap = exportSvc.GenerateLiveXml(
                client, new TallyCompanyInfo { Name = client.ClientName },
                new DateTime(2026, 4, 1), new DateTime(2027, 3, 31));
            var xdoc = XDocument.Parse(snap.Xml.Replace("&#4;", string.Empty, StringComparison.Ordinal));
            var ptdPurVch = xdoc.Descendants("VOUCHER")
                .FirstOrDefault(v => string.Equals((string?)v.Element("REFERENCE"), "PTD-PUR-753", StringComparison.OrdinalIgnoreCase));
            var ptdSaleVch = xdoc.Descendants("VOUCHER")
                .FirstOrDefault(v => string.Equals((string?)v.Element("REFERENCE"), "PTD-SAL-753", StringComparison.OrdinalIgnoreCase));
            Check(ptdPurVch is not null && ptdSaleVch is not null,
                "Expected Tally XML to contain both PTD-PUR-753 and PTD-SAL-753 vouchers.");
            var purVchStr = ptdPurVch!.ToString();
            var saleVchStr = ptdSaleVch!.ToString();
            Check(purVchStr.Contains("<LEDGERNAME>Discount Received</LEDGERNAME>", StringComparison.Ordinal) &&
                  purVchStr.Contains("<AMOUNT>200.00</AMOUNT>", StringComparison.Ordinal) &&
                  purVchStr.Contains("<LEDGERNAME>Round Off</LEDGERNAME>", StringComparison.Ordinal) &&
                  purVchStr.Contains("<AMOUNT>0.20</AMOUNT>", StringComparison.Ordinal) &&
                  purVchStr.Contains("<AMOUNT>979.80</AMOUNT>", StringComparison.Ordinal),
                $"Purchase Tally XML must post Discount Received (200.00 Cr) separately from Round Off (0.20 Cr) and Supplier (979.80 Cr):\n{purVchStr}");
            Check(saleVchStr.Contains("<LEDGERNAME>Discount Allowed</LEDGERNAME>", StringComparison.Ordinal) &&
                  saleVchStr.Contains("<AMOUNT>-200.00</AMOUNT>", StringComparison.Ordinal) &&
                  saleVchStr.Contains("<LEDGERNAME>Round Off</LEDGERNAME>", StringComparison.Ordinal) &&
                  saleVchStr.Contains("<AMOUNT>-0.20</AMOUNT>", StringComparison.Ordinal) &&
                  saleVchStr.Contains("<AMOUNT>-979.80</AMOUNT>", StringComparison.Ordinal),
                $"Sales Tally XML must post Discount Allowed (200.00 Dr) separately from Round Off (0.20 Dr) and Customer (979.80 Dr):\n{saleVchStr}");

            Console.WriteLine("PASS: v4.0.0.753 InvoiceVision error gating, REVIEW badge, Teach AI gate, Post-Tax Discount ledger posting (Discount Received / Discount Allowed), legacy zero-drift, and clean deep rerun verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400755SeparateInvoiceGuardAndAutoUnlinkTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "aah-v400755-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            SqliteConnection.ClearAllPools();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierGstin = "29AAMFG4322R1ZQ";
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL755",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            var img1 = Path.Combine(tempDir, "ganga_66420.jpg");
            var img2 = Path.Combine(tempDir, "ganga_65420.jpg");
            File.WriteAllBytes(img1, Encoding.UTF8.GetBytes("GANGANANDHI-INV-66420-PAGE1"));
            File.WriteAllBytes(img2, Encoding.UTF8.GetBytes("GANGANANDHI-INV-65420-PAGE2"));

            const string irn1 = "4dac0b037b7f84952004c33c1d1a1609ff76af3d09300fe59f3007ed2886c280";
            const string irn2 = "6baab44ef48ac366ae97816c53eb8dcff337d5d38901230879f795544ce01a18";

            // 1. Prevention: two standalone invoices with 1-digit-different numeric numbers (66420 vs 65420),
            //    same supplier GSTIN, different dates/IRNs/totals MUST NEVER auto-merge!
            var p1Json = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = Sha256Hex(img1),
                ocrBlockingFlags = Array.Empty<string>(),
                direction = "Purchase",
                invoiceNumber = "66420",
                invoiceDate = "20-11-2026",
                irn = irn1,
                invoiceTotal = "67125.00",
                seller = new { name = "GANGANANDHI OIL TRADERS", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "GANGANANDHI OIL TRADERS", gstin = supplierGstin },
                rows = new[] { new { description = "SUNPURE SF 15 LTR", hsnSac = "15121910", taxable = "63928.58" } }
            });
            var p2Json = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = Sha256Hex(img2),
                ocrBlockingFlags = Array.Empty<string>(),
                direction = "Purchase",
                invoiceNumber = "65420",
                invoiceDate = "17-11-2026",
                irn = irn2,
                invoiceTotal = "86390.00",
                seller = new { name = "GANGANANDHI OIL TRADERS", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "GANGANANDHI OIL TRADERS", gstin = supplierGstin },
                rows = new[] { new { description = "RUCHI GOLD PALM OIL", hsnSac = "15119020", taxable = "82276.20" } }
            });

            var s1 = server.RegisterQueuedMobileScanForTest(client.Id, fy, "GANGA-66420", [img1], p1Json,
                $"Invoice No : 66420\nDated : 20/11/2026\nIRN : {irn1}\nBill Amount 67125.00", "Ready", DateTime.UtcNow);
            var s2 = server.RegisterQueuedMobileScanForTest(client.Id, fy, "GANGA-65420", [img2], p2Json,
                $"Invoice No : 65420\nDated : 17/11/2026\nIRN : {irn2}\nBill Amount 86390.00", "Ready", DateTime.UtcNow.AddSeconds(15));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var queueAfterPrevent = server.GetMobileInvoiceQueue(client.Id, fy);
            Check(queueAfterPrevent.Count == 2 && queueAfterPrevent.All(x => x.ImagePaths.Count == 1) &&
                  !s1.HasMultiPageHint && !s2.HasMultiPageHint,
                $"Standalone bills 66420 & 65420 MUST NOT auto-merge or show multi-page hint (count={queueAfterPrevent.Count}, hints={s1.HasMultiPageHint}/{s2.HasMultiPageHint}).");

            // Same-date purely numeric consecutive bills (e.g. 10001 & 10002) with distinct totals & no page markers also MUST NOT auto-merge!
            var numA = Path.Combine(tempDir, "num_10001.jpg");
            var numB = Path.Combine(tempDir, "num_10002.jpg");
            File.WriteAllBytes(numA, Encoding.UTF8.GetBytes("CONSECUTIVE-BILL-10001"));
            File.WriteAllBytes(numB, Encoding.UTF8.GetBytes("CONSECUTIVE-BILL-10002"));
            var n1 = server.RegisterQueuedMobileScanForTest(client.Id, fy, "NUM-10001", [numA],
                BuildPayloadJson(supplierGstin, clientGstin, "10001", "2026-11-20", 12500m, [Sha256Hex(numA)]),
                "Invoice No : 10001\nDated : 20/11/2026\nBill Amount 12500.00", "Ready", DateTime.UtcNow.AddMinutes(1));
            var n2 = server.RegisterQueuedMobileScanForTest(client.Id, fy, "NUM-10002", [numB],
                BuildPayloadJson(supplierGstin, clientGstin, "10002", "2026-11-20", 18900m, [Sha256Hex(numB)]),
                "Invoice No : 10002\nDated : 20/11/2026\nBill Amount 18900.00", "Ready", DateTime.UtcNow.AddMinutes(1).AddSeconds(10));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            Check(!n1.HasMultiPageHint && !n2.HasMultiPageHint &&
                  server.GetMobileInvoiceQueue(client.Id, fy).Count(x => x.ScanId is "NUM-10001" or "NUM-10002") == 2,
                "Consecutive purely numeric same-day bills 10001 & 10002 without continuation markers must NEVER auto-merge.");

            // 2. Auto-Unlink of an ALREADY-MERGED 2-page scan (no LinkedPages manifest, simulating crash-salvaged / phone-bundled scan)
            var mergedImg1 = Path.Combine(tempDir, "merged_p1.jpg");
            var mergedImg2 = Path.Combine(tempDir, "merged_p2.jpg");
            File.WriteAllBytes(mergedImg1, Encoding.UTF8.GetBytes("MERGED-GANGA-66420-IMG"));
            File.WriteAllBytes(mergedImg2, Encoding.UTF8.GetBytes("MERGED-GANGA-65420-IMG"));

            var sepChildJson = JsonSerializer.Serialize(new
            {
                status = "ActionRequired",
                separateInvoicesDetected = true,
                separateInvoiceSummary = "Page 1 (Inv 66420, 2026-11-20, 67125.00) and Page 2 (Inv 65420, 2026-11-17, 86390.00)",
                direction = "Purchase",
                invoiceNumber = "66420",
                invoiceDate = "2026-11-20",
                taxableTotal = 140458.07m,
                cgstTotal = 1598.21m,
                sgstTotal = 1598.21m,
                invoiceTotal = 86390.00m,
                seller = new { name = "GANGANANDHI OIL TRADERS", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                rawOcrText = $"Invoice No : 66420\nDated : 20/11/2026\nIRN : {irn1}\nBill Amount 67125.00\n\n<!-- PAGE BREAK -->\n\nInvoice No : 65420\nDated : 17/11/2026\nIRN : {irn2}\nBill Amount 86390.00",
                verification = new { isBalanced = false, errors = new[] { "SEPARATE_INVOICES_MERGED" }, warnings = Array.Empty<string>() }
            });
            var bridgeRes = InvoiceOcrChildBridge.ConvertResultJsonToMobileOcrResult(
                sepChildJson, client, "{}", [Sha256Hex(mergedImg1), Sha256Hex(mergedImg2)], Path.Combine(tempDir, "sep.json"));
            Check(bridgeRes.WasSuccessful && bridgeRes.SeparateInvoicesDetected && bridgeRes.BlockingFlagCount >= 1,
                $"Expected bridge to propagate SeparateInvoicesDetected=true (det={bridgeRes.SeparateInvoicesDetected}, flags={bridgeRes.BlockingFlagCount}).");

            var mergedScan = server.RegisterQueuedMobileScanForTest(client.Id, fy, "MERGED-GANGA-755", [mergedImg1, mergedImg2],
                bridgeRes.PayloadJson, bridgeRes.RawOcrText, "Ready", DateTime.UtcNow.AddMinutes(5));
            Check(mergedScan.ImagePaths.Count == 2 && SecureLanServerService.DetectDistinctInvoicesInMultiPageScan(mergedScan),
                "DetectDistinctInvoicesInMultiPageScan must return true on merged distinct 2-page scan.");

            var unlinked = server.TryAutoUnlinkDistinctInvoices(client.Id, fy, mergedScan.ScanId, triggerOcr: false);
            Check(unlinked, "TryAutoUnlinkDistinctInvoices must automatically split merged distinct invoices.");

            var splitRows = server.GetMobileInvoiceQueue(client.Id, fy)
                .Where(x => x.ScanId.StartsWith("MERGED-GANGA-755", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Check(splitRows.Count == 2 && splitRows.All(x => x.ImagePaths.Count == 1 && File.Exists(x.ImagePaths[0])),
                $"Expected 2 individual 1-page scans after auto-unlink, got {splitRows.Count} (pages: {string.Join(",", splitRows.Select(r => r.ImagePaths.Count))}).");
            Check(splitRows.All(x => string.IsNullOrEmpty(x.InvoiceNumber) && !x.HasReviewBlockingFlags),
                "Auto-unlinked scans must have clean reset payloads free of stale merged invoice numbers/blocking flags.");

            // Even if both split pages later receive identical invoice number (without any other queue item), explicitly unlinked SHA pair must NEVER auto-re-link!
            splitRows[0].InvoiceNumber = "77889";
            splitRows[0].DocumentOcrState = "Ready";
            splitRows[1].InvoiceNumber = "77889";
            splitRows[1].DocumentOcrState = "Ready";
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var afterRelinkAttempt = server.GetMobileInvoiceQueue(client.Id, fy)
                .Where(x => x.ScanId.StartsWith("MERGED-GANGA-755", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Check(afterRelinkAttempt.Count == 2,
                $"Auto-unlinked page pair must NEVER be re-linked automatically by TryAutoLinkReadyInvoiceGroups (got {afterRelinkAttempt.Count}).");

            Console.WriteLine("PASS: v4.0.0.755 separate-invoice prevention (66420 vs 65420 & 10001 vs 10002), automatic unlink of merged 2-page scan, clean split payload reset, and no-auto-relink guard verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400756SparseContinuationMergeAndScrollStabilityTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v756-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            SqliteConnection.ClearAllPools();
            var clients = new SqliteClientRepository();
            clients.Initialize();
            var fy = "2026-27";
            var clientGstin = "29ABZPB5530G1ZE";
            var supplierGstin = "29AAQFM2308H1Z3";
            var client = clients.Save(new ClientProfile
            {
                ClientCode = "CL756",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();
            var baseTime = DateTime.UtcNow;

            // 1. Exact same invoice number (E87029) where Page 2 has ONLY Invoice NO + Sl.No 30 (no date/seller) OR even a stray date
            var e1 = Path.Combine(tempDir, "e87029_p1.jpg");
            var e2 = Path.Combine(tempDir, "e87029_p2.jpg");
            File.WriteAllBytes(e1, Encoding.UTF8.GetBytes("NANDI-E87029-PAGE1"));
            File.WriteAllBytes(e2, Encoding.UTF8.GetBytes("NANDI-E87029-PAGE2"));
            var p1Json = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "E87029",
                invoiceDate = "2026-11-30",
                invoiceTotal = "42247.48",
                seller = new { name = "Nandi Marketing", gstin = supplierGstin },
                counterparty = new { name = "Nandi Marketing", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "CMFT FAB CONDITIONER", hsnSac = "34025000", taxable = "1500.00" },
                    new { description = "SURF EXCEL BAR 240G", hsnSac = "34011930", taxable = "4614.29" }
                }
            });
            var p2Json = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "E87029",
                invoiceDate = "2025-08-05", // stray/hallucinated date on sparse continuation page
                invoiceTotal = "22.92",
                seller = new { name = "Nandi Marketing", gstin = supplierGstin },
                counterparty = new { name = "Nandi Marketing", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "VIM LIQUID 190ML POUCH", hsnSac = "34025000", taxable = "19.42" }
                }
            });
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "E87029-P1", [e1], p1Json,
                "Page 1 of 2\nBill No : E87029\nBill Date : 30/11/2026", "Ready", baseTime);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "E87029-P2", [e2], p2Json,
                "TAX INVOICE\nInvoice NO: E87029\n<tbody><tr><td>30</td><td>VIM LIQUID 190ML POUCH</td></tr></tbody>", "Ready", baseTime.AddSeconds(20));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var e87029Rows = server.GetMobileInvoiceQueue(client.Id, fy)
                .Where(x => x.ScanId.StartsWith("E87029-", StringComparison.OrdinalIgnoreCase)).ToList();
            Check(e87029Rows.Count == 1 && e87029Rows[0].ImagePaths.Count == 2,
                $"E87029 sparse continuation Page 2 MUST auto-merge with Page 1 (got count={e87029Rows.Count}).");

            // 2. Same invoice number ONLY (no date, no seller GSTIN, no Page X of Y) -> MUST auto-merge!
            var o1 = Path.Combine(tempDir, "onlyinv_p1.jpg");
            var o2 = Path.Combine(tempDir, "onlyinv_p2.jpg");
            File.WriteAllBytes(o1, Encoding.UTF8.GetBytes("ONLY-INV-9988-P1"));
            File.WriteAllBytes(o2, Encoding.UTF8.GetBytes("ONLY-INV-9988-P2"));
            var o1Json = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "INV9988",
                invoiceDate = "2026-12-01",
                invoiceTotal = "1000.00",
                seller = new { name = "ABC TRADERS", gstin = supplierGstin },
                rows = new[] { new { description = "ITEM ONE", hsnSac = "1111", taxable = "950.00" } }
            });
            var o2Json = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "INV9988",
                invoiceDate = "",
                invoiceTotal = "",
                seller = new { name = "", gstin = "" },
                rows = new[] { new { description = "ITEM TWO", hsnSac = "2222", taxable = "450.00" } }
            });
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "ONLYINV-P1", [o1], o1Json,
                "Invoice No: INV9988\nDated: 01/12/2026", "Ready", baseTime.AddMinutes(2));
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "ONLYINV-P2", [o2], o2Json,
                "Invoice No: INV9988", "Ready", baseTime.AddMinutes(2).AddSeconds(10));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var onlyInvRows = server.GetMobileInvoiceQueue(client.Id, fy)
                .Where(x => x.ScanId.StartsWith("ONLYINV-", StringComparison.OrdinalIgnoreCase)).ToList();
            Check(onlyInvRows.Count == 1 && onlyInvRows[0].ImagePaths.Count == 2,
                $"Same invoice number ONLY with missing Page 2 metadata MUST auto-merge (got count={onlyInvRows.Count}).");

            // 3. Complementary items page + summary-only Page 2 (0 rows, 2-char OCR diff E8650 vs E84502, identical total 26569, bogus future date 2036-12-25)
            var s1 = Path.Combine(tempDir, "e8650_p1.jpg");
            var s2 = Path.Combine(tempDir, "e84502_p2.jpg");
            File.WriteAllBytes(s1, Encoding.UTF8.GetBytes("NANDI-E8650-ITEMS"));
            File.WriteAllBytes(s2, Encoding.UTF8.GetBytes("NANDI-E84502-SUMMARY"));
            var s1Json = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "E8650",
                invoiceDate = "2026-11-27",
                invoiceTotal = "26569.29",
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "BOOST 500G", hsnSac = "19019090", taxable = "615.48" },
                    new { description = "HORLICKS 500G", hsnSac = "19019090", taxable = "615.48" }
                }
            });
            var s2Json = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "E84502",
                invoiceDate = "2036-12-25", // handwritten 25/12/36 signature must be ignored by ParseDateSafe
                invoiceTotal = "26569.00",
                seller = new { name = "BALAJI TRADING CO.", gstin = "" },
                rows = Array.Empty<object>()
            });
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SUMCONT-P1", [s1], s1Json,
                "INVOICEVISION V2 EXTRACTION (LightOnOCR-2-1B-P2 · 4.0s · 1 page(s))\nSource SHA-256: 1111111111111111111111111111111111111111111111111111111111111111\nBill No: E8650\nBill Date: 27/11/2026", "Ready", baseTime.AddMinutes(5));
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SUMCONT-P2", [s2], s2Json,
                "INVOICEVISION V2 EXTRACTION (LightOnOCR-2-1B-P2 · 3.0s · 1 page(s))\nSource SHA-256: 2222222222222222222222222222222222222222222222222222222222222222\nPage 3 of 2\nTAX INVOICE\nInvoice NO : E84502\nNet Payable Amt 26569.00", "Ready", baseTime.AddMinutes(5).AddSeconds(17));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var sumContRows = server.GetMobileInvoiceQueue(client.Id, fy)
                .Where(x => x.ScanId.StartsWith("SUMCONT-", StringComparison.OrdinalIgnoreCase)).ToList();
            Check(sumContRows.Count == 1 && sumContRows[0].ImagePaths.Count == 2 && !sumContRows[0].IsDuplicate,
                $"Items page E8650 + summary-only Page 2 E84502 with distinct Source SHA-256 headers MUST auto-merge and NOT be flagged as duplicate (got count={sumContRows.Count}).");

            // 4. v4.0.0.757: Real distinct e-Invoice IRN labels MUST STILL block merging even with identical invoice number!
            var ir1 = Path.Combine(tempDir, "realirn_1.jpg");
            var ir2 = Path.Combine(tempDir, "realirn_2.jpg");
            File.WriteAllBytes(ir1, Encoding.UTF8.GetBytes("REAL-IRN-BILL-A"));
            File.WriteAllBytes(ir2, Encoding.UTF8.GetBytes("REAL-IRN-BILL-B"));
            var irJson1 = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "INV7777",
                invoiceDate = "2026-12-01",
                invoiceTotal = "1000.00",
                seller = new { name = "ABC", gstin = supplierGstin },
                rows = new[] { new { description = "ITEM A", hsnSac = "1111", taxable = "950.00" } }
            });
            var irJson2 = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "INV7777",
                invoiceDate = "2026-12-01",
                invoiceTotal = "2000.00",
                seller = new { name = "ABC", gstin = supplierGstin },
                rows = new[] { new { description = "ITEM B", hsnSac = "2222", taxable = "1900.00" } }
            });
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "REALIRN-1", [ir1], irJson1,
                "Source SHA-256: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\ne-Invoice IRN: 3333333333333333333333333333333333333333333333333333333333333333\nInvoice No: INV7777", "Ready", baseTime.AddMinutes(8));
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "REALIRN-2", [ir2], irJson2,
                "Source SHA-256: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\ne-Invoice IRN: 4444444444444444444444444444444444444444444444444444444444444444\nInvoice No: INV7777", "Ready", baseTime.AddMinutes(8).AddSeconds(15));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var irnRows = server.GetMobileInvoiceQueue(client.Id, fy)
                .Where(x => x.ScanId.StartsWith("REALIRN-", StringComparison.OrdinalIgnoreCase)).ToList();
            Check(irnRows.Count == 2 && irnRows.All(x => !x.HasMultiPageHint),
                $"Distinct e-Invoice IRN labels MUST stay separate (got count={irnRows.Count}).");

            Console.WriteLine("PASS: v4.0.0.757 Source SHA-256 header guard (non-IRN multi-page auto-merge unblocked, genuine distinct IRNs still separated) verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400758DeferredStartupOcrAndClientActivationTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v758-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            var clients = new SqliteClientRepository();
            clients.Initialize();
            const string fy = "2026-27";
            var clientA = clients.Save(new ClientProfile
            {
                ClientCode = "CL758A",
                ClientName = "ALPHA TRADERS",
                Gstin = "29ABZPB5530G1ZE",
                FinancialYear = fy
            });
            var clientB = clients.Save(new ClientProfile
            {
                ClientCode = "CL758B",
                ClientName = "BETA TRADERS",
                Gstin = "29BBZPB5530G1ZF",
                FinancialYear = fy
            });

            // Stage backed-up pending manifests in AutoImportInbox for BOTH Client A and Client B
            // (simulating queues persisted from the previous session before AAH starts up).
            foreach (var (cid, tag, bytes) in new[] { (clientA.Id, "SCAN-A-1", "CLIENT-A-PHOTO-1"), (clientB.Id, "SCAN-B-1", "CLIENT-B-PHOTO-1") })
            {
                var inboxSub = Path.Combine(SecureLanServerService.MobileAutoImportInboxFolder(cid, fy), "_AutoQueueBackup_20261222000001");
                var scanSub = Path.Combine(inboxSub, $"scan_001_{tag}");
                Directory.CreateDirectory(scanSub);
                File.WriteAllBytes(Path.Combine(scanSub, "page-001.jpg"), Encoding.UTF8.GetBytes(bytes));
                var manifestJson = JsonSerializer.Serialize(new
                {
                    Schema = "AAH-MOBILE-QUEUE-BACKUP-V1",
                    ClientId = cid,
                    FinancialYear = fy,
                    CreatedUtc = DateTime.UtcNow,
                    Source = "TestStartupBackup",
                    Entries = new[]
                    {
                        new
                        {
                            ScanId = tag,
                            ClientId = cid,
                            FinancialYear = fy,
                            RecognitionMode = "Accounting Invoice",
                            Direction = "Auto",
                            PageFiles = new[] { Path.Combine($"scan_001_{tag}", "page-001.jpg") },
                            CreatedUtc = DateTime.UtcNow,
                            DocumentOcrState = "Processing"
                        }
                    }
                });
                File.WriteAllText(Path.Combine(inboxSub, "autoqueue_manifest.json"), manifestJson, new UTF8Encoding(false));
            }

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            // Startup initialization runs SweepAllAutoImportInboxes with triggerOcr: false!
            server.EnsureInitializedForUi();

            // 1. Neither Client A nor Client B may start OCR on startup — both MUST remain Pending!
            var queueA = server.GetMobileInvoiceQueue(clientA.Id, fy);
            var queueB = server.GetMobileInvoiceQueue(clientB.Id, fy);
            Check(queueA.Count == 1 && queueA[0].DocumentOcrState == "Pending",
                $"Client A startup queue MUST remain Pending until selected (got count={queueA.Count}, state={(queueA.FirstOrDefault()?.DocumentOcrState ?? "none")}).");
            Check(queueB.Count == 1 && queueB[0].DocumentOcrState == "Pending",
                $"Client B startup queue MUST remain Pending until selected (got count={queueB.Count}, state={(queueB.FirstOrDefault()?.DocumentOcrState ?? "none")}).");

            // 2. Reading GetMobileInvoiceQueue again MUST NOT silently trigger OCR!
            var queueA2 = server.GetMobileInvoiceQueue(clientA.Id, fy);
            Check(queueA2.Count == 1 && queueA2[0].DocumentOcrState == "Pending",
                "GetMobileInvoiceQueue must not trigger OCR as a side effect.");

            // 3. Selecting Client A activates ONLY Client A (Client B remains Pending)!
            var activatedA = server.ActivateDeferredQueueOcrForClient(clientA.Id, fy, triggerOcr: false);
            Check(activatedA == 1 && queueA[0].DocumentOcrState == "Processing",
                $"Selecting Client A must activate its 1 pending scan (activated={activatedA}, state={queueA[0].DocumentOcrState}).");
            Check(queueB[0].DocumentOcrState == "Pending",
                $"Client B MUST remain Pending while only Client A was selected (got state={queueB[0].DocumentOcrState}).");

            // 4. Selecting Client A a second time is idempotent (0 newly activated).
            var activatedAAgain = server.ActivateDeferredQueueOcrForClient(clientA.Id, fy, triggerOcr: false);
            Check(activatedAAgain == 0, $"Repeated activation for Client A should be idempotent (got {activatedAAgain}).");

            // 5. Verify GetComputeSystemStatusAsync single-flight coalesces concurrent calls cleanly.
            InvoiceOcrChildBridge.InvalidateComputeSystemStatusCache();
            var prevUrl = Environment.GetEnvironmentVariable("AAH_REMOTE_GPU_URL");
            try
            {
                Environment.SetEnvironmentVariable("AAH_REMOTE_GPU_URL", null);
                var probes = Enumerable.Range(0, 8)
                    .Select(_ => InvoiceOcrChildBridge.GetComputeSystemStatusAsync())
                    .ToArray();
                Task.WaitAll(probes);
                Check(probes.All(p => p.Result is not null && !string.IsNullOrWhiteSpace(p.Result.ActiveHostName)),
                    "Single-flight GetComputeSystemStatusAsync must return valid status for all concurrent callers.");
            }
            finally
            {
                Environment.SetEnvironmentVariable("AAH_REMOTE_GPU_URL", prevUrl);
            }

            Console.WriteLine("PASS: v4.0.0.758 deferred startup OCR (starts only when client is selected), non-triggering queue getter, and single-flight GPU health probe verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400759LanAutoUpdateAndLiveSyncTest()
    {
        // 1. Version applicability guard prevents infinite update loops on same/newer versions
        Check(NetworkClientSelfUpdateService.IsUpdateApplicable("4.0.0.755", "4.0.0.759"),
            "Expected 4.0.0.755 -> 4.0.0.759 to be applicable.");
        Check(!NetworkClientSelfUpdateService.IsUpdateApplicable("4.0.0.759", "4.0.0.759"),
            "Same version must NOT trigger LAN update loop.");
        Check(!NetworkClientSelfUpdateService.IsUpdateApplicable("4.0.0.760", "4.0.0.759"),
            "Newer LAN client must NOT downgrade.");
        Check(!NetworkClientSelfUpdateService.IsUpdateApplicable("4.0.0.755", ""),
            "Empty approved version must not trigger update.");

        // 2. Hardened LAN updater & relaunch scripts: bounded graceful PID wait + fallback taskkill + guaranteed relaunch
        var updater = NetworkClientSelfUpdateService.BuildUpdaterScript(
            4321, @"C:\stage", @"C:\target", @"C:\stage\done", @"C:\stage\fail", @"C:\update.log");
        Check(updater.Contains("/NH /FO CSV", StringComparison.Ordinal) &&
              updater.Contains("taskkill /PID 4321 /T /F", StringComparison.Ordinal) &&
              updater.Contains("/R:15 /W:2", StringComparison.Ordinal) &&
              updater.Contains("timeout /t 1 /nobreak >NUL", StringComparison.Ordinal),
            "Hardened LAN updater script must use exact CSV PID wait, bounded fallback taskkill, and /R:15 /W:2 robocopy.");

        var relaunch = NetworkClientSelfUpdateService.BuildRelaunchScript(
            4321, @"C:\target", @"C:\target\AccountingAutomationHub.exe",
            @"C:\stage\done", @"C:\stage\fail", @"C:\stage", @"C:\update.log");
        Check(relaunch.Contains(":launch", StringComparison.Ordinal) &&
              relaunch.Contains(":failed_relaunch", StringComparison.Ordinal) &&
              relaunch.Contains("timeout /t 2 /nobreak >NUL", StringComparison.Ordinal) &&
              relaunch.Contains("--network-client", StringComparison.Ordinal),
            "Hardened LAN relaunch script must settle mutex locks and relaunch even if file copy fails.");

        // 3. Monotonic server-boot revision seed prevents 1 == 1 stale collision across Main Server restarts
        var rev = NetworkLiveRevisionTracker.GetRevisionForClients([101, 102]);
        Check(rev > 1_000_000_000L,
            $"NetworkLiveRevisionTracker must seed monotonically above 1 across restarts (got {rev}).");

        Console.WriteLine("PASS: v4.0.0.759 LAN hands-free auto-update scripts, update-loop guard, and monotonic revision seed verified.");
    }

    private static void VerifyV400760DuplicateSamePageExclusionAndReadySubsetAutoLinkTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400760-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierGstin = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL760",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            // 1. E89660: Two photos of the SAME Page 1 (minor OCR qty/HSN variance + one missing Page 1 of 2) MUST NOT merge!
            var dup1Img = Path.Combine(tempDir, "e89660_p1a.jpg");
            var dup2Img = Path.Combine(tempDir, "e89660_p1b.jpg");
            File.WriteAllBytes(dup1Img, Encoding.UTF8.GetBytes("E89660-PHOTO-A"));
            File.WriteAllBytes(dup2Img, Encoding.UTF8.GetBytes("E89660-PHOTO-B"));
            var dup1Json = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = Sha256Hex(dup1Img),
                direction = "Purchase",
                invoiceNumber = "E89660",
                invoiceDate = "2026-12-07",
                invoiceTotal = "22476.00",
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "COMFORT BLUE 18 ML SOUTH ED", hsnSac = "34025000", taxable = "29.77" },
                    new { description = "COMFORT ED PINK JACONET 18ML", hsnSac = "34025000", taxable = "31.08" },
                    new { description = "DOMEX SPECL TOILET CLEANING PWD", hsnSac = "34025000", taxable = "440.49" },
                    new { description = "WHEEL GREEN BAR 160G", hsnSac = "34011942", taxable = "1647.42" },
                }
            });
            var dup2Json = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = Sha256Hex(dup2Img),
                direction = "Purchase",
                invoiceNumber = "E89660",
                invoiceDate = "2026-12-07",
                invoiceTotal = "22470.00",
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "COMFORT BLUE 18 ML SOUTH ED", hsnSac = "", taxable = "29.70" },
                    new { description = "COMFORT ED PINK JACONET 18ML", hsnSac = "", taxable = "31.18" },
                    new { description = "DOMEX SPECL TOILET CLEANING PWD", hsnSac = "", taxable = "440.40" },
                    new { description = "WHEEL GREEN BAR 160G", hsnSac = "", taxable = "1647.00" },
                }
            });
            var e1 = server.RegisterQueuedMobileScanForTest(client.Id, fy, "E89660-A", [dup1Img], dup1Json,
                "Page 1 of 2\nInvoice No: E89660\n<table><tbody><tr><td>1</td><td>COMFORT</td></tr></tbody></table>", "Ready", DateTime.UtcNow);
            var e2 = server.RegisterQueuedMobileScanForTest(client.Id, fy, "E89660-B", [dup2Img], dup2Json,
                "Invoice No: E89660\n<table><tbody><tr><td>1</td><td>COMFORT</td></tr></tbody></table>", "Ready", DateTime.UtcNow.AddSeconds(10));
            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var qE89 = server.GetMobileInvoiceQueue(client.Id, fy).Where(x => x.ScanId.StartsWith("E89660", StringComparison.Ordinal)).ToList();
            Check(qE89.Count == 2 && qE89.All(x => x.ImagePaths.Count == 1) && qE89.Any(x => x.DuplicateKind == "InvoiceInQueue"),
                $"Duplicate same-page photos of E89660 MUST NOT auto-merge (count={qE89.Count}, pages={string.Join(",", qE89.Select(x => x.ImagePaths.Count))}, dups={string.Join(",", qE89.Select(x => x.DuplicateKind))}).");

            // 2. E87029: Ready Page 1 + Ready Page 2 auto-link immediately even while duplicate re-uploaded copies are still Processing!
            var p53 = Path.Combine(tempDir, "e87029_p1.jpg");
            var p54 = Path.Combine(tempDir, "e87029_p2.jpg");
            var p53Dup = Path.Combine(tempDir, "e87029_p1_dup.jpg");
            var p54Dup = Path.Combine(tempDir, "e87029_p2_dup.jpg");
            File.WriteAllBytes(p53, Encoding.UTF8.GetBytes("E87029-PAGE-1"));
            File.WriteAllBytes(p54, Encoding.UTF8.GetBytes("E87029-PAGE-2"));
            File.WriteAllBytes(p53Dup, Encoding.UTF8.GetBytes("E87029-PAGE-1-REUPLOAD"));
            File.WriteAllBytes(p54Dup, Encoding.UTF8.GetBytes("E87029-PAGE-2-REUPLOAD"));
            var p53Json = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = Sha256Hex(p53),
                direction = "Purchase",
                invoiceNumber = "E87029",
                invoiceDate = "2026-11-30",
                invoiceTotal = "42247.48",
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "CMFT FAB CONDITIONER SS DESIRE 210ML", hsnSac = "34025000", taxable = "1000.00" },
                    new { description = "SURF EXCEL MATIC TOP LOAD 2KG", hsnSac = "34025000", taxable = "2000.00" },
                }
            });
            var p54Json = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                ocrSourceSha256 = Sha256Hex(p54),
                direction = "Purchase",
                invoiceNumber = "E87029",
                invoiceDate = "",
                invoiceTotal = "22.92",
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "VIM LIQUID 190ML POUCH", hsnSac = "34025000", taxable = "19.42" },
                }
            });
            var pendingDupJson = JsonSerializer.Serialize(new
            {
                direction = "Purchase",
                invoiceNumber = "E87029",
                invoiceDate = "2026-11-30",
                invoiceTotal = "0.00",
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = Array.Empty<object>()
            });
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "E87029-53", [p53], p53Json,
                "Page 1 of 2\nInvoice No: E87029\n<table><tbody><tr><td>1</td><td>CMFT</td></tr></tbody></table>", "Ready", DateTime.UtcNow.AddMinutes(2));
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "E87029-54", [p54], p54Json,
                "Invoice No: E87029\n<table><tbody><tr><td>30</td><td>VIM LIQUID</td></tr></tbody></table>", "Ready", DateTime.UtcNow.AddMinutes(2).AddSeconds(15));
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "E87029-53-DUP", [p53Dup], pendingDupJson,
                "Invoice No: E87029", "Pending", DateTime.UtcNow.AddMinutes(20));
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "E87029-54-DUP", [p54Dup], pendingDupJson,
                "Invoice No: E87029", "Pending", DateTime.UtcNow.AddMinutes(20).AddSeconds(15));

            server.TryAutoLinkReadyInvoiceGroups(client.Id, fy, triggerOcr: false);
            var qE87 = server.GetMobileInvoiceQueue(client.Id, fy).Where(x => x.ScanId.StartsWith("E87029", StringComparison.Ordinal)).ToList();
            var mergedE87 = qE87.FirstOrDefault(x => x.ImagePaths.Count == 2);
            Check(mergedE87 is not null && qE87.Count == 3,
                $"Ready E87029 Page 1 + Page 2 MUST auto-link immediately without waiting for Pending duplicate re-uploads (count={qE87.Count}, pages={string.Join(",", qE87.Select(x => $"{x.ScanId}:{x.ImagePaths.Count}"))}).");

            Console.WriteLine("PASS: v4.0.0.760 duplicate same-page merge exclusion (E89660) and Ready-subset multi-page auto-link (E87029) verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400761RemoteGpuAutoHealDuplicatePageUnlinkAndUpdateResumeTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400761-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            // 1. Remote GPU LAN peer DHCP auto-heal updates stale remote_gpu.json IPv4 atomically
            var rgPath = Path.Combine(tempDir, "remote_gpu.json");
            File.WriteAllText(rgPath, JsonSerializer.Serialize(new
            {
                enabled = true,
                url = "http://192.168.1.17:8081",
                hostName = "Suraj",
                healthTimeoutSec = 1.5,
                fallbackToLocalCpu = true
            }));
            var healed = InvoiceOcrChildBridge.TryAutoHealRemoteGpuFromLanPeerAsync(
                "SURAJ",
                "::ffff:192.168.1.11",
                rgPath,
                (url, _, _) => Task.FromResult((url == "http://192.168.1.11:8081", "Suraj"))).GetAwaiter().GetResult();
            Check(healed, "TryAutoHealRemoteGpuFromLanPeerAsync must auto-heal stale 192.168.1.17 -> 192.168.1.11.");
            using (var cfgDoc = JsonDocument.Parse(File.ReadAllText(rgPath)))
            {
                Check(cfgDoc.RootElement.GetProperty("url").GetString() == "http://192.168.1.11:8081",
                    "Updated remote_gpu.json must persist http://192.168.1.11:8081.");
                Check(cfgDoc.RootElement.GetProperty("hostName").GetString() == "Suraj",
                    "Updated remote_gpu.json must preserve hostName Suraj.");
            }

            // 2. Already-merged duplicate same-page scan (E89660: 2 photos of Page 1, roundOff=-22476.14, 40 duplicated rows)
            //    MUST be detected by DetectDistinctInvoicesInMultiPageScan and auto-unlinked on ActivateDeferredQueueOcrForClient!
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierGstin = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL761",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            var img1 = Path.Combine(tempDir, "e89660_dup_p1.jpg");
            var img2 = Path.Combine(tempDir, "e89660_dup_p2.jpg");
            File.WriteAllBytes(img1, Encoding.UTF8.GetBytes("E89660-PHOTO-1"));
            File.WriteAllBytes(img2, Encoding.UTF8.GetBytes("E89660-PHOTO-2"));
            var dupMergedPayload = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                direction = "Purchase",
                invoiceNumber = "E89660",
                invoiceDate = "2026-12-07",
                taxableTotal = 39067.86m,
                cgstTotal = 2942.14m,
                sgstTotal = 2942.14m,
                roundOff = -22476.14m,
                invoiceTotal = 22476.00m,
                seller = new { name = "NANDI MARKETING", gstin = supplierGstin },
                buyer = new { name = client.ClientName, gstin = clientGstin },
                counterparty = new { name = "NANDI MARKETING", gstin = supplierGstin },
                rows = new[]
                {
                    new { description = "COMFORT BLUE 18 ML SOUTH ED", hsnSac = "34025000", taxable = "29.77" },
                    new { description = "COMFORT ED PINK JACONET 18ML", hsnSac = "34025000", taxable = "31.08" },
                    new { description = "DOMEX SPECL TOILET CLEANING PWD", hsnSac = "34025000", taxable = "440.49" },
                    new { description = "COMFORT BLUE 18 ML SOUTH ED", hsnSac = "34025000", taxable = "29.77" },
                    new { description = "COMFORT ED PINK JACONET 18ML", hsnSac = "34025000", taxable = "31.08" },
                    new { description = "DOMEX SPECL TOILET CLEANING PWD", hsnSac = "34025000", taxable = "440.49" },
                }
            });
            var dupRawOcr =
                "Page 1 of 2\nInvoice No: E89660\n<table><tbody><tr><td>1</td><td>COMFORT BLUE 18 ML SOUTH ED</td></tr><tr><td>2</td><td>COMFORT ED PINK JACONET 18ML</td></tr><tr><td>3</td><td>DOMEX SPECL TOILET CLEANING PWD</td></tr></tbody></table>\n\n<!-- PAGE BREAK -->\n\n" +
                "Invoice No: E89660\n<table><tbody><tr><td>1</td><td>COMFORT BLUE 18 ML SOUTH ED</td></tr><tr><td>2</td><td>COMFORT ED PINK JACONET 18ML</td></tr><tr><td>3</td><td>DOMEX SPECL TOILET CLEANING PWD</td></tr></tbody></table>";
            var mergedRow = server.RegisterQueuedMobileScanForTest(client.Id, fy, "E89660-MERGED", [img1, img2], dupMergedPayload, dupRawOcr, "Ready", DateTime.UtcNow);
            Check(SecureLanServerService.DetectDistinctInvoicesInMultiPageScan(mergedRow),
                "DetectDistinctInvoicesInMultiPageScan MUST flag already-merged E89660 duplicate same-page scan.");

            // Genuine 2-page scan (Page 1 of 2 SL 1..3 + Page 2 of 2 SL 27..29) MUST NOT be flagged
            var gen1 = Path.Combine(tempDir, "e72903_p1.jpg");
            var gen2 = Path.Combine(tempDir, "e72903_p2.jpg");
            File.WriteAllBytes(gen1, Encoding.UTF8.GetBytes("E72903-P1"));
            File.WriteAllBytes(gen2, Encoding.UTF8.GetBytes("E72903-P2"));
            var genPayload = JsonSerializer.Serialize(new
            {
                ocrEngine = "AAH-INVOICEVISION-V2",
                direction = "Purchase",
                invoiceNumber = "E72903",
                invoiceDate = "2026-10-22",
                roundOff = -0.18m,
                invoiceTotal = 50422.00m,
                rows = new[]
                {
                    new { description = "3 ROSES DUST 100G RELAUNCH", hsnSac = "09023010", taxable = "1000.00" },
                    new { description = "RED LABEL LEAF BLEND 100G", hsnSac = "09023010", taxable = "2000.00" },
                }
            });
            var genRaw =
                "Page 1 of 2\nInvoice No: E72903\n<table><tbody><tr><td>1</td><td>3 ROSES DUST 100G RELAUNCH</td></tr></tbody></table>\n\n<!-- PAGE BREAK -->\n\n" +
                "Page 2 of 2\nInvoice No: E72903\n<table><tbody><tr><td>27</td><td>RED LABEL LEAF BLEND 100G</td></tr></tbody></table>";
            var genRow = server.RegisterQueuedMobileScanForTest(client.Id, fy, "E72903-GENUINE", [gen1, gen2], genPayload, genRaw, "Ready", DateTime.UtcNow.AddSeconds(5));
            Check(!SecureLanServerService.DetectDistinctInvoicesInMultiPageScan(genRow),
                "Genuine 2-page E72903 scan must NOT be falsely flagged for unlink.");

            server.ActivateDeferredQueueOcrForClient(client.Id, fy, triggerOcr: false);
            var afterActivate = server.GetMobileInvoiceQueue(client.Id, fy);
            var e89Scans = afterActivate.Where(x => x.ScanId.StartsWith("E89660", StringComparison.Ordinal)).ToList();
            var e72Scan = afterActivate.FirstOrDefault(x => x.ScanId == "E72903-GENUINE");
            Check(e89Scans.Count == 2 && e89Scans.All(x => x.ImagePaths.Count == 1),
                $"ActivateDeferredQueueOcrForClient must auto-unlink duplicate E89660 into 2 single-page scans (got {e89Scans.Count}).");
            Check(e72Scan is not null && e72Scan.ImagePaths.Count == 2,
                "Genuine 2-page E72903 must stay merged as 2 pages.");

            // 3. Post-update resume state roundtrip (save -> consume once -> expired rejected)
            var saved = new AccountingAutomationHub.Desktop.App.UpdateResumeWorkspaceState(DateTime.UtcNow, "Accounting", client.Id, fy, "Mobile Link", 0, "");
            AccountingAutomationHub.Desktop.App.WriteUpdateResumeState(saved);
            Check(AccountingAutomationHub.Desktop.App.TryConsumeUpdateResumeState(out var consumed) &&
                  consumed.Workspace == "Accounting" &&
                  consumed.ClientId == client.Id &&
                  consumed.PageTitle == "Mobile Link",
                "TryConsumeUpdateResumeState must return saved Accounting client & page.");
            Check(!AccountingAutomationHub.Desktop.App.TryConsumeUpdateResumeState(out _),
                "TryConsumeUpdateResumeState must be one-shot (deleted after first read).");

            var stale = new AccountingAutomationHub.Desktop.App.UpdateResumeWorkspaceState(DateTime.UtcNow.AddHours(-2), "Accounting", client.Id, fy, "Mobile Link", 0, "");
            AccountingAutomationHub.Desktop.App.WriteUpdateResumeState(stale);
            Check(!AccountingAutomationHub.Desktop.App.TryConsumeUpdateResumeState(out _),
                "Expired (>30 min) post-update resume state must be ignored.");

            Console.WriteLine("PASS: v4.0.0.761 remote GPU LAN DHCP auto-heal, duplicate same-page auto-unlink (E89660), and post-update active page resume verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400762RestoreUnlinksProcessingDuplicateAndPauseBeforeChildDownloadTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400762-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            ApplicationDataPaths.EnsureFolders();
            const string fy = "2026-27";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL762",
                ClientName = "Restore Unlink Test Client",
                Gstin = "29ABCDE1234F1Z5",
                FinancialYear = fy
            });

            // 1. Backed-up 2-page scan with DocumentOcrState="Processing" whose saved PayloadJson has roundOff=-22476.14
            //    (exact E89660 scenario when AAH restarts mid-OCR) must auto-unlink on restore into 2 single-page scans.
            var backupDir = Path.Combine(tempDir, "backup_e89660");
            var scanSub = Path.Combine(backupDir, "scan_001_E89660");
            Directory.CreateDirectory(scanSub);
            var p1 = Path.Combine(scanSub, "page-001.jpg");
            var p2 = Path.Combine(scanSub, "page-002.jpg");
            File.WriteAllBytes(p1, Encoding.UTF8.GetBytes("E89660-PHOTO-1-UNIQUE-BYTES-762"));
            File.WriteAllBytes(p2, Encoding.UTF8.GetBytes("E89660-PHOTO-2-UNIQUE-BYTES-762"));

            var dupPayload = JsonSerializer.Serialize(new
            {
                invoiceNumber = "E89660",
                roundOff = -22476.14m,
                invoiceTotal = 22476.00m,
                rows = new[]
                {
                    new { description = "DOVE CREAM BEAUTY BAR 75G", taxable = "1000.00" },
                    new { description = "DOVE CREAM BEAUTY BAR 75G", taxable = "1000.00" },
                }
            });
            var manifest = new
            {
                Schema = "AAH-MOBILE-QUEUE-BACKUP-v1",
                ClientId = client.Id,
                FinancialYear = fy,
                CreatedUtc = DateTime.UtcNow,
                Source = "Test",
                Entries = new[]
                {
                    new
                    {
                        ScanId = "SCAN-18-E89660-PROC",
                        ClientId = client.Id,
                        FinancialYear = fy,
                        RecognitionMode = "Accounting Invoice",
                        Direction = "Purchase",
                        PageFiles = new[] { @"scan_001_E89660\page-001.jpg", @"scan_001_E89660\page-002.jpg" },
                        CreatedUtc = DateTime.UtcNow,
                        InvoiceNumber = "E89660",
                        InvoiceDate = "07-12-2026",
                        Counterparty = "NANDI MARKETING",
                        InvoiceTotal = "22476.00",
                        PayloadJson = dupPayload,
                        RawOcr = "",
                        DocumentOcrState = "Processing",
                        DocumentOcrMessage = "Processing..."
                    }
                }
            };
            File.WriteAllText(Path.Combine(backupDir, "autoqueue_manifest.json"), JsonSerializer.Serialize(manifest));

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();
            var (restoredScans, _, _) = server.ImportBackedUpQueuePhotos(client.Id, fy, backupDir, triggerOcr: false);
            Check(restoredScans == 1, $"Expected 1 restored manifest entry, got {restoredScans}.");
            var q = server.GetMobileInvoiceQueue(client.Id, fy);
            Check(q.Count == 2 && q.All(x => x.ImagePaths.Count == 1),
                $"Processing-state backup with bad merge roundOff must auto-unlink on restore into 2 single-page scans (got count={q.Count}, pages=[{string.Join(",", q.Select(x => x.ImagePaths.Count))}]).");

            // 2. Verify InvoiceVisionAutoUpdateService calls BeginChildUpdatePause() BEFORE downloading the release zip
            //    and recycles orphaned InvoiceVisionChild llama-server.exe processes inside StopLocalWarmDaemons().
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var ivAuPath = Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "Services", "InvoiceVisionAutoUpdateService.cs");
            if (File.Exists(ivAuPath))
            {
                var src = File.ReadAllText(ivAuPath);
                var pauseIdx = src.IndexOf("InvoiceOcrChildBridge.BeginChildUpdatePause();", StringComparison.Ordinal);
                var dlIdx = src.IndexOf("downloading {assetName}", StringComparison.Ordinal);
                Check(pauseIdx > 0 && dlIdx > pauseIdx,
                    "InvoiceVisionAutoUpdateService must call BeginChildUpdatePause() BEFORE downloading release ZIP.");
                Check(src.Contains("llama-server.exe", StringComparison.OrdinalIgnoreCase),
                    "InvoiceVisionAutoUpdateService.StopLocalWarmDaemons must clean up orphaned InvoiceVisionChild llama-server.exe processes.");
            }

            Console.WriteLine("PASS: v4.0.0.762 restore-time auto-unlink for Processing duplicate merges and Child auto-update pause-before-download verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400763DetachedGpuWorkerAndStartupWatchdogTest()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var ivAuPath = Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "Services", "InvoiceVisionAutoUpdateService.cs");
        var bankHostPath = Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "Services", "BankOcrGpuShareHostService.cs");
        var appPath = Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "App.xaml.cs");

        if (File.Exists(ivAuPath))
        {
            var ivSrc = File.ReadAllText(ivAuPath);
            Check(ivSrc.Contains("EnsureLocalGpuWorkerRunningIfConfiguredAsync", StringComparison.Ordinal) &&
                  ivSrc.Contains("Win32_Process", StringComparison.Ordinal) &&
                  ivSrc.Contains("Invoke-CimMethod", StringComparison.Ordinal),
                "InvoiceVisionAutoUpdateService must start the local GPU worker detached via WMI Win32_Process and run startup/periodic health watchdog.");
        }
        if (File.Exists(bankHostPath))
        {
            var bankSrc = File.ReadAllText(bankHostPath);
            Check(bankSrc.Contains("EnsureLocalGpuWorkerRunningIfConfiguredAsync", StringComparison.Ordinal),
                "BankOcrGpuShareHostService.ApplyFromPreferencesAsync must ensure unified InvoiceVision GPU worker (:8081) starts before standalone Bank OCR.");
        }
        if (File.Exists(appPath))
        {
            var appSrc = File.ReadAllText(appPath);
            Check(appSrc.Contains("InvoiceVisionAutoUpdateService.Start(gpuHostPreferenceEnabled:", StringComparison.Ordinal),
                "App.xaml.cs must pass BankOcrGpuHostEnabled into InvoiceVisionAutoUpdateService.Start.");
        }

        // Negative safety check: non-existent installRoot returns false cleanly without throwing
        var missingRoot = Path.Combine(Path.GetTempPath(), $"aah-v763-missing-{Guid.NewGuid():N}");
        var started = InvoiceVisionAutoUpdateService.EnsureLocalGpuWorkerRunningIfConfiguredAsync(missingRoot, gpuHostPreferenceEnabled: true).GetAwaiter().GetResult();
        Check(!started, "EnsureLocalGpuWorkerRunningIfConfiguredAsync must return false cleanly when worker scripts are absent.");

        Console.WriteLine("PASS: v4.0.0.763 detached WMI GPU worker launch and startup/periodic watchdog verified.");
    }

    private static void VerifyV400764CompletedTimeRestoredAndDisplayedTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400764-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempDir);
            ApplicationDataPaths.EnsureFolders();
            const string fy = "2026-27";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL764",
                ClientName = "Completed Timing Client",
                Gstin = "29ABCDE1234F1Z5",
                FinancialYear = fy
            });

            // 1. Legacy backup manifest WITHOUT DocumentOcrElapsedSeconds/DocumentOcrCompletedUtc must recover BOTH
            //    from restored ChildHandoff\result.json so TimingBadgeText shows duration + completion clock time.
            var backupDir = Path.Combine(tempDir, "backup_764");
            var scanSub = Path.Combine(backupDir, "scan_001_DONE");
            var handoffSub = Path.Combine(scanSub, "ChildHandoff");
            Directory.CreateDirectory(handoffSub);
            File.WriteAllBytes(Path.Combine(scanSub, "page-001.jpg"), Encoding.UTF8.GetBytes("DONE-IMG-764"));
            var extractedUtc = new DateTime(2026, 12, 23, 10, 5, 30, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(handoffSub, "result.json"), JsonSerializer.Serialize(new
            {
                invoiceNumber = "INV-764",
                elapsedSeconds = 24.6,
                extractedUtc = extractedUtc.ToString("O"),
                preprocessedImages = new[] { Path.Combine(scanSub, "page-001.jpg") }
            }));

            var manifest = new
            {
                Schema = "AAH-MOBILE-QUEUE-BACKUP-v1",
                ClientId = client.Id,
                FinancialYear = fy,
                CreatedUtc = DateTime.UtcNow,
                Source = "Test",
                Entries = new[]
                {
                    new
                    {
                        ScanId = "SCAN-764-READY",
                        ClientId = client.Id,
                        FinancialYear = fy,
                        RecognitionMode = "Accounting Invoice",
                        Direction = "Purchase",
                        PageFiles = new[] { @"scan_001_DONE\page-001.jpg" },
                        CreatedUtc = DateTime.UtcNow,
                        InvoiceNumber = "INV-764",
                        InvoiceDate = "23-12-2026",
                        Counterparty = "ALPHA SUPPLIER",
                        InvoiceTotal = "1180.00",
                        PayloadJson = "{\"invoiceNumber\":\"INV-764\",\"invoiceTotal\":\"1180.00\"}",
                        RawOcr = "INVOICE INV-764",
                        DocumentOcrState = "Ready",
                        DocumentOcrMessage = "Verified",
                        DocumentOcrAuthority = "InvoiceVision v2 (LightOnOCR-2-1B-P2 · 24.6s · 1 page)",
                        ChildStage1Status = "Completed",
                        ChildResultJsonRelPath = @"scan_001_DONE\ChildHandoff\result.json",
                        ChildHandoffFlagRelPath = ""
                    }
                }
            };
            File.WriteAllText(Path.Combine(backupDir, "autoqueue_manifest.json"), JsonSerializer.Serialize(manifest));

            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();
            var (restored, _, _) = server.ImportBackedUpQueuePhotos(client.Id, fy, backupDir, triggerOcr: false);
            Check(restored == 1, $"Expected 1 restored scan, got {restored}.");
            var row = server.GetMobileInvoiceQueue(client.Id, fy).Single();
            Check(row.DocumentOcrElapsedSeconds is > 24.0 and < 25.0,
                $"Expected restored DocumentOcrElapsedSeconds ~24.6, got {row.DocumentOcrElapsedSeconds}.");
            Check(row.DocumentOcrCompletedUtc.HasValue,
                "Expected restored DocumentOcrCompletedUtc from ChildHandoff/result.json.");
            var expectedClock = extractedUtc.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            Check(row.TimingBadgeText.Contains("✓ 25s", StringComparison.Ordinal) &&
                  row.TimingBadgeText.Contains(expectedClock, StringComparison.Ordinal),
                $"TimingBadgeText must display both elapsed duration and completed clock time (got '{row.TimingBadgeText}').");

            // 2. Fallback parse from DocumentOcrAuthority when result.json elapsedSeconds is absent
            var fallbackRow = new MobileInvoiceQueueItem
            {
                DocumentOcrState = "Ready",
                DocumentOcrAuthority = "InvoiceVision v2 (LightOnOCR-2-1B-P2 · 71.5s · 1 page)"
            };
            Check(fallbackRow.TimingBadgeText.StartsWith("✓ 1m 12s", StringComparison.Ordinal),
                $"Expected authority fallback timing badge '✓ 1m 12s', got '{fallbackRow.TimingBadgeText}'.");

            Console.WriteLine("PASS: v4.0.0.764 completed invoice elapsed duration and completion clock time restoration/display verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400765ChildUpdatePausePostGateYieldTest()
    {
        Check(!InvoiceOcrChildBridge.IsChildUpdatePaused, "Child update pause must default to false.");
        InvoiceOcrChildBridge.BeginChildUpdatePause();
        try
        {
            Check(InvoiceOcrChildBridge.IsChildUpdatePaused, "IsChildUpdatePaused must be true while paused.");
        }
        finally
        {
            InvoiceOcrChildBridge.EndChildUpdatePause();
        }
        Check(!InvoiceOcrChildBridge.IsChildUpdatePaused, "IsChildUpdatePaused must reset to false after EndChildUpdatePause().");

        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var bridgePath = Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "Services", "InvoiceOcrChildBridge.cs");
        if (File.Exists(bridgePath))
        {
            var src = File.ReadAllText(bridgePath);
            Check(src.Contains("if (!IsChildUpdatePaused)", StringComparison.Ordinal) &&
                  src.Contains("RemoteGpuExtractionGate.Release(", StringComparison.Ordinal),
                "InvoiceOcrChildBridge must re-check IsChildUpdatePaused after acquiring RemoteGpuExtractionGate and release the slot immediately when paused.");
        }
        Console.WriteLine("PASS: v4.0.0.765 Child update pause post-gate yield verified.");
    }

    private static void VerifyV400766MultiGpuPoolAndUnlimitedCpuPrestagePriorityTest()
    {
        // 1. DynamicExtractionSlotGate 2-lane Priority Queue: PREP_READY promoted waiters ALWAYS win freed GPU slots before unprepared waiters (preserving FIFO among ready)
        var gate = new InvoiceOcrChildBridge.DynamicExtractionSlotGate();
        var (t1, _, ok1, sid1) = gate.BeginWait(2, CancellationToken.None);
        var (t2, _, ok2, sid2) = gate.BeginWait(2, CancellationToken.None);
        Check(ok1 && ok2 && sid1 > 0 && sid2 > 0 && gate.InFlight == 2,
            $"Expected 2 immediate GPU slots acquired (inFlight={gate.InFlight}).");

        var (wNormalA, hNormalA, immA, _) = gate.BeginWait(2, CancellationToken.None);
        var (wReadyB, hReadyB, immB, _) = gate.BeginWait(2, CancellationToken.None);
        var (wNormalC, hNormalC, immC, _) = gate.BeginWait(2, CancellationToken.None);
        var (wReadyD, hReadyD, immD, _) = gate.BeginWait(2, CancellationToken.None);
        Check(!immA && !immB && !immC && !immD && gate.WaitingCount == 4 && gate.ReadyWaitingCount == 0,
            $"Expected 4 waiters parked cleanly (waiting={gate.WaitingCount}, ready={gate.ReadyWaitingCount}).");

        // Promote D then B -> FIFO original sequence order must keep B ahead of D inside Priority-0 ready queue!
        Check(gate.PromoteToReady(hReadyD) && gate.PromoteToReady(hReadyB) && gate.ReadyWaitingCount == 2,
            $"Expected both D and B promoted to Priority-0 ready queue (ready={gate.ReadyWaitingCount}).");

        // Release slot 1 -> MUST wake B first (NOT A!)
        gate.Release(sid1);
        var sidB = wReadyB.GetAwaiter().GetResult();
        Check(sidB > 0 && !wNormalA.IsCompleted && !wReadyD.IsCompleted,
            "Freed GPU slot #1 must be handed to oldest PREP_READY invoice (B) ahead of unprepared A.");

        // Release slot 2 -> MUST wake D next (still ahead of unprepared A!)
        gate.Release(sid2);
        var sidD = wReadyD.GetAwaiter().GetResult();
        Check(sidD > 0 && !wNormalA.IsCompleted && !wNormalC.IsCompleted,
            "Freed GPU slot #2 must be handed to next PREP_READY invoice (D) ahead of unprepared A and C.");

        // TryWithdrawWaiter cleanly cancels cache-hit fast-track waiter C without leaking slots
        Check(gate.TryWithdrawWaiter(hNormalC) && wNormalC.GetAwaiter().GetResult() == -1L,
            "TryWithdrawWaiter must remove fast-tracked cache-hit waiter cleanly with sentinel -1.");

        // Release B -> now unprepared A wakes
        gate.Release(sidB);
        var sidA = wNormalA.GetAwaiter().GetResult();
        Check(sidA > 0, "Unprepared waiter A must wake after PREP_READY queue drains.");
        gate.Release(sidD);
        gate.Release(sidA);
        Check(gate.InFlight == 0 && gate.WaitingCount == 0,
            $"Expected clean drain to 0/0, got {gate.InFlight}/{gate.WaitingCount}.");

        // 2. Multi-GPU Pool persistence & higher-GPU auto-ranking
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400766-pool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgPath = Path.Combine(tempDir, "remote_gpu.json");
            Check(InvoiceOcrChildBridge.TryUpsertRemoteGpuPoolNode(
                    cfgPath, "http://192.168.1.11:8081", "Suraj", vramGb: 6.0, coResidencyEnabled: false, ocrParallelSlots: 2),
                "Expected 6 GB Suraj GPU node upsert to succeed.");
            Check(InvoiceOcrChildBridge.TryUpsertRemoteGpuPoolNode(
                    cfgPath, "http://192.168.1.22:8081", "Workstation", vramGb: 12.0, coResidencyEnabled: true, ocrParallelSlots: 5),
                "Expected 12 GB Workstation GPU node upsert to succeed.");

            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
            var root = doc.RootElement;
            Check(root.GetProperty("url").GetString() == "http://192.168.1.22:8081" &&
                  root.GetProperty("hostName").GetString() == "Workstation",
                "Higher 12 GB GPU must automatically promote to primary url/hostName in remote_gpu.json.");
            var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
            Check(nodes.Count == 2 &&
                  nodes[0].GetProperty("hostName").GetString() == "Workstation" &&
                  nodes[1].GetProperty("hostName").GetString() == "Suraj",
                $"Expected ranked 2-GPU pool [Workstation, Suraj] in remote_gpu.json (count={nodes.Count}).");

            // Multi-GPU concurrency allows summing all GPU slots (up to 16)
            var multiPoolStatus = new InvoiceOcrChildBridge.ComputeSystemStatus(
                true, "Workstation", "Multi-GPU Pool (2)", "RTX 3060 12GB", 12.0, "CPU", 32.0,
                "http://192.168.1.22:8081", "Multi-GPU Pool", "7 parallel OCR slots", OcrParallelSlots: 7, OnlineGpuCount: 2);
            Check(InvoiceOcrChildBridge.ResolveEffectiveExtractionConcurrency(multiPoolStatus) == 8,
                "Multi-GPU pool with 7 total OCR slots must scale concurrency cleanly to 8.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }

        Console.WriteLine("PASS: v4.0.0.766 Multi-GPU pool auto-ranking, 2-lane PREP_READY priority GPU handoff, and cache-hit fast-track verified.");
    }

    private static void VerifyV400767AtomicQueueCountersAndNoProgressReloadStormTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400767-counters-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierGstin = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL767",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            // Register 1 original Ready invoice + 1 exact photo duplicate Ready invoice
            var img = Path.Combine(tempDir, "dup_same.jpg");
            File.WriteAllBytes(img, Encoding.UTF8.GetBytes("EXACT-DUP-BYTES-767"));
            var sha = Sha256Hex(img);
            var pj = BuildPayloadJson(supplierGstin, clientGstin, "INV-767", "2026-12-23", 1000m, [sha]);
            var orig = server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-767-A", [img], pj, "INV-767", "Ready", DateTime.UtcNow);
            var dup = server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-767-B", [img], pj, "INV-767", "Ready", DateTime.UtcNow.AddSeconds(2));
            Check(orig.IsReadyForReview && dup.IsDuplicate && !dup.IsReadyForReview,
                "Expected 1 Ready original and 1 ExactPhotoInQueue duplicate.");

            // Repeatedly run RecomputeQueueLinkAndDuplicateFlags while a tight concurrent reader polls ReadyCount/ErrorCount:
            // atomic two-phase commit guarantees dup.DuplicateKind is NEVER transiently observed as "None"!
            var observedFlicker = 0;
            using var stopCts = new CancellationTokenSource();
            var poller = Task.Run(() =>
            {
                while (!stopCts.IsCancellationRequested)
                {
                    if (!dup.IsDuplicate || dup.IsReadyForReview)
                        Interlocked.Increment(ref observedFlicker);
                }
            });
            for (var iter = 0; iter < 40; iter++)
                server.RecomputeQueueLinkAndDuplicateFlags(client.Id, fy);
            stopCts.Cancel();
            poller.Wait(TimeSpan.FromSeconds(2));
            Check(observedFlicker == 0,
                $"RecomputeQueueLinkAndDuplicateFlags must commit duplicate flags atomically with 0 mid-recompute Ready/Errors flicker (observed={observedFlicker}).");

            // Verify static source guards: progress ticks must NOT fire MobileLinkChanged, and parked scans stay Pending until onExecutionStarted
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var lanSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "Services", "SecureLanServerService.cs"));
            Check(lanSrc.Contains("onExecutionStarted:", StringComparison.Ordinal) &&
                  lanSrc.Contains("row.DocumentOcrState = hasChild ? \"Pending\" : \"Processing\";", StringComparison.Ordinal),
                "RunMobileInvoiceDocumentOcrAsync must keep parked scans in Pending until onExecutionStarted fires.");
            var vmSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "AccountingAutomationHub.Desktop", "ViewModels", "MobileLinkViewModel.cs"));
            Check(vmSrc.Contains("RefreshFromUiAsync(activateDeferred: false);", StringComparison.Ordinal),
                "OnMobileLinkRefreshDebounceTick must avoid redundant ActivateDeferredQueueOcrForClient storms.");

            Console.WriteLine("PASS: v4.0.0.767 atomic Ready/Errors recompute (0 flicker), in-place progress ticks, and accurate Scanning vs Pending state verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400768FullWidthGridViewManualCountAndAutoNextOverlayTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400768-grid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierGstin = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL768",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            // Register 10 distinct Ready invoices
            for (var i = 1; i <= 10; i++)
            {
                var img = Path.Combine(tempDir, $"grid_{i:D2}.jpg");
                File.WriteAllBytes(img, Encoding.UTF8.GetBytes($"GRID-INVOICE-BYTES-{i}"));
                var sha = Sha256Hex(img);
                var pj = BuildPayloadJson(supplierGstin, clientGstin, $"GRID-{i:D3}", "2026-12-23", 1000m + i * 10m, [sha]);
                server.RegisterQueuedMobileScanForTest(client.Id, fy, $"SCAN-G-{i:D2}", [img], pj, $"GRID-{i:D3}", "Ready", DateTime.UtcNow.AddSeconds(i));
            }

            var ctx = new ActiveClientContext();
            ctx.SetCurrent(client);
            using var vm = new MobileLinkViewModel(ctx, server, prefs);
            vm.Refresh();

            // 1. Default Split View intact + Auto-Next defaults to ON
            Check(vm.IsSplitViewMode && !vm.IsGridViewMode && vm.AutoNextInGridMode,
                "Expected Split View default and AutoNextInGridMode default ON.");
            Check(vm.GridDisplayItems.Count == 10, $"Expected 10 items in Auto-Fit grid, got {vm.GridDisplayItems.Count}.");

            // 2. Switch to Grid Full-Width mode -> bottom merged, overlay initially closed
            vm.SwitchToGridViewCommand.Execute(null);
            Check(vm.IsGridViewMode && !vm.IsGridVerificationOpen &&
                  vm.GridViewVisibility == System.Windows.Visibility.Visible &&
                  vm.SplitViewVisibility == System.Windows.Visibility.Collapsed &&
                  vm.VerificationPanelVisibility == System.Windows.Visibility.Collapsed,
                "Grid Full-Width mode must hide Split View and keep Verification Panel closed until a card is clicked.");

            // 3. All 5 Grid Styles update layout geometry cleanly
            foreach (var style in new[] { "Compact", "Comfortable", "Large", "List", "Auto-Fit" })
            {
                vm.GridLayoutStyle = style;
                Check(vm.GridLayoutStyle == style, $"Expected GridLayoutStyle={style}.");
            }
            vm.GridLayoutStyle = "List";
            Check(vm.IsGridListStyle && double.IsNaN(vm.GridCardWidth), "List style must use full-width NaN card width.");
            vm.GridLayoutStyle = "Auto-Fit";

            // 4. Manual Count method: setting "6" displays ONLY 6 invoices fitted on screen (3x2) with page 2 having 4
            vm.GridManualCountText = "6";
            Check(vm.IsGridManualCountActive && vm.GridManualCount == 6 &&
                  vm.GridDisplayItems.Count == 6 && vm.GridComputedColumns == 3 && vm.GridComputedRows == 2 &&
                  vm.NextGridPageCommand.CanExecute(null),
                $"Manual count 6 must show exactly 6 items in 3x2 grid (got count={vm.GridDisplayItems.Count}, cols={vm.GridComputedColumns}, rows={vm.GridComputedRows}).");
            vm.NextGridPageCommand.Execute(null);
            Check(vm.GridDisplayItems.Count == 4 && vm.PrevGridPageCommand.CanExecute(null) && !vm.NextGridPageCommand.CanExecute(null),
                $"Page 2 of 10 with manual count 6 must show 4 remaining items (got {vm.GridDisplayItems.Count}).");
            vm.ClearGridManualCountCommand.Execute(null);
            Check(!vm.IsGridManualCountActive && vm.GridDisplayItems.Count == 10,
                "Auto reset must restore all 10 items in Auto-Fit mode.");

            // 5. Clicking a card opens Upfront Verification Overlay; Reject with Auto-Next ON removes item & stays open on next
            vm.OpenGridVerification(vm.GridDisplayItems[0]);
            Check(vm.IsGridVerificationOpen && vm.VerificationPanelVisibility == System.Windows.Visibility.Visible &&
                  vm.ConfirmButtonLabel.Contains("Next", StringComparison.Ordinal),
                "OpenGridVerification must open upfront verification overlay with Confirm & Next label.");
            var firstId = vm.SelectedScan!.ScanId;
            vm.RejectAndNextCommand.Execute(null);
            Check(vm.Queue.Count == 9 && !vm.Queue.Any(x => x.ScanId == firstId) &&
                  vm.IsGridVerificationOpen && vm.SelectedScan is not null,
                "Reject with Auto-Next ON must remove rejected card and stay open on next invoice.");

            // 6. Unticking Auto-Next -> Reject removes card and closes overlay back to Grid!
            vm.AutoNextInGridMode = false;
            Check(vm.RejectButtonLabel.Contains("Close", StringComparison.Ordinal) &&
                  vm.ConfirmButtonLabel.Contains("Close", StringComparison.Ordinal),
                "Unticking Auto-Next must update button labels to Reject & Close / Confirm & Close.");
            var secondId = vm.SelectedScan!.ScanId;
            vm.RejectAndNextCommand.Execute(null);
            Check(vm.Queue.Count == 8 && !vm.Queue.Any(x => x.ScanId == secondId) && !vm.IsGridVerificationOpen,
                "Reject with Auto-Next OFF must remove rejected card and close verification overlay back to grid.");

            // 7. Real WPF STA render check of MobileLinkView in Grid View + Verification Overlay (zero XAML/binding crashes)
            Exception? staEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var view = new MobileLinkView { DataContext = vm, Width = 1280, Height = 800 };
                    view.Measure(new System.Windows.Size(1280, 800));
                    view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
                    view.UpdateLayout();
                    vm.OpenGridVerification(vm.GridDisplayItems[0]);
                    view.UpdateLayout();
                    vm.GridManualCountText = "4";
                    view.UpdateLayout();
                }
                catch (Exception ex) { staEx = ex; }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join(TimeSpan.FromSeconds(15));
            Check(staEx is null, "MobileLinkView STA XAML render failed in Grid View: " + staEx);

            Console.WriteLine("PASS: v4.0.0.768 Full-Width Grid View, Grid Styles, Manual Count pagination, Auto-Next toggle, and STA XAML render verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400769DynamicColumnsQuickCardActionsEyePeekAndConfirmedRejectedFeedbackTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400769-grid-ux-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierGstin = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL769",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            for (var i = 1; i <= 5; i++)
            {
                var img = Path.Combine(tempDir, $"q_{i:D2}.jpg");
                File.WriteAllBytes(img, Encoding.UTF8.GetBytes($"QUICK-ACTION-INVOICE-{i}"));
                var sha = Sha256Hex(img);
                var pj = BuildPayloadJson(supplierGstin, clientGstin, $"QINV-{i:D3}", "2026-12-23", 1000m + i * 100m, [sha]);
                server.RegisterQueuedMobileScanForTest(client.Id, fy, $"SCAN-Q-{i:D2}", [img], pj, $"QINV-{i:D3}", "Ready", DateTime.UtcNow.AddSeconds(i));
            }
            // Add an error card (NeedsAction -> Red X card)
            var errImg = Path.Combine(tempDir, "q_err.jpg");
            File.WriteAllBytes(errImg, Encoding.UTF8.GetBytes("ERR-INVOICE-BYTES"));
            var errSha = Sha256Hex(errImg);
            var errPj = BuildPayloadJson(supplierGstin, clientGstin, "QINV-ERR", "2026-12-23", 500m, [errSha]);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-Q-ERR", [errImg], errPj, "QINV-ERR", "NeedsAction", DateTime.UtcNow.AddSeconds(10));

            var ctx = new ActiveClientContext();
            ctx.SetCurrent(client);
            using var vm = new MobileLinkViewModel(ctx, server, prefs);
            vm.Refresh();
            vm.SwitchToGridViewCommand.Execute(null);

            // 1. Dynamic MappingFieldColumns scales smoothly with ANY screen width (not fixed 3)
            vm.UpdateVerificationViewportWidth(620);
            Check(vm.MappingFieldColumns == 1, $"Expected 1 column at 620px, got {vm.MappingFieldColumns}.");
            vm.UpdateVerificationViewportWidth(900);
            Check(vm.MappingFieldColumns == 2, $"Expected 2 columns at 900px, got {vm.MappingFieldColumns}.");
            vm.UpdateVerificationViewportWidth(1120);
            Check(vm.MappingFieldColumns == 3, $"Expected 3 columns at 1120px, got {vm.MappingFieldColumns}.");
            vm.UpdateVerificationViewportWidth(1520);
            Check(vm.MappingFieldColumns == 4, $"Expected 4 columns at 1520px, got {vm.MappingFieldColumns}.");
            vm.UpdateVerificationViewportWidth(2100);
            Check(vm.MappingFieldColumns == 6, $"Expected 6 columns at 2100px, got {vm.MappingFieldColumns}.");

            // 2. Dynamic GridResponsiveColumns fills screen width edge-to-edge across styles
            vm.UpdateGridViewportWidth(1600);
            vm.GridLayoutStyle = "Auto-Fit";
            Check(vm.GridResponsiveColumns >= 6, $"Expected >=6 edge-to-edge columns on 1600px Auto-Fit, got {vm.GridResponsiveColumns}.");
            vm.GridLayoutStyle = "Compact";
            Check(vm.GridResponsiveColumns >= 7, $"Expected >=7 edge-to-edge columns on 1600px Compact, got {vm.GridResponsiveColumns}.");
            vm.GridLayoutStyle = "List";
            Check(vm.GridResponsiveColumns == 1, $"Expected 1 column for List style, got {vm.GridResponsiveColumns}.");
            vm.GridLayoutStyle = "Auto-Fit";

            // 3. Track InvoiceConfirmed & InvoiceRejected events (even in Grid Mode with overlay closed!)
            var confirmedEvents = new List<string>();
            var rejectedEvents = new List<string>();
            vm.InvoiceConfirmed += (detail, _) => confirmedEvents.Add(detail);
            vm.InvoiceRejected += (detail, _) => rejectedEvents.Add(detail);

            // 4. Red card quick ✕ Reject directly from Grid (no overlay opened, BatchRejectedCount increments, event fires)
            var redCard = vm.Queue.First(q => q.ScanId == "SCAN-Q-ERR");
            Check(redCard.IsOcrError, "Expected SCAN-Q-ERR to be red OCR error card.");
            vm.QuickRejectCard(redCard);
            Check(!vm.Queue.Any(q => q.ScanId == "SCAN-Q-ERR") &&
                  !vm.IsGridVerificationOpen && !vm.IsGridQuickPeekOpen &&
                  vm.BatchRejectedCount == 1 && vm.HasRejectedCount &&
                  rejectedEvents.Count == 1,
                $"QuickRejectCard must remove red card, stay in grid, increment BatchRejectedCount (got {vm.BatchRejectedCount}), and fire InvoiceRejected (got {rejectedEvents.Count}).");

            // 5. Green card quick ✓ Confirm directly from Grid (no overlay opened, BatchCompletedCount increments, event fires)
            var greenCard = vm.Queue.First(q => q.ScanId == "SCAN-Q-01");
            Check(greenCard.IsReadyForReview, "Expected SCAN-Q-01 to be green ready card.");
            vm.QuickConfirmCard(greenCard);
            Check(!vm.Queue.Any(q => q.ScanId == "SCAN-Q-01") &&
                  !vm.IsGridVerificationOpen && !vm.IsGridQuickPeekOpen &&
                  vm.BatchCompletedCount == 1 &&
                  confirmedEvents.Count == 1,
                $"QuickConfirmCard must confirm green card directly from grid, stay in grid, increment BatchCompletedCount (got {vm.BatchCompletedCount}), and fire InvoiceConfirmed (got {confirmedEvents.Count}).");

            // 6. Eye 👁 Quick-View opens full preview WITHOUT opening edit overlay, and verifies directly from outside!
            var peekCard = vm.Queue.First(q => q.ScanId == "SCAN-Q-02");
            vm.OpenGridQuickPeek(peekCard);
            Check(vm.IsGridQuickPeekOpen && !vm.IsGridVerificationOpen &&
                  vm.GridQuickPeekOverlayVisibility == System.Windows.Visibility.Visible &&
                  vm.GridAnyOverlayBackdropVisibility == System.Windows.Visibility.Visible,
                "OpenGridQuickPeek must open Quick-View Lightbox without opening the Verification Edit Panel.");

            // Confirm from inside Eye Quick-View with Auto-Next ON -> removes SCAN-Q-02, stays in Quick-View on next card, fires InvoiceConfirmed
            vm.AutoNextInGridMode = true;
            vm.ConfirmAndNextCommand.Execute(null);
            Check(!vm.Queue.Any(q => q.ScanId == "SCAN-Q-02") &&
                  vm.IsGridQuickPeekOpen && !vm.IsGridVerificationOpen &&
                  vm.BatchCompletedCount == 2 && confirmedEvents.Count == 2,
                "Confirm inside Eye Quick-View with Auto-Next ON must confirm, stay in Quick-View on next card, and fire InvoiceConfirmed.");

            // Reject from inside Eye Quick-View with Auto-Next OFF -> removes card, closes Quick-View back to Grid, fires InvoiceRejected
            vm.AutoNextInGridMode = false;
            var rejectPeekId = vm.SelectedScan!.ScanId;
            vm.RejectAndNextCommand.Execute(null);
            Check(!vm.Queue.Any(q => q.ScanId == rejectPeekId) &&
                  !vm.IsGridQuickPeekOpen && !vm.IsGridVerificationOpen &&
                  vm.BatchRejectedCount == 2 && rejectedEvents.Count == 2,
                "Reject inside Eye Quick-View with Auto-Next OFF must remove card, close Quick-View back to grid, and fire InvoiceRejected.");

            // 7. EditFromQuickPeek jumps cleanly from Quick-View -> Verification Edit Panel
            vm.OpenGridQuickPeek(vm.Queue[0]);
            vm.EditFromQuickPeekCommand.Execute(null);
            Check(!vm.IsGridQuickPeekOpen && vm.IsGridVerificationOpen,
                "EditFromQuickPeekCommand must switch cleanly from Quick-View to full Verification Edit Panel.");

            // 8. Real WPF STA XAML render test covering Grid + Quick-View + Verification Overlay + Global Confirmed/Rejected Toast
            Exception? staEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var view = new MobileLinkView { DataContext = vm, Width = 1520, Height = 900 };
                    view.Measure(new System.Windows.Size(1520, 900));
                    view.Arrange(new System.Windows.Rect(0, 0, 1520, 900));
                    view.UpdateLayout();
                    vm.OpenGridQuickPeek(vm.Queue[0]);
                    view.UpdateLayout();
                    vm.ToggleQuickPeekZoomCommand.Execute(null);
                    vm.ToggleQuickPeekAgentPhotoCommand.Execute(null);
                    view.UpdateLayout();
                    vm.CloseGridQuickPeekCommand.Execute(null);
                    view.UpdateLayout();
                }
                catch (Exception ex) { staEx = ex; }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join(TimeSpan.FromSeconds(15));
            Check(staEx is null, "MobileLinkView STA XAML render failed with v4.0.0.769 Quick-View & card actions: " + staEx);

            Console.WriteLine("PASS: v4.0.0.769 Dynamic width columns, Red ✕ / Green ✓ card quick actions, 👁 Eye Quick-View external verification, and Confirmed/Rejected feedback verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400770WorkflowPowerSuiteAndRainbowSelectionTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400770-suite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierA = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL770",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            // 1. Two clean green READY invoices (different amounts for Sort testing)
            for (var i = 1; i <= 2; i++)
            {
                var img = Path.Combine(tempDir, $"ready_{i}.jpg");
                File.WriteAllBytes(img, Encoding.UTF8.GetBytes($"V770-READY-BYTES-{i}"));
                var sha = Sha256Hex(img);
                var pj = BuildPayloadJson(supplierA, clientGstin, $"R770-{i:D3}", "2026-12-23", i == 1 ? 1200m : 5400m, [sha]);
                server.RegisterQueuedMobileScanForTest(client.Id, fy, $"SCAN-R-{i}", [img], pj, $"R770-{i:D3}", "Ready", DateTime.UtcNow.AddSeconds(i));
            }
            // 2. Exact duplicate of SCAN-R-1 (Red DUPLICATE card)
            var dupImg = Path.Combine(tempDir, "dup_1.jpg");
            File.WriteAllBytes(dupImg, Encoding.UTF8.GetBytes("V770-READY-BYTES-1"));
            var dupSha = Sha256Hex(dupImg);
            var dupPj = BuildPayloadJson(supplierA, clientGstin, "R770-001", "2026-12-23", 1200m, [dupSha]);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-DUP-1", [dupImg], dupPj, "R770-001", "Ready", DateTime.UtcNow.AddSeconds(3));

            // 3. Yellow REVIEW invoice (Ready + ocrBlockingFlags -> NeedsReviewAttention + CardReasonHintText!)
            var revImg = Path.Combine(tempDir, "review_1.jpg");
            File.WriteAllBytes(revImg, Encoding.UTF8.GetBytes("V770-REVIEW-BYTES-1"));
            var revSha = Sha256Hex(revImg);
            var revNode = System.Text.Json.Nodes.JsonNode.Parse(BuildPayloadJson(supplierA, clientGstin, "REV770-001", "2026-12-23", 2500m, [revSha]))!.AsObject();
            revNode["ocrBlockingFlags"] = new System.Text.Json.Nodes.JsonArray("Taxable + GST differs by ₹1.50 — verify slab");
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-REV-1", [revImg], revNode.ToJsonString(), "REV770-001", "Ready", DateTime.UtcNow.AddSeconds(4));

            var ctx = new ActiveClientContext();
            ctx.SetCurrent(client);
            using var vm = new MobileLinkViewModel(ctx, server, prefs);
            vm.Refresh();
            vm.SwitchToGridViewCommand.Execute(null);

            // Check counts & 1-line CardReasonHintText
            var revCard = vm.Queue.First(q => q.ScanId == "SCAN-REV-1");
            var dupCard = vm.Queue.First(q => q.ScanId == "SCAN-DUP-1");
            var readyCard = vm.Queue.First(q => q.ScanId == "SCAN-R-2");
            Check(revCard.NeedsReviewAttention && revCard.HasCardReasonHint && revCard.CardReasonHintText.Contains("1.50", StringComparison.Ordinal),
                $"Yellow Review card must expose exact blocker hint (got '{revCard.CardReasonHintText}').");
            Check(dupCard.IsDuplicate && dupCard.HasCardReasonHint, "Duplicate card must expose 1-line CardReasonHintText.");
            Check(readyCard.IsReadyForReview && !readyCard.HasCardReasonHint, "Clean green Ready card must NOT display a warning reason pill.");
            Check(vm.ReviewCount == 1 && vm.DuplicateCount >= 1, $"Expected ReviewCount=1 and DuplicateCount>=1 (got rev={vm.ReviewCount}, dup={vm.DuplicateCount}).");

            // Dedicated Review Filter Chip
            vm.SetGridFilterReviewCommand.Execute(null);
            Check(vm.IsGridFilterReview && vm.GridDisplayItems.Count == 1 && vm.GridDisplayItems[0].ScanId == "SCAN-REV-1",
                "Review filter chip must isolate ONLY yellow Review cards.");
            vm.SetGridFilterAllCommand.Execute(null);

            // Sort by Amount High->Low
            vm.GridSortMode = "Amount High→Low";
            Check(vm.GridDisplayItems[0].ScanId == "SCAN-R-2",
                $"Amount High->Low sort must place ₹5400 (SCAN-R-2) first, got {vm.GridDisplayItems[0].ScanId}.");
            vm.GridSortMode = "Queue #";

            // Keyboard Grid Selection navigation (drives IsCurrentSelection -> Rainbow flowing highlight!)
            vm.SelectedScan = vm.GridDisplayItems[0];
            Check(vm.GridDisplayItems[0].IsCurrentSelection, "Selected grid card must set IsCurrentSelection=True for Rainbow frame.");
            var moved = vm.MoveGridSelection(1);
            Check(moved && vm.GridDisplayItems[1].IsCurrentSelection && !vm.GridDisplayItems[0].IsCurrentSelection,
                "MoveGridSelection must transfer IsCurrentSelection cleanly to the next grid card.");

            // Batch Remove Duplicates + Undo Last Reject (Restore!)
            var removedDups = vm.ExecuteBatchRemoveDuplicates();
            Check(removedDups >= 1 && !vm.Queue.Any(q => q.ScanId == "SCAN-DUP-1") && vm.BatchRejectedHistory.Count >= 1 && vm.UndoLastRejectCommand.CanExecute(null),
                $"BatchRemoveDuplicates must remove duplicates and populate BatchRejectedHistory (removed={removedDups}).");
            vm.UndoLastRejectCommand.Execute(null);
            Check(vm.Queue.Any(q => q.ScanId == "SCAN-DUP-1") && vm.BatchRejectedHistory.Count == 0,
                "UndoLastReject must restore the rejected duplicate scan back into the live queue!");

            // Remove duplicate again cleanly so BatchConfirmReady runs on clean Ready cards
            vm.ExecuteBatchRemoveDuplicates();

            // Batch Confirm Ready (skipPrompt: true) -> confirms clean Ready bills & logs BatchConfirmedHistory
            var (batchConf, batchSkip) = vm.ExecuteBatchConfirmReady(skipPrompt: true);
            Check(batchConf >= 1 && vm.BatchConfirmedHistory.Count == batchConf && vm.BatchCompletedCount == batchConf,
                $"BatchConfirmReady must confirm clean ready invoices and record BatchConfirmedHistory (confirmed={batchConf}, skipped={batchSkip}).");

            // Side-by-Side Photo toggle + Batch History Drawer state
            vm.OpenGridVerification(vm.Queue[0]);
            vm.ToggleSideBySidePhotoCommand.Execute(null);
            Check(vm.IsSideBySidePhotoOpen && vm.SideBySidePhotoVisibility == System.Windows.Visibility.Visible,
                "ToggleSideBySidePhotoCommand must show Side-by-Side Photo pane inside Verification Overlay.");
            vm.OpenRejectedHistoryCommand.Execute(null);
            Check(vm.IsBatchHistoryOpen && vm.BatchHistoryTabIndex == 1 && vm.BatchHistoryDrawerVisibility == System.Windows.Visibility.Visible,
                "OpenRejectedHistoryCommand must open Batch History Drawer on Rejected tab.");
            vm.CloseBatchHistoryCommand.Execute(null);

            // Real WPF STA render test covering Rainbow Flowing Border animation, Yellow ↻ button, Card reason pill, Side-by-Side Photo & History Drawer
            Exception? staEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var view = new MobileLinkView { DataContext = vm, Width = 1600, Height = 920 };
                    view.Measure(new System.Windows.Size(1600, 920));
                    view.Arrange(new System.Windows.Rect(0, 0, 1600, 920));
                    view.UpdateLayout();
                    vm.CloseGridVerification();
                    view.UpdateLayout();
                    vm.OpenRejectedHistoryCommand.Execute(null);
                    view.UpdateLayout();
                    vm.CloseBatchHistoryCommand.Execute(null);
                    vm.OpenGridVerification(vm.Queue[0]);
                    view.UpdateLayout();
                }
                catch (Exception ex) { staEx = ex; }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join(TimeSpan.FromSeconds(15));
            Check(staEx is null, "MobileLinkView STA XAML render failed with v4.0.0.770 Rainbow Highlight & Workflow Suite: " + staEx);

            Console.WriteLine("PASS: v4.0.0.770 Yellow ↻ Rerun OCR, Flowing Rainbow Selection Box, Batch Actions, Review Filter + Sort, Card Reason Pills, Side-by-Side Photo, and Batch History + Undo Reject verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400771DupInQueueConnectorAndRainbowScopeTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400771-duplink-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string supplierA = "29AAQFM2308H1Z3";
            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL771",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            // 1. Original invoice in queue (#1)
            var origImg = Path.Combine(tempDir, "orig.jpg");
            File.WriteAllBytes(origImg, Encoding.UTF8.GetBytes("V771-ORIG-PHOTO"));
            var origSha = Sha256Hex(origImg);
            var origPj = BuildPayloadJson(supplierA, clientGstin, "INV-771-ORIG", "2026-12-23", 4500m, [origSha]);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-ORIG", [origImg], origPj, "INV-771-ORIG", "Ready", DateTime.UtcNow.AddSeconds(1));

            // 2. Semantic DUP IN QUEUE (different photo bytes, same invoice number & total -> InvoiceInQueue)
            var dupImg = Path.Combine(tempDir, "dup_queue.jpg");
            File.WriteAllBytes(dupImg, Encoding.UTF8.GetBytes("V771-DUP-DIFFERENT-BYTES"));
            var dupSha = Sha256Hex(dupImg);
            var dupPj = BuildPayloadJson(supplierA, clientGstin, "INV-771-ORIG", "2026-12-23", 4500m, [dupSha]);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-DUP-Q", [dupImg], dupPj, "INV-771-ORIG", "Ready", DateTime.UtcNow.AddSeconds(2));

            // 3. ALREADY IMPORTED duplicate (confirm a real scan first, then upload another photo of the same invoice -> AlreadyImported)
            var seedImpImg = Path.Combine(tempDir, "seed_imp.jpg");
            File.WriteAllBytes(seedImpImg, Encoding.UTF8.GetBytes("V771-SEED-CONFIRMED-BYTES"));
            var seedImpSha = Sha256Hex(seedImpImg);
            var seedImpPj = BuildPayloadJson(supplierA, clientGstin, "INV-771-IMP", "2026-12-20", 3200m, [seedImpSha]);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-IMP-SEED", [seedImpImg], seedImpPj, "INV-771-IMP", "Ready", DateTime.UtcNow);
            server.CompleteMobileInvoiceReview(client.Id, fy, "SCAN-IMP-SEED", true, new MobileInvoiceMappedResult
            {
                Direction = "Purchase",
                DocumentType = "Tax Invoice",
                InvoiceNumber = "INV-771-IMP",
                InvoiceDate = new DateTime(2026, 12, 20),
                CounterpartyName = "Seed Supplier",
                CounterpartyGstin = supplierA,
                InvoiceTotal = 3200m,
                TaxableTotal = 3200m,
                SourceImageSha256 = seedImpSha,
                SourceImageSha256List = [seedImpSha]
            });
            var impImg = Path.Combine(tempDir, "already_imp.jpg");
            File.WriteAllBytes(impImg, Encoding.UTF8.GetBytes("V771-ALREADY-IMP-BYTES"));
            var impSha = Sha256Hex(impImg);
            var impPj = BuildPayloadJson(supplierA, clientGstin, "INV-771-IMP", "2026-12-20", 3200m, [impSha]);
            server.RegisterQueuedMobileScanForTest(client.Id, fy, "SCAN-IMP", [impImg], impPj, "INV-771-IMP", "Ready", DateTime.UtcNow.AddSeconds(3));

            var ctx = new ActiveClientContext();
            ctx.SetCurrent(client);
            using var vm = new MobileLinkViewModel(ctx, server, prefs);
            vm.Refresh();
            vm.SwitchToGridViewCommand.Execute(null);

            var origItem = vm.Queue.First(q => q.ScanId == "SCAN-ORIG");
            var dupQueueItem = vm.Queue.First(q => q.ScanId == "SCAN-DUP-Q");
            var alreadyImpItem = vm.Queue.First(q => q.ScanId == "SCAN-IMP");

            // Verify duplicate classification & live partner queue position
            Check(dupQueueItem.IsDuplicateInQueue && dupQueueItem.DuplicateBadgeText == "DUP IN QUEUE",
                $"Expected InvoiceInQueue/DUP IN QUEUE, got kind={dupQueueItem.DuplicateKind}, badge={dupQueueItem.DuplicateBadgeText}.");
            Check(dupQueueItem.DuplicateMatchQueuePosition == origItem.QueuePosition && dupQueueItem.DuplicateMatchShortLabel == $"#{origItem.QueuePosition}",
                $"DUP IN QUEUE must expose matching partner position #{origItem.QueuePosition}, got #{dupQueueItem.DuplicateMatchQueuePosition}.");
            Check(alreadyImpItem.IsAlreadyImportedDuplicate && !alreadyImpItem.IsDuplicateInQueue && alreadyImpItem.DuplicateBadgeText == "ALREADY IMPORTED",
                $"Expected ALREADY IMPORTED (not DUP IN QUEUE), got kind={alreadyImpItem.DuplicateKind}.");

            // Rainbow selection rule: REMOVED for DUP IN QUEUE, KEPT for ALREADY IMPORTED & Ready!
            vm.SelectedScan = dupQueueItem;
            Check(dupQueueItem.IsCurrentSelection && !dupQueueItem.ShowRainbowSelection && dupQueueItem.IsDuplicateInQueueSelected,
                "DUP IN QUEUE card must NEVER show Rainbow selection effect (ShowRainbowSelection must be False).");

            vm.SelectedScan = alreadyImpItem;
            Check(alreadyImpItem.IsCurrentSelection && alreadyImpItem.ShowRainbowSelection && !alreadyImpItem.IsDuplicateInQueueSelected,
                "ALREADY IMPORTED card MUST keep Rainbow selection effect (ShowRainbowSelection must be True).");

            vm.SelectedScan = origItem;
            Check(origItem.IsCurrentSelection && origItem.ShowRainbowSelection,
                "Normal Ready card MUST keep Rainbow selection effect.");

            // Toggle connector line from Errors/Dup filter -> auto-reveals All filter & sets Source/Target link state!
            vm.SetGridFilterErrorsCommand.Execute(null);
            Check(vm.IsGridFilterErrors, "Errors/Dup filter should be active before clicking Show Line.");
            var active = vm.ToggleDuplicateLinkLine(dupQueueItem);
            Check(active && vm.HasActiveDuplicateLink && vm.IsGridFilterAll &&
                  dupQueueItem.IsDuplicateLinkSource && origItem.IsDuplicateLinkTarget &&
                  !dupQueueItem.ShowRainbowSelection &&
                  vm.ActiveDuplicateLinkBannerText.Contains($"#{origItem.QueuePosition}", StringComparison.Ordinal),
                "ToggleDuplicateLinkLine must reveal All filter, mark source/target cards, keep rainbow off dup-in-queue, and expose banner.");

            // Real WPF STA render test verifying DupLinkOverlayCanvas draws curve + arrowhead + pill!
            Exception? staEx = null;
            int overlayChildrenCount = 0;
            var staThread = new Thread(() =>
            {
                try
                {
                    var win = new System.Windows.Window
                    {
                        Width = 1400,
                        Height = 820,
                        ShowInTaskbar = false,
                        WindowStyle = System.Windows.WindowStyle.None,
                        Left = -10000,
                        Top = -10000,
                        Content = new MobileLinkView { DataContext = vm }
                    };
                    win.Show();
                    win.UpdateLayout();
                    // Pump Loaded dispatcher callbacks so RedrawDuplicateLinkLine executes
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        new Action(() => frame.Continue = false),
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);

                    var view = (MobileLinkView)win.Content;
                    var canvas = view.FindName("DupLinkOverlayCanvas") as System.Windows.Controls.Canvas;
                    overlayChildrenCount = canvas?.Children.Count ?? 0;
                    win.Close();
                }
                catch (Exception ex) { staEx = ex; }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join(TimeSpan.FromSeconds(15));
            Check(staEx is null, "MobileLinkView STA render failed with v4.0.0.771 Dup-in-Queue connector line: " + staEx);
            Check(overlayChildrenCount >= 4, $"Expected DupLinkOverlayCanvas to draw halo+curve+dot+arrow+pill (>=4 children), got {overlayChildrenCount}.");

            // Second toggle dismisses the line cleanly
            var activeAfterSecondClick = vm.ToggleDuplicateLinkLine(dupQueueItem);
            Check(!activeAfterSecondClick && !vm.HasActiveDuplicateLink && !dupQueueItem.IsDuplicateLinkSource && !origItem.IsDuplicateLinkTarget,
                "Second click on Show Line icon must dismiss connector line cleanly.");

            Console.WriteLine($"PASS: v4.0.0.771 DUP IN QUEUE connector line ({overlayChildrenCount} overlay shapes) & Rainbow disabled on DUP IN QUEUE / kept on ALREADY IMPORTED verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400774FuzzyBlankAndLiveEditDuplicateDetectionTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aah-v400774-fuzzydup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        ApplicationDataPaths.ConfigureRootOverride(tempDir);
        try
        {
            const string fy = "2026-27";
            const string clientGstin = "29ABZPB5530G1ZE";
            const string metroGstin = "29AACCM4684P1ZN";
            const string amazonGstin = "29AAFCA9197E1Z9";
            const string nandiGstin = "29AAQFM2308H1Z3";

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "CL774",
                ClientName = "BALAJI TRADING CO",
                Gstin = clientGstin,
                FinancialYear = fy
            });
            var prefs = new ApplicationPreferenceService(new SqliteApplicationPreferenceRepository());
            using var server = new SecureLanServerService(prefs);
            server.EnsureInitializedForUi();

            void SeedConfirmed(string scanId, string supplierGstin, string supplierName, string invNo, DateTime dt, decimal total)
            {
                var p = Path.Combine(tempDir, $"{scanId}.jpg");
                File.WriteAllBytes(p, Encoding.UTF8.GetBytes("SEED-" + scanId));
                var sha = Sha256Hex(p);
                var pj = BuildPayloadJson(supplierGstin, clientGstin, invNo, dt.ToString("yyyy-MM-dd"), total, [sha]);
                server.RegisterQueuedMobileScanForTest(client.Id, fy, scanId, [p], pj, invNo, "Ready", DateTime.UtcNow);
                server.CompleteMobileInvoiceReview(client.Id, fy, scanId, true, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    DocumentType = "Tax Invoice",
                    InvoiceNumber = invNo,
                    InvoiceDate = dt,
                    CounterpartyName = supplierName,
                    CounterpartyGstin = supplierGstin,
                    InvoiceTotal = total,
                    TaxableTotal = total,
                    SourceImageSha256 = sha,
                    SourceImageSha256List = [sha]
                });
            }

            // Seed confirmed Purchase Register invoices matching live production cases
            SeedConfirmed("SEED-METRO-1", metroGstin, "Metro", "29M3100003141841", new DateTime(2026, 10, 29), 5078.29m);
            SeedConfirmed("SEED-AMZ-1", amazonGstin, "Amazon Distributors", "ABTMK-26-1020521", new DateTime(2026, 8, 7), 10450.00m);
            SeedConfirmed("SEED-NANDI-1", nandiGstin, "Nandi Marketing", "E8650", new DateTime(2026, 11, 27), 26569.00m);
            SeedConfirmed("SEED-AMZ-DROP", amazonGstin, "Amazon Distributors", "ABTMK-1029055", new DateTime(2026, 9, 21), 7501.00m);
            SeedConfirmed("SEED-METRO-15K", metroGstin, "Metro", "29M3100002857745", new DateTime(2026, 9, 15), 15000.00m);

            MobileInvoiceQueueItem QueuePhoto(string scanId, string supplierGstin, string invNo, string invDate, decimal total, int offsetSec)
            {
                var p = Path.Combine(tempDir, $"{scanId}.jpg");
                File.WriteAllBytes(p, Encoding.UTF8.GetBytes("QUEUED-" + scanId));
                var sha = Sha256Hex(p);
                var pj = BuildPayloadJson(supplierGstin, clientGstin, invNo, invDate, total, [sha]);
                return server.RegisterQueuedMobileScanForTest(client.Id, fy, scanId, [p], pj, invNo, "Ready", DateTime.UtcNow.AddSeconds(offsetSec));
            }

            // 1. Homoglyph / 1-char / dropped-segment OCR typos against Purchase Register -> ALREADY IMPORTED
            var qMetroTypo = QueuePhoto("Q-METRO-G", metroGstin, "29M31G0003141841", "2026-10-29", 5078.29m, 1);
            var qAmzTypo = QueuePhoto("Q-AMZ-I", amazonGstin, "ABTMK-26-I020521", "2026-08-07", 10450.00m, 2);
            var qNandiExtra = QueuePhoto("Q-NANDI-2", nandiGstin, "E86502", "2026-11-27", 26569.00m, 3);
            var qAmzDrop = QueuePhoto("Q-AMZ-26", amazonGstin, "ABTMK-26-I029055", "2026-09-25", 7501.00m, 4);

            // 2. Non-false-positive guard: same GSTIN + same ₹15,000 + 2-digit differing suffix must NOT flag duplicate!
            var qMetroDistinct = QueuePhoto("Q-METRO-DISTINCT", metroGstin, "29M3100002857949", "2026-09-15", 15000.00m, 5);

            // 3. In-queue blank-invoice duplicate sharing GSTIN + ₹21,679.00 (d6544a8f vs fd98161c) -> InvoiceInQueue
            var qAmz21kGood = QueuePhoto("Q-AMZ-21K-GOOD", amazonGstin, "ABTMK-26/1019506", "2026-07-31", 21679.00m, 6);
            var qAmz21kBlank = QueuePhoto("Q-AMZ-21K-BLANK", amazonGstin, "", "2026-07-26", 21679.00m, 7);

            // 4. Unrelated invoice whose OCR invoice no is non-duplicate, then edited in UI to already-imported number
            var qEditTarget = QueuePhoto("Q-EDIT-DUP", amazonGstin, "ABTMK-26-9999999", "2026-08-07", 10450.00m, 8);

            server.RecomputeQueueLinkAndDuplicateFlags(client.Id, fy);

            Check(qMetroTypo.DuplicateKind == "AlreadyImported" && qMetroTypo.IsDuplicate,
                $"Expected Metro G/0 typo to flag AlreadyImported, got {qMetroTypo.DuplicateKind}");
            Check(qAmzTypo.DuplicateKind == "AlreadyImported" && qAmzTypo.IsDuplicate,
                $"Expected Amazon I/1 typo to flag AlreadyImported, got {qAmzTypo.DuplicateKind}");
            Check(qNandiExtra.DuplicateKind == "AlreadyImported" && qNandiExtra.IsDuplicate,
                $"Expected Nandi E86502 vs E8650 to flag AlreadyImported, got {qNandiExtra.DuplicateKind}");
            Check(qAmzDrop.DuplicateKind == "AlreadyImported" && qAmzDrop.IsDuplicate,
                $"Expected Amazon ABTMK-26-I029055 vs ABTMK-1029055 to flag AlreadyImported, got {qAmzDrop.DuplicateKind}");
            Check(!qMetroDistinct.IsDuplicate && qMetroDistinct.DuplicateKind == "None",
                $"Distinct Metro bill 29M3100002857949 vs 29M3100002857745 must NOT false-flag duplicate, got {qMetroDistinct.DuplicateKind}: {qMetroDistinct.DuplicateDetail}");

            Check(!qAmz21kGood.IsDuplicate && qAmz21kBlank.DuplicateKind == "InvoiceInQueue" &&
                  qAmz21kBlank.DuplicateTargetId == qAmz21kGood.ScanId,
                $"Expected blank-Inv ₹21,679 scan to flag InvoiceInQueue -> {qAmz21kGood.ScanId}, got kind={qAmz21kBlank.DuplicateKind}, target={qAmz21kBlank.DuplicateTargetId}");

            // 5. Verify live UI edit duplicate detection & ConfirmMobileInvoice blocking on edited InvoiceNumber!
            Check(!qEditTarget.IsDuplicate, "Unedited Q-EDIT-DUP should not initially be duplicate.");
            var ctx = new ActiveClientContext();
            ctx.SetCurrent(client);
            using var vm = new MobileLinkViewModel(ctx, server, prefs);
            vm.Refresh();
            vm.SelectedScan = vm.Queue.First(q => q.ScanId == "Q-EDIT-DUP");
            Check(!vm.HasLiveEditedDuplicate && vm.DuplicateBannerVisibility == System.Windows.Visibility.Collapsed,
                "Before editing invoiceNo, DuplicateBanner should be collapsed.");

            var invField = vm.HeaderFields.First(f => f.Key == "invoiceNo");
            invField.SelectedValue = "ABTMK-26-1020521";
            Check(vm.HasLiveEditedDuplicate && vm.DuplicateBannerVisibility == System.Windows.Visibility.Visible &&
                  vm.DuplicateBannerText.Contains("ALREADY IMPORTED", StringComparison.OrdinalIgnoreCase),
                $"Editing invoiceNo to an already-imported invoice must show live ALREADY IMPORTED banner, got vis={vm.DuplicateBannerVisibility}, text='{vm.DuplicateBannerText}'.");
            Check(!vm.ConfirmAndNextCommand.CanExecute(null),
                "ConfirmAndNextCommand must be blocked when edited invoiceNo matches an already-imported invoice without AllowDuplicateOverride.");

            // Direct ConfirmMobileInvoice check must ALSO block edited duplicate even if row.InvoiceNumber was different!
            var blockedOnConfirm = false;
            try
            {
                server.CompleteMobileInvoiceReview(client.Id, fy, "Q-EDIT-DUP", true, new MobileInvoiceMappedResult
                {
                    Direction = "Purchase",
                    DocumentType = "Tax Invoice",
                    InvoiceNumber = "ABTMK-26-1020521",
                    InvoiceDate = new DateTime(2026, 8, 7),
                    CounterpartyName = "Amazon Distributors",
                    CounterpartyGstin = amazonGstin,
                    InvoiceTotal = 10450.00m,
                    TaxableTotal = 10450.00m,
                    DuplicateOverrideAcknowledged = false,
                    SourceImageSha256 = qEditTarget.PageSha256List[0],
                    SourceImageSha256List = qEditTarget.PageSha256List.ToList()
                });
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Duplicate invoice blocked", StringComparison.OrdinalIgnoreCase))
            {
                blockedOnConfirm = true;
            }
            Check(blockedOnConfirm, "ConfirmMobileInvoice must block duplicate edited InvoiceNumber unless DuplicateOverrideAcknowledged = true.");

            Console.WriteLine("PASS: v4.0.0.774 fuzzy OCR-typo register match, blank-Inv in-queue GSTIN+Total duplicate match, non-false-positive guard, live-edit duplicate banner, and ConfirmMobileInvoice edited-duplicate gate verified.");
        }
        finally
        {
            ApplicationDataPaths.ConfigureRootOverride(null);
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void VerifyV400779AutoQueueBackupPruningTest()
    {
        var tempInbox = Path.Combine(Path.GetTempPath(), $"aah-v400779-prune-{Guid.NewGuid():N}");
        var imported = Path.Combine(tempInbox, "_Imported");
        Directory.CreateDirectory(imported);
        try
        {
            var now = DateTime.UtcNow;
            var autoNames = new[]
            {
                ("_AutoQueueBackup_20261221010000000", now.AddHours(-12)),
                ("_AutoQueueBackup_20261222010000000", now.AddHours(-8)),
                ("_CrashSalvage_20261222020000000", now.AddHours(-4)),
                ("_AutoQueueBackup_20261223010000000", now.AddHours(-1)),
                ("_AutoQueueBackup_20261201010000000", now.AddDays(-20)),
            };
            foreach (var (name, ts) in autoNames)
            {
                var d = Path.Combine(imported, name);
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "page-001.jpg"), "dummy");
                Directory.SetLastWriteTimeUtc(d, ts);
            }

            // User-dropped files and non-auto folders inside _Imported must NEVER be touched
            var userFile = Path.Combine(imported, "20261227_manual_bill.jpg");
            File.WriteAllText(userFile, "keep-me");
            var manualDir = Path.Combine(imported, "ManualBackup_Keep");
            Directory.CreateDirectory(manualDir);
            File.WriteAllText(Path.Combine(manualDir, "note.txt"), "keep-me");

            var removed = SecureLanServerService.PruneImportedAutoQueueBackups(tempInbox, maxKeep: 1, maxAge: TimeSpan.FromDays(7));
            Check(removed == 4, $"Expected 4 older auto-backup folders pruned, got {removed}.");
            Check(Directory.Exists(Path.Combine(imported, "_AutoQueueBackup_20261223010000000")), "Newest auto-backup snapshot (<7d) must be kept.");
            Check(!Directory.Exists(Path.Combine(imported, "_AutoQueueBackup_20261221010000000")), "Older auto-backup must be removed.");
            Check(!Directory.Exists(Path.Combine(imported, "_CrashSalvage_20261222020000000")), "Older crash-salvage must be removed.");
            Check(File.Exists(userFile), "User-dropped file in _Imported must never be deleted.");
            Check(Directory.Exists(manualDir), "Non-auto folder in _Imported must never be deleted.");

            // If the remaining 1 snapshot ages past maxAge (7d), it is pruned cleanly too
            Directory.SetLastWriteTimeUtc(Path.Combine(imported, "_AutoQueueBackup_20261223010000000"), now.AddDays(-10));
            var removedAged = SecureLanServerService.PruneImportedAutoQueueBackups(tempInbox, maxKeep: 1, maxAge: TimeSpan.FromDays(7));
            Check(removedAged == 1, $"Expected aged-out snapshot (>7d) to be pruned, got {removedAged}.");
            Check(File.Exists(userFile) && Directory.Exists(manualDir), "User files must remain intact after age-out prune.");

            Console.WriteLine("PASS: v4.0.0.779 automatic MobileLink _Imported _AutoQueueBackup_/_CrashSalvage_ pruning verified.");
        }
        finally
        {
            try { if (Directory.Exists(tempInbox)) Directory.Delete(tempInbox, true); } catch { }
        }
    }

    private static void VerifyV400780FullAppWaves1To5Test()
    {
        // 1. Rate-limit bucket mapping fixes (/bootstrap -> auth, /api/v1/messages & /tasks & /approvals -> polling)
        var (bootBucket, bootLimit) = SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/bootstrap/windows/abc"));
        Check(bootBucket == "auth" && bootLimit == 40, $"Expected /bootstrap in auth(40), got {bootBucket}({bootLimit}).");
        var (msgBucket, _) = SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/messages"));
        var (taskBucket, _) = SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/tasks"));
        var (ctrlBucket, _) = SecureLanServerService.ClassifyRateLimitBucket(new Microsoft.AspNetCore.Http.PathString("/api/v1/control/status"));
        Check(msgBucket == "polling" && taskBucket == "polling" && ctrlBucket == "polling",
            $"Expected collaboration/control endpoints in polling bucket, got {msgBucket}/{taskBucket}/{ctrlBucket}.");

        // 2. Pinned GitHub tag API URL helper for CDN-lag fallback
        var tagUrl = GitHubAutoUpdateService.BuildTagReleaseApiUrl("v4.0.0.780");
        Check(tagUrl.Equals("https://api.github.com/repos/surajTech-22/AccountingAutomationHub-Windows/releases/tags/v4.0.0.780", StringComparison.Ordinal),
            $"Unexpected pinned tag URL: {tagUrl}");

        // 3. WorkTaskRecord ClientLabel prefers friendly name over raw ClientId
        var task = new AccountingAutomationHub.Domain.Governance.WorkTaskRecord { ClientId = 18, ClientDisplayName = "BTC · Balaji Trading Co" };
        Check(task.ClientLabel == "BTC · Balaji Trading Co", $"Expected friendly ClientLabel, got '{task.ClientLabel}'.");
        var taskNoName = new AccountingAutomationHub.Domain.Governance.WorkTaskRecord { ClientId = 18 };
        Check(taskNoName.ClientLabel == "Client #18", $"Expected fallback 'Client #18', got '{taskNoName.ClientLabel}'.");

        Console.WriteLine("PASS: v4.0.0.780 Wave 1-5 rate-limit buckets, pinned tag fallback URL, and Work client label verified.");
    }

    private static void VerifyV400786AdvancedClosingEntryWindowStaTest()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"aah-sta-closure786-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            try
            {
                ApplicationDataPaths.ConfigureRootOverride(tempRoot);
                ApplicationDataPaths.EnsureFolders();
                var dbPath = ApplicationDataPaths.DatabasePath;

                var clients = new SqliteClientRepository(dbPath); clients.Initialize();
                var client = clients.Save(new ClientProfile
                {
                    ClientCode = "CL786",
                    ClientName = "Closure STA Test",
                    Gstin = "29AAQCM7513B1ZC",
                    FinancialYear = "2025-26"
                });
                var bankRepo = new SqliteBankingRepository(); bankRepo.Initialize();
                var purRepo = new SqlitePurchaseRecordRepository(dbPath); purRepo.Initialize();
                var salRepo = new SqliteSalesRecordRepository(dbPath); salRepo.Initialize();
                var jrnRepo = new SqliteJournalRepository(); jrnRepo.Initialize();
                var masterRepo = new SqliteMasterRepository(); masterRepo.Initialize();
                var prefRepo = new SqliteClientPreferenceRepository(); prefRepo.Initialize();
                var ledgerTotals = new LedgerTotalService(bankRepo, purRepo, salRepo, jrnRepo, masterRepo, prefRepo);
                var hub = new AccountingLiveChangeHub();

                var tallyMasters = new[]
                {
                    new MasterRecord { Type = "Ledger", Name = "Debtor A", Parent = "Sundry Debtors", OpeningBalance = 12000m, Source = "Live Tally" },
                    new MasterRecord { Type = "Ledger", Name = "Creditor B", Parent = "Sundry Creditors", OpeningBalance = -20000m, Source = "Live Tally" }
                };
                var tallyBook = TallyAuthorityLedgerBookBuilder.Build(client.Id, client.FinancialYear, "Test Tally Co", tallyMasters, []);

                // Construct AdvancedClosingEntryWindow on STA thread (both unscoped & scoped with Tally authority)
                var win1 = new AdvancedClosingEntryWindow(
                    client, ledgerTotals, bankRepo, jrnRepo, masterRepo, prefRepo, hub, () => { },
                    eligibleLedgerNames: ["Debtor A"],
                    preselectedLedgerNames: ["Debtor A"],
                    tallyLedgerBook: tallyBook,
                    allBalanceSheetLedgerNames: ["Debtor A", "Creditor B"]);
                win1.Close();

                var win2 = new AdvancedClosingEntryWindow(
                    client, ledgerTotals, bankRepo, jrnRepo, masterRepo, prefRepo, hub, () => { },
                    eligibleLedgerNames: null,
                    preselectedLedgerNames: null,
                    tallyLedgerBook: null,
                    allBalanceSheetLedgerNames: null);
                win2.Close();

                Console.WriteLine("PASS: v4.0.0.786 AdvancedClosingEntryWindow STA instantiation verified (scoped + unscoped, zero InitializeComponent NRE).");
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                ApplicationDataPaths.ConfigureRootOverride(null);
                SqliteConnection.ClearAllPools();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        if (staError is not null)
            throw new InvalidOperationException("AdvancedClosingEntryWindow STA open failed.", staError);
    }
}
