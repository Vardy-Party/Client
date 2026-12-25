# Documentation index

Start at the root [README.md](../README.md). Living docs only — ceremony and
superseded phase plans were removed.

## Product & architecture

| Doc | What it is |
|-----|------------|
| [ARCHITECTURE.md](ARCHITECTURE.md) | Heads, assemblies, pick→play flow (diagrams) |
| [architecture/homepage-maui-avalonia.md](architecture/homepage-maui-avalonia.md) | Shared homepage, Avalonia on Linux, TV focus/perf |
| [architecture/README.md](architecture/README.md) | Architecture folder pointer |
| [STREAM_PLAYBACK_RULES.md](STREAM_PLAYBACK_RULES.md) | Playback session / `IMediaEngine` contract, recovery and switch rules, Windows attach budgets and VPN route rule |
| [STREAM_HEALTH_PROTOCOL.md](STREAM_HEALTH_PROTOCOL.md) | Stream health checking |
| [VPN_PLAN.md](VPN_PLAN.md) | Mullvad profile on the local-service, TV tunnel, Auth0, DNS, Use VPN default, exit-device load limits, `VpnCoordinator` collaborators |
| [HOW_WE_TEST_SOURCE_CHANGES.md](HOW_WE_TEST_SOURCE_CHANGES.md) | Reproduce, test, measure and prove a source change (harnesses, running LocalService and the clients from source, `[PlayDiag]`, A/B sampling) |

## Build & run

| Doc | What it is |
|-----|------------|
| [LINUX_SUPPORT.md](LINUX_SUPPORT.md) | .NET 11 SDK + `VardyParty.Linux` / WSL |
| [LINUX_USER_GUIDE.md](LINUX_USER_GUIDE.md) | Install and run the Linux client (snap; LibVLC for self-built runs; audio) |
| [LINUX_DEVELOPER_GUIDE.md](LINUX_DEVELOPER_GUIDE.md) | Build / run / test / publish from source on .NET 11 GA; remove preview / RC SDKs |
| [LOCAL_ANDROID_BUILD.md](LOCAL_ANDROID_BUILD.md) | Local APK (`package-android.ps1`, `-Api preview` or `local`) |
| [REMOTE_COMPUTE_PREVIEW_USB.md](REMOTE_COMPUTE_PREVIEW_USB.md) | Preview relay test: phone on USB, Wi-Fi off |
| [WINDOWS_INSTALL.md](WINDOWS_INSTALL.md) | Windows sideload / install notes |

## Versioning & release

| Doc | What it is |
|-----|------------|
| [CI_SKIP_TOKENS.md](CI_SKIP_TOKENS.md) | **Must read before any merge:** a skip-CI token (`[skip ci]` and variants) in a commit or squash message stops CI on `main` and broke CD for 3.6.0-b261 |
| [VERSION_MANAGEMENT.md](VERSION_MANAGEMENT.md) | `Version.props`, bump display, CD naming |
| [agent-playbook-merge-client-pr-v2.md](agent-playbook-merge-client-pr-v2.md) | How to land a PR so main packages **v2.0.0** (playbook only) |
| [../.github/CI-CD-SETUP.md](../.github/CI-CD-SETUP.md) | CI / CD / Release workflow overview |
| [../THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md) | Licence notices shipped inside the Windows, Android and Linux packages |

## Agents

| Doc | What it is |
|-----|------------|
| [../.github/AI_AGENT_INSTRUCTIONS.md](../.github/AI_AGENT_INSTRUCTIONS.md) | Instructions for AI agents in this repo |
| [../.github/copilot-instructions.md](../.github/copilot-instructions.md) | Copilot short instructions |

## Reviews

| Doc | What it is |
|-----|------------|
| [reviews/PR-74-flagship-review.md](reviews/PR-74-flagship-review.md) | Flagship v2.0.0 review of PR #74 |
