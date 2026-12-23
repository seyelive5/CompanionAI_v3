using System;
using System.Collections.Generic;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Diagnostics;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>비교를 위해 세워 둔 계획 하나. 쓰기로 하면 <see cref="Adopt"/> 를 부른다.</summary>
    public sealed class CandidatePlan
    {
        internal TurnState PlannedState;
        internal TeamBlackboard.Reservations Reservations;

        public TurnPlan Plan;

        /// <summary>이 계획에 반영된 LLM 답. LLM 없이 세운 기본 계획이면 null.</summary>
        public ScorerWeights Weights;

        /// <summary>LLM 이 읽을 한 줄 요약. 어느 쪽이 LLM 의 답을 따른 계획인지는 적지 않는다 (판정이 치우친다).</summary>
        public string Summary;

        /// <summary>기대 처치 수와 피해로 매긴 점수. 후보들을 같은 식으로 잰다.</summary>
        public float UtilityScore;

        /// <summary>이 계획을 실제 턴의 계획으로 삼는다. 계획이 남긴 문맥과 예약도 함께 옮긴다.</summary>
        public void Adopt(TurnState turnState)
        {
            turnState.Plan = Plan;
            turnState.AdoptContextOf(PlannedState);
            TeamBlackboard.Instance.RestoreReservations(Reservations);
        }
    }

    /// <summary>LLM 의 답을 반영한 계획과 반영하지 않은 기본 계획을 같은 출발점에서 세운다.</summary>
    public static class CandidatePlanGenerator
    {
        /// <summary>LLM 답을 반영한 계획(있을 때)과 기본 계획. 세우지 못한 것은 빠진다.</summary>
        public static List<CandidatePlan> Generate(Situation situation, TurnState turnState, TurnPlanner planner, ScorerWeights weights)
        {
            var candidates = new List<CandidatePlan>(2);
            if (weights != null && !weights.IsDefault) AddIfBuilt(candidates, Build(situation, turnState, planner, weights));
            AddIfBuilt(candidates, Build(situation, turnState, planner, null));
            return candidates;
        }

        /// <param name="weights">반영할 LLM 답. null 이면 기본 계획</param>
        /// <returns>세우지 못했으면 null</returns>
        public static CandidatePlan Build(Situation situation, TurnState turnState, TurnPlanner planner, ScorerWeights weights)
        {
            var state = turnState.ForkForPlanning();
            // 앞 계획의 전략을 물려받으면 이번 답이 전략 선택에 반영되지 않는다
            state.RemoveContext(StrategicContextKeys.TurnStrategyKey);
            if (weights != null) state.SetContext(StrategicContextKeys.LLM_ScorerWeights, weights);
            else state.RemoveContext(StrategicContextKeys.LLM_ScorerWeights);

            CombatReportCollector.Instance.LogPhase($"-- candidate: {weights?.ToString() ?? "baseline"}");
            var blackboard = TeamBlackboard.Instance;
            var reservedBefore = blackboard.CaptureReservations();
            try
            {
                using (new LLMPlanningScope(situation, state))
                {
                    var plan = planner.CreatePlan(situation, state);
                    if (plan == null || plan.IsErrorFallback) return null;

                    var strategy = state.GetContext<TurnStrategy>(StrategicContextKeys.TurnStrategyKey);
                    return new CandidatePlan
                    {
                        PlannedState = state,
                        Reservations = blackboard.CaptureReservations(),
                        Plan = plan,
                        Weights = weights,
                        Summary = PlanSummarizer.Summarize(plan, strategy, situation) ?? plan.Priority.ToString(),
                        UtilityScore = 100f + (strategy == null ? 0f
                            : Math.Max(0, strategy.ExpectedKills) * 40f + strategy.ExpectedTotalDamage * 0.1f)
                    };
                }
            }
            catch (Exception ex)
            {
                Log.Planning.Error(ex, $"[CandidatePlanGenerator] {(weights != null ? "LLM" : "Baseline")} plan failed");
                return null;
            }
            finally
            {
                blackboard.RestoreReservations(reservedBefore);   // 고르지 않은 계획의 예약이 남지 않게. 고른 계획의 것은 Adopt 가 되살린다
            }
        }

        private static void AddIfBuilt(List<CandidatePlan> candidates, CandidatePlan candidate)
        {
            if (candidate != null) candidates.Add(candidate);
        }
    }
}
