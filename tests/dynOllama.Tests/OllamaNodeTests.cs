using System.Text.Json.Nodes;
using dynOllama.Core;

namespace dynOllama.Tests;

/// <summary>The Ollama nodes against a stand-in Ollama server: requests, outputs, memory and messages.</summary>
[Collection(NodeTestCollection.Name)]
public class OllamaNodeTests
{
    /// <summary>A port nothing listens on.</summary>
    internal const string NoServer = "http://127.0.0.1:9";

    private static string Fails(Action action) => Assert.Throws<Exception>(action).Message;

    private static List<string> Strings(object value) => Assert.IsType<List<string>>(value);

    [Fact]
    public void Models_ListsTheNamesInServerOrder()
    {
        using var server = new FakeOllamaServer();
        Assert.Equal(new[] { "qwen3.5:9b", "llama3.2:latest", "gemma4:12b" }, Ollama.Models(server.Host));
    }

    [Fact]
    public void Models_WithoutOllamaSaysHowToStartIt()
    {
        string message = Fails(() => Ollama.Models(NoServer));
        Assert.StartsWith("Cannot connect to Ollama at " + NoServer, message);
        Assert.Contains("ollama serve", message);
    }

    [Fact]
    public void ModelDetails_SortsTheModelsAndReadsTheirCapabilities()
    {
        using var server = new FakeOllamaServer();
        Dictionary<string, object> details = Ollama.ModelDetails(host: server.Host + "/");

        Assert.Equal(new[] { "gemma4:12b", "llama3.2:latest", "qwen3.5:9b" }, Strings(details["names"]));
        Assert.Equal(new[] { "12B", "3.2B", "9.7B" }, Strings(details["parameters"]));
        Assert.Equal(new[] { 8.0, 2.0, 6.6 }, Assert.IsType<List<double>>(details["sizesGB"]));
        var capabilities = Assert.IsType<List<List<string>>>(details["capabilities"]);
        Assert.Equal(new[] { "completion", "vision", "tools", "thinking" }, capabilities[0]);
        Assert.Equal(new[] { "completion", "tools" }, capabilities[1]);
        Assert.Equal(new[] { true, false, true }, Assert.IsType<List<bool>>(details["canSeeImages"]));
    }

    [Fact]
    public void ModelDetails_WithoutModelsWarnsHowToGetOne()
    {
        using var server = new FakeOllamaServer { Tags = new() };
        using var warnings = new Warnings();
        Dictionary<string, object> details = Ollama.ModelDetails(host: server.Host);
        Assert.Empty(Strings(details["names"]));
        Assert.Contains(warnings.Messages, m => m.StartsWith("No models installed") && m.Contains("ollama pull qwen3.5:9b"));
    }

    [Fact]
    public void Status_ReportsVersionAndLoadedModels()
    {
        using var server = new FakeOllamaServer { Loaded = new() { "qwen3.5:9b" } };
        Dictionary<string, object> status = Ollama.Status(host: server.Host);
        Assert.True((bool)status["running"]);
        Assert.Equal("0.12.0", status["version"]);
        Assert.Equal(new[] { "qwen3.5:9b" }, Strings(status["loadedModels"]));
        Assert.Equal($"Ollama 0.12.0 is running at {server.Host}. Loaded: qwen3.5:9b.", status["message"]);
    }

    [Fact]
    public void Status_WorksWithAnOllamaThatHasNoVersionCall()
    {
        using var server = new FakeOllamaServer { Version = null };
        Dictionary<string, object> status = Ollama.Status(host: server.Host);
        Assert.True((bool)status["running"]);
        Assert.Equal("", status["version"]);
        Assert.Equal($"Ollama is running at {server.Host}. No model is loaded.", status["message"]);
    }

    [Fact]
    public void Status_NeverFailsWhenOllamaIsOff()
    {
        Dictionary<string, object> status = Ollama.Status(host: NoServer);
        Assert.False((bool)status["running"]);
        Assert.Equal("", status["version"]);
        Assert.Empty(Strings(status["loadedModels"]));
        Assert.StartsWith("Cannot connect to Ollama", (string)status["message"]);
    }

    [Fact]
    public void Unload_DoesNothingWhileRunIsFalse()
    {
        using var server = new FakeOllamaServer { Loaded = new() { "qwen3.5:9b" } };
        Assert.Empty(Ollama.Unload(model: "", run: false, host: server.Host));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void Unload_WithoutAModelUnloadsEveryLoadedModel()
    {
        using var server = new FakeOllamaServer { Loaded = new() { "qwen3.5:9b", "llama3.2:latest" } };
        List<string> unloaded = Ollama.Unload(after: new List<object> { "a", "b" }, run: true, host: server.Host);
        Assert.Equal(new[] { "qwen3.5:9b", "llama3.2:latest" }, unloaded);
        Assert.Equal(2, server.Count("/api/generate"));
        JsonObject request = server.Last("/api/generate");
        Assert.Equal(0, (int)request["keep_alive"]!);
        Assert.Null(request["prompt"]);
        Assert.Empty(server.Loaded);
    }

    [Fact]
    public void Unload_FindsAModelWithoutItsLatestTag()
    {
        using var server = new FakeOllamaServer { Loaded = new() { "qwen3.5:9b", "llama3.2:latest" } };
        Assert.Equal(new[] { "llama3.2:latest" }, Ollama.Unload(model: " LLAMA3.2 ", run: true, host: server.Host));
        Assert.Equal(new[] { "qwen3.5:9b" }, server.Loaded);
    }

    [Fact]
    public void Unload_NeverLoadsAModelJustToUnloadIt()
    {
        using var server = new FakeOllamaServer { Loaded = new() { "qwen3.5:9b" } };
        using var warnings = new Warnings();
        Assert.Empty(Ollama.Unload(model: "gemma4:12b", run: true, host: server.Host));
        Assert.Equal(0, server.Count("/api/generate"));
        Assert.Contains("Model 'gemma4:12b' is not loaded.", warnings.Messages);
    }

    [Fact]
    public void Chat_DoesNothingWhileRunIsFalse()
    {
        using var server = new FakeOllamaServer();
        Assert.Equal("", Ollama.Chat("Hello", host: server.Host));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void Chat_SendsThePromptWithItsSettings()
    {
        using var server = new FakeOllamaServer();
        string answer = Ollama.Chat("  How tall is a door?  ", "llama3.2:latest", run: true, memory: false, host: server.Host,
            temperature: 0.1, seed: 42, systemPrompt: "Answer in millimetres.");

        Assert.Equal("Answer to: How tall is a door?", answer);
        JsonObject request = server.Last("/api/chat");
        Assert.Equal("llama3.2:latest", (string?)request["model"]);
        Assert.False((bool)request["stream"]!);
        Assert.Equal("10m", (string?)request["keep_alive"]);
        Assert.Equal("""{"temperature":0.1,"num_ctx":8192,"seed":42}""", request["options"]!.ToJsonString());
        Assert.Equal("""[{"role":"system","content":"Answer in millimetres."},{"role":"user","content":"How tall is a door?"}]""",
            request["messages"]!.ToJsonString());
    }

    [Fact]
    public void Chat_WithoutSeedOrSystemPromptSendsNeither()
    {
        using var server = new FakeOllamaServer();
        Ollama.Chat("Hi", "llama3.2:latest", run: true, memory: false, host: server.Host);
        JsonObject request = server.Last("/api/chat");
        Assert.Null(request["options"]!["seed"]);
        Assert.Single(request["messages"]!.AsArray());
    }

    [Fact]
    public void Chat_WithoutAModelUsesTheFirstModelThatIsNotForEmbeddings()
    {
        using var server = new FakeOllamaServer
        {
            Tags = new() { FakeOllamaServer.Tag("nomic-embed-text:latest", 3e8, "137M"), FakeOllamaServer.Tag("llama3.1:8b", 5e9, "8B") },
        };
        Ollama.Chat("Hi", run: true, memory: false, host: server.Host);
        Assert.Equal("llama3.1:8b", (string?)server.Last("/api/chat")["model"]);
    }

    [Fact]
    public void Chat_RemembersTheConversationPerModel()
    {
        using var server = new FakeOllamaServer();
        string model = "llama3.1:8b";
        Ollama.Chat("one", model, run: true, memory: false, host: server.Host);   // starts a new conversation
        Ollama.Chat("one", model, run: true, host: server.Host);
        Ollama.Chat("two", model, run: true, host: server.Host);
        Assert.Equal(new[] { "one", "Answer to: one", "two" }, Contents(server.Last("/api/chat")));

        // the same prompt again is a new attempt at the last turn, not a new turn
        Ollama.Chat("two", model, run: true, host: server.Host);
        Assert.Equal(new[] { "one", "Answer to: one", "two" }, Contents(server.Last("/api/chat")));

        // memory off forgets the conversation
        Ollama.Chat("three", model, run: true, memory: false, host: server.Host);
        Assert.Equal(new[] { "three" }, Contents(server.Last("/api/chat")));
    }

    [Fact]
    public void Chat_KeepsTheLastEightExchanges()
    {
        using var server = new FakeOllamaServer();
        string model = "llama3.1:8b";
        Ollama.Chat("start", model, run: true, memory: false, host: server.Host);
        for (int i = 1; i <= 10; i++)
            Ollama.Chat("q" + i, model, run: true, host: server.Host);
        Ollama.Chat("last", model, run: true, host: server.Host);
        List<string> sent = Contents(server.Last("/api/chat"));
        Assert.Equal(2 * OllamaClient.MaxExchanges + 1, sent.Count);
        Assert.Equal("q3", sent[0]);
        Assert.Equal("last", sent[^1]);
    }

    [Fact]
    public void Chat_DropsTheThinkingOfTheModel()
    {
        using var server = new FakeOllamaServer { Answer = _ => "<think>\nlet me see\n</think>\n\n2100 mm" };
        Assert.Equal("2100 mm", Ollama.Chat("Door height?", "llama3.2:latest", run: true, memory: false, host: server.Host));
    }

    [Fact]
    public void Chat_Messages()
    {
        using var server = new FakeOllamaServer();
        Assert.Equal("The prompt is empty.", Fails(() => Ollama.Chat("  ", "llama3.2:latest", run: true, host: server.Host)));

        string missing = Fails(() => Ollama.Chat("Hi", "mistral:7b", run: true, host: server.Host));
        Assert.Equal("Model 'mistral:7b' is not installed. Download it in a terminal: ollama pull mistral:7b. "
            + "Installed models: qwen3.5:9b, llama3.2:latest, gemma4:12b", missing);

        server.Answer = _ => "<think>only thinking</think>";
        Assert.StartsWith("Model 'llama3.2:latest' returned an empty answer.",
            Fails(() => Ollama.Chat("Hi", "llama3.2:latest", run: true, memory: false, host: server.Host)));

        server.Tags = new();
        string none = Fails(() => Ollama.Chat("Hi", run: true, host: server.Host));
        Assert.StartsWith("No model found in Ollama at " + server.Host, none);
        Assert.EndsWith("ollama pull qwen3.5:9b", none);

        Assert.StartsWith("Cannot connect to Ollama", Fails(() => Ollama.Chat("Hi", "llama3.2:latest", run: true, host: NoServer)));
    }

    [Fact]
    public void Chat_StopsWaitingAfterTheTimeout()
    {
        using var server = new FakeOllamaServer { ChatDelay = TimeSpan.FromSeconds(3) };
        string message = Fails(() => Ollama.Chat("Hi", "llama3.2:latest", run: true, memory: false, host: server.Host, timeoutSeconds: 0.5));
        Assert.StartsWith("The model did not answer within 0.5 s.", message);
    }

    private static List<string> Contents(JsonObject request) =>
        request["messages"]!.AsArray().Select(m => (string)m!["content"]!).ToList();
}
