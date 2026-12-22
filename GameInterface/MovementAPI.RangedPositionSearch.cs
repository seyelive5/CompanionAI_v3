using System;
using System.Collections.Generic;
using System.Diagnostics;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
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
        // 여러 프레임에 나눠 계산하다 만 탐색. 같은 조건으로 다시 요청되면 처음부터가 아니라 이어서 끝낸다.
        private static RangedPositionSearch _pendingRangedSearch;

        /// <summary>
        /// 원거리 공격 위치 탐색을 시작한다. 이미 끝난 같은 탐색이 있으면 그 결과를, 진행 중이면 그 탐색을 돌려준다.
        /// predictedMP 가 0 이면 현재 MP 로 갈 수 있는 곳을 본다.
        /// </summary>
        public static RangedPositionSearch BeginRangedSearch(
            BaseUnitEntity unit,
            List<BaseUnitEntity> enemies,
            float weaponRange,
            float minSafeDistance,
            float predictedMP,
            AIRole role,
            Vector3? lastMoveOrigin,
            Situation situation)
        {
            // "예상 MP 없음"과 "예상 MP = 현재 MP"는 같은 탐색이므로 키도 같아야 한다.
            float mp = predictedMP > 0f ? predictedMP : unit?.CombatState?.ActionPointsBlue ?? 0f;
            var key = new BestPositionKey
            {
                UnitId = unit?.GetHashCode() ?? 0,
                EnemiesHash = ComputeEnemiesContentHash(enemies),
                WeaponRangeQ = (int)(weaponRange * 100),
                MinSafeDistQ = (int)(minSafeDistance * 100),
                PredictedMPQ = (int)(mp * 100),
                Role = (int)role,
                LastMoveOriginQ = lastMoveOrigin.HasValue
                    ? ((int)(lastMoveOrigin.Value.x * 100)) ^ (((int)(lastMoveOrigin.Value.z * 100)) << 16)
                    : 0,
                SituationId = situation?.GetHashCode() ?? 0
            };

            if (FindRangedCache.TryGetValue(key, out var cached))
            {
                FindRangedCacheHits++;
                return RangedPositionSearch.FromResult(cached.Result?.Clone());
            }
            if (_pendingRangedSearch != null && _pendingRangedSearch.Key.Equals(key)) return _pendingRangedSearch;

            FindRangedCacheMisses++;
            _pendingRangedSearch = new RangedPositionSearch(
                key, unit, enemies, weaponRange, minSafeDistance, mp, role, lastMoveOrigin, situation);
            return _pendingRangedSearch;
        }

        /// <summary>칸 평가가 시야만으로 센 적 수와 공격 점수를, 실제로 공격할 수 있는 적 기준으로 바꾼다.</summary>
        private static void ReplaceVisibleWithHittable(
            PositionScore score, BaseUnitEntity unit, List<BaseUnitEntity> enemies,
            AbilityData primaryAttack, List<BaseUnitEntity> allies, List<BaseUnitEntity> hittable = null)
        {
            // 시야가 닿는 적이 없으면 공격 검사도 모두 실패한다.
            int visibleCount = score.HittableEnemyCount;
            if (visibleCount <= 0) return;

            score.HittableEnemyCount = CombatAPI.CountHittableEnemiesFromPosition(
                unit, score.Node, enemies, primaryAttack, allies, hittableEnemies: hittable, logBlocked: false);
            if (score.HittableEnemyCount != visibleCount)
                score.AttackScore = (score.HasLosToEnemy ? 20f : 0f) + GetHittableBonus(score.HittableEnemyCount);
        }

        /// <summary>
        /// 원거리 공격 위치 탐색 한 건. 후보 칸 평가와 후처리를 모두 시간 예산 단위로 나눠 진행할 수 있으며,
        /// 칸끼리 독립적으로 계산하므로 나눠도 결과는 같다.
        /// </summary>
        public sealed class RangedPositionSearch
        {
            private const float KILL_OPPORTUNITY_VALUE = 15f;
            private const float PRIORITY_TARGET_VALUE = 25f;
            private const float AOE_EXTRA_HIT_VALUE = 12f;
            private const int AOE_AIM_CANDIDATES = 3;

            private readonly BaseUnitEntity unit;
            private readonly List<BaseUnitEntity> enemies;
            private readonly float weaponRange;
            private readonly float minSafeDistance;
            private readonly float predictedMP;
            private readonly AIRole role;
            private readonly Vector3? lastMoveOrigin;
            private readonly Situation situation;

            private Dictionary<GraphNode, WarhammerPathAiCell> tiles;
            private EvalState evaluation;
            private List<PositionScore> scores;
            private int nextScore;

            // 위치와 무관한 값은 탐색당 한 번만 구한다
            private AbilityData primaryAttack;
            private bool isScatter;
            private bool isMelee;
            private int maxKillsThisTurn;
            private List<BaseUnitEntity> allies;
            private List<RangedAoE> rangedAoEs;
            private readonly Dictionary<BaseUnitEntity, float> killChanceIfHit = new Dictionary<BaseUnitEntity, float>();
            private readonly List<BaseUnitEntity> hittable = new List<BaseUnitEntity>();
            private readonly List<BaseUnitEntity> aimCandidates = new List<BaseUnitEntity>();
            private readonly List<float> killProbabilities = new List<float>();

            private long evaluationTicks;
            private long scoringTicks;
            private long aoeTicks;
            private long longestStepTicks;
            private int steps;
            private int lastStepFrame = -1;

            private struct RangedAoE
            {
                public AbilityData Ability;
                public float ReachTiles;
            }

            internal BestPositionKey Key { get; }
            internal BaseUnitEntity Unit => unit;
            public bool Done { get; private set; }

            /// <summary>끝나기 전에 캐시가 비워졌거나 다른 탐색으로 바뀌어 더 진행할 의미가 없는가.</summary>
            public bool IsDiscarded => !Done && !ReferenceEquals(_pendingRangedSearch, this);

            private PositionScore Best { get; set; }

            internal RangedPositionSearch(
                BestPositionKey key, BaseUnitEntity unit, List<BaseUnitEntity> enemies, float weaponRange,
                float minSafeDistance, float predictedMP, AIRole role, Vector3? lastMoveOrigin, Situation situation)
            {
                Key = key;
                this.unit = unit;
                this.enemies = enemies;
                this.weaponRange = weaponRange;
                this.minSafeDistance = minSafeDistance;
                this.predictedMP = predictedMP;
                this.role = role;
                this.lastMoveOrigin = lastMoveOrigin;
                this.situation = situation;
            }

            private RangedPositionSearch(PositionScore result)
            {
                Best = result;
                Done = true;
            }

            internal static RangedPositionSearch FromResult(PositionScore result) => new RangedPositionSearch(result);

            /// <summary>남은 계산을 모두 끝내고 결과를 돌려준다. 갈 만한 곳이 없으면 null.</summary>
            public PositionScore Complete()
            {
                while (!Step(float.MaxValue)) { }
                return Best?.Clone();
            }

            /// <summary>이번 화면 프레임에 아직 계산하지 않았으면 budgetMs 만큼 계산한다. 탐색이 끝났으면 true.</summary>
            public bool StepOncePerFrame(float budgetMs)
            {
                if (Done || lastStepFrame == Time.frameCount) return Done;
                lastStepFrame = Time.frameCount;
                return Step(budgetMs);
            }

            /// <summary>budgetMs 만큼 계산한다. 탐색이 끝났으면 true.</summary>
            private bool Step(float budgetMs)
            {
                if (Done) return true;

                long start = Stopwatch.GetTimestamp();
                bool finished = Advance(start, budgetMs);
                steps++;
                longestStepTicks = Math.Max(longestStepTicks, Stopwatch.GetTimestamp() - start);
                if (finished) Finish();
                return finished;
            }

            private bool Advance(long start, float budgetMs)
            {
                if (scores == null)
                {
                    if (evaluation == null && !BeginTileEvaluation()) return true;
                    bool evaluated = EvaluateAllPositionsIncrementalStep(evaluation, budgetMs);
                    evaluationTicks += Stopwatch.GetTimestamp() - start;
                    if (!evaluated) return false;

                    scores = evaluation.Result;
                    PrepareAttackData();
                }

                double budgetTicks = budgetMs * (double)Stopwatch.Frequency / 1000.0;
                long scoringStart = Stopwatch.GetTimestamp();
                while (nextScore < scores.Count && Stopwatch.GetTimestamp() - start < budgetTicks)
                    ApplyAttackScores(scores[nextScore++]);
                scoringTicks += Stopwatch.GetTimestamp() - scoringStart;

                if (nextScore < scores.Count) return false;
                Best = SelectBest();
                return true;
            }

            private void Finish()
            {
                Done = true;
                // 도중에 유닛이 움직여 캐시가 비워졌다면 이 탐색은 이미 버려졌으므로 저장하지 않는다.
                if (ReferenceEquals(_pendingRangedSearch, this))
                {
                    _pendingRangedSearch = null;
                    FindRangedCache[Key] = new BestPositionCacheEntry { Result = Best?.Clone() };
                }

                double toMs = 1000.0 / Stopwatch.Frequency;
                Log.Engine.Info($"[Perf] RangedPositionSearch: unit={unit?.CharacterName}, tiles={scores?.Count ?? 0}, enemies={enemies?.Count ?? 0}, " +
                    $"eval={evaluationTicks * toMs:F0}ms, scoring={scoringTicks * toMs:F0}ms (aoe={aoeTicks * toMs:F0}ms), " +
                    $"steps={steps}, longestStep={longestStepTicks * toMs:F0}ms");
            }

            private bool BeginTileEvaluation()
            {
                if (enemies == null || enemies.Count == 0) return false;

                tiles = FindAllReachableTilesWithThreatsSync(unit, predictedMP);
                if (tiles == null || tiles.Count == 0)
                {
                    Log.Engine.Debug($"[MovementAPI] {unit?.CharacterName}: No reachable tiles (predictedMP={predictedMP:F1})");
                    return false;
                }

                // 안전한 곳에 있는 유닛이 피해 구역 안으로 들어가지 않게 한다.
                bool avoidHazardZones = !CombatAPI.IsUnitInHazardZone(unit);
                var candidates = new Dictionary<GraphNode, WarhammerPathAiCell>();
                foreach (var tile in tiles)
                {
                    var node = tile.Value.Node as CustomGridNodeBase;
                    if (node == null || !tile.Value.IsCanStand) continue;
                    if (!BattlefieldGrid.Instance.ValidateNode(unit, node)) continue;
                    if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(node.Vector3Position, unit)) continue;
                    candidates[tile.Key] = tile.Value;
                }

                evaluation = BeginEvaluateAllPositions(
                    unit, candidates, enemies, MovementGoal.RangedAttackPosition, weaponRange, minSafeDistance);
                return true;
            }

            private void PrepareAttackData()
            {
                var preference = CombatAPI.GetRangePreference(unit);
                // 화염방사기처럼 유닛을 직접 겨냥하지 못하는 무기만 있으면 DangerousAoE 까지 넓혀 찾는다.
                primaryAttack = CombatAPI.FindAnyAttackAbility(unit, preference)
                    ?? CombatAPI.FindAnyAttackAbility(unit, preference, includeDangerousAoE: true);
                isScatter = CombatAPI.IsScatterAttack(primaryAttack);
                isMelee = primaryAttack?.IsMelee ?? false;

                if (primaryAttack != null)
                {
                    float cost = Math.Max(0.5f, primaryAttack.CalculateActionPointCost());
                    maxKillsThisTurn = Math.Max(1, (int)Math.Floor(CombatAPI.GetCurrentAP(unit) / cost));
                }

                rangedAoEs = CollectRangedAoEs();
                allies = CombatAPI.GetAllies(unit);
            }

            private List<RangedAoE> CollectRangedAoEs()
            {
                var result = new List<RangedAoE>();
                // 분석기가 공격으로 분류한 것만 센다. 전체 능력에서 고르면 버프 구역·표식까지 "적을 여럿 맞히는 공격"이 된다.
                if (situation?.AvailableAttacks == null) return result;

                foreach (var ability in situation.AvailableAttacks)
                {
                    if (ability == null || ability.IsMelee) continue;
                    if (!ability.IsAOE && !CombatAPI.IsBurstAttack(ability) && !CombatAPI.IsScatterAttack(ability)) continue;
                    if (CombatAPI.GetAoETargetType(ability) == TargetType.Ally) continue;

                    // 시전자에서 뻗어 나가는 패턴은 무기 사거리가 아니라 패턴 길이만큼만 닿는다.
                    // 모양이 부채꼴·직선이어도 조준점에 놓이는 패턴은 사거리로 거르고, 실제 적중은 패턴 계산에 맡긴다.
                    var pattern = CombatAPI.GetPatternInfo(ability);
                    bool directional = pattern != null && pattern.Radius > 0f && pattern.IsDirectional;
                    result.Add(new RangedAoE
                    {
                        Ability = ability,
                        ReachTiles = directional ? pattern.Radius : CombatAPI.GetAbilityRangeInTiles(ability)
                    });
                }
                return result;
            }

            private void ApplyAttackScores(PositionScore score)
            {
                score.ThreatScore += CalculateThreatScore(unit, score.Node);
                score.AllyClusterPenalty = CalculateAllyClusterPenalty(score.Position, unit);
                score.PathRiskScore = tiles.TryGetValue(score.Node, out var tile)
                    ? EvaluatePathRiskAi(unit, unit.Position, score.Node, tile)
                    : EvaluatePathRiskSimple(unit, unit.Position, score.Position);
                score.HitChanceBonus = CalculateHitChanceBonus(
                    score.Position, enemies, weaponRange, isScatter, isMelee, unit, primaryAttack);

                float flanking = 0f;
                foreach (var enemy in enemies)
                {
                    if (enemy == null || enemy.LifeState.IsDead) continue;
                    flanking += CombatAPI.GetFlankingBonus(enemy, score.Position);
                }
                score.FlankingScore = flanking * SC.FlankingPositionBonus;

                ApplyHittableScores(score);
                ApplyBlackboardScores(score, score.Position, role);  // 공격 가능 수와 공격 점수를 읽으므로 그 뒤에
                ApplyProtectionScores(score);

                long aoeStart = Stopwatch.GetTimestamp();
                ApplyAoECoverage(score);
                aoeTicks += Stopwatch.GetTimestamp() - aoeStart;

                // 이전 위치 근처로 되돌아가는 진동 방지
                if (lastMoveOrigin.HasValue
                    && CombatAPI.MetersToTiles(Vector3.Distance(score.Position, lastMoveOrigin.Value)) < 2f)
                    score.OscillationPenalty = 15f;
            }

            /// <summary>실제로 공격할 수 있는 적을 세고, 마무리 가능성과 우선 대상 점수를 더한다.</summary>
            private void ApplyHittableScores(PositionScore score)
            {
                hittable.Clear();
                ReplaceVisibleWithHittable(score, unit, enemies, primaryAttack, allies, hittable);
                if (hittable.Count == 0 || primaryAttack == null) return;

                int priorityTargets = 0;
                killProbabilities.Clear();
                foreach (var enemy in hittable)
                {
                    if (CombatAPI.IsPriorityTargetFor(enemy, unit)) priorityTargets++;

                    float killIfHit = GetKillChanceIfHit(enemy);
                    if (killIfHit <= 0f) continue;
                    var hit = CombatAPI.GetHitChanceFromPosition(primaryAttack, unit, score.Position, enemy);
                    if (hit != null && hit.HitChance > 0)
                        killProbabilities.Add(Math.Min(1f, hit.HitChance / 100f) * killIfHit);
                }
                score.PriorityTargetBonus = priorityTargets * PRIORITY_TARGET_VALUE;

                // 한 턴에 할 수 있는 공격 횟수만큼만 마무리로 친다.
                killProbabilities.Sort();
                float expectedKills = 0f;
                for (int i = 0; i < killProbabilities.Count && i < maxKillsThisTurn; i++)
                    expectedKills += killProbabilities[killProbabilities.Count - 1 - i];
                score.LowHPTargetBonus = KILL_OPPORTUNITY_VALUE * expectedKills;
            }

            /// <summary>맞았을 때 한 번에 쓰러뜨릴 확률. 피해 예측은 시전 위치와 무관하게 계산되므로 적마다 한 번만 구한다.</summary>
            private float GetKillChanceIfHit(BaseUnitEntity enemy)
            {
                if (killChanceIfHit.TryGetValue(enemy, out float chance)) return chance;

                var (minDamage, maxDamage, _) = CombatAPI.GetDamagePrediction(primaryAttack, enemy);
                int hp = enemy.Health?.HitPointsLeft ?? 100;
                if (maxDamage <= 0 || hp <= 0 || maxDamage < hp) chance = 0f;
                else if (minDamage >= hp) chance = 1f;
                else chance = (maxDamage - hp) / Math.Max(1f, maxDamage - minDamage);

                killChanceIfHit[enemy] = chance;
                return chance;
            }

            private void ApplyProtectionScores(PositionScore score)
            {
                // 게임이 정한 경호 대상이 있으면 그 곁을 선호한다.
                var defendant = unit.GetOptional<Kingmaker.UnitLogic.Parts.UnitPartBodyGuard>()?.Defendant;
                if (defendant != null && !defendant.LifeState.IsDead)
                {
                    float distTiles = CombatAPI.MetersToTiles(Vector3.Distance(score.Position, defendant.Position));
                    score.BodyGuardBonus = distTiles < 1f ? 30f : Math.Min(30f, 30f / distTiles);
                }

                // 탱커는 위협받는 약한 아군의 곁도 선호한다.
                if (role == AIRole.Tank && situation?.TargetingMap != null && situation.CombatantAllies != null)
                {
                    float bonus = 0f;
                    foreach (var ally in situation.CombatantAllies)
                    {
                        if (ally == null || ally == unit || !ally.IsConscious) continue;
                        float vuln = situation.TargetingMap.GetAllyVulnerability(ally);
                        if (vuln < 0.7f) continue;  // squishy 만 보호 대상

                        // 이 ally 에게 가장 큰 위협
                        float maxThreat = 0f;
                        if (situation.Enemies != null)
                        {
                            foreach (var enemy in situation.Enemies)
                            {
                                if (enemy == null || !enemy.IsConscious) continue;
                                float t = situation.TargetingMap.GetThreatScore(enemy, ally);
                                if (t > maxThreat) maxThreat = t;
                            }
                        }
                        if (maxThreat < 0.3f) continue;  // 위협 약하면 protect 무의미

                        float distTiles = CombatAPI.MetersToTiles(Vector3.Distance(score.Position, ally.Position));
                        if (distTiles > 4f) continue;  // 너무 멀면 protect 불가
                        float proximity = 1f - distTiles / 4f;
                        bonus += proximity * vuln * maxThreat * 30f;
                    }
                    score.AllyProtectionBonus = bonus;
                }
            }

            /// <summary>
            /// 원거리 광역기가 이 자리에서 한 번에 맞힐 수 있는 적 수. 가까운 적 몇 명을 조준점으로 시험한다.
            /// 무기 사격과 사거리·시야 조건이 달라 공격 가능한 적이 없는 자리에서도 계산한다.
            /// </summary>
            private void ApplyAoECoverage(PositionScore score)
            {
                if (rangedAoEs.Count == 0) return;

                aimCandidates.Clear();
                foreach (var enemy in enemies)
                    if (enemy != null && !enemy.LifeState.IsDead) aimCandidates.Add(enemy);
                if (aimCandidates.Count == 0) return;

                aimCandidates.Sort((a, b) =>
                    Vector3.Distance(score.Position, a.Position).CompareTo(Vector3.Distance(score.Position, b.Position)));

                int blockedAbilities = 0;
                foreach (var aoe in rangedAoEs)
                {
                    int hits = CountSafeHits(aoe, score.Position, out bool blocked);
                    if (blocked) blockedAbilities++;
                    if (hits <= score.BestAoeSplash) continue;
                    score.BestAoeSplash = hits;
                    score.BestAoeAbility = aoe.Ability;
                }

                if (score.BestAoeSplash >= 2) score.AoeHitCountBonus = (score.BestAoeSplash - 1) * AOE_EXTRA_HIT_VALUE;
                score.AoeUnsafeBlockedCount = blockedAbilities;

                // 광역기가 모두 아군에 막히는 자리는 단발 사격만 남으므로 마무리 가치를 낮춘다.
                if (blockedAbilities == rangedAoEs.Count) score.LowHPTargetBonus *= 0.5f;
            }

            /// <param name="blocked">닿는 조준점은 있지만 모두 아군이 말려드는 경우 true.</param>
            private int CountSafeHits(RangedAoE aoe, Vector3 position, out bool blocked)
            {
                int best = 0;
                bool anySafe = false;
                bool anyInReach = false;
                for (int i = 0; i < aimCandidates.Count && i < AOE_AIM_CANDIDATES; i++)
                {
                    var aim = aimCandidates[i];
                    if (CombatAPI.GetDistanceInTiles(position, aim) > aoe.ReachTiles) continue;
                    anyInReach = true;

                    // 게임의 패턴 계산이 비싸므로 적 수 세기와 아군 안전 검사가 한 번 구한 패턴을 함께 쓴다.
                    var pattern = CombatAPI.GetAffectedNodes(aoe.Ability, aim.Position, position);
                    int hits = CombatAPI.CountEnemiesInPattern(pattern, enemies);
                    if (anySafe && hits <= best) continue;
                    if (allies != null && !CombatHelpers.IsAttackSafeForTargetFromPosition(
                            aoe.Ability, position, unit, aim, allies, pattern, logBlocked: false)) continue;

                    anySafe = true;
                    best = Math.Max(best, hits);
                }
                blocked = anyInReach && !anySafe;
                return best;
            }

            /// <summary>
            /// 공격 가능하고 거리가 알맞은 자리 → 공격만 가능한 자리 → 시야만 닿는 자리 순으로 고른다.
            /// </summary>
            private PositionScore SelectBest()
            {
                string selectedBy = "none";
                // Tier 1: hittable-optimal (DistanceScore >= 20) OR hittable-safe (HideFullRatio >= 0.8 + DistanceScore > 0).
                // hide-safe 분기: 거리 점수만 부족한 안전한 자리를 두고 노출된 자리를 고르지 않게 한다.
                const float HIDE_SAFE_RATIO = 0.8f;  // 80% 적이 ≥Full LOS 차단되는 자리 = 안전
                var best = CollectionHelper.MaxByWhere(scores,
                    s => s.CanStand && s.HittableEnemyCount > 0
                         && (s.DistanceScore >= 20f
                             || (s.HideFullRatio >= HIDE_SAFE_RATIO && s.DistanceScore > 0f)),
                    s => s.TotalScore);
                if (best != null)
                    selectedBy = best.DistanceScore >= 20f ? "hittable-optimal" : "hittable-safe";

                if (best == null)
                {
                    best = CollectionHelper.MaxByWhere(scores,
                        s => s.CanStand && s.HittableEnemyCount > 0 && s.DistanceScore > 0f,
                        s => s.TotalScore);
                    if (best != null) selectedBy = "hittable-close";
                }

                // DistanceScore < 0 은 최소 안전 거리 안쪽이라는 뜻이므로 폴백에서도 고르지 않는다.
                if (best == null)
                {
                    best = CollectionHelper.MaxByWhere(scores,
                        s => s.CanStand && s.HittableEnemyCount > 0 && s.DistanceScore >= 0f,
                        s => s.TotalScore);
                    if (best != null) selectedBy = "hittable-risky";
                }

                // 공격 가능 위치 없으면 기존 LOS 기반 폴백 (접근 이동용)
                if (best == null)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No hittable position found, fallback to LOS-based");
                    best = CollectionHelper.MaxByWhere(scores,
                        s => s.CanStand && s.HasLosToEnemy && s.DistanceScore >= 20f,
                        s => s.TotalScore);
                    if (best != null) selectedBy = "los-optimal";
                }

                // LOS 폴백도 MinSafeDistance 준수
                if (best == null)
                {
                    best = CollectionHelper.MaxByWhere(scores,
                        s => s.CanStand && s.HasLosToEnemy && s.DistanceScore >= 0f,
                        s => s.TotalScore);
                    if (best != null) selectedBy = "los-risky";
                }

                if (best != null)
                {
                    BaseUnitEntity nearestEnemy = null;
                    float nearestDist = float.MaxValue;
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        var e = enemies[i];
                        if (e == null || e.LifeState.IsDead) continue;
                        float d = Vector3.Distance(best.Position, e.Position);
                        if (d < nearestDist) { nearestDist = d; nearestEnemy = e; }
                    }
                    float nearestTiles = nearestEnemy != null ? CombatAPI.MetersToTiles(nearestDist) : 0f;
                    Log.Engine.Info($"[MovementAPI] FindRangedAttackPosition: Best=({best.Position.x:F1},{best.Position.z:F1}), score={best.TotalScore:F1}, nearestDist={nearestTiles:F1}t ({nearestEnemy?.CharacterName ?? "?"}), hittable={best.HittableEnemyCount}, cover={best.BestCover}, enemyLoS={(best.HasLosToEnemy ? 1 : 0)}, selectedBy={selectedBy}");

                    // 어느 축이 최종 선택을 좌우했는지 보기 위한 진단 로그
                    if (Main.IsDebugEnabled)
                    {
                        Log.Engine.Debug($"[MovementAPI] Best breakdown: Cover={best.CoverScore:F1}, " +
                            $"Hide={best.HideScore:F1}(F{best.HideFullRatio:F2}/A{best.HideAnyRatio:F2}), " +
                            $"Distance={best.DistanceScore:F1}, " +
                            $"Threat=-{best.ThreatScore:F1}, TurnThreat=-{best.EnemyTurnThreatSum:F1}, " +
                            $"StayAway={best.StayingAwayScore:F2}({best.StayingAwayBonus:F1}), " +
                            $"Attack={best.AttackScore:F1}, AoeCov={best.AoeHitCountBonus:F1}, " +
                            $"Hit={best.HitChanceBonus:F1}, Path=-{best.PathRiskScore:F1}, " +
                            $"AllyC=-{best.AllyClusterPenalty:F1}, Flank={best.FlankingScore:F1}, " +
                            $"Osc=-{best.OscillationPenalty:F1}, " +
                            $"Exposure=-{best.ExposureScore:F1}, " +
                            $"Prio=+{best.PriorityTargetBonus:F1}, LowHP=+{best.LowHPTargetBonus:F1}, BG=+{best.BodyGuardBonus:F1}, " +
                            $"ST=+{best.SharedTargetBonus:F1}, Tac={best.TacticalAdjustment:F1}, Splash=+{best.MeleeAoESplashBonus:F1}");

                        if (rangedAoEs.Count > 0)
                        {
                            var aoeDiag = best.BestAoeAbility != null
                                ? $"ability={best.BestAoeAbility.Name}, splash={best.BestAoeSplash}"
                                : $"all {rangedAoEs.Count} AoE abilities returned splash=0 or blocked";
                            var unsafeNote = best.AoeUnsafeBlockedCount > 0
                                ? $", unsafeBlocked={best.AoeUnsafeBlockedCount}/{rangedAoEs.Count}"
                                : "";
                            Log.Engine.Debug($"[MovementAPI] Best AoE diagnostic: {aoeDiag}, " +
                                $"bonus={best.AoeHitCountBonus:F1} (Best at ({best.Position.x:F1},{best.Position.z:F1}), hittable={best.HittableEnemyCount}){unsafeNote}");
                        }
                    }
                }
                else
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: No better position found for ranged character with MP={predictedMP:F1}");
                }

                return best;
            }
        }
    }
}
