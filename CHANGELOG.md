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

## 1.1.0

- New ComfyUI nodes in the dynOllama package: `ComfyUI.Parameters`, `ComfyUI.Run`, `ComfyUI.Status` and
  `ComfyUI.Free`. They run any workflow exported with `Workflow > Export (API)`, change its values and images from
  Dynamo and return the generated images. A list of dictionaries runs the workflow once for each.
- xUnit tests for the ComfyUI nodes (net8.0 and net10.0) and a Python test suite for the prototype, both using a
  shared Qwen Image 2.1 edit workflow fixture.

## 1.0.0

- dynOllama: `Ollama.Models`, `Ollama.ModelDetails`, `Ollama.Status`, `Ollama.Unload`, `Ollama.Chat`,
  `Vision.ImageToText`, `Vision.ImageToImage` and `Vision.MarkObjects`.
- dynOllama.Revit: `RevitView.ActiveViewImage` and `RevitView.ViewImage`.
