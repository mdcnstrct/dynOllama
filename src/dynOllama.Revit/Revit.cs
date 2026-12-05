using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using Autodesk.DesignScript.Runtime;
using Autodesk.Revit.DB;
using RevitServices.Persistence;
// Dynamo's wrapper of Revit elements; an alias, because inside the class "dynOllama.Revit" the name "Revit" means
// that class
using DynamoElement = global::Revit.Elements.Element;

// The namespace is "dynOllama" (as in the core package) and the class "Revit", so the library shows the nodes under
// dynOllama > Revit. Graphs saved with the earlier names (dynOllama.Revit.RevitView.*) are upgraded by
// dynOllama.Revit.Migrations.xml.
namespace dynOllama
{
    /// <summary>Images of Revit views for the dynOllama vision nodes.</summary>
    public static class Revit
    {
        private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" };

        /// <summary>
        /// Captures the active Revit view as an image, like a screenshot of the view; other windows (e.g. Dynamo
        /// on top of Revit) do not get into the picture. After changing the view, switch refresh to capture again:
        /// Dynamo runs a node again only when one of its inputs changes.
        /// </summary>
        /// <param name="run">True captures the active view</param>
        /// <param name="width">Width of the image in pixels</param>
        /// <param name="visibleRegionOnly">True = what you see in the view window; false = the whole view (its crop region)</param>
        /// <param name="refresh">Switch it (false/true) to capture again, e.g. after you changed or switched the view</param>
        /// <returns name="image">Image of the view, for Watch Image or the image input of the Vision nodes</returns>
        /// <returns name="viewName">Name of the view</returns>
        /// <returns name="viewType">Type of the view, e.g. FloorPlan</returns>
        /// <search>revit,view,active view,screenshot,capture,export image,refresh</search>
        [MultiReturn(new[] { "image", "viewName", "viewType" })]
        public static Dictionary<string, object> ActiveViewImage(bool run = false, int width = 2000, bool visibleRegionOnly = true, bool refresh = false)
        {
            if (!run)
                return Result(null, "", "");
            Document doc = DocumentManager.Instance.CurrentDBDocument;
            View view = doc?.ActiveView ?? throw new Exception("No active view. Open a plan, section, 3D view or sheet in Revit.");
            return Capture(doc, view, width, visibleRegionOnly ? ExportRange.VisibleRegionOfCurrentView : ExportRange.CurrentView);
        }

        /// <summary>
        /// Captures any view or sheet as an image, without opening it. Connect a list of views or sheets to capture
        /// each of them, e.g. to check every sheet with Vision.ImageToText.
        /// </summary>
        /// <param name="view">View or sheet, e.g. from the Views or Sheets node or Document.ActiveView</param>
        /// <param name="run">True captures the view</param>
        /// <param name="width">Width of the image in pixels</param>
        /// <param name="refresh">Switch it (false/true) to capture again after the view changed</param>
        /// <returns name="image">Image of the view, for Watch Image or the image input of the Vision nodes</returns>
        /// <returns name="viewName">Name of the view</returns>
        /// <returns name="viewType">Type of the view, e.g. DrawingSheet</returns>
        /// <search>revit,view,sheet,screenshot,capture,export image,refresh</search>
        [MultiReturn(new[] { "image", "viewName", "viewType" })]
        public static Dictionary<string, object> ViewImage(DynamoElement view, bool run = false, int width = 2000, bool refresh = false)
        {
            if (!run)
                return Result(null, "", "");
            if (view?.InternalElement is not View revitView)
                throw new Exception("Connect a view or a sheet, e.g. from the Views or Sheets node.");
            return Capture(revitView.Document, revitView, width, ExportRange.SetOfViews);
        }

        /// <summary>Exports the view to a temporary PNG and returns a copy of it in memory.</summary>
        private static Dictionary<string, object> Capture(Document doc, View view, int width, ExportRange range)
        {
            DirectoryInfo folder = Directory.CreateTempSubdirectory("dynamo_view_");
            try
            {
                using (var options = new ImageExportOptions
                {
                    ExportRange = range,
                    ZoomType = ZoomFitType.FitToPage,
                    FitDirection = FitDirectionType.Horizontal,
                    PixelSize = width,
                    ImageResolution = ImageResolution.DPI_150,
                    HLRandWFViewsFileType = ImageFileType.PNG,   // plans, sections, hidden line 3D
                    ShadowViewsFileType = ImageFileType.PNG,     // shaded and realistic views
                    FilePath = Path.Combine(folder.FullName, "view"),
                })
                {
                    if (range == ExportRange.SetOfViews)
                        options.SetViewsAndSheets(new List<ElementId> { view.Id });
                    try
                    {
                        doc.ExportImage(options);   // no transaction needed
                    }
                    catch (Exception ex)
                    {
                        // Revit throws ArgumentException for views that cannot be exported, e.g. schedules
                        throw new Exception($"Revit could not export the view '{view.Name}' ({view.ViewType}): {ex.Message}");
                    }
                }
                // Revit adds the view type and name to the file name, so take the newest image in the folder
                FileInfo file = folder.GetFiles()
                    .Where(f => ImageExtensions.Contains(f.Extension.ToLowerInvariant()))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault()
                    ?? throw new Exception($"Revit exported no image for the view '{view.Name}' ({view.ViewType}).");
                using var source = new Bitmap(file.FullName);
                // a copy in memory, so the temporary file can be deleted
                return Result(new Bitmap(source), view.Name, view.ViewType.ToString());
            }
            finally
            {
                try
                {
                    folder.Delete(recursive: true);
                }
                catch (IOException)
                {
                    // a leftover file in the temp folder is not worth a failed node
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        private static Dictionary<string, object> Result(Bitmap image, string viewName, string viewType) => new()
        {
            ["image"] = image,
            ["viewName"] = viewName,
            ["viewType"] = viewType,
        };
    }
}
