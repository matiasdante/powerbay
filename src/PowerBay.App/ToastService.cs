using Avalonia.Media;

namespace PowerBay.App;

public enum ToastKind { Info, Warning, Error }

/// <summary>Traduce y normaliza errores técnicos (red, HTTP, sidecars, reproducción) al idioma activo de la app.</summary>
public static class ErrorLocalizer
{
    public static string Format(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var msg = raw.Trim();
        var lower = msg.ToLowerInvariant();

        if (lower.Contains("rate limit") || lower.Contains("too many requests") || lower.Contains("429"))
            return Loc.T("Se alcanzó el límite de peticiones del servicio. Probá de nuevo en unos segundos.");
        if (lower.Contains("unauthorized") || lower.Contains("invalid_grant") || lower.Contains("401"))
            return Loc.T("La sesión expiró. Volvé a conectar tu cuenta en Menú ▸ Cuentas.");
        if (lower.Contains("premium") && (lower.Contains("requerido") || lower.Contains("required")))
            return Loc.T("Se requiere cuenta Premium para streaming directo; usando respaldo.");
        if (lower.Contains("forbidden") || lower.Contains("403"))
            return Loc.T("El servicio rechazó el acceso a este contenido.");
        if (lower.Contains("5xx") || lower.Contains("bad gateway") || lower.Contains("502") || lower.Contains("503") || lower.Contains("504"))
            return Loc.T("El servicio no respondió correctamente. Reintentá en un momento.");
        if (lower.Contains("timed out") || lower.Contains("timeout") || lower.Contains("taskcanceledexception"))
            return Loc.T("Tiempo de espera agotado al conectar con el servicio.");
        if (lower.Contains("no such host") || lower.Contains("nameresolutionfailure") || lower.Contains("connection refused") || lower.Contains("network is unreachable"))
            return Loc.T("No se pudo conectar. Revisá tu conexión a internet.");
        if (lower.Contains("too big page"))
            return Loc.T("La página solicitada excede el límite del servicio.");
        if (lower.Contains("not found") || lower.Contains("404"))
            return Loc.T("No se encontró el contenido solicitado.");
        if (lower.Contains("could not copy") && lower.Contains("cookie"))
            return Loc.T("Edge/Chrome bloquea sus cookies mientras está abierto (yt-dlp #7271). Cerralo un segundo para conectar, probá con Firefox, o elegí un cookies.txt en Opciones avanzadas.");

        return Loc.T(msg);
    }

    public static string Glyph(ToastKind kind) => kind switch
    {
        ToastKind.Error => "\uEA39",
        ToastKind.Warning => "\uE7BA",
        _ => "\uE946",
    };

    public static IBrush AccentBrush(ToastKind kind) => SolidColorBrush.Parse(kind switch
    {
        ToastKind.Error => "#FF5A52",
        ToastKind.Warning => "#D8A24E",
        _ => "#1ED760",
    });
}
