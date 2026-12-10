using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PowerBay.Library;
using PowerBay.Streaming;

namespace PowerBay.App;

/// <summary>
/// Al iniciar, mira en segundo plano si GitHub tiene una versión más nueva y, si la hay y no fue rechazada, pregunta qué hacer.
/// Sin internet, con la API limitada o con cualquier respuesta rara no pasa nada: la app sigue como siempre.
/// </summary>
internal static class UpdatePrompt
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    public const string DismissedKey = "update.dismissed";   // etiqueta de la última versión que el usuario rechazó

    /// <summary>Versión instalada (la de -p:Version al publicar; sin ella, la de compilación local, que nunca avisa).</summary>
    public static string InstalledVersion =>
        typeof(UpdatePrompt).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public static async Task RunAsync(Window owner, SettingsStore settings, Action shutdown)
    {
        if (Environment.GetEnvironmentVariable("POWERBAY_NO_UPDATE_CHECK") == "1") return;
        await Task.Delay(TimeSpan.FromSeconds(3));   // que el arranque y el primer escaneo no compitan con la consulta
        var checker = new UpdateChecker(Http);
        var rel = await Task.Run(() => checker.LatestAsync());   // la red no toca el hilo de la interfaz
        if (rel is null || !UpdateChecker.IsNewer(rel.Tag, InstalledVersion) || settings.Get(DismissedKey) == rel.Tag) return;
        var w = new UpdateWindow(checker, rel, InstalledVersion, settings, shutdown);
        if (owner.IsVisible) w.Show(owner); else w.Show();   // con la ventana en la bandeja no hay dueño al que atarse
    }

    public static void OpenInBrowser(string? url)
    {
        if (UpdateChecker.GitHubUrl(url) is { } u) Process.Start(new ProcessStartInfo(u) { UseShellExecute = true });
    }
}

/// <summary>«¿Desea actualizar?» con Sí (descarga y lanza el instalador), No (no insistir con esta versión) y Ver cambios (notas del release).</summary>
internal sealed class UpdateWindow : Window
{
    private readonly Button _yes = new() { Content = Loc.T("Sí"), IsDefault = true }, _no = new() { Content = Loc.T("No"), IsCancel = true },
        _changes = new() { Content = Loc.T("Ver cambios") };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray };

    public UpdateWindow(UpdateChecker checker, ReleaseInfo rel, string installed, SettingsStore settings, Action shutdown)
    {
        Title = Loc.T("Actualización de PowerBay"); Width = 440; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = true;

        _no.Click += (_, _) => { try { settings.Set(UpdatePrompt.DismissedKey, rel.Tag); } catch { /* sin guardar: vuelve a preguntar */ } Close(); };
        _changes.Click += (_, _) => { try { UpdatePrompt.OpenInBrowser(rel.PageUrl); } catch (Exception ex) { _status.Text = ex.Message; } };
        _yes.Click += async (_, _) => await UpdateAsync(checker, rel, shutdown);

        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = Loc.F("Hay una versión nueva de PowerBay: {0} (instalada: {1}).", rel.Tag.TrimStart('v'), installed.Split('+')[0]), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Loc.T("¿Desea actualizar?"), FontWeight = FontWeight.SemiBold, FontSize = 16 },
                _status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _yes, _no, _changes } },
            },
        };
    }

    private async Task UpdateAsync(UpdateChecker checker, ReleaseInfo rel, Action shutdown)
    {
        _yes.IsEnabled = _no.IsEnabled = _changes.IsEnabled = false;
        _status.Text = Loc.T("Descargando el instalador…");
        var path = await checker.DownloadInstallerAsync(rel, Path.Combine(Path.GetTempPath(), "PowerBay-update"));
        try
        {
            if (path is null)
            {   // sin instalador, sin suma o con la suma mal: nada se ejecuta; se abre la página para bajarlo a mano
                UpdatePrompt.OpenInBrowser(rel.PageUrl);
                _status.Text = Loc.T("No se pudo descargar y verificar el instalador. Se abrió la página de descarga.");
                _no.IsEnabled = _changes.IsEnabled = true;
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            shutdown();   // el instalador reemplaza archivos de la app: no puede seguir abierta
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            _no.IsEnabled = _changes.IsEnabled = true;
        }
    }
}
