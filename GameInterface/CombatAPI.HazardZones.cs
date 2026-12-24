using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Items.Components;                 // AreaEffectClusterComponent
using Kingmaker.Controllers;                                 // AreaEffectsController.CheckInertWarpEffect
using Kingmaker.Designers.EventConditionActionSystem.Actions; // Conditional, DodgeActions
using Kingmaker.Designers.Mechanics.Facts;                   // TurnBasedModeEventsTrigger
using Kingmaker.ElementsSystem;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Mechanics.Actions;                           // ContextActionApplyDOT
using Kingmaker.Mechanics.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;
using Kingmaker.UnitLogic.Levelup.Obsolete.Blueprints.Spells; // SpellDescriptor
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Mechanics.Components;              // AddFactContextActions
using Kingmaker.Utility;
using Kingmaker.Utility.StatefulRandom;
using UnityEngine;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 서 있거나 지나가면 다치는 바닥 구역.
    /// 피해는 들어설 때, 라운드마다, 구역이 끝날 때 가운데 어디에나 있을 수 있고 "특정 표식이 없으면" 같은 조건에 싸여 있기도 하다.
    /// 조건은 유닛마다 답이 다르므로 게임의 판정을 그대로 돌려 본다.
    /// </summary>
    public static partial class CombatAPI
    {
        private enum HarmTiming
        {
            /// <summary>들어서거나 움직이거나 나갈 때. 이미 안에 가만히 있으면 더 다치지 않는다.</summary>
            Passing,
            /// <summary>안에 있는 동안 라운드마다.</summary>
            Staying,
            /// <summary>구역이 끝나는 순간 안에 있으면(예고된 폭발).</summary>
            Ending
        }

        private sealed class ZoneHarm
        {
            public HarmTiming Timing;
            public ActionList Actions;
            /// <summary>버프를 거쳐 다치는 구역에서 그 버프가 걸리는 조건.</summary>
            public ConditionsChecker Guard;
        }

        private static readonly Dictionary<BlueprintAbilityAreaEffect, List<ZoneHarm>> _zoneHarms =
            new Dictionary<BlueprintAbilityAreaEffect, List<ZoneHarm>>();

        // 칸마다 되풀이해 묻는 값이라 같은 프레임의 같은 유닛이면 다시 구하지 않는다.
        private static int _hazardFrame = -1;
        private static BaseUnitEntity _hazardUnit;
        private static Vector3 _hazardUnitPosition;
        private static bool _hazardUnitIsPsychic;
        private static bool _hazardUnitIsHurt;
        private static bool _hazardUnitIsSilenced;
        private static readonly List<AreaEffectEntity> _enteringHazards = new List<AreaEffectEntity>();
        /// <summary>들어서면 다치는 구역 가운데 유닛이 이미 안에 있어 다치고 있는 것을 뺀 나머지.</summary>
        private static readonly List<AreaEffectEntity> _newHazards = new List<AreaEffectEntity>();

        /// <summary>유닛이 지금 자리에 그대로 있으면 다음 차례 전에 바닥 구역 때문에 다치는가.</summary>
        public static bool IsUnitInDamagingAoE(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            RefreshHazards(unit);
            return _hazardUnitIsHurt;
        }

        /// <summary>유닛이 그 자리로 가면 바닥 구역 때문에 다치는가.</summary>
        public static bool IsPositionInDamagingAoE(Vector3 position, BaseUnitEntity unit)
        {
            if (unit == null) return false;
            RefreshHazards(unit);
            return _enteringHazards.Exists(zone => zone.WouldContain(unit, position));
        }

        /// <summary>
        /// 이동 후보에서 빼야 하는 자리인가. 다치는 구역, 사이커의 능력이 막히는 구역,
        /// 지금의 좋은 자리를 버리게 되는 자리를 함께 본다.
        /// </summary>
        public static bool IsPositionInHazardZone(Vector3 position, BaseUnitEntity unit)
        {
            if (IsPositionInDamagingAoE(position, unit)) return true;
            if (_hazardUnitIsPsychic && IsPositionInPsychicNullZone(position)) return true;
            return AbandonsGoodSpot(position, unit);
        }

        /// <summary>유닛이 다치거나 사이커 능력이 막히는 구역 안에 있는가.</summary>
        public static bool IsUnitInHazardZone(BaseUnitEntity unit)
            => IsUnitInDamagingAoE(unit) || (unit != null && _hazardUnitIsSilenced);

        /// <summary>
        /// 그 자리로 가면 지금은 피하고 있는 위험에 새로 걸리는가. 이동 계획이 후보를 거를 때 쓴다.
        /// 이미 어떤 구역 안에 있으면 그 구역만 따지지 않는다. 멀리 못 가는 유닛이 옴짝달싹 못 하게 되기 때문이다.
        /// 다치고 있는 유닛은 벗어나는 것이 먼저이므로 지금의 좋은 자리를 버리는지는 따지지 않는다.
        /// </summary>
        public static bool EntersHazard(Vector3 position, BaseUnitEntity unit)
        {
            if (unit == null) return false;
            RefreshHazards(unit);
            if (_hazardUnitIsPsychic && !_hazardUnitIsSilenced && IsPositionInPsychicNullZone(position)) return true;
            return _newHazards.Exists(zone => zone.WouldContain(unit, position))
                   || (!_hazardUnitIsHurt && AbandonsGoodSpot(position, unit));
        }

        /// <summary>지금 서 있는 좋은 자리를 버리는가: 적의 폭발을 구조물로 끌어들이는 자리, 화염을 막는 엄폐, Pasqal 의 집중 칸.</summary>
        private static bool AbandonsGoodSpot(Vector3 position, BaseUnitEntity unit)
            => BlastLure.WouldSpoil(position, unit) || FlameCover.WouldExpose(position, unit) || FocusCells.WouldLeave(position, unit);

        private static void ClearHazardCache()
        {
            _hazardFrame = -1;
            _hazardUnit = null;
        }

        private static void RefreshHazards(BaseUnitEntity unit)
        {
            if (_hazardFrame == Time.frameCount && _hazardUnit == unit && _hazardUnitPosition == unit.Position) return;
            _hazardFrame = Time.frameCount;
            _hazardUnit = unit;
            _hazardUnitPosition = unit.Position;
            _hazardUnitIsHurt = false;
            _hazardUnitIsPsychic = HasPsychicAbilities(unit);
            _hazardUnitIsSilenced = _hazardUnitIsPsychic && IsUnitInPsychicNullZone(unit);
            _enteringHazards.Clear();
            _newHazards.Clear();

            foreach (var zone in Game.Instance.State.AreaEffects)
            {
                try
                {
                    CollectHazard(zone, unit);
                }
                catch (Exception ex)
                {
                    Log.Engine.Error(ex, $"[Hazard] Check failed for {zone?.Blueprint?.name}");
                }
            }
        }

        private static void CollectHazard(AreaEffectEntity zone, BaseUnitEntity unit)
        {
            if (zone == null || !zone.IsInGame || zone.IsEnded || zone.View == null || !CanAffect(zone, unit)) return;
            var harms = GetZoneHarms(zone.Blueprint);
            if (harms.Count == 0) return;

            using (ContextData<DisableStatefulRandomContext>.Request())
            using (ContextData<AreaEffectContextData>.Request().Setup(zone))
            using (zone.Context.GetDataScope(unit.ToITargetWrapper()))
            {
                bool staying = harms.Exists(h => h.Timing != HarmTiming.Passing && IsDue(h, zone) && WillHurt(h));
                if (!staying && !harms.Exists(h => h.Timing == HarmTiming.Passing && WillHurt(h))) return;
                _enteringHazards.Add(zone);
                if (staying && zone.Contains(unit)) _hazardUnitIsHurt = true;
                else _newHazards.Add(zone);
            }
        }

        /// <summary>이 구역이 유닛에게 작용하는가. 아군이 깐 구역이라도 대상이 "모두"이면 아군도 다친다.</summary>
        private static bool CanAffect(AreaEffectEntity zone, BaseUnitEntity unit)
        {
            if (zone.Context == null) return false;
            if (unit.Features.Flying && zone.Context.SpellDescriptor.HasAnyFlag(SpellDescriptor.Ground)) return false;
            return zone.Context.MaybeCaster == null || zone.IsSuitableTargetType(unit);
        }

        /// <summary>끝날 때 터지는 구역은 다음 차례가 오기 전에 끝나는 것만 피하면 된다.</summary>
        private static bool IsDue(ZoneHarm harm, AreaEffectEntity zone)
            => harm.Timing != HarmTiming.Ending || (zone.Duration.HasValue && zone.Lifetime.Value + 1 >= zone.Duration.Value.Value);

        private static bool WillHurt(ZoneHarm harm)
            => (harm.Guard == null || harm.Guard.Check()) && Hurts(harm.Actions, evaluateConditions: true);

        private static List<ZoneHarm> GetZoneHarms(BlueprintAbilityAreaEffect blueprint)
        {
            if (_zoneHarms.TryGetValue(blueprint, out var harms)) return harms;

            // 여러 구역을 하나로 묶어 다루는 구역은 자기 동작 대신 묶음 쪽 동작을 쓴다.
            var cluster = blueprint.ComponentsArray.OfType<AreaEffectClusterComponent>().FirstOrDefault(c => !c.Disabled);
            var components = cluster != null ? cluster.ClusterLogicBlueprint.ComponentsArray : blueprint.ComponentsArray;

            harms = new List<ZoneHarm>();
            foreach (var component in components)
            {
                if (component == null || component.Disabled) continue;
                if (component is AbilityAreaEffectRunAction run) AddRunHarms(harms, run);
                else if (component is AbilityAreaEffectBuff buff) AddBuffHarms(harms, buff);
            }
            _zoneHarms[blueprint] = harms;
            if (harms.Count > 0)
                Log.Engine.Info($"[Hazard] {blueprint.name} hurts: {string.Join(", ", harms.Select(h => h.Timing).Distinct())}");
            return harms;
        }

        private static void AddRunHarms(List<ZoneHarm> harms, AbilityAreaEffectRunAction run)
        {
            AddHarm(harms, HarmTiming.Passing, run.UnitEnter);
            AddHarm(harms, HarmTiming.Passing, run.UnitMove);
            AddHarm(harms, HarmTiming.Passing, run.UnitExit);
            AddHarm(harms, HarmTiming.Staying, run.Round);
            AddHarm(harms, HarmTiming.Ending, run.EffectEndForEachUnit);
        }

        private static void AddBuffHarms(List<ZoneHarm> harms, AbilityAreaEffectBuff zoneBuff)
        {
            if (zoneBuff.Buff == null) return;
            foreach (var actions in zoneBuff.Buff.ComponentsArray.OfType<AddFactContextActions>().Where(c => !c.Disabled))
            {
                AddHarm(harms, HarmTiming.Passing, actions.Activated, zoneBuff.Condition);
                AddHarm(harms, HarmTiming.Staying, actions.NewRound, zoneBuff.Condition);
                AddHarm(harms, HarmTiming.Staying, actions.RoundEnd, zoneBuff.Condition);
            }
            foreach (var trigger in zoneBuff.Buff.ComponentsArray.OfType<TurnBasedModeEventsTrigger>().Where(c => !c.Disabled))
            {
                AddHarm(harms, HarmTiming.Staying, trigger.RoundStartActions, zoneBuff.Condition);
                AddHarm(harms, HarmTiming.Staying, trigger.RoundEndActions, zoneBuff.Condition);
                AddHarm(harms, HarmTiming.Staying, trigger.UnitTurnStartActions, zoneBuff.Condition);
                AddHarm(harms, HarmTiming.Staying, trigger.UnitTurnEndActions, zoneBuff.Condition);
            }
        }

        private static void AddHarm(List<ZoneHarm> harms, HarmTiming timing, ActionList actions, ConditionsChecker guard = null)
        {
            if (Hurts(actions, evaluateConditions: false))
                harms.Add(new ZoneHarm { Timing = timing, Actions = actions, Guard = guard });
        }

        /// <summary>
        /// 동작 목록이 대상을 다치게 하는가. evaluateConditions 가 false 이면 조건을 따지지 않고 가능성만 본다.
        /// </summary>
        private static bool Hurts(ActionList list, bool evaluateConditions)
        {
            if (list?.Actions == null) return false;
            foreach (var action in list.Actions)
                if (action != null && Hurts(action, evaluateConditions)) return true;
            return false;
        }

        private static bool Hurts(GameAction action, bool evaluateConditions)
        {
            switch (action)
            {
                case ContextActionDealDamage _:
                case ContextActionDealWounds _:
                case ContextActionApplyDOT _:
                case ContextActionKill _:
                    return true;
                case Conditional conditional when evaluateConditions:
                    return Hurts(conditional.ConditionsChecker.Check() ? conditional.IfTrue : conditional.IfFalse, true);
                case Conditional conditional:
                    return Hurts(conditional.IfTrue, false) || Hurts(conditional.IfFalse, false);
                // 피하거나 버틸 수 있는 피해도 굴려 봐야 아는 것이므로 다친다고 본다.
                case ContextActionSavingThrow save:
                    return Hurts(save.Actions, evaluateConditions);
                case ContextActionConditionalSaved saved:
                    return Hurts(saved.Failed, evaluateConditions) || Hurts(saved.Succeed, evaluateConditions);
#pragma warning disable CS0612 // 더 쓰지 않는다고 표시됐지만 증기 구역 등 원본 두 곳에 남아 있다.
                case DodgeActions dodge:
                    return Hurts(dodge.ActionsOnHit, evaluateConditions);
#pragma warning restore CS0612
                default:
                    return false;
            }
        }

        /// <summary>
        /// 유닛이 사이킥 사용 불가 구역(Inert Warp Effect)에 있는지 확인
        /// 워프 데미지 존은 AreaEffectRestrictions.CannotUsePsychicPowers 플래그를 가짐
        /// </summary>
        public static bool IsUnitInPsychicNullZone(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            try
            {
                var node = (CustomGridNodeBase)(Pathfinding.GraphNode)unit.CurrentNode;
                if (node == null) return false;
                return AreaEffectsController.CheckInertWarpEffect(node);
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] IsUnitInPsychicNullZone error");
                return false;
            }
        }

        /// <summary>
        /// 특정 위치가 사이킥 사용 불가 구역에 있는지 확인
        /// 이동 후보 타일 평가에 사용
        /// </summary>
        public static bool IsPositionInPsychicNullZone(Vector3 position)
        {
            try
            {
                foreach (var areaEffect in Game.Instance.State.AreaEffects)
                {
                    if (areaEffect == null) continue;
                    if (areaEffect.Blueprint.HasInertWarpEffect && areaEffect.Contains(position))
                        return true;
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] IsPositionInPsychicNullZone error");
            }
            return false;
        }

        /// <summary>
        /// 유닛이 사이킥 능력을 보유하고 있는지 확인
        /// </summary>
        public static bool HasPsychicAbilities(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            try
            {
                var abilities = unit.Abilities;
                if (abilities == null) return false;
                foreach (var ability in abilities.RawFacts)
                {
                    if (ability?.Blueprint?.IsPsykerAbility == true)
                        return true;
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[CombatAPI] HasPsychicAbilities failed for {unit?.CharacterName}");
            }
            return false;
        }
    }
}
