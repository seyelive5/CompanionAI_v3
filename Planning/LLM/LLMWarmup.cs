// Planning/LLM/LLMWarmup.cs
// ★ v3.98.0: Ollama 모델 사전 로딩.
// 게임 실행 후 LLM 전투 AI가 켜져 있으면 백그라운드로 모델을 미리 메모리에 올림.
// keep_alive=-1이 모든 요청에 이미 설정되어 있어 한 번 올리면 유지됨.
// ★ v3.114.0 (Phase F.2): UnityWebRequest/HttpWebRequest → LLMHttpClient 마이그레이션.
using System;
using System.Collections;
using System.Collections.Generic;
using CompanionAI_v3.Logging;
using UnityEngine;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// Ollama 모델 백그라운드 warmup.
    ///
    /// 기존 문제: 첫 전투 첫 유닛 턴에 모델 로드 → 수초~수십초 정지 체감.
    /// 해결: 게임 시작/세팅 활성 시 더미 요청 1회 보내 메모리에 올려둠.
    ///
    /// 호출 지점: MachineSpirit.Update() 매 프레임 경량 체크
    /// 스레드: LLMHttpClient.PostChatAsync 기반 비동기 — UI 블로킹 없음
    /// </summary>
    public static class LLMWarmup
    {
        private static readonly HashSet<string> _warmedModels = new HashSet<string>();
        // 예열 말고 대화 요청으로 올라간 모델 — 끝낼 때 함께 내린다
        private static readonly HashSet<string> _loadedByChat = new HashSet<string>();
        private static bool _isWarming;
        private const int WARMUP_TIMEOUT_SECONDS = 120; // 큰 모델도 로드 가능

        // 재시도 백오프 — 서버가 꺼져 있으면 연결 거부가 ~1.2초 만에 돌아오고 실패 시 warmed 등록을
        // 하지 않으므로, 백오프가 없으면 매 프레임 체크가 사실상 1.2초 주기 무한 재시도가 된다
        // (실측: 6.5분 동안 "Preloading" 로그 324줄 — 진단 로그가 묻힘).
        private static float _nextAttemptTime;
        private static int _consecutiveFailures;
        private static readonly float[] BackoffSeconds = { 5f, 15f, 30f, 60f };

        public static bool IsWarming => _isWarming;

        public static bool IsWarmed(string modelId)
        {
            return !string.IsNullOrEmpty(modelId) && _warmedModels.Contains(modelId);
        }

        /// <summary>모델이 재로드되어야 할 때 호출 (설정 변경 등).</summary>
        public static void InvalidateModel(string modelId)
        {
            if (!string.IsNullOrEmpty(modelId))
                _warmedModels.Remove(modelId);
        }

        /// <summary>대화 요청이 모델을 메모리에 올렸음을 기록 (keep_alive=-1 이라 직접 내려야 한다).</summary>
        public static void MarkLoadedByChat(string modelId)
        {
            if (!string.IsNullOrEmpty(modelId)) _loadedByChat.Add(modelId);
        }

        private static string _lastCheckedModel;

        /// <summary>
        /// 매 프레임 경량 체크 — warmup 필요 시 코루틴 시작.
        /// MachineSpirit.Update() 최상단에서 호출. O(1) property lookup + HashSet lookup.
        /// EnableLLMCombatAI가 켜져 있고 현재 모델이 warmed 상태 아니면 백그라운드 시작.
        /// </summary>
        public static void TryTickWarmup()
        {
            var settings = Main.Settings;
            if (settings == null || !settings.EnableLLMCombatAI) return;
            if (_isWarming) return;

            // 모델 결정 — 전투 LLM 과 동일 체인 (LLMHttpClient.ResolveModel 위임)
            string model = LLMHttpClient.ResolveModel();
            if (string.IsNullOrEmpty(model)) return;

            // 모델이 바뀌었으면 이전 것 무효화
            if (_lastCheckedModel != model && !string.IsNullOrEmpty(_lastCheckedModel))
                _warmedModels.Remove(_lastCheckedModel);
            _lastCheckedModel = model;

            if (_warmedModels.Contains(model)) return;

            // 백오프 대기 중이면 스킵 (실패 반복 시 5→15→30→60초로 간격 확대)
            if (Time.time < _nextAttemptTime) return;

            CompanionAI_v3.MachineSpirit.CoroutineRunner.Start(WarmupModel(settings.MachineSpirit?.OllamaUrl, model));
        }

        /// <summary>
        /// 모델 warmup 코루틴. 이미 warmed이거나 warming 중이면 즉시 종료.
        /// 더미 요청: "ready" 메시지 + num_predict=1 → 거의 비용 없음.
        /// ★ v3.114.0 (Phase F.2): LLMHttpClient.PostChatAsync 위임.
        /// </summary>
        public static IEnumerator WarmupModel(string baseUrl, string modelId)
        {
            if (_isWarming) yield break;
            if (string.IsNullOrEmpty(modelId)) yield break;
            if (_warmedModels.Contains(modelId)) yield break;

            _isWarming = true;
            try
            {
                // 첫 시도만 Info — 실패 반복 중에는 Debug 로 낮춰 로그 폭주를 막는다
                if (_consecutiveFailures == 0)
                    Log.Planning.Info($"[LLMWarmup] Preloading model '{modelId}'...");
                else
                    Log.Planning.Debug($"[LLMWarmup] Retrying preload of '{modelId}' (attempt {_consecutiveFailures + 1})");

                // Build request via LLMHttpClient.BuildChatRequest (Warmup pattern: user 메시지만, num_predict=1, keep_alive=-1)
                var body = LLMHttpClient.BuildChatRequest(
                    model: modelId,
                    systemMsg: null,
                    userMsg: "ready",
                    numPredict: 1,
                    temperature: 0f,
                    think: false,
                    keepAlive: -1);

                LLMHttpClient.Response response = default(LLMHttpClient.Response);
                yield return LLMHttpClient.PostChatAsync(
                    baseUrl, body, WARMUP_TIMEOUT_SECONDS,
                    r => response = r);

                if (response.Success)
                {
                    _warmedModels.Add(modelId);
                    _consecutiveFailures = 0;
                    _nextAttemptTime = 0f;
                    LLMDiagnostics.RecordCombatSuccess(LLMDiagnostics.WarmupSource);
                    Log.Planning.Info($"[LLMWarmup] Model '{modelId}' warmed in {response.ElapsedSeconds:F1}s");
                }
                else
                {
                    // 실패 시 _warmedModels 에 추가하지 않음 → 재시도하되, 백오프로 간격을 늘린다.
                    float backoff = BackoffSeconds[Math.Min(_consecutiveFailures, BackoffSeconds.Length - 1)];
                    _consecutiveFailures++;
                    _nextAttemptTime = Time.time + backoff;

                    // 첫 실패만 사용자에게 알린다 — 워밍업 실패 = 전투 LLM 사용 불가이므로
                    // 전투가 시작되기 전에 설정 화면 상태줄에서 미리 확인할 수 있다.
                    if (_consecutiveFailures == 1)
                    {
                        LLMDiagnostics.RecordCombatFailure(LLMDiagnostics.WarmupSource, response.ErrorMessage,
                            response.HttpStatusCode, response.WasTimeout, baseUrl, modelId);
                    }
                    else
                    {
                        Log.Planning.Debug($"[LLMWarmup] Warmup failed for '{modelId}': {response.ErrorMessage} " +
                            $"(HTTP {response.HttpStatusCode}) — retry in {backoff:F0}s");
                    }
                }
            }
            finally
            {
                _isWarming = false;
            }
        }

        /// <summary>
        /// ★ v3.112.3: 게임/모드 종료 시 Ollama 에 모델 VRAM 해제 요청.
        /// keep_alive=-1 로 영구 유지 중인 모델을 즉시 언로드.
        /// Sync HTTP — 셧다운 중 코루틴 불안정하므로 blocking 방식.
        /// 호출 경로: MachineSpirit.Shutdown() (UMM 토글) + Application.quitting (게임 종료).
        /// ★ v3.114.0 (Phase F.2): LLMHttpClient.PostGenerateSync 위임.
        /// </summary>
        public static void UnloadAllModels(string baseUrl)
        {
            var models = new HashSet<string>(_warmedModels);
            models.UnionWith(_loadedByChat);
            _warmedModels.Clear();  // 재진입 시 웜업 다시 트리거되도록
            _loadedByChat.Clear();
            if (models.Count == 0) return;

            // ★ v3.112.4 (C1): 총 셧다운 지연 budget cap.
            //   기존: 2000ms × N — Ollama 응답 없으면 사용자 체감 hang.
            //   현재: per-request 500ms + 누적 1500ms cap.
            //   keep_alive=0 payload 는 TCP send 에 실리면 충분 — 응답 대기 가치 낮음.
            const int PerRequestTimeoutMs = 500;
            const int TotalBudgetMs = 1500;
            var totalSw = System.Diagnostics.Stopwatch.StartNew();

            foreach (var model in models)
            {
                if (totalSw.ElapsedMilliseconds > TotalBudgetMs)
                {
                    Log.Planning.Debug($"[LLMWarmup] Unload budget ({TotalBudgetMs}ms) exceeded — skipping remaining models");
                    break;
                }

                var response = LLMHttpClient.PostGenerateSync(
                    baseUrl: baseUrl,
                    model: model,
                    keepAlive: 0,
                    timeoutMs: PerRequestTimeoutMs);

                if (response.Success)
                {
                    Log.Planning.Info($"[LLMWarmup] Unloaded model '{model}' (HTTP {response.HttpStatusCode}, {totalSw.ElapsedMilliseconds}ms)");
                }
                else
                {
                    Log.Planning.Debug($"[LLMWarmup] Unload failed for '{model}' ({totalSw.ElapsedMilliseconds}ms): {response.ErrorMessage}");
                    // budget 내에서 다음 모델 시도 — keep_alive=0 payload 는 TCP 송신만 되면 됨
                }
            }
        }
    }
}
