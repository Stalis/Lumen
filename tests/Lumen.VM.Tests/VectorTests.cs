using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Lowering;

namespace Lumen.VM.Tests;

public class VectorTests
{
    private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) RunWithModules(string source)
    {
        var loaded = ModuleLoader.Load(new SourceText("main.lumen", source));
        Assert.True(loaded.Succeeded, string.Join("; ", loaded.Diagnostics.Select(d => $"{d.Code} {d.Message}")));
        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));
        var ir = IrLowerer.Lower(analyzed.Program!);
        var writer = new StringWriter();
        var result = IrInterpreter.Run(ir, writer);
        return (writer.ToString(), result.Diagnostics);
    }

    private static IReadOnlyList<Diagnostic> AnalyzeWithModules(string source)
    {
        var loaded = ModuleLoader.Load(new SourceText("main.lumen", source));
        if (!loaded.Succeeded)
            return loaded.Diagnostics;
        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
        return analyzed.Diagnostics;
    }

    [Fact]
    public void VectorGrowsAndDropsOwningElementsInReverseOrder()
    {
        const string source = """
            import { Vector, VecError } from "std:vec"

            const Res = struct {
                id: i32
                fn deinit() { print(self.id) }
            }

            fn run(): !void {
                let v = Vector<Res>.construct()
                try v.push(Res{1})
                try v.push(Res{2})
                try v.push(Res{3})
                try v.push(Res{4})
                try v.push(Res{5})
                let popped = try v.pop()
                print(popped.id * 100)
                try v.set(1, Res{20})
            }

            print(run())
            """;

        var (output, diagnostics) = RunWithModules(source);
        Assert.Empty(diagnostics);
        // popped.id*100 = 500; set(1, Res{20}) drops old Res{2}; scope exit drops popped (5) then v (4, 3, 20, 1).
        Assert.Equal("500\n2\n5\n4\n3\n20\n1\nok\n", output);
    }

    [Fact]
    public void NestedVectorOfVectorsDropsCleanlyWithoutLeaks()
    {
        const string source = """
            import { Vector } from "std:vec"

            const Res = struct {
                id: i32
                fn deinit() { print(self.id) }
            }

            fn run(): !void {
                let outer = Vector<Vector<Res>>.construct()

                let inner1 = Vector<Res>.construct()
                try inner1.push(Res{1})
                try inner1.push(Res{2})
                try outer.push(inner1)

                let inner2 = Vector<Res>.construct()
                try inner2.push(Res{3})
                try outer.push(inner2)

                let firstVec = try outer.get(0)
                let firstItem = try firstVec.get(1)
                print(firstItem.id * 10)
            }

            print(run())
            """;

        var (output, diagnostics) = RunWithModules(source);
        Assert.Empty(diagnostics);
        Assert.Equal("20\n3\n2\n1\nok\n", output);
    }

    [Fact]
    public void VectorBorrowSafetyRejectsPushWhileElementIsBorrowed()
    {
        const string source = """
            import { Vector } from "std:vec"

            fn bad(): !void {
                let v = Vector<i32>.construct()
                try v.push(1)
                let r = try v.get(0)
                try v.push(2)
                print(*r)
            }
            """;

        var diagnostics = AnalyzeWithModules(source);
        Assert.Contains(diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
    }

    [Fact]
    public void VectorSupportsNamespaceImportAndClear()
    {
        const string source = """
            import Vec from "std:vec"

            fn run(): !void {
                let v = Vec.Vector<i32>.construct()
                try v.reserve(8)
                print(v.capacity())
                try v.push(10)
                try v.push(20)
                v.clear()
                print(v.length())
                let err = v.pop() catch -1
                print(err)
            }

            print(run())
            """;

        var (output, diagnostics) = RunWithModules(source);
        Assert.Empty(diagnostics);
        Assert.Equal("8\n0\n-1\nok\n", output);
    }
}
