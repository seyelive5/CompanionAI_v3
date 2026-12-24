using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 사이버 마스티프. '체포하라!' 는 대상이 쓰러질 때까지 이어지고 주인이 그 적을 맞힐 때마다 마스티프가 거저 공격하므로
    /// 주인이 칠 적에게 한 번만 건다. 새 명령은 체포·보호를 끊는다.
    /// </summary>
    public static class FamiliarMastiffPlanner
    {
        private const string ApprehendingBuff = "e16934c3dbf44cb997c684a6ddce7575";
        private const string ApprehendedBuff = "f39e0e323f314259b3e7510b110d3a4b";
        private const string ProtectingBuff = "a63088cd6402424b8ec0c508e5143083";
        private const string ProtectedBuff = "7d75105e9e224ceab784932c12a26757";
        private const string FightingAloneBuff = "11251c47c7b14a87824cffe48ea6374d";

        private const int HowlMinEnemies = 2;

        public static void Plan(FamiliarPlanContext ctx, bool protectFirst)
        {
            if (IsApprehending(ctx))
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{ctx.RoleName}] Mastiff: apprehended enemy still standing — no new order");
                return;
            }

            if (protectFirst && (IsProtecting(ctx) || TryProtect(ctx))) return;
            if (TryAttackOrder(ctx)) return;
            if (!IsProtecting(ctx) && TryProtect(ctx)) return;
            TryFightAlone(ctx);
        }

        /// <summary>'포효하라!' 는 체포·보호를 끊지 않으므로 마지막에 남는 AP 로 쓴다.</summary>
        public static void PlanLeftover(FamiliarPlanContext ctx)
        {
            var howl = ctx.Find(FamiliarCommand.Howl);
            if (howl == null) return;

            int enemies = ctx.CountEnemiesNearPet(FamiliarAbilities.GetRadius(FamiliarCommand.Howl));
            if (enemies >= HowlMinEnemies) ctx.Command(howl, $"Howl at {enemies} enemies");
        }

        private static bool IsApprehending(FamiliarPlanContext ctx)
            => CombatAPI.HasBuff(ctx.Pet, ApprehendingBuff)
               && CollectionHelper.Any(ctx.Situation.Enemies, e => e != null && e.IsConscious && CombatAPI.HasBuff(e, ApprehendedBuff));

        /// <summary>지키는 아군이 아직 위험할 때만 보호를 이어 간다.</summary>
        private static bool IsProtecting(FamiliarPlanContext ctx)
            => FamiliarPlanner.IsGuardingEndangeredAlly(ctx, ProtectingBuff, ProtectedBuff);

        private static bool TryProtect(FamiliarPlanContext ctx)
        {
            var protect = ctx.Find(FamiliarCommand.Protect);
            if (protect == null) return false;

            var ally = FamiliarPlanner.FindThreatenedAlly(ctx, protect);
            if (ally == null) return false;

            ctx.Command(protect, ally, $"Protect {ally.CharacterName} (HP={CombatCache.GetHPPercent(ally):F0}%)");
            return true;
        }

        private static bool TryAttackOrder(FamiliarPlanContext ctx)
        {
            var apprehend = ctx.Find(FamiliarCommand.Apprehend);
            var bite = ctx.Find(FamiliarCommand.Bite);
            var order = apprehend ?? bite;
            if (order == null) return false;

            foreach (var enemy in RankTargets(ctx))
            {
                if (!ctx.CanUseOn(order, enemy)) continue;

                PlanCharge(ctx, enemy, order);

                // 물어뜯기는 체포를 끊으므로 반드시 먼저 쓰고, 주인이 공격할 AP 는 남긴다.
                if (apprehend == null) ctx.Command(bite, enemy, $"Bite {enemy.CharacterName}");
                else
                {
                    if (bite != null && ctx.CanAffordBefore(bite, apprehend) && ctx.CanUseOn(bite, enemy))
                        ctx.Command(bite, enemy, $"Bite {enemy.CharacterName} before apprehending");
                    ctx.Command(apprehend, enemy, $"Apprehend {enemy.CharacterName}");
                }
                return true;
            }
            return false;
        }

        /// <summary>
        /// 멀리 달려야 하면 달리기 강화를 먼저 건다: 고급 추적은 지나는 칸마다 피해가 늘고, '질주하라!' 는 적 사이를 지나가게 한다.
        /// </summary>
        private static void PlanCharge(FamiliarPlanContext ctx, BaseUnitEntity enemy, AbilityData order)
        {
            float distance = CombatCache.GetDistanceInTiles(ctx.Pet, enemy);
            float stride = CombatAPI.GetNextTurnMP(ctx.Pet);
            if (stride <= 0f || distance < stride * 0.5f) return;

            var tracking = ctx.FindLeadIn(FamiliarCommand.AdvancedTracking, order);
            if (tracking != null)
            {
                ctx.Command(tracking, $"Long charge ({distance:F0} tiles)");
                return;
            }

            var run = ctx.FindLeadIn(FamiliarCommand.Run, order);
            if (run != null) ctx.Command(run, $"Long charge ({distance:F0} tiles)");
        }

        /// <summary>주인이 칠 적 → 주인이 칠 수 있는 적(마스티프에 가까운 순) → 나머지(가까운 순).</summary>
        private static List<BaseUnitEntity> RankTargets(FamiliarPlanContext ctx)
        {
            var situation = ctx.Situation;
            var targets = new List<BaseUnitEntity>();
            var untouchables = LifeLink.GetUntouchables(ctx.Pet);
            foreach (var enemy in situation.Enemies)
            {
                if (enemy == null || !enemy.IsConscious || untouchables.Contains(enemy)) continue;
                if (!CombatAPI.IsTargetImmuneToDamage(enemy, ctx.Pet)) targets.Add(enemy);
            }

            float Rank(BaseUnitEntity enemy)
            {
                float distance = CombatCache.GetDistanceInTiles(ctx.Pet, enemy);
                if (enemy == situation.BestTarget) return distance - 2000f;
                return situation.HittableEnemies.Contains(enemy) ? distance - 1000f : distance;
            }

            targets.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
            return targets;
        }

        /// <summary>명령할 대상이 없으면 스스로 싸우게 둔다. 한 번 걸면 다음 명령까지 이어진다.</summary>
        private static void TryFightAlone(FamiliarPlanContext ctx)
        {
            if (!ctx.Situation.HasLivingEnemies || IsProtecting(ctx) || CombatAPI.HasBuff(ctx.Pet, FightingAloneBuff)) return;

            var fightAlone = ctx.Find(FamiliarCommand.FightAlone, ctx.AttackReserve);
            if (fightAlone != null) ctx.Command(fightAlone, "No target to order — let it fight on its own");
        }
    }
}
