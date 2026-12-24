using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components.ProjectileAttack;
using Kingmaker.Utility;
using UnityEngine;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 단발 사격이 표적을 지나 계속 날아가는 길.
    /// 게임의 단발탄은 표적에서 멈추지 않는다. 뚫고 나가거나 빗나가면 사거리 끝까지 뒤에 선 유닛을 차례로 맞힌다.
    /// 공격 범위 무늬가 없는 공격이라 범위 기반 아군 검사로는 잡히지 않는다.
    /// </summary>
    internal static class ShotLine
    {
        /// <summary>표적 옆에서 사선과 이만큼 벗어난 아군은 칸을 계산하지 않고 제외한다. 큰 유닛의 몸통까지 넉넉히 잡은 값.</summary>
        private const float CandidateHalfWidthTiles = 3f;

        /// <summary>from 에서 target 을 쏠 때 표적 뒤에서 맞을 수 있는 파티원 수.</summary>
        public static int CountAlliesBehindTarget(
            AbilityData shot, Vector3 from, BaseUnitEntity caster, MechanicEntity target, List<BaseUnitEntity> allies)
            => allies == null || !FliesOn(shot) ? 0
                : CountHit(shot, from, target, FindCandidates(from, caster, target, allies, CombatAPI.TilesToMeters(shot.RangeCells)));

        /// <summary>from 에서 target 을 쏜 탄이 그 뒤의 unit 까지 맞힐 수 있는가.</summary>
        public static bool PassesThrough(AbilityData shot, Vector3 from, MechanicEntity target, BaseUnitEntity unit)
            => FliesOn(shot) && CountHit(shot, from, target, new List<BaseUnitEntity> { unit }) > 0;

        private static bool FliesOn(AbilityData shot) => shot.Weapon != null && shot.IsSingleShot && !shot.IsMelee;

        private static int CountHit(AbilityData shot, Vector3 from, MechanicEntity target, List<BaseUnitEntity> candidates)
        {
            if (candidates == null) return 0;

            var fromNode = shot.GetBestShootingPosition(from.GetNearestNodeXZUnwalkable(), new TargetWrapper(target));
            if (fromNode == null) return 0;
            var line = AbilityProjectileAttack.CollectNodes(fromNode, target, shot.RangeCells);
            if (line.To == null || line.To == fromNode) return 0;

            float stepHeight = AbilityProjectileAttackLineHelper.GetStepHeightBetweenCells(fromNode, line.To);
            var cells = new HashSet<CustomGridNodeBase>();
            foreach (var node in line.Nodes) cells.Add(node);

            int hit = 0;
            foreach (var ally in candidates)
            {
                foreach (var cell in ally.GetOccupiedNodes())
                {
                    if (!cells.Contains(cell) || !AbilityProjectileAttackLineHelper.IsNodeAffected(shot, fromNode, cell, stepHeight)) continue;
                    hit++;
                    break;
                }
            }
            return hit;
        }

        private static List<BaseUnitEntity> FindCandidates(
            Vector3 from, BaseUnitEntity caster, MechanicEntity target, List<BaseUnitEntity> allies, float range)
        {
            var path = target.Position - from;
            path.y = 0f;
            float length = path.magnitude;
            if (length < 0.01f) return null;
            var direction = path / length;
            float halfWidth = CombatAPI.TilesToMeters(CandidateHalfWidthTiles);

            List<BaseUnitEntity> candidates = null;
            foreach (var ally in allies)
            {
                if (ally == null || ally == caster || ally == target || !ally.IsConscious || !ally.IsInPlayerParty) continue;
                var offset = ally.Position - from;
                offset.y = 0f;
                float forward = Vector3.Dot(offset, direction);
                if (forward < Mathf.Max(0f, length - halfWidth) || forward > range + halfWidth) continue;
                // 총을 내미는 칸과 겨냥하는 칸은 여기 쓴 두 점과 조금 다르고, 그 차이는 표적 너머로 갈수록 벌어진다.
                if (Vector3.Cross(direction, offset).magnitude > halfWidth * Mathf.Max(1f, forward / length)) continue;
                if (CombatAPI.IsImmuneToFriendlyFire(ally)) continue;
                (candidates = candidates ?? new List<BaseUnitEntity>()).Add(ally);
            }
            return candidates;
        }
    }
}
