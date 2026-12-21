# Experimental C++23 backend

`lumen build <file>` lowers a program through the existing semantic analyzer and
IR, emits C++23, and invokes `c++ -std=c++23` (or the executable specified by
`CXX`). Output is written to `build/<name>.cpp` and `build/<name>` (`.exe` on
Windows), relative to the current directory. The C++ file is replaced before
the compiler runs; the executable is replaced only after compilation succeeds.
If compilation fails, an existing executable remains and may be stale. The
invoked compiler must accept GCC/Clang-style options;
MSVC's `cl` driver is not supported yet. The resulting native program does not
require .NET, but uses the platform C runtime for output.

The first slice supports only top-level programs with `i32` constants, copies,
negation, addition, subtraction, multiplication, division, and `print`. The
backend rejects unsupported register types, instructions, functions and tests
with `LUM3001`; it does not silently generate partial programs. Arithmetic is
checked at the `i32` width: overflow reports `LUM2001`, and division by zero
reports `LUM2002`. Native runtime diagnostics currently include the error code
and message but do not include source locations or the interpreter's formatted
source excerpt. Other integer widths, floats, strings, branches, loops,
functions, structs, ownership and error unions are not implemented.

The generated code uses C++23 as a target, not as the definition of Lumen's
ownership semantics. Explicit IR operations will determine resource lifetimes;
C++ RAII, exceptions and smart pointers must not silently replace those rules.
Use `bash tests/native-smoke.sh` after a Release build to compare the initial
program and arithmetic failures with the IR interpreter. The smoke test requires
a C++23-capable `c++` compiler.
