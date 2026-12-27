; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SL001 | Design | Error | ValueObjectRecordTypeEnforcementAnalyzer, value objects (`IValueObject`) must be records.
SL002 | Design | Error | ValueObjectPropertiesEnforcementAnalyzer, value object properties must be structs, enums, strings or value objects.
