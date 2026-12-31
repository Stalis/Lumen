# Lumen documentation

These documents describe the current prototype. Language behavior is provisional;
the [project overview](overview.md) describes the longer-term vision.
Track planned work in [GitHub Issues](https://github.com/Stalis/Lumen/issues).

## Language reference

- [Language basics](language/basics.md)
- [Numeric types, control flow, and errors](language/types-and-control-flow.md)
- [Structs and interfaces](language/structs-and-interfaces.md)
- [Ownership, borrows, and shared values](language/ownership.md)
- [Ownership inference and borrow lifetimes](language/ownership-inference.md)
- [Compile-time evaluation and generics](language/compile-time.md)
- [Modules and imports](language/modules.md)
- [External language interop (`extern`)](language/extern.md)
- [Language-level tests](language/testing.md)

## Compiler and tools

- [Getting started and CLI commands](../README.md#getting-started)
- [Experimental C++ backend and its limitations](compiler/native-backend.md)
- [Compiler implementation](compiler/architecture.md)

## Development

- [Build and test instructions](../README.md#getting-started)
- [CI and releases](development/ci-release.md)
- [Contributor and agent instructions](../AGENTS.md)

When changing behavior, commands, internals, or limitations, update the relevant
documentation in the same change. Keep examples consistent with tests and label
provisional or unsupported behavior explicitly.
