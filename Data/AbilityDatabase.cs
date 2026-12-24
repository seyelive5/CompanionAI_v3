using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.EntitySystem.Stats.Base;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Buffs.Components;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.Utility;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Data
{
    /// <summary>
    /// 통합 능력 데이터베이스
    /// v2.2에서 포팅 - GUID 기반 정확한 스킬 식별
    /// </summary>
    public static class AbilityDatabase
    {
        #region Data Structure

        /// <summary>
        /// 능력 정보 구조체
        /// </summary>
        public class AbilityInfo
        {
            public string Guid { get; }
            public string Name { get; }
            public AbilityTiming Timing { get; }
            public float HPThreshold { get; }
            public float TargetHPThreshold { get; }
            public AbilityFlags Flags { get; }

            public AbilityInfo(string guid, string name, AbilityTiming timing,
                float hpThreshold = 0f, float targetHP = 0f, AbilityFlags flags = AbilityFlags.None)
            {
                Guid = guid;
                Name = name;
                Timing = timing;
                HPThreshold = hpThreshold;
                TargetHPThreshold = targetHP;
                Flags = flags;
            }

            public bool IsSingleUse => (Flags & AbilityFlags.SingleUse) != 0;
            public bool IsDangerous => (Flags & AbilityFlags.Dangerous) != 0;
        }

        #endregion

        #region GUID Database

        private static readonly Dictionary<string, AbilityInfo> Database = new()
        {
            // ========================================
            // PostFirstAction - 첫 행동 후 사용
            // ========================================

            // Daring Breach - AP/MP 를 전부 되돌리므로 다 쓴 뒤에 쓴다
            { "51366be5481b4ca7b348d9ac69a79f46", new AbilityInfo("51366be5481b4ca7b348d9ac69a79f46", "DaringBreach", AbilityTiming.PostFirstAction) },
            { "ed21642647a14ead9a09183cd5318d11", new AbilityInfo("ed21642647a14ead9a09183cd5318d11", "DaringBreach_Ultimate", AbilityTiming.PostFirstAction) },

            // Run and Gun
            { "22a25a3e418246ccbe95f2cc81c17473", new AbilityInfo("22a25a3e418246ccbe95f2cc81c17473", "RunAndGun_HeavyBolter", AbilityTiming.PostFirstAction) },
            { "cfc7943b71f04a1c9be6465946fc9ee2", new AbilityInfo("cfc7943b71f04a1c9be6465946fc9ee2", "RunAndGun_Mob", AbilityTiming.PostFirstAction) },
            { "5e60764f84c94277ae6a78b63a1fd2aa", new AbilityInfo("5e60764f84c94277ae6a78b63a1fd2aa", "RunAndGun_Soldier", AbilityTiming.PostFirstAction) },

            // ========================================
            // PreCombatBuff - 전투 시작 시 버프
            // ========================================

            // Defensive Stance (★ v3.7.65: IsDefensiveStance 플래그 추가)
            { "cd42292391e74ba7809d0600ddb43a8d", new AbilityInfo("cd42292391e74ba7809d0600ddb43a8d", "DefensiveStance", AbilityTiming.PreCombatBuff, flags: AbilityFlags.IsDefensiveStance) },
            { "dfda4e8761d44549b0e70b10a71947fc", new AbilityInfo("dfda4e8761d44549b0e70b10a71947fc", "DefensiveStance_Recover", AbilityTiming.PreCombatBuff, flags: AbilityFlags.IsDefensiveStance) },
            { "39247f7f6f024676a693a7e04fcc631d", new AbilityInfo("39247f7f6f024676a693a7e04fcc631d", "DefensiveStance_Vanguard", AbilityTiming.PreCombatBuff, flags: AbilityFlags.IsDefensiveStance) },

            // Bulwark (★ v3.7.65: IsDefensiveStance 플래그 추가)
            { "0b693a158fed42a387d5f61ff6f0ae4c", new AbilityInfo("0b693a158fed42a387d5f61ff6f0ae4c", "Bulwark", AbilityTiming.PreCombatBuff, flags: AbilityFlags.IsDefensiveStance) },
            { "b064fd994f804996afc43725ffb75f7c", new AbilityInfo("b064fd994f804996afc43725ffb75f7c", "Bulwark_Strategy", AbilityTiming.PreCombatBuff, flags: AbilityFlags.IsDefensiveStance) },

            // ★ v3.8.21: ForcefulStrike - 강타 (다음 공격 밀기 효과)
            { "93d58dfeb6c648858c130e0a902f6ed6", new AbilityInfo("93d58dfeb6c648858c130e0a902f6ed6", "ForcefulStrike", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ========================================
            // TurnEnding - 턴 종료 스킬
            // ========================================

            // ★ v3.7.65: IsDefensiveStance 플래그 추가
            { "f6a60b4556214528b0ce295c4f69306e", new AbilityInfo("f6a60b4556214528b0ce295c4f69306e", "StalwartDefense", AbilityTiming.TurnEnding, flags: AbilityFlags.IsDefensiveStance) },

            // ========================================
            // Reload - 재장전 (★ v3.7.65: IsReloadAbility 플래그 추가)
            // ========================================

            { "98f4a31b68e446ad9c63411c7b349146", new AbilityInfo("98f4a31b68e446ad9c63411c7b349146", "Reload", AbilityTiming.Reload, flags: AbilityFlags.IsReloadAbility) },
            { "b1704fc05eeb406ba23158061e765cac", new AbilityInfo("b1704fc05eeb406ba23158061e765cac", "Reload_NoAoO", AbilityTiming.Reload, flags: AbilityFlags.IsReloadAbility) },
            { "1e3a9caa44f04f7696ad5bd4ec4056a3", new AbilityInfo("1e3a9caa44f04f7696ad5bd4ec4056a3", "Reload_Kellermoph", AbilityTiming.Reload, flags: AbilityFlags.IsReloadAbility) },
            { "1cedb5f0cf104f57a88f91168e4c0df8", new AbilityInfo("1cedb5f0cf104f57a88f91168e4c0df8", "Reload_PostCombat", AbilityTiming.Reload, flags: AbilityFlags.IsReloadAbility) },
            // 유탄발사기 벨트 채우기(DLC). CanTargetFriends+Helpful 이라 미등록이면 버프로 분류되어 AP 를 낭비한다.
            { "7767f0193b9144fba8c26a3a9fdf20cd", new AbilityInfo("7767f0193b9144fba8c26a3a9fdf20cd", "Reload_GrenadeBelt", AbilityTiming.Reload, flags: AbilityFlags.IsReloadAbility) },

            // ========================================
            // Taunt - 도발 (★ v3.7.65: IsTauntAbility 플래그 추가)
            // ========================================

            { "742ab23861c544b38f26e17175d17183", new AbilityInfo("742ab23861c544b38f26e17175d17183", "Taunt", AbilityTiming.Taunt, flags: AbilityFlags.IsTauntAbility) },
            { "46e7a840c3d04703b154660efb45538b", new AbilityInfo("46e7a840c3d04703b154660efb45538b", "Taunt_Vanguard", AbilityTiming.Taunt, flags: AbilityFlags.IsTauntAbility) },
            // ★ v3.8.21: PointTarget 플래그 추가 (Point-target AOE 도발)
            { "13e41af1d54c458da81050336ce8e0fc", new AbilityInfo("13e41af1d54c458da81050336ce8e0fc", "MockingCry", AbilityTiming.Taunt, flags: AbilityFlags.PointTarget | AbilityFlags.IsTauntAbility) },
            { "383d89aaa52f4c3f8e19a02659ce19e7", new AbilityInfo("383d89aaa52f4c3f8e19a02659ce19e7", "ProvocatorHelm", AbilityTiming.Taunt, flags: AbilityFlags.IsTauntAbility) },

            // ========================================
            // Finisher - 마무리 (★ v3.7.65: IsFinisherAbility 플래그 추가)
            // ========================================

            { "6a4c3b65dff840e0aab5966ffe8aa7ba", new AbilityInfo("6a4c3b65dff840e0aab5966ffe8aa7ba", "DeathSentence", AbilityTiming.Finisher, targetHP: 30f, flags: AbilityFlags.IsFinisherAbility) },
            { "5b8545bc7a90491d865410a585071efe", new AbilityInfo("5b8545bc7a90491d865410a585071efe", "MissionComplete", AbilityTiming.Finisher, targetHP: 30f, flags: AbilityFlags.IsFinisherAbility) },
            { "cf6c3356a9b44dd7badea16a625687be", new AbilityInfo("cf6c3356a9b44dd7badea16a625687be", "MissionComplete_Sub", AbilityTiming.Finisher, targetHP: 30f, flags: AbilityFlags.IsFinisherAbility) },
            { "ed10346264414140936abd17d6c5b445", new AbilityInfo("ed10346264414140936abd17d6c5b445", "TwilightDismantle", AbilityTiming.Finisher, targetHP: 25f, flags: AbilityFlags.IsFinisherAbility) },
            { "614fe492067d4b50b03695782af00f00", new AbilityInfo("614fe492067d4b50b03695782af00f00", "PowerMaulFinish", AbilityTiming.Finisher, targetHP: 30f, flags: AbilityFlags.IsFinisherAbility) },
            { "70b2fcb4c67544da847ea8e0792191d5", new AbilityInfo("70b2fcb4c67544da847ea8e0792191d5", "InstantExecution_Desperate", AbilityTiming.Finisher, targetHP: 30f, flags: AbilityFlags.IsFinisherAbility) },

            // ========================================
            // HeroicAct - Momentum 175+
            // ========================================

            { "635161f3087c4294bf39c5fefe3d01af", new AbilityInfo("635161f3087c4294bf39c5fefe3d01af", "ChainLightning", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "fda0e6fc865d4712a8dd48a63bce326e", new AbilityInfo("fda0e6fc865d4712a8dd48a63bce326e", "NurglesGift", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            // ★ v3.0.43: AllyTarget 플래그 추가 (Friend=True, Self=False)
            { "234425ce980548588fc9bb0fbd08497b", new AbilityInfo("234425ce980548588fc9bb0fbd08497b", "DataBlessing", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.AllyTarget) },
            { "ac688f9b6e8443da8380431780785eb8", new AbilityInfo("ac688f9b6e8443da8380431780785eb8", "PrecisionTuning", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.AllyTarget) },
            { "1497623133f74bcabd797aecdab2bb05", new AbilityInfo("1497623133f74bcabd797aecdab2bb05", "InstantExecution_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "8dfbb8da5a3b4a5b83e45934661fdd82", new AbilityInfo("8dfbb8da5a3b4a5b83e45934661fdd82", "Cannibalize", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "bba2c59af522402f8a6c2690256b1f8e", new AbilityInfo("bba2c59af522402f8a6c2690256b1f8e", "EndlessSlaughter", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "1a0e3b0471da4d61be248f36eac5fdaa", new AbilityInfo("1a0e3b0471da4d61be248f36eac5fdaa", "Frenzy", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "7a05cb34622f47fb8e704cebbfab3df8", new AbilityInfo("7a05cb34622f47fb8e704cebbfab3df8", "IncendiaryRounds", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "189ed32cd3c746078d63bd98c58ef05f", new AbilityInfo("189ed32cd3c746078d63bd98c58ef05f", "PainRetribution", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "8f34b8e6b92e48e09d411e34de5e5462", new AbilityInfo("8f34b8e6b92e48e09d411e34de5e5462", "SwiftAttack", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "49977f6a6b414182bb6af1f130073981", new AbilityInfo("49977f6a6b414182bb6af1f130073981", "TzeentchTerror", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "741837887a4f429193ba44ad3948a71a", new AbilityInfo("741837887a4f429193ba44ad3948a71a", "Overdose", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "f8629a743eaf414eb8bf79edee9b02d0", new AbilityInfo("f8629a743eaf414eb8bf79edee9b02d0", "LifeDrain", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "14c15a3b56d54b30addcc1df8f4a6420", new AbilityInfo("14c15a3b56d54b30addcc1df8f4a6420", "LifeDrain_Sculptor", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "1598fb26e644442098e72562537ae660", new AbilityInfo("1598fb26e644442098e72562537ae660", "DeathSentence_Divination", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "84ddefd28f224d5fb3f5e176375c1f05", new AbilityInfo("84ddefd28f224d5fb3f5e176375c1f05", "Inferno", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "bdde427505b14cd68b20ab0d915d5fe3", new AbilityInfo("bdde427505b14cd68b20ab0d915d5fe3", "EmperorsWrath", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "9edd0e95bfea4532b764920a7b7f67bf", new AbilityInfo("9edd0e95bfea4532b764920a7b7f67bf", "Binding", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },
            { "5b19d80b3d694f77b84c2b38a04efe8f", new AbilityInfo("5b19d80b3d694f77b84c2b38a04efe8f", "DeathPhantom", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse) },

            // ========================================
            // Healing - 치료
            // ========================================

            { "083d5280759b4ed3a2d0b61254653273", new AbilityInfo("083d5280759b4ed3a2d0b61254653273", "Medikit", AbilityTiming.Healing) },
            { "b6e3c9398ea94c75afdbf61633ce2f85", new AbilityInfo("b6e3c9398ea94c75afdbf61633ce2f85", "Medikit_BattleMedic", AbilityTiming.Healing) },
            { "dd2e9a6170b448d4b2ec5a7fe0321e65", new AbilityInfo("dd2e9a6170b448d4b2ec5a7fe0321e65", "CombatStimMedikit", AbilityTiming.Healing) },
            { "ededbc48a7f24738a0fdb708fc48bb4c", new AbilityInfo("ededbc48a7f24738a0fdb708fc48bb4c", "MedicMedikit", AbilityTiming.Healing) },
            { "1359b77cf6714555895e2d3577f6f9b9", new AbilityInfo("1359b77cf6714555895e2d3577f6f9b9", "GladiatorHealKit", AbilityTiming.Healing) },
            { "48ac9afb9b6d4caf8d488ea85d3d60ac", new AbilityInfo("48ac9afb9b6d4caf8d488ea85d3d60ac", "SkinPatch", AbilityTiming.Healing) },
            { "2e9a23383b574408b4acdf6b62f6ed9b", new AbilityInfo("2e9a23383b574408b4acdf6b62f6ed9b", "LabourerMedikit", AbilityTiming.Healing) },
            { "2081944e0fd8481e84c30ec03cfdc04e", new AbilityInfo("2081944e0fd8481e84c30ec03cfdc04e", "ProperCare", AbilityTiming.Healing) },
            { "d722bfac662c40f9b2a47dc6ea70d00a", new AbilityInfo("d722bfac662c40f9b2a47dc6ea70d00a", "LargeMedikit", AbilityTiming.Healing) },
            { "0a88bfaa16ff41ea847ea14f58b384da", new AbilityInfo("0a88bfaa16ff41ea847ea14f58b384da", "TraumaCare", AbilityTiming.Healing) },

            // ========================================
            // SelfDamage - 자해 스킬
            // ========================================

            // ★ v3.0.42: BloodOath는 적을 마킹하는 스킬 (SelfDamage → Marker)
            // 적에게 사용 → 공격 시 보너스 획득, HP 비용 있음
            // ★ v3.9.50: HP 임계값 상향 (자해 스킬 제한 강화)
            { "590c990c1d684fd09ae883754d28a8ac", new AbilityInfo("590c990c1d684fd09ae883754d28a8ac", "BloodOath", AbilityTiming.Marker, hpThreshold: 70f, flags: AbilityFlags.EnemyTarget) },
            // 블루프린트 실측 교정: "Bloodletting"(실명 Ensanguinate)은 자해(HP코스트)가
            // 아님 — AbilityResourceWounds 없음, 대신 +3 MP 회복(RestoreActionPoints) + 5뎀 자체 출혈 DOT.
            // 기존 SelfDamage/hp60 등록은 오류(HP코스트 오인). 자체 출혈이 있으므로 hp40 게이트는 유지하되
            // PreAttackBuff 로 재분류(60%↓ 사장 해소). 라벨도 실명으로 정정.
            { "858e841542554025bc3ecdb6336b87ea", new AbilityInfo("858e841542554025bc3ecdb6336b87ea", "Ensanguinate", AbilityTiming.PreAttackBuff, hpThreshold: 40f, flags: AbilityFlags.SelfTargetOnly) },
            { "566b140329b3441aafa971d729124947", new AbilityInfo("566b140329b3441aafa971d729124947", "RecklessDecision", AbilityTiming.SelfDamage, hpThreshold: 80f) },
            // ★ v3.0.43: HyperMetabolism는 아군에게 추가 턴을 주는 버프 (SelfDamage → PreCombatBuff)
            // 아군 타겟 + 단일 사용, HP 임계값은 아군에게 적용되지 않으므로 제거
            { "29b7ab2d3e2640f3ad20a5c44c300346", new AbilityInfo("29b7ab2d3e2640f3ad20a5c44c300346", "HyperMetabolism", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SingleUse | AbilityFlags.AllyTarget) },
            // ★ v3.0.43: OathOfEndurance 제거 - 가짜 GUID (게임에 존재하지 않는 능력)

            // ========================================
            // DangerousAoE - 위험한 AoE
            // ========================================

            { "1a508a8b705e427aa00dcae2bdba407e", new AbilityInfo("1a508a8b705e427aa00dcae2bdba407e", "LidlessGaze_Mob", AbilityTiming.DangerousAoE, flags: AbilityFlags.Dangerous) },
            { "b932b545f5d8460ab562b0003294e775", new AbilityInfo("b932b545f5d8460ab562b0003294e775", "LidlessGaze", AbilityTiming.DangerousAoE, flags: AbilityFlags.Dangerous) },
            { "b79546d74c044b2e936362536656ab6f", new AbilityInfo("b79546d74c044b2e936362536656ab6f", "BladeDance_Master", AbilityTiming.DangerousAoE, flags: AbilityFlags.Dangerous) },
            { "e955823f54d24088ae1fdefe88d3684d", new AbilityInfo("e955823f54d24088ae1fdefe88d3684d", "BladeDance_Reaper", AbilityTiming.DangerousAoE, flags: AbilityFlags.Dangerous) },
            // 지속 피해에 걸린 적에게만 듣는 제자리 광역
            { "fd305e7458de42b5a28fa8b80437cf03", new AbilityInfo("fd305e7458de42b5a28fa8b80437cf03", "Executioner_Aggravate", AbilityTiming.DangerousAoE, flags: AbilityFlags.RequiresDot) },
            { "c7aa03a421304fecb25ba7065bb33a18", new AbilityInfo("c7aa03a421304fecb25ba7065bb33a18", "InstabilityDetonator", AbilityTiming.DangerousAoE, flags: AbilityFlags.RequiresDot) },
            // 갈고리로 적을 끌어와 때린다. 시전자는 보통 제자리에 남으므로 돌진이 아니다.
            { "3f08aba9f5a64736b31da1e449da0d05", new AbilityInfo("3f08aba9f5a64736b31da1e449da0d05", "MagneticHook_Enemy", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },
            { "edd1a35b92d64bad9aaa09bbaa522797", new AbilityInfo("edd1a35b92d64bad9aaa09bbaa522797", "MagneticHook_Fighter_Enemy", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // ========================================
            // Debuff - 디버프
            // ========================================

            { "197b8a8a12b0442db7ffee1067cf3d97", new AbilityInfo("197b8a8a12b0442db7ffee1067cf3d97", "ExposeWeakness", AbilityTiming.Debuff) },
            { "c8b1b420e52c46699781bf2789e9905c", new AbilityInfo("c8b1b420e52c46699781bf2789e9905c", "ExposeWeakness_Sub", AbilityTiming.Debuff) },
            // ★ v3.0.34: Master Tactician - 목표 지정은 Marker로 재분류
            { "91d40472299d48ffa675c249c4226d64", new AbilityInfo("91d40472299d48ffa675c249c4226d64", "AssignObjective", AbilityTiming.Marker, flags: AbilityFlags.EnemyTarget) },

            // ★ v3.0.29: Operative 적 분석 (Analyze Enemies) - exploit 추가, 공격 아님!
            { "502b9195c84c42c5b180f3f63ed7955c", new AbilityInfo("502b9195c84c42c5b180f3f63ed7955c", "AnalyzeEnemies", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },
            { "18f968c992344aa08d873bab8ae6a7af", new AbilityInfo("18f968c992344aa08d873bab8ae6a7af", "AnalyzeEnemies_Mob", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },
            { "aa56d3dd1b744673ba16672a1ea1cfb1", new AbilityInfo("aa56d3dd1b744673ba16672a1ea1cfb1", "AnalyzeEnemies_OffbeatSight", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },
            { "50dd16833a7a4ffcaab972fe3fca3980", new AbilityInfo("50dd16833a7a4ffcaab972fe3fca3980", "AnalyzeEnemies_Starport", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // ★ v3.0.30: 기계령 추방 (Machine Spirit Banishment) - 적 공격력 감소 디버프
            { "0b8058ef3f33406faebea94ee7967d66", new AbilityInfo("0b8058ef3f33406faebea94ee7967d66", "MachineSpiritBanishment", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // ========================================
            // ★ v3.0.31: Operative 유틸리티 스킬 (공격 아님!)
            // ========================================

            // Intimidation (위협) - 다음 공격에 협박 효과 부여
            { "aedb4d2a2fd049db9c3f61b6737043a4", new AbilityInfo("aedb4d2a2fd049db9c3f61b6737043a4", "Intimidation", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Joint Analysis (합동 분석) - 아군 공격도 exploit 제거 효과 부여
            { "6f6d2e22b4e744dd9e777b769c1aa167", new AbilityInfo("6f6d2e22b4e744dd9e777b769c1aa167", "JointAnalysis", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Precise Attack (정밀 공격) - 다음 공격 명중률/엄폐 무시+
            { "7b00b5ea0dc246e1a304619d5678ca5b", new AbilityInfo("7b00b5ea0dc246e1a304619d5678ca5b", "PreciseAttack", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Tactical Knowledge (전술 지식) - exploit 제거 후 아군 방어 버프
            { "2a417cde46674ae0a5da8dcfd9ec621d", new AbilityInfo("2a417cde46674ae0a5da8dcfd9ec621d", "TacticalKnowledge", AbilityTiming.PreCombatBuff, flags: AbilityFlags.PointTarget) },

            // ========================================
            // GapCloser - 갭 클로저
            // ========================================

            { "c78506dd0e14f7c45a599990e4e65038", new AbilityInfo("c78506dd0e14f7c45a599990e4e65038", "Charge", AbilityTiming.GapCloser) },
            { "40800d54d3d64c7cb2d746cc2cce9a1b", new AbilityInfo("40800d54d3d64c7cb2d746cc2cce9a1b", "Charge_CSM", AbilityTiming.GapCloser) },
            { "67f785ba0562480697aa3735bdd9e0c2", new AbilityInfo("67f785ba0562480697aa3735bdd9e0c2", "Charge_Uralon", AbilityTiming.GapCloser) },
            { "4955b43454f6488f82892e166c76c995", new AbilityInfo("4955b43454f6488f82892e166c76c995", "Charge_Fighter", AbilityTiming.GapCloser) },
            { "d9f20b396eb64a4293c9e3bd3270e0dc", new AbilityInfo("d9f20b396eb64a4293c9e3bd3270e0dc", "UnstoppableOnslaught", AbilityTiming.GapCloser) },
            { "8fed5098066b48efa1e09a14f7b8f6c6", new AbilityInfo("8fed5098066b48efa1e09a14f7b8f6c6", "Ambush_Ambull", AbilityTiming.GapCloser) },
            { "c3e407372e02483e87b350235fc409f0", new AbilityInfo("c3e407372e02483e87b350235fc409f0", "AmbushTeleport_Ambull", AbilityTiming.GapCloser) },

            // ========================================
            // DOTIntensify - DoT 강화 스킬
            // ========================================

            { "7720d74e51f94184bb43b97ce9c9e53f", new AbilityInfo("7720d74e51f94184bb43b97ce9c9e53f", "ShapeFlames", AbilityTiming.DOTIntensify) },
            { "24f1e49a2294434da2dc17edb6808517", new AbilityInfo("24f1e49a2294434da2dc17edb6808517", "FanTheFlames", AbilityTiming.DOTIntensify) },
            { "cb3a7a2b865d424183d290b4ff8d3f34", new AbilityInfo("cb3a7a2b865d424183d290b4ff8d3f34", "FanTheFlames_EnemiesOnly", AbilityTiming.DOTIntensify) },

            // ========================================
            // ChainEffect - 연쇄 효과 스킬
            // ========================================

            { "7b68b4aa3c024f348a20dce3ef172e40", new AbilityInfo("7b68b4aa3c024f348a20dce3ef172e40", "ChainLightning", AbilityTiming.ChainEffect, flags: AbilityFlags.SingleUse) },
            { "3c48374cbe244fc2bb8b6293230a6829", new AbilityInfo("3c48374cbe244fc2bb8b6293230a6829", "ChainLightning_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse) },

            // ========================================
            // ★ v3.0.28: Marker - 마킹 스킬 (데미지 없음, 적 표시만)
            // ========================================

            // Bounty Hunter - 사냥감 표시 스킬 (공격 아님!)
            { "b97c9e76f6ca46d3bb8ccd86baa9d7c9", new AbilityInfo("b97c9e76f6ca46d3bb8ccd86baa9d7c9", "HuntDownThePrey", AbilityTiming.Marker, flags: AbilityFlags.EnemyTarget) },
            { "43ee13d74e824d07a0fa2a651c23df40", new AbilityInfo("43ee13d74e824d07a0fa2a651c23df40", "ChoosePrey_Noble", AbilityTiming.Marker, flags: AbilityFlags.EnemyTarget) },

            // ★ v3.0.32: Warrior - 숙적 (Sworn Enemy) - 마킹 스킬 (데미지 없음, 보너스 부여만)
            { "4696f02da13b4596b941bb950d945a05", new AbilityInfo("4696f02da13b4596b941bb950d945a05", "SwornEnemy", AbilityTiming.Marker, flags: AbilityFlags.EnemyTarget) },

            // ========================================
            // ★ v3.0.33: Warrior 추가 스킬
            // ========================================

            // Endure - 방어 버프 (Deflection + Temporary Wounds)
            { "4d2f2a839d2340388d45cf4cf66c947b", new AbilityInfo("4d2f2a839d2340388d45cf4cf66c947b", "Endure", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly | AbilityFlags.IsDefensiveStance) }, // ★ v3.8.61: HP 위급 시 방어 능력

            // ★ v3.6.6: Break Through - 베기(Slice) 4회 보너스 부여
            // PostFirstAction → PreAttackBuff로 변경: MP 회복 없이 보너스 공격만 부여하므로
            // Run and Gun이 아닌 공격 전 버프로 분류 (근접 공격 가능 시에만 효과적)
            { "54f73c2523524544a8d7ffc3807056f0", new AbilityInfo("54f73c2523524544a8d7ffc3807056f0", "BreakThrough", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ========================================
            // ★ v3.0.34: Bladedancer 스킬
            // ========================================

            // ★ v3.0.81: Death from Above - 핵심 갭클로저 (3칸 점프 + 착지 피해)
            // 충전 기반, 적 처치 시 충전 회복, 적극 활용 권장
            // PointTarget: 셀 타겟 능력 → MovementPlanner에서 착지 위치 계산
            { "6f1b7cfb48a0450cb85ce8a8879502de", new AbilityInfo("6f1b7cfb48a0450cb85ce8a8879502de", "DeathFromAbove", AbilityTiming.GapCloser, flags: AbilityFlags.PointTarget) },

            // ★ v3.1.24: 죽음 강림 (Death Descending) 변형들
            // Free/Spring/Targeted: PointTarget (착지 위치 지정)
            // ★ v3.8.17: Ultimate: EnemyTarget (적 직접 타겟 - 블루프린트 확인: CanTargetPoint=false, CanTargetEnemies=true)
            { "780c0fb08c2e4205a8f6df9b9fc2ed3b", new AbilityInfo("780c0fb08c2e4205a8f6df9b9fc2ed3b", "DeathFromAbove_Free", AbilityTiming.GapCloser, flags: AbilityFlags.PointTarget) },
            { "bdb0bd56d86a45dc914226ea4704f5f6", new AbilityInfo("bdb0bd56d86a45dc914226ea4704f5f6", "DeathFromAbove_Spring", AbilityTiming.GapCloser, flags: AbilityFlags.PointTarget) },
            { "2fe0f07d130c4af2ab23a9ce75efad5a", new AbilityInfo("2fe0f07d130c4af2ab23a9ce75efad5a", "DeathFromAbove_Targeted", AbilityTiming.GapCloser, flags: AbilityFlags.PointTarget) },
            { "4c8e11fc01cc4923895e0246be178aea", new AbilityInfo("4c8e11fc01cc4923895e0246be178aea", "DeathFromAbove_Ultimate", AbilityTiming.GapCloser, flags: AbilityFlags.EnemyTarget) },

            // Death Waltz (Heroic Act) - Momentum 175+ 필요
            { "d52b8f3b44434f2798cd3a01c97fd1ed", new AbilityInfo("d52b8f3b44434f2798cd3a01c97fd1ed", "DeathWaltz_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Death Waltz (Desperate Measures) - 긴급 상황, 트라우마 유발
            { "e90bd23750dc4390a9bff3d8c3abab0b", new AbilityInfo("e90bd23750dc4390a9bff3d8c3abab0b", "DeathWaltz_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // ★ v3.0.43: Oath of Vengeance - 아군 지정 버프 (SelfDamage → PreCombatBuff)
            // wound 소모하지만 타겟은 아군, 해당 아군 공격한 적에게 크리 보너스
            // ★ v3.9.50: HP 임계값 상향 (60 → 70)
            { "3774147440ac412a876725b9b2b24682", new AbilityInfo("3774147440ac412a876725b9b2b24682", "OathOfVengeance", AbilityTiming.PreCombatBuff, hpThreshold: 70f, flags: AbilityFlags.AllyTarget) },

            // Captive Audience - 다음 공격에 출혈+고정 효과 부여
            { "ce30e102719a4671b660ffe5bff7c43d", new AbilityInfo("ce30e102719a4671b660ffe5bff7c43d", "CaptiveAudience", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Acrobatic Artistry - 턴 시작 위치로 복귀 (탈출 스킬)
            { "1798e1237504457db15655280481d549", new AbilityInfo("1798e1237504457db15655280481d549", "AcrobaticArtistry", AbilityTiming.TurnEnding, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.8.18: Veil of Blades - wound 소모 + 턴 종료 + 방어 영역 생성
            // 블루프린트: CanTargetPoint=true, Range=1, MinRange=1 (1타일 떨어진 지점에 영역 생성)
            // ★ v3.9.50: HP 임계값 상향 (60 → 70)
            { "8b7bcaa093224422ac66c80ffcf69f6d", new AbilityInfo("8b7bcaa093224422ac66c80ffcf69f6d", "VeilOfBlades", AbilityTiming.TurnEnding, hpThreshold: 70f, flags: AbilityFlags.PointTarget) },

            // ★ v3.8.18: Blade Dance - 주변 모든 적에게 다중 공격 (2 AP, 쿨다운 1)
            // 블루프린트: AbilityCustomBladeDance, clearMPInsteadOfEndingTurn=true, AbilityCasterIsNearOtherUnits
            // 공격 횟수: 2 + AgilityBonus/4 (쌍검 시 2배)
            // ★ v3.8.24: 중복 GUID 제거 - BladeDance_Reaper(203줄)와 동일한 GUID, DangerousAoE 유지
            // { "e955823f54d24088ae1fdefe88d3684d", new AbilityInfo("e955823f54d24088ae1fdefe88d3684d", "BladeDance", AbilityTiming.Normal, flags: AbilityFlags.SelfTargetOnly | AbilityFlags.IsWeaponAttack) },

            // ========================================
            // ★ v3.0.34: Assassin 스킬
            // ========================================

            // Killing Edge - 적 HP 낮을수록 데미지 증가 (Finisher)
            { "c9dba0331212410dabe7dd2e19c52cd3", new AbilityInfo("c9dba0331212410dabe7dd2e19c52cd3", "KillingEdge", AbilityTiming.Finisher, targetHP: 50f, flags: AbilityFlags.EnemyTarget) },

            // Elusive Shadow - 은신 + 회피 버프
            { "c62c629dde5843a99a511997646a95f3", new AbilityInfo("c62c629dde5843a99a511997646a95f3", "ElusiveShadow", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Feinting Attack - 다음 공격 회피/패리 무시
            { "e80e1c231c0e4d658ff9731d91dc2294", new AbilityInfo("e80e1c231c0e4d658ff9731d91dc2294", "FeintingAttack", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Poised to Strike - 적 방어구/편향 감소 디버프
            { "d8dd5aa174fb49a4b493ba266dece9af", new AbilityInfo("d8dd5aa174fb49a4b493ba266dece9af", "PoisedToStrike", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // Death Whisper - 0 AP 공격 + 출혈 (공격으로 분류됨)
            { "33214b7215b442519f4303bcd4a8ab34", new AbilityInfo("33214b7215b442519f4303bcd4a8ab34", "DeathWhisper", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // ★ v3.8.18: Danse Macabre - 직선 이동 + 경로상 적 피해
            // 블루프린트: AbilityCustomDirectMovement, CanTargetPoint=true, DamageAllUnitsInLine=true
            // Range: AgilityBonus/2 + 1 (동적)
            { "af4b536f77d14e12907337ff0efb7f76", new AbilityInfo("af4b536f77d14e12907337ff0efb7f76", "DanseMacabre", AbilityTiming.GapCloser, flags: AbilityFlags.PointTarget) },

            // ========================================
            // ★ v3.0.34: Arch-Militant 스킬
            // ========================================

            // Cautious Approach - 방어적 스탠스 (회피/패리 보너스) ★ v3.40.0: IsCautiousApproach 플래그
            { "4b247404899148edb98585496b072dde", new AbilityInfo("4b247404899148edb98585496b072dde", "CautiousApproach", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly | AbilityFlags.IsCautiousApproach) },

            // Confident Approach - 공격적 스탠스 (회피 관통/크리티컬) ★ v3.40.0: IsConfidentApproach 플래그
            { "142b89c8df7f4b2795c45243fde0a169", new AbilityInfo("142b89c8df7f4b2795c45243fde0a169", "ConfidentApproach", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly | AbilityFlags.IsConfidentApproach) },

            // Devastating Attack - 다음 공격 CC 부여
            { "fe85384efebb4d38b71738594746e413", new AbilityInfo("fe85384efebb4d38b71738594746e413", "DevastatingAttack", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Wildfire - 다음 공격 0 AP
            { "abc65b0bb19641228b32bf007f1aaaa0", new AbilityInfo("abc65b0bb19641228b32bf007f1aaaa0", "Wildfire", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Heroic Sacrifice (Desperate) - 추가 공격 획득, 출혈
            { "f4dfd57e9b204e1e8d7eb2bb61a9ac11", new AbilityInfo("f4dfd57e9b204e1e8d7eb2bb61a9ac11", "HeroicSacrifice_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.SelfTargetOnly) },

            // Steady Superiority (Heroic) - 추가 공격 획득
            { "ee309bc21c4a48b1ab8a825de8e447ff", new AbilityInfo("ee309bc21c4a48b1ab8a825de8e447ff", "SteadySuperiority_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.SelfTargetOnly) },

            // Kick - 0 AP 공격 + 밀어내기
            { "22d6c1b32a6d47f4899a370e28cf16f9", new AbilityInfo("22d6c1b32a6d47f4899a370e28cf16f9", "Kick", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // ========================================
            // ★ v3.0.34: Officer 스킬
            // ========================================

            // Voice of Command - 아군 특성 증가 버프
            { "9c78e44bf8ff44a9afff8370c673c9ad", new AbilityInfo("9c78e44bf8ff44a9afff8370c673c9ad", "VoiceOfCommand", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Air of Authority - 아군 Resolve 증가
            { "32c0e0539f8548b08780089f8006f54a", new AbilityInfo("32c0e0539f8548b08780089f8006f54a", "AirOfAuthority", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Take Aim! - 아군 엄폐 무시, 사거리 2배
            { "3a4d9ccff9cf40bd88fa018e05ec550d", new AbilityInfo("3a4d9ccff9cf40bd88fa018e05ec550d", "TakeAim", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Break Their Ranks! - 아군 근접 데미지 증가
            { "b509a3ee5ab44253b4b859dd5f3dbffb", new AbilityInfo("b509a3ee5ab44253b4b859dd5f3dbffb", "BreakTheirRanks", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Move, Move, Move! - 아군 MP 증가
            // ★ v3.21.4: Normal→PreCombatBuff 수정 (Normal+AllyTarget → IsAttackAbility()=false → 탈락 버그)
            { "cb64551ce0234a85880bd0d8da91637f", new AbilityInfo("cb64551ce0234a85880bd0d8da91637f", "MoveMoveMove", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Get Back in the Fight! - 아군 상태이상 해제
            { "083057fc1a6b47f29ea0409337135030", new AbilityInfo("083057fc1a6b47f29ea0409337135030", "GetBackInTheFight", AbilityTiming.Healing, flags: AbilityFlags.AllyTarget) },

            // Finest Hour (Heroic) - 아군 추가 턴 부여
            { "33c8c9db91694ca6ad3eff26e36dd0af", new AbilityInfo("33c8c9db91694ca6ad3eff26e36dd0af", "FinestHour_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.AllyTarget) },

            // Finest Hour (Desperate) - 아군 추가 턴 부여 (FEL 감소)
            { "3f78bec2aea340a780e47f0a2a8dfb5f", new AbilityInfo("3f78bec2aea340a780e47f0a2a8dfb5f", "FinestHour_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.AllyTarget) },

            // Bring It Down! - 아군 추가 턴 (2 AP)
            { "f6998735d21d42f7b23afe1485735f73", new AbilityInfo("f6998735d21d42f7b23afe1485735f73", "BringItDown", AbilityTiming.PostFirstAction, flags: AbilityFlags.AllyTarget) },

            // ========================================
            // ★ v3.0.34: Grand Strategist 스킬
            // ========================================

            // Combat Tactics 구역 설정 (전방/보조/후방)
            { "7cdf3a1dd3b5477096e008492e738587", new AbilityInfo("7cdf3a1dd3b5477096e008492e738587", "CombatTactics_Frontline", AbilityTiming.PositionalBuff, flags: AbilityFlags.PointTarget) },
            { "bc99e6ba256f45368bc6bc529e59effd", new AbilityInfo("bc99e6ba256f45368bc6bc529e59effd", "CombatTactics_Backline", AbilityTiming.PositionalBuff, flags: AbilityFlags.PointTarget) },
            { "b1e24d15bb6841d89b9873829f7b3ba5", new AbilityInfo("b1e24d15bb6841d89b9873829f7b3ba5", "CombatTactics_Rear", AbilityTiming.PositionalBuff, flags: AbilityFlags.PointTarget) },

            // Stratagem 스킬들 (구역 강화)
            { "7005fbf810a64264893cd18fc0187b39", new AbilityInfo("7005fbf810a64264893cd18fc0187b39", "BlitzStratagem", AbilityTiming.Stratagem, flags: AbilityFlags.PointTarget) },
            { "b6fa6a9130a64255933ca0144f28dd03", new AbilityInfo("b6fa6a9130a64255933ca0144f28dd03", "CombatLocusStratagem", AbilityTiming.Stratagem, flags: AbilityFlags.PointTarget) },
            { "ab86bcee2036424c90dd12c2ad3fab39", new AbilityInfo("ab86bcee2036424c90dd12c2ad3fab39", "KillzoneStratagem", AbilityTiming.Stratagem, flags: AbilityFlags.PointTarget) },
            { "7a5637714948456686eeaafa37f51813", new AbilityInfo("7a5637714948456686eeaafa37f51813", "OverwhelmingStratagem", AbilityTiming.Stratagem, flags: AbilityFlags.PointTarget) },
            { "111f6e8111ae4d30a9d5d6d06027281d", new AbilityInfo("111f6e8111ae4d30a9d5d6d06027281d", "StrongholdStratagem", AbilityTiming.Stratagem, flags: AbilityFlags.PointTarget) },
            { "0e89f6eda1ae4960aeebfed0737289a3", new AbilityInfo("0e89f6eda1ae4960aeebfed0737289a3", "TrenchlineStratagem", AbilityTiming.Stratagem, flags: AbilityFlags.PointTarget) },

            // Take and Hold (Heroic/Desperate)
            { "7684e69f9b404160af35e83ffa349d66", new AbilityInfo("7684e69f9b404160af35e83ffa349d66", "TakeAndHold_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.PointTarget) },
            { "a17db52789a74e85b24600c5081eb2e3", new AbilityInfo("a17db52789a74e85b24600c5081eb2e3", "TakeAndHold_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.PointTarget) },

            // ========================================
            // ★ v3.0.34: Master Tactician 스킬
            // ========================================

            // 열의: 최대 HP 20% 를 잃고, 이후 핵심 강화가 자기 자신에게만 걸린다.
            { "305858b91e6e4d89bff75431fa6030e6", new AbilityInfo("305858b91e6e4d89bff75431fa6030e6", "Fervour", AbilityTiming.ManualOnly, flags: AbilityFlags.SelfTargetOnly) },

            // Inspire - 고무, 아군 버프
            { "b34dd87c65af46c69c35502e3e1cfe93", new AbilityInfo("b34dd87c65af46c69c35502e3e1cfe93", "Inspire", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Linchpin - 핵심축, 아군 버프
            { "ca8040427b6d4a3d859991b62609b318", new AbilityInfo("ca8040427b6d4a3d859991b62609b318", "Linchpin", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Strongpoint - 거점, 아군 버프
            { "70ab234e53764c85a6f3d19de7bb182d", new AbilityInfo("70ab234e53764c85a6f3d19de7bb182d", "Strongpoint", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Desperate - 최후의 일제사격
            { "7a6c78a5bc854a2b95aa9b3cc3e2a094", new AbilityInfo("7a6c78a5bc854a2b95aa9b3cc3e2a094", "FinalSalvo_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Ultimate - 지휘 포화
            { "4d45e7405f2a40e8899c48c0c2634f66", new AbilityInfo("4d45e7405f2a40e8899c48c0c2634f66", "CommandingBarrage_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // ========================================
            // ★ v3.0.34: Executioner 스킬
            // ========================================

            // Carnival of Pain (Heroic) - 고통의 카니발
            { "650c67473864408e95c835e25f640c8d", new AbilityInfo("650c67473864408e95c835e25f640c8d", "CarnivalOfPain_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Carnival of Pain (Desperate) - 고통의 카니발
            { "3bd371f9808649088757dbf8f0f1f577", new AbilityInfo("3bd371f9808649088757dbf8f0f1f577", "CarnivalOfPain_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Debilitating Shot - 무자비한 판결
            { "914b9182e9634dd1a3139c16485d091f", new AbilityInfo("914b9182e9634dd1a3139c16485d091f", "DebilitatingShot", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Vital Strike - 급소 찌르기 (Keystone)
            { "cfdb72a6653c49ffa792fa99abfed128", new AbilityInfo("cfdb72a6653c49ffa792fa99abfed128", "VitalStrike", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Gift of Agony - 고뇌의 선물
            { "401f97698d794e058adf5bee28aa2f1e", new AbilityInfo("401f97698d794e058adf5bee28aa2f1e", "GiftOfAgony", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Terrifying Strike - 공포의 일격
            { "d0c7cc80880242b1ba1ded8192c53ea4", new AbilityInfo("d0c7cc80880242b1ba1ded8192c53ea4", "TerrifyingStrike", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.36.0→v3.40.0: RecklessAbandon/Exsanguination 중복 제거
            // 566b... = RecklessDecision(SelfDamage, line 198)과 동일 GUID
            // 858e... = Bloodletting(SelfDamage, line 197)과 동일 GUID

            // ========================================
            // ★ v3.0.34: Navigator 스킬
            // ========================================

            // Warp Curse Unleashed - 풀려난 워프의 저주
            { "3705e0ad78154ee0bd6436fc15dac784", new AbilityInfo("3705e0ad78154ee0bd6436fc15dac784", "WarpCurseUnleashed", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // Reveal the Light - 빛을 드러내라
            { "8b97251d56204c40904d06c927930572", new AbilityInfo("8b97251d56204c40904d06c927930572", "RevealTheLight", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Mend Reality - 현실 수복 (Veil 감소)
            { "fdce618ea795493cac808e02871b429a", new AbilityInfo("fdce618ea795493cac808e02871b429a", "MendReality", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Held in My Gaze - 내 시선에 갇히다 (CC)
            { "ec639338f11e49b1a75a7b9757a77076", new AbilityInfo("ec639338f11e49b1a75a7b9757a77076", "HeldInMyGaze", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // Zone of Fear - 공포 지대 (CC)
            { "d2a3ffe8100b4e7983ca87b2b76a6cc0", new AbilityInfo("d2a3ffe8100b4e7983ca87b2b76a6cc0", "ZoneOfFear", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // Notch of Purpose - 목표의 홈 (적 강제 이동)
            { "17077e37decf427db1a049ea25bb2b66", new AbilityInfo("17077e37decf427db1a049ea25bb2b66", "NotchOfPurpose", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // Point of Curiosity - 호기심의 장소 (적 강제 이동)
            { "b0d4e6b6b3534497bb21590826c34d13", new AbilityInfo("b0d4e6b6b3534497bb21590826c34d13", "PointOfCuriosity", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // Scourge of the Red Tide - 붉은 조수의 스커지 (범위 지속 피해)
            { "9043cccc4e3a4aef82d86f4c46052dc6", new AbilityInfo("9043cccc4e3a4aef82d86f4c46052dc6", "ScourgeOfTheRedTide", AbilityTiming.Normal, flags: AbilityFlags.PointTarget) },

            // ★ v3.36.0: Spot of Apathy - 무관심 지대 (AoE CC 영역)
            { "8167e54cf7d44b9e8bb34d67bc55ff2a", new AbilityInfo("8167e54cf7d44b9e8bb34d67bc55ff2a", "SpotOfApathy", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // ★ v3.36.0: Waking Nightmare - 살아있는 악몽 (AoE 영구 디버프)
            { "3db1b866b28e4256b359b89f45a6f38a", new AbilityInfo("3db1b866b28e4256b359b89f45a6f38a", "WakingNightmare", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // ★ v3.36.0: Immolate the Soul - 영혼 소각 (Line AoE + DOT)
            { "08767fbd714148ae88d5b1daf1dbc327", new AbilityInfo("08767fbd714148ae88d5b1daf1dbc327", "ImmolateTheSoul", AbilityTiming.Normal, flags: AbilityFlags.PointTarget) },

            // ========================================
            // ★ v3.0.34: Arbitrator 스킬
            // ========================================

            // On the Ground! - 엎드려! (다음 공격 knockdown)
            { "b113924f2ec847e5ae0ccbc76809b704", new AbilityInfo("b113924f2ec847e5ae0ccbc76809b704", "OnTheGround", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Shield of the Lex - 법의 방패 (방어 버프)
            { "d606790f85ec4a02867fcc3c8ef62236", new AbilityInfo("d606790f85ec4a02867fcc3c8ef62236", "ShieldOfTheLex", AbilityTiming.PreCombatBuff, flags: AbilityFlags.EnemyTarget) },

            // Death Sentence (Desperate) - 사형 선고
            { "4e6482c67f0548668107514fd187dadd", new AbilityInfo("4e6482c67f0548668107514fd187dadd", "DeathSentence_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse) },

            // Double Slug - 이중 슬러그 (2연발 공격)
            { "def7164545244af28d52cd38d0502525", new AbilityInfo("def7164545244af28d52cd38d0502525", "DoubleSlug", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // That's an Order! - 명령이다! (적 강제 이동)
            { "b6e6d67ba6cb4fae9bd717b1b05b15fa", new AbilityInfo("b6e6d67ba6cb4fae9bd717b1b05b15fa", "ThatsAnOrder", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // ========================================
            // ★ v3.0.34: Bounty Hunter 스킬
            // ========================================

            // Wild Hunt (Desperate) - 와일드 헌트
            { "ea17b46c1c2b42518605df74849c2e5e", new AbilityInfo("ea17b46c1c2b42518605df74849c2e5e", "WildHunt_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Wild Hunt (Heroic) - 와일드 헌트
            { "39809f7335f542c587678086db6ce338", new AbilityInfo("39809f7335f542c587678086db6ce338", "WildHunt_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Claim the Bounty - 현상금 청구
            { "a78f3ecf5c024fac860fc2beaa63a8f9", new AbilityInfo("a78f3ecf5c024fac860fc2beaa63a8f9", "ClaimTheBounty", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // Piercing Shot - 관통 사격
            { "0d8923eff3f94a5faf71bfe36ca19d70", new AbilityInfo("0d8923eff3f94a5faf71bfe36ca19d70", "PiercingShot", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.36.0: Join the Pack (Raid) - 습격 (자기 버프 — 아군과 협동 공격)
            { "1394e5c9a6a347db841d961a87f375f4", new AbilityInfo("1394e5c9a6a347db841d961a87f375f4", "JoinThePack", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.36.0→v3.40.0: HuntDownThePrey 중복 제거 (line 284에 이미 등록)
            // ★ v3.36.0: Set the Trap (Ensnare the Prey) - 사냥감을 덫에 걸다 (적 CC)
            { "9216a3659b1a4111a35d3eafe05f8921", new AbilityInfo("9216a3659b1a4111a35d3eafe05f8921", "SetTheTrap", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // ★ v3.36.0→v3.40.0: PaveTheTrail 중복 제거 (line 285에 이미 등록)

            // ========================================
            // ★ v3.0.36: Biomancy 스킬
            // ========================================

            // Invigorate - 활력 주입 (아군 회복)
            { "f51d5d8fdc8e49c4828c0180868e0be9", new AbilityInfo("f51d5d8fdc8e49c4828c0180868e0be9", "Invigorate", AbilityTiming.Healing, flags: AbilityFlags.AllyTarget) },

            // Iron Arm - 강철 팔 (자기/아군 버프 - 방어력)
            { "d4d5ca2a8f2d42ad82029a102ca0504a", new AbilityInfo("d4d5ca2a8f2d42ad82029a102ca0504a", "IronArm", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Regeneration - 재생 (아군 버프 - 지속 회복)
            { "1161a6715442449da47157aa60274a42", new AbilityInfo("1161a6715442449da47157aa60274a42", "Regeneration", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Warp Speed - 워프 속도 (아군 버프 - 이동/회피)
            { "b83829b067534eb0aaadab90b4d86452", new AbilityInfo("b83829b067534eb0aaadab90b4d86452", "WarpSpeed", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // ★ v3.8.19: Enfeeble - 허약 (AOE 디버프 - 특성 감소)
            // 블루프린트: CanTargetPoint=true, AbilityTargetsInPattern (범위 공격)
            { "0fd6606266b245d19127ff2bf44e0d52", new AbilityInfo("0fd6606266b245d19127ff2bf44e0d52", "Enfeeble", AbilityTiming.Debuff, flags: AbilityFlags.PointTarget) },

            // Syphon Life - 생명력 흡수 (적 공격 + 회복)
            { "fb5efed90c6442acb6f9c756905072eb", new AbilityInfo("fb5efed90c6442acb6f9c756905072eb", "SyphonLife", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Syphon Life (Desperate) - 생명력 흡수 (필사적인 수단)
            { "65791f6355c04864b890c9e964b9c372", new AbilityInfo("65791f6355c04864b890c9e964b9c372", "SyphonLife_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // ★ v3.36.0→v3.40.0: MetabolicOvercharge 중복 제거 (line 201 HyperMetabolism과 동일 GUID)

            // ========================================
            // ★ v3.0.36: Pyromancy 스킬
            // ========================================

            // Molten Man - 용융 인간 (자기 버프 - 화염 반사)
            { "109578dd4983405a8b1261db279f3ada", new AbilityInfo("109578dd4983405a8b1261db279f3ada", "MoltenMan", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Fire Storm - 화염 폭풍 (범위 공격)
            { "321a9274e3454d69ada142f4ce540b12", new AbilityInfo("321a9274e3454d69ada142f4ce540b12", "FireStorm", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Ignite - 점화 (적 공격 - 화상)
            { "a2cca43669184eaa9f0da981f204e1c9", new AbilityInfo("a2cca43669184eaa9f0da981f204e1c9", "Ignite", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Incinerate - 소각 (적 공격 - 화상)
            { "8e54302d79784976a0fb95308d7f2fef", new AbilityInfo("8e54302d79784976a0fb95308d7f2fef", "Incinerate", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Molten Beam - 용해 광선 (직선 공격)
            { "f31807528a974b86aa0910e46b844e9b", new AbilityInfo("f31807528a974b86aa0910e46b844e9b", "MoltenBeam", AbilityTiming.Normal, flags: AbilityFlags.PointTarget) },

            // Inferno - 인페르노 (무기 사이킥 공격)
            { "8a759cdc2b754309b1fb75397798fbf1", new AbilityInfo("8a759cdc2b754309b1fb75397798fbf1", "Inferno", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // Inferno (Desperate) - 인페르노 (필사적인 수단)
            { "c4ea2ad9fe1e4509916cb5f1787b1530", new AbilityInfo("c4ea2ad9fe1e4509916cb5f1787b1530", "Inferno_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // ★ v3.36.0→v3.40.0: FanTheFlames 중복 제거 (line 269에 이미 등록)
            // ★ v3.36.0→v3.40.0: ShapeFlames 중복 제거 (line 268에 이미 등록)

            // ========================================
            // ★ v3.0.36: Divination 스킬
            // ========================================

            // Forewarning - 조짐 (아군 버프 - 방어)
            { "4a7f14d3eed040fca5d96b51b4d070b1", new AbilityInfo("4a7f14d3eed040fca5d96b51b4d070b1", "Forewarning", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Perfect Timing - 절호의 기회 (자기 버프 - AP 회복)
            { "133771a21537411d989c1954e1fd7b23", new AbilityInfo("133771a21537411d989c1954e1fd7b23", "PerfectTiming", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.8.19: Precognition - 예지 (아군 버프 - 전체 보너스)
            // 블루프린트: CanTargetFriends=true, CanTargetSelf=true (자기+아군 타겟 가능)
            { "8ebd436eedfe4f9fb8b705b043eeaf67", new AbilityInfo("8ebd436eedfe4f9fb8b705b043eeaf67", "Precognition", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Prescience - 선견지명 (아군 버프 - 전체 보너스)
            { "2a8341087cbb458b95bbe882a366642f", new AbilityInfo("2a8341087cbb458b95bbe882a366642f", "Prescience", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Prophetic Intervention - 예언자의 개입 (아군 버프 - 무한 사거리)
            { "03d350e9f0a048e393cb8665934a72ec", new AbilityInfo("03d350e9f0a048e393cb8665934a72ec", "PropheticIntervention", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Foreboding - 불길한 예감 (범위 버프)
            { "f03c1b80631e412490316e47528c211f", new AbilityInfo("f03c1b80631e412490316e47528c211f", "Foreboding", AbilityTiming.PositionalBuff, flags: AbilityFlags.PointTarget) },

            // ========================================
            // ★ v3.0.36: Sanctic 스킬
            // ========================================

            // Hammer of the Emperor - 황제의 망치 (자기 버프 - 근접 강화)
            { "d1c22cdb445543a08b6dbc9867503572", new AbilityInfo("d1c22cdb445543a08b6dbc9867503572", "HammerOfTheEmperor", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Shield of the Emperor - 황제의 방패 (자기 버프 - 방어)
            { "c096aedc367c4cfe8c8ed8507319ebab", new AbilityInfo("c096aedc367c4cfe8c8ed8507319ebab", "ShieldOfTheEmperor", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Sword of Faith - 신념의 검 (자기 버프 - 검 생성)
            { "20d5376f942f454daf37f2b81a81e7b1", new AbilityInfo("20d5376f942f454daf37f2b81a81e7b1", "SwordOfFaith", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Word of the Emperor - 황제의 말씀 (아군 버프)
            { "6285e5ba2a804e3d9df1dd5f7fa819f2", new AbilityInfo("6285e5ba2a804e3d9df1dd5f7fa819f2", "WordOfTheEmperor", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // 각인된 영혼: 최대 HP 25% 를 잃고 다음 사이킥의 워프 위험만 없앤다. 이득을 장담할 수 없어 AI 는 쓰지 않는다.
            { "e85dbed4375f441ea3749c122666ea0e", new AbilityInfo("e85dbed4375f441ea3749c122666ea0e", "InscribedSoul", AbilityTiming.ManualOnly, flags: AbilityFlags.SelfTargetOnly) },

            // Light of the Emperor - 황제 폐하의 빛 (자기 버프 - 정화)
            { "050815b9d2e947acb13b81072f9b7210", new AbilityInfo("050815b9d2e947acb13b81072f9b7210", "LightOfTheEmperor", AbilityTiming.Healing, flags: AbilityFlags.SelfTargetOnly) },

            // Emperor's Wrath - 황제의 분노 (적 공격)
            { "560aa7c658a441df8bb4b2f9f431064b", new AbilityInfo("560aa7c658a441df8bb4b2f9f431064b", "EmperorsWrath", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Emperor's Wrath (Desperate) - 황제의 분노 (필사적인 수단)
            { "7039f3b35fc5487e9b6c64909062ea04", new AbilityInfo("7039f3b35fc5487e9b6c64909062ea04", "EmperorsWrath_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Purge Soul - 영혼 정화 (적 공격)
            { "4b401c668e0d46a7a09dba9d5480cdaa", new AbilityInfo("4b401c668e0d46a7a09dba9d5480cdaa", "PurgeSoul", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Sword of Faith Area Attack - 신념의 검 범위 공격
            { "33ca35c54b144fc984850b48e8946aae", new AbilityInfo("33ca35c54b144fc984850b48e8946aae", "SwordOfFaith_Area", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // ========================================
            // ★ v3.0.36: Telepathy 스킬
            // ========================================

            // Vision of Death - 죽음의 환영 (적 공격)
            { "5a328c19cc214780b878be2183550910", new AbilityInfo("5a328c19cc214780b878be2183550910", "VisionOfDeath", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Vision of Death (Desperate) - 죽음의 환영 (필사적인 수단)
            { "8986fa989c474068b160ab1af21d763c", new AbilityInfo("8986fa989c474068b160ab1af21d763c", "VisionOfDeath_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.EnemyTarget) },

            // Psychic Scream - 사이킥 비명 (범위 공격)
            { "fa305ba4e2aa48f394608d1ccfc6d385", new AbilityInfo("fa305ba4e2aa48f394608d1ccfc6d385", "PsychicScream", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // ★ v3.36.0: Dominate - 지배 (적 강제 이동 CC)
            { "37a95446c4e74c77bf46439923527646", new AbilityInfo("37a95446c4e74c77bf46439923527646", "Dominate", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // ★ v3.36.0: Sensory Deprivation - 감각 박탈 (적 블라인드 CC)
            { "8c86972daac142fea33bb3bc5c84396c", new AbilityInfo("8c86972daac142fea33bb3bc5c84396c", "SensoryDeprivation", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // ========================================
            // ★ v3.0.37: Soldier 스킬
            // ========================================

            // Controlled Shot - 제어 사격 (다음 공격 정확도 증가)
            { "c69d2b34dcb64d91bf12308930079e0c", new AbilityInfo("c69d2b34dcb64d91bf12308930079e0c", "ControlledShot", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Rapid Fire - 속사 (다음 공격 추가 발사)
            { "d42db343de7e4b08a3ea0d7bc36af41f", new AbilityInfo("d42db343de7e4b08a3ea0d7bc36af41f", "RapidFire", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Revel In Slaughter - 학살의 환희 (적 처치 시 활성화)
            { "530b6d2cefef42f180b90c7bdbb99f90", new AbilityInfo("530b6d2cefef42f180b90c7bdbb99f90", "RevelInSlaughter_Soldier", AbilityTiming.RighteousFury, flags: AbilityFlags.SelfTargetOnly) },

            // Soldier Desperate (Marksmanship) - 사격술 연마 (필사적인 수단)
            { "1ac5c22b5f0c47b380b7205696e8409e", new AbilityInfo("1ac5c22b5f0c47b380b7205696e8409e", "Marksmanship_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.SelfTargetOnly) },

            // Soldier Ultimate (Marksmanship) - 사격술 연마 (영웅적 행위)
            { "446277008fe14da194116dc74d804a13", new AbilityInfo("446277008fe14da194116dc74d804a13", "Marksmanship_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.SelfTargetOnly) },

            // Controlled Burst - 제어 점사 (무기 공격)
            { "60c599a47ab74425a6bfeb53828db0b0", new AbilityInfo("60c599a47ab74425a6bfeb53828db0b0", "ControlledBurst", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // ★ v3.36.0: Concentrated Fire (Offhand Shot) - 집중 사격 (자기 버프 — 보조 무기 추가 공격)
            { "81ccaba57178473da52e89e99a42392a", new AbilityInfo("81ccaba57178473da52e89e99a42392a", "ConcentratedFire", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.8.23: Soldier Dash - 질주 (포인트 타겟 이동 스킬, 후퇴 지원)
            // 블루프린트: AiEscapeFromThreat Type="Retreat", IgnoreEnemies=true, DisableAttacksOfOpportunity=true
            // GapCloser(접근) + RetreatCapable(후퇴) 양방향 이동 가능
            { "9b09708aa0c244a6bc4a8e46d69c5884", new AbilityInfo("9b09708aa0c244a6bc4a8e46d69c5884", "SoldierDash", AbilityTiming.GapCloser, flags: AbilityFlags.PointTarget | AbilityFlags.IsRetreatCapable) },

            // ========================================
            // ★ v3.0.37: Vanguard 스킬
            // ========================================

            // ★ v3.8.19: Fight Me (Forced Distraction) - 강제 교란 (아군 보호 도발)
            // 블루프린트: CanTargetFriends=true, Pattern Circle Radius 3 - 아군 주변 적 도발
            { "dac2896f1b4249648300531819f4d31d", new AbilityInfo("dac2896f1b4249648300531819f4d31d", "FightMe", AbilityTiming.Taunt, flags: AbilityFlags.AllyTarget | AbilityFlags.IsTauntAbility) },

            // Follow My Lead - 내 뒤를 따라와 (자기 버프)
            { "6d2666949acd442bac7a4ab914af0b1f", new AbilityInfo("6d2666949acd442bac7a4ab914af0b1f", "FollowMyLead", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Vanguard Desperate (Unyielding Guardian) - 불굴의 수호병 (필사적인 수단)
            { "7ae3192702484df78a4c60498c692972", new AbilityInfo("7ae3192702484df78a4c60498c692972", "UnyieldingGuardian_Desperate", AbilityTiming.DesperateMeasure, flags: AbilityFlags.SingleUse | AbilityFlags.SelfTargetOnly) },

            // Vanguard Ultimate (Unyielding Guardian) - 불굴의 수호병 (영웅적 행위)
            { "a356b5f227ac466798f1970b6b841a67", new AbilityInfo("a356b5f227ac466798f1970b6b841a67", "UnyieldingGuardian_Heroic", AbilityTiming.HeroicAct, flags: AbilityFlags.SingleUse | AbilityFlags.SelfTargetOnly) },

            // Wall of Stone (Rockcrete Wall) - 록크리트 벽 (방어 버프)
            { "1743ffd4b1ea4410846d3dae710e7479", new AbilityInfo("1743ffd4b1ea4410846d3dae710e7479", "WallOfStone", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Follow My Lead Move - 따라붙기! (아군 이동)
            { "a39d7daf9b884978a66ef00675b2766f", new AbilityInfo("a39d7daf9b884978a66ef00675b2766f", "FollowMyLead_Move", AbilityTiming.GapCloser, flags: AbilityFlags.AllyTarget) },

            // ========================================
            // ★ v3.0.37: Fighter 스킬
            // ========================================

            // Slice - 베기 (근접 공격)
            { "f6d693dbff0d44eb9590684241e63ef3", new AbilityInfo("f6d693dbff0d44eb9590684241e63ef3", "Slice", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget | AbilityFlags.IsWeaponAttack) },

            // Reckless Strike - 무모한 일격 (다음 공격 데미지 증가)
            { "ad2a77c5012c4ffd9a19204dcf794266", new AbilityInfo("ad2a77c5012c4ffd9a19204dcf794266", "RecklessStrike", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ========================================
            // ★ v3.0.37: Veteran (Arch-Militant) 추가 스킬
            // ========================================

            // ★ v3.0.95: Reckless Rush - 무모한 돌진 (MP 회복 버프)
            // Personal 타겟, 즉시 MP +(3 + AGI 보너스) 획득, Versatility 스택 +3
            // GapCloser가 아님! 런 앤 건처럼 PostFirstAction으로 처리
            // ★ v3.0.98: MP 회복량은 CombatAPI.GetAbilityMPRecovery()가 Blueprint에서 자동 감지
            { "801926b855d64391b465b6d75796a19a", new AbilityInfo("801926b855d64391b465b6d75796a19a", "RecklessRush", AbilityTiming.PostFirstAction, flags: AbilityFlags.SelfTargetOnly) },

            // Battle Fury - 전투 광란 (자기 버프)
            { "3f268aa2ef7e4e5d9ce59f3684720265", new AbilityInfo("3f268aa2ef7e4e5d9ce59f3684720265", "BattleFury", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Combat Respite - 전투 휴식 (자가 회복)
            { "97169b556af54603aead9ae5c2987886", new AbilityInfo("97169b556af54603aead9ae5c2987886", "CombatRespite", AbilityTiming.Healing, flags: AbilityFlags.SelfTargetOnly) },

            // Distracting Shots - 교란 사격 (적 디버프)
            { "ee90113ce57a49fa91e1e68b32038ecf", new AbilityInfo("ee90113ce57a49fa91e1e68b32038ecf", "DistractingShots", AbilityTiming.PreAttackBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Hit And Run - 히트 앤 런 (첫 행동 후)
            { "62a871b645a043c2ac382e3aacaa1bd1", new AbilityInfo("62a871b645a043c2ac382e3aacaa1bd1", "HitAndRun", AbilityTiming.PostFirstAction, flags: AbilityFlags.SelfTargetOnly) },

            // Veteran Overwatch - 감시 사격 (턴 종료)
            { "4e735a40e44d44d38b2429e3398420f4", new AbilityInfo("4e735a40e44d44d38b2429e3398420f4", "VeteranOverwatch", AbilityTiming.TurnEnding, flags: AbilityFlags.SelfTargetOnly) },

            // Ready Go (Trench Building) - 참호 구축 (턴 종료)
            // ★ v3.5.86: TurnEnding으로 수정 - 사용 시 턴 종료됨
            { "c4c290fbbffe4c308b6c83de1f5b0bc8", new AbilityInfo("c4c290fbbffe4c308b6c83de1f5b0bc8", "TrenchBuilding", AbilityTiming.TurnEnding, flags: AbilityFlags.SelfTargetOnly) },
            { "92683f12e42a4263b117ab12edb321bf", new AbilityInfo("92683f12e42a4263b117ab12edb321bf", "ReadyGo_Soldier", AbilityTiming.TurnEnding, flags: AbilityFlags.SelfTargetOnly) },

            // ========================================
            // ★ v3.0.38: Tech-Priest/Explorator 스킬
            // ========================================

            // Cognitive Optimisation - 인지 최적화 (자기 버프)
            { "b1cf4ee797fd4a468bf5ace36624a185", new AbilityInfo("b1cf4ee797fd4a468bf5ace36624a185", "CognitiveOptimisation", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Mechadendrite Push - 촉수 강타 (근접 공격)
            { "95c75fde7c314366b771bcd0b116feee", new AbilityInfo("95c75fde7c314366b771bcd0b116feee", "MechadendritePush", AbilityTiming.Normal, flags: AbilityFlags.EnemyTarget) },

            // Machine Repair - 수리 프로토콜 (아군 회복)
            { "79102af99dfc48598e6f481da707e815", new AbilityInfo("79102af99dfc48598e6f481da707e815", "MachineRepair", AbilityTiming.Healing, flags: AbilityFlags.AllyTarget) },

            // Mechadendrite Medicae - 메디카 기계 촉수 (아군/자기 회복)
            { "3a3b073676b24e7ead880363fef1bbaf", new AbilityInfo("3a3b073676b24e7ead880363fef1bbaf", "MechadendriteMedicae", AbilityTiming.Healing, flags: AbilityFlags.AllyTarget) },

            // Humility Protocol - 겸손 프로토콜 (디버프 해제)
            { "8d222d9e5e99413ba82137f943130d11", new AbilityInfo("8d222d9e5e99413ba82137f943130d11", "HumilityProtocol", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Machine Spirit Absolute - 절대적인 기계령 (자기 버프)
            { "dcf8b79fbea545df84696f07d5b8d354", new AbilityInfo("dcf8b79fbea545df84696f07d5b8d354", "MachineSpiritAbsolute", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // Machine Spirit Communion - 기계령 교감 (적 디버프)
            { "95cdd5f42ef5480d9fadd9e0acee641b", new AbilityInfo("95cdd5f42ef5480d9fadd9e0acee641b", "MachineSpiritCommunion", AbilityTiming.Debuff, flags: AbilityFlags.EnemyTarget) },

            // ========================================
            // ★ v3.0.38: Servoskull 펫 명령 스킬 (Overseer)
            // ========================================

            // ★ v3.0.43: All Cornered (Comprehensive Analysis) - 자기 타겟 버프 (Debuff → PreCombatBuff)
            // 서보스컬에 적용되는 분석 버프, 적에게 사용하는 디버프가 아님
            { "bbb1398ebbbe41c6b6224e1057dcde46", new AbilityInfo("bbb1398ebbbe41c6b6224e1057dcde46", "AllCornered", AbilityTiming.PreCombatBuff, flags: AbilityFlags.SelfTargetOnly) },

            // ★ v3.36.0→v3.40.0: InsanitySignal 중복 제거 (line 124 Taunt_Servoskull과 동일 GUID)

            // ========================================
            // ★ v3.21.4: 분류 감사 — 미등록 능력 추가
            // ========================================

            // At All Costs! - 모든 대가를 치르고! (Commissar)
            // 아군을 권총으로 쏨 → 아군 버프 (생존 시) / 전체 아군 버프 (사망 시)
            // AutoDetect: weapon+ally → 공격으로 오분류 위험 → PreCombatBuff로 명시 등록
            { "cce96eda109f4431941cb5c240040657", new AbilityInfo("cce96eda109f4431941cb5c240040657", "AtAllCosts", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget | AbilityFlags.SingleUse) },

            // Show the Path - 길을 보여주라 (Navigator)
            // 아군에게 Charge 한정 추가 턴 부여 (FinestHour 유사)
            { "c5f67e2e411d441292360a24e64c609d", new AbilityInfo("c5f67e2e411d441292360a24e64c609d", "ShowThePath", AbilityTiming.PreCombatBuff, flags: AbilityFlags.AllyTarget) },

            // Vigil Beyond Time - 시간 너머의 감시 (Navigator)
            // 1차: 대상 마킹, 2차: 마킹 위치로 텔레포트+HP 복원 (2단계 상태 머신)
            // AI가 2단계를 일관되게 사용하기 어려움 — Marker로 등록하여 1차 사용은 안전하게 허용
            { "033f85024e87491e9aad22b1b4d25c44", new AbilityInfo("033f85024e87491e9aad22b1b4d25c44", "VigilBeyondTime", AbilityTiming.Marker, flags: AbilityFlags.EnemyTarget) },

            // 강화: 사역마에게 돌진한다 (독수리면 MP 회복). 제자리 강화가 아니다.
            { "f9bdfe87ada64747aa0165adb7d48cef", new AbilityInfo("f9bdfe87ada64747aa0165adb7d48cef", "Consolidation", AbilityTiming.FamiliarOnly, flags: AbilityFlags.SelfTargetOnly) },
            // ========================================
            // 원본 사실만으로는 정해지지 않는 예외
            // ========================================

            // 전투 판정과 무관한 능력치 공유
            { "c0ac39cbdf4f458a95cf8c361bdaebd8", new AbilityInfo("c0ac39cbdf4f458a95cf8c361bdaebd8", "MindBond", AbilityTiming.ManualOnly) },
            // 모멘텀을 전부 잃는 조건부 회복
            { "765e8f0c49254e9ab8ed22dc5c6db01e", new AbilityInfo("765e8f0c49254e9ab8ed22dc5c6db01e", "ChangingVial", AbilityTiming.ManualOnly) },
            // 1 AP 를 내고 최대 HP 25% 로 1 AP 를 돌려받는다
            { "2f680a6d85ef4ed9b48aa71532d3c9f8", new AbilityInfo("2f680a6d85ef4ed9b48aa71532d3c9f8", "CrimsonFury", AbilityTiming.ManualOnly) },
            // 다른 능력을 쓰지 않은 턴에만 쓸 수 있고 인접 아군이 있어야 한다 (전투당 1회)
            { "70aa7cc7e1114148b689167f2163580e", new AbilityInfo("70aa7cc7e1114148b689167f2163580e", "MissionaryOath", AbilityTiming.ManualOnly) },
            // 본인 최대 HP 20% 를 아군의 임시 HP 로 바꾼다
            { "dfcbb4500b774db0aa9a17161cfe0fd1", new AbilityInfo("dfcbb4500b774db0aa9a17161cfe0fd1", "DarkPact", AbilityTiming.ManualOnly) },
            // 아군의 능력치를 전투 내내 깎아 자기 자원을 얻는다
            { "de5efb5d30254f5d90a121f284c17a7d", new AbilityInfo("de5efb5d30254f5d90a121f284c17a7d", "PilferEssence", AbilityTiming.ManualOnly) },
            // 기적술사 후광의 속성을 바꾸거나 고정한다. 어느 속성이 나은지는 장비와 특성에 달렸으므로 플레이어가 정한 대로 둔다
            { "3be049992fac40748be5f5874e3baf09", new AbilityInfo("3be049992fac40748be5f5874e3baf09", "InnerTurmoil", AbilityTiming.ManualOnly) },
            { "d1ba8d650ed7492aa5e94dfa8a5f53f9", new AbilityInfo("d1ba8d650ed7492aa5e94dfa8a5f53f9", "InnerStability", AbilityTiming.ManualOnly) },
            { "ae714c344cfc4b8bbeb9d1b5c498d10b", new AbilityInfo("ae714c344cfc4b8bbeb9d1b5c498d10b", "InnerForesight", AbilityTiming.ManualOnly) },
            { "2232e9f2b49943efbc8037c1578ed2ea", new AbilityInfo("2232e9f2b49943efbc8037c1578ed2ea", "InnerFury", AbilityTiming.ManualOnly) },
            { "a0828a620fcb4ed3977d77e7f2fc77c4", new AbilityInfo("a0828a620fcb4ed3977d77e7f2fc77c4", "InnerFervour", AbilityTiming.ManualOnly) },
            // 과부하는 대부분 손해가 전투 끝까지 남아 고르지 않는다(AbilityTimingResolver). 아래 둘은 이득이 더 크다.
            // Eogunn: 최대 HP 10% 로 잠재 에너지를 얻는다
            { "43b9835a66b34ecb9741aac1f13fc96c", new AbilityInfo("43b9835a66b34ecb9741aac1f13fc96c", "AirPurificationOverdrive", AbilityTiming.PreAttackBuff, hpThreshold: 60f, flags: AbilityFlags.SelfTargetOnly) },
            // 네 칸 안의 적마다 뛰어들어 근접 무기로 벤다. 과부하하지 않은 같은 능력처럼 쓴 사람이 전투 끝까지 피를 흘린다
            { "99f16b2cc114486ebf0034900dd638a0", new AbilityInfo("99f16b2cc114486ebf0034900dd638a0", "WarpSlashOverdrive", AbilityTiming.DangerousAoE, hpThreshold: 60f) },
            // 성공하면 턴이 끝난다
            { "088db872df394b1aaa71781354c48a5b", new AbilityInfo("088db872df394b1aaa71781354c48a5b", "CoerciveOath", AbilityTiming.TurnEnding, flags: AbilityFlags.EnemyTarget) },
            // 까마귀 중계 범위의 적에게 워프 위험을 옮긴다 (까마귀 위치에 달림)
            { "0818714dfe324d8bbfbd6a6f3ac0b2f6", new AbilityInfo("0818714dfe324d8bbfbd6a6f3ac0b2f6", "WitchsBurden", AbilityTiming.FamiliarOnly) },
        };

        #endregion

        #region Core Methods

        /// <summary>
        /// 능력의 GUID 추출
        /// </summary>
        public static string GetGuid(AbilityData ability)
        {
            try
            {
                return ability?.Blueprint?.AssetGuid?.ToString();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// GUID로 능력 정보 조회
        /// </summary>
        public static AbilityInfo GetInfo(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            return Database.TryGetValue(guid, out var info) ? info : null;
        }

        /// <summary>
        /// 능력 데이터로 정보 조회
        /// </summary>
        public static AbilityInfo GetInfo(AbilityData ability)
        {
            string guid = GetGuid(ability);
            return GetInfo(guid);
        }

        /// <summary>
        /// 등록된 모든 AbilityInfo 항목 enumeration.
        /// AbilityEffectCache 빌드용.
        /// </summary>
        public static System.Collections.Generic.IEnumerable<AbilityInfo> GetAllInfos()
        {
            return Database.Values;
        }

        /// <summary>능력의 타이밍. 표에 있는 예외가 먼저이고, 나머지는 원본 사실로 정한다.</summary>
        public static AbilityTiming GetTiming(AbilityData ability)
        {
            var info = GetInfo(ability);
            return info != null ? info.Timing : ResolveTiming(ability?.Blueprint);
        }

        private static readonly Dictionary<BlueprintAbility, AbilityTiming> _resolvedTimings = new Dictionary<BlueprintAbility, AbilityTiming>();

        private static AbilityTiming ResolveTiming(BlueprintAbility bp)
        {
            if (bp == null) return AbilityTiming.Normal;
            if (_resolvedTimings.TryGetValue(bp, out var timing)) return timing;

            try
            {
                timing = AbilityTimingResolver.Resolve(bp);
                Log.Persistence.Debug($"[AbilityDB] {bp.name} ({bp.AssetGuid}): {AbilityFacts.Of(bp).All} → {timing}");
            }
            catch (Exception ex)
            {
                Log.Persistence.Error(ex, $"[AbilityDB] cannot classify {bp.name}");
                timing = AbilityTiming.ManualOnly;
            }

            _resolvedTimings[bp] = timing;
            return timing;
        }

        #endregion

        #region Category Check Methods

        /// <summary>
        /// ★ v3.6.6: Run and Gun 능력 여부 확인
        /// 조건: PostFirstAction + HPThreshold=0 + 실제 MP 회복이 있어야 함
        /// 전선 돌파(BreakThrough) 같은 보너스 공격 부여 스킬은 MP 회복이 없으므로 제외
        /// </summary>
        public static bool IsRunAndGun(AbilityData ability)
        {
            var info = GetInfo(ability);
            if (info == null) return false;

            // 기본 조건: PostFirstAction + HPThreshold=0
            if (info.Timing != AbilityTiming.PostFirstAction) return false;
            if (info.HPThreshold != 0f) return false;

            // ★ v3.6.6: 실제 MP 회복 여부 확인
            // CombatAPI.GetAbilityMPRecovery()가 Blueprint에서 MP 회복량 분석
            // 전선 돌파 같은 스킬은 MP 회복이 없으므로 false 반환
            // AP 까지 되돌려 주는 대담한 돌파는 이동용 회복이 아니라 별도의 행동 뒤 능력으로 평가한다.
            if (AbilityFacts.Of(ability).Has(AbilityFact.SelfAP)) return false;
            float mpRecovery = CombatAPI.GetAbilityMPRecovery(ability);
            return mpRecovery > 0;
        }

        public static bool IsPostFirstAction(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.PostFirstAction;
        }

        public static bool IsReload(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.Reload;
        }

        public static bool IsTaunt(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.Taunt;
        }

        /// <summary>강화 → 그 강화가 듣는 단 하나의 공격.</summary>
        private static readonly Dictionary<string, string> SingleAbilityBoosts = new Dictionary<string, string>
        {
            { "9fd4fbefb64d41e194245fd940cc13d9", "e68ac4d106ab4202bcc9f518cbb3b4f2" }, // 집중 투척 → 열성의 투척
        };

        /// <summary>이 강화가 특정 공격에만 들으면 그 공격의 GUID, 아니면 null.</summary>
        public static string GetBoostedAbility(AbilityData ability)
        {
            string guid = ability?.Blueprint?.AssetGuid?.ToString();
            return guid != null && SingleAbilityBoosts.TryGetValue(guid, out var boosted) ? boosted : null;
        }

        /// <summary>지속 피해에 걸린 적에게만 효과가 있는가.</summary>
        public static bool RequiresDot(AbilityData ability)
        {
            var info = GetInfo(ability);
            return info != null && (info.Flags & AbilityFlags.RequiresDot) != 0;
        }

        public static bool IsFinisher(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.Finisher;
        }

        public static bool IsHeroicAct(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.HeroicAct;
        }

        /// <summary>모멘텀으로 쓰는 궁극기인가 (영웅적 행위 또는 필사적 수단).</summary>
        public static bool IsMomentumUltimate(AbilityData ability)
        {
            var timing = GetTiming(ability);
            return timing == AbilityTiming.HeroicAct || timing == AbilityTiming.DesperateMeasure;
        }

        public static bool IsHealing(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.Healing;
        }

        public static bool IsDangerousAoE(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.DangerousAoE;
        }

        public static bool IsDebuff(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.Debuff;
        }

        public static bool IsGapCloser(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.GapCloser;
        }

        // ─── ★ v3.28.0: 아키타입 전술용 GUID 헬퍼 ─────────────────────────
        private const string BRING_IT_DOWN_GUID = "f6998735d21d42f7b23afe1485735f73";
        private const string EXPOSE_WEAKNESS_GUID = "197b8a8a12b0442db7ffee1067cf3d97";

        /// <summary>BringItDown 능력인지 확인 (Officer 아키타입 전술용)</summary>
        public static bool IsBringItDown(AbilityData ability)
            => ability?.Blueprint?.AssetGuid?.ToString() == BRING_IT_DOWN_GUID;

        /// <summary>ExposeWeakness 능력인지 확인 (Operative 아키타입 전술용)</summary>
        public static bool IsExposeWeakness(AbilityData ability)
            => ability?.Blueprint?.AssetGuid?.ToString() == EXPOSE_WEAKNESS_GUID;

        /// <summary>
        /// ★ v3.8.23: 후퇴용 이동 스킬인지 확인 (SoldierDash 등)
        /// 블루프린트에 AiEscapeFromThreat Type="Retreat" 컴포넌트가 있는 능력
        /// - IgnoreEnemies: 적 무시하고 이동
        /// - DisableAttacksOfOpportunity: 기회공격 무시
        /// </summary>
        public static bool IsRetreatCapable(AbilityData ability)
        {
            if (ability == null) return false;

            var info = GetInfo(ability);
            if (info != null && (info.Flags & AbilityFlags.IsRetreatCapable) != 0)
                return true;

            return false;
        }

        public static bool IsTurnEnding(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.TurnEnding;
        }

        /// <summary>아군에게 추가 턴을 주는 능력인가. 이미 행동한 유닛에게 쓰면 낭비라 대상 선별에 쓴다.</summary>
        public static bool IsTurnGrantAbility(AbilityData ability) => AbilityFacts.Of(ability).Has(AbilityFact.AllyTurn);

        /// <summary>이동력만 주고 AP 는 주지 않는 추가 턴 부여인가 (LeaderMove_Ability: GrantedAP=0).</summary>
        public static bool IsMoveOnlyTurnGrant(AbilityData ability) => GetGuid(ability) == "cb64551ce0234a85880bd0d8da91637f";

        /// <summary>
        /// ★ v3.7.65: 방어 태세 능력인지 확인 (StalwartDefense, DefensiveStance, Bulwark, Overwatch 등)
        /// 키워드 매칭 제거 → GUID 데이터베이스 플래그 기반 확인
        /// </summary>
        public static bool IsDefensiveStance(AbilityData ability)
        {
            if (ability == null) return false;

            // 1. 데이터베이스 플래그 확인 (GUID 기반 - 정확함)
            var info = GetInfo(ability);
            if (info != null && (info.Flags & AbilityFlags.IsDefensiveStance) != 0)
                return true;

            // 2. TurnEnding 타이밍 + 방어 컴포넌트 조합으로 확인 (폴백)
            if (GetTiming(ability) == AbilityTiming.TurnEnding)
            {
                // 방어 관련 버프를 부여하는 컴포넌트 체크
                var bp = ability.Blueprint;
                if (bp != null)
                {
                    try
                    {
                        // AC/Dodge 보너스를 주는 능력은 방어 태세
                        // ★ v3.8.62: BlueprintCache 캐시 사용
                        var contextActions = BlueprintCache.GetCachedRunAction(bp);
                        if (contextActions?.Actions?.Actions != null)
                        {
                            foreach (var action in contextActions.Actions.Actions)
                            {
                                if (action is ContextActionApplyBuff applyBuff)
                                {
                                    // 버프가 방어 관련인지 컴포넌트로 체크
                                    return true;  // TurnEnding + 버프 적용 = 방어 스탠스로 간주
                                }
                            }
                        }
                    }
                    // intentional: IsDefensiveStance 폴백 경로, BlueprintCache.GetCachedRunAction 의 transient null 흡수
                    catch (Exception ex) { Log.Persistence.Debug($"[AbilityDB] {ex.Message}"); }
                }
            }

            return false;
        }

        /// <summary>
        /// ★ v3.40.0: 신중한 접근(Cautious Approach) 스탠스인지 확인
        /// </summary>
        public static bool IsCautiousApproach(AbilityData ability)
        {
            if (ability == null) return false;
            var info = GetInfo(ability);
            return info != null && (info.Flags & AbilityFlags.IsCautiousApproach) != 0;
        }

        /// <summary>
        /// ★ v3.40.0: 적극적 접근(Confident Approach) 스탠스인지 확인
        /// </summary>
        public static bool IsConfidentApproach(AbilityData ability)
        {
            if (ability == null) return false;
            var info = GetInfo(ability);
            return info != null && (info.Flags & AbilityFlags.IsConfidentApproach) != 0;
        }

        #region Buff Effect Classification (★ v3.9.20)

        // ★ v3.9.20: 버프 효과 분류 캐시 (GUID별, 세션 단위)
        // BlueprintAbility → ContextActionApplyBuff → BlueprintBuff → StatBonus 추적 결과
        private static readonly Dictionary<string, (bool isDefensive, bool isOffensive)> _buffEffectCache
            = new Dictionary<string, (bool, bool)>();

        /// <summary>
        /// ★ v3.9.20: 버프가 방어 효과를 가지는지 확인
        /// BlueprintAbility → ContextActionApplyBuff → BlueprintBuff → 스탯 보너스 추적
        /// Toughness, Evasion, DamageDeflection, TempHP 등 → 방어 버프
        /// </summary>
        public static bool IsDefensiveBuff(AbilityData ability)
        {
            if (ability == null) return false;

            // 1. GUID 데이터베이스 플래그 확인
            var info = GetInfo(ability);
            if (info != null)
            {
                if ((info.Flags & AbilityFlags.IsDefensiveBuff) != 0) return true;
                if ((info.Flags & AbilityFlags.IsDefensiveStance) != 0) return true;
                if ((info.Flags & AbilityFlags.IsOffensiveBuff) != 0) return false;  // 명시적 공격 버프
            }

            // 2. 블루프린트 컴포넌트 자동 분석
            var (isDef, _) = AnalyzeBuffEffect(ability);
            return isDef;
        }

        /// <summary>
        /// ★ v3.9.20: 버프가 공격 효과를 가지는지 확인
        /// BS, WS, Strength, Perception, AP 보너스 등 → 공격 버프
        /// </summary>
        public static bool IsOffensiveBuff(AbilityData ability)
        {
            if (ability == null) return false;

            // 1. GUID 데이터베이스 플래그 확인
            var info = GetInfo(ability);
            if (info != null)
            {
                if ((info.Flags & AbilityFlags.IsOffensiveBuff) != 0) return true;
                if ((info.Flags & AbilityFlags.IsDefensiveBuff) != 0) return false;  // 명시적 방어 버프
                if ((info.Flags & AbilityFlags.IsDefensiveStance) != 0) return false;
            }

            // 2. 블루프린트 컴포넌트 자동 분석
            var (_, isOff) = AnalyzeBuffEffect(ability);
            return isOff;
        }

        /// <summary>
        /// ★ v3.9.20: 블루프린트 컴포넌트 체인을 추적하여 버프 효과 분류
        /// BlueprintAbility → AbilityEffectRunAction → ContextActionApplyBuff
        ///   → BlueprintBuff → AddGenericStatBonus/AddContextStatBonus/TemporaryHitPoints
        /// 결과는 GUID별 캐시 (블루프린트 불변)
        /// </summary>
        private static (bool isDefensive, bool isOffensive) AnalyzeBuffEffect(AbilityData ability)
        {
            try
            {
                var bp = ability?.Blueprint;
                if (bp == null) return (false, false);

                string guid = bp.AssetGuid?.ToString();
                if (!string.IsNullOrEmpty(guid) && _buffEffectCache.TryGetValue(guid, out var cached))
                    return cached;

                bool foundDefensive = false;
                bool foundOffensive = false;

                var runAction = BlueprintCache.GetCachedRunAction(bp);
                if (runAction?.Actions?.Actions == null)
                {
                    var result0 = (false, false);
                    if (!string.IsNullOrEmpty(guid)) _buffEffectCache[guid] = result0;
                    return result0;
                }

                foreach (var action in runAction.Actions.Actions)
                {
                    if (!(action is ContextActionApplyBuff applyBuff)) continue;
                    var buffBp = applyBuff.Buff;
                    if (buffBp?.ComponentsArray == null) continue;

                    foreach (var component in buffBp.ComponentsArray)
                    {
                        if (component is AddGenericStatBonus statBonus)
                        {
                            if (IsDefensiveStat(statBonus.Stat)) foundDefensive = true;
                            else if (IsOffensiveStat(statBonus.Stat)) foundOffensive = true;
                        }
                        else if (component is AddContextStatBonus ctxBonus)
                        {
                            if (IsDefensiveStat(ctxBonus.Stat)) foundDefensive = true;
                            else if (IsOffensiveStat(ctxBonus.Stat)) foundOffensive = true;
                        }
                        else if (component is TemporaryHitPoints)
                        {
                            foundDefensive = true;
                        }
                    }
                }

                var result = (foundDefensive, foundOffensive);
                if (!string.IsNullOrEmpty(guid))
                {
                    _buffEffectCache[guid] = result;
                    if (Main.IsDebugEnabled)
                    {
                        string classification = foundDefensive && foundOffensive ? "Mixed"
                            : foundDefensive ? "Defensive"
                            : foundOffensive ? "Offensive"
                            : "NoStatBonus";
                        Log.Persistence.Debug($"[AbilityDB] BuffEffect: {ability.Name} → {classification}");
                    }
                }
                return result;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Persistence.Error(ex, $"[AbilityDB] AnalyzeBuffEffect error");
                return (false, false);
            }
        }

        /// <summary>★ v3.9.20: 방어 스탯 (Toughness, Evasion, Saves, TempHP 등)</summary>
        private static bool IsDefensiveStat(StatType stat)
        {
            switch (stat)
            {
                case StatType.WarhammerToughness:
                case StatType.WarhammerWillpower:
                case StatType.WarhammerAgility:      // Dodge/회피
                case StatType.DamageDeflection:
                case StatType.DamageAbsorption:
                case StatType.Evasion:
                case StatType.SaveFortitude:
                case StatType.SaveWill:
                case StatType.SaveReflex:
                case StatType.HitPoints:
                case StatType.TemporaryHitPoints:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>★ v3.9.20: 공격 스탯 (BS, WS, Strength, Perception, AP)</summary>
        private static bool IsOffensiveStat(StatType stat)
        {
            switch (stat)
            {
                case StatType.WarhammerBallisticSkill:
                case StatType.WarhammerWeaponSkill:
                case StatType.WarhammerStrength:
                case StatType.WarhammerPerception:
                case StatType.WarhammerInitialAPBlue:
                case StatType.WarhammerInitialAPYellow:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>★ v3.9.20: 버프 효과 캐시 클리어 (전투 종료 시)</summary>
        public static void ClearBuffEffectCache()
        {
            _buffEffectCache.Clear();
            if (Main.IsDebugEnabled) Log.Persistence.Debug("[AbilityDB] Buff effect cache cleared");
        }

        #endregion

        /// <summary>
        /// ★ v3.5.22: SpringAttack 능력인지 확인 (Acrobatic Artistry)
        /// CustomSpringAttackQueue 컴포넌트를 가진 능력
        /// - 갭클로저 사용 후 시작 위치로 복귀하는 능력
        /// </summary>
        public static bool IsSpringAttackAbility(AbilityData ability)
        {
            if (ability == null) return false;

            try
            {
                // GUID로 직접 확인 (Acrobatic Artistry)
                string guid = ability?.Blueprint?.AssetGuid?.ToString() ?? "";
                if (guid == "1798e1237504457db15655280481d549")  // AcrobaticArtistry
                    return true;

                // 컴포넌트 기반 확인
                var component = ability.Blueprint?.GetComponent<Kingmaker.UnitLogic.Abilities.Components.CustomSpringAttackQueue>();
                return component != null;
            }
            catch { return false; }
        }

        /// ★ v3.8.61: String 폴백 제거 — GUID 전용 (RevelInSlaughter_Soldier 등록 확인됨)
        public static bool IsRighteousFury(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.RighteousFury;
        }

        public static bool IsDOTIntensify(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.DOTIntensify;
        }

        public static bool IsChainEffect(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.ChainEffect;
        }

        /// <summary>
        /// ★ v3.0.28: 마킹 스킬 여부 (데미지 없이 적을 표시만 함)
        /// Hunt Down the Prey, Hot on the Trail 등
        /// </summary>
        public static bool IsMarker(AbilityData ability)
        {
            return GetTiming(ability) == AbilityTiming.Marker;
        }

        /// ★ v3.8.61: String 폴백 제거 — GUID HashSet 전용
        private static readonly HashSet<string> MedikitGUIDs = new HashSet<string>
        {
            "083d5280759b4ed3a2d0b61254653273", // Medikit
            "b6e3c9398ea94c75afdbf61633ce2f85", // Medikit_BattleMedic
            "dd2e9a6170b448d4b2ec5a7fe0321e65", // CombatStimMedikit
            "ededbc48a7f24738a0fdb708fc48bb4c", // MedicMedikit
            "1359b77cf6714555895e2d3577f6f9b9", // GladiatorHealKit
            "48ac9afb9b6d4caf8d488ea85d3d60ac", // SkinPatch
            "2e9a23383b574408b4acdf6b62f6ed9b", // LabourerMedikit
            "2081944e0fd8481e84c30ec03cfdc04e", // ProperCare
            "d722bfac662c40f9b2a47dc6ea70d00a", // LargeMedikit
            "0a88bfaa16ff41ea847ea14f58b384da", // TraumaCare
        };

        public static bool IsMedikit(AbilityData ability)
        {
            string guid = GetGuid(ability);
            return !string.IsNullOrEmpty(guid) && MedikitGUIDs.Contains(guid);
        }

        public static float GetHPThreshold(AbilityData ability)
        {
            return GetInfo(ability)?.HPThreshold ?? 0f;
        }

        public static float GetTargetHPThreshold(AbilityData ability)
        {
            return GetInfo(ability)?.TargetHPThreshold ?? 30f;
        }

        public static bool IsSingleUse(AbilityData ability)
        {
            return GetInfo(ability)?.IsSingleUse ?? false;
        }

        /// <summary>
        /// ★ v3.0.44: AoE 능력 여부
        /// </summary>
        public static bool IsAoE(AbilityData ability)
        {
            var info = GetInfo(ability);
            if (info != null && (info.Flags & AbilityFlags.IsAoE) != 0)
                return true;

            // DangerousAoE 타이밍도 AoE
            if (GetTiming(ability) == AbilityTiming.DangerousAoE)
                return true;

            // Blueprint 체크
            try
            {
                var blueprint = ability?.Blueprint;
                if (blueprint == null) return false;

                // AoE 관련 컴포넌트 확인
                float radius = blueprint.AoERadius;
                if (radius > 0) return true;
            }
            // intentional: IsAoE 는 능력 분류 핫 경로, Blueprint.AoERadius 의 transient null 흡수
            catch (Exception ex) { Log.Persistence.Debug($"[AbilityDB] {ex.Message}"); }

            return false;
        }

        /// <summary>
        /// ★ v3.5.74: 사이킥 능력 여부 (게임 API만 사용 - 문자열 폴백 제거)
        /// </summary>
        public static bool IsPsychic(AbilityData ability)
        {
            // 1. 데이터베이스 체크 (가장 정확)
            var info = GetInfo(ability);
            if (info != null && (info.Flags & AbilityFlags.IsPsychic) != 0)
                return true;

            // 2. 게임 네이티브 API (AbilityParamsSource.PsychicPower)
            try
            {
                if (ability?.Blueprint?.AbilityParamsSource == WarhammerAbilityParamsSource.PsychicPower)
                    return true;
            }
            // intentional: IsPsychic 능력 분류 핫 경로, Blueprint.AbilityParamsSource 접근 transient null 흡수
            catch (Exception ex) { Log.Persistence.Debug($"[AbilityDB] {ex.Message}"); }

            // ★ v3.5.74: 문자열 기반 폴백 제거 - 게임 API만 신뢰
            return false;
        }

        /// <summary>
        /// ★ v3.5.73: Burst 공격인지 확인 (게임 API 직접 호출)
        /// 속사(RapidFire) 버프는 Burst 공격에만 효과가 있음
        /// </summary>
        public static bool IsBurstAttack(AbilityData ability)
            => GameInterface.CombatAPI.IsBurstAttack(ability);

        /// <summary>
        /// ★ v3.5.73: 버프가 특정 공격 카테고리를 요구하는지 확인
        /// 예: 속사(RapidFire)는 Burst 공격 필요
        /// </summary>
        public static bool BuffRequiresAttackCategory(
            AbilityData buff,
            out AttackCategory requiredCategory)
        {
            requiredCategory = AttackCategory.Normal;

            var info = GetInfo(buff);
            if (info == null) return false;

            // RequiresBurstAttack 플래그
            if ((info.Flags & AbilityFlags.RequiresBurstAttack) != 0)
            {
                requiredCategory = AttackCategory.Burst;
                return true;
            }

            // 향후 확장: RequiresScatter, RequiresAoE 등
            return false;
        }

        /// <summary>
        /// ★ v3.5.73: 특정 카테고리 공격으로 적 타격 가능 여부
        /// </summary>
        public static bool CanHitWithCategory(
            Situation situation,
            AttackCategory category,
            out AbilityData attack,
            out BaseUnitEntity target)
        {
            attack = null;
            target = null;

            if (situation?.AvailableAttacks == null) return false;

            foreach (var a in situation.AvailableAttacks)
            {
                if (GameInterface.CombatAPI.GetAttackCategory(a) != category) continue;

                foreach (var enemy in situation.Enemies)
                {
                    if (enemy == null || !enemy.IsConscious) continue;
                    if (GameInterface.CombatAPI.CanUseAbilityOn(a, new TargetWrapper(enemy), out _))
                    {
                        attack = a;
                        target = enemy;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// ★ v3.0.98: MP 회복 능력 여부 - CombatAPI에서 Blueprint 직접 검사
        /// GUID 하드코딩 대신 게임 데이터에서 직접 읽어옴
        /// </summary>
        public static bool IsMPRecovery(AbilityData ability)
        {
            return GameInterface.CombatAPI.GetAbilityMPRecovery(ability) > 0;
        }

        /// <summary>
        /// ★ v3.0.98: MP 회복량 - CombatAPI에서 Blueprint 직접 검사
        /// </summary>
        public static float GetExpectedMPRecovery(AbilityData ability)
        {
            return GameInterface.CombatAPI.GetAbilityMPRecovery(ability);
        }

        /// <summary>
        /// ★ v3.0.98: AP 회복 능력 여부
        /// </summary>
        public static bool IsAPRecovery(AbilityData ability)
        {
            return GameInterface.CombatAPI.GetAbilityAPRecovery(ability) > 0;
        }

        /// <summary>
        /// ★ v3.0.98: AP 회복량
        /// </summary>
        public static float GetExpectedAPRecovery(AbilityData ability)
        {
            return GameInterface.CombatAPI.GetAbilityAPRecovery(ability);
        }

        #endregion

        #region Registration

        public static void RegisterAbility(AbilityInfo info)
        {
            if (string.IsNullOrEmpty(info?.Guid)) return;
            Database[info.Guid] = info;
            Log.Persistence.Debug($"[AbilityDB] Registered: {info.Name} ({info.Guid}) -> {info.Timing}");
        }

        public static int Count => Database.Count;

        #endregion
    }
}
