using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats.Base;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using Pathfinding;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 광신자의 궁극기(Unchained Punishment). 쓰는 순간 곁의 모두를 때리고 이동력이 의지 보너스만큼으로 바뀐다.
    /// 그 뒤로는 지나가는 칸마다 다시 때리며, 단일 근접 공격이 남은 중첩을 모두 써서 마무리한다.
    /// 아군도 맞으므로 효과가 남아 있는 동안의 이동은 모두 여기서 정한다(SituationAnalyzer 가 다른 이동을 막는다).
    /// </summary>
    public static class RampagePlanner
    {
        private const string HeroicAbility = "966fd5ecd9e7431095e94a4506aa73ed";
        private const string DesperateAbility = "81ab147960504518bc651860e3f731c5";
        private const string ActiveBuff = "4bf7221574a34794ba30f3e816b5ec1e";
        /// <summary>필사적 수단의 대가: 칸을 옮길 때마다 최대 HP 의 일부를 잃는다.</summary>
        private const string TollBuff = "83dce774b62343edb557eb7c34979815";
        private const float TollPercentPerCell = 5f;
        /// <summary>IV 강화: 직접 때리는 공격이 아군을 다치게 하지 않는다. 울림은 그대로 다치게 한다.</summary>
        private const string SparesAlliesFeature = "4f4c83d0fb1645969f31152985314680";

        public static bool IsRampage(AbilityData ability)
        {
            string guid = ability?.Blueprint?.AssetGuid?.ToString();
            return guid == HeroicAbility || guid == DesperateAbility;
        }

        public static bool IsActive(BaseUnitEntity unit) => CombatAPI.GetBuffRank(unit, ActiveBuff) > 0;

        /// <summary>AP 를 다 썼어도 때리며 걸을 이동력이 남아 있는가.</summary>
        public static bool CanKeepMoving(BaseUnitEntity unit)
            => IsActive(unit) && CombatAPI.CanMove(unit) && CombatAPI.GetCurrentMP(unit) >= 1f;

        /// <summary>지금 자리에서 쓰면, 적어도 중첩을 모두 실은 마무리 한 방만큼은 얻는가. 아군이 맞는 길은 세지 않는다.</summary>
        public static bool IsWorthStarting(AbilityData ability, Situation situation)
        {
            var unit = situation.Unit;
            int stacks = unit.Stats.GetAttributeOptional(StatType.WarhammerWillpower)?.WarhammerBonus ?? 0;
            if (stacks <= 0) return false;

            var field = new Field(ability, situation, paysToll: ability.Blueprint.IsDesperateMeasure);
            field.CountAt(unit.Position, out int hits, out int allyHits, out _);
            var start = new RampageRoute(hits, allyHits, stacks);
            if (!field.IsAcceptable(start) || field.IsForbidden(unit.Position)) return false;

            var cells = MovementAPI.FindAllReachableTilesWithThreatsSync(unit, stacks);
            bool canFinish = FindFinishers(situation, situation.CurrentAP).Count > 0;
            var best = field.FindBest(cells, start, canFinish);
            bool worthwhile = best.Value >= RampageRoute.FullFinisher(stacks);
            Log.Planning.Info($"[Rampage] {ability.Name}: hits={best.Route.Hits}, stacks={stacks}->{best.Route.Stacks}, value={best.Value:F1}, start={worthwhile}");
            return worthwhile;
        }

        /// <summary>효과가 남아 있는 동안의 다음 행동. 더 때릴 길이 있으면 이동, 없으면 마무리. 둘 다 아니면 null.</summary>
        public static PlannedAction Plan(Situation situation, float remainingAP, string roleName)
        {
            var unit = situation.Unit;
            int stacks = CombatAPI.GetBuffRank(unit, ActiveBuff);
            if (stacks <= 0) return null;

            var finishers = FindFinishers(situation, remainingAP);
            return PlanMove(situation, stacks, finishers.Count > 0, roleName) ?? PlanFinisher(situation, stacks, finishers, roleName);
        }

        private static PlannedAction PlanMove(Situation situation, int stacks, bool canFinish, string roleName)
        {
            var unit = situation.Unit;
            var ability = FindAbility(unit);
            bool blocked = TurnOrchestrator.Instance?.GetCurrentTurnState()?.MovementBlockedThisTurn == true;
            if (ability == null || blocked || !CanKeepMoving(unit)) return null;

            var cells = MovementAPI.GetTickMoveVariants(unit)
                ?? MovementAPI.FindAllReachableTilesWithThreatsSync(unit, CombatAPI.GetCurrentMP(unit));
            var field = new Field(ability, situation, paysToll: CombatAPI.HasBuff(unit, TollBuff));
            var best = field.FindBest(cells, new RampageRoute(0, 0, stacks), canFinish);
            if (best.Node == null) return null;

            Log.Planning.Info($"[{roleName}] Rampage: moving {best.Route.Cells} cells, hits={best.Route.Hits}, stacks={stacks}->{best.Route.Stacks}");
            return PlannedAction.StrikingMove(best.Node.Vector3Position, $"Rampage through {best.Route.Hits} hits");
        }

        private static PlannedAction PlanFinisher(Situation situation, int stacks, List<AbilityData> finishers, string roleName)
        {
            var reachable = situation.Enemies.FindAll(enemy => enemy != null && enemy.IsConscious
                && finishers.Exists(ability => CanFinish(ability, enemy)));
            if (reachable.Count == 0) return null;

            var unit = situation.Unit;
            var target = TargetScorer.SelectBestEnemy(reachable, situation, RoleDetector.GetEffectiveRole(unit)) ?? reachable[0];
            var attack = CollectionHelper.MaxByWhere(finishers, a => CanFinish(a, target),
                a => (float)CombatAPI.GetDamagePrediction(a, target).MaxDamage);

            Log.Planning.Info($"[{roleName}] Rampage: finishing {target.CharacterName} with {attack.Name} (stacks={stacks})");
            return PlannedAction.Attack(attack, target, $"Rampage finisher (stacks={stacks})", CombatAPI.GetEffectiveAPCost(attack));
        }

        private static bool CanFinish(AbilityData ability, BaseUnitEntity enemy)
            => CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(enemy), out _);

        /// <summary>중첩을 써서 강해지는 공격: 주 손 무기로 하는 단일 근접 공격.</summary>
        private static List<AbilityData> FindFinishers(Situation situation, float ap)
        {
            var weapon = situation.Unit.Body?.PrimaryHand?.MaybeWeapon;
            if (weapon == null) return new List<AbilityData>();
            return situation.AvailableAttacks.FindAll(a => a.SourceItem == weapon && a.IsMelee && a.IsSingleShot && !a.CountAsAoE
                && !CombatAPI.IsUltimateAbility(a) && CombatAPI.GetEffectiveAPCost(a) <= ap);
        }

        private static AbilityData FindAbility(BaseUnitEntity unit)
        {
            foreach (var fact in unit.Abilities.RawFacts)
                if (IsRampage(fact?.Data)) return fact.Data;
            return null;
        }

        /// <summary>걸을 수 있는 칸마다 누가 맞는지 세어 가장 값진 길을 고른다. 길은 게임이 실제로 걷는 길 그대로다.</summary>
        private sealed class Field
        {
            private readonly Situation _situation;
            private readonly BaseUnitEntity _unit;
            private readonly AreaImpact.EchoingStrike _strike;
            private readonly List<BaseUnitEntity> _targets;
            /// <summary>때리면 지켜야 할 인물이 다치는 유닛. 길 전체의 피해를 미리 잴 수 없으므로 닿는 칸은 밟지 않는다.</summary>
            private readonly List<BaseUnitEntity> _untouchables;
            private readonly bool _paysToll;
            private readonly Dictionary<GraphNode, RampageRoute?> _routes = new Dictionary<GraphNode, RampageRoute?>();

            public Field(AbilityData ability, Situation situation, bool paysToll)
            {
                _situation = situation;
                _unit = situation.Unit;
                _paysToll = paysToll;
                _strike = new AreaImpact.EchoingStrike(ability, _unit, HasSparingUpgrade(_unit));
                _targets = situation.Enemies.FindAll(e => e != null && e.IsConscious && !CombatAPI.IsTargetImmuneToDamage(e, _unit));
                _untouchables = LifeLink.GetUntouchables(_unit);
            }

            public void CountAt(UnityEngine.Vector3 position, out int hits, out int allyHits, out bool nextToEnemy)
            {
                _strike.Count(position, _targets, _situation.Allies, out hits, out allyHits);
                nextToEnemy = _situation.Enemies.Exists(e => e != null && e.IsConscious && _strike.IsStruckFrom(position, e));
            }

            public bool IsForbidden(UnityEngine.Vector3 position)
                => _strike.Touches(position, _untouchables, _targets, _situation.Allies);

            public bool IsAcceptable(RampageRoute route)
            {
                if (route.AllyHits > AIConfig.GetAoEConfig().MaxPlayerAlliesHit) return false;
                return !_paysToll || route.Cells == 0
                    || _situation.HPPercent - route.Cells * TollPercentPerCell >= SC.SelfDamageDefaultHPThreshold;
            }

            /// <summary>제자리에 있는 것보다 나은 칸이 없으면 Node 가 null 이다.</summary>
            public (CustomGridNodeBase Node, RampageRoute Route, float Value) FindBest(
                Dictionary<GraphNode, WarhammerPathAiCell> cells, RampageRoute start, bool canFinish)
            {
                _routes.Clear();
                var origin = _unit.CurrentUnwalkableNode;
                if (origin != null) _routes[origin] = start;

                CustomGridNodeBase bestNode = null;
                var best = start;
                float bestValue = start.Value(canFinish && HasTargetBeside(_unit.Position));
                foreach (var cell in cells)
                {
                    if (!cell.Value.IsCanStand || cell.Key == origin || !(cell.Key is CustomGridNodeBase node)) continue;
                    var route = Walk(node, cells);
                    if (route == null || !IsAcceptable(route.Value)) continue;

                    float value = route.Value.Value(canFinish && HasTargetBeside(node.Vector3Position));
                    if (value < bestValue || (value == bestValue && (bestNode == null || route.Value.Cells >= best.Cells))) continue;
                    bestNode = node;
                    best = route.Value;
                    bestValue = value;
                }
                return (bestNode, best, bestValue);
            }

            private bool HasTargetBeside(UnityEngine.Vector3 position) => _targets.Exists(e => _strike.IsStruckFrom(position, e));

            /// <summary>출발점에서 이 칸까지 걸어온 결과. 위험 구역을 지나거나 이어지지 않는 길이면 null.</summary>
            private RampageRoute? Walk(GraphNode node, Dictionary<GraphNode, WarhammerPathAiCell> cells)
            {
                if (_routes.TryGetValue(node, out var known)) return known;
                _routes[node] = null;
                if (!cells.TryGetValue(node, out var cell) || cell.ParentNode == null || !(node is CustomGridNodeBase grid)) return null;

                var before = Walk(cell.ParentNode, cells);
                if (before == null || CombatAPI.EntersHazard(grid.Vector3Position, _unit) || IsForbidden(grid.Vector3Position)) return null;

                CountAt(grid.Vector3Position, out int hits, out int allyHits, out bool nextToEnemy);
                var route = before.Value.Step(hits, allyHits, nextToEnemy);
                _routes[node] = route;
                return route;
            }

            private static bool HasSparingUpgrade(BaseUnitEntity unit)
            {
                foreach (var fact in unit.Facts.List)
                    if (fact?.Blueprint?.AssetGuid == SparesAlliesFeature) return true;
                return false;
            }
        }
    }
}
