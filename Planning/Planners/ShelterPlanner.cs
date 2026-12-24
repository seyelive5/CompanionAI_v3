using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 두목의 화염을 막아 주는 자리로 옮기기.
    /// 공격하고 나면 이동력이 사라지는 일이 많으므로, 되도록 공격하기 전에 엄폐한 채 적을 칠 수 있는 자리로 먼저 간다.
    /// </summary>
    public static class ShelterPlanner
    {
        /// <summary>차례를 시작할 때. 엄폐한 채 칠 수 있는 자리가 없으면 평소대로 싸우고, 한 번 맞으면 쓰러질 유닛만 숨는다.</summary>
        public static PlannedAction Plan(Situation situation, string roleName)
        {
            var unit = situation.Unit;
            if (!FlameCover.IsActive(unit) || !situation.CanMove || situation.CurrentMP <= 0f || FlameCover.ShouldStay(unit)) return null;
            if (TurnOrchestrator.Instance.GetCurrentTurnState()?.HasExecuted(a => a.IsShelterMove) == true) return null;

            var nodes = FindShelteredNodes(unit, situation.CurrentMP);
            var spot = nodes.Find(node => FlameCover.CanAttackFrom(node, unit));
            string reason = "Attack from cover against the flames";
            if (spot == null && !IsSheltered(unit) && FlameCover.WouldDie(unit))
            {
                spot = nodes.FirstOrDefault();
                reason = "Hide from lethal flames";
            }
            return spot == null ? null : MoveTo(spot, unit, reason, roleName);
        }

        /// <summary>할 일을 마치고 턴을 넘기기 직전. 드러나 있고 이동력이 남았으면 엄폐로 물러난다.</summary>
        public static PlannedAction PlanLastMove(BaseUnitEntity unit, TurnState state)
        {
            if (!MayLastMove(unit, state) || IsSheltered(unit)) return null;
            var spot = FindShelteredNodes(unit, CombatAPI.GetCurrentMP(unit)).FirstOrDefault();
            return spot == null ? null : MoveTo(spot, unit, "End the turn behind cover", "LastAction");
        }

        /// <summary>앞선 명령이 끝나면 물러날 수도 있는가. 자리는 명령이 끝나야 정해진다.</summary>
        public static bool MayLastMove(BaseUnitEntity unit, TurnState state)
            => FlameCover.IsActive(unit) && CombatAPI.CanMove(unit) && CombatAPI.GetCurrentMP(unit) >= 1f
               && !state.MovementBlockedThisTurn && !RampagePlanner.IsActive(unit)
               && state.ExecutedActions.LastOrDefault()?.IsShelterMove != true;

        private static bool IsSheltered(BaseUnitEntity unit) => FlameCover.GetShelter(unit.Position, unit) != FlameCover.Shelter.None;

        /// <summary>갈 수 있는 엄폐 자리. 피해 지대가 아닌 자리, 화염을 모두 막아 주는 자리, 가까운 자리 순이다.</summary>
        private static List<CustomGridNodeBase> FindShelteredNodes(BaseUnitEntity unit, float mp)
            => MovementAPI.FindStandableNodesByDistance(unit, mp)
                .FindAll(node => FlameCover.GetShelter(node.Vector3Position, unit) != FlameCover.Shelter.None)
                .OrderBy(node => CombatAPI.IsPositionInHazardZone(node.Vector3Position, unit))
                .ThenByDescending(node => FlameCover.GetShelter(node.Vector3Position, unit)).ToList();

        private static PlannedAction MoveTo(CustomGridNodeBase node, BaseUnitEntity unit, string reason, string source)
        {
            Log.Planning.Info($"[{source}] {unit.CharacterName}: {reason} ({FlameCover.GetShelter(node.Vector3Position, unit)})");
            return PlannedAction.ShelterMove(node.Vector3Position, reason);
        }
    }
}
