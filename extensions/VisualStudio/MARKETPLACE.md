# Cohesion for Visual Studio

Browse a running Cohesion database, write a query in the editor and inspect the results
without leaving Visual Studio. This preview supports Visual Studio 2026 versions 18.11
and later in the 18.x line on Windows x64 and Arm64. The VSIX includes the native host.

## Run your first query

1. Open **View → Other Windows → Cohesion** and choose **Database**.
2. Expand **Running locally** to find a program running in the Local environment.
   You can also use **Connections → Add connection** for this session.
3. Right-click a SQL database and choose **New SQL query**. Try `SELECT 42 AS answer`.
4. Choose **Run Query** or press **Ctrl+K, Ctrl+Alt+Q**. Select text first to run just
   that selection. **Cohesion Results** shows the rows and messages for each run.
   Double-click an error with a location to return to the affected text.

Open SQL, OQL and GQL queries from the tree for completion suggestions from the selected
database. The target stays with the open document when you browse another database.
Use **Save As** outside the temporary query folder to keep the text.

You can also browse tables and views, inspect node details and upload files to a Blob
container. See the [walkthrough and connection settings](https://github.com/assimalign/cohesion/blob/main/extensions/VisualStudio/Assimalign.Cohesion.VisualStudio/docs/OVERVIEW.md).

## Edit a project file

In a `.csproj`, `.props` or `.targets` file, IntelliSense suggests `ValueType` inside an
`ItemGroup`. Choose `RuntimeType` to see values such as `Guid`. Tooltips explain each
setting and its default. You can enter metadata as attributes or child elements.
