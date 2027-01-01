using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations;

/// <summary>
/// Declares one change set: the SQL that runs once, and what the log records about it.
/// </summary>
/// <remarks>
/// Each statement commits on its own. Nothing wraps a change set in a transaction automatically:
/// the SQL itself says what commits together, with <c>BEGIN</c> and <c>COMMIT</c>, once the engine
/// allows them in a script. An interrupted change set resumes after its last committed statement and
/// keeps its original text until it is finished. Put one change in one change set.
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
    /// The SQL to run once. Its checksum ignores comments and white space between tokens.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The SQL is blank.</exception>
    public SqlChangeSetBuilder Sql(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        _sql = sql;
        return this;
    }

    /// <summary>
    /// Sets the statements that undo the change. The database stores them with the change, so an
    /// older program that does not know the change can undo it.
    /// </summary>
    /// <param name="sql">The SQL that returns the structure to what it was. It is not part of the checksum.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The SQL is blank.</exception>
    /// <remarks>It runs only under <see cref="SqlChangeLogBuilder.AllowRollback"/>.</remarks>
    public SqlChangeSetBuilder Rollback(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        _rollbackSql = sql;
        return this;
    }

    /// <summary>
    /// Runs the change set again each time its SQL changes, instead of refusing the changed text.
    /// </summary>
    /// <returns>This builder.</returns>
    /// <remarks>
    /// Use it for SQL that replaces its object, such as <c>CREATE OR REPLACE VIEW</c>. It runs at
    /// its place in the log, so declare it after the tables it reads.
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
