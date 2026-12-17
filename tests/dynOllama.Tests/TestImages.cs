using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json.Nodes;
using DynamoServices;

namespace dynOllama.Tests;

/// <summary>
/// The test picture shared with the Python prototype tests (a facade with five windows and a door) and helpers to
/// read pixels and answers.
/// </summary>
internal static class TestImages
{
    public const int W = 1200, H = 800;

    public static readonly Rectangle[] WindowBoxes =
    {
        Box(270, 320, 390, 430), Box(540, 320, 660, 430), Box(810, 320, 930, 430), Box(270, 500, 390, 610), Box(810, 500, 930, 610),
    };

    public static readonly Rectangle Door = Box(545, 520, 655, 700);

    public static readonly Color Red = Color.FromArgb(230, 25, 75), Blue = Color.FromArgb(0, 120, 200);

    private static Rectangle Box(int x1, int y1, int x2, int y2) => Rectangle.FromLTRB(x1, y1, x2, y2);

    /// <summary>The facade, drawn at 1200 x 800 and scaled to the size asked for.</summary>
    public static Bitmap Facade(int width = W, int height = H)
    {
        var b = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(b))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(232, 240, 248));
            using (var grass = new SolidBrush(Color.FromArgb(120, 150, 90)))
                g.FillRectangle(grass, 0, 700, W, 100);
            using (var wall = new SolidBrush(Color.FromArgb(226, 206, 176)))
                g.FillRectangle(wall, 200, 250, 800, 450);
            using (var edge = new Pen(Color.FromArgb(90, 70, 50), 4f))
                g.DrawRectangle(edge, 200, 250, 800, 450);
            using (var roof = new SolidBrush(Color.FromArgb(150, 70, 50)))
                g.FillPolygon(roof, new[] { new Point(170, 250), new Point(600, 90), new Point(1030, 250) });
            using var glass = new SolidBrush(Color.FromArgb(140, 190, 230));
            using var frame = new Pen(Color.White, 8f);
            using var bar = new Pen(Color.White, 6f);
            foreach (Rectangle r in WindowBoxes)
            {
                g.FillRectangle(glass, r);
                g.DrawRectangle(frame, r);
                g.DrawLine(bar, (r.Left + r.Right) / 2, r.Top, (r.Left + r.Right) / 2, r.Bottom);
            }
            using (var wood = new SolidBrush(Color.FromArgb(110, 70, 40)))
                g.FillRectangle(wood, Door);
            g.FillEllipse(Brushes.Gold, Door.Right - 30, (Door.Top + Door.Bottom) / 2, 12, 12);
        }
        if (width == W && height == H)
            return b;
        using (b)
            return new Bitmap(b, width, height);
    }

    /// <summary>A box as fractions 0-1 of the facade size: x1, y1, x2, y2.</summary>
    public static double[] Frac(Rectangle r) => new[] { (double)r.Left / W, (double)r.Top / H, (double)r.Right / W, (double)r.Bottom / H };

    /// <summary>
    /// Fractions x, y (in pairs) as a model writes them: 0-1000 with x first (Qwen), 0-1000 with y first (Gemma) or
    /// left as fractions.
    /// </summary>
    public static JsonArray Scaled(IReadOnlyList<double> values, string model)
    {
        var result = new JsonArray();
        for (int i = 0; i < values.Count; i += 2)
        {
            double x = values[i], y = values[i + 1];
            if (model == "qwen-fractions")
            {
                result.Add(x);
                result.Add(y);
                continue;
            }
            (double first, double second) = model.Contains("gemma") ? (y, x) : (x, y);
            result.Add((int)Math.Round(first * 1000, MidpointRounding.ToEven));
            result.Add((int)Math.Round(second * 1000, MidpointRounding.ToEven));
        }
        return result;
    }

    public static Bitmap Decode(string base64)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(base64));
        using var image = new Bitmap(stream);
        return new Bitmap(image);
    }

    public static bool IsPng(string base64)
    {
        byte[] data = Convert.FromBase64String(base64);
        return data.Length > 8 && data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G';
    }

    public static (int R, int G, int B) Px(Bitmap b, int x, int y)
    {
        Color c = b.GetPixel(x, y);
        return (c.R, c.G, c.B);
    }

    public static bool Near((int R, int G, int B) a, (int R, int G, int B) b, int tolerance = 40) =>
        Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

    public static bool Near((int R, int G, int B) a, Color b, int tolerance = 40) => Near(a, (b.R, b.G, b.B), tolerance);
}

/// <summary>Collects the warnings the nodes send to Dynamo while it is alive.</summary>
internal sealed class Warnings : IDisposable
{
    private readonly List<string> messages = new();

    public Warnings() => LogWarningMessageEvents.LogWarningMessage += Collect;

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (messages)
                return messages.ToList();
        }
    }

    public void Dispose() => LogWarningMessageEvents.LogWarningMessage -= Collect;

    private void Collect(LogWarningMessageEventArgs args)
    {
        lock (messages)
            messages.Add(args.message);
    }
}

/// <summary>
/// The node tests catch warnings through one static Dynamo event, so the classes that call nodes run one after
/// another, never in parallel.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NodeTestCollection
{
    public const string Name = "Nodes";
}
