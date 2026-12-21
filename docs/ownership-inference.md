# Ownership inference (provisional)

Status: provisional implementation description — **Automatic by default. Explicit when needed.**

## 1. Scope

The compiler infers ownership modes for **unannotated owning (`NeedsDrop`) function parameters**.
Plain POD parameters (scalars, `bool`, `string`, POD structs, arrays of POD types) retain value-copy semantics so observable behavior is never silently changed.

Explicit annotations always win:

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
  - calls a non-`const` method on `p`,
  - borrows `p` mutably (`&mut p`, `&mut p.x`, `&mut p[i]`), or
  - passes `p` to a parameter whose mode is `BorrowMut`.
- Escalate to **`Owned`** when the body:
  - returns `p`,
  - binds or assigns `p` (`let x = p`, `x = p`),
  - places `p` into a struct literal, array literal, or error union,
  - consumes `p` with `try` or `catch`, or
  - passes `p` to a parameter whose mode is `Owned`.

Because the lattice has height 2, fixed-point propagation across call chains (including recursion) always terminates.

## 3. Call-Site Rules

For an **inferred** `Borrow` or `BorrowMut` parameter:
- Callers may pass an owning variable directly (`inspect(a)`, `grow(a, 3)`) without writing `&` or `&mut`.
- Explicit `&a` / `&mut a` remain accepted as well.
- Temporaries passed directly to an inferred borrow parameter (`inspect(make(1))`) are borrowed for the call and dropped at statement exit.
- The documented aliasing and mutability rules apply: e.g. passing the same variable to two inferred `BorrowMut` parameters in one call (`both(a, a)`) is rejected with `LUM1064`.

## 4. Inspection (`--dump ownership` and `--dump ir`)

`lumen run <file> --dump ownership` prints deterministic explanations of every ownership decision:

```text
inspect(b: Buffer) -> &Buffer [inferred: read-only: never mutated or moved]
grow(b: Buffer) -> &mut Buffer [inferred: mutated via non-const method 'resize']
close(b: Buffer) -> Buffer [explicit: move annotation]
```

`lumen run <file> --dump ir` annotates function headers, live flags, moves, auto-borrows, drops (with exact reason), ref cells, and POD deep copies inline with `// ...`.

## 5. Non-lexical lifetimes

Borrows end at their **last use** rather than the closing `}` of their lexical block:

- A backward liveness pass (`NllLiveness`) computes which variables may still be used after each statement, propagating through `if`/`else`, `catch`, and `loop` (loop bodies conservatively keep any variable used in the loop condition, step, or body live across iterations).
- Before checking each statement, any active borrow whose borrow variable is neither read in that statement nor live afterward is released immediately — including reborrows (`let sub = &*refR`).
- Unused dead borrows do not artificially block later reads, writes, or moves.
- Real conflicts (using the borrow in the same statement or after the conflicting mutation/move, including inside `if`/`else` and loops) are still rejected with `LUM1063` / `LUM1064`.
