namespace Lumen.Parser.Syntax;

/// <summary>Deterministic S-expression dump of an AST, one statement per line.</summary>
public static class AstPrinter
{
    public static string Print(ProgramSyntax program) =>
        string.Join("\n", program.Statements.Select(Print));

    public static string Print(SyntaxNode node) => node switch
    {
        ProgramSyntax p => Print(p),
        LetStatement s => $"(let {s.Name}{(s.Type is null ? "" : ":" + FormatType(s.Type))} {Print(s.Initializer)})",
        ConstStatement s => $"({(s.IsPublic ? "pub " : "")}const {s.Name}{(s.Type is null ? "" : ":" + FormatType(s.Type))} {Print(s.Initializer)})",
        ExpressionStatement s => Print(s.Expression),
        ImportDeclaration s => $"(import {s.Module}:{s.Name})",
        ModuleImportDeclaration s =>
            s.NamespaceAlias is { } ns
                ? $"({(s.IsPublic ? "pub " : "")}import {ns} from \"{s.Path}\")"
                : $"({(s.IsPublic ? "pub " : "")}import {{{string.Join(" ", (s.NamedItems ?? []).Select(i => i.Alias is null ? i.Name : $"{i.Name} as {i.Alias}"))}}} from \"{s.Path}\")",
        ExternDirectiveSyntax d => $"(dir {d.Key} \"{d.Value}\")",
        ExternTypeDeclaration t => $"({(t.IsPublic ? "pub " : "")}{(t.IsOwned ? "owned " : "")}type {t.Name}{(t.NativeName is null ? "" : $" \"{t.NativeName}\"")})",
        ExternFunctionDeclaration f =>
            $"({(f.IsPublic ? "pub " : "")}fn {f.Name} ({string.Join(" ", f.Parameters.Select(p => $"{(p.IsComptime ? "comptime " : p.IsMove ? "move " : "")}{p.Name}:{FormatType(p.Type)}"))}) {(f.ReturnType is null ? "void" : FormatType(f.ReturnType))}{(f.NativeBinding is null ? "" : $" as \"{f.NativeBinding}\"")})",
        ExternBlockDeclaration e =>
            $"(extern \"{e.Abi}\""
            + string.Concat(e.Directives.Select(d => " " + Print(d)))
            + string.Concat(e.Types.Select(t => " " + Print(t)))
            + string.Concat(e.Functions.Select(f => " " + Print(f))) + ")",
        ReturnStatement s => s.Value is null ? "(return)" : $"(return {Print(s.Value)})",
        IfStatement s =>
            $"(if {Print(s.Condition)} (block{string.Concat(s.ThenBody.Select(b => " " + Print(b)))})"
            + (s.ElseBody is null ? "" : $" (else{string.Concat(s.ElseBody.Select(b => " " + Print(b)))})") + ")",
        LoopStatement s =>
            s.Init is null && s.Step is null
                ? s.Condition is null
                    ? $"(loop (block{string.Concat(s.Body.Select(b => " " + Print(b)))}))"
                    : $"(loop {Print(s.Condition)} (block{string.Concat(s.Body.Select(b => " " + Print(b)))}))"
                : $"(loop{(s.Init is null ? "" : $" (init {Print(s.Init)})")}{(s.Condition is null ? "" : $" (cond {Print(s.Condition)})")}{(s.Step is null ? "" : $" (step {Print(s.Step)})")} (block{string.Concat(s.Body.Select(b => " " + Print(b)))}))",
        BreakStatement => "(break)",
        ContinueStatement => "(continue)",
        FunctionDeclaration s =>
            $"({(s.IsPublic ? "pub " : "")}{(s.IsComptime ? "comptime " : "")}fn {s.Name} ({string.Join(" ", s.Parameters.Select(p => $"{(p.IsComptime ? "comptime " : p.IsMove ? "move " : "")}{p.Name}:{FormatType(p.Type)}"))}) {(s.ReturnType is null ? "void" : FormatType(s.ReturnType))}"
            + string.Concat((s.Initializers ?? []).Select(i => $" (init {i.Name} {Print(i.Value)})"))
            + (s.ExpressionBody is null ? string.Concat(s.Body.Select(b => " " + Print(b))) : $" (=> {Print(s.ExpressionBody)})") + ")",
        TestDeclaration s =>
            $"(test \"{s.Name}\"{string.Concat(s.Body.Select(b => " " + Print(b)))})",
        WhiteboxBlockDeclaration s =>
            $"(whitebox{string.Concat(s.Tests.Select(t => " " + Print(t)))})",
        InterfaceMethodSignature m =>
            $"({(m.IsPublic ? "pub " : "")}{(m.IsConst ? "const " : "")}fn {m.Name} ({string.Join(" ", m.Parameters.Select(p => $"{(p.IsComptime ? "comptime " : "")}{p.Name}:{FormatType(p.Type)}"))}) {(m.ReturnType is null ? "void" : FormatType(m.ReturnType))})",
        AssignStatement s => $"({(s.Operator is { } op ? Symbol(op) : "") }= {Print(s.Target)} {Print(s.Value)})",
        MemberExpression e => $"(. {Print(e.Target)} {e.Member})",
        MethodCallExpression e => $"(mcall {Print(e.Target)} {e.Method}" + string.Concat(e.Arguments.Select(a => " " + Print(a))) + ")",
        StructLiteral e =>
            $"(new {e.TypeName}"
            + (e.TypeArguments is { Count: > 0 } ? $" ({string.Join(" ", e.TypeArguments.Select(Print))})" : "")
            + string.Concat(e.Values.Select(v => " " + Print(v))) + ")",
        StructTypeExpression e =>
            "(struct"
            + (e.Implements is { Count: > 0 } ? $" (implements {string.Join(" ", e.Implements.Select(i => i.Name))})" : "")
            + string.Concat(e.Fields.Select(f => $" (field {f.Name}:{FormatType(f.Type)})"))
            + string.Concat(e.Methods.Select(m => $" ({(m.IsPublic ? "pub " : "")}{(m.IsConst ? "const " : "")}{(m.IsStatic ? "static " : "")}{(m.MovesSelf ? "move-self " : "")}{Print(m.Function)})")) + ")",
        InterfaceTypeExpression e =>
            "(interface" + string.Concat(e.Methods.Select(m => " " + Print(m))) + ")",
        ErrorSetTypeExpression e =>
            "(error" + string.Concat(e.Tags.Select(t => " " + t.Name)) + ")",
        ErrorTagExpression e => $"error.{e.Name}",
        TypeExpression e => FormatType(e.Type),
        ArrayLiteral e => e.Elements.Count == 0
            ? "(array)"
            : $"(array {string.Join(" ", e.Elements.Select(Print))})",
        IndexExpression e => $"(index {Print(e.Target)} {Print(e.Index)})",
        IntegerLiteral e => e.Text,
        FloatLiteral e => e.Text,
        BoolLiteral e => e.Value ? "true" : "false",
        StringLiteral e => e.Text,
        NameExpression e => e.Name,
        UnaryExpression e => $"({Symbol(e.Operator)} {Print(e.Operand)})",
        BorrowExpression e => $"({(e.IsMutable ? "&mut" : "&")} {Print(e.Operand)})",
        DerefExpression e => $"(* {Print(e.Operand)})",
        SharedExpression e => $"(shared {Print(e.Operand)})",
        WeakExpression e => $"(weak {Print(e.Operand)})",
        TryExpression e => $"(try {Print(e.Operand)})",
        CatchExpression e => $"(catch {Print(e.Target)} {Print(e.Fallback)})",
        CatchStatement s => $"(catch {Print(s.Target)}{(s.ErrorName is null ? "" : $" ({s.ErrorName})")} (block{string.Concat(s.Body.Select(b => " " + Print(b)))}))",
        BinaryExpression e => $"({Symbol(e.Operator)} {Print(e.Left)} {Print(e.Right)})",
        CallExpression e => e.Arguments.Count == 0
            ? $"(call {e.Callee})"
            : $"(call {e.Callee} {string.Join(" ", e.Arguments.Select(Print))})",
        _ => throw new ArgumentOutOfRangeException(nameof(node), node.GetType().Name, null),
    };

    private static string FormatType(TypeSyntax type) => type switch
    {
        NamedTypeSyntax n => n.Name,
        ArrayTypeSyntax a => $"[{Print(a.Length)}]{FormatType(a.Element)}",
        ErrorUnionTypeSyntax e => $"{e.ErrorSetName}!{FormatType(e.Payload)}",
        BorrowTypeSyntax b => $"{(b.IsMutable ? "&mut " : "&")}{FormatType(b.Target)}",
        RcTypeSyntax r => $"{(r.IsWeak ? "weak " : "shared ")}{FormatType(r.Target)}",
        CallTypeSyntax c => $"{c.Callee}({string.Join(" ", c.Arguments.Select(Print))})",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type.GetType().Name, null),
    };

    private static string Symbol(UnaryOperator op) => op switch
    {
        UnaryOperator.Negate => "neg",
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };

    private static string Symbol(BinaryOperator op) => op switch
    {
        BinaryOperator.Add => "+",
        BinaryOperator.Subtract => "-",
        BinaryOperator.Multiply => "*",
        BinaryOperator.Divide => "/",
        BinaryOperator.Equal => "==",
        BinaryOperator.NotEqual => "!=",
        BinaryOperator.Less => "<",
        BinaryOperator.LessEqual => "<=",
        BinaryOperator.Greater => ">",
        BinaryOperator.GreaterEqual => ">=",
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };
}
