using System.Diagnostics;
using System.Text;
using Lumen.Compiler.CLI;
using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;
using Lumen.VM.Lowering;
using Lumen.VM.Native;

namespace Lumen.VM.Tests;

public class ExternNativeTests
{
    private sealed class MockPythonSemanticsProvider : IExternSemanticsProvider
    {
        public string Abi => "Python";
        public bool SupportsGenerics => false;

        public void ValidateDirective(ExternDirective directive, Action<string, string, TextSpan> report)
        {
            if (directive.Key is not ("module" or "flag"))
                report(SemanticAnalyzer.ExternError, $"Unknown Python directive '{directive.Key}'.", directive.Span);
        }

        public void ValidateType(ExternTypeInfo type, TextSpan span, Action<string, string, TextSpan> report) { }
        public void ValidateFunction(ExternFunctionInfo function, TextSpan span, Action<string, string, TextSpan> report) { }
    }

    private sealed class MockPythonRuntimeProvider : IExternRuntimeProvider
    {
        public string Abi => "Python";
        public List<string> Events { get; } = [];
        private long _nextHandle = 100;

        public void OnProgramStart(IReadOnlyList<ExternDirective> directives) =>
            Events.Add($"start:{string.Join(",", directives.Select(d => $"{d.Key}={d.Value}"))}");

        public void OnProgramEnd(IReadOnlyList<ExternDirective> directives) =>
            Events.Add("end");

        public object? Invoke(ExternFunctionInfo function, IReadOnlyList<object?> arguments)
        {
            Events.Add($"call:{function.NativeBinding}");
            if (function.NativeBinding == "new_obj")
                return _nextHandle++;
            if (function.NativeBinding == "factorial")
            {
                var n = Convert.ToInt32(arguments[0]);
                var acc = 1;
                for (var i = 2; i <= n; i++) acc *= i;
                return acc;
            }
            return 0;
        }

        public void Drop(ExternTypeInfo type, long handle) =>
            Events.Add($"drop:{type.Name}:{handle}");
    }

    private sealed class MockPythonCodegenProvider : IExternCodegenProvider
    {
        public string Abi => "Python";

        public void CollectBuildOptions(IReadOnlyList<ExternDirective> directives, NativeBuildOptions options)
        {
            options.AddLibrary("python3");
            foreach (var d in directives.Where(d => d.Key == "flag"))
                options.AddFlag(d.Value);
        }

        public string FormatType(ExternTypeInfo type) => type.NativeName;

        public void EmitHeadersAndDeclarations(
            StringBuilder code,
            IReadOnlyList<ExternDirective> directives,
            IReadOnlyList<ExternFunctionInfo> functions,
            Func<LumenType, string> formatType)
        {
            code.AppendLine("#include <Python.h>");
        }

        public void EmitProgramInit(StringBuilder code, IReadOnlyList<ExternDirective> directives) =>
            code.AppendLine("  Py_Initialize();");

        public void EmitProgramShutdown(StringBuilder code, IReadOnlyList<ExternDirective> directives) =>
            code.AppendLine("      Py_FinalizeEx();");

        public void EmitCall(
            StringBuilder code,
            ExternFunctionInfo function,
            string? dstVar,
            IReadOnlyList<ExternCallArg> arguments,
            Func<LumenType, string> formatType)
        {
            var args = string.Join(", ", arguments.Select(a => a.Expr));
            var expr = $"__lumen_py_call(\"{function.NativeBinding}\", {args})";
            if (dstVar is null)
                code.AppendLine($"  {expr};");
            else
                code.AppendLine($"  {dstVar} = {expr};");
        }

        public void EmitDrop(StringBuilder code, ExternTypeInfo type, string varExpr) =>
            code.AppendLine($"  if ({varExpr}.has_value()) {{ Py_XDECREF(*{varExpr}); {varExpr}.reset(); }}");
    }

    [Fact]
    public void InterpreterReportsLum2008WithoutRuntimeProviderAndPrintsCallExternIr()
    {
        const string source = """
            extern "C" {
                header "<stdlib.h>"
                fn abs(x: i32): i32
            }
            print(abs(-42))
            """;

        var ir = Pipeline.Lower(source);
        var dump = IrPrinter.Print(ir);
        Assert.Contains("callextern \"C\" abs(", dump);

        var writer = new StringWriter();
        var result = IrInterpreter.Run(ir, writer);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == IrInterpreter.ExternRuntimeUnavailable);
    }

    [Fact]
    public void CustomRuntimeAndCodegenProvidersRunFullLifecycleHooks()
    {
        const string source = """
            extern "Python" {
                module "math"
                flag "-DPY_TEST"
                owned type PyObject = "PyObject*"
                fn new_obj(): PyObject
                fn factorial(n: i32): i32
            }
            let obj = new_obj()
            print(factorial(5))
            """;

        var parsed = LumenParser.ParseProgram(source);
        Assert.True(parsed.Succeeded);
        var semRegistry = ExternSemanticsRegistry.Default.With(new MockPythonSemanticsProvider());
        var analyzed = SemanticAnalyzer.Analyze(parsed.Program!, IrComptimeExecutor.Instance, externRegistry: semRegistry);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => d.Message)));

        var ir = IrLowerer.Lower(analyzed.Program!);

        // 1. Test interpreter runtime provider lifecycle (start -> call -> drop -> end).
        var pyRuntime = new MockPythonRuntimeProvider();
        var writer = new StringWriter();
        var runResult = IrInterpreter.Run(ir, writer, ExternRuntimeRegistry.Empty.With(pyRuntime));
        Assert.True(runResult.Succeeded, string.Join("; ", runResult.Diagnostics.Select(d => d.Message)));
        Assert.Equal("120\n", writer.ToString());
        Assert.Equal(["start:module=math,flag=-DPY_TEST", "call:new_obj", "call:factorial", "drop:PyObject:100", "end"], pyRuntime.Events);

        // 2. Test native codegen provider lifecycle (headers, Py_Initialize, __LumenShutdownGuard, Py_XDECREF, build flags).
        var cgRegistry = ExternCodegenRegistry.Default.With(new MockPythonCodegenProvider());
        var emitted = CppEmitter.Emit(ir, cgRegistry);
        Assert.NotNull(emitted.Source);
        Assert.Empty(emitted.Diagnostics);
        Assert.Contains("#include <Python.h>", emitted.Source);
        Assert.Contains("Py_Initialize();", emitted.Source);
        Assert.Contains("Py_FinalizeEx();", emitted.Source);
        Assert.Contains("Py_XDECREF", emitted.Source);
        Assert.Contains("python3", emitted.BuildOptions!.Libraries);
        Assert.Contains("-DPY_TEST", emitted.BuildOptions.ExtraFlags);
    }

    [Fact]
    public void NativeCppBuildExecutesExternCAndEnttStyleCppTemplateRegistry()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "lumen-extern-native-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Minimal header-only C++23 EnTT-style registry proving Lumen structs + templates + RAII Drop work natively.
            var headerPath = Path.Combine(tempDir, "mini_entt.hpp");
            File.WriteAllText(headerPath, """
                #pragma once
                #include <any>
                #include <cstdint>
                #include <cstdio>
                #include <typeindex>
                #include <unordered_map>

                namespace mini_entt {
                using entity = std::uint32_t;

                class registry {
                    entity next_id = 1;
                    std::unordered_map<std::type_index, std::unordered_map<entity, std::any>> pools;
                public:
                    registry() = default;
                    registry(const registry&) = delete;
                    registry& operator=(const registry&) = delete;
                    registry(registry&& other) noexcept
                        : next_id(std::exchange(other.next_id, 0)), pools(std::move(other.pools)) {}
                    registry& operator=(registry&& other) noexcept {
                        if (this != &other) {
                            next_id = std::exchange(other.next_id, 0);
                            pools = std::move(other.pools);
                        }
                        return *this;
                    }
                    ~registry() {
                        if (next_id > 1) {
                            std::puts("registry_destroyed");
                        }
                    }

                    entity create() { return next_id++; }

                    template <typename T>
                    T& emplace(entity e, T value) {
                        auto& slot = pools[std::type_index(typeid(T))][e];
                        slot.template emplace<T>(std::move(value));
                        return std::any_cast<T&>(slot);
                    }

                    template <typename T>
                    T& get(entity e) {
                        return std::any_cast<T&>(pools.at(std::type_index(typeid(T))).at(e));
                    }
                };
                } // namespace mini_entt
                """);

            var sourcePath = Path.Combine(tempDir, "ecs_demo.lumen");
            File.WriteAllText(sourcePath, """
                extern "C" {
                    header "<stdlib.h>"
                    fn c_abs(x: i32): i32 as "abs"
                }

                const Position = struct {
                    x: i32
                    y: i32
                }

                const Velocity = struct {
                    dx: i32
                    dy: i32
                }

                extern "C++" {
                    header "mini_entt.hpp"

                    type Entity = "mini_entt::entity"
                    owned type Registry = "mini_entt::registry"

                    fn newRegistry(): Registry as "mini_entt::registry()"
                    fn create(reg: &mut Registry): Entity as "{0}.create()"
                    fn emplace<T: type>(reg: &mut Registry, e: Entity, val: T): &mut T as "{0}.emplace<{T}>({1}, {2})"
                    fn get<T: type>(reg: &mut Registry, e: Entity): &mut T as "{0}.get<{T}>({1})"
                }

                fn step(reg: &mut Registry, e: Entity) {
                    let vel = get<Velocity>(reg, e)
                    let dx = vel.dx
                    let dy = vel.dy
                    let pos = get<Position>(reg, e)
                    pos.x += dx
                    pos.y += dy
                }

                fn run() {
                    let reg = newRegistry()
                    let e = create(&mut reg)
                    let p = emplace<Position>(&mut reg, e, Position{10, 20})
                    p.x += c_abs(-5)
                    emplace<Velocity>(&mut reg, e, Velocity{3, -4})
                    step(&mut reg, e)
                    let finalPos = get<Position>(&mut reg, e)
                    print(finalPos.x)
                    print(finalPos.y)
                }

                run()
                print("done")
                """);

            var outDir = Path.Combine(tempDir, "build");
            var errWriter = new StringWriter();
            var errConsole = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
            {
                Out = new Spectre.Console.AnsiConsoleOutput(errWriter),
            });
            var buildExit = BuildCommand.Execute(
                sourcePath,
                outDir,
                Environment.GetEnvironmentVariable("CXX"),
                BuildCommand.RunCompiler,
                errorConsole: errConsole,
                includeDirs: [tempDir]);
            Assert.True(buildExit == 0, $"Build failed (exit {buildExit}): {errWriter}\nCPP:\n{(File.Exists(Path.Combine(outDir, "ecs_demo.cpp")) ? File.ReadAllText(Path.Combine(outDir, "ecs_demo.cpp")) : "<none>")}");

            var exePath = Path.Combine(outDir, "ecs_demo" + (OperatingSystem.IsWindows() ? ".exe" : ""));
            var start = new ProcessStartInfo(exePath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = Process.Start(start)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
            Assert.Equal("", stderr);
            // 10 + abs(-5) + 3 = 18; 20 + (-4) = 16; registry destroyed deterministically before "done"!
            Assert.Equal("18\n16\nregistry_destroyed\ndone\n", stdout.Replace("\r\n", "\n", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CAndCppCodegenEmitForwardDeclarationsBuildOptionsAndVoidCalls()
    {
        const string cSource = """
            extern "C" {
                include_dir "inc"
                lib_dir "lib"
                link "foo"
                flag "-DFOO=1"
                fn c_noop(x: i32)
            }
            c_noop(7)
            """;

        var cIr = Pipeline.Lower(cSource);
        var cEmitted = CppEmitter.Emit(cIr);
        Assert.NotNull(cEmitted.Source);
        Assert.Empty(cEmitted.Diagnostics);
        Assert.Contains("extern \"C\" {", cEmitted.Source);
        Assert.Contains("void c_noop(std::int32_t);", cEmitted.Source);
        Assert.Contains("inc", cEmitted.BuildOptions!.IncludeDirs);
        Assert.Contains("lib", cEmitted.BuildOptions.LibDirs);
        Assert.Contains("foo", cEmitted.BuildOptions.Libraries);
        Assert.Contains("-DFOO=1", cEmitted.BuildOptions.ExtraFlags);

        const string cppSource = """
            extern "C++" {
                std "c++23"
                header "demo.hpp"
                include_dir "cpp_inc"
                lib_dir "cpp_lib"
                link "bar"
                flag "-DBAR=1"
                owned type Box = "DemoBox"
                fn make_box(): Box
                fn consume_box(move b: Box)
                fn id<T: type>(x: T): T as "demo::id"
            }
            let b = make_box()
            consume_box(b)
            print(id<i32>(42))
            """;

        var cppIr = Pipeline.Lower(cppSource);
        var cppEmitted = CppEmitter.Emit(cppIr);
        Assert.NotNull(cppEmitted.Source);
        Assert.Empty(cppEmitted.Diagnostics);
        Assert.Contains("#include \"demo.hpp\"", cppEmitted.Source);
        Assert.Contains("std::move(*std::exchange(", cppEmitted.Source);
        Assert.Contains("demo::id<std::int32_t>(", cppEmitted.Source);
        Assert.Equal("c++23", cppEmitted.BuildOptions!.CppStandard);
        Assert.Contains("cpp_inc", cppEmitted.BuildOptions.IncludeDirs);
        Assert.Contains("cpp_lib", cppEmitted.BuildOptions.LibDirs);
        Assert.Contains("bar", cppEmitted.BuildOptions.Libraries);
        Assert.Contains("-DBAR=1", cppEmitted.BuildOptions.ExtraFlags);
    }

    [Fact]
    public void IrPrinterCoversBufferOpcodesAndComptimeValueFormatDisplay()
    {
        const string source = """
            import std:mem
            fn run(): AllocError!void {
                let b = try allocBuffer<i32>(2)
                b.initAt(0, 10)
                let cap = b.capacity()
                let v = *b.get(0)
                print(cap)
                print(v)
                let taken = b.takeAt(0)
                print(taken)
                b.dealloc()
            }
            print(run())
            """;

        var ir = Pipeline.Lower(source);
        var dump = IrPrinter.Print(ir);
        Assert.Contains("allocbuffer", dump);
        Assert.Contains("bufcap", dump);
        Assert.Contains("bufinit", dump);
        Assert.Contains("bufget", dump);
        Assert.Contains("buftake", dump);
        Assert.Contains("bufdealloc", dump);

        Assert.Equal("42", new ComptimeValue.IntValue(42, LumenType.I32).FormatDisplay());
        Assert.Equal("3.5", new ComptimeValue.FloatValue(3.5, LumenType.F64).FormatDisplay());
        Assert.Equal("true", new ComptimeValue.BoolValue(true).FormatDisplay());
        Assert.Equal("\"hi\"", new ComptimeValue.StringValue("hi").FormatDisplay());
        Assert.Equal("ok", new ComptimeValue.ErrorUnionValue(false, null, null, LumenType.Void).FormatDisplay());
        Assert.Equal("Boom", new ComptimeValue.ErrorUnionValue(true, null, "Boom", LumenType.Void).FormatDisplay());
        Assert.Equal("42", new ComptimeValue.ErrorUnionValue(false, new ComptimeValue.IntValue(42, LumenType.I32), null, LumenType.I32).FormatDisplay());
        Assert.Equal("[1, 2]", new ComptimeValue.ArrayValue(LumenType.I32, [new ComptimeValue.IntValue(1, LumenType.I32), new ComptimeValue.IntValue(2, LumenType.I32)]).FormatDisplay());
    }
}
