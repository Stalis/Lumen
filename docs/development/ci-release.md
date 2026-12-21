# CI and releases

`.github/workflows/ci-release.yml` builds and tests pull requests and pushes to
`main`, supports manual `workflow_dispatch` runs, runs CodeQL and SonarQube
Cloud, and builds releases on `v*` tags. The workflow assumes a public GitHub
repository: GitHub Code Scanning and the SonarQube Cloud OSS plan have
availability requirements for private projects. Both `tests` and `codeql` run
weekly (`cron: '24 3 * * 1'`). Sonar analyzes same-repository pull requests,
pushes, and non-scheduled manual runs; GitHub does not provide repository
secrets to fork pull requests or Dependabot, so Sonar skips `schedule`, fork
PRs, and `dependabot[bot]` on all events (while `tests` and `codeql` still run;
note that a skipped `sonar` job also causes packaging jobs that `needs` it to
be skipped). Sonar analyzes merged changes on `main`. Do not require the Sonar
job as a branch protection check for fork PRs without accounting for that skip.

## Service setup

1. Enable GitHub Actions and Code Scanning. Use CodeQL advanced setup with this
   workflow; disable the default CodeQL setup if it would conflict. The `codeql`
   job requires `contents: read`, `security-events: write`, and `actions: read`.
   On tag pushes (`v*`), CodeQL runs with `upload: never`; on `main` pushes
   (including automatic releases), SARIF is uploaded. Findings do not themselves
   block releases unless the CodeQL job fails.
2. Import the repository into SonarQube Cloud using its free OSS plan. Configure
   CI-based .NET analysis rather than automatic analysis. The workflow targets
   organization `stalis` and project `Stalis_Lumen`. In GitHub repository settings
   add the secret `SONAR_TOKEN` with an analysis token authorized for that project.
   The scanner (Java 21, `dotnet-sonarscanner` installed into `$RUNNER_TEMP/sonar`)
   submits OpenCover coverage from `dotnet build --configuration Release --no-incremental`
   and waits for the quality gate; on `refs/tags/*` it passes `/d:sonar.branch.name=main`.
   A missing token fails any non-skipped Sonar run (same-repository PRs, pushes to
   `main`, `v*` tags, and manual runs).
3. Configure **Trusted Publishing** on NuGet.org for account `Stalis` (no
   long-lived NuGet API key is stored in GitHub Secrets). Create a policy for
   package owner `Stalis`, repository owner `Stalis`, repository `Lumen`,
   workflow file `ci-release.yml` (filename only, without `.github/workflows/`),
   and glob pattern `Lumen.Compiler.CLI` (or `Lumen.*` if library packages are
   added later). Leave the environment field blank unless a matching GitHub
   Environment is added to the `publish-nuget` job. The `publish-nuget` job
   requires `contents: read` and `id-token: write` to exchange the GitHub OIDC
   token via `NuGet/login` (pinned to a full commit SHA for `v1.2.0`) for a temporary API key.

The Sonar job runs the Python release-automation tests
(`python3 -m unittest discover -s tests -p 'test_release_notes.py'`) with
`coverage==7.16.2` in a temporary virtual environment (`$RUNNER_TEMP/python-coverage`)
and imports their XML coverage alongside the .NET coverage report. `.coveragerc`
configures `source = scripts`, `relative_files = True`, and `branch = True`;
Python test files are excluded from coverage measurement, while the release
script itself remains subject to the quality gate.

The `tests` job also runs `tests/native-smoke.sh` (checking the C++23 backend
against the IR interpreter) and `scripts/verify-native.ps1` (checking the CLI
for `examples/01_basics.lumen`, `test examples`, and `LUM0002`; requires
`RUNNER_TEMP` to be set).

GitHub repository and Sonar organization administrators must configure the
external services and secrets. No credentials belong in source control. Verify
that the repository's GitHub Actions settings permit `contents: write`, and
`security-events: write` and `actions: read` for the relevant jobs.

## Automatic releases

The baseline is version `0.0.1` at commit
`ed957ea78c58a720103d232f1de8a09d8cb730a3`; it is not a published tag or
release. A push to `main` after this commit triggers release calculation from
the highest stable tag (`vX.Y.Z`) on the first-parent history (excluding `HEAD`),
or the baseline. `scripts/release_notes.py` does not filter candidate tags by
GitHub Release status; the workflow checks that the selected `base_tag` has a
published (`isDraft == false`) release. Only changes since that point are
considered. No release is made for changes without a `feat`, `fix`, or
breaking-change marker.

The `pr-title` job runs on `pull_request` events (`opened`, `synchronize`,
`reopened`, `edited`) and enforces `^[a-z]+(\([^()]+\))?(!)?:\ .+`. Preserve the
PR title in the merge commit or squash commit: for example `feat: add arrays`,
`fix(parser): handle empty input`, or `feat!: change syntax`. The default
GitHub merge commit format and squash titles are supported. Use `!` in the
title for breaking changes and describe migration in the PR. In
`scripts/release_notes.py`, title matching is case-insensitive (`\s+` after
`:`), and either `BREAKING CHANGE:` or `BREAKING-CHANGE:` at the start of any
line in the commit message marks a breaking change. The release notes group
sections in order `## Breaking changes`, `## Features`, `## Fixes`, appending
` (#<N>)` for `Merge pull request #<N>` commits (squash commits rely on GitHub
including `(#<N>)` in the title); non-release commits are omitted from the
notes. GitHub Releases is the changelog.

For `0.x`, features and fixes increment the patch version, while breaking
changes increment the minor version and reset the patch. At `1.0` and later,
features increment minor, fixes patch, and breaking changes major. This `0.x`
policy is project-specific; SemVer does not guarantee compatibility before 1.0.
The highest applicable change determines the increment. Documentation-only and
other non-release changes are included in a later range but do not bump it.

Tests, CodeQL, and the Sonar quality gate must succeed before packaging. The
workflow builds a .NET Tool and NativeAOT archives (`fail-fast: false`):
`lumen-linux-x64.tar.gz` (`ubuntu-24.04`, installing `clang` and `zlib1g-dev`),
`lumen-win-x64.zip` (`windows-2025`), `lumen-osx-arm64.tar.gz` (`macos-15`),
and `lumen-osx-x64.tar.gz` (`macos-15-intel`), verifies the executables with
`scripts/verify-native.ps1`, and creates a draft GitHub Release with
`SHA256SUMS` before publishing it. Each archive contains the CLI binary and
`LICENSE`. After the GitHub Release is published, `publish-nuget` uploads the
`.nupkg` from the `tool-package` artifact to NuGet.org using Trusted Publishing
(`NuGet/login` and `dotnet nuget push --skip-duplicate`). `main` release runs are
serialized; a pending run may be replaced by a newer push, whose calculation
includes all unreleased changes. A tag is created for the exact tested commit,
even if `main` advances during the build; if the tag already exists, publishing
fails unless it points to `GITHUB_SHA`.

A failed release can be rerun for the same commit: its draft assets are
replaced and the draft is published. If `publish-nuget` fails after the GitHub
Release is published (for example, while fixing a Trusted Publishing policy),
rerun `publish-nuget`; `--skip-duplicate` avoids failing on an already-uploaded
version. If the selected base stable tag has no
published release (is draft or missing), subsequent automatic releases fail
instead of skipping that version; repair or rerun the earlier release first.
Published tags must not be moved.

## Manual tags and prereleases

Pushing any valid `v*` tag (stable or prerelease such as `v0.1.0-rc.1`) on a
commit in `origin/main` history runs checks, packaging, GitHub Release creation
with `--generate-notes`, and NuGet.org publishing; tags containing `-` are
marked as prereleases on GitHub and published with their prerelease SemVer
version on NuGet.org. Stable automatic version calculation ignores prerelease
tags. Do not publish a tag simultaneously with an automatic release for the same
version.

Once published to NuGet.org, install the global .NET Tool with
`dotnet tool install --global Lumen.Compiler.CLI` (add `--version <version>` or
`--prerelease` as needed). Alternatively, download the `.nupkg` from GitHub
Releases and verify installation with
`dotnet tool install --global Lumen.Compiler.CLI --version <version> --source <directory>`.
Uninstall with `dotnet tool uninstall --global Lumen.Compiler.CLI`. Check native
archives against `SHA256SUMS`. Linux binaries are built on Ubuntu 24.04 and may
require compatible glibc and system libraries; macOS and Windows binaries also
require compatible target OS versions.

NativeAOT currently reports Superpower IL2090 as a visible warning. Its
presence is not proof that all trimming-dependent diagnostics are safe; other
warnings remain errors under the project configuration.
