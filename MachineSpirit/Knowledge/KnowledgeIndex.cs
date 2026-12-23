// MachineSpirit/Knowledge/KnowledgeIndex.cs
// 게임 지식 색인 — 한 번 만들어 파일에 저장하고, 게임이나 언어가 바뀌면 다시 만든다.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using CompanionAI_v3.Logging;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameInfo;
using Kingmaker.Localization;
using Kingmaker.Localization.Enums;
using Newtonsoft.Json;
using UnityEngine;

namespace CompanionAI_v3.MachineSpirit.Knowledge
{
    public static class KnowledgeIndex
    {
        /// <summary>항목을 만드는 방법이 바뀌면 올린다 — 이전 파일을 버리고 다시 만든다.</summary>
        private const int FormatVersion = 2;
        /// <summary>한 프레임에 쓰는 시간. 넘으면 다음 프레임으로 넘긴다.</summary>
        private const long FrameBudgetMs = 4;

        private sealed class CacheFile
        {
            public string Fingerprint;
            public List<KnowledgeEntry> Entries;
        }

        private static KnowledgeSearch _search;
        private static bool _failed;
        private static Locale _locale;

        public static bool IsReady => _search != null;
        public static bool IsIndexing { get; private set; }
        public static int IndexedCount { get; private set; }
        public static float Progress { get; private set; }
        public static string StatusText { get; private set; } = "";

        /// <summary>필요할 때 매 프레임 불러도 된다. 저장을 불러온 뒤 한 번, 언어가 바뀌면 다시 시작한다.</summary>
        public static void EnsureStarted()
        {
            if (IsIndexing) return;
            if ((IsReady || _failed) && !LanguageChanged) return;
            if (string.IsNullOrEmpty(Game.Instance?.Player?.GameId) || LoadingProcess.Instance.IsLoadingInProcess) return;

            IsIndexing = true;
            _failed = false;
            _search = null;
            _locale = LocalizationManager.Instance.CurrentLocale;
            CoroutineRunner.Start(PrepareRoutine());
        }

        private static bool LanguageChanged => LocalizationManager.Instance.CurrentLocale != _locale;

        private static IEnumerator PrepareRoutine()
        {
            try
            {
                Progress = 0f;
                StatusText = "Preparing knowledge...";
                yield return null;

                string fingerprint = Fingerprint();
                var entries = LoadCache(fingerprint);
                if (entries == null)
                {
                    var collector = new KnowledgeCollector();
                    yield return CollectRoutine(collector);
                    if (LanguageChanged) yield break;   // 두 언어가 섞였다 — 버리고 다음 프레임에 새 언어로 다시 시작한다
                    entries = collector.Entries;
                    if (entries.Count == 0)
                    {
                        Log.MachineSpirit.Warn("[KnowledgeIndex] No game texts found — knowledge search is off for this session");
                        yield break;
                    }
                    SaveCache(fingerprint, entries);
                }

                var search = new KnowledgeSearch(entries);
                var watch = Stopwatch.StartNew();
                foreach (int done in search.Build())
                {
                    if (watch.ElapsedMilliseconds < FrameBudgetMs) continue;
                    Progress = done / (float)entries.Count;
                    yield return null;
                    watch.Restart();
                }

                IndexedCount = entries.Count;
                StatusText = $"Ready ({entries.Count} entries)";
                _search = search;
                Log.MachineSpirit.Info($"[KnowledgeIndex] Ready — {entries.Count} entries ({fingerprint})");
            }
            finally
            {
                IsIndexing = false;
                _failed = _search == null;
            }
        }

        private static IEnumerator CollectRoutine(KnowledgeCollector collector)
        {
            List<string> guids;
            try
            {
                guids = BlueprintKnowledge.AllGuids();
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, "[KnowledgeIndex] Cannot list game blueprints");
                yield break;
            }

            StatusText = "Reading game texts...";
            int unreadable = 0;
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < guids.Count; i++)
            {
                try
                {
                    if (ResourcesLibrary.TryGetBlueprint(guids[i]) is BlueprintScriptableObject blueprint)
                        BlueprintKnowledge.Collect(blueprint, collector);
                }
                catch (Exception ex)
                {
                    // 게임 자료 하나가 잘못돼도 나머지는 읽는다. 같은 원인이 반복되므로 처음 것만 자세히 남긴다.
                    if (unreadable++ == 0) Log.MachineSpirit.Error(ex, $"[KnowledgeIndex] Cannot read blueprint {guids[i]}");
                }

                if (watch.ElapsedMilliseconds < FrameBudgetMs) continue;
                Progress = i / (float)guids.Count;
                do yield return null;
                while (LoadingProcess.Instance.IsLoadingInProcess);   // 불러오는 동안에는 쉰다
                if (LanguageChanged) yield break;
                watch.Restart();
            }
            Log.MachineSpirit.Info($"[KnowledgeIndex] Read {guids.Count} blueprints: {collector.Entries.Count} entries, {unreadable} unreadable");
        }

        // ── 파일 ──

        /// <summary>글이 달라질 수 있는 조건: 게임 버전, 언어, 언어 파일(번역 패치가 바꾼다).</summary>
        private static string Fingerprint()
        {
            var textFile = new FileInfo(Path.Combine(Application.streamingAssetsPath, "Localization", _locale + ".json"));
            string text = textFile.Exists ? $"{textFile.Length}-{textFile.LastWriteTimeUtc:yyyyMMddHHmmss}" : "none";
            return $"v{FormatVersion}|{GameVersion.GetVersion()}|{_locale}|{text}";
        }

        private static string CachePath => Path.Combine(
            Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "knowledge_cache.json");

        private static List<KnowledgeEntry> LoadCache(string fingerprint)
        {
            try
            {
                if (!File.Exists(CachePath)) return null;
                var cache = JsonConvert.DeserializeObject<CacheFile>(File.ReadAllText(CachePath));
                if (cache?.Fingerprint == fingerprint && cache.Entries?.Count > 0) return cache.Entries;
                Log.MachineSpirit.Info($"[KnowledgeIndex] Cached texts are from {cache?.Fingerprint ?? "an unknown version"} — reading them again");
            }
            catch (JsonException)
            {
                // 지문이 없던 이전 형식이거나 쓰다 만 파일 — 다시 만들어 덮어쓴다
                Log.MachineSpirit.Info("[KnowledgeIndex] Cache file is in an old format — reading game texts again");
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, "[KnowledgeIndex] Cache load failed");
            }
            return null;
        }

        private static void SaveCache(string fingerprint, List<KnowledgeEntry> entries)
        {
            try
            {
                File.WriteAllText(CachePath,
                    JsonConvert.SerializeObject(new CacheFile { Fingerprint = fingerprint, Entries = entries }));
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, "[KnowledgeIndex] Cache save failed");
            }
        }

        // ── 검색 ──

        /// <summary>이름이 정확히 같은 항목의 설명. 없으면 null.</summary>
        public static string DescribeByTitle(string title) => _search?.FindByTitle(title)?.Text;

        /// <summary>
        /// 게임 지식을 묻는 말이면 관련 자료를 찾는다. 질문이 아니거나 관련 자료가 없으면 null.
        /// </summary>
        public static List<SearchResult> DetectAndSearch(string message)
        {
            const int MaxResults = 3;
            if (_search == null || !LooksLikeQuestion(message)) return null;
            var results = _search.Search(message, MaxResults);
            return results.Count > 0 ? results : null;
        }

        private static readonly string[] QuestionMarks =
        {
            "?", "？", "뭐", "무엇", "어떻게", "어떤", "추천", "최적", "비교", "차이", "알려", "설명",
            "what", "how", "best", "recommend", "where", "which", "tell me", "explain"
        };

        private static bool LooksLikeQuestion(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            foreach (string mark in QuestionMarks)
                if (message.IndexOf(mark, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }
}
