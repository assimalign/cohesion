# Cohesion for VS Code

The extension bundles the [native IDE host](../../../tooling/Ide/Assimalign.Cohesion.Ide.Host/docs/OVERVIEW.md)
and renders its tools in VS Code. Each window has its own session. Under Remote SSH,
WSL and Dev Containers, the host, file paths and local discovery belong to the workspace
machine. See [Build and debug](../README.md) for prerequisites.

## Browse and query

1. Open **Cohesion** in the Activity Bar. The first tool is **Database**. If the
   host offers several tools, **Switch Tool** appears in the tree title.
2. Expand **Running locally**, the program, its engine and a database. Under a SQL
   schema, expand **Tables** or **Views**. Selecting any node updates **Details**.
   The inline play button runs the default action. Right-click and choose
   **Run Action...** for the full list, default first.
3. Open a query from a database. The first line shows **Run** and the bound target.
   SQL, OQL and GQL use `.csql`, `.coql` and `.cgql`. **Run Query** works from the
   editor title, context menu and **Ctrl+K Ctrl+Alt+Q** (**Cmd+K Cmd+Alt+Q** on macOS).
   An empty selection executes the whole file.
4. **Cohesion Results** opens beside Problems. Choose **Load more** to fetch the next
   page, or **JSON** to inspect the loaded rows. Use the arrow keys in a grid or on
   the tab strip. **Delete** on a tab releases the result. Click a message's line
   and column to select the range in the open source. The next run clears that
   document's execution diagnostics.
5. Use the default action on **Connections** to add a connection. The form opens
   in an editor. Correct any highlighted field and submit again. File transfers use
   VS Code file pickers and cancellable progress notifications.

A new query is untitled. **Save** uses the first workspace folder or the home directory
in an empty window. Use **Save As** for another location. A saved file contains only
the query text. Normal Save keeps the live binding. If a new path cannot be associated
with the original editor, or the document has closed, open a fresh query from the
tree and copy in the text. Selecting another node never redirects an open query.

## Send an HTTP request

Choose **Web APIs**, expand **Running locally** and select a Local Web program.
Use the inline action on a route or OpenAPI operation to open a bound `.chttp` editor.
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

The active color theme controls query colors. With semantic highlighting enabled,
VS Code adds catalog names and variables to the initial syntax colors. Themes
can assign the same color to more than one kind of name.

Results and Details show the database model beside the title. The selected
results tab has an accent bar. Hover over a row to follow it across the grid.
Database nulls appear in italics, while the text `NULL` stays in regular type.

## Upload files to a Blob container

Open a container by name from a Blob database. Right-click the container, choose
**Run Action... → Upload files...**, then select one or more files. In a local
window you can also drop files from the Explorer or desktop onto the container.
Use **Browse blobs → Upload files** to enter an optional name prefix or content
type before choosing files. Existing names trigger one question with **Skip existing**
as the default and **Replace all** as the other option. The notification reports byte progress
and supports **Cancel**. An upload started from the list refreshes its tab.

## Settings and recovery

Connections added interactively last until the host stops. For a connection available
at startup, supply the [Database tool's settings](../../../tooling/Ide/Assimalign.Cohesion.Ide.Database/docs/DESIGN.md#manual-connections-and-workspace-lifetime)
in VS Code settings. Keep credentials out of settings.

```json
{
  "cohesion.toolSettings": {
    "cohesion.database": {
      "connections": [
        { "name": "Local orders", "endpoint": "localhost:5740", "model": "Sql", "database": "orders" }
      ]
    }
  }
}
```

Run **Cohesion: Restart Host** after changing settings. **Output → Cohesion** shows
host diagnostics. Restart clears results, interactive connections and query bindings.
The [design](DESIGN.md) describes session and data ownership.
