# Linux user guide: install and run Vardy Party

This guide is for people who want to **run** the Linux client. To build it
from source, see [LINUX_DEVELOPER_GUIDE.md](LINUX_DEVELOPER_GUIDE.md). Design
notes and troubleshooting live in [LINUX_SUPPORT.md](LINUX_SUPPORT.md).

Everything here matches what `cd.yml` ships on the GitHub **Releases** page
(for example `3.5.1-b249`): for Linux that is **only** the two snaps (x64 and
ARM64), each with its `.minisig`, plus `minisign.pub`. The x64 snap is built on
`ubuntu-24.04` and the ARM64 snap natively on `ubuntu-24.04-arm`; CI's runtime
smoke test runs on Ubuntu 24.04 x64. Other distros are listed as examples and
are **not tested in CI**.

## What you need

| Need | Why |
|------|-----|
| A 64-bit Linux desktop (X11 or Wayland), Ubuntu 24.04 or newer recommended | The app is built on Ubuntu 24.04 (glibc of 24.04). Older distros may fail to start the binary. |
| LibVLC (VLC's library and plugins) | All video playback goes through LibVLC. The snap bundles it; a self-built publish needs it from your distro. |
| PulseAudio, or PipeWire with its Pulse layer | Stream audio uses `--aout=pulse` by default (see [audio](#audio)). |
| ICU and fonts (`libicu`, `fontconfig`, a font such as DejaVu) | .NET needs ICU; the UI needs fonts. Most desktop installs already have them. |
| Network access | Streams, sign-in and the Vardy Party API. |

You do **not** need the .NET SDK or runtime to run a release build: both
packages are self-contained.

## Option 1: snap (x64 or ARM64)

Each release on the GitHub **Releases** page carries
`VardyParty-linux-x64-v<version>+<build>.snap` (and
`VardyParty-linux-arm64-v<version>+<build>.snap` for ARM64), each with its
signature `…snap.minisig`, plus `minisign.pub`. The examples below use x64;
swap in `arm64` on ARM machines.

The snap is `base: core24`, `confinement: classic` and `grade: devel`, and
it bundles LibVLC and its codecs (`libvlc5`, `vlc-plugin-base`,
`libavcodec60`, `libpulse0`, X11 libraries, `libicu74`, DejaVu fonts…), so
you do not need VLC installed.

1. Install snapd if your distro does not ship it (Ubuntu does).
2. Optional but recommended: check the signature with
   [minisign](https://jedisct1.github.io/minisign/):

   ```bash
   minisign -Vm VardyParty-linux-x64-v<version>+<build>.snap -p minisign.pub
   ```

3. Install it. `--dangerous` is needed because the snap is not from the Snap
   Store; `--classic` because it uses classic confinement:

   ```bash
   sudo snap install --classic --dangerous ./VardyParty-linux-x64-v<version>+<build>.snap
   ```

4. Start **Vardy Party** from your app menu, or run `vardyparty`.

To upgrade, install the newer `.snap` the same way. To remove it:
`sudo snap remove vardyparty`.

## Option 2: run a self-built publish (no snap)

The snap is the supported way to install. Normal releases do **not** include a
Linux tarball. (`release.yml` can pack `VardyParty-linux-x64-<tag>.tar.gz` and
`VardyParty-linux-arm64-<tag>.tar.gz`, cross-published on x64 `ubuntu-24.04`,
but it only runs for a rare `v*` tag push or a manual run.) If you want to run
without snapd, build a self-contained publish from source as described in
[LINUX_DEVELOPER_GUIDE.md §9](LINUX_DEVELOPER_GUIDE.md#9-publish-a-self-contained-build),
then:

1. Install LibVLC. A self-built publish (or a `v*` tarball) uses **your
   distro's LibVLC**. These are the packages CI installs for its runtime test:

   ```bash
   # Ubuntu / Debian (tested in CI on Ubuntu 24.04)
   sudo apt update
   sudo apt install vlc libvlc-dev
   ```

   Other distros (not tested in CI; install VLC from your normal repositories):

   ```bash
   # Fedora (VLC comes from RPM Fusion)
   sudo dnf install vlc
   # Arch Linux
   sudo pacman -S vlc
   ```

2. Run the published binary:

   ```bash
   VardyParty.Linux/bin/Release/net11.0/linux-x64/publish/VardyPartyLinux
   ```

   Use the `linux-arm64` folder if you published with `-r linux-arm64`.

## First run

- Sign in with the QR code / device code shown on the home page.
- Playback opens inside the app window; the menu has **Fullscreen** (also
  **F11**). **Escape** closes menus, then leaves fullscreen, then closes
  playback.

## Only one Client at a time

Vardy Party keeps one set of settings and sign-in files per user account
(`~/.config/VardyParty`). If you start it while it is already running, the second
start prints a message on the terminal and exits (exit code 3) instead of
overwriting the first one's settings. Switch to the running window, or close it
first. To run a second, separate copy for testing, give it its own config home
(you sign in again there):

```bash
XDG_CONFIG_HOME=/tmp/vardyparty-second vardyparty      # snap
XDG_CONFIG_HOME=/tmp/vardyparty-second ./VardyPartyLinux   # self-built publish
```

Started from a desktop launcher (no terminal), the refused start also posts a desktop
notification, "Vardy Party is already running", through `notify-send`. That needs
`notify-send` (package `libnotify-bin`) and a desktop session; without them the
refusal is silent apart from the exit code, and the full message only appears when
you start it from a terminal. Switching to the running window for you is not done.

## Audio

The client asks LibVLC for PulseAudio output (PipeWire's Pulse layer works).
If audio is silent or crackles, try another output before starting the app:

```bash
VARDYPARTY_LINUX_VLC_AOUT=alsa vardyparty      # or: pulse (default), any
```

Check that a default sink exists with `pactl info`.

## WSL (Windows Subsystem for Linux)

The client runs under WSLg as a test host. WSLg has no GPU path for the
client, so Avalonia rasterises in software. Idle decorative animations (the
pulsing LIVE dots and the crest shimmer) would keep the UI and render threads
pinned at 100% CPU and make the window look frozen, so **under WSL the client
starts with reduced motion by default** (measured: ~160% CPU with motion on,
~6% with it off). Live data, scores and playback are unaffected.

| Variable | Effect |
|----------|--------|
| `VARDYPARTY_LINUX_REDUCE_MOTION=0` | Keep the animations on WSL (expect high CPU). |
| `VARDYPARTY_LINUX_REDUCE_MOTION=1` | Turn them off on native Linux too. |
| `VARDYPARTY_LINUX_FULLSCREEN_AS_MAXIMIZED=1` | If fullscreen misbehaves, maximise instead. |

The `your 131072x1 screen size is bogus` line seen in a WSL terminal comes
from the WSLg compositor, not from the client; it is harmless.

A LocalService running on **Windows** is found from WSL through loopback: with
mirrored networking the limited UDP broadcast never reaches the host's own
service, so after one silent broadcast round the client also probes
`127.0.0.1` on the discovery ports (log line `Found local service on this
machine via loopback`).

If the client says the local service is unavailable after you switch from the
Windows LocalService to the snap one, the client still pins the old
certificate. Remove `~/.config/VardyParty/local-service-pin.json` so it trusts
the new service on first contact.

## Troubleshooting

| Symptom | Check |
|---------|-------|
| Self-built publish starts but no video | Is LibVLC installed (`vlc --version`)? Install `vlc libvlc-dev` as above. |
| `GLIBC_… not found` when starting | Your distro is older than Ubuntu 24.04's glibc. Use a newer distro. |
| App starts but text is missing or boxes | Install fonts (`fonts-dejavu-core` on Ubuntu/Debian) and `fontconfig`. |
| No sound | See [Audio](#audio). |
| Second start exits at once (code 3) | Another Client is already running for this user: see [Only one Client at a time](#only-one-client-at-a-time). |

More detail: [LINUX_SUPPORT.md](LINUX_SUPPORT.md).
