using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerBay.Library;
using PowerBay.Streaming;

namespace PowerBay.App;

/// <summary>Secretos (sesiones de streaming) cifrados con DPAPI del usuario de Windows antes de entrar a la base de ajustes.</summary>
static class Vault
{
    public static string Seal(string s) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
    public static string? Open(string? sealedText)
    {
        if (string.IsNullOrEmpty(sealedText)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(sealedText), null, DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}

/// <summary>Base común para cuentas de streaming en Ajustes ▸ Cuentas.</summary>
public abstract partial class AccountViewModel : ObservableObject, IDisposable
{
    protected readonly SettingsStore Settings;
    private readonly string _key;
    private CancellationTokenSource? _cts;

    protected AccountViewModel(SettingsStore s, string key) { Settings = s; _key = key; }

    public abstract string Title { get; }
    public abstract string Subtitle { get; }
    public abstract string ConnectLabel { get; }
    public abstract IMusicService Service { get; }
    public abstract IDirectStreamResolver DirectResolver { get; }
    public virtual bool IsTidal => false;

    [ObservableProperty] private bool _connected;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _user = "";
    [ObservableProperty] private string _tierLabel = "";

    public bool CanConnect => !Connected && !Busy;
    public string ConnectedText => Loc.F("Conectado como {0}", User);
    partial void OnConnectedChanged(bool value) => OnPropertyChanged(nameof(CanConnect));
    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(CanConnect));
    partial void OnUserChanged(string value) => OnPropertyChanged(nameof(ConnectedText));

    protected void SaveSession(string? json)
    {
        if (string.IsNullOrEmpty(json)) Settings.Set($"{_key}.session", "");
        else Settings.Set($"{_key}.session", Vault.Seal(json));
    }

    protected abstract Task<string> RestoreSessionAsync(string sessionJson, CancellationToken ct);
    protected abstract Task<string> ConnectInteractiveAsync(Action<string> openBrowser, CancellationToken ct);
    protected abstract Task SignOutInternalAsync();

    public async Task RestoreAsync()
    {
        var session = Vault.Open(Settings.Get($"{_key}.session"));
        if (string.IsNullOrWhiteSpace(session)) return;
        Busy = true; Message = Loc.T("Comprobando la sesión…");
        try
        {
            User = await RestoreSessionAsync(session, CancellationToken.None);
            Connected = true; Message = "";
        }
        catch (Exception ex)
        {
            SaveSession(null);
            Message = Loc.T(ex.Message);
        }
        finally { Busy = false; }
    }

    protected virtual string ConnectingMessage => Loc.T("Abriendo el navegador para autorizar…");

    [RelayCommand]
    private async Task Connect()
    {
        if (Busy) return;
        Busy = true;
        Message = ConnectingMessage;
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            User = await ConnectInteractiveAsync(OpenBrowser, _cts.Token);
            Connected = true;
            Message = "";
            OnConnectedSuccess?.Invoke();
        }
        catch (OperationCanceledException) { Message = Loc.T("Se canceló o venció el tiempo de espera."); }
        catch (Exception ex) { Message = ErrorLocalizer.Format(ex.Message); }
        finally { Busy = false; _cts?.Dispose(); _cts = null; }
    }

    public Action? OnConnectedSuccess { get; set; }

    [RelayCommand] private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private async Task Logout()
    {
        await SignOutInternalAsync();
        SaveSession(null);
        Connected = false; User = ""; TierLabel = ""; Message = "";
    }

    protected static void OpenBrowser(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public abstract void Dispose();
}

public sealed partial class SpotifyAccount : AccountViewModel
{
    private readonly SpotifyApi _api;

    [ObservableProperty] private bool _showAdvanced;
    [ObservableProperty] private string _advancedClientId = "";

    public SpotifyAccount(SettingsStore s) : base(s, "spotify")
    {
        _api = new SpotifyApi(() => Settings.Get("sidecar.spotify.path"));
        _api.SessionChanged += SaveSession;
        AdvancedClientId = Settings.Get("spotify.webClientId") ?? "";
    }

    public SpotifyApi Api => _api;
    public override string Title => "Spotify";
    public override string Subtitle => Loc.T("Audio directo Ogg Vorbis (requiere Premium; cuentas gratuitas usan YouTube) y letras sincronizadas.");
    public override string ConnectLabel => Loc.T("Conectar con Spotify");
    public override IMusicService Service => _api;
    public override IDirectStreamResolver DirectResolver => _api;

    [RelayCommand] private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    [RelayCommand]
    private async Task ConnectWebApi()
    {
        var cid = AdvancedClientId.Trim();
        if (string.IsNullOrEmpty(cid))
        {
            Settings.Set("spotify.webClientId", "");
            Message = Loc.T("Pegá un Client ID personal de Spotify (Redirect URI: http://127.0.0.1:8989/login).");
            return;
        }
        if (Busy) return;
        Busy = true;
        Message = Loc.T("Abriendo el navegador para autorizar Web API de Spotify…");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            await _api.SignInWebApiAsync(cid, OpenBrowser, cts.Token);
            Settings.Set("spotify.webClientId", cid);
            Message = Loc.T("Web API personal de Spotify conectada.");
        }
        catch (Exception ex) { Message = Loc.T(ex.Message); }
        finally { Busy = false; }
    }

    protected override async Task<string> RestoreSessionAsync(string sessionJson, CancellationToken ct)
    {
        var user = await _api.RestoreAsync(sessionJson, ct);
        UpdateTier();
        return user;
    }

    protected override async Task<string> ConnectInteractiveAsync(Action<string> openBrowser, CancellationToken ct)
    {
        var user = await _api.SignInAsync(openBrowser, ct);
        UpdateTier();
        return user;
    }

    private void UpdateTier()
    {
        TierLabel = string.Equals(_api.Tier, "free", StringComparison.OrdinalIgnoreCase)
            ? Loc.T("Cuenta gratuita · Audio vía YouTube")
            : Loc.T("Premium · Audio directo");
    }

    protected override Task SignOutInternalAsync() => _api.SignOutAsync();
    public override void Dispose() => _api.Dispose();
}

public sealed partial class TidalAccount : AccountViewModel
{
    private readonly TidalApi _api;

    [ObservableProperty] private string _userCode = "";
    [ObservableProperty] private string _verificationUri = "";
    [ObservableProperty] private bool _showAdvanced;
    [ObservableProperty] private string _advancedClientId = "";
    [ObservableProperty] private string _advancedClientSecret = "";
    [ObservableProperty] private string _advancedRedirectUri = "";

    public bool HasDeviceCode => !string.IsNullOrEmpty(UserCode);
    partial void OnUserCodeChanged(string value) => OnPropertyChanged(nameof(HasDeviceCode));

    public TidalAccount(SettingsStore s) : base(s, "tidal")
    {
        _api = new TidalApi(() => Settings.Get("sidecar.tidal.path"));
        _api.SessionChanged += SaveSession;
        AdvancedClientId = Settings.Get("tidal.clientId") ?? "";
        AdvancedClientSecret = Vault.Open(Settings.Get("tidal.secret")) ?? "";
        AdvancedRedirectUri = Settings.Get("tidal.redirectUri") ?? "";
    }

    public override string Title => "TIDAL";
    public override string Subtitle => Loc.T("Conexión por código de dispositivo (link.tidal.com), streaming FLAC Hi-Res/Lossless y letras.");
    public override string ConnectLabel => Loc.T("Conectar con TIDAL");
    public override IMusicService Service => _api;
    public override IDirectStreamResolver DirectResolver => _api;
    public override bool IsTidal => true;

    [RelayCommand] private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;
    [RelayCommand] private void OpenVerificationUri() { if (!string.IsNullOrEmpty(VerificationUri)) OpenBrowser(VerificationUri); }

    protected override async Task<string> RestoreSessionAsync(string sessionJson, CancellationToken ct)
    {
        var user = await _api.RestoreAsync(sessionJson, ct);
        TierLabel = Loc.T("Hi-Res / Lossless · Audio directo");
        return user;
    }

    protected override async Task<string> ConnectInteractiveAsync(Action<string> openBrowser, CancellationToken ct)
    {
        var cid = AdvancedClientId.Trim();
        var sec = AdvancedClientSecret.Trim();
        var ruri = AdvancedRedirectUri.Trim();
        if (string.IsNullOrEmpty(cid)) Settings.Set("tidal.clientId", "");
        if (string.IsNullOrEmpty(sec)) Settings.Set("tidal.secret", "");
        if (string.IsNullOrEmpty(ruri)) Settings.Set("tidal.redirectUri", "");

        var code = await _api.StartDeviceAuthAsync(
            string.IsNullOrEmpty(cid) ? null : cid,
            string.IsNullOrEmpty(sec) ? null : sec,
            string.IsNullOrEmpty(ruri) ? null : ruri,
            ct);
        UserCode = code.UserCode;
        VerificationUri = code.VerificationUri;
        Message = string.IsNullOrEmpty(code.UserCode)
            ? Loc.T("Autorizá TIDAL en el navegador que se abrió…")
            : Loc.F("Ingresá el código {0} en TIDAL para autorizar.", code.UserCode);
        openBrowser(code.VerificationUri);
        try
        {
            var user = await _api.WaitForDeviceAuthAsync(code, ct);
            if (!string.IsNullOrEmpty(cid)) Settings.Set("tidal.clientId", cid);
            if (!string.IsNullOrEmpty(sec)) Settings.Set("tidal.secret", Vault.Seal(sec));
            if (!string.IsNullOrEmpty(ruri)) Settings.Set("tidal.redirectUri", ruri);
            TierLabel = Loc.T("Hi-Res / Lossless · Audio directo");
            return user;
        }
        finally
        {
            UserCode = "";
            VerificationUri = "";
        }
    }

    protected override Task SignOutInternalAsync() => _api.SignOutAsync();
    public override void Dispose() => _api.Dispose();
}

public sealed partial class YouTubeAccount : AccountViewModel
{
    private readonly YouTubeApi _api;

    public IReadOnlyList<string> Browsers { get; } = ["Edge", "Chrome", "Brave", "Firefox", "Opera", "Vivaldi"];
    [ObservableProperty] private string _selectedBrowser = "Edge";
    [ObservableProperty] private bool _showAdvanced;
    [ObservableProperty] private string _cookiesFilePath = "";

    public YouTubeAccount(SettingsStore s) : base(s, "yt")
    {
        _api = new YouTubeApi(() => Settings.Get("ytdlp.path"));
        _api.SessionChanged += SaveSession;
        var savedBrowser = Settings.Get("yt.browser");
        if (!string.IsNullOrWhiteSpace(savedBrowser) && Browsers.Contains(savedBrowser))
            _selectedBrowser = savedBrowser;
        CookiesFilePath = Settings.Get("yt.cookiesFile") ?? "";
    }

    public YouTubeApi Api => _api;
    public override string Title => "YouTube / YT Music";
    public override string Subtitle => Loc.T("Usa tu sesión abierta del navegador para cargar Música que te gusta y tus listas de reproducción.");
    public override string ConnectLabel => Loc.T("Conectar con YouTube");
    protected override string ConnectingMessage => Loc.T("Leyendo tus listas desde el navegador…");
    public override IMusicService Service => _api;
    public override IDirectStreamResolver DirectResolver => throw new NotSupportedException();

    [RelayCommand] private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    protected override async Task<string> RestoreSessionAsync(string sessionJson, CancellationToken ct)
    {
        var user = await _api.RestoreAsync(sessionJson, ct);
        TierLabel = Loc.T("Listas personales y Música que te gusta");
        return user;
    }

    protected override async Task<string> ConnectInteractiveAsync(Action<string> openBrowser, CancellationToken ct)
    {
        var file = CookiesFilePath.Trim();
        var user = await _api.SignInAsync(SelectedBrowser, string.IsNullOrEmpty(file) ? null : file, ct);
        Settings.Set("yt.browser", SelectedBrowser);
        Settings.Set("yt.cookiesFile", file);
        TierLabel = Loc.T("Listas personales y Música que te gusta");
        return user;
    }

    protected override Task SignOutInternalAsync() => _api.SignOutAsync();
    public override void Dispose() { }
}

/// <summary>Las cuentas de streaming de la app (pantalla Menú ▸ Cuentas).</summary>
public sealed class AccountsViewModel : IDisposable
{
    public SpotifyAccount Spotify { get; }
    public TidalAccount Tidal { get; }
    public YouTubeAccount YouTube { get; }

    public AccountsViewModel(SettingsStore s)
    {
        Spotify = new SpotifyAccount(s);
        Tidal = new TidalAccount(s);
        YouTube = new YouTubeAccount(s);
        _ = Spotify.RestoreAsync();
        _ = Tidal.RestoreAsync();
        _ = YouTube.RestoreAsync();
    }

    public IReadOnlyList<AccountViewModel> Items => [Spotify, Tidal, YouTube];
    public IEnumerable<IMusicService> Connected => Items.Where(a => a.Connected).Select(a => a.Service);
    public IReadOnlyList<IDirectStreamResolver> DirectResolvers => [Spotify.DirectResolver, Tidal.DirectResolver];

    public IMusicService? ServiceOf(string id) => id switch
    {
        "spotify" => Spotify.Service,
        "tidal" => Tidal.Service,
        "yt" => YouTube.Service,
        _ => null,
    };

    public void Dispose()
    {
        Spotify.Dispose();
        Tidal.Dispose();
        YouTube.Dispose();
    }
}
