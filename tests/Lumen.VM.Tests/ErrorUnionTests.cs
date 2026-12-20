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

    [Fact]
    public void TryAndCatchPropagateHandleLazilyAndRunInComptime()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "testdata", "05_generics.lumen");
        var source = File.ReadAllText(path) + """

            fn fallbackValue(): i32 {
                print("fallback")
                return -1
            }

            fn addAt(s: Span<i32, 2>, i: usize): !i32 {
                let v = try s.get(i)
                return v + 1
            }

            fn copyFirst(s: Span<i32, 2>, i: usize): !void {
                let v = try s.get(i)
                try s.set(0, v)
            }

            comptime fn ComptimeSafeGet(i: usize): i32 {
                let s = Span<i32, 2>{[100, 200]}
                return s.get(i) catch 77
            }

            let s = Span<i32, 2>{[10, 20]}
            print(s.get(0) catch fallbackValue())
            print(s.get(5) catch fallbackValue())
            print(addAt(s, 1))
            print(addAt(s, 5))
            copyFirst(s, 5) catch (err) {
                print(err)
            }
            print(copyFirst(s, 1))
            print(ComptimeSafeGet(1))
            print(ComptimeSafeGet(9))
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("10\nfallback\n-1\n21\nerror(Index out of bounds)\nIndex out of bounds\nok\n200\n77\n", output);
    }
}
