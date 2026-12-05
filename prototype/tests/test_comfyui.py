# Tests of the two ComfyUI nodes against a fake ComfyUI server (fake_comfy.py). The .NET classes the nodes use
# are replaced by small stand-ins below, so only Python 3 and Pillow are needed. Run: python tests/test_comfyui.py
# The C# port has the same checks in tests/dynOllama.Tests (ComfyWorkflowTests, ComfyClientTests).
import base64, io, json, os, shutil, struct, sys, tempfile, types
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
NODES = os.path.join(HERE, "..", "nodes")
FIXTURE = os.path.join(HERE, "..", "..", "tests", "fixtures", "qwen_image_2_1_edit_api.json")
RUN = open(os.path.join(NODES, "comfyui_run_workflow.py"), encoding="utf-8").read()
PARAMS = open(os.path.join(NODES, "comfyui_parameters.py"), encoding="utf-8").read()
for name, code in (("run node", RUN), ("parameters node", PARAMS)):
    assert chr(0x2014) not in code and chr(0x2013) not in code, "long dash in the " + name


# ---- stand-ins for the .NET classes the nodes use (clr, Convert, MemoryStream, Bitmap, ImageFormat)
def module(name, **attrs):
    m = types.ModuleType(name); m.__dict__.update(attrs); sys.modules[name] = m; return m
class Convert:
    @staticmethod
    def ToBase64String(b): return base64.b64encode(bytes(b)).decode()
    @staticmethod
    def FromBase64String(s): return base64.b64decode(s)
class MemoryStream:
    def __init__(self, data=b""): self.data = bytes(data)
    def ToArray(self): return self.data
    def Dispose(self): pass
class Bitmap:
    def __init__(self, src):
        if isinstance(src, str): self.png = open(src, "rb").read()
        elif isinstance(src, MemoryStream): self.png = src.data
        elif isinstance(src, Bitmap): self.png = src.png
        else: raise TypeError(src)
        if self.png[:8] != b"\x89PNG\r\n\x1a\n": raise ValueError("not a PNG")
        self.Width, self.Height = struct.unpack(">II", self.png[16:24])
    def Save(self, stream, fmt): stream.data = self.png
    def Dispose(self): pass
class ImageFormat: Png = "png"
module("clr", AddReference=lambda name: None)
module("System", Convert=Convert)
module("System.IO", MemoryStream=MemoryStream)
module("System.Drawing", Bitmap=Bitmap)
module("System.Drawing.Imaging", ImageFormat=ImageFormat)


# ---- what Dynamo hands back to a Python node: nested dictionaries and lists as .NET objects, not dict/list
class NetDict:
    def __init__(self, d): self.Keys, self.Values = list(d), [to_dynamo(v) for v in d.values()]
class NetList:
    def __init__(self, items): self._items = [to_dynamo(v) for v in items]
    def __iter__(self): return iter(self._items)
def to_dynamo(value):
    if isinstance(value, dict): return NetDict(value)
    if isinstance(value, list): return NetList(value)
    return value


import fake_comfy
from PIL import Image
os.chdir(tempfile.mkdtemp(prefix="comfyui_tests_"))   # the files below go to a fresh temporary folder
URL = fake_comfy.start(); S = fake_comfy.STATE
Bitmap = sys.modules["System.Drawing"].Bitmap
def workflow(**extra):
    w = {
        "3": {"class_type": "KSampler", "inputs": {"seed": 1, "steps": 20, "cfg": 7.5, "sampler_name": "euler", "model": ["4", 0], "positive": ["6", 0], "negative": ["7", 0]}, "_meta": {"title": "KSampler"}},
        "4": {"class_type": "CheckpointLoaderSimple", "inputs": {"ckpt_name": "x.safetensors"}, "_meta": {"title": "Load Checkpoint"}},
        "6": {"class_type": "CLIPTextEncode", "inputs": {"text": "old prompt", "clip": ["4", 1]}, "_meta": {"title": "CLIP Text Encode (Prompt)"}},
        "7": {"class_type": "CLIPTextEncode", "inputs": {"text": "blurry", "clip": ["4", 1]}, "_meta": {"title": "CLIP Text Encode (Prompt)"}},
        "10": {"class_type": "LoadImage", "inputs": {"image": "example.png", "upload": "image"}, "_meta": {"title": "Input image"}},
        "9": {"class_type": "SaveImage", "inputs": {"filename_prefix": "ComfyUI", "images": ["3", 0]}, "_meta": {"title": "Save Image"}},
    }
    w.update(extra); return w
def run(IN, free=False):
    code = RUN.replace('COMFY = "http://127.0.0.1:8188"', 'COMFY = "%s"' % URL).replace("FREE_AFTER = False", "FREE_AFTER = %s" % free)
    g = {"IN": IN}; exec(compile(code, "run.py", "exec"), g); return g["OUT"]
def params(IN):
    g = {"IN": IN}; exec(compile(PARAMS, "params.py", "exec"), g); return g["OUT"]
os.makedirs("tmp", exist_ok=True)
json.dump(workflow(), open("tmp/wf_api.json", "w"))
json.dump({"nodes": [], "links": []}, open("tmp/wf_gui.json", "w"))
b = io.BytesIO(); Image.new("RGB", (40, 30), "blue").save(b, "PNG"); open("tmp/in.png", "wb").write(b.getvalue())
b = io.BytesIO(); Image.new("RGB", (40, 30), "green").save(b, "JPEG"); open("tmp/in.jpg", "wb").write(b.getvalue())
img = Bitmap(os.path.abspath("tmp/in.png"))
class FileInfo:                      # stand-in for File.FromPath
    def __init__(self, p): self.FullName = p
class DsDict:                        # stand-in for a DesignScript Dictionary
    def __init__(self, d): self.Keys, self.Values = list(d), list(d.values())
fails = 0
def check(name, ok, detail=""):
    global fails
    print(("ok   " if ok else "FAIL ") + name + ("" if ok else "  -> " + str(detail))); fails += 0 if ok else 1

print("== parameters node")
out = params(["tmp/wf_api.json"])
defaults, keys = out
expected = ["KSampler.seed", "KSampler.steps", "KSampler.cfg", "KSampler.sampler_name", "Load Checkpoint.ckpt_name",
            "CLIP Text Encode (Prompt) [6].text", "CLIP Text Encode (Prompt) [7].text", "Save Image.filename_prefix", "Input image.image"]
check("keys: literal inputs only, workflow order, ids for repeated titles", keys == expected, keys)
check("defaults hold the workflow values", defaults["KSampler.seed"] == 1 and defaults["CLIP Text Encode (Prompt) [7].text"] == "blurry" and defaults["Input image.image"] == "example.png", defaults)
check("links and 'upload' are left out", not any(k.endswith((".model", ".clip", ".images", ".upload")) for k in keys))
check("filter (text)", params(["tmp/wf_api.json", "seed"])[1] == ["KSampler.seed"])
check("filter (list, any case)", params(["tmp/wf_api.json", ["prompt", "INPUT IMAGE"]])[1] == expected[5:7] + ["Input image.image"])
check("filter with no match", params(["tmp/wf_api.json", "zzz"]).startswith("No parameters found for the filter"))
check("UI format", "regular workflow format" in params(["tmp/wf_gui.json"]))
check("JSON text and File.FromPath", params([json.dumps(workflow())])[1] == expected and params([FileInfo("tmp/wf_api.json")])[1] == expected)

print("== run node")
# the chain: parameters -> Dictionary.SetValueAtKeys -> run (full dictionary, a Bitmap for Load Image)
d = dict(defaults); d.update({"CLIP Text Encode (Prompt) [6].text": "a smug llama", "KSampler.seed": 42.0, "Input image.image": img})
out = run(["tmp/wf_api.json", d, True]); sent = S["prompts"][-1]
check("full dictionary from the parameters node runs", isinstance(out, list) and len(out) == 2, out)
check("'title [id]' keys hit the right node", sent["6"]["inputs"]["text"] == "a smug llama" and sent["7"]["inputs"]["text"] == "blurry", (sent["6"], sent["7"]))
check("seed 42.0 sent as int", sent["3"]["inputs"]["seed"] == 42 and type(sent["3"]["inputs"]["seed"]) is int)
check("Bitmap uploaded as PNG and set on Load Image", sent["10"]["inputs"]["image"] == S["uploads"][-1][0] and S["uploads"][-1][2] == "image/png", S["uploads"][-1])
check("links stay links", sent["3"]["inputs"]["model"] == ["4", 0])
# partial dictionary; image as a path and as a File.FromPath file (jpg keeps its format); ComfyUI file name passes through
run(["tmp/wf_api.json", DsDict({"Input image.image": os.path.abspath("tmp/in.jpg")}), True])
check("path to a jpg uploaded as jpg", S["uploads"][-1][2] == "image/jpeg" and S["prompts"][-1]["10"]["inputs"]["image"].endswith(".jpg"), S["uploads"][-1])
run(["tmp/wf_api.json", {"Input image.image": FileInfo(os.path.abspath("tmp/in.png"))}, True])
check("File.FromPath image uploaded", S["prompts"][-1]["10"]["inputs"]["image"] == S["uploads"][-1][0])
n = len(S["uploads"]); run(["tmp/wf_api.json", {"Input image.image": "other.png"}, True])
check("a ComfyUI file name is sent as it is", S["prompts"][-1]["10"]["inputs"]["image"] == "other.png" and len(S["uploads"]) == n)
check("missing image file", run(["tmp/wf_api.json", {"Input image.image": os.path.abspath("tmp/nope.png")}, True]).startswith("Image file not found"))
check("by node id", (run(["tmp/wf_api.json", {"7.text": "neg"}, True]), S["prompts"][-1]["7"]["inputs"]["text"])[1] == "neg")
out = run(["tmp/wf_api.json", {"CLIP Text Encode (Prompt).text": "a"}, True])
check("repeated title explains the '[id]' form", "fits nodes 6, 7" in out and "'CLIP Text Encode (Prompt) [6]'" in out, out)
out = run(["tmp/wf_api.json", {"Promt.text": "a"}, True])
check("unknown title lists nodes", out.startswith("No node title at the start of 'Promt.text'") and "KSampler (3)" in out, out)
check("key without a dot", run(["tmp/wf_api.json", {"seed": 1}, True]).startswith("'seed' needs the form"))
check("unknown input lists inputs", "has no input 'sed'" in run(["tmp/wf_api.json", {"KSampler.sed": 1}, True]))
check("empty dictionary runs the workflow as saved", isinstance(run(["tmp/wf_api.json", None, True]), list))
check("run False", run(["tmp/wf_api.json", {}, False]).startswith("Set 'run' to True"))
check("too few inputs", run(["tmp/wf_api.json", {}]).startswith("This node needs 3 inputs"))
out = run([json.dumps(workflow(**{"5": {"class_type": "BadNode", "inputs": {}}})), None, True])
check("refused workflow", out.startswith("ComfyUI refused the workflow") and "Value not in list" in out, out)
out = run([json.dumps(workflow(**{"5": {"class_type": "FailNode", "inputs": {}, "_meta": {"title": "Upscale"}}})), None, True])
check("execution error", out == "ComfyUI stopped at node 5 (Upscale): CUDA out of memory", out)
f0 = S["free"]; run(["tmp/wf_api.json", None, True], free=True)
check("FREE_AFTER", S["free"] == f0 + 1)
g = {"IN": ["tmp/wf_api.json", None, True]}; exec(RUN.replace('COMFY = "http://127.0.0.1:8188"', 'COMFY = "http://127.0.0.1:9"'), g)
check("ComfyUI not running", g["OUT"].startswith("Cannot connect to ComfyUI"), g["OUT"])

print("== subgraph workflow like Qwen Image 2.1 (ids '459:500', dots in titles and input names)")
qwen = {
    "461": {"class_type": "SaveImageAdvanced", "inputs": {"filename_prefix": "qwen", "images": ["459:457", 0]}, "_meta": {"title": "Save Image (Advanced)"}},
    "470": {"class_type": "LoadImage", "inputs": {"image": "a.png", "upload": "image"}, "_meta": {"title": "Load Image"}},
    "504": {"class_type": "LoadImage", "inputs": {"image": "b.png", "upload": "image"}, "_meta": {"title": "Load Image"}},
    "505": {"class_type": "LoadImage", "inputs": {"image": "c.png", "upload": "image"}, "_meta": {"title": "Load Image"}},
    "459:453": {"class_type": "CLIPLoader", "inputs": {"clip_name": "qwen_vl.safetensors", "type": "qwen_image"}, "_meta": {"title": "Load CLIP"}},
    "459:477": {"class_type": "CLIPLoader", "inputs": {"clip_name": "qwen_3b.safetensors", "type": "qwen_image"}, "_meta": {"title": "Load CLIP"}},
    "459:458": {"class_type": "KSampler", "inputs": {"seed": 5, "steps": 30, "model": ["459:451", 0]}},          # no _meta
    "459:469": {"class_type": "QwenImageCache", "inputs": {"cache_mode": "auto", "model": ["459:451", 0]}, "_meta": {"title": "Qwen Image 2.1 Cache"}},
    "459:479": {"class_type": "PrimitiveStringMultiline", "inputs": {"value": "You enhance prompts."}, "_meta": {"title": "Text  (System Prompt) "}},
    "459:500": {"class_type": "TextGenerate", "inputs": {"prompt": "a llama", "sampling_mode": "on", "sampling_mode.temperature": 0.7,
                "sampling_mode.top_k": 20, "max_length": 256, "clip": ["459:477", 0], "system_prompt": ["459:479", 0]}, "_meta": {"title": "Generate Text"}},
}
json.dump(qwen, open("tmp/qwen_api.json", "w"))
qd, qk = params(["tmp/qwen_api.json"])
check("dotted input names keep the whole name", "Generate Text.sampling_mode.temperature" in qk and "Generate Text.sampling_mode.top_k" in qk, qk)
check("node without _meta keyed by its type", "KSampler.seed" in qk, qk)
check("odd spaces in a title are tidied", "Text (System Prompt).value" in qk, qk)
check("repeated titles get subgraph ids", "Load CLIP [459:453].clip_name" in qk and "Load Image [504].image" in qk, qk)
q = dict(qd); q.update({"Generate Text.sampling_mode.temperature": 0.2, "Generate Text.sampling_mode": "off", "Generate Text.prompt": "a smug llama",
                        "KSampler.seed": 99.0, "Text (System Prompt).value": "Be short.", "Qwen Image 2.1 Cache.cache_mode": "off",
                        "Load CLIP [459:477].clip_name": "other.safetensors", "Load Image [504].image": img})
out = run(["tmp/qwen_api.json", q, True]); sent = S["prompts"][-1]
check("full Qwen dictionary runs", isinstance(out, list) and len(out) == 2, out)
g = sent["459:500"]["inputs"]
check("'Generate Text.sampling_mode.temperature' lands on the right input", g["sampling_mode.temperature"] == 0.2 and g["sampling_mode"] == "off" and g["prompt"] == "a smug llama", g)
check("no stray inputs were added", set(g) == set(qwen["459:500"]["inputs"]), set(g) ^ set(qwen["459:500"]["inputs"]))
check("title with a dot (Qwen Image 2.1 Cache)", sent["459:469"]["inputs"]["cache_mode"] == "off")
check("node without _meta by type, seed as int", sent["459:458"]["inputs"]["seed"] == 99 and type(sent["459:458"]["inputs"]["seed"]) is int)
check("title with odd spaces", sent["459:479"]["inputs"]["value"] == "Be short.")
check("'[459:477]' hits the second Load CLIP only", sent["459:477"]["inputs"]["clip_name"] == "other.safetensors" and sent["459:453"]["inputs"]["clip_name"] == "qwen_vl.safetensors")
check("'Load Image [504]' gets the upload, the others stay", sent["504"]["inputs"]["image"] == S["uploads"][-1][0] and sent["470"]["inputs"]["image"] == "a.png" and sent["505"]["inputs"]["image"] == "c.png")
check("links inside the subgraph stay links", g["clip"] == ["459:477", 0] and g["system_prompt"] == ["459:479", 0])
run(["tmp/qwen_api.json", {"459:500.sampling_mode.top_k": 5, "Text  (System Prompt) .value": "x"}, True]); sent = S["prompts"][-1]
check("by subgraph node id, and a key typed with the original spaces", sent["459:500"]["inputs"]["sampling_mode.top_k"] == 5 and sent["459:479"]["inputs"]["value"] == "x")
out = run(["tmp/qwen_api.json", {"Generate Text.sampling_mode.temp": 1}, True])
check("unknown dotted input names the node and lists its inputs", out.startswith("Node 'Generate Text' has no input 'sampling_mode.temp'") and "sampling_mode.temperature" in out, out)
out = run(["tmp/qwen_api.json", {"Load Image.image": "x.png"}, True])
check("repeated title in a subgraph workflow", "fits nodes 470, 504, 505" in out, out)
out = run(["tmp/qwen_api.json", {"Qwen Image 2.1 Cache.mode": 1}, True])
check("title with a dot, unknown input", out.startswith("Node 'Qwen Image 2.1 Cache' has no input 'mode'"), out)
bad = dict(qwen); bad["459:500"] = dict(qwen["459:500"], class_type="FailNode"); bad["459:500"].pop("_meta")
out = run([json.dumps(bad), None, True])
check("execution error inside a subgraph names the node", out == "ComfyUI stopped at node 459:500 (FailNode): CUDA out of memory", out)

print("== the real Qwen Image 2.1 edit workflow, values handed back by Dynamo as .NET objects")
shutil.copy(FIXTURE, "tmp/qwen_real_api.json")
real = json.load(open("tmp/qwen_real_api.json", encoding="utf-8"))
rd, rk = params(["tmp/qwen_real_api.json"])
check("all 47 parameters, dotted names whole", len(rk) == 47 and "Save Image (Advanced).format.bit_depth" in rk and "Generate Text.sampling_mode.seed" in rk, len(rk))
out = run(["tmp/qwen_real_api.json", to_dynamo(rd), True]); sent = S["prompts"][-1]
check("full dictionary with a nested .NET dictionary runs", isinstance(out, list), out)
check("round trip: unchanged values give exactly the saved workflow", sent == real,
      [k for k in real if sent.get(k) != real[k]])
check("compare_view goes back as plain data", sent["472"]["inputs"]["compare_view"] == {"__value__": ["", ""]})
q = dict(rd); q.update({"If/Else Switch [459:484].switch": True, "If/Else Switch [459:484].on_false": "make the wall white",
                        "Generate Text.prompt": "make the wall white", "Generate Text.sampling_mode.temperature": 0.7,
                        "KSampler.seed": 123.0, "Generate Text.sampling_mode.seed": 123.0, "Load Image [504].image": img,
                        "Save Image (Advanced).format.bit_depth": "16-bit"})
run(["tmp/qwen_real_api.json", to_dynamo(q), True]); sent = S["prompts"][-1]
g = sent["459:500"]["inputs"]
check("prompt set in both places, switch on", g["prompt"] == "make the wall white" and sent["459:484"]["inputs"]["on_false"] == "make the wall white" and sent["459:484"]["inputs"]["switch"] is True)
check("sub-options of sampling_mode", g["sampling_mode.temperature"] == 0.7 and g["sampling_mode.seed"] == 123 and type(g["sampling_mode.seed"]) is int)
check("seed as int, dotted input of Save Image (Advanced)", sent["459:458"]["inputs"]["seed"] == 123 and sent["461"]["inputs"]["format.bit_depth"] == "16-bit")
check("input image uploaded to Load Image [504] only", sent["504"]["inputs"]["image"] == S["uploads"][-1][0] and sent["470"]["inputs"]["image"] == real["470"]["inputs"]["image"])
check("other nodes untouched", all(sent[k] == real[k] for k in real if k not in ("459:500", "459:484", "459:458", "504", "461")))
run(["tmp/qwen_real_api.json", {"Compare Images.compare_view": NetList(["a", "b"])}, True])
check("a list for a list widget is wrapped again", S["prompts"][-1]["472"]["inputs"]["compare_view"] == {"__value__": ["a", "b"]})
out = run(["tmp/qwen_real_api.json", {"KSampler.seed": object()}, True])
check("a value JSON cannot hold gives a readable message", out.startswith("'KSampler.seed' holds a object"), out)

print("ALL PASSED" if fails == 0 else "%d FAILED" % fails)
sys.exit(1 if fails else 0)
