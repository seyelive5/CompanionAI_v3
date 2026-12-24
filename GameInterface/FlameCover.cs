using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Mechanics.Actions;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.View.Covers;
using UnityEngine;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 완전 엄폐 뒤에 있으면 전혀 다치지 않고, 아니면 전투가 끝날 때까지 타는 큰 화염을 라운드마다 뿜는 두목 (Heldrake).
    /// 화염은 우리 차례가 끝난 뒤에 나오므로 차례를 마칠 때 서 있는 자리가 중요하다.
    /// </summary>
    public static class FlameCover
    {
        private static readonly string[] _flames =
        {
            "3e7d82e2c9aa4f8cb93e27dc5c945c34", // 넓게 뿜기
            "dae6eee49f724219bc48089d2415326f"  // 길게 뿜기
        };

        public enum Shelter
        {
            None,
            /// <summary>시야가 막혔거나 두목의 몸 일부에서만 완전 엄폐다. 게임은 이 보호를 라운드의 첫 화염에만 준다.</summary>
            FirstFlame,
            /// <summary>라운드에 몇 번을 뿜어도 막아 준다.</summary>
            EveryFlame
        }

        private static int _frame = -1;
        private static BaseUnitEntity _unit;
        private static Vector3 _position;
        private static BaseUnitEntity _source;
        private static Shelter _shelter;
        private static bool _mustStay;
        private static bool _isMustStayKnown;
        private static readonly Dictionary<Vector3, Shelter> _known = new Dictionary<Vector3, Shelter>();

        /// <summary>이 유닛이 화염을 피해야 하는 전투인가.</summary>
        public static bool IsActive(BaseUnitEntity unit)
        {
            Refresh(unit);
            return _source != null;
        }

        /// <summary>그 자리가 화염을 얼마나 막아 주는가.</summary>
        public static Shelter GetShelter(Vector3 position, BaseUnitEntity unit)
        {
            Refresh(unit);
            if (_source == null) return Shelter.EveryFlame;
            if (!_known.TryGetValue(position, out var shelter)) _known[position] = shelter = Measure(position);
            return shelter;
        }

        /// <summary>지금 엄폐한 자리를 지켜야 하는가. 여기서 적을 칠 수 있거나, 나가면 쓰러질 만큼 약할 때다.</summary>
        public static bool ShouldStay(BaseUnitEntity unit)
        {
            Refresh(unit);
            if (_source == null || _shelter == Shelter.None) return false;
            if (!_isMustStayKnown)
            {
                _isMustStayKnown = true;
                _mustStay = CanAttackFrom(unit.CurrentUnwalkableNode, unit) || WouldDie(unit);
            }
            return _mustStay;
        }

        /// <summary>지켜야 할 엄폐를 두고 화염에 드러나는 자리로 가는가.</summary>
        public static bool WouldExpose(Vector3 position, BaseUnitEntity unit)
            => IsActive(unit) && GetShelter(position, unit) < _shelter && ShouldStay(unit);

        public static bool CanAttackFrom(CustomGridNodeBase node, BaseUnitEntity unit)
            => CombatAPI.CountHittableEnemiesFromPosition(unit, node, CombatAPI.GetEnemies(unit), allies: CombatAPI.GetAllies(unit), logBlocked: false) > 0;

        /// <summary>화염을 한 번 맞고 붙은 불에 한 번 데면 쓰러지는가.</summary>
        public static bool WouldDie(BaseUnitEntity unit)
        {
            Refresh(unit);
            if (_source == null) return false;
            int worst = 0;
            foreach (var fact in _source.Abilities.RawFacts)
            {
                if (!IsFlame(fact?.Data)) continue;
                int burn = fact.Data.Blueprint.ElementsArray.OfType<ContextActionApplyDOT>()
                    .Where(dot => dot.DamageValue.ValueType == ContextValueType.Simple).Select(dot => dot.DamageValue.Value).DefaultIfEmpty(0).Max();
                worst = Math.Max(worst, CombatAPI.GetDamagePrediction(fact.Data, unit).MaxDamage + burn);
            }
            return worst >= unit.Health.HitPointsLeft;
        }

        private static void Refresh(BaseUnitEntity unit)
        {
            if (_frame == Time.frameCount && _unit == unit && (unit == null || _position == unit.Position)) return;
            _frame = Time.frameCount;
            _unit = unit;
            _source = null;
            _shelter = Shelter.None;
            _isMustStayKnown = false;
            _known.Clear();
            if (unit == null) return;
            _position = unit.Position;

            try
            {
                if (unit.IsPet || !Game.Instance.TurnController.TurnBasedModeActive) return;
                foreach (var enemy in Game.Instance.State.AllBaseUnits)
                {
                    if (!enemy.IsInCombat || !enemy.IsConscious || !enemy.IsEnemy(unit)) continue;
                    if (!enemy.Abilities.RawFacts.Any(fact => IsFlame(fact?.Data))) continue;
                    _source = enemy;
                    break;
                }
                if (_source != null) _shelter = Measure(unit.Position);
            }
            catch (Exception ex)
            {
                _source = null;
                Log.Engine.Error(ex, "[FlameCover] Failed to read the fight");
            }
        }

        private static bool IsFlame(AbilityData ability)
            => ability?.Blueprint != null && Array.IndexOf(_flames, ability.Blueprint.AssetGuid?.ToString()) >= 0;

        /// <summary>
        /// 게임은 두 번 판정한다. 뿜는 순간에는 두목의 몸 전체에서 본 엄폐가 완전 엄폐여야 하고,
        /// 그와 별개로 라운드가 바뀌거나 유닛이 움직일 때 두목의 가장 가까운 칸에서 본 엄폐로 보호를 붙여 둔다.
        /// 뒤의 것은 화염을 한 번 뿜으면 사라진다.
        /// </summary>
        private static Shelter Measure(Vector3 position)
        {
            if (LosCalculations.GetWarhammerLos(_source, position, _unit.SizeRect).CoverType == LosCalculations.CoverType.Full)
                return Shelter.EveryFlame;

            var origin = _source.GetInnerNodeNearestToTarget(position);
            if (origin == null) return Shelter.None;
            var cover = LosCalculations.GetWarhammerLos(origin.Vector3Position, default, position, _unit.SizeRect).CoverType;
            return cover >= LosCalculations.CoverType.Full ? Shelter.FirstFlame : Shelter.None;
        }
    }
}
