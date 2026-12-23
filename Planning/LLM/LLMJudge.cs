// Planning/LLM/LLMJudge.cs
// ★ Phase 3: LLM-as-Judge — 후보 플랜 중 최선을 Ollama Structured Output으로 선택.
// ★ v3.114.0 (Phase F.2): UnityWebRequest → LLMHttpClient 마이그레이션 (Score + Confidence 양 variant).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.MachineSpirit;
using CompanionAI_v3.Settings;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// ★ Phase 3: LLM-as-Judge — 후보 플랜 중 최선 선택.
    /// Ollama Structured Output으로 {"choice":"A"} 형태 응답 강제.
    /// 독립적 HTTP 요청 (MachineSpirit LLMClient와 별도 — _isRequesting 미공유).
    /// </summary>
    public static class LLMJudge
    {
        /// <summary>
        /// ★ LLM Judge 신뢰도 결과. JudgeWithConfidence에서 반환.
        /// 예: "A:0.7,B:0.3" → Ratios=[0.7, 0.3], PreferredIndex=0, IsValid=true
        /// </summary>
        public struct JudgeConfidence
        {
            /// <summary>각 후보의 신뢰도 비율 (합계 ≈ 1.0)</summary>
            public float[] Ratios;
            /// <summary>최대 비율 후보 인덱스 (argmax)</summary>
            public int PreferredIndex;
            /// <summary>파싱 성공 여부 (false면 PreferredIndex로 이진 선택 폴백)</summary>
            public bool IsValid;
            /// <summary>전술 내레이션 (1문장, 이 유닛이 왜 이 행동을 하는지)</summary>
            public string Narration;
        }

        private static bool _isJudging;

        /// <summary>Judge 요청 진행 중 여부</summary>
        public static bool IsJudging => _isJudging;

        /// <summary>마지막 Judge 호출의 소요 시간 (ms). 디버그/성능 모니터링용.</summary>
        public static long LastJudgeTimeMs { get; private set; }

        // ═══════════════════════════════════════════════════════════
        // 재사용 버퍼 (GC 방지)
        // ═══════════════════════════════════════════════════════════
        private static readonly StringBuilder _sbSystem = new StringBuilder(256);
        private static readonly StringBuilder _sbUser = new StringBuilder(1024);

        // 선택지 라벨 (A, B, C, ...)
        private static readonly char[] ChoiceLabels = { 'A', 'B', 'C', 'D', 'E' };

        // ★ v3.105.0: 후보 순서 랜덤화 (primacy bias 진단)
        // shuffleMap[shuffledPos] = originalCandidateIndex — LLM이 보는 shuffled 순서 → 호출자의 원본 인덱스 역매핑
        private static readonly int[] _shuffleMap = new int[5];  // ChoiceLabels.Length와 동일
        private static readonly System.Random _shuffleRng = new System.Random();

        /// <summary>
        /// ★ v3.105.0: Fisher-Yates 셔플로 후보 순서 랜덤화.
        /// LLM primacy bias(첫 후보 선호) 진단용 — 원 순서와 상관없이 A/B 위치를 무작위로 섞음.
        /// _shuffleMap에 매핑 저장: shuffledList[i] = originalList[_shuffleMap[i]]
        /// </summary>
        /// <returns>shuffled 후보 리스트 (새 List, 원본 불변)</returns>
        private static List<CandidatePlan> ShuffleCandidates(List<CandidatePlan> original)
        {
            int count = original.Count;
            if (count > _shuffleMap.Length) count = _shuffleMap.Length;

            for (int i = 0; i < count; i++) _shuffleMap[i] = i;

            // 1개 이하면 셔플 무의미
            if (count <= 1) return original;

            // Fisher-Yates
            for (int i = count - 1; i > 0; i--)
            {
                int j = _shuffleRng.Next(i + 1);
                int tmp = _shuffleMap[i];
                _shuffleMap[i] = _shuffleMap[j];
                _shuffleMap[j] = tmp;
            }

            var shuffled = new List<CandidatePlan>(count);
            for (int i = 0; i < count; i++)
                shuffled.Add(original[_shuffleMap[i]]);

            // 진단 로그 — 매핑 상태 기록 (post-hoc 분석용)
            if (Main.IsDebugEnabled)
            {
                var sb = new StringBuilder(32);
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(ChoiceLabels[i]).Append("=orig").Append(_shuffleMap[i]);
                }
                Log.Planning.Debug($"[LLMJudge] Shuffle map: {sb}");
            }

            return shuffled;
        }

        // ═══════════════════════════════════════════════════════════
        // 시스템 메시지 캐시 (역할별)
        // ═══════════════════════════════════════════════════════════
        private static string _cachedSystemRole;
        private static string _cachedSystemMsg;

        /// <summary>Judge 타임아웃 (초). 응답이 ~5 토큰이므로 매우 빠름.</summary>
        private const int JUDGE_TIMEOUT_SECONDS = 30; // 첫 모델 로드 시 시간 필요

        /// <summary>
        /// 진행 상태 초기화 (전투 종료 시 등).
        /// </summary>
        public static void Reset()
        {
            _isJudging = false;
        }

        // ═══════════════════════════════════════════════════════════
        // Public API
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// LLM Judge 코루틴 — 후보 플랜 중 최선을 선택.
        /// </summary>
        /// <param name="candidates">후보 플랜 리스트 (2~5개)</param>
        /// <param name="situation">현재 전투 상황</param>
        /// <param name="roleName">유닛 역할 이름 (DPS, Tank 등)</param>
        /// <param name="onResult">선택된 후보 인덱스 콜백 (0-based). 실패 시 0.</param>
        public static IEnumerator Judge(
            List<CandidatePlan> candidates,
            Situation situation,
            string roleName,
            Action<int> onResult)
        {
            if (_isJudging)
            {
                Log.Planning.Info("[LLMJudge] Already judging — fallback to index 0");
                onResult?.Invoke(0);
                yield break;
            }

            if (candidates == null || candidates.Count == 0)
            {
                onResult?.Invoke(0);
                yield break;
            }

            // 후보가 1개면 Judge 불필요
            if (candidates.Count == 1)
            {
                onResult?.Invoke(0);
                yield break;
            }

            _isJudging = true;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                // ★ v3.105.0: primacy bias 진단 — 후보 순서 랜덤화
                var shuffledCandidates = ShuffleCandidates(candidates);

                // 1. 메시지 구성
                string systemMsg, userMsg;
                try
                {
                    systemMsg = BuildSystemMessage(roleName, candidates.Count);
                    userMsg = BuildUserMessage(shuffledCandidates, situation);
                }
                catch (Exception msgEx)
                {
                    Log.Planning.Warn($"[LLMJudge] Message build failed: {msgEx.Message} — fallback to index 0");
                    _isJudging = false;
                    onResult?.Invoke(0);
                    yield break;
                }

                // 2. 요청 구성 (LLMHttpClient.BuildChatRequest 위임)
                string model = LLMHttpClient.ResolveModel();
                int candidateCount = System.Math.Min(candidates.Count, ChoiceLabels.Length);
                var requestBody = LLMHttpClient.BuildChatRequest(
                    model: model,
                    systemMsg: systemMsg,
                    userMsg: userMsg,
                    numPredict: 50,    // thinking 토큰 소진 방지 여유
                    temperature: 0f,
                    think: false,      // ★ Gemma4/Qwen3 thinking 모드 비활성화 — Judge는 즉답만 필요
                    keepAlive: -1,
                    // {"choice":"A"} 강제. ParseResponse 의 plain-text 폴백은 그대로 둔다.
                    format: LLMSchemas.JudgeChoice(candidateCount, ChoiceLabels));

                // 3. baseUrl + 로그
                string baseUrl = Main.Settings?.MachineSpirit?.OllamaUrl;
                if (string.IsNullOrEmpty(baseUrl)) baseUrl = "http://localhost:11434";
                Log.Planning.Debug($"[LLMJudge] → {LLMHttpClient.NormalizeBaseUrl(baseUrl)}/api/chat, model={model}, candidates={candidateCount}");

                // 4. HTTP 요청 (LLMHttpClient.PostChatAsync 위임)
                LLMHttpClient.Response response = default(LLMHttpClient.Response);
                yield return LLMHttpClient.PostChatAsync(
                    baseUrl, requestBody, JUDGE_TIMEOUT_SECONDS,
                    r => response = r);

                // 5. 응답 파싱
                int selectedIndex = 0;
                if (response.Success)
                {
                    LLMDiagnostics.RecordCombatSuccess();
                    string raw = response.RawJson ?? "";
                    Log.Planning.Debug($"[LLMJudge] Raw response ({raw.Length} chars): {Truncate(raw, 300)}");
                    int shuffledIndex = ParseResponse(raw, candidateCount);
                    // ★ v3.105.0: shuffled idx → 원본 idx 역매핑
                    selectedIndex = (shuffledIndex >= 0 && shuffledIndex < candidateCount) ? _shuffleMap[shuffledIndex] : 0;
                    stopwatch.Stop();
                    LastJudgeTimeMs = stopwatch.ElapsedMilliseconds;
                    string strategyLabel = candidates[selectedIndex].Strategy != null
                        ? candidates[selectedIndex].Strategy.Sequence.ToString()
                        : candidates[selectedIndex].Plan?.Priority.ToString() ?? "Unknown";
                    Log.Planning.Info($"[LLMJudge] Selected: {ChoiceLabels[selectedIndex]} " +
                        $"({strategyLabel}) [promptPos={ChoiceLabels[shuffledIndex]}] in {LastJudgeTimeMs}ms");
                }
                else
                {
                    stopwatch.Stop();
                    LastJudgeTimeMs = stopwatch.ElapsedMilliseconds;
                    string errorText = response.WasTimeout
                        ? "Judge timeout exceeded"
                        : $"HTTP {response.HttpStatusCode}: {response.ErrorMessage}";
                    Log.Planning.Info($"[LLMJudge] Failed: {errorText} — fallback to index 0 ({LastJudgeTimeMs}ms)");
                    // 실패를 사용자 표시 가능한 상태로 기록 — 전투 LLM 은 휴리스틱으로 조용히 폴백하므로
                    // 기록하지 않으면 "LLM 이 켜져 있는데 실제로는 안 쓰이는" 상태를 알 방법이 없다.
                    LLMDiagnostics.RecordCombatFailure("LLMJudge", response.ErrorMessage,
                        response.HttpStatusCode, response.WasTimeout, baseUrl, model);
                }

                onResult?.Invoke(selectedIndex);
            }
            finally
            {
                _isJudging = false;
                if (stopwatch.IsRunning) stopwatch.Stop();
            }
        }

        // ═══════════════════════════════════════════════════════════
        // ★ Confidence-based Judge (Fuzzy Blending)
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// ★ LLM Judge 코루틴 (신뢰도 분포 버전) — "A:0.7,B:0.3" 형태 응답.
        /// 파싱 실패 시 기존 이진 선택으로 폴백.
        /// </summary>
        public static IEnumerator JudgeWithConfidence(
            List<CandidatePlan> candidates,
            Situation situation,
            string roleName,
            Action<JudgeConfidence> onResult)
        {
            if (_isJudging)
            {
                Log.Planning.Info("[LLMJudge] Already judging — fallback confidence");
                onResult?.Invoke(new JudgeConfidence { PreferredIndex = 0, IsValid = false });
                yield break;
            }

            if (candidates == null || candidates.Count == 0)
            {
                onResult?.Invoke(new JudgeConfidence { PreferredIndex = 0, IsValid = false });
                yield break;
            }

            if (candidates.Count == 1)
            {
                onResult?.Invoke(new JudgeConfidence
                {
                    Ratios = new[] { 1f },
                    PreferredIndex = 0,
                    IsValid = true
                });
                yield break;
            }

            _isJudging = true;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                // ★ v3.105.0: primacy bias 진단 — 후보 순서 랜덤화
                var shuffledCandidates = ShuffleCandidates(candidates);

                string systemMsg, userMsg;
                try
                {
                    systemMsg = BuildSystemMessageConfidence(roleName, candidates.Count);
                    userMsg = BuildUserMessage(shuffledCandidates, situation);
                }
                catch (Exception msgEx)
                {
                    Log.Planning.Warn($"[LLMJudge] Confidence message build failed: {msgEx.Message}");
                    _isJudging = false;
                    onResult?.Invoke(new JudgeConfidence { PreferredIndex = 0, IsValid = false });
                    yield break;
                }

                // 2. 요청 구성 (LLMHttpClient.BuildChatRequest 위임)
                string model = LLMHttpClient.ResolveModel();
                int candidateCount = System.Math.Min(candidates.Count, ChoiceLabels.Length);
                var requestBody = LLMHttpClient.BuildChatRequest(
                    model: model,
                    systemMsg: systemMsg,
                    userMsg: userMsg,
                    numPredict: 100,  // confidence + narration (~50 토큰 추가)
                    temperature: 0f,
                    think: false,
                    keepAlive: -1,
                    // {"ratios":[...],"narration":"..."} 강제.
                    // ParseConfidenceResponse 는 이 JSON 과 기존 "A:0.7,B:0.3" 텍스트를 모두 처리한다.
                    format: LLMSchemas.JudgeConfidence(candidateCount));

                // 3. baseUrl + 로그
                string baseUrl = Main.Settings?.MachineSpirit?.OllamaUrl;
                if (string.IsNullOrEmpty(baseUrl)) baseUrl = "http://localhost:11434";
                Log.Planning.Debug($"[LLMJudge] Confidence → {LLMHttpClient.NormalizeBaseUrl(baseUrl)}/api/chat, model={model}, candidates={candidateCount}");

                // 4. HTTP 요청 (LLMHttpClient.PostChatAsync 위임)
                LLMHttpClient.Response response = default(LLMHttpClient.Response);
                yield return LLMHttpClient.PostChatAsync(
                    baseUrl, requestBody, JUDGE_TIMEOUT_SECONDS,
                    r => response = r);

                // 5. 응답 파싱
                JudgeConfidence confidence;
                if (response.Success)
                {
                    string raw = response.RawJson ?? "";
                    Log.Planning.Debug($"[LLMJudge] Confidence raw ({raw.Length} chars): {Truncate(raw, 300)}");
                    confidence = ParseConfidenceResponse(raw, candidateCount);
                    stopwatch.Stop();
                    LastJudgeTimeMs = stopwatch.ElapsedMilliseconds;

                    // ★ v3.105.0: Ratios + PreferredIndex를 원본 인덱스로 역매핑
                    // (LLM이 prompt[A]로 본 것 = candidates[_shuffleMap[0]])
                    // 진단용으로 LLM이 선호한 prompt position도 함께 로깅
                    int preferredPromptPos = confidence.PreferredIndex;
                    if (confidence.IsValid && confidence.Ratios != null)
                    {
                        int len = confidence.Ratios.Length;
                        if (len > candidateCount) len = candidateCount;
                        var remappedRatios = new float[len];
                        for (int i = 0; i < len; i++)
                        {
                            int origIdx = _shuffleMap[i];
                            if (origIdx >= 0 && origIdx < len) remappedRatios[origIdx] = confidence.Ratios[i];
                        }
                        confidence.Ratios = remappedRatios;
                        if (preferredPromptPos >= 0 && preferredPromptPos < candidateCount)
                            confidence.PreferredIndex = _shuffleMap[preferredPromptPos];
                    }

                    if (confidence.IsValid)
                    {
                        var ratioStr = new StringBuilder(32);
                        for (int i = 0; i < confidence.Ratios.Length; i++)
                        {
                            if (i > 0) ratioStr.Append(',');
                            ratioStr.Append(ChoiceLabels[i]).Append(':').Append(confidence.Ratios[i].ToString("F2"));
                        }
                        // ★ v3.105.0: promptPos로 LLM 관점의 primacy 선택 기록 (post-hoc 편향 분석용)
                        Log.Planning.Info($"[LLMJudge] Confidence: [{ratioStr}] preferred={ChoiceLabels[confidence.PreferredIndex]} [promptPos={ChoiceLabels[preferredPromptPos]}] ({LastJudgeTimeMs}ms)");
                        if (!string.IsNullOrEmpty(confidence.Narration))
                            Log.Planning.Info($"[LLMJudge] Narration: {confidence.Narration}");
                    }
                    else
                    {
                        Log.Planning.Info($"[LLMJudge] Confidence parse failed, preferred={ChoiceLabels[confidence.PreferredIndex]} ({LastJudgeTimeMs}ms)");
                    }
                }
                else
                {
                    stopwatch.Stop();
                    LastJudgeTimeMs = stopwatch.ElapsedMilliseconds;
                    confidence = new JudgeConfidence { PreferredIndex = 0, IsValid = false };
                    string errorText = response.WasTimeout
                        ? "Judge confidence timeout exceeded"
                        : $"HTTP {response.HttpStatusCode}: {response.ErrorMessage}";
                    Log.Planning.Info($"[LLMJudge] Confidence failed: {errorText} ({LastJudgeTimeMs}ms)");
                }

                onResult?.Invoke(confidence);
            }
            finally
            {
                _isJudging = false;
                if (stopwatch.IsRunning) stopwatch.Stop();
            }
        }

        // ═══════════════════════════════════════════════════════════
        // 메시지 빌드
        // ═══════════════════════════════════════════════════════════

        /// <summary>시스템 메시지 — 역할+후보수별 캐싱</summary>
        private static int _cachedCandidateCount;

        private static string BuildSystemMessage(string roleName, int candidateCount)
        {
            // 역할 + 후보 수가 같으면 캐시 재사용
            if (_cachedSystemMsg != null && _cachedSystemRole == roleName && _cachedCandidateCount == candidateCount)
                return _cachedSystemMsg;

            // ★ v3.78.0: 후보 수에 맞는 동적 선택지 문자열 생성
            int count = System.Math.Min(candidateCount, ChoiceLabels.Length);
            string choiceStr;
            if (count <= 1)
                choiceStr = "A";
            else if (count == 2)
                choiceStr = "A or B";
            else
            {
                var sb = new StringBuilder(count * 3);
                for (int i = 0; i < count - 1; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(ChoiceLabels[i]);
                }
                sb.Append(", or ").Append(ChoiceLabels[count - 1]);
                choiceStr = sb.ToString();
            }

            _sbSystem.Clear();
            _sbSystem.Append("You are a tactical combat advisor for a ").Append(roleName).Append(" unit.\n");
            _sbSystem.Append("Given the battlefield and candidate action plans, choose the single best plan.\n");
            _sbSystem.Append("Each plan represents a distinct tactical approach (archetype). ");
            _sbSystem.Append("Evaluate: threat elimination, ally survival, damage efficiency, positioning.\n");
            // ★ v3.100.0: Rule reminders — 무효 플랜 선택 편향 감소
            _sbSystem.Append("Rules: Standard attacks and most abilities are once-per-turn. Actions cost AP/MP shown in [brackets]. ");
            _sbSystem.Append("Prefer plans with valid, unique action sequences — reject plans that list the same attack twice unless marked bonus.\n");
            // 출력은 format 스키마로 강제되지만, Ollama 문서는 프롬프트에도 JSON 을 명시하라고 권한다
            // (모델이 스키마를 인지하지 못한 채 산문을 시작하면 제약 하에서 어색한 토큰이 나온다).
            _sbSystem.Append("Return as JSON: {\"choice\":\"<").Append(choiceStr).Append(">\"}. Nothing else.");

            _cachedSystemRole = roleName;
            _cachedCandidateCount = candidateCount;
            _cachedSystemMsg = _sbSystem.ToString();
            return _cachedSystemMsg;
        }

        /// <summary>유저 메시지 — 전장 요약 + 후보 플랜</summary>
        private static string BuildUserMessage(List<CandidatePlan> candidates, Situation situation)
        {
            _sbUser.Clear();

            // 전장 요약
            _sbUser.Append(BattlefieldSummarizer.Summarize(situation));
            _sbUser.Append("\nCandidate Plans:\n");

            // 각 후보 (A, B, C...)
            int count = System.Math.Min(candidates.Count, ChoiceLabels.Length);
            for (int i = 0; i < count; i++)
            {
                _sbUser.Append(ChoiceLabels[i]).Append(". ");
                _sbUser.Append(candidates[i].Summary ?? "(no summary)");
                // 유틸리티 점수 추가 — LLM에게 수치적 참고치 제공
                _sbUser.Append(" [score:").Append(candidates[i].UtilityScore.ToString("F0")).Append(']');
                _sbUser.Append('\n');
            }

            return _sbUser.ToString();
        }

        // ═══════════════════════════════════════════════════════════
        // 응답 파싱
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// Ollama Structured Output 응답 파싱.
        /// 응답 형태: {"message":{"content":"{\"choice\":\"A\"}"}} (Ollama /api/chat)
        /// format 사용 시 content 안에 JSON 문자열이 들어옴.
        /// </summary>
        private static int ParseResponse(string rawResponse, int candidateCount)
        {
            try
            {
                // Ollama /api/chat 응답: {"message":{"content":"..."}, ...}
                var outerJson = JObject.Parse(rawResponse);
                string content = outerJson["message"]?["content"]?.ToString();

                if (string.IsNullOrEmpty(content))
                {
                    Log.Planning.Debug("[LLMJudge] Empty content in response");
                    return 0;
                }

                // content 파싱: JSON {"choice":"A"} 또는 plain text "A" 모두 처리
                string choice = null;
                content = content.Trim();

                if (content.StartsWith("{"))
                {
                    // JSON 형태: {"choice":"A"}
                    try
                    {
                        var innerJson = JObject.Parse(content);
                        choice = innerJson["choice"]?.ToString();
                    }
                    catch
                    {
                        // JSON 파싱 실패 → 아래 plain text 처리로 폴백
                    }
                }

                // JSON 파싱 실패 또는 plain text 응답: "A", "B", "C" 직접 추출
                if (string.IsNullOrEmpty(choice))
                {
                    // content에서 독립 A/B/C 문자 찾기 (단어 내부 매치 방지)
                    for (int i = 0; i < content.Length; i++)
                    {
                        char c = char.ToUpperInvariant(content[i]);
                        if (c >= 'A' && c < 'A' + candidateCount)
                        {
                            bool prevIsLetter = i > 0 && char.IsLetter(content[i - 1]);
                            bool nextIsLetter = i + 1 < content.Length && char.IsLetter(content[i + 1]);
                            if (prevIsLetter || nextIsLetter) continue;

                            choice = c.ToString();
                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(choice))
                {
                    Log.Planning.Debug($"[LLMJudge] No valid choice in content: {Truncate(content, 50)}");
                    return 0;
                }

                // "A" → 0, "B" → 1, "C" → 2
                int index = char.ToUpperInvariant(choice[0]) - 'A';

                if (index < 0 || index >= candidateCount)
                {
                    Log.Planning.Debug($"[LLMJudge] Choice '{choice}' out of range (0-{candidateCount - 1})");
                    return 0;
                }

                return index;
            }
            catch (Exception ex)
            {
                Log.Planning.Error(ex, $"[LLMJudge] Parse error, raw={Truncate(rawResponse, 200)}");
                return 0;
            }
        }

        // ═══════════════════════════════════════════════════════════
        // Confidence 메시지 빌드 + 파싱
        // ═══════════════════════════════════════════════════════════

        /// <summary>Confidence 시스템 메시지 캐시</summary>
        private static string _cachedConfidenceRole;
        private static int _cachedConfidenceCount;
        private static string _cachedConfidenceMsg;

        /// <summary>신뢰도 분포 출력용 시스템 메시지. "A:0.7,B:0.3" 형식 요청.</summary>
        private static string BuildSystemMessageConfidence(string roleName, int candidateCount)
        {
            if (_cachedConfidenceMsg != null && _cachedConfidenceRole == roleName && _cachedConfidenceCount == candidateCount)
                return _cachedConfidenceMsg;

            int count = System.Math.Min(candidateCount, ChoiceLabels.Length);

            // 라벨 나열 ("A, B, C") — ratios 배열 순서를 명시하기 위한 것
            var labelSb = new StringBuilder(count * 3);
            // 예시 비율 ("0.7,0.3" / "0.7,0.3,0.0")
            var exSb = new StringBuilder(count * 4);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) { labelSb.Append(", "); exSb.Append(','); }
                labelSb.Append(ChoiceLabels[i]);
                if (i == 0) exSb.Append("0.7");
                else if (i == 1) exSb.Append("0.3");
                else exSb.Append("0.0");
            }
            string labelList = labelSb.ToString();
            string exampleRatios = exSb.ToString();

            _sbSystem.Clear();
            _sbSystem.Append("You are a tactical combat advisor for a ").Append(roleName).Append(" unit.\n");
            _sbSystem.Append("Given the battlefield and candidate action plans, rate each plan's confidence.\n");
            _sbSystem.Append("Evaluate: threat elimination, ally survival, damage efficiency, positioning.\n");
            // format 스키마로 {"ratios":[...],"narration":"..."} 를 강제하되, 프롬프트에도 명시한다.
            // ratios 는 후보 순서(A,B,C...)와 같은 순서로, 합이 1.0.
            _sbSystem.Append("Return as JSON: {\"ratios\":[<one number per plan, in order ")
                     .Append(labelList).Append(", summing to 1.0>],")
                     .Append("\"narration\":\"<1 sentence: what this unit will do and why>\"}\n");
            _sbSystem.Append("Example: {\"ratios\":[").Append(exampleRatios)
                     .Append("],\"narration\":\"Buff and strike the weakened Psyker to eliminate the biggest threat.\"}");

            _cachedConfidenceRole = roleName;
            _cachedConfidenceCount = candidateCount;
            _cachedConfidenceMsg = _sbSystem.ToString();
            return _cachedConfidenceMsg;
        }

        /// <summary>
        /// 신뢰도 분포 응답 파싱.
        /// 지원 형식:
        /// 1. "A:0.7,B:0.3"
        /// 2. "A:0.7 B:0.3" (공백 구분)
        /// 3. "A: 0.7, B: 0.3" (공백 포함)
        /// 4. 단일 문자 "A" → [1.0, 0.0] (이진 폴백)
        /// </summary>
        /// <summary>
        /// Structured Output 형식 파싱 — {"ratios":[0.7,0.3],"narration":"..."}.
        /// 비율은 합이 1이 되도록 정규화한다(스키마는 값 범위를 강제하지 못함).
        /// 파싱 불가 시 IsValid=false 를 반환해 호출자가 텍스트 경로로 폴백하게 한다.
        /// </summary>
        private static JudgeConfidence TryParseConfidenceJson(string content, int candidateCount)
        {
            var invalid = new JudgeConfidence { PreferredIndex = 0, IsValid = false };

            try
            {
                var json = JObject.Parse(content);
                var arr = json["ratios"] as JArray;
                if (arr == null || arr.Count == 0) return invalid;

                var ratios = new float[candidateCount];
                float sum = 0f;
                int n = System.Math.Min(candidateCount, arr.Count);
                for (int i = 0; i < n; i++)
                {
                    float v = arr[i].Type == JTokenType.Float || arr[i].Type == JTokenType.Integer
                        ? (float)arr[i]
                        : 0f;
                    if (v < 0f) v = 0f;
                    ratios[i] = v;
                    sum += v;
                }

                if (sum <= 0f) return invalid;

                int best = 0;
                for (int i = 0; i < candidateCount; i++)
                {
                    ratios[i] /= sum;
                    if (ratios[i] > ratios[best]) best = i;
                }

                string narration = json["narration"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(narration)) narration = null;
                else if (narration.Length > 200) narration = narration.Substring(0, 200);

                return new JudgeConfidence
                {
                    Ratios = ratios,
                    PreferredIndex = best,
                    IsValid = true,
                    Narration = narration
                };
            }
            catch (Exception ex)
            {
                Log.Planning.Debug($"[LLMJudge] Structured confidence parse failed, falling back to text: {ex.Message}");
                return invalid;
            }
        }

        private static JudgeConfidence ParseConfidenceResponse(string rawResponse, int candidateCount)
        {
            var fallback = new JudgeConfidence { PreferredIndex = 0, IsValid = false };

            try
            {
                // Ollama 래퍼에서 content 추출
                var outerJson = JObject.Parse(rawResponse);
                string content = outerJson["message"]?["content"]?.ToString();

                if (string.IsNullOrEmpty(content))
                    return fallback;

                content = content.Trim();

                // Structured Output 경로: {"ratios":[0.7,0.3],"narration":"..."}
                // 실패하면 아래 텍스트 파싱으로 폴백 (구버전 Ollama·미지원 모델).
                if (content.StartsWith("{"))
                {
                    var structured = TryParseConfidenceJson(content, candidateCount);
                    if (structured.IsValid) return structured;
                }

                // 줄 분리: 1줄째 = confidence, 나머지 = narration
                string confidenceLine = content;
                string narrationText = null;
                int newlineIdx = content.IndexOf('\n');
                if (newlineIdx >= 0)
                {
                    confidenceLine = content.Substring(0, newlineIdx).Trim();
                    narrationText = content.Substring(newlineIdx + 1).Trim();
                    // 빈 narration 필터
                    if (string.IsNullOrEmpty(narrationText)) narrationText = null;
                    // 과도하게 긴 narration 방지
                    if (narrationText != null && narrationText.Length > 200)
                        narrationText = narrationText.Substring(0, 200);
                }

                // "A:0.7,B:0.3" 또는 "A: 0.7, B: 0.3" 패턴 파싱 (confidenceLine에서)
                float[] ratios = new float[candidateCount];
                bool anyFound = false;

                for (int i = 0; i < candidateCount && i < ChoiceLabels.Length; i++)
                {
                    char label = ChoiceLabels[i];
                    // 패턴: "A:0.7" or "A: 0.7" — 대소문자 무관
                    int pos = -1;
                    for (int j = 0; j < confidenceLine.Length; j++)
                    {
                        if (char.ToUpperInvariant(confidenceLine[j]) == label)
                        {
                            int k = j + 1;
                            while (k < confidenceLine.Length && confidenceLine[k] == ' ') k++;
                            if (k < confidenceLine.Length && (confidenceLine[k] == ':' || confidenceLine[k] == '='))
                            {
                                pos = k + 1;
                                break;
                            }
                        }
                    }

                    if (pos >= 0)
                    {
                        while (pos < confidenceLine.Length && confidenceLine[pos] == ' ') pos++;
                        int numStart = pos;
                        while (pos < confidenceLine.Length && (char.IsDigit(confidenceLine[pos]) || confidenceLine[pos] == '.'))
                            pos++;

                        if (pos > numStart)
                        {
                            string numStr = confidenceLine.Substring(numStart, pos - numStart);
                            if (float.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
                            {
                                ratios[i] = val < 0f ? 0f : (val > 1f ? 1f : val);
                                anyFound = true;
                            }
                        }
                    }
                }

                // "A:0.7,B:0.3" 형태 파싱 성공
                if (anyFound)
                {
                    // 합계 정규화
                    float sum = 0f;
                    for (int i = 0; i < ratios.Length; i++) sum += ratios[i];

                    if (sum > 0.01f)
                    {
                        for (int i = 0; i < ratios.Length; i++) ratios[i] /= sum;
                    }
                    else
                    {
                        // 모두 0 → 균등 분배
                        float equal = 1f / candidateCount;
                        for (int i = 0; i < ratios.Length; i++) ratios[i] = equal;
                    }

                    // argmax
                    int best = 0;
                    for (int i = 1; i < ratios.Length; i++)
                    {
                        if (ratios[i] > ratios[best]) best = i;
                    }

                    return new JudgeConfidence { Ratios = ratios, PreferredIndex = best, IsValid = true, Narration = narrationText };
                }

                // 폴백: 단일 문자 ("A", "B") → 이진 변환
                // 단어 내부의 문자 매치 방지 (예: "Analyzing"의 'A')
                for (int i = 0; i < content.Length; i++)
                {
                    char c = char.ToUpperInvariant(content[i]);
                    if (c >= 'A' && c < 'A' + candidateCount)
                    {
                        // 독립 문자인지 확인: 앞뒤가 알파벳이면 단어 내부 → 스킵
                        bool prevIsLetter = i > 0 && char.IsLetter(content[i - 1]);
                        bool nextIsLetter = i + 1 < content.Length && char.IsLetter(content[i + 1]);
                        if (prevIsLetter || nextIsLetter) continue;

                        int idx = c - 'A';
                        ratios = new float[candidateCount];
                        ratios[idx] = 1f;
                        return new JudgeConfidence
                        {
                            Ratios = ratios,
                            PreferredIndex = idx,
                            IsValid = true,
                            Narration = narrationText
                        };
                    }
                }

                return fallback;
            }
            catch (Exception ex)
            {
                Log.Planning.Error(ex, $"[LLMJudge] Confidence parse error");
                return fallback;
            }
        }

        // ═══════════════════════════════════════════════════════════
        // 헬퍼 (caller-specific only)
        // ═══════════════════════════════════════════════════════════
        // ResolveModel / GetOllamaBaseUrl → LLMHttpClient 통합 (v3.114.0 Phase F.2)

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return "(null)";
            return s.Length <= maxLen ? s : s.Substring(0, maxLen) + "...";
        }
    }
}
