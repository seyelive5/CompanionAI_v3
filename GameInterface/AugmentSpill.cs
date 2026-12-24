using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats.Base;
using Kingmaker.Enums;
using Kingmaker.Items;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Damage;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 몸에 단 증강 때문에 공격이 둘레의 유닛에게 번지는 경우. 무기나 능력에는 적혀 있지 않고 유닛의 특성에만 있다.
    /// </summary>
    public static class AugmentSpill
    {
        /// <summary>Galvanic Carapace: 근접 한 방이 맞으면 전류가 가까운 유닛으로 옮겨붙는다. 옮겨붙는 수는 편향값이다.</summary>
        private const string Carapace = "a1d6e67e4ec643fe8b7babc0e62dfe77";
        private const int CarapaceRadius = 3;

        /// <summary>Lectro-Integrated Celling: 무기로 에너지·전격 피해를 줄 때마다 공격한 사람 둘레의 모두가 다친다.</summary>
        private const string Celling = "2f4804b02eee4e03936aaf87e5c5b97e";
        /// <summary>위의 증강을 과부하하면 다친 유닛마다 그 둘레로 한 번 더 번진다.</summary>
        private const string CellingOverdrive = "55bcaef075c84926b8ca16905b923c70";
        private const int CellingRadius = 2;

        /// <summary>Hand of the Cursed: 피해를 줄 때마다 대상과 바로 옆 유닛의 능력치가 한동안 깎인다.</summary>
        private const string CursedHand = "19edb320a8654e398c496d5d08752fbc";
        private const string CursedHandOverdrive = "a2cc2c35eacc4fe788d24090e1256aa5";
        private const string CursedHandOff = "e026d82067804bca899de79f0650c6b6";
        private const string CursedHandImmunity = "3e429e5fe7bb4dc7895a9e3ad9b804a8";
        private const int CursedHandRadius = 1;
        private const int CursedHandOverdriveRadius = 5;

        /// <summary>몸통 증강이 멈춘 상태.</summary>
        public const string TorsoOff = "d51b30ccb3d447b28c77b7057a5ccfa0";

        [Flags]
        private enum Traits
        {
            None = 0,
            Carapace = 1,
            Celling = 2,
            CellingOverdrive = 4,
            CursedHand = 8,
            CursedHandOverdrive = 16
        }

        private static int _frame = -1;
        private static readonly Dictionary<BaseUnitEntity, Traits> _traits = new Dictionary<BaseUnitEntity, Traits>();
        private static readonly Dictionary<BaseUnitEntity, int> _chainTargets = new Dictionary<BaseUnitEntity, int>();

        /// <summary>증강 때문에 이 공격이 맞은 자리에서 옮겨붙는다면 그 규칙. 아니면 null.</summary>
        public static OnHitChain FindChain(AbilityData ability)
        {
            if (!(ability.Caster is BaseUnitEntity caster) || !Has(caster, Traits.Carapace)) return null;
            if (ability.Weapon == null || !ability.IsMelee || !ability.IsSingleShot || ability.CountAsAoE) return null;
            if (!_chainTargets.TryGetValue(caster, out int targets)) _chainTargets[caster] = targets = CombatAPI.GetDeflection(caster);
            return targets < 2 ? null : new OnHitChain
            {
                Radius = CarapaceRadius, Targets = TargetType.Any, MaxTargets = targets, SkipsCaster = true
            };
        }

        /// <summary>from 에서 이 공격을 하면 시전자 둘레로 번진 피해가 unit 에게 닿는가.</summary>
        public static bool ReachesAroundCaster(AbilityData ability, BaseUnitEntity caster, Vector3 from, BaseUnitEntity unit)
        {
            if (caster == null || unit == null || unit == caster || !Has(caster, Traits.Celling) || !IsElectric(ability, caster)) return false;
            if (AreaImpact.IsWithinSquare(caster, from, unit, CellingRadius)) return true;
            if (!Has(caster, Traits.CellingOverdrive)) return false;

            return Game.Instance.State.AllBaseUnits.Any(other => other != caster && other != unit && other.IsInCombat && other.IsConscious
                && AreaImpact.IsWithinSquare(caster, from, other, CellingRadius)
                && AreaImpact.IsWithinSquare(other, other.Position, unit, CellingRadius));
        }

        /// <summary>from 에서 이 공격을 하면 시전자 둘레로 번진 피해에 다치는 파티원 수.</summary>
        public static int CountAlliesAroundCaster(AbilityData ability, BaseUnitEntity caster, Vector3 from, List<BaseUnitEntity> allies)
        {
            if (caster == null || allies == null || caster.IsPlayerEnemy || !Has(caster, Traits.Celling)) return 0;
            return Core.CollectionHelper.CountWhere(allies, ally => ally != null && ally.IsConscious && ally.IsInPlayerParty
                && ReachesAroundCaster(ability, caster, from, ally));
        }

        /// <summary>target 을 때리면 함께 능력치가 깎이는 아군 수.</summary>
        public static int CountAlliesCursed(BaseUnitEntity attacker, BaseUnitEntity target, List<BaseUnitEntity> allies)
        {
            if (allies == null || !Has(attacker, Traits.CursedHand)) return 0;
            int radius = Has(attacker, Traits.CursedHandOverdrive) ? CursedHandOverdriveRadius : CursedHandRadius;
            return Core.CollectionHelper.CountWhere(allies, ally => ally != null && ally != target && ally.IsConscious
                && AreaImpact.IsWithinSquare(target, target.Position, ally, radius) && !HasFact(ally, CursedHandImmunity));
        }

        public static bool HasFact(BaseUnitEntity unit, string guid)
        {
            foreach (var fact in unit.Facts.List)
                if (fact?.Blueprint?.AssetGuid == guid) return true;
            return false;
        }

        /// <summary>무기로 에너지나 전격 피해를 주는 공격인가.</summary>
        private static bool IsElectric(AbilityData ability, BaseUnitEntity caster)
        {
            var facts = AbilityFacts.Of(ability);
            if (ability.Weapon == null && !facts.Has(AbilityFact.WeaponDamage)) return false;
            if ((facts.DamageTypes & (DamageTypeMask.Energy | DamageTypeMask.Shock)) != 0) return true;
            return facts.Has(AbilityFact.WeaponDamage) && CombatAPI.GetStrikingWeapons(ability, caster).Exists(IsElectric);
        }

        private static bool IsElectric(ItemEntityWeapon weapon)
        {
            var type = weapon.Blueprint?.DamageType?.Type;
            return type == DamageType.Energy || type == DamageType.Shock;
        }

        private static bool Has(BaseUnitEntity unit, Traits trait) => (GetTraits(unit) & trait) != 0;

        private static Traits GetTraits(BaseUnitEntity unit)
        {
            if (unit == null) return Traits.None;
            if (_frame != Time.frameCount)
            {
                _frame = Time.frameCount;
                _traits.Clear();
                _chainTargets.Clear();
            }
            if (!_traits.TryGetValue(unit, out var traits)) _traits[unit] = traits = ReadTraits(unit);
            return traits;
        }

        private static Traits ReadTraits(BaseUnitEntity unit)
        {
            var traits = Traits.None;
            bool torsoOff = false, cursedHandOff = false;
            try
            {
                foreach (var fact in unit.Facts.List)
                {
                    switch (fact?.Blueprint?.AssetGuid)
                    {
                        case Carapace: traits |= Traits.Carapace; break;
                        case Celling: traits |= Traits.Celling; break;
                        case CellingOverdrive: traits |= Traits.CellingOverdrive; break;
                        case CursedHand: traits |= Traits.CursedHand; break;
                        case CursedHandOverdrive: traits |= Traits.CursedHandOverdrive; break;
                        case TorsoOff: torsoOff = true; break;
                        case CursedHandOff: cursedHandOff = true; break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[AugmentSpill] Failed to read augments of {unit.CharacterName}");
            }
            if (torsoOff) traits &= ~Traits.Carapace;
            if (cursedHandOff) traits &= ~Traits.CursedHand;
            return traits;
        }
    }
}
