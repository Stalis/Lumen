using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class StructTests
{
    private const string Color = """
        const RGBColor = struct {
            r: u8
            g: u8
            b: u8

            static fn black(): RGBColor {
                return RGBColor{0, 0, 0}
            }

            fn addRed(a: u8) {
                self.r += a
            }
        }

        """;

    private static string Output(string body)
    {
        var (output, diagnostics) = Pipeline.Run(Color + body);
        Assert.Empty(diagnostics);
        return output;
    }

    private static string AdvancedFixture() => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "03_structs_advanced.lumen"));

    [Fact]
    public void AdvancedFixtureRunsWithoutOutput()
    {
        var (output, diagnostics) = Pipeline.Run(AdvancedFixture());
        Assert.Empty(diagnostics);
        Assert.Equal("", output);
    }

    [Fact]
    public void AdvancedFixtureConstructsAndUsesMethods()
    {
        var (output, diagnostics) = Pipeline.Run(AdvancedFixture() + """

            let v = Vector3.construct(3.0, 4.0, 12.0)
            print(v.getX())
            print(v.getY())
            print(v.getZ())
            print(v.length())
            let counter = Counter{0}
            counter.increment()
            print(counter.get())
            counter.set(7)
            print(counter.get())
            """);
        Assert.Empty(diagnostics);
        Assert.Equal("3.0\n4.0\n12.0\n13.0\n1\n7\n", output);
    }

    [Fact]
    public void SquareRootPreservesFloatTypesAndReturnsNaN()
    {
        var (output, diagnostics) = Pipeline.Run("""
            import std:math
            let x: f32 = sqrt(2.0)
            let y: f64 = sqrt(16.0)
            print(x)
            print(y)
            print(sqrt(-1.0))
            """);
        Assert.Empty(diagnostics);
        Assert.Equal("1.4142135\n4.0\nNaN\n", output);
    }

    [Fact]
    public void ConstructorInitializersRunOnceInSourceOrder()
    {
        var source = """
            fn value(x: i32): i32 {
                print(x)
                return x
            }
            const T = struct {
                x: i32
                y: i32
                fn construct(): y(value(2)), x(value(1)) {
                    x += 3
                }
            }
            let t = T.construct()
            print(t.x)
            print(t.y)
            """;
        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("2\n1\n4\n2\n", output);
    }

    [Fact]
    public void DeclarationFixtureRunsWithoutOutput()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "03_structs.lumen");
        var (output, diagnostics) = Pipeline.Run(File.ReadAllText(path));

        Assert.Empty(diagnostics);
        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TestDataProgramPrintsExpectedValues()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "03_structs_run.lumen");
        var (output, diagnostics) = Pipeline.Run(File.ReadAllText(path));

        Assert.Empty(diagnostics);
        Assert.Equal("255\n7\n8\n", output);
    }

    [Fact]
    public void MutatingMethodIsVisibleToCaller() =>
        Assert.Equal("30\n", Output("let c = RGBColor.black()\nc.addRed(10)\nc.addRed(20)\nprint(c.r)"));

    [Fact]
    public void LetCopiesStructs() =>
        Assert.Equal("0\n5\n", Output("let a = RGBColor.black()\nlet b = a\nb.g = 5\nprint(a.g)\nprint(b.g)"));

    [Fact]
    public void AssignmentCopiesStructs() =>
        Assert.Equal("0\n9\n", Output(
            "let a = RGBColor.black()\nlet b = RGBColor{1, 2, 3}\nb = a\nb.r = 9\nprint(a.r)\nprint(b.r)"));

    [Fact]
    public void StructArgumentsAreCopies() =>
        Assert.Equal("0\n1\n", Output(
            "fn touch(c: RGBColor): u8 {\n c.r = 1\n return c.r\n}\nlet a = RGBColor.black()\nlet r = touch(a)\nprint(a.r)\nprint(r)"));

    [Fact]
    public void ReturnedStructIsIndependentFromLocal() =>
        Assert.Equal("1\n1\n", Output(
            "fn make(): RGBColor {\n let c = RGBColor{1, 1, 1}\n return c\n}\nlet a = make()\nlet b = make()\nb.r = 2\nprint(a.r)\nprint(a.g)"));

    [Theory]
    [InlineData("c.r += 3", "13")]
    [InlineData("c.r -= 3", "7")]
    [InlineData("c.r *= 3", "30")]
    [InlineData("c.r /= 3", "3")]
    [InlineData("c.r = 42", "42")]
    public void FieldAssignmentOperators(string statement, string expected) =>
        Assert.Equal(expected + "\n", Output($"let c = RGBColor{{10, 0, 0}}\n{statement}\nprint(c.r)"));

    [Theory]
    [InlineData("x += 3", "13")]
    [InlineData("x -= 3", "7")]
    [InlineData("x *= 3", "30")]
    [InlineData("x /= 3", "3")]
    [InlineData("x = 42", "42")]
    public void VariableAssignmentOperators(string statement, string expected)
    {
        var (output, diagnostics) = Pipeline.Run($"let x = 10\n{statement}\nprint(x)");

        Assert.Empty(diagnostics);
        Assert.Equal(expected + "\n", output);
    }

    [Fact]
    public void FieldOverflowTrapsAtFieldWidth()
    {
        var (output, diagnostics) = Pipeline.Run(Color + "let c = RGBColor.black()\nc.addRed(200)\nc.addRed(56)\nprint(c.r)");

        Assert.Equal("", output);
        Assert.Equal("LUM2001", Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void FieldUnderflowTraps()
    {
        var (_, diagnostics) = Pipeline.Run(Color + "let c = RGBColor.black()\nc.r -= 1");

        Assert.Equal("LUM2001", Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void LoweringDumpIsStable()
    {
        var dump = IrPrinter.Print(Pipeline.Lower(Color));

        Assert.Equal(
            """
            main (registers: 0):
            RGBColor.black (registers: 4):
              r0: RGBColor = new struct(3)
              r1: u8 = const 0
              store r0.0 = r1
              r2: u8 = const 0
              store r0.1 = r2
              r3: u8 = const 0
              store r0.2 = r3
              ret r0
              ret
            RGBColor.addRed (registers: 4):
              r2: u8 = load r0.0
              r3: u8 = add r2, r1
              store r0.0 = r3
              ret

            """.ReplaceLineEndings("\n"),
            dump.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void NestedStructsAndSpanOfStructsDeepCopyAndMutateInPlace()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "05_generics.lumen");
        var source = File.ReadAllText(path) + """

            const Point = struct {
                x: i32
                y: i32

                fn move(dx: i32, dy: i32) {
                    x += dx
                    y += dy
                }
            }

            const Segment = struct {
                a: Point
                b: Point
            }

            let seg = Segment{Point{1, 2}, Point{3, 4}}
            let segCopy = seg
            segCopy.a.move(10, 20)
            let detached = seg.a
            detached.x = 99
            print(seg.a.x)
            print(segCopy.a.x)
            print(segCopy.a.y)

            let points = Span<Point, 2>{[Point{5, 6}, Point{7, 8}]}
            let pointsCopy = points
            pointsCopy.arr[0].move(1, 2)
            print(points.arr[0].x)
            print(pointsCopy.arr[0].x)
            print(pointsCopy.arr[0].y)
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("1\n11\n22\n5\n6\n8\n", output);
    }
}
