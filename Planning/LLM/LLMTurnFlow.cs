using System;
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Diagnostics;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// LLM 의 도움으로 이번 턴의 계획을 고르는 과정.
    /// 팀 지시(라운드마다) → 이번 턴의 가중치(턴마다) → 후보 계획 둘 → 판정(계획을 세울 때마다).
    /// 묻는 동안에는 답이 올 때까지 매번 다시 불린다. 답을 받지 못한 단계는 LLM 이 없는 것처럼 넘어간다.
    /// </summary>
    public sealed class LLMTurnFlow
    {
        // 판정 확신이 이 구간이면 LLM 답을 확신만큼만 반영해 계획을 다시 세운다. 그보다 확실하면 고른 계획 그대로,
        // 그보다 모호하면 섞어도 이도 저도 아닌 계획이 되므로 역시 고른 계획 그대로 쓴다.
        private const float BLEND_FROM = 0.70f;
        private const float BLEND_BELOW = 0.95f;

        private LLMRequest<CommanderDirective> _commander;
        private LLMRequest<ScorerWeights> _scorer;      // 답은 이 턴의 다음 계획에도 쓴다
        private LLMRequest<JudgeVerdict> _judge;
        private List<CandidatePlan> _candidates;

        private int _recalledForEnemies;
        private ScorerWeights _bestWeights;
        private float _bestUtility;

        /// <summary>계획을 고르는 중인지 (답을 기다리는 동안 true)</summary>
        public bool InProgress { get; private set; }

        /// <summary>이번 전투에서 가장 좋은 계획을 만든 LLM 답. 없으면 null.</summary>
        public ScorerWeights BestCombatWeights => _bestWeights;

        public static bool IsEnabledFor(BaseUnitEntity unit)
            => Main.Settings?.EnableLLMCombatAI == true
               && Main.Settings.GetOrCreateSettings(unit.UniqueId, unit.CharacterName)?.EnableLLMJudge == true;

        /// <summary>계획을 고른다. 고른 계획은 turnState 에 반영된다.</summary>
        /// <returns>아직 답을 기다려야 하면 false. true 인데 chosen 이 null 이면 일반 플래너를 써야 한다.</returns>
        public bool TryChoosePlan(TurnState turnState, Situation situation, TurnPlanner planner, out CandidatePlan chosen)
        {
            chosen = null;
            if (situation.Enemies.Count == 0)
            {
                Finish();
                return true;
            }

            InProgress = true;
            string unitName = situation.Unit.CharacterName;
            string role = RoleDetector.GetEffectiveRole(situation.Unit).ToString();
            if (IsAwaitingCommander(situation) || IsAwaitingScorer(situation, unitName, role)) return false;

            if (_candidates == null)
            {
                _candidates = CandidatePlanGenerator.Generate(situation, turnState, planner, _scorer.Result);
                if (_candidates.Count > 1)
                {
                    _judge = LLMJudge.Ask(_candidates, situation, role);
                    UI.LLMCombatPanel.ShowEvaluating(unitName, _candidates.Count);
                }
            }
            if (_judge?.IsPending == true) return false;

            if (_candidates.Count > 0) chosen = Choose(turnState, situation, planner, unitName, role);
            Finish();
            return true;
        }

        /// <summary>턴이 바뀌었거나 중단됐다. 묻던 것을 취소하고 처음부터 시작한다.</summary>
        public void ResetTurn()
        {
            _commander?.Cancel();
            _scorer?.Cancel();
            _judge?.Cancel();
            _commander = null;
            _scorer = null;
            Finish();
        }

        public void ResetCombat()
        {
            ResetTurn();
            _recalledForEnemies = 0;
            _bestWeights = null;
            _bestUtility = 0f;
        }

        private void Finish()
        {
            _judge = null;
            _candidates = null;
            InProgress = false;
        }

        private bool IsAwaitingCommander(Situation situation)
        {
            int round = Game.Instance.TurnController.CombatRound;
            if (_commander == null)
            {
                // 가중치를 받은 뒤에 지시가 바뀌면 그 가중치와 어긋난다. 다음 턴에 묻는다
                if (_scorer != null || !Main.Settings.EnableLLMCommander) return false;
                RecallSimilarCombats();
                if (!TeamBlackboard.Instance.NeedsCommanderUpdate(round, situation)) return false;
                _commander = LLMCommander.Ask(situation, CollectAllySituations(situation), TeamBlackboard.Instance);
            }
            if (_commander.IsPending) return true;

            TeamBlackboard.Instance.SetCommanderDirective(_commander.Result, round);
            _commander = null;
            return false;
        }

        private bool IsAwaitingScorer(Situation situation, string unitName, string role)
        {
            if (_scorer == null)
            {
                RecallSimilarCombats();
                _scorer = LLMScorer.Ask(situation, role);
                UI.LLMCombatPanel.ShowAnalyzing(unitName, role);
            }
            return _scorer.IsPending;
        }

        private static List<Situation> CollectAllySituations(Situation situation)
        {
            var situations = new List<Situation> { situation };
            foreach (var ally in Game.Instance.Player.PartyAndPets)
            {
                if (ally == null || ally == situation.Unit || !ally.IsInCombat || !ally.LifeState.IsConscious) continue;
                var registered = TeamBlackboard.Instance.GetUnitSituation(ally.UniqueId);
                if (registered != null) situations.Add(registered);
            }
            return situations;
        }

        /// <summary>비슷한 적과 싸운 기억을 프롬프트에 싣는다. 새 적이 나타나면 다시 찾는다.</summary>
        private void RecallSimilarCombats()
        {
            var blackboard = TeamBlackboard.Instance;
            if (!Main.Settings.EnableTacticalMemory || blackboard.EnemiesSeen.Count == _recalledForEnemies) return;

            _recalledForEnemies = blackboard.EnemiesSeen.Count;
            blackboard.TacticalMemoryContext = TacticalMemory.FormatForPrompt(TacticalMemory.Recall(blackboard.EnemiesSeen));
            if (blackboard.TacticalMemoryContext != null)
                Log.Planning.Info($"[TacticalMemory] Recalled: {blackboard.TacticalMemoryContext}");
        }

        private CandidatePlan Choose(TurnState turnState, Situation situation, TurnPlanner planner, string unitName, string role)
        {
            var verdict = _judge?.Result;
            bool judgeFailed = _judge != null && verdict == null;   // 원인은 설정 화면과 로그에 남는다
            int index = verdict?.Preferred ?? 0;
            var chosen = _candidates[index];
            string label = $"Plan {(char)('A' + index)}";

            // 후보가 둘이면 0번이 LLM 답을 반영한 계획이다
            if (verdict != null && verdict.Ratios[index] >= BLEND_FROM && verdict.Ratios[index] < BLEND_BELOW)
            {
                var blended = CandidatePlanGenerator.Build(situation, turnState, planner, _scorer.Result.BlendWithDefault(verdict.Ratios[0]));
                if (blended != null)
                {
                    chosen = blended;
                    label = $"Blended A:{verdict.Ratios[0]:F2},B:{verdict.Ratios[1]:F2}";
                }
            }

            if (judgeFailed) label += " (no verdict)";

            chosen.Adopt(turnState);
            CombatReportCollector.Instance.LogPhase($"-- chosen: {label}, {chosen.Weights?.ToString() ?? "baseline"}");
            RememberIfBest(chosen);
            if (Main.Settings.EnableTrainingDataCollection) StoreTrainingContext(turnState, situation, role, chosen);

            long waitedMs = _scorer.ElapsedMs + (_judge?.ElapsedMs ?? 0);
            string narration = verdict?.Narration ?? _scorer.Result?.Reasoning;
            Log.Planning.Info($"[LLMTurnFlow] {unitName}: {label} of {_candidates.Count}, " +
                $"{chosen.Weights?.ToString() ?? "baseline"}, waited {waitedMs}ms — {chosen.Summary}");
            UI.LLMCombatPanel.ShowResult(unitName, role, chosen.Weights != null ? "AI" : "Script", label,
                chosen.Summary, waitedMs / 1000f, narration);
            return chosen;
        }

        /// <summary>전투가 끝나면 이 답을 "이런 적에게 효과가 있었던 것"으로 기억한다.</summary>
        private void RememberIfBest(CandidatePlan chosen)
        {
            if (chosen.Weights == null || chosen.UtilityScore <= _bestUtility) return;
            _bestUtility = chosen.UtilityScore;
            _bestWeights = chosen.Weights;
        }

        private static void StoreTrainingContext(TurnState turnState, Situation situation, string role, CandidatePlan chosen)
        {
            try
            {
                var weights = chosen.Weights ?? new ScorerWeights();
                turnState.SetContext(StrategicContextKeys.TrainingCompactState,
                    CompactBattlefieldEncoder.Encode(situation.Unit, situation, role));
                turnState.SetContext(StrategicContextKeys.TrainingPriorityIndex,
                    CompactBattlefieldEncoder.GetShownEnemyIds().IndexOf(weights.PriorityTargetId));
                turnState.SetContext(StrategicContextKeys.TrainingRole, role);
                turnState.SetContext(StrategicContextKeys.TrainingPlanSummary, chosen.Summary);
                turnState.SetContext(StrategicContextKeys.TrainingWeights, weights);
            }
            catch (Exception ex)
            {
                Log.Planning.Error(ex, "[LLMTurnFlow] Training context failed");
            }
        }
    }
}
