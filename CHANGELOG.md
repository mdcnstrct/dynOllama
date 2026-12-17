# Changelog

Versions follow the numbering described in [docs/RELEASING.md](docs/RELEASING.md): X.Y.0 is the build for
Dynamo 3.x (.NET 8) and X.Y.1 the build for Dynamo 4.x (.NET 10) of the same release.

## 1.2.0

- Icons for every node, in `dynOllama.customization.dll` and `dynOllama.Revit.customization.dll`.
- Flat library tree: `dynOllama > Ollama`, `Vision`, `ComfyUI` and `Revit`, instead of `dynOllama > dynOllama > ...`
  and `dynOllama > Revit > dynOllama > Revit > RevitView`.
- The Revit nodes are now `Revit.ActiveViewImage` and `Revit.ViewImage` (previously `RevitView.*`). Graphs saved
  with the old names are upgraded when they are opened.
- Only the core package (`dynOllama`) is published on the Dynamo Package Manager. The Revit nodes
  (`dynOllama.Revit`) are built from this repository.
- `Ollama.Chat` suggests `ollama pull qwen3.5:9b` when no model is installed, like the other nodes.
- The timeout message of the Ollama and Vision nodes writes the seconds with a decimal point on every system.
- xUnit tests for the Ollama and Vision nodes, with the checks of the Python prototype tests: requests, scaling,
  coordinate formats, every image operation on pixels and the messages. The tests run on GitHub Actions for every
  push and pull request.

## 1.1.0 - 2026-12-05

Tagged in this repository; not published on the Dynamo Package Manager (1.2.0 follows it there).

- New ComfyUI nodes in the dynOllama package: `ComfyUI.Parameters`, `ComfyUI.Run`, `ComfyUI.Status` and
  `ComfyUI.Free`. They run any workflow exported with `Workflow > Export (API)`, change its values and images from
  Dynamo and return the generated images. A list of dictionaries runs the workflow once for each.
- xUnit tests for the ComfyUI nodes (net8.0 and net10.0) and a Python test suite for the prototype, both using a
  shared Qwen Image 2.1 edit workflow fixture.

## 1.0.0 - 2026-11-30

Published on the Dynamo Package Manager as 1.0.1 (2026-11-30) and 1.0.2 (2026-12-01), before the X.Y.0 and X.Y.1
numbering above.

- dynOllama: `Ollama.Models`, `Ollama.ModelDetails`, `Ollama.Status`, `Ollama.Unload`, `Ollama.Chat`,
  `Vision.ImageToText`, `Vision.ImageToImage` and `Vision.MarkObjects`.
- dynOllama.Revit: `RevitView.ActiveViewImage` and `RevitView.ViewImage`.
