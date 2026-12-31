# Compiler implementation

This document describes the current implementation, not the target architecture
in the [project overview](../overview.md). The compiler and CLI are
written in C#; generated native programs do not require .NET.

## Pipeline

1. `ModuleLoader` (in `Lumen.Semantics`) loads source files and invokes
   `LumenParser.ParseProgram` in `Lumen.Parser` (backed by Superpower's
   `LumenTokenizer`) to produce syntax nodes with source positions and
   diagnostics. It resolves imports and visibility, mangles non-entry module
   declarations into `$m<id>_` namespaces, performs reachability-based
   tree-shaking, tracks `std:math` usage, and loads companion `*.test.lumen` /
   `whitebox` blocks. See [modules](../language/modules.md).
2. `SemanticAnalyzer` (`Lumen.Semantics`) resolves names and types and produces
   a `TypedProgram` (HIR). It delegates ownership-mode inference to
   `OwnershipInference` and borrow/lifetime checks to semantic analysis.
   Compile-time evaluation goes through `IComptimeExecutor`, implemented by
   `IrComptimeExecutor` in `Lumen.VM`.
3. `IrLowerer.Lower(typed, includeComptime)` converts `TypedProgram` to
   `IrProgram` (63 `Opcode` variants). By default `includeComptime` is `false`
   (omitting `comptime fn`s); `IrComptimeExecutor` passes `true`.
   `IrInterpreter` exposes `Run` (program execution with `LUM2006` leak
   check and optional `ExternRuntimeRegistry`), `RunTests` (isolated runtime
   per test with `LUM2006` leak check), and `internal ExecuteComptime` (capped
   at `1,000,000` instructions and call depth `1,000`, with exit-time `LUM2006`
   leak checking after untracking any returned owning value).
4. For `lumen build`, `CppEmitter` (with pluggable `ExternCodegenRegistry`
   providers for `"C"`, `"C++"`, and custom ABIs) translates the supported IR
   subset to C++23; the CLI invokes a C++ compiler with provider and CLI
   `-I`/`-L`/`-l` options. The [backend guide](native-backend.md) specifies
   the supported subset and diagnostic limitations.

The CLI coordinates these stages via `System.CommandLine` and renders
diagnostics to `stderr` via `DiagnosticRenderer` (Spectre.Console).
`lumen run --dump ast` (`AstPrinter`), `--dump ownership` (`OwnershipPrinter`),
and `--dump ir` (`IrPrinter`) stop after parsing, semantic analysis, and IR
lowering respectively. `lumen run` (when `--dump` is omitted) and `lumen build` reject `*.test.lumen`
files with a help hint pointing to `lumen test <file>`. `lumen test` discovers
companion test files (skipping `bin`, `obj`, `.git`, `Library`, and
`node_modules`) and executes them through the interpreter; see
[testing](../language/testing.md).

## Diagnostic code families

| Range | Area |
| --- | --- |
| `LUM0001`–`LUM0002` | Lexical and syntax errors (`Lumen.Parser`) |
| `LUM1001`–`LUM1081` | Semantic, module, comptime, ownership/borrow, test, and `extern` ABI/type errors (`Lumen.Semantics`) |
| `LUM2001`–`LUM2008` | Runtime errors: overflow, division by zero, call depth exceeded, index out of bounds, memory error, memory leak, assertion failure, unavailable extern runtime (`IrInterpreter`) |
| `LUM3001` | Unsupported C++23 backend feature (`CppEmitter`) |

The parser, semantics, VM, and CLI have separate projects under `src/`; their
tests are under `tests/`. See the [README](../../README.md#getting-started) for
build and test commands.
