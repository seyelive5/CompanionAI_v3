// Data/LineRotation.cs
using System.Collections.Generic;

namespace CompanionAI_v3.Data
{
    /// <summary>여러 대사 중 하나를 무작위로 고르되, 같은 자리에서 방금 한 말은 피한다.</summary>
    internal sealed class LineRotation<TKey>
    {
        private readonly Dictionary<TKey, int> _last = new Dictionary<TKey, int>();
        private readonly System.Random _random = new System.Random();

        public string Pick(TKey key, string[] lines)
        {
            if (lines == null || lines.Length == 0) return null;
            if (lines.Length == 1) return lines[0];

            int index;
            if (_last.TryGetValue(key, out int last) && last < lines.Length)
            {
                index = _random.Next(lines.Length - 1);
                if (index >= last) index++;   // 방금 한 말의 자리를 건너뛴다
            }
            else
            {
                index = _random.Next(lines.Length);
            }
            _last[key] = index;
            return lines[index];
        }

        public void Clear() => _last.Clear();
    }
}
