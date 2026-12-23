// MachineSpirit/Knowledge/KnowledgeEntry.cs
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace CompanionAI_v3.MachineSpirit.Knowledge
{
    /// <summary>게임 자료에서 읽은 설명 하나. 제목은 게임 화면에 나오는 이름이다.</summary>
    public class KnowledgeEntry
    {
        public string Id;           // Blueprint GUID
        public string Title;
        public string Text;
        public string Category;     // weapon, ability, quest, lore

        public override string ToString() => $"{Title} ({Category})";
    }

    /// <summary>
    /// 자료를 모으며 다듬는다: 서식 표시를 떼고, 이름이나 설명이 없는 것은 버리고, 같은 이름은 하나로 합친다.
    /// 게임에는 이름과 설명이 같은 복제본(적 전용, 등급별)이 많아, 그대로 두면 검색 결과가 같은 글로 채워진다.
    /// </summary>
    public sealed class KnowledgeCollector
    {
        /// <summary>한 항목의 설명 길이 상한. 프롬프트에 붙는 길이이기도 하다.</summary>
        public const int MaxTextLength = 600;

        private readonly Dictionary<(string category, string title), KnowledgeEntry> _byTitle
            = new Dictionary<(string, string), KnowledgeEntry>();

        public List<KnowledgeEntry> Entries { get; } = new List<KnowledgeEntry>();

        public void Add(string id, string category, string title, string text)
        {
            title = Clean(title);
            text = Clean(text);
            if (title.Length == 0 || text.Length == 0) return;

            if (!_byTitle.TryGetValue((category, title), out var entry))
            {
                entry = new KnowledgeEntry { Id = id, Category = category, Title = title, Text = Truncate(text) };
                _byTitle[(category, title)] = entry;
                Entries.Add(entry);
                return;
            }

            bool alreadyThere = entry.Text.Contains(Truncate(text));
            if (alreadyThere || entry.Text.Length + text.Length + 1 > MaxTextLength) return;
            entry.Text += "\n" + text;
        }

        private static string Truncate(string text)
            => text.Length <= MaxTextLength ? text : text.Substring(0, MaxTextLength);

        // 화면에서만 값이 채워지는 자리({uip|...})는 X 로, 나머지 틀 표시는 떼어 낸다
        private static readonly Regex UiValue = new Regex(@"\{uip\|[^}]*\}", RegexOptions.Compiled);
        private static readonly Regex Template = new Regex(@"\{[^}]*\}", RegexOptions.Compiled);
        private static readonly Regex Spaces = new Regex(@"\s+", RegexOptions.Compiled);

        private static string Clean(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            text = UiValue.Replace(LLMText.StripTags(text), "X");
            return Spaces.Replace(Template.Replace(text, ""), " ").Trim();
        }
    }
}
