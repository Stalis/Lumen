# Compiler implementation

This document describes the current implementation, not the target architecture
in the [project overview](../overview.md). The compiler and CLI are
written in C#; generated native programs do not require .NET.

## Pipeline

1. `ModuleLoader` loads source files, parses modules, resolves imports and
   visibility, and builds the program used by subsequent stages. See [modules](../language/modules.md).
2. `Lumen.Parser` tokenizes and parses source into syntax nodes with source
   positions and diagnostics.
3. `Lumen.Semantics` resolves names and types and checks program rules. Ownership
   inference and borrow checking are part of semantic analysis. Compile-time
   evaluation uses the IR executor provided by `Lumen.VM`.
4. `IrLowerer` converts the analyzed program to IR. `IrInterpreter` executes
   that IR, including explicit resource operations and runtime diagnostics.
5. For `lumen build`, `CppEmitter` translates the supported IR subset to C++23;
   the CLI invokes a C++ compiler. The [backend guide](native-backend.md) specifies
   the supported subset and diagnostic limitations.

The CLI coordinates these stages and renders diagnostics. `lumen run --dump ast`,
`--dump ownership`, and `--dump ir` expose intermediate information; they do not
all run the same number of stages. `lumen test` discovers companion test files
and executes their tests through the interpreter; see [testing](../language/testing.md).

The parser, semantics, VM, and CLI have separate projects under `src/`; their
tests are under `tests/`. See the [README](../../README.md#getting-started) for
build and test commands.
