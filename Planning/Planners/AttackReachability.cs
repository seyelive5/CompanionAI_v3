using System;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components.Patterns;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>공격이 막힌 이유. 이동으로 풀리는 문제인지 호출자가 구분할 때 쓴다.</summary>
    public enum AttackBlockReason
    {
        None,
        HeightDifference,
        PatternTooShort,
        CannotTarget,
        AllyInDanger
    }

    /// <summary>
    /// "이 능력으로 이 적을 칠 수 있는가"의 단일 판정.
    /// 계획에 이동이 들어 있으면 공격은 이동이 끝난 자리에서 나가므로, 현재 위치가 아니라
    /// plannedPosition 기준으로 사거리·시야·아군 안전을 모두 검사한다.
    /// Hittable 재계산과 공격 선택이 같은 판정을 써야 서로 어긋나지 않는다.
    /// </summary>
    public static class AttackReachability
    {
        public static AttackBlockReason Check(
            Situation situation, AbilityData attack, BaseUnitEntity target,
            Vector3? plannedPosition, out string detail)
        {
            detail = null;
            var unit = situation.Unit;

            CustomGridNodeBase plannedNode = null;
            if (plannedPosition.HasValue)
            {
                plannedNode = plannedPosition.Value.GetNearestNodeXZ() as CustomGridNodeBase;
                if (plannedNode == null)
                {
                    detail = "planned position has no grid node";
                    return AttackBlockReason.CannotTarget;
                }
            }
            Vector3 casterPosition = plannedNode != null ? plannedNode.Vector3Position : unit.Position;

            if (CombatAPI.IsPointTargetAbility(attack)
                && !CombatAPI.IsAoEHeightInRange(attack, casterPosition, target.Position))
            {
                detail = "AoE height difference";
                return AttackBlockReason.HeightDifference;
            }

            if (AbilityDatabase.IsDangerousAoE(attack))
            {
                var patternBlock = CheckDangerousPattern(situation, attack, target, casterPosition, out detail);
                if (patternBlock != AttackBlockReason.None) return patternBlock;
            }

            bool canTarget = plannedNode != null
                ? CanTargetFromPlannedNode(unit, attack, target, plannedNode, out detail)
                : CombatAPI.CanUseAbilityOn(attack, new TargetWrapper(target), out detail);
            if (!canTarget) return AttackBlockReason.CannotTarget;

            bool safe = plannedNode != null
                ? CombatHelpers.IsAttackSafeForTargetFromPosition(attack, casterPosition, unit, target, situation.Allies)
                : CombatHelpers.IsAttackSafeForTarget(attack, unit, target, situation.Allies);
            if (safe && AreaImpact.CountAlliesInEchoLine(attack, unit, casterPosition, target, situation.Allies)
                <= AIConfig.GetAoEConfig().MaxPlayerAlliesHit) return AttackBlockReason.None;

            detail = "ally safety";
            return AttackBlockReason.AllyInDanger;
        }

        private static bool CanTargetFromPlannedNode(
            BaseUnitEntity unit, AbilityData attack, BaseUnitEntity target,
            CustomGridNodeBase plannedNode, out string detail)
        {
            // IsRestricted 는 지금 서 있는 자리의 위협 범위와 구역 효과도 포함한다. 이유가 그것뿐이면 이동으로 풀리므로
            // 목적지 기준으로 다시 판정하고, 다른 제한이 걸려 있으면 게임 판정을 그대로 따른다.
            if (attack.IsRestricted && !CombatAPI.IsRestrictedOnlyByPosition(attack))
            {
                detail = "restricted";
                return false;
            }
            if (CombatAPI.IsBlockedWhenThreatened(attack) && CombatAPI.CountThreatsAtNode(unit, plannedNode) > 0)
            {
                detail = "planned position is threatened";
                return false;
            }
            if (CombatAPI.IsBlockedByAreaEffect(attack, plannedNode))
            {
                detail = "area effect at planned position";
                return false;
            }

            if (!CombatAPI.CanTargetFromPosition(attack, plannedNode, target, out detail)) return false;
            if (CombatAPI.IsPointTargetAbility(attack)) return true;

            // 대형 유닛은 CanTargetFromNode 가 거리를 다르게 볼 수 있어 SizeRect 기준 거리로 한 번 더 확인한다.
            float distance = CombatAPI.GetDistanceInTiles(plannedNode.Vector3Position, target);
            float range = CombatAPI.GetAbilityRangeInTiles(attack);
            if (distance <= range) return true;

            detail = $"out of range from planned position ({distance:F1} > {range:F1} tiles)";
            return false;
        }

        /// <summary>
        /// DangerousAoE 는 무기 사거리가 아니라 패턴 길이만큼만 닿고, 유닛 겨냥 검사만으로는
        /// 부채꼴/직선 안의 아군을 놓칠 수 있어 패턴 자체를 따로 검사한다.
        /// </summary>
        private static AttackBlockReason CheckDangerousPattern(
            Situation situation, AbilityData attack, BaseUnitEntity target,
            Vector3 casterPosition, out string detail)
        {
            detail = null;
            var patternInfo = CombatAPI.GetPatternInfo(attack);
            bool hasPattern = patternInfo != null && patternInfo.IsValid;
            bool directional = hasPattern && patternInfo.CanBeDirectional;

            if (directional)
            {
                float distance = CombatAPI.GetDistanceInTiles(casterPosition, target);
                if (distance > patternInfo.Radius)
                {
                    detail = $"pattern too short ({distance:F1} > {patternInfo.Radius:F0} tiles)";
                    return AttackBlockReason.PatternTooShort;
                }
            }

            if (CombatAPI.HitsOnlyEnemies(attack)) return AttackBlockReason.None;

            var aoeConfig = AIConfig.GetAoEConfig();
            float radius = CombatAPI.GetAoERadius(attack);
            if (radius <= 0f && hasPattern) radius = patternInfo.Radius;
            if (radius <= 0f || aoeConfig == null) return AttackBlockReason.None;

            int alliesHit = CountPartyAlliesInPattern(
                situation, attack, target, casterPosition, radius, directional ? patternInfo : null);
            if (alliesHit <= aoeConfig.MaxPlayerAlliesHit) return AttackBlockReason.None;

            detail = $"{alliesHit} allies in pattern (max {aoeConfig.MaxPlayerAlliesHit})";
            return AttackBlockReason.AllyInDanger;
        }

        private static int CountPartyAlliesInPattern(
            Situation situation, AbilityData attack, BaseUnitEntity target, Vector3 casterPosition,
            float radius, CombatAPI.PatternInfo directionalPattern)
        {
            OrientedPatternData nativePattern = default;
            bool nativeReady = false;
            if (SC.UseNativePattern)
            {
                try
                {
                    nativePattern = CombatAPI.GetAffectedNodes(attack, target.Position, casterPosition);
                    nativeReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Planning.Error(ex, $"[AttackReachability] Pattern computation failed for {attack.Name}");
                }
            }

            Vector3 direction = (target.Position - casterPosition).normalized;
            int count = 0;
            for (int i = 0; i < situation.Allies.Count; i++)
            {
                var ally = situation.Allies[i];
                if (ally == null || ally == situation.Unit || !ally.IsConscious || !ally.IsInPlayerParty) continue;

                bool inPattern;
                if (nativeReady)
                    inPattern = OccupiesPattern(ally, nativePattern);
                else if (directionalPattern != null)
                    inPattern = CombatAPI.IsUnitInDirectionalAoERange(
                        casterPosition, direction, ally, radius,
                        directionalPattern.Angle > 0 ? directionalPattern.Angle : 90f,
                        directionalPattern.Type ?? Kingmaker.Blueprints.PatternType.Cone);
                else
                    inPattern = CombatAPI.IsUnitInAoERange(attack, target.Position, ally, radius);

                if (inPattern) count++;
            }
            return count;
        }

        private static bool OccupiesPattern(BaseUnitEntity unit, OrientedPatternData pattern)
        {
            foreach (var node in unit.GetOccupiedNodes())
            {
                if (node != null && pattern.Contains(node)) return true;
            }
            return false;
        }
    }
}
