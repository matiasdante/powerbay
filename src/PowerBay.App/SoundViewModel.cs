using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerBay.Interop;
using PowerBay.Library;

namespace PowerBay.App;

public sealed partial class BandVm(SoundViewModel owner, double freq, double q, string label) : ObservableObject
{
    public double Freq { get; } = freq;
    public double Q { get; } = q;
    public string Label { get; } = label;
    [ObservableProperty] private double _gain;
    [ObservableProperty] private bool _dim;   // EQ apagado
    partial void OnGainChanged(double value) => owner.OnGraphicEdited();
}

public sealed record PresetItem(EqPreset Preset)
{
    public string Name => Preset.Source == "builtin" ? Preset.Name : $"{Preset.Name}  ·  {(Preset.Source == "autoeq" ? "AutoEq" : Loc.T("mío"))}";
}

/// <summary>Fila de la hoja de presets: encabezado de sección o preset (guardado o del catálogo AutoEq).</summary>
public sealed record PresetRow(string Title, string Subtitle, bool IsHeader, bool IsCurrent, IReadOnlyList<double>? Thumb, EqPreset? Preset, AutoEqEntry? Entry)
{
    public bool IsItem => !IsHeader;
    public bool HasSubtitle => Subtitle.Length > 0;
    public string Icon => Preset?.Kind == "graphic" ? "\ue429" : "\ue8b8";   // equalizer / tune
}

/// <summary>Preset de reverb (valores en la escala de los knobs: 0..100, pre-delay en ms).</summary>
public sealed record ReverbPreset(string Name, double Damp, double Filter, double Fade, double PreDelay, double PreMix, double Size, double Mix, bool BuiltIn = false)
{
    public override string ToString() => Name;
}

/// <summary>Estado de la pantalla "Sonido": EQ, tono, limitador, ReplayGain y crossfade. Aplica al core y lo guarda en settings.</summary>
public sealed partial class SoundViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IDspEngine? _dsp;
    private readonly IOutputEngine? _out;
    private readonly SettingsStore _s;
    private readonly EqPresetStore _store;
    private readonly AutoEqCatalog _catalog = new(Path.Combine(AppContext.BaseDirectory, "autoeq", "autoeq.db"));
    private readonly DispatcherTimer _saveTimer;
    private bool _loading;
    private List<EqBandSpec> _bands = [];
    private string _kind = "graphic";

    public const int MinGraphicBands = 3;
    public const int MaxGraphicBands = 20;

    public ObservableCollection<BandVm> Graphic { get; } = [];
    public ObservableCollection<PresetItem> Presets { get; } = [];
    public IReadOnlyList<string> RgModes { get; } = ["Desactivado", "Por pista", "Por álbum"];
    public bool CanAddGraphicBand => Graphic.Count < MaxGraphicBands;
    public bool CanRemoveGraphicBand => Graphic.Count > MinGraphicBands;

    [ObservableProperty] private bool _eqEnabled;
    [ObservableProperty] private double _preamp;
    [ObservableProperty] private PresetItem? _selected;
    [ObservableProperty] private string _presetName = "";
    [ObservableProperty] private string _parametricText = "";
    [ObservableProperty] private bool _isGraphic = true;
    [ObservableProperty] private IReadOnlyList<double> _curveDb = [];
    [ObservableProperty] private string _message = "";

    [ObservableProperty] private bool _toneEnabled;
    [ObservableProperty] private double _bass, _treble;
    [ObservableProperty] private bool _limiterEnabled = true;
    [ObservableProperty] private double _ceiling = -0.3;
    [ObservableProperty] private int _rgMode;
    [ObservableProperty] private double _rgPreamp, _rgFallback = -6;
    [ObservableProperty] private bool _preventClip = true;
    [ObservableProperty] private double _crossfadeSec;

    // Pestañas: 0 Ecualizador, 1 Knobs (balance, ensanchado, tempo, mono, volumen), 2 Reverb
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TabEq), nameof(TabKnobs), nameof(TabReverb))] private int _tab;
    public bool TabEq { get => Tab == 0; set { if (value) Tab = 0; else OnPropertyChanged(); } }
    public bool TabKnobs { get => Tab == 1; set { if (value) Tab = 1; else OnPropertyChanged(); } }
    public bool TabReverb { get => Tab == 2; set { if (value) Tab = 2; else OnPropertyChanged(); } }

    // Knobs
    [ObservableProperty] private double _balance, _expand, _tempoPct;   // -100..100, 0..100, -50..100
    [ObservableProperty] private bool _mono;
    [ObservableProperty] private double _volume = 100;                  // 0..100 (el volumen del reproductor)
    public Action<double>? VolumeSink { get; set; }                       // MainViewModel: aplica el volumen (0..1)
    private bool _syncingVolume;
    public string TempoText => TempoPct == 0 ? "1,00×" : $"{1 + TempoPct / 100:0.00}×";

    // Reverb
    [ObservableProperty] private bool _revEnabled;
    [ObservableProperty] private double _revDamp = 50, _revFilter, _revFade, _revPreDelay, _revPreMix = 50, _revSize = 50, _revMix = 25;
    [ObservableProperty] private ReverbPreset? _revPreset;
    [ObservableProperty] private string _revName = "";
    public ObservableCollection<ReverbPreset> RevPresets { get; } = [];
    private static readonly ReverbPreset[] RevBuiltins =
    [
        new("Habitación", 60, 0, 10, 0, 50, 25, 18, true), new("Estudio", 45, 0, 0, 5, 50, 40, 22, true), new("Sala", 40, 10, 0, 12, 50, 55, 28, true),
        new("Auditorio", 35, 15, 0, 25, 60, 72, 32, true), new("Catedral", 30, 25, 0, 45, 70, 92, 38, true), new("Plate", 20, 0, 15, 0, 40, 60, 30, true),
    ];

    // Salida
    public ObservableCollection<string> Devices { get; } = [];
    [ObservableProperty] private int _deviceIndex;   // 0 = predeterminado de Windows; n = dispositivo n-1
    [ObservableProperty] private bool _exclusive, _followRate, _dither = true;
    [ObservableProperty] private string _outputInfo = "", _outputMessage = "";
    public bool HasOutput => _out is not null;

    public bool CanDelete => Selected is { Preset.Source: not "builtin" };

    public SoundViewModel(IDspEngine? dsp, IOutputEngine? output, SettingsStore settings, EqPresetStore store)
    {
        _dsp = dsp; _out = output; _s = settings; _store = store;
        PurgeOldSeed();
        CatalogSize = _catalog.Count();
        RebuildGraphicBands(EqBuiltins.GraphicFreqs.Select(f => new EqBandSpec("peak", f, EqBuiltins.GraphicQ, 0)).ToList());
        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => { _saveTimer.Stop(); Persist(); });
        ReloadPresets();
        Load();
    }

    // ---- presets ----
    // Versiones anteriores sembraban 17 AutoEq de muestra en la base del usuario; ahora salen del catálogo.
    private static readonly string[] OldSeed = ["AKG K371", "AKG K701", "AKG K702", "Audio-Technica ATH-M40x", "Audio-Technica ATH-M50x", "Beyerdynamic DT 880",
        "Beyerdynamic DT 990 Pro", "Focal Clear", "HIFIMAN HE400se", "HIFIMAN Sundara (Dekoni sheepskin Earpads)", "Philips SHP9500", "Sennheiser HD 560S",
        "Sennheiser HD 600", "Sennheiser HD 650", "Sennheiser HD 800", "Sony MDR-7506", "Sony WH-1000XM4"];

    private void PurgeOldSeed()
    {
        if (!_s.GetBool("autoeq.seeded", false) || _s.GetBool("autoeq.purged", false)) return;
        foreach (var p in _store.List().Where(p => p.Source == "autoeq" && OldSeed.Contains(p.Name))) _store.Delete(p.Id);
        _s.SetBool("autoeq.purged", true);
    }

    // ---- hoja de presets: buscador + filtros + catálogo AutoEq ----
    public int CatalogSize { get; }
    public bool CatalogAvailable => _catalog.Available;
    public ObservableCollection<PresetRow> Rows { get; } = [];
    [ObservableProperty] private bool _sheetOpen;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _searchInfo = "";
    [ObservableProperty] private bool _filterUser, _filterBuiltin, _filterAutoEq, _filterGraphic, _filterParametric;
    [ObservableProperty] private PresetRow? _pickedRow;
    private string? _catalogName;   // preset de catálogo aplicado y aún sin guardar

    public string CurrentName => Selected?.Preset.Name ?? _catalogName ?? Loc.T("Ajuste personalizado");

    [RelayCommand] private void OpenSheet() { RebuildSheet(); SheetOpen = true; }
    [RelayCommand] private void CloseSheet() => SheetOpen = false;
    [RelayCommand] private void ResetFilters() { FilterUser = FilterBuiltin = FilterAutoEq = FilterGraphic = FilterParametric = false; SearchText = ""; }

    partial void OnSearchTextChanged(string value) => RebuildSheet();
    partial void OnFilterUserChanged(bool value) => RebuildSheet();
    partial void OnFilterBuiltinChanged(bool value) => RebuildSheet();
    partial void OnFilterAutoEqChanged(bool value) => RebuildSheet();
    partial void OnFilterGraphicChanged(bool value) => RebuildSheet();
    partial void OnFilterParametricChanged(bool value) => RebuildSheet();

    private static readonly float[] ThumbFreqs = Enumerable.Range(0, 48).Select(i => (float)(20 * Math.Pow(1000, i / 47.0))).ToArray();

    private static IReadOnlyList<double>? Thumb(EqPreset p)
    {
        try { return Player.EqResponse(0, ToBands(p.Bands), ThumbFreqs).Select(x => (double)x).ToArray(); }
        catch { return null; }   // sin el core (diseñador/pruebas) no hay miniatura
    }

    private void RebuildSheet()
    {
        var words = SearchText.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        bool Match(string name) => words.All(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));
        var anySrc = FilterUser || FilterBuiltin || FilterAutoEq;
        var anyKind = FilterGraphic || FilterParametric;
        bool Src(string s) => !anySrc || (s == "builtin" ? FilterBuiltin : s == "autoeq" ? FilterAutoEq : FilterUser);
        bool Kind(string k) => !anyKind || (k == "graphic" ? FilterGraphic : FilterParametric);
        var cur = Selected?.Preset;
        bool IsCur(EqPreset p) => cur is not null && cur.Name == p.Name && cur.Source == p.Source;

        var mine = new List<PresetRow>(); var builtin = new List<PresetRow>();
        foreach (var it in Presets)
        {
            var p = it.Preset;
            if (!Match(p.Name) || !Src(p.Source) || !Kind(p.Kind)) continue;
            var row = new PresetRow(p.Name, (p.Kind == "graphic" ? Loc.T("Gráfico") : Loc.T("Paramétrico")) + (p.Source switch { "autoeq" => Loc.T(" · AutoEq importado"), "user" => Loc.T(" · Mío"), _ => "" }), false, IsCur(p), Thumb(p), p, null);
            (p.Source == "builtin" ? builtin : mine).Add(row);
        }
        var cat = new List<PresetRow>();
        var info = "";
        if (_catalog.Available && Src("autoeq") && Kind("parametric"))
        {
            if (words.Length == 0) info = Loc.F("Escribí para buscar entre {0:N0} auriculares de AutoEq.", CatalogSize);
            else
            {
                var found = _catalog.Search(SearchText);
                foreach (var e in found) cat.Add(new PresetRow(e.Name, Loc.T("Paramétrico") + " · " + e.Source, false, _catalogName == e.Name && Selected is null, Thumb(e.ToPreset()), null, e));
                info = found.Count == 0 ? Loc.T("Sin resultados en AutoEq.") : found.Count >= 60 ? Loc.T("AutoEq: primeros 60; afiná la búsqueda.") : "";
            }
        }
        SearchInfo = info;
        Rows.Clear();
        void Section(string title, List<PresetRow> l) { if (l.Count == 0) return; Rows.Add(new PresetRow(title, "", true, false, null, null, null)); foreach (var r in l) Rows.Add(r); }
        Section(Loc.T("Mis presets"), mine); Section(Loc.T("Incluidos"), builtin); Section("AutoEq", cat);
    }

    partial void OnPickedRowChanged(PresetRow? value)
    {
        if (value is null || value.IsHeader) { PickedRow = null; return; }
        if (value.Entry is { } e) ApplyCatalog(e);
        else if (value.Preset is { } p) Selected = Presets.FirstOrDefault(x => x.Preset.Name == p.Name && x.Preset.Source == p.Source) ?? Selected;
        PickedRow = null;
        RebuildSheet();
    }

    private void ApplyCatalog(AutoEqEntry value)
    {
        var p = value.ToPreset();
        ApplyPreset(p);
        _loading = true; Selected = null; _loading = false;
        _catalogName = p.Name;
        OnPropertyChanged(nameof(CanDelete)); OnPropertyChanged(nameof(CurrentName));
        PresetName = p.Name;   // listo para "Guardar preset"
        EqEnabled = true;
        Message = Loc.F("Aplicado «{0}» ({1}). Guardalo con un nombre si querés conservarlo.", p.Name, value.Source);
    }

    private void ReloadPresets(string? select = null)
    {
        var keep = select ?? Selected?.Preset.Name;
        Presets.Clear();
        foreach (var p in EqBuiltins.All) Presets.Add(new PresetItem(p));
        foreach (var p in _store.List()) Presets.Add(new PresetItem(p));
        _loading = true;
        Selected = keep is null && _catalogName is not null ? null : Presets.FirstOrDefault(x => x.Preset.Name == keep) ?? Presets[0];
        _loading = false;
        OnPropertyChanged(nameof(CanDelete)); OnPropertyChanged(nameof(CurrentName));
    }

    partial void OnSelectedChanged(PresetItem? value)
    {
        if (value is not null) _catalogName = null;
        OnPropertyChanged(nameof(CanDelete)); OnPropertyChanged(nameof(CurrentName));
        if (_loading || value is null) return;
        ApplyPreset(value.Preset);
        PresetName = value.Preset.Source == "user" ? value.Preset.Name : "";
    }

    private static string FormatFreqLabel(double f) =>
        f >= 1000 ? $"{f / 1000:0.#}k" : $"{f:0}";

    private static double[] GraphicFrequenciesFor(int count)
    {
        if (count == EqBuiltins.GraphicFreqs.Length) return [.. EqBuiltins.GraphicFreqs];
        var res = new double[count];
        for (var i = 0; i < count; i++)
        {
            var raw = 31.0 * Math.Pow(16000.0 / 31.0, i / (double)(count - 1));
            res[i] = raw < 100 ? Math.Round(raw)
                : raw < 1000 ? Math.Round(raw / 5.0) * 5.0
                : Math.Round(raw / 100.0) * 100.0;
        }
        res[0] = 31;
        res[^1] = 16000;
        return res;
    }

    private static double GraphicQFor(int count)
    {
        if (count == EqBuiltins.GraphicFreqs.Length) return EqBuiltins.GraphicQ;
        var oct = Math.Log2(16000.0 / 31.0) / Math.Max(1, count - 1);
        var pow = Math.Pow(2, oct);
        return Math.Clamp(Math.Sqrt(pow) / Math.Max(0.1, pow - 1), 0.55, 3.5);
    }

    private static double SampleGainAt(IReadOnlyList<EqBandSpec> src, double freq)
    {
        if (src.Count == 0) return 0;
        if (src.Count == 1) return src[0].Gain;
        var lf = Math.Log10(Math.Max(1, freq));
        var ordered = src.OrderBy(b => b.Freq).ToList();
        if (lf <= Math.Log10(Math.Max(1, ordered[0].Freq))) return ordered[0].Gain;
        if (lf >= Math.Log10(Math.Max(1, ordered[^1].Freq))) return ordered[^1].Gain;
        for (var i = 0; i < ordered.Count - 1; i++)
        {
            var a = Math.Log10(Math.Max(1, ordered[i].Freq));
            var b = Math.Log10(Math.Max(1, ordered[i + 1].Freq));
            if (lf >= a && lf <= b && b > a)
            {
                var t = (lf - a) / (b - a);
                return Math.Round(ordered[i].Gain + (ordered[i + 1].Gain - ordered[i].Gain) * t, 1);
            }
        }
        return 0;
    }

    private void RebuildGraphicBands(IReadOnlyList<EqBandSpec> specs)
    {
        var prevLoading = _loading;
        _loading = true;
        Graphic.Clear();
        foreach (var b in specs)
            Graphic.Add(new BandVm(this, b.Freq, b.Q, FormatFreqLabel(b.Freq)) { Gain = b.Gain, Dim = !EqEnabled });
        _loading = prevLoading;
        OnPropertyChanged(nameof(CanAddGraphicBand));
        OnPropertyChanged(nameof(CanRemoveGraphicBand));
    }

    private void SetGraphicBandCount(int count)
    {
        var n = Math.Clamp(count, MinGraphicBands, MaxGraphicBands);
        if (n == Graphic.Count) return;
        var freqs = GraphicFrequenciesFor(n);
        var q = GraphicQFor(n);
        var current = _bands.Count > 0 ? _bands : Graphic.Select(g => new EqBandSpec("peak", g.Freq, g.Q, g.Gain)).ToList();
        var next = freqs.Select(f => new EqBandSpec("peak", f, q, SampleGainAt(current, f))).ToList();
        _kind = "graphic";
        IsGraphic = true;
        ParametricText = "";
        _bands = next;
        RebuildGraphicBands(next);
        Changed();
    }

    [RelayCommand] private void AddGraphicBand() => SetGraphicBandCount(Graphic.Count + 1);
    [RelayCommand] private void RemoveGraphicBand() => SetGraphicBandCount(Graphic.Count - 1);

    private void ApplyPreset(EqPreset p)
    {
        _loading = true;
        _bands = p.Bands.ToList();
        _kind = p.Kind;
        Preamp = p.PreampDb;
        IsGraphic = p.Kind == "graphic" && p.Bands.Count is >= MinGraphicBands and <= MaxGraphicBands;
        if (IsGraphic) RebuildGraphicBands(_bands);
        ParametricText = IsGraphic ? "" : DescribeBands(_bands);
        _loading = false;
        Changed();
    }

    private static string DescribeBands(IEnumerable<EqBandSpec> bands)
    {
        var sb = new StringBuilder();
        var i = 1;
        foreach (var b in bands)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{i++,2}.  {(b.Type switch { "lowshelf" => Loc.T("Shelf grave"), "highshelf" => Loc.T("Shelf agudo"), _ => Loc.T("Pico") }),-12} {b.Freq,7:0} Hz   {b.Gain,+6:0.0;-0.0} dB   Q {b.Q:0.00}"));
        return sb.ToString().TrimEnd();
    }

    public void OnGraphicEdited()
    {
        if (_loading) return;
        _kind = "graphic"; IsGraphic = true; ParametricText = "";
        _bands = Graphic.Select(g => new EqBandSpec("peak", g.Freq, g.Q, Math.Round(g.Gain, 1))).ToList();
        Changed();
    }

    [RelayCommand]
    private void SavePreset()
    {
        var name = PresetName.Trim();
        if (name.Length == 0) { Message = Loc.T("Escribí un nombre para el preset."); return; }
        if (EqBuiltins.All.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) { Message = Loc.T("Ese nombre es de un preset incluido; usá otro."); return; }
        _store.Save(new EqPreset(0, name, "user", _kind, Preamp, _bands));
        ReloadPresets(name); Message = Loc.F("Guardado «{0}».", name);
    }

    [RelayCommand]
    private void DeletePreset()
    {
        if (Selected is not { Preset: { Source: not "builtin" } p }) return;
        _store.Delete(p.Id);
        ReloadPresets("Plano"); ApplyPreset(Selected!.Preset); Message = Loc.F("Eliminado «{0}».", p.Name);
    }

    public void ImportAutoEq(string path)
    {
        try
        {
            var p = AutoEq.Parse(Path.GetFileNameWithoutExtension(path).Replace(" ParametricEQ", ""), File.ReadAllText(path));
            if (p is null) { Message = Loc.T("El archivo no tiene filtros reconocibles (se espera un ParametricEQ.txt de AutoEq)."); return; }
            _store.Save(p);
            ReloadPresets(p.Name); ApplyPreset(Selected!.Preset);
            Message = Loc.F("Importado «{0}» con {1} filtros.", p.Name, p.Bands.Count);
        }
        catch (Exception ex) { Message = Loc.T("No se pudo importar: ") + ex.Message; }
    }

    // ---- cambios de parámetros ----
    partial void OnEqEnabledChanged(bool value) { foreach (var g in Graphic) g.Dim = !value; Changed(); }
    partial void OnPreampChanged(double value) => Changed();
    partial void OnToneEnabledChanged(bool value) => ApplyTone();
    partial void OnBassChanged(double value) => ApplyTone();
    partial void OnTrebleChanged(double value) => ApplyTone();
    partial void OnBalanceChanged(double value) => ApplySpace();
    partial void OnExpandChanged(double value) => ApplySpace();
    partial void OnMonoChanged(bool value) => ApplySpace();
    partial void OnTempoPctChanged(double value) { OnPropertyChanged(nameof(TempoText)); ApplyTempo(); }
    partial void OnVolumeChanged(double value) { if (!_syncingVolume) VolumeSink?.Invoke(value / 100); }
    partial void OnRevEnabledChanged(bool value) => ApplyReverb();
    partial void OnRevDampChanged(double value) => ApplyReverb();
    partial void OnRevFilterChanged(double value) => ApplyReverb();
    partial void OnRevFadeChanged(double value) => ApplyReverb();
    partial void OnRevPreDelayChanged(double value) => ApplyReverb();
    partial void OnRevPreMixChanged(double value) => ApplyReverb();
    partial void OnRevSizeChanged(double value) => ApplyReverb();
    partial void OnRevMixChanged(double value) => ApplyReverb();
    partial void OnRevPresetChanged(ReverbPreset? value)
    {
        if (_loading || value is null) return;
        _loading = true;
        (RevDamp, RevFilter, RevFade, RevPreDelay, RevPreMix, RevSize, RevMix) = (value.Damp, value.Filter, value.Fade, value.PreDelay, value.PreMix, value.Size, value.Mix);
        _loading = false;
        RevName = value.BuiltIn ? "" : value.Name;
        ApplyReverb();
    }
    partial void OnLimiterEnabledChanged(bool value) => ApplyLimiter();
    partial void OnCeilingChanged(double value) => ApplyLimiter();
    partial void OnRgModeChanged(int value) => ApplyRg();
    partial void OnRgPreampChanged(double value) => ApplyRg();
    partial void OnRgFallbackChanged(double value) => ApplyRg();
    partial void OnPreventClipChanged(bool value) => ApplyRg();
    partial void OnDeviceIndexChanged(int value) => ApplyOutput();
    partial void OnExclusiveChanged(bool value) => ApplyOutput();
    partial void OnFollowRateChanged(bool value) => ApplyOutput();
    partial void OnDitherChanged(bool value) => ApplyOutput();
    partial void OnCrossfadeSecChanged(double value) { if (!_loading) { _dsp?.SetCrossfade((int)(value * 1000)); Dirty(); } }

    private void Changed()
    {
        if (_loading) return;
        ApplyEq();
        RedrawCurve();
        Dirty();
    }

    private void ApplyEq() => _dsp?.SetEq(EqEnabled, (float)Preamp, ToBands());
    private void ApplyTone() { if (_loading) return; _dsp?.SetTone(ToneEnabled, (float)Bass, (float)Treble); Dirty(); }
    private void ApplySpace() { if (_loading) return; _dsp?.SetSpace((float)(Balance / 100), (float)(Expand / 100), Mono); Dirty(); }
    private void ApplyTempo() { if (_loading) return; _dsp?.SetTempo((float)(1 + TempoPct / 100)); Dirty(); }
    private void ApplyReverb()
    {
        if (_loading) return;
        _dsp?.SetReverb(RevEnabled, new ReverbSettings((float)(RevDamp / 100), (float)(RevFilter / 100), (float)(RevFade / 100), (float)RevPreDelay, (float)(RevPreMix / 100), (float)(RevSize / 100), (float)(RevMix / 100)));
        Dirty();
    }

    /// <summary>El volumen cambió fuera de esta pantalla (barra inferior): refleja sin devolverlo.</summary>
    public void PullVolume(double v) { _syncingVolume = true; Volume = Math.Round(v * 100); _syncingVolume = false; }

    [RelayCommand] private void TempoStep(string delta) => TempoPct = Math.Clamp(TempoPct + double.Parse(delta, CultureInfo.InvariantCulture), -50, 100);
    [RelayCommand] private void ResetKnobs() { Balance = 0; Expand = 0; TempoPct = 0; Mono = false; }
    [RelayCommand]
    private void ResetReverb()
    {
        _loading = true; (RevDamp, RevFilter, RevFade, RevPreDelay, RevPreMix, RevSize, RevMix) = (50, 0, 0, 0, 50, 50, 25); RevPreset = null; _loading = false;
        RevName = ""; ApplyReverb();
    }
    [RelayCommand]
    private void SaveReverb()
    {
        var name = RevName.Trim();
        if (name.Length == 0 || RevBuiltins.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) { Message = Loc.T("Poné un nombre propio para el preset de reverb."); return; }
        var p = new ReverbPreset(name, RevDamp, RevFilter, RevFade, RevPreDelay, RevPreMix, RevSize, RevMix);
        var i = RevPresets.ToList().FindIndex(x => !x.BuiltIn && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) RevPresets[i] = p; else RevPresets.Add(p);
        _loading = true; RevPreset = p; _loading = false;
        Message = Loc.F("Guardado el reverb «{0}».", name); Dirty();
    }

    private void ApplyLimiter() { if (_loading) return; _dsp?.SetLimiter(LimiterEnabled, (float)Ceiling); Dirty(); }
    private void ApplyRg() { if (_loading) return; _dsp?.SetReplayGain((ReplayGainMode)RgMode, (float)RgPreamp, (float)RgFallback, PreventClip); Dirty(); }
    private void ApplyOutput()
    {
        if (_loading || _out is null || DeviceIndex < 0) return;
        try { OutputMessage = _out.SetOutput(DeviceIndex - 1, Exclusive, FollowRate, Dither) ?? ""; }
        catch (PowerBayException ex) { OutputMessage = ex.Message; }
        RefreshOutput();
        Dirty();
    }

    /// <summary>Muestra la tasa y profundidad con que está abierto el dispositivo (la tasa cambia sola con "seguir archivo").</summary>
    public void RefreshOutput()
    {
        if (_out is null) return;
        var s = _out.Output;
        OutputInfo = s.SampleRate > 0 ? $"{s.SampleRate / 1000.0:0.###} kHz · {(s.Bits == 32 && !s.Exclusive ? "32 bit float" : $"{s.Bits} bit")} · {(s.Exclusive ? Loc.T("WASAPI exclusivo") : Loc.T("WASAPI compartido"))}" : "";
    }

    private void LoadOutput()
    {
        if (_out is null) return;
        _loading = true;
        Devices.Clear(); Devices.Add(Loc.T("Predeterminado de Windows"));
        foreach (var d in _out.Devices()) Devices.Add(d);
        var saved = _s.Get("out.device");
        DeviceIndex = saved is null ? 0 : Math.Max(0, Devices.IndexOf(saved));
        Exclusive = _s.GetBool("out.exclusive", false); FollowRate = _s.GetBool("out.follow", false); Dither = _s.GetBool("out.dither", true);
        _loading = false;
        if (Exclusive || FollowRate || DeviceIndex > 0 || !Dither) ApplyOutput(); else RefreshOutput();
    }

    private void Dirty() { _saveTimer.Stop(); _saveTimer.Start(); }

    private List<EqBand> ToBands() => ToBands(_bands);

    private static List<EqBand> ToBands(IEnumerable<EqBandSpec> bands) => bands.Select(b => new EqBand(b.Type switch { "lowshelf" => BandType.LowShelf, "highshelf" => BandType.HighShelf, _ => BandType.Peak },
        (float)b.Freq, (float)b.Q, (float)b.Gain)).ToList();

    private void RedrawCurve()
    {
        const int N = 160;
        var f = new float[N];
        for (var i = 0; i < N; i++) f[i] = (float)(20 * Math.Pow(1000, i / (double)(N - 1)));   // 20 Hz .. 20 kHz, logarítmico
        try { CurveDb = Player.EqResponse((float)Preamp, ToBands(), f).Select(x => (double)x).ToArray(); }
        catch { /* sin core: sin curva */ }
    }

    // ---- persistencia ----
    private void Load()
    {
        _loading = true;
        EqEnabled = _s.GetBool("eq.enabled", false);
        var name = _s.Get("eq.preset");
        var saved = _s.Get("eq.bands");
        ToneEnabled = _s.GetBool("tone.enabled", false); Bass = _s.GetDouble("tone.bass", 0); Treble = _s.GetDouble("tone.treble", 0);
        LimiterEnabled = _s.GetBool("limiter.enabled", true); Ceiling = _s.GetDouble("limiter.ceiling", -0.3);
        RgMode = (int)_s.GetDouble("rg.mode", 0); RgPreamp = _s.GetDouble("rg.preamp", 0); RgFallback = _s.GetDouble("rg.fallback", -6);
        PreventClip = _s.GetBool("rg.clip", true);
        CrossfadeSec = _s.GetDouble("xfade.sec", 0);
        Balance = _s.GetDouble("space.balance", 0); Expand = _s.GetDouble("space.expand", 0); Mono = _s.GetBool("space.mono", false);
        TempoPct = _s.GetDouble("tempo.pct", 0);
        RevEnabled = _s.GetBool("rev.enabled", false);
        (RevDamp, RevFilter, RevFade, RevPreDelay, RevPreMix, RevSize, RevMix) = (_s.GetDouble("rev.damp", 50), _s.GetDouble("rev.filter", 0), _s.GetDouble("rev.fade", 0),
            _s.GetDouble("rev.pre", 0), _s.GetDouble("rev.premix", 50), _s.GetDouble("rev.size", 50), _s.GetDouble("rev.mix", 25));
        RevPresets.Clear();
        foreach (var b in RevBuiltins) RevPresets.Add(b);
        try { foreach (var u in JsonSerializer.Deserialize<List<ReverbPreset>>(_s.Get("rev.presets") ?? "[]", Json) ?? []) RevPresets.Add(u with { BuiltIn = false }); } catch { /* lista dañada: solo los incluidos */ }
        RevPreset = RevPresets.FirstOrDefault(x => x.Name == _s.Get("rev.preset"));
        _loading = false;

        if (saved is not null)
        {
            try
            {
                _bands = JsonSerializer.Deserialize<List<EqBandSpec>>(saved, Json) ?? [];
                _kind = _s.Get("eq.kind") ?? "graphic";
                _loading = true;
                Preamp = _s.GetDouble("eq.preamp", 0);
                IsGraphic = _kind == "graphic" && _bands.Count is >= MinGraphicBands and <= MaxGraphicBands;
                if (IsGraphic) RebuildGraphicBands(_bands);
                ParametricText = IsGraphic ? "" : DescribeBands(_bands);
                _loading = true;
                Selected = Presets.FirstOrDefault(x => x.Preset.Name == name);
                _loading = false;
            }
            catch { ApplyPreset(EqBuiltins.All[0]); }
        }
        else ApplyPreset(EqBuiltins.All[0]);
        _loading = false;
        foreach (var g in Graphic) g.Dim = !EqEnabled;
        ApplyEq(); ApplyTone(); ApplyLimiter(); ApplyRg(); ApplySpace(); ApplyTempo(); ApplyReverb();
        _dsp?.SetCrossfade((int)(CrossfadeSec * 1000));
        LoadOutput();
        RedrawCurve();
        _saveTimer.Stop();
    }

    public void Persist()
    {
        try
        {
            _s.SetBool("eq.enabled", EqEnabled); _s.SetDouble("eq.preamp", Preamp); _s.Set("eq.kind", _kind);
            _s.Set("eq.bands", JsonSerializer.Serialize(_bands, Json)); _s.Set("eq.preset", Selected?.Preset.Name ?? "");
            _s.SetBool("tone.enabled", ToneEnabled); _s.SetDouble("tone.bass", Bass); _s.SetDouble("tone.treble", Treble);
            _s.SetBool("limiter.enabled", LimiterEnabled); _s.SetDouble("limiter.ceiling", Ceiling);
            _s.SetDouble("rg.mode", RgMode); _s.SetDouble("rg.preamp", RgPreamp); _s.SetDouble("rg.fallback", RgFallback); _s.SetBool("rg.clip", PreventClip);
            _s.SetDouble("xfade.sec", CrossfadeSec);
            _s.SetDouble("space.balance", Balance); _s.SetDouble("space.expand", Expand); _s.SetBool("space.mono", Mono); _s.SetDouble("tempo.pct", TempoPct);
            _s.SetBool("rev.enabled", RevEnabled); _s.SetDouble("rev.damp", RevDamp); _s.SetDouble("rev.filter", RevFilter); _s.SetDouble("rev.fade", RevFade);
            _s.SetDouble("rev.pre", RevPreDelay); _s.SetDouble("rev.premix", RevPreMix); _s.SetDouble("rev.size", RevSize); _s.SetDouble("rev.mix", RevMix);
            _s.Set("rev.preset", RevPreset?.Name ?? ""); _s.Set("rev.presets", JsonSerializer.Serialize(RevPresets.Where(x => !x.BuiltIn).ToList(), Json));
            _s.Set("out.device", DeviceIndex > 0 && DeviceIndex < Devices.Count ? Devices[DeviceIndex] : "");
            _s.SetBool("out.exclusive", Exclusive); _s.SetBool("out.follow", FollowRate); _s.SetBool("out.dither", Dither);
        }
        catch { /* no bloquea la UI por un fallo al guardar */ }
    }
}
