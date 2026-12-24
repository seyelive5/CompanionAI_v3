using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Actions;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>맞은 자리에서 다른 유닛으로 옮겨붙는 효과.</summary>
    public sealed class OnHitChain
    {
        /// <summary>옮겨붙는 거리(칸).</summary>
        public int Radius;
        public TargetType Targets;
        /// <summary>처음 맞은 유닛까지 합친 최대 대상 수. 줄을 따라가는 효과에는 한도가 없다.</summary>
        public int MaxTargets;
        /// <summary>하나씩 옮겨붙지 않고 줄 위의 모두에게 닿는다.</summary>
        public bool IsTrail;
        /// <summary>시전자에게는 옮겨붙지 않는다.</summary>
        public bool SkipsCaster;
        /// <summary>전격 무기의 효과라 절연 버프가 있으면 아군이 다치지 않는다.</summary>
        public bool IsArcWeapon;
    }

    public static partial class CombatAPI
    {
        private const int DefaultChainTargets = 4;
        private const int DefaultTrailRadius = 5;

        /// <summary>전격 무기의 연쇄가 아군을 다치게 하지 않는 버프 (LiturgyOfInsulation).</summary>
        private const string ArcInsulationBuff = "b8b7d40d3471498dbe991ee1003894ec";

        /// <summary>
        /// 이 공격이 맞으면 다른 유닛으로 옮겨붙는가. 무기에 달린 효과(전격 무기)와 몸에 단 증강의 효과를 함께 본다.
        /// 능력 자체가 연쇄인 것은 여기서 다루지 않는다.
        /// </summary>
        public static bool TryGetOnHitChain(AbilityData ability, out OnHitChain chain)
        {
            chain = null;
            if (ability == null) return false;
            try
            {
                chain = AugmentSpill.FindChain(ability) ?? FindWeaponChain(ability);
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] On-hit chain lookup failed for {ability.Name}");
            }
            return chain != null;
        }

        private static OnHitChain FindWeaponChain(AbilityData ability)
        {
            foreach (var effect in ability.AdditionalEffects)
            {
                if (effect?.OnHitActions?.Actions == null) continue;
                foreach (var cast in effect.OnHitActions.Actions.OfType<ContextActionCastSpell>())
                {
                    var chain = ReadChain(cast.Spell);
                    if (chain != null) return chain;
                }
            }
            return null;
        }

        private static OnHitChain ReadChain(BlueprintAbility spell)
        {
            var deliver = spell?.GetComponent<AbilityDeliverChain>();
            if (deliver != null)
            {
                int count = deliver.TargetsCount?.Value ?? 0;
                return new OnHitChain
                {
                    Radius = deliver.Radius, Targets = deliver.TargetType, IsArcWeapon = true,
                    MaxTargets = count > 0 ? count : DefaultChainTargets
                };
            }

            var trail = spell?.GetComponent<AbilityTargetsInPatternTrail>();
            if (trail == null) return null;
            int radius = trail.Pattern?.Radius ?? 0;
            return new OnHitChain
            {
                Radius = radius > 0 ? radius : DefaultTrailRadius, Targets = trail.Targets, IsArcWeapon = true, IsTrail = true
            };
        }

        /// <summary>아군의 공격을 저절로 피하는 유닛인가.</summary>
        public static bool IsImmuneToFriendlyFire(BaseUnitEntity unit)
            => unit?.Features != null && ((bool)unit.Features.AutoDodgeFriendlyFire || (bool)unit.Features.AutoDodge);

        /// <summary>옮겨붙은 효과에 다치는가. 저절로 피하는 특성은 명중 판정이 있는 전격 무기의 효과만 피한다.</summary>
        public static bool IsHurtByChain(OnHitChain chain, BaseUnitEntity unit) => !(chain.IsArcWeapon && IsImmuneToFriendlyFire(unit));

        /// <summary>옮겨붙는 효과가 아군을 다치게 할 수 있는가.</summary>
        public static bool MayChainToAllies(OnHitChain chain, BaseUnitEntity caster)
            => chain.Targets != TargetType.Enemy && !(chain.IsArcWeapon && GetBuffRank(caster, ArcInsulationBuff) > 0);
    }
}
