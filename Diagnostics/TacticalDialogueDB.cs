using System;
using System.Collections.Generic;
using System.IO;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Diagnostics
{
    /// <summary>
    /// Tactical Narrator 대사 데이터베이스
    /// JSON 파일 로드 + 3-Layer 대사 선택 (no-repeat) + placeholder 치환
    /// </summary>
    public static class TacticalDialogueDB
    {
        #region Data Structure

        // situation[category] = string[]
        private static Dictionary<string, string[]> _situation = new Dictionary<string, string[]>();
        // plan[category] = string[]
        private static Dictionary<string, string[]> _plan = new Dictionary<string, string[]>();
        // personality[companionKey][category] = string[]
        private static Dictionary<string, Dictionary<string, string[]>> _personality
            = new Dictionary<string, Dictionary<string, string[]>>();

        private static bool _isLoaded;
        private static string _modPath;

        #endregion

        #region No-Repeat History

        private static readonly LineRotation<string> _lines = new LineRotation<string>();
        private static readonly System.Random _rng = new System.Random();

        #endregion

        #region Loading

        /// <summary>언어 변경 시 재로드 (modPath 캐시 사용)</summary>
        public static void ReloadFromJson()
        {
            if (!string.IsNullOrEmpty(_modPath))
                LoadFromJson(_modPath);
        }

        /// <summary>JSON 파일에서 대사 데이터 로드</summary>
        public static void LoadFromJson(string modPath)
        {
            _modPath = modPath;

            var lang = ModSettings.Instance?.UILanguage ?? Language.English;
            string langCode = lang == Language.Korean ? "ko" :
                              lang == Language.Japanese ? "ja" :
                              lang == Language.Russian ? "ru" :
                              lang == Language.Chinese ? "zh" : "en";

            // 모드 폴더에 파일이 있으면 그것을(사용자가 고칠 수 있다), 없으면 DLL 에 든 원본을 쓴다.
            string file = $"tactical_{langCode}.json";
            _isLoaded = TryLoad(Path.Combine(modPath, "Dialogue", file))
                || TryLoadBuiltIn(file)
                || TryLoadBuiltIn("tactical_en.json");   // 번역이 없는 언어(중국어)
        }

        private static bool TryLoad(string path)
            => File.Exists(path) && TryParse(File.ReadAllText(path), path);

        private static bool TryLoadBuiltIn(string file)
        {
            using (var stream = typeof(TacticalDialogueDB).Assembly.GetManifestResourceStream(file))
            {
                if (stream == null) return false;
                using (var reader = new StreamReader(stream)) return TryParse(reader.ReadToEnd(), $"built-in {file}");
            }
        }

        private static bool TryParse(string json, string source)
        {
            try
            {
                var root = JObject.Parse(json);
                var situation = root["situation"].ToObject<Dictionary<string, string[]>>();
                var plan = root["plan"].ToObject<Dictionary<string, string[]>>();
                var personality = root["personality"].ToObject<Dictionary<string, Dictionary<string, string[]>>>();

                _situation = situation;
                _plan = plan;
                _personality = personality;
                Log.Diagnostics.Info($"[TacticalDialogueDB] Loaded from {source}: " +
                    $"sit={_situation.Count} plan={_plan.Count} personality={_personality.Count} companions");
                return true;
            }
            catch (Exception ex)
            {
                Log.Diagnostics.Error(ex, $"[TacticalDialogueDB] Failed to load {source}");
                return false;
            }
        }

        #endregion

        #region Line Selection

        /// <summary>
        /// 카테고리 + 동료에 맞는 2~3줄 대사 조합
        /// 조합 패턴: [Situation + Plan + Personality], [Situation + Personality], [Plan + Personality]
        /// </summary>
        public static string[] GetLines(TacticalNarrator.SpeechCategory category, string companionKey, Situation situation)
        {
            if (!_isLoaded) return null;

            string catKey = category.ToString();

            string sitLine = _lines.Pick("sit_" + catKey, GetArray(_situation, catKey));
            string planLine = _lines.Pick("plan_" + catKey, GetArray(_plan, catKey));
            string persLine = _lines.Pick("pers_" + companionKey + "_" + catKey,
                GetPersonalityArray(companionKey, catKey));

            // placeholder 치환
            sitLine = ReplacePlaceholders(sitLine, situation);
            planLine = ReplacePlaceholders(planLine, situation);
            persLine = ReplacePlaceholders(persLine, situation);

            // 조합 패턴 랜덤 (다양성)
            int pattern = _rng.Next(3);
            switch (pattern)
            {
                case 0: // 3줄: Situation + Plan + Personality
                    if (!string.IsNullOrEmpty(sitLine) && !string.IsNullOrEmpty(planLine) && !string.IsNullOrEmpty(persLine))
                        return new[] { sitLine, planLine, persLine };
                    break;
                case 1: // 2줄: Situation + Personality
                    if (!string.IsNullOrEmpty(sitLine) && !string.IsNullOrEmpty(persLine))
                        return new[] { sitLine, persLine };
                    break;
                case 2: // 2줄: Plan + Personality
                    if (!string.IsNullOrEmpty(planLine) && !string.IsNullOrEmpty(persLine))
                        return new[] { planLine, persLine };
                    break;
            }

            // 폴백: 있는 것들 모아서
            var result = new List<string>(3);
            if (!string.IsNullOrEmpty(sitLine)) result.Add(sitLine);
            if (!string.IsNullOrEmpty(planLine)) result.Add(planLine);
            if (!string.IsNullOrEmpty(persLine)) result.Add(persLine);

            return result.Count > 0 ? result.ToArray() : null;
        }

        /// <summary>반복 히스토리 초기화 (전투 종료 시)</summary>
        public static void ResetHistory()
        {
            _lines.Clear();
        }

        #endregion

        #region Placeholder Substitution

        private static string ReplacePlaceholders(string text, Situation situation)
        {
            if (string.IsNullOrEmpty(text) || situation == null) return text;

            // {target} — 최적 타겟 이름
            if (text.Contains("{target}"))
            {
                string targetName = situation.BestTarget?.CharacterName ?? "???";
                text = text.Replace("{target}", targetName);
            }

            // {enemyCount} — 적 수
            if (text.Contains("{enemyCount}"))
            {
                text = text.Replace("{enemyCount}", situation.Enemies.Count.ToString());
            }

            // {hp} — 본인 HP%
            if (text.Contains("{hp}"))
            {
                text = text.Replace("{hp}", $"{situation.HPPercent:F0}");
            }

            // {ally} — HP가 가장 낮은 아군
            if (text.Contains("{ally}"))
            {
                string allyName = FindLowestHPAlly(situation);
                text = text.Replace("{ally}", allyName);
            }

            // {hittable} — 공격 가능 적 수
            if (text.Contains("{hittable}"))
            {
                text = text.Replace("{hittable}", situation.HittableEnemies.Count.ToString());
            }

            return text;
        }

        private static string FindLowestHPAlly(Situation situation)
        {
            if (situation.Allies == null || situation.Allies.Count == 0) return "???";

            float lowestHP = float.MaxValue;
            string lowestName = "???";

            foreach (var ally in situation.Allies)
            {
                if (ally == null || ally == situation.Unit) continue;
                float hp = GameInterface.CombatAPI.GetHPPercent(ally);
                if (hp < lowestHP)
                {
                    lowestHP = hp;
                    lowestName = ally.CharacterName;
                }
            }
            return lowestName;
        }

        #endregion

        #region Helpers

        private static string[] GetArray(Dictionary<string, string[]> dict, string key)
        {
            return dict.TryGetValue(key, out var arr) ? arr : null;
        }

        private static string[] GetPersonalityArray(string companionKey, string catKey)
        {
            if (_personality.TryGetValue(companionKey, out var catDict))
            {
                if (catDict.TryGetValue(catKey, out var arr))
                    return arr;
            }

            // Unknown 폴백
            if (companionKey != "Unknown" && _personality.TryGetValue("Unknown", out var unknownDict))
            {
                if (unknownDict.TryGetValue(catKey, out var arr))
                    return arr;
            }

            return null;
        }

        #endregion

    }
}
