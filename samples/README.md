# Sample graphs

Sample graphs (`.dyn`) for each package live in their own folder:

- `samples/dynOllama/` for the core package (Ollama, Vision and ComfyUI nodes),
- `samples/dynOllama.Revit/` for the Revit package.

`build-package.ps1` copies everything in those folders into the `extra` folder of the package, where Dynamo users
find it after installing. The graphs use the C# nodes of the package, not the Python prototype nodes.
