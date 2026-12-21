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
   CI-based .NET analysis rather than automatic analysis. In GitHub repository
   settings create variables `SONAR_ORGANIZATION` and `SONAR_PROJECT_KEY` with
   the values from SonarQube Cloud, and secret `SONAR_TOKEN` with an analysis
   token. The scanner submits OpenCover coverage and waits for the quality gate.
   Missing configuration fails trusted branch and release jobs.
GitHub repository and Sonar organization administrators must configure the
external services and secrets. No credentials belong in source control. Verify
that the repository's GitHub Actions settings permit `contents: write`,
and `security-events: write` for the relevant jobs.

## Creating a release

After the workflow and services are configured, merge changes to `main` and
create a tag on its current tip, such as `v0.1.0` or `v0.1.0-rc.1`. Pushing the
tag runs unit tests, CodeQL analysis and Sonar quality gate on that commit. All
must pass before packaging starts. The pipeline produces a portable NuGet .NET
Tool package and NativeAOT archives for `linux-x64`, `win-x64`, `osx-arm64`, and
`osx-x64`. Each native executable is tested on its own runner. The release job
creates a draft, attaches the package, archives, and `SHA256SUMS`, and publishes
the GitHub Release. A prerelease tag creates a GitHub prerelease. The package
version and CLI informational version come from the tag. The package is not
published to NuGet.org.

Test the complete setup with an explicit prerelease version before a stable
release. Download the `.nupkg` from GitHub Releases and verify installation with
`dotnet tool install --global Lumen.Compiler.CLI --version <version> --source <directory>`,
where `<directory>` contains the downloaded package. Uninstall with
`dotnet tool uninstall --global Lumen.Compiler.CLI`. Download the appropriate
NativeAOT archive and verify it against `SHA256SUMS`. Linux binaries are built on Ubuntu
24.04 and may require a compatible glibc and system libraries; macOS and Windows
binaries also require compatible target OS versions.

If a run fails after creating a draft GitHub Release, inspect and remove the
draft before retrying, or verify its assets and publish it manually. Changes to
`main` after tagging cause validation to fail; create a new version tag from the
new `main` tip instead of moving a published tag.

NativeAOT currently reports Superpower IL2090 as a visible warning. Its
presence is not proof that all trimming-dependent diagnostics are safe; other
warnings remain errors under the project configuration.
