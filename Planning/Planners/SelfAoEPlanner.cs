using System.Collections.Generic;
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
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 대상을 고르지 않고 제자리에서 쓰는 광역 공격 (칼날 춤, 분쇄, 이리 와서 심판받아라 등).
    /// 여러 개를 쓸 수 있으면 가장 많은 적에게 닿는 것을 고른다.
    /// </summary>
    public static class SelfAoEPlanner
    {
        public static PlannedAction Plan(
            Situation situation, ref float remainingAP, string roleName, Vector3? plannedPosition = null)
        {
            var config = AIConfig.GetAoEConfig();
            Vector3 position = plannedPosition ?? situation.Unit.Position;
            AbilityData best = null;
            int bestHits = 0;

            foreach (var ability in situation.AvailableAttacks)
            {
                if (!CombatAPI.IsSelfTargetedAoEAttack(ability) || !SuitsUnit(ability, situation)) continue;
                if (CombatAPI.GetEffectiveAPCost(ability) > remainingAP) continue;

                AreaImpact.CountSelfCast(ability, situation.Unit, position, situation.Enemies, situation.Allies,
                    out int enemies, out int allies);
                // 과부하는 전투에 한 번뿐이라 적이 둘은 모였을 때 쓴다.
                int needed = Mathf.Max(AbilityFacts.Of(ability).Has(AbilityFact.Overdrive) ? 2 : 1, config.SelfAoeMinAdjacentEnemies);
                bool worthwhile = enemies >= needed && allies <= config.MaxPlayerAlliesHit;
                if (Main.IsDebugEnabled)
                    Log.Planning.Debug($"[{roleName}] Self-AoE {ability.Name}: enemies={enemies}, allies={allies}, ok={worthwhile}");
                if (!worthwhile || enemies <= bestHits) continue;
                if (!IsUsableFrom(ability, situation.Unit, plannedPosition)) continue;

                best = ability;
                bestHits = enemies;
            }
            if (best == null) return null;

            float cost = CombatAPI.GetEffectiveAPCost(best);
            remainingAP -= cost;
            Log.Planning.Info($"[{roleName}] Self-AoE: {best.Name} hitting {bestHits} enemies (AP:{cost:F1})");
            return PlannedAction.SelfAttack(best, situation.Unit, $"Self-AoE hitting {bestHits} enemies", cost);
        }

        /// <summary>적을 끌어오거나 과부하로 적에게 뛰어드는 것은 근접 유닛에게만, 밀어내기만 하는 것은 원거리 유닛에게만 이득이다.</summary>
        private static bool SuitsUnit(AbilityData ability, Situation situation)
        {
            var facts = AbilityFacts.Of(ability);
            if (facts.Has(AbilityFact.EnemyPull) || facts.Has(AbilityFact.Overdrive | AbilityFact.MovesCaster)) return !situation.PrefersRanged;
            bool onlyPushes = !facts.HasAny(AbilityFact.EnemyDamage | AbilityFact.EnemyDot | AbilityFact.EnemyHardCC | AbilityFact.EnemyWeaken);
            return !onlyPushes || situation.PrefersRanged;
        }

        /// <summary>이동한 뒤에 쓸 능력은 지금 자리에서만 걸리는 제한(주변에 대상 없음 등)을 이유로 버리지 않는다.</summary>
        private static bool IsUsableFrom(AbilityData ability, BaseUnitEntity unit, Vector3? plannedPosition)
        {
            var self = new TargetWrapper(unit);
            if (!plannedPosition.HasValue) return CombatAPI.CanUseAbilityOn(ability, self, out _);
            return (!ability.IsRestricted || CombatAPI.IsRestrictedOnlyByPosition(ability))
                   && !LifeLink.Endangers(ability, self, plannedPosition.Value.GetNearestNodeXZ() as CustomGridNodeBase);
        }
    }
}
