using System.Collections.Generic;
using System.Linq;
using Kingmaker.Designers.EventConditionActionSystem.Actions;
using Kingmaker.ElementsSystem;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Actions;
using CompanionAI_v3.Data;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 고른 대상 말고도 둘레의 무작위 유닛, 표식이 붙은 유닛, 정해 둔 여러 지점으로 이어지는 공격.
    /// 게임의 패턴 계산에도 나오지 않아 누가 몇 번 맞을지 미리 알 수 없다. 때리면 안 되는 유닛이 있는 전투에서 가려낸다.
    /// </summary>
    public static class StrayingAttacks
    {
        /// <summary>후광처럼 턴 끝에 쓰는 것은 표식이 붙은 유닛 모두를 찾아간다.</summary>
        public static bool Contains(AbilityData ability)
            => AbilityDatabase.GetTiming(ability) == AbilityTiming.LastAction || IsStraying(ability.Blueprint);

        private static bool IsStraying(BlueprintAbility blueprint)
            => blueprint.ComponentsArray.Any(c => c is AbilityCustomDirectedFirestorm || c is AbilityTargetAoESequence
                   || c is CastAbilityOnMultipleTargetsConsequently || c is CustomAbilityQueue || c is CustomSpringAttackQueue)
               || blueprint.ElementsArray.Any(IsStraying);

        private static bool IsStraying(Element element)
            => element is ContextActionOnRandomTargetsAround || element is ContextActionOnRandomNodesAround || element is ContextActionOnContextCasterPet
               || (element is ContextActionOnAllUnitsInCombat all && !all.OnlyAllies && Damages(all.Actions?.Actions));

        /// <summary>표식만 붙이는 것과 가려낸다.</summary>
        private static bool Damages(IEnumerable<GameAction> actions)
            => actions != null && actions.Any(a => a is ContextActionDealDamage
                || (a is Conditional check && (Damages(check.IfTrue?.Actions) || Damages(check.IfFalse?.Actions))));
    }
}
