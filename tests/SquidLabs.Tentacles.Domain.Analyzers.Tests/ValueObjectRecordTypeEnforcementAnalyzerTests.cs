using Microsoft.CodeAnalysis.Testing;
using SquidLabs.Domain.Analyzers;

namespace SquidLabs.Tentacles.Domain.Analyzers.Tests;

public class ValueObjectRecordTypeEnforcementAnalyzerTests
{
    private static DiagnosticResult SL001(string name) =>
        new DiagnosticResult(ValueObjectRecordTypeEnforcementAnalyzer.DiagnosticId,
                Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .WithArguments(name);

    [Fact]
    public Task Class_implementing_IValueObject_is_reported() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public class {|#0:Sku|} : IValueObject { public string Code { get; } = \"\"; }",
            SL001("Sku").WithLocation(0));

    [Fact]
    public Task Struct_implementing_IValueObject_is_reported() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public struct {|#0:Sku|} : IValueObject { public int Code { get; } }",
            SL001("Sku").WithLocation(0));

    [Fact]
    public Task Class_implementing_IValueObject_through_another_interface_is_reported() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public interface IMeasurement : IValueObject { }\npublic class {|#0:Inches|} : IMeasurement { }",
            SL001("Inches").WithLocation(0));

    [Fact]
    public Task Record_class_is_allowed() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public record Sku(string Code) : IValueObject;");

    [Fact]
    public Task Record_struct_is_allowed() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public readonly record struct Sku(int Code) : IValueObject;");

    [Fact]
    public Task Record_deriving_from_ValueObject_is_allowed() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public sealed record Sku(string Code) : ValueObject;");

    [Fact]
    public Task Unrelated_class_is_ignored() =>
        AnalyzerTest.RunAsync<ValueObjectRecordTypeEnforcementAnalyzer>(
            "public class Style { }");
}
