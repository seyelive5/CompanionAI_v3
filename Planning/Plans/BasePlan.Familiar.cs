using System.Collections.Generic;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.Planning.Planners;

namespace CompanionAI_v3.Planning.Plans
{
    public abstract partial class BasePlan
    {
        /// <summary>이번 계획의 사역마 상태. 재배치를 계획했으면 마무리 명령도 옮겨 간 자리에서 따진다.</summary>
        private FamiliarPlanContext _familiarContext;

        /// <summary>
        /// 사역마 단계. 결과를 봐야 다음을 정할 수 있는 행동(과충전, 되살리기, 중계 상태 켜기)을 넣었으면
        /// 여기까지의 계획을 돌려주고, 실행한 뒤 다시 계획하게 한다. 아니면 null.
        /// </summary>
        /// <param name="usedGuids">사역마에게 이미 쓰기로 한 능력. 뒤 단계가 같은 능력을 또 고르지 않게 한다.</param>
        protected TurnPlan ExecuteFamiliarPhase(
            List<PlannedAction> actions, Situation situation, ref float remainingAP, ref float remainingMP,
            HashSet<string> usedGuids, float postMoveReserve, bool protectFirst)
        {
            _familiarContext = null;
            if (!situation.HasFamiliar) return null;

            // 궁극기는 모멘텀을 함께 쓰므로 앞 단계가 이미 하나 골랐으면 과충전까지 넣지 않는다.
            if (!CollectionHelper.Any(actions, a => AbilityDatabase.IsMomentumUltimate(a.Ability)))
            {
                var overcharge = BuffPlanner.PlanHeroicAct(
                    situation, ref remainingAP, RoleName, _plannedBuffGuids, FamiliarAbilities.IsOvercharge);
                if (overcharge != null) actions.Add(overcharge);
            }
            if (CollectionHelper.Any(actions, a => FamiliarAbilities.IsOvercharge(a.Ability)))
                return CreatePlanWithSnapshot(actions, TurnPriority.BuffedAttack, $"{RoleName} familiar overcharge", situation);

            var context = new FamiliarPlanContext(
                situation, RoleName, actions, remainingAP, remainingMP,
                GetPlannedCasterPosition(actions, situation) ?? situation.Unit.Position, postMoveReserve);
            FamiliarPlanner.Plan(context, protectFirst);
            remainingAP = context.RemainingAP;
            remainingMP = context.RemainingMP;
            if (context.ReplanAfter)
                return CreatePlanWithSnapshot(actions, TurnPriority.Support, $"{RoleName} familiar setup", situation);

            _familiarContext = context;
            usedGuids.UnionWith(context.RelayedGuids);
            _plannedBuffGuids.UnionWith(context.RelayedGuids);
            ExcludeSpentAttacks(actions, situation, usedGuids);
            return null;
        }

        /// <summary>할 일을 마치고 남은 AP 로 내리는 사역마 명령 하나. 없으면 null.</summary>
        private PlannedAction PlanFamiliarLeftover(List<PlannedAction> actions, Situation situation, float spendableAP)
        {
            if (_familiarContext == null || _familiarContext.Situation != situation) return null;

            var leftover = _familiarContext.ForLeftover(
                actions, spendableAP, GetPlannedCasterPosition(actions, situation) ?? situation.Unit.Position);
            FamiliarPlanner.PlanLeftover(leftover);
            return leftover.Actions.Count > 0 ? leftover.Actions[0] : null;
        }
    }
}
