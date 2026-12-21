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
                var gapCloserAction = PlanGapCloser(situation, tacticalTarget, ref remainingAP, ref effectiveMP, roleName);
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
        /// GapCloser 계획 (모든 Role 공통)
        /// ★ v3.0.81: PointTarget 능력 지원 (Death from Above 등)
        /// ★ v3.0.87: 디버그 로깅 추가
        /// ★ v3.1.24: 첫 타겟 실패 시 다른 적 타겟도 시도
        /// ★ v3.5.34: MP 비용 예측 추가 - 실제 타일 경로 기반 계산
        /// </summary>
        // ★ 착지/위치에서 적을 하나라도 칠 수 있는지 카운트(비-변형). RecalculateHittableFromDestination 과 동일
        //   로직(CanTargetFromPosition). 갭클로저 착지 AoE 가 적을 잡을지 *사전* 판정용 — 키벨라 죽음 강림이
        //   착지서 아무도 못 잡아(Hittable=0) 게임이 ResultType.Fail(노데미지) 내던 헛점프 방지.
        private static int CountHittableFromPosition(Situation situation, UnityEngine.Vector3 position)
        {
            var node = position.GetNearestNodeXZ() as CustomGridNodeBase;
            if (node == null || situation?.Enemies == null || situation.AvailableAttacks == null) return 0;
            int count = 0;
            for (int i = 0; i < situation.Enemies.Count; i++)
            {
                var en = situation.Enemies[i];
                if (en == null || en.LifeState.IsDead || CombatAPI.IsTargetImmuneToDamage(en, situation.Unit)) continue;
                for (int j = 0; j < situation.AvailableAttacks.Count; j++)
                    if (CombatAPI.CanTargetFromPosition(situation.AvailableAttacks[j], node, en, out _)) { count++; break; }
            }
            return count;
        }

        public static PlannedAction PlanGapCloser(Situation situation, BaseUnitEntity target, ref float remainingAP, ref float remainingMP, string roleName, out PlannedAction preMoveAction)
        {
            preMoveAction = null;
            // ★ v3.0.87: 진입 로깅
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: target={target?.CharacterName}, AP={remainingAP:F1}, MP={remainingMP:F1}, attacks={situation.AvailableAttacks?.Count ?? 0}");

            var gapClosers = situation.AvailableAttacks
                .Where(a => AbilityDatabase.IsGapCloser(a))
                // ★ v3.7.27: MultiTarget 능력 이중 체크 (컴포넌트 + 명시적 제외)
                // ★ v3.8.62: BlueprintCache 캐시 사용 (GetComponent O(n) → O(1))
                .Where(a => !BlueprintCache.IsMultiTarget(a))
                .Where(a => !FamiliarAbilities.IsMultiTargetFamiliarAbility(a))
                .ToList();

            if (gapClosers.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: No GapClosers in AvailableAttacks");
                return null;
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: Found {gapClosers.Count} GapClosers: {string.Join(", ", gapClosers.Select(g => g.Name))}");

            foreach (var gapCloser in gapClosers)
            {
                float cost = CombatAPI.GetAbilityAPCost(gapCloser);
                if (cost > remainingAP)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} skipped - AP cost {cost:F1} > remaining {remainingAP:F1}");
                    continue;
                }

                var info = AbilityDatabase.GetInfo(gapCloser);
                if (info?.HPThreshold > 0 && situation.HPPercent < info.HPThreshold)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} skipped - HP {situation.HPPercent:F0}% < threshold {info.HPThreshold}%");
                    continue;
                }

                // ★ v3.0.81: PointTarget 능력 처리 (Death from Above 등)
                bool isPointTarget = info != null && (info.Flags & AbilityFlags.PointTarget) != 0;
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} isPointTarget={isPointTarget}");

                // ★ v3.1.24: 첫 타겟 실패 시 다른 적들도 시도
                // ★ v3.40.8: 면역 적 조기 필터 (불필요한 경로 검증 방지)
                var targetsToTry = new List<BaseUnitEntity>();
                if (target != null && !CombatAPI.IsTargetImmuneToDamage(target, situation.Unit)) targetsToTry.Add(target);
                targetsToTry.AddRange(situation.Enemies.Where(e => e != target && e != null && e.IsConscious && !CombatAPI.IsTargetImmuneToDamage(e, situation.Unit)));

                foreach (var candidateTarget in targetsToTry)
                {
                    // ★ v3.5.34: MP 비용 체크 (실제 타일 경로 기반)
                    // ★ v3.9.22: MP=0이어도 GapCloser 시도 허용 — 게임 자체 경로 검증 + CanUseAbilityOn이 최종 판정
                    // 기존: MP 프리필터가 MP=0일 때 모든 GapCloser 차단 (돌격 불가 버그)
                    float mpCost = CombatAPI.GetAbilityExpectedMPCost(gapCloser, candidateTarget);
                    if (remainingMP > 0 && mpCost > remainingMP && mpCost < float.MaxValue)
                    {
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} -> {candidateTarget.CharacterName} skipped - MP cost {mpCost:F1} > remaining {remainingMP:F1}");
                        continue;
                    }

                    if (isPointTarget)
                    {
                        // ★ v3.1.28: 능력 정보 전달하여 범위 내 착지 위치 찾기
                        var landingPosition = FindGapCloserLandingPosition(situation.Unit, candidateTarget, gapCloser, situation);
                        if (landingPosition.HasValue)
                        {
                            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: Landing position found at ({landingPosition.Value.x:F1},{landingPosition.Value.z:F1}) for {candidateTarget.CharacterName}");

                            // ★ 게이트: 착지에서 어떤 공격으로도 적을 못 잡으면(착지 AoE 무효 = 게임 ResultType.Fail/
                            //   노데미지) 이 착지 스킵 → 다른 타겟 시도. 성공/실패 로그 검증: 성공=착지서 적 명중
                            //   (Hittable>0, AoE 가 적 타격), 실패=0. 모드가 RecalculateHittable 로 계산하고도
                            //   무시하던 신호를 사전 게이트화. (키벨라 죽음 강림 3회 헛점프 근본 해결.)
                            if (CountHittableFromPosition(situation, landingPosition.Value) == 0)
                            {
                                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: 착지 ({landingPosition.Value.x:F1},{landingPosition.Value.z:F1})에서 적 못 잡음(AoE 무효, 게임 Fail 예상) — 스킵");
                                continue;
                            }

                            var pointTarget = new TargetWrapper(landingPosition.Value);
                            string reason;
                            if (CombatAPI.CanUseAbilityOn(gapCloser, pointTarget, out reason))
                            {
                                remainingAP -= cost;
                                // ★ v3.5.34: MP도 차감
                                if (mpCost < float.MaxValue)
                                {
                                    remainingMP -= mpCost;
                                    if (remainingMP < 0) remainingMP = 0;
                                }
                                Log.Planning.Info($"[{roleName}] Position gap closer: {gapCloser.Name} -> near {candidateTarget.CharacterName} (AP:{cost:F1}, MP:{mpCost:F1})");
                                return PlannedAction.PositionalAttack(gapCloser, landingPosition.Value, $"Jump to {candidateTarget.CharacterName}", cost);
                            }
                            else
                            {
                                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} -> {candidateTarget.CharacterName} failed: {reason}");
                            }
                        }
                        else
                        {
                            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} -> {candidateTarget.CharacterName} - no landing position");
                        }
                    }
                    else
                    {
                        // ★ v3.7.88: Unit 타겟 갭클로저 - 실제 경로 검증 (게임 패스파인딩 활용)
                        // 기존 문제: CanUseAbilityOn()이 사거리 초과를 허용하는 경우가 있음
                        // 해결: FindPathChargeTB_Blocking으로 실제 도달 가능 여부 사전 검증

                        // 1. Charge 경로 검증
                        bool hasValidPath = false;
                        try
                        {
                            var agent = situation.Unit.View?.AgentASP;
                            if (agent != null)
                            {
                                var chargePath = TurnBasedPathfindingService.Instance.FindPathChargeTB_Blocking(
                                    agent,
                                    situation.Unit.Position,
                                    candidateTarget.Position,
                                    false,  // ignoreBlockers
                                    candidateTarget  // targetEntity
                                );
                                hasValidPath = chargePath?.path != null && chargePath.path.Count >= 2;

                                if (!hasValidPath)
                                {
                                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} -> {candidateTarget.CharacterName} - NO CHARGE PATH");
                                    continue;
                                }
                            }
                            else
                            {
                                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: Agent is null, skipping path validation");
                            }
                        }
                        catch (Exception ex)
                        {
                            if (Main.IsDebugEnabled) Log.Planning.Error(ex, $"[{roleName}] PlanGapCloser: Path validation error");
                        }

                        // 2. 기존 검증
                        var targetWrapper = new TargetWrapper(candidateTarget);
                        string reason;
                        if (CombatAPI.CanUseAbilityOn(gapCloser, targetWrapper, out reason))
                        {
                            remainingAP -= cost;
                            // ★ v3.5.34: MP도 차감
                            if (mpCost < float.MaxValue)
                            {
                                remainingMP -= mpCost;
                                if (remainingMP < 0) remainingMP = 0;
                            }
                            Log.Planning.Info($"[{roleName}] Gap closer: {gapCloser.Name} -> {candidateTarget.CharacterName} (AP:{cost:F1}, MP:{mpCost:F1}, pathOK={hasValidPath})");
                            return PlannedAction.Attack(gapCloser, candidateTarget, $"Gap closer on {candidateTarget.CharacterName}", cost);
                        }
                        else
                        {
                            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: {gapCloser.Name} -> {candidateTarget.CharacterName} failed: {reason}");
                        }
                    }
                }
            }

            // ★ v3.16.6: Walk + GapCloser 콤보 — 직접 점프 실패 시, 걸어가서 점프 시도
            // Death from Above (range=3) 같은 단거리 갭클로저가 먼 적에게 도달하는 핵심 경로
            if (gapClosers.Count > 0 && remainingMP > 0 && situation.CurrentMP > 0)
            {
                foreach (var gapCloser in gapClosers)
                {
                    float cost = CombatAPI.GetAbilityAPCost(gapCloser);
                    if (cost > remainingAP) continue;

                    var info = AbilityDatabase.GetInfo(gapCloser);
                    bool isPointTarget = info != null && (info.Flags & AbilityFlags.PointTarget) != 0;
                    if (!isPointTarget) continue;  // Walk+Jump은 PointTarget 전용

                    float gcRange = CombatAPI.GetAbilityRangeInTiles(gapCloser);
                    float maxReachWithWalk = gcRange + remainingMP + 1;  // +1 for adjacency

                    foreach (var candidateTarget in situation.Enemies)
                    {
                        if (candidateTarget == null || !candidateTarget.IsConscious) continue;
                        float dist = CombatCache.GetDistanceInTiles(situation.Unit, candidateTarget);

                        // 직접 점프로 도달 가능했으면 이미 위에서 처리됨
                        if (dist <= gcRange + 2) continue;
                        // Walk+Jump으로도 도달 불가
                        if (dist > maxReachWithWalk) continue;

                        // 적에게서 gcRange+1 타일 거리의 접근 위치 찾기
                        float approachRange = gcRange + 1;
                        AIRole role = situation.CharacterSettings?.Role ?? AIRole.Auto;
                        var walkDest = MovementAPI.FindMeleeAttackPositionSync(
                            situation.Unit, candidateTarget, approachRange, 0f,
                            role, null, situation.Enemies);

                        if (walkDest == null) continue;

                        // 도보 거리 검증
                        float walkDist = CombatAPI.MetersToTiles(Vector3.Distance(situation.Unit.Position, walkDest.Position));
                        if (walkDist > remainingMP) continue;

                        // 접근 위치에서 착지 지점 찾기 (casterOverridePosition 사용)
                        var landing = FindGapCloserLandingPosition(
                            situation.Unit, candidateTarget, gapCloser, situation, walkDest.Position);

                        if (!landing.HasValue) continue;

                        // 성공! Walk + GapCloser 콤보 생성
                        preMoveAction = PlannedAction.Move(walkDest.Position, $"Approach for {gapCloser.Name}");
                        remainingAP -= cost;
                        remainingMP -= walkDist;
                        if (remainingMP < 0) remainingMP = 0;

                        Log.Planning.Info($"[{roleName}] ★ Walk+GapCloser: walk {walkDist:F1} tiles → {gapCloser.Name} → near {candidateTarget.CharacterName} (dist={dist:F1}, gcRange={gcRange:F0})");
                        return PlannedAction.PositionalAttack(gapCloser, landing.Value, $"Jump to {candidateTarget.CharacterName} after walk", cost);
                    }
                }
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] PlanGapCloser: All GapClosers failed on all targets");
            return null;
        }

        /// <summary>
        /// ★ v3.5.34: PlanGapCloser 오버로드 (remainingMP 없는 버전 - 레거시 호환)
        /// ★ v3.16.6: out preMoveAction 추가
        /// </summary>
        public static PlannedAction PlanGapCloser(Situation situation, BaseUnitEntity target, ref float remainingAP, string roleName)
        {
            float remainingMP = situation.CurrentMP;
            PlannedAction preMove;
            return PlanGapCloser(situation, target, ref remainingAP, ref remainingMP, roleName, out preMove);
        }

        /// <summary>
        /// ★ v3.16.6: 5-param overload (Walk+Jump 미지원 — PlanMoveOrGapCloser 등에서 사용)
        /// Walk+Jump 콤보 결과는 무시하고 직접 점프만 반환
        /// </summary>
        public static PlannedAction PlanGapCloser(Situation situation, BaseUnitEntity target, ref float remainingAP, ref float remainingMP, string roleName)
        {
            float savedAP = remainingAP;
            float savedMP = remainingMP;
            PlannedAction preMove;
            var result = PlanGapCloser(situation, target, ref remainingAP, ref remainingMP, roleName, out preMove);
            if (preMove != null)
            {
                // Walk+Jump combo는 이 오버로드에서 미지원 — AP/MP 복원 후 null 반환
                remainingAP = savedAP;
                remainingMP = savedMP;
                return null;
            }
            return result;
        }

        /// <summary>
        /// ★ v3.0.81: 갭클로저 착지 위치 찾기
        /// ★ v3.1.28: 능력 범위 고려 - 스킬 범위 내에서만 착지 위치 선택
        /// ★ v3.6.11: 게임 로직 기반 재구현 - 적 주변 1타일에 착지
        ///
        /// 핵심: DeathFromAbove 등 Point 타겟 GapCloser는 적 위치가 아닌
        /// 적 주변 1타일 바깥의 빈 셀에 착지해야 함
        /// </summary>
        private static Vector3? FindGapCloserLandingPosition(BaseUnitEntity unit, BaseUnitEntity target, AbilityData gapCloserAbility, Situation situation = null, Vector3? casterOverridePosition = null)
        {
            // ★ v3.5.98: 능력 범위 확인 (타일 단위)
            float abilityRange = CombatAPI.GetAbilityRangeInTiles(gapCloserAbility);
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding: ability={gapCloserAbility.Name}, range={abilityRange:F1} tiles");

            // ★ v3.16.6: 캐스터 위치 오버라이드 (Walk+Jump 콤보용)
            Vector3 effectiveCasterPos = casterOverridePosition ?? unit.Position;

            // ★ v3.5.98: 타일 단위로 변환
            // ★ v3.16.6: 오버라이드 위치 기반 거리 계산
            float targetDistance = casterOverridePosition.HasValue
                ? CombatAPI.MetersToTiles(Vector3.Distance(effectiveCasterPos, target.Position))
                : CombatCache.GetDistanceInTiles(unit, target);

            // ★ v3.5.98: 적이 너무 멀면 갭클로저 사용 안 함
            // ★ v3.18.16: 하드코딩 2f → 실제 무기 근접 사거리 사용
            float meleeAttackRange = GetUnitMeleeRange(unit);
            float maxEffectiveRange = abilityRange + meleeAttackRange;
            if (targetDistance > maxEffectiveRange)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding: target too far ({targetDistance:F1} > {maxEffectiveRange:F1} tiles), skipping gap closer");
                return null;
            }

            // ★ v3.5.87: 순수 이동형 GapCloser만 착지 후 검증
            if (situation != null)
            {
                float gapCloserDamage = CombatAPI.EstimateDamage(gapCloserAbility, target);
                bool isDamagingGapCloser = gapCloserDamage > 0;

                if (!isDamagingGapCloser)
                {
                    float gapCloserCost = CombatAPI.GetAbilityAPCost(gapCloserAbility);
                    float apAfterLanding = situation.CurrentAP - gapCloserCost;

                    bool hasMeleeAfter = situation.AvailableAttacks != null &&
                        situation.AvailableAttacks.Any(a => a.IsMelee &&
                            CombatAPI.GetAbilityAPCost(a) <= apAfterLanding);
                    if (!hasMeleeAfter && apAfterLanding < 1f)
                    {
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] Movement-only GapCloser {gapCloserAbility.Name} skipped - no follow-up attack possible (AP after={apAfterLanding:F1})");
                        return null;
                    }
                }
            }

            // ★ v3.6.11: 게임 로직 기반 - 적 주변 1타일에서 착지 위치 찾기
            // GridAreaHelper.GetNodesSpiralAround 사용
            // ★ v3.18.18: DamagingAoE 회피 — 안전한 유닛이 AoE 안으로 착지하지 않도록
            bool avoidHazardZones = situation != null ? !situation.NeedsAoEEvacuation : !CombatAPI.IsUnitInHazardZone(unit);

            // ★ v3.18.24 / v3.19.2: Self-AoE 보유 여부 + 반경 검출 (칼날춤 등)
            // try 블록 밖에 선언하여 폴백 경로에서도 사용 가능
            bool hasSelfAoE = false;
            float selfAoERadius = 1f; // BladeDance 기본값 (InRangeInCells 1 타일)
            if (situation?.AvailableAttacks != null)
            {
                for (int i = 0; i < situation.AvailableAttacks.Count; i++)
                {
                    if (CombatAPI.IsSelfTargetedAoEAttack(situation.AvailableAttacks[i]))
                    {
                        hasSelfAoE = true;
                        float r = CombatAPI.GetAoERadius(situation.AvailableAttacks[i]);
                        if (r > selfAoERadius) selfAoERadius = r;
                    }
                }
                if (hasSelfAoE && Main.IsDebugEnabled)
                    Log.Planning.Debug($"[MovementPlanner] GapCloser: Self-AoE detected, radius={selfAoERadius:F1} — will penalize ally-adjacent positions");
            }

            try
            {
                var targetNode = target.CurrentUnwalkableNode;
                if (targetNode == null)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding: target has no valid node");
                    return null;
                }

                // 적 주변 1타일의 노드들을 나선형으로 탐색
                var nodesAroundTarget = GridAreaHelper.GetNodesSpiralAround(
                    targetNode,
                    target.SizeRect,
                    1  // ★ 핵심: 적 바로 옆 1타일
                );

                Vector3? bestLandingPos = null;
                float bestScore = float.MinValue;

                foreach (var node in nodesAroundTarget)
                {
                    if (node == null || !node.Walkable)
                        continue;

                    // 다른 유닛이 점유 중인지 확인
                    if (node.TryGetUnit(out var occupant) && occupant != null && occupant.IsConscious && occupant != unit)
                        continue;

                    // ★ v3.16.6: 캐스터 자신이 점유한 노드 제외 (AbilityTargetEmptyCell 충돌 방지)
                    // 캐스터가 이미 서 있는 위치에는 착지 불가 (게임 제한: 빈 셀만 타겟 가능)
                    if (!casterOverridePosition.HasValue && unit.GetOccupiedNodes().Contains(node))
                        continue;

                    // ★ v3.7.63: BattlefieldGrid 검증 추가
                    if (!BattlefieldGrid.Instance.ValidateNode(unit, node))
                        continue;

                    Vector3 nodePos = node.Vector3Position;

                    // ★ v3.18.18: DamagingAoE 안 착지 방지
                    if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(nodePos, unit))
                    {
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] GapCloser node ({nodePos.x:F1},{nodePos.z:F1}) in damaging AoE — skipped");
                        continue;
                    }

                    // ★ 능력 사거리 체크 (캐스터 → 착지 위치)
                    // ★ v3.16.6: 오버라이드 위치 기반 거리 계산
                    float distFromCaster = CombatAPI.MetersToTiles(Vector3.Distance(effectiveCasterPos, nodePos));
                    if (distFromCaster > abilityRange)
                    {
                        if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] Node at ({nodePos.x:F1},{nodePos.z:F1}) out of ability range ({distFromCaster:F1} > {abilityRange:F1})");
                        continue;
                    }

                    // ★ v3.18.24: 스코어 기반 선택 — Self-AoE 아군 근접 페널티
                    float candidateScore = -distFromCaster; // 기본: 가까울수록 높은 점수 (거리 차이 ~0-2)

                    if (hasSelfAoE && situation.Allies != null)
                    {
                        int nearbyAllies = 0;
                        for (int a = 0; a < situation.Allies.Count; a++)
                        {
                            var ally = situation.Allies[a];
                            if (ally == null || ally == unit) continue;
                            float allyDist = CombatAPI.MetersToTiles(Vector3.Distance(nodePos, ally.Position));
                            if (allyDist <= selfAoERadius)
                                nearbyAllies++;
                        }
                        candidateScore -= nearbyAllies * 100f; // 아군 1명당 -100 (거리 차이를 압도)
                        if (Main.IsDebugEnabled && nearbyAllies > 0)
                            Log.Planning.Debug($"[MovementPlanner] GapCloser node ({nodePos.x:F1},{nodePos.z:F1}): {nearbyAllies} allies within selfAoE range {selfAoERadius:F1}, score={candidateScore:F1}");
                    }

                    if (candidateScore > bestScore)
                    {
                        bestScore = candidateScore;
                        bestLandingPos = nodePos;
                    }
                }

                if (bestLandingPos.HasValue)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding: found landing at ({bestLandingPos.Value.x:F1},{bestLandingPos.Value.z:F1}), score={bestScore:F1}");
                    return bestLandingPos;
                }

                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding: no valid landing position around target");
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Planning.Error(ex, $"[MovementPlanner] FindGapCloserLanding grid search failed");
            }

            // ★ 폴백: MovementAPI 사용 (기존 로직)
            // ★ v3.18.16: 하드코딩 2f → 실제 무기 근접 사거리 + 착지→타겟 거리 검증
            AIRole role = situation?.CharacterSettings?.Role ?? AIRole.Auto;
            // ★ v3.8.50: 근접 AOE 스플래시 보너스 전달
            var bestMeleeAoE = situation?.AvailableAttacks != null
                ? CombatHelpers.GetBestMeleeAoEAbility(situation.AvailableAttacks)
                : null;
            var meleePosition = MovementAPI.FindMeleeAttackPositionSync(
                unit, target, meleeAttackRange, 0f,
                role,
                bestMeleeAoE,
                situation?.Enemies);

            // ★ v3.18.18: 폴백 착지 위치도 DamagingAoE 체크
            if (meleePosition != null && avoidHazardZones && CombatAPI.IsPositionInHazardZone(meleePosition.Position, unit))
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding (fallback): melee position in damaging AoE — rejected");
                meleePosition = null;
            }

            // ★ v3.19.2: 폴백 착지 위치에도 Self-AoE 아군 안전성 적용
            // 기존: spiral search만 self-AoE 페널티 적용 → 폴백은 아군 밀집 지역에 착지 가능
            // 수정: Self-AoE 보유 시, 폴백 위치 근처에 아군 2+ → 경고 로그 (착지 후 BladeDance 불가)
            if (meleePosition != null && hasSelfAoE && situation?.Allies != null)
            {
                int nearbyAllies = 0;
                for (int a = 0; a < situation.Allies.Count; a++)
                {
                    var ally = situation.Allies[a];
                    if (ally == null || ally == unit) continue;
                    float allyDist = CombatAPI.MetersToTiles(Vector3.Distance(meleePosition.Position, ally.Position));
                    if (allyDist <= selfAoERadius)
                        nearbyAllies++;
                }
                if (nearbyAllies >= 2)
                {
                    Log.Planning.Info($"[MovementPlanner] GapCloser fallback: WARNING — {nearbyAllies} allies within selfAoE range {selfAoERadius:F1} at landing position. Self-AoE after landing may hit allies.");
                    // Self-AoE 유닛이 아군 밀집 지역에 착지하면 BladeDance 사용이 위험
                    // 하지만 갭클로저의 주 목적(적에게 도달)은 유효하므로 착지는 허용
                    // Phase 5.7(Self-AoE)에서 AoESafetyChecker가 최종 차단
                }
            }

            if (meleePosition != null)
            {
                float distToLandingTiles = CombatAPI.MetersToTiles(Vector3.Distance(effectiveCasterPos, meleePosition.Position));
                // ★ v3.18.16: 착지→타겟 거리도 검증 (착지 후 실제로 공격 가능한지)
                float distLandingToTarget = CombatAPI.MetersToTiles(Vector3.Distance(meleePosition.Position, target.Position));
                if (distToLandingTiles <= abilityRange && distLandingToTarget <= meleeAttackRange + 0.5f)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding (fallback): melee position at caster-dist={distToLandingTiles:F1}, target-dist={distLandingToTarget:F1} tiles (meleeRange={meleeAttackRange:F0})");
                    return meleePosition.Position;
                }
                else if (Main.IsDebugEnabled)
                {
                    Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding (fallback): rejected — caster-dist={distToLandingTiles:F1} (max={abilityRange:F1}), target-dist={distLandingToTarget:F1} (max={meleeAttackRange + 0.5f:F1})");
                }
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] FindGapCloserLanding: all methods failed");
            return null;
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
                var bestPosition = MovementAPI.FindRangedAttackPositionSync(
                    unit,
                    situation.Enemies,
                    weaponRange,
                    situation.MinSafeDistance,
                    effectiveMP,
                    role,
                    situation.LastMoveOrigin,  // ★ v3.74.2: 진동 방지
                    situation                  // Phase 4-full: AllyProtectionBonus 계산 위해 전달
                );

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
                    // FindRangedAttackPositionSync가 null = 안전한 공격 위치 없음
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

                // ★ v3.18.16: GetUnitMeleeRange 헬퍼 사용
                float meleeRange = GetUnitMeleeRange(unit);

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
            // ★ v3.111.13: 임시턴 스킵 — AP/MP 부족으로 fallback이 엉뚱한 위치 반환 가능.
            //   v3.111.9 sprinkle(DPS:1121, Support:485) push-down.
            if (situation.IsExtraTurn)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[MovementPlanner] {situation.Unit?.CharacterName}: PlanPostActionSafeRetreat — skip (extra turn)");
                return null;
            }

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
        /// FindRetreatPositionSync 사용 (FindRangedAttackPositionSync 아님!):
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
            if (situation.IsExtraTurn)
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
            float returnableTiles = returnableMP / CombatAPI.GridCellSize;
            maxSafeDistance = Math.Max(maxSafeDistance, weaponRange + returnableTiles);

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

        /// <summary>
        /// ★ v3.18.16: 유닛의 실제 근접 무기 사거리 (타일)
        /// PrimaryHand의 IsMelee 무기 AttackRange 사용, 폴백 2f
        /// </summary>
        private static float GetUnitMeleeRange(BaseUnitEntity unit)
        {
            float meleeRange = 2f;  // 기본 근접 사거리
            try
            {
                var primaryHand = unit.Body?.PrimaryHand;
                if (primaryHand?.HasWeapon == true && primaryHand.Weapon.Blueprint.IsMelee)
                {
                    int attackRange = primaryHand.Weapon.AttackRange;
                    if (attackRange > 0 && attackRange < 100)
                        meleeRange = attackRange;
                }
            }
            catch (Exception ex) { if (Main.IsDebugEnabled) Log.Planning.Error(ex, $"[MovePlanner] GetUnitMeleeRange"); }
            return meleeRange;
        }

        // ★ v3.9.24: GetWeaponRange() 삭제 — CombatAPI.GetWeaponRangeProfile()로 중앙집중화

        /// <summary>
        /// ★ v3.8.44: 유효 사거리 결정 (공격 Phase 컨텍스트 우선)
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
