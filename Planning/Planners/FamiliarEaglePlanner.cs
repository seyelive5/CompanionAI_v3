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

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 사이버 독수리. 공격 명령은 모두 빈 칸을 골라야 하고, 하늘에 떠 있을 때는 '활공' 판이 대신 나온다.
    /// 공격은 시야 방해를 풀기 때문에 시야 방해는 공격 뒤에 건다.
    /// </summary>
    public static class FamiliarEaglePlanner
    {
        private const string SoaringBuff = "43252a1a60f5428bbd32b3bf77f9d6fb";
        private const string ObstructedBuff = "1e22c265a12744cc95a03d26b6c3cef9";
        /// <summary>활공 엄호를 하는 독수리에게 걸린다. 시야 방해를 시키면 사라지고 아군의 엄호도 풀린다.</summary>
        private const string ScreeningBuff = "90f1c90ae52342fda66f67d43e988286";
        private const string ScreenedBuff = "302c9af3e79e42d89a94790fc0ae19c7";

        private const float MinHPToObstruct = 50f;
        /// <summary>대상 뒤쪽으로 빗나간 사격이 닿을 만한 거리와 방향 폭.</summary>
        private const float ConeTiles = 8f;
        private const float ConeDot = 0.7f;
        /// <summary>적이 지점에서 이만큼 떨어져 있어도 돌진 경로 후보를 만들 수 있게 두는 여유.</summary>
        private const int RushSearchMargin = 5;
        private const int RushSearchLimit = 60;

        private struct Strike
        {
            public AbilityData Ability;
            public Vector3 From;
            public Vector3 To;
            public bool IsRush;
            public int Hits;
            public float Value;
        }

        public static void Plan(FamiliarPlanContext ctx, bool protectFirst)
        {
            bool obstructing = CollectionHelper.Any(ctx.Situation.Enemies, e => e != null && e.IsConscious && CombatAPI.HasBuff(e, ObstructedBuff));
            ctx.PetGuarding = obstructing;
            if (protectFirst) TryScreen(ctx, 0f);
            if (ctx.PetGuarding && !obstructing) return;

            var strike = PickStrike(ctx);
            bool attacked = strike.HasValue && strike.Value.Hits >= 2;
            if (attacked) AddStrike(ctx, strike.Value);
            if (attacked && IsSoaring(ctx))
            {
                // 공격하면 내려앉아 명령이 보통 판으로 바뀐다. 그다음 명령은 바뀐 목록으로 다시 계획한다.
                ctx.ReplanAfter = true;
                return;
            }
            if (obstructing && !attacked) return;

            bool screening = FamiliarPlanner.IsGuardingEndangeredAlly(ctx, ScreeningBuff, ScreenedBuff);
            bool obstructed = !screening && TryObstruct(ctx, attacked ? ctx.AttackReserve : 0f);
            if (attacked || obstructed) return;

            if (strike.HasValue) AddStrike(ctx, strike.Value);
            else if (!ctx.Situation.HasHittableEnemies) TryMoveForRush(ctx);
        }

        public static void PlanLeftover(FamiliarPlanContext ctx) => TryScreen(ctx, 0f);

        private static bool IsSoaring(FamiliarPlanContext ctx) => CombatAPI.HasBuff(ctx.Master, SoaringBuff);

        #region 공격

        private static Strike? PickStrike(FamiliarPlanContext ctx)
        {
            var dive = FindBlindingStrike(ctx);
            var rush = FindRush(ctx, out _);
            if (dive.HasValue && rush.HasValue) return dive.Value.Value >= rush.Value.Value ? dive : rush;
            return dive ?? rush;
        }

        /// <summary>내려앉는 빈 칸 둘레의 적을 모두 때리고 눈을 멀게 한다. 원거리 적일수록 실명이 아프다.</summary>
        private static Strike? FindBlindingStrike(FamiliarPlanContext ctx)
        {
            var ability = ctx.Find(FamiliarCommand.BlindingStrike);
            if (ability == null) return null;

            float damage = IsSoaring(ctx) ? 3f : 1f;
            var candidates = new List<Strike>();
            var seen = new HashSet<CustomGridNodeBase>();
            foreach (var enemy in ctx.Situation.Enemies)
            {
                if (enemy == null || !enemy.IsConscious) continue;
                foreach (var node in CellsBeside(ctx, enemy))
                {
                    if (!seen.Add(node)) continue;

                    int hits = 0;
                    float value = 0f;
                    foreach (var other in ctx.Situation.Enemies)
                    {
                        if (!IsStrikable(ctx, other) || !IsBeside(ctx, node.Vector3Position, other)) continue;
                        hits++;
                        value += damage + (CombatAPI.HasRangedWeapon(other) ? 1f : 0.25f);
                    }
                    if (hits > 0)
                        candidates.Add(new Strike { Ability = ability, To = node.Vector3Position, Hits = hits, Value = value });
                }
            }

            candidates.Sort((a, b) => b.Value.CompareTo(a.Value));
            foreach (var candidate in candidates)
            {
                if (CombatAPI.CanUseAbilityOnPoint(ability, candidate.To, out _)) return candidate;
            }
            return null;
        }

        /// <summary>두 지점 사이를 날아가며 길 위의 적을 모두 때린다.</summary>
        private static Strike? FindRush(FamiliarPlanContext ctx, out AbilityData ability)
        {
            ability = ctx.Find(FamiliarCommand.Rush);
            if (ability == null) return null;

            var masterNode = ctx.MasterNode;
            if (masterNode == null) return null;
            if (!PointTargetingHelper.FindBestAerialRushPath(
                    masterNode, ctx.Master.SizeRect, RushSearchTiles(ctx), CombatAPI.GetMultiTargetPoint2RangeInTiles(ability),
                    StrikableEnemies(ctx), out var from, out var to, PetNode(ctx), ctx.Pet)
                || from == null || to == null)
                return null;

            int hits = CountOnLine(ctx, from.Vector3Position, to.Vector3Position);
            if (hits == 0) return null;
            return new Strike
            {
                Ability = ability,
                From = from.Vector3Position,
                To = to.Vector3Position,
                IsRush = true,
                Hits = hits,
                Value = hits * (IsSoaring(ctx) ? 2f : 1f)
            };
        }

        /// <summary>주인도 사역마도 지금 자리에서 할 수 있는 것이 없을 때, 돌진을 시킬 수 있는 자리로 주인을 옮긴다.</summary>
        private static void TryMoveForRush(FamiliarPlanContext ctx)
        {
            var ability = ctx.Find(FamiliarCommand.Rush);
            var masterNode = ctx.Master.CurrentUnwalkableNode;
            if (ability == null || masterNode == null || ctx.MasterMoves || !ctx.Situation.CanMove || ctx.RemainingMP < 1f) return;

            if (!PointTargetingHelper.FindBestMasterPositionForAerialRush(
                    masterNode, ctx.Master.SizeRect, (int)ctx.RemainingMP, RushSearchTiles(ctx),
                    CombatAPI.GetMultiTargetPoint2RangeInTiles(ability), StrikableEnemies(ctx),
                    out var destination, out _, out _, PetNode(ctx), ctx.Pet)
                || destination == null)
                return;

            Vector3 position = destination.Vector3Position;
            if (!ctx.Situation.NeedsAoEEvacuation && CombatAPI.IsPositionInHazardZone(position, ctx.Master)) return;

            ctx.Add(PlannedAction.Move(position, "Move to order an eagle rush"));
            ctx.ReplanAfter = true;
        }

        private static void AddStrike(FamiliarPlanContext ctx, Strike strike)
        {
            float cost = ctx.CostOf(strike.Ability);
            if (strike.IsRush)
                ctx.Add(PlannedAction.TwoTargetCommand(strike.Ability, new TargetWrapper(strike.From), strike.To,
                    $"Rush through {strike.Hits} enemies", cost, needsEnemyOnLine: true));
            else
                ctx.Add(PlannedAction.PositionalBuff(strike.Ability, strike.To, $"Blinding strike on {strike.Hits} enemies", cost));
            ctx.PetPosition = strike.To;
        }

        private static int RushSearchTiles(FamiliarPlanContext ctx)
        {
            float farthest = 0f;
            foreach (var enemy in ctx.Situation.Enemies)
            {
                if (enemy != null && enemy.IsConscious)
                    farthest = Math.Max(farthest, CombatCache.GetDistanceInTiles(ctx.Master, enemy));
            }
            return Math.Min((int)farthest + RushSearchMargin, RushSearchLimit);
        }

        private static int CountOnLine(FamiliarPlanContext ctx, Vector3 from, Vector3 to)
        {
            var strikable = StrikableEnemies(ctx);
            var agent = ctx.Pet.MaybeMovementAgent;
            return agent != null
                ? PointTargetingHelper.CountEnemiesInChargePath(from, to, strikable, agent)
                : PointTargetingHelper.CountEnemiesInChargePath(from, to, strikable);
        }

        private static CustomGridNodeBase PetNode(FamiliarPlanContext ctx)
            => ctx.PetPosition.GetNearestNodeXZ() as CustomGridNodeBase;

        private static List<BaseUnitEntity> StrikableEnemies(FamiliarPlanContext ctx)
            => ctx.Situation.Enemies.FindAll(e => IsStrikable(ctx, e));

        private static bool IsStrikable(FamiliarPlanContext ctx, BaseUnitEntity enemy)
            => enemy != null && enemy.IsConscious && !CombatAPI.IsTargetImmuneToDamage(enemy, ctx.Pet);

        #endregion

        #region 시야 방해와 엄호

        /// <summary>
        /// 원거리 적 옆에 내려앉아 사격을 독수리에게 돌린다. 빗나간 사격이 다른 적을 맞히도록
        /// 독수리 뒤에 적이 많은 칸을 고른다. 그 적의 공격을 독수리가 받으므로 체력이 넉넉할 때만 쓴다.
        /// </summary>
        private static bool TryObstruct(FamiliarPlanContext ctx, float reserve)
        {
            var ability = ctx.Find(FamiliarCommand.ObstructVision, reserve);
            if (ability == null || CombatCache.GetHPPercent(ctx.Pet) < MinHPToObstruct) return false;

            BaseUnitEntity target = null;
            Vector3 cell = default;
            int bestBehind = -1;
            foreach (var enemy in ctx.Situation.Enemies)
            {
                if (!IsStrikable(ctx, enemy) || !CombatAPI.HasRangedWeapon(enemy) || !ctx.CanUseOn(ability, enemy)) continue;
                foreach (var node in CellsBeside(ctx, enemy))
                {
                    int behind = CountBehind(ctx, enemy, node.Vector3Position);
                    if (behind <= bestBehind) continue;
                    bestBehind = behind;
                    target = enemy;
                    cell = node.Vector3Position;
                }
            }
            if (target == null) return false;

            float cost = ctx.CostOf(ability);
            var tracking = bestBehind > 0 ? ctx.Find(FamiliarCommand.AdvancedTracking, ctx.AttackReserve + cost) : null;
            if (tracking != null) ctx.Command(tracking, "Turn the obstructed enemy's shots on its allies");

            ctx.Add(PlannedAction.TwoTargetCommand(ability, new TargetWrapper(target), cell,
                $"Obstruct {target.CharacterName} ({bestBehind} enemies behind)", cost, needsEnemyOnLine: false));
            ctx.PetPosition = cell;
            ctx.PetGuarding = true;
            return true;
        }

        private static void TryScreen(FamiliarPlanContext ctx, float reserve)
        {
            // 활공은 독수리가 아군 곁에 머무는 동안만 이어지고, 앞선 명령이 이 계획에 있으면 비상 상태가 이미 끝나 쓸 수 없다.
            var screen = ctx.Find(FamiliarCommand.Screen, reserve);
            if (screen == null && !ctx.PetGuarding && ctx.PetPosition == ctx.Situation.FamiliarPosition)
                screen = ctx.Find(FamiliarCommand.ScreenGlide, reserve);
            if (screen == null) return;

            var ally = FamiliarPlanner.FindThreatenedAlly(ctx, screen);
            if (ally == null || CombatAPI.HasBuff(ally, ScreenedBuff)) return;

            string reason = $"Screen {ally.CharacterName} (HP={CombatCache.GetHPPercent(ally):F0}%)";
            if (!FamiliarAbilities.NeedsTwoTargets(screen))
            {
                ctx.Command(screen, ally, reason);
                return;
            }

            foreach (var node in CellsBeside(ctx, ally))
            {
                ctx.Add(PlannedAction.TwoTargetCommand(screen, new TargetWrapper(ally), node.Vector3Position,
                    reason, ctx.CostOf(screen), needsEnemyOnLine: false));
                ctx.PetPosition = node.Vector3Position;
                ctx.PetGuarding = true;
                return;
            }
        }

        private static int CountBehind(FamiliarPlanContext ctx, BaseUnitEntity shooter, Vector3 cell)
        {
            Vector3 aim = (cell - shooter.Position).normalized;
            return CollectionHelper.CountWhere(ctx.Situation.Enemies, e =>
            {
                if (e == null || e == shooter || !e.IsConscious) return false;
                Vector3 to = e.Position - cell;
                return CombatAPI.MetersToTiles(to.magnitude) <= ConeTiles && Vector3.Dot(to.normalized, aim) >= ConeDot;
            });
        }

        #endregion

        /// <summary>독수리가 설 수 있고 unit 과 맞닿은 빈 칸.</summary>
        private static IEnumerable<CustomGridNodeBase> CellsBeside(FamiliarPlanContext ctx, BaseUnitEntity unit)
        {
            int radius = 1 + Math.Max(unit.SizeRect.Width, unit.SizeRect.Height);
            foreach (var node in FamiliarPositioner.GetValidNodesAround(ctx.Pet, unit.Position, radius))
            {
                if (IsBeside(ctx, node.Vector3Position, unit)) yield return node;
            }
        }

        private static bool IsBeside(FamiliarPlanContext ctx, Vector3 cell, BaseUnitEntity unit)
            => WarhammerGeometryUtils.DistanceToInCells(cell, ctx.Pet.SizeRect, unit.Position, unit.SizeRect) == 1;
    }
}
