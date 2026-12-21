using System.Collections.Concurrent;
using System.Globalization;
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

            CREATE TABLE IF NOT EXISTS PartyLedgerManualLinks (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL COLLATE NOCASE,
                PartyLedgerName TEXT NOT NULL COLLATE NOCASE,
                StatementKey TEXT NOT NULL COLLATE NOCASE,
                TargetSystem TEXT NOT NULL DEFAULT 'AAH' COLLATE NOCASE,
                TargetEntryKey TEXT NOT NULL COLLATE NOCASE,
                Remark TEXT NOT NULL DEFAULT '',
                UpdatedUtc TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PartyLedgerManualLinks_Key
                ON PartyLedgerManualLinks(ClientId, FinancialYear, PartyLedgerName, StatementKey, TargetSystem, TargetEntryKey);

            CREATE TABLE IF NOT EXISTS PartyLedgerRowResolutions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL COLLATE NOCASE,
                PartyLedgerName TEXT NOT NULL COLLATE NOCASE,
                RowKey TEXT NOT NULL COLLATE NOCASE,
                ResolutionKind TEXT NOT NULL DEFAULT 'Reconciled',
                Remark TEXT NOT NULL DEFAULT '',
                UpdatedUtc TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PartyLedgerRowResolutions_Key
                ON PartyLedgerRowResolutions(ClientId, FinancialYear, PartyLedgerName, RowKey);

            CREATE TABLE IF NOT EXISTS PartyLedgerWorkspacePreferences (
                PreferenceKey TEXT PRIMARY KEY COLLATE NOCASE,
                PreferenceJson TEXT NOT NULL DEFAULT '{}',
                UpdatedUtc TEXT NOT NULL
            );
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
            var json = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var profile = TryDeserialize<PartyStatementFormatProfile>(json);
            if (profile is null) continue;
            profile.PersistentId = reader.GetInt64(0);
            profile.ConfirmedUseCount = reader.GetInt32(2);
            if (!reader.IsDBNull(3) &&
                DateTime.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updatedUtc))
            {
                profile.UpdatedUtc = updatedUtc;
            }
            list.Add(profile);
        }
        return list;
    }

    public PartyStatementFormatProfile? FindBestFormatProfile(string layoutSignature, string vendorNameKey, string vendorGstin)
    {
        Initialize();
        var sig = (layoutSignature ?? string.Empty).Trim();
        var vKey = (vendorNameKey ?? string.Empty).Trim();
        var gstin = (vendorGstin ?? string.Empty).Trim();
        if (sig.Length == 0 && vKey.Length == 0 && gstin.Length == 0)
            return null;

        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, ProfileJson, ConfirmedUseCount, UpdatedUtc
            FROM PartyStatementFormatProfiles
            WHERE ($Sig <> '' AND LayoutSignature = $Sig)
               OR ($Gstin <> '' AND VendorGstin = $Gstin)
               OR ($VKey <> '' AND VendorNameKey = $VKey)
            ORDER BY
                CASE WHEN $Sig <> '' AND LayoutSignature = $Sig AND (($Gstin <> '' AND VendorGstin = $Gstin) OR ($VKey <> '' AND VendorNameKey = $VKey)) THEN 0
                     WHEN $Gstin <> '' AND VendorGstin = $Gstin THEN 1
                     WHEN $VKey <> '' AND VendorNameKey = $VKey THEN 2
                     ELSE 3 END,
                ConfirmedUseCount DESC,
                UpdatedUtc DESC;
            """;
        command.Parameters.AddWithValue("$Sig", sig);
        command.Parameters.AddWithValue("$Gstin", gstin);
        command.Parameters.AddWithValue("$VKey", vKey);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var json = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var profile = TryDeserialize<PartyStatementFormatProfile>(json);
            if (profile is null) continue;
            profile.PersistentId = reader.GetInt64(0);
            profile.ConfirmedUseCount = reader.GetInt32(2);
            if (!reader.IsDBNull(3) &&
                DateTime.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updatedUtc))
            {
                profile.UpdatedUtc = updatedUtc;
            }
            return profile;
        }
        return null;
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
        command.Parameters.AddWithValue("$Sig", (profile.LayoutSignature ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$VKey", (profile.VendorNameKey ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Gstin", (profile.VendorGstin ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Display", (profile.DisplayName ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Persp", (int)profile.Perspective);
        command.Parameters.AddWithValue("$Json", json);
        command.Parameters.AddWithValue("$Hits", Math.Max(1, profile.ConfirmedUseCount));
        command.Parameters.AddWithValue("$Utc", profile.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public bool UpdateFormatProfile(PartyStatementFormatProfile profile)
    {
        if (profile.PersistentId <= 0) return false;
        Initialize();
        profile.UpdatedUtc = DateTime.UtcNow;
        var json = JsonSerializer.Serialize(profile, JsonOptions);
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE PartyStatementFormatProfiles
            SET VendorNameKey = $VKey,
                VendorGstin = $Gstin,
                DisplayName = $Display,
                Perspective = $Persp,
                ProfileJson = $Json,
                UpdatedUtc = $Utc
            WHERE Id = $Id;
            """;
        command.Parameters.AddWithValue("$Id", profile.PersistentId);
        command.Parameters.AddWithValue("$VKey", (profile.VendorNameKey ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Gstin", (profile.VendorGstin ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Display", (profile.DisplayName ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Persp", (int)profile.Perspective);
        command.Parameters.AddWithValue("$Json", json);
        command.Parameters.AddWithValue("$Utc", profile.UpdatedUtc.ToString("O"));
        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteFormatProfile(long id)
    {
        if (id <= 0) return false;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PartyStatementFormatProfiles WHERE Id = $Id;";
        command.Parameters.AddWithValue("$Id", id);
        return command.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<PartyStatementNarrationRule> GetNarrationRules(string? vendorGstinOrKey = null)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        var key = (vendorGstinOrKey ?? string.Empty).Trim();
        command.CommandText = key.Length == 0
            ? "SELECT Id, VendorGstinOrKey, NormalizedPattern, SampleRemarks, StatementVoucherType, Bucket, ActionKind, TargetLedger, HitCount, IsUserConfirmed, UpdatedUtc FROM PartyStatementNarrationRules ORDER BY IsUserConfirmed DESC, HitCount DESC;"
            : "SELECT Id, VendorGstinOrKey, NormalizedPattern, SampleRemarks, StatementVoucherType, Bucket, ActionKind, TargetLedger, HitCount, IsUserConfirmed, UpdatedUtc FROM PartyStatementNarrationRules WHERE VendorGstinOrKey = $VKey OR VendorGstinOrKey = '' ORDER BY CASE WHEN VendorGstinOrKey = $VKey THEN 0 ELSE 1 END, IsUserConfirmed DESC, HitCount DESC;";
        if (key.Length > 0)
            command.Parameters.AddWithValue("$VKey", key);

        using var reader = command.ExecuteReader();
        var list = new List<PartyStatementNarrationRule>();
        while (reader.Read())
        {
            var dtText = reader.IsDBNull(10) ? string.Empty : reader.GetString(10);
            _ = DateTime.TryParse(dtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt);
            list.Add(new PartyStatementNarrationRule
            {
                PersistentId = reader.GetInt64(0),
                VendorGstinOrKey = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                NormalizedPattern = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                SampleRemarks = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                StatementVoucherType = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                Bucket = (DiscrepancyBucketKind)reader.GetInt32(5),
                ActionKind = (DirectVoucherActionKind)reader.GetInt32(6),
                TargetLedger = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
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
        command.Parameters.AddWithValue("$VKey", (rule.VendorGstinOrKey ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Pattern", (rule.NormalizedPattern ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Sample", (rule.SampleRemarks ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$VType", (rule.StatementVoucherType ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Bucket", (int)rule.Bucket);
        command.Parameters.AddWithValue("$Action", (int)rule.ActionKind);
        command.Parameters.AddWithValue("$Target", (rule.TargetLedger ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Hits", Math.Max(1, rule.HitCount));
        command.Parameters.AddWithValue("$Confirmed", rule.IsUserConfirmed ? 1 : 0);
        command.Parameters.AddWithValue("$Utc", rule.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public bool UpdateNarrationRule(PartyStatementNarrationRule rule)
    {
        if (rule.PersistentId <= 0) return false;
        Initialize();
        rule.UpdatedUtc = DateTime.UtcNow;
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE PartyStatementNarrationRules
            SET Bucket = $Bucket,
                ActionKind = $Action,
                TargetLedger = $Target,
                SampleRemarks = $Sample,
                IsUserConfirmed = 1,
                UpdatedUtc = $Utc
            WHERE Id = $Id;
            """;
        command.Parameters.AddWithValue("$Id", rule.PersistentId);
        command.Parameters.AddWithValue("$Bucket", (int)rule.Bucket);
        command.Parameters.AddWithValue("$Action", (int)rule.ActionKind);
        command.Parameters.AddWithValue("$Target", (rule.TargetLedger ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Sample", (rule.SampleRemarks ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Utc", rule.UpdatedUtc.ToString("O"));
        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteNarrationRule(long id)
    {
        if (id <= 0) return false;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PartyStatementNarrationRules WHERE Id = $Id;";
        command.Parameters.AddWithValue("$Id", id);
        return command.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<PartyLedgerManualLink> GetManualLinks(long clientId, string financialYear, string partyLedgerName)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(partyLedgerName))
            return [];
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, ClientId, FinancialYear, PartyLedgerName, StatementKey, TargetSystem, TargetEntryKey, Remark, UpdatedUtc
            FROM PartyLedgerManualLinks
            WHERE ClientId = $ClientId AND FinancialYear = $Fy AND PartyLedgerName = $Party
            ORDER BY Id ASC;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$Party", partyLedgerName.Trim());
        using var reader = command.ExecuteReader();
        var list = new List<PartyLedgerManualLink>();
        while (reader.Read())
        {
            var dtText = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);
            _ = DateTime.TryParse(dtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt);
            list.Add(new PartyLedgerManualLink
            {
                PersistentId = reader.GetInt64(0),
                ClientId = reader.GetInt64(1),
                FinancialYear = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                PartyLedgerName = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                StatementKey = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                TargetSystem = reader.IsDBNull(5) ? "AAH" : reader.GetString(5),
                TargetEntryKey = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                Remark = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                UpdatedUtc = dt
            });
        }
        return list;
    }

    public void SaveManualLink(PartyLedgerManualLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.ClientId <= 0 || string.IsNullOrWhiteSpace(link.FinancialYear) ||
            string.IsNullOrWhiteSpace(link.PartyLedgerName) ||
            string.IsNullOrWhiteSpace(link.StatementKey) ||
            string.IsNullOrWhiteSpace(link.TargetEntryKey))
            return;

        Initialize();
        link.UpdatedUtc = DateTime.UtcNow;
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO PartyLedgerManualLinks
                (ClientId, FinancialYear, PartyLedgerName, StatementKey, TargetSystem, TargetEntryKey, Remark, UpdatedUtc)
            VALUES
                ($ClientId, $Fy, $Party, $StmtKey, $TargetSys, $TargetKey, $Remark, $Utc)
            ON CONFLICT(ClientId, FinancialYear, PartyLedgerName, StatementKey, TargetSystem, TargetEntryKey) DO UPDATE SET
                Remark = excluded.Remark,
                UpdatedUtc = excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$ClientId", link.ClientId);
        command.Parameters.AddWithValue("$Fy", link.FinancialYear.Trim());
        command.Parameters.AddWithValue("$Party", link.PartyLedgerName.Trim());
        command.Parameters.AddWithValue("$StmtKey", link.StatementKey.Trim());
        command.Parameters.AddWithValue("$TargetSys", string.IsNullOrWhiteSpace(link.TargetSystem) ? "AAH" : link.TargetSystem.Trim());
        command.Parameters.AddWithValue("$TargetKey", link.TargetEntryKey.Trim());
        command.Parameters.AddWithValue("$Remark", (link.Remark ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Utc", link.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public bool DeleteManualLink(long id)
    {
        if (id <= 0) return false;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PartyLedgerManualLinks WHERE Id = $Id;";
        command.Parameters.AddWithValue("$Id", id);
        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteManualLinksForStatementKey(long clientId, string financialYear, string partyLedgerName, string statementKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(partyLedgerName) || string.IsNullOrWhiteSpace(statementKey))
            return false;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM PartyLedgerManualLinks
            WHERE ClientId = $ClientId AND FinancialYear = $Fy AND PartyLedgerName = $Party AND StatementKey = $StmtKey;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$Party", partyLedgerName.Trim());
        command.Parameters.AddWithValue("$StmtKey", statementKey.Trim());
        return command.ExecuteNonQuery() > 0;
    }

    public IReadOnlyList<PartyLedgerRowResolution> GetRowResolutions(long clientId, string financialYear, string partyLedgerName)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(partyLedgerName))
            return [];
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, ClientId, FinancialYear, PartyLedgerName, RowKey, ResolutionKind, Remark, UpdatedUtc
            FROM PartyLedgerRowResolutions
            WHERE ClientId = $ClientId AND FinancialYear = $Fy AND PartyLedgerName = $Party
            ORDER BY Id ASC;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$Party", partyLedgerName.Trim());
        using var reader = command.ExecuteReader();
        var list = new List<PartyLedgerRowResolution>();
        while (reader.Read())
        {
            var dtText = reader.IsDBNull(7) ? string.Empty : reader.GetString(7);
            _ = DateTime.TryParse(dtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt);
            list.Add(new PartyLedgerRowResolution
            {
                PersistentId = reader.GetInt64(0),
                ClientId = reader.GetInt64(1),
                FinancialYear = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                PartyLedgerName = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                RowKey = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                ResolutionKind = reader.IsDBNull(5) ? "Reconciled" : reader.GetString(5),
                Remark = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                UpdatedUtc = dt
            });
        }
        return list;
    }

    public void SaveRowResolution(PartyLedgerRowResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (resolution.ClientId <= 0 || string.IsNullOrWhiteSpace(resolution.FinancialYear) ||
            string.IsNullOrWhiteSpace(resolution.PartyLedgerName) || string.IsNullOrWhiteSpace(resolution.RowKey))
            return;

        Initialize();
        resolution.UpdatedUtc = DateTime.UtcNow;
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO PartyLedgerRowResolutions
                (ClientId, FinancialYear, PartyLedgerName, RowKey, ResolutionKind, Remark, UpdatedUtc)
            VALUES
                ($ClientId, $Fy, $Party, $RowKey, $Kind, $Remark, $Utc)
            ON CONFLICT(ClientId, FinancialYear, PartyLedgerName, RowKey) DO UPDATE SET
                ResolutionKind = excluded.ResolutionKind,
                Remark = excluded.Remark,
                UpdatedUtc = excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$ClientId", resolution.ClientId);
        command.Parameters.AddWithValue("$Fy", resolution.FinancialYear.Trim());
        command.Parameters.AddWithValue("$Party", resolution.PartyLedgerName.Trim());
        command.Parameters.AddWithValue("$RowKey", resolution.RowKey.Trim());
        command.Parameters.AddWithValue("$Kind", string.IsNullOrWhiteSpace(resolution.ResolutionKind) ? "Reconciled" : resolution.ResolutionKind.Trim());
        command.Parameters.AddWithValue("$Remark", (resolution.Remark ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Utc", resolution.UpdatedUtc.ToString("O"));
        command.ExecuteNonQuery();
    }

    public bool DeleteRowResolution(long clientId, string financialYear, string partyLedgerName, string rowKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(partyLedgerName) || string.IsNullOrWhiteSpace(rowKey))
            return false;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            DELETE FROM PartyLedgerRowResolutions
            WHERE ClientId = $ClientId AND FinancialYear = $Fy AND PartyLedgerName = $Party AND RowKey = $RowKey;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        command.Parameters.AddWithValue("$Party", partyLedgerName.Trim());
        command.Parameters.AddWithValue("$RowKey", rowKey.Trim());
        return command.ExecuteNonQuery() > 0;
    }

    public LedgerVerificationLayoutPreferences GetLayoutPreferences()
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT PreferenceJson FROM PartyLedgerWorkspacePreferences WHERE PreferenceKey = $Key LIMIT 1;";
        command.Parameters.AddWithValue("$Key", "LedgerVerification.Layout");
        var raw = command.ExecuteScalar() as string;
        var loaded = TryDeserialize<LedgerVerificationLayoutPreferences>(raw);
        return NormalizeLayoutPreferences(loaded);
    }

    public void SaveLayoutPreferences(LedgerVerificationLayoutPreferences preferences)
    {
        Initialize();
        var normalized = NormalizeLayoutPreferences(preferences);
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO PartyLedgerWorkspacePreferences (PreferenceKey, PreferenceJson, UpdatedUtc)
            VALUES ($Key, $Json, $Utc)
            ON CONFLICT(PreferenceKey) DO UPDATE SET
                PreferenceJson = excluded.PreferenceJson,
                UpdatedUtc = excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$Key", "LedgerVerification.Layout");
        command.Parameters.AddWithValue("$Json", json);
        command.Parameters.AddWithValue("$Utc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static LedgerVerificationLayoutPreferences NormalizeLayoutPreferences(LedgerVerificationLayoutPreferences? raw)
    {
        var prefs = raw ?? new LedgerVerificationLayoutPreferences();
        LedgerVerificationBlockKind[] canonical =
        [
            LedgerVerificationBlockKind.Statement,
            LedgerVerificationBlockKind.Tally,
            LedgerVerificationBlockKind.Aah,
            LedgerVerificationBlockKind.Reconciliation
        ];
        var order = new List<LedgerVerificationBlockKind>(4);
        var seen = new HashSet<LedgerVerificationBlockKind>();
        if (prefs.BlockOrder is not null)
        {
            foreach (var b in prefs.BlockOrder)
            {
                if (Enum.IsDefined(b) && seen.Add(b))
                    order.Add(b);
            }
        }
        foreach (var b in canonical)
        {
            if (seen.Add(b))
                order.Add(b);
        }

        // Guard: ensure at least one core block remains visible so the workspace can never become completely empty.
        var anyDataVisible = prefs.ShowStatementBlock || prefs.ShowTallyBlock || prefs.ShowAahBlock;
        return new LedgerVerificationLayoutPreferences
        {
            ShowStatementBlock = anyDataVisible ? prefs.ShowStatementBlock : true,
            ShowTallyBlock = prefs.ShowTallyBlock,
            ShowAahBlock = prefs.ShowAahBlock,
            ShowReconciliationBlock = prefs.ShowReconciliationBlock,
            BlockOrder = order
        };
    }

    public void SaveVerificationSnapshot(LedgerVerificationResult result, IEnumerable<string>? resolvedRowKeys = null)
    {
        Initialize();
        var resolvedKeys = (resolvedRowKeys ?? (result.LineMatches ?? []).Where(m => m.IsResolved).Select(m => m.RowKey))
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var resolvedJson = JsonSerializer.Serialize(resolvedKeys, JsonOptions);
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
        command.Parameters.AddWithValue("$Fy", (result.FinancialYear ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Party", (result.PartyLedgerName ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$File", result.Statement?.FileName ?? string.Empty);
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
        command.CommandText = "SELECT Id, ResultJson, ResolvedRowKeysJson FROM PartyLedgerVerifications WHERE ClientId=$ClientId AND FinancialYear=$Fy AND PartyLedgerName=$Party LIMIT 1;";
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", (financialYear ?? string.Empty).Trim());
        command.Parameters.AddWithValue("$Party", (partyLedgerName ?? string.Empty).Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var res = TryDeserialize<LedgerVerificationResult>(reader.IsDBNull(1) ? null : reader.GetString(1));
        if (res is not null)
        {
            res.PersistentId = reader.GetInt64(0);
            ApplyResolvedRowKeys(res, reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        return res;
    }

    public IReadOnlyDictionary<string, LedgerVerificationResult> GetLatestSnapshotsByClient(long clientId, string financialYear)
    {
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, PartyLedgerName, ResultJson, ResolvedRowKeysJson FROM PartyLedgerVerifications WHERE ClientId=$ClientId AND FinancialYear=$Fy;";
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", (financialYear ?? string.Empty).Trim());
        using var reader = command.ExecuteReader();
        var dict = new Dictionary<string, LedgerVerificationResult>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var partyName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            if (string.IsNullOrWhiteSpace(partyName)) continue;
            var res = TryDeserialize<LedgerVerificationResult>(reader.IsDBNull(2) ? null : reader.GetString(2));
            if (res is not null)
            {
                res.PersistentId = reader.GetInt64(0);
                ApplyResolvedRowKeys(res, reader.IsDBNull(3) ? null : reader.GetString(3));
                dict[partyName] = res;
            }
        }
        return dict;
    }

    private static T? TryDeserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyResolvedRowKeys(LedgerVerificationResult result, string? resolvedRowKeysJson)
    {
        var keys = TryDeserialize<string[]>(resolvedRowKeysJson);
        if (keys is null || keys.Length == 0) return;

        var resolvedSet = new HashSet<string>(
            keys.Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.OrdinalIgnoreCase);
        if (resolvedSet.Count == 0) return;

        var changed = false;
        if (result.LineMatches is not null)
        {
            foreach (var line in result.LineMatches)
            {
                if (!line.IsResolved && !string.IsNullOrWhiteSpace(line.RowKey) && resolvedSet.Contains(line.RowKey))
                {
                    line.IsResolved = true;
                    changed = true;
                }
            }
        }

        if (result.BridgeBuckets is not null)
        {
            foreach (var bucket in result.BridgeBuckets)
            {
                if (!bucket.IsResolved && bucket.RowKeys.Count > 0 && bucket.RowKeys.All(k => resolvedSet.Contains(k)))
                    bucket.IsResolved = true;
            }
        }

        if (changed && result.LineMatches is not null)
        {
            result.ActionRequiredCount = result.LineMatches.Count(m =>
                !m.IsResolved &&
                m.Status is LedgerMatchStatus.MissingInBooks
                    or LedgerMatchStatus.CrossLedgerAlert
                    or LedgerMatchStatus.MissingInStatement
                    or LedgerMatchStatus.TallyAahMismatch
                    or LedgerMatchStatus.MissingInTally);
        }
    }
}
