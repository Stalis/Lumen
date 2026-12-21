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
        var result = CppEmitter.Emit(Pipeline.Lower("print(true)\n"));

        Assert.Null(result.Source);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LUM3001", diagnostic.Code);
        Assert.Contains("bool", diagnostic.Message);
    }

    [Fact]
    public void RejectsUnsupportedControlFlow()
    {
        var function = new IrFunction("main", 0,
            [new Instruction(Opcode.Jump, default, default, default, 0, default)], [], []);
        var result = CppEmitter.Emit(new IrProgram([function]));

        Assert.Null(result.Source);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LUM3001", diagnostic.Code);
        Assert.Contains("Jump", diagnostic.Message);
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
    public void RejectsProgramsWithFunctions()
    {
        var result = CppEmitter.Emit(Pipeline.Lower("fn value(): i32 {\nreturn 1\n}\nprint(value())\n"));
        Assert.Null(result.Source);
        Assert.Equal("LUM3001", Assert.Single(result.Diagnostics).Code);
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
