using System.Collections.Concurrent;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Masters;

public sealed class SqliteGstAccountLedgerMappingRepository : IGstAccountLedgerMappingRepository
{
    private static readonly ConcurrentDictionary<string, byte> InitializedConnectionStrings =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _connectionString;

    public SqliteGstAccountLedgerMappingRepository() : this(ApplicationDataPaths.DatabasePath) { }

    public SqliteGstAccountLedgerMappingRepository(string databasePath)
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

    internal static SqliteGstAccountLedgerMappingRepository FromConnectionString(string connectionString) =>
        new(connectionString, isConnectionString: true);

    private SqliteGstAccountLedgerMappingRepository(string connectionString, bool isConnectionString)
    {
        _ = isConnectionString;
        _connectionString = connectionString;
    }

    public void Initialize() => EnsureInitializedForConnectionString(_connectionString);

    public static GstAccountLedgerMappingProfile LoadProfileOrEmpty(
        long clientId,
        string financialYear,
        string module) =>
        clientId <= 0 || string.IsNullOrWhiteSpace(financialYear)
            ? GstAccountLedgerMappingProfile.Empty(module)
            : new SqliteGstAccountLedgerMappingRepository().GetProfile(clientId, financialYear, module);

    internal static GstAccountLedgerMappingProfile LoadProfileOrEmptyByConnectionString(
        string connectionString,
        long clientId,
        string financialYear,
        string module) =>
        clientId <= 0 || string.IsNullOrWhiteSpace(financialYear)
            ? GstAccountLedgerMappingProfile.Empty(module)
            : FromConnectionString(connectionString).GetProfile(clientId, financialYear, module);

    internal static GstAccountLedgerMappingProfile LoadProfileOrEmpty(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string financialYear,
        string module)
    {
        var normalizedModule = NormalizeModule(module);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return GstAccountLedgerMappingProfile.Empty(normalizedModule);

        return ReadProfile(connection, transaction, clientId, financialYear.Trim(), normalizedModule);
    }

    public GstAccountLedgerMappingProfile GetProfile(
        long clientId,
        string financialYear,
        string module)
    {
        var normalizedModule = NormalizeModule(module);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return GstAccountLedgerMappingProfile.Empty(normalizedModule);

        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        return ReadProfile(connection, null, clientId, financialYear.Trim(), normalizedModule);
    }

    private static GstAccountLedgerMappingProfile ReadProfile(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string fy,
        string normalizedModule)
    {
        using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.Transaction = transaction;
            existsCmd.CommandText =
                """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'table'
                  AND name IN ('GstAccountLedgerMappingSettings', 'GstAccountLedgerMappings');
                """;
            var count = Convert.ToInt32(existsCmd.ExecuteScalar() ?? 0);
            if (count < 2)
                return GstAccountLedgerMappingProfile.Empty(normalizedModule);
        }

        var settings = new GstAccountLedgerMappingSettings();
        using (var settingsCmd = connection.CreateCommand())
        {
            settingsCmd.Transaction = transaction;
            settingsCmd.CommandText =
                """
                SELECT SplitLocalInterstate, UseCommonBusinessLedger, UseCommonTaxLedgers
                FROM GstAccountLedgerMappingSettings
                WHERE ClientId = $ClientId AND FinancialYear = $FinancialYear AND Module = $Module COLLATE NOCASE
                LIMIT 1;
                """;
            Scope(settingsCmd, clientId, fy, normalizedModule);
            using var reader = settingsCmd.ExecuteReader();
            if (reader.Read())
            {
                settings = new GstAccountLedgerMappingSettings(
                    SplitLocalInterstate: reader.GetInt32(0) == 1,
                    UseCommonBusinessLedger: reader.GetInt32(1) == 1,
                    UseCommonTaxLedgers: reader.GetInt32(2) == 1);
            }
        }

        var rules = new List<GstAccountLedgerMappingRule>();
        using (var rulesCmd = connection.CreateCommand())
        {
            rulesCmd.Transaction = transaction;
            rulesCmd.CommandText =
                """
                SELECT Role, RateKey, SupplyScope, Variant, TargetLedgerName, TargetTallyMasterId, TargetSource
                FROM GstAccountLedgerMappings
                WHERE ClientId = $ClientId AND FinancialYear = $FinancialYear AND Module = $Module COLLATE NOCASE
                ORDER BY Role, Variant, RateKey, SupplyScope;
                """;
            Scope(rulesCmd, clientId, fy, normalizedModule);
            using var reader = rulesCmd.ExecuteReader();
            while (reader.Read())
            {
                var targetName = reader.GetString(4).Trim();
                if (targetName.Length == 0) continue;
                rules.Add(new GstAccountLedgerMappingRule(
                    Module: normalizedModule,
                    Role: reader.GetString(0).Trim(),
                    RateKey: reader.GetString(1).Trim(),
                    SupplyScope: reader.GetString(2).Trim(),
                    Variant: reader.GetString(3).Trim(),
                    TargetLedgerName: targetName,
                    TargetTallyMasterId: reader.GetString(5).Trim(),
                    TargetSource: reader.GetString(6).Trim()));
            }
        }

        return new GstAccountLedgerMappingProfile(normalizedModule, settings, rules);
    }

    public void SaveProfile(
        long clientId,
        string financialYear,
        GstAccountLedgerMappingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear)) return;

        EnsureInitializedForConnectionString(_connectionString);
        var normalizedModule = NormalizeModule(profile.Module);
        var fy = financialYear.Trim();
        var now = DateTime.UtcNow.ToString("O");

        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var transaction = connection.BeginTransaction();

        using (var settingsCmd = connection.CreateCommand())
        {
            settingsCmd.Transaction = transaction;
            settingsCmd.CommandText =
                """
                INSERT INTO GstAccountLedgerMappingSettings
                    (ClientId, FinancialYear, Module, SplitLocalInterstate, UseCommonBusinessLedger, UseCommonTaxLedgers, UpdatedUtc)
                VALUES
                    ($ClientId, $FinancialYear, $Module, $SplitLocalInterstate, $UseCommonBusinessLedger, $UseCommonTaxLedgers, $UpdatedUtc)
                ON CONFLICT(ClientId, FinancialYear, Module) DO UPDATE SET
                    SplitLocalInterstate = excluded.SplitLocalInterstate,
                    UseCommonBusinessLedger = excluded.UseCommonBusinessLedger,
                    UseCommonTaxLedgers = excluded.UseCommonTaxLedgers,
                    UpdatedUtc = excluded.UpdatedUtc;
                """;
            Scope(settingsCmd, clientId, fy, normalizedModule);
            settingsCmd.Parameters.AddWithValue("$SplitLocalInterstate", profile.Settings.SplitLocalInterstate ? 1 : 0);
            settingsCmd.Parameters.AddWithValue("$UseCommonBusinessLedger", profile.Settings.UseCommonBusinessLedger ? 1 : 0);
            settingsCmd.Parameters.AddWithValue("$UseCommonTaxLedgers", profile.Settings.UseCommonTaxLedgers ? 1 : 0);
            settingsCmd.Parameters.AddWithValue("$UpdatedUtc", now);
            settingsCmd.ExecuteNonQuery();
        }

        using (var clearCmd = connection.CreateCommand())
        {
            clearCmd.Transaction = transaction;
            clearCmd.CommandText =
                """
                DELETE FROM GstAccountLedgerMappings
                WHERE ClientId = $ClientId AND FinancialYear = $FinancialYear AND Module = $Module COLLATE NOCASE;
                """;
            Scope(clearCmd, clientId, fy, normalizedModule);
            clearCmd.ExecuteNonQuery();
        }

        foreach (var rule in profile.Rules.Where(r => !string.IsNullOrWhiteSpace(r.TargetLedgerName)))
        {
            using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText =
                """
                INSERT INTO GstAccountLedgerMappings
                    (ClientId, FinancialYear, Module, Role, RateKey, SupplyScope, Variant, TargetLedgerName, TargetTallyMasterId, TargetSource, UpdatedUtc)
                VALUES
                    ($ClientId, $FinancialYear, $Module, $Role, $RateKey, $SupplyScope, $Variant, $TargetLedgerName, $TargetTallyMasterId, $TargetSource, $UpdatedUtc)
                ON CONFLICT(ClientId, FinancialYear, Module, Role, RateKey, SupplyScope, Variant) DO UPDATE SET
                    TargetLedgerName = excluded.TargetLedgerName,
                    TargetTallyMasterId = excluded.TargetTallyMasterId,
                    TargetSource = excluded.TargetSource,
                    UpdatedUtc = excluded.UpdatedUtc;
                """;
            Scope(insertCmd, clientId, fy, normalizedModule);
            insertCmd.Parameters.AddWithValue("$Role", rule.Role.Trim());
            insertCmd.Parameters.AddWithValue("$RateKey", rule.RateKey.Trim());
            insertCmd.Parameters.AddWithValue("$SupplyScope", string.IsNullOrWhiteSpace(rule.SupplyScope) ? GstAccountLedgerScopes.Any : rule.SupplyScope.Trim());
            insertCmd.Parameters.AddWithValue("$Variant", string.IsNullOrWhiteSpace(rule.Variant) ? GstLedgerVariants.Normal : rule.Variant.Trim());
            insertCmd.Parameters.AddWithValue("$TargetLedgerName", rule.TargetLedgerName.Trim());
            insertCmd.Parameters.AddWithValue("$TargetTallyMasterId", (rule.TargetTallyMasterId ?? string.Empty).Trim());
            insertCmd.Parameters.AddWithValue("$TargetSource", (rule.TargetSource ?? string.Empty).Trim());
            insertCmd.Parameters.AddWithValue("$UpdatedUtc", now);
            insertCmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void ClearProfile(
        long clientId,
        string financialYear,
        string module)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear)) return;
        EnsureInitializedForConnectionString(_connectionString);
        var normalizedModule = NormalizeModule(module);
        var fy = financialYear.Trim();

        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var transaction = connection.BeginTransaction();

        using (var delRules = connection.CreateCommand())
        {
            delRules.Transaction = transaction;
            delRules.CommandText =
                "DELETE FROM GstAccountLedgerMappings WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND Module=$Module COLLATE NOCASE;";
            Scope(delRules, clientId, fy, normalizedModule);
            delRules.ExecuteNonQuery();
        }

        using (var delSettings = connection.CreateCommand())
        {
            delSettings.Transaction = transaction;
            delSettings.CommandText =
                "DELETE FROM GstAccountLedgerMappingSettings WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND Module=$Module COLLATE NOCASE;";
            Scope(delSettings, clientId, fy, normalizedModule);
            delSettings.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void EnsureInitializedForConnectionString(string connectionString)
    {
        if (InitializedConnectionStrings.ContainsKey(connectionString))
            return;

        SqliteSchemaInitializationGate.RunOnce(
            nameof(SqliteGstAccountLedgerMappingRepository) + "|" + connectionString,
            connectionString,
            () => InitializeCore(connectionString));
        InitializedConnectionStrings.TryAdd(connectionString, 0);
    }

    private static void InitializeCore(string connectionString)
    {
        using var connection = SqliteConnectionPolicy.Open(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS GstAccountLedgerMappingSettings
            (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL,
                Module TEXT NOT NULL COLLATE NOCASE,
                SplitLocalInterstate INTEGER NOT NULL DEFAULT 0,
                UseCommonBusinessLedger INTEGER NOT NULL DEFAULT 0,
                UseCommonTaxLedgers INTEGER NOT NULL DEFAULT 0,
                UpdatedUtc TEXT NOT NULL,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_GstAccountLedgerMappingSettings_ClientFyModule
            ON GstAccountLedgerMappingSettings(ClientId, FinancialYear, Module COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS GstAccountLedgerMappings
            (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL,
                Module TEXT NOT NULL COLLATE NOCASE,
                Role TEXT NOT NULL COLLATE NOCASE,
                RateKey TEXT NOT NULL COLLATE NOCASE,
                SupplyScope TEXT NOT NULL DEFAULT 'Any' COLLATE NOCASE,
                Variant TEXT NOT NULL DEFAULT 'Normal' COLLATE NOCASE,
                TargetLedgerName TEXT NOT NULL,
                TargetTallyMasterId TEXT NOT NULL DEFAULT '',
                TargetSource TEXT NOT NULL DEFAULT '',
                UpdatedUtc TEXT NOT NULL,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_GstAccountLedgerMappings_RuleKey
            ON GstAccountLedgerMappings(ClientId, FinancialYear, Module COLLATE NOCASE, Role COLLATE NOCASE, RateKey COLLATE NOCASE, SupplyScope COLLATE NOCASE, Variant COLLATE NOCASE);
            """;
        command.ExecuteNonQuery();
    }

    private static string NormalizeModule(string? module) =>
        (module ?? string.Empty).Trim().Equals(GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;

    private static void Scope(SqliteCommand command, long clientId, string financialYear, string module)
    {
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$FinancialYear", financialYear);
        command.Parameters.AddWithValue("$Module", module);
    }
}
