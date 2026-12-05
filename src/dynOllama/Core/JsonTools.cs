using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace dynOllama.Core
{
    /// <summary>Reads the models' JSON answers as tolerantly as the Python prototype (json.loads) does.</summary>
    internal static class JsonTools
    {
        /// <summary>Properties of a JSON object; when a key repeats, the last value wins, like json.loads.</summary>
        public static Dictionary<string, JsonElement> Properties(JsonElement element)
        {
            var result = new Dictionary<string, JsonElement>();
            foreach (JsonProperty property in element.EnumerateObject())
                result[property.Name] = property.Value;
            return result;
        }

        /// <summary>Like float(value) in Python: numbers, numeric strings and booleans.</summary>
        public static bool TryNumber(JsonElement element, out double value)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    return element.TryGetDouble(out value);
                case JsonValueKind.String:
                    return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
                case JsonValueKind.True:
                    value = 1;
                    return true;
                case JsonValueKind.False:
                    value = 0;
                    return true;
                default:
                    value = 0;
                    return false;
            }
        }

        /// <summary>A number as isinstance(v, (int, float)) sees it in Python: JSON numbers and booleans, not strings.</summary>
        public static bool TryPlainNumber(JsonElement element, out double value)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                value = 0;
                return false;
            }
            return TryNumber(element, out value);
        }

        /// <summary>Python truthiness: null, false, 0, "" and empty arrays or objects are false.</summary>
        public static bool IsTruthy(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => !element.TryGetDouble(out double number) || number != 0,
            JsonValueKind.String => element.GetString().Length > 0,
            JsonValueKind.Array => element.GetArrayLength() > 0,
            JsonValueKind.Object => element.EnumerateObject().Any(),
            _ => false,
        };

        /// <summary>Like str(value) in Python: a string as it is, anything else as its JSON text.</summary>
        public static string Text(JsonElement element) =>
            element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();

        /// <summary>The beginning of a text, for error messages.</summary>
        public static string Start(string text, int length) =>
            text.Length <= length ? text : text.Substring(0, length);
    }
}
