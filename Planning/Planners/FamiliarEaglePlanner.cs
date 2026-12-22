using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using Kingmaker.View.Covers;
using Pathfinding;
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
        /// <summary>주인을 옮겨 돌진을 시킬 때 한 번의 계획에서 할 수 있는 시야 검사 수. 시작점 수와 주인이 갈 수 있는 칸 수의 곱으로 늘어난다.</summary>
        private const int MaxSightChecks = 3000;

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

            // 공격하면 아군을 감싸던 활공 엄호가 풀린다.
            bool screening = FamiliarPlanner.IsGuardingEndangeredAlly(ctx, ScreeningBuff, ScreenedBuff);
            if (protectFirst && screening) return;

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
            var rushCommand = ctx.Find(FamiliarCommand.Rush);
            var rush = FindRush(ctx, rushCommand, cell => CanOrderFrom(ctx, rushCommand, ctx.MasterNode, cell));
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
                if (!CombatAPI.CanTargetPointFromPosition(ability, ctx.MasterNode, candidate.To, out _)) continue;
                if (IsSoaring(ctx) || EagleRush.CanFlyTo(ctx.Pet, candidate.To.GetNearestNodeXZ() as CustomGridNodeBase)) return candidate;
            }
            return null;
        }

        /// <summary>두 지점 사이를 돌진하며 길 위의 적을 모두 때린다.</summary>
        private static Strike? FindRush(FamiliarPlanContext ctx, AbilityData ability, Func<CustomGridNodeBase, bool> canOrder)
        {
            if (ability == null) return null;

            var route = EagleRush.Find(ability, ctx.Pet, ctx.Situation.Enemies.FindAll(e => IsStrikable(ctx, e)), canOrder);
            if (route == null) return null;
            return new Strike
            {
                Ability = ability,
                From = route.Value.From,
                To = route.Value.To,
                IsRush = true,
                Hits = route.Value.Hits,
                Value = route.Value.Hits * (IsSoaring(ctx) ? 2f : 1f)
            };
        }

        /// <summary>주인이 masterCell 에 있을 때 cell 을 돌진의 시작점으로 고를 수 있는가. 주인의 시야와 독수리에게서 잰 사거리를 본다.</summary>
        private static bool CanOrderFrom(FamiliarPlanContext ctx, AbilityData rush, CustomGridNodeBase masterCell, CustomGridNodeBase cell)
            => Sees(ctx, rush, masterCell, cell)
               && CombatAPI.CanTargetPointFromPosition(rush, masterCell, cell.Vector3Position, out _);

        /// <summary>전체 검사보다 훨씬 싼 시야 검사. 많은 칸을 먼저 거른다.</summary>
        private static bool Sees(FamiliarPlanContext ctx, AbilityData rush, CustomGridNodeBase masterCell, CustomGridNodeBase cell)
            => masterCell != null
               && (!rush.NeedLoS || LosCalculations.HasLos(masterCell, ctx.Master.SizeRect, cell, default(IntRect)));

        /// <summary>
        /// 주인도 사역마도 지금 자리에서 할 수 있는 것이 없을 때, 돌진의 시작점이 보이는 자리로 주인을 옮긴다.
        /// 거리는 독수리에게서 재므로 주인이 다가갈 필요는 없고 시야만 트이면 된다.
        /// </summary>
        private static void TryMoveForRush(FamiliarPlanContext ctx)
        {
            var ability = ctx.Find(FamiliarCommand.Rush);
            if (ability == null || ctx.MasterMoves || !ctx.Situation.CanMove || ctx.RemainingMP < 1f) return;

            var lookouts = FindLookouts(ctx);
            int checksLeft = MaxSightChecks;
            CustomGridNodeBase lastLookout = null;
            bool Commands(CustomGridNodeBase lookout, CustomGridNodeBase cell)
                => lookout != null && lookout != cell && checksLeft-- > 0 && CanOrderFrom(ctx, ability, lookout, cell);
            bool HasLookout(CustomGridNodeBase cell)
            {
                // 가까운 시작점들은 대개 같은 자리에서 보인다.
                if (Commands(lastLookout, cell)) return true;
                var lookout = lookouts.Find(node => Commands(node, cell));
                if (lookout == null) return false;
                lastLookout = lookout;
                return true;
            }

            var rush = FindRush(ctx, ability, HasLookout);
            if (rush == null) return;

            // 주인이 시작 칸이나 끝 칸에 서면 제 손으로 돌진을 막는다.
            var landing = rush.Value.To.GetNearestNodeXZ() as CustomGridNodeBase;
            var start = rush.Value.From.GetNearestNodeXZ() as CustomGridNodeBase;
            checksLeft = lookouts.Count;
            var post = lookouts.Find(node => node != landing && Commands(node, start));
            if (post == null) return;
            ctx.Add(PlannedAction.Move(post.Vector3Position, "Move to order an eagle rush"));
            ctx.ReplanAfter = true;
        }

        /// <summary>주인이 이번에 가서 설 수 있는 칸, 가까운 순서.</summary>
        private static List<CustomGridNodeBase> FindLookouts(FamiliarPlanContext ctx)
        {
            var tiles = MovementAPI.FindAllReachableTilesSync(ctx.Master, ctx.RemainingMP);
            var lookouts = new List<CustomGridNodeBase>();
            foreach (var tile in tiles)
            {
                if (!tile.Value.IsCanStand || !(tile.Key is CustomGridNodeBase node) || node == ctx.MasterNode) continue;
                if (!ctx.Situation.NeedsAoEEvacuation && CombatAPI.IsPositionInHazardZone(node.Vector3Position, ctx.Master)) continue;
                lookouts.Add(node);
            }
            lookouts.Sort((a, b) => tiles[a].Length.CompareTo(tiles[b].Length));
            return lookouts;
        }

        private static void AddStrike(FamiliarPlanContext ctx, Strike strike)
        {
            float cost = ctx.CostOf(strike.Ability);
            if (strike.IsRush)
                ctx.Add(PlannedAction.TwoTargetCommand(strike.Ability, new TargetWrapper(strike.From), strike.To,
                    $"Rush through {strike.Hits} enemies", cost));
            else
                ctx.Add(PlannedAction.PositionalBuff(strike.Ability, strike.To, $"Blinding strike on {strike.Hits} enemies", cost));
            ctx.PetPosition = strike.To;
        }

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
                $"Obstruct {target.CharacterName} ({bestBehind} enemies behind)", cost));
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
                    reason, ctx.CostOf(screen)));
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
