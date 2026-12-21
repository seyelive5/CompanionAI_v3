using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.View.Covers;
using Pathfinding;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.GameInterface
{
    public static partial class MovementAPI
    {
        #region Best Position Finding

        /// <summary>
        /// ★ v3.0.74: 근접 공격 위치 찾기 (실제 도달 가능한 타일 기반)
        /// ★ v3.1.01: predictedMP 파라미터 추가
        /// ★ v3.2.00: influenceMap 파라미터 추가
        /// ★ v3.2.25: role 파라미터 추가 - Role별 전선 위치 점수
        /// ★ v3.4.00: predictiveMap 파라미터 추가 - 적 이동 예측 기반 위협 점수
        /// 적의 타일이 아닌, 적에게 인접한 공격 가능 위치 반환
        /// </summary>
        public static PositionScore FindMeleeAttackPositionSync(
            BaseUnitEntity unit,
            BaseUnitEntity target,
            float meleeRange = 2f,
            float predictedMP = 0f,
            AIRole role = AIRole.Auto,
            AbilityData meleeAoEAbility = null,
            List<BaseUnitEntity> enemies = null,
            Vector3? lastMoveOrigin = null)
        {
            if (unit == null || target == null) return null;

            FindMeleeCalls++;

            // v3.117.56: plan-scope cache lookup. FindRanged 패턴과 동일.
            int meleeLastMoveOriginQ = lastMoveOrigin.HasValue
                ? ((int)(lastMoveOrigin.Value.x * 100)) ^ (((int)(lastMoveOrigin.Value.z * 100)) << 16)
                : 0;
            var _meleeCacheKey = new MeleePositionKey
            {
                UnitId = unit.GetHashCode(),
                TargetId = target.GetHashCode(),
                MeleeRangeQ = (int)(meleeRange * 100),
                PredictedMPQ = (int)(predictedMP * 100),
                Role = (int)role,
                MeleeAoEAbilityId = meleeAoEAbility?.GetHashCode() ?? 0,
                EnemiesHash = ComputeEnemiesContentHash(enemies),
                LastMoveOriginQ = meleeLastMoveOriginQ
            };
            if (FindMeleeCache.TryGetValue(_meleeCacheKey, out var _meleeCachedEntry))
            {
                FindMeleeCacheHits++;
                Log.Engine.Info($"[Perf] FindMeleeAttackPositionSync: CACHE HIT unit={unit.CharacterName}");
                return _meleeCachedEntry.Result?.Clone();
            }
            FindMeleeCacheMisses++;

            PositionScore _meleeResultBest = null;
            try {
            // ★ v3.8.13: AI용 패스파인딩 사용 - 경로 위협 데이터 포함
            var tiles = predictedMP > 0
                ? FindAllReachableTilesWithThreatsSync(unit, predictedMP)
                : FindAllReachableTilesWithThreatsSync(unit);
            if (tiles == null || tiles.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No reachable tiles for melee approach (predictedMP={predictedMP:F1})");
                return null;
            }

            var targetPos = target.Position;
            var unitPos = unit.Position;

            // ★ v3.18.18: DamagingAoE 회피 — 안전한 유닛이 AoE 안으로 이동하지 않도록
            bool avoidHazardZones = !CombatAPI.IsUnitInHazardZone(unit);

            var candidates = new List<PositionScore>();

            foreach (var kvp in tiles)
            {
                var aiCell = kvp.Value;
                var node = aiCell.Node as CustomGridNodeBase;
                if (node == null || !aiCell.IsCanStand) continue;

                // ★ v3.7.62: BattlefieldGrid 검증 - Walkable/점유 체크
                if (!BattlefieldGrid.Instance.ValidateNode(unit, node))
                    continue;

                var pos = node.Vector3Position;

                // ★ v3.18.18: DamagingAoE 위치 필터링
                if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(pos, unit))
                    continue;

                // ★ v3.9.24: 게임과 동일한 거리 계산 (Chebyshev 기반 edge-to-edge + SizeRect)
                // 이전: Vector3.Distance (중심-중심 유클리드) + SizeRect.Width*0.5 보정
                //   → 대형 유닛에서 실제 게임 CanUseAbilityOn과 불일치 (2.0 tiles vs range=1)
                // 수정: WarhammerGeometryUtils.DistanceToInCells로 대형 유닛 크기 정확 반영
                float distToTargetTiles = CombatAPI.GetDistanceInTiles(pos, target);

                // 근접 공격 사거리 내 타일만 선택 (SizeRect 이미 반영됨)
                if (distToTargetTiles > meleeRange) continue;

                // 적 위치와 거의 동일하면 스킵 (적 유닛이 점유하는 타일)
                if (distToTargetTiles < 0.5f) continue;

                // 점수 계산
                float score = 100f;  // 기본 점수

                // 1. 이동 거리 점수 (가까울수록 좋음 - MP 절약)
                float distFromUnit = Vector3.Distance(pos, unitPos);
                score -= distFromUnit * 2f;

                // 2. ★ v3.28.0: 플랭킹 보너스 (게임 네이티브 공격 방향 판정)
                // 이전: dot product 근사 → GetWarhammerAttackSide() 기반 정밀 판정
                float flankBonus = CombatAPI.GetFlankingBonus(target, pos);
                score += flankBonus * SC.FlankingMeleeBonus;

                // 3. ★ v3.8.13: AI 셀의 경로 위협 데이터 활용 (목적지 위협 + 경로 위협)
                // CalculateThreatScore(목적지)에 추가로 경로 위협도 반영
                float destThreatScore = CalculateThreatScore(unit, node);
                float pathThreatScore = aiCell.ProvokedAttacks * WEIGHT_AOO + aiCell.EnteredAoE * WEIGHT_AOE_ENTRY + aiCell.StepsInsideDamagingAoE * WEIGHT_DAMAGING_AOE_STEP;
                float threatScore = destThreatScore + pathThreatScore;
                score -= threatScore;

                var posScore = new PositionScore
                {
                    Node = node,
                    CanStand = true,
                    APCost = aiCell.Length,
                    DistanceScore = score,
                    ThreatScore = threatScore
                };

                // ★ v3.111.16 Phase C.2: Phase 1-6 방어 축 통합 — HideScore + EnemyTurnThreatSum.
                //   근접 유닛도 "엄폐된 위치", "다음 턴 위협 회피" 혜택.
                //   StayingAwayBonus는 근접 approach와 반의어이므로 0 유지.
                //   CoverScore(공격자 관점)는 근접 영향 낮아 제외.
                if (enemies != null && enemies.Count > 0)
                {
                    var pm = _currentPredictedMoves;
                    var hideComponents = pm != null
                        ? TileScorerPort.GetEnsuredCoverComponents(node, unit.SizeRect, enemies, pm)
                        : TileScorerPort.GetHideScoreComponents(node, unit.SizeRect, enemies);
                    posScore.ApplyHideComponents(hideComponents);

                    float turnThreatSum = 0f;
                    foreach (var e in enemies)
                    {
                        if (e == null || e.LifeState.IsDead) continue;
                        turnThreatSum += CombatAPI.GetEnemyTurnThreatScore(e, node.Vector3Position);
                    }
                    posScore.EnemyTurnThreatSum = turnThreatSum;
                }

                // ★ v3.110.16: ApplyInfluenceScores 제거. Blackboard + PathRisk 직접 호출.
                ApplyBlackboardScores(posScore, pos, role);

                if (aiCell.Node != null)
                {
                    posScore.PathRiskScore = EvaluatePathRiskAi(
                        unit, unitPos, node, aiCell);
                }
                else
                {
                    posScore.PathRiskScore = EvaluatePathRiskSimple(
                        unit, unitPos, pos);
                }

                // ★ v3.8.50: 근접 AOE 스플래시 보너스
                // 이 위치에서 근접 AOE를 사용할 때 패턴 내 추가 적 수 계산
                // 원형: 위치 무관, 원뿔/부채꼴: 방향에 따라 다른 적 포함
                if (meleeAoEAbility != null && enemies != null)
                {
                    int splashCount = CombatAPI.CountEnemiesInPattern(
                        meleeAoEAbility, targetPos, pos, enemies);
                    if (splashCount >= 2)
                    {
                        posScore.MeleeAoESplashBonus = (splashCount - 1) * 12f;
                    }
                }

                // ★ v3.74.2: 진동 방지 — 이전 위치 근처로 되돌아가면 패널티
                if (lastMoveOrigin.HasValue)
                {
                    float distToLastOrigin = CombatAPI.MetersToTiles(
                        Vector3.Distance(pos, lastMoveOrigin.Value));
                    if (distToLastOrigin < 2f)
                    {
                        posScore.OscillationPenalty = 15f;
                    }
                }

                candidates.Add(posScore);
            }

            if (candidates.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No melee attack positions within range");
                return null;
            }

            // ★ v3.8.48: LINQ → CollectionHelper (0 할당, O(n))
            var best = CollectionHelper.MaxBy(candidates, c => c.TotalScore);
            float finalDistTiles = CombatAPI.GetDistanceInTiles(best.Position, target);
            Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: Melee position at ({best.Position.x:F1},{best.Position.z:F1}) " +
                $"dist={finalDistTiles:F1} tiles (range={meleeRange:F0}), score={best.TotalScore:F1}");

            _meleeResultBest = best;
            return best;
            }
            finally
            {
                // v3.117.56: deep clone snapshot → caller mutation 격리. null 도 캐싱 (no-result 도 valid 결과).
                FindMeleeCache[_meleeCacheKey] = new BestPositionCacheEntry { Result = _meleeResultBest?.Clone() };
            }
        }

        /// <summary>
        /// ★ v3.0.60: 후퇴 위치 찾기 (실제 도달 가능한 타일 기반)
        /// ★ v3.0.62: AoE/위협 점수 통합
        /// ★ v3.1.01: predictedMP 파라미터 추가
        /// ★ v3.2.00: influenceMap 파라미터 추가
        /// ★ v3.2.25: role 파라미터 추가 - Role별 전선 위치 점수
        /// ★ v3.4.00: predictiveMap 파라미터 추가 - 적 이동 예측 기반 위협 점수
        ///
        /// PathfindingService 기반 (위협/경로 품질 반영)
        /// </summary>
        public static PositionScore FindRetreatPositionSync(
            BaseUnitEntity unit,
            List<BaseUnitEntity> enemies,
            float minSafeDistance = 8f,
            float predictedMP = 0f,
            AIRole role = AIRole.Auto)
        {
            // 기본 호출 - maxSafeDistance는 무제한 (0)
            return FindRetreatPositionSync(unit, enemies, minSafeDistance, 0f, predictedMP,
                role, null, 0f);
        }

        /// <summary>
        /// ★ v3.7.04: 사역마 거리 제약을 고려한 후퇴 위치 찾기
        /// ★ v3.7.11: maxSafeDistance 파라미터 추가 - 무기 사거리 기반 최대 후퇴 거리
        /// familiarPosition이 지정되면 해당 위치에서 maxFamiliarDistance 이내로 제한
        /// maxSafeDistance > 0이면 해당 거리 초과 시 큰 패널티 적용
        /// </summary>
        public static PositionScore FindRetreatPositionSync(
            BaseUnitEntity unit,
            List<BaseUnitEntity> enemies,
            float minSafeDistance,
            float maxSafeDistance,
            float predictedMP,
            AIRole role,
            Vector3? familiarPosition,
            float maxFamiliarDistanceMeters)
        {
            if (unit == null || enemies == null || enemies.Count == 0)
                return null;

            FindRetreatCalls++;

            // v3.117.56: plan-scope cache lookup. FindRanged/Melee 패턴과 동일.
            // 5-arg overload 도 같은 cache 사용 (default arg `null, 0f` → FamiliarPositionQ=0, MaxFamiliarDistQ=0).
            int familiarPosQ = familiarPosition.HasValue
                ? ((int)(familiarPosition.Value.x * 100)) ^ (((int)(familiarPosition.Value.z * 100)) << 16)
                : 0;
            var _retreatCacheKey = new RetreatPositionKey
            {
                UnitId = unit.GetHashCode(),
                EnemiesHash = ComputeEnemiesContentHash(enemies),
                MinSafeDistQ = (int)(minSafeDistance * 100),
                MaxSafeDistQ = (int)(maxSafeDistance * 100),
                PredictedMPQ = (int)(predictedMP * 100),
                Role = (int)role,
                FamiliarPositionQ = familiarPosQ,
                MaxFamiliarDistQ = (int)(maxFamiliarDistanceMeters * 100)
            };
            if (FindRetreatCache.TryGetValue(_retreatCacheKey, out var _retreatCachedEntry))
            {
                FindRetreatCacheHits++;
                Log.Engine.Info($"[Perf] FindRetreatPositionSync: CACHE HIT unit={unit.CharacterName}");
                return _retreatCachedEntry.Result?.Clone();
            }
            FindRetreatCacheMisses++;

            PositionScore _retreatResultBest = null;
            try {
            // ★ v3.8.13: AI용 패스파인딩 사용 - 경로 위협 데이터 포함
            var tiles = predictedMP > 0
                ? FindAllReachableTilesWithThreatsSync(unit, predictedMP)
                : FindAllReachableTilesWithThreatsSync(unit);
            if (tiles == null || tiles.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No reachable tiles for retreat (predictedMP={predictedMP:F1})");
                return null;
            }

            // 적들의 중심점 계산
            Vector3 enemyCenter = Vector3.zero;
            int count = 0;
            foreach (var enemy in enemies)
            {
                if (enemy == null || enemy.LifeState.IsDead) continue;
                enemyCenter += enemy.Position;
                count++;
            }
            if (count == 0) return null;
            enemyCenter /= count;

            // 후퇴 방향 (적 반대)
            var retreatDir = (unit.Position - enemyCenter).normalized;

            // ★ v3.8.70: 현재 위치 제외 — "Already at destination" 루프 방지
            var currentNode = unit.Position.GetNearestNodeXZ();

            // ★ v3.18.18: DamagingAoE 회피 — 안전한 유닛이 AoE 안으로 후퇴하지 않도록
            bool avoidHazardZones = !CombatAPI.IsUnitInHazardZone(unit);

            var candidates = new List<PositionScore>();

            foreach (var kvp in tiles)
            {
                var aiCell = kvp.Value;
                var node = aiCell.Node as CustomGridNodeBase;
                if (node == null || !aiCell.IsCanStand) continue;
                if (node == currentNode) continue;  // ★ v3.8.70

                // ★ v3.7.62: BattlefieldGrid 검증 - Walkable/점유 체크
                if (!BattlefieldGrid.Instance.ValidateNode(unit, node))
                    continue;

                var pos = node.Vector3Position;

                // ★ v3.18.18: DamagingAoE 위치 필터링
                if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(pos, unit))
                    continue;

                // ★ v3.6.1: 모든 적과의 최소 거리 계산 (타일 단위)
                // ★ v3.8.78: LOS 기반 hittable count 동시 계산 (CountHittableEnemiesFromPosition 제거)
                float nearestEnemyDist = float.MaxValue;
                int hittableFromLos = 0;
                foreach (var enemy in enemies)
                {
                    if (enemy == null || enemy.LifeState.IsDead) continue;
                    float d = CombatAPI.MetersToTiles(Vector3.Distance(pos, enemy.Position));
                    if (d < nearestEnemyDist) nearestEnemyDist = d;

                    // LOS 체크: 적이 이 위치를 볼 수 있으면 공격도 가능
                    try
                    {
                        var enemyNode = enemy.Position.GetNearestNodeXZ() as CustomGridNodeBase;
                        if (enemyNode != null)
                        {
                            var los = LosCalculations.GetWarhammerLos(enemyNode, enemy.SizeRect, node, unit.SizeRect);
                            if (los.CoverType != LosCalculations.CoverType.Invisible)
                                hittableFromLos++;
                        }
                    }
                    catch { }
                }

                // 안전 거리 미달이면 스킵 (minSafeDistance는 타일 단위)
                if (nearestEnemyDist < minSafeDistance) continue;

                // ★ v3.7.04: 사역마 거리 제약 체크
                float familiarDistPenalty = 0f;
                if (familiarPosition.HasValue && maxFamiliarDistanceMeters > 0)
                {
                    float distToFamiliar = Vector3.Distance(pos, familiarPosition.Value);
                    if (distToFamiliar > maxFamiliarDistanceMeters)
                    {
                        // 사역마와 너무 멀면 큰 패널티 (하지만 완전히 제외하진 않음)
                        familiarDistPenalty = (distToFamiliar - maxFamiliarDistanceMeters) * 5f;
                        if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] Retreat pos ({pos.x:F1},{pos.z:F1}) too far from familiar: {distToFamiliar:F1}m > {maxFamiliarDistanceMeters:F1}m, penalty={familiarDistPenalty:F1}");
                    }
                }

                // ★ v3.7.11: 무기 사거리 초과 패널티 (너무 멀리 후퇴하면 공격 불가)
                float weaponRangePenalty = 0f;
                if (maxSafeDistance > 0 && nearestEnemyDist > maxSafeDistance)
                {
                    // 무기 사거리를 초과하면 큰 패널티 적용
                    // 초과한 거리의 제곱에 비례하여 패널티 (급격히 증가)
                    float excess = nearestEnemyDist - maxSafeDistance;
                    weaponRangePenalty = excess * excess * 10f;
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] Retreat pos ({pos.x:F1},{pos.z:F1}) exceeds weapon range: {nearestEnemyDist:F1} > {maxSafeDistance:F1}, penalty={weaponRangePenalty:F1}");
                }

                // 점수 계산: 적에게서 멀수록 + 후퇴 방향 보너스
                // ★ v3.7.11: 하지만 무기 사거리를 넘으면 더 이상 보너스 없음
                float effectiveDistForScore = maxSafeDistance > 0
                    ? Math.Min(nearestEnemyDist, maxSafeDistance)
                    : nearestEnemyDist;
                float distScore = effectiveDistForScore * 2f;

                // 후퇴 방향과의 일치도
                var moveDir = (pos - unit.Position).normalized;
                float directionBonus = Vector3.Dot(moveDir, retreatDir) * 10f;

                // 이동 거리 패널티 (너무 멀면 MP 낭비)
                float moveDist = Vector3.Distance(unit.Position, pos);
                float moveDistPenalty = moveDist * 0.5f;

                // ★ v3.8.13: AI 셀의 경로 위협 데이터 활용 (목적지 위협 + 경로 위협)
                float destThreatScore = CalculateThreatScore(unit, node);
                float pathThreatScore = aiCell.ProvokedAttacks * WEIGHT_AOO + aiCell.EnteredAoE * WEIGHT_AOE_ENTRY + aiCell.StepsInsideDamagingAoE * WEIGHT_DAMAGING_AOE_STEP;

                // ★ v3.9.02: 아군 밀집 패널티 — 적 AoE 분산 + 아군 AoE 공간 확보
                float allyClusterPenalty = CalculateAllyClusterPenalty(pos, unit);

                // 적 턴 위협 — "적이 다음 턴에 이 자리까지 와서 칠 수 있는가"(적 1명당 1.0).
                //   후퇴 위치 선정에는 이 항목이 빠져 있어서, 정작 물러설 자리를 고를 때
                //   추격 가능성을 보지 않았다(현재 거리만 봄). 공격 위치 선정에는 이미 쓰던 계산을
                //   그대로 재사용 — TotalScore 에서 ×8 로 반영된다.
                //   실증: 카시아가 사거리 상한(9칸) 안쪽에 머물러 적 턴에 피격(HP 100%→69%).
                float retreatTurnThreat = 0f;
                for (int ei = 0; ei < enemies.Count; ei++)
                {
                    var te = enemies[ei];
                    if (te == null || te.LifeState.IsDead) continue;
                    retreatTurnThreat += CombatAPI.GetEnemyTurnThreatScore(te, pos);
                }

                var score = new PositionScore
                {
                    Node = node,
                    CanStand = true,
                    APCost = aiCell.Length,
                    // ★ v3.7.04: 사역마 거리 패널티 적용
                    // ★ v3.7.11: 무기 사거리 초과 패널티 적용
                    DistanceScore = distScore + directionBonus - moveDistPenalty - familiarDistPenalty - weaponRangePenalty,
                    // ★ v3.8.13: 경로 위협도 반영
                    ThreatScore = destThreatScore + pathThreatScore,
                    // ★ v3.9.02: 아군 분산 유도
                    AllyClusterPenalty = allyClusterPenalty,
                    EnemyTurnThreatSum = retreatTurnThreat
                };

                // ★ v3.110.16: ApplyInfluenceScores 제거. Blackboard + PathRisk 직접 호출.
                ApplyBlackboardScores(score, pos, role);

                if (aiCell.Node != null)
                {
                    score.PathRiskScore = EvaluatePathRiskAi(
                        unit, unit.Position, node, aiCell);
                }
                else
                {
                    score.PathRiskScore = EvaluatePathRiskSimple(
                        unit, unit.Position, pos);
                }

                // ★ v3.111.2 Phase 6 follow-up: 레거시 CoverScore [15/30/40] 방어 semantics → HideScore로 이관.
                // Phase 6에서 CoverScore가 공격자 관점 [0~30]로 재정의되어 legacy 대입 불가.
                // 후퇴 경로의 엄폐도 평가는 HideScore 사용 (EvaluatePosition과 semantics 일관).
                try
                {
                    var hideComp = TileScorerPort.GetHideScoreComponents(node, unit.SizeRect, enemies);
                    score.ApplyHideComponents(hideComp);
                }
                catch (System.Exception ex)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[MovementAPI] hide score silent");
                }

                // ★ v3.111.17 Phase C.3: StayingAwayBonus — 적 이동능력 반영 안전거리 점수.
                //   Phase 4 가중치: Retreat goal → 40f (EvaluatePosition MovementGoal.Retreat 일관).
                //   기존 설정 누락으로 Phase 4가 실제 후퇴에서 dead weight였음.
                try
                {
                    float stayingAway = TileScorerPort.GetStayingAwayScore(node, unit, enemies);
                    score.StayingAwayScore = stayingAway;
                    score.StayingAwayBonus = stayingAway * 40f;
                }
                catch (System.Exception ex)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[MovementAPI] retreat staying-away silent");
                }

                // ★ v3.8.78: LOS 기반 hittable count (기존 CountHittableEnemiesFromPosition 호출 제거)
                // 위 enemy 루프에서 GetWarhammerLos로 동시 계산 → CanTargetFromNode 호출 제거
                score.HittableEnemyCount = hittableFromLos;
                if (score.HittableEnemyCount > 0)
                {
                    // 공격 가능한 위치에 큰 보너스 (적 수 비례)
                    score.AttackScore = score.HittableEnemyCount * 15f;
                }
                else if (nearestEnemyDist <= (maxSafeDistance > 0 ? maxSafeDistance : float.MaxValue))
                {
                    // 무기 사거리 내인데 LOS 없음 → 실질적으로 무가치한 위치
                    score.AttackScore = -25f;
                }

                candidates.Add(score);
            }

            if (candidates.Count == 0)
            {
                // ★ v3.7.23: 안전 거리 달성 불가 시 폴백 - 도달 가능한 최대 거리 위치
                // 사역마 Relocate와 같은 로직 - 최대한 멀리 갈 수 있는 위치로 이동
                Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: No safe retreat positions at {minSafeDistance:F1} tiles, fallback to farthest reachable");

                PositionScore farthestCandidate = null;
                float farthestDist = 0f;

                foreach (var kvp in tiles)
                {
                    var aiCell = kvp.Value;
                    var node = aiCell.Node as CustomGridNodeBase;
                    if (node == null || !aiCell.IsCanStand) continue;
                    if (node == currentNode) continue;  // ★ v3.8.70

                    var pos = node.Vector3Position;

                    // ★ v3.18.18: 폴백에서도 DamagingAoE 회피
                    if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(pos, unit))
                        continue;

                    // 적들로부터의 최소 거리
                    float nearestEnemyDist = float.MaxValue;
                    foreach (var enemy in enemies)
                    {
                        if (enemy == null || enemy.LifeState.IsDead) continue;
                        float d = CombatAPI.MetersToTiles(Vector3.Distance(pos, enemy.Position));
                        if (d < nearestEnemyDist) nearestEnemyDist = d;
                    }

                    // 현재 위치보다 멀고, 지금까지 찾은 것보다 멀면 갱신
                    float currentDist = CombatAPI.MetersToTiles(Vector3.Distance(unit.Position, enemies[0].Position));
                    if (nearestEnemyDist > currentDist && nearestEnemyDist > farthestDist)
                    {
                        farthestDist = nearestEnemyDist;
                        farthestCandidate = new PositionScore
                        {
                            Node = node,
                            CanStand = true,
                            DistanceScore = nearestEnemyDist
                        };
                    }
                }

                if (farthestCandidate != null)
                {
                    Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: Fallback retreat to ({farthestCandidate.Position.x:F1},{farthestCandidate.Position.z:F1}) dist={farthestDist:F1} tiles");
                    _retreatResultBest = farthestCandidate;
                    return farthestCandidate;
                }

                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No retreat positions at all");
                return null;
            }

            // ★ v3.8.76: 공격 가능 위치 우선 선택 (hittable > 0)
            // 1차: 공격 가능한 위치 중 최고 점수
            var best = CollectionHelper.MaxByWhere(candidates,
                c => c.HittableEnemyCount > 0,
                c => c.TotalScore);

            // 2차: 공격 가능 위치 없으면 전체 중 최고 점수 (안전 최우선)
            if (best == null)
            {
                best = CollectionHelper.MaxBy(candidates, c => c.TotalScore);
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No hittable retreat positions, using best overall");
            }

            if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Retreat to ({best.Position.x:F1},{best.Position.z:F1}) score={best.TotalScore:F1}, hittable={best.HittableEnemyCount}");

            _retreatResultBest = best;
            return best;
            }
            finally
            {
                // v3.117.56: deep clone snapshot → caller mutation 격리. null 도 캐싱 (no-result 도 valid 결과).
                FindRetreatCache[_retreatCacheKey] = new BestPositionCacheEntry { Result = _retreatResultBest?.Clone() };
            }
        }

        /// <summary>
        /// ★ v3.7.23: 적 방향으로 도달 가능한 최대 위치 찾기 (접근 폴백용)
        /// 공격 가능한 위치가 없을 때 최대한 적에게 가까이 이동
        /// </summary>
        public static PositionScore FindBestApproachPosition(
            BaseUnitEntity unit,
            BaseUnitEntity target,
            float predictedMP = 0f)
        {
            if (unit == null || target == null) return null;

            // ★ v3.8.13: AI용 패스파인딩 사용 - 경로 위협 데이터 포함
            var tiles = predictedMP > 0
                ? FindAllReachableTilesWithThreatsSync(unit, predictedMP)
                : FindAllReachableTilesWithThreatsSync(unit);
            if (tiles == null || tiles.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No reachable tiles for approach");
                return null;
            }

            var targetPos = target.Position;

            // ★ v3.18.16: 현재 안전한데 DamagingAoE 안으로 접근하는 것 방지
            // 게임 PathAiCell.StepsInsideDamagingAoE가 감지 못하는 AoE도 CombatAPI로 체크
            bool avoidHazardZones = !CombatAPI.IsUnitInHazardZone(unit);

            // ★ v3.110.13: 타겟 공격 가능성 체크용 — 단일 타겟 리스트 재사용 (GC 절감)
            var singleTargetList = new List<BaseUnitEntity>(1) { target };

            // ★ v3.9.38: A* 경로 기반 접근 위치 선택
            // 유클리드 거리가 아닌 실제 A* 경로를 따라 가장 먼 도달 가능 지점 선택
            // 벽/장애물을 올바르게 돌아가는 다중 턴 이동이 가능
            var pathResult = FindApproachAlongPath(unit, targetPos, tiles);
            if (pathResult != null)
            {
                // ★ v3.18.16: A* 접근 목적지가 DamagingAoE 안이면 거부
                if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(pathResult.Position, unit))
                {
                    Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: A* approach REJECTED — destination in damaging AoE ({pathResult.Position.x:F1},{pathResult.Position.z:F1})");
                }
                else
                {
                    // ★ v3.110.13: A* 결과 hittable 검증 — 공격 가능하면 즉시 채택.
                    // hittable=0이면 Euclidean 폴백의 hittable-first 탐색에 기회 부여.
                    int pathHittable = pathResult.Node != null
                        ? CombatAPI.CountHittableEnemiesFromPosition(unit, pathResult.Node, singleTargetList, null, null)
                        : 0;
                    if (pathHittable > 0)
                    {
                        pathResult.HittableEnemyCount = pathHittable;
                        pathResult.HasLosToEnemy = true;
                        Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: A* approach to ({pathResult.Position.x:F1},{pathResult.Position.z:F1}) dist={Vector3.Distance(pathResult.Position, targetPos):F1}m, pathRisk={pathResult.PathRiskScore:F1}, hittable={pathHittable} to {target.CharacterName}");
                        return pathResult;
                    }
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* approach hittable=0 ({pathResult.Position.x:F1},{pathResult.Position.z:F1}), trying Euclidean hittable-first");
                }
            }
            else
            {
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* path failed, falling back to Euclidean approach");
            }

            // ★ v3.110.13: 2-tier 선택 — hittable > 0 우선, 없으면 기존 거리 최소 폴백.
            // 이전(~v3.110.12): 거리+경로위험만 평가. 반환 위치가 hittable=0이어도 승인 →
            // v3.110.12의 "staying put → approach 우회" 수정이 또 다른 hittable=0 위치로 수렴하는
            // 증상의 근본 원인. 접근의 목표는 "공격 가능해지는 위치"여야 함.
            PositionScore hittableCandidate = null;
            float hittableClosestDist = float.MaxValue;
            float hittableLowestRisk = float.MaxValue;
            int hittableBestCount = 0;

            PositionScore closestCandidate = null;
            float closestDist = float.MaxValue;
            float lowestPathRisk = float.MaxValue;

            foreach (var kvp in tiles)
            {
                var aiCell = kvp.Value;
                var node = aiCell.Node as CustomGridNodeBase;
                if (node == null || !aiCell.IsCanStand) continue;

                var pos = node.Vector3Position;

                // ★ v3.18.16: DamagingAoE 타일 필터링 (현재 안전한 경우만)
                if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(pos, unit)) continue;

                float distToTarget = Vector3.Distance(pos, targetPos);

                float pathRisk = aiCell.ProvokedAttacks * WEIGHT_AOO + aiCell.EnteredAoE * WEIGHT_AOE_ENTRY + aiCell.StepsInsideDamagingAoE * WEIGHT_DAMAGING_AOE_STEP;

                // ★ v3.110.13: hittable 분류 — 이 위치에서 target 공격 가능 여부
                int hittable = CombatAPI.CountHittableEnemiesFromPosition(unit, node, singleTargetList, null, null);

                if (hittable > 0)
                {
                    // hittable 후보: 최단 거리 + 최저 위험 우선
                    if (distToTarget < hittableClosestDist || (distToTarget == hittableClosestDist && pathRisk < hittableLowestRisk))
                    {
                        hittableClosestDist = distToTarget;
                        hittableLowestRisk = pathRisk;
                        hittableBestCount = hittable;
                        hittableCandidate = new PositionScore
                        {
                            Node = node,
                            CanStand = true,
                            DistanceScore = 100f - distToTarget,
                            PathRiskScore = pathRisk,
                            HittableEnemyCount = hittable,
                            HasLosToEnemy = true
                        };
                    }
                }
                else
                {
                    // 일반 후보: 기존 로직 (hittable 없을 때 폴백)
                    if (distToTarget < closestDist || (distToTarget == closestDist && pathRisk < lowestPathRisk))
                    {
                        closestDist = distToTarget;
                        lowestPathRisk = pathRisk;
                        closestCandidate = new PositionScore
                        {
                            Node = node,
                            CanStand = true,
                            DistanceScore = 100f - distToTarget,
                            PathRiskScore = pathRisk,
                        };
                    }
                }
            }

            // hittable 후보 우선 선택
            if (hittableCandidate != null)
            {
                Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: Euclidean approach (hittable) to ({hittableCandidate.Position.x:F1},{hittableCandidate.Position.z:F1}) dist={hittableClosestDist:F1}m, pathRisk={hittableLowestRisk:F1}, hittable={hittableBestCount} to {target.CharacterName}");
                return hittableCandidate;
            }

            if (closestCandidate != null)
            {
                Log.Engine.Info($"[MovementAPI] {unit.CharacterName}: Euclidean approach (closest, hittable=0) to ({closestCandidate.Position.x:F1},{closestCandidate.Position.z:F1}) dist={closestDist:F1}m, pathRisk={lowestPathRisk:F1} to {target.CharacterName}");
            }

            return closestCandidate;
        }

        /// <summary>
        /// ★ v3.9.42: A* 경로를 따라 접근 가능한 최적 위치 찾기
        /// PathfindingService의 A* 패스파인딩으로 타겟까지의 전체 경로를 계산하고,
        /// 그 경로 위에서 현재 MP로 도달 가능한 가장 먼 지점을 선택.
        /// ★ 접근 경로 캐시: 같은 적에게 다중 턴 접근 시 이전 경로를 유지하여 진동 방지
        /// </summary>
        // ★ v3.9.64: A* 경로 접근 — Phase 1 (거리 가드) + 조건부 A* 우회
        // Phase 1: A* 경로 중 적에게 더 가까운 노드 선택 (거리 가드)
        // Phase 1 실패 시: Euclidean 진행도 측정 (최선 도달 타일이 현재보다 ≥1m 가까운지)
        //   - 진행 ≥ 1m: 개활지 → null 반환 → Euclidean 폴백 사용
        //   - 진행 < 1m: 벽 막힘 → A* 경로 따라 우회 (거리 가드 없이)
        // 흐름: 캐시 Phase 1 → 신선한 Phase 1 → Euclidean 진행도 체크 → 분기.
        private static PositionScore FindApproachAlongPath(
            BaseUnitEntity unit,
            Vector3 targetPos,
            Dictionary<GraphNode, WarhammerPathAiCell> reachableTiles)
        {
            try
            {
                var agent = unit.View?.MovementAgent;
                if (agent == null) return null;

                string unitId = unit.UniqueId;
                float currentDistToTarget = Vector3.Distance(unit.Position, targetPos);

                // ── Step 1: 캐시된 경로로 Phase 1 시도 ──
                if (_approachPathCache.TryGetValue(unitId, out var cached))
                {
                    float targetMoved = Vector3.Distance(cached.TargetPosition, targetPos);
                    if (targetMoved < APPROACH_CACHE_INVALIDATION_DIST && cached.Path != null && cached.Path.Count >= 2)
                    {
                        int foundIdx = FindNearestNodeOnPath(unit.Position, cached.Path);
                        if (foundIdx >= 0 && foundIdx < cached.Path.Count - 1)
                        {
                            if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Using cached approach path ({cached.Path.Count} nodes, current at step {foundIdx})");

                            // ★ v3.9.60: currentIdx 이후만 탐색 (현재 위치 선택 방지)
                            int cachedMinIdx = Math.Max(foundIdx + 1, 1);
                            var cachedResult = SearchApproachPhase1(unit, cached.Path, cachedMinIdx,
                                reachableTiles, targetPos, currentDistToTarget);
                            if (cachedResult != null) return cachedResult;
                        }
                    }

                    // 캐시 경로 Phase 1 실패 → 캐시 무효화 (오래되었거나 방향 불일치)
                    _approachPathCache.Remove(unitId);
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Cached path stale — invalidating, computing fresh path");
                }

                // ── Step 2: 신선한 A* 경로 계산 ──
                // ignoreThreateningAreaCost=true → 근접 위협/AoE 비용 무시 (순수 최단 경로)
                var fullPath = TurnBasedPathfindingService.Instance.FindPathTB_Blocking(
                    agent, targetPos, limitRangeByActionPoints: false,
                    ignoreThreateningAreaCost: true);

                if (fullPath == null || fullPath.error || fullPath.path == null || fullPath.path.Count < 2)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* path to target failed or too short");
                    return null;
                }

                var pathNodes = fullPath.path;

                // 신선한 경로 캐시 저장 (5노드 이상의 장거리 경로만)
                if (pathNodes.Count >= 5)
                {
                    _approachPathCache[unitId] = new CachedApproachPath
                    {
                        TargetId = null,
                        TargetPosition = targetPos,
                        Path = new List<GraphNode>(pathNodes)
                    };
                }

                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Fresh A* path has {pathNodes.Count} nodes, currentDist={currentDistToTarget:F1}");

                // ── Step 3: Phase 1 — 거리 가드 (적에게 더 가까운 노드 선택) ──
                var freshResult = SearchApproachPhase1(unit, pathNodes, 1, reachableTiles, targetPos, currentDistToTarget);
                if (freshResult != null) return freshResult;

                // ★ v3.9.64: Euclidean 진행도 기반 분기
                // Euclidean 최선 타일이 현재보다 충분히 가까우면(≥1m) → null → Euclidean 사용.
                // Euclidean이 막힘(벽 인접, 진행<1m)일 때만 → A* 경로 따라 벽 우회.
                float bestEucDist = float.MaxValue;
                foreach (var kvp in reachableTiles)
                {
                    var tileNode = kvp.Value.Node as CustomGridNodeBase;
                    if (tileNode == null || !kvp.Value.IsCanStand) continue;
                    float d = Vector3.Distance(tileNode.Vector3Position, targetPos);
                    if (d < bestEucDist) bestEucDist = d;
                }

                float eucProgress = currentDistToTarget - bestEucDist;
                if (eucProgress >= 1.0f)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Euclidean progress={eucProgress:F1}m sufficient — deferring to Euclidean");
                    return null;
                }

                // Euclidean 막힘 → A* 경로를 따라 벽 우회 (proximity matching)
                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Euclidean stuck (progress={eucProgress:F1}m) — following A* path detour");
                for (int i = pathNodes.Count - 1; i >= 1; i--)
                {
                    var pathNode = pathNodes[i];
                    if (!reachableTiles.TryGetValue(pathNode, out var aiCell)) continue;

                    var node = aiCell.Node as CustomGridNodeBase;
                    if (node == null || !aiCell.IsCanStand) continue;

                    if (Vector3.Distance(node.Vector3Position, unit.Position) < 1.5f) continue;

                    float distToTarget = Vector3.Distance(node.Vector3Position, targetPos);
                    float pathRisk = aiCell.ProvokedAttacks * WEIGHT_AOO
                        + aiCell.EnteredAoE * WEIGHT_AOE_ENTRY
                        + aiCell.StepsInsideDamagingAoE * WEIGHT_DAMAGING_AOE_STEP;

                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* detour step {i}/{pathNodes.Count - 1}, dist={distToTarget:F1}m, pathRisk={pathRisk:F1}");

                    return new PositionScore
                    {
                        Node = node,
                        CanStand = true,
                        DistanceScore = 100f - distToTarget,
                        PathRiskScore = pathRisk
                    };
                }

                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No A* detour node found ({reachableTiles.Count} reachable tiles)");
                return null;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[MovementAPI] FindApproachAlongPath error");
                return null;
            }
        }

        /// <summary>
        /// ★ v3.9.60: Phase 1 — A* 경로에서 적에게 더 가까운 도달 가능 노드 탐색
        /// 경로 끝(타겟 쪽)부터 역방향 검색. 거리 가드 적용 (현재보다 가까운 노드만).
        /// 현재 위치와 동일한 노드(1.5m 이내)는 제외.
        /// </summary>
        private static PositionScore SearchApproachPhase1(
            BaseUnitEntity unit,
            List<GraphNode> pathNodes,
            int minIdx,
            Dictionary<GraphNode, WarhammerPathAiCell> reachableTiles,
            Vector3 targetPos,
            float currentDistToTarget)
        {
            for (int i = pathNodes.Count - 1; i >= minIdx; i--)
            {
                var pathNode = pathNodes[i];
                if (!reachableTiles.TryGetValue(pathNode, out var aiCell)) continue;

                var node = aiCell.Node as CustomGridNodeBase;
                if (node == null || !aiCell.IsCanStand) continue;

                float distToTarget = Vector3.Distance(node.Vector3Position, targetPos);

                // 거리 가드: 현재보다 적에게 더 가까운 노드만
                if (distToTarget >= currentDistToTarget)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* step {i} skipped — not closer (dist={distToTarget:F1} >= current={currentDistToTarget:F1})");
                    continue;
                }

                // 현재 위치와 동일한 노드 제외 (부동소수점 오차 방지)
                if (Vector3.Distance(node.Vector3Position, unit.Position) < 1.5f)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* step {i} skipped — same as current position");
                    continue;
                }

                float pathRisk = aiCell.ProvokedAttacks * WEIGHT_AOO
                    + aiCell.EnteredAoE * WEIGHT_AOE_ENTRY
                    + aiCell.StepsInsideDamagingAoE * WEIGHT_DAMAGING_AOE_STEP;

                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: A* approach node at step {i}/{pathNodes.Count - 1}, dist={distToTarget:F1}, pathRisk={pathRisk:F1}");

                return new PositionScore
                {
                    Node = node,
                    CanStand = true,
                    DistanceScore = 100f - distToTarget,
                    PathRiskScore = pathRisk
                };
            }

            return null;
        }

        /// <summary>
        /// ★ v3.9.42: 경로 위에서 주어진 위치에 가장 가까운 노드 인덱스 찾기
        /// </summary>
        private static int FindNearestNodeOnPath(Vector3 position, List<GraphNode> path)
        {
            int bestIdx = -1;
            float bestDist = float.MaxValue;

            // 경로 전반부만 탐색 (현재 위치는 경로 시작 부분에 있을 것)
            int searchLimit = Math.Min(path.Count, path.Count / 2 + 5);
            for (int i = 0; i < searchLimit; i++)
            {
                var node = path[i] as CustomGridNodeBase;
                if (node == null) continue;

                float dist = Vector3.Distance(position, node.Vector3Position);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }

            // 2타일(2.7m) 이내여야 유효한 매칭
            return bestDist < 2.7f ? bestIdx : -1;
        }

        #endregion
    }
}
