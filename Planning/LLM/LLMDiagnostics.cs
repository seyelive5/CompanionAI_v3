// Planning/LLM/LLMDiagnostics.cs
// LLM 실패의 공용 진단 계층 — 두 LLM 스택(MachineSpirit 대화 / Planning.LLM 전투)이 공유한다.
//
// 왜 공용인가:
//   커뮤니티 제보 "Machine Spirit 이 반응하지 않는다"의 실제 원인은 Ollama 환경 문제가 아니라
//   **실패를 아무데도 보여주지 않은 것**이었다(v3.119.0 에서 대화 쪽 해소). 전투 LLM 은 실패해도
//   휴리스틱으로 정상 폴백하므로 사용자가 "LLM 이 실제로 동작 중인지" 판단할 방법이 전혀 없다 —
//   같은 클래스의 문제가 그대로 남아 있었다. 오류 해석을 한 곳에 두어 두 스택이 같은 문구를 쓴다.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using CompanionAI_v3.Logging;
using UnityEngine;

namespace CompanionAI_v3.Planning.LLM
{
    public static class LLMDiagnostics
    {
        // ════════════════════════════════════════════════════════════
        // 공용: 실패 → 조치 가능한 한 문장
        // ════════════════════════════════════════════════════════════

        /// <summary>모델이 빈 응답을 보냈을 때의 원시 오류 문자열.</summary>
        public const string EmptyResponse = "Empty response from LLM";

        /// <summary>글을 쓰기 전에 토큰 한도에 걸렸을 때의 원시 오류 문자열.</summary>
        public const string TokenLimitReached = "Empty response (token limit reached)";

        /// <summary>답은 왔지만 약속한 형식으로 읽을 수 없었을 때의 원시 오류 문자열.</summary>
        public const string UnreadableResponse = "Unreadable response from LLM";

        private static readonly Regex HttpStatusPrefix = new Regex(@"^HTTP (\d+)");

        /// <summary>
        /// "HTTP 404: …" 꼴의 오류 문자열에서 상태 코드를 읽는다.
        /// 적혀 있지 않으면 200 — 응답은 받았지만 내용이 문제였던 경우(빈 응답, 해석 실패)다.
        /// </summary>
        public static int StatusCodeOf(string rawError)
        {
            var m = HttpStatusPrefix.Match(rawError ?? "");
            return m.Success && int.TryParse(m.Groups[1].Value, out int code) ? code : 200;
        }

        /// <summary>
        /// 원시 실패 정보를 사용자가 조치할 수 있는 한 문장으로 변환.
        /// 원문(코드/예외 메시지)은 로그에 남으므로 여기서는 "무엇을 해야 하는가"에 집중한다.
        /// </summary>
        /// <param name="rawError">전송 계층 오류 문자열 (없으면 null).</param>
        /// <param name="httpStatusCode">HTTP 상태 코드. 0 = 미수신(연결 실패 등).</param>
        /// <param name="wasTimeout">타임아웃으로 실패했는지.</param>
        /// <param name="isLocalOllama">로컬 Ollama 대상인지 (조치 문구가 달라진다).</param>
        /// <param name="apiUrl">대상 URL (문구에 포함).</param>
        /// <param name="model">대상 모델 (문구에 포함).</param>
        public static string DescribeFailure(
            string rawError, int httpStatusCode, bool wasTimeout,
            bool isLocalOllama, string apiUrl, string model)
        {
            string e = rawError ?? "";

            if (wasTimeout || Contains(e, "timeout") || Contains(e, "timed out"))
            {
                return isLocalOllama
                    ? $"The model '{model}' did not respond in time. A smaller model may be needed for this machine."
                    : "The request timed out. Check your connection or try again.";
            }

            // 연결 자체 실패 — 서버 미실행이 압도적으로 흔한 원인
            if (httpStatusCode == 0
                || Contains(e, "Cannot connect") || Contains(e, "Connection refused")
                || Contains(e, "Failed to connect") || Contains(e, "Unable to connect")
                || StartsWith(e, "HTTP 0"))
            {
                return isLocalOllama
                    ? $"Cannot reach Ollama at {apiUrl}. Is the Ollama server running?"
                    : $"Cannot reach the API server at {apiUrl}. Check the URL and your internet connection.";
            }

            if (httpStatusCode == 404 || StartsWith(e, "HTTP 404"))
            {
                return isLocalOllama
                    ? $"Model '{model}' not found on the Ollama server. Pull it first (ollama pull {model}) or pick an installed model."
                    : "Endpoint or model not found (HTTP 404). Check the API URL and model name.";
            }

            if (httpStatusCode == 401 || httpStatusCode == 403
                || StartsWith(e, "HTTP 401") || StartsWith(e, "HTTP 403"))
                return "API key rejected (HTTP 401/403). Check the API key for this provider.";

            if (httpStatusCode == 429 || StartsWith(e, "HTTP 429"))
                return "Rate limited by the provider (HTTP 429). Wait a moment and try again.";

            if (httpStatusCode >= 500 || StartsWith(e, "HTTP 5"))
                return $"The server returned an error ({(e.Length > 0 ? e : $"HTTP {httpStatusCode}")}). Try again shortly.";

            if (Contains(e, TokenLimitReached))
                return $"The model '{model}' used up the token limit before writing a reply. Raise Max Tokens or pick another model.";

            if (Contains(e, "Empty response"))
                return $"The model '{model}' returned an empty response. Try another model.";

            if (Contains(e, UnreadableResponse))
                return $"The model '{model}' did not answer in the expected format. Try another model.";

            return string.IsNullOrEmpty(e)
                ? "Request failed (no detail available)."
                : $"Request failed: {e}";
        }

        private static bool Contains(string s, string sub)
            => !string.IsNullOrEmpty(s) && s.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool StartsWith(string s, string prefix)
            => !string.IsNullOrEmpty(s) && s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        // ════════════════════════════════════════════════════════════
        // 전투 LLM 상태 (Judge / Scorer / Commander 공용)
        // ════════════════════════════════════════════════════════════

        // 단계(지휘관·가중치·판정·사전 로딩)마다 마지막 실패 사유. 한 단계가 성공했다고 다른 단계의 실패를 지우면
        // 계속 실패하는 단계가 있어도 "정상" 으로 보인다.
        private static readonly SortedDictionary<string, string> _combatErrors = new SortedDictionary<string, string>();

        /// <summary>아직 해결되지 않은 전투 LLM 실패 사유(사용자 표시용). 모든 단계가 정상이면 null.</summary>
        public static string CombatLastError { get; private set; }

        /// <summary>전투 LLM 마지막 실패 시각(Time.time). 0 = 실패 이력 없음.</summary>
        public static float CombatLastErrorTime { get; private set; }

        /// <summary>전투 LLM 마지막 성공 시각(Time.time). 0 = 성공 이력 없음.</summary>
        public static float CombatLastSuccessTime { get; private set; }

        /// <summary>마지막으로 받은 답의 소요 시간 (ms). 0 = 아직 받은 답이 없음.</summary>
        public static long CombatLastResponseMs { get; private set; }

        /// <summary>이번 세션 전투 LLM 실패 누적 횟수 (연속 아님 — 총계).</summary>
        public static int CombatFailureCount { get; private set; }

        /// <summary>
        /// 전투 LLM 요청 실패 기록 — 로그는 Warn(조치 문구 포함), 상태는 UI 표시용으로 보관.
        /// 전투 LLM 은 실패해도 휴리스틱으로 폴백하므로 게임은 계속되지만,
        /// 사용자가 "LLM 이 실제로 동작 중인지" 알 수 있어야 한다.
        /// </summary>
        /// <param name="source">호출자 라벨 (Judge/Scorer/Commander).</param>
        public static void RecordCombatFailure(
            string source, string rawError, int httpStatusCode, bool wasTimeout, string apiUrl, string model)
        {
            // 전투 LLM 은 로컬 Ollama 전용 스택 (LLMHttpClient 는 /api/chat 만 사용)
            string reason = DescribeFailure(rawError, httpStatusCode, wasTimeout,
                isLocalOllama: true, apiUrl: apiUrl, model: model);
            _combatErrors[source] = reason;
            RefreshCombatError();
            CombatLastErrorTime = Time.time;
            CombatFailureCount++;

            Log.Planning.Warn($"[{source}] LLM unavailable — {reason} " +
                $"(raw='{rawError}', http={httpStatusCode}, timeout={wasTimeout}, model={model}) — falling back to heuristics");
        }

        /// <summary>전투 LLM 요청 성공 기록 — 상태줄이 "정상"으로 복귀한다.</summary>
        /// <param name="source">성공한 단계. 이 단계의 실패 표시만 지운다.</param>
        /// <param name="responseMs">답을 받는 데 걸린 시간. 모델을 올리기만 한 요청이면 비워 둔다.</param>
        public static void RecordCombatSuccess(string source, long? responseMs = null)
        {
            if (responseMs.HasValue) CombatLastResponseMs = responseMs.Value;
            _combatErrors.Remove(source);
            _combatErrors.Remove(WarmupSource);   // 답이 왔으면 모델은 올라와 있다
            RefreshCombatError();
            CombatLastSuccessTime = Time.time;
        }

        public const string WarmupSource = "LLMWarmup";

        /// <summary>같은 원인이면 한 번만 적고, 일부 단계만 실패했으면 어느 단계인지 앞에 적는다.</summary>
        private static void RefreshCombatError()
            => CombatLastError = _combatErrors.Count == 0 ? null
                : string.Join("  ", _combatErrors.GroupBy(e => e.Value, e => e.Key).Select(g => $"[{string.Join(", ", g)}] {g.Key}"));

        /// <summary>전투 종료/설정 변경 시 상태 초기화.</summary>
        public static void ResetCombatState()
        {
            _combatErrors.Clear();
            CombatLastError = null;
            CombatLastErrorTime = 0f;
            CombatLastSuccessTime = 0f;
            CombatFailureCount = 0;
        }
    }
}
