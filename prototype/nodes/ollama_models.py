# Lists the Ollama models installed on this computer
# Engine: CPython3 or PythonNet3
# IN[0] refresh: flip it (False/True) to read the list again; Dynamo re-runs a node only when an input changes
# IN[1] details: False = names only, True = name | parameters | size on disk | capabilities
# OUT:           list of models -> Watch ("vision" in the capabilities means the model can see images)
#
# PORT: Lines starting with "PORT:" are instructions for the C# ZeroTouch version. Rules for all nodes: PORTING.md
# PORT: node     Ollama.ModelDetails(bool refresh = false, string host = "http://localhost:11434")
# PORT: outputs  [MultiReturn] names, parameters, sizesGB, capabilities, canSeeImages
# PORT:          (lists with one item per model; capabilities is a list of lists, canSeeImages a list of bool)
# PORT: keep     Ollama.Models(host) from the earlier C# project unchanged (names only); this node adds the details
# PORT: drop     the "details" switch: in C# every value gets its own output port instead of one joined line
import json
import urllib.error
import urllib.request

OLLAMA = "http://localhost:11434"      # PORT: becomes the optional "host" parameter


def call_ollama(path, data=None):
    """GET when data is None, otherwise POST with JSON; returns the answer as a dictionary."""
    # PORT: reuse OllamaClient.Send in Core (one static HttpClient, synchronous Send,
    # PORT: UseProxy = false, timeout through a CancellationTokenSource)
    body = None if data is None else json.dumps(data).encode("utf-8")
    request = urllib.request.Request(OLLAMA + path, data=body, headers={"Content-Type": "application/json"})
    # ProxyHandler({}) = direct connection, bypassing a corporate proxy
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(request, timeout=10) as response:
        return json.loads(response.read().decode("utf-8"))


def describe(model):
    """One line: name | parameters | size on disk | capabilities."""
    # PORT: add OllamaClient.Capabilities(host, model) to Core: POST /api/show, read "capabilities";
    # PORT: cache the result per "host|model|digest" for the Dynamo session (the vision nodes use it too)
    capabilities = call_ollama("/api/show", {"model": model["name"]}).get("capabilities") or []
    return "{} | {} | {:.1f} GB | {}".format(
        model["name"], model.get("details", {}).get("parameter_size", "?"),
        model.get("size", 0) / 1e9, ", ".join(capabilities))   # PORT: sizesGB = size / 1e9, rounded to 0.1


details = len(IN) > 1 and bool(IN[1])
try:
    # PORT: GET /api/tags, sort by name (ordinal) exactly like here
    models = sorted(call_ollama("/api/tags").get("models", []), key=lambda m: m["name"])
    if not models:
        # PORT: return empty lists and show this text with DynamoServices.LogWarningMessageEvents.OnLogWarningMessage
        OUT = "No models installed. Download one in a terminal, e.g.: ollama pull qwen3.5:9b"
    elif details:
        OUT = [describe(m) for m in models]
    else:
        OUT = [m["name"] for m in models]
except urllib.error.URLError as ex:
    # PORT: throw (the node shows a warning); OllamaClient.Send already builds this "cannot connect" message
    OUT = "Cannot connect to Ollama ({}). Is the Ollama app running?".format(ex.reason)
except OSError as ex:
    OUT = "Ollama did not answer in time: {}".format(ex)
