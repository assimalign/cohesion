; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
COHORM0001 | Orm | Error | An entity or a containing type must be partial
COHORM0002 | Orm | Error | The class cannot be an entity
COHORM0003 | Orm | Error | A stored value is an entity or contains itself
COHORM0004 | Orm | Error | Value object cannot be stored and restored
COHORM0005 | Orm | Warning | An automatic property from another assembly cannot be restored
COHORM0006 | Orm | Error | An automatic relationship property has no visible setter
COHORM0007 | Orm | Warning | The type of a property is not visible to the build
COHORM0008 | Orm | Error | No entity can be generated from the model
COHORM0009 | Orm | Warning | Property of the model cannot be set again
COHORM0010 | Orm | Error | Property of an entity hides another
COHORM0011 | Orm | Error | Entity cannot be created from its stored values
