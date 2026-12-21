# CI and releases

`.github/workflows/ci-release.yml` builds and tests pull requests and pushes to
`main`, runs CodeQL and SonarQube Cloud, and builds releases on `v*` tags. The
workflow assumes a public GitHub repository: GitHub Code Scanning and the
SonarQube Cloud OSS plan have availability requirements for private projects.
CodeQL also runs weekly. Sonar analyzes same-repository pull requests and pushes;
GitHub does not provide repository secrets to fork pull requests or Dependabot,
so those runs skip Sonar and still run tests and CodeQL. Sonar analyzes merged
changes on `main`. Do not require the Sonar job as a branch protection check for
fork PRs without accounting for that skip.

## Service setup

1. Enable GitHub Actions and Code Scanning. Use CodeQL advanced setup with this
   workflow; disable the default CodeQL setup if it would conflict. `security-events`
   write permission is required for analysis uploads. On release tags CodeQL
   runs but does not upload SARIF; findings do not themselves block releases.
2. Import the repository into SonarQube Cloud using its free OSS plan. Configure
   CI-based .NET analysis rather than automatic analysis. The workflow targets
   organization `stalis` and project `Stalis_Lumen`. In GitHub repository settings
   add the secret `SONAR_TOKEN` with an analysis token authorized for that project.
   The scanner submits OpenCover coverage and waits for the quality gate. A missing
   token fails trusted branch and release jobs.

The Sonar job runs the Python release-automation tests with coverage.py in a
temporary virtual environment and imports their XML coverage alongside the
.NET coverage report.
Python test files are excluded from coverage measurement; the release script
itself remains subject to the quality gate.

GitHub repository and Sonar organization administrators must configure the
external services and secrets. No credentials belong in source control. Verify
that the repository's GitHub Actions settings permit `contents: write`,
and `security-events: write` for the relevant jobs.

## Automatic releases

The baseline is version `0.0.1` at commit
`ed957ea78c58a720103d232f1de8a09d8cb730a3`; it is not a published tag or
release. A push to `main` after this commit triggers release calculation from
the latest published stable tag on the first-parent history, or the baseline.
Only changes since that point are considered. No release is made for changes
without a `feat`, `fix`, or breaking-change marker.

Pull request titles must use Conventional Commit syntax. Preserve the PR title
in the merge commit or squash commit: for example `feat: add arrays`,
`fix(parser): handle empty input`, or `feat!: change syntax`. The default
GitHub merge commit format and squash titles are supported. Use `!` in the
title for breaking changes and describe migration in the PR. A
`BREAKING CHANGE:` footer in the resulting commit also marks a breaking change.
The release notes group features, fixes, and breaking changes and link merge
PRs by number; GitHub Releases is the changelog.

For `0.x`, features and fixes increment the patch version, while breaking
changes increment the minor version and reset the patch. At `1.0` and later,
features increment minor, fixes patch, and breaking changes major. This `0.x`
policy is project-specific; SemVer does not guarantee compatibility before 1.0.
The highest applicable change determines the increment. Documentation-only and
other non-release changes are included in a later range but do not bump it.

Tests, CodeQL, and the Sonar quality gate must succeed before packaging. The
workflow builds a .NET Tool and NativeAOT archives for `linux-x64`, `win-x64`,
`osx-arm64`, and `osx-x64`, verifies the executables, and creates a draft GitHub
Release with `SHA256SUMS` before publishing it. Packages are not published to
NuGet.org. `main` release runs are serialized; a pending run may be replaced by
a newer push, whose calculation includes all unreleased changes. A tag is
created for the exact tested commit, even if `main` advances during the build.

A failed release can be rerun for the same commit: its draft assets are
replaced and the draft is published. If an earlier stable tag has no published
release, subsequent automatic releases fail instead of skipping that version;
repair or rerun the earlier release first. Published tags must not be moved.

## Manual prereleases

To test a prerelease, create a tag such as `v0.1.0-rc.1` on a commit in `main`
history and push it. The tag workflow runs checks and packaging and creates a
GitHub prerelease with GitHub-generated notes. Stable automatic version
calculation ignores prerelease tags. Do not publish a tag simultaneously with an
automatic release for the same version.

Download the `.nupkg` from GitHub Releases and verify installation with
`dotnet tool install --global Lumen.Compiler.CLI --version <version> --source <directory>`.
Uninstall with `dotnet tool uninstall --global Lumen.Compiler.CLI`. Check native
archives against `SHA256SUMS`. Linux binaries are built on Ubuntu 24.04 and may
require compatible glibc and system libraries; macOS and Windows binaries also
require compatible target OS versions.

NativeAOT currently reports Superpower IL2090 as a visible warning. Its
presence is not proof that all trimming-dependent diagnostics are safe; other
warnings remain errors under the project configuration.
