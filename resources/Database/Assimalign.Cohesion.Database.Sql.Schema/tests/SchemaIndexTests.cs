using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using Shouldly;
using Xunit;

using Code = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaValidationErrorCode;
using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;
using Order = Assimalign.Cohesion.Database.Sql.Schema.CompiledSchemaIndexKeyOrder;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class SchemaIndexTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - B-tree: Should resolve all orders independently of call order and snapshot the arguments")]
    public void Compile_BTreeOptions_ShouldSnapshotEffectiveOrders()
    {
        // Arrange
        string[] keys = ["Title", "Body", "Tag", "Id"];
        string[] descending = ["tag", "Id"];
        string[] included = ["Total", "ClosedAt"];
        var schema = Compile(t =>
        {
            t.Index("IX").BTree(keys).Where("ClosedAt IS NULL").NullsFirst("TAG")
                .Include(included).Unique().NullsLast("body").Descending(descending);
            keys[0] = descending[0] = included[0] = "missing";
        });

        // Act
        var other = Compile(t => t.Index("IX").BTree("Title", "Body", "Tag", "Id")
            .Descending("Id").Descending("Tag").NullsLast("Body").NullsFirst("Tag")
            .Unique().Include("Total", "ClosedAt").Where("ClosedAt IS NULL"));
        var index = schema.Tables.Single().Indexes.Single();

        // Assert
        schema.Hash.ShouldBe(other.Hash);
        index.Method.ShouldBe(CompiledSchemaIndexMethod.BTree);
        index.Columns.ShouldBe(["Title", "Body", "Tag", "Id"]);
        index.KeyOrders.ShouldBe([Order.AscendingNullsFirst, Order.AscendingNullsLast,
            Order.DescendingNullsFirst, Order.DescendingNullsLast]);
        index.IncludedColumns.ShouldBe(["Total", "ClosedAt"]);
        index.IsUnique.ShouldBeTrue();
        index.Predicate.ShouldBe("ClosedAt IS NULL");
        index.FullTextConfiguration.ShouldBeNull();
        Should.Throw<NotSupportedException>(() => ((IList<string>)index.IncludedColumns)[0] = "missing");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Compiled index: Should own its included columns across serialization")]
    public void Serialize_IncludedColumns_ShouldCopyTheSuppliedList()
    {
        string[] included = ["Title", "Body"];
        var index = new CompiledSchemaIndex("IX", ["Id"], IncludedColumns: included);
        included[0] = "Changed";
        index.IncludedColumns.ShouldBe(["Title", "Body"]);

        var schema = Compile(t => t.Index("IX").BTree("Id").Include("Title", "Body"));
        var restored = SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument);
        var columns = restored.Tables.Single().Indexes.Single().IncludedColumns;
        columns.ShouldBe(index.IncludedColumns);
        Should.Throw<NotSupportedException>(() => ((IList<string>)columns)[0] = "Changed");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Index methods: Should render defaults, included columns, a filter and both analyzers")]
    public void PlanForScript_IndexKinds_ShouldRenderDialect()
    {
        // Arrange
        string[] text = ["Title", "Body"];
        var schema = Compile(t =>
        {
            t.Index("ix_a").BTree("Title");
            t.Index("ix_b").BTree("Id", "Tag").Descending("Tag").NullsLast("Id").Include("Total");
            t.Index("ix_c").BTree("Id", "Tag").Descending().Where("ClosedAt IS NULL");
            t.Index("ix_d").BTree("Title").Unique().Include("Tag", "Body").Where("ClosedAt IS NULL");
            t.Index("ix_e").FullText("Title", "Body");
            t.Index("ix_f").FullText("simple", text);
            text[0] = "missing";
            t.Index("ix_g").BTree("Id", "Tag").NullsFirst().Descending();
            t.Index("ix_h").BTree("Id", "Tag").NullsLast();
        });
        var statements = new List<string>();

        // Act
        SqlSchemaMigrationPlanner.PlanForScript(null, schema, (_, sql) => statements.Add(sql));

        // Assert
        statements[1].ShouldBe("CREATE INDEX ix_a ON dbo.items (Title);");
        statements[2].ShouldBe("CREATE INDEX ix_b ON dbo.items (Id NULLS LAST, Tag DESC) INCLUDE (Total);");
        statements[3].ShouldContain("(Id DESC, Tag DESC) WHERE ");
        statements[4].ShouldContain("CREATE UNIQUE INDEX ix_d ON dbo.items (Title) INCLUDE (Tag, Body) WHERE ");
        statements[4].ShouldContain("ClosedAt IS NULL");
        statements[5].ShouldBe("CREATE INDEX ix_e ON dbo.items USING FULLTEXT (Title, Body) WITH (config = 'english');");
        statements[6].ShouldBe("CREATE INDEX ix_f ON dbo.items USING FULLTEXT (Title, Body) WITH (config = 'simple');");
        statements[7].ShouldEndWith("(Id DESC NULLS FIRST, Tag DESC NULLS FIRST);");
        statements[8].ShouldEndWith("(Id NULLS LAST, Tag NULLS LAST);");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Index declarations: Should collect every duplicate at the second option")]
    public void Compile_RepeatedOptions_ShouldReportEveryDuplicate()
    {
        // Arrange
        var declaration = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Title").TextType();
            t.Column("Body").TextType();
            var index = t.Index("IX");
            index.FullText("Body");
            index.BTree("Title").Unique().Unique().Include("Body").Include("Body")
                .Descending().Descending("title").NullsLast().NullsFirst("Title").Where("TRUE").Where("FALSE");
            t.Index("IX2").BTree("Body").NullsFirst().NullsFirst("body");
        })));

        // Act
        var refusal = Should.Throw<SqlSchemaValidationException>(() => declaration.Compile());

        // Assert
        refusal.Errors.ShouldAllBe(e => e.Code == Code.DuplicateDeclaration);
        refusal.Errors.Select(e => e.Declaration).ShouldBe(new[]
        {
            "tables.items.indexes.IX.method", "tables.items.indexes.IX.isUnique",
            "tables.items.indexes.IX.includedColumns", "tables.items.indexes.IX.predicate",
            "tables.items.indexes.IX.descending.title", "tables.items.indexes.IX.nullsFirst.Title",
            "tables.items.indexes.IX2.nullsFirst.body",
        }, ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Index columns: Should report unknown keys, included columns, options and predicate references together")]
    public void Compile_UnknownColumns_ShouldReportEachPart()
    {
        // Arrange
        var refusal = Should.Throw<SqlSchemaValidationException>(() => Compile(t =>
            t.Index("IX").BTree("Title", "MissingKey").Descending("Id").NullsFirst("First")
                .NullsLast("Last").Include("Payload").Where("COALESCE(MissingFilter, 0) > 1 AND Other.Id > 0")));

        // Assert
        refusal.Errors.Count.ShouldBe(7);
        foreach (var (part, name) in new[] { ("columns.MissingKey", "MissingKey"), ("includedColumns.Payload", "Payload"),
            ("descending.Id", "Id"), ("nullsFirst.First", "First"), ("nullsLast.Last", "Last"),
            ("predicate", "MissingFilter"), ("predicate", "Id") })
        {
            var error = refusal.Errors.Single(e => e.Declaration == $"tables.items.indexes.IX.{part}" && e.Message.Contains(name));
            error.Code.ShouldBe(Code.UnknownReference);
            error.Message.ShouldContain("items");
            error.Message.ShouldContain("IX");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Index lists: Should reject repeated keys, repeated payloads and overlap without regard to case")]
    public void Compile_RepeatedColumns_ShouldRefuseAtMember()
    {
        var failure = Should.Throw<SqlSchemaValidationException>(() => Compile(t =>
        {
            t.Index("IX").BTree("Id", "id").Include("ID", "Body", "body");
            t.Index("search").FullText("Title", "title");
        }));
        failure.Errors.ShouldAllBe(e => e.Code == Code.DuplicateDeclaration);
        failure.Errors.Select(e => e.Declaration).ShouldBe([
            "tables.items.indexes.IX.columns.id", "tables.items.indexes.IX.includedColumns.ID",
            "tables.items.indexes.IX.includedColumns.body", "tables.items.indexes.search.columns.title"]);
        foreach (var error in failure.Errors)
        {
            error.Message.ShouldContain("items");
            error.Message.ShouldContain(error.Declaration.Split('.')[3]);
            error.Message.ShouldContain(error.Declaration.Split('.')[5]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Index lists: Should collect incomplete names and empty options without throwing during declaration")]
    public void Compile_EmptyParts_ShouldRefuseAtOption()
    {
        var declaration = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType();
            t.Index("empty").BTree();
            t.Index("text").FullText();
            t.Index("IX").BTree("Id").Where(" ").Include();
            t.Index("nulls").BTree(null!, "Id").Include([null!]);
        })));
        var failure = Should.Throw<SqlSchemaValidationException>(() => declaration.Compile());
        failure.Errors.ShouldAllBe(e => e.Code == Code.IncompleteDeclaration);
        failure.Errors.Select(e => e.Declaration).ShouldBe(new[]
        {
            "tables.items.indexes.empty.columns", "tables.items.indexes.text.columns",
            "tables.items.indexes.IX.predicate", "tables.items.indexes.IX.includedColumns",
            "tables.items.indexes.nulls.columns[0]", "tables.items.indexes.nulls.includedColumns[0]",
        }, ignoreOrder: true);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Index width: Should enforce the 32-column limit only for covering and full-text indexes")]
    [InlineData(false, "includedColumns")]
    [InlineData(true, "columns")]
    public void Compile_IndexWidth_ShouldMatchEngine(bool fullText, string part)
    {
        // Arrange
        string[] names = Enumerable.Range(1, 33).Select(n => $"C{n}").ToArray();
        SqlCompiledSchema Create(int width) => Compile(t =>
        {
            foreach (string name in names) { t.Column(name).TextType(); }
            t.Index("plain").BTree(names);
            if (fullText) { t.Index("IX").FullText(names[..width]); }
            else { t.Index("IX").BTree("C1", "C2").Include(names[2..width]); }
        });

        // Act
        var good = Create(32);
        var failure = Should.Throw<SqlSchemaValidationException>(() => Create(33));

        // Assert
        good.Tables.Single().Indexes.Count.ShouldBe(2);
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Declaration.ShouldBe($"tables.items.indexes.IX.{part}.C33");
        foreach (string value in new[] { "items", "IX", "C33", "32" }) { error.Message.ShouldContain(value); }
        var json = JsonNode.Parse(good.CanonicalDocument)!;
        json["tables"]![0]!["indexes"]![0]![part]!.AsArray().Add((JsonNode)"C33");
        RefuseDocument(json, $"{part}.C33");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Full text: Should check known storage through domains and leave external types to the engine")]
    public void Compile_FullTextStorage_ShouldResolveDomains()
    {
        var failure = Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("app", db =>
        {
            db.Schema(s => s.Table("items", t =>
            {
                t.Column("Id").IntType();
                t.Column("Body").TextType();
                t.Column("Title").VarcharType(50);
                t.Column("Tag").CharType(4);
                t.Column("Price").CustomType("amount");
                t.Column("External").CustomType("external_type");
                t.Index("IX").FullText("SiMpLe", ["Id", "Body", "Title", "Tag", "Price", "External"]);
            }));
            db.Domain("Amount").DecimalType(10, 2);
        }));
        failure.Errors.Select(e => e.Declaration).ShouldBe(["tables.items.indexes.IX.columns.Id", "tables.items.indexes.IX.columns.Price"]);
        failure.Errors.ShouldAllBe(e => e.Code == Code.UnsupportedType);
        foreach (var error in failure.Errors)
        {
            error.Message.ShouldContain(error.Declaration.Split('.')[5]);
            error.Message.ShouldContain("items");
            error.Message.ShouldContain("IX");
        }
        Compile(t => t.Index("IX").FullText("ENGLISH", ["Title", "Body", "Tag"]));
        Compile(t => t.Index("IX").BTree("Title").Where("dbo.items.id > 0"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Full text: Should reject unknown configurations at the configuration path")]
    [InlineData("german")]
    [InlineData(" english ")]
    [InlineData("")]
    [InlineData(null)]
    public void Compile_BadAnalyzer_ShouldRefuseConfiguration(string? name)
    {
        var failure = Should.Throw<SqlSchemaValidationException>(() => Compile(t => t.Index("IX").FullText(name!, ["Title"])));
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Declaration.ShouldBe("tables.items.indexes.IX.fullTextConfiguration");
        foreach (string value in new[] { "items", "IX", "Title", "english", "simple" }) { error.Message.ShouldContain(value); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Foreign key: Should accept only an unfiltered unique B-tree as the target")]
    public void Compile_UniqueIndex_ShouldRequireUnfilteredTarget()
    {
        SqlCompiledSchema Create(bool filtered) => SqlSchema.Compile("app", db => db.Schema(s =>
        {
            s.Table("items", t =>
            {
                t.Column("Id").IntType();
                var index = t.Index("IX").BTree("Id").Unique();
                if (filtered) { index.Where("Id > 0"); }
            });
            s.Table("child", t =>
            {
                t.Column("ParentId").IntType();
                t.Constraint("FK").ForeignKey("ParentId").References("items", "Id");
            });
        }));

        Create(false).Tables.Count.ShouldBe(2);
        var error = Should.Throw<SqlSchemaValidationException>(() => Create(true)).Errors.ShouldHaveSingleItem();
        error.Declaration.ShouldStartWith("tables.child.constraints.FK");
        error.Message.ShouldContain("unfiltered");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Strict index reader: Should refuse invalid combinations and column references")]
    [InlineData(true, "method", "2")]
    [InlineData(true, "keyOrders", "[0]")]
    [InlineData(true, "isUnique", "true")]
    [InlineData(true, "predicate", "\"Id > 0\"")]
    [InlineData(true, "includedColumns", "[\"Tag\"]")]
    [InlineData(true, "fullTextConfiguration", "null")]
    [InlineData(true, "fullTextConfiguration", "\"unknown\"")]
    [InlineData(true, "columns", "[\"Id\"]", ".Id")]
    [InlineData(true, "columns", "[\"Title\",\"title\"]", ".title")]
    [InlineData(false, "fullTextConfiguration", "\"simple\"")]
    [InlineData(false, "columns", "[\"gone\"]", ".gone")]
    [InlineData(false, "columns", "[\"Title\",\"title\"]", ".title")]
    [InlineData(false, "includedColumns", "[\"gone\"]", ".gone")]
    [InlineData(false, "includedColumns", "[\"Body\",\"body\"]", ".body")]
    [InlineData(false, "includedColumns", "[\"TITLE\"]", ".TITLE")]
    [InlineData(false, "predicate", "\"Missing > 0\"")]
    [InlineData(false, "predicate", "\"Other.items.Id > 0\"")]
    [InlineData(false, "predicate", "\" \"")]
    public void Deserialize_IndexRuleViolation_ShouldIdentifyPart(bool fullText, string part, string value, string suffix = "")
    {
        var schema = Compile(t =>
        {
            if (fullText) { t.Index("IX").FullText("Title"); }
            else { t.Index("IX").BTree("Title"); }
        });
        var json = JsonNode.Parse(schema.CanonicalDocument)!;
        json["tables"]![0]!["indexes"]![0]![part] = JsonNode.Parse(value);
        RefuseDocument(json, part + suffix);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Index identity: Should round trip and replace only changed definitions")]
    [InlineData("plain", "direction")]
    [InlineData("plain", "nulls")]
    [InlineData("plain", "unique")]
    [InlineData("plain", "predicate")]
    [InlineData("plain", "include")]
    [InlineData("include", "reverse")]
    [InlineData("plain", "english")]
    [InlineData("english", "simple")]
    [InlineData("simple", "both")]
    public void PlanForScript_ChangedPart_ShouldReplaceIndex(string before, string after)
    {
        // Arrange
        static SqlCompiledSchema Schema(string variant) => Compile(t =>
        {
            var index = t.Index("IX");
            switch (variant)
            {
                case "plain": index.BTree("Title"); break;
                case "direction": index.BTree("Title").Descending(); break;
                case "nulls": index.BTree("Title").NullsLast(); break;
                case "unique": index.BTree("Title").Unique(); break;
                case "predicate": index.BTree("Title").Where("Id > 0"); break;
                case "include": index.BTree("Title").Include("Body", "Id"); break;
                case "reverse": index.BTree("Title").Include("Id", "Body"); break;
                case "english": index.FullText("Title"); break;
                case "simple": index.FullText("simple", ["Title"]); break;
                case "both": index.FullText("simple", ["Title", "Body"]); break;
            }
        });
        static SqlCompiledSchema RoundTrip(SqlCompiledSchema original)
        {
            var copy = SqlCompiledSchemaSerializer.Deserialize(SqlCompiledSchemaSerializer.Serialize(original));
            copy.CanonicalDocument.ShouldBe(original.CanonicalDocument);
            copy.Hash.ShouldBe(original.Hash);
            SqlSchemaMigrationPlanner.PlanForScript(original, copy).IsEmpty.ShouldBeTrue();
            return copy;
        }

        // Act
        var source = RoundTrip(Schema(before));
        var target = RoundTrip(Schema(after));
        var plan = SqlSchemaMigrationPlanner.PlanForScript(source, target);

        // Assert
        target.Hash.ShouldNotBe(source.Hash);
        plan.Operations.Select(op => op.Kind).ShouldBe([Kind.DropIndex, Kind.AddIndex]);
        plan.Operations.ShouldAllBe(op => op.ObjectName == "IX");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Type changes: Should rebuild only indexes that depend on the retyped column")]
    [InlineData("included")]
    [InlineData("fulltext")]
    [InlineData("predicate")]
    public void PlanForScript_Retype_ShouldBracketAlter(string dependency)
    {
        // Arrange
        SqlCompiledSchema Schema(bool after) => Compile(t =>
        {
            if (after) { t.Column("Note").TextType(); }
            else { t.Column("Note").VarcharType(20); }
            t.Index("other1").BTree("Id").Include("Title");
            t.Index("other2").FullText("Title");
            var index = t.Index("IX");
            switch (dependency)
            {
                case "included": index.BTree("Id").Include("note"); break;
                case "fulltext": index.FullText("Title", "NOTE"); break;
                case "predicate": index.BTree("Id").Where("Note IS NULL"); break;
            }
        });

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(Schema(false), Schema(true));

        // Assert
        plan.Operations.Select(op => op.Kind).ShouldBe([Kind.DropIndex, Kind.AlterColumn, Kind.AddIndex]);
        plan.Operations.Select(op => op.ObjectName).ShouldBe(["IX", "Note", "IX"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Index dependencies: Should wait for required columns and drop indexes before their columns")]
    [InlineData(true)]
    [InlineData(false)]
    public void PlanForScript_NewRequiredColumn_ShouldPrecedeIndex(bool fullText)
    {
        SqlCompiledSchema Schema(bool after) => SqlSchema.Compile("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s => s.Table("items", t =>
            {
                t.Column("Id").IntType();
                if (!after) { return; }
                t.Column("Title").TextType().NotNull().Default("new");
                if (fullText) { t.Index("IX").FullText("title"); }
                else { t.Index("IX").BTree("Id").Include("title"); }
            }));
        });

        var before = Schema(false);
        var after = Schema(true);
        SqlSchemaMigrationPlanner.PlanForScript(before, after).Operations.Select(op => op.Kind)
            .ShouldBe([Kind.AddColumn, Kind.AddIndex]);
        SqlSchemaMigrationPlanner.PlanForScript(after, before).Operations.Select(op => op.Kind)
            .ShouldBe([Kind.DropIndex, Kind.DropColumn]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Strict index reader: Should check a domain even when the column omits its storage")]
    public void Deserialize_MissingDomainStorage_ShouldStillIdentifyFullTextColumn()
    {
        // A malformed document must not turn a known domain into an external type.
        var valid = SqlSchema.Compile("app", db =>
        {
            db.Domain("Amount").DecimalType(10, 2);
            db.Schema(s => s.Table("items", t =>
            {
                t.Column("Price").CustomType("amount");
                t.Column("Title").TextType();
                t.Index("IX").FullText("Title");
            }));
        });
        var json = JsonNode.Parse(valid.CanonicalDocument)!;
        var table = json["tables"]![0]!;
        table["columns"]![0]!["type"] = null;
        table["indexes"]![0]!["columns"]![0] = "Price";
        RefuseDocument(json, "columns.Price");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Strict index reader: Should require each v14 field")]
    [InlineData("method")]
    [InlineData("includedColumns")]
    [InlineData("fullTextConfiguration")]
    public void Deserialize_MissingField_ShouldRefuseDocument(string field)
    {
        var json = JsonNode.Parse(Compile(t => t.Index("IX").BTree("Id")).CanonicalDocument)!;
        json["tables"]![0]!["indexes"]![0]!.AsObject().Remove(field).ShouldBeTrue();
        Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(json.ToJsonString()))
            .Errors.ShouldHaveSingleItem().Code.ShouldBe(Code.InvalidDocument);
    }

    private static void RefuseDocument(JsonNode json, string part)
    {
        var failure = Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(json.ToJsonString()));
        failure.Errors.ShouldContain(e => e.Declaration == $"tables.items.indexes.IX.{part}");
    }

    private static SqlCompiledSchema Compile(Action<SqlTableBuilder> declare) => SqlSchema.Compile("app", db =>
        db.Schema(s => s.Table("items", t =>
        {
            t.Column("Title").VarcharType(60);
            t.Column("Body").TextType();
            t.Column("Tag").CharType(4);
            t.Column("Id").IntType();
            t.Column("Total").DecimalType();
            t.Column("ClosedAt").TimestampType();
            declare(t);
        })));
}
