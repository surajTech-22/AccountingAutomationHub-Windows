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
    private static long _accountingDataRevision = 1;
    private static long _globalNonClientRevision = 1;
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
