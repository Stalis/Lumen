# Structs (provisional)

Status: provisional implementation decisions, not a finalized language contract.

```
const RGBColor = struct {
    r: u8
    static fn black(): RGBColor { return RGBColor{0, 0, 0} }
    fn addRed(a: u8) { self.r += a }
}
```

| Topic | Rule |
| --- | --- |
| Declaration | Top-level only: `const Name = struct { ... }`. Members (fields, `fn`, `static fn`) are newline-separated. Struct types are nominal; `const Alias = Name` aliases the same nominal type. Names may not clash with builtin types or other `const` declarations (`LUM1002`); duplicate fields/methods are `LUM1036`. |
| Fields | Scalar types (`i8..i64`, `u8..u64`, `usize`, `f32`, `f64`, `bool`, `string`), nested structs, and fixed-size arrays `[N]T` (including arrays of structs). Cyclic value layouts with infinite size, interface fields, and error union fields are `LUM1035`. |
| Literal | `T{a, b, c}` is positional: all fields, in declaration order (`LUM1032` otherwise). Values are typed like `let` initializers (literals take the field type). |
| Access | `value.field`, unknown field `LUM1030`. Instance methods also resolve bare field names after parameters and locals; these shadow fields. |
| Methods | Lowered to functions named `Type.method`. `Type.method()` calls a static method, `value.method()` an instance method (`LUM1031` unknown, `LUM1034` static/instance mix-up). `pub` is preserved but has no access effect within the current single source unit; cross-module visibility is not enforced. Expression bodies infer their return type; unannotated block bodies remain void. Cyclic inference is rejected. |
| Const | A `const` instance method cannot assign receiver fields or call a non-const method on `self`. Copies in locals are independent. Static methods and constructors cannot be const. |
| Constructors | `fn construct(...) : field(expr), ... { ... }` is called as `Type.construct(...)`. Every field must be initialized exactly once, with initializer expressions evaluated once in source order before the body, in parameter scope. The body receives mutable `self`; its resulting value is returned. No implicit field initialization. |
| Import | Only `import std:math` is supported. It introduces unqualified `sqrt`, taking one `f32` or `f64` and returning the same type; negative input yields NaN. Imports are top-level; unknown or duplicate imports are rejected. |
| `self` | Implicit mutable reference to the receiver: mutations are visible to the caller. Only in instance methods (`LUM1037`), cannot be reassigned. The receiver must be a variable, not a temporary (`LUM1033`). |
| Copying | Provisional: plain POD structs are **copied** by `let`, assignment, argument passing and return. Structs with `fn deinit()` (or containing owning fields/elements) are **move-only**. See [ownership.md](ownership.md). |
| Assignment | `place = e`, `place += e`, `-=`, `*=`, `/=` where place is a variable or a field (`LUM1033` otherwise). Compound ops follow numeric rules (e.g. `u8` overflow traps `LUM2001`). Compound assignment on structs is `LUM1035`. |
| Unsupported | Operators on structs and `print(struct)` (`LUM1035`). For JS-style multi-file modules and `pub` exports, see [modules.md](modules.md). |
| Interpreter | Struct values live in an arena with liveness tracking (`LUM2005` on use-after-free or double-free); registers hold handles. A reference-interpreter simplification, not a native memory-layout contract. |

## Interfaces (provisional)

`const Name = interface { ... }` declares a top-level, newline-separated set of bodyless instance method signatures. Signatures may start with `pub` and `const`; fields, static methods, bodies and initializer lists are not allowed. An omitted return type means `void`.

Conformance is implicit: every required method must exist as an instance method with identical parameter and return types. Parameter names and `pub` do not affect matching. A `const` requirement needs a `const` implementation; a `const` implementation also satisfies a non-const requirement. Structs may also declare explicit contracts with `implements I1, I2` (optionally after a newline); each entry must name a unique interface and is checked against the same structural conformance rules (`LUM1020` on mismatch, `LUM1008` if unknown, `LUM1002` if duplicated). Interfaces can be converted to interfaces with a subset of their methods; narrowing is not supported. The empty interface accepts numeric, `bool`, `string`, struct and interface values.

Interface calls dispatch to the concrete struct method, but only methods declared by the variable's interface can be called. A receiver must be a variable. Direct arithmetic and printing of interface values are not supported.

Interface values follow Lumen's provisional independent value-copy rules: assignment, argument passing and return copy the contained struct value. Mutating a method receiver changes that interface variable's own copy, not the original struct or another interface copy. Unlike Go's interface-copy representation, copies here do not share a boxed struct. The reference interpreter uses never-freed arenas for both struct and interface values; this does not specify native memory management.

`examples/03_structs.lumen` is the declaration; `examples/03_structs_run.lumen` appends a program using it (prints `255`, `7`, `8`).

Provisional compile-time functions and generics: see [comptime.md](comptime.md).
