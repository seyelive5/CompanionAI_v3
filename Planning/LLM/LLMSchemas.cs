// Planning/LLM/LLMSchemas.cs
// Ollama Structured Output (`format`) 용 JSON 스키마 정의.
using Newtonsoft.Json.Linq;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 전투 LLM 요청의 `format` 스키마 빌더.
    ///
    /// 배경 — 이전에는 `format` 을 쓰지 않고 응답을 문자열로 파싱했다.
    /// Ollama 에 `think=false` 일 때 format 제약이 조용히 무시되는 버그가 있었기 때문
    /// (issue #15260: format probability masking 이 thinking→content 전이에서만 적용돼,
    ///  think=false 면 그 전이가 없어 마스킹이 걸리지 않음).
    /// PR #15678 (2026-04-21 머지) 로 수정됨 — think 값에 따라 첫 토큰부터 format 을 적용한다.
    ///
    /// 재도입 전 실측 (Ollama 0.24.0 / 0.32.13, think=false):
    ///   gemma4:e4b  — 문자열 enum·정수 범위 스키마 3/3 준수, temperature=0 에서 완전 결정적
    ///   qwen3.5:9b  — 3/3 준수, 동일하게 결정적
    ///
    /// 기존 파서는 그대로 둔다. 스키마 준수 응답도 결국 JSON 이라 같은 경로로 파싱되며,
    /// 구버전 Ollama·미지원 모델에서는 폴백이 계속 동작한다.
    /// </summary>
    internal static class LLMSchemas
    {
        // ScorerWeights 의 이산 카테고리 (ScorerWeights.AoECategories 등과 일치해야 함).
        // 작은 모델은 숫자보다 낱말을 안정적으로 고르므로 스키마도 숫자가 아니라 enum 으로 강제한다.
        private static readonly string[] AoeWeightValues = { "skip", "normal", "priority" };
        private static readonly string[] FocusFireValues = { "off", "normal", "heavy" };
        private static readonly string[] HealPriorityValues = { "suppress", "normal", "urgent" };
        private static readonly string[] BuffPriorityValues = { "skip", "normal", "heavy" };

        private static JObject _cachedConfidenceSchema;
        private static int _cachedConfidenceCount;

        private static JObject StringEnum(string[] values)
        {
            var arr = new JArray();
            for (int i = 0; i < values.Length; i++) arr.Add(values[i]);
            return new JObject { ["type"] = "string", ["enum"] = arr };
        }

        private static JArray Required(params string[] names)
        {
            var arr = new JArray();
            for (int i = 0; i < names.Length; i++) arr.Add(names[i]);
            return arr;
        }

        /// <summary>
        /// LLMScorer 응답 스키마. `priority_target` 은 보여 준 적의 번호, -1 = 없음.
        /// </summary>
        public static JObject ScorerWeights(int shownEnemyCount)
        {
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["aoe_weight"] = StringEnum(AoeWeightValues),
                    ["focus_fire"] = StringEnum(FocusFireValues),
                    ["priority_target"] = EnemyIndex(shownEnemyCount),
                    ["heal_priority"] = StringEnum(HealPriorityValues),
                    ["buff_priority"] = StringEnum(BuffPriorityValues),
                    ["defensive_stance"] = new JObject { ["type"] = "boolean" },
                    ["reasoning"] = new JObject { ["type"] = "string" }
                },
                // reasoning 은 선택 — 강제하면 소형 모델이 토큰 예산을 설명에 써버린다.
                ["required"] = Required("aoe_weight", "focus_fire", "priority_target",
                    "heal_priority", "buff_priority", "defensive_stance")
            };
        }

        /// <summary>LLMCommander 응답 스키마. `focus_target` 은 보여 준 적의 번호, -1 = 없음.</summary>
        public static JObject Commander(int shownEnemyCount)
        {
            return new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["encounter_type"] = StringEnum(CommanderDirective.EncounterTypes),
                    ["focus_target"] = EnemyIndex(shownEnemyCount),
                    ["narration"] = new JObject { ["type"] = "string" }   // 잘려도 되는 글은 끝에 둔다
                },
                ["required"] = Required("encounter_type", "focus_target", "narration")
            };
        }

        private static JObject EnemyIndex(int shownEnemyCount)
            => new JObject { ["type"] = "integer", ["minimum"] = -1, ["maximum"] = shownEnemyCount - 1 };

        /// <summary>
        /// LLMJudge 신뢰도 분포 스키마 — {"ratios":[0.7,0.3],"narration":"..."}.
        /// 기존 텍스트 형식("A:0.7,B:0.3" + 개행 + 내레이션)도 파서에 남아 있어,
        /// 스키마가 적용되지 않는 환경에서는 그대로 동작한다.
        /// </summary>
        public static JObject JudgeConfidence(int candidateCount)
        {
            if (_cachedConfidenceSchema != null && _cachedConfidenceCount == candidateCount)
                return _cachedConfidenceSchema;

            _cachedConfidenceSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["ratios"] = new JObject
                    {
                        ["type"] = "array",
                        ["items"] = new JObject { ["type"] = "number" },
                        ["minItems"] = candidateCount,
                        ["maxItems"] = candidateCount
                    },
                    ["narration"] = new JObject { ["type"] = "string" }
                },
                ["required"] = Required("ratios", "narration")
            };
            _cachedConfidenceCount = candidateCount;
            return _cachedConfidenceSchema;
        }
    }
}
