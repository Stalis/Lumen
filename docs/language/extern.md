# External Language Interop (`extern`, provisional)

Status: provisional implementation specification.

Lumen provides a modular, provider-based `extern "<abi>"` system for calling foreign functions and wrapping foreign types. Built-in providers cover `"C"` and `"C++"`; additional ABIs (such as `"Python"`, `"Lua"`, or custom runtimes) plug in through the compiler's provider interfaces without modifying the parser, IR, or core compiler passes.

## 1. Syntax

Block form (recommended when declaring directives or multiple items):

```lumen
extern "C" {
    header "<math.h>"
    link "m"

    pub fn sin(x: f64): f64
    pub fn c_abs(x: i32): i32 as "abs"
}

const Position = struct {
    x: i32
    y: i32
}

extern "C++" {
    header "<entt/entt.hpp>"

    pub type Entity = "entt::entity"
    pub owned type Registry = "entt::registry"

    pub fn newRegistry(): Registry as "entt::registry()"
    pub fn create(reg: &mut Registry): Entity as "{0}.create()"
    pub fn emplace<T: type>(reg: &mut Registry, e: Entity, val: T): &mut T as "{0}.emplace<{T}>({1}, {2})"
    pub fn get<T: type>(reg: &mut Registry, e: Entity): &mut T as "{0}.get<{T}>({1})"
}
```

Single-declaration shorthand:

```lumen
pub extern "C" fn puts(s: string): i32
pub extern "C++" owned type Handle = "my::Handle"
```

- `extern` declarations must be top-level (`LUM0002` otherwise).
- Inside an `extern "<abi>" { ... }` block:
  - **Directives:** `<key> "<value>"` pairs are parsed generically and validated by the ABI's provider.
  - **External types:** `[pub] [owned] type Name [= "NativeName"]`.
    - `type` declares a copyable (POD) opaque external type.
    - `owned type` declares a move-only owning resource (`NeedsDrop == true`), enforced by Lumen's move-checker and borrow-checker and destroyed deterministically at `Opcode.Drop`.
  - **External functions:** `[pub] fn name[<T: type, ...>](params...) [: ReturnType] [as "binding"]`.
    - When `as "..."` is omitted, the native symbol defaults to `name`.
    - Returning `&T` or `&mut T` from an `extern` function ties the returned borrow's lifetime to its borrow-typed arguments.
- In imported modules, `ModuleLoader` exports `pub` extern types/functions, preserves their unmangled native names/bindings, and tree-shakes unused extern declarations (along with directives of completely unused blocks).

## 2. Built-in Providers

### `"C"` (`CExternSemanticsProvider`, `CExternCodegenProvider`)
- **Directives:** `header`, `link`, `include_dir`, `lib_dir`, `flag`.
- **Generics / template bindings:** not supported (`LUM1081`).
- **Supported types:** integers, floats, `bool`, `string` (`const char*`), `void` (return), `&T`/`&mut T`, POD structs, and extern types.
- If a C function has no `header` directive, the native backend automatically emits an `extern "C"` forward prototype.

### `"C++"` (`CppExternSemanticsProvider`, `CppExternCodegenProvider`)
- **Directives:** `header`, `link`, `include_dir`, `lib_dir`, `flag`, `std`.
- **Generics / template bindings:** supported (`<T: type>` with explicit or inferred type arguments).
- **Template placeholders in `as "..."`:** `{0}`, `{1}`, ... substitute formatted runtime arguments (automatically dereferencing `&T`/`&mut T` to C++ `const T&`/`T&`), and `{T}` substitutes monomorphized C++ type names. Escaped braces use `{{` and `}}`. Out-of-range indices or unknown type placeholders fail semantic analysis with `LUM1081`.
- **Ownership:** `owned type` values are stored in `std::optional<NativeType>`, moved with `std::exchange(..., std::nullopt)`, and deterministically destroyed via `.reset()` on `Opcode.Drop`.

## 3. Writing a Custom Provider (e.g. `"Python"`)

To add a new language/runtime ABI without changing the parser or IR, register implementations of:
1. **`IExternSemanticsProvider`** (`ExternSemanticsRegistry`) — validates custom directives (e.g. `module`, `venv`), external types, and function signatures.
2. **`IExternCodegenProvider`** (`ExternCodegenRegistry`) — contributes compiler/linker options (`NativeBuildOptions`), emits headers/helpers, emits runtime startup/shutdown hooks in `main()` (`EmitProgramInit` / `EmitProgramShutdown`, e.g. `Py_Initialize()` / `Py_FinalizeEx()` via RAII guard), emits call marshaling (`EmitCall`), and emits cleanup (`EmitDrop`, e.g. `Py_XDECREF`).
3. **`IExternRuntimeProvider`** (`ExternRuntimeRegistry`, optional) — executes `CallExtern` inside `IrInterpreter` with `OnProgramStart`, `Invoke`, `Drop`, and `OnProgramEnd` lifecycle hooks.

## 4. Diagnostics and Runtime Behavior

| Code | Meaning |
| --- | --- |
| `LUM1080` | Unknown `extern` ABI or invalid/unknown provider directive |
| `LUM1081` | Unsupported type across `extern` boundary, disallowed generics, or invalid template placeholder |
| `LUM2008` | `CallExtern` executed in `IrInterpreter` without a registered `IExternRuntimeProvider` (use `lumen build` or register a runtime provider) |

External calls are rejected during `comptime` evaluation (`LUM1050`), and `extern` values cannot be passed directly to `print` (`LUM1035`). Use `lumen build <file> -I <dir> -L <dir> -l <lib>` to supply additional native compiler/linker paths alongside provider directives.
