using System.Globalization;
using System.Text.RegularExpressions;

namespace PowerBay.Library;

public sealed record LyricLine(TimeSpan Time, string Text);

/// <summary>Letras: LRC sincronizado ([mm:ss.xx] texto) o texto plano. Busca "pista.lrc" junto al archivo y, si no, usa la letra incrustada.</summary>
public static partial class Lyrics
{
    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex Stamp();

    [GeneratedRegex(@"^\[(ti|ar|al|au|by|offset|re|ve|length):([^\]]*)\]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Meta();

    /// <summary>Devuelve las líneas ordenadas por tiempo, o vacío si el texto no está sincronizado.</summary>
    public static IReadOnlyList<LyricLine> ParseLrc(string text)
    {
        var res = new List<LyricLine>();
        var offset = TimeSpan.Zero;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (Meta().Match(line) is { Success: true } m)
            {
                if (m.Groups[1].Value.Equals("offset", StringComparison.OrdinalIgnoreCase) && int.TryParse(m.Groups[2].Value.Trim(), out var ms))
                    offset = TimeSpan.FromMilliseconds(ms);   // positivo = la letra se adelanta (convención LRC)
                continue;
            }
            var stamps = Stamp().Matches(line);
            if (stamps.Count == 0) continue;
            var body = line[(stamps[^1].Index + stamps[^1].Length)..].Trim();
            foreach (Match s in stamps)
            {
                var frac = s.Groups[3].Success ? double.Parse("0." + s.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
                var t = TimeSpan.FromSeconds(int.Parse(s.Groups[1].Value) * 60 + int.Parse(s.Groups[2].Value) + frac) - offset;
                res.Add(new(t < TimeSpan.Zero ? TimeSpan.Zero : t, body));
            }
        }
        return res.OrderBy(l => l.Time).ToList();
    }

    /// <summary>Índice de la línea activa en <paramref name="pos"/> (-1 antes de la primera).</summary>
    public static int IndexAt(IReadOnlyList<LyricLine> lines, TimeSpan pos)
    {
        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi) { var mid = (lo + hi) / 2; if (lines[mid].Time <= pos) { ans = mid; lo = mid + 1; } else hi = mid - 1; }
        return ans;
    }

    /// <summary>Letra cruda de una pista local: .lrc al lado o letra incrustada. Devuelve LRC sincronizado o texto plano.</summary>
    public static (string? SyncedLrc, string? Plain) LoadRaw(string audioPath)
    {
        try
        {
            var lrc = Path.ChangeExtension(audioPath, ".lrc");
            if (File.Exists(lrc))
            {
                var txt = File.ReadAllText(lrc);
                return ParseLrc(txt).Count > 0 ? (txt, null) : (null, txt);
            }
            using var f = TagLib.File.Create(audioPath);
            var emb = f.Tag.Lyrics;
            if (string.IsNullOrWhiteSpace(emb)) return (null, null);
            return ParseLrc(emb).Count > 0 ? (emb, null) : (null, emb);
        }
        catch { return (null, null); }
    }

    /// <summary>Letra de una pista: archivo .lrc al lado, o letra incrustada (sincronizada o no). Plain = sin tiempos.</summary>
    public static (IReadOnlyList<LyricLine> Synced, string? Plain) Load(string audioPath)
    {
        var (lrc, plain) = LoadRaw(audioPath);
        return lrc is not null ? (ParseLrc(lrc), null) : ([], plain);
    }
}
