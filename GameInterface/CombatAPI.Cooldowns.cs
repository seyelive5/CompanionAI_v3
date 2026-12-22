using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Parts;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    public static partial class CombatAPI
    {
        // 게임 업데이트로 필드가 바뀌어도 CombatAPI 전체의 초기화가 실패하지 않도록 처음 쓸 때 찾는다.
        private static class BonusUsesField
        {
            internal static readonly AccessTools.FieldRef<UnitPartBonusAbility, List<UnitPartBonusAbility.BonusAbilityData>> Ref =
                AccessTools.FieldRefAccess<UnitPartBonusAbility, List<UnitPartBonusAbility.BonusAbilityData>>("m_Bonuses");
        }

        /// <summary>
        /// used 를 차례로 쓴 뒤에도 재사용 대기를 무시하고 ability 를 쓸 보너스가 남는가.
        /// UnitPartBonusAbility 와 같은 규칙: 능력을 쓸 때마다(대기 여부와 무관) 조건이 맞는 보너스 중
        /// 비용이 가장 낮은 것이 하나 줄고, 무료 행동은 보너스를 쓰지 않는다.
        /// </summary>
        public static bool HasBonusUseAfter(IEnumerable<AbilityData> used, AbilityData ability)
        {
            var part = ability?.Caster?.GetBonusAbilityUseOptional();
            if (part == null) return false;

            try
            {
                var bonuses = BonusUsesField.Ref(part);
                var left = new int[bonuses.Count];
                for (int i = 0; i < left.Length; i++) left[i] = bonuses[i].Count;

                foreach (var spent in used)
                {
                    int index = FindBonusUse(bonuses, left, spent);
                    if (index >= 0) left[index]--;
                }
                return FindBonusUse(bonuses, left, ability) >= 0;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] HasBonusUseAfter failed for {ability.Name}");
                return false;
            }
        }

        private static int FindBonusUse(List<UnitPartBonusAbility.BonusAbilityData> bonuses, int[] left, AbilityData ability)
        {
            if (ability.IsFreeAction) return -1;

            int best = -1;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] <= 0 || !bonuses[i].IsCorrectAbility(ability)) continue;
                if (best < 0 || bonuses[i].CostBonus < bonuses[best].CostBonus) best = i;
            }
            return best;
        }

        /// <summary>
        /// used 를 한 번 쓰고 나면 candidate 가 재사용 대기에 걸리는가.
        /// 게임의 PartAbilityCooldowns.StartCooldown 과 같은 규칙(자체 대기 + 공유 그룹 대기)으로 판정한다.
        /// GetAvailableForCastCount 는 재사용 대기를 세지 않으므로 "한 턴에 몇 번 쓸 수 있나"는 이쪽을 봐야 한다.
        /// </summary>
        public static bool PutsOnCooldown(AbilityData used, AbilityData candidate)
        {
            if (used?.Blueprint == null || candidate?.Blueprint == null) return false;
            if (!(used.Caster is BaseUnitEntity caster)) return false;

            try
            {
                var rule = Rulebook.Trigger(new RuleCalculateCooldown(caster, used));

                bool ownCooldown = rule.Result > 0 || rule.CooldownComponent?.UntilEndOfCombat == true;
                if (ownCooldown && used.Blueprint == candidate.Blueprint) return true;

                var cooldowns = caster.GetAbilityCooldownsOptional();
                foreach (var groupCooldown in rule.GroupCooldownsData)
                {
                    if (groupCooldown.Group == null || groupCooldown.Cooldown <= 0) continue;
                    if (!candidate.AbilityGroups.Contains(groupCooldown.Group)) continue;
                    if (cooldowns?.IsIgnoredByComponent(groupCooldown.Group, candidate) == true) continue;
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                // 판정 실패 시 "대기에 걸린다"로 본다 — 못 쓸 버프를 여러 명에게 계획하는 쪽이 손해가 크다.
                Log.Engine.Error(ex, $"[CombatAPI] PutsOnCooldown failed for {used.Name}");
                return used.Blueprint == candidate.Blueprint;
            }
        }

        /// <summary>used 를 차례로 쓰고 나면 재사용 대기(같은 그룹의 공유 대기 포함)에 걸리고 남은 보너스 사용도 없는가.</summary>
        public static bool IsSpentAfter(List<AbilityData> used, AbilityData ability)
        {
            // 이미 대기 중이면 보너스 사용으로만 쓸 수 있다. 대기를 공유하지 않는 행동도 그 보너스를 먼저 쓸 수 있다.
            if (ability.IsOnCooldown) return !HasBonusUseAfter(used, ability);

            foreach (var earlier in used)
            {
                if (PutsOnCooldown(earlier, ability)) return !HasBonusUseAfter(used, ability);
            }
            return false;
        }
    }
}
