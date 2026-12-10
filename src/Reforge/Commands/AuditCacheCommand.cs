using System.CommandLine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reforge.Commands;

public static class AuditCacheCommand
{
    private static readonly HashSet<string> DefaultCacheMethodNames = new(StringComparer.Ordinal)
    {
        "Remove", "RemoveAsync", "Set", "SetAsync", "CreateEntry", "Evict", "EvictAsync"
    };

    public static Command Create(Option<string?> solutionOption, Option<OutputFormat> formatOption, Option<int?> limitOption)
    {
        var cacheMethodOption = new Option<string[]>("--cache-method")
        {
            Description = "Additional cache method names to recognize (e.g., InvalidateCache)",
            AllowMultipleArgumentsPerToken = true
        };

        var command = new Command("audit-cache", "Find SaveChangesAsync calls without corresponding cache eviction")
        {
            cacheMethodOption
        };

        AuditRuleRunner.SetAction(command, solutionOption, formatOption, limitOption, parseResult =>
            new Rule([.. DefaultCacheMethodNames, .. parseResult.GetValue(cacheMethodOption) ?? []]));

        return command;
    }

    private sealed class Rule(HashSet<string> cacheMethodNames) : IAuditRule
    {
        public string Command => "audit-cache";
        public string Subject => "issues";
        public string TelemetryArgs => "";
        public bool OnePerLocation => false;

        public void Check(SolutionDocument document, string solutionDir, List<ResultEntry> findings, CancellationToken ct)
        {
            foreach (var classDecl in document.Root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var classSymbol = document.Model.GetDeclaredSymbol(classDecl, ct) as INamedTypeSymbol;
                if (classSymbol is null)
                    continue;

                // Find constructor fields/params
                var (hasDbContext, cacheFieldNames) = AnalyzeClassDependencies(classSymbol);

                if (!hasDbContext || cacheFieldNames.Count == 0)
                    continue;

                // Build a set of method names in this class that touch the cache
                var methodsThatTouchCache = new HashSet<string>(StringComparer.Ordinal);
                foreach (var method in classDecl.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (MethodTouchesCache(method, cacheFieldNames, cacheMethodNames))
                        methodsThatTouchCache.Add(method.Identifier.Text);
                }

                // Now find methods that call SaveChanges but don't touch cache
                foreach (var method in classDecl.Members.OfType<MethodDeclarationSyntax>())
                {
                    if (!MethodCallsSaveChanges(method))
                        continue;

                    bool touchesCache = MethodTouchesCache(method, cacheFieldNames, cacheMethodNames);

                    // One-level-deep: check if any same-class method call touches cache
                    if (!touchesCache)
                    {
                        touchesCache = CallsSameClassMethodThatTouchesCache(
                            method, document.Model, classSymbol, methodsThatTouchCache, ct);
                    }

                    if (!touchesCache)
                    {
                        findings.Add(AuditRuleRunner.Finding(method.Identifier.GetLocation(), solutionDir,
                            $"{method.Identifier.Text} — SaveChangesAsync without cache eviction", classSymbol.Name));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Analyzes a class's constructor parameters and fields to determine if it has both
    /// a DbContext dependency and a cache dependency. Returns the cache field names.
    /// </summary>
    private static (bool hasDbContext, HashSet<string> cacheFieldNames) AnalyzeClassDependencies(INamedTypeSymbol classSymbol)
    {
        bool hasDbContext = false;
        var cacheFieldNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var member in classSymbol.GetMembers())
        {
            ITypeSymbol? fieldType = null;
            string? fieldName = null;

            if (member is IFieldSymbol field)
            {
                fieldType = field.Type;
                fieldName = field.Name;
            }
            else if (member is IPropertySymbol prop)
            {
                fieldType = prop.Type;
                fieldName = prop.Name;
            }

            if (fieldType is null || fieldName is null)
                continue;

            if (DbContextAnalyzer.IsDbContextType(fieldType))
                hasDbContext = true;

            if (IsCacheType(fieldType))
                cacheFieldNames.Add(fieldName);
        }

        // Also check constructor parameters (in case they aren't stored as fields with known names)
        foreach (var ctor in classSymbol.Constructors)
        {
            foreach (var param in ctor.Parameters)
            {
                if (DbContextAnalyzer.IsDbContextType(param.Type))
                    hasDbContext = true;
                // Constructor params with cache types might map to fields we already found
            }
        }

        return (hasDbContext, cacheFieldNames);
    }

    private static bool IsCacheType(ITypeSymbol type)
    {
        var name = type.Name;
        if (name is "IMemoryCache" or "IDistributedCache")
            return true;
        if (name.Contains("Cache"))
            return true;
        // Check interfaces
        foreach (var iface in type.AllInterfaces)
        {
            if (iface.Name is "IMemoryCache" or "IDistributedCache" || iface.Name.Contains("Cache"))
                return true;
        }
        return false;
    }

    private static bool MethodCallsSaveChanges(MethodDeclarationSyntax method)
    {
        if (method.Body is null && method.ExpressionBody is null)
            return false;

        var invocations = method.DescendantNodes().OfType<InvocationExpressionSyntax>();
        foreach (var invocation in invocations)
        {
            var methodName = GetInvokedMethodName(invocation);
            if (methodName is not null && WriteVocabulary.IsSaveChanges(methodName))
                return true;
        }
        return false;
    }

    private static bool MethodTouchesCache(
        MethodDeclarationSyntax method,
        HashSet<string> cacheFieldNames,
        HashSet<string> cacheMethodNames)
    {
        if (method.Body is null && method.ExpressionBody is null)
            return false;

        var invocations = method.DescendantNodes().OfType<InvocationExpressionSyntax>();
        foreach (var invocation in invocations)
        {
            if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                var receiverName = GetReceiverName(memberAccess.Expression);
                var invokedName = memberAccess.Name.Identifier.Text;

                if (receiverName != null && cacheFieldNames.Contains(receiverName) && cacheMethodNames.Contains(invokedName))
                    return true;
            }
        }
        return false;
    }

    private static bool CallsSameClassMethodThatTouchesCache(
        MethodDeclarationSyntax method,
        SemanticModel semanticModel,
        INamedTypeSymbol classSymbol,
        HashSet<string> methodsThatTouchCache,
        CancellationToken cancellationToken)
    {
        var invocations = method.DescendantNodes().OfType<InvocationExpressionSyntax>();
        foreach (var invocation in invocations)
        {
            var symbolInfo = semanticModel.GetSymbolInfo(invocation, cancellationToken);
            if (symbolInfo.Symbol is IMethodSymbol calledMethod)
            {
                if (SymbolEqualityComparer.Default.Equals(calledMethod.ContainingType, classSymbol))
                {
                    if (methodsThatTouchCache.Contains(calledMethod.Name))
                        return true;
                }
            }

            // Also handle simple name invocations (e.g., calling EvictUserCache(id))
            var invokedName = GetInvokedMethodName(invocation);
            if (invokedName != null && methodsThatTouchCache.Contains(invokedName))
                return true;
        }
        return false;
    }

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
    {
        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            IdentifierNameSyntax identifier => identifier.Identifier.Text,
            _ => null
        };
    }

    private static string? GetReceiverName(ExpressionSyntax expression)
    {
        return expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.Text,
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
            _ => null
        };
    }
}
