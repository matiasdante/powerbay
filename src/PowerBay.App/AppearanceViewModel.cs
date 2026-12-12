using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerBay.Library;

namespace PowerBay.App;

public sealed partial class AppearanceViewModel : ObservableObject
{
    private readonly SettingsStore _s;

    public IReadOnlyList<string> Themes => ThemeService.ThemeNames;

    [ObservableProperty] private string _theme;
    [ObservableProperty] private bool _trayIcon;
    [ObservableProperty] private bool _closeToTray;
    public IReadOnlyList<string> LanguageNames { get; } = [.. Loc.Languages.Select(l => l.Name)];
    [ObservableProperty] private string _language = Loc.Languages.First(l => l.Code == Loc.Code).Name;
    /// <summary>El idioma se aplica al iniciar: avisa cuando el elegido difiere del que está en uso.</summary>
    public bool NeedsRestart => Loc.Languages.First(l => l.Name == Language).Code != Loc.Code;

    public AppearanceViewModel(SettingsStore s)
    {
        _s = s;
        _theme = s.Get("theme") is { } t && ThemeService.ThemeNames.Contains(t) ? t : "Oscuro";
        _trayIcon = s.GetBool("tray", true);
        _closeToTray = s.GetBool("closeToTray", false);
        ThemeService.Apply(_theme);
    }

    partial void OnLanguageChanged(string value) { Loc.Save(Loc.Languages.First(l => l.Name == value).Code); OnPropertyChanged(nameof(NeedsRestart)); }
    [RelayCommand]
    private static void Restart()
    {
        if (Environment.ProcessPath is { } exe) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    partial void OnThemeChanged(string value) { _s.Set("theme", value); ThemeService.Apply(value); }
    partial void OnTrayIconChanged(bool value) { _s.SetBool("tray", value); if (!value) CloseToTray = false; }
    partial void OnCloseToTrayChanged(bool value) { _s.SetBool("closeToTray", value); if (value) TrayIcon = true; }
}
