using Kingmaker.Blueprints;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Actions;

namespace CompanionAI_v3.Data
{
    /// <summary>
    /// 표에 없는 능력의 <see cref="AbilityTiming"/> 을 원본 사실로 정한다.
    /// 블루프린트만 보므로 게임 밖에서도 전체 능력에 돌려 볼 수 있다.
    /// </summary>
    public static class AbilityTimingResolver
    {
        private const int WideZoneRange = 10;

        public static AbilityTiming Resolve(BlueprintAbility bp)
        {
            if (FamiliarAbilities.Get(bp) != FamiliarCommand.None) return AbilityTiming.FamiliarOnly;

            var facts = AbilityFacts.Of(bp);

            // 손해가 남는 소모품·과부하는 무엇을 하든 AI 가 고르지 않는다.
            if (facts.HasAny(AbilityFact.CombatDrug | AbilityFact.Overdrive)) return AbilityTiming.ManualOnly;
            if (facts.Has(AbilityFact.PetCommand) || bp.GetComponent<AbilityMultiTarget>() != null)
                return AbilityTiming.FamiliarOnly;

            if (bp.IsHeroicAct) return AbilityTiming.HeroicAct;
            if (bp.IsDesperateMeasure) return AbilityTiming.DesperateMeasure;
            if (bp.IsStratagem) return AbilityTiming.Stratagem;
            if (bp.IsGrenade) return AbilityTiming.Grenade;

            bool self = IsSelfCast(bp);
            if (self && facts.Has(AbilityFact.HaloOnly) && !facts.Has(AbilityFact.EndsTurn)) return AbilityTiming.LastAction;
            if (facts.HasAny(AbilityFact.AnyEnemyHarm) && !HelpsAlliesOnly(bp, facts))
                return self ? ResolveSelfCastHarm(facts) : ResolveTargetedHarm(bp, facts);
            return ResolveHelp(bp, facts, self);
        }

        /// <summary>대상을 고르지 않고 제자리에서 쓰는 능력인가.</summary>
        public static bool IsSelfCast(BlueprintAbility bp)
            => bp.Range == AbilityRange.Personal
               || (bp.CanTargetSelf && !bp.CanTargetEnemies && !bp.CanTargetFriends && !bp.CanTargetPoint);

        /// <summary>적을 고를 수 없고 아군을 돕는다 (적에게 남는 효과는 곁가지).</summary>
        private static bool HelpsAlliesOnly(BlueprintAbility bp, AbilityFacts facts)
            => facts.HasAny(AbilityFact.AnyAllyHelp) && !bp.CanTargetEnemies && !facts.Has(AbilityFact.EnemyDamage)
               && bp.EffectOnEnemy != AbilityEffectOnUnit.Harmful;

        private static AbilityTiming ResolveSelfCastHarm(AbilityFacts facts)
        {
            if (facts.Has(AbilityFact.EndsTurn)) return AbilityTiming.TurnEnding;
            // 거리와 상관없이 걸리는 효과는 어디서 써도 같으므로 공격 전 준비로 본다.
            bool nearbyOnly = facts.Has(AbilityFact.SelfCentered) || !facts.Has(AbilityFact.Everywhere);
            return nearbyOnly ? AbilityTiming.DangerousAoE : AbilityTiming.PreAttackBuff;
        }

        private static AbilityTiming ResolveTargetedHarm(BlueprintAbility bp, AbilityFacts facts)
        {
            if (facts.Has(AbilityFact.EndsTurn)) return AbilityTiming.TurnEnding;
            if (facts.Has(AbilityFact.MovesCaster)) return AbilityTiming.GapCloser;
            if (facts.Has(AbilityFact.Summon) && bp.CanTargetPoint && !bp.CanTargetEnemies) return AbilityTiming.PositionalBuff;

            bool damages = facts.HasAny(AbilityFact.EnemyDamage | AbilityFact.EnemyDot);
            if (!damages)
                return facts.Has(AbilityFact.EnemyHardCC) ? AbilityTiming.CrowdControl : AbilityTiming.Debuff;

            if (!bp.IsAoE && bp.AoERadius <= 0 && !facts.Has(AbilityFact.Zone)) return AbilityTiming.Normal;
            bool hurtsAllies = bp.EffectOnAlly == AbilityEffectOnUnit.Harmful
                               || (bp.AoETargets == TargetType.Any && bp.CanTargetEnemies
                                   && bp.EffectOnAlly != AbilityEffectOnUnit.None);
            return hurtsAllies ? AbilityTiming.DangerousAoE : AbilityTiming.Normal;
        }

        private static AbilityTiming ResolveHelp(BlueprintAbility bp, AbilityFacts facts, bool self)
        {
            // 아군까지 다치게 하는 강화는 이득을 장담할 수 없다.
            if (facts.Has(AbilityFact.AllyDamage)) return AbilityTiming.ManualOnly;
            if (facts.Has(AbilityFact.AllyHeal) || (facts.Has(AbilityFact.SelfHeal) && !facts.Has(AbilityFact.WoundCost)))
                return AbilityTiming.Healing;
            if (facts.Has(AbilityFact.EndsTurn)) return AbilityTiming.TurnEnding;
            if (facts.Has(AbilityFact.AllyTurn)) return AbilityTiming.PreCombatBuff;
            if (self && facts.HasAny(AbilityFact.SelfAP | AbilityFact.SelfMP | AbilityFact.SelfBonusUse))
                return AbilityTiming.PostFirstAction;
            if (facts.Has(AbilityFact.Reload)) return AbilityTiming.Reload;
            if (facts.Has(AbilityFact.MovesCaster))
                return bp.CanTargetPoint || bp.CanTargetEnemies ? AbilityTiming.GapCloser : AbilityTiming.ManualOnly;

            if (bp.CanTargetPoint && facts.HasAny(AbilityFact.Zone | AbilityFact.AllyBuff) && IsWidelyPlaced(bp))
                return AbilityTiming.PositionalBuff;
            if (facts.HasAny(AbilityFact.AnyAllyHelp) && (bp.CanTargetFriends || facts.Has(AbilityFact.Everywhere)))
                return AbilityTiming.PreCombatBuff;
            if (facts.HasAny(AbilityFact.AnyAllyHelp | AbilityFact.AnySelfHelp)) return AbilityTiming.PreAttackBuff;
            // 고른 칸에 함께 싸울 유닛을 부르기만 하는 능력. 자리는 SummonPlanner 가 고른다.
            if (facts.Has(AbilityFact.Summon) && bp.CanTargetPoint) return AbilityTiming.PositionalBuff;

            return AbilityTiming.ManualOnly;
        }

        private static bool IsWidelyPlaced(BlueprintAbility bp)
            => bp.Range == AbilityRange.Unlimited || bp.EffectOnAlly == AbilityEffectOnUnit.Helpful
               || (bp.Range == AbilityRange.Custom && bp.CustomRange > WideZoneRange);
    }
}
