namespace Lumen.Semantics.Tests;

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

    [Fact]
    public void AdvancedFixtureTypeChecks()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "03_structs_advanced.lumen");
        Analyze.Ok(File.ReadAllText(path));
    }

    [Fact]
    public void StructTestDataTypeChecks()
    {
        var program = Analyze.Ok(Color);

        Assert.Equal(["RGBColor.black", "RGBColor.addRed"], program.Functions.Select(f => f.Name));
        Assert.Equal("self", program.Functions[1].Parameters[0].Name);
        Assert.Equal("RGBColor", program.Functions[1].Parameters[0].Type.Name);
    }

    [Fact]
    public void LetInfersStructTypeAndFieldType()
    {
        var program = Analyze.Ok(Color + "let c = RGBColor.black()\nlet r = c.r");

        Assert.Equal("RGBColor", ((TypedLet)program.TopLevel[0]).Initializer.Type.Name);
        Assert.Equal("u8", ((TypedLet)program.TopLevel[1]).Initializer.Type.Name);
    }

    [Theory]
    [InlineData("let c = RGBColor.black()\nlet x = c.alpha", "LUM1030")]
    [InlineData("let c = RGBColor.black()\nc.fade()", "LUM1031")]
    [InlineData("RGBColor.fade()", "LUM1031")]
    [InlineData("let c = RGBColor{1, 2}", "LUM1032")]
    [InlineData("let c = RGBColor{256, 0, 0}", "LUM1005")]
    [InlineData("let c = RGBColor{1.5, 0, 0}", "LUM1020")]
    [InlineData("let c: Nope = RGBColor{0, 0, 0}", "LUM1008")]
    [InlineData("let c = Nope{1}", "LUM1008")]
    [InlineData("RGBColor.addRed(1)", "LUM1034")]
    [InlineData("let c = RGBColor.black()\nc.black()", "LUM1034")]
    [InlineData("RGBColor.black().addRed(1)", "LUM1033")]
    [InlineData("1 = 2", "LUM1033")]
    [InlineData("let c = RGBColor.black()\nc.addRed(1, 2)", "LUM1004")]
    [InlineData("let c = RGBColor.black()\nc.addRed(300)", "LUM1005")]
    [InlineData("let c = RGBColor.black()\nc.r = 300", "LUM1005")]
    [InlineData("let c = RGBColor.black()\nc.r = 1.5", "LUM1020")]
    [InlineData("let c = RGBColor.black()\nprint(c)", "LUM1035")]
    [InlineData("let c = RGBColor.black()\nlet d = c + c", "LUM1035")]
    [InlineData("let c = RGBColor.black()\nc += c", "LUM1035")]
    [InlineData("let c = RGBColor.black()\nlet d = -c", "LUM1035")]
    [InlineData("let c = RGBColor.black()\nlet x: u8 = c", "LUM1020")]
    [InlineData("print(self)", "LUM1037")]
    [InlineData("x = 1", "LUM1001")]
    public void InvalidStructUseReportsCode(string body, string code) =>
        Assert.Contains(code, Analyze.Codes(Color + body));

    [Theory]
    [InlineData("sqrt(1.0)", "LUM1003")]
    [InlineData("import std:nope", "LUM1040")]
    [InlineData("import std:math\nimport std:math", "LUM1040")]
    [InlineData("import std:math\nsqrt(1)", "LUM1020")]
    [InlineData("import std:math\nsqrt()", "LUM1004")]
    [InlineData("import std:math\nlet sqrt = 1", "LUM1006")]
    [InlineData("import std:math\nfn sqrt() {}", "LUM1006")]
    [InlineData("import std:math\nsqrt(1.0, 2.0)", "LUM1004")]
    [InlineData("import std:math\nlet x: i32 = 1\nsqrt(x)", "LUM1020")]
    public void InvalidMathImportsAndCallsAreDiagnosed(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Theory]
    [InlineData("const fn f() {\n x = 1\n}")]
    [InlineData("const fn f() {\n self.x += 1\n}")]
    [InlineData("const fn f() {\n self.g()\n}\n fn g() {}")]
    [InlineData("const static fn f() {}")]
    [InlineData("const fn construct(): x(1) {}")]
    public void ConstReceiverViolationsAreDiagnosed(string method) =>
        Assert.Contains("LUM1041", Analyze.Codes("const T = struct {\n x: i32\n" + method + "\n}"));

    [Fact]
    public void BareFieldsResolveAfterParametersAndLocals()
    {
        var program = Analyze.Ok("const T = struct {\n x: i32\n fn f(x: i32): i32 {\n return x\n }\n fn g(): i32 {\n return x\n }\n}");
        Assert.IsType<TypedName>(((TypedReturn)program.Functions[0].Body[0]).Value);
        Assert.IsType<TypedField>(((TypedReturn)program.Functions[1].Body[0]).Value);
    }

    [Fact]
    public void ExpressionReturnInferenceHandlesForwardMethodReferences()
    {
        var program = Analyze.Ok("const T = struct {\n x: f32\n fn a() => self.b()\n fn b() => x\n}");
        Assert.All(program.Functions, function => Assert.Equal(LumenType.F32, function.ReturnType));
    }

    [Fact]
    public void ExpressionReturnInferenceRejectsCycles() =>
        Assert.Contains("LUM1042", Analyze.Codes("const T = struct {\n fn a() => self.b()\n fn b() => self.a()\n}"));

    [Theory]
    [InlineData("x(1)", "LUM1043")]
    [InlineData("x(1), x(2), y(3)", "LUM1036")]
    [InlineData("x(1), z(2), y(3)", "LUM1030")]
    [InlineData("x(1.0), y(2)", "LUM1020")]
    [InlineData("x(self.x), y(2)", "LUM1037")]
    public void InvalidConstructorInitializersAreDiagnosed(string initializers, string code) =>
        Assert.Contains(code, Analyze.Codes("const T = struct {\n x: i32\n y: i32\n fn construct(): " + initializers + " {}\n}"));

    [Theory]
    [InlineData("T.construct()", "LUM1004")]
    [InlineData("T.construct(1.0)", "LUM1020")]
    [InlineData("let t = T{1}\nt.construct(2)", "LUM1034")]
    public void ConstructorCallsAreChecked(string call, string code) =>
        Assert.Contains(code, Analyze.Codes("const T = struct {\n x: i32\n fn construct(n: i32): x(n) {}\n}\n" + call));

    [Fact]
    public void ConstMethodCanMutateAnIndependentCopy()
    {
        Analyze.Ok("const T = struct {\n x: i32\n fn change() {\n x = 2\n }\n const fn f() {\n let copy = self\n copy.change()\n }\n}");
    }

    [Fact]
    public void BareFieldOutsideInstanceMethodIsUnknown() =>
        Assert.Contains("LUM1001", Analyze.Codes("const T = struct {\n x: i32\n static fn f() => x\n}"));

    [Theory]
    [InlineData("static fn construct(): x(1) {}")]
    [InlineData("fn construct(): i32 : x(1) {}")]
    [InlineData("fn construct(): x(1) { return }")]
    [InlineData("fn construct() {}")]
    public void InvalidConstructorsAreDiagnosed(string method) =>
        Assert.Contains("LUM1043", Analyze.Codes("const T = struct {\n x: i32\n" + method + "\n}"));

    [Fact]
    public void ConstructorFactoryHasStructReturnType()
    {
        var program = Analyze.Ok("const T = struct {\n x: i32\n fn construct(value: i32): x(value) {}\n}\nlet t = T.construct(1)");
        Assert.Equal("T", program.Functions[0].ReturnType.Name);
    }

    [Fact]
    public void SelfCannotBeReassigned() =>
        Assert.Contains("LUM1033", Analyze.Codes("const T = struct {\n a: u8\n fn f() {\n self = T{1}\n }\n}"));

    [Fact]
    public void SelfIsUnavailableInStaticMethodsAndFunctions()
    {
        Assert.Contains("LUM1037", Analyze.Codes("const T = struct {\n a: u8\n static fn f(): u8 {\n return self.a\n }\n}"));
        Assert.Contains("LUM1037", Analyze.Codes("fn f(): u8 {\n return self.a\n}"));
    }

    [Theory]
    [InlineData("const T = struct {\n a: u8\n}\nconst T = struct {\n b: u8\n}", "LUM1002")]
    [InlineData("const i32 = struct {\n a: u8\n}", "LUM1002")]
    [InlineData("const T = struct {\n a: u8\n a: u8\n}", "LUM1036")]
    [InlineData("const T = struct {\n fn f() {\n}\n fn f() {\n}\n}", "LUM1036")]
    [InlineData("const T = struct {\n a: Nope\n}", "LUM1008")]
    [InlineData("const A = struct {\n b: B\n}\nconst B = struct {\n a: A\n}", "LUM1035")]
    [InlineData("const Node = struct {\n next: Node\n}", "LUM1035")]
    [InlineData("const Ring = struct {\n items: [1]Ring\n}", "LUM1035")]
    [InlineData("const I = interface {}\nconst T = struct {\n i: I\n}", "LUM1035")]
    [InlineData("fn f() {\n const T = struct {\n a: u8\n }\n}", "LUM1012")]
    public void InvalidDeclarationsReportCode(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void StructValuesCanBeParametersAndReturnValues()
    {
        var program = Analyze.Ok(Color + "fn same(c: RGBColor): RGBColor {\n return c\n}\nlet d = same(RGBColor.black())\nlet e: RGBColor = d");

        Assert.Equal("RGBColor", ((TypedLet)program.TopLevel[^1]).Initializer.Type.Name);
    }

    [Fact]
    public void DifferentStructsAreDifferentTypes() =>
        Assert.Contains("LUM1020", Analyze.Codes(
            "const A = struct {\n x: u8\n}\nconst B = struct {\n x: u8\n}\nlet a: A = B{1}"));

    [Fact]
    public void NestedStructsAndConstViolationsAreChecked()
    {
        Analyze.Ok("""
            const Point = struct {
                x: i32
                y: i32

                fn shift(dx: i32) {
                    x += dx
                }
            }
            const Line = struct {
                start: Point
                end: Point

                fn shiftStart(dx: i32) {
                    start.shift(dx)
                }
            }
            let l = Line{Point{0, 0}, Point{10, 20}}
            l.shiftStart(5)
            """);

        Assert.Contains("LUM1041", Analyze.Codes("""
            const Point = struct {
                x: i32
                fn shift(dx: i32) {
                    x += dx
                }
            }
            const Line = struct {
                start: Point
                const fn bad() {
                    start.shift(1)
                }
            }
            """));
    }
}
