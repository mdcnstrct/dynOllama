using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace dynOllama.Core
{
    /// <summary>
    /// Synchronous calls to the local ComfyUI server (https://docs.comfy.org/development/comfyui-server/comms_routes):
    /// POST /upload/image, POST /prompt, GET /history/{id}, GET /view, GET /system_stats and POST /free.
    /// Images go in and out as bytes; turning them into Bitmaps is left to the nodes.
    /// </summary>
    internal static class ComfyClient
    {
        public const string DefaultHost = "http://127.0.0.1:8188";

        // Requests go straight to ComfyUI, bypassing any company proxy configured in Windows.
        // Synchronous Send avoids sync-over-async deadlocks inside Dynamo's evaluation thread.
        private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        /// <summary>How often the history is asked whether the run has finished.</summary>
        internal static TimeSpan PollInterval = TimeSpan.FromSeconds(1);

        public static string NormalizeHost(string host) =>
            (string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim()).TrimEnd('/');

        /// <summary>
        /// Sets the parameters ("node title.input" and value) in the workflow, sends the images among them to
        /// ComfyUI's input folder, queues the workflow and waits until it has finished. Returns the bytes of the
        /// images from the Save Image nodes, or of the preview images when the workflow saves none.
        /// </summary>
        public static List<byte[]> Run(string host, JsonObject workflow, IEnumerable<KeyValuePair<string, object>> parameters,
            double timeoutSeconds)
        {
            host = NormalizeHost(host);
            foreach (var (key, value) in parameters ?? Enumerable.Empty<KeyValuePair<string, object>>())
            {
                var (id, field) = ComfyWorkflow.Resolve(workflow, key);
                var inputs = (JsonObject)((JsonObject)workflow[id])["inputs"];
                ImageUpload image = ComfyWorkflow.ImageOf(value);
                inputs[field] = image != null
                    ? JsonValue.Create(Upload(host, image))
                    : ComfyWorkflow.SameType(inputs[field], ComfyWorkflow.ToJson(value, key));
            }

            var body = new JsonObject { ["prompt"] = workflow.DeepClone(), ["client_id"] = Guid.NewGuid().ToString("N") };
            string promptId = ComfyWorkflow.StringOf(SendJson(host, HttpMethod.Post, "/prompt", body, 60)?["prompt_id"])
                              ?? throw new ComfyException("ComfyUI accepted the workflow but returned no prompt id.");
            JsonObject outputs = WaitFor(host, promptId, workflow, timeoutSeconds);

            // Save Image gives type "output", Preview Image gives "temp"
            var found = new Dictionary<string, List<JsonObject>> { ["output"] = new(), ["temp"] = new() };
            foreach (var (_, output) in outputs.OrderBy(kv => kv.Key.Length).ThenBy(kv => kv.Key, StringComparer.Ordinal))
            {
                foreach (JsonNode item in (output as JsonObject)?["images"] as JsonArray ?? new JsonArray())
                {
                    if (item is not JsonObject picture)
                        continue;
                    string type = ComfyWorkflow.StringOf(picture["type"]) ?? "output";
                    if (!found.ContainsKey(type))
                        found[type] = new List<JsonObject>();
                    found[type].Add(picture);
                }
            }
            List<JsonObject> items = found["output"].Count > 0 ? found["output"] : found["temp"];
            if (items.Count == 0)
                throw new ComfyException("The workflow finished but returned no images. Does it end with a Save Image node?");
            return items.Select(picture => Send(host, HttpMethod.Get, "/view?" + Query(picture), null, 60)).ToList();
        }

        /// <summary>Version of ComfyUI, name of the first graphics card and its free memory in GB (GET /system_stats).</summary>
        public static (string Version, string Gpu, double VramFreeGB) SystemStats(string host, double timeoutSeconds = 5)
        {
            JsonNode data = SendJson(NormalizeHost(host), HttpMethod.Get, "/system_stats", null, timeoutSeconds);
            string version = ComfyWorkflow.StringOf((data?["system"] as JsonObject)?["comfyui_version"]) ?? "";
            var device = (data?["devices"] as JsonArray)?.FirstOrDefault() as JsonObject;
            string gpu = ComfyWorkflow.StringOf(device?["name"]) ?? "";
            double free = device?["vram_free"] is JsonValue bytes && bytes.TryGetValue(out double b) ? Math.Round(b / 1e9, 1) : 0;
            return (version, gpu, free);
        }

        /// <summary>Unloads the models and frees the memory ComfyUI keeps (POST /free; the answer is empty).</summary>
        public static void Free(string host, double timeoutSeconds = 30)
        {
            var body = new JsonObject { ["unload_models"] = true, ["free_memory"] = true };
            Send(NormalizeHost(host), HttpMethod.Post, "/free", Json(body), timeoutSeconds);
        }

        /// <summary>Puts the image into ComfyUI's input folder and returns the name a Load Image node needs.</summary>
        private static string Upload(string host, ImageUpload image)
        {
            using var form = new MultipartFormDataContent("----dynOllama" + Guid.NewGuid().ToString("N"));
            form.Add(Field("type", "input"));
            form.Add(Field("overwrite", "true"));
            var file = new ByteArrayContent(image.Data);
            file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = "\"image\"",
                FileName = "\"" + image.FileName + "\"",
            };
            file.Headers.ContentType = new MediaTypeHeaderValue(MimeType(image.FileName));
            form.Add(file);
            JsonNode answer = Parse(Send(host, HttpMethod.Post, "/upload/image", form, 120));
            string name = ComfyWorkflow.StringOf(answer?["name"])
                          ?? throw new ComfyException("ComfyUI did not say under which name it saved the uploaded image.");
            string subfolder = ComfyWorkflow.StringOf(answer?["subfolder"]) ?? "";
            return subfolder.Length > 0 ? subfolder + "/" + name : name;
        }

        /// <summary>Polls the history until the run has finished; returns its outputs.</summary>
        private static JsonObject WaitFor(string host, string promptId, JsonObject workflow, double timeoutSeconds)
        {
            double seconds = timeoutSeconds > 0 ? timeoutSeconds : 600;
            DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                if (SendJson(host, HttpMethod.Get, "/history/" + Uri.EscapeDataString(promptId), null, 30)?[promptId] is JsonObject entry)
                {
                    var status = entry["status"] as JsonObject;
                    if (ComfyWorkflow.StringOf(status?["status_str"]) == "error")
                        throw new ComfyException(RunError(status, workflow));
                    return entry["outputs"] as JsonObject ?? new JsonObject();
                }
                Thread.Sleep(PollInterval);
            }
            throw new ComfyException($"ComfyUI did not finish within {seconds.ToString("0", CultureInfo.InvariantCulture)} s. "
                                     + "The run may still be going: check the ComfyUI window, or raise timeoutSeconds.");
        }

        private static string RunError(JsonObject status, JsonObject workflow)
        {
            foreach (JsonNode message in status["messages"] as JsonArray ?? new JsonArray())
            {
                if (message is not JsonArray pair || pair.Count < 2)
                    continue;
                string kind = ComfyWorkflow.StringOf(pair[0]);
                if (kind == "execution_error")
                {
                    var data = pair[1] as JsonObject;
                    string id = Text(data?["node_id"]) ?? "?";
                    string name = workflow[id] is JsonObject node
                        ? ComfyWorkflow.Title(node)
                        : ComfyWorkflow.StringOf(data?["node_type"]) ?? "?";
                    string why = (ComfyWorkflow.StringOf(data?["exception_message"]) ?? "").Trim();
                    return $"ComfyUI stopped at node {id} ({name}): {why}";
                }
                if (kind == "execution_interrupted")
                    return "The run was interrupted in ComfyUI.";
            }
            return "ComfyUI reported an error without details. Check its console window.";
        }

        /// <summary>Readable text for an error answer, e.g. a workflow that ComfyUI refused to queue.</summary>
        private static string Rejected(int code, string text)
        {
            JsonNode answer;
            try
            {
                answer = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                answer = null;
            }
            if (answer is not JsonObject obj)
                return $"ComfyUI returned error {code}: {(text.Length > 300 ? text.Substring(0, 300) : text)}";
            var parts = new List<string>();
            if (obj["error"] is JsonObject error)
                parts.Add($"{ComfyWorkflow.StringOf(error["message"])} {ComfyWorkflow.StringOf(error["details"])}".Trim());
            else if (obj["error"] != null)
                parts.Add(Text(obj["error"]));
            foreach (var (id, node) in obj["node_errors"] as JsonObject ?? new JsonObject())
            {
                string type = ComfyWorkflow.StringOf((node as JsonObject)?["class_type"]) ?? "?";
                foreach (JsonNode e in (node as JsonObject)?["errors"] as JsonArray ?? new JsonArray())
                    parts.Add($"node {id} ({type}): {ComfyWorkflow.StringOf(e?["message"])} {ComfyWorkflow.StringOf(e?["details"])}".Trim());
            }
            parts.RemoveAll(string.IsNullOrWhiteSpace);
            return "ComfyUI refused the workflow: " + (parts.Count > 0 ? string.Join("; ", parts) : $"error {code}");
        }

        private static JsonNode SendJson(string host, HttpMethod method, string path, JsonNode body, double timeoutSeconds) =>
            Parse(Send(host, method, path, body == null ? null : Json(body), timeoutSeconds));

        /// <summary>One request; maps connection errors, timeouts and error answers to readable messages.</summary>
        private static byte[] Send(string host, HttpMethod method, string path, HttpContent content, double timeoutSeconds)
        {
            var timeout = TimeSpan.FromSeconds(timeoutSeconds > 0 ? timeoutSeconds : 30);
            using var cts = new CancellationTokenSource(timeout);
            using var request = new HttpRequestMessage(method, host + path) { Content = content };
            try
            {
                using HttpResponseMessage response = Http.Send(request, cts.Token);
                using Stream stream = response.Content.ReadAsStream(cts.Token);
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                byte[] data = memory.ToArray();
                if (!response.IsSuccessStatusCode)
                    throw new ComfyException(Rejected((int)response.StatusCode, Encoding.UTF8.GetString(data)));
                return data;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new ComfyException($"ComfyUI did not answer within {timeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} s.");
            }
            catch (HttpRequestException ex)
            {
                throw new ComfyException($"Cannot connect to ComfyUI at {host} ({ex.Message}). Is ComfyUI running? Check the address and port.");
            }
            catch (IOException ex)
            {
                throw new ComfyException($"The connection to ComfyUI was closed before the answer was complete: {ex.Message}");
            }
        }

        private static JsonNode Parse(byte[] data)
        {
            try
            {
                return JsonNode.Parse(data);
            }
            catch (JsonException ex)
            {
                throw new ComfyException($"ComfyUI sent an answer that is not JSON: {ex.Message}");
            }
        }

        private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

        private static StringContent Field(string name, string value)
        {
            var field = new StringContent(value);
            field.Headers.ContentType = null;   // a plain form field, the way a browser sends it
            field.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"" + name + "\"" };
            return field;
        }

        private static string Query(JsonObject picture) => string.Join("&",
            new[] { "filename", "subfolder", "type" }.Select(name =>
                name + "=" + Uri.EscapeDataString(ComfyWorkflow.StringOf(picture[name]) ?? (name == "type" ? "output" : ""))));

        private static string MimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            ".tif" or ".tiff" => "image/tiff",
            _ => "application/octet-stream",
        };

        // A node id or a message can come as text or as a number
        private static string Text(JsonNode node) =>
            node == null ? null : ComfyWorkflow.StringOf(node) ?? node.ToJsonString();
    }
}
