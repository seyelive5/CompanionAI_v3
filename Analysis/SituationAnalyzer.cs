using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.Blueprints;  // ★ v3.7.29: GetComponent<T>() 확장 메서드
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;  // ★ v3.7.29: AbilityMultiTarget
using Kingmaker.UnitLogic.Parts;  // ★ v3.8.90: PartOverwatch
using Kingmaker.Pathfinding;  // ★ v3.9.28: GetNearestNodeXZ 확장 메서드
using Kingmaker.Utility;
using Kingmaker.View.Covers;  // ★ v3.9.28: LosCalculations
using UnityEngine;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Settings;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Analysis
{
    /// <summary>
    /// 상황 분석기 - 전투 상황을 분석하여 Situation 객체 생성
    /// </summary>
    public class SituationAnalyzer
    {
        // ★ v3.8.48: per-unit Situation 풀 — 턴당 0 할당 (기존: 1 Situation + 13 List per turn)
        private readonly Dictionary<string, Situation> _situationPool = new Dictionary<string, Situation>();

        // F9 (warn-only): PreferRanged 인데 원거리 무기가 없어 매턴 공격 불가한 유닛에게 유닛당 1회만
        // 경고(스팸 방지). auto-ignore 대신 경고 — v3.118.2 PreferRanged 하드 제약 의미론 유지.
        private static readonly HashSet<string> _f9WarnedUnits = new HashSet<string>();

        // ★ v3.8.80: continuation 턴 캐시 — 같은 턴 내 formation 데이터 재사용
        // 적은 이동하지 않았으므로 아군 평균 적 거리는 동일
        // ★ v3.110.18: FrontlineCalculator 제거 — 아군 평균 적 거리만 캐시
        private string _cachedMapUnitId;
        private int _cachedMapRound;
        private float _cachedAvgAllyDistToEnemy;
        private bool _cachedAvgValid;

        // ★ v3.111.0 Phase 5: 턴 시작 1회 계산, continuation 재사용
        private PredictedEnemyMoves _cachedPredictedMoves;

        /// <summary>
        /// ★ v3.8.48: 전투 종료 시 풀 정리
        /// </summary>
        public void ClearPool()
        {
            _situationPool.Clear();
            _cachedMapUnitId = null;
            _cachedMapRound = -1;
            _cachedAvgAllyDistToEnemy = 0f;
            _cachedAvgValid = false;
            _cachedPredictedMoves = null;
            // ★ v3.111.2: MovementAPI 정적 scratchpad도 클리어 (턴 간 stale 방지).
            CompanionAI_v3.GameInterface.MovementAPI.SetPredictedMoves(null);
            // ★ v3.111.3: Harmony-captured enemy moves 캐시도 전투 간 정리.
            CompanionAI_v3.GameInterface.EnemyMoveCache.Clear();
            // ★ v3.111.12: ExtraTurnCache 삭제됨 — Initiative.InterruptingOrder canonical API로 교체.
        }

        /// <summary>
        /// 현재 상황 분석
        /// </summary>
        public Situation Analyze(BaseUnitEntity unit, TurnState turnState)
        {
            // ★ v3.8.48: 객체 풀링 — new Situation() 대신 재사용
            string unitId = unit.UniqueId;
            Situation situation;
            if (!_situationPool.TryGetValue(unitId, out situation))
            {
                situation = new Situation();
                _situationPool[unitId] = situation;
            }
            else
            {
                situation.Reset();
            }
            situation.Unit = unit;

            try
            {
                // 기본 상태
                AnalyzeUnitState(situation, unit, turnState);

                // 설정
                LoadSettings(situation, unit);

                // 무기 & 탄약
                AnalyzeWeapons(situation, unit);

                // 전장 상황
                AnalyzeBattlefield(situation, unit);

                // ★ v3.0.78: 순서 변경 - 능력 분류를 먼저 수행
                // 이유: AnalyzeTargets()에서 모든 AvailableAttacks를 기준으로 Hittable 계산
                AnalyzeAbilities(situation, unit);

                // 타겟 분석 (이제 AvailableAttacks 사용 가능)
                AnalyzeTargets(situation, unit);

                // Phase 4 ThreatDifferential — 적 → 아군 위협 매핑 사전 계산.
                //   ScoreEnemy 가 read-only 활용 (squishy 보호 우선순위).
                //   사역마 제외판 (CombatantAllies) 사용 — 사역마는 보호 우선순위 낮음.
                situation.TargetingMap = EnemyTargetingMap.Compute(situation.Enemies, situation.CombatantAllies);

                // 위치 분석
                AnalyzePosition(situation, unit, turnState);

                // 턴 상태 복사
                CopyTurnState(situation, turnState);

                // ★ v3.7.00: 사역마 분석 (Overseer 아키타입 지원)
                AnalyzeFamiliar(situation, unit);

                Log.Analysis.Debug($"[Analyzer] {situation}");
            }
            catch (Exception ex)
            {
                // ★ v3.5.36: 분석 실패 시 null 반환 - TurnOrchestrator에서 처리
                // ★ v3.8.24: InnerException 출력 (TypeInitializationException 디버깅)
                Log.Analysis.Error($"[Analyzer] Error analyzing situation: {ex.Message}");
                if (ex.InnerException != null)
                {
                    Log.Analysis.Error($"[Analyzer] Inner exception: {ex.InnerException.Message}");
                    Log.Analysis.Error($"[Analyzer] Inner stack: {ex.InnerException.StackTrace}");
                }
                Log.Analysis.Error($"[Analyzer] Stack: {ex.StackTrace}");
                return null;
            }

            return situation;
        }

        #region Analysis Methods

        private void AnalyzeUnitState(Situation situation, BaseUnitEntity unit, TurnState turnState)
        {
            situation.HPPercent = CombatCache.GetHPPercent(unit);
            // ★ v3.0.10: Commands.Empty 체크로 게임 상태가 완전히 업데이트된 후 분석됨
            // 따라서 게임 API 값을 직접 사용 (TurnState 값은 참조용)
            situation.CurrentAP = CombatAPI.GetCurrentAP(unit);
            situation.CurrentMP = CombatAPI.GetCurrentMP(unit);
            // MovementBlockedThisTurn: 이동 설정 실패 반복 후 이번 턴 이동 계획 차단 (TurnOrchestrator.NotifyMoveSetupFailed).
            //   플래너는 CanMove 로 이동 여부를 판단하므로 여기서 미러해 제자리 플랜을 유도한다.
            situation.CanMove = situation.CurrentMP > 0 && CombatAPI.CanMove(unit)
                && !(turnState?.MovementBlockedThisTurn ?? false);
            situation.CanAct = CombatAPI.CanAct(unit);

            // ★ v3.111.12: Canonical API 기반 ExtraTurn 감지.
            //   디컴파일 TurnController.GetInterruptingOrder 로직을 CombatAPI.IsExtraTurn으로 감쌈.
            //   v3.111.10 하이브리드(Harmony+threshold) 대비:
            //     - 결정적: threshold 편향(저자원 정상턴 오탐) 제거.
            //     - 즉시성: 턴 시작 직후 게임 상태 그대로 반영.
            //     - 레이싱 없음: StartUnitTurnInternal 이후 SetYellowPoint 재할당과 무관.
            situation.IsExtraTurn = CombatAPI.IsExtraTurn(unit);

            if (Main.IsDebugEnabled && situation.IsExtraTurn)
            {
                Log.Analysis.Debug($"[Analyzer] {unit.CharacterName}: Extra turn CONFIRMED (InterruptingOrder>0) — AP={situation.CurrentAP:F1}, MP={situation.CurrentMP:F1}");
            }
        }

        private void LoadSettings(Situation situation, BaseUnitEntity unit)
        {
            var settings = ModSettings.Instance;
            var charSettings = settings?.GetOrCreateSettings(unit.UniqueId, unit.CharacterName);

            situation.CharacterSettings = charSettings;
            situation.RangePreference = charSettings?.RangePreference ?? RangePreference.Adaptive;
            // ★ v3.110.11: MinSafeDistance는 WeaponRangeProfile에서 자동 계산됨 (AnalyzeWeapons 참조).
            // 초기값 0 유지, AnalyzeWeapons 이후 덮어써짐.
        }

        private void AnalyzeWeapons(Situation situation, BaseUnitEntity unit)
        {
            situation.NeedsReload = CombatAPI.NeedsReloadAnyRanged(unit);
            situation.HasRangedWeapon = CombatAPI.HasRangedWeapon(unit);
            situation.HasMeleeWeapon = CombatAPI.HasMeleeWeapon(unit);
            situation.CurrentAmmo = CombatAPI.GetCurrentAmmo(unit);
            situation.MaxAmmo = CombatAPI.GetMaxAmmo(unit);

            // ★ v3.9.24 → v3.110.11: 무기 사거리 프로필 계산 (자동 MinSafeDistance 포함)
            situation.WeaponRange = CombatAPI.GetWeaponRangeProfile(unit);

            // ★ v3.110.11: MinSafeDistance는 무기 특성 기반 자동 계산값 사용.
            // 이전(v3.110.10까지): 사용자 설정 7m 기반 → Cone 무기 봉쇄.
            // 현재: EffectiveRange × 0.3. 근접/Scatter=0, Cone r=7→2.1, 볼터 15→4.5.
            situation.MinSafeDistance = situation.WeaponRange.ClampedMinSafeDistance;

            // ★ v3.9.72: 무기 세트 로테이션 분석
            if (situation.CharacterSettings?.EnableWeaponSetRotation == true &&
                CombatAPI.HasMultipleWeaponSets(unit))
            {
                AnalyzeWeaponSets(situation, unit);
            }
        }

        /// <summary>
        /// ★ v3.9.72: 양쪽 무기 세트 분석 — 무기 정보만 수집 (능력 X, 임시 전환 X)
        ///
        /// 설계: HandsEquipmentSets에서 무기 아이템을 직접 읽어 이름/타입만 수집
        /// 능력(AbilityData)은 수집하지 않음 — 실제 전환 후 re-analysis에서 자동 수집
        /// </summary>
        private void AnalyzeWeaponSets(Situation situation, BaseUnitEntity unit)
        {
            try
            {
                situation.CurrentWeaponSetIndex = CombatAPI.GetCurrentWeaponSetIndex(unit);
                situation.WeaponSetData = WeaponSetAnalyzer.AnalyzeBothSets(unit);

                if (situation.WeaponSetData == null) return;

                situation.WeaponRotationAvailable =
                    WeaponSetAnalyzer.ShouldConsiderWeaponSwitch(unit, situation);

                if (situation.WeaponRotationAvailable)
                {
                    // ★ v3.9.88: 무기 전환 시 보너스 공격 가능 여부 감지
                    // WeaponSetChangedTrigger → ContextActionAddBonusAbilityUsage (Versatility 등)
                    situation.HasWeaponSwitchBonus = CombatAPI.HasWeaponSwitchBonusAttack(unit);

                    var set0 = situation.WeaponSetData[0];
                    var set1 = situation.WeaponSetData[1];
                    Log.Analysis.Info($"[Analyzer] ★ {unit.CharacterName}: Weapon rotation available — " +
                        $"Set0={set0.PrimaryWeaponName ?? "?"} (R={set0.HasRangedWeapon},M={set0.HasMeleeWeapon}), " +
                        $"Set1={set1.PrimaryWeaponName ?? "?"} (R={set1.HasRangedWeapon},M={set1.HasMeleeWeapon}), " +
                        $"Active=Set{situation.CurrentWeaponSetIndex}" +
                        (situation.HasWeaponSwitchBonus ? ", SwitchBonus=YES" : ""));
                }
            }
            catch (Exception ex)
            {
                Log.Analysis.Error(ex, $"[Analyzer] Weapon set analysis failed");
            }
        }

        private void AnalyzeBattlefield(Situation situation, BaseUnitEntity unit)
        {
            // 적 목록
            situation.Enemies = CombatAPI.GetEnemies(unit);

            // 아군 목록
            situation.Allies = CombatAPI.GetAllies(unit);

            // ★ v3.18.4: 사역마 제외 아군 목록 (버프/힐/서포트 타겟팅용)
            situation.CombatantAllies.Clear();
            for (int i = 0; i < situation.Allies.Count; i++)
            {
                if (!FamiliarAPI.IsFamiliar(situation.Allies[i]))
                    situation.CombatantAllies.Add(situation.Allies[i]);
            }

            // ★ v3.8.48: LINQ → CollectionHelper (0 할당, O(n))
            // ★ v3.5.29: 캐시된 거리 사용
            // ★ v3.40.8: 면역 적 제외 — NearestEnemy는 공격/이동/디버프 타겟으로 사용되므로
            //   데미지 면역 적은 최초 계산에서 배제 (12+ 폴백 경로 일괄 보호)
            situation.NearestEnemy = CollectionHelper.MinByWhere(situation.Enemies,
                e => !e.LifeState.IsDead && !CombatAPI.IsTargetImmuneToDamage(e, unit),
                e => CombatCache.GetDistance(unit, e));

            situation.NearestEnemyDistance = situation.NearestEnemy != null
                ? CombatCache.GetDistance(unit, situation.NearestEnemy)
                : float.MaxValue;

            // ★ v3.8.48: LINQ → CollectionHelper (0 할당, O(n))
            // ★ v3.18.4: 사역마 제외 (CombatantAllies 사용)
            situation.MostWoundedAlly = CollectionHelper.MinByWhere(situation.CombatantAllies,
                a => !a.LifeState.IsDead && a != unit,
                a => CombatCache.GetHPPercent(a));

            // ★ v3.1.25: 위협 분석 (아군 타겟팅 적)
            AnalyzeThreats(situation, unit);
        }

        /// <summary>
        /// ★ v3.1.25: 위협 분석 - 아군을 타겟팅하는 적 파악
        /// </summary>
        private void AnalyzeThreats(Situation situation, BaseUnitEntity unit)
        {
            int alliesUnderThreat = 0;
            int enemiesTargetingAllies = 0;

            var threatenedAllies = new HashSet<BaseUnitEntity>();

            foreach (var ally in situation.Allies)
            {
                if (ally == null || ally == unit) continue;  // 자신 제외

                foreach (var enemy in situation.Enemies)
                {
                    if (enemy == null) continue;
                    if (CombatAPI.IsTargeting(enemy, ally))
                    {
                        enemiesTargetingAllies++;
                        threatenedAllies.Add(ally);
                    }
                }
            }

            alliesUnderThreat = threatenedAllies.Count;

            situation.AlliesUnderThreat = alliesUnderThreat;
            situation.EnemiesTargetingAllies = enemiesTargetingAllies;

            if (enemiesTargetingAllies > 0)
            {
                Log.Analysis.Debug($"[Analyzer] Threat: {enemiesTargetingAllies} enemies targeting {alliesUnderThreat} allies");
            }

            // 적 오버워치 구역 감지. PartOverwatch.Contains 는 구역(AreaEffectEntity)이 살아 있을 때만 true 이고
            // 유닛의 모든 점유 노드를 확인한다 (대형 유닛 지원).
            try
            {
                int overwatchCount = 0;
                foreach (var enemy in situation.Enemies)
                {
                    if (enemy == null || enemy.LifeState.IsDead) continue;
                    var ow = enemy.GetOptional<PartOverwatch>();
                    if (ow != null && ow.Contains(unit))
                    {
                        overwatchCount++;
                    }
                }
                situation.EnemyOverwatchCount = overwatchCount;
                situation.IsInEnemyOverwatchZone = overwatchCount > 0;
                if (overwatchCount > 0 && Main.IsDebugEnabled)
                    Log.Analysis.Debug($"[Analyzer] {unit.CharacterName}: In {overwatchCount} enemy overwatch zone(s)");
            }
            catch (Exception ex)
            {
                Log.Analysis.Error(ex, "[Analyzer] Enemy overwatch zone detection failed");
            }
        }

        private void AnalyzeTargets(Situation situation, BaseUnitEntity unit)
        {
            // 공격 가능한 적 찾기
            // ★ v3.8.48: new List → Clear() (풀링된 리스트 재사용)
            situation.HittableEnemies.Clear();
            situation.MeleeHittableEnemies.Clear();  // ★ v3.8.14: 근접 공격으로 가능한 적

            // ★ v3.0.78: 모든 AvailableAttacks를 기준으로 Hittable 계산
            // 이전: 단일 참조 능력 → 쿨다운이면 Hittable=0
            // 변경: 어떤 공격이든 사용 가능하면 Hittable
            var attacks = situation.AvailableAttacks;

            // ★ v3.5.12: 폴백 로직 제거 - 디버프가 Hittable에 포함되는 문제 해결
            // 문제: FindAnyAttackAbility()가 디버프(적 분석, 빈틈 노리기)를 반환
            // 결과: Hittable=true이지만 AvailableAttacks=0 → "DPS no targets"
            // 해결: AvailableAttacks가 비어있으면 Hittable=0 (디버프는 디버프 Phase에서 사용)
            if (attacks == null || attacks.Count == 0)
            {
                Log.Analysis.Debug($"[Analyzer] No classified attacks, Hittable will be 0");
                attacks = new List<AbilityData>();  // 빈 리스트로 진행
            }
            else
            {
                Log.Analysis.Debug($"[Analyzer] Checking hittable with {attacks.Count} available attacks");
            }

            // ★ v3.8.70: 위협 범위 체크 (CombatHelpers 공통 필터에서 사용)
            bool isInThreatArea = CombatAPI.IsInThreateningArea(unit);

            // ★ v3.9.26: NormalHittableCount — DangerousAoE 제외한 일반 공격 hittable 수
            int normalHittableCount = 0;

            // 각 적에 대해 어떤 공격이든 사용 가능한지 확인
            foreach (var enemy in situation.Enemies)
            {
                if (enemy == null || enemy.LifeState.IsDead) continue;

                // ★ v3.40.6: 데미지 면역 타겟은 hittable에서 제외
                if (CombatAPI.IsTargetImmuneToDamage(enemy, unit))
                {
                    Log.Analysis.Debug($"[Analyzer] {enemy.CharacterName} IMMUNE to damage — excluded from hittable");
                    continue;
                }

                var targetWrapper = new TargetWrapper(enemy);
                bool isHittable = false;
                bool isHittableByNormal = false;  // ★ v3.9.26: 일반 공격으로 hittable
                string hittableBy = null;

                foreach (var attack in attacks)
                {
                    if (attack == null) continue;
                    // ★ v3.8.70: 공통 필터 (AttackPlanner와 동기화 — CombatHelpers 중앙집중)
                    if (CombatHelpers.ShouldExcludeFromAttack(attack, isInThreatArea)) continue;
                    // Analyzer 전용 필터 (Hittable 계산 특화)
                    if (AbilityDatabase.IsGapCloser(attack)) continue;
                    if (AbilityDatabase.IsDOTIntensify(attack)) continue;
                    if (AbilityDatabase.IsChainEffect(attack)) continue;
                    // ★ v3.9.24: DangerousAoE 제외 삭제 — 방향성 AoE 안전 체크 구현 완료로
                    // ★ v3.9.26: 대신 DangerousAoE 여부를 추적하여 NormalHittableCount에서 구분
                    bool isDangerousAoE = AbilityDatabase.IsDangerousAoE(attack);

                    // ★ v3.1.19: Point 타겟 AOE 처리 개선
                    if (CombatAPI.IsPointTargetAbility(attack))
                    {
                        var patternInfo = CombatAPI.GetPatternInfo(attack);
                        if (patternInfo == null || !patternInfo.IsValid) continue;

                        // ★ v3.5.98: 타일 단위로 통일
                        int castRange = CombatAPI.GetAbilityRangeInTiles(attack);  // 타일
                        float patternRadius = patternInfo.Radius;                   // 타일
                        float effectiveRange;

                        // ★ v3.8.08 -> v3.8.32: Ray/Cone/Sector 패턴은 시전자에서 뻗어나가는 패턴
                        // - 무기 사거리로 "타겟 지점"을 지정할 수 있지만
                        // - 실제 효과는 patternRadius만큼만 닿음 (caster에서 시작)
                        // - ★ v3.8.32 FIX: IsDirectional 대신 CanBeDirectional 사용
                        //   IsDirectional은 "방향 지정 여부"이고, CanBeDirectional은 "패턴 타입"
                        //   Ray는 IsDirectional=false여도 caster에서 발사됨!
                        bool canBeDirectionalPattern = patternInfo.CanBeDirectional;  // Ray/Cone/Sector

                        if (canBeDirectionalPattern)
                        {
                            // Ray/Cone/Sector: caster에서 시작하여 patternRadius만큼 뻗음
                            // 적이 patternRadius 내에 있어야 실제로 맞음
                            effectiveRange = patternRadius;
                            Log.Analysis.Debug($"[Analyzer] {attack.Name}: Ray/Cone/Sector pattern, effective range={patternRadius:F0} tiles (not weapon range!)");
                        }
                        else if (castRange >= 1000)  // Unlimited range (Circle AOE)
                        {
                            // ★ v3.5.99: Unlimited = 맵 어디든 타겟 가능
                            // 적 위치를 직접 타겟하면 AOE 반경 내에 항상 포함됨 (거리 0)
                            // 따라서 거리 제한 없이 모든 적이 Hittable
                            effectiveRange = 10000f;  // 사실상 무제한
                            Log.Analysis.Debug($"[Analyzer] {attack.Name}: Unlimited range, AOE r={patternRadius:F0} tiles");
                        }
                        else
                        {
                            effectiveRange = castRange + patternRadius;
                        }

                        // ★ v3.5.98: 타일 단위 거리 비교
                        float dist = CombatCache.GetDistanceInTiles(unit, enemy);  // 타일
                        if (dist > effectiveRange)
                        {
                            Log.Analysis.Debug($"[Analyzer] {attack.Name}: Too far ({dist:F1} > {effectiveRange:F1} tiles)");
                            continue;
                        }

                        // ★ v3.8.70: IsAoESafe → IsAttackSafeForTarget (반경+scatter 통합)
                        if (!CombatHelpers.IsAttackSafeForTarget(attack, unit, enemy, situation.Allies))
                        {
                            Log.Analysis.Debug($"[Analyzer] Attack unsafe: {attack.Name} -> {enemy.CharacterName}");
                            continue;
                        }

                        // ★ v3.6.9: AOE 높이 차이 체크 추가
                        // 게임 로직: Circle=1.6m, Directional=0.3m 초과 시 효과 없음
                        if (!CombatAPI.IsAoEHeightInRange(attack, unit, enemy))
                        {
                            Log.Analysis.Debug($"[Analyzer] AOE height failed: {attack.Name} -> {enemy.CharacterName}");
                            continue;
                        }

                        // ★ v3.5.13: Point AOE에 대해 LOS 체크 추가
                        // ★ v3.9.92: DangerousAoE 방향성 패턴 (Cone/Ray) — CanTargetEnemies=false 처리
                        // enemy.Position이 RangeCells(클릭 사거리=3) 밖이지만 패턴 반경(6) 안일 수 있음
                        // → 클릭 사거리 내 방향 포인트로 CanUseAbilityOnPoint 검증
                        if (isDangerousAoE && canBeDirectionalPattern
                            && attack.Blueprint != null && !attack.Blueprint.CanTargetEnemies
                            && castRange > 0)
                        {
                            var casterPos = unit.Position;
                            var toEnemy = enemy.Position - casterPos;
                            float distMeters = toEnemy.magnitude;
                            if (distMeters < 0.01f) continue;
                            var dirNorm = toEnemy / distMeters;

                            float clickRangeMeters = CombatAPI.TilesToMeters(castRange);
                            float targetDist = Math.Min(clickRangeMeters * 0.95f, distMeters);
                            var directionPoint = casterPos + dirNorm * targetDist;

                            string aoeReason;
                            if (!CombatAPI.CanUseAbilityOnPoint(attack, directionPoint, out aoeReason))
                            {
                                Log.Analysis.Debug($"[Analyzer] DangerousAoE direction failed: {attack.Name} -> {enemy.CharacterName} ({aoeReason})");
                                continue;
                            }
                        }
                        else
                        {
                            // 기존 로직: 적 위치를 타겟 포인트로 CanUseAbilityOn 체크
                            // ★ v3.5.29: 캐시 사용
                            var pointTarget = new TargetWrapper(enemy.Position);
                            string aoeReason;
                            if (!CombatCache.CanUseAbilityOn(attack, pointTarget, out aoeReason))
                            {
                                Log.Analysis.Debug($"[Analyzer] AOE LOS failed: {attack.Name} -> {enemy.CharacterName} ({aoeReason})");
                                continue;
                            }
                        }

                        isHittable = true;
                        if (!isDangerousAoE) isHittableByNormal = true;
                        hittableBy = $"{attack.Name} (AOE r={patternInfo.Radius:F0})";
                        break;
                    }

                    // ★ v3.5.29: 캐시 사용
                    // ★ v3.6.13: 실패 시 이유 로깅 추가
                    string reason;
                    if (CombatCache.CanUseAbilityOn(attack, targetWrapper, out reason))
                    {
                        // ★ v3.8.70: 안전성 체크 (scatter safety 포함)
                        if (!CombatHelpers.IsAttackSafeForTarget(attack, unit, enemy, situation.Allies))
                        {
                            Log.Analysis.Debug($"[Analyzer] Attack unsafe: {attack.Name} -> {enemy.CharacterName}");
                            continue;
                        }
                        isHittable = true;
                        if (!isDangerousAoE) isHittableByNormal = true;
                        hittableBy = attack.Name;
                        break;
                    }
                    else
                    {
                        // ★ v3.6.13: 원거리 공격 실패 시 원인 로깅 (디버깅용)
                        float distTiles = CombatCache.GetDistanceInTiles(unit, enemy);
                        float rangeTiles = CombatAPI.GetAbilityRangeInTiles(attack);
                        Log.Analysis.Debug($"[Analyzer] CanUse failed: {attack.Name} -> {enemy.CharacterName} ({reason}), dist={distTiles:F1} tiles, range={rangeTiles:F0} tiles");
                    }
                }

                if (isHittable)
                {
                    situation.HittableEnemies.Add(enemy);
                    if (isHittableByNormal) normalHittableCount++;
                    Log.Analysis.Debug($"[Analyzer] {enemy.CharacterName} hittable by {hittableBy}{(isHittableByNormal ? "" : " (DangerousAoE only)")}");
                }
            }

            // ★ v3.8.14: 근접 선호 캐릭터의 경우, 폴백 전에 근접 공격으로 타격 가능한 적 저장
            // 폴백이 원거리 공격을 추가하면, 근접 캐릭터가 "공격 가능"으로 판단하여 접근 안 함
            // MeleeHittableEnemies는 "실제 근접 공격이 닿는 적"을 추적
            if (situation.RangePreference == RangePreference.PreferMelee)
            {
                // ★ v3.8.48: new List → Clear+AddRange (풀링된 리스트 재사용)
                situation.MeleeHittableEnemies.Clear();
                for (int i = 0; i < situation.HittableEnemies.Count; i++)
                    situation.MeleeHittableEnemies.Add(situation.HittableEnemies[i]);
            }

            // Hittable 결과 로깅
            if (situation.HittableEnemies.Count == 0 && situation.Enemies?.Count > 0)
            {
                Log.Analysis.Debug($"[Analyzer] No hittable enemies! (total={situation.Enemies.Count}, attacks={attacks?.Count ?? 0})");

                // ★ v3.0.79: RangeFilter 폴백 - 필터링된 공격으로 못 맞추면 전체 공격으로 재시도
                // 예: PreferMelee인데 일격이 쿨다운이면, 원거리 공격(죽음의 속삭임)도 허용
                // ★ v3.5.12: Debuff 제외 - 빈틈 노리기 같은 디버프가 Hittable 계산에 포함되는 문제
                var allAttacks = CombatAPI.GetAvailableAbilities(unit)
                    .Where(a => a.Blueprint?.CanTargetEnemies == true || a.Weapon != null)
                    .Where(a => !AbilityDatabase.IsReload(a))
                    .Where(a => !AbilityDatabase.IsTurnEnding(a))
                    .Where(a => !AbilityDatabase.IsHealing(a))
                    .Where(a => !AbilityDatabase.IsGapCloser(a))  // ★ v3.0.83: GapCloser 제외
                    .Where(a => !AbilityDatabase.IsMarker(a))     // ★ v3.0.84: Marker 제외 (실제 공격 아님)
                    // 원거리 전용은 하드 제약이므로 폴백에서도 근접 공격을 되살리지 않는다
                    .Where(a => situation.RangePreference != RangePreference.PreferRanged || !a.IsMelee)
                    .Where(a => {
                        var timing = AbilityDatabase.GetTiming(a);
                        return timing != AbilityTiming.PreCombatBuff &&
                               timing != AbilityTiming.PreAttackBuff &&
                               timing != AbilityTiming.PositionalBuff &&
                               timing != AbilityTiming.Debuff;  // ★ v3.5.12: Debuff 제외
                    })
                    .ToList();

                if (allAttacks.Count > attacks?.Count)
                {
                    Log.Analysis.Info($"[Analyzer] ★ RangeFilter fallback: trying {allAttacks.Count} unfiltered attacks");

                    foreach (var enemy in situation.Enemies)
                    {
                        if (enemy == null || enemy.LifeState.IsDead) continue;
                        if (situation.HittableEnemies.Contains(enemy)) continue;
                        // ★ v3.40.6: fallback에서도 면역 타겟 제외
                        if (CombatAPI.IsTargetImmuneToDamage(enemy, unit)) continue;

                        var targetWrapper = new TargetWrapper(enemy);

                        foreach (var attack in allAttacks)
                        {
                            if (attack == null) continue;
                            // ★ v3.8.70: fallback에도 공통 필터 + 안전 체크 적용
                            if (CombatHelpers.ShouldExcludeFromAttack(attack, isInThreatArea)) continue;

                            // ★ v3.5.29: 캐시 사용
                            string reason;
                            if (CombatCache.CanUseAbilityOn(attack, targetWrapper, out reason))
                            {
                                // ★ v3.8.70: 안전성 체크 (scatter safety 포함)
                                if (!CombatHelpers.IsAttackSafeForTarget(attack, unit, enemy, situation.Allies))
                                    continue;

                                // ★ v3.9.14: AOE 높이 차이 체크 (메인 루프와 동일 기준)
                                if (CombatAPI.IsPointTargetAbility(attack) && !CombatAPI.IsAoEHeightInRange(attack, unit, enemy))
                                {
                                    Log.Analysis.Debug($"[Analyzer] Fallback AOE height failed: {attack.Name} -> {enemy.CharacterName}");
                                    continue;
                                }

                                situation.HittableEnemies.Add(enemy);
                                // 폴백으로 추가된 적도 NormalHittableCount 에 반영 — DangerousAoE(고폭발 점표적)만
                                // 제외. 누락 시 NeedsReplan/TacticalOptionEvaluator 가 hittable=0 으로 오판한다.
                                if (!AbilityDatabase.IsDangerousAoE(attack)) normalHittableCount++;
                                Log.Analysis.Debug($"[Analyzer] {enemy.CharacterName} hittable by {attack.Name} (fallback)");

                                // ★ 폴백으로 찾은 공격을 AvailableAttacks에 추가
                                if (!situation.AvailableAttacks.Contains(attack))
                                {
                                    situation.AvailableAttacks.Add(attack);
                                    Log.Analysis.Info($"[Analyzer] Added fallback attack: {attack.Name}");
                                }
                                break;
                            }
                        }
                    }

                    if (situation.HittableEnemies.Count > 0)
                    {
                        Log.Analysis.Info($"[Analyzer] Fallback success! Hittable: {situation.HittableEnemies.Count}/{situation.Enemies.Count}");
                    }
                }
            }
            else
            {
                Log.Analysis.Debug($"[Analyzer] Hittable: {situation.HittableEnemies.Count}/{situation.Enemies?.Count ?? 0}");
            }

            // NormalHittableCount — DangerousAoE 제외한 일반 공격 hittable 수. 폴백이 적을 추가한 뒤
            // 최종 집계해야 한다(폴백 전에 set 하면 폴백 추가분이 누락되어 hittable=0 으로 오판).
            situation.NormalHittableCount = normalHittableCount;

            // ★ v3.1.21: 최적 타겟 선택 - TargetScorer 기반 Role별 가중치 적용
            var role = situation.CharacterSettings?.Role ?? AIRole.Auto;
            var effectiveRole = role == AIRole.Auto ? AIRole.DPS : role;
            situation.BestTarget = situation.HittableEnemies.Count > 0
                ? TargetScorer.SelectBestEnemy(situation.HittableEnemies, situation, effectiveRole)
                : situation.NearestEnemy;  // 폴백: 가장 가까운 적

            // ★ v3.0.78: PrimaryAttack 선택 (BestTarget 설정 후)
            // 이전: AnalyzeAbilities()에서 선택 → BestTarget=null
            // 변경: AnalyzeTargets() 끝에서 선택 → BestTarget 활용 가능
            situation.PrimaryAttack = SelectPrimaryAttack(situation, unit);

            // 처치 가능 여부
            if (situation.BestTarget != null && situation.PrimaryAttack != null)
            {
                situation.CanKillBestTarget = CombatAPI.CanKillInOneHit(situation.PrimaryAttack, situation.BestTarget);
            }

            // ★ v3.113.0 (I1): MovementPlanner 우회 게이트 핫패스 캐시 선계산.
            ComputeBypassGateScores(situation, effectiveRole);
        }

        /// <summary>
        /// ★ v3.113.0 (I1): MovementPlanner 우회 게이트용 최고 점수 선계산.
        /// 기존: MovementPlanner 가 매 호출 시 ScoreEnemy 를 enemies × 2 만큼 반복.
        /// 현재: AnalyzeTargets 에서 1회 계산 → 캐시.
        /// 행동 변화 없음 — bypass 조건 동일, 결과 동일.
        /// </summary>
        private static void ComputeBypassGateScores(Situation situation, AIRole effectiveRole)
        {
            if (situation.Enemies == null || situation.HittableEnemies == null) return;
            if (situation.HittableEnemies.Count == 0) return;
            if (situation.Enemies.Count == situation.HittableEnemies.Count) return; // 전부 Hittable

            float bestH = float.MinValue;
            foreach (var e in situation.HittableEnemies)
            {
                if (e == null || e.LifeState.IsDead) continue;
                float s = TargetScorer.ScoreEnemy(e, situation, effectiveRole);
                if (s > bestH) bestH = s;
            }

            float bestN = float.MinValue;
            BaseUnitEntity bestNu = null;
            foreach (var e in situation.Enemies)
            {
                if (e == null || e.LifeState.IsDead) continue;
                if (situation.HittableEnemies.Contains(e)) continue;
                float s = TargetScorer.ScoreEnemy(e, situation, effectiveRole);
                if (s > bestN) { bestN = s; bestNu = e; }
            }

            situation.BestHittableScore = bestH;
            situation.BestNonHittableScore = bestN;
            situation.BestNonHittableEnemy = bestNu;
        }

        /// <summary>
        /// ★ v3.110.18: 아군들의 "가장 가까운 적까지 거리" 평균. 자신 제외.
        /// formation 전방 오프셋 계산의 기준값. FrontlineCalculator centroid 모델 대체.
        /// </summary>
        private static float ComputeAvgAllyDistanceToNearestEnemy(
            System.Collections.Generic.List<BaseUnitEntity> allies,
            System.Collections.Generic.List<BaseUnitEntity> enemies,
            BaseUnitEntity self)
        {
            if (allies == null || allies.Count == 0 || enemies == null || enemies.Count == 0)
                return 0f;

            float sum = 0f;
            int count = 0;
            foreach (var ally in allies)
            {
                if (ally == null || ally == self || ally.LifeState.IsDead) continue;
                float minDist = float.MaxValue;
                foreach (var enemy in enemies)
                {
                    if (enemy == null || enemy.LifeState.IsDead) continue;
                    float d = CombatCache.GetDistance(ally, enemy);
                    if (d < minDist) minDist = d;
                }
                if (minDist < float.MaxValue)
                {
                    sum += minDist;
                    count++;
                }
            }

            return count > 0 ? sum / count : 0f;
        }

        private void AnalyzePosition(Situation situation, BaseUnitEntity unit, TurnState turnState)
        {
            // ★ v3.8.80: continuation 턴 캐시 - 같은 유닛/라운드에서 이미 계산한 formation 재사용
            // 적은 아군 턴 도중 이동하지 않으므로 아군 평균 적 거리는 동일
            // ★ v3.110.18: FrontlineCalculator 제거 — centroid/frontline 모델 대신 아군 평균 적 거리만 사용
            string unitId = unit.UniqueId;
            int currentRound = turnState?.CombatRound ?? -1;
            bool isContinuation = turnState != null && turnState.ActionCount > 0
                                  && unitId == _cachedMapUnitId
                                  && currentRound == _cachedMapRound
                                  && _cachedAvgValid;

            if (isContinuation)
            {
                situation.AvgAllyDistanceToNearestEnemy = _cachedAvgAllyDistToEnemy;
                if (Main.IsDebugEnabled)
                    Log.Analysis.Debug($"[Analyzer] Continuation turn — reusing cached formation (avgAllyDist={_cachedAvgAllyDistToEnemy:F1}m)");
            }
            else
            {
                situation.AvgAllyDistanceToNearestEnemy = ComputeAvgAllyDistanceToNearestEnemy(situation.Allies, situation.Enemies, unit);

                _cachedMapUnitId = unitId;
                _cachedMapRound = currentRound;
                _cachedAvgAllyDistToEnemy = situation.AvgAllyDistanceToNearestEnemy;
                _cachedAvgValid = true;

                if (Main.IsDebugEnabled)
                    Log.Analysis.Debug($"[Analyzer] Formation: avgAllyDistToNearestEnemy={situation.AvgAllyDistanceToNearestEnemy:F1}m");
            }

            // ★ v3.111.0 Phase 5: 적 예상 이동 위치 — 같은 유닛/라운드에서 재사용
            //   UsePredictiveMovement(캐릭터별 설정, 기본 켜짐)가 꺼지면 예측을 쓰지 않는다.
            //   기존에는 이 설정이 UI 에만 있고 로직에서 읽히지 않아, 꺼도 아무 일이 없었다(거짓 설정).
            //   끄면 엄폐/노출이 적의 현재 위치 기준으로만 평가된다(= 예측 없던 시절 동작).
            bool usePrediction = situation.CharacterSettings?.UsePredictiveMovement ?? true;
            if (!usePrediction)
            {
                situation.PredictedMoves = null;
                _cachedPredictedMoves = null;
            }
            else if (isContinuation && _cachedPredictedMoves != null)
            {
                situation.PredictedMoves = _cachedPredictedMoves;
            }
            else
            {
                situation.PredictedMoves = PredictedEnemyMoves.Compute(situation.Enemies);
                _cachedPredictedMoves = situation.PredictedMoves;
            }

            // ★ v3.111.0 Phase 5: MovementAPI.EvaluatePosition이 정적 필드로 접근
            CompanionAI_v3.GameInterface.MovementAPI.SetPredictedMoves(situation.PredictedMoves);

            // ★ CombatAPI.ShouldRetreat 사용
            situation.IsInDanger = CombatAPI.ShouldRetreat(
                unit,
                situation.RangePreference,
                situation.NearestEnemyDistanceTiles,
                situation.MinSafeDistance);

            // ★ v3.9.70: 피해를 주는 AoE 구역 감지 (워프 피해, 화염 구역 등)
            situation.IsInDamagingAoE = CombatAPI.IsUnitInDamagingAoE(unit);
            if (situation.IsInDamagingAoE)
            {
                Log.Analysis.Info($"[Analyzer] ★ {unit.CharacterName}: Standing in DAMAGING AoE! Evacuation needed.");
            }

            // ★ v3.9.70: 사이킥 사용 불가 구역 감지 (Inert Warp Effect)
            // 사이커 캐릭터가 이 구역에 있으면 모든 사이킥 능력이 차단됨
            if (CombatAPI.HasPsychicAbilities(unit) && CombatAPI.IsUnitInPsychicNullZone(unit))
            {
                situation.IsInPsychicNullZone = true;
                Log.Analysis.Info($"[Analyzer] ★ {unit.CharacterName}: In PSYCHIC NULL ZONE! All psychic abilities blocked. Evacuation needed.");
            }

            // 이동 필요: 공격 가능한 적 없음
            // ★ v3.0.93: MP > 0 체크 추가 - MP 없으면 이동 불가능하므로 NeedsReposition=false
            situation.NeedsReposition = !situation.HasHittableEnemies && situation.HasLivingEnemies && situation.CurrentMP > 0;

            // ★ v3.9.28: 엄폐 분석 — 실제 GetWarhammerLos 기반 (기존 거리 추정 교체)
            if (situation.NearestEnemy != null)
            {
                try
                {
                    var unitNode = unit.Position.GetNearestNodeXZ() as CustomGridNodeBase;
                    var enemyNode = situation.NearestEnemy.Position.GetNearestNodeXZ() as CustomGridNodeBase;
                    if (unitNode != null && enemyNode != null)
                    {
                        var los = LosCalculations.GetWarhammerLos(
                            enemyNode, situation.NearestEnemy.SizeRect,
                            unitNode, unit.SizeRect);
                        situation.HasCover = los.CoverType != LosCalculations.CoverType.None;
                    }
                }
                catch { }
            }

            // v3.117.57: BetterPositionAvailable dead flag 제거 — setter only, reader 0 (전체 코드베이스 grep 확인).
            //   FindRetreatPositionSync 호출은 boolean 산출 외 효과 없었음 → 매 분석 1.5초 절감.
        }

        private void AnalyzeAbilities(Situation situation, BaseUnitEntity unit)
        {
            var allAbilities = CombatAPI.GetAvailableAbilities(unit);

            // ★ v3.0.20: 디버그용 능력 분류 로깅
            Log.Analysis.Debug($"[Analyzer] {unit.CharacterName}: Analyzing {allAbilities.Count} abilities");

            foreach (var ability in allAbilities)
            {
                // ★ LESSONS_LEARNED 10.3: Veil 체크 - 사이킥 능력 안전성
                if (CombatAPI.IsPsychicAbility(ability) && !CombatAPI.IsPsychicSafeToUse(ability))
                {
                    Log.Analysis.Debug($"[Analyzer] Blocked psychic {CombatAPI.GetAbilityDisplayName(ability)}: Veil too high ({CombatAPI.GetVeilThickness()})");
                    continue;  // 이 능력 스킵
                }

                // 자해(HP 코스트) 능력 게이트 — HP가 임계값 미만이면 어떤 분류 목록에도 넣지 않음.
                // 정책은 CombatAPI.IsSelfDamageBlockedAtHP 로 중앙화(관통 원인 1: 분석기 수집과
                // 플래너 raw 재조회 FindAnyAttackAbility/GetZeroAPAttacks 가 동일 게이트 공유).
                // 임계값 = DB 등록값 우선(예: Bloodletting 60), 없으면 SC 기본값. 리플랜마다 재평가되어
                // 연속 시전은 HP 하락과 함께 자연 중단. (미등록 자해가 threshold 0 버프로 분류돼 죽을 때까지
                // 재시전되던 Kibellah 제보 케이스 차단.)
                if (CombatAPI.IsSelfDamageBlockedAtHP(ability, situation.HPPercent))
                {
                    Log.Analysis.Info($"[Analyzer] Blocked self-damage {CombatAPI.GetAbilityDisplayName(ability)}: HP {situation.HPPercent:F0}% < threshold {CombatAPI.GetSelfDamageHPThreshold(ability):F0}%");
                    continue;
                }

                var timing = AbilityDatabase.GetTiming(ability);

                // ★ v3.0.20: 분류 과정 디버그 로깅
                // ★ v3.0.88: CanTargetSelf, CanTargetPoint, Range 추가
                // ★ v3.5.98: AOE 반경 정보 추가 (타일 단위)
                var bp = ability.Blueprint;
                float aoERadius = CombatAPI.GetAoERadius(ability);  // 타일 단위
                string rangeInfo = bp?.Range.ToString() ?? "Unknown";
                if (aoERadius > 0)
                    rangeInfo += $" (AOE r={aoERadius:F0} tiles)";

                // ★ v3.7.30: 블루프린트 캐시에 자동 추가 + GUID 로깅
                Data.BlueprintCache.CacheAbility(ability);
                string guid = bp?.AssetGuid?.ToString() ?? "null";
                Log.Analysis.Debug($"[Analyzer] Ability: {CombatAPI.GetAbilityDisplayName(ability)} [{guid}] -> Timing={timing}, " +
                    $"CanTargetSelf={bp?.CanTargetSelf}, CanTargetFriends={bp?.CanTargetFriends}, " +
                    $"CanTargetEnemies={bp?.CanTargetEnemies}, CanTargetPoint={bp?.CanTargetPoint}, " +
                    $"Range={rangeInfo}, Weapon={ability.Weapon != null}");

                switch (timing)
                {
                    case AbilityTiming.Reload:
                        // 벨트 채우기는 무기 탄약(CurrentAmmo)을 채우지 않으므로 단일 재장전 슬롯을 차지하면 안 된다.
                        if (situation.ReloadAbility == null && !CombatAPI.IsGrenadeBeltReload(ability))
                            situation.ReloadAbility = ability;
                        break;

                    case AbilityTiming.Healing:
                        situation.AvailableHeals.Add(ability);
                        break;

                    case AbilityTiming.SelfDamage:
                        // ★ v3.0.39: 자해 스킬 - HP 임계값 이상이면 버프로 사용 가능
                        {
                            float hpThreshold = AbilityDatabase.GetHPThreshold(ability);
                            if (hpThreshold > 0 && situation.HPPercent < hpThreshold)
                            {
                                Log.Analysis.Debug($"[Analyzer] Blocked SelfDamage {CombatAPI.GetAbilityDisplayName(ability)}: HP {situation.HPPercent:F0}% < threshold {hpThreshold}%");
                                break;  // HP 부족 - 추가하지 않음
                            }
                            // HP 충분하면 버프로 추가 (TurnPlanner에서 상황에 맞게 사용)
                            if (!AllyStateCache.HasBuff(unit, ability))
                            {
                                situation.AvailableBuffs.Add(ability);
                                Log.Analysis.Debug($"[Analyzer] SelfDamage available: {CombatAPI.GetAbilityDisplayName(ability)} (HP={situation.HPPercent:F0}% >= {hpThreshold}%)");
                            }
                        }
                        break;

                    case AbilityTiming.PreCombatBuff:
                    case AbilityTiming.PreAttackBuff:
                        // ★ v3.18.20: HP 임계값 체크 (OathOfVengeance 등 wound 소모 버프)
                        {
                            float hpThreshold = AbilityDatabase.GetHPThreshold(ability);
                            if (hpThreshold > 0 && situation.HPPercent < hpThreshold)
                            {
                                Log.Analysis.Debug($"[Analyzer] Blocked {timing} {CombatAPI.GetAbilityDisplayName(ability)}: HP {situation.HPPercent:F0}% < threshold {hpThreshold}%");
                                break;
                            }
                            // 이미 활성화된 버프 제외
                            if (!AllyStateCache.HasBuff(unit, ability))
                            {
                                situation.AvailableBuffs.Add(ability);
                                // ★ v3.9.20: PreCombatBuff 공격/방어 자동 분류 (진단 + 캐시 워밍)
                                if (timing == AbilityTiming.PreCombatBuff)
                                {
                                    bool isDef = AbilityDatabase.IsDefensiveBuff(ability);
                                    bool isOff = AbilityDatabase.IsOffensiveBuff(ability);
                                    string buffType = isDef && isOff ? "Mixed"
                                        : isDef ? "Defensive" : isOff ? "Offensive" : "Unclassified";
                                    Log.Analysis.Debug($"[Analyzer] BuffClassify: {CombatAPI.GetAbilityDisplayName(ability)} → {buffType}");
                                }
                            }
                        }
                        break;

                    case AbilityTiming.PostFirstAction:
                        // ★ v3.34.0: 모든 PostFirstAction 스킬을 수집 (RunAndGun은 호환성 유지)
                        situation.PostFirstActionAbilities.Add(ability);
                        if (AbilityDatabase.IsRunAndGun(ability) && situation.RunAndGunAbility == null)
                        {
                            situation.RunAndGunAbility = ability;
                        }
                        // ★ v3.34.0: MP 회복 능력 감지 (RunAndGun이 아닌 MP 회복 PostFirstAction)
                        // RecklessRush 등: 이동 전 선제 사용하여 MP 확보 가능
                        if (situation.MPBuffAbility == null && !AbilityDatabase.IsRunAndGun(ability))
                        {
                            float mpRec = CombatAPI.GetAbilityMPRecovery(ability);
                            if (mpRec > 0f)
                            {
                                situation.MPBuffAbility = ability;
                                situation.MPBuffExpectedRecovery = mpRec;
                            }
                        }
                        break;

                    case AbilityTiming.Debuff:
                        situation.AvailableDebuffs.Add(ability);
                        break;

                    // ★ v3.0.21: 위치 타겟 버프 (전방/보조/후방 구역)
                    case AbilityTiming.PositionalBuff:
                        // ★ v3.7.30: AbilityMultiTarget 컴포넌트가 있으면 제외 (실명 공격 — 활공 등)
                        // MultiTarget 능력은 FamiliarAbilities에서만 처리됨
                        // ★ v3.8.62: BlueprintCache 캐시 사용 (GetComponent O(n) → O(1))
                        if (Data.BlueprintCache.IsMultiTarget(ability))
                        {
                            Log.Analysis.Debug($"[Analyzer] Excluded MultiTarget from PositionalBuff: {CombatAPI.GetAbilityDisplayName(ability)}");
                            break;
                        }
                        situation.AvailablePositionalBuffs.Add(ability);
                        break;

                    // ★ v3.0.23: 구역 강화 스킬 (Stratagem)
                    case AbilityTiming.Stratagem:
                        situation.AvailableStratagems.Add(ability);
                        break;

                    // ★ v3.0.33: 마킹 스킬 (공격 전 적 지정)
                    // ★ v3.0.42: HP 임계값 체크 추가 (BloodOath 등 HP 비용 마커)
                    case AbilityTiming.Marker:
                        {
                            float hpThreshold = AbilityDatabase.GetHPThreshold(ability);
                            if (hpThreshold > 0 && situation.HPPercent < hpThreshold)
                            {
                                Log.Analysis.Debug($"[Analyzer] Blocked Marker {CombatAPI.GetAbilityDisplayName(ability)}: HP {situation.HPPercent:F0}% < threshold {hpThreshold}%");
                                break;  // HP 부족 - 추가하지 않음
                            }
                            situation.AvailableMarkers.Add(ability);
                            Log.Analysis.Debug($"[Analyzer] Marker available: {CombatAPI.GetAbilityDisplayName(ability)}");
                        }
                        break;

                    // ★ v3.0.96: 특수 능력 처리 (DOT 강화, 연쇄 효과)
                    // ★ 중요: AvailableAttacks에도 추가해야 Hittable 체크에 포함됨!
                    // 이전 버그: AvailableSpecialAbilities에만 추가 → Hittable=0 → 공격 스킵
                    case AbilityTiming.DOTIntensify:
                    case AbilityTiming.ChainEffect:
                        situation.AvailableSpecialAbilities.Add(ability);
                        situation.AvailableAttacks.Add(ability);  // ★ v3.0.96: Hittable 체크용
                        Log.Analysis.Debug($"[Analyzer] Special attack added: {CombatAPI.GetAbilityDisplayName(ability)} (Timing={timing})");
                        break;

                    // ★ v3.0.38: 명시적 타이밍 처리 추가
                    // HeroicAct, DesperateMeasure, Taunt, RighteousFury -> AvailableBuffs
                    // (TurnPlanner에서 AbilityDatabase.IsXXX()로 필터링)
                    case AbilityTiming.HeroicAct:
                    case AbilityTiming.DesperateMeasure:  // ★ v3.21.4: Momentum 25 궁극기 — PlanUltimate에서 IsUltimateAbility()로 탐색
                    case AbilityTiming.Taunt:
                    case AbilityTiming.RighteousFury:
                        situation.AvailableBuffs.Add(ability);
                        break;

                    // ★ v3.0.88: TurnEnding은 HP 임계값 체크 필요 (VeilOfBlades 등 HP 소모)
                    case AbilityTiming.TurnEnding:
                        {
                            float hpThreshold = AbilityDatabase.GetHPThreshold(ability);
                            if (hpThreshold > 0 && situation.HPPercent < hpThreshold)
                            {
                                Log.Analysis.Debug($"[Analyzer] Blocked TurnEnding {CombatAPI.GetAbilityDisplayName(ability)}: HP {situation.HPPercent:F0}% < threshold {hpThreshold}%");
                                break;  // HP 부족 - 추가하지 않음
                            }
                            situation.AvailableBuffs.Add(ability);
                        }
                        break;

                    // Finisher, GapCloser -> AvailableAttacks
                    // (TurnPlanner에서 AbilityDatabase.IsXXX()로 필터링)
                    case AbilityTiming.Finisher:
                        situation.AvailableAttacks.Add(ability);
                        break;

                    case AbilityTiming.GapCloser:
                        // ★ v3.7.29: AbilityMultiTarget 컴포넌트가 있으면 제외 (GUID 매칭보다 확실)
                        // MultiTarget 능력은 FamiliarAbilities에서만 처리됨
                        // ★ v3.8.62: BlueprintCache 캐시 사용
                        if (Data.BlueprintCache.IsMultiTarget(ability))
                        {
                            Log.Analysis.Debug($"[Analyzer] Excluded MultiTarget ability (component): {CombatAPI.GetAbilityDisplayName(ability)}");
                            break;
                        }
                        // ★ v3.7.27: 명시적 체크도 유지 (이름/GUID 기반)
                        if (FamiliarAbilities.IsMultiTargetFamiliarAbility(ability))
                        {
                            Log.Analysis.Debug($"[Analyzer] Excluded MultiTarget familiar ability: {CombatAPI.GetAbilityDisplayName(ability)}");
                            break;
                        }
                        situation.AvailableAttacks.Add(ability);
                        break;

                    // ★ v3.7.27: FamiliarOnly -> FamiliarAbilities에서만 처리 (AvailableAttacks에 추가 안 함)
                    case AbilityTiming.FamiliarOnly:
                        Log.Analysis.Debug($"[Analyzer] FamiliarOnly ability skipped: {CombatAPI.GetAbilityDisplayName(ability)}");
                        break;

                    // DangerousAoE -> AvailableAttacks (주의해서 사용)
                    case AbilityTiming.DangerousAoE:
                        Log.Analysis.Debug($"[Analyzer] DangerousAoE: {CombatAPI.GetAbilityDisplayName(ability)} - added with caution");
                        situation.AvailableAttacks.Add(ability);
                        break;

                    // Emergency -> AvailableHeals (긴급 힐)
                    case AbilityTiming.Emergency:
                        situation.AvailableHeals.Add(ability);
                        break;

                    // ★ v3.21.4: CrowdControl -> AvailableDebuffs (Stun, Paralysis 등)
                    // CC는 디버프의 하위집합 → PlanDebuff() 경로에서 소비됨
                    case AbilityTiming.CrowdControl:
                        situation.AvailableDebuffs.Add(ability);
                        Log.Analysis.Debug($"[Analyzer] CrowdControl: {CombatAPI.GetAbilityDisplayName(ability)} -> Debuffs");
                        break;

                    // ★ v3.21.4: Grenade -> AvailableAttacks (수류탄, 투척)
                    // AoE 분류 코드에서 point-target AoE 감지 → 클러스터 최적화에 포함
                    case AbilityTiming.Grenade:
                        situation.AvailableAttacks.Add(ability);
                        Log.Analysis.Debug($"[Analyzer] Grenade: {CombatAPI.GetAbilityDisplayName(ability)} -> Attacks");
                        break;

                    default:
                        // Normal 등 기타 공격 능력 분류
                        if (IsAttackAbility(ability, situation.RangePreference))
                        {
                            // ★ v3.7.29: MultiTarget 능력은 제외 (단일 타겟 경로로 계획되면 예외 발생)
                            // ★ v3.8.62: BlueprintCache 캐시 사용
                            if (Data.BlueprintCache.IsMultiTarget(ability))
                            {
                                Log.Analysis.Debug($"[Analyzer] Excluded MultiTarget from default attacks: {CombatAPI.GetAbilityDisplayName(ability)}");
                                break;
                            }
                            situation.AvailableAttacks.Add(ability);
                        }
                        else
                        {
                            // ★ v3.21.4: 비공격 Normal 능력 구제 — 버프 가능성 체크
                            // 이전: IsAttackAbility() false → 로그 없이 완전 탈락
                            // 수정: 아군/자기 대상 이로운 효과 → AvailableBuffs로 구제
                            if (bp != null && bp.CanTargetFriends == true
                                && bp.EffectOnAlly == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityEffectOnUnit.Helpful)
                            {
                                situation.AvailableBuffs.Add(ability);
                                Log.Analysis.Debug($"[Analyzer] Default->Buff (ally-helpful): {CombatAPI.GetAbilityDisplayName(ability)}");
                            }
                            else if (bp != null && bp.CanTargetSelf == true && bp.CanTargetEnemies != true
                                     && bp.EffectOnAlly == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityEffectOnUnit.Helpful)
                            {
                                situation.AvailableBuffs.Add(ability);
                                Log.Analysis.Debug($"[Analyzer] Default->Buff (self-helpful): {CombatAPI.GetAbilityDisplayName(ability)}");
                            }
                            else
                            {
                                Log.Analysis.Debug($"[Analyzer] ★ UNCLASSIFIED DROPPED: {CombatAPI.GetAbilityDisplayName(ability)} [{guid}] " +
                                    $"Timing={timing}, TargetEnemy={bp?.CanTargetEnemies}, " +
                                    $"TargetFriend={bp?.CanTargetFriends}, TargetSelf={bp?.CanTargetSelf}, " +
                                    $"EffectOnAlly={bp?.EffectOnAlly}, EffectOnEnemy={bp?.EffectOnEnemy}");
                            }
                        }
                        break;
                }
            }

            // ★ v3.0.82: GapCloser는 RangePreference 필터에서 제외 (Death from Above 등)
            var gapClosers = situation.AvailableAttacks
                .Where(a => AbilityDatabase.IsGapCloser(a))
                .ToList();

            // ★ RangePreference 필터 적용 (CombatHelpers 사용)
            situation.AvailableAttacks = CombatHelpers.FilterAbilitiesByRangePreference(
                situation.AvailableAttacks, situation.RangePreference);

            // F9 (warn-only): PreferRanged 인데 원거리 무기가 없고 필터 후 공격이 0 이면 이 유닛은
            //   매턴 무기 공격 불가(디버프/사이킥 등 비공격 능력은 계속 사용). 유닛당 1회 Warn 으로 설정 오류를
            //   가시화 — 하드 제약은 유지(자동 무시하지 않음). 원거리 사이킥 공격이 있으면 필터 후 공격이 남아 발화하지 않음.
            if (situation.RangePreference == RangePreference.PreferRanged
                && !situation.HasRangedWeapon
                && situation.AvailableAttacks.Count == 0
                && _f9WarnedUnits.Add(unit.UniqueId))
            {
                Log.Analysis.Warn($"[Analyzer] {unit.CharacterName}: RangePreference=PreferRanged 이지만 원거리 무기가 없어 무기 공격을 계획하지 않습니다(능력은 계속 사용) — 근접 무기 공격도 허용하려면 설정을 Adaptive/PreferMelee 로 변경하세요.");
            }

            // ★ v3.0.82: 필터링된 GapCloser 복원
            foreach (var gc in gapClosers)
            {
                if (!situation.AvailableAttacks.Contains(gc))
                {
                    situation.AvailableAttacks.Add(gc);
                    Log.Analysis.Debug($"[Analyzer] Restored GapCloser after filter: {gc.Name}");
                }
            }

            // ★ v3.0.78: PrimaryAttack 선택은 AnalyzeTargets() 이후로 이동
            // 이유: BestTarget이 설정된 후 최적 공격 선택 가능
            // situation.PrimaryAttack = SelectPrimaryAttack(situation, unit);  // -> AnalyzeTargets()로 이동
            situation.BestBuff = SelectBestBuff(situation.AvailableBuffs, situation);

            // ★ v3.8.96: AoE 분류 — 모든 AvailableAttacks에서 AoE 타입 추출
            // CombatAPI.GetAttackCategory() + 기존 감지 API 활용
            // 8가지 AoE 타입 전부 감지: Point, Cone, Ray, Sector, Burst, Scatter, Self, Melee
            foreach (var attack in situation.AvailableAttacks)
            {
                var category = CombatAPI.GetAttackCategory(attack);

                bool isAoE = false;
                switch (category)
                {
                    case Data.AttackCategory.AoE:      // Point AoE, Pattern, Self-AoE
                    case Data.AttackCategory.Burst:    // 점사 (Burst Fire)
                    case Data.AttackCategory.Scatter:  // 산탄 (Scatter)
                        isAoE = true;
                        break;
                }

                // 카테고리 Normal이지만 실제 AoE인 경우 보강
                if (!isAoE)
                {
                    if (CombatAPI.IsPointTargetAbility(attack))
                        isAoE = true;
                    else if (AbilityDatabase.IsAoE(attack))
                        isAoE = true;
                    else if (CombatAPI.IsSelfTargetedAoEAttack(attack))
                        isAoE = true;
                    else if (CombatAPI.IsMeleeAoEAbility(attack))
                        isAoE = true;
                }

                if (isAoE)
                {
                    situation.AvailableAoEAttacks.Add(attack);
                }
            }

            // ★ v3.19.2: 능력 프로파일 계산 — Phase 간 교차 인식의 기초
            // "이 유닛이 뭘 할 수 있는지" 사전 분석
            foreach (var attack in situation.AvailableAttacks)
            {
                if (AbilityDatabase.IsGapCloser(attack))
                    situation.HasGapCloser = true;
                if (CombatAPI.IsSelfTargetedAoEAttack(attack))
                    situation.HasSelfAoE = true;
            }
            foreach (var buff in situation.AvailableBuffs)
            {
                if (AbilityDatabase.GetTiming(buff) == AbilityTiming.TurnEnding)
                    situation.HasTurnEndingAbility = true;
            }

            // ★ v3.0.20: 분류 결과 요약 로깅
            // ★ v3.0.21: PositionalBuffs 추가
            // ★ v3.0.23: Stratagems 추가
            // ★ v3.0.33: Markers 추가
            // ★ v3.0.87: GapClosers 카운트 추가
            // ★ v3.8.96: AoE 카운트 추가
            var finalGapClosers = situation.AvailableAttacks.Where(a => AbilityDatabase.IsGapCloser(a)).ToList();
            Log.Analysis.Info($"[Analyzer] {unit.CharacterName} abilities: " +
                $"Buffs={situation.AvailableBuffs.Count}, " +
                $"Heals={situation.AvailableHeals.Count}, " +
                $"Debuffs={situation.AvailableDebuffs.Count}, " +
                $"Attacks={situation.AvailableAttacks.Count}, " +
                $"AoE={situation.AvailableAoEAttacks.Count}, " +
                $"GapClosers={finalGapClosers.Count}, " +
                $"PositionalBuffs={situation.AvailablePositionalBuffs.Count}, " +
                $"Stratagems={situation.AvailableStratagems.Count}, " +
                $"Markers={situation.AvailableMarkers.Count}");

            // ★ v3.8.96: AoE 능력 상세 로깅
            if (situation.AvailableAoEAttacks.Count > 0)
            {
                foreach (var aoe in situation.AvailableAoEAttacks)
                {
                    var cat = CombatAPI.GetAttackCategory(aoe);
                    Log.Analysis.Debug($"[Analyzer]   AoE: {aoe.Name} (Category={cat})");
                }
            }

            // ★ v3.0.87: GapClosers 이름 로깅
            if (finalGapClosers.Count > 0)
            {
                Log.Analysis.Info($"[Analyzer] GapClosers: {string.Join(", ", finalGapClosers.Select(g => g.Name))}");
            }

            if (situation.AvailableBuffs.Count > 0)
            {
                var buffNames = string.Join(", ", situation.AvailableBuffs.Select(b => b.Name));
                Log.Analysis.Debug($"[Analyzer] Available buffs: {buffNames}");
            }

            // ★ v3.9.56: 블렌딩 공격 사거리 계산
            // 모든 유한 사거리 공격 능력의 최소값 = 모든 스킬을 사용할 수 있는 최적 포지셔닝 거리
            // 무제한 사거리(≥1000), GapCloser, 원거리 캐릭터의 근접 전용(≤2타일) 제외
            ComputeBlendedAttackRange(situation, unit);
        }

        /// <summary>
        /// ★ v3.9.56: 블렌딩 공격 사거리 계산
        /// 모든 유한 사거리 공격 능력 중 최소 사거리를 찾아 포지셔닝에 사용
        /// → 유닛이 모든 유한 사거리 공격을 사용할 수 있는 거리에 위치
        /// </summary>
        private void ComputeBlendedAttackRange(Situation situation, BaseUnitEntity unit)
        {
            float minFiniteRange = float.MaxValue;
            int finiteCount = 0;
            bool isRangedUnit = situation.PrefersRanged;
            string shortestAbilityName = null;

            foreach (var attack in situation.AvailableAttacks)
            {
                if (attack == null) continue;
                // GapCloser는 특수 이동 스킬 — 포지셔닝에 영향 없음
                if (AbilityDatabase.IsGapCloser(attack)) continue;
                // ★ v3.30.0: 수류탄은 포지셔닝에서 제외 — 이미 사거리 내일 때만 기회적 사용
                // 수류탄의 짧은 사거리가 BlendedAttackRange를 지배하여 원거리 캐릭터가 위험하게 전진하는 문제 방지
                if (AbilityDatabase.GetTiming(attack) == Data.AbilityTiming.Grenade) continue;

                float abilityRange;

                if (attack.Weapon != null)
                {
                    // ★ v3.9.92: 무기 기반 DangerousAoE (화염방사기)는 패턴 반경이 실제 유효 사거리
                    // WeaponRange.EffectiveRange = 클릭 사거리 (3), PatternInfo.Radius = 피해 사거리 (6)
                    // 포지셔닝에는 피해 사거리를 사용해야 정확
                    if (AbilityDatabase.IsDangerousAoE(attack))
                    {
                        var patternInfo = CombatAPI.GetPatternInfo(attack);
                        if (patternInfo != null && patternInfo.IsValid && patternInfo.Radius > 0)
                        {
                            abilityRange = patternInfo.Radius;
                        }
                        else
                        {
                            abilityRange = situation.WeaponRange.EffectiveRange;
                        }
                    }
                    else
                    {
                        // 일반 무기 기반 공격: WeaponRangeProfile의 EffectiveRange
                        abilityRange = situation.WeaponRange.EffectiveRange;
                    }
                }
                else if (CombatAPI.IsPointTargetAbility(attack))
                {
                    // 포인트 타겟 능력
                    int castRange = CombatAPI.GetAbilityRangeInTiles(attack);
                    if (castRange >= 1000) continue; // ★ 무제한 사거리 → 포지셔닝에서 제외

                    var patternInfo = CombatAPI.GetPatternInfo(attack);
                    if (patternInfo != null && patternInfo.IsValid && patternInfo.CanBeDirectional)
                    {
                        // 방향성 패턴 (Ray/Cone/Sector): 시전자에서 패턴 반경만큼
                        abilityRange = patternInfo.Radius;
                    }
                    else
                    {
                        // 원형 AoE: 시전 사거리 (적 위치에 직접 타겟 가능)
                        abilityRange = castRange;
                    }
                }
                else
                {
                    // 직접 타겟 능력
                    int castRange = CombatAPI.GetAbilityRangeInTiles(attack);
                    if (castRange >= 1000) continue; // ★ 무제한 사거리 → 포지셔닝에서 제외
                    if (castRange <= 0) continue; // 유효하지 않은 사거리
                    abilityRange = castRange;
                }

                // 원거리 캐릭터: 근접 전용 사거리(≤2타일) 제외 — 밀리로 돌진하면 안 됨
                if (isRangedUnit && abilityRange <= 2f) continue;

                finiteCount++;
                if (abilityRange > 0 && abilityRange < minFiniteRange)
                {
                    minFiniteRange = abilityRange;
                    shortestAbilityName = attack.Name;
                }
            }

            if (finiteCount > 0 && minFiniteRange < float.MaxValue)
            {
                situation.BlendedAttackRange = minFiniteRange;
                // 무기 사거리와 다를 때만 로깅 (동일하면 변화 없음)
                if (Math.Abs(minFiniteRange - situation.WeaponRange.EffectiveRange) > 0.5f)
                {
                    Log.Analysis.Info($"[Analyzer] {unit.CharacterName}: BlendedAttackRange={minFiniteRange:F1} " +
                        $"(shortest: {shortestAbilityName}, weapon={situation.WeaponRange.EffectiveRange:F1}, " +
                        $"{finiteCount} finite-range attacks)");
                }
            }
            // 유한 사거리 공격이 없으면 (무제한만 있거나 공격 없음) 무기 사거리 폴백
            // BlendedAttackRange = 0은 미설정 상태로 소비자에서 WeaponRange 폴백
        }

        private void CopyTurnState(Situation situation, TurnState turnState)
        {
            if (turnState == null) return;

            situation.HasPerformedFirstAction = turnState.HasPerformedFirstAction;
            situation.HasBuffedThisTurn = turnState.HasBuffedThisTurn;
            situation.HasAttackedThisTurn = turnState.HasAttackedThisTurn;
            situation.HasHealedThisTurn = turnState.HasHealedThisTurn;
            situation.HasReloadedThisTurn = turnState.HasReloadedThisTurn;
            situation.HasMovedThisTurn = turnState.HasMovedThisTurn;
            situation.HasEvacuatedThisTurn = turnState.HasEvacuatedThisTurn;  // F3
            situation.MoveCount = turnState.MoveCount;  // ★ v3.0.3

            // ★ v3.0.3: 공격 후 추가 이동 허용 판단
            // 이동→공격 완료 후 Hittable=0이면 추가 이동 허용
            situation.AllowPostAttackMove = turnState.AllowPostAttackMove && !situation.HasHittableEnemies;

            // ★ v3.0.7: 추격 이동 허용 판단
            // 이동했지만 아직 공격 못함 (적이 너무 멀어서) + 공격 가능 적 없음 + MP 남음
            // ★ v3.0.10: Commands.Empty 체크로 중복 이동 방지 (게임 API MP 값 사용)
            situation.AllowChaseMove = turnState.AllowChaseMove && !situation.HasHittableEnemies && situation.CurrentMP > 0;

            // ★ v3.74.2: 이전 이동 출발 위치 (진동 방지)
            situation.LastMoveOrigin = turnState.LastMoveOrigin;

            // ★ v3.0.73: 원거리 캐릭터 이동 제어 로직 수정
            // v3.0.65 버그: 버프만 사용해도 NeedsReposition=false → Hittable=0인데 이동 불가
            //
            // 올바른 로직:
            // - HasHittableEnemies=true → 현재 위치에서 공격 가능 → 이동 불필요
            // - HasHittableEnemies=false → 공격 위치 찾아야 함 → 이동 필요 (NeedsReposition 유지)
            // - HasMovedThisTurn=true → 이미 이동함 → 추가 이동 불필요
            // ★ v3.1.29: IsInDanger=true면 위의 조건과 관계없이 후퇴 이동 허용
            if (turnState.HasPerformedFirstAction && situation.PrefersRanged)
            {
                // ★ v3.1.29: 위험 상황이면 재배치 허용 (공격 가능해도 후퇴 필요)
                if (situation.IsInDanger)
                {
                    // 위험 거리 내에 있으면 NeedsReposition 유지하여 후퇴 허용
                    Log.Analysis.Debug($"[Analyzer] Ranged character in danger (dist={situation.NearestEnemyDistanceTiles:F1}t < {situation.MinSafeDistance:F1}t) - allowing reposition for retreat");
                }
                // 공격 가능 적이 있거나, 이미 이동했거나, MP가 없으면 → 추가 이동 불필요
                // ★ v3.0.93: MP=0 체크 추가
                else if (situation.HasHittableEnemies || turnState.HasMovedThisTurn || situation.CurrentMP <= 0)
                {
                    situation.NeedsReposition = false;
                    situation.AllowChaseMove = false;
                    Log.Analysis.Debug($"[Analyzer] Ranged character: hittable={situation.HasHittableEnemies}, moved={turnState.HasMovedThisTurn}, MP={situation.CurrentMP:F1} - no reposition needed");
                }
                else
                {
                    // Hittable=0 && HasMovedThisTurn=false && MP>0 → 이동해서 공격 위치 찾아야 함
                    // NeedsReposition은 AnalyzePosition()에서 이미 올바르게 설정됨
                    Log.Analysis.Debug($"[Analyzer] Ranged character acted but no hittable targets and hasn't moved - allow reposition (NeedsReposition={situation.NeedsReposition}, MP={situation.CurrentMP:F1})");
                }
            }
        }

        /// <summary>
        /// ★ v3.7.00: 사역마 분석 (Overseer 아키타입 지원)
        /// </summary>
        private void AnalyzeFamiliar(Situation situation, BaseUnitEntity unit)
        {
            try
            {
                // 1. 이 유닛이 사역마인지 확인 (턴 스킵용)
                situation.IsFamiliarUnit = FamiliarAPI.IsFamiliar(unit);
                if (situation.IsFamiliarUnit)
                {
                    var master = FamiliarAPI.GetMaster(unit);
                    Log.Analysis.Debug($"[Analyzer] {unit.CharacterName}: Is Familiar (Master={master?.CharacterName ?? "None"})");
                    return;  // 사역마는 추가 분석 불필요
                }

                // 2. 사역마 소유 여부 확인
                situation.HasFamiliar = FamiliarAPI.HasFamiliar(unit);
                if (!situation.HasFamiliar)
                {
                    return;  // 사역마 없음
                }

                // 3. 사역마 정보 수집
                situation.Familiar = FamiliarAPI.GetFamiliar(unit);
                situation.FamiliarType = FamiliarAPI.GetFamiliarType(unit);
                situation.FamiliarPosition = FamiliarAPI.GetFamiliarPosition(unit);

                if (situation.Familiar == null || !situation.FamiliarType.HasValue)
                {
                    situation.HasFamiliar = false;  // 유효하지 않은 사역마
                    return;
                }

                // 4. 사역마 의식 여부 확인
                if (!FamiliarAPI.IsFamiliarConscious(unit))
                {
                    Log.Analysis.Debug($"[Analyzer] {unit.CharacterName}: Familiar {FamiliarAPI.GetFamiliarTypeName(situation.FamiliarType)} is unconscious");
                    // 의식 없으면 Reactivate만 가능
                    situation.FamiliarAbilities = FamiliarAbilities.CollectFamiliarAbilities(unit, situation.FamiliarType.Value)
                        .Where(a => FamiliarAbilities.IsReactivateAbility(a))
                        .ToList();
                    return;
                }

                // ★ v3.7.22: 순서 변경 - 먼저 능력 수집 후 Relocate 범위 확인
                // 5. 사역마 관련 능력 수집 (먼저!)
                situation.FamiliarAbilities = FamiliarAbilities.CollectFamiliarAbilities(
                    unit, situation.FamiliarType.Value);

                // 6. Relocate 능력 범위 확인 (최적 위치 계산에 사용)
                float relocateRangeMeters = 0f;
                var relocateAbility = situation.FamiliarAbilities
                    .FirstOrDefault(a => FamiliarAbilities.IsRelocateAbility(a, situation.FamiliarType));
                if (relocateAbility != null)
                {
                    // 타일 → 미터 변환 (1 타일 ≈ 1.35m)
                    int rangeTiles = GameInterface.CombatAPI.GetAbilityRangeInTiles(relocateAbility);
                    relocateRangeMeters = rangeTiles * CombatAPI.GridCellSize;
                    Log.Analysis.Debug($"[Analyzer] Relocate range: {rangeTiles} tiles ({relocateRangeMeters:F1}m)");
                }

                // ★ v3.8.58: 아군 상태 캐시 갱신 (Raven/Servo-Skull 버프 확산 커버리지 정확 계산)
                if (situation.FamiliarType == PetType.Raven || situation.FamiliarType == PetType.ServoskullSwarm)
                {
                    AllyStateCache.Refresh(unit, situation.Allies);
                }

                // ★ v3.18.14: 키스톤 능력의 실제 AoE 반경으로 포지셔닝
                // FamiliarAbilities는 사역마 고유 능력만 포함 (재배치, Hex 등)
                // 실제 Warp Relay/Extrapolation 대상 능력(허약 AoE=2 등)은
                // AvailableBuffs/AvailableDebuffs에 있으므로 함께 검사
                float familiarEffectRadius = FamiliarPositioner.EFFECT_RADIUS_TILES;
                float minAoE = float.MaxValue;
                // 1. FamiliarAbilities 스캔 (사역마 고유 능력)
                for (int i = 0; i < situation.FamiliarAbilities.Count; i++)
                {
                    var fa = situation.FamiliarAbilities[i];
                    if (FamiliarAbilities.IsRelocateAbility(fa)) continue;
                    float r = CombatAPI.GetAoERadius(fa);
                    if (r > 0 && r < minAoE) minAoE = r;
                }
                // 2. AvailableBuffs/AvailableDebuffs/AvailableAttacks 스캔 (Warp Relay/Extrapolation 대상)
                bool isRaven = situation.FamiliarType == PetType.Raven;
                bool isServo = situation.FamiliarType == PetType.ServoskullSwarm;
                if (isRaven || isServo)
                {
                    for (int i = 0; i < situation.AvailableBuffs.Count; i++)
                    {
                        var buff = situation.AvailableBuffs[i];
                        if (isRaven && !FamiliarAbilities.IsWarpRelayTarget(buff)) continue;
                        if (isServo && !FamiliarAbilities.IsExtrapolationTarget(buff)) continue;
                        float r = CombatAPI.GetAoERadius(buff);
                        if (r > 0 && r < minAoE) minAoE = r;
                    }
                    if (isRaven && situation.AvailableDebuffs != null)
                    {
                        for (int i = 0; i < situation.AvailableDebuffs.Count; i++)
                        {
                            if (!FamiliarAbilities.IsWarpRelayTarget(situation.AvailableDebuffs[i])) continue;
                            float r = CombatAPI.GetAoERadius(situation.AvailableDebuffs[i]);
                            if (r > 0 && r < minAoE) minAoE = r;
                        }
                    }
                    if (isRaven && situation.AvailableAttacks != null)
                    {
                        for (int i = 0; i < situation.AvailableAttacks.Count; i++)
                        {
                            var atk = situation.AvailableAttacks[i];
                            if (!FamiliarAbilities.IsWarpRelayTarget(atk)) continue;
                            if (atk.Blueprint?.CanTargetEnemies != true) continue;
                            float r = CombatAPI.GetAoERadius(atk);
                            if (r > 0 && r < minAoE) minAoE = r;
                        }
                    }
                }
                if (minAoE < float.MaxValue)
                {
                    // ★ v3.40.6: 사역마의 버프 분배 오라(4타일)보다 작아지면 안 됨
                    // 디버프 AoE(허약=2)가 오라 반경을 줄이면 → 아군 커버리지 과소평가 → 재배치 거부
                    familiarEffectRadius = Math.Max(minAoE, FamiliarPositioner.EFFECT_RADIUS_TILES);
                    Log.Analysis.Debug($"[Analyzer] Familiar effect radius: {familiarEffectRadius} tiles (min AoE={minAoE}, aura={FamiliarPositioner.EFFECT_RADIUS_TILES})");
                }
                situation.FamiliarEffectRadius = familiarEffectRadius;

                // 7. 최적 위치 계산 (Relocate 범위 제한 + 실제 AoE 반경 적용)
                situation.OptimalFamiliarPosition = FamiliarPositioner.FindOptimalPosition(
                    unit,
                    situation.FamiliarType.Value,
                    situation.Allies,
                    situation.Enemies,
                    relocateRangeMeters,
                    familiarEffectRadius);

                // 8. ★ v3.7.22: 현재 위치의 커버리지 계산 (ShouldRelocate에 전달)
                var validAllies = situation.Allies?.Where(a => a != null && a.IsConscious && !FamiliarAPI.IsFamiliar(a)).ToList()
                    ?? new List<BaseUnitEntity>();
                var validEnemies = situation.Enemies?.Where(e => e != null && e.IsConscious).ToList()
                    ?? new List<BaseUnitEntity>();
                // ★ v3.18.12: 실제 AoE 반경 사용 (하드코딩 EFFECT_RADIUS_TILES 제거)
                int currentAlliesInRange = FamiliarAPI.CountAlliesInRadius(
                    situation.FamiliarPosition, familiarEffectRadius, validAllies);
                int currentEnemiesInRange = FamiliarAPI.CountEnemiesInRadius(
                    situation.FamiliarPosition, familiarEffectRadius, validEnemies);

                // 9. Relocate 필요 여부 판단 (커버리지 비교 기반)
                float currentDist = Vector3.Distance(
                    situation.FamiliarPosition,
                    situation.OptimalFamiliarPosition.Position);
                situation.NeedsFamiliarRelocate = FamiliarPositioner.ShouldRelocate(
                    situation.Familiar,
                    situation.OptimalFamiliarPosition,
                    currentDist,
                    currentAlliesInRange,
                    currentEnemiesInRange);

                // ★ v3.7.05: Relocate 필요하지만 능력이 쿨다운이면 false로 설정
                if (situation.NeedsFamiliarRelocate)
                {
                    if (relocateAbility == null)
                    {
                        situation.NeedsFamiliarRelocate = false;
                        Log.Analysis.Debug($"[Analyzer] NeedsFamiliarRelocate=false: No relocate ability found");
                    }
                    else
                    {
                        // 쿨다운 체크
                        var unavailableReasons = relocateAbility.GetUnavailabilityReasons();
                        if (unavailableReasons != null && unavailableReasons.Any())
                        {
                            situation.NeedsFamiliarRelocate = false;
                            string reasons = string.Join(", ", unavailableReasons);
                            Log.Analysis.Debug($"[Analyzer] NeedsFamiliarRelocate=false: Relocate unavailable ({reasons})");
                        }
                    }
                }

                // 10. 로깅
                var typeName = FamiliarAPI.GetFamiliarTypeName(situation.FamiliarType);
                Log.Analysis.Info($"[Analyzer] {unit.CharacterName}: Has {typeName}, " +
                    $"Optimal=({situation.OptimalFamiliarPosition.AlliesInRange} allies, {situation.OptimalFamiliarPosition.EnemiesInRange} enemies), " +
                    $"NeedsRelocate={situation.NeedsFamiliarRelocate}, " +
                    $"FamiliarAbilities={situation.FamiliarAbilities.Count}");
            }
            catch (Exception ex)
            {
                Log.Analysis.Error(ex, $"[Analyzer] AnalyzeFamiliar error");
                situation.HasFamiliar = false;
            }
        }

        #endregion

        #region Helper Methods

        // ★ v3.0.46: 미사용 메서드 제거 - UtilityScorer.SelectBestTarget으로 대체됨
        // private BaseUnitEntity SelectBestTarget(Situation situation, BaseUnitEntity unit) { ... }

        private bool IsAttackAbility(AbilityData ability, RangePreference preference)
        {
            if (ability == null) return false;

            // ★ v3.0.28: 마킹 스킬 제외 (Hunt Down the Prey 등 - 데미지 없음)
            if (AbilityDatabase.IsMarker(ability)) return false;

            // ★ v3.0.28: 디버프도 공격이 아님
            if (AbilityDatabase.IsDebuff(ability)) return false;

            // ★ v3.1.16: Point 타겟 AOE 공격 추가
            if (CombatAPI.IsPointTargetAbility(ability))
            {
                try
                {
                    var targetType = CombatAPI.GetAoETargetType(ability);
                    if (targetType == Kingmaker.UnitLogic.Abilities.Components.TargetType.Enemy ||
                        targetType == Kingmaker.UnitLogic.Abilities.Components.TargetType.Any)
                    {
                        // 적에게 해로운 AOE → 공격으로 분류
                        if (ability.Blueprint?.EffectOnEnemy == Kingmaker.UnitLogic.Abilities.Blueprints.AbilityEffectOnUnit.Harmful)
                        {
                            Log.Analysis.Debug($"[Analyzer] Point AOE attack detected: {CombatAPI.GetAbilityDisplayName(ability)}");
                            return true;
                        }
                    }
                }
                // intentional: IsAttackAbility 는 모든 능력에 대해 매 턴 호출, Blueprint?.EffectOnEnemy 접근이 씬 로드 중 transient null 가능
                catch (Exception ex) { Log.Analysis.Debug($"[Analyzer] {ex.Message}"); }
            }

            // 무기 공격
            if (ability.Weapon != null)
            {
                // 재장전 제외
                if (AbilityDatabase.IsReload(ability)) return false;

                // RangePreference 필터
                if (preference == RangePreference.PreferRanged)
                {
                    if (ability.IsMelee) return false;  // 근접 제외
                }
                else if (preference == RangePreference.PreferMelee)
                {
                    if (!ability.IsMelee) return false;  // 원거리 제외
                }

                return true;
            }

            // 공격성 능력 (무기 없는 스킬 - 사이킥 등)
            // ★ v3.0.28: 마킹/디버프는 위에서 이미 제외됨
            // ★ v3.0.50: CanTargetFriends 조건 제거 - AoE 능력도 공격으로 분류
            //           (아군 피해 방지는 PlanSafeRangedAttack에서 처리)
            try
            {
                return ability.Blueprint?.CanTargetEnemies == true;
            }
            catch { return false; }
        }

        private AbilityData SelectPrimaryAttack(Situation situation, BaseUnitEntity unit)
        {
            var attacks = situation.AvailableAttacks;
            if (attacks == null || attacks.Count == 0) return null;

            // ★ CombatHelpers.GetAttackPriority 사용 - 상황 기반 최적 공격 선택
            var bestTarget = situation.BestTarget;

            // ★ v3.8.48: LINQ → CollectionHelper (0 할당, O(n))
            // Priority(int, 낮을수록 좋음) * 1000 + APCost(float)로 합산하여 MinBy 사용
            return CollectionHelper.MinByWhere(attacks,
                a => a.Weapon != null,
                a => CombatHelpers.GetAttackPriority(a, unit, bestTarget, situation.Enemies, situation.Allies) * 1000f
                    + CombatAPI.GetAbilityAPCost(a));
        }

        /// <summary>
        /// ★ v3.0.44: Utility 스코어링 기반 최적 버프 선택
        /// </summary>
        private AbilityData SelectBestBuff(List<AbilityData> buffs, Situation situation)
        {
            if (buffs == null || buffs.Count == 0) return null;

            // ★ v3.0.44: 스코어링 시스템 사용
            return UtilityScorer.SelectBestBuff(buffs, situation);
        }

        private float EstimateDamage(BaseUnitEntity unit)
        {
            // 레벨 기반 추정
            int level = unit?.Progression?.CharacterLevel ?? 10;
            return level * 3f + 15f;
        }

        #endregion
    }
}
