# Web APIs in the IDE

The **Web APIs** tool lets you inspect and call a Cohesion Web application running
in the Local environment. It ships inside the [IDE host](../../Assimalign.Cohesion.Ide.Host/docs/OVERVIEW.md).
The application publishes its address and routes on startup. When it maps OpenAPI
documents, expand the application to browse the live operations by tag.

## Send a request

1. Start a program that uses `WebApplication.CreateBuilder(args)` in Local.
2. Select **Web APIs** in the Cohesion tool picker and expand **Running locally**.
   Expand the program and a folder. If there are several documents, choose one first.
3. Open a route or operation with its default action. For a blank starting point,
   choose **New request** on the application. Both open an HTTP request file
   (`.chttp`) tied to the application and its host sequence.
4. Fill in any empty variables and choose **Run Query**. The request at the caret runs.
   Select across several requests to send each one in order.

For example, use this document with the [test program](../fixtures/Assimalign.Cohesion.Ide.Web.WebFixture/Program.cs).

```http
@id = 42

GET /orders/{{id}}

### Echo the order number
POST /echo
Content-Type: application/json

{"id": {{id}}}
```

**Cohesion Results** shows the method, URL, HTTP status, elapsed time, byte count,
headers and body for each response. JSON is indented. Errors link to the request.
A request can reach only a loopback listener listed in the program's `web.json`. After
restarting the application, run the same document again. Relative paths follow
the new port automatically. Update any absolute URLs that use the old port.

The tool uses the [IDE contract](../../Assimalign.Cohesion.Ide/docs/OVERVIEW.md),
the shared manifest and Web file readers, OpenAPI serialization and the BCL HTTP client.
It implements both tree requests. When a shell reloads a branch, it receives the
current children and keeps the parent details already on display.
See [Design](DESIGN.md) for the request grammar, limits and certificate policy.

Run the tests from the repository root. They build and start the fixture automatically.

```sh
dotnet test tooling/Ide/Assimalign.Cohesion.Ide.Web/tests/Assimalign.Cohesion.Ide.Web.Tests.csproj
```
