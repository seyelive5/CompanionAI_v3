using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>유닛이 아닌 구조물을 공격할 때의 능력 고르기, 피해 예측, 아군 안전 판정.</summary>
    public static class StructureAttack
    {
        /// <summary>구조물을 겨냥해 쓸 만한 무기 공격인가. 돌진, 궁극기, 지점을 겨냥하는 광역기는 뺀다.</summary>
        public static bool IsSuitable(AbilityData ability)
            => ability?.Weapon != null && !ability.Blueprint.CanTargetSelf
               && !AbilityDatabase.IsGapCloser(ability) && !CombatAPI.IsUltimateAbility(ability)
               && !CombatAPI.IsPointTargetAbility(ability) && !AbilityDatabase.IsDangerousAoE(ability);

        /// <summary>한 번 공격했을 때의 피해. 게임의 예측은 한 발 기준이라 연사 횟수를 곱한다.</summary>
        public static (int Min, int Max) PredictDamage(AbilityData ability, DestructibleEntity structure)
        {
            try
            {
                var prediction = ability.GetDamagePrediction(structure, ability.Caster.Position, null);
                if (prediction == null) return (0, 0);
                int shots = CombatAPI.IsBurstAttack(ability) ? Math.Max(1, ability.BurstAttacksCount) : 1;
                return (prediction.MinDamage * shots, prediction.MaxDamage * shots);
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[StructureAttack] Damage prediction failed: {ability?.Name}");
                return (0, 0);
            }
        }

        /// <summary>from 에서 구조물을 쏴도 아군이 맞지 않는가.</summary>
        public static bool IsSafe(
            AbilityData ability, Vector3 from, BaseUnitEntity caster, DestructibleEntity structure, List<BaseUnitEntity> allies)
        {
            var settings = ModSettings.Instance?.GetOrCreateSettings(caster.UniqueId);
            if (settings != null && !settings.AvoidFriendlyFire) return true;
            if (allies == null) return true;
            int allowed = AIConfig.GetAoEConfig().MaxPlayerAlliesHit;
            if (AugmentSpill.CountAlliesAroundCaster(ability, caster, from, allies) > allowed) return false;
            if (CombatAPI.HitsOnlyEnemies(ability)) return true;

            // 구조물의 Position 은 높이가 빠져 있어 층이 있는 맵에서 거리가 어긋난다. 서 있는 칸을 쓴다.
            var center = structure.CurrentUnwalkableNode.Vector3Position;
            if (CountInPattern(ability, from, caster, structure, allies) > allowed) return false;
            if (ShotLine.CountAlliesBehindTarget(ability, from, caster, structure, allies) > allowed) return false;
            if (CombatAPI.IsScatterAttack(ability) && !CombatAPI.IsBurstAttack(ability)
                && AoESafetyChecker.FindAllyInScatterLane(from, center, caster, structure, allies) != null) return false;
            return !ChainsToAlly(ability, center, caster, allies);
        }

        private static int CountInPattern(
            AbilityData ability, Vector3 from, BaseUnitEntity caster, DestructibleEntity structure, List<BaseUnitEntity> allies)
        {
            var cells = new HashSet<CustomGridNodeBase>();
            foreach (var node in CombatAPI.GetAffectedNodes(ability, new TargetWrapper(structure), from).Nodes) cells.Add(node);
            if (cells.Count == 0) return 0;

            return Core.CollectionHelper.CountWhere(allies, a => a != null && a != caster && a.IsConscious && a.IsInPlayerParty
                && !CombatAPI.IsImmuneToFriendlyFire(a) && a.GetOccupiedNodes().Any(cells.Contains));
        }

        /// <summary>전격 무기나 증강의 전류는 맞은 자리에서 가까운 대상으로 옮겨붙는다.</summary>
        private static bool ChainsToAlly(AbilityData ability, Vector3 center, BaseUnitEntity caster, List<BaseUnitEntity> allies)
        {
            if (!CombatAPI.TryGetOnHitChain(ability, out var chain) || !CombatAPI.MayChainToAllies(chain, caster)) return false;

            return Core.CollectionHelper.Any(allies, a => a != null && a.IsConscious && a.IsInPlayerParty
                && CombatAPI.IsHurtByChain(chain, a) && CombatAPI.GetDistanceInTiles(center, a) <= chain.Radius);
        }
    }
}
