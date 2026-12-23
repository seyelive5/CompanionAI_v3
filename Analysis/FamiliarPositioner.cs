using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using CompanionAI_v3.Core;
using Kingmaker.Enums;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic;
using Pathfinding;
using UnityEngine;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Analysis
{
    /// <summary>
    /// 사역마 위치 최적화 시스템
    /// - 4타일 반경 규칙 기반 최적 위치 계산
    /// - 사역마 타입별 다른 위치 전략
    /// 게임 네이티브 API (GetNodesSpiralAround + CanStandHere) 사용으로 단순화
    /// 탐색 반경을 MAX_SEARCH_RADIUS_TILES로 제한 (무한 루프 방지)
    /// </summary>
    public static class FamiliarPositioner
    {
        #region Constants

        /// <summary>
        /// 사역마 효과 반경 (타일)
        /// </summary>
        public const float EFFECT_RADIUS_TILES = 4f;

        /// <summary>
        /// Relocate가 필요한 최소 거리 (타일)
        /// 3f → 2f로 변경 (2타일 이동도 유의미한 커버리지 향상 가능)
        /// </summary>
        public const float MIN_RELOCATE_DISTANCE_TILES = 2f;

        /// <summary>
        /// 최대 탐색 반경 (타일) - GetNodesSpiralAround 용
        /// </summary>
        private const int MAX_SEARCH_RADIUS_TILES = 10;

        #endregion

        #region Zero-alloc 정적 리스트 (LINQ Where().ToList() 제거)

        private static readonly List<BaseUnitEntity> _sharedValidAllies = new List<BaseUnitEntity>(16);
        private static readonly List<BaseUnitEntity> _sharedValidEnemies = new List<BaseUnitEntity>(16);

        #endregion

        #region Position Score

        /// <summary>
        /// 위치 점수 결과
        /// </summary>
        public class PositionScore
        {
            public Vector3 Position { get; set; }
            public int AlliesInRange { get; set; }
            public int EnemiesInRange { get; set; }
            public float Score { get; set; }

            /// <summary>아군에게 퍼뜨리러 가는 자리인가 (아니면 적에게 퍼뜨리러 가는 자리)</summary>
            public bool IsBuffPhase { get; set; } = true;

            public override string ToString()
            {
                return $"Pos=({Position.x:F1}, {Position.z:F1}), Allies={AlliesInRange}, Enemies={EnemiesInRange}, Score={Score:F1}";
            }
        }

        #endregion

        #region Main API

        /// <summary>
        /// 둘레에 효과를 퍼뜨리는 사역마(까마귀·서보스컬)가 있을 자리. 사역마가 한 번에 갈 수 있는 곳만 본다.
        /// </summary>
        public static PositionScore FindOptimalPosition(
            BaseUnitEntity master, BaseUnitEntity familiar, PetType familiarType,
            List<BaseUnitEntity> allies, List<BaseUnitEntity> enemies)
        {
            try
            {
                float range = CombatAPI.TilesToMeters(FamiliarAPI.GetRelocateRangeTiles(familiar));
                return familiarType == PetType.Raven
                    ? FindRavenOptimalPosition(master, familiar, allies, enemies, range)
                    : FindBuffCenterPosition(master, familiar, allies, enemies, range);
            }
            catch (Exception ex)
            {
                Log.Analysis.Error(ex, $"[FamiliarPositioner] FindOptimalPosition error");
                return CreateDefaultPosition(familiar.Position);
            }
        }

        /// <summary>
        /// Relocate가 필요한지 판단
        /// 현재 위치 대비 커버리지 향상 기반으로 판단 (절대 점수 기준 제거)
        /// 페이즈 인식 - 디버프 모드에서는 적 커버리지 향상만으로 재배치 허용
        /// </summary>
        public static bool ShouldRelocate(
            BaseUnitEntity familiar,
            PositionScore optimalPosition,
            float currentDistanceToOptimal,
            int currentAlliesInRange = 0,
            int currentEnemiesInRange = 0)
        {
            if (familiar == null || optimalPosition == null)
                return false;

            // 1. 최소 거리 이상 떨어져 있어야 Relocate 의미 있음
            float distanceTiles = CombatAPI.MetersToTiles(currentDistanceToOptimal);
            if (distanceTiles < MIN_RELOCATE_DISTANCE_TILES)
                return false;

            // 디버프 모드 여부 먼저 확인
            bool isDebuffMode = !optimalPosition.IsBuffPhase;

            // 2. 최적 위치에서 효과를 받을 유닛 수 체크
            // 버프/디버프 모두 1명 이상이면 재배치 가치 있음
            //   버프 모드: 아군 1명이라도 커버하면 워프 릴레이 확산 가능
            //   디버프 모드: 적 1명이라도 있으면 디버프/공격 가능
            int totalAffected = optimalPosition.AlliesInRange + optimalPosition.EnemiesInRange;
            if (totalAffected < 1)
                return false;

            // 커버리지 향상 기준으로 판단
            int alliesGained = optimalPosition.AlliesInRange - currentAlliesInRange;
            int enemiesGained = optimalPosition.EnemiesInRange - currentEnemiesInRange;
            int netGain = alliesGained + enemiesGained;

            // 디버프 모드에서는 적 1명 이상 커버 가능하면 재배치 가치 있음
            // 적이 흩어져 있어도 가장 가까운/강한 적이라도 찾아 디버프/공격
            if (isDebuffMode && enemiesGained >= 1)
            {
                Log.Analysis.Debug($"[FamiliarPositioner] ShouldRelocate: Yes (DEBUFF MODE - enemy gain={enemiesGained}, " +
                    $"allies {currentAlliesInRange}→{optimalPosition.AlliesInRange}, " +
                    $"enemies {currentEnemiesInRange}→{optimalPosition.EnemiesInRange})");
                return true;
            }

            // 버프 모드: 최소 1명 이상 추가 커버 가능해야 함 (기존 로직)
            if (netGain < 1)
            {
                Log.Analysis.Debug($"[FamiliarPositioner] ShouldRelocate: No (no coverage gain: " +
                    $"allies {currentAlliesInRange}→{optimalPosition.AlliesInRange}, " +
                    $"enemies {currentEnemiesInRange}→{optimalPosition.EnemiesInRange}, " +
                    $"phase={( isDebuffMode ? "DEBUFF" : "BUFF")})");
                return false;
            }

            Log.Analysis.Debug($"[FamiliarPositioner] ShouldRelocate: Yes (distance={distanceTiles:F1} tiles, gain=+{netGain}, allies {currentAlliesInRange}→{optimalPosition.AlliesInRange}, enemies {currentEnemiesInRange}→{optimalPosition.EnemiesInRange})");
            return true;
        }

        #endregion

        #region Position Strategies

        /// <summary>아군이 가장 많이 들어오는 자리.</summary>
        private static PositionScore FindBuffCenterPosition(
            BaseUnitEntity master, BaseUnitEntity familiar,
            List<BaseUnitEntity> allies, List<BaseUnitEntity> enemies, float rangeMeters)
        {
            CollectionHelper.FillWhere(allies, _sharedValidAllies, a => a != null && a.IsConscious && !FamiliarAPI.IsFamiliar(a));
            if (_sharedValidAllies.Count == 0) return CreateDefaultPosition(familiar.Position);

            var best = FindBestPositionAroundPoint(
                CalculateCentroid(_sharedValidAllies), master, familiar, _sharedValidAllies, enemies, true, rangeMeters);
            Log.Analysis.Debug($"[FamiliarPositioner] BuffCenter: {best}");
            return best;
        }

        /// <summary>
        /// 까마귀: 퍼뜨릴 강화를 못 받은 아군이 많으면 아군 곁, 충분히 퍼졌으면 적이 모인 곳.
        /// </summary>
        private static PositionScore FindRavenOptimalPosition(
            BaseUnitEntity master, BaseUnitEntity familiar,
            List<BaseUnitEntity> allies, List<BaseUnitEntity> enemies, float rangeMeters)
        {
            if (AllyStateCache.IsBuffPhaseNeeded())
                return FindBuffCenterPosition(master, familiar, allies, enemies, rangeMeters);

            CollectionHelper.FillWhere(enemies, _sharedValidEnemies, e => e != null && e.IsConscious);
            if (_sharedValidEnemies.Count == 0)
            {
                var stay = FindBuffCenterPosition(master, familiar, allies, enemies, rangeMeters);
                stay.IsBuffPhase = false;
                return stay;
            }

            CollectionHelper.FillWhere(allies, _sharedValidAllies, a => a != null && a.IsConscious && !FamiliarAPI.IsFamiliar(a));
            var attack = FindBestPositionAroundPoint(
                FindEnemyClusterCenter(_sharedValidEnemies, master.Position), master, familiar,
                _sharedValidAllies, _sharedValidEnemies, false, rangeMeters);
            attack.IsBuffPhase = false;
            Log.Analysis.Debug($"[FamiliarPositioner] Raven attack position: {attack}");
            return attack;
        }

        #endregion

        #region Position Calculation Helpers

        /// <summary>
        /// 게임 네이티브 API를 사용하여 유효한 노드들 수집
        /// UnitPartPetOwner.GetFreeNodeAround() 패턴 사용
        /// 디버그 로깅 추가 - centerNode의 Y값 확인
        /// </summary>
        internal static IEnumerable<CustomGridNodeBase> GetValidNodesAround(
            BaseUnitEntity familiar,
            Vector3 center,
            int radius)
        {
            var centerNode = center.GetNearestNodeXZ() as CustomGridNodeBase;
            if (centerNode == null)
            {
                Log.Analysis.Debug($"[FamiliarPositioner] GetValidNodesAround: centerNode is null for center={center}");
                yield break;
            }

            // centerNode의 Y 값 로깅
            Log.Analysis.Debug($"[FamiliarPositioner] GetValidNodesAround: center=({center.x:F1},{center.y:F1},{center.z:F1}) -> " +
                $"centerNode.Vector3Position=({centerNode.Vector3Position.x:F1},{centerNode.Vector3Position.y:F1},{centerNode.Vector3Position.z:F1})");

            int validCount = 0;
            // ★ 게임 API 사용: GridAreaHelper.GetNodesSpiralAround
            // 중심점에서 나선형으로 노드를 반환
            foreach (var node in GridAreaHelper.GetNodesSpiralAround(
                centerNode,
                familiar?.SizeRect ?? new IntRect(0, 0, 0, 0),
                radius,
                ignoreHeightDiff: true))
            {
                // ★ 게임 API 사용: CanStandHere (Walkable + 크기 + 블로킹 종합 검증)
                if (familiar != null && familiar.CanStandHere(node, null))
                {
                    validCount++;
                    // 첫 5개 유효 노드의 Y값 로깅
                    if (validCount <= 5)
                    {
                        Log.Analysis.Debug($"[FamiliarPositioner] ValidNode #{validCount}: ({node.Vector3Position.x:F1},{node.Vector3Position.y:F1},{node.Vector3Position.z:F1})");
                    }
                    yield return node;
                }
                else if (familiar == null && node.Walkable)
                {
                    // 사역마가 없으면 단순 Walkable 체크
                    yield return node;
                }
            }

            Log.Analysis.Debug($"[FamiliarPositioner] GetValidNodesAround: Found {validCount} valid nodes");
        }

        /// <summary>
        /// center 둘레에서 사역마가 갈 수 있는 가장 좋은 자리. 그 둘레가 모두 멀면 사역마 둘레에서 다시 찾는다.
        /// </summary>
        private static PositionScore FindBestPositionAroundPoint(
            Vector3 center, BaseUnitEntity master, BaseUnitEntity familiar,
            List<BaseUnitEntity> allies, List<BaseUnitEntity> enemies, bool prioritizeAllies, float rangeMeters)
        {
            PositionScore Search(Vector3 around, int radius, bool escaping = false)
            {
                PositionScore best = null;
                foreach (var node in GetValidNodesAround(familiar, around, radius))
                {
                    Vector3 position = node.Vector3Position;
                    if (Vector3.Distance(familiar.Position, position) > rangeMeters) continue;
                    if (escaping ? CombatAPI.EntersHazard(position, familiar) : CombatAPI.IsPositionInHazardZone(position, familiar)) continue;

                    var score = EvaluatePosition(position, allies, enemies, prioritizeAllies, master.Position);
                    if (best == null || score.Score > best.Score) best = score;
                }
                return best;
            }

            int reach = Math.Min(Math.Max(1, (int)CombatAPI.MetersToTiles(rangeMeters)), MAX_SEARCH_RADIUS_TILES);
            return Search(center, MAX_SEARCH_RADIUS_TILES)
                   ?? Search(familiar.Position, reach)
                   // 닿는 곳이 모두 위험하면 제자리도 마찬가지이므로 새로운 위험만 피해 고른다.
                   ?? (CombatAPI.IsUnitInHazardZone(familiar)
                       ? Search(center, MAX_SEARCH_RADIUS_TILES, escaping: true) ?? Search(familiar.Position, reach, escaping: true)
                       : null)
                   ?? CreateDefaultPosition(familiar.Position);
        }

        private static PositionScore EvaluatePosition(
            Vector3 position, List<BaseUnitEntity> allies, List<BaseUnitEntity> enemies, bool prioritizeAllies, Vector3 masterPosition)
        {
            int alliesInRange = FamiliarAPI.CountAlliesInRadius(position, EFFECT_RADIUS_TILES, allies);
            int enemiesInRange = FamiliarAPI.CountEnemiesInRadius(position, EFFECT_RADIUS_TILES, enemies);

            float score;
            if (prioritizeAllies)
            {
                score = alliesInRange * 30f + enemiesInRange * 5f;
                if (alliesInRange >= 3) score += 50f;
            }
            else
            {
                score = enemiesInRange * 30f + alliesInRange * 5f;
                if (enemiesInRange >= 2) score += 40f;
                // 주인이 능력을 쓸 수 있는 거리 안의 적을 고르게 한다 (20칸이 적 한 명 분량).
                score -= CombatAPI.MetersToTiles(Vector3.Distance(position, masterPosition)) * 1.5f;
            }

            return new PositionScore
            {
                Position = position,
                AlliesInRange = alliesInRange,
                EnemiesInRange = enemiesInRange,
                Score = score
            };
        }

        /// <summary>
        /// 유닛 목록의 중심점 계산
        /// </summary>
        private static Vector3 CalculateCentroid(List<BaseUnitEntity> units)
        {
            if (units == null || units.Count == 0)
                return Vector3.zero;

            Vector3 sum = Vector3.zero;
            int count = 0;

            foreach (var unit in units)
            {
                if (unit != null)
                {
                    sum += unit.Position;
                    count++;
                }
            }

            return count > 0 ? sum / count : Vector3.zero;
        }

        /// <summary>적이 가장 많이 모인 곳. 수가 비슷하면 주인에게 가까운 무리.</summary>
        private static Vector3 FindEnemyClusterCenter(List<BaseUnitEntity> enemies, Vector3 masterPosition)
        {
            Vector3 bestCenter = enemies[0].Position;
            float bestScore = float.MinValue;
            foreach (var enemy in enemies)
            {
                float score = FamiliarAPI.CountEnemiesInRadius(enemy.Position, EFFECT_RADIUS_TILES, enemies) * 10f
                              - CombatAPI.MetersToTiles(Vector3.Distance(enemy.Position, masterPosition)) * 0.5f;
                if (score <= bestScore) continue;
                bestScore = score;
                bestCenter = enemy.Position;
            }
            return CalculateCentroid(FamiliarAPI.GetEnemiesInRadius(bestCenter, EFFECT_RADIUS_TILES, enemies));
        }

        /// <summary>
        /// 갈 만한 곳이 없을 때의 기본값
        /// </summary>
        private static PositionScore CreateDefaultPosition(Vector3 position)
        {
            return new PositionScore
            {
                Position = position,
                AlliesInRange = 0,
                EnemiesInRange = 0,
                Score = 0f
            };
        }

        #endregion
    }
}
