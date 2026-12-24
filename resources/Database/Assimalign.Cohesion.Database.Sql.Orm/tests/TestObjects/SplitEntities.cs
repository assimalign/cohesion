using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal static partial class SplitEntities
{
    // The social model's UserEntity requires notifications and followers, which this database does not store.
    [OrmEntity]
    internal sealed partial class UserEntity : User;

    [OrmEntity]
    internal sealed partial record PaymentEntity(int Id, System.DateTime? PaidAt);

    internal sealed record ShippingDetails(UserId CustomerId, string Address);

    [OrmEntity]
    internal sealed partial class OrderEntity
    {
        /// <summary>
        /// Gets or sets the order number.
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// Gets or sets the customer who placed the order.
        /// </summary>
        public UserEntity? Customer { get; set; }

        /// <summary>
        /// Gets or sets the recipient and delivery address.
        /// </summary>
        public required ShippingDetails Shipping { get; set; }
    }

    [OrmEntity]
    internal sealed partial class ProfileEntity : User
    {
        /// <summary>
        /// Gets or sets the user's biography.
        /// </summary>
        public string? Biography { get; set; }

        /// <summary>
        /// Gets or sets the source of the user's information.
        /// </summary>
        public string? InfoSource { get; set; }

        /// <summary>
        /// Gets the name displayed to other users.
        /// </summary>
        public string DisplayName => $"{Info?.GivenName} {Info?.Surname}";
    }
}
