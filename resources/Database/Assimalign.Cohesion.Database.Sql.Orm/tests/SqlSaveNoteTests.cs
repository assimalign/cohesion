using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class SqlSaveNoteTests : SaveNoteTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Note: Should refuse an object of a derived class, because its other values would be lost")]
    public async Task Add_DerivedClass_Throws()
    {
        await using SettingContext context = new(Data.Database.Client);

        Should.Throw<InvalidOperationException>(() => context.Settings.Add(new SecretSettingEntity())).Message.ShouldBe(
            "A SecretSettingEntity cannot be saved as SettingEntity, because each class has a table of its own. Use the set or a relationship of its own class.");
        Should.Throw<InvalidOperationException>(() => context.Settings.Update(new SecretSettingEntity()));
        Should.Throw<InvalidOperationException>(() => context.Settings.Remove(new SecretSettingEntity()));
        (await context.SaveChangesAsync()).ShouldBe(0);
    }

    private sealed class SecretSettingEntity : SettingEntity;
}
