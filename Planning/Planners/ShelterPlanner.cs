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
    /// 불길 때문에 자리를 옮기기: 두목의 화염을 막아 주는 자리로 가거나, 자기 증강의 불길이 아군을 비껴가는 자리로 간다.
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
            var spot = nodes.Find(node => CombatAPI.CanAttackFrom(node, unit));
            string reason = "Attack from cover against the flames";
            if (spot == null && !IsSheltered(unit) && FlameCover.WouldDie(unit))
            {
                spot = nodes.FirstOrDefault();
                reason = "Hide from lethal flames";
            }
            return spot == null ? null : MoveTo(spot, unit, reason, roleName);
        }

        /// <summary>할 일을 마치고 턴을 넘기기 직전. 드러나 있고 이동력이 남았으면 엄폐로 물러나거나, 자기 불길에 아군이 타지 않게 비켜선다.</summary>
        public static PlannedAction PlanLastMove(BaseUnitEntity unit, TurnState state)
        {
            if (!MayLastMove(unit, state)) return null;
            if (!FlameCover.IsActive(unit)) return PlanSparingAllies(unit);
            if (IsSheltered(unit)) return null;
            var spot = FindShelteredNodes(unit, CombatAPI.GetCurrentMP(unit)).FirstOrDefault();
            return spot == null ? null : MoveTo(spot, unit, "End the turn behind cover", "LastAction");
        }

        /// <summary>자기 증강의 불길에 아군이 타면, 엄폐가 나빠지지 않고 아군이 덜 타는 가장 가까운 자리로 비켜선다.</summary>
        private static PlannedAction PlanSparingAllies(BaseUnitEntity unit)
        {
            FireRing.Count(unit.CurrentUnwalkableNode, unit, out _, out int burntHere);
            if (burntHere == 0) return null;

            var enemies = CombatAPI.GetEnemies(unit);
            float coverHere = GetCover(unit.CurrentUnwalkableNode, unit, enemies);
            float mp = CombatAPI.GetCurrentMP(unit);
            var paths = MovementAPI.FindAllReachableTilesWithThreatsSync(unit, mp);
            CustomGridNodeBase best = null;
            int fewest = burntHere;
            foreach (var node in MovementAPI.FindStandableNodesByDistance(unit, mp))
            {
                FireRing.Count(node, unit, out _, out int burnt);
                if (burnt >= fewest || (paths.TryGetValue(node, out var path) && path.ProvokedAttacks > 0)) continue;
                if (CombatAPI.IsPositionInHazardZone(node.Vector3Position, unit) || GetCover(node, unit, enemies) < coverHere) continue;
                best = node;
                fewest = burnt;
                if (burnt == 0) break;
            }
            if (best == null) return null;
            Log.Planning.Info($"[LastAction] {unit.CharacterName}: stepping aside so the fire ring burns {fewest} allies instead of {burntHere}");
            return PlannedAction.ShelterMove(best.Vector3Position, "Keep allies out of the fire ring");
        }

        private static float GetCover(CustomGridNodeBase node, BaseUnitEntity unit, List<BaseUnitEntity> enemies)
            => TileScorerPort.GetHideScoreComponents(node, unit.SizeRect, enemies).HideValue;

        /// <summary>앞선 명령이 끝나면 물러날 수도 있는가. 자리는 명령이 끝나야 정해진다.</summary>
        public static bool MayLastMove(BaseUnitEntity unit, TurnState state)
            => (FlameCover.IsActive(unit) || FireRing.IsActive(unit)) && CombatAPI.CanMove(unit) && CombatAPI.GetCurrentMP(unit) >= 1f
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
