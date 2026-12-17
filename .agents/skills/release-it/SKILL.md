---
name: release-it
description: Operate a complete GitHub Releases release from master, including clean-branch preflight, SemVer selection, CI and failure recovery, version tagging, release workflow monitoring, and final asset verification. Use whenever the user asks to release it, cut or publish a new version, create a GitHub Release, bump and release, or finish a failed release.
compatibility: Requires git, GitHub CLI (gh), PowerShell (pwsh), and authenticated access to the repository on GitHub.
---

# Release It

Use this skill whenever the user asks to create, cut, publish, tag, rerun, or
finish a GitHub Release from the current repository. Trigger for requests such
as "release it", "cut a new version", "publish v0.5.0", "bump and release", or
"finish the GitHub release".

Operate the repository through a complete release. Do not stop after creating a
tag or starting a workflow. Finish only after CI succeeds, the tag points at the
expected remote commit, the release workflow succeeds, and the GitHub Release
contains the expected assets.

## Prerequisites

Require these command-line tools and a working GitHub login:

- `git`
- `pwsh` for `scripts/bump-version.ps1`
- `gh` authenticated with permission to read actions and create releases
- .NET 11 SDK for the required build and test gate

At startup, run:

```bash
gh auth status
gh repo view --json nameWithOwner -q .nameWithOwner
command -v pwsh
git remote get-url origin >/dev/null

dotnet --version
dotnet --list-sdks
```

If authentication, `origin`, PowerShell, or a .NET 11 SDK is unavailable, stop
with the exact missing prerequisite. Do not print a raw remote URL because
credential-bearing HTTPS remotes can contain secrets. Do not improvise a version
edit or bypass GitHub Actions.

Before tagging, inspect the release workflow for signing-action runner
compatibility and verify every `uses:` action reference resolves. The runner
architecture must support the signing action, not necessarily match the target
executable architecture. In particular, run `azure/artifact-signing-action` on a
supported `windows-latest` x64 runner even when signing a `win-arm64` PE. Use
`az logout` in a PowerShell step for Azure session cleanup; `azure/logout@v2` is
not a valid action reference.

## Core Safety Rules

- Never discard, stash, reset, or commit unrelated user changes.
- Never create a release from a dirty worktree.
- Never release from a branch other than `master`.
- Never move a published release tag silently.
- Never delete a GitHub Release or overwrite a tag that already has a published
  release without explicit user approval.
- Never claim success from a workflow launch alone. Observe the terminal
  workflow conclusion.
- Never expose signing credentials, tokens, prompts, or other secrets in
  commands, logs, commits, or the release report.
- Do not use `--force`, `--force-with-lease`, destructive resets, or remote tag
  replacement unless the recovery section below explicitly permits the narrow
  unpublished-tag case.

## Release Procedure

### 1. Preflight the branch and worktree

The worktree must be clean before release work begins:

```bash
git status --porcelain
```

If output is non-empty, stop and report the files. Ask the user to commit or
remove them; never stash them automatically for this workflow.

Ensure the current branch is `master`:

```bash
branch="$(git branch --show-current)"
```

If it is not `master`, switch only because the verified worktree is clean:

```bash
git switch master
```

Fetch and synchronize without rewriting history:

```bash
git fetch origin --prune
upstream="$(git rev-parse --abbrev-ref --symbolic-full-name '@{u}')"
```

Require the upstream to be `origin/master`. Then use a fast-forward-only merge:

```bash
git merge --ff-only origin/master
```

If local and remote have diverged, stop and report it. Do not rebase or merge
automatically during a release.

### 2. Find the last published stable release

Keep the baseline variables, resolver function, and checks in one persistent
shell context. If the work is delegated, include the complete block in that
invocation rather than relying on variables set in an earlier terminal. Never
hand-construct a tag ref from partial output or proceed when a required variable
is empty.

Define a reusable resolver that supports both annotated and lightweight tags:

```bash
resolve_remote_tag_sha() {
  local requested_tag="$1"
  git ls-remote --tags origin \
    "refs/tags/${requested_tag}^{}" "refs/tags/${requested_tag}" | \
  awk \
    -v deref="refs/tags/${requested_tag}^{}" \
    -v direct="refs/tags/${requested_tag}" '
      $2 == deref { dereferenced=$1 }
      $2 == direct { direct_sha=$1 }
      END { if (dereferenced != "") print dereferenced; else print direct_sha }
    '
}
```

Discover the latest non-draft, non-prerelease GitHub Release. Use the release
subcommand rather than `gh api --paginate --slurp --jq`; current `gh` versions
reject combining `--slurp` with `--jq`:

```bash
last_tag="$(gh release list \
  --limit 100 \
  --exclude-drafts \
  --exclude-pre-releases \
  --json tagName,publishedAt,isPrerelease \
  --jq 'map(select(.isPrerelease == false and (.tagName | test("^v?[0-9]+\\.[0-9]+\\.[0-9]+$")))) |
    sort_by(.publishedAt) | last? // empty | .tagName? // empty')"
```

If `last_tag` is empty, set `last_version=0.0.0` and `has_baseline=false`. This
is the explicit first-release state; it does not represent a real tag.
Unpublished `v*` tags are not a historical release baseline and are handled
later as interrupted release attempts.

Otherwise normalize and validate the baseline in one block. The optional `v`
belongs to the Git tag, not to the strict `X.Y.Z` version value, so never apply
the bare-version regex to `last_tag` itself:

```bash
if [[ -z "$last_tag" ]]; then
  last_version="0.0.0"
  has_baseline=false
else
  if [[ ! "$last_tag" =~ ^v?[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Invalid stable baseline tag: $last_tag" >&2
    exit 1
  fi
  last_version="${last_tag#v}"
  if [[ ! "$last_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Invalid normalized baseline version: $last_version" >&2
    exit 1
  fi
  has_baseline=true
fi
```

A result such as `last_tag=v0.4.0` is valid because `last_version=0.4.0` passes
the strict stable SemVer check. Keep the raw tag for all Git operations and the
normalized version for all numeric SemVer operations. Do not treat prerelease,
unpublished, or non-semantic tags as the release baseline.

For a real baseline tag, fetch that exact tag and verify the local and remote
refs resolve to the same commit. Construct the refspec only from the already
validated `last_tag`; if the tag is not present, stop rather than repairing or
guessing the ref:

```bash
[[ -n "$last_tag" ]] || { echo "Missing baseline tag" >&2; exit 1; }
git fetch origin "refs/tags/${last_tag}:refs/tags/${last_tag}"
local_baseline_sha="$(git rev-parse "${last_tag}^{commit}")"
remote_baseline_sha="$(resolve_remote_tag_sha "$last_tag")"
```

Require non-empty equal values and require the baseline commit to be an ancestor
of `master`:

```bash
git merge-base --is-ancestor "$local_baseline_sha" master
```

A missing or divergent baseline is a history-integrity failure; stop rather than
inventing a range.

### 3. Require meaningful new commits

When `has_baseline=true`, find all commits since the real baseline tag:

```bash
release_range="${last_tag}..HEAD"
git rev-list --count "$release_range"
git log --reverse --format='%h %s%n%b' "$release_range"
git diff --stat "$release_range"
git diff --name-status "$release_range"
```

For `has_baseline=false`, inspect the complete repository history and all
tracked source files instead; do not construct a range with the synthetic
`v0.0.0` value.

If there are no commits in the release scope, stop. Do not create an empty
release.

### 4. Choose the SemVer component from the actual changes

Read `VERSION`, the commit subjects/bodies, and the complete relevant diff.
Determine the smallest correct component:

- Major: an incompatible public API, protocol, CLI, authentication, persisted
  configuration, or operating behavior change; removal or breaking rename of a
  supported feature; a change that requires existing users to migrate.
- Minor: backward-compatible new endpoints, protocols, features, platforms,
  deployment modes, optional capabilities, or substantial user-visible
  additions.
- Patch: bug fixes, security/reliability hardening, dependency maintenance,
  release/workflow fixes, documentation, tests, and other backward-compatible
  non-feature changes.

Conventional commit labels are hints, not proof. Inspect the diff for breaking
behavior. If the evidence supports both a major and minor interpretation, choose
major only when users must change working integrations. State the selected
component and the evidence in the release report.

Read the current version from `VERSION` and compute the exact target from the
baseline using the selected component:

- Major: `(major + 1).0.0`
- Minor: `major.(minor + 1).0`
- Patch: `major.minor.(patch + 1)`

If `has_baseline=false`, preserve an already-stable current `VERSION` greater
than `0.0.0` because this is the repository's first GitHub Release. Do not
reinterpret development-time bumps. If `has_baseline=true` and the current
`VERSION` is exactly the computed target, preserve it; it may have been
intentionally pre-bumped. If it is greater than `last_version` but does not
exactly equal the computed target, stop rather than silently releasing an
inconsistent jump. If it is equal to or lower than `last_version`, advance to
the exact target using only `scripts/bump-version.ps1`:

```bash
pwsh -NoProfile -File scripts/bump-version.ps1 -Major
pwsh -NoProfile -File scripts/bump-version.ps1 -Minor
pwsh -NoProfile -File scripts/bump-version.ps1 -Patch
```

For a stale version, compare numeric major/minor/patch tuples and apply only the
switch needed to reach the target: repeat `-Major` while the major is lower,
then `-Minor` while the minor is lower, then `-Patch` while the patch is lower.
Re-read `VERSION` after every invocation. Stop if any component becomes greater
than the corresponding target, because the script cannot repair an overshot
version by moving backward. Do not edit `VERSION` manually and do not pass the
target version as a script argument.

Before proceeding, prove:

```bash
version="$(tr -d '[:space:]' < VERSION)"
```

- The version is stable `X.Y.Z`.
- It is strictly greater than `last_version`.
- No source project contains a duplicated hard-coded release version.

Commit a version change if the bump script changed `VERSION`:

```bash
git add VERSION
git commit -m "chore(release): bump version to ${version}"
```

Commit only the version file in this step. Do not include unrelated files.

### 5. Run local validation before pushing

Run the repository's cheap and release-relevant local checks:

```bash
git diff --check
dotnet build copilot-proxy.sln --configuration Release
dotnet test copilot-proxy.sln --no-build --configuration Release
```

If a check fails, inspect and fix the root cause. Commit only files required for
the fix, then repeat local validation until it succeeds. Use a focused commit
message that describes the fix.

### 6. Push master and monitor every validation workflow

Push only `master`:

```bash
git push origin master
```

Resolve the exact remote commit and require it to equal local `master`:

```bash
release_sha="$(git rev-parse origin/master)"
local_sha="$(git rev-parse master)"
```

Never tag an unpushed commit. Inspect `.github/workflows` and identify every
enabled workflow, other than `release.yml`, that is triggered by a push to
`master`. Require a run for each expected workflow; a missing run is a
release-blocking trigger failure, not evidence that the workflow is irrelevant.

For every expected validation workflow, locate its newest run for the exact
commit, wait for that workflow to appear for at most five minutes, and require a
numeric run ID:

```bash
ci_run_id="$(gh run list \
  --workflow <workflow-file> \
  --branch master \
  --commit "$release_sha" \
  --limit 10 \
  --json databaseId,createdAt \
  --jq 'sort_by(.createdAt) | last? // empty | .databaseId? // empty')"
```

Monitor every discovered run to a terminal conclusion:

```bash
gh run watch "$ci_run_id" --compact --exit-status
```

Do not create a release tag until all expected validation workflows have
completed successfully for the same `release_sha`. In addition, query all
push-triggered runs for the commit and reject the gate if any non-release
workflow remains queued or in progress.

If a validation workflow fails:

1. Run `gh run view "$ci_run_id" --log-failed`.
2. Diagnose the first root cause rather than reacting to downstream failures.
3. Rerun clearly transient failed jobs at most twice with `gh run rerun
   "$ci_run_id" --failed`; otherwise reproduce, fix, and validate locally.
4. Commit only relevant fixes, push `master`, resolve the new `release_sha`, and
   repeat discovery/monitoring for all expected validation workflows.
5. Stop after ten distinct repository-correctable cycles or when the failure
   requires unavailable credentials, protected-branch changes, or external
   platform recovery.

A successful single workflow does not satisfy this gate when another expected
workflow is still running.

### 7. Create and push the release tag

After CI succeeds, explicitly refresh and recheck the remote-tracking
`origin/master` ref:

```bash
git fetch origin refs/heads/master:refs/remotes/origin/master
release_sha="$(git rev-parse origin/master)"
```

Require the local `master` commit and `origin/master` to match. If another
commit landed while validation workflows were running, fast-forward local
`master`, re-run the release-range and SemVer analysis, adjust `VERSION` with
`scripts/bump-version.ps1` if the newly included changes require a different
target, validate, commit if needed, push, and return to the validation-workflow
gate for the new remote head. Do not tag until this complete loop selects and
passes the latest remote head.

Immediately before tag creation, re-query all workflows for `release_sha`,
exclude `release.yml`, and require every applicable validation workflow to be
completed with conclusion `success`. If any expected workflow is queued, in
progress, missing, cancelled, skipped, or failed, do not create the tag; wait or
remediate first.

Set `tag="v${version}"` and inspect local and remote tag state:

```bash
local_tag_sha="$(git rev-parse "${tag}^{commit}" 2>/dev/null || true)"
remote_tag_sha="$(resolve_remote_tag_sha "$tag")"
```

If the tag exists remotely, determine whether a GitHub Release also exists:

```bash
gh release view "$tag"
```

Choose exactly one of these mutually exclusive paths:

- Existing remote tag with a GitHub Release: stop unless the user explicitly
  asks for a different release operation.
- Existing remote tag without a release and `remote_tag_sha == release_sha`:
  this is a resumable unpublished attempt. If the local tag differs, delete only
  that local tag, fetch the exact remote tag, and verify it. Do not run the
  creation command below; proceed directly to release-run lookup and
  rerun/monitor the existing attempt. If no release run appears after five
  minutes, enter the unpublished-tag recovery path.
- Existing remote tag without a release and `remote_tag_sha != release_sha`:
  this is a stale unpublished attempt. Enter the recovery section only after the
  new `master` commit has passed CI; do not run the creation command in this
  section.
- Local-only tag with an absent `remote_tag_sha`: if it already points to
  `release_sha`, push the existing tag. If it points elsewhere, delete and
  recreate only that local-only tag on `release_sha`, then push it. In either
  case, synchronize with `origin` and proceed directly to
  verification/monitoring without executing the no-tag creation command below.
- No local or remote tag: create an annotated tag on the exact remote commit and
  push it:

```bash
git tag -a "$tag" "$release_sha" -m "Copilot Proxy ${version}"
git push origin "refs/tags/${tag}"
git fetch origin tag "$tag"
```

Verify all three identities:

```bash
local_tag_sha="$(git rev-parse "${tag}^{commit}")"
remote_tag_sha="$(resolve_remote_tag_sha "$tag")"
```

Require exactly one non-empty `remote_tag_sha` and require both it and
`local_tag_sha` to equal `release_sha`.

Then explicitly refetch `origin/master` and require its head has not moved since
tagging:

```bash
git fetch origin refs/heads/master:refs/remotes/origin/master
remote_master_sha="$(git rev-parse origin/master)"
```

If `remote_master_sha != release_sha`, the tag is already stale. Find any
release workflow for `tag` and the stale `release_sha`, cancel it if it is still
active, and verify that no GitHub Release exists. Fast-forward local `master` to
the new `origin/master`, then repeat the release-range and SemVer analysis from
Step 3 against the same published-release baseline. Validate and commit any
required version or code change, push, monitor CI, and assign the new CI-passed
head to `release_sha`. Only then use the unpublished-tag recovery path. Never
reuse the stale tagged SHA while recreating the tag.

### 8. Monitor the release workflow

Find the `release.yml` run for the exact release commit and tag:

```bash
release_run_id="$(gh run list \
  --workflow release.yml \
  --commit "$release_sha" \
  --event push \
  --limit 20 \
  --json databaseId,createdAt,headBranch,headSha,event \
  --jq "map(select(.headBranch == \"${tag}\" and .headSha == \"${release_sha}\" and .event == \"push\")) | sort_by(.createdAt) | last? // empty | .databaseId? // empty")"
```

Retry this exact lookup for at most five minutes. Require `release_run_id` to
match `^[0-9]+$`; never call `gh run watch` with `null`, an empty value, or an
unrelated run. If CLI filtering by tag is unreliable, inspect the JSON list and
retain all three selectors: tag, commit, and push event.

Monitor it to completion:

```bash
gh run watch "$release_run_id" --compact --exit-status
```

If it fails, first run `gh run view "$release_run_id" --log-failed`. Before any
rerun or retag, query `gh release view "$tag"`:

- If the GitHub Release already exists, do not rerun or move the tag
  automatically. Verify the release and assets, then stop for explicit
  reconciliation. `gh release create` is not idempotent, so an existing release
  is an unconditional manual decision point even when the failure appears
  transient.
- If no GitHub Release exists and the failure is clearly transient (runner,
  network, package feed, signing, or notarization), rerun with `gh run rerun
  "$release_run_id" --failed` at most twice and monitor each attempt.
- If no GitHub Release exists and the failure is repository/workflow/code
  related, fix it on `master`, validate locally, commit, push, and require CI to
  succeed again. Then use the unpublished-tag recovery below to retarget the
  same release tag before creating a new release run.

If a release already exists but is draft, incomplete, or failed to upload all
assets, request explicit approval before deleting assets, deleting the release,
changing the tag, or uploading replacements. Never hide a partial release with a
second workflow attempt.

Allow at most ten distinct code-fix/recovery cycles for the release workflow.
Stop with the exact run state and logs if that limit is reached.

### 9. Recover an unpublished failed release tag

Use this recovery when the release must be retriggered because its tag is stale,
its run failed for a repository-correctable reason, a concurrent `master`
advance made the tag obsolete, or no release run appeared. Require all of the
following:

- The latest intended `master` commit has been validated and passed the
  exact-commit `ci.yml` run.
- That commit is assigned to `release_sha`; a stale tagged SHA is never reused.
- Any old active workflow is terminal or cancelled.
- `gh release view "$tag"` confirms that no GitHub Release exists.

Before changing the tag, resolve the old remote tag commit and enumerate every
active release run for that exact tag and commit. Do not rely on only the newest
run, because tag pushes can overlap concurrent workflows:

```bash
old_tag_sha="$(resolve_remote_tag_sha "$tag")"
active_release_run_ids="$(gh api --paginate --slurp \
  "repos/{owner}/{repo}/actions/workflows/release.yml/runs?head_sha=${old_tag_sha}&event=push&per_page=100" \
  --jq "[.[] | .workflow_runs[]?] |
    map(select(.head_branch == \"${tag}\" and .head_sha == \"${old_tag_sha}\" and .status != \"completed\")) |
    .[].id")"
```

Require `old_tag_sha` to be non-empty. For every numeric
`active_release_run_ids` entry, run `gh run cancel`. Poll the same workflow API
until the exact-tag/SHA active set is empty, for at most five minutes. If a run
cannot be cancelled or remains active, stop rather than retagging.

Recheck `gh release view "$tag"` after all runs are terminal; if a release
appeared, stop for reconciliation and do not retag. If no exact active or prior
run exists, record that the prior tag did not trigger a workflow and continue
only because no GitHub Release exists.

Only then delete and recreate the unpublished tag. The local deletion is
conditional because a valid stale tag may exist only remotely:

```bash
git tag -d "$tag" 2>/dev/null || true
git push origin ":refs/tags/${tag}"
git tag -a "$tag" "$release_sha" -m "Copilot Proxy ${version}"
git push origin "refs/tags/${tag}"
git fetch origin tag "$tag"
```

If branch/tag protection or repository rules reject the operation, stop and
report it. Do not use force-push. After recreation, repeat tag verification and
the release-workflow monitoring steps until the run succeeds.

### 10. Verify the GitHub Release

After the release workflow succeeds, require its final conclusion to be
`success` and query the release:

```bash
gh run view "$release_run_id" \
  --json conclusion \
  --jq '.conclusion == "success"'
gh release view "$tag" \
  --json tagName,isDraft,isPrerelease,publishedAt,url,assets
```

Require:

- The release tag equals `v${version}`.
- It is neither a draft nor a prerelease.
- `publishedAt` and the release URL are present.
- Exactly nine assets exist and every asset has a nonzero size.
- The asset names exactly match the following eight archives plus `SHA256SUMS`:
  - `copilot-proxy-${version}-win-x64.zip`
  - `copilot-proxy-${version}-win-arm64.zip`
  - `copilot-proxy-${version}-osx-x64.tar.gz`
  - `copilot-proxy-${version}-osx-arm64.tar.gz`
  - `copilot-proxy-${version}-linux-x64.tar.gz`
  - `copilot-proxy-${version}-linux-arm64.tar.gz`
  - `CopilotProxy-Complexity-Router-Model.zip`
  - `CopilotProxy-Content-Router-Model.zip`
  - `SHA256SUMS`

Check metadata programmatically rather than by visual inspection. For example,
compare the sorted actual names to a sorted expected array, require asset count
`9`, and require all `.assets[].size` values to be greater than zero.

Allow a short propagation wait after the successful workflow, but do not declare
success if the release metadata or expected asset set is incomplete.

Download and independently verify the published archives:

```bash
release_dir="$(mktemp -d)"
trap 'rm -rf "$release_dir"' EXIT
gh release download "$tag" --dir "$release_dir"
(
  cd "$release_dir"
  expected="$(printf '%s\n' \
    "copilot-proxy-${version}-win-x64.zip" \
    "copilot-proxy-${version}-win-arm64.zip" \
    "copilot-proxy-${version}-osx-x64.tar.gz" \
    "copilot-proxy-${version}-osx-arm64.tar.gz" \
    "copilot-proxy-${version}-linux-x64.tar.gz" \
    "copilot-proxy-${version}-linux-arm64.tar.gz" \
    "CopilotProxy-Complexity-Router-Model.zip" \
    "CopilotProxy-Content-Router-Model.zip" | sort)"
  manifest="$(awk '{print $2}' SHA256SUMS | sort)"
  unique_count="$(awk '{print $2}' SHA256SUMS | sort -u | wc -l | tr -d ' ')"
  test "$manifest" = "$expected"
  test "$unique_count" -eq 8
  shasum -a 256 -c SHA256SUMS
)
rm -rf "$release_dir"
trap - EXIT
```

A missing filename, nonzero-byte check failure, or checksum mismatch is a
release failure. Do not silently replace or overwrite a published asset; report
the exact mismatch and require explicit remediation approval.

Finally, verify local and remote tags still resolve to the same commit, and
confirm the worktree is clean:

```bash
git fetch origin tag "$tag"
local_tag_sha="$(git rev-parse "${tag}^{commit}")"
remote_tag_sha="$(resolve_remote_tag_sha "$tag")"
```

Require `local_tag_sha`, `remote_tag_sha`, and `release_sha` to be equal and
non-empty. Then require no output from `git status --porcelain`.

```bash
git status --porcelain
```

## Final Report

Report concisely:

- Previous release and new version/tag.
- SemVer component selected and the change categories supporting it.
- Commits added, including any CI or release workflow fixes.
- CI run ID and URL.
- Release run ID and URL.
- GitHub Release URL.
- Expected asset count and checksum confirmation.
- Whether Windows/macOS signing was performed, skipped because credentials were
  absent, or signed-only without notarization when that state is visible.
- Any remaining operational warnings, without restating secrets.

Do not say "released" until every verification in this skill succeeds.
