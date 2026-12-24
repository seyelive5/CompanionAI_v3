using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 시전자를 적에게 옮기는 능력(돌격, 도약, 순간이동)의 사용 계획.
    /// 적을 고르는 능력은 적을, 빈 칸을 고르는 능력은 착지할 칸을 정한다. 어느 쪽인지는 블루프린트가 말해 준다.
    /// 도달 가능 여부는 게임의 대상 검사(경로·점유·시야 포함)를 그대로 쓴다.
    /// </summary>
    public static class GapCloserPlanner
    {
        /// <summary>같은 수의 적을 맞힐 때 우선 대상을 포함하는 쪽을 고르게 하는 가산점.</summary>
        private const float PreferredTargetBonus = 0.5f;
        /// <summary>착지 후 제자리 광역을 쓸 유닛이 아군 옆에 내릴 때의 감점 (아군이 끼면 광역을 못 쓴다).</summary>
        private const float CrowdedLandingPenalty = 0.4f;
        private const float DistanceTieBreak = 0.001f;

        private sealed class Option
        {
            public AbilityData Ability;
            public BaseUnitEntity Target;
            public Vector3 Landing;
            public bool HitsLine;
            public float Score;
            public float Cost;
        }

        /// <summary>
        /// 지금 자리(또는 plannedPosition)에서 쓸 수 있는 가장 좋은 돌진·도약. 닿지 않으면 걸어가서 뛰는 조합까지 본다.
        /// 걸어가야 하면 approach 에 먼저 실행할 이동이 담긴다.
        /// </summary>
        public static PlannedAction Plan(
            Situation situation, BaseUnitEntity preferredTarget, ref float remainingAP, ref float remainingMP,
            string roleName, out PlannedAction approach, Vector3? plannedPosition = null)
        {
            approach = null;
            var usable = CollectUsable(situation, remainingAP, _ => true);
            if (usable.Count == 0) return null;

            var targets = CollectTargets(situation, preferredTarget);
            if (targets.Count == 0) return null;
            var preferred = targets[0];

            var best = FindBest(situation, usable, targets, preferred, plannedPosition, remainingAP);
            if (best != null) return Commit(best, situation, ref remainingAP, ref remainingMP, roleName);

            if (plannedPosition.HasValue || !situation.CanMove || remainingMP <= 0f)
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] GapCloser: nothing reachable ({usable.Count} abilities, {targets.Count} targets)");
                return null;
            }

            foreach (var ability in usable)
            {
                if (!PicksCell(ability)) continue;
                foreach (var target in targets)
                {
                    var walk = FindApproach(situation, ability, target, remainingMP);
                    if (!walk.HasValue) continue;
                    best = FindBest(situation, new List<AbilityData> { ability }, targets, target, walk, remainingAP);
                    if (best == null) continue;

                    approach = PlannedAction.Move(walk.Value, $"Approach for {ability.Name}");
                    remainingMP = Mathf.Max(0f, remainingMP
                        - CombatAPI.GetDistanceInTiles(situation.Unit.Position, walk.Value));
                    return Commit(best, situation, ref remainingAP, ref remainingMP, roleName);
                }
            }
            if (Main.IsDebugEnabled) Log.Planning.Debug($"[{roleName}] GapCloser: nothing reachable even after walking");
            return null;
        }

        /// <summary>걸어가서 뛰는 조합을 받을 수 없는 호출자용.</summary>
        public static PlannedAction PlanDirect(
            Situation situation, BaseUnitEntity preferredTarget, ref float remainingAP, ref float remainingMP, string roleName)
        {
            float ap = remainingAP, mp = remainingMP;
            var action = Plan(situation, preferredTarget, ref ap, ref mp, roleName, out var approach);
            if (action == null || approach != null) return null;
            remainingAP = ap;
            remainingMP = mp;
            return action;
        }

        /// <summary>
        /// AP 를 쓰지 않고 착지하면서 주변을 때리는 도약 (블레이드댄서의 죽음 강림).
        /// 공짜 피해라 접근할 필요가 없어도 맞힐 적이 있으면 쓴다. 처치하면 충전이 돌아오므로
        /// 한 계획에 한 번만 넣고 다음 계획에서 다시 판단한다.
        /// </summary>
        public static PlannedAction PlanFreeStrike(Situation situation, Vector3? plannedPosition, string roleName)
        {
            if (situation.PrefersRanged) return null;
            var usable = CollectUsable(situation, 0f,
                a => PicksCell(a) && AreaImpact.GetLandingHit(a) == LandingHit.Around);
            if (usable.Count == 0) return null;

            var targets = CollectTargets(situation, situation.BestTarget);
            if (targets.Count == 0) return null;
            var best = FindBest(situation, usable, targets, targets[0], plannedPosition, 0f);
            if (best == null) return null;

            float ap = 0f, mp = 0f;
            return Commit(best, situation, ref ap, ref mp, roleName);
        }

        private static PlannedAction Commit(
            Option option, Situation situation, ref float remainingAP, ref float remainingMP, string roleName)
        {
            remainingAP -= option.Cost;
            if (CombatAPI.AbilityClearsMPAfterUse(option.Ability, situation.Unit)) remainingMP = 0f;

            if (option.Target != null)
            {
                Log.Planning.Info($"[{roleName}] GapCloser: {option.Ability.Name} -> {option.Target.CharacterName} (AP:{option.Cost:F1})");
                return PlannedAction.Attack(option.Ability, option.Target, $"Gap closer on {option.Target.CharacterName}", option.Cost);
            }
            Log.Planning.Info($"[{roleName}] GapCloser: {option.Ability.Name} -> cell ({option.Landing.x:F1},{option.Landing.z:F1}) " +
                $"score={option.Score:F2} (AP:{option.Cost:F1})");
            return PlannedAction.PositionalAttack(option.Ability, option.Landing,
                $"Land next to enemies with {option.Ability.Name}", option.Cost, requiresEnemyOccupancy: option.HitsLine);
        }

        private static List<AbilityData> CollectUsable(Situation situation, float remainingAP, Func<AbilityData, bool> filter)
        {
            var usable = new List<AbilityData>();
            foreach (var ability in situation.AvailableAttacks)
            {
                if (!AbilityDatabase.IsGapCloser(ability) || ability.IsRestricted) continue;
                if (BlueprintCache.IsMultiTarget(ability) || FamiliarAbilities.NeedsTwoTargets(ability)) continue;
                if (CombatAPI.GetEffectiveAPCost(ability) <= remainingAP && filter(ability)) usable.Add(ability);
            }
            return usable;
        }

        private static List<BaseUnitEntity> CollectTargets(Situation situation, BaseUnitEntity preferredTarget)
        {
            var targets = new List<BaseUnitEntity>();
            AddTarget(targets, preferredTarget, situation);
            foreach (var enemy in situation.Enemies)
                if (enemy != preferredTarget) AddTarget(targets, enemy, situation);
            return targets;
        }

        private static void AddTarget(List<BaseUnitEntity> targets, BaseUnitEntity enemy, Situation situation)
        {
            if (enemy != null && enemy.IsConscious && !CombatAPI.IsTargetImmuneToDamage(enemy, situation.Unit))
                targets.Add(enemy);
        }

        /// <summary>적을 직접 고를 수 없고 빈 칸을 고르는 능력.</summary>
        private static bool PicksCell(AbilityData ability)
            => ability.Blueprint.CanTargetPoint && !ability.Blueprint.CanTargetEnemies;

        private static Option FindBest(
            Situation situation, List<AbilityData> abilities, List<BaseUnitEntity> targets,
            BaseUnitEntity preferred, Vector3? plannedPosition, float remainingAP)
        {
            Option best = null;
            var originNode = (plannedPosition ?? situation.Unit.Position).GetNearestNodeXZ() as CustomGridNodeBase;
            if (originNode == null) return null;

            foreach (var ability in abilities)
            {
                var option = ability.Blueprint.CanTargetEnemies
                    ? FindUnitTarget(ability, targets, preferred, originNode) : null;
                if (option == null && ability.Blueprint.CanTargetPoint)
                    option = FindLanding(situation, ability, targets, preferred, originNode, remainingAP);
                if (option == null) continue;

                option.Cost = CombatAPI.GetEffectiveAPCost(ability);
                if (best == null || option.Score > best.Score
                    || (option.Score == best.Score && option.Cost < best.Cost)) best = option;
            }
            return best;
        }

        private static Option FindUnitTarget(
            AbilityData ability, List<BaseUnitEntity> targets, BaseUnitEntity preferred, CustomGridNodeBase originNode)
        {
            foreach (var target in targets)
            {
                if (!CombatAPI.CanTargetFromPosition(ability, originNode, target, out _)) continue;
                return new Option { Ability = ability, Target = target, Score = 1f + (target == preferred ? PreferredTargetBonus : 0f) };
            }
            return null;
        }

        private static Option FindLanding(
            Situation situation, AbilityData ability, List<BaseUnitEntity> targets,
            BaseUnitEntity preferred, CustomGridNodeBase originNode, float remainingAP)
        {
            var hit = AreaImpact.GetLandingHit(ability);
            var options = CollectLandings(situation, ability, hit, targets, preferred, originNode);
            options.Sort((a, b) => b.Score.CompareTo(a.Score));

            float apAfter = remainingAP - CombatAPI.GetEffectiveAPCost(ability);
            foreach (var option in options)
            {
                if (!CombatAPI.CanTargetPointFromPosition(ability, originNode, option.Landing, out _)) continue;
                // 때리지 않는 이동은 내린 자리에서 이어서 공격할 수 있을 때만 값어치가 있다.
                if (hit == LandingHit.None && !CanAttackFrom(situation, option.Landing, targets, apAfter)) continue;
                return option;
            }
            return null;
        }

        private static List<Option> CollectLandings(
            Situation situation, AbilityData ability, LandingHit hit, List<BaseUnitEntity> targets,
            BaseUnitEntity preferred, CustomGridNodeBase originNode)
        {
            var unit = situation.Unit;
            var origin = originNode.Vector3Position;
            int range = CombatAPI.GetAbilityRangeInTiles(ability);
            int reach = hit == LandingHit.None ? Mathf.Max(1, GetMeleeReach(unit)) : 1;
            int maxAllies = AIConfig.GetAoEConfig().MaxPlayerAlliesHit;
            var selfAoE = FindCrowdSensitiveAoE(situation);

            var options = new List<Option>();
            var seen = new HashSet<CustomGridNodeBase> { originNode };
            foreach (var enemy in targets)
            {
                var enemyNode = enemy.CurrentUnwalkableNode;
                if (enemyNode == null || CombatAPI.GetDistanceInTiles(origin, enemy) > range + reach) continue;

                foreach (var node in GridAreaHelper.GetNodesSpiralAround(enemyNode, enemy.SizeRect, reach))
                {
                    if (node == null || !seen.Add(node) || !IsLandable(situation, node)) continue;
                    var landing = node.Vector3Position;
                    int distance = WarhammerGeometryUtils.DistanceToInCells(origin, unit.SizeRect, landing, unit.SizeRect);
                    if (distance > range) continue;

                    AreaImpact.CountLanding(ability, unit, origin, landing, situation.Enemies, situation.Allies,
                        out int enemyHits, out int allyHits);
                    if (allyHits > maxAllies || (hit != LandingHit.None && enemyHits == 0)) continue;

                    float score = enemyHits - distance * DistanceTieBreak;
                    if (CombatAPI.GetDistanceInTiles(landing, preferred) <= reach) score += PreferredTargetBonus;
                    if (selfAoE != null)
                    {
                        AreaImpact.CountSelfCast(selfAoE, unit, landing, situation.Enemies, situation.Allies, out _, out int crowded);
                        score -= crowded * CrowdedLandingPenalty;
                    }
                    options.Add(new Option { Ability = ability, Landing = landing, HitsLine = hit == LandingHit.Line, Score = score });
                }
            }
            return options;
        }

        private static bool IsLandable(Situation situation, CustomGridNodeBase node)
        {
            if (!node.Walkable || !BattlefieldGrid.Instance.ValidateNode(situation.Unit, node)) return false;
            if (node.TryGetUnit(out var occupant) && occupant != null && occupant.IsConscious && occupant != situation.Unit) return false;
            return !CombatAPI.EntersHazard(node.Vector3Position, situation.Unit);
        }

        private static bool CanAttackFrom(Situation situation, Vector3 position, List<BaseUnitEntity> targets, float remainingAP)
        {
            var node = position.GetNearestNodeXZ() as CustomGridNodeBase;
            foreach (var attack in situation.AvailableAttacks)
            {
                if (AbilityDatabase.IsGapCloser(attack) || CombatAPI.GetEffectiveAPCost(attack) > remainingAP) continue;
                if (CombatAPI.IsSelfTargetedAoEAttack(attack)) continue;
                foreach (var target in targets)
                    if (CombatAPI.CanTargetFromPosition(attack, node, target, out _)) return true;
            }
            return false;
        }

        private static AbilityData FindCrowdSensitiveAoE(Situation situation)
        {
            foreach (var attack in situation.AvailableAttacks)
                if (CombatAPI.IsSelfTargetedAoEAttack(attack) && AbilityFacts.Of(attack).Has(AbilityFact.AllyDamage)) return attack;
            return null;
        }

        private static Vector3? FindApproach(Situation situation, AbilityData ability, BaseUnitEntity target, float remainingMP)
        {
            int range = CombatAPI.GetAbilityRangeInTiles(ability);
            float distance = CombatCache.GetDistanceInTiles(situation.Unit, target);
            // 거리 제한이 없는 능력은 걸어가도 달라지지 않는다 (구역 안에서만 쓰는 이동 등). 닿는 거리인데 시야나 착지할 칸이 막힌 것은 걸어가면 풀릴 수 있다.
            if (range >= CombatAPI.UnlimitedTiles || distance > range + remainingMP + 1) return null;

            var role = situation.CharacterSettings?.Role ?? AIRole.Auto;
            var walk = MovementAPI.FindMeleeAttackPositionSync(
                situation.Unit, target, range + 1, remainingMP, role, null, situation.Enemies);
            if (walk?.Node == null) return null;
            return CombatAPI.GetDistanceInTiles(situation.Unit.Position, walk.Position) <= remainingMP ? walk.Position : (Vector3?)null;
        }

        /// <summary>주 무기의 근접 사거리(칸). 근접 무기가 아니면 인접 칸.</summary>
        public static int GetMeleeReach(BaseUnitEntity unit)
        {
            var weapon = unit.Body?.PrimaryHand?.MaybeWeapon;
            return weapon != null && weapon.Blueprint.IsMelee ? Mathf.Max(1, weapon.AttackRange) : 1;
        }
    }
}
