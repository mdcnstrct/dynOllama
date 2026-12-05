# dynOllama: from the Python prototype to C# ZeroTouch nodes

Every node in dynOllama starts as a Python Script node in `nodes/`. The prototype is quick to change inside Dynamo,
and once a node behaves as it should it is ported to a ZeroTouch node in C# (`src/`). This file holds the rules for
all nodes. Notes for a single node are inside its Python file, on lines that start with `# PORT:`:

```
grep -n "PORT:" nodes/*.py
```

The Python nodes and their tests are the specification: the C# nodes take the same inputs, send the same requests,
draw the same results and show the same messages. When behaviour changes, both versions and both test suites change
together. How a release reaches the Dynamo Package Manager is described in [`docs/RELEASING.md`](../docs/RELEASING.md).

## Files

- `dynOllama.dyn`: a graph with every prototype node (generated from `nodes/`, do not edit the code inside it by
  hand).
- `nodes/`: one Python file per node.
- `tests/test_nodes.py` and `tests/mock_ollama.py`: the Ollama and Vision nodes against a fake Ollama server and a
  fake Revit API.
- `tests/test_comfyui.py` and `tests/fake_comfy.py`: the ComfyUI nodes against a fake ComfyUI server.
- `tools/build_dyn.py`: rebuilds `dynOllama.dyn` after a node changes (`python tools/build_dyn.py`).

## Names

dynOllama consists of two packages:

| Package | Assembly and root namespace | Contents |
|---|---|---|
| `dynOllama` | `dynOllama` (internal classes in `dynOllama.Core`) | the `Ollama`, `Vision` and `ComfyUI` nodes, no host dependency |
| `dynOllama.Revit` | `dynOllama.Revit`, namespace `dynOllama` | `Revit.ActiveViewImage` and `Revit.ViewImage`, depends on `dynOllama` |

The tests are in `dynOllama.Tests`. Every node class is in the namespace `dynOllama`, so with the
`_DynamoCustomization.xml` files the nodes appear as `dynOllama > Vision > ImageToText` and
`dynOllama > Revit > ActiveViewImage` (see `docs/RELEASING.md`, Library tree).

## Python node to C# node

| Python file | C# node | Outputs | Assembly |
|---|---|---|---|
| `ollama_models.py` | `Ollama.ModelDetails(refresh, host)` | names, parameters, sizesGB, capabilities, canSeeImages | core |
| `ollama_image_to_text.py` | `Vision.ImageToText(image, prompt, model, run, think, maxSide, host, timeoutSeconds)` | answer | core |
| `ollama_image_to_image.py` | `Vision.ImageToImage(image, prompt, model, run, showPlan, maxSide, host, timeoutSeconds)` | image, plan, operations, notPossible | core |
| `ollama_mark_objects.py` | `Vision.MarkObjects(image, prompt, model, run, maxSide, host, timeoutSeconds)` | image, labels, boxes | core |
| `revit_active_view_image.py` | `Revit.ActiveViewImage(run, width, visibleRegionOnly, refresh)` | image, viewName, viewType | Revit |
| `comfyui_parameters.py` | `ComfyUI.Parameters(workflow, only)` | parameters, keys | core |
| `comfyui_run_workflow.py` | `ComfyUI.Run(workflow, parameters, run, host, timeoutSeconds)` | list of images | core |

Default values are in the `# PORT: node` line of each file. Some nodes exist in C# only: `Ollama.Models`,
`Ollama.Chat`, `Ollama.Status` (is Ollama running, its version, the loaded models), `Ollama.Unload` (frees the
memory of loaded models; its `after` input makes it run after another node, once even for a list),
`Revit.ViewImage` (any view or sheet, also lists of them), `ComfyUI.Status` and `ComfyUI.Free`.

## Deliberate differences in C#

Where the two versions behave differently, the Python nodes and tests are the reference, except for these
deliberate changes in C#:

- blur: a three-pass box blur (radius 1 to 10 px from amount) instead of scaling the image down and up,
- pixelate: every pixel of a block is averaged (the prototype samples 3 x 3 pixels to stay fast),
- grayscale, sepia and black_white compute the gray value on the pixel bytes (the weights of the ColorMatrix),
- a filter inside a box is written back with LockBits instead of SetClip and SourceCopy,
- the connection and timeout messages come from `OllamaClient` (they name the host and the timeout),
- messages that named `IN[0]` and `IN[1]` name the inputs ("the image input", "the prompt input"),
- with `run` false and no image connected, the image nodes return empty outputs instead of an error,
- the Revit capture nodes have a `refresh` input: switching it captures again without turning `run` off, so the
  nodes after it never see an empty image,
- ImageToImage: the instruction and the schema add `not_possible` (before `plan`), a list of the parts of the
  request that the operations cannot do, such as painting a cat or removing an object. The node leaves them out,
  shows a warning, notes them in a strip under the image (also without `showPlan`) and returns them in a fourth
  output, `notPossible`. Without it the models imitate such requests with ellipses and lines.

## Shared code in Core (internal classes)

- `OllamaClient`: one static `HttpClient`, synchronous `Send`, proxy off, readable messages for "model not
  installed", "cannot connect" and timeouts. `Capabilities(host, model)` reads `capabilities` from `POST /api/show`
  and caches it for the Dynamo session; `ChatWithImages(host, model, prompt, base64Images, format, options, think,
  timeoutSeconds)` sends `POST /api/chat` with `stream: false` and returns `message.content`. The chat memory of
  `Ollama.Chat` is keyed by `host|model`.
- `ImageCodec`: `ToBase64Png(Bitmap, maxSide)` (never upscale, white background, PNG), pixel access through
  `LockBits` into a `byte[]` (order B, G, R, A).
- `CoordinateFormat`: `ForModel(model)`. A model name with "gemma" uses `box_2d` and y first; every other model uses
  `bbox_2d` and x first. Both use the 0-1000 scale.
- `Prompts`: the instructions and JSON schemas, word for word as in the Python files.
- `ImageEditing`: `ImageOperation`, `OperationParser`, `Filters`, `Drawing` and `ImageEditor` (see the notes in
  `ollama_image_to_image.py`).
- `ComfyWorkflow` and `ComfyClient`: see [ComfyUI nodes](#comfyui-nodes).

## ZeroTouch rules

- Public static methods become nodes, the class becomes the library group, optional parameters become default
  values. Everything else is `internal`.
- Document every node with `<summary>`, `<param>`, `<returns name="...">` and `<search>`.
- Several outputs: `[MultiReturn(new[] { "image", "plan", "operations" })]` on a method that returns
  `Dictionary<string, object>`.
- Errors: Core throws an internal exception (`OllamaException`, `ComfyException`); the node catches it and throws
  `new Exception(message)`, so Dynamo shows the message as the node warning. Status nodes never throw.
- Warnings that should not stop the node (empty model list, nothing found, no changes made):
  `DynamoServices.LogWarningMessageEvents.OnLogWarningMessage(message)`, then return the result.
- Keep the `run` parameter (default `false`): nothing is sent until the user switches it on. Return `""` or `null`
  outputs while it is off (the Python hint texts are only for the prototype).
- Images in: parameter type `System.Drawing.Bitmap` (the output of `Image.ReadFromFile`).
- Images out: always a new `Bitmap`. Never draw on the input and never return the input instance, because Dynamo may
  dispose objects it received from a node.
- Dispose every temporary `Bitmap`, `Graphics`, `Pen`, `Brush`, `Font` and `ImageAttributes` with `using`.
- Keep the user messages word for word: the tests compare them.

## .NET and Windows

- `System.Drawing.Common` only works on Windows since .NET 6. Dynamo runs only on Windows, so this is fine, but:
  - It is referenced for compilation only (`ExcludeAssets="runtime"`, `PrivateAssets="all"`). Dynamo already runs
    on the Windows Desktop runtime, which provides it. The package must not ship its own `System.Drawing.Common.dll`.
  - `[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]` prevents CA1416 warnings.
  - Tests that create a `Bitmap` must run on Windows. Code in `Core/` that runs on any system (`ComfyWorkflow`,
    `ComfyClient`, the answer parsers) stays free of `System.Drawing`.
- JSON through `System.Text.Json` (`JsonNode`). Keep the property order of the schemas: the model writes the keys in
  that order.
- One static `HttpClient`, synchronous `Send`, timeout per call through a `CancellationTokenSource`, proxy off. No
  `async` in node methods.
- A call to a model blocks Dynamo for seconds or minutes. That is expected (the same happens in Python).

## The Revit assembly

- The `Revit` nodes have their own project. It references the Revit API (NuGet
  `Nice3point.Revit.Api.RevitAPI`) and `RevitServices` (NuGet `DynamoVisualProgramming.Revit`) for compilation only,
  so it builds without Revit installed.
- The references are pinned to the first release of each Revit version (2025.0.2, 2026.0.4, 2027.0.0, and
  `RevitServices` of Revit 2025.0): .NET only loads the same or a newer version of a referenced assembly, so a build
  against a later update could fail to load in an earlier one. Build with
  `dotnet build -c Release -p:RevitVersion=2025` (or 2026, 2027).
- Packages: the Revit 2025 build (`net8.0-windows`) for Dynamo 3.x, which also loads in Revit 2026, and the Revit
  2027 build (`net10.0-windows`) for Dynamo 4.x.
- It is published as the separate package `dynOllama.Revit` that depends on `dynOllama`, so the core nodes still
  load in Dynamo Sandbox, Civil 3D and other hosts without Revit.

## Tests

`tests/test_nodes.py` runs the nodes against `tests/mock_ollama.py`, a fake Ollama server. It checks:

- the request to Ollama (model, `think`, `options`, `format`, one base64 PNG in `images`),
- scaling (3000 x 2000 is sent as 1024 x 683, smaller images are not enlarged) and the white background,
- every error message,
- the Qwen and Gemma coordinate orders and fractions 0-1, which must all give the same picture,
- every image operation on pixels, the order of crop, rotate and flip, and the plan strip,
- the active view node against a fake Revit API: export options, the temporary files, error messages.

The C# suite in `tests/dynOllama.Tests` covers the ComfyUI nodes so far; the checks above are still to be ported to
xUnit. In C#, the nodes are pointed at a fake server through the `host` parameter (an `HttpListener` on a free port)
that returns the same JSON answers. Warnings from `OnLogWarningMessage` can be caught by subscribing to
`DynamoServices.LogWarningMessageEvents.LogWarningMessage`. The Revit node is tested through an interface around
`ExportImage`, and checked by hand in Revit.

## Python only: not ported

- the `len(IN)` checks and the `str(...)` clean-up of inputs,
- reading images from a path or a `FileInfo` (except in `ComfyUI.Run`, see below),
- the base64 bridge between .NET and Python bytes, and the 3 x 3 sampling in `mosaic`,
- the hint texts returned while `run` is off,
- the `SHOW_PLAN` constant (it became the `showPlan` parameter, default `false`, because the plan has its own output).

## ComfyUI nodes

| Python node | C# node | Notes |
|---|---|---|
| `comfyui_parameters.py` | `ComfyUI.Parameters(workflow, only)` | outputs `parameters` (dictionary) and `keys` (list in workflow order: a Dynamo dictionary has no order) |
| `comfyui_run_workflow.py` | `ComfyUI.Run(workflow, parameters, run, host, timeoutSeconds)` | `COMFY` and `TIMEOUT` became inputs |
| `FREE_AFTER = True` | `ComfyUI.Free(after, run, host)` | ordered with `after`, like `Ollama.Unload` |
| (none) | `ComfyUI.Status(refresh, host)` | GET /system_stats; never stops with an error |

The shared code is in `src/dynOllama/Core/ComfyWorkflow.cs` (keys, values, no HTTP and no System.Drawing) and
`Core/ComfyClient.cs` (upload, queue, wait, view, free). Rules both versions follow:

- Keys are `node title.input`. The title is `_meta.title`, or `class_type` when it is missing or empty, with spaces
  tidied. Nodes with the same title get their id: `Load Image [504].image`. A node id works as the title too.
- Titles and input names can contain dots (`Qwen Image 2.1 Cache.dtype`, `Generate Text.sampling_mode.temperature`),
  so a key is split at each dot in turn until the left part is one node and the right part one of its inputs.
- Nodes inside subgraphs have ids such as `459:500`; nodes are listed by id length, then id.
- Links (`[node id, output index]`) and the `upload` input of Load Image are not parameters.
- A value keeps the type the workflow has: whole numbers that come from Dynamo as `7.0` go back as ints, a list for
  a list widget is wrapped again as `{"__value__": [...]}`, so ComfyUI does not read it as a link.
- Dynamo hands nested dictionaries to Python as .NET dictionaries and to C# as its own `Dictionary` type; both
  versions turn them into plain JSON before sending.
- An image value (a Bitmap, a `FileInfo` or the full path of an image file) is uploaded to `/upload/image` first and
  the node input gets the returned name; a bare file name such as `photo.png` is passed on as it is.
- The run waits by polling `/history/{id}`; images of type `output` (Save Image) win over `temp` (Preview Image).
- `ComfyUI.Run` in C# takes the parameters as a Dynamo dictionary only (the prototype also accepts JSON text), and a
  list of dictionaries runs the workflow once for each.

The checks are in `tests/test_comfyui.py` and, for C#, in `tests/dynOllama.Tests` (`ComfyWorkflowTests`,
`ComfyClientTests`). Both use `tests/fixtures/qwen_image_2_1_edit_api.json` from the repository root, a Qwen Image
2.1 edit workflow with a subgraph, repeated titles and dotted input names.
