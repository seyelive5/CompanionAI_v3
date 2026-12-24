using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 방어구를 터뜨려 3칸 안의 모두를 다치게 하는 과부하. 쓰고 나면 전투가 끝날 때까지 방어구가 없는 셈이 되므로
    /// 이 한 번으로 남은 적이 모두 쓰러지고 아군은 하나도 다치지 않을 때만 쓴다. AP 는 들지 않는다.
    /// </summary>
    public static class FinishingOverdrivePlanner
    {
        private const string ArmourBurst = "ecf41086be2743f2857ff0dceac7a920";

        public static PlannedAction Plan(Situation situation, string roleName)
        {
            var enemies = situation.Enemies.FindAll(e => e != null && !e.LifeState.IsDead);
            if (enemies.Count == 0) return null;

            var unit = situation.Unit;
            var ability = CombatAPI.FindUsableAbility(unit, ArmourBurst);
            if (ability == null) return null;

            AreaImpact.CountSelfCast(ability, unit, unit.Position, enemies, situation.Allies, out int hits, out int allies);
            if (hits < enemies.Count || allies > 0) return null;
            // 명중 판정 없이 닿는 모두를 다치게 하므로 최소 피해만 따지면 된다.
            if (!enemies.TrueForAll(e => !CombatAPI.IsWastedOn(ability, e, unit)
                                         && CombatAPI.GetDamagePrediction(ability, e).MinDamage >= CombatAPI.GetActualHP(e))) return null;
            if (!CombatAPI.CanUseAbilityOn(ability, new Kingmaker.Utility.TargetWrapper(unit), out _)) return null;

            Log.Planning.Info($"[{roleName}] Finishing the fight with an overdrive: {ability.Name} on all {enemies.Count} remaining enemies");
            return PlannedAction.SelfAttack(ability, unit, "Finish the fight", 0f);
        }
    }
}
