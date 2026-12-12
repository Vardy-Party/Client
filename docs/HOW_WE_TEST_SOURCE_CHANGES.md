# How we test source changes

How a change to the Client or LocalService is proven before it is called done.
Test-writing rules live in `.cursor/rules/csharp-tests.mdc`; the VPN wire rules
in [protocol/](protocol/). This page is the order of work and the evidence each
step must produce.

## Principles

1. **Evidence before a fix.** Read the log line that names the failure. Do not
   guess from a symptom. If the log does not say, add logging first (see
   "Measure it").
2. **Run the binaries, not the user.** Reproduce with a console harness or the
   conformance rig, binary to binary. The user is asked to act only for what a
   machine cannot do (switch VPN on a device, watch a screen).
3. **A fix is not done until a test fails without it.** Write the test that
   reproduces the failure, see it fail, then fix.
4. **Run every test project**, not only the one you changed (below).
5. **Say what was not verified.** A build that was not installed, a screen not
   looked at, a suite not run: each goes in the report.

## 1. Reproduce at the lowest level that shows it

| Question | Tool |
|---|---|
| Does a page resolve to a stream? | `M3U8-resolver/VardyParty.LocalService.StreamProbe`, one app: `--v1` (page URL, V1 scrape, then the Client's `StreamHealthChecker`) or `--v2` (match page, system Chrome over CDP, every chip or `--stream <label>`). `--proxy` or `--vpn-conf <wg.conf> [--wireproxy <exe>]` routes it through a proxy or a real WireGuard tunnel (`WireProxyHost`); `--play <ffmpeg.exe>` decodes and counts frames. Secrets are redacted from its output. Usage: M3U8-resolver `DEVELOPMENT.md`. |
| Does a stream pass health checks? | `Tools/StreamHealthCheckerTool` |
| Does the VPN protocol hold (claims, takeover, tokens, TLS pinning)? | `tests/VardyParty.Protocol.Conformance.Tests`: real LocalService process, scripted Client parties, rule IDs as `[Trait("Protocol", "...")]`. `dotnet test --filter Protocol=SRV-KEY-03`. |
| Does a LocalService endpoint behave? | `M3U8-resolver/VardyParty.LocalService.Tests` with `WebApplicationFactory<Program>`; replace services (for example a sealed `VpnProfileStore`) to force the case. |
| Does the Client reach LocalService as a Client does? | `Tools/VardyParty.ProtocolAgent` (headless Client host). |

Probe env: use the complete Playwright install
(`PLAYWRIGHT_BROWSERS_PATH=<M3U8-resolver>/VardyParty.LocalService/browsers`);
the build output copies only the `.json` manifests.

Do not point a probe at the live Client exit proxy to get around its
hardening. A refusal there is the control working.

## 2. Unit and business-rule tests

- Rules: `// Arrange`, `// Act`, `// Assert` in order; AutoFixture specimens
  (`AutoMoqFixture.Create()`); `_fixture.GetMock<T>()`, never `new Mock<T>()`;
  fictional names only.
- Put the test next to the layer you changed: `Kernel`, `Playback` (state
  machine, recovery), `Streaming`, `Hosting` (VPN, HTTP), `Presentation`,
  `HomeUi`, `Linux`, `Auth`, `Catalog`.
- New log text that operators rely on gets a test for its shape
  (`LocalServicePlayFailureDescribeTests`); a log-only change must also prove
  the verdict logic did not move.

## 3. Run everything

CI builds and tests every `tests/**/*Tests.csproj`. Locally, from the repo root:

```powershell
Get-ChildItem tests -Recurse -Filter *Tests.csproj | ForEach-Object {
  dotnet test $_.FullName -c Release
}
```

If you ran only some suites, name the ones you did not run. Streaming takes
about a minute; Linux and Presentation are easy to forget.

## 3a. Run from source on a machine

**LocalService.** Stop the installed service first (only one runs at a time). Run it from source in **Release** and the **Production** environment:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Production'
$env:Vpn__DevUserProfile = 'true'      # dev VPN profile mode, see below
$env:Chrome__Headless = 'true'         # override a local appsettings.Local.json that shows Chrome
$env:Playwright__Headless = 'true'
$env:PLAYWRIGHT_BROWSERS_PATH = '<M3U8-resolver>/VardyParty.LocalService/browsers'
dotnet run --project VardyParty.LocalService/VardyParty.LocalService.csproj -c Release --no-build --no-launch-profile
```

`--no-launch-profile` matters: `launchSettings.json` sets the Development environment, which behaves differently from the installed service. Build Release first (`dotnet build -c Release`) because of `--no-build`. `Vpn__DevUserProfile=true` lets a source run hold a VPN profile: it is sealed with a per-user key at `%LOCALAPPDATA%\VardyParty.LocalService.Dev\vpn-profile.dat` and is ignored by an installed service. Details and limits: M3U8-resolver `DEVELOPMENT.md` ("VPN when running from source"). Never paste the profile or key into logs or notes.

**Windows client.** Use `pwsh ./package-windows.ps1`: it patches Auth0 and API settings from user-secrets, builds, then you restore the secrets files (`git restore VardyParty/appsettings.json` and the splash SVG). Do not use a bare `dotnet publish`: its output has blank Auth0 and the app shows "Missing configuration". Run `VardyParty\bin\Release\net11.0-windows10.0.19041.0\win-x64\VardyParty.exe`.

**Android / TV.** `pwsh ./package-android.ps1 -Api production`, then `adb install -r` (keeps app data). Run `adb install` in the foreground and wait for `Success`: an install left running in the background and finishing late force-stops the app.

**Test the no-profile case** (Use VPN must stay direct): stop LocalService, rename `vpn-profile.dat` to `vpn-profile.dat.bak`, restart LocalService, relaunch the client, check Use VPN is off and traffic direct, then stop LocalService, rename the file back and restart. The default rules are in [MULLVAD_VPN_PLAN.md](MULLVAD_VPN_PLAN.md#use-vpn-default).

## 4. Measure it (when the cause is not known)

Stutter, slow starts and stalls are measured, not argued.

- **`[PlayDiag]` log** (Client, Windows and Android TV heads): one line per 5 s of playback and at
  each stall. `cpu`, `alloc`, `gc`, `gcpause`, `heap`, `ws`, `tp`/`tpq`, `late`,
  `bitrate`, and `work=` (background work running: `resolve-fb`, `resolve-mp`,
  `health`, `relay`). Read `stall-start` first: what else was running then.
  A head writes these lines only when it builds its `DelegatingMediaEngine` with the
  sampler as observer; the Windows and Android heads do. Linux and Apple write no
  `[PlayDiag]` lines until their engines are wired to the sampler; there, use the
  adb and `/proc` sampling below instead. Both heads build the engine with one shared factory,
  `PlaybackDiagnostics.CreateEngine`, and log a warning once if the sampler cannot be resolved.
  On the TV the lines are written through the .NET console logger, which Android routes to
  `adb logcat`; the tag has not been confirmed on a device yet, so search the capture for
  `[PlayDiag]` rather than filtering by tag.
- **Android TV**: `adb -s <tv> logcat -d --pid=<pid>`; per-thread CPU from
  `/proc/<pid>/task/*/stat` (the TV's `top` cannot sort by CPU); tunnel
  throughput from the wireproxy metrics port (`rx_bytes`/`tx_bytes`, two reads).
- **A/B windows**: change one thing per window and sample at a fixed interval
  (device CPU, memory, tunnel Mbit/s, skipped frames, buffering). Example: TV
  alone, then TV with the MSI playing, then TV alone. A cause is claimed only
  when the numbers move with the window, and a contradicting reading (CPU
  already high before the change) is reported with the conclusion.
- Never print Auth0 values, cookies, stream tokens or tunnel keys from logs,
  captures or configs.

## 5. Prove it on a real build

Only when the user asks for a device build (see AGENTS.md "Device builds and
installs"): upgrade in place, restore `appsettings.json` and the splash SVG,
then verify the installed build number (Windows build info, TV `versionCode`)
rather than assuming it runs. Stop only the process you are replacing; only one
LocalService runs at a time, so warn before touching it. Launch the Client from
its own package (`com.vardyparty`), not the LocalService helper package.

## 6. Report

State: what failed (with the log line), what changed, which tests were added,
which suites ran and passed, what was installed, and what was not verified or
not run. Leave changes uncommitted unless asked; stage explicit paths only.
