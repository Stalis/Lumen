# Modules and Selective Imports (provisional)

Status: provisional specification — JS-style file modules with static tree-shaking.

Each `.lumen` file is a module/namespace. Top-level declarations marked with `pub` are exported; private (non-`pub`) declarations stay local to the file.

## 1. Exporting

```lumen
fn secret(x: i32): i32 => x * 2

pub const MathError = error {
    DivByZero
}

pub const Point = struct {
    x: i32
    y: i32
}

pub fn doubleAdd(a: i32, b: i32): i32 => secret(a + b)
```

- `pub` is allowed on top-level `fn`, `comptime fn`, `const` (scalars, aliases, `struct`, `interface`, generic `struct<...>`/`interface<...>`, `error` sets), and file `import` (barrel re-exports). It is not allowed on legacy `import std:math`. `pub` is accepted syntactically on struct and interface method signatures, but member visibility is currently not enforced.

## 2. Importing

```lumen
// Selective named import (with optional alias)
import { doubleAdd as add2, Point } from "./math"

// Namespace import (file as namespace)
import Math from "./math"
let p: Math.Point = Math.Point{1, 2}

// Barrel file (index.lumen)
pub import { doubleAdd as add2 } from "./math"
pub import Math from "./math"
```

- Relative paths resolve against the importing file's directory (absolute paths are also accepted); `.lumen` is appended automatically if omitted. Directories are not resolved to `index.lumen`. Importing `*.test.lumen` files is rejected with `LUM1040`.
- Multiline named import lists and trailing commas are supported.
- Standard built-in imports `import std:math` (`sqrt`) and `import std:mem` (`AllocError`, `UninitSlot<T>`, `Slot<T>`, `RawBuffer<T>`, `alloc`, `allocBuffer`, `emptyBuffer`) are validated per module (`LUM1040` for unknown or duplicate `std:*` imports within the same module, with that module's `FilePath`) and deduplicated across reachable modules in multi-module programs. Standard Lumen library modules such as `import { Vector, VecError } from "std:vec"` (or `import Vec from "std:vec"`) resolve through the same module linker and tree-shaker as file modules.
- Imports are top-level only (`LUM0002` otherwise).

## 3. Linking and Tree-Shaking

`ModuleLoader` loads the module graph, checks exports/visibility/duplicates/cycles (`LUM1040` / `LUM1002`), enforces `*.test.lumen` and `whitebox` companion rules (`LUM1070`, see [testing.md](testing.md)), mangles non-entry module declarations into isolated internal namespaces (`$m<id>_<name>`), and performs **reachability-based tree-shaking** starting from the entry module:

- Unused `pub` functions, structs, interfaces, error sets, and `const` declarations from imported modules are omitted before semantic analysis, IR lowering, and execution.
- Top-level executable statements (`let`, assignments, `print`, `if`, loops, etc.) in imported (non-entry) modules are rejected with `LUM1040` carrying the imported module's `FilePath`, except in the companion module loaded for a `*.test.lumen` file's `whitebox` tests (whose top-level statements are skipped during test linking).
- Private helpers called by a reachable exported function are retained automatically.
- Imported error tags strip the internal `$m<id>_` module prefix via `DisplayName()` across semantic error tags, mismatch diagnostics, `print(...)`, `main(): !void`, and test diagnostics.
- Module-loading, parse, import, test-placement, semantic, comptime, and runtime diagnostics emitted from imported files carry `Diagnostic.FilePath` (tracked via module-prefix mapping from `ModuleLoader` into `SemanticAnalyzer`, `TypedFunction`, and `IrFunction`), so `DiagnosticRenderer` prints the exact source snippet from the failing file. Single-file and entry-module diagnostics leave `FilePath` unset after linking and use the entry file's source.
