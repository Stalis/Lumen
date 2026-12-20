using Lumen.VM.Interpreter;

namespace Lumen.VM.Tests;

public class ArrayTests
{
    [Fact]
    public void ReadsWritesAndDeepCopiesArraysInStructs()
    {
        const string source = """
            const Buffer = struct {
                arr: [3]i32

                pub const fn get(index: usize): i32 {
                    return arr[index]
                }

                pub fn set(index: usize, value: i32) {
                    arr[index] = value
                }
            }

            let b = Buffer{[1, 2, 3]}
            let c = b
            c.set(1, 20)
            b.arr[2] += 10
            print(b.get(1))
            print(c.get(1))
            print(b.get(2))
            print(c.get(2))

            let m: [2][2]i32 = [[1, 2], [3, 4]]
            let m2 = m
            m2[0][1] = 99
            print(m[0][1])
            print(m2[0][1])

            let slice = b.arr
            slice[0] = 77
            print(b.get(0))
            print(slice[0])
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("2\n20\n13\n3\n2\n99\n1\n77\n", output);
    }

    [Fact]
    public void OutOfBoundsIndexTrapsAtRuntime()
    {
        var (_, diagnostics) = Pipeline.Run("let a = [10, 20]\nprint(a[2])");
        Assert.Equal(IrInterpreter.IndexOutOfBounds, Assert.Single(diagnostics).Code);

        var (_, writeDiagnostics) = Pipeline.Run("let a = [10, 20]\na[2] = 5");
        Assert.Equal(IrInterpreter.IndexOutOfBounds, Assert.Single(writeDiagnostics).Code);
    }
}
