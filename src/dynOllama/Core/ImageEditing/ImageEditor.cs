using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;

namespace dynOllama.Core.ImageEditing
{
    /// <summary>Carries out a list of operations on a full-resolution copy of an image.</summary>
    internal static class ImageEditor
    {
        /// <summary>
        /// Filters and drawings in the given order first, then the last crop, then rotations and flips in the given
        /// order, so all coordinates refer to the original image. Returns the new image and the number of
        /// operations carried out. The input image is never changed.
        /// </summary>
        public static (Bitmap Image, int Applied) Apply(Bitmap image, IReadOnlyList<ImageOperation> operations)
        {
            Bitmap result = ImageCodec.CopyArgb(image);
            try
            {
                int width = result.Width, height = result.Height, applied = 0;
                foreach (ImageOperation op in operations)
                {
                    if (ImageOperations.IsFilter(op.Kind))
                    {
                        result = InRegion(result, op.Box, part => Filters.Apply(part, op));
                        applied++;
                    }
                    else if (!ImageOperations.IsTransform(op.Kind))
                    {
                        using Graphics g = Graphics.FromImage(result);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAlias;
                        if (Drawing.Draw(g, op, width, height))
                            applied++;
                    }
                }
                applied += Transform(ref result, operations);
                return (result, applied);
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        /// <summary>A box in pixels: at least 1 pixel, never outside the image.</summary>
        public static Rectangle PixelRect(UnitBox box, int width, int height)
        {
            int left = Math.Min((int)Math.Round(box.X1 * width), width - 1);
            int top = Math.Min((int)Math.Round(box.Y1 * height), height - 1);
            int right = Math.Min(Math.Max((int)Math.Round(box.X2 * width), left + 1), width);
            int bottom = Math.Min(Math.Max((int)Math.Round(box.Y2 * height), top + 1), height);
            return new Rectangle(left, top, right - left, bottom - top);
        }

        /// <summary>Copy of the image with a dark strip under it holding a line of text, wrapped to the image width.</summary>
        public static Bitmap AddStrip(Bitmap image, string text)
        {
            int width = image.Width;
            using var font = new Font("Segoe UI", (float)Math.Max(12, Math.Round(width / 60.0)), FontStyle.Regular, GraphicsUnit.Pixel);
            int pad = (int)(font.Size * 0.6);
            SizeF size;
            using (Graphics measure = Graphics.FromImage(image))
                size = measure.MeasureString(text, font, Math.Max(10, width - 2 * pad));
            var result = new Bitmap(width, image.Height + (int)Math.Ceiling(size.Height) + 2 * pad, ImageCodec.Argb);
            using (Graphics g = Graphics.FromImage(result))
            {
                g.Clear(Color.FromArgb(255, 45, 45, 48));
                g.DrawImage(image, new Rectangle(0, 0, width, image.Height));
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.DrawString(text, font, Brushes.White, new RectangleF(pad, image.Height + pad, width - 2 * pad, size.Height + pad));
            }
            return result;
        }

        /// <summary>
        /// Runs a filter on the whole image, or only inside the box. The filtered part is written back with LockBits,
        /// so nothing outside the box can change (the prototype needed SetClip with SourceCopy for this).
        /// </summary>
        private static Bitmap InRegion(Bitmap image, UnitBox? box, Func<Bitmap, Bitmap> filter)
        {
            if (box == null)
            {
                Bitmap whole = filter(image);
                if (!ReferenceEquals(whole, image))
                    image.Dispose();
                return whole;
            }
            Rectangle rect = PixelRect(box.Value, image.Width, image.Height);
            using Bitmap part = image.Clone(rect, ImageCodec.Argb);
            Bitmap done = filter(part);
            try
            {
                ImageCodec.WriteBytes(image, rect, ImageCodec.ToBytes(done));
            }
            finally
            {
                if (!ReferenceEquals(done, part))
                    done.Dispose();
            }
            return image;
        }

        /// <summary>The last crop, then rotations (snapped to 90 degree steps, clockwise) and flips in the given order.</summary>
        private static int Transform(ref Bitmap image, IReadOnlyList<ImageOperation> operations)
        {
            int done = 0;
            ImageOperation crop = operations.LastOrDefault(op => op.Kind == ImageOperationKind.Crop && op.Box != null);
            if (crop != null)
            {
                Bitmap part = image.Clone(PixelRect(crop.Box.Value, image.Width, image.Height), ImageCodec.Argb);
                image.Dispose();
                image = part;
                done = 1;
            }
            foreach (ImageOperation op in operations)
            {
                switch (op.Kind)
                {
                    case ImageOperationKind.Rotate:
                    {
                        double quarter = Math.Round((op.Amount ?? 90.0) / 90.0) % 4.0;
                        if (quarter < 0)
                            quarter += 4.0;   // -90 is 270, as with % in Python
                        RotateFlipType? turn = quarter switch
                        {
                            1.0 => RotateFlipType.Rotate90FlipNone,
                            2.0 => RotateFlipType.Rotate180FlipNone,
                            3.0 => RotateFlipType.Rotate270FlipNone,
                            _ => null,
                        };
                        if (turn != null)
                        {
                            image.RotateFlip(turn.Value);
                            done++;
                        }
                        break;
                    }
                    case ImageOperationKind.FlipHorizontal:
                        image.RotateFlip(RotateFlipType.RotateNoneFlipX);
                        done++;
                        break;
                    case ImageOperationKind.FlipVertical:
                        image.RotateFlip(RotateFlipType.RotateNoneFlipY);
                        done++;
                        break;
                }
            }
            return done;
        }
    }
}
