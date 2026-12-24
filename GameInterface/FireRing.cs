using System;
using System.Collections.Generic;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using UnityEngine;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 차례를 마칠 때마다 서 있는 자리에서 다섯 칸쯤 떨어진 고리 위의 모두를 태우는 몸통 증강 (Wrath of Drusus).
    /// 아군도 가리지 않으므로 어디에서 차례를 마치는지가 중요하다.
    /// </summary>
    public static class FireRing
    {
        private const string Feature = "510cfc47d3d040daa9d85c879943f174";
        private const string RingPattern = "5409007278d043198e890b08d7a4cc15";
        /// <summary>이 특성이 있으면 고리에 타지 않는다.</summary>
        private const string Fireproof = "1dbbd844e25b447e99f247c3a88aa5d4";

        private static HashSet<Vector2Int> _cells;
        private static int _frame = -1;
        private static BaseUnitEntity _unit;
        private static readonly List<BaseUnitEntity> _enemies = new List<BaseUnitEntity>();
        private static readonly List<BaseUnitEntity> _allies = new List<BaseUnitEntity>();

        public static bool IsActive(BaseUnitEntity unit)
        {
            if (unit == null) return false;
            if (_frame == Time.frameCount && _unit == unit) return _enemies.Count + _allies.Count > 0;
            _frame = Time.frameCount;
            _unit = unit;
            _enemies.Clear();
            _allies.Clear();
            try
            {
                if (!AugmentSpill.HasFact(unit, Feature) || AugmentSpill.HasFact(unit, AugmentSpill.TorsoOff) || GetCells().Count == 0) return false;
                _enemies.AddRange(CombatAPI.GetEnemies(unit).FindAll(e => e.IsConscious && !AugmentSpill.HasFact(e, Fireproof)));
                _allies.AddRange(CombatAPI.GetAllies(unit).FindAll(a => a.IsConscious && !AugmentSpill.HasFact(a, Fireproof)));
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, "[FireRing] Failed to read the fight");
            }
            return _enemies.Count + _allies.Count > 0;
        }

        /// <summary>그 칸에서 차례를 마치면 타는 적과 아군 수.</summary>
        public static void Count(CustomGridNodeBase node, BaseUnitEntity unit, out int enemies, out int allies)
        {
            enemies = allies = 0;
            if (node == null || !IsActive(unit)) return;
            enemies = _enemies.FindAll(e => IsBurnt(node, e)).Count;
            allies = _allies.FindAll(a => IsBurnt(node, a)).Count;
        }

        /// <summary>그 칸에서 차례를 마칠 때의 득실.</summary>
        public static float Score(CustomGridNodeBase node, BaseUnitEntity unit)
        {
            Count(node, unit, out int enemies, out int allies);
            return enemies * SC.FireRingEnemyBonus - allies * SC.FireRingAllyPenalty;
        }

        private static bool IsBurnt(CustomGridNodeBase center, BaseUnitEntity unit)
        {
            foreach (var cell in unit.GetOccupiedNodes())
            {
                var offset = new Vector2Int(cell.XCoordinateInGrid - center.XCoordinateInGrid, cell.ZCoordinateInGrid - center.ZCoordinateInGrid);
                if (_cells.Contains(offset) && cell.GetHeightGap(center) <= CombatAPI.AoELevelDiffCircle) return true;
            }
            return false;
        }

        /// <summary>고리 모양은 방향을 바꿔도 같으므로 한 방향의 칸만 읽어 둔다.</summary>
        private static HashSet<Vector2Int> GetCells()
        {
            if (_cells != null) return _cells;
            _cells = new HashSet<Vector2Int>();
            if (ResourcesLibrary.TryGetBlueprint(RingPattern) is BlueprintAttackPattern pattern)
                foreach (var cell in pattern.GetOrientedNodes(Vector2.up)) _cells.Add(cell);
            else
                Log.Engine.Warn("[FireRing] The ring pattern is missing from the game data");
            return _cells;
        }
    }
}
