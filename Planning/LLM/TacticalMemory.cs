using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>끝난 전투 하나. 어떤 적에게 어떤 방침을 썼고 어떻게 됐는지.</summary>
    public class TacticalMemoryEntry
    {
        /// <summary>적의 종류(블루프린트 GUID) → 수. 이 값이 없는 옛 기록은 마지막에 남은 적만 적혀 있어 회상에 쓰지 않는다.</summary>
        [JsonProperty("enemies")]
        public Dictionary<string, int> Enemies;

        [JsonProperty("desc")]
        public string EnemyDescription;

        [JsonProperty("aoe")]
        public float AoEWeight = 1f;

        [JsonProperty("focus")]
        public float FocusFire = 1f;

        /// <summary>우선 대상으로 삼은 적의 이름. 없으면 null</summary>
        [JsonProperty("targetName")]
        public string PriorityTargetName;

        [JsonProperty("heal")]
        public float HealPriority;

        [JsonProperty("buff")]
        public float BuffPriority = 1f;

        [JsonProperty("defensive")]
        public bool DefensiveStance;

        [JsonProperty("outcome")]
        public string Outcome;

        [JsonProperty("rounds")]
        public int Rounds;

        [JsonProperty("teamHP")]
        public float FinalTeamHP;

        [JsonProperty("time")]
        public string Timestamp;
    }

    /// <summary>
    /// 전투가 끝나면 결과를 적고, 비슷한 적을 만나면 떠올려 프롬프트에 싣는다.
    /// 파일: [ModPath]/tactical_memory.json (최대 50건, 오래된 것부터 지움).
    /// </summary>
    public static class TacticalMemory
    {
        private const int MAX_ENTRIES = 50;
        private const int MAX_RECALLED = 2;
        private const float MIN_SIMILARITY = 0.5f;   // 절반도 겹치지 않으면 다른 전투다
        private const string FILENAME = "tactical_memory.json";

        private static readonly List<TacticalMemoryEntry> _entries = new List<TacticalMemoryEntry>(MAX_ENTRIES);
        private static string _filePath;

        public static void Initialize(string modPath)
        {
            if (_filePath != null) return;
            _filePath = Path.Combine(modPath, FILENAME);

            try
            {
                if (!File.Exists(_filePath)) return;
                var loaded = JsonConvert.DeserializeObject<List<TacticalMemoryEntry>>(File.ReadAllText(_filePath));
                if (loaded != null) _entries.AddRange(loaded.Where(e => e != null));
                Log.Planning.Info($"[TacticalMemory] Loaded {_entries.Count} entries ({_entries.Count(e => e.Enemies != null)} usable)");
            }
            catch (Exception ex)
            {
                Log.Planning.Error(ex, "[TacticalMemory] Load failed");
            }
        }

        public static void RecordCombatEnd(EnemyRoster enemies, ScorerWeights weights, bool isVictory, int rounds, float finalTeamHP)
        {
            if (_filePath == null || enemies.Count == 0 || weights == null || weights.IsDefault) return;

            var entry = new TacticalMemoryEntry
            {
                Enemies = enemies.CountByKind(),
                EnemyDescription = enemies.Describe(),
                AoEWeight = weights.AoEWeight,
                FocusFire = weights.FocusFire,
                PriorityTargetName = enemies.NameOf(weights.FocusTargetId),
                HealPriority = weights.HealPriority,
                BuffPriority = weights.BuffPriority,
                DefensiveStance = weights.DefensiveStance,
                Outcome = isVictory ? "win" : "loss",
                Rounds = rounds,
                FinalTeamHP = finalTeamHP,
                Timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            };

            while (_entries.Count >= MAX_ENTRIES) _entries.RemoveAt(0);
            _entries.Add(entry);
            Log.Planning.Info($"[TacticalMemory] Recorded: {Describe(entry)}, entries={_entries.Count}");
            SaveToFile();
        }

        /// <summary>비슷한 순서로, 똑같이 비슷하면 최근 것부터.</summary>
        public static List<TacticalMemoryEntry> Recall(EnemyRoster enemies)
        {
            var current = enemies.CountByKind();
            return Enumerable.Reverse(_entries)
                .Select(entry => new { entry, similarity = EnemyRoster.Similarity(current, entry.Enemies) })
                .Where(x => x.similarity >= MIN_SIMILARITY)
                .OrderByDescending(x => x.similarity)   // 안정 정렬이라 같은 값은 최근 순서가 남는다
                .Take(MAX_RECALLED)
                .Select(x => x.entry)
                .ToList();
        }

        /// <returns>기억이 없으면 null</returns>
        public static string FormatForPrompt(List<TacticalMemoryEntry> memories)
            => memories.Count == 0 ? null : string.Join("\n", memories.Select(m => "PAST: " + Describe(m)));

        /// <summary>예: "vs 2xCultist,1xPsyker, focus=2.5, target=Psyker (3 rounds, win 75%HP)"</summary>
        private static string Describe(TacticalMemoryEntry m)
        {
            var sb = new StringBuilder("vs ").Append(m.EnemyDescription);
            AppendIfChanged(sb, "focus", m.FocusFire, 1f);
            AppendIfChanged(sb, "aoe", m.AoEWeight, 1f);
            AppendIfChanged(sb, "heal", m.HealPriority, 0f);
            AppendIfChanged(sb, "buff", m.BuffPriority, 1f);
            if (m.PriorityTargetName != null) sb.Append(", target=").Append(m.PriorityTargetName);
            if (m.DefensiveStance) sb.Append(", defensive");
            return sb.Append(" (").Append(m.Rounds).Append(" rounds, ")
                .Append(m.Outcome).Append(' ').Append((int)m.FinalTeamHP).Append("%HP)").ToString();
        }

        private static void AppendIfChanged(StringBuilder sb, string name, float value, float normal)
        {
            if (value != normal) sb.Append(", ").Append(name).Append('=').Append(value.ToString("F1", CultureInfo.InvariantCulture));
        }

        private static void SaveToFile()
        {
            try
            {
                File.WriteAllText(_filePath, JsonConvert.SerializeObject(_entries, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Log.Planning.Error(ex, "[TacticalMemory] Save failed");
            }
        }
    }
}
