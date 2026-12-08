# Assimalign.Cohesion.SourceGeneration.Fabric Overview

The Fabric authoring analyzer explains rejected AppHost spellings alongside C# compiler errors.
It is loaded by the compiler when building the Fabric test projects and the AppHost design copy.

| Error | Reports |
| --- | --- |
| `COHFAB101` | A read or nested initializer on a write-only declaration property or map entry |
| `COHFAB102` | Construction of a declaration list with `new`, assignment of a kept list or array, or bracket syntax for a map or settings |
| `COHFAB103` | Root `Add`, a nested platform section, or a networking verb on the wrong section |
| `COHFAB104` | A platform block or provider-specific member assigned to an unsupported declaration |

See [DESIGN.md](DESIGN.md) for the matching and delivery boundaries.
