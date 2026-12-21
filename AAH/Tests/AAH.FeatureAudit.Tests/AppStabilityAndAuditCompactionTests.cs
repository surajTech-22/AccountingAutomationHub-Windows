using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Audit;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Finance;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Settings;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class AppStabilityAndAuditCompactionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        RunAuditTriggerAndCompactionTest();
        RunVerifiedBackupFileLockTest();
        RunBranchChildGstProfileSkipTest();
        RunAuditRepositoryPolicyTest();
        RunPerformanceTraceRotationTest();
        RunInvoiceVisionChildUnlinkedContractTest();
        RunCorruptBackupRecoveryTest();
        RunTallyAuthorityGzipCompressionTest();
        RunEmptyRecordJsonStockSnapshotTest();
        RunCrossThreadDispatcherContractTest();
        RunLogRetentionPruningTest();
        RunUiRevampAndSecurityContractTest();
        RunUiGridLayoutAndDraggableModulesTest();
        Console.WriteLine("PASS AppStabilityAndAuditCompaction: trigger no-op guard, startup audit compaction, non-pooled verified backup + corrupt recovery, branch GST skip, Audit SQLite policy, trace & log retention, Tally XML/JSON gzip compaction, legacy empty RecordJson handling, cross-thread dispatcher marshalling, UI revamp/security/performance contracts & InvoiceVisionChild unlink.");
    }

    private static void RunAuditTriggerAndCompactionTest()
    {
        var tempRoot = CreateTempRoot("audit_compact");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var savedClient = clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNAUDIT01",
                ClientName = "Synthetic Audit Co",
                FinancialYear = "2025-26",
                Gstin = "29SYNTH1234A1Z5"
            });

            var bankingRepo = new SqliteBankingRepository();
            bankingRepo.Initialize();
            var financeRepo = new SqliteFinanceControlRepository();
            financeRepo.Initialize();

            var bank = bankingRepo.UpsertAccount(new BankAccountRecord
            {
                ClientId = savedClient.Id,
                FinancialYear = "2025-26",
                BankName = "SYNTHETIC BANK",
                AccountNumber = "900000888001",
                AccountType = "CA"
            });
            var stmtId = bankingRepo.SaveStatement(new BankStatementRecord
            {
                ClientId = savedClient.Id,
                FinancialYear = "2025-26",
                BankAccountId = bank.Id,
                SourceFile = "synthetic.pdf",
                SourceSheet = "Sheet1",
                FileHash = "hash-audit-compact-1",
                PeriodFrom = new DateTime(2025, 4, 1),
                PeriodTo = new DateTime(2025, 4, 30)
            });

            bankingRepo.InsertTransactions(
            [
                new BankTransactionRecord
                {
                    ClientId = savedClient.Id,
                    FinancialYear = "2025-26",
                    StatementId = stmtId,
                    BankAccountId = bank.Id,
                    TransactionDate = new DateTime(2025, 4, 10),
                    Narration = "SYNTHETIC PAYMENT",
                    NormalizedNarration = "SYNTHETIC PAYMENT",
                    Debit = 1000m,
                    Mode = "Payment",
                    LedgerName = "Bank Charges",
                    MappingStatus = "Mapped",
                    Fingerprint = "fp-audit-compact-1",
                    RecordStatus = "Active"
                }
            ]);

            var row = bankingRepo.GetTransactions(savedClient.Id, "2025-26").Single();

            // 1. Trigger WHEN guard must suppress identical no-op updates
            var eventsBeforeNoop = CountAuditEvents(ApplicationDataPaths.DatabasePath);
            using (var conn = new SqliteConnection($"Data Source={ApplicationDataPaths.DatabasePath};Pooling=False;"))
            {
                conn.Open();
                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE BankTransactions SET Narration='SYNTHETIC PAYMENT' WHERE Id=$Id;";
                upd.Parameters.AddWithValue("$Id", row.Id);
                upd.ExecuteNonQuery();
            }
            var eventsAfterNoop = CountAuditEvents(ApplicationDataPaths.DatabasePath);
            Check(eventsAfterNoop == eventsBeforeNoop,
                $"Expected 0 audit rows on no-op BankTransactions UPDATE, got +{eventsAfterNoop - eventsBeforeNoop}.");

            // Real change to LedgerName must still record 1 Update row
            row.LedgerName = "Office Expenses";
            bankingRepo.SaveTransaction(row);
            var eventsAfterReal = CountAuditEvents(ApplicationDataPaths.DatabasePath);
            Check(eventsAfterReal == eventsAfterNoop + 1,
                $"Expected +1 audit row on real LedgerName change, got +{eventsAfterReal - eventsAfterNoop}.");

            // 2. Seed historical legacy no-op bloat & clear compaction marker to verify startup compaction
            using (var conn = new SqliteConnection($"Data Source={ApplicationDataPaths.DatabasePath};Pooling=False;"))
            {
                conn.Open();
                using var tx = conn.BeginTransaction();
                for (var i = 0; i < 25; i++)
                {
                    using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText =
                        "INSERT INTO FinanceAuditEvents(ClientId,FinancialYear,Module,EntityType,EntityKey,Operation,OldValue,NewValue,ChangedUtc) " +
                        "VALUES($C,'2025-26','Banking','BankTransactions','K','Update','Bank Charges|Mapped','Bank Charges|Mapped','2026-08-01T00:00:00Z');";
                    ins.Parameters.AddWithValue("$C", savedClient.Id);
                    ins.ExecuteNonQuery();
                }
                using var reset = conn.CreateCommand();
                reset.Transaction = tx;
                reset.CommandText = "DELETE FROM FinanceMaintenanceState WHERE RepairKey IN ('FIX-FINANCE-AUDIT-NOOP-COMPACT-V1','FIX-FINANCE-AUDIT-VACUUM-V1');";
                reset.ExecuteNonQuery();
                tx.Commit();
            }

            var compaction = SqliteFinanceControlRepository.RunStartupAuditCompactionIfNeeded(ApplicationDataPaths.DatabasePath);
            Check(compaction.DeletedOrCompactedRows == 25,
                $"Expected 25 legacy no-op audit rows compacted, got {compaction.DeletedOrCompactedRows}. Status={compaction.Status}");

            // Genuine Insert + real Update rows must still exist, zero no-op rows left
            var remainingNoop = QueryScalarLong(ApplicationDataPaths.DatabasePath,
                "SELECT COUNT(*) FROM FinanceAuditEvents WHERE Operation='Update' AND OldValue=NewValue;");
            var remainingReal = QueryScalarLong(ApplicationDataPaths.DatabasePath,
                "SELECT COUNT(*) FROM FinanceAuditEvents WHERE NOT (Operation='Update' AND OldValue=NewValue);");
            Check(remainingNoop == 0, $"Expected 0 no-op audit rows after compaction, found {remainingNoop}.");
            Check(remainingReal == eventsAfterReal, $"Expected {eventsAfterReal} genuine audit rows preserved, found {remainingReal}.");

            var secondRun = SqliteFinanceControlRepository.RunStartupAuditCompactionIfNeeded(ApplicationDataPaths.DatabasePath);
            Check(secondRun.DeletedOrCompactedRows == 0, "Startup audit compaction must be idempotent.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunVerifiedBackupFileLockTest()
    {
        var tempRoot = CreateTempRoot("verified_backup");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNBKP01",
                ClientName = "Synthetic Backup Client",
                FinancialYear = "2025-26"
            });
            var auditRepo = new SqliteAuditRepository();
            auditRepo.Initialize();
            var govRepo = new SqliteGovernanceRepository();
            govRepo.Initialize();

            var service = new VerifiedBackupService(govRepo);
            var record = service.CreateVerifiedBackup("Manual");
            Check(record.IsVerified && record.IntegrityResult.Equals("ok", StringComparison.OrdinalIgnoreCase),
                $"Expected verified backup ok, got IsVerified={record.IsVerified}, Integrity={record.IntegrityResult}.");
            Check(File.Exists(record.BackupPath), $"Verified backup file missing: {record.BackupPath}");

            using (var zip = ZipFile.OpenRead(record.BackupPath))
            {
                Check(zip.GetEntry("Data/accounting-hub.db") is not null, "Backup zip missing Data/accounting-hub.db.");
                Check(zip.GetEntry("Data/audit-hub.db") is not null, "Backup zip missing Data/audit-hub.db.");
            }
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunBranchChildGstProfileSkipTest()
    {
        var tempRoot = CreateTempRoot("branch_gst_skip");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var parent = clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNPAR01",
                ClientName = "Synthetic Parent Co",
                FinancialYear = "2025-26",
                Gstin = "29SYNTH5678B1Z2",
                Pan = "SYNTH5678B"
            });

            var branchRepo = new SqliteInternalBranchAccountRepository(ApplicationDataPaths.DatabasePath);
            var child = branchRepo.GetOrCreate(parent.Id, "branch-ka", "Karnataka Branch", parent.Gstin);

            // Must NOT throw "Branch accounting Client profiles are maintained by the parent Branch workspace."
            var returned = clientRepo.ApplyImportedGstProfile(child.Id, new GstinProfileLookupResult
            {
                Gstin = child.Gstin,
                LegalName = "Updated Legal Name",
                TradeName = "Updated Trade Name"
            });
            Check(returned.Id == child.Id && returned.ClientName == child.ClientName,
                "Private branch child GST profile update should be skipped without throwing or mutating child.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunAuditRepositoryPolicyTest()
    {
        var tempRoot = CreateTempRoot("audit_policy");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var auditRepo = new SqliteAuditRepository();
            auditRepo.Initialize();

            // Verify Audit DB has WAL + foreign_keys=ON via SqliteConnectionPolicy
            using var conn = SqliteConnectionPolicy.Open($"Data Source={ApplicationDataPaths.AuditDatabasePath};Cache=Private;");
            using var timeoutCmd = conn.CreateCommand();
            timeoutCmd.CommandText = "PRAGMA busy_timeout;";
            var busyTimeout = Convert.ToInt32(timeoutCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            using var fkCmd = conn.CreateCommand();
            fkCmd.CommandText = "PRAGMA foreign_keys;";
            var fk = Convert.ToInt32(fkCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            Check(busyTimeout == SqliteConnectionPolicy.BusyTimeoutMilliseconds, $"Expected busy_timeout={SqliteConnectionPolicy.BusyTimeoutMilliseconds}, got {busyTimeout}.");
            Check(fk == 1, $"Expected foreign_keys=1, got {fk}.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunPerformanceTraceRotationTest()
    {
        var tempRoot = CreateTempRoot("perf_rotate");
        try
        {
            var folder = Path.Combine(tempRoot, "Logs");
            Directory.CreateDirectory(folder);
            var logPath = Path.Combine(folder, "performance-trace.csv");
            File.WriteAllBytes(logPath, new byte[5 * 1024 * 1024 + 64]);

            ApplicationPerformanceTrace.RotateIfNeeded(folder, logPath);
            Check(!File.Exists(logPath), "Expected oversized performance-trace.csv to be rotated.");
            Check(Directory.GetFiles(folder, "performance-trace-*.csv").Length == 1,
                "Expected 1 rotated archive after RotateIfNeeded.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static string FindRepoRoot()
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

    private static void RunInvoiceVisionChildUnlinkedContractTest()
    {
        var root = FindRepoRoot();
        var bridge = File.ReadAllText(Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop", "Services", "InvoiceOcrChildBridge.cs"));
        var launcher = File.ReadAllText(Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop", "Services", "InvoiceVisionChildLauncher.cs"));
        var server = File.ReadAllText(Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop", "Services", "SecureLanServerService.cs"));
        var mobileView = File.ReadAllText(Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop", "Views", "MobileLinkView.xaml"));
        var dumpView = File.ReadAllText(Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop", "Views", "UniversalDumpWindow.xaml"));

        Check(bridge.Contains("public const bool IsLinked = true;", StringComparison.Ordinal) &&
              bridge.Contains("AAH-INVOICEVISION-REQUEST-V1", StringComparison.Ordinal),
            "InvoiceOcrChildBridge must be linked (IsLinked = true) to InvoiceVision Child v2.");
        Check(launcher.Contains("public const bool IsLinked = true;", StringComparison.Ordinal) &&
              launcher.Contains("Process.Start", StringComparison.Ordinal),
            "InvoiceVisionChildLauncher must be linked (IsLinked = true).");
        Check(server.Contains("InvoiceOcrChildBridge.ExtractForPhoneLinkAsync", StringComparison.Ordinal),
            "SecureLanServerService must invoke InvoiceOcrChildBridge.ExtractForPhoneLinkAsync for Phone Link photos.");
        Check(!mobileView.Contains("OpenInInvoiceOcrCommand\" Padding=\"9,5\"") || mobileView.Contains("Visibility=\"Visible\"", StringComparison.Ordinal),
            "MobileLinkView must display InvoiceVision Child buttons and status banner.");
        Check(mobileView.Contains("LinkSelectedScansCommand", StringComparison.Ordinal) &&
              mobileView.Contains("AutoLinkMultiPageCommand", StringComparison.Ordinal) &&
              mobileView.Contains("UnlinkSelectedScanCommand", StringComparison.Ordinal) &&
              mobileView.Contains("RemoveDuplicateCommand", StringComparison.Ordinal) &&
              mobileView.Contains("AllowDuplicateOverride", StringComparison.Ordinal),
            "MobileLinkView must expose Multi-Page Link/Unlink and Duplicate handling controls.");
        Check(server.Contains("RecomputeQueueLinkAndDuplicateFlags", StringComparison.Ordinal) &&
              server.Contains("LinkMobileInvoiceScans", StringComparison.Ordinal) &&
              server.Contains("UnlinkMobileInvoiceScan", StringComparison.Ordinal) &&
              server.Contains("ocrSourceSha256List", StringComparison.Ordinal),
            "SecureLanServerService must enforce multi-page linking, SHA-256 verification, and duplicate detection.");
        Check(dumpView.Contains("Review in InvoiceVision", StringComparison.Ordinal) &&
              dumpView.Contains("Visibility=\"Visible\"", StringComparison.Ordinal),
            "UniversalDumpWindow must show the Review in InvoiceVision button.");
    }

    private static void RunCorruptBackupRecoveryTest()
    {
        var tempRoot = CreateTempRoot("corrupt_backup");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNCORR01",
                ClientName = "Synthetic Corrupt Backup Co",
                FinancialYear = "2025-26"
            });
            var auditRepo = new SqliteAuditRepository();
            auditRepo.Initialize();
            var govRepo = new SqliteGovernanceRepository();
            govRepo.Initialize();

            Directory.CreateDirectory(ApplicationDataPaths.VerifiedBackupFolder);
            var poisonName = $"AAH-Daily-{DateTime.Now:yyyyMMdd}-010203.aahbackup";
            var poisonPath = Path.Combine(ApplicationDataPaths.VerifiedBackupFolder, poisonName);
            File.WriteAllBytes(poisonPath, new byte[22]);

            var service = new VerifiedBackupService(govRepo);
            var record = service.RunScheduledBackupAsync().GetAwaiter().GetResult();
            Check(record is not null && record.IsVerified,
                $"Expected corrupt 22-byte backup to be pruned and replaced with a valid Daily backup, got IsVerified={record?.IsVerified}, Integrity={record?.IntegrityResult}.");
            Check(!File.Exists(poisonPath), "Expected 22-byte corrupt backup file to be deleted.");
            Check(File.Exists(record!.BackupPath) && new FileInfo(record.BackupPath).Length >= VerifiedBackupService.MinimumValidBackupBytes,
                $"Expected valid backup >= {VerifiedBackupService.MinimumValidBackupBytes} bytes at {record.BackupPath}.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunTallyAuthorityGzipCompressionTest()
    {
        var tempRoot = CreateTempRoot("tally_gzip");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var savedClient = clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNTLY01",
                ClientName = "Synthetic Tally Co",
                FinancialYear = "2025-26"
            });

            var tallyRepo = new SqliteTallyRepository();
            tallyRepo.Initialize();

            var largeXml = "<VOUCHER REMOTEID=\"syn-1\" VCHTYPE=\"Payment\">" +
                           string.Concat(Enumerable.Repeat("<ALLLEDGERENTRIES.LIST><LEDGERNAME>Synthetic Bank Ledger</LEDGERNAME><AMOUNT>-1250.00</AMOUNT></ALLLEDGERENTRIES.LIST>", 16)) +
                           "</VOUCHER>";
            var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(largeXml)));

            tallyRepo.UpsertVoucherXmlAuthority("COMP_KEY_1", "2025-26",
            [
                new TallyVoucherXmlSnapshot("101", "guid-101", "Payment", new DateTime(2025, 4, 15), largeXml) { AlterId = "10" }
            ]);

            using (var conn = new SqliteConnection($"Data Source={ApplicationDataPaths.DatabasePath};Pooling=False;"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT OriginalXml, ContentHash FROM TallyVoucherXmlAuthority WHERE MasterId='101';";
                using var r = cmd.ExecuteReader();
                Check(r.Read(), "Expected saved voucher XML row.");
                Check(r.GetString(0).StartsWith("AAH_GZIP_V1:", StringComparison.Ordinal),
                    "Expected TallyVoucherXmlAuthority.OriginalXml to be gzip-prefixed.");
                Check(r.GetString(1).Equals(expectedHash, StringComparison.OrdinalIgnoreCase),
                    "Expected ContentHash to remain SHA256 of plain XML.");
            }

            var loadedXml = tallyRepo.GetVoucherXmlAuthorityByMasterIds("COMP_KEY_1", "2025-26", ["101"]).Single();
            Check(loadedXml.OriginalXml == largeXml, "Expected decompressed voucher XML to match plain XML exactly.");

            var snapshot = new TallyReportSnapshot
            {
                DisplayName = "Statistics",
                ReportId = "Statistics",
                FromDate = new DateTime(2025, 4, 1),
                ToDate = new DateTime(2026, 3, 31),
                IsAvailable = true,
                Status = "Ready",
                RawResponse = string.Concat(Enumerable.Repeat("<LEDGER>Synthetic Ledger Line</LEDGER>", 30))
            };
            tallyRepo.UpsertReportAuthority("COMP_KEY_1", "2025-26", 55, snapshot);
            var loadedReport = tallyRepo.GetReportAuthority("COMP_KEY_1", "2025-26", "Statistics", new DateTime(2025, 4, 1), new DateTime(2026, 3, 31), 50);
            Check(loadedReport is not null && loadedReport.RawResponse == snapshot.RawResponse, "Expected decompressed TallyReportSnapshot to round-trip.");

            // Seed legacy uncompressed rows and run startup compaction
            using (var conn = new SqliteConnection($"Data Source={ApplicationDataPaths.DatabasePath};Pooling=False;"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO TallyVoucherIndex(CompanyKey,FinancialYear,MasterId,AlterId,Guid,VoucherDate,VoucherType,VoucherNumber,Reference,PartyLedger,DebitLedgers,CreditLedgers,Amount,Narration,ContentHash,LastSeenUtc)
                    VALUES('COMP_KEY_1','2025-26','101','10','guid-101','2025-04-15','Payment','1','','Bank','','',100,'','','2026-01-01T00:00:00Z'),
                          ('COMP_KEY_1','2025-26','102','11','guid-102','2025-04-16','Payment','2','','Bank','','',100,'','','2026-01-01T00:00:00Z');
                    INSERT INTO TallyVoucherXmlAuthority(CompanyKey,FinancialYear,MasterId,AlterId,Guid,VoucherDate,VoucherType,OriginalXml,ContentHash,LastSeenUtc)
                    VALUES('COMP_KEY_1','2025-26','102','11','guid-102','2025-04-16','Payment',$Xml,$Hash,'2026-01-01T00:00:00Z');
                    INSERT INTO TallyReportAuthority(CompanyKey,FinancialYear,ReportName,FromDate,ToDate,AuthorityAlterId,SnapshotJson,RefreshedUtc)
                    VALUES('COMP_KEY_1','2025-26','Day Book','2025-04-01','2026-03-31',55,$Json,'2026-01-01T00:00:00Z');
                    """;
                cmd.Parameters.AddWithValue("$Xml", largeXml);
                cmd.Parameters.AddWithValue("$Hash", expectedHash);
                cmd.Parameters.AddWithValue("$Json", JsonSerializer.Serialize(snapshot));
                cmd.ExecuteNonQuery();
            }

            Check(tallyRepo.HasCompleteVoucherXmlAuthority("COMP_KEY_1", "2025-26", 2),
                "Expected HasCompleteVoucherXmlAuthority true for mixed compressed + plain rows.");

            var firstRun = SqliteTallyRepository.RunStartupAuthorityCompressionIfNeeded(ApplicationDataPaths.DatabasePath);
            Check(firstRun.CompressedVoucherRows == 1 && firstRun.CompressedReportRows == 1,
                $"Expected 1 voucher & 1 report legacy row compressed, got v={firstRun.CompressedVoucherRows}, r={firstRun.CompressedReportRows}. Status={firstRun.Status}");
            Check(tallyRepo.GetVoucherXmlAuthorityByMasterIds("COMP_KEY_1", "2025-26", ["102"]).Single().OriginalXml == largeXml,
                "Expected startup-compressed voucher XML to round-trip identically.");
            var secondRun = SqliteTallyRepository.RunStartupAuthorityCompressionIfNeeded(ApplicationDataPaths.DatabasePath);
            Check(secondRun.CompressedVoucherRows == 0 && secondRun.CompressedReportRows == 0,
                "Startup Tally authority compression must be idempotent.");
            _ = savedClient;
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunEmptyRecordJsonStockSnapshotTest()
    {
        var tempRoot = CreateTempRoot("empty_record_json");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var clientRepo = new SqliteClientRepository();
            clientRepo.Initialize();
            var client = clientRepo.Save(new ClientProfile
            {
                ClientCode = "SYNJSON01",
                ClientName = "Synthetic Stock JSON Co",
                FinancialYear = "2025-26"
            });

            var purchaseRepo = new SqlitePurchaseRecordRepository();
            purchaseRepo.Initialize();
            var salesRepo = new SqliteSalesRecordRepository();
            salesRepo.Initialize();

            using (var conn = new SqliteConnection($"Data Source={ApplicationDataPaths.DatabasePath};Pooling=False;"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    """
                    INSERT INTO PurchaseImportBatches(Id,ClientId,ClientGstin,FinancialYear,ImportMode,Status,CreatedUtc)
                    VALUES(1,$C,'','2025-26','Auto Import','Imported','2026-01-01T00:00:00Z');
                    INSERT INTO PurchaseRecords(BatchId,ClientId,ClientGstin,CompanyName,FinancialYear,ImportMode,Destination,ReconciliationStatus,GstApplicability,SupplierGstin,SupplierName,DocumentType,DocumentNumber,DocumentDate,GstDate,SourceDocumentValue,DocumentValue,Rate,TaxableValue,Igst,Cgst,Sgst,Cess,RoundOff,PurchaseLedger,IgstLedger,CgstLedger,SgstLedger,SourceSection,IsAmendment,OriginalDocumentNumber,OriginalDocumentDate,PlaceOfSupply,ReverseCharge,InvoiceType,ItcAvailability,ImsStatus,TwoBReason,TwoAReturnPeriod,TwoBReturnPeriod,TwoBAcceptance,Source2AFile,Source2APath,Source2BFile,Source2BPath,TwoBInvoiceValue,TwoBTaxableValue,TwoBIgst,TwoBCgst,TwoBSgst,DifferenceInvoiceValue,DifferenceTaxableValue,DifferenceIgst,DifferenceCgst,DifferenceSgst,DifferenceDetails,ItemSequence,CreatedUtc,UpdatedUtc,IsUserEdited,RecordJson)
                    VALUES
                    (1,$C,'','','2025-26','Auto Import','Purchase','','Included in Purchase','','Sup','','INV-LEGACY','2025-04-01','',100,100,18,100,18,0,0,0,0,'Purchase @ 18%','','','','B2B',0,'','','','No','','','','','','','','','','','',0,0,0,0,0,0,0,0,0,0,'',0,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z',0,''),
                    (1,$C,'','','2025-26','Auto Import','Purchase','','Included in Purchase','','Sup','','INV-VALID','2025-04-02','',100,100,18,100,18,0,0,0,0,'Purchase @ 18%','','','','B2B',0,'','','','No','','','','','','','','','','','',0,0,0,0,0,0,0,0,0,0,'',0,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z',0,'{"DocumentNumber":"INV-VALID","CompanyName":"Synthetic"}'),
                    (1,$C,'','','2025-26','Auto Import','Purchase','','Included in Purchase','','Sup','','INV-BAD','2025-04-03','',100,100,18,100,18,0,0,0,0,'Purchase @ 18%','','','','B2B',0,'','','','No','','','','','','','','','','','',0,0,0,0,0,0,0,0,0,0,'',0,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z',0,'{');
                    INSERT INTO SalesImportBatches(Id,ClientId,ClientGstin,FinancialYear,ImportMode,Status,CreatedUtc)
                    VALUES(1,$C,'','2025-26','Auto Import','Imported','2026-01-01T00:00:00Z');
                    INSERT INTO SalesRecords(BatchId,ClientId,ClientGstin,CompanyName,FinancialYear,ImportMode,Destination,CustomerGstin,CustomerName,CustomerNameSource,DocumentType,DocumentNumber,DocumentDate,GstDate,SourceDocumentValue,DocumentValue,Rate,TaxableValue,Igst,Cgst,Sgst,Cess,RoundOff,SalesLedger,IgstLedger,CgstLedger,SgstLedger,SourceSection,IsAmendment,OriginalDocumentNumber,OriginalDocumentDate,PlaceOfSupply,ReturnPeriod,SourceFile,SourcePath,SourceOrigin,SourceBranch,SourceScope,SourceHash,ResponseTimestamp,SalesMasterFile,ItemSequence,CreatedUtc,UpdatedUtc,IsUserEdited,RecordJson)
                    VALUES
                    (1,$C,'','','2025-26','Auto Import','Sales','','Cust','','INV','S-LEGACY','2025-04-01','',100,100,18,100,18,0,0,0,0,'Sales @ 18%','','','','B2B',0,'','','','','','','','','','','','',0,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z',0,''),
                    (1,$C,'','','2025-26','Auto Import','Sales','','Cust','','INV','S-BAD','2025-04-02','',100,100,18,100,18,0,0,0,0,'Sales @ 18%','','','','B2B',0,'','','','','','','','','','','','',0,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z',0,'{');
                    """;
                cmd.Parameters.AddWithValue("$C", client.Id);
                cmd.ExecuteNonQuery();
            }

            var purchaseSnapshots = purchaseRepo.GetStockProjectionSnapshots(client.Id, "2025-26");
            Check(purchaseSnapshots.Count == 2 && purchaseSnapshots.Count(s => s.Record is null) == 1 && purchaseSnapshots.Count(s => s.Record is not null) == 1,
                $"Expected blank Purchase RecordJson skipped and 1 valid + 1 malformed retained, got total={purchaseSnapshots.Count}.");

            var salesSnapshots = salesRepo.GetStockProjectionSnapshots(client.Id, "2025-26");
            Check(salesSnapshots.Count == 1 && salesSnapshots[0].Record is null,
                $"Expected blank Sales RecordJson skipped and 1 malformed retained, got total={salesSnapshots.Count}.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunCrossThreadDispatcherContractTest()
    {
        var root = FindRepoRoot();
        var viewModelsDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop", "ViewModels");
        foreach (var file in new[] { "DashboardViewModel.cs", "TallyClientViewModel.cs", "FinancialStatementsViewModel.cs", "BankingViewModel.cs" })
        {
            var src = File.ReadAllText(Path.Combine(viewModelsDir, file));
            Check(src.Contains("uiDispatcher.CheckAccess()", StringComparison.Ordinal) &&
                  src.Contains("uiDispatcher.BeginInvoke(", StringComparison.Ordinal),
                $"Expected dispatcher marshalling guard in {file}.");
        }

        var salesVm = File.ReadAllText(Path.Combine(viewModelsDir, "SalesImportViewModel.cs"));
        Check(!salesVm.Contains("SaveB2CCustomerNameFromPanelAsync(sourceKey, customerName).GetAwaiter().GetResult()", StringComparison.Ordinal),
            "Removed sync-over-async SaveB2CCustomerNameFromPanel wrapper must not be reintroduced.");
    }

    private static void RunLogRetentionPruningTest()
    {
        var tempRoot = CreateTempRoot("log_retention");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();
            var logsDir = Path.Combine(tempRoot, "Logs");
            Directory.CreateDirectory(logsDir);

            var fatalPath = Path.Combine(logsDir, "fatal-error.log");
            File.WriteAllBytes(fatalPath, new byte[2 * 1024 * 1024 + 512]);
            var activeAutoImport = Path.Combine(logsDir, "AutoImport.log");
            File.WriteAllText(activeAutoImport, "active-line");
            var oldRotated = Path.Combine(logsDir, "AutoImport-20250101-000000.log");
            File.WriteAllBytes(oldRotated, new byte[1024 * 1024]);
            File.SetLastWriteTimeUtc(oldRotated, DateTime.UtcNow.AddDays(-20));
            var largeRotated = Path.Combine(logsDir, "performance-trace-20261124-000000.csv");
            File.WriteAllBytes(largeRotated, new byte[41 * 1024 * 1024]);

            ApplicationStorageMaintenanceService.RunSafeMaintenance();

            Check(!File.Exists(fatalPath), "Expected > 2 MB fatal-error.log to be rotated.");
            Check(!File.Exists(oldRotated), "Expected > 14-day rotated log to be pruned.");
            Check(!File.Exists(largeRotated), "Expected > 40 MB rotated log archive to be pruned.");
            Check(File.Exists(activeAutoImport), "Expected active AutoImport.log to be preserved.");
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static void RunUiRevampAndSecurityContractTest()
    {
        var root = FindRepoRoot();
        var desktopDir = Path.Combine(root, "AAH", "src", "AccountingAutomationHub.Desktop");
        var appXaml = File.ReadAllText(Path.Combine(desktopDir, "App.xaml"));
        var mainWindowXaml = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml"));
        var colorsXaml = File.ReadAllText(Path.Combine(desktopDir, "Themes", "Colors.xaml"));
        var controlsXaml = File.ReadAllText(Path.Combine(desktopDir, "Themes", "Controls.xaml"));
        var dashboardXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "DashboardView.xaml"));
        var appearanceCs = File.ReadAllText(Path.Combine(desktopDir, "Services", "AppearanceService.cs"));
        var portalXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "PortalLoginsView.xaml"));
        var fsXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "FinancialStatementsView.xaml"));
        var branchXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "ConsolidatedBranchDashboardView.xaml"));
        var clientViewXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "ClientManagementView.xaml"));
        var auditWindowXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "AuditAdvancedVoucherWorkbenchWindow.xaml"));
        var auditPresXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "AuditModulePresentationView.xaml"));
        var mobileVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MobileLinkViewModel.cs"));
        var guardCs = File.ReadAllText(Path.Combine(desktopDir, "Services", "NetworkReadOnlyUiGuard.cs"));
        var netApiCs = File.ReadAllText(Path.Combine(desktopDir, "Services", "FullUiNetworkClientApi.cs"));
        var salesGridCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesRecordsGrid.xaml.cs"));
        var motionBehaviorsCs = File.ReadAllText(Path.Combine(desktopDir, "Behaviors", "MotionBehaviors.cs"));
        var navIconConverterCs = File.ReadAllText(Path.Combine(desktopDir, "Converters", "NavigationIconKindConverter.cs"));
        var cachedHostCs = File.ReadAllText(Path.Combine(desktopDir, "Controls", "CachedPageHost.cs"));
        var teamVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "TeamViewModel.cs"));
        var workVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "WorkViewModel.cs"));
        var adminVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "AdministrationViewModel.cs"));
        var mainVmCs = File.ReadAllText(Path.Combine(desktopDir, "ViewModels", "MainWindowViewModel.cs"));

        Check(colorsXaml.Contains("HoverSurfaceBrush", StringComparison.Ordinal) &&
              colorsXaml.Contains("SuccessSoftBrush", StringComparison.Ordinal) &&
              colorsXaml.Contains("WarningSoftBrush", StringComparison.Ordinal) &&
              colorsXaml.Contains("NeutralTileBrush", StringComparison.Ordinal) &&
              colorsXaml.Contains("InfoSoftBrush", StringComparison.Ordinal) &&
              colorsXaml.Contains("RowHoverBrush", StringComparison.Ordinal),
            "Colors.xaml must expose expanded light/dark/high-contrast semantic brushes.");
        Check(appearanceCs.Contains("ApplyToResources", StringComparison.Ordinal) &&
              appearanceCs.Contains("brush.Freeze();", StringComparison.Ordinal) &&
              appearanceCs.Contains("High Contrast", StringComparison.Ordinal) &&
              appearanceCs.Contains("Spacious", StringComparison.Ordinal) &&
              appearanceCs.Contains("RowHoverBrush", StringComparison.Ordinal),
            "AppearanceService must freeze theme brushes and support Light/Dark/High Contrast/Spacious modes.");
        var cardStyleStart = controlsXaml.IndexOf("<Style x:Key=\"CardBorderStyle\"", StringComparison.Ordinal);
        var cardStyleEnd = controlsXaml.IndexOf("</Style>", cardStyleStart, StringComparison.Ordinal);
        var cardStyleSlice = controlsXaml[cardStyleStart..cardStyleEnd];
        var innerCardStart = dashboardXaml.IndexOf("<Style x:Key=\"InnerCardStyle\"", StringComparison.Ordinal);
        var innerCardEnd = dashboardXaml.IndexOf("</Style>", innerCardStart, StringComparison.Ordinal);
        var innerCardSlice = dashboardXaml[innerCardStart..innerCardEnd];

        Check(!controlsXaml.Contains("<Setter Property=\"ToolTipService.ToolTip\"", StringComparison.Ordinal) &&
              !controlsXaml.Contains("ColorAnimation", StringComparison.Ordinal) &&
              !cardStyleSlice.Contains("DropShadowEffect", StringComparison.Ordinal) &&
              !innerCardSlice.Contains("HoverLift", StringComparison.Ordinal) &&
              controlsXaml.Contains("ControlTemplate.Resources", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"Button\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"ToggleButton\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"ComboBox\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("PART_EditableTextBox", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"CheckBox\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"RadioButton\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"TabItem\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"Expander\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"TreeViewItem\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"ToolTip\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"ScrollBar\"", StringComparison.Ordinal) &&
              controlsXaml.Contains("TargetType=\"PasswordBox\"", StringComparison.Ordinal),
            "Controls.xaml must keep ClearType crisp (no CardBorderStyle DropShadowEffect), propagate button foregrounds, avoid outer InnerCard HoverLift, and animate all controls.");
        Check(appXaml.Contains("MinRowHeight", StringComparison.Ordinal) &&
              appXaml.Contains("Value=\"NaN\"", StringComparison.Ordinal) &&
              !appXaml.Contains("Property=\"RowHeight\" Value=\"{DynamicResource GridRowHeight}\"", StringComparison.Ordinal) &&
              appXaml.Contains("Padding\" Value=\"7,2,6,2\"", StringComparison.Ordinal) &&
              appXaml.Contains("NavigationIconKindConverter", StringComparison.Ordinal),
            "App.xaml must use MinRowHeight and DataGridCell left padding so multi-line rows and selection rails never clip or overlap text.");
        Check(mainWindowXaml.Contains("x:Name=\"TallyTopPanel\"", StringComparison.Ordinal) &&
              !mainWindowXaml.Contains("MaxWidth=\"400\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("TallyConnectionBadgeText", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("TextTrimming=\"CharacterEllipsis\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("HorizontalContentAlignment=\"Stretch\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("UseLayoutRounding=\"True\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("TextOptions.TextFormattingMode=\"Display\"", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("MotionBehaviors.ScrambleOnChange", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("NavigationIconKindConverter", StringComparison.Ordinal) &&
              mainWindowXaml.Contains("RowDefinition Height=\"Auto\"", StringComparison.Ordinal),
            "MainWindow.xaml must keep TallyTopPanel responsive and unclipped, enable ClearType layout rounding, scramble page titles, and leave the sidebar footer unclipped.");
        Check(clientViewXaml.Contains("MotionBehaviors.HoverLift", StringComparison.Ordinal) &&
              clientViewXaml.Contains("MotionBehaviors.SlideInFromRight", StringComparison.Ordinal) &&
              clientViewXaml.Contains("MotionBehaviors.EntranceStaggerIndex", StringComparison.Ordinal) &&
              clientViewXaml.Contains("MotionBehaviors.RollNumber", StringComparison.Ordinal) &&
              clientViewXaml.Contains("BasedOn=\"{StaticResource {x:Type DataGridRow}}\"", StringComparison.Ordinal),
            "ClientManagementView.xaml must include card/panel animations and inherit multi-line DataGridRow styling.");
        Check(motionBehaviorsCs.Contains("HoverLiftProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("SlideInFromRightProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("EntranceStaggerIndexProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("SpinOnClickProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("ScrambleOnChangeProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("ScrambleOnHoverProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("RollNumberProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("ShakeOnClickProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("ShakeOnErrorProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("HoverWiggleProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("ClickRippleProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("HoverShimmerProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("RevealGlowProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("SpringPopProperty", StringComparison.Ordinal) &&
              motionBehaviorsCs.Contains("PulseBeaconProperty", StringComparison.Ordinal) &&
              navIconConverterCs.Contains("PackIconMaterialKind.ViewDashboardOutline", StringComparison.Ordinal) &&
              cachedHostCs.Contains("AnimateExit", StringComparison.Ordinal),
            "MotionBehaviors must expose all motion/effect behaviors alongside NavigationIconKindConverter and CachedPageHost transitions.");
        Check(portalXaml.Contains("<PasswordBox x:Name=\"GstPasswordBox\"", StringComparison.Ordinal) &&
              portalXaml.Contains("<PasswordBox x:Name=\"ItPasswordBox\"", StringComparison.Ordinal) &&
              portalXaml.Contains("GstPasswordRevealToggle", StringComparison.Ordinal) &&
              !portalXaml.Contains("Password beside successful login", StringComparison.Ordinal),
            "PortalLoginsView must mask portal passwords behind PasswordBox controls.");
        Check(!fsXaml.Contains("{DynamicResource BackgroundBrush}", StringComparison.Ordinal),
            "FinancialStatementsView must use AppBackgroundBrush instead of nonexistent BackgroundBrush.");
        Check(!branchXaml.Contains("Karnataka or Gujarat", StringComparison.Ordinal),
            "ConsolidatedBranchDashboardView must use branch-agnostic guidance text.");
        Check(!auditWindowXaml.Contains("Click=\"SaveAll_Click\" IsDefault=\"True\"", StringComparison.Ordinal),
            "Save All Modified button must not hijack Enter via IsDefault=\"True\".");
        Check(!auditPresXaml.Contains("MouseDoubleClick=", StringComparison.Ordinal) ||
              !auditPresXaml.Split('\n').Any(line => line.Contains("<DataGrid", StringComparison.Ordinal) && line.Contains("ScrollViewer.VerticalScrollBarVisibility=\"Disabled\"", StringComparison.Ordinal)),
            "AuditModulePresentationView DataGrids must remain virtualizable without disabled vertical scrolling.");
        Check(!mobileVmCs.Contains("Thread.Sleep(40)", StringComparison.Ordinal),
            "MobileLinkViewModel must not stall the UI thread with Thread.Sleep(40).");
        Check(guardCs.Contains("ExtractContentText", StringComparison.Ordinal) &&
              guardCs.Contains("case Panel panel:", StringComparison.Ordinal),
            "NetworkReadOnlyUiGuard must extract text recursively from styled panel/icon buttons.");
        Check(netApiCs.Contains("SocketsHttpHandler", StringComparison.Ordinal) &&
              netApiCs.Contains("SharedPinnedHttpClients", StringComparison.Ordinal),
            "FullUiNetworkClientApi must pool validated HTTPS handlers across ticks.");
        Check(salesGridCs.Contains("SalesProperties", StringComparison.Ordinal) &&
              salesGridCs.Contains("_builtColumns", StringComparison.Ordinal),
            "SalesRecordsGrid must cache reflection lookups and toggle column visibility cleanly.");
        Check(teamVmCs.Contains(": PageViewModel, IDisposable", StringComparison.Ordinal) &&
              workVmCs.Contains(": PageViewModel, IDisposable", StringComparison.Ordinal) &&
              adminVmCs.Contains(": PageViewModel, IDisposable", StringComparison.Ordinal) &&
              mainVmCs.Contains("_teamViewModel.Dispose()", StringComparison.Ordinal) &&
              mainVmCs.Contains("_workViewModel.Dispose()", StringComparison.Ordinal) &&
              mainVmCs.Contains("_administrationViewModel?.Dispose()", StringComparison.Ordinal),
            "Timer-bearing ViewModels must implement IDisposable and be disposed with MainWindowViewModel.");
        var pulseCtorIdx = motionBehaviorsCs.IndexOf("public PulseBeaconAdorner(", StringComparison.Ordinal);
        var pulseVisualsIdx = motionBehaviorsCs.IndexOf("_visuals = new VisualCollection(this);", pulseCtorIdx, StringComparison.Ordinal);
        var pulseHitTestIdx = motionBehaviorsCs.IndexOf("IsHitTestVisible = false;", pulseCtorIdx, StringComparison.Ordinal);
        Check(pulseCtorIdx > 0 && pulseVisualsIdx > pulseCtorIdx && pulseHitTestIdx > pulseVisualsIdx &&
              motionBehaviorsCs.Contains("VisualChildrenCount => _visuals?.Count ?? 0;", StringComparison.Ordinal),
            "PulseBeaconAdorner must initialize _visuals before setting IsHitTestVisible=false so WPF force-inherit invalidation cannot NullRef.");
        Check(!Directory.Exists(Path.Combine(desktopDir, "Assets", "Characters")),
            "No character illustration assets should be bundled in Desktop.");

        var purchaseGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "PurchaseRecordsGrid.xaml"));
        var salesGridXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "SalesRecordsGrid.xaml"));
        var mainWindowCs = File.ReadAllText(Path.Combine(desktopDir, "MainWindow.xaml.cs"));
        var cellSelectionBehaviorCs = File.ReadAllText(Path.Combine(desktopDir, "Behaviors", "DataGridCellSelectionBehavior.cs"));
        var anyFullRowView = Directory.GetFiles(Path.Combine(desktopDir, "Views"), "*.xaml", SearchOption.AllDirectories)
            .FirstOrDefault(p => File.ReadAllText(p).Contains("SelectionUnit=\"FullRow\"", StringComparison.OrdinalIgnoreCase));
        Check(anyFullRowView is null,
            $"Views must not hardcode SelectionUnit=\"FullRow\" ({anyFullRowView}).");
        Check(appXaml.Contains("Property=\"SelectionUnit\" Value=\"CellOrRowHeader\"", StringComparison.Ordinal) &&
              appXaml.Contains("Property=\"ClipboardCopyMode\" Value=\"ExcludeHeader\"", StringComparison.Ordinal) &&
              appXaml.Contains("behaviors:DataGridCellSelectionBehavior.IsEnabled\" Value=\"True\"", StringComparison.Ordinal) &&
              appXaml.Contains("TargetType=\"{x:Type DataGridRowHeader}\"", StringComparison.Ordinal) &&
              appXaml.Contains("CellFocusBorder", StringComparison.Ordinal),
            "App.xaml must enable global CellOrRowHeader selection, DataGridRowHeader grip, and cell focus borders.");
        Check(purchaseGridXaml.Contains("BasedOn=\"{StaticResource {x:Type DataGridCell}}\"", StringComparison.Ordinal) &&
              salesGridXaml.Contains("BasedOn=\"{StaticResource {x:Type DataGridCell}}\"", StringComparison.Ordinal),
            "PurchaseRecordsGrid and SalesRecordsGrid must inherit App.xaml DataGridCell selection styling.");
        Check(!mainWindowCs.Contains("grid.SelectionUnit == DataGridSelectionUnit.FullRow", StringComparison.Ordinal),
            "Calculator grid selection must inspect active SelectedItems vs SelectedCells regardless of SelectionUnit.");
        Check(cellSelectionBehaviorCs.Contains("BoundActiveItemProperty", StringComparison.Ordinal) &&
              cellSelectionBehaviorCs.Contains("CloneBindingForActiveItem", StringComparison.Ordinal) &&
              cellSelectionBehaviorCs.Contains("BuildSelectedCellsClipboardText", StringComparison.Ordinal) &&
              cellSelectionBehaviorCs.Contains("HandleRowSelectionUpDown", StringComparison.Ordinal),
            "DataGridCellSelectionBehavior must bridge SelectedItem -> BoundActiveItem, copy selected cells cleanly, and keep selection-dependent Up/Down navigation.");
    }

    private sealed class SampleGridItem
    {
        public long PersistentId { get; init; }
        public DateTime Date { get; init; }
        public string VoucherNumber { get; init; } = string.Empty;
        public string Narration { get; init; } = string.Empty;
        public decimal Amount { get; init; }
        public string RowType { get; init; } = "Ledger";
        public bool IsTotal { get; init; }
    }

    private sealed class FingerprintOnlyItem
    {
        public DateTime Date { get; init; }
        public string VoucherNumber { get; init; } = string.Empty;
        public string Narration { get; init; } = string.Empty;
        public decimal Amount { get; init; }
    }

    private static void RunUiGridLayoutAndDraggableModulesTest()
    {
        var tempRoot = CreateTempRoot("ui_layout_store");
        try
        {
            ApplicationDataPaths.ConfigureRootOverride(tempRoot);
            ApplicationDataPaths.EnsureFolders();

            var store = UiGridLayoutStore.Default;
            const string rowScope = "SalesRecordsGrid||CL001||2025-26";
            store.HideRows(rowScope, ["Row:10", "Row:20"]);
            var loaded = store.GetRowVisibility(rowScope);
            Check(loaded.HiddenRowKeys.Count == 2 &&
                  loaded.HiddenRowKeys.Contains("Row:10", StringComparer.OrdinalIgnoreCase) &&
                  loaded.HiddenRowKeys.Contains("Row:20", StringComparer.OrdinalIgnoreCase) &&
                  !loaded.ShowHiddenRows,
                "UiGridLayoutStore must persist hidden row keys per grid/client/FY.");

            store.SetShowHiddenRows(rowScope, true);
            Check(store.GetRowVisibility(rowScope).ShowHiddenRows,
                "UiGridLayoutStore must persist ShowHiddenRows toggle state.");

            store.UnhideRows(rowScope, ["Row:10"]);
            var afterSingleUnhide = store.GetRowVisibility(rowScope);
            Check(afterSingleUnhide.HiddenRowKeys.Count == 1 && afterSingleUnhide.HiddenRowKeys[0] == "Row:20",
                "UnhideRows must remove only the targeted row key.");

            store.UnhideAllRows(rowScope);
            var afterClear = store.GetRowVisibility(rowScope);
            Check(afterClear.HiddenRowKeys.Count == 0 && !afterClear.ShowHiddenRows,
                "UnhideAllRows must clear hidden row keys and ShowHiddenRows state.");

            store.SaveGridColumnLayout("PurchaseRecordsGrid", ["Date", "Supplier", "Document No."], ["Narration"]);
            var colLayout = store.GetGridColumnLayout("PurchaseRecordsGrid");
            Check(colLayout is not null &&
                  colLayout.ColumnOrder.SequenceEqual(["Date", "Supplier", "Document No."]) &&
                  colLayout.HiddenColumns.SequenceEqual(["Narration"]),
                "UiGridLayoutStore must persist column order and hidden column list.");
            store.ClearGridColumnLayout("PurchaseRecordsGrid");
            Check(store.GetGridColumnLayout("PurchaseRecordsGrid") is null,
                "ClearGridColumnLayout must remove persisted grid layout.");

            store.SaveCardDeckLayout("Banking::KpiCards", ["Matched", "Bank Accounts"], ["Attention"]);
            var deckLayout = store.GetCardDeckLayout("Banking::KpiCards");
            Check(deckLayout is not null &&
                  deckLayout.CardOrder.SequenceEqual(["Matched", "Bank Accounts"]) &&
                  deckLayout.HiddenCards.SequenceEqual(["Attention"]),
                "UiGridLayoutStore must persist KPI card deck order and hidden cards.");
            store.ClearCardDeckLayout("Banking::KpiCards");
            Check(store.GetCardDeckLayout("Banking::KpiCards") is null,
                "ClearCardDeckLayout must remove persisted KPI deck layout.");

            // Row key resolution and structural/summary row protection
            Check(UiGridRowKeyResolver.IsStructuralOrProtectedRow(new SampleGridItem { RowType = "Root" }), "Root row must be protected.");
            Check(UiGridRowKeyResolver.IsStructuralOrProtectedRow(new SampleGridItem { RowType = "Group" }), "Group row must be protected.");
            Check(UiGridRowKeyResolver.IsStructuralOrProtectedRow(new SampleGridItem { RowType = "Result" }), "Result row must be protected.");
            Check(UiGridRowKeyResolver.IsStructuralOrProtectedRow(new SampleGridItem { RowType = "ScheduleHeader" }), "ScheduleHeader row must be protected.");
            Check(UiGridRowKeyResolver.IsStructuralOrProtectedRow(new SampleGridItem { RowType = "Ledger", IsTotal = true }), "IsTotal=true row must be protected.");
            var regular = new SampleGridItem { PersistentId = 42L, RowType = "Ledger", Narration = "Total Cement Purchase", Amount = 500m };
            Check(!UiGridRowKeyResolver.IsStructuralOrProtectedRow(regular), "Normal ledger row must remain hideable.");
            Check(UiGridRowKeyResolver.ResolveStableRowKey(regular) == "SampleGridItem:42",
                $"Expected primary ID key SampleGridItem:42, got '{UiGridRowKeyResolver.ResolveStableRowKey(regular)}'.");

            var fpA1 = new FingerprintOnlyItem { Date = new DateTime(2025, 5, 1), VoucherNumber = "JV-5", Narration = "Freight", Amount = 500m };
            var fpA2 = new FingerprintOnlyItem { Date = new DateTime(2025, 5, 1), VoucherNumber = "JV-5", Narration = "Freight", Amount = 500m };
            var fpB = new FingerprintOnlyItem { Date = new DateTime(2025, 5, 1), VoucherNumber = "JV-5", Narration = "Freight", Amount = 750m };
            var k1 = UiGridRowKeyResolver.ResolveStableRowKey(fpA1);
            var k2 = UiGridRowKeyResolver.ResolveStableRowKey(fpA2);
            var k3 = UiGridRowKeyResolver.ResolveStableRowKey(fpB);
            Check(!string.IsNullOrWhiteSpace(k1) && k1 == k2 && k1 != k3,
                $"Fingerprint fallback must be deterministic across identical rows and distinct across different amounts ({k1} vs {k2} vs {k3}).");

            // Static XAML module-specific contracts
            var desktopDir = Path.Combine(FindRepoRoot(), "AAH", "src", "AccountingAutomationHub.Desktop");
            var appXaml = File.ReadAllText(Path.Combine(desktopDir, "App.xaml"));
            var ledgerXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "LedgerVerificationView.xaml"));
            var journalXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "JournalView.xaml"));
            var gstXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "GstReconciliationView.xaml"));
            var fsXaml = File.ReadAllText(Path.Combine(desktopDir, "Views", "FinancialStatementsView.xaml"));

            Check(appXaml.Contains("Property=\"CanUserReorderColumns\" Value=\"True\"", StringComparison.Ordinal) &&
                  appXaml.Contains("ToggleRowVisibilityCommand", StringComparison.Ordinal) &&
                  appXaml.Contains("OpenGridLayoutMenuCommand", StringComparison.Ordinal) &&
                  appXaml.Contains("DataGridSelectAllButtonStyleKey", StringComparison.Ordinal) &&
                  appXaml.Contains("IsRowHidden", StringComparison.Ordinal) &&
                  appXaml.Contains("CanHideRow", StringComparison.Ordinal),
                "App.xaml must wire global CanUserReorderColumns, RowHeader hide/show toggle button, and corner badge menu.");

            Check(ledgerXaml.Contains("x:Name=\"HiddenRowsStatusBorder\"", StringComparison.Ordinal) &&
                  ledgerXaml.Contains("ManageColumnLayout=\"False\"", StringComparison.Ordinal) &&
                  ledgerXaml.Contains("AllowRowHiding=\"False\"", StringComparison.Ordinal),
                "LedgerVerificationView.xaml must preserve 4-block column management while supporting row hide/show on main tables and locking inspector line grids.");

            Check(journalXaml.Contains("AllowRowHiding=\"False\"", StringComparison.Ordinal) &&
                  journalXaml.Contains("GridLayoutId=\"Journal::Vouchers\"", StringComparison.Ordinal),
                "JournalView.xaml must disable row hiding on Dr/Cr line grids and enable persisted layout on VoucherGrid.");

            Check(gstXaml.Contains("x:Name=\"BreakupGrid\"", StringComparison.Ordinal) &&
                  gstXaml.Contains("AllowRowHiding=\"False\"", StringComparison.Ordinal) &&
                  gstXaml.Contains("ManageColumnLayout=\"False\"", StringComparison.Ordinal) &&
                  gstXaml.Contains("DeckId=\"GstReconciliation::KpiCards\"", StringComparison.Ordinal),
                "GstReconciliationView.xaml must lock BreakupGrid and wire DraggableCardDeckBehavior on KPI cards.");

            Check(fsXaml.Contains("CanUserReorderColumns=\"True\"", StringComparison.Ordinal) &&
                  fsXaml.Contains("AllowColumnHiding=\"False\"", StringComparison.Ordinal),
                "FinancialStatementsView.xaml must allow column reordering while delegating column hiding to its existing toolbar buttons.");

            foreach (var (viewFile, deckId) in new[]
            {
                ("PurchaseImportView.xaml", "PurchaseImport::KpiCards"),
                ("SalesImportView.xaml", "SalesImport::KpiCards"),
                ("BankingView.xaml", "Banking::KpiCards"),
                ("CashEntryView.xaml", "CashEntry::KpiCards"),
                ("BranchDivisionsView.xaml", "BranchDivisions::KpiCards"),
                ("AccountingStatementView.xaml", "AccountingStatement::SummaryKpis"),
                ("ConsolidatedBranchDashboardView.xaml", "ConsolidatedDashboard::KpiCards")
            })
            {
                var content = File.ReadAllText(Path.Combine(desktopDir, "Views", viewFile));
                Check(content.Contains($"DeckId=\"{deckId}\"", StringComparison.Ordinal),
                    $"{viewFile} must configure DraggableCardDeckBehavior.DeckId='{deckId}'.");
            }
        }
        finally
        {
            CleanupTempRoot(tempRoot);
        }
    }

    private static long CountAuditEvents(string dbPath) =>
        QueryScalarLong(dbPath, "SELECT COUNT(*) FROM FinanceAuditEvents;");

    private static long QueryScalarLong(string dbPath, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string CreateTempRoot(string suffix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"aah_{suffix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempRoot(string path)
    {
        ApplicationDataPaths.ConfigureRootOverride(null);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(path, true); } catch { }
    }
}
