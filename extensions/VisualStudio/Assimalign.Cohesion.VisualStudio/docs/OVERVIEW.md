# Cohesion for Visual Studio

The extension opens the [IDE tools](../../../../tooling/Ide/Assimalign.Cohesion.Ide/docs/OVERVIEW.md)
in Visual Studio 2026. The VSIX includes the native host, so there is no separate tool server to
configure. See [Build and test](../README.md) for installation prerequisites.

## Declare a value object

In a `.csproj`, `.props` or `.targets` file, type `<` inside an `ItemGroup` and choose
`ValueType`. IntelliSense suggests metadata such as `RuntimeType` and lists its values,
including `Guid`. Hover over a name to see what it does and which default applies.

```xml
<ItemGroup>
    <ValueType Include="ValueObjects\OrderId.cs" RuntimeType="Guid" Namespace="Orders" />
</ItemGroup>
```

The Cohesion SDK uses the file name to generate an `OrderId` struct in `Orders`.
Keep the path in `Include`. You can write the metadata as attributes or child elements.

## Run a query

1. Open **View → Other Windows → Cohesion**. The new tab initially docks beside Solution Explorer.
2. Choose **Database** and expand **Running locally**. A program running in the Local environment
   publishes its engines and open databases. Expand a SQL database and its schema to inspect
   **Tables** and **Views**. Select a node to see its name, type and description.
3. Double-click the database for its default action or choose **New SQL query** from its context
   menu. The editor opens a scratch file such as `sample 1.csql`. OQL and GQL use `.coql` and
   `.cgql` on their respective nodes.
4. Type `SELECT 42 AS answer, 'x' AS label` in the SQL document. Choose **Run Query**, the only
   button on the Cohesion window toolbar. **View → Toolbars → Cohesion** shows the same toolbar.
   You can also use the editor context menu or press **Ctrl+K, Ctrl+Alt+Q**. A nonempty primary
   selection runs by itself. An empty selection runs the whole document.
5. **Cohesion Results** initially docks with Output. Check the **answer** and **label** headers.
   Repeated runs get numbered tabs. **Load more** fetches the next page. A diagnostic shows
   its line and column. Double-click an error or warning with a location to select the range
   in the open document. Closing a tab releases its rows. **Cancel** stops active requests.

A scratch file is under `%TEMP%\Cohesion\Queries`. Its target follows a rename while the document
stays open. Closing it or restarting the host clears that association. Reopen a query from the
tree to target a resource again. Editing a file extension or selecting a different node cannot
retarget a query. Run Query is available only on the four Cohesion extensions.
Empty scratch files are deleted at shutdown. Startup removes inactive session folders older
than seven days, including their contents. Use **Save As** outside this folder to keep a query.

## Send an HTTP request

Choose **Web APIs**, expand **Running locally** and select a Local Web program.
Double-click a route or OpenAPI operation to open a bound `.chttp` editor.
**New request** on the program starts with `GET /`. Type a value after each empty
`@name =` declaration. Completion offers HTTP methods, paths, headers and variables.

Use **Run Query** at the caret or select across `###` separators to send several
requests in order. **Cohesion Results** lists status, response headers and a
scrollable, read-only body. Only advertised loopback listeners are eligible.
An accepted untrusted or mismatched development certificate produces a warning.

## Query colors and IntelliSense

Open a query from the tree for suggestions from its database. In SQL, request
completion after `FROM` or type a table alias followed by a dot. Hover over a
table or column to inspect types. In GQL, try `MATCH (n:` for labels and `n.`
for property keys. OQL suggests collections after `FROM`. Files opened without
a target still get keywords and syntax errors as you type.

SQL, OQL and GQL have syntax colors even without a connection. On a bound
query, names such as tables and columns gain colors on the next edit after
browsing or IntelliSense loads the catalog.

In **Tools → Options → Environment → Fonts and Colors**, select **Text Editor**.
The five **Cohesion query** entries control functions, types, properties, parameters
and variables. Keywords, strings, numbers, operators and comments follow the
built-in editor settings.

Results and Details show the database model beside the title. The selected
results tab has an accent bar. Hover over a row to follow it across the grid.
Database nulls appear in italics, while the text `NULL` stays in regular type.

## Upload files to a Blob container

Open a container by name from a Blob database. Right-click the container and choose
**Upload files...** to select one or more files. To set an optional name prefix
or content type, open **Browse blobs**, choose **Upload files**, then **Choose files**.
When names already exist, choose **Replace all** or **Skip existing**, or cancel
the question. The Cohesion window shows byte progress and a **Cancel** button.
Uploads from **Browse blobs** refresh that results tab after the batch finishes.

## Connections and settings

Choose **Connections → Add connection** to open a dialog. **Connections added from the form last
only for this host session.** To supply settings at startup, create
`%LOCALAPPDATA%\Cohesion\ide-settings.json` with a JSON object keyed by tool id. For example,
replace the endpoint and database below with those of your program.

```json
{
  "cohesion.database": {
    "connections": [
      {
        "name": "Local orders",
        "endpoint": "cohesion-db://localhost:5740",
        "model": "Sql",
        "database": "orders",
        "principal": "anonymous"
      }
    ]
  }
}
```

The extension reads this file once per host start. It never writes it. Keep credentials out of
this file. If initialization fails, fix the file and choose **Restart** in the Cohesion window.
After a host crash, the Cohesion window shows up to 50 lines of host diagnostics.
**Restart** starts a fresh session with empty results.

The [Database tool](../../../../tooling/Ide/Assimalign.Cohesion.Ide.Database/docs/OVERVIEW.md)
defines the available actions. Downloads use the native save picker. See [Design](DESIGN.md)
for the ownership boundary and limitations.
