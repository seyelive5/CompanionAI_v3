// MachineSpirit/Knowledge/BlueprintKnowledge.cs
// 게임 자료(블루프린트, 백과사전)에서 이름과 설명을 읽는다.
using System;
using System.Collections.Generic;
using System.Text;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Encyclopedia;
using Kingmaker.Blueprints.Encyclopedia.Blocks;
using Kingmaker.Blueprints.Items.Weapons;
using Kingmaker.Blueprints.Quests;
using Kingmaker.UnitLogic.Abilities.Blueprints;

namespace CompanionAI_v3.MachineSpirit.Knowledge
{
    internal static class BlueprintKnowledge
    {
        /// <summary>
        /// 검색할 만한 종류면 모음에 넣는다.
        /// 적 유닛은 넣지 않는다 — 게임이 유닛 설명을 비워 두어 이름밖에 없다.
        /// </summary>
        public static void Collect(BlueprintScriptableObject blueprint, KnowledgeCollector into)
        {
            switch (blueprint)
            {
                // 이름이 비어 있는 것은 적의 내장 무기다. 게임은 이때 "공격" 같은 분류 이름을 대신 돌려준다.
                case BlueprintItemWeapon weapon when !string.IsNullOrWhiteSpace(weapon.LocalizedName):
                    into.Add(weapon.AssetGuid, "weapon", weapon.Name, WeaponText(weapon));
                    break;
                case BlueprintAbility ability:
                    into.Add(ability.AssetGuid, "ability", ability.Name, ability.Description);
                    break;
                case BlueprintQuest quest:
                    into.Add(quest.AssetGuid, "quest", quest.Title, quest.GetDescription());
                    break;
                case BlueprintEncyclopediaPage page:
                    into.Add(page.AssetGuid, "lore", page.Title, PageText(page));
                    break;
            }
        }

        private static string WeaponText(BlueprintItemWeapon weapon)
        {
            if (weapon.WarhammerMaxDamage <= 0) return weapon.Description;
            var sb = new StringBuilder();
            sb.Append($"Damage {weapon.WarhammerDamage}-{weapon.WarhammerMaxDamage}");
            sb.Append($", armor penetration {weapon.WarhammerPenetration}%");
            sb.Append(weapon.IsMelee ? ", melee" : $", range {weapon.WarhammerMaxDistance} cells");
            if (weapon.RateOfFire > 1) sb.Append($", burst of {weapon.RateOfFire}");
            if (weapon.DamageType != null) sb.Append($", {weapon.DamageType.Type} damage");
            return sb.Append(". ").Append(weapon.Description).ToString();
        }

        /// <summary>용어집 항목은 글 상자 없이 설명만 따로 갖는다.</summary>
        private static string PageText(BlueprintEncyclopediaPage page)
        {
            if (page is BlueprintEncyclopediaGlossaryEntry term) return term.GetDescription();

            var sb = new StringBuilder();
            foreach (var block in page.Blocks)
                if (block is BlueprintEncyclopediaBlockText textBlock) sb.Append((string)textBlock.Text).Append(' ');
            return sb.ToString();
        }

        public static List<string> AllGuids()
        {
            // 게임은 목록을 밖으로 내주지 않는다. 형식이 바뀌면 여기서 예외가 나고 색인을 만들지 않는다.
            var field = HarmonyLib.AccessTools.Field(typeof(Kingmaker.Blueprints.JsonSystem.BlueprintsCache), "m_LoadedBlueprints")
                ?? throw new MissingFieldException("BlueprintsCache.m_LoadedBlueprints");
            var loaded = (System.Collections.IDictionary)field.GetValue(ResourcesLibrary.BlueprintsCache);
            var guids = new List<string>(loaded.Count);
            foreach (var key in loaded.Keys) guids.Add(key.ToString());
            return guids;
        }
    }
}
