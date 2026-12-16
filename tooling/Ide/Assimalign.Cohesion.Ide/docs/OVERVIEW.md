# Assimalign.Cohesion.Ide

An IDE window talks to a separate [tool host](../../Assimalign.Cohesion.Ide.Host/docs/OVERVIEW.md).
This library defines the contract both sides use to describe a resource tree, display
panels, run commands and execute queries. It depends only on the BCL. The host uses
the .NET 11 build. The [Visual Studio shell](../../../../extensions/VisualStudio/README.md)
uses the same sources targeting .NET 10. Other clients can implement the JSON protocol directly.

Every `ITool` implements `GetChildrenAsync` to list nodes and `GetBranchAsync` to
return those nodes together with any updated details for their parent.
Query tools implement `IQueryTool` and can also implement
`ILanguageTool` to provide completions, hover descriptions, syntax diagnostics
and syntax coloring. Every language tool implements `ClassifyAsync` to return UTF-16
spans and token kinds. Panels can identify the database model and tables can
distinguish database nulls from literal text.
Each tool's descriptor identifies it in the sidebar. The tool returns data for
the shell to render, including forms, file pickers, and modal questions. A tool can open a
multi-file picker, advertise file drops on a tree action, or resume a command with the
answer to a question. The [Database tool](../../Assimalign.Cohesion.Ide.Database/docs/OVERVIEW.md)
and [Web APIs tool](../../Assimalign.Cohesion.Ide.Web/docs/OVERVIEW.md)
share the contract. A `TextView` displays literal, read-only text such as an HTTP response body.

Use `IdeJsonContext.Default` for serialization and `RpcFraming` for streams. Send
`cohesion/initialize` with contract version 1 before making tool requests. The
[design](DESIGN.md) explains the message shapes, view kinds and ownership rules.

From the repository root, run the contract tests after building the repository tasks.

```sh
dotnet build build/Tasks/Assimalign.Cohesion.Build.Tasks.csproj -c Debug
dotnet test tooling/Ide/Assimalign.Cohesion.Ide/tests/Assimalign.Cohesion.Ide.Tests.csproj -c Debug
```
