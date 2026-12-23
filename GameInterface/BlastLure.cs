using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities.Components.Patterns;
using Kingmaker.Controllers.FogOfWar.LineOfSight;
using UnityEngine;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 우리 공격은 통하지 않고 적 두목의 폭발로만 부서지는 구조물이 있는 전투.
    /// 두목은 자기에게 가장 가까운 우리 유닛의 칸에 폭발을 예고하고 한 라운드 뒤에 터뜨린다.
    /// 그래서 가장 가까운 유닛이 구조물 곁에 서 있으면 폭발이 구조물을 덮는다. 예고된 칸에서 물러나는 일은 위험 구역 판정이 맡는다.
    /// </summary>
    public static class BlastLure
    {
        private sealed class Rule
        {
            /// <summary>폭발을 예고하는 능력과, 그 자리에 생기는 구역.</summary>
            public string Ability;
            public string Zone;
            /// <summary>이 표식이 있는 유닛은 폭발에 휩쓸리면 죽는다.</summary>
            public string[] Victims;
        }

        private const string BunkerMark = "cbf7fc6ea56a4fe1a5f089fc6b810d5e";
        private const string MagusMark = "82951bf86a534a23ad16563297c0228c";
        /// <summary>두목이 노릴 수 있는 유닛에게 전투 시작 때 붙는 표식.</summary>
        private const string CandidateMark = "8053b3a3c8e447c5ab444221a71b3484";

        private static readonly Rule[] _rules =
        {
            // 마구스의 염동력 폭발. 자기 폭발에는 마구스 자신도 죽는다.
            new Rule
            {
                Ability = "459d59962a184d46b5665ad6f5f04e3f",
                Zone = "8b5b029702154833b2c99fd903adda49",
                Victims = new[] { BunkerMark, MagusMark }
            },
            new Rule
            {
                Ability = "f6a20d652bdc4dd68aabcffbdf7f06e6",
                Zone = "c83b8db0a85b44818f63c844d5c5d7f1",
                Victims = new[] { BunkerMark }
            }
        };

        /// <summary>폭발 모양: 5×5 칸에서 네 모서리를 뺀 21칸.</summary>
        private const int BlastRadius = 2;

        /// <summary>두목에게 붙어 서면 폭발 대신 밀쳐내기를 먼저 쓴다.</summary>
        private const int PushRange = 1;

        private static int _frame = -1;
        private static BaseUnitEntity _unit;
        private static BaseUnitEntity _boss;
        private static BaseUnitEntity _focus;
        private static bool _holds;
        private static readonly List<BaseUnitEntity> _victims = new List<BaseUnitEntity>();
        private static readonly List<BaseUnitEntity> _others = new List<BaseUnitEntity>();

        /// <summary>다음 폭발을 끌어들일 대상. 유도할 전투가 아니거나 이 유닛은 노려지지 않으면 null.</summary>
        public static BaseUnitEntity GetFocus(BaseUnitEntity unit)
        {
            Refresh(unit);
            return _focus;
        }

        /// <summary>지금 자리 그대로면 다음 폭발이 부술 대상을 덮는가.</summary>
        public static bool IsBaitSet(BaseUnitEntity unit)
        {
            Refresh(unit);
            return _focus != null && _holds;
        }

        /// <summary>유닛이 그 자리에 서면 다음 폭발이 부술 대상을 덮는가.</summary>
        public static bool IsBaitPosition(Vector3 position, BaseUnitEntity unit)
        {
            Refresh(unit);
            return _focus != null && WouldHold(position);
        }

        /// <summary>
        /// 유닛이 그 자리로 가면 유도가 깨지는가. 이미 되어 있으면 그것을 깨는 자리를,
        /// 아직이면 목표 구조물보다 앞으로 나서는 자리를 막는다. 물러나는 이동은 막지 않는다.
        /// </summary>
        public static bool WouldSpoil(Vector3 position, BaseUnitEntity unit)
        {
            Refresh(unit);
            // 두목만 남았으면 마음껏 다가가 싸워도 된다.
            if (_focus == null || _focus == _boss || WouldHold(position)) return false;
            if (_holds) return true;
            float distance = DistanceToBoss(position);
            return distance <= BaitDistance(_focus) && distance < DistanceToBoss(unit.Position);
        }

        private static void Refresh(BaseUnitEntity unit)
        {
            if (_frame == Time.frameCount && _unit == unit) return;
            _frame = Time.frameCount;
            _unit = unit;
            _boss = _focus = null;
            _holds = false;
            _victims.Clear();
            _others.Clear();

            try
            {
                if (unit != null && Game.Instance.TurnController.TurnBasedModeActive) FindLure(unit);
            }
            catch (Exception ex)
            {
                _focus = null;
                Log.Engine.Error(ex, "[Lure] Failed to read the fight");
            }
        }

        private static void FindLure(BaseUnitEntity unit)
        {
            var fighters = Game.Instance.State.AllBaseUnits.Where(u => u.IsInCombat && u.IsConscious).ToList();
            Rule rule = null;
            foreach (var enemy in fighters)
            {
                if (!enemy.IsEnemy(unit)) continue;
                rule = Array.Find(_rules, r => enemy.Abilities.RawFacts.Any(a => IsBlueprint(a, r.Ability)));
                if (rule == null) continue;
                _boss = enemy;
                break;
            }
            if (rule == null || !HasMark(unit, CandidateMark)) return;

            var pending = Game.Instance.State.AreaEffects.Where(z => !z.IsEnded && z.Blueprint.AssetGuid?.ToString() == rule.Zone).ToList();
            _victims.AddRange(fighters.Where(u => u.IsEnemy(unit) && rule.Victims.Any(mark => HasMark(u, mark)) && !pending.Exists(z => z.Contains(u))));
            _others.AddRange(fighters.Where(u => u != unit && HasMark(u, CandidateMark)));
            if (_victims.Count == 0) return;

            // 누군가 두목에게 붙어 싸우고 있으면 폭발은 어디로도 유도할 수 없다. 다른 유닛까지 묶어 두지 않는다.
            if (_others.Append(unit).Any(u => DistanceToBoss(u) <= PushRange)) return;

            // 앞질러 나간 동료가 적은 구조물부터, 그중 두목에게서 먼 것부터 부순다. 전진하면서 차례로 부수게 된다.
            _focus = _victims.OrderBy(CountAhead).ThenByDescending(BaitDistance).First();
            _holds = WouldHold(unit.Position);
        }

        /// <summary>이 구조물로 유도하려는 유닛보다 두목에게 가까이 가 있어 폭발을 대신 끌어가는 유닛 수.</summary>
        private static int CountAhead(BaseUnitEntity victim)
            => _others.Select(o => o.Position).Append(_unit.Position)
                .Count(p => DistanceToBoss(p) <= BaitDistance(victim) && !Covers(p, victim));

        private static float BaitDistance(BaseUnitEntity victim)
            => victim == _boss ? BlastRadius : DistanceToBoss(victim) - BlastRadius;

        /// <summary>유닛이 그 자리에 섰다고 치고, 두목에게 가장 가까운 유닛이 모두 부술 대상 곁에 있는지 본다. 동점이면 무작위로 뽑히기 때문이다.</summary>
        private static bool WouldHold(Vector3 position)
        {
            float own = DistanceToBoss(position);
            float nearest = _others.Count == 0 ? own : Mathf.Min(own, _others.Min(o => DistanceToBoss(o)));
            return nearest > PushRange
                && (own > nearest || CoversAny(position))
                && _others.TrueForAll(o => DistanceToBoss(o) > nearest || CoversAny(o.Position));
        }

        private static bool CoversAny(Vector3 position) => _victims.Exists(v => Covers(position, v));

        private static bool Covers(Vector3 center, BaseUnitEntity victim)
        {
            if (!(center.GetNearestNodeXZUnwalkable() is CustomGridNodeBase node)) return false;
            bool inShape = victim.GetOccupiedNodes().Any(cell =>
            {
                int dx = Mathf.Abs(cell.XCoordinateInGrid - node.XCoordinateInGrid);
                int dz = Mathf.Abs(cell.ZCoordinateInGrid - node.ZCoordinateInGrid);
                return dx <= BlastRadius && dz <= BlastRadius && dx + dz < BlastRadius * 2
                    && Mathf.Abs(cell.Vector3Position.y - node.Vector3Position.y) <= AoEPattern.SameLevelDiff;
            });
            return inShape && !LineOfSightGeometry.Instance.HasObstacle(center, victim.Position);
        }

        private static float DistanceToBoss(Vector3 position) => CombatAPI.GetDistanceInTiles(position, _boss);
        private static float DistanceToBoss(BaseUnitEntity unit) => CombatAPI.GetDistanceInTiles(unit, _boss);

        private static bool HasMark(BaseUnitEntity unit, string guid) => unit.Facts.List.Any(f => IsBlueprint(f, guid));

        private static bool IsBlueprint(EntityFact fact, string guid) => fact?.Blueprint?.AssetGuid?.ToString() == guid;
    }
}
