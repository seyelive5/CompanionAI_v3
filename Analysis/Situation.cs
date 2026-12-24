using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.UnitLogic.Abilities;
using UnityEngine;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Settings;

namespace CompanionAI_v3.Analysis
{
    /// <summary>
    /// 현재 전투 상황 스냅샷
    /// SituationAnalyzer가 생성하고, TurnPlanner가 소비
    /// </summary>
    public class Situation
    {
        #region Unit State

        /// <summary>현재 유닛</summary>
        public BaseUnitEntity Unit { get; set; }

        /// <summary>HP 퍼센트</summary>
        public float HPPercent { get; set; }

        /// <summary>현재 AP</summary>
        public float CurrentAP { get; set; }

        /// <summary>현재 MP</summary>
        public float CurrentMP { get; set; }

        /// <summary>이동 가능 여부</summary>
        public bool CanMove { get; set; }

        /// <summary>
        /// 이동력과 상관없이 움직일 수 없는 상태 (묶임, 또는 이번 턴 이동 설정이 거듭 실패).
        /// 이때 CurrentMP 는 0 이고, 이동력을 되찾는 능력을 써도 움직일 수 없다.
        /// </summary>
        public bool MovementBlocked { get; set; }

        /// <summary>행동 가능 여부</summary>
        public bool CanAct { get; set; }

        /// <summary>
        /// ★ v3.111.8: 임시턴(ExtraTurn) 여부 — 쳐부숴라 등 능력으로 부여된 추가 턴인지.
        /// true면 이동/aggressive relocate/이동 필요 도발 등 스킵.
        /// v3.111.12: Initiative.InterruptingOrder canonical API로 판정.
        /// </summary>
        public bool IsExtraTurn { get; set; }

        /// <summary>움직일 수 없는 추가 턴인가. "이동, 이동, 이동!"처럼 이동력을 주는 추가 턴은 보통 턴처럼 움직인다.</summary>
        public bool IsImmobileExtraTurn => IsExtraTurn && CurrentMP <= 0f;

        #endregion

        #region Settings

        /// <summary>유닛 설정</summary>
        public CharacterSettings CharacterSettings { get; set; }

        /// <summary>거리 선호도</summary>
        public RangePreference RangePreference { get; set; }

        /// <summary>안전 거리</summary>
        public float MinSafeDistance { get; set; }

        /// <summary>LLM 이 이번 턴에 방어를 우선하라고 답했는지. 그 답으로 계획을 세우는 동안에만 true (LLMPlanningScope).</summary>
        public bool PlansDefensively { get; set; }

        #endregion

        #region Weapon & Ammo

        /// <summary>재장전 필요 여부</summary>
        public bool NeedsReload { get; set; }

        /// <summary>원거리 무기 보유</summary>
        public bool HasRangedWeapon { get; set; }

        /// <summary>근접 무기 보유</summary>
        public bool HasMeleeWeapon { get; set; }

        /// <summary>현재 탄약</summary>
        public int CurrentAmmo { get; set; }

        /// <summary>최대 탄약</summary>
        public int MaxAmmo { get; set; }

        /// <summary>★ v3.9.24: 무기 사거리 프로필 (중앙집중 관리)</summary>
        public CombatAPI.WeaponRangeProfile WeaponRange { get; set; }

        /// <summary>
        /// ★ v3.9.56: 블렌딩 공격 사거리 — 모든 유한 사거리 공격 능력을 고려한 최적 포지셔닝 거리
        /// 무제한 사거리 능력 제외, 모든 유한 사거리 공격을 사용할 수 있는 최소 사거리
        /// 0이면 미계산 (WeaponRange.EffectiveRange 폴백)
        /// </summary>
        public float BlendedAttackRange { get; set; }

        /// <summary>★ v3.9.72: 현재 활성 무기 세트 인덱스 (0 또는 1)</summary>
        public int CurrentWeaponSetIndex { get; set; }

        /// <summary>★ v3.9.72: 양쪽 무기 세트 분석 데이터</summary>
        public Data.WeaponSetAnalyzer.WeaponSetAbilities[] WeaponSetData { get; set; }

        /// <summary>★ v3.9.72: 대체 세트의 공격 능력</summary>
        public List<AbilityData> AlternateSetAttacks { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.9.72: 대체 세트의 AoE 공격 능력</summary>
        public List<AbilityData> AlternateSetAoEAttacks { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.9.72: 무기 세트 로테이션이 유익한지</summary>
        public bool WeaponRotationAvailable { get; set; }

        /// <summary>★ v3.9.88: 무기 전환 시 보너스 공격이 가능한지 (WeaponSetChangedTrigger 보유)</summary>
        /// <remarks>
        /// PrimaryHandAbilityGroup 공유 쿨다운 때문에 무기 전환만으로는 추가 공격 불가.
        /// Versatility 등 WeaponSetChangedTrigger가 ContextActionAddBonusAbilityUsage를 부여해야 함.
        /// </remarks>
        public bool HasWeaponSwitchBonus { get; set; }

        #endregion

        #region Battlefield

        /// <summary>모든 적</summary>
        public List<BaseUnitEntity> Enemies { get; set; } = new List<BaseUnitEntity>();

        /// <summary>모든 아군 (사역마 포함 — AoE 안전성 체크, 영향력 맵 등에 사용)</summary>
        public List<BaseUnitEntity> Allies { get; set; } = new List<BaseUnitEntity>();

        /// <summary>★ v3.18.4: 전투원 아군 (사역마 제외) — 버프/힐/서포트 타겟팅용</summary>
        public List<BaseUnitEntity> CombatantAllies { get; set; } = new List<BaseUnitEntity>();

        /// <summary>가장 가까운 적과의 거리 (미터). 타일 단위 비교는 NearestEnemyDistanceTiles 사용.</summary>
        public float NearestEnemyDistance { get; set; }

        /// <summary>NearestEnemyDistance(미터)의 타일 환산값. MinSafeDistance(타일) 등 타일 임계값과의
        /// 안전 비교 전용 — CombatCache.GetDistance 가 미터(타일×GridCellSize)를 반환하므로 타일 값과
        /// 직접 비교하면 ~×1.35 "더 안전" 오판이 발생한다.</summary>
        public float NearestEnemyDistanceTiles => CombatAPI.MetersToTiles(NearestEnemyDistance);

        /// <summary>가장 가까운 적</summary>
        public BaseUnitEntity NearestEnemy { get; set; }

        /// <summary>가장 부상당한 아군</summary>
        public BaseUnitEntity MostWoundedAlly { get; set; }

        #endregion

        #region Target Analysis

        /// <summary>현재 위치에서 공격 가능한 적</summary>
        public List<BaseUnitEntity> HittableEnemies { get; set; } = new List<BaseUnitEntity>();

        /// <summary>★ v3.8.14: 근접 공격으로 공격 가능한 적 (폴백 제외)</summary>
        public List<BaseUnitEntity> MeleeHittableEnemies { get; set; } = new List<BaseUnitEntity>();

        /// <summary>★ v3.9.26: DangerousAoE 제외한 일반 공격으로 hittable한 적 수
        /// TacticalOptionEvaluator/TurnPlan에서 전략 평가에 사용
        /// HittableEnemies 리스트는 DangerousAoE 포함 (hittable 일관성 유지)</summary>
        public int NormalHittableCount { get; set; }

        /// <summary>최적 타겟</summary>
        public BaseUnitEntity BestTarget { get; set; }

        /// <summary>최적 타겟 처치 가능 여부</summary>
        public bool CanKillBestTarget { get; set; }

        // ★ v3.113.0 (I1): MovementPlanner 우회 게이트 핫패스 캐시.
        //   ShouldBypassForHighValueNonHittable 의 ScoreEnemy 반복(50/턴) 제거.
        //   AnalyzeTargets 에서 1회 선계산 → MovementPlanner read-only 사용.
        public float BestHittableScore { get; set; }
        public float BestNonHittableScore { get; set; }
        public BaseUnitEntity BestNonHittableEnemy { get; set; }

        /// <summary>
        /// Phase 4 ThreatDifferential — 적이 어떤 아군을 위협하는지 매핑.
        /// SituationAnalyzer 에서 1회 Compute, ScoreEnemy 가 read-only 활용.
        /// null 가능 (계산 실패 / 적 없음).
        /// </summary>
        public EnemyTargetingMap TargetingMap { get; set; }

        #endregion

        #region Threat Analysis (v3.1.25)

        /// <summary>★ v3.1.25: 타겟팅 당하는 아군 수 (자신 제외)</summary>
        public int AlliesUnderThreat { get; set; }

        /// <summary>★ v3.1.25: 아군(자신 제외)을 타겟팅 중인 적 수</summary>
        public int EnemiesTargetingAllies { get; set; }

        /// <summary>★ v3.8.90: 적 오버워치 구역 안에 있는지</summary>
        public bool IsInEnemyOverwatchZone { get; set; }

        /// <summary>★ v3.8.90: 현재 위치를 커버하는 적 오버워치 수</summary>
        public int EnemyOverwatchCount { get; set; }

        #endregion

        #region Position Analysis

        /// <summary>위험 상태 (원거리인데 적이 가까움)</summary>
        public bool IsInDanger { get; set; }

        /// <summary>★ v3.9.70: 피해를 주는 AoE 구역 안에 있는지 (워프 피해 등)</summary>
        public bool IsInDamagingAoE { get; set; }

        /// <summary>★ v3.9.70: 사이킥 사용 불가 구역에 있는지 (Inert Warp Effect)</summary>
        public bool IsInPsychicNullZone { get; set; }

        /// <summary>★ v3.9.70: 위험 구역에서 대피가 필요한지 (데미지 AoE 또는 사이킥 차단 구역)</summary>
        public bool NeedsAoEEvacuation => IsInDamagingAoE || IsInPsychicNullZone;

        /// <summary>엄폐 확보 여부</summary>
        public bool HasCover { get; set; }

        /// <summary>이동 필요 (공격 불가)</summary>
        public bool NeedsReposition { get; set; }

        /// <summary>
        /// ★ v3.110.18: 아군들의 "가장 가까운 적까지 거리" 평균 (미터).
        /// Frontline centroid 모델 제거 — 대신 "파티 전방 오프셋" 용도로 사용.
        /// 0 이하 = 아군이 적과 교전 중 아님.
        /// </summary>
        public float AvgAllyDistanceToNearestEnemy { get; set; }

        /// <summary>
        /// ★ v3.111.0 Phase 5: 적별 예상 이동 위치 집합 (턴 시작 1회 계산).
        /// HideScore의 "이 위치 엄폐가 적 이동 후에도 유지되는가" 평가에 사용.
        /// 게임 AsyncTaskNodeInitializeDecisionContext 패턴.
        /// </summary>
        public PredictedEnemyMoves PredictedMoves { get; set; }

        #endregion

        #region Formation Helpers

        /// <summary>
        /// ★ v3.110.18: 아군 평균 대비 전방 오프셋 (미터, +=적쪽 전진, -=후방).
        /// 구 GetFrontlineDistance의 centroid 모델 대체.
        /// </summary>
        public float GetForwardOffsetFromAllies(UnityEngine.Vector3 pos)
        {
            if (AvgAllyDistanceToNearestEnemy <= 0f || Enemies == null || Enemies.Count == 0)
                return 0f;

            float myDistToNearestEnemy = float.MaxValue;
            foreach (var enemy in Enemies)
            {
                if (enemy == null || enemy.LifeState.IsDead) continue;
                float d = UnityEngine.Vector3.Distance(pos, enemy.Position);
                if (d < myDistToNearestEnemy) myDistToNearestEnemy = d;
            }

            if (myDistToNearestEnemy == float.MaxValue) return 0f;
            return AvgAllyDistanceToNearestEnemy - myDistToNearestEnemy;
        }

        #endregion

        #region Available Abilities (분류됨)

        /// <summary>사용 가능한 버프</summary>
        public List<AbilityData> AvailableBuffs { get; set; } = new List<AbilityData>();

        /// <summary>모멘텀 궁극기. 대상과 쓸 때를 따로 따져야 하므로 일반 버프에 섞지 않고 궁극기 단계만 읽는다.</summary>
        public List<AbilityData> AvailableUltimates { get; } = new List<AbilityData>();

        /// <summary>특정 공격 하나에만 듣는 강화. 그 공격이 계획에 있을 때만 바로 앞에 끼워 넣는다.</summary>
        public List<AbilityData> AvailableBoosts { get; } = new List<AbilityData>();

        /// <summary>사용 가능한 공격</summary>
        public List<AbilityData> AvailableAttacks { get; set; } = new List<AbilityData>();

        /// <summary>사용 가능한 힐</summary>
        public List<AbilityData> AvailableHeals { get; set; } = new List<AbilityData>();

        /// <summary>사용 가능한 디버프</summary>
        public List<AbilityData> AvailableDebuffs { get; set; } = new List<AbilityData>();

        /// <summary>사용 가능한 특수 능력 (DoT 강화, 연쇄 등)</summary>
        public List<AbilityData> AvailableSpecialAbilities { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.0.21: 위치 타겟 버프 (전방/보조/후방 구역 등)</summary>
        public List<AbilityData> AvailablePositionalBuffs { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.0.23: 구역 강화 스킬 (Stratagem) - Combat Tactics 구역 강화</summary>
        public List<AbilityData> AvailableStratagems { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.0.33: 마킹 스킬 (공격 전 적 지정 - 보너스 획득)</summary>
        public List<AbilityData> AvailableMarkers { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.8.96: AoE 가능 공격 (모든 타입 — Point, Burst, Scatter, Self, Melee)</summary>
        public List<AbilityData> AvailableAoEAttacks { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.8.96: AoE 가능 공격이 있는가?</summary>
        public bool HasAoEAttacks => AvailableAoEAttacks?.Count > 0;

        #endregion

        #region Ability Profile (v3.19.2)

        /// <summary>★ v3.19.2: 갭클로저 능력 보유 여부</summary>
        public bool HasGapCloser { get; set; }

        /// <summary>★ v3.19.2: Self-AoE 능력 보유 여부 (BladeDance 등)</summary>
        public bool HasSelfAoE { get; set; }

        /// <summary>★ v3.19.2: TurnEnding 능력 보유 여부 (곡예술 등)</summary>
        public bool HasTurnEndingAbility { get; set; }

        /// <summary>★ v3.19.2: Run & Gun 보유 여부</summary>
        public bool HasRunAndGun => RunAndGunAbility != null;

        /// <summary>★ v3.19.2: GapCloser + Self-AoE 콤보 가능 여부
        /// 갭클로저로 적 밀집 지역에 착지 후 Self-AoE 사용 가능</summary>
        public bool HasGapCloserCombo => HasGapCloser && HasSelfAoE;

        /// <summary>재장전 능력</summary>
        public AbilityData ReloadAbility { get; set; }

        /// <summary>주 공격 능력</summary>
        public AbilityData PrimaryAttack { get; set; }

        /// <summary>최적 버프</summary>
        public AbilityData BestBuff { get; set; }

        /// <summary>Run and Gun 능력</summary>
        public AbilityData RunAndGunAbility { get; set; }

        /// <summary>★ v3.34.0: PostFirstAction 스킬 전체 목록 (RunAndGun, DaringBreach, BringItDown, HitAndRun 등)</summary>
        public List<AbilityData> PostFirstActionAbilities { get; } = new List<AbilityData>();

        /// <summary>★ v3.34.0: MP 회복 능력 (이동 전 사용 가능 — RecklessRush 등)
        /// PostFirstAction이지만 RunAndGun이 아닌 MP 회복 스킬, 또는 PreCombatBuff MP 버프
        /// 적이 사거리 밖이고 MP 부족 시 이동 전 선제 사용</summary>
        public AbilityData MPBuffAbility { get; set; }

        /// <summary>★ v3.34.0: MPBuffAbility 사용 시 예상 MP 회복량</summary>
        public float MPBuffExpectedRecovery { get; set; }

        #endregion

        #region Turn State

        /// <summary>이번 턴 첫 행동 완료 여부</summary>
        public bool HasPerformedFirstAction { get; set; }

        /// <summary>이번 턴 버프 사용 여부</summary>
        public bool HasBuffedThisTurn { get; set; }

        /// <summary>이번 턴 공격 완료 여부</summary>
        public bool HasAttackedThisTurn { get; set; }

        /// <summary>이번 턴 힐 사용 여부</summary>
        public bool HasHealedThisTurn { get; set; }

        /// <summary>이번 턴 재장전 사용 여부</summary>
        public bool HasReloadedThisTurn { get; set; }

        /// <summary>★ v3.0.2: 이번 턴 이동 완료 여부 (중복 이동 방지)</summary>
        public bool HasMovedThisTurn { get; set; }

        /// <summary>이번 턴 AoE 긴급 대피를 이미 시도했는지 (F3 — TurnState 미러). 공격 이동과 대피 이동을 구분해 재대피 게이트에 사용.</summary>
        public bool HasEvacuatedThisTurn { get; set; }

        /// <summary>★ v3.0.3: 이번 턴 이동 횟수</summary>
        public int MoveCount { get; set; }

        /// <summary>★ v3.0.3: 공격 후 추가 이동 허용 (이동→공격 후 Hittable=0이면 허용)</summary>
        public bool AllowPostAttackMove { get; set; }

        /// <summary>★ v3.0.7: 추격 이동 허용 (이동했지만 공격 못함, 적이 아직 멀리 있음)</summary>
        public bool AllowChaseMove { get; set; }

        /// <summary>★ v3.74.2: 이전 이동 출발 위치 (진동 방지 — 되돌아가는 이동 패널티)</summary>
        public Vector3? LastMoveOrigin { get; set; }

        #endregion

        #region Computed Properties

        /// <summary>공격 가능한 적이 있는가?</summary>
        public bool HasHittableEnemies => HittableEnemies?.Count > 0;

        /// <summary>★ v3.8.14: 근접 공격으로 공격 가능한 적이 있는가? (폴백 제외)</summary>
        public bool HasMeleeHittableEnemies => MeleeHittableEnemies?.Count > 0;

        /// <summary>살아있는 적이 있는가?</summary>
        public bool HasLivingEnemies => Enemies?.Count > 0;

        /// <summary>HP가 위험한가? (30% 미만)</summary>
        public bool IsHPCritical => HPPercent < 30f;

        /// <summary>HP가 낮은가? (50% 미만)</summary>
        public bool IsHPLow => HPPercent < 50f;

        /// <summary>
        /// 원거리 선호인가?
        /// ★ v3.9.50: Adaptive 모드 수정 — 근접 무기도 보유 시 근접 우선
        /// 이전: HasRangedWeapon만 체크 → 근접+원거리 양손 캐릭터가 원거리로 분류 → 후퇴 발동
        /// 수정: 순수 원거리만(근접 무기 없음) PrefersRanged → 근접 캐릭터의 잘못된 후퇴 방지
        /// </summary>
        public bool PrefersRanged =>
            RangePreference == RangePreference.PreferRanged ||
            (RangePreference == RangePreference.Adaptive && HasRangedWeapon && !HasMeleeWeapon);

        #endregion

        #region Familiar Support (v3.7.00)

        /// <summary>★ v3.7.00: 사역마 소유 여부</summary>
        public bool HasFamiliar { get; set; }

        /// <summary>★ v3.7.00: 사역마 유닛</summary>
        public BaseUnitEntity Familiar { get; set; }

        /// <summary>★ v3.7.00: 사역마 타입</summary>
        public PetType? FamiliarType { get; set; }

        /// <summary>★ v3.7.00: 사역마 현재 위치</summary>
        public Vector3 FamiliarPosition { get; set; }

        /// <summary>★ v3.7.00: 사역마 최적 위치</summary>
        public FamiliarPositioner.PositionScore OptimalFamiliarPosition { get; set; }

        /// <summary>★ v3.7.00: 사역마 관련 능력 목록 (Relocate, Keystone 등)</summary>
        public List<AbilityData> FamiliarAbilities { get; set; } = new List<AbilityData>();

        /// <summary>★ v3.7.00: 사역마 Relocate 필요 여부</summary>
        public bool NeedsFamiliarRelocate { get; set; }

        /// <summary>★ v3.7.00: 이 유닛이 사역마인지 (턴 스킵용)</summary>
        public bool IsFamiliarUnit { get; set; }

        #endregion

        /// <summary>UniqueId 로 살아 있는 적을 찾는다. 죽었거나 없으면 null.</summary>
        public BaseUnitEntity FindLivingEnemy(string uniqueId)
            => uniqueId == null ? null : Enemies.Find(e => e != null && e.UniqueId == uniqueId && !e.LifeState.IsDead);

        /// <summary>
        /// ★ v3.8.48: 객체 풀링용 Reset — 모든 필드를 기본값으로, List는 Clear()
        /// new Situation() 대신 기존 인스턴스를 재사용하여 GC 압박 제거
        /// </summary>
        public void Reset()
        {
            // Unit State
            Unit = null;
            HPPercent = 0f;
            CurrentAP = 0f;
            CurrentMP = 0f;
            CanMove = false;
            MovementBlocked = false;
            CanAct = false;
            IsExtraTurn = false;           // ★ v3.111.8

            // Settings
            CharacterSettings = null;
            RangePreference = RangePreference.Adaptive;
            MinSafeDistance = 0f;

            // Weapon & Ammo
            NeedsReload = false;
            HasRangedWeapon = false;
            HasMeleeWeapon = false;
            CurrentAmmo = 0;
            MaxAmmo = 0;
            WeaponRange = default;
            BlendedAttackRange = 0f;
            CurrentWeaponSetIndex = 0;
            WeaponSetData = null;
            AlternateSetAttacks.Clear();
            AlternateSetAoEAttacks.Clear();
            WeaponRotationAvailable = false;
            HasWeaponSwitchBonus = false;

            // Battlefield
            Enemies.Clear();
            Allies.Clear();
            CombatantAllies.Clear();
            NearestEnemyDistance = 0f;
            NearestEnemy = null;
            MostWoundedAlly = null;

            // Target Analysis
            HittableEnemies.Clear();
            MeleeHittableEnemies.Clear();
            NormalHittableCount = 0; // ★ v3.95.0: 풀링 재사용 시 이전 턴 값 유출 방지
            BestTarget = null;
            CanKillBestTarget = false;
            // ★ v3.113.0 (I1): bypass gate cache reset
            BestHittableScore = float.MinValue;
            BestNonHittableScore = float.MinValue;
            BestNonHittableEnemy = null;
            TargetingMap = null;  // Phase 4

            // Threat Analysis
            AlliesUnderThreat = 0;
            EnemiesTargetingAllies = 0;
            IsInEnemyOverwatchZone = false;
            EnemyOverwatchCount = 0;

            // Position Analysis
            IsInDanger = false;
            IsInDamagingAoE = false;
            IsInPsychicNullZone = false;
            HasCover = false;
            NeedsReposition = false;
            AvgAllyDistanceToNearestEnemy = 0f;
            PredictedMoves = null;

            // Abilities
            AvailableBuffs.Clear();
            AvailableUltimates.Clear();
            AvailableBoosts.Clear();
            AvailableAttacks.Clear();
            AvailableHeals.Clear();
            AvailableDebuffs.Clear();
            AvailableSpecialAbilities.Clear();
            AvailablePositionalBuffs.Clear();
            AvailableStratagems.Clear();
            AvailableMarkers.Clear();
            AvailableAoEAttacks.Clear();
            ReloadAbility = null;
            PrimaryAttack = null;
            BestBuff = null;
            RunAndGunAbility = null;
            PostFirstActionAbilities.Clear();
            MPBuffAbility = null;
            MPBuffExpectedRecovery = 0f;

            // Turn State
            HasPerformedFirstAction = false;
            HasBuffedThisTurn = false;
            HasAttackedThisTurn = false;
            HasHealedThisTurn = false;
            HasReloadedThisTurn = false;
            HasMovedThisTurn = false;
            HasEvacuatedThisTurn = false;
            MoveCount = 0;
            AllowPostAttackMove = false;
            AllowChaseMove = false;
            LastMoveOrigin = null;

            // Ability Profile
            HasGapCloser = false;
            HasSelfAoE = false;
            HasTurnEndingAbility = false;

            // Familiar
            HasFamiliar = false;
            Familiar = null;
            FamiliarType = null;
            FamiliarPosition = default;
            PlansDefensively = false;
            OptimalFamiliarPosition = null;
            FamiliarAbilities.Clear();
            NeedsFamiliarRelocate = false;
            IsFamiliarUnit = false;
        }

        public override string ToString()
        {
            // ★ v3.0.52: MP 추가 (이동 디버깅용)
            return $"[Situation] {Unit?.CharacterName}: HP={HPPercent:F0}%, AP={CurrentAP:F1}, MP={CurrentMP:F1}, " +
                   $"Enemies={Enemies?.Count ?? 0}, Hittable={HittableEnemies?.Count ?? 0}, " +
                   $"AoE={AvailableAoEAttacks?.Count ?? 0}, " +
                   $"InDanger={IsInDanger}, InDamagingAoE={IsInDamagingAoE}, PsychicNull={IsInPsychicNullZone}, NeedsReload={NeedsReload}" +
                   (WeaponRotationAvailable ? $", WeaponRotation=Set{CurrentWeaponSetIndex}→Alt" + (HasWeaponSwitchBonus ? "(+Bonus)" : "") : "");
        }
    }
}
