using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.Diagnostics;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Planning.Planners;

namespace CompanionAI_v3.Planning.Plans
{
    public abstract partial class BasePlan
    {
        #region Post-Plan Validation (v3.8.68)

        /// <summary>
        /// ★ v3.8.68: Post-plan 공격 도달 가능 여부 검증 + 복구
        /// 1. 각 공격이 실행될 시점의 위치에서 도달 가능 여부 검증
        /// 2. 도달 불가 공격 제거 (AP 복구)
        /// 3. 모든 공격 제거 시 공격 전 버프도 제거 (AP 복구)
        /// 4. didPlanAttack 업데이트
        /// </summary>
        /// <returns>제거된 공격 수</returns>
        protected int ValidateAndRemoveUnreachableAttacks(
            List<PlannedAction> actions,
            Situation situation,
            ref bool didPlanAttack,
            ref float remainingAP)
        {
            RemoveMovesWithoutMP(actions, situation);
            RemoveBuffsLostByMoving(actions, ref remainingAP);

            // 행동은 순서대로 실행되므로, 각 공격은 "그 시점에 서 있을 자리"에서 검증한다.
            // 이동 앞에 놓인 공격까지 목적지로 검증하면 멀쩡한 공격이 지워진다.
            var invalidAttacks = new List<PlannedAction>();
            UnityEngine.Vector3 currentPosition = situation.Unit.Position;
            bool hasMoved = false;

            foreach (var action in actions)
            {
                if (!IsReachableFrom(action, situation, currentPosition, out string reason))
                {
                    invalidAttacks.Add(action);
                    Log.Planning.Warn($"[{RoleName}] Attack validation FAILED: {action.Ability.Name} -> {action.Target?.Entity} " +
                        $"({reason}, from {(hasMoved ? "planned position" : "current position")})");
                    continue;
                }

                var resulting = GetResultingPosition(action, situation.Unit, currentPosition);
                if (!resulting.HasValue) continue;
                currentPosition = resulting.Value;
                hasMoved = true;
            }

            if (invalidAttacks.Count == 0) return 0;

            // 도달 불가 공격 제거 + AP 복구
            foreach (var invalid in invalidAttacks)
            {
                actions.Remove(invalid);
                remainingAP += invalid.APCost;
                Log.Planning.Info($"[{RoleName}] ★ Removed unreachable attack: {invalid.Ability?.Name} -> {invalid.Target?.Entity?.ToString() ?? "?"}");
            }

            // didPlanAttack 업데이트
            didPlanAttack = CollectionHelper.Any(actions, a => a.Type == ActionType.Attack);

            // 모든 공격이 제거됐으면 공격 전 버프도 제거 (낭비 방지)
            if (!didPlanAttack)
            {
                // ★ v3.8.78: LINQ → CollectionHelper (0 할당)
                CollectionHelper.FillWhere(actions, _tempActions,
                    a => a.Type == ActionType.Buff && a.Ability != null && IsPreAttackBuff(a.Ability));

                for (int bi = 0; bi < _tempActions.Count; bi++)
                {
                    var buff = _tempActions[bi];
                    actions.Remove(buff);
                    remainingAP += buff.APCost;
                    Log.Planning.Info($"[{RoleName}] ★ Removed orphaned pre-attack buff: {buff.Ability?.Name} (no attacks remaining)");
                }
            }

            return invalidAttacks.Count;
        }

        /// <summary>특정 공격에만 듣는 강화를, 그 공격이 계획에 있고 AP 가 남을 때 바로 앞에 끼워 넣는다.</summary>
        protected void InsertAttackBoosts(List<PlannedAction> actions, Situation situation, ref float remainingAP)
        {
            foreach (var boost in situation.AvailableBoosts)
            {
                float cost = CombatAPI.GetAbilityAPCost(boost);
                if (cost > remainingAP) continue;

                string boosted = AbilityDatabase.GetBoostedAbility(boost);
                int index = actions.FindIndex(a => a.Ability?.Blueprint?.AssetGuid?.ToString() == boosted);
                if (index < 0 || !CombatAPI.CanUseAbilityOn(boost, new TargetWrapper(situation.Unit), out _)) continue;

                actions.Insert(index, PlannedAction.Buff(
                    boost, situation.Unit, $"Boost {actions[index].Ability.Name}", cost));
                remainingAP -= cost;
                Log.Planning.Info($"[{RoleName}] Boost {boost.Name} before {actions[index + 1].Ability.Name}");
            }
        }

        /// <summary>
        /// 계획한 행동을 마치면 MP 가 남지 않는가. MP 를 비우는 능력 뒤에는 회복 능력이 없는 한 움직일 수 없다.
        /// </summary>
        protected static bool LeavesNoMP(List<PlannedAction> actions, Situation situation)
        {
            bool spent = false;
            foreach (var action in actions) spent = LeavesNoMP(action, situation, spent);
            return spent;
        }

        private static bool LeavesNoMP(PlannedAction action, Situation situation, bool spentBefore)
        {
            if (action.Ability == null) return spentBefore;
            if (CombatAPI.AbilityClearsMPAfterUse(action.Ability, situation.Unit)) return true;
            return spentBefore && AbilityDatabase.GetExpectedMPRecovery(action.Ability) <= 0f;
        }

        private void RemoveMovesWithoutMP(List<PlannedAction> actions, Situation situation)
        {
            bool spent = false;
            for (int i = 0; i < actions.Count; i++)
            {
                spent = LeavesNoMP(actions[i], situation, spent);
                if (!spent || actions[i].Type != ActionType.Move) continue;

                Log.Planning.Info($"[{RoleName}] Removed a move ({actions[i].Reason}): an earlier ability leaves no MP");
                actions.RemoveAt(i--);
            }
        }

        /// <summary>움직이면 사라지는 버프(최적의 위치) 뒤에 이동이 있으면 버프를 뺀다. AP 만 버리기 때문이다.</summary>
        private void RemoveBuffsLostByMoving(List<PlannedAction> actions, ref float remainingAP)
        {
            bool movesLater = false;
            for (int i = actions.Count - 1; i >= 0; i--)
            {
                var action = actions[i];
                if (action.Type == ActionType.Move
                    || (action.Type == ActionType.Attack && action.Ability != null && AbilityDatabase.IsGapCloser(action.Ability)))
                {
                    movesLater = true;
                    continue;
                }
                if (!movesLater || action.Type != ActionType.Buff || action.Ability == null) continue;
                if (!AbilityFacts.Of(action.Ability).Has(AbilityFact.LostOnMove)) continue;

                actions.RemoveAt(i);
                remainingAP += action.APCost;
                Log.Planning.Info($"[{RoleName}] Removed {action.Ability.Name}: the plan moves afterwards and would lose it");
            }
        }

        private static bool IsReachableFrom(
            PlannedAction action, Situation situation, UnityEngine.Vector3 position, out string reason)
        {
            reason = null;
            if (action.Type != ActionType.Attack && action.Type != ActionType.Debuff) return true;
            if (action.Ability == null) return true;
            // 중계는 앞선 재배치로 사역마가 옮겨 간 자리에서 계획했다. 실제 위치는 실행 직전에 확인한다.
            if (action.IsFamiliarTarget) return true;
            if (!(action.Target?.Entity is BaseUnitEntity target)) return true;  // Point 타겟은 실행 직전 패턴 검사가 담당

            if (target == situation.Unit)
            {
                AreaImpact.CountSelfCast(action.Ability, situation.Unit, position, situation.Enemies, null, out int hits, out _);
                reason = "nobody around";
                return hits > 0;
            }

            var node = position.GetNearestNodeXZ() as CustomGridNodeBase;
            return node == null || CombatAPI.CanTargetFromPosition(action.Ability, node, target, out reason);
        }

        /// <summary>
        /// origin 에서 이 행동을 하고 나면 유닛이 서 있을 위치. 위치가 바뀌지 않는 행동이면 null.
        /// 돌진(갭클로저)은 Attack 타입이지만 착지점으로 이동하므로 함께 본다.
        /// </summary>
        private static UnityEngine.Vector3? GetResultingPosition(
            PlannedAction action, BaseUnitEntity unit, UnityEngine.Vector3 origin)
        {
            if (action.Type == ActionType.Move)
                return action.MoveDestination ?? action.Target?.Point;
            if (action.Type != ActionType.Attack || action.Ability == null || !AbilityDatabase.IsGapCloser(action.Ability))
                return null;
            if (action.MoveDestination.HasValue) return action.MoveDestination;

            return action.Target?.Entity is BaseUnitEntity target
                ? GetAdjacentStop(unit, origin, target)
                : action.Target?.Point;
        }

        /// <summary>
        /// 유닛을 겨냥한 돌진이 멈추는 자리. 게임은 경로에서 대상이 닿는 첫 칸에 세우므로
        /// 대상 쪽에서 출발점 쪽으로 되짚어 가며 대상과 겹치지 않는 첫 칸을 찾는다.
        /// </summary>
        private static UnityEngine.Vector3 GetAdjacentStop(
            BaseUnitEntity unit, UnityEngine.Vector3 origin, BaseUnitEntity target)
        {
            UnityEngine.Vector3 toOrigin = origin - target.Position;
            int steps = UnityEngine.Mathf.CeilToInt(CombatAPI.MetersToTiles(toOrigin.magnitude) * 2f);
            for (int i = 1; i < steps; i++)
            {
                var candidate = target.Position + toOrigin * ((float)i / steps);
                int distance = WarhammerGeometryUtils.DistanceToInCells(
                    candidate, unit.SizeRect, target.Position, target.SizeRect);
                if (distance >= 1) return candidate;
            }
            return origin;
        }

        /// <summary>지금까지 계획된 행동을 모두 마쳤을 때의 위치. 이동 계획이 없으면 null.</summary>
        protected static UnityEngine.Vector3? GetPlannedCasterPosition(List<PlannedAction> actions, Situation situation)
        {
            UnityEngine.Vector3? planned = null;
            foreach (var action in actions)
                planned = GetResultingPosition(action, situation.Unit, planned ?? situation.Unit.Position) ?? planned;
            return planned;
        }

        /// <summary>지금까지 계획한 이동을 마친 자리에서 공격 가능한 적을 다시 계산한다.</summary>
        protected void RecalculateHittableAfterPlannedMove(List<PlannedAction> actions, Situation situation)
        {
            var destination = GetPlannedCasterPosition(actions, situation);
            if (destination.HasValue)
                RecalculateHittableFromDestination(situation, destination.Value);
        }

        /// <summary>
        /// ★ v3.8.68: 공격 전 버프 여부 판별
        /// </summary>
        private static bool IsPreAttackBuff(AbilityData ability)
        {
            var timing = AbilityDatabase.GetTiming(ability);
            return timing == AbilityTiming.PreAttackBuff || timing == AbilityTiming.RighteousFury;
        }

        /// <summary>
        /// ★ v3.8.76: 전략 옵션 평가 (공격-이동 조합 선택)
        /// Emergency/Reload Phase 이후, 공격/이동 Phase 전에 호출
        /// </summary>
        protected TacticalEvaluation EvaluateTacticalOptions(List<PlannedAction> actions, Situation situation)
        {
            if (LeavesNoMP(actions, situation) || !TacticalOptionEvaluator.ShouldEvaluate(situation))
                return null;

            bool needsRetreat = ShouldRetreat(situation);
            var result = TacticalOptionEvaluator.Evaluate(situation, needsRetreat, RoleName);
            // ★ v3.20.1: TacticalEval 결정 JSON 리포트에 기록
            if (result != null)
                CombatReportCollector.Instance.LogPhase($"TacticalEval: {result}");
            return result;
        }

        /// <summary>
        /// ★ v3.8.76: 전략 평가 결과를 Plan 실행에 적용
        /// MoveToAttack → 이동 액션 생성 + HittableEnemies 재계산
        /// AttackThenRetreat → deferRetreat=true
        /// </summary>
        protected PlannedAction ApplyTacticalStrategy(
            TacticalEvaluation eval,
            Situation situation,
            out bool shouldMoveBeforeAttack,
            out bool shouldDeferRetreat)
        {
            shouldMoveBeforeAttack = false;
            shouldDeferRetreat = false;

            if (eval == null || !eval.WasEvaluated)
                return null;

            switch (eval.ChosenStrategy)
            {
                case TacticalStrategy.AttackFromCurrent:
                    // 이동 불필요 - 현재 위치에서 공격 진행
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{RoleName}] TacticalStrategy: AttackFromCurrent (hittable={eval.ExpectedHittableCount})");
                    break;

                case TacticalStrategy.MoveToAttack:
                    // 공격 전 이동 필요
                    shouldMoveBeforeAttack = true;
                    if (eval.MoveDestination.HasValue)
                    {
                        // HittableEnemies 재계산
                        RecalculateHittableFromDestination(situation, eval.MoveDestination.Value);
                        Log.Planning.Info($"[{RoleName}] TacticalStrategy: MoveToAttack → ({eval.MoveDestination.Value.x:F1},{eval.MoveDestination.Value.z:F1}), hittable={eval.ExpectedHittableCount}");
                        return PlannedAction.Move(eval.MoveDestination.Value,
                            $"Tactical pre-attack move (hittable: {eval.ExpectedHittableCount})");
                    }
                    break;

                case TacticalStrategy.AttackThenRetreat:
                    // 공격 먼저, 후퇴는 나중에
                    shouldDeferRetreat = true;
                    Log.Planning.Info($"[{RoleName}] TacticalStrategy: AttackThenRetreat (attack first, retreat after)");
                    break;

                case TacticalStrategy.MoveOnly:
                    // 공격 불가 - Phase 8에서 이동 처리
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{RoleName}] TacticalStrategy: MoveOnly (no attack possible)");
                    break;
            }

            return null;
        }

        /// <summary>
        /// ★ v3.8.76: 이동 후 위치에서 HittableEnemies 재계산
        ///
        /// 핵심 문제: SituationAnalyzer는 턴 시작 위치에서 HittableEnemies를 판정하지만,
        /// Phase 1.6 후퇴/Phase 8 이동 후에는 새 위치에서 LOS/사거리가 달라짐.
        /// 이동이 계획된 후 공격 Phase 전에 호출하여 정확한 공격 대상 목록 유지.
        ///
        /// 이것이 없으면: 이동 후 도달 불가 공격 계획 → ValidateAndRemoveUnreachableAttacks에서 사후 제거 → AP 낭비
        /// 이것이 있으면: 이동 목적지에서 실제 공격 가능한 적만 대상으로 공격 계획
        /// </summary>
        protected void RecalculateHittableFromDestination(Situation situation, Vector3 destination)
        {
            var destNode = destination.GetNearestNodeXZ() as CustomGridNodeBase;
            if (destNode == null)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{RoleName}] RecalculateHittable: destination node not found");
                return;
            }

            var unit = situation.Unit;
            int oldCount = situation.HittableEnemies.Count;
            // ★ v3.9.10: new List<> → 정적 리스트 재사용 (GC 할당 제거)
            _sharedOldHittable.Clear();
            _sharedOldHittable.AddRange(situation.HittableEnemies);

            // 이동 후 위치에서 각 적의 도달 가능성 재검사
            // AvailableAttacks 중 하나라도 해당 적을 타겟 가능하면 Hittable
            _sharedNewHittable.Clear();

            foreach (var enemy in situation.Enemies)
            {
                if (enemy == null || enemy.LifeState.IsDead) continue;
                // ★ v3.40.8: 데미지 면역 적 제외 (구조물 등)
                if (CombatAPI.IsTargetImmuneToDamage(enemy, situation.Unit)) continue;

                bool canHit = false;
                foreach (var attack in situation.AvailableAttacks)
                {
                    if (CombatHelpers.ShouldExcludeFromAttack(attack, false)) continue;

                    // 공격 선택(AttackPlanner)과 같은 판정을 써야 "칠 수 있다던 적을 못 고르는" 불일치가 없다.
                    if (AttackReachability.Check(situation, attack, enemy, destination, out _) == AttackBlockReason.None)
                    {
                        canHit = true;
                        break;
                    }
                }

                if (canHit)
                    _sharedNewHittable.Add(enemy);
            }

            // Situation 업데이트
            situation.HittableEnemies.Clear();
            for (int i = 0; i < _sharedNewHittable.Count; i++)
                situation.HittableEnemies.Add(_sharedNewHittable[i]);

            // BestTarget이 더 이상 Hittable이 아니면 새 BestTarget 선택
            if (situation.BestTarget != null && !_sharedNewHittable.Contains(situation.BestTarget))
            {
                var oldBest = situation.BestTarget;
                situation.BestTarget = _sharedNewHittable.Count > 0 ? _sharedNewHittable[0] : null;
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{RoleName}] BestTarget changed after move: {oldBest.CharacterName} → {situation.BestTarget?.CharacterName ?? "null"}");
            }

            Log.Planning.Info($"[{RoleName}] ★ RecalculateHittable from ({destination.x:F1},{destination.z:F1}): {oldCount} → {_sharedNewHittable.Count} hittable");

            // 소실된 타겟 로깅 (디버그)
            if (_sharedNewHittable.Count < oldCount)
            {
                int logged = 0;
                foreach (var enemy in _sharedOldHittable)
                {
                    if (!_sharedNewHittable.Contains(enemy))
                    {
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[{RoleName}] Lost target after move: {enemy.CharacterName}");
                        if (++logged >= 3) break;
                    }
                }
            }
        }

        #endregion
    }
}
