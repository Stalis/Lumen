# Experimental C++23 backend

`lumen build <file> [-I <dir>]... [-L <dir>]... [-l <lib>]...` lowers a program
through the existing semantic analyzer and IR, emits C++23, and invokes
`c++ -std=c++23` (or the executable specified by `CXX`; an unset, empty, or
whitespace `CXX` falls back to `c++`). Repeatable `-I`/`--include`,
`-L`/`--lib-dir`, and `-l`/`--link` options are merged with compiler/linker
options collected from `extern` providers (`ExternCodegenRegistry`). Test files
(`*.test.lumen`) are rejected before loading with a help hint pointing to
`lumen test <file>`. Output is written to `build/<name>.cpp` and `build/<name>`
(`.exe` on Windows), relative to the current directory, using the source file's
base name (different paths sharing a filename overwrite the same output). The
C++ file is replaced before the compiler runs; the executable is compiled to a
temporary file and moved into place only after compilation succeeds. If
compilation fails, an existing executable remains and may be stale. Compiler
stdout/stderr are inherited directly. The invoked compiler must accept
GCC/Clang-style options; MSVC's `cl` driver is not supported yet. The resulting
native program does not require .NET and relies on the platform C/C++ runtime.

## Supported subset

The backend supports:
- top-level code and user-defined functions/methods (`Call`, `Ret`, `RetVoid`);
- all integer widths (`i8`–`i64`, `u8`–`u64`, `usize`), `f32`/`f64`, `bool`, `string`, and `void`;
- checked integer arithmetic (`Neg`, `Add`, `Sub`, `Mul`, `Div`), floating-point arithmetic, `Sqrt`, comparisons (`Eq`–`Ge`), and `Print`;
- structured control flow lowered via `Jump` and `JumpIfFalse`;
- structs (POD and owning structs with `deinit`), field access/mutation, borrows (`&T`/`&mut T`, `NewRef`/`NewFieldRef`/`LoadRef`/`StoreRef`/`StoreArena`), and deterministic `Drop`;
- modular `extern "<abi>"` interop (`CallExtern`) via `IExternCodegenProvider` (built-in `"C"` and `"C++"` providers, including C++ template bindings, opaque POD and `owned` RAII types, and program init/shutdown hooks; see [extern.md](../language/extern.md)).

Because `IrLowerer.Lower` defaults to `includeComptime: false`, programs whose
`comptime fn` helpers compile away to supported runtime IR are accepted. The
backend rejects unsupported register types, instructions, unregistered extern
ABIs, error-returning entry points (`fn main(): !void`), and tests with
`LUM3001`; it does not silently generate partial programs.

Integer overflow (including `-INT_MIN` and `INT_MIN / -1`) prints
`"LUM2001: Integer overflow.\n"` to `stderr` and exits with `1`, and division by
zero prints `"LUM2002: Division by zero.\n"` to `stderr` and exits with `1`.
Native runtime diagnostics do not include source locations or the interpreter's
formatted source excerpt. Arrays (`[N]T`), error unions (`!T`), interfaces,
`shared`/`weak` reference counting, `std:mem` slots/buffers, `type` metadata,
and tests are not implemented in the native backend yet.

The generated code uses C++23 as a target, not as the definition of Lumen's
ownership semantics. Explicit IR `Drop` operations determine resource lifetimes.
Use `bash tests/native-smoke.sh` after a Release build (it reads
`src/Lumen.Compiler.CLI/bin/Release/net11.0/Lumen.Compiler.CLI.dll` and honors
`CXX` if set) to compare the initial program and arithmetic failures with the
IR interpreter, and verify that an unsupported program fails with `LUM3001`. The
smoke test requires a C++23-capable `c++` compiler.
