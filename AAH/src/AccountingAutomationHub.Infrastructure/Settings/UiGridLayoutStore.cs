using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccountingAutomationHub.Infrastructure.Persistence;

namespace AccountingAutomationHub.Infrastructure.Settings;

public sealed class UiGridColumnLayoutState
{
    public List<string> ColumnOrder { get; set; } = [];
    public List<string> HiddenColumns { get; set; } = [];
    public DateTime UpdatedUtc { get; set; }
}

public sealed class UiGridRowVisibilityState
{
    public List<string> HiddenRowKeys { get; set; } = [];
    public bool ShowHiddenRows { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public sealed class UiCardDeckLayoutState
{
    public List<string> CardOrder { get; set; } = [];
    public List<string> HiddenCards { get; set; } = [];
    public DateTime UpdatedUtc { get; set; }
}

public sealed class UiWorkspaceLayoutSnapshot
{
    public int Version { get; set; } = 1;
    public Dictionary<string, UiGridColumnLayoutState> Grids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, UiGridRowVisibilityState> RowVisibility { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, UiCardDeckLayoutState> CardDecks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Thread-safe atomic JSON persistence store for user-customized DataGrid column placement/visibility,
/// per-grid/client/FY hidden row keys, and draggable KPI card deck arrangements.
/// Stored in ui-workspace-layout.json under ApplicationDataPaths.DataFolder so accounting databases remain untouched.
/// </summary>
public sealed class UiGridLayoutStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static UiGridLayoutStore Default { get; } = new();

    private readonly object _sync = new();
    private readonly string? _explicitFilePath;
    private string? _loadedFilePath;
    private DateTime _loadedWriteTimeUtc = DateTime.MinValue;
    private UiWorkspaceLayoutSnapshot _snapshot = CreateEmptySnapshot();

    public UiGridLayoutStore()
    {
        _explicitFilePath = null;
    }

    public UiGridLayoutStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _explicitFilePath = Path.GetFullPath(filePath.Trim());
    }

    public string FilePath => ResolveActiveFilePath();

    private string ResolveActiveFilePath() =>
        _explicitFilePath ?? Path.Combine(ApplicationDataPaths.DataFolder, "ui-workspace-layout.json");

    public UiGridColumnLayoutState? GetGridColumnLayout(string gridKey)
    {
        if (string.IsNullOrWhiteSpace(gridKey)) return null;
        lock (_sync)
        {
            EnsureLoadedLocked();
            if (!_snapshot.Grids.TryGetValue(gridKey.Trim(), out var existing))
                return null;

            return new UiGridColumnLayoutState
            {
                ColumnOrder = [.. existing.ColumnOrder],
                HiddenColumns = [.. existing.HiddenColumns],
                UpdatedUtc = existing.UpdatedUtc
            };
        }
    }

    public void SaveGridColumnLayout(
        string gridKey,
        IReadOnlyList<string> columnOrder,
        IReadOnlyList<string> hiddenColumns)
    {
        if (string.IsNullOrWhiteSpace(gridKey)) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            var normalizedKey = gridKey.Trim();
            _snapshot.Grids[normalizedKey] = new UiGridColumnLayoutState
            {
                ColumnOrder = NormalizeDistinct(columnOrder),
                HiddenColumns = NormalizeDistinct(hiddenColumns),
                UpdatedUtc = DateTime.UtcNow
            };
            SaveSnapshotLocked();
        }
    }

    public void ClearGridColumnLayout(string gridKey)
    {
        if (string.IsNullOrWhiteSpace(gridKey)) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            if (_snapshot.Grids.Remove(gridKey.Trim()))
                SaveSnapshotLocked();
        }
    }

    public UiGridRowVisibilityState GetRowVisibility(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
            return new UiGridRowVisibilityState();

        lock (_sync)
        {
            EnsureLoadedLocked();
            if (!_snapshot.RowVisibility.TryGetValue(scopeKey.Trim(), out var existing))
                return new UiGridRowVisibilityState();

            return new UiGridRowVisibilityState
            {
                HiddenRowKeys = [.. existing.HiddenRowKeys],
                ShowHiddenRows = existing.ShowHiddenRows,
                UpdatedUtc = existing.UpdatedUtc
            };
        }
    }

    public void HideRows(string scopeKey, IEnumerable<string> rowKeys)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || rowKeys is null) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            var normalizedScope = scopeKey.Trim();
            var state = GetOrCreateRowStateLocked(normalizedScope);
            var set = new HashSet<string>(state.HiddenRowKeys, StringComparer.OrdinalIgnoreCase);
            var changed = false;

            foreach (var rawKey in rowKeys)
            {
                var key = (rawKey ?? string.Empty).Trim();
                if (key.Length > 0 && set.Add(key))
                {
                    state.HiddenRowKeys.Add(key);
                    changed = true;
                }
            }

            if (changed)
            {
                state.UpdatedUtc = DateTime.UtcNow;
                SaveSnapshotLocked();
            }
        }
    }

    public void UnhideRows(string scopeKey, IEnumerable<string> rowKeys)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || rowKeys is null) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            var normalizedScope = scopeKey.Trim();
            if (!_snapshot.RowVisibility.TryGetValue(normalizedScope, out var state))
                return;

            var toRemove = new HashSet<string>(
                rowKeys.Select(k => (k ?? string.Empty).Trim()).Where(k => k.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            if (toRemove.Count == 0)
                return;

            var removed = state.HiddenRowKeys.RemoveAll(k => toRemove.Contains(k));
            if (removed > 0)
            {
                if (state.HiddenRowKeys.Count == 0)
                    state.ShowHiddenRows = false;
                state.UpdatedUtc = DateTime.UtcNow;
                CleanupOrKeepRowStateLocked(normalizedScope, state);
                SaveSnapshotLocked();
            }
        }
    }

    public void UnhideAllRows(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            var normalizedScope = scopeKey.Trim();
            if (_snapshot.RowVisibility.Remove(normalizedScope))
                SaveSnapshotLocked();
        }
    }

    public void SetShowHiddenRows(string scopeKey, bool showHidden)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            var normalizedScope = scopeKey.Trim();
            var state = GetOrCreateRowStateLocked(normalizedScope);
            if (state.ShowHiddenRows == showHidden)
                return;

            state.ShowHiddenRows = showHidden;
            state.UpdatedUtc = DateTime.UtcNow;
            CleanupOrKeepRowStateLocked(normalizedScope, state);
            SaveSnapshotLocked();
        }
    }

    public UiCardDeckLayoutState? GetCardDeckLayout(string deckKey)
    {
        if (string.IsNullOrWhiteSpace(deckKey)) return null;
        lock (_sync)
        {
            EnsureLoadedLocked();
            if (!_snapshot.CardDecks.TryGetValue(deckKey.Trim(), out var existing))
                return null;

            return new UiCardDeckLayoutState
            {
                CardOrder = [.. existing.CardOrder],
                HiddenCards = [.. existing.HiddenCards],
                UpdatedUtc = existing.UpdatedUtc
            };
        }
    }

    public void SaveCardDeckLayout(
        string deckKey,
        IReadOnlyList<string> cardOrder,
        IReadOnlyList<string> hiddenCards)
    {
        if (string.IsNullOrWhiteSpace(deckKey)) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            var normalizedKey = deckKey.Trim();
            _snapshot.CardDecks[normalizedKey] = new UiCardDeckLayoutState
            {
                CardOrder = NormalizeDistinct(cardOrder),
                HiddenCards = NormalizeDistinct(hiddenCards),
                UpdatedUtc = DateTime.UtcNow
            };
            SaveSnapshotLocked();
        }
    }

    public void ClearCardDeckLayout(string deckKey)
    {
        if (string.IsNullOrWhiteSpace(deckKey)) return;
        lock (_sync)
        {
            EnsureLoadedLocked();
            if (_snapshot.CardDecks.Remove(deckKey.Trim()))
                SaveSnapshotLocked();
        }
    }

    private UiGridRowVisibilityState GetOrCreateRowStateLocked(string normalizedScope)
    {
        if (!_snapshot.RowVisibility.TryGetValue(normalizedScope, out var state))
        {
            state = new UiGridRowVisibilityState();
            _snapshot.RowVisibility[normalizedScope] = state;
        }
        return state;
    }

    private void CleanupOrKeepRowStateLocked(string normalizedScope, UiGridRowVisibilityState state)
    {
        if (state.HiddenRowKeys.Count == 0 && !state.ShowHiddenRows)
            _snapshot.RowVisibility.Remove(normalizedScope);
    }

    private void EnsureLoadedLocked()
    {
        var path = ResolveActiveFilePath();
        var writeTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

        if (string.Equals(_loadedFilePath, path, StringComparison.OrdinalIgnoreCase) &&
            writeTime == _loadedWriteTimeUtc)
        {
            return;
        }

        _loadedFilePath = path;
        _loadedWriteTimeUtc = writeTime;

        if (!File.Exists(path))
        {
            _snapshot = CreateEmptySnapshot();
            return;
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<UiWorkspaceLayoutSnapshot>(json, JsonOptions);
            _snapshot = NormalizeSnapshot(parsed);
        }
        catch
        {
            _snapshot = CreateEmptySnapshot();
        }
    }

    private void SaveSnapshotLocked()
    {
        var path = ResolveActiveFilePath();
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(_snapshot, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, path, overwrite: true);
            _loadedFilePath = path;
            _loadedWriteTimeUtc = File.GetLastWriteTimeUtc(path);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* Ignore cleanup failure */ }
            }
        }
    }

    private static UiWorkspaceLayoutSnapshot CreateEmptySnapshot() => new()
    {
        Version = 1,
        Grids = new Dictionary<string, UiGridColumnLayoutState>(StringComparer.OrdinalIgnoreCase),
        RowVisibility = new Dictionary<string, UiGridRowVisibilityState>(StringComparer.OrdinalIgnoreCase),
        CardDecks = new Dictionary<string, UiCardDeckLayoutState>(StringComparer.OrdinalIgnoreCase)
    };

    private static UiWorkspaceLayoutSnapshot NormalizeSnapshot(UiWorkspaceLayoutSnapshot? parsed)
    {
        if (parsed is null)
            return CreateEmptySnapshot();

        var normalized = CreateEmptySnapshot();
        normalized.Version = parsed.Version <= 0 ? 1 : parsed.Version;

        if (parsed.Grids is not null)
        {
            foreach (var pair in parsed.Grids)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                normalized.Grids[pair.Key.Trim()] = new UiGridColumnLayoutState
                {
                    ColumnOrder = NormalizeDistinct(pair.Value.ColumnOrder),
                    HiddenColumns = NormalizeDistinct(pair.Value.HiddenColumns),
                    UpdatedUtc = pair.Value.UpdatedUtc
                };
            }
        }

        if (parsed.RowVisibility is not null)
        {
            foreach (var pair in parsed.RowVisibility)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                var keys = NormalizeDistinct(pair.Value.HiddenRowKeys);
                if (keys.Count == 0 && !pair.Value.ShowHiddenRows) continue;
                normalized.RowVisibility[pair.Key.Trim()] = new UiGridRowVisibilityState
                {
                    HiddenRowKeys = keys,
                    ShowHiddenRows = pair.Value.ShowHiddenRows,
                    UpdatedUtc = pair.Value.UpdatedUtc
                };
            }
        }

        if (parsed.CardDecks is not null)
        {
            foreach (var pair in parsed.CardDecks)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null) continue;
                normalized.CardDecks[pair.Key.Trim()] = new UiCardDeckLayoutState
                {
                    CardOrder = NormalizeDistinct(pair.Value.CardOrder),
                    HiddenCards = NormalizeDistinct(pair.Value.HiddenCards),
                    UpdatedUtc = pair.Value.UpdatedUtc
                };
            }
        }

        return normalized;
    }

    private static List<string> NormalizeDistinct(IEnumerable<string>? source)
    {
        var list = new List<string>();
        if (source is null) return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in source)
        {
            var value = (raw ?? string.Empty).Trim();
            if (value.Length > 0 && seen.Add(value))
                list.Add(value);
        }
        return list;
    }
}

/// <summary>
/// Resolves deterministic non-destructive row identity keys and structural/summary row protections
/// across any module DataGrid item model without modifying Domain model classes.
/// </summary>
public static class UiGridRowKeyResolver
{
    private static readonly ConcurrentDictionary<Type, Dictionary<string, PropertyInfo>> PropertyMapCache = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ReadablePropertiesCache = new();

    private static readonly string[] PrimaryKeyProperties =
    [
        "RowKey",
        "StatementLineKey",
        "PersistentId",
        "PersistentRecordId",
        "RecordId",
        "EntryId",
        "MasterId",
        "InvoiceKey",
        "DocumentKey",
        "VoucherKey",
        "TransactionId",
        "LinkKey",
        "Id",
        "ClientCode",
        "PartyLedgerName",
        "LedgerName",
        "StockItemName",
        "AssetName",
        "YearMonth",
        "PeriodKey",
        "PeriodLabel",
        "AccountNumber",
        "FileName",
        "Name",
        "Label"
    ];

    private static readonly string[] RowTypeProperties = ["RowType", "LineType", "Kind"];
    private static readonly string[] StructuralFlagProperties =
    [
        "IsTotal",
        "IsSubtotal",
        "IsHeading",
        "IsHeader",
        "IsSummaryRow",
        "IsGroupHeader",
        "IsStructuralRow"
    ];
    private static readonly string[] SummaryLabelProperties = ["Label", "Particulars", "Description"];

    private static readonly HashSet<string> ProtectedRowTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Root",
        "Group",
        "Result",
        "ScheduleHeader",
        "Schedule",
        "Total",
        "Subtotal",
        "GrandTotal",
        "Header",
        "Heading",
        "Summary",
        "Section",
        "Footer"
    };

    private static readonly HashSet<string> RegularRowTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ledger",
        "Entry",
        "Transaction",
        "Row",
        "Item",
        "Detail",
        "Normal"
    };

    private static readonly HashSet<string> ExactSummaryLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Total",
        "Grand Total",
        "Net Profit",
        "Net Loss"
    };

    private static readonly string[] FingerprintDateProperties = ["Date", "TransactionDate", "VoucherDate", "GstDate", "PeriodDate", "ProcessedUtc"];
    private static readonly string[] FingerprintDocProperties = ["VoucherNumber", "DocumentNumber", "InvoiceNumber", "ReferenceNumber", "DocNo", "OdnOrTaxDocNo"];
    private static readonly string[] FingerprintDescProperties = ["Narration", "Particulars", "PartyName", "SupplierName", "CustomerName", "Description", "LedgerName", "PartyLedgerName"];
    private static readonly string[] FingerprintAmountProperties = ["Debit", "Credit", "Amount", "DocumentValue", "SourceDocumentValue", "ClosingBalance", "Closing", "TaxableValue"];

    public static bool IsStructuralOrProtectedRow(object? item)
    {
        if (item is null)
            return true;

        var type = item.GetType();
        if (type.FullName?.Contains("NamedObject", StringComparison.Ordinal) == true)
            return true;

        var map = GetPropertyMap(type);

        var hasStatementOrSummaryType = false;
        foreach (var rowTypeProp in RowTypeProperties)
        {
            var raw = ReadPropertyString(item, map, rowTypeProp);
            if (raw.Length == 0)
                continue;

            if (ProtectedRowTypes.Contains(raw))
                return true;

            if (!RegularRowTypes.Contains(raw))
                hasStatementOrSummaryType = true;
        }

        foreach (var flagProp in StructuralFlagProperties)
        {
            if (map.TryGetValue(flagProp, out var prop) &&
                prop.PropertyType == typeof(bool) &&
                ReadPropertyValue(item, prop) is true)
            {
                return true;
            }
        }

        if (hasStatementOrSummaryType)
        {
            foreach (var labelProp in SummaryLabelProperties)
            {
                var label = ReadPropertyString(item, map, labelProp);
                if (label.Length > 0 &&
                    (label.StartsWith("Total ", StringComparison.OrdinalIgnoreCase) || ExactSummaryLabels.Contains(label)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static string? ResolveStableRowKey(object? item)
    {
        if (item is null)
            return null;

        var type = item.GetType();
        if (type.FullName?.Contains("NamedObject", StringComparison.Ordinal) == true)
            return null;

        var map = GetPropertyMap(type);

        foreach (var keyProp in PrimaryKeyProperties)
        {
            if (!map.TryGetValue(keyProp, out var prop))
                continue;

            if (TryFormatKeyValue(ReadPropertyValue(item, prop), out var formatted))
                return $"{type.Name}:{formatted}";
        }

        if (map.TryGetValue("Model", out var modelProp))
        {
            var model = ReadPropertyValue(item, modelProp);
            if (model is not null)
            {
                var modelMap = GetPropertyMap(model.GetType());
                foreach (var keyProp in new[] { "RowKey", "StatementLineKey", "PersistentId", "EntryId", "MasterId" })
                {
                    if (modelMap.TryGetValue(keyProp, out var prop) &&
                        TryFormatKeyValue(ReadPropertyValue(model, prop), out var formatted))
                    {
                        return $"{type.Name}:{formatted}";
                    }
                }
            }
        }

        return BuildFingerprintKey(item, type, map);
    }

    public static string BuildRowSummary(object? item)
    {
        if (item is null)
            return string.Empty;

        var map = GetPropertyMap(item.GetType());
        var parts = new List<string>(4);

        var date = ReadFirstFormatted(item, map, FingerprintDateProperties);
        var doc = ReadFirstFormatted(item, map, FingerprintDocProperties);
        var desc = ReadFirstFormatted(item, map, FingerprintDescProperties);
        if (desc.Length == 0)
            desc = ReadFirstFormatted(item, map, PrimaryKeyProperties);
        var amt = ReadFirstAmountFormatted(item, map, FingerprintAmountProperties);

        if (date.Length > 0) parts.Add(date);
        if (doc.Length > 0) parts.Add(doc);
        if (desc.Length > 0) parts.Add(desc.Length > 72 ? desc[..72] + "…" : desc);
        if (amt.Length > 0) parts.Add(amt);

        if (parts.Count == 0)
            parts.Add(ResolveStableRowKey(item) ?? item.ToString() ?? item.GetType().Name);

        return string.Join(" · ", parts);
    }

    private static string BuildFingerprintKey(object item, Type type, Dictionary<string, PropertyInfo> map)
    {
        var sb = new StringBuilder(128);
        AppendFirstMatchingGroup(sb, item, map, FingerprintDateProperties);
        AppendFirstMatchingGroup(sb, item, map, FingerprintDocProperties);
        AppendFirstMatchingGroup(sb, item, map, FingerprintDescProperties);
        AppendFirstMatchingGroup(sb, item, map, FingerprintAmountProperties);

        if (sb.Length == 0)
        {
            var scalars = GetReadableProperties(type)
                .Where(p => IsSimpleScalar(p.PropertyType))
                .Take(4);
            foreach (var prop in scalars)
            {
                var raw = ReadPropertyValue(item, prop);
                if (raw is null) continue;
                sb.Append(prop.Name).Append('=').Append(FormatScalar(raw)).Append('|');
            }
        }

        if (sb.Length == 0)
            sb.Append(type.FullName);

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        var hex = Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
        return $"{type.Name}:{hex}";
    }

    private static void AppendFirstMatchingGroup(
        StringBuilder sb,
        object item,
        Dictionary<string, PropertyInfo> map,
        string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!map.TryGetValue(candidate, out var prop))
                continue;

            var value = ReadPropertyValue(item, prop);
            if (value is null)
                continue;

            var formatted = FormatScalar(value);
            if (formatted.Length == 0)
                continue;

            sb.Append(candidate).Append('=').Append(formatted).Append('|');
            return;
        }
    }

    private static string ReadFirstFormatted(object item, Dictionary<string, PropertyInfo> map, string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!map.TryGetValue(candidate, out var prop))
                continue;
            var value = ReadPropertyValue(item, prop);
            if (value is null) continue;
            if (value is DateTime dt)
                return dt == default ? string.Empty : dt.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
            var text = Convert.ToString(value, CultureInfo.CurrentCulture)?.Trim() ?? string.Empty;
            if (text.Length > 0)
                return text;
        }
        return string.Empty;
    }

    private static string ReadFirstAmountFormatted(object item, Dictionary<string, PropertyInfo> map, string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!map.TryGetValue(candidate, out var prop))
                continue;
            var value = ReadPropertyValue(item, prop);
            if (value is null) continue;
            try
            {
                if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
                {
                    var dec = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    if (dec != 0m)
                        return dec.ToString("N2", CultureInfo.GetCultureInfo("en-IN"));
                }
            }
            catch { /* Ignore non-numeric conversion */ }
        }
        return string.Empty;
    }

    private static bool TryFormatKeyValue(object? raw, out string formatted)
    {
        formatted = string.Empty;
        if (raw is null)
            return false;

        switch (raw)
        {
            case string str:
                var trimmed = str.Trim();
                if (trimmed.Length == 0) return false;
                formatted = trimmed;
                return true;
            case Guid guid:
                if (guid == Guid.Empty) return false;
                formatted = guid.ToString("D");
                return true;
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                var number = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                if (number == 0) return false;
                formatted = number.ToString(CultureInfo.InvariantCulture);
                return true;
            case DateTime dt:
                if (dt == default) return false;
                formatted = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return true;
            default:
                var fallback = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                if (fallback.Length == 0) return false;
                formatted = fallback;
                return true;
        }
    }

    private static string FormatScalar(object raw) => raw switch
    {
        DateTime dt => dt == default ? string.Empty : dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal dec => dec.ToString("F2", CultureInfo.InvariantCulture),
        double dbl => dbl.ToString("F2", CultureInfo.InvariantCulture),
        float flt => flt.ToString("F2", CultureInfo.InvariantCulture),
        _ => (Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty).Trim()
    };

    private static bool IsSimpleScalar(Type t)
    {
        var underlying = Nullable.GetUnderlyingType(t) ?? t;
        return underlying.IsPrimitive ||
               underlying == typeof(string) ||
               underlying == typeof(decimal) ||
               underlying == typeof(DateTime) ||
               underlying == typeof(Guid) ||
               underlying.IsEnum;
    }

    private static Dictionary<string, PropertyInfo> GetPropertyMap(Type type) =>
        PropertyMapCache.GetOrAdd(type, static t =>
        {
            var dict = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in GetReadableProperties(t))
                dict.TryAdd(prop.Name, prop);
            return dict;
        });

    private static PropertyInfo[] GetReadableProperties(Type type) =>
        ReadablePropertiesCache.GetOrAdd(type, static t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .ToArray());

    private static string ReadPropertyString(object item, Dictionary<string, PropertyInfo> map, string propertyName)
    {
        if (!map.TryGetValue(propertyName, out var prop))
            return string.Empty;
        return Convert.ToString(ReadPropertyValue(item, prop), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
    }

    private static object? ReadPropertyValue(object item, PropertyInfo prop)
    {
        try { return prop.GetValue(item); }
        catch { return null; }
    }
}
