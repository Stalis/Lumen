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

- `pub` is allowed on top-level `fn`, `comptime fn`, `const` (scalars, aliases, `struct`, `interface`, `error` sets), and `import` (barrel re-exports).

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

- Relative paths resolve against the importing file's directory; `.lumen` is appended automatically if omitted.
- Multiline named import lists and trailing commas are supported.
- Legacy `import std:math` remains supported and is deduplicated across modules.
- Imports are top-level only.

## 3. Linking and Tree-Shaking

`ModuleLoader` loads the module graph, checks exports/visibility/duplicates/cycles (`LUM1040` / `LUM1002`), mangles non-entry module declarations into isolated internal namespaces (`$m<id>_<name>`), and performs **reachability-based tree-shaking** starting from the entry module:

- Unused `pub` functions, structs, interfaces, error sets, and `const` declarations from imported modules are omitted before semantic analysis, IR lowering, and execution.
- Private helpers called by a reachable exported function are retained automatically.
- Unhandled imported error tags strip the internal module prefix so `main(): !void` still prints the clean `ErrorSet.Tag`.
- Diagnostics from imported files carry `Diagnostic.FilePath`, so `DiagnosticRenderer` prints the exact source snippet from the failing file.
