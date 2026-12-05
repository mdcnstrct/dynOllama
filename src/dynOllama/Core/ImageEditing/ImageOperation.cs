using System;
using System.Collections.Generic;

namespace dynOllama.Core.ImageEditing
{
    /// <summary>The operations the model may use, in the order of ImageOperations.Names.</summary>
    internal enum ImageOperationKind
    {
        // filters
        Grayscale, Invert, Sepia, Brightness, Contrast, BlackWhite, Blur, Pixelate, Tint,
        // drawings
        Rectangle, Ellipse, Highlight, Label, Line, Arrow, Polygon, Text, Point,
        // transforms (always carried out last)
        Crop, Rotate, FlipHorizontal, FlipVertical,
    }

    /// <summary>The operation names are the contract with the model: prompt, schema enum and parser.</summary>
    internal static class ImageOperations
    {
        public static readonly IReadOnlyList<string> Names = new[]
        {
            "grayscale", "invert", "sepia", "brightness", "contrast", "black_white", "blur", "pixelate",
            "tint", "rectangle", "ellipse", "highlight", "label", "line", "arrow", "polygon", "text",
            "point", "crop", "rotate", "flip_horizontal", "flip_vertical",
        };

        /// <summary>Exact, case-sensitive match of the name, like "op in OPERATIONS" in Python.</summary>
        public static bool TryParse(string name, out ImageOperationKind kind)
        {
            for (int i = 0; i < Names.Count; i++)
            {
                if (string.Equals(Names[i], name, StringComparison.Ordinal))
                {
                    kind = (ImageOperationKind)i;
                    return true;
                }
            }
            kind = default;
            return false;
        }

        public static string NameOf(ImageOperationKind kind) => Names[(int)kind];

        public static bool IsFilter(ImageOperationKind kind) => kind <= ImageOperationKind.Tint;

        public static bool IsTransform(ImageOperationKind kind) => kind >= ImageOperationKind.Crop;
    }

    /// <summary>A box as fractions 0-1 of the image size, top left origin, X1 &lt; X2 and Y1 &lt; Y2.</summary>
    internal readonly record struct UnitBox(double X1, double Y1, double X2, double Y2);

    /// <summary>A point as fractions 0-1 of the image size, top left origin.</summary>
    internal readonly record struct UnitPoint(double X, double Y);

    /// <summary>
    /// One operation from the model's answer, with box and points already converted to fractions 0-1.
    /// Null means "not given", because every operation has its own default (see Filters and Drawing).
    /// </summary>
    internal sealed class ImageOperation
    {
        public ImageOperationKind Kind { get; init; }
        public UnitBox? Box { get; init; }
        public IReadOnlyList<UnitPoint> Points { get; init; } = Array.Empty<UnitPoint>();
        public string Text { get; init; } = "";
        /// <summary>The color exactly as the model wrote it; ColorText.Parse reads it with the default of the operation.</summary>
        public string Color { get; init; }
        public double? Width { get; init; }
        public bool Fill { get; init; }
        public double? Amount { get; init; }

        public string Name => ImageOperations.NameOf(Kind);
    }
}
