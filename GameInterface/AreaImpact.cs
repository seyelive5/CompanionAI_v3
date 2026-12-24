using System;
using System.Collections.Generic;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats.Base;
using Kingmaker.Pathfinding;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.Utility;
using Pathfinding;
using UnityEngine;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>도약·돌진이 시전자를 옮기면서 누구를 맞히는가.</summary>
    public enum LandingHit
    {
        /// <summary>이동만 한다.</summary>
        None,
        /// <summary>착지한 자리의 인접 칸.</summary>
        Around,
        /// <summary>지나간 길 위.</summary>
        Line
    }

    /// <summary>
    /// 시전자를 중심으로 퍼지는 공격(제자리 광역, 도약 착지, 울림)이 누구에게 닿는지 센다.
    /// 이런 공격은 게임의 패턴 계산에 나오지 않거나 일부만 나오므로 능력 종류별 게임 규칙을 그대로 따른다.
    /// </summary>
    public static class AreaImpact
    {
        private const int Adjacent = 1;

        /// <summary>casterPosition 에서 제자리 광역을 썼을 때 실제로 효과를 받는 적과 다치는 아군 수.</summary>
        public static void CountSelfCast(
            AbilityData ability, BaseUnitEntity caster, Vector3 casterPosition,
            List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies,
            out int enemyHits, out int allyHits)
        {
            enemyHits = 0;
            allyHits = 0;
            try
            {
                var facts = AbilityFacts.Of(ability);
                var reaches = BuildReach(ability, facts, caster, casterPosition, enemies, allies);
                enemyHits = Count(enemies, e => reaches(e) && IsAffected(ability, facts, caster, casterPosition, e));
                bool hurtsAllies = facts.Has(AbilityFact.AllyDamage);
                allyHits = Count(allies, a => a != caster
                    && ((hurtsAllies && reaches(a)) || AugmentSpill.ReachesAroundCaster(ability, caster, casterPosition, a)));
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[AreaImpact] CountSelfCast failed for {ability?.Name}");
            }
        }

        /// <summary>origin 에서 landing 으로 옮겨 갈 때 맞는 적과 다치는 아군 수.</summary>
        public static void CountLanding(
            AbilityData ability, BaseUnitEntity caster, Vector3 origin, Vector3 landing,
            List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies,
            out int enemyHits, out int allyHits)
        {
            enemyHits = 0;
            allyHits = 0;
            if (GetLandingHit(ability) == LandingHit.None) return;

            enemyHits = Count(enemies, e => LandingReaches(ability, caster, origin, landing, e) && !CombatAPI.IsWastedOn(ability, e, caster));
            bool hurtsAllies = AbilityFacts.Of(ability).Has(AbilityFact.AllyDamage);
            allyHits = Count(allies, a => a != caster
                && ((hurtsAllies && LandingReaches(ability, caster, origin, landing, a)) || AugmentSpill.ReachesAroundCaster(ability, caster, landing, a)));
        }

        /// <summary>origin 에서 landing 으로 옮겨 가는 공격이 이 유닛에게 닿는가. 효과가 있는지는 따지지 않는다.</summary>
        public static bool LandingReaches(AbilityData ability, BaseUnitEntity caster, Vector3 origin, Vector3 landing, BaseUnitEntity unit)
        {
            switch (GetLandingHit(ability))
            {
                case LandingHit.None: return false;
                case LandingHit.Around: return DistanceFrom(landing, caster, unit) <= Adjacent;
                default: return IsOnPath(origin, landing, caster, unit);
            }
        }

        /// <summary>제자리 광역이 이 유닛에게 닿는가. 효과가 있는지는 따지지 않는다. fighters 는 울림을 옮길 수 있는, 싸우는 모든 유닛이다.</summary>
        public static bool SelfCastReaches(
            AbilityData ability, BaseUnitEntity caster, Vector3 casterPosition, BaseUnitEntity unit, List<BaseUnitEntity> fighters)
            => BuildReach(ability, AbilityFacts.Of(ability), caster, casterPosition, fighters, null)(unit);

        /// <summary>struck 을 때렸을 때 퍼지는 울림이 이 유닛에게 닿는가.</summary>
        public static bool EchoReaches(
            AbilityData ability, BaseUnitEntity caster, Vector3 casterPosition, BaseUnitEntity struck, BaseUnitEntity unit)
        {
            if (CountAlliesInEchoLine(ability, caster, casterPosition, struck, new List<BaseUnitEntity>(1) { unit }) > 0) return true;
            if (!AbilityFacts.Of(ability).Has(AbilityFact.EchoAround)) return false;
            var rule = RuleCalculatePatternContour.Calculate(caster, ability);
            return IsInContour(CellsOf(struck), CellsOf(unit), rule.Range, rule.IncludeDiagonal);
        }

        /// <summary>곁의 모두를 때리고, 맞은 유닛마다 그 둘레로 울림이 퍼지는 공격. 울림은 맞은 유닛 말고도 아군과 적을 가리지 않는다.</summary>
        public sealed class EchoingStrike
        {
            private readonly BaseUnitEntity _caster;
            private readonly bool _sparesAllies;
            private readonly int _echoRange;
            private readonly bool _echoesDiagonally;

            /// <param name="sparesAllies">직접 때리는 공격이 아군을 비껴가는가.</param>
            public EchoingStrike(AbilityData ability, BaseUnitEntity caster, bool sparesAllies)
            {
                var rule = RuleCalculatePatternContour.Calculate(caster, ability);
                _caster = caster;
                _sparesAllies = sparesAllies;
                _echoRange = rule.Range;
                _echoesDiagonally = rule.IncludeDiagonal;
            }

            public bool IsStruckFrom(Vector3 position, BaseUnitEntity unit) => DistanceFrom(position, _caster, unit) <= Adjacent;

            public void Count(
                Vector3 position, List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies, out int enemyHits, out int allyHits)
            {
                var isHit = BuildHit(position, enemies, allies);
                enemyHits = AreaImpact.Count(enemies, isHit);
                allyHits = AreaImpact.Count(allies, a => IsAlly(a) && isHit(a));
            }

            /// <summary>적도 아군도 아닌 유닛까지, units 가운데 누구라도 직접 맞거나 울림에 닿는가.</summary>
            public bool Touches(Vector3 position, List<BaseUnitEntity> units, List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies)
            {
                if (units.Count == 0) return false;
                var isHit = BuildHit(position, enemies, allies);
                return units.Exists(u => IsStruckFrom(position, u) || isHit(u));
            }

            private Func<BaseUnitEntity, bool> BuildHit(Vector3 position, List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies)
            {
                var struck = new List<BaseUnitEntity>(enemies.FindAll(e => IsStruckFrom(position, e)));
                if (!_sparesAllies) struck.AddRange(allies.FindAll(a => IsAlly(a) && IsStruckFrom(position, a)));

                var sources = struck.ConvertAll(CellsOf);
                return unit =>
                {
                    if (struck.Contains(unit)) return true;
                    var cells = CellsOf(unit);
                    return sources.Exists(source => IsInContour(source, cells, _echoRange, _echoesDiagonally));
                };
            }

            private bool IsAlly(BaseUnitEntity unit) => unit != null && unit != _caster && unit.IsConscious;
        }

        /// <summary>source 가 position 에 서 있을 때 그 몸에서 사방(대각선 포함) range 칸 안에 unit 이 있는가.</summary>
        public static bool IsWithinSquare(BaseUnitEntity source, Vector3 position, BaseUnitEntity unit, int range)
            => IsInContour(new List<CustomGridNodeBase>(source.GetOccupiedNodes(position)), CellsOf(unit), range, diagonal: true);

        private static List<CustomGridNodeBase> CellsOf(BaseUnitEntity unit) => new List<CustomGridNodeBase>(unit.GetOccupiedNodes());

        public static LandingHit GetLandingHit(AbilityData ability)
        {
            var facts = AbilityFacts.Of(ability);
            if (!facts.HasAny(AbilityFact.EnemyDamage | AbilityFact.EnemyDot | AbilityFact.EnemyHardCC)) return LandingHit.None;
            var movement = ability.Blueprint.GetComponent<AbilityCustomDirectMovement>();
            return movement != null && movement.DamageAllUnitsInLine ? LandingHit.Line : LandingHit.Around;
        }

        /// <summary>
        /// 계획된 공격이 이제 아무도 맞히지 못하는가. 앞선 행동으로 주변 적이 죽거나 밀려났을 때를 잡는다.
        /// 판정 대상이 아닌 행동이면 false.
        /// </summary>
        public static bool HitsNobody(PlannedAction action, List<BaseUnitEntity> enemies)
        {
            if (action?.Ability == null || action.Type != ActionType.Attack || action.Target == null) return false;
            var caster = action.Ability.Caster as BaseUnitEntity;
            if (caster == null || enemies == null || action.IsFamiliarTarget) return false;

            int hits;
            if (action.Target.Entity == caster)
                CountSelfCast(action.Ability, caster, caster.Position, enemies, null, out hits, out _);
            else if (action.Target.Entity == null && AbilityDatabase.IsGapCloser(action.Ability)
                     && GetLandingHit(action.Ability) == LandingHit.Around)
                CountLanding(action.Ability, caster, caster.Position, action.Target.Point, enemies, null, out hits, out _);
            else
                return false;
            return hits == 0;
        }

        /// <summary>대상 너머로 뻗는 울림이 다치게 하는 아군 수 (힘 보너스 칸만큼 시전자 반대쪽으로 간다).</summary>
        public static int CountAlliesInEchoLine(
            AbilityData ability, BaseUnitEntity caster, Vector3 casterPosition,
            BaseUnitEntity target, List<BaseUnitEntity> allies)
        {
            if (!AbilityFacts.Of(ability).Has(AbilityFact.EchoLine)) return 0;

            Vector3 away = target.Position - casterPosition;
            away.y = 0f;
            if (away.sqrMagnitude < 0.01f) return 0;
            int length = caster.Stats.GetAttributeOptional(StatType.WarhammerStrength)?.WarhammerBonus ?? 0;
            Vector3 end = target.Position + away.normalized * (length * CombatAPI.GridCellSize);
            return Count(allies, a => a != caster && a != target && IsOnPath(target.Position, end, null, a));
        }

        private static Func<BaseUnitEntity, bool> BuildReach(
            AbilityData ability, AbilityFacts facts, BaseUnitEntity caster, Vector3 casterPosition,
            List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies)
        {
            if (ability.Blueprint.GetComponent<AbilityCustomBladeDance>() != null)
                return u => DistanceFrom(casterPosition, caster, u) <= Adjacent;

            if (facts.Has(AbilityFact.EchoAround))
            {
                // 전투 중인 모두에게 '맞으면 다시 울린다' 를 걸고 시작하는 능력만 연쇄한다.
                var reached = CollectEcho(ability, caster, casterPosition, enemies, allies, facts.Has(AbilityFact.Everywhere));
                return reached.Contains;
            }

            var pattern = CombatAPI.GetAffectedNodes(ability, casterPosition, casterPosition);
            if (!pattern.IsEmpty)
                return u =>
                {
                    foreach (var node in u.GetOccupiedNodes())
                        if (pattern.Contains(node)) return true;
                    return false;
                };

            float radius = Mathf.Max(Adjacent, CombatAPI.GetAoERadius(ability));
            return u => DistanceFrom(casterPosition, caster, u) <= radius;
        }

        private static HashSet<BaseUnitEntity> CollectEcho(
            AbilityData ability, BaseUnitEntity caster, Vector3 casterPosition,
            List<BaseUnitEntity> enemies, List<BaseUnitEntity> allies, bool chains)
        {
            var rule = RuleCalculatePatternContour.Calculate(caster, ability);
            var waiting = new List<BaseUnitEntity>();
            foreach (var group in new[] { enemies, allies })
            {
                if (group == null) continue;
                foreach (var unit in group)
                    if (unit != null && unit != caster && unit.IsConscious) waiting.Add(unit);
            }

            var reached = new HashSet<BaseUnitEntity>();
            var sources = new Queue<List<CustomGridNodeBase>>();
            sources.Enqueue(new List<CustomGridNodeBase>(caster.GetOccupiedNodes(casterPosition)));
            while (sources.Count > 0)
            {
                var source = sources.Dequeue();
                for (int i = waiting.Count - 1; i >= 0; i--)
                {
                    var cells = CellsOf(waiting[i]);
                    if (!IsInContour(source, cells, rule.Range, rule.IncludeDiagonal)) continue;
                    reached.Add(waiting[i]);
                    waiting.RemoveAt(i);
                    if (chains) sources.Enqueue(cells);
                }
            }
            return reached;
        }

        private static bool IsInContour(List<CustomGridNodeBase> source, List<CustomGridNodeBase> cells, int range, bool diagonal)
        {
            foreach (var from in source)
            {
                foreach (var to in cells)
                {
                    int dx = Math.Abs(from.XCoordinateInGrid - to.XCoordinateInGrid);
                    int dz = Math.Abs(from.ZCoordinateInGrid - to.ZCoordinateInGrid);
                    if ((diagonal ? Math.Max(dx, dz) : dx + dz) <= range) return true;
                }
            }
            return false;
        }

        private static bool IsAffected(
            AbilityData ability, AbilityFacts facts, BaseUnitEntity caster, Vector3 casterPosition, BaseUnitEntity enemy)
        {
            if (CombatAPI.IsWastedOn(ability, enemy, caster)) return false;
            if (AbilityDatabase.RequiresDot(ability) && !SpecialAbilityHandler.HasDoT(enemy)) return false;
            // 끌어당기는 능력은 이미 붙어 있는 적에게는 할 일이 없다.
            return !facts.Has(AbilityFact.EnemyPull) || DistanceFrom(casterPosition, caster, enemy) > Adjacent;
        }

        private static int DistanceFrom(Vector3 position, BaseUnitEntity caster, BaseUnitEntity unit)
            => WarhammerGeometryUtils.DistanceToInCells(position, caster.SizeRect, unit.Position, unit.SizeRect);

        private static bool IsOnPath(Vector3 from, Vector3 to, BaseUnitEntity mover, BaseUnitEntity unit)
        {
            var size = mover?.SizeRect ?? new IntRect(0, 0, 0, 0);
            int steps = Mathf.CeilToInt(CombatAPI.MetersToTiles(Vector3.Distance(from, to)) * 2f);
            for (int i = 1; i <= steps; i++)
            {
                var point = Vector3.Lerp(from, to, (float)i / steps);
                if (WarhammerGeometryUtils.DistanceToInCells(point, size, unit.Position, unit.SizeRect) == 0) return true;
            }
            return false;
        }

        private static int Count(List<BaseUnitEntity> units, Func<BaseUnitEntity, bool> matches)
        {
            if (units == null) return 0;
            int count = 0;
            foreach (var unit in units)
                if (unit != null && unit.IsConscious && matches(unit)) count++;
            return count;
        }
    }
}
