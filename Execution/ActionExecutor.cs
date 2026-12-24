using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using CompanionAI_v3.Core;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Execution
{
    /// <summary>
    /// 행동 실행기 - 계획된 행동을 실행
    /// </summary>
    public class ActionExecutor
    {
        /// <summary>
        /// ★ v3.5.00: 킬 확인용 타겟 HP 캐시
        /// 공격 전 타겟 HP를 저장하여 공격 후 비교
        /// </summary>
        private readonly Dictionary<string, TargetSnapshot> _targetSnapshots = new Dictionary<string, TargetSnapshot>();

        private class TargetSnapshot
        {
            public BaseUnitEntity Target { get; set; }
            public float HPBefore { get; set; }
            public bool WasAlive { get; set; }
        }

        /// <summary>
        /// 계획된 행동 실행
        /// </summary>
        public ExecutionResult Execute(PlannedAction action, Situation situation)
        {
            if (action == null)
            {
                return ExecutionResult.EndTurn("No action");
            }

            Log.Engine.Debug($"[Executor] Executing: {action}");

            try
            {
                switch (action.Type)
                {
                    case ActionType.Buff:
                    case ActionType.Attack:
                    case ActionType.Heal:
                    case ActionType.Debuff:
                    case ActionType.Support:
                    case ActionType.Special:
                    case ActionType.Reload:
                        return ExecuteAbility(action, situation);

                    case ActionType.Move:
                        var moveResult = ExecuteMove(action, situation);
                        // ★ v3.8.98: Move 후 CombatCache 무효화
                        // 유닛이 이동하면 모든 거리/LOS/타겟팅 결과가 변함
                        // InvalidateCaster()가 존재하지만 호출되지 않던 버그 수정
                        // 이 수정 없이는 이동 후에도 구 위치 기준 거리가 캐시에 남아
                        // Hittable=0으로 판정 → 공격 불가 → EndTurn 발생
                        if (situation?.Unit != null)
                        {
                            CombatCache.InvalidateCaster(situation.Unit);
                            MovementAPI.ClearEvaluationCache();
                        }
                        return moveResult;

                    case ActionType.WeaponSwitch:
                        return ExecuteWeaponSwitch(action, situation);

                    case ActionType.Interact:
                        return ExecuteInteraction(action, situation);

                    case ActionType.EndTurn:
                        return ExecutionResult.EndTurn(action.Reason);

                    default:
                        return ExecutionResult.Failure($"Unknown action type: {action.Type}");
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error($"[Executor] Error executing {action.Type}: {ex.Message}");
                return ExecutionResult.Failure($"Execution error: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ v3.9.72: 무기 세트 전환 실행
        /// </summary>
        private ExecutionResult ExecuteWeaponSwitch(PlannedAction action, Situation situation)
        {
            var unit = situation?.Unit;
            int targetSet = action.WeaponSetIndex;

            if (unit == null || targetSet < 0 || targetSet > 1)
                return ExecutionResult.Failure("Invalid weapon switch parameters");

            if (unit.Body.CurrentHandEquipmentSetIndex == targetSet)
            {
                Log.Engine.Info($"[Executor] Weapon switch skipped — already on Set {targetSet}");
                return ExecutionResult.Continue();
            }

            CombatAPI.SwitchWeaponSet(unit, targetSet);

            // ★ v3.9.92: 비동기 전환 대기 등록
            // Orchestrator가 매 프레임 CurrentHandEquipmentSetIndex 확인 후 fresh 분석
            var turnState = Core.TurnOrchestrator.Instance?.GetCurrentTurnState();
            if (turnState != null)
                turnState.PendingWeaponSwitchTarget = targetSet;

            // 캐시 전체 무효화 — 무기 변경 시 사거리/능력/타겟팅 모두 변함
            CombatCache.ClearAll();
            MovementAPI.ClearEvaluationCache();

            Log.Engine.Info($"[Executor] ★ Weapon switch executed: {unit.CharacterName} -> Set {targetSet}");
            // ★ v3.9.78: Waiting 반환 — GameCommand 비동기 처리 대기
            // Continue → goto executeNextAction → 같은 프레임에서 stale 데이터로 재분석 (버그)
            // Waiting → 게임에 제어 반환 → 다음 프레임 AnalyzePhase에서 fresh 분석
            return ExecutionResult.Waiting("Weapon switch queued");
        }

        private ExecutionResult ExecuteInteraction(PlannedAction action, Situation situation)
        {
            var interaction = action.Interaction;
            var unit = situation?.Unit;
            if (unit == null || interaction == null) return ExecutionResult.Failure("Interaction is null");
            if (!CombatObjective.IsUsable(interaction, action.MaySpendItems)) return ExecutionResult.Failure("Interaction unavailable");
            if (!interaction.HasEnoughActionPoints(unit)) return ExecutionResult.Failure("Interaction unavailable: not enough AP");
            if (!interaction.IsEnoughCloseForInteraction(unit)) return ExecutionResult.Failure("Interaction unreachable from current position");

            // 증원이 멈추거나 보호가 풀리면 전장이 통째로 바뀐다.
            CombatCache.ClearAll();
            MovementAPI.ClearEvaluationCache();
            Log.Engine.Info($"[Executor] Interact: {interaction.Owner.View?.name} — {action.Reason}");
            return ExecutionResult.Interact(interaction, action.MaySpendItems);
        }

        /// <summary>
        /// 능력 실행
        /// ★ v3.8.55: situation 파라미터 추가 (Warp Relay 적 수 재확인용)
        /// </summary>
        private ExecutionResult ExecuteAbility(PlannedAction action, Situation situation)
        {
            var ability = action.Ability;
            var target = action.Target;

            if (ability == null)
            {
                return ExecutionResult.Failure("Ability is null");
            }

            string stale = FamiliarCommandCheck.WhyStale(action, situation);
            if (stale != null)
            {
                Log.Engine.Warn($"[Executor] {ability.Name} aborted: {stale}");
                return ExecutionResult.Failure($"Familiar command unavailable: {stale}");
            }
            // 사역마 유닛 참조는 계획과 실행 사이에 바뀔 수 있으므로 다시 찾는다.
            if (action.IsFamiliarTarget) target = new TargetWrapper(FamiliarAPI.GetFamiliar(ability.Caster as BaseUnitEntity));

            if (target == null)
            {
                return ExecutionResult.Failure("Target is null");
            }

            // ★ v3.5.15: 그룹 쿨다운 체크 (계획과 실행 사이에 쿨다운될 수 있음)
            // 계획 시점에서는 사용 가능했지만, 이전 액션 실행으로 그룹이 쿨다운될 수 있음
            if (CombatAPI.IsAbilityOnCooldownWithGroups(ability))
            {
                Log.Engine.Warn($"[Executor] Ability skipped (group cooldown): {ability.Name}");
                return ExecutionResult.Failure($"Group cooldown: {ability.Name}");
            }

            // ★ v3.0.93: 능력 자체가 사용 가능한지 먼저 체크 (쿨다운, 탄약, 충전 등)
            List<string> unavailableReasons;
            if (!CombatAPI.IsAbilityAvailable(ability, out unavailableReasons))
            {
                string reasons = string.Join(", ", unavailableReasons);
                Log.Engine.Warn($"[Executor] Ability unavailable: {ability.Name} - {reasons}");
                return ExecutionResult.Failure($"Ability unavailable: {reasons}");
            }

            // ★ v3.7.82: 실행 시점 도달 가능 검증 (플랜 연속 실행 대응)
            // 계획 생성 후 이동이 실행되면 캐스터 위치가 변함
            // 현재 위치에서 타겟에게 사거리+LOS 재검증 필수
            var casterUnit = ability.Caster as BaseUnitEntity;
            var targetUnit = target.Entity as BaseUnitEntity;

            // ★ v3.7.84: 타겟 생존 여부 검증
            // 이전 AOE 공격으로 타겟이 죽었을 수 있음
            if ((action.Type == ActionType.Attack || action.Type == ActionType.Debuff) && targetUnit != null)
            {
                if (targetUnit.LifeState.IsDead)
                {
                    Log.Engine.Warn($"[Executor] ★ Target already dead: {ability.Name} -> {targetUnit.CharacterName}");
                    return ExecutionResult.Failure($"Target is dead");
                }
                if (!targetUnit.IsConscious)
                {
                    Log.Engine.Warn($"[Executor] ★ Target unconscious: {ability.Name} -> {targetUnit.CharacterName}");
                    return ExecutionResult.Failure($"Target is unconscious");
                }
            }

            // ★ v3.111.19 Phase D.3: ActionType 대신 target-shape 기반 재검증.
            //   기존 v3.111.5는 Attack/Debuff/Buff-hostile만 체크 → Heal/Support/Special은
            //   이동 후 사거리/LOS 재검증 누락 (자기 자신이 아닌 유닛 타겟이면 모두 필요).
            //   새 조건: non-self unit target이면 ActionType 무관하게 재검증.
            //     - Heal(아군 타겟): 이동 후 아군 사거리 이탈 가능
            //     - Support(아군/적 타겟): 동일
            //     - Special(unit 타겟): 동일
            //   Self-target(자기 버프 등)과 Point target(AoE)은 targetUnit==null/self → skip.
            bool needsReachabilityCheck =
                targetUnit != null && casterUnit != null && targetUnit != casterUnit;

            if (needsReachabilityCheck
                && casterUnit != null && targetUnit != null
                && (action.AllTargets == null || action.AllTargets.Count == 0))
            {
                if (!CombatAPI.CanReachTargetFromPosition(ability, casterUnit.Position, targetUnit))
                {
                    Log.Engine.Warn($"[Executor] ★ Execution-time reachability FAILED: {ability.Name} -> {targetUnit.CharacterName} from ({casterUnit.Position.x:F1}, {casterUnit.Position.z:F1})");
                    return ExecutionResult.Failure($"Target unreachable from current position");
                }
                Log.Engine.Debug($"[Executor] Execution-time reachability OK: {ability.Name} -> {targetUnit.CharacterName}");
            }

            // 구조물은 유닛이 아니라 위의 생존·도달 검사를 타지 않는다. 사거리와 시야는 아래 최종 검증이 본다.
            if (action.TargetStructure != null)
            {
                if (!action.TargetStructure.IsIntactDestructible()) return ExecutionResult.Failure("TargetDead: structure already destroyed");
                if (!StructureAttack.IsSafe(ability, casterUnit.Position, casterUnit, action.TargetStructure, CombatAPI.GetAllies(casterUnit)))
                    return ExecutionResult.Failure("AoE unsafe at execution position");
            }

            // 제자리 광역·착지 공격: 앞선 행동으로 주변 적이 사라졌거나 아군이 끼어들었으면 쓰지 않는다.
            if (AreaImpact.HitsNobody(action, situation?.Enemies))
            {
                Log.Engine.Warn($"[Executor] {ability.Name} aborted: no enemy around the caster any more");
                return ExecutionResult.Failure("No enemies in area around caster");
            }
            bool selfAttack = action.Type == ActionType.Attack && casterUnit != null && targetUnit == casterUnit;
            if (selfAttack)
            {
                AreaImpact.CountSelfCast(ability, casterUnit, casterUnit.Position, situation?.Enemies, CombatAPI.GetAllies(casterUnit), out _, out int alliesHit);
                if (alliesHit > Settings.AIConfig.GetAoEConfig().MaxPlayerAlliesHit)
                {
                    Log.Engine.Warn($"[Executor] {ability.Name} aborted: would hit {alliesHit} allies");
                    return ExecutionResult.Failure("AoE unsafe at execution position");
                }
            }

            // AoE 친선 사격 execution-time 재검증 (defense-in-depth).
            //   v3.117.16/18/19 부터 plan 자체가 destination-aware (effectiveCasterPosition 전달) 로 정확 판정.
            //   이 레이어는 plan↔execute drift 시나리오 가드: 이동 부분 실패 (path obstruction),
            //   캐스터 push/pull effect, plan-time destination 계산 회귀 등. 평상시 no-op.
            if (action.Type == ActionType.Attack && !selfAttack
                && casterUnit != null && targetUnit != null
                && (action.AllTargets == null || action.AllTargets.Count == 0))
            {
                var allies = CombatAPI.GetAllies(casterUnit);
                if (allies != null && !AoESafetyChecker.IsAoESafeForUnitTarget(ability, casterUnit, targetUnit, allies))
                {
                    Log.Engine.Warn($"[Executor] Execution-time ally safety FAILED: {ability.Name} -> {targetUnit.CharacterName} from ({casterUnit.Position.x:F1}, {casterUnit.Position.z:F1}) — plan↔execute drift");
                    return ExecutionResult.Failure($"AoE unsafe at execution position");
                }
            }

            // 포인트 타겟 공격 execution-time 재검증 (NeedsReplan 1-3b의 백스톱).
            //   위 두 블록은 targetUnit != null 게이트라 포인트 타겟(빈 좌표에 동결된 AoE)은
            //   생존/도달/아군안전 어느 것도 재검증되지 않았음 — 이동 부분 실패, 직전 액션의
            //   킬/넉백 등 plan↔execute drift 시 빈 자리 시전 또는 아군 오폭 가능.
            //   사역마 타겟은 위 Warp Relay 전용 점유 체크가 이미 담당하므로 제외.
            //   RequiresEnemyOccupancy=false(구역 선점형 Overwatch/Veil TurnEnding·후퇴 대시)는
            //   적 0이 정상 시전이고 시전 시점에 즉발 AoE 피해가 없으므로 블록 전체 제외
            //   (아군 안전 검사 포함 — 스탠스/이동은 즉발 피해 없음, 대시는 plan-time 안전 검증 존재).
            //   패턴 계산 실패(Try=false)는 fail-open — 정상 공격을 오탐으로 막지 않기 위함.
            if (action.Type == ActionType.Attack
                && casterUnit != null && targetUnit == null
                && !action.IsFamiliarTarget
                && action.RequiresEnemyOccupancy
                && (action.AllTargets == null || action.AllTargets.Count == 0)
                && target.Point.sqrMagnitude > 0.001f)
            {
                var liveEnemies = situation?.Enemies?.FindAll(e => e != null && e.IsConscious);
                if (liveEnemies != null
                    && CombatAPI.TryCountUnitsInPattern(ability, target.Point, casterUnit.Position, casterUnit,
                        liveEnemies, null, out int enemiesInPattern, out _)
                    && enemiesInPattern == 0)
                {
                    Log.Engine.Warn($"[Executor] Point AoE aborted: {ability.Name} at ({target.Point.x:F1}, {target.Point.z:F1}) no longer hits any enemy — plan↔execute drift");
                    return ExecutionResult.Failure("No enemies in AoE pattern at target point");
                }

                var allies = CombatAPI.GetAllies(casterUnit);
                if (allies != null && !AoESafetyChecker.IsAoESafe(ability, casterUnit, target.Point, allies))
                {
                    Log.Engine.Warn($"[Executor] Execution-time ally safety FAILED: {ability.Name} at point ({target.Point.x:F1}, {target.Point.z:F1}) from ({casterUnit.Position.x:F1}, {casterUnit.Position.z:F1}) — plan↔execute drift");
                    return ExecutionResult.Failure($"AoE unsafe at execution position");
                }
            }

            // 최종 검증 - 타겟에게 사용 가능한지
            // ★ v3.7.25: MultiTarget 능력은 LOS 체크 스킵 (Point 타겟이므로)
            if (action.AllTargets == null || action.AllTargets.Count == 0)
            {
                string reason;
                if (!CombatAPI.CanUseAbilityOn(ability, target, out reason))
                {
                    Log.Engine.Warn($"[Executor] Ability blocked: {ability.Name} - {reason}");
                    return ExecutionResult.Failure(reason);
                }
            }

            // ★ v3.5.00: 공격 시 타겟 스냅샷 저장 + 예상 피해량 기록
            var targetEntity = target.Entity as BaseUnitEntity;
            if (action.Type == ActionType.Attack && targetEntity != null && !selfAttack)
            {
                // 공격 전 타겟 상태 저장
                string targetId = targetEntity.UniqueId;
                _targetSnapshots[targetId] = new TargetSnapshot
                {
                    Target = targetEntity,
                    HPBefore = CombatCache.GetHPPercent(targetEntity),
                    WasAlive = !targetEntity.LifeState.IsDead
                };

                // ★ v3.124.1: 가한 피해 집계를 TurnEventHandler.HandleDamageDealt(실제 피해)로 이관.
                // 여기서는 실행 **시점**의 추정치라 빗나간 공격도 전과로 셌고, 이제는 이중 집계가 된다.
                // 추정치는 실행 로그 용도로만 남긴다.
                if (Main.IsDebugEnabled)
                {
                    float estimatedDamage = CombatAPI.EstimateDamage(ability, targetEntity);
                    Log.Engine.Debug($"[Executor] Attack: {ability.Name} -> {targetEntity.CharacterName}, EstDmg={estimatedDamage:F0}");
                }

                // ★ v3.8.46: Target Inertia - 공격 타겟 기록 (다음 턴 관성 보너스용)
                if (casterUnit != null)
                {
                    TeamBlackboard.Instance.SetPreviousTarget(casterUnit.UniqueId, targetEntity);
                }
            }

            // ★ v3.5.29: 캐시 무효화 - 타겟 위치가 변할 수 있는 능력
            // Attack, Debuff 등 적에게 사용하는 능력은 밀치기/이동 효과가 있을 수 있음
            if (action.Type == ActionType.Attack || action.Type == ActionType.Debuff || LifeLink.Ward != null)
            {
                // 지점을 겨냥한 광역기는 누가 밀려날지 알 수 없으므로 모두 비운다.
                // 지켜야 할 인물이 함께 다치는 전투에서는 그 인물의 남은 체력에 따라 모든 대상의 판정이 바뀐다.
                var cacheTarget = target.Entity as BaseUnitEntity;
                if (cacheTarget != null && LifeLink.Ward == null) CombatCache.InvalidateTarget(cacheTarget);
                else CombatCache.ClearAll();
                MovementAPI.ClearEvaluationCache();
            }
            else
            {
                MovementAPI.ClearPositionResults();
            }

            // ★ v3.8.98: GapCloser 캐시 무효화 - 시전자가 이동하므로
            // GapCloser(돌진/텔레포트)는 시전자 위치가 변함 → 모든 거리/타겟팅 재계산 필요
            if (action.Ability != null && AbilityDatabase.IsGapCloser(action.Ability))
            {
                var caster = action.Ability.Caster as BaseUnitEntity;
                if (caster != null)
                {
                    CombatCache.InvalidateCaster(caster);
                    MovementAPI.ClearEvaluationCache();
                }
            }

            var allTargets = action.AllTargets ?? CombatAPI.GetDelegatedTargets(ability);
            if (allTargets != null)
            {
                Log.Engine.Info($"[Executor] Cast: {ability.Name} ({allTargets.Count} explicit targets)");
                return ExecutionResult.CastAbilityMultiTarget(ability, target, allTargets);
            }

            // ★ v3.7.83: Point-target 능력 추가 로깅 (Relocate 등 실패 원인 파악)
            if (target.Point.sqrMagnitude > 0.001f && target.Entity == null)
            {
                var caster = ability.Caster as BaseUnitEntity;
                var targetNode = target.Point.GetNearestNodeXZ() as CustomGridNodeBase;
                Log.Engine.Debug($"[Executor] Point-target ability: {ability.Name}");
                Log.Engine.Debug($"[Executor]   Caster: {caster?.CharacterName} at ({caster?.Position.x:F1}, {caster?.Position.y:F1}, {caster?.Position.z:F1})");
                Log.Engine.Debug($"[Executor]   Target point: ({target.Point.x:F2}, {target.Point.y:F2}, {target.Point.z:F2})");
                if (targetNode != null)
                {
                    Log.Engine.Debug($"[Executor]   Target node: ({targetNode.XCoordinateInGrid}, {targetNode.ZCoordinateInGrid}), Walkable={targetNode.Walkable}");
                    Log.Engine.Debug($"[Executor]   Node position: ({targetNode.Vector3Position.x:F2}, {targetNode.Vector3Position.y:F2}, {targetNode.Vector3Position.z:F2})");

                    // 노드 점유 상태 확인
                    if (targetNode.TryGetUnit(out var occupant))
                    {
                        Log.Engine.Debug($"[Executor]   Node occupied by: {occupant?.CharacterName}");
                    }
                }
                else
                {
                    Log.Engine.Debug($"[Executor]   Target node: NULL (invalid position?)");
                }
            }

            // 일반 능력 실행 명령 반환
            Log.Engine.Info($"[Executor] Cast: {ability.Name} -> {GetTargetName(target)}");
            return ExecutionResult.CastAbility(ability, target);
        }

        /// <summary>
        /// ★ v3.5.00: 이전 공격 타겟의 킬 여부 확인
        /// TurnOrchestrator에서 명령 완료 후 호출
        ///
        /// ★ v3.124.2: KillMomentum 집계는 TurnEventHandler.HandleUnitDeath(전역 사망 이벤트)로 이관.
        /// 여기서는 AI 가 직접 때린 대상만 보므로 수동 조종 아군의 킬이 통째로 빠졌고,
        /// DoT·오버워치·지형 피해로 인한 사망도 놓쳤다. 로그는 "AI 유닛의 전과"로서 여전히 의미가 있어 존치.
        /// </summary>
        public void CheckForKills()
        {
            foreach (var kvp in _targetSnapshots)
            {
                var snapshot = kvp.Value;
                if (snapshot.Target == null) continue;

                // 공격 전에 살아있었는데 지금 죽었으면 킬
                if (snapshot.WasAlive && snapshot.Target.LifeState.IsDead)
                {
                    Log.Engine.Info($"[Executor] ★ Kill confirmed: {snapshot.Target.CharacterName}");
                }
            }

            _targetSnapshots.Clear();
        }

        /// <summary>
        /// ★ v3.5.00: 스냅샷 초기화 (턴 시작 시)
        /// </summary>
        public void ClearSnapshots()
        {
            _targetSnapshots.Clear();
        }

        /// <summary>
        /// 이동 실행
        /// </summary>
        private ExecutionResult ExecuteMove(PlannedAction action, Situation situation)
        {
            if (!action.MoveDestination.HasValue)
            {
                return ExecutionResult.Failure("Move destination is null");
            }

            var destination = action.MoveDestination.Value;

            // ★ v3.9.28: 이미 목적지에 있으면 이동 스킵 → 다음 액션 즉시 실행
            // 이동 후 replan 시 동일 위치로 Move 계획 → "Already at destination" → 턴 강제 종료 방지
            if (situation?.Unit != null)
            {
                try
                {
                    var currentNode = situation.Unit.Position.GetNearestNodeXZ();
                    var destNode = destination.GetNearestNodeXZ();
                    if (currentNode != null && destNode != null && currentNode == destNode)
                    {
                        Log.Engine.Info($"[Executor] Already at destination — skipping move");
                        return ExecutionResult.Continue();
                    }
                }
                catch { }
            }

            Log.Engine.Info($"[Executor] Move to: {destination}");
            return ExecutionResult.MoveTo(destination);
        }

        /// <summary>
        /// 타겟 이름 추출 (로깅용)
        /// </summary>
        private string GetTargetName(TargetWrapper target)
        {
            if (target == null) return "null";

            if (target.Entity is Kingmaker.EntitySystem.Entities.BaseUnitEntity unit)
            {
                return unit.CharacterName;
            }

            // ★ v3.0.46: 부동소수점 비교 개선
            if (target.Point.sqrMagnitude > 0.001f)
            {
                return $"Point({target.Point})";
            }

            return "unknown";
        }
    }
}
