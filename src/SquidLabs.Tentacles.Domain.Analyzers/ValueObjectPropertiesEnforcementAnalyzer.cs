using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SquidLabs.Domain.Analyzers;

/// <summary>
///     SL002: every property of a value object must itself be a value: a struct, an enum, a string or another
///     value object. Mutable reference types (lists, entities, arbitrary classes) would break record equality.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class ValueObjectPropertiesEnforcementAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "SL002";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Value object property is not a value",
        "Property '{0}' in value object '{1}' has type '{2}', which is not a value type, string or value object",
        "Design",
        DiagnosticSeverity.Error,
        true,
        "Record equality compares reference-typed properties by reference, so a value object may only hold structs, enums, strings and other value objects.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var marker = start.Compilation.GetTypeByMetadataName(ValueObjectSymbols.ValueObjectInterface);
            if (marker is null) return;
            start.RegisterSymbolAction(c => Analyze(c, marker), SymbolKind.NamedType);
        });
    }

    private static void Analyze(SymbolAnalysisContext context, INamedTypeSymbol marker)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) return;
        if (!ValueObjectSymbols.IsValueObject(type, marker)) return;

        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            // Skip compiler-generated members such as a record's EqualityContract, and static properties.
            if (property.IsImplicitlyDeclared || property.IsStatic) continue;
            if (property.Name == "EqualityContract") continue;
            if (IsAllowed(property.Type, marker)) continue;

            context.ReportDiagnostic(Diagnostic.Create(Rule, property.Locations.FirstOrDefault(), property.Name,
                type.Name, property.Type.ToDisplayString()));
        }
    }

    private static bool IsAllowed(ITypeSymbol type, INamedTypeSymbol marker)
    {
        // Type parameters are checked where the generic type is closed.
        if (type.TypeKind == TypeKind.TypeParameter) return true;
        return type.IsValueType ||
               type.SpecialType == SpecialType.System_String ||
               ValueObjectSymbols.IsValueObject(type, marker);
    }
}
