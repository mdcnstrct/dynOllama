using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace dynOllama.Core.ImageEditing
{
    /// <summary>Reads the plan, the parts that are not possible and the operations from the ImageToImage answer.</summary>
    internal static class OperationParser
    {
        /// <summary>
        /// Returns the plan, the parts of the request the model cannot do and the usable operations. One scale for
        /// the whole answer: when every coordinate is 1 or less they are fractions, otherwise 0-1000. Unknown "op"
        /// values and broken items are skipped; an answer that is not a JSON object with "operations" or
        /// "not_possible" is an error.
        /// </summary>
        public static (string Plan, List<string> NotPossible, List<ImageOperation> Operations) Parse(string text, CoordinateFormat format)
        {
            text ??= "";
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                throw InvalidJson(text);
            }
            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw InvalidJson(text);
                Dictionary<string, JsonElement> answer = JsonTools.Properties(root);
                bool hasOperations = answer.TryGetValue("operations", out JsonElement items);
                bool hasNotPossible = answer.TryGetValue("not_possible", out JsonElement refused);
                // an answer that only says what is not possible is still an answer
                if (!hasOperations && !hasNotPossible)
                    throw InvalidJson(text);
                string plan = answer.TryGetValue("plan", out JsonElement given) && JsonTools.IsTruthy(given)
                    ? JsonTools.Text(given).Trim()
                    : "";
                List<string> notPossible = hasNotPossible ? Texts(refused) : new List<string>();
                var operations = new List<ImageOperation>();
                if (hasOperations && items.ValueKind == JsonValueKind.Array)
                {
                    double scale = Scale(items, format);
                    foreach (JsonElement item in items.EnumerateArray())
                    {
                        ImageOperation operation = Read(item, format, scale);
                        if (operation != null)
                            operations.Add(operation);
                    }
                }
                return (plan, notPossible, operations);
            }
        }

        /// <summary>
        /// The texts of not_possible: an array of strings, or one string from a model that ignored the schema. Items
        /// that are not strings, blank or without a letter or digit ("-", "...") are dropped.
        /// </summary>
        private static List<string> Texts(JsonElement value)
        {
            IEnumerable<JsonElement> items = value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray()
                : new[] { value };
            return items
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString().Trim())
                .Where(item => item.Any(char.IsLetterOrDigit))
                .ToList();
        }

        /// <summary>The operations as JSON for the "operations" output: box and points as fractions 0-1, x first.</summary>
        public static string ToJson(IEnumerable<ImageOperation> operations)
        {
            var list = new JsonArray();
            foreach (ImageOperation op in operations)
            {
                var item = new JsonObject { ["op"] = op.Name };
                if (op.Box is UnitBox box)
                    item["box"] = new JsonArray(Rounded(box.X1), Rounded(box.Y1), Rounded(box.X2), Rounded(box.Y2));
                if (op.Points.Count > 0)
                    item["points"] = new JsonArray(op.Points.Select(p => (JsonNode)new JsonArray(Rounded(p.X), Rounded(p.Y))).ToArray());
                if (op.Text.Length > 0)
                    item["text"] = op.Text;
                if (op.Color != null)
                    item["color"] = op.Color;
                if (op.Width != null)
                    item["width"] = op.Width.Value;
                if (op.Fill)
                    item["fill"] = true;
                if (op.Amount != null)
                    item["amount"] = op.Amount.Value;
                list.Add(item);
            }
            // relaxed escaping keeps letters such as "ą" readable in a Watch node
            return list.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        private static double Scale(JsonElement items, CoordinateFormat format)
        {
            bool any = false;
            double max = double.MinValue;
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                Dictionary<string, JsonElement> fields = JsonTools.Properties(item);
                var lists = new List<JsonElement>();
                if (fields.TryGetValue(format.BoxKey, out JsonElement box))
                    lists.Add(box);
                if (fields.TryGetValue("points", out JsonElement points) && points.ValueKind == JsonValueKind.Array)
                    lists.AddRange(points.EnumerateArray());
                foreach (JsonElement list in lists.Where(l => l.ValueKind == JsonValueKind.Array))
                {
                    foreach (JsonElement value in list.EnumerateArray())
                    {
                        if (JsonTools.TryPlainNumber(value, out double number))
                        {
                            any = true;
                            max = Math.Max(max, number);
                        }
                    }
                }
            }
            return any && max <= 1.0 ? 1.0 : 1000.0;   // some models answer with fractions 0-1
        }

        private static ImageOperation Read(JsonElement item, CoordinateFormat format, double scale)
        {
            if (item.ValueKind != JsonValueKind.Object)
                return null;
            Dictionary<string, JsonElement> fields = JsonTools.Properties(item);
            if (!fields.TryGetValue("op", out JsonElement op) || op.ValueKind != JsonValueKind.String
                || !ImageOperations.TryParse(op.GetString(), out ImageOperationKind kind))
                return null;

            UnitBox? box = null;
            if (fields.TryGetValue(format.BoxKey, out JsonElement rawBox) && TryUnits(rawBox, format.BoxIndex, scale, out double[] b))
            {
                // always x1, y1, x2, y2 after the index table
                double x1 = Math.Min(b[0], b[2]), x2 = Math.Max(b[0], b[2]);
                double y1 = Math.Min(b[1], b[3]), y2 = Math.Max(b[1], b[3]);
                if (x2 - x1 > 0.002 && y2 - y1 > 0.002)
                    box = new UnitBox(x1, y1, x2, y2);
            }

            var points = new List<UnitPoint>();
            if (fields.TryGetValue("points", out JsonElement given) && given.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement point in given.EnumerateArray())
                {
                    if (TryUnits(point, format.PointIndex, scale, out double[] xy))
                        points.Add(new UnitPoint(xy[0], xy[1]));
                }
            }

            return new ImageOperation
            {
                Kind = kind,
                Box = box,
                Points = points,
                Text = fields.TryGetValue("text", out JsonElement text) && JsonTools.IsTruthy(text) ? JsonTools.Text(text).Trim() : "",
                Color = fields.TryGetValue("color", out JsonElement color) && color.ValueKind != JsonValueKind.Null ? JsonTools.Text(color) : null,
                Width = Number(fields, "width"),
                Fill = fields.TryGetValue("fill", out JsonElement fill) && fill.ValueKind == JsonValueKind.True,
                Amount = Number(fields, "amount"),
            };
        }

        /// <summary>The values at the given positions as fractions 0-1; false when one of them is missing or not a number.</summary>
        private static bool TryUnits(JsonElement list, IReadOnlyList<int> positions, double scale, out double[] values)
        {
            values = null;
            if (list.ValueKind != JsonValueKind.Array)
                return false;
            int length = list.GetArrayLength();
            var result = new double[positions.Count];
            for (int i = 0; i < positions.Count; i++)
            {
                if (positions[i] >= length || !JsonTools.TryNumber(list[positions[i]], out double value))
                    return false;
                result[i] = Math.Clamp(value / scale, 0.0, 1.0);
            }
            values = result;
            return true;
        }

        private static double? Number(Dictionary<string, JsonElement> fields, string key) =>
            fields.TryGetValue(key, out JsonElement value) && JsonTools.TryNumber(value, out double number) ? number : null;

        private static JsonNode Rounded(double value) => JsonValue.Create(Math.Round(value, 4));

        private static OllamaException InvalidJson(string text) => new(
            "The model did not return valid JSON (the answer may be cut off), try a simpler prompt. Start of the answer: "
            + JsonTools.Start(text, 200));
    }
}
