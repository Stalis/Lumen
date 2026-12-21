# Numeric types (provisional)

Status: provisional implementation decisions, not a finalized language contract.

Types: `i8 i16 i32 i64 u8 u16 u32 u64 usize f32 f64`. `usize` is a distinct 64-bit unsigned integer type (no implicit conversions with `u64` or other integer types). Casts are not implemented yet. `bool` (`true`, `false`) and `string` (double-quoted with `\\`, `\"`, `\n`, `\r`, `\t`, `\0` escapes) are supported as plain values with no arithmetic, negation, or compound assignment. Relational comparisons (`<`, `<=`, `>`, `>=`) accept numeric types; equality (`==`, `!=`) accepts numeric, `bool`, `string`, and error tag values, as well as `type` values in comptime contexts. All comparisons produce `bool`. `if (cond) { ... }` (with optional `else` / `else if`) requires a `bool` condition and introduces a block scope for each branch.

Error sets (`const FileError = error { NotFound, AccessDenied }`, newline- or comma-separated) define nominal sets of named error tags. Qualified tags (`FileError.NotFound`) carry their `FullyQualifiedName` (`"FileError.NotFound"`), and anonymous tags (`error.NotFound`) are supported for inferred unions (`!T` / `!void`). Error unions (`!T`, `!void`, `ErrorSet!T`, `ErrorSet!void`, non-nested) represent either a value of type `T` (or success for `void`) or an error tag. Functions returning `!void` or `ErrorSet!void` implicitly return success at the end of the body. `try expr` unwraps the union or propagates the error (verifying set inclusion when the enclosing function has an explicit error set; `LUM1015` outside error-returning functions). `expr catch fallback` evaluates `fallback` lazily on error; `expr catch (err) { ... }` binds `err` with the error set type (or anonymous error type), supporting `==`/`!=` comparison and `print(err)`. If `fn main(): !void` (or `ErrorSet!void`) returns an error, the runtime drops all live resources, prints the error's `FullyQualifiedName`, and exits with a nonzero status code. Provisional: `print` formats error unions as the error's `FullyQualifiedName`, `ok` (for `void`), or the formatted payload for printable `T`.

Loops unify `while (cond) { ... }`, `for (cond) { ... }`, `for (init; cond; step) { ... }` (each header clause optional), and `for { ... }` into a single `LoopStatement` supporting `break` and `continue` (`continue` runs `step` before re-evaluating `cond`). All loop forms work identically at runtime and during `comptime` evaluation (guarded by a step limit `LUM1051` in `comptime`).

| Topic | Rule |
| --- | --- |
| Literals | Integer and float literals are untyped until context gives a type (`let` annotation, the other operand of a binary operator, a parameter, a return type). If nothing constrains them they default to `i32` / `f64`. A literal outside the range of its type is error `LUM1005`. |
| Negative literals | A minus applied directly to a literal is a negative literal, so `-128` is a valid `i8`. |
| Conversions | None implicit. Mixing types (`i32 + i64`, passing `u8` as `i32`) is `LUM1020`/`LUM1021`. An integer literal never becomes a float (`let x: f32 = 1` is an error; write `1.0`). |
| Unsigned | Negating a value of unsigned type is `LUM1022`. |
| Integer overflow | Traps at runtime at the type's width (`LUM2001`). Division by zero (`LUM2002`) and `MIN / -1` trap too. |
| Floats | IEEE 754; division by zero yields infinity/NaN and does not trap. `f32` results are rounded to single precision after every operation. |
| `print` | Built-in for any numeric type. Finite floats print as the shortest round-trip text and always contain `.` or an exponent (`3.0`). |
| Annotation syntax | `let name: type = expr` |
