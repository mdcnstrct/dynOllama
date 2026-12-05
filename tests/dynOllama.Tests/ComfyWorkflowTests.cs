using System.Collections;
using System.Text.Json.Nodes;
using dynOllama.Core;

namespace dynOllama.Tests;

/// <summary>Stand-in for Dynamo's own Dictionary (DesignScript.Builtin.Dictionary): Keys and ValueAtKey only.</summary>
public sealed class DynamoDictionary
{
    private readonly Dictionary<string, object?> values;
    public DynamoDictionary(Dictionary<string, object?> values) => this.values = values;
    public IEnumerable<string> Keys => values.Keys;
    public object? ValueAtKey(string key) => values[key];
}

/// <summary>Reading workflows, building keys, resolving them and converting values. Mirrors the Python prototype checks.</summary>
public class ComfyWorkflowTests
{
    internal static string FixturePath => Path.Combine(AppContext.BaseDirectory, "fixtures", "qwen_image_2_1_edit_api.json");

    internal static JsonObject Qwen() => ComfyWorkflow.Load(FixturePath);

    private static List<string> Keys(JsonObject workflow, params string[] only) =>
        ComfyWorkflow.Parameters(workflow, only).Select(kv => kv.Key).ToList();

    private static string Fails(Action action) => Assert.Throws<ComfyException>(action).Message;

    [Fact]
    public void Parameters_KeepDottedInputNamesWhole()
    {
        List<string> keys = Keys(Qwen());
        Assert.Equal(47, keys.Count);
        Assert.Contains("Generate Text.sampling_mode.temperature", keys);
        Assert.Contains("Generate Text.sampling_mode.seed", keys);
        Assert.Contains("Save Image (Advanced).format.bit_depth", keys);
        Assert.Contains("Qwen Image 2.1 Cache.dtype", keys);
    }

    [Fact]
    public void Parameters_GiveRepeatedTitlesTheirIds()
    {
        List<string> keys = Keys(Qwen());
        Assert.Contains("Load Image [470].image", keys);
        Assert.Contains("Load Image [504].image", keys);
        Assert.Contains("Load CLIP [459:453].clip_name", keys);
        Assert.Contains("Load CLIP [459:477].clip_name", keys);
        Assert.Contains("If/Else Switch [459:484].on_false", keys);
        Assert.DoesNotContain("Load Image.image", keys);
    }

    [Fact]
    public void Parameters_LeaveOutLinksAndFollowTheIdOrder()
    {
        List<string> keys = Keys(Qwen());
        Assert.DoesNotContain(keys, k => k.EndsWith(".clip") || k.EndsWith(".model") || k.EndsWith(".images")
                                         || k.EndsWith(".image_a") || k.EndsWith(".images.image_1") || k.EndsWith(".upload"));
        Assert.Contains("Compare Images.compare_view", keys);   // a value, not a link
        Assert.Equal("Save Image (Advanced).filename_prefix", keys[0]);   // id 461 comes before 470 and 459:451
        Assert.Equal("Generate Text.mtp", keys[^1]);
    }

    [Fact]
    public void Parameters_FilterByTextInAnyCase()
    {
        Assert.Equal(new[] { "KSampler.seed", "Generate Text.sampling_mode.seed" }, Keys(Qwen(), "SEED"));
        Assert.Equal(new[] { "Load Image [470].image", "Load Image [504].image", "Load Image [505].image" }, Keys(Qwen(), " load image "));
        Assert.Empty(Keys(Qwen(), "zzz"));
    }

    [Fact]
    public void Titles_AreTidiedAndFallBackToTheNodeType()
    {
        var workflow = ComfyWorkflow.Load("""
            {"7": {"class_type": "PrimitiveStringMultiline", "inputs": {"value": "a"}, "_meta": {"title": "Text  (System Prompt) "}},
             "459:458": {"class_type": "KSampler", "inputs": {"seed": 5}}}
            """);
        Assert.Equal(new[] { "Text (System Prompt).value", "KSampler.seed" }, Keys(workflow));
        Assert.Equal(("7", "value"), ComfyWorkflow.Resolve(workflow, "Text  (System Prompt) .value"));
        Assert.Equal(("459:458", "seed"), ComfyWorkflow.Resolve(workflow, "KSampler.seed"));
    }

    [Theory]
    [InlineData("Generate Text.sampling_mode.temperature", "459:500", "sampling_mode.temperature")]
    [InlineData("Generate Text.sampling_mode", "459:500", "sampling_mode")]
    [InlineData("Qwen Image 2.1 Cache.dtype", "459:469", "dtype")]
    [InlineData("Save Image (Advanced).format.bit_depth", "461", "format.bit_depth")]
    [InlineData("459:500.prompt", "459:500", "prompt")]
    [InlineData("Load Image [504].image", "504", "image")]
    [InlineData("Load CLIP [459:477].clip_name", "459:477", "clip_name")]
    [InlineData(" KSampler.seed ", "459:458", "seed")]
    public void Resolve_FindsNodeAndInput(string key, string id, string field) =>
        Assert.Equal((id, field), ComfyWorkflow.Resolve(Qwen(), key));

    [Fact]
    public void Resolve_ExplainsWhatIsWrong()
    {
        JsonObject workflow = Qwen();
        string clash = Fails(() => ComfyWorkflow.Resolve(workflow, "Load Image.image"));
        Assert.Contains("fits nodes 470, 504, 505", clash);
        Assert.Contains("'Load Image [470]'", clash);

        string missing = Fails(() => ComfyWorkflow.Resolve(workflow, "Generate Text.sampling_mode.temp"));
        Assert.StartsWith("Node 'Generate Text' has no input 'sampling_mode.temp'", missing);
        Assert.Contains("sampling_mode.temperature", missing);

        Assert.StartsWith("Node 'Qwen Image 2.1 Cache' has no input 'mode'", Fails(() => ComfyWorkflow.Resolve(workflow, "Qwen Image 2.1 Cache.mode")));

        string unknown = Fails(() => ComfyWorkflow.Resolve(workflow, "Promt.text"));
        Assert.StartsWith("No node title at the start of 'Promt.text'", unknown);
        Assert.Contains("KSampler (459:458)", unknown);

        Assert.StartsWith("'seed' needs the form", Fails(() => ComfyWorkflow.Resolve(workflow, "seed")));
    }

    [Fact]
    public void ToJson_ReadsDynamoValuesIncludingNestedDictionaries()
    {
        var value = new Dictionary<string, object?>
        {
            ["text"] = "a",
            ["whole"] = 42L,
            ["number"] = 0.5,
            ["flag"] = true,
            ["nothing"] = null,
            ["list"] = new List<object?> { "", 1L },
            ["dynamo"] = new DynamoDictionary(new Dictionary<string, object?> { ["__value__"] = new ArrayList { "x", "y" } }),
        };
        Assert.Equal("""{"text":"a","whole":42,"number":0.5,"flag":true,"nothing":null,"list":["",1],"dynamo":{"__value__":["x","y"]}}""",
            ComfyWorkflow.ToJson(value, "k")!.ToJsonString());
    }

    [Fact]
    public void ToJson_RejectsValuesJsonCannotHold()
    {
        Assert.StartsWith("'KSampler.seed' holds a Object, which cannot be sent", Fails(() => ComfyWorkflow.ToJson(new object(), "KSampler.seed")));
        Assert.Contains("cannot be sent", Fails(() => ComfyWorkflow.ToJson(double.NaN, "KSampler.cfg")));
    }

    [Theory]
    [InlineData("5", "42.0", "42")]          // Dynamo sends a whole number as 42.0: back to an int
    [InlineData("5", "0.7", "0.7")]
    [InlineData("0.95", "1.0", "1")]         // a float stays a number
    [InlineData("false", "1", "true")]
    [InlineData("false", "\"False\"", "false")]
    [InlineData("\"euler\"", "7", "\"7\"")]
    [InlineData("""{"__value__": ["", ""]}""", """["a", "b"]""", """{"__value__":["a","b"]}""")]
    [InlineData("""{"__value__": ["", ""]}""", """{"__value__": ["c"]}""", """{"__value__":["c"]}""")]
    public void SameType_KeepsTheTypeOfTheWorkflow(string old, string value, string expected)
    {
        JsonNode? fromDynamo = ToDynamoLike(JsonNode.Parse(value));
        Assert.Equal(expected, ComfyWorkflow.SameType(JsonNode.Parse(old), fromDynamo)!.ToJsonString());
    }

    [Fact]
    public void ToDynamo_GivesLongDoubleBoolAndNestedValues()
    {
        Dictionary<string, object> values = ComfyWorkflow.Parameters(Qwen(), null)
            .ToDictionary(kv => kv.Key, kv => ComfyWorkflow.ToDynamo(kv.Value));
        Assert.Equal(780945182668196L, values["KSampler.seed"]);
        Assert.Equal(0.95, values["Generate Text.sampling_mode.top_p"]);
        Assert.Equal(false, values["If/Else Switch [459:484].switch"]);
        var compare = Assert.IsType<Dictionary<string, object>>(values["Compare Images.compare_view"]);
        Assert.Equal(new List<object> { "", "" }, compare["__value__"]);
    }

    [Fact]
    public void RoundTrip_UnchangedValuesGiveTheSavedWorkflow()
    {
        JsonObject saved = Qwen(), sent = Qwen();
        foreach (var (key, value) in ComfyWorkflow.Parameters(saved, null))
        {
            object dynamo = AsDynamoHandsItBack(ComfyWorkflow.ToDynamo(value));
            var (id, field) = ComfyWorkflow.Resolve(sent, key);
            var inputs = (JsonObject)sent[id]!["inputs"]!;
            inputs[field] = ComfyWorkflow.SameType(inputs[field], ComfyWorkflow.ToJson(dynamo, key));
        }
        Assert.True(JsonNode.DeepEquals(saved, sent));
    }

    [Fact]
    public void Load_ExplainsWrongInput()
    {
        Assert.Contains("regular workflow format", Fails(() => ComfyWorkflow.Load("""{"nodes": [], "links": []}""")));
        Assert.Contains("not a workflow in API format", Fails(() => ComfyWorkflow.Load("""{"1": {"inputs": {}}}""")));
        Assert.StartsWith("Workflow file not found", Fails(() => ComfyWorkflow.Load(Path.Combine(Path.GetTempPath(), "missing_api.json"))));
        Assert.StartsWith("The workflow is not valid JSON", Fails(() => ComfyWorkflow.Load("{broken")));
        Assert.StartsWith("No workflow", Fails(() => ComfyWorkflow.Load(null!)));
        Assert.Equal(20, ComfyWorkflow.Load(new FileInfo(FixturePath)).Count);
        Assert.Equal(20, ComfyWorkflow.Load(File.ReadAllText(FixturePath)).Count);
    }

    [Fact]
    public void ImageOf_SendsOnlyFullPathsOfImageFiles()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dynollama_{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        try
        {
            ImageUpload fromPath = ComfyWorkflow.ImageOf(path)!;
            Assert.StartsWith("dynamo_", fromPath.FileName);
            Assert.EndsWith(".png", fromPath.FileName);
            Assert.Equal(new byte[] { 1, 2, 3 }, fromPath.Data);
            Assert.Equal(new byte[] { 1, 2, 3 }, ComfyWorkflow.ImageOf(new FileInfo(path))!.Data);
        }
        finally
        {
            File.Delete(path);
        }
        Assert.Null(ComfyWorkflow.ImageOf("photo.png"));   // already in ComfyUI's input folder
        Assert.Null(ComfyWorkflow.ImageOf("a smug llama"));
        Assert.Null(ComfyWorkflow.ImageOf(42L));
        Assert.StartsWith("Image file not found", Fails(() => ComfyWorkflow.ImageOf(path)));
    }

    // What Dynamo hands back for a value it got from ComfyUI.Parameters: its own dictionary type for nested
    // dictionaries and plain lists.
    internal static object AsDynamoHandsItBack(object value) => value switch
    {
        Dictionary<string, object> d => new DynamoDictionary(d.ToDictionary(kv => kv.Key, kv => (object?)AsDynamoHandsItBack(kv.Value))),
        List<object> l => l.Select(AsDynamoHandsItBack).ToList(),
        _ => value,
    };

    // JSON text as the values Dynamo would send: whole numbers written with ".0" come as double
    private static JsonNode? ToDynamoLike(JsonNode? node)
    {
        if (node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && v.ToJsonString().Contains('.'))
            return JsonValue.Create(v.GetValue<double>());
        object? dynamo = ComfyWorkflow.ToDynamo(node);
        return ComfyWorkflow.ToJson(dynamo is null ? null : AsDynamoHandsItBack(dynamo), "k");
    }
}
