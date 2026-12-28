# App.Database runtime framework design

The Database framework inventory is declared in this producer's
[Directory.Build.props](../Directory.Build.props). The sibling Refs producer imports that file,
so both runtime and reference packs consume this inventory, and an SDK consumer receives the
public Database family without adding model package references by hand.

`Documents.Client` and `Graph.Client` ship as NuGet-only packages. Consumers add those clients
explicitly; neither belongs to the shared framework's member list. The four ORM packages,
`Database.Sql.Orm` and its siblings, are NuGet-only too: the application that uses a database
references one, not the program that is the database. The Documents engine and
wire server remain framework members through `Database.Documents`. Future model-specific security
belongs in that engine assembly; the empty Security satellite has been removed. The installer release inventory and Database CI matrix include the delivered
client packages independently of framework membership.

An application using `Sdk.Database` gets `Sql.Schema`, `Sql.Schema.Migrations`,
`Graph.Schema` and `Graph.Schema.Migrations` through `App.Database` without adding
a package reference.

The inventory includes `Assimalign.Cohesion.Database.Sql.Schema` beside the SQL engine
and catalog. This package carries SQL declarations, canonical compiled schemas, validation,
and migration planning. The area root retains model-independent compiled-schema identity,
ownership, and provisioning contracts. Build-time Database SDK tasks reference the schema
package directly and do not load the SQL engine or its model storage and TCP server dependencies.

The public inventory also includes `Assimalign.Cohesion.Database.Sql.Schema.Migrations`.
This feature library references the engine and the portable schema package. SDK build tasks
continue to reference only the portable schema and SQL language projects in this family.

`Assimalign.Cohesion.Database.Graph.Schema` is public too. It turns C# declarations into GQL
statements and references Database, Graph.Language and Database.Types. The public
`Assimalign.Cohesion.Database.Graph.Schema.Migrations` assembly references the declaration
library and the Graph engine to apply the differences at database startup.

Every shipped inventory member is also listed in the Database CI matrix and the installer
release inventory. Validate assembly closure and package contents by packing this runtime
project after inventory changes. Model schema extraction changes delivery only; host
composition and runtime service ordering are unchanged.

Public and private framework members use separate unconditioned item groups. Splitting the
declarations preserves their evaluation order, membership and reference/runtime visibility;
compiler and AOT settings are inherited from the shared build rather than duplicated here.

`Database.Hosting.ApplicationModel` was a public member (#1785) until #1869 removed it with the
old application model on 2026-11-18.
