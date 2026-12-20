using Lumen.Parser.Parsing;
using Lumen.Semantics;

namespace Lumen.VM.Tests;

public class OwnershipInferenceTests
{
    [Fact]
    public void InfersBorrowBorrowMutAndOwnedTransitivelyWithoutAnnotations()
    {
        const string source = """
            const Res = struct {
                id: i32
                const fn get(): i32 {
                    return self.id
                }
                fn set(v: i32) {
                    self.id = v
                }
                fn deinit() {
                    print(self.id)
                }
            }

            const Box = struct {
                item: Res
            }

            fn inspect(r: Res): i32 {
                return r.id + r.get()
            }

            fn rename(r: Res, next: i32) {
                r.set(next)
            }

            fn forwardMut(r: Res, next: i32) {
                rename(r, next)
            }

            fn wrap(r: Res): Box {
                return Box{r}
            }

            fn close(move r: Res) {
                print(1000 + r.id)
            }

            fn make(id: i32): Res {
                return Res{id}
            }

            let a = Res{5}
            print(inspect(a))
            print(inspect(a))
            forwardMut(a, 9)
            print(inspect(a))
            print(inspect(make(3)))
            let b = wrap(a)
            print(b.item.get())
            let c = Res{7}
            close(c)
            """;

        var parsed = LumenParser.ParseProgram(source);
        Assert.True(parsed.Succeeded);
        var analyzed = SemanticAnalyzer.Analyze(parsed.Program!, IrComptimeExecutor.Instance);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));

        var dump = OwnershipPrinter.Print(analyzed.Program!.OwnershipDecisions!);
        Assert.Contains("inspect(r: Res) -> &Res [inferred:", dump);
        Assert.Contains("rename(r: Res) -> &mut Res [inferred:", dump);
        Assert.Contains("forwardMut(r: Res) -> &mut Res [inferred:", dump);
        Assert.Contains("wrap(r: Res) -> Res [inferred:", dump);
        Assert.Contains("close(r: Res) -> Res [explicit: move annotation]", dump);

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("10\n10\n18\n6\n3\n9\n1007\n7\n9\n", output);
    }

    [Fact]
    public void KeepsPodParametersByValueAndChecksInferredAliasing()
    {
        const string podCopy = """
            const Point = struct {
                x: i32
            }

            fn bump(p: Point) {
                p.x += 10
            }

            let p = Point{1}
            bump(p)
            print(p.x)
            """;

        var (output, diagnostics) = Pipeline.Run(podCopy);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n", output);

        const string conflictingInferredMut = """
            const Res = struct {
                id: i32
                fn set(v: i32) {
                    self.id = v
                }
                fn deinit() {}
            }

            fn both(a: Res, b: Res) {
                a.set(1)
                b.set(2)
            }

            let r = Res{0}
            both(r, r)
            """;

        Assert.Contains(
            Pipeline.LowerResult(conflictingInferredMut).Diagnostics,
            d => d.Code == SemanticAnalyzer.BorrowViolation);
    }

    [Fact]
    public void InfersOwnershipAcrossRecursiveFunctionsAndComptime()
    {
        const string source = """
            const Counter = struct {
                n: i32
                fn inc() {
                    self.n += 1
                }
                fn deinit() {}
            }

            fn tick(c: Counter, steps: i32) {
                if (steps <= 0) {
                    return
                }
                c.inc()
                tick(c, steps - 1)
            }

            comptime fn RunComptime(): i32 {
                let c = Counter{0}
                tick(c, 5)
                return c.n
            }

            let c = Counter{10}
            tick(c, 4)
            print(c.n)
            print(RunComptime())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("14\n5\n", output);
    }

    [Fact]
    public void IrDumpAnnotatesOwnershipAndInferenceDecisionsWithComments()
    {
        const string source = """
            const Buffer = struct {
                id: i32
                fn set(v: i32) {
                    self.id = v
                }
                fn deinit() {}
            }

            fn inspect(b: Buffer): i32 => b.id
            fn update(b: Buffer, v: i32) {
                b.set(v)
            }
            fn close(move b: Buffer) {
            }

            let a = Buffer{1}
            print(inspect(a))
            update(a, 2)
            close(a)
            """;

        var ir = Ir.IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("// b: Buffer -> &Buffer [inferred:", ir);
        Assert.Contains("// b: Buffer -> &mut Buffer [inferred:", ir);
        Assert.Contains("// b: Buffer -> Buffer [explicit: move annotation]", ir);
        Assert.Contains("// arg 0: auto-borrow as &Buffer", ir);
        Assert.Contains("// arg 0: auto-borrow as &mut Buffer", ir);
        Assert.Contains("// move 'a' (clear live flag)", ir);
        Assert.Contains("// drop 'a' (scope exit)", ir);
    }

    [Fact]
    public void NonLexicalLifetimesEndBorrowsAtLastUseAndRejectRealConflicts()
    {
        const string validNll = """
            const Res = struct {
                id: i32
                fn set(v: i32) {
                    self.id = v
                }
                fn deinit() {}
            }

            let x = 1
            let r1 = &x
            print(*r1)
            let r2 = &mut x
            *r2 = 2
            print(*r2)
            x = 3
            print(x)

            let r = Res{10}
            let refR = &mut r
            let sub = &*refR
            print(sub.id)
            refR.set(20)
            print(refR.id)
            print(r.id)

            fn branchOk(cond: bool) {
                let v = 5
                let b = &v
                if (cond) {
                    print(*b)
                }
                v = 6
                print(v)
            }
            branchOk(true)

            let lv = 1
            let lb = &mut lv
            for (let i = 0; i < 2; i += 1) {
                *lb += 1
            }
            lv += 10
            print(lv)
            """;

        var (output, diagnostics) = Pipeline.Run(validNll);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n2\n3\n10\n20\n20\n5\n6\n13\n", output);

        const string conflictInsideIfBeforeUse = """
            fn bad(cond: bool) {
                let x = 1
                let r = &x
                if (cond) {
                    x = 2
                }
                print(*r)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(conflictInsideIfBeforeUse).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string conflictInsideLoop = """
            let x = 1
            let r = &mut x
            for (let i = 0; i < 2; i += 1) {
                x = 2
                print(*r)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(conflictInsideLoop).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string conflictMutReadSameStatement = """
            let x = 1
            let r = &mut x
            print(*r + x)
            """;
        Assert.Contains(Pipeline.LowerResult(conflictMutReadSameStatement).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
    }

    [Fact]
    public void OwnershipDiagnosticsIncludeSecondaryLabelsAndHints()
    {
        const string useAfterMove = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            fn take(move r: Res) {
            }
            let a = Res{1}
            take(a)
            print(a.id)
            """;
        var moveDiag = Assert.Single(Pipeline.LowerResult(useAfterMove).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);
        Assert.NotNull(moveDiag.Labels);
        Assert.Contains(moveDiag.Labels!, l => l.Message == "value moved here");
        Assert.NotNull(moveDiag.Hint);

        const string borrowConflict = """
            let x = 1
            let r = &mut x
            print(x)
            *r = 2
            """;
        var borrowDiag = Assert.Single(Pipeline.LowerResult(borrowConflict).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
        Assert.NotNull(borrowDiag.Labels);
        Assert.Contains(borrowDiag.Labels!, l => l.Message == "mutable borrow created here");
    }
}
