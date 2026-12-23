using System;
using System.Collections.Generic;
using Kingmaker;                                                  // Game.Instance
using Kingmaker.AI;                                               // AiBrainHelper.IsThreatningArea
using Kingmaker.Controllers;                                      // AreaEffectsController.CheckInertWarpEffect
using Kingmaker.ElementsSystem;                                   // ActionList
using Kingmaker.EntitySystem.Entities;                            // BaseUnitEntity
using Kingmaker.Pathfinding;                                      // CustomGridNodeBase, GetNearestNodeXZ
using Kingmaker.UnitLogic.Abilities;                              // AbilityData, AbilityRange
using Kingmaker.UnitLogic.Abilities.Blueprints;                   // BlueprintAbility extensions
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;       // AreaEffectEntity, AbilityAreaEffectRunAction, AbilityAreaEffectBuff
using Kingmaker.UnitLogic.Mechanics.Actions;                      // ContextActionDealDamage, ContextActionOnContextCaster
using Kingmaker.UnitLogic.Mechanics.Components;                   // AddFactContextActions
using Kingmaker.Mechanics.Actions;                                // ContextActionApplyDOT
using Kingmaker.Designers.Mechanics.Facts;                        // AbilityResourceWounds (HP 코스트 자해 감지)
using UnityEngine;                                                // Vector3
using CompanionAI_v3.Data;                                        // AbilityDatabase, AbilityClassificationData
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    public static partial class CombatAPI
    {
        #region Ability Type Detection

        // ★ v3.8.61: IsMomentumGeneratingAbility 제거 — 호출부 없는 데드코드 (string 매칭만)

        /// <summary>
        /// 능력이 방어 자세인지 확인
        /// ★ v3.8.61: String 매칭 제거 → AbilityDatabase 위임 (GUID + Flag 기반)
        /// </summary>
        public static bool IsDefensiveStanceAbility(AbilityData ability)
        {
            return AbilityDatabase.IsDefensiveStance(ability);
        }

        /// <summary>
        /// 능력이 Heroic Act인지 확인
        /// </summary>
        public static bool IsHeroicActAbility(AbilityData ability)
        {
            return AbilityDatabase.IsHeroicAct(ability);
        }

        /// <summary>
        /// 능력이 Righteous Fury (Revel in Slaughter)인지 확인
        /// ★ v3.8.61: 플레이스홀더 GUID + String 매칭 제거 → AbilityDatabase 위임
        /// </summary>
        public static bool IsRighteousFuryAbility(AbilityData ability)
        {
            return AbilityDatabase.IsRighteousFury(ability);
        }

        /// <summary>능력이 닿는 거리(타일). 시전자에게서 뻗는 부채꼴·직선은 패턴 길이가 곧 사거리다.</summary>
        public static float GetAbilityRange(AbilityData ability)
        {
            if (ability == null) return 0f;
            var pattern = GetPatternInfo(ability);
            return pattern != null && pattern.IsValid && pattern.CanBeDirectional
                ? pattern.Radius
                : GetAbilityRangeInTiles(ability);
        }

        /// <summary>
        /// ★ v3.7.81: 특정 위치에서 타겟에게 능력 사용 가능한지 확인
        /// 이동 후 공격 검증에 사용
        /// ★ v3.9.04: 게임 API (CanTargetFromNode) 기반으로 전환
        /// 기존 LosCalculations.HasLos()는 게임의 CanUseAbilityOn()과 결과 불일치 발생
        /// → Analyzer(hittable)와 Validator(reachable) 판정이 달라 공격 누락
        /// </summary>
        public static bool CanReachTargetFromPosition(AbilityData ability, Vector3 fromPosition, BaseUnitEntity target)
        {
            if (ability == null || target == null) return false;

            try
            {
                var fromNode = fromPosition.GetNearestNodeXZ() as Kingmaker.Pathfinding.CustomGridNodeBase;
                if (fromNode == null)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[CombatAPI] CanReachFromPos: Node lookup failed, allowing");
                    return true;
                }

                // ★ v3.9.04: 게임 API 위임 — Analyzer와 동일한 검증 기준 사용
                bool canTarget = CanTargetFromPosition(ability, fromNode, target, out string reason);

                if (Main.IsDebugEnabled)
                {
                    if (!canTarget)
                        Log.Engine.Debug($"[CombatAPI] CanReachFromPos: {ability.Name} -> {target.CharacterName}, BLOCKED: {reason}");
                    else
                        Log.Engine.Debug($"[CombatAPI] CanReachFromPos: {ability.Name} -> {target.CharacterName}, OK");
                }

                return canTarget;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[CombatAPI] CanReachTargetFromPosition error");
                return true;  // 에러 시 허용 (안전하게)
            }
        }

        #endregion

        #region Ability Type Detection API (v3.5.73)

        /// <summary>
        /// ★ v3.5.73: 능력의 공격 카테고리 정보
        /// 게임 네이티브 API만 사용 - 문자열 휴리스틱 금지
        /// </summary>
        public class AbilityTypeInfo
        {
            // 공격 방식 - 게임 네이티브 API 기반
            public bool IsBurst { get; set; }        // 점사/연사
            public bool IsScatter { get; set; }      // 산탄
            public bool IsSingleShot { get; set; }   // 단발
            public bool IsAoE { get; set; }          // 범위 공격
            public bool IsCharge { get; set; }       // 돌격
            public bool IsMelee { get; set; }        // 근접
            public bool IsRanged { get; set; }       // 원거리

            // 패턴 정보 (v3.5.39 API 재사용)
            public bool IsPattern { get; set; }
            public Kingmaker.Blueprints.PatternType? PatternType { get; set; }
            public float PatternRadius { get; set; }
            public float PatternAngle { get; set; }

            // 무기 연관
            public bool IsWeaponAbility { get; set; }

            // 계산된 분류
            public Data.AttackCategory Category => CalculateCategory();

            private Data.AttackCategory CalculateCategory()
            {
                if (IsCharge) return Data.AttackCategory.GapCloser;
                if (IsAoE || IsPattern) return Data.AttackCategory.AoE;
                if (IsScatter) return Data.AttackCategory.Scatter;
                if (IsBurst) return Data.AttackCategory.Burst;
                if (IsSingleShot) return Data.AttackCategory.SingleTarget;
                return Data.AttackCategory.Normal;
            }
        }

        /// <summary>같은 공격 능력을 여러 무기가 함께 쓰므로, 무기에 따라 달라지는 값은 무기까지 넣어 기억한다.</summary>
        private static string GetWeaponAwareKey(AbilityData ability)
        {
            string guid = ability.Blueprint?.AssetGuid?.ToString();
            return string.IsNullOrEmpty(guid) ? null : guid + "|" + ability.Weapon?.Blueprint?.AssetGuid;
        }

        // AbilityTypeInfo 캐시 (능력 + 무기)
        private static Dictionary<string, AbilityTypeInfo> AbilityTypeCache = new Dictionary<string, AbilityTypeInfo>();

        /// <summary>
        /// ★ v3.5.73: 능력 타입 정보 조회 (게임 API 기반)
        /// 문자열 휴리스틱 없이 게임 네이티브 속성만 사용
        /// </summary>
        public static AbilityTypeInfo GetAbilityTypeInfo(AbilityData ability)
        {
            if (ability == null) return new AbilityTypeInfo();

            try
            {
                // 캐시 확인
                string key = GetWeaponAwareKey(ability);
                if (key != null && AbilityTypeCache.TryGetValue(key, out var cached))
                    return cached;

                var info = new AbilityTypeInfo
                {
                    // 공격 방식 - 게임 네이티브 API 직접 호출
                    IsBurst = ability.IsBurstAttack,
                    IsScatter = ability.IsScatter,
                    IsSingleShot = ability.IsSingleShot,
                    IsAoE = ability.IsAOE,
                    IsCharge = ability.IsCharge,
                    IsMelee = ability.IsMelee,
                    IsRanged = !ability.IsMelee,
                    IsWeaponAbility = ability.Weapon != null,
                };

                // 패턴 정보 (v3.5.39 API 재사용)
                var patternInfo = GetPatternInfo(ability);
                if (patternInfo != null && patternInfo.IsValid)
                {
                    info.IsPattern = true;
                    info.PatternType = patternInfo.Type;
                    info.PatternRadius = patternInfo.Radius;
                    info.PatternAngle = patternInfo.Angle;
                }

                // 캐시 저장
                if (key != null)
                    AbilityTypeCache[key] = info;

                return info;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[CombatAPI] GetAbilityTypeInfo error");
                return new AbilityTypeInfo();
            }
        }

        /// <summary>
        /// ★ v3.5.73: Burst 공격 여부 (게임 API 직접 호출)
        /// </summary>
        public static bool IsBurstAttack(AbilityData ability)
            => ability?.IsBurstAttack ?? false;

        /// <summary>
        /// ★ v3.5.73: Scatter 공격 여부 (게임 API 직접 호출)
        /// </summary>
        public static bool IsScatterAttack(AbilityData ability)
            => ability?.IsScatter ?? false;

        /// <summary>
        /// ★ v3.5.73: Charge (돌격) 능력 여부 (게임 API 직접 호출)
        /// </summary>
        public static bool IsChargeAbility(AbilityData ability)
            => ability?.IsCharge ?? false;

        /// <summary>
        /// ★ v3.5.73: 공격 카테고리 조회 (게임 API 기반 자동 분류)
        /// </summary>
        public static Data.AttackCategory GetAttackCategory(AbilityData ability)
            => GetAbilityTypeInfo(ability).Category;

        /// <summary>
        /// ★ v3.5.73: 능력 타입 캐시 클리어 (전투 종료 시 호출)
        /// </summary>
        public static void ClearAbilityTypeCache()
        {
            AbilityTypeCache.Clear();
            Log.Engine.Debug("[CombatAPI] AbilityType cache cleared");
        }

        #endregion

        #region Ability Classification Data (v3.7.73)

        // AbilityClassificationData 캐시 (능력 + 무기)
        private static Dictionary<string, AbilityClassificationData> ClassificationCache = new Dictionary<string, AbilityClassificationData>();

        /// <summary>
        /// ★ v3.7.73: 능력의 모든 분류 속성을 추출 (게임 API 기반)
        /// </summary>
        public static AbilityClassificationData GetClassificationData(AbilityData ability)
        {
            if (ability == null) return new AbilityClassificationData();

            try
            {
                // 캐시 확인
                string key = GetWeaponAwareKey(ability);
                if (key != null && ClassificationCache.TryGetValue(key, out var cached))
                    return cached;

                var bp = ability.Blueprint;
                if (bp == null) return new AbilityClassificationData();

                var data = new AbilityClassificationData
                {
                    // ═══════════════════════════════════════════════════════════════
                    // 기본 타입 (Blueprint에서 추출)
                    // ═══════════════════════════════════════════════════════════════
                    Tag = bp.AbilityTag,
                    ParamsSource = bp.AbilityParamsSource,

                    // ═══════════════════════════════════════════════════════════════
                    // 공격 특성 (AbilityData 런타임 + Blueprint 혼합)
                    // ═══════════════════════════════════════════════════════════════
                    AttackType = bp.AttackType,
                    IsMelee = ability.IsMelee,
                    IsRanged = !ability.IsMelee,
                    IsScatter = ability.IsScatter,
                    IsBurst = ability.IsBurstAttack,
                    IsSingleShot = ability.IsSingleShot,
                    IsAoE = ability.IsAOE,
                    IsCharge = ability.IsCharge,
                    IsMoveUnit = bp.IsMoveUnit,
                    BurstCount = ability.BurstAttacksCount,
                    AoERadius = bp.AoERadius,

                    // ═══════════════════════════════════════════════════════════════
                    // 타겟팅 (Blueprint에서 추출)
                    // ═══════════════════════════════════════════════════════════════
                    Range = bp.Range,
                    MinRangeCells = bp.MinRange,
                    CustomRange = bp.CustomRange,
                    CanTargetEnemies = bp.CanTargetEnemies,
                    CanTargetFriends = bp.CanTargetFriends,
                    CanTargetSelf = bp.CanTargetSelf,
                    CanTargetPoint = bp.CanTargetPoint,
                    CanTargetDead = bp.CanCastToDeadTarget,
                    AoETargets = bp.AoETargets,
                    NeedLoS = true, // 대부분의 능력은 LOS 필요

                    // ═══════════════════════════════════════════════════════════════
                    // 효과 (Blueprint에서 추출)
                    // ═══════════════════════════════════════════════════════════════
                    EffectOnAlly = bp.EffectOnAlly,
                    EffectOnEnemy = bp.EffectOnEnemy,
                    NotOffensive = bp.NotOffensive,
                    IsWeaponAbility = bp.IsWeaponAbility,
                    IsPsykerAbility = bp.IsPsykerAbility,

                    // ═══════════════════════════════════════════════════════════════
                    // 특수 (Blueprint에서 추출)
                    // ═══════════════════════════════════════════════════════════════
                    IsHeroicAct = bp.IsHeroicAct,
                    IsDesperateMeasure = bp.IsDesperateMeasure,
                    IsMomentum = bp.IsMomentum,

                    // ═══════════════════════════════════════════════════════════════
                    // 비용 (Blueprint + Runtime 혼합)
                    // ═══════════════════════════════════════════════════════════════
                    APCost = bp.ActionPointCost,
                    IsFreeAction = ability.IsFreeAction,

                    // ═══════════════════════════════════════════════════════════════
                    // ★ v3.7.89: AOO 관련 (Blueprint에서 추출)
                    // ═══════════════════════════════════════════════════════════════
                    UsingInThreateningArea = (int)bp.UsingInThreateningArea,
                };

                // 패턴 타입 추출
                var patternInfo = GetPatternInfo(ability);
                if (patternInfo != null && patternInfo.IsValid)
                {
                    data.PatternType = patternInfo.Type.ToString();
                }

                // 캐시 저장
                if (key != null)
                    ClassificationCache[key] = data;

                return data;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[CombatAPI] GetClassificationData error");
                return new AbilityClassificationData();
            }
        }

        /// <summary>
        /// ★ v3.7.73: 분류 데이터 캐시 클리어 (전투 종료 시 호출)
        /// </summary>
        public static void ClearClassificationCache()
        {
            ClassificationCache.Clear();
            Log.Engine.Debug("[CombatAPI] Classification cache cleared");
        }

        /// <summary>
        /// ★ v3.7.73: 모든 능력 관련 캐시 클리어
        /// </summary>
        public static void ClearAllAbilityCaches()
        {
            ClearAbilityTypeCache();
            ClearClassificationCache();
            Log.Engine.Debug("[CombatAPI] All ability caches cleared");
        }

        #endregion

        #region Self Damage

        /// <summary>전투 시작·턴 시작에 바닥 구역 판정 캐시를 비운다 (CombatCache.ClearAll 에서 호출).</summary>
        public static void ClearDamagingAoECache() => ClearHazardCache();

        /// <summary>
        /// 능력이 시전자 자신의 HP 를 깎는가 (HP 를 비용으로 내거나 시전자가 피해·지속 피해를 받음).
        /// 비용 대신 회복하는 특성을 가진 시전자는 자해가 아니다. 바닥 구역은 안에 서 있을 때만 다치므로 뺀다.
        /// </summary>
        public static bool IsSelfDamagingAbility(AbilityData ability)
        {
            var facts = AbilityFacts.Of(ability);
            if (facts.Has(AbilityFact.WoundCost) && PaysWithOwnWounds(ability)) return true;
            return facts.Has(AbilityFact.SelfDamage) && !facts.Has(AbilityFact.Zone);
        }

        private static bool PaysWithOwnWounds(AbilityData ability)
        {
            foreach (var component in ability.Blueprint.ComponentsArray)
            {
                if (!(component is AbilityResourceWounds cost)) continue;
                bool healsInstead = cost.HealInsteadOfDamageFact != null
                    && ability.Caster?.Facts?.Contains(cost.HealInsteadOfDamageFact) == true;
                if (!healsInstead) return true;
            }
            return false;
        }

        #endregion
    }
}
