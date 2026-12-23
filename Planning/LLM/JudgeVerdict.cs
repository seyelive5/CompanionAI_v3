using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 후보 계획들에 대한 LLM 의 판정. 비율의 합은 1이다.
    /// 게임·Unity 에 의존하지 않는다 (게임 없이 시험할 수 있어야 하므로).
    /// </summary>
    public sealed class JudgeVerdict
    {
        private JudgeVerdict(float[] ratios, string narration)
        {
            Ratios = ratios;
            Narration = narration;
            for (int i = 1; i < ratios.Length; i++)
                if (ratios[i] > ratios[Preferred]) Preferred = i;
        }

        /// <summary>후보별 확신 비율</summary>
        public float[] Ratios { get; }

        /// <summary>가장 높은 비율을 받은 후보 번호</summary>
        public int Preferred { get; }

        /// <summary>왜 이 행동을 하는지에 대한 설명 (화면 표시용)</summary>
        public string Narration { get; }

        /// <summary>
        /// 답을 읽는다. {"ratios":[0.7,0.3],"narration":"..."} 가 기본이고, 형식 지정을 지키지 않는 모델을 위해
        /// "A:0.7,B:0.3" 과 "A" 한 글자도 받는다.
        /// </summary>
        /// <returns>읽을 수 없으면 null</returns>
        public static JudgeVerdict Parse(string content, int count)
        {
            if (string.IsNullOrEmpty(content) || count <= 0) return null;

            var json = LLMJson.Extract(content);
            if (json != null)
                return Create(ReadRatios(json["ratios"] as JArray, count), LLMJson.ReadText(json, "narration"));

            string[] lines = content.Trim().Split(new[] { '\n' }, 2);
            string narration = lines.Length > 1 ? lines[1].Trim() : "";
            if (narration.Length > 200) narration = narration.Substring(0, 200);
            return Create(ReadLabelledRatios(lines[0], count), narration)
                ?? Create(ReadSingleLabel(content, count), narration);
        }

        /// <summary>보여 준 순서로 매겨진 비율을 원래 후보 순서로 되돌린다. shownOrder[i] = i 번째로 보여 준 후보.</summary>
        public JudgeVerdict Reorder(int[] shownOrder)
        {
            var original = new float[Ratios.Length];
            for (int i = 0; i < Ratios.Length; i++) original[shownOrder[i]] = Ratios[i];
            return new JudgeVerdict(original, Narration);
        }

        public override string ToString()
            => "JudgeVerdict(" + string.Join(",", Array.ConvertAll(Ratios, r => r.ToString("F2", CultureInfo.InvariantCulture)))
               + $", preferred={(char)('A' + Preferred)}) \"{Narration}\"";

        private static JudgeVerdict Create(float[] ratios, string narration)
        {
            if (ratios == null) return null;
            float sum = 0f;
            foreach (float r in ratios) sum += r;
            if (!(sum > 0f) || float.IsInfinity(sum)) return null;
            for (int i = 0; i < ratios.Length; i++) ratios[i] /= sum;
            return new JudgeVerdict(ratios, string.IsNullOrEmpty(narration) ? null : narration);
        }

        private static float[] ReadRatios(JArray array, int count)
        {
            if (array == null) return null;
            var ratios = new float[count];
            for (int i = 0; i < count && i < array.Count; i++)
            {
                if (array[i].Type == JTokenType.Float || array[i].Type == JTokenType.Integer)
                    ratios[i] = Math.Max(0f, (float)array[i]);
            }
            return ratios;
        }

        private static float[] ReadLabelledRatios(string line, int count)
        {
            var ratios = new float[count];
            foreach (Match m in Regex.Matches(line, @"(?<![A-Za-z])([A-Za-z])\s*[:=]\s*(\d*\.?\d+)"))
            {
                int index = char.ToUpperInvariant(m.Groups[1].Value[0]) - 'A';
                if (index < count && float.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                    ratios[index] = value;
            }
            return ratios;
        }

        private static float[] ReadSingleLabel(string content, int count)
        {
            // 낱말 속의 글자("Analyzing" 의 A)는 고른 것이 아니다
            foreach (Match m in Regex.Matches(content, @"(?<![A-Za-z])[A-Za-z](?![A-Za-z])"))
            {
                int index = char.ToUpperInvariant(m.Value[0]) - 'A';
                if (index >= count) continue;
                var ratios = new float[count];
                ratios[index] = 1f;
                return ratios;
            }
            return null;
        }
    }
}
