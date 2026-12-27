using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Public GitHub stable-release updater for the local MainServer/standalone desktop.
/// LAN clients must keep using their separately enrolled Main Server update channel.
/// Uses the same public-GitHub release + SHA256 distribution model as DeskSpace.
/// If *both* executables are Authenticode signed they must share the same
/// trusted certificate; two unsigned executables use pinned GitHub HTTPS
/// release URLs and SHA256-verified owner-controlled release assets.
/// This is weaker than code signing and requires protecting repository releases.
/// </summary>
internal static class GitHubAutoUpdateService
{
    internal const string ReleaseApi =
        "https://api.github.com/repos/surajTech-22/AccountingAutomationHub-Windows/releases/latest";
    internal const string UpdateAssetName = "AAH_Update.exe";
    internal const string ChecksumAssetName = "AAH_Update.exe.sha256";
    internal const string ProtocolAssetName = "AAH_AutoUpdate.json";
    internal const string Protocol = "AAH-GITHUB-AUTOUPDATE-v1";

    // A signal is only a wakeup hint; every update must still pass the exact
    // GitHub release, protocol, publisher and SHA256 checks below.
    internal const string ReleaseSignalUrl =
        "https://ntfy.sh/aah-surajtech22-windows-release-signal-v1/sse";
    // Replay the latest cached release hint when reconnecting. A release hint
    // is untrusted; GitHub's latest stable manifest and SHA256 remain authority.
    // This is one persistent event subscription, NOT periodic GitHub polling.
    internal const string ReleaseSignalReplayUrl = ReleaseSignalUrl + "?since=latest";
    internal static readonly TimeSpan ReleaseStreamIdleTimeout = TimeSpan.FromMinutes(3);
    private static readonly HttpClient Client = CreateClient();
    private static int _started;
    private static int _updateLaunched;
    // Serialize checks started by startup, SSE replay and reconnect within one
    // application instance. Do not run overlapping downloads in the same process.
    private static readonly SemaphoreSlim CheckGate = new(1, 1);
    private static int _duplicateInstallationNotified;
    // A transient failed host (for example a stalled HTTPS body) gets one
    // bounded same-session recovery. Never poll GitHub on an interval and never
    // restart an unsafe/blocked Tally operation.
    private static int _oneShotFailedHostRetryUsed;

    // A verified update host has exclusive ownership of this installation.
    // Avoid a second updater launch when release events replay.
    internal static bool IsUpdateInProgress()
    {
        try
        {
            using var mutex = Mutex.OpenExisting(@"Local\AccountingAutomationHub.GitHubUpdate.v1");
            try
            {
                if (!mutex.WaitOne(0)) return true;
                mutex.ReleaseMutex();
                return false;
            }
            catch (AbandonedMutexException)
            {
                mutex.ReleaseMutex();
                return false;
            }
        }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static readonly object EtagSync = new();
    private static string? _lastUpToDateEtag;
    private static string? _lastUpToDateTag;
    private static DateTime _lastFallbackCheckUtc = DateTime.UtcNow;

    internal static void Start(bool isLanClient)
    {
        if (isLanClient || Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(CheckLoopAsync);
    }

    private static async Task CheckLoopAsync()
    {
        // One startup check catches releases published while this PC was offline.
        // Afterwards subscribe to release-published events with bounded backoff + ETag fallback if ntfy is unavailable.
        try { await CheckOnceAsync().ConfigureAwait(false); }
        catch (Exception ex) { Log("startup check failed: " + ex.Message); }
        var consecutiveFailures = 0;
        while (true)
        {
            bool connected = false;
            TimeSpan? retryAfterDelay = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseSignalReplayUrl);
                using var response = await Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if ((int)response.StatusCode == 429)
                {
                    retryAfterDelay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2);
                    throw new HttpRequestException("ntfy.sh returned HTTP 429 Too Many Requests.");
                }
                response.EnsureSuccessStatusCode();
                connected = true;
                consecutiveFailures = 0;
                Log("release event stream connected (cached latest event replay enabled)");
                // A reconnect can be the first indication of an update missed
                // during a DNS failure, router stall, sleep or stale SSE stream.
                try { await CheckOnceAsync().ConfigureAwait(false); }
                catch (Exception ex) { Log("event reconnect catch-up failed: " + ex.Message); }
                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (true)
                {
                    // ntfy sends keepalives. A connection which silently stops
                    // delivering even those must not remain blocked forever.
                    using var idle = new CancellationTokenSource(ReleaseStreamIdleTimeout);
                    string? line;
                    try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (idle.IsCancellationRequested)
                    {
                        Log("release SSE stream idle beyond 3 minutes; reconnecting and checking the latest verified GitHub release");
                        break;
                    }
                    if (line is null)
                    {
                        Log("release SSE stream ended; reconnecting");
                        break;
                    }
                    if (!TryGetReleaseSignalVersion(line, out var releaseTag)) continue;
                    Log("release event received: " + releaseTag);
                    await CheckOnceAsync(releaseTag).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log("release event connection interrupted: " + ex.Message);
            }

            if (!connected)
            {
                consecutiveFailures = Math.Min(consecutiveFailures + 1, 6);
                // If ntfy is unavailable or rate-limited for >=30 minutes, perform one conditional ETag check
                // (HTTP 304 does not count against GitHub's unauthenticated rate limit).
                if ((DateTime.UtcNow - _lastFallbackCheckUtc) >= TimeSpan.FromMinutes(30))
                {
                    _lastFallbackCheckUtc = DateTime.UtcNow;
                    try { await CheckOnceAsync().ConfigureAwait(false); }
                    catch (Exception ex) { Log("conditional ETag fallback check failed: " + ex.Message); }
                }
                else
                {
                    Log("release stream unavailable; backing off before reconnecting");
                }
            }
            var baseSeconds = connected ? 15 : Math.Min(300, 15 * (1 << Math.Min(consecutiveFailures - 1, 4)));
            var jitterMs = Random.Shared.Next(500, 3500);
            var waitDelay = retryAfterDelay.HasValue && retryAfterDelay.Value > TimeSpan.FromSeconds(baseSeconds)
                ? retryAfterDelay.Value
                : TimeSpan.FromSeconds(baseSeconds) + TimeSpan.FromMilliseconds(jitterMs);
            await Task.Delay(waitDelay).ConfigureAwait(false);
        }
    }

    // The relay cannot authorize installations. Accept only a single
    // ntfy message event containing a four-component stable-version hint.
    internal static bool TryGetReleaseSignalVersion(string line, out string releaseTag)
    {
        releaseTag = string.Empty;
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return false;
        try
        {
            using var notice = JsonDocument.Parse(line.Substring(5).TrimStart());
            var payload = notice.RootElement;
            if (!payload.TryGetProperty("event", out var kind) ||
                kind.GetString() != "message" ||
                !payload.TryGetProperty("message", out var message))
                return false;
            var tag = message.GetString();
            if (tag is null || !tag.StartsWith("v", StringComparison.Ordinal) ||
                ParseStableVersion(tag) is null) return false;
            releaseTag = tag;
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    internal static Version? ParseStableVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) ||
            !Regex.IsMatch(tag, @"^v?[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?$", RegexOptions.CultureInvariant))
            return null;
        return Version.TryParse(tag.TrimStart('v'), out var version) ? version : null;
    }

    internal static bool IsNewer(string? candidate, Version installed) =>
        ParseStableVersion(candidate) is { } version && version > installed;

    internal static bool IsValidSha256(string? value) =>
        value is not null && Regex.IsMatch(value, @"\A[a-fA-F0-9]{64}\z", RegexOptions.CultureInvariant);

    internal static string? ParseChecksum(string content)
    {
        // sha256sum's one-file format, or a bare digest. Never accept unrelated entries.
        var match = Regex.Match(content.Trim(),
            @"\A([a-fA-F0-9]{64})(?:[ \t]+\*?AAH_Update\.exe)?\s*\z",
            RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    internal static bool IsTrustedAssetUrl(string? value, string tag, string filename)
    {
        if (value is null || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        // Only download the exact asset for the selected release; no untrusted host/path.
        return uri.AbsolutePath.Equals(
            "/surajTech-22/AccountingAutomationHub-Windows/releases/download/" +
            Uri.EscapeDataString(tag) + "/" + filename, StringComparison.Ordinal);
    }

    internal static bool IsProtocolAccepted(string json, string tag, string sha256)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("protocol", out var p) && p.GetString() == Protocol &&
                root.TryGetProperty("release", out var r) && r.GetString() == tag &&
                root.TryGetProperty("asset", out var a) && a.GetString() == UpdateAssetName &&
                root.TryGetProperty("sha256", out var h) &&
                h.GetString()?.Equals(sha256, StringComparison.OrdinalIgnoreCase) == true &&
                root.TryGetProperty("repository", out var repo) &&
                repo.GetString() == "surajTech-22/AccountingAutomationHub-Windows" &&
                root.TryGetProperty("verification", out var verification) &&
                verification.GetString() == "github-release-sha256-v1" &&
                root.TryGetProperty("automatic_install_allowed", out var allowed) &&
                allowed.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AAH-Windows-AutoUpdate/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    internal static async Task<(bool UpdateStarted, string Message)> CheckNowManualAsync()
    {
        try
        {
            if (IsUpdateInProgress())
                return (true, "An AAH update is already downloading or installing in the background.");

            var installed = Assembly.GetEntryAssembly()?.GetName().Version;
            var installedText = installed is not null ? "v" + installed.ToString(4) : "unknown";

            lock (EtagSync) { _lastUpToDateEtag = null; _lastUpToDateTag = null; }
            using var resp = await Client.GetAsync(ReleaseApi).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return (false, $"AAH {installedText} is current (no newer release published).");
            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
                return (false, $"GitHub API rate limit (HTTP {(int)resp.StatusCode}). Please try again in a few minutes.");
            resp.EnsureSuccessStatusCode();

            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            var rel = doc.RootElement;
            var tag = rel.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(tag) || installed is null || !IsNewer(tag, installed))
                return (false, $"AAH is up to date ({installedText}).");

            _ = Task.Run(() => CheckOnceAsync(tag));
            return (true, $"Update {tag} found (installed {installedText}) — downloading & verifying SHA-256 in the background...");
        }
        catch (Exception ex)
        {
            return (false, "Could not check AAH updates: " + ex.Message);
        }
    }

    private static async Task CheckOnceAsync(string? expectedTag = null)
    {
        if (!await CheckGate.WaitAsync(0).ConfigureAwait(false)) return;
        try { await CheckOnceCoreAsync(expectedTag).ConfigureAwait(false); }
        finally { CheckGate.Release(); }
    }

    internal static string BuildTagReleaseApiUrl(string tag) =>
        "https://api.github.com/repos/surajTech-22/AccountingAutomationHub-Windows/releases/tags/" +
        Uri.EscapeDataString(tag);

    private static async Task CheckOnceCoreAsync(string? expectedTag = null)
    {
        // The initial GitHub bootstrap must be installed once; existing legacy
        // installs cannot acquire this checker without replacing the old app.
        var installedExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(installedExe) || !File.Exists(installedExe)) return;
        if (HasAnotherAahInstallation())
        {
            if (Interlocked.Exchange(ref _duplicateInstallationNotified, 1) == 0)
                Log("Auto-update paused: another AAH installer identity exists. Keep both copies and data intact pending supervised migration.");
            return;
        }
        Interlocked.Exchange(ref _duplicateInstallationNotified, 0);
        var signer = await GetVerifiedPublisherAsync(installedExe).ConfigureAwait(false);
        var installedVersion = Assembly.GetEntryAssembly()?.GetName().Version;
        if (installedVersion is null) return;

        string? conditionalEtag = null;
        if (string.IsNullOrWhiteSpace(expectedTag))
        {
            lock (EtagSync)
            {
                if (!string.IsNullOrWhiteSpace(_lastUpToDateEtag) &&
                    !string.IsNullOrWhiteSpace(_lastUpToDateTag) &&
                    !IsNewer(_lastUpToDateTag, installedVersion))
                    conditionalEtag = _lastUpToDateEtag;
            }
        }

        string? raw = null;
        string? responseEtag = null;
        using (var req = new HttpRequestMessage(HttpMethod.Get, ReleaseApi))
        {
            if (!string.IsNullOrWhiteSpace(conditionalEtag))
                req.Headers.TryAddWithoutValidation("If-None-Match", conditionalEtag);
            using var response = await Client.SendAsync(req).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (string.IsNullOrWhiteSpace(expectedTag) || !IsNewer(expectedTag, installedVersion))
                    return;
            }
            else if (response.StatusCode == HttpStatusCode.NotFound)
            {
                if (string.IsNullOrWhiteSpace(expectedTag) || !IsNewer(expectedTag, installedVersion))
                    return;
            }
            else if (response.StatusCode == HttpStatusCode.Forbidden || (int)response.StatusCode == 429)
            {
                Log($"GitHub release check deferred (HTTP {(int)response.StatusCode})");
                return;
            }
            else
            {
                response.EnsureSuccessStatusCode();
                responseEtag = response.Headers.ETag?.Tag;
                raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        // If ntfy signaled a newer stable release tag than CDN-cached /releases/latest returned,
        // verify directly against pinned /releases/tags/{expectedTag} (still requiring !draft, !prerelease,
        // trusted asset URLs, protocol manifest, and SHA-256).
        if (!string.IsNullOrWhiteSpace(expectedTag) && IsNewer(expectedTag, installedVersion))
        {
            var latestTag = string.Empty;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    using var checkDoc = JsonDocument.Parse(raw);
                    latestTag = checkDoc.RootElement.TryGetProperty("tag_name", out var lt) ? (lt.GetString() ?? string.Empty) : string.Empty;
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(latestTag) || IsNewer(expectedTag, ParseStableVersion(latestTag) ?? installedVersion))
            {
                Log($"GitHub /releases/latest returned '{latestTag}' while signal announced {expectedTag}; verifying pinned tag endpoint.");
                using var tagResp = await Client.GetAsync(BuildTagReleaseApiUrl(expectedTag)).ConfigureAwait(false);
                if (tagResp.IsSuccessStatusCode)
                {
                    raw = await tagResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    responseEtag = null;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(raw)) return;
        using var doc = JsonDocument.Parse(raw);
        var release = doc.RootElement;
        if (release.GetProperty("draft").GetBoolean() ||
            release.GetProperty("prerelease").GetBoolean()) return;
        var tag = release.GetProperty("tag_name").GetString();
        if (tag is null || !IsNewer(tag, installedVersion))
        {
            if (!string.IsNullOrWhiteSpace(responseEtag) && !string.IsNullOrWhiteSpace(tag))
            {
                lock (EtagSync)
                {
                    _lastUpToDateEtag = responseEtag;
                    _lastUpToDateTag = tag;
                }
            }
            return;
        }
        lock (EtagSync) { _lastUpToDateEtag = null; _lastUpToDateTag = null; }
        if (IsUpdateInProgress()) { Log("Another verified updater is already active; suppressing repeat launch."); return; }

        var assets = release.GetProperty("assets");
        if (assets.ValueKind != JsonValueKind.Array) return;
        string? FindAsset(string name)
        {
            foreach (var asset in assets.EnumerateArray())
                if (asset.GetProperty("name").GetString() == name)
                    return asset.GetProperty("browser_download_url").GetString();
            return null;
        }
        var updateUrl = FindAsset(UpdateAssetName);
        var checksumUrl = FindAsset(ChecksumAssetName);
        var protocolUrl = FindAsset(ProtocolAssetName);
        if (!IsTrustedAssetUrl(updateUrl, tag, UpdateAssetName) ||
            !IsTrustedAssetUrl(checksumUrl, tag, ChecksumAssetName) ||
            !IsTrustedAssetUrl(protocolUrl, tag, ProtocolAssetName))
        {
            Log("release " + tag + " lacks approved automatic-update protocol assets");
            return;
        }

        Log("release " + tag + " downloading checksum and manifest for preflight");
        var checksum = ParseChecksum(await Client.GetStringAsync(checksumUrl!).ConfigureAwait(false));
        if (!IsValidSha256(checksum)) { Log("invalid SHA256 checksum asset"); return; }
        var protocolJson = await Client.GetStringAsync(protocolUrl!).ConfigureAwait(false);
        if (!IsProtocolAccepted(protocolJson, tag, checksum!))
        {
            Log("release protocol validation failed: " + tag);
            return;
        }
        Log("release " + tag + " manifest and checksum verified");
        if (Interlocked.CompareExchange(ref _updateLaunched, 1, 0) != 0)
        {
            Log("release " + tag +
                " already being staged by this AAH instance; no duplicate download or launcher.");
            return;
        }
        var cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccountingAutomationHub", "GitHubAutoUpdate");
        // Every attempt gets an immutable path. A prior update host can still be
        // running from the same release, so never overwrite or re-open its EXE.
        // The cross-process staging lock is released by the OS on abnormal exit.
        var root = GetUpdaterAttemptDirectory(cacheRoot, tag);
        var incoming = Path.Combine(root, UpdateAssetName + ".pending.exe");
        try
        {
            // CL019 21:27: v591's MANIFEST was verified but the desktop
            // launcher never reached the very next download-start log.
            // This gap also contains synchronous filesystem operations on
            // the updater cache (antivirus/filter driver sensitive). Give
            // them observable stage checkpoints and bounded waits.
            Log("release " + tag + " acquiring bounded cross-process staging lock.");
            using var stagingLock = await AcquireStagingLockBoundedAsync(cacheRoot)
                .ConfigureAwait(false);
            if (stagingLock is null)
            {
                Log("Another AAH process is staging an updater; skipping duplicate attempt.");
                Interlocked.Exchange(ref _updateLaunched, 0);
                return;
            }
            Log("release " + tag + " staging lock acquired; preparing immutable attempt directory.");
            await Task.Run(() => Directory.CreateDirectory(root))
                .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Log("release " + tag + " attempt directory ready; starting official updater transfer.");
            var path = Path.Combine(root, UpdateAssetName);
            // ResponseHeadersRead does not guarantee a response-body timeout.
            // Bound an inactive connection and the total transfer so a partial
            // updater never holds our staging lock indefinitely after DNS loss.
            // Keep the verified previous EXE intact until the new SHA256 passes.
            using (var downloadDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(12)))
            using (var downloadIdle = CancellationTokenSource.CreateLinkedTokenSource(downloadDeadline.Token))
            {
                long total = 0;
                try
                {
                    Log("release " + tag + " starting bounded updater download (12-minute absolute, 90-second idle)");
                    using var download = await Client.GetAsync(updateUrl!,
                        HttpCompletionOption.ResponseHeadersRead, downloadDeadline.Token).ConfigureAwait(false);
                    download.EnsureSuccessStatusCode();
                    var expectedLength = download.Content.Headers.ContentLength;
                    if (expectedLength is > 400_000_000)
                        throw new InvalidDataException("Updater exceeds the 400MB maximum.");
                    await using var source = await download.Content.ReadAsStreamAsync(downloadDeadline.Token).ConfigureAwait(false);
                    await using var destination = new FileStream(incoming, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buffer = new byte[128 * 1024];
                    long lastLogged = 0;
                    while (true)
                    {
                        downloadIdle.CancelAfter(TimeSpan.FromSeconds(90));
                        var read = await source.ReadAsync(buffer.AsMemory(), downloadIdle.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        total += read;
                        if (total > 400_000_000) throw new InvalidDataException("Updater exceeds the 400MB maximum.");
                        await destination.WriteAsync(buffer.AsMemory(0, read), downloadDeadline.Token).ConfigureAwait(false);
                        if (total - lastLogged >= 8L * 1024 * 1024)
                        {
                            Log("release " + tag + " updater download progress " + total + "/" +
                                (expectedLength?.ToString(CultureInfo.InvariantCulture) ?? "?") + " bytes");
                            lastLogged = total;
                        }
                    }
                    if (expectedLength is long exact && total != exact)
                        throw new InvalidDataException("Incomplete updater download: " + total + " of " + exact);
                }
                catch (OperationCanceledException ex) when (downloadDeadline.IsCancellationRequested)
                {
                    throw new TimeoutException("Updater host download exceeded 12 minutes at " + total +
                        " bytes; existing application and updater left unchanged.", ex);
                }
                catch (OperationCanceledException ex)
                {
                    throw new TimeoutException("Updater host download stalled for 90 seconds at " + total +
                        " bytes; existing application and updater left unchanged.", ex);
                }
            }
            // v590/v591 incident: the old launcher could hang here with its
            // local _updateLaunched latch held even after the UpdateHost was
            // safely stopped. Do not reuse the host's preflight deadline here;
            // this is a DIFFERENT PowerShell/Hash path in installed desktop.
            Log("release " + tag + " updater download finished; starting bounded SHA256 verification.");
            await VerifyUpdaterAssetSha256Async(incoming, checksum!);
            Log("PASS: release " + tag + " SHA256 verified; checking publisher with a bounded child.");
            var updateSigner = await GetVerifiedPublisherAsync(incoming).ConfigureAwait(false);
            if (!PublisherIdentityCompatible(signer, updateSigner))
                throw new InvalidDataException("Updater has an unexpected Authenticode signing identity.");
            // As in manual update mode, replace the OLD updater bytes only after
            // verifying the complete incoming file. A running previous updater is
            // left untouched; Windows will refuse overwriting its executable.
            File.Move(incoming, path);
            // Never let unrelated locked cache folders delay the first
            // verified updater launch. Clean these best-effort only AFTER
            // an updater has been launched and without holding staging lock.
            if (IsUpdateInProgress())
            {
                Log("Existing verified updater became active during staging; no competing updater launched.");
                Interlocked.Exchange(ref _updateLaunched, 0);
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return;
            }
            var psi = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                WorkingDirectory = root
            };
            psi.ArgumentList.Add("--aah-auto-update-v1");
            psi.ArgumentList.Add("--target-exe=" + installedExe);
            psi.ArgumentList.Add("--parent-pid=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--release=" + tag);
            var updater = Process.Start(psi)
                ?? throw new InvalidOperationException("Could not launch the verified updater.");
            Log("launched GitHub SHA256-verified AAH updater for " + tag +
                " (PID " + updater.Id + ")");
            // A failed updater must not permanently latch this app into an
            // un-updatable state. There is no timed retry: the next genuine
            // release signal or reconnection can attempt a verified update.
            _ = Task.Run(async () =>
            {
                var shouldRetry = false;
                // Cleanup is NOT part of the verified launch gate.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Run(() => CleanupStaleUpdaterFolders(cacheRoot, tag))
                            .WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        Log("Updater cache cleanup deferred after 20 seconds; verified launch continues.");
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                });
                using (updater)
                {
                    try
                    {
                        await updater.WaitForExitAsync().ConfigureAwait(false);
                        if (updater.ExitCode != 0)
                        {
                            Log("updater exited unsuccessfully (code " + updater.ExitCode +
                                "); no installation success claimed.");
                            // Exit 1 is a preflight, transport or verified host
                            // error. One retry may recover transient DNS or a
                            // stalled download; exit 2 means Tally/AAH remains
                            // busy and must never be turned into a blind retry.
                            shouldRetry = updater.ExitCode == 1 &&
                                Interlocked.CompareExchange(ref _oneShotFailedHostRetryUsed, 1, 0) == 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("updater exit monitoring failed: " + ex.GetType().Name);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _updateLaunched, 0);
                        try { Directory.Delete(root, recursive: true); }
                        catch (IOException) { /* A transient OS lock can defer cache cleanup. */ }
                        catch (UnauthorizedAccessException) { /* Never force-delete in-use files. */ }
                    }
                }
                if (shouldRetry)
                {
                    Log("one bounded verified retry scheduled after updater exit 1; no force-close or repeated polling.");
                    await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    try { await CheckOnceAsync().ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        Log("one-shot retry failed: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            });
        }
        catch
        {
            // Never let antivirus-blocked temp cleanup hold the in-memory
            // staging latch forever. Do not delete installed AAH/Tally files.
            Interlocked.Exchange(ref _updateLaunched, 0);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Run(() =>
                    {
                        if (File.Exists(incoming)) File.Delete(incoming);
                    }).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                }
                catch (Exception) { /* only disposable staging file */ }
            });
            throw;
        }
    }

    internal static string GetUpdaterAttemptDirectory(string cacheRoot, string releaseTag) =>
        Path.Combine(GetReleaseCacheDirectory(cacheRoot, releaseTag),
            "attempt-" + Guid.NewGuid().ToString("N"));

    // Prevent simultaneous SSE/replay stages across multiple old and new AAH
    // instances, without relying on an abandoned named semaphore or mutex
    // ownership surviving an async continuation.
    internal static FileStream? TryAcquireStagingLock(string cacheRoot)
    {
        Directory.CreateDirectory(cacheRoot);
        try
        {
            return new FileStream(Path.Combine(cacheRoot, ".aah-update-staging.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static async Task<FileStream?> AcquireStagingLockBoundedAsync(
        string cacheRoot, TimeSpan? timeout = null)
    {
        // FileStream's synchronous open can be delayed by an antivirus file
        // filter. If the caller gives up, ALWAYS dispose an eventual late
        // acquisition rather than leaving the cross-process lock orphaned.
        var task = Task.Run(() => TryAcquireStagingLock(cacheRoot));
        try { return await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(30))
            .ConfigureAwait(false); }
        catch (TimeoutException)
        {
            _ = task.ContinueWith(completed =>
            {
                if (completed.Status == TaskStatus.RanToCompletion)
                    completed.Result?.Dispose();
            }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new TimeoutException(
                "AAH launcher could not acquire staging file lock within 30 seconds; " +
                "updater launch canceled without touching installed AAH.");
        }
    }

    // The same identity guard exists in AAH_GitHubSetup.iss. Two separately
    // registered installations mean no in-place update is safe until their
    // registry AppIds and actual executable/data paths are reconciled.
    internal static bool IsForeignAahRegistration(string? displayName, string? registryId) =>
        !string.IsNullOrWhiteSpace(displayName) &&
        (displayName.StartsWith("Accounting Automation H", StringComparison.OrdinalIgnoreCase) ||
         displayName.Equals("AAH", StringComparison.OrdinalIgnoreCase) ||
         displayName.StartsWith("AAH ", StringComparison.OrdinalIgnoreCase)) &&
        (registryId?.Contains("D8E4758C-09F1-45BF-831A-59C22B79DC04",
            StringComparison.OrdinalIgnoreCase) != true);

    private static bool HasAnotherAahInstallation()
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var id in uninstall.GetSubKeyNames())
                {
                    using var entry = uninstall.OpenSubKey(id);
                    var display = entry?.GetValue("DisplayName") as string;
                    // Existing AAH v4.0.0.502 was registered under the original
                    // AccountingAutomationHub ID, not the later Inno AppId.
                    // After a verified IN-PLACE upgrade, the original registry
                    // ID is still correct. Compare EXE paths, never AppId alone.
                    var isOriginalId = id.Equals("AccountingAutomationHub", StringComparison.OrdinalIgnoreCase);
                    var isGitHubId = id.Contains("D8E4758C-09F1-45BF-831A-59C22B79DC04", StringComparison.OrdinalIgnoreCase);
                    if (isOriginalId || isGitHubId)
                    {
                        var folder = entry?.GetValue("InstallLocation") as string;
                        var currentExe = Environment.ProcessPath;
                        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(currentExe) ||
                            !Path.GetFullPath(Path.Combine(folder, "AccountingAutomationHub.exe"))
                                .Equals(Path.GetFullPath(currentExe), StringComparison.OrdinalIgnoreCase))
                            return true; // another directory: actual duplicate
                        continue; // same original install, no second application
                    }
                    if (IsForeignAahRegistration(display, id))
                        return true;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                Log("Cannot verify AAH installation uniqueness: " + ex.GetType().Name);
                return true; // Fail closed; do not change accounting application files.
            }
        }
        return false;
    }

    internal static string GetReleaseCacheDirectory(string cacheRoot, string releaseTag)
    {
        if (ParseStableVersion(releaseTag) is null || !releaseTag.StartsWith("v", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid GitHub update-cache version.");
        return Path.Combine(cacheRoot, releaseTag);
    }

    internal static int CleanupStaleUpdaterFolders(string cacheRoot, string keepTag)
    {
        if (ParseStableVersion(keepTag) is null || !Directory.Exists(cacheRoot)) return 0;
        int removed = 0;
        foreach (var directory in Directory.EnumerateDirectories(cacheRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (name.Equals(keepTag, StringComparison.OrdinalIgnoreCase))
                continue;
            // Older revisions used GUID names; current revisions use release tags.
            // Ignore unrelated directories (which may contain private workspace data).
            if (ParseStableVersion(name) is null &&
                !Regex.IsMatch(name, @"\A[a-fA-F0-9]{32}\z", RegexOptions.CultureInvariant))
                continue;
            try
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                Directory.Delete(directory, recursive: true);
                removed++;
            }
            catch (IOException) { /* Previous updater still running or files in use. */ }
            catch (UnauthorizedAccessException) { /* Never force-delete a locked updater. */ }
        }
        return removed;
    }

    internal static bool PublisherIdentityCompatible(string? installed, string? updater) =>
        (installed is null && updater is null) ||
        (installed is not null && updater is not null &&
         installed.Equals(updater, StringComparison.OrdinalIgnoreCase));

    internal static readonly TimeSpan UpdaterSha256Deadline = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan UpdaterPublisherDeadline = TimeSpan.FromSeconds(90);

    internal static async Task VerifyUpdaterAssetSha256Async(
        string path, string expectedHash, TimeSpan? maximumDuration = null)
    {
        using var deadline = new CancellationTokenSource(maximumDuration ?? UpdaterSha256Deadline);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var actual = Convert.ToHexString(
                await SHA256.HashDataAsync(stream, deadline.Token)).ToLowerInvariant();
            if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Downloaded updater SHA256 verification failed.");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException(
                "AAH launcher SHA256 verification timed out before updater launch; installed application unchanged.");
        }
    }

    internal static async Task<string?> GetVerifiedPublisherAsync(string file)
    {
        // The separate UpdateHost was bounded in v591; the DESKTOP
        // launcher still had an unbounded PowerShell read/WaitForExit,
        // silently holding _updateLaunched after SHA+manifest success.
        // Only terminate this disposable child, never AAH/UpdateHost/Tally.
        Log("AAH launcher starting bounded Authenticode verification of " +
            Path.GetFileName(file) + ".");
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(
            "$s=Get-AuthenticodeSignature -LiteralPath $env:AAH_VERIFY_EXE;" +
            "if ($s.Status -eq 'Valid' -and $null -ne $s.SignerCertificate) {" +
            "[Console]::Out.Write($s.SignerCertificate.Thumbprint);exit 0};exit 1");
        psi.Environment["AAH_VERIFY_EXE"] = file;
        var result = await RunBoundedPublisherVerifierAsync(
            psi, UpdaterPublisherDeadline).ConfigureAwait(false);
        var thumbprint = result.Output.Trim();
        Log("PASS: AAH launcher Authenticode child completed for " +
            Path.GetFileName(file) + ".");
        return result.ExitCode == 0 && Regex.IsMatch(thumbprint, @"\A[A-Fa-f0-9]{40}\z")
            ? thumbprint.ToUpperInvariant() : null;
    }

    internal static async Task<(int ExitCode, string Output)> RunBoundedPublisherVerifierAsync(
        ProcessStartInfo psi, TimeSpan timeout)
    {
        using var proc = Process.Start(psi) ??
            throw new InvalidOperationException("Could not start AAH isolated publisher verifier.");
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            var output = await proc.StandardOutput.ReadToEndAsync(deadline.Token)
                .ConfigureAwait(false);
            await proc.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return (proc.ExitCode, output);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false); }
            catch (Exception) { /* never claim signature verification success */ }
            throw new TimeoutException(
                "AAH launcher Authenticode verifier exceeded " + timeout +
                "; only the spawned verifier was stopped. AAH and Tally remain untouched.");
        }
    }

    // Log in Windows-local time with an explicit UTC offset. This preserves
    // the exact instant while matching the PC clock (IST is +05:30 on India PCs).
    // Release ordering and updater decisions do not use this display timestamp.
    internal static string FormatLocalLogTimestamp(DateTimeOffset instant) =>
        instant.ToLocalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void Log(string line)
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AccountingAutomationHub", "AutoUpdateLogs");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "github-update.log"),
                FormatLocalLogTimestamp(DateTimeOffset.UtcNow) + " " + line + Environment.NewLine,
                Encoding.UTF8);
        }
        catch { /* Update check failures never affect accounting runtime. */ }
    }
}
