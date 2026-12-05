using System;
using System.Drawing;
using System.Linq;

namespace dynOllama.Core.ImageEditing
{
    /// <summary>Colors as the model writes them.</summary>
    internal static class ColorText
    {
        /// <summary>
        /// Color from a name ("red", "light blue") or a hex code ("#FF8800", "FF8800"); the fallback for anything
        /// else. Alpha is always 255.
        /// </summary>
        public static Color Parse(string value, Color fallback)
        {
            string text = (value ?? "").Trim().Replace(" ", "").ToLowerInvariant();
            if (text.Length == 0)
                return fallback;
            if (text.Length == 6 && text.All(Uri.IsHexDigit))
                text = "#" + text;
            Color color;
            try
            {
                color = ColorTranslator.FromHtml(text);
            }
            catch (Exception)
            {
                return fallback;
            }
            if (color.IsEmpty || (color.ToArgb() == 0 && text != "black"))
                return fallback;
            return Color.FromArgb(255, color.R, color.G, color.B);
        }
    }
}
