namespace Assimalign.Cohesion.Database.Transactions.Internal;

internal readonly record struct PrunableVersion(ulong Deleter, ulong OwnerId, ulong Location);
