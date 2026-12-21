# Lumen

**Automatic by default. Explicit when needed.**

Lumen is an experimental, statically typed programming language exploring ownership inference, deterministic resource management, and compile-time programming. It aims to make everyday resource management automatic while keeping explicit control available when it matters.

> **Early prototype:** the language and its semantics are evolving. Programs normally run through an IR interpreter; an experimental C++ backend compiles a small integer-only subset to native executables.

## A glimpse of Lumen

```text
let a = 10
let b = 20
let result = a + b * 2

print(result) // 50
```

The prototype includes experiments with functions, structs, structural interfaces, modules, ownership, compile-time evaluation, and language-level tests. See the [examples](examples) and the corresponding documents for supported behavior and limitations.

## Getting started

Install a **.NET 11 SDK** compatible with [global.json](global.json) (`11.0.100`, `latestMajor` roll-forward, prerelease allowed), then from the repository root:

```sh
dotnet restore
dotnet build --no-restore
dotnet run --project src/Lumen.Compiler.CLI --no-build -- run examples/01_basics.lumen
```

The example prints `50`. To inspect a program instead of running it, use `--dump ast`, `--dump ownership`, or `--dump ir`:

```sh
dotnet run --project src/Lumen.Compiler.CLI --no-build -- run examples/01_basics.lumen --dump ir
```

To build the integer-only example with a C++23 compiler (`c++`, or the executable
named by `CXX`), run `dotnet run --project src/Lumen.Compiler.CLI --no-build -- build examples/01_basics.lumen`.
It writes `build/01_basics.cpp` and a native executable (`01_basics` or
`01_basics.exe` on Windows) to `build/`. See
[the backend limitations](docs/compiler/native-backend.md).

Run the compiler's .NET test suite (which also runs `examples/*.test.lumen`) and
the Lumen example tests directly with:

```sh
dotnet test --no-build
dotnet run --project src/Lumen.Compiler.CLI --no-build -- test examples
```

The CLI uses `--help`/`--version` (via `System.CommandLine`), writes diagnostics
to `stderr`, and exits with `0` on success or `1` on error. `lumen test [path]`
accepts a directory (default `.`), a `*.test.lumen` file, or a `.lumen` module
file (running its companion test file). Calling `lumen run` on a `*.test.lumen`
file without `--dump` fails with a hint to use `lumen test`.

## Distribution and releases

When published, releases provide the managed .NET Tool package on NuGet.org and
on GitHub Releases, along with standalone NativeAOT archives for Linux x64,
Windows x64, and macOS on Apple Silicon and Intel. To install the managed tool
from NuGet.org, run `dotnet tool install --global Lumen.Compiler.CLI` (add
`--version <version>` or `--prerelease` as needed). Alternatively, download the
`.nupkg` from GitHub Releases into a local directory and run
`dotnet tool install --global Lumen.Compiler.CLI --version <version> --source <directory>`.
The managed tool requires a compatible .NET 11 runtime. NativeAOT compiles the
Lumen CLI itself; `lumen run` uses the IR interpreter, while `lumen build`
supports the experimental native subset described above.

The [CI and release guide](docs/development/ci-release.md) describes the required service
configuration and release process.

## Explore

- [Documentation index](docs/README.md) — language reference, compiler tools and internals, and development guidance.

- [Examples](examples) — progressively explore the language.
- [Project overview](docs/overview.md) — design goals and intended compiler architecture.
- [GitHub Issues](https://github.com/Stalis/Lumen/issues) — development work and priorities; check existing issues before proposing work.
- [Ownership](docs/language/ownership.md) and [ownership inference](docs/language/ownership-inference.md).
- [Compile-time programming](docs/language/compile-time.md), [modules](docs/language/modules.md), and [testing](docs/language/testing.md).

## License

[BSD 3-Clause License](LICENSE).
