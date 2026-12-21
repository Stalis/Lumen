# Lumen — Project Overview

> **Automatic by default. Explicit when needed.**

| Parameter | Value |
| --- | --- |
| Project | Lumen |
| Type | Native statically typed programming language |
| Status | Early compiler prototype |
| Document version | 0.1 (draft) |
| Compiler implementation language | C# / .NET |

This document describes the project vision, core language principles, and intended compiler architecture. It is a conceptual overview, not a normative specification: syntax and individual semantic decisions may change. Development work is tracked in [GitHub Issues](https://github.com/Stalis/Lumen/issues).

## 1. Vision

Lumen is a general-purpose language focused on native development, automatic resource management, static typing, and full-featured compile-time programming.

The core idea is to shift much of the memory-management decision-making onto the compiler without taking away the developer's ability to explicitly control ownership, borrowing, object placement, and allocation.

Lumen aims to combine the conceptual simplicity of Go, the deterministic resource management of C++, the ownership safety of Rust, and Zig-style compile-time programming. These languages are sources of individual ideas, not targets for syntactic or binary compatibility.

### Goals

- Automatic memory and resource management in everyday code.
- No mandatory tracing GC or heavy managed runtime in compiled programs.
- The ability to explicitly specify ownership semantics and access low-level memory mechanisms.
- Static typing with type inference and structural interfaces.
- Using Lumen itself for computation, reflection, and type generation at compile time.
- Predictable semantics, readable syntax, and diagnosable compiler decisions.

### Non-goals (for now)

- A complete standard library, package manager, and custom IDE.
- Competing with industrial compilers on compilation speed and optimization.
- Self-hosting, a custom machine backend, or a general-purpose runtime VM.
- Automatically reclaiming arbitrary cyclic graphs without any restrictions.

## 2. Language Model

### 2.1. Syntax and Typing

The language aims for compact syntax with postfix type annotations, type inference for local variables, and no required semicolons in simple cases.

```text
let a = 10
let b = 20
let result = a + b * 2

print(result)
```

Example of target function syntax:

```text
fn multiply(a: i32, b: i32): i32 {
    return a * b
}

fn main() {
    print(multiply(10, 20))
}
```

The first snippet runs in the prototype. User-defined functions are also supported; see the [examples](../examples) and the documents linked below for the supported subsets and limitations.

### 2.2. Type System

Lumen targets a static type system with the following features:

- Primitive types with well-defined representation characteristics.
- User-defined struct types, methods, and type composition.
- Type inference wherever the compiler can unambiguously determine an expression's type.
- Structural interfaces (compile-time duck typing): conformance is determined by the presence of required operations and their contracts, rather than a mandatory declaration of interface implementation.
- `const` methods that restrict mutation of the receiver and state reachable through it; the exact rules for transitivity and aliasing are still to be defined.
- Type parameterization by compile-time values, including types themselves.

Dynamic polymorphism is not ruled out, but its representation, need for dispatch tables, and call overhead should be designed separately from static structural polymorphism.

### 2.3. Compile-Time Programming

Compile-time programming is one of Lumen's fundamental capabilities, not just a constant-evaluation mechanism.

In the target model, compile-time code is written in Lumen itself. A value of type `type` represents type metadata available for inspection and for constructing new types. Over time, the compile-time API will allow working with fields, methods, signatures, constraints, and other type characteristics.

Generics are viewed as high-level syntax for parameterization and specialization that should build on the shared compile-time model rather than a completely separate language mechanism.

Illustration of the intended syntax direction (not a finalized grammar):

```text
type Span<T: type, Length: i32> struct {
    arr: [Length]T
}
```

For reproducible builds, rules must be defined for permitted compile-time effects, identity of generated types, specialization, and result caching. Mutating metadata of already-declared types requires separate restrictions and compilation-phase rules.

## 3. Memory and Resource Management

### 3.1. Principle: Automatic by Default, Explicit When Needed

The foundational model relies on RAII, ownership, and deterministic resource release. The compiler should infer valid ownership semantics, while allowing the developer to specify them explicitly.

| Mode | Purpose |
| --- | --- |
| Inferred / auto | Compile-time ownership inference; not a separate runtime representation |
| Value | Value semantics with copying or moving according to the type's rules |
| Unique | Single owner of a resource |
| Borrowed | Non-owning access with lifetime checking |
| Shared | Shared ownership, potentially via reference counting |
| Weak | Non-owning weak reference with object-liveness checking |
| Unsafe / raw | Explicit low-level pointers and memory operations |

The mode names and their syntax are working labels. They do not necessarily have to become language keywords.

### 3.2. Orthogonal Aspects of the Memory Model

| Aspect | Question |
| --- | --- |
| Ownership | Who is responsible for destroying the resource? |
| Lifetime | How long does a value or reference remain valid? |
| Allocation | Where and by which allocator is the data placed? |
| Access | Who can read or mutate the data? |

For example, unique ownership does not necessarily require heap allocation, and borrowing does not by itself imply immutability.

### 3.3. Automatic Ownership Inference

The compiler should be able to analyze value lifetimes, ownership transfers, borrows, references escaping their scope, and shared object usage.

Planned mechanisms: control-flow analysis, data-flow analysis, liveness analysis, escape analysis, interprocedural analysis, and memory lowering.

The goal is to stick to values, moves, and borrows whenever possible, falling back to runtime reference counting where shared ownership is part of the program's contract.

Important constraint: inference and optimization must not arbitrarily change observable semantics. For example, the compiler must not silently turn a strong reference into a weak one, turn an expected copy into a move, or alter the order of observable destructors. If no safe solution can be inferred, requesting an explicit annotation or emitting a compile error is acceptable.

### 3.4. Minimal Runtime

The absence of a mandatory tracing GC does not mean the complete absence of runtime code. When needed, a native program can use allocators, reference counting, error handling, and platform functions.

Reference counting has overhead and, without additional mechanisms, cannot reclaim cyclic graphs. The strategy for handling cycles is an open question; possibilities include weak references, region-based ownership, and restrictions in safe code.

A long-term goal is to provide sufficient low-level primitives so that even an optional garbage collector can be implemented as a library in Lumen itself.

## 4. Compiler Architecture

The compiler's implementation language does not dictate the dependencies of generated code. A compiler written in C# can produce native programs that do not require .NET.

```mermaid
flowchart TD
    Source[Source code] --> Lexer[Tokenizer]
    Lexer --> Parser[Parser]
    Parser --> AST[AST]
    AST --> Semantics[Semantic analysis / type checking]
    Semantics --> HIR[Typed HIR]
    HIR --> MIR[MIR / CFG]
    MIR --> Ownership[Ownership analysis]
    Ownership --> Lowering[Memory lowering]
    Lowering --> IR[Lowered IR]
    IR --> Interpreter[IR interpreter]
    IR --> C[Experimental C++23 backend]
    C --> Native[C++ compiler → native binary]
    IR -. future .-> LLVM[LLVM backend]
    HIR -. compile-time evaluation .-> CT[Compile-time interpreter / type API]
    CT -. specialization / type generation .-> HIR
```

This is the target architecture. Compile-time evaluation may run through the shared IR, and interaction with the type checker will require clarifying compilation phases and dependencies.

| Component | Responsibility |
| --- | --- |
| Tokenizer | Producing tokens with source-text positions |
| Parser | Building the AST, syntax errors, operator precedence |
| Semantic analysis | Name resolution, symbols, types, contract checking |
| HIR | Typed high-level program representation |
| MIR / CFG | Operations, temporaries, and control-flow graph |
| Ownership analysis | Inferring and checking ownership, borrows, and lifetimes |
| Memory lowering | Explicit `move`, `drop`, `retain`, `release`, and related operations |
| IR interpreter | Reference execution, memory-model diagnostics, basis for compile-time execution |
| Native backend | Generating executable code from already-resolved IR |

The backend must not re-decide ownership semantics. The first native backend emits a small C++23 subset; LLVM is considered a later stage rather than a required initial dependency. See [the native backend guide](compiler/native-backend.md) for implemented operations and limitations.

## 5. Technology Stack

| Technology | Purpose | Status |
| --- | --- | --- |
| C# / .NET | Core compiler and interpreter | In use |
| Superpower | Tokenization and parsing | In use |
| Spectre.Console | CLI output and diagnostics | Integrated |
| NuGet CPM | Centralized package version management | In use |
| xUnit | Compiler tests | In use |
| System.CommandLine | CLI commands | In use |
| Custom IR and interpreter | Execution and semantics verification | In use |
| C++23 | First native backend | Experimental `i32`-only slice |
| LLVM / LLVMSharp | Alternative backend | Future |

## 6. Current implementation

The compiler parses and analyzes programs, lowers them to IR, and executes them with an interpreter. It includes experimental functions, fixed-size arrays, error unions, structs, interfaces, ownership analysis (including borrows and `shared`/`weak` reference counting), compile-time evaluation, generics, modules, and language-level tests (`lumen test`). These features have limitations described in the linked documents; they do not implement the complete target model above. The C++ backend supports a smaller subset, documented in [the native backend guide](compiler/native-backend.md). Types, control flow, and errors are described in [types and control flow](language/types-and-control-flow.md).

See the [README](../README.md) for commands and [GitHub Issues](https://github.com/Stalis/Lumen/issues) for current development work.

## 7. Engineering Principles

These are goals for development, not a list of capabilities already implemented.

- **Vertical slices:** each stage results in a working subset of the language.
- **Specification first:** define the semantics of a complex mechanism before automating its inference.
- **Explicit before implicit:** implement explicit ownership correctly before inferring it.
- **Inspectable compiler:** be able to dump tokens, AST, HIR, MIR, CFG, and explanations of ownership decisions.
- **Testable passes:** independent tests for compiler stages and stable textual representations for snapshot tests.
- **Reference execution:** evolve the IR interpreter to model Lumen memory independently of the .NET GC and detect double-free, use-after-free, and leaks.
- **Differential testing:** once a native backend exists, compare its results with the reference interpreter.
- **Minimal infrastructure:** add new libraries, projects, and layers of abstraction only when genuinely needed.

## 8. Open Architectural Questions

| Question | What needs to be defined |
| --- | --- |
| Value and reference semantics | Copying, moving, object identity, observability of aliasing |
| Ownership inference | Inference rules, ambiguities, module boundaries, stability of public contracts |
| Resource destruction | Timing and order of destructor calls, early returns, and error handling |
| Shared / weak | Cyclic references, reference-counter atomicity, weak-reference availability |
| Mutability | Rules for mutable borrows, const methods, and transitive immutability |
| Structural interfaces | Static specialization, dynamic dispatch, and signature compatibility |
| Compile-time type API | Phases, type identity, caching, metadata mutation, permitted effects |
| Syntax | Statement separators, type declarations, errors, and exact ownership annotations |
| Native backend | ABI, type layout, FFI, allocators, target platforms |

These questions do not block the initial lexer/parser. However, the first five must be worked out before declaring Lumen's memory model safe and predictable.

## 9. Project documentation

See [the documentation index](README.md), [language basics](language/basics.md), [ownership](language/ownership.md), [ownership inference](language/ownership-inference.md), [compile-time programming](language/compile-time.md), [structs and interfaces](language/structs-and-interfaces.md), [modules](language/modules.md), [testing](language/testing.md), and [compiler architecture](compiler/architecture.md) for the current prototype and its limits. The [CI and release guide](development/ci-release.md) describes repository automation.
