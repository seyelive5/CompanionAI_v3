using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>LLM 답에서 JSON 을 꺼내 읽는 공용 도우미. 게임·Unity 에 의존하지 않는다.</summary>
    internal static class LLMJson
    {
        /// <summary>
        /// 앞뒤에 설명이 섞여 있어도 첫 '{' 부터 읽는다. 답의 끝은 언제나 설명 글이므로,
        /// 토큰 한도에 걸려 그 글이 중간에 잘렸으면 글을 닫아 앞의 값들을 살린다. JSON 이 아니면 null.
        /// </summary>
        public static JObject Extract(string text)
        {
            int start = text?.IndexOf('{') ?? -1;
            if (start < 0) return null;
            int end = text.LastIndexOf('}');
            return (end > start ? TryParse(text.Substring(start, end - start + 1)) : null)
                ?? TryParse(text.Substring(start) + "\"}");
        }

        private static JObject TryParse(string json)
        {
            try
            {
                return JObject.Parse(json);
            }
            catch (JsonException)
            {
                return null;   // 읽을 수 없는 답. 부른 쪽이 실패로 기록한다
            }
        }

        /// <summary>적힌 번호가 보여 준 적의 번호면 그 적의 ID, 아니면 null.</summary>
        public static string ReadEnemyId(JObject json, string key, System.Collections.Generic.IReadOnlyList<string> shownEnemyIds)
        {
            var token = json[key];
            if (token == null || shownEnemyIds == null) return null;
            if (!int.TryParse(token.ToString(), out int index)) return null;
            return index >= 0 && index < shownEnemyIds.Count ? shownEnemyIds[index] : null;
        }

        /// <summary>글을 읽어 최대 길이로 자른다. 없거나 비어 있으면 빈 문자열.</summary>
        public static string ReadText(JObject json, string key, int maxLength = 200)
        {
            string text = json[key]?.ToString().Trim() ?? "";
            return text.Length > maxLength ? text.Substring(0, maxLength) : text;
        }
    }
}
