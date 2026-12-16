; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
COHOAPI0001 | OpenApi | Error | [OpenApiOperation] declares an empty path
COHOAPI0002 | OpenApi | Error | Body declares both a model type and a schema reference
COHOAPI0003 | OpenApi | Warning | Path parameter generated as required
COHOAPI0004 | OpenApi | Error | Example declares conflicting value fields
COHOAPI0005 | OpenApi | Error | API key scheme missing parameter name or location
COHOAPI0006 | OpenApi | Warning | Advertised metadata provider cannot be composed
