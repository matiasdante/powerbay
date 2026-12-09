<div align="center">

[Español](README.md) | **English** | [Português](README.pt.md)

<img src="docs/media/banner.png" alt="PowerBay" width="720">

**A music player for Windows with its own audio engine: 10-band equalizer, hi-res output, MilkDrop visualizer and your local library first. Spotify and TIDAL provide the metadata.**

<img src="docs/media/showcase.gif" alt="Demo: you play a FLAC, tune the equalizer and open the visualizer" width="896">

![Windows x64 and x86](https://img.shields.io/badge/Windows-x64%20%7C%20x86-7c4dff?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square)
![C++20](https://img.shields.io/badge/core-C%2B%2B20-00599c?style=flat-square)

[Quick start](#quick-start) | [Showcase](#showcase) | [How it works](#how-it-works) | [Configuration](#configuration) | [FAQ](#faq) | [Development](#development)

</div>

## Quick start

You need 64-bit Windows 10 (1809) or later and an internet connection during setup.

1. Download `PowerBay-<version>-x64-setup.exe` from [Releases](https://github.com/matiasdante/powerbay/releases) and run it. The installer downloads what is missing (audio libraries, the .NET 10 and C++ runtimes, and `yt-dlp`) and does not ask for administrator rights.
2. Tap **Menu → Add music folder** and pick your folder. The scan runs in the background.
3. Double-click a song in **Songs**. With the **Sound** tab you adjust the equalizer while it plays.

Online music uses `yt-dlp`, which the installer places in `tools\` (see [Configuration](#configuration)). Without it, the local library works the same and an online track fails on its own, without closing the app.

## Showcase

<table>
  <tr>
    <td width="50%"><img src="docs/media/player.png" alt="Player with cover art, waveform as the seek bar and the real quality of the file"><br><sub><b>Player.</b> Cover art, waveform as the seek bar and the real quality of the file.</sub></td>
    <td width="50%"><img src="docs/media/eq.png" alt="Sound tab: preamp and ten bands with faders"><br><sub><b>Sound.</b> Preamp, ten bands, tone, limiter, reverb and AutoEq presets.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/menu.png" alt="Menu with lyrics, visualizer, appearance, Spotify, TIDAL and accounts"><br><sub><b>Menu.</b> Lyrics, visualizer, appearance and your online accounts.</sub></td>
    <td width="50%"><img src="docs/media/accounts.png" alt="Accounts menu with the Spotify and TIDAL fields empty"><br><sub><b>Accounts.</b> You paste your credentials, the app validates them and afterwards you get “View my playlists” and “Sign out”.</sub></td>
  </tr>
</table>

- **Local library.** MP3, FLAC, OGG, Opus, M4A, WAV, WavPack and APE. Tags with TagLib, cached cover art, playlists, an editable queue and a tag editor.
- **Sound.** Parametric equalizer with preamp, tone, space and reverb, limiter, ReplayGain, crossfade, gapless playback and tempo change without changing the pitch. You import AutoEq `.txt` curves or pick one from the catalog.
- **Hi-res output.** Shared or exclusive WASAPI, resampling with soxr and dither only when the signal was processed. Unprocessed, the output is identical to the file.
- **Visualizer.** projectM with MilkDrop presets, or the hand-drawn spectrum.
- **Lyrics and bookmarks.** Synced LRC lyrics and bookmarks inside the track.
- **Online.** Search and playlists from Spotify and TIDAL with official metadata. The audio is resolved separately and goes through the same engine and the same equalizer.
- **Three languages.** Español, English and Português, from **Menu → Appearance → Language** (applied on restart).
- **Real Windows.** Media keys, SMTC, tray and Dark, AMOLED and Light themes with accents.

## How it works

PowerBay is two halves that talk across a C boundary:

1. **The core** (`powerbaycore.dll`, C++20) decodes with FFmpeg, applies the audio chain and hands it to WASAPI. The order is fixed: preamp → equalizer → tone → space → reverb → limiter. The audio thread never calls into .NET.
2. **The app** (.NET 10 + Avalonia) decides *what* plays and *when*: SQLite library, queue, playlists, repeat and shuffle. The core decides *how* it sounds.

Online tracks follow this path:

1. In **Songs**, type in the search box and tap **Online**. With a connected account it searches using the official metadata (title, artist, album, duration, ISRC). Without accounts, it searches YouTube directly.
2. A matcher picks the best match by ISRC, artist, title and duration.
3. `yt-dlp` resolves the audio URL and the core opens it over HTTPS (OpenSSL with the Windows root certificates). From there it is just another track: it gets the equalizer, ReplayGain and gapless playback.

**What each service does.** Spotify and TIDAL deliver only metadata and playlists, never audio. TIDAL's documentation only allows playback through its Player SDK, which does not exist for this engine, so PowerBay does not try it and does not use private endpoints. Details in [docs/integrations.md](docs/integrations.md).

More design and decisions: [docs/architecture.md](docs/architecture.md).

## Configuration

Everything is optional. Data lives in `%LOCALAPPDATA%\PowerBay` (the `library.db` database, cover cache and certificates).

| Variable or setting | What it is for |
| --- | --- |
| `POWERBAY_DATA` | Data folder instead of `%LOCALAPPDATA%\PowerBay`. Useful for separate profiles. |
| `POWERBAY_VOLUME` | Initial volume, from `0` to `1`. Handy for testing without surprises. |
| `POWERBAY_NO_RESTORE` | With the value `1`, it does not restore the queue or the position of the previous session. |
| `POWERBAY_NO_UPDATE_CHECK` | With the value `1`, it does not check for a new version at startup. |
| `tools\yt-dlp.exe` | The app looks for `yt-dlp` in `tools\` next to the executable, then in the same folder and finally on the `PATH`. |
| `ytdlp.path` setting | Your own path to `yt-dlp.exe`, stored in the `settings` table of `library.db`. It takes priority over the others. |

### Spotify

1. At [developer.spotify.com](https://developer.spotify.com/dashboard) create an app and add this Redirect URI: `http://127.0.0.1:53682/callback`.
2. In **Menu → Accounts**, paste the Client ID and the Client Secret and tap **Connect**. The app validates the credentials before hiding the fields. Once you are signed in, the **Spotify library** button next to the **Library** title opens your playlists.
3. In development mode, Spotify requires Premium for the app owner and allows up to five users. Search returns at most 10 results per request.

### TIDAL

1. At [developer.tidal.com](https://developer.tidal.com) create an app and register the Redirect URI `http://127.0.0.1:53683/callback`.
2. In **Menu → Accounts**, paste the Client ID. There is no secret: the login uses PKCE and happens in the browser. Once you are signed in, the **TIDAL library** button next to the **Library** title opens your playlists.
3. Scopes it requests: `user.read collection.read playlists.read search.read`. TIDAL tracks do not carry cover art yet.

The client secret and the session tokens are stored encrypted with DPAPI, tied to your Windows user. The Client ID is stored in plain text.

## FAQ

**Does Spotify or TIDAL music play directly?** No. Both provide metadata and playlists. The audio comes from `yt-dlp` and goes through the PowerBay engine. TIDAL only allows playback through its Player SDK and PowerBay does not use unofficial routes.

**Where is my data?** In `%LOCALAPPDATA%\PowerBay` (or in `POWERBAY_DATA`). The library and settings are in `library.db`. To start from scratch, close the app and delete that folder.

**Why does an online track say `yt-dlp` is missing?** Because it cannot find it. Copy `yt-dlp.exe` to `tools\` next to `PowerBay.exe` or put it on the `PATH`. The app does not download it on its own.

**What about high-resolution audio?** In exclusive mode, PowerBay tries sample rate and format with the device and only accepts those it takes without conversion. If it cannot, it goes back to shared and tells you. The bar under the cover art shows the real quality of the file.

**Is there a macOS or Linux version?** No. The core uses WASAPI and the app targets Windows. The UI is Avalonia, so the platform change lives in the core, not in the interface.

**Is it a clone of Poweramp?** This is an academic project inspired by the behavior of the Android player. No code, brand or text from that app was ported. PowerBay's icons and visual identity are its own.

**What licenses do the dependencies have?** FFmpeg, soxr, projectM and TagLibSharp are LGPL and dynamically linked. The rest is MIT, Apache or similar. The full table is in [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).

## Development

Requirements: Visual Studio with C++ (MSVC, CMake and Ninja), vcpkg in `_work\vcpkg` and the .NET 10 SDK.

```powershell
# core (x64 or x86); on x64 it also runs ctest
tools\build-core.cmd x64

# app and .NET tests
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx
```

Layout:

- `core/`: C++20 audio engine with a C API.
- `src/`: `Core.Interop` (P/Invoke), `PowerBay.Library` (SQLite, scanning, tags), `PowerBay.Playback` (queue and control), `PowerBay.Streaming` (Spotify, TIDAL, yt-dlp) and `PowerBay.App` (Avalonia).
- `tests/`: .NET and core tests.
- `data/`: equalizer and visualizer presets.
- `docs/`: architecture and integrations.

Want to help? Read [CONTRIBUTING.md](CONTRIBUTING.md) (in Spanish); each version's changes are in [CHANGELOG.md](CHANGELOG.md).
