using Microsoft.CodeAnalysis;

namespace SquidLabs.Domain.Analyzers;

internal static class ValueObjectSymbols
{
    public const string ValueObjectInterface = "SquidLabs.Tentacles.Domain.Objects.IValueObject";

    /// <summary>True when the type implements IValueObject directly or through a base type or interface.</summary>
    public static bool IsValueObject(ITypeSymbol type, INamedTypeSymbol marker)
    {
        if (SymbolEqualityComparer.Default.Equals(type, marker)) return true;
        foreach (var i in type.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(i, marker))
                return true;
        return false;
    }
}
