# Image + any prompt -> vision model in Ollama plans an edit -> new image
# Engine: CPython3 or PythonNet3
# Ollama cannot paint pixels, so the model answers with a list of operations (JSON):
# filters (grayscale, blur, brightness...), drawings (boxes, arrows, text...) and crop, rotate, flip.
# This node carries them out on a full-resolution copy of the image.
# IN[0] image:  output of Image.ReadFromFile (a file from File.FromPath or a file path also work)
# IN[1] prompt: what to do, e.g. "make it black and white and circle the entrance door in red"
# IN[2] model:  a model that can see images, e.g. "qwen3.5:9b" or "gemma4:12b" (empty = qwen3.5:9b)
# IN[3] run:    True sends the image to the model; False shows the image unchanged
# OUT:          new image (System.Drawing.Bitmap) -> Watch Image
#
# PORT: Lines starting with "PORT:" are instructions for the C# ZeroTouch version. Rules for all nodes: PORTING.md
# PORT: node     Vision.ImageToImage(Bitmap image, string prompt, string model = "qwen3.5:9b", bool run = false,
# PORT:          bool showPlan = false, int maxSide = 1024, string host = "http://localhost:11434",
# PORT:          double timeoutSeconds = 300)
# PORT: outputs  [MultiReturn] image (Bitmap), plan (string), operations (string: the operations as JSON)
# PORT:          Python has one OUT, so the plan is drawn under the image; in C# it is its own output and
# PORT:          the strip under the image is optional (showPlan, default false)
# PORT: search   ollama, vision, edit, image, filter, annotate, draw
# PORT: layout   Core/ImageEditing: ImageOperation (one parsed operation), OperationParser (parse_answer and
# PORT:          read_operation), Filters (run_filter and helpers), Drawing (draw and helpers), ImageEditor (edit,
# PORT:          transform, add_strip). Shared with the other nodes: ImageCodec, OllamaClient, CoordinateFormat, Prompts
import base64
import json
import math
import os
import urllib.error
import urllib.request

import clr
clr.AddReference("System.Drawing")
from System import Array, Byte, Convert
from System.IO import MemoryStream
from System.Runtime.InteropServices import Marshal
from System.Drawing import (Bitmap, Brushes, Color, ColorTranslator, Font, FontStyle, Graphics, GraphicsUnit,
                            Pen, PointF, Rectangle, RectangleF, RotateFlipType, SolidBrush)
from System.Drawing.Drawing2D import (CompositingMode, InterpolationMode, LineCap, LineJoin, PixelOffsetMode,
                                      SmoothingMode, WrapMode)
from System.Drawing.Imaging import ColorMatrix, ImageAttributes, ImageFormat, ImageLockMode, PixelFormat
from System.Drawing.Text import TextRenderingHint

# PORT: OLLAMA, DEFAULT_MODEL, MAX_SIDE and TIMEOUT become optional parameters with the same defaults;
# PORT: SHOW_PLAN becomes showPlan with default false, because in C# the plan has its own output
OLLAMA = "http://localhost:11434"
DEFAULT_MODEL = "qwen3.5:9b"
MAX_SIDE = 1024      # longer side of the image sent to the model (px); edits are made on the original
TIMEOUT = 300        # seconds; the first call loads the model into GPU memory
SHOW_PLAN = True     # adds a strip under the image with the model's one-sentence plan
ARGB = PixelFormat.Format32bppArgb

# PORT: the operation names are the contract with the model (prompt, schema enum, parser): keep them
# PORT: as they are; in C# map them to an enum ImageOperationKind with a name table
OPERATIONS = ["grayscale", "invert", "sepia", "brightness", "contrast", "black_white", "blur", "pixelate",
              "tint", "rectangle", "ellipse", "highlight", "label", "line", "arrow", "polygon", "text",
              "point", "crop", "rotate", "flip_horizontal", "flip_vertical"]
FILTERS = {"grayscale", "invert", "sepia", "brightness", "contrast", "black_white", "blur", "pixelate", "tint"}
TRANSFORMS = {"crop", "rotate", "flip_horizontal", "flip_vertical"}

# PORT: move to Prompts in Core as one constant; keep the wording, the schema and the parser rely on it
INSTRUCTION = """You edit images with drawing and filter operations.
Look at the image and turn this request into operations: {request}

Reply with JSON only: {{"plan": "one short sentence: what you will change", "operations": [...]}}
Every operation has "op" and only the fields it needs:
- grayscale, invert, sepia, blur, pixelate: whole image, or only inside {box_key}. amount 1-100 = strength.
- brightness, contrast: amount -100 to 100, optional {box_key}.
- black_white: amount 1-100 = threshold, optional {box_key}.
- tint: color over the whole image or {box_key}, amount 1-100 = opacity.
- rectangle, ellipse: {box_key}, color, width, fill (true = semi-transparent fill).
- highlight: {box_key}, color (like a highlighter pen).
- label: {box_key}, text, color (a box with a name tag, use it to mark objects).
- line, arrow: points (2 or more, the arrow head is at the last point), color, width.
- polygon: points (3 or more), color, width, fill.
- text: points (1 point = top left corner of the text), text, color, amount 5-100 = size.
- point: points (1 or more), color, text (optional).
- crop: {box_key}. rotate: amount 90, 180 or 270 (clockwise). flip_horizontal, flip_vertical.
Coordinates are integers from 0 to 1000 relative to the image width and height, 0,0 is the top left corner.
{box_key} is {box_order}, points are [[{point_order}], ...].
Colors are names or hex codes, e.g. "red" or "#FF8800". width 1-20, default 3.
Use as few operations as needed. Write all text in the language of the request."""


class OllamaError(ValueError):
    """Error with a ready-to-read message; Dynamo shows it as a warning on the node."""
    # PORT: internal OllamaException; the node catches it and throws new Exception(message)


# ------------------------------------------------------------------ talking to Ollama

def coordinate_format(model):
    """Box key and number order the model family was trained with (scale 0-1000)."""
    # PORT: CoordinateFormat.ForModel(model) in Core, the same rule as in MarkObjects, plus the point order
    if "gemma" in model.lower():
        return {"box_key": "box_2d", "box_order": "[y_min, x_min, y_max, x_max]", "point_order": "y, x",
                "box_index": (1, 0, 3, 2), "point_index": (1, 0)}
    return {"box_key": "bbox_2d", "box_order": "[x_min, y_min, x_max, y_max]", "point_order": "x, y",
            "box_index": (0, 1, 2, 3), "point_index": (0, 1)}


def schema(box_key):
    """Answer shape that Ollama forces on the model (the format field): pure JSON, nothing around it."""
    # PORT: JsonObject in Prompts; keep the property order (op first, then the box key, points, text, color,
    # PORT: width, fill, amount; plan before operations), because the model writes the keys in that order
    def numbers(count):
        return {"type": "array", "items": {"type": "number"}, "minItems": count, "maxItems": count}
    operation = {"type": "object", "required": ["op"], "properties": {
        "op": {"type": "string", "enum": OPERATIONS},
        box_key: numbers(4),
        "points": {"type": "array", "items": numbers(2), "maxItems": 50},
        "text": {"type": "string"},
        "color": {"type": "string"},
        "width": {"type": "number"},
        "fill": {"type": "boolean"},
        "amount": {"type": "number"}}}
    return {"type": "object", "required": ["plan", "operations"], "properties": {
        "plan": {"type": "string"},
        "operations": {"type": "array", "items": operation, "maxItems": 40}}}


def load_image(value):
    """Returns a Bitmap from Image.ReadFromFile, from a File.FromPath file or from a file path."""
    # PORT: typed Bitmap parameter in C#; only the null check stays (same message)
    if value is None:
        raise OllamaError("No image on IN[0]. Connect e.g. Image.ReadFromFile and check the node before it for warnings.")
    if hasattr(value, "FullName"):              # file (FileInfo) from File.FromPath
        value = value.FullName
    if isinstance(value, str):
        path = value.strip().strip('"')         # "Copy as path" in Windows Explorer adds quotes
        if not os.path.isfile(path):
            raise OllamaError("File not found: {}".format(path))
        try:
            source = Bitmap(path)
        except Exception:
            raise OllamaError("Not an image file (PNG, JPG, BMP, GIF, TIFF): {}".format(path))
        try:
            return Bitmap(source)               # copy in memory, so the file on disk stays unlocked
        finally:
            source.Dispose()
    if not hasattr(value, "Width"):
        raise OllamaError("IN[0] is not an image but {}.".format(type(value).__name__))
    return value


def image_to_base64(image):
    """Copy of the image on a white background, scaled down to MAX_SIDE, as PNG in base64 text."""
    # PORT: ImageCodec.ToBase64Png in Core (same function as in ImageToText)
    scale = min(1.0, float(MAX_SIDE) / max(image.Width, image.Height))
    width = max(1, int(round(image.Width * scale)))
    height = max(1, int(round(image.Height * scale)))
    copy = Bitmap(width, height, PixelFormat.Format24bppRgb)
    try:
        g = Graphics.FromImage(copy)
        try:
            g.Clear(Color.White)                # transparent areas become white (the model could see black)
            g.InterpolationMode = InterpolationMode.HighQualityBicubic
            g.PixelOffsetMode = PixelOffsetMode.HighQuality
            g.DrawImage(image, Rectangle(0, 0, width, height))
        finally:
            g.Dispose()
        stream = MemoryStream()
        try:
            copy.Save(stream, ImageFormat.Png)
            return Convert.ToBase64String(stream.ToArray())
        finally:
            stream.Dispose()
    finally:
        copy.Dispose()


def call_ollama(path, data, timeout):
    """Sends JSON to Ollama and returns its answer as a dictionary."""
    # PORT: OllamaClient.Send in Core (see ImageToText); keep the message texts
    request = urllib.request.Request(
        OLLAMA + path,
        data=json.dumps(data).encode("utf-8"),
        headers={"Content-Type": "application/json"},
    )
    # ProxyHandler({}) = direct connection, bypassing a corporate proxy
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(request, timeout=timeout) as response:
            return json.loads(response.read().decode("utf-8"))
    except urllib.error.HTTPError as ex:
        if ex.code == 404:
            raise OllamaError("Model '{0}' is not installed. Download it in a terminal: ollama pull {0}".format(data["model"]))
        text = ex.read().decode("utf-8", "replace")
        try:
            text = json.loads(text)["error"]
        except (ValueError, KeyError, TypeError):
            pass
        raise OllamaError("Ollama returned error {}: {}".format(ex.code, text))
    except urllib.error.URLError as ex:
        raise OllamaError("Cannot connect to Ollama ({}). Is the Ollama app running?".format(ex.reason))
    except OSError as ex:
        raise OllamaError("The model did not answer in time or the connection was closed: {}".format(ex))


def check_model(model):
    """Stops when the model is not installed or cannot see images."""
    # PORT: OllamaClient.Capabilities in Core (cached), same rule as in ImageToText
    capabilities = call_ollama("/api/show", {"model": model}, 30).get("capabilities")
    if capabilities is not None and "vision" not in capabilities:
        raise OllamaError("Model '{}' cannot see images (it supports: {}). Use e.g. qwen3.5:9b or gemma4:12b."
                          .format(model, ", ".join(capabilities)))


# ------------------------------------------------------------------ reading the model's answer

def parse_answer(text, fmt):
    """Returns (plan, operations); coordinates become fractions 0-1 of the image size."""
    # PORT: OperationParser.Parse(string json, CoordinateFormat format) -> (string plan, List<ImageOperation>).
    # PORT: Keep every tolerance rule: one scale for the whole answer (all numbers <= 1 -> fractions, else 0-1000),
    # PORT: unknown "op" values and broken items are skipped, an answer that is not JSON gives the error below
    try:
        answer = json.loads(text)
        items = answer["operations"]
        plan = str(answer.get("plan") or "").strip()
    except (ValueError, KeyError, TypeError, AttributeError):
        raise OllamaError("The model did not return valid JSON (the answer may be cut off), try a simpler prompt. "
                          "Start of the answer: " + text[:200])
    found = []
    for item in items if isinstance(items, list) else []:
        if isinstance(item, dict):
            points = item.get("points")
            lists = [item.get(fmt["box_key"])] + (points if isinstance(points, list) else [])
            found += [v for numbers in lists if isinstance(numbers, list)
                      for v in numbers if isinstance(v, (int, float))]
    scale = 1.0 if found and max(found) <= 1.0 else 1000.0     # some models answer with fractions 0-1
    operations = [op for op in (read_operation(item, fmt, scale) for item in items) if op] if isinstance(items, list) else []
    return plan, operations


def read_operation(item, fmt, scale):
    """One operation with the box and points as fractions 0-1, or None when it cannot be used."""
    # PORT: ImageOperation record: Kind, Box (x1, y1, x2, y2 in 0-1 or null), Points (list of x, y in 0-1),
    # PORT: Text, Color (raw string), Width (double?), Fill (bool), Amount (double?); null means "not given",
    # PORT: because every operation has its own default (see run_filter and draw)
    if not isinstance(item, dict) or item.get("op") not in OPERATIONS:
        return None

    def unit(value):
        return min(max(float(value) / scale, 0.0), 1.0)

    def number(key):
        try:
            return float(item[key])
        except (KeyError, TypeError, ValueError):
            return None

    box = None
    try:
        raw = [item[fmt["box_key"]][i] for i in fmt["box_index"]]   # always x1, y1, x2, y2 after this
        x1, x2 = sorted((unit(raw[0]), unit(raw[2])))
        y1, y2 = sorted((unit(raw[1]), unit(raw[3])))
        if x2 - x1 > 0.002 and y2 - y1 > 0.002:
            box = (x1, y1, x2, y2)
    except (KeyError, TypeError, ValueError, IndexError):
        pass
    points, given = [], item.get("points")
    for p in given if isinstance(given, list) else []:
        try:
            points.append((unit(p[fmt["point_index"][0]]), unit(p[fmt["point_index"][1]])))
        except (TypeError, ValueError, IndexError, KeyError):
            pass
    return {"op": item["op"], "box": box, "points": points, "text": str(item.get("text") or "").strip(),
            "color": item.get("color"), "width": number("width"), "fill": item.get("fill") is True,
            "amount": number("amount")}


def parse_color(value, default):
    """Color from a name ("red", "light blue") or a hex code ("#FF8800", "FF8800")."""
    # PORT: ColorTranslator.FromHtml inside try/catch, with the same clean-up (no spaces, lower case, "#" added
    # PORT: to 6 hex digits) and the same fallbacks; alpha is always 255
    text = str(value or "").strip().replace(" ", "").lower()
    if not text:
        return default
    if len(text) == 6 and all(c in "0123456789abcdef" for c in text):
        text = "#" + text
    try:
        color = ColorTranslator.FromHtml(text)
    except Exception:
        return default
    if color.IsEmpty or (color.ToArgb() == 0 and text != "black"):
        return default
    return Color.FromArgb(255, color.R, color.G, color.B)


# ------------------------------------------------------------------ filters (whole image or one box)

def to_bytes(bmp):
    """Pixels of a 32-bit image as Python bytes: B, G, R, A, B, G, R, A, ..."""
    # PORT: do not port the base64 bridge (a Python workaround): LockBits + Marshal.Copy into a byte[]
    # PORT: (or Span<byte> over Scan0) is enough in C#, the B, G, R, A byte order stays the same
    data = bmp.LockBits(Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, ARGB)
    try:
        buffer = Array.CreateInstance(Byte, data.Stride * bmp.Height)
        Marshal.Copy(data.Scan0, buffer, 0, buffer.Length)
    finally:
        bmp.UnlockBits(data)
    return base64.b64decode(Convert.ToBase64String(buffer))   # fast bridge from .NET bytes to Python


def from_bytes(raw, width, height):
    """New 32-bit image from Python bytes: B, G, R, A, ..."""
    result = Bitmap(width, height, ARGB)
    data = result.LockBits(Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, ARGB)
    try:
        buffer = Convert.FromBase64String(base64.b64encode(raw).decode("ascii"))
        Marshal.Copy(buffer, 0, data.Scan0, buffer.Length)
    finally:
        result.UnlockBits(data)
    return result


def map_channels(bmp, blue, green=None, red=None):
    """Applies 256-value lookup tables to the color channels and keeps alpha; one table = all channels."""
    # PORT: one loop over the byte[] with three byte[256] tables; alpha (every 4th byte) untouched
    raw = to_bytes(bmp)
    new = bytearray(raw)
    new[0::4] = raw[0::4].translate(blue)
    new[1::4] = raw[1::4].translate(green or blue)
    new[2::4] = raw[2::4].translate(red or blue)
    return from_bytes(bytes(new), bmp.Width, bmp.Height)


def table(function):
    return bytes(min(255, max(0, int(round(function(v))))) for v in range(256))


def draw_with_matrix(target, source, rows):
    """Draws source over target (same size) through a 5 x 5 color matrix."""
    # PORT: same ColorMatrix + ImageAttributes code; set the matrix through the float[][] constructor
    matrix = ColorMatrix()
    for i, row in enumerate(rows):
        for j, value in enumerate(row):
            setattr(matrix, "Matrix{}{}".format(i, j), float(value))
    attributes = ImageAttributes()
    attributes.SetColorMatrix(matrix)
    g = Graphics.FromImage(target)
    try:
        g.DrawImage(source, Rectangle(0, 0, target.Width, target.Height),
                    0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes)
    finally:
        g.Dispose()
        attributes.Dispose()
    return target


def gray_of(bmp):
    rows = [[0.299] * 3 + [0, 0], [0.587] * 3 + [0, 0], [0.114] * 3 + [0, 0], [0, 0, 0, 1, 0], [0, 0, 0, 0, 1]]
    return draw_with_matrix(Bitmap(bmp.Width, bmp.Height, ARGB), bmp, rows)


def blend(original, processed, strength):
    """processed laid over original with opacity strength 0-1."""
    # PORT: same idea; in C# a byte[] lerp per channel is simpler and exact
    if strength >= 0.999:
        return processed
    rows = [[1, 0, 0, 0, 0], [0, 1, 0, 0, 0], [0, 0, 1, 0, 0], [0, 0, 0, strength, 0], [0, 0, 0, 0, 1]]
    return draw_with_matrix(original.Clone(Rectangle(0, 0, original.Width, original.Height), ARGB), processed, rows)


def resize(bmp, width, height, mode):
    # PORT: only blur uses it; WrapMode.TileFlipXY prevents dark edges in GDI+ on Windows
    result = Bitmap(max(1, int(width)), max(1, int(height)), ARGB)
    attributes = ImageAttributes()
    attributes.SetWrapMode(WrapMode.TileFlipXY)       # no dark seams at the edges
    g = Graphics.FromImage(result)
    try:
        g.InterpolationMode = mode
        g.PixelOffsetMode = PixelOffsetMode.Half
        g.DrawImage(bmp, Rectangle(0, 0, result.Width, result.Height),
                    0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, attributes)
    finally:
        g.Dispose()
        attributes.Dispose()
    return result


def mosaic(bmp, block):
    """Pixelation: every block gets the average of 3 x 3 samples taken inside it."""
    # PORT: in C# average every pixel of the block (the 3 x 3 samples only keep Python fast);
    # PORT: keep the block edges: xs/ys rounded from c * width / cols, so blocks tile the image exactly
    width, height = bmp.Width, bmp.Height
    cols, rows = max(1, int(math.ceil(width / block))), max(1, int(math.ceil(height / block)))
    xs = [int(round(c * width / float(cols))) for c in range(cols + 1)]
    ys = [int(round(r * height / float(rows))) for r in range(rows + 1)]
    raw, lines = to_bytes(bmp), []
    for r in range(rows):
        y0, y1, line = ys[r], ys[r + 1], bytearray()
        for c in range(cols):
            x0, x1, total = xs[c], xs[c + 1], [0, 0, 0, 0]
            for y in (y0 + (y1 - y0) // 6, (y0 + y1) // 2, y1 - 1 - (y1 - y0) // 6):
                for x in (x0 + (x1 - x0) // 6, (x0 + x1) // 2, x1 - 1 - (x1 - x0) // 6):
                    i = (y * width + x) * 4
                    for k in range(4):
                        total[k] += raw[i + k]
            line += bytes(t // 9 for t in total) * (x1 - x0)
        lines.append(bytes(line) * (y1 - y0))
    return from_bytes(b"".join(lines), width, height)


def run_filter(bmp, op):
    # PORT: Filters.Apply(Bitmap, ImageOperation). Keep the defaults and ranges exactly:
    # PORT: grayscale/invert/sepia strength = amount (default 100), brightness/contrast amount -100..100
    # PORT: (default 30), black_white threshold amount 1..100 (default 50), blur/pixelate strength 1..100
    # PORT: (default 50), tint opacity 1..100 (default 35, default color blue). Blur: in C# a box or Gaussian
    # PORT: blur on the byte[] with radius ~ strength is better than the downscale trick used here
    name, amount = op["op"], op["amount"]
    strength = min(max((100.0 if amount is None else amount) / 100.0, 0.0), 1.0)
    if name == "grayscale":
        return blend(bmp, gray_of(bmp), strength)
    if name == "invert":
        return blend(bmp, map_channels(bmp, table(lambda v: 255 - v)), strength)
    if name == "sepia":
        tones = map_channels(gray_of(bmp), table(lambda v: v * 0.72), table(lambda v: v * 0.93 + 10),
                             table(lambda v: v * 1.07 + 20))
        return blend(bmp, tones, strength)
    if name == "brightness":
        shift = 2.55 * min(max(30.0 if amount is None else amount, -100.0), 100.0)
        return map_channels(bmp, table(lambda v: v + shift))
    if name == "contrast":
        factor = (100.0 + min(max(30.0 if amount is None else amount, -100.0), 100.0)) / 100.0
        return map_channels(bmp, table(lambda v: (v - 128) * factor + 128))
    if name == "black_white":
        limit = 2.55 * min(max(50.0 if amount is None else amount, 1.0), 100.0)
        return map_channels(gray_of(bmp), table(lambda v: 255 if v > limit else 0))
    soft = min(max(50.0 if amount is None else amount, 1.0), 100.0) / 100.0
    if name == "blur":
        factor = 2.0 + 18.0 * soft
        small = resize(bmp, bmp.Width / factor, bmp.Height / factor, InterpolationMode.HighQualityBilinear)
        return resize(small, bmp.Width, bmp.Height, InterpolationMode.HighQualityBicubic)
    if name == "pixelate":
        return mosaic(bmp, max(2.0, max(bmp.Width, bmp.Height) * (0.015 + 0.135 * soft)))   # 50 = 12 blocks
    if name == "tint":
        color = parse_color(op["color"], Color.Blue)
        alpha = int(round(255 * min(max(35.0 if amount is None else amount, 1.0), 100.0) / 100.0))
        result = bmp.Clone(Rectangle(0, 0, bmp.Width, bmp.Height), ARGB)
        g = Graphics.FromImage(result)
        brush = SolidBrush(Color.FromArgb(alpha, color.R, color.G, color.B))
        try:
            g.FillRectangle(brush, 0, 0, result.Width, result.Height)
        finally:
            brush.Dispose()
            g.Dispose()
        return result
    return bmp


def pixel_rect(box, width, height):
    # PORT: keep the clamping: at least 1 pixel, never outside the image
    x1, y1, x2, y2 = box
    left = min(int(round(x1 * width)), width - 1)
    top = min(int(round(y1 * height)), height - 1)
    right = min(max(int(round(x2 * width)), left + 1), width)
    bottom = min(max(int(round(y2 * height)), top + 1), height)
    return Rectangle(left, top, right - left, bottom - top)


def in_region(bmp, box, function):
    """Runs a filter on the whole image, or only inside the box."""
    # PORT: same approach (Clone the box, filter it, draw it back); keep SetClip before SourceCopy
    if box is None:
        result = function(bmp)
        if result is not bmp:
            bmp.Dispose()
        return result
    rect = pixel_rect(box, bmp.Width, bmp.Height)
    part = function(bmp.Clone(rect, ARGB))
    g = Graphics.FromImage(bmp)
    try:
        g.SetClip(rect)                                   # replace pixels only inside the box
        g.CompositingMode = CompositingMode.SourceCopy
        g.DrawImage(part, rect.X, rect.Y, rect.Width, rect.Height)
    finally:
        g.Dispose()
        part.Dispose()
    return bmp


# ------------------------------------------------------------------ drawings

def make_pen(color, width):
    pen = Pen(color, float(width))
    pen.LineJoin = LineJoin.Round
    pen.StartCap = LineCap.Round
    pen.EndCap = LineCap.Round
    return pen


def fill_shape(g, color, alpha, shape, *args):
    brush = SolidBrush(Color.FromArgb(alpha, color.R, color.G, color.B))
    try:
        getattr(g, shape)(brush, *args)
    finally:
        brush.Dispose()


def draw_text(g, text, font, color, x, y, width, height):
    """Text with a contrasting half-transparent background, kept inside the image."""
    size = g.MeasureString(text, font)
    w, h = size.Width + 8.0, size.Height + 4.0
    x, y = max(0.0, min(x, width - w)), max(0.0, min(y, height - h))
    dark = color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 140
    background = Color.FromArgb(255, 255, 255) if dark else Color.FromArgb(0, 0, 0)
    fill_shape(g, background, 170, "FillRectangle", float(x), float(y), float(w), float(h))
    brush = SolidBrush(color)
    try:
        g.DrawString(text, font, brush, float(x + 4), float(y + 2))
    finally:
        brush.Dispose()


def draw_tag(g, text, font, color, x, y, width):
    """Name tag on a colored strip above the point (x, y), or below it at the top edge."""
    size = g.MeasureString(text, font)
    w, h = int(size.Width) + 6, int(size.Height) + 2
    x = max(0, min(int(x), width - w))
    y = int(y) - h if int(y) >= h else int(y)
    fill_shape(g, color, 255, "FillRectangle", x, y, w, h)
    g.DrawString(text, font, Brushes.White, float(x + 3), float(y + 1))


def draw(g, op, width, height):
    """Draws one operation; returns 1 when something was drawn, 0 when the operation was incomplete."""
    # PORT: Drawing.Draw(Graphics, ImageOperation, int width, int height) -> bool. Sizes follow the longer image
    # PORT: side: pen max(2, (width or 3) * side / 1000); label font max(12, side / 45); text font
    # PORT: max(10, side * amount / 1000) with amount 5..100 (default 25); point radius max(4, side * 0.008) and
    # PORT: its font max(12, side / 50); fill alpha 70, highlight alpha 90, text background alpha 170.
    # PORT: Default colors: highlight yellow, text black, everything else red. using for every Pen, Brush, Font
    name, box, points, side = op["op"], op["box"], op["points"], max(width, height)
    defaults = {"highlight": Color.Yellow, "text": Color.Black}
    color = parse_color(op["color"], defaults.get(name, Color.Red))
    pen_width = max(2.0, (op["width"] or 3.0) * side / 1000.0)
    xy = [PointF(x * width, y * height) for x, y in points]
    if name in ("rectangle", "ellipse", "highlight", "label"):
        if box is None:
            return 0
        rect = pixel_rect(box, width, height)
        if name == "highlight":
            fill_shape(g, color, 90, "FillRectangle", rect)
            return 1
        shape = "Ellipse" if name == "ellipse" else "Rectangle"
        if op["fill"]:
            fill_shape(g, color, 70, "Fill" + shape, rect)
        pen = make_pen(color, pen_width)
        try:
            getattr(g, "Draw" + shape)(pen, rect)
        finally:
            pen.Dispose()
        if name == "label":
            font = Font("Segoe UI", float(max(12, round(side / 45.0))), FontStyle.Bold, GraphicsUnit.Pixel)
            draw_tag(g, op["text"] or "?", font, color, rect.X, rect.Y, width)
            font.Dispose()
        return 1
    if name in ("line", "arrow") and len(xy) >= 2:
        if name == "arrow":
            tip, before = xy[-1], xy[-2]
            dx, dy = tip.X - before.X, tip.Y - before.Y
            length = math.hypot(dx, dy) or 1.0
            ux, uy = dx / length, dy / length
            head = max(pen_width * 4.0, side * 0.02)
            base = PointF(tip.X - ux * head, tip.Y - uy * head)
            wing = head * 0.55
            fill_shape(g, color, 255, "FillPolygon", Array[PointF]([
                tip, PointF(base.X - uy * wing, base.Y + ux * wing), PointF(base.X + uy * wing, base.Y - ux * wing)]))
            xy = xy[:-1] + [base]
        pen = make_pen(color, pen_width)
        try:
            g.DrawLines(pen, Array[PointF](xy))
        finally:
            pen.Dispose()
        return 1
    if name == "polygon" and len(xy) >= 3:
        if op["fill"]:
            fill_shape(g, color, 70, "FillPolygon", Array[PointF](xy))
        pen = make_pen(color, pen_width)
        try:
            g.DrawPolygon(pen, Array[PointF](xy))
        finally:
            pen.Dispose()
        return 1
    if name == "text" and xy and op["text"]:
        size = max(10.0, side * min(max(25.0 if op["amount"] is None else op["amount"], 5.0), 100.0) / 1000.0)
        font = Font("Segoe UI", float(size), FontStyle.Bold, GraphicsUnit.Pixel)
        draw_text(g, op["text"], font, color, xy[0].X, xy[0].Y, width, height)
        font.Dispose()
        return 1
    if name == "point" and xy:
        radius = max(4.0, side * 0.008)
        font = Font("Segoe UI", float(max(12, round(side / 50.0))), FontStyle.Bold, GraphicsUnit.Pixel)
        outline = make_pen(Color.White, max(1.5, radius / 3.0))
        try:
            for p in xy:
                fill_shape(g, color, 255, "FillEllipse", p.X - radius, p.Y - radius, 2 * radius, 2 * radius)
                g.DrawEllipse(outline, p.X - radius, p.Y - radius, 2 * radius, 2 * radius)
                if op["text"]:
                    draw_text(g, op["text"], font, color, p.X + radius + 4, p.Y - font.Size * 0.7, width, height)
        finally:
            outline.Dispose()
            font.Dispose()
        return 1
    return 0


# ------------------------------------------------------------------ carrying out the plan

def transform(bmp, operations):
    """Crop, rotate and flip go last, so all coordinates refer to the original image."""
    # PORT: keep the order rule: filters and drawings in the given order first, then the last crop, then
    # PORT: rotations and flips in the given order (Bitmap.RotateFlip); rotate snaps to 90 degree steps
    done = 0
    crops = [op for op in operations if op["op"] == "crop" and op["box"]]
    if crops:
        part = bmp.Clone(pixel_rect(crops[-1]["box"], bmp.Width, bmp.Height), ARGB)
        bmp.Dispose()
        bmp, done = part, 1
    turns = {1: RotateFlipType.Rotate90FlipNone, 2: RotateFlipType.Rotate180FlipNone,
             3: RotateFlipType.Rotate270FlipNone}
    for op in operations:
        if op["op"] == "rotate":
            quarter = int(round((90.0 if op["amount"] is None else op["amount"]) / 90.0)) % 4
            if quarter:
                bmp.RotateFlip(turns[quarter])
                done += 1
        elif op["op"] == "flip_horizontal":
            bmp.RotateFlip(RotateFlipType.RotateNoneFlipX)
            done += 1
        elif op["op"] == "flip_vertical":
            bmp.RotateFlip(RotateFlipType.RotateNoneFlipY)
            done += 1
    return bmp, done


def edit(image, operations):
    """Returns (new image, number of operations carried out)."""
    # PORT: ImageEditor.Apply(Bitmap, IReadOnlyList<ImageOperation>) -> (Bitmap, int applied); start from a
    # PORT: 32 bpp ARGB copy, never draw on the input Bitmap
    result = image.Clone(Rectangle(0, 0, image.Width, image.Height), ARGB)
    width, height, done = result.Width, result.Height, 0
    for op in operations:
        if op["op"] in FILTERS:
            result = in_region(result, op["box"], lambda bmp, op=op: run_filter(bmp, op))
            done += 1
        elif op["op"] not in TRANSFORMS:
            g = Graphics.FromImage(result)
            try:
                g.SmoothingMode = SmoothingMode.AntiAlias
                g.TextRenderingHint = TextRenderingHint.AntiAlias
                done += draw(g, op, width, height)
            finally:
                g.Dispose()
    result, moved = transform(result, operations)
    return result, done + moved


def add_strip(bmp, text):
    """Dark strip under the image with a line of text (wrapped to the image width)."""
    # PORT: only when showPlan is true, or when nothing was applied (then also
    # PORT: DynamoServices.LogWarningMessageEvents.OnLogWarningMessage("No changes made. " + plan))
    width = bmp.Width
    font = Font("Segoe UI", float(max(12, round(width / 60.0))), FontStyle.Regular, GraphicsUnit.Pixel)
    pad = int(font.Size * 0.6)
    g = Graphics.FromImage(bmp)
    size = g.MeasureString(text, font, max(10, width - 2 * pad))
    g.Dispose()
    result = Bitmap(width, bmp.Height + int(math.ceil(size.Height)) + 2 * pad, ARGB)
    g = Graphics.FromImage(result)
    try:
        g.Clear(Color.FromArgb(255, 45, 45, 48))
        g.DrawImage(bmp, Rectangle(0, 0, width, bmp.Height))
        g.TextRenderingHint = TextRenderingHint.AntiAlias
        g.DrawString(text, font, Brushes.White,
                     RectangleF(float(pad), float(bmp.Height + pad), float(width - 2 * pad), float(size.Height + pad)))
    finally:
        g.Dispose()
        font.Dispose()
    return result


# PORT: Python only below (len(IN), str(...) clean-up); a C# node always has all its parameters
if len(IN) < 4:
    raise OllamaError("This node needs 4 inputs: image, prompt, model, run. Add the missing ones with the + button.")
image = load_image(IN[0])
if not IN[3]:
    # PORT: return new Bitmap(image), not the same instance: Dynamo may dispose objects it got from a node
    OUT = image                                            # preview: the image unchanged until you run it
else:
    model = str(IN[2] or "").strip() or DEFAULT_MODEL
    request = str(IN[1] or "").strip()
    if not request:
        raise OllamaError("Write in IN[1] what to do with the image, e.g. 'make it black and white and circle the door in red'.")
    fmt = coordinate_format(model)
    check_model(model)
    data = {
        "model": model,
        "messages": [{"role": "user",
                      "content": INSTRUCTION.format(request=request, box_key=fmt["box_key"],
                                                    box_order=fmt["box_order"], point_order=fmt["point_order"]),
                      "images": [image_to_base64(image)]}],
        "stream": False,
        "think": False,
        "format": schema(fmt["box_key"]),
        # low temperature = more precise coordinates; no repetition penalty (1.5 by default in qwen3.5),
        # because a list of operations naturally repeats keys, colors and digits
        "options": {"num_ctx": 8192, "num_predict": 4096, "temperature": 0.2, "presence_penalty": 0},
    }
    plan, operations = parse_answer(call_ollama("/api/chat", data, TIMEOUT)["message"]["content"], fmt)
    # PORT: C# outputs: image = result, plan = plan, operations = the parsed operations serialized back to JSON
    result, done = edit(image, operations)
    if done == 0:
        result = add_strip(result, "No changes made. " + (plan or "The model returned no usable operations."))
    elif SHOW_PLAN and plan:
        result = add_strip(result, plan)
    OUT = result
