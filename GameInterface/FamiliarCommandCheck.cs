using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 계획해 둔 사역마 명령이 지금도 뜻이 있는지 본다. 명령은 주인이 자기 자신이나 빈 칸에 쓰는 모양이 많아
    /// 대상만 보는 일반 검사로는 앞선 행동 때문에 헛일이 된 것을 알 수 없다. 다시 계획할지 정할 때와 실행 직전에 함께 쓴다.
    /// </summary>
    public static class FamiliarCommandCheck
    {
        /// <summary>쓰면 안 되는 이유. 문제가 없거나 사역마 명령이 아니면 null.</summary>
        public static string WhyStale(PlannedAction action, Situation situation)
        {
            var command = FamiliarAbilities.Get(action.Ability);
            if (command == FamiliarCommand.None && !action.IsRelay) return null;

            var master = action.Ability.Caster as BaseUnitEntity;
            var pet = FamiliarAPI.GetFamiliar(master);
            if (pet == null) return "familiar is gone";
            if (command == FamiliarCommand.Reactivate) return pet.IsConscious ? "familiar is already up" : null;
            if (!pet.IsConscious) return "familiar is down";
            if (action.IsRelay) return WhyRelayStale(action, master, pet);

            var target = action.Target?.Entity as BaseUnitEntity;
            if (target != null && !target.IsConscious) return "target is down";

            switch (command)
            {
                case FamiliarCommand.Howl:
                case FamiliarCommand.PurificationDischarge:
                case FamiliarCommand.EvilEye:
                    return HasEnemyNear(pet, command, situation) ? null : "no enemy near the familiar";
                case FamiliarCommand.ImmateriumEmbrace:
                    if (!HasEnemyNear(pet, command, situation)) return "no enemy near the familiar";
                    return HasFriendNear(pet, master, FamiliarAbilities.GetRadius(command)) ? "an ally is near the familiar" : null;
                case FamiliarCommand.RepeatRelay:
                    return WhyRepeatStale(master, pet);
                case FamiliarCommand.BlindingStrike:
                    if (IsTaken(action.Target.Point, pet)) return "landing cell is taken";
                    return HasEnemyBeside(action.Target.Point, pet, situation) ? null : "no enemy beside the landing cell";
                case FamiliarCommand.Rush:
                    return EagleRush.WhyStale(action.Ability, action.AllTargets[0].Point, action.AllTargets[1].Point, situation?.Enemies);
                case FamiliarCommand.ObstructVision:
                case FamiliarCommand.ScreenGlide:
                    return IsTaken(action.AllTargets[1].Point, pet) ? "landing cell is taken" : null;
                default:
                    return null;
            }
        }

        private static string WhyRelayStale(PlannedAction action, BaseUnitEntity master, BaseUnitEntity pet)
        {
            var targets = FamiliarRelay.GetTargets(action.Ability, pet, pet.Position);
            if (targets.Count == 0) return "nobody around the familiar";
            bool harmful = action.Type == ActionType.Debuff;
            return harmful && targets.Exists(t => !master.IsEnemy(t)) ? "an ally would be hit by the relay" : null;
        }

        private static string WhyRepeatStale(BaseUnitEntity master, BaseUnitEntity pet)
        {
            var last = FamiliarRelay.GetLastRelayed(master);
            if (last == null) return "nothing to repeat";
            var targets = FamiliarRelay.GetTargets(last, pet, pet.Position);
            if (targets.Count == 0) return "nobody around the familiar";
            return FamiliarRelay.IsHarmful(last) && targets.Exists(t => !master.IsEnemy(t))
                ? "an ally would be hit by the relay"
                : null;
        }

        private static bool HasEnemyNear(BaseUnitEntity pet, FamiliarCommand command, Situation situation)
            => FamiliarAPI.CountEnemiesInRadius(pet.Position, FamiliarAbilities.GetRadius(command), situation?.Enemies) > 0;

        private static bool HasFriendNear(BaseUnitEntity pet, BaseUnitEntity master, float tiles)
        {
            bool Near(BaseUnitEntity unit) => CombatAPI.MetersToTiles(Vector3.Distance(pet.Position, unit.Position)) <= tiles;
            return Near(master) || CollectionHelper.Any(CombatAPI.GetAllies(master),
                a => a.IsConscious && !FamiliarAPI.IsFamiliar(a) && Near(a));
        }

        private static bool HasEnemyBeside(Vector3 cell, BaseUnitEntity pet, Situation situation)
            => CollectionHelper.Any(situation?.Enemies, e => e != null && e.IsConscious
                && WarhammerGeometryUtils.DistanceToInCells(cell, pet.SizeRect, e.Position, e.SizeRect) <= 1);

        private static bool IsTaken(Vector3 cell, BaseUnitEntity pet)
            => cell.GetNearestNodeXZ() is CustomGridNodeBase node && node.TryGetUnit(out var unit) && unit != pet;
    }
}
