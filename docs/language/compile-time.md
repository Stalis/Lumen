# Compile-time evaluation and generics (provisional)

Status: provisional implementation decisions, not a finalized language contract.

## `comptime fn` and `type`

`comptime fn` defines a pure function evaluated during semantic analysis:

```lumen
comptime fn Double(n: usize): usize {
    return n * 2
}

comptime fn MyType(T: type): type {
    return interface {
        const fn foo(): T
    }
}
```

- `comptime fn` and compile-time `const` expressions execute on the **same IR lowerer and reference interpreter** (`IrComptimeExecutor`) as runtime code — no separate AST evaluator is maintained.
- Pure functions, structs, fields, methods, constructors, fixed-size arrays, error unions (`try`/`catch`), `if`/`else`, unified `for`/`while` loops, and `sqrt` (`import std:math`) all work at compile time. Note: top-level `const` initializers, array lengths, and comptime argument thunks do not currently instantiate generic runtime functions/methods.
- `type` is a compile-time metatype (`LUM1020` if used in runtime variables, fields, or non-comptime functions).
- Compile-time values (`ComptimeValue`) may be `type`, integers (including `usize`), floats, `bool`, `string`, structs, arrays, and error unions. Interfaces, borrows (`&T`/`&mut T`), `shared`, and `weak` are not supported as comptime values.
- Anonymous `struct { ... }` (with optional `implements ...`) and `interface { ... }` expressions construct new nominal types when executed in comptime contexts such as `comptime fn` or `const` initializers (via `MakeType`, capturing live comptime locals except `error`, `void`, and `interface`). Parameterized `struct<...>`/`interface<...>` expressions are only allowed in `const Name = ...` declarations (`LUM1050` otherwise).
- Results are memoized by `(function name, evaluated arguments)`: calling `Span(i32, 4)` twice returns the exact same nominal type. (Note: the cache key formats numeric values without their width/signedness suffix.)
- Side effects (`print`), `assert`, and test-only built-ins (`check*`/`require*`) are rejected at compile time (`LUM1050`). Recursion and cycles are capped (`MaxCallDepth = 1000`, `MaxComptimeSteps = 1_000_000` IR instructions; cyclic `const` declarations and host-level recursive `comptime fn` evaluation also report `LUM1051`).

## Generics as syntactic sugar

Generic declarations desugar directly to `comptime fn` returning `type`:

```lumen
const Span = struct<T: type, Length: usize> { ... }
// desugars to:
comptime fn Span(T: type, Length: usize): type { return struct { ... } }
```

```lumen
const Producer = interface<T: type> { ... }
// desugars to:
comptime fn Producer(T: type): type { return interface { ... } }
```

- `Span<i32, 4>` in type annotations, struct literals (`Span<i32, 4>{[...]}`), `implements` clauses (`implements Producer<string>`), nested angle brackets (`Box<Span<i32, 4>>`), and module-qualified names (`Mod.Span<i32, 4>`) desugars to the same call as `Span(i32, 4)` and shares the same cached type identity. Plain `const X<T: type> = 42` is a syntax error (`LUM0002`).
- Array lengths parse at `Additive` precedence and accept compile-time integer expressions such as `[Length]T` and `[Double(2)]i32` (`LUM1020` if non-integer, `LUM1005` if negative or `> int.MaxValue`). Interfaces and error unions are rejected as array elements (`LUM1035`).
- Top-level `const` bindings evaluate compile-time values and type aliases (e.g. `const Size = 4`, `const Bytes = [4]u8`, `const IntSpan = Span(i32, 4)`). `const` declarations are top-level only (`LUM1012` for types, `LUM1050` for values).
- Generic `const` declarations have their parameter lists validated even without an instantiation site; generated methods are type-checked upon instantiation.

## `comptime` parameters & generic functions/methods

Functions and struct methods accept `comptime name: Type` parameters, and `<...>` parameter lists desugar directly to leading `comptime` parameters:

```lumen
fn swap<T: type>(a: &mut T, b: &mut T) {
    let tmp = *a
    *a = *b
    *b = tmp
}
// desugars to:
// fn swap(comptime T: type, a: &mut T, b: &mut T) { ... }

fn scale(x: i32, comptime factor: i32): i32 => x * factor
```

- **Calling forms:**
  - explicit positional: `swap(i32, &mut a, &mut b)`, `scale(7, 3)`;
  - angle-bracket sugar: `swap<i32>(&mut a, &mut b)`, `adder.plus<10>(5)`, `Adder.pick<i32>(1, 9)`;
  - type and array-length inference: `swap(&mut a, &mut b)`, `first(xs)` for `fn first<T: type, N: usize>(arr: [N]T): T`. Inference is all-or-nothing (triggers only when all `comptime` arguments are omitted) and matches `T`, `&T`/`&mut T`, `shared T`/`weak T`, and `[N]T` with a bare identifier `N` (not error unions, call types, or compound length expressions; conflicting inferred values report `LUM1020`, non-inferable params `LUM1004`).
- **Monomorphization:** each unique `(function, comptime arguments)` tuple generates a cached concrete function (`swap<i32>`, `scale<3>`, `Adder.plus<10>`). Compile-time arguments specialize the generated function.
- **Ownership inference:** each monomorphized instance runs ownership inference independently, so `fn peek<T: type>(x: T): i32` auto-borrows owning structs with `deinit()` while copying POD types by value.
- **Restrictions:** `comptime` parameters are rejected on interface methods, `construct`, and `deinit` (`LUM1050`); passing a runtime variable or effectful expression where a `comptime` argument is expected fails at compile time (`LUM1001` / `LUM1050`).

## `type` metadata (provisional)

Inside `comptime` contexts, values of type `type` expose read-only metadata properties and methods (validated at semantic analysis, executed via `TypeQuery` on the shared interpreter):

- Properties: `.name` (`string`), `.isStruct`, `.isInterface`, `.isArray`, `.isInteger`, `.isFloat`, `.isBool`, `.isString`, `.isErrorUnion` (`bool`), `.fieldCount`, `.methodCount`, `.arrayLength` (`usize`; returns `0` for non-matching type kinds).
- Methods: `.fieldName(i: usize): string`, `.fieldType(i: usize): type`, `.methodName(i: usize): string`, `.methodIsConst(i: usize): bool`, `.methodIsStatic(i: usize): bool`, `.elementType(): type`, `.payloadType(): type`.
- Queries can be chained recursively (e.g. `Span(i32, 4).fieldType(0).elementType().name`).
- If a struct defines a static method with the same name as a metadata method, the struct's static method takes precedence.
- Out-of-bounds indices trap with `LUM2004`; `.elementType()` on non-arrays, `.payloadType()` on non-error-unions, and metadata access outside `comptime` fail with `LUM1050`. Unknown properties report `LUM1030`, unknown methods `LUM1031`, wrong argument counts `LUM1004`, and wrong argument types `LUM1020`.
