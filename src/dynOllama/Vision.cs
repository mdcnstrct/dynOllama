using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.DesignScript.Runtime;
using dynOllama.Core;
using dynOllama.Core.ImageEditing;

namespace dynOllama
{
    /// <summary>
    /// Send images to a local vision model in Ollama (https://ollama.com). Ollama cannot paint pixels, so the
    /// image nodes ask the model where things are or what to change, and draw the result themselves.
    /// </summary>
    public static class Vision
    {
        private const string DefaultHost = "http://localhost:11434";
        private const string DefaultModel = "qwen3.5:9b";

        /// <summary>
        /// Sends an image and a question to a vision model in Ollama and returns the answer as text.
        /// </summary>
        /// <param name="image">Image, e.g. the output of Image.ReadFromFile or RevitView.ActiveViewImage</param>
        /// <param name="prompt">Question about the image, in any language; empty = describe the image</param>
        /// <param name="model">A model that can see images, e.g. qwen3.5:9b or gemma4:12b</param>
        /// <param name="run">False = nothing is sent and the answer is empty</param>
        /// <param name="think">True = the model thinks first: sometimes more accurate, several times slower</param>
        /// <param name="maxSide">Longer side of the image sent to the model, in pixels; for small text in drawings use 1536</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <param name="timeoutSeconds">How long to wait; the first call also loads the model into memory</param>
        /// <returns name="answer">Answer of the model</returns>
        /// <search>ollama,vision,image,describe,analyze,llm,ai</search>
        public static string ImageToText(Bitmap image, string prompt, string model = DefaultModel, bool run = false,
            bool think = false, int maxSide = 1024, string host = DefaultHost, double timeoutSeconds = 300)
        {
            if (!run)
                return "";
            try
            {
                RequireImage(image);
                string name = ModelName(model);
                string question = string.IsNullOrWhiteSpace(prompt) ? "Describe in detail what you see in this image." : prompt.Trim();
                OllamaClient.RequireVision(host, name);
                // a 1024 px image takes roughly a thousand tokens, the rest is for the prompt and the answer
                var options = new JsonObject { ["num_ctx"] = think ? 16384 : 8192 };
                string answer = OllamaClient.ChatWithImages(host, name, question,
                    new[] { ImageCodec.ToBase64Png(image, maxSide) }, null, options, think, timeoutSeconds).Trim();
                if (answer.Length == 0)
                    throw new OllamaException("The model returned an empty answer. Try another prompt or model.");
                return answer;
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);   // Dynamo shows the message as the node warning
            }
        }

        /// <summary>
        /// Edits an image with any prompt, e.g. "make it black and white and circle the entrance door in red".
        /// The model plans filters (grayscale, blur, brightness...), drawings (boxes, arrows, text...) and crop,
        /// rotate or flip; the node carries them out on a full-resolution copy of the image. It cannot paint
        /// realistic new content such as a cat or a tree, nor remove objects: the model lists such parts in
        /// notPossible instead of imitating them with shapes, and the node notes them under the image.
        /// </summary>
        /// <param name="image">Image, e.g. the output of Image.ReadFromFile or RevitView.ActiveViewImage</param>
        /// <param name="prompt">What to do with the image, in any language</param>
        /// <param name="model">A model that can see images, e.g. qwen3.5:9b or gemma4:12b</param>
        /// <param name="run">False = nothing is sent and the image comes out unchanged</param>
        /// <param name="showPlan">True = a strip under the image shows the model's plan; what was not possible is noted there anyway</param>
        /// <param name="maxSide">Longer side of the image sent to the model, in pixels; the edits use the original</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <param name="timeoutSeconds">How long to wait; the first call also loads the model into memory</param>
        /// <returns name="image">Edited copy of the image</returns>
        /// <returns name="plan">The model's plan in one sentence</returns>
        /// <returns name="operations">The operations read from the answer, as JSON (box and points as fractions 0-1)</returns>
        /// <returns name="notPossible">Parts of the request the operations cannot do, e.g. painting a cat; empty when everything was possible</returns>
        /// <search>ollama,vision,edit,image,filter,annotate,draw,ai</search>
        [MultiReturn(new[] { "image", "plan", "operations", "notPossible" })]
        public static Dictionary<string, object> ImageToImage(Bitmap image, string prompt, string model = DefaultModel,
            bool run = false, bool showPlan = false, int maxSide = 1024, string host = DefaultHost, double timeoutSeconds = 300)
        {
            if (!run)
                return EditResult(image == null ? null : new Bitmap(image), "", "", new List<string>());   // a copy, never the input instance
            try
            {
                RequireImage(image);
                string request = (prompt ?? "").Trim();
                if (request.Length == 0)
                    throw new OllamaException("Write in the prompt input what to do with the image, e.g. 'make it black and white and circle the door in red'.");
                string name = ModelName(model);
                CoordinateFormat format = CoordinateFormat.ForModel(name);
                OllamaClient.RequireVision(host, name);
                string answer = OllamaClient.ChatWithImages(host, name, Prompts.ImageToImage(request, format),
                    new[] { ImageCodec.ToBase64Png(image, maxSide) }, Prompts.ImageToImageSchema(format.BoxKey),
                    PreciseOptions(), false, timeoutSeconds);
                (string plan, List<string> notPossible, List<ImageOperation> operations) = OperationParser.Parse(answer, format);
                (Bitmap result, int applied) = ImageEditor.Apply(image, operations);
                (string strip, string warning) = EditNotes(plan, notPossible, applied, showPlan);
                if (warning != null)
                    DynamoServices.LogWarningMessageEvents.OnLogWarningMessage(warning);
                if (strip != null)
                {
                    Bitmap withStrip = ImageEditor.AddStrip(result, strip);
                    result.Dispose();
                    result = withStrip;
                }
                return EditResult(result, plan, OperationParser.ToJson(operations), notPossible);
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);
            }
        }

        /// <summary>
        /// Finds objects in an image with a vision model in Ollama and draws labelled boxes around them on a copy
        /// of the image. The labels come back in the language of the prompt.
        /// </summary>
        /// <param name="image">Image, e.g. the output of Image.ReadFromFile or RevitView.ActiveViewImage</param>
        /// <param name="prompt">What to mark, e.g. "windows and doors" or "all furniture"; empty = every distinct object</param>
        /// <param name="model">A model that can see images, e.g. qwen3.5:9b or gemma4:12b</param>
        /// <param name="run">False = nothing is sent and the image comes out unchanged</param>
        /// <param name="maxSide">Longer side of the image sent to the model, in pixels; the boxes are drawn on the original</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <param name="timeoutSeconds">How long to wait; the first call also loads the model into memory</param>
        /// <returns name="image">Copy of the image with the boxes</returns>
        /// <returns name="labels">Label of each box</returns>
        /// <returns name="boxes">Each box as x1, y1, x2, y2: fractions 0-1 of the image size, top left origin</returns>
        /// <search>ollama,vision,detect,find,mark,boxes,objects,ai</search>
        [MultiReturn(new[] { "image", "labels", "boxes" })]
        public static Dictionary<string, object> MarkObjects(Bitmap image, string prompt, string model = DefaultModel,
            bool run = false, int maxSide = 1024, string host = DefaultHost, double timeoutSeconds = 300)
        {
            if (!run)
                return MarkResult(image == null ? null : new Bitmap(image), new List<string>(), new List<List<double>>());
            try
            {
                RequireImage(image);
                string name = ModelName(model);
                string target = string.IsNullOrWhiteSpace(prompt) ? "every distinct object" : prompt.Trim();
                CoordinateFormat format = CoordinateFormat.ForModel(name);
                OllamaClient.RequireVision(host, name);
                string answer = OllamaClient.ChatWithImages(host, name, Prompts.MarkObjects(target, format),
                    new[] { ImageCodec.ToBase64Png(image, maxSide) }, Prompts.MarkObjectsSchema(format.BoxKey),
                    PreciseOptions(), false, timeoutSeconds);
                List<ObjectBox> boxes = ObjectBoxes.Read(answer, format);
                if (boxes.Count == 0)
                    DynamoServices.LogWarningMessageEvents.OnLogWarningMessage("Not found: " + target);
                return MarkResult(
                    ObjectBoxes.Draw(image, boxes, target),
                    boxes.Select(b => b.Label).ToList(),
                    boxes.Select(b => new List<double> { b.X1, b.Y1, b.X2, b.Y2 }).ToList());
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);
            }
        }

        private static void RequireImage(Bitmap image)
        {
            if (image == null)
                throw new OllamaException("No image on the image input. Connect e.g. Image.ReadFromFile and check the node before it for warnings.");
        }

        private static string ModelName(string model) => string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();

        /// <summary>
        /// The strip under the edited image and the node warning, each null when there is nothing to say. When a
        /// part of the request was not possible, the strip says so even without showPlan: the image does not show
        /// everything that was asked.
        /// </summary>
        internal static (string Strip, string Warning) EditNotes(string plan, List<string> notPossible, int applied, bool showPlan)
        {
            string refused = notPossible.Count == 0
                ? ""
                : "Not possible with drawing and filter operations: "
                    + string.Join("; ", notPossible.Select(part => part.TrimEnd('.'))) + ".";
            if (applied == 0)
            {
                string nothing = "No changes made. "
                    + (refused.Length > 0 ? refused : plan.Length > 0 ? plan : "The model returned no usable operations.");
                return (nothing, nothing);
            }
            var lines = new List<string>();
            if (showPlan && plan.Length > 0)
                lines.Add(plan);
            if (refused.Length > 0)
                lines.Add(refused);
            return (lines.Count > 0 ? string.Join("\n", lines) : null,
                refused.Length > 0 ? "Only part of the request was done. " + refused : null);
        }

        // Low temperature = more precise coordinates. No repetition penalty (1.5 by default in qwen3.5), because
        // lists of boxes and operations naturally repeat keys, colors and digits.
        private static JsonObject PreciseOptions() => new()
        {
            ["num_ctx"] = 8192,
            ["num_predict"] = 4096,
            ["temperature"] = 0.2,
            ["presence_penalty"] = 0,
        };

        private static Dictionary<string, object> EditResult(Bitmap image, string plan, string operations, List<string> notPossible) => new()
        {
            ["image"] = image,
            ["plan"] = plan,
            ["operations"] = operations,
            ["notPossible"] = notPossible,
        };

        private static Dictionary<string, object> MarkResult(Bitmap image, List<string> labels, List<List<double>> boxes) => new()
        {
            ["image"] = image,
            ["labels"] = labels,
            ["boxes"] = boxes,
        };
    }
}
