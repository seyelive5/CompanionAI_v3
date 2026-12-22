using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 쓰면 턴이 끝나는 능력. 모든 계획의 맨 마지막에 하나만 넣는다.
    /// 앞서 계획한 이동이 있으면 옮겨 간 자리에서 쓰는 것으로 본다.
    /// </summary>
    public static class TurnEndingPlanner
    {
        /// <summary>능력이 자기 칸을 겨냥할 수 없을 때 적 쪽으로 띄우는 거리(m).</summary>
        private const float PointOffset = 1.5f;
        /// <summary>경계 사격은 이 점이 부채꼴의 방향을 정하므로 더 멀리 잡는다(m).</summary>
        private const float OverwatchOffset = 5f;

        public static PlannedAction Plan(
            Situation situation, ref float remainingAP, string roleName, Vector3? plannedPosition = null)
        {
            foreach (var ability in situation.AvailableBuffs)
            {
                if (!AbilityDatabase.IsTurnEnding(ability) || CombatAPI.IsAbilityOnCooldownWithGroups(ability)) continue;

                float cost = CombatAPI.GetEffectiveAPCost(ability);
                if (cost > remainingAP) continue;
                if (AbilityDatabase.IsSpringAttackAbility(ability) && !CombatAPI.CanUseSpringAttackAbility(situation.Unit)) continue;

                var action = NeedsEnemy(ability)
                    ? PlanOnEnemy(ability, cost, situation, plannedPosition)
                    : PlanOnSelfOrPoint(ability, cost, situation, plannedPosition);
                if (action == null)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] Turn ending: {ability.Name} has no valid target");
                    continue;
                }

                remainingAP -= cost;
                Log.Planning.Info($"[{roleName}] Turn ending: {ability.Name} -> {action.Target?.Entity?.ToString() ?? "point"}");
                return action;
            }
            return null;
        }

        private static bool NeedsEnemy(AbilityData ability)
            => ability.Blueprint.CanTargetEnemies && !ability.Blueprint.CanTargetSelf;

        private static PlannedAction PlanOnEnemy(
            AbilityData ability, float cost, Situation situation, Vector3? plannedPosition)
        {
            var facts = AbilityFacts.Of(ability);
            bool harms = facts.Has(AbilityFact.EnemyDamage);
            foreach (var enemy in OrderTargets(situation, facts))
            {
                if (!CanReach(ability, harms, enemy, situation, plannedPosition)) continue;
                return harms
                    ? PlannedAction.Attack(ability, enemy, "Turn ending attack", cost)
                    : PlannedAction.Debuff(ability, enemy, "Turn ending ability", cost);
            }
            return null;
        }

        private static bool CanReach(
            AbilityData ability, bool harms, BaseUnitEntity enemy, Situation situation, Vector3? plannedPosition)
        {
            if (harms)
                return !CombatAPI.IsTargetImmuneToDamage(enemy, situation.Unit)
                    && AttackReachability.Check(situation, ability, enemy, plannedPosition, out _) == AttackBlockReason.None;
            if (!plannedPosition.HasValue)
                return CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(enemy), out _);
            return plannedPosition.Value.GetNearestNodeXZ() is CustomGridNodeBase node
                && CombatAPI.CanTargetFromPosition(ability, node, enemy, out _);
        }

        /// <summary>
        /// 아군이 처치해야 보상이 오는 표식(맹추격)은 곧 쓰러질 적에게, 나머지는 우선 대상부터 쓴다.
        /// </summary>
        private static IEnumerable<BaseUnitEntity> OrderTargets(Situation situation, AbilityFacts facts)
        {
            var living = situation.Enemies.Where(e => e != null && e.IsConscious);
            return facts.Has(AbilityFact.EnemyDamage) || facts.Has(AbilityFact.EnemyHardCC)
                ? living.OrderByDescending(e => e == situation.BestTarget).ThenBy(e => CombatAPI.GetHPPercent(e))
                : living.OrderBy(e => CombatAPI.GetActualHP(e));
        }

        private static PlannedAction PlanOnSelfOrPoint(
            AbilityData ability, float cost, Situation situation, Vector3? plannedPosition)
        {
            var blueprint = ability.Blueprint;
            var info = AbilityDatabase.GetInfo(ability);
            bool pointTarget = (blueprint.CanTargetPoint && !blueprint.CanTargetSelf)
                || (info != null && (info.Flags & AbilityFlags.PointTarget) != 0);
            if (!pointTarget)
            {
                return CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(situation.Unit), out _)
                    ? PlannedAction.Buff(ability, situation.Unit, "Turn ending ability", cost) : null;
            }

            bool overwatch = AbilityDatabase.IsDefensiveStance(ability);
            Vector3 origin = plannedPosition ?? situation.Unit.Position;
            Vector3 point = origin;
            if (!blueprint.CanTargetSelf || overwatch)
                point += DirectionToNearestEnemy(origin, situation) * (overwatch ? OverwatchOffset : PointOffset);

            bool usable = plannedPosition.HasValue
                ? CombatAPI.CanTargetPointFromPosition(ability, origin.GetNearestNodeXZ() as CustomGridNodeBase, point, out _)
                : CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(point), out _);
            // 구역을 선점하는 능력이라 지금 그 자리에 적이 없어도 쓴다.
            return usable
                ? PlannedAction.PositionalAttack(ability, point, "Turn ending ability (point)", cost, requiresEnemyOccupancy: false)
                : null;
        }

        private static Vector3 DirectionToNearestEnemy(Vector3 origin, Situation situation)
        {
            Vector3 toNearest = Vector3.forward;
            float best = float.MaxValue;
            foreach (var enemy in situation.Enemies)
            {
                if (enemy == null || !enemy.IsConscious) continue;
                Vector3 offset = enemy.Position - origin;
                offset.y = 0f;
                if (offset.sqrMagnitude >= best || offset.sqrMagnitude < 0.01f) continue;
                best = offset.sqrMagnitude;
                toNearest = offset;
            }
            return toNearest.normalized;
        }
    }
}
