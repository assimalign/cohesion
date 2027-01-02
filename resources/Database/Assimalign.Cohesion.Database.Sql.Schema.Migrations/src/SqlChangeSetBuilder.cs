using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations;

/// <summary>
/// Declares the SQL and history details of one change set.
/// </summary>
/// <remarks>
/// Each statement commits on its own. Scripts currently reject <c>BEGIN</c> and <c>COMMIT</c>.
/// After an interruption, restart with the exact SQL, author, comment and rollback text.
/// The engine resumes after the committed statements, including the final history INSERT.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlChangeSetBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlChangeSetBuilder
{
    private readonly string _id;
    private string? _author;
    private string? _comment;
    private string? _sql;
    private string? _rollbackSql;
    private bool _runsOnChange;

    internal SqlChangeSetBuilder(string id) => _id = id;

    internal string Id => _id;

    internal bool HasSql => _sql is not null;

    /// <summary>
    /// Records who wrote the change.
    /// </summary>
    /// <param name="name">The author, at most 128 characters. It is not part of the identity or the checksum.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The name is blank or too long.</exception>
    public SqlChangeSetBuilder Author(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > SqlChangeLogHistory.MaximumAuthorLength)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ChangeSetAuthorInvalid, SqlChangeLogHistory.MaximumAuthorLength), nameof(name));
        }
        _author = name;
        return this;
    }

    /// <summary>
    /// Records why the change was made.
    /// </summary>
    /// <param name="text">The reason. It is not part of the identity or the checksum.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The text is blank.</exception>
    public SqlChangeSetBuilder Comment(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        _comment = text;
        return this;
    }

    /// <summary>
    /// Sets the statements of the change, separated by semicolons.
    /// </summary>
    /// <param name="sql">
    /// The statements to run. Use a generated <c>SqlFiles</c> constant for a <c>.csql</c> file.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The SQL is blank.</exception>
    /// <remarks>
    /// The checksum keeps the exact token text, including case. A gap of white space or comments
    /// between tokens counts as one space. Touching tokens stay together. Leading and trailing
    /// gaps and trailing semicolons do not count. A comment alone is not a statement.
    /// </remarks>
    public SqlChangeSetBuilder Sql(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        _sql = sql;
        return this;
    }

    /// <summary>
    /// Stores SQL for a future rollback alongside the change.
    /// </summary>
    /// <param name="sql">The SQL that returns the structure to what it was. It is not part of the checksum.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The SQL is blank.</exception>
    /// <remarks>
    /// Rehearsal runs this SQL and then tries the change again. A comment alone means there is
    /// nothing to undo. An older program using <see cref="SqlChangeLogBuilder.AllowRollback"/>
    /// uses the newest rollback SQL stored by an execution of this change. Editing this value
    /// alone does not update a recorded execution. Dropping a column or table loses its data.
    /// </remarks>
    public SqlChangeSetBuilder Rollback(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        _rollbackSql = sql;
        return this;
    }

    /// <summary>
    /// Runs a completed change set again when its SQL checksum changes.
    /// </summary>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// The SQL must be able to run again. Rehearsal runs it twice in a row at its place in the log.
    /// Declare a view after the tables it reads. Prefer <c>DROP VIEW IF EXISTS V; CREATE VIEW V AS ...</c>
    /// so an older definition can run again with fewer columns. Group dependent views in one change
    /// set and drop them in reverse creation order first. Supply <see cref="Rollback"/> SQL too.
    /// On a fresh installation the view may have no earlier definition to restore.
    /// Each rerun adds a history row. An older program skips reruns while it leaves newer
    /// change sets in place.
    /// An interrupted change set still requires its original text.
    /// </remarks>
    public SqlChangeSetBuilder RunOnChange()
    {
        _runsOnChange = true;
        return this;
    }

    internal SqlChangeSet Build() => new(_id, _author, _comment, _sql!, _rollbackSql, _runsOnChange);

    private sealed class DebugView
    {
        public DebugView(SqlChangeSetBuilder value) => _ = value;
    }
}
