using System.Collections.Generic;
using System.Linq;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Items;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Actions;
using AttackHand = Kingmaker.UnitLogic.Mechanics.Actions.WarhammerContextActionPerformAttack.AttackHand;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>무기로 때리는 능력이 어느 손의 무기를 쓰는가. 클래스 능력은 무기에 딸려 있지 않아 AbilityData.Weapon 이 비어 있다.</summary>
    public static partial class CombatAPI
    {
        internal static List<ItemEntityWeapon> GetStrikingWeapons(AbilityData ability, BaseUnitEntity caster)
        {
            var weapons = new List<ItemEntityWeapon>();
            var primary = caster?.Body?.PrimaryHand?.MaybeWeapon;
            var secondary = caster?.Body?.SecondaryHand?.MaybeWeapon;
            var components = ability.Blueprint.ComponentsArray;

            var dance = components.OfType<AbilityCustomBladeDance>().FirstOrDefault();
            var burst = components.OfType<AbilityMeleeBurst>().FirstOrDefault();
            if (dance != null) AddDanceWeapons(weapons, dance, ability.Weapon, primary, secondary);
            else if (burst != null && burst.UseSpecificWeapon && !burst.UseOnSourceWeapon) weapons.Add(PickHand(burst.UseSecondWeapon, primary, secondary));
            else weapons.Add(ability.Weapon ?? FindDeliveredWeaponAttack(ability, caster)?.Weapon);

            foreach (var attack in (ability.Blueprint.ElementsArray ?? Enumerable.Empty<Element>()).OfType<WarhammerContextActionPerformAttack>())
                if (attack.UseCurrentWeapon) AddHeldWeapons(weapons, attack, primary, secondary);

            weapons.RemoveAll(weapon => weapon == null);
            if (weapons.Count == 0) weapons.AddRange(new[] { primary, secondary }.Where(weapon => weapon != null));
            return weapons;
        }

        private static ItemEntityWeapon PickHand(bool second, ItemEntityWeapon primary, ItemEntityWeapon secondary)
            => second ? secondary ?? primary : primary ?? secondary;

        /// <summary>고르는 규칙은 AbilityCustomBladeDance.Deliver 와 같다. 두 손에 맞는 무기가 있으면 번갈아 벤다.</summary>
        private static void AddDanceWeapons(
            List<ItemEntityWeapon> weapons, AbilityCustomBladeDance dance, ItemEntityWeapon source, ItemEntityWeapon primary, ItemEntityWeapon secondary)
        {
            bool Fits(ItemEntityWeapon weapon)
                => weapon != null && (!dance.UseSpecificWeaponClassification || weapon.Blueprint.Classification == dance.Classification);

            if (!dance.UseSpecificWeapon && Fits(primary) && Fits(secondary))
            {
                weapons.Add(primary);
                weapons.Add(secondary);
            }
            else if (dance.UseSpecificWeaponClassification) weapons.Add(Fits(primary) ? primary : secondary);
            else if (dance.UseSpecificWeapon && !dance.UseOnSourceWeapon) weapons.Add(PickHand(dance.UseSecondWeapon, primary, secondary));
            else weapons.Add(source);
        }

        private static void AddHeldWeapons(
            List<ItemEntityWeapon> weapons, WarhammerContextActionPerformAttack attack, ItemEntityWeapon primary, ItemEntityWeapon secondary)
        {
            bool Fits(ItemEntityWeapon weapon)
                => weapon != null && (!attack.OnlyMeleeWeapon || weapon.Blueprint.IsMelee)
                   && (!attack.UseSpecificWeaponClassification || weapon.Blueprint.Classification == attack.Classification);

            bool usesPrimary = attack.Hand != AttackHand.SecondaryHand && Fits(primary);
            bool usesSecondary = attack.Hand != AttackHand.PrimaryHand && Fits(secondary)
                                 && !(attack.Hand == AttackHand.AnyHand && usesPrimary);
            if (usesPrimary) weapons.Add(primary);
            if (usesSecondary) weapons.Add(secondary);
        }
    }
}
