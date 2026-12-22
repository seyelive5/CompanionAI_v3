using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using Kingmaker.View.Covers;
using UnityEngine;
using CompanionAI_v3.Core;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.Diagnostics;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Settings;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Plans
{
    /// <summary>
    /// ★ v3.7.91: Overseer 전략 (사역마 중심 전투)
    ///
    /// 핵심 차이점 (DPSPlan 대비):
    /// 1. Phase 순서: HeroicAct(Overcharge) FIRST → Familiar abilities (Momentum 활성화 후 WarpRelay)
    /// 2. 사역마 능력이 PRIMARY, 마스터 공격은 SECONDARY
    /// 3. 후퇴 시 사역마 스킬 사거리 내로 제한
    /// </summary>
    public class OverseerPlan : BasePlan
    {
        protected override string RoleName => "Overseer";

        public override TurnPlan CreatePlan(Situation situation, TurnState turnState)
        {
            // ★ v3.104.0: CreatePlan 진입 시 버프 중복 추적 초기화
            ResetPlannedBuffTracking();

            var actions = new List<PlannedAction>();
            float remainingAP = situation.CurrentAP;
            float remainingMP = situation.CurrentMP;

            // 사역마가 없으면 DPS 폴백 (하지만 이 Plan이 선택되었다면 사역마가 있어야 함)
            if (!situation.HasFamiliar)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] Warning: No familiar detected, unexpected state");
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] CreatePlan: AP={remainingAP:F1}, MP={remainingMP:F1}, " +
                $"FamiliarType={situation.FamiliarType}, HasFamiliar={situation.HasFamiliar}");

            // ★ v3.19.4: 통합 AP 예산 — CreateAPBudget 팩토리 + CalculateMasterMinAttackAP
            var budget = CreateAPBudget(situation, remainingAP, CalculateMasterMinAttackAP(situation));
            Log.Planning.Info($"[Overseer] {budget}");

            // ★ v3.22.0: 전략 평가/재사용 — BasePlan.EvaluateOrReuseStrategy()로 통합
            TurnStrategy strategy = EvaluateOrReuseStrategy(situation, turnState, ref budget, "Overseer", Settings.AIRole.Overseer);

            // ★ v3.12.0: Phase 0~1.5 공통 처리 (Ultimate, AoE대피, 긴급힐, 재장전)
            var earlyReturn = ExecuteCommonEarlyPhases(actions, situation, ref remainingAP);
            if (earlyReturn != null) return earlyReturn;

            // ★ v3.19.0: Phase 1.55 — 무기 전환 (현재 무기 무용/비효율 시)
            if (situation.WeaponRotationAvailable
                && (!situation.HasHittableEnemies || ShouldSwitchForEffectiveness(situation))
                && ShouldSwitchFirst(situation))
            {
                var switchActions = PlanWeaponSetRotationAttack(situation, ref remainingAP);
                if (switchActions.Count > 0)
                {
                    actions.AddRange(switchActions);
                    Log.Planning.Info($"[Overseer] Phase 1.55: Switch-First — switching weapon for better effectiveness");
                    return CreatePlanWithSnapshot(actions, TurnPriority.DirectAttack, "Overseer weapon switch-first", situation);
                }
            }

            // ★ v3.40.0: Phase 1.8 — Cautious/Confident Approach 스탠스 선택 (Overseer = 공격 우선)
            var approachStance = PlanApproachStance(situation, preferOffensive: true);
            if (approachStance != null) actions.Add(approachStance);

            // Phase 2: 영웅적 행위. 과충전이면 사역마 단계가 여기서 끊고 다시 계획한다.
            var heroicAction = PlanHeroicAct(situation, ref remainingAP);
            if (heroicAction != null) actions.Add(heroicAction);

            // Phase 3: 사역마
            var plannedAbilityGuids = new HashSet<string>();
            var familiarPlan = ExecuteFamiliarPhase(
                actions, situation, ref remainingAP, ref remainingMP, plannedAbilityGuids,
                budget.PostMoveReserved, protectFirst: false);
            if (familiarPlan != null) return familiarPlan;

            // ══════════════════════════════════════════════════════════════
            // Phase 4: Support Buffs (위치 버프 등)
            // ══════════════════════════════════════════════════════════════
            // ★ v3.14.0: Phase 4 — 공통 위치 버프
            var usedBuffGuids = new HashSet<string>();
            int positionalBuffCount = ExecutePositionalBuffPhase(actions, situation, ref remainingAP, usedBuffGuids);
            if (positionalBuffCount > 0)
                Log.Planning.Info($"[Overseer] Phase 4: {positionalBuffCount} Positional Buffs planned");

            // Stratagem
            var stratagemAction = PlanStratagem(situation, ref remainingAP);
            if (stratagemAction != null)
            {
                actions.Add(stratagemAction);
                Log.Planning.Info($"[Overseer] Phase 4: Stratagem");
            }

            // Marker
            // ★ v3.9.50: NearestEnemy → BestTarget (실제 공격 대상과 일치)
            if (situation.AvailableMarkers.Count > 0 && situation.BestTarget != null)
            {
                var markerAction = PlanMarker(situation, situation.BestTarget, ref remainingAP);
                if (markerAction != null)
                {
                    actions.Add(markerAction);
                    Log.Planning.Info($"[Overseer] Phase 4: Marker");
                }
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 4.5: 아군 버프. 사역마로 이미 퍼뜨린 것은 제외한다.
            // 마스터의 최소 공격 AP 와 턴 종료 능력 AP 는 남겨 둔다.
            // ══════════════════════════════════════════════════════════════
            PlanAllyBuffs(actions, situation, ref remainingAP, new AllyBuffTracking(plannedAbilityGuids),
                budget.MasterMinAttackReserved + budget.TurnEndingReserved);

            // ══════════════════════════════════════════════════════════════
            // Phase 4.9: 전략 옵션 평가 (마스터 공격 전 이동 필요 여부 결정)
            // ★ v3.8.76: TacticalOptionEvaluator - 사역마 Phase는 영향 없음
            // ══════════════════════════════════════════════════════════════
            // ★ v3.18.16: Phase 4.9 갭클로저 추적 → Phase 5.6 중복 방지
            bool didPlanGapCloserPhase49 = false;
            TacticalEvaluation tacticalEval = EvaluateTacticalOptions(actions, situation);
            if (tacticalEval != null && tacticalEval.WasEvaluated)
            {
                bool shouldMoveBeforeAttack;
                bool shouldDeferRetreat;
                var tacticalMoveAction = ApplyTacticalStrategy(tacticalEval, situation,
                    out shouldMoveBeforeAttack, out shouldDeferRetreat);

                if (tacticalMoveAction != null)
                {
                    // ★ v3.16.4: MoveToAttack이면 갭클로저와 비교
                    if (tacticalEval.ChosenStrategy == TacticalStrategy.MoveToAttack)
                    {
                        PlannedAction gcPreMove;
                        var gcAction = EvaluateGapCloserAsAttack(
                            actions, situation, ref remainingAP, ref remainingMP, out gcPreMove);

                        if (gcAction != null)
                        {
                            // ★ v3.16.6: Walk+Jump 콤보 시 사전 이동 추가
                            if (gcPreMove != null) actions.Add(gcPreMove);
                            actions.Add(gcAction);
                            didPlanGapCloserPhase49 = true;  // ★ v3.18.16
                            Log.Planning.Info($"[Overseer] Phase 4.9: GapCloser replaces MoveToAttack{(gcPreMove != null ? " (walk+jump)" : "")}");
                            RecalculateHittableAfterPlannedMove(actions, situation);
                        }
                        else
                        {
                            actions.Add(tacticalMoveAction);
                            Log.Planning.Info($"[Overseer] Phase 4.9: Tactical pre-attack move");
                        }
                    }
                    else
                    {
                        actions.Add(tacticalMoveAction);
                        Log.Planning.Info($"[Overseer] Phase 4.9: Tactical pre-attack move");
                    }
                }
                else if (!situation.HasHittableEnemies)
                {
                    // ★ v3.16.4: 모든 전략 불가능 (MP=0, LOS 없음 등) → 갭클로저로 돌파
                    PlannedAction gcPreMove;
                    var gcAction = EvaluateGapCloserAsAttack(
                        actions, situation, ref remainingAP, ref remainingMP, out gcPreMove);

                    if (gcAction != null)
                    {
                        if (gcPreMove != null) actions.Add(gcPreMove);
                        actions.Add(gcAction);
                        didPlanGapCloserPhase49 = true;  // ★ v3.18.16
                        Log.Planning.Info($"[Overseer] Phase 4.9: GapCloser as last resort{(gcPreMove != null ? " (walk+jump)" : "")}");
                        RecalculateHittableAfterPlannedMove(actions, situation);
                    }
                }
            }

            // ★ v3.8.86: Phase 4.95 - ClearMP 공격 전 선제 후퇴
            // ClearMPAfterUse 능력 사용 시 MP 전부 제거 → 사용 전에 안전 위치로 이동
            bool hasMoveInPlanOverseer = CollectionHelper.Any(actions, a => a.Type == ActionType.Move);
            if (!hasMoveInPlanOverseer)
            {
                var clearMPRetreat = PlanPreemptiveRetreatForClearMPAbility(actions, situation, ref remainingMP);
                if (clearMPRetreat != null)
                {
                    actions.Add(clearMPRetreat);
                    Log.Planning.Info("[Overseer] Phase 4.95: Preemptive retreat before ClearMP ability");

                    RecalculateHittableAfterPlannedMove(actions, situation);
                }
            }

            // ══════════════════════════════════════════════════════════════
            // ★ v3.34.0: Phase 4.955 - 마스터 공격 전 PreAttackBuff
            // DPSPlan Phase 4에 해당 — 오버시어 마스터도 공격 전 버프 사용
            // Wildfire, Devastating Attack, Controlled Shot 등 상황별 최적 선택
            // ══════════════════════════════════════════════════════════════
            if (situation.HasHittableEnemies && remainingAP >= 2f && !situation.HasBuffedThisTurn)
            {
                float attackReservedAP = situation.PrimaryAttack != null
                    ? CombatAPI.GetAbilityAPCost(situation.PrimaryAttack)
                    : 1f;
                var masterBuff = PlanAttackBuffWithReservation(situation, ref remainingAP, attackReservedAP);
                if (masterBuff != null)
                {
                    actions.Add(masterBuff);
                    Log.Planning.Info($"[Overseer] Phase 4.955: Master PreAttackBuff: {masterBuff.Ability?.Name}");
                }
            }

            // ★ v3.36.0: Phase 4.955b — 나머지 0 AP 공격 버프 전부 사용
            PlanFreeAttackBuffs(actions, situation);

            // ══════════════════════════════════════════════════════════════
            // ★ v3.18.0: Phase 4.96~4.97: AoE 공격 (마스터 직접 공격)
            // DPSPlan Phase 4.3b/4.4에 해당 — 오버시어도 마스터 AoE 활용
            // ══════════════════════════════════════════════════════════════
            bool didPlanAoE = false;
            var plannedTargetIds = new HashSet<string>();

            // Phase 4.96: Melee AoE (근접 오버시어만)
            if (!situation.PrefersRanged && remainingAP >= 1f)
            {
                var meleeAoE = PlanMeleeAoE(situation, ref remainingAP);
                if (meleeAoE != null)
                {
                    actions.Add(meleeAoE);
                    didPlanAoE = true;
                    ExcludeSpentAttacks(meleeAoE, actions, situation, plannedAbilityGuids);
                    Log.Planning.Info($"[Overseer] Phase 4.96: Melee AoE planned");
                }
            }

            // Phase 4.97: Point-target AoE + Unit-targeted AoE (근접/원거리 공통)
            // ★ v3.19.0: 전략이 AoE 추천 시 적 수 조건 완화
            int minEnemiesForAoE = ClusterDetector.MIN_CLUSTER_SIZE;
            bool strategyRecommendsAoE = strategy?.ShouldPrioritizeAoE == true;
            if (!didPlanAoE && remainingAP >= 1f && situation.HasAoEAttacks &&
                (strategyRecommendsAoE || situation.Enemies.Count >= minEnemiesForAoE))
            {
                UnityEngine.Vector3? effPos = GetPlannedCasterPosition(actions, situation);

                var aoE = PlanAoEAttack(situation, ref remainingAP, effPos);
                if (aoE != null)
                {
                    actions.Add(aoE);
                    didPlanAoE = true;
                    ExcludeSpentAttacks(aoE, actions, situation, plannedAbilityGuids);
                    Log.Planning.Info($"[Overseer] Phase 4.97: Point-target AoE planned{(effPos.HasValue ? " (from destination)" : "")}");
                }
                if (!didPlanAoE)
                {
                    var unitAoE = PlanUnitTargetedAoE(situation, ref remainingAP, effPos);
                    if (unitAoE != null)
                    {
                        actions.Add(unitAoE);
                        didPlanAoE = true;
                        ExcludeSpentAttacks(unitAoE, actions, situation, plannedAbilityGuids);
                        Log.Planning.Info($"[Overseer] Phase 4.97b: Unit-targeted AoE planned{(effPos.HasValue ? " (from destination)" : "")}");
                    }
                }
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 5: Master Attack (SECONDARY)
            // ★ v3.18.0: "안전한 원거리 공격만" → 근접/원거리 공통 공격
            // ══════════════════════════════════════════════════════════════
            bool didPlanAttack = didPlanAoE || didPlanGapCloserPhase49;  // ★ v3.18.0: AoE가 공격으로 인정 | ★ v3.18.16: Phase 4.9 갭클로저 중복 방지
            // ★ v3.8.44: 공격 실패 이유 추적 (이동 Phase에 전달)
            var attackContext = new AttackPhaseContext();
            int attacksPlanned = 0;

            // ★ v3.19.2: APBudget.CanAfford()로 강제 — TurnEnding + Strategy 예약을 중앙 검증
            ExcludeSpentAttacks(actions, situation, plannedAbilityGuids);
            while (budget.CanAfford(0, remainingAP) && situation.HasHittableEnemies && attacksPlanned < MAX_ATTACKS_PER_PLAN)
            {
                // 앞서 뽑힌 공격이 돌진이면 다음 공격은 착지점에서 나간다
                attackContext.PlannedPosition = GetPlannedCasterPosition(actions, situation);
                // ★ v3.8.44: attackContext 전달 - 실패 이유 기록
                var attackAction = PlanAttack(situation, ref remainingAP, attackContext,
                    excludeTargetIds: plannedTargetIds,
                    excludeAbilityGuids: plannedAbilityGuids);

                if (attackAction == null) break;

                actions.Add(attackAction);
                didPlanAttack = true;
                attacksPlanned++;

                // MP 차감
                if (attackAction.Ability != null)
                {
                    remainingMP -= CombatAPI.GetAbilityMPCost(attackAction.Ability);
                    if (remainingMP < 0) remainingMP = 0;
                }

                // 타겟/능력 제외 목록 업데이트
                // ★ v3.8.30: 적이 1명일 때는 타겟/능력 모두 제외하지 않음 (동일 능력으로 재공격 허용)
                var targetEntity = attackAction.Target?.Entity as BaseUnitEntity;
                if (targetEntity != null && situation.HittableEnemies.Count > 1)
                    plannedTargetIds.Add(targetEntity.UniqueId);

                ExcludeSpentAttacks(attackAction, actions, situation, plannedAbilityGuids);
            }

            // ★ v3.19.2: TurnEnding AP 복원 불필요 — budget.CanAfford()가 예약을 내부 처리

            if (didPlanAttack)
            {
                Log.Planning.Info($"[Overseer] Phase 5: {attacksPlanned} attacks planned");
            }

            // ★ v3.8.72: Hittable mismatch 사후 보정
            HandleHittableMismatch(situation, didPlanAttack, attackContext);
            if (LeavesNoMP(actions, situation)) remainingMP = 0f;

            // ══════════════════════════════════════════════════════════════
            // ★ v3.18.0: Phase 5.6 — GapCloser 폴백 (근접 오버시어)
            // DPSPlan Phase 5.6 대응 — 일반 공격 실패 시 갭클로저로 돌파
            // ══════════════════════════════════════════════════════════════
            // ★ v3.40.8: 면역 적에게 갭클로저 낭비 방지
            if (!didPlanAttack && !situation.PrefersRanged && situation.NearestEnemy != null
                && !CombatAPI.IsTargetImmuneToDamage(situation.NearestEnemy, situation.Unit))
            {
                Log.Planning.Info($"[Overseer] Phase 5.6: Trying GapCloser fallback");
                PlannedAction gcPreMove;
                var gc = PlanGapCloser(actions, situation, situation.NearestEnemy,
                    ref remainingAP, ref remainingMP, out gcPreMove);
                if (gc != null)
                {
                    if (gcPreMove != null) actions.Add(gcPreMove);
                    actions.Add(gc);
                    didPlanAttack = true;
                    Log.Planning.Info($"[Overseer] Phase 5.6: GapCloser fallback success" +
                        (gcPreMove != null ? " (walk+jump)" : ""));
                }
            }

            // ══════════════════════════════════════════════════════════════
            // ★ v3.18.0: Phase 5.7 — Self-AoE 피니셔 (BladeDance 등)
            // ClearMP이므로 공격 후 사용. 근접/원거리 공통.
            // ══════════════════════════════════════════════════════════════
            if (remainingAP >= 1f)
            {
                var selfAoE = PlanSelfTargetedAoE(actions, situation, ref remainingAP);
                if (selfAoE != null)
                {
                    actions.Add(selfAoE);
                    didPlanAttack = true;
                    Log.Planning.Info($"[Overseer] Phase 5.7: Self-AoE finisher");
                }
            }

            // ★ v3.36.0: Phase 5.8 — 0 AP 공격 소진
            if (PlanZeroAPAttacks(actions, situation, plannedAbilityGuids, GetPlannedCasterPosition(actions, situation)))
                didPlanAttack = true;

            // ══════════════════════════════════════════════════════════════
            // Phase 6: PostAction (Run and Gun 등)
            // ══════════════════════════════════════════════════════════════
            if (situation.HasPerformedFirstAction || didPlanAttack)
            {
                var postAction = PlanPostAction(situation, ref remainingAP, didPlanAttack);
                if (postAction != null)
                {
                    actions.Add(postAction);

                    // MP 회복 예측
                    float expectedMP = AbilityDatabase.GetExpectedMPRecovery(postAction.Ability);
                    if (expectedMP > 0 && !situation.MovementBlocked)
                    {
                        remainingMP += expectedMP;
                        Log.Planning.Info($"[Overseer] Phase 6: {postAction.Ability.Name} will restore ~{expectedMP:F0} MP");
                    }
                }
            }

            // ★ v3.42.0: Phase 6.5 — 여유 아군 치유 (메디킷 등)
            var oppHealActions = PlanOpportunisticAllyHeal(situation, ref remainingAP, remainingMP);
            if (oppHealActions != null)
            {
                actions.AddRange(oppHealActions);
                remainingMP = 0;
                Log.Planning.Info($"[Overseer] Phase 6.5: Opportunistic ally heal");
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 7: Retreat (사역마 사거리 내) ★핵심★
            // 일반 후퇴와 달리 사역마 스킬 사거리 내로 제한
            // ★ v3.8.13: RangePreference 반영 - 근접 선호시 후퇴 안 함
            // ══════════════════════════════════════════════════════════════
            bool hasMoveInPlan = actions.Any(a => a.Type == ActionType.Move ||
                (a.Type == ActionType.Attack && a.Ability != null && AbilityDatabase.IsGapCloser(a.Ability)));

            // ★ v3.8.13: 근접 선호시 후퇴하지 않음 (ShouldRetreat는 PreferRanged만 true)
            bool shouldRetreat = ShouldRetreat(situation);

            if (!hasMoveInPlan && shouldRetreat && remainingMP > 0)
            {
                var retreatAction = PlanOverseerRetreat(situation, remainingMP);
                if (retreatAction != null)
                {
                    actions.Add(retreatAction);
                    hasMoveInPlan = true;
                    Log.Planning.Info($"[Overseer] Phase 7: Retreat within familiar ability range");
                }
            }

            // ★ v3.34.0: Phase 7.8 — 이동 전 MP 버프 (적이 사거리 밖이고 MP 부족 시)
            if (!didPlanAttack && situation.NeedsReposition && situation.MPBuffAbility != null)
            {
                var mpBuff = PlanMPBuffBeforeMove(situation, ref remainingAP, ref remainingMP);
                if (mpBuff != null)
                    actions.Add(mpBuff);
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 8: Movement (필요시) ★v3.7.97: 사역마 사거리 내로 제한★
            // ★ v3.8.13: 거리 선호 반영 - 근접 선호시 적 접근, 원거리 선호시 거리 유지
            // ══════════════════════════════════════════════════════════════
            bool canMove = situation.CanMove || remainingMP > 0;
            // ★ v3.8.45: 원거리 + AvailableAttacks=0 → 적에게 접근 무의미
            bool noAttackNoApproach = situation.PrefersRanged && situation.AvailableAttacks.Count == 0;
            // NeedsReposition도 noAttackNoApproach 적용
            bool needsMovement = (situation.NeedsReposition || (!didPlanAttack && situation.HasLivingEnemies)) && !noAttackNoApproach;

            // ★ v3.8.14: 근접 선호시 적에게 접근 필요 여부 체크
            // 핵심 변경: HasHittableEnemies가 아닌 HasMeleeHittableEnemies를 사용
            // 이유: 폴백(원거리)으로 Hittable이 되어도 근접 캐릭터는 적에게 접근해야 함
            bool prefersApproach = situation.RangePreference == RangePreference.PreferMelee;
            bool needsApproach = prefersApproach && situation.HasLivingEnemies && !situation.HasMeleeHittableEnemies;

            if (!hasMoveInPlan && (needsMovement || needsApproach) && canMove && remainingMP > 0)
            {
                // ★ v3.8.13: 근접 선호시 적 접근, 아니면 사역마 사거리 내 이동
                PlannedAction moveAction;
                if (needsApproach)
                {
                    // 근접 선호: 적에게 접근 (일반 이동 로직 사용)
                    moveAction = PlanMoveToEnemy(situation);
                    if (moveAction != null)
                    {
                        Log.Planning.Info($"[Overseer] Phase 8: Approach enemy (PreferMelee)");
                    }
                }
                else
                {
                    // 원거리/적응형: 사역마 사거리 내에서 안전한 위치로 이동
                    // ★ v3.8.44: HasHittableEnemies → attackContext.ShouldForceMove (실패 이유 기반)
                    moveAction = PlanOverseerMovement(situation, remainingMP, !didPlanAttack && attackContext.ShouldForceMove);
                    if (moveAction != null)
                    {
                        Log.Planning.Info($"[Overseer] Phase 8: Movement (within familiar range)");
                    }
                }

                if (moveAction != null)
                {
                    actions.Add(moveAction);

                    // ★ v3.8.47: 이동 후 공격 (Post-Move Attack)
                    // 근접 접근 후 즉시 공격 시도 - DPS/Tank/Support와 동일 패턴
                    // 문제: 근접 선호 오버시어가 이동만 하고 공격하지 않음
                    // 원인: Phase 5(공격) → Phase 8(이동) 순서라 이동 후 공격 기회 없음
                    // ★ v3.40.8: 면역 적에게 PostMoveAttack 방지
                    if (needsApproach && remainingAP > 0 && situation.NearestEnemy != null
                        && !CombatAPI.IsTargetImmuneToDamage(situation.NearestEnemy, situation.Unit))
                    {
                        UnityEngine.Vector3? moveDestination = GetPlannedCasterPosition(actions, situation);
                        var postMoveAttack = PlanPostMoveAttack(situation, situation.NearestEnemy, ref remainingAP, moveDestination);
                        if (postMoveAttack != null)
                        {
                            actions.Add(postMoveAttack);
                            didPlanAttack = true;
                            Log.Planning.Info($"[Overseer] Phase 8: Post-move attack after approach");
                        }
                    }
                }
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 8.5: 원거리 안전 후퇴 ★v3.8.45★
            // Phase 7 후퇴가 실행되지 않은 경우의 안전망
            // ══════════════════════════════════════════════════════════════
            bool hasMoveAfterPhase8 = actions.Any(a => a.Type == ActionType.Move ||
                (a.Type == ActionType.Attack && a.Ability != null && AbilityDatabase.IsGapCloser(a.Ability)));

            if (!hasMoveAfterPhase8 && remainingMP > 0 && situation.CanMove && situation.PrefersRanged)
            {
                bool needsSafeRetreat = false;
                string retreatReason = "";

                if (situation.NearestEnemy != null && situation.NearestEnemyDistanceTiles < situation.MinSafeDistance * 1.2f)
                {
                    needsSafeRetreat = true;
                    retreatReason = $"enemy too close ({situation.NearestEnemyDistanceTiles:F1}t)";
                }

                // ★ v3.110.18: Frontline 제거 — 아군 평균보다 전진한 상태면 후퇴
                if (situation.AvgAllyDistanceToNearestEnemy > 0f)
                {
                    float forwardOffset = situation.GetForwardOffsetFromAllies(situation.Unit.Position);
                    if (forwardOffset > 3f)
                    {
                        needsSafeRetreat = true;
                        retreatReason = $"ahead of party ({forwardOffset:F1}m forward)";
                    }
                }

                if (needsSafeRetreat)
                {
                    // ★ v3.18.0: PlanOverseerRetreat 사용 → 사역마 사거리 내 후퇴
                    var safeRetreatAction = PlanOverseerRetreat(situation, remainingMP);
                    if (safeRetreatAction != null)
                    {
                        actions.Add(safeRetreatAction);
                        // 플래그를 갱신하지 않으면 Phase 8.7 이 같은 턴에 두 번째 Move 를 추가한다.
                        // 두 이동 모두 이동 전 위치·동일 remainingMP 기준으로 계산되어 서로 모순된다.
                        hasMoveAfterPhase8 = true;
                        Log.Planning.Info($"[Overseer] Phase 8.5: Safe retreat: {retreatReason}");
                    }
                }
            }

            // ★ v3.8.74: Phase 8.7 - Tactical Reposition (공격 쿨다운 시 다음 턴 최적 위치)
            if (!hasMoveAfterPhase8 && noAttackNoApproach && remainingMP > 0 && situation.HasLivingEnemies)
            {
                var tacticalRepos = PlanTacticalReposition(situation, remainingMP);
                if (tacticalRepos != null)
                {
                    actions.Add(tacticalRepos);
                    hasMoveAfterPhase8 = true;
                    Log.Planning.Info($"[Overseer] Phase 8.7: Tactical reposition (all attacks on cooldown, MP={remainingMP:F1})");
                }
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 9: 남은 AP 활용. 디버프·마커는 다른 행동 없이도 팀에 도움이 된다.
            // ══════════════════════════════════════════════════════════════
            InsertAttackBoosts(actions, situation, ref remainingAP);
            var finalAction = PlanFinalAPUtilization(actions, situation, ref remainingAP);
            if (finalAction != null)
            {
                actions.Add(finalAction);
                Log.Planning.Info($"[Overseer] Phase 9: Final AP utilization");
            }

            // ★ v3.8.68: Post-plan 공격 검증 + 복구 (TurnEnding 전에 실행)
            int removedAttacks = ValidateAndRemoveUnreachableAttacks(actions, situation, ref didPlanAttack, ref remainingAP);

            if (removedAttacks > 0 && !didPlanAttack)
            {
                bool hasRecoveryMove = actions.Any(a => a.Type == ActionType.Move);
                if (!hasRecoveryMove && situation.HasLivingEnemies && remainingMP > 0)
                {
                    Log.Planning.Info($"[Overseer] ★ Post-validation recovery: attempting movement (AP={remainingAP:F1}, MP={remainingMP:F1})");
                    var recoveryCtx = new AttackPhaseContext { RangeWasIssue = true };
                    var recoveryMove = PlanOverseerMovement(situation, remainingMP, true);
                    if (recoveryMove != null)
                    {
                        actions.Add(recoveryMove);
                        Log.Planning.Info($"[Overseer] ★ Post-validation recovery: movement planned");
                    }
                }
            }

            // ══════════════════════════════════════════════════════════════
            // Phase 10: Turn Ending (항상 마지막)
            // ══════════════════════════════════════════════════════════════
            var turnEndAction = PlanTurnEndingAbility(actions, situation, ref remainingAP);
            if (turnEndAction != null)
            {
                actions.Add(turnEndAction);
            }

            // 행동 없으면 턴 종료
            if (actions.Count == 0)
            {
                actions.Add(PlannedAction.EndTurn("Overseer maintaining position"));
            }

            var priority = DeterminePriority(actions, situation);
            var reasoning = $"Overseer: {DetermineReasoning(actions, situation)}";

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] Plan complete: {actions.Count} actions, AP={remainingAP:F1}, MP={remainingMP:F1}");

            return CreatePlanWithSnapshot(actions, priority, reasoning, situation);
        }

        #region Overseer-Specific Methods

        /// <summary>
        /// ★ v3.7.91: 사역마 사거리 내 후퇴
        /// ★ v3.7.98: 사역마가 멀면 사역마 쪽으로 이동
        /// ★ v3.8.13: 진동 방지 - 후퇴도 충분한 개선 필요
        /// </summary>
        private PlannedAction PlanOverseerRetreat(Situation situation, float remainingMP)
        {
            // 사역마가 없으면 situation.FamiliarPosition 은 default(Vector3.zero) 로 남는다
            // — SituationAnalyzer 가 HasFamiliar=false 에서 대입 전에 조기 return 하기 때문.
            // 그대로 진행하면 맵 원점(0,0,0)을 사역마 위치로 착각해 원점 방향으로 이동하고,
            // 이 경로의 "사역마 쪽으로 이동" 폴백 분기는 적 위치를 전혀 보지 않으므로
            // 적진 한복판에 착지할 수 있다. 일반 후퇴(적 턴 위협 반영)로 위임한다.
            if (!situation.HasFamiliar || situation.Familiar == null)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerRetreat: No familiar — delegating to standard retreat");
                return PlanRetreat(situation);
            }

            // 사역마 스킬 최대 사거리 조회
            float maxFamiliarRange = FamiliarAPI.GetMaxFamiliarAbilityRange(situation.Unit);
            float currentDistToFamiliar = Vector3.Distance(situation.Unit.Position, situation.FamiliarPosition);
            Vector3 currentPos = situation.Unit.Position;
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerRetreat: maxFamiliarRange={maxFamiliarRange:F1}m, currentDist={currentDistToFamiliar:F1}m");

            // 도달 가능한 타일 조회
            var tiles = MovementAPI.FindAllReachableTilesSync(situation.Unit, remainingMP);
            if (tiles == null || tiles.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerRetreat: No reachable tiles, using standard retreat");
                return PlanRetreat(situation);
            }

            Vector3? bestPos = null;
            float bestScore = float.MinValue;

            // ★ v3.8.13: 현재 위치에서 가장 가까운 적과의 거리 (후퇴 효과 검증용)
            float currentNearestEnemyDist = situation.NearestEnemyDistance;

            // ★ v3.18.18: DamagingAoE 회피
            bool avoidHazardZones = !situation.NeedsAoEEvacuation;

            // ★ v3.7.98: 사역마 쪽으로 이동하는 폴백 위치도 추적
            Vector3? closestToFamiliarPos = null;
            float closestToFamiliarDist = float.MaxValue;

            foreach (var kvp in tiles)
            {
                var cell = kvp.Value;
                if (!cell.IsCanStand) continue;

                var node = kvp.Key as CustomGridNodeBase;
                if (node == null) continue;

                var pos = node.Vector3Position;

                // 사역마와의 거리 체크
                float distToFamiliar = Vector3.Distance(pos, situation.FamiliarPosition);

                // ★ v3.7.98: 사역마에 가장 가까운 위치 추적 (폴백용)
                if (distToFamiliar < closestToFamiliarDist)
                {
                    closestToFamiliarDist = distToFamiliar;
                    closestToFamiliarPos = pos;
                }

                // 사역마 스킬 사거리 밖은 일단 스킵
                if (distToFamiliar > maxFamiliarRange)
                {
                    continue;
                }

                // ★ v3.18.18: DamagingAoE 위치 필터링
                if (avoidHazardZones && CombatAPI.IsPositionInHazardZone(pos, situation.Unit))
                    continue;

                // ★ v3.7.99: 스코어 계산 (엄폐/안전 포함)
                float score = 0f;

                // 1. 엄폐 점수 (후퇴 시 엄폐 더 중요)
                try
                {
                    var coverType = LosCalculations.GetCoverType(pos);
                    switch (coverType)
                    {
                        case LosCalculations.CoverType.Full:
                            score += 35f;  // 완전 엄폐 (후퇴 시 가중)
                            break;
                        case LosCalculations.CoverType.Half:
                            score += 18f;  // 절반 엄폐
                            break;
                        case LosCalculations.CoverType.Invisible:
                            score += 40f;  // 은신 (최고)
                            break;
                    }
                }
                catch { /* 엄폐 계산 실패 무시 */ }

                // 2. 안전도 계산 (적들과의 거리 기반)
                // ★ v3.7.99: 모든 적과의 거리를 고려한 위협 계산
                float totalThreat = 0f;
                float nearestEnemyDist = float.MaxValue;
                foreach (var enemy in situation.Enemies)
                {
                    float distToEnemy = Vector3.Distance(pos, enemy.Position);
                    if (distToEnemy < nearestEnemyDist)
                        nearestEnemyDist = distToEnemy;

                    // 가까운 적일수록 위협도 높음 (10m 이내 = 고위협)
                    if (distToEnemy < 10f)
                        totalThreat += (10f - distToEnemy) * 2f;
                    else if (distToEnemy < 20f)
                        totalThreat += (20f - distToEnemy) * 0.5f;
                }
                score -= totalThreat;  // 위협도 페널티

                // 3. 적과의 최소 거리 (후퇴 시 멀수록 좋음)
                score += nearestEnemyDist * 1.5f;  // 적과 멀수록 보너스

                // 4. 사역마와 가까울수록 보너스
                score -= distToFamiliar * 0.3f;

                // ★ v3.10.0: 5. 아군 밀집 패널티 (동일 위치 수렴 방지)
                score -= MovementAPI.GetAllyClusterPenalty(pos, situation.Unit);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = pos;
                }
            }

            // ★ v3.8.13: 진동 방지 - 후퇴 후 적과의 거리가 최소 2m 이상 멀어져야 의미 있음
            if (bestPos.HasValue)
            {
                float newNearestEnemyDist = float.MaxValue;
                foreach (var enemy in situation.Enemies)
                {
                    float d = Vector3.Distance(bestPos.Value, enemy.Position);
                    if (d < newNearestEnemyDist) newNearestEnemyDist = d;
                }

                float distImprovement = newNearestEnemyDist - currentNearestEnemyDist;
                float distFromCurrent = Vector3.Distance(bestPos.Value, currentPos);

                // 후퇴 효과 검증: 적과 2m 이상 멀어지거나, 현재보다 5m 이상 이동해야 함
                if (distImprovement < 2f && distFromCurrent < 5f)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerRetreat: Not worth it (enemy dist improvement={distImprovement:F1}m, move dist={distFromCurrent:F1}m)");
                    return null;
                }

                Log.Planning.Info($"[Overseer] Retreat within {maxFamiliarRange:F0}m of familiar (enemy dist +{distImprovement:F1}m)");
                // ★ v3.10.0: 후퇴 위치 예약 (다른 유닛 밀집 방지)
                TeamBlackboard.Instance?.ReserveMovePosition(bestPos.Value);
                return PlannedAction.Move(bestPos.Value, $"Safe retreat (within {maxFamiliarRange:F0}m of familiar)");
            }

            // ★ v3.7.98: 사역마 사거리 내 위치가 없으면 사역마 쪽으로 이동
            if (closestToFamiliarPos.HasValue && closestToFamiliarDist < currentDistToFamiliar)
            {
                Log.Planning.Info($"[Overseer] Retreating toward familiar (current={currentDistToFamiliar:F1}m → {closestToFamiliarDist:F1}m)");
                // ★ v3.10.0: 후퇴 위치 예약
                TeamBlackboard.Instance?.ReserveMovePosition(closestToFamiliarPos.Value);
                return PlannedAction.Move(closestToFamiliarPos.Value, $"Retreat toward familiar ({closestToFamiliarDist:F1}m)");
            }

            // 사역마 쪽으로도 이동 불가면 표준 후퇴
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerRetreat: Cannot reach familiar, using standard retreat");
            return PlanRetreat(situation);
        }

        /// <summary>
        /// ★ v3.7.97: 사역마 사거리 내 이동 (공격 위치 탐색)
        /// ★ v3.7.98: 사역마가 멀면 사역마 쪽으로 이동
        /// ★ v3.8.13: 진동 방지 - 현재 위치 대비 충분한 개선이 없으면 이동 안 함
        /// </summary>
        private PlannedAction PlanOverseerMovement(Situation situation, float remainingMP, bool needsAttackPosition)
        {
            // 사역마 스킬 최대 사거리 조회
            float maxFamiliarRange = FamiliarAPI.GetMaxFamiliarAbilityRange(situation.Unit);
            float currentDistToFamiliar = Vector3.Distance(situation.Unit.Position, situation.FamiliarPosition);
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerMovement: maxFamiliarRange={maxFamiliarRange:F1}m, currentDist={currentDistToFamiliar:F1}m, needsAttackPosition={needsAttackPosition}");

            // 도달 가능한 타일 조회
            var tiles = MovementAPI.FindAllReachableTilesSync(situation.Unit, remainingMP);
            if (tiles == null || tiles.Count == 0)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerMovement: No reachable tiles");
                return null;
            }

            Vector3? bestPos = null;
            float bestScore = float.MinValue;
            Vector3 currentPos = situation.Unit.Position;

            // ★ v3.8.13: 현재 위치 점수 계산 (진동 방지용)
            float currentPosScore = CalculatePositionScore(currentPos, situation, maxFamiliarRange, needsAttackPosition);

            // ★ v3.18.18: DamagingAoE 회피
            bool avoidHazardZonesMove = !situation.NeedsAoEEvacuation;

            // ★ v3.7.98: 사역마 쪽으로 이동하는 폴백 위치도 추적
            Vector3? closestToFamiliarPos = null;
            float closestToFamiliarDist = float.MaxValue;

            foreach (var kvp in tiles)
            {
                var cell = kvp.Value;
                if (!cell.IsCanStand) continue;

                var node = kvp.Key as CustomGridNodeBase;
                if (node == null) continue;

                var pos = node.Vector3Position;

                // 사역마와의 거리 체크
                float distToFamiliar = Vector3.Distance(pos, situation.FamiliarPosition);

                // ★ v3.7.98: 사역마에 가장 가까운 위치 추적 (폴백용)
                if (distToFamiliar < closestToFamiliarDist)
                {
                    closestToFamiliarDist = distToFamiliar;
                    closestToFamiliarPos = pos;
                }

                // 사역마 스킬 사거리 밖은 일단 스킵 (최적 위치 탐색에서 제외)
                if (distToFamiliar > maxFamiliarRange)
                {
                    continue;
                }

                // ★ v3.18.18: DamagingAoE 위치 필터링
                if (avoidHazardZonesMove && CombatAPI.IsPositionInHazardZone(pos, situation.Unit))
                    continue;

                // ★ v3.7.99: 스코어 계산 (엄폐/안전 포함)
                float score = 0f;

                // 1. 엄폐 점수 (★ v3.7.99: LosCalculations 기반)
                try
                {
                    var coverType = LosCalculations.GetCoverType(pos);
                    switch (coverType)
                    {
                        case LosCalculations.CoverType.Full:
                            score += 25f;  // 완전 엄폐
                            break;
                        case LosCalculations.CoverType.Half:
                            score += 12f;  // 절반 엄폐
                            break;
                        case LosCalculations.CoverType.Invisible:
                            score += 30f;  // 은신 (최고)
                            break;
                    }
                }
                catch { /* 엄폐 계산 실패 무시 */ }

                // 2. 안전도 계산 (적들과의 거리 기반)
                // ★ v3.7.99: 모든 적과의 거리를 고려한 위협 계산
                float totalThreat = 0f;
                float nearestEnemyDist = float.MaxValue;
                foreach (var enemy in situation.Enemies)
                {
                    float distToEnemy = Vector3.Distance(pos, enemy.Position);
                    if (distToEnemy < nearestEnemyDist)
                        nearestEnemyDist = distToEnemy;

                    // 가까운 적일수록 위협도 높음 (10m 이내 = 고위협)
                    if (distToEnemy < 10f)
                        totalThreat += (10f - distToEnemy) * 1.5f;  // 이동 시에는 약간 낮은 가중치
                    else if (distToEnemy < 20f)
                        totalThreat += (20f - distToEnemy) * 0.3f;
                }
                score -= totalThreat;  // 위협도 페널티

                // 3. 공격 위치가 필요한 경우: 적에게 적절한 거리 유지
                if (needsAttackPosition && situation.BestTarget != null)
                {
                    float distToTarget = Vector3.Distance(pos, situation.BestTarget.Position);
                    // 10-25m가 이상적 (원거리 공격 가능, 근접 위험 회피)
                    if (distToTarget >= 10f && distToTarget <= 25f)
                        score += 20f;
                    else if (distToTarget < 10f)
                        score -= (10f - distToTarget) * 3f;  // 너무 가까우면 큰 페널티
                    else
                        score += 5f;  // 그 외 거리
                }

                // 4. 사역마와 가까울수록 보너스
                score += (maxFamiliarRange - distToFamiliar) * 0.5f;

                // 5. 현재 위치와 너무 비슷하면 이동 의미 없음
                float distFromCurrent = Vector3.Distance(pos, currentPos);
                if (distFromCurrent < 3f)
                {
                    score -= 20f;  // 제자리 이동 페널티
                }

                // ★ v3.10.0: 6. 아군 밀집 패널티 (동일 위치 수렴 방지)
                score -= MovementAPI.GetAllyClusterPenalty(pos, situation.Unit);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPos = pos;
                }
            }

            // ★ v3.8.13: 진동 방지 - 새 위치가 현재 위치보다 충분히 좋아야만 이동
            const float MIN_SCORE_IMPROVEMENT = 15f;  // 최소 15점 이상 개선되어야 이동

            if (bestPos.HasValue)
            {
                float scoreImprovement = bestScore - currentPosScore;
                float distFromCurrent = Vector3.Distance(bestPos.Value, currentPos);

                // 이동 거리가 짧거나 점수 개선이 미미하면 이동 안 함
                if (distFromCurrent < 4f && scoreImprovement < MIN_SCORE_IMPROVEMENT)
                {
                    if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerMovement: Not worth moving (dist={distFromCurrent:F1}m, improvement={scoreImprovement:F1})");
                    return null;
                }

                float finalDist = Vector3.Distance(bestPos.Value, situation.FamiliarPosition);
                Log.Planning.Info($"[Overseer] Movement within {maxFamiliarRange:F0}m of familiar (dist={finalDist:F1}m, improvement={scoreImprovement:F1})");
                // ★ v3.10.0: 이동 위치 예약 (다른 유닛 밀집 방지)
                TeamBlackboard.Instance?.ReserveMovePosition(bestPos.Value);
                return PlannedAction.Move(bestPos.Value, $"Attack position (within {maxFamiliarRange:F0}m of familiar)");
            }

            // ★ v3.7.98: 사역마 사거리 내 위치가 없으면 사역마 쪽으로 이동
            if (closestToFamiliarPos.HasValue && closestToFamiliarDist < currentDistToFamiliar)
            {
                // 현재보다 사역마에 가까워지는 경우에만 이동
                Log.Planning.Info($"[Overseer] Moving toward familiar (current={currentDistToFamiliar:F1}m → {closestToFamiliarDist:F1}m)");
                // ★ v3.10.0: 이동 위치 예약
                TeamBlackboard.Instance?.ReserveMovePosition(closestToFamiliarPos.Value);
                return PlannedAction.Move(closestToFamiliarPos.Value, $"Move toward familiar ({closestToFamiliarDist:F1}m)");
            }

            if (Main.IsDebugEnabled) Log.Planning.Debug($"[Overseer] PlanOverseerMovement: No valid position (familiar too far: {currentDistToFamiliar:F1}m)");
            return null;
        }

        /// <summary>
        /// ★ v3.8.13: 위치 점수 계산 (진동 방지용 - 현재 위치와 새 위치 비교)
        /// </summary>
        private float CalculatePositionScore(Vector3 pos, Situation situation, float maxFamiliarRange, bool needsAttackPosition)
        {
            float score = 0f;

            // 1. 엄폐 점수
            try
            {
                var coverType = LosCalculations.GetCoverType(pos);
                switch (coverType)
                {
                    case LosCalculations.CoverType.Full:
                        score += 25f;
                        break;
                    case LosCalculations.CoverType.Half:
                        score += 12f;
                        break;
                    case LosCalculations.CoverType.Invisible:
                        score += 30f;
                        break;
                }
            }
            catch { }

            // 2. 위협도 계산
            float nearestEnemyDist = float.MaxValue;
            foreach (var enemy in situation.Enemies)
            {
                float distToEnemy = Vector3.Distance(pos, enemy.Position);
                if (distToEnemy < nearestEnemyDist)
                    nearestEnemyDist = distToEnemy;

                if (distToEnemy < 10f)
                    score -= (10f - distToEnemy) * 1.5f;
                else if (distToEnemy < 20f)
                    score -= (20f - distToEnemy) * 0.3f;
            }

            // 3. 공격 위치 보너스
            if (needsAttackPosition && situation.BestTarget != null)
            {
                float distToTarget = Vector3.Distance(pos, situation.BestTarget.Position);
                if (distToTarget >= 10f && distToTarget <= 25f)
                    score += 20f;
                else if (distToTarget < 10f)
                    score -= (10f - distToTarget) * 3f;
                else
                    score += 5f;
            }

            // 4. 사역마 거리 보너스
            float distToFamiliar = Vector3.Distance(pos, situation.FamiliarPosition);
            if (distToFamiliar <= maxFamiliarRange)
                score += (maxFamiliarRange - distToFamiliar) * 0.5f;
            else
                score -= 50f;  // 사거리 밖 페널티

            // ★ v3.10.0: 5. 아군 밀집 패널티
            score -= MovementAPI.GetAllyClusterPenalty(pos, situation.Unit);

            return score;
        }

        #endregion
    }
}
