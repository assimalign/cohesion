using System;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

public sealed partial class SqlQueryParser
{
    /// <summary>
    /// Dispatches CREATE on its object word, including contextual SCHEMA, before the
    /// historical optional-TABLE fallback.
    /// </summary>
    private SqlQueryExpression ParseCreate(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer); // consume CREATE

        var header = lexer;
        if (IsKeyword(ref header, "OR") && MoveTypeLookahead(ref header) &&
            IsKeywordOrFunction(ref header, "REPLACE") && MoveTypeLookahead(ref header) &&
            IsKeyword(ref header, "FUNCTION"))
        {
            lexer = header;
            return ParseCreateFunction(ref lexer, pos, orReplace: true);
        }
        header = lexer;
        string modifiers = "";
        while (IsWord(ref header, "OR") || IsKeywordOrFunction(ref header, "REPLACE") || IsWord(ref header, "MATERIALIZED") ||
            IsWord(ref header, "RECURSIVE") || IsWord(ref header, "TEMP") || IsWord(ref header, "TEMPORARY"))
        {
            modifiers += CurrentText(ref header).ToUpperInvariant() + " ";
            if (!header.MoveNext()) { break; }
        }
        if (IsKeyword(ref header, "VIEW")) { return ParseCreateView(ref lexer, pos); }
        if (modifiers.Length > 0)
        {
            RejectIdentityConstruct(ref lexer, "CREATE " + modifiers + CurrentText(ref header).ToUpperInvariant());
            return new SqlQueryExpression(SqlQueryCommandType.Create, null, Location.Create(1, 1, pos, _lastTokenEnd));
        }
        if (IsWord(ref lexer, "SCHEMA"))
        {
            return ParseCreateSchema(ref lexer, pos);
        }

        if (!IsAtEnd(ref lexer) && (IsKeyword(ref lexer, "UNIQUE") || IsKeyword(ref lexer, "INDEX") ||
            IsWord(ref lexer, "CLUSTERED") || IsWord(ref lexer, "NONCLUSTERED")))
        {
            return ParseCreateIndex(ref lexer, pos);
        }

        if (IsKeyword(ref lexer, "FUNCTION"))
        {
            return ParseCreateFunction(ref lexer, pos, orReplace: false);
        }
        if (IsWord(ref lexer, "TYPE")) { return ParseCreateType(ref lexer, pos); }
        if (IsKeyword(ref lexer, "DOMAIN"))
        {
            return ParseCreateDomain(ref lexer, pos);
        }
        if (IsWord(ref lexer, "USER")) { return ParseUser(ref lexer, pos, SqlQueryCommandType.Create); }
        if (IsWord(ref lexer, "SEQUENCE"))
        {
            return ParseSequence(ref lexer, pos, alter: false);
        }
        return ParseCreateTable(ref lexer, pos);
    }

    private bool? ParseClustering(ref TokenLexer lexer)
    {
        bool clustered = IsWord(ref lexer, "CLUSTERED");
        if (!clustered && !IsWord(ref lexer, "NONCLUSTERED")) { return null; }
        Advance(ref lexer);
        return clustered;
    }

    private SqlCreateIndexExpression ParseCreateIndex(ref TokenLexer lexer, int pos)
    {
        // UNIQUE
        bool isUnique = false;
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "UNIQUE"))
        {
            isUnique = true;
            Advance(ref lexer);
        }

        bool? clustered = ParseClustering(ref lexer);
        // INDEX
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "INDEX"))
        {
            Advance(ref lexer);
        }
        else if (clustered.HasValue) { AddExpectedDiagnostic(ref lexer, "INDEX"); }

        bool ifNotExists = ParseExistenceGuard(ref lexer, notExists: true);

        // Index name. ON in its place means the name is missing: CREATE INDEX ON t (a)
        // used to create an index named ON.
        string indexName = "?";
        if (IsNameToken(ref lexer))
        {
            indexName = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
        }
        else
        {
            AddExpectedDiagnostic(ref lexer, "an index name");
        }

        // ON <table>
        ExpectKeyword(ref lexer, "ON", "ON and the indexed table");

        var table = ParseUnaliasedTableReference(ref lexer);

        var method = SqlIndexMethod.BTree;
        string? config = null;
        SqlSpatialExtent? extent = null;
        if (IsKeyword(ref lexer, "USING"))
        {
            if (clustered == true) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.ClusteredIndexOptions); }
            Advance(ref lexer);
            if (IsWord(ref lexer, "FULLTEXT")) { method = SqlIndexMethod.FullText; }
            else if (IsWord(ref lexer, "SPATIAL")) { method = SqlIndexMethod.Spatial; }
            else { AddExpectedDiagnostic(ref lexer, "USING FULLTEXT or USING SPATIAL"); }
            Advance(ref lexer);
            if (isUnique) { AddSyntaxDiagnostic(ref lexer, IndexOptionsError(method)); }
        }

        // Key column list: ( col [, col]* ). Every element must name a column.
        var columns = new SqlSyntaxList<string>.Builder();
        var keyOrders = new SqlSyntaxList<SqlIndexKeyOrder>.Builder();
        if (Expect(ref lexer, TokenType.LeftParen, "'(' and the index columns"))
        {
            while (true)
            {
                if (!IsNameToken(ref lexer))
                {
                    AddExpectedDiagnostic(ref lexer, "an index column name");
                    break;
                }

                columns.Add(CurrentIdentifierText(ref lexer));
                Advance(ref lexer);
                if (IsKeyword(ref lexer, "DESC") || IsKeyword(ref lexer, "ASC") || IsWord(ref lexer, "NULLS"))
                {
                    if (method != SqlIndexMethod.BTree) { AddSyntaxDiagnostic(ref lexer, IndexOptionsError(method)); }
                    RequireSchemaClause(ref lexer, SqlClauses.IndexKeyOrder);
                }
                bool descending = IsKeyword(ref lexer, "DESC");
                if (descending || IsKeyword(ref lexer, "ASC")) { Advance(ref lexer); }
                bool nullsFirst = !descending;
                if (IsWord(ref lexer, "NULLS"))
                {
                    Advance(ref lexer);
                    if (IsWord(ref lexer, "FIRST")) { nullsFirst = true; Advance(ref lexer); }
                    else if (IsWord(ref lexer, "LAST")) { nullsFirst = false; Advance(ref lexer); }
                    else { AddExpectedDiagnostic(ref lexer, "FIRST or LAST"); }
                }
                keyOrders.Add((SqlIndexKeyOrder)((descending ? 2 : 0) | (nullsFirst ? 0 : 1)));
                if (lexer.Current.Type != TokenType.Comma)
                {
                    break;
                }
                Advance(ref lexer);
            }

            SkipToClosingParenthesis(ref lexer);
        }

        if (method == SqlIndexMethod.Spatial)
        {
            if (columns.Count != 1) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SpatialIndexOptions); }
            if (IsKeyword(ref lexer, "WITH")) { extent = ParseSpatialExtent(ref lexer); }
        }
        if (method == SqlIndexMethod.FullText)
        {
            config = "english";
            if (IsKeyword(ref lexer, "WITH"))
            {
                Advance(ref lexer);
                Expect(ref lexer, TokenType.LeftParen, "'('");
                if (IsWord(ref lexer, "CONFIG")) { Advance(ref lexer); }
                else { AddExpectedDiagnostic(ref lexer, "config"); }
                Expect(ref lexer, TokenType.Equals, "'='");
                if (lexer.Current.Type == TokenType.String)
                {
                    config = CurrentStringValue(ref lexer);
                    Advance(ref lexer);
                }
                else { AddExpectedDiagnostic(ref lexer, "a configuration name in single quotes"); }
                Expect(ref lexer, TokenType.RightParen, "')'");
            }
        }
        if (clustered == true && (IsWord(ref lexer, "INCLUDE") || IsKeyword(ref lexer, "WHERE")))
        { AddSyntaxDiagnostic(ref lexer, ErrorMessages.ClusteredIndexOptions); }
        if (method != SqlIndexMethod.BTree && (IsWord(ref lexer, "INCLUDE") || IsKeyword(ref lexer, "WHERE")))
        { AddSyntaxDiagnostic(ref lexer, IndexOptionsError(method)); }

        SqlSyntaxList<string> includedColumns = [];
        if (IsWord(ref lexer, "INCLUDE"))
        {
            RequireSchemaClause(ref lexer, SqlClauses.IndexInclude);
            Advance(ref lexer);
            if (lexer.Current.Type == TokenType.LeftParen)
            {
                includedColumns = ParseInsertColumnList(ref lexer);
            }
            else
            {
                AddExpectedDiagnostic(ref lexer, "'('");
            }
        }

        SqlExpression? predicate = null;
        if (IsKeyword(ref lexer, "WHERE"))
        {
            RequireSchemaClause(ref lexer, SqlClauses.PartialIndex);
            Advance(ref lexer);
            predicate = ParseDeclarationExpression(ref lexer, DeclarationExpressionKind.IndexPredicate);
        }

        bool? dropExisting = null;
        if (IsKeyword(ref lexer, "WITH"))
        {
            if (method != SqlIndexMethod.BTree) { AddSyntaxDiagnostic(ref lexer, IndexOptionsError(method)); }
            if (ifNotExists) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.IndexReplacementGuard); }
            RequireSchemaClause(ref lexer, SqlClauses.IndexDropExisting);
            Advance(ref lexer);
            Expect(ref lexer, TokenType.LeftParen, "'('");
            if (IsWord(ref lexer, "DROP_EXISTING")) { Advance(ref lexer); }
            else { AddExpectedDiagnostic(ref lexer, "DROP_EXISTING"); }
            Expect(ref lexer, TokenType.Equals, "'='");
            if (IsWord(ref lexer, "ON") || IsWord(ref lexer, "OFF"))
            {
                dropExisting = IsWord(ref lexer, "ON");
                Advance(ref lexer);
            }
            else { AddExpectedDiagnostic(ref lexer, "ON or OFF"); }
            Expect(ref lexer, TokenType.RightParen, "')'");
        }

        return new SqlCreateIndexExpression(indexName, table, columns.Build(), keyOrders.Build(), includedColumns, isUnique, ifNotExists, predicate, null,
            Location.Create(1, 1, pos, _lastTokenEnd))
        {
            IsClustered = clustered, Method = method, FullTextConfig = config,
            SpatialExtent = extent, DropExisting = dropExisting,
        };
    }

    private static string IndexOptionsError(SqlIndexMethod method)
        => method == SqlIndexMethod.Spatial ? ErrorMessages.SpatialIndexOptions : ErrorMessages.FullTextIndexOptions;

    private SqlSpatialExtent? ParseSpatialExtent(ref TokenLexer lexer)
    {
        Advance(ref lexer);
        if (!Expect(ref lexer, TokenType.LeftParen, "'('")) { return null; }
        Span<double> bounds = stackalloc double[4];
        int seen = 0;
        while (true)
        {
            int ordinal = IsWord(ref lexer, "XMIN") ? 0 : IsWord(ref lexer, "YMIN") ? 1 :
                IsWord(ref lexer, "XMAX") ? 2 : IsWord(ref lexer, "YMAX") ? 3 : -1;
            if (ordinal < 0 || (seen & (1 << ordinal)) != 0)
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SpatialExtentOptions);
                return null;
            }
            seen |= 1 << ordinal;
            Advance(ref lexer);
            if (!Expect(ref lexer, TokenType.Equals, "'='")) { return null; }
            bool negative = lexer.Current.Type == TokenType.Minus;
            if (negative || lexer.Current.Type == TokenType.Plus) { Advance(ref lexer); }
            if (lexer.Current.Type is not (TokenType.Integer or TokenType.Float) ||
                !double.TryParse(lexer.Current.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                !double.IsFinite(value))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SpatialExtentOptions);
                return null;
            }
            bounds[ordinal] = negative ? -value : value;
            Advance(ref lexer);
            if (lexer.Current.Type != TokenType.Comma) { break; }
            Advance(ref lexer);
        }
        if (seen != 15 || bounds[0] >= bounds[2] || bounds[1] >= bounds[3])
        {
            AddSyntaxDiagnostic(ref lexer, ErrorMessages.SpatialExtentOptions);
            return null;
        }
        Expect(ref lexer, TokenType.RightParen, "')'");
        return new SqlSpatialExtent(bounds[0], bounds[1], bounds[2], bounds[3]);
    }

    /// <summary>
    /// Parses <c>IF NOT EXISTS</c> (<paramref name="notExists"/>, the CREATE form) or
    /// <c>IF EXISTS</c> (the DROP form) when IF is current. A partial or mismatched
    /// sequence is an error: IF alone used to be skipped, so <c>DROP TABLE IF t</c>
    /// dropped t and <c>CREATE INDEX IF EXISTS</c> meant IF NOT EXISTS (#1068).
    /// </summary>
    private bool ParseExistenceGuard(ref TokenLexer lexer, bool notExists)
    {
        if (!IsKeyword(ref lexer, "IF"))
        {
            return false;
        }

        Advance(ref lexer);
        if (IsKeyword(ref lexer, "NOT") != notExists)
        {
            AddExpectedDiagnostic(ref lexer, notExists ? "NOT EXISTS after IF" : "EXISTS after IF");

            // Recover past the rest of the guard so the object name is still read as one.
            if (IsKeyword(ref lexer, "NOT"))
            {
                Advance(ref lexer);
            }
            if (IsKeyword(ref lexer, "EXISTS"))
            {
                Advance(ref lexer);
            }
            return notExists;
        }

        if (notExists)
        {
            Advance(ref lexer); // consume NOT
        }

        ExpectKeyword(ref lexer, "EXISTS", notExists ? "EXISTS after IF NOT" : "EXISTS after IF");
        return true;
    }

    private SqlQueryExpression ParseCreateTable(ref TokenLexer lexer, int pos)
    {
        // TABLE
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "TABLE"))
        {
            Advance(ref lexer);
        }

        bool ifNotExists = ParseExistenceGuard(ref lexer, notExists: true);

        // Table reference (no alias)
        var table = ParseUnaliasedTableReference(ref lexer);

        // A name-only list belongs to CTAS only when followed by AS. Typed
        // definition lists retain their ordinary parser and diagnostics.
        var lookahead = lexer;
        if (lookahead.Current.Type == TokenType.LeftParen)
        {
            int depth = 1;
            while (lookahead.MoveNext())
            {
                if (lookahead.Current.Type == TokenType.Semicolon) { break; }
                if (lookahead.Current.Type == TokenType.LeftParen) { depth++; }
                if (lookahead.Current.Type == TokenType.RightParen && --depth == 0)
                {
                    while (lookahead.MoveNext() && lookahead.Current.Type == TokenType.Comment) { }
                    break;
                }
            }
        }
        if (IsKeyword(ref lookahead, "AS")) { return ParseCreateTableAs(ref lexer, table, ifNotExists, pos); }

        // Column definitions: ( col1 TYPE, col2 TYPE, ... )
        var columnBuilder = new SqlSyntaxList<SqlColumnDefinition>.Builder();
        var constraintBuilder = new SqlSyntaxList<SqlConstraintDefinition>.Builder();
        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.LeftParen)
        {
            Advance(ref lexer);

            while (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.RightParen &&
                   lexer.Current.Type != TokenType.Semicolon)
            {
                if (IsConstraintStart(ref lexer))
                {
                    ChargeListEntry(ref lexer, constraintBuilder.Count);
                    constraintBuilder.Add(ParseConstraint(ref lexer, null));
                }
                else
                {
                    var column = ParseColumnDefinition(ref lexer);
                    columnBuilder.Add(column);
                    for (int index = 0; index < column.Constraints.Count; index++)
                    {
                        ChargeListEntry(ref lexer, constraintBuilder.Count);
                        constraintBuilder.Add(column.Constraints[index]);
                    }
                }

                if (lexer.Current.Type == TokenType.Comma)
                {
                    Advance(ref lexer);
                    if (lexer.Current.Type == TokenType.RightParen)
                    {
                        AddExpectedDiagnostic(ref lexer, "a column or constraint definition after ','");
                    }
                }
                else { break; }
            }

            ExpectDdlToken(ref lexer, TokenType.RightParen, "')'");
        }

        var columns = columnBuilder.Build();
        var constraints = constraintBuilder.Build();
        foreach (var column in columns)
        {
            if (column.IsExplicitlyNullable && !column.IsPrimaryKey && column.Identity is null &&
                constraints.Any(constraint => constraint.Kind == SqlConstraintKind.PrimaryKey &&
                    constraint.Columns.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase)))
            {
                AddSyntaxDiagnostic(pos, _lastTokenEnd, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserParseCreateTableVoid, column.ColumnName));
            }
        }

        return new SqlCreateTableExpression(table, columns, ifNotExists, null,
            Location.Create(1, 1, pos, _lastTokenEnd), constraints);
    }

    private SqlColumnDefinition ParseColumnDefinition(ref TokenLexer lexer)
    {
        int columnStart = lexer.Current.Position;
        string columnName = string.Empty;
        if (IsIdentifierOrKeyword(ref lexer))
        {
            columnName = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
        }
        else
        {
            AddExpectedDiagnostic(ref lexer, "a column name");
        }

        Assimalign.Cohesion.Database.Types.DatabaseTypeInfo? parsedType = null;
        string serialType = CurrentText(ref lexer).ToUpperInvariant();
        bool serial = serialType is "SERIAL" or "BIGSERIAL" or "SMALLSERIAL" or "SERIAL2" or "SERIAL4" or "SERIAL8";
        string dataType = serial ? serialType is "SMALLSERIAL" or "SERIAL2" ? "SMALLINT" : serialType is "BIGSERIAL" or "SERIAL8" ? "BIGINT" : "INT" : ParseDefinitionType(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorColumnSubject, columnName), out parsedType);
        Assimalign.Cohesion.Database.Types.DatabaseTypeInfo? resolvedType = parsedType;
        if (serial)
        {
            RequireSchemaClause(ref lexer, SqlClauses.Serial);
            Advance(ref lexer);
            SqlTypeNames.TryResolve(dataType, null, null, null, out var builtinType);
            resolvedType = builtinType;
        }

        // Parse optional constraints
        bool isNullable = true;
        bool sawNull = false;
        bool sawNotNull = false;
        bool isPrimaryKey = false;
        SqlExpression? defaultValue = null;
        string? collationName = null;
        SqlExpression? generation = null;
        bool isVirtual = false;
        SqlIdentityDefinition? identity = serial ? new SqlIdentityDefinition(false, 1, 1) : null;
        var constraints = new SqlSyntaxList<SqlConstraintDefinition>.Builder();

        while (!IsAtEnd(ref lexer) &&
               lexer.Current.Type != TokenType.Comma &&
               lexer.Current.Type != TokenType.RightParen &&
               lexer.Current.Type != TokenType.Semicolon)
        {
            if (IsWord(ref lexer, "GENERATED") || IsWord(ref lexer, "IDENTITY"))
            {
                bool duplicate = identity is not null || generation is not null;
                var parsed = ParseGeneration(ref lexer, out var expression, out isVirtual);
                if (duplicate)
                {
                    AddSyntaxDiagnostic(columnStart, _lastTokenEnd, generation is not null || expression is not null
                        ? ErrorMessages.GenerationConflict : ErrorMessages.QueryParserParseColumnDefinitionVoid);
                }
                identity ??= parsed;
                generation ??= expression;
            }
            else if (IsKeyword(ref lexer, "COLLATE"))
            {
                if (collationName is not null)
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseColumnDefinitionVoid2);
                }
                Advance(ref lexer);
                collationName = ParseCollationName(ref lexer);
            }
            else if (IsKeyword(ref lexer, "NOT"))
            {
                Advance(ref lexer);
                if (IsKeyword(ref lexer, "NULL"))
                {
                    isNullable = false;
                    sawNotNull = true;
                    Advance(ref lexer);
                    RefuseConstraintTiming(ref lexer, "NOT NULL", unsupported: false);
                }
                else
                {
                    // A bare NOT used to be skipped, leaving the column nullable.
                    AddExpectedDiagnostic(ref lexer, "NULL after NOT");
                }
            }
            else if (IsKeyword(ref lexer, "NULL"))
            {
                isNullable = true;
                sawNull = true;
                Advance(ref lexer);
            }
            else if (IsConstraintStart(ref lexer))
            {
                // A column constraint also stores a one-name list for its column.
                ChargeListEntry(ref lexer, constraints.Count, itemBytes: 64);
                var constraint = ParseConstraint(ref lexer, columnName);
                constraints.Add(constraint);
                if (constraint.Kind == SqlConstraintKind.PrimaryKey)
                {
                    isPrimaryKey = true;
                }
            }
            else if (IsKeyword(ref lexer, "DEFAULT"))
            {
                Advance(ref lexer);
                defaultValue = ParseDeclarationExpression(ref lexer, DeclarationExpressionKind.ColumnDefault);
            }
            else
            {
                // Recovery leaves an offending token in place, so this may already be
                // reported; either way, skip to the end of this column definition so one
                // mistake yields one diagnostic.
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseColumnDefinitionVoid3);
                SkipToColumnDefinitionEnd(ref lexer);
            }
        }

        if (generation is not null && defaultValue is not null)
        {
            AddSyntaxDiagnostic(columnStart, _lastTokenEnd, ErrorMessages.GenerationDefaultConflict);
        }
        // PostgreSQL parse_utilcmd.c:873: explicit NULL conflicts with every NOT NULL implication.
        if (sawNull && (sawNotNull || isPrimaryKey || identity is not null))
        {
            AddSyntaxDiagnostic(columnStart, _lastTokenEnd, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserParseCreateTableVoid, columnName));
        }
        return new SqlColumnDefinition(columnName, dataType, isNullable && identity is null, isPrimaryKey, defaultValue, constraints.Build(), collationName, resolvedType, identity, sawNull, generationExpression: generation, isVirtual: isVirtual);
    }

    /// <summary>
    /// Parses the arguments of a parameterized type, <c>(n)</c> or <c>(n, m)</c>, into
    /// their normalized text. Each argument must be an unsigned integer literal. The
    /// MAX means unbounded only for VARCHAR, NVARCHAR and VARBINARY. The
    /// arguments used to be the concatenated text of every token up to <c>)</c>, so
    /// <c>VARCHAR(25 5)</c> became VARCHAR(255), <c>DECIMAL(10, 2, 5)</c> lost its third
    /// argument and <c>VARCHAR(MAX)</c> failed in the planner with a raw format error.
    /// </summary>
    private string ParseTypeArguments(ref TokenLexer lexer, string subject, string typeName)
    {
        Advance(ref lexer); // consume (
        if (SqlTypeModifiers.IsSpatial(typeName))
        {
            int start = lexer.Current.Position;
            string kind = CurrentText(ref lexer);
            bool valid = IsIdentifierOrKeyword(ref lexer) && SqlTypeModifiers.TrySpatialKind(kind, out _);
            if (valid) { Advance(ref lexer); }
            int? srid = null;
            if (valid && lexer.Current.Type == TokenType.Comma)
            {
                Advance(ref lexer);
                valid = TryReadCastArgument(ref lexer, out srid);
            }
            if (valid && typeName.Equals("GEOGRAPHY", StringComparison.OrdinalIgnoreCase))
            {
                valid = SqlTypeModifiers.TryNormalizeGeographySrid(ref srid);
            }
            if (valid && lexer.Current.Type == TokenType.RightParen)
            {
                Advance(ref lexer);
                return srid is null ? $"({kind.ToUpperInvariant()})" :
                    string.Create(CultureInfo.InvariantCulture, $"({kind.ToUpperInvariant()},{srid})");
            }
            AddTypeModifierDiagnostic(subject, ErrorMessages.SpatialModifierInvalid, start, CurrentTokenEnd(ref lexer));
            SkipToClosingParenthesis(ref lexer);
            return string.Empty;
        }
        if (IsKeywordOrFunction(ref lexer, "MAX") && SqlTypeModifiers.AllowsMax(typeName))
        {
            Advance(ref lexer);
            if (lexer.Current.Type == TokenType.RightParen)
            {
                Advance(ref lexer);
                return "(MAX)";
            }
            AddTypeModifierDiagnostic(subject, SqlTypeModifiers.ArgumentShape, lexer.Current.Position,
                lexer.Current.Position + lexer.Current.Value.Length);
            SkipToClosingParenthesis(ref lexer);
            return string.Empty;
        }
        if (TryReadCastArgument(ref lexer, out int? first))
        {
            int? second = null;
            bool valid = true;
            if (lexer.Current.Type == TokenType.Comma)
            {
                Advance(ref lexer);
                valid = TryReadCastArgument(ref lexer, out second);
            }

            if (valid && lexer.Current.Type == TokenType.RightParen)
            {
                Advance(ref lexer);
                return second is null
                    ? string.Create(CultureInfo.InvariantCulture, $"({first})")
                    : string.Create(CultureInfo.InvariantCulture, $"({first},{second})");
            }

            if (valid && (IsAtEnd(ref lexer) || lexer.Current.Type == TokenType.Semicolon))
            {
                AddExpectedDiagnostic(ref lexer, "')' after the type arguments");
                return string.Empty;
            }
        }

        AddTypeModifierDiagnostic(subject, SqlTypeModifiers.ArgumentShape, lexer.Current.Position,
            lexer.Current.Position + lexer.Current.Value.Length);
        SkipToClosingParenthesis(ref lexer);
        return string.Empty;
    }

    /// <summary>
    /// Skips to the <c>,</c> or <c>)</c> that ends the current column definition, across
    /// nested parentheses, stopping at <c>;</c>.
    /// </summary>
    private void SkipToColumnDefinitionEnd(ref TokenLexer lexer)
    {
        int depth = 0;
        while (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
        {
            if (depth == 0 && lexer.Current.Type is TokenType.Comma or TokenType.RightParen)
            {
                return;
            }

            if (lexer.Current.Type == TokenType.LeftParen)
            {
                depth++;
            }
            else if (lexer.Current.Type == TokenType.RightParen)
            {
                depth--;
            }

            Advance(ref lexer);
        }
    }

    /// <summary>
    /// Parses one supported ALTER TABLE action. Unknown or incomplete actions are rejected here,
    /// naming it, and yields a bare <see cref="SqlQueryCommandType.Alter"/> expression
    /// rather than an action node: a stub action once reached the catalog as a DROP of
    /// column <c>?</c> (#1068).
    /// </summary>
    private SqlQueryExpression ParseAlterTable(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer); // consume ALTER
        if (IsWord(ref lexer, "USER")) { return ParseUser(ref lexer, pos, SqlQueryCommandType.Alter); }
        if (IsWord(ref lexer, "SEQUENCE")) { return ParseSequence(ref lexer, pos, alter: true); }
        if (IsWord(ref lexer, "TYPE")) { return ParseAlterType(ref lexer, pos); }

        // TABLE is required: ALTER INDEX ix RENAME TO iy used to report IX as the
        // unsupported ALTER TABLE action.
        if (!IsKeyword(ref lexer, "TABLE"))
        {
            if (lexer.Current.Type == TokenType.Keyword)
            {
                AddSyntaxDiagnostic(ref lexer,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserParseAlterTableVoid, CurrentText(ref lexer).ToUpperInvariant()));
            }
            else
            {
                AddExpectedDiagnostic(ref lexer, "TABLE after ALTER");
            }

            ConsumeRemaining(ref lexer);
            return new SqlQueryExpression(SqlQueryCommandType.Alter, null,
                Location.Create(1, 1, pos, _lastTokenEnd));
        }
        Advance(ref lexer);

        // Table reference (no alias). ADD or DROP here means the table name is missing:
        // ALTER TABLE ADD COLUMN c INT used to report COLUMN as the unsupported action.
        var table = IsKeyword(ref lexer, "ADD") || IsKeyword(ref lexer, "DROP")
            ? MissingTableReference(ref lexer)
            : ParseUnaliasedTableReference(ref lexer);

        // Action: ADD/DROP, RENAME, a column facet, or a complete ALTER COLUMN definition.
        SqlAlterAction? action;
        if (IsWord(ref lexer, "RENAME"))
        {
            action = ParseRenameAction(ref lexer);
        }
        else if (IsWord(ref lexer, "ALTER") && !IsAlterColumnDefinition(lexer))
        {
            action = ParseAlterColumnFacet(ref lexer);
        }
        else if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "ALTER") && IsAlterColumnDefinition(lexer))
        {
            Advance(ref lexer);
            ExpectKeyword(ref lexer, "COLUMN", "ALTER COLUMN");
            action = new SqlAlterColumnAction(ParseColumnDefinition(ref lexer));
        }
        else if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "ADD"))
        {
            Advance(ref lexer);
            if (IsConstraintStart(ref lexer))
            {
                action = new SqlAlterAddConstraintAction(ParseConstraint(ref lexer, null));
            }
            else
            {
                // Optional COLUMN keyword
                if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "COLUMN"))
                {
                    Advance(ref lexer);
                }
                if (!IsIdentifierOrKeyword(ref lexer))
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseAlterTableVoid2);
                }
                action = new SqlAlterAddColumnAction(ParseColumnDefinition(ref lexer));
            }
        }
        else if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "DROP"))
        {
            Advance(ref lexer);
            bool isConstraint = IsKeyword(ref lexer, "CONSTRAINT");
            if (isConstraint) { Advance(ref lexer); }
            // Optional COLUMN keyword
            if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "COLUMN"))
            {
                Advance(ref lexer);
            }

            string colName = string.Empty;
            if (!IsAtEnd(ref lexer) && IsIdentifierOrKeyword(ref lexer))
            {
                colName = CurrentIdentifierText(ref lexer);
                Advance(ref lexer);
            }
            else
            {
                AddSyntaxDiagnostic(ref lexer, isConstraint
                    ? ErrorMessages.SqlQueryParserParseAlterTableVoid3
                    : ErrorMessages.SqlQueryParserParseAlterTableVoid4);
            }
            action = isConstraint
                ? new SqlAlterDropConstraintAction(colName)
                : new SqlAlterDropColumnAction(colName);
        }
        else
        {
            if (IsWord(ref lexer, "SET") && TryPeekToken(lexer, out string next, out _) && next.Equals("SCHEMA", StringComparison.OrdinalIgnoreCase))
            { RejectAlterForm(ref lexer, "SET SCHEMA"); }
            else { RejectAlterTableAction(ref lexer); }
            ConsumeRemaining(ref lexer);
            return new SqlQueryExpression(SqlQueryCommandType.Alter, null,
                Location.Create(1, 1, pos, _lastTokenEnd));
        }

        if (action is null)
        {
            return new SqlQueryExpression(SqlQueryCommandType.Alter, null, Location.Create(1, 1, pos, _lastTokenEnd));
        }
        if (lexer.Current.Type == TokenType.Comma)
        {
            RejectAlterForm(ref lexer, "comma-separated ALTER TABLE actions");
        }
        return new SqlAlterTableExpression(table, action, null,
            Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private enum DeclarationExpressionKind : byte { None, Check, ColumnDefault, DomainDefault, Generation, IndexPredicate, Function, FunctionQuery }

    private DeclarationExpressionKind _declarationExpression;
    private bool _columnDefault;

    private SqlExpression ParseDeclarationExpression(ref TokenLexer lexer, DeclarationExpressionKind kind)
    {
        _declarationExpression = kind;
        try
        {
            var expression = kind switch
            {
                DeclarationExpressionKind.Check or DeclarationExpressionKind.Generation or
                    DeclarationExpressionKind.IndexPredicate or DeclarationExpressionKind.Function => ParseExpression(ref lexer),
                DeclarationExpressionKind.DomainDefault => ParseUnary(ref lexer),
                _ => ParseColumnDefault(ref lexer),
            };
            if (_declarationExpression != DeclarationExpressionKind.FunctionQuery) { return expression; }
            // SQL functions with relational operands already support a SELECT
            // body. Give the enclosing scalar expression that query scope.
            var select = new SqlSelectExpression([new(expression, null)], [], null, [], null, [],
                null, null, false, null, expression.Location);
            return new SqlSubqueryExpression(select, expression.Location);
        }
        finally { _declarationExpression = DeclarationExpressionKind.None; }
    }

    private SqlExpression ParseColumnDefault(ref TokenLexer lexer)
    {
        // PostgreSQL gram.y:4032-4037 uses b_expr so a following NOT NULL is
        // a column constraint. Parentheses and call arguments retain full expressions.
        _columnDefault = true;
        try { return ParsePredicates(ref lexer, 1, restricted: true); }
        finally { _columnDefault = false; }
    }

    private SqlAlterAction? ParseRenameAction(ref TokenLexer lexer)
    {
        Advance(ref lexer);
        if (IsWord(ref lexer, "CONSTRAINT"))
        {
            RejectAlterForm(ref lexer, "RENAME CONSTRAINT");
            return null;
        }
        if (IsWord(ref lexer, "TO"))
        {
            Advance(ref lexer);
            string target = ReadAlterName(ref lexer, "table name after RENAME TO");
            if (lexer.Current.Type == TokenType.Dot)
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseRenameActionVoid);
                ConsumeRemaining(ref lexer);
            }
            return new SqlAlterRenameTableAction(target);
        }
        if (IsWord(ref lexer, "COLUMN")) { Advance(ref lexer); }
        string column = ReadAlterName(ref lexer, "column name after RENAME");
        ExpectIdentityWord(ref lexer, "TO");
        return new SqlAlterRenameColumnAction(column, ReadAlterName(ref lexer, "column name after TO"));
    }

    private SqlAlterAction? ParseAlterColumnFacet(ref TokenLexer lexer)
    {
        Advance(ref lexer);
        if (IsWord(ref lexer, "CONSTRAINT"))
        {
            RejectAlterForm(ref lexer, "ALTER CONSTRAINT");
            return null;
        }
        if (IsWord(ref lexer, "COLUMN")) { Advance(ref lexer); }
        string column = ReadAlterName(ref lexer, "column name after ALTER");
        if (ParseIdentityAlter(ref lexer, column) is { } identity) { return identity; }
        bool set = IsWord(ref lexer, "SET");
        bool drop = IsWord(ref lexer, "DROP");
        if (set || drop)
        {
            Advance(ref lexer);
            if (IsWord(ref lexer, "EXPRESSION"))
            {
                if (set)
                {
                    RejectAlterForm(ref lexer, "SET EXPRESSION");
                    return null;
                }
                Advance(ref lexer);
                return new SqlAlterDropExpressionAction(column, ParseExistenceGuard(ref lexer, notExists: false));
            }
            if (IsWord(ref lexer, "DEFAULT"))
            {
                Advance(ref lexer);
                return set ? new SqlAlterSetDefaultAction(column, ParseDeclarationExpression(ref lexer, DeclarationExpressionKind.ColumnDefault)) : new SqlAlterDropDefaultAction(column);
            }
            if (IsWord(ref lexer, "NOT"))
            {
                Advance(ref lexer);
                ExpectKeyword(ref lexer, "NULL", "NOT NULL");
                return set ? new SqlAlterSetNotNullAction(column) : new SqlAlterDropNotNullAction(column);
            }
        }
        if (set && IsWord(ref lexer, "DATA"))
        {
            Advance(ref lexer);
            ExpectIdentityWord(ref lexer, "TYPE");
            return ParseAlterColumnType(ref lexer, column);
        }
        if (!set && !drop && IsWord(ref lexer, "TYPE"))
        {
            Advance(ref lexer);
            return ParseAlterColumnType(ref lexer, column);
        }
        else
        {
            RejectAlterTableAction(ref lexer);
            ConsumeRemaining(ref lexer);
        }
        return null;
    }

    private SqlAlterAction ParseAlterColumnType(ref TokenLexer lexer, string column)
    {
        string typeName = CurrentIdentifierText(ref lexer);
        string type = ParseDefinitionType(ref lexer, column, out var resolved);
        string? collation = null;
        if (IsWord(ref lexer, "COLLATE"))
        {
            Advance(ref lexer);
            collation = ParseCollationName(ref lexer);
        }
        SqlExpression? conversion = null;
        if (IsWord(ref lexer, "USING"))
        {
            Advance(ref lexer);
            conversion = ParseOperand(ref lexer, OperandRule.Expression);
        }
        return new SqlAlterColumnTypeAction(new SqlColumnDefinition(column, type, true, false, null,
            collationName: collation, resolvedType: resolved, typeName: typeName), conversion);
    }

    private string ReadAlterName(ref TokenLexer lexer, string subject)
    {
        if (!IsIdentifierOrKeyword(ref lexer))
        {
            AddExpectedDiagnostic(ref lexer, subject);
            return string.Empty;
        }
        string name = CurrentIdentifierText(ref lexer);
        Advance(ref lexer);
        return name;
    }

    private void RejectAlterForm(ref TokenLexer lexer, string action)
    {
        _parseDiagnostics.Add(QueryDiagnostics.UnsupportedClause(action, Profile.Language,
            Location.Create(1, 1, lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length)));
        ConsumeRemaining(ref lexer);
    }

    private static bool IsAlterColumnDefinition(TokenLexer lexer)
    {
        // TYPE/SET DATA TYPE and facets have separate action nodes.
        // This action uses the same full column definition as CREATE and ADD.
        Next(ref lexer);
        if (!IsKeyword(ref lexer, "COLUMN"))
        {
            return false;
        }
        Next(ref lexer);
        if (!IsIdentifierOrKeyword(ref lexer))
        {
            return false;
        }
        Next(ref lexer);
        return CurrentText(ref lexer).ToUpperInvariant() is not ("TYPE" or "SET" or "DROP" or "ADD" or "RESTART");

        static void Next(ref TokenLexer tokens)
        {
            while (tokens.MoveNext())
            {
                if (tokens.Current.Type != TokenType.Comment)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Reports an unknown or incomplete ALTER TABLE action with the supported grammar.
    /// </summary>
    private void RejectAlterTableAction(ref TokenLexer lexer)
    {
        const string supported = "ADD [COLUMN], ADD CONSTRAINT, DROP [COLUMN], DROP CONSTRAINT, RENAME TO, RENAME [COLUMN], ALTER COLUMN, and ALTER [COLUMN] SET/DROP DEFAULT or SET/DROP NOT NULL";
        if (IsAtEnd(ref lexer) || lexer.Current.Type == TokenType.Semicolon)
        {
            AddSyntaxDiagnostic(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserRejectAlterTableActionVoid, supported));
            return;
        }

        int start = lexer.Current.Position;
        int end = start + lexer.Current.Value.Length;
        string action = CurrentText(ref lexer).ToUpperInvariant();
        if (lexer.Current.Type is TokenType.Identifier or TokenType.Keyword &&
            TryPeekToken(lexer, out string next, out int nextEnd) &&
            next.ToUpperInvariant() is "COLUMN" or "CONSTRAINT" or "TO")
        {
            action = $"{action} {next.ToUpperInvariant()}";
            end = nextEnd;
        }

        AddSyntaxDiagnostic(start, end,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserRejectAlterTableActionVoid2, action, supported));
    }

    /// <summary>
    /// Dispatches DROP on its object word, including contextual SCHEMA, before the
    /// historical optional-TABLE fallback.
    /// </summary>
    private SqlQueryExpression ParseDrop(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer); // consume DROP
        if (IsWord(ref lexer, "USER")) { return ParseUser(ref lexer, pos, SqlQueryCommandType.Drop); }
        if (IsWord(ref lexer, "SEQUENCE")) { return ParseDropSequence(ref lexer, pos); }

        if (IsKeyword(ref lexer, "VIEW")) { return ParseDropView(ref lexer, pos); }
        if (IsWord(ref lexer, "SCHEMA"))
        {
            return ParseDropSchema(ref lexer, pos);
        }

        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "INDEX"))
        {
            return ParseDropIndex(ref lexer, pos);
        }

        if (IsKeyword(ref lexer, "FUNCTION"))
        {
            return ParseDropFunction(ref lexer, pos);
        }
        if (IsWord(ref lexer, "TYPE")) { return ParseDropType(ref lexer, pos); }
        if (IsKeyword(ref lexer, "DOMAIN"))
        {
            return ParseDropDomain(ref lexer, pos);
        }
        return ParseDropTable(ref lexer, pos);
    }

    private SqlDropIndexExpression ParseDropIndex(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer); // consume INDEX

        bool ifExists = ParseExistenceGuard(ref lexer, notExists: false);

        // Index name
        string indexName = "?";
        if (IsNameToken(ref lexer))
        {
            indexName = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
        }
        else
        {
            AddExpectedDiagnostic(ref lexer, "an index name");
        }

        // ON <table> — required by the dialect (index names are table-scoped).
        ExpectKeyword(ref lexer, "ON", "ON and the table of the index");

        var table = ParseUnaliasedTableReference(ref lexer);

        return new SqlDropIndexExpression(indexName, table, ifExists, null,
            Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private SqlDropTableExpression ParseDropTable(ref TokenLexer lexer, int pos)
    {
        // TABLE
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "TABLE"))
        {
            Advance(ref lexer);
        }

        bool ifExists = ParseExistenceGuard(ref lexer, notExists: false);

        var table = ParseUnaliasedTableReference(ref lexer);

        return new SqlDropTableExpression(table, ifExists, null,
            Location.Create(1, 1, pos, _lastTokenEnd));
    }

    /// <summary>
    /// Parses an optionally schema-qualified table reference without alias
    /// support (the DDL form). A missing reference is reported and yields the
    /// <c>?</c> placeholder, which never executes because of that error.
    /// </summary>
    private SqlTableReference ParseUnaliasedTableReference(ref TokenLexer lexer)
    {
        if (IsNameToken(ref lexer))
        {
            string firstPart = CurrentIdentifierText(ref lexer);
            string? schemaName = null;

            if (Advance(ref lexer) && lexer.Current.Type == TokenType.Dot)
            {
                if (Advance(ref lexer) && IsIdentifierOrKeyword(ref lexer))
                {
                    schemaName = firstPart;
                    firstPart = CurrentIdentifierText(ref lexer);
                    Advance(ref lexer);
                }
                else
                {
                    AddExpectedDiagnostic(ref lexer, "a table name after '.'");
                }
            }

            return new SqlTableReference(firstPart, schemaName, null);
        }

        return MissingTableReference(ref lexer);
    }

    private SqlTableReference MissingTableReference(ref TokenLexer lexer)
    {
        AddExpectedDiagnostic(ref lexer, "a table name");
        return new SqlTableReference("?", null, null);
    }
}
