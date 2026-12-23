// MachineSpirit/LLMText.cs
// 대화 LLM 의 글 처리 — 스트림 줄 나누기, 생각 과정 제거, 역할극 서술 제거, 화면 표시용 정리.
// 게임·Unity 에 의존하지 않는다 (게임 없이 시험할 수 있어야 하므로).
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CompanionAI_v3.MachineSpirit
{
    /// <summary>
    /// 바이트 스트림을 UTF-8 줄 단위로 나눈다.
    /// 조각마다 따로 글자로 바꾸면 한글처럼 여러 바이트인 글자가 경계에서 깨지므로, 줄이 완성된 뒤에 바꾼다.
    /// </summary>
    internal sealed class Utf8LineBuffer
    {
        private readonly List<byte> _line = new List<byte>(1024);

        public void Append(byte[] data, int count, Action<string> onLine)
        {
            for (int i = 0; i < count; i++)
            {
                if (data[i] == (byte)'\n') Flush(onLine);
                else _line.Add(data[i]);
            }
        }

        /// <summary>줄바꿈 없이 끝난 마지막 줄까지 내보낸다.</summary>
        public void Flush(Action<string> onLine)
        {
            if (_line.Count == 0) return;
            string line = Encoding.UTF8.GetString(_line.ToArray()).Trim();
            _line.Clear();
            if (line.Length > 0) onLine(line);
        }
    }

    /// <summary>스트림에서 &lt;think&gt;…&lt;/think&gt; 구간을 걸러 낸다. 태그가 조각 경계에서 잘려도 동작한다.</summary>
    internal sealed class ThinkTagFilter
    {
        private const string Open = "<think>";
        private const string Close = "</think>";

        private string _buffer = "";
        private bool _inside;

        /// <summary>보여 줄 글만 돌려준다. 없으면 null.</summary>
        public string Feed(string text)
        {
            _buffer += text;
            var visible = new StringBuilder();
            while (true)
            {
                string tag = _inside ? Close : Open;
                int idx = _buffer.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    int keep = PartialTagLength(_buffer, tag);
                    if (!_inside) visible.Append(_buffer, 0, _buffer.Length - keep);
                    _buffer = _buffer.Substring(_buffer.Length - keep);
                    return visible.Length > 0 ? visible.ToString() : null;
                }
                if (!_inside) visible.Append(_buffer, 0, idx);
                _buffer = _buffer.Substring(idx + tag.Length);
                _inside = !_inside;
            }
        }

        /// <summary>응답이 끝났을 때, 태그인 줄 알고 잡아 둔 나머지 글을 돌려준다. 없으면 null.</summary>
        public string Finish()
        {
            string rest = _inside ? null : _buffer;
            _buffer = "";
            return string.IsNullOrEmpty(rest) ? null : rest;
        }

        private static int PartialTagLength(string text, string tag)
        {
            for (int n = Math.Min(tag.Length - 1, text.Length); n > 0; n--)
                if (string.Compare(text, text.Length - n, tag, 0, n, StringComparison.OrdinalIgnoreCase) == 0)
                    return n;
            return 0;
        }
    }

    internal static class LLMText
    {
        /// <summary>
        /// 완성된 응답 정리: 생각 과정, JSON 포장, 역할극 서술, 마크다운 별표를 걷어 낸다.
        /// 정리한 결과가 비면 서술 제거 이전의 글을 돌려준다 — 과하게 지워 무응답이 되는 것보다 낫다.
        /// </summary>
        public static string Clean(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";

            text = StripThinking(text);
            text = UnwrapJsonResponse(text) ?? "";
            text = SpeakerLabel.Replace(text, "");
            text = Bold.Replace(text, "$1");

            string cleaned = DropNarrationLines(DropActions(text)).Trim();
            return cleaned.Length > 0 ? cleaned : text.Replace("*", "").Trim();
        }

        private static readonly Regex ThinkBlock = new Regex(@"<think>.*?(</think>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline);

        /// <summary>
        /// 생각 과정 제거. 여는 태그가 프롬프트 틀에 들어 있어 닫는 태그만 오는 모델도 있고,
        /// 길이 제한에 걸려 닫는 태그가 오지 않는 경우도 있다.
        /// </summary>
        private static string StripThinking(string text)
        {
            text = ThinkBlock.Replace(text, "");
            int orphan = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            return orphan >= 0 ? text.Substring(orphan + "</think>".Length) : text;
        }

        // 줄 맨 앞의 "**이름:**" / "**이름**:" (이름은 네 단어까지)
        private static readonly Regex SpeakerLabel = new Regex(
            @"^[ \t]*\*\*[\w'’.\-]+(?: [\w'’.\-]+){0,3}(?::\*\*|\*\*:)[ \t]*", RegexOptions.Multiline);

        private static readonly Regex Bold = new Regex(@"\*\*([^*\n]+)\*\*");

        private static readonly Regex Starred = new Regex(@"\*([^*\n]+)\*");

        /// <summary>
        /// *행동 묘사* 는 지우고 *강조* 는 별표만 떼어 낸다.
        /// 문장 중간의 별표는 강조로 본다 — 지우면 "I *do not* trust them" 의 뜻이 뒤집힌다.
        /// </summary>
        private static string DropActions(string text)
        {
            return Starred.Replace(text, m => IsAction(text, m) ? "" : m.Groups[1].Value);
        }

        private static bool IsAction(string text, Match m)
        {
            int before = m.Index - 1;
            while (before >= 0 && (text[before] == ' ' || text[before] == '\t')) before--;
            bool startsSentence = before < 0 || ".!?…\n\"”)*".IndexOf(text[before]) >= 0;
            if (!startsSentence) return false;

            int after = m.Index + m.Length;
            if (after < text.Length && !char.IsWhiteSpace(text[after])) return false;  // "*Never*," 처럼 바로 이어짐
            while (after < text.Length && (text[after] == ' ' || text[after] == '\t')) after++;
            bool endsLine = after >= text.Length || text[after] == '\n' || text[after] == '\r';
            if (endsLine) return true;

            bool singleWord = m.Groups[1].Value.IndexOf(' ') < 0;
            return !singleWord && !char.IsLower(text[after]);
        }

        // 머신 스피릿이나 함장을 3인칭으로 서술하는 줄, 그리고 표정·몸짓만 적은 줄.
        // "The enemy …", "They …" 처럼 평범한 문장은 건드리지 않는다.
        private static readonly Regex NarrationLine = new Regex(
            @"^\s*(?:(?:The )?(?:Machine Spirit|Lord Captain)(?:'s \w+)? (?:said|says|walked|looked|looks|raised|drew|turned|turns|smiled|nodded|nods|shook|whispered|muttered|sighed|laughed|frowned|grinned|glanced|hummed|hums|paused|pauses)\b" +
            @"|(?:He|She) (?:smiled|nodded|shook (?:his|her) head|whispered|muttered|sighed|frowned|grinned|glanced)\b)");

        private static string DropNarrationLines(string text)
        {
            var kept = new StringBuilder(text.Length);
            foreach (string line in text.Split('\n'))
            {
                if (NarrationLine.IsMatch(line)) continue;
                if (kept.Length > 0) kept.Append('\n');
                kept.Append(line.TrimEnd('\r'));
            }
            return kept.ToString();
        }

        /// <summary>
        /// 모델이 응답을 {"response":"..."} (또는 content/message/text/reply) JSON 으로 감쌀 때 안쪽 글만 꺼낸다.
        /// 프롬프트 규칙으로 1차 차단하되, 모델이 무시할 때의 안전망. 중간에 잘린 JSON 도 처리한다.
        /// </summary>
        private static string UnwrapJsonResponse(string text)
        {
            string t = text.TrimStart();
            if (t.Length == 0 || t[0] != '{') return text;

            try
            {
                var obj = JObject.Parse(t);
                var field = obj["response"] ?? obj["content"] ?? obj["message"] ?? obj["text"] ?? obj["reply"];
                if (field != null && field.Type == JTokenType.String)
                    return field.ToString();
            }
            catch (JsonException)
            {
                // 잘리거나 어긋난 JSON — 아래의 느슨한 추출로 넘어간다
            }

            var m = Regex.Match(t, "\"(?:response|content|message|text|reply)\"\\s*:\\s*\"");
            if (!m.Success) return text;
            string inner = t.Substring(m.Index + m.Length).TrimEnd();
            if (inner.EndsWith("}")) inner = inner.Substring(0, inner.Length - 1).TrimEnd();
            if (inner.EndsWith("\"")) inner = inner.Substring(0, inner.Length - 1);
            return inner.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\"", "\"");
        }

        private static readonly Regex UnityRichTag = new Regex(
            @"<(/?(?:b|i|size|color|material|quad)\b[^<>]*)>", RegexOptions.IgnoreCase);

        /// <summary>
        /// 사용자와 모델이 쓴 글이 화면 서식 태그로 해석되지 않게 꺾쇠 모양만 바꾼다.
        /// (짝이 맞지 않는 태그 하나로 대화 줄 전체의 서식이 풀린다)
        /// </summary>
        public static string EscapeRichText(string text)
            => string.IsNullOrEmpty(text) || text.IndexOf('<') < 0 ? text ?? "" : UnityRichTag.Replace(text, "‹$1›");

        private static readonly Regex AnyTag = new Regex(@"<[^<>]+>");

        /// <summary>게임 설명문의 서식 태그(&lt;b&gt;, &lt;color&gt;, &lt;link&gt;)를 걷어 낸다.</summary>
        public static string StripTags(string text)
            => string.IsNullOrEmpty(text) || text.IndexOf('<') < 0 ? text ?? "" : AnyTag.Replace(text, "");

        /// <summary>
        /// 서버가 본문에 적어 준 오류 설명. 형식이 다르면 null.
        /// Ollama {"error":"…"} · OpenAI/Groq {"error":{"message":"…"}} · Gemini [{"error":{"message":"…"}}]
        /// </summary>
        public static string ServerErrorMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                var root = JToken.Parse(body);
                if (root is JArray list) root = list.Count > 0 ? list[0] : null;
                var error = (root as JObject)?["error"];
                string message = error is JObject detail ? detail["message"]?.ToString() : error?.ToString();
                return string.IsNullOrWhiteSpace(message) ? null : message.Trim();
            }
            catch (JsonException)
            {
                return null;  // HTML 오류 쪽 등 — 상태 코드만으로 안내한다
            }
        }
    }
}
