using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml.XPath;

namespace dynOllama.Tests;

/// <summary>
/// The Dynamo library shows every node class directly under dynOllama (Ollama, Vision, ComfyUI, Revit). That rests on
/// the namespace of the node classes, the [library]_DynamoCustomization.xml files and, for graphs saved with the
/// earlier Revit node names, dynOllama.Revit.Migrations.xml.
/// </summary>
public class LibraryLayoutTests
{
    private static string Customization(string library, string file) =>
        Path.Combine(NodeIconTests.Root, "src", library + ".Customization", file);

    public static TheoryData<string> Libraries => new() { "dynOllama", "dynOllama.Revit" };

    [Theory]
    [MemberData(nameof(Libraries))]
    public void NamespaceDynOllamaIsFiledUnderDynOllama(string library)
    {
        var doc = XDocument.Load(Customization(library, library + "_DynamoCustomization.xml"));
        // the query Dynamo uses in LibraryCustomization.GetNamespaceCategory
        Assert.Equal("dynOllama", (string)doc.XPathEvaluate("string(/doc/namespaces/namespace[@name='dynOllama']/category)"));
        Assert.Equal(library, (string)doc.XPathEvaluate("string(/doc/assembly/name)"));
    }

    [Fact]
    public void NodeClassesAreInNamespaceDynOllama()
    {
        var coreClasses = typeof(Ollama).Assembly.GetExportedTypes().Where(t => t.IsAbstract && t.IsSealed).ToList();
        Assert.All(coreClasses, t => Assert.Equal("dynOllama", t.Namespace));
        Assert.Equal(new[] { "ComfyUI", "Ollama", "Vision" }, coreClasses.Select(t => t.Name).OrderBy(n => n));

        string revit = File.ReadAllText(Path.Combine(NodeIconTests.Root, "src", "dynOllama.Revit", "Revit.cs"));
        Assert.Matches(new Regex(@"^namespace dynOllama\s*$", RegexOptions.Multiline), revit);
        Assert.Matches(new Regex(@"public static class Revit\b"), revit);
    }

    [Fact]
    public void OldRevitNodeNamesAreMigrated()
    {
        var migrations = XDocument.Load(Customization("dynOllama.Revit", "dynOllama.Revit.Migrations.xml")).Root!;
        Assert.Equal("migrations", migrations.Name.LocalName);
        // Dynamo rejects the whole file when the root holds anything but priorNameHint elements, comments included
        Assert.All(migrations.Nodes(), n => Assert.Equal("priorNameHint", Assert.IsType<XElement>(n).Name.LocalName));

        var hints = migrations.Elements("priorNameHint")
            .ToDictionary(h => h.Element("oldName")!.Value, h => h.Element("newName")!.Value);
        var nodes = NodeIconTests.RevitNodes();
        Assert.Equal(nodes.Count, hints.Count);
        foreach (string node in nodes)
        {
            string method = node[(node.LastIndexOf('.') + 1)..];
            Assert.Equal(node, hints["dynOllama.Revit.RevitView." + method]);
        }
    }
}
