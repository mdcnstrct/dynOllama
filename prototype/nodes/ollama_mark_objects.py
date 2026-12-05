# Image + prompt -> vision model in Ollama finds objects -> image with labelled boxes
# Engine: CPython3 or PythonNet3
# Ollama cannot paint images, so the model returns where the objects are (JSON)
# and this node draws the boxes on a copy of the image.
# IN[0] image:  output of Image.ReadFromFile (a file from File.FromPath or a file path also work)
# IN[1] prompt: what to mark, e.g. "windows and doors" or "all furniture"
# IN[2] model:  a model that can see images, e.g. "qwen3.5:9b" or "gemma4:12b" (empty = qwen3.5:9b)
# IN[3] run:    True sends the image to the model; False shows the image unchanged
# OUT:          new image (System.Drawing.Bitmap) -> Watch Image
#
# PORT: Lines starting with "PORT:" are instructions for the C# ZeroTouch version. Rules for all nodes: PORTING.md
# PORT: node     Vision.MarkObjects(Bitmap image, string prompt, string model = "qwen3.5:9b", bool run = false,
# PORT:          int maxSide = 1024, string host = "http://localhost:11434", double timeoutSeconds = 300)
# PORT: outputs  [MultiReturn] image (Bitmap), labels (List<string>), boxes (List<List<double>> x1, y1, x2, y2
# PORT:          as fractions 0-1 of the image size, top left origin), so the boxes can drive geometry later
# PORT: search   ollama, vision, detect, find, mark, boxes, objects
# PORT: shared   ImageCodec, OllamaClient, CoordinateFormat and Prompts in Core (also used by ImageToImage)
import json
import os
import urllib.error
import urllib.request

import clr
clr.AddReference("System.Drawing")
from System import Convert
from System.IO import MemoryStream
from System.Drawing import Bitmap, Brushes, Color, Font, FontStyle, Graphics, GraphicsUnit, Pen, Rectangle, SolidBrush
from System.Drawing.Drawing2D import InterpolationMode, PixelOffsetMode, SmoothingMode
from System.Drawing.Imaging import ImageFormat, PixelFormat
from System.Drawing.Text import TextRenderingHint

# PORT: the first four constants become optional parameters with the same default values
OLLAMA = "http://localhost:11434"
DEFAULT_MODEL = "qwen3.5:9b"
MAX_SIDE = 1024      # longer side of the image sent to the model (px); boxes are drawn on the original
TIMEOUT = 300        # seconds; the first call loads the model into GPU memory
COLORS = [(230, 25, 75), (0, 120, 200), (40, 160, 60), (245, 130, 0),
          (145, 30, 180), (0, 140, 140), (200, 40, 160), (120, 80, 0)]

# Models were taught to locate objects with instructions like this one.
# Labels come back in the language of your prompt.
# PORT: move to Prompts in Core as one constant with placeholders; keep the wording, the JSON example
# PORT: and the parser below rely on it
INSTRUCTION = (
    "Find every instance of the following in the image: {target}\n"
    'Reply with JSON only: {{"objects": [{{"{box_key}": {box_order}, "label": "short name"}}]}}\n'
    "Coordinates are integers from 0 to 1000, relative to the image width and height, "
    "with 0,0 in the top left corner. One box per object. "
    "Write each label in the same language as the description of what to find. "
    'If nothing matches, reply {{"objects": []}}.'
)


class OllamaError(ValueError):
    """Error with a ready-to-read message; Dynamo shows it as a warning on the node."""
    # PORT: internal OllamaException; the node catches it and throws new Exception(message)


def box_format(model):
    """Box key and number order the model family was trained with (scale 0-1000)."""
    # PORT: CoordinateFormat.ForModel(string model) in Core, shared with ImageToImage. Keep the rule:
    # PORT: model name contains "gemma" -> "box_2d" with y first, anything else -> "bbox_2d" with x first
    if "gemma" in model.lower():
        return "box_2d", "[y_min, x_min, y_max, x_max]", (1, 0, 3, 2)
    return "bbox_2d", "[x_min, y_min, x_max, y_max]", (0, 1, 2, 3)   # Qwen and most others


def schema(box_key):
    """Answer shape that Ollama forces on the model (the format field): pure JSON, nothing around it."""
    # PORT: build it as a JsonObject (System.Text.Json.Nodes) and keep the property order: box first, then label
    box = {"type": "array", "items": {"type": "number"}, "minItems": 4, "maxItems": 4}
    item = {"type": "object", "properties": {box_key: box, "label": {"type": "string"}},
            "required": [box_key, "label"]}
    return {"type": "object",
            "properties": {"objects": {"type": "array", "items": item, "maxItems": 50}},
            "required": ["objects"]}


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


def read_boxes(text, box_key, order):
    """Turns the model's answer into a list of (label, x1, y1, x2, y2), numbers 0-1 of the image size."""
    # PORT: parse with System.Text.Json; keep every rule: values <= 1 mean fractions, otherwise 0-1000,
    # PORT: swap reversed corners, clamp to the image, skip boxes thinner than 0.002 and exact repeats
    try:
        objects = json.loads(text)["objects"]
    except (ValueError, KeyError, TypeError):
        raise OllamaError("The model did not return valid JSON (the answer may be cut off), try a narrower prompt. "
                          "Start of the answer: " + text[:200])
    boxes = []
    for item in objects:
        try:
            numbers = [float(v) for v in item[box_key]]
            x1, y1, x2, y2 = (numbers[i] for i in order)
            label = str(item.get("label") or "?").strip()
        except (AttributeError, KeyError, TypeError, ValueError, IndexError):
            continue                                       # skip incomplete entries
        scale = 1.0 if max(numbers) <= 1.0 else 1000.0     # some models answer with fractions 0-1
        x1, x2 = sorted(min(max(v / scale, 0.0), 1.0) for v in (x1, x2))
        y1, y2 = sorted(min(max(v / scale, 0.0), 1.0) for v in (y1, y2))
        box = (label, round(x1, 3), round(y1, 3), round(x2, 3), round(y2, 3))
        if x2 - x1 > 0.002 and y2 - y1 > 0.002 and box not in boxes:   # no empty or repeated boxes
            boxes.append(box)
    return boxes


def draw_tag(g, text, font, color, x, y, image_width):
    """Text on a colored strip: above the point (x, y), or below it at the top edge of the image."""
    # PORT: Core helper shared with ImageToImage (its "label" operation draws the same tag)
    size = g.MeasureString(text, font)
    w, h = int(size.Width) + 6, int(size.Height) + 2
    x = max(0, min(int(x), image_width - w))
    y = int(y) - h if int(y) >= h else int(y)
    brush = SolidBrush(color)
    try:
        g.FillRectangle(brush, x, y, w, h)
        g.DrawString(text, font, Brushes.White, float(x + 3), float(y + 1))
    finally:
        brush.Dispose()


def draw_boxes(image, boxes, target):
    """Full-resolution copy of the image with boxes; the same label always gets the same color."""
    # PORT: same GDI+ calls; using blocks for Graphics, Pen, Font and SolidBrush; "Segoe UI" bold.
    # PORT: when nothing is found, also call DynamoServices.LogWarningMessageEvents.OnLogWarningMessage
    width, height = image.Width, image.Height
    result = Bitmap(width, height, PixelFormat.Format32bppArgb)
    g = Graphics.FromImage(result)
    try:
        g.DrawImage(image, Rectangle(0, 0, width, height))
        g.SmoothingMode = SmoothingMode.AntiAlias
        g.TextRenderingHint = TextRenderingHint.AntiAlias
        side = max(width, height)
        pen_width = max(2.0, round(side / 300.0))
        font = Font("Segoe UI", float(max(12, round(side / 45.0))), FontStyle.Bold, GraphicsUnit.Pixel)
        numbers = {}
        for label, x1, y1, x2, y2 in boxes:
            r, gr, b = COLORS[numbers.setdefault(label, len(numbers)) % len(COLORS)]
            color = Color.FromArgb(255, r, gr, b)
            left, top = int(round(x1 * width)), int(round(y1 * height))
            right, bottom = int(round(x2 * width)), int(round(y2 * height))
            pen = Pen(color, float(pen_width))
            try:
                g.DrawRectangle(pen, left, top, right - left, bottom - top)
            finally:
                pen.Dispose()
            draw_tag(g, label, font, color, left, top, width)
        if not boxes:
            draw_tag(g, "Not found: " + target[:60], font, Color.FromArgb(255, 90, 90, 90), 0, 0, width)
        font.Dispose()
    finally:
        g.Dispose()
    return result


if len(IN) < 4:                 # PORT: Python only; a C# node always has all its parameters
    raise OllamaError("This node needs 4 inputs: image, prompt, model, run. Add the missing ones with the + button.")
image = load_image(IN[0])
if not IN[3]:
    # PORT: return new Bitmap(image), not the same instance: Dynamo may dispose objects it got from a node
    OUT = image                                            # preview: the image unchanged until you run it
else:
    model = str(IN[2] or "").strip() or DEFAULT_MODEL
    target = str(IN[1] or "").strip() or "every distinct object"
    box_key, box_order, order = box_format(model)
    check_model(model)
    # PORT: OllamaClient.ChatWithImages with the format schema; keep all options below unchanged
    data = {
        "model": model,
        "messages": [{"role": "user",
                      "content": INSTRUCTION.format(target=target, box_key=box_key, box_order=box_order),
                      "images": [image_to_base64(image)]}],
        "stream": False,
        "think": False,
        "format": schema(box_key),
        # low temperature = more precise boxes; the repetition penalty (1.5 by default in qwen3.5)
        # discourages repeating the same labels and digits, which a list of boxes needs
        "options": {"num_ctx": 8192, "num_predict": 4096, "temperature": 0.2, "presence_penalty": 0},
    }
    answer = call_ollama("/api/chat", data, TIMEOUT)["message"]["content"]
    OUT = draw_boxes(image, read_boxes(answer, box_key, order), target)
