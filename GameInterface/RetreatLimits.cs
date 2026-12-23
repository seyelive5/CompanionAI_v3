using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 물러설 때 넘지 말아야 할 거리. 적에게서 너무 멀어지면 다시 싸울 수 없고,
    /// 사역마나 도와야 할 아군에게서 너무 멀어지면 제 역할을 할 수 없다.
    /// </summary>
    public sealed class RetreatLimits
    {
        private const float PenaltyPerMeter = 5f;
        private const float ShortestLimitTiles = 2f;
        private const int UnlimitedTiles = 50;
        /// <summary>손이 닿아야 하는 치료는 어차피 걸어가서 쓰므로 머무를 거리를 정하는 데 넣지 않는다.</summary>
        private const int TouchTiles = 1;

        /// <summary>적에게서 이보다 멀리 물러서지 않는다(타일).</summary>
        public float MaxEnemyDistance { get; private set; }

        /// <summary>적을 쏠 수 있는 자리보다 아군을 도울 수 있는 자리가 중요한가.</summary>
        public bool FavorsAllies { get; private set; }

        private Vector3? _familiar;
        private float _familiarMeters;
        private int _supportTiles;
        private readonly List<BaseUnitEntity> _allies = new List<BaseUnitEntity>();

        /// <param name="willAttackSoon">이번이나 다음 차례에 제자리에서 바로 공격할 생각인가. 아니면 다음 차례에 걸어서 돌아올 수 있는 곳까지 물러선다.</param>
        public static RetreatLimits For(Situation situation, bool willAttackSoon)
        {
            var limits = new RetreatLimits();
            limits.LimitByFamiliar(situation);
            limits.LimitByAllies(situation);

            var weapon = situation.WeaponRange;
            limits.MaxEnemyDistance = weapon.IsScatter ? weapon.MaxRetreatDistance : Math.Max(weapon.MaxRetreatDistance, ShortestLimitTiles);
            if (!willAttackSoon || limits.FavorsAllies)
            {
                float nextMP = CombatAPI.GetNextTurnMP(situation.Unit);
                if (nextMP <= 0f) nextMP = situation.CurrentMP;
                limits.MaxEnemyDistance = Math.Max(limits.MaxEnemyDistance, weapon.EffectiveRange + nextMP);
            }
            return limits;
        }

        /// <summary>사역마나 아군에게서 너무 멀어지는 자리의 감점. 아군이 여럿이면 평균을 낸다.</summary>
        public float GetStrayPenalty(Vector3 position)
        {
            float strayMeters = _familiar.HasValue ? Math.Max(0f, Vector3.Distance(position, _familiar.Value) - _familiarMeters) : 0f;
            if (_allies.Count > 0)
            {
                float total = 0f;
                foreach (var ally in _allies)
                    total += Math.Max(0f, CombatAPI.GetDistanceInTiles(position, ally) - _supportTiles);
                strayMeters += CombatAPI.TilesToMeters(total / _allies.Count);
            }
            return strayMeters * PenaltyPerMeter;
        }

        /// <summary>같은 조건의 탐색 결과를 다시 쓰기 위한 값.</summary>
        public long GetContentHash()
        {
            unchecked
            {
                long hash = 17;
                hash = hash * 31 + (int)(MaxEnemyDistance * 100);
                hash = hash * 31 + (_familiar?.GetHashCode() ?? 0);
                hash = hash * 31 + (int)(_familiarMeters * 100);
                hash = hash * 31 + (FavorsAllies ? 1 : 0);
                hash = hash * 31 + _supportTiles;
                foreach (var ally in _allies) hash = (hash * 31 + ally.GetHashCode()) * 31 + ally.Position.GetHashCode();
                return hash;
            }
        }

        public override string ToString()
            => $"maxEnemy={MaxEnemyDistance:F1}t"
               + (_familiar.HasValue ? $", familiar within {_familiarMeters:F1}m" : "")
               + (_allies.Count > 0 ? $", {_allies.Count} allies within {_supportTiles}t" : "");

        /// <summary>까마귀와 해골은 주인이 능력을 걸 수 있는 거리에 있어야 한다.</summary>
        private void LimitByFamiliar(Situation situation)
        {
            if (!situation.HasFamiliar || situation.Familiar == null) return;
            if (situation.FamiliarType != PetType.ServoskullSwarm && situation.FamiliarType != PetType.Raven) return;
            _familiar = situation.FamiliarPosition;
            _familiarMeters = FamiliarAPI.GetMaxFamiliarAbilityRange(situation.Unit);
        }

        private void LimitByAllies(Situation situation)
        {
            if (RoleDetector.GetEffectiveRole(situation.Unit) != AIRole.Support) return;

            foreach (var ally in situation.CombatantAllies)
                if (ally != null && ally != situation.Unit && ally.IsConscious) _allies.Add(ally);
            if (_allies.Count == 0) return;

            foreach (var fact in situation.Unit.Abilities.RawFacts)
            {
                var ability = fact?.Data;
                if (!HelpsAllyAtRange(ability?.Blueprint, AbilityFacts.Of(ability))) continue;
                if (!CombatAPI.IsAllowedForAI(ability, situation.HPPercent)) continue;

                int range = CombatAPI.GetAbilityRangeInTiles(ability);
                if (range <= TouchTiles) continue;
                FavorsAllies = true;
                if (range < UnlimitedTiles) _supportTiles = Math.Max(_supportTiles, range);
            }
            // 도울 능력이 모두 거리를 가리지 않으면 아군 곁을 지킬 까닭이 없다.
            if (_supportTiles == 0) _allies.Clear();
        }

        private static bool HelpsAllyAtRange(BlueprintAbility blueprint, AbilityFacts facts)
            => blueprint != null && blueprint.Range != AbilityRange.Personal
               && (blueprint.CanTargetFriends || blueprint.CanTargetPoint)
               && facts.HasAny(AbilityFact.AnyAllyHelp)
               && !facts.HasAny(AbilityFact.EnemyDamage | AbilityFact.PetCommand | AbilityFact.TargetsPetOnly);
    }
}
