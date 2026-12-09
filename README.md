<div align="center">

**Español** | [English](README.en.md) | [Português](README.pt.md)

<img src="docs/media/banner.png" alt="PowerBay" width="720">

**Un reproductor de música para Windows con motor de audio propio: ecualizador de 10 bandas, salida hi-res, visualizador MilkDrop y tu biblioteca local primero. Spotify y TIDAL aportan los metadatos.**

<img src="docs/media/showcase.gif" alt="Demostración: reproducís un FLAC, ajustás el ecualizador y abrís el visualizador" width="896">

![Windows x64 y x86](https://img.shields.io/badge/Windows-x64%20%7C%20x86-7c4dff?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square)
![C++20](https://img.shields.io/badge/core-C%2B%2B20-00599c?style=flat-square)

[Inicio rápido](#inicio-rápido) | [Showcase](#showcase) | [Cómo funciona](#cómo-funciona) | [Configuración](#configuración) | [Preguntas frecuentes](#preguntas-frecuentes) | [Desarrollo](#desarrollo)

</div>

## Inicio rápido

Necesitás Windows 10 (1809) o posterior de 64 bits y conexión a internet durante la instalación.

1. Bajá `PowerBay-<versión>-x64-setup.exe` de [Releases](https://github.com/matiasdante/powerbay/releases) y ejecutalo. El instalador descarga lo que falta (librerías de audio, runtime de .NET 10 y de C++, y `yt-dlp`) y no pide administrador.
2. Tocá **Menú → Agregar carpeta de música** y elegí tu carpeta. El escaneo corre en segundo plano.
3. Doble clic en una canción de **Canciones**. Con la pestaña **Sonido** ajustás el ecualizador mientras suena.

La música en línea usa `yt-dlp`, que el instalador deja en `tools\` (ver [Configuración](#configuración)). Sin él, la biblioteca local funciona igual y una pista en línea falla sola, sin cerrar la app.

## Showcase

<table>
  <tr>
    <td width="50%"><img src="docs/media/player.png" alt="Reproductor con portada, forma de onda como barra de búsqueda y calidad real del archivo"><br><sub><b>Reproductor.</b> Portada, forma de onda como barra de búsqueda y calidad real del archivo.</sub></td>
    <td width="50%"><img src="docs/media/eq.png" alt="Pestaña Sonido: preamp y diez bandas con faders"><br><sub><b>Sonido.</b> Preamp, diez bandas, tono, limitador, reverb y presets AutoEq.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/menu.png" alt="Menú con letras, visualizador, apariencia, Spotify, TIDAL y cuentas"><br><sub><b>Menú.</b> Letras, visualizador, apariencia y tus cuentas en línea.</sub></td>
    <td width="50%"><img src="docs/media/accounts.png" alt="Menú Cuentas con los campos de Spotify y TIDAL vacíos"><br><sub><b>Cuentas.</b> Pegás tus credenciales, la app las valida y después quedan «Ver mis listas» y «Cerrar sesión».</sub></td>
  </tr>
</table>

- **Biblioteca local.** MP3, FLAC, OGG, Opus, M4A, WAV, WavPack y APE. Etiquetas con TagLib, portadas con caché, listas de reproducción, cola editable y editor de etiquetas.
- **Sonido.** Ecualizador paramétrico con preamp, tono, espacio y reverb, limitador, ReplayGain, crossfade, gapless y cambio de tempo sin cambiar el tono. Importás curvas `.txt` de AutoEq o elegís una del catálogo.
- **Salida hi-res.** WASAPI compartido o exclusivo, remuestreo con soxr y dither solo cuando la señal se procesó. Sin procesar, la salida es idéntica al archivo.
- **Visualizador.** projectM con presets MilkDrop, o el espectro dibujado a mano.
- **Letras y marcadores.** Letras LRC sincronizadas y marcadores dentro de la pista.
- **En línea.** Búsqueda y listas de Spotify y TIDAL con metadatos oficiales. El audio se resuelve aparte y pasa por el mismo motor y el mismo ecualizador.
- **Tres idiomas.** Español, English y Português, desde **Menú → Apariencia → Idioma** (se aplica al reiniciar).
- **Windows de verdad.** Teclas multimedia, SMTC, bandeja y temas Oscuro, AMOLED y Claro con acentos.

## Cómo funciona

PowerBay son dos mitades que hablan por una frontera en C:

1. **El core** (`powerbaycore.dll`, C++20) decodifica con FFmpeg, aplica la cadena de audio y la entrega a WASAPI. El orden es fijo: preamp → ecualizador → tono → espacio → reverb → limitador. El hilo de audio nunca llama a .NET.
2. **La app** (.NET 10 + Avalonia) decide *qué* suena y *cuándo*: biblioteca en SQLite, cola, listas, repetir y mezclar. El core decide *cómo* suena.

Las pistas en línea siguen este camino:

1. En **Canciones**, escribí en el buscador y tocá **En línea**. Con una cuenta conectada busca con los metadatos oficiales (título, artista, álbum, duración, ISRC). Sin cuentas, busca directo en YouTube.
2. Un comparador elige la mejor coincidencia por ISRC, artista, título y duración.
3. `yt-dlp` resuelve la URL de audio y el core la abre por HTTPS (OpenSSL con los certificados raíz de Windows). Desde ahí es una pista más: tiene ecualizador, ReplayGain y gapless.

**Qué hace cada servicio.** Spotify y TIDAL entregan solo metadatos y listas, nunca audio. La documentación de TIDAL solo permite reproducir con su Player SDK, que no existe para este motor, así que PowerBay no lo intenta ni usa endpoints privados. Detalles en [docs/integrations.md](docs/integrations.md).

Más diseño y decisiones: [docs/architecture.md](docs/architecture.md).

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

### Spotify

1. En [developer.spotify.com](https://developer.spotify.com/dashboard) creá una app y agregá este Redirect URI: `http://127.0.0.1:53682/callback`.
2. En **Menú → Cuentas**, pegá el Client ID y el Client Secret y tocá **Conectar**. La app valida las credenciales antes de ocultar los campos. Con la sesión iniciada, el botón **Biblioteca de Spotify**, junto al título de **Biblioteca**, abre tus listas.
3. En modo desarrollo, Spotify exige Premium al dueño de la app y admite hasta cinco usuarios. La búsqueda devuelve como máximo 10 resultados por pedido.

### TIDAL

1. En [developer.tidal.com](https://developer.tidal.com) creá una app y registrá el Redirect URI `http://127.0.0.1:53683/callback`.
2. En **Menú → Cuentas**, pegá el Client ID. No lleva secret: el login usa PKCE y se hace en el navegador. Con la sesión iniciada, el botón **Biblioteca de TIDAL**, junto al título de **Biblioteca**, abre tus listas.
3. Scopes que pide: `user.read collection.read playlists.read search.read`. Las pistas de TIDAL todavía no traen portada.

El client secret y los tokens de sesión se guardan cifrados con DPAPI, atados a tu usuario de Windows. El Client ID se guarda en claro.

## Preguntas frecuentes

**¿Suena música de Spotify o TIDAL directamente?** No. Ambos aportan metadatos y listas. El audio sale de `yt-dlp` y pasa por el motor de PowerBay. TIDAL solo permite reproducir con su Player SDK y PowerBay no usa vías no oficiales.

**¿Dónde quedan mis datos?** En `%LOCALAPPDATA%\PowerBay` (o en `POWERBAY_DATA`). La biblioteca y los ajustes están en `library.db`. Para empezar de cero, cerrá la app y borrá esa carpeta.

**¿Por qué una pista en línea dice que falta `yt-dlp`?** Porque no lo encuentra. Copiá `yt-dlp.exe` a `tools\` junto a `PowerBay.exe` o ponelo en el `PATH`. La app no lo descarga sola.

**¿Qué pasa con el audio de alta resolución?** En modo exclusivo, PowerBay prueba tasa y formato con el dispositivo y solo acepta los que toma sin conversión. Si no puede, vuelve a compartido y avisa. La barra bajo la portada muestra la calidad real del archivo.

**¿Hay versión para macOS o Linux?** No. El core usa WASAPI y la app apunta a Windows. La UI es Avalonia, así que el cambio de plataforma está en el core, no en la interfaz.

**¿Es un clon de Poweramp?** Esto es un proyecto académico inspirado en el comportamiento del reproductor Android. No se portó código, ni marca, ni textos de dicha app. Los íconos y la identidad visual de PowerBay son propios.

**¿Qué licencias tienen las dependencias?** FFmpeg, soxr, projectM y TagLibSharp son LGPL y van enlazadas dinámicamente. El resto es MIT, Apache o similar. La tabla completa está en [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).

## Desarrollo

Requisitos: Visual Studio con C++ (MSVC, CMake y Ninja), vcpkg en `_work\vcpkg` y el SDK de .NET 10.

```powershell
# core (x64 o x86); en x64 corre también ctest
tools\build-core.cmd x64

# app y pruebas de .NET
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx
```

Estructura:

- `core/`: motor de audio en C++20 con API en C.
- `src/`: `Core.Interop` (P/Invoke), `PowerBay.Library` (SQLite, escaneo, etiquetas), `PowerBay.Playback` (cola y control), `PowerBay.Streaming` (Spotify, TIDAL, yt-dlp) y `PowerBay.App` (Avalonia).
- `tests/`: pruebas de .NET y del core.
- `data/`: presets de ecualización y del visualizador.
- `docs/`: arquitectura e integraciones.

¿Querés ayudar? Leé [CONTRIBUTING.md](CONTRIBUTING.md); los cambios de cada versión están en [CHANGELOG.md](CHANGELOG.md).
