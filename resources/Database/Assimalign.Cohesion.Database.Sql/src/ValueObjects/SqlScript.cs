namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// A named, forward-only SQL script returned by a database builder's script supplier.
/// </summary>
/// <param name="Name">A nonblank, case-sensitive name of at most 128 characters, unique in this database's declaration.</param>
/// <param name="Sql">The nonblank SQL body. Its exact UTF-8 bytes determine the recorded SHA-256.</param>
public readonly record struct SqlScript(string Name, string Sql);
