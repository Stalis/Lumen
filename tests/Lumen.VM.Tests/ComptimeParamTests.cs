using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class ComptimeParamTests
{
    [Fact]
    public void GenericFunctionAndMethodSyntaxDesugarsToComptimeParameters()
    {
        var parsed = LumenParser.ParseProgram("""
            fn swap<T: type>(a: &mut T, b: &mut T) {
                let tmp = *a
                *a = *b
                *b = tmp
            }
            """);
        Assert.True(parsed.Succeeded, string.Join("; ", parsed.Diagnostics.Select(d => d.Message)));
        Assert.StartsWith("(fn swap (comptime T:type a:&mut T b:&mut T) void", AstPrinter.Print(parsed.Program!));
    }

    [Fact]
    public void ComptimeParamsSupportExplicitCallsSugarAndNonTypeValues()
    {
        const string source = """
            fn swap(comptime T: type, a: &mut T, b: &mut T) {
                let tmp = *a
                *a = *b
                *b = tmp
            }

            fn scale(x: i32, comptime factor: i32): i32 => x * factor

            let a = 1
            let b = 2
            swap(i32, &mut a, &mut b)
            print(a)
            print(b)

            swap<i32>(&mut a, &mut b)
            print(a)
            print(b)

            print(scale(7, 3))
            print(scale(7, 5))
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("2\n1\n1\n2\n21\n35\n", output);

        var ir = IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("swap<i32>", ir);
        Assert.Contains("scale<3>", ir);
        Assert.Contains("scale<5>", ir);
    }

    [Fact]
    public void InfersTypeAndArrayLengthComptimeParametersFromArguments()
    {
        const string source = """
            fn swap<T: type>(a: &mut T, b: &mut T) {
                let tmp = *a
                *a = *b
                *b = tmp
            }

            fn first<T: type, N: usize>(arr: [N]T): T {
                return arr[0]
            }

            fn arrayLen<T: type, N: usize>(arr: [N]T): usize {
                return N
            }

            let x = 10
            let y = 20
            swap(&mut x, &mut y)
            print(x)
            print(y)

            let xs: [3]i32 = [42, 43, 44]
            print(first(xs))
            print(arrayLen(xs))

            let ys: [2]bool = [true, false]
            print(first(ys))
            print(arrayLen(ys))
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("20\n10\n42\n3\ntrue\n2\n", output);
    }

    [Fact]
    public void GenericInstanceAndStaticMethodsMonomorphizeCleanly()
    {
        const string source = """
            const Adder = struct {
                base: i32

                const fn plus<comptime_unused: i32>(x: i32): i32 {
                    return self.base + x + comptime_unused
                }

                static fn pick<T: type>(a: T, b: T): T {
                    return b
                }
            }

            let a = Adder{100}
            print(a.plus<10>(5))
            print(a.plus(20, 3))
            print(Adder.pick<i32>(1, 9))
            print(Adder.pick("no", "yes"))
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("115\n123\n9\nyes\n", output);
    }

    [Fact]
    public void GenericFunctionsRunOwnershipInferenceAndDeinitWithoutExtraMove()
    {
        const string source = """
            const Guard = struct {
                id: i32

                fn deinit() {
                    print(self.id)
                }
            }

            fn peek<T: type>(x: T): i32 {
                return x.id
            }

            let g = Guard{7}
            print(peek(g))
            print(g.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("7\n7\n7\n", output);
    }

    [Fact]
    public void GenericCallsDoNotBreakLessThanComparisons()
    {
        const string source = """
            const Box = struct {
                len: i32
            }

            let a = 1
            let b = 2
            let box = Box{3}
            print(a < b)
            print(box.len < 10)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("true\ntrue\n", output);
    }

    [Fact]
    public void RejectsInvalidComptimeParameterUsage()
    {
        const string runtimeArg = """
            fn scale(x: i32, comptime k: i32): i32 => x * k
            let n = 3
            print(scale(5, n))
            """;
        Assert.Contains(Pipeline.LowerResult(runtimeArg).Diagnostics, d => d.Code is SemanticAnalyzer.UnknownName or SemanticAnalyzer.ComptimeError);

        const string ifaceParam = """
            const Bad = interface {
                fn f(comptime T: type, x: T)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(ifaceParam).Diagnostics, d => d.Code == SemanticAnalyzer.ComptimeError);

        const string deinitParam = """
            const Bad = struct {
                fn deinit(comptime T: type) {}
            }
            """;
        Assert.Contains(Pipeline.LowerResult(deinitParam).Diagnostics, d => d.Code == SemanticAnalyzer.ComptimeError);

        const string conflictInference = """
            fn same<T: type>(a: T, b: T): T => a
            let x: i32 = 1
            let y: f64 = 2.0
            print(same(x, y))
            """;
        Assert.Contains(Pipeline.LowerResult(conflictInference).Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);

        const string missingNonType = """
            fn scale(x: i32, comptime k: i32): i32 => x * k
            print(scale(5))
            """;
        Assert.Contains(Pipeline.LowerResult(missingNonType).Diagnostics, d => d.Code == SemanticAnalyzer.WrongArgumentCount);
    }
}
