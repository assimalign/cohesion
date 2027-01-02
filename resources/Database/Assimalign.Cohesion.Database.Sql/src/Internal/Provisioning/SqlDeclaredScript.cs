using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[global::System.Diagnostics.DebuggerDisplay("SqlDeclaredScript")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDeclaredScript.DebugView))]
internal sealed class SqlDeclaredScript
{
    internal SqlDeclaredScript(string name, string sql, SqlQueryParserOptions options)
    {
        Name = name;
        ContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
        var statements = new List<SqlQueryRequest>();
        SqlScriptSplitter.Split(sql, Add);
        Statements = statements.AsReadOnly();

        void Add(Range range)
        {
            var request = SqlQueryRequest.FromSql(sql[range], null, options);
            if (request.Statement.SqlExpression is SqlTransactionExpression transaction)
            {
                throw new SqlScriptException("CS03203", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.SqlDeclaredScriptDatabase, name), transaction.Location);
            }
            if (request.Statement.SqlExpression is SqlCreateUserExpression or SqlAlterUserExpression or SqlDropUserExpression
                or SqlExplainExpression { Statement: SqlCreateUserExpression or SqlAlterUserExpression or SqlDropUserExpression })
            {
                throw new SqlScriptException("CS03204", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.UserScript, name), request.Statement.SqlExpression.Location);
            }
            statements.Add(request);
        }
    }
    internal string ObjectKey(int position, Func<string, int, SqlType> resolveType) => Statements[position].Statement.SqlExpression switch
    {
        SqlCreateTableExpression table => SqlObjectIdentity.Table(table.Table.SchemaName ?? SqlPlanner.DefaultSchema, table.Table.TableName),
        SqlCreateTableAsExpression table => SqlObjectIdentity.Table(table.Table.SchemaName ?? SqlPlanner.DefaultSchema, table.Table.TableName),
        SqlCreateViewExpression view => SqlObjectIdentity.View(view.View.SchemaName ?? SqlPlanner.DefaultSchema, view.View.TableName),
        SqlDropViewExpression view => SqlObjectIdentity.View(view.View.SchemaName ?? SqlPlanner.DefaultSchema, view.View.TableName),
        SqlCreateSchemaExpression schema => SqlObjectIdentity.Schema(schema.Name),
        SqlAlterTableExpression table => SqlObjectIdentity.Table(table.Table.SchemaName ?? SqlPlanner.DefaultSchema, table.Table.TableName),
        SqlDropTableExpression table => SqlObjectIdentity.Table(table.Table.SchemaName ?? SqlPlanner.DefaultSchema, table.Table.TableName),
        SqlTruncateExpression truncate => SqlObjectIdentity.Table(truncate.Tables[0].Table.SchemaName ?? SqlPlanner.DefaultSchema, truncate.Tables[0].Table.TableName),
        SqlDropSchemaExpression schema => SqlObjectIdentity.Schema(schema.Name),
        SqlCreateIndexExpression index => SqlObjectIdentity.Index(index.Table.SchemaName ?? SqlPlanner.DefaultSchema, index.Table.TableName, index.IndexName),
        SqlDropIndexExpression index => SqlObjectIdentity.Index(index.Table.SchemaName ?? SqlPlanner.DefaultSchema, index.Table.TableName, index.IndexName),
        SqlCreateFunctionExpression function => "F:" + SqlDefinitionBinder.Signature(function.Name, function.Parameters.Select((parameter, index) => resolveType(parameter.DataType, index))),
        SqlDropFunctionExpression function => "F:" + SqlDefinitionBinder.Signature(function.Name, function.ParameterTypes.Select(resolveType)),
        SqlCreateEnumExpression type => SqlDefinitionBinder.DomainKey(type.Name),
        SqlAlterEnumExpression type => SqlDefinitionBinder.DomainKey(type.Name),
        SqlDropTypeExpression drop => SqlDefinitionBinder.DropTypeKey(drop.Names),
        SqlCreateDomainExpression domain => SqlDefinitionBinder.DomainKey(domain.Name),
        SqlDropDomainExpression domain => SqlDefinitionBinder.DomainKey(domain.Name),
        _ => string.Empty,
    };
    internal bool IsSupplied { get; init; }
    internal string Name { get; }
    internal string ContentHash { get; }
    internal IReadOnlyList<SqlQueryRequest> Statements { get; }
    internal static string Hash(IReadOnlyList<SqlDeclaredScript> scripts)
    {
        var text = new StringBuilder();
        foreach (var script in scripts) { text.Append(script.Name.Length).Append(':').Append(script.Name).Append(script.ContentHash); }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDeclaredScript value)
        {
            _ = value;
        }
    }
}
