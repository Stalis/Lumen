# Lumen documentation

These documents describe the current prototype. Language behavior is provisional;
the [project overview](lumen-project-overview.md) describes the longer-term vision.
Track planned work in [GitHub Issues](https://github.com/Stalis/Lumen/issues).

## Language reference

- [Language basics](language-basics.md)
- [Numeric types, control flow, and errors](numeric-types.md)
- [Structs and interfaces](structs.md)
- [Ownership, borrows, and shared values](ownership.md)
- [Ownership inference and borrow lifetimes](ownership-inference.md)
- [Compile-time evaluation and generics](comptime.md)
- [Modules and imports](modules.md)
- [Language-level tests](testing.md)

## Compiler and tools

- [Getting started and CLI commands](../README.md#getting-started)
- [Experimental C++ backend and its limitations](cpp-backend.md)
- [Compiler implementation](compiler.md)

## Development

- [Build and test instructions](../README.md#getting-started)
- [CI and releases](ci-release.md)
- [Contributor and agent instructions](../AGENTS.md)

When changing behavior, commands, internals, or limitations, update the relevant
documentation in the same change. Keep examples consistent with tests and label
provisional or unsupported behavior explicitly.
