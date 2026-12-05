using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Text.Json;
using dynOllama.Core.ImageEditing;

namespace dynOllama.Core
{
    /// <summary>One object found by the model: its label and box as fractions 0-1 of the image, top left origin.</summary>
    internal readonly record struct ObjectBox(string Label, double X1, double Y1, double X2, double Y2);

    /// <summary>Reads the boxes of the MarkObjects answer and draws them on a copy of the image.</summary>
    internal static class ObjectBoxes
    {
        // the same label always gets the same color
        private static readonly Color[] Palette =
        {
            Color.FromArgb(230, 25, 75), Color.FromArgb(0, 120, 200), Color.FromArgb(40, 160, 60),
            Color.FromArgb(245, 130, 0), Color.FromArgb(145, 30, 180), Color.FromArgb(0, 140, 140),
            Color.FromArgb(200, 40, 160), Color.FromArgb(120, 80, 0),
        };

        /// <summary>
        /// The boxes in the answer. Numbers that are all 1 or less are fractions, otherwise the scale is 0-1000.
        /// Reversed corners are swapped, boxes are clamped to the image, boxes thinner than 0.002, incomplete
        /// entries and exact repeats are skipped.
        /// </summary>
        public static List<ObjectBox> Read(string text, CoordinateFormat format)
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
                if (root.ValueKind != JsonValueKind.Object
                    || !JsonTools.Properties(root).TryGetValue("objects", out JsonElement objects)
                    || objects.ValueKind != JsonValueKind.Array)
                    throw InvalidJson(text);

                var boxes = new List<ObjectBox>();
                foreach (JsonElement item in objects.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    Dictionary<string, JsonElement> fields = JsonTools.Properties(item);
                    if (!fields.TryGetValue(format.BoxKey, out JsonElement raw) || raw.ValueKind != JsonValueKind.Array)
                        continue;
                    var numbers = new List<double>();
                    foreach (JsonElement value in raw.EnumerateArray())
                    {
                        if (!JsonTools.TryNumber(value, out double number))
                        {
                            numbers = null;
                            break;
                        }
                        numbers.Add(number);
                    }
                    if (numbers == null || numbers.Count < 4)
                        continue;   // skip incomplete entries

                    string label = fields.TryGetValue("label", out JsonElement given) && JsonTools.IsTruthy(given)
                        ? JsonTools.Text(given).Trim()
                        : "?";
                    double scale = numbers.Max() <= 1.0 ? 1.0 : 1000.0;   // some models answer with fractions 0-1
                    (double x1, double x2) = Sorted(Unit(numbers[format.BoxIndex[0]], scale), Unit(numbers[format.BoxIndex[2]], scale));
                    (double y1, double y2) = Sorted(Unit(numbers[format.BoxIndex[1]], scale), Unit(numbers[format.BoxIndex[3]], scale));
                    var box = new ObjectBox(label, Math.Round(x1, 3), Math.Round(y1, 3), Math.Round(x2, 3), Math.Round(y2, 3));
                    if (x2 - x1 > 0.002 && y2 - y1 > 0.002 && !boxes.Contains(box))   // no empty or repeated boxes
                        boxes.Add(box);
                }
                return boxes;
            }
        }

        /// <summary>Full-resolution copy of the image with the boxes, or with a "Not found" tag when there are none.</summary>
        public static Bitmap Draw(Bitmap image, IReadOnlyList<ObjectBox> boxes, string target)
        {
            int width = image.Width, height = image.Height;
            var result = new Bitmap(width, height, ImageCodec.Argb);
            try
            {
                using Graphics g = Graphics.FromImage(result);
                g.DrawImage(image, new Rectangle(0, 0, width, height));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                int side = Math.Max(width, height);
                float penWidth = (float)Math.Max(2.0, Math.Round(side / 300.0));
                using var font = new Font("Segoe UI", (float)Math.Max(12, Math.Round(side / 45.0)), FontStyle.Bold, GraphicsUnit.Pixel);
                var numbers = new Dictionary<string, int>();
                foreach (ObjectBox box in boxes)
                {
                    if (!numbers.TryGetValue(box.Label, out int number))
                        numbers[box.Label] = number = numbers.Count;
                    Color color = Palette[number % Palette.Length];
                    int left = (int)Math.Round(box.X1 * width), top = (int)Math.Round(box.Y1 * height);
                    int right = (int)Math.Round(box.X2 * width), bottom = (int)Math.Round(box.Y2 * height);
                    using (var pen = new Pen(color, penWidth))
                        g.DrawRectangle(pen, left, top, right - left, bottom - top);
                    Drawing.DrawTag(g, box.Label, font, color, left, top, width);
                }
                if (boxes.Count == 0)
                    Drawing.DrawTag(g, "Not found: " + JsonTools.Start(target, 60), font, Color.FromArgb(255, 90, 90, 90), 0, 0, width);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private static double Unit(double value, double scale) => Math.Clamp(value / scale, 0.0, 1.0);

        private static (double, double) Sorted(double a, double b) => a <= b ? (a, b) : (b, a);

        private static OllamaException InvalidJson(string text) => new(
            "The model did not return valid JSON (the answer may be cut off), try a narrower prompt. Start of the answer: "
            + JsonTools.Start(text, 200));
    }
}
