# Ownership, RAII, and Borrows (provisional)

Status: provisional implementation description; see also [ownership inference](ownership-inference.md).

Core choices:
- **Destructor:** `fn deinit()` (Zig-style, no separate keyword).
- **Move vs Copy:** types with `deinit` (or containing a field / array element that needs drop) are **move-only (unique)**; plain POD types without destructors remain **copyable**.
- **Borrows:** `&T` (read-only borrow) and `&mut T` (mutable borrow) with lifetime checking — no `'a` lifetime annotations.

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
- `deinit` must be a non-static, non-const instance block method with zero parameters and no explicit return type (`LUM1060` otherwise). Its implicit return type is `void`.
- `deinit` cannot be called directly in user code (`LUM1060`); the compiler invokes it deterministically when the owning value is destroyed.
- A type **needs drop** (`NeedsDrop`) if:
  - it is a struct with `deinit`, or
  - it is a struct with at least one field that needs drop, or
  - it is a fixed-size array `[N]T` where `T` needs drop, or
  - it is an error union `!T` where `T` needs drop.
- Destruction order:
  - Fields of a struct are dropped after the struct's own `deinit()` body finishes, in reverse declaration order.
  - Elements of an array `[N]T` are dropped in reverse index order (`N-1 .. 0`).
  - An owning error union `!T` drops its `Ok` payload if it has not been moved out via `try` or `catch`.
  - Unconsumed owning temporaries (e.g. `make(1).id + make(2).id`) are dropped in reverse order at the end of the statement or condition.
  - Local variables in a scope are dropped in **reverse declaration order** when leaving the scope (normal exit, `return`, `try` error propagation, `break`, `continue`).
  - Reassigning a live owning variable (`x = expr`) evaluates `expr` first, drops the previous value of `x` if it is still live, and then stores the new value.
- Calling `r.method()` inside a scope does **not** destroy `r`; `self` is implicitly borrowed for the duration of the call.

## 2. Move Semantics

Values whose type needs drop are **move-only**:
- `let b = a` moves ownership from `a` to `b`.
- `b = a` moves ownership from `a` to `b` (dropping `b`'s previous live value, if any).
- Passing `a` to an owning parameter moves ownership into the callee (the callee drops it on exit unless returned or moved further). Unannotated owning parameters may instead be inferred as borrows; see [ownership inference](ownership-inference.md).
- `return a` moves ownership out of the function to the caller.
- Constructing `Wrapper{a}` or `[a, b]` moves the element(s) into the container.
- Using, moving, or borrowing a moved-from variable is a compile error (`LUM1061`).
- Reassigning a moved-from variable restores its live state (`a = Resource{2}`).
- Moving out of a borrowed value (`self`, `&T`, `&mut T`), a struct field, or an array element is rejected (`LUM1062`).
- Moving an outer owning variable inside a loop body is rejected (`LUM1061`) unless reassigned before the next iteration.
- Conditional moves in `if`/`else`: a variable moved in either branch is tracked with a compiler drop flag in IR so runtime destruction executes **at most once** per live value. Reading it after the `if`/`else` without reassigning is `LUM1061`.
- Move-only types cannot be placed into interfaces (`LUM1035`). Error unions `!T` **do** support owning payloads; `try` and `catch` consume the error union and move the payload out on `Ok`.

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
- `&expr` and `&mut expr` require an addressable place (local, parameter, field, or array element; not a temporary).
- Explicit dereference `*p` reads a borrow and allows assignment/compound assignment when `p` is `&mut T` (`LUM1064` otherwise).
- Auto-dereference applies for field access, indexing, and method calls on borrows.
- Through `&T`, mutating fields/elements or calling non-`const` methods is rejected (`LUM1064`).
- Aliasing:
  - A live `&mut x` prevents any other `&x`, `&mut x`, direct read, direct mutation, or move of `x` while the borrow is live (`LUM1064` / `LUM1063`).
  - One or more live `&x` borrows prevent `&mut x`, direct mutation, or move of `x` while the borrow is live (`LUM1064` / `LUM1063`).
  - Disjoint struct fields (`&mut p.x` and `&mut p.y`) and disjoint constant array elements (`&mut arr[0]` and `&mut arr[2]`) may be borrowed simultaneously; dynamic indices are treated conservatively as overlapping.
  - `&mut T` bindings are move-only: `let r2 = r1` transfers exclusivity to `r2` and marks `r1` moved (`LUM1061`). Passing `r1` to a call reborrows it for the call.
  - Reborrowing through a borrow variable (`let r2 = &*r1`) blocks conflicting direct access through `r1` while `r2` is active.
  - Passing `&x` / `&mut x` directly to a function call borrows `x` only for the call expression; conflicting arguments in the same call are rejected (`LUM1064`).
  - Active borrows and borrow origins are joined across `if`/`else` and `catch` branches so reassigning a borrow in one branch cannot drop exclusivity on the original referent.
- Lifetime / escape (scope-based, no `'a`):
  - Returning a borrow of a local variable (`return &local` or `return &mut local`) is rejected (`LUM1063`).
  - Assigning a borrow of an inner-scope local to an outer-scope borrow variable is rejected (`LUM1063`).
  - Storing borrows in structs, arrays, interfaces, or error unions is rejected (`LUM1035`).
- Borrows do **not** own the referenced value; leaving scope with a borrow variable never triggers `deinit`.

## 4. Diagnostics

| Code | Meaning |
| --- | --- |
| `LUM1060` | Invalid `deinit` signature or direct `deinit()` call |
| `LUM1061` | Use after move / move inside loop |
| `LUM1062` | Cannot move out of a borrowed value, field, or array element |
| `LUM1063` | Dangling borrow, borrow escape, or moving/reassigning a borrowed value |
| `LUM1064` | Borrow aliasing or mutability violation |
| `LUM2005` | Runtime use-after-free, double-free, or double-move detected by the reference interpreter |
| `LUM2006` | Resource leak detected at program exit by the reference interpreter |

## 5. IR and Reference Interpreter

- `Opcode.Drop`: destroys a live value according to its register type (invokes `deinit` if present, then drops fields/elements/error-union payloads in reverse order, and marks the logical allocation as freed).
- `Opcode.NewRef`, `Opcode.NewFieldRef`, `Opcode.NewIndexRef`, `Opcode.LoadRef`, `Opcode.StoreRef`: reference-slot table entries used for borrowed scalars, struct fields, and array elements without changing plain unborrowed scalar registers.
- `IrInterpreter` tracks liveness (`Alive`), owning allocations (`OwnedAllocations`), and shared control blocks (`OwnedSharedBlocks`). Accessing or dropping a freed entry fails with `LUM2005`, and exiting `Run` with undropped owning allocations or unfreed shared control blocks fails with `LUM2006`, independent of the .NET GC.
- `comptime` executes on the same IR and interpreter, so `Drop` and move rules behave identically at compile time.

## 6. Shared and weak reference counting (provisional)

- `shared T` wraps a value in a deterministic reference-counted control block (`shared(expr)` moves owning `expr` or copies POD values).
- Copying, assigning, passing, or returning `shared T` retains (`strongCount += 1`) instead of moving or deep-copying.
- Auto-dereference applies to fields, array indexing, and instance methods on `shared T`; `*s` reads/writes the wrapped value (including `shared i32`).
- `weak T` (`weak s`) creates a non-owning weak handle (`weakCount += 1`). `w.upgrade()` returns `!shared T` (`WeakError.Expired` once `strongCount` reaches `0`).
- Dropping the last strong reference runs `deinit()` and frees the payload immediately (before `deinit()` returns, `weak.upgrade()` already yields `WeakError.Expired`). The control block itself is freed when both `strongCount` and `weakCount` reach `0`.
- **No tracing GC / explicit cycle policy:** ownership inference never silently introduces `shared` or `weak`. Reference counting alone cannot reclaim strong cycles; any unfreed cycle is reported honestly by the reference interpreter as `LUM2006`. Use `weak T` to break cycles.
- Opcodes: `NewShared`, `MakeWeak`, `Retain`, `UnwrapShared`, `UpgradeWeak` (release reuses `Opcode.Drop`).
