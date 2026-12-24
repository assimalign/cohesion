using System;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// The row classes of a database project. The schema that ships with the database is declared from these, not from the entities.
/// </summary>
internal static class SchemaRows
{
    internal sealed class User
    {
        public Guid Id { get; set; }

        public string? InfoGivenName { get; set; }

        public string? InfoSurname { get; set; }
    }

    internal sealed class UserInfo
    {
        /// <summary>
        /// Gets or sets the key shared with the user row.
        /// </summary>
        public Guid UserId { get; set; }

        /// <summary>
        /// Gets or sets the user's given name.
        /// </summary>
        public string? GivenName { get; set; }

        /// <summary>
        /// Gets or sets the user's surname.
        /// </summary>
        public string? Surname { get; set; }
    }

    internal sealed class UserNotification
    {
        public Guid Id { get; set; }

        public string? Message { get; set; }

        public Guid UserId { get; set; }
    }

    internal sealed class Follows
    {
        public Guid FollowerId { get; set; }

        public Guid FollowedId { get; set; }

        public DateTimeOffset Since { get; set; }
    }

    internal sealed class Account
    {
        public Guid Id { get; set; }

        public string FirstName { get; set; } = string.Empty;

        public string LastName { get; set; } = string.Empty;

        public string? Biography { get; set; }
    }
}
