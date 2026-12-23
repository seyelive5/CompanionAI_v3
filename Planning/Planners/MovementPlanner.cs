using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.Utility;
using Pathfinding;
using UnityEngine;
using CompanionAI_v3.Core;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Planning.LLM;
using CompanionAI_v3.Settings;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// ★ v3.0.47: 이동 관련 계획 담당
    /// - 이동, GapCloser, 후퇴, 안전 이동
    /// </summary>
    public static class MovementPlanner
    {
        /// <summary>
        /// ★ 이동 또는 GapCloser 계획 (공통화)
        /// 모든 Role에서 사용 - 근접 캐릭터가 적에게 도달 못하면 GapCloser 사용
        /// ★ v3.0.89: forceMove 파라미터 추가 - 공격 실패 시 이동 강제
        /// ★ v3.1.00: bypassCanMoveCheck 파라미터 추가 - MP 회복 예측 후 이동 허용
        /// ★ v3.1.01: predictedMP 파라미터 추가 - MovementAPI에 예측 MP 전달
        /// ★ v3.5.18: Blackboard 통합 - SharedTarget 우선 이동
        /// </summary>
        /// ★ v3.8.44: AttackPhaseContext 파라미터 추가
        public static PlannedAction PlanMoveOrGapCloser(Situation situation, ref float remainingAP, string roleName, bool forceMove = false, bool bypassCanMoveCheck = false, float predictedMP = 0f, AttackPhaseContext attackContext = null)
        {
            // ★ v3.0.89: forceMove=true면 HasHittableEnemies 체크 스킵
            // 사용 사례: 원거리 fallback으로 Hittable=True인데 PreferMelee라서 공격 못함 → 이동 필요
            // ★ v3.1.29: 원거리 캐릭터가 위험 거리 내에 있으면 후퇴 이동 허용
            // ★ v3.96.0: LLM PriorityTarget이 비-Hittable이면 우회 이동 허용
            MoveDecisionTracker.Reset();

            if (!forceMove && situation.HasHittableEnemies)
            {
                // 원거리가 위험하면 이동 허용 (공격 가능해도 후퇴 필요)
                bool isRangedInDanger = situation.PrefersRanged && situation.IsInDanger;
                bool llmBypass = ShouldBypassHittableGate(situation);
                // ★ v3.112.2: 비-LLM 경로에서도 고가치 비-Hittable 적 존재 시 우회 허용.
                // 2026-04-15 audit 이동 취약점 3: LLM 없이도 "약적 편향" 방지.
                bool heuristicBypass = !llmBypass && ShouldBypassForHighValueNonHittable(situation, roleName);
                if (!isRangedInDanger && !llmBypass && !heuristicBypass)
                {
                    MoveDecisionTracker.Set(MoveDecisionReason.NoMoveNeeded_Hittable);
                    return null;
                }
                if (llmBypass)
                    Log.Planning.Info($"[{roleName}] LLM PriorityTarget is non-hittable — bypassing hittable gate for approach");
                else if (heuristicBypass)
                    Log.Planning.Info($"[{roleName}] Heuristic: high-value non-hittable enemy exists — bypassing hittable gate");
                else if (Main.IsDebugEnabled)
                    Log.Planning.Debug($"[{roleName}] Ranged in danger - allowing movement despite hittable enemies");
            }
            if (!situation.HasLivingEnemies) { MoveDecisionTracker.Set(MoveDecisionReason.NoLivingEnemies); return null; }
            if (situation.NearestEnemy == null) { MoveDecisionTracker.Set(MoveDecisionReason.NoNearestEnemy); return null; }

            // ★ v3.110.12: 모든 공격 능력이 필터링됐으면 이동 자체가 무의미.
            // AttackPlanner가 쿨다운/Restriction으로 모든 공격 필터링 시 AllAbilitiesFiltered=true.
            // 예외: 원거리가 위험 상황(IsInDanger) → 후퇴를 위해 이동 허용.
            if (!forceMove && attackContext?.AllAbilitiesFiltered == true)
            {
                bool needsRetreat = situation.PrefersRanged && situation.IsInDanger;
                if (!needsRetreat)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveOrGapCloser: All abilities filtered and not in danger — skip movement");
                    MoveDecisionTracker.Set(MoveDecisionReason.AllAbilitiesFiltered, "all attacks filtered, not in danger");
                    return null;
                }
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveOrGapCloser: All abilities filtered but ranged in danger — allowing retreat movement");
            }

            // ★ v3.5.18: Blackboard에서 전술적 타겟 결정
            // 우선순위: SharedTarget > BestTarget > NearestEnemy
            var tacticalTarget = GetTacticalMoveTarget(situation);
            float tacticalTargetDistance = tacticalTarget != null
                ? CombatCache.GetDistance(situation.Unit, tacticalTarget)
                : situation.NearestEnemyDistance;

            // ★ v3.5.19: Main.Log로 변경하여 검증 가능하게
            Log.Planning.Info($"[{roleName}] TacticalTarget={tacticalTarget?.CharacterName ?? "null"}, Distance={tacticalTargetDistance:F1}m");

            // ★ 먼저 GapCloser 시도 (근접 선호이고 적이 멀 때)
            // ★ v3.5.18: tacticalTarget 사용
            // ★ v3.5.34: MP 비용 예측 추가
            if (!situation.PrefersRanged && tacticalTargetDistance > 3f)
            {
                // ★ v3.5.34: effectiveMP 계산 (predictedMP 고려)
                float effectiveMP = Math.Max(situation.CurrentMP, predictedMP);
                var gapCloserAction = GapCloserPlanner.PlanDirect(situation, tacticalTarget, ref remainingAP, ref effectiveMP, roleName);
                if (gapCloserAction != null)
                {
                    Log.Planning.Info($"[{roleName}] GapCloser instead of move: {gapCloserAction.Ability?.Name}");
                    return gapCloserAction;
                }
            }

            // GapCloser 없으면 일반 이동
            // ★ v3.1.01: bypassCanMoveCheck와 predictedMP 전달
            // ★ v3.5.18: tacticalTarget 전달
            return PlanMoveToEnemy(situation, roleName, bypassCanMoveCheck, predictedMP, tacticalTarget, attackContext);
        }

        /// <summary>
        /// ★ v3.96.0: LLM PriorityTarget이 비-Hittable 적을 지정했을 때 우회 이동 허용 여부.
        /// LLM이 명시적으로 벽 뒤/먼 적을 우선하라고 지시했는데
        /// 가까운 약체 Hittable 적 때문에 접근이 막히는 경우를 해결.
        /// </summary>
        private static bool ShouldBypassHittableGate(Situation situation)
        {
            if (situation?.Enemies == null) return false;
            var weights = TargetScorer.GetActiveScorerWeights();
            if (weights == null) return false;
            if (weights.PriorityTarget < 0 || weights.PriorityTarget >= situation.Enemies.Count) return false;

            var priorityEnemy = situation.Enemies[weights.PriorityTarget];
            if (priorityEnemy == null) return false;

            // PriorityTarget이 이미 Hittable이면 게이트 통과할 필요 없음 (기존 공격 경로)
            bool isPriorityHittable = situation.HittableEnemies != null
                && situation.HittableEnemies.Contains(priorityEnemy);
            return !isPriorityHittable;
        }

        /// <summary>
        /// ★ v3.112.2: 비-LLM 경로에서 고가치 비-Hittable 적이 있으면 우회 허용.
        /// 2026-04-15 audit 취약점 3: "약적 편향으로 벽 뒤 강적 무시" 해결 (LLM 없이도).
        /// ★ v3.113.0 (I1): SituationAnalyzer.ComputeBypassGateScores 가 선계산 → cache read-only 사용.
        ///                   기존 ScoreEnemy 반복 (~50/턴) 제거.
        /// </summary>
        private static bool ShouldBypassForHighValueNonHittable(Situation situation, string roleName)
        {
            if (situation?.Enemies == null || situation.HittableEnemies == null) return false;
            if (situation.HittableEnemies.Count == 0) return false;
            if (situation.Enemies.Count == situation.HittableEnemies.Count) return false; // 전부 Hittable

            // ★ v3.113.0 (I1): SituationAnalyzer 가 선계산 — 재계산 제거.
            if (situation.BestNonHittableEnemy == null) return false;
            if (situation.BestHittableScore == float.MinValue) return false;

            bool bypass = situation.BestNonHittableScore > situation.BestHittableScore * SC.NonHittableBypassRatio;
            if (bypass && Main.IsDebugEnabled)
            {
                Log.Planning.Debug($"[{roleName}] HeuristicBypass: non-hittable {situation.BestNonHittableEnemy.CharacterName} " +
                              $"score={situation.BestNonHittableScore:F1} > best-hittable={situation.BestHittableScore:F1} × {SC.NonHittableBypassRatio:F2}");
            }
            return bypass;
        }

        /// <summary>
        /// ★ v3.5.18: 전술적 이동 타겟 결정
        /// Blackboard의 SharedTarget이 있으면 우선, 없으면 BestTarget 또는 NearestEnemy
        /// </summary>
        private static BaseUnitEntity GetTacticalMoveTarget(Situation situation)
        {
            // 1. Blackboard의 SharedTarget 확인
            // ★ v3.40.8: 면역 타겟 필터 — 데미지 면역 적에게 이동 방지
            var sharedTarget = TeamBlackboard.Instance?.SharedTarget;
            if (sharedTarget != null && !sharedTarget.LifeState.IsDead && situation.Enemies.Contains(sharedTarget))
            {
                if (CombatAPI.IsTargetImmuneToDamage(sharedTarget, situation.Unit))
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] SharedTarget {sharedTarget.CharacterName} is damage-immune, skipping");
                }
                else
                {
                    Log.Planning.Info($"[MovementPlanner] ★ Using SharedTarget: {sharedTarget.CharacterName}");
                    return sharedTarget;
                }
            }

            // 2. BestTarget 확인 (Situation에서 이미 계산됨)
            // ★ v3.40.8: 면역 타겟 필터
            if (situation.BestTarget != null && !situation.BestTarget.LifeState.IsDead)
            {
                if (CombatAPI.IsTargetImmuneToDamage(situation.BestTarget, situation.Unit))
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] BestTarget {situation.BestTarget.CharacterName} is damage-immune, skipping");
                }
                else
                {
                    Log.Planning.Info($"[MovementPlanner] Using BestTarget: {situation.BestTarget.CharacterName}");
                    return situation.BestTarget;
                }
            }

            // 3. 폴백: NearestEnemy
            // ★ v3.40.8: 면역 타겟 필터 — NearestEnemy도 면역이면 null 반환
            if (situation.NearestEnemy != null && CombatAPI.IsTargetImmuneToDamage(situation.NearestEnemy, situation.Unit))
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] NearestEnemy {situation.NearestEnemy.CharacterName} is damage-immune, returning null");
                return null;
            }
            return situation.NearestEnemy;
        }

        /// <summary>
        /// 적에게 이동
        /// ★ v3.1.00: bypassCanMoveCheck 파라미터 추가
        /// ★ v3.1.01: predictedMP 파라미터 추가 - MovementAPI에 전달
        /// ★ v3.2.25: Role 추출하여 MovementAPI에 전달 - Frontline 기반 위치 점수
        /// ★ v3.5.18: tacticalTarget 파라미터 추가 - SharedTarget/BestTarget 우선 이동
        /// </summary>
        /// ★ v3.8.44: AttackPhaseContext 파라미터 추가
        public static PlannedAction PlanMoveToEnemy(Situation situation, string roleName, bool bypassCanMoveCheck = false, float predictedMP = 0f, BaseUnitEntity tacticalTarget = null, AttackPhaseContext attackContext = null)
        {
            bool isChaseMove = false;

            if (situation.HasMovedThisTurn)
            {
                if (situation.AllowPostAttackMove)
                {
                    Log.Planning.Info($"[{roleName}] PlanMoveToEnemy: Post-attack move allowed");
                    isChaseMove = true;
                }
                else if (situation.AllowChaseMove)
                {
                    Log.Planning.Info($"[{roleName}] PlanMoveToEnemy: Chase move allowed");
                    isChaseMove = true;
                }
                else
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Already moved this turn, skipping");
                    return null;
                }
            }

            if (isChaseMove)
            {
                // ★ v3.1.01: predictedMP가 있으면 chase move 허용
                if (situation.CurrentMP <= 0 && predictedMP <= 0)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Chase move blocked - no MP (predictedMP={predictedMP:F1})");
                    return null;
                }
            }
            else
            {
                // ★ v3.1.00: bypassCanMoveCheck=true면 CanMove 체크 스킵
                // MP 회복 능력(무모한 돌진 등) 계획 후 예측 MP로 이동 가능할 때 사용
                if (!bypassCanMoveCheck && !situation.CanMove)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: CanMove=false, skipping");
                    return null;
                }
            }

            if (situation.NearestEnemy == null) return null;

            var unit = situation.Unit;
            // ★ v3.5.18: tacticalTarget이 있으면 사용, 없으면 NearestEnemy
            // ★ v3.40.8: tacticalTarget=null (면역 필터)이면 NearestEnemy도 면역 체크
            var target = tacticalTarget ?? situation.NearestEnemy;
            if (target != null && CombatAPI.IsTargetImmuneToDamage(target, unit))
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: target {target.CharacterName} is damage-immune, skipping movement");
                return null;
            }

            // ★ v3.1.01: 실제 MP와 예측 MP 중 큰 값 사용
            float effectiveMP = Math.Max(situation.CurrentMP, predictedMP);

            // ★ v3.2.25: Role 추출 (Frontline 점수 적용용)
            AIRole role = situation.CharacterSettings?.Role ?? AIRole.Auto;
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: effectiveMP={effectiveMP:F1}, role={role}");

            if (situation.PrefersRanged)
            {
                // ★ v3.0.73: MovementAPI 기반 타일 스코어링 사용
                // 기존: 단순 벡터 계산 (적에게 3m 접근) → 위험!
                // 수정: 엄폐, 안전거리, LOS 등 종합 점수화

                // ★ v3.9.24: 능력 사거리 우선, WeaponRangeProfile 폴백
                float weaponRange = GetEffectiveRange(situation, attackContext);

                // ★ v3.1.01: predictedMP 전달
                // ★ v3.2.00: influenceMap 전달
                // ★ v3.2.25: role 전달 (Frontline 점수)
                // ★ v3.4.00: predictiveMap 전달 (적 이동 예측)
                var bestPosition = MovementAPI.BeginRangedSearch(
                    unit,
                    situation.Enemies,
                    weaponRange,
                    situation.MinSafeDistance,
                    effectiveMP,
                    role,
                    situation.LastMoveOrigin,  // ★ v3.74.2: 진동 방지
                    situation                  // Phase 4-full: AllyProtectionBonus 계산 위해 전달
                ).Complete();

                // ★ v3.8.47: HittableEnemyCount가 0이면 유효한 공격 위치가 아님
                // 넓은 맵에서 LOS-only 폴백으로 현재 위치 근처가 반환되면
                // 적에게 접근하지 못하고 계속 멈춰있는 문제 수정
                if (bestPosition != null && bestPosition.HittableEnemyCount == 0)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Best position has no hittable enemies (HittableEnemyCount=0) - using approach fallback");
                    bestPosition = null;
                }

                if (bestPosition == null)
                {
                    // ★ v3.8.45: 원거리 캐릭터 접근 폴백 안전 체크
                    // 원거리 위치 탐색 결과가 null = 안전한 공격 위치 없음
                    // Case 1: 적이 사거리 내 → 안전 위치 없으니 이동하지 않음 (접근은 악화)
                    // Case 2: 적이 사거리 밖 → 접근하되 MinSafeDistance 이내로는 접근 금지
                    if (situation.PrefersRanged)
                    {
                        float nearestEnemyTiles = CombatCache.GetDistanceInTiles(unit, target);
                        if (nearestEnemyTiles <= weaponRange)
                        {
                            // ★ v3.110.12: 현재 위치에서 실제 공격 가능한지 검증.
                            // 이전: 적이 사거리 내면 "공격 가능하다고 가정"하고 제자리. bestPosition==null은 "모든 후보가
                            // 필터 실패"이므로 현재 위치도 필터 실패일 가능성 높음.
                            // 증상: Hittable=0 Best 64% (로그). Best 선택은 했지만 공격 불가한 위치에 고착.
                            // 수정: 현재 위치 hittable=0이면 approach fallback 경로로 진행.
                            var currentNode = unit.Position.GetNearestNodeXZ() as CustomGridNodeBase;
                            int currentHittable = currentNode != null
                                ? CombatAPI.CountHittableEnemiesFromPosition(unit, currentNode, situation.Enemies, null, null)
                                : 0;
                            if (currentHittable > 0)
                            {
                                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: staying put (currentHittable={currentHittable}, enemy {nearestEnemyTiles:F1}t)");
                                MoveDecisionTracker.Set(MoveDecisionReason.StayingPut_Hittable, $"currentHittable={currentHittable}");
                                return null;
                            }
                            // 현재 위치도 공격 불가 → approach 진행
                            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: current position unhittable (enemy {nearestEnemyTiles:F1}t), trying approach");
                        }

                        // 사거리 밖 OR 사거리 내이지만 현재 위치에서 공격 불가 → 접근
                        var safeApproach = MovementAPI.FindBestApproachPosition(unit, target, effectiveMP);
                        if (safeApproach != null)
                        {
                            float approachDistToEnemy = CombatAPI.MetersToTiles(
                                Vector3.Distance(safeApproach.Position, target.Position));
                            if (approachDistToEnemy < situation.MinSafeDistance)
                            {
                                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Approach cancelled - would enter danger zone ({approachDistToEnemy:F1} < MinSafe={situation.MinSafeDistance:F1})");
                                MoveDecisionTracker.Set(MoveDecisionReason.ApproachCancelledBySafety, $"approach {approachDistToEnemy:F1} < MinSafe {situation.MinSafeDistance:F1}");
                                return null;
                            }
                            Log.Planning.Info($"[{roleName}] PlanMoveToEnemy: Safe approach ({approachDistToEnemy:F1} tiles from enemy)");
                            return PlannedAction.Move(safeApproach.Position, $"Safe approach {target.CharacterName}");
                        }
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: No safe ranged position found (effectiveMP={effectiveMP:F1})");
                        return null;
                    }

                    // 근접 캐릭터: 기존 로직 유지 (안전 거리 불필요)
                    var fallbackPosition = MovementAPI.FindBestApproachPosition(
                        unit, target, effectiveMP);

                    if (fallbackPosition != null)
                    {
                        Log.Planning.Info($"[{roleName}] PlanMoveToEnemy: No attack position, fallback to approach ({fallbackPosition.Position.x:F1},{fallbackPosition.Position.z:F1})");
                        return PlannedAction.Move(fallbackPosition.Position, $"Approach {target.CharacterName}");
                    }

                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: No safe ranged position found (effectiveMP={effectiveMP:F1})");
                    return null;
                }

                // 현재 위치와 거의 같으면 이동 불필요
                float moveDistance = Vector3.Distance(unit.Position, bestPosition.Position);
                if (moveDistance < 1f)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Already at optimal position");
                    return null;
                }

                Log.Planning.Info($"[{roleName}] Safe ranged position: ({bestPosition.Position.x:F1},{bestPosition.Position.z:F1}) " +
                    $"score={bestPosition.TotalScore:F1}, cover={bestPosition.BestCover}");
                // ★ v3.10.0: 원거리 공격 위치 예약 (다른 유닛 밀집 방지)
                Core.TeamBlackboard.Instance?.ReserveMovePosition(bestPosition.Position);
                return PlannedAction.Move(bestPosition.Position, $"Safe attack position");
            }
            else
            {
                // ★ v3.0.74: 근접 캐릭터도 MovementAPI 기반 타일 스코어링 사용
                // 기존: target.Position (적의 점유된 타일) → 도달 불가
                // 수정: 적에게 인접한 공격 가능 타일 찾기

                float meleeRange = GapCloserPlanner.GetMeleeReach(unit);

                // ★ v3.1.01: predictedMP 전달
                // ★ v3.2.00: influenceMap 전달
                // ★ v3.2.25: role 전달 (Frontline 점수)
                // ★ v3.4.00: predictiveMap 전달 (적 이동 예측)
                // ★ v3.8.50: 근접 AOE 스플래시 보너스 전달
                var bestMeleeAoEForMove = CombatHelpers.GetBestMeleeAoEAbility(situation.AvailableAttacks);
                var bestPosition = MovementAPI.FindMeleeAttackPositionSync(
                    unit,
                    target,
                    meleeRange,
                    effectiveMP,
                    role,
                    bestMeleeAoEForMove,
                    situation.Enemies,
                    situation.LastMoveOrigin  // ★ v3.74.2: 진동 방지
                );

                // ★ v3.18.16: 근접 위치가 DamagingAoE 안이면 거부 (현재 안전할 때만)
                if (bestPosition != null && !situation.NeedsAoEEvacuation &&
                    CombatAPI.IsPositionInHazardZone(bestPosition.Position, unit))
                {
                    Log.Planning.Info($"[{roleName}] PlanMoveToEnemy: Melee position REJECTED — in damaging AoE ({bestPosition.Position.x:F1},{bestPosition.Position.z:F1})");
                    bestPosition = null;  // 폴백으로 넘어감
                }

                if (bestPosition == null)
                {
                    // ★ v3.9.52: FindBestApproachPosition 사용 (벽 뒤 적에게 A* 경로 기반 우회 접근)
                    // 게임 네이티브 AI처럼 도달 가능한 셀 중 타겟에 가장 가까운 위치로 이동
                    // ★ v3.18.16: FindBestApproachPosition 내부에서도 DamagingAoE 필터링
                    var approachPosition = MovementAPI.FindBestApproachPosition(unit, target, effectiveMP);
                    if (approachPosition != null)
                    {
                        Log.Planning.Info($"[{roleName}] PlanMoveToEnemy: No melee position, approach via pathfinding ({approachPosition.Position.x:F1},{approachPosition.Position.z:F1})");
                        return PlannedAction.Move(approachPosition.Position, $"Approach {target.CharacterName}");
                    }

                    // ★ v3.18.16: 최후 폴백에서도 DamagingAoE 체크
                    if (!situation.NeedsAoEEvacuation && CombatAPI.IsPositionInHazardZone(target.Position, unit))
                    {
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Target position in damaging AoE — staying put");
                        return null;
                    }

                    // 최후 폴백: 적 위치 직접 사용 (FindBestApproachPosition도 실패한 경우)
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: No approach position found, falling back to target position");
                    return PlannedAction.Move(target.Position, $"Approach {target.CharacterName}");
                }

                // 현재 위치와 거의 같으면 이동 불필요
                float moveDistance = Vector3.Distance(unit.Position, bestPosition.Position);
                if (moveDistance < 1f)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanMoveToEnemy: Already at melee position");
                    return null;
                }

                Log.Planning.Info($"[{roleName}] Melee attack position: ({bestPosition.Position.x:F1},{bestPosition.Position.z:F1}) " +
                    $"score={bestPosition.TotalScore:F1}");
                return PlannedAction.Move(bestPosition.Position, $"Melee position near {target.CharacterName}");
            }
        }

        /// <summary>
        /// 후퇴 (원거리 캐릭터가 적과 너무 가까울 때)
        /// ★ v3.0.61: 현재 위치가 이미 안전하면 이동 불필요
        /// ★ v3.2.25: role 전달 (Frontline 점수)
        /// ★ v3.7.11: 무기 사거리 기반 최대 후퇴 거리 제한 (공격 가능 거리 유지)
        /// ★ v3.8.23: SoldierDash 등 후퇴용 대시 능력 지원
        /// </summary>
        public static PlannedAction PlanRetreat(Situation situation)
        {
            if (situation.HasMovedThisTurn) return null;
            if (!situation.CanMove) return null;

            var unit = situation.Unit;
            var nearestEnemy = situation.NearestEnemy;
            if (nearestEnemy == null) return null;

            // ★ v3.0.61: 현재 위치가 이미 안전 거리 이상이면 후퇴 불필요
            if (situation.NearestEnemyDistanceTiles >= situation.MinSafeDistance)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: Already safe, no retreat needed");
                return null;
            }

            // ★ v3.8.23: 후퇴용 대시 능력 먼저 확인 (SoldierDash 등)
            // 대시는 걷기보다 더 멀리, 더 안전하게 후퇴 가능
            var dashRetreatAction = PlanRetreatWithDash(situation);
            if (dashRetreatAction != null)
            {
                Log.Planning.Info($"[MovementPlanner] {unit.CharacterName}: Retreating with dash ability");
                return dashRetreatAction;
            }

            // ★ v3.2.25: Role 추출
            AIRole role = situation.CharacterSettings?.Role ?? AIRole.Auto;

            // ★ v3.9.24: 중앙집중 무기 사거리 프로필 사용
            float weaponRangeTiles = situation.WeaponRange.EffectiveRange;
            float maxSafeDistance = situation.WeaponRange.MaxRetreatDistance;
            // ★ v3.9.24: 단거리 무기 최소 후퇴 거리 하한선 (Scatter 제외)
            if (maxSafeDistance < 2f && !situation.WeaponRange.IsScatter)
                maxSafeDistance = 2f;
            Log.Planning.Info($"[MovementPlanner] {unit.CharacterName}: Retreat range check - WeaponRange={weaponRangeTiles:F1}, MinSafe={situation.MinSafeDistance:F1}, MaxSafe={maxSafeDistance:F1}");

            // ★ v3.7.04: 사역마 거리 제약 계산
            // ★ v3.7.90: 고정 15m → 동적 사역마 스킬 사거리 기반으로 변경
            // Servo-Skull/Raven은 버프 시전 거리 내에 있어야 함
            UnityEngine.Vector3? familiarPos = null;
            float maxFamiliarDist = 0f;
            if (situation.HasFamiliar && situation.Familiar != null &&
                (situation.FamiliarType == Kingmaker.Enums.PetType.ServoskullSwarm ||
                 situation.FamiliarType == Kingmaker.Enums.PetType.Raven))
            {
                familiarPos = situation.FamiliarPosition;
                // ★ v3.7.90: 마스터의 사역마 대상 능력 최대 사거리 동적 계산
                maxFamiliarDist = FamiliarAPI.GetMaxFamiliarAbilityRange(unit);
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: Retreat with familiar constraint (max {maxFamiliarDist:F1}m from familiar)");
            }

            // ★ v3.0.60: MovementAPI 기반 실제 도달 가능한 타일 사용
            // ★ v3.2.00: influenceMap 전달
            // ★ v3.2.25: role 전달 (Frontline 점수)
            // ★ v3.4.00: predictiveMap 전달 (적 이동 예측)
            // ★ v3.7.04: familiarPos 전달 (사역마 거리 제약)
            // ★ v3.7.11: maxSafeDistance 전달 (무기 사거리 기반)
            var retreatScore = MovementAPI.FindRetreatPositionSync(
                unit,
                situation.Enemies,
                situation.MinSafeDistance,
                maxSafeDistance,
                0f,
                role,
                familiarPos,
                maxFamiliarDist
            );

            if (retreatScore == null)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: No reachable retreat position");
                return null;
            }

            // ★ v3.10.0: 후퇴 위치 예약 (다른 유닛 밀집 방지)
            Core.TeamBlackboard.Instance?.ReserveMovePosition(retreatScore.Position);
            return PlannedAction.Move(retreatScore.Position, $"Retreat from {nearestEnemy.CharacterName}");
        }

        /// <summary>
        /// ★ v3.8.23: 대시 능력을 사용한 후퇴 계획
        /// SoldierDash 등 IsRetreatCapable 플래그가 있는 능력 사용
        /// - 걷기보다 더 멀리 후퇴 가능
        /// - IgnoreEnemies, DisableAttacksOfOpportunity로 안전
        /// </summary>
        private static PlannedAction PlanRetreatWithDash(Situation situation)
        {
            var unit = situation.Unit;
            if (situation.NearestEnemy == null) return null;

            // 후퇴 가능한 대시 능력 찾기
            var retreatDashes = situation.AvailableAttacks?
                .Where(a => AbilityDatabase.IsRetreatCapable(a))
                .Where(a => AbilityDatabase.IsGapCloser(a))  // GapCloser여야 이동 가능
                .ToList();

            if (retreatDashes == null || retreatDashes.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: No retreat-capable dash abilities");
                return null;
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: Found {retreatDashes.Count} retreat dash(es): {string.Join(", ", retreatDashes.Select(d => d.Name))}");

            foreach (var dashAbility in retreatDashes)
            {
                float apCost = CombatAPI.GetAbilityAPCost(dashAbility);
                if (apCost > situation.CurrentAP)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: {dashAbility.Name} skipped - AP cost {apCost:F1} > current {situation.CurrentAP:F1}");
                    continue;
                }

                var info = AbilityDatabase.GetInfo(dashAbility);
                bool isPointTarget = info != null && (info.Flags & AbilityFlags.PointTarget) != 0;

                if (!isPointTarget)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: {dashAbility.Name} skipped - not PointTarget");
                    continue;
                }

                // 대시 능력의 범위 내에서 안전한 후퇴 위치 찾기
                var landingPosition = FindRetreatDashLandingPosition(situation, dashAbility);
                if (landingPosition == null)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: {dashAbility.Name} - no safe landing position");
                    continue;
                }

                // 후퇴 위치가 현재 위치보다 안전한지 확인
                float currentDistToEnemy = situation.NearestEnemyDistance;
                float newDistToEnemy = Vector3.Distance(landingPosition.Value, situation.NearestEnemy.Position);

                if (newDistToEnemy <= currentDistToEnemy)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: {dashAbility.Name} landing not safer (current={currentDistToEnemy:F1}, new={newDistToEnemy:F1})");
                    continue;
                }

                // 대시 사용 가능 여부 최종 확인
                var pointTarget = new TargetWrapper(landingPosition.Value);
                string reason;
                if (!CombatAPI.CanUseAbilityOn(dashAbility, pointTarget, out reason))
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: {dashAbility.Name} cannot use: {reason}");
                    continue;
                }

                Log.Planning.Info($"[MovementPlanner] {unit.CharacterName}: Retreat dash {dashAbility.Name} to ({landingPosition.Value.x:F1},{landingPosition.Value.z:F1}), " +
                    $"distance {currentDistToEnemy:F1}m → {newDistToEnemy:F1}m (AP:{apCost:F1})");

                // 후퇴 대시는 적에게서 멀어지는 이동 — 착지에 적 0이 정상(오히려 적 없는 곳이 목표).
                // requiresEnemyOccupancy:false 로 빈 자리 AoE 게이트에서 제외 (plan-time 안전 검증은 위에서 수행).
                return PlannedAction.PositionalAttack(dashAbility, landingPosition.Value, $"Dash retreat from {situation.NearestEnemy.CharacterName}", apCost, requiresEnemyOccupancy: false);
            }

            return null;
        }

        /// <summary>
        /// ★ v3.8.23: 후퇴 대시의 착지 위치 찾기
        /// 적으로부터 멀어지면서 대시 범위 내의 안전한 위치 탐색
        /// </summary>
        private static Vector3? FindRetreatDashLandingPosition(Situation situation, AbilityData dashAbility)
        {
            var unit = situation.Unit;
            var nearestEnemy = situation.NearestEnemy;
            if (nearestEnemy == null) return null;

            // 대시 능력의 범위 (타일 단위)
            float dashRange = CombatAPI.GetAbilityRangeInTiles(dashAbility);
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindRetreatDashLanding: {dashAbility.Name} range={dashRange:F1} tiles");

            // ★ v3.9.24: 중앙집중 무기 사거리 프로필 사용 (후퇴 후에도 공격 가능해야 함)
            float weaponRangeTiles = situation.WeaponRange.EffectiveRange;

            // 적으로부터 반대 방향 계산
            Vector3 retreatDirection = (unit.Position - nearestEnemy.Position).normalized;

            // 그리드 기반 탐색 - 대시 범위 내에서 가장 안전한 위치 찾기
            try
            {
                var unitNode = unit.CurrentUnwalkableNode;
                if (unitNode == null)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindRetreatDashLanding: unit has no valid node");
                    return null;
                }

                // 대시 범위 내의 노드들을 나선형으로 탐색
                int searchRadius = Mathf.CeilToInt(dashRange);
                var nodesInRange = GridAreaHelper.GetNodesSpiralAround(
                    unitNode,
                    unit.SizeRect,
                    searchRadius
                );

                Vector3? bestPosition = null;
                float bestScore = float.MinValue;

                // ★ v3.18.18: DamagingAoE 회피 — 안전한 유닛이 AoE 안으로 대시하지 않도록
                bool avoidHazardZones = !situation.NeedsAoEEvacuation;

                foreach (var node in nodesInRange)
                {
                    if (node == null || !node.Walkable)
                        continue;

                    // 다른 유닛이 점유 중인지 확인
                    if (node.TryGetUnit(out var occupant) && occupant != null && occupant.IsConscious && occupant != unit)
                        continue;

                    // BattlefieldGrid 검증
                    if (!BattlefieldGrid.Instance.ValidateNode(unit, node))
                        continue;

                    Vector3 nodePos = node.Vector3Position;

                    // ★ v3.18.18: DamagingAoE 안 착지 방지
                    if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(nodePos, unit))
                        continue;

                    // 대시 범위 내인지 확인
                    float distFromUnit = CombatAPI.MetersToTiles(Vector3.Distance(unit.Position, nodePos));
                    if (distFromUnit > dashRange || distFromUnit < 0.5f)
                        continue;

                    // 적으로부터의 거리
                    float distFromEnemy = Vector3.Distance(nodePos, nearestEnemy.Position);
                    float distFromEnemyTiles = CombatAPI.MetersToTiles(distFromEnemy);

                    // 무기 사거리보다 멀면 공격 불가 → 스킵
                    if (distFromEnemyTiles > weaponRangeTiles)
                        continue;

                    // 점수 계산: 적으로부터 멀수록 + 후퇴 방향일수록 좋음
                    Vector3 toNode = (nodePos - unit.Position).normalized;
                    float directionScore = Vector3.Dot(toNode, retreatDirection);  // -1 ~ 1

                    // 최종 점수 = 적으로부터 거리 + 방향 보너스
                    float score = distFromEnemy + (directionScore * 3f);

                    // ★ v3.8.76: 공격 가능 적 수 보너스 (후퇴해도 공격 가능한 위치 선호)
                    int hittable = CombatAPI.CountHittableEnemiesFromPosition(
                        unit, node, situation.Enemies);
                    if (hittable > 0)
                        score += hittable * 5f;
                    else
                        score -= 8f;  // LOS 없는 위치 패널티

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestPosition = nodePos;
                    }
                }

                if (bestPosition.HasValue)
                {
                    float bestDistFromEnemy = Vector3.Distance(bestPosition.Value, nearestEnemy.Position);
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindRetreatDashLanding: best position at ({bestPosition.Value.x:F1},{bestPosition.Value.z:F1}), " +
                        $"dist from enemy={bestDistFromEnemy:F1}m, score={bestScore:F1}");
                }

                return bestPosition;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Planning.Error(ex, $"[MovementPlanner] FindRetreatDashLanding grid search failed");
            }

            return null;
        }

        /// <summary>
        /// ★ v3.0.60: 행동 완료 후 안전 후퇴 (MovementAPI 기반)
        /// ★ v3.0.61: 현재 위치가 이미 안전하면 이동 불필요
        /// ★ v3.2.25: role 전달 (Frontline 점수)
        /// ★ v3.7.11: 무기 사거리 기반 최대 후퇴 거리 제한 (공격 가능 거리 유지)
        /// </summary>
        public static PlannedAction PlanPostActionSafeRetreat(Situation situation)
        {
            if (!situation.CanMove) return null;
            if (situation.CurrentMP <= 0) return null;
            var unit = situation.Unit;
            var nearestEnemy = situation.NearestEnemy;
            if (nearestEnemy == null) return null;

            // ★ v3.0.61: 현재 위치가 이미 안전 거리 이상이면 이동 불필요
            if (situation.NearestEnemyDistanceTiles >= situation.MinSafeDistance)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: Already safe (dist={situation.NearestEnemyDistance:F1}m >= {situation.MinSafeDistance}m), no retreat needed");
                return null;
            }

            // ★ v3.2.25: Role 추출
            AIRole role = situation.CharacterSettings?.Role ?? AIRole.Auto;

            // ★ v3.9.24: 중앙집중 무기 사거리 프로필 사용
            float weaponRangeTiles = situation.WeaponRange.EffectiveRange;
            float maxSafeDistance = situation.WeaponRange.MaxRetreatDistance;
            // ★ v3.9.24: 단거리 무기 최소 후퇴 거리 하한선 (Scatter 제외)
            if (maxSafeDistance < 2f && !situation.WeaponRange.IsScatter)
                maxSafeDistance = 2f;

            // ★ v3.7.04: 사역마 거리 제약 계산
            // ★ v3.7.90: 고정 15m → 동적 사역마 스킬 사거리 기반
            UnityEngine.Vector3? familiarPos = null;
            float maxFamiliarDist = 0f;
            if (situation.HasFamiliar && situation.Familiar != null &&
                (situation.FamiliarType == Kingmaker.Enums.PetType.ServoskullSwarm ||
                 situation.FamiliarType == Kingmaker.Enums.PetType.Raven))
            {
                familiarPos = situation.FamiliarPosition;
                maxFamiliarDist = FamiliarAPI.GetMaxFamiliarAbilityRange(unit);
            }

            // ★ v3.0.60: PathfindingService 기반 실제 도달 가능 위치
            // ★ v3.2.00: influenceMap 전달
            // ★ v3.2.25: role 전달 (Frontline 점수)
            // ★ v3.4.00: predictiveMap 전달 (적 이동 예측)
            // ★ v3.7.04: familiarPos 전달 (사역마 거리 제약)
            // ★ v3.7.11: maxSafeDistance 전달 (무기 사거리 기반)
            var retreatScore = MovementAPI.FindRetreatPositionSync(
                unit,
                situation.Enemies,
                situation.MinSafeDistance,
                maxSafeDistance,
                0f,
                role,
                familiarPos,
                maxFamiliarDist
            );

            if (retreatScore == null)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: No reachable safe retreat position");
                return null;
            }

            // ★ v3.0.61: 최적 위치가 현재 위치보다 충분히 좋은지 확인
            float currentDistToEnemy = situation.NearestEnemyDistance;
            float newDistToEnemy = Vector3.Distance(retreatScore.Position, nearestEnemy.Position);

            // 이동 후 거리가 현재보다 최소 2m 이상 멀어지지 않으면 이동 가치 없음
            if (newDistToEnemy < currentDistToEnemy + 2f)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {unit.CharacterName}: Retreat not worth it (current={currentDistToEnemy:F1}m, after={newDistToEnemy:F1}m)");
                return null;
            }

            // ★ v3.10.0: 후퇴 위치 예약 (다른 유닛 밀집 방지)
            Core.TeamBlackboard.Instance?.ReserveMovePosition(retreatScore.Position);
            return PlannedAction.Move(retreatScore.Position, $"Safe retreat from {nearestEnemy.CharacterName}");
        }

        /// <summary>
        /// 후퇴 필요 여부 확인
        /// </summary>
        public static bool ShouldRetreat(Situation situation)
        {
            var rangePreference = situation.RangePreference;
            if (rangePreference != Settings.RangePreference.PreferRanged)
                return false;

            return situation.NearestEnemyDistanceTiles < situation.MinSafeDistance;
        }

        /// <summary>
        /// ★ v3.8.74: Tactical Reposition — 공격 쿨다운 시 안전 위치로 재배치
        ///
        /// PlanPostActionSafeRetreat와의 차이:
        /// - PlanPostActionSafeRetreat: "Already safe" 가드 있음 (NearestEnemyDist >= MinSafe면 거부)
        /// - PlanTacticalReposition: "Already safe" 가드 없음 (공격 불가 = 최대한 안전하게)
        ///
        /// FindRetreatPositionSync 사용 (원거리 공격 위치 탐색이 아님!):
        /// - 적에게서 최대한 멀어지되, 무기 사거리(weaponRange-1) 내 유지
        /// - 후퇴 방향 보너스 + 엄폐 보너스 + 위협 점수
        /// - 적에게 절대 접근하지 않음
        /// </summary>
        public static PlannedAction PlanTacticalReposition(Situation situation, float remainingMP)
        {
            if (!situation.PrefersRanged) return null;
            if (remainingMP <= 0) return null;
            // ★ v3.111.13: 임시턴 스킵 — MP=0 → 잘못된 위치로 이동하는 버그 방지.
            //   v3.111.9 sprinkle(DPS:1149, Support:619) push-down.
            if (situation.IsImmobileExtraTurn)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {situation.Unit?.CharacterName}: PlanTacticalReposition — skip (extra turn)");
                return null;
            }

            var unit = situation.Unit;
            if (situation.NearestEnemy == null) return null;

            // ★ v3.9.24: 중앙집중 무기 사거리 프로필 사용
            float weaponRange = situation.WeaponRange.EffectiveRange;
            float maxSafeDistance = situation.WeaponRange.MaxRetreatDistance;
            if (maxSafeDistance < 2f && !situation.WeaponRange.IsScatter)
                maxSafeDistance = 2f;

            // 이 Phase 는 정의상 "이번 턴 공격 불가"(전부 쿨다운)일 때만 실행된다.
            //   기존 상한 MaxRetreatDistance(= 사거리 − 1)는 "다음 턴에 바로 쏘려면 사거리 안에 머물라"는
            //   의도인데, 이번 턴에 못 쏘는 상황에서는 사거리 유지로 얻는 게 없다. 그럼에도 상한이 그대로
            //   적용돼 적 사거리 안에 남았고, 초과 거리에는 제곱 패널티(excess²×10)까지 붙어 사실상 하드 캡이었다.
            //   (실증: 카시아 MP=23 인데 9칸 밖으로 못 나가 적 턴에 피격, HP 100%→69%)
            //   원칙: "다음 턴에 사거리로 복귀할 수 있는 만큼은 물러서도 된다" → 사거리 + 다음 턴 이동력.
            //   이동력이 낮은 유닛은 상한이 자연히 작아져 과도한 후퇴도 함께 막힌다.
            float returnableMP = CombatAPI.GetNextTurnMP(unit);
            if (returnableMP <= 0f) returnableMP = remainingMP;
            maxSafeDistance = Math.Max(maxSafeDistance, weaponRange + returnableMP);

            AIRole role = situation.CharacterSettings?.Role ?? AIRole.Auto;

            // ★ 핵심: FindRetreatPositionSync 사용 — 안전 최대화 (공격 위치가 아님!)
            // PlanPostActionSafeRetreat의 "Already safe" 가드를 거치지 않고 직접 호출
            // 이유: 공격 불가 상태에서는 MinSafeDistance가 아닌 maxSafeDistance까지 후퇴가 이득

            // 사역마 거리 제약 계산
            UnityEngine.Vector3? familiarPos = null;
            float maxFamiliarDist = 0f;
            if (situation.HasFamiliar && situation.Familiar != null &&
                (situation.FamiliarType == Kingmaker.Enums.PetType.ServoskullSwarm ||
                 situation.FamiliarType == Kingmaker.Enums.PetType.Raven))
            {
                familiarPos = situation.FamiliarPosition;
                maxFamiliarDist = FamiliarAPI.GetMaxFamiliarAbilityRange(unit);
            }

            var bestPosition = MovementAPI.FindRetreatPositionSync(
                unit, situation.Enemies, situation.MinSafeDistance, maxSafeDistance,
                remainingMP, role, familiarPos, maxFamiliarDist);

            if (bestPosition == null) return null;

            // 현재 위치와 거의 같으면 이동 불필요
            float moveDistance = Vector3.Distance(unit.Position, bestPosition.Position);
            if (moveDistance < 2f)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] TacticalReposition: Already at good position ({moveDistance:F1}m)");
                return null;
            }

            // 검증용: 후퇴가 실제로 "적 턴 위협"을 줄였는지 보려면 착지 거리와 위협 수를 함께 봐야 한다.
            //   enemyTurnThreat = 다음 턴에 이 자리를 칠 수 있는 적 수(0 이면 안전), maxSafe = 이번 허용 상한.
            float landedDist = situation.NearestEnemy != null
                ? CombatAPI.MetersToTiles(Vector3.Distance(bestPosition.Position, situation.NearestEnemy.Position))
                : -1f;
            Log.Planning.Info($"[MovementPlanner] TacticalReposition: ({bestPosition.Position.x:F1},{bestPosition.Position.z:F1}), " +
                $"score={bestPosition.TotalScore:F1}, move={moveDistance:F1}m, cover={bestPosition.CoverScore:F1}, " +
                $"nearestEnemy={landedDist:F1}t, enemyTurnThreat={bestPosition.EnemyTurnThreatSum:F0}, maxSafe={maxSafeDistance:F1}t");

            // ★ v3.10.0: 이동 위치 예약 (다른 유닛 밀집 방지)
            Core.TeamBlackboard.Instance?.ReserveMovePosition(bestPosition.Position);
            return PlannedAction.Move(bestPosition.Position, "Tactical reposition (cooldown)");
        }

        #region Helper Methods

        /// <summary>원거리 유닛이 이번 턴에 걸어가서 적을 쏠 수 있는 자리가 있는가. 이동 계획과 같은 탐색이라 결과를 함께 쓴다.</summary>
        public static bool HasRangedAttackPosition(Situation situation)
        {
            if (!situation.PrefersRanged || !situation.CanMove || situation.CurrentMP <= 0f) return false;
            var best = MovementAPI.BeginRangedSearch(
                situation.Unit, situation.Enemies, GetEffectiveRange(situation, null), situation.MinSafeDistance, situation.CurrentMP,
                situation.CharacterSettings?.Role ?? AIRole.Auto, situation.LastMoveOrigin, situation).Complete();
            return best != null && best.HittableEnemyCount > 0;
        }

        /// <summary>
        /// 유효 사거리 결정 (공격 Phase 컨텍스트 우선)
        /// ★ v3.9.24: 폴백을 중앙집중 WeaponRangeProfile로 변경
        /// 1순위: AttackPhaseContext의 능력 사거리 (정확)
        /// 2순위: Situation.WeaponRange.EffectiveRange (중앙집중)
        /// </summary>
        private static float GetEffectiveRange(Situation situation, AttackPhaseContext attackContext)
        {
            float range;

            // ★ v3.110.12: 무제한 사거리(>=1000) 방어 — AttackPlanner A.1 수정의 안전망.
            // 다른 경로에서 무제한 값이 들어와도 WeaponRange 폴백으로 전환.
            if (attackContext?.HasValidRange == true && attackContext.BestAbilityRange < 1000f)
            {
                range = attackContext.BestAbilityRange;
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] GetEffectiveRange: ability={range:F1} (from context)");
            }
            else
            {
                // ★ v3.9.56: BlendedAttackRange 우선 (모든 유한 사거리 스킬 고려)
                range = situation.BlendedAttackRange > 0
                    ? situation.BlendedAttackRange
                    : situation.WeaponRange.EffectiveRange;
                // ★ v3.110.12: 무제한/0 방어. 이상치는 15타일(기본값) 폴백.
                if (range <= 0f || range >= 1000f) range = 15f;
            }

            // ★ v3.9.74: 무기 로테이션 활성 시 짧은 사거리 무기 기준 포지셔닝
            // 유저가 로테이션을 켰다면 양쪽 무기 모두 사용할 의도
            // → 짧은 사거리 무기 기준으로 이동 (긴 사거리 무기는 가까이서도 사용 가능)
            // ★ v3.9.78: 동일 타입(원거리+원거리, 근접+근접)에만 적용
            // 혼합 타입(원거리+근접)은 현재 무기 사거리 유지 — 원거리 캐릭이 근접 거리로 돌진 방지
            // ★ v3.9.88: HasWeaponSwitchBonus 조건 추가 — 보너스 공격 없으면 양쪽 무기 고려 불필요
            // ★ v3.9.92: 공격 전에만 사거리 조정 (공격 후엔 전환할 이유 없음)
            if (situation.WeaponRotationAvailable && situation.HasWeaponSwitchBonus && situation.WeaponSetData != null
                && !situation.HasAttackedThisTurn)
            {
                int currentIdx = situation.CurrentWeaponSetIndex;
                int altIdx = currentIdx == 0 ? 1 : 0;
                if (altIdx < situation.WeaponSetData.Length && currentIdx < situation.WeaponSetData.Length)
                {
                    var currentSet = situation.WeaponSetData[currentIdx];
                    var altSet = situation.WeaponSetData[altIdx];
                    float altRange = altSet.PrimaryWeaponRange;

                    // 동일 타입일 때만 짧은 사거리 적용 (볼터+화염방사기 등)
                    bool bothRanged = currentSet.HasRangedWeapon && altSet.HasRangedWeapon;
                    bool bothMelee = currentSet.HasMeleeWeapon && altSet.HasMeleeWeapon;
                    if ((bothRanged || bothMelee) && altRange > 0 && altRange < range)
                    {
                        float original = range;
                        range = altRange;
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] GetEffectiveRange: rotation → {original:F1} → {range:F1} " +
                            $"(same-type shorter weapon range={altRange:F0})");
                    }
                }
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] GetEffectiveRange: {range:F1} " +
                $"(blended={situation.BlendedAttackRange:F1}, weapon={situation.WeaponRange.EffectiveRange:F1})");
            return range;
        }

        private static Vector3 CalculateAveragePosition(IEnumerable<BaseUnitEntity> units)
        {
            var list = units.ToList();
            if (list.Count == 0) return Vector3.zero;

            Vector3 sum = Vector3.zero;
            foreach (var unit in list)
            {
                sum += unit.Position;
            }
            return sum / list.Count;
        }

        #endregion
    }
}
