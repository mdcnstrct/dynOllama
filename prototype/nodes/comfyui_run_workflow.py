# ComfyUI workflow + parameters -> images, through the local ComfyUI API
# Engine: CPython3 or PythonNet3
# IN[0] workflow:   path to a workflow saved in API format (ComfyUI menu: Workflow > Export (API)),
#                   a file from File.FromPath, or the JSON text itself
# IN[1] parameters: dictionary "node title.input" -> value, e.g. from the ComfyUI parameters node after
#                   Dictionary.SetValueAtKeys, or only the values you change: {"Prompt.text": "a smug llama"};
#                   for a Load Image node give an image (Image.ReadFromFile) or a path to an image file:
#                   {"Input image.image": image}; empty = run the workflow as saved
# IN[2] run:        True queues the workflow in ComfyUI
# OUT:              list of the generated images (Bitmap) -> Watch Image; a message when something went wrong
#
# Keys: "node title.input"; a node id works instead of the title ("6.text", "459:500.text" inside a subgraph),
# and so does "title [id]", which the parameters node gives to nodes with the same title. Titles and input
# names may contain dots ("Generate Text.sampling_mode.temperature"). Change the seed, otherwise ComfyUI
# returns the cached result of the previous run. On a 12 GB card free the GPU first: Ollama.Unload before
# this node, FREE_AFTER = True after it.
import base64
import json
import mimetypes
import os
import re
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

import clr
clr.AddReference("System.Drawing")
from System import Convert
from System.IO import MemoryStream
from System.Drawing import Bitmap
from System.Drawing.Imaging import ImageFormat

COMFY = "http://127.0.0.1:8188"
TIMEOUT = 600        # seconds for the whole run; loading a large model the first time takes a while
FREE_AFTER = False   # True: ComfyUI unloads its models after the run, so Ollama gets the GPU memory back
IMAGE_FILES = (".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff")


class ComfyError(Exception):
    """Error with a ready-to-read message for the user."""


def http(method, path, body=None, content_type="application/json", timeout=30):
    """Sends a request to ComfyUI and returns the answer as bytes."""
    headers = {"Content-Type": content_type} if body is not None else {}
    request = urllib.request.Request(COMFY + path, data=body, headers=headers, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))   # direct, past a corporate proxy
    try:
        with opener.open(request, timeout=timeout) as response:
            return response.read()
    except urllib.error.HTTPError as ex:
        raise ComfyError(rejected(ex.code, ex.read().decode("utf-8", "replace")))
    except urllib.error.URLError as ex:
        raise ComfyError("Cannot connect to ComfyUI at {} ({}). Is ComfyUI running? Check the address and port."
                         .format(COMFY, ex.reason))
    except OSError as ex:
        raise ComfyError("ComfyUI did not answer in time or the connection was closed: {}".format(ex))


def http_json(method, path, data=None, timeout=30):
    body = None if data is None else json.dumps(data).encode("utf-8")
    return json.loads(http(method, path, body, timeout=timeout).decode("utf-8"))


def rejected(code, text):
    """Readable text for an error answer, e.g. a workflow that ComfyUI refused to queue."""
    try:
        answer = json.loads(text)
    except ValueError:
        return "ComfyUI returned error {}: {}".format(code, text[:300])
    parts = []
    error = answer.get("error")
    if isinstance(error, dict):
        parts.append(" ".join(str(error.get(k) or "") for k in ("message", "details")).strip())
    elif error:
        parts.append(str(error))
    for node_id, node in (answer.get("node_errors") or {}).items():
        for e in node.get("errors", []):
            parts.append("node {} ({}): {} {}".format(node_id, node.get("class_type", "?"),
                                                      e.get("message", ""), e.get("details", "")).strip())
    return "ComfyUI refused the workflow: " + ("; ".join(p for p in parts if p) or "error {}".format(code))


def load_workflow(value):
    """Workflow in API format from a path, a File.FromPath file or JSON text."""
    if value is None:
        raise ComfyError("No workflow on IN[0]. Connect the path of a workflow saved with Workflow > Export (API).")
    if hasattr(value, "FullName"):
        value = value.FullName
    text = str(value).strip()
    if not text.startswith("{"):
        path = text.strip('"')
        if not os.path.isfile(path):
            raise ComfyError("Workflow file not found: {}".format(path))
        with open(path, encoding="utf-8") as f:
            text = f.read()
    try:
        workflow = json.loads(text)
    except ValueError as ex:
        raise ComfyError("The workflow is not valid JSON: {}".format(ex))
    if "nodes" in workflow and "links" in workflow:
        raise ComfyError("This is the regular workflow format. In ComfyUI use Workflow > Export (API) and connect that file.")
    if not workflow or not all(isinstance(n, dict) and "class_type" in n for n in workflow.values()):
        raise ComfyError("IN[0] is not a workflow in API format (Workflow > Export (API) in ComfyUI).")
    return workflow


def pairs(value):
    """(key, value) pairs from a Dynamo dictionary, a Python dict or JSON text."""
    if value is None or value == "":
        return []
    if isinstance(value, str):
        try:
            value = json.loads(value)
        except ValueError:
            raise ComfyError("IN[1] is text but not JSON. Use a dictionary, e.g. from the ComfyUI parameters node.")
    if isinstance(value, dict):
        return list(value.items())
    if hasattr(value, "Keys") and hasattr(value, "Values"):
        return list(zip(list(value.Keys), list(value.Values)))
    raise ComfyError("IN[1] must be a dictionary, e.g. from the ComfyUI parameters node or a Code Block: {\"Prompt.text\": \"...\"}")


def title(node):
    """Title as ComfyUI shows it (the node type when the node has none), with spaces tidied.
    The same rule as in the parameters node, so its keys always fit."""
    return " ".join(str((node.get("_meta") or {}).get("title") or node["class_type"]).split())


def in_order(workflow):
    return sorted(workflow.items(), key=lambda kv: (len(kv[0]), kv[0]))


def titles(workflow):
    return ", ".join("{} ({})".format(title(n), i) for i, n in in_order(workflow))


def node_ids(workflow, name):
    """Ids of the nodes with this id, title or "title [id]"."""
    name = " ".join(name.split())
    if name in workflow:
        return [name]
    tagged = re.match(r"^(.*) \[([^\]]+)\]$", name)
    if tagged and tagged.group(2) in workflow:
        return [tagged.group(2)]
    return [i for i, n in in_order(workflow) if title(n) == name]


def resolve(workflow, key):
    """(node id, input name) for the key "node title.input". Titles and input names can hold dots too
    ("Qwen Image 2.1 Cache.model", "Generate Text.sampling_mode.temperature"), so each dot is tried in turn
    until the part before it is a node and the part after it is one of that node's inputs."""
    key = str(key).strip()
    clash = missing = None
    for i, ch in enumerate(key):
        if ch != ".":
            continue
        name, field = key[:i], key[i + 1:]
        found = node_ids(workflow, name)
        if len(found) == 1 and field in workflow[found[0]]["inputs"]:
            return found[0], field
        if len(found) == 1:
            missing = missing or (name, field, found[0])
        elif found:
            clash = clash or (name, found)
    if missing:
        name, field, nid = missing
        raise ComfyError("Node '{}' has no input '{}'. Its inputs: {}"
                         .format(name, field, ", ".join(workflow[nid]["inputs"])))
    if clash:
        name, found = clash
        raise ComfyError("The title '{}' fits nodes {}. Rename them in ComfyUI (right click > Title) or use "
                         "'{} [{}]' in the key.".format(name, ", ".join(found), name, found[0]))
    if "." not in key:
        raise ComfyError("'{}' needs the form 'node title.input', e.g. 'KSampler.seed'.".format(key))
    raise ComfyError("No node title at the start of '{}'. Nodes in the workflow: {}".format(key, titles(workflow)))


def plain(value, key):
    """The value as plain Python data for the JSON sent to ComfyUI. Dynamo hands nested dictionaries and
    lists back as .NET objects (e.g. Dictionary[Object,Object] for "Compare Images.compare_view"),
    which JSON cannot hold."""
    if value is None or isinstance(value, (bool, int, float, str)):
        return value
    if isinstance(value, dict):
        return {str(k): plain(v, key) for k, v in value.items()}
    if hasattr(value, "Keys") and hasattr(value, "Values"):          # .NET or Dynamo dictionary
        return {str(k): plain(v, key) for k, v in zip(list(value.Keys), list(value.Values))}
    if isinstance(value, (list, tuple)) or hasattr(value, "__iter__"):   # .NET or Dynamo list
        return [plain(v, key) for v in value]
    raise ComfyError("'{}' holds a {}, which cannot be sent to ComfyUI. Use text, a number, True/False, "
                     "or a list or dictionary of those.".format(key, type(value).__name__))


def same_type(old, new):
    """Dynamo sends whole numbers as 7.0 now and then; ComfyUI wants an int where the workflow has one."""
    if isinstance(old, dict) and "__value__" in old and isinstance(new, list):
        return {"__value__": new}               # a list widget: unwrapped, ComfyUI could read it as a link
    if isinstance(old, bool):
        return bool(new)
    if isinstance(old, int) and isinstance(new, float) and new.is_integer():
        return int(new)
    if isinstance(old, str) and not isinstance(new, str):
        return str(new)
    return new


def png_bytes(image):
    stream = MemoryStream()
    try:
        image.Save(stream, ImageFormat.Png)
        return base64.b64decode(Convert.ToBase64String(stream.ToArray()))   # .NET bytes -> Python bytes, fast
    finally:
        stream.Dispose()


def bitmap(data):
    stream = MemoryStream(Convert.FromBase64String(base64.b64encode(data).decode("ascii")))
    try:
        loaded = Bitmap(stream)
        try:
            return Bitmap(loaded)               # a copy that does not need the stream any more
        finally:
            loaded.Dispose()
    finally:
        stream.Dispose()


def image_file(value):
    """(file name, bytes) when the value is an image to send to ComfyUI, else None."""
    if hasattr(value, "FullName"):              # file from File.FromPath
        value = value.FullName
    if isinstance(value, str):
        path = value.strip().strip('"')
        if not (os.path.isabs(path) and path.lower().endswith(IMAGE_FILES)):
            return None                         # e.g. "example.png": already in ComfyUI's input folder
        if not os.path.isfile(path):
            raise ComfyError("Image file not found: {}".format(path))
        with open(path, "rb") as f:
            return "dynamo_{}{}".format(uuid.uuid4().hex[:12], os.path.splitext(path)[1].lower()), f.read()
    if hasattr(value, "Width") and hasattr(value, "Save"):   # Bitmap, e.g. from Image.ReadFromFile
        return "dynamo_{}.png".format(uuid.uuid4().hex[:12]), png_bytes(value)
    return None


def upload(name, data):
    """Sends the file to ComfyUI's input folder and returns the name a Load Image node needs."""
    boundary = "----dynOllama" + uuid.uuid4().hex
    lines = []
    for key, val in (("type", "input"), ("overwrite", "true")):
        lines += [b"--" + boundary.encode(), 'Content-Disposition: form-data; name="{}"'.format(key).encode(), b"", val.encode()]
    lines += [b"--" + boundary.encode(),
              'Content-Disposition: form-data; name="image"; filename="{}"'.format(name).encode(),
              "Content-Type: {}".format(mimetypes.guess_type(name)[0] or "application/octet-stream").encode(),
              b"", data, b"--" + boundary.encode() + b"--", b""]
    answer = json.loads(http("POST", "/upload/image", b"\r\n".join(lines),
                             "multipart/form-data; boundary=" + boundary, timeout=60).decode("utf-8"))
    return answer["subfolder"] + "/" + answer["name"] if answer.get("subfolder") else answer["name"]


def wait_for(prompt_id, workflow):
    """Polls the history until the run ends; returns its outputs."""
    deadline = time.time() + TIMEOUT
    while time.time() < deadline:
        entry = http_json("GET", "/history/" + prompt_id).get(prompt_id)
        if entry:
            status = entry.get("status") or {}
            if status.get("status_str") == "error":
                for event, data in status.get("messages", []):
                    if event == "execution_error":
                        nid = str(data.get("node_id", "?"))
                        name = title(workflow[nid]) if nid in workflow else data.get("node_type", "?")
                        raise ComfyError("ComfyUI stopped at node {} ({}): {}"
                                         .format(nid, name, str(data.get("exception_message", "")).strip()))
                    if event == "execution_interrupted":
                        raise ComfyError("The run was interrupted in ComfyUI.")
                raise ComfyError("ComfyUI reported an error without details. Check its console window.")
            return entry.get("outputs") or {}
        time.sleep(1)
    raise ComfyError("ComfyUI did not finish within {} s. The run may still be going: check the ComfyUI window, "
                     "or raise TIMEOUT at the top of this node.".format(TIMEOUT))


def run_workflow(workflow, parameters):
    for key, value in parameters:
        nid, field = resolve(workflow, key)
        inputs = workflow[nid]["inputs"]
        image = image_file(value)
        inputs[field] = upload(*image) if image else same_type(inputs[field], plain(value, key))
    prompt_id = http_json("POST", "/prompt", {"prompt": workflow, "client_id": uuid.uuid4().hex})["prompt_id"]
    outputs = wait_for(prompt_id, workflow)
    found = {"output": [], "temp": []}         # Save Image gives "output", Preview Image gives "temp"
    for nid in sorted(outputs, key=lambda k: (len(k), k)):   # node ids may look like "459:500" (subgraphs)
        for item in outputs[nid].get("images", []):
            found.setdefault(item.get("type", "output"), []).append(item)
    items = found["output"] or found["temp"]
    if not items:
        raise ComfyError("The workflow finished but returned no images. Does it end with a Save Image node?")
    result = []
    for item in items:
        query = urllib.parse.urlencode({"filename": item["filename"], "subfolder": item.get("subfolder", ""),
                                        "type": item.get("type", "output")})
        result.append(bitmap(http("GET", "/view?" + query, timeout=60)))
    return result


if len(IN) < 3:
    OUT = "This node needs 3 inputs: workflow, parameters, run. Add the missing ones with the + button."
elif not IN[2]:
    OUT = "Set 'run' to True to queue the workflow in ComfyUI."
else:
    try:
        OUT = run_workflow(load_workflow(IN[0]), pairs(IN[1]))
    except ComfyError as ex:
        OUT = str(ex)
    finally:
        if FREE_AFTER:
            try:   # the answer is empty, so it is not read as JSON
                http("POST", "/free", json.dumps({"unload_models": True, "free_memory": True}).encode("utf-8"))
            except ComfyError:
                pass
