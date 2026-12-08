; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
COHFAB101 | Fabric | Error | A write-only declaration member is read or given a nested initializer
COHFAB102 | Fabric | Error | A declaration collection uses the wrong construction or conversion syntax
COHFAB103 | Fabric | Error | A declaration verb or platform section is used in the wrong section
COHFAB104 | Fabric | Error | A member is assigned on a declaration that does not support it
