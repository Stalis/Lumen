using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class InterfaceTests
{
    private const string Declarations = """
        const CounterLike = interface {
            fn increment()
            const fn get(): i32
        }
        const Counter = struct {
            value: i32
            fn increment() { self.value += 1 }
            const fn get(): i32 => self.value
        }

        """;

    [Fact]
    public void FixtureRunsWithoutOutput()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "testdata", "04_interfaces.lumen");
        var (output, diagnostics) = Pipeline.Run(File.ReadAllText(path));
        Assert.Empty(diagnostics);
        Assert.Equal("", output);
    }

    [Fact]
    public void EmptyInterfacesCopyNumericValues()
    {
        var (output, diagnostics) = Pipeline.Run("""
            const Any = interface {}
            fn copy(x: Any): Any { return x }
            let integer: Any = 42
            let number: Any = 2.5
            let a = copy(integer)
            let b = copy(number)
            a = b
            """);
        Assert.Empty(diagnostics);
        Assert.Equal("", output);
    }

    [Fact]
    public void AssignmentCopiesInterfaceValues()
    {
        var (output, diagnostics) = Pipeline.Run(Declarations + """
            let a: CounterLike = Counter{1}
            let b: CounterLike = Counter{9}
            b = a
            b.increment()
            print(a.get())
            print(b.get())
            """);
        Assert.Empty(diagnostics);
        Assert.Equal("1\n2\n", output);
    }

    [Fact]
    public void ParametersReturnsAndWideningPreserveDynamicTypesAndCopies()
    {
        var source = Declarations + """
            const Getter = interface {
                const fn get(): i32
            }
            const Other = struct {
                value: i32
                const fn get(): i32 => self.value
            }
            fn bump(x: CounterLike): CounterLike {
                x.increment()
                return x
            }
            fn widen(x: CounterLike): Getter {
                return x
            }
            fn show(x: Getter) {
                print(x.get())
            }
            let a: CounterLike = Counter{4}
            let b = bump(a)
            print(a.get())
            print(b.get())
            let c: Getter = widen(b)
            show(c)
            let other: Getter = Other{9}
            show(other)
            """;
        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("4\n5\n5\n9\n", output);
    }

    [Fact]
    public void CopiesOwnIndependentStructValues()
    {
        var source = Declarations + """
            let original = Counter{0}
            let a: CounterLike = original
            let b = a
            a.increment()
            a.increment()
            b.increment()
            print(a.get())
            print(b.get())
            print(original.value)
            """;
        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("2\n1\n0\n", output);
        var ir = IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("boxinterface", ir);
        Assert.Contains("copyinterface", ir);
        Assert.Contains("callinterface", ir);
    }

    [Fact]
    public void BoolStringAndImplementsDispatchWork()
    {
        var source = """
            const Holdable = interface {
                const fn isHolding(): bool
            }
            const HasMaterial = interface {
                const fn material(): string
            }
            const Cube = struct {
                const fn isHolding(): bool {
                    return true
                }
            }
            const RubberDuck = struct implements Holdable, HasMaterial {
                const fn material(): string {
                    return "rubber"
                }
                const fn isHolding(): bool {
                    return false
                }
            }
            fn check(item: Holdable) {
                print(item.isHolding())
            }
            fn describe(item: HasMaterial) {
                print(item.material())
            }
            let cube: Holdable = Cube{}
            let duck: RubberDuck = RubberDuck{}
            let heldDuck: Holdable = duck
            let matDuck: HasMaterial = duck
            check(cube)
            check(heldDuck)
            describe(matDuck)
            print("line1\n\"quoted\"\\end")
            """;
        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("true\nfalse\nrubber\nline1\n\"quoted\"\\end\n", output);

        var ir = IrPrinter.Print(Pipeline.Lower(source));
        Assert.Contains("const true", ir);
        Assert.Contains("const false", ir);
        Assert.Contains("const \"rubber\"", ir);
    }
}
