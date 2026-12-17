using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace dynOllama.Tests;

/// <summary>
/// A small stand-in for the Ollama server: /api/version, /api/tags, /api/ps, /api/show, /api/generate and
/// /api/chat. It keeps every request it gets. The answer of /api/chat comes from <see cref="Answer"/>; by default it
/// repeats the question, with the size of the image when there is one.
/// </summary>
internal sealed class FakeOllamaServer : IDisposable
{
    public static readonly string[] VisionModels = { "qwen3.5:9b", "gemma4:12b", "qwen-fractions", "repeats" };
    public static readonly string[] TextModels = { "llama3.2:latest", "llama3.1:8b" };

    private readonly HttpListener listener = new();

    public string Host { get; }

    /// <summary>The models of /api/tags.</summary>
    public List<JsonObject> Tags { get; set; } = new()
    {
        Tag("qwen3.5:9b", 6.6e9, "9.7B"),
        Tag("llama3.2:latest", 2.0e9, "3.2B"),
        Tag("gemma4:12b", 8.0e9, "12B"),
    };

    /// <summary>The models of /api/ps (loaded into memory).</summary>
    public List<string> Loaded { get; set; } = new();

    /// <summary>The version of /api/version; null answers 404 like a very old Ollama.</summary>
    public string? Version { get; set; } = "0.12.0";

    /// <summary>The content of the /api/chat answer for a request; null = the default echo.</summary>
    public Func<JsonObject, string>? Answer { get; set; }

    /// <summary>How long /api/chat waits before it answers.</summary>
    public TimeSpan ChatDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Every request as (path, JSON body or null).</summary>
    public List<(string Path, JsonObject? Body)> Requests { get; } = new();

    public FakeOllamaServer()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Host = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add(Host + "/");
        listener.Start();
        Task.Run(Serve);
    }

    public static JsonObject Tag(string name, double size, string parameters) => new()
    {
        ["name"] = name,
        ["size"] = size,
        ["digest"] = "sha256:" + name,
        ["details"] = new JsonObject { ["parameter_size"] = parameters },
    };

    /// <summary>The last request to a path.</summary>
    public JsonObject Last(string path)
    {
        lock (Requests)
            return Requests.Last(r => r.Path == path).Body!;
    }

    public int Count(string path)
    {
        lock (Requests)
            return Requests.Count(r => r.Path == path);
    }

    public void Dispose()
    {
        try
        {
            listener.Stop();
            listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;   // stopped
            }
            _ = Task.Run(() =>
            {
                try
                {
                    Handle(context);
                }
                catch (Exception ex)
                {
                    Reply(context, 500, new JsonObject { ["error"] = ex.ToString() });
                }
            });
        }
    }

    private void Handle(HttpListenerContext context)
    {
        string path = context.Request.Url!.AbsolutePath;
        string text = new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEnd();
        JsonObject? body = text.Length > 0 ? (JsonObject)JsonNode.Parse(text)! : null;
        lock (Requests)
            Requests.Add((path, body));
        string model = (string?)body?["model"] ?? "";

        switch (path)
        {
            case "/api/version":
                if (Version == null)
                    Reply(context, 404, new JsonObject { ["error"] = "404 page not found" });
                else
                    Reply(context, 200, new JsonObject { ["version"] = Version });
                return;
            case "/api/tags":
                Reply(context, 200, new JsonObject { ["models"] = new JsonArray(Tags.Select(t => (JsonNode)t.DeepClone()).ToArray()) });
                return;
            case "/api/ps":
                Reply(context, 200, new JsonObject
                {
                    ["models"] = new JsonArray(Loaded.Select(m => (JsonNode)new JsonObject { ["name"] = m, ["model"] = m }).ToArray()),
                });
                return;
            case "/api/show":
                if (VisionModels.Contains(model))
                    Reply(context, 200, Capabilities("completion", "vision", "tools", "thinking"));
                else if (TextModels.Contains(model))
                    Reply(context, 200, Capabilities("completion", "tools"));
                else
                    NotFound(context, model);
                return;
            case "/api/generate":
                if (Loaded.Remove(model))
                    Reply(context, 200, new JsonObject { ["model"] = model, ["done"] = true, ["done_reason"] = "unload" });
                else
                    NotFound(context, model);
                return;
            case "/api/chat":
                if (!VisionModels.Contains(model) && !TextModels.Contains(model))
                {
                    NotFound(context, model);
                    return;
                }
                Thread.Sleep(ChatDelay);
                string content = Answer?.Invoke(body!) ?? Echo(body!);
                Reply(context, 200, new JsonObject
                {
                    ["model"] = model,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content },
                    ["done"] = true,
                });
                return;
            default:
                Reply(context, 404, new JsonObject { ["error"] = "404 page not found" });
                return;
        }
    }

    private static string Echo(JsonObject body)
    {
        JsonNode message = body["messages"]!.AsArray()[^1]!;
        string question = (string)message["content"]!;
        if (message["images"] is JsonArray { Count: > 0 } images)
        {
            using var image = TestImages.Decode((string)images[0]!);
            return $"I see an image of {image.Width} x {image.Height} px. Question: {question}";
        }
        return "Answer to: " + question;
    }

    private static JsonObject Capabilities(params string[] names) =>
        new() { ["capabilities"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()) };

    private static void NotFound(HttpListenerContext context, string model) =>
        Reply(context, 404, new JsonObject { ["error"] = $"model '{model}' not found" });

    private static void Reply(HttpListenerContext context, int status, JsonObject answer)
    {
        byte[] data = Encoding.UTF8.GetBytes(answer.ToJsonString());
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = data.Length;
        context.Response.OutputStream.Write(data);
        context.Response.Close();
    }
}
