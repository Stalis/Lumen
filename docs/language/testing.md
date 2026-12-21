# Unit Testing (provisional)

Status: provisional specification — colocated companion `*.test.lumen` files with isolated execution and leak checking.

## 1. File Convention

Tests for a module live in a companion `*.test.lumen` file next to the module:

```text
Vector3.lumen
Vector3.test.lumen
```

- `test "name" { ... }` blocks are allowed **only** at top level in `*.test.lumen` files.
- Placing a `test` block in a regular `.lumen` file is rejected with `LUM1070` (with a help hint pointing to `<Module>.test.lumen`).
- Importing a `*.test.lumen` file from another module is rejected with `LUM1040`.
- `fn main()` is not allowed in `*.test.lumen` files (`LUM1070`).
- Duplicate test names within a single file (including across regular and `whitebox` blocks) are rejected (`LUM1070`).

## 2. Writing Tests & `doctest`-Style Checks

`test` is a contextual keyword at top level; test names in `test "name"` are kept verbatim (escape sequences are not unescaped). Every test body has an implicit `!void` return type, so `try` works out of the box without an explicit bare `return`:

```lumen
import { Vector3 } from "./Vector3"

test "adds two vectors" {
    let a = Vector3{1, 2, 3}
    let b = Vector3{4, 5, 6}
    let c = a.add(b)
    checkEq(c.x, 5)
    checkEq(c.y, 7)
    requireEq(c.z, 9, "z component mismatch")
}
```

Lumen follows `doctest`'s two-tier severity model:
- **`check*`** is **non-fatal**: records the failure (`LUM2007`) and continues running the rest of the test so every broken invariant is reported in one run.
- **`require*`** (and `assert`) is **fatal**: records the failure (`LUM2007`) and aborts the current test immediately (earlier `check*` failures are preserved).

| Non-fatal (`check*`) | Fatal (`require*`) | Signature | Description |
| --- | --- | --- | --- |
| `check(cond[, msg])` | `require(cond[, msg])` / `assert` | `(bool[, string])` | Fails if `cond == false` |
| `checkFalse(cond[, msg])` | `requireFalse(cond[, msg])` | `(bool[, string])` | Fails if `cond == true` |
| `checkEq(actual, expected[, msg])` | `requireEq(actual, expected[, msg])` | `(T, T[, string])` | Fails if `actual != expected` (prints both values) |
| `checkNe(actual, expected[, msg])` | `requireNe(actual, expected[, msg])` | `(T, T[, string])` | Fails if `actual == expected` |
| `checkApprox(a, b, eps[, msg])` | `requireApprox(a, b, eps[, msg])` | `(F, F, F[, string])` | Fails if any argument is NaN, `eps < 0`, or `abs(a - b) > eps` |
| `checkThrows(expr[, msg])` | `requireThrows(expr[, msg])` | `(!T[, string])` | Fails if error union returns `Ok` |
| `checkThrowsAs(expr, tag[, msg])` | `requireThrowsAs(expr, tag[, msg])` | `(!T, ErrTag[, string])` | Fails if `Ok` or error != `tag` |
| `checkThrowsNot(expr, tagOrList[, msg])` | `requireThrowsNot(expr, tagOrList[, msg])` | `(!T, ErrTag \| [ErrTag...][, string])` | Fails if `Ok` or error matches any excluded tag |
| `checkNothrow(expr[, msg])` | `requireNothrow(expr[, msg])` | `(!T[, string])` | Fails if error union returns `Err` |

- Equality checks support integers, floats, booleans, strings, and error values or sets. Operands must have matching types after literal coercion, except that error values and sets can be compared to one another. Struct, interface, array, `type`, borrow (`&T`/`&mut T`), `shared`/`weak`, and error union (`!T`) values are not supported (`LUM1020`).
- `checkApprox` / `requireApprox` require all three numeric arguments to resolve to the same float type (`f32` or `f64`; untyped integer literals or mixed `f32`/`f64` fail with `LUM1020`).
- `check*` / `require*` are scoped to `test "..." { ... }` bodies so regular modules can freely define their own `check` / `require` identifiers; inside a `test`, a user-declared top-level function with the same name also takes precedence over the built-in. `assert` remains available everywhere. All assertion built-ins produce no value (`LUM1007`) and are rejected in `comptime` (`LUM1050`).
- Error checks operate on **error unions only** (`!T`, `ErrSet!T`, `!void`, `ErrSet!void`) and validate error tags against concrete error sets at compile time. Unqualified `error.Tag` matches the tag name of inferred `!T` error unions (e.g., `error.Expired` matches `WeakError.Expired`). Note: if a function returning an explicit `ErrSet!T` returns an anonymous `error.Tag`, its runtime string remains `"error.Tag"` while `checkThrowsAs`/`requireThrowsAs` resolves the expected tag to `"ErrSet.Tag"`, so the match currently returns `false`. `checkThrowsNot`/`requireThrowsNot` rejects an empty exclusion list `[]` (`LUM1020`). Error checks do not move local owning error unions.
- Tests participate in full semantic analysis, ownership inference, borrow checking, NLL, and destructor lowering (`deinit()`).
- Each test runs in its own isolated `Runtime` with automatic leak detection (`LUM2006`), so a failing assertion, unhandled `try` error, or leaked resource fails only that test and never stops the remaining suite.
- Output written via `print(...)` inside a test is captured and shown only when the test fails.
- Progressive verified examples live under `examples/` with companion `*.test.lumen` files (except `examples/03_structs_run.lumen`, which is a standalone runnable example).

## 3. Whitebox Tests

Tests inside `*.test.lumen` only see `pub` exports by default. To explicitly test private symbols (helpers, internal structs, error sets) of the companion module, wrap those tests in a top-level `whitebox { ... }` block:

```lumen
import { Vector3 } from "./Vector3"

test "public API" {
    let a = Vector3{1, 2, 3}
    assert(a.x == 1)
}

whitebox {
    test "private clamp helper" {
        assert(clamp(10, 0, 5) == 5)
    }
}
```

- `whitebox` is a contextual keyword. `whitebox { ... }` is allowed **only** at top level in `*.test.lumen` files (`LUM1070` otherwise, `LUM0002` when nested or containing nested `import`/`test`/`whitebox`) and may only contain `test` declarations (an empty `whitebox {}` is syntactically allowed).
- It grants access **only** to private symbols of the companion module (`Vector3.test.lumen` → `Vector3.lumen`), never to other imported modules.
- Outside `whitebox { ... }`, private symbols remain inaccessible.
- If the test file uses a namespace import of the companion (`import V from "./Vector3"`), both unqualified (`clamp(...)`) and qualified (`V.clamp(...)`) access work inside `whitebox`.
- If the companion module does not exist, `ModuleLoader` reports `LUM1070`.
- `whitebox` tests are labeled `[whitebox]` in `lumen test` output.

## 4. Running Tests

```sh
lumen test                    # recursively finds all *.test.lumen files
lumen test src                # recursively finds tests under src/
lumen test Vector3.test.lumen # runs one test file
lumen test Vector3.lumen      # automatically runs companion Vector3.test.lumen
```

When running from source, invoke `dotnet run --project src/Lumen.Compiler.CLI --no-build -- test ...`. Recursive discovery skips `bin`, `obj`, `.git`, `Library`, and `node_modules` (case-insensitive) and sorts files ordinally. Calling `lumen run foo.test.lumen` without `--dump` fails with an error directing you to `lumen test foo.test.lumen`.

Exits with code `0` when all tests pass (a `*.test.lumen` file with zero declared tests prints `SKIP  (no tests declared)` and exits `0`), and `1` if any test fails, a file fails to compile, the target path does not exist, a `.lumen` file has no companion `*.test.lumen`, or no test files are found.
