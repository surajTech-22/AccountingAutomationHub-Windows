using System.Collections.Concurrent;
using System.Globalization;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Masters;

public sealed class SqlitePartyLedgerMappingRepository : IPartyLedgerMappingRepository
{
    private static readonly ConcurrentDictionary<string, byte> InitializedConnectionStrings =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _connectionString;

    public SqlitePartyLedgerMappingRepository() : this(ApplicationDataPaths.DatabasePath) { }

    public SqlitePartyLedgerMappingRepository(string databasePath)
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

    public static SqlitePartyLedgerMappingRepository FromConnectionString(string connectionString) =>
        new(connectionString, isConnectionString: true);

    private SqlitePartyLedgerMappingRepository(string connectionString, bool isConnectionString)
    {
        _ = isConnectionString;
        _connectionString = connectionString;
    }

    public void Initialize() => EnsureInitializedForConnectionString(_connectionString);

    public IReadOnlyList<PartyLedgerMappingRule> GetRules(long clientId, string financialYear, string module)
    {
        var normalizedModule = NormalizeModule(module);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return [];

        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        return ReadRules(connection, null, clientId, financialYear.Trim(), normalizedModule);
    }

    internal static IReadOnlyList<PartyLedgerMappingRule> LoadRulesOrEmpty(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string financialYear,
        string module)
    {
        var normalizedModule = NormalizeModule(module);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return [];

        if (!TableExists(connection, transaction, "PartyLedgerMappings"))
            return [];

        return ReadRules(connection, transaction, clientId, financialYear.Trim(), normalizedModule);
    }

    public static IReadOnlyList<PartyLedgerMappingRule> LoadRulesOrEmptyByConnectionString(
        string connectionString,
        long clientId,
        string financialYear,
        string module)
    {
        var normalizedModule = NormalizeModule(module);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(connectionString))
            return [];

        using var connection = SqliteConnectionPolicy.Open(connectionString);
        return LoadRulesOrEmpty(connection, null, clientId, financialYear.Trim(), normalizedModule);
    }

    public static bool TryResolveSavedTargetName(
        string connectionString,
        long clientId,
        string financialYear,
        string? rawName,
        out string targetLedgerName,
        out string matchedModule)
    {
        targetLedgerName = string.Empty;
        matchedModule = string.Empty;
        var clean = (rawName ?? string.Empty).Trim();
        if (clean.Length == 0 || clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(connectionString))
            return false;

        var normKey = TallyMasterIdentity.Key(clean);
        var bizKey = PartyLedgerMatcher.NormalizeBusinessName(clean);
        if (normKey.Length == 0 && bizKey.Length == 0)
            return false;

        var candidateTargets = new List<(string Module, string Target)>();
        foreach (var module in new[] { GstAccountLedgerModules.Purchase, GstAccountLedgerModules.Sales })
        {
            var rules = LoadRulesOrEmptyByConnectionString(connectionString, clientId, financialYear, module);
            foreach (var rule in rules)
            {
                if (string.IsNullOrWhiteSpace(rule.TargetLedgerName))
                    continue;
                var exactMatch = normKey.Length > 0 && rule.SourceNormalizedKey.Equals(normKey, StringComparison.OrdinalIgnoreCase);
                var bizMatch = bizKey.Length > 0 && rule.SourceBusinessKey.Equals(bizKey, StringComparison.OrdinalIgnoreCase);
                if (exactMatch || bizMatch)
                    candidateTargets.Add((module, rule.TargetLedgerName.Trim()));
            }
        }

        var distinctTargets = candidateTargets
            .Select(item => item.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctTargets.Length != 1)
            return false;

        var resolvedTarget = distinctTargets[0];
        targetLedgerName = resolvedTarget;
        matchedModule = candidateTargets.First(item => item.Target.Equals(resolvedTarget, StringComparison.OrdinalIgnoreCase)).Module;
        return true;
    }

    internal static IReadOnlyList<PartyLedgerCandidate> LoadActivePartyCandidates(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string financialYear,
        string module,
        string? linkedTallyCompany = null)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return [];
        if (!TableExists(connection, transaction, "Masters"))
            return [];

        var masters = new List<MasterRecord>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT Id,ClientId,FinancialYear,Name,Parent,Type,Company,Source,OpeningBalance,
                   IsArchived,IsUserEdited,COALESCE(TallyMasterId,''),COALESCE(TallyGuid,''),COALESCE(TallyAlterId,0),
                   COALESCE(Gstin,''),COALESCE(Pan,''),COALESCE(State,''),COALESCE(Country,''),COALESCE(Pincode,''),
                   COALESCE(Address1,''),COALESCE(Address2,''),COALESCE(Address3,'')
            FROM Masters
            WHERE ClientId=$ClientId AND FinancialYear=$Fy AND COALESCE(IsArchived,0)=0
              AND Type IN ('Group','Ledger') COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$ClientId", clientId);
        command.Parameters.AddWithValue("$Fy", financialYear.Trim());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            masters.Add(new MasterRecord
            {
                PersistentId = reader.GetInt64(0),
                ClientId = reader.GetInt64(1),
                FinancialYear = reader.GetString(2),
                Name = reader.GetString(3),
                Parent = reader.GetString(4),
                Type = reader.GetString(5),
                Company = reader.GetString(6),
                Source = reader.GetString(7),
                OpeningBalance = reader.IsDBNull(8) ? null : Convert.ToDecimal(reader.GetDouble(8), CultureInfo.InvariantCulture),
                IsArchived = reader.GetInt32(9) != 0,
                IsUserEdited = reader.GetInt32(10) != 0,
                TallyMasterId = reader.GetString(11),
                TallyGuid = reader.GetString(12),
                TallyAlterId = reader.GetInt64(13),
                Gstin = reader.GetString(14),
                Pan = reader.GetString(15),
                State = reader.GetString(16),
                Country = reader.GetString(17),
                Pincode = reader.GetString(18),
                Address1 = reader.GetString(19),
                Address2 = reader.GetString(20),
                Address3 = reader.GetString(21)
            });
        }

        return PartyLedgerMatcher.FilterPartyCandidates(module, masters, linkedTallyCompany);
    }

    internal static PartyLedgerAutoResolver CreateAutoResolver(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string financialYear,
        string module,
        string? linkedTallyCompany = null)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return new PartyLedgerAutoResolver([], []);

        var fy = financialYear.Trim();
        var effectiveCompany = linkedTallyCompany ?? ResolveLinkedCompanyName(connection, transaction, clientId);
        var rules = LoadRulesOrEmpty(connection, transaction, clientId, fy, module);
        var candidates = LoadActivePartyCandidates(connection, transaction, clientId, fy, module, effectiveCompany);
        return new PartyLedgerAutoResolver(rules, candidates);
    }

    internal static PartyLedgerAutoResolver CreateAutoResolverByConnectionString(
        string connectionString,
        long clientId,
        string financialYear,
        string module,
        string? linkedTallyCompany = null)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(connectionString))
            return new PartyLedgerAutoResolver([], []);

        using var connection = SqliteConnectionPolicy.Open(connectionString);
        return CreateAutoResolver(connection, null, clientId, financialYear, module, linkedTallyCompany);
    }

    private static string ResolveLinkedCompanyName(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId)
    {
        if (clientId <= 0 || !TableExists(connection, transaction, "TallyClientLinks"))
            return string.Empty;

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COALESCE(CompanyName, '') FROM TallyClientLinks WHERE ClientId = $ClientId LIMIT 1;";
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        return (cmd.ExecuteScalar() as string ?? string.Empty).Trim();
    }

    public void SaveRules(
        long clientId,
        string financialYear,
        string module,
        IEnumerable<PartyLedgerMappingRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return;

        Initialize();
        var fy = financialYear.Trim();
        var normalizedModule = NormalizeModule(module);
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var transaction = connection.BeginTransaction();

        foreach (var rule in rules)
        {
            var sourceName = AccountingText.CleanWhitespace(rule.SourceName);
            var targetName = (rule.TargetLedgerName ?? string.Empty).Trim();
            var normGstin = PartyLedgerMatcher.NormalizeGstin(rule.SourceGstin);
            if (!PartyLedgerMatcher.IsValidGstin(normGstin)) normGstin = string.Empty;

            if (targetName.Length == 0 || (sourceName.Length == 0 && normGstin.Length == 0))
                continue;

            var sourceKey = TallyMasterIdentity.Key(sourceName);
            var bizKey = PartyLedgerMatcher.NormalizeBusinessName(sourceName);

            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText =
                """
                INSERT INTO PartyLedgerMappings
                (
                    ClientId, FinancialYear, Module, SourceName, SourceNormalizedKey,
                    SourceBusinessKey, SourceGstin, TargetLedgerName, TargetTallyMasterId, UpdatedUtc
                )
                VALUES
                (
                    $ClientId, $FinancialYear, $Module, $SourceName, $SourceNormalizedKey,
                    $SourceBusinessKey, $SourceGstin, $TargetLedgerName, $TargetTallyMasterId, $UpdatedUtc
                )
                ON CONFLICT(ClientId, FinancialYear, Module, SourceNormalizedKey, SourceGstin)
                DO UPDATE SET
                    SourceName = excluded.SourceName,
                    SourceBusinessKey = excluded.SourceBusinessKey,
                    TargetLedgerName = excluded.TargetLedgerName,
                    TargetTallyMasterId = excluded.TargetTallyMasterId,
                    UpdatedUtc = excluded.UpdatedUtc;
                """;
            cmd.Parameters.AddWithValue("$ClientId", clientId);
            cmd.Parameters.AddWithValue("$FinancialYear", fy);
            cmd.Parameters.AddWithValue("$Module", normalizedModule);
            cmd.Parameters.AddWithValue("$SourceName", sourceName);
            cmd.Parameters.AddWithValue("$SourceNormalizedKey", sourceKey);
            cmd.Parameters.AddWithValue("$SourceBusinessKey", bizKey);
            cmd.Parameters.AddWithValue("$SourceGstin", normGstin);
            cmd.Parameters.AddWithValue("$TargetLedgerName", targetName);
            cmd.Parameters.AddWithValue("$TargetTallyMasterId", (rule.TargetTallyMasterId ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("$UpdatedUtc", now);
            cmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void UpsertRule(
        long clientId,
        string financialYear,
        string module,
        PartyLedgerMappingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        SaveRules(clientId, financialYear, module, [rule]);
    }

    public string ResolveAutoPartyLedgerName(
        long clientId,
        string financialYear,
        string module,
        string? sourceName,
        string? sourceGstin)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return (sourceName ?? string.Empty).Trim();

        Initialize();
        var resolver = CreateAutoResolverByConnectionString(_connectionString, clientId, financialYear, module);
        return resolver.ResolveAutoName(sourceName, sourceGstin);
    }

    public bool DeleteRule(long ruleId)
    {
        if (ruleId <= 0) return false;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM PartyLedgerMappings WHERE Id = $Id;";
        cmd.Parameters.AddWithValue("$Id", ruleId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void QueuePendingTallyMetadataUpdateIfLinked(
        long clientId,
        string financialYear,
        MasterRecord enrichedMaster)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear))
            return;

        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        if (!TableExists(connection, null, "TallyClientLinks"))
            return;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(CompanyKey, '') FROM TallyClientLinks WHERE ClientId = $ClientId LIMIT 1;";
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        var companyKey = (cmd.ExecuteScalar() as string ?? string.Empty).Trim();
        if (companyKey.Length > 0)
        {
            QueuePendingTallyMetadataUpdate(clientId, financialYear, companyKey, enrichedMaster);
        }
    }

    public long QueuePendingTallyMetadataUpdate(
        long clientId,
        string financialYear,
        string companyKey,
        MasterRecord enrichedMaster)
    {
        ArgumentNullException.ThrowIfNull(enrichedMaster);
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) ||
            string.IsNullOrWhiteSpace(companyKey) || enrichedMaster.PersistentId <= 0)
            return 0;

        Initialize();
        var fy = financialYear.Trim();
        var key = companyKey.Trim();
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO PendingTallyPartyMetadataUpdates
            (
                ClientId, FinancialYear, CompanyKey, MasterPersistentId, LedgerName, Parent,
                Gstin, Pan, State, Country, Pincode, Address1, Address2, Address3,
                Status, LastError, UpdatedUtc
            )
            VALUES
            (
                $ClientId, $Fy, $CompanyKey, $MasterId, $LedgerName, $Parent,
                $Gstin, $Pan, $State, $Country, $Pincode, $Address1, $Address2, $Address3,
                'Pending', '', $Utc
            )
            ON CONFLICT(ClientId, FinancialYear, CompanyKey, MasterPersistentId) DO UPDATE SET
                LedgerName = excluded.LedgerName,
                Parent = excluded.Parent,
                Gstin = excluded.Gstin,
                Pan = excluded.Pan,
                State = excluded.State,
                Country = excluded.Country,
                Pincode = excluded.Pincode,
                Address1 = excluded.Address1,
                Address2 = excluded.Address2,
                Address3 = excluded.Address3,
                Status = 'Pending',
                LastError = '',
                UpdatedUtc = excluded.UpdatedUtc;
            SELECT Id FROM PendingTallyPartyMetadataUpdates
            WHERE ClientId=$ClientId AND FinancialYear=$Fy AND CompanyKey=$CompanyKey AND MasterPersistentId=$MasterId;
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$CompanyKey", key);
        cmd.Parameters.AddWithValue("$MasterId", enrichedMaster.PersistentId);
        cmd.Parameters.AddWithValue("$LedgerName", (enrichedMaster.Name ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Parent", (enrichedMaster.Parent ?? "Primary").Trim());
        cmd.Parameters.AddWithValue("$Gstin", (enrichedMaster.Gstin ?? string.Empty).Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("$Pan", (enrichedMaster.Pan ?? string.Empty).Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("$State", (enrichedMaster.State ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Country", (enrichedMaster.Country ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Pincode", (enrichedMaster.Pincode ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Address1", (enrichedMaster.Address1 ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Address2", (enrichedMaster.Address2 ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Address3", (enrichedMaster.Address3 ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Utc", now);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public IReadOnlyList<PendingTallyPartyMetadataUpdate> GetPendingTallyMetadataUpdates(
        long clientId,
        string financialYear,
        string companyKey)
    {
        if (clientId <= 0 || string.IsNullOrWhiteSpace(financialYear) || string.IsNullOrWhiteSpace(companyKey))
            return [];

        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT Id, ClientId, FinancialYear, CompanyKey, MasterPersistentId, LedgerName, Parent,
                   Gstin, Pan, State, Country, Pincode, Address1, Address2, Address3,
                   Status, LastError, UpdatedUtc
            FROM PendingTallyPartyMetadataUpdates
            WHERE ClientId=$ClientId AND FinancialYear=$Fy AND CompanyKey=$CompanyKey
              AND Status IN ('Pending', 'Needs Action')
            ORDER BY Id;
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", financialYear.Trim());
        cmd.Parameters.AddWithValue("$CompanyKey", companyKey.Trim());

        var rows = new List<PendingTallyPartyMetadataUpdate>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new PendingTallyPartyMetadataUpdate(
                Id: reader.GetInt64(0),
                ClientId: reader.GetInt64(1),
                FinancialYear: reader.GetString(2),
                CompanyKey: reader.GetString(3),
                MasterPersistentId: reader.GetInt64(4),
                LedgerName: reader.GetString(5),
                Parent: reader.GetString(6),
                Gstin: reader.GetString(7),
                Pan: reader.GetString(8),
                State: reader.GetString(9),
                Country: reader.GetString(10),
                Pincode: reader.GetString(11),
                Address1: reader.GetString(12),
                Address2: reader.GetString(13),
                Address3: reader.GetString(14),
                Status: reader.GetString(15),
                LastError: reader.GetString(16),
                UpdatedUtc: DateTime.TryParse(reader.GetString(17), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow));
        }
        return rows;
    }

    public void MarkPendingTallyMetadataUpdateStatus(long id, string status, string lastError = "")
    {
        if (id <= 0) return;
        Initialize();
        using var connection = SqliteConnectionPolicy.Open(_connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE PendingTallyPartyMetadataUpdates
            SET Status=$Status, LastError=$Error, UpdatedUtc=$Utc
            WHERE Id=$Id;
            """;
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Status", (status ?? "Pending").Trim());
        cmd.Parameters.AddWithValue("$Error", (lastError ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$Utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private static IReadOnlyList<PartyLedgerMappingRule> ReadRules(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long clientId,
        string fy,
        string normalizedModule)
    {
        var list = new List<PartyLedgerMappingRule>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            SELECT Id, ClientId, FinancialYear, Module, SourceName, SourceNormalizedKey,
                   SourceBusinessKey, SourceGstin, TargetLedgerName, TargetTallyMasterId, UpdatedUtc
            FROM PartyLedgerMappings
            WHERE ClientId=$ClientId AND FinancialYear=$Fy AND Module=$Module COLLATE NOCASE
            ORDER BY UpdatedUtc DESC, Id DESC;
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$Fy", fy);
        cmd.Parameters.AddWithValue("$Module", normalizedModule);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PartyLedgerMappingRule(
                Id: reader.GetInt64(0),
                ClientId: reader.GetInt64(1),
                FinancialYear: reader.GetString(2),
                Module: reader.GetString(3),
                SourceName: reader.GetString(4),
                SourceNormalizedKey: reader.GetString(5),
                SourceBusinessKey: reader.GetString(6),
                SourceGstin: reader.GetString(7),
                TargetLedgerName: reader.GetString(8),
                TargetTallyMasterId: reader.GetString(9),
                UpdatedUtc: DateTime.TryParse(reader.GetString(10), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : DateTime.UtcNow));
        }
        return list;
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction? transaction, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$Name;";
        cmd.Parameters.AddWithValue("$Name", tableName);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture) > 0;
    }

    private static void EnsureInitializedForConnectionString(string connectionString)
    {
        if (InitializedConnectionStrings.ContainsKey(connectionString))
            return;

        SqliteSchemaInitializationGate.RunOnce(
            nameof(SqlitePartyLedgerMappingRepository) + "|" + connectionString,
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
            CREATE TABLE IF NOT EXISTS PartyLedgerMappings
            (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL,
                Module TEXT NOT NULL COLLATE NOCASE,
                SourceName TEXT NOT NULL,
                SourceNormalizedKey TEXT NOT NULL COLLATE NOCASE,
                SourceBusinessKey TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                SourceGstin TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                TargetLedgerName TEXT NOT NULL,
                TargetTallyMasterId TEXT NOT NULL DEFAULT '',
                UpdatedUtc TEXT NOT NULL,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PartyLedgerMappings_ScopeKey
            ON PartyLedgerMappings(ClientId, FinancialYear, Module COLLATE NOCASE, SourceNormalizedKey COLLATE NOCASE, SourceGstin COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS PendingTallyPartyMetadataUpdates
            (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL,
                CompanyKey TEXT NOT NULL,
                MasterPersistentId INTEGER NOT NULL,
                LedgerName TEXT NOT NULL,
                Parent TEXT NOT NULL,
                Gstin TEXT NOT NULL DEFAULT '',
                Pan TEXT NOT NULL DEFAULT '',
                State TEXT NOT NULL DEFAULT '',
                Country TEXT NOT NULL DEFAULT '',
                Pincode TEXT NOT NULL DEFAULT '',
                Address1 TEXT NOT NULL DEFAULT '',
                Address2 TEXT NOT NULL DEFAULT '',
                Address3 TEXT NOT NULL DEFAULT '',
                Status TEXT NOT NULL DEFAULT 'Pending',
                LastError TEXT NOT NULL DEFAULT '',
                UpdatedUtc TEXT NOT NULL,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_PendingTallyPartyMetadataUpdates_Target
            ON PendingTallyPartyMetadataUpdates(ClientId, FinancialYear, CompanyKey, MasterPersistentId);
            """;
        command.ExecuteNonQuery();
    }

    private static string NormalizeModule(string? module) =>
        (module ?? string.Empty).Trim().Equals(GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;
}

public sealed class PartyLedgerAutoResolver
{
    public IReadOnlyList<PartyLedgerMappingRule> Rules { get; }
    public IReadOnlyList<PartyLedgerCandidate> Candidates { get; }

    public PartyLedgerAutoResolver(
        IReadOnlyList<PartyLedgerMappingRule> rules,
        IReadOnlyList<PartyLedgerCandidate> candidates)
    {
        Rules = rules;
        Candidates = candidates;
    }

    public bool HasAnySources => Rules.Count > 0 || Candidates.Count > 0;

    public string ResolveAutoName(string? sourceName, string? sourceGstin, bool savedRulesOnly = false)
    {
        var fallback = (sourceName ?? string.Empty).Trim();
        if (!HasAnySources || (fallback.Length == 0 && string.IsNullOrWhiteSpace(sourceGstin)))
            return fallback;

        var effectiveCandidates = savedRulesOnly ? Array.Empty<PartyLedgerCandidate>() : Candidates;
        var match = PartyLedgerMatcher.Match(fallback, sourceGstin, Rules, effectiveCandidates);
        if (savedRulesOnly && match.Kind != PartyLedgerMatchKind.SavedRule)
            return fallback;

        if (PartyLedgerMatcher.IsAutoApplicable(match.Kind) &&
            !string.IsNullOrWhiteSpace(match.TargetLedgerName))
        {
            return match.TargetLedgerName.Trim();
        }

        return fallback;
    }
}
