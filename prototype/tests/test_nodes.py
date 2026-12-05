# Tests of all nodes against a fake Ollama server and a fake Revit API (pythonnet instead of Dynamo)
# Needs: Python 3, pythonnet 3 and Pillow; on Linux also Mono with libgdiplus. Run: python tests/test_nodes.py
# These checks are also the specification for the C# port (see PORTING.md).
import glob, io, json, os, subprocess, sys, tempfile, time, types
if os.name != "nt":
    os.environ.setdefault("PYTHONNET_RUNTIME", "mono")   # Linux and macOS: run .NET through Mono
import clr
clr.AddReference("System.Drawing")
from System.Drawing import Bitmap, Graphics, Color, Rectangle, SolidBrush, Pen, Point
from System.Drawing.Imaging import ImageFormat, PixelFormat
from System.Drawing.Drawing2D import SmoothingMode
from System.IO import FileInfo

HERE = os.path.dirname(os.path.abspath(__file__))
NODES = os.path.join(HERE, "..", "nodes")
TMP = tempfile.gettempdir()
FILES = {"models": "ollama_models.py", "text": "ollama_image_to_text.py", "mark": "ollama_mark_objects.py",
         "edit": "ollama_image_to_image.py", "view": "revit_active_view_image.py"}
CODE = {k: io.open(os.path.join(NODES, f), encoding="utf-8").read() for k, f in FILES.items()}
for name, code in CODE.items():
    assert chr(0x2014) not in code and chr(0x2013) not in code, "long dash in " + name
    assert "# PORT: node" in code and "# PORT: outputs" in code, "porting notes missing in " + name


def run(code, *inputs):
    scope = {"IN": list(inputs)}
    exec(code, scope)
    return scope["OUT"], scope


def fails(code, *inputs):
    try:
        run(code, *inputs)
    except ValueError as ex:
        return str(ex)
    raise AssertionError("no error raised")


def last():
    return json.load(open(os.path.join(TMP, "last_request.json"), encoding="utf-8"))


def px(b, x, y):
    c = b.GetPixel(int(x), int(y))
    return (c.R, c.G, c.B)


def near(a, b, tol=40):
    return all(abs(i - j) <= tol for i, j in zip(a, b))


# --- test picture: a facade with windows and a door ------------------------------------------
W, H = 1200, 800
WINDOWS = [(270, 320, 390, 430), (540, 320, 660, 430), (810, 320, 930, 430), (270, 500, 390, 610), (810, 500, 930, 610)]
DOOR = (545, 520, 655, 700)


def facade(width=W, height=H):
    b = Bitmap(W, H, PixelFormat.Format32bppArgb)
    g = Graphics.FromImage(b)
    g.SmoothingMode = SmoothingMode.AntiAlias
    g.Clear(Color.FromArgb(232, 240, 248))
    g.FillRectangle(SolidBrush(Color.FromArgb(120, 150, 90)), 0, 700, W, 100)
    g.FillRectangle(SolidBrush(Color.FromArgb(226, 206, 176)), 200, 250, 800, 450)
    g.DrawRectangle(Pen(Color.FromArgb(90, 70, 50), 4.0), 200, 250, 800, 450)
    g.FillPolygon(SolidBrush(Color.FromArgb(150, 70, 50)), [Point(170, 250), Point(600, 90), Point(1030, 250)])
    for x1, y1, x2, y2 in WINDOWS:
        g.FillRectangle(SolidBrush(Color.FromArgb(140, 190, 230)), x1, y1, x2 - x1, y2 - y1)
        g.DrawRectangle(Pen(Color.White, 8.0), x1, y1, x2 - x1, y2 - y1)
        g.DrawLine(Pen(Color.White, 6.0), (x1 + x2) // 2, y1, (x1 + x2) // 2, y2)
    x1, y1, x2, y2 = DOOR
    g.FillRectangle(SolidBrush(Color.FromArgb(110, 70, 40)), x1, y1, x2 - x1, y2 - y1)
    g.FillEllipse(SolidBrush(Color.Gold), x2 - 30, (y1 + y2) // 2, 12, 12)
    g.Dispose()
    return b if (width, height) == (W, H) else Bitmap(b, width, height)


def frac(box):
    return [box[0] / W, box[1] / H, box[2] / W, box[3] / H]


img = facade()
img.Save(os.path.join(TMP, "test_facade.png"), ImageFormat.Png)
json.dump([{"label": "window", "box": frac(b)} for b in WINDOWS] + [{"label": "door", "box": frac(DOOR)}],
          open(os.path.join(TMP, "mock_boxes.json"), "w"))
if os.path.exists(os.path.join(TMP, "mock_tags.json")):
    os.remove(os.path.join(TMP, "mock_tags.json"))

server = subprocess.Popen([sys.executable, os.path.join(HERE, "mock_ollama.py"), "11434"])
time.sleep(1.0)
try:
    # ============================== Ollama models ==============================
    out, _ = run(CODE["models"], False, False)
    assert out == ["gemma4:12b", "llama3.2:latest", "qwen3.5:9b"], out
    out, _ = run(CODE["models"], True)
    assert out == ["gemma4:12b", "llama3.2:latest", "qwen3.5:9b"], out
    out, _ = run(CODE["models"], True, True)
    assert out[2] == "qwen3.5:9b | 9.7B | 6.6 GB | completion, vision, tools, thinking", out
    assert out[1] == "llama3.2:latest | 3.2B | 2.0 GB | completion, tools", out
    json.dump([], open(os.path.join(TMP, "mock_tags.json"), "w"))
    out, _ = run(CODE["models"], True, True)
    assert out.startswith("No models installed"), out
    os.remove(os.path.join(TMP, "mock_tags.json"))
    print("models: names sorted, details with capabilities, empty list message: OK")

    # ============================== image to text ==============================
    out, _ = run(CODE["text"], img, "Describe", "", False)
    assert out.startswith("Set 'run' to True"), out
    assert "4 inputs" in run(CODE["text"], img, "Describe")[0]
    big = facade(3000, 2000)
    out, _ = run(CODE["text"], big, "What is this?", "", True)
    r = last()
    assert out == "I see an image of 1024 x 683 px. Question: What is this?", out
    assert r["model"] == "qwen3.5:9b" and r["stream"] is False and r["think"] is False, r
    assert r["options"] == {"num_ctx": 8192} and r["image_count"] == 1 and r["file_format"] == "PNG", r
    out, _ = run(CODE["text"], img, "", " gemma4:12b ", True)
    assert last()["model"] == "gemma4:12b" and last()["content"].startswith("Describe in detail"), last()
    path = os.path.join(TMP, "test_facade.png")
    assert "1024 x 683" in run(CODE["text"], '"%s"' % path, "Q", "", True)[0]
    os.rename(path, path + ".x"); os.rename(path + ".x", path)                 # the file is not locked
    assert "1024 x 683" in run(CODE["text"], FileInfo(path), "Q", "", True)[0]
    assert "600 x 400" in run(CODE["text"], Bitmap(img, 600, 400), "Q", "", True)[0]   # no upscaling
    clear = Bitmap(400, 300, PixelFormat.Format32bppArgb)
    g = Graphics.FromImage(clear); g.Clear(Color.Transparent); g.FillEllipse(SolidBrush(Color.Red), 100, 50, 200, 200); g.Dispose()
    run(CODE["text"], clear, "Q", "", True)
    assert last()["corner_pixel"] == [255, 255, 255], last()["corner_pixel"]
    for inputs, expected in [((None, "Q", "", True), "No image on IN[0]"),
                             (("/no/such/file.png", "Q", "", True), "File not found"),
                             ((os.path.join(HERE, "mock_ollama.py"), "Q", "", True), "Not an image file"),
                             ((img, "Q", "llama3.2:latest", True), "cannot see images"),
                             ((img, "Q", "unknown:1b", True), "ollama pull unknown:1b"),
                             ((12.5, "Q", "", True), "is not an image")]:
        out, _ = run(CODE["text"], *inputs)
        assert expected in out, (expected, out)
    print("image to text: request, scaling, inputs, white background, error texts: OK")

    # ============================== mark objects ==============================
    assert run(CODE["mark"], img, "windows and doors", "", False)[0] is img
    red, blue = (230, 25, 75), (0, 120, 200)
    results = {}
    for model in ["qwen3.5:9b", "gemma4:12b", "qwen-fractions", "repeats"]:
        out, _ = run(CODE["mark"], img, "windows and doors", model, True)
        key = "box_2d" if "gemma" in model else "bbox_2d"
        assert last()["format"]["properties"]["objects"]["items"]["required"] == [key, "label"]
        assert (out.Width, out.Height) == (W, H)
        for (x1, y1, x2, y2), color in [(b, red) for b in WINDOWS] + [(DOOR, blue)]:
            for x, y in [((x1 + x2) // 2, y2), (x1, (y1 + y2) // 2), (x2, (y1 + y2) // 2)]:
                assert near(px(out, x, y), color), (model, (x, y), px(out, x, y))
        results[model] = out
    for x in range(0, W, 37):
        for y in range(0, H, 37):
            assert px(results["qwen3.5:9b"], x, y) == px(results["gemma4:12b"], x, y), (x, y)
        assert "valid JSON" in fails(CODE["mark"], img, "x", "broken-json", True)
    print("mark objects: Qwen (x first), Gemma (y first), fractions, repeats, errors: OK")

    # ============================== image to image ==============================
    no_plan = CODE["edit"].replace("SHOW_PLAN = True", "SHOW_PLAN = False")

    def edit(operations, model="qwen3.5:9b", image=None, code=no_plan, plan="test plan", prompt="do it"):
        json.dump({"plan": plan, "operations": operations}, open(os.path.join(TMP, "mock_ops.json"), "w"), ensure_ascii=False)
        return run(code, image or img, prompt, model, True)[0]

    assert run(no_plan, img, "x", "", False)[0] is img
    edit([{"op": "grayscale"}])
    r = last()
    assert "bbox_2d is [x_min, y_min, x_max, y_max], points are [[x, y], ...]" in r["content"], r["content"]
    assert r["format"]["properties"]["operations"]["items"]["properties"]["op"]["enum"][0] == "grayscale"
    assert r["think"] is False and r["options"]["temperature"] == 0.2 and r["options"]["presence_penalty"] == 0
    edit([{"op": "grayscale"}], model="gemma4:12b")
    assert "box_2d is [y_min, x_min, y_max, x_max], points are [[y, x], ...]" in last()["content"]

    samples = [(100, 100), (600, 200), (300, 360), (600, 600), (50, 750)]
    out = edit([{"op": "grayscale"}])
    for x, y in samples:
        r_, g_, b_ = px(out, x, y)
        assert abs(r_ - g_) <= 2 and abs(g_ - b_) <= 2, ((x, y), px(out, x, y))
    out = edit([{"op": "grayscale", "box": [0, 0, 0.5, 1]}])
    assert len(set(px(out, 300, 360))) == 1 and px(out, 900, 360) == px(img, 900, 360)
    out = edit([{"op": "invert"}])
    assert all(near(px(out, x, y), tuple(255 - v for v in px(img, x, y)), 2) for x, y in samples)
    out = edit([{"op": "brightness", "amount": 50}])
    assert all(near(px(out, x, y), tuple(min(255, v + 127.5) for v in px(img, x, y)), 2) for x, y in samples)
    out = edit([{"op": "contrast", "amount": 50}])
    assert all(near(px(out, x, y), tuple(min(255, max(0, (v - 128) * 1.5 + 128)) for v in px(img, x, y)), 2)
               for x, y in samples)
    out = edit([{"op": "black_white"}])
    assert all(set(px(out, x, y)) <= {0, 255} for x in range(0, W, 23) for y in range(0, H, 23))
    out = edit([{"op": "sepia"}])
    r_, g_, b_ = px(out, 100, 100)
    assert r_ > g_ > b_, px(out, 100, 100)
    out = edit([{"op": "blur", "amount": 80, "box": frac((250, 300, 410, 450))}])
    assert px(out, 330, 322) != px(img, 330, 322) and px(out, 600, 375) == px(img, 600, 375)
    out = edit([{"op": "pixelate", "amount": 60, "box": frac((200, 250, 1000, 700))}])
    changed = sum(px(out, x, y) != px(img, x, y) for x in range(200, 1000, 7) for y in range(250, 700, 7))
    assert changed > 1000 and px(out, 100, 100) == px(img, 100, 100), changed
    colors_in_row = {px(out, x, 400) for x in range(200, 1000)}
    assert len(colors_in_row) <= 11 and px(out, 201, 400) == px(out, 205, 400), len(colors_in_row)   # crisp blocks
    out = edit([{"op": "tint", "color": "blue", "amount": 50}])
    assert px(out, 100, 100)[2] > px(out, 100, 100)[0] + 60, px(out, 100, 100)
    print("image to image, filters: grayscale (whole and box), invert, brightness, contrast, black and white, "
          "sepia, blur, pixelate, tint: OK")

    box = frac(DOOR)
    out = edit([{"op": "rectangle", "box": box, "color": "red", "width": 4}])
    assert near(px(out, 600, 700), (255, 0, 0)) and px(out, 600, 610) == px(img, 600, 610)
    out = edit([{"op": "rectangle", "box": box, "color": "#00ff00", "fill": True}])
    assert px(out, 600, 610)[1] > px(img, 600, 610)[1] + 40, px(out, 600, 610)
    out = edit([{"op": "ellipse", "box": box, "color": "lightblue"}])
    assert near(px(out, 545, 610), (173, 216, 230)) and px(out, 547, 522) == px(img, 547, 522)
    out = edit([{"op": "highlight", "box": box}])
    assert px(out, 600, 610)[0] > px(img, 600, 610)[0] + 30 and px(out, 600, 610)[2] < 60
    out = edit([{"op": "label", "box": box, "text": "door", "color": "red"}])
    assert near(px(out, 600, 700), (255, 0, 0)) and near(px(out, 548, 505), (255, 0, 0))
    out = edit([{"op": "line", "points": [[0.1, 0.9], [0.9, 0.9]], "color": "red", "width": 5}])
    assert near(px(out, 600, 720), (255, 0, 0)) and px(out, 600, 760) == px(img, 600, 760)
    out = edit([{"op": "arrow", "points": [[0.9, 0.1], [0.55, 0.6]], "color": "red", "width": 5}])
    assert near(px(out, 669, 472), (255, 0, 0)) and near(px(out, 1000, 156), (255, 0, 0)), (px(out, 669, 472), px(out, 1000, 156))
    out = edit([{"op": "polygon", "points": [[0.2, 0.3], [0.5, 0.1], [0.8, 0.3]], "color": "red", "fill": True}])
    assert px(out, 600, 200)[0] > px(img, 600, 200)[0] + 20 and near(px(out, 240, 240), (255, 0, 0))
    out = edit([{"op": "text", "points": [[0.05, 0.05]], "text": "Entrance", "color": "red", "amount": 40}])
    reds = sum(near(px(out, x, y), (255, 0, 0), 60) for x in range(60, 400, 2) for y in range(40, 110, 2))
    assert reds > 50, reds
    out = edit([{"op": "point", "points": [[0.5, 0.5], [0.25, 0.25]], "color": "red", "text": "here"}])
    assert near(px(out, 600, 400), (255, 0, 0)) and near(px(out, 300, 200), (255, 0, 0))
    print("image to image, drawings: rectangle, fill, ellipse, highlight, label, line, arrow, polygon, text, point: OK")

    out = edit([{"op": "crop", "box": frac((200, 250, 1000, 700))}])
    assert (out.Width, out.Height) == (800, 450) and px(out, 10, 10) == px(img, 210, 260)
    out = edit([{"op": "crop", "box": frac((200, 250, 1000, 700))}, {"op": "rectangle", "box": box, "color": "red"}])
    assert near(px(out, 545 - 200, 610 - 250), (255, 0, 0)), "drawings use original coordinates, crop goes last"
    out = edit([{"op": "rotate", "amount": 90}])
    assert (out.Width, out.Height) == (H, W) and px(out, 100, 300) == px(img, 300, H - 1 - 100)
    out = edit([{"op": "rotate", "amount": -90}])
    assert (out.Width, out.Height) == (H, W) and px(out, 100, 300) == px(img, W - 1 - 300, 100)
    out = edit([{"op": "flip_horizontal"}])
    assert px(out, 100, 300) == px(img, W - 1 - 100, 300)
    out = edit([{"op": "flip_vertical"}])
    assert px(out, 100, 300) == px(img, 100, H - 1 - 300)
    print("image to image, crop, rotate, flip (applied last, coordinates of the original image): OK")

    mixed = [{"op": "grayscale", "box": [0, 0, 0.5, 1]}, {"op": "rectangle", "box": box, "color": "red"},
             {"op": "arrow", "points": [[0.9, 0.1], [0.55, 0.6]], "color": "blue"},
             {"op": "point", "points": [[0.3, 0.7]], "color": "green"}]
    a, b, c = (edit(mixed, model=m) for m in ["qwen3.5:9b", "gemma4:12b", "qwen-fractions"])
    assert all(px(a, x, y) == px(b, x, y) == px(c, x, y) for x in range(0, W, 29) for y in range(0, H, 29))
    print("image to image: the same result for Qwen (x first), Gemma (y first) and fractions 0-1: OK")

    out = edit([{"op": "grayscale"}], code=CODE["edit"], plan="Zamieniam obraz na czarno-bia\u0142y.")   # a plan in Polish: non-English text must render
    assert out.Height > H and near(px(out, 5, out.Height - 3), (45, 45, 48), 3), (out.Width, out.Height)
    out = edit([{"op": "grayscale"}], model="no-ops")
    assert out.Height > H, "no operations -> strip with 'No changes made'"
    out = edit([{"op": "rectangle"}, {"op": "line", "points": [[0.1, 0.1]]}, {"op": "text", "points": [[0.1, 0.1]]}])
    assert out.Height > H, "incomplete operations are skipped"
    assert "valid JSON" in fails(no_plan, img, "x", "broken-json", True)
    assert "Write in IN[1]" in fails(no_plan, img, "  ", "", True)
    assert "cannot see images" in fails(no_plan, img, "x", "llama3.2:latest", True)
    _, scope = run(no_plan, img, "x", "", False)
    parse_color = scope["parse_color"]
    assert [parse_color(c, None) for c in ["red", "#00FF00", "00ff00", "light blue"]] == \
        [Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 255, 0), Color.FromArgb(255, 0, 255, 0),
         Color.FromArgb(255, 173, 216, 230)]
    assert parse_color("nonsense", "default") == "default" and parse_color(None, "default") == "default"
    print("image to image: plan strip, no operations, incomplete operations, errors, colors: OK")

    t0 = time.time()
    edit([{"op": "grayscale"}, {"op": "blur", "box": [0.1, 0.1, 0.5, 0.5]}, {"op": "black_white", "box": [0.5, 0, 1, 1]},
          {"op": "label", "box": [0.4, 0.6, 0.6, 0.9], "text": "door"}], image=big)
    print("image to image: 3000 x 2000 with 4 operations in %.2f s" % (time.time() - t0))

    # ============================== active Revit view ==============================
    revit_ok = [True]
    options_made = []
    real_add_reference = clr.AddReference

    def add_reference(name):
        if name in ("RevitAPI", "RevitServices"):
            if not revit_ok[0]:
                raise Exception("Unable to find assembly '%s'." % name)
            return None
        result = real_add_reference(name)
        clr.AddReference = add_reference         # pythonnet puts its own function back after loading an assembly
        return result

    class ImageExportOptions(object):
        def __init__(self):
            self.disposed = False
            options_made.append(self)

        def Dispose(self):
            self.disposed = True

    class View(object):
        Name, ViewType = "Level 1", "FloorPlan"

    class Document(object):
        ActiveView = View()
        error = None

        def ExportImage(self, options):
            if self.error:
                raise Exception(self.error)
            plan = Bitmap(options.PixelSize, int(options.PixelSize * 0.6))
            g = Graphics.FromImage(plan); g.Clear(Color.White)
            g.DrawRectangle(Pen(Color.Black, 8.0), 200, 150, 1600, 900); g.DrawLine(Pen(Color.Black, 6.0), 1000, 150, 1000, 1050)
            g.Dispose()
            plan.Save(options.FilePath + " - Floor Plan - Level 1.png", ImageFormat.Png)   # name with the view added
            plan.Dispose()

    names = lambda **kw: types.SimpleNamespace(**kw)
    DB = types.ModuleType("Autodesk.Revit.DB")
    DB.ImageExportOptions = ImageExportOptions
    DB.ExportRange = names(VisibleRegionOfCurrentView="visible region", CurrentView="whole view")
    DB.ZoomFitType = names(FitToPage="fit to page")
    DB.FitDirectionType = names(Horizontal="horizontal")
    DB.ImageResolution = names(DPI_150="150 dpi")
    DB.ImageFileType = names(PNG="png")
    revit = types.ModuleType("Autodesk.Revit"); revit.DB = DB
    autodesk = types.ModuleType("Autodesk"); autodesk.Revit = revit
    document = Document()
    persistence = types.ModuleType("RevitServices.Persistence")
    persistence.DocumentManager = names(Instance=names(CurrentDBDocument=document))
    services = types.ModuleType("RevitServices"); services.Persistence = persistence
    fake_modules = {"Autodesk": autodesk, "Autodesk.Revit": revit, "Autodesk.Revit.DB": DB,
                    "RevitServices": services, "RevitServices.Persistence": persistence}
    clr.AddReference = add_reference
    sys.modules.update(fake_modules)
    try:
        before = set(glob.glob(os.path.join(tempfile.gettempdir(), "dynamo_view_*")))
        assert run(CODE["view"], False)[0] is None
        shot, _ = run(CODE["view"], True)
        o = options_made[-1]
        assert (shot.Width, shot.Height) == (2000, 1200), (shot.Width, shot.Height)
        assert o.ExportRange == "visible region" and o.HLRandWFViewsFileType == "png" and o.ShadowViewsFileType == "png"
        assert o.PixelSize == 2000 and o.disposed
        assert set(glob.glob(os.path.join(tempfile.gettempdir(), "dynamo_view_*"))) == before, "temp folder deleted"
        run(CODE["view"].replace("VISIBLE_REGION_ONLY = True", "VISIBLE_REGION_ONLY = False"), True)
        assert options_made[-1].ExportRange == "whole view"
        out, _ = run(CODE["text"], shot, "What does this view show?", "", True)
        assert out == "I see an image of 1024 x 614 px. Question: What does this view show?", out
        document.error = "The current view cannot be exported as an image"
        assert "Revit could not export the view 'Level 1' (FloorPlan)" in fails(CODE["view"], True)
        document.error, Document.ActiveView = None, None
        assert "No active view" in fails(CODE["view"], True)
        Document.ActiveView = View()
        for name in fake_modules:
            del sys.modules[name]
        revit_ok[0] = False
        assert "needs Dynamo for Revit" in fails(CODE["view"], True)
    finally:
        clr.AddReference = real_add_reference
        for name in fake_modules:
            sys.modules.pop(name, None)
    print("active view: capture 2000 px, options, temp files removed, analysis of the capture, errors: OK")
finally:
    server.terminate()

assert run(CODE["models"], True)[0].startswith("Cannot connect to Ollama")
assert run(CODE["text"], img, "Q", "", True)[0].startswith("Cannot connect to Ollama")
assert "Cannot connect" in fails(CODE["edit"], img, "Q", "", True)
assert "Cannot connect" in fails(CODE["mark"], img, "Q", "", True)
print("all nodes without a running Ollama: clear message: OK")
print("ALL OK")
