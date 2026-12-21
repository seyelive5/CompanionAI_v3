using System;
using Kingmaker;
using Kingmaker.Controllers.Enums;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    public static partial class CombatAPI
    {
        #region Veil & Psychic - v3.6.0 Enhanced

        // ★ v3.6.0: Veil Degradation 상수
        public const int VEIL_WARNING_THRESHOLD = 10;   // 주의 시작
        public const int VEIL_DANGER_THRESHOLD = 15;    // 위험 (Major 차단)
        public const int VEIL_MAXIMUM = 20;             // 최대치

        /// <summary>
        /// 사이킥 안전 등급
        /// </summary>
        public enum PsychicSafetyLevel
        {
            Safe,       // 안전하게 사용 가능
            Caution,    // 주의 필요 (Veil 10~14)
            Dangerous,  // 위험 (예상 Veil이 15+ 도달)
            Blocked     // 차단 (현재 Veil이 이미 위험 수준)
        }

        /// <summary>
        /// 현재 Veil Thickness 값
        /// </summary>
        public static int GetVeilThickness()
        {
            try
            {
                return Game.Instance?.TurnController?.VeilThicknessCounter?.Value ?? 0;
            }
            // ★ v3.13.0: 안전한 기본값 — VEIL_DANGER_THRESHOLD (위험 가정 → 사이킥 차단)
            catch (Exception ex)
            {
                Log.Engine.Warn($"[CombatAPI] GetVeilThickness failed: {ex.Message}");
                return VEIL_DANGER_THRESHOLD;
            }
        }

        /// <summary>
        /// 능력이 사이킥 파워인지 확인
        /// </summary>
        public static bool IsPsychicAbility(AbilityData ability)
        {
            if (ability == null) return false;
            try
            {
                // AbilityParamsSource 는 [Flags] 라 등호 비교는 "Weapon, PsychicPower" 같은 복합 능력을 놓친다.
                return ability.Blueprint?.IsPsykerAbility == true;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[CombatAPI] IsPsychicAbility failed for {ability?.Name}");
                return false;
            }
        }

        /// <summary>
        /// Major 사이킥 여부. 게임의 Perils of Warp 판정(RuleCalculatePsychicPhenomenaEffect)과 같은 기준으로,
        /// 시전자의 등급 변경 특성(OverrideAbilityPsychicPowerLevel)까지 반영된다.
        /// </summary>
        public static bool IsMajorPsychicAbility(AbilityData ability)
        {
            if (ability == null) return false;
            try
            {
                return IsPsychicAbility(ability) && ability.PsychicPowerLevel == PsychicPower.Major;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[CombatAPI] IsMajorPsychicAbility failed for {ability?.Name}");
                return false;
            }
        }

        /// <summary>
        /// 사이킥 사용 시 예상 Veil 증가량. 시전자 특성(ChangeVeilDamage)이 반영되며 음수면 Veil 이 줄어든다.
        /// isPrediction: true 는 확률형 특성의 주사위를 굴리지 않는다 — 조회가 게임 난수를 소모하면 안 된다.
        /// </summary>
        public static int GetVeilIncrease(AbilityData ability)
        {
            if (ability == null || !IsPsychicAbility(ability)) return 0;
            try
            {
                return ability.GetVeilThicknessPointsToAdd(isPrediction: true);
            }
            // ★ v3.13.0: 안전한 기본값 — 3 (Major psychic 수준 → 사용 억제)
            catch (Exception ex)
            {
                Log.Engine.Warn($"[CombatAPI] GetVeilIncrease failed for {ability?.Name}: {ex.Message}");
                return 3;
            }
        }

        /// <summary>
        /// 사이킥 안전 등급 평가
        ///
        /// 로직:
        /// - Veil 을 줄이는 Minor: 항상 Safe (위험 상황에서 오히려 도움)
        /// - Major: 현재 Veil >= 15면 Blocked, 예상 >= 15면 Dangerous
        /// - Minor: 예상 Veil >= 20이면 Dangerous
        /// - Veil >= 10: Caution (경고만)
        /// </summary>
        public static PsychicSafetyLevel EvaluatePsychicSafety(AbilityData ability)
        {
            if (!IsPsychicAbility(ability))
                return PsychicSafetyLevel.Safe;

            int currentVeil = GetVeilThickness();
            int veilIncrease = GetVeilIncrease(ability);

            bool isMajor = IsMajorPsychicAbility(ability);

            // 특성으로 증가량이 음수가 되어도 Major 의 Perils 판정은 그대로이므로 Minor 만 무조건 허용한다.
            if (veilIncrease < 0 && !isMajor)
                return PsychicSafetyLevel.Safe;

            int projectedVeil = currentVeil + veilIncrease;

            if (isMajor)
            {
                // 이미 위험 수준이면 차단 (Perils of Warp 위험)
                if (currentVeil >= VEIL_DANGER_THRESHOLD)
                    return PsychicSafetyLevel.Blocked;

                // 사용 후 위험 수준 도달 예상
                if (projectedVeil >= VEIL_DANGER_THRESHOLD)
                    return PsychicSafetyLevel.Dangerous;

                // 주의 수준
                if (currentVeil >= VEIL_WARNING_THRESHOLD)
                    return PsychicSafetyLevel.Caution;
            }
            else
            {
                // 최대치 초과 예상시만 위험
                if (projectedVeil >= VEIL_MAXIMUM)
                    return PsychicSafetyLevel.Dangerous;

                // 위험 수준 도달 시 주의
                if (projectedVeil >= VEIL_DANGER_THRESHOLD)
                    return PsychicSafetyLevel.Caution;
            }

            return PsychicSafetyLevel.Safe;
        }

        /// <summary>
        /// ★ v3.6.0: 사이킥 사용 가능 여부 (Blocked만 차단)
        /// Caution/Dangerous는 허용하되 로그 출력
        /// </summary>
        public static bool IsPsychicSafeToUse(AbilityData ability)
        {
            if (!IsPsychicAbility(ability)) return true;

            var safety = EvaluatePsychicSafety(ability);
            int veil = GetVeilThickness();
            int veilAdd = GetVeilIncrease(ability);

            switch (safety)
            {
                case PsychicSafetyLevel.Blocked:
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[Veil] BLOCKED: {ability.Name} (Veil={veil}, +{veilAdd})");
                    return false;

                case PsychicSafetyLevel.Dangerous:
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[Veil] DANGEROUS but allowed: {ability.Name} (Veil={veil}→{veil + veilAdd})");
                    return true;  // 위험하지만 허용 (Minor는 사용 가능하도록)

                case PsychicSafetyLevel.Caution:
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[Veil] Caution: {ability.Name} (Veil={veil})");
                    return true;

                default:
                    return true;
            }
        }

        /// <summary>
        /// ★ v3.6.0: Veil 상태 문자열 (로그/디버그용)
        /// </summary>
        public static string GetVeilStatusString()
        {
            int veil = GetVeilThickness();
            string status = veil >= VEIL_DANGER_THRESHOLD ? "DANGER" :
                           veil >= VEIL_WARNING_THRESHOLD ? "WARNING" : "SAFE";
            return $"Veil={veil}/{VEIL_MAXIMUM} ({status})";
        }

        #endregion
    }
}
