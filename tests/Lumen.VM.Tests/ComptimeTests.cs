using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;

namespace Lumen.VM.Tests;

public class ComptimeTests
{
    [Fact]
    public void ExecutesComptimeGeneratedStructsInterfacesAndValues()
    {
        const string source = """
            comptime fn Double(n: usize): usize {
                return n * 2
            }

            comptime fn MyType(T: type): type {
                return interface {
                    const fn foo(): T
                }
            }

            comptime fn Span(T: type, Length: usize): type {
                return struct {
                    arr: [Length]T

                    pub const fn get(index: usize): !T {
                        if (index >= Length) {
                            return error.IndexOutOfBounds
                        }
                        return arr[index]
                    }

                    pub fn set(index: usize, value: T): !void {
                        if (index >= Length) {
                            return error.IndexOutOfBounds
                        }
                        arr[index] = value
                    }

                    pub const fn length(): usize {
                        return Length
                    }
                }
            }

            const StringProducer = struct {
                const fn foo(): string => "hello"
            }

            let s = Span(i32, Double(2)){[10, 20, 30, 40]}
            print(s.length())
            print(s.get(1))
            print(s.set(1, 99))
            print(s.get(1))
            print(s.get(4))

            let p: MyType(string) = StringProducer{}
            print(p.foo())
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("4\n20\nok\n99\nerror.IndexOutOfBounds\nhello\n", output);
    }

    [Fact]
    public void GenericFixtureRunsEndToEndWithStructAndInterfaceGenerics()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "05_generics.lumen");
        var source = File.ReadAllText(path) + """

            const Producer = interface<T: type> {
                const fn produce(): T
            }

            const TextProducer = struct implements Producer<string> {
                const fn produce(): string => "ok!"
            }

            let ints = Span<i32, 4>{[10, 20, 30, 40]}
            print(ints.length())
            print(ints.get(2))
            print(ints.set(2, 300))
            print(ints.get(2))
            print(ints.get(4))

            let words = Span<string, 2>{["alpha", "beta"]}
            print(words.get(1))

            let p: Producer<string> = TextProducer{}
            print(p.produce())
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("4\n30\nok\n300\nSpanError.IndexOutOfBounds\nbeta\nok!\n", output);
    }

    [Fact]
    public void ComptimeStructsMethodsArraysAndPureHelpersRunEndToEnd()
    {
        const string source = """
            const BufferConfig = struct {
                size: usize
                doubled: bool

                const fn capacity(): usize {
                    if (doubled) {
                        return size * 2
                    }
                    return size
                }
            }

            fn sum(a: usize, b: usize): usize {
                return a + b
            }

            comptime fn MakeBuffer(T: type, cfg: BufferConfig): type {
                return struct {
                    data: [cfg.capacity()]T

                    const fn cap(): usize {
                        return cfg.capacity()
                    }

                    const fn at(i: usize): T {
                        return data[i]
                    }
                }
            }

            const Cfg = BufferConfig{sum(1, 2), true}
            const Buf = MakeBuffer(i32, Cfg)
            let b = Buf{[10, 20, 30, 40, 50, 60]}
            print(b.cap())
            print(b.at(0))
            print(b.at(5))
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("6\n10\n60\n", output);
    }

    [Fact]
    public void ComptimeTypeMetadataIntrospectsFieldsMethodsArraysAndGenerics()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "05_generics.lumen");
        var source = File.ReadAllText(path) + """

            const Point = struct {
                x: i32
                y: f32

                static fn origin(): Point => Point{0, 0.0}
                const fn getX(): i32 => x
            }

            const Segment = struct {
                start: Point
                end: Point
            }

            comptime fn FindFieldIndex(T: type, target: string): !usize {
                for (let i: usize = 0; i < T.fieldCount; i += 1) {
                    if (T.fieldName(i) == target) {
                        return i
                    }
                }
                return error.FieldNotFound
            }

            comptime fn HasConstMethod(T: type, target: string): bool {
                for (let i: usize = 0; i < T.methodCount; i += 1) {
                    if (T.methodName(i) == target) {
                        return T.methodIsConst(i)
                    }
                }
                return false
            }

            const SpanName = Span(i32, 4).name
            const SpanElemName = Span(i32, 4).fieldType(0).elementType().name
            const SpanArrLen = Span(i32, 4).fieldType(0).arrayLength
            const NestedFieldName = Segment.fieldType(0).fieldName(1)
            const NestedFieldType = Segment.fieldType(0).fieldType(1).name
            const FoundY = FindFieldIndex(Point, "y")
            const MissingZ = FindFieldIndex(Point, "z")
            const OriginStatic = Point.methodIsStatic(0)
            const GetXConst = HasConstMethod(Point, "getX")
            const IsPointStruct = Point.isStruct
            const PayloadName = Span(i32, 4).fieldType(0).elementType().isInteger

            print(SpanName)
            print(SpanElemName)
            print(SpanArrLen)
            print(NestedFieldName)
            print(NestedFieldType)
            print(FoundY)
            print(MissingZ)
            print(OriginStatic)
            print(GetXConst)
            print(IsPointStruct)
            print(PayloadName)
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("Span<i32, 4>\ni32\n4\ny\nf32\n1\nerror.FieldNotFound\ntrue\ntrue\ntrue\ntrue\n", output);
    }

    [Fact]
    public void ComptimeReportsMemoryLeak()
    {
        var callSpan = new TextSpan(10, 6);
        var main = new IrFunction(
            "main",
            0,
            [new Instruction(Opcode.RetVoid, default, default, default, 0, default)],
            [],
            []);
        var leak = new IrFunction(
            "leak",
            0,
            [
                new Instruction(Opcode.LoadConst, new Register(0), default, default, 1, default),
                new Instruction(Opcode.NewShared, new Register(1), new Register(0), default, 0, default),
                new Instruction(Opcode.RetVoid, default, default, default, 0, default),
            ],
            [null, "s"],
            [LumenType.I32, LumenType.Shared(LumenType.I32)],
            IsComptime: true);

        var program = new IrProgram([main, leak]);
        var result = IrInterpreter.ExecuteComptime(
            program,
            entryFunctionIndex: 0,
            arguments: [],
            returnType: LumenType.Void,
            host: new NoOpComptimeHost(),
            callSpan: callSpan);

        Assert.Contains(result.Diagnostics, d => d.Code == IrInterpreter.MemoryLeak && d.Span == callSpan);
    }

    private sealed class NoOpComptimeHost : IComptimeHost
    {
        public LumenType? CreateType(
            int typeExprId,
            IReadOnlyList<string> capturedNames,
            IReadOnlyList<ComptimeValue> capturedValues,
            TextSpan span) => null;

        public void EnterCall(string name, IReadOnlyList<ComptimeValue> arguments, out ComptimeValue? cached) =>
            cached = null;

        public void ExitCall() { }

        public void CacheResult(string name, IReadOnlyList<ComptimeValue> arguments, ComptimeValue value) { }
    }

    [Fact]
    public void ComptimeReturningOwningStructDoesNotReportLeakOrRunDeinitEarly()
    {
        const string source = """
            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            comptime fn make(): Res {
                return Res{42}
            }

            let r = make()
            print(r.id)
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n42\n", output);
    }

    [Fact]
    public void MakeTypeSkipsBorrowAndRcLocalsWithoutCrashing()
    {
        const string source = """
            comptime fn Make(n: i32): type {
                let b = &n
                let s = shared(n)
                let w = weak s
                let bVal = *b
                let sVal = *s
                return struct {
                    value: i32

                    const fn get(): i32 => value
                }
            }

            let x = Make(7){42}
            print(x.get())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n", output);
    }
}
