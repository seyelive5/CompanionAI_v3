using System.Text;
using CompanionAI_v3.Analysis;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>전투 상태를 보내고 이번 턴에 무엇을 더 하고 덜 할지(<see cref="ScorerWeights"/>) 묻는다.</summary>
    public static class LLMScorer
    {
        private static readonly StringBuilder _sbSystem = new StringBuilder(256);

        // 시스템 메시지는 역할마다 고정이라 다시 만들지 않는다
        private static string _cachedSystemRole;
        private static string _cachedSystemMsg;

        public static LLMRequest<ScorerWeights> Ask(Situation situation, string roleName)
        {
            string userMsg = CompactBattlefieldEncoder.Encode(situation.Unit, situation, roleName);
            var shownIds = CompactBattlefieldEncoder.GetShownEnemyIds();

            string brief = Core.TeamBlackboard.Instance.CommanderDirective?.Narration;
            if (!string.IsNullOrEmpty(brief)) userMsg = "TEAM BRIEF: " + brief + "\n\n" + userMsg;

            return LLMCombatCall.Start(
                "LLMScorer", BuildSystemMessage(roleName), userMsg,
                numPredict: 160,
                format: LLMSchemas.ScorerWeights(shownIds.Count),
                parse: content => ScorerWeights.Parse(content, shownIds));
        }

        /// <summary>시스템 메시지 — 역할별 캐싱. ~80 토큰의 간결한 형식 지시.</summary>
        private static string BuildSystemMessage(string roleName)
        {
            if (_cachedSystemMsg != null && _cachedSystemRole == roleName)
                return _cachedSystemMsg;

            _sbSystem.Clear();
            _sbSystem.Append("Tactical scoring advisor for ").Append(roleName).Append(" unit in turn-based combat.\n");
            _sbSystem.Append("Output JSON weights. Only include changed values.\n");
            _sbSystem.Append("Categorical keys (use short labels):\n");
            _sbSystem.Append("  aoe_weight: \"skip\"|\"normal\"|\"priority\"\n");
            _sbSystem.Append("  focus_fire: \"off\"|\"normal\"|\"heavy\"\n");
            _sbSystem.Append("  heal_priority: \"suppress\"|\"normal\"|\"urgent\"\n");
            _sbSystem.Append("  buff_priority: \"skip\"|\"normal\"|\"heavy\"\n");
            _sbSystem.Append("Discrete keys: priority_target(int, 0..N-1 from E line), defensive_stance(bool).\n");
            _sbSystem.Append("Defaults: all \"normal\", target -1, defensive false.\n");
            // 작은 모델은 맨 앞을 고르는 버릇이 있어, 위협 순으로 정렬해 두고 그 사실을 알린다
            _sbSystem.Append("Note: E: entries are pre-sorted by threat (index 0 = top threat). priority_target refers to these indices. Override only when another index has a clearly stronger tactical reason.\n");
            _sbSystem.Append("ALWAYS include 'reasoning': 1 short sentence explaining why these weights (or why baseline is fine).\n");
            _sbSystem.Append("Example: {\"aoe_weight\":\"priority\",\"focus_fire\":\"heavy\",\"priority_target\":0,\"reasoning\":\"Cluster of weak enemies — AoE will maximize damage\"}");

            _cachedSystemRole = roleName;
            _cachedSystemMsg = _sbSystem.ToString();
            return _cachedSystemMsg;
        }
    }
}
