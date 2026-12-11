using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>Contrato para resolver pistas directamente vía sidecar antes de caer a yt-dlp.</summary>
public interface IDirectStreamResolver
{
    string ServiceId { get; }
    bool IsReady { get; }
    Task<ResolvedStream> ResolveDirectAsync(RemoteTrack track, CancellationToken ct = default);
}

/// <summary>Transporte HTTP hacia un sidecar (real con <see cref="SidecarHost"/> o falso en tests).</summary>
public interface ISidecarTransport : IDisposable
{
    bool IsAvailable { get; }
    bool IsRunning { get; }
    Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null, CancellationToken ct = default);
}

public sealed record SidecarHandshake(int Port, string Token);

/// <summary>
/// Administra un proceso sidecar (pb-tidal / pb-spotify): lo lanza en 127.0.0.1, lee <c>{"port":N,"token":"…"}</c>
/// de la primera línea de stdout, mantiene stdin abierto y lo cierra limpio por EOF de stdin al hacer Dispose.
/// </summary>
public sealed class SidecarHost : ISidecarTransport, IAsyncDisposable
{
    private static readonly int[] Transient = [2, 5, 32, 225];
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    private readonly string _exePath;
    private readonly IReadOnlyList<string> _args;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly List<string> _stderrTail = [];
    private Process? _proc;
    private StreamWriter? _stdin;

    public SidecarHost(string exePath, IReadOnlyList<string>? args = null, HttpClient? http = null)
    {
        _exePath = exePath;
        _args = args ?? [];
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    }

    public string ExePath => _exePath;
    public int Port { get; private set; }
    public string Token { get; private set; } = "";
    public string BaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}" : "";
    public bool IsAvailable => File.Exists(_exePath);
    public bool IsRunning => _proc is { HasExited: false } && Port > 0 && Token.Length > 0;
    public HttpClient Http => _http;

    public event Action<string>? Exited;

    /// <summary>Busca un sidecar en la ruta configurada, junto a la app (tools\ o raíz) y en el PATH.</summary>
    public static string? Find(string exeBaseName, string? configured = null)
    {
        var names = OperatingSystem.IsWindows()
            ? new[] { exeBaseName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeBaseName : exeBaseName + ".exe" }
            : new[] { exeBaseName };
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var n in names)
            foreach (var dir in new[] { Path.Combine(AppContext.BaseDirectory, "tools"), AppContext.BaseDirectory })
                if (File.Exists(Path.Combine(dir, n))) return Path.Combine(dir, n);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
                try { var f = Path.Combine(dir.Trim('"'), n); if (File.Exists(f)) return f; } catch { /* PATH con entradas inválidas */ }
        return null;
    }

    /// <summary>Parsea la primera línea JSON del handshake: <c>{"port":N,"token":"…"}</c>.</summary>
    public static SidecarHandshake ParseHandshake(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.TryGetProperty("port", out var p) || p.ValueKind != JsonValueKind.Number)
            throw new ServiceException("Handshake del sidecar sin puerto válido.");
        var port = p.GetInt32();
        if (port is <= 0 or > 65535) throw new ServiceException("Puerto del sidecar fuera de rango.");
        var token = root.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(token)) throw new ServiceException("Handshake del sidecar sin token.");
        return new SidecarHandshake(port, token);
    }

    public async Task EnsureStartedAsync(TimeSpan? startupTimeout = null, CancellationToken ct = default)
    {
        if (IsRunning) return;
        await _startLock.WaitAsync(ct);
        try
        {
            if (IsRunning) return;
            StopProcessOnly();
            await StartLockedAsync(startupTimeout ?? TimeSpan.FromSeconds(10), ct);
        }
        finally { _startLock.Release(); }
    }

    private async Task StartLockedAsync(TimeSpan startupTimeout, CancellationToken ct)
    {
        if (!File.Exists(_exePath))
            throw new ServiceException($"No encontré {Path.GetFileName(_exePath)} en la carpeta «tools».");
        Process? proc = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var psi = new ProcessStartInfo(_exePath)
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(_exePath)) ?? "",
                };
                foreach (var a in _args) psi.ArgumentList.Add(a);
                proc = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar " + _exePath);
                break;
            }
            catch (System.ComponentModel.Win32Exception ex) when (attempt < Backoff.Length && Array.IndexOf(Transient, ex.NativeErrorCode) >= 0)
            {
                await Task.Delay(Backoff[attempt], ct);
            }
        }

        _proc = proc;
        _stdin = proc.StandardInput;
        lock (_stderrTail) _stderrTail.Clear();
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => Exited?.Invoke(LastStderr());

        _ = Task.Run(async () =>
        {
            try
            {
                while (await proc.StandardError.ReadLineAsync() is { } line)
                {
                    lock (_stderrTail)
                    {
                        _stderrTail.Add(line);
                        if (_stderrTail.Count > 20) _stderrTail.RemoveAt(0);
                    }
                }
            }
            catch { /* stderr cerrado */ }
        });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(startupTimeout);
        try
        {
            string? firstLine;
            while (true)
            {
                firstLine = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token);
                if (firstLine is null)
                {
                    var err = LastStderr();
                    throw new ServiceException(string.IsNullOrEmpty(err) ? $"{Path.GetFileName(_exePath)} cerró al iniciar." : err);
                }
                if (!string.IsNullOrWhiteSpace(firstLine)) break;
            }
            var hs = ParseHandshake(firstLine);
            Port = hs.Port;
            Token = hs.Token;
            _ = Task.Run(async () => { try { while (await proc.StandardOutput.ReadLineAsync() is not null) { } } catch { } });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            StopProcessOnly();
            throw new ServiceException($"{Path.GetFileName(_exePath)} tardó demasiado en responder.");
        }
        catch
        {
            StopProcessOnly();
            throw;
        }
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null, CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct: ct);
        var url = BaseUrl + (pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery);
        using var req = new HttpRequestMessage(method, url) { Content = content };
        req.Headers.Add("X-PB-Token", Token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await _http.SendAsync(req, ct);
    }

    public string WithToken(string pathAndQuery)
    {
        var sep = pathAndQuery.Contains('?') ? '&' : '?';
        return $"{BaseUrl}{(pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery)}{sep}t={Uri.EscapeDataString(Token)}";
    }

    private string LastStderr()
    {
        lock (_stderrTail) return _stderrTail.Count == 0 ? "" : string.Join(" | ", _stderrTail);
    }

    private void StopProcessOnly()
    {
        Port = 0;
        Token = "";
        try { _stdin?.Close(); } catch { }
        _stdin = null;
        if (_proc is { } p)
        {
            try
            {
                if (!p.HasExited && !p.WaitForExit(1500))
                    p.Kill(entireProcessTree: true);
            }
            catch { }
            p.Dispose();
            _proc = null;
        }
    }

    public void Dispose()
    {
        StopProcessOnly();
        _startLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Transporte diferido que busca el binario recién al usarse (p. ej. si el instalador lo copia después).</summary>
public sealed class LazySidecarTransport(string exeBaseName, Func<string?>? configuredPath = null) : ISidecarTransport
{
    private readonly object _lock = new();
    private SidecarHost? _host;

    private SidecarHost ResolveHost()
    {
        lock (_lock)
        {
            if (_host is not null) return _host;
            var path = SidecarHost.Find(exeBaseName, configuredPath?.Invoke())
                       ?? throw new ServiceException($"No encontré {exeBaseName} en la carpeta «tools».");
            return _host = new SidecarHost(path);
        }
    }

    public bool IsAvailable => _host?.IsAvailable ?? SidecarHost.Find(exeBaseName, configuredPath?.Invoke()) is not null;
    public bool IsRunning => _host?.IsRunning ?? false;

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null, CancellationToken ct = default) =>
        ResolveHost().SendAsync(method, pathAndQuery, content, ct);

    public void Dispose()
    {
        lock (_lock) { _host?.Dispose(); _host = null; }
    }
}
