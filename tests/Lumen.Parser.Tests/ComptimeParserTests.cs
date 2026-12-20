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
}
