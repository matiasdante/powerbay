using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace PowerBay.App;

/// <summary>Color por valor: tono = 120° − 8°·dB, saturación y brillo al máximo (verde en 0, rojo en +15, azul en −15).</summary>
public static class EqColor
{
    public static Color For(double db, double alpha = 1)
    {
        var h = Math.Clamp(120 - 8 * db, 0, 240);
        return new HsvColor(alpha, h, 1, 1).ToRgb();
    }
}

/// <summary>Curva de respuesta: cada tramo toma el color de su propio valor en dB. Compact = miniatura sin fondo.</summary>
public sealed class EqCurve : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> DbProperty = AvaloniaProperty.Register<EqCurve, IReadOnlyList<double>?>(nameof(Db));
    public static readonly StyledProperty<bool> CompactProperty = AvaloniaProperty.Register<EqCurve, bool>(nameof(Compact));
    public static readonly StyledProperty<bool> DimmedProperty = AvaloniaProperty.Register<EqCurve, bool>(nameof(Dimmed));
    public const double Range = 15;

    static EqCurve() => AffectsRender<EqCurve>(DbProperty, CompactProperty, DimmedProperty);

    public IReadOnlyList<double>? Db { get => GetValue(DbProperty); set => SetValue(DbProperty, value); }
    public bool Compact { get => GetValue(CompactProperty); set => SetValue(CompactProperty, value); }
    public bool Dimmed { get => GetValue(DimmedProperty); set => SetValue(DimmedProperty, value); }

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        if (!Compact) ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22)), null, new RoundedRect(new Rect(0, 0, w, h), 16));
        var pad = Compact ? 3 : 12;
        var mid = h / 2;
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(Compact ? (byte)0x50 : (byte)0x90, 0x80, 0x80, 0x80)), 1), new Point(Compact ? 0 : 6, mid), new Point(Compact ? w : w - 6, mid));
        if (Db is not { Count: > 1 } db) return;
        double X(int i) => (Compact ? 0 : 6) + i / (double)(db.Count - 1) * (w - (Compact ? 0 : 12));
        double Y(double v) => mid - Math.Clamp(v, -Range, Range) / Range * (mid - pad);
        var th = Compact ? 2.0 : 3.0;
        var a = Dimmed ? 0.4 : 1;
        for (var i = 0; i < db.Count - 1; i++)
            ctx.DrawLine(new Pen(new SolidColorBrush(EqColor.For((db[i] + db[i + 1]) / 2, a)), th, lineCap: PenLineCap.Round), new Point(X(i), Y(db[i])), new Point(X(i + 1), Y(db[i + 1])));
    }
}

/// <summary>Fader vertical del ecualizador: carril fino, relleno con brillo desde el pulgar hasta el fondo (color según el valor) y pulgar en píldora.</summary>
public sealed class EqFader : Control
{
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<EqFader, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay, coerce: (o, v) => ((EqFader)o).Clamp(v));
    public static readonly StyledProperty<double> MinimumProperty = AvaloniaProperty.Register<EqFader, double>(nameof(Minimum), -12);
    public static readonly StyledProperty<double> MaximumProperty = AvaloniaProperty.Register<EqFader, double>(nameof(Maximum), 12);
    public static readonly StyledProperty<bool> DimmedProperty = AvaloniaProperty.Register<EqFader, bool>(nameof(Dimmed));
    public static readonly StyledProperty<bool> ColoredProperty = AvaloniaProperty.Register<EqFader, bool>(nameof(Colored), true);
    private bool _drag;

    static EqFader() => AffectsRender<EqFader>(ValueProperty, MinimumProperty, MaximumProperty, DimmedProperty, ColoredProperty);

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    /// <summary>EQ apagado: el relleno se apaga.</summary>
    public bool Dimmed { get => GetValue(DimmedProperty); set => SetValue(DimmedProperty, value); }
    /// <summary>false para el preamp (sin relleno de color).</summary>
    public bool Colored { get => GetValue(ColoredProperty); set => SetValue(ColoredProperty, value); }

    public EqFader() { Cursor = new Cursor(StandardCursorType.Hand); Focusable = true; }

    private double Clamp(double v) => Math.Clamp(Math.Round(v * 10) / 10, Minimum, Maximum);

    private const double ThumbH = 60, MaxThumbW = 36, MinThumbW = 18, Pad = 20;
    private double TravelTop => Pad + ThumbH / 2;
    private double TravelBottom => Bounds.Height - Pad - ThumbH / 2;
    private double YOf(double v) => TravelBottom - (v - Minimum) / (Maximum - Minimum) * (TravelBottom - TravelTop);
    private double ValueAt(double y) => Minimum + (TravelBottom - Math.Clamp(y, TravelTop, TravelBottom)) / (TravelBottom - TravelTop) * (Maximum - Minimum);

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width;
        var cx = w / 2;
        var thumbW = Math.Clamp(w - 8, MinThumbW, MaxThumbW);
        var thumbR = thumbW / 2;
        var tickOuter = Math.Clamp(thumbW * 0.58, 9, 16);
        var tickInner = Math.Max(4, tickOuter - 5);

        var track = new Pen(new SolidColorBrush(Color.FromRgb(0x5C, 0x5C, 0x5C)), 3.0, lineCap: PenLineCap.Round);
        ctx.DrawLine(track, new Point(cx, Pad), new Point(cx, Bounds.Height - Pad));
        var tick = new Pen(new SolidColorBrush(Color.FromRgb(0x6A, 0x6A, 0x6A)), 1.5);
        foreach (var y in Colored ? new[] { Pad, YOf(0), Bounds.Height - Pad } : new[] { Pad, Bounds.Height - Pad })
        {
            ctx.DrawLine(tick, new Point(cx - tickOuter, y), new Point(cx - tickInner, y));
            ctx.DrawLine(tick, new Point(cx + tickInner, y), new Point(cx + tickOuter, y));
        }
        var yv = YOf(Value);
        var yEnd = Bounds.Height - Pad;
        if (Colored && !Dimmed && yEnd - yv > 0.5)
        {
            // relleno desde el pulgar hasta el fondo; en el mínimo no hay relleno
            var col = EqColor.For(Value);
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x1E, col.R, col.G, col.B)), Math.Min(16, thumbW * 0.50), lineCap: PenLineCap.Round), new Point(cx, yv), new Point(cx, yEnd));
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x40, col.R, col.G, col.B)), Math.Min(9, thumbW * 0.28), lineCap: PenLineCap.Round), new Point(cx, yv), new Point(cx, yEnd));
            ctx.DrawLine(new Pen(new SolidColorBrush(col), 4.0, lineCap: PenLineCap.Round), new Point(cx, yv), new Point(cx, yEnd));
        }
        var thumb = new Rect(cx - thumbW / 2, yv - ThumbH / 2, thumbW, ThumbH);
        ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)), new Pen(new SolidColorBrush(Color.FromRgb(0x6A, 0x6A, 0x6A)), 1.5), new RoundedRect(thumb, thumbR));
        var dashHalf = Math.Max(3, thumbW * 0.22);
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)), 3.0, lineCap: PenLineCap.Round), new Point(cx - dashHalf, yv), new Point(cx + dashHalf, yv));
        if (_kbd) ctx.DrawRectangle(null, new Pen(Brushes.White, 2), new RoundedRect(thumb.Inflate(2), thumbR + 2));   // foco por teclado
    }

    private bool _kbd;
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 2.0 : 0.5;
        switch (e.Key)
        {
            case Key.Up or Key.Right: Value += step; break;
            case Key.Down or Key.Left: Value -= step; break;
            case Key.Home: Value = 0; break;
            default: return;
        }
        _kbd = true; e.Handled = true; InvalidateVisual();
    }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _kbd = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional; InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _kbd = false; InvalidateVisual(); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { Value = 0; return; }   // doble clic: volver a cero
        _drag = true; e.Pointer.Capture(this);
        Value = ValueAt(e.GetPosition(this).Y);
    }

    protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (_drag) Value = ValueAt(e.GetPosition(this).Y); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); if (_drag) { _drag = false; e.Pointer.Capture(null); } }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); Value += e.Delta.Y > 0 ? 0.5 : -0.5; e.Handled = true; }
}

public enum KnobArc { None, FromMin, FromCenter }

/// <summary>Perilla redonda con una muesca; se arrastra en vertical (o con la rueda). Doble clic: valor neutro.</summary>
public sealed class Knob : Control
{
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<Knob, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay, coerce: (o, v) => ((Knob)o).Clamp(v));
    public static readonly StyledProperty<double> MinimumProperty = AvaloniaProperty.Register<Knob, double>(nameof(Minimum), -12);
    public static readonly StyledProperty<double> MaximumProperty = AvaloniaProperty.Register<Knob, double>(nameof(Maximum), 12);
    public static readonly StyledProperty<KnobArc> ArcProperty = AvaloniaProperty.Register<Knob, KnobArc>(nameof(Arc), KnobArc.None);
    public static readonly StyledProperty<Color?> ArcColorProperty = AvaloniaProperty.Register<Knob, Color?>(nameof(ArcColor));
    public static readonly StyledProperty<bool> DimmedProperty = AvaloniaProperty.Register<Knob, bool>(nameof(Dimmed));
    public static readonly StyledProperty<double> NeutralProperty = AvaloniaProperty.Register<Knob, double>(nameof(Neutral), double.NaN);
    public static readonly StyledProperty<double> ColorScaleProperty = AvaloniaProperty.Register<Knob, double>(nameof(ColorScale), 1);
    private bool _drag; private double _y0, _v0;

    static Knob() => AffectsRender<Knob>(ValueProperty, MinimumProperty, MaximumProperty, ArcProperty, ArcColorProperty, DimmedProperty, NeutralProperty, ColorScaleProperty);

    /// <summary>Valor "de fábrica": doble clic, Inicio y origen del arco centrado. NaN = el punto medio.</summary>
    public double Neutral { get => GetValue(NeutralProperty); set => SetValue(NeutralProperty, value); }
    /// <summary>Con color por valor: dB equivalentes por unidad de Value (1 si Value ya son dB; 0,15 para un 0..100 %).</summary>
    public double ColorScale { get => GetValue(ColorScaleProperty); set => SetValue(ColorScaleProperty, value); }
    private double Home => double.IsNaN(Neutral) ? (Minimum + Maximum) / 2 : Neutral;

    /// <summary>Arco de valor alrededor de la perilla: desde el mínimo o desde el centro (None = sin arco).</summary>
    public KnobArc Arc { get => GetValue(ArcProperty); set => SetValue(ArcProperty, value); }
    /// <summary>Color fijo del arco; null = color por valor en dB (como los faders).</summary>
    public Color? ArcColor { get => GetValue(ArcColorProperty); set => SetValue(ArcColorProperty, value); }
    public bool Dimmed { get => GetValue(DimmedProperty); set => SetValue(DimmedProperty, value); }

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public Knob() { Cursor = new Cursor(StandardCursorType.SizeNorthSouth); Focusable = true; }

    private double Clamp(double v) => Math.Clamp(Math.Round(v * 10) / 10, Minimum, Maximum);

    public override void Render(DrawingContext ctx)
    {
        var outer = Math.Min(Bounds.Width, Bounds.Height) / 2 - 3;
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var r = Arc == KnobArc.None ? outer : outer - 11;   // con arco, el disco se achica para dejarle el anillo
        if (Arc != KnobArc.None) DrawArc(ctx, c, outer - 3);
        ctx.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22)), new Pen(_kbd ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x4A)), 3), c, r, r);
        // de -135° (mínimo, abajo a la izquierda) a +135° (máximo, abajo a la derecha) pasando por arriba
        var t = (Value - Minimum) / (Maximum - Minimum);
        var a = (-135 + 270 * t) * Math.PI / 180;
        var p0 = new Point(c.X + Math.Sin(a) * (r - 24), c.Y - Math.Cos(a) * (r - 24));
        var p1 = new Point(c.X + Math.Sin(a) * (r - 11), c.Y - Math.Cos(a) * (r - 11));
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0)), 6, lineCap: PenLineCap.Round), p0, p1);
    }

    private static Point At(Point c, double radius, double deg) => new(c.X + Math.Sin(deg * Math.PI / 180) * radius, c.Y - Math.Cos(deg * Math.PI / 180) * radius);

    private void DrawArc(DrawingContext ctx, Point c, double radius)
    {
        const double a0 = -135, a1 = 135;
        void Stroke(double from, double to, IBrush brush, double th)
        {
            if (to - from < 0.5) return;
            var g = new StreamGeometry();
            using (var gc = g.Open())
            {
                gc.BeginFigure(At(c, radius, from), false);
                gc.ArcTo(At(c, radius, to), new Size(radius, radius), 0, to - from > 180, SweepDirection.Clockwise);
                gc.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(brush, th, lineCap: PenLineCap.Round), g);
        }
        Stroke(a0, a1, new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)), 5);   // carril
        if (Dimmed) return;
        var t = (Value - Minimum) / (Maximum - Minimum);
        var a = a0 + (a1 - a0) * t;
        var from = Arc == KnobArc.FromCenter ? a0 + (a1 - a0) * (Home - Minimum) / (Maximum - Minimum) : a0;
        var (lo, hi) = a < from ? (a, from) : (from, a);
        var col = ArcColor ?? EqColor.For((Value - (Arc == KnobArc.FromCenter ? Home : Minimum)) * ColorScale);
        Stroke(lo, hi, new SolidColorBrush(Color.FromArgb(0x40, col.R, col.G, col.B)), 11);   // brillo
        Stroke(lo, hi, new SolidColorBrush(col), 5);
    }

    private bool _kbd;
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var step = (Maximum - Minimum) / (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 12 : 48);
        switch (e.Key)
        {
            case Key.Up or Key.Right: Value += step; break;
            case Key.Down or Key.Left: Value -= step; break;
            case Key.Home: Value = Home; break;
            default: return;
        }
        _kbd = true; e.Handled = true; InvalidateVisual();
    }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _kbd = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional; InvalidateVisual(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _kbd = false; InvalidateVisual(); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { Value = Home; return; }
        _drag = true; _y0 = e.GetPosition(this).Y; _v0 = Value; e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag) Value = _v0 + (_y0 - e.GetPosition(this).Y) / 160 * (Maximum - Minimum);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); if (_drag) { _drag = false; e.Pointer.Capture(null); } }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); Value += (e.Delta.Y > 0 ? 1 : -1) * (Maximum - Minimum) / 48; e.Handled = true; }
}
