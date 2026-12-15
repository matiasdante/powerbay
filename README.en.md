<div align="center">

[Español](README.md) | **English** | [Português](README.pt.md)

<img src="docs/media/banner.png" alt="PowerBay" width="720">

**A music player for Windows with its own audio engine: a 3 to 20-band equalizer, hi-res output, a MilkDrop visualizer and your local library first. Spotify, TIDAL and YouTube Music play directly through the same engine.**

<img src="docs/media/en/showcase.gif" alt="Demo: you search for a song, follow the synced lyrics, open the visualizer and tune the equalizer" width="720">

[![Latest version](https://img.shields.io/github/v/release/matiasdante/powerbay?style=flat-square&color=7c4dff&label=version)](https://github.com/matiasdante/powerbay/releases/latest)
![Windows 10+ x64](https://img.shields.io/badge/Windows-10%2B%20x64-7c4dff?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?style=flat-square)
![C++20](https://img.shields.io/badge/core-C%2B%2B20-00599c?style=flat-square)
![Rust](https://img.shields.io/badge/sidecars-Rust-b7410e?style=flat-square)
![MIT license](https://img.shields.io/badge/license-MIT-3da639?style=flat-square)

[Quick start](#quick-start) | [Showcase](#showcase) | [How it works](#how-it-works) | [Online music](#online-music) | [Configuration](#configuration) | [FAQ](#faq) | [Development](#development)

</div>

## Quick start

You need 64-bit Windows 10 (1809) or later and an internet connection during setup.

1. Download `PowerBay-<version>-x64-setup.exe` from [Releases](https://github.com/matiasdante/powerbay/releases) and run it. The installer downloads what is missing (audio libraries, the .NET 10 and C++ runtimes, the Spotify, TIDAL and YouTube Music sidecars, and `yt-dlp`), checks each file against its SHA-256 and does not ask for administrator rights.
2. Tap **Menu → Add music folder** and pick your folder. The scan runs in the background.
3. Double-click a song in **Songs**. With the **Sound** tab you adjust the equalizer while it plays.
4. Optional: in **Menu → Accounts** connect Spotify, TIDAL or YouTube Music to search and play their catalogs.

The installer is signed with a free certificate from the SignPath Foundation ([signing policy](#code-signing-policy)). SmartScreen may still warn while the installer builds reputation: click **More info → Run anyway**. Without internet or without accounts, the local library works the same.

## Showcase

<table>
  <tr>
    <td width="50%"><img src="docs/media/en/player.png" alt="Player with cover art, waveform as the seek bar and the real quality of the stream"><br><sub><b>Player.</b> Cover art, waveform as the seek bar and the real quality of the stream: format, bits, kHz, EQ and WASAPI.</sub></td>
    <td width="50%"><img src="docs/media/en/eq.png" alt="Sound tab with the equalizer on: preamp and ten bands with faders"><br><sub><b>Sound.</b> A 3 to 20-band equalizer with preamp, plus tabs for knobs (balance, stereo expand, tempo) and reverb.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/en/presets.png" alt="Preset picker searching the AutoEq catalog for Sennheiser HD 650, with the curve of each result"><br><sub><b>Presets.</b> Search the built-in ones, your own and over 10,000 AutoEq headphones, each with its curve.</sub></td>
    <td width="50%"><img src="docs/media/en/visualizer.webp" alt="projectM visualizer running a green and purple MilkDrop preset"><br><sub><b>Visualizer.</b> projectM with MilkDrop presets that rotate on their own, or the hand-drawn spectrum.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/media/en/menu.png" alt="Menu with accounts, lyrics and bookmarks, visualizer and appearance"><br><sub><b>Menu.</b> Accounts, lyrics and bookmarks, visualizer and appearance.</sub></td>
    <td width="50%"><img src="docs/media/en/accounts.png" alt="Spotify, TIDAL and YouTube Music accounts, not connected"><br><sub><b>Accounts.</b> Spotify, TIDAL and YouTube Music, each with a <i>Connect</i> button; the gear opens the advanced options.</sub></td>
  </tr>
</table>

> The screenshots show the app in English; you can switch to Spanish or Portuguese in **Menu → Appearance → Language**.

- **Local library.** MP3, FLAC, OGG, Opus, M4A, WAV, WavPack and APE. Tags with TagLib, cached cover art, favorites, quick access to what you played last, an editable queue and a tag editor.
- **Sound.** A graphic equalizer that runs from 3 to 20 bands, with preamp, tone, space and reverb, limiter, ReplayGain, crossfade, gapless playback and tempo change without changing the pitch. You import AutoEq `.txt` curves or pick one from the catalog.
- **Hi-res output.** Shared or exclusive WASAPI, resampling with soxr and dither only when the signal was processed. Unprocessed, the output is identical to the file.
- **Visualizer.** projectM with MilkDrop presets, or the hand-drawn spectrum.
- **Lyrics and bookmarks.** Synced LRC lyrics, from the file, the service or LRCLIB, and bookmarks inside the track.
- **Online music.** Spotify, TIDAL and YouTube Music with search, your personal library and direct streaming (hi-res FLAC on TIDAL, up to 320 kbps on Spotify Premium, Opus or AAC on YouTube Music). Everything goes through the same engine and the same equalizer.
- **Universal playlists.** Playlists that mix local tracks and tracks from Spotify, TIDAL and YouTube Music in a single order, plus creating playlists in your account on each service.
- **Three languages.** Español, English and Português, from **Menu → Appearance → Language** (applied on restart).
- **Real Windows.** Media keys, SMTC, tray and Dark, AMOLED and Light themes with accents.

## How it works

PowerBay is three pieces that talk across simple boundaries:

1. **The core** (`powerbaycore.dll`, C++20) decodes with FFmpeg, applies the audio chain and hands it to WASAPI. The order is fixed: preamp → equalizer → tone → space → reverb → limiter. The audio thread never calls into .NET.
2. **The app** (.NET 10 + Avalonia) decides *what* plays and *when*: library in SQLite, queue, playlists, repeat and shuffle. The core decides *how* it sounds. They talk across a C boundary.
3. **The sidecars** (`pb-spotify`, `pb-tidal` and `pb-youtube`, in Rust) are one process per service: they sign in, search, resolve the track and serve the audio from a local URL.

```
PowerBay (.NET 10 / Avalonia)
  ├─ pb-spotify.exe  ──► Ogg Vorbis ──┐
  ├─ pb-tidal.exe    ──► FLAC / AAC ──┼─► C++ core (FFmpeg → DSP → WASAPI)
  ├─ pb-youtube.exe  ──► Opus / AAC ──┤
  └─ yt-dlp.exe (fallback) ──► Opus ──┘
```

More design and decisions: [docs/architecture.md](docs/architecture.md). The sidecar contract is in [docs/sidecars.md](docs/sidecars.md).

## Online music

| Service | Sign-in | Audio | Lyrics |
| --- | --- | --- | --- |
| **Spotify** | **Connect** button, no developer portal | Ogg Vorbis, up to 320 kbps with Premium | Synced from Spotify, then LRCLIB |
| **TIDAL** | Code in the browser (Device Code), no Client ID | Hi-Res or Lossless FLAC, and AAC depending on the track | From TIDAL, then LRCLIB |
| **YouTube Music** | Google account in a built-in window, or `cookies.txt` from `⚙` | Opus 48 kHz or AAC | From YouTube Music, then LRCLIB |

The path of an online track:

1. In **Search** you pick the source (**All**, **Local**, **Spotify**, **TIDAL** or **YouTube**) and type. With a connected account it searches that catalog; without accounts, it falls back to YouTube with `yt-dlp`.
2. The service's sidecar resolves the track and serves the audio on `127.0.0.1`. The core opens it as just another track: it gets the equalizer, ReplayGain and gapless playback.
3. If the sidecar fails (a Spotify Free account, a service outage, more than 10 s of waiting), PowerBay marks it as degraded for 5 minutes, tells you on screen and finds the best equivalent on YouTube with `yt-dlp`.

**These are unofficial integrations.** PowerBay uses them from your machine and with your accounts, but a service can change its protocol and break them. When that happens the app does not close: it carries on with your local music and `yt-dlp`. Details in [docs/integrations.md](docs/integrations.md).

## Configuration

Everything is optional. Data lives in `%LOCALAPPDATA%\PowerBay` (the `library.db` database, the cover cache and certificates).

| Variable or setting | What it does |
| --- | --- |
| `POWERBAY_DATA` | Data folder instead of `%LOCALAPPDATA%\PowerBay`. Handy for separate profiles. |
| `POWERBAY_VOLUME` | Initial volume, from `0` to `1`. Useful for testing without surprises. |
| `POWERBAY_NO_RESTORE` | With value `1`, it does not restore the queue or position from the previous session. |
| `POWERBAY_NO_UPDATE_CHECK` | With value `1`, it does not check for a new version on startup. |
| `tools\yt-dlp.exe` | The app looks for `yt-dlp` in `tools\` next to the executable, then in the same folder, and finally on the `PATH`. |
| `ytdlp.path` setting | Your own path to `yt-dlp.exe`, stored in the `settings` table of `library.db`. It takes priority over the rest. |

### Accounts

Everything happens in **Menu → Accounts**. Each service has a **Connect** button and a `⚙` gear with the advanced options.

- **Spotify.** Tap **Connect** and follow the sign-in. Once signed in, the **Spotify** tab of **Library** shows your playlists and favorites. Direct audio needs **Spotify Premium**: with a Free account the track is resolved with `yt-dlp`.
- **TIDAL.** Tap **Connect**: the app shows a code and opens `link.tidal.com` in the browser. You do not need to create an app or paste a Client ID.
- **YouTube Music.** Tap **Connect** and sign in with Google in the built-in window (it uses WebView2). If you prefer, load a `cookies.txt` from `⚙`.

Sessions and tokens are stored encrypted with DPAPI, tied to your Windows user. To sign out, go back to **Menu → Accounts** and tap **Sign out**.

## FAQ

**Do Spotify, TIDAL and YouTube Music play directly?** Yes. Each service has a Rust sidecar that signs in with your account and hands the audio to the PowerBay engine, so it goes through the same equalizer as your local music. With Spotify Free, or if a service fails, the track is resolved with `yt-dlp`.

**Do I need to create a developer app?** No. TIDAL connects with a code in the browser, YouTube Music with your Google account and Spotify with the **Connect** button.

**Are these official integrations?** No. They can stop working if a service changes its protocol. In that case PowerBay keeps going with your local music and `yt-dlp`, and tells you on screen.

**Where is my data?** In `%LOCALAPPDATA%\PowerBay` (or in `POWERBAY_DATA`). The library and settings are in `library.db`. To start from scratch, close the app and delete that folder.

**Why does an online track say `yt-dlp` is missing?** Because it cannot find it. The installer puts it in `tools\` next to `PowerBay.exe`; if it is gone, copy `yt-dlp.exe` there or put it on the `PATH`. The app does not download it on its own. Without it, the local library and the signed-in services work the same, but there is no fallback and no search without an account.

**What about high-resolution audio?** In exclusive mode, PowerBay tries sample rate and format with the device and only accepts those it takes without conversion. If it cannot, it goes back to shared and tells you. The badge under the waveform shows the real quality of the stream.

**Is there a macOS or Linux version?** No. The core uses WASAPI and the app targets Windows. The UI is Avalonia, so the platform change lives in the core, not in the interface.

**Is it a clone of Poweramp?** This is an academic project inspired by the behavior of the Android player. No code, brand or text from that app was ported. PowerBay's icons and visual identity are its own.

**What licenses do the dependencies have?** FFmpeg, soxr, projectM and TagLibSharp are LGPL and dynamically linked. The rest is MIT, Apache or similar. The full table is in [docs/THIRD_PARTY.md](docs/THIRD_PARTY.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

The installer (`PowerBay-<version>-x64-setup.exe`) and our own binaries (`PowerBay.exe`, `powerbaycore.dll` and the `pb-*.exe` sidecars) are signed in this repository's GitHub Actions pipeline ([release.yml](.github/workflows/release.yml)), only when publishing a `v*` tag built from the public source. Third-party libraries are not signed with this certificate.

- **Author, reviewer and approver:** [matiasdante](https://github.com/matiasdante).
- **Privacy:** see the [privacy policy](docs/PRIVACY.md).

## Development

Requirements: Visual Studio with C++ (MSVC, CMake and Ninja), vcpkg in `_work\vcpkg`, the .NET 10 SDK and, for the sidecars, the Rust toolchain.

```powershell
# core (x64 or x86); on x64 it also runs ctest
tools\build-core.cmd x64

# app and .NET tests
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx

# sidecars (one per service)
cargo build --release --manifest-path sidecars\pb-youtube\Cargo.toml
```

Layout:

- `core/`: C++20 audio engine with a C API.
- `src/`: `Core.Interop` (P/Invoke), `PowerBay.Library` (SQLite, scanning, tags), `PowerBay.Playback` (queue and control), `PowerBay.Streaming` (stream resolution, sidecars, yt-dlp) and `PowerBay.App` (Avalonia).
- `sidecars/`: `pb-spotify`, `pb-tidal` and `pb-youtube`, three independent Rust crates.
- `installer/`: Inno Setup script.
- `tests/`: .NET and core tests.
- `tools/`: build scripts and `pb-inspect`, a visual and accessibility audit CLI.
- `data/`: equalizer and visualizer presets.
- `docs/`: architecture, integrations, sidecars and licenses.

Want to help? Read [CONTRIBUTING.md](CONTRIBUTING.md); the changes of each version are in [CHANGELOG.md](CHANGELOG.md).
