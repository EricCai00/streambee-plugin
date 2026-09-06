# Local toolchains

Use the following toolchain installations on this Windows machine. Do not rely
on the system defaults: the default `java` currently resolves to Java 17, and
the default `dotnet` may not discover the required SDK.

- Java 21 home: `C:\Users\Eric\.mbrc-tools\jdk-21\jdk-21.0.12.1+1`
- Java executable: `C:\Users\Eric\.mbrc-tools\jdk-21\jdk-21.0.12.1+1\bin\java.exe`
- .NET SDK home: `C:\Users\Eric\.mbrc-tools\dotnet10`
- .NET executable: `C:\Users\Eric\.mbrc-tools\dotnet10\dotnet.exe`
- Required .NET SDK version: `10.0.301`

For PowerShell commands that need both toolchains, initialize the current
process with:

```powershell
$env:JAVA_HOME = 'C:\Users\Eric\.mbrc-tools\jdk-21\jdk-21.0.12.1+1'
$env:DOTNET_ROOT = 'C:\Users\Eric\.mbrc-tools\dotnet10'
$env:PATH = "$env:JAVA_HOME\bin;$env:DOTNET_ROOT;$env:PATH"
```

Invoke the executables by their absolute paths when a clean, deterministic
environment is preferable.

## Development versioning

- Set `VersionPrefix` in `Directory.Build.props` to the target stable version,
  for example `2.1.1`, and set `VersionSuffix` to `devN` without a leading
  hyphen. MSBuild then produces `2.1.1-dev1`, `2.1.1-dev2`, and so on.
- For the same stable base version, start at `dev1` and increment `N` for each
  new deployable development iteration. Rebuilding unchanged sources keeps the
  same `devN` value.
- Keep the paired plugin and Android app on the same `X.Y.Z-devN` version.
- The paired Android development build may retain its production application ID
  for an in-place update; a side-by-side `.dev` app is not required.
- A formal release removes `VersionSuffix`. Start again at `dev1` when
  development moves to the next stable base version.

## GitHub release publishing

- When asked to publish the Android app or MusicBee plugin as a GitHub Release,
  build and package the release artifacts in the local workspace, then upload
  those exact local files with `gh release create` or `gh release upload`. Do
  not trigger or rely on GitHub Actions, GitHub-hosted runners, or GitHub's
  online build/packaging workflow to produce release binaries.
- For the plugin, use the local Release toolchain with
  `.\build.ps1 -Configuration Release`, create the installer/ZIP and release
  metadata locally, verify the hashes and any required release signature, and
  upload the local artifacts. If local NSIS tooling or release-signing
  credentials are unavailable, report the blocker; do not fall back to a
  GitHub-hosted build.

## Local MusicBee plugin deployment

For routine local plugin development, do not run the installer after every
change. Once MusicBee has fully exited, update the installed plugin by copying
these three build artifacts into the active MusicBee `Plugins` directory:

- `mb_remote.dll`
- `mbrc_core.dll`
- `mbrc-helper.exe`

Treat those files as one deployment set so the managed shim, native core, and
helper stay in sync. Restart MusicBee after copying and verify the changed
behavior there.

Use the NSIS installer only when explicitly validating the packaged release,
installer/uninstaller behavior, first-time installation, or legacy-file
cleanup. A normal local upgrade does not require uninstalling the previous
version first; the three same-named files are replaced in place.
