# Assimalign.Cohesion.Hosting.Agent

The App framework carries the kernel agent. The shared host captures its runtime information
when composing a program and exposes it to hosting builders and service factories through
`HostContext.ProgramRuntime`.

`IProgramRuntime` exposes managed status, the control-plane endpoint, bootstrap and trust-bundle
paths, resource identity, platform, tier, revision, application, and environment. The control-plane
endpoint is the activation signal. With the endpoint unset, managed values are absent.
The agent uses Core's runtime variable names and environment readers.

See [Design](DESIGN.md) for dependency direction, validation, and startup activation.
