# AGENTS.md — Lumen

## 1. Project purpose

Lumen is an experimental, statically typed, native programming language.

**Automatic by default. Explicit when needed.**

The compiler is intended to infer ownership and resource lifetimes where possible, while allowing developers to specify them explicitly. The language aims for deterministic resource management, no mandatory tracing garbage collector, structural interfaces, and first-class compile-time programming.

The compiler is implemented in C#/.NET. The implementation language must not impose a dependency on .NET in future native Lumen executables.

The project is in early development. Do not treat aspirational language features as implemented functionality or finalized semantics.

## 2. Before changing code

- Inspect the repository structure, relevant source files, project files, tests, and existing conventions before making changes. Do not assume paths or project names from this document are exact.
- Read the project overview, roadmap, relevant language specifications and architecture decision records when present. The overview may be named `lumen-project-overview.md` or located at `docs/overview.md`.
- Follow the requested task and its milestone. Keep unrelated refactoring and later milestones out of scope.
- Preserve existing user changes. Do not revert, overwrite, or reformat unrelated work.
- If behavior is not specified, distinguish implementation details from language-design decisions. For consequential ambiguities (e.g. copy versus move semantics), propose alternatives or document a provisional decision rather than silently establishing a permanent language contract.
- Prefer the smallest complete, testable vertical slice. Do not create speculative abstractions or empty projects for future functionality.

## 3. Technology and repository conventions

Current stack:

- C# / .NET — compiler and tooling.
- Superpower — tokenization and parsing.
- Spectre.Console — CLI output and diagnostics.
- xUnit — initial compiler tests.
- NuGet Central Package Management (CPM) — use the repository's actual configuration.

Respect `global.json`, project target frameworks, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, and existing naming conventions when present. Do not change SDK versions, language versions, package versions, or build settings without a task-related reason.

When CPM is enabled, declare package versions in `Directory.Packages.props` using `PackageVersion`, and dependencies in the relevant `.csproj` using versionless `PackageReference`. Do not introduce duplicate references. Use existing packages before proposing new dependencies. Additional CLI frameworks, snapshot libraries, graph libraries and LLVM bindings are optional, not required dependencies.

Prefer idiomatic C#, explicit domain types, nullable annotations according to project settings, and immutable representations where they simplify reasoning. Records and readonly record structs are appropriate for AST nodes and identifiers, but do not impose them where the existing design is more suitable. Avoid unnecessary interfaces, reflection, dependency injection containers and premature performance optimizations.

Keep compiler logic independent from terminal presentation. Compiler libraries should return structured results and diagnostics; CLI code renders them with Spectre.Console. Escape untrusted source text before using Spectre markup.

## 4. Compiler architecture

Target pipeline (not all stages exist yet):

```text
Source → Tokenizer → Parser → AST
       → Semantic analysis → Typed HIR
       → MIR / CFG → Ownership analysis → Memory lowering
       → Lowered IR → IR interpreter / Native backend
```

Maintain the following boundaries as components are introduced:

| Stage | Responsibility |
| --- | --- |
| Tokenizer | Recognize lexemes, classify tokens, preserve source positions. |
| Parser | Construct syntax trees, handle precedence and associativity, report syntax errors. |
| Semantic analysis | Resolve names, scopes and symbols; check and infer types. |
| HIR | Represent resolved, typed high-level program semantics. |
| MIR / CFG | Express operations, temporary values and control flow explicitly. |
| Ownership analysis | Infer and validate ownership, moves, borrows and lifetimes. |
| Memory lowering | Make resource operations explicit in the lowered representation. |
| Interpreter | Execute program semantics; eventually validate the Lumen memory model. |
| Native backend | Translate resolved IR into native code without redefining ownership or type semantics. |
| CLI | Load inputs, invoke compiler stages, display results and diagnostics. |

Use Superpower's existing token and span types within the syntax layer while they meet its needs. Do not introduce duplicate token abstractions without a concrete reason. Avoid leaking parser-specific implementation details into semantic analysis and code generation as these layers develop.

Keep compiler passes independently testable. Make intermediate representations inspectable through deterministic textual output when needed. Do not optimize by changing observable language semantics.

## 5. Current milestone: language core

The initial vertical slice targets the following program:

```text
let a = 10
let b = 20
let result = a + b * 2

print(result)
```

Expected output: `50`.

The tokenizer is under development. Keyword-prefix handling was reported as a failing test; a dictionary-based classification approach was discussed. Verify the current implementation and test results before treating that issue as resolved or outstanding.

For this milestone:

- Read a complete identifier before classifying it against the keyword dictionary. Keyword matching must be exact and case-sensitive. `let` is a keyword; `letter`, `let2`, and `let_value` are identifiers.
- Keep `print` an ordinary identifier at the lexical level.
- Preserve newline tokens while the newline-based statement grammar requires them. Handle LF and CRLF deliberately and retain useful source positions.
- Recognize numeric literals without deciding their final semantic type in the lexer. Parse unary minus separately from integer literals.
- Implement expression precedence in the parser, not the tokenizer. Test parentheses and associativity.
- Build a minimal AST, local variable execution and a built-in `print` sufficient for the first end-to-end test. A simple AST interpreter is acceptable initially; a bytecode VM is not necessary.
- Support token/AST inspection and actionable diagnostics as CLI features are added. Do not assume proposed commands such as `lumen run` or `lumen dump tokens` already exist.

Do not implement the complete type system, ownership inference, LLVM integration, or a full runtime as part of this milestone unless explicitly requested.

## 6. Language design constraints

These are project-level design goals; detailed semantics must be established in specifications before they are relied upon.

- **Memory:** distinguish ownership, lifetime, allocation and access permissions. Unique ownership does not imply heap allocation; borrowing does not imply immutability.
- **Ownership:** establish explicit ownership semantics before inference. Consider value, unique, borrowed, shared, weak and unsafe modes. Their spelling and exact behavior are not finalized. `auto` is a compile-time concept, not a runtime representation.
- **Resource safety:** never silently weaken a strong reference, change copying into an observable move, or introduce reference counting merely to hide an analysis failure. Preserve specified destruction order and aliasing semantics. Reject ambiguous or unsafe cases when required by the specified rules.
- **Cycles:** reference counting alone cannot reclaim arbitrary cycles. Do not claim leak freedom or silently add a tracing GC to solve them.
- **Types:** retain the direction of static typing, postfix annotations, type inference, structural interfaces and const methods. Do not conflate compile-time structural dispatch with runtime polymorphism.
- **Comptime:** the long-term goal is execution of Lumen code during compilation, including inspection and generation of types through type metadata. Generics should build on that model where practical. Type identity, effects, mutation phases and specialization rules remain design questions.
- **Native code:** a C11 backend is the proposed first native target; LLVM is a later option. The interpreter's .NET GC must not define or conceal the observable memory semantics of Lumen programs.

Do not invent new syntax or language-wide semantics merely to simplify an implementation. If a task requires a new rule, specify the smallest relevant rule, its expected behavior, and tests. Keep accepted specifications and implementation aligned.

## 7. Build and test

Run commands from the repository root when a solution or an unambiguous project is present:

```sh
dotnet restore
dotnet build --no-restore
dotnet test --no-build
```

If necessary, specify the actual solution or project path. Use the repository's documented commands in preference to these examples. Do not assume the above commands were validated against the current repository.

For each change, run the relevant tests; run the broader suite when practical. Add a regression test for every fixed compiler bug. Prefer behavior-based assertions over assertions coupled to private implementation details. Do not remove, weaken, skip, or rewrite existing tests merely to make a build pass.

Tests to introduce as each stage becomes available:

| Area | Coverage |
| --- | --- |
| Lexer | Token kinds and values, exact keywords, prefix collisions, source positions, LF/CRLF, invalid input. |
| Parser | AST structure, precedence, associativity, malformed input, complete input consumption. |
| Semantics | Unknown names, scope rules, invalid operations and incompatible types. |
| IR | Stable dumps, valid control flow and independent pass tests. |
| Ownership | Moves, use-after-move, dangling borrows, destructor order, branch and loop behavior. |
| Interpreter | Expected program output and, when implemented, logical allocation and lifetime validation. |
| Native backend | Compare defined observable behavior with the reference interpreter. |

Prefer deterministic tests without network access, machine-specific absolute paths, or dependence on execution order. Use existing test conventions and fixture directories. Snapshot updates must be reviewed as semantic changes, not blindly accepted. Property-based tests and fuzzing are valuable when relevant but not mandatory infrastructure for the first milestone.

## 8. Diagnostics and error handling

- Treat invalid user source as an expected compiler outcome, not an internal compiler crash.
- Include a meaningful error message and source location when available. Preserve spans through transformations where practical.
- Distinguish lexical, syntax, semantic and internal compiler errors. Do not fabricate positions when no location is available.
- Follow existing diagnostic codes and error conventions. Do not catch all exceptions or suppress failures indiscriminately.
- CLI failures should use a nonzero exit code. Keep output and ordering deterministic where practical.

## 9. Documentation and scope control

Keep the overview as the project vision, the roadmap as the sequencing of work, and accepted specifications as the contract for language behavior. Update relevant documentation when a task changes that contract, the public CLI, or build instructions. Record consequential design decisions in the existing decision-log format if present; do not create an elaborate documentation system prematurely.

The proposed progression is infrastructure → language core → semantic analysis → IR → explicit ownership → inferred ownership → native compilation → advanced types and comptime → standard library and tooling. The roadmap is not a request to implement future milestones proactively.

Create a commit after completing each self-contained, independently reviewable stage of work. A stage is complete when its changes are coherent, relevant documentation is updated, and all required checks have passed. If a required check fails or cannot be run, do not commit the stage automatically; report the reason. Include only changes belonging to that stage, and do not include pre-existing user changes without explicit permission. Explicit user instructions about committing take precedence.

Do not push changes, create releases, install global tools, or make unrelated repository-wide changes unless requested. Never include secrets, machine-local configuration or generated build outputs in source changes.

## 10. Definition of done for agent tasks

A task is complete when:

- The requested behavior is implemented within the agreed scope.
- Relevant positive and negative tests are added or updated where appropriate.
- Build and test results are reported accurately; unrun or failing checks are explicitly identified.
- Source changes respect compiler layer boundaries and existing project conventions.
- Relevant documentation reflects new decisions and known limitations.

In the final report, summarize the change, important files, validation commands and outcomes, and any unresolved assumptions or design decisions. Do not claim that functionality is implemented, tested, safe, or production-ready without evidence.
