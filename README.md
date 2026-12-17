<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/banner-dark.png">
    <img src="docs/images/banner.png" alt="dynOllama: local AI models in Dynamo" width="720">
  </picture>
</p>

# dynOllama

[![Build](https://github.com/mdcnstrct/dynOllama/actions/workflows/build.yml/badge.svg)](https://github.com/mdcnstrct/dynOllama/actions/workflows/build.yml)

Local AI for [Dynamo](https://dynamobim.org): language and vision models served by [Ollama](https://ollama.com), and
image workflows run by [ComfyUI](https://www.comfy.org). Everything runs on your own computer; nothing is sent to a
cloud service.

## Nodes

Package **dynOllama** (any Dynamo, no Revit needed):

| Node | What it does |
|---|---|
| `Ollama.Models` | Names of the models installed in Ollama |
| `Ollama.ModelDetails` | Installed models with size, parameters and capabilities (`vision` = works with the Vision nodes) |
| `Ollama.Status` | Whether Ollama is running and which models are in memory; never stops with an error |
| `Ollama.Unload` | Frees the memory of loaded models, e.g. after a task (`after` input) |
| `Ollama.Chat` | Sends a prompt and returns the answer, optionally remembering the conversation |
| `Vision.ImageToText` | Asks a vision model a question about an image |
| `Vision.ImageToImage` | Edits an image with any prompt: the model plans filters, drawings and crop or rotate steps, the node carries them out and says what was not possible |
| `Vision.MarkObjects` | Finds objects and draws labelled boxes around them |
| `ComfyUI.Parameters` | Reads a workflow exported from ComfyUI and lists the values you can change, with their defaults |
| `ComfyUI.Run` | Runs the workflow with your values (images included) and returns the images it makes |
| `ComfyUI.Status` | Whether ComfyUI is running and how much graphics memory is free; never stops with an error |
| `ComfyUI.Free` | Unloads the models ComfyUI keeps in memory |

Package **dynOllama.Revit** (Dynamo for Revit; not on the Package Manager yet, see [Installation](#installation)):

| Node | What it does |
|---|---|
| `Revit.ActiveViewImage` | The active Revit view as an image, for the Vision nodes |
| `Revit.ViewImage` | Any view or sheet as an image, without opening it |

Every node explains problems in its warning (Ollama or ComfyUI not running, a missing model, a wrong key) instead of
failing silently. Nodes that call a server have a `run` input that is `false` by default, so nothing is sent while
you edit the graph.

## Requirements

- Windows with Dynamo 3.x (Revit 2025, 2026) or Dynamo 4.x (Revit 2027, Dynamo Sandbox 4.x).
- For the Ollama and Vision nodes: [Ollama](https://ollama.com) with a model, e.g. `ollama pull qwen3.5:9b`
  (a model with `vision` in its capabilities for the Vision nodes).
- For the ComfyUI nodes: a running [ComfyUI](https://www.comfy.org), by default at `http://127.0.0.1:8188`.

## Installation

In Dynamo: `Packages > Package Manager`, search for **dynOllama** and install it.

The Revit nodes (**dynOllama.Revit**) are not published on the Package Manager yet. To use them, build the packages
(see [Building](#building)), remove dynOllama installed from the Package Manager (Dynamo must not load two copies),
and add `dist/Dynamo3` or `dist/Dynamo4` in Dynamo under
`Preferences > Package Manager > Node and Package Paths`.

## ComfyUI from Dynamo

1. In ComfyUI open the workflow and save it with `Workflow > Export (API)`.
2. Connect the path of that file to `ComfyUI.Parameters`. It returns `parameters`, a dictionary of every value in
   the workflow with its default, and `keys`, the same keys as a list.
3. Change values with `Dictionary.SetValueAtKeys`. For a Load Image node give an image (e.g. `Image.ReadFromFile`)
   or the path of an image file.
4. Connect the workflow and the dictionary to `ComfyUI.Run` and set `run` to `true`. `Watch Image` shows the result.

Keys have the form `node title.input`, e.g. `KSampler.seed`. Nodes with the same title get their id
(`Load Image [504].image`), so renaming nodes in ComfyUI (right click > Title) gives shorter, stable keys. Titles and
input names may contain dots (`Generate Text.sampling_mode.temperature`), and nodes inside subgraphs have ids such as
`459:500`. A value entered on a subgraph is exported onto every inner node it feeds, so it can appear under several
keys. Change the seed between runs; otherwise ComfyUI returns the cached result of the previous run. A list of
dictionaries runs the workflow once for each, e.g. for several seeds.

## Building

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) and PowerShell. Dynamo, Revit and System.Drawing are
referenced from NuGet for compiling only; Revit does not have to be installed.

```powershell
.\build-package.ps1              # core and Revit packages for Dynamo 3.x and 4.x
.\build-package.ps1 -SkipRevit   # only the core package
.\build-package.ps1 -Only Dynamo4
```

The packages land in `dist/Dynamo3` (net8.0, version X.Y.0) and `dist/Dynamo4` (net10.0, version X.Y.1); X.Y comes
from `<Version>` in `src/dynOllama/dynOllama.csproj`. To try a build, add `dist/Dynamo3` or `dist/Dynamo4` in Dynamo
under `Preferences > Package Manager > Node and Package Paths` and restart Dynamo.

## Tests

```powershell
dotnet test tests/dynOllama.Tests                # C# tests, net8.0 and net10.0
python prototype/tests/test_comfyui.py           # Python prototype of the ComfyUI nodes (Python 3, Pillow)
python prototype/tests/test_nodes.py             # Python prototype of the Ollama nodes (pythonnet 3, Pillow)
```

## Repository layout

| Folder | Contents |
|---|---|
| `src/dynOllama` | Core package: nodes in `Ollama.cs`, `Vision.cs`, `ComfyUI.cs`, shared code in `Core/` |
| `src/dynOllama.Revit` | Revit package: `Revit.cs` |
| `src/*.Customization` | Node icons (built into `<library>.customization.dll`), library tree and node migrations of each package |
| `icons/` | SVG sources of the node icons |
| `tests/` | xUnit tests and the workflow fixtures shared with the Python tests |
| `package/` | `pkg.json` templates; `build-package.ps1` fills in version, engine and node library |
| `samples/` | Sample graphs, copied into the `extra` folder of each package |
| `prototype/` | The Python prototype nodes (one Python Script node each), their tests and the porting notes |
| `docs/` | The release process |

New nodes start as Python Script nodes in `prototype/` and are then ported to C#; the rules are in
[prototype/PORTING.md](prototype/PORTING.md). How a release is built, tested and published on the Dynamo Package
Manager is described in [docs/RELEASING.md](docs/RELEASING.md). Changes between versions are listed in
[CHANGELOG.md](CHANGELOG.md).

## License

[MIT](LICENSE)
