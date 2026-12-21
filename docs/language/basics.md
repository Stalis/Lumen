# Language basics

This guide describes the current interpreter's supported examples. Lumen is an
early prototype; the behavior described here is provisional. The experimental
[native backend](../compiler/native-backend.md) supports a smaller subset.

## Variables and expressions

```lumen
let a = 10
let b = 20
let result = a + b * 2
print(result)
```

Multiplication has higher precedence than addition, so this prints `50`. Local
variables may have type annotations, as in `let value: i32 = 10`. See
[types and control flow](types-and-control-flow.md) for literal typing,
arithmetic errors, error unions, arrays, and loops.

## Functions

```lumen
fn calculate(a: i32, b: i32): i32 {
    return a + b * 2
}

print(calculate(10, 20))
```

This example also prints `50`. The repository contains runnable examples of
[functions](../../examples/02_functions.lumen),
[structs](../../examples/03_structs_run.lumen), and other language features.

## Running examples

From the repository root, after building the compiler:

```sh
dotnet run --project src/Lumen.Compiler.CLI --no-build -- run examples/01_basics.lumen
dotnet run --project src/Lumen.Compiler.CLI --no-build -- test examples
```

The first command runs a program; the second runs the companion language tests.
