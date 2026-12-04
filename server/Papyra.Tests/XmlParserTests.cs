using Papyra.Core.Xml;
using Xunit;

namespace Papyra.Tests;

public sealed class XmlParserTests {
    [Fact]
    public void ParsesValidDocumentWithAttributesAndComments() {
        const string xml = """
                           <?xml version="1.0" encoding="utf-8"?>
                           <!-- sample comment -->
                           <Defs>
                             <ThingDef Name="BaseItem" Abstract="True">
                               <defName>Item_Test</defName>
                               <stackLimit>75</stackLimit>
                             </ThingDef>
                           </Defs>
                           """;

        var doc = XmlParser.Parse(xml);

        Assert.Empty(doc.Errors);
        Assert.NotNull(doc.Root);
        Assert.Equal("Defs", doc.Root!.Name);
        var thingDef = Assert.Single(doc.Root.Children);
        Assert.Equal("ThingDef", thingDef.Name);
        Assert.Equal(2, thingDef.Attributes.Count);
        Assert.Equal("BaseItem", thingDef.Attributes[0].Value);
        Assert.Equal(2, thingDef.Children.Count);
        Assert.Equal("Item_Test", thingDef.Children[0].InnerText);
        Assert.Equal("75", thingDef.Children[1].InnerText);
    }

    [Fact]
    public void RecoversFromIncompleteTagWhileTyping() {
        const string xml = """
                           <Defs>
                             <ThingDef>
                               <st
                             </ThingDef>
                           </Defs>
                           """;

        var doc = XmlParser.Parse(xml);

        Assert.NotNull(doc.Root);
        var def = Assert.Single(doc.Root!.Children);
        Assert.True(def.IsClosed);

        var incomplete = Assert.Single(def.Children);
        Assert.Equal("st", incomplete.Name);
        Assert.False(incomplete.IsOpenTagComplete);
        Assert.Single(doc.Errors);
    }

    [Fact]
    public void ReportsUnclosedTagWhenParentCloses() {
        const string xml = """
                           <Defs>
                             <ThingDef>
                               <label>Oops
                             </ThingDef>
                           </Defs>
                           """;

        var doc = XmlParser.Parse(xml);

        Assert.Contains(doc.Errors, e => e.Message.Contains("Unclosed tag '<label>'"));
        Assert.True(doc.Root!.Children[0].IsClosed);
    }
}