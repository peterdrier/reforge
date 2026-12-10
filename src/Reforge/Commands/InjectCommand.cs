using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge.Commands;

/// <summary>
/// <c>inject</c> — adds a constructor-injected dependency to a class: a parameter on its one
/// constructor (primary, explicit, or a new one replacing the implicit default) and, outside a
/// primary constructor, a <c>private readonly</c> field assigned from it.
/// </summary>
/// <remarks>
/// A class with several constructors is refused rather than guessed at. Code that constructs the
/// class directly (<c>new Foo()</c>) stops compiling, so the compile gate refuses those too and
/// names each one; DI registrations pick the parameter up on their own.
/// </remarks>
public static class InjectCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var typeArg = new Argument<string>("type") { Description = "The class to inject into" };
        var dependencyArg = new Argument<string>("dependency") { Description = "The interface or class to inject" };
        var fieldOption = new Option<string?>("--field") { Description = "The field name. Default: _ + the parameter name" };
        var paramOption = new Option<string?>("--param") { Description = "The parameter name. Default: the dependency's name, camelCase, without an interface's I" };
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("inject",
            "Add a constructor-injected dependency (parameter + private readonly field) to a class. Prints the diff; --apply writes it once it compiles.")
        {
            typeArg, dependencyArg, fieldOption, paramOption, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var type = parseResult.GetValue(typeArg)!;
            var dependency = parseResult.GetValue(dependencyArg)!;
            var field = parseResult.GetValue(fieldOption);
            var param = parseResult.GetValue(paramOption);
            var args = $"{type} {dependency}" + (field is null ? "" : $" --field {field}") + (param is null ? "" : $" --param {param}");
            return await TransformRunner.RunAsync("inject", parseResult.GetValue(solutionOption), args,
                parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, type, dependency, field, param, token), ct);
        });

        return command;
    }

    internal static async Task<TransformResult> PlanAsync(Solution solution, string typeQuery, string dependencyQuery,
        string? field, string? param, CancellationToken ct)
    {
        foreach (var name in new[] { field, param })
            if (name is not null && RenameCommand.InvalidName(name) is { } why)
                return new TransformRefusal(why);

        var dependency = await SymbolResolution.ResolveOrExplainAsync(solution, dependencyQuery,
            s => s is INamedTypeSymbol { TypeKind: TypeKind.Interface or TypeKind.Class });
        return dependency switch
        {
            SymbolResolution.Failed failed => new TransformRefusal(failed.Message),
            SymbolResolution.Found { Symbol: INamedTypeSymbol { TypeKind: TypeKind.Interface or TypeKind.Class } found } =>
                await TransformRunner.ResolveThenAsync(solution, typeQuery,
                    symbol => InjectAsync(solution, symbol, found, field, param, ct), s => s is INamedTypeSymbol),
            SymbolResolution.Found other => new TransformRefusal($"'{other.Symbol.ToDisplayString()}' is not an interface or class."),
            _ => throw new InvalidOperationException(dependency.GetType().Name)
        };
    }

    /// <summary><c>IOrderReadService</c> → <c>orderReadService</c>, <c>OrderContext</c> → <c>orderContext</c>.</summary>
    internal static string DefaultParameterName(INamedTypeSymbol dependency)
    {
        var name = dependency.Name;
        if (dependency.TypeKind == TypeKind.Interface && name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]))
            name = name[1..];
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static async Task<TransformResult> InjectAsync(Solution solution, ISymbol symbol, INamedTypeSymbol dependency,
        string? fieldName, string? paramName, CancellationToken ct)
    {
        if (symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false } type)
            return new TransformRefusal($"'{symbol.ToDisplayString()}' is not a non-static class.");
        var typeName = type.ToDisplayString();
        if (dependency.IsGenericType)
            return new TransformRefusal($"'{dependency.ToDisplayString()}' is generic; inject a constructed type by hand.");
        if (Held(type, dependency) is { } held)
            return new TransformRefusal($"'{typeName}' already holds '{dependency.ToDisplayString()}' as {held}.");

        var constructors = new List<(IMethodSymbol Symbol, SyntaxNode Syntax)>();
        foreach (var constructor in type.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared))
            foreach (var reference in constructor.DeclaringSyntaxReferences)
                constructors.Add((constructor, await reference.GetSyntaxAsync(ct)));
        if (constructors.Count > 1)
            return new TransformRefusal(
                $"'{typeName}' has multiple constructors ({string.Join(", ", constructors.Select(c => c.Symbol.ToDisplayString()))}); specify which constructor or refactor manually.");

        var primary = constructors is [{ Syntax: TypeDeclarationSyntax p }] ? p : null;
        if (primary is RecordDeclarationSyntax)
            return new TransformRefusal($"'{typeName}' is a positional record; a parameter there would be a public property, not a dependency.");
        if (primary is not null && fieldName is not null)
            return new TransformRefusal($"--field does not apply: '{typeName}' has a primary constructor, whose parameter is the field.");

        paramName ??= DefaultParameterName(dependency);
        if (RenameCommand.InvalidName(paramName) is { } invalid)
            return new TransformRefusal($"{invalid} Pass --param.");
        fieldName ??= "_" + paramName;

        var taken = MemberNames(type);
        var existingParams = constructors is [{ Symbol: var only }] ? only.Parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal) : [];
        if (taken.Contains(paramName) || existingParams.Contains(paramName))
            return new TransformRefusal($"'{typeName}' already has a member or constructor parameter named '{paramName}'. Pass --param.");
        if (primary is null && (taken.Contains(fieldName) || existingParams.Contains(fieldName)))
            return new TransformRefusal($"'{typeName}' already has a member or constructor parameter named '{fieldName}'. Pass --field.");

        var declarationNode = constructors switch
        {
            [{ Syntax: TypeDeclarationSyntax d }] => d,
            [{ Syntax: ConstructorDeclarationSyntax c }] => (TypeDeclarationSyntax)c.Parent!,
            [] => (TypeDeclarationSyntax)await type.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct),
            _ => null
        };
        if (declarationNode is null)
            return new TransformRefusal($"'{typeName}''s constructor is not declared in C# source.");

        var tree = declarationNode.SyntaxTree;
        var document = solution.GetDocument(tree);
        var model = document is null ? null : await document.GetSemanticModelAsync(ct);
        if (document is null || model is null)
            return new TransformRefusal($"'{typeName}' is not declared in a document of this solution.");

        var root = (CompilationUnitSyntax)await tree.GetRootAsync(ct);
        var declaration = root.DescendantNodes().OfType<TypeDeclarationSyntax>().First(d => d.Span == declarationNode.Span);
        var (dependencyName, import) = TransformRunner.NameAt(model, declaration.SpanStart, dependency);
        var eol = SyntaxFactory.EndOfLine(TransformRunner.Eol(root.ToFullString()));
        var parameter = SyntaxFactory.Parameter(SyntaxFactory.Identifier(paramName))
            .WithType(SyntaxFactory.ParseTypeName(dependencyName).WithTrailingTrivia(SyntaxFactory.Space));
        var assignment = SyntaxFactory.ParseStatement(
            fieldName == paramName ? $"this.{fieldName} = {paramName};" : $"{fieldName} = {paramName};");

        TypeDeclarationSyntax rewritten;
        if (primary is not null)
            rewritten = declaration.WithParameterList(Append(declaration.ParameterList!, parameter));
        else
        {
            var field = SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(SyntaxFactory.ParseTypeName(dependencyName),
                    SyntaxFactory.SingletonSeparatedList(SyntaxFactory.VariableDeclarator(fieldName))))
                .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PrivateKeyword), SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)))
                .NormalizeWhitespace();

            if (constructors is [{ Syntax: ConstructorDeclarationSyntax original }])
            {
                var constructor = declaration.Members.OfType<ConstructorDeclarationSyntax>().First(c => c.Span == original.Span);
                if (WithDependency(constructor, parameter, assignment, eol) is not { } injected)
                    return new TransformRefusal($"'{constructor.Identifier.ValueText}''s constructor has no body to assign the field in.");
                rewritten = Insert(declaration.ReplaceNode(constructor, injected), [field], eol);
            }
            else
            {
                var (indent, expanded) = TransformRunner.MemberIndent(declaration, eol);
                var access = type.IsAbstract ? "protected" : "public";
                var text = $"{access} {type.Name}({dependencyName} {paramName}){eol}{indent}{{{eol}{indent}    {assignment}{eol}{indent}}}";
                var constructor = (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(text)!;
                rewritten = Insert(expanded, [field, constructor], eol);
            }
        }

        var after = root.ReplaceNode(declaration, rewritten);
        if (import is not null) after = TransformRunner.WithUsing(after, import);
        return new TransformPlan(solution.WithDocumentSyntaxRoot(document.Id, after));
    }

    /// <summary>How the type already holds the dependency — a constructor parameter, field or property — or null.</summary>
    private static string? Held(INamedTypeSymbol type, INamedTypeSymbol dependency)
    {
        bool Is(ITypeSymbol t) => TransformRunner.IsSame(t.OriginalDefinition, dependency);
        foreach (var constructor in type.InstanceConstructors)
            if (constructor.Parameters.FirstOrDefault(p => Is(p.Type)) is { } p)
                return $"constructor parameter '{p.Name}'";
        foreach (var member in type.GetMembers())
            switch (member)
            {
                case IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } f when Is(f.Type): return $"field '{f.Name}'";
                case IPropertySymbol { IsStatic: false } p when Is(p.Type): return $"property '{p.Name}'";
            }
        return null;
    }

    /// <summary>The names a new member or parameter could collide with: the type's members and its bases' visible ones.</summary>
    private static HashSet<string> MemberNames(INamedTypeSymbol type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var t = type; t is not null; t = t.BaseType)
            names.UnionWith(t.GetMembers().Where(m => ReferenceEquals(t, type) || m.DeclaredAccessibility != Accessibility.Private).Select(m => m.Name));
        return names;
    }

    /// <summary>Appends a parameter in the list's own layout: on its own line if the last one is.</summary>
    private static ParameterListSyntax Append(ParameterListSyntax list, ParameterSyntax parameter)
    {
        var parameters = list.Parameters;
        if (parameters.Count == 0) return list.WithParameters(SyntaxFactory.SingletonSeparatedList(parameter));

        var last = parameters[^1];
        var separator = parameters.SeparatorCount > 0
            ? parameters.GetSeparator(parameters.SeparatorCount - 1)
            : SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space);
        var nodes = parameters.Take(parameters.Count - 1)
            .Append(last.WithoutTrailingTrivia())
            .Append(parameter.WithLeadingTrivia(parameters.SeparatorCount > 0 ? TransformRunner.Indent(last) : default)
                .WithTrailingTrivia(last.GetTrailingTrivia()));
        return list.WithParameters(SyntaxFactory.SeparatedList(nodes, parameters.GetSeparators().Append(separator)));
    }

    /// <summary>The constructor with the parameter added and the field assigned last, or null when it has no body.</summary>
    private static ConstructorDeclarationSyntax? WithDependency(ConstructorDeclarationSyntax constructor,
        ParameterSyntax parameter, StatementSyntax assignment, SyntaxTrivia eol)
    {
        constructor = constructor.WithParameterList(Append(constructor.ParameterList, parameter));
        if (constructor.Body is { } body)
            return constructor.WithBody(AppendStatement(body, assignment, eol));
        if (constructor.ExpressionBody is not { } arrow)
            return null;

        // `=> _a = a;` becomes a block holding that statement and the new one.
        var indent = TransformRunner.Indent(constructor);
        var inner = indent.Add(SyntaxFactory.Whitespace("    "));
        var block = SyntaxFactory.Block(
            SyntaxFactory.Token(indent, SyntaxKind.OpenBraceToken, SyntaxFactory.TriviaList(eol)),
            SyntaxFactory.List(new StatementSyntax[]
            {
                SyntaxFactory.ExpressionStatement(arrow.Expression.WithoutTrivia()).WithLeadingTrivia(inner).WithTrailingTrivia(eol),
                assignment.WithLeadingTrivia(inner).WithTrailingTrivia(eol)
            }),
            SyntaxFactory.Token(indent, SyntaxKind.CloseBraceToken, constructor.SemicolonToken.TrailingTrivia));
        constructor = constructor.Initializer is { } initializer
            ? constructor.WithInitializer(initializer.WithTrailingTrivia(eol))
            : constructor.WithParameterList(constructor.ParameterList.WithTrailingTrivia(eol));
        return constructor.WithExpressionBody(null).WithSemicolonToken(default).WithBody(block);
    }

    private static BlockSyntax AppendStatement(BlockSyntax block, StatementSyntax statement, SyntaxTrivia eol)
    {
        var multiline = block.OpenBraceToken.TrailingTrivia.Any(SyntaxKind.EndOfLineTrivia);
        if (!multiline)
            statement = statement.WithLeadingTrivia(block.Statements.Count == 0 ? default : SyntaxFactory.TriviaList())
                .WithTrailingTrivia(SyntaxFactory.Space);
        else if (block.Statements.Count > 0)
            statement = statement.WithLeadingTrivia(TransformRunner.Indent(block.Statements[^1])).WithTrailingTrivia(eol);
        else
            statement = statement.WithLeadingTrivia(Indent(block.CloseBraceToken).Add(SyntaxFactory.Whitespace("    "))).WithTrailingTrivia(eol);

        if (!multiline && block.Statements.Count > 0 && !block.Statements[^1].GetTrailingTrivia().Any(SyntaxKind.WhitespaceTrivia))
            block = block.ReplaceNode(block.Statements[^1], block.Statements[^1].WithTrailingTrivia(SyntaxFactory.Space));
        if (!multiline && block.Statements.Count == 0 && !block.OpenBraceToken.TrailingTrivia.Any(SyntaxKind.WhitespaceTrivia))
            block = block.WithOpenBraceToken(block.OpenBraceToken.WithTrailingTrivia(SyntaxFactory.Space));
        return block.AddStatements(statement);
    }

    private static SyntaxTriviaList Indent(SyntaxToken token) =>
        token.LeadingTrivia is { Count: > 0 } leading && leading[^1].IsKind(SyntaxKind.WhitespaceTrivia)
            ? SyntaxFactory.TriviaList(leading[^1])
            : SyntaxFactory.TriviaList();

    /// <summary>Inserts new members after the last field, or first when there is none, each on its own line.</summary>
    private static TypeDeclarationSyntax Insert(TypeDeclarationSyntax declaration, MemberDeclarationSyntax[] added, SyntaxTrivia eol)
    {
        var (indent, expanded) = TransformRunner.MemberIndent(declaration, eol);
        declaration = expanded;
        var members = declaration.Members;
        var lastField = members.LastOrDefault(m => m is FieldDeclarationSyntax);
        var index = lastField is null ? 0 : members.IndexOf(lastField) + 1;
        if (lastField is not null) indent = TransformRunner.Indent(lastField).ToFullString();

        var prepared = added.Select((m, i) => m
                .WithLeadingTrivia(i == 0 || m is FieldDeclarationSyntax
                    ? SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(indent))
                    : SyntaxFactory.TriviaList(eol, SyntaxFactory.Whitespace(indent)))
                .WithTrailingTrivia(eol))
            .ToList();
        // A field joins the fields' run as it is; anything else is set off from what follows.
        if ((lastField is null || added.Any(m => m is not FieldDeclarationSyntax))
            && index < members.Count && !members[index].GetLeadingTrivia().FirstOrDefault().IsKind(SyntaxKind.EndOfLineTrivia))
            prepared[^1] = prepared[^1].WithTrailingTrivia(eol, eol);
        return declaration.WithMembers(SyntaxFactory.List(members.InsertRange(index, prepared)));
    }
}
