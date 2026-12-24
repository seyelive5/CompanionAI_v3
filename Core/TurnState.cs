using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Core
{
    /// <summary>
    /// ★ v3.9.04: AI 계산 프레임 분산 — 계산 단계
    /// ProcessTurn()에서 Analyze → Plan+Execute를 별도 프레임으로 분리
    /// </summary>
    public enum ComputePhase
    {
        /// <summary>기본 상태 — Analyze 수행 후 WaitingForPlan으로 전환</summary>
        Ready,

        /// <summary>Analyze 완료 — 다음 프레임에 Plan+Execute 수행</summary>
        WaitingForPlan,

        /// <summary>★ Phase B: 무거운 위치 평가를 여러 프레임에 분산 계산 중 (freeze 방지). 완료 시 WaitingForPlan.</summary>
        PrecomputePositions
    }

    /// <summary>
    /// 현재 턴의 상태를 추적
    /// 한 유닛의 턴 동안 유지되는 모든 상태 정보
    /// </summary>
    public class TurnState
    {
        #region Constants

        /// <summary>
        /// 턴당 최대 행동 수 (최후의 안전장치)
        /// ★ v3.5.25: 15 → 9999 (사실상 무제한)
        /// 게임의 자연스러운 제한(AP/MP/쿨다운)을 따름
        /// </summary>
        public const int MaxActionsPerTurn = 9999;

        #endregion

        #region Identity

        /// <summary>이 턴의 유닛</summary>
        public BaseUnitEntity Unit { get; }

        /// <summary>유닛 고유 ID</summary>
        public string UnitId { get; }

        /// <summary>턴 시작 프레임</summary>
        public int TurnStartFrame { get; }

        /// <summary>이 턴이 시작된 전투 라운드</summary>
        public int CombatRound { get; }

        #endregion

        #region Plan

        /// <summary>현재 턴 계획</summary>
        public TurnPlan Plan { get; set; }

        #endregion

        #region Executed Actions

        /// <summary>이번 턴에 실행된 행동들</summary>
        public List<PlannedAction> ExecutedActions { get; } = new List<PlannedAction>();

        /// <summary>이번 턴 행동 횟수</summary>
        public int ActionCount => ExecutedActions.Count;

        #endregion

        #region State Flags

        /// <summary>이동 완료 여부</summary>
        public bool HasMovedThisTurn { get; set; }

        /// <summary>
        /// 이번 턴 AoE 긴급 대피를 이미 시도했는지 (F3).
        /// HasMovedThisTurn(모든 이동에 set)과 달리 IsEvacuationMove Move 에만 set —
        /// 공격 위치로 이동 후 그 자리가 위험지대여도 재대피가 차단되지 않도록 게이트 분리.
        /// </summary>
        public bool HasEvacuatedThisTurn { get; set; }

        /// <summary>공격 완료 여부 (첫 공격)</summary>
        public bool HasAttackedThisTurn { get; set; }

        /// <summary>버프 사용 여부</summary>
        public bool HasBuffedThisTurn { get; set; }

        /// <summary>재장전 완료 여부</summary>
        public bool HasReloadedThisTurn { get; set; }

        /// <summary>힐 사용 여부</summary>
        public bool HasHealedThisTurn { get; set; }

        /// <summary>첫 번째 행동(AP 소모) 완료 여부</summary>
        public bool HasPerformedFirstAction { get; set; }

        /// <summary>★ v3.0.3: 이번 턴 이동 횟수 (다중 이동 지원)</summary>
        public int MoveCount { get; set; }

        /// <summary>★ v3.0.3: 공격 후 추가 이동 허용 (이동→공격 완료 시 추가 이동 가능)</summary>
        public bool AllowPostAttackMove => HasMovedThisTurn && HasAttackedThisTurn;

        /// <summary>★ v3.0.7: 추격 이동 허용 (이동했지만 공격 못함 - 적이 너무 멀어서)</summary>
        public bool AllowChaseMove => HasMovedThisTurn && !HasAttackedThisTurn;

        /// <summary>★ v3.9.72: 이번 턴 무기 세트 전환 횟수</summary>
        public int WeaponSwitchCount { get; set; }

        /// <summary>★ v3.28.0: 마지막 공격 카테고리 (Arch-Militant Versatility 스택 축적용)</summary>
        public Data.AttackCategory LastAttackCategory { get; set; } = Data.AttackCategory.Normal;

        /// <summary>★ v3.74.2: 이동 전 위치 (진동 방지 — 되돌아가는 이동 패널티)</summary>
        public Vector3? LastMoveOrigin { get; set; }

        /// <summary>★ v3.9.92: 비동기 무기 전환 대기 — 목표 세트 인덱스 (-1 = 대기 없음)
        /// GameCommandQueue.SwitchHandEquipment는 비동기 처리 → 매 프레임 CurrentHandEquipmentSetIndex 확인
        /// 일치 시 Ready로 전환하여 fresh 분석 강제</summary>
        public int PendingWeaponSwitchTarget { get; set; } = -1;

        #endregion

        #region Resources

        /// <summary>시작 AP</summary>
        public float StartingAP { get; }

        /// <summary>시작 MP</summary>
        public float StartingMP { get; }

        /// <summary>★ v3.0.76: 이 턴에서 본 최대 AP (버프로 인한 AP 증가 감지용)</summary>
        public float MaxAPSeenThisTurn { get; set; }

        /// <summary>★ v3.1.03: 마지막으로 확인한 MP (리플랜용)</summary>
        public float LastKnownMP { get; set; }

        #endregion

        #region Safety

        /// <summary>연속 실패 횟수</summary>
        public int ConsecutiveFailures { get; set; }

        /// <summary>★ v3.0.46: 대기 횟수 (무한 대기 방지)</summary>
        public int WaitCount { get; set; }

        /// <summary>★ v3.8.92: 실패 후 폴백 재계획 횟수</summary>
        public int FallbackReplanCount { get; set; }

        /// <summary>★ v3.9.06: 빈 큐 EndTurn 시 안전 재계획 횟수 (최대 1회)</summary>
        public int EmptyPlanEndCount { get; set; }

        /// <summary>마지막 계획 생성 시점의 게임 AP (정체 감지용)</summary>
        public float APAtLastPlanStart { get; private set; } = -1f;

        /// <summary>진전 없는 계획이 이어진 횟수.</summary>
        public int StagnantPlanCount { get; private set; }

        /// <summary>마지막 계획을 세울 때까지 성공한 능력의 가짓수. 0 AP 능력도 처음 쓴 것이면 진전이다.</summary>
        private int _abilitiesAtLastPlanStart;

        /// <summary>마지막 계획을 세울 때까지 위험을 피하거나 집중 칸을 찾아 옮긴 횟수. 그 뒤로 옮겼다면 자리가 달라졌으므로 진전이다.</summary>
        private int _specialMovesAtLastPlanStart;

        /// <summary>새 계획을 세우기 전에 부른다. 직전 계획이 AP 도 안 쓰고 공격도 새 능력도 없었으면 정체로 센다.</summary>
        /// <returns>정체가 세 번 이어져 턴을 끝내야 하면 true</returns>
        public bool IsStuckAtPlanStart(float currentAP)
        {
            var used = new HashSet<string>();
            foreach (var action in ExecutedActions)
            {
                if (action.WasSuccessful == true && action.Ability != null) used.Add(action.Ability.Blueprint.AssetGuid.ToString());
            }

            int specialMoves = ExecutedActions.FindAll(a => a.WasSuccessful == true && (a.IsShelterMove || a.IsEvacuationMove || a.IsFocusMove)).Count;

            bool isFirstPlan = APAtLastPlanStart < 0;
            bool struckOnTheWay = ExecutedActions.Count > 0 && ExecutedActions[ExecutedActions.Count - 1].StrikesOnTheWay;
            bool progressed = Math.Abs(currentAP - APAtLastPlanStart) >= 0.01f || struckOnTheWay
                              || HasAttackedThisTurn || used.Count > _abilitiesAtLastPlanStart
                              || specialMoves > _specialMovesAtLastPlanStart;
            StagnantPlanCount = isFirstPlan || progressed ? 0 : StagnantPlanCount + 1;
            APAtLastPlanStart = currentAP;
            _abilitiesAtLastPlanStart = used.Count;
            _specialMovesAtLastPlanStart = specialMoves;
            return StagnantPlanCount >= 3;
        }

        /// <summary>
        /// 이번 턴 이동 설정(SetupMovement) 실패 횟수 — 목적지를 게임 이동 변형으로 변환하지 못한 횟수.
        /// ConsecutiveFailures 와 별도인 이유: MoveTo 는 dispatch 시점에 RecordAction(success=true) 로
        /// 선기록되어 ConsecutiveFailures 가 매 사이클 0 으로 리셋되므로 그 카운터로는 수렴하지 않는다.
        /// </summary>
        public int MoveSetupFailCount { get; set; }

        /// <summary>
        /// 이동 설정 실패가 반복되어 이번 턴 나머지 동안 이동 계획을 차단 (Analyzer 가 CanMove=false 로 미러,
        /// Orchestrator 는 남은 Move 액션을 스킵). 같은 목적지를 재선택하는 replan 루프를 끊고
        /// 제자리에서 남은 AP 를 쓰게 한다.
        /// </summary>
        public bool MovementBlockedThisTurn { get; set; }

        /// <summary>AP 를 다 써서 턴을 넘기기 직전의 행동(LastActionPlanner)만 남았다.</summary>
        public bool IsOnLastAction { get; set; }

        /// <summary>최대 액션 도달 여부</summary>
        public bool HasReachedMaxActions => ActionCount >= MaxActionsPerTurn;

        #endregion

        #region Frame Spreading (★ v3.9.04)

        /// <summary>
        /// ★ v3.9.04: 현재 계산 단계 — Analyze와 Plan+Execute를 별도 프레임으로 분리
        /// 스터터링 방지: 한 프레임에 50~150ms 계산 → 2프레임에 분산
        /// </summary>
        public ComputePhase CurrentComputePhase { get; set; } = ComputePhase.Ready;

        /// <summary>여러 프레임에 나눠 진행 중인 위치 탐색 (null = 시작 전이거나 끝남).</summary>
        public CompanionAI_v3.GameInterface.MovementAPI.RangedPositionSearch PrecomputeState { get; set; }

        /// <summary>★ Phase B: precompute 경과 프레임 (타임아웃 가드).</summary>
        public int PrecomputeFrames { get; set; }

        /// <summary>
        /// ★ v3.9.04: Analyze 결과를 다음 프레임의 Plan+Execute로 전달
        /// Ready→WaitingForPlan 전환 시 설정, Plan 완료 후 null로 클리어
        /// </summary>
        public Situation PendingSituation { get; set; }

        #endregion

        #region Strategic Context (★ v3.8.86: 재계획 시 보존)

        /// <summary>
        /// 재계획 시에도 유지되는 전략적 맥락 정보
        /// Plan.Cancel() → 새 CreatePlan()에서 이전 계획의 의도를 파악 가능
        /// </summary>
        private Dictionary<string, object> _strategicContext;

        /// <summary>전략 컨텍스트 값 설정</summary>
        public void SetContext(string key, object value)
        {
            if (_strategicContext == null)
                _strategicContext = new Dictionary<string, object>(4);
            _strategicContext[key] = value;
        }

        /// <summary>전략 컨텍스트 값 조회 (없으면 기본값 반환)</summary>
        public T GetContext<T>(string key, T defaultValue = default(T))
        {
            if (_strategicContext != null && _strategicContext.TryGetValue(key, out var value) && value is T typed)
                return typed;
            return defaultValue;
        }

        /// <summary>전략 컨텍스트 키 존재 여부</summary>
        public bool HasContext(string key)
            => _strategicContext != null && _strategicContext.ContainsKey(key);

        public void RemoveContext(string key) => _strategicContext?.Remove(key);

        /// <summary>
        /// 여러 계획을 세워 비교할 때 쓰는 사본. 이번 턴에 한 일은 그대로 알고, 계획이 남기는 문맥은 서로 섞이지 않는다.
        /// 실행 기록(ExecutedActions)은 계획 중에 바뀌지 않으므로 함께 쓴다.
        /// </summary>
        public TurnState ForkForPlanning()
        {
            var fork = (TurnState)MemberwiseClone();
            if (_strategicContext != null) fork._strategicContext = new Dictionary<string, object>(_strategicContext);
            return fork;
        }

        /// <summary>사본으로 세운 계획을 쓰기로 했을 때, 그 계획이 남긴 문맥을 이 턴의 것으로 삼는다.</summary>
        public void AdoptContextOf(TurnState fork) => _strategicContext = fork._strategicContext;

        #endregion

        #region Constructor

        public TurnState(BaseUnitEntity unit, float currentAP, float currentMP)
        {
            Unit = unit;
            UnitId = unit?.UniqueId ?? "unknown";
            TurnStartFrame = UnityEngine.Time.frameCount;

            // ★ 게임의 현재 전투 라운드 저장
            CombatRound = Kingmaker.Game.Instance?.TurnController?.CombatRound ?? 0;

            StartingAP = currentAP;
            StartingMP = currentMP;
            MaxAPSeenThisTurn = currentAP;  // ★ v3.0.76: 초기값 설정
            LastKnownMP = currentMP;  // ★ v3.1.03: MP 변화 감지용
        }

        #endregion

        #region Methods

        /// <summary>
        /// 행동 실행 기록
        /// </summary>
        public void RecordAction(PlannedAction action, bool success)
        {
            action.IsExecuted = true;
            action.WasSuccessful = success;
            ExecutedActions.Add(action);

            if (success)
            {
                ConsecutiveFailures = 0;

                // 상태 플래그 업데이트
                switch (action.Type)
                {
                    case ActionType.Move:
                        HasMovedThisTurn = true;
                        MoveCount++;  // ★ v3.0.3: 이동 횟수 추적
                        // F3: 대피 이동이면 별도 플래그 — replan 후에도 "이번 턴 대피 시도함" 보존
                        if (action.IsEvacuationMove)
                            HasEvacuatedThisTurn = true;
                        // ★ v3.74.2: 이동 전 위치 기록 (진동 방지)
                        if (Unit != null)
                            LastMoveOrigin = Unit.Position;
                        break;
                    case ActionType.Attack:
                        HasAttackedThisTurn = true;
                        HasPerformedFirstAction = true;
                        // ★ v3.28.0: Versatility용 공격 카테고리 추적
                        if (action.Ability != null)
                        {
                            var typeInfo = GameInterface.CombatAPI.GetAbilityTypeInfo(action.Ability);
                            LastAttackCategory = typeInfo.Category;
                        }
                        break;
                    case ActionType.Buff:
                        HasBuffedThisTurn = true;
                        break;
                    case ActionType.Reload:
                        HasReloadedThisTurn = true;
                        HasPerformedFirstAction = true;
                        break;
                    case ActionType.Heal:
                        HasHealedThisTurn = true;
                        break;
                    case ActionType.Debuff:
                    case ActionType.Support:
                    case ActionType.Special:
                    case ActionType.Interact:
                        HasPerformedFirstAction = true;
                        break;
                    case ActionType.WeaponSwitch:  // ★ v3.9.72: 무기 전환 (0 AP)
                        WeaponSwitchCount++;
                        break;
                }
            }
            else
            {
                ConsecutiveFailures++;
            }

            Log.Engine.Debug($"[TurnState] Action #{ActionCount}: {action} -> {(success ? "SUCCESS" : "FAILED")}");
        }

        /// <summary>
        /// 특정 능력을 이번 턴에 사용했는지 확인
        /// </summary>
        public bool HasUsedAbility(string abilityGuid)
        {
            foreach (var action in ExecutedActions)
            {
                if (action.WasSuccessful == true &&
                    action.Ability?.Blueprint?.AssetGuid?.ToString() == abilityGuid)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 이번 턴에 조건을 만족하는 행동을 성공적으로 했는지.
        /// 플랜 안의 변수는 다시 계획하면 사라지므로, 턴 단위 사실은 이걸로 조회한다.
        /// </summary>
        public bool HasExecuted(Func<PlannedAction, bool> predicate)
        {
            if (predicate == null) return false;
            foreach (var action in ExecutedActions)
            {
                if (action.WasSuccessful == true && predicate(action))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 디버그 정보 출력
        /// </summary>
        public override string ToString()
        {
            float currentAP = Unit != null ? GameInterface.CombatAPI.GetCurrentAP(Unit) : 0f;
            return $"[TurnState] {Unit?.CharacterName}: AP={currentAP:F1}/{StartingAP:F1}, " +
                   $"Actions={ActionCount}, Moved={HasMovedThisTurn}, Attacked={HasAttackedThisTurn}";
        }

        #endregion
    }
}
