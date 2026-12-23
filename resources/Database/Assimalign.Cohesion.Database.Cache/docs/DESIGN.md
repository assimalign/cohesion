# Assimalign.Cohesion.Database.Cache — Design

## Model component boundaries

Cache is deferred. The catalog belongs in `src/Internal/Catalog/`, storage helpers in
`src/Internal/Storage/` and public storage types in `src/Storage/`. Internal components
use `Assimalign.Cohesion.Database.CacheDb.Internal`.

The future dependency direction is engine → Catalog → Storage → shared kernel. Cache currently has only a Class1 placeholder, so the architecture test and compiler-input export are removed: a successful check would enforce no component boundary. Restore both when Cache gains implementation, using the implemented models' folder and external-assembly rules in the area README. Build-generated resource accessors and assembly metadata are shared infrastructure, outside the three layers. No shipped-assembly visibility grant, wire or disk format, diagnostic code, or behavior is introduced.


Cache is deferred behind the Key-Value engine and currently has no implemented
engine, persistence, or lifecycle. Its empty source and test stubs do not define
the future Cache model architecture.

The only build correction in Phase 2 is the test project's item classification:
`xunit.runner.json` is content rather than a C# compile item. The stub test remains
unchanged. Future runtime implementation must compose the shared Database kernel
and follow the resource-area reference rules.

The test project references runner packages; runner configuration is a content
file owned by that project. This diagram shows those existing build dependencies.

```mermaid
flowchart LR
    Tests["Cache test project"] --> Runner["xUnit and test runner packages"]
    Tests --> Config["xunit.runner.json content"]
```


## Deferred conventions (#1470)

`CC` is reserved for Cache diagnostic identities under the [Database code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md).
Cache currently defines no runtime errors, factories, exception templates, wire protocol or disk
format. The existing placeholder `Class1` is sealed to follow the Database public-leaf rule;
its implicit public parameterless constructor remains. This introduces no Cache implementation.
Future errors use generated resources and explicit category/condition allocations rather than
adding a second code vocabulary. The Client and Language projects remain empty scaffolds.

## Placeholder documentation

The existing sealed `Class1` placeholder has an XML summary. It remains the same deferred public surface with implicit parameterless construction; this maintenance adds no Cache behavior.
