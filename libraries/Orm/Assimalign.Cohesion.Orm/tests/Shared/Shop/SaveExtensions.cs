// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

internal static class SaveExtensions
{
    extension(IOrmContext context)
    {
        public IOrmQuerySet<CrewEntity> Crews => context.Query<CrewEntity>();

        public IOrmQuerySet<MemberEntity> Members => context.Query<MemberEntity>();

        public IOrmQuerySet<BadgeEntity> Badges => context.Query<BadgeEntity>();

        public IOrmQuerySet<PersonEntity> People => context.Query<PersonEntity>();

        public IOrmQuerySet<SampleEntity> Samples => context.Query<SampleEntity>();
    }
}
