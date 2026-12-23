using System;
using System.Collections.Generic;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 라운드마다 한 번 받는 팀 전체 지시. TeamBlackboard 에 두고 각 유닛의 프롬프트와 전략 선택이 읽는다.
    /// 게임·Unity 에 의존하지 않는다.
    /// </summary>
    public class CommanderDirective
    {
        public const string NormalEncounter = "normal";

        internal static readonly string[] EncounterTypes = { NormalEncounter, "cleanup", "horde", "elite", "boss", "ambush" };

        /// <summary>팀이 함께 노릴 적의 UniqueId. null=각자 판단</summary>
        public string FocusTargetId;

        /// <summary>전투 유형. TurnStrategyPlanner 가 어떤 전략을 선호할지 정할 때 쓴다.</summary>
        public string EncounterType = NormalEncounter;

        /// <summary>팀 전략 설명. 화면에 보여 주고 각 유닛의 프롬프트 앞에도 붙인다.</summary>
        public string Narration = "";

        /// <param name="shownEnemyIds">프롬프트에 보여 준 적의 ID. focus_target 은 이 목록의 번호다.</param>
        /// <returns>읽을 수 없으면 null</returns>
        public static CommanderDirective Parse(string response, IReadOnlyList<string> shownEnemyIds)
        {
            var json = LLMJson.Extract(response);
            if (json == null) return null;

            string encounter = LLMJson.ReadText(json, "encounter_type").ToLowerInvariant();
            return new CommanderDirective
            {
                FocusTargetId = LLMJson.ReadEnemyId(json, "focus_target", shownEnemyIds),
                EncounterType = Array.IndexOf(EncounterTypes, encounter) >= 0 ? encounter : NormalEncounter,
                Narration = LLMJson.ReadText(json, "narration")
            };
        }

        public override string ToString()
            => $"CommanderDirective(enc={EncounterType}, focus={FocusTargetId ?? "none"}) \"{Narration}\"";
    }
}
