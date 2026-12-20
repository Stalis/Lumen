# Ownership, RAII, and Borrows (provisional)

Status: provisional M4 specification — explicit ownership before M5 inference.

Core choices:
- **Destructor:** `fn deinit()` (Zig-style, no separate keyword).
- **Move vs Copy:** types with `deinit` (or containing a field / array element that needs drop) are **move-only (unique)**; plain POD types without destructors remain **copyable**.
- **Borrows:** `&T` (read-only borrow) and `&mut T` (mutable borrow) with lexical scope checking — no `'a` lifetime annotations.

## 1. Destructors (`deinit`)

```lumen
const Resource = struct {
    id: i32

    fn deinit() {
        print(self.id)
    }
}
```

Rules:
- `deinit` must be a non-static, non-const instance method with zero parameters and `void` return type (`LUM1060` otherwise).
- `deinit` cannot be called directly in user code (`LUM1060`); the compiler invokes it deterministically when the owning value is destroyed.
- A type **needs drop** (`NeedsDrop`) if:
  - it is a struct with `deinit`, or
  - it is a struct with at least one field that needs drop, or
  - it is a fixed-size array `[N]T` where `T` needs drop.
- Destruction order:
  - Fields of a struct are dropped after the struct's own `deinit()` body finishes, in reverse declaration order.
  - Elements of an array `[N]T` are dropped in reverse index order (`N-1 .. 0`).
  - Local variables in a scope are dropped in **reverse declaration order** when leaving the scope (normal exit, `return`, `try` error propagation, `break`, `continue`).
  - Reassigning a live owning variable (`x = expr`) evaluates `expr` first, drops the previous value of `x` if it is still live, and then stores the new value.
- Calling `r.method()` inside a scope does **not** destroy `r`; `self` is implicitly borrowed for the duration of the call.

## 2. Move Semantics

Values whose type needs drop are **move-only**:
- `let b = a` moves ownership from `a` to `b`.
- `b = a` moves ownership from `a` to `b` (dropping `b`'s previous live value, if any).
- Passing `a` to a parameter of value type `T` moves ownership into the callee (the callee drops it on exit unless returned or moved further).
- `return a` moves ownership out of the function to the caller.
- Constructing `Wrapper{a}` or `[a, b]` moves the element(s) into the container.
- Using, moving, or borrowing a moved-from variable is a compile error (`LUM1061`).
- Reassigning a moved-from variable restores its live state (`a = Resource{2}`).
- Moving out of a borrowed value (`self`, `&T`, `&mut T`), a struct field, or an array element is rejected (`LUM1062`).
- Moving an outer owning variable inside a loop body is rejected (`LUM1061`) unless reassigned before the next iteration. (In M4, any move of an outer variable inside a loop body is rejected.)
- Conditional moves in `if`/`else`: a variable moved in either branch is tracked with a compiler drop flag in IR so runtime destruction executes **at most once** per live value. Reading it after the `if`/`else` without reassigning is `LUM1061`.
- Move-only types cannot be placed into interfaces or error unions in M4 (`LUM1035`).

POD types (scalars, `bool`, `string`, structs without `deinit` or owning fields, arrays of POD types) continue to copy as before.

## 3. Explicit Borrows (`&T` and `&mut T`)

```lumen
fn inspect(r: &Resource): i32 {
    return r.id
}

fn rename(r: &mut Resource, id: i32) {
    r.id = id
}

fn main() {
    let r = Resource{1}
    print(inspect(&r))
    rename(&mut r, 2)
    print(inspect(&r))
}
```

Rules:
- `&T` is a read-only borrow; `&mut T` is an exclusive mutable borrow.
- `&mut T` coerces implicitly to `&T` (read-only view).
- `&expr` and `&mut expr` require an addressable place (local, parameter, or struct/array field/element; not a temporary). Borrowing an individual scalar field or scalar array element is not yet supported in M4 (`LUM1063`).
- Explicit dereference `*p` reads a borrow and allows assignment/compound assignment when `p` is `&mut T` (`LUM1064` otherwise).
- Auto-dereference applies for field access, indexing, and method calls on borrows.
- Through `&T`, mutating fields/elements or calling non-`const` methods is rejected (`LUM1064`).
- Aliasing:
  - A live `&mut x` prevents any other `&x`, `&mut x`, direct mutation, or move of `x` in the same scope (`LUM1064` / `LUM1063`).
  - One or more live `&x` borrows prevent `&mut x`, direct mutation, or move of `x` in the same scope (`LUM1064` / `LUM1063`).
  - Passing `&x` / `&mut x` directly to a function call borrows `x` only for the call expression.
- Lifetime / escape (scope-based, no `'a`):
  - Returning a borrow of a local variable (`return &local` or `return &mut local`) is rejected (`LUM1063`).
  - Assigning a borrow of an inner-scope local to an outer-scope borrow variable is rejected (`LUM1063`).
  - Storing borrows in structs, arrays, interfaces, or error unions is rejected in M4 (`LUM1035`).
- Borrows do **not** own the referenced value; leaving scope with a borrow variable never triggers `deinit`.

## 4. Diagnostics

| Code | Meaning |
| --- | --- |
| `LUM1060` | Invalid `deinit` signature or direct `deinit()` call |
| `LUM1061` | Use after move / move inside loop |
| `LUM1062` | Cannot move out of a borrowed value, field, or array element |
| `LUM1063` | Dangling borrow, borrow escape, or moving/reassigning a borrowed value |
| `LUM1064` | Borrow aliasing or mutability violation |
| `LUM2005` | Runtime use-after-free or double-free detected by the reference interpreter |

## 5. IR and Reference Interpreter

- `Opcode.Drop`: destroys a live value according to its register type (invokes `deinit` if present, then drops fields/elements in reverse order, and marks the logical allocation as freed).
- `Opcode.NewRef`, `Opcode.LoadRef`, `Opcode.StoreRef`: 1-slot arena cells used for borrowed scalar variables so `&mut i32` mutates the referent without changing plain unborrowed scalar registers.
- `IrInterpreter` tracks liveness for every arena entry. Accessing or dropping a freed entry fails with `LUM2005`, independent of the .NET GC.
- `comptime` executes on the same IR and interpreter, so `Drop` and move rules behave identically at compile time.
