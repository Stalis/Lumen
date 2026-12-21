# Experimental C++23 backend

`lumen build <file>` lowers a program through the existing semantic analyzer and
IR, emits C++23, and invokes `c++ -std=c++23` (or the executable specified by
`CXX`; an unset, empty, or whitespace `CXX` falls back to `c++`). Test files
(`*.test.lumen`) are rejected before loading with a help hint pointing to
`lumen test <file>`. Output is written
to `build/<name>.cpp` and `build/<name>` (`.exe` on Windows), relative to the
current directory, using the source file's base name (different paths sharing a
filename overwrite the same output). There are no CLI flags to override the
output directory, compiler flags, or optimization level. The C++ file is replaced
before the compiler runs; the executable is compiled to a temporary file and
moved into place only after compilation succeeds. If compilation fails, an
existing executable remains and may be stale. Compiler stdout/stderr are
inherited directly. The invoked compiler must accept GCC/Clang-style options;
MSVC's `cl` driver is not supported yet. The resulting native program does not
require .NET, uses `<cstdint>`, `<cstdio>`, and `<limits>`, and relies on the
platform C runtime for output.

The first slice supports only top-level programs with `i32` constants, copies,
negation, addition, subtraction, multiplication, division, `print`, and void
return (`RetVoid`, emitted as `return 0;`). Because `IrLowerer.Lower` defaults to
`includeComptime: false`, programs whose `comptime fn` helpers compile away to a
single `i32` entry function are accepted. The backend rejects unsupported
register types, instructions, functions, error-returning entry points
(`fn main(): !void`), and tests with `LUM3001`; it does not silently generate
partial programs. Unsupported opcode diagnostics carry the instruction's source
span, while unsupported functions, error-returning entry points, tests, and
register types emit `LUM3001` without a source location.

Arithmetic uses `std::int64_t` intermediates checked at the `i32` width:
overflow (including `-INT32_MIN` and `INT32_MIN / -1`) prints
`"LUM2001: Integer overflow.\n"` to `stderr` and exits with `1`, and division by
zero prints `"LUM2002: Division by zero.\n"` to `stderr` and exits with `1`.
Native runtime diagnostics do not include source locations or the interpreter's
formatted source excerpt. Other integer widths, floats, `bool`, strings, arrays,
interfaces, `type` metadata, comparisons, `sqrt`, branches, loops, functions,
structs, borrows/reference counting/`drop`, error unions, and tests are not
implemented.

The generated code uses C++23 as a target, not as the definition of Lumen's
ownership semantics. Explicit IR operations will determine resource lifetimes;
C++ RAII, exceptions and smart pointers must not silently replace those rules.
Use `bash tests/native-smoke.sh` after a Release build (it reads
`src/Lumen.Compiler.CLI/bin/Release/net11.0/Lumen.Compiler.CLI.dll` and honors
`CXX` if set) to compare the initial program and arithmetic failures with the
IR interpreter, and verify that an unsupported program (`print(true)`) fails
with `LUM3001`. The smoke test requires a C++23-capable `c++` compiler.
