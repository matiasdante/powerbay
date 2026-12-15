<div align="center">

**Español** | [English](README.en.md) | [Português](README.pt.md)

<img src="docs/media/banner.png" alt="PowerBay" width="720">

**Un reproductor de música para Windows con motor de audio propio: ecualizador de 3 a 20 bandas, salida hi-res, visualizador MilkDrop y tu biblioteca local primero. Spotify, TIDAL y YouTube Music suenan directo por el mismo motor.**

<img src="docs/media/showcase.gif" alt="Demostración: buscás una canción, seguís la letra sincronizada, abrís el visualizador y ajustás el ecualizador" width="720">

[![Última versión](https://img.shields.io/github/v/release/matiasdante/powerbay?style=flat-square&color=7c4dff&label=versi%C3%B3n)](https://github.com/matiasdante/powerbay/releases/latest)
![Windows 10+ x64](https://img.shields.io/badge/Windows-10%2B%20x64-7c4dff?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square)
![C++20](https://img.shields.io/badge/core-C%2B%2B20-00599c?style=flat-square)
![Rust](https://img.shields.io/badge/sidecars-Rust-b7410e?style=flat-square)
![Licencia MIT](https://img.shields.io/badge/licencia-MIT-3da639?style=flat-square)

[Inicio rápido](#inicio-rápido) | [Showcase](#showcase) | [Cómo funciona](#cómo-funciona) | [Música en línea](#música-en-línea) | [Configuración](#configuración) | [Preguntas frecuentes](#preguntas-frecuentes) | [Desarrollo](#desarrollo)

</div>

## Inicio rápido

Necesitás Windows 10 (1809) o posterior de 64 bits y conexión a internet durante la instalación.

1. Bajá `PowerBay-<versión>-x64-setup.exe` de [Releases](https://github.com/matiasdante/powerbay/releases) y ejecutalo. El instalador descarga lo que falta (librerías de audio, runtime de .NET 10 y de C++, los sidecars de Spotify, TIDAL y YouTube Music, y `yt-dlp`), verifica cada archivo con su SHA-256 y no pide administrador.
2. Tocá **Menú → Agregar carpeta de música** y elegí tu carpeta. El escaneo corre en segundo plano.
3. Doble clic en una canción de **Canciones**. Con la pestaña **Sonido** ajustás el ecualizador mientras suena.
4. Opcional: en **Menú → Cuentas** conectá Spotify, TIDAL o YouTube Music para buscar y escuchar sus catálogos.

El instalador se firma con un certificado gratuito de la SignPath Foundation ([política de firma](#code-signing-policy)). SmartScreen puede avisar mientras el instalador acumula reputación: tocá **Más información → Ejecutar de todas formas**. Sin internet o sin cuentas, la biblioteca local funciona igual.

## Showcase

<table>
  <tr>
    <td width="50%"><img src="docs/media/player.png" alt="Reproductor con portada, forma de onda como barra de búsqueda y calidad real del archivo"><br><sub><b>Reproductor.</b> Portada, forma de onda como barra de búsqueda y calidad real del stream: formato, bits, kHz, EQ y WASAPI.</sub></td>
    <td width="50%"><img src="docs/media/eq.png" alt="Pestaña Sonido con el ecualizador activo: preamp y diez bandas con faders"><br><sub><b>Sonido.</b> Ecualizador de 3 a 20 bandas con preamp, y pestañas para knobs (balance, expansión estéreo, tempo) y reverb.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/presets.png" alt="Selector de presets con los incluidos y el catálogo de AutoEq"><br><sub><b>Presets.</b> Los incluidos, los tuyos y más de 10 000 auriculares de AutoEq, con la curva de cada uno.</sub></td>
    <td width="50%"><img src="docs/media/visualizer.webp" alt="Visualizador projectM con un preset MilkDrop violeta"><br><sub><b>Visualizador.</b> projectM con presets MilkDrop que cambian solos, o el espectro dibujado a mano.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/menu.png" alt="Menú con cuentas, letras y marcadores, visualizador y apariencia"><br><sub><b>Menú.</b> Cuentas, letras y marcadores, visualizador y apariencia.</sub></td>
    <td width="50%"><img src="docs/media/accounts.png" alt="Cuentas de Spotify, TIDAL y YouTube Music sin conectar"><br><sub><b>Cuentas.</b> Spotify, TIDAL y YouTube Music con un botón <i>Conectar</i> cada uno; el engranaje abre las opciones avanzadas.</sub></td>
  </tr>
</table>

- **Biblioteca local.** MP3, FLAC, OGG, Opus, M4A, WAV, WavPack y APE. Etiquetas con TagLib, portadas con caché, favoritos, acceso rápido a lo último que escuchaste, cola editable y editor de etiquetas.
- **Sonido.** Ecualizador gráfico que va de 3 a 20 bandas, con preamp, tono, espacio y reverb, limitador, ReplayGain, crossfade, gapless y cambio de tempo sin cambiar el tono. Importás curvas `.txt` de AutoEq o elegís una del catálogo.
- **Salida hi-res.** WASAPI compartido o exclusivo, remuestreo con soxr y dither solo cuando la señal se procesó. Sin procesar, la salida es idéntica al archivo.
- **Visualizador.** projectM con presets MilkDrop, o el espectro dibujado a mano.
- **Letras y marcadores.** Letras LRC sincronizadas, del archivo, del servicio o de LRCLIB, y marcadores dentro de la pista.
- **Música en línea.** Spotify, TIDAL y YouTube Music con búsqueda, tu biblioteca personal y streaming directo (FLAC hi-res en TIDAL, hasta 320 kbps en Spotify Premium, Opus o AAC en YouTube Music). Todo pasa por el mismo motor y el mismo ecualizador.
- **Listas universales.** Listas que mezclan en un mismo orden pistas locales, de Spotify, TIDAL y YouTube Music, y creación de listas en tu cuenta de cada servicio.
- **Tres idiomas.** Español, English y Português, desde **Menú → Apariencia → Idioma** (se aplica al reiniciar).
- **Windows de verdad.** Teclas multimedia, SMTC, bandeja y temas Oscuro, AMOLED y Claro con acentos.

## Cómo funciona

PowerBay son tres piezas que hablan por fronteras simples:

1. **El core** (`powerbaycore.dll`, C++20) decodifica con FFmpeg, aplica la cadena de audio y la entrega a WASAPI. El orden es fijo: preamp → ecualizador → tono → espacio → reverb → limitador. El hilo de audio nunca llama a .NET.
2. **La app** (.NET 10 + Avalonia) decide *qué* suena y *cuándo*: biblioteca en SQLite, cola, listas, repetir y mezclar. El core decide *cómo* suena. Se hablan por una frontera en C.
3. **Los sidecars** (`pb-spotify`, `pb-tidal` y `pb-youtube`, en Rust) son un proceso por servicio: inician sesión, buscan, resuelven la pista y sirven el audio por una URL local.

```
PowerBay (.NET 10 / Avalonia)
  ├─ pb-spotify.exe  ──► Ogg Vorbis ──┐
  ├─ pb-tidal.exe    ──► FLAC / AAC ──┼─► core C++ (FFmpeg → DSP → WASAPI)
  ├─ pb-youtube.exe  ──► Opus / AAC ──┤
  └─ yt-dlp.exe (respaldo) ──► Opus ──┘
```

Más diseño y decisiones: [docs/architecture.md](docs/architecture.md). El contrato de los sidecars está en [docs/sidecars.md](docs/sidecars.md).

## Música en línea

| Servicio | Inicio de sesión | Audio | Letras |
| --- | --- | --- | --- |
| **Spotify** | Botón **Conectar**, sin portal de desarrollador | Ogg Vorbis, hasta 320 kbps con Premium | Sincronizadas de Spotify, luego LRCLIB |
| **TIDAL** | Código en el navegador (Device Code), sin Client ID | FLAC Hi-Res o Lossless, y AAC según la pista | De TIDAL, luego LRCLIB |
| **YouTube Music** | Cuenta de Google en una ventana integrada, o `cookies.txt` desde `⚙` | Opus 48 kHz o AAC | De YouTube Music, luego LRCLIB |

El camino de una pista en línea:

1. En **Buscar** elegís la fuente (**Todos**, **Local**, **Spotify**, **TIDAL** o **YouTube**) y escribís. Con una cuenta conectada busca en su catálogo; sin cuentas, cae a YouTube con `yt-dlp`.
2. El sidecar del servicio resuelve la pista y sirve el audio en `127.0.0.1`. El core lo abre como una pista más: tiene ecualizador, ReplayGain y gapless.
3. Si el sidecar falla (cuenta Spotify Free, servicio caído, más de 10 s de espera), PowerBay lo marca como degradado por 5 minutos, avisa en pantalla y busca el mejor equivalente en YouTube con `yt-dlp`.

**Son integraciones no oficiales.** PowerBay las usa desde tu equipo y con tus cuentas, pero un servicio puede cambiar su protocolo y romperlas. Cuando pasa, la app no se cierra: sigue con tu música local y con `yt-dlp`. Detalles en [docs/integrations.md](docs/integrations.md).

## Configuración

Todo es opcional. Los datos viven en `%LOCALAPPDATA%\PowerBay` (base `library.db`, caché de portadas y certificados).

| Variable o ajuste | Para qué sirve |
| --- | --- |
| `POWERBAY_DATA` | Carpeta de datos en lugar de `%LOCALAPPDATA%\PowerBay`. Sirve para tener perfiles separados. |
| `POWERBAY_VOLUME` | Volumen inicial, de `0` a `1`. Útil para probar sin sustos. |
| `POWERBAY_NO_RESTORE` | Con valor `1`, no restaura la cola ni la posición de la sesión anterior. |
| `POWERBAY_NO_UPDATE_CHECK` | Con valor `1`, no consulta al iniciar si hay una versión nueva. |
| `tools\yt-dlp.exe` | La app busca `yt-dlp` en `tools\` junto al ejecutable, luego en la misma carpeta y por último en el `PATH`. |
| Ajuste `ytdlp.path` | Ruta propia a `yt-dlp.exe`, guardada en la tabla `settings` de `library.db`. Tiene prioridad sobre las demás. |

### Cuentas

Todo se hace en **Menú → Cuentas**. Cada servicio tiene un botón **Conectar** y un engranaje `⚙` con las opciones avanzadas.

- **Spotify.** Tocá **Conectar** y seguí el inicio de sesión. Con la sesión iniciada, la pestaña **Spotify** de **Biblioteca** muestra tus listas y favoritas. El audio directo necesita **Spotify Premium**: con una cuenta Free, la pista se resuelve con `yt-dlp`.
- **TIDAL.** Tocá **Conectar**: la app muestra un código y abre `link.tidal.com` en el navegador. No hace falta crear una app ni pegar un Client ID.
- **YouTube Music.** Tocá **Conectar** e iniciá sesión con Google en la ventana integrada (usa WebView2). Si preferís, en `⚙` podés cargar un `cookies.txt`.

Las sesiones y los tokens se guardan cifrados con DPAPI, atados a tu usuario de Windows. Para cerrar una sesión, volvé a **Menú → Cuentas** y tocá **Cerrar sesión**.

## Preguntas frecuentes

**¿Suena música de Spotify, TIDAL y YouTube Music directamente?** Sí. Cada servicio tiene un sidecar en Rust que inicia sesión con tu cuenta y entrega el audio al motor de PowerBay, así que pasa por el mismo ecualizador que tu música local. Con Spotify Free, o si un servicio falla, la pista se resuelve con `yt-dlp`.

**¿Necesito crear una app de desarrollador?** No. TIDAL se conecta con un código en el navegador, YouTube Music con tu cuenta de Google y Spotify con el botón **Conectar**.

**¿Son integraciones oficiales?** No. Pueden dejar de andar si un servicio cambia su protocolo. En ese caso PowerBay sigue con tu música local y con `yt-dlp`, y avisa en pantalla.

**¿Dónde quedan mis datos?** En `%LOCALAPPDATA%\PowerBay` (o en `POWERBAY_DATA`). La biblioteca y los ajustes están en `library.db`. Para empezar de cero, cerrá la app y borrá esa carpeta.

**¿Por qué una pista en línea dice que falta `yt-dlp`?** Porque no lo encuentra. El instalador lo deja en `tools\` junto a `PowerBay.exe`; si falta, copiá ahí `yt-dlp.exe` o ponelo en el `PATH`. La app no lo descarga sola. Sin él, la biblioteca local y los servicios con cuenta funcionan igual, pero no hay respaldo ni búsqueda sin cuenta.

**¿Qué pasa con el audio de alta resolución?** En modo exclusivo, PowerBay prueba tasa y formato con el dispositivo y solo acepta los que toma sin conversión. Si no puede, vuelve a compartido y avisa. La insignia bajo la forma de onda muestra la calidad real del stream.

**¿Hay versión para macOS o Linux?** No. El core usa WASAPI y la app apunta a Windows. La UI es Avalonia, así que el cambio de plataforma está en el core, no en la interfaz.

**¿Es un clon de Poweramp?** Esto es un proyecto académico inspirado en el comportamiento del reproductor Android. No se portó código, ni marca, ni textos de dicha app. Los íconos y la identidad visual de PowerBay son propios.

**¿Qué licencias tienen las dependencias?** FFmpeg, soxr, projectM y TagLibSharp son LGPL y van enlazadas dinámicamente. El resto es MIT, Apache o similar. La tabla completa está en [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

El instalador (`PowerBay-<versión>-x64-setup.exe`) y los binarios propios (`PowerBay.exe`, `powerbaycore.dll` y los sidecars `pb-*.exe`) se firman en el pipeline de GitHub Actions de este repositorio ([release.yml](.github/workflows/release.yml)), solo al publicar un tag `v*` compilado desde el código público. Las librerías de terceros no se firman con este certificado.

- **Autor, revisor y aprobador:** [matiasdante](https://github.com/matiasdante).
- **Privacidad:** ver la [política de privacidad](docs/PRIVACY.md).

## Desarrollo

Requisitos: Visual Studio con C++ (MSVC, CMake y Ninja), vcpkg en `_work\vcpkg`, el SDK de .NET 10 y, para los sidecars, la toolchain de Rust.

```powershell
# core (x64 o x86); en x64 corre también ctest
tools\build-core.cmd x64

# app y pruebas de .NET
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx

# sidecars (uno por servicio)
cargo build --release --manifest-path sidecars\pb-youtube\Cargo.toml
```

Estructura:

- `core/`: motor de audio en C++20 con API en C.
- `src/`: `Core.Interop` (P/Invoke), `PowerBay.Library` (SQLite, escaneo, etiquetas), `PowerBay.Playback` (cola y control), `PowerBay.Streaming` (resolución de streams, sidecars, yt-dlp) y `PowerBay.App` (Avalonia).
- `sidecars/`: `pb-spotify`, `pb-tidal` y `pb-youtube`, tres crates de Rust independientes.
- `installer/`: script de Inno Setup.
- `tests/`: pruebas de .NET y del core.
- `tools/`: scripts de build y `pb-inspect`, una CLI de auditoría visual y de accesibilidad.
- `data/`: presets de ecualización y del visualizador.
- `docs/`: arquitectura, integraciones, sidecars y licencias.

¿Querés ayudar? Leé [CONTRIBUTING.md](CONTRIBUTING.md); los cambios de cada versión están en [CHANGELOG.md](CHANGELOG.md).
