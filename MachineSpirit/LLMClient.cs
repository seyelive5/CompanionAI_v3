// MachineSpirit/LLMClient.cs
// 대화 LLM 전송 — Ollama 스트리밍 + OpenAI 호환 서비스. 글 처리는 LLMText.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Planning.LLM;

namespace CompanionAI_v3.MachineSpirit
{
    public static class LLMClient
    {
        /// <summary>진행 중인 대화 요청 하나. 취소되면 늦게 온 응답을 버린다.</summary>
        private sealed class ActiveRequest
        {
            public UnityWebRequest Web;
            public bool Cancelled;
        }

        private static ActiveRequest _active;
        public static bool IsRequesting => _active != null;

        /// <summary>진행 중인 대화 요청을 끊는다. 그 요청의 콜백은 불리지 않는다.</summary>
        public static void CancelActive()
        {
            if (_active == null) return;
            _active.Cancelled = true;
            _active.Web.Abort();
            _active = null;
        }

        public class ChatMessage
        {
            [JsonProperty("role")] public string Role;
            [JsonProperty("content")] public string Content;
            [JsonProperty("images", NullValueHandling = NullValueHandling.Ignore)]
            public List<string> Images;
        }

        // ════════════════════════════════════════════════════════════
        // Ollama Native API — Streaming + Full Sampling Control
        // ════════════════════════════════════════════════════════════

        /// <summary>소형/중형 경계 (십억 파라미터). 미만이면 0(소형).</summary>
        private const float SIZE_CLASS_SMALL_MAX_B = 6f;
        /// <summary>중형/대형 경계 (십억 파라미터). 이상이면 2(대형).</summary>
        private const float SIZE_CLASS_LARGE_MIN_B = 20f;

        /// <summary>
        /// Classify model into size tier: 0=small(~1-4B), 1=mid(~7-14B), 2=large(~20B+).
        /// 태그에서 파라미터 수를 파싱해 판정한다 (<see cref="ParseParamBillions"/>).
        ///
        /// 이전 구현은 부분 문자열 포함(`m.Contains("4b")` 등)이라 신형 태그에서 깨졌다:
        ///   gemma4:31b   → "1b" 에 걸려 소형 판정 → 31B 모델에 4096 컨텍스트
        ///   qwen3.5:0.8b → "8b" 에 걸려 중형 판정
        ///   gemma4:26b · gemma4:e2b · qwen3.5:2b · qwen3.5:35b · qwen3.5:122b → 어디에도 안 걸려 중형 폴백
        /// </summary>
        public static int GetModelSizeClass(string model)
        {
            if (string.IsNullOrEmpty(model)) return 1;
            string m = model.ToLowerInvariant();

            float billions = ParseParamBillions(m);
            if (billions > 0f)
            {
                if (billions < SIZE_CLASS_SMALL_MAX_B) return 0;
                if (billions >= SIZE_CLASS_LARGE_MIN_B) return 2;
                return 1;
            }

            // 이름에 크기가 없는 모델 — 알려진 것만 수동 매핑
            if (m.Contains("mistral-nemo") || m.Contains("nemomix")) return 1;  // 12B

            return 1; // Default: mid-range
        }

        /// <summary>
        /// 모델 태그에서 파라미터 수(십억 단위)를 뽑는다. 없으면 0.
        ///
        /// `숫자+b`(십억) 또는 `숫자+m`(백만) 중 **가장 앞의 것**을 취한다.
        /// 앞의 것인 이유: MoE 표기 `gemma4:26b-a4b` 는 총 26B / 활성 4B 이고, 메모리를 결정하는 건 총량이다.
        /// 양자화·포맷 접미사(`-it-q4_K_M`, `-mlx-bf16`, `:q4-k-m`)의 숫자는 크기 표기 뒤에 오므로 영향이 없고,
        /// 계열 번호(`qwen3.5:`, `gemma4:`, `llama-3.3-`)는 뒤에 b/m 이 붙지 않아 자연히 걸러진다.
        /// </summary>
        private static float ParseParamBillions(string m)
        {
            for (int i = 0; i < m.Length; i++)
            {
                if (!char.IsDigit(m[i])) continue;

                int start = i;
                int j = i;
                while (j < m.Length && (char.IsDigit(m[j]) || m[j] == '.')) j++;
                if (j >= m.Length) break;  // 숫자로 끝남 = 단위 없음

                char unit = m[j];
                if (unit != 'b' && unit != 'm') { i = j; continue; }

                // 단위 뒤에 숫자가 이어지면 크기 표기가 아니다 (방어적)
                if (j + 1 < m.Length && char.IsDigit(m[j + 1])) { i = j; continue; }

                if (!float.TryParse(m.Substring(start, j - start), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out float value) || value <= 0f)
                {
                    i = j;
                    continue;
                }

                return unit == 'm' ? value / 1000f : value;
            }
            return 0f;
        }

        /// <summary>모델이 클수록 문맥을 길게 준다 — 작은 모델은 VRAM 도 작고 긴 문맥을 다루지 못한다.</summary>
        private static int GetOllamaContextSize(string model)
        {
            switch (GetModelSizeClass(model))
            {
                case 0: return 4096;   // Small (1-4B)
                case 2: return 16384;  // Large (27B+)
                default: return 8192;  // Mid (7-14B)
            }
        }

        // Model family detection for per-family sampling profiles
        internal enum ModelFamily { Gemma, Mistral, Qwen3, Qwen2, Other }

        internal static ModelFamily DetectFamily(string model)
        {
            if (string.IsNullOrEmpty(model)) return ModelFamily.Other;
            string m = model.ToLowerInvariant();
            if (m.Contains("gemma") || m.Contains("big-tiger") || m.Contains("daichi") || m.Contains("pascal")) return ModelFamily.Gemma;
            if (m.Contains("qwen3") || m.Contains("qwq")) return ModelFamily.Qwen3;
            if (m.Contains("qwen")) return ModelFamily.Qwen2;
            if (m.Contains("mistral") || m.Contains("nemo") || m.Contains("nemomix") || m.Contains("mixtral")) return ModelFamily.Mistral;
            return ModelFamily.Other;
        }

        /// <summary>
        /// thinking 지원 모델 감지 — think:false 로 끄지 않으면 reasoning 에 토큰을 다 써서 content 가
        /// 비거나 지연됨(gemma4-e4b-rp 무응답 사례 — 8초 thinking, content 빔). Qwen3 + gemma4(thinking 변형) 포함.
        /// </summary>
        internal static bool IsThinkingModel(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            string m = model.ToLowerInvariant();
            return m.Contains("qwen3") || m.Contains("qwq")
                || m.Contains("gemma4") || m.Contains("gemma-4")
                || m.Contains("thinking") || m.Contains("reasoning") || m.Contains("-think");
        }

        /// <summary>
        /// Per-family sampling profile. Each model family has different optimal parameters.
        /// </summary>
        private static JObject BuildSamplingOptions(MachineSpiritConfig config, string model)
        {
            int numCtx = GetOllamaContextSize(model);
            var family = DetectFamily(model);

            // Research-backed optimal parameters per family
            // Sources: Google official (Gemma), community RP benchmarks (Mistral/NemoMix),
            //          Qwen official docs, Ollama GitHub issues (#9871, #14493, #10159)
            switch (family)
            {
                case ModelFamily.Gemma:
                    return new JObject
                    {
                        ["temperature"] = 1.0,    // Google official — Ollama may default to 0.1 (bug #9871)
                        ["top_k"] = 64,            // Google official — Ollama default 40 is too low
                        ["top_p"] = 0.95,
                        ["min_p"] = 0.01,
                        ["repeat_penalty"] = 1.0,  // Must be 1.0 — Gemma degrades with penalty
                        ["repeat_last_n"] = 256,
                        ["num_ctx"] = numCtx,
                        ["num_predict"] = config.MaxTokens
                    };
                case ModelFamily.Mistral:
                    return new JObject
                    {
                        ["temperature"] = 1.0,     // Mistral/NeMo: high temp for creative RP
                        ["top_k"] = 40,
                        ["top_p"] = 0.95,
                        ["min_p"] = 0.1,            // Critical — below 0.1 causes logic breakdown
                        ["repeat_penalty"] = 1.1,   // NeMo has inherent repetition tendency
                        ["repeat_last_n"] = 128,
                        ["num_ctx"] = numCtx,
                        ["num_predict"] = config.MaxTokens,
                        // Stop sequences to prevent RP-tuned models from narrating
                        ["stop"] = new JArray(
                            "\n**",            // Bold character name format
                            "\nLord Captain:", // Writing as player
                            "\n*"              // Asterisk action narration
                        )
                    };
                case ModelFamily.Qwen3:
                    return new JObject
                    {
                        ["temperature"] = 0.7,     // Qwen official — >0.8 causes repetition loops
                        ["top_k"] = 20,             // Conservative for stability
                        ["top_p"] = 0.8,
                        ["min_p"] = 0.05,
                        ["repeat_penalty"] = 1.05,
                        ["repeat_last_n"] = 64,
                        ["num_ctx"] = numCtx,
                        ["num_predict"] = config.MaxTokens
                    };
                default: // Qwen2, Other
                    return new JObject
                    {
                        ["temperature"] = 0.7,     // Qwen2.5 official
                        ["top_k"] = 20,
                        ["top_p"] = 0.8,
                        ["min_p"] = 0.05,
                        ["repeat_penalty"] = 1.05,
                        ["repeat_last_n"] = 128,
                        ["num_ctx"] = numCtx,
                        ["num_predict"] = config.MaxTokens,
                        // Stop sequences to prevent RP-tuned models from narrating
                        ["stop"] = new JArray(
                            "\n**",            // Bold character name format
                            "\nLord Captain:", // Writing as player
                            "\n*"              // Asterisk action narration
                        )
                    };
            }
        }

        /// <summary>
        /// Send streaming request to Ollama's native /api/chat endpoint.
        /// Provides real-time token display + full sampling parameter control.
        /// onToken is called per-frame with accumulated new tokens.
        /// 취소되면(<see cref="CancelActive"/>) 어떤 콜백도 부르지 않는다.
        /// </summary>
        public static IEnumerator SendOllamaStreaming(
            MachineSpiritConfig config,
            List<ChatMessage> messages,
            Action<string> onToken,
            Action onComplete,
            Action<string> onError)
        {
            var requestBody = BuildOllamaBody(config.Model, messages, stream: true, BuildSamplingOptions(config, config.Model));
            string url = config.OllamaUrl + "/api/chat";
            Log.MachineSpirit.Debug($"[MachineSpirit] Ollama streaming → {url}, model={config.Model}");

            var handler = new NdjsonHandler();
            var active = BeginRequest(url, requestBody, handler, apiKey: null, timeoutSeconds: 120, out string cannotSend); // 모델을 올리는 시간 포함
            if (active == null)
            {
                onError?.Invoke(cannotSend);
                yield break;
            }
            var think = new ThinkTagFilter();

            string serverError = null;

            void ReadPending()
            {
                var text = new StringBuilder();
                while (handler.TryRead(out var line))
                {
                    // {"message":{"content":"token"},"done":false} 또는 {"error":"..."}
                    text.Append((line["message"] as JObject)?["content"]?.ToString());
                    serverError = line["error"]?.ToString() ?? serverError;
                }
                string visible = text.Length > 0 ? think.Feed(text.ToString()) : null;
                if (visible != null) onToken?.Invoke(visible);
            }

            string failure;
            try
            {
                while (!active.Web.isDone && !active.Cancelled)
                {
                    ReadPending();
                    yield return null;
                }
                if (active.Cancelled) yield break;

                ReadPending();
                string tail = think.Finish();
                if (tail != null) onToken?.Invoke(tail);

                bool failed = active.Web.result != UnityWebRequest.Result.Success || serverError != null;
                failure = failed ? DescribeHttpFailure(active.Web, serverError) : null;
            }
            finally
            {
                EndRequest(active);
            }

            if (failure != null) onError?.Invoke(failure);
            else onComplete?.Invoke();
        }

        private static JObject BuildOllamaBody(string model, List<ChatMessage> messages, bool stream, JObject options)
        {
            var body = new JObject
            {
                ["model"] = model,
                ["messages"] = JArray.FromObject(messages),
                ["stream"] = stream,
                ["keep_alive"] = -1,
                ["options"] = options
            };
            // thinking 모델은 think:false 필수 — 안 끄면 reasoning 에 토큰을 다 써서 content 가 빈다. gemma4 포함.
            if (IsThinkingModel(model)) body["think"] = false;
            return body;
        }

        // ════════════════════════════════════════════════════════════
        // OpenAI-Compatible API — Non-streaming (Gemini, Groq, OpenAI, Custom)
        // ════════════════════════════════════════════════════════════

        /// <summary>취소되면(<see cref="CancelActive"/>) 어떤 콜백도 부르지 않는다.</summary>
        public static IEnumerator SendChatRequest(
            MachineSpiritConfig config,
            List<ChatMessage> messages,
            Action<string> onResponse,
            Action<string> onError)
        {
            // Gemini 는 생각에 쓴 토큰까지 한도에 넣으므로 한도를 보내지 않는다
            int? maxTokens = config.Provider == ApiProvider.Gemini ? (int?)null : config.MaxTokens;
            string url = config.ApiUrl.TrimEnd('/') + "/chat/completions";
            string body = null;
            string failure = null;

            while (true)
            {
                var requestBody = BuildCompatibleBody(config.Model, messages, config.Temperature, maxTokens);
                var active = BeginRequest(url, requestBody, new DownloadHandlerBuffer(), config.ApiKey, timeoutSeconds: 30, out failure);
                if (active == null) break;

                bool rejected;
                try
                {
                    while (!active.Web.isDone && !active.Cancelled) yield return null;
                    if (active.Cancelled) yield break;

                    body = active.Web.downloadHandler?.text;
                    rejected = active.Web.responseCode == 400 && LearnRejectedParameter(config.Model, requestBody, body);
                    failure = active.Web.result == UnityWebRequest.Result.Success
                        ? null
                        : DescribeHttpFailure(active.Web, LLMText.ServerErrorMessage(body));
                }
                finally
                {
                    EndRequest(active);
                }

                if (!rejected) break;
            }

            if (failure != null)
            {
                onError?.Invoke(failure);
                yield break;
            }

            string content = ReadCompatibleReply(body, out string problem);
            if (problem != null) onError?.Invoke(problem);
            else onResponse?.Invoke(content);
        }

        // 서버가 거부한 항목을 모델별로 기억한다. OpenAI 호환 서비스라도 모델에 따라
        // max_tokens 대신 max_completion_tokens 만 받거나, temperature 변경을 받지 않는다.
        private static readonly HashSet<string> _usesCompletionTokens = new HashSet<string>();
        private static readonly HashSet<string> _rejectsTemperature = new HashSet<string>();

        private static JObject BuildCompatibleBody(string model, List<ChatMessage> messages, float temperature, int? maxTokens)
        {
            var body = new JObject
            {
                ["model"] = model,
                ["messages"] = JArray.FromObject(messages)
            };
            if (!_rejectsTemperature.Contains(model)) body["temperature"] = temperature;
            if (maxTokens.HasValue)
                body[_usesCompletionTokens.Contains(model) ? "max_completion_tokens" : "max_tokens"] = maxTokens.Value;
            return body;
        }

        /// <summary>거부된 항목이 우리가 보낸 것이면 기억하고 true — 바꿔서 다시 보내면 된다.</summary>
        private static bool LearnRejectedParameter(string model, JObject sent, string responseBody)
        {
            string message = LLMText.ServerErrorMessage(responseBody);
            if (message == null) return false;
            if (sent["max_tokens"] != null && message.Contains("max_completion_tokens"))
                return _usesCompletionTokens.Add(model);
            if (sent["temperature"] != null && message.Contains("temperature"))
                return _rejectsTemperature.Add(model);
            return false;
        }

        private static string ReadCompatibleReply(string body, out string problem)
        {
            problem = null;
            try
            {
                var choice = JObject.Parse(body)["choices"]?[0];
                string content = choice?["message"]?["content"]?.ToString();
                bool cutOff = choice?["finish_reason"]?.ToString() == "length";
                Log.MachineSpirit.Debug($"[MachineSpirit] response_len={content?.Length ?? 0}, cut_off={cutOff}");

                if (!string.IsNullOrWhiteSpace(content)) return content.Trim();
                problem = cutOff ? LLMDiagnostics.TokenLimitReached : LLMDiagnostics.EmptyResponse;
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, "[MachineSpirit] Reply parse failed");
                problem = $"Parse error: {ex.Message}";
            }
            return null;
        }

        // ════════════════════════════════════════════════════════════
        // Background Request — For conversation summary (독립 — IsRequesting 에 영향 없음)
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// 대화 요약용 요청. 사용자 대화를 막지 않는다.
        /// 끝나면 onDone 을 한 번 부른다 (실패하면 null).
        /// </summary>
        public static IEnumerator SendBackgroundRequest(
            MachineSpiritConfig config,
            List<ChatMessage> messages,
            Action<string> onDone)
        {
            const int SummaryTokens = 300;
            const float SummaryTemperature = 0.3f;

            bool ollama = config.Provider == ApiProvider.Ollama;
            JObject requestBody;
            if (ollama)
            {
                requestBody = BuildOllamaBody(config.Model, messages, stream: false, new JObject
                {
                    ["temperature"] = SummaryTemperature,
                    ["repeat_penalty"] = DetectFamily(config.Model) == ModelFamily.Mistral ? 1.05 : 1.0,
                    ["num_predict"] = SummaryTokens,
                    // 대화와 같은 값이어야 한다 — 다르면 Ollama 가 모델을 다시 올린다
                    ["num_ctx"] = GetOllamaContextSize(config.Model)
                });
            }
            else
            {
                int? maxTokens = config.Provider == ApiProvider.Gemini ? (int?)null : SummaryTokens;
                requestBody = BuildCompatibleBody(config.Model, messages, SummaryTemperature, maxTokens);
            }

            string url = ollama ? config.OllamaUrl + "/api/chat" : config.ApiUrl.TrimEnd('/') + "/chat/completions";
            using (var web = BuildPost(url, requestBody, new DownloadHandlerBuffer(), ollama ? null : config.ApiKey, 60))
            {
                yield return web.SendWebRequest();

                string body = web.downloadHandler?.text;
                string summary = null;
                if (web.result != UnityWebRequest.Result.Success)
                    Log.MachineSpirit.Warn($"[MachineSpirit] Summary request failed: {DescribeHttpFailure(web, LLMText.ServerErrorMessage(body))}");
                else if (ollama)
                    summary = LLMText.Clean(LLMHttpClient.ExtractContent(body));
                else
                    summary = LLMText.Clean(ReadCompatibleReply(body, out _));

                onDone?.Invoke(string.IsNullOrWhiteSpace(summary) ? null : summary);
            }
        }

        // ════════════════════════════════════════════════════════════
        // 공통 전송
        // ════════════════════════════════════════════════════════════

        private static UnityWebRequest BuildPost(string url, JObject body, DownloadHandler handler, string apiKey, int timeoutSeconds)
        {
            var web = new UnityWebRequest(url, "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body.ToString(Formatting.None))),
                downloadHandler = handler,
                timeout = timeoutSeconds
            };
            web.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrEmpty(apiKey))
                web.SetRequestHeader("Authorization", $"Bearer {apiKey}");
            return web;
        }

        /// <summary>요청을 만들어 보낸다. 주소나 키의 형식이 잘못돼 보낼 수 없으면 null 과 이유.</summary>
        private static ActiveRequest BeginRequest(string url, JObject body, DownloadHandler handler, string apiKey,
            int timeoutSeconds, out string failure)
        {
            UnityWebRequest web = null;
            try
            {
                web = BuildPost(url, body, handler, apiKey, timeoutSeconds);
                web.SendWebRequest();
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, "[MachineSpirit] Request could not be sent");
                web?.Dispose();
                failure = $"Cannot send the request — check the API URL and key ({ex.Message})";
                return null;
            }
            failure = null;
            _active = new ActiveRequest { Web = web };
            return _active;
        }

        private static void EndRequest(ActiveRequest request)
        {
            request.Web.Dispose();
            if (_active == request) _active = null;
        }

        /// <summary>"HTTP 코드: 오류 — 서버 설명". 상태 코드는 LLMDiagnostics 가 다시 읽는다.</summary>
        private static string DescribeHttpFailure(UnityWebRequest web, string serverMessage)
        {
            const int MaxDetail = 200;
            string failure = $"HTTP {web.responseCode}: {web.error}";
            bool keyRejected = web.responseCode == 401 || web.responseCode == 403;  // 본문에 키 일부가 실려 올 수 있다
            if (keyRejected || string.IsNullOrEmpty(serverMessage)) return failure;
            if (serverMessage.Length > MaxDetail) serverMessage = serverMessage.Substring(0, MaxDetail) + "...";
            return $"{failure} — {serverMessage}";
        }
    }
}
