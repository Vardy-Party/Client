# GitHub Actions CI/CD Documentation

This repository uses GitHub Actions to automate building, testing, and releasing the VardyParty application across multiple platforms.

## Workflow Architecture

### Three Separate Workflows

1. **CI** - Continuous Integration (run on all branches, builds all platforms)
2. **CD** - Continuous Deployment (run on main/feature/github-builds after CI passes, packages artifacts into installers)
3. **Release** - Version releases (run on version tags, creates GitHub releases with packages)

## Artifact Flow

```
CI Workflow (Build All Platforms)
├─ test: Unit Tests (Ubuntu)
├─ code-quality: StyleCop & Formatting (Ubuntu)
├─ build-windows: Publish app → upload build-windows artifact
├─ build-android: Publish APK → upload build-android artifact
├─ build-ios: Publish IPA → upload build-ios artifact
├─ build-macos: Publish app → upload build-macos artifact
└─ build-linux: Publish binaries → upload build-linux-x64, build-linux-arm64 artifacts
       ↓
CD Workflow (Package Artifacts)
├─ package-windows: Download build-windows → ZIP → upload windows-installer
├─ package-android: Download build-android → upload android-installer
├─ package-ios: Download build-ios → ZIP → upload ios-installer
├─ package-macos: Download build-macos → ZIP → upload macos-installer
├─ package-linux-x64: Download build-linux-x64 → TAR.GZ → upload linux-x64-installer
└─ package-linux-arm64: Download build-linux-arm64 → TAR.GZ → upload linux-arm64-installer
```

## Workflows

### 1. **CI - Build & Test** (`.github/workflows/ci.yml`)
**Triggers:** On pull requests and pushes to `main`, `develop`, and `feature/github-builds`

**Which pull requests build (Client#304):** `ci.yml` starts on every pull request (no `paths` filter), so `CI Complete` always reports and can be a required check. "Resolve CI Flags" reads the changed files with `scripts/ci-needs-build.sh`; the build and test jobs are skipped only when **every** changed file is documentation, and `CI Complete` then passes. `push`, `merge_group` and `workflow_dispatch` always build. `needs_ci` in `scripts/update-open-prs-from-main.sh` uses the same script.

| Changed file | Builds | Why |
|---|---|---|
| `*.md` anywhere, `docs/**` | no | documentation |
| `tests/**` (Markdown included) | yes | may be a test fixture |
| `docs/protocol/**` | yes | read by the protocol conformance tests |
| `docs/PROBE_SCHEDULING_RULES.md` | yes | a Streaming test checks its table |
| `docs/WINDOWS_INSTALL.md` | yes | copied into the Windows package by `cd.yml` |
| anything else, unknown types included | yes | safer to build |

Changes are listed against the default branch, not the PR's base, so a docs PR stacked on an unmerged branch is built and stays built when retargeted. No pull request is exempt by title, branch or author. The display-version bump PR gets no CI run, so `bump-display-version.yml` reports `CI Complete` for it (`scripts/vouch-version-bump.sh`, only when it changes `Version.props` alone); the required check must accept a commit status from GitHub Actions.

This replaces the earlier allowlist, so workflow and script changes that used to start no CI (Client#242) now build. If tests or a build start reading another document, add it to the script; `scripts/tests/ci-needs-build.test.sh` fails when a test names a file under `docs/` that is treated as documentation.

**Before requiring `CI Complete` on `main`:** checks from a `workflow_dispatch` run do not satisfy a required check ([GitHub docs](https://docs.github.com/en/pull-requests/how-tos/merge-and-close-pull-requests/troubleshooting-required-status-checks)). Heads pushed by the update-from-main job therefore stay blocked until their `pull_request` run is approved or someone pushes (Client#284).
**Jobs:**
- **test** (Ubuntu): Runs unit tests for the core library
- **code-quality** (Ubuntu): Runs StyleCop and code formatting checks
- **build-windows** (Windows): Builds and publishes Windows app
- **build-android** (Ubuntu): Builds and publishes Android APK
- **build-ios** (macOS): Builds and publishes iOS IPA
- **build-macos** (macOS): Builds and publishes macOS app
- **build-linux** (Ubuntu): Builds and publishes Linux binaries (x64 and ARM64)

**Artifacts Uploaded:**
- `build-windows` - Windows application files
- `build-android` - Android APK files
- `build-ios` - iOS IPA files
- `build-macos` - macOS application files
- `build-linux-x64` - Linux x64 binaries
- `build-linux-arm64` - Linux ARM64 binaries

**Retention:** 5 days

### 2. **CD - Package & Release** (`.github/workflows/cd.yml`)
**Triggers:** After CI workflow completes successfully, on `main` and `feature/github-builds` branches only

**Jobs:**
- **package-windows**: Downloads `build-windows` artifact, creates ZIP installer, uploads `windows-installer`
- **package-android**: Downloads `build-android` artifact, uploads `android-installer`
- **package-ios**: Downloads `build-ios` artifact, creates ZIP installer, uploads `ios-installer`
- **package-macos**: Downloads `build-macos` artifact, creates ZIP installer, uploads `macos-installer`
- **package-linux-x64**: Downloads `build-linux-x64` artifact, creates TAR.GZ installer, uploads `linux-x64-installer`
- **package-linux-arm64**: Downloads `build-linux-arm64` artifact, creates TAR.GZ installer, uploads `linux-arm64-installer`

**Purpose:** Package CI build artifacts into distributable installers

**Artifacts Uploaded:**
- `windows-installer` - Packaged Windows installer
- `android-installer` - Packaged Android APK
- `ios-installer` - Packaged iOS installer
- `macos-installer` - Packaged macOS installer
- `linux-x64-installer` - Packaged Linux x64 installer
- `linux-arm64-installer` - Packaged Linux ARM64 installer

**Retention:** 30 days

**Dependency:** Only runs if CI workflow passes (`if: github.event.workflow_run.conclusion == 'success'`)

### 3. **Release - Build & Package** (`.github/workflows/release.yml`)
**Triggers:** On version tags matching `v*` pattern (e.g., `v1.0.0`)

**Jobs:**
- Creates a GitHub Release
- Builds and packages installers for all platforms
- Uploads packages as release assets

**Usage:**
```bash
git tag v1.0.0
git push origin v1.0.0
```

Installers will be automatically created and attached to the GitHub Release.

## Apple builds are non-blocking

iOS and macOS (Mac Catalyst) are not released yet, so their jobs are informational and never gate CI, CD or a release.

- **CI**: `build-ios` and `build-macos` have no job-level `continue-on-error` (it still draws the job red). Every step is `continue-on-error: true` with an `id`, each step runs only if the previous step succeeded, and a final `if: always() && contains(steps.*.outcome, 'failure')` step emits a `::warning::`. A failing Apple build therefore concludes the job **success**: the check stays green and the warning is on the run summary. The failed step itself still writes an error annotation in the log, so expect one next to the green check. A genuinely cancelled or skipped Apple job is still caught by the `CI Complete` warning step, which stays quiet when the test job did not succeed. `CI Complete` still lists the Apple jobs in `needs:` but never fails on them; every other job (test, code quality, Windows, Android, wireproxy, Linux, smoke) still fails `CI Complete` as before.
- **CD**: `package-ios` and `package-macos` are `continue-on-error: true`, and the `ci_run_id` guard requires only the `build-windows` and `build-android` CI artifacts; missing `build-ios` / `build-macos` artifacts are a warning. When the Apple packages build they are attached to the release as before; otherwise the release ships Windows, Android and Linux only. A repackage run keeps an Apple asset that an earlier run already attached.
- **Release** (`release.yml`): the iOS and macOS package jobs are `continue-on-error: true` with the same in-job warning.
- **Not surfaced as a failure**: because those jobs no longer fail CD, an Apple asset that was only half uploaded (the "delete it by hand" error from `publish_assets`) sits on the release without failing the workflow. Check the warning annotations if an Apple asset matters.
- **Limit**: `continue-on-error` does not help when a job is cancelled because no runner could be acquired. Only branch protection or a ruleset can unblock that, and no Apple job is a required check today.
- **If Apple checks are ever made required**: remove `continue-on-error` from the Apple jobs in `cd.yml` and `release.yml`, and drop the step-level `continue-on-error`, the `if:` chaining and the warning step from the Apple jobs in `ci.yml`, drop the Apple special-casing in `CI Complete` and in the `ci_run_id` guard, and add the Apple jobs back to the required checks.

The Xcode 27.2 and workload pins are unchanged by this policy.

## Platform Requirements

### Windows (APPX)
- Builds on: `windows-latest`
- Framework: `net11.0-windows10.0.19041.0`
- Output: Self-contained Windows package

### Android (APK)
- Builds on: `ubuntu-latest`
- Framework: `net11.0-android`
- Requirements: Java 17
- Output: Multi-architecture APK (arm, arm64, x86, x86_64)

### iOS (IPA)
- Builds on: the `xcode-27` runner label (Xcode 27.2)
- Non-blocking: see [Apple builds are non-blocking](#apple-builds-are-non-blocking)
- Framework: `net11.0-ios`
- Output: iOS app archive

### macOS
- Builds on: the `xcode-27` runner label (Xcode 27.2)
- Non-blocking: see [Apple builds are non-blocking](#apple-builds-are-non-blocking)
- Framework: `net11.0-maccatalyst`
- Output: macOS application

### Linux / WSL (`VardyParty.Linux`)
- Builds on: `ubuntu-24.04` (x64) and `ubuntu-24.04-arm`. The snap base is `core24`, so the publish stays on Ubuntu 24's glibc.
- Framework: `net11.0` (MAUI XAML drawn by Avalonia; pin `HomeUiTargetFrameworks=net11.0`)
- Architectures: x64, ARM64
- Output: Desktop publish artifacts / snaps (see `cd.yml` package-linux jobs)
- Video: LibVLC in a native window (not Avalonia `VideoView`)
- Status: first-class head (see `docs/LINUX_SUPPORT.md`)

## Project Structure

```
VardyParty/                 # MAUI head (Android/iOS/Mac Catalyst/Windows)
VardyParty.HomeUi/          # Shared XAML homepage
VardyParty.Linux/         # Linux/WSL head
VardyParty.*/               # Kernel, Ports, Auth, Catalog, Streaming, Playback, Presentation, Hosting
tests/
Version.props               # ApplicationDisplayVersion + ApplicationVersion
```

Versioning details: [docs/VERSION_MANAGEMENT.md](../docs/VERSION_MANAGEMENT.md).
Docs index: [docs/INDEX.md](../docs/INDEX.md).

## Notes

### Signing & Certificate Requirements

For production releases, you may need to configure:

**iOS:**
- Add provisioning profiles to Xcode Cloud or GitHub secrets
- Configure iOS signing certificate in the build process

**Android:**
- Add keystore file to secrets
- Configure signing in the APK publish step

**Windows:**
- For Store releases, configure signing certificate and publisher info

**macOS:**
- Configure signing certificate for App Store distribution

### Modifying Build Configuration

To adjust build parameters, edit the relevant workflow YAML:
- Platform-specific frameworks
- Build configurations
- Output locations
- Artifact naming

### Workload Restoration

All workflows automatically run `dotnet workload restore` to install required .NET MAUI workloads. This includes:
- `maui` - Core MAUI framework
- `maui-android` - Android platform support
- `maui-ios` - iOS platform support
- `maui-maccatalyst` - macOS platform support
- Plus all dependencies

This step ensures the GitHub Actions runners have all necessary components to build for each platform.

### Test Artifacts

During CI builds, all platform builds are available as workflow artifacts:
1. Navigate to the workflow run on GitHub
2. Scroll to "Artifacts" section
3. Download the desired platform build

## Best Practices

> **Skip-CI tokens:** a skip-CI token (the bracketed `skip ci`, `ci skip`, `no ci`,
> `skip actions` or `actions skip`) anywhere in a commit message, including a squash
> message built from branch commits, stops every push workflow on `main`: no CI, no CodeQL,
> no artifacts, and CD for 3.6.0-b261 failed because of it. Delete such lines before merging
> and never quote the token in a commit message. See [docs/CI_SKIP_TOKENS.md](../docs/CI_SKIP_TOKENS.md).

1. **CI First**: Unit tests and code quality checks run on every push/PR
2. **CD Gated**: Installers only build if CI passes (`workflow_run` dependency)
3. **Branch-Specific CD**: CD only runs on `main` (production) and `feature/github-builds` (development)
4. **Release Tags**: Use semantic versioning for releases (v1.0.0, v1.1.0, etc.)
5. **Monitoring**: Check workflow runs in the "Actions" tab for failures
6. **Secrets Management**: Store signing certificates in GitHub Secrets, not in the repository

## Workflow Flow

```
Every push → CI runs (test + code-quality + build all platforms)
              ├─ Build artifacts uploaded (5-day retention)
              ├─ If on main/feature/github-builds AND CI passes → CD runs (package artifacts)
              │  └─ Installer artifacts uploaded (30-day retention)
              └─ If tag v* pushed → Release runs (create release + upload assets)
```

## Local Testing

To test the pipeline locally before pushing:

```bash
# Run tests locally
dotnet test tests --configuration Release

# Check formatting
dotnet format --verify-no-changes

# Build for a specific platform
dotnet workload restore
dotnet publish VardyParty/VardyParty.csproj -c Release -f net11.0-windows10.0.19041.0 -o ./artifacts/windows
```

## Accessing Build Artifacts

During development on `feature/github-builds`:

1. Go to GitHub Actions tab
2. Find the CI workflow run you want
3. Scroll to "Artifacts" section
4. Download either:
   - **build-{platform}** artifacts from CI (raw builds)
   - **{platform}-installer** artifacts from CD (packaged installers)

Note: Artifacts are retained for:
- **CI builds**: 5 days (to save storage)
- **CD packages**: 30 days (ready-to-use installers)
