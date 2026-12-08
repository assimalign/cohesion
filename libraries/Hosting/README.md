# Hosting

The Hosting area coordinates host lifetimes and supplies the program runtime contract to hosting
builders and services. The base App framework carries both libraries.

## Project map

| Project | Role |
| --- | --- |
| [Assimalign.Cohesion.Hosting](Assimalign.Cohesion.Hosting/docs/OVERVIEW.md) | Host composition, lifecycle, and services |
| [Assimalign.Cohesion.Hosting.Agent](Assimalign.Cohesion.Hosting.Agent/docs/OVERVIEW.md) | Runtime environment detection, validation, and the control-plane connection seam |

The host depends on the agent for the program runtime contract. Both libraries depend on Core.

```mermaid
flowchart LR
    Hosting["Assimalign.Cohesion.Hosting"] --> Agent["Assimalign.Cohesion.Hosting.Agent"]
    Hosting --> Core["Assimalign.Cohesion.Core"]
    Agent --> Core
```
