using System.Diagnostics;
using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;

namespace Lumen.Parser.Tests;

public class AuditRegressionTests
{
    private static string Parse(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return AstPrinter.Print(result.Program!);
    }

    [Theory]
    [InlineData("import { a, } from \"./mod\"", "(import {a} from \"./mod\")")]
    [InlineData("import {\n a,\n b,\n} from \"./mod\"", "(import {a b} from \"./mod\")")]
    [InlineData("import {\n a\n} from \"./mod\"", "(import {a} from \"./mod\")")]
    [InlineData("import { a, b } from \"./mod\"", "(import {a b} from \"./mod\")")]
    [InlineData("import { } from \"./mod\"", "(import {} from \"./mod\")")]
    [InlineData("import {\n a as x,\n b as y,\n} from \"./mod\"", "(import {a as x b as y} from \"./mod\")")]
    public void NamedImportsSupportMultilineAndTrailingCommas(string source, string expected) =>
        Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("import { , } from \"./mod\"")]
    [InlineData("import {\n,\n} from \"./mod\"")]
    [InlineData("import { a, , b } from \"./mod\"")]
    [InlineData("import { a b } from \"./mod\"")]
    public void MalformedNamedImportsAreRejected(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == LumenParser.SyntaxErrorCode);
    }

    [Fact]
    public void DeeplyNestedRelationalCallsAndArraysDoNotBacktrackExponentially()
    {
        const int depth = 25;

        var nestedLess = Wrap(depth, "a < (", ")", "1");
        var nestedCall = Wrap(depth, "f(", ")", "1");
        var nestedMethod = Wrap(depth, "a.f(", ")", "1");
        var nestedArray = Wrap(depth, "[", "]", "1");

        // Warm up static parser initialization before timing.
        Assert.True(LumenParser.ParseProgram("let warmup = 1").Succeeded);

        var sw = Stopwatch.StartNew();
        var lessResult = LumenParser.ParseProgram(nestedLess);
        var callResult = LumenParser.ParseProgram(nestedCall);
        var methodResult = LumenParser.ParseProgram(nestedMethod);
        var arrayResult = LumenParser.ParseProgram(nestedArray);
        sw.Stop();

        Assert.True(lessResult.Succeeded, string.Join("; ", lessResult.Diagnostics.Select(d => d.Message)));
        Assert.True(callResult.Succeeded, string.Join("; ", callResult.Diagnostics.Select(d => d.Message)));
        Assert.True(methodResult.Succeeded, string.Join("; ", methodResult.Diagnostics.Select(d => d.Message)));
        Assert.True(arrayResult.Succeeded, string.Join("; ", arrayResult.Diagnostics.Select(d => d.Message)));

        Assert.IsType<BinaryExpression>(Assert.IsType<ExpressionStatement>(Assert.Single(lessResult.Program!.Statements)).Expression);
        Assert.IsType<CallExpression>(Assert.IsType<ExpressionStatement>(Assert.Single(callResult.Program!.Statements)).Expression);
        Assert.IsType<MethodCallExpression>(Assert.IsType<ExpressionStatement>(Assert.Single(methodResult.Program!.Statements)).Expression);
        Assert.IsType<ArrayLiteral>(Assert.IsType<ExpressionStatement>(Assert.Single(arrayResult.Program!.Statements)).Expression);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Parsing took too long ({sw.ElapsedMilliseconds}ms), indicating backtracking.");
    }

    [Theory]
    [InlineData("[2][3]i32", "[2][3]i32")]
    [InlineData("[1][0]", "(index (array 1) 0)")]
    [InlineData("[1, 2][0]", "(index (array 1 2) 0)")]
    [InlineData("a.b(1){2}", "(new a.b (1) 2)")]
    [InlineData("a.b<i32>{2}", "(new a.b (i32) 2)")]
    [InlineData("a.b<i32>(2)", "(mcall a b i32 2)")]
    public void FactoredBracketAndIdentOperandsPreserveAstShapes(string source, string expected) =>
        Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("comptime fn Make(flag: bool): type {\n if (flag) {\n return struct {\n fn f() {\n import std:math\n }\n }\n }\n return struct {}\n}")]
    [InlineData("comptime fn Make(): type {\n for (true) {\n return struct {\n fn f() {\n import std:math\n }\n }\n }\n return struct {}\n}")]
    [InlineData("comptime fn Make(): type {\n while (true) {\n let T = struct {\n fn f(): x(1) {}\n }\n }\n return struct {}\n}")]
    [InlineData("const Outer = struct {\n fn f() => struct {\n fn g() {\n import std:math\n }\n }\n}")]
    public void NestedStructTypeExpressionsRejectIllegalDeclarations(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == LumenParser.SyntaxErrorCode);
    }

    [Theory]
    [InlineData("fn f(): UnknownErr!i32 { return 1 }", "UnknownErr!i32")]
    [InlineData("fn f(): Mod.UnknownErr!i32 { return 1 }", "Mod.UnknownErr!i32")]
    public void ErrorUnionTypeSpanCoversErrorSetAndPayload(string source, string expectedSlice)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        var fn = Assert.IsType<FunctionDeclaration>(Assert.Single(result.Program!.Statements));
        var errorUnion = Assert.IsType<ErrorUnionTypeSyntax>(fn.ReturnType);
        Assert.Equal(expectedSlice, source.Substring(errorUnion.Span.Start, errorUnion.Span.Length));
    }

    private static string Wrap(int depth, string prefix, string suffix, string core)
    {
        var parts = new System.Text.StringBuilder(depth * (prefix.Length + suffix.Length) + core.Length);
        for (var i = 0; i < depth; i++)
            parts.Append(prefix);
        parts.Append(core);
        for (var i = 0; i < depth; i++)
            parts.Append(suffix);
        return parts.ToString();
    }
}
