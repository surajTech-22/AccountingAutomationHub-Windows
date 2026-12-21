using System.Net;
using System.Net.Sockets;
using System.Text;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Branches;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Branches;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class BranchDivisionEngineTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("BranchDivisionEngineTests FAIL: " + message);
    }

    public static void Run()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), "aah-branch-engine-" + Guid.NewGuid().ToString("N") + ".db");
        var previousBeing = VoucherBeingPolicyRuntime.Current;
        try
        {
            VoucherBeingPolicyRuntime.Update(new VoucherBeingSettings { Journal = false });
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = tempDb,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            }.ToString();

            var clients = new SqliteClientRepository(tempDb);
            var branchAccounts = new SqliteInternalBranchAccountRepository(tempDb);
            var masters = new SqliteMasterRepository(cs);
            var banking = new SqliteBankingRepository(cs);
            var journals = new SqliteJournalRepository(cs);
            var branchLinks = new SqliteBranchDivisionRepository(tempDb);
            clients.Initialize();
            branchAccounts.Initialize();
            masters.Initialize();
            banking.Initialize();
            journals.Initialize();
            branchLinks.Initialize();

            // Standalone non-branch client must NOT show Branch / Divisions
            var standalone = clients.Save(new ClientProfile
            {
                ClientCode = "CLSOLO",
                ClientName = "Solo Traders",
                LegalName = "Solo Traders",
                Gstin = "29ABCDE1234F1Z5",
                Pan = "ABCDE1234F",
                State = "Karnataka",
                FinancialYear = "2025-26"
            });

            // 3-branch parent (Karnataka, Gujarat, Maharashtra)
            var parent = clients.Save(new ClientProfile
            {
                ClientCode = "CLMULTI",
                ClientName = "Mitansh Test Pvt Ltd",
                LegalName = "Mitansh Test Pvt Ltd",
                Gstin = "29AAQCM7513B1ZC",
                Pan = "AAQCM7513B",
                State = "Karnataka",
                FinancialYear = "2025-26",
                AdditionalGstins = ["24AAQCM7513B1ZM", "27AAQCM7513B1ZG"]
            });

            var ka = branchAccounts.GetOrCreate(parent.Id, "B-KA", "Karnataka", "29AAQCM7513B1ZC");
            var gj = branchAccounts.GetOrCreate(parent.Id, "B-GJ", "Gujarat", "24AAQCM7513B1ZM");
            var mh = branchAccounts.GetOrCreate(parent.Id, "B-MH", "Maharashtra", "27AAQCM7513B1ZG");

            // Seed a pre-existing Tally-synced alias in MH ("Gujarat Division") to verify reuse without duplication.
            masters.Upsert(mh.Id, "2025-26",
            [
                new MasterRecord { ClientId = mh.Id, FinancialYear = "2025-26", Name = BranchDivisionDefaults.GroupName, Parent = "Primary", Type = "Group", Source = "Live Tally", TallyMasterId = "7" },
                new MasterRecord { ClientId = mh.Id, FinancialYear = "2025-26", Name = "Gujarat Division", Parent = BranchDivisionDefaults.GroupName, Type = "Ledger", Source = "Live Tally", TallyMasterId = "900" }
            ]);
            // Seed target party ledgers in Gujarat
            masters.Upsert(gj.Id, "2025-26",
            [
                new MasterRecord { ClientId = gj.Id, FinancialYear = "2025-26", Name = "Tatvam Healthcare Private Limited", Parent = "Sundry Creditors", Type = "Ledger", Source = "Purchase sync" },
                new MasterRecord { ClientId = gj.Id, FinancialYear = "2025-26", Name = "Amazon Seller Services Pvt Ltd", Parent = "Sundry Creditors", Type = "Ledger", Source = "Purchase sync" }
            ]);

            var invalidated = new List<(long ClientId, string Fy)>();
            var deletedCallbacks = new List<(long ClientId, string Fy, long VoucherId, string VoucherNumber)>();
            var engine = new BranchDivisionEngine(
                branchAccounts,
                clients,
                masters,
                banking,
                journals,
                branchLinks,
                (cid, fy) => invalidated.Add((cid, fy)),
                (cid, fy, vid, vnum) => deletedCallbacks.Add((cid, fy, vid, vnum)),
                databasePath: tempDb);

            var consolidationPlan = TallyBranchConsolidationMasterPlanner.Build(
                "Mitansh Consolidated",
                "mitansh-consolidated",
                "2025-26",
                [
                    new TallyBranchMasterIdentity(ka.Id, "B-KA", "Karnataka", "AAQCM7513B", "29AAQCM7513B1ZC", "2025-26"),
                    new TallyBranchMasterIdentity(gj.Id, "B-GJ", "Gujarat", "AAQCM7513B", "24AAQCM7513B1ZM", "2025-26")
                ],
                [],
                freshDestinationMasterAuthorityVerified: true);
            Check(consolidationPlan.Groups.Any(g =>
                g.Parent.Equals(BranchDivisionDefaults.GroupName, StringComparison.OrdinalIgnoreCase)),
                "TallyBranchConsolidationMasterPlanner.Build must include Branch / Divisions subgroups.");

            // Rule 2: Conditional visibility
            Check(!engine.HasBranches(standalone.Id), "Standalone client must not have branches.");
            Check(engine.HasBranches(parent.Id), "Consolidated parent must have branches.");
            Check(engine.HasBranches(ka.Id) && engine.HasBranches(gj.Id) && engine.HasBranches(mh.Id), "Each sibling branch must report HasBranches=true.");

            // Rule 1: Auto-create corresponding sibling branch ledgers (idempotent + reuse alias)
            var sync1 = engine.DetectAndSyncInterBranchTransactions(ka.Id);
            Check(sync1.HasBranches, "Sync should detect branches.");
            Check(sync1.CreatedBranchLedgers == 5, $"Expected 5 created sibling ledgers (6 minus MH's reused 'Gujarat Division'), got {sync1.CreatedBranchLedgers}.");
            var kaLedgers = masters.Get(ka.Id, "2025-26", false).Where(m => m.Type == "Ledger").Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(kaLedgers.Contains("Gujarat Branch") && kaLedgers.Contains("Maharashtra Branch"), "KA missing sibling branch ledgers.");
            var gjLedgers = masters.Get(gj.Id, "2025-26", false).Where(m => m.Type == "Ledger").Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(gjLedgers.Contains("Karnataka Branch") && gjLedgers.Contains("Maharashtra Branch"), "GJ missing sibling branch ledgers.");
            var mhLedgers = masters.Get(mh.Id, "2025-26", false).Where(m => m.Type == "Ledger").Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Check(mhLedgers.Contains("Karnataka Branch") && mhLedgers.Contains("Gujarat Division") && !mhLedgers.Contains("Gujarat Branch"),
                "MH should reuse existing 'Gujarat Division' rather than creating a duplicate 'Gujarat Branch'.");

            var syncIdempotent = engine.DetectAndSyncInterBranchTransactions(gj.Id);
            Check(syncIdempotent.CreatedGroups == 0 && syncIdempotent.CreatedBranchLedgers == 0, "EnsureSiblingBranchLedgers must be idempotent.");

            // Seed bank accounts (distinct account numbers for transfer; plus same account number trap in MH)
            var kaAcc = banking.UpsertAccount(new BankAccountRecord { ClientId = ka.Id, FinancialYear = "2025-26", BankName = "HDFC Bank", AccountNumber = "50200110437141", LedgerName = "HDFC Bank KA" });
            var gjAcc = banking.UpsertAccount(new BankAccountRecord { ClientId = gj.Id, FinancialYear = "2025-26", BankName = "ICICI Bank", AccountNumber = "000105009999", LedgerName = "ICICI Bank GJ" });
            var mhSameAcc = banking.UpsertAccount(new BankAccountRecord { ClientId = mh.Id, FinancialYear = "2025-26", BankName = "HDFC Bank", AccountNumber = "50200110437141", LedgerName = "HDFC Bank Dup" });

            var kaStmt = banking.SaveStatement(new BankStatementRecord { ClientId = ka.Id, FinancialYear = "2025-26", BankAccountId = kaAcc.Id, SourceFile = "ka.xlsx", FileHash = "H-KA", ImportedUtc = DateTime.UtcNow });
            var gjStmt = banking.SaveStatement(new BankStatementRecord { ClientId = gj.Id, FinancialYear = "2025-26", BankAccountId = gjAcc.Id, SourceFile = "gj.xlsx", FileHash = "H-GJ", ImportedUtc = DateTime.UtcNow });
            var mhStmt = banking.SaveStatement(new BankStatementRecord { ClientId = mh.Id, FinancialYear = "2025-26", BankAccountId = mhSameAcc.Id, SourceFile = "mh.xlsx", FileHash = "H-MH", ImportedUtc = DateTime.UtcNow });

            banking.InsertTransactions(
            [
                // Rule 3a: Inter-branch bank transfer KA -> GJ with T+1 lag & shared UTR
                new BankTransactionRecord
                {
                    ClientId = ka.Id, FinancialYear = "2025-26", StatementId = kaStmt, BankAccountId = kaAcc.Id,
                    TransactionDate = new DateTime(2025, 11, 10), Debit = 25000m, Credit = 0m,
                    ReferenceNumber = "UTR9988776655", Narration = "NEFT-UTR9988776655-MITANSH GUJARAT TRANSFER",
                    Mode = "Payment", MappingStatus = "Mapping Required", LedgerName = "",
                    TransactionId = "T-KA-TRF", Fingerprint = "F-KA-TRF", ImportedUtc = DateTime.UtcNow
                },
                // Rule 3a duplicate-account trap: same account number in MH must NOT auto-match!
                new BankTransactionRecord
                {
                    ClientId = ka.Id, FinancialYear = "2025-26", StatementId = kaStmt, BankAccountId = kaAcc.Id,
                    TransactionDate = new DateTime(2025, 11, 15), Debit = 12345m, Credit = 0m,
                    ReferenceNumber = "UTR1112223334", Narration = "NEFT-UTR1112223334-DUP ACCOUNT TRAP",
                    Mode = "Payment", MappingStatus = "Mapping Required", LedgerName = "",
                    TransactionId = "T-KA-TRAP", Fingerprint = "F-KA-TRAP", ImportedUtc = DateTime.UtcNow
                },
                // Rule 3b + 4: Bank Payment mapped to Gujarat Branch (Tatvam)
                new BankTransactionRecord
                {
                    ClientId = ka.Id, FinancialYear = "2025-26", StatementId = kaStmt, BankAccountId = kaAcc.Id,
                    TransactionDate = new DateTime(2025, 11, 6), Debit = 50000m, Credit = 0m,
                    ReferenceNumber = "0000531017358017", Narration = "IMPS-531017358017-TATVAM HEALTHCARE PRIVATE LIMITED",
                    Mode = "Payment", MappingStatus = "Mapped", LedgerName = "Gujarat Branch",
                    TransactionId = "T-KA-TATVAM", Fingerprint = "F-KA-TATVAM", ImportedUtc = DateTime.UtcNow
                },
                // Rule 3b + 4: Bank Receipt mapped to Gujarat Branch (Amazon)
                new BankTransactionRecord
                {
                    ClientId = ka.Id, FinancialYear = "2025-26", StatementId = kaStmt, BankAccountId = kaAcc.Id,
                    TransactionDate = new DateTime(2026, 1, 21), Debit = 0m, Credit = 213.69m,
                    ReferenceNumber = "0000602117146898", Narration = "IMPS-602117146898-AMAZON SELLER SERVICES PVT LTD",
                    Mode = "Receipt", MappingStatus = "Mapped", LedgerName = "Gujarat Branch",
                    TransactionId = "T-KA-AMZ", Fingerprint = "F-KA-AMZ", ImportedUtc = DateTime.UtcNow
                },
                // GJ side of bank transfer (T+1 clearing lag)
                new BankTransactionRecord
                {
                    ClientId = gj.Id, FinancialYear = "2025-26", StatementId = gjStmt, BankAccountId = gjAcc.Id,
                    TransactionDate = new DateTime(2025, 11, 11), Debit = 0m, Credit = 25000m,
                    ReferenceNumber = "UTR9988776655", Narration = "NEFT CR-UTR9988776655-MITANSH KARNATAKA TRANSFER",
                    Mode = "Receipt", MappingStatus = "Mapping Required", LedgerName = "",
                    TransactionId = "T-GJ-TRF", Fingerprint = "F-GJ-TRF", ImportedUtc = DateTime.UtcNow
                },
                // MH same-account-number trap credit
                new BankTransactionRecord
                {
                    ClientId = mh.Id, FinancialYear = "2025-26", StatementId = mhStmt, BankAccountId = mhSameAcc.Id,
                    TransactionDate = new DateTime(2025, 11, 15), Debit = 0m, Credit = 12345m,
                    ReferenceNumber = "UTR1112223334", Narration = "NEFT CR-UTR1112223334-DUP ACCOUNT TRAP",
                    Mode = "Receipt", MappingStatus = "Mapping Required", LedgerName = "",
                    TransactionId = "T-MH-TRAP", Fingerprint = "F-MH-TRAP", ImportedUtc = DateTime.UtcNow
                }
            ]);

            // Add a Cash Payment in KA -> Gujarat Branch and a Manual Journal in KA -> Maharashtra Branch
            banking.SaveCashEntry(new CashEntryRecord
            {
                ClientId = ka.Id, FinancialYear = "2025-26", EntryDate = new DateTime(2025, 12, 1),
                EntryLedger = "Gujarat Branch", MappedMasterLedger = "Gujarat Branch",
                CommonLedger = "Cash", Debit = 4500m, Credit = 0m,
                VoucherType = "Payment", Status = "Ready", EntryId = "CSH-IB-1",
                Narration = "Cash paid to Gujarat courier"
            });
            journals.SaveVoucher(new JournalVoucher
            {
                ClientId = ka.Id, FinancialYear = "2025-26", PeriodKey = "2025-12", PeriodLabel = "Dec 2025",
                VoucherDate = new DateTime(2025, 12, 5), VoucherNumber = "KA-JRN-1", VoucherType = "Journal",
                Narration = "Shared software allocation to MH", WorkflowStatus = "Ready",
                Lines =
                [
                    new JournalLine { LineNumber = 1, LedgerName = "Maharashtra Branch", DrCr = "Dr", Amount = 8000m },
                    new JournalLine { LineNumber = 2, LedgerName = "Software Expenses", DrCr = "Cr", Amount = 8000m }
                ]
            });

            var sync2 = engine.DetectAndSyncInterBranchTransactions(parent.Id, runBankTransferAutoMatch: true);
            Check(sync2.AutoMatchedBankTransfers == 1, $"Expected exactly 1 inter-branch bank transfer auto-match (same-account trap ignored), got {sync2.AutoMatchedBankTransfers}.");
            Check(sync2.PendingCounterparts == 4, $"Expected 4 pending counterparts (Tatvam, Amazon, Cash, Journal), got {sync2.PendingCounterparts}.");

            var kaTransferTx = banking.GetTransactions(ka.Id, "2025-26").Single(t => t.TransactionId == "T-KA-TRF");
            var gjTransferTx = banking.GetTransactions(gj.Id, "2025-26").Single(t => t.TransactionId == "T-GJ-TRF");
            Check(kaTransferTx.LedgerName == "Gujarat Branch" && kaTransferTx.Mode == "Payment" && kaTransferTx.MatchId.StartsWith("IBTRF-", StringComparison.Ordinal),
                $"KA outgoing side of matched inter-branch bank transfer must use Gujarat Branch / Payment, got {kaTransferTx.LedgerName}/{kaTransferTx.Mode}.");
            Check(gjTransferTx.LedgerName == "Karnataka Branch" && gjTransferTx.Mode == "Receipt" && gjTransferTx.MatchId == kaTransferTx.MatchId,
                $"GJ incoming side of matched inter-branch bank transfer must use Karnataka Branch / Receipt, got {gjTransferTx.LedgerName}/{gjTransferTx.Mode}.");

            // Rule 4: Counterpart Journals with auto-filled opposite branch side
            var tatvamLink = sync2.Transactions.Single(t => t.SourceDocumentKey == "T-KA-TATVAM");
            Check(tatvamLink.SourceDrCr == "Dr" && tatvamLink.TargetMirrorDrCr == "Cr" && tatvamLink.TargetMirrorBranchLedgerName == "Karnataka Branch",
                "Tatvam payment should auto-fill GJ journal with Cr Karnataka Branch.");

            // Reject self-posting to Karnataka Branch
            var rejectedSelf = false;
            try
            {
                engine.CreateOrUpdateCounterpartJournal(new InterBranchCounterpartRequest(tatvamLink.Id, "Karnataka Branch"));
            }
            catch (InvalidOperationException) { rejectedSelf = true; }
            Check(rejectedSelf, "Counterpart Journal must reject posting to the mirror branch ledger itself.");

            // Create Tatvam counterpart Journal (verbatim narration, Being OFF)
            var tatvamResult = engine.CreateOrUpdateCounterpartJournal(new InterBranchCounterpartRequest(tatvamLink.Id, "Tatvam Healthcare Private Limited"));
            Check(tatvamResult.JournalVoucher.VoucherType == "Journal", "Counterpart voucher must be Journal.");
            Check(tatvamResult.JournalVoucher.Narration == "IMPS-531017358017-TATVAM HEALTHCARE PRIVATE LIMITED", "Narration must remain verbatim when Add Being is OFF.");
            Check(tatvamResult.JournalVoucher.Lines.Single(l => l.LedgerName == "Tatvam Healthcare Private Limited").DrCr == "Dr", "Tatvam must be Dr in GJ.");
            Check(tatvamResult.JournalVoucher.Lines.Single(l => l.LedgerName == "Karnataka Branch").DrCr == "Cr", "Karnataka Branch must be auto-filled Cr in GJ.");

            // Create Amazon counterpart Journal (receipt -> Dr Karnataka Branch / Cr Amazon)
            var amzLink = sync2.Transactions.Single(t => t.SourceDocumentKey == "T-KA-AMZ");
            var amzResult = engine.CreateOrUpdateCounterpartJournal(new InterBranchCounterpartRequest(amzLink.Id, "Amazon Seller Services Pvt Ltd"));
            Check(amzResult.JournalVoucher.Lines.Single(l => l.LedgerName == "Karnataka Branch").DrCr == "Dr", "Karnataka Branch must be auto-filled Dr for receipt.");
            Check(amzResult.JournalVoucher.Lines.Single(l => l.LedgerName == "Amazon Seller Services Pvt Ltd").DrCr == "Cr", "Amazon must be Cr for receipt.");

            // Cash counterpart using inline "+ Create New Ledger" with Being ON
            VoucherBeingPolicyRuntime.Update(new VoucherBeingSettings { Journal = true });
            var cashLink = sync2.Transactions.Single(t => t.SourceModule == InterBranchSourceModule.Cash);
            var cashResult = engine.CreateOrUpdateCounterpartJournal(new InterBranchCounterpartRequest(
                cashLink.Id, "Courier Expenses", CreateLedgerIfMissing: true, NewLedgerParentGroup: "Indirect Expenses"));
            Check(cashResult.CreatedNewLedger, "Expected new ledger to be created in GJ.");
            Check(cashResult.JournalVoucher.Narration.StartsWith("Being ", StringComparison.Ordinal), "Being policy should prefix when enabled.");
            VoucherBeingPolicyRuntime.Update(new VoucherBeingSettings { Journal = false });

            // Re-sync idempotency & exact zero mirror variance between KA and GJ
            var sync3 = engine.DetectAndSyncInterBranchTransactions(gj.Id, runBankTransferAutoMatch: true);
            Check(sync3.CounterpartJournalsCreated == 3 && sync3.PendingCounterparts == 1 && sync3.AutoMatchedBankTransfers == 1,
                $"Expected 3 journals / 1 pending (MH) / 1 matched transfer after re-sync, got {sync3.CounterpartJournalsCreated}/{sync3.PendingCounterparts}/{sync3.AutoMatchedBankTransfers}.");
            Check(journals.GetVouchers(gj.Id, "2025-26").Count == 3, "Re-sync must never create duplicate counterpart journals or ping-pong them.");
            var kaToGj = sync3.Summaries.Single(s => s.BranchClientId == ka.Id && s.SiblingClientId == gj.Id);
            var gjToKa = sync3.Summaries.Single(s => s.BranchClientId == gj.Id && s.SiblingClientId == ka.Id);
            Check(Math.Abs(kaToGj.NetBalance + gjToKa.NetBalance) < 0.01m,
                $"KA↔GJ mirror variance must be 0.00! KA={kaToGj.NetBalance}, GJ={gjToKa.NetBalance}");

            var tatvamDetail = engine.GetCounterpartDetail(tatvamLink.Id);
            Check(tatvamDetail is { HasJournalVoucher: true } &&
                  tatvamDetail.JournalVoucherId == tatvamResult.JournalVoucher.PersistentId &&
                  tatvamDetail.JournalLines.Count == 2 &&
                  tatvamDetail.JournalNarration == tatvamLink.Narration,
                "GetCounterpartDetail must return saved Journal voucher lines and metadata.");

            // Unlink & delete counterpart journal cleanly + notify Tally deletion callback
            var unlinked = engine.UnlinkCounterpartJournal(cashLink.Id, deleteJournal: true);
            Check(deletedCallbacks.Any(d => d.ClientId == gj.Id && d.VoucherId == cashResult.JournalVoucher.PersistentId),
                "UnlinkCounterpartJournal must notify onCounterpartJournalDeleted callback.");
            Check(unlinked.Status == InterBranchMatchStatus.PendingCounterpart && journals.GetVouchers(gj.Id, "2025-26").Count == 2,
                "Unlink should delete engine-created journal and reset status to PendingCounterpart.");

            // Detect external manual deletion of counterpart journal on re-sync
            journals.DeleteVoucher(amzResult.JournalVoucher.PersistentId);
            var sync4 = engine.DetectAndSyncInterBranchTransactions(ka.Id, runBankTransferAutoMatch: false);
            Check(sync4.Transactions.Single(t => t.SourceDocumentKey == "T-KA-AMZ").Status == InterBranchMatchStatus.PendingCounterpart,
                "Manually deleted counterpart journal must revert link back to PendingCounterpart.");

            // Inter-branch Suspense Workbook Export + Import round-trip test
            var suspensePath = Path.Combine(Path.GetTempPath(), "aah-ib-suspense-" + Guid.NewGuid().ToString("N") + ".xlsx");
            try
            {
                var ibPending = new BankTransactionRecord
                {
                    ClientId = ka.Id, FinancialYear = "2025-26", StatementId = kaStmt, BankAccountId = kaAcc.Id,
                    TransactionDate = new DateTime(2026, 2, 12), Debit = 9999m, Credit = 0m,
                    ReferenceNumber = "REF-IB-SUSP-1", Narration = "IMPS-TATVAM-FROM-SUSPENSE",
                    Mode = "Payment", MappingStatus = "Mapping Required", LedgerName = "",
                    TransactionId = "T-KA-IB-SUSP", Fingerprint = "F-KA-IB-SUSP", ImportedUtc = DateTime.UtcNow
                };
                var ibPendingOnly = new BankTransactionRecord
                {
                    ClientId = ka.Id, FinancialYear = "2025-26", StatementId = kaStmt, BankAccountId = kaAcc.Id,
                    TransactionDate = new DateTime(2026, 2, 13), Debit = 0m, Credit = 1111m,
                    ReferenceNumber = "REF-IB-SUSP-2", Narration = "IMPS-AMAZON-TWO-STEP",
                    Mode = "Receipt", MappingStatus = "Mapping Required", LedgerName = "",
                    TransactionId = "T-KA-IB-SUSP-2", Fingerprint = "F-KA-IB-SUSP-2", ImportedUtc = DateTime.UtcNow
                };
                banking.InsertTransactions([ibPending, ibPendingOnly]);
                var seededIbRows = banking.GetTransactions(ka.Id, "2025-26")
                    .Where(t => t.TransactionId is "T-KA-IB-SUSP" or "T-KA-IB-SUSP-2")
                    .OrderBy(t => t.TransactionDate).ToArray();
                var ibOptions = BankSuspenseWorkbookService.BuildInterBranchExportOptions(ka.Id, "2025-26", engine, masters);
                Check(ibOptions is not null &&
                      ibOptions.SiblingBranchLedgerNames.Contains("Gujarat Branch", StringComparer.OrdinalIgnoreCase) &&
                      ibOptions.CounterpartLedgerNames.Contains("Tatvam Healthcare Private Limited", StringComparer.OrdinalIgnoreCase),
                    "BuildInterBranchExportOptions must include sibling branch ledgers and target branch counterparts.");

                BankSuspenseWorkbookWriter.WriteExportWorkbook(
                    suspensePath, ka.Id, ka.ClientCode, ka.ClientName, "2025-26",
                    seededIbRows, [kaAcc], kaLedgers, ibOptions);

                // Populate via XML edits (row 2: Gujarat Branch + Tatvam Healthcare Private Limited; row 3: Gujarat Branch only)
                using (var zip = System.IO.Compression.ZipFile.Open(suspensePath, System.IO.Compression.ZipArchiveMode.Update))
                {
                    var sEntry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
                    string xml;
                    using (var sr = new StreamReader(sEntry.Open())) xml = sr.ReadToEnd();
                    Check(xml.Contains("Branch Counterpart Ledger", StringComparison.Ordinal) &&
                          xml.Contains(BankSuspenseWorkbookService.BranchLedgerListSheetName, StringComparison.Ordinal),
                        "Inter-branch Suspense export missing Branch Counterpart Ledger column or validation list.");
                    xml = xml
                        .Replace("<c r=\"F2\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\"></t></is></c>",
                                 "<c r=\"F2\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\">Gujarat Branch</t></is></c>")
                        .Replace("<c r=\"G2\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\"></t></is></c>",
                                 "<c r=\"G2\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\">Tatvam Healthcare Private Limited</t></is></c>")
                        .Replace("<c r=\"F3\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\"></t></is></c>",
                                 "<c r=\"F3\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\">Gujarat Branch</t></is></c>");
                    sEntry.Delete();
                    var newEntry = zip.CreateEntry("xl/worksheets/sheet1.xml");
                    using var sw = new StreamWriter(newEntry.Open());
                    sw.Write(xml);
                }

                var mappingService = new BankLedgerMappingService(banking, masters);
                var suspenseService = new BankSuspenseWorkbookService(banking, masters, mappingService, branchEngine: engine);
                var suspRes = suspenseService.Import(suspensePath, ka.Id, "2025-26", syncLedgerMasterSheetInWorkbook: false);
                Check(suspRes.Updated == 2 && suspRes.Errors.Count == 0 && suspRes.InterBranchJournalsCreated == 1,
                    $"Expected 2 mapped, 0 errors, 1 counterpart journal created; got Updated={suspRes.Updated}, Errors={suspRes.Errors.Count}, IbJrn={suspRes.InterBranchJournalsCreated} ({string.Join("; ", suspRes.Errors)})");

                var ibAfter = engine.DetectAndSyncInterBranchTransactions(ka.Id, runBankTransferAutoMatch: false);
                var link1 = ibAfter.Transactions.Single(t => t.SourceDocumentKey == "T-KA-IB-SUSP");
                var link2 = ibAfter.Transactions.Single(t => t.SourceDocumentKey == "T-KA-IB-SUSP-2");
                Check(link1.Status == InterBranchMatchStatus.CounterpartJournalCreated && link1.CounterpartLedgerName == "Tatvam Healthcare Private Limited",
                    "Suspense import should auto-create GJ counterpart Journal for row 2.");
                Check(link2.Status == InterBranchMatchStatus.PendingCounterpart,
                    "Suspense import without Branch Counterpart Ledger should leave row 3 as PendingCounterpart.");

                // Re-import row 3 after user fills Branch Counterpart Ledger -> should NOT conflict, should create GJ Journal!
                using (var zip = System.IO.Compression.ZipFile.Open(suspensePath, System.IO.Compression.ZipArchiveMode.Update))
                {
                    var sEntry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
                    string xml;
                    using (var sr = new StreamReader(sEntry.Open())) xml = sr.ReadToEnd();
                    xml = xml.Replace("<c r=\"G3\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\"></t></is></c>",
                                      "<c r=\"G3\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\">Amazon Seller Services Pvt Ltd</t></is></c>");
                    sEntry.Delete();
                    var newEntry = zip.CreateEntry("xl/worksheets/sheet1.xml");
                    using var sw = new StreamWriter(newEntry.Open());
                    sw.Write(xml);
                }
                var suspRes2 = suspenseService.Import(suspensePath, ka.Id, "2025-26", syncLedgerMasterSheetInWorkbook: false);
                Check(suspRes2.Errors.Count == 0 && suspRes2.Conflicts == 0 && suspRes2.InterBranchJournalsCreated == 1 && suspRes2.InterBranchJournalsUpdated == 0,
                    $"Re-import with newly filled Branch Counterpart Ledger failed: {suspRes2.Summary} | {string.Join("; ", suspRes2.Errors)}");

                // Change row 2 counterpart ledger via Suspense re-import -> must increment InterBranchJournalsUpdated!
                using (var zip = System.IO.Compression.ZipFile.Open(suspensePath, System.IO.Compression.ZipArchiveMode.Update))
                {
                    var sEntry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
                    string xml;
                    using (var sr = new StreamReader(sEntry.Open())) xml = sr.ReadToEnd();
                    xml = xml.Replace("<c r=\"G2\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\">Tatvam Healthcare Private Limited</t></is></c>",
                                      "<c r=\"G2\" t=\"inlineStr\" s=\"2\"><is><t xml:space=\"preserve\">Amazon Seller Services Pvt Ltd</t></is></c>");
                    sEntry.Delete();
                    var newEntry = zip.CreateEntry("xl/worksheets/sheet1.xml");
                    using var sw = new StreamWriter(newEntry.Open());
                    sw.Write(xml);
                }
                var suspRes3 = suspenseService.Import(suspensePath, ka.Id, "2025-26", syncLedgerMasterSheetInWorkbook: false);
                Check(suspRes3.Errors.Count == 0 && suspRes3.InterBranchJournalsUpdated >= 1,
                    $"Expected InterBranchJournalsUpdated >= 1 on counterpart change, got Updated={suspRes3.InterBranchJournalsUpdated}, Errors={string.Join("; ", suspRes3.Errors)}");
            }
            finally
            {
                try { if (File.Exists(suspensePath)) File.Delete(suspensePath); } catch { }
            }

            // Summary OpeningBalance inclusion + CounterpartDrifted + SourceUnmappedOrphan detection
            masters.Upsert(ka.Id, "2025-26",
            [
                new MasterRecord { ClientId = ka.Id, FinancialYear = "2025-26", Name = "Gujarat Branch", Parent = BranchDivisionDefaults.GroupName, Type = "Ledger", OpeningBalance = 1500m, Source = "Manual" }
            ]);
            using (var rawConn = new SqliteConnection(cs))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = "UPDATE BankTransactions SET Debit = 55000 WHERE ClientId = @cid AND TransactionId = 'T-KA-TATVAM'; UPDATE BankTransactions SET LedgerName = '', MappingStatus = 'Mapping Required' WHERE ClientId = @cid AND TransactionId = 'T-KA-IB-SUSP-2';";
                cmd.Parameters.AddWithValue("@cid", ka.Id);
                cmd.ExecuteNonQuery();
            }
            var driftSync = engine.DetectAndSyncInterBranchTransactions(ka.Id, runBankTransferAutoMatch: false);
            var obSummary = driftSync.Summaries.Single(s => s.BranchClientId == ka.Id && s.SiblingClientId == gj.Id);
            Check(obSummary.OpeningBalance == 1500m, $"Expected summary OpeningBalance 1500, got {obSummary.OpeningBalance}.");
            var driftedRow = driftSync.Transactions.Single(t => t.SourceDocumentKey == "T-KA-TATVAM");
            var orphanRow = driftSync.Transactions.Single(t => t.SourceDocumentKey == "T-KA-IB-SUSP-2");
            Check(driftedRow.Status == InterBranchMatchStatus.CounterpartDrifted && driftSync.OrphanedOrDriftedCount >= 2,
                $"Expected CounterpartDrifted for T-KA-TATVAM and OrphanedOrDriftedCount>=2, got {driftedRow.Status}/{driftSync.OrphanedOrDriftedCount}.");
            Check(orphanRow.Status == InterBranchMatchStatus.SourceUnmappedOrphan,
                $"Expected SourceUnmappedOrphan for unmapped T-KA-IB-SUSP-2, got {orphanRow.Status}.");

            // TallyHttpService TallyPrime non-fallback test: empty 0-voucher company MUST NOT call legacy AAH Authority Pulse
            TestTallyPrimeAuthorityPulseDoesNotFallback();

            Console.WriteLine("PASS: BranchDivisionEngineTests (all 4 rules, Payment/Receipt bank tags, planner Branch/Divisions, GetCounterpartDetail, OpeningBalance, CounterpartDrifted, SourceUnmappedOrphan, unlink callback, Suspense create/update & TallyPrime pulse guard).");
        }
        finally
        {
            VoucherBeingPolicyRuntime.Update(previousBeing);
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
            try { if (File.Exists(tempDb + "-wal")) File.Delete(tempDb + "-wal"); } catch { }
            try { if (File.Exists(tempDb + "-shm")) File.Delete(tempDb + "-shm"); } catch { }
        }
    }

    private static void TestTallyPrimeAuthorityPulseDoesNotFallback()
    {
        var capturedBodies = new List<string>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }

                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[16384];
                    var headerEnd = -1;
                    var acc = new MemoryStream();
                    while (headerEnd < 0)
                    {
                        var read = await stream.ReadAsync(buffer, cts.Token);
                        if (read <= 0) break;
                        acc.Write(buffer, 0, read);
                        var soFar = Encoding.UTF8.GetString(acc.ToArray());
                        headerEnd = soFar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd >= 0)
                        {
                            var headers = soFar[..headerEnd];
                            var contentLen = 0;
                            foreach (var line in headers.Split("\r\n"))
                            {
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                    int.TryParse(line["Content-Length:".Length..].Trim(), out var cl))
                                    contentLen = cl;
                            }
                            var alreadyBody = acc.Length - (headerEnd + 4);
                            while (alreadyBody < contentLen)
                            {
                                var more = await stream.ReadAsync(buffer, cts.Token);
                                if (more <= 0) break;
                                acc.Write(buffer, 0, more);
                                alreadyBody = acc.Length - (headerEnd + 4);
                            }
                            var allBytes = acc.ToArray();
                            var bodyText = Encoding.UTF8.GetString(allBytes, headerEnd + 4, (int)(allBytes.Length - (headerEnd + 4)));
                            lock (capturedBodies) capturedBodies.Add(bodyText);
                            break;
                        }
                    }

                    const string xmlReply = "<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER><BODY><DATA><LICENSEINFO><APPLICATION>TallyPrime</APPLICATION><PRODUCTNAME>TallyPrime</PRODUCTNAME></LICENSEINFO><COLLECTION><COMPANY><NAME>Empty Prime Co</NAME></COMPANY></COLLECTION></DATA></BODY></ENVELOPE>";
                    var replyBytes = Encoding.UTF8.GetBytes(xmlReply);
                    var httpReply = $"HTTP/1.1 200 OK\r\nContent-Type: text/xml; charset=utf-8\r\nContent-Length: {replyBytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(httpReply), cts.Token);
                    await stream.WriteAsync(replyBytes, cts.Token);
                }
            }
        });

        try
        {
            using var tally = new TallyHttpService("127.0.0.1", port, TimeSpan.FromSeconds(4));
            var marker = tally.GetVoucherChangeMarkerAsync(
                new TallyCompanyInfo { Name = "Empty Prime Co", CompanyKey = "K-EMPTY" },
                cts.Token).GetAwaiter().GetResult();

            Check(marker.VoucherCount == 0 && !marker.HasReliableAlterId,
                "Expected empty company marker with 0 vouchers.");
            Check(capturedBodies.Count >= 1 && !capturedBodies.Any(b => b.Contains("AAH Authority Pulse", StringComparison.Ordinal)),
                $"TallyPrime runtime must NEVER fall back to legacy 'AAH Authority Pulse' DATA report (captured {capturedBodies.Count} request(s)).");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { serverTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
