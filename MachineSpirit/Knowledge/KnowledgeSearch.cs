// MachineSpirit/Knowledge/KnowledgeSearch.cs
// 게임 지식 검색 — 게임 API 에 기대지 않는 순수 계산.
using System;
using System.Collections.Generic;
using System.Text;

namespace CompanionAI_v3.MachineSpirit.Knowledge
{
    public class SearchResult
    {
        public float Score;
        public KnowledgeEntry Entry;
    }

    /// <summary>
    /// 질문과 관련된 항목을 찾는다. 질문에 항목 이름이 나오면 그 항목이 먼저이고,
    /// 이름이 없으면 질문의 낱말 대부분이 설명에 나오는 항목만 낱말 점수(BM25) 순으로 고른다.
    /// 관련 없는 자료를 붙이면 대화가 엉뚱해지므로, 확실하지 않으면 아무것도 돌려주지 않는다.
    /// </summary>
    public sealed class KnowledgeSearch
    {
        private const float K1 = 1.2f;
        private const float B = 0.75f;
        /// <summary>질문의 낱말 무게 중 설명에 나와야 하는 비율.</summary>
        private const float MinCoverage = 0.6f;
        private const int MinMatchedTokens = 2;

        private readonly IReadOnlyList<KnowledgeEntry> _entries;
        private readonly string[] _titles;             // 띄어쓰기·기호를 뺀 이름
        private readonly int[] _lengths;
        private readonly Dictionary<string, List<(int doc, int count)>> _postings
            = new Dictionary<string, List<(int, int)>>();
        private readonly Dictionary<string, int> _byTitle = new Dictionary<string, int>();
        private float _averageLength;

        public KnowledgeSearch(IReadOnlyList<KnowledgeEntry> entries)
        {
            _entries = entries;
            _titles = new string[entries.Count];
            _lengths = new int[entries.Count];
        }

        /// <summary>항목을 하나씩 색인에 넣는다. 한 번에 다 하면 화면이 멈추므로 부르는 쪽이 나눠 돌린다.</summary>
        public IEnumerable<int> Build()
        {
            long total = 0;
            var counts = new Dictionary<string, int>();
            for (int i = 0; i < _entries.Count; i++)
            {
                _titles[i] = Condense(_entries[i].Title, null, null);
                if (!_byTitle.ContainsKey(_titles[i])) _byTitle[_titles[i]] = i;

                counts.Clear();
                foreach (string token in Tokenize(_entries[i].Title + "\n" + _entries[i].Text))
                {
                    counts.TryGetValue(token, out int count);
                    counts[token] = count + 1;
                    _lengths[i]++;
                }
                foreach (var pair in counts)
                {
                    if (!_postings.TryGetValue(pair.Key, out var list))
                        _postings[pair.Key] = list = new List<(int, int)>();
                    list.Add((i, pair.Value));
                }
                total += _lengths[i];
                _averageLength = Math.Max(1f, total / (float)(i + 1));
                yield return i;
            }
        }

        /// <summary>이름이 정확히 같은 항목. 없으면 null.</summary>
        public KnowledgeEntry FindByTitle(string title)
        {
            string key = Condense(title, null, null);
            return key.Length > 0 && _byTitle.TryGetValue(key, out int index) ? _entries[index] : null;
        }

        public List<SearchResult> Search(string query, int max)
        {
            var results = FindMentionedTitles(query);
            var seen = new HashSet<KnowledgeEntry>();
            foreach (var result in results) seen.Add(result.Entry);

            foreach (var result in FindByWords(query))
                if (seen.Add(result.Entry)) results.Add(result);

            if (results.Count > max) results.RemoveRange(max, results.Count - max);
            return results;
        }

        // ── 이름 찾기 ──

        private List<SearchResult> FindMentionedTitles(string query)
        {
            var wordStarts = new HashSet<int>();
            var wordEnds = new HashSet<int>();
            string condensed = Condense(query, wordStarts, wordEnds);

            var found = new List<(int index, int start, int end)>();
            for (int i = 0; i < _titles.Length; i++)
            {
                int start = FindTitle(condensed, _titles[i], wordStarts, wordEnds);
                if (start >= 0) found.Add((i, start, start + _titles[i].Length));
            }
            // 긴 이름이 더 구체적이다. "헤비 볼터"를 물었으면 "볼터"는 답이 아니다.
            found.Sort((a, b) => (b.end - b.start) != (a.end - a.start)
                ? (b.end - b.start).CompareTo(a.end - a.start)
                : a.index.CompareTo(b.index));

            var results = new List<SearchResult>();
            var kept = new List<(int start, int end)>();
            foreach (var item in found)
            {
                bool insideLonger = kept.Exists(k => k.start <= item.start && item.end <= k.end
                    && (k.end - k.start) > (item.end - item.start));
                if (insideLonger) continue;
                kept.Add((item.start, item.end));
                results.Add(new SearchResult { Entry = _entries[item.index], Score = 100f + item.end - item.start });
            }
            return results;
        }

        private static int FindTitle(string query, string title, HashSet<int> wordStarts, HashSet<int> wordEnds)
        {
            if (title.Length < 2 || StopWords.Contains(title)) return -1;
            // 한글·한자·가나 이름 뒤에는 조사가 바로 붙는다. 다른 글자는 낱말이 끝나야 같은 이름이다.
            bool suffixAllowed = IsUnspacedScript(title[title.Length - 1]);
            for (int at = query.IndexOf(title, StringComparison.Ordinal); at >= 0;
                 at = query.IndexOf(title, at + 1, StringComparison.Ordinal))
            {
                if (wordStarts.Contains(at) && (suffixAllowed || wordEnds.Contains(at + title.Length))) return at;
            }
            return -1;
        }

        /// <summary>소문자로 바꾸고 글자와 숫자만 이어 붙인다. 낱말의 시작·끝 자리를 함께 적는다.</summary>
        private static string Condense(string text, HashSet<int> wordStarts, HashSet<int> wordEnds)
        {
            var sb = new StringBuilder();
            foreach (string word in SplitWords(text))
            {
                wordStarts?.Add(sb.Length);
                sb.Append(word);
                wordEnds?.Add(sb.Length);
            }
            return sb.ToString();
        }

        // ── 낱말 찾기 ──

        private List<SearchResult> FindByWords(string query)
        {
            var results = new List<SearchResult>();
            var scores = new Dictionary<int, (float score, float covered, int matched)>();
            float totalWeight = 0f;
            foreach (string token in new HashSet<string>(Tokenize(query)))
            {
                _postings.TryGetValue(token, out var list);
                float weight = Weight(list?.Count ?? 0);
                totalWeight += weight;   // 자료에 없는 낱말도 세야 잡담이 걸러진다
                if (list == null) continue;
                foreach (var (doc, count) in list)
                {
                    scores.TryGetValue(doc, out var s);
                    float norm = count * (K1 + 1f) / (count + K1 * (1f - B + B * _lengths[doc] / _averageLength));
                    scores[doc] = (s.score + weight * norm, s.covered + weight, s.matched + 1);
                }
            }

            foreach (var pair in scores)
            {
                if (pair.Value.matched < MinMatchedTokens || pair.Value.covered < MinCoverage * totalWeight) continue;
                results.Add(new SearchResult { Entry = _entries[pair.Key], Score = pair.Value.score });
            }
            results.Sort((a, b) => b.Score.CompareTo(a.Score));
            return results;
        }

        private float Weight(int documentCount)
            => (float)Math.Log((_entries.Count - documentCount + 0.5f) / (documentCount + 0.5f) + 1f);

        /// <summary>
        /// 검색 단위로 나눈다. 한글·한자·가나는 두 글자씩 겹쳐 자른다 —
        /// 조사나 어미가 붙어도("엄폐가", "엄폐물은") 같은 조각("엄폐")이 나온다.
        /// </summary>
        public static IEnumerable<string> Tokenize(string text)
        {
            foreach (string word in SplitWords(text))
            {
                if (word.Length < 2 || StopWords.Contains(word)) continue;
                if (!IsUnspacedScript(word[0]))
                {
                    yield return word;
                    continue;
                }
                for (int i = 0; i + 2 <= word.Length; i++)
                    yield return word.Substring(i, 2);
            }
        }

        private static IEnumerable<string> SplitWords(string text)
        {
            if (string.IsNullOrEmpty(text)) yield break;
            text = text.ToLowerInvariant();
            int start = -1;
            for (int i = 0; i <= text.Length; i++)
            {
                bool inWord = i < text.Length && char.IsLetterOrDigit(text[i]);
                bool scriptChanged = inWord && start >= 0 && IsUnspacedScript(text[i]) != IsUnspacedScript(text[i - 1]);
                if (start >= 0 && (!inWord || scriptChanged))
                {
                    yield return text.Substring(start, i - start);
                    start = -1;
                }
                if (inWord && start < 0) start = i;
            }
        }

        /// <summary>낱말 사이를 띄지 않거나 조사가 붙는 글자: 가나, 한자, 한글.</summary>
        private static bool IsUnspacedScript(char c)
            => (c >= '\u3040' && c <= '\u30FF') || (c >= '\u3400' && c <= '\u9FFF') || (c >= '\uAC00' && c <= '\uD7A3');

        /// <summary>질문에 흔히 쓰이지만 무엇을 묻는지는 말해 주지 않는 낱말.</summary>
        private static readonly HashSet<string> StopWords = new HashSet<string>
        {
            "the", "a", "an", "is", "are", "was", "were", "be", "been", "being", "am",
            "have", "has", "had", "do", "does", "did", "will", "would", "could",
            "should", "may", "might", "shall", "can", "to", "of", "in", "for",
            "on", "with", "at", "by", "from", "as", "into", "through", "during",
            "before", "after", "above", "below", "between", "out", "off", "over",
            "under", "again", "further", "then", "once", "and", "but", "or",
            "nor", "not", "so", "very", "just", "about", "up", "it", "its",
            "this", "that", "these", "those", "i", "me", "my", "we", "our", "us",
            "you", "your", "he", "him", "his", "she", "her", "they", "them",
            "what", "which", "who", "whom", "when", "where", "why", "how",
            "go", "goes", "going", "next", "see", "saw", "look", "think", "want", "need", "like", "good", "bad", "get", "make",
            "now", "today", "here", "there", "any", "some", "more", "most", "all", "one", "if", "because", "happen", "happens",
            "tell", "explain", "mean", "work", "works", "use", "please", "know", "best", "recommend",
            "뭐야", "뭐지", "뭔가", "뭔데", "뭐임", "뭐예요", "무엇", "무엇인가", "무엇이야", "무슨", "어떤", "어떤가", "어떻게", "어때",
            "왜", "언제", "어디", "어디서", "누구", "얼마", "얼마나", "돼", "되나", "되나요", "되지", "해", "하나", "하나요", "하지", "할까", "좋아", "좋을까",
            "알려", "알려줘", "알려주세요", "설명", "설명해", "설명해줘", "추천", "추천해", "추천해줘", "말해줘", "있어", "있나", "있나요", "이거", "그거", "저거",
            "것", "수", "좀", "그럼", "그냥", "너는", "나는", "우리", "지금", "오늘"
        };
    }
}
