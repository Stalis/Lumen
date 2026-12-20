namespace Lumen.VM.Tests;

public class ErrorUnionTests
{
    [Fact]
    public void EvaluatesAndPrintsErrorUnionValues()
    {
        const string source = """
            const Buffer = struct {
                arr: [2]i32

                pub const fn get(index: usize): !i32 {
                    if (index >= 2) {
                        return error("Index out of bounds")
                    }
                    return arr[index]
                }

                pub fn set(index: usize, value: i32): !void {
                    if (index >= 2) {
                        return error("Index out of bounds")
                    }
                    arr[index] = value
                }
            }

            let b = Buffer{[10, 20]}
            print(b.get(0))
            print(b.get(2))
            print(b.set(1, 99))
            print(b.get(1))
            print(b.set(5, 0))
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("10\nerror(Index out of bounds)\nok\n99\nerror(Index out of bounds)\n", output);
    }
}
