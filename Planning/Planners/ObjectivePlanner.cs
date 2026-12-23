using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using Kingmaker.View.MapObjects.InteractionComponentBase;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 적을 쓰러뜨리는 것만으로는 끝나지 않는 전투의 목표물(구조물 파괴, 장치 조작)을 처리한다.
    /// 한 번에 한 가지만 계획한다. 결과에 따라 전투 상황이 크게 바뀌므로 실행한 뒤 다시 판단한다.
    /// </summary>
    public static class ObjectivePlanner
    {
        /// <summary>성공률이 이만큼 높은 동료가 닿을 수 있으면 그 동료에게 맡긴다.</summary>
        private const int BetterOperatorMargin = 15;

        /// <summary>목표물에 할 일. 없으면 null 이고 평소대로 계획한다.</summary>
        public static PlannedAction Plan(Situation situation, string roleName, float remainingAP)
        {
            var unit = situation.Unit;
            if (unit.IsPet) return null;

            var lure = PlanLure(situation, roleName);
            if (lure != null) return lure;

            var objectives = ObjectiveScanner.FindActive();
            objectives.RemoveAll(o => o.Info.Effect == ObjectiveEffect.OpensPath);
            // 길을 여는 장치는 걸어서도 쏘아서도 닿을 적이 없을 때만 찾는다.
            if (IsCutOff(situation)) objectives = ObjectiveScanner.FindActive();
            if (objectives.Count == 0) return null;

            // 눈앞의 적을 끝낼 수 있으면 증원이나 지속 피해를 막는 일보다 그쪽이 먼저다.
            bool canFinishEnemy = situation.CanKillBestTarget && situation.HasHittableEnemies;
            // 여럿을 모두 처리해야 하는 묶음은 일부만 하고 두면 되돌아가므로 하나라도 했으면 끝까지 한다.
            bool IsPressing(CombatObjective o) => o.Info.IsUrgent || ObjectiveScanner.IsPartlyDone(o.Info);
            var wanted = objectives.FindAll(o => !canFinishEnemy || IsPressing(o));

            // 급한 것, 장치, 체력이 많이 남은 구조물 순. 함께 부숴야 하는 구조물은 많이 남은 쪽부터 때려야 비슷하게 줄어든다.
            var ordered = wanted.OrderByDescending(o => o.Info.IsUrgent).ThenByDescending(IsPressing).ThenByDescending(o => o.Switch != null).ThenByDescending(o => o.HitPoints).ToList();
            var nodes = CollectNodes(situation);
            foreach (var objective in ordered)
            {
                var action = objective.Switch != null
                    ? PlanSwitch(objective, situation, nodes, remainingAP)
                    : PlanStructure(objective, objectives, situation, nodes, remainingAP);
                if (action != null) return Announce(action, objective, roleName);
            }

            foreach (var objective in ordered)
            {
                // 증원 사이에 적이 하나도 없으면 급하지 않은 목표물에도 미리 다가간다.
                var step = IsPressing(objective) || !situation.HasLivingEnemies ? PlanLongApproach(objective, situation, nodes) : null;
                if (step != null) return Announce(step, objective, roleName);
            }
            return null;
        }

        /// <summary>지금 노릴 구조물이 있는가. 재장전한 뒤 적을 쏘기 전에 다시 판단해야 하는지 정한다.</summary>
        public static bool HasStructureTarget()
            => ObjectiveScanner.FindActive().Exists(o => o.Structure != null && o.Info.Effect != ObjectiveEffect.OpensPath);

        /// <summary>AP 가 없어도 제자리에서 목표물에 할 수 있는 일이 있는가.</summary>
        public static bool HasFreeAction(BaseUnitEntity unit)
        {
            var objectives = ObjectiveScanner.FindActive();
            if (objectives.Count == 0 || unit.IsPet) return false;
            if (objectives.Exists(o => o.Info.Effect == ObjectiveEffect.OpensPath) && MovementAPI.IsConnectedToAny(unit, CombatAPI.GetEnemies(unit)))
                objectives.RemoveAll(o => o.Info.Effect == ObjectiveEffect.OpensPath);

            var attacks = CombatAPI.GetZeroAPAttacks(unit).FindAll(StructureAttack.IsSuitable);
            return objectives.Exists(o => o.Switch != null
                ? o.Switch.ActionPointsCost <= 0 && !WasTriedThisTurn(o.Switch) && o.Switch.IsEnoughCloseForInteraction(unit)
                : attacks.Exists(a => CombatAPI.CanUseAbilityOn(a, new TargetWrapper(o.Structure), out _)));
        }

        private static PlannedAction Announce(PlannedAction action, CombatObjective objective, string roleName)
        {
            Log.Planning.Info($"[{roleName}] Objective {objective.Name} ({objective.Info.Effect}): {action.Reason}");
            return action;
        }

        /// <summary>이번 턴에 갈 수 있는 칸(가까운 순). 목표물 때문에 움직이는 것은 턴마다 한 번이다.</summary>
        private static List<CustomGridNodeBase> CollectNodes(Situation situation)
        {
            bool alreadyMoved = TurnOrchestrator.Instance?.GetCurrentTurnState()
                ?.HasExecuted(a => a.IsObjective && a.Type == ActionType.Move) == true;
            return situation.CanMove && situation.CurrentMP > 0f && !alreadyMoved
                ? MovementAPI.FindStandableNodesByDistance(situation.Unit, situation.CurrentMP)
                : new List<CustomGridNodeBase>();
        }

        /// <summary>살아 있는 적이 있지만 지금 칠 수도, 쏠 자리로 갈 수도, 걸어서 다가갈 수도 없는가.</summary>
        private static bool IsCutOff(Situation situation)
            => situation.HasLivingEnemies && !situation.HasHittableEnemies
               && !MovementAPI.IsConnectedToAny(situation.Unit, situation.Enemies)
               && !MovementPlanner.HasRangedAttackPosition(situation);

        #region 폭발 유도

        /// <summary>
        /// 적 두목의 폭발이 우리 공격이 통하지 않는 구조물에 떨어지도록, 두목에게 가장 가까운 유닛이 그 곁에 서게 한다.
        /// 한 명이면 충분하므로 이미 되어 있으면 아무도 움직이지 않는다.
        /// </summary>
        private static PlannedAction PlanLure(Situation situation, string roleName)
        {
            var unit = situation.Unit;
            var focus = BlastLure.GetFocus(unit);
            if (focus == null || BlastLure.IsBaitSet(unit)) return null;

            var nodes = CollectNodes(situation);
            var bait = nodes.Find(n => BlastLure.IsBaitPosition(n.Vector3Position, unit));
            if (bait == null && !IsClosestToFocus(focus, situation)) return null;

            var step = bait != null
                ? PlannedAction.MoveToObjective(bait.Vector3Position, $"Lure the blast onto {focus.CharacterName}")
                : PlanStepTowards(focus.Position, situation, nodes);
            if (step != null) Log.Planning.Info($"[{roleName}] Blast lure ({focus.CharacterName}): {step.Reason}");
            return step;
        }

        /// <summary>이번 턴에 아무 데도 닿지 않으면 가장 가까운 한 명만 미리 다가간다.</summary>
        private static bool IsClosestToFocus(BaseUnitEntity focus, Situation situation)
        {
            float own = CombatAPI.GetDistanceInTiles(situation.Unit, focus);
            return !CollectionHelper.Any(situation.Allies, ally => ally != null && ally != situation.Unit && !ally.IsPet
                && ally.IsConscious && ally.State.CanMove && TurnOrchestrator.Instance.ShouldControl(ally)
                && CombatAPI.GetDistanceInTiles(ally, focus) < own);
        }

        #endregion

        #region 장치

        private static PlannedAction PlanSwitch(
            CombatObjective objective, Situation situation, List<CustomGridNodeBase> nodes, float remainingAP)
        {
            var unit = situation.Unit;
            var target = objective.Switch;
            if (target.ActionPointsCost > remainingAP || WasTriedThisTurn(target) || !IsBestOperator(objective, situation)) return null;

            if (target.IsEnoughCloseForInteraction(unit))
            {
                string item = objective.SpentItem;
                return PlannedAction.Interact(target, objective.MaySpendItems,
                    $"Operate ({objective.GetSuccessChance(unit)}% chance{(item != null ? $", spends {item}" : "")})");
            }

            var node = nodes.Find(n => target.IsEnoughCloseForInteraction(n.Vector3Position));
            return node == null ? null : PlannedAction.MoveToObjective(node.Vector3Position, "Move to operate");
        }

        /// <summary>조작 명령이 도중에 끊기면 AP 도 장치 상태도 그대로라, 같은 계획을 끝없이 다시 세우게 된다.</summary>
        private static bool WasTriedThisTurn(InteractionPart target)
            => TurnOrchestrator.Instance.GetCurrentTurnState()?.HasExecuted(a => a.Interaction == target) == true;

        private static bool IsBestOperator(CombatObjective objective, Situation situation)
        {
            int chance = objective.GetSuccessChance(situation.Unit);
            return chance > 0 && !CollectionHelper.Any(situation.Allies, ally => IsBetterOperator(objective, ally, situation.Unit, chance));
        }

        /// <summary>
        /// 이 동료에게 맡기는 편이 나은가. 이미 행동한 동료는 다음 라운드에나 올 수 있으므로, 실패하면 끝인 판정일 때만 기다린다.
        /// </summary>
        private static bool IsBetterOperator(CombatObjective objective, BaseUnitEntity ally, BaseUnitEntity unit, int chance)
        {
            if (ally == null || ally == unit || ally.IsPet || !ally.State.CanAct || !ally.State.CanMove
                || !TurnOrchestrator.Instance.ShouldControl(ally)) return false;
            // 길이 끊긴 유닛만 이 장치를 찾는다. 건너편을 쏠 수 있는 동료에게 미루면 아무도 열지 않는다.
            if (objective.Info.Effect == ObjectiveEffect.OpensPath) return false;
            if (!objective.HasSingleChance && TeamBlackboard.Instance.HasActedThisRound(ally)) return false;

            // 급한 장치는 여러 턴에 걸쳐서도 다가가므로, 기회가 한 번뿐이면 두 턴 거리의 동료까지 기다린다.
            int turns = objective.HasSingleChance && objective.Info.IsUrgent ? 2 : 1;
            float reach = CombatAPI.GetNextTurnMP(ally) * turns + objective.Switch.ApproachRadius;
            return CombatAPI.GetDistanceInTiles(objective.Position, ally) <= reach
                && objective.GetSuccessChance(ally) >= chance + BetterOperatorMargin;
        }

        #endregion

        #region 구조물

        private static PlannedAction PlanStructure(
            CombatObjective objective, List<CombatObjective> all, Situation situation, List<CustomGridNodeBase> nodes, float remainingAP)
        {
            var attacks = RankAttacks(objective, all, situation, remainingAP);
            if (attacks.Count == 0) return null;

            var here = attacks.Find(a => CanAttackFrom(a, situation.Unit.CurrentUnwalkableNode, situation.Unit.Position, objective, situation));
            if (here != null)
                return PlannedAction.AttackStructure(here, objective.Structure,
                    $"Break structure (HP={objective.HitPoints})", CombatAPI.GetEffectiveAPCost(here));

            var node = nodes.Find(n => attacks.Exists(a => CanAttackFrom(a, n, n.Vector3Position, objective, situation)));
            return node == null ? null : PlannedAction.MoveToObjective(node.Vector3Position, $"Move to break structure (HP={objective.HitPoints})");
        }

        /// <summary>이 구조물에 쓸 공격을 AP 당 피해가 큰 순으로.</summary>
        private static List<AbilityData> RankAttacks(
            CombatObjective objective, List<CombatObjective> all, Situation situation, float remainingAP)
        {
            var ranked = new List<(AbilityData Ability, float Value)>();
            foreach (var ability in situation.AvailableAttacks)
            {
                float cost = CombatAPI.GetEffectiveAPCost(ability);
                if (cost > remainingAP || !StructureAttack.IsSuitable(ability)) continue;

                var damage = StructureAttack.PredictDamage(ability, objective.Structure);
                if (damage.Max <= 0 || BreaksTooEarly(objective, all, situation, damage)) continue;
                ranked.Add((ability, (damage.Min + damage.Max) / Mathf.Max(1f, cost)));
            }
            return ranked.OrderByDescending(r => r.Value).Select(r => r.Ability).ToList();
        }

        /// <summary>
        /// 함께 부숴야 하는 구조물을 혼자 먼저 끝내 버리는가. 나머지를 팀이 한 라운드 안에 부술 수 있을 때만 끝낸다.
        /// </summary>
        private static bool BreaksTooEarly(CombatObjective objective, List<CombatObjective> all, Situation situation, (int Min, int Max) damage)
        {
            if (!objective.Info.DestroyTogether || damage.Max < objective.HitPoints) return false;

            int attackers = 1 + CollectionHelper.CountWhere(situation.Allies,
                a => a != null && a != situation.Unit && !a.IsPet && a.IsConscious && TurnOrchestrator.Instance.ShouldControl(a));
            return all.Exists(o => o != objective && o.Info == objective.Info && o.HitPoints > (damage.Min + damage.Max) / 2 * attackers);
        }

        private static bool CanAttackFrom(
            AbilityData ability, CustomGridNodeBase node, Vector3 position, CombatObjective objective, Situation situation)
        {
            var structure = objective.Structure;
            // 게임의 사거리 판정은 무거우므로 확실히 먼 칸은 먼저 거른다.
            int size = Mathf.Max(structure.SizeRect.Width, structure.SizeRect.Height) + 1;
            if (CombatAPI.GetDistanceInTiles(position, objective.Position) > CombatAPI.GetAbilityRangeInTiles(ability) + size) return false;

            bool reachable = node == situation.Unit.CurrentUnwalkableNode
                ? CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(structure), out _)
                : CombatAPI.CanTargetFromPosition(ability, node, structure, out _);
            return reachable && !IsInBlast(objective, position, situation)
                && StructureAttack.IsSafe(ability, position, situation.Unit, structure, situation.Allies);
        }

        /// <summary>부서지면서 터지는 구조물 곁에 자신이나 파티원이 있는가.</summary>
        private static bool IsInBlast(CombatObjective objective, Vector3 position, Situation situation)
        {
            int blast = objective.Info.BlastTiles;
            if (blast <= 0) return false;
            return CombatAPI.GetDistanceInTiles(position, objective.Position) <= blast
                || CollectionHelper.Any(situation.Allies, a => a != null && a != situation.Unit && a.IsConscious && a.IsInPlayerParty
                    && CombatAPI.GetDistanceInTiles(objective.Position, a) <= blast);
        }

        #endregion

        /// <summary>
        /// 이번 턴에 닿지 않는 목표물 쪽으로 간다. 장치는 조작을 맡은 동료가, 구조물은 지금 칠 적이 없는 동료가 간다.
        /// </summary>
        private static PlannedAction PlanLongApproach(CombatObjective objective, Situation situation, List<CustomGridNodeBase> nodes)
        {
            if (nodes.Count == 0) return null;
            bool goes = objective.Switch != null
                ? !WasTriedThisTurn(objective.Switch) && IsBestOperator(objective, situation) && !objective.Switch.IsEnoughCloseForInteraction(situation.Unit)
                : !situation.HasHittableEnemies && situation.AvailableAttacks.Exists(StructureAttack.IsSuitable)
                    && !situation.AvailableAttacks.Exists(a => StructureAttack.IsSuitable(a)
                        && CombatAPI.CanUseAbilityOn(a, new TargetWrapper(objective.Structure), out _));
            if (!goes) return null;

            return PlanStepTowards(objective.Position, situation, nodes);
        }

        /// <summary>갈 수 있는 칸 가운데 목적지에 가장 가까운 칸으로 간다. 한 칸도 가까워지지 않으면 null.</summary>
        private static PlannedAction PlanStepTowards(Vector3 destination, Situation situation, List<CustomGridNodeBase> nodes)
        {
            if (nodes.Count == 0) return null;
            float DistanceFrom(Vector3 position) => CombatAPI.GetDistanceInTiles(position, destination);
            var closest = nodes.OrderBy(n => DistanceFrom(n.Vector3Position)).First();
            return DistanceFrom(closest.Vector3Position) > DistanceFrom(situation.Unit.Position) - 1f
                ? null
                : PlannedAction.MoveToObjective(closest.Vector3Position, $"Approach ({DistanceFrom(closest.Vector3Position):F0} tiles left)");
        }
    }
}
