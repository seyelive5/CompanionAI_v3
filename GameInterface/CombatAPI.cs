using System;
using Kingmaker.Blueprints;                      // ★ GetComponent<T> extension on BlueprintAbility
using Kingmaker.EntitySystem;                    // ★ v3.8.66: EntityHelper.DistanceToInCells 확장 메서드
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using Pathfinding;
using UnityEngine;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 게임 API 래퍼 - 모든 게임 상호작용을 중앙화
    /// </summary>
    public static partial class CombatAPI
    {
        #region Unit Conversion - 타일 기준 (v3.5.98)

        /// <summary>
        /// ★ v3.5.98: 게임 그리드 셀 크기 (1 타일 = 1.35 미터)
        /// GraphParamsMechanicsCache.GridCellSize 참조
        /// </summary>
        public const float GridCellSize = 1.35f;

        /// <summary>미터 → 타일 변환</summary>
        public static float MetersToTiles(float meters) => meters / GridCellSize;

        /// <summary>타일 → 미터 변환 (필요시에만 사용)</summary>
        public static float TilesToMeters(float tiles) => tiles * GridCellSize;

        /// <summary>
        /// ★ v3.5.98: 두 유닛 간 거리를 타일 단위로 반환
        /// ★ v3.8.66: 게임 API 사용 — SizeRect 경계 간 최단 셀 거리 (대형 유닛 대응)
        /// 모든 거리 비교에 이 함수 사용
        /// </summary>
        public static float GetDistanceInTiles(BaseUnitEntity a, BaseUnitEntity b)
        {
            if (a == null || b == null) return float.MaxValue;
            try
            {
                // ★ v3.8.66: 게임 API — WarhammerGeometryUtils.DistanceToInCells (Chebyshev 변형)
                // 대형 유닛(2x2+)에서 center-to-center 대비 1~2타일 차이 보정
                return (float)a.DistanceToInCells(b);
            }
            // ★ v3.13.0: 로깅 추가 (기본값 MaxValue는 이미 보수적 — 도달 불가)
            catch (Exception ex)
            {
                Log.Engine.Warn($"[CombatAPI] GetDistanceInTiles(unit,unit) failed: {ex.Message}");
                return float.MaxValue;
            }
        }

        /// <summary>
        /// ★ v3.5.98: 위치와 유닛 간 거리를 타일 단위로 반환
        /// ★ v3.8.66: 타겟 SizeRect 반영 (대형 유닛 대응)
        /// </summary>
        public static float GetDistanceInTiles(Vector3 position, BaseUnitEntity unit)
        {
            if (unit == null) return float.MaxValue;
            try
            {
                // ★ v3.8.66: 타겟 SizeRect 반영 — 위치는 1x1 점(IntRect(0,0,0,0))
                return (float)WarhammerGeometryUtils.DistanceToInCells(
                    position, new IntRect(0, 0, 0, 0),
                    unit.Position, unit.SizeRect);
            }
            // ★ v3.13.0: 로깅 추가
            catch (Exception ex)
            {
                Log.Engine.Warn($"[CombatAPI] GetDistanceInTiles(pos,unit) failed: {ex.Message}");
                return float.MaxValue;
            }
        }

        /// <summary>
        /// ★ v3.5.98: 두 위치 간 거리를 타일 단위로 반환
        /// </summary>
        public static float GetDistanceInTiles(Vector3 a, Vector3 b)
        {
            float meters = Vector3.Distance(a, b);
            return meters / GridCellSize;
        }

        /// <summary>사거리가 이 이상이면 제한이 없는 것으로 본다(칸).</summary>
        public const int UnlimitedTiles = 50;

        /// <summary>능력 사거리(칸).</summary>
        public static int GetAbilityRangeInTiles(AbilityData ability)
        {
            if (ability == null) return 0;
            try
            {
                return ability.RangeCells;  // 게임 공식 API - 타일 단위
            }
            catch
            {
                return 15;  // 폴백: 15타일
            }
        }

        /// <summary>대상을 두 개 고르는 능력에서 두 번째 대상을 정하는 능력. 사역마 명령이면 시전자가 사역마다. 없으면 null.</summary>
        public static AbilityData GetSecondTargetAbility(AbilityData rootAbility)
        {
            var multiTarget = rootAbility?.Blueprint?.GetComponent<Kingmaker.UnitLogic.Abilities.Components.Base.IAbilityMultiTarget>();
            return multiTarget != null && multiTarget.TryGetNextTargetAbility(rootAbility, 1, out var second) ? second : null;
        }

        #endregion
    }
}
