using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace dynOllama.Tests;

/// <summary>
/// A small stand-in for the ComfyUI server: /upload/image, /prompt, /history/{id}, /view, /free and /system_stats.
/// A node of type BadNode makes /prompt refuse the workflow, FailNode makes the run fail, NoOutput makes it finish
/// without images and Endless keeps it running.
/// </summary>
internal sealed class FakeComfyServer : IDisposable
{
    public const string PromptId = "abc";

    private readonly HttpListener listener = new();
    private int historyCalls;

    public string Host { get; }
    public List<JsonObject> Prompts { get; } = new();
    public List<Upload> Uploads { get; } = new();
    public List<string> Views { get; } = new();
    public int FreeCalls { get; private set; }

    public sealed record Upload(string FileName, string ContentType, byte[] Data, Dictionary<string, string> Fields);

    public FakeComfyServer()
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

    /// <summary>The bytes /view sends for an image file name.</summary>
    public static byte[] ImageBytes(string fileName) => Encoding.UTF8.GetBytes("image:" + fileName);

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
            try
            {
                Handle(context);
            }
            catch (Exception ex)
            {
                Reply(context, 500, ex.ToString(), "text/plain");
            }
        }
    }

    private void Handle(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        byte[] body;
        using (var memory = new MemoryStream())
        {
            request.InputStream.CopyTo(memory);
            body = memory.ToArray();
        }
        string path = request.Url!.AbsolutePath;

        if (request.HttpMethod == "POST" && path == "/upload/image")
        {
            Upload upload = ReadUpload(request.ContentType ?? "", body);
            lock (Uploads)
                Uploads.Add(upload);
            Reply(context, 200, new JsonObject { ["name"] = upload.FileName, ["subfolder"] = "", ["type"] = "input" }.ToJsonString());
            return;
        }
        if (request.HttpMethod == "POST" && path == "/prompt")
        {
            var prompt = (JsonObject)JsonNode.Parse(body)!["prompt"]!.DeepClone();
            lock (Prompts)
                Prompts.Add(prompt);
            historyCalls = 0;
            if (Has(prompt, "BadNode"))
            {
                Reply(context, 400, """
                    {"error": {"type": "prompt_outputs_failed_validation", "message": "Prompt outputs failed validation", "details": ""},
                     "node_errors": {"459:451": {"errors": [{"message": "Value not in list", "details": "unet_name: 'x.safetensors' not in []"}],
                                                 "class_type": "UNETLoader"}}}
                    """);
                return;
            }
            Reply(context, 200, """{"prompt_id": "ID", "number": 1, "node_errors": {}}""".Replace("ID", PromptId));
            return;
        }
        if (request.HttpMethod == "GET" && path == "/history/" + PromptId)
        {
            JsonObject prompt = Prompts[^1];
            if (++historyCalls < 2 || Has(prompt, "Endless"))
            {
                Reply(context, 200, "{}");   // still running
                return;
            }
            string? failing = prompt.FirstOrDefault(kv => (string?)kv.Value!["class_type"] == "FailNode").Key;
            if (failing != null)
            {
                Reply(context, 200, """
                    {"ID": {"outputs": {}, "status": {"status_str": "error", "completed": false, "messages": [
                        ["execution_start", {"prompt_id": "ID"}],
                        ["execution_error", {"node_id": "NODE", "node_type": "FailNode", "exception_message": "CUDA out of memory\n"}]]}}}
                    """.Replace("ID", PromptId).Replace("NODE", failing));
                return;
            }
            string outputs = Has(prompt, "NoOutput") ? "{}" : """
                {"12": {"images": [{"filename": "preview.png", "subfolder": "", "type": "temp"}]},
                 "9": {"images": [{"filename": "out 1.png", "subfolder": "", "type": "output"},
                                  {"filename": "out2.png", "subfolder": "qwen", "type": "output"}]}}
                """;
            Reply(context, 200, """{"ID": {"outputs": OUTPUTS, "status": {"status_str": "success", "completed": true, "messages": []}}}"""
                .Replace("ID", PromptId).Replace("OUTPUTS", outputs));
            return;
        }
        if (request.HttpMethod == "GET" && path == "/view")
        {
            string file = request.QueryString["filename"] ?? "";
            lock (Views)
                Views.Add($"{request.QueryString["subfolder"]}/{file}/{request.QueryString["type"]}");
            Reply(context, 200, ImageBytes(file), "image/png");
            return;
        }
        if (request.HttpMethod == "POST" && path == "/free")
        {
            FreeCalls++;
            Reply(context, 200, Array.Empty<byte>(), "text/plain");
            return;
        }
        if (request.HttpMethod == "GET" && path == "/system_stats")
        {
            Reply(context, 200, """
                {"system": {"os": "nt", "comfyui_version": "0.9.2", "python_version": "3.12.10"},
                 "devices": [{"name": "cuda:0 NVIDIA GeForce RTX 4070 : cudaMallocAsync", "type": "cuda", "index": 0,
                              "vram_total": 12878086144, "vram_free": 10737418240}]}
                """);
            return;
        }
        Reply(context, 404, """{"error": "not found"}""");
    }

    private static bool Has(JsonObject prompt, string classType) =>
        prompt.Any(kv => (string?)kv.Value!["class_type"] == classType);

    private static void Reply(HttpListenerContext context, int status, string text, string contentType = "application/json") =>
        Reply(context, status, Encoding.UTF8.GetBytes(text), contentType);

    private static void Reply(HttpListenerContext context, int status, byte[] data, string contentType)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = data.Length;
        context.Response.OutputStream.Write(data);
        context.Response.Close();
    }

    /// <summary>The file part and the plain fields of a multipart/form-data body.</summary>
    private static Upload ReadUpload(string contentType, byte[] body)
    {
        Assert.StartsWith("multipart/form-data", contentType);
        string boundary = contentType.Split("boundary=")[1].Trim('"');
        byte[] separator = Encoding.ASCII.GetBytes("--" + boundary);
        var fields = new Dictionary<string, string>();
        string fileName = "", fileType = "";
        byte[] fileData = Array.Empty<byte>();
        foreach (byte[] part in Split(body, separator))
        {
            int headerEnd = IndexOf(part, Encoding.ASCII.GetBytes("\r\n\r\n"), 0);
            if (headerEnd < 0)
                continue;
            string headers = Encoding.UTF8.GetString(part, 0, headerEnd);
            byte[] content = part[(headerEnd + 4)..^2];   // without the line break before the next separator
            string name = Parameter(headers, "name");
            string file = Parameter(headers, "filename");
            if (file.Length > 0)
            {
                fileName = file;
                fileData = content;
                fileType = headers.Split("\r\n").FirstOrDefault(h => h.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))?
                    .Split(':', 2)[1].Trim() ?? "";
                Assert.Equal("image", name);
            }
            else
            {
                fields[name] = Encoding.UTF8.GetString(content);
            }
        }
        return new Upload(fileName, fileType, fileData, fields);
    }

    // a parameter of the Content-Disposition header, e.g. name or filename
    private static string Parameter(string headers, string name)
    {
        string disposition = headers.Split("\r\n")
            .FirstOrDefault(h => h.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase)) ?? "";
        foreach (string piece in disposition.Split(';'))
        {
            string[] pair = piece.Trim().Split('=', 2);
            if (pair.Length == 2 && pair[0].Equals(name, StringComparison.OrdinalIgnoreCase))
                return pair[1].Trim('"');
        }
        return "";
    }

    private static List<byte[]> Split(byte[] data, byte[] separator)
    {
        var parts = new List<byte[]>();
        int start = IndexOf(data, separator, 0);
        while (start >= 0)
        {
            int from = start + separator.Length;
            int next = IndexOf(data, separator, from);
            if (next < 0)
                break;
            parts.Add(data[from..next]);
            start = next;
        }
        return parts;
    }

    private static int IndexOf(byte[] data, byte[] pattern, int from)
    {
        for (int i = from; i <= data.Length - pattern.Length; i++)
        {
            int j = 0;
            while (j < pattern.Length && data[i + j] == pattern[j])
                j++;
            if (j == pattern.Length)
                return i;
        }
        return -1;
    }
}
