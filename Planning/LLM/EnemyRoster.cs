using System;
using System.Collections.Generic;
using System.Linq;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 이번 전투에서 본 모든 적. 분석 결과의 적 목록에는 죽은 적이 없으므로, 전투가 끝날 때 그 목록을 쓰면
    /// 마지막에 남은 적만 기억하게 된다. 게임·Unity 에 의존하지 않는다.
    /// </summary>
    public sealed class EnemyRoster
    {
        private struct Seen
        {
            public string Kind;
            public string Name;
        }

        private readonly Dictionary<string, Seen> _seen = new Dictionary<string, Seen>();

        public int Count => _seen.Count;

        /// <param name="kind">적의 종류 (블루프린트 GUID). 이름은 언어에 따라 달라져 비교에 쓰지 않는다.</param>
        public void Observe(string id, string kind, string name)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(kind)) return;
            if (!_seen.ContainsKey(id)) _seen[id] = new Seen { Kind = kind, Name = name ?? "Unknown" };
        }

        public void Clear() => _seen.Clear();

        public string NameOf(string id) => id != null && _seen.TryGetValue(id, out var seen) ? seen.Name : null;

        /// <summary>종류별 수</summary>
        public Dictionary<string, int> CountByKind()
            => _seen.Values.GroupBy(s => s.Kind).ToDictionary(g => g.Key, g => g.Count());

        /// <summary>예: "2xCultist,1xPsyker"</summary>
        public string Describe()
            => string.Join(",", _seen.Values.GroupBy(s => s.Name)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Count()}x{g.Key}"));

        /// <summary>두 구성이 겹치는 정도 (0~1). 종류별로 적은 쪽 수의 합 / 많은 쪽 수의 합.</summary>
        public static float Similarity(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b)
        {
            if (a == null || b == null) return 0f;
            int shared = 0, total = 0;
            foreach (string kind in a.Keys.Union(b.Keys))
            {
                a.TryGetValue(kind, out int inA);
                b.TryGetValue(kind, out int inB);
                shared += Math.Min(inA, inB);
                total += Math.Max(inA, inB);
            }
            return total > 0 ? (float)shared / total : 0f;
        }
    }
}
