using System;
using System.Drawing;

namespace dynOllama.Core.ImageEditing
{
    /// <summary>
    /// Filters on a whole image or on a part cut out of it. Defaults and ranges as in the Python prototype; the
    /// pixel work runs on byte arrays (B, G, R, A), alpha stays as it is.
    /// </summary>
    internal static class Filters
    {
        /// <summary>A new, filtered image; the input stays unchanged.</summary>
        public static Bitmap Apply(Bitmap image, ImageOperation op)
        {
            int width = image.Width, height = image.Height;
            double? amount = op.Amount;
            // grayscale, invert, sepia: strength = amount (default 100)
            double strength = Math.Clamp((amount ?? 100.0) / 100.0, 0.0, 1.0);
            // blur, pixelate: 1..100, default 50
            double soft = Math.Clamp(amount ?? 50.0, 1.0, 100.0) / 100.0;
            switch (op.Kind)
            {
                case ImageOperationKind.Grayscale:
                {
                    byte[] pixels = ImageCodec.ToBytes(image);
                    return ImageCodec.FromBytes(Blend(pixels, Gray(pixels), strength), width, height);
                }
                case ImageOperationKind.Invert:
                {
                    byte[] pixels = ImageCodec.ToBytes(image);
                    byte[] inverted = Map(pixels, Table(v => 255 - v));
                    return ImageCodec.FromBytes(Blend(pixels, inverted, strength), width, height);
                }
                case ImageOperationKind.Sepia:
                {
                    byte[] pixels = ImageCodec.ToBytes(image);
                    byte[] tones = Map(Gray(pixels), Table(v => v * 0.72), Table(v => v * 0.93 + 10), Table(v => v * 1.07 + 20));
                    return ImageCodec.FromBytes(Blend(pixels, tones, strength), width, height);
                }
                case ImageOperationKind.Brightness:
                {
                    // amount -100..100, default 30
                    double shift = 2.55 * Math.Clamp(amount ?? 30.0, -100.0, 100.0);
                    return ImageCodec.FromBytes(Map(ImageCodec.ToBytes(image), Table(v => v + shift)), width, height);
                }
                case ImageOperationKind.Contrast:
                {
                    // amount -100..100, default 30
                    double factor = (100.0 + Math.Clamp(amount ?? 30.0, -100.0, 100.0)) / 100.0;
                    return ImageCodec.FromBytes(Map(ImageCodec.ToBytes(image), Table(v => (v - 128) * factor + 128)), width, height);
                }
                case ImageOperationKind.BlackWhite:
                {
                    // threshold 1..100, default 50
                    double limit = 2.55 * Math.Clamp(amount ?? 50.0, 1.0, 100.0);
                    return ImageCodec.FromBytes(Map(Gray(ImageCodec.ToBytes(image)), Table(v => v > limit ? 255 : 0)), width, height);
                }
                case ImageOperationKind.Blur:
                {
                    // the Python prototype scales the image down by 2..20 and up again; here a three-pass box blur
                    // (close to a Gaussian) with a radius of half that factor: 1..10 pixels
                    int radius = Math.Max(1, (int)Math.Round((2.0 + 18.0 * soft) / 2.0));
                    return ImageCodec.FromBytes(BoxBlur(ImageCodec.ToBytes(image), width, height, radius), width, height);
                }
                case ImageOperationKind.Pixelate:
                {
                    // amount 50 gives about 12 blocks along the longer side
                    double block = Math.Max(2.0, Math.Max(width, height) * (0.015 + 0.135 * soft));
                    return ImageCodec.FromBytes(Mosaic(ImageCodec.ToBytes(image), width, height, block), width, height);
                }
                case ImageOperationKind.Tint:
                    return Tint(image, op);
                default:
                    return ImageCodec.CopyArgb(image);
            }
        }

        /// <summary>Every color channel becomes 0.299 R + 0.587 G + 0.114 B (the ColorMatrix of the prototype).</summary>
        private static byte[] Gray(byte[] pixels)
        {
            var result = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte gray = ToByte(0.114 * pixels[i] + 0.587 * pixels[i + 1] + 0.299 * pixels[i + 2]);
                result[i] = result[i + 1] = result[i + 2] = gray;
                result[i + 3] = pixels[i + 3];
            }
            return result;
        }

        /// <summary>Lookup tables for blue, green and red; one table is used for all three. Alpha is untouched.</summary>
        private static byte[] Map(byte[] pixels, byte[] blue, byte[] green = null, byte[] red = null)
        {
            green ??= blue;
            red ??= blue;
            var result = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                result[i] = blue[pixels[i]];
                result[i + 1] = green[pixels[i + 1]];
                result[i + 2] = red[pixels[i + 2]];
                result[i + 3] = pixels[i + 3];
            }
            return result;
        }

        private static byte[] Table(Func<double, double> function)
        {
            var table = new byte[256];
            for (int v = 0; v < 256; v++)
                table[v] = ToByte(function(v));
            return table;
        }

        /// <summary>processed over original with opacity strength 0-1.</summary>
        private static byte[] Blend(byte[] original, byte[] processed, double strength)
        {
            if (strength >= 0.999)
                return processed;
            var result = new byte[original.Length];
            for (int i = 0; i < original.Length; i++)
                result[i] = ToByte(original[i] + (processed[i] - original[i]) * strength);
            return result;
        }

        /// <summary>Pixelation: every block gets the average of its pixels; the block edges tile the image exactly.</summary>
        private static byte[] Mosaic(byte[] pixels, int width, int height, double block)
        {
            int cols = Math.Max(1, (int)Math.Ceiling(width / block));
            int rows = Math.Max(1, (int)Math.Ceiling(height / block));
            var xs = new int[cols + 1];
            var ys = new int[rows + 1];
            for (int c = 0; c <= cols; c++)
                xs[c] = (int)Math.Round(c * width / (double)cols);
            for (int r = 0; r <= rows; r++)
                ys[r] = (int)Math.Round(r * height / (double)rows);
            var result = new byte[pixels.Length];
            var total = new long[4];
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int count = (xs[c + 1] - xs[c]) * (ys[r + 1] - ys[r]);
                    if (count == 0)
                        continue;
                    Array.Clear(total);
                    for (int y = ys[r]; y < ys[r + 1]; y++)
                        for (int x = xs[c]; x < xs[c + 1]; x++)
                            for (int k = 0; k < 4; k++)
                                total[k] += pixels[(y * width + x) * 4 + k];
                    for (int y = ys[r]; y < ys[r + 1]; y++)
                        for (int x = xs[c]; x < xs[c + 1]; x++)
                            for (int k = 0; k < 4; k++)
                                result[(y * width + x) * 4 + k] = (byte)(total[k] / count);
                }
            }
            return result;
        }

        /// <summary>Three box blur passes in both directions; pixels outside the image repeat the edge.</summary>
        private static byte[] BoxBlur(byte[] pixels, int width, int height, int radius)
        {
            byte[] a = (byte[])pixels.Clone();
            var b = new byte[pixels.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                BlurRows(a, b, width, height, radius);
                BlurColumns(b, a, width, height, radius);
            }
            return a;
        }

        private static void BlurRows(byte[] source, byte[] target, int width, int height, int radius)
        {
            int window = 2 * radius + 1, half = window / 2;
            var sum = new int[4];
            for (int y = 0; y < height; y++)
            {
                int row = y * width * 4;
                for (int k = 0; k < 4; k++)
                {
                    int s = 0;
                    for (int d = -radius; d <= radius; d++)
                        s += source[row + Math.Clamp(d, 0, width - 1) * 4 + k];
                    sum[k] = s;
                }
                for (int x = 0; x < width; x++)
                {
                    int i = row + x * 4;
                    int add = row + Math.Min(x + radius + 1, width - 1) * 4;
                    int remove = row + Math.Max(x - radius, 0) * 4;
                    for (int k = 0; k < 4; k++)
                    {
                        target[i + k] = (byte)((sum[k] + half) / window);
                        sum[k] += source[add + k] - source[remove + k];
                    }
                }
            }
        }

        // all columns at once, row by row, so the memory is read in order
        private static void BlurColumns(byte[] source, byte[] target, int width, int height, int radius)
        {
            int window = 2 * radius + 1, half = window / 2, stride = width * 4;
            var sum = new int[stride];
            for (int d = -radius; d <= radius; d++)
            {
                int row = Math.Clamp(d, 0, height - 1) * stride;
                for (int i = 0; i < stride; i++)
                    sum[i] += source[row + i];
            }
            for (int y = 0; y < height; y++)
            {
                int row = y * stride;
                int add = Math.Min(y + radius + 1, height - 1) * stride;
                int remove = Math.Max(y - radius, 0) * stride;
                for (int i = 0; i < stride; i++)
                {
                    target[row + i] = (byte)((sum[i] + half) / window);
                    sum[i] += source[add + i] - source[remove + i];
                }
            }
        }

        /// <summary>A color laid over the image; opacity 1..100 (default 35), default color blue.</summary>
        private static Bitmap Tint(Bitmap image, ImageOperation op)
        {
            Color color = ColorText.Parse(op.Color, Color.Blue);
            int alpha = (int)Math.Round(255 * Math.Clamp(op.Amount ?? 35.0, 1.0, 100.0) / 100.0);
            Bitmap result = ImageCodec.CopyArgb(image);
            using (Graphics g = Graphics.FromImage(result))
            using (var brush = new SolidBrush(Color.FromArgb(alpha, color.R, color.G, color.B)))
                g.FillRectangle(brush, 0, 0, result.Width, result.Height);
            return result;
        }

        // rounds half to even like round() in Python, then clamps to 0..255
        private static byte ToByte(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
    }
}
