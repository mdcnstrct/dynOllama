# ComfyUI workflow -> its parameters with default values, for the ComfyUI run node
# Engine: CPython3 or PythonNet3
# IN[0] workflow: path to a workflow saved in API format (ComfyUI menu: Workflow > Export (API)),
#                 a file from File.FromPath, or the JSON text itself
# IN[1] only:     optional text or list of texts; keeps the parameters whose key contains one of them,
#                 e.g. ["Prompt", "seed", "Input image"] (case does not matter); empty = all parameters
# OUT[0]:         dictionary "node title.input" -> default value from the workflow
# OUT[1]:         list of the same keys, in workflow order
#
# Change values with Dictionary.SetValueAtKeys (or build your own with Dictionary.ByKeysValues) and connect
# the dictionary to the ComfyUI run node. Two nodes with the same title get their id in the key:
# "CLIP Text Encode (Prompt) [7].text"; nodes inside a subgraph have ids such as "459:500". Some inputs have
# a dot in their own name ("Generate Text.sampling_mode.temperature"); the run node reads them correctly.
# Links between nodes are not parameters and are left out.
import json
import os

SKIP = {"upload"}    # inputs that only exist for the ComfyUI interface


class ComfyError(Exception):
    """Error with a ready-to-read message for the user."""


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


def title(node):
    """Title as ComfyUI shows it (the node type when the node has none), with spaces tidied.
    The same rule as in the run node, so the keys always fit."""
    return " ".join(str((node.get("_meta") or {}).get("title") or node["class_type"]).split())


def is_link(value):
    """A connection to another node: [node id, output index]."""
    return isinstance(value, list) and len(value) == 2 and isinstance(value[0], str) and isinstance(value[1], int)


def parameters(workflow, only):
    counts = {}
    for node in workflow.values():
        counts[title(node)] = counts.get(title(node), 0) + 1
    defaults, keys = {}, []
    for node_id, node in sorted(workflow.items(), key=lambda kv: (len(kv[0]), kv[0])):
        name = title(node) if counts[title(node)] == 1 else "{} [{}]".format(title(node), node_id)
        for field, value in (node.get("inputs") or {}).items():
            if field in SKIP or is_link(value):
                continue
            key = "{}.{}".format(name, field)
            if only and not any(o in key.lower() for o in only):
                continue
            defaults[key] = value
            keys.append(key)
    return defaults, keys


if len(IN) < 1:
    OUT = "This node needs the input workflow."
else:
    only = IN[1] if len(IN) > 1 else None
    if only is None or only == "":
        only = []
    elif isinstance(only, str):
        only = [only]
    only = [str(o).strip().lower() for o in only if str(o).strip()]
    try:
        defaults, keys = parameters(load_workflow(IN[0]), only)
        OUT = [defaults, keys] if keys else ("No parameters found" + (" for the filter on IN[1]." if only else "."))
    except ComfyError as ex:
        OUT = str(ex)
