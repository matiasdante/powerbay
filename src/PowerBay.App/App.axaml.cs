using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace PowerBay.App;

public sealed class App : Application
{
    public override void Initialize() { Loc.Hook(); AvaloniaXamlLoader.Load(this); }

    private static async Task ScanThenPlay(MainViewModel vm, string folder, bool play)
    {
        await vm.ScanAsync(folder);   // corre en el hilo de UI: las propiedades se tocan ahí
        if (play) vm.AutoPlayFirst();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            desktop.MainWindow = new MainWindow { DataContext = vm };
            SmtcService? smtc = null;
            try { smtc = new SmtcService(vm); } catch { /* sin SMTC (p. ej. Windows N sin Media Feature Pack): la app sigue */ }
            var tray = new TrayService(vm, desktop);
            desktop.MainWindow.Closing += (_, e) =>
            {
                if (vm.Appearance.CloseToTray && !TrayService.Exiting) { e.Cancel = true; desktop.MainWindow.Hide(); }
            };
            desktop.MainWindow.Opened += async (_, _) =>
            {
                try { await UpdatePrompt.RunAsync(desktop.MainWindow, vm.Settings, () => desktop.Shutdown()); } catch { /* el aviso de versión nunca debe romper la app */ }
            };
            desktop.Exit += (_, _) => { tray.Dispose(); smtc?.Dispose(); vm.Dispose(); };
            // --section <Songs|Albums|…|Sound>: abre esa sección (atajo para pruebas)
            var si = Array.IndexOf(desktop.Args ?? [], "--section");
            if (si >= 0 && si + 1 < desktop.Args!.Length && vm.Nav.FirstOrDefault(n => n.Section.ToString() == desktop.Args[si + 1]) is { } nav) vm.SelectedNav = nav;
            // --scan <carpeta>: escanea al abrir (atajo para pruebas)
            var i = Array.IndexOf(desktop.Args ?? [], "--scan");
            if (i >= 0 && i + 1 < desktop.Args!.Length) _ = ScanThenPlay(vm, desktop.Args[i + 1], desktop.Args.Contains("--autoplay"));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
