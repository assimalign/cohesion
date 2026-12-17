# Visual Studio

The [Cohesion extension](Assimalign.Cohesion.VisualStudio/docs/OVERVIEW.md) brings the IDE
tools to Visual Studio 2026. Build the [area solution](Assimalign.Cohesion.VisualStudio.slnx)
on Windows to produce a VSIX. See the [project README](Assimalign.Cohesion.VisualStudio/README.md)
for prerequisites and test commands.

The shell is developer tooling. Its only Cohesion assembly reference is the IDE contract.
It packages the host as an executable. The host loads **Database** and **Web APIs**.
Choose Web APIs to browse local routes or OpenAPI operations. A `.chttp` request
opens against the selected application. **Cohesion Results** shows the status,
headers and a read-only, monospaced body.

The arrows show the project references on each side of the process boundary.

```mermaid
flowchart LR
    Tests["VisualStudio.Tests"] --> Shell["VisualStudio"]
    Shell --> Contract["Ide"]
    Host["Ide.Host"] --> Contract
    Host --> Tool["Ide.Database"]
    Tool --> Contract
    Host --> Web["Ide.Web"]
    Web --> Contract
```

- [VisualStudio](Assimalign.Cohesion.VisualStudio/docs/DESIGN.md) owns the windows, controls, commands and editor integration.
- [VisualStudio.Tests](Assimalign.Cohesion.VisualStudio/tests/) exercises the models, client, embedded resources and published process.
- [Ide](../../tooling/Ide/Assimalign.Cohesion.Ide/docs/DESIGN.md) defines the shared messages.
- [Ide.Host](../../tooling/Ide/Assimalign.Cohesion.Ide.Host/docs/DESIGN.md) runs a session per IDE window.
- [Ide.Database](../../tooling/Ide/Assimalign.Cohesion.Ide.Database/docs/DESIGN.md) supplies the Database tool.
- [Ide.Web](../../tooling/Ide/Assimalign.Cohesion.Ide.Web/docs/DESIGN.md) supplies the Web APIs tool.
