namespace Lumen.Parser.Syntax;

/// <summary>Deterministic S-expression dump of an AST, one statement per line.</summary>
public static class AstPrinter
{
    public static string Print(ProgramSyntax program) =>
        string.Join("\n", program.Statements.Select(Print));

    public static string Print(SyntaxNode node) => node switch
    {
        ProgramSyntax p => Print(p),
        LetStatement s => $"(let {s.Name}{(s.Type is null ? "" : ":" + s.Type)} {Print(s.Initializer)})",
        ExpressionStatement s => Print(s.Expression),
        ReturnStatement s => s.Value is null ? "(return)" : $"(return {Print(s.Value)})",
        FunctionDeclaration s =>
            $"(fn {s.Name} ({string.Join(" ", s.Parameters.Select(p => $"{p.Name}:{p.Type}"))}) {s.ReturnType ?? "void"}"
            + string.Concat(s.Body.Select(b => " " + Print(b))) + ")",
        IntegerLiteral e => e.Text,
        FloatLiteral e => e.Text,
        NameExpression e => e.Name,
        UnaryExpression e => $"({Symbol(e.Operator)} {Print(e.Operand)})",
        BinaryExpression e => $"({Symbol(e.Operator)} {Print(e.Left)} {Print(e.Right)})",
        CallExpression e => e.Arguments.Count == 0
            ? $"(call {e.Callee})"
            : $"(call {e.Callee} {string.Join(" ", e.Arguments.Select(Print))})",
        _ => throw new ArgumentOutOfRangeException(nameof(node), node.GetType().Name, null),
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
        _ => throw new ArgumentOutOfRangeException(nameof(op)),
    };
}
