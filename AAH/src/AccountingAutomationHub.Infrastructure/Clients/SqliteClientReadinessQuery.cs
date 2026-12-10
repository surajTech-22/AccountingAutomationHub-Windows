using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Infrastructure.Clients;

public sealed record ClientReadinessCounts(
    int UnmappedBankRows,
    int TwoBMismatches,
    int PendingMobileScans);

public static class SqliteClientReadinessQuery
{
    public static IReadOnlyDictionary<(long ClientId, string FinancialYear), ClientReadinessCounts> LoadAll(
        string? databasePath = null)
    {
        var path = string.IsNullOrWhiteSpace(databasePath)
            ? ApplicationDataPaths.DatabasePath
            : Path.GetFullPath(databasePath);
        if (!File.Exists(path))
            return new Dictionary<(long, string), ClientReadinessCounts>();

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        };

        var result = new Dictionary<(long ClientId, string FinancialYear), (int Bank, int TwoB)>();
        try
        {
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();

            var hasBank = false;
            var hasPurchase = false;
            using (var tableCmd = connection.CreateCommand())
            {
                tableCmd.CommandText =
                    "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('BankTransactions','PurchaseRecords');";
                using var tableReader = tableCmd.ExecuteReader();
                while (tableReader.Read())
                {
                    var name = tableReader.GetString(0);
                    if (name.Equals("BankTransactions", StringComparison.OrdinalIgnoreCase)) hasBank = true;
                    else if (name.Equals("PurchaseRecords", StringComparison.OrdinalIgnoreCase)) hasPurchase = true;
                }
            }

            if (!hasBank && !hasPurchase)
                return new Dictionary<(long, string), ClientReadinessCounts>();

            var queries = new List<string>(2);
            if (hasBank)
            {
                queries.Add(
                    """
                    SELECT 'bank' AS Kind, ClientId, UPPER(TRIM(FinancialYear)) AS Fy, COUNT(*) AS Cnt
                    FROM BankTransactions
                    WHERE COALESCE(RecordStatus, 'Active') = 'Active'
                      AND (TRIM(COALESCE(LedgerName, '')) = '' OR MappingStatus = 'Mapping Required')
                    GROUP BY ClientId, UPPER(TRIM(FinancialYear))
                    """);
            }

            if (hasPurchase)
            {
                queries.Add(
                    """
                    SELECT '2b' AS Kind, ClientId, UPPER(TRIM(FinancialYear)) AS Fy, COUNT(*) AS Cnt
                    FROM PurchaseRecords
                    WHERE TRIM(COALESCE(ReconciliationStatus, '')) <> ''
                      AND (ReconciliationStatus LIKE '%Difference%'
                           OR ReconciliationStatus LIKE '%Mismatch%'
                           OR ReconciliationStatus LIKE '%Not Found%'
                           OR ReconciliationStatus LIKE '%Only in%')
                    GROUP BY ClientId, UPPER(TRIM(FinancialYear))
                    """);
            }

            using var command = connection.CreateCommand();
            command.CommandText = string.Join(Environment.NewLine + "UNION ALL" + Environment.NewLine, queries) + ";";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var kind = reader.GetString(0);
                var clientId = reader.GetInt64(1);
                var fy = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                var count = reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture);
                if (clientId <= 0 || fy.Length == 0 || count <= 0) continue;

                var key = (clientId, fy);
                result.TryGetValue(key, out var existing);
                result[key] = kind == "bank"
                    ? (existing.Bank + count, existing.TwoB)
                    : (existing.Bank, existing.TwoB + count);
            }
        }
        catch
        {
            // Readiness badges are advisory; never block Client Directory loading if DB is locked/unavailable.
        }

        var output = new Dictionary<(long ClientId, string FinancialYear), ClientReadinessCounts>(result.Count);
        foreach (var pair in result)
            output[pair.Key] = new ClientReadinessCounts(pair.Value.Bank, pair.Value.TwoB, 0);
        return output;
    }
}
