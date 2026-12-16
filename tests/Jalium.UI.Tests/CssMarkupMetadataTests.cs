using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Markup;
using Jalium.UI.Styling;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class CssMarkupMetadataTests
{
    [Fact]
    public void RecordsNamespaceVariantsAndUpdatesExistingAttributesInPlace()
    {
        var element = new Border();
        XamlBuilder.SetXmlIdentity(element, "urn:controls", "Card");
        XamlBuilder.RecordXmlAttribute(element, "urn:first", "probe", "old");
        XamlBuilder.RecordXmlAttribute(element, "urn:second", "probe", "second");
        for (int i = 0; i < 5; i++)
            XamlBuilder.RecordXmlAttribute(element, "", $"extra{i}", i.ToString());

        Assert.True(CssXmlIdentity.HasQualifiedAttribute(element, "probe"));
        XamlBuilder.RecordXmlAttribute(element, "urn:first", "probe", "new");
        XamlBuilder.RecordXmlAttribute(element, "urn:first", "probe", "new");
        XamlBuilder.RecordXmlAttribute(element, "", "probe", "unqualified");

        Assert.False(CssXmlIdentity.HasQualifiedAttribute(element, "probe"));
        Assert.Collection(CssXmlIdentity.Attributes(element, null, "probe"),
            attribute => Assert.Equal((new CssExpandedName("urn:first", "probe"), "new", null),
                attribute),
            attribute => Assert.Equal((new CssExpandedName("urn:second", "probe"), "second", null),
                attribute),
            attribute => Assert.Equal((new CssExpandedName("", "probe"), "unqualified", null),
                attribute));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReinitializingMarkupClearsAttributesAndKeepsTheDeclarationAssembly(bool visual)
    {
        DependencyObject element = visual ? new Border() : new Run();
        var assembly = typeof(CssMarkupMetadataTests).Assembly;
        CssXmlIdentity.RecordSourceAssembly(element, assembly);
        XamlBuilder.SetXmlIdentity(element, "urn:controls", "Card");
        XamlBuilder.RecordXmlAttribute(element, "urn:props", "probe", "value");
        Assert.Single(CssXmlIdentity.Attributes(element, "urn:props", "probe"));

        XamlBuilder.SetXmlIdentity(element, "urn:controls", "Card", resetAttributes: true);
        CssXmlIdentity.RecordSourceAssembly(element, typeof(FrameworkElement).Assembly);

        Assert.Equal(new CssExpandedName("urn:controls", "Card"), CssXmlIdentity.Name(element));
        Assert.Empty(CssXmlIdentity.Attributes(element, "urn:props", "probe"));
        Assert.Same(assembly, CssXmlIdentity.SourceAssembly(element));
    }
}
