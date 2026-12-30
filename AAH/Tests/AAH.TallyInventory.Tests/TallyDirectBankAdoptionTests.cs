using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Tally;
using Microsoft.Data.Sqlite;

internal static class TallyDirectBankAdoptionTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Tally direct bank adoption: " + message);
    }

    public static void Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "AAH-DirectBankAdopt-" + Guid.NewGuid().ToString("N") + ".db");
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
        try
        {
            using (var db = new SqliteConnection(cs))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TABLE Clients(Id INTEGER PRIMARY KEY); INSERT INTO Clients(Id) VALUES (23);";
                cmd.ExecuteNonQuery();
            }

            var repo = new SqliteBankingRepository(cs);
            repo.Initialize();

            var bank = repo.UpsertAccount(new BankAccountRecord
            {
                ClientId = 23,
                FinancialYear = "2025-26",
                BankName = "HDFC Bank",
                AccountNumber = "50200110437141",
                LedgerName = "HDFC Bank CA - 50200110437141",
                TallyLedgerVerifiedName = "HDFC Bank CA - 50200110437141",
                TallyLedgerMasterId = "100"
            });

            var stmtId = repo.SaveStatement(new BankStatementRecord
            {
                ClientId = 23,
                FinancialYear = "2025-26",
                BankAccountId = bank.Id,
                SourceFile = "test.xls",
                PeriodFrom = new DateTime(2025, 5, 1),
                PeriodTo = new DateTime(2026, 3, 31),
                OpeningBalance = 0m,
                ClosingBalance = 0m
            });

            repo.InsertTransactions(new[]
            {
                // 1. Blank in AAH, mapped to Rajesh Choudary Karatagi directly in Tally
                new BankTransactionRecord
                {
                    ClientId = 23, FinancialYear = "2025-26", StatementId = stmtId, BankAccountId = bank.Id,
                    TransactionDate = new DateTime(2025, 5, 21), Mode = "Receipt", Credit = 50000m,
                    Narration = "CU1906763241MITANSH TECHNOLOGY INDIA PRI", ReferenceNumber = "0000000000000001",
                    LedgerName = "", MappingStatus = "Mapping Required", TransactionId = "BTX-1", Fingerprint = "FP-1", RecordStatus = "Active"
                },
                // 2. Old AAH mapping 'Ac', directly altered to 'Air Cooler' in Tally
                new BankTransactionRecord
                {
                    ClientId = 23, FinancialYear = "2025-26", StatementId = stmtId, BankAccountId = bank.Id,
                    TransactionDate = new DateTime(2025, 11, 15), Mode = "Payment", Debit = 29980m,
                    Narration = "UPI-MAIMOOD SAB-6360922613-2@YBL-CNRB0000033-114184709437-UPI", ReferenceNumber = "0000114184709437",
                    LedgerName = "Ac", MappingStatus = "Mapped", TransactionId = "BTX-2", Fingerprint = "FP-2", RecordStatus = "Active"
                },
                // 3. Multi-ledger split in Tally (index Amount holds first split line 30000 vs bank total 50000)
                new BankTransactionRecord
                {
                    ClientId = 23, FinancialYear = "2025-26", StatementId = stmtId, BankAccountId = bank.Id,
                    TransactionDate = new DateTime(2025, 8, 16), Mode = "Payment", Debit = 50000m,
                    Narration = "NEFT DR-SBIN0020205-SANTHOSH KUMAR S-NETBANK, MUM-HDFCN52025081617215293-CA SANTOSHKUMAR",
                    ReferenceNumber = "HDFCN52025081617215293",
                    LedgerName = "CA Santoshkumar", MappingStatus = "Mapped", TransactionId = "BTX-3", Fingerprint = "FP-3", RecordStatus = "Active"
                },
                // 4. Mapped in AAH ('Solanki Suraj'), still 'Suspense' in Tally -> must preserve AAH mapping & bind 'Suspense'
                new BankTransactionRecord
                {
                    ClientId = 23, FinancialYear = "2025-26", StatementId = stmtId, BankAccountId = bank.Id,
                    TransactionDate = new DateTime(2025, 7, 4), Mode = "Receipt", Credit = 50000m,
                    Narration = "UPI-SOLANKI SURAJ-7984719172.ETB@ICICI-518597961166", ReferenceNumber = "0000518597961166",
                    LedgerName = "Solanki Suraj", MappingStatus = "Mapped", TransactionId = "BTX-4", Fingerprint = "FP-4", RecordStatus = "Active"
                },
                // 5. Already matches Tally ('Shop Rent')
                new BankTransactionRecord
                {
                    ClientId = 23, FinancialYear = "2025-26", StatementId = stmtId, BankAccountId = bank.Id,
                    TransactionDate = new DateTime(2025, 12, 2), Mode = "Payment", Debit = 16000m,
                    Narration = "IMPS-533610922599-ALPABEN DINESHBHAI PITHVA-VISHALA RENT", ReferenceNumber = "0000533610922599",
                    LedgerName = "Shop Rent", MappingStatus = "Mapped", TransactionId = "BTX-5", Fingerprint = "FP-5", RecordStatus = "Active"
                }
            });

            var masters = new[]
            {
                new MasterRecord { Name = "Rajesh Choudary Karatagi", Type = "Ledger", Parent = "Sundry Debtors" },
                new MasterRecord { Name = "Air Cooler", Type = "Ledger", Parent = "Fixed Assets" },
                new MasterRecord { Name = "Office Equipment", Type = "Ledger", Parent = "Fixed Assets" },
                new MasterRecord { Name = "Shop Rent", Type = "Ledger", Parent = "Indirect Expenses" }
            };

            var liveVouchers = new[]
            {
                new TallyVoucherIndexRecord
                {
                    CompanyKey = "CK-KA", FinancialYear = "2025-26", MasterId = "1170", AlterId = "3761",
                    VoucherDate = new DateTime(2025, 5, 21), VoucherType = "Receipt", Amount = 50000m,
                    DebitLedgers = "HDFC Bank CA - 50200110437141", CreditLedgers = "Rajesh Choudary Karatagi",
                    Reference = "0000000000000001", Narration = "CU1906763241MITANSH TECHNOLOGY INDIA PRI"
                },
                new TallyVoucherIndexRecord
                {
                    CompanyKey = "CK-KA", FinancialYear = "2025-26", MasterId = "1287", AlterId = "3615",
                    VoucherDate = new DateTime(2025, 11, 15), VoucherType = "Payment", Amount = 29980m,
                    DebitLedgers = "Air Cooler", CreditLedgers = "HDFC Bank CA - 50200110437141",
                    Reference = "0000114184709437", Narration = "UPI-MAIMOOD SAB-6360922613-2@YBL-CNRB0000033-114184709437-UPI"
                },
                new TallyVoucherIndexRecord
                {
                    CompanyKey = "CK-KA", FinancialYear = "2025-26", MasterId = "1218", AlterId = "3768",
                    VoucherDate = new DateTime(2025, 8, 16), VoucherType = "Payment", Amount = 30000m, // first split line only!
                    DebitLedgers = "Audit Fees Payable | ROC Filing Fees Payable", CreditLedgers = "HDFC Bank CA - 50200110437141",
                    Reference = "HDFCN52025081617215293", Narration = "NEFT DR-SBIN0020205-SANTHOSH KUMAR S-NETBANK, MUM-HDFCN52025081617215293-CA SANTOSHKUMAR"
                },
                new TallyVoucherIndexRecord
                {
                    CompanyKey = "CK-KA", FinancialYear = "2025-26", MasterId = "1193", AlterId = "3500",
                    VoucherDate = new DateTime(2025, 7, 4), VoucherType = "Receipt", Amount = 50000m,
                    DebitLedgers = "HDFC Bank CA - 50200110437141", CreditLedgers = "Suspense",
                    Reference = "0000518597961166", Narration = "UPI-SOLANKI SURAJ-7984719172.ETB@ICICI-518597961166"
                },
                new TallyVoucherIndexRecord
                {
                    CompanyKey = "CK-KA", FinancialYear = "2025-26", MasterId = "1317", AlterId = "3501",
                    VoucherDate = new DateTime(2025, 12, 2), VoucherType = "Payment", Amount = 16000m,
                    DebitLedgers = "Shop Rent", CreditLedgers = "HDFC Bank CA - 50200110437141",
                    Reference = "0000533610922599", Narration = "IMPS-533610922599-ALPABEN DINESHBHAI PITHVA-VISHALA RENT"
                }
            };

            Check(repo.CountBankTallyExportLinks(23, "2025-26", "CK-KA") == 0, "Initial link count should be 0.");

            var (bound, adopted, splitProtected) = repo.SyncLiveTallyBankLinksAndLedgers(23, "2025-26", "CK-KA", liveVouchers, masters);
            Check(bound == 5, $"Expected 5 bound bank links, got {bound}.");
            Check(adopted == 2, $"Expected 2 adopted Tally ledgers (Rajesh Choudary Karatagi & Air Cooler), got {adopted}.");
            Check(splitProtected == 1, $"Expected 1 split voucher protected, got {splitProtected}.");
            Check(repo.CountBankTallyExportLinks(23, "2025-26", "CK-KA") == 5, "Persisted link count should be 5.");

            var txs = repo.GetTransactions(23, "2025-26", includeArchived: false).ToDictionary(t => t.TransactionId);
            Check(txs.Count == 5, "All 5 adopted/bound transactions must remain Active (never archived).");
            Check(txs["BTX-1"].LedgerName == "Rajesh Choudary Karatagi" && txs["BTX-1"].MappingStatus == "Mapped", "BTX-1 should adopt Rajesh Choudary Karatagi.");
            Check(txs["BTX-2"].LedgerName == "Air Cooler" && txs["BTX-2"].RecordStatus == "Active", "BTX-2 should adopt Air Cooler and remain Active.");
            Check(txs["BTX-3"].LedgerName == "CA Santoshkumar", "BTX-3 split voucher should not flatten AAH ledger.");
            Check(txs["BTX-4"].LedgerName == "Solanki Suraj", "BTX-4 should keep AAH mapping when Tally is still Suspense.");
            Check(txs["BTX-5"].LedgerName == "Shop Rent", "BTX-5 should stay Shop Rent.");

            var splitLink = repo.GetBankTallyExportTreatment(23, "2025-26", txs["BTX-3"].Id, "CK-KA");
            Check(splitLink is not null && splitLink.Value.TallyMasterId == "1218" &&
                  splitLink.Value.CounterpartLedger.StartsWith(SqliteBankingRepository.TallySplitCounterpartPrefix, StringComparison.Ordinal),
                "BTX-3 split voucher link must carry __TALLY_SPLIT__: prefix.");

            var suspLink = repo.GetBankTallyExportTreatment(23, "2025-26", txs["BTX-4"].Id, "CK-KA");
            Check(suspLink is not null && suspLink.Value.TallyMasterId == "1193" && suspLink.Value.CounterpartLedger == "Suspense",
                "BTX-4 link must bind to MID 1193 with LastCounterpartLedger=Suspense.");

            // Pass 1 follow-up: user edits BTX-2 directly in Tally from 'Air Cooler' -> 'Office Equipment'
            liveVouchers[1].DebitLedgers = "Office Equipment";
            var (bound2, adopted2, split2) = repo.SyncLiveTallyBankLinksAndLedgers(23, "2025-26", "CK-KA", liveVouchers, masters);
            Check(bound2 == 0 && adopted2 == 1 && split2 == 0, $"Follow-up direct Tally edit expected (0,1,0), got ({bound2},{adopted2},{split2}).");
            var txs2 = repo.GetTransactions(23, "2025-26", includeArchived: false).ToDictionary(t => t.TransactionId);
            Check(txs2["BTX-2"].LedgerName == "Office Equipment" && txs2["BTX-2"].RecordStatus == "Active", "Follow-up Tally edit should adopt Office Equipment.");

            // Independent AAH edit gate: user changes BTX-5 in AAH from 'Shop Rent' -> 'Office Rent'; stale Tally ('Shop Rent') must NOT overwrite it!
            var btx5 = txs2["BTX-5"];
            btx5.LedgerName = "Office Rent";
            repo.SaveTransaction(btx5);
            var (_, adopted3, _) = repo.SyncLiveTallyBankLinksAndLedgers(23, "2025-26", "CK-KA", liveVouchers, masters);
            Check(adopted3 == 0, "Independent AAH edit must not be overwritten by unchanged Tally voucher.");
            var txs3 = repo.GetTransactions(23, "2025-26", includeArchived: false).ToDictionary(t => t.TransactionId);
            Check(txs3["BTX-5"].LedgerName == "Office Rent", "AAH-side edit to Office Rent must remain intact.");

            // Zero-padded placeholder cheque/reference numbers must normalize to empty so HDFC "000000000000000" matches Tally blank Reference
            Check(TallyBankVoucherImportService.NormalizeBankReferenceForMatch("000000000000000") == string.Empty,
                "All-zero 15-digit bank reference must normalize to empty.");
            Check(TallyBankVoucherImportService.NormalizeBankReferenceForMatch("  000  ") == string.Empty,
                "All-zero whitespace-padded bank reference must normalize to empty.");
            Check(TallyBankVoucherImportService.NormalizeBankReferenceForMatch("0000000000000001") == "0000000000000001",
                "Non-zero bank reference must remain intact.");
            Check(TallyBankVoucherImportService.NormalizeBankReferenceForMatch("CHQ-001") == "CHQ-001",
                "Alphanumeric bank reference must remain intact.");

            Console.WriteLine("PASS: TallyDirectBankAdoptionTests (unbound auto-bind, direct Tally adoption, Active preservation, split protection, Suspense bind, AAH-edit gate, and zero-ref normalization).");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { }
            try { File.Delete(path + "-wal"); } catch { }
            try { File.Delete(path + "-shm"); } catch { }
        }
    }
}
