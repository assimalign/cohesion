# Hosting

The Hosting area coordinates host lifetimes for hosting builders and services. The base App
framework carries its library.

## Project map

| Project | Role |
| --- | --- |
| [Assimalign.Cohesion.Hosting](Assimalign.Cohesion.Hosting/docs/OVERVIEW.md) | Host composition, lifecycle, and services |

The host depends on Core.

```mermaid
flowchart LR
    Hosting["Assimalign.Cohesion.Hosting"] --> Core["Assimalign.Cohesion.Core"]
```
