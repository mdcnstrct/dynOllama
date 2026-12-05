# -*- coding: utf-8 -*-
"""Builds dynOllama.dyn from the Python nodes in ../nodes: all Ollama and Revit nodes in one graph.
Run after every change of a node: python tools/build_dyn.py"""
import io
import json
import os
import sys
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, ".."))
OUT_PATH = sys.argv[1] if len(sys.argv) > 1 else os.path.join(ROOT, "dynOllama.dyn")
ENGINE = "CPython3"          # Dynamo 4.x moves such nodes to PythonNet3 by itself
NS = uuid.UUID("2b7c9e14-5d3a-4f0b-8c61-0e9a7d4f3b21")

nodes, views, connectors, annotations, player_inputs = [], [], [], [], []
ports, sizes = {}, {}


def gid(*parts):
    return uuid.uuid5(NS, "/".join(str(p) for p in parts)).hex


def read(name):
    return io.open(os.path.join(ROOT, "nodes", name), encoding="utf-8").read().replace("\r\n", "\n")


def port(key, kind, i, name, desc):
    pid = gid(key, kind, i)
    ports[(key, kind, i)] = pid
    return {"Id": pid, "Name": name, "Description": desc, "UsingDefaultValue": False,
            "Level": 2, "UseLevels": False, "KeepListStructure": False}


def view(key, title, x, y, w, h, is_input=False):
    sizes[key] = (x, y, w, h)
    views.append({"Id": gid(key), "Name": title, "IsSetAsInput": is_input, "IsSetAsOutput": False,
                  "Excluded": False, "ShowGeometry": True, "X": float(x), "Y": float(y)})


def string_node(key, title, value, x, y, w=300):
    nodes.append({"ConcreteType": "CoreNodeModels.Input.StringInput, CoreNodeModels",
                  "NodeType": "StringInputNode", "InputValue": value, "Id": gid(key), "Inputs": [],
                  "Outputs": [port(key, "out", 0, "", "String")], "Replication": "Disabled",
                  "Description": "Creates a string."})
    view(key, title, x, y, w, 95, is_input=True)
    player_inputs.append({"Id": gid(key), "Name": title, "Type": "string", "Value": value,
                          "Description": "Creates a string."})


def bool_node(key, title, value, x, y):
    nodes.append({"ConcreteType": "CoreNodeModels.Input.BoolSelector, CoreNodeModels",
                  "NodeType": "BooleanInputNode", "InputValue": value, "Id": gid(key), "Inputs": [],
                  "Outputs": [port(key, "out", 0, "", "Boolean")], "Replication": "Disabled",
                  "Description": "Selection between a true and false."})
    view(key, title, x, y, 190, 95, is_input=True)
    player_inputs.append({"Id": gid(key), "Name": title, "Type": "boolean", "Value": "true" if value else "false",
                          "Description": "Selection between a true and false."})


def file_node(key, title, x, y):
    nodes.append({"ConcreteType": "CoreNodeModels.Input.Filename, CoreNodeModels",
                  "HintPath": "", "InputValue": "", "NodeType": "ExtensionNode", "Id": gid(key),
                  "Inputs": [], "Outputs": [port(key, "out", 0, "", "File Path")], "Replication": "Disabled",
                  "Description": "Allows you to select a file on the system to get its file path."})
    view(key, title, x, y, 300, 110)


def function_node(key, title, signature, inputs, outputs, x, y, desc):
    nodes.append({"ConcreteType": "Dynamo.Graph.Nodes.ZeroTouch.DSFunction, DynamoCore",
                  "NodeType": "FunctionNode", "FunctionSignature": signature, "Id": gid(key),
                  "Inputs": [port(key, "in", i, n, d) for i, (n, d) in enumerate(inputs)],
                  "Outputs": [port(key, "out", i, n, d) for i, (n, d) in enumerate(outputs)],
                  "Replication": "Auto", "Description": desc})
    view(key, title, x, y, 210, 100)


def python_node(key, title, script, inputs, x, y):
    nodes.append({"ConcreteType": "PythonNodeModels.PythonNode, PythonNodeModels",
                  "NodeType": "PythonScriptNode", "Code": script, "Engine": ENGINE,
                  "VariableInputPorts": True, "Id": gid(key),
                  "Inputs": [port(key, "in", i, n, "Input %d (IN[%d])" % (i, i)) for i, n in enumerate(inputs)],
                  "Outputs": [port(key, "out", 0, "OUT", "Result of the Python script")],
                  "Replication": "Disabled", "Description": "Runs an embedded Python script."})
    view(key, title, x, y, 250, 55 + 28 * len(inputs))


def watch(key, title, x, y, w, h):
    nodes.append({"ConcreteType": "CoreNodeModels.Watch, CoreNodeModels", "WatchWidth": float(w),
                  "WatchHeight": float(h), "Id": gid(key), "NodeType": "ExtensionNode",
                  "Inputs": [port(key, "in", 0, "", "Node to show output from")],
                  "Outputs": [port(key, "out", 0, "", "Node output")],
                  "Replication": "Disabled", "Description": "Visualizes a node's output"})
    view(key, title, x, y, w + 20, h + 60)


def watch_image(key, title, x, y):
    nodes.append({"ConcreteType": "CoreNodeModels.WatchImageCore, CoreNodeModels",
                  "NodeType": "ExtensionNode", "Id": gid(key),
                  "Inputs": [port(key, "in", 0, "image", "Image for visualization")],
                  "Outputs": [port(key, "out", 0, "image", "Image for visualization")],
                  "Replication": "Disabled", "Description": "Previews an image"})
    view(key, title, x, y, 420, 330)


def link(a, ai, b, bi):
    connectors.append({"Start": ports[(a, "out", ai)], "End": ports[(b, "in", bi)],
                       "Id": gid("c", a, ai, b, bi), "IsHidden": "False"})


def note(key, text, x, y, w=520):
    sizes[key] = (x, y, w, 20 * (text.count("\n") + 1) + 10)
    annotations.append({"Id": gid(key), "Title": text, "DescriptionText": None, "IsExpanded": True,
                        "WidthAdjustment": 0.0, "HeightAdjustment": 0.0, "UserSetWidth": 0.0,
                        "UserSetHeight": 0.0, "Nodes": [], "HasNestedGroups": False,
                        "Left": float(x), "Top": float(y), "Width": 0.0, "Height": 0.0, "FontSize": 36.0,
                        "GroupStyleId": "00000000-0000-0000-0000-000000000000", "InitialTop": 0.0,
                        "InitialHeight": 0.0, "TextblockHeight": 0.0, "IsOptionalInPortsCollapsed": False,
                        "IsUnconnectedOutPortsCollapsed": False, "HasToggledOptionalInPorts": False,
                        "HasToggledUnconnectedOutPorts": False, "Background": "#FFC1D676"})


def group(key, title, desc, members, color):
    left = min(sizes[m][0] for m in members) - 30
    top = min(sizes[m][1] for m in members) - 130
    right = max(sizes[m][0] + sizes[m][2] for m in members)
    bottom = max(sizes[m][1] + sizes[m][3] for m in members)
    annotations.append({"Id": gid(key), "Title": title, "DescriptionText": desc, "IsExpanded": True,
                        "WidthAdjustment": 0.0, "HeightAdjustment": 0.0, "UserSetWidth": 0.0,
                        "UserSetHeight": 0.0, "Nodes": [gid(m) for m in members], "HasNestedGroups": False,
                        "Left": float(left), "Top": float(top), "Width": float(right - left + 30),
                        "Height": float(bottom - top + 30), "FontSize": 30.0,
                        "GroupStyleId": "00000000-0000-0000-0000-000000000000",
                        "InitialTop": float(top + 100), "InitialHeight": float(bottom - top - 100),
                        "TextblockHeight": 90.0, "IsOptionalInPortsCollapsed": False,
                        "IsUnconnectedOutPortsCollapsed": False, "HasToggledOptionalInPorts": False,
                        "HasToggledUnconnectedOutPorts": False, "Background": color})


# ---------------------------------------------------------------- how to use
note("howto", "dynOllama prototype: how to use this graph\n"
              "1) Section 1 lists the models installed in Ollama; the image nodes need one with 'vision'.\n"
              "2) Section 2: click Browse in 'image file' and pick a picture (PNG, JPG). Type the model name.\n"
              "3) In sections 3 to 6 write a prompt, set 'run' to True and click Run. The graph is in Manual mode,\n"
              "   because every call to the model takes a few seconds (the first one also loads the model).\n"
              "4) To run a section again with the same inputs, set its 'run' to False and back to True.\n"
              "C# port: lines starting with '# PORT:' inside each Python node, rules for all nodes in PORTING.md.",
     0, -900, 1400)

# ---------------------------------------------------------------- 1. installed models (right column)
R = 1700
bool_node("refresh", "refresh", False, R, -260)
bool_node("details", "details", True, R, -140)
python_node("models", "Ollama models", read("ollama_models.py"), ["refresh", "details"], R + 260, -260)
watch("modelsOut", "installed models", R + 580, -310, 560, 300)
link("refresh", 0, "models", 0)
link("details", 0, "models", 1)
link("models", 0, "modelsOut", 0)

# ---------------------------------------------------------------- 2. input image and model
file_node("file", "image file", 0, -260)
function_node("fromPath", "File.FromPath", "DSCore.IO.File.FromPath@string",
              [("path", "Path to the file.\n\nstring")], [("file", "File object")], 360, -260,
              "Creates a file object from a path.")
function_node("readImage", "Image.ReadFromFile", "DSCore.IO.Image.ReadFromFile@System.IO.FileInfo",
              [("file", "File object to load image from.\n\nFileInfo")], [("image", "Image")], 610, -260,
              "Load a file as a bitmap.")
watch_image("preview", "input image", 900, -360)
string_node("model", "model", "qwen3.5:9b", 0, -70, 260)
link("file", 0, "fromPath", 0)
link("fromPath", 0, "readImage", 0)
link("readImage", 0, "preview", 0)

# ---------------------------------------------------------------- 3. image to text
string_node("promptText", "prompt (question)", "Describe this image: what does it show and what elements can you see?",
            0, 440, 420)
bool_node("runText", "run (image to text)", False, 0, 560)
python_node("toText", "Ollama image to text", read("ollama_image_to_text.py"), ["image", "prompt", "model", "run"], 520, 440)
watch("textOut", "answer", 860, 390, 460, 260)
for i, k in enumerate(["readImage", "promptText", "model", "runText"]):
    link(k, 0, "toText", i)
link("toText", 0, "textOut", 0)

# ---------------------------------------------------------------- 4. image to image
string_node("promptEdit", "prompt (what to change)", "Make it black and white and mark the entrance door in red.",
            0, 1040, 420)
bool_node("runEdit", "run (image to image)", False, 0, 1160)
python_node("toImage", "Ollama image to image", read("ollama_image_to_image.py"), ["image", "prompt", "model", "run"], 520, 1040)
watch_image("editOut", "edited image", 860, 940)
for i, k in enumerate(["readImage", "promptEdit", "model", "runEdit"]):
    link(k, 0, "toImage", i)
link("toImage", 0, "editOut", 0)

# ---------------------------------------------------------------- 5. demo: mark objects
string_node("promptMark", "prompt (what to mark)", "windows and doors", 0, 1690, 420)
bool_node("runMark", "run (mark objects)", False, 0, 1810)
python_node("mark", "Ollama mark objects", read("ollama_mark_objects.py"), ["image", "prompt", "model", "run"], 520, 1690)
watch_image("markOut", "marked objects", 860, 1590)
for i, k in enumerate(["readImage", "promptMark", "model", "runMark"]):
    link(k, 0, "mark", i)
link("mark", 0, "markOut", 0)

# ---------------------------------------------------------------- 6. active Revit view (right column)
bool_node("runView", "run (active view)", False, R, 440)
python_node("capture", "Revit active view to image", read("revit_active_view_image.py"), ["run"], R + 260, 440)
watch_image("viewOut", "captured view", R + 580, 340)
string_node("promptView", "prompt (about the view)",
            "What does this Revit view show? List the main elements and anything that looks unfinished or wrong.",
            R, 760, 420)
python_node("viewText", "Ollama image to text (view)", read("ollama_image_to_text.py"),
            ["image", "prompt", "model", "run"], R + 580, 760)
watch("viewTextOut", "analysis of the view", R + 920, 720, 460, 260)
link("runView", 0, "capture", 0)
link("capture", 0, "viewOut", 0)
for i, k in enumerate(["capture", "promptView", "model", "runView"]):
    link(k, 0, "viewText", i)
link("viewText", 0, "viewTextOut", 0)

group("g1", "1. Installed Ollama models", "Names, sizes and capabilities; 'vision' means the model can see images.",
      ["refresh", "details", "models", "modelsOut"], "#FFD8D8D8")
group("g2", "2. Input image and model", "File -> File.FromPath -> Image.ReadFromFile -> Bitmap for sections 3, 4 and 5.",
      ["file", "fromPath", "readImage", "preview", "model"], "#FFB9F9E1")
group("g3", "3. Image to text", "Image + question -> vision model -> answer in a Watch node.",
      ["promptText", "runText", "toText", "textOut"], "#FFFFC999")
group("g4", "4. Image to image (any prompt)", "The model plans filters, drawings, crop and rotation; the node applies them.",
      ["promptEdit", "runEdit", "toImage", "editOut"], "#FFA4E1FF")
group("g5", "5. Demo: mark objects", "The model finds objects; the node draws labelled boxes.",
      ["promptMark", "runMark", "mark", "markOut"], "#FFC5B8F2")
group("g6", "6. Active Revit view analysis", "Captures the active view as an image and asks the model about it.",
      ["runView", "capture", "viewOut", "promptView", "viewText", "viewTextOut"], "#FFFFAA45")

graph = {
    "Uuid": str(uuid.uuid5(NS, "dynOllama")),
    "IsCustomNode": False,
    "Description": "Local vision models in Ollama for Dynamo: installed models, image to text, image to image, "
                   "object marking and analysis of the active Revit view.",
    "Name": "dynOllama",
    "ElementResolver": {"ResolutionMap": {}},
    "Inputs": player_inputs,
    "Outputs": [],
    "Nodes": nodes,
    "Connectors": connectors,
    "Dependencies": [],
    "NodeLibraryDependencies": [],
    "Author": "",
    "Bindings": [],
    "View": {
        "Dynamo": {"ScaleFactor": 1.0, "HasRunWithoutCrash": True, "IsVisibleInDynamoLibrary": True,
                   "Version": "2.13.1.3887", "RunType": "Manual", "RunPeriod": "1000"},
        "Camera": {"Name": "Background Preview", "EyeX": -17.0, "EyeY": 24.0, "EyeZ": 50.0,
                   "LookX": 12.0, "LookY": -13.0, "LookZ": -58.0, "UpX": 0.0, "UpY": 1.0, "UpZ": 0.0},
        "ConnectorPins": [],
        "NodeViews": views,
        "Annotations": annotations,
        "X": 40.0, "Y": 420.0, "Zoom": 0.3,
    },
}

with io.open(OUT_PATH, "w", encoding="utf-8", newline="\r\n") as f:
    f.write(json.dumps(graph, indent=2, ensure_ascii=False))
print("saved", OUT_PATH, "| nodes:", len(nodes), "| connectors:", len(connectors), "| engine:", ENGINE)
