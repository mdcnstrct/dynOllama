using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace dynOllama.Core
{
    /// <summary>Images in and out: a PNG for the model, raw pixels for the filters.</summary>
    internal static class ImageCodec
    {
        /// <summary>Pixel format of every working image: 32 bits, bytes B, G, R, A.</summary>
        public const PixelFormat Argb = PixelFormat.Format32bppArgb;

        /// <summary>
        /// Copy of the image on a white background, scaled down so that its longer side is at most maxSide pixels
        /// (never enlarged), as PNG in base64 text.
        /// </summary>
        public static string ToBase64Png(Bitmap image, int maxSide)
        {
            int limit = maxSide > 0 ? maxSide : 1024;
            double scale = Math.Min(1.0, (double)limit / Math.Max(image.Width, image.Height));
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            using var copy = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(copy))
            {
                g.Clear(Color.White);   // transparent areas become white (the model could see black)
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(image, new Rectangle(0, 0, width, height));
            }
            using var stream = new MemoryStream();
            copy.Save(stream, ImageFormat.Png);
            return Convert.ToBase64String(stream.ToArray());
        }

        /// <summary>A new 32 bpp copy of the image, same size; the input is never drawn on.</summary>
        public static Bitmap CopyArgb(Bitmap image)
        {
            var rect = new Rectangle(0, 0, image.Width, image.Height);
            try
            {
                return image.Clone(rect, Argb);
            }
            catch (OutOfMemoryException)
            {
                // GDI+ reports formats it cannot convert this way; drawing works for those
                var copy = new Bitmap(image.Width, image.Height, Argb);
                using Graphics g = Graphics.FromImage(copy);
                g.DrawImage(image, rect);   // explicit size: no scaling by the DPI of the file
                return copy;
            }
        }

        /// <summary>Pixels as bytes B, G, R, A, B, G, R, A, ..., rows from top to bottom, no padding.</summary>
        public static byte[] ToBytes(Bitmap image)
        {
            var rect = new Rectangle(0, 0, image.Width, image.Height);
            BitmapData data = image.LockBits(rect, ImageLockMode.ReadOnly, Argb);
            try
            {
                int row = rect.Width * 4;
                var pixels = new byte[row * rect.Height];
                for (int y = 0; y < rect.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * row, row);
                return pixels;
            }
            finally
            {
                image.UnlockBits(data);
            }
        }

        /// <summary>A new 32 bpp image from bytes B, G, R, A, ...</summary>
        public static Bitmap FromBytes(byte[] pixels, int width, int height)
        {
            var image = new Bitmap(width, height, Argb);
            WriteBytes(image, new Rectangle(0, 0, width, height), pixels);
            return image;
        }

        /// <summary>Replaces the pixels inside rect with bytes B, G, R, A, ... (rect.Width * rect.Height * 4 of them).</summary>
        public static void WriteBytes(Bitmap image, Rectangle rect, byte[] pixels)
        {
            BitmapData data = image.LockBits(rect, ImageLockMode.WriteOnly, Argb);
            try
            {
                int row = rect.Width * 4;
                for (int y = 0; y < rect.Height; y++)
                    Marshal.Copy(pixels, y * row, data.Scan0 + y * data.Stride, row);
            }
            finally
            {
                image.UnlockBits(data);
            }
        }
    }
}
