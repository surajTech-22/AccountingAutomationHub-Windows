#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace AccountingAutomationHub.Infrastructure.Persistence;

/// <summary>
/// Tracks SQLite main/WAL mutations caused by control-plane / telemetry / preference writes
/// (e.g., LAN heartbeats, device presence, posture, session sliding expiry, UI settings)
/// so the 1-second accounting cache change monitor does not mistake them for accounting edits.
/// </summary>
public static class SqliteNonAccountingWriteTracker
{
    private sealed class DbStampState
    {
        public readonly object Gate = new();
        public int ActiveNonAccountingWrites;
        public bool Initialized;
        public long AccountingEpoch = 1;
        public string LastKnownRaw = string.Empty;
        public string LastAccountingRaw = string.Empty;
    }

    private static readonly ConcurrentDictionary<string, DbStampState> States =
        new(StringComparer.OrdinalIgnoreCase);

    public static string RawSourceStamp(string? databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return string.Empty;
        var builder = new StringBuilder();
        foreach (var path in new[] { databasePath, databasePath + "-wal" })
        {
            var file = new FileInfo(path);
            builder.Append(file.Exists ? file.Length : -1L).Append(':')
                .Append(file.Exists ? file.LastWriteTimeUtc.Ticks : 0L).Append('|');
        }
        return builder.ToString();
    }

    public static string GetLogicalSourceStamp(string? databasePath)
    {
        var key = NormalizePath(databasePath);
        if (key.Length == 0) return string.Empty;

        var state = States.GetOrAdd(key, static _ => new DbStampState());
        lock (state.Gate)
        {
            if (!state.Initialized)
            {
                var init = RawSourceStamp(key);
                state.LastKnownRaw = init;
                state.LastAccountingRaw = init;
                state.Initialized = true;
                return FormatStamp(state);
            }

            if (state.ActiveNonAccountingWrites > 0)
                return FormatStamp(state);

            var raw = RawSourceStamp(key);
            if (!string.Equals(raw, state.LastKnownRaw, StringComparison.Ordinal))
            {
                state.LastKnownRaw = raw;
                state.LastAccountingRaw = raw;
                checked { state.AccountingEpoch++; }
            }
            return FormatStamp(state);
        }
    }

    public static void RunNonAccountingWrite(string? databasePath, Action writeAction)
    {
        ArgumentNullException.ThrowIfNull(writeAction);
        RunNonAccountingWrite(databasePath, () =>
        {
            writeAction();
            return true;
        });
    }

    public static T RunNonAccountingWrite<T>(string? databasePath, Func<T> writeAction)
    {
        ArgumentNullException.ThrowIfNull(writeAction);
        var key = NormalizePath(databasePath);
        if (key.Length == 0) return writeAction();

        var state = States.GetOrAdd(key, static _ => new DbStampState());
        lock (state.Gate)
        {
            if (!state.Initialized)
            {
                var init = RawSourceStamp(key);
                state.LastKnownRaw = init;
                state.LastAccountingRaw = init;
                state.Initialized = true;
            }
            else if (state.ActiveNonAccountingWrites == 0)
            {
                var preRaw = RawSourceStamp(key);
                if (!string.Equals(preRaw, state.LastKnownRaw, StringComparison.Ordinal))
                {
                    checked { state.AccountingEpoch++; }
                    state.LastAccountingRaw = preRaw;
                    state.LastKnownRaw = preRaw;
                }
            }
            state.ActiveNonAccountingWrites++;
        }

        try
        {
            return writeAction();
        }
        finally
        {
            lock (state.Gate)
            {
                state.ActiveNonAccountingWrites = Math.Max(0, state.ActiveNonAccountingWrites - 1);
                if (state.ActiveNonAccountingWrites == 0)
                    state.LastKnownRaw = RawSourceStamp(key);
            }
        }
    }

    public static void NotifyAccountingWrite(string? databasePath)
    {
        var key = NormalizePath(databasePath);
        if (key.Length == 0) return;

        var state = States.GetOrAdd(key, static _ => new DbStampState());
        lock (state.Gate)
        {
            var raw = RawSourceStamp(key);
            state.Initialized = true;
            checked { state.AccountingEpoch++; }
            state.LastAccountingRaw = raw;
            state.LastKnownRaw = raw;
        }
    }

    private static string FormatStamp(DbStampState state) =>
        $"{state.AccountingEpoch}|{state.LastAccountingRaw}";

    private static string NormalizePath(string? databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return string.Empty;
        try { return Path.GetFullPath(databasePath.Trim()); }
        catch { return databasePath.Trim(); }
    }
}
