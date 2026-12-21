using System.ComponentModel;
using System.Diagnostics;
using Lumen.Compiler.CLI;

namespace Lumen.VM.Tests;

public sealed class BuildCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumen-build-tests-" + Guid.NewGuid().ToString("N"));
    private string OutputDirectory => Path.Combine(_directory, "output");
    private string Executable => Path.Combine(OutputDirectory, "program" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    public BuildCommandTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void BuildsSupportedProgramAndReplacesPreviousOutput()
    {
        var source = WriteSource("let a = 10\nprint(a + 2)\n");
        Directory.CreateDirectory(OutputDirectory);
        File.WriteAllText(Executable, "old");
        var result = BuildCommand.Execute(source, OutputDirectory, "fake-cxx", start =>
        {
            Assert.Equal("fake-cxx", start.FileName);
            Assert.Contains("-std=c++23", start.ArgumentList);
            Assert.Contains(Path.Combine(OutputDirectory, "program.cpp"), start.ArgumentList);
            var output = start.ArgumentList[^1];
            File.WriteAllText(output, "new");
            return 0;
        });

        Assert.Equal(0, result);
        Assert.Equal("new", File.ReadAllText(Executable));
        Assert.Contains("int main()", File.ReadAllText(Path.Combine(OutputDirectory, "program.cpp")));
    }

    [Fact]
    public void MissingFileFailsBeforeInvokingCompiler()
    {
        var result = BuildCommand.Execute(Path.Combine(_directory, "missing.lumen"), OutputDirectory, "unused", UnexpectedCompiler);
        Assert.Equal(1, result);
        Assert.False(Directory.Exists(OutputDirectory));
    }

    [Fact]
    public void PublicBuildReportsMissingFile()
    {
        Assert.Equal(1, BuildCommand.Execute(Path.Combine(_directory, "missing.lumen")));
    }

    [Theory]
    [InlineData("let x =\n")]
    [InlineData("print(missing)\n")]
    [InlineData("print(true)\n")]
    public void InvalidOrUnsupportedSourceFailsBeforeCompiler(string source)
    {
        var result = BuildCommand.Execute(WriteSource(source), OutputDirectory, "unused", UnexpectedCompiler);
        Assert.Equal(1, result);
        Assert.False(Directory.Exists(OutputDirectory));
    }

    [Fact]
    public void CompilerFailurePreservesExistingExecutableAndCleansTemporaryOutput()
    {
        var source = WriteSource("print(1)\n");
        Directory.CreateDirectory(OutputDirectory);
        File.WriteAllText(Executable, "old");
        var result = BuildCommand.Execute(source, OutputDirectory, "fake-cxx", start =>
        {
            File.WriteAllText(start.ArgumentList[^1], "partial");
            return 1;
        });
        Assert.Equal(1, result);
        Assert.Equal("old", File.ReadAllText(Executable));
        Assert.Equal(2, Directory.GetFiles(OutputDirectory).Length);
    }

    [Fact]
    public void MissingCompilerReportsFailure()
    {
        var result = BuildCommand.Execute(WriteSource("print(1)\n"), OutputDirectory, "missing-cxx",
            _ => throw new Win32Exception("compiler not found"));
        Assert.Equal(1, result);
        Assert.False(File.Exists(Executable));
    }

    [Fact]
    public void CompilerRunnerReturnsProcessExitCode()
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        start.ArgumentList.Add("--version");
        Assert.Equal(0, BuildCommand.RunCompiler(start));
    }

    private string WriteSource(string text)
    {
        var path = Path.Combine(_directory, "program.lumen");
        File.WriteAllText(path, text);
        return path;
    }

    private static int UnexpectedCompiler(ProcessStartInfo _) => throw new InvalidOperationException("Compiler should not run.");

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
