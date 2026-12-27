using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AccountingAutomationHub.Infrastructure.Persistence;

public static class ApplicationPerformanceTrace
{
    private static readonly ConcurrentQueue<string> Pending = new();
    private static int _flushScheduled;

    public static string LogPath => Path.Combine(ApplicationDataPaths.RootFolder, "Logs", "performance-trace.csv");

    public static IDisposable Measure(string operation, string detail = "") =>
        new Measurement(operation, detail);

    private const long MaxTraceBytes = 5L * 1024 * 1024;
    private const int MaxRotatedArchives = 2;

    public static void Record(string operation, double durationMs, string detail = "")
    {
        try
        {
            // Avoid Process.Threads.Count on the 1s UI heartbeat (triggers expensive kernel NtQuerySystemInformation);
            // use cheap Environment.WorkingSet + GC managed bytes + ThreadPool.ThreadCount instead.
            var line = string.Join(",", new[]
            {
                Csv(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)),
                Csv(operation),
                durationMs.ToString("0.0", CultureInfo.InvariantCulture),
                Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture),
                Environment.WorkingSet.ToString(CultureInfo.InvariantCulture),
                GC.GetTotalMemory(false).ToString(CultureInfo.InvariantCulture),
                ThreadPool.ThreadCount.ToString(CultureInfo.InvariantCulture),
                Csv(detail)
            });
            Pending.Enqueue(line);
            ScheduleFlush();
        }
        catch { }
    }

    private static void ScheduleFlush()
    {
        if (Interlocked.Exchange(ref _flushScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(80).ConfigureAwait(false);
                Flush();
            }
            finally
            {
                Interlocked.Exchange(ref _flushScheduled, 0);
                if (!Pending.IsEmpty) ScheduleFlush();
            }
        });
    }

    private static void Flush()
    {
        try
        {
            var folder = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(folder);
            RotateIfNeeded(folder, LogPath);
            var newFile = !File.Exists(LogPath);
            var builder = new StringBuilder();
            if (newFile) builder.AppendLine("Timestamp,Operation,DurationMs,ThreadId,WorkingSetBytes,PrivateBytes,ProcessThreads,Detail");
            while (Pending.TryDequeue(out var line)) builder.AppendLine(line);
            if (builder.Length > 0) File.AppendAllText(LogPath, builder.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    public static void RotateIfNeeded(string folder, string logPath)
    {
        if (!File.Exists(logPath)) return;
        var info = new FileInfo(logPath);
        if (info.Length < MaxTraceBytes) return;

        var archive = Path.Combine(folder, $"performance-trace-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        File.Move(logPath, archive, true);
        foreach (var stale in Directory.EnumerateFiles(folder, "performance-trace-*.csv")
                     .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                     .Skip(MaxRotatedArchives))
        {
            try { File.Delete(stale); } catch { }
        }
    }

    private static string Csv(string value)
    {
        var text = (value ?? string.Empty).Replace("\"", "\"\"", StringComparison.Ordinal);
        return "\"" + text + "\"";
    }

    private sealed class Measurement(string operation, string detail) : IDisposable
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stopwatch.Stop();
            Record(operation, _stopwatch.Elapsed.TotalMilliseconds, detail);
        }
    }
}
