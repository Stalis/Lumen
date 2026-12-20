namespace Lumen.Semantics.Tests;

public class ArrayTests
{
    private static LumenType LetType(string source) =>
        ((TypedLet)Analyze.Ok(source).TopLevel[^1]).Initializer.Type;

    [Fact]
    public void InfersAndChecksFixedArrayTypes()
    {
        Assert.Equal("[3]i32", LetType("let a = [1, 2, 3]").Name);
        Assert.Equal("[3]u8", LetType("let a: [3]u8 = [1, 2, 3]").Name);
        Assert.Equal("[0]i32", LetType("let a: [0]i32 = []").Name);
        Assert.Equal("[2][2]u8", LetType("let a: [2][2]u8 = [[1, 2], [3, 4]]").Name);
        Assert.Equal("[2]u8", LetType("let x: u8 = 2\nlet a = [1, x]").Name);
        Assert.Empty(Analyze.Codes("let a = [10, 20]\nlet i: usize = 1\nlet v = a[i]\na[0] = 5\na[0] += 1"));
    }

    [Theory]
    [InlineData("let a = []", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: [2]i32 = [1, 2, 3]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: [2]u8 = [1, 300]", SemanticAnalyzer.LiteralOutOfRange)]
    [InlineData("let a = [1, 2.0]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = [1, 2]\nlet x = a[0.0]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = [1, 2]\nlet i: i32 = 0\nlet x = a[i]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let x = 5\nlet y = x[0]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = [1, 2]\nlet b = -a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = [1, 2]\nlet b = a + [3, 4]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = [1, 2]\na += [3, 4]", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = [1, 2]\nprint(a)", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: [N]i32 = [1]", SemanticAnalyzer.UnknownName)]
    [InlineData("const I = interface {}\nlet a: [1]I = []", SemanticAnalyzer.StructNotSupported)]
    [InlineData("const S = struct {\n arr: [2]i32\n const fn bad() {\n arr[0] = 1\n }\n}", SemanticAnalyzer.ConstViolation)]
    public void RejectsInvalidArrayUsage(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));
}
