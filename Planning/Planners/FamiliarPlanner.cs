using Kingmaker.Enums;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 사역마 명령의 진입점. 네 역할이 같은 순서를 쓴다:
    /// 쓰러졌으면 되살리기 → 종류별 명령 → (턴 끝에 AP 가 남으면) 마무리 명령.
    /// </summary>
    public static class FamiliarPlanner
    {
        /// <param name="protectFirst">공격 명령보다 위협받는 아군 보호를 먼저 보는 역할인가</param>
        public static void Plan(FamiliarPlanContext ctx, bool protectFirst)
        {
            if (!HasCommandablePet(ctx)) return;
            if (!ctx.Pet.IsConscious)
            {
                PlanReactivate(ctx);
                return;
            }

            var startRelaying = ctx.Find(FamiliarCommand.StartRelaying);
            if (startRelaying != null)
            {
                ctx.Command(startRelaying, "Start relaying");
                ctx.ReplanAfter = true;
                return;
            }

            switch (ctx.Situation.FamiliarType)
            {
                case PetType.Mastiff:
                    FamiliarMastiffPlanner.Plan(ctx, protectFirst);
                    break;
                case PetType.Eagle:
                    FamiliarEaglePlanner.Plan(ctx, protectFirst);
                    break;
                case PetType.Raven:
                case PetType.ServoskullSwarm:
                    FamiliarRelayPlanner.Plan(ctx);
                    break;
            }
        }

        /// <summary>할 일을 마치고 남은 AP 로 내리는 명령.</summary>
        public static void PlanLeftover(FamiliarPlanContext ctx)
        {
            if (!HasCommandablePet(ctx) || !ctx.Pet.IsConscious) return;

            switch (ctx.Situation.FamiliarType)
            {
                case PetType.Mastiff:
                    FamiliarMastiffPlanner.PlanLeftover(ctx);
                    break;
                case PetType.Eagle:
                    FamiliarEaglePlanner.PlanLeftover(ctx);
                    break;
                case PetType.Raven:
                    FamiliarRelayPlanner.PlanRavenLeftover(ctx);
                    break;
            }
        }

        private static bool HasCommandablePet(FamiliarPlanContext ctx)
            => ctx.Situation.HasFamiliar && ctx.Pet != null;

        /// <summary>쓰러진 사역마를 되살린다. 멀면 다가가서 쓰고, 이번 턴에 닿지 않으면 다가가기만 한다.</summary>
        private static void PlanReactivate(FamiliarPlanContext ctx)
        {
            var reactivate = ctx.Find(FamiliarCommand.Reactivate);
            if (reactivate == null) return;

            if (ctx.CanUseOn(reactivate, ctx.Pet))
            {
                AddReactivate(ctx, reactivate);
                return;
            }

            if (ctx.MasterMoves || ctx.Situation.HasMovedThisTurn || !ctx.Situation.CanMove || ctx.RemainingMP <= 0f) return;

            var approach = MovementAPI.FindBestApproachPosition(ctx.Master, ctx.Pet);
            if (approach?.Node == null) return;

            ctx.Add(PlannedAction.Move(approach.Position, $"Approach unconscious {ctx.Pet.CharacterName}"));
            ctx.RemainingMP = 0f;
            // 뒤 단계는 주인이 옮겨 간 자리를 모른 채 계획하므로 이동한 뒤 다시 계획한다.
            ctx.ReplanAfter = true;
            if (CombatAPI.CanTargetFromPosition(reactivate, approach.Node, ctx.Pet, out _)) AddReactivate(ctx, reactivate);
        }

        private static void AddReactivate(FamiliarPlanContext ctx, AbilityData reactivate)
        {
            var action = PlannedAction.Support(reactivate, ctx.Pet,
                $"Reactivate {ctx.Pet.CharacterName}", ctx.CostOf(reactivate));
            action.IsFamiliarTarget = true;
            ctx.Add(action);
            ctx.ReplanAfter = true;
        }

        /// <summary>체력이 낮고 근접한 적에게 위협받는 아군 (주인 포함). 가장 위급한 쪽을 고른다.</summary>
        public static BaseUnitEntity FindThreatenedAlly(FamiliarPlanContext ctx, AbilityData command)
        {
            var best = CollectionHelper.MinByWhere(ctx.Situation.Allies,
                a => a != ctx.Master && IsThreatened(ctx, a) && ctx.CanUseOn(command, a),
                a => CombatCache.GetHPPercent(a));
            if (!IsThreatened(ctx, ctx.Master) || !command.Blueprint.CanTargetSelf || !ctx.CanUseOn(command, ctx.Master)) return best;
            return best == null || CombatCache.GetHPPercent(ctx.Master) < CombatCache.GetHPPercent(best) ? ctx.Master : best;
        }

        /// <summary>사역마가 지키는 중이고 그 아군이 아직 위험한가. 그렇다면 보호를 끊는 명령을 내리지 않는다.</summary>
        public static bool IsGuardingEndangeredAlly(FamiliarPlanContext ctx, string petBuff, string allyBuff)
        {
            bool InDanger(BaseUnitEntity ally) => ally != null && CombatAPI.HasBuff(ally, allyBuff) && IsThreatened(ctx, ally);

            return CombatAPI.HasBuff(ctx.Pet, petBuff)
                   && (InDanger(ctx.Master) || CollectionHelper.Any(ctx.Situation.Allies, InDanger));
        }

        private static bool IsThreatened(FamiliarPlanContext ctx, BaseUnitEntity ally)
            => ally != null && ally.IsConscious && !FamiliarAPI.IsFamiliar(ally)
               && CombatCache.GetHPPercent(ally) < Settings.SC.FamiliarProtectMaxHP
               && CollectionHelper.Any(ctx.Situation.Enemies, e =>
                   e != null && e.IsConscious && CombatCache.GetDistanceInTiles(ally, e) <= Settings.SC.FamiliarThreatTiles);
    }
}
