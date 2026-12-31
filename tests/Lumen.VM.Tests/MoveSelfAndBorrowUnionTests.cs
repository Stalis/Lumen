using Lumen.Semantics;

namespace Lumen.VM.Tests;

public class MoveSelfAndBorrowUnionTests
{
    [Fact]
    public void MoveSelfConsumesReceiverAndDropsAtMethodExit()
    {
        const string source = """
            const Res = struct {
                id: i32

                fn deinit() {
                    print(self.id)
                }

                fn destroy(move self) {
                    print(self.id * 10)
                }

                fn unwrapId(move self): i32 {
                    return self.id + 1
                }
            }

            let a = Res{3}
            a.destroy()
            let b = Res{4}
            print(b.unwrapId())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("30\n3\n4\n5\n", output);
    }

    [Fact]
    public void MoveSelfCanReturnSelfWithoutDropping()
    {
        const string source = """
            const Res = struct {
                id: i32

                fn deinit() {
                    print(self.id)
                }

                fn bump(move self, delta: i32): Res {
                    self.id += delta
                    return self
                }
            }

            let r = Res{10}
            let r2 = r.bump(5)
            print(r2.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("15\n15\n", output);
    }

    [Fact]
    public void MoveSelfRejectsUseAfterMoveAndBorrowedReceivers()
    {
        const string useAfterMove = """
            const Res = struct {
                id: i32
                fn deinit() {}
                fn consume(move self) {}
            }
            let r = Res{1}
            r.consume()
            print(r.id)
            """;
        Assert.Contains(Pipeline.LowerResult(useAfterMove).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string onBorrow = """
            const Res = struct {
                id: i32
                fn deinit() {}
                fn consume(move self) {}
            }
            fn f(r: &mut Res) { r.consume() }
            """;
        Assert.Contains(Pipeline.LowerResult(onBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.CannotMove);

        const string onConst = """
            const Res = struct {
                id: i32
                const fn consume(move self) {}
            }
            """;
        Assert.Contains(Pipeline.LowerResult(onConst).Diagnostics, d => d.Code == SemanticAnalyzer.InvalidDestructor);

        const string danglingSelf = """
            const Res = struct {
                id: i32
                fn bad(move self): &i32 { return &self.id }
            }
            """;
        Assert.Contains(Pipeline.LowerResult(danglingSelf).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);
    }

    [Fact]
    public void GenericStructSupportsStaticConstructorCall()
    {
        const string source = """
            const Box = struct<T: type> {
                value: T

                fn construct(v: T): value(v) {}

                const fn get(): T => self.value
            }

            let b = Box<i32>.construct(42)
            print(b.get())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n", output);
    }

    [Fact]
    public void BorrowErrorUnionSupportsReadAndMutAccessWithBoundsErrors()
    {
        const string source = """
            const Err = error { OutOfBounds }

            const Res = struct {
                id: i32
                fn deinit() { print(self.id) }
            }

            const Pair = struct<T: type> {
                items: [2]T

                const fn get(i: usize): Err!&T {
                    if (i >= 2) {
                        return Err.OutOfBounds
                    }
                    return &self.items[i]
                }

                fn getMut(i: usize): Err!&mut T {
                    if (i >= 2) {
                        return Err.OutOfBounds
                    }
                    return &mut self.items[i]
                }
            }

            fn work(): Err!void {
                let p = Pair<Res>{[Res{10}, Res{20}]}
                let r0 = try p.get(0)
                print(r0.id)
                let m1 = try p.getMut(1)
                m1.id = 99
                let r1 = try p.get(1)
                print(r1.id)
                let fallback = Res{7}
                let oob = p.get(5) catch &fallback
                print(oob.id)
            }

            let res = work()
            print(res)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("10\n99\n7\n7\n99\n10\nok\n", output);
    }

    [Fact]
    public void BorrowErrorUnionEnforcesLifetimeAndAliasingSafety()
    {
        const string danglingLocal = """
            const Err = error { Boom }
            fn bad(): Err!&i32 {
                let x = 42
                return &x
            }
            """;
        Assert.Contains(Pipeline.LowerResult(danglingLocal).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string mutateWhileBorrowedInUnion = """
            const Err = error { Boom }
            fn getRef(x: &i32): Err!&i32 => x
            fn bad(): Err!void {
                let x = 10
                let eu = getRef(&x)
                x = 20
                let r = try eu
                print(*r)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(mutateWhileBorrowedInUnion).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string moveMutBorrowUnionTwice = """
            const Err = error { Boom }
            fn getMut(x: &mut i32): Err!&mut i32 => x
            fn bad(): Err!void {
                let x = 10
                let eu = getMut(&mut x)
                let r1 = try eu
                let r2 = try eu
                *r1 = 1
                *r2 = 2
            }
            """;
        Assert.Contains(Pipeline.LowerResult(moveMutBorrowUnionTwice).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);
    }
}
