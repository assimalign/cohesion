# Fabric Resource Manager contracts

This project defines the public manager contracts for areas, platform implementations and store
authors (decided 2026-12-16). It references Fabric Core and Platforms. The
[hosting project](../../Assimalign.Cohesion.Fabric.ResourceManager.Hosting/docs/OVERVIEW.md)
provides the runnable manager, stores and HTTP endpoints. Neither project is packaged yet.

An area registers its `IResourceManagerProvider` implementations through
`IResourceManagerApplicationBuilder.AddProvider`. Register the editable properties of each category
with `AddPatchContract<TProperties>`. An area that supplies authorization can also call
`AddAccessProvider`. A platform groups providers under a platform name.

Provider authors must register a resource JSON converter for every category, including test resources, and enable `Assimalign.Cohesion.SourceGeneration.Fabric` in the test project.

A caller submits one complete Core `ResourceModel` per `ResourceScope` and uses a
`ResourceAddress` to read or change one resource. Match `ResourceManagerResult<TOutput>` against
the expected result or `ResourceManagerError`. A sequence of reads and writes can use the returned
revision as its next expected revision.

See the [design](DESIGN.md) for provider ordering, patches, actions, store responsibilities and
the current limits of the pipeline.
