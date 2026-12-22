using System;
using System.Collections.Generic;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility;
using Kingmaker.View.Covers;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 까마귀의 워프 중계와 서보스컬의 외삽: 사역마에게 쓴 능력이 사역마 둘레의 유닛에게 대신 걸린다.
    /// 어떤 능력을 중계할 수 있고 누가 받는지는 모두 게임 규칙에 물어본다.
    /// </summary>
    public static class FamiliarRelay
    {
        /// <summary>중계 자체가 능력의 원래 용도를 바꾸는 것은 아니므로, 재지정 설정이 있는지만 본다.</summary>
        public static bool IsRelayable(AbilityData ability) => ability?.Blueprint?.GetComponent<AbilityRedirect>() != null;

        /// <summary>지금 이 사역마에게 써서 퍼뜨릴 수 있는가. 피해 사이킥은 과충전 뒤에만 된다.</summary>
        public static bool CanRelay(AbilityData ability, BaseUnitEntity familiar)
        {
            if (familiar == null || !IsRelayable(ability)) return false;
            try
            {
                return ability.CanRedirectFromTarget(new TargetWrapper(familiar));
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarRelay] CanRelay failed for {ability.Name}");
                return false;
            }
        }

        /// <summary>적을 해치려고 중계하는 능력인가 (아니면 아군을 돕는 능력).</summary>
        public static bool IsHarmful(AbilityData ability)
        {
            switch (ability.RedirectSettings.RedirectTargetType)
            {
                case TargetType.Enemy: return true;
                case TargetType.Ally: return false;
                default:
                    return AbilityFacts.Of(ability).HasAny(
                        AbilityFact.EnemyDamage | AbilityFact.EnemyDot | AbilityFact.EnemyHardCC);
            }
        }

        /// <summary>사역마가 position 에 있을 때 중계를 받는 유닛. 사역마 자신은 뺀다.</summary>
        public static List<BaseUnitEntity> GetTargets(AbilityData ability, BaseUnitEntity familiar, Vector3 position)
        {
            var targets = new List<BaseUnitEntity>();
            try
            {
                foreach (var entity in ability.CalculateRedirectTargets(new TargetWrapper(position)))
                {
                    if (entity is BaseUnitEntity unit && unit != familiar && unit.IsConscious) targets.Add(unit);
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarRelay] GetTargets failed for {ability?.Name}");
                targets.Clear();
            }
            return targets;
        }

        /// <summary>masterPosition 에 선 주인이 position 에 있는 사역마에게 이 능력을 쓸 수 있는가 (사거리와 시야).</summary>
        public static bool CanReach(
            AbilityData ability, BaseUnitEntity master, Vector3 masterPosition, BaseUnitEntity familiar, Vector3 position)
        {
            var from = masterPosition.GetNearestNodeXZ() as CustomGridNodeBase;
            var to = position.GetNearestNodeXZ() as CustomGridNodeBase;
            if (master == null || from == null || to == null || familiar == null) return false;

            int distance = WarhammerGeometryUtils.DistanceToInCells(
                masterPosition, master.SizeRect, position, familiar.SizeRect);
            return distance <= ability.RangeCells
                   && LosCalculations.HasLos(from, master.SizeRect, to, familiar.SizeRect);
        }

        /// <summary>이번 전투에서 마지막으로 중계한 능력 ('순환의 완성' 이 되풀이하는 것). 없으면 null.</summary>
        public static AbilityData GetLastRelayed(BaseUnitEntity master)
            => master?.Parts.GetOptional<PartAbilityRedirect>()?.LastUsedAbility.Fact?.Data;
    }
}
