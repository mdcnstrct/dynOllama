# Releasing dynOllama

How a release goes from this repository to the Dynamo Package Manager, where users install it through
`Packages > Package Manager`. Menu and button names are those of the English version of Dynamo.

## Packages and builds

The repository builds two packages:

- **dynOllama** (core): the `Ollama`, `Vision` and `ComfyUI` nodes. It has no host dependency, so it works in Dynamo
  Sandbox, Revit, Civil 3D and other hosts. This is the package published on the Dynamo Package Manager.
- **dynOllama.Revit**: `Revit.ActiveViewImage` and `Revit.ViewImage`. It depends on the core package. It is not
  published for now: it is built with the core package and used from the local `dist` folder (see
  [Test in Dynamo](#test-in-dynamo)). How to publish it later is described in
  [Publishing the Revit package](#publishing-the-revit-package).

In the Dynamo library every node class sits directly under dynOllama: `dynOllama > Ollama`, `Vision`, `ComfyUI` and
`Revit`. See [Library tree](#library-tree).

Every release uploads the core package twice: a .NET 8 build for Dynamo 3.x (Revit 2025 and 2026) and a .NET 10 build
for Dynamo 4.x (Revit 2027, Dynamo Sandbox 4.x). When every version has its compatibility set, Dynamo installs the
right build for each user.

## Prerequisites

- Windows 10 or 11. The image code uses `System.Drawing`, which runs only on Windows in modern .NET.
- .NET SDK 10 (it also builds the `net8.0` targets) and PowerShell.
- Dynamo Sandbox 3.x and 4.x from https://dynamobuilds.com, for tests without Revit.
- Revit 2025 or 2026 (Dynamo 3.x) and Revit 2027 (Dynamo 4.x), for the Revit package.
- Ollama with at least two vision models, e.g. `ollama pull qwen3.5:9b` and `ollama pull gemma4:12b`.
- ComfyUI, for the ComfyUI nodes.
- Optional: Python 3 with `Pillow` (and `pythonnet` 3 for `test_nodes.py`) to run the prototype tests.

## Version numbers

Every upload needs a new, higher version number. Each release is uploaded as two versions, one after the other:

| Version | Build | Published from | Compatible with |
|---|---|---|---|
| X.Y.0 | .NET 8 (`dist/Dynamo3`) | Dynamo 3.x | Dynamo 3.x on .NET 8, Revit 2025 and 2026 |
| X.Y.1 | .NET 10 (`dist/Dynamo4`) | Dynamo 4.x | Dynamo 4.x, Revit 2027 |

- Set X.Y.0 in `<Version>` of `src/dynOllama/dynOllama.csproj`; `build-package.ps1` builds X.Y.0 for .NET 8 and
  X.Y.1 for .NET 10.
- Publish each build from the matching Dynamo. Dynamo 4.x warns about packages published from an older Dynamo.
- Set the compatibility of each version right after the upload (see [Compatibility](#compatibility)). Without it
  Dynamo shows "Unknown compatibility" and installs the newest version, so Dynamo 3.x users would get the .NET 10
  build.
- Some Dynamo 3.x releases (3.3.2 and 3.7) run on .NET 10. Check
  https://primer2.dynamobim.org/a_appendix/dotnet-compatibility before entering the ranges.

## Build

```powershell
dotnet test tests/dynOllama.Tests
.\build-package.ps1
```

One run of `build-package.ps1`:

1. builds the core project for `net8.0` and `net10.0`, and the Revit project for Revit 2025 (into `dist/Dynamo3`;
   it also loads in Revit 2026) and Revit 2027 (into `dist/Dynamo4`),
2. derives the versions X.Y.0 and X.Y.1 from `<Version>`,
3. assembles the four package folders and copies everything from `samples/<package name>/` into `extra/`,
4. writes `pkg.json` from the templates in `package/`: `version` and `node_libraries` read from the DLL,
   `engine_version` `3.0.3` or `4.0.1`, and in the Revit package a dependency on the core package of the same build,
5. builds the icon libraries (`dynOllama.customization.dll`, `dynOllama.Revit.customization.dll`) and copies each
   next to its node library, together with the library tree file (`<library>_DynamoCustomization.xml`) and the
   migrations (`dynOllama.Revit.Migrations.xml`) from `src/<library>.Customization`,
6. stops if any DLL other than our own lands in the build output (a sign that a reference lacks `ExcludeAssets`).

The result:

```
dist/Dynamo3/dynOllama/
    pkg.json
    bin/dynOllama.dll
    bin/dynOllama.xml
    bin/dynOllama.customization.dll
    bin/dynOllama_DynamoCustomization.xml
    dyf/
    extra/
dist/Dynamo3/dynOllama.Revit/
    pkg.json
    bin/dynOllama.Revit.dll
    bin/dynOllama.Revit.xml
    bin/dynOllama.Revit.customization.dll
    bin/dynOllama.Revit_DynamoCustomization.xml
    bin/dynOllama.Revit.Migrations.xml
    dyf/
    extra/
dist/Dynamo4/...               the same two folders, built for .NET 10
```

Dynamo, Revit and `System.Drawing.Common` assemblies never go into `bin`: the host provides them.

`node_libraries` must hold the full assembly name. Without it Dynamo loads the DLL but shows no nodes. The build
script reads the name from the DLL, so never enter it by hand. The `.customization.dll` holds only the node icons and
is never a node library.

## Library tree

Dynamo files a node under `<DLL name>.<namespace>.<class>`, which would give `dynOllama > dynOllama > Ollama` and
`dynOllama > Revit > dynOllama > Revit > ...`. Two things keep the tree flat:

- every node class is in the namespace `dynOllama`, in both assemblies (the Revit class is `dynOllama.Revit` in
  `dynOllama.Revit.dll`),
- `src/<library>.Customization/<library>_DynamoCustomization.xml` maps the namespace `dynOllama` to the category
  `dynOllama`; Dynamo reads it next to the node DLL.

A node class name is the last level of the tree and part of the node name stored in graphs, so renaming a class or a
node method breaks saved graphs unless `<library>.Migrations.xml` maps the old full name to the new one (one
`priorNameHint` per node, nothing else in the root element, not even comments). `dynOllama.Revit.Migrations.xml`
upgrades the `RevitView` nodes of version 1.1 and earlier.

## Node icons

Each node has two icons, embedded in the `<library>.customization.dll` next to its node library, where Dynamo looks
for them:

- sources: `icons/<namespace>.<class>.<method>.svg`, 512 x 512 px,
- PNG files: `src/<library>.Customization/Icons/<namespace>.<class>.<method>.Small.png` (128 x 128 px, shown on the
  node and in search) and `.Large.png` (384 x 384 px, shown in the library and the node tooltip); Dynamo draws them at
  a quarter of that size, so they stay sharp on high-DPI screens,
- the resource list: `src/<library>.Customization/<name>Images.resx`, one entry per PNG, with the PNG bytes
  (`System.Byte[]`) as value. `<name>` is the library name without dots (`dynOllamaImages`,
  `dynOllamaRevitImages`): Dynamo removes the dots when it looks up the resource, so `dynOllama.RevitImages` would
  never be found.

For a new node, export both PNG sizes from its SVG and add the two entries to the `.resx`. The resource name must be
the full name of the node method, e.g. `dynOllama.Vision.ImageToText.Small`; a node without a matching name shows
Dynamo's default icon.

## Test in Dynamo

1. Remove any installed copy of the packages: `Packages > Package Manager > Installed Packages`, the three dots next
   to the package, `Delete`, then restart Dynamo.
2. Add the build as a package path: `Preferences > Package Manager > Node and Package Paths`, add `dist\Dynamo3`
   (Dynamo 3.x) or `dist\Dynamo4` (Dynamo 4.x) and restart Dynamo.
3. Check that the nodes are in the library and in search, with their descriptions and port tooltips.
4. Test in Dynamo Sandbox 3.x and 4.x, in Revit 2025 or 2026 and in Revit 2027:

| Check | Expected result |
|---|---|
| Ollama not running | warning "Cannot connect to Ollama ..." |
| model not installed | warning with "ollama pull ..." |
| model without image support (llama3.2) | warning "cannot see images" |
| large photo (e.g. 6000 x 4000) | works; the model gets at most 1024 px |
| transparent PNG | the model sees a white background |
| `run` set to false | empty answer or a copy of the image, no call to Ollama |
| ImageToImage with 3 different prompts | `image`, `plan` and `operations` are filled, `notPossible` is empty |
| ImageToImage: "add a cat" | unchanged image with the strip "No changes made. Not possible ...", a warning, `notPossible` with one item; no ellipses imitating a cat |
| ImageToImage: "make it black and white and add a cat" | black and white image with the strip "Not possible ...", warning "Only part of the request was done ..." |
| ImageToImage on a plan: "add green circles as tree symbols near the entrance" | circles drawn, `notPossible` empty (a symbol is not a refusal) |
| MarkObjects with qwen3.5:9b and gemma4:12b | boxes in the right places for both models |
| ActiveViewImage on a plan, a 3D view and a sheet | image of what the view window shows |
| ActiveViewImage on a schedule | warning "Revit could not export the view ..." |
| ActiveViewImage: change the view, then switch `refresh` | a new image without turning `run` off |
| ViewImage with a list of sheets (Sheets node) | an image of every sheet, without opening them |
| Ollama.Status with Ollama stopped | `running` = false and a message, no node warning |
| Ollama.Unload with an empty `model`, then Ollama.Status | `loadedModels` is empty and the GPU has more free memory |
| Ollama.Unload with `after` connected to `answer` of ImageToText (`run` = true on both) | Unload runs after ImageToText, once even for a list of images |
| ComfyUI.Parameters on a workflow saved with `Workflow > Export (API)` | `keys` lists the values, e.g. `KSampler.seed` or `Load Image [504].image` |
| ComfyUI.Run with a wrong key | warning listing the nodes or inputs that exist |
| ComfyUI.Run with ComfyUI stopped | warning "Cannot connect ..." |
| ComfyUI.Run with an error during the run | warning "ComfyUI stopped at node ..." |
| ComfyUI.Status with ComfyUI stopped | a message, no node warning |
| sample graphs in `extra/` | run without changes |

## Publish

### Before the first upload

1. Sign in with an Autodesk account (button in the top right corner of Dynamo).
2. Package names are unique on the Package Manager: search for `dynOllama` first.
3. Check the license, description, keywords and links in `package/pkg.dynOllama.json`.

### Upload from Dynamo

Core package (no host dependency, so Dynamo Sandbox can publish it):

1. Open Dynamo Sandbox 3.x with `dist\Dynamo3` in the package paths.
2. `Packages > Package Manager > Installed Packages`, the three dots next to `dynOllama`, `Publish`.
3. Check the name, description, version, keywords, license and links read from `pkg.json`.
4. Make sure the node DLL (`dynOllama.dll`, not `dynOllama.customization.dll`) is marked "Is Node Library";
   otherwise `node_libraries` ends up empty and no nodes show.
5. Click `Publish Online` and wait for the confirmation.
6. Repeat in Dynamo Sandbox 4.x with `dist\Dynamo4` (version X.Y.1).

Alternatively use `Publish New Package`: fill in the form, `Add Folder` with the package folder, leave
`Retain folder structure` off, `Next`, check the preview, `Finish`. Try `Publish Locally` first and check that the
nodes appear.

### Compatibility

1. Open https://dynamopackages.com and sign in with the same Autodesk account.
2. `My Packages`, open the package and click the version.
3. Click the pencil next to `Compatibility`.
4. Choose a Dynamo Core package without host dependency and enter Dynamo versions only.
5. Enter the range of that build (see [Version numbers](#version-numbers)), save, and repeat for the other version.
6. `Edit package details` for the website, repository and description, then `Save changes`.

Changes may take up to 15 minutes to show in the Package Manager inside Dynamo.

### Check as a user

1. On another computer, or with the local package paths removed: Dynamo 3.x, `Packages > Package Manager`, search,
   `Install`. The installed version must be the .NET 8 build (X.Y.0).
2. The same in Dynamo 4.x: the installed version must be X.Y.1.
3. Open a sample graph from `extra/` and run it.

### Publishing the Revit package

`dynOllama.Revit` is not published yet. To publish it later:

1. Search the Package Manager for `dynOllama.Revit`: the name must be free.
2. Publish it after the core package of the same release, from Dynamo for Revit (it depends on the host): Revit 2025
   or 2026 with `dist\Dynamo3` in the package paths, then Revit 2027 with `dist\Dynamo4`, the same way as the core
   package (mark `dynOllama.Revit.dll` as "Is Node Library").
3. Compatibility: a package that depends on the host API, so enter Revit versions.
4. Install it in Revit as a user and check that Dynamo installed the core package with it. If not, check
   `dependencies` in `pkg.json` and publish a new version.
5. In `README.md`, replace the build instructions of the Revit nodes with "install dynOllama.Revit as well".

## Releasing an update

1. Change the code (and the Python prototype when behaviour changes), extend the tests of both and run them.
2. Raise `<Version>` in `src/dynOllama/dynOllama.csproj`, e.g. to 1.2.0.
3. Run `.\build-package.ps1` and test in Dynamo.
4. Publish both builds, each from its Dynamo version: `Packages > Package Manager > My Packages`, the package,
   `Publish Version...`, `Publish Online`.
5. Set the compatibility of both new versions.
6. Update `CHANGELOG.md`, commit, tag and push:
   ```powershell
   git tag v1.2.0
   git push
   git push --tags
   ```
   On GitHub, create a release from the tag with the changelog entry.

To add another maintainer of a package, write to dynamoteam@dynamobim.org with the package name and the account
name; the Package Manager has no option for it.

## Checklist

- [ ] All tests pass on Windows for net8.0 and net10.0.
- [ ] `<Version>` is higher than in the previous release.
- [ ] `bin` holds only our own node library, its XML file and its `.customization.dll`.
- [ ] Every node shows its icon in the library and on the canvas.
- [ ] `pkg.json` has the right `node_libraries`, keywords, description, license and links.
- [ ] The sample graphs in `extra/` open and run with the C# nodes.
- [ ] The packages are tested in Dynamo Sandbox and in Revit for each Dynamo generation.
- [ ] Each build is published from the matching Dynamo version.
- [ ] The compatibility of every new version is set on dynamopackages.com.
- [ ] The release is committed, tagged and pushed, with a changelog entry.

## Links

- Publishing a package (Dynamo Primer):
  https://primer2.dynamobim.org/6_custom_nodes_and_packages/6-2_packages/4-publishing
- Publishing a package (Developer Primer):
  https://primer2.dynamobim.org/1_developer_primer_intro/3_developing_for_dynamo/4_publish_a_package
- Updating packages for Dynamo 4.x:
  https://primer2.dynamobim.org/1_developer_primer_intro/8_updating_packages/3-updating-your-packages-and-dynamo-libraries-for-dynamo-4x
- .NET version of each Dynamo release: https://primer2.dynamobim.org/a_appendix/dotnet-compatibility
- Warnings from ZeroTouch nodes (`OnLogWarningMessage`):
  https://primer2.dynamobim.org/1_developer_primer_intro/3_developing_for_dynamo/7-advanced-dynamo-node-customisation
- Dynamo naming standards: https://github.com/DynamoDS/Dynamo/wiki/Naming-Standards
- Package Manager website: https://dynamopackages.com
- Dynamo builds (Sandbox): https://dynamobuilds.com
- Revit API, `Document.ExportImage`:
  https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/b98a3e71-39fa-bf7a-cb3d-591d8b1fcd93.htm
