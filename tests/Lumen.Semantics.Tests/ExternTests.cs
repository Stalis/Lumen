using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.Semantics;

namespace Lumen.Semantics.Tests;

public class ExternTests
{
    private sealed class MockPythonSemanticsProvider : IExternSemanticsProvider
    {
        public string Abi => "Python";
        public bool SupportsGenerics => false;

        public void ValidateDirective(ExternDirective directive, Action<string, string, TextSpan> report)
        {
            if (directive.Key is not ("module" or "venv"))
                report(SemanticAnalyzer.ExternError, $"Unknown Python directive '{directive.Key}'.", directive.Span);
        }

        public void ValidateType(ExternTypeInfo type, TextSpan span, Action<string, string, TextSpan> report) { }

        public void ValidateFunction(ExternFunctionInfo function, TextSpan span, Action<string, string, TextSpan> report)
        {
            if (function.ParameterTypes.Any(p => !p.IsInteger && !p.IsString && !p.IsExtern))
                report(SemanticAnalyzer.ExternTypeError, "MockPython only supports integers, strings, and PyObject.", span);
        }
    }

    [Fact]
    public void ValidatesExternCAndExternCppBlocksWithGenerics()
    {
        const string source = """
            extern "C" {
                header "<math.h>"
                link "m"
                fn sin(x: f64): f64
            }

            const Position = struct {
                x: f32
                y: f32
            }

            extern "C++" {
                header "<entt/entt.hpp>"
                type Entity = "entt::entity"
                owned type Registry = "entt::registry"

                fn newRegistry(): Registry as "entt::registry()"
                fn create(reg: &mut Registry): Entity as "{0}.create()"
                fn emplace<T: type>(reg: &mut Registry, e: Entity, val: T): &mut T as "{0}.emplace<{T}>({1}, {2})"
                fn get<T: type>(reg: &mut Registry, e: Entity): &mut T as "{0}.get<{T}>({1})"
            }

            let y = sin(1.0)
            let reg = newRegistry()
            let e = create(&mut reg)
            let p = emplace<Position>(&mut reg, e, Position{1.0, 2.0})
            p.x = 3.0
            let p2 = get<Position>(&mut reg, e)
            let x = p2.x
            """;

        var program = Analyze.Ok(source);
        Assert.NotNull(program.ExternTypes);
        Assert.Equal(2, program.ExternTypes!.Count);
        Assert.NotNull(program.ExternFunctions);
        Assert.Equal(5, program.ExternFunctions!.Count);
        Assert.Equal("emplace<Position>", program.ExternFunctions[3].Name);
        Assert.Equal("get<Position>", program.ExternFunctions[4].Name);
    }

    [Fact]
    public void OwnedExternTypeEnforcesMoveAndBorrowSafety()
    {
        const string useAfterMove = """
            extern "C++" {
                owned type Registry = "entt::registry"
                fn newRegistry(): Registry as "entt::registry()"
                fn take(move r: Registry) as "consume({0})"
            }
            let r = newRegistry()
            take(r)
            take(r)
            """;
        Assert.Contains(SemanticAnalyzer.UseAfterMove, Analyze.Codes(useAfterMove));

        const string danglingReturn = """
            const Position = struct { x: f32 }
            extern "C++" {
                type Entity = "entt::entity"
                owned type Registry = "entt::registry"
                fn newRegistry(): Registry as "entt::registry()"
                fn create(reg: &mut Registry): Entity as "{0}.create()"
                fn get<T: type>(reg: &mut Registry, e: Entity): &mut T as "{0}.get<{T}>({1})"
            }
            fn bad(): &mut Position {
                let reg = newRegistry()
                let e = create(&mut reg)
                return get<Position>(&mut reg, e)
            }
            """;
        Assert.Contains(SemanticAnalyzer.BorrowError, Analyze.Codes(danglingReturn));

        const string aliasWhileBorrowed = """
            const Position = struct { x: f32 }
            extern "C++" {
                type Entity = "entt::entity"
                owned type Registry = "entt::registry"
                fn newRegistry(): Registry as "entt::registry()"
                fn create(reg: &mut Registry): Entity as "{0}.create()"
                fn get<T: type>(reg: &mut Registry, e: Entity): &mut T as "{0}.get<{T}>({1})"
            }
            let reg = newRegistry()
            let e = create(&mut reg)
            let p = get<Position>(&mut reg, e)
            let e2 = create(&mut reg)
            p.x = 5.0
            """;
        Assert.Contains(SemanticAnalyzer.BorrowViolation, Analyze.Codes(aliasWhileBorrowed));
    }

    [Fact]
    public void RejectsUnknownAbiDirectivesTemplatesInCAndBadPlaceholders()
    {
        Assert.Contains(SemanticAnalyzer.ExternError, Analyze.Codes("extern \"Rust\" { fn foo() }"));
        Assert.Contains(SemanticAnalyzer.ExternError, Analyze.Codes("extern \"C\" { module \"foo\"\n fn bar() }"));
        Assert.Contains(SemanticAnalyzer.ExternTypeError, Analyze.Codes("extern \"C\" { fn generic<T: type>(x: T) }"));
        Assert.Contains(SemanticAnalyzer.ExternTypeError, Analyze.Codes("extern \"C\" { fn bad(x: i32): i32 as \"{0} + 1\" }"));
        Assert.Contains(SemanticAnalyzer.ExternTypeError, Analyze.Codes("extern \"C++\" { fn bad(x: i32): i32 as \"{5}\" }"));
        Assert.Contains(SemanticAnalyzer.ExternTypeError, Analyze.Codes("extern \"C++\" { fn bad<T: type>(x: T): T as \"{U}({0})\" }\nlet a = bad<i32>(1)"));
    }

    [Fact]
    public void CustomExternSemanticsProviderPlugsInWithoutCompilerChanges()
    {
        const string source = """
            extern "Python" {
                module "math"
                owned type PyObject = "PyObject*"
                fn factorial(n: i32): i32
            }
            let r = factorial(5)
            """;

        var parsed = LumenParser.ParseProgram(source);
        Assert.True(parsed.Succeeded);
        var registry = ExternSemanticsRegistry.Default.With(new MockPythonSemanticsProvider());
        var analyzed = SemanticAnalyzer.Analyze(parsed.Program!, externRegistry: registry);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => d.Message)));
        Assert.Single(analyzed.Program!.ExternFunctions!);
        Assert.Equal("Python", analyzed.Program.ExternFunctions![0].Abi);
    }

    [Fact]
    public void ModuleLoaderExportsManglesAndTreeShakesExternBlocks()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["c_math.lumen"] = """
                extern "C" {
                    header "<math.h>"
                    link "m"
                    pub fn c_sin(x: f64): f64 as "sin"
                    pub fn c_unused(x: f64): f64 as "cos"
                }
                """,
            ["main.lumen"] = """
                import { c_sin } from "./c_math"
                let r = c_sin(1.0)
                """,
        };

        var loaded = ModuleLoader.Load(new SourceText("main.lumen", files["main.lumen"]), p => files.GetValueOrDefault(p));
        Assert.True(loaded.Succeeded, string.Join("; ", loaded.Diagnostics.Select(d => d.Message)));
        Assert.Equal(1, loaded.ShakenDeclarationCount);

        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, moduleFilePaths: loaded.ModuleFilePaths);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => d.Message)));
        var extFn = Assert.Single(analyzed.Program!.ExternFunctions!);
        Assert.Equal("sin", extFn.NativeBinding);
    }

    [Theory]
    [InlineData("""
        extern "C" {
            bogus "x"
            fn f()
        }
        """, SemanticAnalyzer.ExternError)]
    [InlineData("""
        extern "C" {
            header "   "
            fn f()
        }
        """, SemanticAnalyzer.ExternError)]
    [InlineData("""
        extern "C" {
            type Handle = "  "
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C" {
            fn f() as "  "
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        const Owned = struct {
            x: i32
            fn deinit() {}
        }
        extern "C" {
            fn f(o: Owned)
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            bogus "x"
            fn f()
        }
        """, SemanticAnalyzer.ExternError)]
    [InlineData("""
        extern "C++" {
            std ""
            fn f()
        }
        """, SemanticAnalyzer.ExternError)]
    [InlineData("""
        extern "C++" {
            type Handle = ""
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            fn f() as ""
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            fn f(x: i32) as "foo({0"
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            fn f(x: i32) as "foo({})"
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            fn f(x: i32) as "foo({2})"
        }
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            fn f<T: type>(x: T) as "foo<{U}>({0})"
        }
        f<i32>(1)
        """, SemanticAnalyzer.ExternTypeError)]
    [InlineData("""
        extern "C++" {
            fn f(x: i32) as "foo({0}})"
        }
        """, SemanticAnalyzer.ExternTypeError)]
    public void ExternValidationRejectsInvalidDirectivesTypesAndBindings(string source, string expectedCode)
    {
        var result = Analyze.Run(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == expectedCode);
    }

    [Fact]
    public void CppExternAcceptsEscapedBracesInTemplateBinding()
    {
        const string source = """
            extern "C++" {
                fn make_pair(x: i32): i32 as "({{ {0} }}, 0).first"
            }
            let r = make_pair(42)
            """;

        var result = Analyze.Run(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
    }
}
