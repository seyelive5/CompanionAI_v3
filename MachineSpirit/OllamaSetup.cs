// MachineSpirit/OllamaSetup.cs
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Networking;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.MachineSpirit
{
    /// <summary>
    /// Ollama 서버 확인과 설치된 모델 관리 (목록, 삭제, 틀 보정). 내려받기는 OllamaInstaller.
    /// All operations are non-blocking (coroutine-based).
    /// </summary>
    public static class OllamaSetup
    {
        /// <summary>모델 관리와 대화가 함께 쓰는 서버 주소.</summary>
        public static string BaseUrl => Main.Settings?.MachineSpirit?.OllamaUrl ?? "http://localhost:11434";

        /// <summary>마지막 확인 때 서버가 응답했는지. 설치된 모델이 없어도 서버가 켜져 있으면 true.</summary>
        public static bool ServerReachable { get; private set; }

        // ════════════════════════════════════════════════════════════
        // Installed Model Detection + Management
        // ════════════════════════════════════════════════════════════

        public struct InstalledModel
        {
            public string Name;     // display name (e.g., "gemma4:e4b-it-qat")
            public string FullName; // full name for API calls (e.g., "gemma4:e4b-it-qat")
            public float SizeGB;    // size in GB
        }

        private static readonly List<InstalledModel> _installedModels = new List<InstalledModel>();
        private static bool _isFetchingModels;
        private static bool _isDeletingModel;
        private static string _deleteConfirmModel; // model name pending deletion confirmation

        public static IReadOnlyList<InstalledModel> InstalledModels => _installedModels;
        public static bool IsFetchingModels => _isFetchingModels;
        public static bool IsDeletingModel => _isDeletingModel;
        public static string DeleteConfirmModel { get => _deleteConfirmModel; set => _deleteConfirmModel = value; }

        /// <summary>
        /// Fetch list of installed Ollama models via /api/tags endpoint.
        /// </summary>
        public static IEnumerator FetchInstalledModels()
        {
            if (_isFetchingModels)
            {
                while (_isFetchingModels) yield return null;   // 이미 확인 중 — 그 결과를 함께 쓴다
                yield break;
            }
            _isFetchingModels = true;
            bool reached = false;
            try
            {
                using (var request = UnityWebRequest.Get(BaseUrl + "/api/tags"))
                {
                    request.timeout = 5;
                    yield return request.SendWebRequest();

                    reached = request.result == UnityWebRequest.Result.Success;
                    if (reached) ReadInstalledModels(request.downloadHandler.text);
                    else Log.MachineSpirit.Debug($"[MachineSpirit] Ollama not reachable at {BaseUrl}: {request.error}");
                }
            }
            finally
            {
                ServerReachable = reached;
                if (!reached) _installedModels.Clear();
                _isFetchingModels = false;
            }
        }

        private static void ReadInstalledModels(string response)
        {
            try
            {
                var json = Newtonsoft.Json.Linq.JObject.Parse(response);
                var models = json["models"];
                _installedModels.Clear();

                if (models != null)
                {
                    foreach (var model in models)
                    {
                        string name = model["name"]?.ToString();
                        if (string.IsNullOrEmpty(name)) continue;

                        string displayName = name.EndsWith(":latest")
                            ? name.Substring(0, name.Length - 7) : name;

                        long sizeBytes = (long)(model["size"] ?? 0);
                        float sizeGB = sizeBytes / (1024f * 1024f * 1024f);

                        _installedModels.Add(new InstalledModel
                        {
                            Name = displayName,
                            FullName = name,
                            SizeGB = sizeGB
                        });
                    }
                }

                Log.MachineSpirit.Debug($"[MachineSpirit] Found {_installedModels.Count} installed Ollama models");
            }
            catch (System.Exception ex)
            {
                Log.MachineSpirit.Error(ex, $"[MachineSpirit] Failed to parse Ollama models");
            }
        }

        /// <summary>
        /// Delete an Ollama model via /api/delete endpoint.
        /// </summary>
        public static IEnumerator DeleteModel(string modelName)
        {
            if (_isDeletingModel) yield break;
            _isDeletingModel = true;
            _deleteConfirmModel = null;

            var url = BaseUrl + "/api/delete";
            // Use full name with :latest if no tag specified
            string fullName = modelName.Contains(":") ? modelName : modelName + ":latest";
            var body = new JObject { ["name"] = fullName }.ToString(Formatting.None);

            bool deleted;
            try
            {
                using (var request = JsonRequest(url, "DELETE", body, timeoutSeconds: 30))
                {
                    yield return request.SendWebRequest();
                    deleted = request.result == UnityWebRequest.Result.Success;
                    if (deleted) Log.MachineSpirit.Debug($"[MachineSpirit] Model '{modelName}' deleted successfully");
                    else Log.MachineSpirit.Warn($"[MachineSpirit] Model delete failed: {request.error}");
                }
            }
            finally
            {
                _isDeletingModel = false;
            }
            if (deleted) yield return FetchInstalledModels();
        }

        private static UnityWebRequest JsonRequest(string url, string method, string body, int timeoutSeconds)
        {
            var request = new UnityWebRequest(url, method)
            {
                uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(body)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = timeoutSeconds
            };
            request.SetRequestHeader("Content-Type", "application/json");
            return request;
        }

        // ════════════════════════════════════════════════════════════
        // Auto-template fix for template-less community models
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// Check if an installed model has a chat template. If not, create a wrapper
        /// model with the correct template for its family (Mistral Instruct, ChatML, etc.)
        /// </summary>
        public static IEnumerator CheckAndFixTemplate(string modelName)
        {
            // Step 1: Check if model has a template via /api/show
            var showUrl = BaseUrl + "/api/show";
            var showBody = new JObject { ["name"] = modelName }.ToString(Formatting.None);

            string modelInfo;
            using (var request = JsonRequest(showUrl, "POST", showBody, timeoutSeconds: 10))
            {
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    Log.MachineSpirit.Debug($"[MachineSpirit] Cannot check template for '{modelName}': {request.error}");
                    yield break;
                }
                modelInfo = request.downloadHandler.text;
            }

            bool hasTemplate = false;
            string existingTemplate = "";
            try
            {
                var json = Newtonsoft.Json.Linq.JObject.Parse(modelInfo);
                existingTemplate = json["template"]?.ToString() ?? "";
                // A bare model has empty template or just "{{ .Prompt }}"
                hasTemplate = !string.IsNullOrEmpty(existingTemplate)
                    && !existingTemplate.Trim().Equals("{{ .Prompt }}", System.StringComparison.OrdinalIgnoreCase);
            }
            catch (JsonException ex)
            {
                // 틀이 있는지 알 수 없으면 건드리지 않는다
                Log.MachineSpirit.Error(ex, $"[MachineSpirit] Template info for '{modelName}' is unreadable");
                hasTemplate = true;
            }

            if (hasTemplate)
            {
                Log.MachineSpirit.Debug($"[MachineSpirit] Model '{modelName}' has template — no fix needed");
                yield break;
            }

            Log.MachineSpirit.Debug($"[MachineSpirit] Model '{modelName}' has NO template — applying auto-fix");

            // Step 2: Detect model family and choose appropriate template
            var family = LLMClient.DetectFamily(modelName);
            string template;
            string stopTokens;

            switch (family)
            {
                case LLMClient.ModelFamily.Gemma:
                    // Gemma has built-in template in Ollama — do NOT override
                    Log.MachineSpirit.Debug($"[MachineSpirit] Gemma model detected — skipping template fix (has built-in template)");
                    yield break;
                case LLMClient.ModelFamily.Mistral:
                    // Mistral Instruct v2/v3 format
                    template = "[INST] {{ if .System }}{{ .System }}\n{{ end }}{{ .Prompt }} [/INST]";
                    stopTokens = "[INST], [/INST], </s>";
                    break;
                case LLMClient.ModelFamily.Qwen3:
                case LLMClient.ModelFamily.Qwen2:
                    // ChatML format
                    template = "<|im_start|>system\n{{ .System }}<|im_end|>\n<|im_start|>user\n{{ .Prompt }}<|im_end|>\n<|im_start|>assistant\n";
                    stopTokens = "<|im_start|>, <|im_end|>";
                    break;
                default:
                    // Generic ChatML fallback
                    template = "<|im_start|>system\n{{ .System }}<|im_end|>\n<|im_start|>user\n{{ .Prompt }}<|im_end|>\n<|im_start|>assistant\n";
                    stopTokens = "<|im_start|>, <|im_end|>";
                    break;
            }

            // Step 3: Create wrapper model with template via /api/create
            var createUrl = BaseUrl + "/api/create";

            // Use a clean local name (strip namespace for readability)
            string localName = modelName;
            if (localName.Contains("/"))
            {
                string afterSlash = localName.Substring(localName.IndexOf('/') + 1);
                if (afterSlash.Contains(":"))
                    afterSlash = afterSlash.Substring(0, afterSlash.IndexOf(':'));
                localName = afterSlash;
            }

            // Parse stop tokens into JArray
            var stopArray = new Newtonsoft.Json.Linq.JArray();
            foreach (var s in stopTokens.Split(','))
                stopArray.Add(s.Trim().Trim('"'));

            var createBody = new Newtonsoft.Json.Linq.JObject
            {
                ["model"] = localName,
                ["from"] = modelName,
                ["template"] = template,
                ["stream"] = false,
                ["parameters"] = new Newtonsoft.Json.Linq.JObject
                {
                    ["stop"] = stopArray,
                    ["num_ctx"] = 8192
                }
            };

            using (var request = JsonRequest(createUrl, "POST", createBody.ToString(), timeoutSeconds: 60))
            {
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success)
                {
                    Log.MachineSpirit.Debug($"[MachineSpirit] Created template-fixed model '{localName}' from '{modelName}'");
                    // Update the config to use the fixed local model
                    _templateFixedModel = localName;
                }
                else
                {
                    Log.MachineSpirit.Warn($"[MachineSpirit] Template fix failed: {request.error}");
                }
            }
        }

        private static string _templateFixedModel;

        /// <summary>틀을 보정해 새로 만든 모델의 이름을 한 번 꺼낸다. 만들지 않았으면 null.</summary>
        public static string TakeTemplateFixedModel()
        {
            string model = _templateFixedModel;
            _templateFixedModel = null;
            return model;
        }
    }
}
