// MachineSpirit/MachineSpirit.cs
// 머신 스피릿의 중심 — 대화 기록, 발화 시점, 요청 전송, 요약.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using CompanionAI_v3.Planning.LLM;
using CompanionAI_v3.Settings;
using Newtonsoft.Json;
using UnityEngine;
using CompanionAI_v3.Logging;
using Kingmaker.EntitySystem.Persistence;

namespace CompanionAI_v3.MachineSpirit
{
    public static class MachineSpirit
    {
        private const int MAX_CHAT_HISTORY = 100;
        private const float AREA_TRANSITION_COOLDOWN = 30f;
        /// <summary>문맥 창 밖으로 밀려난 메시지가 이만큼 쌓이면 요약한다.</summary>
        private const int SUMMARY_BATCH = 10;

        // 채팅 영속화 토글 — false: 매 세션 새 대화(저장/로드 안 함). 세션 종속 플레이버라 fresh 가 기본.
        //   true 로 바꾸면 chat_history.json 에 저장/로드 (단 모델 JSON 래핑 오염이 재유입될 위험 있음).
        private static readonly bool PersistChatHistory = false;

        private static readonly List<ChatMessage> _chatHistory = new List<ChatMessage>();
        private static MachineSpiritConfig Config => Main.Settings?.MachineSpirit;
        private static float _lastAreaTransitionTime;
        private static bool _hasGreeted;

        // Shutdown 이중 호출 방어 — UMM OnToggle(false) + Application.quitting 양쪽 모두 발화 가능.
        private static bool _hasShutdown;

        // 설정에서 켜고 끄는 것을 Update 가 알아차리기 위한 직전 상태
        private static bool _wasActive;
        private static bool _seenInactive;

        // Ollama 모델 틀 점검
        private static bool _isTemplateChecking;       // 점검 중에는 자동 발화를 미룬다
        private static string _templateCheckedModel;

        // 혼잣말
        private static float _lastActivityTime;
        private static float _nextIdleTextTime;
        private static float _nextIdleVisionTime;
        private static bool _idleVisionPending;
        private static IdleFrequency _timerMode;

        // 주기적으로 살펴보는 게임 상태
        private static float _lastPollTime;
        private static readonly Dictionary<string, int> _knownLevels = new Dictionary<string, int>();
        private static bool? _wasInWarp;               // null = 불러온 직후라 아직 모름
        private static string _conversationGameId;     // 이 대화가 속한 회차

        private static readonly Dictionary<IdleFrequency, (float textInterval, float visionInterval)> IdleIntervals
            = new Dictionary<IdleFrequency, (float, float)>
        {
            { IdleFrequency.Off,    (float.MaxValue, float.MaxValue) },
            { IdleFrequency.Low,    (240f, 600f) },
            { IdleFrequency.Medium, (120f, 360f) },
            { IdleFrequency.High,   (60f,  180f) },
        };

        // 대화 요약. 위치는 지워진 메시지까지 센 누적 번호라, 앞쪽 기록이 잘려도 어긋나지 않는다.
        private static string _conversationSummary;
        private static bool _isSummarizing;
        private static int _summarizedUpTo;
        private static int _trimmedCount;

        /// <summary>대화를 새로 시작할 때마다 오른다 — 이전 대화를 위해 돌던 작업이 결과를 버리는 기준.</summary>
        private static int _conversationEpoch;

        /// <summary>사용자가 말했는데 아직 답을 요청하지 못했음 (다른 응답을 만드는 중이었음).</summary>
        private static bool _replyPending;

        public static bool IsActive =>
            Main.Enabled && Config != null && Config.Enabled && !string.IsNullOrEmpty(Config.ApiUrl);

        /// <summary>스스로 말을 꺼내도 되는지. 혼잣말 Off 는 모든 자동 발화를 끈다.</summary>
        private static bool MaySpeakUnprompted =>
            IsActive && Config.IdleMode != IdleFrequency.Off && IsReadyToSend && !_replyPending;

        private static bool IsReadyToSend =>
            !LLMClient.IsRequesting && !_idleVisionPending && !_isTemplateChecking;

        private static bool InCombat => Kingmaker.Game.Instance?.Player?.IsInCombat ?? false;

        private static void MarkActivity()
        {
            _lastActivityTime = Time.time;
            _timerMode = Config?.IdleMode ?? IdleFrequency.Off;
            var intervals = IdleIntervals[_timerMode];
            _nextIdleTextTime = Time.time + intervals.textInterval;
            _nextIdleVisionTime = Time.time + intervals.visionInterval;
        }

        public static void Initialize()
        {
            _hasShutdown = false;
            GameEventCollector.Subscribe();
            CoroutineRunner.EnsureInstance(); // OnGUI 렌더링을 위해 즉시 생성
            LoadChatHistory();
            _hasGreeted = false;
            _wasActive = false;
            _seenInactive = false;
            _templateCheckedModel = null;
            _lastPollTime = 0f;
            ForgetGameState();
            MarkActivity();
        }

        /// <summary>저장을 불러오는 중 — 이전 판의 사건과 관찰값을 버린다. 대화는 회차가 바뀔 때만 새로 시작한다.</summary>
        public static void OnSaveLoading()
        {
            GameEventCollector.ClearDialogueBuffer();
            GameEventCollector.ClearEvents();
            ForgetGameState();
        }

        private static void ForgetGameState()
        {
            EventCoalescer.Clear();
            _knownLevels.Clear();
            _wasInWarp = null;
        }

        /// <summary>
        /// Check current Ollama model's template and auto-fix if missing.
        /// 모델마다 한 번 — 켤 때와 모델이 바뀔 때.
        /// </summary>
        private static IEnumerator CheckAndApplyTemplateFix(string model)
        {
            _isTemplateChecking = true;
            _templateCheckedModel = model;
            try
            {
                // Small delay to let Ollama server be ready
                yield return new WaitForSeconds(2f);
                yield return OllamaSetup.CheckAndFixTemplate(model);

                string fixedModel = OllamaSetup.TakeTemplateFixedModel();
                bool stillSelected = Config != null && Config.Provider == ApiProvider.Ollama && Config.Model == model;
                if (fixedModel != null && stillSelected)
                {
                    Log.MachineSpirit.Debug($"[MachineSpirit] Switching to template-fixed model: {fixedModel}");
                    Config.Model = fixedModel;
                    _templateCheckedModel = fixedModel;
                }
            }
            finally
            {
                _isTemplateChecking = false;
            }
        }

        public static void Shutdown()
        {
            if (_hasShutdown)
            {
                Log.MachineSpirit.Debug("[MachineSpirit] Shutdown already executed — skipping");
                return;
            }
            _hasShutdown = true;

            SaveChatHistory();
            GameEventCollector.Unsubscribe();
            GameEventCollector.ClearDialogueBuffer();
            GameEventCollector.ClearEvents();
            ResetConversation();
            ChatWindow.ReleaseKeyboard();

            // Ollama 모델 VRAM 해제 (keep_alive=-1 로 영구 유지 중인 모델 언로드).
            try
            {
                LLMWarmup.UnloadAllModels(Config?.OllamaUrl);
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, $"[MachineSpirit] Ollama unload request failed");
            }
        }

        // ════════════════════════════════════════════════════════════
        // Chat History Persistence
        // ════════════════════════════════════════════════════════════

        private static string GetChatHistoryPath()
        {
            // Save next to the mod DLL in UMM folder
            string modDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
            return Path.Combine(modDir ?? ".", "chat_history.json");
        }

        [Serializable]
        private class SavedChat
        {
            public List<ChatMessage> Messages;
            public string Summary;
        }

        public static void SaveChatHistory()
        {
            if (!PersistChatHistory || _chatHistory.Count == 0) return;
            try
            {
                var data = new SavedChat
                {
                    Messages = new List<ChatMessage>(_chatHistory),
                    Summary = _conversationSummary
                };
                string json = JsonConvert.SerializeObject(data, Formatting.Indented);
                File.WriteAllText(GetChatHistoryPath(), json);
                Log.MachineSpirit.Debug($"[MachineSpirit] Chat saved: {_chatHistory.Count} messages");
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, $"[MachineSpirit] Save failed");
            }
        }

        public static void LoadChatHistory()
        {
            if (!PersistChatHistory) return;
            try
            {
                string path = GetChatHistoryPath();
                if (!File.Exists(path)) return;

                string json = File.ReadAllText(path);
                var data = JsonConvert.DeserializeObject<SavedChat>(json);
                if (data?.Messages != null && data.Messages.Count > 0)
                {
                    _chatHistory.Clear();
                    _chatHistory.AddRange(data.Messages);
                    _conversationSummary = data.Summary;
                    Log.MachineSpirit.Debug($"[MachineSpirit] Chat loaded: {_chatHistory.Count} messages");
                }
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, $"[MachineSpirit] Load failed");
            }
        }

        /// <summary>대화를 새로 시작한다: 진행 중인 요청을 끊고 기록과 요약을 비운다.</summary>
        private static void ResetConversation()
        {
            LLMClient.CancelActive();
            ChatWindow.SetThinking(false);
            _conversationEpoch++;
            _idleVisionPending = false;
            _replyPending = false;
            _diagnosticPending = false;
            _isSummarizing = false;

            _chatHistory.Clear();
            _conversationSummary = null;
            _summarizedUpTo = 0;
            _trimmedCount = 0;
        }

        /// <summary>말투나 답하는 모델이 바뀌면 이전 대화가 새 응답을 끌고 가므로 처음부터 다시 인사한다.</summary>
        private static void RestartConversation()
        {
            ResetConversation();
            ClearLastError();
            _hasGreeted = false;
            MarkActivity();
        }

        /// <summary>
        /// Handle model switch — reset state for clean transition.
        /// Called from UI when user selects a different model.
        /// </summary>
        public static void OnModelChanged(string newModel)
        {
            if (Config == null || Config.Model == newModel) return;
            Log.MachineSpirit.Debug($"[MachineSpirit] Model changed: {Config.Model} → {newModel}");
            Config.Model = newModel;
            RestartConversation();
        }

        /// <summary>Ollama 모델 설치가 끝남. 내려받는 동안 다른 서비스로 바꿨으면 그 서비스의 모델을 건드리지 않는다.</summary>
        public static void OnModelInstalled(string model)
        {
            if (Config?.Provider == ApiProvider.Ollama) OnModelChanged(model);
        }

        /// <summary>서비스 전환 — 이전 서비스로 보낸 요청의 답이 새 대화에 섞이지 않게 한다.</summary>
        public static void OnProviderChanged(ApiProvider provider)
        {
            if (Config == null) return;
            Log.MachineSpirit.Debug($"[MachineSpirit] Provider changed: {Config.Provider} → {provider}");
            Config.ApplyPreset(provider);
            DiagnosticStatus = null;
            RestartConversation();
        }

        /// <summary>Reset and re-greet when personality changes.</summary>
        public static void OnPersonalityChanged()
        {
            if (Config == null) return;
            Log.MachineSpirit.Debug($"[MachineSpirit] Personality changed to: {Config.Personality}");
            RestartConversation();
        }

        public static void OnGUI()
        {
            if (!IsActive) return;
            ChatWindow.OnGUI(Config, _chatHistory);
        }

        private static void AddMessage(ChatMessage message)
        {
            _chatHistory.Add(message);
            while (_chatHistory.Count > MAX_CHAT_HISTORY)
            {
                _chatHistory.RemoveAt(0);
                _trimmedCount++;
            }
        }

        // ════════════════════════════════════════════════════════════
        // Id 기반 응답 추적 — 기록이 변형(trim/clear/add)돼도 정확한 메시지에 이어 붙인다.
        //   사라졌으면 안전하게 중단하고, 빈/[SKIP] 응답 자리는 정리한다.
        // ════════════════════════════════════════════════════════════

        private const string SKIP_MARK = "[SKIP]";
        private static int _nextMsgId = 1;

        private static int AddAssistantPlaceholder(MessageCategory category)
        {
            int id = _nextMsgId++;
            AddMessage(new ChatMessage { Id = id, IsUser = false, Text = "", Timestamp = Time.time, Category = category });
            return id;
        }

        private static int FindMsgIndexById(int id)
        {
            if (id <= 0) return -1;
            for (int i = _chatHistory.Count - 1; i >= 0; i--)  // 최근부터 — placeholder 는 보통 끝쪽
                if (_chatHistory[i].Id == id) return i;
            return -1;
        }

        private static void AppendToMsgById(int id, string tokens)
        {
            int idx = FindMsgIndexById(id);
            if (idx < 0) return;
            var msg = _chatHistory[idx];   // struct → read-modify-writeback
            msg.Text += tokens;
            _chatHistory[idx] = msg;
        }

        /// <summary>
        /// 응답을 정리해 확정한다. 남길 것이 없으면 자리를 지우고 null.
        /// [SKIP] 은 자동 발화에서 "할 말 없음" — 사용자 질문에 붙어 오면 표시만 떼고 답은 남긴다.
        /// </summary>
        private static string FinalizeMsg(int id, bool userInitiated)
        {
            int idx = FindMsgIndexById(id);
            if (idx < 0) return null;
            var msg = _chatHistory[idx];
            string text = LLMText.Clean(msg.Text);
            if (text.Contains(SKIP_MARK))
                text = userInitiated ? text.Replace(SKIP_MARK, "").Trim() : "";

            if (text.Length == 0)
            {
                _chatHistory.RemoveAt(idx);
                return null;
            }
            msg.Text = text;
            _chatHistory[idx] = msg;
            return text;
        }

        #region Connection Diagnostic

        /// <summary>진단 결과 한 줄 (설정 UI 상태줄). null = 아직 실행 안 함.</summary>
        public static string DiagnosticStatus { get; private set; }

        /// <summary>마지막 진단이 통과했는지 (UI 색상 결정).</summary>
        public static bool DiagnosticOk { get; private set; }

        /// <summary>진단 진행 중 (UI 색상 결정).</summary>
        public static bool DiagnosticRunning { get; private set; }

        /// <summary>
        /// "연결 테스트" 실제 진단 — 기존엔 인사 메시지 한 번 보내는 게 전부라
        /// 서버가 꺼져 있으면 아무 표시 없이 침묵했다(커뮤니티 제보의 직접 원인).
        /// 이제 단계별로 확인해 실패 지점을 특정한다:
        ///   1) 설정 유효성 → 2) (Ollama) 서버 도달 + 모델 설치 여부 → 3) 실제 응답 1회
        /// </summary>
        public static void RunConnectionDiagnostic()
        {
            if (DiagnosticRunning) return;
            CoroutineRunner.EnsureInstance();
            CoroutineRunner.Start(ConnectionDiagnosticRoutine());
        }

        private static IEnumerator ConnectionDiagnosticRoutine()
        {
            DiagnosticRunning = true;
            DiagnosticOk = false;
            ClearLastError();

            try
            {
                if (Config == null || !Config.Enabled)
                {
                    DiagnosticStatus = "Machine Spirit is disabled — enable it first.";
                    yield break;
                }
                if (string.IsNullOrWhiteSpace(Config.ApiUrl))
                {
                    DiagnosticStatus = "API URL is empty — set it first.";
                    yield break;
                }
                if (string.IsNullOrWhiteSpace(Config.Model))
                {
                    DiagnosticStatus = "No model selected — pick a model first.";
                    yield break;
                }

                // Ollama 는 로컬 서버라 "서버 미실행 / 모델 미설치"가 압도적으로 흔한 실패 —
                // 실제 대화를 시도하기 전에 이 둘을 분리해서 알려준다.
                if (Config.Provider == ApiProvider.Ollama)
                {
                    DiagnosticStatus = "Checking Ollama server...";
                    yield return OllamaSetup.FetchInstalledModels();

                    if (!OllamaSetup.ServerReachable)
                    {
                        DiagnosticStatus = $"Ollama server not responding at {Config.OllamaUrl}. Start the Ollama server, then test again.";
                        yield break;
                    }
                    var installed = OllamaSetup.InstalledModels;

                    bool hasModel = false;
                    var names = new List<string>();
                    for (int i = 0; i < installed.Count; i++)
                    {
                        string m = installed[i].FullName;
                        if (string.IsNullOrEmpty(m)) m = installed[i].Name;
                        if (string.IsNullOrEmpty(m)) continue;
                        names.Add(m);
                        // Ollama 는 요청한 태그를 정확히 찾는다 — "gemma4:e4b" 가 설치돼 있어도
                        // "gemma4:e4b-it-qat" 요청은 404 다. 이전의 양방향 StartsWith 매칭은
                        // 두 경우 모두 "설치됨" 으로 보고해, 진단이 통과했는데 실제 호출은 실패하는
                        // 거짓 양성을 만들었다(진단의 존재 이유를 무력화).
                        // 정당한 느슨함은 태그 생략뿐 — 이때만 Ollama 가 ":latest" 로 해석한다.
                        bool exactMatch = m.Equals(Config.Model, StringComparison.OrdinalIgnoreCase);
                        bool latestAlias = Config.Model.IndexOf(':') < 0
                            && m.Equals(Config.Model + ":latest", StringComparison.OrdinalIgnoreCase);
                        if (exactMatch || latestAlias)
                        {
                            hasModel = true;
                        }
                    }

                    if (!hasModel)
                    {
                        DiagnosticStatus = $"Server OK, but model '{Config.Model}' is not installed. "
                            + $"Run: ollama pull {Config.Model}  (installed: {string.Join(", ", names.ToArray())})";
                        yield break;
                    }

                    DiagnosticStatus = "Server OK, model found — sending a test message...";
                }
                else
                {
                    DiagnosticStatus = "Sending a test message...";
                }

                // 실제 왕복 1회 — 성공/실패는 Send 의 완료 경로가 알려 준다.
                // 전송 계층이 스스로 시간 초과를 알리므로(최대 120초) 여기 한도는 신호가 끝내 오지 않을 때의 안전장치다.
                int epoch = _conversationEpoch;
                _diagnosticPending = true;
                OnUserMessage("Hello, Machine Spirit. Respond with a brief greeting.");

                float deadline = Time.realtimeSinceStartup + 300f;
                while (_diagnosticPending && epoch == _conversationEpoch && Time.realtimeSinceStartup < deadline)
                    yield return null;

                if (epoch != _conversationEpoch)
                {
                    DiagnosticStatus = "Settings changed during the test — run it again.";
                }
                else if (_diagnosticPending)
                {
                    _diagnosticPending = false;
                    DiagnosticStatus = "No response — the model may be too large for this machine.";
                }
                else if (!string.IsNullOrEmpty(LastError))
                {
                    DiagnosticStatus = LastError;
                }
                else
                {
                    DiagnosticOk = true;
                    DiagnosticStatus = $"Connection OK — {Config.Model} responded.";
                }
            }
            finally
            {
                DiagnosticRunning = false;
            }
        }

        // 진단이 실제 응답/실패를 기다리는 중인지 — 응답·실패 경로에서 내려간다.
        private static bool _diagnosticPending;

        #endregion

        #region LLM Failure Reporting

        /// <summary>마지막 LLM 실패 사유(사용자 표시용) — 설정 UI 상태줄이 읽는다. 성공 시 null.</summary>
        public static string LastError { get; private set; }

        /// <summary>마지막 LLM 실패 시각(Time.time). 0 = 실패 이력 없음.</summary>
        public static float LastErrorTime { get; private set; }

        /// <summary>마지막 요청이 성공했음을 기록 — 상태줄이 "정상"으로 돌아간다.</summary>
        public static void ClearLastError()
        {
            LastError = null;
            LastErrorTime = 0f;
        }

        /// <summary>
        /// LLM 요청 실패를 사용자에게 보이게 처리 — 기존엔 Debug 로그로만 남아(=침묵) 사용자가
        /// "설정은 다 했는데 반응이 없다"로 겪던 문제(커뮤니티 제보)를 해소.
        /// 채팅에 `[ERROR]` 접두 메시지로 표기(이 접두사는 ContextBuilder·요약에서 제외되므로 대화 오염 없음)
        /// + LastError 에 보관해 설정 패널 상태줄에서도 확인 가능.
        /// </summary>
        /// <param name="userInitiated">
        /// 사용자가 직접 보낸 요청(채팅 입력·연결 테스트)인지. true 일 때만 채팅에 오류를 남긴다.
        /// 자동 발화(인사·유휴 코멘트·이벤트 반응)까지 채팅에 쓰면 서버가 꺼진 동안 분당 1회씩
        /// 같은 오류가 쌓인다(IdleMode High 실측: 60초 간격 반복). 자동 실패는 설정 상태줄로만 알린다.
        /// </param>
        private static void ReportLLMFailure(string rawError, bool userInitiated)
        {
            LastError = DescribeLLMError(rawError);
            LastErrorTime = Time.time;

            if (userInitiated)
            {
                _diagnosticPending = false;  // 진단 대기 해제 (실패로 확정)
                AddMessage(new ChatMessage { IsUser = false, Text = $"[ERROR] {LastError}", Timestamp = Time.time });
            }

            // 로그 억제: 같은 사유가 반복되면(서버가 계속 꺼져 있음) 60초에 한 번만 Warn.
            //   사용자 요청은 항상 남긴다 — 본인이 방금 시도한 것이므로 즉시 근거가 필요.
            bool sameAsLast = string.Equals(rawError, _lastLoggedFailure, StringComparison.Ordinal);
            if (userInitiated || !sameAsLast || Time.time - _lastFailureLogTime > 60f)
            {
                _lastLoggedFailure = rawError;
                _lastFailureLogTime = Time.time;
                Log.MachineSpirit.Warn($"[MachineSpirit] LLM request failed: {rawError} (provider={Config?.Provider}, model={Config?.Model})");
            }
        }

        private static string _lastLoggedFailure;
        private static float _lastFailureLogTime;

        /// <summary>
        /// 원시 오류 문자열(HTTP 코드/예외 메시지)을 사용자가 조치할 수 있는 한 문장으로 변환.
        /// 해석은 LLMDiagnostics 로 일원화 — 대화/전투 두 스택이 같은 문구를 쓴다.
        /// </summary>
        private static string DescribeLLMError(string rawError)
        {
            return LLMDiagnostics.DescribeFailure(
                rawError,
                httpStatusCode: LLMDiagnostics.StatusCodeOf(rawError),
                wasTimeout: false,
                isLocalOllama: Config?.Provider == ApiProvider.Ollama,
                apiUrl: Config?.ApiUrl,
                model: Config?.Model);
        }

        #endregion

        /// <summary>
        /// 모든 발화의 공통 전송 경로 — 응답 자리 추가, 전송, 정리, 오류 처리.
        /// </summary>
        /// <param name="userInitiated">사용자의 말에 대한 답인지 (오류를 채팅에 표시, [SKIP] 무시).</param>
        /// <param name="onFinalText">남길 답이 있을 때만 호출.</param>
        private static void Send(List<LLMClient.ChatMessage> messages, MessageCategory category,
            bool userInitiated = false, Action<string> onFinalText = null)
        {
            int id = AddAssistantPlaceholder(category);
            bool received = false;
            ChatWindow.SetThinking(true);

            void OnText(string text)
            {
                received = true;
                AppendToMsgById(id, text);
                ChatWindow.SetThinking(false);
            }

            string Finish()
            {
                ChatWindow.SetThinking(false);
                _idleVisionPending = false;
                return FinalizeMsg(id, userInitiated);
            }

            void OnComplete()
            {
                string finalText = Finish();
                if (Config.Provider == ApiProvider.Ollama) LLMWarmup.MarkLoadedByChat(Config.Model);

                bool nothingToShow = !received || (userInitiated && finalText == null);
                if (nothingToShow)
                {
                    ReportLLMFailure(LLMDiagnostics.EmptyResponse, userInitiated);
                    return;
                }

                ClearLastError();
                if (userInitiated) _diagnosticPending = false;
                if (finalText != null) onFinalText?.Invoke(finalText);
                MaybeSummarize();
            }

            void OnError(string error)
            {
                Finish();   // 도중까지 받은 글은 남긴다
                ReportLLMFailure(error, userInitiated);
            }

            if (Config.Provider == ApiProvider.Ollama)
            {
                CoroutineRunner.Start(LLMClient.SendOllamaStreaming(Config, messages, OnText, OnComplete, OnError));
            }
            else
            {
                CoroutineRunner.Start(LLMClient.SendChatRequest(Config, messages,
                    onResponse: response => { OnText(response); OnComplete(); },
                    onError: OnError));
            }
        }

        public static void OnUserMessage(string text)
        {
            if (!IsActive || string.IsNullOrWhiteSpace(text)) return;
            MarkActivity();

            AddMessage(new ChatMessage { IsUser = true, Text = text, Timestamp = Time.time });
            _replyPending = true;
            AnswerPendingUserMessage();
        }

        /// <summary>
        /// 사용자의 말에 답을 요청한다. 다른 응답을 만드는 중이면 그대로 두고, Update 가 끝난 뒤 다시 부른다.
        /// 그 사이 여러 번 말했다면 한 번에 답한다.
        /// </summary>
        private static void AnswerPendingUserMessage()
        {
            if (!_replyPending || LLMClient.IsRequesting) return;
            _replyPending = false;

            string question = null;
            for (int i = _chatHistory.Count - 1; i >= 0 && question == null; i--)
                if (_chatHistory[i].IsUser) question = _chatHistory[i].Text;

            var references = Config.EnableKnowledge ? Knowledge.KnowledgeIndex.DetectAndSearch(question) : null;
            Send(ContextBuilder.BuildReply(_chatHistory, Config, _conversationSummary, references),
                MessageCategory.Default, userInitiated: true);
        }

        // ════════════════════════════════════════════════════════════
        // 게임 사건에 대한 반응
        //   전투 사건과 대화 시작에는 반응하지 않는다(몰입 방해 피드백). 수집은 계속해 문맥에 쓴다.
        // ════════════════════════════════════════════════════════════

        /// <summary>대화 장면이 시작되면 끝날 때까지 혼잣말을 미룬다.</summary>
        public static void OnDialogueStarted() => MarkActivity();

        public static void OnDialogueEnded()
        {
            if (!MaySpeakUnprompted) return;
            MarkActivity();
            Send(ContextBuilder.BuildForDialogueEnd(_chatHistory, Config, _conversationSummary), MessageCategory.Vox);
        }

        public static void OnAreaTransition(GameEvent evt)
        {
            if (!MaySpeakUnprompted || InCombat) return;
            if (Time.time - _lastAreaTransitionTime < AREA_TRANSITION_COOLDOWN) return;

            _lastAreaTransitionTime = Time.time;
            MarkActivity();
            Send(ContextBuilder.BuildForAreaTransition(evt, _chatHistory, Config, _conversationSummary), MessageCategory.Scan);
        }

        // ════════════════════════════════════════════════════════════
        // 주기적으로 살펴보는 게임 상태
        // ════════════════════════════════════════════════════════════

        private static void PollGameState()
        {
            if (Time.time - _lastPollTime < 2f) return;
            _lastPollTime = Time.time;

            try
            {
                if (LoadingProcess.Instance.IsLoadingInProcess)
                {
                    // 불러오는 동안에는 이전 판과 새 판의 값이 섞인다
                    _knownLevels.Clear();
                    _wasInWarp = null;
                    return;
                }

                var player = Kingmaker.Game.Instance?.Player;
                if (player == null) return;

                StartOverForAnotherPlaythrough(player.GameId);
                DetectLevelUps(player);
                DetectWarpTravel(player);
            }
            catch (Exception ex)
            {
                // 구역 전환 중에는 게임 쪽 객체가 비어 있을 수 있다. 다음 주기에 다시 본다.
                Log.MachineSpirit.Debug($"[MachineSpirit] Game state poll skipped: {ex.Message}");
            }
        }

        private static void StartOverForAnotherPlaythrough(string gameId)
        {
            if (string.IsNullOrEmpty(gameId) || gameId == _conversationGameId) return;
            bool switched = _conversationGameId != null;
            _conversationGameId = gameId;
            if (switched) RestartConversation();
        }

        /// <summary>유닛마다 직전 레벨과 비교한다. 처음 보는 유닛(합류·편성 변경·불러오기)은 기억만 한다.</summary>
        private static void DetectLevelUps(Kingmaker.Player player)
        {
            foreach (var unit in player.PartyAndPets)
            {
                if (unit == null || unit.IsPet || unit.Progression == null) continue;
                int level = unit.Progression.CharacterLevel;
                bool leveledUp = _knownLevels.TryGetValue(unit.UniqueId, out int before) && level > before;
                _knownLevels[unit.UniqueId] = level;
                if (leveledUp)
                    GameEventCollector.AddAndQueue(GameEventType.LevelUp, unit.CharacterName,
                        $"{unit.CharacterName} has advanced in rank");
            }
        }

        private static void DetectWarpTravel(Kingmaker.Player player)
        {
            bool inWarp = player.WarpTravelState?.IsInWarpTravel ?? false;
            if (_wasInWarp.HasValue && inWarp != _wasInWarp.Value)
                GameEventCollector.AddAndQueue(GameEventType.WarpTravel, null, inWarp
                    ? "Warp travel initiated — Gellar field engaged"
                    : "Warp travel concluded — Translation to realspace complete");
            _wasInWarp = inWarp;
        }

        /// <summary>짧은 사이에 모인 사건들에 한 번에 반응한다.</summary>
        private static void ReactToEvents(List<GameEvent> events)
        {
            MarkActivity();

            // Determine best category from events
            MessageCategory category = MessageCategory.Default;
            foreach (var evt in events)
            {
                if (evt.Type == GameEventType.SoulMarkShift) { category = MessageCategory.Faith; break; }
                if (evt.Type == GameEventType.QuestUpdate || evt.Type == GameEventType.LevelUp) category = MessageCategory.Quest;
                if (evt.Type == GameEventType.WarpTravel && category == MessageCategory.Default) category = MessageCategory.Scan;
                if (evt.Type == GameEventType.PlayerChoice && category == MessageCategory.Default) category = MessageCategory.Vox;
            }

            Send(ContextBuilder.BuildForMergedEvents(events, _chatHistory, Config, _conversationSummary), category);
        }

        // ════════════════════════════════════════════════════════════
        // 매 프레임
        // ════════════════════════════════════════════════════════════

        public static void Update()
        {
            // 전투 LLM 준비 — 머신 스피릿이 꺼져 있어도 전투 LLM 만 켜져 있으면 진행
            LLMWarmup.TryTickWarmup();
            if (Config != null && Config.EnableKnowledge && (IsActive || Main.Settings.EnableLLMCombatAI))
                Knowledge.KnowledgeIndex.EnsureStarted();

            if (!TrackActivation()) return;

            StartTemplateCheckIfNeeded();
            PollGameState();
            AnswerPendingUserMessage();

            if (Config.IdleMode != _timerMode) MarkActivity();
            if (Config.IdleMode == IdleFrequency.Off)
            {
                EventCoalescer.Clear();
                return;
            }
            if (!MaySpeakUnprompted) return;   // 모인 사건은 다음 차례까지 남겨 둔다

            // Session greeting — wait 3 seconds after init for provider readiness
            if (!_hasGreeted)
            {
                if (Time.time - _lastActivityTime > 3f) Greet();
                return;
            }

            var events = EventCoalescer.TryFlush();
            if (events != null)
            {
                ReactToEvents(events);
                return;
            }

            if (InCombat) return;

            // Vision check (longer interval, Ollama-only)
            if (Config.EnableVision && Config.Provider == ApiProvider.Ollama && Time.time >= _nextIdleVisionTime)
                CoroutineRunner.Start(IdleVisionRoutine());
            else if (Time.time >= _nextIdleTextTime)
                TriggerIdleText();
        }

        /// <summary>설정에서 켜고 끈 순간을 처리한다. 켜져 있으면 true.</summary>
        private static bool TrackActivation()
        {
            bool active = IsActive;
            if (active && !_wasActive)
            {
                MarkActivity();
                if (_seenInactive) ChatWindow.SetVisible(true);   // 방금 켰다 — 대화 창으로 알린다
            }
            else if (!active && _wasActive)
            {
                ResetConversation();
                EventCoalescer.Clear();
                ChatWindow.ReleaseKeyboard();
                _hasGreeted = false;
            }
            _wasActive = active;
            _seenInactive |= !active;
            return active;
        }

        private static void StartTemplateCheckIfNeeded()
        {
            if (Config.Provider != ApiProvider.Ollama || _isTemplateChecking) return;
            if (string.IsNullOrEmpty(Config.Model) || Config.Model == _templateCheckedModel) return;
            CoroutineRunner.Start(CheckAndApplyTemplateFix(Config.Model));
        }

        private static void Greet()
        {
            _hasGreeted = true;
            ChatWindow.SetVisible(true);
            MarkActivity();
            Send(ContextBuilder.BuildForGreeting(_chatHistory, Config, _conversationSummary), MessageCategory.Greeting);
        }

        private static void TriggerIdleText()
        {
            MarkActivity();

            // Context-aware idle prompt — check if recent sensor log has dialogue
            bool hasRecentDialogue = false;
            var events = GameEventCollector.RecentEvents;
            for (int i = events.Count - 1; i >= Math.Max(0, events.Count - 5); i--)
            {
                if (events[i].Type == GameEventType.Dialogue || events[i].Type == GameEventType.Bark)
                {
                    hasRecentDialogue = true;
                    break;
                }
            }

            var lang = Main.Settings?.UILanguage ?? Language.English;
            string instruction;
            if (hasRecentDialogue)
            {
                instruction = lang switch
                {
                    Language.Korean => "센서 로그에 최근 대화가 기록되었다. 이 대화나 현재 상황에 대해 네 성격에 맞게 짧게 코멘트하라. 특별히 할 말이 없다면 [SKIP]으로만 응답하라.",
                    Language.Russian => "В сенсорном журнале есть недавний разговор. Кратко прокомментируй его или текущую ситуацию в образе. Если нечего сказать — ответь только [SKIP].",
                    Language.Japanese => "センサーログに最近の会話が記録された。この会話や現在の状況についてキャラクターに合わせて短くコメントせよ。特に何もなければ[SKIP]とだけ答えよ。",
                    Language.Chinese => "传感器日志记录了近期的对话。简短评论这段对话或当前情况。如果没什么可说的，只回复[SKIP]。",
                    _ => "Sensor log recorded recent dialogue. Comment briefly on the conversation or current situation, in character. If nothing to add, respond with [SKIP] only."
                };
            }
            else
            {
                instruction = lang switch
                {
                    Language.Korean => "잠시 조용했다. 현재 상황이나 지역에 대해 짧게 한마디 하라. 흥미로운 게 없다면 [SKIP]으로만 응답하라.",
                    Language.Russian => "Было тихо. Кратко прокомментируй текущую ситуацию или местоположение. Если нечего сказать — ответь только [SKIP].",
                    Language.Japanese => "しばらく静かだった。現在の状況や場所について短くコメントせよ。特に何もなければ[SKIP]とだけ答えよ。",
                    Language.Chinese => "沉寂了一段时间。对当前情况或所在区域简短评论一句。如果没什么有趣的，只回复[SKIP]。",
                    _ => "It's been quiet. Comment briefly on the current situation or location. If nothing interesting, respond with [SKIP] only."
                };
            }

            Send(ContextBuilder.Build(_chatHistory, Config, instruction, _conversationSummary),
                MessageCategory.Scan, onFinalText: _ => MarkActivity());
        }

        private static IEnumerator IdleVisionRoutine()
        {
            _idleVisionPending = true;
            int epoch = _conversationEpoch;
            MarkActivity();

            // 화면이 다 그려진 뒤에 캡처해야 한다
            yield return new WaitForEndOfFrame();
            if (epoch != _conversationEpoch) yield break;

            string base64Image = VisionCapture.CaptureBase64();
            if (base64Image == null || LLMClient.IsRequesting)   // 그 사이 사용자가 말을 걸었으면 양보한다
            {
                _idleVisionPending = false;
                yield break;
            }

            var lang = Main.Settings?.UILanguage ?? Language.English;
            string instruction = lang switch
            {
                Language.Korean => "함선 센서가 현재 화면을 캡처했다. 보이는 내용에 대해 짧게 코멘트하라. 평범한 장면이면 [SKIP]으로만 응답하라.",
                Language.Russian => "Сенсоры корабля зафиксировали текущий вид. Кратко прокомментируй увиденное. Если ничего примечательного — ответь [SKIP].",
                Language.Japanese => "艦のセンサーが現在の画面を捉えた。見えるものについて短くコメントせよ。特筆すべきものがなければ[SKIP]とだけ答えよ。",
                Language.Chinese => "舰船传感器捕获了当前画面。简短评论你所看到的内容。如果场景平淡无奇，只回复[SKIP]。",
                _ => "Ship sensors captured the current view. Comment briefly on what you see. If the scene is unremarkable, respond with [SKIP] only."
            };

            var messages = ContextBuilder.Build(_chatHistory, Config, instruction, _conversationSummary);
            messages[messages.Count - 1].Images = new List<string> { base64Image };   // 마지막은 항상 user 턴

            Send(messages, MessageCategory.Scan, onFinalText: text =>
            {
                MarkActivity();
                string summary = text.Length > 80 ? text.Substring(0, 80) + "..." : text;
                GameEventCollector.AddEvent(GameEventType.VisionObservation, null, summary);
            });
        }

        // ════════════════════════════════════════════════════════════
        // Background Conversation Summary
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// 문맥 창 밖으로 밀려난 메시지가 충분히 쌓였으면 뒤에서 요약한다.
        /// </summary>
        private static void MaybeSummarize()
        {
            if (_isSummarizing) return;

            int start = Math.Max(0, _summarizedUpTo - _trimmedCount);
            int end = _chatHistory.Count - ContextBuilder.GetHistoryWindow(Config);
            if (end - start < SUMMARY_BATCH) return;

            var toSummarize = new List<ChatMessage>();
            for (int i = start; i < end; i++)
                if (!_chatHistory[i].Text.StartsWith("[ERROR]"))
                    toSummarize.Add(_chatHistory[i]);

            CoroutineRunner.Start(SummarizeRoutine(toSummarize, _trimmedCount + end));
        }

        private static IEnumerator SummarizeRoutine(List<ChatMessage> toSummarize, int summarizedUpTo)
        {
            _isSummarizing = true;
            int epoch = _conversationEpoch;
            string summary = null;
            Log.MachineSpirit.Debug($"[MachineSpirit] Summarizing {toSummarize.Count} old messages...");

            try
            {
                yield return LLMClient.SendBackgroundRequest(Config,
                    ContextBuilder.BuildSummaryPrompt(toSummarize, _conversationSummary),
                    onDone: result => summary = result);
            }
            finally
            {
                if (epoch == _conversationEpoch) _isSummarizing = false;
            }

            if (epoch != _conversationEpoch) yield break;   // 대화가 새로 시작됨 — 이 요약은 이전 대화의 것
            if (summary == null) yield break;               // 다음 응답 뒤에 다시 시도한다

            _conversationSummary = summary;
            _summarizedUpTo = summarizedUpTo;
            Log.MachineSpirit.Debug($"[MachineSpirit] Summary updated: {summary.Length} chars");
        }
    }

    /// <summary>
    /// MonoBehaviour wrapper to run coroutines from static context.
    /// Also handles OnGUI for ChatWindow (Main.OnGUI only fires when UMM settings are open).
    /// </summary>
    public class CoroutineRunner : MonoBehaviour
    {
        private static CoroutineRunner _instance;

        public static void Start(IEnumerator coroutine)
        {
            EnsureInstance();
            _instance.StartCoroutine(GuardedCoroutine.Run(coroutine,
                isUnityInstruction: step => step is CustomYieldInstruction,
                onFault: ex => Log.MachineSpirit.Error(ex, $"[CoroutineRunner] {coroutine} stopped")));
        }

        public static void EnsureInstance()
        {
            if (_instance != null) return;
            var go = new GameObject("CompanionAI_CoroutineRunner");
            go.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(go);
            _instance = go.AddComponent<CoroutineRunner>();
        }

        private void Update()
        {
            Core.TurnOrchestrator.Instance.OnFrame();   // 모드를 끈 동안의 정리도 스스로 한다
            if (!Main.Enabled) return;
            MachineSpirit.Update();
        }

        /// <summary>
        /// Unity calls this every frame — renders ChatWindow independently of UMM settings panel.
        /// </summary>
        private void OnGUI()
        {
            MachineSpirit.OnGUI();
        }
    }
}
