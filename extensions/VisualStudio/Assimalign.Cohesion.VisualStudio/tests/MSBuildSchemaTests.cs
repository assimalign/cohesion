using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Checks the XML editor catalog and the ValueType completions it adds to MSBuild.
/// </summary>
public sealed class MSBuildSchemaTests
{
    private const string msbuildNamespace = "http://schemas.microsoft.com/developer/msbuild/2003";
    private const string schemaName = "Assimalign.Cohesion.MSBuild.xsd";
    private static readonly string _directory = Path.Combine(AppContext.BaseDirectory, "Schemas");
    private static readonly string _stub = Path.Combine(AppContext.BaseDirectory, "TestObjects", "Microsoft.Build.stub.xsd");

    /// <summary>
    /// Each association selects the installed schema without enabling validation of MSBuild expressions.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Catalog: Should associate C# projects, props and targets")]
    public void Catalog_MSBuildFiles_ShouldEnableCompletionWithoutValidation()
    {
        // Arrange
        XNamespace catalog = "http://schemas.microsoft.com/xsd/catalog";
        string path = Path.Combine(_directory, "Assimalign.Cohesion.MSBuild.Catalog.xml");

        // Act
        var root = XElement.Load(path);
        var associations = root.Elements(catalog + "Association").ToArray();

        // Assert
        root.Name.ShouldBe(catalog + "SchemaCatalog");
        associations.Select(item => item.Attribute("extension")!.Value).Order(StringComparer.Ordinal)
            .ShouldBe(["csproj", "props", "targets"]);
        File.Exists(Path.Combine(_directory, schemaName)).ShouldBeTrue();
        foreach (var association in associations)
        {
            association.Attribute("schema")!.Value.ShouldBe($"%InstallRoot%/xml/schemas/{schemaName}");
            association.Attribute("defaultNamespace")!.Value.ShouldBe(msbuildNamespace);
            association.Attribute("enableValidation")!.Value.ShouldBe("false");
        }
    }

    /// <summary>
    /// Supplies the stub on every machine and each installed Visual Studio 2026 language schema.
    /// </summary>
    /// <returns>One MSBuild schema path per test case.</returns>
    public static IEnumerable<object[]> GetMSBuildSchemas()
    {
        yield return [_stub];

        string? programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
        if (string.IsNullOrEmpty(programFiles))
        {
            yield break;
        }

        string root = Path.Combine(programFiles, "Microsoft Visual Studio", "18");
        if (!Directory.Exists(root))
        {
            yield break;
        }

        foreach (string installation in Directory.EnumerateDirectories(root))
        {
            string schemas = Path.Combine(installation, "Xml", "Schemas");
            if (!Directory.Exists(schemas))
            {
                continue;
            }

            foreach (string language in Directory.EnumerateDirectories(schemas))
            {
                string path = Path.Combine(language, "Microsoft.Build.xsd");
                if (File.Exists(path))
                {
                    yield return [path];
                }
            }
        }
    }

    /// <summary>
    /// Both forms of metadata work on an item in the MSBuild substitution group.
    /// </summary>
    /// <param name="msbuildSchema">The core schema to compile alongside the extension schema.</param>
    [Theory(DisplayName = "Cohesion Test [VisualStudio] - ValueType: Should accept attributes and child elements")]
    [MemberData(nameof(GetMSBuildSchemas))]
    public void ValueType_AllMetadata_ShouldValidateInBothForms(string msbuildSchema)
    {
        // Arrange
        // Visual Studio's Project declaration also requires a target or import.
        string target = msbuildSchema == _stub ? "" : """<Target Name="Build" />""";
        var attributes = CreateProject("""
            <ValueType Include="ValueObjects\OrderCode.cs" RuntimeType="String" Namespace="Orders"
                       Kind="Struct" AccessModifier="Public" HasImplicitOperators="true"
                       HasIsValidMethod="false" HasCustomToString="true" Comparison="OrdinalIgnoreCase" />
            <ValueType Update="ValueObjects\OrderCode.cs" Namespace="Sales" />
            """, target);
        var children = CreateProject("""
            <ValueType Include="ValueObjects\OrderCode.cs" Condition="true">
                <Namespace>Orders</Namespace>
                <RuntimeType>String</RuntimeType>
                <Kind>Class</Kind>
                <AccessModifier>Internal</AccessModifier>
                <HasImplicitOperators>false</HasImplicitOperators>
                <HasIsValidMethod>true</HasIsValidMethod>
                <HasCustomToString>false</HasCustomToString>
                <Comparison>Ordinal</Comparison>
            </ValueType>
            """, target);

        // Act
        var schemas = CompileSchemas(msbuildSchema);

        // Assert
        Should.NotThrow(() => attributes.Validate(schemas, null));
        Should.NotThrow(() => children.Validate(schemas, null));
    }

    /// <summary>
    /// Unknown values and attributes must stay out of the completion list.
    /// </summary>
    /// <param name="item">A ValueType item with one invalid attribute or value.</param>
    [Theory(DisplayName = "Cohesion Test [VisualStudio] - ValueType: Should reject unsupported metadata")]
    [InlineData("""<ValueType Include="Id.cs" RuntimeType="Ulid" Namespace="Orders" />""")]
    [InlineData("""<ValueType Include="Id.cs" RuntimeType="Guid" Namespace="Orders" Unknown="true" />""")]
    public void ValueType_UnsupportedMetadata_ShouldFailValidation(string item)
    {
        // Arrange
        var schemas = CompileSchemas(_stub);
        var project = CreateProject(item);

        // Act and assert
        Should.Throw<XmlSchemaValidationException>(() => project.Validate(schemas, null));
    }

    /// <summary>
    /// Attributes and child elements offer the same choices for each setting.
    /// </summary>
    /// <param name="name">The metadata name.</param>
    /// <param name="values">The values that IntelliSense should suggest.</param>
    [Theory(DisplayName = "Cohesion Test [VisualStudio] - ValueType: Should list the supported metadata values")]
    [InlineData("RuntimeType", "Int Short Long UInt UShort ULong Double Decimal String Guid")]
    [InlineData("Kind", "Struct Class")]
    [InlineData("AccessModifier", "Public Internal None")]
    [InlineData("Comparison", "Ordinal OrdinalIgnoreCase")]
    [InlineData("HasImplicitOperators", "true false")]
    [InlineData("HasIsValidMethod", "true false")]
    [InlineData("HasCustomToString", "true false")]
    public void ValueType_EnumeratedMetadata_ShouldOfferTheSameValuesInBothForms(string name, string values)
    {
        // Arrange
        var schemas = CompileSchemas(_stub);
        var item = schemas.GlobalElements[new XmlQualifiedName("ValueType", msbuildNamespace)]
            .ShouldBeOfType<XmlSchemaElement>();
        var type = item.ElementSchemaType.ShouldBeOfType<XmlSchemaComplexType>();

        // Act
        var attribute = type.AttributeUses[new XmlQualifiedName(name)].ShouldBeOfType<XmlSchemaAttribute>();
        var child = type.ContentTypeParticle.ShouldBeOfType<XmlSchemaChoice>()
            .Items.OfType<XmlSchemaElement>().Single(element => element.Name == name);

        // Assert
        child.ElementSchemaType.ShouldBeSameAs(attribute.AttributeSchemaType);
        var restriction = attribute.AttributeSchemaType!.Content.ShouldBeOfType<XmlSchemaSimpleTypeRestriction>();
        restriction.Facets.OfType<XmlSchemaEnumerationFacet>().Select(facet => facet.Value)
            .ShouldBe(values.Split(' '), ignoreOrder: true);
    }

    /// <summary>
    /// The editor gets its tooltips from the documentation on each declaration.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Schema: Should document items, metadata and enumeration types")]
    public void Schema_CompletionEntries_ShouldHaveDocumentation()
    {
        // Arrange
        XNamespace xs = XmlSchema.Namespace;
        var schema = XElement.Load(Path.Combine(_directory, schemaName));

        // Act
        var declarations = schema.Descendants(xs + "element")
            .Concat(schema.Descendants(xs + "attribute"))
            .Concat(schema.Descendants(xs + "simpleType"));

        // Assert
        foreach (var declaration in declarations)
        {
            string? tooltip = declaration.Element(xs + "annotation")?.Element(xs + "documentation")?.Value;
            tooltip.ShouldNotBeNullOrWhiteSpace(declaration.Attribute("name")?.Value);
        }
    }

    private static XmlSchemaSet CompileSchemas(string msbuildSchema)
    {
        var schemas = new XmlSchemaSet { XmlResolver = XmlResolver.FileSystemResolver };
        schemas.Add(msbuildNamespace, msbuildSchema);
        schemas.Add(msbuildNamespace, Path.Combine(_directory, schemaName));
        schemas.Compile();
        return schemas;
    }

    private static XDocument CreateProject(string item, string target = "")
    {
        return XDocument.Parse($"""
            <Project xmlns="{msbuildNamespace}">
                <ItemGroup>{item}</ItemGroup>
                {target}
            </Project>
            """);
    }
}
