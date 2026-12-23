using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// LLM 이 이번 턴에 무엇을 더 하고 덜 할지 답한 값. 모든 값은 안전 범위로 자른다.
    /// 게임·Unity 에 의존하지 않는다 (게임 없이 시험할 수 있어야 하므로).
    /// </summary>
    public class ScorerWeights
    {
        /// <summary>
        /// 이 값보다 작으면 "하지 말라"는 답으로 본다. "skip"(0.3)을 기본값과 가장 약하게 섞은
        /// 0.51(판정 확신 0.70)까지 걸리고, 판정이 기본 계획 쪽으로 기울어 섞인 0.79 이상은 걸리지 않는다.
        /// </summary>
        private const float DISCOURAGED_BELOW = 0.6f;

        /// <summary>광역 공격 배율 (1.0=기본). 범위 0.1~5.0</summary>
        public float AoEWeight = 1.0f;

        /// <summary>우선 대상 점수 배율 (1.0=기본). 범위 0.1~5.0</summary>
        public float FocusFire = 1.0f;

        /// <summary>우선 공격할 적의 UniqueId. 순번은 적이 죽으면 다른 적을 가리키므로 쓰지 않는다. null=없음</summary>
        public string PriorityTargetId;

        /// <summary>치유 강조 (0=기본, 양수=강조, 음수=억제). 범위 -1.0~2.0</summary>
        public float HealPriority = 0f;

        /// <summary>강화 배율 (1.0=기본). 범위 0.1~3.0</summary>
        public float BuffPriority = 1.0f;

        /// <summary>거리를 더 두고 방어를 우선할지</summary>
        public bool DefensiveStance = false;

        /// <summary>LLM 이 밝힌 근거 (화면 표시용)</summary>
        public string Reasoning = "";

        public bool IsDefault => AoEWeight == 1f && FocusFire == 1f
            && PriorityTargetId == null && HealPriority == 0f
            && BuffPriority == 1f && !DefensiveStance;

        /// <summary>실제로 집중할 적. 집중하지 말라고("off") 답했으면 우선 대상이 적혀 있어도 null.</summary>
        public string FocusTargetId => FocusFire >= 1f ? PriorityTargetId : null;

        public bool DiscouragesAoE => AoEWeight < DISCOURAGED_BELOW;
        public bool DiscouragesBuffs => BuffPriority < DISCOURAGED_BELOW;
        public bool EncouragesBuffs => BuffPriority > 1f;

        /// <summary>배율을 곱한다. 음수 점수에는 나눠서, 1보다 큰 배율이 언제나 점수를 올리게 한다.</summary>
        public static float Scale(float score, float weight) => score >= 0f ? score * weight : score / weight;

        /// <summary>LLM 답을 읽는다. JSON 앞뒤에 설명이 섞여 있어도 되고, 적히지 않은 값은 기본값이다.</summary>
        /// <param name="shownEnemyIds">프롬프트에 보여 준 적의 ID. priority_target 은 이 목록의 번호다.</param>
        /// <returns>읽을 수 없으면 null</returns>
        public static ScorerWeights Parse(string response, IReadOnlyList<string> shownEnemyIds)
        {
            var json = LLMJson.Extract(response);
            if (json == null) return null;

            return new ScorerWeights
            {
                AoEWeight = Clamp(ReadWeight(json, "aoe_weight", 1f, AoECategories), 0.1f, 5f),
                FocusFire = Clamp(ReadWeight(json, "focus_fire", 1f, FocusCategories), 0.1f, 5f),
                PriorityTargetId = LLMJson.ReadEnemyId(json, "priority_target", shownEnemyIds),
                HealPriority = Clamp(ReadWeight(json, "heal_priority", 0f, HealCategories), -1f, 2f),
                BuffPriority = Clamp(ReadWeight(json, "buff_priority", 1f, BuffCategories), 0.1f, 3f),
                DefensiveStance = ReadBool(json, "defensive_stance"),
                Reasoning = LLMJson.ReadText(json, "reasoning")
            };
        }

        // 작은 모델은 숫자를 맞추는 것보다 낱말을 고르는 것을 잘한다. 숫자로 답해도 받는다.
        private static readonly Dictionary<string, float> AoECategories = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            { "skip", 0.3f }, { "off", 0.3f }, { "low", 0.3f },
            { "normal", 1.0f }, { "default", 1.0f }, { "baseline", 1.0f },
            { "priority", 2.5f }, { "heavy", 2.5f }, { "high", 2.5f }
        };

        private static readonly Dictionary<string, float> FocusCategories = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            { "off", 0.5f }, { "skip", 0.5f }, { "low", 0.5f },
            { "normal", 1.0f }, { "default", 1.0f },
            { "heavy", 2.5f }, { "high", 2.5f }, { "strong", 2.5f }
        };

        private static readonly Dictionary<string, float> HealCategories = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            { "suppress", -0.5f }, { "skip", -0.5f }, { "off", -0.5f }, { "low", -0.5f },
            { "normal", 0.0f }, { "default", 0.0f },
            { "urgent", 1.5f }, { "high", 1.5f }, { "critical", 1.5f }
        };

        private static readonly Dictionary<string, float> BuffCategories = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            { "skip", 0.3f }, { "off", 0.3f }, { "low", 0.3f },
            { "normal", 1.0f }, { "default", 1.0f },
            { "heavy", 2.0f }, { "high", 2.0f }, { "strong", 2.0f }
        };

        private static float ReadWeight(JObject json, string key, float fallback, Dictionary<string, float> categories)
        {
            var token = json[key];
            if (token == null) return fallback;
            if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer) return (float)token;

            string text = token.ToString().Trim();
            if (categories.TryGetValue(text, out float category)) return category;
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
        }

        private static bool ReadBool(JObject json, string key)
        {
            string text = json[key]?.ToString().Trim() ?? "";
            return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        private static float Clamp(float value, float min, float max)
        {
            if (float.IsNaN(value)) return min > 0f ? 1f : 0f;
            return value < min ? min : (value > max ? max : value);
        }

        /// <summary>
        /// 이 가중치를 기본값과 섞는다. 이어지는 값은 비율대로, 고르는 값(우선 대상·방어 태세)은
        /// 이쪽 비율이 절반 이상일 때만 남는다.
        /// </summary>
        public ScorerWeights BlendWithDefault(float ownRatio)
        {
            float own = Clamp(ownRatio, 0f, 1f);
            bool keeps = own >= 0.5f;
            return new ScorerWeights
            {
                AoEWeight = 1f + (AoEWeight - 1f) * own,
                FocusFire = 1f + (FocusFire - 1f) * own,
                PriorityTargetId = keeps ? PriorityTargetId : null,
                HealPriority = HealPriority * own,
                BuffPriority = 1f + (BuffPriority - 1f) * own,
                DefensiveStance = keeps && DefensiveStance,
                Reasoning = keeps ? Reasoning : ""
            };
        }

        public override string ToString()
        {
            if (IsDefault) return "ScorerWeights(default)";
            return $"ScorerWeights(aoe={AoEWeight:F1}, focus={FocusFire:F1}, target={PriorityTargetId ?? "none"}, " +
                   $"heal={HealPriority:F1}, buff={BuffPriority:F1}, defensive={DefensiveStance})";
        }
    }
}
