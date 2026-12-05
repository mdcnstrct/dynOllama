using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.DesignScript.Runtime;
using dynOllama.Core;

namespace dynOllama
{
    /// <summary>Talk to local language models served by Ollama (https://ollama.com).</summary>
    public static class Ollama
    {
        private const string DefaultHost = "http://localhost:11434";

        /// <summary>
        /// Lists the models installed in Ollama. Copy a name into the model input of the other nodes.
        /// </summary>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <returns name="models">Names of the installed models</returns>
        /// <search>ollama,llm,ai,model,list,tags</search>
        public static List<string> Models(string host = DefaultHost)
        {
            try
            {
                return OllamaClient.ListModels(host);
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);   // Dynamo shows the message as the node warning
            }
        }

        /// <summary>
        /// Lists the models installed in Ollama with their size and capabilities. "vision" in the capabilities
        /// means the model can see images and works with the Vision nodes.
        /// </summary>
        /// <param name="refresh">Switch it (false/true) to read the list again; Dynamo runs a node again only when an input changes</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <returns name="names">Names of the installed models, sorted</returns>
        /// <returns name="parameters">Number of parameters of each model, e.g. 9.7B</returns>
        /// <returns name="sizesGB">Size of each model on disk in GB</returns>
        /// <returns name="capabilities">What each model can do, e.g. completion, vision, tools, thinking</returns>
        /// <returns name="canSeeImages">True for the models that work with the Vision nodes</returns>
        /// <search>ollama,llm,ai,model,list,details,size,capabilities,vision</search>
        [MultiReturn(new[] { "names", "parameters", "sizesGB", "capabilities", "canSeeImages" })]
        public static Dictionary<string, object> ModelDetails(bool refresh = false, string host = DefaultHost)
        {
            try
            {
                List<ModelInfo> models = OllamaClient.ListModelInfos(host);
                if (models.Count == 0)
                    DynamoServices.LogWarningMessageEvents.OnLogWarningMessage("No models installed. Download one in a terminal, e.g.: ollama pull qwen3.5:9b");
                List<List<string>> capabilities = models
                    .Select(m => OllamaClient.Capabilities(host, m.Name, m.Digest) ?? new List<string>())
                    .ToList();
                return new Dictionary<string, object>
                {
                    ["names"] = models.Select(m => m.Name).ToList(),
                    ["parameters"] = models.Select(m => m.ParameterSize).ToList(),
                    ["sizesGB"] = models.Select(m => Math.Round(m.SizeBytes / 1e9, 1)).ToList(),
                    ["capabilities"] = capabilities,
                    ["canSeeImages"] = capabilities.Select(c => c.Contains("vision")).ToList(),
                };
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);
            }
        }

        /// <summary>
        /// Checks whether Ollama is running and which models are in memory right now. It never stops with an error,
        /// so it can guard the start of a graph, e.g. one run from Dynamo Player.
        /// </summary>
        /// <param name="refresh">Switch it (false/true) to check again; Dynamo runs a node again only when an input changes</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <returns name="running">True when Ollama answers</returns>
        /// <returns name="version">Version of Ollama; empty when it does not answer</returns>
        /// <returns name="loadedModels">Models in memory right now; Ollama.Unload frees them</returns>
        /// <returns name="message">What was found, in one sentence</returns>
        /// <search>ollama,status,running,version,check,loaded,memory</search>
        [MultiReturn(new[] { "running", "version", "loadedModels", "message" })]
        public static Dictionary<string, object> Status(bool refresh = false, string host = DefaultHost)
        {
            string address = OllamaClient.NormalizeHost(host);
            string version;
            try
            {
                version = OllamaClient.Version(address);
            }
            catch (OllamaException ex)
            {
                return StatusResult(false, "", new List<string>(), ex.Message);
            }
            List<string> loaded;
            try
            {
                loaded = OllamaClient.LoadedModels(address);
            }
            catch (OllamaException)
            {
                loaded = new List<string>();   // Ollama runs, it only cannot list its loaded models
            }
            string found = loaded.Count == 0 ? "No model is loaded." : "Loaded: " + string.Join(", ", loaded) + ".";
            string name = version.Length > 0 ? "Ollama " + version : "Ollama";
            return StatusResult(true, version, loaded, $"{name} is running at {address}. {found}");
        }

        /// <summary>
        /// Unloads models from memory (RAM and graphics card), e.g. to free it for Revit. The next call to a model
        /// loads it again, which takes a few seconds. It is also a reset when a model seems stuck on earlier answers.
        /// To unload right after a task, connect an output of the task's node to after; for several nodes, join
        /// their outputs with List.Create.
        /// </summary>
        /// <param name="after">Optional: an output of the node that has to finish first, e.g. the answer of Vision.ImageToText. Its value is not used, and a list still unloads once</param>
        /// <param name="model">Model to unload; empty = every loaded model</param>
        /// <param name="run">True unloads; false does nothing</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <returns name="unloaded">Models that were unloaded</returns>
        /// <search>ollama,unload,free,memory,vram,gpu,reset,reload,after</search>
        public static List<string> Unload([ArbitraryDimensionArrayImport] object after = null, string model = "",
            bool run = false, string host = DefaultHost)
        {
            // "after" only orders the nodes: Dynamo runs this node once the connected node is done. The attribute
            // takes a list as one value, so a list does not run the node once per item.
            if (!run)
                return new List<string>();
            try
            {
                string wanted = (model ?? "").Trim();
                List<string> loaded = OllamaClient.LoadedModels(host);
                // only loaded models: for any other model Ollama would load it just to unload it
                List<string> targets = wanted.Length == 0 ? loaded : loaded.Where(name => SameModel(name, wanted)).ToList();
                if (targets.Count == 0)
                    DynamoServices.LogWarningMessageEvents.OnLogWarningMessage(
                        wanted.Length == 0 ? "No model is loaded." : $"Model '{wanted}' is not loaded.");
                foreach (string name in targets)
                    OllamaClient.Unload(host, name);
                return targets;
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);
            }
        }

        // "llama3.2" means "llama3.2:latest" in Ollama
        private static bool SameModel(string loaded, string wanted) =>
            string.Equals(loaded, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(loaded, wanted + ":latest", StringComparison.OrdinalIgnoreCase);

        private static Dictionary<string, object> StatusResult(bool running, string version, List<string> loaded, string message) => new()
        {
            ["running"] = running,
            ["version"] = version,
            ["loadedModels"] = loaded,
            ["message"] = message,
        };

        /// <summary>
        /// Sends a prompt to a local model in Ollama and returns its answer as text. With memory on, the model
        /// remembers the conversation, so the next prompt can refer to the previous answers.
        /// </summary>
        /// <param name="prompt">What you want, in any language</param>
        /// <param name="model">Model name from Ollama.Models; empty = first installed model</param>
        /// <param name="run">False = nothing is sent (handy while editing the graph)</param>
        /// <param name="memory">True = remember the last 8 exchanges with this model while Dynamo is open</param>
        /// <param name="host">Ollama address, usually http://localhost:11434</param>
        /// <param name="temperature">0 = predictable, 1 = more creative</param>
        /// <param name="seed">A number of 0 or more repeats the same answer; -1 = random</param>
        /// <param name="timeoutSeconds">How long to wait; the first call also loads the model into memory</param>
        /// <param name="systemPrompt">Instructions for the model that apply to the whole conversation; empty = none</param>
        /// <returns name="answer">Answer of the model; empty when run is false</returns>
        /// <search>ollama,llm,ai,chat,prompt,text,ask</search>
        public static string Chat(
            string prompt,
            string model = "",
            bool run = false,
            bool memory = true,
            string host = DefaultHost,
            double temperature = 0.7,
            int seed = -1,
            double timeoutSeconds = 300,
            string systemPrompt = "")
        {
            if (!run)
                return "";
            try
            {
                return OllamaClient.Chat(new ChatSettings
                {
                    Prompt = prompt,
                    Model = model,
                    Memory = memory,
                    Host = host,
                    Temperature = temperature,
                    Seed = seed,
                    TimeoutSeconds = timeoutSeconds,
                    SystemPrompt = systemPrompt,
                });
            }
            catch (OllamaException ex)
            {
                throw new Exception(ex.Message);
            }
        }
    }
}
