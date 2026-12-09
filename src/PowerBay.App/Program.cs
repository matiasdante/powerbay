using Avalonia;

namespace PowerBay.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Lanzada desde el instalador, la app hereda su carpeta de trabajo (temporal); los procesos que abre (yt-dlp) también.
        try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); } catch { /* sin permisos: ProcessRunner fija la suya */ }
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}
