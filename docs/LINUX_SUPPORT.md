# Linux Support

> **Guides:** install and run a release build →
> [LINUX_USER_GUIDE.md](LINUX_USER_GUIDE.md). Build from source with .NET 11 GA
> (and remove preview/RC SDKs first) → [LINUX_DEVELOPER_GUIDE.md](LINUX_DEVELOPER_GUIDE.md).

Linux is served by **`VardyParty.Linux`**: the shared .NET MAUI XAML homepage
(`VardyParty.HomeUi`) drawn by the Avalonia 12 preview MAUI backend, with Auth0
device-code/QR sign-in and **LibVLC playback**. With `EmbeddedLinuxVideo` on
(default), LibVLC software frames (RV32 callbacks) composite into an Avalonia
`Image` (`VideoHostView`) so MAUI chrome paints **on** the picture — same
feel as Windows/Android. If compositing fails at runtime (or the switch is
off), libvlc opens its own native window and the same chrome stays in-app as
companion UI. Shared policy lives in `PlaybackChromePresenter` /
`PlayerOverlayFormatter` / `PlayerChromeText` / `ScoresTickerText`.

```mermaid
flowchart LR
  XAML["HomeUi XAML"] --> Avalonia["Avalonia MAUI backend"]
  Avalonia --> Chrome["In-page playback chrome"]
  Avalonia --> Host["VideoHostView Image / LibVLC callbacks"]
  Avalonia --> Skia["Skia on Linux / WSL"]
```

Deep dive: [architecture/homepage-maui-avalonia.md](architecture/homepage-maui-avalonia.md).

The Linux head targets **net11.0**. A .NET 10 SDK (Ubuntu apt or an old
`~/.dotnet`) fails with `NETSDK1045`. Use the **.NET 11 GA SDK**, same
band as the Windows MAUI head: `11.0.100` or later.

## Install the .NET 11 SDK (Ubuntu)

Do **not** retarget the repo to net10. Install the .NET 11 SDK locally so it
does not fight distro packages.

```bash
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
chmod +x /tmp/dotnet-install.sh
/tmp/dotnet-install.sh --channel 11.0 --install-dir "$HOME/.dotnet"
```

To pin the same SDK as `global.json` / CI:

```bash
/tmp/dotnet-install.sh --version 11.0.100 --install-dir "$HOME/.dotnet"
```

Remove any preview / RC .NET 11 SDKs first — see
[LINUX_DEVELOPER_GUIDE.md → Removing preview / RC .NET](LINUX_DEVELOPER_GUIDE.md#removing-preview--rc-net).

Put that host **first** on `PATH` (otherwise `/usr/lib/dotnet` 10.x wins):

```bash
echo 'export DOTNET_ROOT="$HOME/.dotnet"' >> ~/.bashrc
echo 'export PATH="$HOME/.dotnet:$PATH"' >> ~/.bashrc
source ~/.bashrc
```

Check:

```bash
which dotnet
dotnet --version    # 11.0.100… not 10.0.x
dotnet --list-sdks
```

Official downloads: <https://dotnet.microsoft.com/download/dotnet/11.0>.
Scripted install: <https://learn.microsoft.com/en-us/dotnet/core/install/linux-scripted-manual>.

## Run the Linux head

The `maui-tizen` workload carries the plain-TFM MAUI SDK on Linux. You do
**not** need the `android` workload to run the Linux head — but you must
pin HomeUi to `net11.0` in the **environment**, not rely on the Linux
head's `ProjectReference` pin alone. HomeUi on Linux defaults to
`net11.0;net11.0-android` (so APK-from-Linux restore has the android TFM),
and restore evaluates HomeUi with those defaults regardless of the
`ProjectReference` `AdditionalProperties` — a plain
`dotnet run --project VardyParty.Linux/...` therefore fails with
NETSDK1147 ("workloads must be installed: android") when the android
workload is absent. CI's build-linux job, the unit-test job and
`scripts/launch-linux-app.ps1` all use the same fix: set
`HomeUiTargetFrameworks=net11.0` for restore AND build so HomeUi's android
target never enters the Linux build graph.

```bash
dotnet workload install maui-tizen --version 11.0.100.1
dotnet restore VardyParty.Linux/VardyParty.Linux.csproj -p:HomeUiTargetFrameworks=net11.0
dotnet run --project VardyParty.Linux/VardyParty.Linux.csproj -c Release --no-restore -p:HomeUiTargetFrameworks=net11.0
```

> Pass the pin as `-p:` per command — do NOT `export HomeUiTargetFrameworks`
> into your shell. A lingering export silently drops HomeUi's android target
> from every later Android build in that shell (Linux/WSL evaluation only)
> and fails restore with cryptic NETSDK1005/1147 errors. `package-android.ps1`
> neutralises the variable defensively, but plain `dotnet build` commands
> won't.

For video playback:

```bash
sudo apt install vlc libvlc-dev
```

### Stream audio (WSL + Ubuntu)

LibVLC and SoundFlow (UI sounds) share Pulse/ALSA. Policy:

| Knob / behaviour | Detail |
|------------------|--------|
| `--aout` | Default **`pulse`** on both WSL and native Ubuntu (PipeWire-as-Pulse). Override with `VARDYPARTY_LINUX_VLC_AOUT=pulse\|alsa\|any`. Never `--no-audio`. Prefer `alsa` only when Pulse is absent; `any` is diagnostic (can pick exclusive ALSA / wrong module → crackle or one-shot silence). |
| Caching | Instance `--network-caching=3000` + `--live-caching=3000`, per-media `:network-caching=3000` (live HLS underrun cushion). |
| SoundFlow yield | `PlaybackAudioSession` yields the UI device **before** LibVLC session create/Play; `AttachLibVlcAsync` then awaits a 75 ms Pulse handoff settle (`Task.Delay`, not `Thread.Sleep` in `YieldDevice`) and recovers after Close. |
| `SetAudioOutput` | Not called before Play (early pulse load raced Stop/demux on WSL). |
| Track ensure | On `Playing`, unmute/volume 100 and select the first real audio track if LibVLC started with track `-1`. |
| Diagnostics | Startup logs `LinuxPlatformProbe.DescribeAudioEnvironment()` (`aout`, WSL, `PULSE_SERVER`, `XDG_RUNTIME_DIR`). Filter logs for `aout` / `pulse` / `audio`. |

#### Field verify (WSL + Ubuntu)

1. Play a live/CDN stream; confirm audible audio (not silent / not crackling for the whole clip).
2. Close playback; confirm UI sounds (focus tick / select) work again.
3. If audio is still wrong: try `VARDYPARTY_LINUX_VLC_AOUT=alsa` then `any`, and confirm `pactl info` shows a default sink. Capture lines containing `aout` / `pulse` / `Playback audio state`.
4. Confirm Close stays responsive under load (no UI-thread libvlc).

Phase 3b code hardening is on the PR tip; **live WSL/Ubuntu acceptance still needs a machine with Pulse/WSLg**.

### Snap: libvlc start-up and `plugins.dat`

The snap stages the libvlc plugins with `stage-packages`, which does not run dpkg triggers, so
the plugin cache (`plugins.dat`) that a normal VLC install gets from `libvlc-bin` is missing, and
the squashfs is read-only so libvlc cannot write one. Without it the first `libvlc_new` of every
run opens all ~375 plugins through the FUSE-mounted snap (`snapfuse` under WSL). Measured on an
idle WSL2 Ubuntu 24.04 box: about 10 s cold, 2.7 s warm, 1.75 s with a cache. A busy box (VPN,
stream probes) takes longer, and the old 15 s cut-off then disabled playback for the whole run
(Vardy-Party/Client#252). What the Client does about it:

- Both snap jobs in `cd.yml` write a `plugins.dat` into the snap (part `vlc-plugin-cache`,
  `scripts/snap-vlc-cache.sh`, Client#262). It only speeds up the start, so a missing or failing
  generator warns and the build carries on; each job then warns if the built snap has no cache.
  On a CD-built x64 snap, libvlc loaded the cache on a real machine. For arm64 only the build log
  is checked (cache written, `plugins.dat present`); it has not run on a device.
- `LinuxVideoPlayerService` starts libvlc in the background at app start (`WarmUp`) and waits for
  a slow start (hard cap 120 s) instead of abandoning it at 15 s. If it still cannot start, the
  player result is `Video player unavailable: ...` and the stream flow stops (no retries, no
  "failed" reports) and shows that message.
  Closing the dialog or the player cancels the wait for libvlc (the start itself keeps going).

Field verify on a snap build: `grep "LibVLC" ~/.config/VardyParty/logs/vardyparty-*.log` should
show `LibVLC initialized successfully` before any stream is opened. Without a shipped cache a cold
start can take 10 s or more and logs `still initialising` after 15 s; that is expected until the
plugin cache is shipped, and playback still starts once it finishes.

### Fullscreen playback

Host/window fullscreen (Avalonia `WindowState.FullScreen`) - not LibVLC-only -
so in-page chrome stays visible over the composited picture.

| Action | How |
|--------|-----|
| Enter / exit | Menu **Fullscreen** / **Exit fullscreen**, or **F11** |
| Escape | Dismiss chrome layers (menu -> info -> scores) -> **exit fullscreen** -> close playback |
| Close / match toast | Float on the composited picture (no reserved strip). Escape and menu Exit remain fallbacks |

WSLg: fullscreen can be flaky under Weston/RDP. Set `VARDYPARTY_LINUX_FULLSCREEN_AS_MAXIMIZED=1` to enter Maximized instead. Standalone libvlc-own-window fallback still supports host fullscreen for the app window; the separate video window is unchanged.

From Windows/WSL, `scripts/launch-linux-app.ps1` builds and launches the
Linux head inside WSLg. That script calls `$HOME/.dotnet/dotnet` directly,
so step 1 is enough even if `which dotnet` is still 10. It pins
`HomeUiTargetFrameworks=net11.0` itself (no android workload needed) and, if
NETSDK1147 still surfaces, prints the fallback remedy
(`dotnet workload install android`).

## Secrets (Auth0 / API)

Committed `VardyParty.Linux/appsettings.json` is a **template** (empty Auth0
Domain/ClientId/Audience and production API URLs). Builds must enrich it:

| Path | How secrets are injected |
|------|--------------------------|
| **CD snap jobs** | `.github/workflows/cd.yml` → `Generate appsettings.json for Linux` |
| **release.yml Linux** | `scripts/merge-appsettings-secrets.sh` from Actions secrets |
| **Local `launch-linux-app.ps1`** | Merges .NET user-secrets (same `UserSecretsId` as MAUI), then `git restore`s the template on exit |
| **Local `dotnet` with patch** | `-p:PatchAppSettings=true` on `VardyParty.Linux` (pwsh or bash merge) |

One-time local setup (same store as Android):

```bash
dotnet user-secrets set "Auth0:Domain" "your-tenant.auth0.com" --project VardyParty.Linux/VardyParty.Linux.csproj
dotnet user-secrets set "Auth0:ClientId" "your-client-id" --project VardyParty.Linux/VardyParty.Linux.csproj
dotnet user-secrets set "Auth0:Audience" "your-audience" --project VardyParty.Linux/VardyParty.Linux.csproj
# … Scope, CallbackScheme, RedirectUri, PostLogoutRedirectUri, TokenLeewaySeconds,
#   RequiredRoleClaimType, RequiredRole, Api:HeadlessBaseUrl — see docs/LOCAL_ANDROID_BUILD.md
```

Point this process at another deployment without editing the stored
`Api:HeadlessBaseUrl`: `VARDYPARTY_LINUX_API=local|preview|production` (reads
`Api:HeadlessBaseUrl-Local` or `Api:HeadlessBaseUrl-Preview`). Android packages
use `pwsh ./package-android.ps1 -Api preview` instead. Debug Windows uses
`VARDYPARTY_DEBUG_API`. Details: [LOCAL_ANDROID_BUILD.md](LOCAL_ANDROID_BUILD.md).

Or pass `-p:PatchAppSettings=true` on restore/run after the secrets exist:

```bash
dotnet run --project VardyParty.Linux/VardyParty.Linux.csproj -c Release \
  -p:HomeUiTargetFrameworks=net11.0 -p:PatchAppSettings=true
git restore VardyParty.Linux/appsettings.json
```
