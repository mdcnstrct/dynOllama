using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text.Json.Nodes;
using dynOllama.Core.ImageEditing;
using static dynOllama.Tests.TestImages;

namespace dynOllama.Tests;

/// <summary>
/// The Vision nodes against a stand-in Ollama server, with the checks of the Python prototype tests: the request,
/// scaling, coordinate formats, every image operation on pixels and the messages.
/// </summary>
[Collection(NodeTestCollection.Name)]
public class VisionNodeTests : IDisposable
{
    private readonly FakeOllamaServer server = new();
    private readonly Bitmap img = Facade();

    public void Dispose()
    {
        server.Dispose();
        img.Dispose();
    }

    private static string Fails(Action action) => Assert.Throws<Exception>(action).Message;

    private static JsonArray Json(params double[] values) => new(values.Select(v => (JsonNode)v).ToArray());

    private static JsonObject Op(string name, double[]? box = null, double[][]? points = null, params (string Key, JsonNode Value)[] fields)
    {
        var op = new JsonObject { ["op"] = name };
        if (box != null)
            op["box"] = Json(box);
        if (points != null)
            op["points"] = new JsonArray(points.Select(p => (JsonNode)Json(p)).ToArray());
        foreach ((string key, JsonNode value) in fields)
            op[key] = value;
        return op;
    }

    // ------------------------------------------------------------------ image to text

    [Fact]
    public void ImageToText_DoesNothingWhileRunIsFalse()
    {
        Assert.Equal("", Vision.ImageToText(img, "Describe", host: server.Host));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void ImageToText_SendsOneScaledPngAndTheQuestion()
    {
        using Bitmap big = Facade(3000, 2000);
        string answer = Vision.ImageToText(big, "What is this?", run: true, host: server.Host);

        Assert.Equal("I see an image of 1024 x 683 px. Question: What is this?", answer);
        JsonObject request = server.Last("/api/chat");
        Assert.Equal("qwen3.5:9b", (string?)request["model"]);
        Assert.False((bool)request["stream"]!);
        Assert.False((bool)request["think"]!);
        Assert.Equal("""{"num_ctx":8192}""", request["options"]!.ToJsonString());
        Assert.Null(request["format"]);
        JsonArray images = request["messages"]![0]!["images"]!.AsArray();
        Assert.Single(images);
        Assert.True(IsPng((string)images[0]!));
    }

    [Fact]
    public void ImageToText_WithoutAPromptAsksForADescription()
    {
        Vision.ImageToText(img, "", " gemma4:12b ", run: true, host: server.Host);
        JsonObject request = server.Last("/api/chat");
        Assert.Equal("gemma4:12b", (string?)request["model"]);
        Assert.StartsWith("Describe in detail", (string?)request["messages"]![0]!["content"]);
    }

    [Fact]
    public void ImageToText_NeverEnlargesASmallImage()
    {
        using var small = new Bitmap(img, 600, 400);
        Assert.Contains("600 x 400", Vision.ImageToText(small, "Q", run: true, host: server.Host));
        Assert.Contains("1536 x 1024", Vision.ImageToText(Facade(3000, 2000), "Q", run: true, maxSide: 1536, host: server.Host));
    }

    [Fact]
    public void ImageToText_SendsTransparentAreasAsWhite()
    {
        using var clear = new Bitmap(400, 300, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(clear))
        {
            g.Clear(Color.Transparent);
            g.FillEllipse(Brushes.Red, 100, 50, 200, 200);
        }
        Vision.ImageToText(clear, "Q", run: true, host: server.Host);
        using Bitmap sent = Decode((string)server.Last("/api/chat")["messages"]![0]!["images"]![0]!);
        Assert.Equal((255, 255, 255), Px(sent, 2, 2));
    }

    [Fact]
    public void ImageToText_ThinkingGetsALargerContext()
    {
        Vision.ImageToText(img, "Q", run: true, think: true, host: server.Host);
        JsonObject request = server.Last("/api/chat");
        Assert.True((bool)request["think"]!);
        Assert.Equal("""{"num_ctx":16384}""", request["options"]!.ToJsonString());
    }

    [Fact]
    public void ImageToText_Messages()
    {
        Assert.StartsWith("No image on the image input.", Fails(() => Vision.ImageToText(null!, "Q", run: true, host: server.Host)));
        Assert.Contains("cannot see images", Fails(() => Vision.ImageToText(img, "Q", "llama3.2:latest", run: true, host: server.Host)));
        Assert.Contains("ollama pull unknown:1b", Fails(() => Vision.ImageToText(img, "Q", "unknown:1b", run: true, host: server.Host)));
        server.Answer = _ => "   ";
        Assert.StartsWith("The model returned an empty answer.", Fails(() => Vision.ImageToText(img, "Q", run: true, host: server.Host)));
        Assert.StartsWith("Cannot connect to Ollama", Fails(() => Vision.ImageToText(img, "Q", run: true, host: OllamaNodeTests.NoServer)));
    }

    // ------------------------------------------------------------------ mark objects

    /// <summary>The five windows and the door, as the model writes them for the box key of the request.</summary>
    private static string Objects(JsonObject request, bool repeat = false)
    {
        string model = (string)request["model"]!;
        string boxKey = request["format"]!["properties"]!["objects"]!["items"]!["properties"]!.AsObject().First().Key;
        var boxes = WindowBoxes.Select(w => ("window", w)).Append(("door", Door)).ToList();
        if (repeat)
            boxes.AddRange(boxes);
        var objects = new JsonArray(boxes
            .Select(b => (JsonNode)new JsonObject { [boxKey] = Scaled(Frac(b.Item2), model), ["label"] = b.Item1 })
            .ToArray());
        return new JsonObject { ["objects"] = objects }.ToJsonString();
    }

    [Fact]
    public void MarkObjects_ReturnsACopyWhileRunIsFalse()
    {
        Dictionary<string, object> result = Vision.MarkObjects(img, "windows", host: server.Host);
        var copy = Assert.IsType<Bitmap>(result["image"]);
        Assert.NotSame(img, copy);
        Assert.Equal(img.Size, copy.Size);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("qwen3.5:9b", "bbox_2d")]
    [InlineData("gemma4:12b", "box_2d")]
    [InlineData("qwen-fractions", "bbox_2d")]
    [InlineData("repeats", "bbox_2d")]
    public void MarkObjects_DrawsTheBoxesInEveryCoordinateFormat(string model, string boxKey)
    {
        server.Answer = request => Objects(request, repeat: model == "repeats");
        Dictionary<string, object> result = Vision.MarkObjects(img, "windows and doors", model, run: true, host: server.Host);

        JsonObject request = server.Last("/api/chat");
        Assert.Equal($"""["{boxKey}","label"]""", request["format"]!["properties"]!["objects"]!["items"]!["required"]!.ToJsonString());
        Assert.False((bool)request["think"]!);
        Assert.Contains("windows and doors", (string?)request["messages"]![0]!["content"]);

        using var image = Assert.IsType<Bitmap>(result["image"]);
        Assert.Equal(img.Size, image.Size);
        foreach ((Rectangle r, Color color) in WindowBoxes.Select(w => (w, Red)).Append((Door, Blue)))
            foreach ((int x, int y) in new[] { ((r.Left + r.Right) / 2, r.Bottom), (r.Left, (r.Top + r.Bottom) / 2), (r.Right, (r.Top + r.Bottom) / 2) })
                Assert.True(Near(Px(image, x, y), color), $"{model} at {x},{y}: {Px(image, x, y)}");

        Assert.Equal(new[] { "window", "window", "window", "window", "window", "door" }, Assert.IsType<List<string>>(result["labels"]));
        List<double> door = Assert.IsType<List<List<double>>>(result["boxes"])[5];
        Assert.Equal(Frac(Door), door.ToArray(), (a, b) => Math.Abs(a - b) < 0.001);
    }

    [Fact]
    public void MarkObjects_QwenAndGemmaGiveTheSamePicture()
    {
        server.Answer = request => Objects(request);
        using var qwen = (Bitmap)Vision.MarkObjects(img, "x", "qwen3.5:9b", run: true, host: server.Host)["image"];
        using var gemma = (Bitmap)Vision.MarkObjects(img, "x", "gemma4:12b", run: true, host: server.Host)["image"];
        for (int x = 0; x < W; x += 37)
            for (int y = 0; y < H; y += 37)
                Assert.Equal(Px(qwen, x, y), Px(gemma, x, y));
    }

    [Fact]
    public void MarkObjects_Messages()
    {
        using var warnings = new Warnings();
        server.Answer = _ => """{"objects": []}""";
        Dictionary<string, object> result = Vision.MarkObjects(img, "elephants", run: true, host: server.Host);
        Assert.Empty(Assert.IsType<List<string>>(result["labels"]));
        Assert.Contains("Not found: elephants", warnings.Messages);

        server.Answer = request => Objects(request)[..25];
        Assert.Contains("valid JSON", Fails(() => Vision.MarkObjects(img, "x", run: true, host: server.Host)));
        Assert.Contains("cannot see images", Fails(() => Vision.MarkObjects(img, "x", "llama3.2:latest", run: true, host: server.Host)));
        Assert.StartsWith("No image on the image input.", Fails(() => Vision.MarkObjects(null!, "x", run: true, host: server.Host)));
    }

    // ------------------------------------------------------------------ image to image

    /// <summary>The plan and the operations, as the model writes them for the coordinate format of the request.</summary>
    private static string Operations(JsonObject request, string plan, IEnumerable<JsonObject> operations, params string[] notPossible)
    {
        string model = (string)request["model"]!;
        JsonNode opProperties = request["format"]!["properties"]!["operations"]!["items"]!["properties"]!;
        string boxKey = opProperties["box_2d"] != null ? "box_2d" : "bbox_2d";
        var items = new JsonArray();
        foreach (JsonObject op in operations)
        {
            var item = new JsonObject();
            foreach ((string key, JsonNode? value) in op)
            {
                if (key == "box")
                    item[boxKey] = Scaled(value!.AsArray().Select(v => (double)v!).ToList(), model);
                else if (key == "points")
                    item["points"] = new JsonArray(value!.AsArray().Select(p => (JsonNode)Scaled(p!.AsArray().Select(v => (double)v!).ToList(), model)).ToArray());
                else
                    item[key] = value?.DeepClone();
            }
            items.Add(item);
        }
        return new JsonObject
        {
            ["not_possible"] = new JsonArray(notPossible.Select(n => (JsonNode)n).ToArray()),
            ["plan"] = plan,
            ["operations"] = items,
        }.ToJsonString();
    }

    private Bitmap Edit(IEnumerable<JsonObject> operations, string model = "qwen3.5:9b", Bitmap? image = null, bool showPlan = false,
        string plan = "test plan", string prompt = "do it") =>
        (Bitmap)EditResult(operations, model, image, showPlan, plan, prompt)["image"];

    private Dictionary<string, object> EditResult(IEnumerable<JsonObject> operations, string model = "qwen3.5:9b", Bitmap? image = null,
        bool showPlan = false, string plan = "test plan", string prompt = "do it", params string[] notPossible)
    {
        List<JsonObject> ops = operations.ToList();
        server.Answer = request => Operations(request, plan, ops, notPossible);
        return Vision.ImageToImage(image ?? img, prompt, model, run: true, showPlan: showPlan, host: server.Host);
    }

    private static readonly (int X, int Y)[] Samples = { (100, 100), (600, 200), (300, 360), (600, 600), (50, 750) };

    [Fact]
    public void ImageToImage_ReturnsACopyWhileRunIsFalse()
    {
        Dictionary<string, object> result = Vision.ImageToImage(img, "x", host: server.Host);
        var copy = Assert.IsType<Bitmap>(result["image"]);
        Assert.NotSame(img, copy);
        Assert.Equal(img.Size, copy.Size);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void ImageToImage_AsksForTheCoordinateOrderOfTheModel()
    {
        Edit(new[] { Op("grayscale") }).Dispose();
        JsonObject request = server.Last("/api/chat");
        Assert.Contains("bbox_2d is [x_min, y_min, x_max, y_max], points are [[x, y], ...]", (string?)request["messages"]![0]!["content"]);
        Assert.Equal("grayscale", (string?)request["format"]!["properties"]!["operations"]!["items"]!["properties"]!["op"]!["enum"]![0]);
        Assert.False((bool)request["think"]!);
        Assert.Equal(0.2, (double)request["options"]!["temperature"]!);
        Assert.Equal(0, (double)request["options"]!["presence_penalty"]!);

        Edit(new[] { Op("grayscale") }, model: "gemma4:12b").Dispose();
        Assert.Contains("box_2d is [y_min, x_min, y_max, x_max], points are [[y, x], ...]",
            (string?)server.Last("/api/chat")["messages"]![0]!["content"]);
    }

    [Fact]
    public void ImageToImage_Filters()
    {
        using (Bitmap o = Edit(new[] { Op("grayscale") }))
            foreach ((int x, int y) in Samples)
            {
                (int r, int g, int b) = Px(o, x, y);
                Assert.True(Math.Abs(r - g) <= 2 && Math.Abs(g - b) <= 2, $"grayscale at {x},{y}");
            }
        using (Bitmap o = Edit(new[] { Op("grayscale", box: new[] { 0, 0, 0.5, 1 }) }))
        {
            Assert.Single(new[] { Px(o, 300, 360).R, Px(o, 300, 360).G, Px(o, 300, 360).B }.Distinct());
            Assert.Equal(Px(img, 900, 360), Px(o, 900, 360));
        }
        using (Bitmap o = Edit(new[] { Op("invert") }))
            Assert.All(Samples, s => Assert.True(Near(Px(o, s.X, s.Y), Map(Px(img, s.X, s.Y), v => 255 - v), 2)));
        using (Bitmap o = Edit(new[] { Op("brightness", fields: ("amount", 50)) }))
            Assert.All(Samples, s => Assert.True(Near(Px(o, s.X, s.Y), Map(Px(img, s.X, s.Y), v => Math.Min(255, v + 127.5)), 2)));
        using (Bitmap o = Edit(new[] { Op("contrast", fields: ("amount", 50)) }))
            Assert.All(Samples, s => Assert.True(Near(Px(o, s.X, s.Y), Map(Px(img, s.X, s.Y), v => Math.Clamp((v - 128) * 1.5 + 128, 0, 255)), 2)));
        using (Bitmap o = Edit(new[] { Op("black_white") }))
            for (int x = 0; x < W; x += 23)
                for (int y = 0; y < H; y += 23)
                {
                    (int r, int g, int b) = Px(o, x, y);
                    Assert.True(new[] { r, g, b }.All(v => v == 0 || v == 255), $"black and white at {x},{y}");
                }
        using (Bitmap o = Edit(new[] { Op("sepia") }))
        {
            (int r, int g, int b) = Px(o, 100, 100);
            Assert.True(r > g && g > b, $"sepia {Px(o, 100, 100)}");
        }
        using (Bitmap o = Edit(new[] { Op("blur", box: Frac(Rectangle.FromLTRB(250, 300, 410, 450)), fields: ("amount", 80)) }))
        {
            Assert.NotEqual(Px(img, 330, 322), Px(o, 330, 322));
            Assert.Equal(Px(img, 600, 375), Px(o, 600, 375));
        }
        using (Bitmap o = Edit(new[] { Op("pixelate", box: Frac(Rectangle.FromLTRB(200, 250, 1000, 700)), fields: ("amount", 60)) }))
        {
            int changed = 0;
            for (int x = 200; x < 1000; x += 7)
                for (int y = 250; y < 700; y += 7)
                    changed += Px(o, x, y) != Px(img, x, y) ? 1 : 0;
            Assert.True(changed > 1000, $"pixelate changed {changed}");
            Assert.Equal(Px(img, 100, 100), Px(o, 100, 100));
            int colors = Enumerable.Range(200, 800).Select(x => Px(o, x, 400)).Distinct().Count();
            Assert.True(colors <= 11, $"pixelate colors in a row {colors}");   // crisp blocks
            Assert.Equal(Px(o, 201, 400), Px(o, 205, 400));
        }
        using (Bitmap o = Edit(new[] { Op("tint", fields: new (string, JsonNode)[] { ("color", "blue"), ("amount", 50) }) }))
            Assert.True(Px(o, 100, 100).B > Px(o, 100, 100).R + 60, $"tint {Px(o, 100, 100)}");
    }

    private static (int, int, int) Map((int R, int G, int B) c, Func<int, double> f) =>
        ((int)Math.Round(f(c.R)), (int)Math.Round(f(c.G)), (int)Math.Round(f(c.B)));

    [Fact]
    public void ImageToImage_Drawings()
    {
        double[] door = Frac(Door);
        (int, int, int) red = (255, 0, 0);
        using (Bitmap o = Edit(new[] { Op("rectangle", door, fields: new (string, JsonNode)[] { ("color", "red"), ("width", 4) }) }))
        {
            Assert.True(Near(Px(o, 600, 700), red));
            Assert.Equal(Px(img, 600, 610), Px(o, 600, 610));
        }
        using (Bitmap o = Edit(new[] { Op("rectangle", door, fields: new (string, JsonNode)[] { ("color", "#00ff00"), ("fill", true) }) }))
            Assert.True(Px(o, 600, 610).G > Px(img, 600, 610).G + 40);
        using (Bitmap o = Edit(new[] { Op("ellipse", door, fields: ("color", "lightblue")) }))
        {
            Assert.True(Near(Px(o, 545, 610), (173, 216, 230)));
            Assert.Equal(Px(img, 547, 522), Px(o, 547, 522));
        }
        using (Bitmap o = Edit(new[] { Op("highlight", door) }))
            Assert.True(Px(o, 600, 610).R > Px(img, 600, 610).R + 30 && Px(o, 600, 610).B < 60);
        using (Bitmap o = Edit(new[] { Op("label", door, fields: new (string, JsonNode)[] { ("text", "door"), ("color", "red") }) }))
            Assert.True(Near(Px(o, 600, 700), red) && Near(Px(o, 548, 505), red));
        using (Bitmap o = Edit(new[] { Op("line", points: new[] { new[] { 0.1, 0.9 }, new[] { 0.9, 0.9 } }, fields: new (string, JsonNode)[] { ("color", "red"), ("width", 5) }) }))
        {
            Assert.True(Near(Px(o, 600, 720), red));
            Assert.Equal(Px(img, 600, 760), Px(o, 600, 760));
        }
        using (Bitmap o = Edit(new[] { Op("arrow", points: new[] { new[] { 0.9, 0.1 }, new[] { 0.55, 0.6 } }, fields: new (string, JsonNode)[] { ("color", "red"), ("width", 5) }) }))
            Assert.True(Near(Px(o, 669, 472), red) && Near(Px(o, 1000, 156), red), $"arrow {Px(o, 669, 472)} {Px(o, 1000, 156)}");
        using (Bitmap o = Edit(new[] { Op("polygon", points: new[] { new[] { 0.2, 0.3 }, new[] { 0.5, 0.1 }, new[] { 0.8, 0.3 } }, fields: new (string, JsonNode)[] { ("color", "red"), ("fill", true) }) }))
            Assert.True(Px(o, 600, 200).R > Px(img, 600, 200).R + 20 && Near(Px(o, 240, 240), red));
        using (Bitmap o = Edit(new[] { Op("text", points: new[] { new[] { 0.05, 0.05 } }, fields: new (string, JsonNode)[] { ("text", "Entrance"), ("color", "red"), ("amount", 40) }) }))
        {
            int reds = 0;
            for (int x = 60; x < 400; x += 2)
                for (int y = 40; y < 110; y += 2)
                    reds += Near(Px(o, x, y), red, 60) ? 1 : 0;
            Assert.True(reds > 50, $"text red pixels {reds}");
        }
        using (Bitmap o = Edit(new[] { Op("point", points: new[] { new[] { 0.5, 0.5 }, new[] { 0.25, 0.25 } }, fields: new (string, JsonNode)[] { ("color", "red"), ("text", "here") }) }))
            Assert.True(Near(Px(o, 600, 400), red) && Near(Px(o, 300, 200), red));
    }

    [Fact]
    public void ImageToImage_CropRotateAndFlipComeLast()
    {
        double[] front = Frac(Rectangle.FromLTRB(200, 250, 1000, 700));
        using (Bitmap o = Edit(new[] { Op("crop", front) }))
        {
            Assert.Equal(new Size(800, 450), o.Size);
            Assert.Equal(Px(img, 210, 260), Px(o, 10, 10));
        }
        // drawings use the coordinates of the original image, the crop is applied after them
        using (Bitmap o = Edit(new[] { Op("crop", front), Op("rectangle", Frac(Door), fields: ("color", "red")) }))
            Assert.True(Near(Px(o, 545 - 200, 610 - 250), (255, 0, 0)));
        using (Bitmap o = Edit(new[] { Op("rotate", fields: ("amount", 90)) }))
        {
            Assert.Equal(new Size(H, W), o.Size);
            Assert.Equal(Px(img, 300, H - 1 - 100), Px(o, 100, 300));
        }
        using (Bitmap o = Edit(new[] { Op("rotate", fields: ("amount", -90)) }))
        {
            Assert.Equal(new Size(H, W), o.Size);
            Assert.Equal(Px(img, W - 1 - 300, 100), Px(o, 100, 300));
        }
        using (Bitmap o = Edit(new[] { Op("flip_horizontal") }))
            Assert.Equal(Px(img, W - 1 - 100, 300), Px(o, 100, 300));
        using (Bitmap o = Edit(new[] { Op("flip_vertical") }))
            Assert.Equal(Px(img, 100, H - 1 - 300), Px(o, 100, 300));
    }

    [Fact]
    public void ImageToImage_QwenGemmaAndFractionsGiveTheSameResult()
    {
        JsonObject[] mixed =
        {
            Op("grayscale", box: new[] { 0, 0, 0.5, 1 }),
            Op("rectangle", Frac(Door), fields: ("color", "red")),
            Op("arrow", points: new[] { new[] { 0.9, 0.1 }, new[] { 0.55, 0.6 } }, fields: ("color", "blue")),
            Op("point", points: new[] { new[] { 0.3, 0.7 } }, fields: ("color", "green")),
        };
        Dictionary<string, object> a = EditResult(mixed, "qwen3.5:9b"), b = EditResult(mixed, "gemma4:12b"), c = EditResult(mixed, "qwen-fractions");
        using Bitmap qwen = (Bitmap)a["image"], gemma = (Bitmap)b["image"], fractions = (Bitmap)c["image"];
        for (int x = 0; x < W; x += 29)
            for (int y = 0; y < H; y += 29)
            {
                Assert.Equal(Px(qwen, x, y), Px(gemma, x, y));
                Assert.Equal(Px(qwen, x, y), Px(fractions, x, y));
            }
        // the operations output is the same too: fractions 0-1, x first (a model that answers in fractions gives
        // more decimals than one that answers in 0-1000)
        Assert.Equal(a["operations"], b["operations"]);
        Assert.Equal("[0,0,0.5,1]", JsonNode.Parse((string)a["operations"])![0]!["box"]!.ToJsonString());
    }

    [Fact]
    public void ImageToImage_PlanStripAndNotes()
    {
        using var warnings = new Warnings();

        // showPlan adds a strip with the plan under the image; text in any language must render
        Dictionary<string, object> shown = EditResult(new[] { Op("grayscale") }, showPlan: true, plan: "Zamieniam obraz na czarno-bia\u0142y.");
        using (var o = (Bitmap)shown["image"])
        {
            Assert.True(o.Height > H, "strip under the image");
            Assert.True(Near(Px(o, 5, o.Height - 3), (45, 45, 48), 3), $"strip color {Px(o, 5, o.Height - 3)}");
        }
        Assert.Equal("Zamieniam obraz na czarno-bia\u0142y.", shown["plan"]);
        Assert.Empty(warnings.Messages);

        // without showPlan and with everything done: no strip
        using (Bitmap o = Edit(new[] { Op("grayscale") }))
            Assert.Equal(H, o.Height);

        // no operations, or only incomplete ones: a strip and a warning that nothing changed
        using (Bitmap o = Edit(Array.Empty<JsonObject>()))
            Assert.True(o.Height > H);
        using (Bitmap o = Edit(new[] { Op("rectangle"), Op("line", points: new[] { new[] { 0.1, 0.1 } }), Op("text", points: new[] { new[] { 0.1, 0.1 } }) }))
            Assert.True(o.Height > H);
        Assert.Equal(2, warnings.Messages.Count(m => m == "No changes made. test plan"));

        // a part of the request that is not possible is noted under the image and in a warning
        Dictionary<string, object> partly = EditResult(new[] { Op("grayscale") }, prompt: "grayscale and add a cat", notPossible: "Painting a cat.");
        using (var o = (Bitmap)partly["image"])
            Assert.True(o.Height > H);
        Assert.Equal(new[] { "Painting a cat." }, Assert.IsType<List<string>>(partly["notPossible"]));
        Assert.Contains("Only part of the request was done. Not possible with drawing and filter operations: Painting a cat.", warnings.Messages);
    }

    [Fact]
    public void ImageToImage_Messages()
    {
        Assert.StartsWith("Write in the prompt input what to do with the image",
            Fails(() => Vision.ImageToImage(img, "  ", run: true, host: server.Host)));
        Assert.Contains("cannot see images", Fails(() => Vision.ImageToImage(img, "x", "llama3.2:latest", run: true, host: server.Host)));
        server.Answer = request => Operations(request, "plan", new[] { Op("grayscale") })[..25];
        Assert.Contains("valid JSON", Fails(() => Vision.ImageToImage(img, "x", run: true, host: server.Host)));
        Assert.StartsWith("Cannot connect to Ollama", Fails(() => Vision.ImageToImage(img, "x", run: true, host: OllamaNodeTests.NoServer)));
    }

    [Fact]
    public void ImageToImage_EditsALargeImageQuickly()
    {
        using Bitmap big = Facade(3000, 2000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using Bitmap o = Edit(new[]
        {
            Op("grayscale"), Op("blur", box: new[] { 0.1, 0.1, 0.5, 0.5 }), Op("black_white", box: new[] { 0.5, 0, 1, 1 }),
            Op("label", box: new[] { 0.4, 0.6, 0.6, 0.9 }, fields: ("text", "door")),
        }, image: big);
        Assert.Equal(big.Size, o.Size);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
    }

    [Fact]
    public void Colors_NamesAndHexCodes()
    {
        Color fallback = Color.Black;
        Assert.Equal(Color.FromArgb(255, 255, 0, 0), ColorText.Parse("red", fallback));
        Assert.Equal(Color.FromArgb(255, 0, 255, 0), ColorText.Parse("#00FF00", fallback));
        Assert.Equal(Color.FromArgb(255, 0, 255, 0), ColorText.Parse("00ff00", fallback));
        Assert.Equal(Color.FromArgb(255, 173, 216, 230), ColorText.Parse("light blue", fallback));
        Assert.Equal(Color.Orange, ColorText.Parse("nonsense", Color.Orange));
        Assert.Equal(Color.Orange, ColorText.Parse(null!, Color.Orange));
    }
}
