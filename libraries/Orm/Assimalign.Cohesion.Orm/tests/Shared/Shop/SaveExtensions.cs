// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

internal static class SaveExtensions
{
    extension(IOrmContext context)
    {
        public IOrmNavigationEntitySet<CrewEntity> Crews => context.Query<CrewEntity>();

        public IOrmNavigationEntitySet<MemberEntity> Members => context.Query<MemberEntity>();

        public IOrmNavigationEntitySet<BadgeEntity> Badges => context.Query<BadgeEntity>();

        // Every database has these.
        public IOrmEntitySet<PersonEntity> People => context.Set<PersonEntity>();

        public IOrmEntitySet<SampleEntity> Samples => context.Set<SampleEntity>();

        public IOrmEntitySet<DraftEntity> Drafts => context.Set<DraftEntity>();
    }
}
