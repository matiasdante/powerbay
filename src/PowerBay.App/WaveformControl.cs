using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace PowerBay.App;

/// <summary>
/// Forma de onda de la pista como barras redondeadas (picos 0..1); la parte reproducida va en blanco.
/// También es la barra de búsqueda: clic o arrastre llaman a <see cref="Scrub"/> y, al soltar, a <see cref="Commit"/> (fracción 0..1).
/// Expone <see cref="HoverChanged"/> para mostrar el tooltip de tiempo sobre el puntero o durante el arrastre.
/// </summary>
public sealed class WaveformControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> PeaksProperty = AvaloniaProperty.Register<WaveformControl, IReadOnlyList<double>?>(nameof(Peaks));
    public static readonly StyledProperty<double> ProgressProperty = AvaloniaProperty.Register<WaveformControl, double>(nameof(Progress));
    private const double Pitch = 5.5, BarW = 2.8;
    private IBrush _done = Brushes.White;
    private IBrush _hoverFill = new SolidColorBrush(Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF));
    private IBrush _todo = new SolidColorBrush(Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
    private IBrush _cursor = Brushes.White;
    private IBrush _focus = Brushes.White;
    private bool _drag;
    private double _dragFrac;
    private double? _hoverFrac;
    private bool _kbd;

    private void RebuildBrushes()
    {
        _done = ThemeService.Brush("PowerBayAccent");
        _cursor = _done;
        _focus = _done;
        _todo = ThemeService.Brush("PowerBayWaveTodo");
        _hoverFill = ThemeService.Brush("PowerBayWaveHover");
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeService.Changed += RebuildBrushes;
        RebuildBrushes();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ThemeService.Changed -= RebuildBrushes;
        base.OnDetachedFromVisualTree(e);
    }

    static WaveformControl() => AffectsRender<WaveformControl>(PeaksProperty, ProgressProperty);

    public IReadOnlyList<double>? Peaks { get => GetValue(PeaksProperty); set => SetValue(PeaksProperty, value); }
    public double Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public event Action<double>? Scrub;
    public event Action<double>? Commit;
    /// <summary>Se dispara si se pierde la captura del puntero durante el arrastre para no dejar el seek trabado.</summary>
    public event Action? ScrubCancelled;
    /// <summary>Notifica fracción bajo el puntero (o null al salir), posición X y ancho total para ubicar el tooltip de tiempo.</summary>
    public event Action<double?, double, double>? HoverChanged;
    /// <summary>Flechas izquierda/derecha: segundos a saltar (alternativa por teclado al arrastre).</summary>
    public event Action<int>? Nudge;

    public WaveformControl()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = true;
        AutomationProperties.SetName(this, Loc.T("Posición de reproducción"));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Home) { Commit?.Invoke(0); _kbd = true; e.Handled = true; InvalidateVisual(); return; }
        if (e.Key == Key.End) { Commit?.Invoke(1); _kbd = true; e.Handled = true; InvalidateVisual(); return; }
        var s = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 30 : 5;
        if (e.Key == Key.Left) Nudge?.Invoke(-s); else if (e.Key == Key.Right) Nudge?.Invoke(s); else return;
        _kbd = true; e.Handled = true; InvalidateVisual();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _kbd = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional; InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _kbd = false; InvalidateVisual(); }

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        if (w <= 0 || h <= 0) return;
        ctx.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));   // área clicable también entre las barras
        if (_kbd) ctx.DrawRectangle(null, new Pen(_focus, 2), new RoundedRect(new Rect(1, 1, w - 2, h - 2), 8));
        var n = Math.Max(1, (int)(w / Pitch));
        var pk = Peaks;
        var played = _drag ? _dragFrac : Math.Clamp(Progress, 0, 1);
        var usableH = Math.Max(BarW, h - 8);

        // Promedio por cubo + contraste por percentiles (p15..p98 de barras no silenciosas) para revelar picos y valles incluso en masters muy comprimidos.
        var vals = new double[n];
        var nonSilent = new List<double>(n);
        if (pk is { Count: > 0 })
        {
            for (var i = 0; i < n; i++)
            {
                int a = i * pk.Count / n, b = Math.Max(a + 1, (i + 1) * pk.Count / n);
                double sum = 0;
                int cnt = 0;
                for (var k = a; k < b && k < pk.Count; k++) { sum += Math.Clamp(pk[k], 0, 1); cnt++; }
                var avg = cnt > 0 ? sum / cnt : 0.04;
                vals[i] = avg;
                if (avg > 0.04) nonSilent.Add(avg);
            }
        }
        else
        {
            for (var i = 0; i < n; i++)
                vals[i] = 0.20 + 0.14 * Math.Sin(i * 0.42) * Math.Cos(i * 0.17);
        }

        double pLow = 0.05, pHigh = 1.0;
        if (nonSilent.Count >= 4)
        {
            nonSilent.Sort();
            pLow = nonSilent[(int)(nonSilent.Count * 0.15)];
            pHigh = nonSilent[Math.Min(nonSilent.Count - 1, (int)(nonSilent.Count * 0.98))];
            if (pHigh - pLow < 0.02) { pLow = Math.Max(0, pHigh - 0.15); }
        }
        var pSpan = Math.Max(0.02, pHigh - pLow);

        for (var i = 0; i < n; i++)
        {
            double shaped;
            if (pk is { Count: > 0 })
            {
                if (vals[i] <= pLow)
                    shaped = 0.10 + 0.16 * (pLow > 0.001 ? Math.Clamp(vals[i] / pLow, 0, 1) : 0);
                else
                {
                    var norm = Math.Clamp((vals[i] - pLow) / pSpan, 0, 1);
                    shaped = 0.26 + 0.74 * Math.Pow(norm, 1.6);
                }
            }
            else
            {
                shaped = vals[i];
            }
            var bh = Math.Max(BarW * 1.4, shaped * usableH);
            var x = i * Pitch + (Pitch - BarW) / 2;
            var barFrac = (i + 0.5) / n;
            var brush = barFrac <= played
                ? _done
                : (_hoverFrac is { } hf && barFrac <= hf ? _hoverFill : _todo);
            ctx.DrawRectangle(brush, null, new RoundedRect(new Rect(x, (h - bh) / 2, BarW, bh), BarW / 2));
        }

        // Cabezal vertical principal sobre la posición reproducida (un poco más alto que las barras).
        if (played > 0.001 || _drag)
        {
            var px = Math.Clamp(played * w, 1.5, Math.Max(1.5, w - 1.5));
            ctx.DrawRectangle(_done, null, new RoundedRect(new Rect(px - 1.1, 1, 2.2, Math.Max(4, h - 2)), 1.1));
        }

        if (_hoverFrac is { } cursorFrac)
        {
            var cx = Math.Clamp(cursorFrac * w, 1, Math.Max(1, w - 1));
            ctx.DrawRectangle(_hoverFill, null, new RoundedRect(new Rect(cx - 0.75, 3, 1.5, Math.Max(2, h - 6)), 0.75));
        }
    }

    private double Frac(PointerEventArgs e) => Math.Clamp(e.GetPosition(this).X / Math.Max(1, Bounds.Width), 0, 1);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _drag = true; e.Pointer.Capture(this);
        _dragFrac = Frac(e);
        _hoverFrac = _dragFrac;
        Scrub?.Invoke(_dragFrac);
        HoverChanged?.Invoke(_dragFrac, _dragFrac * Bounds.Width, Bounds.Width);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var f = Frac(e);
        _hoverFrac = f;
        HoverChanged?.Invoke(f, f * Bounds.Width, Bounds.Width);
        if (_drag)
        {
            _dragFrac = f;
            Scrub?.Invoke(_dragFrac);
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_drag) return;
        _drag = false; e.Pointer.Capture(null);
        var f = Frac(e);
        Commit?.Invoke(f);
        var pos = e.GetPosition(this);
        if (pos.X < 0 || pos.X > Bounds.Width || pos.Y < 0 || pos.Y > Bounds.Height)
        {
            _hoverFrac = null;
            HoverChanged?.Invoke(null, 0, Bounds.Width);
        }
        else
        {
            _hoverFrac = f;
            HoverChanged?.Invoke(f, f * Bounds.Width, Bounds.Width);
        }
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drag) return;
        _hoverFrac = null;
        HoverChanged?.Invoke(null, 0, Bounds.Width);
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_drag) return;
        _drag = false;
        _hoverFrac = null;
        HoverChanged?.Invoke(null, 0, Bounds.Width);
        ScrubCancelled?.Invoke();
        InvalidateVisual();
    }
}
