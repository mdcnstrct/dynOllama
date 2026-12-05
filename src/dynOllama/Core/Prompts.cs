using System.Text.Json.Nodes;
using dynOllama.Core.ImageEditing;

namespace dynOllama.Core
{
    /// <summary>
    /// Instructions and answer schemas for the models, word for word as in the Python prototype (except the
    /// not_possible rule of ImageToImage, C# only): the parsers rely on the wording, and the models write the keys
    /// in the order of the schema properties.
    /// </summary>
    internal static class Prompts
    {
        // Lines are joined with "\n" on purpose: a verbatim string would take the line endings of the source file.
        private const string MarkObjectsTemplate =
            "Find every instance of the following in the image: {target}\n" +
            "Reply with JSON only: {\"objects\": [{\"{box_key}\": {box_order}, \"label\": \"short name\"}]}\n" +
            "Coordinates are integers from 0 to 1000, relative to the image width and height, " +
            "with 0,0 in the top left corner. One box per object. " +
            "Write each label in the same language as the description of what to find. " +
            "If nothing matches, reply {\"objects\": []}.";

        // The not_possible rule is C# only: without it the models imitate e.g. "add a cat" with ellipses.
        private const string ImageToImageTemplate =
            "You edit images with drawing and filter operations.\n" +
            "Look at the image and turn this request into operations: {request}\n" +
            "\n" +
            "The operations can change colors and tones, mark and annotate (boxes, arrows, lines, outlines, labels, text), " +
            "draw simple symbols (e.g. a circle for a tree in a plan), crop, rotate and flip.\n" +
            "They cannot paint realistic new content (animals, people, plants, furniture, vehicles, textures) " +
            "or a new art style, and cannot remove or replace objects.\n" +
            "Put the parts of the request that need what they cannot do in \"not_possible\" and leave those parts " +
            "out of the operations: do not imitate them with shapes or text.\n" +
            "\n" +
            "Reply with JSON only: {\"not_possible\": [\"a part of the request that cannot be done\", ...], " +
            "\"plan\": \"one short sentence: what you will change\", \"operations\": [...]}\n" +
            "\"not_possible\" is [] when everything can be done.\n" +
            "Every operation has \"op\" and only the fields it needs:\n" +
            "- grayscale, invert, sepia, blur, pixelate: whole image, or only inside {box_key}. amount 1-100 = strength.\n" +
            "- brightness, contrast: amount -100 to 100, optional {box_key}.\n" +
            "- black_white: amount 1-100 = threshold, optional {box_key}.\n" +
            "- tint: color over the whole image or {box_key}, amount 1-100 = opacity.\n" +
            "- rectangle, ellipse: {box_key}, color, width, fill (true = semi-transparent fill).\n" +
            "- highlight: {box_key}, color (like a highlighter pen).\n" +
            "- label: {box_key}, text, color (a box with a name tag, use it to mark objects).\n" +
            "- line, arrow: points (2 or more, the arrow head is at the last point), color, width.\n" +
            "- polygon: points (3 or more), color, width, fill.\n" +
            "- text: points (1 point = top left corner of the text), text, color, amount 5-100 = size.\n" +
            "- point: points (1 or more), color, text (optional).\n" +
            "- crop: {box_key}. rotate: amount 90, 180 or 270 (clockwise). flip_horizontal, flip_vertical.\n" +
            "Coordinates are integers from 0 to 1000 relative to the image width and height, 0,0 is the top left corner.\n" +
            "{box_key} is {box_order}, points are [[{point_order}], ...].\n" +
            "Colors are names or hex codes, e.g. \"red\" or \"#FF8800\". width 1-20, default 3.\n" +
            "Use as few operations as needed. Write all text in the language of the request.";

        // The user's text goes in last, so placeholders typed by the user are never replaced.
        public static string MarkObjects(string target, CoordinateFormat format) =>
            MarkObjectsTemplate
                .Replace("{box_key}", format.BoxKey)
                .Replace("{box_order}", format.BoxOrder)
                .Replace("{target}", target);

        public static string ImageToImage(string request, CoordinateFormat format) =>
            ImageToImageTemplate
                .Replace("{box_key}", format.BoxKey)
                .Replace("{box_order}", format.BoxOrder)
                .Replace("{point_order}", format.PointOrder)
                .Replace("{request}", request);

        /// <summary>Answer shape for MarkObjects (the format field): box first, then label.</summary>
        public static JsonObject MarkObjectsSchema(string boxKey) => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["objects"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            [boxKey] = Numbers(4),
                            ["label"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray(boxKey, "label"),
                    },
                    ["maxItems"] = 50,
                },
            },
            ["required"] = new JsonArray("objects"),
        };

        /// <summary>
        /// Answer shape for ImageToImage: not_possible first (the model decides what it cannot do before it plans),
        /// then plan and operations; in an operation op first, then the box key, points, text, color, width, fill
        /// and amount.
        /// </summary>
        public static JsonObject ImageToImageSchema(string boxKey)
        {
            var names = new JsonArray();
            foreach (string name in ImageOperations.Names)
                names.Add(name);
            var operation = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("op"),
                ["properties"] = new JsonObject
                {
                    ["op"] = new JsonObject { ["type"] = "string", ["enum"] = names },
                    [boxKey] = Numbers(4),
                    ["points"] = new JsonObject { ["type"] = "array", ["items"] = Numbers(2), ["maxItems"] = 50 },
                    ["text"] = new JsonObject { ["type"] = "string" },
                    ["color"] = new JsonObject { ["type"] = "string" },
                    ["width"] = new JsonObject { ["type"] = "number" },
                    ["fill"] = new JsonObject { ["type"] = "boolean" },
                    ["amount"] = new JsonObject { ["type"] = "number" },
                },
            };
            return new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("not_possible", "plan", "operations"),
                ["properties"] = new JsonObject
                {
                    ["not_possible"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["maxItems"] = 10,
                    },
                    ["plan"] = new JsonObject { ["type"] = "string" },
                    ["operations"] = new JsonObject { ["type"] = "array", ["items"] = operation, ["maxItems"] = 40 },
                },
            };
        }

        private static JsonObject Numbers(int count) => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "number" },
            ["minItems"] = count,
            ["maxItems"] = count,
        };
    }
}
