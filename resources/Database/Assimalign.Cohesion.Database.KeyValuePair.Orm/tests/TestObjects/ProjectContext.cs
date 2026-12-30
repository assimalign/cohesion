using Assimalign.Cohesion.Database.KeyValuePair.Client;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

internal sealed class ProjectContext : KeyValueOrmContext
{
    public const string Entries = """
        {
            "projects/A": { "code": "A", "title": "Apollo" },
            "projects/A-1": { "code": "A-1", "title": "Apollo 1" },
            "projects/A/boards/10": { "projectCode": "A", "number": 10, "name": "Later" },
            "projects/A/boards/9": { "projectCode": "A", "number": 9, "name": "Now" },
            "projects/A/boards/9/cards/2026-12-24/1": { "day": "2026-12-24", "position": 1, "text": "Fuel" },
            "projects/A/boards/9/cards/2026-12-24/1/comments/1": { "id": 1, "text": "Full" },
            "projects/A/boards/9/cards/2026-12-24/2": { "day": "2026-12-24", "position": 2, "text": "Suit" },
            "projects/A/budget": { "amount": 12.50 },
            "projects/B": { "code": "B" }
        }
        """;

    public ProjectContext(KeyValueClient client)
        : base(client)
    {
    }

    public KeyValueOrmEntitySet<ProjectEntity> Projects => Set<ProjectEntity>();

    public KeyValueOrmEntitySet<BoardEntity> Boards => Set<BoardEntity>();

    public KeyValueOrmEntitySet<CardEntity> Cards => Set<CardEntity>();

    protected override void ConfigureModel(KeyValueModelBuilder model)
    {
        model.Entry<ProjectEntity>(project =>
        {
            project.HasKey(p => p.Code);
            project.HasOne(p => p.Budget).WithOne(b => b.Project);
            project.HasMany(p => p.Boards).WithOne(b => b.Project);
        });
        model.Entry<BudgetEntity>(budget => budget.HasKey(b => b.Project));
        model.Entry<BoardEntity>(board =>
        {
            board.HasKey(b => b.Number);
            board.HasMany(b => b.Cards).WithOne();
        });
        model.Entry<CardEntity>(card =>
        {
            card.HasKey(c => c.Day, c => c.Position);
            card.HasMany(c => c.Comments).WithOne();
        });
        model.Entry<CommentEntity>();
    }
}
