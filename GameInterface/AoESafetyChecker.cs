using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;                              // Game.Instance (Arc chain simulation)
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem;                 // EntityHelper.DistanceToInCells
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Abilities.Components.Patterns;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Settings;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// ★ v3.1.16: AOE 안전성 검증 - 게임 AI 로직 기반
    /// </summary>
    public static class AoESafetyChecker
    {
        /// <summary>
        /// AOE 위치 평가 결과
        /// </summary>
        public class AoEScore
        {
            public Vector3 Position { get; set; }
            public float Score { get; set; }
            public int EnemiesHit { get; set; }
            public int AlliesHit { get; set; }
            public bool IsSafe { get; set; }
            public List<BaseUnitEntity> AffectedUnits { get; set; } = new List<BaseUnitEntity>();

            /// <summary>이 평가가 겨냥한 적. 방향이 바뀌면 맞는 유닛도 달라지므로 시전 대상은 반드시 이 유닛이어야 한다.</summary>
            public BaseUnitEntity PrimaryTarget { get; set; }
        }

        /// <summary>
        /// AOE 위치의 안전성과 효율성 평가
        /// 게임의 AOETargetSelector 스코어링 로직 기반
        /// ★ v3.5.76: 설정 기반 페널티 적용
        /// </summary>
        public static AoEScore EvaluateAoEPosition(
            AbilityData ability,
            BaseUnitEntity caster,
            Vector3 targetPosition,
            List<BaseUnitEntity> allUnits,
            int minEnemiesRequired = 0,
            Vector3? casterPosition = null)
        {
            var score = new AoEScore { Position = targetPosition, IsSafe = true };

            float aoERadius = CombatAPI.GetAoERadius(ability);
            if (aoERadius <= 0) aoERadius = 3f;

            // 시전자가 자기 AoE 폭발 반경 안에 들어가는 위치는 거부(수류탄 자해 방지).
            // 이동 후 시전(move-then-AoE)에서는 이동할 목적지(casterPosition)에서 판정해야 한다.
            // casterPosition 이 null 이면 현재 위치 — 예전엔 항상 현재 위치로만 판정해 이동 후 자해를 놓쳤다.
            if (caster != null)
            {
                Vector3 casterPos = casterPosition ?? caster.Position;
                float casterDist = CombatAPI.MetersToTiles(Vector3.Distance(targetPosition, casterPos));
                if (casterDist <= aoERadius && !CombatAPI.HitsOnlyEnemies(ability))
                {
                    score.IsSafe = false;
                    score.Score = float.MinValue;
                    Log.Engine.Debug($"[AoESafety] Position rejected: caster within own AoE ({casterDist:F1} tiles, radius {aoERadius:F1})");
                    return score;
                }
            }

            var aoeConfig = AIConfig.GetAoEConfig();
            float HIT_SCORE = SC.AoEEnemyHitScore;

            float totalScore = 0f;
            int playerPartyAlliesHit = 0;

            // ★ v3.112.0: Phase E.1 — game-native OrientedPatternData 경로
            OrientedPatternData nativePattern = default;
            bool nativePatternReady = false;
            if (SC.UseNativePattern && ability != null)
            {
                try
                {
                    nativePattern = CombatAPI.GetAffectedNodes(ability, targetPosition, caster.Position);
                    nativePatternReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Engine.Warn($"[AoESafety][Native] EvalAoE precompute failed for {ability.Name}: {ex.Message}");
                }
            }

            bool hitsOnlyEnemies = caster != null && CombatAPI.HitsOnlyEnemies(ability);
            foreach (var unit in allUnits)
            {
                if (unit == null || !unit.IsConscious) continue;
                if (hitsOnlyEnemies && !caster.IsEnemy(unit)) continue;

                bool inRange;
                if (nativePatternReady)
                {
                    inRange = false;
                    foreach (var occ in unit.GetOccupiedNodes())
                    {
                        if (occ != null && nativePattern.Contains(occ)) { inRange = true; break; }
                    }
                }
                else
                {
                    // ★ v3.6.10: 2D 거리 + 높이 체크 (Circle/Directional 패턴별 높이 임계값 적용)
                    inRange = CombatAPI.IsUnitInAoERange(ability, targetPosition, unit, aoERadius);
                }
                if (!inRange) continue;

                // 거리 보너스 계산용 2D 거리
                float dist = CombatAPI.MetersToTiles(Vector3.Distance(targetPosition, unit.Position));

                score.AffectedUnits.Add(unit);
                float distanceBonus = HIT_SCORE - dist * dist;

                try
                {
                    if (caster.CombatGroup.IsEnemy(unit))
                    {
                        if (CombatAPI.IsWastedOn(ability, unit, caster)) continue;
                        // 적: +점수
                        score.EnemiesHit++;
                        totalScore += distanceBonus;
                    }
                    else if (caster.CombatGroup.IsAlly(unit))
                    {
                        // 아군 체크
                        score.AlliesHit++;

                        if (!caster.IsPlayerEnemy && unit.IsInPlayerParty)
                        {
                            playerPartyAlliesHit++;

                            if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
                            {
                                score.IsSafe = false;
                                score.Score = float.MinValue;
                                Log.Engine.Debug($"[AOE] Too many player allies ({playerPartyAlliesHit} > {aoeConfig.MaxPlayerAlliesHit}) - rejected");
                                return score;
                            }

                            totalScore -= SC.AoEPlayerAllyPenaltyMult * HIT_SCORE;
                            Log.Engine.Debug($"[AOE] Player party ally in range: {unit.CharacterName} - penalty {SC.AoEPlayerAllyPenaltyMult}x applied");
                            continue;  // NPC 페널티 중복 적용 방지
                        }

                        // NPC 아군 페널티
                        totalScore -= SC.AoENpcAllyPenaltyMult * HIT_SCORE;
                    }
                    else if (unit == caster)
                    {
                        // 캐스터 자신 페널티
                        totalScore -= SC.AoECasterSelfPenaltyMult * HIT_SCORE;
                        score.AlliesHit++;
                    }
                }
                catch (Exception ex)
                {
                    // ★ v3.30.0: 피아 구분 실패 시 아군으로 간주 (안전 우선)
                    // 이전: 적으로 간주하여 AoE 보너스 → 분류 실패한 아군 피격 위험
                    Log.Engine.Info($"[AoESafetyChecker] ★ Classification FAILED: {unit?.CharacterName}: {ex.Message}");
                    score.AlliesHit++;
                    // ★ Fix 4: Classification failure also counts toward MaxPlayerAlliesHit hard reject
                    playerPartyAlliesHit++;
                    if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
                    {
                        score.IsSafe = false;
                        score.Score = float.MinValue;
                        Log.Engine.Debug($"[AOE] Classification-failed unit counted as ally, too many ({playerPartyAlliesHit} > {aoeConfig.MaxPlayerAlliesHit}) - rejected");
                        return score;
                    }
                    totalScore -= SC.AoEPlayerAllyPenaltyMult * HIT_SCORE;
                }
            }

            // ★ Fix 4: Final hard reject if MaxPlayerAlliesHit exceeded (belt-and-suspenders check)
            if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
            {
                score.IsSafe = false;
                score.Score = float.MinValue;
                Log.Engine.Debug($"[AOE] Final check: too many player allies ({playerPartyAlliesHit} > {aoeConfig.MaxPlayerAlliesHit}) - rejected");
                return score;
            }

            score.Score = totalScore;

            // ★ v3.5.76: minEnemiesRequired 파라미터 활용 (0이면 기본값 2)
            int effectiveMinEnemies = minEnemiesRequired > 0 ? minEnemiesRequired : 2;
            score.IsSafe = score.IsSafe && totalScore > 0 && score.EnemiesHit >= effectiveMinEnemies;

            return score;
        }

        /// <summary>
        /// 최적의 AOE 시전 위치 찾기
        /// </summary>
        public static AoEScore FindBestAoEPosition(
            AbilityData ability,
            BaseUnitEntity caster,
            List<BaseUnitEntity> enemies,
            List<BaseUnitEntity> allies,
            int minEnemiesRequired = 2)
        {
            if (enemies == null || enemies.Count < minEnemiesRequired)
                return null;

            var allUnits = new List<BaseUnitEntity>();
            allUnits.AddRange(enemies.Where(e => e != null));
            if (allies != null) allUnits.AddRange(allies.Where(a => a != null));
            allUnits.Add(caster);

            float aoERadius = CombatAPI.GetAoERadius(ability);
            // ★ v3.5.98: 타일 단위 사용
            float abilityRange = CombatAPI.GetAbilityRangeInTiles(ability);

            var candidates = new List<AoEScore>();

            // 전략 1: 각 적 위치 중심
            foreach (var enemy in enemies)
            {
                if (enemy == null || !enemy.IsConscious) continue;

                // ★ v3.5.98: 타일 단위로 변환
                float distToCaster = CombatAPI.MetersToTiles(Vector3.Distance(caster.Position, enemy.Position));
                if (distToCaster > abilityRange) continue;

                var score = EvaluateAoEPosition(ability, caster, enemy.Position, allUnits);
                if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                    candidates.Add(score);
            }

            // 전략 2: 적 2명 중간점
            for (int i = 0; i < enemies.Count; i++)
            {
                for (int j = i + 1; j < enemies.Count; j++)
                {
                    var e1 = enemies[i];
                    var e2 = enemies[j];
                    if (e1 == null || e2 == null || !e1.IsConscious || !e2.IsConscious) continue;

                    Vector3 center = (e1.Position + e2.Position) / 2f;
                    // ★ v3.5.98: 타일 단위로 변환
                    float distToCaster = CombatAPI.MetersToTiles(Vector3.Distance(caster.Position, center));
                    if (distToCaster > abilityRange) continue;

                    // ★ v3.7.64: BattlefieldGrid Walkable 체크 (중간점이 장애물 안인지)
                    if (Analysis.BattlefieldGrid.Instance.IsValid && !Analysis.BattlefieldGrid.Instance.IsWalkable(center))
                        continue;

                    var score = EvaluateAoEPosition(ability, caster, center, allUnits);
                    if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                        candidates.Add(score);
                }
            }

            // 최고 점수 선택
            return candidates
                .OrderByDescending(c => c.Score)
                .FirstOrDefault();
        }

        /// <summary>
        /// ★ v3.9.08: 가상 위치에서 최적 Circle AoE 타겟 위치 탐색
        /// AoE 재배치용: 시전자가 fromPosition에 있다고 가정하고 사거리 체크
        /// 기존 FindBestAoEPosition()과 동일하되 caster.Position → fromPosition
        /// </summary>
        public static AoEScore FindBestAoEPositionFromPosition(
            AbilityData ability,
            BaseUnitEntity caster,
            Vector3 fromPosition,
            List<BaseUnitEntity> enemies,
            List<BaseUnitEntity> allies,
            int minEnemiesRequired = 2)
        {
            if (enemies == null || enemies.Count < minEnemiesRequired)
                return null;

            var allUnits = new List<BaseUnitEntity>();
            allUnits.AddRange(enemies.Where(e => e != null));
            if (allies != null) allUnits.AddRange(allies.Where(a => a != null));
            allUnits.Add(caster);

            float aoERadius = CombatAPI.GetAoERadius(ability);
            float abilityRange = CombatAPI.GetAbilityRangeInTiles(ability);

            var candidates = new List<AoEScore>();

            // 전략 1: 각 적 위치 중심
            foreach (var enemy in enemies)
            {
                if (enemy == null || !enemy.IsConscious) continue;

                // ★ v3.9.08: fromPosition에서 사거리 체크 (caster.Position 대신)
                float distFromPos = CombatAPI.MetersToTiles(Vector3.Distance(fromPosition, enemy.Position));
                if (distFromPos > abilityRange) continue;

                // 자기 폭발 판정도 fromPosition(이동 목적지) 기준으로 — caster 현재 위치가 아님
                var score = EvaluateAoEPosition(ability, caster, enemy.Position, allUnits, casterPosition: fromPosition);
                if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                    candidates.Add(score);
            }

            // 전략 2: 적 2명 중간점
            for (int i = 0; i < enemies.Count; i++)
            {
                for (int j = i + 1; j < enemies.Count; j++)
                {
                    var e1 = enemies[i];
                    var e2 = enemies[j];
                    if (e1 == null || e2 == null || !e1.IsConscious || !e2.IsConscious) continue;

                    Vector3 center = (e1.Position + e2.Position) / 2f;
                    // ★ v3.9.08: fromPosition에서 사거리 체크
                    float distFromPos = CombatAPI.MetersToTiles(Vector3.Distance(fromPosition, center));
                    if (distFromPos > abilityRange) continue;

                    if (Analysis.BattlefieldGrid.Instance.IsValid && !Analysis.BattlefieldGrid.Instance.IsWalkable(center))
                        continue;

                    // 자기 폭발 판정도 fromPosition(이동 목적지) 기준으로
                    var score = EvaluateAoEPosition(ability, caster, center, allUnits, casterPosition: fromPosition);
                    if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                        candidates.Add(score);
                }
            }

            return candidates
                .OrderByDescending(c => c.Score)
                .FirstOrDefault();
        }

        /// <summary>
        /// ★ v3.5.76: 간단한 AOE 안전성 체크 - 설정 기반
        /// 아군 피격 허용 수는 설정으로 제어
        /// </summary>
        public static bool IsAoESafe(
            AbilityData ability,
            BaseUnitEntity caster,
            Vector3 targetPosition,
            List<BaseUnitEntity> allies)
        {
            // ★ v3.8.64: AvoidFriendlyFire 설정 반영
            try
            {
                var settings = ModSettings.Instance?.GetOrCreateSettings(caster.UniqueId);
                if (settings != null && !settings.AvoidFriendlyFire)
                    return true;  // 사용자가 아군 피격 방지 비활성화
            }
            catch { }

            float aoERadius = CombatAPI.GetAoERadius(ability);
            if (aoERadius <= 0) return true;

            if (allies == null) return true;
            if (CombatAPI.HitsOnlyEnemies(ability)) return true;

            // ★ v3.5.76: 설정에서 최대 허용 수 로드
            var aoeConfig = AIConfig.GetAoEConfig();
            int playerPartyAlliesInRange = 0;

            // ★ v3.112.0: Phase E.1 — game-native OrientedPatternData 경로
            OrientedPatternData nativePattern = default;
            bool nativePatternReady = false;
            if (SC.UseNativePattern && ability != null)
            {
                try
                {
                    nativePattern = CombatAPI.GetAffectedNodes(ability, targetPosition, caster.Position);
                    nativePatternReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Engine.Warn($"[AoESafety][Native] IsAoESafe precompute failed for {ability.Name}: {ex.Message}");
                }
            }

            foreach (var ally in allies)
            {
                if (ally == null || !ally.IsConscious) continue;

                bool inRange;
                if (nativePatternReady)
                {
                    inRange = false;
                    foreach (var occ in ally.GetOccupiedNodes())
                    {
                        if (occ != null && nativePattern.Contains(occ)) { inRange = true; break; }
                    }
                }
                else
                {
                    // ★ v3.6.10: 2D 거리 + 높이 체크 (legacy 폴백)
                    inRange = CombatAPI.IsUnitInAoERange(ability, targetPosition, ally, aoERadius);
                }
                if (!inRange) continue;

                try
                {
                    if (!caster.IsPlayerEnemy && ally.IsInPlayerParty)
                    {
                        playerPartyAlliesInRange++;

                        // ★ v3.5.76: 설정된 최대 수 초과 시 거부
                        if (playerPartyAlliesInRange > aoeConfig.MaxPlayerAlliesHit)
                            return false;
                    }
                }
                // intentional: IsAoESafe 의 ally 루프, IsPlayerEnemy/IsInPlayerParty 의 transient null/race 흡수
                catch (Exception ex) { Log.Engine.Debug($"[AoESafety] {ex.Message}"); }
            }

            // 설정된 수 이하는 허용 (EvaluateAoEPosition에서 페널티로 처리)
            return true;
        }

        /// <summary>
        /// ★ v3.8.45: 유닛 타겟 능력의 아군 안전 체크
        /// ★ v3.8.70: 위치 기반 오버로드로 위임
        /// </summary>
        public static bool IsAoESafeForUnitTarget(
            AbilityData ability,
            BaseUnitEntity caster,
            BaseUnitEntity target,
            List<BaseUnitEntity> allies)
        {
            // ★ v3.8.70: 위치 기반 오버로드로 위임
            return IsAoESafeForUnitTargetFromPosition(ability, caster.Position, caster, target, allies);
        }

        /// <summary>
        /// ★ v3.8.70: 지정된 위치에서 타겟 공격 시 아군 scatter/AOE 안전 체크
        /// 이동 후보 위치 평가에 사용 (CountHittableEnemiesFromPosition 등)
        /// ★ v3.8.64: 게임 검증 — GridPatterns.CalcScatterShot 기반
        /// </summary>
        public static bool IsAoESafeForUnitTargetFromPosition(
            AbilityData ability,
            Vector3 fromPosition,
            BaseUnitEntity casterEntity,
            BaseUnitEntity target,
            List<BaseUnitEntity> allies,
            OrientedPatternData? knownPattern = null,  // 호출자가 이미 구한 패턴이 있으면 다시 계산하지 않는다
            bool logBlocked = true)
        {
            // ★ v3.8.64: AvoidFriendlyFire 설정 반영
            try
            {
                var settings = ModSettings.Instance?.GetOrCreateSettings(casterEntity.UniqueId);
                if (settings != null && !settings.AvoidFriendlyFire)
                    return true;  // 사용자가 아군 피격 방지 비활성화
            }
            catch { }

            if (!IsImpactSafe(ability, fromPosition, casterEntity, target, allies, knownPattern, logBlocked)) return false;

            // 무기 공격을 대신 실행하는 능력(현상금 청구 등)은 실제로 나가는 무기 공격도 따로 본다.
            // 근접 공격을 싣는 능력은 순간이동 뒤에 베는 것이라 지금 자리 기준으로 판정할 수 없다.
            var delivered = CombatAPI.FindDeliveredWeaponAttack(ability, casterEntity);
            return delivered == null || delivered.IsMelee
                || IsImpactSafe(delivered, fromPosition, casterEntity, target, allies, null, logBlocked);
        }

        private static bool IsImpactSafe(
            AbilityData ability,
            Vector3 fromPosition,
            BaseUnitEntity casterEntity,
            BaseUnitEntity target,
            List<BaseUnitEntity> allies,
            OrientedPatternData? knownPattern,
            bool logBlocked)
        {
            // AOE 반경 결정: GetAoERadius → GetPatternInfo 폴백
            float aoERadius = CombatAPI.GetAoERadius(ability);
            if (aoERadius <= 0)
            {
                var patternInfo = CombatAPI.GetPatternInfo(ability);
                if (patternInfo != null && patternInfo.IsValid)
                    aoERadius = patternInfo.Radius;
            }

            var bpInfo = BlueprintCache.GetOrCache(ability);
            bool hasScatterDanger = CombatAPI.IsScatterAttack(ability);
            // ★ v3.8.88: ControlledScatter는 아군 자동 회피 보장 (게임 엔진: 아군 만나면 해당 레이 전체 AutoMiss)
            if (hasScatterDanger && (bpInfo?.ControlledScatter ?? false))
                hasScatterDanger = false;

            // ★ v3.9.24: 체인 능력 안전 체크 — aoERadius=0이어도 체인 전파로 아군 피격 가능
            // AbilityDeliverChain 컴포넌트를 동적 감지하여 GUID 하드코딩 불필요
            // ★ v3.117.7: Burst 도 ability.GetPattern() 으로 산란 영역 반환 → chain check 로 빠지지 않게
            //   기존 가드는 burst 케이스를 chain check 로 잘못 분류했음 (burst 는 chain 능력 아님 → 항상 safe 반환).
            //   game ScatterShotTargetSelector.IsScatterShotRisky 와 동등한 검사를 native pattern 으로 수행.
            bool isBurstForGate = CombatAPI.IsBurstAttack(ability);
            if (aoERadius <= 0 && !hasScatterDanger && !isBurstForGate)
            {
                return IsShotLineSafe(ability, fromPosition, casterEntity, target, allies, logBlocked)
                    && IsChainAbilitySafeForTarget(ability, target, casterEntity, allies);
            }

            if (CombatAPI.HitsOnlyEnemies(ability)) return true;

            // ★ v3.8.65: 게임 검증 — 스캐터 레이 사거리 제한
            int scatterRange = hasScatterDanger ? CombatAPI.GetAbilityRangeInTiles(ability) : 0;
            if (allies == null) return true;

            // v3.117.26: Conservative line-of-fire 검사 — *pure scatter* (burst 동반 안 함) 만 적용.
            //   배경: v3.117.25 가 hasScatterDanger 로 게이트 했으나 Argenta 점사 사격이 burst+scatter 조합
            //   이라 차단 동일. Native pattern (v3.117.7 GetAffectedNodes) 이 burst 의 primary line 정확히
            //   산출 → burst 동반 능력은 native pattern 만으로 충분 (scatter overshoot 가 primary line 외부로
            //   크게 안 벗어남, 게임 실제 패턴이 이미 cover).
            //   사용자 보고 (v3.117.25 검증): Argenta 점사 사격 7명 cluster 자리에서 ally DOOM perpDist=1.0~1.3t
            //   가 모두 BLOCKED — 게임 실제 패턴은 그 위치 ally hit 안 함 (false positive).
            //   Pure scatter (예: 산탄총 — burst 없이 RNG 산탄) 은 spread 가 더 넓어 native pattern 외 hit 가능
            //   → 버퍼 유지.
            bool isPureScatter = hasScatterDanger && !isBurstForGate;
            if (isPureScatter)
            {
                var blocker = FindAllyInScatterLane(fromPosition, target.Position, casterEntity, target, allies);
                if (blocker != null)
                {
                    if (logBlocked && Main.IsDebugEnabled)
                        Log.Engine.Debug($"[AoESafety][Scatter] Line-of-fire unsafe: {ability.Name} {casterEntity.CharacterName}→{target.CharacterName}, ally {blocker.CharacterName}");
                    return false;
                }
            }

            var aoeConfig = AIConfig.GetAoEConfig();
            int playerPartyAlliesInRange = 0;

            // ★ v3.112.0: Phase E.1 — game-native OrientedPatternData 경로 (fromPosition 기반)
            // ★ v3.117.7: 게임의 ability.GetPattern() 은 burst/scatter/AoE 모두 패턴 반환.
            //   사용자 지적 (v3.117.6 분석): "게임 API 에 burst 산란 영역 직접 계산 없음" 은 잘못된 추측.
            //   디컴파일 검증: ScatterShotTargetSelector.IsScatterShotRisky 가 GetOrientedPattern 으로
            //   burst 친선 사격 정확히 판정. 우리도 GetAffectedNodes (= GetPattern) 호출 가능 — 단지
            //   기존 가드 (aoERadius > 0) 가 burst 케이스 제외하던 게 진짜 문제.
            //   Fix: aoERadius=0 + (burst | scatter) 케이스에도 native pattern 시도.
            //   ability.GetPattern 이 빈 패턴 반환 시 nativePatternReady=false → legacy 로직으로 폴백.
            bool isBurst = CombatAPI.IsBurstAttack(ability);
            bool tryNativePattern = aoERadius > 0 || isBurst || hasScatterDanger;
            OrientedPatternData nativePattern = default;
            bool nativePatternReady = false;
            if (SC.UseNativePattern && ability != null && target != null && tryNativePattern)
            {
                try
                {
                    nativePattern = knownPattern ?? CombatAPI.GetAffectedNodes(ability, target.Position, fromPosition);
                    nativePatternReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Engine.Warn($"[AoESafety][Native] SafeFromPos precompute failed for {ability.Name}: {ex.Message}");
                }
            }

            foreach (var ally in allies)
            {
                if (ally == null || !ally.IsConscious) continue;
                if (ally == target) continue;        // 타겟 자체는 제외
                if (ally == casterEntity) continue;  // 캐스터 자신은 제외

                bool isInDanger = false;

                // ★ v3.117.7: Native pattern 우선 — aoERadius 와 무관 (burst/scatter 모두 동일 경로)
                if (nativePatternReady)
                {
                    // 게임 내장 OrientedPatternData 로 ally 위치 교차 검사 — 모든 패턴 타입 지원
                    foreach (var occ in ally.GetOccupiedNodes())
                    {
                        if (occ != null && nativePattern.Contains(occ)) { isInDanger = true; break; }
                    }
                }
                else if (aoERadius > 0)
                {
                    // ★ v3.9.24 (legacy): directional/circle 분기 — native pattern 실패 시 폴백
                    var patternInfo = CombatAPI.GetPatternInfo(ability);
                    if (patternInfo != null && patternInfo.IsValid && patternInfo.CanBeDirectional)
                    {
                        Vector3 direction = (target.Position - fromPosition).normalized;
                        if (CombatAPI.IsUnitInDirectionalAoERange(
                            fromPosition, direction, ally, aoERadius,
                            patternInfo.Angle > 0 ? patternInfo.Angle : 90f,
                            patternInfo.Type ?? Kingmaker.Blueprints.PatternType.Cone))
                            isInDanger = true;
                    }
                    else
                    {
                        // Circle/비방향성: 원형 반경 체크
                        if (CombatAPI.IsUnitInAoERange(ability, target.Position, ally, aoERadius))
                            isInDanger = true;
                    }
                }
                else if (hasScatterDanger)
                {
                    // ★ v3.8.64~65: 5-레이 스캐터 패턴 기반 체크 (원거리 산탄 무기만)
                    // ★ v3.8.70: caster.Position → fromPosition (이동 후보 위치 지원)
                    Vector3 casterToTarget = target.Position - fromPosition;
                    Vector3 casterToAlly = ally.Position - fromPosition;
                    float casterToTargetMag = casterToTarget.magnitude;

                    if (casterToTargetMag > 0.1f)
                    {
                        Vector3 dirNorm = casterToTarget / casterToTargetMag;

                        // 캐스터 뒤에 있으면 안전 (스캐터 레이는 전방으로만)
                        float projection = Vector3.Dot(casterToAlly, dirNorm);
                        if (projection > 0)
                        {
                            // ★ v3.8.65: 사거리 제한
                            float projectionTiles = CombatAPI.MetersToTiles(projection);
                            if (projectionTiles > scatterRange) continue;

                            // 사선으로부터의 수직 거리 (타일 단위)
                            float perpDistMeters = Vector3.Cross(dirNorm, casterToAlly).magnitude;
                            float perpDistTiles = CombatAPI.MetersToTiles(perpDistMeters);

                            // 게임: 5-레이 패턴, 중심선에서 수직 2셀 이내
                            if (perpDistTiles <= 2f)
                            {
                                isInDanger = true;
                            }
                        }
                    }
                }

                if (!isInDanger) continue;

                try
                {
                    if (!casterEntity.IsPlayerEnemy && ally.IsInPlayerParty)
                    {
                        playerPartyAlliesInRange++;

                        // ★ v3.8.54: scatter 직격은 0 허용
                        int effectiveMaxAllies = (aoERadius <= 0 && hasScatterDanger) ? 0 : aoeConfig.MaxPlayerAlliesHit;
                        if (playerPartyAlliesInRange > effectiveMaxAllies)
                        {
                            string checkType = aoERadius > 0 ? $"radius={aoERadius:F1}" : "scatter";
                            if (logBlocked && Main.IsDebugEnabled) Log.Engine.Debug($"[AOE] Unit-target safety: {ability.Name} -> {target.CharacterName} blocked ({checkType}, allies={playerPartyAlliesInRange} > max={effectiveMaxAllies})");
                            return false;
                        }
                    }
                }
                // intentional: IsAoESafeForUnitTargetFromPosition 의 ally 루프, IsPlayerEnemy/IsInPlayerParty 접근 transient null 흡수
                catch (Exception ex) { Log.Engine.Debug($"[AoESafety] {ex.Message}"); }
            }

            // ★ v3.30.0: AoE 안전 허용 시 진단 로깅 — 아군이 범위 내 있지만 허용된 경우 추적
            if (logBlocked && Main.IsDebugEnabled && playerPartyAlliesInRange > 0)
            {
                int effectiveMaxAllies = (aoERadius <= 0 && hasScatterDanger) ? 0 : aoeConfig.MaxPlayerAlliesHit;
                Log.Engine.Debug($"[AOE] Safety ALLOWED: {ability.Name} -> {target.CharacterName} " +
                    $"(allies_in_range={playerPartyAlliesInRange}, max={effectiveMaxAllies})");
            }

            return true;
        }

        /// <summary>산탄이 지나는 길(양옆 1.5칸)에 서 있는 아군. 표적 뒤나 시전자 뒤는 보지 않는다.</summary>
        internal static BaseUnitEntity FindAllyInScatterLane(
            Vector3 from, Vector3 targetPosition, BaseUnitEntity caster, MechanicEntity target, List<BaseUnitEntity> allies)
        {
            Vector3 fireDir = targetPosition - from;
            float fireDist = fireDir.magnitude;
            if (fireDist <= 0.1f) return null;

            Vector3 direction = fireDir / fireDist;
            float halfWidth = CombatAPI.TilesToMeters(1.5f);
            foreach (var ally in allies)
            {
                if (ally == null || !ally.IsConscious || ally == target || ally == caster) continue;
                Vector3 toAlly = ally.Position - from;
                float along = Vector3.Dot(toAlly, direction);
                if (along >= 0 && along <= fireDist && Vector3.Cross(direction, toAlly).magnitude < halfWidth) return ally;
            }
            return null;
        }

        private static bool IsShotLineSafe(
            AbilityData ability, Vector3 fromPosition, BaseUnitEntity caster, BaseUnitEntity target,
            List<BaseUnitEntity> allies, bool logBlocked)
        {
            if (caster == null || target == null || caster.IsPlayerEnemy) return true;

            int behind = ShotLine.CountAlliesBehindTarget(ability, fromPosition, caster, target, allies);
            if (behind <= AIConfig.GetAoEConfig().MaxPlayerAlliesHit) return true;
            if (logBlocked && Main.IsDebugEnabled)
                Log.Engine.Debug($"[AoESafety] Shot line unsafe: {ability.Name} -> {target.CharacterName}, {behind} allies behind target");
            return false;
        }

        #region Chain Ability Safety (v3.9.24)

        /// <summary>
        /// ★ v3.9.24: 체인 능력의 아군 안전 체크
        /// ★ v3.9.68: SpecialAbilityHandler.PredictChainTargets 기반으로 교체
        ///   기존 자체 시뮬레이션(SimulateChainAllyHits) 삭제
        ///   게임 API 정밀 복제 알고리즘으로 통합 (AllBaseUnits, DistanceToInCells, CheckTarget)
        /// </summary>
        private static bool IsChainAbilitySafeForTarget(
            AbilityData ability, BaseUnitEntity target, BaseUnitEntity caster, List<BaseUnitEntity> allies)
        {
            if (ability == null || target == null) return true;

            try
            {
                var deliverChain = ability.Blueprint?.GetComponent<AbilityDeliverChain>();
                if (deliverChain == null)
                {
                    // v3.117.30: weapon-side OnHit chain trigger 검사 (게임 native component-based).
                    //   AbilityData.AdditionalEffects → ContextActionCastSpell.Spell → AbilityDeliverChain
                    //   예: ArcRifleT2_Item.OnHitActions → ArcRifleT2Chain_Ability (게임 검증).
                    //   기존 v3.9.24 검사는 primary ability 의 chain 컴포넌트만 봐서 weapon-side trigger 우회.
                    if (CombatAPI.TryGetWeaponOnHitChain(ability, out int weaponChainRadius, out TargetType weaponChainTargetType, out int weaponChainMax))
                    {
                        // TargetType.Enemy 만 chain 하면 ally 안전
                        if (weaponChainTargetType == TargetType.Enemy) return true;

                        // v3.117.35: caster Arc insulation buff 활성 시 게임이 자동으로 ally chain 차단 → AI 검사 우회
                        if (CombatAPI.HasArcInsulationBuff(caster))
                        {
                            if (Main.IsDebugEnabled) Log.Engine.Debug($"[AOE] WeaponChain skip (caster has Arc insulation): {ability.Name} -> {target.CharacterName}");
                            return true;
                        }

                        // ally chain 가능 → 시뮬레이션
                        int weaponAlliesHit = SimulateWeaponChainAllyHits(target, caster, weaponChainRadius, weaponChainMax);
                        var weaponAoeConfig = AIConfig.GetAoEConfig();
                        int weaponMaxAlliesAllowed = weaponAoeConfig?.MaxPlayerAlliesHit ?? 1;
                        if (weaponAlliesHit > weaponMaxAlliesAllowed)
                        {
                            if (Main.IsDebugEnabled) Log.Engine.Debug(
                                $"[AOE] WeaponChain safety: {ability.Name} -> {target.CharacterName} blocked " +
                                $"(radius={weaponChainRadius}, max={weaponChainMax}, type={weaponChainTargetType}, alliesHit={weaponAlliesHit} > max={weaponMaxAlliesAllowed})");
                            return false;
                        }
                    }
                    return true;  // 체인 능력이 아님 → 안전
                }

                // TargetType.Enemy만 체인하는 능력은 아군 안전 (조기 반환)
                if (deliverChain.TargetType == TargetType.Enemy) return true;

                // ★ v3.9.68: 게임 알고리즘 기반 체인 타겟 예측
                var chainTargets = SpecialAbilityHandler.PredictChainTargets(ability, target);

                // 아군 피격 수 계산 — v3.117.30: immunity 보유 ally 제외 (게임이 자동 dodge)
                int alliesHit = 0;
                if (!caster.IsPlayerEnemy)
                {
                    foreach (var chainTarget in chainTargets)
                    {
                        if (chainTarget == target || chainTarget == caster) continue;
                        if (!chainTarget.IsInPlayerParty) continue;
                        if (CombatAPI.IsImmuneToFriendlyFire(chainTarget)) continue;  // v3.117.30: 자동 회피 ally
                        alliesHit++;
                    }
                }

                var aoeConfig = AIConfig.GetAoEConfig();
                int maxAlliesAllowed = aoeConfig?.MaxPlayerAlliesHit ?? 1;  // ★ v3.14.2: ?? 0 → ?? 1 (다른 AoE 체크와 일관성)

                if (alliesHit > maxAlliesAllowed)
                {
                    if (Main.IsDebugEnabled) Log.Engine.Debug(
                        $"[AOE] Chain safety: {ability.Name} -> {target.CharacterName} blocked " +
                        $"(chainTargets={chainTargets.Count}, alliesHit={alliesHit} > max={maxAlliesAllowed})");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[AoESafety] Chain check error");
                return true;  // 에러 시 안전하게 허용 (기존 동작 유지)
            }
        }

        /// <summary>
        /// v3.117.30/33: Weapon-side chain/trail (OnHit triggered) 전파 시뮬레이션.
        ///
        /// 두 모드:
        /// - **Sequential chain** (maxChain &lt; 50): AbilityDeliverChain 류. nearest-next 알고리즘.
        ///   게임 SelectNextTarget (AbilityDeliverChain.cs:132) 동일 패턴.
        /// - **Pattern trail** (maxChain &gt;= 50): AbilityTargetsInPatternTrail 류. 보수적
        ///   radius-around-(caster|target) 검사 — 캐스터/타겟 양쪽 radius 내 ally 카운트.
        ///   게임은 cone/ray pattern 따라가지만 plan 시점에 정확한 pattern 구성 어려움 → 보수적 dual-radius.
        ///
        /// 친선 사격 카운트: ally + immunity 미보유 만.
        /// </summary>
        private static int SimulateWeaponChainAllyHits(
            BaseUnitEntity initialTarget, BaseUnitEntity caster,
            int radiusCells, int maxChain)
        {
            if (initialTarget == null || caster == null || radiusCells <= 0)
                return 0;

            int alliesHit = 0;

            try
            {
                // Pattern trail mode: dual-radius (caster + target)
                if (maxChain >= 50)
                {
                    foreach (var unit in Game.Instance.State.AllBaseUnits)
                    {
                        if (unit == null || unit == caster || unit == initialTarget) continue;
                        if (unit.LifeState.IsDead || !unit.IsInCombat) continue;
                        if (!unit.IsInPlayerParty) continue;
                        if (CombatAPI.IsImmuneToFriendlyFire(unit)) continue;

                        float distFromTarget = (float)unit.DistanceToInCells(initialTarget.Position);
                        float distFromCaster = (float)unit.DistanceToInCells(caster.Position);
                        if (distFromTarget <= radiusCells || distFromCaster <= radiusCells)
                            alliesHit++;
                    }
                    return alliesHit;
                }

                // Sequential chain mode
                if (maxChain <= 1) return 0;
                var usedTargets = new HashSet<BaseUnitEntity> { initialTarget };
                Vector3 currentPoint = initialTarget.Position;

                for (int i = 1; i < maxChain; i++)
                {
                    BaseUnitEntity nextTarget = null;
                    float minDist = float.MaxValue;

                    foreach (var unit in Game.Instance.State.AllBaseUnits)
                    {
                        if (unit == null) continue;
                        if (unit.LifeState.IsDead) continue;
                        if (!unit.IsInCombat) continue;
                        if (usedTargets.Contains(unit)) continue;

                        float dist = (float)unit.DistanceToInCells(currentPoint);
                        if (dist <= radiusCells && dist < minDist)
                        {
                            minDist = dist;
                            nextTarget = unit;
                        }
                    }

                    if (nextTarget == null) break;

                    if (!caster.IsPlayerEnemy && nextTarget.IsInPlayerParty && nextTarget != caster)
                    {
                        if (!CombatAPI.IsImmuneToFriendlyFire(nextTarget))
                            alliesHit++;
                    }

                    usedTargets.Add(nextTarget);
                    currentPoint = nextTarget.Position;
                }
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Warn($"[AoESafety] WeaponChain simulation failed: {ex.Message}");
            }

            return alliesHit;
        }


        #endregion

        #region Ally-Targeting AOE (v3.1.17)

        /// <summary>
        /// 아군 타겟 AOE 위치 평가 (버프/힐용)
        /// 적 타겟 AOE와 반대로 아군이 많을수록 높은 점수
        /// </summary>
        public static AoEScore EvaluateAllyAoEPosition(
            AbilityData ability,
            BaseUnitEntity caster,
            Vector3 targetPosition,
            List<BaseUnitEntity> allies,
            bool requiresWounded = false)
        {
            var score = new AoEScore { Position = targetPosition, IsSafe = true };

            float aoERadius = CombatAPI.GetAoERadius(ability);
            if (aoERadius <= 0) aoERadius = 3f;

            const float HIT_SCORE = 10000f;
            float totalScore = 0f;

            // ★ v3.112.0: Phase E.1 — game-native OrientedPatternData 경로
            OrientedPatternData nativePattern = default;
            bool nativePatternReady = false;
            if (SC.UseNativePattern && ability != null)
            {
                try
                {
                    nativePattern = CombatAPI.GetAffectedNodes(ability, targetPosition, caster.Position);
                    nativePatternReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Engine.Warn($"[AoESafety][Native] EvalAlly precompute failed for {ability.Name}: {ex.Message}");
                }
            }

            foreach (var unit in allies)
            {
                if (unit == null || !unit.IsConscious) continue;

                // 힐 AOE: 부상 아군만 카운트
                if (requiresWounded)
                {
                    float hpPercent = CombatCache.GetHPPercent(unit);
                    if (hpPercent >= 90f) continue;  // 거의 풀피면 스킵
                }

                bool inRange;
                if (nativePatternReady)
                {
                    inRange = false;
                    foreach (var occ in unit.GetOccupiedNodes())
                    {
                        if (occ != null && nativePattern.Contains(occ)) { inRange = true; break; }
                    }
                }
                else
                {
                    // ★ v3.6.10: 2D 거리 + 높이 체크 (legacy 폴백)
                    inRange = CombatAPI.IsUnitInAoERange(ability, targetPosition, unit, aoERadius);
                }
                if (!inRange) continue;

                // 거리 보너스 계산용 2D 거리
                float dist = CombatAPI.MetersToTiles(Vector3.Distance(targetPosition, unit.Position));

                score.AffectedUnits.Add(unit);
                score.AlliesHit++;

                // 거리가 가까울수록 높은 점수
                float distanceBonus = HIT_SCORE - dist * dist;

                // 힐 AOE: HP가 낮을수록 보너스
                if (requiresWounded)
                {
                    float hpPercent = CombatCache.GetHPPercent(unit);
                    float hpBonus = (100f - hpPercent) * 100f;  // HP 50% = +5000
                    distanceBonus += hpBonus;
                }

                totalScore += distanceBonus;
            }

            score.Score = totalScore;
            // 최소 2명 이상 커버해야 의미 있음
            score.IsSafe = score.AlliesHit >= 2;

            return score;
        }

        /// <summary>
        /// 최적의 아군 AOE 시전 위치 찾기 (버프/힐용)
        /// </summary>
        public static AoEScore FindBestAllyAoEPosition(
            AbilityData ability,
            BaseUnitEntity caster,
            List<BaseUnitEntity> allies,
            int minAlliesRequired = 2,
            bool requiresWounded = false)
        {
            if (allies == null || allies.Count < minAlliesRequired)
                return null;

            float aoERadius = CombatAPI.GetAoERadius(ability);
            // ★ v3.5.98: 타일 단위 사용
            float abilityRange = CombatAPI.GetAbilityRangeInTiles(ability);

            var candidates = new List<AoEScore>();

            // 전략 1: 각 아군 위치 중심
            foreach (var ally in allies)
            {
                if (ally == null || !ally.IsConscious) continue;

                // 힐: 풀피 아군은 스킵
                if (requiresWounded)
                {
                    float hpPercent = CombatCache.GetHPPercent(ally);
                    if (hpPercent >= 90f) continue;
                }

                // ★ v3.5.98: 타일 단위로 변환
                float distToCaster = CombatAPI.MetersToTiles(Vector3.Distance(caster.Position, ally.Position));
                if (distToCaster > abilityRange) continue;

                var evalScore = EvaluateAllyAoEPosition(ability, caster, ally.Position, allies, requiresWounded);
                if (evalScore.IsSafe && evalScore.AlliesHit >= minAlliesRequired)
                    candidates.Add(evalScore);
            }

            // 전략 2: 아군 2명 중간점
            for (int i = 0; i < allies.Count; i++)
            {
                for (int j = i + 1; j < allies.Count; j++)
                {
                    var a1 = allies[i];
                    var a2 = allies[j];
                    if (a1 == null || a2 == null || !a1.IsConscious || !a2.IsConscious) continue;

                    Vector3 center = (a1.Position + a2.Position) / 2f;
                    // ★ v3.5.98: 타일 단위로 변환
                    float distToCaster = CombatAPI.MetersToTiles(Vector3.Distance(caster.Position, center));
                    if (distToCaster > abilityRange) continue;

                    // ★ v3.7.64: BattlefieldGrid Walkable 체크 (중간점이 장애물 안인지)
                    if (Analysis.BattlefieldGrid.Instance.IsValid && !Analysis.BattlefieldGrid.Instance.IsWalkable(center))
                        continue;

                    var evalScore = EvaluateAllyAoEPosition(ability, caster, center, allies, requiresWounded);
                    if (evalScore.IsSafe && evalScore.AlliesHit >= minAlliesRequired)
                        candidates.Add(evalScore);
                }
            }

            // 최고 점수 선택
            return candidates
                .OrderByDescending(c => c.Score)
                .FirstOrDefault();
        }

        #endregion

        #region Directional Pattern AOE (v3.1.18)

        /// <summary>
        /// ★ v3.1.18: 방향성 AOE(Cone/Ray/Sector)의 최적 타겟 찾기
        /// Circle 패턴과 달리 방향이 중요하므로 각 적을 향한 방향별로 평가
        /// </summary>
        public static AoEScore FindBestDirectionalAoETarget(
            Kingmaker.UnitLogic.Abilities.AbilityData ability,
            BaseUnitEntity caster,
            System.Collections.Generic.List<BaseUnitEntity> enemies,
            System.Collections.Generic.List<BaseUnitEntity> allies,
            int minEnemiesRequired = 2)
        {
            if (enemies == null || enemies.Count < minEnemiesRequired)
                return null;

            var patternType = CombatAPI.GetPatternType(ability);
            if (!patternType.HasValue) return null;

            float radius = CombatAPI.GetAoERadius(ability);
            // ★ v3.5.98: 타일 단위 사용
            float abilityRange = CombatAPI.GetAbilityRangeInTiles(ability);
            float angle = CombatAPI.GetPatternAngle(ability);

            // ★ v3.8.33: 방향성 패턴(Ray/Cone/Sector)은 caster에서 시작하여 radius만큼만 뻗어나감
            // abilityRange(무기 사거리)가 아닌 radius(패턴 반경)가 실제 유효 사거리!
            // 예: 무기 사거리 15, 패턴 반경 6 → Ray는 caster에서 6타일만 이동
            float effectiveRange = radius;  // 방향성 패턴은 항상 patternRadius 사용

            var candidates = new System.Collections.Generic.List<AoEScore>();

            // 각 적을 주 타겟으로 평가 (방향 결정)
            foreach (var primaryTarget in enemies)
            {
                if (primaryTarget == null || !primaryTarget.IsConscious || CombatAPI.IsWastedOn(ability, primaryTarget, caster)) continue;

                // ★ v3.5.98: 타일 단위로 변환
                // ★ v3.8.33: abilityRange 대신 effectiveRange(패턴 반경) 사용
                float distToCaster = CombatAPI.MetersToTiles(Vector3.Distance(caster.Position, primaryTarget.Position));
                if (distToCaster > effectiveRange) continue;

                // 이 적을 향한 방향으로 패턴 시전 시 영향받는 유닛 계산
                Vector3 direction = (primaryTarget.Position - caster.Position).normalized;

                var score = EvaluateDirectionalAoE(
                    ability, caster, direction, primaryTarget,
                    enemies, allies, patternType.Value, radius, angle);

                if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                    candidates.Add(score);
            }

            return candidates.OrderByDescending(c => c.Score).FirstOrDefault();
        }

        /// <summary>
        /// ★ v3.9.08: 가상 위치에서 최적 방향성 AoE 타겟 탐색
        /// AoE 재배치용: 시전자가 fromPosition에 있다고 가정
        /// </summary>
        public static AoEScore FindBestDirectionalAoETargetFromPosition(
            Kingmaker.UnitLogic.Abilities.AbilityData ability,
            BaseUnitEntity caster,
            Vector3 fromPosition,
            System.Collections.Generic.List<BaseUnitEntity> enemies,
            System.Collections.Generic.List<BaseUnitEntity> allies,
            int minEnemiesRequired = 2)
        {
            if (enemies == null || enemies.Count < minEnemiesRequired)
                return null;

            var patternType = CombatAPI.GetPatternType(ability);
            if (!patternType.HasValue) return null;

            float radius = CombatAPI.GetAoERadius(ability);
            float angle = CombatAPI.GetPatternAngle(ability);

            // ★ v3.8.33: 방향성 패턴은 패턴 반경이 실제 유효 사거리
            float effectiveRange = radius;

            var candidates = new System.Collections.Generic.List<AoEScore>();

            foreach (var primaryTarget in enemies)
            {
                if (primaryTarget == null || !primaryTarget.IsConscious || CombatAPI.IsWastedOn(ability, primaryTarget, caster)) continue;

                // ★ v3.9.08: fromPosition에서 사거리 체크
                float distFromPos = CombatAPI.MetersToTiles(Vector3.Distance(fromPosition, primaryTarget.Position));
                if (distFromPos > effectiveRange) continue;

                // ★ v3.9.08: fromPosition에서 방향 벡터 계산
                Vector3 direction = (primaryTarget.Position - fromPosition).normalized;

                var score = EvaluateDirectionalAoEFromPosition(
                    ability, caster, fromPosition, direction, primaryTarget,
                    enemies, allies, patternType.Value, radius, angle);

                if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                    candidates.Add(score);
            }

            return candidates.OrderByDescending(c => c.Score).FirstOrDefault();
        }

        /// <summary>
        /// ★ v3.5.76: 특정 방향의 Cone/Ray/Sector 패턴 평가 - 설정 기반
        /// </summary>
        public static AoEScore EvaluateDirectionalAoE(
            Kingmaker.UnitLogic.Abilities.AbilityData ability,
            BaseUnitEntity caster,
            Vector3 direction,
            BaseUnitEntity primaryTarget,
            System.Collections.Generic.List<BaseUnitEntity> enemies,
            System.Collections.Generic.List<BaseUnitEntity> allies,
            Kingmaker.Blueprints.PatternType patternType,
            float radius,
            float angle,
            int minEnemiesRequired = 0)
        {
            var score = new AoEScore
            {
                Position = primaryTarget.Position,
                PrimaryTarget = primaryTarget,
                IsSafe = true
            };

            var aoeConfig = AIConfig.GetAoEConfig();
            float HIT_SCORE = SC.AoEEnemyHitScore;
            float totalScore = 0f;
            int playerPartyAlliesHit = 0;

            // 모든 유닛 체크
            var allUnits = new System.Collections.Generic.List<BaseUnitEntity>();
            allUnits.AddRange(enemies.Where(e => e != null));
            if (allies != null) allUnits.AddRange(allies.Where(a => a != null));

            // ★ v3.112.0: Phase E.1 Pilot — SC.UseNativePattern=true 시 game-native OrientedPatternData 사용
            // 루프 진입 전 1회 패턴 계산 → per-unit node containment 체크 (LOS/unwalkable/level-diff 정확 반영)
            // primaryTarget 필수 — GetAffectedNodes 는 targetPosition 을 요구
            OrientedPatternData nativePattern = default;
            bool nativePatternReady = false;
            if (SC.UseNativePattern && ability != null && primaryTarget != null)
            {
                try
                {
                    nativePattern = CombatAPI.GetAffectedNodes(ability, primaryTarget.Position, caster.Position);
                    nativePatternReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Engine.Warn($"[AoESafety][Native] pattern precompute failed for {ability.Name}: {ex.Message}");
                }
            }

            bool hitsOnlyEnemies = caster != null && CombatAPI.HitsOnlyEnemies(ability);
            foreach (var unit in allUnits)
            {
                if (unit == null || !unit.IsConscious) continue;
                if (hitsOnlyEnemies && !caster.IsEnemy(unit)) continue;

                bool inRange;
                if (nativePatternReady)
                {
                    // Native: 유닛 점유 노드 중 하나라도 pattern.Nodes 에 포함되면 in-range
                    inRange = false;
                    foreach (var occ in unit.GetOccupiedNodes())
                    {
                        if (occ != null && nativePattern.Contains(occ))
                        {
                            inRange = true;
                            break;
                        }
                    }
                }
                else
                {
                    // ★ v3.6.10: 2D 거리 + 높이 + 각도 체크 통합 (Directional은 0.3m 높이 제한)
                    inRange = CombatAPI.IsUnitInDirectionalAoERange(caster.Position, direction, unit, radius, angle, patternType);
                }

                if (!inRange) continue;

                // 거리 보너스 계산용 2D 거리
                Vector3 toUnit = unit.Position - caster.Position;
                float dist = CombatAPI.MetersToTiles(toUnit.magnitude);

                score.AffectedUnits.Add(unit);
                float distanceBonus = HIT_SCORE - dist * dist;

                try
                {
                    if (caster.CombatGroup.IsEnemy(unit))
                    {
                        if (CombatAPI.IsWastedOn(ability, unit, caster)) continue;
                        score.EnemiesHit++;
                        totalScore += distanceBonus;
                    }
                    else if (caster.CombatGroup.IsAlly(unit))
                    {
                        score.AlliesHit++;

                        if (!caster.IsPlayerEnemy && unit.IsInPlayerParty)
                        {
                            playerPartyAlliesHit++;

                            if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
                            {
                                score.IsSafe = false;
                                score.Score = float.MinValue;
                                return score;
                            }

                            totalScore -= SC.AoEPlayerAllyPenaltyMult * HIT_SCORE;
                            Log.Engine.Debug($"[AOE] Player party ally in directional pattern: {unit.CharacterName} - penalty {SC.AoEPlayerAllyPenaltyMult}x applied");
                            continue;  // NPC 페널티 중복 적용 방지
                        }

                        totalScore -= SC.AoENpcAllyPenaltyMult * HIT_SCORE;
                    }
                }
                catch (Exception ex)
                {
                    // ★ v3.30.0: 피아 구분 실패 시 아군으로 간주 (안전 우선)
                    Log.Engine.Info($"[AoESafetyChecker] ★ DirectionalAoE classification FAILED: {unit?.CharacterName}: {ex.Message}");
                    score.AlliesHit++;
                    // ★ Fix 4: Classification failure also counts toward MaxPlayerAlliesHit hard reject
                    playerPartyAlliesHit++;
                    if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
                    {
                        score.IsSafe = false;
                        score.Score = float.MinValue;
                        return score;
                    }
                    totalScore -= SC.AoEPlayerAllyPenaltyMult * HIT_SCORE;
                }
            }

            // 캐스터 자신 체크 (Cone의 경우 원점에서 시작하므로 자신은 안전)
            // Ray도 마찬가지로 캐스터 위치에서 시작

            // ★ Fix 4: Final hard reject if MaxPlayerAlliesHit exceeded
            if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
            {
                score.IsSafe = false;
                score.Score = float.MinValue;
                return score;
            }

            score.Score = totalScore;
            // ★ v3.5.76: minEnemiesRequired 활용
            int effectiveMinEnemies = minEnemiesRequired > 0 ? minEnemiesRequired : 2;
            score.IsSafe = score.IsSafe && totalScore > 0 && score.EnemiesHit >= effectiveMinEnemies;

            return score;
        }

        /// <summary>
        /// ★ v3.9.08: 가상 위치에서 방향성 AoE 패턴 평가
        /// 기존 EvaluateDirectionalAoE와 동일하되 caster.Position → fromPosition
        /// </summary>
        public static AoEScore EvaluateDirectionalAoEFromPosition(
            Kingmaker.UnitLogic.Abilities.AbilityData ability,
            BaseUnitEntity caster,
            Vector3 fromPosition,
            Vector3 direction,
            BaseUnitEntity primaryTarget,
            System.Collections.Generic.List<BaseUnitEntity> enemies,
            System.Collections.Generic.List<BaseUnitEntity> allies,
            Kingmaker.Blueprints.PatternType patternType,
            float radius,
            float angle,
            int minEnemiesRequired = 0)
        {
            var score = new AoEScore
            {
                Position = primaryTarget.Position,
                PrimaryTarget = primaryTarget,
                IsSafe = true
            };

            var aoeConfig = AIConfig.GetAoEConfig();
            float HIT_SCORE = SC.AoEEnemyHitScore;
            float totalScore = 0f;
            int playerPartyAlliesHit = 0;

            var allUnits = new System.Collections.Generic.List<BaseUnitEntity>();
            allUnits.AddRange(enemies.Where(e => e != null));
            if (allies != null) allUnits.AddRange(allies.Where(a => a != null));

            // ★ v3.112.0: Phase E.1 — game-native OrientedPatternData 경로 (fromPosition 기반)
            OrientedPatternData nativePattern = default;
            bool nativePatternReady = false;
            if (SC.UseNativePattern && ability != null && primaryTarget != null)
            {
                try
                {
                    nativePattern = CombatAPI.GetAffectedNodes(ability, primaryTarget.Position, fromPosition);
                    nativePatternReady = !nativePattern.IsEmpty;
                }
                catch (Exception ex)
                {
                    Log.Engine.Warn($"[AoESafety][Native] EvalDirFromPos precompute failed for {ability.Name}: {ex.Message}");
                }
            }

            bool hitsOnlyEnemies = caster != null && CombatAPI.HitsOnlyEnemies(ability);
            foreach (var unit in allUnits)
            {
                if (unit == null || !unit.IsConscious) continue;
                if (hitsOnlyEnemies && !caster.IsEnemy(unit)) continue;

                bool inRange;
                if (nativePatternReady)
                {
                    inRange = false;
                    foreach (var occ in unit.GetOccupiedNodes())
                    {
                        if (occ != null && nativePattern.Contains(occ)) { inRange = true; break; }
                    }
                }
                else
                {
                    // ★ v3.9.08 (legacy): 2D fromPosition 에서 패턴 범위 체크
                    inRange = CombatAPI.IsUnitInDirectionalAoERange(fromPosition, direction, unit, radius, angle, patternType);
                }
                if (!inRange) continue;

                // ★ v3.9.08: fromPosition에서 거리 보너스 계산
                Vector3 toUnit = unit.Position - fromPosition;
                float dist = CombatAPI.MetersToTiles(toUnit.magnitude);

                score.AffectedUnits.Add(unit);
                float distanceBonus = HIT_SCORE - dist * dist;

                try
                {
                    if (caster.CombatGroup.IsEnemy(unit))
                    {
                        if (CombatAPI.IsWastedOn(ability, unit, caster)) continue;
                        score.EnemiesHit++;
                        totalScore += distanceBonus;
                    }
                    else if (caster.CombatGroup.IsAlly(unit))
                    {
                        score.AlliesHit++;

                        if (!caster.IsPlayerEnemy && unit.IsInPlayerParty)
                        {
                            playerPartyAlliesHit++;

                            if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
                            {
                                score.IsSafe = false;
                                score.Score = float.MinValue;
                                return score;
                            }

                            totalScore -= SC.AoEPlayerAllyPenaltyMult * HIT_SCORE;
                            continue;
                        }

                        totalScore -= SC.AoENpcAllyPenaltyMult * HIT_SCORE;
                    }
                }
                catch (Exception ex)
                {
                    // ★ v3.30.0: 피아 구분 실패 시 아군으로 간주 (안전 우선)
                    Log.Engine.Info($"[AoESafetyChecker] ★ DirectionalAoE(Pos) classification FAILED: {unit?.CharacterName}: {ex.Message}");
                    score.AlliesHit++;
                    // ★ Fix 4: Classification failure also counts toward MaxPlayerAlliesHit hard reject
                    playerPartyAlliesHit++;
                    if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
                    {
                        score.IsSafe = false;
                        score.Score = float.MinValue;
                        return score;
                    }
                    totalScore -= SC.AoEPlayerAllyPenaltyMult * HIT_SCORE;
                }
            }

            // ★ Fix 4: Final hard reject if MaxPlayerAlliesHit exceeded
            if (playerPartyAlliesHit > aoeConfig.MaxPlayerAlliesHit)
            {
                score.IsSafe = false;
                score.Score = float.MinValue;
                return score;
            }

            score.Score = totalScore;
            int effectiveMinEnemies = minEnemiesRequired > 0 ? minEnemiesRequired : 2;
            score.IsSafe = score.IsSafe && totalScore > 0 && score.EnemiesHit >= effectiveMinEnemies;

            return score;
        }

        // ★ v3.8.65: IsInDirectionalPattern 삭제 — 데드코드였음
        // 실제 사용 코드: CombatAPI.IsUnitInDirectionalAoERange (Ray 수정 반영 완료)

        #endregion

        #region Cluster-Based AOE (v3.3.00)

        /// <summary>
        /// ★ v3.3.00: 클러스터 탐지 기반 최적 AOE 위치 탐색
        /// 클러스터 없으면 기존 방식으로 폴백
        /// </summary>
        /// <param name="ability">AOE 능력</param>
        /// <param name="caster">시전자</param>
        /// <param name="enemies">적 목록</param>
        /// <param name="allies">아군 목록</param>
        /// <param name="minEnemiesRequired">최소 적중 적 수</param>
        /// <returns>최적 AOE 위치 평가 결과</returns>
        public static AoEScore FindBestAoEPositionWithClusters(
            AbilityData ability,
            BaseUnitEntity caster,
            List<BaseUnitEntity> enemies,
            List<BaseUnitEntity> allies,
            int minEnemiesRequired = 2)
        {
            if (enemies == null || enemies.Count < minEnemiesRequired)
                return null;

            try
            {
                // 클러스터 탐색 — minEnemiesRequired 전달하여 소규모 클러스터 필터링
                var bestCluster = Analysis.ClusterDetector.FindBestClusterForAbility(
                    ability, caster, enemies, allies, minEnemiesRequired);

                if (bestCluster != null && bestCluster.IsValid)
                {
                    float aoERadius = CombatAPI.GetAoERadius(ability);
                    if (aoERadius <= 0) aoERadius = 3f;

                    // 클러스터 내 최적 위치 탐색
                    Vector3? optimalPos = Analysis.ClusterDetector.FindOptimalAoEPosition(
                        bestCluster, ability, caster, allies, aoERadius);

                    if (optimalPos.HasValue)
                    {
                        // 모든 유닛 목록 생성
                        var allUnits = new List<BaseUnitEntity>();
                        allUnits.AddRange(enemies.Where(e => e != null));
                        if (allies != null) allUnits.AddRange(allies.Where(a => a != null));
                        allUnits.Add(caster);

                        var score = EvaluateAoEPosition(ability, caster, optimalPos.Value, allUnits);

                        if (score.IsSafe && score.EnemiesHit >= minEnemiesRequired)
                        {
                            // 클러스터 밀도 보너스 추가
                            score.Score += bestCluster.Density * 5000f;

                            Log.Engine.Info($"[AOE] Cluster-based position: " +
                                $"{score.EnemiesHit} hits, density bonus={bestCluster.Density * 5000f:F0}, " +
                                $"total={score.Score:F0}");

                            return score;
                        }
                    }
                }

                // 폴백: 기존 방식
                Log.Engine.Debug("[AOE] No valid cluster found, falling back to legacy method");
                return FindBestAoEPosition(ability, caster, enemies, allies, minEnemiesRequired);
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[AOE] Cluster-based search failed, using legacy");
                return FindBestAoEPosition(ability, caster, enemies, allies, minEnemiesRequired);
            }
        }

        #endregion
    }
}
