using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 할 일을 모두 마친 뒤, 턴을 넘기기 직전에 하는 일: 화염을 막아 줄 엄폐로 물러나기, 그다음 기적술사의 Halo Flare.
    /// 시전자가 표식을 남긴 유닛에게만 듣고 이동과 공격이 표식을 늘리므로 마지막에 쓴다.
    /// 적에게 쓰는 것과 아군에게 쓰는 것이 재사용 대기를 함께 쓰므로 표식이 더 많은 쪽 하나만 고른다.
    /// </summary>
    public static class LastActionPlanner
    {
        /// <summary>앞선 명령이 끝나면 쓸 수도 있는가. 표식은 명령이 끝나야 정해지므로 그때까지 턴을 끝내지 않는다.</summary>
        public static bool MayAct(BaseUnitEntity unit, TurnState state)
        {
            if (ShelterPlanner.MayLastMove(unit, state) && (!unit.Commands.Empty || ShelterPlanner.PlanLastMove(unit, state) != null)) return true;
            var abilities = FindAbilities(unit, state);
            if (abilities.Count == 0) return false;
            return !unit.Commands.Empty || Choose(unit, abilities, out _) != null;
        }

        /// <param name="mayMove">턴을 끝내는 공격이 남아 있으면 false. 그 공격은 지금 자리에서 하기로 하고 고른 것이다.</param>
        public static PlannedAction Plan(BaseUnitEntity unit, TurnState state, bool mayMove = true)
        {
            var shelter = !mayMove ? null : ShelterPlanner.PlanLastMove(unit, state);
            if (shelter != null) return shelter;

            var best = Choose(unit, FindAbilities(unit, state), out int reached);
            if (best == null) return null;

            Log.Planning.Info($"[LastAction] {unit.CharacterName}: {best.Name} on {reached} marked units");
            return PlannedAction.Buff(best, unit, $"Last action on {reached} marked units", CombatAPI.GetEffectiveAPCost(best));
        }

        private static List<AbilityData> FindAbilities(BaseUnitEntity unit, TurnState state)
            => CombatAPI.GetAvailableAbilities(unit).FindAll(a =>
                AbilityDatabase.GetTiming(a) == AbilityTiming.LastAction
                && CombatAPI.GetEffectiveAPCost(a) <= CombatAPI.GetCurrentAP(unit)
                && !state.ExecutedActions.Exists(done => done.Ability?.Blueprint == a.Blueprint));

        private static AbilityData Choose(BaseUnitEntity unit, List<AbilityData> abilities, out int reached)
        {
            AbilityData best = null;
            bool bestHarms = false;
            reached = 0;
            foreach (var ability in abilities)
            {
                bool harms = AbilityFacts.Of(ability).HasAny(AbilityFact.AnyEnemyHarm);
                int count = harms
                    ? CountMarked(CombatAPI.GetEnemies(unit), unit, e => !CombatAPI.IsTargetInvulnerable(e, unit))
                    : CountMarked(CombatAPI.GetAllies(unit), unit, a => a != unit);
                bool better = count > reached || (count == reached && harms && !bestHarms);
                if (count == 0 || !better || !CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(unit), out _)) continue;

                best = ability;
                bestHarms = harms;
                reached = count;
            }
            return best;
        }

        private static int CountMarked(List<BaseUnitEntity> units, BaseUnitEntity caster, System.Predicate<BaseUnitEntity> counts)
            => units.FindAll(u => u != null && u.IsConscious && counts(u) && IsMarked(u, caster)).Count;

        private static bool IsMarked(BaseUnitEntity unit, BaseUnitEntity caster)
        {
            foreach (var buff in unit.Buffs)
                if (buff.Blueprint?.AssetGuid == AbilityFacts.HaloMark && buff.Context?.MaybeCaster == caster) return true;
            return false;
        }
    }
}
