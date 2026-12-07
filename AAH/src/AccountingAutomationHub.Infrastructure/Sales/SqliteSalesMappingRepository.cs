using System.Text.Json;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Sales;

public sealed class SqliteSalesMappingRepository : ISalesMappingRepository
{
    private readonly string _connectionString;
    public SqliteSalesMappingRepository()
    {
        ApplicationDataPaths.EnsureFolders();
        _connectionString=new SqliteConnectionStringBuilder{DataSource=ApplicationDataPaths.DatabasePath,Mode=SqliteOpenMode.ReadWriteCreate,Cache=SqliteCacheMode.Private}.ToString();
    }
    public void Initialize() =>
        SqliteSchemaInitializationGate.RunOnce(nameof(SqliteSalesMappingRepository), _connectionString, InitializeCore);

    private void InitializeCore()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SalesHeaderMappings
            (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ClientId INTEGER NOT NULL,
                FinancialYear TEXT NOT NULL,
                HeaderSignature TEXT NOT NULL COLLATE NOCASE,
                MappingJson TEXT NOT NULL,
                GstTreatment TEXT NOT NULL DEFAULT 'AUTO',
                TaxColumnMode TEXT NOT NULL DEFAULT 'SINGLE',
                UpdatedUtc TEXT NOT NULL,
                SheetName TEXT NOT NULL DEFAULT '',
                HeaderRow INTEGER NOT NULL DEFAULT 0,
                DataStartRow INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (ClientId) REFERENCES Clients(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS UX_SalesHeaderMappings_ClientFySignature
            ON SalesHeaderMappings(ClientId,FinancialYear,HeaderSignature COLLATE NOCASE);
            """;
        cmd.ExecuteNonQuery();
        EnsureColumn(c, "SalesHeaderMappings", "SheetName", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(c, "SalesHeaderMappings", "HeaderRow", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(c, "SalesHeaderMappings", "DataStartRow", "INTEGER NOT NULL DEFAULT 0");
    }

    public IReadOnlyDictionary<string,string>? Get(long clientId,string financialYear,string headerSignature)
    {
        using var c=Open();using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT MappingJson FROM SalesHeaderMappings WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND HeaderSignature=$Signature LIMIT 1;";
        Scope(cmd,clientId,financialYear,headerSignature);
        var json=Convert.ToString(cmd.ExecuteScalar())??string.Empty;
        if(json.Length==0)return null;
        try{return JsonSerializer.Deserialize<Dictionary<string,string>>(json);}catch{return null;}
    }

    public void Save(long clientId,string financialYear,string headerSignature,IReadOnlyDictionary<string,string> mapping,string gstTreatment,string taxColumnMode)
    {
        SaveProfile(clientId, financialYear, new SalesMappingProfile
        {
            HeaderSignature = headerSignature,
            Mapping = mapping,
            GstTreatment = string.IsNullOrWhiteSpace(gstTreatment) ? "AUTO" : gstTreatment,
            TaxColumnMode = string.IsNullOrWhiteSpace(taxColumnMode) ? "SINGLE" : taxColumnMode
        });
    }

    public void Delete(long clientId,string financialYear,string headerSignature){using var c=Open();using var cmd=c.CreateCommand();cmd.CommandText="DELETE FROM SalesHeaderMappings WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND HeaderSignature=$Signature;";Scope(cmd,clientId,financialYear,headerSignature);cmd.ExecuteNonQuery();}

    public (string GstTreatment,string TaxColumnMode) GetOptions(long clientId,string financialYear,string headerSignature)
    {
        using var c=Open();using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT GstTreatment,TaxColumnMode FROM SalesHeaderMappings WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND HeaderSignature=$Signature LIMIT 1;";
        Scope(cmd,clientId,financialYear,headerSignature);
        using var r=cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1)) : ("AUTO", "SINGLE");
    }

    public SalesMappingProfile? GetProfile(long clientId, string financialYear, string headerSignature)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT HeaderSignature,SheetName,HeaderRow,DataStartRow,GstTreatment,TaxColumnMode,MappingJson
            FROM SalesHeaderMappings
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear AND HeaderSignature=$Signature
            LIMIT 1;
            """;
        Scope(cmd, clientId, financialYear, headerSignature);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadProfile(reader) : null;
    }

    public IReadOnlyList<SalesMappingProfile> GetAllProfiles(long clientId, string financialYear)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT HeaderSignature,SheetName,HeaderRow,DataStartRow,GstTreatment,TaxColumnMode,MappingJson
            FROM SalesHeaderMappings
            WHERE ClientId=$ClientId AND FinancialYear=$FinancialYear
            ORDER BY UpdatedUtc DESC, Id DESC;
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$FinancialYear", (financialYear ?? string.Empty).Trim());
        var list = new List<SalesMappingProfile>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var profile = ReadProfile(reader);
            if (profile is not null) list.Add(profile);
        }
        return list;
    }

    public IReadOnlyList<SalesMappingProfile> GetReusableProfiles(long clientId, string financialYear)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT HeaderSignature,SheetName,HeaderRow,DataStartRow,GstTreatment,TaxColumnMode,MappingJson
            FROM SalesHeaderMappings
            ORDER BY
                CASE WHEN ClientId=$ClientId AND FinancialYear=$FinancialYear THEN 0
                     WHEN ClientId=$ClientId THEN 1
                     ELSE 2 END,
                UpdatedUtc DESC,
                Id DESC;
            """;
        cmd.Parameters.AddWithValue("$ClientId", clientId);
        cmd.Parameters.AddWithValue("$FinancialYear", (financialYear ?? string.Empty).Trim());
        var list = new List<SalesMappingProfile>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var profile = ReadProfile(reader);
            if (profile is not null) list.Add(profile);
        }
        return list;
    }

    public void SaveProfile(long clientId, string financialYear, SalesMappingProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO SalesHeaderMappings
                (ClientId,FinancialYear,HeaderSignature,MappingJson,GstTreatment,TaxColumnMode,UpdatedUtc,SheetName,HeaderRow,DataStartRow)
            VALUES
                ($ClientId,$FinancialYear,$Signature,$Json,$Gst,$Tax,$Now,$SheetName,$HeaderRow,$DataStartRow)
            ON CONFLICT(ClientId,FinancialYear,HeaderSignature) DO UPDATE SET
                MappingJson=excluded.MappingJson,
                GstTreatment=excluded.GstTreatment,
                TaxColumnMode=excluded.TaxColumnMode,
                UpdatedUtc=excluded.UpdatedUtc,
                SheetName=CASE WHEN excluded.SheetName <> '' THEN excluded.SheetName ELSE SalesHeaderMappings.SheetName END,
                HeaderRow=CASE WHEN excluded.HeaderRow > 0 THEN excluded.HeaderRow ELSE SalesHeaderMappings.HeaderRow END,
                DataStartRow=CASE WHEN excluded.DataStartRow > 0 THEN excluded.DataStartRow ELSE SalesHeaderMappings.DataStartRow END;
            """;
        Scope(cmd, clientId, financialYear, profile.HeaderSignature);
        cmd.Parameters.AddWithValue("$Json", JsonSerializer.Serialize(profile.Mapping));
        cmd.Parameters.AddWithValue("$Gst", (string.IsNullOrWhiteSpace(profile.GstTreatment) ? "AUTO" : profile.GstTreatment).Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("$Tax", (string.IsNullOrWhiteSpace(profile.TaxColumnMode) ? "SINGLE" : profile.TaxColumnMode).Trim().ToUpperInvariant());
        cmd.Parameters.AddWithValue("$Now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$SheetName", (profile.SheetName ?? string.Empty).Trim());
        cmd.Parameters.AddWithValue("$HeaderRow", Math.Max(0, profile.HeaderRow));
        cmd.Parameters.AddWithValue("$DataStartRow", Math.Max(0, profile.DataStartRow));
        cmd.ExecuteNonQuery();
    }

    private static SalesMappingProfile? ReadProfile(SqliteDataReader reader)
    {
        Dictionary<string, string>? mapping;
        try { mapping = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(6)); }
        catch { return null; }
        if (mapping is null) return null;
        return new SalesMappingProfile
        {
            HeaderSignature = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
            SheetName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            HeaderRow = reader.IsDBNull(2) ? 0 : Math.Max(0, reader.GetInt32(2)),
            DataStartRow = reader.IsDBNull(3) ? 0 : Math.Max(0, reader.GetInt32(3)),
            GstTreatment = reader.IsDBNull(4) || string.IsNullOrWhiteSpace(reader.GetString(4)) ? "AUTO" : reader.GetString(4),
            TaxColumnMode = reader.IsDBNull(5) || string.IsNullOrWhiteSpace(reader.GetString(5)) ? "SINGLE" : reader.GetString(5),
            Mapping = new Dictionary<string, string>(mapping, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({table});";
        using var reader = pragma.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                return;
        }
        reader.Close();
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    private static void Scope(SqliteCommand cmd,long id,string fy,string signature){cmd.Parameters.AddWithValue("$ClientId",id);cmd.Parameters.AddWithValue("$FinancialYear",(fy??string.Empty).Trim());cmd.Parameters.AddWithValue("$Signature",(signature??string.Empty).Trim());}
    private SqliteConnection Open(){
        return SqliteConnectionPolicy.Open(_connectionString);
    }
}
