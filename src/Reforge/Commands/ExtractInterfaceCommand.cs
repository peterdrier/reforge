using System.CommandLine;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Reforge.Commands;

/// <summary>
/// <c>extract-interface</c> — declares an interface from a class's public instance methods, in a
/// new file beside it, and makes the class implement it.
/// </summary>
/// <remarks>
/// Signatures are copied from the declarations as written — parameter names, <c>ref</c>/<c>out</c>/
/// <c>in</c>/<c>params</c>, default values, generic constraints — with only the attributes that
/// mean something on an interface (<c>[Obsolete]</c>, nullable-analysis and caller-info ones).
/// <c>--read-only</c> keeps the methods the surface score classifies as reads, so the result is
/// the read interface <c>writeCapableInterfaceUsedReadOnly</c> asks for.
/// </remarks>
public static class ExtractInterfaceCommand
{
    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption)
    {
        var typeArg = new Argument<string>("type") { Description = "The class or struct to extract from" };
        var nameOption = new Option<string>("--name") { Description = "The interface's name, e.g. IOrderReader" };
        nameOption.Required = true;
        var methodsOption = new Option<string?>("--methods") { Description = "Comma-separated method names to include. Default: every public instance method" };
        var readOnlyOption = new Option<bool>("--read-only") { Description = "Only the methods classified as reads" };
        var fileOption = new Option<string?>("--file") { Description = "The new file's path. Default: <name>.cs beside the type" };
        var applyOption = TransformRunner.ApplyOption();
        var command = new Command("extract-interface",
            "Extract an interface from a class's public instance methods into a new file and implement it. Prints the diff; --apply writes it once it compiles.")
        {
            typeArg, nameOption, methodsOption, readOnlyOption, fileOption, applyOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var type = parseResult.GetValue(typeArg)!;
            var name = parseResult.GetValue(nameOption)!;
            var methods = parseResult.GetValue(methodsOption);
            var readOnly = parseResult.GetValue(readOnlyOption);
            var file = parseResult.GetValue(fileOption) is { } f ? Path.GetFullPath(f) : null;
            var args = $"{type} --name {name}" + (methods is null ? "" : $" --methods {methods}")
                + (readOnly ? " --read-only" : "") + (file is null ? "" : $" --file {file}");
            return await TransformRunner.RunAsync("extract-interface", parseResult.GetValue(solutionOption), args,
                parseResult.GetValue(formatOption), parseResult.GetValue(applyOption),
                (solution, token) => PlanAsync(solution, type, name, SplitNames(methods), readOnly, file, token), ct);
        });

        return command;
    }

    private static string[]? SplitNames(string? methods) =>
        methods?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <param name="file">The new file; relative to the solution directory unless rooted. Null: beside the type.</param>
    internal static async Task<TransformResult> PlanAsync(Solution solution, string typeQuery, string name,
        IReadOnlyList<string>? methods, bool readOnly, string? file, CancellationToken ct)
    {
        if (RenameCommand.InvalidName(name) is { } why)
            return new TransformRefusal(why);
        return await TransformRunner.ResolveThenAsync(solution, typeQuery,
            symbol => ExtractAsync(solution, symbol, name, methods, readOnly, file, ct), s => s is INamedTypeSymbol);
    }

    private static async Task<TransformResult> ExtractAsync(Solution solution, ISymbol symbol, string name,
        IReadOnlyList<string>? methodNames, bool readOnly, string? file, CancellationToken ct)
    {
        if (symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsStatic: false } type)
            return new TransformRefusal($"'{symbol.ToDisplayString()}' is not a non-static class or struct.");
        var typeName = type.ToDisplayString();
        if (type.ContainingType is not null)
            return new TransformRefusal($"'{typeName}' is a nested type; extract-interface takes a top-level one.");
        if (type.ContainingNamespace.GetTypeMembers(name).FirstOrDefault() is { } existing)
            return new TransformRefusal($"'{existing.ToDisplayString()}' already exists.");

        var (selected, refusal) = await SelectAsync(solution, type, methodNames, readOnly, ct);
        if (refusal is not null)
            return new TransformRefusal(refusal);

        var primary = (TypeDeclarationSyntax)TransformRunner.PrimaryDeclaration(type).GetSyntax(ct);
        var document = solution.GetDocument(primary.SyntaxTree);
        if (document?.FilePath is not { } typeFile || document.Project.FilePath is not { } projectFile)
            return new TransformRefusal($"'{typeName}' is not declared in a file of a project on disk.");
        var path = file is null
            ? Path.Combine(Path.GetDirectoryName(typeFile)!, name + ".cs")
            : Path.GetFullPath(file, LocationHelper.GetSolutionDirectory(solution));
        if (FileProblem(solution, path, projectFile) is { } problem)
            return new TransformRefusal(problem);

        var eol = TransformRunner.Eol((await document.GetTextAsync(ct)).ToString());
        var (source, typeParameters) = await InterfaceSourceAsync(solution, type, primary, name, selected, eol, ct);

        // The class (on the part that already lists base types, if any) implements the interface.
        var root = (CompilationUnitSyntax)await primary.SyntaxTree.GetRootAsync(ct);
        var declarations = type.DeclaringSyntaxReferences.Select(r => r.Span).ToHashSet();
        var parts = root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(d => declarations.Contains(d.Span)).ToList();
        var target = parts.FirstOrDefault(d => d.BaseList is not null) ?? parts.First(d => d.Span == primary.Span);
        var addedBase = new SyntaxAnnotation();
        var implemented = SyntaxFactory.ParseTypeName(typeParameters.Count == 0 ? name : $"{name}<{string.Join(", ", typeParameters)}>")
            .WithAdditionalAnnotations(addedBase);
        var rewritten = root.ReplaceNode(target, WithBaseType(target, implemented));
        var addedSpan = rewritten.GetAnnotatedNodes(addedBase).Single().Span;
        var after = solution.WithDocumentSyntaxRoot(document.Id, rewritten);

        // Added to every project compiling the type's file, so each target framework is verified.
        var folders = Path.GetRelativePath(Path.GetDirectoryName(projectFile)!, Path.GetDirectoryName(path)!)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(f => f != ".").ToList();
        foreach (var project in solution.Projects.Where(p => p.FilePath == projectFile))
            after = after.AddDocument(DocumentId.CreateNewId(project.Id), Path.GetFileName(path), SourceText.From(source), folders, path);
        after = await TransformRunner.PropagateToLinkedDocumentsAsync(solution, after, ct);
        var linked = document.GetLinkedDocumentIds().Append(document.Id).ToHashSet();
        foreach (var (original, edited) in TransformBindings.AffectedDocuments(solution, after))
        {
            var oldNames = Names(await original.GetSyntaxRootAsync(ct)).ToArray();
            if (oldNames.Length == 0) continue;
            var newNames = Names(await edited.GetSyntaxRootAsync(ct))
                .Where(n => !linked.Contains(edited.Id) || !addedSpan.Contains(n.Span)).ToArray();
            if (oldNames.Length != newNames.Length)
                return new TransformRefusal($"Cannot extract '{name}': existing names in {original.Name} could not be matched after the edit.");
            var oldModel = await original.GetSemanticModelAsync(ct);
            var newModel = await edited.GetSemanticModelAsync(ct);
            if (oldModel is null || newModel is null) continue;
            foreach (var (oldName, newName) in oldNames.Zip(newNames))
            {
                var previous = oldModel.GetSymbolInfo(oldName, ct).Symbol;
                var current = newModel.GetSymbolInfo(newName, ct).Symbol;
                if (previous is null || (current is not null && TransformBindings.Key(previous) == TransformBindings.Key(current)))
                    continue;
                return new TransformRefusal($"Cannot extract '{name}': the name '{oldName}' at {TransformBindings.Where(original, oldName)} " +
                    $"would no longer refer to '{previous.ToDisplayString()}'.");
            }
        }
        return new TransformPlan(after);

        IEnumerable<SimpleNameSyntax> Names(SyntaxNode? syntax) =>
            syntax?.DescendantNodes(descendIntoTrivia: true).OfType<SimpleNameSyntax>()
                .Where(n => (n.Identifier.ValueText == name || n.Identifier.ValueText + "Attribute" == name)
                    && n.Parent is not MemberBindingExpressionSyntax
                    && (n.Parent is not MemberAccessExpressionSyntax access || access.Name != n)
                    && (n.Parent is not QualifiedNameSyntax qualified || qualified.Right != n)
                    && (n.Parent is not AliasQualifiedNameSyntax alias || alias.Name != n)) ?? [];
    }

    /// <summary>The public instance methods to extract, in declaration order, or why there are none.</summary>
    private static async Task<(List<IMethodSymbol> Methods, string? Refusal)> SelectAsync(Solution solution, INamedTypeSymbol type,
        IReadOnlyList<string>? names, bool readOnly, CancellationToken ct)
    {
        var typeName = type.ToDisplayString();
        var candidates = type.GetMembers().OfType<IMethodSymbol>()
            .Where(m => m is { MethodKind: MethodKind.Ordinary, IsStatic: false, DeclaredAccessibility: Accessibility.Public }
                && !OverridesObject(m))
            .ToList();

        var selected = candidates;
        if (names is { Count: > 0 })
        {
            if (names.FirstOrDefault(n => candidates.All(m => m.Name != n)) is { } missing)
                return ([], candidates.Count == 0
                    ? $"'{typeName}' has no public instance method '{missing}'; it has none at all."
                    : $"'{typeName}' has no public instance method '{missing}'. Its public instance methods: {string.Join(", ", candidates.Select(m => m.Name).Distinct())}.");
            selected = candidates.Where(m => names.Contains(m.Name)).ToList();
        }

        if (readOnly)
        {
            var dir = LocationHelper.GetSolutionDirectory(solution);
            var classified = await SolutionClassifier.ClassifyAsync(solution, SurfaceScoreConfig.LoadOrDefault(null, dir, out _), dir, ct);
            var behaviour = await MethodBehaviourAnalyzer.AnalyzeAsync(solution, classified, ct);
            var writes = selected.Where(behaviour.IsWrite).ToList();
            if (names is { Count: > 0 } && writes.Count > 0)
                return ([], $"--read-only: {string.Join(", ", writes.Select(m => m.ToDisplayString()))} write(s) state.");
            selected = selected.Except(writes).ToList();
        }

        return selected.Count == 0
            ? ([], $"'{typeName}' has no public instance methods{(readOnly ? " that only read" : "")} to extract.")
            : (selected, null);
    }

    private static bool OverridesObject(IMethodSymbol method)
    {
        for (var m = method.OverriddenMethod; m is not null; m = m.OverriddenMethod)
            if (m.ContainingType.SpecialType == SpecialType.System_Object) return true;
        return false;
    }

    private static string? FileProblem(Solution solution, string path, string projectFile)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return $"{path} is not a .cs file.";
        if (File.Exists(path) || solution.Projects.SelectMany(p => p.Documents)
                .Any(d => string.Equals(d.FilePath, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            return $"{path} already exists.";
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            return $"{Path.GetDirectoryName(path)} does not exist.";
        var projectDir = Path.GetDirectoryName(projectFile)! + Path.DirectorySeparatorChar;
        if (!path.StartsWith(projectDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return $"{path} is outside {Path.GetFileName(projectFile)}'s directory, so the project would not compile it.";
        var relativeFolders = Path.GetRelativePath(Path.GetDirectoryName(projectFile)!, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[..^1];
        if (relativeFolders.Any(f => f.StartsWith('.') || f.Equals("obj", StringComparison.OrdinalIgnoreCase) || f.Equals("bin", StringComparison.OrdinalIgnoreCase)))
            return $"{path} sits in a folder excluded by the SDK default compile glob.";
        if (!IncrementalWorkspaceUpdater.UsesDefaultCompileGlob(projectFile))
            return $"{Path.GetFileName(projectFile)} customises compile items (or is not SDK-style), so a new file at {path} is not guaranteed to be included by MSBuild.";
        return null;
    }

    /// <summary>
    /// The new file's text, and the type's type parameters the interface takes: those its methods'
    /// signatures name.
    /// </summary>
    private static async Task<(string Source, List<string> TypeParameters)> InterfaceSourceAsync(Solution solution,
        INamedTypeSymbol type, TypeDeclarationSyntax primary, string name, List<IMethodSymbol> methods, string eol, CancellationToken ct)
    {
        var fileScoped = primary.Ancestors().OfType<FileScopedNamespaceDeclarationSyntax>().Any();
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        var indent = ns is null || fileScoped ? "    " : "        ";

        var imports = new SortedSet<string>(Comparer<string>.Create(CompareUsings));
        var usedTypeParameters = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<string>();
        var documented = false;
        foreach (var method in methods)
        {
            var declaration = (MethodDeclarationSyntax)await method.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct);
            var model = await solution.GetDocument(declaration.SyntaxTree)!.GetSemanticModelAsync(ct);
            var (signature, copied) = Signature(declaration, model!);
            Collect(copied, model!, type, imports, usedTypeParameters, ct);

            var doc = declaration.GetLeadingTrivia().FirstOrDefault(t => t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia));
            var text = new StringBuilder();
            if (doc != default)
            {
                documented = true;
                foreach (var line in doc.ToFullString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                    text.Append(indent).Append(line).Append(eol);
            }
            foreach (var line in signature.NormalizeWhitespace(eol: eol).ToFullString().Split(eol))
                text.Append(indent).Append(line).Append(eol);
            members.Add(text.ToString());
        }

        var typeParameters = type.TypeParameters.Select(t => t.Name).Where(usedTypeParameters.Contains).ToList();
        var constraints = primary.ConstraintClauses.Where(c => typeParameters.Contains(c.Name.Identifier.ValueText)).ToList();
        Collect(constraints, (await solution.GetDocument(primary.SyntaxTree)!.GetSemanticModelAsync(ct))!, type, imports, usedTypeParameters, ct);

        var globalUsings = await TransformRunner.GlobalUsingsAsync(solution.GetDocument(primary.SyntaxTree)!.Project, ct);
        imports.RemoveWhere(i => globalUsings.Contains(i) || ns is not null && (ns == i || ns.StartsWith(i + ".", StringComparison.Ordinal)));

        var sb = new StringBuilder();
        foreach (var import in imports)
            sb.Append(import.StartsWith("using ", StringComparison.Ordinal) ? import : $"using {import};").Append(eol);
        if (imports.Count > 0) sb.Append(eol);

        var outer = "";
        if (ns is not null && fileScoped) sb.Append($"namespace {ns};").Append(eol).Append(eol);
        else if (ns is not null)
        {
            sb.Append($"namespace {ns}").Append(eol).Append('{').Append(eol);
            outer = "    ";
        }

        var access = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        sb.Append(outer).Append($"{access} interface {name}");
        if (typeParameters.Count > 0) sb.Append('<').Append(string.Join(", ", typeParameters)).Append('>');
        foreach (var clause in constraints) sb.Append(' ').Append(clause.NormalizeWhitespace().ToFullString());
        sb.Append(eol).Append(outer).Append('{').Append(eol);
        sb.Append(string.Join(documented ? eol : "", members));
        sb.Append(outer).Append('}').Append(eol);
        if (ns is not null && !fileScoped) sb.Append('}').Append(eol);
        return (sb.ToString(), typeParameters);
    }

    /// <summary>
    /// The method's signature as an interface member — no modifiers or body, only the attributes an
    /// interface keeps — and the original nodes it copies, whose names the new file must resolve.
    /// </summary>
    private static (MethodDeclarationSyntax Signature, List<SyntaxNode> Copied) Signature(MethodDeclarationSyntax method, SemanticModel model)
    {
        var copied = new List<SyntaxNode> { method.ReturnType };
        if (method.TypeParameterList is { } typeParameters) copied.Add(typeParameters);
        copied.AddRange(method.ConstraintClauses);
        var parameters = method.ParameterList.Parameters.Select(p =>
        {
            if (p.Type is { } t) copied.Add(t);
            if (p.Default is { } d) copied.Add(d);
            return p.WithAttributeLists(Kept(p.AttributeLists, model, KeptOnParameter, copied)).WithoutTrivia();
        }).ToList();

        var signature = SyntaxFactory.MethodDeclaration(
            Kept(method.AttributeLists, model, KeptOnMethod, copied),
            default,
            method.ReturnType.WithoutTrivia(),
            null,
            method.Identifier.WithoutTrivia(),
            method.TypeParameterList?.WithoutTrivia(),
            SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(parameters)),
            SyntaxFactory.List(method.ConstraintClauses.Select(c => c.WithoutTrivia())),
            null,
            null,
            SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        return (signature, copied);
    }

    private static bool KeptOnMethod(INamedTypeSymbol attribute) =>
        attribute.ToDisplayString() == "System.ObsoleteAttribute" || InNamespace(attribute, "System.Diagnostics.CodeAnalysis");

    private static bool KeptOnParameter(INamedTypeSymbol attribute) =>
        InNamespace(attribute, "System.Diagnostics.CodeAnalysis")
        || InNamespace(attribute, "System.Runtime.CompilerServices") && attribute.Name.StartsWith("Caller", StringComparison.Ordinal);

    private static bool InNamespace(INamedTypeSymbol type, string ns) => type.ContainingNamespace.ToDisplayString() == ns;

    private static SyntaxList<AttributeListSyntax> Kept(SyntaxList<AttributeListSyntax> lists, SemanticModel model,
        Func<INamedTypeSymbol, bool> keep, List<SyntaxNode> copied)
    {
        var result = new List<AttributeListSyntax>();
        foreach (var list in lists)
        {
            var kept = list.Attributes.Where(a => model.GetSymbolInfo(a).Symbol?.ContainingType is { } attribute && keep(attribute)).ToList();
            copied.AddRange(kept);
            if (kept.Count > 0) result.Add(list.WithAttributes(SyntaxFactory.SeparatedList(kept)).WithoutTrivia());
        }
        return SyntaxFactory.List(result);
    }

    /// <summary>
    /// What the copied nodes need in the new file — a namespace import, or a whole alias directive —
    /// and the type's own type parameters they name.
    /// </summary>
    private static void Collect(IEnumerable<SyntaxNode> copied, SemanticModel model, INamedTypeSymbol type,
        SortedSet<string> imports, HashSet<string> typeParameters, CancellationToken ct)
    {
        foreach (var name in copied.SelectMany(c => c.DescendantNodesAndSelf()).OfType<SimpleNameSyntax>())
        {
            if (name.Parent is QualifiedNameSyntax { Right: var right } && right == name) continue;
            if (name.Parent is MemberAccessExpressionSyntax { Name: var member } && member == name) continue;
            if (name.Parent is AliasQualifiedNameSyntax) continue;

            if (model.GetAliasInfo(name, ct) is { } alias)
            {
                if (alias.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is UsingDirectiveSyntax { GlobalKeyword.RawKind: 0 } directive)
                    imports.Add(directive.WithoutTrivia().ToFullString());
                continue;
            }
            switch (model.GetSymbolInfo(name, ct).Symbol)
            {
                case ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter
                    when TransformRunner.IsSame(parameter.DeclaringType!, type):
                    typeParameters.Add(parameter.Name);
                    break;
                case INamedTypeSymbol { ContainingType: null, ContainingNamespace.IsGlobalNamespace: false } named:
                    imports.Add(named.ContainingNamespace.ToDisplayString());
                    break;
                case IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { ContainingType: null, ContainingNamespace.IsGlobalNamespace: false } attribute }:
                    imports.Add(attribute.ContainingNamespace.ToDisplayString());
                    break;
            }
        }
    }

    private static int CompareUsings(string a, string b)
    {
        bool alias(string s) => s.StartsWith("using ", StringComparison.Ordinal);
        bool system(string s) => s == "System" || s.StartsWith("System.", StringComparison.Ordinal);
        if (alias(a) != alias(b)) return alias(a) ? 1 : -1;
        if (system(a) != system(b)) return system(a) ? -1 : 1;
        return string.CompareOrdinal(a, b);
    }

    /// <summary>Adds a base type at the end of the base list, creating the list (<c> : I</c>) if there is none.</summary>
    private static TypeDeclarationSyntax WithBaseType(TypeDeclarationSyntax declaration, TypeSyntax baseType)
    {
        if (declaration.BaseList is { } list)
        {
            var last = list.Types[^1];
            var types = list.Types.Take(list.Types.Count - 1).Append(last.WithoutTrailingTrivia())
                .Append(SyntaxFactory.SimpleBaseType(baseType).WithTrailingTrivia(last.GetTrailingTrivia()));
            var separators = list.Types.GetSeparators().Append(SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space));
            return declaration.WithBaseList(list.WithTypes(SyntaxFactory.SeparatedList(types, separators)));
        }

        var previous = declaration.ParameterList?.CloseParenToken ?? declaration.TypeParameterList?.GreaterThanToken ?? declaration.Identifier;
        var trailing = previous.TrailingTrivia;
        declaration = declaration.ReplaceToken(previous, previous.WithTrailingTrivia());
        return declaration.WithBaseList(SyntaxFactory.BaseList(
            SyntaxFactory.Token(SyntaxKind.ColonToken).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space),
            SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(SyntaxFactory.SimpleBaseType(baseType).WithTrailingTrivia(trailing))));
    }
}
