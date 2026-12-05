using System.Text.Json.Nodes;
using dynOllama.Core;

namespace dynOllama.Tests;

/// <summary>The whole run against a stand-in ComfyUI server: values in, uploads, queue, wait, images out.</summary>
public class ComfyClientTests
{
    static ComfyClientTests() => ComfyClient.PollInterval = TimeSpan.FromMilliseconds(20);

    private static string Fails(Action action) => Assert.Throws<ComfyException>(action).Message;

    private static List<KeyValuePair<string, object>> Values(params (string Key, object Value)[] values) =>
        values.Select(v => new KeyValuePair<string, object>(v.Key, v.Value)).ToList();

    [Fact]
    public void Run_SetsValuesUploadsImagesAndReturnsTheSavedImages()
    {
        using var server = new FakeComfyServer();
        var picture = new ImageUpload("dynamo_123456789abc.png", new byte[] { 137, 80, 78, 71 });
        List<byte[]> images = ComfyClient.Run(server.Host, ComfyWorkflowTests.Qwen(), Values(
            ("Generate Text.prompt", "make the wall white"),
            ("If/Else Switch [459:484].on_false", "make the wall white"),
            ("If/Else Switch [459:484].switch", true),
            ("Generate Text.sampling_mode.temperature", 0.7),
            ("KSampler.seed", 123.0),
            ("Load Image [504].image", picture),
            ("Compare Images.compare_view", new DynamoDictionary(new() { ["__value__"] = new List<object?> { "a", "b" } }))), 30);

        JsonObject sent = server.Prompts.Single();
        JsonNode generate = sent["459:500"]!["inputs"]!;
        Assert.Equal("make the wall white", (string?)generate["prompt"]);
        Assert.Equal(0.7, (double)generate["sampling_mode.temperature"]!);
        Assert.Equal("make the wall white", (string?)sent["459:484"]!["inputs"]!["on_false"]);
        Assert.True((bool)sent["459:484"]!["inputs"]!["switch"]!);
        Assert.Equal("123", sent["459:458"]!["inputs"]!["seed"]!.ToJsonString());   // an int again
        Assert.Equal("""{"__value__":["a","b"]}""", sent["472"]!["inputs"]!["compare_view"]!.ToJsonString());
        Assert.Equal("""["459:477",0]""", generate["clip"]!.ToJsonString());   // links stay links

        FakeComfyServer.Upload upload = server.Uploads.Single();
        Assert.Equal(picture.FileName, upload.FileName);
        Assert.Equal("image/png", upload.ContentType);
        Assert.Equal(picture.Data, upload.Data);
        Assert.Equal("input", upload.Fields["type"]);
        Assert.Equal(picture.FileName, (string?)sent["504"]!["inputs"]!["image"]);
        Assert.Equal("logo.webp", (string?)sent["470"]!["inputs"]!["image"]);

        // the two saved images, not the preview
        Assert.Equal(new[] { "/out 1.png/output", "qwen/out2.png/output" }, server.Views);
        Assert.Equal(new[] { FakeComfyServer.ImageBytes("out 1.png"), FakeComfyServer.ImageBytes("out2.png") }, images);
    }

    [Fact]
    public void Run_WithoutValuesSendsTheWorkflowAsSaved()
    {
        using var server = new FakeComfyServer();
        ComfyClient.Run(server.Host, ComfyWorkflowTests.Qwen(), null!, 30);
        Assert.True(JsonNode.DeepEquals(ComfyWorkflowTests.Qwen(), server.Prompts.Single()));
    }

    [Fact]
    public void Run_UploadsAnImageFileGivenByPath()
    {
        using var server = new FakeComfyServer();
        string path = Path.Combine(Path.GetTempPath(), $"dynollama_{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(path, new byte[] { 255, 216, 255 });
        try
        {
            ComfyClient.Run(server.Host, ComfyWorkflowTests.Qwen(), Values(("Load Image [504].image", path)), 30);
        }
        finally
        {
            File.Delete(path);
        }
        FakeComfyServer.Upload upload = server.Uploads.Single();
        Assert.Equal("image/jpeg", upload.ContentType);
        Assert.EndsWith(".jpg", upload.FileName);
        Assert.Equal(upload.FileName, (string?)server.Prompts.Single()["504"]!["inputs"]!["image"]);
    }

    [Fact]
    public void Run_ExplainsARefusedWorkflow()
    {
        using var server = new FakeComfyServer();
        JsonObject workflow = ComfyWorkflowTests.Qwen();
        workflow["5"] = JsonNode.Parse("""{"class_type": "BadNode", "inputs": {}}""");
        string message = Fails(() => ComfyClient.Run(server.Host, workflow, null!, 30));
        Assert.StartsWith("ComfyUI refused the workflow: Prompt outputs failed validation", message);
        Assert.Contains("node 459:451 (UNETLoader): Value not in list unet_name", message);
    }

    [Fact]
    public void Run_NamesTheNodeThatFailed()
    {
        using var server = new FakeComfyServer();
        JsonObject workflow = ComfyWorkflowTests.Qwen();
        workflow["459:999"] = JsonNode.Parse("""{"class_type": "FailNode", "inputs": {}}""");   // no title: its type
        Assert.Equal("ComfyUI stopped at node 459:999 (FailNode): CUDA out of memory",
            Fails(() => ComfyClient.Run(server.Host, workflow, null!, 30)));
    }

    [Fact]
    public void Run_ExplainsAWorkflowWithoutImages()
    {
        using var server = new FakeComfyServer();
        JsonObject workflow = ComfyWorkflowTests.Qwen();
        workflow["5"] = JsonNode.Parse("""{"class_type": "NoOutput", "inputs": {}}""");
        Assert.StartsWith("The workflow finished but returned no images", Fails(() => ComfyClient.Run(server.Host, workflow, null!, 30)));
    }

    [Fact]
    public void Run_StopsWaitingAfterTheTimeout()
    {
        using var server = new FakeComfyServer();
        JsonObject workflow = ComfyWorkflowTests.Qwen();
        workflow["5"] = JsonNode.Parse("""{"class_type": "Endless", "inputs": {}}""");
        Assert.StartsWith("ComfyUI did not finish within 1 s", Fails(() => ComfyClient.Run(server.Host, workflow, null!, 1)));
    }

    [Fact]
    public void Run_KeyErrorsStopBeforeAnythingIsSent()
    {
        using var server = new FakeComfyServer();
        Assert.StartsWith("Node 'KSampler' has no input 'sed'",
            Fails(() => ComfyClient.Run(server.Host, ComfyWorkflowTests.Qwen(), Values(("KSampler.sed", 1L)), 30)));
        Assert.Empty(server.Prompts);
    }

    [Fact]
    public void SystemStatsAndFree()
    {
        using var server = new FakeComfyServer();
        var (version, gpu, free) = ComfyClient.SystemStats(server.Host + "/");
        Assert.Equal("0.9.2", version);
        Assert.Contains("RTX 4070", gpu);
        Assert.Equal(10.7, free);
        ComfyClient.Free(server.Host);
        Assert.Equal(1, server.FreeCalls);
    }

    [Fact]
    public void ExplainsWhenComfyUIIsNotRunning()
    {
        Assert.StartsWith("Cannot connect to ComfyUI at http://127.0.0.1:9", Fails(() => ComfyClient.SystemStats("http://127.0.0.1:9")));
    }
}
