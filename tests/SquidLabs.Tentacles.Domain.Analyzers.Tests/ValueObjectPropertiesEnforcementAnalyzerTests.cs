using Microsoft.CodeAnalysis.Testing;
using SquidLabs.Domain.Analyzers;

namespace SquidLabs.Tentacles.Domain.Analyzers.Tests;

public class ValueObjectPropertiesEnforcementAnalyzerTests
{
    private static DiagnosticResult SL002(string property, string type, string propertyType) =>
        new DiagnosticResult(ValueObjectPropertiesEnforcementAnalyzer.DiagnosticId,
                Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .WithArguments(property, type, propertyType);

    [Fact]
    public Task Values_strings_enums_and_value_objects_are_allowed() =>
        AnalyzerTest.RunAsync<ValueObjectPropertiesEnforcementAnalyzer>("""
            public enum Unit { Cm, Inch }
            public sealed record Measure(decimal Value, Unit Unit) : ValueObject;
            public sealed record Tolerance(Measure Plus, Measure Minus, string Note, System.DateTimeOffset At, int? Code) : ValueObject;
            """);

    [Fact]
    public Task List_property_is_reported() =>
        AnalyzerTest.RunAsync<ValueObjectPropertiesEnforcementAnalyzer>(
            "public sealed record Sizes(System.Collections.Generic.List<string> {|#0:Names|}) : ValueObject;",
            SL002("Names", "Sizes", "System.Collections.Generic.List<string>").WithLocation(0));

    [Fact]
    public Task Arbitrary_class_property_is_reported() =>
        AnalyzerTest.RunAsync<ValueObjectPropertiesEnforcementAnalyzer>("""
            public class Supplier { }
            public sealed record Quote(decimal Price, Supplier {|#0:From|}) : ValueObject;
            """,
            SL002("From", "Quote", "Supplier").WithLocation(0));

    [Fact]
    public Task Non_value_objects_are_ignored() =>
        AnalyzerTest.RunAsync<ValueObjectPropertiesEnforcementAnalyzer>(
            "public sealed record Dto(System.Collections.Generic.List<string> Names);");
}
