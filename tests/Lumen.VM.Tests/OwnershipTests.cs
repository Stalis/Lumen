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

            fn consume(move r: Res) {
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
                return error.Boom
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
        Assert.Equal("42\nerror.Boom\n", output);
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

            fn take(move r: Res) {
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
            fn take(move r: Res) {}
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
            fn take(move r: Res) {}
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
            fn take(move r: Res) {}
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
            fn take(move r: Res) {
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
            print(a.id)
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
            fn take(move r: Res) {
            }
            let r = Res{1}
            let b = &r
            take(r)
            print(b.id)
            """;
        Assert.Contains(Pipeline.LowerResult(moveWhileBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string mutateWhileBorrowed = """
            let x = 1
            let b = &x
            x = 2
            print(*b)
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

    [Fact]
    public void RejectsDirectReadDuringMutableBorrowAndReborrowConflictsAndBranchBorrowDrop()
    {
        const string readScalarWhileMutBorrowed = """
            let x = 1
            let r = &mut x
            print(x)
            *r = 2
            """;
        Assert.Contains(Pipeline.LowerResult(readScalarWhileMutBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string readStructFieldWhileMutBorrowed = """
            const Box = struct {
                v: i32
            }
            let b = Box{1}
            let r = &mut b
            print(b.v)
            r.v = 2
            """;
        Assert.Contains(Pipeline.LowerResult(readStructFieldWhileMutBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string callConstWhileMutBorrowed = """
            const Box = struct {
                v: i32
                const fn get(): i32 {
                    return self.v
                }
            }
            let b = Box{1}
            let r = &mut b
            print(b.get())
            r.v = 2
            """;
        Assert.Contains(Pipeline.LowerResult(callConstWhileMutBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string useMovedMutBorrow = """
            let x = 1
            let r1 = &mut x
            let r2 = r1
            *r1 = 2
            """;
        Assert.Contains(Pipeline.LowerResult(useMovedMutBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string mutateThroughOriginWhileReborrowed = """
            let x = 1
            let r1 = &mut x
            let r2 = &*r1
            *r1 = 5
            print(*r2)
            """;
        Assert.Contains(Pipeline.LowerResult(mutateThroughOriginWhileReborrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string branchReassignKeepsOriginalBorrow = """
            fn run(cond: bool) {
                let x = 1
                let y = 2
                let r = &x
                if (cond) {
                    r = &y
                }
                x = 99
                print(*r)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(branchReassignKeepsOriginalBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string overlappingFieldAndWhole = """
            const Pair = struct {
                x: i32
                y: i32
            }
            let p = Pair{1, 2}
            let a = &mut p.x
            let b = &p
            print(*a)
            """;
        Assert.Contains(Pipeline.LowerResult(overlappingFieldAndWhole).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string overlappingDynamicIndex = """
            fn both(a: &mut i32, b: &i32) {
            }
            let arr = [1, 2, 3]
            let i: usize = 0
            both(&mut arr[0], &arr[i])
            """;
        Assert.Contains(Pipeline.LowerResult(overlappingDynamicIndex).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
    }

    [Fact]
    public void TracksOriginAcrossMovedMutBorrowAndChecksReceiverAliasingAndNarrowing()
    {
        const string returnMovedMutBorrow = """
            fn bad(): &mut i32 {
                let x = 1
                let r1 = &mut x
                let r2 = r1
                return r2
            }
            """;
        Assert.Contains(Pipeline.LowerResult(returnMovedMutBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string assignMovedMutBorrowEscapes = """
            fn bad() {
                let outer = 0
                let r2 = &mut outer
                if (true) {
                    let inner = 1
                    let r1 = &mut inner
                    r2 = r1
                }
            }
            """;
        Assert.Contains(Pipeline.LowerResult(assignMovedMutBorrowEscapes).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string returnReassignedMovedMutBorrow = """
            fn bad(): &mut i32 {
                let x = 1
                let y = 2
                let r1 = &mut x
                let r2 = &mut y
                r2 = r1
                return r2
            }
            """;
        Assert.Contains(Pipeline.LowerResult(returnReassignedMovedMutBorrow).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string conflictingMovedMutBorrowCall = """
            fn both(a: &mut i32, b: &i32) {
            }
            let x = 1
            let r1 = &mut x
            let r2 = r1
            both(r2, r2)
            """;
        Assert.Contains(Pipeline.LowerResult(conflictingMovedMutBorrowCall).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string conflictingMovedParamReborrowCall = """
            fn both(a: &mut i32, b: &i32) {
            }
            fn bad(r1: &mut i32) {
                let r2 = r1
                both(r2, &*r2)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(conflictingMovedParamReborrowCall).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string receiverConflictsWithReadArg = """
            const Box = struct {
                v: i32
                fn copyFrom(other: &Box) {
                    self.v = other.v
                }
            }
            let b = Box{1}
            b.copyFrom(&b)
            """;
        Assert.Contains(Pipeline.LowerResult(receiverConflictsWithReadArg).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string receiverConflictsWithMutArg = """
            const Box = struct {
                v: i32
                fn swapWith(other: &mut Box) {
                    let tmp = self.v
                    self.v = other.v
                    other.v = tmp
                }
            }
            let b = Box{1}
            b.swapWith(&mut b)
            """;
        Assert.Contains(Pipeline.LowerResult(receiverConflictsWithMutArg).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string constReceiverConflictsWithMutArg = """
            const Box = struct {
                v: i32
                const fn addInto(other: &mut Box) {
                    other.v += self.v
                }
            }
            let b = Box{1}
            b.addInto(&mut b)
            """;
        Assert.Contains(Pipeline.LowerResult(constReceiverConflictsWithMutArg).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string nonConflictingReceiverCalls = """
            const Box = struct {
                v: i32
                const fn sumWith(other: &Box): i32 {
                    return self.v + other.v
                }
                fn copyFrom(other: &Box) {
                    self.v = other.v
                }
            }
            const Pair = struct {
                first: Box
                second: Box
            }
            let p = Pair{Box{1}, Box{5}}
            p.first.copyFrom(&p.second)
            print(p.first.sumWith(&p.first))
            """;
        var (okOut, okDiags) = Pipeline.Run(nonConflictingReceiverCalls);
        Assert.Empty(okDiags);
        Assert.Equal("10\n", okOut);

        const string narrowMutToReadOnlyCannotMutate = """
            let x = 1
            let r1 = &mut x
            let ro: &i32 = r1
            *ro = 2
            """;
        Assert.Contains(Pipeline.LowerResult(narrowMutToReadOnlyCannotMutate).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string narrowMutToReadOnlyPreservesOrigin = """
            fn bad(): &i32 {
                let x = 1
                let r1 = &mut x
                let ro: &i32 = r1
                return ro
            }
            """;
        Assert.Contains(Pipeline.LowerResult(narrowMutToReadOnlyPreservesOrigin).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string narrowMutToReadOnlyMovesSource = """
            let x = 1
            let r1 = &mut x
            let ro: &i32 = r1
            *r1 = 2
            print(*ro)
            """;
        Assert.Contains(Pipeline.LowerResult(narrowMutToReadOnlyMovesSource).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string narrowMutToReadOnlyBlocksMutReborrow = """
            fn both(a: &i32, b: &mut i32) {
            }
            let x = 1
            let r1 = &mut x
            let ro: &i32 = r1
            both(ro, &mut x)
            """;
        Assert.Contains(Pipeline.LowerResult(narrowMutToReadOnlyBlocksMutReborrow).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);

        const string narrowMutToReadOnlyAllowsSharedReads = """
            fn sumBoth(a: &i32, b: &i32): i32 {
                return *a + *b
            }
            let x = 4
            let r1 = &mut x
            let ro: &i32 = r1
            print(sumBoth(ro, &x))
            """;
        var (narrowOut, narrowDiags) = Pipeline.Run(narrowMutToReadOnlyAllowsSharedReads);
        Assert.Empty(narrowDiags);
        Assert.Equal("8\n", narrowOut);
    }

    [Fact]
    public void SupportsDisjointFieldAndElementBorrowsAndReborrowCalls()
    {
        const string source = """
            const Pair = struct {
                x: i32
                y: i32
            }

            fn swap(a: &mut i32, b: &mut i32) {
                let tmp = *a
                *a = *b
                *b = tmp
            }

            fn bump(p: &mut i32) {
                *p += 1
            }

            fn bumpTwice(p: &mut i32) {
                bump(p)
                bump(p)
            }

            let p = Pair{10, 20}
            swap(&mut p.x, &mut p.y)
            print(p.x)
            print(p.y)

            let arr = [1, 2, 3]
            swap(&mut arr[0], &mut arr[2])
            print(arr[0])
            print(arr[2])

            let rx = &mut p.x
            print(p.y)
            bumpTwice(rx)
            print(*rx)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("20\n10\n3\n1\n10\n22\n", output);
    }

    [Fact]
    public void DropsOwningTemporariesAndTracksZeroLeaks()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn make(id: i32): Res {
                return Res{id}
            }

            print(make(42).id)
            let sum = make(1).id + make(2).id
            print(sum)
            if (make(7).id > 0) {
                print(100)
            }
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n42\n2\n1\n3\n7\n100\n", output);
    }

    [Fact]
    public void SupportsOwningTypesInErrorUnionsWithoutLeaks()
    {
        const string source = """
            const File = struct {
                fd: i32
                fn deinit() {
                    print(self.fd)
                }
            }

            const FileError = error {
                Missing
            }

            fn open(ok: bool, fd: i32): FileError!File {
                if (ok == false) {
                    return FileError.Missing
                }
                return File{fd}
            }

            fn useFile(ok: bool): !i32 {
                let guard = File{90}
                let f = try open(ok, 10)
                return f.fd
            }

            print(useFile(true))
            print(useFile(false))

            let fallback = open(false, 20) catch File{30}
            print(fallback.fd)

            let unusedOk = open(true, 40)
            open(true, 50)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("10\n90\n10\n90\nFileError.Missing\n30\n50\n40\n30\n", output);

        const string useAfterTryMove = """
            const File = struct {
                fd: i32
                fn deinit() {}
            }
            fn open(): !File {
                return File{1}
            }
            fn bad(): !i32 {
                let res = open()
                let f = try res
                let f2 = try res
                return f.fd + f2.fd
            }
            """;
        Assert.Contains(Pipeline.LowerResult(useAfterTryMove).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);
    }

    [Fact]
    public void BorrowSelfAssignmentPreservesOriginAndActiveBorrow()
    {
        const string returnSelfAssigned = """
            fn bad(): &mut i32 {
                let x = 1
                let r1 = &mut x
                r1 = r1
                return r1
            }
            """;
        Assert.Contains(Pipeline.LowerResult(returnSelfAssigned).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowError);

        const string aliasAfterSelfAssign = """
            fn both(a: &mut i32, b: &mut i32) {
            }
            let x = 1
            let r1 = &mut x
            r1 = r1
            both(r1, &mut x)
            """;
        Assert.Contains(Pipeline.LowerResult(aliasAfterSelfAssign).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
    }
}
