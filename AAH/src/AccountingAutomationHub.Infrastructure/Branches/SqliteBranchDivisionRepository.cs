using System.Globalization;
using AccountingAutomationHub.Domain.Branches;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Branches;

public sealed class SqliteBranchDivisionRepository
{
    private readonly string _connectionString;

    public SqliteBranchDivisionRepository()
        : this(ApplicationDataPaths.DatabasePath)
    {
    }

    public SqliteBranchDivisionRepository(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
    }

    public void Initialize() =>
        SqliteSchemaInitializationGate.RunOnce(nameof(SqliteBranchDivisionRepository), _connectionString, InitializeCore);

    private void InitializeCore()
    {
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS InterBranchLinks
            (
                Id                              INTEGER PRIMARY KEY AUTOINCREMENT,
                ParentClientId                  INTEGER NOT NULL,
                FinancialYear                   TEXT NOT NULL,
                SourceClientId                  INTEGER NOT NULL,
                SourceBranchName                TEXT NOT NULL DEFAULT '',
                SourceModule                    INTEGER NOT NULL,
                SourceRecordId                  INTEGER NOT NULL,
                SourceDocumentKey               TEXT NOT NULL DEFAULT '',
                TransactionDate                 TEXT NOT NULL,
                Amount                          REAL NOT NULL DEFAULT 0,
                SourceDrCr                      TEXT NOT NULL DEFAULT 'Dr',
                SourceLedgerName                TEXT NOT NULL DEFAULT '',
                SourceAccountOrVoucher          TEXT NOT NULL DEFAULT '',
                ReferenceNumber                 TEXT NOT NULL DEFAULT '',
                Narration                       TEXT NOT NULL DEFAULT '',
                TargetClientId                  INTEGER NOT NULL,
                TargetBranchName                TEXT NOT NULL DEFAULT '',
                TargetMirrorBranchLedgerName    TEXT NOT NULL DEFAULT '',
                Kind                            INTEGER NOT NULL DEFAULT 0,
                Status                          INTEGER NOT NULL DEFAULT 0,
                MatchedBankTransactionId        INTEGER NULL,
                MatchId                         TEXT NOT NULL DEFAULT '',
                MatchReason                     TEXT NOT NULL DEFAULT '',
                CounterpartJournalId            INTEGER NULL,
                CounterpartJournalNumber        TEXT NOT NULL DEFAULT '',
                CounterpartLedgerName           TEXT NOT NULL DEFAULT '',
                CreatedUtc                      TEXT NOT NULL,
                UpdatedUtc                      TEXT NOT NULL,
                UNIQUE(ParentClientId, FinancialYear, SourceClientId, SourceModule, SourceRecordId, TargetClientId)
            );

            CREATE INDEX IF NOT EXISTS IX_InterBranchLinks_ParentFy
            ON InterBranchLinks(ParentClientId, FinancialYear);

            CREATE INDEX IF NOT EXISTS IX_InterBranchLinks_Source
            ON InterBranchLinks(SourceClientId, SourceModule, SourceRecordId);

            CREATE INDEX IF NOT EXISTS IX_InterBranchLinks_Target
            ON InterBranchLinks(TargetClientId, FinancialYear);
            """;
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<InterBranchLinkRecord> GetByParent(long parentClientId, string financialYear)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT Id, ParentClientId, FinancialYear, SourceClientId, SourceBranchName,
                   SourceModule, SourceRecordId, SourceDocumentKey, TransactionDate, Amount,
                   SourceDrCr, SourceLedgerName, SourceAccountOrVoucher, ReferenceNumber, Narration,
                   TargetClientId, TargetBranchName, TargetMirrorBranchLedgerName,
                   Kind, Status, MatchedBankTransactionId, MatchId, MatchReason,
                   CounterpartJournalId, CounterpartJournalNumber, CounterpartLedgerName,
                   CreatedUtc, UpdatedUtc
            FROM InterBranchLinks
            WHERE ParentClientId = $ParentClientId AND FinancialYear = $FinancialYear COLLATE NOCASE
            ORDER BY TransactionDate DESC, Id DESC;
            """;
        cmd.Parameters.AddWithValue("$ParentClientId", parentClientId);
        cmd.Parameters.AddWithValue("$FinancialYear", (financialYear ?? string.Empty).Trim());
        var list = new List<InterBranchLinkRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadRecord(r));
        return list;
    }

    public InterBranchLinkRecord? GetById(long id)
    {
        if (id <= 0) return null;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT Id, ParentClientId, FinancialYear, SourceClientId, SourceBranchName,
                   SourceModule, SourceRecordId, SourceDocumentKey, TransactionDate, Amount,
                   SourceDrCr, SourceLedgerName, SourceAccountOrVoucher, ReferenceNumber, Narration,
                   TargetClientId, TargetBranchName, TargetMirrorBranchLedgerName,
                   Kind, Status, MatchedBankTransactionId, MatchId, MatchReason,
                   CounterpartJournalId, CounterpartJournalNumber, CounterpartLedgerName,
                   CreatedUtc, UpdatedUtc
            FROM InterBranchLinks
            WHERE Id = $Id;
            """;
        cmd.Parameters.AddWithValue("$Id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecord(r) : null;
    }

    public long Upsert(InterBranchLinkRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Initialize();
        var utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO InterBranchLinks
            (
                ParentClientId, FinancialYear, SourceClientId, SourceBranchName,
                SourceModule, SourceRecordId, SourceDocumentKey, TransactionDate, Amount,
                SourceDrCr, SourceLedgerName, SourceAccountOrVoucher, ReferenceNumber, Narration,
                TargetClientId, TargetBranchName, TargetMirrorBranchLedgerName,
                Kind, Status, MatchedBankTransactionId, MatchId, MatchReason,
                CounterpartJournalId, CounterpartJournalNumber, CounterpartLedgerName,
                CreatedUtc, UpdatedUtc
            )
            VALUES
            (
                $ParentClientId, $FinancialYear, $SourceClientId, $SourceBranchName,
                $SourceModule, $SourceRecordId, $SourceDocumentKey, $TransactionDate, $Amount,
                $SourceDrCr, $SourceLedgerName, $SourceAccountOrVoucher, $ReferenceNumber, $Narration,
                $TargetClientId, $TargetBranchName, $TargetMirrorBranchLedgerName,
                $Kind, $Status, $MatchedBankTransactionId, $MatchId, $MatchReason,
                $CounterpartJournalId, $CounterpartJournalNumber, $CounterpartLedgerName,
                $CreatedUtc, $UpdatedUtc
            )
            ON CONFLICT(ParentClientId, FinancialYear, SourceClientId, SourceModule, SourceRecordId, TargetClientId)
            DO UPDATE SET
                SourceBranchName = excluded.SourceBranchName,
                SourceDocumentKey = excluded.SourceDocumentKey,
                TransactionDate = excluded.TransactionDate,
                Amount = excluded.Amount,
                SourceDrCr = excluded.SourceDrCr,
                SourceLedgerName = excluded.SourceLedgerName,
                SourceAccountOrVoucher = excluded.SourceAccountOrVoucher,
                ReferenceNumber = excluded.ReferenceNumber,
                Narration = excluded.Narration,
                TargetBranchName = excluded.TargetBranchName,
                TargetMirrorBranchLedgerName = excluded.TargetMirrorBranchLedgerName,
                Kind = excluded.Kind,
                Status = excluded.Status,
                MatchedBankTransactionId = excluded.MatchedBankTransactionId,
                MatchId = excluded.MatchId,
                MatchReason = excluded.MatchReason,
                CounterpartJournalId = excluded.CounterpartJournalId,
                CounterpartJournalNumber = excluded.CounterpartJournalNumber,
                CounterpartLedgerName = excluded.CounterpartLedgerName,
                UpdatedUtc = excluded.UpdatedUtc;
            SELECT Id FROM InterBranchLinks
            WHERE ParentClientId = $ParentClientId
              AND FinancialYear = $FinancialYear COLLATE NOCASE
              AND SourceClientId = $SourceClientId
              AND SourceModule = $SourceModule
              AND SourceRecordId = $SourceRecordId
              AND TargetClientId = $TargetClientId;
            """;
        cmd.Parameters.AddWithValue("$ParentClientId", record.ParentClientId);
        cmd.Parameters.AddWithValue("$FinancialYear", record.FinancialYear.Trim());
        cmd.Parameters.AddWithValue("$SourceClientId", record.SourceClientId);
        cmd.Parameters.AddWithValue("$SourceBranchName", record.SourceBranchName ?? string.Empty);
        cmd.Parameters.AddWithValue("$SourceModule", (int)record.SourceModule);
        cmd.Parameters.AddWithValue("$SourceRecordId", record.SourceRecordId);
        cmd.Parameters.AddWithValue("$SourceDocumentKey", record.SourceDocumentKey ?? string.Empty);
        cmd.Parameters.AddWithValue("$TransactionDate", record.TransactionDate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$Amount", (double)Math.Round(record.Amount, 2));
        cmd.Parameters.AddWithValue("$SourceDrCr", string.Equals(record.SourceDrCr, "Cr", StringComparison.OrdinalIgnoreCase) ? "Cr" : "Dr");
        cmd.Parameters.AddWithValue("$SourceLedgerName", record.SourceLedgerName ?? string.Empty);
        cmd.Parameters.AddWithValue("$SourceAccountOrVoucher", record.SourceAccountOrVoucher ?? string.Empty);
        cmd.Parameters.AddWithValue("$ReferenceNumber", record.ReferenceNumber ?? string.Empty);
        cmd.Parameters.AddWithValue("$Narration", record.Narration ?? string.Empty);
        cmd.Parameters.AddWithValue("$TargetClientId", record.TargetClientId);
        cmd.Parameters.AddWithValue("$TargetBranchName", record.TargetBranchName ?? string.Empty);
        cmd.Parameters.AddWithValue("$TargetMirrorBranchLedgerName", record.TargetMirrorBranchLedgerName ?? string.Empty);
        cmd.Parameters.AddWithValue("$Kind", (int)record.Kind);
        cmd.Parameters.AddWithValue("$Status", (int)record.Status);
        cmd.Parameters.AddWithValue("$MatchedBankTransactionId", record.MatchedBankTransactionId.HasValue ? record.MatchedBankTransactionId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$MatchId", record.MatchId ?? string.Empty);
        cmd.Parameters.AddWithValue("$MatchReason", record.MatchReason ?? string.Empty);
        cmd.Parameters.AddWithValue("$CounterpartJournalId", record.CounterpartJournalId.HasValue ? record.CounterpartJournalId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$CounterpartJournalNumber", record.CounterpartJournalNumber ?? string.Empty);
        cmd.Parameters.AddWithValue("$CounterpartLedgerName", record.CounterpartLedgerName ?? string.Empty);
        cmd.Parameters.AddWithValue("$CreatedUtc", utc);
        cmd.Parameters.AddWithValue("$UpdatedUtc", utc);
        var id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        record.Id = id;
        return id;
    }

    public void Delete(long id)
    {
        if (id <= 0) return;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM InterBranchLinks WHERE Id = $Id;";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.ExecuteNonQuery();
    }

    private static InterBranchLinkRecord ReadRecord(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ParentClientId = r.GetInt64(1),
        FinancialYear = r.GetString(2),
        SourceClientId = r.GetInt64(3),
        SourceBranchName = r.GetString(4),
        SourceModule = (InterBranchSourceModule)r.GetInt32(5),
        SourceRecordId = r.GetInt64(6),
        SourceDocumentKey = r.GetString(7),
        TransactionDate = DateTime.TryParse(r.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt.Date : DateTime.Today,
        Amount = Math.Round(Convert.ToDecimal(r.GetDouble(9), CultureInfo.InvariantCulture), 2),
        SourceDrCr = r.GetString(10),
        SourceLedgerName = r.GetString(11),
        SourceAccountOrVoucher = r.GetString(12),
        ReferenceNumber = r.GetString(13),
        Narration = r.GetString(14),
        TargetClientId = r.GetInt64(15),
        TargetBranchName = r.GetString(16),
        TargetMirrorBranchLedgerName = r.GetString(17),
        Kind = (InterBranchTransactionKind)r.GetInt32(18),
        Status = (InterBranchMatchStatus)r.GetInt32(19),
        MatchedBankTransactionId = r.IsDBNull(20) ? null : r.GetInt64(20),
        MatchId = r.GetString(21),
        MatchReason = r.GetString(22),
        CounterpartJournalId = r.IsDBNull(23) ? null : r.GetInt64(23),
        CounterpartJournalNumber = r.GetString(24),
        CounterpartLedgerName = r.GetString(25),
        CreatedUtc = DateTime.TryParse(r.GetString(26), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cUtc) ? cUtc : DateTime.UtcNow,
        UpdatedUtc = DateTime.TryParse(r.GetString(27), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var uUtc) ? uUtc : DateTime.UtcNow
    };
}
