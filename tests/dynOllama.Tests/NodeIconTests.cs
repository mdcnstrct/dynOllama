using System.Buffers.Binary;
using System.Reflection;
using System.Xml.Linq;

namespace dynOllama.Tests;

/// <summary>
/// Every node needs a Small (128 px) and a Large (384 px) icon in the .resx of its customization library, named
/// after the full name of the node method; otherwise Dynamo shows its default icon.
/// </summary>
public class NodeIconTests
{
    internal static readonly string Root = FindRoot();

    /// <summary>
    /// Full names of the Revit nodes. The Revit assembly needs Revit to load, so they are read from the source.
    /// </summary>
    internal static List<string> RevitNodes()
    {
        string source = File.ReadAllText(Path.Combine(Root, "src", "dynOllama.Revit", "Revit.cs"));
        return System.Text.RegularExpressions.Regex.Matches(source, @"public static (?!class)[\w<>, ]+ (\w+)\(")
            .Select(m => "dynOllama.Revit." + m.Groups[1].Value)
            .ToList();
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "dynOllama.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Repository root (dynOllama.slnx) not found above " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// Dynamo reads the icons from the resource "[library name without dots]Images" of [library].customization.dll.
    /// </summary>
    private static string ResourceName(string library) => library.Replace(".", "") + "Images";

    /// <summary>Resource name to PNG path, read from src/[library].Customization/[resource name].resx.</summary>
    private static Dictionary<string, string> Icons(string library)
    {
        string folder = Path.Combine(Root, "src", library + ".Customization");
        return XDocument.Load(Path.Combine(folder, ResourceName(library) + ".resx")).Root!
            .Elements("data")
            .ToDictionary(
                d => (string)d.Attribute("name")!,
                d => Path.Combine(folder, d.Element("value")!.Value.Split(';')[0].Replace('\\', Path.DirectorySeparatorChar)));
    }

    private static (int Width, int Height) PngSize(string path)
    {
        byte[] header = new byte[24];
        using (var file = File.OpenRead(path))
            file.ReadExactly(header);
        Assert.True(header.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), $"{path} is not a PNG file");
        return (BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)));
    }

    public static TheoryData<string> Libraries => new() { "dynOllama", "dynOllama.Revit" };

    [Fact]
    public void EveryCoreNodeHasBothIcons()
    {
        var icons = Icons("dynOllama");
        var nodes = typeof(Ollama).Assembly.GetExportedTypes()
            .Where(t => t.IsAbstract && t.IsSealed)   // static classes: their public methods are the nodes
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => !m.IsSpecialName)
            .Select(m => $"{m.DeclaringType!.FullName}.{m.Name}")
            .Distinct()
            .ToList();

        Assert.Equal(12, nodes.Count);
        var missing = nodes.SelectMany(n => new[] { n + ".Small", n + ".Large" }).Where(k => !icons.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, "No icon for: " + string.Join(", ", missing));
        var unused = icons.Keys.Where(k => !nodes.Contains(k[..k.LastIndexOf('.')])).ToList();
        Assert.True(unused.Count == 0, "Icons without a node: " + string.Join(", ", unused));
    }

    [Fact]
    public void RevitNodesHaveBothIcons()
    {
        var icons = Icons("dynOllama.Revit");
        var nodes = RevitNodes();

        Assert.Equal(2, nodes.Count);
        Assert.Equal(nodes.SelectMany(n => new[] { n + ".Large", n + ".Small" }).OrderBy(k => k), icons.Keys.OrderBy(k => k));
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public void ResourceHasTheNameDynamoLooksFor(string library)
    {
        string project = Path.Combine(Root, "src", library + ".Customization", library + ".Customization.csproj");
        var resource = XDocument.Load(project).Descendants("EmbeddedResource").Single();
        Assert.Equal(ResourceName(library) + ".resources", (string?)resource.Attribute("LogicalName"));
        Assert.Equal(library + ".customization", XDocument.Load(project).Descendants("AssemblyName").Single().Value);
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public void IconsArePngFilesOfTheRightSize(string library)
    {
        foreach (var (name, path) in Icons(library))
        {
            Assert.True(File.Exists(path), $"{name}: file {path} not found");
            int side = name.EndsWith(".Small") ? 128 : name.EndsWith(".Large") ? 384 : throw new Exception($"{name}: neither .Small nor .Large");
            Assert.Equal((side, side), PngSize(path));
        }
    }
}
