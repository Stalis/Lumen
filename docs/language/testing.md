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
- Duplicate test names within a single file are rejected (`LUM1070`).

## 2. Writing Tests & `doctest`-Style Checks

`test` is a contextual keyword at top level. Every test body has an implicit `!void` return type, so `try` works out of the box without returning `ok` explicitly:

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

- Equality checks support integers, floats, booleans, strings, and error values or sets. Operands must have matching types after literal coercion, except that error values and sets can be compared to one another. Struct, interface, and array values are not supported.
- `check*` / `require*` are scoped to `test "..." { ... }` bodies so regular modules can freely define their own `check` / `require` identifiers; `assert` remains available everywhere.
- Error checks operate on **error unions only** (`!T`, `ErrSet!T`, `!void`, `ErrSet!void`) and validate error tags against concrete error sets at compile time. Unqualified `error.Tag` matches the tag name of inferred `!T` error unions (e.g., `error.Expired` matches `WeakError.Expired`).
- Tests participate in full semantic analysis, ownership inference, borrow checking, NLL, and destructor lowering (`deinit()`).
- Each test runs in its own isolated `Runtime` with automatic leak detection (`LUM2006`), so a failing assertion, unhandled `try` error, or leaked resource fails only that test and never stops the remaining suite.
- Output written via `print(...)` inside a test is captured and shown only when the test fails.
- Progressive verified examples live under `examples/` with companion `*.test.lumen` files.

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

- `whitebox { ... }` is allowed **only** at top level in `*.test.lumen` files (`LUM1070` otherwise, `LUM0002` when nested) and may only contain `test` declarations.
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

Exits with code `0` when all tests pass, and `1` if any test fails, a file fails to compile, or no test files are found.
