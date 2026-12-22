using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>적을 직접 겨냥하는 궁극기의 대상과, 대상이 닿는 자리를 정한다.</summary>
    public static class UltimateTargeting
    {
        /// <summary>지금 자리에서 이 궁극기를 쓸 적. 우선 대상이 닿지 않으면 닿는 다른 적을 고른다.</summary>
        public static BaseUnitEntity FindTarget(AbilityData ability, Situation situation)
            => CollectTargets(situation).Find(enemy =>
                CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(enemy), out _)
                && CombatHelpers.IsAttackSafeForTarget(ability, situation.Unit, enemy, situation.Allies));

        /// <summary>
        /// 무료 궁극기가 있는데 닿는 적이 없을 때, 궁극기를 쓸 수 있는 가장 가까운 자리로 간다.
        /// 잠재력 초월은 궁극기 외의 능력을 모두 막으므로 다가가지 않으면 턴을 버리게 된다.
        /// 다른 공격도 할 수 있는 상태라면 평소 계획에 맡긴다.
        /// </summary>
        public static PlannedAction PlanApproach(Situation situation, string roleName)
        {
            if (!situation.CanMove || situation.HasMovedThisTurn) return null;
            if (CollectionHelper.Any(situation.AvailableAttacks, a => !CombatAPI.IsUltimateAbility(a))) return null;

            var ultimates = new List<AbilityData>();
            CollectionHelper.FillWhere(situation.AvailableBuffs, ultimates, HitsEnemy);
            ultimates.AddRange(situation.AvailableAttacks.FindAll(HitsEnemy));
            if (ultimates.Count == 0) return null;

            var targets = CollectTargets(situation);
            foreach (var node in MovementAPI.FindStandableNodesByDistance(
                situation.Unit, situation.CurrentMP, avoidHazards: !situation.NeedsAoEEvacuation))
            {
                foreach (var ability in ultimates)
                {
                    var target = targets.Find(enemy => CanHitFrom(ability, node, enemy, situation));
                    if (target == null) continue;

                    Log.Planning.Info($"[{roleName}] Ultimate: moving into reach of {target.CharacterName} for {ability.Name}");
                    return PlannedAction.Move(node.Vector3Position, $"Approach for {ability.Name}");
                }
            }
            return null;
        }

        private static bool HitsEnemy(AbilityData ability)
            => CombatAPI.IsUltimateAbility(ability)
               && CombatAPI.ClassifyUltimateTarget(ability) == CombatAPI.UltimateTargetType.ImmediateAttack;

        private static bool CanHitFrom(AbilityData ability, CustomGridNodeBase node, BaseUnitEntity enemy, Situation situation)
            => CombatAPI.GetDistanceInTiles(node.Vector3Position, enemy) <= CombatAPI.GetAbilityRangeInTiles(ability)
               && CombatAPI.CanTargetFromPosition(ability, node, enemy, out _)
               && CombatHelpers.IsAttackSafeForTargetFromPosition(
                   ability, node.Vector3Position, situation.Unit, enemy, situation.Allies, logBlocked: false);

        private static List<BaseUnitEntity> CollectTargets(Situation situation)
        {
            var targets = new List<BaseUnitEntity>();
            AddTarget(targets, situation.BestTarget, situation.Unit);
            AddTarget(targets, situation.NearestEnemy, situation.Unit);
            foreach (var enemy in situation.Enemies) AddTarget(targets, enemy, situation.Unit);
            return targets;
        }

        /// <summary>궁극기의 피해 종류는 주 무기와 다를 수 있으므로, 어떤 공격도 통하지 않는 적만 뺀다.</summary>
        private static void AddTarget(List<BaseUnitEntity> targets, BaseUnitEntity enemy, BaseUnitEntity attacker)
        {
            if (enemy == null || !enemy.IsConscious || targets.Contains(enemy)) return;
            if (!CombatAPI.IsTargetInvulnerable(enemy, attacker)) targets.Add(enemy);
        }
    }
}
