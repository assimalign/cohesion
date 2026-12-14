namespace Assimalign.Cohesion.Database.Documents.Internal;

internal record DocumentSystemCollectionPlan(DocumentLogicalPlan Logical, string Name) : DocumentStatementPlan;
