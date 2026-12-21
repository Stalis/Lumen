# Structs (provisional)

Status: provisional implementation decisions, not a finalized language contract.

```
const RGBColor = struct {
    r: u8
    g: u8
    b: u8
    static fn black(): RGBColor { return RGBColor{0, 0, 0} }
    fn addRed(a: u8) { self.r += a }
}
```

| Topic | Rule |
| --- | --- |
| Declaration | Top-level only: `const Name = struct { ... }` (anonymous `struct { ... }` expressions are also allowed in comptime contexts, and generic `const Name = struct<...> { ... }` desugars to `comptime fn Name(...): type`). Members (fields, `fn`, `static fn`, with optional method modifiers in strict order `pub` → `const` → `static` → `fn`) are newline-separated. Struct types are nominal; `const Alias = Name` aliases the same nominal type. Names may not clash with builtin types or other `const` declarations (`LUM1002`), or reserved built-in names `print`/`assert`/`error` (`LUM1006`); duplicate fields/methods are `LUM1036`. |
| Fields | Scalar types (`i8..i64`, `u8..u64`, `usize`, `f32`, `f64`, `bool`, `string`), nested structs, fixed-size arrays `[N]T` (including arrays of structs), and `shared T` / `weak T` handles (which break cyclic value layouts). Cyclic value layouts with infinite size, interface fields, error union fields, and borrow fields (`&T`, `&mut T`) are `LUM1035`; `type` fields are `LUM1020`. |
| Literal | `T{a, b, c}` is positional: all fields, in declaration order (`LUM1032` otherwise). Module-qualified (`Mod.T{...}`) and generic (`T<...>{...}`, `T(...){...}`) forms are supported. Values are typed like `let` initializers (literals take the field type). |
| Access | `value.field` (with auto-deref through `&T`, `&mut T`, and `shared T`), unknown field `LUM1030`. Instance methods also resolve bare field names after parameters and locals; these shadow fields. |
| Methods | Lowered to functions named `Type.method`. `Type.method()` calls a static method, `value.method()` an instance method (`LUM1031` unknown, `LUM1034` static/instance mix-up, `LUM1060` for direct `deinit()` calls). Methods (except `construct` and `deinit`) support `comptime` / `<...>` generic parameters. `pub` on struct methods is parsed and stored but currently not enforced. Top-level exports and cross-module visibility are described in [modules](modules.md). Expression bodies infer their return type; unannotated block bodies remain void. Cyclic inference is rejected (`LUM1042`). |
| Const | A `const` instance method cannot assign receiver fields, call a non-const method on `self` (`LUM1041`), or take `&mut` of `self` or its fields/elements (`LUM1064`). Copies in locals are independent. Static methods and constructors cannot be `const` (`LUM1041`), and `deinit` cannot be `const` (`LUM1060`). |
| Constructors | `fn construct(...) : field(expr), ... { ... }` is called as `Type.construct(...)` (calling `instance.construct(...)` is `LUM1034`). It must be a non-static, non-const block method (`LUM1041` if `const`) with no return annotation, no `=>` body, no explicit `return` statements (`LUM1043`), no parameter named `self` (`LUM1002`), and no `comptime` parameters (`LUM1050`). The parser requires at least one initializer; every field must be initialized exactly once (`LUM1043` if missing, `LUM1036` if duplicated, `LUM1030` if unknown), with initializer expressions evaluated once in source order before the body, in parameter scope. The body receives mutable `self`; its resulting value is returned. No implicit field initialization. |
| Import | See [modules](modules.md) for file imports and `import std:math`. |
| `self` | Implicit mutable reference to the receiver: mutations are visible to the caller. Only in instance methods (`LUM1037`), cannot be reassigned or moved out of (`LUM1062`). The receiver must be an addressable place (variable, field, array element), borrow, or `shared` value; `const` methods also accept struct literal temporaries (`LUM1033` otherwise). |
| Copying | Provisional: plain POD structs are **copied** by `let`, assignment, argument passing and return. Structs with `fn deinit()` (or containing `NeedsDrop` fields/elements, including `shared`/`weak`) are **move-only**. See [ownership.md](ownership.md). |
| Assignment | `place = e`, `place += e`, `-=`, `*=`, `/=` where place is a variable, field, array element, or dereference (`LUM1033` otherwise). Compound ops follow numeric rules (e.g. `u8` overflow traps `LUM2001`). Compound assignment on structs or interfaces is `LUM1035`, and on other non-numeric types is `LUM1020`. |
| Unsupported | Operators on structs (`LUM1035`). `print` rejects structs, interfaces, borrows, and `shared`/`weak` handles (`LUM1035`), as well as arrays and error unions with struct/interface/array payloads (`LUM1020`). For JS-style multi-file modules and `pub` exports, see [modules.md](modules.md). |
| Interpreter | Struct values live in an arena with liveness tracking (`LUM2005` on use-after-free or double-free); registers hold handles. A reference-interpreter simplification, not a native memory-layout contract. |

## Interfaces (provisional)

`const Name = interface { ... }` declares a top-level, newline-separated set of bodyless instance method signatures (generic `const Name = interface<...> { ... }` and comptime anonymous `interface { ... }` expressions are also supported). Signatures may start with `pub` and `const` (`pub` is not enforced); fields, static methods, bodies, initializer lists, and `comptime` parameters (`LUM1050`) are not allowed. Duplicate methods report `LUM1036`, duplicate parameter names `LUM1002`, and non-top-level declarations `LUM1012`. An omitted return type means `void`.

Conformance is implicit: every required method must exist as an instance method with identical parameter and return types. Parameter names and `pub` do not affect matching. A `const` requirement needs a `const` implementation; a `const` implementation also satisfies a non-const requirement. Structs may also declare explicit contracts with `implements I1, I2` (optionally after a newline), including parameterized interfaces such as `implements Producer<string>` or `implements Producer(string)`; each entry must name a unique interface and is checked against the same structural conformance rules (`LUM1020` on mismatch, `LUM1008` if unknown, `LUM1002` if duplicated). Interfaces can be converted to interfaces with a subset of their methods; narrowing is not supported. Types that need drop (including `shared`/`weak`) and borrows cannot be placed into any interface (`LUM1035`). The empty interface accepts numeric, `bool`, `string`, POD struct, and interface values (arrays and error unions are rejected with `LUM1020`).

Interface calls dispatch to the concrete struct method, but only methods declared by the variable's interface can be called. A receiver must be a variable (`LUM1033`). Direct arithmetic and printing of interface values are not supported.

Interface values follow Lumen's provisional independent value-copy rules: assignment, argument passing and return copy the contained struct value. Mutating a method receiver changes that interface variable's own copy, not the original struct or another interface copy. Unlike Go's interface-copy representation, copies here do not share a boxed struct. The reference interpreter retains arena entries for the lifetime of its runtime while tracking whether values are logically alive; this does not specify native memory management.

`examples/03_structs.lumen` is the declaration; `examples/03_structs_run.lumen` includes a non-`pub` copy with a program using it (prints `255`, `7`, `8`).

Provisional compile-time functions and generics: see [compile-time.md](compile-time.md).
