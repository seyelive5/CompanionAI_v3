using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Kingmaker.Blueprints;
using Kingmaker.Designers.Mechanics.Facts;              // WarhammerModifyIncomingAttackDamage, WarhammerIncomingDamageNullifier
using Kingmaker.Designers.Mechanics.Facts.Damage;       // WarhammerDamageModifierTarget
using Kingmaker.Designers.Mechanics.Facts.Restrictions; // RestrictionCalculator
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem;                           // EntityFact
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Properties;                // PropertyCalculator, PropertyGetter
using Kingmaker.EntitySystem.Properties.BaseGetter;
using Kingmaker.EntitySystem.Properties.Getters;
using Kingmaker.Mechanics.Damage;                       // DamageExtension.Contains
using Kingmaker.RuleSystem.Rules.Damage;                // CalculateDamageParams
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.FactLogic;                    // AddDamageTypeImmunity
using Kingmaker.UnitLogic.Mechanics;                    // ContextValue
using Kingmaker.UnitLogic.Mechanics.Actions;            // ContextActionRemove*
using Kingmaker.UnitLogic.Mechanics.Damage;             // DamageData
using Kingmaker.Utility.StatefulRandom;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 때려도 피해가 0 인 적 판정.
    /// 피해 감소 효과의 값은 중첩 수나 시전자 능력치로 정해지는 경우가 많고, 그런 값은 게임의 피해 계산 안에서만 구할 수 있다.
    /// 계산 밖에서 직접 구하면 게임이 오류를 남기고 0 을 돌려주는데, 0 은 "피해 전부 무효"라는 뜻이라 멀쩡한 적이 면역이 된다.
    /// 판단할 수 없으면 언제나 "면역 아님"이다.
    /// </summary>
    public static partial class CombatAPI
    {
        private const int NoDamageBonus = -100;

        // 이동 후보마다, 범위 공격의 대상마다 되풀이해 묻는 값이라 같은 프레임 안에서는 다시 계산하지 않는다.
        private static readonly Dictionary<(BaseUnitEntity, BaseUnitEntity), bool> _invulnerable =
            new Dictionary<(BaseUnitEntity, BaseUnitEntity), bool>();
        private static int _invulnerableFrame = -1;

        /// <summary>
        /// 피해를 주는 능력인데 이 적에게는 피해가 통하지 않는가. 범위 공격이 맞힌 적의 수에서 뺀다.
        /// 피해 종류는 그 능력이 쓰는 무기로 본다. 무기를 쓰지 않는 능력은 종류를 알 수 없으므로 완전한 면역만 따진다.
        /// </summary>
        public static bool IsWastedOn(AbilityData ability, BaseUnitEntity enemy, BaseUnitEntity caster)
            => AbilityFacts.Of(ability).Has(AbilityFact.EnemyDamage)
               && (IsImmuneToType(enemy, ability.Weapon?.Blueprint?.DamageType) || IsTargetInvulnerable(enemy, caster));

        /// <summary>공격자의 주 무기 피해 종류까지 따진 면역.</summary>
        public static bool IsTargetImmuneToDamage(BaseUnitEntity target, BaseUnitEntity attacker)
        {
            if (target == null || attacker == null) return false;
            return IsImmuneToType(target, attacker.Body?.PrimaryHand?.Weapon?.Blueprint?.DamageType)
                || IsTargetInvulnerable(target, attacker);
        }

        private static bool IsImmuneToType(BaseUnitEntity target, DamageTypeDescription damageType)
        {
            if (target == null || damageType == null) return false;

            try
            {
                foreach (var fact in target.Facts.List)
                {
                    if (fact == null) continue;
                    foreach (var immunity in fact.SelectComponents<AddDamageTypeImmunity>())
                        if (immunity.Types.Contains(damageType.Type)) return true;
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] IsImmuneToType({target.CharacterName})");
            }
            return false;
        }

        /// <summary>
        /// 피해 종류와 상관없이 어떤 공격도 통하지 않는 상태.
        /// 특정 무기·방향·첫 공격에만 듣는 효과와, 한 대 맞으면 벗겨지는 보호막은 면역으로 치지 않는다.
        /// </summary>
        public static bool IsTargetInvulnerable(BaseUnitEntity target, BaseUnitEntity attacker)
        {
            if (target == null || attacker == null) return false;

            if (_invulnerableFrame != Time.frameCount)
            {
                _invulnerableFrame = Time.frameCount;
                _invulnerable.Clear();
            }
            if (!_invulnerable.TryGetValue((target, attacker), out bool result))
                _invulnerable[(target, attacker)] = result = CalculateInvulnerable(target, attacker);
            return result;
        }

        private static bool CalculateInvulnerable(BaseUnitEntity target, BaseUnitEntity attacker)
        {
            try
            {
                var lastingReductions = new HashSet<EntityFact>();
                bool hasVariableReduction = false;
                bool hasLastingNullifier = false, hasShieldToBreak = false;

                foreach (var fact in target.Facts.List)
                {
                    if (fact == null) continue;
                    switch (ReadDamageReduction(fact))
                    {
                        case DamageReduction.Total: return true;
                        case DamageReduction.Variable:
                            hasVariableReduction = true;
                            lastingReductions.Add(fact);
                            break;
                        case DamageReduction.Fixed:
                            lastingReductions.Add(fact);
                            break;
                    }
                    if (!MayAlwaysNullify(fact)) continue;
                    if (RemovesItself(fact.Blueprint as BlueprintBuff)) hasShieldToBreak = true;
                    else hasLastingNullifier = true;
                }
                // 게임은 모든 무효화 확률을 합쳐서 답하므로, 벗겨 낼 보호막이 섞여 있으면 그 답으로는 구분할 수 없다.
                hasLastingNullifier &= !hasShieldToBreak;
                if (!hasVariableReduction && !hasLastingNullifier) return false;

                // 무기 없이 싸우는 유닛은 임의의 피해를 넣어 계산한다. 배율은 피해량과 상관없지만,
                // 가산 보정은 실제로 쓸 능력의 보너스에 따라 달라지므로 이때는 판단에 쓰지 않는다.
                var attack = GetFirstWeaponAttack(attacker, secondHand: false);
                var baseDamage = attack == null ? new DamageData(DamageType.Direct, 100) : null;

                using (ContextData<DisableStatefulRandomContext>.Request())
                {
                    var damage = new CalculateDamageParams(attacker, target, attack, baseDamageOverride: baseDamage).Trigger().ResultDamage;
                    if (damage == null) return false;
                    if (hasVariableReduction && IsReducedToZero(damage, target, lastingReductions, countBonuses: attack != null)) return true;
                    return hasLastingNullifier && attack != null && AbilityDataHelper.IsDamageNullifyGuaranteed(attack, target, damage);
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] IsTargetInvulnerable({target.CharacterName})");
                return false;
            }
        }

        /// <summary>같은 공격자에게는 매번 똑같이 듣는 피해 감소. 뒤로 갈수록 세게 친다.</summary>
        private enum DamageReduction { None, Fixed, Variable, Total }

        private static DamageReduction ReadDamageReduction(EntityFact fact)
        {
            var result = DamageReduction.None;

            // 같은 계열의 Initiator 판은 그 적이 "주는" 피해를 바꾸는 효과라 보지 않는다.
            foreach (var modifier in fact.SelectComponents<WarhammerDamageModifierTarget>())
            {
                if (!IsLasting(modifier, out bool conditional)) continue;
                var multiplier = modifier.UnmodifiablePercentDamageModifier;
                if (multiplier != null && multiplier.Enabled) result = Worse(result, ClassifyMultiplier(multiplier, conditional));
                var bonus = modifier.PercentDamageModifier;
                if (bonus != null && bonus.Enabled) result = Worse(result, ClassifyBonus(bonus));
            }

            foreach (var modifier in fact.SelectComponents<WarhammerModifyIncomingAttackDamage>())
            {
                bool situational = modifier.OnlyFirstAttack || modifier.OnlyAgainstCaster || modifier.OnlyAgainstCasterPriorityTarget
                    || modifier.OnlyAgainstDirection || modifier.SpecificRangeType || modifier.OnlyAgainstFact;
                if (situational || modifier.PercentDamageModifier == null || !IsLasting(modifier, out _)) continue;
                result = Worse(result, ClassifyBonus(modifier.PercentDamageModifier));
            }
            return result;
        }

        private static DamageReduction ClassifyMultiplier(ContextValue value, bool conditional)
        {
            // 조건이 달린 효과는 이 공격자에게 듣는지 게임의 계산으로 확인해야 한다.
            if (value.ValueType != ContextValueType.Simple || (conditional && value.Value <= 0)) return DamageReduction.Variable;
            return value.Value <= 0 ? DamageReduction.Total : DamageReduction.Fixed;
        }

        /// <summary>가산 보정은 다른 보너스와 더해지므로 값 하나로 면역을 정할 수 없다. 합계는 게임의 계산 결과에서 본다.</summary>
        private static DamageReduction ClassifyBonus(ContextValue value)
            => value.ValueType == ContextValueType.Simple && value.Value > NoDamageBonus ? DamageReduction.Fixed : DamageReduction.Variable;

        private static DamageReduction Worse(DamageReduction a, DamageReduction b) => a > b ? a : b;

        /// <summary>
        /// 계산 결과에는 첫 공격·특정 방향처럼 이번 한 번만 듣는 효과도 섞여 있다.
        /// 표적에게 걸린 효과 가운데 매번 듣는 것(lasting)만 센다.
        /// </summary>
        private static bool IsReducedToZero(DamageData damage, BaseUnitEntity target, HashSet<EntityFact> lasting, bool countBonuses)
            => damage.Modifiers.PercentMultipliersExtraList.Any(m => m.Value <= 0 && m.Fact != null && lasting.Contains(m.Fact))
                || (countBonuses && damage.Modifiers.PercentModifiersList
                    .Where(m => m.Fact == null || m.Fact.Owner != target || lasting.Contains(m.Fact))
                    .Sum(m => m.Value) <= NoDamageBonus);

        private static readonly FieldInfo _nullifyChances = typeof(WarhammerIncomingDamageNullifier)
            .GetField("m_NullifyChances", BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>언제나 켜져 있고 확률이 100% 이거나 100% 가 될 수 있는 무효화 효과가 있는지.</summary>
        private static bool MayAlwaysNullify(EntityFact fact)
        {
            foreach (var nullifier in fact.SelectComponents<WarhammerIncomingDamageNullifier>())
            {
                if (!(_nullifyChances?.GetValue(nullifier) is ContextValue chance)) continue;
                if (chance.ValueType == ContextValueType.Simple && chance.Value < 100) continue;
                if (IsLasting(nullifier, out _)) return true;
            }
            return false;
        }

        /// <summary>자기 자신을 지우는 동작이 달린 보호막(홀로필드 등)은 때려야 벗겨지므로 때릴 가치가 있다.</summary>
        private static bool RemovesItself(BlueprintBuff buff)
        {
            var elements = buff?.ElementsArray;
            if (elements == null) return false;

            foreach (var element in elements)
            {
                switch (element)
                {
                    case ContextActionRemoveSelf _: return true;
                    case ContextActionRemoveBuff remove when remove.Buff == buff: return true;
                    case ContextActionRemoveBuffSingleStack stack when stack.TargetBuff == buff: return true;
                }
            }
            return false;
        }

        private static readonly Dictionary<Type, FieldInfo> _restrictionFields = new Dictionary<Type, FieldInfo>();

        /// <summary>
        /// 이번 공격 한 번이 아니라 이 공격자의 모든 공격에 똑같이 적용되는 효과인지.
        /// 조건이 없거나, "특정 표식이 없는 공격자", "자신에게 보호막이 있을 때"처럼 때리는 방법과 상관없는 조건만 달린 경우다.
        /// 조건 필드의 공개 범위가 컴포넌트마다 달라 리플렉션으로 읽는다.
        /// </summary>
        private static bool IsLasting(object component, out bool conditional)
        {
            conditional = false;
            var type = component.GetType();
            if (!_restrictionFields.TryGetValue(type, out var field))
            {
                for (var t = type; field == null && t != null; t = t.BaseType)
                    field = t.GetField("Restrictions",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                _restrictionFields[type] = field;
            }
            if (field == null) return false;
            var property = (field.GetValue(component) as RestrictionCalculator)?.Property;
            conditional = property != null && !property.Empty;
            return !conditional || IsIndependentOfAttack(property);
        }

        private static bool IsIndependentOfAttack(PropertyCalculator property) => Array.TrueForAll(property.Getters, IsIndependentOfAttack);

        private static bool IsIndependentOfAttack(PropertyGetter getter)
        {
            switch (getter)
            {
                case HasFactGetter _:
                case FactRankGetter _:
                case IsAllyGetter _:
                case ArmyTypeGetter _:
                    return true;
                case ContextValueGetter constant:
                    return constant.Value.IsValueSimple;
                case PropertyCalculatorGetter nested:
                    return IsIndependentOfAttack(nested.Value);
                default:
                    return false;
            }
        }
    }
}
