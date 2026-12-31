using System.Diagnostics;

namespace Lumen.VM.Tests;

public class CliTests
{
    private static readonly string Root = FindRoot();

    [Theory]
    [InlineData("ast")]
    [InlineData("ownership")]
    [InlineData("ir")]
    public async Task RunSupportsDumps(string kind)
    {
        var result = await Run("run", "examples/01_basics.lumen", "--dump", kind);
        Assert.Equal(0, result.ExitCode);
        if (kind != "ownership")
            Assert.False(string.IsNullOrWhiteSpace(result.Output));
    }

    [Fact]
    public async Task RunExecutesExample()
    {
        var result = await Run("run", "examples/01_basics.lumen");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("50", result.Output.Trim());
    }

    [Fact]
    public async Task TestExecutesCompanionFile()
    {
        var result = await Run("test", "examples/01_basics.test.lumen");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("PASS", result.Output);
    }

    [Theory]
    [InlineData("run", "missing.lumen")]
    [InlineData("run", "examples/01_basics.lumen", "--dump", "invalid")]
    [InlineData("build", "missing.lumen")]
    [InlineData("test", "missing-path-does-not-exist")]
    public async Task InvalidInputFailsOnStderr(params string[] args)
    {
        var result = await Run(args);
        Assert.NotEqual(0, result.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(result.Stdout), $"Expected empty stdout, got: {result.Stdout}");
        Assert.False(string.IsNullOrWhiteSpace(result.Stderr));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("build")]
    public async Task MissingRequiredArgumentsFailWithStderr(params string[] args)
    {
        var result = await Run(args);
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Stderr));
    }

    [Fact]
    public async Task EofSyntaxErrorRendersLocationAndSnippetOnStderr()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"lumen-eof-{Guid.NewGuid():N}.lumen");
        File.WriteAllText(tempFile, "let a =");
        try
        {
            var result = await Run("run", tempFile);
            Assert.NotEqual(0, result.ExitCode);
            Assert.True(string.IsNullOrWhiteSpace(result.Stdout), $"Expected empty stdout, got: {result.Stdout}");
            Assert.Contains("-->", result.Stderr);
            Assert.Contains("1:8", result.Stderr);
            Assert.Contains("let a =", result.Stderr);
            Assert.Contains("^", result.Stderr);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task HelpListsCommands()
    {
        var result = await Run("--help");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("run", result.Output);
        Assert.Contains("build", result.Output);
        Assert.Contains("test", result.Output);
        Assert.Contains("lumen", result.Output);
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr)
    {
        public string Output => Stdout + Stderr;
    }

    private static async Task<CliResult> Run(params string[] args)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dll = Path.Combine(Root, "src", "Lumen.Compiler.CLI", "bin", configuration, "net11.0", "Lumen.Compiler.CLI.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(dll);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new CliResult(process.ExitCode, await stdout, await stderr);
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Lumen.slnx")))
            dir = dir.Parent ?? throw new DirectoryNotFoundException("Repository root not found.");
        return dir.FullName;
    }
}
