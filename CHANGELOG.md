# Changelog

Todos los cambios notables de PowerBay se registran acá. El formato sigue [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/)
y el proyecto usa [versionado semántico](https://semver.org/lang/es/).

Cada release de GitHub publica como notas la sección de su versión. Al preparar una versión: pasá lo de `[Sin publicar]` a una
sección nueva `## [X.Y.Z] - AAAA-MM-DD`, agregá su enlace al final y recién después creá el tag `vX.Y.Z` (el workflow de release
falla si no encuentra esa sección).

## [Sin publicar]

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

[Sin publicar]: https://github.com/matiasdante/powerbay/compare/v0.2.2...HEAD
[0.2.2]: https://github.com/matiasdante/powerbay/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/matiasdante/powerbay/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/matiasdante/powerbay/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/matiasdante/powerbay/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/matiasdante/powerbay/releases/tag/v0.1.0
