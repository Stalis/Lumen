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
}
