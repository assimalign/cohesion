using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Tests;

[OrmEntity]
internal sealed partial class NoKeyEntity
{
    public int Number { get; set; }
}

[OrmEntity]
internal sealed partial record PriceEntity(Money Id, int PriceId);

[OrmEntity]
internal sealed partial record ChargeEntity(int ChargeId, Money? Total);

[OrmEntity]
internal sealed partial record ProductEntity(int PRODUCTID);

[OrmEntity]
internal sealed partial record LineEntity(int ID, int LineId);

[OrmEntity]
internal sealed partial class GroupEntity
{
    public int Id { get; set; }

    public PeerEntity? Leader { get; set; }

    public PeerEntity? Deputy { get; set; }

    public IReadOnlyList<PeerEntity>? Members { get; set; }

    public List<PeerEntity>? Guests { get; set; }

    public PeerEntity? First => Leader;

    public List<PeerEntity>? Visitors => Guests;
}

[OrmEntity]
internal sealed partial class PeerEntity
{
    public int Id { get; set; }

    public GroupEntity? Current => null;

    public List<GroupEntity>? Groups => null;
}

[OrmEntity]
internal sealed partial class LeftEntity
{
    public RightEntity? Right { get; set; }
}

[OrmEntity]
internal sealed partial class RightEntity
{
    public LeftEntity? Left { get; set; }

    public int Id { get; set; }
}

internal sealed record Interval<T>(T Start, T End);

[OrmEntity]
internal sealed partial record ScheduleEntity(int Id, Interval<Money> Rates, Interval<Money?> Discounts, Interval<Money>? Extra);

[OrmEntity]
internal partial class AnimalEntity
{
    public List<CollarEntity>? Collars { get; set; }
}

[OrmEntity]
internal sealed partial class DogEntity : AnimalEntity;

[OrmEntity]
internal sealed partial record CollarEntity(AnimalEntity? Animal, DogEntity? Previous, List<DogEntity>? Dogs);

[OrmEntity]
internal sealed partial record PersonEntity(int Id, List<PersonEntity>? Friends);

[OrmEntity]
internal sealed partial record OwnerEntity(int Id, DetailEntity? Detail);

[OrmEntity]
internal sealed partial record DetailEntity(int Id, int OwnerID, OwnerEntity? Owner);

[OrmEntity]
internal sealed partial record PartnerEntity(int Id, int PartnerId, PartnerEntity? Partner, PartnerEntity? Other, int OtherId);

[OrmEntity]
internal sealed partial record SpouseEntity(int Id, int PartnerId, SpouseEntity? Partner, SpouseEntity? Other);

[OrmEntity]
internal sealed partial record ShelfEntity(int Id, int ParentCategoryId, CategoryEntity? Parent);

[OrmEntity]
internal sealed partial record HandEntity(int Id, int LeftRightId, LeftEntity? Left);

[OrmEntity]
internal sealed partial record OuterEntity(LeftEntity? Left);

[OrmEntity]
internal sealed partial record StaffEntity(int Id, StaffEntity? Supervisor, List<StaffEntity>? Reports);

[OrmEntity]
internal sealed partial record FriendEntity(int Id, List<FriendEntity>? Follows, List<FriendEntity>? Followers);

[OrmEntity]
internal sealed partial record PassEntity(int Id, int VisitorId);

[OrmEntity]
internal sealed partial record VisitorEntity(int Id, int TicketId, PassEntity? Ticket);

[OrmEntity]
internal sealed partial record PairEntity(int LinkFirst, int Last);

[OrmEntity]
internal sealed partial record WholeEntity(int Id, int LinkFirst, int LinkLast, PairEntity? Link);

[OrmEntity]
internal sealed partial record MixedEntity(int Id, int LinkId, PairEntity? Link);

[OrmEntity]
internal sealed partial record HalfEntity(int Id, int LinkFirst, PairEntity? Link);

[OrmEntity]
internal sealed partial record MemberEntity(int Tenant, int Number, int BadgeId, BadgeEntity? Badge);

[OrmEntity]
internal sealed partial record BadgeEntity(int Id, int MemberId, MemberEntity? Member);

[OrmEntity]
internal sealed partial record BillEntity(int Id, decimal PriceIdAmount, PriceEntity? Price);

internal sealed record SeatKey(int Row, int Number);

[OrmEntity]
internal sealed partial record SeatEntity(SeatKey Id, int TicketId, TicketEntity? Ticket);

[OrmEntity]
internal sealed partial record TicketEntity(int Id, int SeatId, SeatEntity? Seat);

internal static partial class ClassNames
{
    [OrmEntityAttribute]
    internal sealed partial record Entity(int Id);

    [OrmEntityAttribute]
    internal sealed partial record Identity(int Id);
}
