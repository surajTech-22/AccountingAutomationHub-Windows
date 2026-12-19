using System.Collections.Concurrent;
using System.Text.Json;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

public sealed class SqliteLedgerVerificationRepository : ILedgerVerificationRepository
{
    private static readonly ConcurrentDictionary<string, byte> InitializedConnections = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _connectionString;

    public SqliteLedgerVerificationRepository() : this(ApplicationDataPaths.DatabasePath) { }

    public SqliteLedgerVerificationRepository(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        ApplicationDataPaths.EnsureFolders();
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
    }

    public void Initialize()
    {
        if (InitializedConnections.ContainsKey(_connectionString)) return;
        SqliteSchemaInitializationGate.RunOnce(
            $"{nameof(SqliteLedgerVerificationRepository)}:{_connectionString}",
            _connectionString,
            InitializeSchemaCore);
        InitializedConnections[_connectionString] = 1;
    }

    private void InitializeSchemaCore()
    {
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS PartyStatementFormatProfiles (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                LayoutSignature TEXT NOT NULL COLLATE NOCASE UNIQUE,
                VendorNameKey TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                VendorGstin TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                DisplayName TEXT NOT NULL DEFAULT '',
                Perspective INTEGER NOT NULL DEFAULT 1,
                ProfileJson TEXT NOT NULL DEFAULT '{}',
                ConfirmedUseCount INTEGER NOT NULL DEFAULT 1,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_PartyStatementFormatProfiles_Vendor
                ON PartyStatementFormatProfiles(VendorGstin, VendorNameKey);

            CREATE TABLE IF NOT EXISTS PartyStatementNarrationRules (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                VendorGstinOrKey TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                NormalizedPattern TEXT NOT NULL COLLATE NOCASE,
                SampleRemarks TEXT NOT NULL DEFAULT '',
                StatementVoucherType TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                Bucket INTEGER NOT NULL DEFAULT 12,
                ActionKind INTEGER NOT NULL DEFAULT 2,
                TargetLedger TEXT NOT NULL DEFAULT '',
                HitCount INTEGER NOT NULL DEFAULT 1,
                IsUserConfirmed INTEGER NOT NULL DEFAULT 0,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PartyStatementNarrationRules_Key
                ON PartyStatementNarrationRules(VendorGstinOrKey, NormalizedPattern, StatementVoucherType);

            CREATE TABLE IF NOT EXISTS PartyLedgerVerifications (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL COLLATE NOCASE,
                PartyLedgerName TEXT NOT NULL COLLATE NOCASE,
                FileName TEXT NOT NULL DEFAULT '',
                StatementClosing REAL NOT NULL DEFAULT 0,
                AahClosing REAL NOT NULL DEFAULT 0,
                TallyClosing REAL NOT NULL DEFAULT 0,
                UnexplainedDifference REAL NOT NULL DEFAULT 0,
                ResolvedRowKeysJson TEXT NOT NULL DEFAULT '[]',
                ResultJson TEXT NOT NULL,
                VerifiedUtc TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PartyLedgerVerifications_Party
                ON PartyLedgerVerifications(ClientId, FinancialYear, PartyLedgerName);
            """;
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<PartyStatementFormatProfile> GetFormatProfiles()
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, ProfileJson, ConfirmedUseCount, UpdatedUtc FROM PartyStatementFormatProfiles ORDER BY UpdatedUtc DESC;";
        using var reader = command.ExecuteReader();
        var list = new List<PartyStatementFormatProfile>();
        while (reader.Read())
        {
            var json = reader.GetString(1);
            var profile = JsonSerializer.Deserialize<PartyStatementFormatProfile>(json, JsonOptions) ?? new PartyStatementFormatProfile();
            profile.PersistentId = reader.GetInt64(0);
            profile.ConfirmedUseCount = reader.GetInt32(2);
            list.Add(profile);
        }
        return list;
    }

    public PartyStatementFormatProfile? FindBestFormatProfile(string layoutSignature, string vendorNameKey, string vendorGstin)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, ProfileJson, ConfirmedUseCount
            FROM PartyStatementFormatProfiles
            WHERE LayoutSignature = $Sig
               OR ($Gstin <> '' AND VendorGstin = $Gstin)
               OR ($VKey <> '' AND VendorNameKey = $VKey)
            ORDER BY
                CASE WHEN LayoutSignature = $Sig THEN 0
                     WHEN $Gstin <> '' AND VendorGstin = $Gstin THEN 1
                     ELSE 2 END,
                ConfirmedUseCount DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$Sig", layoutSignature ?? string.Empty);
        command.Parameters.AddWithValue("$Gstin", vendorGstin ?? string.Empty);
        command.Parameters.AddWithValue("$VKey", vendorNameKey ?? string.Empty);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var profile = JsonSerializer.Deserialize<PartyStatementFormatProfile>(reader.GetString(1), JsonOptions);
        if (profile is null) return null;
        profile.PersistentId = reader.GetInt64(0);
        profile.ConfirmedUseCount = reader.GetInt32(2);
        return profile;
    }

    public void SaveFormatProfile(PartyStatementFormatProfile profile)
    {
        Initialize();
        profile.UpdatedUtc = DateTime.UtcNow;
        var json = JsonSerializer.Serialize(profile, JsonOptions);
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO PartyStatementFormatProfiles
                (LayoutSignature, VendorNameKey, VendorGstin, DisplayName, Perspective, ProfileJson, ConfirmedUseCount, UpdatedUtc)
            VALUES
                ($Sig, $VKey, $Gstin, $Display, $Persp, $Json, $Hits, $Utc)
            ON CONFLICT(LayoutSignature) DO UPDATE SET
                VendorNameKey = CASE WHEN excluded.VendorNameKey <> '' THEN excluded.VendorNameKey ELSE PartyStatementFormatProfiles.VendorNameKey END,
                VendorGstin = CASE WHEN excluded.VendorGstin <> '' THEN excluded.VendorGstin ELSE PartyStatementFormatProfiles.VendorGstin END,
                DisplayName = excluded.DisplayName,
                Perspective = excluded.Perspective,
                ProfileJson = excluded.ProfileJson,
                ConfirmedUseCount = PartyStatementFormatProfiles.ConfirmedUseCount + 1,
                UpdatedUtc = excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$Sig", profile.LayoutSignature);
        command.Parameters.AddWithValue("$VKey", profile.VendorNameKey);
        command.Parameters.AddWithValue("$Gstin", profile.VendorGstin);
        command.Parameters.AddWithValue("$Display", profile.DisplayName);
        command.Parameters.AddWithValue("$Persp", (int)profile.Perspective);
        command.Parameters.AddWithValue("$Json", json);
        command.Parameters.AddWithValue("$Hits", Math.Max(1, profile.ConfirmedUseCount));
        command.Parameters.AddWithValue("$Utc", profile.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<PartyStatementNarrationRule> GetNarrationRules(string? vendorGstinOrKey = null)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(vendorGstinOrKey)
            ? "SELECT Id, VendorGstinOrKey, NormalizedPattern, SampleRemarks, StatementVoucherType, Bucket, ActionKind, TargetLedger, HitCount, IsUserConfirmed, UpdatedUtc FROM PartyStatementNarrationRules ORDER BY IsUserConfirmed DESC, HitCount DESC;"
            : "SELECT Id, VendorGstinOrKey, NormalizedPattern, SampleRemarks, StatementVoucherType, Bucket, ActionKind, TargetLedger, HitCount, IsUserConfirmed, UpdatedUtc FROM PartyStatementNarrationRules WHERE VendorGstinOrKey = $VKey OR VendorGstinOrKey = '' ORDER BY CASE WHEN VendorGstinOrKey = $VKey THEN 0 ELSE 1 END, IsUserConfirmed DESC, HitCount DESC;";
        if (!string.IsNullOrWhiteSpace(vendorGstinOrKey))
            command.Parameters.AddWithValue("$VKey", vendorGstinOrKey.Trim());

        using var reader = command.ExecuteReader();
        var list = new List<PartyStatementNarrationRule>();
        while (reader.Read())
        {
            _ = DateTime.TryParse(reader.GetString(10), null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt);
            list.Add(new PartyStatementNarrationRule
            {
                PersistentId = reader.GetInt64(0),
                VendorGstinOrKey = reader.GetString(1),
                NormalizedPattern = reader.GetString(2),
                SampleRemarks = reader.GetString(3),
                StatementVoucherType = reader.GetString(4),
                Bucket = (DiscrepancyBucketKind)reader.GetInt32(5),
                ActionKind = (DirectVoucherActionKind)reader.GetInt32(6),
                TargetLedger = reader.GetString(7),
                HitCount = reader.GetInt32(8),
                IsUserConfirmed = reader.GetInt32(9) != 0,
                UpdatedUtc = dt
            });
        }
        return list;
    }

    public void SaveNarrationRule(PartyStatementNarrationRule rule)
    {
        Initialize();
        rule.UpdatedUtc = DateTime.UtcNow;
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO PartyStatementNarrationRules
                (VendorGstinOrKey, NormalizedPattern, SampleRemarks, StatementVoucherType, Bucket, ActionKind, TargetLedger, HitCount, IsUserConfirmed, UpdatedUtc)
            VALUES
                ($VKey, $Pattern, $Sample, $VType, $Bucket, $Action, $Target, $Hits, $Confirmed, $Utc)
            ON CONFLICT(VendorGstinOrKey, NormalizedPattern, StatementVoucherType) DO UPDATE SET
                SampleRemarks = CASE WHEN excluded.SampleRemarks <> '' THEN excluded.SampleRemarks ELSE PartyStatementNarrationRules.SampleRemarks END,
                Bucket = excluded.Bucket,
                ActionKind = excluded.ActionKind,
                TargetLedger = CASE WHEN excluded.TargetLedger <> '' THEN excluded.TargetLedger ELSE PartyStatementNarrationRules.TargetLedger END,
                HitCount = PartyStatementNarrationRules.HitCount + 1,
                IsUserConfirmed = CASE WHEN excluded.IsUserConfirmed = 1 THEN 1 ELSE PartyStatementNarrationRules.IsUserConfirmed END,
                UpdatedUtc = excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$VKey", rule.VendorGstinOrKey.Trim());
        command.Parameters.AddWithValue("$Pattern", rule.NormalizedPattern.Trim());
        command.Parameters.AddWithValue("$Sample", rule.SampleRemarks.Trim());
        command.Parameters.AddWithValue("$VType", rule.StatementVoucherType.Trim());
        command.Parameters.AddWithValue("$Bucket", (int)rule.Bucket);
        command.Parameters.AddWithValue("$Action", (int)rule.ActionKind);
        command.Parameters.AddWithValue("$Target", rule.TargetLedger.Trim());
        command.Parameters.AddWithValue("$Hits", Math.Max(1, rule.HitCount));
        command.Parameters.AddWithValue("$Confirmed", rule.IsUserConfirmed ? 1 : 0);
        command.Parameters.AddWithValue("$Utc", rule.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void SaveVerificationSnapshot(LedgerVerificationResult result, IEnumerable<string>? resolvedRowKeys = null)
    {
        Initialize();
        var resolvedJson = JsonSerializer.Serialize((resolvedRowKeys ?? result.LineMatches.Where(m => m.IsResolved).Select(m => m.RowKey)).Distinct().ToArray(), JsonOptions);
        var json = JsonSerializer.Serialize(result, JsonOptions);
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO PartyLedgerVerifications
                (ClientId, FinancialYear, PartyLedgerName, FileName, StatementClosing, AahClosing, TallyClosing, UnexplainedDifference, ResolvedRowKeysJson, ResultJson, VerifiedUtc)
            VALUES
                ($ClientId, $Fy, $Party, $File, $StmtClose, $AahClose, $TallyClose, $Unexp, $ResJson, $ResultJson, $Utc)
            ON CONFLICT(ClientId, FinancialYear, PartyLedgerName) DO UPDATE SET
                FileName = excluded.FileName,
                StatementClosing = excluded.StatementClosing,
                AahClosing = excluded.AahClosing,
                TallyClosing = excluded.TallyClosing,
                UnexplainedDifference = excluded.UnexplainedDifference,
                ResolvedRowKeysJson = excluded.ResolvedRowKeysJson,
                ResultJson = excluded.ResultJson,
                VerifiedUtc = excluded.VerifiedUtc;
            """;
        command.Parameters.AddWithValue("$ClientId", result.ClientId);
        command.Parameters.AddWithValue("$Fy", result.FinancialYear.Trim());
        command.Parameters.AddWithValue("$Party", result.PartyLedgerName.Trim());
        command.Parameters.AddWithValue("$File", result.Statement.FileName);
        command.Parameters.AddWithValue("$StmtClose", (double)result.StatementClosingBalance);
        command.Parameters.AddWithValue("$AahClose", (double)result.AahClosingBalance);
        command.Parameters.AddWithValue("$TallyClose", (double)result.TallyClosingBalance);
        command.Parameters.AddWithValue("$Unexp", (double)result.UnexplainedDifference);
        command.Parameters.AddWithValue("$ResJson", resolvedJson);
        command.Parameters.AddWithValue("$ResultJson", json);
        command.Parameters.AddWithValue("$Utc", result.VerifiedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public LedgerVerificationResult? GetLatestVerificationSnapshot(long clientId, string financialYear, string partyLedgerName)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, ResultJson FROM PartyLedgerVerifications WHERE ClientId=$ClientId AND FinancialYear=$Fy AND PartyLedgerName=$Party LIMIT 1;";
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$Party", partyLedgerName.Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var res = JsonSerializer.Deserialize<LedgerVerificationResult>(reader.GetString(1), JsonOptions);
        if (res is not null) res.PersistentId = reader.GetInt64(0);
        return res;
    }

    public IReadOnlyDictionary<string, LedgerVerificationResult> GetLatestSnapshotsByClient(long clientId, string financialYear)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, PartyLedgerName, ResultJson FROM PartyLedgerVerifications WHERE ClientId=$ClientId AND FinancialYear=$Fy;";
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        using var reader = command.ExecuteReader();
        var dict = new Dictionary<string, LedgerVerificationResult>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var res = JsonSerializer.Deserialize<LedgerVerificationResult>(reader.GetString(2), JsonOptions);
            if (res is not null)
            {
                res.PersistentId = reader.GetInt64(0);
                dict[reader.GetString(1)] = res;
            }
        }
        return dict;
    }
}
