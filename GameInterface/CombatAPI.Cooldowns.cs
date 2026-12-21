using System;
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
    }
}
