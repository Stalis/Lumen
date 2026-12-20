namespace Lumen.VM.Tests;

public class ErrorUnionTests
{
    [Fact]
    public void EvaluatesAndPrintsErrorUnionValues()
    {
        const string source = """
            const BufferError = error {
                IndexOutOfBounds
            }

            const Buffer = struct {
                arr: [2]i32

                pub const fn get(index: usize): BufferError!i32 {
                    if (index >= 2) {
                        return BufferError.IndexOutOfBounds
                    }
                    return arr[index]
                }

                pub fn set(index: usize, value: i32): BufferError!void {
                    if (index >= 2) {
                        return BufferError.IndexOutOfBounds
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
        Assert.Equal("10\nBufferError.IndexOutOfBounds\nok\n99\nBufferError.IndexOutOfBounds\n", output);
    }

    [Fact]
    public void TryAndCatchPropagateHandleLazilyAndRunInComptime()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "05_generics.lumen");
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
                print(err == SpanError.IndexOutOfBounds)
            }
            print(copyFirst(s, 1))
            print(ComptimeSafeGet(1))
            print(ComptimeSafeGet(9))
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("10\nfallback\n-1\n21\nSpanError.IndexOutOfBounds\nSpanError.IndexOutOfBounds\ntrue\nok\n200\n77\n", output);
    }

    [Fact]
    public void MainReturningErrorPrintsFullyQualifiedNameAndFails()
    {
        const string source = """
            const FileError = error {
                NotFound
                AccessDenied
            }

            const Guard = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn open(): FileError!i32 {
                return FileError.NotFound
            }

            fn main(): !void {
                let g = Guard{77}
                let f = try open()
                print(f)
            }
            """;

        var writer = new StringWriter();
        var result = Interpreter.IrInterpreter.Run(Pipeline.Lower(source), writer);

        Assert.False(result.Succeeded);
        Assert.Empty(result.Diagnostics);
        Assert.Equal("FileError.NotFound", result.UnhandledError);
        Assert.Equal("77\nFileError.NotFound\n", writer.ToString());
    }
}
