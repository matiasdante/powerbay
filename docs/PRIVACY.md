# Política de privacidad

**Español** | [English](#privacy-policy)

Última actualización: 2026-12-14.

PowerBay es un reproductor de música de escritorio para Windows. No tiene servidor propio, no pide registrarse y **no envía telemetría, estadísticas de uso ni informes de errores a nadie**. El autor no recibe ningún dato tuyo.

## Qué se guarda en tu equipo

Todo queda en `%LOCALAPPDATA%\PowerBay` (o la carpeta de datos que configures):

- La base de datos de tu biblioteca: rutas, etiquetas, carátulas en caché, listas de reproducción, historial y ajustes.
- Las sesiones de Spotify, TIDAL y YouTube Music, si las conectás. Se cifran con DPAPI de Windows, ligadas a tu usuario, antes de guardarse.

Para borrarlo todo, desinstalá PowerBay y eliminá esa carpeta. Desconectar una cuenta en **Menú → Cuentas** borra su sesión guardada.

## Con quién se comunica la app

PowerBay solo se conecta a internet cuando lo necesita para una función que pedís. Nunca vende ni comparte datos con terceros ajenos a estos servicios.

| Servicio | Cuándo | Qué se envía |
|---|---|---|
| **GitHub** (`api.github.com`, `github.com`) | Al buscar actualizaciones y al instalar (descarga librerías, sidecars y `yt-dlp` de los assets del release) | Un pedido HTTPS normal (tu IP y `User-Agent`). GitHub aplica su propia política |
| **LRCLIB** (`lrclib.net`) | Al buscar letras de una canción | Artista, título, álbum y duración de la pista |
| **Spotify**, **TIDAL**, **YouTube / YouTube Music** | Solo si conectás la cuenta o buscás/reproducís en ese servicio | Lo que el servicio necesita para iniciar sesión, buscar y entregar el audio: tu cuenta, tus consultas y las pistas que pedís. Cada servicio aplica su propia política de privacidad |
| **`yt-dlp`** | Al buscar o reproducir de YouTube sin cuenta, o como respaldo cuando un sidecar falla | Tu consulta y la URL del video, directo a YouTube |

El audio de streaming se entrega al reproductor mediante servidores locales (`127.0.0.1`) protegidos con un token aleatorio por sesión. No son accesibles desde la red.

Las cuentas de Google de YouTube Music se inician en una ventana de WebView2 dentro de la app, o con un `cookies.txt` que elegís vos. La contraseña la escribís solo en la página de Google: PowerBay no la ve ni la guarda.

## Tu música local

Las carpetas que agregás se leen en tu equipo. Los archivos de audio, etiquetas y carátulas **nunca salen de él**. Lo único de tu biblioteca que puede llegar a internet es artista, título, álbum y duración al pedir una letra (ver tabla).

## Menores

PowerBay no recoge datos de nadie, tampoco de menores.

## Cambios y contacto

Si esta política cambia, la nueva versión se publica en este archivo con su fecha. Para consultas, abrí un issue en <https://github.com/matiasdante/powerbay/issues>.

---

# Privacy policy

[Español](#política-de-privacidad) | **English**

Last updated: 2026-12-14.

PowerBay is a desktop music player for Windows. It has no server of its own, needs no sign-up, and **sends no telemetry, usage statistics or crash reports to anyone**. The author receives no data about you.

## What is stored on your computer

Everything lives in `%LOCALAPPDATA%\PowerBay` (or the data folder you configure):

- Your library database: paths, tags, cached cover art, playlists, history and settings.
- Spotify, TIDAL and YouTube Music sessions, if you connect them. They are encrypted with Windows DPAPI, bound to your user account, before being saved.

To remove everything, uninstall PowerBay and delete that folder. Disconnecting an account under **Menu → Accounts** deletes its stored session.

## Who the app talks to

PowerBay goes online only for a feature you ask for. It never sells or shares data with third parties other than the services below.

| Service | When | What is sent |
|---|---|---|
| **GitHub** (`api.github.com`, `github.com`) | When checking for updates and during install (downloads libraries, sidecars and `yt-dlp` from the release assets) | A regular HTTPS request (your IP and `User-Agent`). GitHub applies its own policy |
| **LRCLIB** (`lrclib.net`) | When looking up a song's lyrics | Track artist, title, album and duration |
| **Spotify**, **TIDAL**, **YouTube / YouTube Music** | Only if you connect the account or search/play on that service | What the service needs to sign in, search and deliver audio: your account, your queries and the tracks you request. Each service applies its own privacy policy |
| **`yt-dlp`** | When searching or playing YouTube without an account, or as a fallback when a sidecar fails | Your query and the video URL, straight to YouTube |

Streaming audio reaches the player through local servers (`127.0.0.1`) protected by a random per-session token. They are not reachable from the network.

YouTube Music's Google sign-in happens in an embedded WebView2 window, or with a `cookies.txt` file you pick. You type your password only on Google's page: PowerBay never sees or stores it.

## Your local music

Folders you add are read on your computer. Audio files, tags and cover art **never leave it**. The only library data that can reach the internet is artist, title, album and duration when fetching lyrics (see the table).

## Children

PowerBay collects no data from anyone, including children.

## Changes and contact

If this policy changes, the new version is published in this file with its date. For questions, open an issue at <https://github.com/matiasdante/powerbay/issues>.
