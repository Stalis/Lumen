using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;

namespace Lumen.Parser.Tests;

public class ExternParserTests
{
    [Fact]
    public void ParsesExternCBlockWithDirectivesAndFunctions()
    {
        const string source = """
            extern "C" {
                header "<math.h>"
                link "m"

                pub fn sin(x: f64): f64
                fn abs(x: i32): i32 as "abs"
            }
            """;

        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var block = Assert.IsType<ExternBlockDeclaration>(Assert.Single(result.Program!.Statements));
        Assert.Equal("C", block.Abi);
        Assert.Equal(2, block.Directives.Count);
        Assert.Equal(("header", "<math.h>"), (block.Directives[0].Key, block.Directives[0].Value));
        Assert.Equal(("link", "m"), (block.Directives[1].Key, block.Directives[1].Value));
        Assert.Equal(2, block.Functions.Count);
        Assert.True(block.Functions[0].IsPublic);
        Assert.Equal("sin", block.Functions[0].Name);
        Assert.Null(block.Functions[0].NativeBinding);
        Assert.Equal("abs", block.Functions[1].NativeBinding);
    }

    [Fact]
    public void ParsesExternCppBlockWithOpaqueOwnedTypesAndGenericTemplates()
    {
        const string source = """
            extern "C++" {
                header "<entt/entt.hpp>"

                pub type Entity = "entt::entity"
                pub owned type Registry = "entt::registry"

                pub fn newRegistry(): Registry as "entt::registry()"
                pub fn emplace<T: type>(reg: &mut Registry, e: Entity, move val: T): &mut T as "{0}.emplace<{T}>({1}, std::move({2}))"
            }
            """;

        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var block = Assert.IsType<ExternBlockDeclaration>(Assert.Single(result.Program!.Statements));
        Assert.Equal("C++", block.Abi);
        Assert.Equal(2, block.Types.Count);
        Assert.False(block.Types[0].IsOwned);
        Assert.Equal("entt::entity", block.Types[0].NativeName);
        Assert.True(block.Types[1].IsOwned);
        Assert.Equal("entt::registry", block.Types[1].NativeName);
        Assert.Equal(2, block.Functions.Count);
        Assert.Equal(4, block.Functions[1].Parameters.Count);
        Assert.True(block.Functions[1].Parameters[0].IsComptime);
        Assert.True(block.Functions[1].Parameters[3].IsMove);
        Assert.Equal("{0}.emplace<{T}>({1}, std::move({2}))", block.Functions[1].NativeBinding);
    }

    [Fact]
    public void ParsesSingleLinePubExternAndCustomLanguageProviders()
    {
        const string source = """
            pub extern "C" fn puts(s: string): i32
            pub extern "C++" owned type Handle = "my::Handle"
            extern "Python" {
                module "math"
                pub fn factorial(n: i32): i32
            }
            """;

        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal(3, result.Program!.Statements.Count);

        var first = Assert.IsType<ExternBlockDeclaration>(result.Program.Statements[0]);
        Assert.Equal("C", first.Abi);
        Assert.True(Assert.Single(first.Functions).IsPublic);

        var second = Assert.IsType<ExternBlockDeclaration>(result.Program.Statements[1]);
        Assert.Equal("C++", second.Abi);
        var handle = Assert.Single(second.Types);
        Assert.True(handle.IsPublic);
        Assert.True(handle.IsOwned);

        var third = Assert.IsType<ExternBlockDeclaration>(result.Program.Statements[2]);
        Assert.Equal("Python", third.Abi);
        Assert.Equal(("module", "math"), (third.Directives[0].Key, third.Directives[0].Value));
        Assert.Contains("(extern \"Python\" (dir module \"math\") (pub fn factorial (n:i32) i32))", AstPrinter.Print(third));
    }

    [Fact]
    public void RejectsNestedExternInsideFunction()
    {
        const string source = """
            fn f() {
                extern "C" fn abs(x: i32): i32
            }
            """;

        var result = LumenParser.ParseProgram(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == "LUM0002" && d.Message.Contains("top-level"));
    }
}
