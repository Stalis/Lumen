namespace Lumen.Semantics.Tests;

public class ComptimeTests
{
    [Fact]
    public void ComptimeFunctionsReturnCachedTypesAndValues()
    {
        const string source = """
            comptime fn Double(n: usize): usize {
                return n * 2
            }

            comptime fn MyType(T: type): type {
                return interface {
                    const fn foo(): T
                }
            }

            comptime fn Span(T: type, Length: usize): type {
                return struct {
                    arr: [Length]T

                    pub const fn get(index: usize): !T {
                        if (index >= Length) {
                            return error.IndexOutOfBounds
                        }
                        return arr[index]
                    }

                    pub const fn length(): usize {
                        return Length
                    }
                }
            }

            const IntBox = struct {
                const fn foo(): i32 => 42
            }

            let arr: [Double(2)]i32 = [1, 2, 3, 4]
            let a: Span(i32, 4) = Span(i32, 4){arr}
            let b: Span(i32, 4) = a
            let boxed: MyType(i32) = IntBox{}
            let n: usize = Double(3)
            """;

        var program = Analyze.Ok(source);
        var aType = ((TypedLet)program.TopLevel[1]).Initializer.Type;
        var bType = ((TypedLet)program.TopLevel[2]).Initializer.Type;
        Assert.Same(aType.Struct, bType.Struct);
        Assert.Equal("Span<i32, 4>", aType.Name);
        Assert.Equal("MyType<i32>", ((TypedLet)program.TopLevel[3]).Initializer.Type.Name);
        Assert.Equal(6, Assert.IsType<TypedInt>(((TypedLet)program.TopLevel[4]).Initializer).Value);
    }

    [Fact]
    public void ComptimeSupportsTypeBranchingAndDistinctInstantiations()
    {
        const string source = """
            comptime fn Pick(T: type): type {
                if (T == i32) {
                    return struct {
                        value: i32
                    }
                } else {
                    return struct {
                        text: string
                    }
                }
            }

            let a: Pick(i32) = Pick(i32){1}
            let b: Pick(string) = Pick(string){"hi"}
            let c: Pick(i32) = a
            """;

        var program = Analyze.Ok(source);
        Assert.NotSame(
            ((TypedLet)program.TopLevel[0]).Initializer.Type.Struct,
            ((TypedLet)program.TopLevel[1]).Initializer.Type.Struct);
        Assert.Same(
            ((TypedLet)program.TopLevel[0]).Initializer.Type.Struct,
            ((TypedLet)program.TopLevel[2]).Initializer.Type.Struct);
    }

    [Theory]
    [InlineData("let x: type = i32", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(T: type) {}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("comptime fn F(): type { return struct {} }\nlet x = F()", SemanticAnalyzer.TypeMismatch)]
    [InlineData("comptime fn Boom(n: usize): usize { return Boom(n + 1) }\nlet x: usize = Boom(0)", SemanticAnalyzer.ComptimeDepthExceeded)]
    [InlineData("comptime fn Bad(n: usize): usize { print(n)\n return n }\nlet x: usize = Bad(1)", SemanticAnalyzer.ComptimeError)]
    [InlineData("fn sideEffect(n: usize): usize { print(n)\n return n }\nlet a: [sideEffect(2)]i32 = [1, 2]", SemanticAnalyzer.ComptimeError)]
    [InlineData("comptime fn MyType(T: type): type {\n return interface {\n const fn foo(): T\n }\n}\nconst Bad = struct implements MyType {}\n", SemanticAnalyzer.UnknownType)]
    public void RejectsInvalidComptimeUsage(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void GenericFixtureAnalyzesAndMatchesComptimeCallIdentity()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "05_generics.lumen");
        var fixture = File.ReadAllText(path);
        Assert.Empty(Analyze.Codes(fixture));

        var program = Analyze.Ok(fixture + """

            let a: Span<i32, 4> = Span<i32, 4>{[1, 2, 3, 4]}
            let b: Span(i32, 4) = a
            let c: Span<i32, 2> = Span<i32, 2>{[5, 6]}
            """);

        Assert.Same(((TypedLet)program.TopLevel[0]).Initializer.Type.Struct, ((TypedLet)program.TopLevel[1]).Initializer.Type.Struct);
        Assert.NotSame(((TypedLet)program.TopLevel[0]).Initializer.Type.Struct, ((TypedLet)program.TopLevel[2]).Initializer.Type.Struct);
    }

    [Fact]
    public void TopLevelConstSupportsConstantsAndTypeAliases()
    {
        const string source = """
            const Size = 4
            const Bytes = [Size]u8
            const Point = struct {
                x: i32
                y: i32
            }
            const PointAlias = Point
            const Holder = struct {
                data: Bytes
            }

            let h = Holder{[1, 2, 3, 4]}
            let p: PointAlias = Point{1, 2}
            let q: Point = p
            let n: i32 = Size
            """;

        var program = Analyze.Ok(source);
        Assert.Equal("[4]u8", ((TypedLet)program.TopLevel[0]).Initializer.Type.Struct!.Fields[0].Type.Name);
        Assert.Same(
            ((TypedLet)program.TopLevel[1]).Initializer.Type.Struct,
            ((TypedLet)program.TopLevel[2]).Initializer.Type.Struct);
        Assert.Equal(4, Assert.IsType<TypedInt>(((TypedLet)program.TopLevel[3]).Initializer).Value);
    }

    [Fact]
    public void PureFunctionsAndComptimeStructsExecuteOnSharedInterpreter()
    {
        const string source = """
            const BufferConfig = struct {
                size: usize
                doubled: bool

                const fn capacity(): usize {
                    if (doubled) {
                        return size * 2
                    }
                    return size
                }
            }

            fn pureAdd(a: usize, b: usize): usize {
                return a + b
            }

            comptime fn MakeBuffer(T: type, cfg: BufferConfig): type {
                return struct {
                    data: [cfg.capacity()]T

                    const fn cap(): usize {
                        return cfg.capacity()
                    }
                }
            }

            const Cfg = BufferConfig{3, true}
            const Buf = MakeBuffer(i32, Cfg)
            let arr: [pureAdd(2, 4)]i32 = [1, 2, 3, 4, 5, 6]
            let b: Buf = Buf{arr}
            """;

        var program = Analyze.Ok(source);
        Assert.Equal("[6]i32", ((TypedLet)program.TopLevel[0]).Initializer.Type.Name);
        Assert.Equal("[6]i32", ((TypedLet)program.TopLevel[1]).Initializer.Type.Struct!.Fields[0].Type.Name);
    }

    [Theory]
    [InlineData("comptime fn Bad(T: type): string { return T.bogus }\nconst X = Bad(i32)", SemanticAnalyzer.UnknownField)]
    [InlineData("comptime fn Bad(T: type): string { return T.missing() }\nconst X = Bad(i32)", SemanticAnalyzer.UnknownMethod)]
    [InlineData("comptime fn Bad(T: type): string { return T.fieldName() }\nconst X = Bad(i32)", SemanticAnalyzer.WrongArgumentCount)]
    [InlineData("comptime fn Bad(T: type): string { return T.fieldName(\"x\") }\nconst X = Bad(i32)", SemanticAnalyzer.TypeMismatch)]
    [InlineData("comptime fn Bad(T: type): type { return T.elementType() }\nconst X = Bad(i32)", SemanticAnalyzer.ComptimeError)]
    [InlineData("comptime fn Bad(T: type): type { return T.payloadType() }\nconst X = Bad(i32)", SemanticAnalyzer.ComptimeError)]
    public void RejectsInvalidTypeMetadataQueries(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Theory]
    [InlineData("const A = [2]&i32", SemanticAnalyzer.StructNotSupported)]
    [InlineData("const A = [2]&mut i32", SemanticAnalyzer.StructNotSupported)]
    [InlineData("fn f(x: [2]&i32) {}", SemanticAnalyzer.StructNotSupported)]
    [InlineData("fn f(x: shared void) {}", SemanticAnalyzer.UnknownType)]
    [InlineData("fn f(x: weak void) {}", SemanticAnalyzer.UnknownType)]
    [InlineData("const S = struct { x: !&i32 }", SemanticAnalyzer.StructNotSupported)]
    [InlineData("const A = [2]!&mut i32", SemanticAnalyzer.StructNotSupported)]
    [InlineData("const Foo = struct {}\nfn Foo() {}", SemanticAnalyzer.DuplicateName)]
    public void RejectsInvalidComptimeResolvedTypesAndTypeFunctionCollisions(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void FormatKeyDistinguishesNumericTypes()
    {
        var i32Val = new ComptimeValue.IntValue(4, LumenType.I32);
        var i64Val = new ComptimeValue.IntValue(4, LumenType.I64);
        var usizeVal = new ComptimeValue.IntValue(4, LumenType.Usize);
        var f32Val = new ComptimeValue.FloatValue(1.5, LumenType.F32);
        var f64Val = new ComptimeValue.FloatValue(1.5, LumenType.F64);

        Assert.NotEqual(i32Val.FormatKey(), i64Val.FormatKey());
        Assert.NotEqual(i32Val.FormatKey(), usizeVal.FormatKey());
        Assert.NotEqual(i64Val.FormatKey(), usizeVal.FormatKey());
        Assert.NotEqual(f32Val.FormatKey(), f64Val.FormatKey());

        Assert.Equal("4", i32Val.FormatDisplay());
        Assert.Equal("1.5", f32Val.FormatDisplay());
    }
}
