# Changelog

Todos los cambios notables de PowerBay se registran acá. El formato sigue [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/)
y el proyecto usa [versionado semántico](https://semver.org/lang/es/).

Cada release de GitHub publica como notas la sección de su versión. Al preparar una versión: pasá lo de `[Sin publicar]` a una
sección nueva `## [X.Y.Z] - AAAA-MM-DD`, agregá su enlace al final y recién después creá el tag `vX.Y.Z` (el workflow de release
falla si no encuentra esa sección).

## [Sin publicar]

## [0.5.0] - 2026-12-12

### Añadido
- Sidecar nativo en Rust `pb-youtube` (`tools\pb-youtube.exe`) para **YouTube Music**:
  - Inicio de sesión en 1 clic con Google mediante ventana WebView2 integrada (más opción de `cookies.txt` en `⚙` avanzado).
  - Búsqueda tipada (canciones, álbumes, artistas y playlists), biblioteca personal (Música que te gusta, playlists, álbumes y artistas guardados), creación remota de playlists y agregado de pistas, y letras desde YouTube Music.
  - Streaming directo de audio (Opus 48 kHz / AAC) mediante InnerTube con validación previa para FFmpeg y seek progresivo instantáneo.
- Fallback universal a `yt-dlp` en búsquedas cuando cualquier servicio (Spotify, TIDAL o YouTube Music) falla o no está disponible, además del fallback automático de reproducción.
- Descarga automática de `pb-youtube.exe` verificada por SHA-256 en el instalador de Windows y compilación/pruebas del sidecar en CI y Release.

### Cambiado
- Pestaña de **YouTube Music** en Biblioteca con las mismas secciones que Spotify y TIDAL (Favoritas, Canciones, Álbumes, Artistas, Playlists), sin el botón redundante «Buscar en YouTube».
- **Crear lista → YouTube** ahora crea la playlist directamente en la cuenta de YouTube Music conectada.

## [0.4.0] - 2026-12-12

### Añadido
- Creación de playlists integrada en la app (**Todas/Universal**, **Local**, **Spotify**, **TIDAL** y **YouTube**):
  - Modal centrado dentro de la ventana con selector de tipo, buscador de canciones y selección directa en un clic.
  - Listas **Universales** (SQLite v2) que mezclan en el mismo orden pistas locales, de Spotify, TIDAL y YouTube Music.
  - Creación remota de listas y agregado de pistas en Spotify y TIDAL desde los sidecars `pb-spotify` y `pb-tidal`.
  - Botón rápido `+` junto al corazón en cada fila de canciones para sumar a cualquier lista compatible o crear una nueva.
- Ecualizador gráfico adaptable de ancho completo con botones `+` y `−` para ajustar dinámicamente entre 3 y 20 bandas.
- Historial real de navegación con botón circular `←` alineado al título en todas las subsecciones (oculto en las 4 pestañas principales).
- Navegación directa a artista y álbum desde el reproductor, botón de silencio clicable con porcentaje y rueda del mouse, badge ampliado de calidad (formato, bits/kHz, DSP, WASAPI) y toasts con pausa al pasar el puntero.

### Cambiado
- Rediseño del panel del reproductor: portada limpia sin botones encimados, forma de onda dinámica en fila propia con tooltip de tiempo y controles de transporte con jerarquía armónica.
- Modo claro completo con tokens semánticos unificados, integración con la barra de título de Windows (DWM) y acento fijo por defecto.
- Cabecera unificada con botón compacto de Cola (ícono + contador), pestañas de fuente centradas en Biblioteca (**Todas · Local · Spotify · TIDAL · YouTube Music**) y pestañas segmentadas de ancho completo en Sonido (**Ecualizador · Knobs · Reverb**).
- Selector de presets de EQ unificado al mismo estilo modal centrado que **Crear lista**.
- Vista compacta de Cuentas (`Spotify`, `TIDAL`, `YouTube Music`) con ancho uniforme y opciones avanzadas desplegables desde `⚙`, y orden simplificado en Menú.

## [0.3.0] - 2026-12-12

### Añadido
- Sidecars independientes en Rust para reproducción directa pasando por el motor DSP de PowerBay:
  - `pb-tidal` (`tools\pb-tidal.exe`): autenticación por OAuth Device Code sin Client ID manual, streaming directo en FLAC Hi-Res/Lossless (incluyendo DASH MPD), letras sincronizadas y listados paginados.
  - `pb-spotify` (`tools\pb-spotify.exe`): sesión con `librespot` + Pathfinder/spclient sin portal de desarrollador, streaming directo Ogg Vorbis (hasta 320 kbps con Spotify Premium), letras sincronizadas y **Spotify Connect (Spirc)** para presencia y sincronización entre dispositivos.
- Fallback automático y resiliente a `yt-dlp` con circuit breaker de 5 minutos y aviso en pantalla cuando un sidecar o servicio no está disponible.
- Cuenta de YouTube / YouTube Music autenticada por cookies del navegador o `cookies.txt` desde **Menú → Cuentas**, con playlists personales y *Música que te gusta* vía `yt-dlp`.
- Letras sincronizadas (LRC) con resolución en cascada (archivo local / incrustada / sidecar de Spotify o TIDAL / LRCLIB) y forma de onda en streams remotos.
- Acceso rápido con lo último escuchado por fuente, Favoritos (Like/Pin en canciones, álbumes, artistas y playlists), paginación de pistas de a 50 ítems y avisos toast de 5 s localizados (ES/EN/PT).
- Herramienta CLI `tools/pb-inspect` (FlaUI.UIA3) para auditoría visual y de accesibilidad en Windows.

### Cambiado
- Biblioteca y Buscador unificados con selector de fuente (**Todas**, **Local**, **Spotify**, **TIDAL**, **YouTube**) y secciones por tipo (Canciones, Álbumes, Artistas, Listas), manteniendo el aislamiento por origen.
- Etiqueta de calidad real en la barra de reproducción según origen y formato del stream (por ejemplo, `TIDAL · 48 kHz · 24-bit · FLAC` o `Spotify · 44.1 kHz · 320 kbps · OGG`).
- El instalador descarga aparte `pb-tidal.exe` y `pb-spotify.exe` desde los assets del release hacia `{app}\tools\` verificando su SHA-256 fijado, igual que `PowerBay-native-x64.zip` y `yt-dlp.exe`.

## [0.2.2] - 2026-12-09

### Añadido
- Aviso de versión nueva al iniciar: consulta `releases/latest` sin bloquear la interfaz y pregunta «¿Desea actualizar?» con **Sí** (descarga el instalador, verifica su SHA-256 y lo ejecuta), **No** (no vuelve a preguntar por esa versión) y **Ver cambios** (abre las notas del release). Se desactiva con `POWERBAY_NO_UPDATE_CHECK=1`.
- Botones **Biblioteca de Spotify** y **Biblioteca de TIDAL** junto al título de Biblioteca; aparecen una vez vinculada la cuenta (@Lostdou).
- `CONTRIBUTING.md`, plantillas de issues y de pull request, y este changelog.

### Cambiado
- Spotify y TIDAL se ocultan del menú hasta que se vincula la cuenta (@Lostdou).
- Las notas de cada release incluyen la sección correspondiente de este archivo.

### Corregido
- Tras instalar y abrir PowerBay desde el instalador, las pistas en línea decían que faltaba `yt-dlp` hasta reiniciar la app: ahora la app y el proceso de `yt-dlp` no heredan la carpeta de trabajo del instalador, se reintenta si Windows todavía no libera el `.exe` recién copiado y el instalador avisa si no pudo copiarlo.
- Carga de las playlists de Spotify mucho más rápida; las canciones guardadas («Me gusta») ya cargan (@Lostdou, #4).
- Interfaz adaptable a ventanas chicas (@Lostdou).
- Las pistas de TIDAL ahora muestran su miniatura de portada.

## [0.2.1] - 2026-12-08

### Corregido
- Firma de código del instalador en CI: se toleran BOM y saltos de línea en los secretos y el wrapper de firma se pasa a Inno Setup sin comillas.

## [0.2.0] - 2026-12-08

### Añadido
- Selector de idioma (Español, English, Português) en **Menú → Apariencia → Idioma**.
- README en español, inglés y portugués.

## [0.1.1] - 2026-12-08

### Corregido
- El instalador acepta la línea de `yt-dlp.exe` en `SHA2-256SUMS` (longitud exacta de 76 caracteres), por lo que `yt-dlp` vuelve a descargarse al instalar.

## [0.1.0] - 2026-12-08

Primera versión pública.

### Añadido
- Reproductor de música para Windows con motor de audio propio en C++20 (decodificación con FFmpeg, salida WASAPI compartida o exclusiva, remuestreo con soxr y dither).
- Biblioteca local (MP3, FLAC, OGG, Opus, M4A, WAV, WavPack, APE) con SQLite, etiquetas, portadas, listas, cola editable, marcadores, letras LRC y editor de etiquetas.
- Ecualizador de 10 bandas con preamp, tono, espacio, reverb, limitador, ReplayGain, crossfade, gapless y cambio de tempo; presets AutoEq.
- Visualizador con projectM (presets MilkDrop) y espectro propio.
- Pistas en línea: búsqueda y listas de Spotify y TIDAL con metadatos oficiales; el audio se resuelve con `yt-dlp` y pasa por el mismo motor.
- Teclas multimedia, SMTC, bandeja del sistema y temas Oscuro, AMOLED y Claro con acentos.
- Instalador en línea (Inno Setup) que descarga librerías nativas, runtime de C++ y .NET 10 y `yt-dlp`; release firmado desde GitHub Actions.

[Sin publicar]: https://github.com/matiasdante/powerbay/compare/v0.5.0...HEAD
[0.5.0]: https://github.com/matiasdante/powerbay/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/matiasdante/powerbay/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/matiasdante/powerbay/compare/v0.2.2...v0.3.0
[0.2.2]: https://github.com/matiasdante/powerbay/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/matiasdante/powerbay/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/matiasdante/powerbay/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/matiasdante/powerbay/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/matiasdante/powerbay/releases/tag/v0.1.0
