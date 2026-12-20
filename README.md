# Lumen

**Automatic by default. Explicit when needed.**

Lumen is an experimental, statically typed programming language exploring ownership inference, deterministic resource management, and compile-time programming. It aims to make everyday resource management automatic while keeping explicit control available when it matters.

> **Early prototype:** the language and its semantics are evolving. The current implementation runs programs through an IR interpreter; native compilation without a mandatory .NET runtime is a project goal, not an implemented backend.

## A glimpse of Lumen

```text
let a = 10
let b = 20
let result = a + b * 2

print(result) // 50
```

The prototype includes experiments with functions, structs, structural interfaces, modules, ownership, compile-time evaluation, and language-level tests. See the [examples](examples/) and the corresponding documents for supported behavior and limitations.

## Getting started

Install a **.NET 11 SDK** compatible with [global.json](global.json) (prerelease versions are allowed), then from the repository root:

```sh
dotnet restore
dotnet build --no-restore
dotnet run --project src/Lumen.Compiler.CLI --no-build -- run examples/01_basics.lumen
```

The example prints `50`. To inspect a program instead of running it, use `--dump ast`, `--dump ownership`, or `--dump ir`:

```sh
dotnet run --project src/Lumen.Compiler.CLI --no-build -- run examples/01_basics.lumen --dump ir
```

Run the compiler's .NET test suite and the Lumen example tests with:

```sh
dotnet test --no-build
dotnet run --project src/Lumen.Compiler.CLI --no-build -- test examples
```

## Explore

- [Examples](examples/) — progressively explore the language.
- [Project overview and roadmap](docs/lumen-project-overview.md) — design goals and planned compiler architecture (in Russian; some implementation status notes may be outdated).
- [Ownership](docs/ownership.md) and [ownership inference](docs/ownership-inference.md).
- [Compile-time programming](docs/comptime.md), [modules](docs/modules.md), and [testing](docs/testing.md).

## License

[BSD 3-Clause License](LICENSE).
