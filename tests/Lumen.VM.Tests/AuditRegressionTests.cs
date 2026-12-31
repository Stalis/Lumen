using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class AuditRegressionTests
{
    [Fact]
    public void DerefAssignOverwritesStructsAndArraysWithoutCorruptingRefs()
    {
        const string source = """
            const Point = struct {
                x: i32
                y: i32
            }

            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn replacePoint(p: &mut Point, next: Point) {
                *p = next
            }

            fn replaceRes(p: &mut Res, move next: Res) {
                *p = next
            }

            fn replaceArr(p: &mut [2]i32, next: [2]i32) {
                *p = next
            }

            let untouched = 777
            let scalarRef = &mut untouched

            let pt = Point{1, 2}
            let pp = &mut pt
            *pp = Point{3, 4}
            print(pt.x)
            print(pt.y)
            replacePoint(&mut pt, Point{5, 6})
            print(pt.x)
            print(pt.y)

            let r = Res{10}
            let pr = &mut r
            *pr = Res{20}
            print(r.id)
            replaceRes(&mut r, Res{30})
            print(r.id)

            let arr = [1, 2]
            let pa = &mut arr
            *pa = [3, 4]
            print(arr[0])
            print(arr[1])
            replaceArr(&mut arr, [5, 6])
            print(arr[0])
            print(arr[1])

            let resArr: [2]Res = [Res{101}, Res{102}]
            let pra = &mut resArr
            *pra = [Res{201}, Res{202}]
            print(resArr[0].id)
            print(resArr[1].id)

            let sp = shared(Point{7, 8})
            let spAlias = sp
            *sp = Point{9, 10}
            print(spAlias.x)
            print(spAlias.y)

            let sr = shared(Res{40})
            let srAlias = sr
            *sr = Res{50}
            print(srAlias.id)

            print(*scalarRef)
            """;

        var ir = Pipeline.Lower(source);
        Assert.Contains("storearena", IrPrinter.Print(ir));

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal(
            "3\n4\n5\n6\n" +
            "10\n20\n20\n30\n" +
            "3\n4\n5\n6\n" +
            "102\n101\n201\n202\n" +
            "9\n10\n" +
            "40\n50\n" +
            "777\n" +
            "50\n202\n201\n30\n",
            output);
    }

    [Fact]
    public void InterfaceCallResolvesMappedFunctionIndexAfterComptimeFunctions()
    {
        const string source = """
            const Getter = interface {
                const fn get(): i32
            }

            comptime fn Offset(): i32 {
                return 10
            }

            comptime fn MakeGetterValue(v: i32): i32 {
                return v + Offset()
            }

            const Box = struct implements Getter {
                value: i32
                const fn get(): i32 => self.value
            }

            fn read(g: Getter): i32 => g.get()

            let b: Getter = Box{MakeGetterValue(32)}
            print(b.get())
            print(read(b))
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n42\n", output);
    }

    [Fact]
    public void ReborrowingSharedUnwrapsControlBlockForScalarsAndStructs()
    {
        const string source = """
            const Point = struct {
                x: i32
                y: i32
            }

            let dummyScalar = 999
            let pd = &dummyScalar
            print(*pd)

            let s = shared(42)
            let rs = &*s
            print(*rs)

            let dummyPoint = Point{99, 88}
            print(dummyPoint.x)

            let sp = shared(Point{10, 20})
            let rsp = &*sp
            print(rsp.x)
            print(rsp.y)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("999\n42\n99\n10\n20\n", output);
    }

    [Fact]
    public void CopyingPodValuesThroughDerefClonesIndependentlyWithoutUseAfterFree()
    {
        const string source = """
            const Point = struct {
                x: i32
                y: i32
            }

            const CounterLike = interface {
                fn increment()
                const fn get(): i32
            }

            const Counter = struct implements CounterLike {
                value: i32
                fn increment() {
                    self.value += 1
                }
                const fn get(): i32 => self.value
            }

            fn clonePoint(p: &Point): Point => *p
            fn cloneSharedPoint(s: shared Point): Point => *s
            fn cloneArr(p: &[2]i32): [2]i32 => *p
            fn cloneSharedArr(s: shared [2]i32): [2]i32 => *s
            fn cloneEu(p: &!Point): !Point => *p
            fn cloneCounter(p: &CounterLike): CounterLike => *p

            let a = Point{1, 2}
            let b = clonePoint(&a)
            b.x = 99
            print(a.x)
            print(b.x)

            let fromSharedPoint = cloneSharedPoint(shared(Point{7, 8}))
            print(fromSharedPoint.x)
            print(fromSharedPoint.y)

            let arr1 = [10, 20]
            let arr2 = cloneArr(&arr1)
            arr2[0] = 55
            print(arr1[0])
            print(arr2[0])

            let fromSharedArr = cloneSharedArr(shared([30, 40]))
            print(fromSharedArr[0])
            print(fromSharedArr[1])

            let eu: !Point = Point{11, 12}
            let euCopy = cloneEu(&eu)
            let unpacked = euCopy catch Point{0, 0}
            print(unpacked.x)
            print(unpacked.y)

            let c1: CounterLike = Counter{1}
            let c2 = cloneCounter(&c1)
            c2.increment()
            print(c1.get())
            print(c2.get())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n99\n7\n8\n10\n55\n30\n40\n11\n12\n1\n2\n", output);
    }

    [Fact]
    public void TryPreservesTempScopeOnOkPathAndDropsTempsOnErrorPath()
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

            fn okVal(): !i32 {
                return 10
            }

            fn failVal(): !i32 {
                return error.Boom
            }

            fn runOk(): !i32 {
                let sum = make(1).id + try okVal()
                return sum
            }

            fn runErr(): !i32 {
                let sum = make(2).id + try failVal()
                return sum
            }

            print(runOk())
            print(runErr())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n11\n2\nerror.Boom\n", output);
    }

    [Fact]
    public void CatchFallbackTemporariesDoNotDropOnOkPathAndDropOnErrorPath()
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

            fn okInt(): !i32 {
                return 7
            }

            fn failInt(): !i32 {
                return error.Boom
            }

            let first = Res{1}
            let a = okInt() catch make(99).id
            print(a)
            print(first.id)
            let b = failInt() catch make(88).id
            print(b)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("7\n1\n88\n88\n1\n", output);
    }

    [Fact]
    public void CatchStatementDropsTargetTemporariesOnEarlyExitAndNormalPaths()
    {
        const string source = """
            const Guard = struct {
                id: i32
                const fn checkFail(): !void {
                    return error.Fail
                }
                const fn checkOk(): !void {
                    return
                }
                fn deinit() {
                    print(self.id)
                }
            }

            fn earlyReturn(): i32 {
                Guard{42}.checkFail() catch (err) {
                    return 99
                }
                return 0
            }

            print(earlyReturn())

            Guard{7}.checkOk() catch (err) {
                print(err)
            }

            for (let i = 0; i < 2; i += 1) {
                Guard{10 + i}.checkFail() catch (err) {
                    if (i == 0) {
                        continue
                    }
                    break
                }
            }
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n99\n7\n10\n11\n", output);
    }

    [Fact]
    public void TryMidEvaluationDropsEarlierOwnedFieldsElementsAndArguments()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            const Pair = struct {
                a: Res
                b: Res
            }

            fn failRes(): !Res {
                return error.Boom
            }

            fn okRes(id: i32): !Res {
                return Res{id}
            }

            fn takeTwo(move a: Res, move b: Res) {
                print(a.id + b.id)
            }

            fn buildPairFail(): !i32 {
                let p = Pair{Res{1}, try failRes()}
                return p.a.id
            }

            fn buildArrFail(): !i32 {
                let arr: [2]Res = [Res{2}, try failRes()]
                return arr[0].id
            }

            fn callTwoFail(): !void {
                takeTwo(Res{3}, try failRes())
            }

            fn callTwoOk(): !void {
                takeTwo(Res{4}, try okRes(5))
            }

            print(buildPairFail())
            print(buildArrFail())
            print(callTwoFail())
            print(callTwoOk())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("1\nerror.Boom\n2\nerror.Boom\n3\nerror.Boom\n9\n5\n4\nok\n", output);
    }

    [Fact]
    public void InterfaceCallReturningOwningStructDropsTemporaryResult()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            const Maker = interface {
                const fn make(): Res
            }

            const Factory = struct implements Maker {
                nextId: i32
                const fn make(): Res {
                    return Res{self.nextId}
                }
            }

            let m: Maker = Factory{42}
            m.make()
            print(m.make().id)
            let kept = m.make()
            print(kept.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n42\n42\n42\n42\n", output);
    }

    [Fact]
    public void IrPrinterHandlesZeroRegisterFunctions()
    {
        var noopIr = IrPrinter.Print(Pipeline.Lower("fn noop() {\n}"));
        Assert.Contains("noop (registers: 0):", noopIr);
        Assert.Contains("  ret\n", noopIr);

        var loopIr = IrPrinter.Print(Pipeline.Lower("for {\n    break\n}"));
        Assert.Contains("main (registers: 0):", loopIr);
        Assert.Contains("  jmp ", loopIr);
    }
}
