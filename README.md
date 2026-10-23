[![CI](https://github.com/EricCai00/mbrc-plugin/actions/workflows/ci.yml/badge.svg)](https://github.com/EricCai00/mbrc-plugin/actions/workflows/ci.yml)
[![License: GPL v3](https://img.shields.io/github/license/EricCai00/mbrc-plugin.svg)](LICENSE)

<p align="center">
  <a href="https://github.com/EricCai00/mbrc-plugin">
    <img src="docs/assets/logo.png" alt="StreamBee Plugin logo" width="88" height="88" />
  </a>
</p>

<h1 align="center">StreamBee Plugin</h1>

<p align="center">
  The Windows-side companion for the
  <a href="https://github.com/EricCai00/mbrc">StreamBee Android app</a>.
  It exposes MusicBee remote control, library browsing, and secure-by-scope local audio streaming
  to compatible clients on the same LAN.
  <br />
  <a href="https://github.com/EricCai00/mbrc-plugin/releases"><strong>Releases</strong></a>
  ·
  <a href="https://github.com/EricCai00/mbrc-plugin/issues">Report an issue</a>
  ·
  <a href="docs/protocol.md">Protocol reference</a>
</p>

This repository is a community fork of
[MusicBee Remote Plugin](https://github.com/musicbeeremote/mbrc-plugin). The plugin remains
compatible with the established newline-delimited JSON protocol while adding the services needed
for StreamBee's on-device playback mode.

## What it does

- Runs the TCP command server used for MusicBee playback control, library browsing, queues,
  playlists, ratings, outputs, discovery, and notifications.
- Serves MusicBee library and playlist files to StreamBee over a companion HTTP endpoint on the
  command port plus one.
- Supports `GET`, `HEAD`, and single byte-range requests so Android Media3 can seek efficiently.
- Restricts streaming to files present in the current MusicBee library or one of its playlists and
  applies the same client-address filter as the command server.
- Exposes track artwork, local MusicBee artist pictures, favorite state, lyrics, and completed-play
  reporting for phone playback.
- Includes language and read-only loved-track metadata plus album genre and year in library track
  responses.
- Reports qualifying StreamBee plays back to MusicBee, updating Play Count and Last Played and
  optionally using MusicBee's configured Last.fm account.
- Returns synchronized, unsynchronized, cached, or provider-supplied lyrics without changing
  MusicBee's current desktop track.
- Includes MusicBee Genre Category metadata in library responses.
- Handles playlist-only files and MP4/M4A content stored behind an ID3 header in an `.mp3` file.

## StreamBee Plugin 2.1.0 highlights

- Authorizes audio paths found only in MusicBee playlists and refreshes the stream allow-list with
  library changes.
- Adds asynchronous lyrics lookup through verified MusicBee lyrics-provider plugins, with polling
  support for pending provider results.
- Prefers synchronized lyrics, then unsynchronized lyrics, then MusicBee's provider/cache result.
- Adds the `/played/` operation used by StreamBee playback history and optional Last.fm scrobbling.
- Adds MusicBee Genre Category mappings to the `browsegenres` response and versions the associated
  cache key so upgrades cannot retain stale rows.
- Improves range streaming, cover/favorite/lyrics endpoints, MIME detection, and malformed-path
  isolation.

## Requirements

- Windows with MusicBee 3.1 or newer.
- .NET Framework 4.8.
- The [StreamBee Android app](https://github.com/EricCai00/mbrc/releases) on the same local network.

## Installation

### Installer

When a packaged release is available:

1. Download `streambee_plugin_X.Y.Z.exe` from
   [Releases](https://github.com/EricCai00/mbrc-plugin/releases).
2. Run the installer and let it detect MusicBee.
3. Restart MusicBee.
4. Confirm the plugin appears under **Edit > Preferences > Plugins**.

### Manual ZIP installation

1. Download and extract `streambee_plugin_X.Y.Z.zip`.
2. Copy these files into the MusicBee `Plugins` directory:
   - `mb_remote.dll`
   - `mbrc_core.dll`
   - `mbrc-helper.exe` (optional, used for firewall/update helper operations)
3. Restart MusicBee.

Common plugin directories include:

- Regular installation: `C:\Program Files (x86)\MusicBee\Plugins\`
- Microsoft Store installation: the MusicBee package's LocalCache/Roaming `Plugins` directory

If the latest commit has not been packaged yet, build it from source using the instructions below.

## Network and security model

The command server listens on the configured port, commonly `3000`. The audio and app-playback HTTP
service listens on the following port, commonly `3001`. The firewall helper opens both adjacent
ports when it updates the compatibility firewall rule.

The HTTP service is intended for a trusted local network. It is not encrypted and has no independent
login layer; access is limited by the configured client filter and the library/playlist path
allow-list. **Do not expose or port-forward either port to the public internet.**

## Architecture

```text
mbrc-plugin/
├── packages/
│   ├── mbrc-core/      Rust core: server, dispatch, caches, protocol, FFI
│   ├── mbrc-wire/      Wire codec and handshake
│   ├── mbrc-discovery/ UDP multicast discovery
│   ├── mbrc-capture/   Capture and replay tooling
│   ├── mbrc-release/   Signed update-manifest verification
│   ├── mbrc-helper/    Firewall and staged-update helper
│   └── plugin/         C# MusicBee API shim and audio HTTP service
├── tests/
│   ├── csharp/         xUnit tests for the MusicBee shim
│   └── golden/         Committed protocol traces
└── tools/
    ├── mbrc-cli/       Headless protocol client
    └── api-debugger/   Tauri/Vue protocol debugger
```

The Rust core ships as `mbrc_core.dll`. The C# MusicBee shim and its managed dependencies are bundled
into `mb_remote.dll` with Costura; the native core and helper remain side-by-side files.

## Building

### Prerequisites

- Visual Studio 2022 or newer with the .NET Framework 4.8 targeting pack and C++ build tools.
- .NET SDK specified by `global.json`.
- Rust toolchain specified by `rust-toolchain.toml`, including `i686-pc-windows-msvc`.

### Commands

```powershell
# Full Rust + C# release build
.\build.ps1

# C# solution only
.\build-msbuild.ps1

# Debug build; also deploys to MusicBee when configured by the script
.\build-msbuild.ps1 -Configuration Debug
```

```bash
# C# tests
dotnet test tests/csharp/MusicBeeRemote.Core.Tests.csproj

# Rust tests for the shipping target
cargo test --workspace --target i686-pc-windows-msvc

# Formatting checks
dotnet format --verify-no-changes
cargo fmt --all -- --check
```

## Versioning and releases

Keep the paired plugin and Android app on the same release version. The plugin version is
centralized in `Directory.Build.props` (use `VersionSuffix` only for development builds):

```xml
<VersionPrefix>2.4.0</VersionPrefix>
```

The C# assemblies and `mbrc-helper.exe` inherit that value. Before publishing, update
`Directory.Build.props` and `CHANGELOG.md`, commit, and build locally with
`./build.ps1 -Configuration Release`. Set `DOTNET_ROOT` to use the MSBuild bundled with the
configured .NET SDK; otherwise the script discovers Visual Studio MSBuild.

Package the locally built installer, ZIP, checksums, and signed manifest, verify them, then
upload those exact files with `gh release create` or `gh release upload` for the matching
`vX.Y.Z` tag. Keep the automatic Release workflow disabled while pushing that tag and publishing;
do not use GitHub-hosted builds to produce the release binaries.

## License and upstream

The plugin is licensed under [GPLv3](LICENSE). StreamBee Plugin builds on the original MusicBee Remote
Plugin by Konstantinos Paparas and its contributors; original copyright and license notices remain
in the source tree.

MusicBee is a separate product and is not affiliated with this repository.
