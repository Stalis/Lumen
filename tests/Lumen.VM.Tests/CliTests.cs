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
    [InlineData("run")]
    [InlineData("build")]
    public async Task InvalidInputFails(params string[] args)
    {
        var result = await Run(args);
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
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

    private static async Task<(int ExitCode, string Output)> Run(params string[] args)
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
        return (process.ExitCode, await stdout + await stderr);
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Lumen.slnx")))
            dir = dir.Parent ?? throw new DirectoryNotFoundException("Repository root not found.");
        return dir.FullName;
    }
}
