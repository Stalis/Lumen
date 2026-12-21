# Ownership inference (provisional)

Status: provisional implementation description — **Automatic by default. Explicit when needed.**

## 1. Scope

The compiler infers ownership modes for **unannotated non-RC owning (`NeedsDrop && !IsRc`) function parameters**.
Direct `shared T` and `weak T` parameters are excluded from inference and stay `Owned` (retained by reference count); structs, arrays, and error unions *containing* `shared`/`weak` still participate in inference.
Plain POD parameters (scalars, `bool`, `string`, POD structs, arrays of POD types) retain value-copy semantics so observable behavior is never silently changed.

Explicit annotations always win (`move` is a contextual keyword and is silently ignored on POD parameters):

| Signature | Mode | Meaning |
| --- | --- | --- |
| `fn f(r: &Res)` | Explicit `Borrow` | Read-only borrow |
| `fn f(r: &mut Res)` | Explicit `BorrowMut` | Exclusive mutable borrow |
| `fn f(move r: Res)` | Explicit `Owned` | Takes ownership and drops `r` unless moved out |
| `fn f(r: Res)` | **Inferred** | Compiler selects the weakest sufficient mode in `{Borrow < BorrowMut < Owned}` |

## 2. Inference Lattice

Inference runs to a fixed point over the monotone lattice:

```text
Borrow  <  BorrowMut  <  Owned
```

Starting from `Borrow` for each unannotated owning parameter `p`:

- Escalate to **`BorrowMut`** when the body:
  - assigns to a field/element of `p` (`p.x = ...`, `p[i] = ...`),
  - calls a non-`const` (or unresolved) method on `p`,
  - borrows `p` mutably (`&mut p`, `&mut p.x`, `&mut p[i]`), or
  - passes `p` to a parameter whose mode is `BorrowMut`.
- Escalate to **`Owned`** when the body:
  - returns `p` (including expression bodies `=> p`),
  - binds or assigns `p` (`let x = p`, `x = p`),
  - places `p` into a struct literal, constructor field initializer, array literal, or error union,
  - wraps `p` in `shared(p)`,
  - consumes `p` with `try` or a `catch` **expression** (statement-form `catch (err) { ... }` does not escalate `p`), or
  - passes `p` to a parameter whose mode is `Owned` (or to an unresolved/generic callee).

Because the lattice has height 2, fixed-point propagation across call chains (including recursion) always terminates.

Limitations:
- Generic functions run single-function inference in isolation after concrete inference finishes, so calls from a generic function to another function conservatively escalate `p` to `Owned`.
- Instance method calls on non-parameter receivers (`local.m(p)`, `self.m(p)`) do not resolve the callee mode during inference and conservatively escalate `p` to `Owned`.

## 3. Call-Site Rules

For an **inferred** `Borrow` or `BorrowMut` parameter:
- Callers may pass an owning variable directly (`inspect(a)`, `grow(a, 3)`) without writing `&` or `&mut`.
- Explicit `&a` / `&mut a` remain accepted as well.
- Temporaries passed directly to an inferred borrow parameter (`inspect(make(1))`) are borrowed for the call and dropped at statement exit.
- The documented aliasing and mutability rules apply: e.g. passing the same variable to two inferred `BorrowMut` parameters in one call (`both(a, a)`), or passing a read-only borrow / `const` `self` / already-borrowed place to an inferred `BorrowMut` parameter, is rejected with `LUM1064`.

## 4. Inspection (`--dump ownership` and `--dump ir`)

`lumen run <file> --dump ownership` prints deterministic explanations of every ownership decision (or `No owning parameter decisions.` if none exist):

```text
inspect(b: Buffer) -> &Buffer [inferred: read-only: never mutated or moved]
grow(b: Buffer) -> &mut Buffer [inferred: mutated via non-const method 'resize']
close(b: Buffer) -> Buffer [explicit: move annotation]
```

Direct `shared T` and `weak T` parameters are excluded from lattice inference and appear as `[reference-counted handle]` in `--dump ownership` and IR headers (or `[explicit: move annotation]` when explicitly marked `move`).

`lumen run <file> --dump ir` annotates function headers, live flags, moves, auto-borrows, drops (with exact reason), ref cells, and POD deep copies inline with `// ...`.

## 5. Non-lexical lifetimes

Borrows end at their **last use** rather than the closing `}` of their lexical block:

- A backward liveness pass (`NllLiveness`) computes which variables may still be used after each statement, propagating through `if`/`else`, `catch`, and `loop` (both loops and `catch` statements are handled conservatively by keeping variables used inside them live).
- Before checking each statement, any active borrow whose borrow variable is neither read in that statement nor live afterward is released immediately — including reborrows (`let sub = &*refR`).
- Unused dead borrows do not artificially block later reads, writes, or moves.
- Real conflicts (using the borrow in the same statement or after the conflicting mutation/move, including inside `if`/`else` and loops) are still rejected with `LUM1063` / `LUM1064`.
