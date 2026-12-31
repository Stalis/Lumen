using Lumen.Semantics;
using Lumen.VM.Interpreter;

namespace Lumen.VM.Tests;

public class MemorySlotAndBufferTests
{
    [Fact]
    public void SlotSupportsAllocInitReuseDeinitAndDealloc()
    {
        const string source = """
            import std:mem

            const Res = struct {
                id: i32

                fn deinit() {
                    print(self.id)
                }

                fn bump(delta: i32) {
                    self.id += delta
                }
            }

            fn run(): AllocError!void {
                let raw = try alloc<Res>()
                let s = raw.init(Res{10})
                s.bump(5)
                print(s.id)
                let recycled = s.deinit()
                let s2 = recycled.init(Res{42})
                print(s2.id)
                let raw2 = s2.deinit()
                raw2.dealloc()
            }

            print(run())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("15\n15\n42\n42\nok\n", output);
    }

    [Fact]
    public void UninitSlotAutoDeallocsWithoutCallingInnerDeinitAndSlotAutoDrops()
    {
        const string source = """
            import std:mem

            const Res = struct {
                id: i32
                fn deinit() {
                    print(self.id)
                }
            }

            fn run(): AllocError!void {
                let unused = try alloc<Res>()
                let live = (try alloc<Res>()).init(Res{7})
                print(live.id)
            }

            print(run())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("7\n7\nok\n", output);
    }

    [Fact]
    public void SlotSupportsScalarsDerefMutationAndBorrows()
    {
        const string source = """
            import std:mem

            fn addOne(p: &mut i32) {
                *p += 1
            }

            fn run(): AllocError!void {
                let s = (try alloc<i32>()).init(10)
                print(*s)
                *s = 20
                addOne(&mut *s)
                let r = &*s
                print(*r)
            }

            print(run())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("10\n21\nok\n", output);
    }

    [Fact]
    public void SlotEnforcesTypestateAndBorrowSafetyAtCompileTime()
    {
        const string doubleInit = """
            import std:mem
            fn f(): AllocError!void {
                let raw = try alloc<i32>()
                let a = raw.init(1)
                let b = raw.init(2)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(doubleInit).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string doubleDealloc = """
            import std:mem
            fn f(): AllocError!void {
                let raw = try alloc<i32>()
                raw.dealloc()
                raw.dealloc()
            }
            """;
        Assert.Contains(Pipeline.LowerResult(doubleDealloc).Diagnostics, d => d.Code == SemanticAnalyzer.UseAfterMove);

        const string derefUninit = """
            import std:mem
            fn f(): AllocError!void {
                let raw = try alloc<i32>()
                print(*raw)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(derefUninit).Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);

        const string deinitBorrowedSlot = """
            import std:mem
            fn f(s: &mut Slot<i32>) {
                let raw = s.deinit()
            }
            """;
        Assert.Contains(Pipeline.LowerResult(deinitBorrowedSlot).Diagnostics, d => d.Code == SemanticAnalyzer.CannotMove);

        const string mutateWhileBorrowed = """
            import std:mem
            fn f(): AllocError!void {
                let s = (try alloc<i32>()).init(1)
                let r = &*s
                *s = 2
                print(*r)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(mutateWhileBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
    }

    [Fact]
    public void RawBufferLifecycleWorksForOwningAndScalarTypes()
    {
        const string source = """
            import std:mem

            const Res = struct {
                id: i32
                fn deinit() { print(self.id) }
            }

            fn run(): AllocError!void {
                let empty = emptyBuffer<i32>()
                print(empty.capacity())
                empty.dealloc()

                let buf = try allocBuffer<Res>(3)
                print(buf.capacity())
                buf.initAt(0, Res{10})
                buf.initAt(1, Res{20})
                let r0 = buf.get(0)
                print(r0.id)
                let m1 = buf.getMut(1)
                m1.id = 25
                let taken = buf.takeAt(1)
                print(taken.id)
                buf.deinitAt(0)
                buf.dealloc()
            }

            print(run())
            """;

        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("0\n3\n10\n25\n10\n25\nok\n", output);
    }

    [Fact]
    public void RawBufferDetectsRuntimeMemoryViolationsAndLeaks()
    {
        const string doubleInitSlot = """
            import std:mem
            fn f(): AllocError!void {
                let buf = try allocBuffer<i32>(2)
                buf.initAt(0, 1)
                buf.initAt(0, 2)
            }
            print(f())
            """;
        var (_, d1) = Pipeline.Run(doubleInitSlot);
        Assert.Contains(d1, d => d.Code == IrInterpreter.MemoryError);

        const string readUninitSlot = """
            import std:mem
            fn f(): AllocError!void {
                let buf = try allocBuffer<i32>(2)
                let r = buf.get(0)
                print(*r)
            }
            print(f())
            """;
        var (_, d2) = Pipeline.Run(readUninitSlot);
        Assert.Contains(d2, d => d.Code == IrInterpreter.MemoryError);

        const string leakInitializedOwningElement = """
            import std:mem
            const Res = struct {
                id: i32
                fn deinit() {}
            }
            fn f(): AllocError!void {
                let buf = try allocBuffer<Res>(2)
                buf.initAt(0, Res{1})
                buf.dealloc()
            }
            print(f())
            """;
        var (_, d3) = Pipeline.Run(leakInitializedOwningElement);
        Assert.Contains(d3, d => d.Code == IrInterpreter.MemoryLeak);

        const string mutateBufferWhileBorrowed = """
            import std:mem
            fn f(): AllocError!void {
                let buf = try allocBuffer<i32>(2)
                buf.initAt(0, 1)
                let r = buf.get(0)
                buf.initAt(1, 2)
                print(*r)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(mutateBufferWhileBorrowed).Diagnostics, d => d.Code == SemanticAnalyzer.BorrowViolation);
    }
}
