using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Xunit;

namespace Lumen.Parser.Tests;

public class ComptimeParserTests
{
    [Fact]
    public void ParsesComptimeFunctionReturningStructAndInterface()
    {
        const string source = """
            comptime fn MyType(T: type): type {
                return interface {
                    fn foo(): T
                }
            }

            comptime fn Span(T: type, Length: usize): type {
                return struct {
                    arr: [Length]T
                }
            }

            let x: MyType(i32) = 1
            let s: Span(i32, 4) = Span(i32, 4){[1, 2, 3, 4]}
            let a: [Double(2)]i32 = [1, 2, 3, 4]
            """;

        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal(
            string.Join("\n",
                "(comptime fn MyType (T:type) type (return (interface (fn foo () T))))",
                "(comptime fn Span (T:type Length:usize) type (return (struct (field arr:[Length]T))))",
                "(let x:MyType(i32) 1)",
                "(let s:Span(i32 4) (new Span (i32 4) (array 1 2 3 4)))",
                "(let a:[(call Double 2)]i32 (array 1 2 3 4))"),
            AstPrinter.Print(result.Program!));
    }

    [Fact]
    public void GenericFixtureDesugarsToComptimeFunction()
    {
        var source = File.ReadAllText(Common.GetTestDataFile("05_generics.lumen"));
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.StartsWith("(pub const SpanError (error IndexOutOfBounds))\n(pub comptime fn Span (T:type Length:usize) type (return (struct (field arr:[Length]T)", AstPrinter.Print(result.Program!));
    }

    [Fact]
    public void ParsesGenericTypesLiteralsAndNestedAngleBrackets()
    {
        const string source = """
            const Box = interface<T: type> {
                const fn get(): T
            }
            let a: Span<i32, 4> = Span<i32, 4>{[1, 2, 3, 4]}
            let b: Box<Span<i32, 4>> = a
            let cmp = x < y
            """;

        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal(
            string.Join("\n",
                "(comptime fn Box (T:type) type (return (interface (const fn get () T))))",
                "(let a:Span(i32 4) (new Span (i32 4) (array 1 2 3 4)))",
                "(let b:Box((call Span i32 4)) a)",
                "(let cmp (< x y))"),
            AstPrinter.Print(result.Program!));
    }

    [Fact]
    public void RejectsGenericParametersOnPlainConstBinding()
    {
        var result = LumenParser.ParseProgram("const X<T: type> = 42");
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == LumenParser.SyntaxErrorCode);
    }
}
