using System.Reflection;

namespace Lumen.Parser.Tests;

public static class Common
{
    public static string ProjectDirectory { get; } =
        typeof(Common).Assembly
                      .GetCustomAttributes<AssemblyMetadataAttribute>()
                      .Single(x => x.Key == "ProjectDirectory")
                      .Value!;
    
    public static string TestDataDirectory { get; } =
        Path.Combine(ProjectDirectory, "..", "..", "testdata");

    public static string GetTestDataFile(string fileName) =>
        Path.Combine(TestDataDirectory, fileName);
}