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
    /// <summary>사역마 계획 한 번이 공유하는 상태. 행동을 더할 때마다 남은 AP 와 사역마의 예상 위치가 갱신된다.</summary>
    public sealed class FamiliarPlanContext
    {
        public readonly Situation Situation;
        public readonly string RoleName;
        public readonly List<PlannedAction> Actions;
        /// <summary>이번 계획에서 사역마에게 써서 퍼뜨린 능력. 이후 단계가 같은 능력을 또 고르지 않게 한다.</summary>
        public readonly HashSet<string> RelayedGuids;

        public float RemainingAP;
        public float RemainingMP;
        /// <summary>앞선 이동까지 실행된 뒤 주인이 있을 자리.</summary>
        public readonly Vector3 MasterPosition;
        /// <summary>앞선 재배치까지 실행된 뒤 사역마가 있을 자리.</summary>
        public Vector3 PetPosition;
        /// <summary>앞의 단계가 이미 넣은 행동 (Actions 와 따로 모으는 마무리 단계에서만 다르다).</summary>
        private readonly List<PlannedAction> _earlier;
        /// <summary>주인이 이동한 뒤 공격하려고 남겨 둘 AP.</summary>
        private readonly float _postMoveReserve;
        /// <summary>결과를 봐야 다음을 정할 수 있는 행동을 넣었으므로, 여기서 끊고 실행한 뒤 다시 계획해야 한다.</summary>
        public bool ReplanAfter;
        /// <summary>사역마가 곁에 머물러야 이어지는 일(엄호 활공, 시야 방해)을 하고 있다. 새 명령을 내리면 풀린다.</summary>
        public bool PetGuarding;

        public FamiliarPlanContext(Situation situation, string roleName, List<PlannedAction> actions, float ap, float mp,
            Vector3 masterPosition, float postMoveReserve)
            : this(situation, roleName, actions, new List<PlannedAction>(), ap, mp, new HashSet<string>(),
                masterPosition, situation.FamiliarPosition, postMoveReserve)
        {
        }

        private FamiliarPlanContext(
            Situation situation, string roleName, List<PlannedAction> actions, List<PlannedAction> earlier, float ap, float mp,
            HashSet<string> relayedGuids, Vector3 masterPosition, Vector3 petPosition, float postMoveReserve)
        {
            Situation = situation;
            RoleName = roleName;
            Actions = actions;
            _earlier = earlier;
            _postMoveReserve = postMoveReserve;
            RemainingAP = ap;
            RemainingMP = mp;
            RelayedGuids = relayedGuids;
            MasterPosition = masterPosition;
            PetPosition = petPosition;
        }

        /// <summary>같은 계획의 끝에서 남은 AP 를 쓸 때의 문맥. 사역마 위치와 중계 기록은 이어진다.</summary>
        public FamiliarPlanContext ForLeftover(List<PlannedAction> planned, float ap, Vector3 masterPosition)
            => new FamiliarPlanContext(Situation, RoleName, new List<PlannedAction>(), planned, ap, 0f, RelayedGuids,
                masterPosition, PetPosition, 0f) { PetGuarding = PetGuarding };

        public BaseUnitEntity Master => Situation.Unit;
        public BaseUnitEntity Pet => Situation.Familiar;
        public bool MasterMoves => MasterPosition != Master.Position;
        public CustomGridNodeBase MasterNode => MasterMoves
            ? MasterPosition.GetNearestNodeXZ() as CustomGridNodeBase
            : Master.CurrentUnwalkableNode;

        /// <summary>주인의 공격 몫으로 남겨 둘 AP: 지금 칠 수 있는 적이 있으면 기본 공격 비용, 다가가서 칠 것이면 그 비용.</summary>
        public float AttackReserve => Situation.HasHittableEnemies && Situation.PrimaryAttack != null
            ? CombatAPI.GetEffectiveAPCost(Situation.PrimaryAttack)
            : _postMoveReserve;

        /// <summary>
        /// 이 차례에 쓸 때의 AP. 게임이 알려 주는 비용에는 지금 걸린 할인이 들어 있지만, 할인은 명령을 내릴 때마다
        /// 소모되므로(과충전은 중첩 하나, 나머지는 전부) 계획에 이미 넣은 명령이 쓴 몫을 되돌려 계산한다.
        /// </summary>
        /// <param name="after">아직 계획에 넣지 않았지만 이 명령보다 먼저 내릴 명령. 할인을 먼저 써 버린다.</param>
        public float CostOf(AbilityData ability, AbilityData after = null)
        {
            float cost = CombatAPI.GetEffectiveAPCost(ability);
            if (CombatAPI.HasBonusUsage(ability) || !FamiliarAbilities.IsDiscountedByOvercharge(ability)) return cost;

            int used = CollectionHelper.CountWhere(PlannedAbilities, FamiliarAbilities.IsDiscountedByOvercharge);
            if (after != null && FamiliarAbilities.IsDiscountedByOvercharge(after)) used++;
            if (used == 0) return cost;

            int overcharge = CombatAPI.GetBuffRank(Master, FamiliarAbilities.OverchargeBuff);
            bool singleUse = CollectionHelper.Any(FamiliarAbilities.SingleUseDiscountBuffs, b => CombatAPI.GetBuffRank(Master, b) > 0);
            if (!singleUse && (overcharge == 0 || overcharge > used)) return cost;
            return Math.Max(cost, ability.Blueprint.ActionPointCost - (overcharge > used ? 1f : 0f));
        }

        private List<AbilityData> PlannedAbilities
        {
            get
            {
                var abilities = PlannedAction.GetAbilities(_earlier);
                abilities.AddRange(PlannedAction.GetAbilities(Actions));
                return abilities;
            }
        }

        /// <summary>계획에 넣은 행동들을 하고 나면 재사용 대기에 걸려 쓸 수 없는가.</summary>
        public bool IsSpent(AbilityData ability) => CombatAPI.IsSpentAfter(PlannedAbilities, ability);

        public bool CanAfford(AbilityData ability, float reserve = 0f) => CostOf(ability) <= RemainingAP - reserve;

        /// <summary>
        /// followUp 바로 앞에 끼워 넣을 준비 명령. 이 명령이 할인을 먼저 쓰고 난 뒤의 followUp 비용과 주인의 공격 몫이 남을 때만 준다.
        /// </summary>
        public AbilityData FindLeadIn(FamiliarCommand command, AbilityData followUp)
        {
            var leadIn = Find(command, AttackReserve);
            return leadIn != null && CanAffordBefore(leadIn, followUp) ? leadIn : null;
        }

        /// <summary>first 를 먼저 내려도 followUp 과 주인의 공격 몫이 남는가.</summary>
        public bool CanAffordBefore(AbilityData first, AbilityData followUp)
            => CanAfford(first, AttackReserve + CostOf(followUp, after: first));

        /// <summary>지금 내릴 수 있고 AP 도 되며 이번 계획에서 아직 내리지 않은 명령. 없으면 null.</summary>
        public AbilityData Find(FamiliarCommand command, float reserve = 0f)
            => CollectionHelper.FirstOrDefault(Situation.FamiliarAbilities,
                a => FamiliarAbilities.Is(a, command) && !IsOrdered(command) && !IsSpent(a) && CanAfford(a, reserve));

        private bool IsOrdered(FamiliarCommand command)
            => CollectionHelper.Any(PlannedAbilities, a => FamiliarAbilities.Is(a, command));

        public bool CanUseOn(AbilityData ability, BaseUnitEntity target)
        {
            string reason;
            bool usable = MasterMoves && target != Master
                ? CombatAPI.CanTargetFromPosition(ability, MasterNode, target, out reason)
                : CombatAPI.CanUseAbilityOn(ability, new TargetWrapper(target), out reason);
            if (usable) return true;
            if (Main.IsDebugEnabled)
                Log.Planning.Debug($"[{RoleName}] Familiar: {ability.Name} -> {target?.CharacterName} blocked ({reason})");
            return false;
        }

        public void Add(PlannedAction action)
        {
            Actions.Add(action);
            RemainingAP -= action.APCost;
            Log.Planning.Info($"[{RoleName}] Familiar: {action.Ability?.Name ?? action.Type.ToString()} — {action.Reason}");
        }

        /// <summary>유닛 하나를 고르는 명령.</summary>
        public void Command(AbilityData ability, BaseUnitEntity target, string reason)
            => Add(PlannedAction.Support(ability, target, reason, CostOf(ability)));

        /// <summary>대상을 고르지 않는 명령. 주인이 자기 자신에게 쓰고 사역마가 실행한다.</summary>
        public void Command(AbilityData ability, string reason) => Command(ability, Master, reason);

        public int CountEnemiesNearPet(float tiles)
            => FamiliarAPI.CountEnemiesInRadius(PetPosition, tiles, Situation.Enemies);

        public int CountAlliesNearPet(float tiles, Func<BaseUnitEntity, bool> condition = null)
            => CollectionHelper.CountWhere(Situation.Allies, a =>
                a != null && a.IsConscious && !FamiliarAPI.IsFamiliar(a)
                && CombatAPI.MetersToTiles(Vector3.Distance(PetPosition, a.Position)) <= tiles
                && (condition == null || condition(a)));
    }
}
