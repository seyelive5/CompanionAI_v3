using System;
using System.Collections.Generic;
using System.Text;
using CompanionAI_v3.Analysis;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>후보 계획들을 보여 주고 각각에 대한 확신 비율(<see cref="JudgeVerdict"/>)을 묻는다.</summary>
    public static class LLMJudge
    {
        private static readonly StringBuilder _sbSystem = new StringBuilder(256);
        private static readonly StringBuilder _sbUser = new StringBuilder(1024);
        private static readonly char[] ChoiceLabels = { 'A', 'B', 'C', 'D', 'E' };
        private static readonly Random _shuffleRng = new Random();

        public static LLMRequest<JudgeVerdict> Ask(List<CandidatePlan> candidates, Situation situation, string roleName)
        {
            int count = Math.Min(candidates.Count, ChoiceLabels.Length);

            // 작은 모델은 맨 앞을 고르는 버릇이 있어 보여 주는 순서를 섞고, 답을 받으면 되돌린다
            int[] shownOrder = ShuffledOrder(count);
            var shown = new List<CandidatePlan>(count);
            foreach (int index in shownOrder) shown.Add(candidates[index]);

            return LLMCombatCall.Start(
                "LLMJudge", BuildSystemMessage(roleName, count), BuildUserMessage(shown, situation),
                numPredict: 100,
                format: LLMSchemas.JudgeConfidence(count),
                parse: content => JudgeVerdict.Parse(content, count)?.Reorder(shownOrder));
        }

        /// <summary>0..count-1 을 섞은 배열. [i] = i 번째로 보여 줄 후보.</summary>
        private static int[] ShuffledOrder(int count)
        {
            var order = new int[count];
            for (int i = 0; i < count; i++) order[i] = i;
            for (int i = count - 1; i > 0; i--)
            {
                int j = _shuffleRng.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            return order;
        }

        /// <summary>유저 메시지 — 전장 요약 + 후보 플랜</summary>
        private static string BuildUserMessage(List<CandidatePlan> candidates, Situation situation)
        {
            _sbUser.Clear();

            // 전장 요약
            _sbUser.Append(BattlefieldSummarizer.Summarize(situation));
            _sbUser.Append("\nCandidate Plans:\n");

            // 각 후보 (A, B, C...)
            int count = System.Math.Min(candidates.Count, ChoiceLabels.Length);
            for (int i = 0; i < count; i++)
            {
                _sbUser.Append(ChoiceLabels[i]).Append(". ");
                _sbUser.Append(candidates[i].Summary ?? "(no summary)");
                // 유틸리티 점수 추가 — LLM에게 수치적 참고치 제공
                _sbUser.Append(" [score:").Append(candidates[i].UtilityScore.ToString("F0")).Append(']');
                _sbUser.Append('\n');
            }

            return _sbUser.ToString();
        }

        // 시스템 메시지는 역할과 후보 수마다 고정이라 다시 만들지 않는다
        private static string _cachedConfidenceRole;
        private static int _cachedConfidenceCount;
        private static string _cachedConfidenceMsg;

        private static string BuildSystemMessage(string roleName, int candidateCount)
        {
            if (_cachedConfidenceMsg != null && _cachedConfidenceRole == roleName && _cachedConfidenceCount == candidateCount)
                return _cachedConfidenceMsg;

            int count = System.Math.Min(candidateCount, ChoiceLabels.Length);

            // 라벨 나열 ("A, B, C") — ratios 배열 순서를 명시하기 위한 것
            var labelSb = new StringBuilder(count * 3);
            // 예시 비율 ("0.7,0.3" / "0.7,0.3,0.0")
            var exSb = new StringBuilder(count * 4);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) { labelSb.Append(", "); exSb.Append(','); }
                labelSb.Append(ChoiceLabels[i]);
                if (i == 0) exSb.Append("0.7");
                else if (i == 1) exSb.Append("0.3");
                else exSb.Append("0.0");
            }
            string labelList = labelSb.ToString();
            string exampleRatios = exSb.ToString();

            _sbSystem.Clear();
            _sbSystem.Append("You are a tactical combat advisor for a ").Append(roleName).Append(" unit.\n");
            _sbSystem.Append("Given the battlefield and candidate action plans, rate each plan's confidence.\n");
            _sbSystem.Append("Evaluate: threat elimination, ally survival, damage efficiency, positioning.\n");
            // format 스키마로 {"ratios":[...],"narration":"..."} 를 강제하되, 프롬프트에도 명시한다.
            // ratios 는 후보 순서(A,B,C...)와 같은 순서로, 합이 1.0.
            _sbSystem.Append("Return as JSON: {\"ratios\":[<one number per plan, in order ")
                     .Append(labelList).Append(", summing to 1.0>],")
                     .Append("\"narration\":\"<1 sentence: what this unit will do and why>\"}\n");
            _sbSystem.Append("Example: {\"ratios\":[").Append(exampleRatios)
                     .Append("],\"narration\":\"Buff and strike the weakened Psyker to eliminate the biggest threat.\"}");

            _cachedConfidenceRole = roleName;
            _cachedConfidenceCount = candidateCount;
            _cachedConfidenceMsg = _sbSystem.ToString();
            return _cachedConfidenceMsg;
        }
    }
}
