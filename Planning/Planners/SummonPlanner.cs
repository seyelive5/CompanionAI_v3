using System.Linq;
using Kingmaker.Code.Enums.Helper;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.Utility;
using Pathfinding;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 고른 칸에 함께 싸울 유닛을 부르는 능력의 자리 고르기.
    /// 부른 유닛은 스스로 움직여 싸우거나 적의 공격을 끌어가므로, 아군 가운데가 아니라 적에게 가장 가까운 빈칸이 좋다.
    /// </summary>
    public static class SummonPlanner
    {
        /// <summary>구역이나 강화가 아니라 유닛을 부르는 것이 목적인 능력인가.</summary>
        public static bool IsSummon(AbilityData ability)
        {
            var facts = AbilityFacts.Of(ability);
            return facts.Has(AbilityFact.Summon) && !facts.Has(AbilityFact.Zone);
        }

        /// <summary>부를 자리. 싸울 적이 없거나, 쓰다가 기회공격을 받을 처지이거나, 빈칸이 없으면 null.</summary>
        public static Vector3? FindSpot(AbilityData summon, Situation situation)
        {
            var caster = situation.Unit;
            if (!situation.HasLivingEnemies || CombatAPI.WillCauseAOO(summon, caster)) return null;
            if (!(caster.CurrentUnwalkableNode is CustomGridNodeBase origin)) return null;

            var enemies = situation.Enemies.FindAll(e => e != null && e.IsConscious);
            if (enemies.Count == 0) return null;

            var size = GetSummonSize(summon);
            int range = Mathf.CeilToInt(CombatAPI.GetAbilityRangeInTiles(summon));
            var cells = GridAreaHelper.GetNodesSpiralAround(origin, caster.SizeRect, range)
                .Where(n => n != null && n.Walkable)
                .Select(n => (Position: n.Vector3Position, Node: n, ToEnemy: enemies.Min(e => CombatAPI.GetDistanceInTiles(n.Vector3Position, e))))
                .OrderBy(c => c.ToEnemy);
            foreach (var cell in cells)
            {
                // 칸이 막혀 있으면 게임이 곁의 다른 칸으로 옮기거나 아무도 부르지 못한다.
                if (!WarhammerBlockManager.Instance.CanUnitStandOnNode(size, cell.Node)) continue;
                if (CombatAPI.IsPositionInDamagingAoE(cell.Position, caster)) continue;
                if (CombatAPI.CanUseAbilityOn(summon, new TargetWrapper(cell.Position), out _)) return cell.Position;
            }
            return null;
        }

        private static IntRect GetSummonSize(AbilityData summon)
        {
            var size = Size.Medium;
            foreach (var spawn in summon.Blueprint.ElementsArray.OfType<ContextActionSpawnMonster>())
                if (spawn.Blueprint != null && spawn.Blueprint.Size > size) size = spawn.Blueprint.Size;
            return SizePathfindingHelper.GetRectForSize(size);
        }
    }
}
