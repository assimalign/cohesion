using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

[assembly: OrmEntity(typeof(Mailbox))]
[assembly: OrmEntity(typeof(Message))]
[assembly: OrmEntity(typeof(Reply))]

namespace Assimalign.Cohesion.Orm.Tests;

internal sealed class Mailbox
{
    public int Id { get; init; }

    public List<Message>? Messages { get; set; }
}

internal class Message
{
    public string? Text { get; set; }

    public Mailbox? Owner { get; set; }
}

internal sealed class Reply : Message
{
    public int Number { get; set; }
}
