using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.DesignScript.Runtime;
using dynOllama.Core;

namespace dynOllama
{
    /// <summary>Run ComfyUI workflows (https://www.comfy.org) from Dynamo through the local ComfyUI server.</summary>
    public static class ComfyUI
    {
        private const string DefaultHost = ComfyClient.DefaultHost;

        /// <summary>
        /// Reads a workflow saved in ComfyUI with Workflow > Export (API) and lists the values you can change, with
        /// their values from the workflow. Change them with Dictionary.SetValueAtKeys and connect the dictionary to
        /// ComfyUI.Run. Keys are "node title.input"; nodes with the same title get their id, e.g.
        /// "Load Image [504].image". Rename nodes in ComfyUI (right click > Title) for shorter keys.
        /// </summary>
        /// <param name="workflow">Path of the workflow in API format (ComfyUI: Workflow > Export (API)), a file from File.FromPath, or the JSON text</param>
        /// <param name="only">Optional text or list of texts: keeps the keys that contain one of them, e.g. ["prompt", "seed"]; case does not matter; empty = all</param>
        /// <returns name="parameters">Dictionary of "node title.input" and the value from the workflow</returns>
        /// <returns name="keys">The same keys as a list, in workflow order</returns>
        /// <search>comfyui,comfy,workflow,parameters,api,json,keys,values</search>
        [MultiReturn(new[] { "parameters", "keys" })]
        public static Dictionary<string, object> Parameters(object workflow, [ArbitraryDimensionArrayImport] object only = null)
        {
            try
            {
                List<string> filters = Texts(only);
                List<KeyValuePair<string, JsonNode>> found = ComfyWorkflow.Parameters(ComfyWorkflow.Load(workflow), filters);
                if (found.Count == 0)
                    DynamoServices.LogWarningMessageEvents.OnLogWarningMessage(
                        filters.Count > 0 ? "No parameters fit the texts in only." : "The workflow has no parameters.");
                var values = new Dictionary<string, object>();
                foreach (var (key, value) in found)
                    values[key] = ComfyWorkflow.ToDynamo(value);
                return new Dictionary<string, object>
                {
                    ["parameters"] = values,
                    ["keys"] = found.Select(kv => kv.Key).ToList(),
                };
            }
            catch (ComfyException ex)
            {
                throw new Exception(ex.Message);   // Dynamo shows the message as the node warning
            }
        }

        /// <summary>
        /// Runs a ComfyUI workflow with your values and returns the images it makes; ComfyUI has to be running.
        /// Give only the values you change, or the whole dictionary from ComfyUI.Parameters. For a Load Image node
        /// give an image (e.g. from Image.ReadFromFile) or the path of an image file. A list of dictionaries runs
        /// the workflow once for each, e.g. for several seeds. Change the seed between runs, otherwise ComfyUI
        /// returns the result of the previous run from its cache.
        /// </summary>
        /// <param name="workflow">Path of the workflow in API format (ComfyUI: Workflow > Export (API)), a file from File.FromPath, or the JSON text</param>
        /// <param name="parameters">Dictionary of "node title.input" and value, e.g. from ComfyUI.Parameters after Dictionary.SetValueAtKeys; empty = run the workflow as saved</param>
        /// <param name="run">True sends the workflow to ComfyUI; false does nothing (handy while editing the graph)</param>
        /// <param name="host">ComfyUI address, usually http://127.0.0.1:8188</param>
        /// <param name="timeoutSeconds">How long to wait for the whole run; the first run also loads the models, and prompt enhancement with thinking can take many minutes</param>
        /// <returns name="images">Images of the Save Image nodes; the preview images when the workflow saves none</returns>
        /// <search>comfyui,comfy,workflow,run,queue,prompt,generate,image,edit,diffusion</search>
        public static List<Bitmap> Run(object workflow, Dictionary<string, object> parameters = null, bool run = false,
            string host = DefaultHost, double timeoutSeconds = 600)
        {
            if (!run)
                return new List<Bitmap>();
            try
            {
                JsonObject flow = ComfyWorkflow.Load(workflow);
                IEnumerable<KeyValuePair<string, object>> values = (parameters ?? new Dictionary<string, object>())
                    .Select(kv => new KeyValuePair<string, object>(kv.Key, kv.Value is Bitmap image ? ToUpload(image) : kv.Value));
                return ComfyClient.Run(host, flow, values, timeoutSeconds).Select(ToBitmap).ToList();
            }
            catch (ComfyException ex)
            {
                throw new Exception(ex.Message);
            }
        }

        /// <summary>
        /// Checks whether ComfyUI is running and how much memory its graphics card has free. It never stops with an
        /// error, so it can guard the start of a graph.
        /// </summary>
        /// <param name="refresh">Switch it (false/true) to check again; Dynamo runs a node again only when an input changes</param>
        /// <param name="host">ComfyUI address, usually http://127.0.0.1:8188</param>
        /// <returns name="running">True when ComfyUI answers</returns>
        /// <returns name="version">Version of ComfyUI; empty when it does not answer</returns>
        /// <returns name="gpu">Name of the graphics card ComfyUI uses</returns>
        /// <returns name="vramFreeGB">Free memory of that graphics card in GB</returns>
        /// <returns name="message">What was found, in one sentence</returns>
        /// <search>comfyui,comfy,status,running,version,check,gpu,vram,memory</search>
        [MultiReturn(new[] { "running", "version", "gpu", "vramFreeGB", "message" })]
        public static Dictionary<string, object> Status(bool refresh = false, string host = DefaultHost)
        {
            string address = ComfyClient.NormalizeHost(host);
            try
            {
                var (version, gpu, free) = ComfyClient.SystemStats(address);
                string name = version.Length > 0 ? "ComfyUI " + version : "ComfyUI";
                string card = gpu.Length > 0
                    ? $" Graphics card: {gpu}, {free.ToString("0.0", CultureInfo.InvariantCulture)} GB free."
                    : "";
                return StatusResult(true, version, gpu, free, $"{name} is running at {address}.{card}");
            }
            catch (ComfyException ex)
            {
                return StatusResult(false, "", "", 0, ex.Message);
            }
        }

        /// <summary>
        /// Unloads the models ComfyUI keeps in memory (graphics card and RAM), e.g. so that Ollama or Revit get the
        /// memory back. The next run loads them again. To free the memory right after a run, connect the images of
        /// ComfyUI.Run to after.
        /// </summary>
        /// <param name="after">Optional: an output of the node that has to finish first, e.g. the images of ComfyUI.Run. Its value is not used, and a list still frees once</param>
        /// <param name="run">True frees the memory; false does nothing</param>
        /// <param name="host">ComfyUI address, usually http://127.0.0.1:8188</param>
        /// <returns name="freed">True when ComfyUI was asked to free its memory</returns>
        /// <search>comfyui,comfy,free,unload,memory,vram,gpu,after</search>
        public static bool Free([ArbitraryDimensionArrayImport] object after = null, bool run = false, string host = DefaultHost)
        {
            // "after" only orders the nodes: Dynamo runs this node once the connected node is done. The attribute
            // takes a list as one value, so a list does not run the node once per item.
            if (!run)
                return false;
            try
            {
                ComfyClient.Free(host);
                return true;
            }
            catch (ComfyException ex)
            {
                throw new Exception(ex.Message);
            }
        }

        private static Dictionary<string, object> StatusResult(bool running, string version, string gpu, double free, string message) => new()
        {
            ["running"] = running,
            ["version"] = version,
            ["gpu"] = gpu,
            ["vramFreeGB"] = free,
            ["message"] = message,
        };

        // only: nothing, one text or a list of texts
        private static List<string> Texts(object only)
        {
            switch (only)
            {
                case null:
                    return new List<string>();
                case string text:
                    return new List<string> { text };
                case IEnumerable items:
                    return items.Cast<object>().SelectMany(item => Texts(item)).ToList();
                default:
                    return new List<string> { Convert.ToString(only, CultureInfo.InvariantCulture) };
            }
        }

        private static ImageUpload ToUpload(Bitmap image)
        {
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            return new ImageUpload(ComfyWorkflow.NewImageName(".png"), stream.ToArray());
        }

        private static Bitmap ToBitmap(byte[] data)
        {
            using var stream = new MemoryStream(data);
            using var loaded = new Bitmap(stream);
            return new Bitmap(loaded);   // a copy that does not need the stream any more
        }
    }
}
