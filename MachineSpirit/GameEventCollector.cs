using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker.Code.UI.MVVM.VM.Bark;
using Kingmaker.Controllers.Dialog;
using Kingmaker.Controllers.TurnBased;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using Kingmaker.Mechanics.Entities;
using Kingmaker.PubSubSystem;
using Kingmaker.PubSubSystem.Core;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.DialogSystem.Blueprints;
using Kingmaker.AreaLogic.QuestSystem;
using Kingmaker.UnitLogic.Alignments;
using Kingmaker.UnitLogic.Levelup.Obsolete;
using UnityEngine;

namespace CompanionAI_v3.MachineSpirit
{
    public enum GameEventType
    {
        Bark,
        Dialogue,
        CombatStart,
        CombatEnd,
        UnitDeath,
        TurnPlanSummary,
        DamageDealt,
        HealingDone,
        RoundStart,
        VisionObservation,
        AreaTransition,
        PlayerChoice,    // Player dialogue answer selection
        SoulMarkShift,   // Conviction/alignment change
        QuestUpdate,     // Quest started/completed/failed
        WarpTravel,      // Warp travel events
        LevelUp,         // Character level up
        DialogueStart,   // Dialogue scene started
        DialogueEnd      // Dialogue scene ended
    }

    public struct GameEvent
    {
        public GameEventType Type;
        public string Speaker;
        public string Text;
        public float Timestamp;

        public override string ToString()
        {
            // Format events as sensor observations, NOT as dialogue transcripts.
            // Prevents LLMs from copying the format and generating character dialogue.
            if (Type == GameEventType.Dialogue && !string.IsNullOrEmpty(Speaker))
                return $"Cogitator log — {Speaker} said: \"{Text}\"";
            if (Type == GameEventType.Bark && !string.IsNullOrEmpty(Speaker))
                return $"Vox intercept — {Speaker} spoke: \"{Text}\"";
            if (Type == GameEventType.TurnPlanSummary && !string.IsNullOrEmpty(Speaker))
                return $"Tactical cogitator — {Speaker}: {Text}";
            if (Type == GameEventType.DamageDealt)
                return $"Weapon array — {Text}";
            if (Type == GameEventType.HealingDone)
                return $"Medicae bay — {Text}";
            if (Type == GameEventType.RoundStart)
                return $"Chrono — {Text}";
            if (Type == GameEventType.VisionObservation)
                return $"Pict-capture — {Text}";
            if (Type == GameEventType.AreaTransition)
                return $"Navigation — {Text}";
            if (Type == GameEventType.PlayerChoice)
                return $"Decision — Player chose: \"{Text}\"";
            if (Type == GameEventType.SoulMarkShift)
                return $"Conviction — {Text}";
            if (Type == GameEventType.QuestUpdate)
                return $"Mission — {Text}";
            if (Type == GameEventType.WarpTravel)
                return $"Navigation — {Text}";
            if (Type == GameEventType.LevelUp)
                return $"Advancement — {Text}";
            if (Type == GameEventType.DialogueStart)
                return $"Dialogue — {Text}";
            if (Type == GameEventType.DialogueEnd)
                return "Dialogue — Scene concluded";
            if (string.IsNullOrEmpty(Speaker))
                return $"Sensor: {Text}";
            return $"Sensor — {Speaker}: {Text}";
        }
    }

    /// <summary>
    /// MachineSpirit: Collects game events (barks, combat start/end, unit death)
    /// into a ring buffer for LLM context.
    /// </summary>
    public static class GameEventCollector
    {
        private const int MAX_EVENTS = 128; // expanded from 50
        private static readonly List<GameEvent> _events = new List<GameEvent>(MAX_EVENTS + 5);

        // Separate dialogue buffer — keeps full NPC conversation context
        private const int MAX_DIALOGUE = 30;
        private static readonly List<GameEvent> _dialogueBuffer = new List<GameEvent>(MAX_DIALOGUE + 5);
        public static IReadOnlyList<GameEvent> DialogueBuffer => _dialogueBuffer;

        // Kill tracker per combat encounter
        private static readonly Dictionary<string, int> _killCounts = new Dictionary<string, int>();
        public static IReadOnlyDictionary<string, int> KillCounts => _killCounts;

        private static bool _subscribed;

        public static IReadOnlyList<GameEvent> RecentEvents => _events;

        public static void AddEvent(GameEventType type, string speaker, string text)
        {
            if (_events.Count >= MAX_EVENTS)
                _events.RemoveAt(0);

            _events.Add(new GameEvent
            {
                Type = type,
                Speaker = speaker ?? "",
                Text = text ?? "",
                Timestamp = Time.time
            });

            // Dialogue lines only go to buffer (smart timing triggers LLM at scene end)
            if (type == GameEventType.Dialogue)
            {
                if (_dialogueBuffer.Count >= MAX_DIALOGUE)
                    _dialogueBuffer.RemoveAt(0);
                _dialogueBuffer.Add(_events[_events.Count - 1]);
            }
            // Area transition triggers Machine Spirit scan
            else if (type == GameEventType.AreaTransition)
            {
                MachineSpirit.OnAreaTransition(_events[_events.Count - 1]);
            }
        }

        /// <summary>사건을 기록하고, 잠시 모았다가 한 번에 반응하도록 예약한다.</summary>
        public static void AddAndQueue(GameEventType type, string speaker, string text)
        {
            AddEvent(type, speaker, text);
            EventCoalescer.Enqueue(_events[_events.Count - 1]);
        }

        public static void AddTurnPlanSummary(string unitName, string summary)
        {
            AddEvent(GameEventType.TurnPlanSummary, unitName, summary);
        }

        // Targeted clear methods for save/load context pollution prevention
        public static void ClearDialogueBuffer() => _dialogueBuffer.Clear();
        public static void ClearEvents() { _events.Clear(); _killCounts.Clear(); }

        // ── EventBus subscriber ──
        private static CombatEventSubscriber _subscriber;

        public static void Subscribe()
        {
            if (_subscribed) return;
            _subscriber = new CombatEventSubscriber();
            EventBus.Subscribe(_subscriber);
            _subscribed = true;
        }

        public static void Unsubscribe()
        {
            if (!_subscribed) return;
            EventBus.Unsubscribe(_subscriber);
            _subscriber = null;
            _subscribed = false;
        }

        private static int _combatRound;
        private static string _lastAreaName;

        private class CombatEventSubscriber :
            IUnitDeathHandler,
            ITurnBasedModeHandler,
            IDialogCueHandler,
            IDamageHandler,
            IHealingHandler,
            IRoundStartHandler,
            IAreaHandler,
            ISelectAnswerHandler,
            ISoulMarkShiftHandler,
            IQuestHandler,
            ILevelUpInitiateUIHandler,
            IDialogStartHandler,
            IDialogFinishHandler
        {
            public void HandleUnitDeath(AbstractUnitEntity unit)
            {
                if (!MachineSpirit.IsActive || unit == null) return;
                string name = unit.CharacterName ?? "Unknown";
                bool isEnemy = !unit.IsPlayerFaction;
                string desc = isEnemy ? $"{name} was destroyed" : $"{name} has fallen";
                AddEvent(GameEventType.UnitDeath, null, desc);

                // Track kills by party members
                if (isEnemy)
                {
                    for (int i = _events.Count - 1; i >= Math.Max(0, _events.Count - 10); i--)
                    {
                        var evt = _events[i];
                        if (evt.Type == GameEventType.DamageDealt && evt.Text.Contains(name))
                        {
                            string killer = evt.Speaker;
                            if (!string.IsNullOrEmpty(killer) && killer != "Unknown")
                            {
                                _killCounts.TryGetValue(killer, out int count);
                                _killCounts[killer] = count + 1;
                            }
                            break;
                        }
                    }
                }
            }

            public void HandleTurnBasedModeSwitched(bool isTurnBased)
            {
                if (!MachineSpirit.IsActive) return;
                if (isTurnBased)
                {
                    _combatRound = 0;
                    _killCounts.Clear();
                    AddEvent(GameEventType.CombatStart, null, "Combat initiated");
                }
                else
                {
                    AddEvent(GameEventType.CombatEnd, null, "Combat concluded");
                }
            }

            public void HandleOnCueShow(CueShowData cueShowData)
            {
                if (!MachineSpirit.IsActive) return;
                if (cueShowData?.Cue == null) return;

                try
                {
                    string text = cueShowData.Cue.DisplayText;
                    if (string.IsNullOrEmpty(text)) return;

                    string speaker = "Unknown";
                    try
                    {
                        speaker = cueShowData.Cue.Speaker?.Blueprint?.CharacterName ?? "Unknown";
                    }
                    catch { /* safe fallback */ }

                    if (text.Length > 200)
                        text = text.Substring(0, 200) + "...";

                    AddEvent(GameEventType.Dialogue, speaker, text);
                }
                catch { /* safe fallback */ }
            }

            // Combat detail events for Machine Spirit context

            public void HandleDamageDealt(RuleDealDamage dealDamage)
            {
                if (!MachineSpirit.IsActive) return;
                if (dealDamage == null) return;
                if (dealDamage.IsDot || dealDamage.IsCollisionDamage) return;

                try
                {
                    var attacker = dealDamage.Initiator as BaseUnitEntity;
                    var target = dealDamage.Target as BaseUnitEntity;
                    if (attacker == null || target == null) return;

                    int damage = dealDamage.Result;
                    if (damage <= 0) return;

                    string attackerName = attacker.CharacterName ?? "Unknown";
                    string targetName = target.CharacterName ?? "Unknown";

                    // Only track significant damage (>15% of target max HP) or killing blows
                    int maxHp = 1;
                    try { maxHp = System.Math.Max(1, target.Health.MaxHitPoints); } catch { }
                    float damagePercent = damage / (float)maxHp;
                    bool isKill = dealDamage.HPBeforeDamage > 0 && dealDamage.HPBeforeDamage <= damage;

                    if (damagePercent < 0.15f && !isKill) return;

                    string desc;
                    if (isKill)
                        desc = $"{attackerName} destroyed {targetName} ({damage} damage, killing blow)";
                    else
                        desc = $"{attackerName} dealt {damage} damage to {targetName} ({damagePercent:P0} HP)";

                    AddEvent(GameEventType.DamageDealt, attackerName, desc);
                }
                catch { /* safe fallback */ }
            }

            public void HandleHealing(RuleHealDamage healDamage)
            {
                if (!MachineSpirit.IsActive) return;
                if (healDamage == null) return;

                try
                {
                    var healer = healDamage.Initiator as BaseUnitEntity;
                    var target = healDamage.Target as BaseUnitEntity;
                    if (healer == null || target == null) return;

                    int value = healDamage.Value;
                    if (value <= 0) return;
                    if (!target.IsPlayerFaction) return; // Only track party healing

                    string healerName = healer.CharacterName ?? "Unknown";
                    string targetName = target.CharacterName ?? "Unknown";

                    AddEvent(GameEventType.HealingDone, healerName, $"{healerName} healed {targetName} for {value} HP");
                }
                catch { /* safe fallback */ }
            }

            public void HandleRoundStart(bool isTurnBased)
            {
                if (!MachineSpirit.IsActive) return;
                if (!isTurnBased) return;

                _combatRound++;
                AddEvent(GameEventType.RoundStart, null, $"Combat round {_combatRound}");
            }

            // IAreaHandler — detect area transitions
            public void OnAreaBeginUnloading() { }

            public void OnAreaDidLoad()
            {
                if (!MachineSpirit.IsActive) return;

                try
                {
                    string areaName = Kingmaker.Game.Instance?.CurrentlyLoadedArea?.AreaDisplayName;
                    if (string.IsNullOrEmpty(areaName)) return;

                    // Skip if same area (save load, etc.)
                    if (areaName == _lastAreaName) return;
                    _lastAreaName = areaName;

                    _dialogueBuffer.Clear(); // Reset dialogue context on area change
                    AddEvent(GameEventType.AreaTransition, null, $"Entered {areaName}");
                }
                catch { /* safe fallback */ }
            }

            // Player dialogue choice
            // Filter out "continue" / navigation answers (not real choices)
            public void HandleSelectAnswer(BlueprintAnswer answer)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    string text = answer?.DisplayText;
                    if (string.IsNullOrEmpty(text)) return;

                    // Filter out navigation/continue buttons — not meaningful choices
                    string trimmed = text.Trim();
                    if (trimmed.Length < 3) return;  // Too short to be meaningful
                    if (trimmed.StartsWith("[") && trimmed.EndsWith("]")) return;  // [Continue], [Leave], etc.

                    if (text.Length > 200) text = text.Substring(0, 200) + "...";

                    AddEvent(GameEventType.PlayerChoice, "Lord Captain", text);

                    // Also add to dialogue buffer for transcript context
                    if (_dialogueBuffer.Count >= MAX_DIALOGUE)
                        _dialogueBuffer.RemoveAt(0);
                    _dialogueBuffer.Add(new GameEvent
                    {
                        Type = GameEventType.PlayerChoice,
                        Speaker = "Lord Captain",
                        Text = text,
                        Timestamp = UnityEngine.Time.time
                    });

                    EventCoalescer.Enqueue(_events[_events.Count - 1]);
                }
                catch { }
            }

            // Soul mark / conviction shift
            public void HandleSoulMarkShift(ISoulMarkShiftProvider provider)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    var shift = provider?.SoulMarkShift;
                    if (shift.Direction == SoulMarkDirection.None) return;

                    string direction = shift.Direction.ToString();
                    string desc = $"Conviction shifted toward {direction}";

                    AddAndQueue(GameEventType.SoulMarkShift, null, desc);
                }
                catch { }
            }

            // Quest lifecycle
            public void HandleQuestStarted(Quest quest)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    string name = GameKnowledge.QuestTitle(quest);
                    AddAndQueue(GameEventType.QuestUpdate, null, $"New quest: {name}");
                }
                catch { }
            }

            public void HandleQuestCompleted(Quest quest)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    string name = GameKnowledge.QuestTitle(quest);
                    AddAndQueue(GameEventType.QuestUpdate, null, $"Quest completed: {name}");
                }
                catch { }
            }

            public void HandleQuestFailed(Quest quest)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    string name = GameKnowledge.QuestTitle(quest);
                    AddAndQueue(GameEventType.QuestUpdate, null, $"Quest FAILED: {name}");
                }
                catch { }
            }

            public void HandleQuestUpdated(Quest quest)
            {
                // Silent — too frequent for LLM calls, just log in sensor
                if (!MachineSpirit.IsActive) return;
                try
                {
                    string name = GameKnowledge.QuestTitle(quest);
                    AddEvent(GameEventType.QuestUpdate, null, $"Quest updated: {name}");
                }
                catch { }
            }

            // Level up detection (ILevelUpInitiateUIHandler — global subscriber)
            // LevelUpState는 [Obsolete]지만 인터페이스 시그니처이므로 유지 필요. 경고 억제.
#pragma warning disable 0612
            public void HandleLevelUpStart(BaseUnitEntity unit, Action onCommit = null, Action onStop = null, LevelUpState.CharBuildMode mode = LevelUpState.CharBuildMode.LevelUp)
            {
                if (!MachineSpirit.IsActive) return;
                if (mode != LevelUpState.CharBuildMode.LevelUp) return; // Skip chargen
                try
                {
                    string unitName = unit?.CharacterName ?? "Unknown";
                    AddAndQueue(GameEventType.LevelUp, null, $"{unitName} reached a new level");
                }
                catch { }
            }
#pragma warning restore 0612

            // Dialogue scene start/end — smart timing for LLM reactions
            public void HandleDialogStarted(BlueprintDialog dialog)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    AddEvent(GameEventType.DialogueStart, null, "Scene started");
                    MachineSpirit.OnDialogueStarted();
                }
                catch { }
            }

            public void HandleDialogFinished(BlueprintDialog dialog, bool success)
            {
                if (!MachineSpirit.IsActive) return;
                try
                {
                    AddEvent(GameEventType.DialogueEnd, null, "Dialogue ended");
                    MachineSpirit.OnDialogueEnded();
                }
                catch { }
            }
        }
    }

    // ── Harmony Patch for BarkPlayer ──
    [HarmonyPatch(typeof(BarkPlayer), nameof(BarkPlayer.Bark),
        new Type[] { typeof(Entity), typeof(string), typeof(float), typeof(string),
                     typeof(BaseUnitEntity), typeof(bool), typeof(string), typeof(Color) })]
    public static class BarkPlayerPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Entity entity, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            // Gate bark collection on MachineSpirit being active
            if (!MachineSpirit.IsActive) return;

            string speaker = "Unknown";
            try
            {
                if (entity is BaseUnitEntity bue)
                    speaker = bue.CharacterName ?? "Unknown";
            }
            catch { /* safe fallback */ }

            GameEventCollector.AddEvent(GameEventType.Bark, speaker, text);
        }
    }
}
