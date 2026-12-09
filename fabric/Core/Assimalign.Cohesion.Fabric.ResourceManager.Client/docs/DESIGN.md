# Fabric resource manager HTTP client design

The client implements `IResourceManagerClient` with `System.Net.Http.HttpClient` and implements
`IApplicationRunner` using the shared deployment reporter. It references the application and
resource manager contracts. It owns its HTTP client, which disables automatic redirects and is
disposed by the caller.

The host's [HTTP design](../../Assimalign.Cohesion.Fabric.ResourceManager.Hosting/docs/DESIGN.md#http)
specifies the routes, document formats, status codes and tenant check. Create the client with
`ResourceManagerClient.Create(address, tenant, credential)`. The absolute HTTP address can have
an empty path or `/`. Path prefixes are unsupported. The client uses the supplied tenant to list
applications and rejects calls for another tenant with `KeyNotFoundException` before sending.
The client checks type registration before sending a resource read. Successful reads return typed
resources from the model serializer. The caller can cancel a request using its cancellation token.
The client uses an infinite timeout.

Deploy and change return results for 200 and 422. The client uses the code and message in the
error envelope. `refused` and `revisionConflict` become `InvalidOperationException`.
`invalidDocument` becomes `InvalidDataException`, `argument` becomes `ArgumentException`,
`accessDenied` becomes `UnauthorizedAccessException`, and `deploymentMissing` becomes
`KeyNotFoundException`. The client falls back to status mappings when the envelope is absent.
Other refusals, including 401 and 500, raise `HttpRequestException` with the response status.

Action output is a CLR value tree. Integers that fit in the signed 64-bit range decode as `long`.
Integers outside that range and other numbers arrive as `double`. Arrays and objects decode as
arrays and string-keyed dictionaries. The shared, internal
source-generated envelopes and typed resource model readers work without reflection.
