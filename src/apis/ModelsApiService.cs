using System.Net.Http;
using System.Text.Json;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    /// <summary>
    /// Service for fetching model lists from compatible APIs (LMStudio, Ollama, OpenAI).
    /// </summary>
    public static class ModelsApiService
    {
        private static readonly HttpClient client = new HttpClient()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        public static readonly List<string> APIs_WITH_MODELS_ENDPOINT = new()
        {
            "LMStudio",
            "Ollama",
            "OpenAI"
        };

        public static string GetModelsEndpoint(string apiName, string baseUrl)
        {
            return apiName switch
            {
                "LMStudio" => TextUtil.NormalizeUrl(baseUrl) + "/models",
                "Ollama" => TextUtil.NormalizeUrl(baseUrl) + "/api/tags",
                "OpenAI" => ResolveOpenAIModelsEndpoint(baseUrl),
                _ => null
            };
        }

        private static string ResolveOpenAIModelsEndpoint(string url)
        {
            string resolved = OpenAIConfig.ResolveApiUrl(url);
            // Convert ".../chat/completions" or ".../responses" to ".../models".
            int idx = resolved.LastIndexOf("/chat/completions", StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
                return resolved.Substring(0, idx) + "/models";
            idx = resolved.LastIndexOf("/responses", StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
                return resolved.Substring(0, idx) + "/models";
            return TextUtil.NormalizeUrl(resolved) + "/models";
        }

        public static async Task<List<ModelInfo>> FetchModelsAsync(
            string apiName, string baseUrl, string apiKey = null, CancellationToken token = default)
        {
            string endpoint = GetModelsEndpoint(apiName, baseUrl);
            if (string.IsNullOrEmpty(endpoint))
                return new List<ModelInfo>();

            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                if (!string.IsNullOrWhiteSpace(apiKey))
                    request.Headers.Add("Authorization", $"Bearer {apiKey}");

                var response = await client.SendAsync(request, token);
                if (!response.IsSuccessStatusCode)
                    return new List<ModelInfo>();

                string json = await response.Content.ReadAsStringAsync(token);

                return apiName switch
                {
                    "LMStudio" => ParseLMStudioModels(json),
                    "Ollama" => ParseOllamaModels(json),
                    "OpenAI" => ParseOpenAIModels(json),
                    _ => new List<ModelInfo>()
                };
            }
            catch
            {
                return new List<ModelInfo>();
            }
        }

        public class ModelInfo
        {
            public string Id { get; set; }
            public string DisplayName { get; set; }

            public override string ToString() => DisplayName ?? Id;
        }

        private static List<ModelInfo> ParseLMStudioModels(string json)
        {
            var result = new List<ModelInfo>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("models", out var modelsArray))
                    return result;

                foreach (var model in modelsArray.EnumerateArray())
                {
                    string type = model.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                    if (type != "llm")
                        continue;

                    string key = model.TryGetProperty("key", out var keyProp) ? keyProp.GetString() : null;
                    if (string.IsNullOrEmpty(key))
                        continue;

                    string displayName = model.TryGetProperty("display_name", out var dnProp) ? dnProp.GetString() : key;

                    result.Add(new ModelInfo { Id = key, DisplayName = displayName ?? key });
                }
            }
            catch { }

            return result;
        }

        private static List<ModelInfo> ParseOllamaModels(string json)
        {
            var result = new List<ModelInfo>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("models", out var modelsArray))
                    return result;

                foreach (var model in modelsArray.EnumerateArray())
                {
                    string name = model.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    if (string.IsNullOrEmpty(name))
                        continue;

                    result.Add(new ModelInfo { Id = name, DisplayName = name });
                }
            }
            catch { }

            return result;
        }

        private static List<ModelInfo> ParseOpenAIModels(string json)
        {
            var result = new List<ModelInfo>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("data", out var modelsArray) ||
                    modelsArray.ValueKind != JsonValueKind.Array)
                    return result;

                foreach (var model in modelsArray.EnumerateArray())
                {
                    string id = model.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    if (string.IsNullOrEmpty(id))
                        continue;

                    // Filter to text-completion-capable chat models. Skip embeddings, audio,
                    // image, moderation, and other non-chat endpoints to keep the list useful.
                    if (IsNonChatModel(id))
                        continue;

                    result.Add(new ModelInfo { Id = id, DisplayName = id });
                }

                // Sort: GPT-5 family first, then o-series, then GPT-4*, then everything else.
                result.Sort((a, b) => ModelSortKey(a.Id).CompareTo(ModelSortKey(b.Id)));
            }
            catch { }

            return result;
        }

        private static bool IsNonChatModel(string id)
        {
            string lower = id.ToLowerInvariant();
            string[] nonChatPrefixes =
            {
                "text-embedding", "text-similarity", "text-search",
                "whisper", "tts", "dall-e", "babbage", "davinci", "ada", "curie",
                "omni-moderation", "text-moderation", "gpt-image", "gpt-4o-transcribe",
                "gpt-4o-mini-transcribe", "gpt-4o-realtime", "gpt-4o-mini-realtime",
                "gpt-4o-audio", "gpt-4o-mini-audio", "gpt-4o-mini-tts", "gpt-4o-search",
                "gpt-4o-mini-search", "computer-use", "codex"
            };
            foreach (var prefix in nonChatPrefixes)
            {
                if (lower.StartsWith(prefix))
                    return true;
            }
            return false;
        }

        private static int ModelSortKey(string id)
        {
            string lower = id.ToLowerInvariant();
            if (lower.StartsWith("gpt-5")) return 0;
            if (lower.StartsWith("o5")) return 1;
            if (lower.StartsWith("o4")) return 2;
            if (lower.StartsWith("o3")) return 3;
            if (lower.StartsWith("o1")) return 4;
            if (lower.StartsWith("gpt-4.1")) return 5;
            if (lower.StartsWith("gpt-4o")) return 6;
            if (lower.StartsWith("gpt-4")) return 7;
            if (lower.StartsWith("gpt-3.5")) return 8;
            return 9;
        }
    }
}
