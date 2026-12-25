using System;

namespace Assimalign.Cohesion.Database.Documents.Orm.AotSample;

internal sealed record OrderSummary(int Id, string Title, decimal Double, string State, TimeSpan? Delivery, CustomerLevel Level, DateOnly Birth, Contact? Contact, Size Size);

internal sealed record Contact(string? City, Email Email);

internal readonly record struct Size(int Lines, double Weight);
