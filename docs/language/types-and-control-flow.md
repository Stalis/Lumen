# Types and control flow (provisional)

Status: provisional implementation decisions, not a finalized language contract.

## Primitive types, expressions, and branching

Types: `i8 i16 i32 i64 u8 u16 u32 u64 usize f32 f64`. `usize` is a distinct 64-bit unsigned integer type (no implicit conversions with `u64` or other integer types). Casts are not implemented yet. `void` is not a general type name (`fn f(): void {}` is `LUM1008`); it is only accepted as the payload of an error union (`!void`, `ErrorSet!void`). `bool` (`true`, `false`) and `string` (single-line, double-quoted with `\\`, `\"`, `\n`, `\r`, `\t`, `\0` escapes) are supported as plain values with no arithmetic, negation, or compound assignment. Relational comparisons (`<`, `<=`, `>`, `>=`) accept numeric types; equality (`==`, `!=`) accepts numeric, `bool`, `string`, and error tag values (comparing full tag names verbatim), as well as `type` values in comptime contexts. All comparisons produce `bool`. `if (cond) { ... }` (with optional `else` / `else if`) requires a `bool` condition and introduces a block scope for each branch.

## Fixed-size arrays

`[Length]Element` declares a fixed-size array where `Length` is a compile-time integer expression (`0 <= Length <= int.MaxValue`; `LUM1020` for non-integer lengths, `LUM1005` for out-of-range lengths). Array literals use `[e1, e2, ...]`; multi-dimensional arrays (`[2][3]f32`) are supported, and empty `[]` requires a type annotation (`LUM1020`). Elements cannot be interfaces, error unions, or borrows (`LUM1035`). Indexing (`arr[i]`) requires a `usize` index (`LUM1020` otherwise) and traps at runtime with `LUM2004` on out-of-bounds access. POD arrays are deep-copied by value. Arrays do not support negation, binary operators, compound assignment, `==`/`!=`, or `print` (`LUM1020`).

## Error sets and error unions

Error sets (`const FileError = error { NotFound, AccessDenied }`, newline- or comma-separated) define sets of named error tags. Qualified tags (`FileError.NotFound`) carry their full name (`"FileError.NotFound"`, with internal module mangling stripped for display). Anonymous tags (`error.NotFound`) are accepted for inferred unions (`!T` / `!void`) and also for explicit `ErrorSet!T` when the tag name exists in the set — note that when coerced into `ErrorSet!T`, the runtime string remains `"error.NotFound"` rather than `"FileError.NotFound"`, so exact comparisons (`==`/`!=`) and error-check expectations on explicit sets may not match it. Error unions (`!T`, `!void`, `ErrorSet!T`, `ErrorSet!void`, non-nested) represent either a value of type `T` (or success for `void`) or an error tag; they cannot be stored in structs, arrays, or `shared`/`weak`, cannot hold borrows, and do not support arithmetic, negation, or `==`/`!=`. Coercing or propagating (`try`) between explicit error sets checks tag-name subsetting rather than nominal set identity. Functions returning `!void` or `ErrorSet!void` implicitly return success at the end of the body. `try expr` unwraps the union or propagates the error (`LUM1015` outside error-returning functions, `LUM1007` when used as a value on `!void`). `expr catch fallback` (right-associative, lowest precedence) evaluates `fallback` lazily on error and is disallowed on `!void` (`LUM1007`); `expr catch (err) { ... }` (where `err` cannot shadow an existing name in scope, `LUM1002`) and bare `expr catch { ... }` handle errors as statements with an equality-precedence left operand. If `fn main(): !void` (or `ErrorSet!void`, taking no parameters) returns an error, the runtime drops all live resources, prints the error tag name, and exits with status code `1`. Provisional: `print` formats error unions as the error tag name, `ok` (for `void` — note `ok` is output text only, not a language keyword/expression), or the formatted payload for printable `T`.

## Loops, functions, and scoping

Loops unify `while (cond) { ... }`, `for (cond) { ... }`, `for (init; cond; step) { ... }` (each header clause optional), and `for { ... }` into a single `LoopStatement` supporting `break` and `continue` (`LUM1014` outside a loop; `continue` runs `step` before re-evaluating `cond`). All loop forms work identically at runtime and during `comptime` evaluation (guarded by a limit of `1,000,000` IR instructions, `LUM1051`, and call depth `1,000`, `LUM2003` at runtime / `LUM1051` in `comptime`).

Functions support expression bodies (`fn f(x: i32): i32 => expr`) with inferred return types, and top-level functions are hoisted (callable before declaration). Local names cannot shadow existing names in the same function or enclosing block (`LUM1002`), though sibling blocks and code after a block may reuse a name. `import std:math` provides `sqrt` for float types.

## Syntax and operators

- Comments: `//` line comments only (no `/* ... */`). Statements are newline-separated (no `;` terminator; `;` is only used inside 3-clause `for`).
- Numeric literals: decimal digits only (no `0x`/`0b`/`0o`, `_`, or type suffixes; values `> u64.MaxValue` fail with `LUM1005`). Float literals require digits on both sides of `.` (`[0-9]+\.[0-9]+`, no scientific notation or suffixes).
- Reserved keywords (26): `let`, `fn`, `comptime`, `const`, `type`, `struct`, `interface`, `error`, `return`, `try`, `catch`, `if`, `else`, `for`, `while`, `break`, `continue`, `static`, `import`, `pub`, `implements`, `true`, `false`, `mut`, `shared`, `weak`. Contextual identifiers: `test`, `whitebox`, `from`, `as`, `move`.
- Assignment operators: `=`, `+=`, `-=`, `*=`, `/=` (compound assignment accepts numeric types only).
- Precedence (highest to lowest): postfix (`.member`, `.method(...)`, `.method<...>(...)`, `[index]`) → unary (`-`, `try`, `&`, `&mut`, `*`, `shared(...)`, `weak`) → multiplicative left-assoc (`*`, `/`; no `%`) → additive left-assoc (`+`, `-`) → relational left-assoc (`<`, `<=`, `>`, `>=`) → equality left-assoc (`==`, `!=`) → `catch` right-assoc. There are no logical (`&&`, `||`, `!`) or bitwise operators.

## Rules summary

| Topic | Rule |
| --- | --- |
| Literals | Integer and float literals are untyped until context gives a type (`let` annotation, the other operand of a binary operator, a parameter, a return type). If nothing constrains them they default to `i32` / `f64`. A literal outside the range of its type is error `LUM1005`. |
| Negative literals | A minus applied directly to a literal is a negative literal, so `-128` is a valid `i8`. |
| Conversions | None implicit for numeric types. Mixing numeric types (`i32 + i64`, passing `u8` as `i32`) is `LUM1020`/`LUM1021`. An integer literal never becomes a float (`let x: f32 = 1` is an error; write `1.0`). Non-numeric coercions exist for error unions (values, tags, and subsetting error sets), `&mut T` → `&T`, and conforming values into interfaces. |
| Unsigned | Negating a value of unsigned type is `LUM1022`. |
| Integer overflow | Traps at runtime at the type's width (`LUM2001`). Division by zero (`LUM2002`) and `MIN / -1` trap too. |
| Floats | IEEE 754; division by zero yields infinity/NaN and does not trap. `f32` results are rounded to single precision after every operation. |
| `print` | Built-in (runtime only; `LUM1050` in `comptime`) taking 1 value of numeric, `bool`, `string`, error tag, or printable error union type (`!T` where `T` is not struct, interface, or array). Produces no value (`LUM1007`), takes 1 argument (`LUM1004`), and rejects structs, interfaces, borrows, `shared`/`weak` handles (`LUM1035`), and arrays (`LUM1020`). Note: current error-union checking omits `PayloadType.IsRc`, so `print(weak.upgrade())` passes type checking and prints the raw handle index. Finite floats print as the shortest round-trip text and always contain `.` or an exponent (`3.0`). |
| Annotation syntax | `let name: type = expr` |
