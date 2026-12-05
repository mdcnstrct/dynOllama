using System;
using System.Collections.Generic;

namespace dynOllama.Core
{
    /// <summary>
    /// How a model family writes boxes and points; both families use integers on a 0-1000 scale. Qwen and most
    /// other models were trained with "bbox_2d" and x first, Gemma models with "box_2d" and y first.
    /// </summary>
    internal sealed class CoordinateFormat
    {
        public static readonly CoordinateFormat XFirst =
            new("bbox_2d", "[x_min, y_min, x_max, y_max]", "x, y", new[] { 0, 1, 2, 3 }, new[] { 0, 1 });

        public static readonly CoordinateFormat YFirst =
            new("box_2d", "[y_min, x_min, y_max, x_max]", "y, x", new[] { 1, 0, 3, 2 }, new[] { 1, 0 });

        private CoordinateFormat(string boxKey, string boxOrder, string pointOrder, int[] boxIndex, int[] pointIndex)
        {
            BoxKey = boxKey;
            BoxOrder = boxOrder;
            PointOrder = pointOrder;
            BoxIndex = boxIndex;
            PointIndex = pointIndex;
        }

        /// <summary>Name of the box field in the answer.</summary>
        public string BoxKey { get; }

        /// <summary>Order of the box numbers, as written in the prompt.</summary>
        public string BoxOrder { get; }

        /// <summary>Order of the point numbers, as written in the prompt.</summary>
        public string PointOrder { get; }

        /// <summary>Positions of x1, y1, x2, y2 in the model's box array.</summary>
        public IReadOnlyList<int> BoxIndex { get; }

        /// <summary>Positions of x and y in the model's point array.</summary>
        public IReadOnlyList<int> PointIndex { get; }

        /// <summary>A model name with "gemma" in it uses y first; every other model uses x first.</summary>
        public static CoordinateFormat ForModel(string model) =>
            (model ?? "").Contains("gemma", StringComparison.OrdinalIgnoreCase) ? YFirst : XFirst;
    }
}
