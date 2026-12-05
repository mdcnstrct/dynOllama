# Active Revit view -> image (Bitmap), like a screenshot of the view
# Engine: CPython3 or PythonNet3, Dynamo for Revit only
# Revit exports the view to a temporary PNG file; the node reads it into memory and deletes the file.
# Other windows (e.g. Dynamo on top of Revit) do not get into the picture.
# IN[0] run: True captures the active view. To capture again (e.g. after switching views in Revit),
#            set it to False and back to True: Dynamo re-runs a node only when one of its inputs changes.
# OUT:       image (System.Drawing.Bitmap) -> Watch Image, or the "image" input of the Ollama nodes
import os
import shutil
import tempfile

import clr
clr.AddReference("System.Drawing")
from System.Drawing import Bitmap

WIDTH = 2000                  # width of the captured image in pixels
VISIBLE_REGION_ONLY = True    # True: what you see in the view window; False: the whole view (its crop region)


class RevitViewError(ValueError):
    """Error with a ready-to-read message; Dynamo shows it as a warning on the node."""


def revit_document():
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
    folder = tempfile.mkdtemp(prefix="dynamo_view_")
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
            raise RevitViewError("Revit could not export the view '{}' ({}): {}".format(view.Name, view.ViewType, ex))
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


OUT = capture_active_view() if len(IN) > 0 and IN[0] else None
