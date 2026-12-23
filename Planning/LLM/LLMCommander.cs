using System.Collections.Generic;
using System.Text;
using Kingmaker.EntitySystem.Entities;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 라운드마다 한 번(전황이 크게 바뀌면 다시) 팀 전체 전략을 묻는다.
    /// 답은 TeamBlackboard.CommanderDirective 에 두고, 각 유닛의 프롬프트와 전략 선택이 참조한다.
    /// </summary>
    public static class LLMCommander
    {
        private const int MAX_SHOWN_ENEMIES = 8;

        private static readonly StringBuilder _sbUser = new StringBuilder(1024);

        /// <param name="situation">지금 차례인 유닛의 상황 (적 목록의 기준)</param>
        /// <param name="allySituations">지금 유닛을 포함해 상황이 분석된 아군</param>
        public static LLMRequest<CommanderDirective> Ask(Situation situation, List<Situation> allySituations, TeamBlackboard blackboard)
        {
            var shown = situation.Enemies.FindAll(e => e != null && e.IsConscious);
            int living = shown.Count;
            if (living > MAX_SHOWN_ENEMIES) shown.RemoveRange(MAX_SHOWN_ENEMIES, living - MAX_SHOWN_ENEMIES);
            var shownIds = shown.ConvertAll(e => e.UniqueId);

            return LLMCombatCall.Start(
                "LLMCommander", SystemMessage, BuildUserMessage(shown, living, allySituations, blackboard),
                numPredict: 150,
                format: LLMSchemas.Commander(shownIds.Count),
                parse: content => CommanderDirective.Parse(content, shownIds));
        }

        private const string SystemMessage =
            "You are a team tactical commander for a squad in turn-based combat.\n" +
            "Given the full battlefield summary, output a team directive as JSON.\n" +
            "Keys:\n" +
            "  encounter_type: \"normal\"|\"cleanup\"|\"horde\"|\"elite\"|\"boss\"|\"ambush\"\n" +
            "    cleanup=weak scattered, horde=many weaker, elite=few strong, boss=single big threat, ambush=disadvantaged\n" +
            "  focus_target: int (-1=no override, enemy index if team should converge)\n" +
            "  narration: 1-2 sentence tactical brief — shared with each unit's scorer to align team strategy\n" +
            "Example: {\"encounter_type\":\"boss\",\"focus_target\":0,\"narration\":\"Boss shield active this turn — debuff first, save AoE for phase 2. Tank holds aggro.\"}\n" +
            "Output ONLY the JSON. Nothing else.";

        /// <summary>
        /// 전체 팀+적 요약 + 팀 통계. ~200-300 토큰.
        /// </summary>
        private static string BuildUserMessage(
            List<BaseUnitEntity> shownEnemies, int livingEnemies, List<Situation> allySituations, TeamBlackboard blackboard)
        {
            _sbUser.Clear();

            // 아군 요약
            _sbUser.Append("TEAM:\n");
            for (int i = 0; i < allySituations.Count; i++)
            {
                var sit = allySituations[i];
                if (sit?.Unit == null) continue;

                string name = sit.Unit.CharacterName;
                var role = Analysis.RoleDetector.GetEffectiveRole(sit.Unit);

                string roleAbbr;
                switch (role)
                {
                    case AIRole.Tank: roleAbbr = "Tank"; break;
                    case AIRole.Support: roleAbbr = "Sup"; break;
                    case AIRole.Overseer: roleAbbr = "Ovr"; break;
                    default: roleAbbr = "DPS"; break;
                }

                _sbUser.Append(name).Append(',').Append(roleAbbr);
                float hp = CombatCache.GetHPPercent(sit.Unit);   // 상황 분석은 그 유닛의 지난 차례 것이라 체력은 지금 값을 쓴다
                _sbUser.Append(",HP").Append((int)hp);
                if (hp < 30f) _sbUser.Append('!');
                _sbUser.Append(",AP").Append((int)sit.CurrentAP);
                _sbUser.Append('\n');
            }

            _sbUser.Append("ENEMIES (").Append(livingEnemies).Append(" total):\n");
            for (int i = 0; i < shownEnemies.Count; i++)
            {
                float hp = CombatCache.GetHPPercent(shownEnemies[i]);
                _sbUser.Append(i).Append(':').Append(shownEnemies[i].CharacterName).Append(",HP").Append((int)hp);
                if (hp < 20f) _sbUser.Append(",FIN");
                _sbUser.Append('\n');
            }

            // 팀 통계
            if (blackboard != null)
            {
                int round = Kingmaker.Game.Instance?.TurnController?.CombatRound ?? 1;
                _sbUser.Append("STATS:");
                _sbUser.Append(" round=").Append(round);
                _sbUser.Append(" confidence=").Append(blackboard.TeamConfidence.ToString("F1"));
                _sbUser.Append(" tactic=").Append(blackboard.CurrentTactic);
                _sbUser.Append(" momentum=").Append(blackboard.KillMomentum.ToString("F1"));
                _sbUser.Append(" dmgRatio=").Append(blackboard.DamageRatio.ToString("F1"));
                _sbUser.Append('\n');
            }

            // Tactical Memory (있으면 포함)
            var memory = blackboard?.TacticalMemoryContext;
            if (!string.IsNullOrEmpty(memory))
                _sbUser.Append(memory).Append('\n');

            return _sbUser.ToString();
        }
    }
}
