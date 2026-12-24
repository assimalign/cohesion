# Assimalign.Cohesion.Database.TcpSdkHost

This `Sdk.Database` executable uses the SDK's framework packs and has no project or package
references. KeyValuePair, Graph and Blob listen on plain TCP. Documents listens over TLS
with a certificate the program creates for this run.

Run `pwsh scripts/Install-Local.ps1 -Configuration Release -SkipLibraries` from the repository
root before building Database.Testing tests. The area's generated `global.json` pins
the locally packed SDK and framework version. The test project builds the fixture without
referencing its output assembly, then launches the copied self-contained apphost.

After all four servers start, the process prints
`READY|key-value-port|graph-port|blob-port|documents-port|certificate-sha256`.
Its parent checks the Documents certificate against that hash, authenticates and sends
Ping with each model family, then writes `STOP` on standard input. The fixture stops
the application and prints `STOPPED`.

See [DESIGN.md](docs/DESIGN.md) and [OVERVIEW.md](docs/OVERVIEW.md).
