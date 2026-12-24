using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

// Its key has the key of an item, which has the key of a cart.
[OrmEntity]
internal sealed partial record ItemNoteEntity(CartItemEntity? Item, string Kind, string Text);
