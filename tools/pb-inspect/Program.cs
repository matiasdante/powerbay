using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.UIA3;

NativeWin.SetProcessDpiAwarenessContext(-4); // PerMonitorV2: coordenadas físicas exactas en cualquier DPI

if (args.Length == 0)
{
    Console.WriteLine("Uso: pb-inspect <tree [depth] | click <nombre|id> | type <nombre|id> <texto> | shot <ruta.png> | wait <nombre|id> [ms]>");
    return 1;
}

var proc = Process.GetProcessesByName("PowerBay").FirstOrDefault();
if (proc is null)
{
    Console.Error.WriteLine("PowerBay.exe no está en ejecución.");
    return 2;
}

using var automation = new UIA3Automation();
using var app = FlaUI.Core.Application.Attach(proc);
var win = app.GetMainWindow(automation, TimeSpan.FromSeconds(5));
if (win is null)
{
    Console.Error.WriteLine("No se encontró la ventana principal de PowerBay.");
    return 3;
}

var cmd = args[0].ToLowerInvariant();
switch (cmd)
{
    case "tree":
    {
        var maxDepth = args.Length > 1 && int.TryParse(args[1], out var d) ? d : 6;
        var nodes = new List<object>();
        Collect(win, 0, maxDepth, nodes);
        Console.WriteLine(JsonSerializer.Serialize(nodes, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
    case "click" when args.Length >= 2:
    {
        var target = Find(win, args[1]);
        if (target is null) { Console.Error.WriteLine($"No encontrado: {args[1]}"); return 4; }
        if (target.Patterns.Invoke.IsSupported) target.Patterns.Invoke.Pattern.Invoke();
        else target.Click();
        return 0;
    }
    case "type" when args.Length >= 3:
    {
        var target = Find(win, args[1]);
        if (target is null) { Console.Error.WriteLine($"No encontrado: {args[1]}"); return 4; }
        var text = string.Join(' ', args.Skip(2));
        target.Focus();
        if (target.Patterns.Value.IsSupported) target.Patterns.Value.Pattern.SetValue(text);
        else FlaUI.Core.Input.Keyboard.Type(text);
        return 0;
    }
    case "shot" when args.Length >= 2:
    {
        var path = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hwnd = win.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd != 0 && CaptureWindowDirect(hwnd, path))
        {
            Console.WriteLine(path);
            return 0;
        }
        using var img = Capture.Element(win);
        img.ToFile(path);
        Console.WriteLine(path);
        return 0;
    }
    case "wait" when args.Length >= 2:
    {
        var timeoutMs = args.Length > 2 && int.TryParse(args[2], out var ms) ? ms : 5000;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Find(win, args[1]) is not null) return 0;
            Thread.Sleep(150);
        }
        Console.Error.WriteLine($"Tiempo agotado esperando: {args[1]}");
        return 5;
    }
    default:
        Console.Error.WriteLine("Comando o argumentos inválidos.");
        return 1;
}

static AutomationElement? Find(AutomationElement root, string query)
{
    var cf = root.Automation.ConditionFactory;
    return root.FindFirstDescendant(cf.ByAutomationId(query))
        ?? root.FindFirstDescendant(cf.ByName(query));
}

static void Collect(AutomationElement el, int depth, int maxDepth, List<object> acc)
{
    if (depth > maxDepth) return;
    string name = "", aid = "", type = "";
    bool enabled = false;
    try { name = el.Properties.Name.ValueOrDefault ?? ""; } catch { }
    try { aid = el.Properties.AutomationId.ValueOrDefault ?? ""; } catch { }
    try { type = el.Properties.ControlType.ValueOrDefault.ToString(); } catch { }
    try { enabled = el.Properties.IsEnabled.ValueOrDefault; } catch { }
    var r = el.BoundingRectangle;

    if (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(aid))
    {
        acc.Add(new
        {
            depth,
            type,
            name,
            automationId = aid,
            enabled,
            bounds = new { x = (int)r.X, y = (int)r.Y, w = (int)r.Width, h = (int)r.Height },
        });
    }

    if (depth == maxDepth) return;
    AutomationElement[] children;
    try { children = el.FindAllChildren(); } catch { return; }
    foreach (var child in children)
        Collect(child, depth + 1, maxDepth, acc);
}

static bool CaptureWindowDirect(nint hwnd, string path)
{
    if (NativeWin.IsIconic(hwnd))
    {
        NativeWin.ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE: restaura sin robar el foco
        Thread.Sleep(250);
    }
    if (!NativeWin.GetWindowRect(hwnd, out var rc)) return false;
    var w = rc.Right - rc.Left;
    var h = rc.Bottom - rc.Top;
    if (w <= 0 || h <= 0) return false;

    using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(bmp))
    {
        var hdc = g.GetHdc();
        try
        {
            if (!NativeWin.PrintWindow(hwnd, hdc, 2)) // PW_RENDERFULLCONTENT: captura aunque haya otras ventanas encima
                return false;
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
    }
    bmp.Save(path, ImageFormat.Png);
    return true;
}

internal static class NativeWin
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] internal static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] internal static extern bool PrintWindow(nint hWnd, nint hdcBlt, uint nFlags);
}
