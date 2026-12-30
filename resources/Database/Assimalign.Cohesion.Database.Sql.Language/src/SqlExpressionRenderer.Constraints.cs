using System;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Language;

public static partial class SqlExpressionRenderer
{
    /// <summary>Renders a normalized column or table constraint as a table constraint.</summary>
    /// <param name="constraint">The parsed constraint.</param>
    /// <returns>Canonical SQL with explicit DELETE then UPDATE actions for a foreign key.</returns>
    /// <exception cref="ArgumentNullException">The constraint is null.</exception>
    /// <exception cref="NotSupportedException">The constraint or action is unknown.</exception>
    /// <exception cref="InsufficientExecutionStackException">The CHECK predicate exceeds available stack.</exception>
    public static string Render(SqlConstraintDefinition constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        return RenderConstraint(constraint, inline: false);
    }

    private static string Clustering(bool? clustered)
        => clustered switch { true => " CLUSTERED", false => " NONCLUSTERED", null => "" };

    private static string RenderConstraint(SqlConstraintDefinition constraint, bool inline)
    {
        string prefix = constraint.Name is { } name ? "CONSTRAINT " + Identifier(name) + " " : "";
        string columns = inline ? "" : " (" + string.Join(", ", constraint.Columns.Select(Identifier)) + ")";
        return prefix + (constraint.Kind switch
        {
            SqlConstraintKind.PrimaryKey => "PRIMARY KEY" + Clustering(constraint.IsClustered) + columns,
            SqlConstraintKind.Unique => "UNIQUE" + Clustering(constraint.IsClustered) + columns,
            SqlConstraintKind.Check => "CHECK (" + Render(constraint.CheckExpression!) + ")",
            SqlConstraintKind.ForeignKey => (inline ? "REFERENCES " : "FOREIGN KEY" + columns + " REFERENCES ") +
                SequenceName(constraint.ReferencedTable!) + " (" + string.Join(", ", constraint.ReferencedColumns.Select(Identifier)) +
                ") ON DELETE " + ReferentialAction(constraint.OnDelete) + " ON UPDATE " + ReferentialAction(constraint.OnUpdate) +
                (constraint.IsDeferrable ? (constraint.InitiallyDeferred ? " DEFERRABLE INITIALLY DEFERRED" : " DEFERRABLE INITIALLY IMMEDIATE") : ""),
            _ => throw new NotSupportedException(ErrorMessages.ConstraintRenderingUnknown),
        });
    }

    private static string ReferentialAction(SqlReferentialAction action) => action switch
    {
        SqlReferentialAction.Restrict => "RESTRICT",
        SqlReferentialAction.Cascade => "CASCADE",
        SqlReferentialAction.NoAction => "NO ACTION",
        SqlReferentialAction.SetNull => "SET NULL",
        SqlReferentialAction.SetDefault => "SET DEFAULT",
        _ => throw new NotSupportedException(ErrorMessages.ConstraintRenderingUnknown),
    };
}
