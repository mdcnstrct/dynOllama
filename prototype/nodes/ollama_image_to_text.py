# Image + prompt -> vision model in Ollama -> answer as text
# Engine: CPython3 or PythonNet3
# IN[0] image:  output of Image.ReadFromFile (a file from File.FromPath or a file path also work)
# IN[1] prompt: question about the image, e.g. "Describe this floor plan. How many rooms do you see?"
# IN[2] model:  a model that can see images, e.g. "qwen3.5:9b" or "gemma4:12b" (empty = qwen3.5:9b)
# IN[3] run:    True sends the image and the prompt to the model
# OUT:          the model's answer (text) -> Watch
#
# PORT: Lines starting with "PORT:" are instructions for the C# ZeroTouch version. Rules for all nodes: PORTING.md
# PORT: node     Vision.ImageToText(Bitmap image, string prompt, string model = "qwen3.5:9b", bool run = false,
# PORT:          bool think = false, int maxSide = 1024, string host = "http://localhost:11434",
# PORT:          double timeoutSeconds = 300)
# PORT: outputs  string "answer" (empty when run is false, like Ollama.Chat)
# PORT: search   ollama, vision, image, describe, analyze, llm, ai
# PORT: shared   ImageCodec.ToBase64Png, OllamaClient.Capabilities and OllamaClient.ChatWithImages (all in Core);
# PORT:          the same code serves MarkObjects, ImageToImage and the active view analysis
import json
import os
import urllib.error
import urllib.request

import clr
clr.AddReference("System.Drawing")
from System import Convert
from System.IO import MemoryStream
from System.Drawing import Bitmap, Color, Graphics, Rectangle
from System.Drawing.Drawing2D import InterpolationMode, PixelOffsetMode
from System.Drawing.Imaging import ImageFormat, PixelFormat

# PORT: the constants below become optional parameters with the same default values
OLLAMA = "http://localhost:11434"
DEFAULT_MODEL = "qwen3.5:9b"
MAX_SIDE = 1024      # longer side of the image sent to the model (px); for small text in drawings use 1536
THINK = False        # True: the model "thinks" first (sometimes more accurate, but several times slower)
TIMEOUT = 300        # seconds; the first call loads the model into GPU memory


class OllamaError(Exception):
    """Error with a ready-to-read message for the user."""
    # PORT: internal OllamaException in Core; the node catches it and throws new Exception(message),
    # PORT: so Dynamo shows the message as the node warning (see Ollama.Chat)


def load_image(value):
    """Returns a Bitmap from Image.ReadFromFile, from a File.FromPath file or from a file path."""
    # PORT: the C# parameter is typed System.Drawing.Bitmap, so Dynamo checks the type and the path and
    # PORT: FileInfo branches below are not needed; only keep the null check with the same message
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
    # PORT: ImageCodec.ToBase64Png(Bitmap image, int maxSide) in Core. Same steps: never upscale,
    # PORT: Format24bppRgb, Clear(White) for transparent images, HighQualityBicubic + PixelOffsetMode.HighQuality,
    # PORT: PNG into a MemoryStream, Convert.ToBase64String; dispose everything with using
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
    # PORT: reuse OllamaClient.Send in Core; it already maps 404, connection errors and
    # PORT: timeouts to readable messages. Keep the texts of the messages below in the C# version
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
    # PORT: OllamaClient.Capabilities(host, model) with a session cache; a missing "capabilities" field
    # PORT: (old Ollama versions) must not block the call
    capabilities = call_ollama("/api/show", {"model": model}, 30).get("capabilities")
    if capabilities is not None and "vision" not in capabilities:
        raise OllamaError("Model '{}' cannot see images (it supports: {}). Use e.g. qwen3.5:9b or gemma4:12b."
                          .format(model, ", ".join(capabilities)))


if len(IN) < 4:                 # PORT: Python only; a C# node always has all its parameters
    OUT = "This node needs 4 inputs: image, prompt, model, run. Add the missing ones with the + button."
elif not IN[3]:
    OUT = "Set 'run' to True to send the image and the prompt to the model."   # PORT: return "" instead
else:
    model = str(IN[2] or "").strip() or DEFAULT_MODEL
    prompt = str(IN[1] or "").strip() or "Describe in detail what you see in this image."   # PORT: same default
    try:
        image = load_image(IN[0])
        check_model(model)
        # PORT: OllamaClient.ChatWithImages(host, model, prompt, images, format: null, options, think, timeout)
        # PORT: builds exactly this request; "images" is a JSON array of base64 strings inside the user message
        data = {
            "model": model,
            # the image travels with the message: a list of images as base64 text
            "messages": [{"role": "user", "content": prompt, "images": [image_to_base64(image)]}],
            "stream": False,
            "think": THINK,
            # a 1024 px image takes roughly a thousand tokens, the rest is for the prompt and the answer;
            # with THINK = True give it more, e.g. 16384
            "options": {"num_ctx": 8192},
        }
        answer = call_ollama("/api/chat", data, TIMEOUT)["message"]["content"].strip()
        OUT = answer or "The model returned an empty answer. Try another prompt or model."   # PORT: throw this
    except OllamaError as ex:
        OUT = str(ex)            # PORT: throw new Exception(ex.Message) instead of returning the text
