using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.AreaLogic.Etudes;
using Kingmaker.Designers.EventConditionActionSystem.Actions;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Interfaces;
using Kingmaker.Mechanics.Entities;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.View;
using Kingmaker.View.MapObjects;
using Kingmaker.View.MapObjects.InteractionComponentBase;
using Kingmaker.View.Mechanics.Destructible;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 지금 전투에서 처리하면 이로운 구조물과 장치를 찾는다.
    /// 목록(CombatObjectives)에 있거나, 눈앞의 적에게 걸린 무적을 풀거나 막힌 길을 여는 것이 분명한 물체만 목표로 삼는다.
    /// 그 밖에 동작이 달린 물체는 로그에만 남긴다.
    /// </summary>
    public static class ObjectiveScanner
    {
        private static readonly ObjectiveInfo _detectedProtection = new ObjectiveInfo(ObjectiveEffect.RemovesProtection, "Detected");

        private static readonly ObjectiveInfo _detectedPath = new ObjectiveInfo(ObjectiveEffect.OpensPath, "DetectedPath");

        private static readonly List<CombatObjective> _objectives = new List<CombatObjective>();
        private static readonly HashSet<string> _reported = new HashSet<string>();
        /// <summary>이번 전투에서 처음 본 문의 상태. 길을 막는 칸 정보가 없는 문은 상태가 바뀌었는지로 열렸는지 안다.</summary>
        private static readonly Dictionary<string, bool> _initialDoorStates = new Dictionary<string, bool>();
        private static int _scannedRound = -1;

        /// <summary>전투가 시작될 때 이전 전투의 목록을 비운다.</summary>
        public static void Reset()
        {
            _objectives.Clear();
            _reported.Clear();
            _initialDoorStates.Clear();
            _scannedRound = -1;
        }

        public static List<CombatObjective> FindActive()
        {
            // 동작 목록을 읽는 일은 맵 전체를 훑으므로 라운드마다 한 번만 한다. 라운드 도중에 나타난 물체는 다음 라운드에 잡힌다.
            int round = Game.Instance.TurnController.CombatRound;
            if (round != _scannedRound)
            {
                _scannedRound = round;
                Scan();
            }
            return _objectives.FindAll(IsActive);
        }

        /// <summary>같은 묶음의 목표물 가운데 이미 처리한 것이 있는가.</summary>
        public static bool IsPartlyDone(ObjectiveInfo info)
        {
            try
            {
                return _objectives.Exists(o => o.Info == info && !HasWorkLeft(o));
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[Objective] Group check failed for {info.Group}");
                return false;
            }
        }

        private static void Scan()
        {
            _objectives.Clear();
            var unlisted = new List<string>();
            foreach (var entity in Game.Instance.State.MapObjects)
            {
                try
                {
                    foreach (var (script, interaction) in GetScripts(entity)) Register(entity, script, interaction, unlisted);
                }
                catch (Exception ex)
                {
                    Log.Engine.Error(ex, $"[Objective] Scan failed for {entity?.UniqueId}");
                }
            }
            if (unlisted.Count > 0)
                Log.Engine.Info($"[Objective] {unlisted.Count} scripted objects are not known objectives: {string.Join("; ", unlisted)}");
        }

        private static void Register(MapObjectEntity entity, ActionsHolder script, InteractionPart interaction, List<string> unlisted)
        {
            string guid = script.AssetGuid?.ToString();
            var info = CombatObjectives.Find(guid) ?? (OnlyRemovesEnemyProtection(script) ? _detectedProtection
                : OnlyOpensPath(script) ? _detectedPath : null);
            bool isNew = _reported.Add($"{entity.UniqueId}/{guid}");
            if (info == null)
            {
                if (isNew && entity.IsInGame) unlisted.Add($"{entity.View?.name} {guid} [{Describe(script)}]");
                return;
            }

            var objective = new CombatObjective(entity, info, script, interaction);
            _objectives.Add(objective);
            if (isNew)
                Log.Engine.Info($"[Objective] Found {objective.Name} ({info.Effect}, {(interaction != null ? "switch" : $"structure HP={objective.HitPoints}")})"
                    + $" inGame={entity.IsInGame} revealed={entity.IsRevealed} active={IsActive(objective)}");
        }

        private static IEnumerable<(ActionsHolder, InteractionPart)> GetScripts(MapObjectEntity entity)
        {
            if (entity is DestructibleEntity)
            {
                foreach (var stages in entity.Parts.GetAll<ViewPartDestructionStagesActions>())
                    if (HasActions(stages.OnBecameDestroyed)) yield return (stages.OnBecameDestroyed, null);
            }

            foreach (var interaction in entity.Interactions)
            {
                var script = interaction is InteractionActionPart action ? action.Settings.Actions?.Get()
                    : interaction is InteractionSkillCheckPart check ? check.Settings.CheckPassedActions?.Get()
                    : null;
                if (HasActions(script)) yield return (script, interaction);
            }
        }

        private static bool HasActions(ActionsHolder script) => script != null && script.HasActions;

        private static bool IsActive(CombatObjective objective)
        {
            try
            {
                return objective.IsAvailable && HasWorkLeft(objective)
                    && (objective.Info.RequiredDialog == null
                        || Game.Instance.Player.Dialog.ShownDialogs.Contains(objective.Info.RequiredDialog));
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[Objective] State check failed for {objective.Name}");
                return false;
            }
        }

        /// <summary>
        /// 이 물체가 바꾸려는 게임 상태가 아직 바뀌지 않았는가. 이미 끝난 일이거나 아직 시작되지 않은 전투 단계의 장치를 거른다.
        /// 상태를 바꾸는 동작이 없으면 판단할 근거가 없으므로 남은 것으로 본다.
        /// </summary>
        private static bool HasWorkLeft(CombatObjective objective)
        {
            var actions = objective.Script.Actions.Actions;
            // 문이나 장애물을 직접 움직이지 않고 값만 바꾸는 장치는 다른 장치처럼 그 값으로 판단한다.
            if (objective.Info.Effect == ObjectiveEffect.OpensPath && actions.Any(a => a is SwitchDoor || a is HideMapObject || a is Conditional))
                return actions.Any(OpensPath);

            bool changesState = false;
            foreach (var action in actions)
            {
                bool? pending = IsPending(action, objective.Info);
                if (pending == true) return true;
                changesState |= pending.HasValue;
            }
            return !changesState;
        }

        private static bool? IsPending(GameAction action, ObjectiveInfo info)
        {
            var player = Game.Instance.Player;
            switch (action)
            {
                case CompleteEtude complete when !complete.Evaluate && complete.Etude?.Get() is BlueprintEtude etude:
                    return player.EtudesSystem.Etudes.Get(etude)?.IsPlaying == true;
                case StartEtude start when start.Etude?.Get() is BlueprintEtude etude:
                    return player.EtudesSystem.EtudeIsNotStarted(etude);
                case UnlockFlag unlock when unlock.flag != null:
                    return !player.UnlockableFlags.IsUnlocked(unlock.flag);
                case IncrementFlagValue increment when info.NeededCount > 0 && increment.Flag != null:
                    return !increment.Flag.IsUnlocked || increment.Flag.Value < info.NeededCount;
                case SummonPoolUnits pool when pool.SummonPool != null:
                    return Game.Instance.SummonPools.Get(pool.SummonPool)?.Units
                        .Any(u => u is BaseUnitEntity unit && unit.IsPlayerEnemy && unit.IsConscious) == true;
                default:
                    return null;
            }
        }

        /// <summary>하는 일이 겉모습을 바꾸고 살아 있는 적의 무적을 떼는 것뿐인가. 다른 동작이 하나라도 섞이면 아니다.</summary>
        private static bool OnlyRemovesEnemyProtection(ActionsHolder script)
        {
            bool removes = false;
            foreach (var action in script.Actions.Actions)
            {
                if (action is HideMapObject || action is ToggleObjectFx) continue;
                if (!(action is DetachBuff detach) || !IsEnemyProtection(detach)) return false;
                removes = true;
            }
            return removes;
        }

        /// <summary>문을 여닫거나 장애물을 치우는 것뿐인가. 이야기나 전투를 건드리는 동작이 섞이면 아니다.</summary>
        private static bool OnlyOpensPath(ActionsHolder script)
            => script.Actions.Actions.Any(a => a is SwitchDoor || a is HideMapObject)
               && script.Actions.Actions.All(a => a is SwitchDoor || a is HideMapObject || a is SwitchInteraction || a is Play3DSound || a is SpawnFx);

        /// <summary>지금 실행하면 막힌 길이 열리는 동작인가.</summary>
        private static bool OpensPath(GameAction action)
        {
            switch (action)
            {
                case SwitchDoor door:
                    return door.Door != null && door.Door.TryGetValue(out MapObjectEntity value) && value != null
                        && value.GetOptional<InteractionDoorPart>() is InteractionDoorPart part && OpensPath(door, part);
                case HideMapObject hide when !hide.Unhide:
                    return hide.MapObject != null && hide.MapObject.TryGetValue(out MechanicEntity obstacle)
                        && obstacle != null && obstacle.IsInGame && obstacle.View is EntityViewBase view && view.NavmeshCuts.Count > 0;
                case Conditional conditional:
                    return (conditional.ConditionsChecker.Check() ? conditional.IfTrue : conditional.IfFalse).Actions.Any(OpensPath);
                default:
                    return false;
            }
        }

        private static bool OpensPath(SwitchDoor action, InteractionDoorPart door)
        {
            bool open = door.GetState();
            if (!(open ? action.CloseIfAlreadyOpen : action.OpenIfAlreadyClosed)) return false;

            var cut = door.Settings.NavmeshCutAction;
            if (cut != InteractionDoorSettings.NavMeshCutActionSettings.DoNotTouchNavmeshCut && door.View.NavmeshCuts.Count > 0)
            {
                // 다리는 "열림"이 끊긴 상태인 경우가 많다. 어느 쪽이 막힌 상태인지는 문마다 정해져 있다.
                bool blocksWhenOpen = cut == InteractionDoorSettings.NavMeshCutActionSettings.EnableNavmeshCutWhenOpen;
                return blocksWhenOpen == open;
            }

            string id = door.Owner.UniqueId;
            if (!_initialDoorStates.TryGetValue(id, out bool initial)) _initialDoorStates[id] = initial = open;
            return open == initial;
        }

        private static bool IsEnemyProtection(DetachBuff detach)
            => IsProtection(detach.Buff)
               && detach.Target != null && detach.Target.TryGetValue(out AbstractUnitEntity value)
               && value is BaseUnitEntity unit && unit.IsPlayerEnemy && unit.IsConscious && unit.Buffs.Contains(detach.Buff);

        private static bool IsProtection(BlueprintBuff buff)
            => buff != null && buff.ComponentsArray.Any(c => c is AddImmortality || c is Untargetable || c is UnitHealthGuard);

        private static string Describe(ActionsHolder script)
            => string.Join(",", script.Actions.Actions.Select(a => a?.GetType().Name ?? "null").Distinct());
    }
}
