using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 계획 하나를 세우는 동안만 LLM 의 답(턴 상태에 든 ScorerWeights)을 반영한다.
    /// 플래너는 계획을 세우면서 Situation 의 일부를 바꾸므로, 끝나면 되돌려 다음 후보도 같은 상황에서 출발하게 한다.
    /// 답이 없는 턴 상태면 되돌리기만 한다.
    /// </summary>
    internal sealed class LLMPlanningScope : IDisposable
    {
        private readonly Situation _situation;
        private readonly List<BaseUnitEntity> _hittableList;
        private readonly BaseUnitEntity[] _hittable;
        private readonly BaseUnitEntity _bestTarget;
        private readonly bool _needsReposition;
        private readonly bool _allowPostAttackMove;
        private readonly float _minSafeDistance;
        private readonly bool _isInDanger;

        public LLMPlanningScope(Situation situation, TurnState turnState)
        {
            _situation = situation;
            _hittableList = situation.HittableEnemies;
            _hittable = _hittableList.ToArray();
            _bestTarget = situation.BestTarget;
            _needsReposition = situation.NeedsReposition;
            _allowPostAttackMove = situation.AllowPostAttackMove;
            _minSafeDistance = situation.MinSafeDistance;
            _isInDanger = situation.IsInDanger;

            TargetScorer.SetActiveTurnState(turnState);

            // 지금 때릴 수 없는 적을 공격 대상으로 삼으면 전략 계산이 어긋난다. 그런 적에게는 이동 쪽이 다가간다
            // (MovementPlanner.GetTacticalMoveTarget)
            var focus = TargetScorer.GetLLMFocusTarget(situation);
            if (focus != null && _hittableList.Contains(focus)) situation.BestTarget = focus;

            if (TargetScorer.GetActiveScorerWeights()?.DefensiveStance == true)
            {
                situation.PlansDefensively = true;
                situation.MinSafeDistance *= SC.DefensiveStanceDistanceMult;
                situation.IsInDanger = CombatAPI.ShouldRetreat(situation.Unit, situation.RangePreference,
                    situation.NearestEnemyDistanceTiles, situation.MinSafeDistance);
            }
        }

        public void Dispose()
        {
            TargetScorer.ClearActiveTurnState();
            _hittableList.Clear();
            _hittableList.AddRange(_hittable);
            _situation.HittableEnemies = _hittableList;
            _situation.BestTarget = _bestTarget;
            _situation.NeedsReposition = _needsReposition;
            _situation.AllowPostAttackMove = _allowPostAttackMove;
            _situation.PlansDefensively = false;
            _situation.MinSafeDistance = _minSafeDistance;
            _situation.IsInDanger = _isInDanger;
        }
    }
}
