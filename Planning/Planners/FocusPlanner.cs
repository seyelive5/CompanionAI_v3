using System.Linq;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// Pasqal 의 집중 칸(<see cref="FocusCells"/>)으로 옮겨 가며 공격하기.
    /// 칸마다 첫 공격은 공격 횟수에 들지 않으므로, AP 가 두 번 칠 만큼 남았으면 다음 칸으로 옮겨서 친다.
    /// </summary>
    public static class FocusPlanner
    {
        public static PlannedAction Plan(Situation situation, string roleName)
        {
            var spot = FindNextCell(situation);
            if (spot == null) return null;
            Log.Planning.Info($"[{roleName}] {situation.Unit.CharacterName}: moving to a focus cell to attack");
            return PlannedAction.FocusMove(spot.Vector3Position, "Attack from a focus cell");
        }

        /// <summary>지금 자리보다 나은, 옮겨 가서 공격할 칸.</summary>
        private static CustomGridNodeBase FindNextCell(Situation situation)
        {
            var unit = situation.Unit;
            if (!situation.CanMove || situation.CurrentMP <= 0f || !FocusCells.IsActive(unit) || RampagePlanner.IsActive(unit)) return null;

            int attacks = FocusCells.CountAffordableAttacks(unit);
            if (attacks == 0 || HasMovedWithoutAttacking()) return null;

            bool isFocused = FocusCells.IsFocused(unit.Position, unit);
            bool isWorthStaying = isFocused && (attacks < 2 || FocusCells.HasFreeAttack(unit.Position, unit));
            if (isWorthStaying && CombatAPI.CanAttackFrom(unit.CurrentUnwalkableNode, unit)) return null;

            return FindCell(situation, needsFreeAttack: isFocused);
        }

        /// <summary>방금 한 공격으로 이 칸의 덤을 썼고, 옮겨 가서 또 칠 칸이 있는가.</summary>
        public static bool ShouldMoveOn(Situation situation)
            => GetLastStep()?.Type == ActionType.Attack && FindNextCell(situation) != null;

        /// <summary>칸으로 옮겼는데 공격하지 않았다면 그 칸에서 칠 수 없었던 것이다. 같은 이동을 되풀이하지 않는다.</summary>
        private static bool HasMovedWithoutAttacking() => GetLastStep()?.IsFocusMove == true;

        private static PlannedAction GetLastStep()
            => TurnOrchestrator.Instance.GetCurrentTurnState()?.ExecutedActions
                .LastOrDefault(a => a.WasSuccessful == true && (a.IsFocusMove || a.Type == ActionType.Attack));

        private static CustomGridNodeBase FindCell(Situation situation, bool needsFreeAttack)
        {
            var unit = situation.Unit;
            var paths = MovementAPI.FindAllReachableTilesWithThreatsSync(unit, situation.CurrentMP);
            return MovementAPI.FindStandableNodesByDistance(unit, situation.CurrentMP).Find(node =>
                (needsFreeAttack ? FocusCells.HasFreeAttack(node.Vector3Position, unit) : FocusCells.IsFocused(node.Vector3Position, unit))
                && !CombatAPI.IsPositionInDamagingAoE(node.Vector3Position, unit)
                && !(paths.TryGetValue(node, out var path) && path.ProvokedAttacks > 0)
                && !(situation.RangePreference == RangePreference.PreferRanged && IsNextToEnemy(node, situation))
                && CombatAPI.CanAttackFrom(node, unit));
        }

        private static bool IsNextToEnemy(CustomGridNodeBase node, Situation situation)
            => situation.Enemies.Exists(e => e != null && e.IsConscious && e.DistanceToInCells(node.Vector3Position) <= 1);
    }
}
