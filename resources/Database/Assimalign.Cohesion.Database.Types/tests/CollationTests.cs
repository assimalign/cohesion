using System;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

/// <summary>
/// Tests for explicit collation identity and comparison semantics (#854).
/// </summary>
public class CollationTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types] - Collation: identifiers are stable and resolvable")]
    public void FromId_KnownIdentifiers_ShouldResolve()
    {
        Collation.FromId(0).ShouldBeSameAs(Collation.Binary);
        Should.Throw<DatabaseTypeException>(() => Collation.FromId(1));
        Collation.FromId(2).ShouldBeSameAs(Collation.CaseInsensitive);
        Collation.FromId(3).ShouldBeSameAs(Collation.CaseAccentInsensitive);
        Should.Throw<DatabaseTypeException>(() => Collation.FromId(200));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Collation: binary compares by code point, not UTF-16 units")]
    public void BinaryCompare_SupplementaryPlane_ShouldOrderByCodePoint()
    {
        // U+1F600 (😀, surrogate pair in UTF-16) must order above U+FFFD, matching
        // UTF-8 byte order — string.CompareOrdinal would order it below.
        Collation.Binary.Compare("\U0001F600", "�").ShouldBeGreaterThan(0);
        Collation.Binary.Compare("a", "b").ShouldBeLessThan(0);
        Collation.Binary.Compare("same", "same").ShouldBe(0);
        Collation.Binary.Compare("ab", "abc").ShouldBeLessThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Collation: built-in SQL names resolve without locale tailoring")]
    [InlineData("binary", 0)]
    [InlineData("CASE_INSENSITIVE", 2)]
    [InlineData("case_accent_insensitive", 3)]
    public void FromName_BuiltInNames_ShouldResolve(string name, byte expectedId)
        => Collation.FromName(name).Id.ShouldBe(expectedId);

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Collation: unknown or culture-aware names are rejected")]
    [InlineData("INVARIANT")]
    [InlineData("tr_TR")]
    [InlineData("user_defined")]
    [InlineData("")]
    public void FromName_UnsupportedNames_ShouldReject(string name)
        => Should.Throw<DatabaseTypeException>(() => Collation.FromName(name));
}
