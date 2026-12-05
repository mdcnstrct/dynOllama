# Active Revit view -> image (Bitmap), like a screenshot of the view
# Engine: CPython3 or PythonNet3, Dynamo for Revit only
# Revit exports the view to a temporary PNG file; the node reads it into memory and deletes the file.
# Other windows (e.g. Dynamo on top of Revit) do not get into the picture.
# IN[0] run: True captures the active view. To capture again (e.g. after switching views in Revit),
#            set it to False and back to True: Dynamo re-runs a node only when one of its inputs changes.
# OUT:       image (System.Drawing.Bitmap) -> Watch Image, or the "image" input of the Ollama nodes
#
# PORT: Lines starting with "PORT:" are instructions for the C# ZeroTouch version. Rules for all nodes: PORTING.md
# PORT: node     RevitView.ActiveViewImage(bool run = false, int width = 2000, bool visibleRegionOnly = true)
# PORT: outputs  [MultiReturn] image (Bitmap, null when run is false), viewName (string), viewType (string)
# PORT: search   revit, view, active view, screenshot, capture, export image
# PORT: assembly a separate Revit assembly, NOT the core library: it references RevitAPI.dll and RevitServices.dll
# PORT:          (Private = false, never shipped), so the core nodes keep loading in Dynamo Sandbox and other hosts.
# PORT:          Build it once per supported Revit version (net8.0: Revit 2025 and 2026, net10.0: Revit 2027)
# PORT: chain    the analysis is not part of this node: connect its image to Vision.ImageToText or ImageToImage
import os
import shutil
import tempfile

import clr
clr.AddReference("System.Drawing")
from System.Drawing import Bitmap

WIDTH = 2000                  # width of the captured image in pixels
VISIBLE_REGION_ONLY = True    # True: what you see in the view window; False: the whole view (its crop region)
# PORT: WIDTH and VISIBLE_REGION_ONLY become the optional parameters width and visibleRegionOnly


class RevitViewError(ValueError):
    """Error with a ready-to-read message; Dynamo shows it as a warning on the node."""
    # PORT: throw new Exception(message) from the node with the same texts


def revit_document():
    # PORT: in C# simply RevitServices.Persistence.DocumentManager.Instance.CurrentDBDocument; the
    # PORT: "needs Dynamo for Revit" case disappears, because the assembly only loads where Revit is
    try:
        clr.AddReference("RevitAPI")
        clr.AddReference("RevitServices")
        from Autodesk.Revit import DB
        from RevitServices.Persistence import DocumentManager
    except Exception:
        raise RevitViewError("This node needs Dynamo for Revit (the Revit API was not found).")
    return DB, DocumentManager.Instance.CurrentDBDocument


def capture_active_view():
    DB, doc = revit_document()
    view = doc.ActiveView if doc is not None else None
    if view is None:
        raise RevitViewError("No active view. Open a plan, section, 3D view or sheet in Revit.")
    # PORT: Directory.CreateTempSubdirectory("dynamo_view_") (.NET 7 or later), deleted in finally
    folder = tempfile.mkdtemp(prefix="dynamo_view_")
    # PORT: using var options = new ImageExportOptions { ... } with the same settings; ExportImage needs no
    # PORT: transaction (a transaction is only needed to save an image into the project as a new view)
    options = DB.ImageExportOptions()
    try:
        options.ExportRange = (DB.ExportRange.VisibleRegionOfCurrentView if VISIBLE_REGION_ONLY
                               else DB.ExportRange.CurrentView)
        options.ZoomType = DB.ZoomFitType.FitToPage
        options.FitDirection = DB.FitDirectionType.Horizontal
        options.PixelSize = WIDTH
        options.ImageResolution = DB.ImageResolution.DPI_150
        options.HLRandWFViewsFileType = DB.ImageFileType.PNG      # plans, sections, hidden line 3D
        options.ShadowViewsFileType = DB.ImageFileType.PNG        # shaded and realistic views
        options.FilePath = os.path.join(folder, "active_view")
        try:
            doc.ExportImage(options)
        except Exception as ex:
            # PORT: Revit throws ArgumentException for views that cannot be exported (e.g. schedules); keep the
            # PORT: view name and type in the message
            raise RevitViewError("Revit could not export the view '{}' ({}): {}".format(view.Name, view.ViewType, ex))
        # PORT: keep "take the newest image file in the temporary folder": Revit may add the view name to the
        # PORT: file name, so do not build the expected name yourself
        files = [os.path.join(folder, name) for name in os.listdir(folder)
                 if name.lower().endswith((".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"))]
        if not files:
            raise RevitViewError("Revit exported no image for the view '{}' ({}).".format(view.Name, view.ViewType))
        source = Bitmap(max(files, key=os.path.getmtime))
        try:
            return Bitmap(source)             # copy in memory, so the temporary file can be deleted
        finally:
            source.Dispose()
    finally:
        if hasattr(options, "Dispose"):
            options.Dispose()
        shutil.rmtree(folder, ignore_errors=True)


# PORT: keep the run parameter: switching views in Revit changes no input, so without it Dynamo would never
# PORT: capture again; return null outputs when run is false
OUT = capture_active_view() if len(IN) > 0 and IN[0] else None
