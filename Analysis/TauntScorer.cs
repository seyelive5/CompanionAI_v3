using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components.Patterns;
using Kingmaker.Utility;
using Kingmaker.Pathfinding;
using Kingmaker.View.Covers;
using UnityEngine;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Data;
using CompanionAI_v3.Settings;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Analysis
{
    /// <summary>
    /// ★ v3.1.25: 스마트 도발 스코어링 시스템
    /// - 아군 타겟팅 적 탐지
    /// - 이동 후 도발 타당성 평가
    /// - AOE 도발 범위 계산
    /// </summary>
    public static class TauntScorer
    {
        #region Taunt Option

        /// <summary>
        /// 도발 옵션 (현재 위치 또는 이동 후 도발)
        /// </summary>
        public class TauntOption
        {
            public AbilityData Ability { get; set; }
            public Vector3 Position { get; set; }              // 캐스터 이동 위치
            public Vector3 TargetPoint { get; set; }           // ★ v3.1.26: 실제 시전 타겟 위치 (적 중심점)
            public bool RequiresMove { get; set; }
            public float MoveCost { get; set; }
            public int EnemiesAffected { get; set; }
            public int EnemiesTargetingAllies { get; set; }
            public float Score { get; set; }
            public List<BaseUnitEntity> AffectedEnemies { get; set; } = new List<BaseUnitEntity>();

            // ★ v3.8.20: AllyTarget 도발 (FightMe 등) 지원
            public BaseUnitEntity TargetAlly { get; set; }     // 아군 타겟 도발 시 보호 대상 아군
            public bool IsAllyTargetTaunt { get; set; }        // 아군 타겟 도발 여부
        }

        #endregion

        #region Scoring Weights

        // 스코어링 가중치
        private const float WEIGHT_ENEMY_TARGETING_ALLY = 100f;  // 아군 타겟팅 적 도발 (최우선)
        private const float WEIGHT_ENEMY_HIT = 30f;              // 일반 적 도발
        private const float WEIGHT_MOVE_PENALTY = -10f;          // 이동 비용 (MP당)
        private const float WEIGHT_DISTANCE_PENALTY = -2f;       // 거리 비용 (m당)
        // ★ v3.9.18: 턴 순서 기반 도발 가치
        // 곧 행동할 적 도발 = 그 적의 공격을 탱크에게 강제 (높은 가치)
        // 이미 행동한 적 도발 = 이번 라운드 효과 없음 (낭비)
        private const float WEIGHT_TURN_URGENCY_MAX = 40f;       // 다음 행동 적 도발 보너스 (최대)
        private const float WEIGHT_TURN_ALREADY_ACTED = -20f;    // 이미 행동한 적 도발 페널티
        // Phase 4-full: squishy 아군 위협 가중. EnemyTargetingMap.GetSquishyThreatScore (0~1.3) × 50 = +0~65 / 적.
        //   기존 WEIGHT_ENEMY_TARGETING_ALLY (100) 는 binary — squishy↔Tank 차별 없음.
        //   이걸로 "약적이 Cassia 위협" > "강적이 Tank 위협" 차별화.
        private const float WEIGHT_SQUISHY_THREAT_TAUNT = 50f;

        #endregion

        #region Main API

        /// <summary>
        /// 모든 도발 옵션 평가 (현재 위치 + 이동 가능 위치)
        /// </summary>
        public static List<TauntOption> EvaluateAllTauntOptions(
            Situation situation,
            List<AbilityData> tauntAbilities,
            float availableMP)
        {
            var options = new List<TauntOption>();
            if (situation?.Unit == null || tauntAbilities == null || tauntAbilities.Count == 0)
                return options;

            var tank = situation.Unit;

            // 아군 타겟팅 중인 적 목록
            var enemiesTargetingAllies = CombatAPI.GetEnemiesTargetingAllies(
                tank, situation.Allies, situation.Enemies);

            foreach (var taunt in tauntAbilities)
            {
                if (taunt == null) continue;

                // ★ v3.8.20: AllyTarget 도발 감지 (FightMe 등)
                // CanTargetFriends=true, CanTargetEnemies=false, CanTargetSelf=false
                bool isAllyTargetTaunt = taunt.Blueprint?.CanTargetFriends == true &&
                                         taunt.Blueprint?.CanTargetEnemies == false &&
                                         taunt.Blueprint?.CanTargetSelf == false;

                if (isAllyTargetTaunt)
                {
                    // ★ v3.8.20: AllyTarget 도발은 별도 평가 (아군 보호 기반)
                    var allyTauntOption = EvaluateAllyTargetTaunt(situation, taunt);
                    if (allyTauntOption != null)
                    {
                        options.Add(allyTauntOption);
                        Log.Analysis.Debug($"[TauntScorer] AllyTarget taunt {taunt.Name}: " +
                            $"protectAlly={allyTauntOption.TargetAlly?.CharacterName}, " +
                            $"enemies={allyTauntOption.EnemiesAffected}, score={allyTauntOption.Score:F0}");
                    }
                    continue;  // AllyTarget은 위치 이동 평가 스킵
                }

                // ★ v3.1.26: 패턴 정보 완전 조회
                var patternInfo = CombatAPI.GetPatternInfo(taunt);
                bool isAoE = CombatAPI.IsPointTargetAbility(taunt);
                // ★ v3.5.98: 타일 단위 사용
                float tauntRange = CombatAPI.GetAbilityRangeInTiles(taunt);
                float aoERadius = patternInfo?.Radius ?? (isAoE ? CombatAPI.GetAoERadius(taunt) : 0f);  // 타일

                // 자기 타겟 도발인 경우 (AOE 효과가 자기 중심)
                bool isSelfTarget = taunt.Blueprint?.CanTargetSelf == true;

                // ★ v3.1.26: Range=Touch 확인 (캐스터 인접 위치만 타겟 가능)
                bool isTouchRange = taunt.Blueprint?.Range == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityRange.Touch;

                // ★ v3.1.26: 패턴 타입 로깅
                Log.Analysis.Debug($"[TauntScorer] {taunt.Name}: isAoE={isAoE}, radius={aoERadius:F1}, " +
                    $"isSelfTarget={isSelfTarget}, isTouchRange={isTouchRange}, pattern={patternInfo?.Type}");

                // 옵션 1: 현재 위치에서 도발
                var currentOption = EvaluateTauntFromPosition(
                    tank, tank.Position, taunt, isAoE, isSelfTarget, isTouchRange, aoERadius, tauntRange,
                    situation.Enemies, enemiesTargetingAllies, requiresMove: false, moveCost: 0f, situation: situation);
                if (currentOption != null)
                    options.Add(currentOption);

                // 옵션 2: 이동 후 도발 (MP가 있는 경우)
                if (availableMP > 0 && isAoE)  // AOE 도발만 이동 고려 (단일 타겟은 현재 위치에서)
                {
                    var moveOptions = EvaluateTauntWithMovement(
                        tank, taunt, isAoE, isSelfTarget, isTouchRange, aoERadius, tauntRange,
                        situation.Enemies, enemiesTargetingAllies, availableMP, situation);
                    options.AddRange(moveOptions);
                }
            }

            // 점수 순으로 정렬
            return options.OrderByDescending(o => o.Score).ToList();
        }

        /// <summary>
        /// 도발이 가치 있는지 판단 (최소 임계값)
        /// </summary>
        public static bool IsTauntWorthwhile(TauntOption option)
        {
            if (option == null) return false;

            // 아군 타겟팅 적이 있으면 무조건 가치 있음
            if (option.EnemiesTargetingAllies > 0) return true;

            // 이동 필요 없이 2명 이상 도발 가능하면 가치 있음
            if (!option.RequiresMove && option.EnemiesAffected >= 2) return true;

            // 이동해서 3명 이상 도발 가능하면 가치 있음
            if (option.RequiresMove && option.EnemiesAffected >= 3) return true;

            // 이동 없이 1명이라도 도발 가능하고 점수 양수면 가치 있음
            if (!option.RequiresMove && option.EnemiesAffected >= 1 && option.Score > 0) return true;

            return false;
        }

        #endregion

        #region Position Evaluation

        /// <summary>
        /// 특정 위치에서 도발 평가
        /// </summary>
        private static TauntOption EvaluateTauntFromPosition(
            BaseUnitEntity tank,
            Vector3 position,
            AbilityData taunt,
            bool isAoE,
            bool isSelfTarget,
            bool isTouchRange,  // ★ v3.1.27: Touch 범위 여부
            float aoERadius,
            float tauntRange,
            List<BaseUnitEntity> enemies,
            List<BaseUnitEntity> enemiesTargetingAllies,
            bool requiresMove,
            float moveCost,
            Situation situation = null)  // Phase 4-full: SquishyThreat 통합 위해
        {
            var affectedEnemies = new List<BaseUnitEntity>();
            int targetingAlliesCount = 0;

            if (isAoE || isSelfTarget)
            {
                // ★ v3.6.2: AOE/Self 도발 - 타일 단위로 통일 (기본 4타일 ≈ 5.4m)
                float effectiveRadiusTiles = aoERadius > 0 ? aoERadius : 4f;

                // ★ v3.6.24: AOE 중심점 계산 - TargetPoint 기준으로 거리 계산해야 함!
                // isTouchRange인 경우 AOE 중심은 캐스터에서 1.5m 오프셋된 위치
                // isSelfTarget인 경우 AOE 중심은 캐스터 위치
                Vector3 aoeCenterForPrediction = position;
                if (!isSelfTarget && isTouchRange && enemies.Count > 0)
                {
                    // 적들의 중심점 방향으로 1.5m 오프셋 (실제 TargetPoint 계산 로직과 동일)
                    Vector3 sum = Vector3.zero;
                    int validCount = 0;
                    foreach (var e in enemies)
                    {
                        if (e != null && e.IsConscious)
                        {
                            sum += e.Position;
                            validCount++;
                        }
                    }
                    if (validCount > 0)
                    {
                        Vector3 centroid = sum / validCount;
                        Vector3 toEnemies = centroid - position;
                        if (toEnemies.magnitude > 0.1f)
                        {
                            aoeCenterForPrediction = position + toEnemies.normalized * 1.5f;
                        }
                    }
                }

                Log.Analysis.Debug($"[TauntScorer] AOE center for prediction: ({aoeCenterForPrediction.x:F1}, {aoeCenterForPrediction.z:F1}), radius={effectiveRadiusTiles:F1} tiles");

                // ★ v3.9.54: 캐스터 위치의 노드 (LOS 체크용)
                var casterNode = position.GetNearestNodeXZ() as CustomGridNodeBase;

                foreach (var enemy in enemies)
                {
                    if (enemy == null || !enemy.IsConscious) continue;
                    if (CombatAPI.IsTargetInvulnerable(enemy, tank)) continue;
                    // ★ v3.6.24: AOE 중심점에서 거리 계산 (캐스터 위치가 아님!)
                    float distTiles = CombatAPI.MetersToTiles(Vector3.Distance(aoeCenterForPrediction, enemy.Position));
                    if (distTiles <= effectiveRadiusTiles)
                    {
                        // ★ v3.9.54: LOS 체크 — 벽 너머 적은 도발 대상에서 제외
                        // 캐스터에서 적에게 LOS가 없으면 (CoverType.Invisible) 도발 효과 없음
                        if (casterNode != null)
                        {
                            var enemyNode = enemy.Position.GetNearestNodeXZ() as CustomGridNodeBase;
                            if (enemyNode != null)
                            {
                                var los = LosCalculations.GetWarhammerLos(casterNode, tank.SizeRect, enemyNode, enemy.SizeRect);
                                if (los.CoverType == LosCalculations.CoverType.Invisible)
                                {
                                    Log.Analysis.Debug($"[TauntScorer] Enemy {enemy.CharacterName} at {distTiles:F1} tiles — NO LOS (behind wall), skipped");
                                    continue;
                                }
                            }
                        }

                        affectedEnemies.Add(enemy);
                        if (enemiesTargetingAllies.Contains(enemy))
                            targetingAlliesCount++;
                        Log.Analysis.Debug($"[TauntScorer] Enemy in range: {enemy.CharacterName} at {distTiles:F1} tiles");
                    }
                }
            }
            else
            {
                // 단일 타겟 도발: 범위 내 아군 타겟팅 적 우선
                BaseUnitEntity target = null;

                // ★ v3.9.54: LOS 체크 헬퍼 — 벽 뒤 적 제외
                var singleCasterNode = position.GetNearestNodeXZ() as CustomGridNodeBase;
                Func<BaseUnitEntity, bool> hasLosToEnemy = (BaseUnitEntity e) =>
                {
                    // ★ v3.74.0: null 노드 시 차단 (이전: 허용 → 벽 뒤 적에게 도발 시도)
                    if (singleCasterNode == null) return false;
                    var eNode = e.Position.GetNearestNodeXZ() as CustomGridNodeBase;
                    if (eNode == null) return false;
                    var los = LosCalculations.GetWarhammerLos(singleCasterNode, tank.SizeRect, eNode, e.SizeRect);
                    return los.CoverType != LosCalculations.CoverType.Invisible;
                };

                // ★ v3.74.0: 방향성 패턴(Cone/Ray/Sector) 도발은 방향 유효성도 체크
                var tauntPatternInfo = CombatAPI.GetPatternInfo(taunt);
                Func<BaseUnitEntity, bool> isInDirectionalRange = (BaseUnitEntity e) =>
                {
                    if (tauntPatternInfo == null || !tauntPatternInfo.IsValid || !tauntPatternInfo.CanBeDirectional)
                        return true;  // 비방향성 도발은 항상 통과

                    float dirAoERadius = tauntPatternInfo.Radius;
                    if (dirAoERadius <= 0) dirAoERadius = CombatAPI.GetAoERadius(taunt);
                    if (dirAoERadius <= 0) return true;  // 반경 없으면 통과

                    // ★ v3.112.0: Phase E.1 — game-native per-enemy 패턴 조회 (target 이 enemy 별 가변이라 루프 밖 precompute 불가)
                    if (SC.UseNativePattern && taunt != null)
                    {
                        try
                        {
                            var nativePattern = CombatAPI.GetAffectedNodes(taunt, e.Position, position);
                            if (!nativePattern.IsEmpty)
                            {
                                if (Main.IsDebugEnabled)
                                    Log.Analysis.Debug($"[AoESafety][Native] TauntDirRange {taunt.Name}: pattern precomputed (per-enemy)");
                                foreach (var occ in e.GetOccupiedNodes())
                                {
                                    if (occ != null && nativePattern.Contains(occ)) return true;
                                }
                                return false;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Analysis.Warn($"[AoESafety][Native] TauntDirRange precompute failed for {taunt.Name}: {ex.Message}");
                            // legacy 폴백
                        }
                    }

                    Vector3 direction = (e.Position - position).normalized;
                    return CombatAPI.IsUnitInDirectionalAoERange(
                        position, direction, e, dirAoERadius,
                        tauntPatternInfo.Angle > 0 ? tauntPatternInfo.Angle : 90f,
                        tauntPatternInfo.Type ?? Kingmaker.Blueprints.PatternType.Cone);
                };

                // ★ v3.5.98: 1순위: 아군 타겟팅 중인 적 (타일 단위 + LOS 체크)
                // ★ v3.42.0: 면역 적 제외 (무조건적 면역만 체크)
                target = enemiesTargetingAllies
                    .Where(e => e != null && e.IsConscious && !CombatAPI.IsTargetInvulnerable(e, tank))
                    .Where(e => CombatAPI.MetersToTiles(Vector3.Distance(position, e.Position)) <= tauntRange)
                    .Where(isInDirectionalRange)
                    .Where(hasLosToEnemy)
                    .OrderBy(e => Vector3.Distance(position, e.Position))
                    .FirstOrDefault();

                // ★ v3.5.98: 2순위: 가장 가까운 적 (타일 단위 + LOS 체크)
                // ★ v3.42.0: 면역 적 제외 (무조건적 면역만 체크)
                if (target == null)
                {
                    target = enemies
                        .Where(e => e != null && e.IsConscious && !CombatAPI.IsTargetInvulnerable(e, tank))
                        .Where(e => CombatAPI.MetersToTiles(Vector3.Distance(position, e.Position)) <= tauntRange)
                        .Where(isInDirectionalRange)
                        .Where(hasLosToEnemy)
                        .OrderBy(e => Vector3.Distance(position, e.Position))
                        .FirstOrDefault();
                }

                if (target != null)
                {
                    affectedEnemies.Add(target);
                    if (enemiesTargetingAllies.Contains(target))
                        targetingAlliesCount = 1;
                }
            }

            if (affectedEnemies.Count == 0)
                return null;

            // 점수 계산
            float score = 0f;
            score += targetingAlliesCount * WEIGHT_ENEMY_TARGETING_ALLY;
            score += (affectedEnemies.Count - targetingAlliesCount) * WEIGHT_ENEMY_HIT;
            score += moveCost * WEIGHT_MOVE_PENALTY;

            if (requiresMove)
            {
                float moveDistance = Vector3.Distance(tank.Position, position);
                score += moveDistance * WEIGHT_DISTANCE_PENALTY;
            }

            // ★ v3.9.18: 턴 순서 기반 도발 가치 보정
            // 곧 행동할 적 도발 = 그 적의 공격을 탱크로 강제 (가치↑)
            // 이미 행동한 적 도발 = 이번 라운드 효과 없음 (가치↓)
            TargetScorer.RefreshTurnOrderCache(tank);
            float turnOrderBonus = 0f;
            foreach (var enemy in affectedEnemies)
            {
                turnOrderBonus += GetEnemyTauntUrgency(enemy);
            }
            if (Math.Abs(turnOrderBonus) > 0.01f)
            {
                score += turnOrderBonus;
                Log.Analysis.Debug($"[TauntScorer] TurnOrder bonus: {turnOrderBonus:+0;-0} for {affectedEnemies.Count} enemies");
            }

            // Phase 4-full: squishy 위협 가중 — Cassia 위협 적 도발이 Tank 본인 위협 적 도발보다 가치 ↑.
            float squishyThreatBonus = 0f;
            if (situation.TargetingMap != null)
            {
                foreach (var enemy in affectedEnemies)
                {
                    squishyThreatBonus += situation.TargetingMap.GetSquishyThreatScore(enemy) * WEIGHT_SQUISHY_THREAT_TAUNT;
                }
                if (squishyThreatBonus > 0.01f)
                {
                    score += squishyThreatBonus;
                    if (Main.IsDebugEnabled)
                        Log.Analysis.Debug($"[TauntScorer] SquishyThreat bonus: +{squishyThreatBonus:F0} for {affectedEnemies.Count} enemies");
                }
            }

            // ★ v3.6.12: TargetPoint 계산 수정
            // - isSelfTarget=true: 캐스터 위치를 타겟으로
            // - !isSelfTarget: CannotTargetSelf 회피를 위해 적절한 오프셋 적용
            Vector3 targetPoint = position;  // 기본값: 캐스터 위치
            if (!isSelfTarget && affectedEnemies.Count > 0)
            {
                // 영향받는 적들의 중심점 계산
                Vector3 sum = Vector3.zero;
                foreach (var enemy in affectedEnemies)
                {
                    sum += enemy.Position;
                }
                Vector3 centroid = sum / affectedEnemies.Count;

                // ★ v3.6.12: 정규화 전에 방향 유효성 체크
                Vector3 toEnemies = centroid - position;
                float distToCentroid = toEnemies.magnitude;

                // ★ v3.6.12: CannotTargetSelf 방지 - 최소 1.5m 오프셋 보장
                const float MIN_OFFSET = 1.5f;  // CannotTargetSelf 회피를 위한 최소 거리

                if (distToCentroid > 0.1f)  // 유효한 방향이 있음
                {
                    Vector3 direction = toEnemies / distToCentroid;  // 정규화

                    if (isTouchRange || distToCentroid < MIN_OFFSET)
                    {
                        // ★ v3.6.12: Touch 범위이거나 centroid가 너무 가까우면 오프셋 적용
                        targetPoint = position + direction * MIN_OFFSET;
                        Log.Analysis.Debug($"[TauntScorer] TargetPoint: offset ({targetPoint.x:F1}, {targetPoint.z:F1}) - {MIN_OFFSET}m towards enemies");
                    }
                    else
                    {
                        // centroid가 충분히 멀면 그대로 사용
                        targetPoint = centroid;
                        Log.Analysis.Debug($"[TauntScorer] TargetPoint: enemy centroid ({targetPoint.x:F1}, {targetPoint.z:F1})");
                    }
                }
                else
                {
                    // ★ v3.6.12: 방향이 없으면 (캐스터가 적 중심에 있음) 가장 가까운 적 방향으로 오프셋
                    var nearestEnemy = affectedEnemies.OrderBy(e => Vector3.Distance(position, e.Position)).First();
                    Vector3 toNearest = nearestEnemy.Position - position;
                    if (toNearest.sqrMagnitude > 0.01f)
                    {
                        targetPoint = position + toNearest.normalized * MIN_OFFSET;
                    }
                    else
                    {
                        // 완전히 겹쳐있으면 임의 방향
                        targetPoint = position + Vector3.forward * MIN_OFFSET;
                    }
                    Log.Analysis.Debug($"[TauntScorer] TargetPoint: fallback offset ({targetPoint.x:F1}, {targetPoint.z:F1})");
                }
            }

            return new TauntOption
            {
                Ability = taunt,
                Position = position,
                TargetPoint = targetPoint,  // ★ v3.1.26: 실제 시전 위치
                RequiresMove = requiresMove,
                MoveCost = moveCost,
                EnemiesAffected = affectedEnemies.Count,
                EnemiesTargetingAllies = targetingAlliesCount,
                Score = score,
                AffectedEnemies = affectedEnemies
            };
        }

        /// <summary>
        /// 이동 후 도발 옵션 평가 (이동 가능한 모든 타일)
        /// </summary>
        private static List<TauntOption> EvaluateTauntWithMovement(
            BaseUnitEntity tank,
            AbilityData taunt,
            bool isAoE,
            bool isSelfTarget,
            bool isTouchRange,  // ★ v3.1.27: Touch 범위 여부
            float aoERadius,
            float tauntRange,
            List<BaseUnitEntity> enemies,
            List<BaseUnitEntity> enemiesTargetingAllies,
            float availableMP,
            Situation situation = null)  // Phase 4-full: SquishyThreat 통합 위해
        {
            var options = new List<TauntOption>();

            try
            {
                // 이동 가능한 모든 타일 조회
                var reachableTiles = MovementAPI.FindAllReachableTilesSync(tank, availableMP);
                if (reachableTiles == null || reachableTiles.Count == 0)
                    return options;

                // 샘플링: 너무 많으면 간격으로 샘플링 (성능 최적화)
                var tileList = reachableTiles.ToList();
                int sampleInterval = tileList.Count > 50 ? Math.Max(1, tileList.Count / 30) : 1;

                for (int i = 0; i < tileList.Count; i += sampleInterval)
                {
                    var kvp = tileList[i];
                    var node = kvp.Key as CustomGridNodeBase;
                    var cell = kvp.Value;
                    if (node == null || !cell.IsCanStand) continue;

                    Vector3 tilePosition = node.Vector3Position;
                    float moveCost = cell.Length;  // 이 타일까지 이동 비용

                    var option = EvaluateTauntFromPosition(
                        tank, tilePosition, taunt, isAoE, isSelfTarget, isTouchRange, aoERadius, tauntRange,
                        enemies, enemiesTargetingAllies, requiresMove: true, moveCost: moveCost, situation: situation);

                    if (option != null && option.Score > 0)
                        options.Add(option);
                }
            }
            catch (Exception ex)
            {
                Log.Analysis.Error(ex, $"[TauntScorer] Error evaluating movement options");
            }

            return options;
        }

        #endregion

        #region AllyTarget Taunt Evaluation

        /// <summary>
        /// ★ v3.8.20: AllyTarget 도발 평가 (FightMe 등)
        /// 아군 주변 적을 도발하는 능력 - 보호가 필요한 아군을 찾아 타겟팅
        /// </summary>
        private static TauntOption EvaluateAllyTargetTaunt(Situation situation, AbilityData taunt)
        {
            if (situation.Allies == null || situation.Allies.Count == 0)
                return null;

            var tank = situation.Unit;
            float tauntRange = CombatAPI.GetAbilityRangeInTiles(taunt);

            // ★ v3.9.18: 턴 순서 캐시 갱신 (GetAllyThreatUrgency에서 사용)
            TargetScorer.RefreshTurnOrderCache(tank);

            // 패턴 정보에서 AOE 반경 추출
            var patternInfo = CombatAPI.GetPatternInfo(taunt);
            float aoERadius = patternInfo?.Radius ?? 3f;  // 기본 3타일

            BaseUnitEntity bestAlly = null;
            float bestScore = 0f;
            int bestEnemyCount = 0;
            int bestTargetingAlliesCount = 0;
            var bestAffectedEnemies = new List<BaseUnitEntity>();

            foreach (var ally in situation.Allies)
            {
                // 자기 자신 제외 (CanTargetSelf=false)
                if (ally == tank) continue;
                if (ally == null || !ally.IsConscious) continue;

                // 범위 체크 (Tank에서 아군까지 거리)
                float distToAllyTiles = CombatCache.GetDistanceInTiles(tank, ally);
                if (distToAllyTiles > tauntRange)
                {
                    Log.Analysis.Debug($"[TauntScorer] AllyTarget: {ally.CharacterName} out of range ({distToAllyTiles:F1} > {tauntRange:F1} tiles)");
                    continue;
                }

                // 아군 주변 적 계산 (AOE 반경 내)
                var nearbyEnemies = new List<BaseUnitEntity>();
                int targetingAlliesCount = 0;

                foreach (var enemy in situation.Enemies)
                {
                    if (enemy == null || !enemy.IsConscious) continue;

                    float distToAlly = CombatCache.GetDistanceInTiles(ally, enemy);
                    if (distToAlly <= aoERadius)
                    {
                        nearbyEnemies.Add(enemy);

                        // 이 적이 아군(ally 포함)을 타겟팅 중인지 확인
                        if (situation.Allies.Any(a => a != null && CombatAPI.IsTargeting(enemy, a)))
                            targetingAlliesCount++;
                    }
                }

                if (nearbyEnemies.Count == 0)
                {
                    Log.Analysis.Debug($"[TauntScorer] AllyTarget: {ally.CharacterName} has no nearby enemies");
                    continue;
                }

                // 점수 계산
                // - 아군 타겟팅 적 수 × 100
                // - 일반 적 수 × 30
                // - HP 낮은 아군 보너스 (최대 50점)
                // - ★ v3.9.18: 곧 행동할 적이 근처에 있으면 보호 긴급도↑
                float score = targetingAlliesCount * WEIGHT_ENEMY_TARGETING_ALLY;
                score += (nearbyEnemies.Count - targetingAlliesCount) * WEIGHT_ENEMY_HIT;
                score += (1f - CombatCache.GetHPPercent(ally)) * 50f;  // HP 0%면 50점 추가

                // ★ v3.9.18: 턴 순서 기반 보호 긴급도
                float threatUrgency = GetAllyThreatUrgency(ally, nearbyEnemies);
                if (Math.Abs(threatUrgency) > 0.01f)
                    score += threatUrgency;

                // Phase 4-full: nearbyEnemies 의 squishy 위협 합산 — ally 가 squishy 면 가중 ↑.
                float squishyBonus = 0f;
                if (situation.TargetingMap != null)
                {
                    foreach (var enemy in nearbyEnemies)
                        squishyBonus += situation.TargetingMap.GetSquishyThreatScore(enemy) * WEIGHT_SQUISHY_THREAT_TAUNT;
                    if (squishyBonus > 0.01f) score += squishyBonus;
                }

                Log.Analysis.Debug($"[TauntScorer] AllyTarget: {ally.CharacterName} - " +
                    $"enemies={nearbyEnemies.Count}, targetingAllies={targetingAlliesCount}, " +
                    $"HP={CombatCache.GetHPPercent(ally):P0}, turnThreat={threatUrgency:+0;-0}, squishy={squishyBonus:+0;-0}, score={score:F0}");

                if (score > bestScore)
                {
                    bestScore = score;
                    bestAlly = ally;
                    bestEnemyCount = nearbyEnemies.Count;
                    bestTargetingAlliesCount = targetingAlliesCount;
                    bestAffectedEnemies = nearbyEnemies;
                }
            }

            if (bestAlly == null)
                return null;

            // AP 체크
            float apCost = CombatAPI.GetAbilityAPCost(taunt);
            if (apCost > situation.CurrentAP)
                return null;

            // 사용 가능 여부 확인
            var target = new TargetWrapper(bestAlly);
            string reason;
            if (!CombatAPI.CanUseAbilityOn(taunt, target, out reason))
            {
                Log.Analysis.Debug($"[TauntScorer] AllyTarget: Cannot use {taunt.Name} on {bestAlly.CharacterName} - {reason}");
                return null;
            }

            return new TauntOption
            {
                Ability = taunt,
                Position = tank.Position,
                TargetPoint = bestAlly.Position,  // 아군 위치
                RequiresMove = false,
                MoveCost = 0f,
                EnemiesAffected = bestEnemyCount,
                EnemiesTargetingAllies = bestTargetingAlliesCount,
                Score = bestScore,
                AffectedEnemies = bestAffectedEnemies,
                TargetAlly = bestAlly,
                IsAllyTargetTaunt = true
            };
        }

        #endregion

        #region Turn Order Helpers (★ v3.9.18)

        /// <summary>
        /// ★ v3.9.18: 도발 대상 적의 턴 순서 기반 긴급도
        /// - 곧 행동할 적: +40 (1번째) ~ +0 (5번째 이후) — 도발로 공격 방향 강제
        /// - 이미 행동한 적: -20 — 이번 라운드 도발 효과 없음
        /// </summary>
        private static float GetEnemyTauntUrgency(BaseUnitEntity enemy)
        {
            try
            {
                // 이미 행동한 적 = 이번 라운드 도발 가치 낮음
                if (enemy.Initiative?.ActedThisRound == true)
                    return WEIGHT_TURN_ALREADY_ACTED;

                var turnOrder = TargetScorer._cachedTurnOrder;
                if (turnOrder == null || turnOrder.Count == 0)
                    return 0f;

                int position = turnOrder.IndexOf(enemy);
                if (position < 0) return 0f;

                // 가까울수록 높은 보너스: 0=+40, 1=+30, 2=+20, 3=+10, 4+=0
                float bonus = Math.Max(0f, WEIGHT_TURN_URGENCY_MAX - position * 10f);
                return bonus;
            }
            catch
            {
                return 0f;
            }
        }

        /// <summary>
        /// ★ v3.9.18: 아군 주변 적의 턴 순서 기반 위험도 합산
        /// 곧 행동할 적이 많을수록 이 아군을 보호해야 할 긴급도↑
        /// </summary>
        private static float GetAllyThreatUrgency(BaseUnitEntity ally, List<BaseUnitEntity> nearbyEnemies)
        {
            if (nearbyEnemies == null || nearbyEnemies.Count == 0)
                return 0f;

            float totalUrgency = 0f;
            foreach (var enemy in nearbyEnemies)
            {
                totalUrgency += GetEnemyTauntUrgency(enemy);
            }
            return totalUrgency;
        }

        #endregion
    }
}
