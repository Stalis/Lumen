using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.VM;
using Lumen.VM.Interpreter;
using Lumen.VM.Lowering;

namespace Lumen.Semantics.Tests;

public class AuditRegressionTests
{
    [Theory]
    [InlineData("""
        fn bad(r: &mut i32) {
            let a = &mut *r
            let b = &mut *r
            print(*a)
        }
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        fn bad(r: &mut i32) {
            let a = &mut *r
            *r = 1
            print(*a)
        }
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        fn bad(r: &mut i32) {
            let a = &mut *r
            let v = *r
            print(*a + v)
        }
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        fn bad(move r: Res) {
            let b = &r
            let r2 = r
            print(b.id)
        }
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        const Box = struct {
            x: i32
            fn bad() {
                let a = &mut self.x
                self.x = 1
                print(*a)
            }
        }
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        const Box = struct {
            x: i32
            fn bad() {
                let a = &mut self.x
                let b = &mut self.x
                print(*a)
            }
        }
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        const Box = struct {
            x: i32
            fn bad() {
                let a = &mut x
                let v = x
                *a = v
            }
        }
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        fn bad(x: i32): &i32 {
            return &x
        }
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        fn bad(x: i32): &i32 => &x
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        fn bad(move r: Res): &Res {
            return &r
        }
        """, SemanticAnalyzer.BorrowError)]
    public void RejectsParameterAndSelfBorrowViolationsAndDanglingReturns(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void AcceptsValidBorrowParameterAndSelfFieldReturns()
    {
        const string source = """
            const Box = struct {
                x: i32
                const fn getRef(): &i32 {
                    return &self.x
                }
            }

            fn reborrow(r: &i32): &i32 {
                return &*r
            }

            fn id(r: &i32): &i32 => r

            let n = 10
            let r = reborrow(&n)
            print(*r)
            let b = Box{42}
            let rx = b.getRef()
            print(*rx)
            """;

        Analyze.Ok(source);
    }

    [Theory]
    [InlineData("""
        fn id(r: &i32): &i32 => r
        fn dangling(): &i32 {
            let x = 42
            return id(&x)
        }
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        fn id(r: &i32): &i32 => r
        let outer = 0
        let r = &outer
        if (true) {
            let inner = 1
            r = id(&inner)
        }
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        fn id(r: &Res): &Res => r
        let res = Res{1}
        let r = id(&res)
        let moved = res
        print(r.id)
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        fn pick(a: &i32, b: &i32): &i32 => a
        let x = 1
        let y = 2
        let r = pick(&x, &y)
        y = 10
        print(*r)
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        fn pick(a: &i32, b: &i32): &i32 => a
        fn bad(p: &i32): &i32 {
            let local = 5
            return pick(p, &local)
        }
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        const Box = struct {
            x: i32
            const fn getRef(): &i32 => &self.x
        }
        fn dangling(): &i32 {
            let b = Box{1}
            return b.getRef()
        }
        """, SemanticAnalyzer.BorrowError)]
    public void TracksBorrowOriginsThroughBorrowReturningCalls(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Theory]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        let r = Res{1}
        let a = [r]
        print(r.id)
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        let r = Res{1}
        let a = [r, r]
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        let r = Res{1}
        let a: [2]Res = [r, r]
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        let r = Res{1}
        let a = [[r], [r]]
        """, SemanticAnalyzer.UseAfterMove)]
    public void UnannotatedAndAnnotatedArrayLiteralsConsumeOwningElements(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void NestedUnannotatedArrayOfOwningValuesDoesNotDoubleConsume()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            let r = Res{1}
            let a = [[r]]
            print(a[0][0].id)
            """;

        Analyze.Ok(source);
    }

    [Fact]
    public void OwnershipInferenceHandlesGenericStructMethodsAndGenericCallsToStructMethods()
    {
        const string genericStaticMethod = """
            const Res = struct {
                id: i32
                fn deinit() {}
                static fn take<T: type>(x: T) {}
            }
            fn callTake(r: Res) {
                Res.take<Res>(r)
            }
            let r = Res{1}
            callTake(r)
            """;
        Analyze.Ok(genericStaticMethod);

        const string genericCallingStructMethods = """
            const Res = struct {
                id: i32
                const fn get(): i32 => self.id
                fn set(v: i32) {
                    self.id = v
                }
                fn deinit() {}
            }
            fn helper1() {}
            fn helper2() {}
            fn wrap<T: type>(r: T): i32 {
                return r.get()
            }
            let r = Res{7}
            let a = wrap<Res>(r)
            let b = r.get()
            print(a + b)
            """;
        Analyze.Ok(genericCallingStructMethods);
    }

    [Theory]
    [InlineData("comptime fn bad(x: shared i32): i32 => 0", SemanticAnalyzer.ComptimeError)]
    [InlineData("comptime fn bad(x: weak i32): i32 => 0", SemanticAnalyzer.ComptimeError)]
    [InlineData("comptime fn bad(x: &i32): i32 => 0", SemanticAnalyzer.ComptimeError)]
    [InlineData("const I = interface {}\ncomptime fn bad(x: I): i32 => 0", SemanticAnalyzer.ComptimeError)]
    [InlineData("comptime fn bad(x: i32): shared i32 {\n return shared(x)\n}", SemanticAnalyzer.ComptimeError)]
    [InlineData("""
        comptime fn Bomb(n: i32): type {
            return struct {
                f: Bomb(n + 1)
            }
        }
        const B = Bomb(0)
        """, SemanticAnalyzer.ComptimeError)]
    [InlineData("""
        fn boom<N: usize>() => boom<N + 1>()
        let x = boom<0>()
        """, SemanticAnalyzer.ComptimeError)]
    [InlineData("""
        fn boom<N: usize>(): usize {
            return boom<N + 1>()
        }
        let x = boom<0>()
        """, SemanticAnalyzer.ComptimeError)]
    public void RejectsUnsupportedComptimeTypesAndInfiniteRecursionCleanly(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Theory]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        fn take(move r: Res) {}
        let a = Res{1}
        take(a)
        while (false) {
            a = Res{2}
        }
        print(a.id)
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        let x = 1
        let y = 2
        let r = &x
        while (false) {
            r = &y
        }
        x = 10
        print(*r)
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        fn consume(move r: Res): bool => false
        let r = Res{1}
        while (consume(r)) {
        }
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        const Res = struct {
            id: i32
            fn deinit() {}
        }
        fn take(move r: Res) {}
        let r = Res{1}
        for (let i = 0; i < 2; take(r)) {
        }
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        let x = 1
        let r = &mut x
        for (let i = 0; i < 2; i += 1) {
            let r2 = r
            *r2 += 1
        }
        """, SemanticAnalyzer.UseAfterMove)]
    [InlineData("""
        let a = 1
        let b = 2
        let r = &mut a
        for (let i = 0; i < 2; i += 1) {
            b = 20
            print(*r)
            r = &mut b
        }
        *r = 30
        """, SemanticAnalyzer.BorrowViolation)]
    [InlineData("""
        let a = 1
        let b = 2
        let r = &mut a
        for (let i = 0; i < 2; i += 1) {
            if (i == 1) {
                b = 20
            } else {
                r = &mut b
            }
        }
        *r = 30
        """, SemanticAnalyzer.BorrowViolation)]
    public void EnforcesLoopOwnershipAndBorrowSoundness(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void AllowsValidBorrowReassignmentInLoop()
    {
        const string source = """
            let a = 1
            let b = 2
            let r = &mut a
            for (let i = 0; i < 2; i += 1) {
                *r += 1
                r = &mut b
            }
            *r = 30
            """;

        Analyze.Ok(source);
    }

    [Theory]
    [InlineData("""
        const Err = error {
            Fail
        }
        fn mightFail(): Err!void {
            return Err.Fail
        }
        fn bad(fallback: &Err): &Err {
            mightFail() catch (err) {
                return &err
            }
            return fallback
        }
        """, SemanticAnalyzer.BorrowError)]
    [InlineData("""
        const Err = error {
            Fail
        }
        fn mightFail(): Err!void {
            return Err.Fail
        }
        fn bad(fallback: &Err) {
            let r = fallback
            mightFail() catch (err) {
                r = &err
            }
            print(*r)
        }
        """, SemanticAnalyzer.BorrowError)]
    public void RejectsEscapingBorrowOfCatchErrorVariable(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void ModuleLoaderDoesNotHijackBareStructFieldsWithTopLevelSymbols()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lib.lumen"] = """
                const x = 99

                pub const Box = struct {
                    x: i32

                    pub const fn get(): i32 => x
                    pub static fn getTopLevel(): i32 => x
                }
                """,
            ["main.lumen"] = """
                import { Box } from "./lib"

                let b = Box{42}
                print(b.get())
                print(Box.getTopLevel())
                """,
        };

        var loaded = ModuleLoader.Load(
            new SourceText("main.lumen", files["main.lumen"]),
            path => files.TryGetValue(path, out var content) ? content : null);
        Assert.True(loaded.Succeeded, string.Join("; ", loaded.Diagnostics.Select(d => $"{d.FilePath}: {d.Code} {d.Message}")));

        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));

        var ir = IrLowerer.Lower(analyzed.Program!);
        var writer = new StringWriter();
        var runResult = IrInterpreter.Run(ir, writer);
        Assert.Empty(runResult.Diagnostics);
        Assert.Equal("42\n99\n", writer.ToString());
    }

    [Fact]
    public void ArrayLengthLiteralFastPathWorksWithoutComptimeExecutorAndValidatesErrors()
    {
        var parsed = LumenParser.ParseProgram("let a: [4]i32 = [1, 2, 3, 4]");
        Assert.True(parsed.Succeeded);
        var analyzed = SemanticAnalyzer.Analyze(parsed.Program!, comptimeExecutor: null);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));

        Assert.Contains(SemanticAnalyzer.LiteralOutOfRange, Analyze.Codes("let a: [-1]i32 = []"));
        Assert.Contains(SemanticAnalyzer.LiteralOutOfRange, Analyze.Codes("let a: [99999999999999999999]i32 = []"));
        Assert.Contains(SemanticAnalyzer.TypeMismatch, Analyze.Codes("let a: [true]i32 = []"));
    }
}
