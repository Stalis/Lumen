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
}
