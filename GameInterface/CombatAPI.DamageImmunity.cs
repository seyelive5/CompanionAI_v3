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
using Kingmaker.Mechanics.Damage;                       // DamageExtension.Contains
using Kingmaker.RuleSystem.Rules.Damage;                // CalculateDamageParams
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.FactLogic;                    // AddDamageTypeImmunity
using Kingmaker.UnitLogic.Mechanics;                    // ContextValue
using Kingmaker.UnitLogic.Mechanics.Actions;            // ContextActionRemove*
using Kingmaker.UnitLogic.Mechanics.Damage;             // DamageData
using Kingmaker.Utility.StatefulRandom;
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

        /// <summary>공격자의 주 무기 피해 종류까지 따진 면역.</summary>
        public static bool IsTargetImmuneToDamage(BaseUnitEntity target, BaseUnitEntity attacker)
        {
            if (target == null || attacker == null) return false;

            try
            {
                var damageType = attacker.Body?.PrimaryHand?.Weapon?.Blueprint?.DamageType;
                if (damageType == null) return false;

                foreach (var fact in target.Facts.List)
                {
                    if (fact == null) continue;
                    foreach (var immunity in fact.SelectComponents<AddDamageTypeImmunity>())
                        if (immunity.Types.Contains(damageType.Type)) return true;
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] IsTargetImmuneToDamage({target.CharacterName})");
                return false;
            }
            return IsTargetInvulnerable(target, attacker);
        }

        /// <summary>
        /// 피해 종류와 상관없이 어떤 공격도 통하지 않는 상태.
        /// 특정 무기·방향·첫 공격에만 듣는 효과와, 한 대 맞으면 벗겨지는 보호막은 면역으로 치지 않는다.
        /// </summary>
        public static bool IsTargetInvulnerable(BaseUnitEntity target, BaseUnitEntity attacker)
        {
            if (target == null || attacker == null) return false;

            try
            {
                HashSet<EntityFact> variableReductions = null;
                bool hasLastingNullifier = false;

                foreach (var fact in target.Facts.List)
                {
                    if (fact == null) continue;
                    switch (ReadDamageReduction(fact))
                    {
                        case DamageReduction.Total: return true;
                        case DamageReduction.Variable:
                            (variableReductions = variableReductions ?? new HashSet<EntityFact>()).Add(fact);
                            break;
                    }
                    hasLastingNullifier |= HasLastingNullifier(fact);
                }
                if (variableReductions == null && !hasLastingNullifier) return false;

                var attack = GetFirstWeaponAttack(attacker, secondHand: false);
                if (attack == null) return false;

                using (ContextData<DisableStatefulRandomContext>.Request())
                {
                    var damage = new CalculateDamageParams(attacker, target, attack).Trigger().ResultDamage;
                    if (damage == null) return false;
                    if (variableReductions != null && IsReducedToZero(damage, variableReductions)) return true;
                    return hasLastingNullifier && AbilityDataHelper.IsDamageNullifyGuaranteed(attack, target, damage);
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] IsTargetInvulnerable({target.CharacterName})");
                return false;
            }
        }

        private enum DamageReduction { None, Total, Variable }

        private static DamageReduction ReadDamageReduction(EntityFact fact)
        {
            var result = DamageReduction.None;

            // 같은 계열의 Initiator 판은 그 적이 "주는" 피해를 바꾸는 효과라 보지 않는다.
            foreach (var modifier in fact.SelectComponents<WarhammerDamageModifierTarget>())
            {
                if (!IsUnconditional(modifier)) continue;
                var multiplier = modifier.UnmodifiablePercentDamageModifier;
                if (multiplier != null && multiplier.Enabled) result = Worse(result, Classify(multiplier, 0));
                var bonus = modifier.PercentDamageModifier;
                if (bonus != null && bonus.Enabled) result = Worse(result, Classify(bonus, NoDamageBonus));
            }

            foreach (var modifier in fact.SelectComponents<WarhammerModifyIncomingAttackDamage>())
            {
                bool situational = modifier.OnlyFirstAttack || modifier.OnlyAgainstCaster || modifier.OnlyAgainstCasterPriorityTarget
                    || modifier.OnlyAgainstDirection || modifier.SpecificRangeType || modifier.OnlyAgainstFact;
                if (situational || modifier.PercentDamageModifier == null || !IsUnconditional(modifier)) continue;
                result = Worse(result, Classify(modifier.PercentDamageModifier, NoDamageBonus));
            }
            return result;
        }

        private static DamageReduction Classify(ContextValue value, int totalAt)
        {
            if (value.ValueType != ContextValueType.Simple) return DamageReduction.Variable;
            return value.Value <= totalAt ? DamageReduction.Total : DamageReduction.None;
        }

        private static DamageReduction Worse(DamageReduction a, DamageReduction b)
        {
            if (a == DamageReduction.Total || b == DamageReduction.Total) return DamageReduction.Total;
            return a == DamageReduction.Variable ? a : b;
        }

        private static bool IsReducedToZero(DamageData damage, HashSet<EntityFact> facts)
            => damage.Modifiers.PercentMultipliersExtraList.Any(m => m.Value <= 0 && m.Fact != null && facts.Contains(m.Fact))
                || damage.Modifiers.PercentModifiersList.Any(m => m.Value <= NoDamageBonus && m.Fact != null && facts.Contains(m.Fact));

        private static bool HasLastingNullifier(EntityFact fact)
        {
            foreach (var nullifier in fact.SelectComponents<WarhammerIncomingDamageNullifier>())
                if (IsUnconditional(nullifier)) return !RemovesItself(fact.Blueprint as BlueprintBuff);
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
        /// 발동 조건이 비어 있어 언제나 적용되는 효과인지. 조건 필드의 공개 범위가 컴포넌트마다 달라 리플렉션으로 읽는다.
        /// </summary>
        private static bool IsUnconditional(object component)
        {
            var type = component.GetType();
            if (!_restrictionFields.TryGetValue(type, out var field))
            {
                for (var t = type; field == null && t != null; t = t.BaseType)
                    field = t.GetField("Restrictions",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                _restrictionFields[type] = field;
            }
            var property = (field?.GetValue(component) as RestrictionCalculator)?.Property;
            return property == null || property.Empty;
        }
    }
}
