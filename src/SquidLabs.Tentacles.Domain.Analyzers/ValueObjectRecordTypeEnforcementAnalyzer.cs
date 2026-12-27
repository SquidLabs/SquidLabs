using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SquidLabs.Domain.Analyzers;

/// <summary>
///     SL001: a value object must be a record (class or struct), so it gets structural equality.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class ValueObjectRecordTypeEnforcementAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "SL001";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Value object must be a record",
        "Type '{0}' implements 'IValueObject' and must be declared as a record",
        "Design",
        DiagnosticSeverity.Error,
        true,
        "Value objects are compared by their values. Records generate that equality, so every value object must be a record class or record struct.");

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
        if (type.IsRecord || !ValueObjectSymbols.IsValueObject(type, marker)) return;

        foreach (var location in type.Locations)
            context.ReportDiagnostic(Diagnostic.Create(Rule, location, type.Name));
    }
}
