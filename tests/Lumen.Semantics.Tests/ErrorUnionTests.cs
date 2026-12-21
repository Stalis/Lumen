namespace Lumen.Semantics.Tests;

public class ErrorUnionTests
{
    [Theory]
    [InlineData("const E = error {\n Negative\n}\nfn f(x: i32): E!i32 {\n if (x < 0) {\n return E.Negative\n }\n return x\n}")]
    [InlineData("const E = error { Negative }\nfn f(x: i32): !void {\n if (x < 0) {\n return E.Negative\n }\n}")]
    [InlineData("fn f(): !void {\n return\n}")]
    [InlineData("let a: !i32 = 42\nlet b: !i32 = error.Boom\na = b\nprint(a)")]
    [InlineData("let a: !void = error.Boom\nprint(a)")]
    [InlineData("let a: !u8 = 10\nprint(a)")]
    [InlineData("const E = error { A, B }\nfn f(): E!i32 { return E.A }\nfn g(): !i32 { return try f() }")]
    [InlineData("const E = error { A, B }\nfn main(): !void { return E.A }")]
    public void ValidErrorUnions(string source) => Assert.Empty(Analyze.Codes(source));

    [Theory]
    [InlineData("let a = error.Boom", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: i32 = error.Boom", SemanticAnalyzer.TypeMismatch)]
    [InlineData("const E = error { A }\nconst F = error { B }\nfn f(): E!i32 { return F.B }", SemanticAnalyzer.TypeMismatch)]
    [InlineData("const E = error { A, A }", SemanticAnalyzer.DuplicateMember)]
    [InlineData("const E = error { A }\nlet x: !i32 = E.Missing", SemanticAnalyzer.UnknownField)]
    [InlineData("const E = error { A }\nconst F = error { B }\nfn f(): E!i32 { return E.A }\nfn g(): F!i32 { return try f() }", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn main(): i32 { return 0 }", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn main(x: i32) {}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !void = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !void {\n return 1\n}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !i32 {\n if (true) {\n return error.Bad\n }\n}", SemanticAnalyzer.MissingReturn)]
    [InlineData("let a: !!i32 = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = 1\nlet b = -a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = 1\nlet b = a + a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: !i32 = 1\nlet b = a == a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("const S = struct {\n r: !i32\n}", SemanticAnalyzer.StructNotSupported)]
    [InlineData("let a: !i32 = 1\nlet b: [1]!i32 = [a]", SemanticAnalyzer.StructNotSupported)]
    [InlineData("fn f(): !i32 { return 1 }\nlet x = try f()", SemanticAnalyzer.TryOutsideErrorFunction)]
    [InlineData("fn f(): !i32 { return 1 }\nfn g(): i32 { return try f() }", SemanticAnalyzer.TryOutsideErrorFunction)]
    [InlineData("fn f(): !i32 { return try 1 }", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !void {}\nfn g(): !void { let x = try f() }", SemanticAnalyzer.NoValue)]
    [InlineData("let x = 1 catch 2", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !void {}\nlet x = f() catch 0", SemanticAnalyzer.NoValue)]
    [InlineData("fn f(): !i32 { return 1 }\nlet x = f() catch \"bad\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): !i32 { return 1 }\nf() catch (err) {}\nprint(err)", SemanticAnalyzer.UnknownName)]
    [InlineData("const Res = struct {\n id: i32\n}\nlet s = shared(Res{1})\nlet w = weak s\nprint(w.upgrade())", SemanticAnalyzer.StructNotSupported)]
    public void RejectsInvalidErrorUnions(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));
}
