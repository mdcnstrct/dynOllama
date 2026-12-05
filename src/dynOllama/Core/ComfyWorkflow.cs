using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace dynOllama.Core
{
    /// <summary>Error with a message meant for the Dynamo user (shown as the node warning).</summary>
    internal sealed class ComfyException : Exception
    {
        public ComfyException(string message) : base(message) { }
    }

    /// <summary>An image to put into ComfyUI's input folder before the run.</summary>
    internal sealed record ImageUpload(string FileName, byte[] Data);

    /// <summary>
    /// A ComfyUI workflow in API format (ComfyUI: Workflow > Export (API)): node id -> class_type, inputs and
    /// _meta.title. Parameters are addressed as "node title.input". Titles and input names can contain dots
    /// themselves ("Qwen Image 2.1 Cache.dtype", "Generate Text.sampling_mode.temperature"), nodes inside a
    /// subgraph have ids such as "459:500", and nodes with the same title are told apart as "title [id]".
    /// Pure data handling: no HTTP and no System.Drawing, so all of it runs in the tests.
    /// </summary>
    internal static class ComfyWorkflow
    {
        /// <summary>Inputs that exist only for the ComfyUI interface, e.g. the upload button of Load Image.</summary>
        private static readonly HashSet<string> InterfaceOnly = new() { "upload" };

        private static readonly string[] ImageFiles = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff" };

        private static readonly Regex TitleWithId = new(@"^(.*) \[([^\]]+)\]$");

        /// <summary>Workflow in API format from a path, a File.FromPath file or the JSON text itself.</summary>
        public static JsonObject Load(object value)
        {
            if (value == null)
                throw new ComfyException("No workflow. Connect the path of a workflow saved in ComfyUI with Workflow > Export (API).");
            if (value is FileSystemInfo file)
                value = file.FullName;
            string text = (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Trim();
            if (!text.StartsWith("{", StringComparison.Ordinal))
            {
                string path = text.Trim('"');
                if (!File.Exists(path))
                    throw new ComfyException($"Workflow file not found: {path}");
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            JsonNode parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ComfyException($"The workflow is not valid JSON: {ex.Message}");
            }
            if (parsed is JsonObject regular && regular.ContainsKey("nodes") && regular.ContainsKey("links"))
                throw new ComfyException("This is the regular workflow format. In ComfyUI use Workflow > Export (API) and connect that file.");
            if (parsed is not JsonObject workflow || workflow.Count == 0
                || workflow.Any(kv => kv.Value is not JsonObject node || StringOf(node["class_type"]) == null))
                throw new ComfyException("This is not a workflow in API format. In ComfyUI use Workflow > Export (API) and connect that file.");
            return workflow;
        }

        /// <summary>Title as ComfyUI shows it (the node type when the node has none), with spaces tidied.</summary>
        public static string Title(JsonObject node)
        {
            string title = StringOf((node["_meta"] as JsonObject)?["title"]);
            if (string.IsNullOrWhiteSpace(title))
                title = StringOf(node["class_type"]) ?? "";
            return Tidy(title);
        }

        /// <summary>Nodes in the order of their ids: "3" before "10", "505" before "459:500".</summary>
        public static List<KeyValuePair<string, JsonObject>> InOrder(JsonObject workflow) => workflow
            .Where(kv => kv.Value is JsonObject)
            .Select(kv => new KeyValuePair<string, JsonObject>(kv.Key, (JsonObject)kv.Value))
            .OrderBy(kv => kv.Key.Length)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();

        /// <summary>"Title (id), Title (id), ..." for messages.</summary>
        public static string Titles(JsonObject workflow) =>
            string.Join(", ", InOrder(workflow).Select(kv => $"{Title(kv.Value)} ({kv.Key})"));

        /// <summary>A connection to another node: [node id, output index].</summary>
        public static bool IsLink(JsonNode value) =>
            value is JsonArray pair && pair.Count == 2
            && pair[0] is JsonValue id && id.GetValueKind() == JsonValueKind.String
            && pair[1] is JsonValue index && IsWholeNumber(index);

        /// <summary>
        /// Every input that holds a value, as "node title.input" with its value from the workflow, in workflow
        /// order. Links between nodes and inputs of the ComfyUI interface are left out. Nodes with the same title
        /// get their id: "Load Image [504].image". only keeps the keys that contain one of its texts (case does
        /// not matter); empty keeps all.
        /// </summary>
        public static List<KeyValuePair<string, JsonNode>> Parameters(JsonObject workflow, IEnumerable<string> only)
        {
            List<KeyValuePair<string, JsonObject>> nodes = InOrder(workflow);
            var counts = new Dictionary<string, int>();
            foreach (var (_, node) in nodes)
                counts[Title(node)] = counts.GetValueOrDefault(Title(node)) + 1;
            List<string> filters = (only ?? Enumerable.Empty<string>())
                .Select(o => (o ?? "").Trim().ToLowerInvariant())
                .Where(o => o.Length > 0)
                .ToList();

            var found = new List<KeyValuePair<string, JsonNode>>();
            foreach (var (id, node) in nodes)
            {
                string title = Title(node);
                string name = counts[title] == 1 ? title : $"{title} [{id}]";
                foreach (var (field, value) in node["inputs"] as JsonObject ?? new JsonObject())
                {
                    if (InterfaceOnly.Contains(field) || IsLink(value))
                        continue;
                    string key = $"{name}.{field}";
                    if (filters.Count > 0 && !filters.Any(f => key.ToLowerInvariant().Contains(f)))
                        continue;
                    found.Add(new KeyValuePair<string, JsonNode>(key, value));
                }
            }
            return found;
        }

        /// <summary>
        /// Node id and input name for the key "node title.input". Titles and input names can contain dots, so each
        /// dot is tried in turn until the part before it names exactly one node and the part after it is one of
        /// that node's inputs. A node id works instead of the title ("6.text", "459:500.prompt"), and so does
        /// "title [id]".
        /// </summary>
        public static (string Id, string Field) Resolve(JsonObject workflow, string key)
        {
            key = (key ?? "").Trim();
            string missingName = null, missingField = null, missingId = null, clashName = null;
            List<string> clashIds = null;
            for (int i = 0; i < key.Length; i++)
            {
                if (key[i] != '.')
                    continue;
                string name = key.Substring(0, i), field = key.Substring(i + 1);
                List<string> ids = NodeIds(workflow, name);
                if (ids.Count == 1)
                {
                    if (Inputs(workflow, ids[0]).ContainsKey(field))
                        return (ids[0], field);
                    if (missingName == null)
                        (missingName, missingField, missingId) = (name, field, ids[0]);
                }
                else if (ids.Count > 1 && clashName == null)
                {
                    (clashName, clashIds) = (name, ids);
                }
            }
            if (missingName != null)
                throw new ComfyException($"Node '{missingName}' has no input '{missingField}'. Its inputs: "
                                         + string.Join(", ", Inputs(workflow, missingId).Select(kv => kv.Key)));
            if (clashName != null)
                throw new ComfyException($"The title '{clashName}' fits nodes {string.Join(", ", clashIds)}. Rename them in ComfyUI "
                                         + $"(right click > Title) or use '{clashName} [{clashIds[0]}]' in the key.");
            if (!key.Contains('.'))
                throw new ComfyException($"'{key}' needs the form 'node title.input', e.g. 'KSampler.seed'.");
            throw new ComfyException($"No node title at the start of '{key}'. Nodes in the workflow: {Titles(workflow)}");
        }

        /// <summary>
        /// The image to send to ComfyUI when the value is one: an ImageUpload, a File.FromPath file or the full path
        /// of an image file. Anything else gives null, e.g. "example.png", a file already in ComfyUI's input folder.
        /// </summary>
        public static ImageUpload ImageOf(object value)
        {
            if (value is ImageUpload upload)
                return upload;
            if (value is FileSystemInfo file)
                value = file.FullName;
            if (value is not string text)
                return null;
            string path = text.Trim().Trim('"');
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (!Path.IsPathFullyQualified(path) || !ImageFiles.Contains(extension))
                return null;
            if (!File.Exists(path))
                throw new ComfyException($"Image file not found: {path}");
            return new ImageUpload(NewImageName(extension), File.ReadAllBytes(path));
        }

        /// <summary>A file name for an image sent from Dynamo, e.g. dynamo_3f2a9c1b7d4e.png.</summary>
        public static string NewImageName(string extension) =>
            "dynamo_" + Guid.NewGuid().ToString("N").Substring(0, 12) + extension;

        /// <summary>
        /// A value from Dynamo as JSON for ComfyUI: text, numbers, true/false, null, and lists and dictionaries of
        /// those. Dynamo hands nested dictionaries over as its own Dictionary type, which is read through its
        /// Keys and ValueAtKey.
        /// </summary>
        public static JsonNode ToJson(object value, string key)
        {
            switch (value)
            {
                case null:
                    return null;
                case JsonNode node:
                    return node.DeepClone();
                case string text:
                    return JsonValue.Create(text);
                case bool flag:
                    return JsonValue.Create(flag);
                case long or int or short or byte or sbyte or uint or ushort:
                    return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                case double or float or decimal:
                    double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (double.IsNaN(number) || double.IsInfinity(number))
                        throw new ComfyException($"'{key}' holds {number}, which cannot be sent to ComfyUI.");
                    return JsonValue.Create(number);
                case IDictionary dictionary:
                    var fromDictionary = new JsonObject();
                    foreach (DictionaryEntry entry in dictionary)
                        fromDictionary[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = ToJson(entry.Value, key);
                    return fromDictionary;
            }
            if (TryDynamoDictionary(value, out JsonObject fromDynamo, key))
                return fromDynamo;
            if (value is IEnumerable items)
            {
                var list = new JsonArray();
                foreach (object item in items)
                    list.Add(ToJson(item, key));
                return list;
            }
            throw new ComfyException($"'{key}' holds a {value.GetType().Name}, which cannot be sent to ComfyUI. "
                                     + "Use text, a number, True/False, or a list or dictionary of those.");
        }

        /// <summary>
        /// Keeps the type the workflow has: Dynamo sends whole numbers as 7.0 now and then, and ComfyUI wants an
        /// int where the workflow has one; a list for a list widget has to stay wrapped in {"__value__": [...]},
        /// or ComfyUI could read it as a link.
        /// </summary>
        public static JsonNode SameType(JsonNode old, JsonNode value)
        {
            if (old is JsonObject wrapper && wrapper.ContainsKey("__value__") && value is JsonArray)
                return new JsonObject { ["__value__"] = value };
            if (old is not JsonValue before || value is not JsonValue after)
                return value;
            switch (before.GetValueKind())
            {
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return JsonValue.Create(IsTrue(after));
                case JsonValueKind.Number when IsWholeNumber(before) && TryWholeNumber(after, out long whole):
                    return JsonValue.Create(whole);
                case JsonValueKind.String when after.GetValueKind() != JsonValueKind.String:
                    return JsonValue.Create(after.ToJsonString());
                default:
                    return value;
            }
        }

        /// <summary>A JSON value for Dynamo: text, long, double, bool, null, List of values or Dictionary of values.</summary>
        public static object ToDynamo(JsonNode node)
        {
            switch (node)
            {
                case null:
                    return null;
                case JsonObject obj:
                    var dictionary = new Dictionary<string, object>();
                    foreach (var (name, value) in obj)
                        dictionary[name] = ToDynamo(value);
                    return dictionary;
                case JsonArray array:
                    return array.Select(ToDynamo).ToList();
                case JsonValue value:
                    switch (value.GetValueKind())
                    {
                        case JsonValueKind.String:
                            return value.GetValue<string>();
                        case JsonValueKind.True:
                            return true;
                        case JsonValueKind.False:
                            return false;
                        case JsonValueKind.Number:
                            // two returns on purpose: "? whole : Number(value)" would turn the long into a double
                            if (value.TryGetValue(out long whole))
                                return whole;
                            return Number(value);
                    }
                    return null;
            }
            return null;
        }

        /// <summary>Text of a JSON string value; null for anything else.</summary>
        public static string StringOf(JsonNode node) =>
            node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

        private static string Tidy(string text) =>
            string.Join(" ", (text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        private static List<string> NodeIds(JsonObject workflow, string name)
        {
            name = Tidy(name);
            if (workflow[name] is JsonObject)
                return new List<string> { name };
            Match tagged = TitleWithId.Match(name);
            if (tagged.Success && workflow[tagged.Groups[2].Value] is JsonObject)
                return new List<string> { tagged.Groups[2].Value };
            return InOrder(workflow).Where(kv => Title(kv.Value) == name).Select(kv => kv.Key).ToList();
        }

        private static JsonObject Inputs(JsonObject workflow, string id) =>
            (workflow[id] as JsonObject)?["inputs"] as JsonObject ?? new JsonObject();

        /// <summary>Dynamo's own Dictionary (DesignScript.Builtin.Dictionary), read without a reference to Dynamo.</summary>
        private static bool TryDynamoDictionary(object value, out JsonObject result, string key)
        {
            result = null;
            Type type = value.GetType();
            PropertyInfo keys = type.GetProperty("Keys");
            MethodInfo valueAtKey = type.GetMethod("ValueAtKey", new[] { typeof(string) });
            if (keys == null || valueAtKey == null || keys.GetValue(value) is not IEnumerable names)
                return false;
            result = new JsonObject();
            foreach (object name in names)
            {
                string text = Convert.ToString(name, CultureInfo.InvariantCulture) ?? "";
                result[text] = ToJson(valueAtKey.Invoke(value, new object[] { text }), key);
            }
            return true;
        }

        // Whole: a number read from the workflow file written without fraction or exponent ("12", not "1.0"),
        // or a number from Dynamo that came as an integer type (long).
        private static bool IsWholeNumber(JsonValue value) =>
            value.GetValueKind() == JsonValueKind.Number && (value.TryGetValue(out long _) || value.TryGetValue(out int _));

        private static bool TryWholeNumber(JsonValue value, out long whole)
        {
            whole = 0;
            if (value.GetValueKind() != JsonValueKind.Number)
                return false;
            if (value.TryGetValue(out long l))
            {
                whole = l;
                return true;
            }
            if (value.TryGetValue(out int i))
            {
                whole = i;
                return true;
            }
            double d = Number(value);
            if (Math.Floor(d) != d || d < long.MinValue || d > long.MaxValue)
                return false;
            whole = (long)d;
            return true;
        }

        private static double Number(JsonValue value)
        {
            if (value.TryGetValue(out double d))
                return d;
            if (value.TryGetValue(out float f))
                return f;
            if (value.TryGetValue(out decimal m))
                return (double)m;
            if (value.TryGetValue(out long l))
                return l;
            if (value.TryGetValue(out int i))
                return i;
            return double.NaN;
        }

        private static bool IsTrue(JsonValue value) => value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.Number => Number(value) != 0,
            JsonValueKind.String => !(value.GetValue<string>().Trim().ToLowerInvariant() is "" or "false" or "0"),
            _ => true,
        };
    }
}
