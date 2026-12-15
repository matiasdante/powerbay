# Componentes de terceros

Todos enlazados dinámicamente (DLL junto al ejecutable); se pueden reemplazar por otra build compatible.

| Componente | Uso | Licencia |
|---|---|---|
| FFmpeg (libavcodec/format/util, swresample) | decodificación | LGPL-2.1+ (build de vcpkg sin GPL) |
| OpenSSL 3 (libssl/libcrypto) | HTTPS del core (streams en línea); certificados raíz del almacén de Windows | Apache-2.0 |
| yt-dlp (opcional, `tools\yt-dlp.exe`, no se versiona) | respaldo y búsqueda directa en YouTube; se ejecuta como proceso aparte | Unlicense |
| pb-tidal (`tools\pb-tidal.exe`, compilado desde `sidecars/pb-tidal`) | sidecar Rust para TIDAL (Device Code, catálogo, FLAC/AAC y letras); usa `tokio`, `reqwest`, `rustls`, `quick-xml` | MIT / Apache-2.0 |
| pb-spotify (`tools\pb-spotify.exe`, compilado desde `sidecars/pb-spotify`) | sidecar Rust para Spotify (OAuth, streaming Ogg Vorbis y letras); usa `librespot` 0.8 (`librespot-core`, `librespot-audio`, `librespot-metadata`), `tokio`, `reqwest` | MIT |
| pb-youtube (`tools\pb-youtube.exe`, compilado desde `sidecars/pb-youtube`) | sidecar Rust para YouTube Music (inicio de sesión con Google en una ventana WebView2, catálogo InnerTube, listas, letras y streaming Opus/AAC); usa `tokio`, `reqwest`, `rustls`, `tao` y `wry` | MIT / Apache-2.0 |
| LRCLIB (`https://lrclib.net`) | consulta HTTP de letras sincronizadas LRC y planas como respaldo | MIT (API pública) |
| soxr | remuestreo | LGPL-2.1+ |
| projectM 4.x (+ projectm-eval) | visualizador MilkDrop | LGPL-2.1 (projectM-eval: MIT-like) |
| GLEW | carga de funciones OpenGL | Modified BSD / MIT |
| miniaudio | salida WASAPI | MIT-0 / dominio público |
| Avalonia, CommunityToolkit.Mvvm | UI .NET | MIT |
| TagLibSharp | etiquetas | LGPL-2.1 |
| Microsoft.Data.Sqlite (SQLite) | biblioteca | MIT / dominio público |
| AutoEq (`data/autoeq/autoeq.db`) | catálogo de presets de ecualización | MIT (datos AutoEq; ver `data/autoeq/README.md`) |

Los presets de `data/presets/PowerBay - *.milk` son originales de este proyecto.
