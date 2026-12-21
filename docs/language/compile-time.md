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
- Pure functions, structs, fields, methods, constructors, fixed-size arrays, error unions (`try`/`catch`), `if`/`else`, and unified `for`/`while` loops all work at compile time.
- `type` is a compile-time metatype (`LUM1020` if used in runtime variables, fields, or non-comptime functions).
- Compile-time values may be `type`, integers (including `usize`), floats, `bool`, `string`, structs, arrays, and error unions.
- Anonymous `struct { ... }` (with optional `implements ...`) and `interface { ... }` expressions construct new nominal types when executed inside a `comptime fn` (via `MakeType`, capturing live comptime locals).
- Results are memoized by `(function name, evaluated arguments)`: calling `Span(i32, 4)` twice returns the exact same nominal type.
- Side effects (`print`) are rejected both statically and in the interpreter (`LUM1050`); recursion/cycles are capped (`LUM1051`).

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

- `Span<i32, 4>` in type annotations and struct literals (`Span<i32, 4>{[...]}`) desugars to the same call as `Span(i32, 4)` and shares the same cached type identity.
- Array lengths accept compile-time expressions such as `[Length]T` and `[Double(2)]i32`.
- Top-level `const` bindings evaluate compile-time values and type aliases (e.g. `const Size = 4`, `const Bytes = [4]u8`, `const IntSpan = Span(i32, 4)`).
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
  - type and array-length inference: `swap(&mut a, &mut b)`, `first(xs)` for `fn first<T: type, N: usize>(arr: [N]T): T`.
- **Monomorphization:** each unique `(function, comptime arguments)` tuple generates a cached concrete function (`swap<i32>`, `scale<3>`, `Adder.plus<10>`). Compile-time arguments specialize the generated function.
- **Ownership inference:** each monomorphized instance runs ownership inference independently, so `fn peek<T: type>(x: T): i32` auto-borrows owning structs with `deinit()` while copying POD types by value.
- **Restrictions:** `comptime` parameters are rejected on interface methods, `construct`, and `deinit` (`LUM1050`); passing a runtime variable or effectful expression where a `comptime` argument is expected fails at compile time (`LUM1001` / `LUM1050`).

## `type` metadata (provisional)

Inside `comptime` contexts, values of type `type` expose read-only metadata properties and methods (validated at semantic analysis, executed via `TypeQuery` on the shared interpreter):

- Properties: `.name` (`string`), `.isStruct`, `.isInterface`, `.isArray`, `.isInteger`, `.isFloat`, `.isBool`, `.isString`, `.isErrorUnion` (`bool`), `.fieldCount`, `.methodCount`, `.arrayLength` (`usize`).
- Methods: `.fieldName(i: usize): string`, `.fieldType(i: usize): type`, `.methodName(i: usize): string`, `.methodIsConst(i: usize): bool`, `.methodIsStatic(i: usize): bool`, `.elementType(): type`, `.payloadType(): type`.
- Queries can be chained recursively (e.g. `Span(i32, 4).fieldType(0).elementType().name`).
- Out-of-bounds indices trap with `LUM2004`; `.elementType()` on non-arrays and `.payloadType()` on non-error-unions fail with `LUM1050`.
