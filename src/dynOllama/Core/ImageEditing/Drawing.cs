using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;

namespace dynOllama.Core.ImageEditing
{
    /// <summary>
    /// Drawings on the image. Sizes follow the longer side of the image, so a drawing looks the same at any
    /// resolution. Default colors: highlight yellow, text black, everything else red.
    /// </summary>
    internal static class Drawing
    {
        /// <summary>Draws one operation; false when the operation is incomplete (e.g. a rectangle without a box).</summary>
        public static bool Draw(Graphics g, ImageOperation op, int width, int height)
        {
            int side = Math.Max(width, height);
            Color fallback = op.Kind switch
            {
                ImageOperationKind.Highlight => Color.Yellow,
                ImageOperationKind.Text => Color.Black,
                _ => Color.Red,
            };
            Color color = ColorText.Parse(op.Color, fallback);
            double given = op.Width is double w && w != 0 ? w : 3.0;   // width 1-20 in the prompt, default 3
            float penWidth = (float)Math.Max(2.0, given * side / 1000.0);
            PointF[] xy = op.Points.Select(p => new PointF((float)(p.X * width), (float)(p.Y * height))).ToArray();

            switch (op.Kind)
            {
                case ImageOperationKind.Rectangle:
                case ImageOperationKind.Ellipse:
                case ImageOperationKind.Highlight:
                case ImageOperationKind.Label:
                {
                    if (op.Box == null)
                        return false;
                    Rectangle rect = ImageEditor.PixelRect(op.Box.Value, width, height);
                    if (op.Kind == ImageOperationKind.Highlight)
                    {
                        using SolidBrush marker = Tinted(color, 90);
                        g.FillRectangle(marker, rect);
                        return true;
                    }
                    bool ellipse = op.Kind == ImageOperationKind.Ellipse;
                    if (op.Fill)
                    {
                        using SolidBrush fill = Tinted(color, 70);
                        if (ellipse)
                            g.FillEllipse(fill, rect);
                        else
                            g.FillRectangle(fill, rect);
                    }
                    using (Pen pen = MakePen(color, penWidth))
                    {
                        if (ellipse)
                            g.DrawEllipse(pen, rect);
                        else
                            g.DrawRectangle(pen, rect);
                    }
                    if (op.Kind == ImageOperationKind.Label)
                    {
                        using var font = new Font("Segoe UI", (float)Math.Max(12, Math.Round(side / 45.0)), FontStyle.Bold, GraphicsUnit.Pixel);
                        DrawTag(g, op.Text.Length > 0 ? op.Text : "?", font, color, rect.X, rect.Y, width);
                    }
                    return true;
                }
                case ImageOperationKind.Line:
                case ImageOperationKind.Arrow:
                {
                    if (xy.Length < 2)
                        return false;
                    if (op.Kind == ImageOperationKind.Arrow)
                    {
                        // filled head at the last point; the line stops at the base of the head
                        PointF tip = xy[^1], before = xy[^2];
                        double dx = tip.X - before.X, dy = tip.Y - before.Y;
                        double length = Math.Sqrt(dx * dx + dy * dy);
                        if (length == 0)
                            length = 1.0;
                        double ux = dx / length, uy = dy / length;
                        double head = Math.Max(penWidth * 4.0, side * 0.02);
                        var headBase = new PointF((float)(tip.X - ux * head), (float)(tip.Y - uy * head));
                        double wing = head * 0.55;
                        using (SolidBrush brush = Tinted(color, 255))
                        {
                            g.FillPolygon(brush, new[]
                            {
                                tip,
                                new PointF((float)(headBase.X - uy * wing), (float)(headBase.Y + ux * wing)),
                                new PointF((float)(headBase.X + uy * wing), (float)(headBase.Y - ux * wing)),
                            });
                        }
                        xy[^1] = headBase;
                    }
                    using (Pen pen = MakePen(color, penWidth))
                        g.DrawLines(pen, xy);
                    return true;
                }
                case ImageOperationKind.Polygon:
                {
                    if (xy.Length < 3)
                        return false;
                    if (op.Fill)
                    {
                        using SolidBrush fill = Tinted(color, 70);
                        g.FillPolygon(fill, xy);
                    }
                    using (Pen pen = MakePen(color, penWidth))
                        g.DrawPolygon(pen, xy);
                    return true;
                }
                case ImageOperationKind.Text:
                {
                    if (xy.Length == 0 || op.Text.Length == 0)
                        return false;
                    // amount 5-100 = size, default 25
                    double size = Math.Max(10.0, side * Math.Clamp(op.Amount ?? 25.0, 5.0, 100.0) / 1000.0);
                    using var font = new Font("Segoe UI", (float)size, FontStyle.Bold, GraphicsUnit.Pixel);
                    DrawText(g, op.Text, font, color, xy[0].X, xy[0].Y, width, height);
                    return true;
                }
                case ImageOperationKind.Point:
                {
                    if (xy.Length == 0)
                        return false;
                    float radius = (float)Math.Max(4.0, side * 0.008);
                    using var font = new Font("Segoe UI", (float)Math.Max(12, Math.Round(side / 50.0)), FontStyle.Bold, GraphicsUnit.Pixel);
                    using Pen outline = MakePen(Color.White, Math.Max(1.5f, radius / 3f));
                    using SolidBrush dot = Tinted(color, 255);
                    foreach (PointF p in xy)
                    {
                        g.FillEllipse(dot, p.X - radius, p.Y - radius, 2 * radius, 2 * radius);
                        g.DrawEllipse(outline, p.X - radius, p.Y - radius, 2 * radius, 2 * radius);
                        if (op.Text.Length > 0)
                            DrawText(g, op.Text, font, color, p.X + radius + 4, p.Y - font.Size * 0.7f, width, height);
                    }
                    return true;
                }
                default:
                    return false;
            }
        }

        /// <summary>
        /// Name tag: text on a strip of the given color above the point (x, y), or below it at the top edge of the
        /// image. Shared by the label operation and MarkObjects.
        /// </summary>
        public static void DrawTag(Graphics g, string text, Font font, Color color, float x, float y, int imageWidth)
        {
            SizeF size = g.MeasureString(text, font);
            int w = (int)size.Width + 6, h = (int)size.Height + 2;
            int left = Math.Max(0, Math.Min((int)x, imageWidth - w));
            int top = (int)y >= h ? (int)y - h : (int)y;
            using (SolidBrush brush = Tinted(color, 255))
                g.FillRectangle(brush, left, top, w, h);
            g.DrawString(text, font, Brushes.White, left + 3, top + 1);
        }

        /// <summary>Text on a half-transparent background that contrasts with the text color, kept inside the image.</summary>
        private static void DrawText(Graphics g, string text, Font font, Color color, float x, float y, int width, int height)
        {
            SizeF size = g.MeasureString(text, font);
            float w = size.Width + 8f, h = size.Height + 4f;
            x = Math.Max(0f, Math.Min(x, width - w));
            y = Math.Max(0f, Math.Min(y, height - h));
            bool dark = color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 140;
            Color background = dark ? Color.FromArgb(255, 255, 255) : Color.FromArgb(0, 0, 0);
            using (SolidBrush brush = Tinted(background, 170))
                g.FillRectangle(brush, x, y, w, h);
            using (var brush = new SolidBrush(color))
                g.DrawString(text, font, brush, x + 4, y + 2);
        }

        private static Pen MakePen(Color color, float width) => new(color, width)
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };

        private static SolidBrush Tinted(Color color, int alpha) => new(Color.FromArgb(alpha, color.R, color.G, color.B));
    }
}
