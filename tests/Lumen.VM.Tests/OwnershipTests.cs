using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class OwnershipTests
{
    [Fact]
    public void DestructorsRunInReverseDeclarationOrder()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            let a = Res{1}
            let b = Res{2}
            let c = Res{3}
            print(0)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("0\n3\n2\n1\n", output);
    }

    [Fact]
    public void DestructorsRunOnReturnBreakContinueAndReassignment()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn early(stop: bool): i32 {
                let a = Res{10}
                if (stop) {
                    let b = Res{20}
                    return 99
                }
                return 0
            }

            print(early(true))

            let x = Res{1}
            x = Res{2}

            for (let i = 0; i < 3; i += 1) {
                let r = Res{100 + i}
                if (i == 1) {
                    continue
                }
                if (i == 2) {
                    break
                }
                print(50)
            }
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("20\n10\n99\n1\n50\n100\n101\n102\n2\n", output);
    }

    [Fact]
    public void DestructorsRunOnNestedStructsAndArraysInReverseOrder()
    {
        const string source = """
            const Item = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            const Pair = struct {
                first: Item
                second: Item
                fn deinit() {
                    print(999)
                }
            }

            let p = Pair{Item{1}, Item{2}}
            let arr: [2]Item = [Item{10}, Item{20}]
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("20\n10\n999\n2\n1\n", output);
    }

    [Fact]
    public void MoveTransfersOwnershipAndDropsOnlyOnce()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn consume(r: Res) {
                print(r.id * 10)
            }

            fn make(id: i32): Res {
                let r = Res{id}
                return r
            }

            let a = make(5)
            let b = a
            consume(b)
            Res{7}
            print(0)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("50\n5\n7\n0\n", output);
    }

    [Fact]
    public void DestructorRunsOnTryErrorPropagation()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn fail(): !i32 {
                return error("boom")
            }

            fn work(): !i32 {
                let r = Res{42}
                let v = try fail()
                return v
            }

            print(work())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\nerror(boom)\n", output);
    }

    [Fact]
    public void ConditionalMoveDropsExactlyOnce()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn take(r: Res) {
                print(100 + r.id)
            }

            fn run(moveIt: bool) {
                let r = Res{3}
                if (moveIt) {
                    take(r)
                }
                print(0)
            }

            run(true)
            run(false)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("103\n3\n0\n0\n3\n", output);
    }

    [Fact]
    public void RejectsInvalidDeinitAndDirectCallsAndUnsupportedContainers()
    {
        const string badSig = """
            const R = struct {
                fn deinit(x: i32) {
                }
            }
            """;
        Assert.Contains(Pipeline.LowerResult(badSig).Diagnostics, d => d.Code == SemanticAnalyzer.InvalidDestructor);

        const string directCall = """
            const R = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }
            let r = R{1}
            r.deinit()
            """;
        Assert.Contains(Pipeline.LowerResult(directCall).Diagnostics, d => d.Code == SemanticAnalyzer.InvalidDestructor);

        const string inInterface = """
            const Any = interface {}
            const R = struct {
                id: i32
                fn deinit() {}
            }
            let r = R{1}
            let a: Any = r
            """;
        Assert.Contains(Pipeline.LowerResult(inInterface).Diagnostics, d => d.Code == SemanticAnalyzer.StructNotSupported);

        const string inErrorUnion = """
            const R = struct {
                id: i32
                fn deinit() {}
            }
            fn make(): !R {
                return R{1}
            }
            """;
        Assert.Contains(Pipeline.LowerResult(inErrorUnion).Diagnostics, d => d.Code == SemanticAnalyzer.StructNotSupported);
    }

    [Fact]
    public void ComptimeSupportsDeinitAndDrops()
    {
        const string source = """
            const Guard = struct {
                v: i32
                fn deinit() {
                }
            }

            comptime fn Compute(): i32 {
                let g = Guard{7}
                return g.v * 2
            }

            print(Compute())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("14\n", output);
    }

    [Fact]
    public void IrDumpIncludesDrop()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            let r = Res{1}
            """;

        var ir = IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("drop r", ir);
    }

    [Fact]
    public void RejectsUseAfterMoveAndReassignmentRestoresLiveness()
    {
        const string useAfterLetMove = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            let a = Res{1}
            let b = a
            print(a.id)
            """;
        Assert.Contains(Pipeline.LowerResult(useAfterLetMove).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string useAfterCallMove = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            fn take(r: Res) {}
            let a = Res{1}
            take(a)
            take(a)
            """;
        Assert.Contains(Pipeline.LowerResult(useAfterCallMove).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string useAfterConditionalMove = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            fn take(r: Res) {}
            fn run(flag: bool) {
                let a = Res{1}
                if (flag) {
                    take(a)
                }
                print(a.id)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(useAfterConditionalMove).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string moveInLoop = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            fn take(r: Res) {}
            let a = Res{1}
            for (let i = 0; i < 2; i += 1) {
                take(a)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(moveInLoop).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string moveFromField = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            const Box = struct {
                item: Res
            }
            let b = Box{Res{1}}
            let x = b.item
            """;
        Assert.Contains(Pipeline.LowerResult(moveFromField).Diagnostics, d => d.Code == SemanticAnalyzer.CannotMove);

        const string moveFromSelf = """
            const Res = struct {
                id: i32
                fn deinit() {}
                fn bad(): Res {
                    return self
                }
            }
            """;
        Assert.Contains(Pipeline.LowerResult(moveFromSelf).Diagnostics, d => d.Code == SemanticAnalyzer.CannotMove);

        const string reassignRestores = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }
            fn take(r: Res) {
                print(100 + r.id)
            }
            let a = Res{1}
            take(a)
            a = Res{2}
            print(a.id)
            """;
        var (output, diagnostics) = Pipeline.Run(reassignRestores);
        Assert.Empty(diagnostics);
        Assert.Equal("101\n1\n2\n2\n", output);

        const string earlyReturnPreservesOuter = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }
            fn pick(flag: bool): Res {
                let a = Res{7}
                if (flag) {
                    return a
                }
                print(a.id)
                return a
            }
            let r = pick(false)
            print(r.id)
            """;
        var (pickOutput, pickDiagnostics) = Pipeline.Run(earlyReturnPreservesOuter);
        Assert.Empty(pickDiagnostics);
        Assert.Equal("7\n7\n7\n", pickOutput);
    }

    [Fact]
    public void BorrowsStructsScalarsAndArraysWithAutoDerefAndNoExtraDrop()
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

            fn inspect(r: &Res): i32 {
                return r.id + r.get()
            }

            fn rename(r: &mut Res, next: i32) {
                r.set(next)
            }

            fn passThrough(r: &Res): &Res {
                return r
            }

            fn bump(p: &mut i32, delta: i32) {
                *p += delta
            }

            fn readScalar(p: &i32): i32 {
                return *p
            }

            fn bumpFirst(arr: &mut [2]i32) {
                arr[0] += 10
            }

            let r = Res{5}
            print(inspect(&r))
            rename(&mut r, 9)
            print(passThrough(&r).get())
            let ro: &Res = &mut r
            print(ro.id)

            let n = 3
            bump(&mut n, 4)
            print(readScalar(&mut n))
            print(n)

            let a = [1, 2]
            bumpFirst(&mut a)
            print(a[0])
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("10\n9\n9\n7\n7\n11\n9\n", output);
    }

    [Fact]
    public void RejectsBorrowAliasingMutabilityAndEscapeViolations()
    {
        const string mutateReadOnlyField = """
            const Box = struct {
                v: i32
            }
            fn bad(b: &Box) {
                b.v = 1
            }
            """;
        Assert.Contains(Pipeline.LowerResult(mutateReadOnlyField).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string mutateReadOnlyScalar = """
            fn bad(p: &i32) {
                *p = 1
            }
            """;
        Assert.Contains(Pipeline.LowerResult(mutateReadOnlyScalar).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string callNonConstOnReadOnly = """
            const Box = struct {
                v: i32
                fn inc() {
                    self.v += 1
                }
            }
            fn bad(b: &Box) {
                b.inc()
            }
            """;
        Assert.Contains(Pipeline.LowerResult(callNonConstOnReadOnly).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string aliasMutAndRead = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            let r = Res{1}
            let a = &r
            let b = &mut r
            """;
        Assert.Contains(Pipeline.LowerResult(aliasMutAndRead).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string conflictingCallArgs = """
            fn both(a: &mut i32, b: &i32) {
            }
            let x = 1
            both(&mut x, &x)
            """;
        Assert.Contains(Pipeline.LowerResult(conflictingCallArgs).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string moveWhileBorrowed = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            fn take(r: Res) {
            }
            let r = Res{1}
            let b = &r
            take(r)
            """;
        Assert.Contains(Pipeline.LowerResult(moveWhileBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string mutateWhileBorrowed = """
            let x = 1
            let b = &x
            x = 2
            """;
        Assert.Contains(Pipeline.LowerResult(mutateWhileBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string returnLocalBorrow = """
            fn bad(): &i32 {
                let x = 1
                return &x
            }
            """;
        Assert.Contains(Pipeline.LowerResult(returnLocalBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string borrowEscapeToOuter = """
            let outer = 0
            let r = &outer
            if (true) {
                let inner = 1
                r = &inner
            }
            """;
        Assert.Contains(Pipeline.LowerResult(borrowEscapeToOuter).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string borrowTemporary = """
            const Box = struct {
                v: i32
            }
            let b = &Box{1}
            """;
        Assert.Contains(Pipeline.LowerResult(borrowTemporary).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string borrowInStruct = """
            const Holder = struct {
                p: &i32
            }
            """;
        Assert.Contains(Pipeline.LowerResult(borrowInStruct).Diagnostics, d => d.Code == SemanticAnalyzer.StructNotSupported);

        const string printBorrow = """
            let x = 1
            let r = &x
            print(r)
            """;
        Assert.Contains(Pipeline.LowerResult(printBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.StructNotSupported);
    }
}
