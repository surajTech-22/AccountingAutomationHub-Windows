using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AccountingAutomationHub.Desktop.Services;

public sealed record BankOcrLanGpuPeer(
    string DeviceId,
    string HostName,
    string BaseUrl,
    string GpuName,
    int ParallelSlots,
    bool IsReady,
    string ApiKey,
    DateTime LastSeenUtc);

public sealed record BankOcrGpuAdvertisePayload(
    bool Enabled,
    string Url,
    string GpuName,
    int ParallelSlots,
    bool Ready,
    string ApiKey,
    string CoexistenceMode);

/// <summary>
/// Thread-safe in-memory registry of enrolled AAH LAN peers currently sharing their GPU
/// for Bank Statement OCR (populated via authenticated HTTPS LAN heartbeats).
/// </summary>
public static class BankOcrLanGpuPeerRegistry
{
    private static readonly ConcurrentDictionary<string, BankOcrLanGpuPeer> Peers =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan PeerTtl = TimeSpan.FromMinutes(15);

    public static void RegisterOrUpdate(
        string deviceId,
        string hostName,
        string rawUrl,
        string? gpuName,
        int parallelSlots,
        bool isReady,
        string? apiKey = null,
        DateTime? nowUtc = null)
    {
        var key = (deviceId ?? string.Empty).Trim();
        var baseUrl = BankImageOcrRecognitionService.NormalizeRemoteGpuBaseUrl(rawUrl);
        if (key.Length == 0 || baseUrl.Length == 0) return;

        Peers[key] = new BankOcrLanGpuPeer(
            key,
            string.IsNullOrWhiteSpace(hostName) ? key : hostName.Trim(),
            baseUrl,
            (gpuName ?? string.Empty).Trim(),
            Math.Clamp(parallelSlots <= 0 ? 1 : parallelSlots, 1, 16),
            isReady,
            (apiKey ?? string.Empty).Trim(),
            nowUtc ?? DateTime.UtcNow);
    }

    public static void Unregister(string deviceId)
    {
        var key = (deviceId ?? string.Empty).Trim();
        if (key.Length == 0) return;
        Peers.TryRemove(key, out _);
    }

    public static void Clear() => Peers.Clear();

    public static IReadOnlyList<BankOcrLanGpuPeer> GetActivePeers(DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var cutoff = now - PeerTtl;
        var active = new List<BankOcrLanGpuPeer>();
        foreach (var pair in Peers.ToArray())
        {
            if (pair.Value.LastSeenUtc < cutoff)
            {
                Peers.TryRemove(pair.Key, out _);
                continue;
            }
            active.Add(pair.Value);
        }

        return active
            .OrderByDescending(p => p.IsReady)
            .ThenByDescending(p => p.ParallelSlots)
            .ThenByDescending(p => p.LastSeenUtc)
            .ToArray();
    }
}

/// <summary>
/// Standalone AAH-owned Bank OCR GPU Share Host (default port 8082).
///
/// Works on ANY Windows PC running AAH (Main PC or LAN Client) with an NVIDIA GPU,
/// with zero InvoiceVision dependency.
///
/// Zero-collision coexistence guarantee:
/// - Before spawning its own llama-server.exe, checks whether InvoiceVision's unified
///   GPU worker is already listening on 127.0.0.1:8081.
/// - If InvoiceVision's GPU worker is running, AAH NEVER starts a second llama-server.exe
///   on the same GPU; instead it switches seamlessly to "deferred_to_invoicevision" proxy
///   mode and forwards Bank OCR traffic through 127.0.0.1:8081's VRAM scheduler.
/// - If InvoiceVision is not installed or not running, AAH runs its own lazy-loaded,
///   VRAM-sized multi-slot llama-server.exe (-np 3 -c 24576 -fa on -ctk q8_0 -ctv q8_0
///   on 6 GB GPUs, with automatic -np 1 OOM fallback) and auto-unloads after idle timeout.
/// </summary>
internal sealed class BankOcrGpuShareHostService : IDisposable
{
    public const int DefaultPort = 8082;
    public const string DefaultInvoiceVisionLocalWorkerUrl = "http://127.0.0.1:8081";
    public const string PaddleBankOcrModelUrl = "https://huggingface.co/PaddlePaddle/PaddleOCR-VL-1.6-GGUF/resolve/main/PaddleOCR-VL-1.6-GGUF.gguf";
    public const string PaddleBankOcrMmprojUrl = "https://huggingface.co/PaddlePaddle/PaddleOCR-VL-1.6-GGUF/resolve/main/PaddleOCR-VL-1.6-GGUF-mmproj.gguf";

    private static readonly TimeSpan IdleUnloadTimeout = TimeSpan.FromMinutes(10);
    private static readonly object SingletonSync = new();
    private static BankOcrGpuShareHostService? _instance;

    public static BankOcrGpuShareHostService Instance
    {
        get
        {
            lock (SingletonSync)
            {
                return _instance ??= new BankOcrGpuShareHostService(
                    IPAddress.Any,
                    DefaultInvoiceVisionLocalWorkerUrl,
                    idleCheckInterval: TimeSpan.FromSeconds(30),
                    coexistenceCacheTtl: TimeSpan.FromSeconds(3));
            }
        }
    }

    private readonly IPAddress _bindAddress;
    private readonly string _invoiceVisionLocalUrl;
    private readonly TimeSpan _coexistenceCacheTtl;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _llamaGate = new(1, 1);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly HttpClient _proxyHttp;
    private readonly HttpClient _probeHttp;
    private readonly Timer _idleTimer;

    private WebApplication? _webApp;
    private Process? _llamaProcess;
    private BankOcrJobObject? _llamaJob;
    private int _llamaPort;
    private int _activeLlamaSlots;
    private int _listenPort;
    private string _apiKey = string.Empty;
    private string _configuredExternalRoot = string.Empty;
    private string? _overrideHostDataDir;
    private int _busyRequests;
    private long _lastUsedUtcTicks = DateTime.UtcNow.Ticks;
    private volatile bool _isDownloading;
    private volatile string _downloadError = string.Empty;
    private volatile string _downloadStatus = string.Empty;
    private volatile string _lastStartError = string.Empty;
    private volatile bool _disposed;

    private readonly object _specsSync = new();
    private GpuSpecs? _cachedGpuSpecs;

    private readonly object _coexistSync = new();
    private DateTime _coexistCheckedUtc = DateTime.MinValue;
    private InvoiceVisionCoexistState _coexistState = InvoiceVisionCoexistState.None;

    private BankOcrGpuShareHostService(
        IPAddress bindAddress,
        string invoiceVisionLocalUrl,
        TimeSpan idleCheckInterval,
        TimeSpan coexistenceCacheTtl,
        string? overrideHostDataDir = null)
    {
        _bindAddress = bindAddress;
        _invoiceVisionLocalUrl = BankImageOcrRecognitionService.NormalizeRemoteGpuBaseUrl(invoiceVisionLocalUrl);
        _coexistenceCacheTtl = coexistenceCacheTtl;
        _overrideHostDataDir = overrideHostDataDir;

        _proxyHttp = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 32
        })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        _probeHttp = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        {
            Timeout = TimeSpan.FromMilliseconds(900)
        };

        _idleTimer = new Timer(_ => _ = CheckIdleAndCoexistenceAsync(), null, idleCheckInterval, idleCheckInterval);
    }

    internal static BankOcrGpuShareHostService CreateForTest(
        string invoiceVisionLocalUrl,
        string? overrideHostDataDir = null) =>
        new(
            IPAddress.Loopback,
            invoiceVisionLocalUrl,
            idleCheckInterval: Timeout.InfiniteTimeSpan,
            coexistenceCacheTtl: TimeSpan.Zero,
            overrideHostDataDir: overrideHostDataDir);

    public bool IsRunning => _webApp is not null && _listenPort > 0 && !_disposed;
    public int ListenPort => _listenPort;
    public bool IsDownloading => _isDownloading;
    public string DownloadStatus => _downloadStatus;
    public string LastError => _lastStartError;

    public static int ResolveParallelSlots(double vramGb, int requested = 0)
    {
        if (requested > 0) return Math.Clamp(requested, 1, 16);
        if (vramGb >= 15.0) return 8;
        if (vramGb >= 11.0) return 6;
        if (vramGb >= 7.5) return 4;
        if (vramGb >= 5.5) return 3;
        if (vramGb >= 3.5) return 2;
        return 1;
    }

    public static int ResolveContextTokens(int slots)
    {
        var eff = Math.Clamp(slots <= 0 ? 1 : slots, 1, 16);
        return Math.Max(16384, eff * 8192);
    }

    public string HostDataDirectory =>
        !string.IsNullOrWhiteSpace(_overrideHostDataDir)
            ? _overrideHostDataDir!
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Accounting Automation Hub",
                "BankOcrGpuHost");

    public static async Task ApplyFromPreferencesAsync(ApplicationPreferenceService? preferences)
    {
        if (preferences is null) return;
        bool enabled;
        int port;
        string apiKey;
        string externalRoot;
        if (NetworkClientRuntime.IsNetworkClient)
        {
            var local = NetworkLocalPreferenceService.Load();
            enabled = local.BankOcrGpuHostEnabled;
            port = local.BankOcrGpuHostPort;
            apiKey = local.BankOcrGpuHostApiKey;
            externalRoot = preferences.Get(ApplicationSettingKeys.BankOcrExternalRoot);
        }
        else
        {
            enabled = preferences.GetBool(ApplicationSettingKeys.BankOcrGpuHostEnabled);
            port = preferences.GetInt(ApplicationSettingKeys.BankOcrGpuHostPort, DefaultPort);
            apiKey = preferences.Get(ApplicationSettingKeys.BankOcrGpuHostApiKey);
            externalRoot = preferences.Get(ApplicationSettingKeys.BankOcrExternalRoot);
        }

        if (enabled)
        {
            // v4.0.0.763: Bring up the unified InvoiceVision GPU worker (:8081) first if installed on this GPU host
            // so Bank OCR coexists via deferred_to_invoicevision and InvoiceVision LAN clients stay connected.
            await InvoiceVisionAutoUpdateService.EnsureLocalGpuWorkerRunningIfConfiguredAsync(
                gpuHostPreferenceEnabled: true).ConfigureAwait(false);
            await Instance.StartOrReconfigureAsync(port, apiKey, externalRoot, CancellationToken.None).ConfigureAwait(false);
        }
        else
            await Instance.StopAsync().ConfigureAwait(false);
    }

    public static void ShutdownAll()
    {
        BankOcrGpuShareHostService? current;
        lock (SingletonSync)
        {
            current = _instance;
            _instance = null;
        }
        if (current is not null)
        {
            try { current.Dispose(); } catch { }
        }
    }

    public async Task<(bool Success, string Message)> StartOrReconfigureAsync(
        int port,
        string? apiKey,
        string? configuredExternalRoot,
        CancellationToken cancellationToken)
    {
        if (_disposed) return (false, "AAH GPU Share Host is shutting down.");
        var resolvedPort = Math.Clamp(port <= 0 ? DefaultPort : port, 1024, 65535);
        var cleanKey = (apiKey ?? string.Empty).Trim();
        var cleanRoot = (configuredExternalRoot ?? string.Empty).Trim();

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_webApp is not null &&
                _listenPort == resolvedPort &&
                string.Equals(_apiKey, cleanKey, StringComparison.Ordinal) &&
                string.Equals(_configuredExternalRoot, cleanRoot, StringComparison.OrdinalIgnoreCase))
            {
                return (true, await BuildHumanStatusSummaryAsync(cancellationToken).ConfigureAwait(false));
            }

            await StopCoreAsync().ConfigureAwait(false);

            _apiKey = cleanKey;
            _configuredExternalRoot = cleanRoot;
            _lastStartError = string.Empty;

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = 64 * 1024 * 1024;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(20);
                if (Equals(_bindAddress, IPAddress.Any))
                {
                    // Never expose Bank OCR GPU Share on public/wildcard interfaces:
                    // bind explicitly to loopback + private RFC1918 LAN IPv4 addresses only.
                    options.Listen(IPAddress.Loopback, resolvedPort);
                    var privateIps = ResolvePrivateLanIpv4Addresses();
                    foreach (var lanIp in privateIps)
                        options.Listen(lanIp, resolvedPort);
                }
                else
                {
                    options.Listen(_bindAddress, resolvedPort);
                }
            });

            var app = builder.Build();
            MapEndpoints(app);
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            _webApp = app;
            _listenPort = resolvedPort;
            var summary = await BuildHumanStatusSummaryAsync(cancellationToken).ConfigureAwait(false);
            return (true, summary);
        }
        catch (Exception ex)
        {
            _lastStartError = ex.Message;
            await StopCoreAsync().ConfigureAwait(false);
            return (false, $"Could not start AAH GPU Share Host on port {resolvedPort}: {ex.Message}");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        var app = _webApp;
        _webApp = null;
        _listenPort = 0;

        if (app is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await app.StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
            try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        await StopStandaloneLlamaAsync().ConfigureAwait(false);
    }

    private void MapEndpoints(WebApplication app)
    {
        app.MapGet("/health", (Func<HttpContext, Task<IResult>>)HandleHealthAsync);
        app.MapPost("/warmup", (Func<HttpContext, Task<IResult>>)HandleWarmupAsync);
        app.MapMethods("/bank-ocr/v1/{**rest}", ["GET", "POST"], (HttpContext ctx, string rest) => HandleOpenAiProxyAsync(ctx, rest));
        app.MapMethods("/v1/{**rest}", ["GET", "POST"], (HttpContext ctx, string rest) => HandleOpenAiProxyAsync(ctx, rest));
    }

    private bool IsAuthorized(HttpContext ctx)
    {
        if (string.IsNullOrEmpty(_apiKey)) return true;
        var provided = string.Empty;
        var auth = ctx.Request.Headers.Authorization.ToString().Trim();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            provided = auth["Bearer ".Length..].Trim();
        if (provided.Length == 0)
            provided = ctx.Request.Headers["X-API-Key"].ToString().Trim();
        if (provided.Length == 0) return false;

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(_apiKey));
        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
    }

    private static IPAddress[] ResolvePrivateLanIpv4Addresses()
    {
        var results = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    var isPrivate = b[0] == 10 ||
                                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                                    (b[0] == 192 && b[1] == 168);
                    if (isPrivate && !results.Contains(ua.Address))
                        results.Add(ua.Address);
                }
            }
        }
        catch { }
        return results.ToArray();
    }

    private async Task<IResult> HandleHealthAsync(HttpContext ctx)
    {
        var coexist = await ProbeLocalInvoiceVisionAsync(forceRefresh: true, ctx.RequestAborted).ConfigureAwait(false);
        var specs = GetLocalGpuSpecs();
        var assets = ResolveLocalAssets(_configuredExternalRoot);
        var slots = coexist.IsRunning && coexist.ParallelSlots > 0
            ? coexist.ParallelSlots
            : ResolveParallelSlots(specs.VramGb);
        var ctxTokens = ResolveContextTokens(slots);
        var modelReady = coexist.IsRunning ? coexist.BankOcrModelReady : assets.IsReady;
        var downloading = coexist.IsRunning ? coexist.BankOcrDownloading : _isDownloading;
        var downloadErr = coexist.IsRunning ? coexist.BankOcrDownloadError : _downloadError;
        var gpuName = !string.IsNullOrWhiteSpace(coexist.GpuName) ? coexist.GpuName : specs.GpuName;
        var mode = coexist.IsRunning ? "deferred_to_invoicevision" : "standalone";
        var appVer = typeof(BankOcrGpuShareHostService).Assembly.GetName().Version?.ToString(4) ?? "4.0.0.729";

        return Results.Json(new
        {
            ok = true,
            aahGpuHost = true,
            workerVersion = "aah-" + appVer,
            coexistenceMode = mode,
            hostName = Environment.MachineName,
            gpuName,
            vramGb = specs.VramGb,
            bankOcrModelReady = modelReady,
            bankOcrDownloading = downloading,
            bankOcrDownloadError = downloadErr,
            bankOcrModel = Path.GetFileName(assets.MainModel),
            bankOcrParallelSlots = slots,
            bankOcrContextTokens = ctxTokens,
            llamaServerFound = coexist.IsRunning || assets.HasLlamaServer,
            cudaDllFound = coexist.IsRunning || assets.HasCudaRuntime,
            activeRole = coexist.IsRunning
                ? coexist.ActiveRole
                : (_llamaProcess is { HasExited: false } ? "bank_ocr" : string.Empty),
            busyRequests = Volatile.Read(ref _busyRequests)
        });
    }

    private async Task<IResult> HandleWarmupAsync(HttpContext ctx)
    {
        if (!IsAuthorized(ctx))
            return Results.Json(new { error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

        var coexist = await ProbeLocalInvoiceVisionAsync(forceRefresh: true, ctx.RequestAborted).ConfigureAwait(false);
        if (coexist.IsRunning)
        {
            await StopStandaloneLlamaIfIdleAsync().ConfigureAwait(false);
            _ = Task.Run(async () =>
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, _invoiceVisionLocalUrl + "/warmup")
                    {
                        Content = new StringContent("""{"role":"bank_ocr"}""", Encoding.UTF8, "application/json")
                    };
                    AttachLocalInvoiceVisionKey(req);
                    using var resp = await _probeHttp.SendAsync(req).ConfigureAwait(false);
                }
                catch { }
            });
            return Results.Json(new { ok = true, accepted = true, mode = "deferred_to_invoicevision" }, statusCode: StatusCodes.Status202Accepted);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await EnsureStandaloneLlamaRunningAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
        });
        return Results.Json(new { ok = true, accepted = true, mode = "standalone" }, statusCode: StatusCodes.Status202Accepted);
    }

    private async Task HandleOpenAiProxyAsync(HttpContext ctx, string rest)
    {
        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = "Unauthorized" }, ctx.RequestAborted).ConfigureAwait(false);
            return;
        }

        var cleanRest = (rest ?? string.Empty).TrimStart('/');
        var query = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value : string.Empty;

        Interlocked.Increment(ref _busyRequests);
        Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);
        try
        {
            var coexist = await ProbeLocalInvoiceVisionAsync(forceRefresh: false, ctx.RequestAborted).ConfigureAwait(false);
            string upstreamUrl;
            var attachIvKey = false;
            if (coexist.IsRunning)
            {
                upstreamUrl = $"{_invoiceVisionLocalUrl}/bank-ocr/v1/{cleanRest}{query}";
                attachIvKey = true;
            }
            else
            {
                var llamaPort = await EnsureStandaloneLlamaRunningAsync(ctx.RequestAborted).ConfigureAwait(false);
                upstreamUrl = $"http://127.0.0.1:{llamaPort}/v1/{cleanRest}{query}";
            }

            await ProxyRequestAsync(ctx, upstreamUrl, attachIvKey).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // Client closed connection.
        }
        catch (Exception ex)
        {
            if (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);
            Interlocked.Decrement(ref _busyRequests);
        }
    }

    private async Task ProxyRequestAsync(HttpContext ctx, string upstreamUrl, bool attachInvoiceVisionKey)
    {
        using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), upstreamUrl);
        if (attachInvoiceVisionKey)
            AttachLocalInvoiceVisionKey(req);

        if (HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsPut(ctx.Request.Method))
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted).ConfigureAwait(false);
            var bytes = ms.ToArray();
            var content = new ByteArrayContent(bytes);
            if (!string.IsNullOrWhiteSpace(ctx.Request.ContentType) &&
                MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var parsedMedia))
            {
                content.Headers.ContentType = parsedMedia;
            }
            else
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            req.Content = content;
        }

        using var upstreamResp = await _proxyHttp.SendAsync(
            req,
            HttpCompletionOption.ResponseHeadersRead,
            ctx.RequestAborted).ConfigureAwait(false);

        ctx.Response.StatusCode = (int)upstreamResp.StatusCode;
        if (upstreamResp.Content.Headers.ContentType is { } ct)
            ctx.Response.ContentType = ct.ToString();

        await using var stream = await upstreamResp.Content.ReadAsStreamAsync(ctx.RequestAborted).ConfigureAwait(false);
        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted).ConfigureAwait(false);
    }

    private async Task<int> EnsureStandaloneLlamaRunningAsync(CancellationToken cancellationToken)
    {
        await _llamaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_llamaProcess is { HasExited: false } && _llamaPort > 0)
            {
                Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);
                return _llamaPort;
            }

            await StopStandaloneLlamaCoreAsync().ConfigureAwait(false);

            // Final coexistence check right before grabbing GPU VRAM.
            var coexist = await ProbeLocalInvoiceVisionAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
            if (coexist.IsRunning)
                throw new InvalidOperationException("InvoiceVision GPU worker is active on 127.0.0.1:8081; deferring to unified worker.");

            var assets = ResolveLocalAssets(_configuredExternalRoot);
            if (!assets.IsReady)
                throw new InvalidOperationException(
                    "AAH GPU Share Host runtime or PaddleOCR-VL-1.6 GGUF models are missing. Click 'Download GPU Models' in AAH Settings.");

            var specs = GetLocalGpuSpecs();
            var desiredSlots = ResolveParallelSlots(specs.VramGb);
            var ngl = specs.VramGb > 0.5 || assets.HasCudaRuntime ? 99 : 0;

            var attemptSlots = desiredSlots > 1 ? new[] { desiredSlots, 1 } : new[] { 1 };
            Exception? lastError = null;
            foreach (var slots in attemptSlots)
            {
                try
                {
                    var port = GetFreeLoopbackPort();
                    var ctxTokens = ResolveContextTokens(slots);
                    var proc = StartLlamaProcess(assets, port, ngl, slots, ctxTokens, out var job);
                    try
                    {
                        await WaitForLlamaReadyAsync(port, proc, cancellationToken).ConfigureAwait(false);
                        _llamaProcess = proc;
                        _llamaJob = job;
                        _llamaPort = port;
                        _activeLlamaSlots = slots;
                        Interlocked.Exchange(ref _lastUsedUtcTicks, DateTime.UtcNow.Ticks);
                        return port;
                    }
                    catch
                    {
                        TryKill(proc);
                        proc.Dispose();
                        job?.Dispose();
                        throw;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }

            throw new InvalidOperationException(
                $"Standalone AAH GPU llama-server failed to start: {lastError?.Message ?? "unknown error"}",
                lastError);
        }
        finally
        {
            _llamaGate.Release();
        }
    }

    private static Process StartLlamaProcess(
        LocalGpuHostAssets assets,
        int port,
        int ngl,
        int parallelSlots,
        int contextTokens,
        out BankOcrJobObject? jobObject)
    {
        var psi = new ProcessStartInfo
        {
            FileName = assets.LlamaServer,
            WorkingDirectory = Path.GetDirectoryName(assets.LlamaServer) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add(assets.MainModel);
        psi.ArgumentList.Add("--mmproj");
        psi.ArgumentList.Add(assets.VisionProjector);
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add("127.0.0.1");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-ngl");
        psi.ArgumentList.Add(ngl.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(contextTokens.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-np");
        psi.ArgumentList.Add(parallelSlots.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-fa");
        psi.ArgumentList.Add("on");
        psi.ArgumentList.Add("-ctk");
        psi.ArgumentList.Add("q8_0");
        psi.ArgumentList.Add("-ctv");
        psi.ArgumentList.Add("q8_0");
        psi.ArgumentList.Add("--temp");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("--no-webui");

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start llama-server.exe.");
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        jobObject = BankOcrJobObject.TryCreateKillOnClose();
        jobObject?.TryAssign(proc);
        return proc;
    }

    private async Task WaitForLlamaReadyAsync(int port, Process proc, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromMinutes(2))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (proc.HasExited)
                throw new InvalidOperationException($"llama-server exited early with code {proc.ExitCode}.");
            try
            {
                using var resp = await _probeHttp.GetAsync($"http://127.0.0.1:{port}/health", cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return;
            }
            catch { }
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("Timed out waiting for standalone AAH GPU llama-server /health.");
    }

    private async Task StopStandaloneLlamaAsync()
    {
        await _llamaGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopStandaloneLlamaCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _llamaGate.Release();
        }
    }

    private async Task StopStandaloneLlamaIfIdleAsync()
    {
        if (Volatile.Read(ref _busyRequests) > 0) return;
        if (_llamaProcess is null) return;
        await _llamaGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _busyRequests) == 0)
                await StopStandaloneLlamaCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _llamaGate.Release();
        }
    }

    private Task StopStandaloneLlamaCoreAsync()
    {
        var proc = _llamaProcess;
        var job = _llamaJob;
        _llamaProcess = null;
        _llamaJob = null;
        _llamaPort = 0;
        _activeLlamaSlots = 0;

        TryKill(proc);
        try { proc?.Dispose(); } catch { }
        try { job?.Dispose(); } catch { }
        return Task.CompletedTask;
    }

    private async Task CheckIdleAndCoexistenceAsync()
    {
        if (_disposed || !IsRunning) return;

        try
        {
            // Keep coexistence state fresh even while idle so LAN heartbeats always advertise
            // accurate ready/slot status when InvoiceVision starts or stops on this PC.
            var coexist = await ProbeLocalInvoiceVisionAsync(forceRefresh: true, CancellationToken.None).ConfigureAwait(false);

            if (_llamaProcess is null) return;
            if (Volatile.Read(ref _busyRequests) > 0) return;

            var lastUsed = new DateTime(Interlocked.Read(ref _lastUsedUtcTicks), DateTimeKind.Utc);
            if (DateTime.UtcNow - lastUsed >= IdleUnloadTimeout)
            {
                await StopStandaloneLlamaIfIdleAsync().ConfigureAwait(false);
                return;
            }

            // If InvoiceVision GPU worker started while our standalone llama-server is idle,
            // yield VRAM immediately so both apps never collide on the same GPU.
            if (coexist.IsRunning)
                await StopStandaloneLlamaIfIdleAsync().ConfigureAwait(false);
        }
        catch { }
    }

    internal async Task<InvoiceVisionCoexistState> ProbeLocalInvoiceVisionAsync(
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_invoiceVisionLocalUrl))
            return InvoiceVisionCoexistState.None;

        if (!forceRefresh && _coexistenceCacheTtl > TimeSpan.Zero)
        {
            lock (_coexistSync)
            {
                if (DateTime.UtcNow - _coexistCheckedUtc <= _coexistenceCacheTtl)
                    return _coexistState;
            }
        }

        var next = InvoiceVisionCoexistState.None;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _invoiceVisionLocalUrl + "/health");
            AttachLocalInvoiceVisionKey(req);
            using var resp = await _probeHttp.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var isAahSelf = root.TryGetProperty("aahGpuHost", out var selfEl) && selfEl.ValueKind == JsonValueKind.True;
                if (!isAahSelf &&
                    root.TryGetProperty("workerVersion", out var verEl) &&
                    verEl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(verEl.GetString()))
                {
                    var gpuName = root.TryGetProperty("gpuName", out var gEl) && gEl.ValueKind == JsonValueKind.String
                        ? gEl.GetString() ?? string.Empty
                        : string.Empty;
                    var ready = root.TryGetProperty("bankOcrModelReady", out var rEl) && rEl.ValueKind == JsonValueKind.True;
                    var dl = root.TryGetProperty("bankOcrDownloading", out var dEl) && dEl.ValueKind == JsonValueKind.True;
                    var dlErr = root.TryGetProperty("bankOcrDownloadError", out var deEl) && deEl.ValueKind == JsonValueKind.String
                        ? deEl.GetString() ?? string.Empty
                        : string.Empty;
                    var slots = root.TryGetProperty("bankOcrParallelSlots", out var sEl) && sEl.TryGetInt32(out var sVal)
                        ? Math.Clamp(sVal, 1, 16)
                        : 1;
                    var activeRole = root.TryGetProperty("activeRole", out var arEl) && arEl.ValueKind == JsonValueKind.String
                        ? arEl.GetString() ?? string.Empty
                        : string.Empty;
                    next = new InvoiceVisionCoexistState(true, verEl.GetString() ?? string.Empty, gpuName, ready, dl, dlErr, slots, activeRole);
                }
            }
        }
        catch
        {
            next = InvoiceVisionCoexistState.None;
        }

        lock (_coexistSync)
        {
            _coexistState = next;
            _coexistCheckedUtc = DateTime.UtcNow;
        }
        return next;
    }

    private static void AttachLocalInvoiceVisionKey(HttpRequestMessage req)
    {
        try
        {
            var iv = BankImageOcrRecognitionService.TryReadInvoiceVisionRemoteGpuConfig();
            if (!string.IsNullOrWhiteSpace(iv.ApiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", iv.ApiKey);
                req.Headers.TryAddWithoutValidation("X-API-Key", iv.ApiKey);
            }
        }
        catch { }
    }

    public BankOcrGpuAdvertisePayload GetLanAdvertisePayload()
    {
        if (!IsRunning)
            return new(false, string.Empty, string.Empty, 0, false, string.Empty, string.Empty);

        var ip = GetBestLanIpv4Address();
        if (string.IsNullOrWhiteSpace(ip))
            return new(false, string.Empty, string.Empty, 0, false, string.Empty, string.Empty);

        var specs = GetLocalGpuSpecs();
        InvoiceVisionCoexistState coexist;
        lock (_coexistSync) { coexist = _coexistState; }

        var assets = ResolveLocalAssets(_configuredExternalRoot);
        var slots = coexist.IsRunning && coexist.ParallelSlots > 0
            ? coexist.ParallelSlots
            : ResolveParallelSlots(specs.VramGb);
        var ready = coexist.IsRunning ? coexist.BankOcrModelReady : assets.IsReady;
        var gpuName = !string.IsNullOrWhiteSpace(coexist.GpuName) ? coexist.GpuName : specs.GpuName;
        var mode = coexist.IsRunning ? "deferred_to_invoicevision" : "standalone";
        return new(true, $"http://{ip}:{_listenPort}", gpuName, slots, ready, _apiKey, mode);
    }

    public async Task<string> BuildHumanStatusSummaryAsync(CancellationToken cancellationToken = default)
    {
        var specs = GetLocalGpuSpecs();
        var gpuDesc = string.IsNullOrWhiteSpace(specs.GpuName)
            ? "No NVIDIA GPU detected (CPU/local fallback)"
            : $"{specs.GpuName} ({specs.VramGb:0.0} GB VRAM, {ResolveParallelSlots(specs.VramGb)} parallel slots)";

        if (!IsRunning)
        {
            var assets = ResolveLocalAssets(_configuredExternalRoot);
            var assetState = assets.IsReady
                ? "Models & llama-server ready"
                : "Runtime/models not yet downloaded (click Download GPU Models)";
            var errSuffix = string.IsNullOrWhiteSpace(_lastStartError) ? string.Empty : $" · Last error: {_lastStartError}";
            return $"Stopped · {gpuDesc} · {assetState}.{errSuffix}";
        }

        var coexist = await ProbeLocalInvoiceVisionAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        var ip = GetBestLanIpv4Address();
        var lanUrl = string.IsNullOrWhiteSpace(ip) ? $"http://127.0.0.1:{_listenPort}" : $"http://{ip}:{_listenPort}";

        if (coexist.IsRunning)
        {
            return $"Running at {lanUrl} · Coexisting cleanly via InvoiceVision GPU Worker v{coexist.WorkerVersion} (127.0.0.1:8081, {coexist.ParallelSlots} slot(s), zero VRAM collision).";
        }

        var localAssets = ResolveLocalAssets(_configuredExternalRoot);
        if (_isDownloading)
        {
            return $"Running at {lanUrl} · Standalone mode · {_downloadStatus}";
        }
        if (!localAssets.IsReady)
        {
            var missing = new List<string>();
            if (!localAssets.HasLlamaServer) missing.Add("CUDA llama-server.exe");
            if (!localAssets.HasMainModel) missing.Add("PaddleOCR-VL-1.6-GGUF.gguf");
            if (!localAssets.HasVisionProjector) missing.Add("PaddleOCR-VL-1.6-GGUF-mmproj.gguf");
            return $"Listening at {lanUrl} · Standalone mode · Missing {string.Join(", ", missing)} (click Download GPU Models).";
        }

        var loadedNote = _llamaProcess is { HasExited: false }
            ? $"VRAM loaded ({_activeLlamaSlots} slot(s))"
            : "Idle (lazy-loads on first Bank OCR batch)";
        return $"Running at {lanUrl} · Standalone AAH GPU Share · {gpuDesc} · {loadedNote}.";
    }

    public async Task<(bool Success, string Message)> EnsureRuntimeAndModelsAsync(
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        if (!await _downloadGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return (false, "GPU runtime/model download is already running in the background.");

        _isDownloading = true;
        _downloadError = string.Empty;
        try
        {
            var assets = ResolveLocalAssets(_configuredExternalRoot);
            var hostDir = HostDataDirectory;
            var llamaBinDir = Path.Combine(hostDir, "llama_bin");
            var modelsDir = Path.Combine(hostDir, "models");
            Directory.CreateDirectory(llamaBinDir);
            Directory.CreateDirectory(modelsDir);

            void Report(string msg)
            {
                _downloadStatus = msg;
                progress?.Invoke(msg);
            }

            if (!assets.HasLlamaServer || (GetLocalGpuSpecs().VramGb > 0.5 && !assets.HasCudaRuntime))
            {
                Report("Fetching latest Windows CUDA llama-server.exe from ggml-org/llama.cpp...");
                await DownloadCudaLlamaServerAsync(llamaBinDir, Report, cancellationToken).ConfigureAwait(false);
            }

            if (!assets.HasMainModel)
            {
                var target = Path.Combine(modelsDir, "PaddleOCR-VL-1.6-GGUF.gguf");
                Report("Downloading PaddleOCR-VL-1.6-GGUF.gguf...");
                await DownloadFileAtomicAsync(PaddleBankOcrModelUrl, target, cancellationToken).ConfigureAwait(false);
            }

            if (!assets.HasVisionProjector)
            {
                var target = Path.Combine(modelsDir, "PaddleOCR-VL-1.6-GGUF-mmproj.gguf");
                Report("Downloading PaddleOCR-VL-1.6-GGUF-mmproj.gguf...");
                await DownloadFileAtomicAsync(PaddleBankOcrMmprojUrl, target, cancellationToken).ConfigureAwait(false);
            }

            var refreshed = ResolveLocalAssets(_configuredExternalRoot);
            if (!refreshed.IsReady)
            {
                _downloadError = "Required GPU runtime or model files are still missing after download.";
                return (false, _downloadError);
            }

            Report("AAH Standalone Bank OCR GPU runtime and PaddleOCR-VL-1.6 models are ready.");
            return (true, _downloadStatus);
        }
        catch (Exception ex)
        {
            _downloadError = ex.Message;
            _downloadStatus = $"Download failed: {ex.Message}";
            return (false, _downloadStatus);
        }
        finally
        {
            _isDownloading = false;
            _downloadGate.Release();
        }
    }

    private static async Task DownloadCudaLlamaServerAsync(
        string llamaBinDir,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AAH-BankOcrGpuShareHost/1.0");
        var json = await http.GetStringAsync("https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=15", cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);

        string? cudaUrl = null;
        string? cudaName = null;
        string? cudartUrl = null;
        string? cudartName = null;

        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            var list = assets.EnumerateArray()
                .Select(a => (
                    Name: a.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    Url: a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty))
                .Where(a => a.Name.Length > 0 && a.Url.Length > 0)
                .ToArray();

            var cand = list.FirstOrDefault(a => Regex.IsMatch(a.Name, @"bin-win-cuda-12\.4-x64\.zip$", RegexOptions.IgnoreCase) && !a.Name.Contains("cudart", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(cand.Name))
                cand = list.FirstOrDefault(a => Regex.IsMatch(a.Name, @"bin-win-cuda-12\.\d+-x64\.zip$", RegexOptions.IgnoreCase) && !a.Name.Contains("cudart", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(cand.Name))
                cand = list.FirstOrDefault(a => Regex.IsMatch(a.Name, @"bin-win-cuda-.*-x64\.zip$", RegexOptions.IgnoreCase) && !a.Name.Contains("cudart", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(cand.Name)) continue;

            cudaName = cand.Name;
            cudaUrl = cand.Url;
            var verMatch = Regex.Match(cand.Name, @"win-cuda-([0-9]+\.[0-9]+)-x64\.zip$", RegexOptions.IgnoreCase);
            if (verMatch.Success)
            {
                var verPat = $"cudart-llama-bin-win-cuda-{Regex.Escape(verMatch.Groups[1].Value)}-x64\\.zip$";
                var rt = list.FirstOrDefault(a => Regex.IsMatch(a.Name, verPat, RegexOptions.IgnoreCase));
                cudartName = rt.Name;
                cudartUrl = rt.Url;
            }
            if (string.IsNullOrEmpty(cudartUrl))
            {
                var rt = list.FirstOrDefault(a => Regex.IsMatch(a.Name, @"cudart-llama-bin-win-cuda.*-x64\.zip$", RegexOptions.IgnoreCase));
                cudartName = rt.Name;
                cudartUrl = rt.Url;
            }
            break;
        }

        if (string.IsNullOrEmpty(cudaUrl) || string.IsNullOrEmpty(cudaName))
            throw new InvalidOperationException("Could not find Windows x64 CUDA zip asset in ggml-org/llama.cpp releases.");

        foreach (var (name, url) in new[] { (cudaName, cudaUrl), (cudartName, cudartUrl) })
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
            report($"Downloading {name}...");
            var tmpZip = Path.Combine(llamaBinDir, name + ".part");
            await DownloadFileAtomicAsync(url, tmpZip, cancellationToken).ConfigureAwait(false);
            try
            {
                ZipFile.ExtractToDirectory(tmpZip, llamaBinDir, overwriteFiles: true);
            }
            finally
            {
                try { File.Delete(tmpZip); } catch { }
            }
        }

        var nested = Directory.EnumerateFiles(llamaBinDir, "llama-server.exe", SearchOption.AllDirectories).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(nested))
        {
            var nestedDir = Path.GetDirectoryName(nested);
            if (!string.IsNullOrWhiteSpace(nestedDir) &&
                !nestedDir.Equals(llamaBinDir, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var f in Directory.EnumerateFiles(nestedDir))
                    File.Copy(f, Path.Combine(llamaBinDir, Path.GetFileName(f)), overwrite: true);
            }
        }
    }

    private static async Task DownloadFileAtomicAsync(string url, string targetPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var partPath = targetPath + ".downloading";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AAH-BankOcrGpuShareHost/1.0");
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using (var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
        File.Move(partPath, targetPath, overwrite: true);
    }

    public LocalGpuHostAssets ResolveLocalAssets(string? configuredExternalRoot = null)
    {
        var llamaCandidates = new List<string>();
        var modelCandidates = new List<string>();
        var mmprojCandidates = new List<string>();

        var hostDir = HostDataDirectory;
        llamaCandidates.Add(Path.Combine(hostDir, "llama_bin", "llama-server.exe"));
        modelCandidates.Add(Path.Combine(hostDir, "models", "PaddleOCR-VL-1.6-GGUF.gguf"));
        mmprojCandidates.Add(Path.Combine(hostDir, "models", "PaddleOCR-VL-1.6-GGUF-mmproj.gguf"));

        if (!string.IsNullOrWhiteSpace(configuredExternalRoot))
        {
            var r = configuredExternalRoot.Trim().Trim('"');
            llamaCandidates.Add(Path.Combine(r, "_llama_runtime", "llama-server.exe"));
            modelCandidates.Add(Path.Combine(r, "_llama_models", "PaddleOCR-VL-1.6-GGUF.gguf"));
            mmprojCandidates.Add(Path.Combine(r, "_llama_models", "PaddleOCR-VL-1.6-GGUF-mmproj.gguf"));
        }

        // Check AAH protected Bank OCR runtime if installed on this PC.
        try
        {
            var protectedVersions = @"C:\ProgramData\AAH-BankOCR-Protected\versions";
            if (Directory.Exists(protectedVersions))
            {
                foreach (var dir in Directory.EnumerateDirectories(protectedVersions).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    llamaCandidates.Add(Path.Combine(dir, "_llama_runtime", "llama-server.exe"));
                    modelCandidates.Add(Path.Combine(dir, "_llama_models", "PaddleOCR-VL-1.6-GGUF.gguf"));
                    mmprojCandidates.Add(Path.Combine(dir, "_llama_models", "PaddleOCR-VL-1.6-GGUF-mmproj.gguf"));
                }
            }
        }
        catch { }

        // Read-only reuse of local InvoiceVision runtime models/CUDA llama-server if present on disk.
        var ivRuntime = @"C:\AccountingAutomationHub\InvoiceVisionChild\Runtime";
        llamaCandidates.Add(Path.Combine(ivRuntime, "llama_bin", "llama-server.exe"));
        modelCandidates.Add(Path.Combine(ivRuntime, "models", "paddleocr-vl-1.6", "PaddleOCR-VL-1.6-GGUF.gguf"));
        mmprojCandidates.Add(Path.Combine(ivRuntime, "models", "paddleocr-vl-1.6", "PaddleOCR-VL-1.6-GGUF-mmproj.gguf"));

        // Prefer a CUDA-capable llama-server.exe when multiple candidates exist.
        var chosenLlama = llamaCandidates.FirstOrDefault(p => File.Exists(p) && HasCudaDllsNextTo(p))
            ?? llamaCandidates.FirstOrDefault(File.Exists)
            ?? string.Empty;
        var chosenModel = modelCandidates.FirstOrDefault(p => File.Exists(p) && new FileInfo(p).Length >= 10_000_000) ?? string.Empty;
        var chosenMmproj = mmprojCandidates.FirstOrDefault(p => File.Exists(p) && new FileInfo(p).Length >= 10_000_000) ?? string.Empty;

        return new LocalGpuHostAssets(
            chosenLlama,
            chosenModel,
            chosenMmproj,
            !string.IsNullOrEmpty(chosenLlama) && HasCudaDllsNextTo(chosenLlama));
    }

    private static bool HasCudaDllsNextTo(string llamaServerPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(llamaServerPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            return Directory.EnumerateFiles(dir, "*ggml-cuda*.dll").Any();
        }
        catch { return false; }
    }

    public GpuSpecs GetLocalGpuSpecs()
    {
        lock (_specsSync)
        {
            if (_cachedGpuSpecs is not null) return _cachedGpuSpecs;
        }

        var specs = ProbeLocalNvidiaGpu();
        lock (_specsSync)
        {
            _cachedGpuSpecs ??= specs;
            return _cachedGpuSpecs;
        }
    }

    private static GpuSpecs ProbeLocalNvidiaGpu()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return new(string.Empty, 0.0);
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                TryKill(proc);
                return new(string.Empty, 0.0);
            }
            var first = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Contains(','));
            if (!string.IsNullOrEmpty(first))
            {
                var idx = first.LastIndexOf(',');
                var name = first[..idx].Trim();
                var memRaw = first[(idx + 1)..].Trim();
                if (double.TryParse(memRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var memMb) && memMb > 0)
                    return new(name, Math.Round(memMb / 1024.0, 1));
                return new(name, 0.0);
            }
        }
        catch { }
        return new(string.Empty, 0.0);
    }

    public static string GetBestLanIpv4Address()
    {
        try
        {
            var candidates = new List<(int Priority, string Ip)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                if (desc.Contains("virtual") || desc.Contains("vethernet") || desc.Contains("wsl") || desc.Contains("loopback"))
                    continue;
                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(uni.Address)) continue;
                    var text = uni.Address.ToString();
                    if (text.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    var prio = (hasGateway ? 10 : 0) + (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 2 : nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0);
                    candidates.Add((prio, text));
                }
            }
            if (candidates.Count > 0)
                return candidates.OrderByDescending(c => c.Priority).First().Ip;
        }
        catch { }
        return string.Empty;
    }

    private static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static void TryKill(Process? proc)
    {
        if (proc is null) return;
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _idleTimer.Dispose(); } catch { }
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        try { _proxyHttp.Dispose(); } catch { }
        try { _probeHttp.Dispose(); } catch { }
        try { _lifecycleGate.Dispose(); } catch { }
        try { _llamaGate.Dispose(); } catch { }
        try { _downloadGate.Dispose(); } catch { }
    }

    public sealed record GpuSpecs(string GpuName, double VramGb);

    public sealed record LocalGpuHostAssets(
        string LlamaServer,
        string MainModel,
        string VisionProjector,
        bool HasCudaRuntime)
    {
        public bool HasLlamaServer => !string.IsNullOrWhiteSpace(LlamaServer) && File.Exists(LlamaServer);
        public bool HasMainModel => !string.IsNullOrWhiteSpace(MainModel) && File.Exists(MainModel);
        public bool HasVisionProjector => !string.IsNullOrWhiteSpace(VisionProjector) && File.Exists(VisionProjector);
        public bool IsReady => HasLlamaServer && HasMainModel && HasVisionProjector;
    }

    internal sealed record InvoiceVisionCoexistState(
        bool IsRunning,
        string WorkerVersion,
        string GpuName,
        bool BankOcrModelReady,
        bool BankOcrDownloading,
        string BankOcrDownloadError,
        int ParallelSlots,
        string ActiveRole)
    {
        public static InvoiceVisionCoexistState None { get; } = new(false, string.Empty, string.Empty, false, false, string.Empty, 1, string.Empty);
    }
}
