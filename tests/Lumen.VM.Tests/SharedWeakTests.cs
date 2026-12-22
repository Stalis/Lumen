using Lumen.Parser.Parsing;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class SharedWeakTests
{
    [Fact]
    public void SharedRetainsReleasesMutatesThroughAliasesAndRunsDeinitOnce()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn set(v: i32) {
                    self.id = v
                }
                fn deinit() {
                    print(self.id)
                }
            }

            fn inspect(s: shared Res): i32 {
                return s.id
            }

            let a = shared(Res{1})
            let b = a
            b.set(42)
            print(inspect(a))
            print(a.id)

            let n = shared(10)
            let m = n
            *m += 5
            print(*n)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n42\n15\n42\n", output);

        var ir = IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("newshared", ir);
        Assert.Contains("retain", ir);
        Assert.Contains("unwrapshared", ir);
    }

    [Fact]
    public void WeakUpgradesWhileAliveAndReturnsExpiredAfterDrop()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn probe(w: weak Res): !i32 {
                let s = try w.upgrade()
                return s.id
            }

            fn main(): !void {
                let outer = shared(Res{1})
                let w = weak outer
                print(probe(w))

                let inner = shared(Res{99})
                let expired = weak inner
                if (true) {
                    let temp = shared(Res{77})
                    expired = weak temp
                    print(probe(expired))
                }
                print(probe(expired))
            }
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n77\n77\nWeakError.Expired\n99\n1\n", output);
    }

    [Fact]
    public void WeakOfTemporaryExpiresImmediatelyAndReleasesControlBlockWithoutLeak()
    {
        const string weakTemp = """
            const Entry = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn check(w: weak Entry) {
                w.upgrade() catch (err) {
                    print(err)
                }
            }

            let w = weak shared(Entry{55})
            check(w)
            """;

        var (output, diagnostics) = Pipeline.Run(weakTemp);
        Assert.Empty(diagnostics);
        Assert.Equal("55\nWeakError.Expired\n", output);
    }

    [Fact]
    public void RejectsInvalidSharedAndWeakUsage()
    {
        const string weakOfNonShared = """
            let x = 1
            let w = weak x
            """;
        Assert.Contains(Pipeline.LowerResult(weakOfNonShared).Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);

        const string printShared = """
            let s = shared(1)
            print(s)
            """;
        Assert.Contains(Pipeline.LowerResult(printShared).Diagnostics, d => d.Code == SemanticAnalyzer.StructNotSupported);

        const string nestedShared = """
            let s = shared(shared(1))
            """;
        Assert.Contains(Pipeline.LowerResult(nestedShared).Diagnostics, d => d.Code == SemanticAnalyzer.StructNotSupported);

        const string moveFromSourceIntoShared = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            let r = Res{1}
            let s = shared(r)
            print(r.id)
            """;
        Assert.Contains(Pipeline.LowerResult(moveFromSourceIntoShared).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string unknownWeakMethod = """
            let s = shared(1)
            let w = weak s
            w.nope()
            """;
        Assert.Contains(Pipeline.LowerResult(unknownWeakMethod).Diagnostics, d => d.Code == SemanticAnalyzer.UnknownMethod);
    }

    [Fact]
    public void CopyingSharedAndWeakThroughBorrowDerefRetainsWithoutDoubleFreeOrLeak()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn copyShared(p: &shared Res): shared Res {
                return *p
            }

            fn copyWeak(p: &weak Res): weak Res {
                return *p
            }

            let first = shared(Res{1})
            let s = shared(Res{2})
            let ps = &s
            let b = *ps
            let c = copyShared(&s)
            print(b.id)
            print(c.id)

            let w = weak s
            let pw = &w
            let w2 = *pw
            let w3 = copyWeak(&w)
            let upgraded = w2.upgrade() catch shared(Res{99})
            print(upgraded.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("2\n2\n2\n2\n1\n", output);
    }

    [Fact]
    public void SharedAndWeakParametersUseReferenceCountedLabelUnlessExplicitMove()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }

            fn inspect(s: shared Res): i32 => s.id
            fn probe(w: weak Res) {
                w.upgrade() catch (err) {
                }
            }
            fn consume(move s: shared Res) {}

            let r = shared(Res{1})
            print(inspect(r))
            probe(weak r)
            consume(r)
            """;

        var parsed = LumenParser.ParseProgram(source);
        Assert.True(parsed.Succeeded);
        var analyzed = SemanticAnalyzer.Analyze(parsed.Program!, IrComptimeExecutor.Instance);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));

        var dump = OwnershipPrinter.Print(analyzed.Program!.OwnershipDecisions!);
        Assert.Contains("inspect(s: shared Res) -> shared Res [reference-counted handle]", dump);
        Assert.Contains("probe(w: weak Res) -> weak Res [reference-counted handle]", dump);
        Assert.Contains("consume(s: shared Res) -> shared Res [explicit: move annotation]", dump);
        Assert.DoesNotContain("[inferred:", dump);

        var ir = IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("// s: shared Res -> shared Res [reference-counted handle]", ir);
        Assert.Contains("// w: weak Res -> weak Res [reference-counted handle]", ir);
        Assert.Contains("// s: shared Res -> shared Res [explicit: move annotation]", ir);
        Assert.DoesNotContain("[inferred: reference-counted handle]", ir);
    }

    [Fact]
    public void OverwritingSharedAndWeakThroughDerefDropsOldImmediately()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            let s = shared(Res{1})
            let p = &mut s
            *p = shared(Res{2})
            print(s.id)

            let a = shared(Res{10})
            let b = shared(Res{20})
            let w = weak a
            let pw = &mut w
            *pw = weak b
            let upgraded = w.upgrade() catch shared(Res{99})
            print(upgraded.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n2\n20\n20\n10\n2\n", output);
    }

    [Fact]
    public void SelfAssigningSharedAndWeakThroughDerefKeepsRefcountBalanced()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            let s = shared(Res{7})
            let ps = &mut s
            *ps = *ps
            print(s.id)

            let w = weak s
            let pw = &mut w
            *pw = *pw
            let upgraded = w.upgrade() catch shared(Res{99})
            print(upgraded.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("7\n7\n7\n", output);
    }

    [Fact]
    public void OverwritingOwningErrorUnionThroughDerefDropsOldImmediately()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            let eu: !Res = Res{1}
            let p = &mut eu
            *p = Res{2}
            print(99)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n99\n2\n", output);
    }
}
