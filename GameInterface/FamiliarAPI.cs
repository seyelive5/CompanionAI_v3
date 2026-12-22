using System;
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.UnitLogic.Parts;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 오버시어 사역마 조회 API
    /// - 사역마 감지 및 정보 조회
    /// - 4타일 반경 규칙 지원
    /// </summary>
    public static class FamiliarAPI
    {
        #region Familiar Detection

        /// <summary>
        /// 유닛이 사역마를 소유하고 있는지 확인
        /// </summary>
        public static bool HasFamiliar(BaseUnitEntity unit)
        {
            if (unit == null) return false;

            try
            {
                // IsMaster 속성 확인 (UnitPartPetOwner 존재 여부)
                return unit.IsMaster;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarAPI] HasFamiliar error");
                return false;
            }
        }

        /// <summary>
        /// 유닛의 사역마 가져오기
        /// </summary>
        public static BaseUnitEntity GetFamiliar(BaseUnitEntity unit)
        {
            if (unit == null) return null;

            try
            {
                var petOwner = unit.GetOptional<UnitPartPetOwner>();
                return petOwner?.PetUnit;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarAPI] GetFamiliar error");
                return null;
            }
        }

        /// <summary>
        /// 사역마 타입 가져오기
        /// </summary>
        public static PetType? GetFamiliarType(BaseUnitEntity unit)
        {
            if (unit == null) return null;

            try
            {
                var petOwner = unit.GetOptional<UnitPartPetOwner>();
                if (petOwner == null || petOwner.PetUnit == null)
                    return null;

                return petOwner.PetType;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarAPI] GetFamiliarType error");
                return null;
            }
        }

        /// <summary>
        /// 이 유닛이 사역마인지 확인 (Master가 있으면 사역마)
        /// </summary>
        public static bool IsFamiliar(BaseUnitEntity unit)
        {
            if (unit == null) return false;

            try
            {
                return unit.IsPet;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarAPI] IsFamiliar error");
                return false;
            }
        }

        /// <summary>
        /// 사역마의 주인(Master) 가져오기
        /// </summary>
        public static BaseUnitEntity GetMaster(BaseUnitEntity familiar)
        {
            if (familiar == null) return null;

            try
            {
                return familiar.Master;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[FamiliarAPI] GetMaster error");
                return null;
            }
        }

        /// <summary>
        /// 사역마의 현재 위치 가져오기
        /// </summary>
        public static Vector3 GetFamiliarPosition(BaseUnitEntity master)
        {
            var familiar = GetFamiliar(master);
            if (familiar == null)
                return master?.Position ?? Vector3.zero;

            return familiar.Position;
        }

        #endregion

        #region Radius Calculations (4-Tile Rule)

        /// <summary>
        /// 지정 위치에서 반경 내 아군 수 계산
        /// </summary>
        public static int CountAlliesInRadius(Vector3 position, float radiusTiles, List<BaseUnitEntity> allies)
        {
            if (allies == null) return 0;

            float radiusMeters = radiusTiles * CombatAPI.GridCellSize;  // 타일 → 미터 변환
            int count = 0;

            foreach (var ally in allies)
            {
                if (ally == null || !ally.IsConscious) continue;
                if (IsFamiliar(ally)) continue;  // 사역마 제외

                float distance = Vector3.Distance(position, ally.Position);
                if (distance <= radiusMeters)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// 지정 위치에서 반경 내 적 수 계산
        /// </summary>
        public static int CountEnemiesInRadius(Vector3 position, float radiusTiles, List<BaseUnitEntity> enemies)
        {
            if (enemies == null) return 0;

            float radiusMeters = radiusTiles * CombatAPI.GridCellSize;
            int count = 0;

            foreach (var enemy in enemies)
            {
                if (enemy == null || !enemy.IsConscious) continue;

                float distance = Vector3.Distance(position, enemy.Position);
                if (distance <= radiusMeters)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// 반경 내 적 목록 가져오기
        /// </summary>
        public static List<BaseUnitEntity> GetEnemiesInRadius(Vector3 position, float radiusTiles, List<BaseUnitEntity> enemies)
        {
            var result = new List<BaseUnitEntity>();
            if (enemies == null) return result;

            float radiusMeters = radiusTiles * CombatAPI.GridCellSize;

            foreach (var enemy in enemies)
            {
                if (enemy == null || !enemy.IsConscious) continue;

                float distance = Vector3.Distance(position, enemy.Position);
                if (distance <= radiusMeters)
                    result.Add(enemy);
            }

            return result;
        }

        #endregion

        #region Familiar Type Helpers

        /// <summary>
        /// 사역마 타입 이름 (디버그용)
        /// </summary>
        public static string GetFamiliarTypeName(PetType? type)
        {
            if (!type.HasValue) return "None";

            return type.Value switch
            {
                PetType.ServoskullSwarm => "Servo-Skull Swarm",
                PetType.Raven => "Psyber-Raven",
                PetType.Mastiff => "Cyber-Mastiff",
                PetType.Eagle => "Cyber-Eagle",
                PetType.Servitor => "Servitor",
                _ => type.Value.ToString()
            };
        }

        #endregion

        #region Ranges

        /// <summary>
        /// 재배치로 한 번에 갈 수 있는 거리 (타일). 명령은 주인이 내리지만 거리는 사역마가 가진 이동 능력이 정한다.
        /// 게임은 칸 단위로 재므로 경계에서 거절되지 않게 한 칸을 뺀다. 이동 능력이 없으면 0.
        /// </summary>
        public static int GetRelocateRangeTiles(BaseUnitEntity familiar)
        {
            var facts = familiar?.Abilities?.RawFacts;
            if (facts == null) return 0;
            foreach (var fact in facts)
            {
                if (RelocateSupportGuids.Contains(fact.Blueprint?.AssetGuid?.ToString()))
                    return Math.Max(0, fact.Data.RangeCells - 1);
            }
            return 0;
        }

        private static readonly HashSet<string> RelocateSupportGuids = new HashSet<string>
        {
            "1300cf8d118b4910a4f93770ffa1b827",  // 까마귀
            "517b1451079843a2b88df9e52ea66a96",  // 서보스컬
        };

        /// <summary>
        /// 주인이 사역마에게 능력을 쓸 수 있는 거리 (미터). 주인의 이동·후퇴가 이 안에 머물게 한다.
        /// 사거리 제한이 없는 명령은 거리를 정하지 못하므로 뺀다.
        /// </summary>
        public static float GetMaxFamiliarAbilityRange(BaseUnitEntity master)
        {
            const float DefaultMeters = 15f;
            const float MaxMeters = 20f;
            const int UnlimitedTiles = 50;

            var type = GetFamiliarType(master);
            var facts = master?.Abilities?.RawFacts;
            if (type == null || facts == null) return DefaultMeters;

            bool relays = type == PetType.Raven || type == PetType.ServoskullSwarm;
            int longest = 0;
            foreach (var fact in facts)
            {
                var command = FamiliarAbilities.Get(fact.Data);
                bool counts = command != FamiliarCommand.None && command != FamiliarCommand.Reactivate;
                if (!counts && !(relays && FamiliarRelay.IsRelayable(fact.Data))) continue;

                int range = CombatAPI.GetAbilityRangeInTiles(fact.Data);
                if (range < UnlimitedTiles) longest = Math.Max(longest, range);
            }

            float meters = CombatAPI.TilesToMeters(longest);
            return meters < 5f ? DefaultMeters : Math.Min(meters, MaxMeters);
        }

        #endregion
    }
}
