using System;
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using UnityEngine;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// Pasqal 의 Neural Agony Probe 가 차례마다 바닥에 만드는 한 칸짜리 자리들.
    /// 그 칸 위에서는 모든 능력치와 피해가 오르고 밖에서는 그만큼 내려가며,
    /// 칸마다 첫 무기 공격은 공격 횟수에 들지 않고 이동력도 없애지 않는다.
    /// </summary>
    public static class FocusCells
    {
        private const string FocusZone = "007cee49ddec4c6abc8b304dc91c03a0";
        /// <summary>공격 횟수에 들지 않는 공격이 남은 칸. 그 칸에서 공격하면 사라진다.</summary>
        private const string FreeAttackZone = "e41c50dde10848879c1f09f22b2e0e56";
        /// <summary>칸이 듣는 유닛: Pasqal 본인과, 과부하로 같은 효과를 받은 아군.</summary>
        private const string PasqalBackground = "777d9f9c570443b59120e78f2d9dd515";
        private const string SharedFocus = "4f70f2eb9442429e8cc65f6fc6f8f0a1";

        private static int _frame = -1;
        private static BaseUnitEntity _unit;
        private static Vector3 _position;
        private static bool _isHolding;
        private static bool _isHoldingKnown;
        private static readonly List<AreaEffectEntity> _focus = new List<AreaEffectEntity>();
        private static readonly List<AreaEffectEntity> _freeAttacks = new List<AreaEffectEntity>();

        /// <summary>지금 이 유닛이 쓸 수 있는 칸이 깔려 있는가. 칸은 그 유닛의 차례에만 있다.</summary>
        public static bool IsActive(BaseUnitEntity unit)
        {
            Refresh(unit);
            return _focus.Count > 0;
        }

        public static bool IsFocused(Vector3 position, BaseUnitEntity unit)
        {
            Refresh(unit);
            return _focus.Exists(zone => zone.WouldContain(unit, position));
        }

        public static bool HasFreeAttack(Vector3 position, BaseUnitEntity unit)
        {
            Refresh(unit);
            return _freeAttacks.Exists(zone => zone.WouldContain(unit, position)) && IsFocused(position, unit);
        }

        /// <summary>공격할 수 있는 칸을 두고 칸 밖으로 나가는가.</summary>
        public static bool WouldLeave(Vector3 position, BaseUnitEntity unit)
        {
            if (!IsActive(unit)) return false;
            if (!_isHoldingKnown)
            {
                _isHoldingKnown = true;
                _isHolding = IsFocused(unit.Position, unit) && CountAffordableAttacks(unit) > 0
                             && !IsTooClose(unit) && CombatAPI.CanAttackFrom(unit.CurrentUnwalkableNode, unit);
            }
            return _isHolding && !IsFocused(position, unit);
        }

        /// <summary>물러나는 것이 먼저인가. 원거리 유닛이 적과 붙었거나, 이 칸의 덤을 다 쓴 채 적이 안전거리 안에 있다.</summary>
        private static bool IsTooClose(BaseUnitEntity unit)
        {
            var preference = CombatAPI.GetRangePreference(unit);
            if (preference != RangePreference.PreferRanged) return false;
            if (CombatAPI.IsInThreateningArea(unit)) return true;
            if (HasFreeAttack(unit.Position, unit)) return false;
            float nearest = float.MaxValue;
            foreach (var enemy in CombatAPI.GetEnemies(unit))
                if (enemy.IsConscious) nearest = Mathf.Min(nearest, CombatAPI.GetDistanceInTiles(unit, enemy));
            return CombatAPI.ShouldRetreat(unit, preference, nearest, CombatAPI.GetWeaponRangeProfile(unit).ClampedMinSafeDistance);
        }

        /// <summary>남은 AP 로 주 무기 공격을 몇 번 할 수 있는가. 공격 횟수를 다 썼으면 0.</summary>
        public static int CountAffordableAttacks(BaseUnitEntity unit)
        {
            var preference = CombatAPI.GetRangePreference(unit);
            var attack = CombatAPI.FindAnyAttackAbility(unit, preference)
                         ?? CombatAPI.FindAnyAttackAbility(unit, preference, includeDangerousAoE: true);
            if (attack?.Weapon == null) return 0;
            float cost = CombatAPI.GetEffectiveAPCost(attack);
            return cost <= 0f ? 1 : Mathf.FloorToInt(CombatAPI.GetCurrentAP(unit) / cost);
        }

        private static void Refresh(BaseUnitEntity unit)
        {
            if (_frame == Time.frameCount && _unit == unit && (unit == null || _position == unit.Position)) return;
            _frame = Time.frameCount;
            _unit = unit;
            _isHoldingKnown = false;
            _focus.Clear();
            _freeAttacks.Clear();
            if (unit == null) return;
            _position = unit.Position;

            try
            {
                foreach (var zone in Game.Instance.State.AreaEffects)
                {
                    if (zone == null || !zone.IsInGame || zone.IsEnded || zone.View == null) continue;
                    if (zone.Blueprint.AssetGuid == FocusZone) _focus.Add(zone);
                    else if (zone.Blueprint.AssetGuid == FreeAttackZone) _freeAttacks.Add(zone);
                }
                if (_focus.Count > 0 && !AugmentSpill.HasFact(unit, PasqalBackground) && !AugmentSpill.HasFact(unit, SharedFocus)) _focus.Clear();
            }
            catch (Exception ex)
            {
                _focus.Clear();
                Log.Engine.Error(ex, "[FocusCells] Failed to read the cells");
            }
        }
    }
}
