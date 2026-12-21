# `cohesion-app` — one repo, an API and a database

`Acme.Api` and `Acme.Database` are ordinary executables with a `Program.cs`. `Acme.Api` reads its
database wire endpoint from `Database:Endpoint`.

`Acme.Database` defaults to `cohesion-db://localhost:5740` and accepts any claimed
principal on loopback. If its `Database:Endpoint` is a wildcard or another non-loopback
address, set `server.Authenticator` in `Acme.Database/Program.cs` as well.
Otherwise `Build()` fails with `CK07103`.

Each project's `Properties/launchSettings.json` selects environment `Local` for developer-machine
runs. Development uses strict deployed security. Use `dotnet run --no-launch-profile` when selecting
an environment through shell variables so launch settings do not override them.

```bash
dotnet run --project Acme.Database   # the database
dotnet run --project Acme.Api        # the API
```

Set the organization feed owner in `nuget.config`.
