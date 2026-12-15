# Integración con Spotify, TIDAL y YouTube

Estado: **implementación activa por bloques** (actualizado 2026-12-10).

## Arquitectura general

PowerBay reproduce audio directamente desde **Spotify**, **TIDAL** y **YouTube Music** mediante tres ejecutables independientes escritos en Rust (**sidecars**), sin librería compartida entre ellos, manteniendo todo el procesamiento DSP de PowerBay (`core` C++20: EQ paramétrico/gráfico, tono, espacio, reverb, ReplayGain, limitador, gapless, crossfade y forma de onda/espectro).

```
PowerBay (.NET 10 / Avalonia)
  ├─ sidecar pb-tidal.exe   (Rust, 127.0.0.1:<port>?t=<token>) ──► HTTP stream (FLAC / AAC) ──┐
  ├─ sidecar pb-spotify.exe (Rust, 127.0.0.1:<port>?t=<token>) ──► HTTP stream (OGG Vorbis) ──┤
  ├─ sidecar pb-youtube.exe (Rust, 127.0.0.1:<port>?t=<token>) ──► HTTP stream (Opus / AAC)  ──┼─► core C++ (FFmpeg → DSP → WASAPI)
  └─ fallback yt-dlp.exe    (búsqueda sin cuenta / respaldo)   ──► HTTPS stream (Opus/AAC)  ──┘
```

El core de C++ abre la URL local del sidecar como un stream HTTP normal (`powerbay_open` / `powerbay_set_next` / `powerbay_waveform`). Como el stream llega decodificable con soporte de rangos (`Accept-Ranges: bytes`) desde `127.0.0.1`, la cadena DSP, el gapless, el seek y la forma de onda funcionan sin cambios estructurales en el core.

## Servicios y autenticación

| Servicio | Sidecar | Autenticación | Audio directo | Letras |
|---|---|---|---|---|
| **TIDAL** | `tools/pb-tidal.exe` | **OAuth Device Code** (estilo `cliamp`): abre `link.tidal.com` y muestra código en Ajustes ▸ Cuentas, sin configurar Client ID manual | FLAC (Hi-Res / Lossless) y AAC según pista y disponibilidad | API de TIDAL (sincronizadas / planas) → fallback LRCLIB |
| **Spotify** | `tools/pb-spotify.exe` | Botón **Conectar con Spotify** (estilo `spotifast` / `librespot`): flujo OAuth / sesión sin requerir portal de desarrollador | Ogg Vorbis (hasta 320 kbps, requiere **Spotify Premium**) | Letras sincronizadas de Spotify → fallback LRCLIB |
| **YouTube Music** | `tools/pb-youtube.exe` | Cuenta de Google en una ventana WebView2 integrada (o `cookies.txt` desde `⚙`) | Opus 48 kHz / AAC | YouTube Music → LRCLIB |
| **YouTube (sin cuenta)** | `tools/yt-dlp.exe` | Sin cuenta | Opus / AAC (~128–160 kbps) | LRCLIB (sincronizadas → planas) |

> **Dependencia de servicios no oficiales:** PowerBay actúa únicamente como consumidor local de los flujos implementados en `pb-tidal` y `pb-spotify`. Si un servicio cambia su protocolo o un sidecar cae, PowerBay no se bloquea ni se cierra: pasa automáticamente a `yt-dlp` y lo informa en la barra de estado.

## Resolución de streams y fallback (`yt-dlp`)

`StreamResolver` aplica una política resiliente en dos niveles:

1. **Intento directo (10 s de timeout):** si la pista pertenece a `spotify` o `tidal` y el servicio no está marcado como caído, consulta `GET /resolve/{id}` en el sidecar correspondiente.
2. **Circuit breaker de 5 minutos y fallback a `yt-dlp`:** si el sidecar no está disponible, responde con error (ej. cuenta Spotify Free sin reproducción directa) o excede los 10 s:
   - Se marca ese servicio como degradado durante **5 minutos** para no repetir esperas de 10 s en cada pista siguiente.
   - Se emite una notificación en la barra de estado (`FallbackActivated`).
   - `StreamResolver` resuelve la pista buscando el mejor audio equivalente en YouTube vía `yt-dlp` + `StreamMatcher` (etiquetado como fallback en la UI).
3. **YouTube directo (`yt`):** usa `yt-dlp` directamente sin pasar por sidecars.

## Etiqueta de calidad real

El reproductor muestra el origen y el formato real del stream que está sonando (en lugar de un genérico `stream`):

- Local: `44.1 kHz · 1411 kbps · FLAC`
- TIDAL directo: `TIDAL · 48 kHz · 24-bit · FLAC` (o la tasa/codec real devuelto por el sidecar)
- Spotify directo: `Spotify · 44.1 kHz · 320 kbps · OGG`
- YouTube / Fallback: `YouTube · 48 kHz · 129 kbps · OPUS` (o `TIDAL (YouTube) · …` cuando actuó el fallback)

## Buscador, filtros y aislamiento

El cuadro de búsqueda incluye un selector desplegable de fuente (**Local**, **Spotify**, **TIDAL**, **YouTube**) y filtros por tipo (**Canciones**, **Álbumes**, **Artistas**, **Playlists**). Cada categoría está aislada: al navegar o buscar en una fuente remota, nunca se mezclan ni muestran pistas locales, y viceversa.

## Letras sincronizadas

`LyricsResolver` busca en cascada priorizando siempre letras con marcas de tiempo (LRC):

- **Pista local:** `.lrc` junto al archivo → letra sincronizada incrustada → LRCLIB → letra plana incrustada.
- **Spotify / TIDAL:** endpoint `/lyrics/{id}` del sidecar (sincronizada) → LRCLIB (sincronizada) → texto plano del servicio → texto plano de LRCLIB.
- **YouTube:** LRCLIB sincronizada → LRCLIB plana.

## Distribución e instalador

`pb-tidal.exe`, `pb-spotify.exe` y `pb-youtube.exe` **no** van empaquetados dentro del instalador principal de PowerBay. Al igual que `yt-dlp.exe`, el instalador los descarga aparte desde los assets del release hacia `{app}\tools\` verificando su hash **SHA-256** fijado.
