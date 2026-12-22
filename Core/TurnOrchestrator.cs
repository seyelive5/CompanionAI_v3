using System;
using System.Collections.Generic;
using System.Diagnostics;  // ★ v3.8.48: Stopwatch 프로파일링
using System.Linq;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.AI;  // ★ v3.9.02: AiBrainController.SecondsAiTimeout
using Kingmaker.UnitLogic;        // ★ v3.21.6: GetMechanicFeature 확장 메서드
using Kingmaker.UnitLogic.Enums;  // ★ v3.21.6: MechanicsFeatureType.ForceAIControl
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Planning;
using CompanionAI_v3.Execution;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Data;  // ★ v3.11.2: AbilityDatabase.IsTaunt
using CompanionAI_v3.Diagnostics;  // ★ v3.20.0: CombatReportCollector
using CompanionAI_v3.Settings;     // ★ v3.21.0: AIRole, RangePreference
using CompanionAI_v3.Planning.LLM;  // ★ Phase 3: LLM-as-Judge
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Core
{
    /// <summary>
    /// 턴 오케스트레이터 - 모든 AI 결정의 단일 제어점
    ///
    /// 핵심 원칙:
    /// 1. TurnPlanner가 턴 시작 시 전체 계획 수립
    /// 2. 계획에 따라 순차적으로 행동 실행
    /// 3. 게임 AI는 실행만, 결정은 우리가
    /// </summary>
    public class TurnOrchestrator
    {
        #region Singleton

        private static TurnOrchestrator _instance;
        public static TurnOrchestrator Instance => _instance ??= new TurnOrchestrator();

        #endregion

        #region Dependencies

        private readonly SituationAnalyzer _analyzer;
        private readonly TurnPlanner _planner;
        private readonly ActionExecutor _executor;

        #endregion

        #region State

        /// <summary>현재 턴 상태 (유닛별)</summary>
        private readonly Dictionary<string, TurnState> _turnStates = new Dictionary<string, TurnState>();

        /// <summary>자기 턴 도중 자신이 추가 턴을 받은 유닛의 원래 턴 상태. 추가 턴이 끝나면 되돌린다.</summary>
        private readonly Dictionary<string, TurnState> _suspendedTurnStates = new Dictionary<string, TurnState>();

        /// <summary>현재 처리 중인 유닛 ID</summary>
        private string _currentUnitId;

        // 지금 여러 프레임에 나눠 계산 중인 위치 탐색
        private MovementAPI.RangedPositionSearch _activePrecompute;

        /// <summary>★ v3.5.00: 마지막으로 처리한 라운드 (TeamBlackboard.OnRoundStart 호출용)</summary>
        private int _lastProcessedRound = -1;

        // ★ v3.8.48: 프로파일링 (Stopwatch)
        private readonly Stopwatch _profilerStopwatch = new Stopwatch();
        private long _totalAnalyzeMs;
        private long _totalPlanMs;
        private long _totalExecuteMs;
        private int _profilerTurnCount;

        // ★ v3.0.72: _allowedCoverSeekOnce 제거
        // IsFinishedTurn = true + Status.Success 방식으로 전환하여 불필요해짐

        /// <summary>
        /// ★ v3.9.02: 게임 기본 AI 타임아웃 백업 (턴 종료 시 복원)
        /// </summary>
        private static float _originalAiTimeout = -1f;

        // ★ Phase 3: LLM-as-Judge 상태
        private static List<CandidatePlan> _pendingCandidates;
        private static int _judgeResult = -1;
        private static bool _judgeStarted;

        // ★ Fuzzy Confidence Blending 상태
        private static LLMJudge.JudgeConfidence _judgeConfidence;

        // ★ LLM-as-Scorer 상태 (Phase 4 Advisor 대체)
        private static bool _scorerStarted;
        private static ScorerWeights _pendingWeights;

        // ★ v3.82.0: Scorer 캐시 해시 (LLM 응답 후 캐시 저장용)
        private static long _lastScorerCacheHash;

        // ★ Team Commander 상태
        private static bool _commanderStarted;
        private static CommanderDirective _commanderResult;

        // ★ Cross-Combat Tactical Memory: 전투 중 사용된 가중치 추적
        private static ScorerWeights _combatDominantWeights;
        // ★ v3.110.4: best-turn 선정용 — 최고 turn score (ExpectedKills + Damage 기반)
        private static float _combatBestTurnScore;

        #endregion

        #region Constructor

        public TurnOrchestrator()
        {
            _analyzer = new SituationAnalyzer();
            _planner = new TurnPlanner();
            _executor = new ActionExecutor();
        }

        #endregion

        #region Main Entry Point

        /// <summary>
        /// 게임에서 호출되는 메인 진입점
        /// SelectAbilityTargetPatch에서 호출됨
        /// ★ v3.5.36: 서브 메서드로 분해하여 가독성 향상
        /// ★ v3.9.04: 2-phase 프레임 분산 — Analyze와 Plan+Execute를 별도 프레임에서 실행
        ///   프레임1: Validate + Analyze → return Waiting (게임이 렌더링)
        ///   프레임2: Plan + Execute → return 결과
        /// </summary>
        public ExecutionResult ProcessTurn(BaseUnitEntity unit)
        {
            if (unit == null)
            {
                return ExecutionResult.Failure("Unit is null");
            }

            string unitId = unit.UniqueId;
            string unitName = unit.CharacterName;

            try
            {
                // 1. 검증 및 준비
                var validateResult = ValidateAndPrepare(unit, unitId, unitName, out var turnState);
                if (validateResult != null)
                    return validateResult;

                // 2. 이전 명령 완료 대기
                var waitResult = WaitForPendingCommands(unit, unitName, turnState);
                if (waitResult != null)
                    return waitResult;

                // ★ v3.9.92: 비동기 무기 전환 완료 대기
                // GameCommandQueue.SwitchHandEquipment는 비동기 — 처리 완료 전 재분석하면 stale 데이터
                // WeaponSetChangedTrigger(Versatility) 보너스도 이 시점에 반영되어야 함
                if (turnState.PendingWeaponSwitchTarget >= 0)
                {
                    if (unit.Body.CurrentHandEquipmentSetIndex != turnState.PendingWeaponSwitchTarget)
                    {
                        turnState.WaitCount++;
                        if (turnState.WaitCount > GameConstants.COMMAND_WAIT_TIMEOUT_FRAMES)
                        {
                            Log.Engine.Warn($"[Orchestrator] {unitName}: Weapon switch timeout — forcing continue");
                            turnState.PendingWeaponSwitchTarget = -1;
                            turnState.WaitCount = 0;
                        }
                        else
                        {
                            Log.Engine.Debug($"[Orchestrator] {unitName}: Waiting for weapon switch to Set {turnState.PendingWeaponSwitchTarget} (current={unit.Body.CurrentHandEquipmentSetIndex}, wait={turnState.WaitCount})");
                            return ExecutionResult.Waiting("Weapon switch pending");
                        }
                    }
                    else
                    {
                        Log.Engine.Info($"[Orchestrator] {unitName}: ★ Weapon switch confirmed — Set {turnState.PendingWeaponSwitchTarget} active, forcing fresh analysis");
                        turnState.PendingWeaponSwitchTarget = -1;
                        turnState.WaitCount = 0;
                        turnState.CurrentComputePhase = ComputePhase.Ready;
                    }
                }

                // 3. 명령 완료 후 처리
                _executor.CheckForKills();
                NotifyRoundChangeIfNeeded();

                // ★ v3.9.04: Phase 분기 — 스터터링 방지를 위한 프레임 분산
                // ★ Phase B: PrecomputePositions 추가 (toggle ON 시 plan 전 위치 평가를 프레임 분산)
                if (turnState.CurrentComputePhase == ComputePhase.WaitingForPlan)
                {
                    // Phase 2: Plan + Execute (이전 프레임에서 Analyze 완료)
                    return PlanAndExecutePhase(unit, unitId, unitName, turnState);
                }
                else if (turnState.CurrentComputePhase == ComputePhase.PrecomputePositions)
                {
                    // Phase 1.5: 무거운 위치 평가를 프레임 분산 계산 (freeze 방지)
                    return PrecomputePhase(unit, unitId, unitName, turnState);
                }
                else
                {
                    // Phase 1: Analyze → 다음 프레임으로 넘기기
                    return AnalyzePhase(unit, unitId, unitName, turnState);
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error($"[Orchestrator] {unitName}: Critical error - {ex.Message}");
                Log.Engine.Error($"[Orchestrator] Stack: {ex.StackTrace}");
                return ExecutionResult.EndTurn($"Exception: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ v3.9.04: Phase 1 — 상황 분석 후 다음 프레임으로 양보
        /// 스터터링 방지: Analyze만 수행하고 Plan+Execute는 다음 프레임에서
        /// </summary>
        private ExecutionResult AnalyzePhase(BaseUnitEntity unit, string unitId, string unitName, TurnState turnState)
        {
            // 분석 시간 측정
            _profilerStopwatch.Restart();

            var situation = _analyzer.Analyze(unit, turnState);
            if (situation == null)
            {
                Log.Engine.Warn($"[Orchestrator] {unitName}: Situation analysis returned null");
                return ExecutionResult.EndTurn("Situation analysis failed");
            }

            _profilerStopwatch.Stop();
            _totalAnalyzeMs += _profilerStopwatch.ElapsedMilliseconds;

            // TeamBlackboard에 상황 등록
            TeamBlackboard.Instance.RegisterUnitSituation(unitId, situation);

            // ★ v3.20.0: [CombatReport] 시점1 — 턴 시작 기록
            CombatReportCollector.Instance.OnTurnStart(unit, situation);

            // 다음 프레임에서 Plan+Execute 수행 (★ Phase B: toggle ON 시 위치 평가 프레임 분산 먼저)
            turnState.PendingSituation = situation;
            turnState.PrecomputeState = null;
            turnState.PrecomputeFrames = 0;

            // 세워 둔 계획을 그대로 이어 간다면 새 자리를 찾을 필요가 없다.
            bool continuesPlan = turnState.Plan != null && !turnState.Plan.IsComplete && !turnState.Plan.NeedsReplan(situation);
            turnState.CurrentComputePhase = Settings.SC.EnableFrameSpreadEval && !continuesPlan
                ? ComputePhase.PrecomputePositions
                : ComputePhase.WaitingForPlan;

            Log.Engine.Debug($"[Orchestrator] {unitName}: Analysis complete ({_profilerStopwatch.ElapsedMilliseconds}ms) — deferring plan to next frame");
            return ExecutionResult.Waiting("Analysis complete");
        }

        /// <summary>
        /// ★ Phase B: 무거운 위치 평가(RangedAttackPosition)를 여러 프레임에 분산 — 첫턴 freeze 방지.
        /// 매 프레임 시간예산(SC.FrameSpreadBudgetMs)만큼 계산, 미완이면 Waiting(게임 렌더링 계속).
        /// 완료/타임아웃 시 WaitingForPlan 으로 전환 → plan 은 캐시된 결과를 쓰거나 남은 만큼만 이어서 계산한다.
        /// 결과는 동기 계산과 동일(타일별 독립) — 결정 로직 무변경, 타이밍만 분산.
        /// </summary>
        private ExecutionResult PrecomputePhase(BaseUnitEntity unit, string unitId, string unitName, TurnState turnState)
        {
            // 첫 진입이거나, 도중에 누군가 움직여 캐시와 함께 버려진 탐색이면 새로 시작한다.
            if (turnState.PrecomputeFrames == 0 || turnState.PrecomputeState?.IsDiscarded == true)
                turnState.PrecomputeState = Planning.TacticalOptionEvaluator.BeginPrecompute(turnState.PendingSituation);

            _activePrecompute = turnState.PrecomputeState;
            MachineSpirit.CoroutineRunner.EnsureInstance();  // OnFrame 을 불러 주는 오브젝트 (Machine Spirit 을 꺼도 필요)
            bool done = _activePrecompute == null || _activePrecompute.StepOncePerFrame(Settings.SC.FrameSpreadBudgetMs);

            turnState.PrecomputeFrames++;

            if (done || turnState.PrecomputeFrames > Settings.SC.FrameSpreadMaxFrames)
            {
                if (!done)
                    Log.Engine.Warn($"[Orchestrator] {unitName}: Precompute timeout ({turnState.PrecomputeFrames}f) — proceeding to plan");
                _activePrecompute = null;
                turnState.PrecomputeState = null;
                turnState.PrecomputeFrames = 0;
                turnState.CurrentComputePhase = ComputePhase.WaitingForPlan;
                return ExecutionResult.Waiting("Precompute complete");
            }

            return ExecutionResult.Waiting("Precomputing positions");
        }

        /// <summary>
        /// 화면 프레임마다 호출된다. 게임은 AI 를 몇 프레임에 한 번만 부르므로, 그 사이 프레임에도 위치 탐색을
        /// 이어서 계산해야 턴 시작을 기다리는 시간이 줄어든다.
        /// </summary>
        public void OnFrame()
        {
            var search = _activePrecompute;
            if (search == null) return;
            // 다른 유닛의 턴(끼어든 추가 턴 포함)이 되면 멈춘다. 이어 갈 필요가 있으면 PrecomputePhase 가 다시 건다.
            bool isUnitsTurn = Game.Instance?.TurnController?.CurrentUnit == search.Unit;
            if (!Main.Enabled || !isUnitsTurn || search.Done || search.IsDiscarded)
            {
                _activePrecompute = null;
                return;
            }

            try
            {
                search.StepOncePerFrame(Settings.SC.FrameSpreadBudgetMs);
            }
            catch (Exception ex)
            {
                // 매 프레임 되풀이되지 않게 놓아준다. 남은 계산은 AI 틱(PrecomputePhase)이 이어 간다.
                _activePrecompute = null;
                Log.Engine.Error(ex, "[Orchestrator] Position search step failed");
            }
        }

        /// <summary>
        /// ★ v3.9.04: Phase 2 — 계획 수립 + 행동 실행
        /// 이전 프레임에서 Analyze 결과(PendingSituation)를 받아 Plan+Execute 수행
        /// </summary>
        private ExecutionResult PlanAndExecutePhase(BaseUnitEntity unit, string unitId, string unitName, TurnState turnState)
        {
            var situation = turnState.PendingSituation;
            if (situation == null)
            {
                // ★ v3.100.0: 턴 종료 대신 re-analyze 시도. ConsecutiveFailures 카운터로 무한 루프 방지.
                turnState.ConsecutiveFailures++;
                if (turnState.ConsecutiveFailures >= GameConstants.MAX_CONSECUTIVE_FAILURES)
                {
                    Log.Engine.Warn($"[Orchestrator] {unitName}: PendingSituation lost {turnState.ConsecutiveFailures}x — ending turn");
                    turnState.ConsecutiveFailures = 0;
                    turnState.CurrentComputePhase = ComputePhase.Ready;
                    return ExecutionResult.EndTurn("PendingSituation lost (failure cap)");
                }
                Log.Engine.Warn($"[Orchestrator] {unitName}: PendingSituation null — re-analyzing (attempt {turnState.ConsecutiveFailures}/{GameConstants.MAX_CONSECUTIVE_FAILURES})");
                turnState.CurrentComputePhase = ComputePhase.Ready;
                return ExecutionResult.Waiting("Re-analyzing after lost situation");
            }

            // Phase 완료 — 상태 리셋
            turnState.CurrentComputePhase = ComputePhase.Ready;
            turnState.PendingSituation = null;

            // ★ Phase 3: LLM-as-Judge — 활성화된 유닛은 후보 플랜 생성 + LLM 판정
            if (IsLLMJudgeEnabled(unit))
            {
                return HandleLLMJudge(unit, unitId, unitName, turnState, situation);
            }

            // Plan 생성/업데이트
            _profilerStopwatch.Restart();

            if (turnState.Plan == null || turnState.Plan.IsComplete)
            {
                // ★ v3.9.14: AP 정체 감지 — AP가 줄지 않고 공격도 못 하면 무한루프 의심
                float currentGameAP = CombatAPI.GetCurrentAP(unit);
                if (turnState.APAtLastPlanStart >= 0)  // 첫 플랜이 아닌 경우만
                {
                    bool apUnchanged = Math.Abs(currentGameAP - turnState.APAtLastPlanStart) < 0.01f;
                    bool noAttack = !turnState.HasAttackedThisTurn;

                    if (apUnchanged && noAttack)
                    {
                        turnState.StagnantPlanCount++;
                        Log.Engine.Warn($"[Orchestrator] {unitName}: Stagnant plan #{turnState.StagnantPlanCount} " +
                            $"(AP={currentGameAP:F1} unchanged, no attack)");

                        if (turnState.StagnantPlanCount >= 3)
                        {
                            Log.Engine.Warn($"[Orchestrator] {unitName}: ★ Ending turn — {turnState.StagnantPlanCount} " +
                                $"stagnant plans (AP={currentGameAP:F1}, actions={turnState.ActionCount})");
                            return ExecutionResult.EndTurn("Stagnant AP - no progress");
                        }
                    }
                    else
                    {
                        turnState.StagnantPlanCount = 0;  // 진전 있으면 리셋
                    }
                }
                turnState.APAtLastPlanStart = currentGameAP;

                Log.Engine.Info($"[Orchestrator] {unitName}: Creating new turn plan (continuation={turnState.Plan?.IsComplete ?? false})");
                turnState.Plan = _planner.CreatePlan(situation, turnState);
                Data.CompanionDialogue.AnnouncePlan(unit, turnState.Plan);  // ★ v3.9.32: AI Speech
                TeamBlackboard.Instance.RegisterUnitPlan(unitId, turnState.Plan);
                // ★ v3.20.0: [CombatReport] 시점2 — 최초 계획 기록
                CombatReportCollector.Instance.RecordPlan(turnState.Plan);

                // ★ v3.109.0: 시각 오버레이 갱신 (non-LLM 경로) — priority=-1 이면 마커 없이 랭킹+액션만
                UI.LLMVisualOverlay.SetContext(unit, turnState.Plan, situation, -1);
                // ★ v3.48.0: Tactical Narrator — 초기 plan만 (replan 제외)
                var narratorStrategy = turnState.GetContext<TurnStrategy>(
                    StrategicContextKeys.TurnStrategyKey, default(TurnStrategy));
                Diagnostics.TacticalNarrator.Narrate(unit, turnState.Plan, situation, narratorStrategy);

                // ★ v3.52.0: Machine Spirit — feed plan summary
                if (CompanionAI_v3.MachineSpirit.MachineSpirit.IsActive)
                {
                    string summary = $"Plan: {turnState.Plan.Priority}, Actions: {turnState.Plan.RemainingActionCount}";
                    CompanionAI_v3.MachineSpirit.GameEventCollector.AddTurnPlanSummary(unitName, summary);
                }
            }

            if (turnState.Plan.NeedsReplan(situation))
            {
                CaptureStrategicContextOnReplan(turnState);
                // 교체 전 미실행 액션의 heal/taunt 예약 해제 — 해제 없이 덮어쓰면 라운드 끝까지
                // stale 예약이 남아 다른 유닛의 치유/도발 계획을 차단함
                turnState.Plan.Cancel("Replan - situation change");
                Log.Engine.Info($"[Orchestrator] {unitName}: Replanning due to situation change");
                turnState.Plan = _planner.CreatePlan(situation, turnState);
                Data.CompanionDialogue.AnnouncePlan(unit, turnState.Plan);  // ★ v3.9.32: AI Speech (replan)
                TeamBlackboard.Instance.RegisterUnitPlan(unitId, turnState.Plan);
                // ★ v3.20.0: [CombatReport] Replan 시 최신 계획으로 업데이트
                CombatReportCollector.Instance.RecordPlan(turnState.Plan);

                // ★ v3.110.1: Replan 경로 Visual Overlay 갱신 누락 버그 수정 —
                // UI가 초기 Plan의 stale 타겟을 계속 표시하던 문제 해결
                UI.LLMVisualOverlay.SetContext(unit, turnState.Plan, situation, -1);
            }

            _profilerStopwatch.Stop();
            _totalPlanMs += _profilerStopwatch.ElapsedMilliseconds;

            // 다음 행동 실행
            return ExecuteNextAction(unit, unitName, turnState, situation);
        }

        #endregion

        #region Helper Methods

        /// <summary>
        /// ★ v3.5.23: 회복 가능한 실패인지 확인
        /// ★ v3.5.36: ExecutionErrorType Enum으로 리팩토링
        /// 이 에러들은 해당 액션만 스킵하고 다음 액션으로 계속 진행
        /// </summary>
        private bool IsRecoverableFailure(string reason)
        {
            var errorType = ExecutionErrorTypeExtensions.ParseFromReason(reason);
            return errorType.IsRecoverable();
        }

        #endregion

        #region LLM-as-Judge (Phase 3)

        /// <summary>
        /// ★ Phase 3: LLM Judge 활성화 여부 확인 (전역 + 캐릭터별 설정 모두 체크)
        /// </summary>
        private bool IsLLMJudgeEnabled(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            // 전역 마스터 토글 확인
            if (!(Main.Settings?.EnableLLMCombatAI ?? false)) return false;
            // 캐릭터별 토글 확인
            var settings = Main.Settings?.GetOrCreateSettings(unit.UniqueId, unit.CharacterName);
            return settings?.EnableLLMJudge ?? false;
        }

        /// <summary>
        /// ★ LLM-as-Scorer + Judge 흐름 처리.
        /// Phase 1: LLMScorer 코루틴 시작 → Waiting
        /// Phase 2: Scorer 응답 대기 → Waiting
        /// Phase 3: ScorerWeights로 후보 생성 → Judge → 실행
        /// 실패 시 일반 플래너로 폴백.
        /// </summary>
        private ExecutionResult HandleLLMJudge(
            BaseUnitEntity unit, string unitId, string unitName,
            TurnState turnState, Situation situation)
        {
            // 이미 플랜이 있고 아직 완료되지 않았으면 — 기존 플랜 실행 (replan 경로)
            if (turnState.Plan != null && !turnState.Plan.IsComplete)
            {
                // NeedsReplan 체크
                if (turnState.Plan.NeedsReplan(situation))
                {
                    CaptureStrategicContextOnReplan(turnState);
                    // 교체 전 미실행 액션의 heal/taunt 예약 해제 (일반 경로와 동일)
                    turnState.Plan.Cancel("Replan - situation change (LLM Judge)");
                    Log.Engine.Info($"[LLM Judge] {unitName}: Replanning due to situation change");
                    turnState.Plan = _planner.CreatePlan(situation, turnState);
                    Data.CompanionDialogue.AnnouncePlan(unit, turnState.Plan);
                    TeamBlackboard.Instance.RegisterUnitPlan(unitId, turnState.Plan);
                    CombatReportCollector.Instance.RecordPlan(turnState.Plan);

                    // ★ v3.110.1: Replan 경로 Visual Overlay 갱신 누락 버그 수정 —
                    // LLM Judge 경로에서도 replan 시 오버레이 stale 문제 발생. _pendingWeights는 이번 턴 Scorer 결과 그대로 유지.
                    UI.LLMVisualOverlay.SetContext(unit, turnState.Plan, situation, _pendingWeights?.PriorityTarget ?? -1);
                }
                return ExecuteNextAction(unit, unitName, turnState, situation);
            }

            // ══════════════════════════════════════════════════
            // Phase 0: Team Commander (라운드당 1회)
            // ══════════════════════════════════════════════════
            if (!_commanderStarted && !_scorerStarted && !_judgeStarted
                && !LLMCommander.IsCommanding
                && (Main.Settings?.EnableLLMCombatAI ?? false)
                && (Main.Settings?.EnableLLMCommander ?? true))
            {
                int currentRound = Kingmaker.Game.Instance?.TurnController?.CombatRound ?? 1;
                if (TeamBlackboard.Instance.NeedsCommanderUpdate(currentRound, situation))
                {
                    // 아군 Situations 수집
                    var allySituations = new System.Collections.Generic.List<Situation>(6);
                    allySituations.Add(situation); // 현재 유닛
                    var party = Kingmaker.Game.Instance?.Player?.PartyAndPets;
                    if (party != null)
                    {
                        foreach (var ally in party)
                        {
                            if (ally == null || ally == unit) continue;
                            if (!ally.IsInCombat || ally.LifeState?.IsConscious != true) continue;
                            // TeamBlackboard에 이미 등록된 Situation이 있으면 사용
                            var registeredSit = TeamBlackboard.Instance.GetUnitSituation(ally.UniqueId);
                            if (registeredSit != null)
                                allySituations.Add(registeredSit);
                        }
                    }

                    int enemyCount = situation.Enemies?.Count ?? 0;
                    if (enemyCount > 0 && allySituations.Count > 0)
                    {
                        _commanderStarted = true;
                        _commanderResult = null;
                        MachineSpirit.CoroutineRunner.Start(LLMCommander.Command(
                            allySituations, TeamBlackboard.Instance, enemyCount,
                            result => _commanderResult = result));

                        Log.Engine.Info($"[LLM Commander] {unitName}: Started team commander (round={currentRound}, allies={allySituations.Count})");
                        return ExecutionResult.Waiting("LLM Commander analyzing");
                    }
                    else
                    {
                        // 적 없음 — Commander 스킵
                        TeamBlackboard.Instance.SetCommanderDirective(new CommanderDirective(), currentRound, situation);
                    }
                }
            }

            // Commander 응답 대기
            if (_commanderStarted && LLMCommander.IsCommanding)
            {
                return ExecutionResult.Waiting("LLM Commander processing");
            }

            // Commander 완료 → 결과 저장
            if (_commanderStarted && !LLMCommander.IsCommanding)
            {
                _commanderStarted = false;
                int currentRound = Kingmaker.Game.Instance?.TurnController?.CombatRound ?? 1;
                var directive = _commanderResult ?? new CommanderDirective();
                TeamBlackboard.Instance.SetCommanderDirective(directive, currentRound, situation);
                Log.Engine.Info($"[LLM Commander] {unitName}: {directive} ({LLMCommander.LastCommanderTimeMs}ms)");
            }

            // ══════════════════════════════════════════════════
            // Phase 1: LLM Scorer 시작 — 전투 상태 → 가중치 JSON
            // ★ v3.82.0: 캐시 → Pre-compute → LLM 호출 순서
            // ══════════════════════════════════════════════════
            if (!_scorerStarted && !_judgeStarted && !LLMJudge.IsJudging && !LLMScorer.IsScoring)
            {
                var scorerRole = Analysis.RoleDetector.GetEffectiveRole(unit);
                int enemyCount = situation.Enemies?.Count ?? 0;

                // ★ v3.82.0: Pre-computed 결과 확인 (적 턴 동안 미리 계산)
                if (LLMPreCompute.TryGetPreComputed(unit.UniqueId, out var preWeights))
                {
                    _scorerStarted = true;
                    _pendingWeights = preWeights;
                    Log.Engine.Info($"[LLM Scorer] {unitName}: Pre-computed hit ({preWeights})");
                    // Phase 2 스킵 → Phase 3으로 바로 진행 (다음 프레임)
                }
                // ★ v3.82.0: Semantic cache 확인
                else
                {
                    var cacheHash = LLMScorerCache.ComputeHash(situation, scorerRole);
                    if (LLMScorerCache.TryGet(cacheHash, out var cachedWeights))
                    {
                        _scorerStarted = true;
                        _pendingWeights = cachedWeights;
                        Log.Engine.Info($"[LLM Scorer] {unitName}: Cache hit (hash={cacheHash}, {cachedWeights})");
                    }
                    else
                    {
                        // Cache miss → 일반 LLM 호출
                        _scorerStarted = true;
                        _pendingWeights = null;
                        _lastScorerCacheHash = cacheHash; // ★ 응답 후 캐시 저장용

                        MachineSpirit.CoroutineRunner.Start(LLMScorer.Score(
                            situation, scorerRole.ToString(), enemyCount,
                            weights =>
                            {
                                _pendingWeights = weights;
                                // ★ v3.82.0: 결과를 캐시에 저장
                                if (weights != null)
                                    LLMScorerCache.Store(_lastScorerCacheHash, weights);
                            }));

                        Log.Engine.Info($"[LLM Scorer] {unitName}: Started scoring (enemies={enemyCount})");
                        UI.LLMCombatPanel.ShowAnalyzing(unitName, scorerRole.ToString());

                        return ExecutionResult.Waiting("LLM Scorer analyzing");
                    }
                }
            }

            // ══════════════════════════════════════════════════
            // Phase 2: Scorer 응답 대기
            // ══════════════════════════════════════════════════
            if (LLMScorer.IsScoring)
            {
                return ExecutionResult.Waiting("LLM Scorer processing");
            }

            // Scorer 완료 — 결과 소비 (콜백 누락 안전장치)
            if (_pendingWeights == null && _scorerStarted && !LLMScorer.IsScoring)
            {
                _pendingWeights = LLMScorer.ConsumeResult();
            }

            // ══════════════════════════════════════════════════
            // Phase 3: 후보 생성 + Judge + 실행
            // ══════════════════════════════════════════════════
            if (!_judgeStarted && !LLMJudge.IsJudging)
            {
                // AP 정체 감지 (일반 경로와 동일)
                float currentGameAP = CombatAPI.GetCurrentAP(unit);
                if (turnState.APAtLastPlanStart >= 0)
                {
                    bool apUnchanged = Math.Abs(currentGameAP - turnState.APAtLastPlanStart) < 0.01f;
                    bool noAttack = !turnState.HasAttackedThisTurn;
                    if (apUnchanged && noAttack)
                    {
                        turnState.StagnantPlanCount++;
                        if (turnState.StagnantPlanCount >= 3)
                        {
                            Log.Engine.Warn($"[LLM Judge] {unitName}: Ending turn — {turnState.StagnantPlanCount} stagnant plans");
                            return ExecutionResult.EndTurn("Stagnant AP - no progress");
                        }
                    }
                    else
                    {
                        turnState.StagnantPlanCount = 0;
                    }
                }
                turnState.APAtLastPlanStart = currentGameAP;

                // 후보 플랜 생성 (동기) — ScorerWeights 전달
                var role = Analysis.RoleDetector.GetEffectiveRole(unit);
                var weights = _pendingWeights ?? new ScorerWeights();
                Log.Engine.Info($"[LLM Scorer] {unitName}: Weights={weights} ({LLMScorer.LastScorerTimeMs}ms)");

                _pendingCandidates = CandidatePlanGenerator.Generate(
                    situation, turnState, _planner, role, weights);

                if (_pendingCandidates == null || _pendingCandidates.Count <= 1)
                {
                    // 후보 1개 이하 — Judge 불필요
                    if (_pendingCandidates != null && _pendingCandidates.Count == 1)
                    {
                        var single = _pendingCandidates[0];
                        turnState.Plan = single.Plan;
                        string singleStratLabel = single.Strategy != null
                            ? single.Strategy.Sequence.ToString()
                            : single.Plan?.Priority.ToString() ?? "Unknown";
                        Log.Engine.Info($"[LLM Judge] {unitName}: Single candidate — using directly ({singleStratLabel})");

                        // 패널에 결과 표시 — single candidate라 Judge 호출 없음.
                        // narration: Scorer.Reasoning 우선 사용 (LLM의 진짜 의도)
                        // 없으면 템플릿 폴백
                        string weightsTag = weights.IsDefault ? "Script" : "AI";
                        string singleNarration = !string.IsNullOrEmpty(weights?.Reasoning)
                            ? weights.Reasoning
                            : $"Only one viable strategy — direct execution of {singleStratLabel}.";
                        Log.Engine.Info($"[LLM Scorer] {unitName}: Narration: {singleNarration}");
                        UI.LLMCombatPanel.ShowResult(unitName, role.ToString(),
                            weightsTag, "Plan A",
                            single.Summary ?? singleStratLabel,
                            (float)LLMScorer.LastScorerTimeMs / 1000f,
                            singleNarration);

                        TeamBlackboard.Instance.RegisterUnitPlan(unitId, turnState.Plan);
                        CombatReportCollector.Instance.RecordPlan(turnState.Plan);
                        Data.CompanionDialogue.AnnouncePlan(unit, turnState.Plan);

                        // ★ v3.109.0: 시각 오버레이 갱신 (단일 후보 경로)
                        UI.LLMVisualOverlay.SetContext(unit, turnState.Plan, situation, weights?.PriorityTarget ?? -1);

                        // ★ v3.82.0: Training data context 저장 (v3.84.0: opt-in via Debug tab)
                        if (Main.Settings.EnableTrainingDataCollection)
                            StoreTrainingContext(turnState, unit, situation, role.ToString(), weights, single.Summary ?? singleStratLabel);

                        // ★ v3.110.4: best-turn weights 선정 — 단일 후보 경로도 기록 (이전 누락).
                        TryUpdateBestCombatWeights(weights, single.Strategy);

                        _pendingCandidates = null;
                        return ExecuteNextAction(unit, unitName, turnState, situation);
                    }

                    // 0개 — 일반 플래너 폴백
                    Log.Engine.Info($"[LLM Judge] {unitName}: No candidates — falling back to normal planner");
                    _pendingCandidates = null;
                    return FallbackToNormalPlan(unit, unitId, unitName, turnState, situation);
                }

                // Judge 코루틴 시작 (Confidence 버전)
                _judgeResult = -1;
                _judgeConfidence = default;
                _judgeStarted = true;
                MachineSpirit.CoroutineRunner.Start(LLMJudge.JudgeWithConfidence(
                    _pendingCandidates, situation,
                    role.ToString(),
                    conf =>
                    {
                        _judgeConfidence = conf;
                        _judgeResult = conf.PreferredIndex;
                    }));

                Log.Engine.Info($"[LLM Judge] {unitName}: Started judging {_pendingCandidates.Count} candidates (confidence mode)");
                UI.LLMCombatPanel.ShowEvaluating(unitName, _pendingCandidates.Count);

                return ExecutionResult.Waiting("LLM Judge deciding");
            }

            // Phase 4: Judge 응답 대기
            if (LLMJudge.IsJudging)
            {
                return ExecutionResult.Waiting("LLM Judge processing");
            }

            // Phase 5: Judge 응답 수신 — 신뢰도 블렌딩 또는 단일 선택
            _judgeStarted = false;
            int selected = _judgeResult >= 0 ? _judgeResult : 0;

            if (_pendingCandidates != null && selected < _pendingCandidates.Count)
            {
                // ★ Fuzzy Confidence Blending — sweet spot 0.70~0.95:
                // - 0.95+: 거의 확정 → 우세 플랜 단독 사용 (블렌딩 의미 없음)
                // - 0.70~0.95: 적정 블렌딩 — LLM 의도 살리되 기본값으로 살짝 보정
                // - 0.70 미만: LLM이 확신 없음 → 우세 플랜 단독 사용
                //   (이전: 0.60에서도 블렌딩 → 가중치 희석 → EndTurn 양산 문제)
                float dominantRatio = (_judgeConfidence.IsValid && _judgeConfidence.Ratios != null
                    && _judgeConfidence.Ratios.Length > _judgeConfidence.PreferredIndex)
                    ? _judgeConfidence.Ratios[_judgeConfidence.PreferredIndex]
                    : 1f;

                bool shouldBlend = _judgeConfidence.IsValid
                    && _judgeConfidence.Ratios != null
                    && _judgeConfidence.Ratios.Length >= 2
                    && _pendingCandidates.Count >= 2
                    && dominantRatio >= 0.70f
                    && dominantRatio < 0.95f
                    && _pendingWeights != null && !_pendingWeights.IsDefault;

                TurnPlan finalPlan;
                TurnStrategy finalStrategy;
                string finalSummary;
                string blendLabel;

                if (shouldBlend)
                {
                    float ratioA = _judgeConfidence.Ratios.Length > 0 ? _judgeConfidence.Ratios[0] : 0.5f;
                    float ratioB = _judgeConfidence.Ratios.Length > 1 ? _judgeConfidence.Ratios[1] : 0.5f;

                    // Plan A = LLM weights, Plan B = baseline (default weights)
                    var blendedWeights = ScorerWeights.Blend(_pendingWeights, new ScorerWeights(), ratioA, ratioB);

                    Log.Engine.Info($"[LLM Judge] {unitName}: Blending weights A:{ratioA:F2} B:{ratioB:F2} → {blendedWeights}");

                    // 블렌딩된 가중치로 최종 플랜 생성
                    var blendedCandidates = CandidatePlanGenerator.Generate(
                        situation, turnState, _planner,
                        Analysis.RoleDetector.GetEffectiveRole(unit), blendedWeights, 1);

                    if (blendedCandidates != null && blendedCandidates.Count > 0)
                    {
                        var blended = blendedCandidates[0];
                        finalPlan = blended.Plan;
                        finalStrategy = blended.Strategy;
                        finalSummary = blended.Summary;
                        blendLabel = $"Blended A:{ratioA:F2},B:{ratioB:F2}";
                    }
                    else
                    {
                        // 블렌딩 플랜 생성 실패 → 원래 선택으로 폴백
                        var chosen = _pendingCandidates[selected];
                        finalPlan = chosen.Plan;
                        finalStrategy = chosen.Strategy;
                        finalSummary = chosen.Summary;
                        blendLabel = $"Plan {(char)('A' + selected)} (blend failed)";
                    }
                }
                else
                {
                    // 블렌딩 불필요 — 단일 선택 (기존 동작)
                    var chosen = _pendingCandidates[selected];
                    finalPlan = chosen.Plan;
                    finalStrategy = chosen.Strategy;
                    finalSummary = chosen.Summary;
                    blendLabel = $"Plan {(char)('A' + selected)}";
                }

                turnState.Plan = finalPlan;

                string strategyLabel = finalStrategy != null
                    ? finalStrategy.Sequence.ToString()
                    : finalPlan?.Priority.ToString() ?? "Unknown";
                Log.Engine.Info($"[LLM Judge] {unitName}: {blendLabel} " +
                    $"({strategyLabel}, scorer={LLMScorer.LastScorerTimeMs}ms, judge={LLMJudge.LastJudgeTimeMs}ms)");
                Log.Engine.Info($"[LLM Judge] {unitName}: {finalSummary}");

                // LLMCombatPanel: 결과 표시
                {
                    var panelRole = Analysis.RoleDetector.GetEffectiveRole(unit);
                    string archetypeTag = shouldBlend ? "AI Blended" : "AI";
                    float totalTimeSec = (LLMScorer.LastScorerTimeMs + LLMJudge.LastJudgeTimeMs) / 1000f;
                    UI.LLMCombatPanel.ShowResult(unitName, panelRole.ToString(),
                        archetypeTag, blendLabel, finalSummary, totalTimeSec,
                        _judgeConfidence.Narration);
                }

                _pendingCandidates = null;

                // 플랜 등록
                TeamBlackboard.Instance.RegisterUnitPlan(unitId, turnState.Plan);
                CombatReportCollector.Instance.RecordPlan(turnState.Plan);
                Data.CompanionDialogue.AnnouncePlan(unit, turnState.Plan);

                // ★ v3.109.0: 시각 오버레이 갱신 (Judge 경로)
                UI.LLMVisualOverlay.SetContext(unit, turnState.Plan, situation, _pendingWeights?.PriorityTarget ?? -1);

                // Tactical Narrator
                Diagnostics.TacticalNarrator.Narrate(unit, turnState.Plan, situation, finalStrategy);

                // Machine Spirit feed
                if (CompanionAI_v3.MachineSpirit.MachineSpirit.IsActive)
                {
                    string summary = $"Plan (LLM Scorer+Judge): {turnState.Plan.Priority}, Actions: {turnState.Plan.RemainingActionCount}";
                    CompanionAI_v3.MachineSpirit.GameEventCollector.AddTurnPlanSummary(unitName, summary);
                }

                // ★ v3.82.0: Training data context 저장 (v3.84.0: opt-in via Debug tab)
                if (Main.Settings.EnableTrainingDataCollection)
                {
                    var trainRole = Analysis.RoleDetector.GetEffectiveRole(unit);
                    StoreTrainingContext(turnState, unit, situation, trainRole.ToString(), _pendingWeights, finalSummary);
                }

                // ★ v3.110.4: Tactical Memory — best-turn weights 선정으로 변경.
                // 이전에는 마지막 non-default weights를 유지했으나, 후반 cleanup 턴이 덮어써서 학습 신호 왜곡.
                TryUpdateBestCombatWeights(_pendingWeights, finalStrategy);

                return ExecuteNextAction(unit, unitName, turnState, situation);
            }

            // Judge 결과 유효하지 않음 — 일반 플래너 폴백
            Log.Engine.Warn($"[LLM Judge] {unitName}: Invalid judge result ({_judgeResult}) — falling back to normal planner");
            _pendingCandidates = null;
            return FallbackToNormalPlan(unit, unitId, unitName, turnState, situation);
        }

        /// <summary>
        /// ★ Phase 3: LLM Judge 실패 시 일반 TurnPlanner 경로로 폴백
        /// </summary>
        private ExecutionResult FallbackToNormalPlan(
            BaseUnitEntity unit, string unitId, string unitName,
            TurnState turnState, Situation situation)
        {
            _profilerStopwatch.Restart();

            turnState.Plan = _planner.CreatePlan(situation, turnState);
            Data.CompanionDialogue.AnnouncePlan(unit, turnState.Plan);
            TeamBlackboard.Instance.RegisterUnitPlan(unitId, turnState.Plan);
            CombatReportCollector.Instance.RecordPlan(turnState.Plan);

            var narratorStrategy = turnState.GetContext<TurnStrategy>(
                StrategicContextKeys.TurnStrategyKey, default(TurnStrategy));
            Diagnostics.TacticalNarrator.Narrate(unit, turnState.Plan, situation, narratorStrategy);

            if (CompanionAI_v3.MachineSpirit.MachineSpirit.IsActive)
            {
                string summary = $"Plan: {turnState.Plan.Priority}, Actions: {turnState.Plan.RemainingActionCount}";
                CompanionAI_v3.MachineSpirit.GameEventCollector.AddTurnPlanSummary(unitName, summary);
            }

            _profilerStopwatch.Stop();
            _totalPlanMs += _profilerStopwatch.ElapsedMilliseconds;

            return ExecuteNextAction(unit, unitName, turnState, situation);
        }

        /// <summary>
        /// ★ LLM Scorer + Judge 상태 초기화
        /// </summary>
        private static void ResetLLMJudgeState()
        {
            _judgeStarted = false;
            _judgeResult = -1;
            _judgeConfidence = default;
            _pendingCandidates = null;
            LLMJudge.Reset();

            // ★ LLM Scorer 상태 초기화
            _scorerStarted = false;
            _pendingWeights = null;
            _lastScorerCacheHash = 0;
            LLMScorer.Reset();
            TargetScorer.ClearActiveTurnState();

            // ★ Commander 상태 초기화
            _commanderStarted = false;
            _commanderResult = null;
            LLMCommander.Reset();
        }

        /// <summary>
        /// ★ v3.110.4: 전투 턴별 best-turn score로 dominant weights 선정.
        /// 이전 (~v3.110.3): 마지막 non-default turn weights → 후반 cleanup 턴 편향 문제.
        /// 현재: ExpectedKills + ExpectedTotalDamage 기반 turn score, 최고 점수 턴의 weights를 dominant로.
        /// 공식은 CandidatePlanGenerator의 utility 공식과 동일 (일관성).
        /// TacticalMemory에 기록되는 "이 적 구성에 효과적이었던 weights" 학습 신호를 의미 있게 만듦.
        /// </summary>
        private static void TryUpdateBestCombatWeights(ScorerWeights weights, TurnStrategy strategy)
        {
            if (weights == null || weights.IsDefault) return;

            float turnScore = 100f;
            if (strategy != null)
            {
                if (strategy.ExpectedKills > 0) turnScore += strategy.ExpectedKills * 40f;
                turnScore += strategy.ExpectedTotalDamage * 0.1f;
            }

            if (turnScore > _combatBestTurnScore)
            {
                _combatBestTurnScore = turnScore;
                _combatDominantWeights = weights;
                Log.Engine.Debug($"[TacticalMemory] Best-turn weights updated: score={turnScore:F0} {weights}");
            }
        }

        /// <summary>
        /// ★ v3.82.0: Training data context를 TurnState에 저장.
        /// OnTurnEnd에서 TrainingDataCollector.RecordTurn() 호출 시 사용.
        /// </summary>
        private static void StoreTrainingContext(
            TurnState turnState, Kingmaker.EntitySystem.Entities.BaseUnitEntity unit,
            Situation situation, string roleName, ScorerWeights weights, string planSummary)
        {
            if (turnState == null) return;

            try
            {
                string compactState = CompactBattlefieldEncoder.Encode(unit, situation, roleName);
                turnState.SetContext(StrategicContextKeys.TrainingCompactState, compactState);
                turnState.SetContext(StrategicContextKeys.TrainingRole, roleName);
                turnState.SetContext(StrategicContextKeys.TrainingPlanSummary, planSummary ?? "");
                // ScorerWeights를 전용 훈련 키로도 저장 (replan에서 LLM_ScorerWeights가 덮어써질 수 있으므로)
                if (weights != null)
                    turnState.SetContext("TrainingWeights", weights);
            }
            catch (System.Exception ex)
            {
                Log.Engine.Error(ex, $"[TrainingData] StoreTrainingContext failed");
            }
        }

        #endregion

        #region ProcessTurn Sub-Methods (v3.5.36)

        /// <summary>
        /// ★ v3.5.36: 턴 시작 전 검증 및 준비
        /// - 새 턴 시 stale 데이터 정리
        /// - AP=0 안전장치
        /// </summary>
        /// <returns>null이면 계속 진행, ExecutionResult면 즉시 반환</returns>
        private ExecutionResult ValidateAndPrepare(BaseUnitEntity unit, string unitId, string unitName, out TurnState turnState)
        {
            turnState = null;

            // 새 턴 시작 시 이전 턴의 stale 데이터 정리
            if (IsGameTurnStart(unit))
            {
                _turnStates.Remove(unitId);
            }

            // 턴 상태 가져오기 또는 생성
            turnState = GetOrCreateTurnState(unit);

            // AP=0이고 이미 행동했으면 안전장치로 턴 종료
            float currentMP = CombatAPI.GetCurrentMP(unit);
            float gameAP = CombatAPI.GetCurrentAP(unit);
            if (gameAP <= 0 && turnState.ActionCount > 0)
            {
                // 플랜에 Move가 남아있고 MP가 있으면 계속 진행 (Move는 AP 안 씀)
                var pendingAction = turnState.Plan?.PeekNextAction();
                if (pendingAction?.Type == ActionType.Move && currentMP > 0)
                {
                    Log.Engine.Info($"[Orchestrator] {unitName}: AP=0 but Move pending with MP={currentMP:F1} - continuing");
                }
                // ★ v3.5.88: 0 AP 공격이 있으면 계속 진행 (Break Through → Slash 등)
                // ★ v3.9.10: 단순 존재 확인이 아닌 사거리 도달 가능성까지 검증
                // 0 AP 공격이 있어도 MP로 도달 불가하면 무한 이동 루프 방지를 위해 턴 종료
                else if (CombatAPI.HasZeroAPAttack(unit) && CombatAPI.CanAnyZeroAPAttackReachEnemy(unit, currentMP))
                {
                    Log.Engine.Info($"[Orchestrator] {unitName}: AP=0 but 0 AP attacks reachable (MP={currentMP:F1}) - continuing");
                }
                else
                {
                    Log.Engine.Info($"[Orchestrator] {unitName}: Game AP=0 with {turnState.ActionCount} actions done - ending turn");
                    return ExecutionResult.EndTurn("No AP remaining");
                }
            }

            // 안전 체크: 최대 행동 수
            if (turnState.HasReachedMaxActions)
            {
                Log.Engine.Warn($"[Orchestrator] {unitName}: Max actions reached ({TurnState.MaxActionsPerTurn})");
                return ExecutionResult.EndTurn("Max actions reached");
            }

            // 안전 체크: 연속 실패 횟수
            if (turnState.ConsecutiveFailures >= GameConstants.MAX_CONSECUTIVE_FAILURES)
            {
                // ★ v3.8.92: AP 남아있고 폴백 재계획 여유 있으면 리셋 후 재시도
                float currentAPForReset = CombatAPI.GetCurrentAP(unit);
                if (currentAPForReset > 0 && turnState.FallbackReplanCount < GameConstants.MAX_FALLBACK_REPLANS)
                {
                    turnState.FallbackReplanCount++;
                    turnState.ConsecutiveFailures = 0;
                    turnState.Plan?.Cancel($"Consecutive failure reset #{turnState.FallbackReplanCount}");
                    Log.Engine.Info($"[Orchestrator] {unitName}: Consecutive failures reset - fallback replan #{turnState.FallbackReplanCount} (AP={currentAPForReset:F1})");
                    // null 반환 = 검증 통과 → CreateOrUpdatePlan에서 IsComplete=true → 새 계획
                }
                else
                {
                    Log.Engine.Warn($"[Orchestrator] {unitName}: Too many consecutive failures, no recovery left (FallbackReplans={turnState.FallbackReplanCount})");
                    return ExecutionResult.EndTurn("Too many failures");
                }
            }

            return null;  // 검증 통과
        }

        /// <summary>
        /// ★ v3.5.36: 이전 명령 완료 대기
        /// </summary>
        /// <returns>null이면 계속 진행, ExecutionResult면 즉시 반환</returns>
        private ExecutionResult WaitForPendingCommands(BaseUnitEntity unit, string unitName, TurnState turnState)
        {
            if (!CombatAPI.IsReadyForNextAction(unit))
            {
                turnState.WaitCount++;
                if (turnState.WaitCount > GameConstants.COMMAND_WAIT_TIMEOUT_FRAMES)
                {
                    Log.Engine.Warn($"[Orchestrator] {unitName}: Wait timeout ({turnState.WaitCount} frames) - forcing end turn");
                    turnState.WaitCount = 0;
                    return ExecutionResult.EndTurn("Wait timeout");
                }
                Log.Engine.Debug($"[Orchestrator] {unitName}: Waiting for previous command to complete (wait={turnState.WaitCount})");
                return ExecutionResult.Waiting("Command in progress");
            }
            turnState.WaitCount = 0;  // 대기 성공 시 초기화
            return null;  // 대기 완료
        }

        /// <summary>
        /// ★ v3.5.36: 라운드 변경 감지 및 알림
        /// </summary>
        private void NotifyRoundChangeIfNeeded()
        {
            var turnController = Kingmaker.Game.Instance?.TurnController;
            if (turnController != null)
            {
                int currentRound = turnController.CombatRound;
                if (_lastProcessedRound != currentRound)
                {
                    Log.Engine.Info($"[Orchestrator] Round changed: {_lastProcessedRound} → {currentRound}");

                    // ★ v3.20.0: [CombatReport] 전투 최초 시작 감지
                    if (_lastProcessedRound == -1)
                    {
                        CombatReportCollector.Instance.OnCombatStart();

                        // ★ Tactical Memory: 전투 시작 시 유사 적 구성 기억 회상
                        if (Main.Settings?.EnableTacticalMemory ?? true)
                        {
                            try
                            {
                                var enemies = GetCombatEnemiesForMemory();
                                if (enemies != null && enemies.Count > 0)
                                {
                                    var memories = TacticalMemory.Recall(enemies, 2);
                                    if (memories.Count > 0)
                                    {
                                        string memoryContext = TacticalMemory.FormatForPrompt(memories);
                                        TeamBlackboard.Instance.TacticalMemoryContext = memoryContext;
                                        Log.Engine.Info($"[TacticalMemory] Recalled {memories.Count} memories for this combat");
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Log.Engine.Error(ex, $"[TacticalMemory] Recall failed");
                            }
                        }
                    }

                    TeamBlackboard.Instance.OnRoundStart(currentRound);
                    _lastProcessedRound = currentRound;
                }
            }
        }

        // ★ v3.9.04: CreateOrUpdatePlan() 제거 — AnalyzePhase() + PlanAndExecutePhase()로 분리
        // 스터터링 방지: Analyze와 Plan+Execute를 별도 프레임에서 실행

        /// <summary>
        /// ★ v3.5.36: 다음 행동 실행 및 결과 처리
        /// </summary>
        private ExecutionResult ExecuteNextAction(BaseUnitEntity unit, string unitName, TurnState turnState, Situation situation)
        {
            // ★ v3.9.28: skipCount — Continue 결과 시 즉시 다음 액션 실행 (프레임 낭비 방지)
            // 예: Move가 이미 목적지에 있어 스킵 → 바로 Attack 실행
            const int maxSkips = 3;  // 무한루프 방지
            int skipCount = 0;

        executeNextAction:
            // 다음 행동 가져오기
            var nextAction = turnState.Plan.GetNextAction();

            if (nextAction == null)
            {
                // ★ v3.9.06: 빈 큐 EndTurn 안전 검증 — AP 남아있으면 1회 안전 재계획
                float remainingAP = CombatAPI.GetCurrentAP(unit);
                if (remainingAP > 0 && turnState.EmptyPlanEndCount == 0)
                {
                    turnState.EmptyPlanEndCount++;
                    turnState.Plan?.Cancel("Safety replan: AP remaining after plan complete");
                    Log.Engine.Warn($"[Orchestrator] {unitName}: Plan empty but AP={remainingAP:F1} remaining — safety replan #{turnState.EmptyPlanEndCount}");
                    return ExecutionResult.Continue();
                }

                if (remainingAP > 0)
                    Log.Engine.Warn($"[Orchestrator] {unitName}: EndTurn with AP={remainingAP:F1} remaining (safety replan exhausted)");
                else
                    Log.Engine.Info($"[Orchestrator] {unitName}: No more actions in plan");

                return ExecutionResult.EndTurn("Plan complete");
            }

            // 이동 차단 턴(반복 이동 설정 실패)에는 잔여 Move 를 dispatch 하지 않고 스킵 —
            // CanMove=false 미러를 우회해 Move 를 만든 플래너가 있어도 SetupMovement 재실패 사이클을 막는다.
            if (nextAction.Type == ActionType.Move && turnState.MovementBlockedThisTurn)
            {
                Log.Engine.Info($"[Orchestrator] {unitName}: Skipping Move — movement blocked this turn after repeated setup failures");
                if (++skipCount <= maxSkips) goto executeNextAction;
                return ExecutionResult.Continue();
            }

            // ★ v3.8.48: 실행 시간 측정
            _profilerStopwatch.Restart();

            // 행동 실행
            Log.Engine.Info($"[Orchestrator] {unitName}: Executing {nextAction}");
            var result = _executor.Execute(nextAction, situation);

            // ★ v3.8.48: 실행 시간 기록 + 10턴마다 평균 출력
            _profilerStopwatch.Stop();
            _totalExecuteMs += _profilerStopwatch.ElapsedMilliseconds;
            _profilerTurnCount++;
            if (_profilerTurnCount % 10 == 0)
            {
                Log.Engine.Info($"[Profiler] Last {_profilerTurnCount} turns avg: " +
                    $"Analyze={_totalAnalyzeMs / _profilerTurnCount}ms, " +
                    $"Plan={_totalPlanMs / _profilerTurnCount}ms, " +
                    $"Execute={_totalExecuteMs / _profilerTurnCount}ms");
            }

            // 결과 기록
            // ★ v3.9.78: WeaponSwitch 성공 판정
            // Waiting = 실제 전환 실행됨 → GameCommand 처리 대기 (다음 프레임 fresh 분석)
            // Continue = "already on target set" 스킵 (전환 불필요, 즉시 다음 액션)
            bool success = result.Type == ResultType.CastAbility || result.Type == ResultType.MoveTo
                || (nextAction.Type == ActionType.WeaponSwitch &&
                    (result.Type == ResultType.Waiting || result.Type == ResultType.Continue));
            turnState.RecordAction(nextAction, success);

            // ★ v3.20.0: [CombatReport] 시점3 — 실행 결과 기록
            CombatReportCollector.Instance.RecordExecution(nextAction, result, success);

            // 능력 사용 추적
            TrackAbilityUsage(unit, nextAction, success);

            // ★ v3.8.86: 그룹 실패 처리 (기존 HandleExecutionFailure 호출 전)
            if (result.Type == ResultType.Failure && nextAction.GroupTag != null)
            {
                if (nextAction.FailurePolicy == GroupFailurePolicy.SkipRemainingInGroup)
                {
                    turnState.Plan.FailGroup(nextAction.GroupTag);
                    Log.Engine.Info($"[Orchestrator] {unitName}: Group '{nextAction.GroupTag}' failed — remaining actions purged");
                }
                // ContinueGroup은 아무것도 안 함 (그룹 내 다른 액션 계속 실행)
            }

            // ★ v3.8.86: 성공 시 전략 컨텍스트 캡처 (재계획 대비)
            if (success && nextAction.GroupTag != null)
            {
                CaptureStrategicContext(turnState, nextAction);
            }

            // 실패 처리
            if (result.Type == ResultType.Failure)
            {
                // ★ v3.11.2: 실패 시 예약 해제 — stale reservation 방지
                ReleaseReservationsOnFailure(nextAction);

                return HandleExecutionFailure(unitName, turnState, result);
            }

            // ★ v3.9.28: Continue 결과 시 즉시 다음 액션 실행 (Move 스킵 등)
            // 2-Phase 분산 재진입 없이 같은 프레임에서 다음 액션으로 진행
            if (result.Type == ResultType.Continue && ++skipCount <= maxSkips)
            {
                goto executeNextAction;
            }

            return result;
        }

        /// <summary>
        /// ★ v3.5.36: 능력 사용 추적
        /// </summary>
        private void TrackAbilityUsage(BaseUnitEntity unit, PlannedAction action, bool success)
        {
            if (action.Ability == null) return;

            if (success)
            {
                AbilityUsageTracker.MarkUsed(unit.UniqueId, action.Ability);

                // 타겟이 있는 경우 타겟별 추적도 (공격 제외)
                var targetEntity = action.Target?.Entity as BaseUnitEntity;
                if (targetEntity != null && action.Type != ActionType.Attack)
                {
                    AbilityUsageTracker.MarkUsedOnTarget(unit.UniqueId, action.Ability, targetEntity.UniqueId);
                }
            }
            else
            {
                AbilityUsageTracker.MarkFailed(unit.UniqueId, action.Ability);
            }
        }

        /// <summary>
        /// ★ v3.8.86: 성공한 그룹 액션의 전략 컨텍스트 저장
        /// 재계획 시 이전 계획의 의도를 새 계획에 전달
        /// </summary>
        private void CaptureStrategicContext(TurnState turnState, PlannedAction action)
        {
            // 킬 시퀀스 진행 추적
            if (action.GroupTag.StartsWith(PlannedAction.GROUP_KILL_SEQUENCE))
            {
                string targetId = action.GroupTag.Substring(PlannedAction.GROUP_KILL_SEQUENCE.Length);
                turnState.SetContext(StrategicContextKeys.KillSequenceTargetId, targetId);
            }

            // 콤보 전제 추적
            if (action.GroupTag.StartsWith(PlannedAction.GROUP_COMBO))
            {
                turnState.SetContext(StrategicContextKeys.ComboPrereqApplied, true);
                // 콤보 후속 GUID 저장 (GroupTag에서 추출)
                string abilityGuid = action.GroupTag.Substring(PlannedAction.GROUP_COMBO.Length);
                turnState.SetContext(StrategicContextKeys.ComboFollowUpGuid, abilityGuid);
                var targetEntity = action.Target?.Entity as BaseUnitEntity;
                if (targetEntity != null)
                    turnState.SetContext(StrategicContextKeys.ComboTargetId, targetEntity.UniqueId);
            }
        }

        /// <summary>
        /// ★ v3.8.86: 재계획 전 실행 이력에서 전략 컨텍스트 추출
        /// NeedsReplan/FallbackReplan에 의한 재계획 직전에 호출
        /// </summary>
        private void CaptureStrategicContextOnReplan(TurnState turnState)
        {
            if (turnState?.ExecutedActions == null) return;

            // 공격 성공 이력이 있으면 DeferredRetreat 힌트
            foreach (var action in turnState.ExecutedActions)
            {
                if (action.WasSuccessful == true && action.Type == ActionType.Attack)
                {
                    turnState.SetContext(StrategicContextKeys.DeferredRetreat, true);
                    break;
                }
            }
        }

        /// <summary>
        /// ★ v3.8.92: 실행 실패 처리 — 3-tier 에러 분류 활성화 + 폴백 재계획
        /// 기존: Recoverable + 큐 남음 → Continue, 그 외 → EndTurn
        /// 변경: RequiresReplan 티어 활성화, 큐 비었어도 AP 남으면 재계획 시도
        /// </summary>
        private ExecutionResult HandleExecutionFailure(string unitName, TurnState turnState, ExecutionResult result)
        {
            var errorType = ExecutionErrorTypeExtensions.ParseFromReason(result.Reason);

            // Tier 3 (300+): 턴 종료 필수 (AP 없음 등)
            if (errorType.RequiresEndTurn())
            {
                Log.Engine.Info($"[Orchestrator] {unitName}: EndTurn-class failure ({errorType}: {result.Reason})");
                turnState.Plan?.Cancel("EndTurn failure");
                return ExecutionResult.EndTurn($"Execution failed: {result.Reason}");
            }

            // Tier 1 (100-199): 회복 가능 — 큐에 남은 액션 있으면 스킵
            if (errorType.IsRecoverable() && turnState.Plan?.RemainingActionCount > 0)
            {
                Log.Engine.Warn($"[Orchestrator] {unitName}: Recoverable failure ({errorType}: {result.Reason}) - skipping to next action");
                return ExecutionResult.Continue();
            }

            // Tier 2 (200-299) 또는 Tier 1이지만 큐 비었음: 폴백 재계획 시도
            // 조건: AP > 0 AND 재계획 횟수 제한 이내
            float currentAP = CombatAPI.GetCurrentAP(turnState.Unit);
            if (currentAP > 0 && turnState.FallbackReplanCount < GameConstants.MAX_FALLBACK_REPLANS)
            {
                turnState.FallbackReplanCount++;
                turnState.ConsecutiveFailures = 0;  // 재계획 시 실패 카운터 리셋
                // ★ v3.8.86: 재계획 전 전략 컨텍스트 캡처
                CaptureStrategicContextOnReplan(turnState);
                turnState.Plan?.Cancel($"Fallback replan #{turnState.FallbackReplanCount} ({errorType}: {result.Reason})");

                Log.Engine.Info($"[Orchestrator] {unitName}: Fallback replan #{turnState.FallbackReplanCount} triggered ({errorType}: {result.Reason}) - AP={currentAP:F1}");
                return ExecutionResult.Continue();  // → 다음 ProcessTurn에서 IsComplete=true → 새 계획 생성
            }

            // 모든 복구 경로 소진 → 턴 종료
            Log.Engine.Warn($"[Orchestrator] {unitName}: All recovery paths exhausted ({errorType}: {result.Reason}, FallbackReplans={turnState.FallbackReplanCount}) - ending turn");
            turnState.Plan?.Cancel("All recovery exhausted");
            return ExecutionResult.EndTurn($"Execution failed: {result.Reason}");
        }

        /// <summary>
        /// 이동 설정 실패 통지 — CustomBehaviourTree.SetupMovement가 목적지를 게임 이동 변형
        /// (UnitMoveVariants)으로 변환하지 못했을 때 호출.
        /// MoveTo 결과는 dispatch 시점에 RecordAction(success=true)으로 선기록되므로,
        /// 실제 미실행 상태를 회수(WasSuccessful/HasEvacuatedThisTurn 롤백)하고 플랜을 취소해
        /// 다음 틱에 재계획한다. 기존 '즉시 턴 종료'는 AP 전량 미사용 턴 사멸을 유발했음.
        ///
        /// 수렴 보장은 전용 카운터 TurnState.MoveSetupFailCount 로 한다 — ConsecutiveFailures 는
        /// 위 선기록(success=true)이 매 사이클 0 으로 리셋해 이 경로에서 절대 상한에 닿지 않고,
        /// StagnantPlanCount 는 이미 공격한 턴에는 세지 않는다(둘 다 이 루프의 가드가 아님).
        ///   1회 실패: 플랜 취소 → 재계획(이동 허용 — 다른 목적지/행동이 성공할 수 있음)
        ///   MOVE_SETUP_FAILURES_BLOCK_MOVEMENT 회: MovementBlockedThisTurn=true → 이후 재계획은 이동 없이
        ///     (Analyzer 가 CanMove=false 미러, ExecuteNextAction 이 잔여 Move 스킵) → 제자리에서 남은 AP 사용
        ///   MAX_MOVE_SETUP_FAILURES 회: 차단 후에도 실패(비정상) → false 반환 → 호출자가 턴 종료
        /// </summary>
        /// <returns>true = 재계획 예약됨(호출자는 Running 유지), false = 턴 종료해야 함(상태 없음 또는 하드 상한)</returns>
        public bool NotifyMoveSetupFailed(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            if (!_turnStates.TryGetValue(unit.UniqueId, out var turnState) || turnState == null) return false;

            RollbackLastMoveRecord(turnState);

            turnState.MoveSetupFailCount++;
            turnState.Plan?.Cancel("Move setup failed (destination not reachable/standable)");

            if (turnState.MoveSetupFailCount >= GameConstants.MAX_MOVE_SETUP_FAILURES)
            {
                Log.Engine.Warn($"[Orchestrator] {unit.CharacterName}: Move setup failed {turnState.MoveSetupFailCount}x this turn " +
                    $"(hard cap {GameConstants.MAX_MOVE_SETUP_FAILURES}) — ending turn");
                return false;
            }

            if (turnState.MoveSetupFailCount >= GameConstants.MOVE_SETUP_FAILURES_BLOCK_MOVEMENT)
            {
                turnState.MovementBlockedThisTurn = true;
                Log.Engine.Warn($"[Orchestrator] {unit.CharacterName}: Move setup failed {turnState.MoveSetupFailCount}x — " +
                    "movement blocked for the rest of this turn, replanning without movement");
                return true;
            }

            Log.Engine.Warn($"[Orchestrator] {unit.CharacterName}: Move setup failed — cancelling plan for replan " +
                $"(setup failures={turnState.MoveSetupFailCount}/{GameConstants.MOVE_SETUP_FAILURES_BLOCK_MOVEMENT} before movement block)");
            return true;
        }

        /// <summary>
        /// 실행되지 않은 마지막 Move 의 선기록 회수 — RecordAction(success=true) 이 남긴
        /// WasSuccessful/HasEvacuatedThisTurn/HasMovedThisTurn/MoveCount 를 실제 상태(미이동)로 되돌린다.
        /// 마지막 Move 가 실패한 그 Move 인 것은 호출 순서가 보장: ExecuteNextAction 이 MoveTo 를 반환하면
        /// 같은 틱에 다른 액션 없이 decision node 의 SetupMovement 로 이어진다.
        /// </summary>
        private static void RollbackLastMoveRecord(TurnState turnState)
        {
            PlannedAction failedMove = null;
            for (int i = turnState.ExecutedActions.Count - 1; i >= 0; i--)
            {
                if (turnState.ExecutedActions[i].Type != ActionType.Move) continue;
                failedMove = turnState.ExecutedActions[i];
                break;
            }
            if (failedMove == null) return;

            failedMove.WasSuccessful = false;

            // 실패한 대피는 대피로 치지 않음 — 재계획에서 재시도 허용 (HasEvacuatedThisTurn 게이트 오염 방지)
            if (failedMove.IsEvacuationMove)
                turnState.HasEvacuatedThisTurn = false;

            // 이동 플래그 재계산 — 이 Move 외 성공 이동이 없으면 롤백
            bool anyOtherSuccessfulMove = turnState.ExecutedActions.Any(a =>
                !ReferenceEquals(a, failedMove) && a.Type == ActionType.Move && a.WasSuccessful == true);
            if (!anyOtherSuccessfulMove)
                turnState.HasMovedThisTurn = false;
            if (turnState.MoveCount > 0)
                turnState.MoveCount--;
        }

        /// <summary>
        /// ★ v3.11.2: 행동 실패 시 TeamBlackboard 예약 해제
        /// 도발 또는 힐 액션이 실패하면 다른 유닛이 해당 타겟을 예약할 수 있도록 해제
        /// - 힐: action.Target == 예약 대상 (동일)
        /// - 도발: action.Target ≠ 예약 대상 (self/ally/point) → ReservedTarget 사용
        /// </summary>
        private void ReleaseReservationsOnFailure(PlannedAction action)
        {
            if (action == null) return;

            if (action.Type == ActionType.Heal)
            {
                var healTarget = action.Target?.Entity as BaseUnitEntity;
                if (healTarget != null)
                    TeamBlackboard.Instance.ReleaseHeal(healTarget);
            }
            else if (action.ReservedTarget != null)
            {
                // 도발: 예약 대상은 NearestEnemy이므로 ReservedTarget 필드 사용
                TeamBlackboard.Instance.ReleaseTaunt(action.ReservedTarget);
            }
        }

        #endregion

        #region Turn State Management

        /// <summary>
        /// 유닛의 턴 상태 가져오기 또는 생성
        /// </summary>
        private TurnState GetOrCreateTurnState(BaseUnitEntity unit)
        {
            string unitId = unit.UniqueId;

            // 기존 상태 확인
            if (_turnStates.TryGetValue(unitId, out var state))
            {
                // ★ 게임 턴 시스템 기반으로 새 턴인지 확인
                if (IsNewTurn(state, unit))
                {
                    // 새 턴이면 새로 생성
                    float currentAP = CombatAPI.GetCurrentAP(unit);
                    float currentMP = CombatAPI.GetCurrentMP(unit);

                    state = new TurnState(unit, currentAP, currentMP);
                    _turnStates[unitId] = state;

                    Log.Engine.Info($"[Orchestrator] New turn state for {unit.CharacterName}: AP={currentAP:F1}, MP={currentMP:F1}");
                }
                else
                {
                    // ★ v3.0.77: 게임 AP 표시 (TurnState.RemainingAP는 레거시)
                    float gameAP = CombatAPI.GetCurrentAP(unit);
                    Log.Engine.Debug($"[Orchestrator] Continuing turn for {unit.CharacterName}: AP={gameAP:F1} (game)");
                }
            }
            else
            {
                // 처음 보는 유닛
                float currentAP = CombatAPI.GetCurrentAP(unit);
                float currentMP = CombatAPI.GetCurrentMP(unit);

                state = new TurnState(unit, currentAP, currentMP);
                _turnStates[unitId] = state;

                Log.Engine.Info($"[Orchestrator] New turn state for {unit.CharacterName}: AP={currentAP:F1}, MP={currentMP:F1}");
            }

            _currentUnitId = unitId;
            return state;
        }

        /// <summary>
        /// 새 턴인지 확인 (게임 턴 시스템 기반)
        /// ★ v3.0: 프레임 기반에서 게임 턴 시스템 기반으로 변경
        /// ★ v3.0.76: AP 기반 감지 제거, 게임의 Initiative 시스템 활용
        /// </summary>
        private bool IsNewTurn(TurnState state, BaseUnitEntity unit)
        {
            // 1. 게임의 현재 턴 유닛 확인
            var turnController = Kingmaker.Game.Instance?.TurnController;
            if (turnController == null)
            {
                // 턴 컨트롤러가 없으면 폴백: 프레임 기반 (10초 타임아웃)
                int framesSince = UnityEngine.Time.frameCount - state.TurnStartFrame;
                return framesSince > 600;
            }

            // 2. 현재 턴 유닛이 다른 유닛이면 새 턴이 아님 (아직 이 유닛 턴 안 옴)
            var currentTurnUnit = turnController.CurrentUnit as BaseUnitEntity;
            if (currentTurnUnit == null || currentTurnUnit.UniqueId != unit.UniqueId)
            {
                // 다른 유닛의 턴인데 왜 여기로 왔지? → 새 턴 처리
                Log.Engine.Debug($"[Orchestrator] CurrentTurnUnit mismatch: {currentTurnUnit?.CharacterName ?? "null"} vs {unit.CharacterName}");
                return true;
            }

            // 3. 라운드가 바뀌었으면 새 턴
            int currentRound = turnController.CombatRound;
            if (state.CombatRound > 0 && state.CombatRound != currentRound)
            {
                Log.Engine.Debug($"[Orchestrator] Combat round changed: {state.CombatRound} → {currentRound}");
                return true;
            }

            // ★ v3.0.76: AP 기반 감지 완전 제거
            // CombatRound가 같으면 같은 턴 (버프로 인한 AP 증가와 무관)
            // Note: LastTurn은 GameRound 기반이라 CombatRound와 비교 불가
            return false;
        }

        /// <summary>
        /// ★ v3.0.70: 게임의 새 턴 시작인지 확인 (pendingEndTurn 클리어용)
        /// ★ v3.0.76: AP 기반 감지 제거, CombatRound 기반으로 변경
        /// TurnState 없이도 판단 가능해야 함
        /// </summary>
        private bool IsGameTurnStart(BaseUnitEntity unit)
        {
            // 게임의 현재 턴 유닛 확인
            var turnController = Kingmaker.Game.Instance?.TurnController;
            if (turnController == null) return false;

            var currentTurnUnit = turnController.CurrentUnit as BaseUnitEntity;
            if (currentTurnUnit == null || currentTurnUnit.UniqueId != unit.UniqueId)
            {
                return false;  // 이 유닛의 턴이 아님
            }

            // 이 유닛의 턴인데, TurnState가 없으면 새 턴 시작
            if (!_turnStates.TryGetValue(unit.UniqueId, out var state))
            {
                return true;  // TurnState 없음 = 새 턴
            }

            // ★ v3.0.76: CombatRound가 바뀌었으면 새 턴
            int currentRound = turnController.CombatRound;
            if (state.CombatRound > 0 && state.CombatRound != currentRound)
            {
                return true;  // 새 라운드 = 새 턴
            }

            // AP 기반 감지 제거 - 버프로 인한 AP 증가 오탐 방지
            // CombatRound가 같으면 같은 턴
            return false;
        }

        /// <summary>
        /// ★ v3.0.76: 턴 시작 시 호출 (TurnEventHandler에서)
        /// 게임의 ITurnStartHandler 이벤트로 호출됨
        /// </summary>
        public void OnTurnStart(BaseUnitEntity unit)
        {
            if (unit == null) return;

            string unitId = unit.UniqueId;

            // 이전 턴 상태 정리
            _turnStates.Remove(unitId);
            _suspendedTurnStates.Remove(unitId);

            ResetForTurnStart(unitId);
            Log.Engine.Info($"[Orchestrator] Turn started for {unit.CharacterName} (via event)");
        }

        /// <summary>
        /// 추가 턴(쳐부숴라 등) 시작. 게임이 AP/MP 와 재사용 대기를 새로 주므로 행동 기록도 새로 시작해야 한다.
        /// </summary>
        public void OnInterruptTurnStart(BaseUnitEntity unit)
        {
            if (unit == null) return;

            string unitId = unit.UniqueId;
            if (_turnStates.TryGetValue(unitId, out var ownTurn))
            {
                _suspendedTurnStates[unitId] = ownTurn;
                _turnStates.Remove(unitId);
            }

            ResetForTurnStart(unitId);
            Log.Engine.Info($"[Orchestrator] Extra turn started for {unit.CharacterName}");
        }

        /// <summary>
        /// 추가 턴 종료. 게임은 이때 일반 턴 종료 이벤트를 보내지 않으므로 여기서 상태를 지우지 않으면
        /// 같은 라운드의 다음 턴이 이전 행동 기록을 이어받는다.
        /// </summary>
        public void OnInterruptTurnEnd(BaseUnitEntity unit)
        {
            if (unit == null) return;

            string unitId = unit.UniqueId;
            if (_turnStates.TryGetValue(unitId, out var state))
            {
                Log.Engine.Info($"[Orchestrator] Extra turn ended for {unit.CharacterName}: {state}");
                RecordTurnReport(unit, state);
                _turnStates.Remove(unitId);
            }

            if (_suspendedTurnStates.TryGetValue(unitId, out var ownTurn))
            {
                _turnStates[unitId] = ownTurn;
                _suspendedTurnStates.Remove(unitId);
            }

            // 중단됐던 턴은 시작 이벤트 없이 이어진다. 그 사이 위치와 전황이 바뀌었으므로 캐시와 남은 계획을 버린다.
            ClearTurnCaches();
            foreach (var resumed in _turnStates.Values) DiscardStalePlan(resumed);

            // 우리가 조종하지 않는 유닛의 추가 턴은 LLM 상태와 제한 시간을 건드린 적이 없다.
            if (!ShouldControl(unit)) return;

            ResetLLMJudgeState();
            // 중단된 우리 유닛의 턴이 남아 있으면 연장한 제한 시간을 유지한다.
            if (_turnStates.Count == 0) RestoreAiTimeout();
        }

        /// <summary>중단 전에 세운 계획과 분석을 버리고 다음 처리에서 새로 세우게 한다.</summary>
        private void DiscardStalePlan(TurnState state)
        {
            // 위치 탐색 중이었든 계획 직전이었든, 중단 전의 상황 분석으로 이어 가지 않는다.
            state.CurrentComputePhase = ComputePhase.Ready;
            state.PendingSituation = null;
            state.PrecomputeState = null;
            state.PrecomputeFrames = 0;

            if (state.Plan == null || state.Plan.IsComplete) return;
            CaptureStrategicContextOnReplan(state);
            state.Plan.Cancel("Resumed after an extra turn");
        }

        /// <summary>일반 턴과 추가 턴이 공유하는 시작 초기화</summary>
        private void ResetForTurnStart(string unitId)
        {
            // 능력 사용 추적 초기화
            AbilityUsageTracker.ClearForUnit(unitId);
            Data.CompanionDialogue.ClearForUnit(unitId);  // ★ v3.9.32: AI Speech 대사 기록 초기화

            // ★ Phase 3: LLM Judge 상태 초기화
            ResetLLMJudgeState();

            // ★ v3.5.00: 킬 스냅샷 초기화
            _executor.ClearSnapshots();

            ClearTurnCaches();

            // ★ v3.7.68: BattlefieldGrid 동적 확장 체크 (유닛이 경계 근처면 확장)
            try
            {
                var allUnits = Game.Instance?.TurnController?.AllUnits?
                    .OfType<BaseUnitEntity>()
                    .Where(u => u != null && u.IsInCombat)
                    .ToList();
                if (allUnits != null && allUnits.Count > 0)
                {
                    var grid = Analysis.BattlefieldGrid.Instance;
                    if (grid.IsValid) grid.ExpandIfNeeded(allUnits);
                    else grid.InitializeFromCombat(allUnits);
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[Orchestrator] BattlefieldGrid expand check failed");
            }

            // ★ v3.9.02: 우리 유닛 턴에서 게임 AI 타임아웃 확장
            // 기본 40초는 다수 액션(버프+공격+이동 반복) 시 부족할 수 있음
            // 모드 자체 안전장치(ConsecutiveFailures, MaxActions, FallbackReplans)로 무한루프 방지
            try
            {
                float currentTimeout = AiBrainController.SecondsAiTimeout;
                if (currentTimeout < 300f)
                {
                    _originalAiTimeout = currentTimeout;
                    AiBrainController.SecondsAiTimeout = 300f;
                    Log.Engine.Debug($"[Orchestrator] AI timeout extended: {currentTimeout}s → 300s");
                }
            }
            catch (Exception ex) { Log.Engine.Error(ex, $"[Orchestrator] AI timeout extend failed"); }
        }

        /// <summary>유닛 위치가 바뀌면 부실해지는 캐시(거리/타겟팅/이동 평가/경로)를 비운다.</summary>
        private static void ClearTurnCaches()
        {
            CombatCache.ClearAll();
            MovementAPI.ClearEvaluationCache();
            MovementAPI.ClearApproachPathCache();
            MovementAPI.InvalidateAiPathCache();
        }

        /// <summary>
        /// 턴 종료 시 호출 (TurnEventHandler에서)
        /// 게임의 ITurnEndHandler 이벤트로 호출됨
        /// </summary>
        public void OnTurnEnd(BaseUnitEntity unit)
        {
            if (unit == null) return;

            string unitId = unit.UniqueId;
            if (_turnStates.TryGetValue(unitId, out var state))
            {
                // ★ v3.7.87: 턴 종료 시 행동 기록 (보너스 턴 대응)
                // 보너스 턴이 끝나면 기록 → 실제 턴에서 체크하여 턴 종료
                if (state.ActionCount > 0)
                {
                    TeamBlackboard.Instance.RecordUnitActed(unit);
                }

                Log.Engine.Info($"[Orchestrator] Turn ended for {unit.CharacterName}: {state}");

                RecordTurnReport(unit, state);
                _turnStates.Remove(unitId);
            }
            _suspendedTurnStates.Remove(unitId);

            // ★ v3.9.02: 게임 AI 타임아웃 복원
            RestoreAiTimeout();
        }

        /// <summary>전투 리포트와 학습 데이터에 이번 턴 결과를 남긴다.</summary>
        private static void RecordTurnReport(BaseUnitEntity unit, TurnState state)
        {
            CombatReportCollector.Instance.OnTurnEnd(
                CombatAPI.GetCurrentAP(unit), CombatAPI.GetCurrentMP(unit));

            // LLM 이 관여한 턴만, 사용자가 디버그 탭에서 켰을 때만 기록한다
            if (!Main.Settings.EnableTrainingDataCollection) return;
            var trainingCompact = state.GetContext<string>(StrategicContextKeys.TrainingCompactState);
            if (trainingCompact == null) return;

            TrainingDataCollector.RecordTurn(
                unit.CharacterName,
                state.GetContext<string>(StrategicContextKeys.TrainingRole, "Unknown"),
                trainingCompact,
                state.GetContext<ScorerWeights>("TrainingWeights"),
                state.GetContext<string>(StrategicContextKeys.TrainingPlanSummary, ""),
                state);
        }

        /// <summary>
        /// 전투 종료 시 호출
        /// </summary>
        public void OnCombatEnd()
        {
            Log.Engine.Info("[Orchestrator] Combat ended - clearing all turn states");

            // ★ Tactical Memory: 전투 결과 기록 — Clear() 이전에 수행해야 데이터가 살아있음
            try
            {
                if ((Main.Settings?.EnableTacticalMemory ?? true)
                    && _combatDominantWeights != null && !_combatDominantWeights.IsDefault)
                {
                    var enemies = GetCombatEnemiesForMemory();
                    if (enemies != null && enemies.Count > 0)
                    {
                        float finalTeamHP = TeamBlackboard.Instance.AverageAllyHP;
                        int rounds = _lastProcessedRound > 0 ? _lastProcessedRound : 1;

                        // 승패 판별: 아군 생존자 수 + 적 생존자 수 기반
                        bool isVictory = true;
                        int livingEnemies = 0;
                        for (int i = 0; i < enemies.Count; i++)
                        {
                            if (enemies[i] != null && !enemies[i].LifeState.IsDead)
                                livingEnemies++;
                        }
                        if (livingEnemies > 0 && finalTeamHP < 10f)
                            isVictory = false; // 적이 살아있고 팀 HP 극히 낮으면 패배/후퇴

                        TacticalMemory.RecordCombatEnd(enemies, _combatDominantWeights, isVictory, rounds, finalTeamHP);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[TacticalMemory] Record failed");
            }
            _combatDominantWeights = null;
            _combatBestTurnScore = 0f;

            // ★ v3.20.0: [CombatReport] 전투 종료 → 리포트 내보내기
            CombatReportCollector.Instance.OnCombatEnd("Victory");
            _turnStates.Clear();
            _suspendedTurnStates.Clear();
            _activePrecompute = null;
            ClearTurnCaches();
            _currentUnitId = null;
            _lastProcessedRound = -1;  // ★ v3.5.00: 라운드 추적 초기화
            Planning.TurnPlanner.ClearDetectedRolesCache();  // ★ v3.1.15: 역할 감지 캐시 정리

            // ★ v3.2.10: TeamBlackboard 정리
            TeamBlackboard.Instance.Clear();

            // ★ v3.8.58: 아군 상태 캐시 정리
            AllyStateCache.Clear();

            // ★ v3.9.32: AI Speech 상태 정리
            Data.CompanionDialogue.ClearAll();

            // ★ Phase 3: LLM Judge 상태 정리
            ResetLLMJudgeState();

            // ★ v3.82.0: LLM Scorer 캐시 + Pre-compute 정리
            LLMScorerCache.Clear();
            LLMPreCompute.Clear();

            // ★ v3.82.0: Training data 플러시
            TrainingDataCollector.FlushToFile();

            // ★ v3.8.55: Raven support 사거리 캐시 정리
            GameInterface.FamiliarAPI.ClearRangeCache();

            // ★ v3.8.48: 리플렉션 캐시 정리
            GameInterface.CustomBehaviourTreePatch.ClearTreeCache();

            // 전투 LLM 진단 상태 초기화 — 지난 전투의 실패 문구가 다음 전투까지 남지 않도록
            Planning.LLM.LLMDiagnostics.ResetCombatState();

            // ★ v3.8.48: Situation 풀 정리
            _analyzer.ClearPool();

            // ★ v3.9.02: AI 타임아웃 복원
            RestoreAiTimeout();

            // ★ v3.21.6: 함선 ForceAIControl 정리
            ClearAllShipForceAI();
        }

        #endregion

        /// <summary>★ Tactical Memory용: 전투 중 적 리스트 수집 (TeamBlackboard Situations에서)</summary>
        private static System.Collections.Generic.List<BaseUnitEntity> GetCombatEnemiesForMemory()
        {
            // 등록된 Situation 중 하나에서 적 리스트를 가져옴
            var party = Game.Instance?.Player?.PartyAndPets;
            if (party == null) return null;

            foreach (var unit in party)
            {
                if (unit == null) continue;
                var sit = TeamBlackboard.Instance.GetUnitSituation(unit.UniqueId);
                if (sit?.Enemies != null && sit.Enemies.Count > 0)
                    return sit.Enemies;
            }
            return null;
        }

        #region Utility

        /// <summary>
        /// 유닛이 우리 모드의 제어 대상인지 확인
        /// </summary>
        public bool ShouldControl(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            if (!Main.Enabled) return false;

            // 플레이어 동료만 제어
            if (!unit.IsPlayerFaction) return false;

            // ★ v3.0.15: 주인공 AI 제어 옵션
            if (unit.IsMainCharacter)
            {
                var globalSettings = Settings.ModSettings.Instance;
                if (globalSettings == null || !globalSettings.ControlMainCharacter)
                {
                    return false;  // 주인공 AI 제어 비활성화
                }
                // 주인공 AI 제어 활성화됨 - 계속 진행
            }

            // ★ v3.21.6: 함선은 CompanionAI가 직접 제어하지 않음 (무조건)
            // EnableShipCombatAI=true 시 게임 네이티브 AI에 위임 (IsShipAIDelegated)
            // charSettings 상태와 무관하게 항상 false 반환
            if (unit is StarshipEntity)
            {
                return false;
            }

            // 설정에서 비활성화된 유닛 제외
            var settings = Settings.ModSettings.Instance;
            if (settings != null)
            {
                var charSettings = settings.GetOrCreateSettings(unit.UniqueId, unit.CharacterName);
                if (charSettings != null && !charSettings.EnableCustomAI)
                {
                    // ★ v3.21.0: 비파티 아군 NPC 자동 제어
                    if (settings.EnableAlliedNPCAI && IsGuestAlly(unit))
                    {
                        charSettings.EnableCustomAI = true;
                        charSettings.Role = AIRole.DPS;
                        charSettings.RangePreference = RangePreference.Adaptive;
                        Log.Engine.Info($"[Orchestrator] {unit.CharacterName}: Guest ally auto-enabled (DPS/Adaptive)");
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// ★ v3.22.8: 파티 멤버가 아닌 아군 NPC인지 확인 (주인공/사역마 제외)
        /// 게임 TurnController.EnumerateAllUnits()와 동일한 전투 참여 조건 적용
        /// - IsInCombat: 현재 전투에 참여 중인 유닛만
        /// - !IsExtra: 고스트/엑스트라 유닛 제외 (턴 오더 미참여)
        /// - !IsPet: 사역마/소환수 제외 (Master 존재 여부 이중 체크)
        /// </summary>
        private static bool IsGuestAlly(BaseUnitEntity unit)
        {
            if (unit.IsMainCharacter) return false;
            if (FamiliarAPI.IsFamiliar(unit)) return false;

            try
            {
                // ★ v3.22.8: 전투 참여 유닛만 (비전투 플레이어 팩션 NPC 제외)
                if (unit.CombatState?.IsInCombat != true) return false;

                // ★ v3.22.8: 엑스트라/고스트 유닛 제외 (턴 오더에 참여하지 않는 유닛)
                if (unit.IsExtra) return false;

                // ★ v3.22.8: IsPet 이중 체크 (FamiliarAPI.IsFamiliar 실패 대비)
                // unit.IsPet = unit.Master != null — Master 참조 타이밍 이슈 방어
                if (unit.IsPet) return false;

                var party = Game.Instance?.Player?.PartyAndPets;
                return party != null && !party.Contains(unit);
            }
            catch { return false; }
        }

        /// <summary>
        /// ★ v3.21.6: 함선이 게임 네이티브 AI에 위임되었는지 확인
        /// EnableShipCombatAI=true이고 StarshipEntity일 때 true
        /// → MainAIPatch의 IsAiTurn/IsPlayerTurn/IsAIEnabled 패치에서 사용
        /// </summary>
        public static bool IsShipAIDelegated(BaseUnitEntity unit)
        {
            if (unit == null || !(unit is StarshipEntity)) return false;
            if (!Main.Enabled) return false;
            if (!unit.IsPlayerFaction) return false;
            var settings = Settings.ModSettings.Instance;
            return settings != null && settings.EnableShipCombatAI;
        }

        #region Ship AI ForceAIControl

        /// <summary>
        /// ★ v3.21.6: ForceAIControl이 적용된 함선 추적
        /// Retain/Release 짝 맞춤을 보장하기 위해 추적
        /// </summary>
        private static readonly HashSet<string> _forceAIShips = new HashSet<string>();

        /// <summary>
        /// ★ v3.21.6: 함선에 ForceAIControl 적용
        /// 게임이 플레이어 함선을 AI 제어 대상으로 인식하도록 강제
        /// → IsDirectlyControllable=false → IsAiTurn=true → Brain.Tick() 정상 실행
        /// </summary>
        public static void ApplyShipForceAI(BaseUnitEntity unit)
        {
            if (!(unit is StarshipEntity)) return;
            if (_forceAIShips.Contains(unit.UniqueId)) return;

            try
            {
                var feature = unit.GetMechanicFeature(MechanicsFeatureType.ForceAIControl);
                feature.Retain();
                _forceAIShips.Add(unit.UniqueId);
                Log.Engine.Info($"[Orchestrator] {unit.CharacterName}: ForceAIControl applied — game native AI will control ship");
            }
            catch (Exception ex)
            {
                Log.Engine.Error($"[Orchestrator] Failed to apply ForceAIControl: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ v3.21.6: 함선의 ForceAIControl 해제
        /// 턴 종료 시 호출하여 정리
        /// </summary>
        public static void RemoveShipForceAI(BaseUnitEntity unit)
        {
            if (!(unit is StarshipEntity)) return;
            if (!_forceAIShips.Remove(unit.UniqueId)) return;

            try
            {
                var feature = unit.GetMechanicFeature(MechanicsFeatureType.ForceAIControl);
                feature.Release();
                Log.Engine.Debug($"[Orchestrator] {unit.CharacterName}: ForceAIControl released");
            }
            catch (Exception ex)
            {
                Log.Engine.Error($"[Orchestrator] Failed to release ForceAIControl: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ v3.21.6: 전투 종료 시 모든 함선 ForceAIControl 정리
        /// </summary>
        public static void ClearAllShipForceAI()
        {
            if (_forceAIShips.Count == 0) return;

            try
            {
                var allUnits = Game.Instance?.TurnController?.AllUnits;
                if (allUnits != null)
                {
                    foreach (var entity in allUnits)
                    {
                        var unit = entity as BaseUnitEntity;
                        if (unit is StarshipEntity && _forceAIShips.Contains(unit.UniqueId))
                        {
                            var feature = unit.GetMechanicFeature(MechanicsFeatureType.ForceAIControl);
                            if (feature.Value)
                                feature.Release();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error($"[Orchestrator] ClearAllShipForceAI error: {ex.Message}");
            }

            _forceAIShips.Clear();
            Log.Engine.Debug("[Orchestrator] All ship ForceAIControl cleared");
        }

        #endregion

        /// <summary>
        /// ★ v3.9.02: 게임 AI 타임아웃 원래 값으로 복원
        /// </summary>
        private void RestoreAiTimeout()
        {
            if (_originalAiTimeout > 0)
            {
                try
                {
                    AiBrainController.SecondsAiTimeout = _originalAiTimeout;
                    Log.Engine.Debug($"[Orchestrator] AI timeout restored to {_originalAiTimeout}s");
                    _originalAiTimeout = -1f;
                }
                catch (Exception ex) { Log.Engine.Error(ex, $"[Orchestrator] AI timeout restore failed"); }
            }
        }

        /// <summary>
        /// 현재 턴 상태 가져오기 (디버깅용)
        /// </summary>
        public TurnState GetCurrentTurnState()
        {
            if (_currentUnitId != null && _turnStates.TryGetValue(_currentUnitId, out var state))
            {
                return state;
            }
            return null;
        }

        #endregion

        // v3.117.59: Pending Move Destination region 제거 — fallback FindBetterPlace 패치와 함께 dead.

        // ★ v3.0.72: Cover Seek Once region 제거
        // IsFinishedTurn = true + Status.Success 방식으로 전환하여 불필요해짐
    }
}
