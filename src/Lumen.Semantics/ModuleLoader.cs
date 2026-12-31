using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

public sealed record ModuleLoadResult(
    ProgramSyntax? Program,
    IReadOnlyDictionary<string, SourceText> Sources,
    IReadOnlyList<Diagnostic> Diagnostics,
    int ShakenDeclarationCount = 0,
    IReadOnlyDictionary<string, string>? ModuleFilePaths = null)
{
    public bool Succeeded => Program is not null;
}

/// <summary>
/// Loads JS-style multi-file Lumen modules (<c>import { a, b as c } from "./mod"</c>,
/// <c>import Mod from "./mod"</c>, and barrel <c>pub import ...</c>), links them into a
/// single <see cref="ProgramSyntax"/> with mangled module namespaces, and performs reachability tree-shaking.
/// </summary>
public static class ModuleLoader
{
    private sealed class LoadedModule(int id, string path, SourceText source, ProgramSyntax syntax)
    {
        public int Id { get; } = id;
        public string Path { get; } = path;
        public SourceText Source { get; } = source;
        public ProgramSyntax Syntax { get; } = syntax;
        public string Prefix => Id == 0 ? "" : $"$m{Id}_";
        public Dictionary<string, string> OwnSymbols { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Exports { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, LoadedModule> NamespaceExports { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ImportedSymbols { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, LoadedModule> ImportedNamespaces { get; } = new(StringComparer.Ordinal);
        public bool HasStdMath { get; set; }
        public bool HasStdMem { get; set; }
        public LoadedModule? Companion { get; set; }
        public LoadedModule? WhiteboxCompanion { get; set; }
    }

    public static bool IsTestFile(string path) =>
        path.EndsWith(".test.lumen", StringComparison.Ordinal);

    public static string TestFilePathFor(string sourcePath)
    {
        if (IsTestFile(sourcePath))
            return sourcePath;
        if (sourcePath.EndsWith(".lumen", StringComparison.Ordinal))
            return sourcePath[..^".lumen".Length] + ".test.lumen";
        return sourcePath + ".test.lumen";
    }

    public static string CompanionPathFor(string testPath) =>
        IsTestFile(testPath)
            ? testPath[..^".test.lumen".Length] + ".lumen"
            : testPath;

    public static ModuleLoadResult Load(SourceText entry, Func<string, string?>? readFile = null)
    {
        readFile ??= path => File.Exists(path) ? File.ReadAllText(path) : null;

        var fullEntryPath = NormalizePath(entry.FilePath);
        var normalizedEntry = new SourceText(fullEntryPath, entry.Content);
        var sources = new Dictionary<string, SourceText>(StringComparer.Ordinal) { [fullEntryPath] = normalizedEntry };
        var modules = new Dictionary<string, LoadedModule>(StringComparer.Ordinal);
        var loading = new HashSet<string>(StringComparer.Ordinal);
        var diagnostics = new List<Diagnostic>();
        var nextId = 0;

        LoadedModule? LoadModule(string path, TextSpan importSpan, string? importerPath)
        {
            if (loading.Contains(path))
            {
                diagnostics.Add(new Diagnostic(
                    SemanticAnalyzer.InvalidImport,
                    $"Circular import detected involving '{path}'.",
                    DiagnosticSeverity.Error,
                    importSpan,
                    FilePath: importerPath));
                return null;
            }

            if (modules.TryGetValue(path, out var existing))
                return existing;

            loading.Add(path);

            try
            {
                SourceText source;
                if (!sources.TryGetValue(path, out source!))
                {
                    var content = StdModules.TryGetSource(path, out var stdContent)
                        ? stdContent
                        : readFile(path);
                    if (content is null)
                    {
                        diagnostics.Add(new Diagnostic(
                            SemanticAnalyzer.InvalidImport,
                            $"Module not found: '{path}'.",
                            DiagnosticSeverity.Error,
                            importSpan,
                            FilePath: importerPath));
                        return null;
                    }
                    source = new SourceText(path, content);
                    sources[path] = source;
                }

                var parsed = LumenParser.ParseProgram(source.Content);
                if (parsed.Program is not { } syntax)
                {
                    foreach (var d in parsed.Diagnostics)
                        diagnostics.Add(d with { FilePath = path });
                    return null;
                }

                var module = new LoadedModule(nextId++, path, source, syntax);
                modules[path] = module;

                var isTestFile = IsTestFile(path);

                // Collect own top-level declarations (and exports marked with 'pub').
                foreach (var stmt in syntax.Statements)
                {
                    switch (stmt)
                    {
                        case TestDeclaration test when !isTestFile:
                            var suggested = Path.GetFileName(TestFilePathFor(path));
                            diagnostics.Add(new Diagnostic(
                                SemanticAnalyzer.TestError,
                                "'test' blocks are only allowed in '*.test.lumen' files.",
                                DiagnosticSeverity.Error,
                                test.Span,
                                Hint: $"move this test to '{suggested}'",
                                FilePath: path));
                            break;
                        case WhiteboxBlockDeclaration wb when !isTestFile:
                            var wbSuggested = Path.GetFileName(TestFilePathFor(path));
                            diagnostics.Add(new Diagnostic(
                                SemanticAnalyzer.TestError,
                                "'whitebox' blocks are only allowed in '*.test.lumen' files.",
                                DiagnosticSeverity.Error,
                                wb.Span,
                                Hint: $"move this whitebox block to '{wbSuggested}'",
                                FilePath: path));
                            break;
                        case FunctionDeclaration fn:
                            if (isTestFile && fn.Name == "main")
                            {
                                diagnostics.Add(new Diagnostic(
                                    SemanticAnalyzer.TestError,
                                    "'fn main()' is not allowed in '*.test.lumen' files.",
                                    DiagnosticSeverity.Error,
                                    fn.Span,
                                    Hint: "replace 'main' with 'test \"name\" { ... }'",
                                    FilePath: path));
                                break;
                            }
                            var mangledFn = module.Prefix + fn.Name;
                            module.OwnSymbols.TryAdd(fn.Name, mangledFn);
                            if (fn.IsPublic)
                                module.Exports[fn.Name] = mangledFn;
                            break;
                        case ConstStatement c:
                            var mangledConst = module.Prefix + c.Name;
                            module.OwnSymbols.TryAdd(c.Name, mangledConst);
                            if (c.IsPublic)
                                module.Exports[c.Name] = mangledConst;
                            break;
                        case ExternBlockDeclaration eb:
                            foreach (var extType in eb.Types)
                            {
                                var mangledExtType = module.Prefix + extType.Name;
                                module.OwnSymbols.TryAdd(extType.Name, mangledExtType);
                                if (extType.IsPublic)
                                    module.Exports[extType.Name] = mangledExtType;
                            }
                            foreach (var extFn in eb.Functions)
                            {
                                var mangledExtFn = module.Prefix + extFn.Name;
                                module.OwnSymbols.TryAdd(extFn.Name, mangledExtFn);
                                if (extFn.IsPublic)
                                    module.Exports[extFn.Name] = mangledExtFn;
                            }
                            break;
                        case ImportDeclaration imp:
                            if (imp.Module == "std" && imp.Name == "math" && !module.HasStdMath)
                            {
                                module.HasStdMath = true;
                            }
                            else if (imp.Module == "std" && imp.Name == "mem" && !module.HasStdMem)
                            {
                                module.HasStdMem = true;
                            }
                            else
                            {
                                diagnostics.Add(new Diagnostic(
                                    SemanticAnalyzer.InvalidImport,
                                    $"Unknown or duplicate import '{imp.Module}:{imp.Name}'.",
                                    DiagnosticSeverity.Error,
                                    imp.Span,
                                    FilePath: path));
                            }
                            break;
                    }
                }

                // Resolve all module imports recursively.
                foreach (var imp in syntax.Statements.OfType<ModuleImportDeclaration>())
                {
                    var resolvedPath = ResolveImportPath(path, imp.Path);
                    if (IsTestFile(resolvedPath))
                    {
                        diagnostics.Add(new Diagnostic(
                            SemanticAnalyzer.InvalidImport,
                            $"Test files ('*.test.lumen') cannot be imported: '{imp.Path}'.",
                            DiagnosticSeverity.Error,
                            imp.Span,
                            FilePath: path));
                        continue;
                    }
                    var target = LoadModule(resolvedPath, imp.Span, path);
                    if (target is null)
                        continue;

                    if (imp.NamespaceAlias is { } nsAlias)
                    {
                        if (!module.ImportedNamespaces.TryAdd(nsAlias, target))
                        {
                            diagnostics.Add(new Diagnostic(
                                SemanticAnalyzer.DuplicateName,
                                $"'{nsAlias}' is already imported.",
                                DiagnosticSeverity.Error,
                                imp.Span,
                                FilePath: path));
                            continue;
                        }
                        if (imp.IsPublic)
                            module.NamespaceExports[nsAlias] = target;
                    }
                    else
                    {
                        foreach (var item in imp.NamedItems ?? [])
                        {
                            var localName = item.Alias ?? item.Name;
                            if (module.ImportedSymbols.ContainsKey(localName) || module.OwnSymbols.ContainsKey(localName))
                            {
                                diagnostics.Add(new Diagnostic(
                                    SemanticAnalyzer.DuplicateName,
                                    $"'{localName}' is already declared or imported.",
                                    DiagnosticSeverity.Error,
                                    item.Span,
                                    FilePath: path));
                                continue;
                            }
                            if (target.Exports.TryGetValue(item.Name, out var exportedMangled))
                            {
                                module.ImportedSymbols[localName] = exportedMangled;
                                if (imp.IsPublic)
                                    module.Exports[localName] = exportedMangled;
                            }
                            else if (target.NamespaceExports.TryGetValue(item.Name, out var exportedNs))
                            {
                                module.ImportedNamespaces[localName] = exportedNs;
                                if (imp.IsPublic)
                                    module.NamespaceExports[localName] = exportedNs;
                            }
                            else
                            {
                                var hint = target.OwnSymbols.ContainsKey(item.Name)
                                    ? $"mark '{item.Name}' as 'pub' in '{imp.Path}'"
                                    : null;
                                diagnostics.Add(new Diagnostic(
                                    SemanticAnalyzer.InvalidImport,
                                    $"'{item.Name}' is not exported by '{imp.Path}'.",
                                    DiagnosticSeverity.Error,
                                    item.Span,
                                    Hint: hint,
                                    FilePath: path));
                            }
                        }
                    }
                }

                // Load companion module when a test file contains 'whitebox { ... }'.
                var whiteboxes = syntax.Statements.OfType<WhiteboxBlockDeclaration>().ToList();
                if (isTestFile && whiteboxes.Count > 0)
                {
                    var companionPath = CompanionPathFor(path);
                    if (!modules.ContainsKey(companionPath) && !sources.ContainsKey(companionPath) && readFile(companionPath) is null)
                    {
                        diagnostics.Add(new Diagnostic(
                            SemanticAnalyzer.TestError,
                            $"Companion module '{Path.GetFileName(companionPath)}' not found for 'whitebox' block.",
                            DiagnosticSeverity.Error,
                            whiteboxes[0].Span,
                            FilePath: path));
                    }
                    else
                    {
                        module.Companion = LoadModule(companionPath, whiteboxes[0].Span, path);
                    }
                }

                return module;
            }
            finally
            {
                loading.Remove(path);
            }
        }

        var entryModule = LoadModule(fullEntryPath, new TextSpan(0, 0), null);
#pragma warning disable S2583 // LoadModule can return null or add diagnostics through captured state.
        if (entryModule is null || diagnostics.Count > 0)
            return new ModuleLoadResult(null, sources, diagnostics);
#pragma warning restore S2583

        // Fast path: single-file program with no JS-style imports.
#pragma warning disable S2583 // LoadModule populates the captured modules dictionary.
        if (modules.Count == 1 && !entryModule.Syntax.Statements.OfType<ModuleImportDeclaration>().Any())
            return new ModuleLoadResult(entryModule.Syntax, sources, []);
#pragma warning restore S2583

        // Rewrite all non-entry module declarations into a mangled declaration pool for tree-shaking.
        var mangledDecls = new Dictionary<string, Statement>(StringComparer.Ordinal);
        var declModules = new Dictionary<string, LoadedModule>(StringComparer.Ordinal);
        var entryStatements = new List<Statement>();
        var anyStdMath = entryModule.HasStdMath;
        var anyStdMem = entryModule.HasStdMem;

        foreach (var module in modules.Values)
        {
            if (module.Id == 0)
            {
                foreach (var stmt in module.Syntax.Statements)
                {
                    if (stmt is ModuleImportDeclaration)
                        continue;
                    if (stmt is ImportDeclaration)
                        continue; // re-added deduplicated below
                    entryStatements.Add(RewriteStatement(stmt, module, []));
                }
                continue;
            }

            foreach (var stmt in module.Syntax.Statements)
            {
                switch (stmt)
                {
                    case FunctionDeclaration fn:
                        var rewrittenFn = (FunctionDeclaration)RewriteStatement(fn, module, []);
                        mangledDecls[rewrittenFn.Name] = rewrittenFn;
                        declModules[rewrittenFn.Name] = module;
                        break;
                    case ConstStatement c:
                        var rewrittenConst = (ConstStatement)RewriteStatement(c, module, []);
                        mangledDecls[rewrittenConst.Name] = rewrittenConst;
                        declModules[rewrittenConst.Name] = module;
                        break;
                    case ExternBlockDeclaration eb:
                        var rewrittenExt = (ExternBlockDeclaration)RewriteStatement(eb, module, []);
                        foreach (var extType in rewrittenExt.Types)
                        {
                            var single = new ExternBlockDeclaration(rewrittenExt.Abi, rewrittenExt.Directives, [extType], [], extType.Span);
                            mangledDecls[extType.Name] = single;
                            declModules[extType.Name] = module;
                        }
                        foreach (var extFn in rewrittenExt.Functions)
                        {
                            var single = new ExternBlockDeclaration(rewrittenExt.Abi, rewrittenExt.Directives, [], [extFn], extFn.Span);
                            mangledDecls[extFn.Name] = single;
                            declModules[extFn.Name] = module;
                        }
                        break;
                    case ModuleImportDeclaration:
                    case ImportDeclaration:
                        break;
                    default:
                        if (ReferenceEquals(module, entryModule.Companion))
                            break;
                        diagnostics.Add(new Diagnostic(
                            SemanticAnalyzer.InvalidImport,
                            "Imported modules cannot contain top-level executable statements.",
                            DiagnosticSeverity.Error,
                            stmt.Span,
                            FilePath: module.Path));
                        break;
                }
            }
        }

        if (diagnostics.Count > 0)
            return new ModuleLoadResult(null, sources, diagnostics);

        // Reachability-based tree-shaking starting from entry module statements.
        var needed = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        void Enqueue(string symbol)
        {
            if (mangledDecls.ContainsKey(symbol) && needed.Add(symbol))
                queue.Enqueue(symbol);
        }

        foreach (var stmt in entryStatements)
            CollectMangledRefs(stmt, Enqueue);

#pragma warning disable S2583 // CollectMangledRefs enqueues reachable symbols via the local Enqueue function.
        while (queue.Count > 0)
        {
            var currentSym = queue.Dequeue();
            if (declModules[currentSym].HasStdMath)
                anyStdMath = true;
            if (declModules[currentSym].HasStdMem)
                anyStdMem = true;
            CollectMangledRefs(mangledDecls[currentSym], Enqueue);
        }
#pragma warning restore S2583

        var linked = new List<Statement>();
        if (anyStdMath)
            linked.Add(new ImportDeclaration("std", "math", new TextSpan(0, 0)));
        if (anyStdMem)
            linked.Add(new ImportDeclaration("std", "mem", new TextSpan(0, 0)));

        foreach (var (sym, decl) in mangledDecls)
        {
            if (needed.Contains(sym))
                linked.Add(decl);
        }
        linked.AddRange(entryStatements);

        var moduleFilePaths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in modules.Values)
        {
            if (module.Id > 0)
                moduleFilePaths[module.Prefix] = module.Path;
        }

        var shakenCount = mangledDecls.Count - needed.Count;
        return new ModuleLoadResult(new ProgramSyntax(linked, entryModule.Syntax.Span), sources, [], shakenCount, moduleFilePaths);
    }

    private static string NormalizePath(string path) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;

    private static string ResolveImportPath(string fromPath, string rawImport)
    {
        if (rawImport.StartsWith("std:", StringComparison.Ordinal))
            return rawImport;
        var withExt = rawImport.EndsWith(".lumen", StringComparison.Ordinal) ? rawImport : rawImport + ".lumen";
        if (Path.IsPathRooted(withExt))
            return Path.GetFullPath(withExt);
        var dir = Path.GetDirectoryName(fromPath);
        if (string.IsNullOrEmpty(dir))
            return withExt.StartsWith("./", StringComparison.Ordinal) ? withExt[2..] : withExt;
        return Path.IsPathRooted(fromPath)
            ? Path.GetFullPath(Path.Combine(dir, withExt))
            : NormalizeRelative(Path.Combine(dir, withExt));
    }

    private static string NormalizeRelative(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == ".." && stack.Count > 0 && stack[^1] != "..")
                stack.RemoveAt(stack.Count - 1);
            else
                stack.Add(part);
        }
        return string.Join('/', stack);
    }

    private static bool TryLookupMember(LoadedModule target, string member, LoadedModule? whiteboxCompanion, out string mangled)
    {
        if (target.Exports.TryGetValue(member, out mangled!))
            return true;
        if (ReferenceEquals(target, whiteboxCompanion) && target.OwnSymbols.TryGetValue(member, out mangled!))
            return true;
        return false;
    }

    private static string ResolveSymbol(string name, LoadedModule module, HashSet<string> locals)
    {
        if (locals.Contains(name))
            return name;
        if (module.OwnSymbols.TryGetValue(name, out var own))
            return own;
        if (module.ImportedSymbols.TryGetValue(name, out var imported))
            return imported;
        if (module.WhiteboxCompanion is { } companion && companion.OwnSymbols.TryGetValue(name, out var priv))
            return priv;
        return name;
    }

    private static string ResolveQualified(string name, LoadedModule module, HashSet<string> locals)
    {
        var dot = name.IndexOf('.');
        if (dot > 0)
        {
            var ns = name[..dot];
            var member = name[(dot + 1)..];
            if (!locals.Contains(ns)
                && module.ImportedNamespaces.TryGetValue(ns, out var target)
                && TryLookupMember(target, member, module.WhiteboxCompanion, out var exported))
                return exported;
            return name;
        }
        return ResolveSymbol(name, module, locals);
    }

    private static TypeSyntax RewriteType(TypeSyntax type, LoadedModule module, HashSet<string> locals) => type switch
    {
        NamedTypeSyntax n => n with { Name = ResolveQualified(n.Name, module, locals) },
        ArrayTypeSyntax a => a with
        {
            Length = RewriteExpr(a.Length, module, locals),
            Element = RewriteType(a.Element, module, locals),
        },
        ErrorUnionTypeSyntax e => e with
        {
            Payload = RewriteType(e.Payload, module, locals),
            ErrorSetName = e.ErrorSetName is null ? null : ResolveQualified(e.ErrorSetName, module, locals),
        },
        BorrowTypeSyntax b => b with { Target = RewriteType(b.Target, module, locals) },
        RcTypeSyntax r => r with { Target = RewriteType(r.Target, module, locals) },
        CallTypeSyntax c => c with
        {
            Callee = ResolveQualified(c.Callee, module, locals),
            Arguments = c.Arguments.Select(a => RewriteExpr(a, module, locals)).ToArray(),
        },
        _ => type,
    };

    private static Statement RewriteStatement(Statement stmt, LoadedModule module, HashSet<string> locals)
    {
        switch (stmt)
        {
            case FunctionDeclaration fn:
            {
                var fnLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                var parameters = fn.Parameters.Select(p =>
                {
                    fnLocals.Add(p.Name);
                    return p with { Type = RewriteType(p.Type, module, locals) };
                }).ToArray();
                var retType = fn.ReturnType is null ? null : RewriteType(fn.ReturnType, module, locals);
                var inits = fn.Initializers?.Select(i => i with { Value = RewriteExpr(i.Value, module, fnLocals) }).ToArray();
                var exprBody = fn.ExpressionBody is null ? null : RewriteExpr(fn.ExpressionBody, module, fnLocals);
                var body = RewriteBlock(fn.Body, module, fnLocals);
                var mangledName = module.OwnSymbols.TryGetValue(fn.Name, out var own) ? own : fn.Name;
                return fn with
                {
                    Name = mangledName,
                    Parameters = parameters,
                    ReturnType = retType,
                    Initializers = inits,
                    ExpressionBody = exprBody,
                    Body = body,
                };
            }
            case ConstStatement c:
            {
                var type = c.Type is null ? null : RewriteType(c.Type, module, locals);
                var init = RewriteExpr(c.Initializer, module, locals);
                var mangledName = module.OwnSymbols.TryGetValue(c.Name, out var own) ? own : c.Name;
                return c with { Name = mangledName, Type = type, Initializer = init };
            }
            case ExternBlockDeclaration eb:
            {
                var extTypes = eb.Types.Select(t =>
                {
                    var mangledName = module.OwnSymbols.TryGetValue(t.Name, out var own) ? own : t.Name;
                    return t with
                    {
                        Name = mangledName,
                        NativeName = t.NativeName ?? t.Name,
                    };
                }).ToArray();
                var extFunctions = eb.Functions.Select(f =>
                {
                    var fLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                    foreach (var p in f.Parameters)
                        if (p.IsComptime)
                            fLocals.Add(p.Name);
                    var fParams = f.Parameters.Select(p =>
                    {
                        fLocals.Add(p.Name);
                        return p with { Type = RewriteType(p.Type, module, fLocals) };
                    }).ToArray();
                    var fRet = f.ReturnType is null ? null : RewriteType(f.ReturnType, module, fLocals);
                    var mangledName = module.OwnSymbols.TryGetValue(f.Name, out var own) ? own : f.Name;
                    return f with
                    {
                        Name = mangledName,
                        Parameters = fParams,
                        ReturnType = fRet,
                        NativeBinding = f.NativeBinding ?? f.Name,
                    };
                }).ToArray();
                return eb with { Types = extTypes, Functions = extFunctions };
            }
            case LetStatement let:
            {
                var type = let.Type is null ? null : RewriteType(let.Type, module, locals);
                var init = RewriteExpr(let.Initializer, module, locals);
                locals.Add(let.Name);
                return let with { Type = type, Initializer = init };
            }
            case AssignStatement assign:
                return assign with
                {
                    Target = RewriteExpr(assign.Target, module, locals),
                    Value = RewriteExpr(assign.Value, module, locals),
                };
            case ReturnStatement ret:
                return ret with { Value = ret.Value is null ? null : RewriteExpr(ret.Value, module, locals) };
            case IfStatement ifs:
                return ifs with
                {
                    Condition = RewriteExpr(ifs.Condition, module, locals),
                    ThenBody = RewriteBlock(ifs.ThenBody, module, new HashSet<string>(locals, StringComparer.Ordinal)),
                    ElseBody = ifs.ElseBody is null ? null : RewriteBlock(ifs.ElseBody, module, new HashSet<string>(locals, StringComparer.Ordinal)),
                };
            case LoopStatement lp:
            {
                var loopLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                var init = lp.Init is null ? null : RewriteStatement(lp.Init, module, loopLocals);
                var cond = lp.Condition is null ? null : RewriteExpr(lp.Condition, module, loopLocals);
                var step = lp.Step is null ? null : RewriteStatement(lp.Step, module, loopLocals);
                var body = RewriteBlock(lp.Body, module, new HashSet<string>(loopLocals, StringComparer.Ordinal));
                return lp with { Init = init, Condition = cond, Step = step, Body = body };
            }
            case CatchStatement cs:
            {
                var target = RewriteExpr(cs.Target, module, locals);
                var catchLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                if (cs.ErrorName is { } errName)
                    catchLocals.Add(errName);
                return cs with { Target = target, Body = RewriteBlock(cs.Body, module, catchLocals) };
            }
            case TestDeclaration test:
                return test with { Body = RewriteBlock(test.Body, module, new HashSet<string>(locals, StringComparer.Ordinal)) };
            case WhiteboxBlockDeclaration wb:
            {
                var prev = module.WhiteboxCompanion;
                module.WhiteboxCompanion = module.Companion;
                try
                {
                    return wb with
                    {
                        Tests = wb.Tests.Select(t => (TestDeclaration)RewriteStatement(t, module, new HashSet<string>(locals, StringComparer.Ordinal))).ToArray(),
                    };
                }
                finally
                {
                    module.WhiteboxCompanion = prev;
                }
            }
            case ExpressionStatement es:
                return es with { Expression = RewriteExpr(es.Expression, module, locals) };
            default:
                return stmt;
        }
    }

    private static IReadOnlyList<Statement> RewriteBlock(
        IReadOnlyList<Statement> statements,
        LoadedModule module,
        HashSet<string> locals) =>
        statements.Select(s => RewriteStatement(s, module, locals)).ToArray();

    private static Expression RewriteExpr(Expression expr, LoadedModule module, HashSet<string> locals)
    {
        switch (expr)
        {
            case NameExpression n:
                return n with { Name = ResolveSymbol(n.Name, module, locals) };
            case MemberExpression m:
                if (m.Target is NameExpression nsName
                    && !locals.Contains(nsName.Name)
                    && module.ImportedNamespaces.TryGetValue(nsName.Name, out var targetMod)
                    && TryLookupMember(targetMod, m.Member, module.WhiteboxCompanion, out var exportedMember))
                    return new NameExpression(exportedMember, m.Span);
                return m with { Target = RewriteExpr(m.Target, module, locals) };
            case MethodCallExpression mc:
                if (mc.Target is NameExpression nsCall
                    && !locals.Contains(nsCall.Name)
                    && module.ImportedNamespaces.TryGetValue(nsCall.Name, out var callMod)
                    && TryLookupMember(callMod, mc.Method, module.WhiteboxCompanion, out var exportedFn))
                    return new CallExpression(exportedFn, mc.Arguments.Select(a => RewriteExpr(a, module, locals)).ToArray(), mc.Span);
                return mc with
                {
                    Target = RewriteExpr(mc.Target, module, locals),
                    Arguments = mc.Arguments.Select(a => RewriteExpr(a, module, locals)).ToArray(),
                };
            case CallExpression c:
                return c with
                {
                    Callee = ResolveSymbol(c.Callee, module, locals),
                    Arguments = c.Arguments.Select(a => RewriteExpr(a, module, locals)).ToArray(),
                };
            case StructLiteral sl:
                return sl with
                {
                    TypeName = ResolveQualified(sl.TypeName, module, locals),
                    TypeArguments = sl.TypeArguments?.Select(a => RewriteExpr(a, module, locals)).ToArray(),
                    Values = sl.Values.Select(v => RewriteExpr(v, module, locals)).ToArray(),
                };
            case ArrayLiteral al:
                return al with { Elements = al.Elements.Select(e => RewriteExpr(e, module, locals)).ToArray() };
            case IndexExpression ix:
                return ix with
                {
                    Target = RewriteExpr(ix.Target, module, locals),
                    Index = RewriteExpr(ix.Index, module, locals),
                };
            case UnaryExpression u:
                return u with { Operand = RewriteExpr(u.Operand, module, locals) };
            case BorrowExpression b:
                return b with { Operand = RewriteExpr(b.Operand, module, locals) };
            case DerefExpression d:
                return d with { Operand = RewriteExpr(d.Operand, module, locals) };
            case SharedExpression sh:
                return sh with { Operand = RewriteExpr(sh.Operand, module, locals) };
            case WeakExpression wk:
                return wk with { Operand = RewriteExpr(wk.Operand, module, locals) };
            case TryExpression t:
                return t with { Operand = RewriteExpr(t.Operand, module, locals) };
            case CatchExpression ce:
                return ce with
                {
                    Target = RewriteExpr(ce.Target, module, locals),
                    Fallback = RewriteExpr(ce.Fallback, module, locals),
                };
            case BinaryExpression bin:
                return bin with
                {
                    Left = RewriteExpr(bin.Left, module, locals),
                    Right = RewriteExpr(bin.Right, module, locals),
                };
            case TypeExpression te:
                return te with { Type = RewriteType(te.Type, module, locals) };
            case StructTypeExpression st:
            {
                var stLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                var typeParams = st.TypeParameters?.Select(p =>
                {
                    stLocals.Add(p.Name);
                    return p with { Type = RewriteType(p.Type, module, locals) };
                }).ToArray();
                var fields = st.Fields.Select(f => f with { Type = RewriteType(f.Type, module, stLocals) }).ToArray();
                var impls = st.Implements?.Select(i => i with
                {
                    Name = ResolveQualified(i.Name, module, stLocals),
                    TypeArguments = i.TypeArguments?.Select(a => RewriteExpr(a, module, stLocals)).ToArray(),
                }).ToArray();
                var methods = st.Methods.Select(m =>
                {
                    var fn = m.Function;
                    var mLocals = new HashSet<string>(stLocals, StringComparer.Ordinal);
                    var mParams = fn.Parameters.Select(p =>
                    {
                        mLocals.Add(p.Name);
                        return p with { Type = RewriteType(p.Type, module, stLocals) };
                    }).ToArray();
                    var mRet = fn.ReturnType is null ? null : RewriteType(fn.ReturnType, module, stLocals);
                    var mInits = fn.Initializers?.Select(i => i with { Value = RewriteExpr(i.Value, module, mLocals) }).ToArray();
                    if (!m.IsStatic)
                    {
                        foreach (var field in st.Fields)
                            mLocals.Add(field.Name);
                    }
                    var mExprBody = fn.ExpressionBody is null ? null : RewriteExpr(fn.ExpressionBody, module, mLocals);
                    var mBody = RewriteBlock(fn.Body, module, mLocals);
                    return m with
                    {
                        Function = fn with
                        {
                            Parameters = mParams,
                            ReturnType = mRet,
                            Initializers = mInits,
                            ExpressionBody = mExprBody,
                            Body = mBody,
                        },
                    };
                }).ToArray();
                return st with { TypeParameters = typeParams, Fields = fields, Implements = impls, Methods = methods };
            }
            case InterfaceTypeExpression it:
            {
                var itLocals = new HashSet<string>(locals, StringComparer.Ordinal);
                var typeParams = it.TypeParameters?.Select(p =>
                {
                    itLocals.Add(p.Name);
                    return p with { Type = RewriteType(p.Type, module, locals) };
                }).ToArray();
                var methods = it.Methods.Select(m =>
                {
                    var mLocals = new HashSet<string>(itLocals, StringComparer.Ordinal);
                    var mParams = m.Parameters.Select(p =>
                    {
                        mLocals.Add(p.Name);
                        return p with { Type = RewriteType(p.Type, module, itLocals) };
                    }).ToArray();
                    var mRet = m.ReturnType is null ? null : RewriteType(m.ReturnType, module, itLocals);
                    return m with { Parameters = mParams, ReturnType = mRet };
                }).ToArray();
                return it with { TypeParameters = typeParams, Methods = methods };
            }
            default:
                return expr;
        }
    }

    private static bool IsMangled(string name) => name.StartsWith("$m", StringComparison.Ordinal);

    private static void CollectMangledRefs(Statement stmt, Action<string> visit)
    {
        switch (stmt)
        {
            case FunctionDeclaration fn:
                foreach (var p in fn.Parameters) CollectTypeRefs(p.Type, visit);
                if (fn.ReturnType is not null) CollectTypeRefs(fn.ReturnType, visit);
                if (fn.Initializers is not null)
                    foreach (var i in fn.Initializers) CollectExprRefs(i.Value, visit);
                if (fn.ExpressionBody is not null) CollectExprRefs(fn.ExpressionBody, visit);
                foreach (var s in fn.Body) CollectMangledRefs(s, visit);
                break;
            case ConstStatement c:
                if (c.Type is not null) CollectTypeRefs(c.Type, visit);
                CollectExprRefs(c.Initializer, visit);
                break;
            case ExternBlockDeclaration eb:
                foreach (var f in eb.Functions)
                {
                    foreach (var p in f.Parameters) CollectTypeRefs(p.Type, visit);
                    if (f.ReturnType is not null) CollectTypeRefs(f.ReturnType, visit);
                }
                break;
            case LetStatement let:
                if (let.Type is not null) CollectTypeRefs(let.Type, visit);
                CollectExprRefs(let.Initializer, visit);
                break;
            case AssignStatement assign:
                CollectExprRefs(assign.Target, visit);
                CollectExprRefs(assign.Value, visit);
                break;
            case ReturnStatement ret:
                if (ret.Value is not null) CollectExprRefs(ret.Value, visit);
                break;
            case IfStatement ifs:
                CollectExprRefs(ifs.Condition, visit);
                foreach (var s in ifs.ThenBody) CollectMangledRefs(s, visit);
                if (ifs.ElseBody is not null)
                    foreach (var s in ifs.ElseBody) CollectMangledRefs(s, visit);
                break;
            case LoopStatement lp:
                if (lp.Init is not null) CollectMangledRefs(lp.Init, visit);
                if (lp.Condition is not null) CollectExprRefs(lp.Condition, visit);
                if (lp.Step is not null) CollectMangledRefs(lp.Step, visit);
                foreach (var s in lp.Body) CollectMangledRefs(s, visit);
                break;
            case CatchStatement cs:
                CollectExprRefs(cs.Target, visit);
                foreach (var s in cs.Body) CollectMangledRefs(s, visit);
                break;
            case TestDeclaration test:
                foreach (var s in test.Body) CollectMangledRefs(s, visit);
                break;
            case WhiteboxBlockDeclaration wb:
                foreach (var wbTest in wb.Tests)
                    CollectMangledRefs(wbTest, visit);
                break;
            case ExpressionStatement es:
                CollectExprRefs(es.Expression, visit);
                break;
        }
    }

    private static void CollectTypeRefs(TypeSyntax type, Action<string> visit)
    {
        switch (type)
        {
            case NamedTypeSyntax n when IsMangled(n.Name): visit(n.Name); break;
            case ArrayTypeSyntax a: CollectExprRefs(a.Length, visit); CollectTypeRefs(a.Element, visit); break;
            case ErrorUnionTypeSyntax e:
                if (e.ErrorSetName is { } es && IsMangled(es)) visit(es);
                CollectTypeRefs(e.Payload, visit);
                break;
            case BorrowTypeSyntax b: CollectTypeRefs(b.Target, visit); break;
            case RcTypeSyntax r: CollectTypeRefs(r.Target, visit); break;
            case CallTypeSyntax c:
                if (IsMangled(c.Callee)) visit(c.Callee);
                foreach (var a in c.Arguments) CollectExprRefs(a, visit);
                break;
        }
    }

    private static void CollectExprRefs(Expression expr, Action<string> visit)
    {
        switch (expr)
        {
            case NameExpression n when IsMangled(n.Name): visit(n.Name); break;
            case CallExpression c:
                if (IsMangled(c.Callee)) visit(c.Callee);
                foreach (var a in c.Arguments) CollectExprRefs(a, visit);
                break;
            case MemberExpression m: CollectExprRefs(m.Target, visit); break;
            case MethodCallExpression mc:
                CollectExprRefs(mc.Target, visit);
                foreach (var a in mc.Arguments) CollectExprRefs(a, visit);
                break;
            case StructLiteral sl:
                if (IsMangled(sl.TypeName)) visit(sl.TypeName);
                if (sl.TypeArguments is not null)
                    foreach (var a in sl.TypeArguments) CollectExprRefs(a, visit);
                foreach (var v in sl.Values) CollectExprRefs(v, visit);
                break;
            case ArrayLiteral al:
                foreach (var e in al.Elements) CollectExprRefs(e, visit);
                break;
            case IndexExpression ix: CollectExprRefs(ix.Target, visit); CollectExprRefs(ix.Index, visit); break;
            case UnaryExpression u: CollectExprRefs(u.Operand, visit); break;
            case BorrowExpression b: CollectExprRefs(b.Operand, visit); break;
            case DerefExpression d: CollectExprRefs(d.Operand, visit); break;
            case SharedExpression sh: CollectExprRefs(sh.Operand, visit); break;
            case WeakExpression wk: CollectExprRefs(wk.Operand, visit); break;
            case TryExpression t: CollectExprRefs(t.Operand, visit); break;
            case CatchExpression ce: CollectExprRefs(ce.Target, visit); CollectExprRefs(ce.Fallback, visit); break;
            case BinaryExpression bin: CollectExprRefs(bin.Left, visit); CollectExprRefs(bin.Right, visit); break;
            case TypeExpression te: CollectTypeRefs(te.Type, visit); break;
            case StructTypeExpression st:
                if (st.TypeParameters is not null)
                    foreach (var p in st.TypeParameters) CollectTypeRefs(p.Type, visit);
                foreach (var f in st.Fields) CollectTypeRefs(f.Type, visit);
                if (st.Implements is not null)
                    foreach (var i in st.Implements)
                    {
                        if (IsMangled(i.Name)) visit(i.Name);
                        if (i.TypeArguments is not null)
                            foreach (var a in i.TypeArguments) CollectExprRefs(a, visit);
                    }
                foreach (var m in st.Methods)
                    CollectMangledRefs(m.Function, visit);
                break;
            case InterfaceTypeExpression it:
                if (it.TypeParameters is not null)
                    foreach (var p in it.TypeParameters) CollectTypeRefs(p.Type, visit);
                foreach (var m in it.Methods)
                {
                    foreach (var p in m.Parameters) CollectTypeRefs(p.Type, visit);
                    if (m.ReturnType is not null) CollectTypeRefs(m.ReturnType, visit);
                }
                break;
        }
    }
}
