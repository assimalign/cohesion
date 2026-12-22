# CohesionProject

Created with `dotnet new cohesion-database`. `Program.cs` owns the application entry point.
The SDK supplies .NET 11 executable, language, nullable and AOT defaults.

`Program.cs` declares the SQL engine, the `customers` database it owns and that database's schema.
The engine's build creates the database on first start and applies the schema before the server
listens on `cohesion-db://localhost:5740`. Configuration overrides the defaults, for example:

```bash
dotnet build
dotnet run
dotnet run -- --Database:Endpoint=cohesion-db://localhost:5741 --Database:DataPath=./data
```

The default listener accepts any claimed principal on loopback. If you set
`Database:Endpoint` to a wildcard or another non-loopback address, set
`server.Authenticator` in `Program.cs` as well. Otherwise `Build()` fails with `CK07103`.

Set the organization feed owner in `nuget.config`.
