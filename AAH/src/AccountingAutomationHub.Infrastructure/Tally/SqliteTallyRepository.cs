using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Tally;

public sealed record TallyAuthorityCompactionResult(
    long CompressedVoucherRows,
    long CompressedReportRows,
    long BytesBefore,
    long BytesAfter,
    bool Vacuumed,
    string Status);

public sealed class SqliteTallyRepository
{
    private const string GzipPayloadPrefix = "AAH_GZIP_V1:";
    private const int MinCompressLength = 512;
    private static readonly Regex PositiveCreatedBatchResponseRegex = new(@"\bCreated=([1-9]\d*);", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ZeroAlteredBatchResponseRegex = new(@"\bAltered=0;", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PidAnchorRegex = new(@"PID:(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly TimeSpan CompanySeenThrottleWindow = TimeSpan.FromSeconds(30);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Signature, DateTime WrittenUtc)> _recentCompanySeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly string _auditConnectionString;

    public SqliteTallyRepository()
    {
        ApplicationDataPaths.EnsureFolders();
        _databasePath = ApplicationDataPaths.DatabasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
        _auditConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = ApplicationDataPaths.AuditDatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
    }

    // Explicit database target supports isolated unlink/relink regression
    // tests without accessing or mutating a user's real AAH profile.
    public SqliteTallyRepository(string databaseConnectionString)
    {
        if (string.IsNullOrWhiteSpace(databaseConnectionString))
            throw new ArgumentException("A database connection string is required.", nameof(databaseConnectionString));
        _connectionString = databaseConnectionString;
        _auditConnectionString = databaseConnectionString;
        try { _databasePath = new SqliteConnectionStringBuilder(databaseConnectionString).DataSource; }
        catch { _databasePath = ApplicationDataPaths.DatabasePath; }
    }

    public void Initialize() =>

        SqliteSchemaInitializationGate.RunOnce(nameof(SqliteTallyRepository), _connectionString, InitializeCore);


    private void InitializeCore()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS TallyClientLinks
            (
                Id                          INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId                    INTEGER NOT NULL UNIQUE,
                CompanyKey                  TEXT NOT NULL UNIQUE COLLATE NOCASE,
                CompanyName                 TEXT NOT NULL DEFAULT '',
                CompanyNumber               TEXT NOT NULL DEFAULT '',
                Gstin                       TEXT NOT NULL DEFAULT '',
                StateName                   TEXT NOT NULL DEFAULT '',
                BooksFrom                   TEXT NOT NULL DEFAULT '',
                StartingFrom                TEXT NOT NULL DEFAULT '',
                FinancialYear               TEXT NOT NULL DEFAULT '',
                LinkedUtc                   TEXT NOT NULL,
                UpdatedUtc                  TEXT NOT NULL,
                LastSeenUtc                 TEXT NOT NULL DEFAULT '',
                LastMasterSyncUtc            TEXT NOT NULL DEFAULT '',
                LastReportRefreshUtc         TEXT NOT NULL DEFAULT '',
                LastChangeToken              TEXT NOT NULL DEFAULT '',
                GroupCount                   INTEGER NOT NULL DEFAULT 0,
                LedgerCount                  INTEGER NOT NULL DEFAULT 0,
                VoucherTypeCount             INTEGER NOT NULL DEFAULT 0,
                StockItemCount               INTEGER NOT NULL DEFAULT 0,
                UnitCount                    INTEGER NOT NULL DEFAULT 0,
                GodownCount                  INTEGER NOT NULL DEFAULT 0,
                VoucherCount                 INTEGER NOT NULL DEFAULT 0,
                MasterCount                  INTEGER NOT NULL DEFAULT 0,
                DuplicateMasterCount         INTEGER NOT NULL DEFAULT 0,
                ConflictingMasterCount       INTEGER NOT NULL DEFAULT 0,
                DuplicateVoucherCount        INTEGER NOT NULL DEFAULT 0,
                ConflictingVoucherCount      INTEGER NOT NULL DEFAULT 0,
                BankImportFrom               TEXT NOT NULL DEFAULT '',
                BankImportTo                 TEXT NOT NULL DEFAULT '',
                LastSyncStatus               TEXT NOT NULL DEFAULT '',
                LastError                    TEXT NOT NULL DEFAULT '',
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS IX_TallyClientLinks_GstinFy
            ON TallyClientLinks(Gstin COLLATE NOCASE, FinancialYear COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS TallyVoucherIndex
            (
                Id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                CompanyKey          TEXT NOT NULL COLLATE NOCASE,
                FinancialYear       TEXT NOT NULL DEFAULT '',
                MasterId            TEXT NOT NULL DEFAULT '',
                AlterId             TEXT NOT NULL DEFAULT '',
                Guid                TEXT NOT NULL DEFAULT '',
                VoucherDate         TEXT NOT NULL DEFAULT '',
                VoucherType         TEXT NOT NULL DEFAULT '',
                VoucherNumber       TEXT NOT NULL DEFAULT '',
                Reference           TEXT NOT NULL DEFAULT '',
                PartyLedger         TEXT NOT NULL DEFAULT '',
                DebitLedgers        TEXT NOT NULL DEFAULT '',
                CreditLedgers       TEXT NOT NULL DEFAULT '',
                Amount              REAL NOT NULL DEFAULT 0,
                Narration           TEXT NOT NULL DEFAULT '',
                ContentHash         TEXT NOT NULL DEFAULT '',
                LastSeenUtc         TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_TallyVoucherIndex_CompanyReference
            ON TallyVoucherIndex(CompanyKey, Reference COLLATE NOCASE);

            CREATE INDEX IF NOT EXISTS IX_TallyVoucherIndex_CompanyVoucher
            ON TallyVoucherIndex(CompanyKey, VoucherType COLLATE NOCASE, VoucherNumber COLLATE NOCASE, VoucherDate);

            CREATE TABLE IF NOT EXISTS TallyVoucherXmlAuthority
            (
                CompanyKey          TEXT NOT NULL COLLATE NOCASE,
                FinancialYear       TEXT NOT NULL DEFAULT '',
                MasterId            TEXT NOT NULL COLLATE NOCASE,
                AlterId             TEXT NOT NULL DEFAULT '',
                Guid                TEXT NOT NULL DEFAULT '',
                VoucherDate         TEXT NOT NULL DEFAULT '',
                VoucherType         TEXT NOT NULL DEFAULT '',
                OriginalXml         TEXT NOT NULL DEFAULT '',
                ContentHash         TEXT NOT NULL DEFAULT '',
                LastSeenUtc         TEXT NOT NULL,
                PRIMARY KEY (CompanyKey, FinancialYear, MasterId)
            );

            CREATE INDEX IF NOT EXISTS IX_TallyVoucherXmlAuthority_Guid
            ON TallyVoucherXmlAuthority(CompanyKey, FinancialYear, Guid COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS TallyReportAuthority
            (
                CompanyKey          TEXT NOT NULL COLLATE NOCASE,
                FinancialYear       TEXT NOT NULL DEFAULT '',
                ReportName          TEXT NOT NULL COLLATE NOCASE,
                FromDate            TEXT NOT NULL DEFAULT '',
                ToDate              TEXT NOT NULL DEFAULT '',
                AuthorityAlterId    INTEGER NOT NULL DEFAULT 0,
                SnapshotJson        TEXT NOT NULL DEFAULT '',
                RefreshedUtc        TEXT NOT NULL,
                PRIMARY KEY (CompanyKey, FinancialYear, ReportName, FromDate, ToDate)
            );

            CREATE TABLE IF NOT EXISTS TallyImportFingerprints
            (
                Id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId            INTEGER NOT NULL,
                FinancialYear       TEXT NOT NULL,
                CompanyKey          TEXT NOT NULL COLLATE NOCASE,
                EntityType          TEXT NOT NULL COLLATE NOCASE,
                SourceKey           TEXT NOT NULL COLLATE NOCASE,
                ContentHash         TEXT NOT NULL COLLATE NOCASE,
                Status              TEXT NOT NULL DEFAULT 'Imported',
                ResponseSummary     TEXT NOT NULL DEFAULT '',
                FirstSeenUtc        TEXT NOT NULL,
                LastSeenUtc         TEXT NOT NULL,
                SeenCount           INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );

            CREATE UNIQUE INDEX IF NOT EXISTS UX_TallyImportFingerprints_SourceHash
            ON TallyImportFingerprints(ClientId, FinancialYear, CompanyKey, EntityType, SourceKey, ContentHash);

            CREATE INDEX IF NOT EXISTS IX_TallyImportFingerprints_Source
            ON TallyImportFingerprints(ClientId, FinancialYear, CompanyKey, EntityType, SourceKey);

            CREATE TABLE IF NOT EXISTS TallySourceBindings
            (
                ClientId            INTEGER NOT NULL,
                FinancialYear       TEXT NOT NULL,
                CompanyKey          TEXT NOT NULL COLLATE NOCASE,
                EntityType          TEXT NOT NULL COLLATE NOCASE,
                SourceAnchor        TEXT NOT NULL COLLATE NOCASE,
                SourceKey           TEXT NOT NULL COLLATE NOCASE,
                TallyMasterId       TEXT NOT NULL DEFAULT '',
                TallyGuid           TEXT NOT NULL DEFAULT '',
                LastContentHash     TEXT NOT NULL DEFAULT '',
                PendingContentHash  TEXT NOT NULL DEFAULT '',
                LastVerifiedVersion TEXT NOT NULL DEFAULT '',
                PendingVersion      TEXT NOT NULL DEFAULT '',
                LastVerifiedAlterId INTEGER NOT NULL DEFAULT 0,
                LastVerifiedUtc     TEXT NOT NULL DEFAULT '',
                State               TEXT NOT NULL DEFAULT 'Verified',
                LastResponse        TEXT NOT NULL DEFAULT '',
                CreatedByAah        INTEGER NOT NULL DEFAULT 0,
                UpdatedUtc          TEXT NOT NULL,
                PRIMARY KEY (ClientId, FinancialYear, CompanyKey, EntityType, SourceAnchor),
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS IX_TallySourceBindings_MasterId
            ON TallySourceBindings(CompanyKey, FinancialYear, TallyMasterId COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS TallyObjectVersionHistory
            (
                Id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId            INTEGER NOT NULL,
                FinancialYear       TEXT NOT NULL,
                CompanyKey          TEXT NOT NULL COLLATE NOCASE,
                EntityType          TEXT NOT NULL,
                SourceAnchor        TEXT NOT NULL COLLATE NOCASE,
                SourceKey           TEXT NOT NULL DEFAULT '',
                TallyMasterId       TEXT NOT NULL DEFAULT '',
                PreviousContentHash TEXT NOT NULL DEFAULT '',
                PreviousVersion     TEXT NOT NULL DEFAULT '',
                DesiredContentHash  TEXT NOT NULL DEFAULT '',
                DesiredVersion      TEXT NOT NULL DEFAULT '',
                Operation           TEXT NOT NULL DEFAULT '',
                Status              TEXT NOT NULL DEFAULT 'Pending',
                Response            TEXT NOT NULL DEFAULT '',
                CreatedUtc          TEXT NOT NULL,
                VerifiedUtc         TEXT NOT NULL DEFAULT '',
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_TallyObjectVersionHistory_Source
            ON TallyObjectVersionHistory(ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,Id DESC);

            CREATE TABLE IF NOT EXISTS TallyBankStatementLinks
            (
                Id                      INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId                INTEGER NOT NULL,
                FinancialYear           TEXT NOT NULL,
                CompanyKey              TEXT NOT NULL COLLATE NOCASE,
                TransferMatchId         TEXT NOT NULL,
                SourceTransactionId     INTEGER NOT NULL,
                TargetTransactionId     INTEGER NOT NULL,
                TransactionDate         TEXT NOT NULL DEFAULT '',
                TallyMasterId           TEXT NOT NULL DEFAULT '',
                TallyAlterId            TEXT NOT NULL DEFAULT '',
                PostingSequence         INTEGER NOT NULL DEFAULT 0,
                ConvertedBankLedgerMasterId TEXT NOT NULL DEFAULT '',
                ConvertedBankLedgerGuid TEXT NOT NULL DEFAULT '',
                ConvertedBankLedgerAlterId INTEGER NOT NULL DEFAULT 0,
                SourceBankLedgerMasterId TEXT NOT NULL DEFAULT '',
                TargetBankLedgerMasterId TEXT NOT NULL DEFAULT '',
                OriginalVoucherType     TEXT NOT NULL DEFAULT '',
                OriginalReference       TEXT NOT NULL DEFAULT '',
                OriginalNarration       TEXT NOT NULL DEFAULT '',
                OriginalDebitLedgers    TEXT NOT NULL DEFAULT '',
                OriginalCreditLedgers   TEXT NOT NULL DEFAULT '',
                OriginalAmount          NUMERIC NOT NULL DEFAULT 0,
                FinalVoucherType        TEXT NOT NULL DEFAULT '',
                FinalDebitLedger        TEXT NOT NULL DEFAULT '',
                FinalCreditLedger       TEXT NOT NULL DEFAULT '',
                MatchEvidence           TEXT NOT NULL DEFAULT '',
                Status                  TEXT NOT NULL DEFAULT '',
                CreatedUtc              TEXT NOT NULL,
                UpdatedUtc              TEXT NOT NULL,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_TallyBankStatementLinks_Transfer
            ON TallyBankStatementLinks(ClientId, FinancialYear, CompanyKey, TransferMatchId);
            CREATE INDEX IF NOT EXISTS IX_TallyBankStatementLinks_Master
            ON TallyBankStatementLinks(CompanyKey, TallyMasterId COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS TallyBankSyncState
            (
                ClientId                    INTEGER NOT NULL,
                FinancialYear               TEXT NOT NULL,
                CompanyKey                  TEXT NOT NULL COLLATE NOCASE,
                LastTallyChangeToken         TEXT NOT NULL DEFAULT '',
                LastVoucherCount             INTEGER NOT NULL DEFAULT 0,
                LastFyVoucherCount           INTEGER NOT NULL DEFAULT -1,
                LastAlterId                  INTEGER NOT NULL DEFAULT 0,
                LastBankInputToken           TEXT NOT NULL DEFAULT '',
                LastFullSyncUtc              TEXT NOT NULL DEFAULT '',
                LastIncrementalSyncUtc       TEXT NOT NULL DEFAULT '',
                LastStatus                   TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (ClientId, FinancialYear, CompanyKey),
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS PendingTallyVoucherDeletes
            (
                Id              INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId        INTEGER NOT NULL,
                FinancialYear   TEXT NOT NULL,
                CompanyKey      TEXT NOT NULL COLLATE NOCASE,
                EntityType      TEXT NOT NULL COLLATE NOCASE,
                SourceAnchor    TEXT NOT NULL COLLATE NOCASE,
                SourceKey       TEXT NOT NULL DEFAULT '',
                TallyMasterId   TEXT NOT NULL COLLATE NOCASE,
                VoucherDate     TEXT NOT NULL DEFAULT '',
                VoucherType     TEXT NOT NULL DEFAULT '',
                Reference       TEXT NOT NULL DEFAULT '',
                PartyLedger     TEXT NOT NULL DEFAULT '',
                Amount          NUMERIC NOT NULL DEFAULT 0,
                Reason          TEXT NOT NULL DEFAULT '',
                Status          TEXT NOT NULL DEFAULT 'Pending',
                LastError       TEXT NOT NULL DEFAULT '',
                CreatedUtc      TEXT NOT NULL,
                UpdatedUtc      TEXT NOT NULL,
                CompletedUtc    TEXT NOT NULL DEFAULT '',
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PendingTallyVoucherDeletes_Master
            ON PendingTallyVoucherDeletes(ClientId, FinancialYear, CompanyKey, TallyMasterId);
            CREATE INDEX IF NOT EXISTS IX_PendingTallyVoucherDeletes_Pending
            ON PendingTallyVoucherDeletes(ClientId, FinancialYear, CompanyKey, Status);
            """;
        command.ExecuteNonQuery();
        EnsureColumn(connection, "TallyVoucherIndex", "DebitLedgers", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallyVoucherIndex", "CreditLedgers", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallyBankStatementLinks", "OriginalAmount", "NUMERIC NOT NULL DEFAULT 0");
        EnsureColumn(connection, "TallyBankStatementLinks", "TransactionDate", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallySourceBindings", "PendingContentHash", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallySourceBindings", "LastVerifiedVersion", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallySourceBindings", "PendingVersion", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallySourceBindings", "LastVerifiedAlterId", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "TallySourceBindings", "LastVerifiedUtc", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallySourceBindings", "CreatedByAah", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "TallyBankStatementLinks", "PostingSequence", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "TallyBankStatementLinks", "ConvertedBankLedgerMasterId", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallyBankStatementLinks", "ConvertedBankLedgerGuid", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallyBankStatementLinks", "ConvertedBankLedgerAlterId", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "TallyBankStatementLinks", "SourceBankLedgerMasterId", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallyBankStatementLinks", "TargetBankLedgerMasterId", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "TallyBankSyncState", "LastFyVoucherCount", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumn(connection, "TallyBankSyncState", "LastStockItemCount", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "TallyBankSyncState", "LastStockAuthorityUtc", "TEXT NOT NULL DEFAULT ''");
    }

    public void UpsertReportAuthority(
        string companyKey,
        string financialYear,
        long authorityAlterId,
        TallyReportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO TallyReportAuthority
                (CompanyKey,FinancialYear,ReportName,FromDate,ToDate,AuthorityAlterId,SnapshotJson,RefreshedUtc)
                VALUES
                ($CompanyKey,$FinancialYear,$ReportName,$FromDate,$ToDate,$AlterId,$Json,$Utc)
                ON CONFLICT(CompanyKey,FinancialYear,ReportName,FromDate,ToDate) DO UPDATE SET
                    AuthorityAlterId=excluded.AuthorityAlterId,
                    SnapshotJson=excluded.SnapshotJson,
                    RefreshedUtc=excluded.RefreshedUtc;
                """;
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$ReportName", snapshot.DisplayName.Trim());
            command.Parameters.AddWithValue("$FromDate", snapshot.FromDate.Date.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$ToDate", snapshot.ToDate.Date.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$AlterId", authorityAlterId);
            command.Parameters.AddWithValue("$Json", CompressPayload(System.Text.Json.JsonSerializer.Serialize(snapshot)));
            command.Parameters.AddWithValue("$Utc", DateTime.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        });
    }

    public TallyReportSnapshot? GetReportAuthority(
        string companyKey,
        string financialYear,
        string reportName,
        DateTime fromDate,
        DateTime toDate,
        long minimumAuthorityAlterId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT SnapshotJson,AuthorityAlterId
            FROM TallyReportAuthority
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
              AND ReportName=$ReportName COLLATE NOCASE AND FromDate=$FromDate AND ToDate=$ToDate
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$ReportName", reportName.Trim());
        command.Parameters.AddWithValue("$FromDate", fromDate.Date.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$ToDate", toDate.Date.ToString("yyyy-MM-dd"));
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(1) < minimumAuthorityAlterId) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<TallyReportSnapshot>(DecompressPayload(reader.GetString(0)));
        }
        catch
        {
            return null;
        }
    }

    public int CountReportAuthorityAtAlterId(
        string companyKey, string financialYear, DateTime fromDate, DateTime toDate, long authorityAlterId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*) FROM TallyReportAuthority
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
              AND FromDate=$FromDate AND ToDate=$ToDate AND AuthorityAlterId >= $AlterId;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$FromDate", fromDate.Date.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$ToDate", toDate.Date.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$AlterId", authorityAlterId);
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    public TallyBankSyncState? GetBankSyncState(long clientId, string financialYear, string companyKey)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT ClientId,FinancialYear,CompanyKey,LastTallyChangeToken,LastVoucherCount,LastFyVoucherCount,LastAlterId,
                   LastBankInputToken,LastStockItemCount,LastStockAuthorityUtc,LastFullSyncUtc,LastIncrementalSyncUtc,LastStatus
            FROM TallyBankSyncState
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new TallyBankSyncState
        {
            ClientId = reader.GetInt64(0),
            FinancialYear = reader.GetString(1),
            CompanyKey = reader.GetString(2),
            LastTallyChangeToken = reader.GetString(3),
            LastVoucherCount = reader.GetInt32(4),
            LastFyVoucherCount = reader.GetInt32(5),
            LastAlterId = reader.GetInt64(6),
            LastBankInputToken = reader.GetString(7),
            LastStockItemCount = reader.GetInt32(8),
            LastStockAuthorityUtc = ParseDate(reader.GetString(9)),
            LastFullSyncUtc = ParseDate(reader.GetString(10)),
            LastIncrementalSyncUtc = ParseDate(reader.GetString(11)),
            LastStatus = reader.GetString(12)
        };
    }

    public void UpsertBankSyncState(TallyBankSyncState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO TallyBankSyncState
                (ClientId,FinancialYear,CompanyKey,LastTallyChangeToken,LastVoucherCount,LastFyVoucherCount,LastAlterId,
                 LastBankInputToken,LastStockItemCount,LastStockAuthorityUtc,LastFullSyncUtc,LastIncrementalSyncUtc,LastStatus)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$Token,$VoucherCount,$FyVoucherCount,$AlterId,$BankToken,$StockItemCount,$StockAuthorityUtc,$FullUtc,$IncrementalUtc,$Status)
                ON CONFLICT(ClientId,FinancialYear,CompanyKey) DO UPDATE SET
                    LastTallyChangeToken=excluded.LastTallyChangeToken,
                    LastVoucherCount=excluded.LastVoucherCount,
                    LastFyVoucherCount=CASE WHEN excluded.LastFyVoucherCount < 0 THEN TallyBankSyncState.LastFyVoucherCount ELSE excluded.LastFyVoucherCount END,
                    LastAlterId=excluded.LastAlterId,
                    LastBankInputToken=excluded.LastBankInputToken,
                    LastStockItemCount=CASE WHEN excluded.LastStockAuthorityUtc='' THEN TallyBankSyncState.LastStockItemCount ELSE excluded.LastStockItemCount END,
                    LastStockAuthorityUtc=CASE WHEN excluded.LastStockAuthorityUtc='' THEN TallyBankSyncState.LastStockAuthorityUtc ELSE excluded.LastStockAuthorityUtc END,
                    LastFullSyncUtc=excluded.LastFullSyncUtc,
                    LastIncrementalSyncUtc=excluded.LastIncrementalSyncUtc,
                    LastStatus=excluded.LastStatus;
                """;
            command.Parameters.AddWithValue("$ClientId", state.ClientId);
            command.Parameters.AddWithValue("$FinancialYear", state.FinancialYear.Trim());
            command.Parameters.AddWithValue("$CompanyKey", state.CompanyKey.Trim());
            command.Parameters.AddWithValue("$Token", state.LastTallyChangeToken.Trim());
            command.Parameters.AddWithValue("$VoucherCount", state.LastVoucherCount);
            command.Parameters.AddWithValue("$FyVoucherCount", state.LastFyVoucherCount);
            command.Parameters.AddWithValue("$AlterId", state.LastAlterId);
            command.Parameters.AddWithValue("$BankToken", state.LastBankInputToken.Trim());
            command.Parameters.AddWithValue("$StockItemCount", Math.Max(0, state.LastStockItemCount));
            command.Parameters.AddWithValue("$StockAuthorityUtc", state.LastStockAuthorityUtc == default ? string.Empty : state.LastStockAuthorityUtc.ToString("O"));
            command.Parameters.AddWithValue("$FullUtc", state.LastFullSyncUtc == default ? string.Empty : state.LastFullSyncUtc.ToString("O"));
            command.Parameters.AddWithValue("$IncrementalUtc", state.LastIncrementalSyncUtc == default ? string.Empty : state.LastIncrementalSyncUtc.ToString("O"));
            command.Parameters.AddWithValue("$Status", state.LastStatus.Trim());
            command.ExecuteNonQuery();
        });
    }

    // FIXED41: Bank/Inter-Bank workflows share this row for their input fingerprint,
    // but they must never advance or roll back the company-wide Tally authority fields.
    // This atomic narrow update leaves ALTERID, Master/Voucher counts and authority
    // timestamps exclusively owned by TallyLiveConnectionCoordinator.
    public void UpsertBankInputCheckpoint(
        long clientId,
        string financialYear,
        string companyKey,
        string bankInputToken,
        string status)
    {
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO TallyBankSyncState
                (ClientId,FinancialYear,CompanyKey,LastBankInputToken,LastStatus)
                VALUES ($ClientId,$FinancialYear,$CompanyKey,$BankToken,$Status)
                ON CONFLICT(ClientId,FinancialYear,CompanyKey) DO UPDATE SET
                    LastBankInputToken=excluded.LastBankInputToken,
                    LastStatus=excluded.LastStatus;
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$BankToken", bankInputToken.Trim());
            command.Parameters.AddWithValue("$Status", status.Trim());
            command.ExecuteNonQuery();
        });
    }

    public void DeleteConvertedBankStatementLinksForMasterIds(
        string companyKey,
        long clientId,
        string financialYear,
        IEnumerable<string> masterIds)
    {
        var ids = masterIds.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var id in ids)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                DELETE FROM TallyBankStatementLinks
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND TallyMasterId=$MasterId COLLATE NOCASE
                  AND TransferMatchId LIKE 'TALLYBTX|%';
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$MasterId", id);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        SqliteSchemaColumnCache.EnsureColumn(connection, table, column, definition);
    }

    public TallyClientLink? GetLinkForClient(long clientId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = LinkSelectSql + " WHERE l.ClientId = $ClientId LIMIT 1;";
        command.Parameters.AddWithValue("$ClientId", clientId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadLink(reader) : null;
    }

    public TallyClientLink? GetLinkByCompanyKey(string companyKey)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = LinkSelectSql + " WHERE l.CompanyKey = $CompanyKey LIMIT 1;";
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadLink(reader) : null;
    }

    public IReadOnlyList<TallyClientLink> GetAllLinks()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = LinkSelectSql + " ORDER BY c.ClientCode COLLATE NOCASE, l.CompanyName COLLATE NOCASE;";
        using var reader = command.ExecuteReader();
        var result = new List<TallyClientLink>();
        while (reader.Read())
        {
            result.Add(ReadLink(reader));
        }
        return result;
    }

    public TallyClientLink ConfirmLink(
        long clientId,
        TallyCompanyInfo company)
    {
        ArgumentNullException.ThrowIfNull(company);
        if (clientId <= 0)
        {
            throw new InvalidOperationException("Open a client before confirming a Tally company.");
        }
        if (string.IsNullOrWhiteSpace(company.CompanyKey))
        {
            throw new InvalidOperationException("The selected Tally company does not have a stable identity.");
        }

        // R4 R9: Accounting and Audit Tally ownership are independent. Accounting never
        // reads Audit links when confirming its own Tally company.

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var current = connection.CreateCommand())
        {
            current.Transaction = transaction;
            current.CommandText =
                """
                SELECT CompanyKey, CompanyName
                FROM TallyClientLinks
                WHERE ClientId = $ClientId
                LIMIT 1;
                """;
            current.Parameters.AddWithValue("$ClientId", clientId);
            using var currentReader = current.ExecuteReader();
            if (currentReader.Read())
            {
                var currentKey = currentReader.GetString(0);
                var currentName = currentReader.GetString(1);
                if (!currentKey.Equals(company.CompanyKey, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"This client is already linked to {currentName}. Unlink it before confirming another Tally company.");
                }
            }
        }

        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText =
                """
                SELECT l.ClientId, COALESCE(c.ClientCode, ''), COALESCE(c.ClientName, '')
                FROM TallyClientLinks l
                LEFT JOIN Clients c ON c.Id = l.ClientId
                WHERE l.CompanyKey = $CompanyKey
                  AND l.ClientId <> $ClientId
                LIMIT 1;
                """;
            check.Parameters.AddWithValue("$CompanyKey", company.CompanyKey.Trim());
            check.Parameters.AddWithValue("$ClientId", clientId);

            using var reader = check.ExecuteReader();
            if (reader.Read())
            {
                var code = reader.GetString(1);
                var name = reader.GetString(2);
                var linkedTo = string.Join(
                    " - ",
                    new[] { code, name }.Where(value => value.Length > 0));
                throw new InvalidOperationException(
                    linkedTo.Length > 0
                        ? $"This Tally company is already linked to {linkedTo}. Unlink it there before assigning it to another client."
                        : "This Tally company is already linked to another client.");
            }
        }

        var now = DateTime.UtcNow.ToString("O");
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO TallyClientLinks
                (
                    ClientId, CompanyKey, CompanyName, CompanyNumber, Gstin,
                    StateName, BooksFrom, StartingFrom, FinancialYear,
                    LinkedUtc, UpdatedUtc, LastSeenUtc, LastChangeToken,
                    GroupCount, LedgerCount, VoucherTypeCount, StockItemCount,
                    UnitCount, GodownCount, VoucherCount, LastSyncStatus, LastError
                )
                VALUES
                (
                    $ClientId, $CompanyKey, $CompanyName, $CompanyNumber, $Gstin,
                    $StateName, $BooksFrom, $StartingFrom, $FinancialYear,
                    $LinkedUtc, $UpdatedUtc, $LastSeenUtc, $LastChangeToken,
                    $GroupCount, $LedgerCount, $VoucherTypeCount, $StockItemCount,
                    $UnitCount, $GodownCount, $VoucherCount, 'Link confirmed. Synchronization pending.', ''
                )
                ON CONFLICT(ClientId)
                DO UPDATE SET
                    CompanyKey = excluded.CompanyKey,
                    CompanyName = excluded.CompanyName,
                    CompanyNumber = excluded.CompanyNumber,
                    Gstin = excluded.Gstin,
                    StateName = excluded.StateName,
                    BooksFrom = excluded.BooksFrom,
                    StartingFrom = excluded.StartingFrom,
                    FinancialYear = excluded.FinancialYear,
                    UpdatedUtc = excluded.UpdatedUtc,
                    LastSeenUtc = excluded.LastSeenUtc,
                    LastChangeToken = excluded.LastChangeToken,
                    GroupCount = excluded.GroupCount,
                    LedgerCount = excluded.LedgerCount,
                    VoucherTypeCount = excluded.VoucherTypeCount,
                    StockItemCount = excluded.StockItemCount,
                    UnitCount = excluded.UnitCount,
                    GodownCount = excluded.GodownCount,
                    VoucherCount = excluded.VoucherCount,
                    LastSyncStatus = excluded.LastSyncStatus,
                    LastError = '';
                """;
            AddCompanyParameters(command, clientId, company, now);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        // R4 R9: do not synchronize this Accounting link into any Audit client.
        return GetLinkForClient(clientId)
            ?? throw new InvalidOperationException("The Tally company link could not be saved.");
    }

    private void ValidateAuditOwnershipForAccountingClient(long clientId, string companyKey)
    {
        var key = (companyKey ?? string.Empty).Trim();
        if (key.Length == 0) return;
        try
        {
            using var connection = SqliteConnectionPolicy.OpenReadOnly(_auditConnectionString);

            using var tableProbe = connection.CreateCommand();
            tableProbe.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AuditClients' LIMIT 1;";
            if (tableProbe.ExecuteScalar() is null) return;

            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    """
                    SELECT ClientCode, ClientName, LinkedAccountingClientId
                    FROM AuditClients
                    WHERE IsArchived=0
                      AND LinkedTallyCompanyKey=$key COLLATE NOCASE;
                    """;
                command.Parameters.AddWithValue("$key", key);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var auditCode = reader.GetString(0);
                    var auditName = reader.GetString(1);
                    var linkedAccountingId = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2);
                    if (linkedAccountingId == clientId) continue;

                    var auditOwner = string.Join(" - ", new[] { auditCode, auditName }.Where(value => value.Length > 0));
                    throw new InvalidOperationException(
                        linkedAccountingId is null
                            ? $"This Tally company is reserved by Audit client {auditOwner}. Link that Audit client to this Accounting client before sharing the Tally authority."
                            : $"This Tally company is already owned by Audit client {auditOwner} and its different Accounting client. Unlink the conflicting relationship first.");
                }
            }

            // Fix110 R1: a linked Audit client is the same business authority, not a
            // second independent Tally link. Do not let Accounting switch to a different
            // CompanyKey while an explicitly related Audit client owns another one.
            using (var related = connection.CreateCommand())
            {
                related.CommandText =
                    """
                    SELECT ClientCode, ClientName, LinkedTallyCompanyName
                    FROM AuditClients
                    WHERE IsArchived=0
                      AND LinkedAccountingClientId=$clientId
                      AND LinkedTallyCompanyKey<>''
                      AND LinkedTallyCompanyKey<>$key COLLATE NOCASE
                    LIMIT 1;
                    """;
                related.Parameters.AddWithValue("$clientId", clientId);
                related.Parameters.AddWithValue("$key", key);
                using var reader = related.ExecuteReader();
                if (reader.Read())
                {
                    var auditCode = reader.GetString(0);
                    var auditName = reader.GetString(1);
                    var tallyName = reader.GetString(2);
                    var auditOwner = string.Join(" - ", new[] { auditCode, auditName }.Where(value => value.Length > 0));
                    throw new InvalidOperationException(
                        $"Linked Audit client {auditOwner} already owns Tally company {tallyName}. Unlink the shared Tally company before selecting a different Accounting company.");
                }
            }
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 1 or 14)
        {
            // An Audit workspace/database may not have been created on this installation yet.
            // Absence of Audit storage is not a reason to block an ordinary Accounting link.
        }
    }

    private void SynchronizeAuditLinksForAccountingClient(long clientId, TallyCompanyInfo company)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(company.CompanyKey)) return;
        try
        {
            using var connection = SqliteConnectionPolicy.OpenReadOnly(_auditConnectionString);
            using var probe = connection.CreateCommand();
            probe.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AuditClients' LIMIT 1;";
            if (probe.ExecuteScalar() is null) return;

            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE AuditClients
                SET LinkedTallyCompanyKey=$key,
                    LinkedTallyCompanyName=$name,
                    UpdatedUtc=$updated
                WHERE IsArchived=0
                  AND LinkedAccountingClientId=$clientId
                  AND (LinkedTallyCompanyKey='' OR LinkedTallyCompanyKey=$key COLLATE NOCASE);
                """;
            command.Parameters.AddWithValue("$key", company.CompanyKey.Trim());
            command.Parameters.AddWithValue("$name", company.Name.Trim());
            command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$clientId", clientId);
            command.ExecuteNonQuery();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 1 or 14)
        {
            // Audit storage is optional until the Audit workspace has been initialized.
        }
    }

    private void ClearAuditLinksForAccountingClient(long clientId, string companyKey)
    {
        if (clientId <= 0) return;
        try
        {
            using var connection = SqliteConnectionPolicy.OpenReadOnly(_auditConnectionString);
            using var probe = connection.CreateCommand();
            probe.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AuditClients' LIMIT 1;";
            if (probe.ExecuteScalar() is null) return;

            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE AuditClients
                SET LinkedTallyCompanyKey='',
                    LinkedTallyCompanyName='',
                    UpdatedUtc=$updated
                WHERE IsArchived=0
                  AND LinkedAccountingClientId=$clientId
                  AND ($key='' OR LinkedTallyCompanyKey=$key COLLATE NOCASE);
                """;
            command.Parameters.AddWithValue("$clientId", clientId);
            command.Parameters.AddWithValue("$key", (companyKey ?? string.Empty).Trim());
            command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 1 or 14)
        {
            // Audit storage is optional until the Audit workspace has been initialized.
        }
    }

    /// <summary>
    /// Unlink an Accounting Client/FY from exactly its confirmed Tally book and
    /// discard the OLD book's active AAH authority. This never connects to Tally,
    /// deletes a Tally company object, or deletes source Bank/GST/accounting rows.
    /// A relink starts with no old full-sync marker, so the existing coordinator
    /// must acquire a fresh Master/Voucher baseline before another write.
    /// </summary>
    public void UnlinkClientAndResetAuthority(long clientId, string financialYear, string expectedCompanyKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(expectedCompanyKey))
            throw new ArgumentException("Unlink requires the exact Accounting Client, FY and linked Tally company.");

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var fy = financialYear.Trim();
        var key = expectedCompanyKey.Trim();
        string oldName;
        using (var verify = connection.CreateCommand())
        {
            verify.Transaction = transaction;
            verify.CommandText =
                "SELECT CompanyKey,CompanyName FROM TallyClientLinks WHERE ClientId=$ClientId LIMIT 1;";
            verify.Parameters.AddWithValue("$ClientId", clientId);
            using var reader = verify.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("This client has no confirmed Tally link to unlink.");
            if (!reader.GetString(0).Equals(key, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The confirmed Tally link changed; unlink was cancelled.");
            oldName = reader.GetString(1).Trim();
        }
        using (var other = connection.CreateCommand())
        {
            other.Transaction = transaction;
            other.CommandText =
                "SELECT COUNT(*) FROM TallyClientLinks WHERE CompanyKey=$Key AND ClientId<>$ClientId;";
            other.Parameters.AddWithValue("$Key", key);
            other.Parameters.AddWithValue("$ClientId", clientId);
            if (Convert.ToInt32(other.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture) != 0)
                throw new InvalidOperationException("Another client owns this Tally book; shared authority cannot be purged.");
        }

        // AAH installs Banking/Master/Stock storage separately. Older databases
        // may not contain every optional table, so check each table before SQL.
        bool TableExists(string table)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$Name LIMIT 1;";
            command.Parameters.AddWithValue("$Name", table);
            return command.ExecuteScalar() is not null;
        }
        void Run(string table, string sql)
        {
            if (!TableExists(table)) return;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$Fy", fy);
            command.Parameters.AddWithValue("$Key", key);
            command.Parameters.AddWithValue("$Company", oldName);
            command.Parameters.AddWithValue("$Now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }

        // Unlink invalidates all previous vouchers' active ownership and
        // imported fingerprints for THIS destination, not an unrelated book.
        foreach (var table in new[] { "TallySourceBindings", "TallyObjectVersionHistory",
                 "TallyImportFingerprints", "TallyBankSyncState", "TallyBankStatementLinks",
                 "PendingTallyVoucherDeletes" })
            Run(table, $"DELETE FROM {table} WHERE ClientId=$ClientId AND FinancialYear=$Fy AND CompanyKey=$Key COLLATE NOCASE;");
        // Full live XML, voucher index and dashboard reports are company/FY
        // caches, never AAH accounting source. Re-fetch them after relink.
        foreach (var table in new[] { "TallyVoucherIndex", "TallyVoucherXmlAuthority", "TallyReportAuthority" })
            Run(table, $"DELETE FROM {table} WHERE CompanyKey=$Key COLLATE NOCASE AND FinancialYear=$Fy;");
        Run("BankTallyExportLinks",
            "DELETE FROM BankTallyExportLinks WHERE ClientId=$ClientId AND FinancialYear=$Fy AND CompanyKey=$Key COLLATE NOCASE;");
        // A pending duplicate delete from the detached company can NEVER be
        // carried into another Tally book, even when numeric MASTERIDs repeat.
        Run("BankPendingTallyDuplicateDeletes",
            "DELETE FROM BankPendingTallyDuplicateDeletes WHERE ClientId=$ClientId AND FinancialYear=$Fy;");
        // Clear only Tally-derived Bank transfer decisions. Original statement
        // rows and user-confirmed interbank matches remain unchanged.
        Run("BankTransactions",
            """
            UPDATE BankTransactions
            SET RecordStatus='Active',
                MappingStatus=CASE WHEN TRIM(LedgerName)<>'' THEN 'Mapped' ELSE 'Mapping Required' END,
                MatchId='',MatchedTransactionId=NULL
            WHERE ClientId=$ClientId AND FinancialYear=$Fy
              AND RecordStatus='Archived Tally Reconciled'
              AND (MatchId LIKE 'TALLYBTX|%' OR MatchId LIKE 'TALLYTRF|%');
            """);
        Run("BankTransferMatches",
            """
            DELETE FROM BankTransferMatches
            WHERE ClientId=$ClientId AND FinancialYear=$Fy
              AND (INSTR(UPPER(COALESCE(MatchOrigin,'')),'TALLY')>0
                   OR TRIM(COALESCE(TallyConversionId,''))<>''
                   OR MatchId LIKE 'TALLYTRF|%' OR MatchId LIKE 'TALLYBTX|%');
            """);
        Run("BankAccounts",
            """
            UPDATE BankAccounts
            SET TallyLedgerMasterId='',TallyLedgerGuid='',TallyLedgerAlterId=0,
                TallyLedgerVerifiedName=''
            WHERE ClientId=$ClientId AND FinancialYear=$Fy;
            """);
        // Existing user-approved accounting merges retain audit evidence but
        // can no longer auto-run against the old linked company.
        Run("PendingTallyMasterMerges",
            """
            UPDATE PendingTallyMasterMerges
            SET Status='Cancelled',LastError='Cancelled by explicit Tally unlink and authority reset',
                UpdatedUtc=$Now
            WHERE ClientId=$ClientId AND FinancialYear=$Fy AND CompanyKey=$Key COLLATE NOCASE
              AND Status IN ('Pending','Needs Action','Watching');
            """);
        // Preserve manual/local masters and user-edited records. Only rows
        // originating from the unlinked Tally book are purged. Edited rows
        // become local (unbound) AAH masters. The transaction fails closed if
        // legacy duplicate names prevent an unambiguous local conversion.
        if (oldName.Length > 0)
        {
            Run("Masters",
                """
                DELETE FROM Masters
                WHERE ClientId=$ClientId AND FinancialYear=$Fy
                  AND Company=$Company COLLATE NOCASE AND IsUserEdited=0
                  AND INSTR(UPPER(COALESCE(Source,'')),'TALLY')>0;
                """);
            Run("Masters",
                """
                UPDATE Masters
                SET TallyMasterId='',TallyGuid='',TallyAlterId=0,
                    Source='Manual',UpdatedUtc=$Now
                WHERE ClientId=$ClientId AND FinancialYear=$Fy
                  AND Company=$Company COLLATE NOCASE AND IsUserEdited=1
                  AND INSTR(UPPER(COALESCE(Source,'')),'TALLY')>0;
                """);
            // Exact external aliases are imported Tally metadata, not
            // user-maintained stock mapping rules; discard those from old
            // book while preserving local alias/mapping decisions.
            Run("StockItemAliases",
                """
                DELETE FROM StockItemAliases
                WHERE ClientId=$ClientId AND FinancialYear=$Fy
                  AND INSTR(UPPER(COALESCE(Source,'')),'TALLY')>0;
                """);
            // Stock IDs used by local invoices and durable Stock Item mappings
            // must survive unlink. Archive only untouched Tally-derived rows,
            // clear old Tally identity, and let the next real Master read
            // verify/reactivate by name and fresh destination MASTERID.
            Run("StockItems",
                """
                UPDATE StockItems
                SET TallyMasterId='',TallyGuid='',TallyAlterId=0,
                    IsArchived=CASE WHEN IsUserEdited=0 THEN 1 ELSE IsArchived END,
                    Source=CASE WHEN IsUserEdited=0 THEN 'Unlinked Tally' ELSE 'Manual' END,
                    UpdatedUtc=$Now
                WHERE ClientId=$ClientId AND FinancialYear=$Fy
                  AND Company=$Company COLLATE NOCASE
                  AND (INSTR(UPPER(COALESCE(Source,'')),'TALLY')>0
                       OR TRIM(COALESCE(TallyMasterId,''))<>'');
                """);
            foreach (var table in new[] { "StockUnits", "StockSimpleMasters" })
                Run(table, $"""
                    UPDATE {table}
                    SET IsArchived=CASE WHEN IsUserEdited=0 THEN 1 ELSE IsArchived END,
                        Source=CASE WHEN IsUserEdited=0 THEN 'Unlinked Tally' ELSE 'Manual' END,
                        UpdatedUtc=$Now
                    WHERE ClientId=$ClientId AND FinancialYear=$Fy
                      AND Company=$Company COLLATE NOCASE
                      AND INSTR(UPPER(COALESCE(Source,'')),'TALLY')>0;
                    """);
        }
        // Finally remove the link, atomically with all old ownership/cache
        // invalidation. Any SQL constraint/error rolls back the whole reset.
        Run("TallyClientLinks",
            "DELETE FROM TallyClientLinks WHERE ClientId=$ClientId AND CompanyKey=$Key COLLATE NOCASE;");
        transaction.Commit();
        // Independent Audit links and all real Tally company objects untouched.
    }

    [Obsolete("Use UnlinkClientAndResetAuthority to prevent stale Tally data after relink.")]
    public void UnlinkClient(long clientId) =>
        throw new InvalidOperationException("A Tally link must be unlinked with its verified Client/FY/company-scoped authority reset.");

    // Fix10: enrich only the existing confirmed link. Never re-link or reset
    // authority/history just because Tally reveals its physical company number.
    public bool SaveVerifiedLiveCompanyNumber(long clientId, string companyKey,
        string companyName, string numericCompanyNumber)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(companyKey) ||
            string.IsNullOrWhiteSpace(companyName) || string.IsNullOrWhiteSpace(numericCompanyNumber) ||
            !numericCompanyNumber.All(char.IsDigit)) return false;
        return SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE TallyClientLinks
                SET CompanyNumber=$number, UpdatedUtc=$updated
                WHERE ClientId=$clientId AND CompanyKey=$key COLLATE NOCASE
                  AND CompanyName=$name COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$number", numericCompanyNumber);
            command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$clientId", clientId);
            command.Parameters.AddWithValue("$key", companyKey);
            command.Parameters.AddWithValue("$name", companyName);
            return command.ExecuteNonQuery() == 1;
        });
    }

    public void UpdateCompanySeen(TallyCompanyInfo company)
    {
        var key = company.CompanyKey.Trim();
        var signature = string.Join("|",
            company.Name.Trim(), company.CompanyNumber.Trim(), company.Gstin.Trim(),
            company.StateName.Trim(), company.BooksFrom.Trim(), company.StartingFrom.Trim(),
            company.FinancialYear.Trim(), company.GroupCount, company.LedgerCount,
            company.VoucherTypeCount, company.StockItemCount, company.UnitCount,
            company.GodownCount, company.VoucherCount);
        var utcNow = DateTime.UtcNow;
        if (_recentCompanySeen.TryGetValue(key, out var prior) &&
            string.Equals(prior.Signature, signature, StringComparison.Ordinal) &&
            (utcNow - prior.WrittenUtc) < CompanySeenThrottleWindow)
            return;

        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET CompanyName = $CompanyName,
                    CompanyNumber = CASE WHEN length(trim($CompanyNumber)) > 0 THEN $CompanyNumber ELSE CompanyNumber END,
                    Gstin = $Gstin,
                    StateName = $StateName,
                    BooksFrom = $BooksFrom,
                    StartingFrom = $StartingFrom,
                    FinancialYear = $FinancialYear,
                    LastSeenUtc = $LastSeenUtc,
                    GroupCount = CASE WHEN $GroupCount > 0 THEN $GroupCount ELSE GroupCount END,
                    LedgerCount = CASE WHEN $LedgerCount > 0 THEN $LedgerCount ELSE LedgerCount END,
                    VoucherTypeCount = CASE WHEN $VoucherTypeCount > 0 THEN $VoucherTypeCount ELSE VoucherTypeCount END,
                    StockItemCount = CASE WHEN $StockItemCount > 0 THEN $StockItemCount ELSE StockItemCount END,
                    UnitCount = CASE WHEN $UnitCount > 0 THEN $UnitCount ELSE UnitCount END,
                    GodownCount = CASE WHEN $GodownCount > 0 THEN $GodownCount ELSE GodownCount END,
                    VoucherCount = CASE WHEN $VoucherCount > 0 THEN $VoucherCount ELSE VoucherCount END,
                    UpdatedUtc = $UpdatedUtc
                WHERE CompanyKey = $CompanyKey;
                """;
            var nowText = utcNow.ToString("O");
            command.Parameters.AddWithValue("$CompanyKey", key);
            command.Parameters.AddWithValue("$CompanyName", company.Name.Trim());
            command.Parameters.AddWithValue("$CompanyNumber", company.CompanyNumber.Trim());
            command.Parameters.AddWithValue("$Gstin", company.Gstin.Trim());
            command.Parameters.AddWithValue("$StateName", company.StateName.Trim());
            command.Parameters.AddWithValue("$BooksFrom", company.BooksFrom.Trim());
            command.Parameters.AddWithValue("$StartingFrom", company.StartingFrom.Trim());
            command.Parameters.AddWithValue("$FinancialYear", company.FinancialYear.Trim());
            command.Parameters.AddWithValue("$LastSeenUtc", nowText);
            command.Parameters.AddWithValue("$GroupCount", company.GroupCount);
            command.Parameters.AddWithValue("$LedgerCount", company.LedgerCount);
            command.Parameters.AddWithValue("$VoucherTypeCount", company.VoucherTypeCount);
            command.Parameters.AddWithValue("$StockItemCount", company.StockItemCount);
            command.Parameters.AddWithValue("$UnitCount", company.UnitCount);
            command.Parameters.AddWithValue("$GodownCount", company.GodownCount);
            command.Parameters.AddWithValue("$VoucherCount", company.VoucherCount);
            command.Parameters.AddWithValue("$UpdatedUtc", nowText);
            command.ExecuteNonQuery();
        });
        _recentCompanySeen[key] = (signature, utcNow);
    }

    public void UpdateSynchronization(
        long clientId,
        TallyCompanyInfo company,
        TallyMasterSyncResult masterResult,
        int voucherCount,
        int duplicateVoucherCount,
        int conflictingVoucherCount,
        string changeToken,
        string status,
        string error = "")
    {
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET LastMasterSyncUtc = $LastMasterSyncUtc,
                    LastReportRefreshUtc = $LastReportRefreshUtc,
                    LastChangeToken = $LastChangeToken,
                    GroupCount = $GroupCount,
                    LedgerCount = $LedgerCount,
                    VoucherTypeCount = $VoucherTypeCount,
                    StockItemCount = $StockItemCount,
                    UnitCount = $UnitCount,
                    GodownCount = $GodownCount,
                    VoucherCount = $VoucherCount,
                    MasterCount = $MasterCount,
                    DuplicateMasterCount = $DuplicateMasterCount,
                    ConflictingMasterCount = $ConflictingMasterCount,
                    DuplicateVoucherCount = $DuplicateVoucherCount,
                    ConflictingVoucherCount = $ConflictingVoucherCount,
                    LastSyncStatus = $LastSyncStatus,
                    LastError = $LastError,
                    UpdatedUtc = $UpdatedUtc
                WHERE ClientId = $ClientId
                  AND CompanyKey = $CompanyKey;
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$CompanyKey", company.CompanyKey.Trim());
            command.Parameters.AddWithValue("$LastMasterSyncUtc", now);
            command.Parameters.AddWithValue("$LastReportRefreshUtc", now);
            command.Parameters.AddWithValue("$LastChangeToken", changeToken.Trim());
            command.Parameters.AddWithValue("$GroupCount", masterResult.GroupCount);
            command.Parameters.AddWithValue("$LedgerCount", masterResult.LedgerCount);
            command.Parameters.AddWithValue("$VoucherTypeCount", masterResult.VoucherTypeCount);
            command.Parameters.AddWithValue("$StockItemCount", masterResult.StockItemCount);
            command.Parameters.AddWithValue("$UnitCount", masterResult.UnitCount);
            command.Parameters.AddWithValue("$GodownCount", masterResult.GodownCount);
            command.Parameters.AddWithValue("$VoucherCount", voucherCount);
            command.Parameters.AddWithValue("$MasterCount", masterResult.UniqueObjects);
            command.Parameters.AddWithValue("$DuplicateMasterCount", masterResult.DuplicateObjects);
            command.Parameters.AddWithValue("$ConflictingMasterCount", masterResult.ConflictingObjects);
            command.Parameters.AddWithValue("$DuplicateVoucherCount", duplicateVoucherCount);
            command.Parameters.AddWithValue("$ConflictingVoucherCount", conflictingVoucherCount);
            command.Parameters.AddWithValue("$LastSyncStatus", status.Trim());
            command.Parameters.AddWithValue("$LastError", error.Trim());
            command.Parameters.AddWithValue("$UpdatedUtc", now);
            command.ExecuteNonQuery();
        });
    }

    public void UpdateAuthorityCheckpoint(
        long clientId,
        TallyCompanyInfo company,
        TallyVoucherChangeMarker marker,
        string status,
        string error = "")
    {
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET LastSeenUtc=$Now, LastMasterSyncUtc=$Now, LastChangeToken=$Token,
                    GroupCount=CASE WHEN $GroupCount>0 THEN $GroupCount ELSE GroupCount END,
                    LedgerCount=CASE WHEN $LedgerCount>0 THEN $LedgerCount ELSE LedgerCount END,
                    VoucherTypeCount=CASE WHEN $VoucherTypeCount>0 THEN $VoucherTypeCount ELSE VoucherTypeCount END,
                    StockItemCount=CASE WHEN $StockItemCount>0 THEN $StockItemCount ELSE StockItemCount END,
                    UnitCount=CASE WHEN $UnitCount>0 THEN $UnitCount ELSE UnitCount END,
                    GodownCount=CASE WHEN $GodownCount>0 THEN $GodownCount ELSE GodownCount END,
                    VoucherCount=$VoucherCount, LastSyncStatus=$Status, LastError=$Error, UpdatedUtc=$Now
                WHERE ClientId=$ClientId AND CompanyKey=$CompanyKey;
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$Now", now);
            command.Parameters.AddWithValue("$Token", marker.Token.Trim());
            command.Parameters.AddWithValue("$GroupCount", marker.GroupCount);
            command.Parameters.AddWithValue("$LedgerCount", marker.LedgerCount);
            command.Parameters.AddWithValue("$VoucherTypeCount", marker.VoucherTypeCount);
            command.Parameters.AddWithValue("$StockItemCount", marker.StockItemCount);
            command.Parameters.AddWithValue("$UnitCount", marker.UnitCount);
            command.Parameters.AddWithValue("$GodownCount", marker.GodownCount);
            command.Parameters.AddWithValue("$VoucherCount", marker.VoucherCount);
            command.Parameters.AddWithValue("$Status", status.Trim());
            command.Parameters.AddWithValue("$Error", error.Trim());
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$CompanyKey", company.CompanyKey.Trim());
            command.ExecuteNonQuery();
        });
    }

    public void UpdateErp9CoreLiveStatus(
        long clientId,
        string companyKey,
        string status)
    {
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET LastSyncStatus = $LastSyncStatus,
                    LastError = '',
                    LastSeenUtc = $LastSeenUtc,
                    UpdatedUtc = $UpdatedUtc
                WHERE ClientId = $ClientId AND CompanyKey = $CompanyKey;
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$LastSyncStatus", status.Trim());
            command.Parameters.AddWithValue("$LastSeenUtc", now);
            command.Parameters.AddWithValue("$UpdatedUtc", now);
            command.ExecuteNonQuery();
        });
    }

    public void UpdateSyncError(
        long clientId,
        string companyKey,
        string error)
    {
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET LastSyncStatus = 'Synchronization failed.',
                    LastError = $LastError,
                    UpdatedUtc = $UpdatedUtc
                WHERE ClientId = $ClientId AND CompanyKey = $CompanyKey;
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$LastError", error.Trim());
            command.Parameters.AddWithValue("$UpdatedUtc", DateTime.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        });
    }

    public int ClearStaleSyncErrorWhenCurrent(
        long clientId,
        string companyKey,
        TallyVoucherChangeMarker marker,
        long alterId)
    {
        ArgumentNullException.ThrowIfNull(marker);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(companyKey)) return 0;

        return SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET LastSyncStatus = $Status,
                    LastError = '',
                    LastChangeToken = CASE WHEN TRIM($Token)<>'' THEN $Token ELSE LastChangeToken END,
                    GroupCount = CASE WHEN $GroupCount>0 THEN $GroupCount ELSE GroupCount END,
                    LedgerCount = CASE WHEN $LedgerCount>0 THEN $LedgerCount ELSE LedgerCount END,
                    VoucherTypeCount = CASE WHEN $VoucherTypeCount>0 THEN $VoucherTypeCount ELSE VoucherTypeCount END,
                    StockItemCount = CASE WHEN $StockItemCount>0 THEN $StockItemCount ELSE StockItemCount END,
                    UnitCount = CASE WHEN $UnitCount>0 THEN $UnitCount ELSE UnitCount END,
                    GodownCount = CASE WHEN $GodownCount>0 THEN $GodownCount ELSE GodownCount END,
                    VoucherCount = CASE WHEN $VoucherCount>=0 THEN $VoucherCount ELSE VoucherCount END,
                    LastMasterSyncUtc = CASE WHEN TRIM(COALESCE(LastMasterSyncUtc,''))='' THEN $Now ELSE LastMasterSyncUtc END,
                    UpdatedUtc = $Now
                WHERE ClientId = $ClientId AND CompanyKey = $CompanyKey
                  AND (TRIM(COALESCE(LastError,''))<>'' OR LastSyncStatus='Synchronization failed.');
                """;
            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$Status", $"Tally authority current at ALTERID {alterId:N0} (verified).");
            command.Parameters.AddWithValue("$Token", marker.Token.Trim());
            command.Parameters.AddWithValue("$GroupCount", marker.GroupCount);
            command.Parameters.AddWithValue("$LedgerCount", marker.LedgerCount);
            command.Parameters.AddWithValue("$VoucherTypeCount", marker.VoucherTypeCount);
            command.Parameters.AddWithValue("$StockItemCount", marker.StockItemCount);
            command.Parameters.AddWithValue("$UnitCount", marker.UnitCount);
            command.Parameters.AddWithValue("$GodownCount", marker.GodownCount);
            command.Parameters.AddWithValue("$VoucherCount", marker.VoucherCount);
            command.Parameters.AddWithValue("$Now", now);
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            return command.ExecuteNonQuery();
        });
    }

    public void SaveBankImportPeriod(
        long clientId,
        DateTime fromDate,
        DateTime toDate)
    {
        SqliteNonAccountingWriteTracker.RunNonAccountingWrite(_databasePath, () =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE TallyClientLinks
                SET BankImportFrom = $FromDate,
                    BankImportTo = $ToDate,
                    UpdatedUtc = $UpdatedUtc
                WHERE ClientId = $ClientId;
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$FromDate", fromDate.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$ToDate", toDate.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$UpdatedUtc", DateTime.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        });
    }

    public void ReplaceVoucherIndex(
        string companyKey,
        string financialYear,
        IReadOnlyCollection<TallyVoucherIndexRecord> records)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText =
                "DELETE FROM TallyVoucherIndex WHERE CompanyKey = $CompanyKey AND FinancialYear = $FinancialYear;";
            delete.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            delete.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            delete.ExecuteNonQuery();
        }

        foreach (var record in records)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO TallyVoucherIndex
                (
                    CompanyKey, FinancialYear, MasterId, AlterId, Guid, VoucherDate,
                    VoucherType, VoucherNumber, Reference, PartyLedger, DebitLedgers, CreditLedgers, Amount,
                    Narration, ContentHash, LastSeenUtc
                )
                VALUES
                (
                    $CompanyKey, $FinancialYear, $MasterId, $AlterId, $Guid, $VoucherDate,
                    $VoucherType, $VoucherNumber, $Reference, $PartyLedger, $DebitLedgers, $CreditLedgers, $Amount,
                    $Narration, $ContentHash, $LastSeenUtc
                );
                """;
            insert.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            insert.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            insert.Parameters.AddWithValue("$MasterId", record.MasterId.Trim());
            insert.Parameters.AddWithValue("$AlterId", record.AlterId.Trim());
            insert.Parameters.AddWithValue("$Guid", record.Guid.Trim());
            insert.Parameters.AddWithValue("$VoucherDate", record.VoucherDate?.ToString("yyyy-MM-dd") ?? string.Empty);
            insert.Parameters.AddWithValue("$VoucherType", record.VoucherType.Trim());
            insert.Parameters.AddWithValue("$VoucherNumber", record.VoucherNumber.Trim());
            insert.Parameters.AddWithValue("$Reference", record.Reference.Trim());
            insert.Parameters.AddWithValue("$PartyLedger", record.PartyLedger.Trim());
            insert.Parameters.AddWithValue("$DebitLedgers", record.DebitLedgers.Trim());
            insert.Parameters.AddWithValue("$CreditLedgers", record.CreditLedgers.Trim());
            insert.Parameters.AddWithValue("$Amount", (double)record.Amount);
            insert.Parameters.AddWithValue("$Narration", record.Narration.Trim());
            insert.Parameters.AddWithValue("$ContentHash", record.ContentHash.Trim());
            insert.Parameters.AddWithValue("$LastSeenUtc", (record.LastSeenUtc == default ? DateTime.UtcNow : record.LastSeenUtc).ToString("O"));
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// Refreshes only the selected live Tally date range. This is used immediately
    /// before/after voucher export so duplicate decisions are based on what exists in
    /// Tally now, without discarding the cached index for the rest of the FY.
    /// </summary>
    public void ReplaceVoucherIndexRange(
        string companyKey,
        string financialYear,
        DateTime fromDate,
        DateTime toDate,
        IReadOnlyCollection<TallyVoucherIndexRecord> records)
    {
        fromDate = fromDate.Date;
        toDate = toDate.Date;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText =
                """
                DELETE FROM TallyVoucherIndex
                WHERE CompanyKey = $CompanyKey
                  AND FinancialYear = $FinancialYear
                  AND VoucherDate >= $FromDate
                  AND VoucherDate <= $ToDate;
                """;
            delete.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            delete.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            delete.Parameters.AddWithValue("$FromDate", fromDate.ToString("yyyy-MM-dd"));
            delete.Parameters.AddWithValue("$ToDate", toDate.ToString("yyyy-MM-dd"));
            delete.ExecuteNonQuery();
        }

        foreach (var record in records)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO TallyVoucherIndex
                (
                    CompanyKey, FinancialYear, MasterId, AlterId, Guid, VoucherDate,
                    VoucherType, VoucherNumber, Reference, PartyLedger, DebitLedgers, CreditLedgers, Amount,
                    Narration, ContentHash, LastSeenUtc
                )
                VALUES
                (
                    $CompanyKey, $FinancialYear, $MasterId, $AlterId, $Guid, $VoucherDate,
                    $VoucherType, $VoucherNumber, $Reference, $PartyLedger, $DebitLedgers, $CreditLedgers, $Amount,
                    $Narration, $ContentHash, $LastSeenUtc
                );
                """;
            insert.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            insert.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            insert.Parameters.AddWithValue("$MasterId", record.MasterId.Trim());
            insert.Parameters.AddWithValue("$AlterId", record.AlterId.Trim());
            insert.Parameters.AddWithValue("$Guid", record.Guid.Trim());
            insert.Parameters.AddWithValue("$VoucherDate", record.VoucherDate?.ToString("yyyy-MM-dd") ?? string.Empty);
            insert.Parameters.AddWithValue("$VoucherType", record.VoucherType.Trim());
            insert.Parameters.AddWithValue("$VoucherNumber", record.VoucherNumber.Trim());
            insert.Parameters.AddWithValue("$Reference", record.Reference.Trim());
            insert.Parameters.AddWithValue("$PartyLedger", record.PartyLedger.Trim());
            insert.Parameters.AddWithValue("$DebitLedgers", record.DebitLedgers.Trim());
            insert.Parameters.AddWithValue("$CreditLedgers", record.CreditLedgers.Trim());
            insert.Parameters.AddWithValue("$Amount", (double)record.Amount);
            insert.Parameters.AddWithValue("$Narration", record.Narration.Trim());
            insert.Parameters.AddWithValue("$ContentHash", record.ContentHash.Trim());
            insert.Parameters.AddWithValue("$LastSeenUtc", (record.LastSeenUtc == default ? DateTime.UtcNow : record.LastSeenUtc).ToString("O"));
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// Applies only changed/new live Voucher rows to the durable index. Existing rows for
    /// the same MASTERID/GUID are replaced; untouched FY vouchers remain cached.
    /// </summary>
    public void UpsertVoucherIndexRecords(
        string companyKey,
        string financialYear,
        IReadOnlyCollection<TallyVoucherIndexRecord> records)
    {
        if (records.Count == 0) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var record in records)
        {
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText =
                    """
                    DELETE FROM TallyVoucherIndex
                    WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
                      AND (( $MasterId<>'' AND MasterId=$MasterId COLLATE NOCASE)
                           OR ($MasterId='' AND $Guid<>'' AND Guid=$Guid COLLATE NOCASE));
                    """;
                delete.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
                delete.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
                delete.Parameters.AddWithValue("$MasterId", record.MasterId.Trim());
                delete.Parameters.AddWithValue("$Guid", record.Guid.Trim());
                delete.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO TallyVoucherIndex
                (CompanyKey,FinancialYear,MasterId,AlterId,Guid,VoucherDate,VoucherType,VoucherNumber,Reference,PartyLedger,
                 DebitLedgers,CreditLedgers,Amount,Narration,ContentHash,LastSeenUtc)
                VALUES
                ($CompanyKey,$FinancialYear,$MasterId,$AlterId,$Guid,$VoucherDate,$VoucherType,$VoucherNumber,$Reference,$PartyLedger,
                 $DebitLedgers,$CreditLedgers,$Amount,$Narration,$ContentHash,$LastSeenUtc);
                """;
            insert.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            insert.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            insert.Parameters.AddWithValue("$MasterId", record.MasterId.Trim());
            insert.Parameters.AddWithValue("$AlterId", record.AlterId.Trim());
            insert.Parameters.AddWithValue("$Guid", record.Guid.Trim());
            insert.Parameters.AddWithValue("$VoucherDate", record.VoucherDate?.ToString("yyyy-MM-dd") ?? string.Empty);
            insert.Parameters.AddWithValue("$VoucherType", record.VoucherType.Trim());
            insert.Parameters.AddWithValue("$VoucherNumber", record.VoucherNumber.Trim());
            insert.Parameters.AddWithValue("$Reference", record.Reference.Trim());
            insert.Parameters.AddWithValue("$PartyLedger", record.PartyLedger.Trim());
            insert.Parameters.AddWithValue("$DebitLedgers", record.DebitLedgers.Trim());
            insert.Parameters.AddWithValue("$CreditLedgers", record.CreditLedgers.Trim());
            insert.Parameters.AddWithValue("$Amount", (double)record.Amount);
            insert.Parameters.AddWithValue("$Narration", record.Narration.Trim());
            insert.Parameters.AddWithValue("$ContentHash", record.ContentHash.Trim());
            insert.Parameters.AddWithValue("$LastSeenUtc", (record.LastSeenUtc == default ? DateTime.UtcNow : record.LastSeenUtc).ToString("O"));
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void DeleteVoucherIndexByMasterIds(
        string companyKey, string financialYear, IEnumerable<string> masterIds)
    {
        var ids = masterIds.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var masterId in ids)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM TallyVoucherIndex WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear AND MasterId=$MasterId COLLATE NOCASE;";
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$MasterId", masterId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void ReplaceVoucherXmlAuthority(
        string companyKey,
        string financialYear,
        IReadOnlyCollection<TallyVoucherXmlSnapshot> snapshots)
    {
        companyKey = companyKey.Trim();
        financialYear = financialYear.Trim();
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM TallyVoucherXmlAuthority WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear;";
            delete.Parameters.AddWithValue("$CompanyKey", companyKey);
            delete.Parameters.AddWithValue("$FinancialYear", financialYear);
            delete.ExecuteNonQuery();
        }
        UpsertVoucherXmlAuthorityCore(connection, transaction, companyKey, financialYear, snapshots);
        transaction.Commit();
    }

    public void UpsertVoucherXmlAuthority(
        string companyKey,
        string financialYear,
        IReadOnlyCollection<TallyVoucherXmlSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        UpsertVoucherXmlAuthorityCore(connection, transaction, companyKey.Trim(), financialYear.Trim(), snapshots);
        transaction.Commit();
    }

    private static void UpsertVoucherXmlAuthorityCore(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string companyKey,
        string financialYear,
        IReadOnlyCollection<TallyVoucherXmlSnapshot> snapshots)
    {
        var now = DateTime.UtcNow.ToString("O");
        foreach (var snapshot in snapshots)
        {
            var masterId = snapshot.MasterId.Trim();
            if (masterId.Length == 0 || string.IsNullOrWhiteSpace(snapshot.OriginalXml)) continue;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO TallyVoucherXmlAuthority
                (CompanyKey,FinancialYear,MasterId,AlterId,Guid,VoucherDate,VoucherType,OriginalXml,ContentHash,LastSeenUtc)
                VALUES
                ($CompanyKey,$FinancialYear,$MasterId,$AlterId,$Guid,$VoucherDate,$VoucherType,$OriginalXml,$ContentHash,$LastSeenUtc)
                ON CONFLICT(CompanyKey,FinancialYear,MasterId) DO UPDATE SET
                    AlterId=excluded.AlterId,
                    Guid=excluded.Guid,
                    VoucherDate=excluded.VoucherDate,
                    VoucherType=excluded.VoucherType,
                    OriginalXml=excluded.OriginalXml,
                    ContentHash=excluded.ContentHash,
                    LastSeenUtc=excluded.LastSeenUtc;
                """;
            command.Parameters.AddWithValue("$CompanyKey", companyKey);
            command.Parameters.AddWithValue("$FinancialYear", financialYear);
            command.Parameters.AddWithValue("$MasterId", masterId);
            command.Parameters.AddWithValue("$AlterId", snapshot.AlterId.Trim());
            command.Parameters.AddWithValue("$Guid", snapshot.Guid.Trim());
            command.Parameters.AddWithValue("$VoucherDate", snapshot.VoucherDate is DateTime d ? d.Date.ToString("yyyy-MM-dd") : string.Empty);
            command.Parameters.AddWithValue("$VoucherType", snapshot.VoucherType.Trim());
            command.Parameters.AddWithValue("$OriginalXml", CompressPayload(snapshot.OriginalXml));
            command.Parameters.AddWithValue("$ContentHash", ComputeXmlHash(snapshot.OriginalXml));
            command.Parameters.AddWithValue("$LastSeenUtc", now);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<TallyVoucherXmlSnapshot> GetVoucherXmlAuthorityByMasterIds(
        string companyKey,
        string financialYear,
        IEnumerable<string> masterIds)
    {
        var ids = masterIds.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return Array.Empty<TallyVoucherXmlSnapshot>();
        var result = new List<TallyVoucherXmlSnapshot>();
        using var connection = OpenConnection();
        foreach (var id in ids)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT MasterId,AlterId,Guid,VoucherDate,VoucherType,OriginalXml
                FROM TallyVoucherXmlAuthority
                WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear AND MasterId=$MasterId COLLATE NOCASE
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$MasterId", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) continue;
            result.Add(new TallyVoucherXmlSnapshot(
                reader.GetString(0),
                reader.GetString(2),
                reader.GetString(4),
                ParseDateNullable(reader.GetString(3)),
                DecompressPayload(reader.GetString(5)))
            {
                AlterId = reader.GetString(1)
            });
        }
        return result;
    }

    public int PropagateRenamedLedgersInVoucherAuthority(
        string companyKey,
        string financialYear,
        IReadOnlyDictionary<string, string> oldToNewLedgerNames)
    {
        if (string.IsNullOrWhiteSpace(companyKey) ||
            string.IsNullOrWhiteSpace(financialYear) ||
            oldToNewLedgerNames is null ||
            oldToNewLedgerNames.Count == 0)
            return 0;

        var renameByExact = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var renameByIdentity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in oldToNewLedgerNames)
        {
            var oldName = (pair.Key ?? string.Empty).Trim();
            var newName = (pair.Value ?? string.Empty).Trim();
            if (oldName.Length == 0 || newName.Length == 0 ||
                string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
                continue;
            renameByExact[oldName] = newName;
            var id = AccountingAutomationHub.Domain.Common.TallyMasterIdentity.Key(oldName);
            if (id.Length > 0 && !renameByIdentity.ContainsKey(id))
                renameByIdentity[id] = newName;
        }
        if (renameByExact.Count == 0) return 0;

        bool TryResolveRenamed(string? raw, out string replacement)
        {
            var trimmed = (raw ?? string.Empty).Trim();
            if (trimmed.Length > 0)
            {
                if (renameByExact.TryGetValue(trimmed, out replacement!))
                    return !string.Equals(trimmed, replacement, StringComparison.OrdinalIgnoreCase);
                var id = AccountingAutomationHub.Domain.Common.TallyMasterIdentity.Key(trimmed);
                if (id.Length > 0 && renameByIdentity.TryGetValue(id, out replacement!))
                    return !string.Equals(trimmed, replacement, StringComparison.OrdinalIgnoreCase);
            }
            replacement = string.Empty;
            return false;
        }

        string ReplacePipeList(string raw, out bool changed)
        {
            changed = false;
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            var parts = raw.Split('|');
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i].Trim();
                if (TryResolveRenamed(part, out var renamed))
                {
                    parts[i] = renamed;
                    changed = true;
                }
                else
                {
                    parts[i] = part;
                }
            }
            return changed ? string.Join(" | ", parts.Where(p => p.Length > 0)) : raw;
        }

        var updatedCount = 0;
        var now = DateTime.UtcNow.ToString("O");
        var key = companyKey.Trim();
        var fy = financialYear.Trim();

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        var xmlUpdates = new List<(string MasterId, string NewXml)>();
        using (var selectCmd = connection.CreateCommand())
        {
            selectCmd.Transaction = transaction;
            selectCmd.CommandText =
                """
                SELECT MasterId, OriginalXml
                FROM TallyVoucherXmlAuthority
                WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear;
                """;
            selectCmd.Parameters.AddWithValue("$CompanyKey", key);
            selectCmd.Parameters.AddWithValue("$FinancialYear", fy);
            using var reader = selectCmd.ExecuteReader();
            while (reader.Read())
            {
                var masterId = reader.GetString(0);
                var xml = DecompressPayload(reader.GetString(1));
                if (string.IsNullOrWhiteSpace(xml)) continue;

                // Fast string pre-filter before XML parse.
                var maybeMatches = false;
                foreach (var oldName in renameByExact.Keys)
                {
                    if (xml.Contains(oldName, StringComparison.OrdinalIgnoreCase))
                    {
                        maybeMatches = true;
                        break;
                    }
                }
                if (!maybeMatches) continue;

                try
                {
                    var sanitized = TallyXmlSanitizer.Sanitize(xml);
                    var doc = System.Xml.Linq.XDocument.Parse(sanitized, System.Xml.Linq.LoadOptions.None);
                    var docChanged = false;
                    foreach (var el in doc.Descendants())
                    {
                        var tag = el.Name.LocalName;
                        if (!tag.Equals("LEDGERNAME", StringComparison.OrdinalIgnoreCase) &&
                            !tag.Equals("PARTYLEDGERNAME", StringComparison.OrdinalIgnoreCase) &&
                            !tag.Equals("PARTYNAME", StringComparison.OrdinalIgnoreCase) &&
                            !tag.Equals("BASICBASEPARTYNAME", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (TryResolveRenamed(el.Value, out var renamed))
                        {
                            el.Value = renamed;
                            docChanged = true;
                        }
                    }
                    if (docChanged)
                        xmlUpdates.Add((masterId, doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)));
                }
                catch
                {
                    // Skip malformed voucher XML safely without aborting the batch.
                }
            }
        }

        foreach (var (masterId, newXml) in xmlUpdates)
        {
            using var updateCmd = connection.CreateCommand();
            updateCmd.Transaction = transaction;
            updateCmd.CommandText =
                """
                UPDATE TallyVoucherXmlAuthority
                SET OriginalXml=$OriginalXml,
                    ContentHash=$ContentHash,
                    LastSeenUtc=$LastSeenUtc
                WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear AND MasterId=$MasterId;
                """;
            updateCmd.Parameters.AddWithValue("$OriginalXml", CompressPayload(newXml));
            updateCmd.Parameters.AddWithValue("$ContentHash", ComputeXmlHash(newXml));
            updateCmd.Parameters.AddWithValue("$LastSeenUtc", now);
            updateCmd.Parameters.AddWithValue("$CompanyKey", key);
            updateCmd.Parameters.AddWithValue("$FinancialYear", fy);
            updateCmd.Parameters.AddWithValue("$MasterId", masterId);
            updatedCount += updateCmd.ExecuteNonQuery();
        }

        var indexUpdates = new List<(long Id, string Party, string Debit, string Credit)>();
        using (var selectIndex = connection.CreateCommand())
        {
            selectIndex.Transaction = transaction;
            selectIndex.CommandText =
                """
                SELECT Id, PartyLedger, DebitLedgers, CreditLedgers
                FROM TallyVoucherIndex
                WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear;
                """;
            selectIndex.Parameters.AddWithValue("$CompanyKey", key);
            selectIndex.Parameters.AddWithValue("$FinancialYear", fy);
            using var reader = selectIndex.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var party = reader.GetString(1);
                var debit = reader.GetString(2);
                var credit = reader.GetString(3);

                var rowChanged = false;
                if (TryResolveRenamed(party, out var renamedParty))
                {
                    party = renamedParty;
                    rowChanged = true;
                }
                var newDebit = ReplacePipeList(debit, out var debitChanged);
                var newCredit = ReplacePipeList(credit, out var creditChanged);
                if (rowChanged || debitChanged || creditChanged)
                    indexUpdates.Add((id, party, newDebit, newCredit));
            }
        }

        foreach (var (id, party, debit, credit) in indexUpdates)
        {
            using var updateIdx = connection.CreateCommand();
            updateIdx.Transaction = transaction;
            updateIdx.CommandText =
                """
                UPDATE TallyVoucherIndex
                SET PartyLedger=$Party,
                    DebitLedgers=$Debit,
                    CreditLedgers=$Credit,
                    LastSeenUtc=$LastSeenUtc
                WHERE Id=$Id;
                """;
            updateIdx.Parameters.AddWithValue("$Party", party);
            updateIdx.Parameters.AddWithValue("$Debit", debit);
            updateIdx.Parameters.AddWithValue("$Credit", credit);
            updateIdx.Parameters.AddWithValue("$LastSeenUtc", now);
            updateIdx.Parameters.AddWithValue("$Id", id);
            updateIdx.ExecuteNonQuery();
        }

        transaction.Commit();
        return updatedCount;
    }

    public IReadOnlyList<TallyVoucherXmlSnapshot> GetAllVoucherXmlAuthority(
        string companyKey,
        string financialYear)
    {
        if (string.IsNullOrWhiteSpace(companyKey) || string.IsNullOrWhiteSpace(financialYear))
            return Array.Empty<TallyVoucherXmlSnapshot>();
        var result = new List<TallyVoucherXmlSnapshot>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT MasterId,AlterId,Guid,VoucherDate,VoucherType,OriginalXml
            FROM TallyVoucherXmlAuthority
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
            ORDER BY VoucherDate,MasterId;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new TallyVoucherXmlSnapshot(
                reader.GetString(0),
                reader.GetString(2),
                reader.GetString(4),
                ParseDateNullable(reader.GetString(3)),
                DecompressPayload(reader.GetString(5)))
            {
                AlterId = reader.GetString(1)
            });
        }
        return result;
    }

    public bool HasCompleteVoucherXmlAuthority(string companyKey, string financialYear, int expectedVoucherCount = 0)
    {
        using var connection = OpenConnection();

        // FIXED40: an empty local Voucher index is not proof of completeness when Tally's
        // live marker says vouchers exist. The previous LEFT JOIN-only test returned true
        // vacuously for zero rows and could leave the prepared authority permanently empty.
        using (var countCommand = connection.CreateCommand())
        {
            countCommand.CommandText =
                "SELECT COUNT(*) FROM TallyVoucherIndex WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear AND TRIM(MasterId)<>'';";
            countCommand.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            countCommand.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            var indexCount = Convert.ToInt32(countCommand.ExecuteScalar() ?? 0);
            if (expectedVoucherCount > 0 && indexCount == 0) return false;
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM TallyVoucherIndex i
            LEFT JOIN TallyVoucherXmlAuthority x
              ON x.CompanyKey=i.CompanyKey COLLATE NOCASE
             AND x.FinancialYear=i.FinancialYear
             AND x.MasterId=i.MasterId COLLATE NOCASE
            WHERE i.CompanyKey=$CompanyKey
              AND i.FinancialYear=$FinancialYear
              AND TRIM(i.MasterId)<>''
              AND (x.MasterId IS NULL OR TRIM(x.OriginalXml)='');
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L) == 0L;
    }

    public int GetVoucherXmlAuthorityCount(string companyKey, string financialYear)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM TallyVoucherXmlAuthority WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear;";
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    public void DeleteVoucherXmlAuthorityByMasterIds(string companyKey, string financialYear, IEnumerable<string> masterIds)
    {
        var ids = masterIds.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var id in ids)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM TallyVoucherXmlAuthority WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear AND MasterId=$MasterId COLLATE NOCASE;";
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$MasterId", id);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static string ComputeXmlHash(string xml)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(xml));
        return Convert.ToHexString(bytes);
    }

    private static DateTime? ParseDateNullable(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParse(value, out var date)) return date;
        return null;
    }

    public IReadOnlyList<TallyVoucherIndexRecord> GetVoucherIndexRange(
        string companyKey,
        string financialYear,
        DateTime fromDate,
        DateTime toDate)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CompanyKey,FinancialYear,MasterId,AlterId,Guid,VoucherDate,VoucherType,VoucherNumber,Reference,
                   PartyLedger,DebitLedgers,CreditLedgers,Amount,Narration,ContentHash,LastSeenUtc
            FROM TallyVoucherIndex
            WHERE CompanyKey = $CompanyKey
              AND FinancialYear = $FinancialYear
              AND VoucherDate >= $FromDate
              AND VoucherDate <= $ToDate
            ORDER BY VoucherDate,VoucherType,VoucherNumber,Id;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$FromDate", fromDate.Date.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$ToDate", toDate.Date.ToString("yyyy-MM-dd"));

        using var reader = command.ExecuteReader();
        var result = new List<TallyVoucherIndexRecord>();
        while (reader.Read()) result.Add(ReadVoucher(reader));
        return result;
    }

    public TallyVoucherIndexRecord? FindVoucherByReference(
        string companyKey,
        string reference)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CompanyKey, FinancialYear, MasterId, AlterId, Guid, VoucherDate,
                   VoucherType, VoucherNumber, Reference, PartyLedger, DebitLedgers, CreditLedgers, Amount,
                   Narration, ContentHash, LastSeenUtc
            FROM TallyVoucherIndex
            WHERE CompanyKey = $CompanyKey
              AND Reference = $Reference COLLATE NOCASE
            ORDER BY Id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$Reference", reference.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadVoucher(reader) : null;
    }


    public IReadOnlyList<TallyVoucherIndexRecord> FindVoucherCandidates(
        string companyKey,
        string financialYear,
        DateTime voucherDate,
        string voucherType,
        string reference)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CompanyKey, FinancialYear, MasterId, AlterId, Guid, VoucherDate,
                   VoucherType, VoucherNumber, Reference, PartyLedger, DebitLedgers, CreditLedgers, Amount,
                   Narration, ContentHash, LastSeenUtc
            FROM TallyVoucherIndex
            WHERE CompanyKey = $CompanyKey
              AND FinancialYear = $FinancialYear
              AND VoucherDate = $VoucherDate
              AND VoucherType = $VoucherType COLLATE NOCASE
            ORDER BY Id DESC;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$VoucherDate", voucherDate.Date.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$VoucherType", voucherType.Trim());
        using var reader = command.ExecuteReader();
        var result = new List<TallyVoucherIndexRecord>();
        var wantedReference = NormalizeVoucherReference(reference);
        while (reader.Read())
        {
            var record = ReadVoucher(reader);
            if (NormalizeVoucherReference(record.Reference).Equals(wantedReference, StringComparison.OrdinalIgnoreCase))
                result.Add(record);
        }
        return result;
    }

    public IReadOnlyList<TallyVoucherIndexRecord> FindVoucherCandidatesByReference(
        string companyKey, string financialYear, string voucherType, string reference)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CompanyKey, FinancialYear, MasterId, AlterId, Guid, VoucherDate,
                   VoucherType, VoucherNumber, Reference, PartyLedger, DebitLedgers, CreditLedgers, Amount,
                   Narration, ContentHash, LastSeenUtc
            FROM TallyVoucherIndex
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
              AND VoucherType=$VoucherType COLLATE NOCASE
            ORDER BY VoucherDate,Id;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$VoucherType", voucherType.Trim());
        var wanted = NormalizeVoucherReference(reference);
        using var reader = command.ExecuteReader();
        var rows = new List<TallyVoucherIndexRecord>();
        while (reader.Read())
        {
            var row = ReadVoucher(reader);
            if (NormalizeVoucherReference(row.Reference).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                rows.Add(row);
        }
        return rows;
    }

    private static string NormalizeVoucherReference(string value) =>
        string.Join(" ", (value ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private IReadOnlyList<string> GetVoucherHashesByReference(
        string companyKey,
        string reference)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT ContentHash
            FROM TallyVoucherIndex
            WHERE CompanyKey = $CompanyKey
              AND Reference = $Reference COLLATE NOCASE
            ORDER BY Id DESC;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$Reference", reference.Trim());

        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            var hash = reader.GetString(0);
            if (hash.Length > 0 &&
                !result.Contains(hash, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(hash);
            }
        }
        return result;
    }

    public bool HasImportedContentFingerprint(
        long clientId,
        string financialYear,
        string companyKey,
        string entityType,
        string sourceKey,
        string contentHash)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT 1
            FROM TallyImportFingerprints
            WHERE ClientId = $ClientId
              AND FinancialYear = $FinancialYear
              AND CompanyKey = $CompanyKey
              AND EntityType = $EntityType
              AND SourceKey = $SourceKey COLLATE NOCASE
              AND ContentHash = $ContentHash COLLATE NOCASE
              AND Status = 'Imported' COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
        command.Parameters.AddWithValue("$ContentHash", contentHash.Trim());
        return command.ExecuteScalar() is not null;
    }

    public bool HasImportedSourceFingerprint(
        long clientId,
        string financialYear,
        string companyKey,
        string entityType,
        string sourceKey)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT 1
            FROM TallyImportFingerprints
            WHERE ClientId = $ClientId
              AND FinancialYear = $FinancialYear
              AND CompanyKey = $CompanyKey
              AND EntityType = $EntityType
              AND SourceKey = $SourceKey COLLATE NOCASE
              AND Status = 'Imported' COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
        return command.ExecuteScalar() is not null;
    }

    public TallyDuplicateDecision EvaluateImportFingerprint(
        long clientId,
        string financialYear,
        string companyKey,
        string entityType,
        string sourceKey,
        string contentHash)
    {
        var tallyHashes = entityType.Equals("Bank Voucher", StringComparison.OrdinalIgnoreCase)
            ? GetVoucherHashesByReference(companyKey, sourceKey)
            : [];

        if (tallyHashes.Count > 0)
        {
            var conflictingHash = tallyHashes.FirstOrDefault(hash =>
                !hash.Equals(contentHash, StringComparison.OrdinalIgnoreCase));
            var isConflict = conflictingHash is not null;
            return new TallyDuplicateDecision
            {
                Kind = isConflict
                    ? TallyDuplicateKind.Conflict
                    : TallyDuplicateKind.ExactDuplicate,
                SourceKey = sourceKey,
                ExistingHash = isConflict
                    ? conflictingHash!
                    : tallyHashes[0],
                IncomingHash = contentHash,
                Reason = isConflict
                    ? "The voucher reference already exists in Tally with different content."
                    : "The same voucher reference and content already exist in Tally."
            };
        }

        // Local fingerprint rows are an audit trail, not proof that a voucher still
        // exists in Tally. A voucher can be deleted/rolled back in Tally after an
        // earlier response was recorded. Only the freshly-refreshed live voucher
        // index above is allowed to block a new export as an exact duplicate/conflict.
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Status
            FROM TallyImportFingerprints
            WHERE ClientId = $ClientId
              AND FinancialYear = $FinancialYear
              AND CompanyKey = $CompanyKey
              AND EntityType = $EntityType
              AND SourceKey = $SourceKey COLLATE NOCASE
            ORDER BY Id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
        var priorStatus = command.ExecuteScalar()?.ToString()?.Trim() ?? string.Empty;

        return new TallyDuplicateDecision
        {
            Kind = TallyDuplicateKind.New,
            SourceKey = sourceKey,
            IncomingHash = contentHash,
            Reason = priorStatus.Length == 0
                ? "No matching voucher exists in the live Tally index."
                : $"No matching voucher exists in live Tally. Prior local status '{priorStatus}' is advisory only."
        };
    }

    public IReadOnlySet<string> GetImportedSourceKeys(
        long clientId,
        string financialYear,
        string companyKey,
        string entityType)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT DISTINCT SourceKey
            FROM TallyImportFingerprints
            WHERE ClientId = $ClientId
              AND FinancialYear = $FinancialYear
              AND CompanyKey = $CompanyKey
              AND EntityType = $EntityType
              AND Status = 'Imported' COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());

        using var reader = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var sourceKey = reader.GetString(0).Trim();
            if (sourceKey.Length > 0)
            {
                result.Add(sourceKey);
            }
        }
        return result;
    }

    /// <summary>
    /// Returns every SourceKey currently proved present in the linked Tally company for
    /// Dashboard export counts and month status tiles:
    /// 1) TallyImportFingerprints (Status = 'Imported'),
    /// 2) TallySourceBindings (State = 'Verified' with live TallyMasterId — covers vouchers
    ///    that already existed in Tally and were matched/verified without a fresh write), and
    /// 3) BankTallyExportLinks (for Bank Voucher with live TallyMasterId — covers Tally-split
    ///    bank vouchers verified directly against Tally).
    /// Any key whose binding is currently DeletedInTally/DeletedFromAah/Missing/Conflict
    /// (without an active Verified binding) is excluded so deleted vouchers honestly show pending.
    /// </summary>
    public IReadOnlySet<string> GetDashboardVerifiedOrImportedSourceKeys(
        long clientId,
        string financialYear,
        string companyKey,
        string entityType)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fy = (financialYear ?? string.Empty).Trim();
        var key = (companyKey ?? string.Empty).Trim();
        var type = (entityType ?? string.Empty).Trim();
        if (clientId <= 0 || fy.Length == 0 || key.Length == 0 || type.Length == 0)
            return result;

        using var connection = OpenConnection();

        void AddQueryKeys(string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$ClientId", clientId);
            cmd.Parameters.AddWithValue("$FinancialYear", fy);
            cmd.Parameters.AddWithValue("$CompanyKey", key);
            cmd.Parameters.AddWithValue("$EntityType", type);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var sk = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                if (sk.Length > 0) result.Add(sk);
            }
        }

        AddQueryKeys("""
            SELECT DISTINCT SourceKey
            FROM TallyImportFingerprints
            WHERE ClientId = $ClientId
              AND FinancialYear = $FinancialYear
              AND CompanyKey = $CompanyKey
              AND EntityType = $EntityType
              AND Status = 'Imported' COLLATE NOCASE;
            """);

        var verifiedBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT DISTINCT SourceKey
                FROM TallySourceBindings
                WHERE ClientId = $ClientId
                  AND FinancialYear = $FinancialYear
                  AND CompanyKey = $CompanyKey
                  AND EntityType = $EntityType
                  AND State = 'Verified' COLLATE NOCASE
                  AND TRIM(COALESCE(TallyMasterId, '')) <> '';
                """;
            cmd.Parameters.AddWithValue("$ClientId", clientId);
            cmd.Parameters.AddWithValue("$FinancialYear", fy);
            cmd.Parameters.AddWithValue("$CompanyKey", key);
            cmd.Parameters.AddWithValue("$EntityType", type);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var sk = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                if (sk.Length > 0)
                {
                    verifiedBindings.Add(sk);
                    result.Add(sk);
                }
            }
        }

        if (type.Equals("Bank Voucher", StringComparison.OrdinalIgnoreCase))
        {
            AddQueryKeys("""
                SELECT DISTINCT SourceKey
                FROM BankTallyExportLinks
                WHERE ClientId = $ClientId
                  AND FinancialYear = $FinancialYear
                  AND CompanyKey = $CompanyKey
                  AND TRIM(COALESCE(TallyMasterId, '')) <> '';
                """);
        }

        // If a voucher was explicitly marked deleted/missing/conflict in TallySourceBindings
        // and does not have an active Verified binding, do not count stale fingerprints as imported.
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT DISTINCT SourceKey
                FROM TallySourceBindings
                WHERE ClientId = $ClientId
                  AND FinancialYear = $FinancialYear
                  AND CompanyKey = $CompanyKey
                  AND EntityType = $EntityType
                  AND State IN ('DeletedInTally', 'DeletedFromAah', 'Missing', 'Conflict') COLLATE NOCASE;
                """;
            cmd.Parameters.AddWithValue("$ClientId", clientId);
            cmd.Parameters.AddWithValue("$FinancialYear", fy);
            cmd.Parameters.AddWithValue("$CompanyKey", key);
            cmd.Parameters.AddWithValue("$EntityType", type);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var sk = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                if (sk.Length > 0 && !verifiedBindings.Contains(sk))
                    result.Remove(sk);
            }
        }

        return result;
    }

    public (string MasterId, string Guid, string LastContentHash, string State)? GetSourceBinding(
        long clientId, string financialYear, string companyKey, string entityType, string sourceAnchor)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return null;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT TallyMasterId,TallyGuid,LastContentHash,State
            FROM TallySourceBindings
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
              AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2).Trim(), reader.GetString(3).Trim())
            : null;
    }

    // Fix85: classify missing previously-bound Voucher MASTERIDs against one complete
    // fresh active-FY authority BEFORE any module is allowed to reinterpret the source
    // as a CREATE. A small/stable set of missing identities is resolved per source as
    // external Tally deletion vs exact replacement. A widespread identity loss is a
    // company-generation/rebuild recovery condition and may rebind exact live Vouchers,
    // but it is never automatic permission to CREATE. Legacy Fix68 StaleMissingLive
    // rows are upgraded to the same fail-closed RebindRequired state.
    public (int Bound, int Missing, int MissingCandidates, int RebindRequired, int Conflicts, bool GenerationRecovery)
        ReconcileMissingVoucherBindingAuthority(
            long clientId, string financialYear, string companyKey, IEnumerable<string> liveMasterIds)
    {
        var live = (liveMasterIds ?? Array.Empty<string>())
            .Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        // Old Fix68 rows already lost the MASTERID, so their absence can no longer be
        // safely distinguished from a restore/rebuild. Keep them recoverable by exact
        // live identity only and permanently remove their former CREATE permission.
        using (var legacy = connection.CreateCommand())
        {
            legacy.Transaction = transaction;
            legacy.CommandText =
                """
                UPDATE TallySourceBindings
                SET State='RebindRequired',
                    LastResponse='Fix85 upgraded legacy StaleMissingLive to fail-closed RebindRequired; exact live MASTERID recovery is allowed, automatic CREATE is forbidden.',
                    UpdatedUtc=$Utc
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND State='StaleMissingLive' COLLATE NOCASE;
                """;
            legacy.Parameters.AddWithValue("$ClientId", clientId);
            legacy.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            legacy.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            legacy.Parameters.AddWithValue("$Utc", DateTime.UtcNow.ToString("O"));
            legacy.ExecuteNonQuery();
        }

        var rows = new List<(string Anchor, string SourceKey, string MasterId, string State, string PendingVersion)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText =
                """
                SELECT SourceAnchor,SourceKey,TallyMasterId,State,PendingVersion
                FROM TallySourceBindings
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND TRIM(TallyMasterId)<>''
                  AND State COLLATE NOCASE NOT IN ('DeletedInTally','ExternalDeleteConflict','DeletedFromAah');
                """;
            read.Parameters.AddWithValue("$ClientId", clientId);
            read.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            read.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((
                    reader.GetString(0).Trim(),
                    reader.GetString(1).Trim(),
                    reader.GetString(2).Trim(),
                    reader.GetString(3).Trim(),
                    reader.IsDBNull(4) ? string.Empty : reader.GetString(4)));
            }
        }

        var bound = rows.Count;
        var missingRows = rows.Where(row => !live.Contains(row.MasterId)).ToArray();
        var missing = missingRows.Length;
        if (missing == 0)
        {
            transaction.Commit();
            return (bound, 0, 0, 0, 0, false);
        }

        var survivors = bound - missing;
        // Deliberately conservative. This signal never authorizes CREATE; it only keeps
        // a widespread identity reset in exact-rebind recovery instead of mislabelling
        // hundreds of rows as individual user deletions.
        var generationRecovery = bound >= 20 && missing >= 10 &&
                                 missing * 100 >= bound * 35 &&
                                 survivors * 100 <= bound * 65;
        var candidateCount = 0;
        var rebindCount = 0;
        var conflictCount = 0;
        var now = DateTime.UtcNow.ToString("O");

        foreach (var row in missingRows)
        {
            if (row.State.Equals("DeletedInTally", StringComparison.OrdinalIgnoreCase) ||
                row.State.Equals("ExternalDeleteConflict", StringComparison.OrdinalIgnoreCase) ||
                row.State.Equals("DeletedFromAah", StringComparison.OrdinalIgnoreCase) ||
                row.State.Equals("BankMigrationReconciliation", StringComparison.OrdinalIgnoreCase))
                continue;

            var hasPendingAahChange = row.PendingVersion.Length > 0 ||
                                      row.State.Equals("ModifyPending", StringComparison.OrdinalIgnoreCase) ||
                                      row.State.Equals("AcceptedAwaitingVerification", StringComparison.OrdinalIgnoreCase) ||
                                      row.State.Equals("CreatePending", StringComparison.OrdinalIgnoreCase);
            var nextState = hasPendingAahChange
                ? "ExternalDeleteConflict"
                : generationRecovery ? "RebindRequired" : "MissingLiveCandidate";
            var response = hasPendingAahChange
                ? $"Fresh FY authority no longer contains bound Voucher MASTERID {row.MasterId}, but AAH also has an unverified/pending desired version. External deletion and local change conflict; CREATE/ALTER are both blocked."
                : generationRecovery
                    ? $"Fresh FY authority no longer contains bound Voucher MASTERID {row.MasterId} during widespread identity loss. Company-generation recovery requires exact live rebind; automatic CREATE is forbidden."
                    : $"Fresh FY authority no longer contains bound Voucher MASTERID {row.MasterId}. Resolve an exact replacement first; if none exists, adopt this as DeletedInTally. Automatic CREATE is forbidden.";

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE TallySourceBindings
                SET State=$State,LastResponse=$Response,UpdatedUtc=$Utc
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND SourceAnchor=$SourceAnchor COLLATE NOCASE AND TallyMasterId=$MasterId COLLATE NOCASE;
                """;
            update.Parameters.AddWithValue("$ClientId", clientId);
            update.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            update.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            update.Parameters.AddWithValue("$SourceAnchor", row.Anchor);
            update.Parameters.AddWithValue("$MasterId", row.MasterId);
            update.Parameters.AddWithValue("$State", nextState);
            update.Parameters.AddWithValue("$Response", response);
            update.Parameters.AddWithValue("$Utc", now);
            update.ExecuteNonQuery();

            if (nextState == "MissingLiveCandidate") candidateCount++;
            else if (nextState == "RebindRequired") rebindCount++;
            else conflictCount++;
        }

        transaction.Commit();
        return (bound, missing, candidateCount, rebindCount, conflictCount, generationRecovery);
    }

    // R37: client/FY Tally Recovery Center. Surface only previously-bound AAH Voucher
    // sources whose current Tally identity is missing or under deletion/rebind review.
    // This is read-only authority; no row returned here is recreated automatically.
    public IReadOnlyList<TallyVoucherRecoveryCandidate> GetVoucherRecoveryCandidates(
        long clientId, string financialYear, string companyKey)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT B.EntityType,B.SourceAnchor,B.SourceKey,
                   COALESCE(NULLIF(TRIM(B.TallyMasterId),''),(
                       SELECT H.TallyMasterId FROM TallyObjectVersionHistory H
                       WHERE H.ClientId=B.ClientId AND H.FinancialYear=B.FinancialYear AND H.CompanyKey=B.CompanyKey
                         AND H.EntityType=B.EntityType AND H.SourceAnchor=B.SourceAnchor COLLATE NOCASE
                         AND TRIM(H.TallyMasterId)<>''
                       ORDER BY H.Id DESC LIMIT 1
                   ),''),
                   B.State,B.LastVerifiedVersion,B.LastResponse,B.UpdatedUtc
            FROM TallySourceBindings B
            WHERE B.ClientId=$ClientId AND B.FinancialYear=$FinancialYear AND B.CompanyKey=$CompanyKey
              AND B.State COLLATE NOCASE IN
                  ('MissingLiveCandidate','DeletedInTally','ExternalDeleteConflict','RebindRequired','RestoreRequested')
            ORDER BY B.UpdatedUtc DESC, B.EntityType COLLATE NOCASE, B.SourceKey COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        var rows = new List<TallyVoucherRecoveryCandidate>();
        while (reader.Read())
        {
            var version = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
            var dateText = ReadRecoveryVersionField(version, "DATE");
            DateTime? voucherDate = DateTime.TryParseExact(
                dateText, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
                ? parsedDate.Date : null;
            var amountText = ReadRecoveryVersionField(version, "AMT");
            if (amountText.Length == 0) amountText = ReadRecoveryVersionField(version, "AMOUNT");
            _ = decimal.TryParse(amountText, NumberStyles.Number | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var amount);
            var updatedText = reader.IsDBNull(7) ? string.Empty : reader.GetString(7);
            _ = DateTime.TryParse(updatedText, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var updatedUtc);
            rows.Add(new TallyVoucherRecoveryCandidate
            {
                EntityType = reader.GetString(0).Trim(),
                SourceAnchor = reader.GetString(1).Trim(),
                SourceKey = reader.GetString(2).Trim(),
                PreviousMasterId = reader.GetString(3).Trim(),
                State = reader.GetString(4).Trim(),
                VerifiedVersion = version,
                LastResponse = reader.IsDBNull(6) ? string.Empty : reader.GetString(6).Trim(),
                UpdatedUtc = updatedUtc,
                VoucherDate = voucherDate,
                VoucherType = ReadRecoveryVersionField(version, "TYPE"),
                Reference = ReadRecoveryVersionField(version, "REF"),
                Amount = Math.Abs(amount),
                Narration = ReadRecoveryVersionField(version, "NARR")
            });
        }
        return rows;
    }

    // R38 explicit generation-recovery review. RebindRequired still cannot flow directly
    // into CREATE. The caller must first perform a fresh full-FY Tally authority refresh and
    // obtain explicit user approval. This method preserves the previous MASTERID/version in
    // audit history and only promotes the reviewed row to DeletedInTally. The existing R37
    // RestoreRequested barrier and live duplicate/rebind classifier remain authoritative.
    public bool ConfirmRebindRequiredAsDeletedForExplicitRestore(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string reason)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return false;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");
        string sourceKey;
        string masterId;
        string contentHash;
        string verifiedVersion;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText =
                """
                SELECT SourceKey,TallyMasterId,LastContentHash,LastVerifiedVersion,PendingVersion,State
                FROM TallySourceBindings
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                LIMIT 1;
                """;
            read.Parameters.AddWithValue("$ClientId", clientId);
            read.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            read.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            read.Parameters.AddWithValue("$EntityType", entityType.Trim());
            read.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            using var reader = read.ExecuteReader();
            if (!reader.Read()) return false;
            sourceKey = reader.GetString(0).Trim();
            masterId = reader.GetString(1).Trim();
            contentHash = reader.GetString(2).Trim();
            verifiedVersion = reader.GetString(3);
            var pendingVersion = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
            var currentState = reader.GetString(5).Trim();
            if (!currentState.Equals("RebindRequired", StringComparison.OrdinalIgnoreCase) ||
                masterId.Length == 0 || verifiedVersion.Length == 0 || pendingVersion.Length > 0)
                return false;
        }

        var response = string.IsNullOrWhiteSpace(reason)
            ? $"User explicitly reviewed missing prior MASTERID {masterId} after fresh full-FY authority and requested duplicate-safe recovery."
            : reason.Trim();
        using (var history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText =
                """
                INSERT INTO TallyObjectVersionHistory
                (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,PreviousContentHash,PreviousVersion,DesiredContentHash,DesiredVersion,Operation,Status,Response,CreatedUtc,VerifiedUtc)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$PreviousHash,$PreviousVersion,'','',
                 'EXPLICIT_REBIND_REVIEW','DeletedInTally',$Response,$Utc,'');
                """;
            history.Parameters.AddWithValue("$ClientId", clientId);
            history.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            history.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            history.Parameters.AddWithValue("$EntityType", entityType.Trim());
            history.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            history.Parameters.AddWithValue("$SourceKey", sourceKey);
            history.Parameters.AddWithValue("$MasterId", masterId);
            history.Parameters.AddWithValue("$PreviousHash", contentHash);
            history.Parameters.AddWithValue("$PreviousVersion", verifiedVersion);
            history.Parameters.AddWithValue("$Response", response);
            history.Parameters.AddWithValue("$Utc", now);
            history.ExecuteNonQuery();
        }
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE TallySourceBindings
                SET State='DeletedInTally',LastResponse=$Response,UpdatedUtc=$Utc
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                  AND TallyMasterId=$MasterId COLLATE NOCASE AND State='RebindRequired' COLLATE NOCASE
                  AND COALESCE(PendingVersion,'')='';
                """;
            update.Parameters.AddWithValue("$ClientId", clientId);
            update.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            update.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            update.Parameters.AddWithValue("$EntityType", entityType.Trim());
            update.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            update.Parameters.AddWithValue("$MasterId", masterId);
            update.Parameters.AddWithValue("$Response", response);
            update.Parameters.AddWithValue("$Utc", now);
            if (update.ExecuteNonQuery() != 1) return false;
        }
        transaction.Commit();
        return true;
    }

    // R37 explicit permission barrier. Only a stable isolated missing/deleted Voucher can
    // be moved to RestoreRequested. The old MASTERID/version are copied to history first and
    // then cleared so the existing full-authority duplicate classifier can either rebind an
    // exact replacement or CREATE one new Voucher. RebindRequired and conflict states remain blocked.
    public bool RequestVoucherRestoreToTally(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string expectedState, string reason,
        bool allowExplicitReviewedLocalChanges = false)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return false;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");
        string sourceKey;
        string oldMasterId;
        string previousHash;
        string previousVersion;
        string pendingHash;
        string pendingVersion;
        string state;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText =
                """
                SELECT SourceKey,TallyMasterId,LastContentHash,LastVerifiedVersion,State,PendingVersion,PendingContentHash
                FROM TallySourceBindings
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                LIMIT 1;
                """;
            read.Parameters.AddWithValue("$ClientId", clientId);
            read.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            read.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            read.Parameters.AddWithValue("$EntityType", entityType.Trim());
            read.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            using var reader = read.ExecuteReader();
            if (!reader.Read()) return false;
            sourceKey = reader.GetString(0).Trim();
            oldMasterId = reader.GetString(1).Trim();
            previousHash = reader.GetString(2).Trim();
            previousVersion = reader.GetString(3);
            state = reader.GetString(4).Trim();
            pendingVersion = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
            pendingHash = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
            if (previousVersion.Length == 0 || oldMasterId.Length == 0)
                return false;
            // A user-approved ExternalDeleteConflict can be restored only after the
            // Tally page proved a complete fresh current-FY authority and confirmed
            // the old MASTERID is still absent. Its pending AAH edit is saved to
            // durable history rather than silently lost when staging the new CREATE.
            if (state.Equals("ExternalDeleteConflict", StringComparison.OrdinalIgnoreCase) &&
                !allowExplicitReviewedLocalChanges)
                return false;
            if (pendingVersion.Length > 0 && !state.Equals("ExternalDeleteConflict", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!state.Equals(expectedState?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                (state is not "DeletedInTally" and not "MissingLiveCandidate" and not "ExternalDeleteConflict"))
                return false;
        }

        var response = string.IsNullOrWhiteSpace(reason)
            ? $"User explicitly requested Restore-to-Tally for missing Voucher MASTERID {oldMasterId}."
            : reason.Trim();
        using (var history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText =
                """
                INSERT INTO TallyObjectVersionHistory
                (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,PreviousContentHash,PreviousVersion,DesiredContentHash,DesiredVersion,Operation,Status,Response,CreatedUtc,VerifiedUtc)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$PreviousHash,$PreviousVersion,$PendingHash,$PendingVersion,
                 'RESTORE_REQUEST','RestoreRequested',$Response,$Utc,'');
                """;
            history.Parameters.AddWithValue("$ClientId", clientId);
            history.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            history.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            history.Parameters.AddWithValue("$EntityType", entityType.Trim());
            history.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            history.Parameters.AddWithValue("$SourceKey", sourceKey);
            history.Parameters.AddWithValue("$MasterId", oldMasterId);
            history.Parameters.AddWithValue("$PreviousHash", previousHash);
            history.Parameters.AddWithValue("$PreviousVersion", previousVersion);
            history.Parameters.AddWithValue("$PendingHash", pendingHash);
            history.Parameters.AddWithValue("$PendingVersion", pendingVersion);
            history.Parameters.AddWithValue("$Response", response);
            history.Parameters.AddWithValue("$Utc", now);
            history.ExecuteNonQuery();
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE TallySourceBindings
                SET TallyMasterId='',TallyGuid='',PendingContentHash='',PendingVersion='',
                    State='RestoreRequested',LastResponse=$Response,UpdatedUtc=$Utc
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                  AND TallyMasterId=$MasterId COLLATE NOCASE AND State=$ExpectedState COLLATE NOCASE;
                """;
            update.Parameters.AddWithValue("$ClientId", clientId);
            update.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            update.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            update.Parameters.AddWithValue("$EntityType", entityType.Trim());
            update.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            update.Parameters.AddWithValue("$MasterId", oldMasterId);
            update.Parameters.AddWithValue("$ExpectedState", state);
            update.Parameters.AddWithValue("$Response", response);
            update.Parameters.AddWithValue("$Utc", now);
            if (update.ExecuteNonQuery() != 1) return false;
        }
        transaction.Commit();
        return true;
    }

    // Fix20: Auto Recreate OFF cannot inherit an unsubmitted RestoreRequested
    // permission from an earlier interrupted automatic export. Only the exact
    // AUTO_RECREATE-owned pending state is reversible. This leaves explicit manual
    // Restore-to-Tally reviews, accepted writes, and all Tally data untouched.
    // Call under the existing serialized Tally export gate after fresh FY authority.
    public int CancelQueuedAutoRecreateRequests(
        long clientId, string financialYear, string companyKey)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var rows = new List<(string EntityType, string Anchor, string Response, string MasterId)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText =
                """
                SELECT B.EntityType,B.SourceAnchor,B.LastResponse,
                       COALESCE((
                           SELECT H.TallyMasterId FROM TallyObjectVersionHistory H
                           WHERE H.ClientId=B.ClientId AND H.FinancialYear=B.FinancialYear
                             AND H.CompanyKey=B.CompanyKey AND H.EntityType=B.EntityType
                             AND H.SourceAnchor=B.SourceAnchor COLLATE NOCASE
                             AND H.Operation='RESTORE_REQUEST' AND H.Status='RestoreRequested'
                             AND H.Response LIKE 'AUTO_RECREATE:%'
                             AND TRIM(H.TallyMasterId)<>''
                           ORDER BY H.Id DESC LIMIT 1
                       ),'')
                FROM TallySourceBindings B
                WHERE B.ClientId=$ClientId AND B.FinancialYear=$FinancialYear
                  AND B.CompanyKey=$CompanyKey AND B.State='RestoreRequested' COLLATE NOCASE
                  AND B.LastResponse LIKE 'AUTO_RECREATE:%';
                """;
            read.Parameters.AddWithValue("$ClientId", clientId);
            read.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            read.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var oldMasterId = reader.GetString(3).Trim();
                if (oldMasterId.Length > 0)
                    rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), oldMasterId));
            }
        }
        var count = 0;
        foreach (var row in rows)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE TallySourceBindings
                SET TallyMasterId=$OldMasterId,State='DeletedInTally',
                    LastResponse='AUTO_RECREATE_CANCELLED: disabled before verified send; original MASTERID retained for reconciliation.',
                    UpdatedUtc=$Utc
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                  AND State='RestoreRequested' COLLATE NOCASE
                  AND LastResponse=$PreviousResponse AND COALESCE(PendingVersion,'')='';
                """;
            update.Parameters.AddWithValue("$OldMasterId", row.MasterId);
            update.Parameters.AddWithValue("$Utc", DateTime.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$ClientId", clientId);
            update.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            update.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            update.Parameters.AddWithValue("$EntityType", row.EntityType);
            update.Parameters.AddWithValue("$SourceAnchor", row.Anchor);
            update.Parameters.AddWithValue("$PreviousResponse", row.Response);
            count += update.ExecuteNonQuery();
        }
        transaction.Commit();
        return count;
    }

    private static string ReadRecoveryVersionField(string version, string key)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(key)) return string.Empty;
        var prefix = key.Trim() + "=";
        foreach (var part in version.Split(new[] { ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return part[prefix.Length..].Trim();
        }
        return string.Empty;
    }

    // Fix85 source-level resolution after strict current authority found no exact
    // replacement for one missing previously-verified MASTERID. Preserve the old
    // MASTERID/version as audit evidence, clear no AAH source data, and make the state
    // permanently non-CREATE until a separate explicit Restore-to-Tally action exists.
    public bool MarkSourceBindingDeletedInTally(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string expectedMasterId, string response)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor) || string.IsNullOrWhiteSpace(expectedMasterId)) return false;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");
        string sourceKey = string.Empty;
        string previousHash = string.Empty;
        string previousVersion = string.Empty;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText =
                """
                SELECT SourceKey,LastContentHash,LastVerifiedVersion,PendingVersion,State
                FROM TallySourceBindings
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                  AND TallyMasterId=$MasterId COLLATE NOCASE LIMIT 1;
                """;
            read.Parameters.AddWithValue("$ClientId", clientId);
            read.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            read.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            read.Parameters.AddWithValue("$EntityType", entityType.Trim());
            read.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            read.Parameters.AddWithValue("$MasterId", expectedMasterId.Trim());
            using var reader = read.ExecuteReader();
            if (!reader.Read()) return false;
            sourceKey = reader.GetString(0).Trim();
            previousHash = reader.GetString(1).Trim();
            previousVersion = reader.GetString(2);
            var pendingVersion = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            var state = reader.GetString(4).Trim();
            if (pendingVersion.Length > 0 ||
                state.Equals("ModifyPending", StringComparison.OrdinalIgnoreCase) ||
                state.Equals("AcceptedAwaitingVerification", StringComparison.OrdinalIgnoreCase) ||
                state.Equals("CreatePending", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE TallySourceBindings
                SET PendingContentHash='',PendingVersion='',State='DeletedInTally',
                    LastResponse=$Response,UpdatedUtc=$Utc
                WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                  AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                  AND TallyMasterId=$MasterId COLLATE NOCASE;
                """;
            update.Parameters.AddWithValue("$ClientId", clientId);
            update.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            update.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            update.Parameters.AddWithValue("$EntityType", entityType.Trim());
            update.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            update.Parameters.AddWithValue("$MasterId", expectedMasterId.Trim());
            update.Parameters.AddWithValue("$Response", response.Trim());
            update.Parameters.AddWithValue("$Utc", now);
            if (update.ExecuteNonQuery() == 0) return false;
        }

        using (var history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText =
                """
                INSERT INTO TallyObjectVersionHistory
                (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,PreviousContentHash,PreviousVersion,DesiredContentHash,DesiredVersion,Operation,Status,Response,CreatedUtc,VerifiedUtc)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$PreviousHash,$PreviousVersion,'','',
                 'EXTERNAL_DELETE','DeletedInTally',$Response,$Utc,$Utc);
                """;
            history.Parameters.AddWithValue("$ClientId", clientId);
            history.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            history.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            history.Parameters.AddWithValue("$EntityType", entityType.Trim());
            history.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            history.Parameters.AddWithValue("$SourceKey", sourceKey);
            history.Parameters.AddWithValue("$MasterId", expectedMasterId.Trim());
            history.Parameters.AddWithValue("$PreviousHash", previousHash);
            history.Parameters.AddWithValue("$PreviousVersion", previousVersion);
            history.Parameters.AddWithValue("$Response", response.Trim());
            history.Parameters.AddWithValue("$Utc", now);
            history.ExecuteNonQuery();
        }

        transaction.Commit();
        return true;
    }

    /// <summary>
    /// Read-only status of the ORIGINAL durable consolidated Tally source bindings.
    /// This is destination import progress, NOT an accounting source count and
    /// never authorizes CREATE/ALTER/DELETE or changes the synchronized voucher
    /// authority. A Tally CREATED acknowledgement without full DR/CR readback
    /// must remain visibly separate from Verified.
    /// </summary>
    /// <summary>
    /// One read-only query for the existing consolidated voucher ownership
    /// states, scoped to the exact linked destination Client/FY/CompanyKey.
    /// This is presentation authority ONLY. It cannot classify a voucher as
    /// safe to CREATE, ALTER, DELETE or retry.
    /// </summary>
    public IReadOnlyDictionary<string, (string State, string LastVerifiedHash)> ReadConsolidatedVoucherStates(
        long clientId, string financialYear, string companyKey)
    {
        var rows = new Dictionary<string, (string State, string LastVerifiedHash)>(StringComparer.OrdinalIgnoreCase);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey)) return rows;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT SourceAnchor, State, LastContentHash
            FROM TallySourceBindings
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear
              AND CompanyKey=$CompanyKey COLLATE NOCASE
              AND EntityType='Consolidated Voucher' COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var anchor = reader.GetString(0).Trim();
            if (anchor.Length > 0)
                rows[anchor] = (reader.GetString(1).Trim(),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2).Trim());
        }
        return rows;
    }

    public (int Verified, int AwaitingVerification, int HeldForReview) ReadConsolidatedVoucherProgress(
        long clientId, string financialYear, string companyKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey)) return (0, 0, 0);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT State, COUNT(*)
            FROM TallySourceBindings
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear
              AND CompanyKey=$CompanyKey COLLATE NOCASE
              AND EntityType='Consolidated Voucher' COLLATE NOCASE
            GROUP BY State;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        var verified = 0;
        var awaiting = 0;
        var held = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var state = reader.GetString(0);
            var count = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
            if (state.Equals("Verified", StringComparison.OrdinalIgnoreCase))
                verified += count;
            else if (state.Equals("AcceptedAwaitingVerification", StringComparison.OrdinalIgnoreCase))
                awaiting += count;
            else held += count; // Includes CreatePending and unknown/error states.
        }
        return (verified, awaiting, held);
    }

    /// <summary>
    /// Read-only destination MASTERID ownership guard. A recovered first-unbound
    /// consolidated source must not claim a Tally voucher already owned by
    /// another AAH source, Client/FY or module, including pending/deleted states.
    /// This query does NOT create or change a source binding.
    /// </summary>
    public bool IsTallyMasterIdClaimedByAnotherSource(
        long clientId, string financialYear, string companyKey,
        string entityType, string sourceAnchor, string masterId)
    {
        if (string.IsNullOrWhiteSpace(masterId) ||
            string.IsNullOrWhiteSpace(companyKey) ||
            string.IsNullOrWhiteSpace(sourceAnchor))
            return true; // Missing identity is never proof of an unbound target.
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT 1 FROM TallySourceBindings
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
              AND TallyMasterId=$MasterId COLLATE NOCASE
              AND NOT (ClientId=$ClientId AND EntityType=$EntityType
                       AND SourceAnchor=$SourceAnchor COLLATE NOCASE)
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$MasterId", masterId.Trim());
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
        return command.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Identify the exact other saved AAH ownership claims behind a blocked
    /// consolidated manual ALTER. Diagnostic/read-only ONLY: never reassign,
    /// clear or ignore a disputed destination MASTERID.
    /// </summary>
    public IReadOnlyList<(long ClientId, string EntityType, string SourceAnchor, string State)>
        ReadTallyMasterIdCompetingClaims(
            long clientId, string financialYear, string companyKey,
            string entityType, string sourceAnchor, string masterId)
    {
        if (string.IsNullOrWhiteSpace(masterId) ||
            string.IsNullOrWhiteSpace(companyKey) ||
            string.IsNullOrWhiteSpace(sourceAnchor))
            return [];
        var claims = new List<(long ClientId, string EntityType, string SourceAnchor, string State)>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT ClientId, EntityType, SourceAnchor, State
            FROM TallySourceBindings
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear
              AND TallyMasterId=$MasterId COLLATE NOCASE
              AND NOT (ClientId=$ClientId AND EntityType=$EntityType
                       AND SourceAnchor=$SourceAnchor COLLATE NOCASE)
            ORDER BY ClientId, EntityType, SourceAnchor
            LIMIT 6;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$MasterId", masterId.Trim());
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
        using var reader = command.ExecuteReader();
        while (reader.Read())
            claims.Add((
                reader.GetInt64(0), reader.GetString(1).Trim(),
                reader.GetString(2).Trim(), reader.GetString(3).Trim()));
        return claims;
    }

    public TallySourceBindingVersionState? GetSourceBindingVersionState(
        long clientId, string financialYear, string companyKey, string entityType, string sourceAnchor)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return null;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT TallyMasterId,TallyGuid,LastContentHash,PendingContentHash,State,
                   LastVerifiedVersion,PendingVersion,LastVerifiedAlterId,LastVerifiedUtc
            FROM TallySourceBindings
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
              AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var verifiedUtc = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);
        return new TallySourceBindingVersionState
        {
            MasterId = reader.GetString(0).Trim(),
            Guid = reader.GetString(1).Trim(),
            VerifiedContentHash = reader.GetString(2).Trim(),
            PendingContentHash = reader.GetString(3).Trim(),
            State = reader.GetString(4).Trim(),
            VerifiedVersion = reader.GetString(5),
            PendingVersion = reader.GetString(6),
            LastVerifiedAlterId = reader.IsDBNull(7) ? 0 : Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture),
            LastVerifiedUtc = DateTime.TryParse(verifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTime.MinValue
        };
    }

    public void StageSourceBindingChange(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string sourceKey, string masterId, string guid,
        string desiredContentHash, string desiredVersion, string operation, string state, string response)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return;
        var prior = GetSourceBindingVersionState(clientId, financialYear, companyKey, entityType, sourceAnchor);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO TallySourceBindings
                (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,TallyGuid,LastContentHash,PendingContentHash,LastVerifiedVersion,PendingVersion,LastVerifiedAlterId,LastVerifiedUtc,State,LastResponse,UpdatedUtc)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$Guid,'',$DesiredHash,'',$DesiredVersion,0,'',$State,$Response,$Now)
                ON CONFLICT(ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor) DO UPDATE SET
                  SourceKey=excluded.SourceKey,
                  TallyMasterId=CASE WHEN excluded.TallyMasterId<>'' THEN excluded.TallyMasterId ELSE TallySourceBindings.TallyMasterId END,
                  TallyGuid=CASE WHEN excluded.TallyGuid<>'' THEN excluded.TallyGuid ELSE TallySourceBindings.TallyGuid END,
                  PendingContentHash=excluded.PendingContentHash,
                  PendingVersion=excluded.PendingVersion,
                  State=excluded.State,
                  LastResponse=excluded.LastResponse,
                  UpdatedUtc=excluded.UpdatedUtc;
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$EntityType", entityType.Trim());
            command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            command.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
            command.Parameters.AddWithValue("$MasterId", masterId?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$Guid", guid?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$DesiredHash", desiredContentHash?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$DesiredVersion", desiredVersion ?? string.Empty);
            command.Parameters.AddWithValue("$State", state?.Trim() ?? "Pending");
            command.Parameters.AddWithValue("$Response", response?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$Now", now);
            command.ExecuteNonQuery();
        }
        using (var history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText =
                """
                INSERT INTO TallyObjectVersionHistory
                (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,PreviousContentHash,PreviousVersion,DesiredContentHash,DesiredVersion,Operation,Status,Response,CreatedUtc,VerifiedUtc)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$PreviousHash,$PreviousVersion,$DesiredHash,$DesiredVersion,$Operation,$State,$Response,$Now,'');
                """;
            history.Parameters.AddWithValue("$ClientId", clientId);
            history.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            history.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            history.Parameters.AddWithValue("$EntityType", entityType.Trim());
            history.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            history.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
            history.Parameters.AddWithValue("$MasterId", masterId?.Trim() ?? prior?.MasterId ?? string.Empty);
            history.Parameters.AddWithValue("$PreviousHash", prior?.VerifiedContentHash ?? string.Empty);
            history.Parameters.AddWithValue("$PreviousVersion", prior?.VerifiedVersion ?? string.Empty);
            history.Parameters.AddWithValue("$DesiredHash", desiredContentHash?.Trim() ?? string.Empty);
            history.Parameters.AddWithValue("$DesiredVersion", desiredVersion ?? string.Empty);
            history.Parameters.AddWithValue("$Operation", operation?.Trim() ?? string.Empty);
            history.Parameters.AddWithValue("$State", state?.Trim() ?? "Pending");
            history.Parameters.AddWithValue("$Response", response?.Trim() ?? string.Empty);
            history.Parameters.AddWithValue("$Now", now);
            history.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void ConfirmSourceBindingVersion(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string sourceKey, string masterId, string guid,
        string verifiedContentHash, string verifiedVersion, long verifiedAlterId, string response,
        bool? createdByAah = null)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO TallySourceBindings
                (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,TallyGuid,LastContentHash,PendingContentHash,LastVerifiedVersion,PendingVersion,LastVerifiedAlterId,LastVerifiedUtc,State,LastResponse,CreatedByAah,UpdatedUtc)
                VALUES
                ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$Guid,$Hash,'',$Version,'',$AlterId,$Now,'Verified',$Response,CASE WHEN $CreatedByAah=1 THEN 1 ELSE 0 END,$Now)
                ON CONFLICT(ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor) DO UPDATE SET
                  SourceKey=excluded.SourceKey,TallyMasterId=excluded.TallyMasterId,TallyGuid=excluded.TallyGuid,
                  LastContentHash=excluded.LastContentHash,PendingContentHash='',LastVerifiedVersion=excluded.LastVerifiedVersion,PendingVersion='',
                  LastVerifiedAlterId=excluded.LastVerifiedAlterId,LastVerifiedUtc=excluded.LastVerifiedUtc,
                  State='Verified',LastResponse=excluded.LastResponse,
                  CreatedByAah=CASE WHEN $CreatedByAah=1 THEN 1 ELSE TallySourceBindings.CreatedByAah END,
                  UpdatedUtc=excluded.UpdatedUtc;
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$EntityType", entityType.Trim());
            command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            command.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
            command.Parameters.AddWithValue("$MasterId", masterId?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$Guid", guid?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$Hash", verifiedContentHash?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$Version", verifiedVersion ?? string.Empty);
            command.Parameters.AddWithValue("$AlterId", verifiedAlterId);
            command.Parameters.AddWithValue("$Now", now);
            command.Parameters.AddWithValue("$Response", response?.Trim() ?? string.Empty);
            command.Parameters.AddWithValue("$CreatedByAah", createdByAah == true ? 1 : 0);
            command.ExecuteNonQuery();
        }
        using (var history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText =
                """
                UPDATE TallyObjectVersionHistory
                SET TallyMasterId=$MasterId,Status='Verified',Response=$Response,VerifiedUtc=$Now
                WHERE Id=(
                    SELECT Id FROM TallyObjectVersionHistory
                    WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
                      AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE
                      AND DesiredContentHash=$Hash AND DesiredVersion=$Version
                    ORDER BY Id DESC LIMIT 1
                );
                """;
            history.Parameters.AddWithValue("$MasterId", masterId?.Trim() ?? string.Empty);
            history.Parameters.AddWithValue("$Response", response?.Trim() ?? string.Empty);
            history.Parameters.AddWithValue("$Now", now);
            history.Parameters.AddWithValue("$ClientId", clientId);
            history.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            history.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            history.Parameters.AddWithValue("$EntityType", entityType.Trim());
            history.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
            history.Parameters.AddWithValue("$Hash", verifiedContentHash?.Trim() ?? string.Empty);
            history.Parameters.AddWithValue("$Version", verifiedVersion ?? string.Empty);
            history.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // Fix68: a source binding is durable evidence, but its Tally identity belongs to
    // the live Tally company generation. When one complete fresh FY authority proves
    // that the bound Voucher MASTERID no longer exists, release only the stale Tally
    // identity so the same source can be reclassified against current live Vouchers.
    // This is the recovery path for a restored/rebuilt Tally company; it never deletes
    // the AAH source key or its audit history.
    public void ClearSourceBindingTallyIdentity(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string state, string response)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE TallySourceBindings
            SET TallyMasterId='',
                TallyGuid='',
                State=$State,
                LastResponse=$Response,
                UpdatedUtc=$UpdatedUtc
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
              AND EntityType=$EntityType AND SourceAnchor=$SourceAnchor COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
        command.Parameters.AddWithValue("$State", state.Trim());
        command.Parameters.AddWithValue("$Response", response.Trim());
        command.Parameters.AddWithValue("$UpdatedUtc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void UpsertSourceBinding(
        long clientId, string financialYear, string companyKey, string entityType,
        string sourceAnchor, string sourceKey, string masterId, string guid,
        string contentHash, string state, string response)
    {
        if (string.IsNullOrWhiteSpace(sourceAnchor)) return;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO TallySourceBindings
            (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,TallyGuid,LastContentHash,PendingContentHash,LastVerifiedUtc,State,LastResponse,UpdatedUtc)
            VALUES
            ($ClientId,$FinancialYear,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$Guid,
             CASE WHEN $State='Verified' COLLATE NOCASE THEN $ContentHash ELSE '' END,
             CASE WHEN $State='Verified' COLLATE NOCASE THEN '' ELSE $ContentHash END,
             CASE WHEN $State='Verified' COLLATE NOCASE THEN $UpdatedUtc ELSE '' END,
             $State,$Response,$UpdatedUtc)
            ON CONFLICT(ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor)
            DO UPDATE SET SourceKey=excluded.SourceKey,
                          TallyMasterId=CASE WHEN excluded.TallyMasterId<>'' THEN excluded.TallyMasterId ELSE TallySourceBindings.TallyMasterId END,
                          TallyGuid=CASE WHEN excluded.TallyGuid<>'' THEN excluded.TallyGuid ELSE TallySourceBindings.TallyGuid END,
                          LastContentHash=CASE WHEN excluded.State='Verified' COLLATE NOCASE THEN excluded.LastContentHash ELSE TallySourceBindings.LastContentHash END,
                          PendingContentHash=CASE WHEN excluded.State='Verified' COLLATE NOCASE THEN '' ELSE excluded.PendingContentHash END,
                          LastVerifiedUtc=CASE WHEN excluded.State='Verified' COLLATE NOCASE THEN excluded.UpdatedUtc ELSE TallySourceBindings.LastVerifiedUtc END,
                          State=excluded.State,
                          LastResponse=excluded.LastResponse,
                          UpdatedUtc=excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$EntityType", entityType.Trim());
        command.Parameters.AddWithValue("$SourceAnchor", sourceAnchor.Trim());
        command.Parameters.AddWithValue("$SourceKey", sourceKey.Trim());
        command.Parameters.AddWithValue("$MasterId", masterId.Trim());
        command.Parameters.AddWithValue("$Guid", guid.Trim());
        command.Parameters.AddWithValue("$ContentHash", contentHash.Trim());
        command.Parameters.AddWithValue("$State", state.Trim());
        command.Parameters.AddWithValue("$Response", response.Trim());
        command.Parameters.AddWithValue("$UpdatedUtc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlySet<string> GetAllBoundVoucherMasterIds(
        long clientId,
        string financialYear,
        string companyKey)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(companyKey))
            return ids;

        using var connection = OpenConnection();
        var fy = financialYear.Trim();
        var cKey = companyKey.Trim();

        if (AuthorityTableExists(connection, "TallySourceBindings"))
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText =
                """
                SELECT DISTINCT TRIM(TallyMasterId)
                FROM TallySourceBindings
                WHERE FinancialYear=$Fy AND CompanyKey=$CompanyKey COLLATE NOCASE
                  AND TRIM(TallyMasterId)<>''
                  AND State COLLATE NOCASE NOT IN ('DeletedFromAah');
                """;
            cmd.Parameters.AddWithValue("$Fy", fy);
            cmd.Parameters.AddWithValue("$CompanyKey", cKey);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0).Trim();
                if (id.Length > 0) ids.Add(id);
            }
        }

        if (AuthorityTableExists(connection, "BankTallyExportLinks"))
        {
            using var bankCmd = connection.CreateCommand();
            bankCmd.CommandText =
                """
                SELECT DISTINCT TRIM(TallyMasterId)
                FROM BankTallyExportLinks
                WHERE ClientId=$ClientId AND FinancialYear=$Fy
                  AND CompanyKey=$CompanyKey COLLATE NOCASE
                  AND TRIM(TallyMasterId)<>'';
                """;
            bankCmd.Parameters.AddWithValue("$ClientId", clientId);
            bankCmd.Parameters.AddWithValue("$Fy", fy);
            bankCmd.Parameters.AddWithValue("$CompanyKey", cKey);
            using var reader = bankCmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0).Trim();
                if (id.Length > 0) ids.Add(id);
            }
        }

        return ids;
    }

    public TallyVoucherIndexRecord? FindVoucherByMasterId(string companyKey, string financialYear, string masterId)
    {
        if (string.IsNullOrWhiteSpace(masterId)) return null;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT CompanyKey, FinancialYear, MasterId, AlterId, Guid, VoucherDate,
                   VoucherType, VoucherNumber, Reference, PartyLedger, DebitLedgers, CreditLedgers, Amount,
                   Narration, ContentHash, LastSeenUtc
            FROM TallyVoucherIndex
            WHERE CompanyKey=$CompanyKey AND FinancialYear=$FinancialYear AND MasterId=$MasterId COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$MasterId", masterId.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadVoucher(reader) : null;
    }

    public bool IsMasterIdExclusivelyCreatedByAah(
        long clientId,
        string financialYear,
        string companyKey,
        string masterId)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey) || string.IsNullOrWhiteSpace(masterId))
            return false;

        using var connection = OpenConnection();
        return IsMasterIdExclusivelyCreatedByAah(
            connection, null, clientId, financialYear.Trim(), companyKey.Trim(), masterId.Trim());
    }

    public bool IsMasterIdOwnedByAnyActiveAahRecord(
        long clientId,
        string financialYear,
        string companyKey,
        string masterId)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey) || string.IsNullOrWhiteSpace(masterId))
            return false;

        using var connection = OpenConnection();
        return IsMasterIdOwnedByAnyActiveAahRecord(
            connection, null, clientId, financialYear.Trim(), companyKey.Trim(), masterId.Trim());
    }

    public int QueueExclusiveAahVoucherDeletesForAnchors(
        long clientId,
        string financialYear,
        string entityType,
        IReadOnlyCollection<string> sourceAnchors,
        string reason)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(entityType) || sourceAnchors is null || sourceAnchors.Count == 0)
            return 0;

        var anchors = sourceAnchors
            .Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (anchors.Length == 0) return 0;

        var fy = financialYear.Trim();
        var eType = entityType.Trim();
        var now = DateTime.UtcNow.ToString("O");
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "Deleted in AAH" : reason.Trim();

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        var candidates = new Dictionary<string, (string CompanyKey, string MasterId, string SourceAnchor, string SourceKey)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var chunk in anchors.Chunk(200))
        {
            using var read = connection.CreateCommand();
            read.Transaction = transaction;
            var paramNames = new List<string>(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var pName = $"$A{i}";
                paramNames.Add(pName);
                read.Parameters.AddWithValue(pName, chunk[i]);
            }
            read.CommandText =
                $"""
                SELECT DISTINCT CompanyKey, TRIM(TallyMasterId), SourceAnchor, SourceKey
                FROM TallySourceBindings
                WHERE ClientId = $ClientId
                  AND FinancialYear = $Fy
                  AND EntityType = $EntityType COLLATE NOCASE
                  AND TRIM(TallyMasterId) <> ''
                  AND CompanyKey NOT LIKE 'AAH-OFFLINE-%' COLLATE NOCASE
                  AND SourceAnchor IN ({string.Join(",", paramNames)});
                """;
            read.Parameters.AddWithValue("$ClientId", clientId);
            read.Parameters.AddWithValue("$Fy", fy);
            read.Parameters.AddWithValue("$EntityType", eType);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var cKey = reader.GetString(0).Trim();
                var mid = reader.GetString(1).Trim();
                if (cKey.Length == 0 || mid.Length == 0) continue;
                var mapKey = $"{cKey}|{mid}";
                if (!candidates.ContainsKey(mapKey))
                {
                    candidates[mapKey] = (cKey, mid, reader.GetString(2).Trim(), reader.GetString(3).Trim());
                }
            }
        }

        if (candidates.Count == 0)
        {
            transaction.Commit();
            return 0;
        }

        var hasIndexTable = AuthorityTableExists(connection, "TallyVoucherIndex", transaction);
        var queued = 0;

        foreach (var candidate in candidates.Values)
        {
            if (IsMasterIdOwnedByAnyActiveAahRecord(
                    connection, transaction, clientId, fy, candidate.CompanyKey, candidate.MasterId))
                continue;

            if (!IsMasterIdExclusivelyCreatedByAah(
                    connection, transaction, clientId, fy, candidate.CompanyKey, candidate.MasterId))
                continue;

            if (HasCompletedPendingDelete(connection, transaction, clientId, fy, candidate.CompanyKey, candidate.MasterId))
                continue;

            var meta = hasIndexTable
                ? ReadVoucherMeta(connection, transaction, candidate.CompanyKey, fy, candidate.MasterId)
                : (VoucherDate: string.Empty, VoucherType: string.Empty, Reference: string.Empty, PartyLedger: string.Empty, Amount: 0m);

            UpsertPendingDeleteRow(
                connection, transaction,
                clientId, fy, candidate.CompanyKey, eType, candidate.SourceAnchor, candidate.SourceKey,
                candidate.MasterId, meta.VoucherDate, meta.VoucherType, meta.Reference, meta.PartyLedger, meta.Amount,
                normalizedReason, now);
            queued++;
        }

        transaction.Commit();
        return queued;
    }

    public int EnqueueOrphanedExclusiveAahVoucherDeletes(
        long clientId,
        string financialYear,
        string companyKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(companyKey))
            return 0;

        var fy = financialYear.Trim();
        var cKey = companyKey.Trim();
        if (cKey.StartsWith("AAH-OFFLINE-", StringComparison.OrdinalIgnoreCase))
            return 0;

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        if (!AuthorityTableExists(connection, "TallyVoucherIndex", transaction) ||
            !AuthorityTableExists(connection, "PendingTallyVoucherDeletes", transaction))
        {
            transaction.Commit();
            return 0;
        }

        // Clear-Module circuit breaker: never treat an emptied module table as individual orphan deletions.
        var entityTables = new (string EntityType, string TableName)[]
        {
            ("Purchase Voucher", "PurchaseRecords"),
            ("Sales Voucher", "SalesRecords"),
            ("Bank Voucher", "BankTransactions"),
            ("Cash Voucher", "CashEntries"),
            ("Manual Journal", "JournalVouchers")
        };

        var allowedEntityTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (eType, tableName) in entityTables)
        {
            if (GetModuleRowCount(connection, transaction, clientId, fy, tableName) > 0)
                allowedEntityTypes.Add(eType);
        }

        if (allowedEntityTypes.Count == 0)
        {
            transaction.Commit();
            return 0;
        }

        var rows = new List<(string EntityType, string SourceAnchor, string SourceKey, string MasterId,
            string VoucherDate, string VoucherType, string Reference, string PartyLedger, decimal Amount)>();
        var seenMasterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText =
                """
                SELECT B.EntityType, B.SourceAnchor, B.SourceKey, TRIM(B.TallyMasterId),
                       COALESCE(I.VoucherDate,''), COALESCE(I.VoucherType,''), COALESCE(I.Reference,''),
                       COALESCE(I.PartyLedger,''), COALESCE(I.Amount,0)
                FROM TallySourceBindings B
                INNER JOIN TallyVoucherIndex I
                  ON I.CompanyKey = B.CompanyKey COLLATE NOCASE
                 AND I.FinancialYear = B.FinancialYear
                 AND I.MasterId = TRIM(B.TallyMasterId) COLLATE NOCASE
                WHERE B.ClientId = $ClientId
                  AND B.FinancialYear = $Fy
                  AND B.CompanyKey = $CompanyKey COLLATE NOCASE
                  AND B.State = 'Verified' COLLATE NOCASE
                  AND TRIM(B.TallyMasterId) <> ''
                  AND NOT EXISTS (
                      SELECT 1 FROM PendingTallyVoucherDeletes P
                      WHERE P.ClientId = B.ClientId
                        AND P.FinancialYear = B.FinancialYear
                        AND P.CompanyKey = B.CompanyKey COLLATE NOCASE
                        AND P.TallyMasterId = TRIM(B.TallyMasterId) COLLATE NOCASE
                        AND P.Status COLLATE NOCASE IN ('Pending','Deleted','Skipped')
                  )
                ORDER BY B.EntityType, CAST(TRIM(B.TallyMasterId) AS INTEGER);
                """;
            cmd.Parameters.AddWithValue("$ClientId", clientId);
            cmd.Parameters.AddWithValue("$Fy", fy);
            cmd.Parameters.AddWithValue("$CompanyKey", cKey);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var eType = reader.GetString(0).Trim();
                if (!allowedEntityTypes.Contains(eType)) continue;
                var mid = reader.GetString(3).Trim();
                if (mid.Length == 0 || !seenMasterIds.Add(mid)) continue;
                var amount = reader.IsDBNull(8) ? 0m : Convert.ToDecimal(reader.GetValue(8), CultureInfo.InvariantCulture);
                rows.Add((eType, reader.GetString(1).Trim(), reader.GetString(2).Trim(), mid,
                    reader.GetString(4).Trim(), reader.GetString(5).Trim(), reader.GetString(6).Trim(),
                    reader.GetString(7).Trim(), amount));
            }
        }

        var now = DateTime.UtcNow.ToString("O");
        var queued = 0;

        foreach (var row in rows)
        {
            if (IsMasterIdOwnedByAnyActiveAahRecord(connection, transaction, clientId, fy, cKey, row.MasterId))
                continue;
            if (!IsMasterIdExclusivelyCreatedByAah(connection, transaction, clientId, fy, cKey, row.MasterId))
                continue;

            UpsertPendingDeleteRow(
                connection, transaction,
                clientId, fy, cKey, row.EntityType, row.SourceAnchor, row.SourceKey,
                row.MasterId, row.VoucherDate, row.VoucherType, row.Reference, row.PartyLedger, row.Amount,
                "Orphaned AAH-created voucher whose AAH source record was deleted", now);
            queued++;
        }

        transaction.Commit();
        return queued;
    }

    public bool HasPendingTallyVoucherDeletes(
        long clientId,
        string financialYear,
        string companyKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(companyKey))
            return false;

        using var connection = OpenConnection();
        if (!AuthorityTableExists(connection, "PendingTallyVoucherDeletes"))
            return false;

        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT EXISTS(
                SELECT 1 FROM PendingTallyVoucherDeletes
                WHERE ClientId = $ClientId
                  AND FinancialYear = $Fy
                  AND CompanyKey = $CompanyKey COLLATE NOCASE
                  AND Status = 'Pending' COLLATE NOCASE
                LIMIT 1
            );
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    public IReadOnlyList<PendingTallyVoucherDeleteRecord> GetPendingTallyVoucherDeletes(
        long clientId,
        string financialYear,
        string companyKey)
    {
        var results = new List<PendingTallyVoucherDeleteRecord>();
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(companyKey))
            return results;

        using var connection = OpenConnection();
        if (!AuthorityTableExists(connection, "PendingTallyVoucherDeletes"))
            return results;

        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, ClientId, FinancialYear, CompanyKey, EntityType, SourceAnchor, SourceKey,
                   TallyMasterId, VoucherDate, VoucherType, Reference, PartyLedger, Amount,
                   Reason, Status, LastError, CreatedUtc, UpdatedUtc, CompletedUtc
            FROM PendingTallyVoucherDeletes
            WHERE ClientId = $ClientId
              AND FinancialYear = $Fy
              AND CompanyKey = $CompanyKey COLLATE NOCASE
              AND Status = 'Pending' COLLATE NOCASE
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var amount = reader.IsDBNull(12) ? 0m : Convert.ToDecimal(reader.GetValue(12), CultureInfo.InvariantCulture);
            var completedRaw = reader.IsDBNull(18) ? string.Empty : reader.GetString(18);
            results.Add(new PendingTallyVoucherDeleteRecord(
                Id: reader.GetInt64(0),
                ClientId: reader.GetInt64(1),
                FinancialYear: reader.GetString(2),
                CompanyKey: reader.GetString(3),
                EntityType: reader.GetString(4),
                SourceAnchor: reader.GetString(5),
                SourceKey: reader.GetString(6),
                TallyMasterId: reader.GetString(7),
                VoucherDate: reader.GetString(8),
                VoucherType: reader.GetString(9),
                Reference: reader.GetString(10),
                PartyLedger: reader.GetString(11),
                Amount: amount,
                Reason: reader.GetString(13),
                Status: reader.GetString(14),
                LastError: reader.GetString(15),
                CreatedUtc: ParseDate(reader.GetString(16)),
                UpdatedUtc: ParseDate(reader.GetString(17)),
                CompletedUtc: ParseNullableDate(completedRaw)));
        }

        return results;
    }

    public void MarkPendingTallyVoucherDeletesCompleted(
        long clientId,
        string financialYear,
        string companyKey,
        IEnumerable<string> masterIds,
        string note)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(companyKey))
            return;

        var ids = (masterIds ?? Array.Empty<string>())
            .Select(value => (value ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (ids.Length == 0) return;

        var fy = financialYear.Trim();
        var cKey = companyKey.Trim();
        var now = DateTime.UtcNow.ToString("O");
        var responseText = string.IsNullOrWhiteSpace(note) ? "Deleted in Tally after AAH source removal." : note.Trim();

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var hasBankLinks = AuthorityTableExists(connection, "BankTallyExportLinks", transaction);
        var hasHistory = AuthorityTableExists(connection, "TallyObjectVersionHistory", transaction);

        foreach (var mid in ids)
        {
            var bindingRows = new List<(string EntityType, string SourceAnchor, string SourceKey, string VerifiedHash, string VerifiedVersion)>();
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText =
                    """
                    SELECT EntityType, SourceAnchor, SourceKey, LastContentHash, LastVerifiedVersion
                    FROM TallySourceBindings
                    WHERE ClientId = $ClientId AND FinancialYear = $Fy
                      AND CompanyKey = $CompanyKey COLLATE NOCASE AND TallyMasterId = $MasterId COLLATE NOCASE;
                    """;
                read.Parameters.AddWithValue("$ClientId", clientId);
                read.Parameters.AddWithValue("$Fy", fy);
                read.Parameters.AddWithValue("$CompanyKey", cKey);
                read.Parameters.AddWithValue("$MasterId", mid);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    bindingRows.Add((reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2).Trim(),
                        reader.GetString(3).Trim(), reader.GetString(4)));
                }
            }

            using (var updQueue = connection.CreateCommand())
            {
                updQueue.Transaction = transaction;
                updQueue.CommandText =
                    """
                    UPDATE PendingTallyVoucherDeletes
                    SET Status = 'Deleted', LastError = '', UpdatedUtc = $Now, CompletedUtc = $Now
                    WHERE ClientId = $ClientId AND FinancialYear = $Fy
                      AND CompanyKey = $CompanyKey COLLATE NOCASE AND TallyMasterId = $MasterId COLLATE NOCASE;
                    """;
                updQueue.Parameters.AddWithValue("$ClientId", clientId);
                updQueue.Parameters.AddWithValue("$Fy", fy);
                updQueue.Parameters.AddWithValue("$CompanyKey", cKey);
                updQueue.Parameters.AddWithValue("$MasterId", mid);
                updQueue.Parameters.AddWithValue("$Now", now);
                updQueue.ExecuteNonQuery();
            }

            using (var updBind = connection.CreateCommand())
            {
                updBind.Transaction = transaction;
                updBind.CommandText =
                    """
                    UPDATE TallySourceBindings
                    SET State = 'DeletedFromAah', LastResponse = $Note, UpdatedUtc = $Now
                    WHERE ClientId = $ClientId AND FinancialYear = $Fy
                      AND CompanyKey = $CompanyKey COLLATE NOCASE AND TallyMasterId = $MasterId COLLATE NOCASE;
                    """;
                updBind.Parameters.AddWithValue("$ClientId", clientId);
                updBind.Parameters.AddWithValue("$Fy", fy);
                updBind.Parameters.AddWithValue("$CompanyKey", cKey);
                updBind.Parameters.AddWithValue("$MasterId", mid);
                updBind.Parameters.AddWithValue("$Note", responseText);
                updBind.Parameters.AddWithValue("$Now", now);
                updBind.ExecuteNonQuery();
            }

            if (hasBankLinks)
            {
                using var delBankLink = connection.CreateCommand();
                delBankLink.Transaction = transaction;
                delBankLink.CommandText =
                    """
                    DELETE FROM BankTallyExportLinks
                    WHERE ClientId = $ClientId AND FinancialYear = $Fy
                      AND CompanyKey = $CompanyKey COLLATE NOCASE AND TallyMasterId = $MasterId COLLATE NOCASE;
                    """;
                delBankLink.Parameters.AddWithValue("$ClientId", clientId);
                delBankLink.Parameters.AddWithValue("$Fy", fy);
                delBankLink.Parameters.AddWithValue("$CompanyKey", cKey);
                delBankLink.Parameters.AddWithValue("$MasterId", mid);
                delBankLink.ExecuteNonQuery();
            }

            if (hasHistory)
            {
                foreach (var br in bindingRows)
                {
                    using var hist = connection.CreateCommand();
                    hist.Transaction = transaction;
                    hist.CommandText =
                        """
                        INSERT INTO TallyObjectVersionHistory
                        (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,PreviousContentHash,PreviousVersion,DesiredContentHash,DesiredVersion,Operation,Status,Response,CreatedUtc,VerifiedUtc)
                        VALUES
                        ($ClientId,$Fy,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$PrevHash,$PrevVer,'','','DELETE','DeletedFromAah',$Note,$Now,$Now);
                        """;
                    hist.Parameters.AddWithValue("$ClientId", clientId);
                    hist.Parameters.AddWithValue("$Fy", fy);
                    hist.Parameters.AddWithValue("$CompanyKey", cKey);
                    hist.Parameters.AddWithValue("$EntityType", br.EntityType);
                    hist.Parameters.AddWithValue("$SourceAnchor", br.SourceAnchor);
                    hist.Parameters.AddWithValue("$SourceKey", br.SourceKey);
                    hist.Parameters.AddWithValue("$MasterId", mid);
                    hist.Parameters.AddWithValue("$PrevHash", br.VerifiedHash);
                    hist.Parameters.AddWithValue("$PrevVer", br.VerifiedVersion);
                    hist.Parameters.AddWithValue("$Note", responseText);
                    hist.Parameters.AddWithValue("$Now", now);
                    hist.ExecuteNonQuery();
                }
            }
        }

        transaction.Commit();
    }

    public void MarkPendingTallyVoucherDeleteSkipped(long id, string reason)
    {
        if (id <= 0) return;
        using var connection = OpenConnection();
        if (!AuthorityTableExists(connection, "PendingTallyVoucherDeletes")) return;
        using var command = connection.CreateCommand();
        var now = DateTime.UtcNow.ToString("O");
        command.CommandText =
            """
            UPDATE PendingTallyVoucherDeletes
            SET Status = 'Skipped', LastError = $Reason, UpdatedUtc = $Now, CompletedUtc = $Now
            WHERE Id = $Id;
            """;
        command.Parameters.AddWithValue("$Id", id);
        command.Parameters.AddWithValue("$Reason", (reason ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Now", now);
        command.ExecuteNonQuery();
    }

    public void MarkPendingTallyVoucherDeleteError(IEnumerable<long> ids, string error)
    {
        var list = (ids ?? Array.Empty<long>()).Where(id => id > 0).Distinct().ToArray();
        if (list.Length == 0) return;

        using var connection = OpenConnection();
        if (!AuthorityTableExists(connection, "PendingTallyVoucherDeletes")) return;
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");
        var msg = (error ?? string.Empty).Trim();

        foreach (var id in list)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText =
                """
                UPDATE PendingTallyVoucherDeletes
                SET Status = 'Pending', LastError = $Error, UpdatedUtc = $Now
                WHERE Id = $Id AND Status = 'Pending' COLLATE NOCASE;
                """;
            cmd.Parameters.AddWithValue("$Id", id);
            cmd.Parameters.AddWithValue("$Error", msg);
            cmd.Parameters.AddWithValue("$Now", now);
            cmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static bool IsMasterIdExclusivelyCreatedByAah(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string financialYear,
        string companyKey,
        string masterId)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey) || string.IsNullOrWhiteSpace(masterId))
            return false;

        var fy = financialYear.Trim();
        var cKey = companyKey.Trim();
        var mid = masterId.Trim();
        if (cKey.StartsWith("AAH-OFFLINE-", StringComparison.OrdinalIgnoreCase))
            return false;

        if (AuthorityTableExists(connection, "TallyBankStatementLinks", transaction))
        {
            using var bankCmd = connection.CreateCommand();
            bankCmd.Transaction = transaction;
            bankCmd.CommandText =
                """
                SELECT EXISTS(
                    SELECT 1 FROM TallyBankStatementLinks
                    WHERE CompanyKey = $CompanyKey COLLATE NOCASE
                      AND FinancialYear = $Fy
                      AND TallyMasterId = $MasterId COLLATE NOCASE
                    LIMIT 1
                );
                """;
            bankCmd.Parameters.AddWithValue("$CompanyKey", cKey);
            bankCmd.Parameters.AddWithValue("$Fy", fy);
            bankCmd.Parameters.AddWithValue("$MasterId", mid);
            if (Convert.ToInt32(bankCmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
                return false;
        }

        var bindings = new List<(string EntityType, string SourceKey, string LastResponse, int CreatedByAah)>();
        using (var bindCmd = connection.CreateCommand())
        {
            bindCmd.Transaction = transaction;
            bindCmd.CommandText =
                """
                SELECT EntityType, SourceKey, LastResponse, COALESCE(CreatedByAah, 0)
                FROM TallySourceBindings
                WHERE ClientId = $ClientId
                  AND FinancialYear = $Fy
                  AND CompanyKey = $CompanyKey COLLATE NOCASE
                  AND TallyMasterId = $MasterId COLLATE NOCASE;
                """;
            bindCmd.Parameters.AddWithValue("$ClientId", clientId);
            bindCmd.Parameters.AddWithValue("$Fy", fy);
            bindCmd.Parameters.AddWithValue("$CompanyKey", cKey);
            bindCmd.Parameters.AddWithValue("$MasterId", mid);
            using var reader = bindCmd.ExecuteReader();
            while (reader.Read())
            {
                bindings.Add((
                    reader.GetString(0).Trim(),
                    reader.GetString(1).Trim(),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture)));
            }
        }

        if (bindings.Count == 0) return false;

        foreach (var binding in bindings)
        {
            if (binding.EntityType.Equals("Consolidated Voucher", StringComparison.OrdinalIgnoreCase) ||
                binding.EntityType.Equals("GST Journal", StringComparison.OrdinalIgnoreCase))
                return false;

            if (binding.LastResponse.Contains("Fix80 adopted", StringComparison.OrdinalIgnoreCase) ||
                binding.LastResponse.Contains("adopted verified external Tally", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        foreach (var binding in bindings)
        {
            if (binding.CreatedByAah == 1)
                return true;

            if (binding.LastResponse.Contains("LiveVerified=Yes", StringComparison.OrdinalIgnoreCase) &&
                PositiveCreatedBatchResponseRegex.IsMatch(binding.LastResponse) &&
                ZeroAlteredBatchResponseRegex.IsMatch(binding.LastResponse))
                return true;
        }

        if (AuthorityTableExists(connection, "TallyObjectVersionHistory", transaction))
        {
            using var histCmd = connection.CreateCommand();
            histCmd.Transaction = transaction;
            histCmd.CommandText =
                """
                SELECT EXISTS(
                    SELECT 1 FROM TallyObjectVersionHistory
                    WHERE ClientId = $ClientId
                      AND FinancialYear = $Fy
                      AND CompanyKey = $CompanyKey COLLATE NOCASE
                      AND TallyMasterId = $MasterId COLLATE NOCASE
                      AND Operation = 'CREATE' COLLATE NOCASE
                      AND Status = 'Verified' COLLATE NOCASE
                    LIMIT 1
                );
                """;
            histCmd.Parameters.AddWithValue("$ClientId", clientId);
            histCmd.Parameters.AddWithValue("$Fy", fy);
            histCmd.Parameters.AddWithValue("$CompanyKey", cKey);
            histCmd.Parameters.AddWithValue("$MasterId", mid);
            if (Convert.ToInt32(histCmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
                return true;
        }

        if (AuthorityTableExists(connection, "TallyAcceptedWriteBarrier", transaction))
        {
            var sourceKeys = bindings
                .Select(b => b.SourceKey)
                .Where(k => k.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (sourceKeys.Length > 0)
            {
                using var barCmd = connection.CreateCommand();
                barCmd.Transaction = transaction;
                var pNames = new List<string>(sourceKeys.Length);
                for (var i = 0; i < sourceKeys.Length; i++)
                {
                    var pName = $"$K{i}";
                    pNames.Add(pName);
                    barCmd.Parameters.AddWithValue(pName, sourceKeys[i]);
                }
                barCmd.CommandText =
                    $"""
                    SELECT EXISTS(
                        SELECT 1 FROM TallyAcceptedWriteBarrier
                        WHERE ClientId = $ClientId
                          AND FinancialYear = $Fy
                          AND CompanyKey = $CompanyKey COLLATE NOCASE
                          AND IntendedAction = 'CREATE' COLLATE NOCASE
                          AND Status = 'Verified' COLLATE NOCASE
                          AND SourceKey IN ({string.Join(",", pNames)})
                        LIMIT 1
                    );
                    """;
                barCmd.Parameters.AddWithValue("$ClientId", clientId);
                barCmd.Parameters.AddWithValue("$Fy", fy);
                barCmd.Parameters.AddWithValue("$CompanyKey", cKey);
                if (Convert.ToInt32(barCmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
                    return true;
            }
        }

        return false;
    }

    private static bool IsMasterIdOwnedByAnyActiveAahRecord(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string financialYear,
        string companyKey,
        string masterId)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey) || string.IsNullOrWhiteSpace(masterId))
            return false;

        var fy = financialYear.Trim();
        var cKey = companyKey.Trim();
        var mid = masterId.Trim();

        var bindings = new List<(string EntityType, string SourceAnchor, string SourceKey)>();
        using (var bindCmd = connection.CreateCommand())
        {
            bindCmd.Transaction = transaction;
            bindCmd.CommandText =
                """
                SELECT EntityType, SourceAnchor, SourceKey
                FROM TallySourceBindings
                WHERE ClientId = $ClientId
                  AND FinancialYear = $Fy
                  AND CompanyKey = $CompanyKey COLLATE NOCASE
                  AND TallyMasterId = $MasterId COLLATE NOCASE;
                """;
            bindCmd.Parameters.AddWithValue("$ClientId", clientId);
            bindCmd.Parameters.AddWithValue("$Fy", fy);
            bindCmd.Parameters.AddWithValue("$CompanyKey", cKey);
            bindCmd.Parameters.AddWithValue("$MasterId", mid);
            using var reader = bindCmd.ExecuteReader();
            while (reader.Read())
            {
                bindings.Add((reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2).Trim()));
            }
        }

        var liveReference = string.Empty;
        if (AuthorityTableExists(connection, "TallyVoucherIndex", transaction))
        {
            using var refCmd = connection.CreateCommand();
            refCmd.Transaction = transaction;
            refCmd.CommandText =
                """
                SELECT COALESCE(Reference, '')
                FROM TallyVoucherIndex
                WHERE CompanyKey = $CompanyKey COLLATE NOCASE
                  AND FinancialYear = $Fy
                  AND MasterId = $MasterId COLLATE NOCASE
                LIMIT 1;
                """;
            refCmd.Parameters.AddWithValue("$CompanyKey", cKey);
            refCmd.Parameters.AddWithValue("$Fy", fy);
            refCmd.Parameters.AddWithValue("$MasterId", mid);
            liveReference = (refCmd.ExecuteScalar() as string ?? string.Empty).Trim();
        }

        var hasPurchase = AuthorityTableExists(connection, "PurchaseRecords", transaction);
        var hasSales = AuthorityTableExists(connection, "SalesRecords", transaction);
        var hasBank = AuthorityTableExists(connection, "BankTransactions", transaction);
        var hasCash = AuthorityTableExists(connection, "CashEntries", transaction);
        var hasJournal = AuthorityTableExists(connection, "JournalVouchers", transaction);

        foreach (var b in bindings)
        {
            if (b.EntityType.Equals("Purchase Voucher", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasPurchase) continue;
                var pidMatch = PidAnchorRegex.Match(b.SourceAnchor);
                if (pidMatch.Success &&
                    long.TryParse(pidMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) &&
                    ExistsByClientFyId(connection, transaction, "PurchaseRecords", clientId, fy, pid))
                    return true;

                var parts = b.SourceKey.Split('|');
                if (parts.Length >= 8 && parts[7].Trim().Length > 0 &&
                    ExistsPurchaseOrSalesByGstinDoc(connection, transaction, "PurchaseRecords", "SupplierGstin",
                        clientId, fy, parts[6].Trim(), parts[7].Trim()))
                    return true;

                if (liveReference.Length > 0 &&
                    ExistsByClientFyDocumentNumber(connection, transaction, "PurchaseRecords", clientId, fy, liveReference))
                    return true;
            }
            else if (b.EntityType.Equals("Sales Voucher", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasSales) continue;
                var pidMatch = PidAnchorRegex.Match(b.SourceAnchor);
                if (pidMatch.Success &&
                    long.TryParse(pidMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) &&
                    ExistsByClientFyId(connection, transaction, "SalesRecords", clientId, fy, pid))
                    return true;

                var parts = b.SourceKey.Split('|');
                if (parts.Length >= 8 && parts[7].Trim().Length > 0 &&
                    ExistsPurchaseOrSalesByGstinDoc(connection, transaction, "SalesRecords", "CustomerGstin",
                        clientId, fy, parts[6].Trim(), parts[7].Trim()))
                    return true;

                if (liveReference.Length > 0 &&
                    ExistsByClientFyDocumentNumber(connection, transaction, "SalesRecords", clientId, fy, liveReference))
                    return true;
            }
            else if (b.EntityType.Equals("Bank Voucher", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasBank) continue;
                var txId = ExtractBankTransactionId(b.SourceAnchor);
                if (txId.Length == 0) txId = ExtractBankTransactionId(b.SourceKey);
                if (txId.Length > 0)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText =
                        """
                        SELECT EXISTS(
                            SELECT 1 FROM BankTransactions
                            WHERE ClientId = $ClientId AND FinancialYear = $Fy
                              AND TransactionId = $TxId COLLATE NOCASE
                            LIMIT 1
                        );
                        """;
                    cmd.Parameters.AddWithValue("$ClientId", clientId);
                    cmd.Parameters.AddWithValue("$Fy", fy);
                    cmd.Parameters.AddWithValue("$TxId", txId);
                    if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
                        return true;
                }
            }
            else if (b.EntityType.Equals("Cash Voucher", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasCash) continue;
                var ident = ExtractCashIdentity(b.SourceAnchor);
                if (ident.Length == 0) ident = ExtractCashIdentity(b.SourceKey);
                if (ident.Length > 0)
                {
                    var identId = long.TryParse(ident, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId)
                        ? parsedId
                        : 0L;
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText =
                        """
                        SELECT EXISTS(
                            SELECT 1 FROM CashEntries
                            WHERE ClientId = $ClientId AND FinancialYear = $Fy
                              AND (EntryId = $Ident COLLATE NOCASE
                                   OR SourceJobId = $Ident COLLATE NOCASE
                                   OR ($IdentId > 0 AND Id = $IdentId))
                            LIMIT 1
                        );
                        """;
                    cmd.Parameters.AddWithValue("$ClientId", clientId);
                    cmd.Parameters.AddWithValue("$Fy", fy);
                    cmd.Parameters.AddWithValue("$Ident", ident);
                    cmd.Parameters.AddWithValue("$IdentId", identId);
                    if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
                        return true;
                }
            }
            else if (b.EntityType.Equals("Manual Journal", StringComparison.OrdinalIgnoreCase) ||
                     b.EntityType.Equals("Journal Voucher", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasJournal) continue;
                var pidMatch = PidAnchorRegex.Match(b.SourceAnchor);
                if (pidMatch.Success &&
                    long.TryParse(pidMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) &&
                    ExistsByClientFyId(connection, transaction, "JournalVouchers", clientId, fy, pid))
                    return true;
            }
            else
            {
                // Unknown or protected entity types (e.g. Consolidated Voucher, GST Journal) are never orphan-deleted.
                return true;
            }
        }

        return false;
    }

    private static bool ExistsByClientFyId(
        SqliteConnection connection, SqliteTransaction? transaction,
        string tableName, long clientId, string fy, long id)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM {tableName} WHERE Id = $Id AND ClientId = $ClientId AND FinancialYear = $Fy LIMIT 1);";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static bool ExistsPurchaseOrSalesByGstinDoc(
        SqliteConnection connection, SqliteTransaction? transaction,
        string tableName, string gstinColumn, long clientId, string fy, string gstin, string docNo)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            $"""
            SELECT EXISTS(
                SELECT 1 FROM {tableName}
                WHERE ClientId = $ClientId AND FinancialYear = $Fy
                  AND UPPER(TRIM(COALESCE({gstinColumn}, ''))) = UPPER(TRIM($Gstin))
                  AND UPPER(TRIM(COALESCE(DocumentNumber, ''))) = UPPER(TRIM($DocNo))
                LIMIT 1
            );
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$Gstin", gstin);
        cmd.Parameters.AddWithValue("$DocNo", docNo);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static bool ExistsByClientFyDocumentNumber(
        SqliteConnection connection, SqliteTransaction? transaction,
        string tableName, long clientId, string fy, string docNo)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            $"""
            SELECT EXISTS(
                SELECT 1 FROM {tableName}
                WHERE ClientId = $ClientId AND FinancialYear = $Fy
                  AND UPPER(TRIM(COALESCE(DocumentNumber, ''))) = UPPER(TRIM($DocNo))
                LIMIT 1
            );
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$DocNo", docNo);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static string ExtractBankTransactionId(string anchorOrKey)
    {
        if (string.IsNullOrWhiteSpace(anchorOrKey)) return string.Empty;
        var parts = anchorOrKey.Split(':', 4);
        return parts.Length >= 4 && parts[0].Equals("AAH-BANK", StringComparison.OrdinalIgnoreCase)
            ? parts[3].Trim()
            : string.Empty;
    }

    private static string ExtractCashIdentity(string anchorOrKey)
    {
        if (string.IsNullOrWhiteSpace(anchorOrKey)) return string.Empty;
        var parts = anchorOrKey.Split('|');
        return parts.Length >= 5 && parts[1].Equals("CASH", StringComparison.OrdinalIgnoreCase)
            ? parts[4].Trim()
            : string.Empty;
    }

    private static int GetModuleRowCount(
        SqliteConnection connection, SqliteTransaction? transaction,
        long clientId, string fy, string tableName)
    {
        if (!AuthorityTableExists(connection, tableName, transaction)) return -1;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"SELECT COUNT(*) FROM {tableName} WHERE ClientId = $ClientId AND FinancialYear = $Fy;";
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static bool HasCompletedPendingDelete(
        SqliteConnection connection, SqliteTransaction? transaction,
        long clientId, string fy, string companyKey, string masterId)
    {
        if (!AuthorityTableExists(connection, "PendingTallyVoucherDeletes", transaction)) return false;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            SELECT EXISTS(
                SELECT 1 FROM PendingTallyVoucherDeletes
                WHERE ClientId = $ClientId AND FinancialYear = $Fy
                  AND CompanyKey = $CompanyKey COLLATE NOCASE AND TallyMasterId = $MasterId COLLATE NOCASE
                  AND Status = 'Deleted' COLLATE NOCASE
                LIMIT 1
            );
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$CompanyKey", companyKey);
        cmd.Parameters.AddWithValue("$MasterId", masterId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static (string VoucherDate, string VoucherType, string Reference, string PartyLedger, decimal Amount)
        ReadVoucherMeta(SqliteConnection connection, SqliteTransaction? transaction,
            string companyKey, string fy, string masterId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            SELECT COALESCE(VoucherDate,''), COALESCE(VoucherType,''), COALESCE(Reference,''),
                   COALESCE(PartyLedger,''), COALESCE(Amount,0)
            FROM TallyVoucherIndex
            WHERE CompanyKey = $CompanyKey COLLATE NOCASE AND FinancialYear = $Fy
              AND MasterId = $MasterId COLLATE NOCASE
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$CompanyKey", companyKey);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$MasterId", masterId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (string.Empty, string.Empty, string.Empty, string.Empty, 0m);
        var amount = reader.IsDBNull(4) ? 0m : Convert.ToDecimal(reader.GetValue(4), CultureInfo.InvariantCulture);
        return (reader.GetString(0).Trim(), reader.GetString(1).Trim(), reader.GetString(2).Trim(),
            reader.GetString(3).Trim(), amount);
    }

    private static void UpsertPendingDeleteRow(
        SqliteConnection connection, SqliteTransaction? transaction,
        long clientId, string fy, string companyKey, string entityType,
        string sourceAnchor, string sourceKey, string masterId,
        string voucherDate, string voucherType, string reference, string partyLedger, decimal amount,
        string reason, string now)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            INSERT INTO PendingTallyVoucherDeletes
            (ClientId,FinancialYear,CompanyKey,EntityType,SourceAnchor,SourceKey,TallyMasterId,VoucherDate,VoucherType,Reference,PartyLedger,Amount,Reason,Status,LastError,CreatedUtc,UpdatedUtc,CompletedUtc)
            VALUES
            ($ClientId,$Fy,$CompanyKey,$EntityType,$SourceAnchor,$SourceKey,$MasterId,$VoucherDate,$VoucherType,$Reference,$PartyLedger,$Amount,$Reason,'Pending','',$Now,$Now,'')
            ON CONFLICT(ClientId,FinancialYear,CompanyKey,TallyMasterId) DO UPDATE SET
              EntityType = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN PendingTallyVoucherDeletes.EntityType ELSE excluded.EntityType END,
              SourceAnchor = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN PendingTallyVoucherDeletes.SourceAnchor ELSE excluded.SourceAnchor END,
              SourceKey = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN PendingTallyVoucherDeletes.SourceKey ELSE excluded.SourceKey END,
              VoucherDate = CASE WHEN excluded.VoucherDate<>'' THEN excluded.VoucherDate ELSE PendingTallyVoucherDeletes.VoucherDate END,
              VoucherType = CASE WHEN excluded.VoucherType<>'' THEN excluded.VoucherType ELSE PendingTallyVoucherDeletes.VoucherType END,
              Reference = CASE WHEN excluded.Reference<>'' THEN excluded.Reference ELSE PendingTallyVoucherDeletes.Reference END,
              PartyLedger = CASE WHEN excluded.PartyLedger<>'' THEN excluded.PartyLedger ELSE PendingTallyVoucherDeletes.PartyLedger END,
              Amount = CASE WHEN excluded.Amount<>0 THEN excluded.Amount ELSE PendingTallyVoucherDeletes.Amount END,
              Reason = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN PendingTallyVoucherDeletes.Reason ELSE excluded.Reason END,
              Status = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN 'Deleted' ELSE 'Pending' END,
              LastError = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN PendingTallyVoucherDeletes.LastError ELSE '' END,
              UpdatedUtc = $Now,
              CompletedUtc = CASE WHEN PendingTallyVoucherDeletes.Status='Deleted' THEN PendingTallyVoucherDeletes.CompletedUtc ELSE '' END;
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$CompanyKey", companyKey);
        cmd.Parameters.AddWithValue("$EntityType", entityType);
        cmd.Parameters.AddWithValue("$SourceAnchor", sourceAnchor);
        cmd.Parameters.AddWithValue("$SourceKey", sourceKey);
        cmd.Parameters.AddWithValue("$MasterId", masterId);
        cmd.Parameters.AddWithValue("$VoucherDate", voucherDate);
        cmd.Parameters.AddWithValue("$VoucherType", voucherType);
        cmd.Parameters.AddWithValue("$Reference", reference);
        cmd.Parameters.AddWithValue("$PartyLedger", partyLedger);
        cmd.Parameters.AddWithValue("$Amount", amount);
        cmd.Parameters.AddWithValue("$Reason", reason);
        cmd.Parameters.AddWithValue("$Now", now);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<TallyImportFingerprintAuditRow> GetImportFingerprintAudit(
        long clientId,
        string financialYear,
        string companyKey)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT EntityType, SourceKey, ContentHash, Status, ResponseSummary,
                   FirstSeenUtc, LastSeenUtc, SeenCount
            FROM TallyImportFingerprints
            WHERE ClientId = $ClientId
              AND FinancialYear = $FinancialYear
              AND CompanyKey = $CompanyKey
            ORDER BY LastSeenUtc DESC, Id DESC;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        var rows = new List<TallyImportFingerprintAuditRow>();
        while (reader.Read())
        {
            rows.Add(new TallyImportFingerprintAuditRow
            {
                EntityType = reader.GetString(0),
                SourceKey = reader.GetString(1),
                ContentHash = reader.GetString(2),
                Status = reader.GetString(3),
                ResponseSummary = reader.GetString(4),
                FirstSeenUtc = DateTime.TryParse(reader.GetString(5), out var first) ? first : DateTime.MinValue,
                LastSeenUtc = DateTime.TryParse(reader.GetString(6), out var last) ? last : DateTime.MinValue,
                SeenCount = reader.GetInt32(7)
            });
        }
        return rows;
    }

    public void RecordImportFingerprints(
        long clientId,
        string financialYear,
        string companyKey,
        string entityType,
        IEnumerable<(string SourceKey, string ContentHash)> fingerprints,
        string status,
        string responseSummary)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = DateTime.UtcNow.ToString("O");

        foreach (var item in fingerprints)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO TallyImportFingerprints
                (
                    ClientId, FinancialYear, CompanyKey, EntityType, SourceKey,
                    ContentHash, Status, ResponseSummary, FirstSeenUtc, LastSeenUtc, SeenCount
                )
                VALUES
                (
                    $ClientId, $FinancialYear, $CompanyKey, $EntityType, $SourceKey,
                    $ContentHash, $Status, $ResponseSummary, $Now, $Now, 1
                )
                ON CONFLICT(ClientId, FinancialYear, CompanyKey, EntityType, SourceKey, ContentHash)
                DO UPDATE SET
                    Status = excluded.Status,
                    ResponseSummary = excluded.ResponseSummary,
                    LastSeenUtc = excluded.LastSeenUtc,
                    SeenCount = TallyImportFingerprints.SeenCount + 1;
                """;
            command.Parameters.AddWithValue("$ClientId", clientId);
            command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
            command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
            command.Parameters.AddWithValue("$EntityType", entityType.Trim());
            command.Parameters.AddWithValue("$SourceKey", item.SourceKey.Trim());
            command.Parameters.AddWithValue("$ContentHash", item.ContentHash.Trim());
            command.Parameters.AddWithValue("$Status", status.Trim());
            command.Parameters.AddWithValue("$ResponseSummary", responseSummary.Trim());
            command.Parameters.AddWithValue("$Now", now);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static readonly string LinkSelectSql =
        """
        SELECT l.Id, l.ClientId, COALESCE(c.ClientCode, ''), COALESCE(c.ClientName, ''),
               l.CompanyKey, l.CompanyName, l.CompanyNumber, l.Gstin, l.StateName,
               l.BooksFrom, l.StartingFrom, l.FinancialYear, l.LinkedUtc, l.UpdatedUtc,
               l.LastSeenUtc, l.LastMasterSyncUtc, l.LastReportRefreshUtc, l.LastChangeToken,
               l.GroupCount, l.LedgerCount, l.VoucherTypeCount, l.StockItemCount,
               l.UnitCount, l.GodownCount, l.VoucherCount, l.MasterCount,
               l.DuplicateMasterCount, l.ConflictingMasterCount,
               l.DuplicateVoucherCount, l.ConflictingVoucherCount,
               l.BankImportFrom, l.BankImportTo, l.LastSyncStatus, l.LastError
        FROM TallyClientLinks l
        LEFT JOIN Clients c ON c.Id = l.ClientId
        """;

    private static TallyClientLink ReadLink(SqliteDataReader reader) =>
        new()
        {
            Id = reader.GetInt64(0),
            ClientId = reader.GetInt64(1),
            ClientCode = reader.GetString(2),
            ClientName = reader.GetString(3),
            CompanyKey = reader.GetString(4),
            CompanyName = reader.GetString(5),
            CompanyNumber = reader.GetString(6),
            Gstin = reader.GetString(7),
            StateName = reader.GetString(8),
            BooksFrom = reader.GetString(9),
            StartingFrom = reader.GetString(10),
            FinancialYear = reader.GetString(11),
            LinkedUtc = ParseDate(reader.GetString(12)),
            UpdatedUtc = ParseDate(reader.GetString(13)),
            LastSeenUtc = ParseDate(reader.GetString(14)),
            LastMasterSyncUtc = ParseDate(reader.GetString(15)),
            LastReportRefreshUtc = ParseDate(reader.GetString(16)),
            LastChangeToken = reader.GetString(17),
            GroupCount = reader.GetInt32(18),
            LedgerCount = reader.GetInt32(19),
            VoucherTypeCount = reader.GetInt32(20),
            StockItemCount = reader.GetInt32(21),
            UnitCount = reader.GetInt32(22),
            GodownCount = reader.GetInt32(23),
            VoucherCount = reader.GetInt32(24),
            MasterCount = reader.GetInt32(25),
            DuplicateMasterCount = reader.GetInt32(26),
            ConflictingMasterCount = reader.GetInt32(27),
            DuplicateVoucherCount = reader.GetInt32(28),
            ConflictingVoucherCount = reader.GetInt32(29),
            BankImportFrom = ParseNullableDate(reader.GetString(30)),
            BankImportTo = ParseNullableDate(reader.GetString(31)),
            LastSyncStatus = reader.GetString(32),
            LastError = reader.GetString(33)
        };

    public int DeleteLegacyTallyConvertedBankStatementLinks(string companyKey, long clientId, string financialYear)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM TallyBankStatementLinks
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
              AND TransferMatchId LIKE 'TALLYBTX|%'
              AND Status='Matched - imported Bank Statement transaction retired; Tally retained';
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        return command.ExecuteNonQuery();
    }

    public TallyBankStatementLinkRecord? GetBankStatementLink(string companyKey, long clientId, string financialYear, string transferMatchId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT ClientId,FinancialYear,CompanyKey,TransferMatchId,SourceTransactionId,TargetTransactionId,TransactionDate,
                   TallyMasterId,TallyAlterId,PostingSequence,ConvertedBankLedgerMasterId,ConvertedBankLedgerGuid,ConvertedBankLedgerAlterId,
                   SourceBankLedgerMasterId,TargetBankLedgerMasterId,OriginalVoucherType,OriginalReference,OriginalNarration,
                   OriginalDebitLedgers,OriginalCreditLedgers,OriginalAmount,FinalVoucherType,FinalDebitLedger,FinalCreditLedger,
                   MatchEvidence,Status,CreatedUtc,UpdatedUtc
            FROM TallyBankStatementLinks
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey AND TransferMatchId=$TransferMatchId
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        command.Parameters.AddWithValue("$TransferMatchId", transferMatchId.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBankStatementLink(reader) : null;
    }

    public IReadOnlyList<TallyBankStatementLinkRecord> GetBankStatementLinks(string companyKey, long clientId, string financialYear)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT ClientId,FinancialYear,CompanyKey,TransferMatchId,SourceTransactionId,TargetTransactionId,TransactionDate,
                   TallyMasterId,TallyAlterId,PostingSequence,ConvertedBankLedgerMasterId,ConvertedBankLedgerGuid,ConvertedBankLedgerAlterId,
                   SourceBankLedgerMasterId,TargetBankLedgerMasterId,OriginalVoucherType,OriginalReference,OriginalNarration,
                   OriginalDebitLedgers,OriginalCreditLedgers,OriginalAmount,FinalVoucherType,FinalDebitLedger,FinalCreditLedger,
                   MatchEvidence,Status,CreatedUtc,UpdatedUtc
            FROM TallyBankStatementLinks
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND CompanyKey=$CompanyKey
            ORDER BY UpdatedUtc DESC, TransferMatchId;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());
        using var reader = command.ExecuteReader();
        var rows = new List<TallyBankStatementLinkRecord>();
        while (reader.Read()) rows.Add(ReadBankStatementLink(reader));
        return rows;
    }

    public void UpsertBankStatementLink(TallyBankStatementLinkRecord record)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO TallyBankStatementLinks
            (ClientId,FinancialYear,CompanyKey,TransferMatchId,SourceTransactionId,TargetTransactionId,TransactionDate,TallyMasterId,TallyAlterId,
             PostingSequence,ConvertedBankLedgerMasterId,ConvertedBankLedgerGuid,ConvertedBankLedgerAlterId,SourceBankLedgerMasterId,TargetBankLedgerMasterId,
             OriginalVoucherType,OriginalReference,OriginalNarration,OriginalDebitLedgers,OriginalCreditLedgers,OriginalAmount,
             FinalVoucherType,FinalDebitLedger,FinalCreditLedger,MatchEvidence,Status,CreatedUtc,UpdatedUtc)
            VALUES
            ($ClientId,$FinancialYear,$CompanyKey,$TransferMatchId,$SourceTransactionId,$TargetTransactionId,$TransactionDate,$TallyMasterId,$TallyAlterId,
             $PostingSequence,$ConvertedBankLedgerMasterId,$ConvertedBankLedgerGuid,$ConvertedBankLedgerAlterId,$SourceBankLedgerMasterId,$TargetBankLedgerMasterId,
             $OriginalVoucherType,$OriginalReference,$OriginalNarration,$OriginalDebitLedgers,$OriginalCreditLedgers,$OriginalAmount,
             $FinalVoucherType,$FinalDebitLedger,$FinalCreditLedger,$MatchEvidence,$Status,$CreatedUtc,$UpdatedUtc)
            ON CONFLICT(ClientId,FinancialYear,CompanyKey,TransferMatchId) DO UPDATE SET
              SourceTransactionId=excluded.SourceTransactionId,TargetTransactionId=excluded.TargetTransactionId,
              TransactionDate=CASE WHEN TRIM(TransactionDate)='' AND TRIM(excluded.TransactionDate)<>'' THEN excluded.TransactionDate ELSE TransactionDate END,
              TallyMasterId=excluded.TallyMasterId,TallyAlterId=excluded.TallyAlterId,
              PostingSequence=CASE WHEN excluded.PostingSequence>0 THEN excluded.PostingSequence ELSE PostingSequence END,
              ConvertedBankLedgerMasterId=CASE WHEN TRIM(excluded.ConvertedBankLedgerMasterId)<>'' THEN excluded.ConvertedBankLedgerMasterId ELSE ConvertedBankLedgerMasterId END,
              ConvertedBankLedgerGuid=CASE WHEN TRIM(excluded.ConvertedBankLedgerGuid)<>'' THEN excluded.ConvertedBankLedgerGuid ELSE ConvertedBankLedgerGuid END,
              ConvertedBankLedgerAlterId=CASE WHEN excluded.ConvertedBankLedgerAlterId>0 THEN excluded.ConvertedBankLedgerAlterId ELSE ConvertedBankLedgerAlterId END,
              SourceBankLedgerMasterId=CASE WHEN TRIM(excluded.SourceBankLedgerMasterId)<>'' THEN excluded.SourceBankLedgerMasterId ELSE SourceBankLedgerMasterId END,
              TargetBankLedgerMasterId=CASE WHEN TRIM(excluded.TargetBankLedgerMasterId)<>'' THEN excluded.TargetBankLedgerMasterId ELSE TargetBankLedgerMasterId END,
              -- Preserve the first captured pre-AAH Tally voucher snapshot permanently. Completion 29
              -- may safely fill only fields that older builds captured as blank/zero; a populated
              -- original field is never overwritten by a later already-altered Tally voucher.
              OriginalNarration=CASE WHEN TRIM(OriginalNarration)='' AND TRIM(excluded.OriginalNarration)<>'' THEN excluded.OriginalNarration ELSE OriginalNarration END,
              OriginalDebitLedgers=CASE WHEN TRIM(OriginalDebitLedgers)='' AND TRIM(excluded.OriginalDebitLedgers)<>'' THEN excluded.OriginalDebitLedgers ELSE OriginalDebitLedgers END,
              OriginalCreditLedgers=CASE WHEN TRIM(OriginalCreditLedgers)='' AND TRIM(excluded.OriginalCreditLedgers)<>'' THEN excluded.OriginalCreditLedgers ELSE OriginalCreditLedgers END,
              OriginalAmount=CASE WHEN ABS(OriginalAmount)<0.000001 AND ABS(excluded.OriginalAmount)>=0.000001 THEN excluded.OriginalAmount ELSE OriginalAmount END,
              FinalVoucherType=excluded.FinalVoucherType,FinalDebitLedger=excluded.FinalDebitLedger,
              FinalCreditLedger=excluded.FinalCreditLedger,MatchEvidence=excluded.MatchEvidence,
              Status=excluded.Status,UpdatedUtc=excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$ClientId", record.ClientId);
        command.Parameters.AddWithValue("$FinancialYear", record.FinancialYear.Trim());
        command.Parameters.AddWithValue("$CompanyKey", record.CompanyKey.Trim());
        command.Parameters.AddWithValue("$TransferMatchId", record.TransferMatchId.Trim());
        command.Parameters.AddWithValue("$SourceTransactionId", record.SourceTransactionId);
        command.Parameters.AddWithValue("$TargetTransactionId", record.TargetTransactionId);
        command.Parameters.AddWithValue("$TransactionDate", record.TransactionDate == default ? string.Empty : record.TransactionDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$TallyMasterId", record.TallyMasterId.Trim());
        command.Parameters.AddWithValue("$TallyAlterId", record.TallyAlterId.Trim());
        command.Parameters.AddWithValue("$PostingSequence", record.PostingSequence);
        command.Parameters.AddWithValue("$ConvertedBankLedgerMasterId", record.ConvertedBankLedgerMasterId.Trim());
        command.Parameters.AddWithValue("$ConvertedBankLedgerGuid", record.ConvertedBankLedgerGuid.Trim());
        command.Parameters.AddWithValue("$ConvertedBankLedgerAlterId", record.ConvertedBankLedgerAlterId);
        command.Parameters.AddWithValue("$SourceBankLedgerMasterId", record.SourceBankLedgerMasterId.Trim());
        command.Parameters.AddWithValue("$TargetBankLedgerMasterId", record.TargetBankLedgerMasterId.Trim());
        command.Parameters.AddWithValue("$OriginalVoucherType", record.OriginalVoucherType.Trim());
        command.Parameters.AddWithValue("$OriginalReference", record.OriginalReference.Trim());
        command.Parameters.AddWithValue("$OriginalNarration", record.OriginalNarration.Trim());
        command.Parameters.AddWithValue("$OriginalDebitLedgers", record.OriginalDebitLedgers.Trim());
        command.Parameters.AddWithValue("$OriginalCreditLedgers", record.OriginalCreditLedgers.Trim());
        command.Parameters.AddWithValue("$OriginalAmount", record.OriginalAmount);
        command.Parameters.AddWithValue("$FinalVoucherType", record.FinalVoucherType.Trim());
        command.Parameters.AddWithValue("$FinalDebitLedger", record.FinalDebitLedger.Trim());
        command.Parameters.AddWithValue("$FinalCreditLedger", record.FinalCreditLedger.Trim());
        command.Parameters.AddWithValue("$MatchEvidence", record.MatchEvidence.Trim());
        command.Parameters.AddWithValue("$Status", record.Status.Trim());
        command.Parameters.AddWithValue("$CreatedUtc", (record.CreatedUtc == default ? DateTime.UtcNow : record.CreatedUtc).ToString("O"));
        command.Parameters.AddWithValue("$UpdatedUtc", (record.UpdatedUtc == default ? DateTime.UtcNow : record.UpdatedUtc).ToString("O"));
        command.ExecuteNonQuery();
    }

    private static TallyBankStatementLinkRecord ReadBankStatementLink(SqliteDataReader reader) => new()
    {
        ClientId=reader.GetInt64(0), FinancialYear=reader.GetString(1), CompanyKey=reader.GetString(2), TransferMatchId=reader.GetString(3),
        SourceTransactionId=reader.GetInt64(4), TargetTransactionId=reader.GetInt64(5), TransactionDate=ParseNullableDate(reader.GetString(6)) ?? DateTime.MinValue,
        TallyMasterId=reader.GetString(7), TallyAlterId=reader.GetString(8), PostingSequence=reader.GetInt32(9),
        ConvertedBankLedgerMasterId=reader.GetString(10), ConvertedBankLedgerGuid=reader.GetString(11), ConvertedBankLedgerAlterId=reader.GetInt64(12),
        SourceBankLedgerMasterId=reader.GetString(13), TargetBankLedgerMasterId=reader.GetString(14), OriginalVoucherType=reader.GetString(15), OriginalReference=reader.GetString(16), OriginalNarration=reader.GetString(17),
        OriginalDebitLedgers=reader.GetString(18), OriginalCreditLedgers=reader.GetString(19), OriginalAmount=Convert.ToDecimal(reader.GetValue(20)), FinalVoucherType=reader.GetString(21),
        FinalDebitLedger=reader.GetString(22), FinalCreditLedger=reader.GetString(23), MatchEvidence=reader.GetString(24), Status=reader.GetString(25),
        CreatedUtc=ParseDate(reader.GetString(26)), UpdatedUtc=ParseDate(reader.GetString(27))
    };

    private static TallyVoucherIndexRecord ReadVoucher(SqliteDataReader reader) =>
        new()
        {
            CompanyKey = reader.GetString(0),
            FinancialYear = reader.GetString(1),
            MasterId = reader.GetString(2),
            AlterId = reader.GetString(3),
            Guid = reader.GetString(4),
            VoucherDate = ParseNullableDate(reader.GetString(5)),
            VoucherType = reader.GetString(6),
            VoucherNumber = reader.GetString(7),
            Reference = reader.GetString(8),
            PartyLedger = reader.GetString(9),
            DebitLedgers = reader.GetString(10),
            CreditLedgers = reader.GetString(11),
            Amount = Convert.ToDecimal(reader.GetDouble(12)),
            Narration = reader.GetString(13),
            ContentHash = reader.GetString(14),
            LastSeenUtc = ParseDate(reader.GetString(15))
        };

    private static void AddCompanyParameters(
        SqliteCommand command,
        long clientId,
        TallyCompanyInfo company,
        string now)
    {
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$CompanyKey", company.CompanyKey.Trim());
        command.Parameters.AddWithValue("$CompanyName", company.Name.Trim());
        command.Parameters.AddWithValue("$CompanyNumber", company.CompanyNumber.Trim());
        command.Parameters.AddWithValue("$Gstin", company.Gstin.Trim());
        command.Parameters.AddWithValue("$StateName", company.StateName.Trim());
        command.Parameters.AddWithValue("$BooksFrom", company.BooksFrom.Trim());
        command.Parameters.AddWithValue("$StartingFrom", company.StartingFrom.Trim());
        command.Parameters.AddWithValue("$FinancialYear", company.FinancialYear.Trim());
        command.Parameters.AddWithValue("$LinkedUtc", now);
        command.Parameters.AddWithValue("$UpdatedUtc", now);
        command.Parameters.AddWithValue("$LastSeenUtc", now);
        command.Parameters.AddWithValue("$LastChangeToken", company.ChangeToken.Trim());
        command.Parameters.AddWithValue("$GroupCount", company.GroupCount);
        command.Parameters.AddWithValue("$LedgerCount", company.LedgerCount);
        command.Parameters.AddWithValue("$VoucherTypeCount", company.VoucherTypeCount);
        command.Parameters.AddWithValue("$StockItemCount", company.StockItemCount);
        command.Parameters.AddWithValue("$UnitCount", company.UnitCount);
        command.Parameters.AddWithValue("$GodownCount", company.GodownCount);
        command.Parameters.AddWithValue("$VoucherCount", company.VoucherCount);
    }

    internal static string CompressPayload(string plainText)
    {
        if (string.IsNullOrEmpty(plainText) ||
            plainText.Length < MinCompressLength ||
            plainText.StartsWith(GzipPayloadPrefix, StringComparison.Ordinal))
        {
            return plainText;
        }

        var rawBytes = Encoding.UTF8.GetBytes(plainText);
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(rawBytes, 0, rawBytes.Length);
        var encoded = GzipPayloadPrefix + Convert.ToBase64String(ms.ToArray());
        return encoded.Length < plainText.Length ? encoded : plainText;
    }

    internal static string DecompressPayload(string stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(GzipPayloadPrefix, StringComparison.Ordinal))
            return stored;

        var compressedBytes = Convert.FromBase64String(stored.Substring(GzipPayloadPrefix.Length));
        using var input = new MemoryStream(compressedBytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    public static TallyAuthorityCompactionResult RunStartupAuthorityCompressionIfNeeded(string? databasePath = null)
    {
        var dbPath = string.IsNullOrWhiteSpace(databasePath)
            ? ApplicationDataPaths.DatabasePath
            : Path.GetFullPath(databasePath);
        if (!File.Exists(dbPath))
            return new TallyAuthorityCompactionResult(0, 0, 0, 0, false, "Database not present.");

        var bytesBefore = new FileInfo(dbPath).Length;
        SqliteConnection? connection = null;
        try
        {
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 15
            }.ToString());
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=15000;";
                pragma.ExecuteNonQuery();
            }

            EnsureAuthorityMaintenanceStateTable(connection);

            long compressedVouchers = 0;
            long compressedReports = 0;
            if (!HasAuthorityMaintenanceMarker(connection, "FIX-TALLY-AUTHORITY-GZIP-COMPACT-V1"))
            {
                if (AuthorityTableExists(connection, "TallyVoucherXmlAuthority"))
                    compressedVouchers = CompressAuthorityTable(connection, "TallyVoucherXmlAuthority", "OriginalXml", batchSize: 500);
                if (AuthorityTableExists(connection, "TallyReportAuthority"))
                    compressedReports = CompressAuthorityTable(connection, "TallyReportAuthority", "SnapshotJson", batchSize: 10);
                TrySetAuthorityMaintenanceMarker(connection, "FIX-TALLY-AUTHORITY-GZIP-COMPACT-V1");
            }

            var vacuumed = false;
            if (!HasAuthorityMaintenanceMarker(connection, "FIX-TALLY-AUTHORITY-VACUUM-V1"))
            {
                var (didVacuum, canMarkDone) = TryVacuumAuthorityFreelistIfNeeded(connection, dbPath);
                vacuumed = didVacuum;
                if (canMarkDone)
                    TrySetAuthorityMaintenanceMarker(connection, "FIX-TALLY-AUTHORITY-VACUUM-V1");
            }

            var bytesAfter = File.Exists(dbPath) ? new FileInfo(dbPath).Length : bytesBefore;
            return new TallyAuthorityCompactionResult(
                compressedVouchers,
                compressedReports,
                bytesBefore,
                bytesAfter,
                vacuumed,
                $"Startup Tally authority compression completed (vouchers={compressedVouchers:N0}, reports={compressedReports:N0}, vacuumed={vacuumed}, bytes={bytesBefore:N0}->{bytesAfter:N0}).");
        }
        catch (Exception exception)
        {
            TryWriteAuthorityMaintenanceLog($"RunStartupAuthorityCompressionIfNeeded error: {exception.Message}");
            var currentBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : bytesBefore;
            return new TallyAuthorityCompactionResult(0, 0, bytesBefore, currentBytes, false, exception.Message);
        }
        finally
        {
            if (connection is not null)
            {
                try { connection.Close(); } catch { }
                try { SqliteConnection.ClearPool(connection); } catch { }
                connection.Dispose();
            }
        }
    }

    private static long CompressAuthorityTable(SqliteConnection connection, string table, string column, int batchSize)
    {
        long compressedCount = 0;
        long lastRowId = 0;
        while (true)
        {
            var batch = new List<(long RowId, string PlainText)>(batchSize);
            using (var select = connection.CreateCommand())
            {
                select.CommandText =
                    $"SELECT rowid, {column} FROM {table} " +
                    $"WHERE rowid > $LastRowId AND LENGTH({column}) >= $MinLen AND {column} NOT LIKE $PrefixLike " +
                    $"ORDER BY rowid ASC LIMIT $Limit;";
                select.Parameters.AddWithValue("$LastRowId", lastRowId);
                select.Parameters.AddWithValue("$MinLen", MinCompressLength);
                select.Parameters.AddWithValue("$PrefixLike", GzipPayloadPrefix + "%");
                select.Parameters.AddWithValue("$Limit", batchSize);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    var rowId = reader.GetInt64(0);
                    var value = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    batch.Add((rowId, value));
                    lastRowId = rowId;
                }
            }

            if (batch.Count == 0) break;

            using var tx = connection.BeginTransaction();
            foreach (var (rowId, plain) in batch)
            {
                var compressed = CompressPayload(plain);
                if (ReferenceEquals(compressed, plain) || compressed.Equals(plain, StringComparison.Ordinal))
                    continue;

                using var update = connection.CreateCommand();
                update.Transaction = tx;
                update.CommandText = $"UPDATE {table} SET {column}=$Compressed WHERE rowid=$RowId;";
                update.Parameters.AddWithValue("$Compressed", compressed);
                update.Parameters.AddWithValue("$RowId", rowId);
                compressedCount += update.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return compressedCount;
    }

    private static (bool Vacuumed, bool CanMarkDone) TryVacuumAuthorityFreelistIfNeeded(SqliteConnection connection, string dbPath)
    {
        long pageSize, pageCount, freelistCount;
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA page_size;";
            pageSize = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            cmd.CommandText = "PRAGMA page_count;";
            pageCount = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            cmd.CommandText = "PRAGMA freelist_count;";
            freelistCount = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var freedBytes = freelistCount * pageSize;
        if (freedBytes < 32L * 1024 * 1024) return (false, true);

        var liveBytes = Math.Max(0L, pageCount - freelistCount) * pageSize;
        var root = Path.GetPathRoot(Path.GetFullPath(dbPath));
        if (!string.IsNullOrWhiteSpace(root))
        {
            var available = new DriveInfo(root).AvailableFreeSpace;
            var required = Math.Max(liveBytes * 2L, 512L * 1024 * 1024) + 512L * 1024 * 1024;
            if (available < required)
            {
                TryWriteAuthorityMaintenanceLog(
                    $"Skipping Tally authority VACUUM on {dbPath}: available free space {available:N0} bytes < required {required:N0} bytes.");
                return (false, false);
            }
        }

        using (var vac = connection.CreateCommand())
        {
            vac.CommandTimeout = 300;
            vac.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
            vac.ExecuteNonQuery();
        }
        return (true, true);
    }

    private static bool AuthorityTableExists(
        SqliteConnection connection,
        string tableName,
        SqliteTransaction? transaction = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$Name LIMIT 1);";
        cmd.Parameters.AddWithValue("$Name", tableName);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static void EnsureAuthorityMaintenanceStateTable(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE IF NOT EXISTS FinanceMaintenanceState (RepairKey TEXT PRIMARY KEY, CompletedUtc TEXT NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    private static bool HasAuthorityMaintenanceMarker(SqliteConnection connection, string key)
    {
        if (!AuthorityTableExists(connection, "FinanceMaintenanceState")) return false;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM FinanceMaintenanceState WHERE RepairKey=$Key LIMIT 1);";
        cmd.Parameters.AddWithValue("$Key", key);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static void TrySetAuthorityMaintenanceMarker(SqliteConnection connection, string key)
    {
        if (!AuthorityTableExists(connection, "FinanceMaintenanceState")) return;
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "INSERT INTO FinanceMaintenanceState(RepairKey,CompletedUtc) VALUES($Key,$Utc) " +
            "ON CONFLICT(RepairKey) DO UPDATE SET CompletedUtc=excluded.CompletedUtc;";
        cmd.Parameters.AddWithValue("$Key", key);
        cmd.Parameters.AddWithValue("$Utc", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private static void TryWriteAuthorityMaintenanceLog(string message)
    {
        try
        {
            var logFolder = Path.Combine(ApplicationDataPaths.RootFolder, "Logs");
            Directory.CreateDirectory(logFolder);
            File.AppendAllText(
                Path.Combine(logFolder, "storage-maintenance.log"),
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {message}{Environment.NewLine}");
        }
        catch { }
    }

    private SqliteConnection OpenConnection()
    {
        return SqliteConnectionPolicy.Open(_connectionString);
    }

    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, out var parsed)
            ? parsed
            : DateTime.MinValue;

    private static DateTime? ParseNullableDate(string value) =>
        DateTime.TryParse(value, out var parsed)
            ? parsed
            : null;
}
