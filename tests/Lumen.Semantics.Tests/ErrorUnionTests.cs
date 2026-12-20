namespace Lumen.Semantics.Tests;

public class ErrorUnionTests
{
    [Theory]
    [InlineData("fn f(x: i32): !i32 {\n if (x < 0) {\n return error(\"negative\")\n }\n return x\n}")]
    [InlineData("fn f(x: i32): !void {\n if (x < 0) {\n return error(\"negative\")\n }\n}")]
    [InlineData("fn f(): !void {\n return\n}")]
    [InlineData("let a: !i32 = 42\nlet b: !i32 = error(\"boom\")\na = b\nprint(a)")]
    [InlineData("let a: !void = error(\"boom\")\nprint(a)")]
    [InlineData("let a: !u8 = 10\nprint(a)")]
    public void ValidErrorUnions(string source) => Assert.Empty(Analyze.Codes(source));

    [Theory]
    [InlineData("let a = error(\"boom\")", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: i32 = error(\"boom\")", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !void = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !void {\n return 1\n}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !i32 {\n if (true) {\n return error(\"bad\")\n }\n}", SemanticAnalyzer.MissingReturn)]
    [InlineData("let a: !i32 = error(123)", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = error(\"a\", \"b\")", SemanticAnalyzer.WrongArgumentCount)]
    [InlineData("fn error() {}", SemanticAnalyzer.BuiltinNameReserved)]
    [InlineData("let error = 1", SemanticAnalyzer.BuiltinNameReserved)]
    [InlineData("let a: !!i32 = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = 1\nlet b = -a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = 1\nlet b = a + a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = 1\nlet b = a == a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("const S = struct {\n r: !i32\n}", SemanticAnalyzer.StructNotSupported)]
    [InlineData("let a: !i32 = 1\nlet b: [1]!i32 = [a]", SemanticAnalyzer.StructNotSupported)]
    [InlineData("print(error(\"bad\"))", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !i32 { return 1 }\nlet x = try f()", SemanticAnalyzer.TryOutsideErrorFunction)]
    [InlineData("fn f(): !i32 { return 1 }\nfn g(): i32 { return try f() }", SemanticAnalyzer.TryOutsideErrorFunction)]
    [InlineData("fn f(): !i32 { return try 1 }", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !void {}\nfn g(): !void { let x = try f() }", SemanticAnalyzer.NoValue)]
    [InlineData("let x = 1 catch 2", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !void {}\nlet x = f() catch 0", SemanticAnalyzer.NoValue)]
    [InlineData("fn f(): !i32 { return 1 }\nlet x = f() catch \"bad\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !i32 { return 1 }\nf() catch (err) {}\nprint(err)", SemanticAnalyzer.UnknownName)]
    public void RejectsInvalidErrorUnions(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));
}
