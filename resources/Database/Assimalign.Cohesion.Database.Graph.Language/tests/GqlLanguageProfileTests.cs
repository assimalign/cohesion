using System;
using System.Collections.Generic;
using Shouldly;
using Xunit;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public class GqlLanguageProfileTests
{
    [Fact]
    public void Instance_DeclaresIsoGqlLexicalSurface()
    {
        var profile = GqlLanguageProfile.Instance;

        profile.Language.ShouldBe("GQL");
        profile.IsCaseSensitive.ShouldBeFalse();
        profile.Keywords.ToArray().ShouldContain("MATCH");
        profile.Keywords.ToArray().ShouldContain(GqlClauses.Create);
        profile.Supports(GqlClauses.Create).ShouldBeFalse();
        profile.Functions.ToArray().ShouldBe(["element_id", "elementId", "labels", "type", "properties", "point", "point.distance", "point.withinBBox", "vector", "vector.similarity.cosine", "vector.similarity.euclidean", "keys", "startNode", "endNode", "path_length", "length", "nodes", "edges", "relationships", "lower", "toLower", "upper", "toUpper", "trim", "substring", "replace", "char_length", "character_length", "size", "abs", "ceil", "ceiling", "floor", "round", "sqrt", "ln", "log", "mod", "toString", "toInteger", "toFloat", "toBoolean", "current_date", "current_timestamp", "cast", "reduce", "count", "sum", "avg", "min", "max", "collect_list", "collect"]);
    }

    [Theory]
    [InlineData(GqlClauses.Match)]
    [InlineData(GqlClauses.QuantifiedPath)]
    [InlineData(GqlClauses.PathMode)]
    [InlineData(GqlClauses.PathSelector)]
    [InlineData(GqlClauses.OptionalMatch)]
    [InlineData(GqlClauses.Explain)]
    [InlineData(GqlClauses.Return)]
    [InlineData(GqlClauses.Call)]
    [InlineData(GqlClauses.GroupBy)]
    [InlineData(GqlClauses.OrderBy)]
    [InlineData(GqlClauses.Offset)]
    [InlineData(GqlClauses.Skip)]
    [InlineData(GqlClauses.Limit)]
    [InlineData(GqlClauses.Exists)]
    [InlineData(GqlClauses.Case)]
    [InlineData(GqlClauses.ListComprehension)]
    [InlineData(GqlClauses.ListSlice)]
    [InlineData(GqlClauses.Reduce)]
    [InlineData(GqlClauses.ListPredicate)]
    [InlineData(GqlClauses.CreateIndex)]
    [InlineData(GqlClauses.Insert)]
    [InlineData(GqlClauses.Merge)]
    [InlineData(GqlClauses.Delete)]
    [InlineData(GqlClauses.DetachDelete)]
    [InlineData(GqlClauses.Where)]
    [InlineData(GqlClauses.LabelExpression)]
    public void Instance_DeclaredClause_IsSupported(string clause)
    {
        GqlLanguageProfile.Instance.Supports(clause).ShouldBeTrue();
    }

    [Fact]
    public void Instance_LowercaseClause_IsSupported()
    {
        GqlLanguageProfile.Instance.Supports("detach delete").ShouldBeTrue();
    }

    [Fact]
    public void ToLexerOptions_PreservesGqlTokenClassification()
    {
        var lexer = new TokenLexer(
            "match RETURN",
            GqlLanguageProfile.Instance.ToLexerOptions());
        var tokenTypes = new List<TokenType>();

        foreach (var token in lexer)
        {
            tokenTypes.Add(token.Type);
        }

        tokenTypes.ShouldBe([TokenType.Keyword, TokenType.Keyword]);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph type modes: contextual words keep their identifier tokens")]
    [InlineData("open")]
    [InlineData("closed")]
    public void ToLexerOptions_ModeWord_ShouldRemainAnIdentifier(string word)
    {
        // Arrange
        var lexer = new TokenLexer(word, GqlLanguageProfile.Instance.ToLexerOptions());
        var types = new List<TokenType>();

        // Act
        foreach (var token in lexer) { types.Add(token.Type); }

        // Assert
        types.ShouldContain(TokenType.Identifier);
        types.ShouldNotContain(TokenType.Keyword);
    }

    [Fact]
    public void Profile_AdvertisesOnlyExecutableClauses()
    {
        GqlLanguageProfile.Instance.Clauses.ShouldBe([
            GqlClauses.Match, GqlClauses.QuantifiedPath, GqlClauses.PathMode, GqlClauses.PathSelector, GqlClauses.OptionalMatch, GqlClauses.Explain, GqlClauses.Return, GqlClauses.SetOperation, GqlClauses.UnionDistinct, GqlClauses.UnionAll, GqlClauses.Except, GqlClauses.ExceptDistinct, GqlClauses.ExceptAll, GqlClauses.Intersect, GqlClauses.IntersectDistinct, GqlClauses.IntersectAll, GqlClauses.Otherwise, GqlClauses.Next, GqlClauses.With, GqlClauses.Call, GqlClauses.GroupBy, GqlClauses.OrderBy, GqlClauses.Offset, GqlClauses.Skip, GqlClauses.Limit, GqlClauses.Exists, GqlClauses.Case, GqlClauses.ListComprehension, GqlClauses.PatternComprehension, GqlClauses.ListSlice, GqlClauses.Reduce, GqlClauses.ListPredicate, GqlClauses.Insert, GqlClauses.Merge,
            GqlClauses.Set, GqlClauses.Remove, GqlClauses.Delete, GqlClauses.DetachDelete, GqlClauses.Where, GqlClauses.Filter, GqlClauses.Let, GqlClauses.For, GqlClauses.Unwind, GqlClauses.Show, GqlClauses.AlterCurrentGraphType, GqlClauses.CloseCurrentGraphType, GqlClauses.OpenCurrentGraphType, GqlClauses.Savepoint, GqlClauses.ReleaseSavepoint, GqlClauses.RollbackToSavepoint, GqlClauses.CreateIndex, GqlClauses.Search, GqlClauses.CreateFullTextIndex, GqlClauses.CreateVectorIndex, GqlClauses.CreatePointIndex, GqlClauses.CreateTextIndex, GqlClauses.DropIndex, GqlClauses.CreateConstraint, GqlClauses.DropConstraint, GqlClauses.CreateLabel, GqlClauses.DropLabel, GqlClauses.CreateRelationshipType, GqlClauses.DropRelationshipType,
            GqlClauses.LabelExpression]);
    }

    [Theory]
    [InlineData(GqlClauses.MandatoryMatch)]
    public void FutureClauses_AreNotAdvertised(string clause)
    {
        GqlLanguageProfile.Instance.Supports(clause).ShouldBeFalse();
    }
}
