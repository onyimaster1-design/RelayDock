# RelayDock

**Paste a link. Pick your Android device. Done.**

RelayDock is a native Windows desktop app that downloads a file from a direct link using parallel HTTP range requests, then pushes it straight to an Android phone or tablet over ADB (`adb push` semantics) and deletes the temporary copy from the PC.

![Transfer page after a completed delivery](docs/docs-transfer-delivered.png)

## What it does

1. **Fetch** — reads the link, works out the file name and size, checks free disk space, and splits the file into byte ranges fetched over up to 32 parallel connections (16 by default).
2. **Stage** — writes segments into `%LOCALAPPDATA%\RelayDock\temp` while showing progress, speed and ETA.
3. **Push over ADB** — sends the finished file directly to the selected device with the ADB sync protocol (the same wire protocol `adb push` uses), reporting byte-level progress.
4. **Clean up** — deletes the local staging file as soon as the push finishes (or fails / is canceled), then optionally asks Android's media scanner to index the new file.

Each job is queued and shows separate **Download** and **Push to Android** stage indicators. Finished jobs can be removed, and the History page keeps the last 250 attempts on the PC with one-click **Send again** and **Copy device path**.

### Screenshots

| Settings | History |
| --- | --- |
| ![Settings page](docs/docs-settings.png) | ![History page](docs/docs-history.png) |

| Empty queue | Typical transfer result |
| --- | --- |
| ![Transfer page with an empty queue](docs/docs-transfer-empty.png) | ![Delivered transfer](docs/docs-transfer-delivered.png) |

## Features

- **Parallel range downloader** with per-segment resume and retries, `If-Range` validation, ETag / Last-Modified consistency checks, and file size verification.
- **Graceful fallbacks** for servers without range support, servers that lie about `Accept-Ranges`, unknown-length streams, redirected URLs, UTF-8 `Content-Disposition` file names, and rate-limited servers.
- **Clear errors** in plain language (offline, DNS failure, 404, 403, 5xx, disk full, unsupported URL scheme, ADB not found, device disconnected, push interrupted).
- **Device panel** showing the connected device, model/serial, storage free space, and a live ADB status footer. Devices are refreshed automatically, and you can refresh manually.
- **Collision-safe pushes** — if `/sdcard/Download/video.mp4` already exists, the new file is saved as `video (1).mp4` (then `video (2).mp4`, and so on) instead of overwriting. This matches what `adb push` leaves behind, but with a predictable name.
- **Partial push cleanup** — if a push is canceled or the device drops mid-push, RelayDock removes the incomplete file from the device.
- **No leftover staging files** — temp files are deleted after success, cancel or failure; leftovers from a crash are cleaned on the next launch. Closing the window during an active transfer asks for confirmation, cancels the job, waits for cleanup, then exits.
- **Settings** — connections presets (4 / 8 / 16 / 24 / 32), default destination folder on the device (with presets for Downloads, Movies, Pictures, DCIM, Music, Documents), optional custom `adb.exe` path, and the media-scan toggle. Settings are saved automatically.
- **Self-contained** — the published `RelayDock.exe` bundles the .NET 8 runtime and WPF; the target PC only needs an existing `adb.exe` (Android SDK platform-tools) or USB/wireless debugging already configured.

## Quick start (published build)

Download `RelayDock-1.0.0-win-x64.zip` from the [latest release](https://github.com/onyimaster1-design/RelayDock/releases/latest), unzip it, and run `RelayDock.exe` — or build it yourself with `RelayDock\scripts\publish.ps1` (output lands in `RelayDock\dist\`).

1. Connect an Android device: enable **Developer options → USB debugging**, approve the RSA prompt, and confirm `adb devices` lists it. Wireless debugging (pairing + `adb connect`) also works.
2. Paste a **direct** file link (one that ends in the file itself, not a web page), choose the device and destination folder, then press **Download & push**.
3. Watch the stage indicators; when the card reads **Delivered**, the file is on the device at the path shown.

### Where ADB is found

RelayDock does not bundle `adb.exe`. It looks in this order:

1. The path configured in **Settings** (an `.exe` or its folder; `adb` on `PATH` is also accepted).
2. `platform-tools\adb.exe` or `adb.exe` next to `RelayDock.exe`.
3. `%RELAYDOCK_ADB%`.
4. `%ANDROID_HOME%\platform-tools\adb.exe`, then `%ANDROID_SDK_ROOT%\platform-tools\adb.exe`.
5. `%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe`.
6. `C:\platform-tools\adb.exe`.
7. `adb.exe` on `PATH`.

The Settings page shows which `adb.exe` was picked and its version, and lets you override it or reset to auto-detect. If a custom path doesn't contain a working `adb.exe`, RelayDock reports that instead of silently falling back.

## Where data lives

| Path | Purpose |
| --- | --- |
| `%LOCALAPPDATA%\RelayDock\settings.json` | Connections, default destination, ADB path, media-scan toggle |
| `%LOCALAPPDATA%\RelayDock\history.json` | Last 250 transfer attempts (newest first) |
| `%LOCALAPPDATA%\RelayDock\temp\*.part` | Transient staging files; emptied automatically |
| `%LOCALAPPDATA%\RelayDock\logs\relaydock.log` | Diagnostic log (rotates to `relaydock.log.old` at 2 MB) |

## Building from source

Requirements: Windows 10/11 x64 and the .NET 8 SDK (the scripts use `%LOCALAPPDATA%\RelayDockBuild\dotnet\dotnet.exe` when present, otherwise `dotnet` on `PATH`).

```powershell
# Build the app and run the Core test suite
.\RelayDock\scripts\build.ps1

# Publish a self-contained single-file executable into RelayDock\dist
.\RelayDock\scripts\publish.ps1
```

Manual equivalents:

```powershell
# Run the GUI from a framework-dependent build (needs the .NET desktop runtime or DOTNET_ROOT)
dotnet run --project RelayDock\src\RelayDock\RelayDock.csproj -c Release

# Core tests (live device tests run automatically when an authorized device is attached)
dotnet run --project RelayDock\tests\RelayDock.Tests\RelayDock.Tests.csproj -c Release
```

There are no NuGet dependencies; everything is built from the .NET SDK and WPF.

### Tests

`RelayDock/tests/RelayDock.Tests` is a small console test harness covering:

- HTTP downloads against a local test server: parallel range requests, redirects, servers without range support, servers lying about `Accept-Ranges`, `HEAD` rejected falling back to a GET range probe, unknown-length streams, empty files and UTF-8 `Content-Disposition` names, interrupted-range resume, HTTP error messages, and cancellation leaving no staging file.
- ADB: `adb version`, sync rejects/accepts, and — when a live authorized device is attached — a real push with collision naming and remote SHA-256 verification, plus cleanup of the test file.

In this environment all 15 tests pass, including the live tests on a Samsung Galaxy A55 (`SM-A556B`) connected over wireless ADB.

The GUI itself was verified end-to-end against a throttled local range server and the same live device: 64 MiB in 16 parallel range GETs (about 20 MB/s against a ~20 MB/s aggregate cap), pushed via ADB, and SHA-256 matched on the device. Verified flows include collision rename to `name (1).ext`, cancel (staging file removed), retry, close-during-transfer cleanup, copy path, send again, remove/clear history, settings persistence, and a final transfer through the published single-file `RelayDock.exe` without `DOTNET_ROOT` set. The screenshots in `docs/` come from that published build.

## Project layout

```
RelayDock/
  RelayDock.sln
  src/
    RelayDock.Core/            Reusable engine, no WPF dependency
      Download/                DownloadService, filename resolution, models
      Adb/                     AdbService, ADB sync protocol client, remote path helpers
      Storage/                 Settings + history persistence
      Util/                    Logging, paths, formatting, error text
    RelayDock/                 WPF app (net8.0-windows)
      ViewModels/              MainViewModel, JobItem, items, computed brushes
      Views/                   TransferView, HistoryView, SettingsView
      Themes/Theme.xaml        Palette, control templates, styles
      Assets/                  App icon
  tests/RelayDock.Tests/       Console test harness + local HTTP test server
  scripts/                     build.ps1, publish.ps1
  dist/                        Published single-file RelayDock.exe (+ zip)
  docs/                        Screenshots used by this README
```

## How it works

### Parallel downloader (`RelayDock.Core.Download.DownloadService`)

- Sends a `HEAD` first, falling back to a `GET` with `Range: bytes=0-0` when `HEAD` is rejected or incomplete, to determine the resolved URL, file name, total size, ETag, Last-Modified and range support.
- Splits the file into up to *N* contiguous segments of at least 1 MiB each. With 16 connections, any file of 16 MiB or more uses all 16.
- Downloads segments concurrently into the same pre-allocated `.part` file. Each segment retries transient failures (up to 6 times with backoff, and revalidates with `If-Range`), resumes from the last written byte if a connection drops, and sends bounded concurrency so rate-limited servers aren't hammered.
- If the server turns out not to honor ranges (returns `200`, wrong `Content-Range`, or mismatched ETag/length), the job restarts as a single resumable stream. Unknown-length responses use a plain append stream and are reported with bytes so far.
- After completion, the actual written length is compared with the expected size, and the staging file is renamed to the final name inside the temp folder before pushing.

### ADB push (`RelayDock.Core.Adb`)

`adb.exe push` suppresses its progress output when stdout/stderr are redirected, which makes byte-level progress impossible to report from a GUI. RelayDock therefore talks to the local ADB server directly over the same sync protocol `adb push` uses:

1. `host:transport:<serial>` selects the device.
2. `sync:` opens a sync session.
3. `SEND <remotePath>,0644` followed by `DATA` chunks (up to 64 KiB each) and `DONE` streams the file.
4. The client waits for `OKAY` and checks that the reported byte count matches the staged file.

`adb.exe` is still used for discovery, `devices -l`, device names, `df`, `mkdir -p`, collision checks and the media scan. The sync transfer runs over the same ADB server port (`ANDROID_ADB_SERVER_PORT` is honored, default 5037).

## Limitations and notes

- **Direct links only.** RelayDock fetches the URL with plain HTTP GET. It cannot solve DRM, log in to sites, handle cookies/JS challenges, or download from pages that require a browser session or are HLS/DASH manifests (`.m3u8` / `.mpd`). If a site gives you a normal browser download button rather than a file URL, copy the final file link instead.
- **No `adb.exe` bundled.** Android platform-tools are not redistributed with the app; install them or point Settings at an existing copy.
- **Wireless debugging is slower than USB**, and speed depends on Wi-Fi and how fast the device's `adbd` accepts data. `adb push` is inherently sequential on the device side, so push time is roughly file size ÷ device write speed. Parallel connections only speed up the download portion.
- **Staging disk space.** A transfer briefly needs free space on the PC equal to the file size in `%LOCALAPPDATA%\RelayDock\temp`; the check happens before downloading starts.
- **No download-only mode.** Every transfer pushes to a connected Android device; staging copies are never kept by design.
- **File metadata.** Files are pushed with mode `0644`. Modification timestamps are not preserved.
- **Very large files.** Sizes are handled as 64-bit integers, but servers must report a `Content-Length` (or a valid `Content-Range`) to use segmented downloading.
- **Settings scope.** Connections apply to new transfers; the destination folder preset is the default offered on the Transfer page. Each transfer can still pick a different device and folder.

## Troubleshooting

| Symptom | What to try |
| --- | --- |
| Sidebar says **NO DEVICE** | Plug the device in with USB debugging on, accept the RSA prompt, or run `adb connect <ip>:<port>` for wireless debugging; then press refresh. |
| **ADB not found** | Install Android SDK platform-tools and set the path in **Settings → ADB**, or place `platform-tools\adb.exe` next to `RelayDock.exe`. |
| Download is slow | Some servers cap each connection; try raising connections in Settings (up to 32). If the server doesn't support ranges, RelayDock falls back to one stream. |
| Link is a share page, not a file | RelayDock can only fetch direct file links; use the direct download URL from the site. |
| Push interrupted | Reconnect the device; RelayDock removes the partial remote file. Use **Retry** or **Send again**. |

---

RelayDock v1.0.0 — built with .NET 8 and WPF.
