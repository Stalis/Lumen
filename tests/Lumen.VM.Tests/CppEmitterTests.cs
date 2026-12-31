using Lumen.VM.Native;
using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class CppEmitterTests
{
    [Fact]
    public void EmitsIntegerProgram()
    {
        var result = CppEmitter.Emit(Pipeline.Lower("let a = 10\nlet b = 20\nprint(a + b * 2)\n"));

        Assert.NotNull(result.Source);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void RejectsUnsupportedTypes()
    {
        var result = CppEmitter.Emit(Pipeline.Lower("let a = [1, 2]\nprint(a[0])\n"));

        Assert.Null(result.Source);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LUM3001", diagnostic.Code);
        Assert.Contains("[2]i32", diagnostic.Message);
    }

    [Fact]
    public void RejectsUnsupportedOpcode()
    {
        var function = new IrFunction("main", 0,
            [new Instruction(Opcode.NewShared, new Register(0), new Register(0), default, 0, default)],
            [null], [Lumen.Semantics.LumenType.I32]);
        var result = CppEmitter.Emit(new IrProgram([function]));

        Assert.Null(result.Source);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LUM3001", diagnostic.Code);
        Assert.Contains("NewShared", diagnostic.Message);
    }

    [Theory]
    [InlineData("let a = 5\nprint(-a)\n")]
    [InlineData("let a = 5\nprint(a - 2)\n")]
    [InlineData("let a = 5\nprint(a / 2)\n")]
    public void EmitsSupportedArithmetic(string source)
    {
        var result = CppEmitter.Emit(Pipeline.Lower(source));
        Assert.NotNull(result.Source);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void EmitsFunctionsStructsAndControlFlow()
    {
        const string source = """
            const Point = struct {
                x: i32
                y: i32
                fn addX(delta: i32) {
                    self.x += delta
                }
            }
            fn doubleVal(n: i32): i32 => n * 2
            let p = Point{1, 2}
            p.addX(doubleVal(5))
            if (p.x > 10) {
                print(true)
                print(p.x)
            }
            """;
        var result = CppEmitter.Emit(Pipeline.Lower(source));
        Assert.NotNull(result.Source);
        Assert.Empty(result.Diagnostics);
        Assert.Contains("struct lumen_s_0", result.Source);
        Assert.Contains("lumen_fn_", result.Source);
    }

    [Fact]
    public void EmitsVoidReturn()
    {
        var function = new IrFunction("main", 0,
            [new Instruction(Opcode.RetVoid, default, default, default, 0, default)], [], []);
        var result = CppEmitter.Emit(new IrProgram([function]));
        Assert.NotNull(result.Source);
        Assert.Empty(result.Diagnostics);
    }
}
