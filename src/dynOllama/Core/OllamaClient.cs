using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;

namespace dynOllama.Core
{
    /// <summary>Error with a message meant for the Dynamo user (shown as the node warning).</summary>
    internal sealed class OllamaException : Exception
    {
        public OllamaException(string message) : base(message) { }
    }

    /// <summary>Settings of one Ollama.Chat call.</summary>
    internal sealed class ChatSettings
    {
        public string Prompt = "";
        public string Model = "";
        public bool Memory = true;
        public string Host = OllamaClient.DefaultHost;
        public double Temperature = 0.7;
        public int Seed = -1;
        public double TimeoutSeconds = 300;
        public string SystemPrompt = "";
    }

    /// <summary>One entry of GET /api/tags.</summary>
    internal sealed record ModelInfo(string Name, string ParameterSize, double SizeBytes, string Digest);

    /// <summary>
    /// Synchronous calls to the Ollama REST API (https://github.com/ollama/ollama/blob/main/docs/api.md).
    /// </summary>
    internal static class OllamaClient
    {
        public const string DefaultHost = "http://localhost:11434";
        public const int MaxExchanges = 8;
        public const int ContextTokens = 8192;
        private const double ShowTimeoutSeconds = 30;

        // Requests go straight to Ollama, bypassing any company proxy configured in Windows.
        // Synchronous Send avoids sync-over-async deadlocks inside Dynamo's evaluation thread.
        private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        // Conversation memory and model capabilities live as long as Dynamo is open (static state of the library).
        private static readonly ConcurrentDictionary<string, List<JsonObject>> Conversations = new();
        private static readonly ConcurrentDictionary<string, List<string>> CapabilityCache = new();

        private static readonly Regex ThinkBlock = new(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

        public static string NormalizeHost(string host) =>
            (string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim()).TrimEnd('/');

        /// <summary>Names of the installed models in the order of /api/tags.</summary>
        public static List<string> ListModels(string host, double timeoutSeconds = 10) =>
            ListModelInfos(host, timeoutSeconds, sorted: false).Select(m => m.Name).ToList();

        /// <summary>The installed models with parameter size, size on disk and digest.</summary>
        public static List<ModelInfo> ListModelInfos(string host, double timeoutSeconds = 10, bool sorted = true)
        {
            JsonNode data = Send(NormalizeHost(host), "/api/tags", null, timeoutSeconds);
            var models = new List<ModelInfo>();
            foreach (JsonNode model in data?["models"] as JsonArray ?? new JsonArray())
            {
                models.Add(new ModelInfo(
                    StringOf(model?["name"]) ?? "",
                    StringOf(model?["details"]?["parameter_size"]) ?? "?",
                    model?["size"] is JsonValue size && size.TryGetValue(out double bytes) ? bytes : 0,
                    StringOf(model?["digest"]) ?? ""));
            }
            // ordinal, like sorted() on the names in the Python prototype
            return sorted ? models.OrderBy(m => m.Name, StringComparer.Ordinal).ToList() : models;
        }

        /// <summary>Version of the Ollama server (GET /api/version); empty when a very old Ollama does not report it.</summary>
        public static string Version(string host, double timeoutSeconds = 3)
        {
            try
            {
                return StringOf(Send(NormalizeHost(host), "/api/version", null, timeoutSeconds)?["version"]) ?? "";
            }
            catch (OllamaHttpException ex) when (ex.Status == 404)
            {
                return "";
            }
        }

        /// <summary>Models loaded into memory right now (GET /api/ps).</summary>
        public static List<string> LoadedModels(string host, double timeoutSeconds = 5)
        {
            JsonNode data = Send(NormalizeHost(host), "/api/ps", null, timeoutSeconds);
            var names = new List<string>();
            foreach (JsonNode model in data?["models"] as JsonArray ?? new JsonArray())
            {
                string name = StringOf(model?["name"]) ?? StringOf(model?["model"]);
                if (!string.IsNullOrEmpty(name))
                    names.Add(name);
            }
            return names;
        }

        /// <summary>
        /// Unloads a model from memory: POST /api/generate without a prompt and with keep_alive 0. Call it only for
        /// loaded models, because for any other model Ollama would load it first.
        /// </summary>
        public static void Unload(string host, string model, double timeoutSeconds = 60)
        {
            try
            {
                Send(NormalizeHost(host), "/api/generate", new JsonObject { ["model"] = model, ["keep_alive"] = 0 }, timeoutSeconds);
            }
            catch (OllamaHttpException ex) when (ex.Status == 404)
            {
                throw new OllamaException(NotInstalled(model));
            }
        }

        private static List<string> TryListModels(string host)
        {
            try
            {
                return ListModels(host);
            }
            catch (Exception)
            {
                return new List<string>();
            }
        }

        /// <summary>
        /// What the model can do, from POST /api/show, e.g. completion, vision, tools, thinking. Null when this
        /// Ollama version does not report capabilities (then nothing may be blocked). Cached for the Dynamo session.
        /// </summary>
        public static List<string> Capabilities(string host, string model, string digest = null)
        {
            host = NormalizeHost(host);
            string key = $"{host}|{model}|{digest}";
            if (CapabilityCache.TryGetValue(key, out List<string> cached))
                return cached;
            JsonNode data;
            try
            {
                data = Send(host, "/api/show", new JsonObject { ["model"] = model }, ShowTimeoutSeconds);
            }
            catch (OllamaHttpException ex) when (ex.Status == 404)
            {
                throw new OllamaException(NotInstalled(model));
            }
            List<string> capabilities = data?["capabilities"] is JsonArray list
                ? list.Select(StringOf).Where(c => c != null).ToList()
                : null;
            CapabilityCache[key] = capabilities;
            return capabilities;
        }

        /// <summary>Stops when the model is not installed or cannot see images.</summary>
        public static void RequireVision(string host, string model)
        {
            List<string> capabilities = Capabilities(host, model);
            if (capabilities != null && !capabilities.Contains("vision"))
                throw new OllamaException($"Model '{model}' cannot see images (it supports: {string.Join(", ", capabilities)}). Use e.g. qwen3.5:9b or gemma4:12b.");
        }

        /// <summary>
        /// One user message with images (base64 PNG) to POST /api/chat, stream off. format is a JSON schema
        /// for the answer or null. Returns message.content of the answer.
        /// </summary>
        public static string ChatWithImages(string host, string model, string prompt, IReadOnlyList<string> base64Images,
            JsonNode format, JsonObject options, bool think, double timeoutSeconds)
        {
            var images = new JsonArray();
            foreach (string image in base64Images)
                images.Add(image);
            var request = new JsonObject
            {
                ["model"] = model,
                // the images travel with the message as a list of base64 texts
                ["messages"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt,
                    ["images"] = images,
                }),
                ["stream"] = false,
                ["think"] = think,
            };
            if (format != null)
                request["format"] = format;
            request["options"] = options ?? new JsonObject { ["num_ctx"] = ContextTokens };
            JsonNode data;
            try
            {
                data = Send(NormalizeHost(host), "/api/chat", request, timeoutSeconds);
            }
            catch (OllamaHttpException ex) when (ex.Status == 404)
            {
                throw new OllamaException(NotInstalled(model));
            }
            return StringOf(data?["message"]?["content"]) ?? "";
        }

        /// <summary>Text chat with optional memory of the last exchanges (Ollama.Chat).</summary>
        public static string Chat(ChatSettings s)
        {
            string host = NormalizeHost(s.Host);
            string prompt = (s.Prompt ?? "").Trim();
            if (prompt.Length == 0)
                throw new OllamaException("The prompt is empty.");

            string model = (s.Model ?? "").Trim();
            if (model.Length == 0)
            {
                model = TryListModels(host).FirstOrDefault(m => !m.Contains("embed", StringComparison.OrdinalIgnoreCase));
                if (model == null)
                    throw new OllamaException($"No model found in Ollama at {host}. Check that Ollama is running and pull a model, for example: ollama pull qwen3.5:9b");
            }

            string key = $"{host}|{model}";
            if (!s.Memory)
                Conversations.TryRemove(key, out _);
            var history = s.Memory && Conversations.TryGetValue(key, out var stored) ? stored.ToList() : new List<JsonObject>();
            if (history.Count >= 2 && (string)history[^2]["content"] == prompt)
                history.RemoveRange(history.Count - 2, 2);   // same prompt again = new attempt, not a new turn

            var messages = new JsonArray();
            if (!string.IsNullOrWhiteSpace(s.SystemPrompt))
                messages.Add(Message("system", s.SystemPrompt));
            foreach (var m in history)
                messages.Add(m.DeepClone());
            messages.Add(Message("user", prompt));

            var options = new JsonObject { ["temperature"] = s.Temperature, ["num_ctx"] = ContextTokens };
            if (s.Seed >= 0)
                options["seed"] = s.Seed;
            var request = new JsonObject
            {
                ["model"] = model,
                ["messages"] = messages,
                ["stream"] = false,
                ["keep_alive"] = "10m",
                ["options"] = options,
            };

            JsonNode data;
            try
            {
                data = Send(host, "/api/chat", request, s.TimeoutSeconds);
            }
            catch (OllamaHttpException ex) when (ex.Status == 404)
            {
                string installed = string.Join(", ", TryListModels(host));
                throw new OllamaException($"{NotInstalled(model)}. Installed models: {(installed.Length > 0 ? installed : "none")}");
            }

            string answer = StringOf(data?["message"]?["content"]) ?? "";
            answer = ThinkBlock.Replace(answer, "").Trim();
            if (answer.Length == 0)
                throw new OllamaException($"Model '{model}' returned an empty answer. Try again or use another model.");

            if (s.Memory)
            {
                history.Add(Message("user", prompt));
                history.Add(Message("assistant", answer));
                Conversations[key] = history.Skip(Math.Max(0, history.Count - 2 * MaxExchanges)).ToList();
            }
            return answer;
        }

        public static void ForgetAll() => Conversations.Clear();

        private static string NotInstalled(string model) =>
            $"Model '{model}' is not installed. Download it in a terminal: ollama pull {model}";

        private static string StringOf(JsonNode node) =>
            node is JsonValue value && value.TryGetValue(out string text) ? text : null;

        private static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };

        private sealed class OllamaHttpException : Exception
        {
            public readonly int Status;
            public OllamaHttpException(int status, string message) : base(message) { Status = status; }
        }

        /// <summary>
        /// GET when body is null, otherwise POST with JSON. Maps connection errors, timeouts and HTTP errors to
        /// readable messages; a 404 is passed on as OllamaHttpException, because its message depends on the call.
        /// </summary>
        private static JsonNode Send(string host, string path, JsonNode body, double timeoutSeconds)
        {
            var timeout = TimeSpan.FromSeconds(timeoutSeconds > 0 ? timeoutSeconds : 300);
            using var cts = new CancellationTokenSource(timeout);
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, host + path);
            if (body != null)
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            try
            {
                using var response = Http.Send(request, cts.Token);
                using var stream = response.Content.ReadAsStream(cts.Token);
                string text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
                if (!response.IsSuccessStatusCode)
                {
                    string detail = text;
                    try
                    {
                        detail = StringOf(JsonNode.Parse(text)?["error"]) ?? text;
                    }
                    catch (JsonException)
                    {
                    }
                    throw new OllamaHttpException((int)response.StatusCode, $"Ollama returned error {(int)response.StatusCode}: {detail}");
                }
                return JsonNode.Parse(text);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                throw new OllamaException($"The model did not answer within {timeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture)} s. The first call loads the model into memory and takes longer. Increase the timeout or choose a smaller model.");
            }
            catch (HttpRequestException ex) when (ex.InnerException is SocketException || ex.StatusCode == null)
            {
                throw new OllamaException($"Cannot connect to Ollama at {host}. Start the Ollama app (or in a terminal: ollama serve) and check the address. Details: {ex.Message}");
            }
            catch (IOException ex)
            {
                throw new OllamaException($"The connection to Ollama was closed before the answer was complete: {ex.Message}");
            }
            catch (JsonException ex)
            {
                throw new OllamaException($"Ollama sent an answer that is not JSON: {ex.Message}");
            }
            catch (OllamaHttpException ex) when (ex.Status != 404)
            {
                throw new OllamaException(ex.Message);
            }
        }
    }
}
