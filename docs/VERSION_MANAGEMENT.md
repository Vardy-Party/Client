# Version management

Single source of truth: root [`Version.props`](../Version.props).

| Property | Meaning | Who changes it |
|----------|---------|----------------|
| `ApplicationDisplayVersion` | User-facing semver (`Major.Minor.Patch`) | Human via **Bump Display Version** workflow |
| `ApplicationVersion` | Integer build counter | **Bump Display Version** (optional tick) and **Increment Build Version** (after successful CI on `main`). Feature branches never edit it. |

Every platform package (APK, MSIX, snaps, etc.) reads the same file. There is
nothing per-platform to bump.

## Current model (trust workflows, not old prose)

```mermaid
flowchart TD
  PR["Feature PR<br/>does not touch Version.props"]
  Merge["Merge to main"]
  CI["CI - Build and Test"]
  Inc["Increment Build Version<br/>resolves packaging ApplicationVersion"]
  CD["CD - Package and Release<br/>reads ApplicationDisplayVersion from Version.props"]
  Bump["Bump Display Version<br/>workflow_dispatch on main<br/>major / minor / patch"]

  PR --> Merge --> CI --> Inc --> CD
  Bump -->|"rewrites Version.props on main<br/>ci: bump commit skips push CI"| MainProps["main Version.props"]
  Bump -->|"dispatch-cd-for-release.sh"| CD
  MainProps -.->|"next product merge"| CD
```

### Display version (semver)

1. GitHub → **Actions** → **Bump Display Version**
2. Run on **`main`**
3. Choose `major` / `minor` / `patch`  
   Example: `1.7.116` + **major** → **`2.0.0`**
4. Workflow opens a short PR and squash-merges it (main is protected).
5. Push CI skips that `ci: bump` commit (no product CI), but the workflow then
   runs `scripts/dispatch-cd-for-release.sh`, which dispatches **CD - Package &
   Release** for the new `main` tip. CD builds every platform from that commit's
   source and publishes `{display}-b{build}` (e.g. `3.6.1-b262`).

To ship a product release as **2.0.0**, put `2.0.0` on `main` **before** the
product merge that should package, or follow
[agent-playbook-merge-client-pr-v2.md](agent-playbook-merge-client-pr-v2.md).

### Build counter

- On PRs: nothing. Branches do not bump `ApplicationVersion`. The old
  **ApplicationVersion on PR** workflow and the `.githooks/pre-commit` bump are
  retired (see "Open PRs follow main" below).
- On `main` after green CI: **Increment Build Version** dispatches CD with the
  packaging `ApplicationVersion`.
- Release **name**: `VardyParty v{display}-b{build}`  
  Release **tag**: `{display}-b{build}` (no leading `v` — `release.yml` on `v*`
  tags is a separate path).

### Local check

```bash
grep ApplicationDisplayVersion Version.props
grep ApplicationVersion Version.props
```

## Open PRs follow main

Workflow: [`update-open-prs-from-main.yml`](../.github/workflows/update-open-prs-from-main.yml)
(logic in `scripts/update-open-prs-from-main.sh` and `scripts/merge-base-into-branch.sh`,
tests in `scripts/tests/`). After every push to `main` it merges `main` into each
open, non-draft, same-repo PR branch that is behind (merge commit; never a rebase,
never a force-push). Drafts, forks, bot-authored PRs (and the bot branches
`ci/bump-display-version-*`, `ci/increment-application-version-*`) and PRs already up
to date are skipped; a human PR titled `ci: ...` is updated like any other. A PR with
a real conflict, or a merge that fails for another reason, is left alone and listed in
the run summary. A conflict does not fail the run; a failed merge, push or CI dispatch
does, after every PR has been tried. A push refused because the branch moved meanwhile is
retried once (re-fetch, merge again); the push carries a lease on the merged tip, so it
can only fast-forward and never re-creates a deleted branch. Agents:
when it lists your PR, merge `origin/main` into the branch yourself.

### Limits (run it by hand to catch up)

Run it with Actions > Update open PRs from main > Run workflow when any of these apply:

- **Merges made with `GITHUB_TOKEN` start no workflows.** Bump Display Version
  squash-merges its own PR that way, so this workflow does not run after a display
  bump. Open PRs catch up on the next normal merge, or when you run it by hand.
- **A PR opened while behind, or taken out of draft, waits** for the next push to
  `main` (or a manual run).
- **The dispatched CI can duplicate the PR's own run.** It is a `workflow_dispatch`
  run, so it does not cancel with, and can overlap, the `pull_request` run that a
  later push to the branch starts.
- **Runner cost.** Each product-file PR it updates starts one full `CI - Build & Test`
  (Windows, Android, Apple, Linux) per main merge, so cost scales with open PRs. Docs
  and script-only heads are not dispatched.

### Why branches no longer bump `Version.props`

The old per-PR bump edited the same line of `Version.props` on every branch, so each
merge made every sibling PR conflict there, and any automatic merge (including
GitHub's Update Branch) fails on all of them. Now only `main` owns the number:

- CD is unchanged. Increment Build Version already resolves the packaged value as
  `max(Version.props, newest -bN release + 1)` and passes it to CD, which stamps it.
- Display version bumps still rewrite `Version.props` on `main`; branches that do not
  touch the file merge that cleanly.
- A branch opened before this change may still carry an old bump. When
  `Version.props` is the only conflicting file **and** the branch's own change to it
  is nothing but the `<ApplicationVersion>` line, the update takes `main`'s copy and
  drops the old bump. A deliberate edit to anything else in the file (for example
  `ApplicationDisplayVersion`), or any other conflict, is left for a session.

### CI and approval on an updated head

**With the `UPDATE_PRS_TOKEN` secret** (a PAT or GitHub App token with contents and
workflows write, Client#284) the job pushes with that token. The push then starts the
pull request's own `CI - Build & Test` run, whose checks can satisfy a required check,
and nothing is dispatched (the manual `dispatch_ci` input then has no effect). The token
reaches only the `git push` process, through its environment: it is not stored in git
config and is never printed. The job runs `main`'s copy of the scripts, never a pull request's.
The secret lives in the `pr-updates` environment, which deploys from `main` only, so a
job on another branch cannot read it (Client#337).

**Without the secret** the job behaves as follows.

The merge is pushed with `GITHUB_TOKEN`, which starts no workflows, so no
`pull_request` run appears by itself. The job therefore runs
`gh workflow run ci.yml --ref <branch>` for each updated head, but only when the head
is not documentation only (`needs_ci` uses `scripts/ci-needs-build.sh`, the rule
`ci.yml` applies to pull requests; see the table in
[CI-CD-SETUP.md](../.github/CI-CD-SETUP.md)). The dispatched run's checks do not
satisfy a required check on the pull request (Client#284). A
`workflow_dispatch` run is not held for approval, so Jon approves nothing for CI, and
no PAT is used. What he still does: review the merge head (a new push dismisses stale
approvals) and merge. The run is listed under Actions as `CI - Build & Test` on the
branch.

## Do not

- Edit `Version.props` on a product feature branch at all (it makes every open PR
  conflict). In particular, do not hand-edit `ApplicationDisplayVersion`.
- Confuse `ApplicationVersion` (155, 156, …) with the display semver.
- Dispatch CD by hand after a bump: Bump Display Version already dispatches it
  (CD creates the `{display}-b{build}` tag and release).
- Put a skip-CI token in any commit or squash message, or leave one in a squash
  body built from branch commits. It stops push CI on `main` (no artifacts) and
  broke CD for 3.6.0-b261. See [CI_SKIP_TOKENS.md](CI_SKIP_TOKENS.md).
