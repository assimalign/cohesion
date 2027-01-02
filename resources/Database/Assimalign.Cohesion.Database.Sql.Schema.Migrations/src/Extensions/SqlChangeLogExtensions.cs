using System;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations;

/// <summary>
/// Declares a change log whose change sets run once, in order, during the engine build.
/// </summary>
public static class SqlChangeLogExtensions
{
    private static readonly ConditionalWeakTable<SqlDatabaseBuilder, SqlChangeLogBuilder> _logs = new();

    internal static bool HasDeclaration(SqlDatabaseBuilder builder) => _logs.TryGetValue(builder, out _);

    extension(SqlDatabaseBuilder builder)
    {
        /// <summary>
        /// Adds change sets to the change log of this database. The first call sets the position of
        /// the log among the scripts of the database, and later calls append to it.
        /// </summary>
        /// <param name="declare">Declares the change sets in execution order.</param>
        /// <returns>The database builder.</returns>
        /// <exception cref="ArgumentNullException">The builder or callback is null.</exception>
        /// <exception cref="InvalidOperationException">
        /// The build has begun or a change set has no SQL.
        /// </exception>
        /// <remarks>
        /// Apply rehearses pending work on an empty database. On an existing database it
        /// finds the first matching prefix and records those changes without running them.
        /// A schema declared in either order checks the result of the whole log in memory.
        /// Verify refuses pending work and can check a declaration without writing a row.
        /// Reserve <c>dbo.__cohesion_changes</c> and names starting with <c>cl1.</c>.
        /// </remarks>
        public SqlDatabaseBuilder ChangeLog(Action<SqlChangeLogBuilder> declare)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(declare);
            // Reuse the engine's mutation guard even when the supplier is already registered.
            builder.Provisioning = builder.Provisioning;
            if (!_logs.TryGetValue(builder, out var log))
            {
                log = Register(builder);
            }
            declare(log);
            log.EnsureComplete();
            return builder;
        }
    }

    private static SqlChangeLogBuilder Register(SqlDatabaseBuilder builder)
    {
        var log = new SqlChangeLogBuilder();
        // Read the log and the provisioning mode at build, even when they were set after this call.
        builder.Scripts((session, receipts, token) =>
            SqlChangeLogSupplier.SupplyAsync(session, receipts, log.Build(), builder.Provisioning, builder.DefaultCollation,
                SqlSchemaExtensions.ForCheck(builder), token));
        _logs.Add(builder, log);
        return log;
    }
}
