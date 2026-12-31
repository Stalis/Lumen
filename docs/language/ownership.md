# Ownership, RAII, and Borrows (provisional)

Status: provisional implementation description; see also [ownership inference](ownership-inference.md).

Core choices:
- **Destructor:** `fn deinit()` (Zig-style, no separate keyword).
- **Move vs Copy:** non-RC types that need drop (structs with `deinit`, or structs/arrays/error unions containing a `NeedsDrop` value) are **move-only (unique)**; `shared T` and `weak T` are **reference-counted** (retained on copy/assign/pass/return); plain POD types without destructors remain **copyable**.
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
- `deinit` must be a non-static, non-const instance block method with zero parameters and no explicit return type (`LUM1060` otherwise) and no `comptime` parameters (`LUM1050`). Its implicit return type is `void`.
- `deinit` cannot be called directly in user code (`LUM1060` on an instance, `LUM1034` via `Type.deinit()`); the compiler invokes it deterministically when the owning value is destroyed.
- A type **needs drop** (`NeedsDrop`) if:
  - it is a reference-counted handle (`shared T` or `weak T`), or
  - it is a struct with `deinit`, or
  - it is a struct with at least one field that needs drop, or
  - it is a fixed-size array `[N]T` where `T` needs drop, or
  - it is an error union `!T` where `T` needs drop.
- Destruction order:
  - Fields of a struct are dropped after the struct's own `deinit()` body finishes, in reverse declaration order.
  - Elements of an array `[N]T` are dropped in reverse index order (`N-1 .. 0`).
  - An owning error union `!T` drops its `Ok` payload if it has not been moved out via `try` or a `catch` expression (statement-form `catch (err) { ... }` does not unwrap/move the `Ok` payload).
  - Unconsumed owning temporaries (e.g. `make(1).id + make(2).id`) are dropped in reverse order at the end of the statement or condition.
  - Local variables in a scope are dropped in **reverse declaration order** when leaving the scope (normal exit, `return`, `try` error propagation, `break`, `continue`).
  - Reassigning a live owning variable, struct field, or array element (`x = expr`, `s.f = expr`, `arr[i] = expr`) evaluates `expr` first, drops the previous live value, and then stores the new value.
- Calling `r.method()` inside a scope does **not** destroy `r` (`self` is implicitly borrowed for the duration of the call), unless the method declares `move self` as its first parameter (`fn consume(move self)`). A `move self` method takes ownership of the receiver, marks the caller's binding moved (`LUM1061` on reuse), cannot be called through a borrow/shared handle/field/element (`LUM1062`), and cannot be `static`, `const`, `construct`, or `deinit` (`LUM1060`).

## 2. Move Semantics

Non-RC values whose type needs drop are **move-only** (for reference-counted `shared T`/`weak T`, see §6):
- `let b = a` moves ownership from `a` to `b`.
- `b = a` moves ownership from `a` to `b` (dropping `b`'s previous live value, if any).
- Passing `a` to an owning parameter moves ownership into the callee (the callee drops it on exit unless returned or moved further). Unannotated owning parameters may instead be inferred as borrows; see [ownership inference](ownership-inference.md).
- `return a` moves ownership out of the function to the caller.
- Constructing `Wrapper{a}`, `[a, b]`, or `shared(a)` moves the owning value into the container/control block.
- Using, moving, or borrowing a moved-from variable is a compile error (`LUM1061`).
- Reassigning a moved-from variable restores its live state (`a = Resource{2}`), except self-assignment (`a = a`).
- Moving out of a borrowed value (`self`, `&T`, `&mut T`), a struct field, or an array element is rejected (`LUM1062`).
- Moving an outer owning variable (including a `for`-init variable) inside a loop body is unconditionally rejected (`LUM1061`).
- Conditional moves in `if`/`else`: a variable moved in either branch is tracked with a compiler drop flag in IR so runtime destruction executes **at most once** per live value. Reading it after the `if`/`else` without reassigning is `LUM1061`. Branches that always return (`AlwaysReturns`) do not merge their moved/borrow states into code after the branch.
- Types that need drop (including `shared T` and `weak T`) and borrows cannot be placed into interfaces (`LUM1035`). Error unions `!T` **do** support owning payloads; `try` and `catch` **expressions** consume the error union and move the payload out on `Ok` (whereas `catch (err) { ... }` statements do not).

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
- `&expr` and `&mut expr` require an addressable place (local, parameter, field, array element, or dereference `*p`; not a temporary). Nested borrow types (`&&T`) and nested borrow expressions (`&&x`, `&r` where `r: &T`) are rejected (`LUM1020` / `LUM1063`).
- Explicit dereference `*p` reads a borrow and allows assignment/compound assignment when `p` is `&mut T` (`LUM1064` otherwise).
- Auto-dereference applies for field access, indexing, and method calls on borrows.
- Through `&T`, mutating fields/elements, taking `&mut` (including through `self` in a `const` method), or calling non-`const` methods is rejected (`LUM1064`). Calling a `const` method on a value with an active `&mut` borrow is also rejected (`LUM1064`).
- `print` rejects borrows, `shared T`, and `weak T` (`LUM1035`).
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
  - Storing borrows in structs, arrays, interfaces, `shared`/`weak`, or memory slots/buffers is rejected (`LUM1035`). Error unions **may** carry borrows (`E!&T`, `E!&mut T`, `!&T`, `!&mut T`) with full borrow-origin, lifetime/escape, and `&mut` move-exclusivity checking.
- Borrows do **not** own the referenced value; leaving scope with a borrow variable never triggers `deinit`.

## 4. Diagnostics

| Code | Meaning |
| --- | --- |
| `LUM1035` | Unsupported container, interface, `shared`/`weak`, or `print` type (e.g. borrows or `NeedsDrop` in interfaces, borrows in structs/arrays/error unions) |
| `LUM1060` | Invalid `deinit` signature or direct `deinit()` call |
| `LUM1061` | Use after move / move inside loop |
| `LUM1062` | Cannot move out of a borrowed value, field, or array element |
| `LUM1063` | Borrowing a temporary, nested borrow expression, dangling borrow, borrow escape, or moving a borrowed value |
| `LUM1064` | Borrow aliasing, mutability violation, or reassigning/mutating a borrowed value |
| `LUM2005` | Runtime use-after-free, double-free, or double-move detected by the reference interpreter |
| `LUM2006` | Resource leak detected at program exit by the reference interpreter |

`LUM1061`, `LUM1063`, and `LUM1064` include secondary diagnostic labels (e.g. `"value moved here"`, `"borrow created here"`, `"mutable borrow created here"`) and hints where available.

## 5. IR and Reference Interpreter

- `Opcode.Drop`: destroys a live value according to its register type (invokes `deinit` if present, then drops fields/elements/error-union payloads in reverse order, and marks the logical allocation as freed).
- `Opcode.NewRef`, `Opcode.NewFieldRef`, `Opcode.NewIndexRef`, `Opcode.LoadRef`, `Opcode.StoreRef`: reference-slot table entries used for borrowed non-struct/non-array values (scalars, `bool`, `string`, RC handles, error unions), struct fields, array elements, and boxed non-aggregate `shared T` payloads without changing plain unborrowed scalar registers.
- `IrInterpreter` tracks liveness (`Alive`), owning allocations (`OwnedAllocations`), and shared control blocks (`OwnedSharedBlocks`). Accessing or dropping a freed entry fails with `LUM2005`, and exiting `Run` or `RunTests` with undropped owning allocations or unfreed shared control blocks fails with `LUM2006`, independent of the .NET GC.
- `comptime` executes on the same IR and interpreter, so `Drop`, `LUM2005`, and exit-time `LUM2006` leak checks run at compile time (after untracking any owning value returned to the host as a `ComptimeValue`).

## 6. Shared and weak reference counting (provisional)

- `shared T` wraps a value in a deterministic reference-counted control block (`shared(expr)` requires parentheses and moves owning `expr` or copies POD values). `shared`/`weak` reject borrows, nested `shared`/`weak`, interfaces, and error unions (`LUM1035`); `shared(expr)` also rejects `void` (`LUM1035`), while `shared void` / `weak void` in type syntax fail as unknown type `void` (`LUM1008`). `shared T` and `weak T` break recursive struct layout cycles.
- Copying, assigning, passing, or returning `shared T` retains (`strongCount += 1`) and `weak T` retains (`weakCount += 1`) instead of moving or deep-copying.
- Auto-dereference applies to fields, array indexing, and instance methods on `shared T`; `*s` reads/writes the wrapped value (including `shared i32`). There is no read-only `shared const T` variant: mutation and non-`const` methods are allowed through any `shared T` alias without borrow-checker exclusivity.
- `weak T` (`weak expr`, parentheses not required) creates a non-owning weak handle (`weakCount += 1`). It does not auto-dereference; only `.upgrade()` (0 arguments) is valid. `w.upgrade()` returns an untyped `!shared T` whose expired error string is `"WeakError.Expired"` once `strongCount` reaches `0` (matched in tests via `error.Expired`).
- `print` rejects `shared T` and `weak T` (`LUM1035`).
- Dropping the last strong reference runs `deinit()` and frees the payload immediately (before `deinit()` returns, `weak.upgrade()` already yields `WeakError.Expired`). The control block itself is freed when both `strongCount` and `weakCount` reach `0`.
- **No tracing GC / explicit cycle policy:** ownership inference never silently introduces `shared` or `weak`. Reference counting alone cannot reclaim strong cycles; any unfreed cycle is reported honestly by the reference interpreter as `LUM2006`. Use `weak T` to break cycles.
- Opcodes: `NewShared`, `MakeWeak`, `Retain`, `UnwrapShared`, `UpgradeWeak` (release reuses `Opcode.Drop`).

## 7. Explicit Heap Slots, Raw Buffers, and `Vector<T>` (`std:mem` and `std:vec`, provisional)

`import std:mem` exposes explicit heap allocation primitives backed by per-slot initialization tracking in the reference interpreter:
- `AllocError` (`error { OutOfMemory }`)
- `alloc<T>(): AllocError!UninitSlot<T>` — allocates a single uninitialized heap slot.
  - `uninit.init(value): Slot<T>` consumes `UninitSlot<T>`, moves/copies `value` into the slot, and transitions to `Slot<T>`.
  - `uninit.dealloc()` consumes `UninitSlot<T>` and frees the memory without running `T.deinit()`. Scope exit drops `UninitSlot<T>` the same way.
  - `Slot<T>` auto-dereferences (`s.field`, `s[i]`, `s.method()`, `*s`, `&*s`, `&mut *s`) with unique ownership and borrow-checker exclusivity. `slot.deinit(): UninitSlot<T>` consumes `Slot<T>`, runs `T.deinit()`, and returns the raw `UninitSlot<T>` for reuse without reallocation. Scope exit drops `T` and frees the slot.
- `allocBuffer<T>(capacity: usize): AllocError!RawBuffer<T>` and `emptyBuffer<T>(): RawBuffer<T>` — dynamic heap buffer of uninitialized slots (`capacity()`, `initAt(i, val)`, `takeAt(i): T`, `deinitAt(i)`, `get(i): &T`, `getMut(i): &mut T`, `dealloc()`).
  - The reference interpreter tracks per-slot initialization: initializing an already-initialized slot or reading/taking/deinitializing an uninitialized slot fails with `LUM2005`, out-of-bounds indices fail with `LUM2004`, and freeing a `RawBuffer<T>` that still holds initialized `NeedsDrop` elements fails with `LUM2006`.
- `UninitSlot<T>`, `Slot<T>`, and `RawBuffer<T>` are move-only owning handles (`NeedsDrop`), break recursive struct layout cycles, and reject `void`, borrows, borrow-error-unions, interfaces (`LUM1035`), `print` (`LUM1035`), and `comptime` (`LUM1050`).
- `import { Vector, VecError } from "std:vec"` provides a generic dynamic array `Vector<T>` implemented in Lumen on top of `RawBuffer<T>` (`construct()`, `length()`, `capacity()`, `isEmpty()`, `reserve`, `push`, `pop`, `get(): VecError!&T`, `getMut(): VecError!&mut T`, `set`, `clear`, `deinit`).
