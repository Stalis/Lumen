using System.Reflection;

namespace Lumen.Parser.Tests;

public static class Common
{
    public static string ProjectDirectory { get; } =
        typeof(Common).Assembly
                      .GetCustomAttributes<AssemblyMetadataAttribute>()
                      .Single(x => x.Key == "ProjectDirectory")
                      .Value!;
    
    public static string ExamplesDirectory { get; } =
        Path.Combine(ProjectDirectory, "..", "..", "examples");

    public static string FixturesDirectory { get; } =
        Path.Combine(ProjectDirectory, "..", "fixtures");

    public static string GetTestDataFile(string fileName) =>
        Path.Combine(ExamplesDirectory, fileName);

    public static string GetFixtureFile(string fileName) =>
        Path.Combine(FixturesDirectory, fileName);
}