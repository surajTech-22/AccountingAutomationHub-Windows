using System.Collections.Concurrent;
using System.Threading;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Monotonic in-process revision for authoritative Main Server accounting changes.
/// LAN clients use it only as a cheap invalidation signal; the actual data remains the
/// server-built read-only snapshot and is downloaded only after the revision changes.
/// </summary>
public static class NetworkLiveRevisionTracker
{
    // v4.0.0.759: Seed from UTC Unix milliseconds instead of 1 so a Main Server restart/update
    // ALWAYS yields a strictly new revision (never colliding 1 == 1 with an already-open LAN client)
    // while keeping per-client revision scoping 100% preserved.
    private static readonly long BootBaseRevision = Math.Max(2L, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private static long _accountingDataRevision = BootBaseRevision;
    private static long _globalNonClientRevision = BootBaseRevision;
    private static readonly ConcurrentDictionary<long, long> _clientRevisions = new();

    public static long AccountingDataRevision => Interlocked.Read(ref _accountingDataRevision);

    public static long BumpAccountingData() => BumpAccountingData(0);

    public static long BumpAccountingData(long clientId)
    {
        var rev = Interlocked.Increment(ref _accountingDataRevision);
        if (clientId > 0)
        {
            _clientRevisions.AddOrUpdate(clientId, rev, (_, current) => Math.Max(current, rev));
        }
        else
        {
            while (true)
            {
                var current = Volatile.Read(ref _globalNonClientRevision);
                if (rev <= current) break;
                if (Interlocked.CompareExchange(ref _globalNonClientRevision, rev, current) == current)
                    break;
            }
        }
        return rev;
    }

    public static long GetRevisionForClients(IReadOnlyCollection<long>? allowedClientIds)
    {
        if (allowedClientIds is null)
            return AccountingDataRevision;

        var max = Math.Max(1L, Volatile.Read(ref _globalNonClientRevision));
        foreach (var clientId in allowedClientIds)
        {
            if (clientId > 0 && _clientRevisions.TryGetValue(clientId, out var clientRev) && clientRev > max)
                max = clientRev;
        }
        return max;
    }
}
