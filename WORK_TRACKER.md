# WORK_TRACKER.md — 미완성 작업 추적

> **Claude 필수 규칙**: 매 세션 시작 시 이 파일을 읽고, 미완성 항목을 사용자에게 보고할 것.
> "완료"라고 말하기 전에 해당 항목의 체크리스트를 전부 통과했는지 확인할 것.

---

## 미완성 기능 목록

### 1. TurnStrategy 시스템 (v3.11.0~) — ★ v3.19.6 완성

**현상**: ~~전략이 수립되지만 실제 계획에 반영되지 않는 Phase가 많음. Replan 시 전략 소실.~~

**v3.19.0에서 해결된 항목**:
- [x] TurnStrategy 클래스 정의 (Core/TurnStrategy.cs)
- [x] TurnStrategyPlanner 10-시드 평가 엔진 (Planning/TurnStrategyPlanner.cs)
- [x] DPSPlan Phase 3 킬시퀀스 전략 참조
- [x] DPSPlan Phase 4 버프 전략 참조
- [x] DPSPlan Phase 4.4 AoE 전략 참조
- [x] DPSPlan Phase 5 AP 바닥 전략 참조
- [x] **Replan 시 전략 유지**: GetContext로 이전 전략 조회 → 유효하면 재사용
- [x] **TankPlan 전략 적용**: TurnStrategyPlanner(Role=Tank) 호출 + Phase 4.8c AoE + Phase 5 AP 바닥
- [x] **SupportPlan 전략 적용**: TurnStrategyPlanner(Role=Support) 호출 + Phase 5.5 AoE + Phase 6 AP 바닥
- [x] **OverseerPlan 전략 적용**: TurnStrategyPlanner(Role=Overseer) 호출 + Phase 4.96-97 AoE + Phase 5 AP 바닥
- [x] **PlansPostAction 활성화**: Phase 6 PostAction에서 전략이 R&G 계획 시 공격 미계획 상태에서도 R&G 시도
- [x] **ShouldDebuffBeforeAttack 활성화**: Phase 4.95 디버프 우선 적용
- [x] ~~**Role별 시드 필터**: 비-DPS Role은 시드 0,2,4,6만 평가 (40% 연산량)~~ → v3.19.6에서 제거

**v3.19.2에서 해결된 항목**:
- [x] **Replan 시 타겟 유효성 검증**: FocusTargetId로 이전 전략의 BestTarget이 사망/LOS 차단 시 전략 재평가 (전 Role 적용)
- [x] **전략 → AP 예산 강제**: APBudget.CanAfford()로 공격 루프 AP 예약 강제 (수동 deduct/restore 패턴 제거)

**v3.19.6에서 해결된 항목**:
- [x] **Role별 시드 필터 제거**: 전 Role 10개 시드 전체 평가 — 비-DPS도 버프/킬/디버프 시드 사용 가능
- [x] **Role 가중치 스코어링**: NON_DPS_COMPLEX_SEED_WEIGHT=0.85 — 비-DPS 역할은 복합 시드(BuffedAttack, KillSequence 등) 점수 15% 감소로 본업 우선 + 여유 시 DPS 행동 허용

### 2. 무기 스위칭 (v3.9.72~) — ★ v3.19.0 정상화

**현상**: ~~기능이 추가되었으나 실전에서 거의 작동하지 않음.~~

**v3.19.0에서 해결된 항목**:
- [x] WeaponSetAnalyzer 무기 분석 (Data/WeaponSetAnalyzer.cs)
- [x] PlannedAction.WeaponSwitch 액션 타입 (Core/PlannedAction.cs)
- [x] ActionExecutor 무기 전환 실행 (Execution/ActionExecutor.cs)
- [x] CombatAPI 무기 API (GameInterface/CombatAPI.cs:1166-1255)
- [x] DPSPlan Phase 1.55/1.56/9.5 전환 로직
- [x] **전 Role 적용**: TankPlan, SupportPlan, OverseerPlan에 Phase 1.55 추가
- [x] **Phase 1.55 조건 완화**: `ShouldSwitchForEffectiveness()` — 적이 공격 가능해도 대체 무기가 확연히 유리하면 전환

**구조적 제한 (게임 메커니즘)**:
- Phase 1.56/9.5: `HasWeaponSwitchBonus` (WeaponSetChangedTrigger/Versatility 피트) 없으면 작동 안 함
- 전환 후 같은 턴 공격 불가: async 재분석이 다음 프레임에서 발생 (2-Phase Frame Spreading)

### 3. Phase 간 교차 인식 — ★ v3.19.2 완성

**현상**: ~~각 Phase가 독립적으로 결정하여 서로를 방해함.~~

**v3.19.0에서 해결된 항목**:
- [x] 전략 기반 Phase 간 가이드 (AoE 우선, R&G 계획, 디버프 우선 등)
- [x] APBudget으로 buff/attack/turnEnding AP 경쟁 완화

**v3.19.2에서 해결된 항목**:
- [x] **GapCloser → Self-AoE 폴백 경로**: MovementAPI 폴백 착지 위치에도 Self-AoE 아군 안전성 적용
- [x] **능력 프로파일 추가**: Situation에 HasGapCloser, HasSelfAoE, HasTurnEndingAbility, HasRunAndGun, HasGapCloserCombo 추가 + SituationAnalyzer에서 자동 계산

### 4. AP 예약 시스템 — ★ v3.19.4 APBudget 팩토리 통합

**v3.19.0에서 해결된 항목**:
- [x] APBudget 구조체 추가 (Core/APBudget.cs)
- [x] 전 Plan에 APBudget 적용 (통합 로깅 + effectiveReservedAP)
- [x] 버프가 TurnEnding AP를 잠식하던 버그 수정 (effectiveReservedAP = PostMove + TurnEnding)
- [x] 전략 R&G AP를 예약에 포함

**v3.19.2에서 해결된 항목**:
- [x] **APBudget.CanAfford() 강제**: 전 Plan 공격 루프에서 수동 deduct/restore 패턴 → `budget.CanAfford(0, remainingAP)` 단일 체크로 교체
- [x] APBudget이 로깅뿐 아니라 실제 Phase 행동을 제한하는 enforcement 역할 수행

**v3.19.4에서 해결된 항목**:
- [x] **CreateAPBudget() 팩토리**: BasePlan에 통합 생성 메서드 추가 — 4개 Plan의 10줄 중복 생성 블록 제거
- [x] **EffectiveReserved 자동 속성**: `float effectiveReservedAP` 로컬 변수 제거 → `budget.EffectiveReserved` 자동 계산 (PostMove + TurnEnding + Strategy)
- [x] **CalculateMasterMinAttackAP() 추출**: OverseerPlan 인라인 계산 → BasePlan protected 메서드
- [x] **effectiveReservedAP 완전 제거**: 4개 Plan에서 수동 동기화 변수 제거 (budget 속성으로 대체)
- [x] **reservedAP/turnEndingReservedAP 로컬 변수 제거**: budget.PostMoveReserved/TurnEndingReserved로 대체

**구조적 한계 (의도적 유지)**:
- **ref remainingAP 패턴**: BasePlan의 63개 helper 메서드가 `ref float remainingAP`를 사용. APBudget으로 완전 이관하면 63개 시그니처 + 수백 호출 지점 변경 필요. 동작 변경 없이 리그레션 위험만 증가하므로 현행 유지.
- **레거시 메서드**: CalculateReservedAPForPostMoveAttack, CalculateTurnEndingReservedAP는 CreateAPBudget()이 내부적으로 호출. 외부 노출은 PlanFinalAPUtilization() 1곳뿐 — 독립 제거 불필요.

### 5. StrategicContext — ★ v3.19.2 완성

**v3.19.0에서 해결된 항목**:
- [x] TankPlan: TurnStrategy 컨텍스트 읽기/쓰기
- [x] SupportPlan: TurnStrategy 컨텍스트 읽기/쓰기
- [x] OverseerPlan: TurnStrategy 컨텍스트 읽기/쓰기

**v3.19.2에서 해결된 항목**:
- [x] **FocusTargetId 키 추가**: 전략 평가 시 기준 타겟 UniqueId 저장 → Replan 시 타겟 유효성 검증에 사용 (전 Role)
- [x] **TacticalObjective 키 추가**: 전술적 의도("Kill", "AoE", "Attack") 저장 → 턴 의도 보존

### 6. 위험지역 회피 통합 — ★ v3.19.8 완성

**현상**: ~~DamagingAoE 회피는 대부분 적용되었으나, PsychicNullZone은 대피(Phase 0.5)에서만 체크. AoE 리포지션/SmartTaunt/Aerial Rush 이동은 위험지역 미검증.~~

**v3.19.8에서 해결된 항목**:
- [x] **통합 HazardZone API**: `CombatAPI.IsPositionInHazardZone()` / `IsUnitInHazardZone()` — DamagingAoE + PsychicNullZone(사이커 전용) 단일 메서드, 사이커 여부 유닛별 캐시
- [x] **MovementAPI 전체 전환**: 6개 이동 함수의 `IsPositionInDamagingAoE` → `IsPositionInHazardZone` (FindRanged/FindMelee/FindRetreat/FindApproach 모두)
- [x] **MovementPlanner 전체 전환**: GapCloser 착지, 근접 이동, 접근 이동, 후퇴 대시 — 모두 HazardZone 통합 체크
- [x] **SupportPlan/OverseerPlan 전환**: 힐 이동, 포지셔닝, 후퇴 — HazardZone 통합
- [x] **AttackPlanner AoE 리포지션 누락 수정**: `GetAoERepositionCandidates()`에 HazardZone 필터 추가
- [x] **TankPlan SmartTaunt 누락 수정**: 도발 이동 위치 HazardZone 체크 추가
- [x] **BasePlan Aerial Rush 누락 수정**: 사전 이동 위치 HazardZone 체크 추가

---

## 작업 완료 판정 기준

어떤 기능이든 "완료"라고 말하기 전에:

1. **전 Role 적용 확인**: DPS/Tank/Support/Overseer 4개 모두에 해당되는가?
2. **Replan 경로 확인**: Replan 시에도 정상 작동하는가?
3. **폴백 경로 확인**: 주 경로 + 폴백 경로 모두 처리했는가?
4. **설정 기본값 확인**: 새 기능의 기본값이 합리적인가? (OFF로 두면 사실상 미구현)
5. **실제 동작 시나리오 확인**: 빌드 성공 ≠ 작동. 실전 시나리오에서 트리거되는 조건이 현실적인가?
6. **런타임 로그 증거 확인** (★ v3.111.19 Phase D.4 추가): 기대 동작이 `GameLogFull.txt`에 증거로 찍히는가?
   - 예: `"[Analyzer] Extra turn CONFIRMED"`, `"Hide=33.6(F0.93/A0.93)"`, `"StayAway=0.70(17.6)"`
   - **빌드 클린 ≠ 실행 증명**. v3.111.0 Phase 5는 빌드 클린이었지만 `task.Wait` 데드락으로 0% 효과 — "완료 선언" 후 배포한 뒤 발견.
   - 기능 검증은 항상 로그 관찰까지 포함. 로그에 증거 없으면 완료 아님.
7. **메트릭 회귀 없음** (Phase 6 이후): `bash scripts/code-metrics.sh` 결과가 `docs/metrics/baseline.md` 가 가리키는 활성 베이스라인 대비 모든 항목 동등 또는 개선. 의도적 악화 (예: 신규 모듈 추가로 LOC 증가)는 commit 메시지에 명시.

### 7. 코드 감사 기술 부채 정리 — ★ v3.22.0 완성

**배경**: 전체 코드베이스 감사 결과 A등급 1건(전략 중복) + B등급 5건 발견

**v3.22.0에서 해결된 항목**:
- [x] **전략 검증 중복 제거**: 4개 Plan의 ~200줄 중복 → `BasePlan.EvaluateOrReuseStrategy()` + `ValidateFocusTarget()` 추출
- [x] **TacticalObjective 누락 수정**: DPSPlan에만 있던 TacticalObjective 설정을 전 Role 통합
- [x] **FocusTarget 로그 ID 누락 수정**: Tank/Support/Overseer에서 focusTargetId 미출력 → 통합 메서드에서 전 Role 출력
- [x] **폴백 상수 SC.cs 중앙화**: CombatAPI/MovementAPI/MainAIPatch/TacticalOptionEvaluator의 하드코딩 `15f` → `SC.FallbackWeaponRange`/`SC.FallbackEstimateDamage`
- [x] **catch 블록 디버그 로깅**: CustomBehaviourTree(2), TurnOrchestrator(2), AoESafetyChecker(1) — 5곳에 `Main.LogDebug()` 추가
- [x] **TurnState Obsolete 필드 제거**: `RemainingAP`/`RemainingMP` 완전 제거 (v3.0.77 이후 미사용)
- [x] **CombatAPI.cs.bak 삭제**: 129KB 백업 파일 정리
- [x] **BasePlan 매직 넘버 SC.cs 이관**: HP_COST_THRESHOLD, DEFAULT_*_ATTACK_COST, MAX_ATTACKS_PER_PLAN, MAX_POSITIONAL_BUFFS

---

## 최근 완료 항목 (검증됨)

- [x] v3.18.20: PreCombatBuff HP 임계값 체크 (SituationAnalyzer.cs)
- [x] v3.18.22: TurnEnding AP 예약 시스템 (BasePlan + 4개 Plan 모두)
- [x] v3.18.24: GapCloser 착지 위치 Self-AoE 안전성 (MovementPlanner.cs, 폴백 경로 미적용)
- [x] v3.19.0: TurnStrategy 전 Role 완성 (Replan 유지, Role별 시드 필터, 미사용 필드 활성화)
- [x] v3.19.0: 무기 스위칭 정상화 (조건 완화, 전 Role Phase 1.55)
- [x] v3.19.0: APBudget 통합 (구조체 추가, 전 Plan effectiveReservedAP, 버프-TurnEnding 잠식 수정)
- [x] v3.19.2: Replan 타겟 유효성 검증 (FocusTargetId — 전 Role 적용)
- [x] v3.19.2: APBudget 강제 (CanAfford()로 공격 루프 AP 예약 중앙 검증 — 전 Plan)
- [x] v3.19.2: 능력 프로파일 (Situation.HasGapCloser/HasSelfAoE/HasGapCloserCombo — SituationAnalyzer 자동 계산)
- [x] v3.19.2: FocusTargetId + TacticalObjective StrategicContext 키 (전 Role)
- [x] v3.19.2: GapCloser 폴백 경로 Self-AoE 안전성 (MovementPlanner — 폴백도 아군 근접 경고)
- [x] v3.19.4: APBudget 팩토리 통합 (CreateAPBudget + EffectiveReserved + effectiveReservedAP 완전 제거)
- [x] v3.19.6: TurnStrategy Role별 시드 필터 제거 + 가중치 스코어링 (전 Role 10시드 평가, 비-DPS 복합 시드 0.85 가중치)
- [x] v3.19.8: 위험지역 회피 통합 (HazardZone API, PsychicNullZone 이동 회피, AoE리포지션/SmartTaunt/AerialRush 누락 수정)
- [x] v3.22.0: 코드 감사 기술 부채 정리 (전략 중복 제거, TacticalObjective 누락 수정, 폴백 상수 중앙화, catch 로깅, Obsolete 제거)
- [x] v3.22.2: AI 로직 감사 (33건 검증 → 25건+ False Positive 확인, SupportPlan AoE 힐 임계값 70f→healThreshold 수정)
- [x] v3.22.4: Turn Order Awareness 확장 (PositionEvaluator 턴 순서 기반 위협 가중, BasePlan.PlanAllyBuff 행동 예정 아군 버프 우선)
- [x] v3.22.6: 마스티프 사역마 Apprehend/Protect 개선 (TeamBlackboard 상태 추적 → 대상 고정/재발행 방지, BestTarget 연동 → 연대공격 극대화, 도달 가능성 체크, Protect 조건 강화 → 근접 적 위협+HP<50%만, OverseerPlan Phase 3.7 재구성 → Apprehend 활성시 전부 스킵으로 AP 절약, Protect Phase 9.5 이동)
- [x] v3.24.0: 전투 규칙 기반 스코어링 개선 Tier 1 (EV 스코어링: hitChance×damage 확률적 기대값 도입 → 이산적 hit threshold 대체, 극저 데미지 감지: EstimateDamage<5 타겟/공격 페널티 → 방어구 관통 불가 감지, Overwatch 포지셔닝: TacticalOptionEvaluator 이동 페널티 + PositionEvaluator 구역 회피, 사거리 품질: PositionEvaluator 이진 LOS → 최적사거리 연속 스코어링 + ExpectedDamageRatio 커브)

### 8. 스킬 사용 로직 체계적 개선 — ★ v3.40.0 완성

**배경**: 스킬 사용 감사 결과 6가지 구조적 문제 발견 ([SKILL_USAGE_AUDIT.md](SKILL_USAGE_AUDIT.md) 참조)

**v3.34.0에서 해결된 항목**:
- [x] **BuffPlanner 스마트화**: ScoreAttackBuff() 점수 시스템 — 0 AP +100, Wildfire AP 부족 +80, KillSimulator 데미지 배율, CC 보너스
- [x] **PostFirstAction 일반화**: PlanPostAction()이 RunAndGun 외 DaringBreach, BringItDown, HitAndRun 등 전체 처리
- [x] **OverseerPlan 마스터 버프**: Phase 4.955에 PlanAttackBuffWithReservation() 삽입
- [x] **이동 전 MP 버프**: Situation.MPBuffAbility + TacticalOptionEvaluator 확장 MP + BasePlan.PlanMPBuffBeforeMove() + 4개 Plan Phase 7.8/8.8

**v3.36.0에서 해결된 항목**:
- [x] **AbilityDatabase 누락 스킬 22개 등록**: Executioner(2), Bounty Hunter(5), Biomancer(1), Pyromancer(2), Telepathy(3), Soldier(1), Navigator(3), Overseer(7)

**v3.38.0에서 해결된 항목**:
- [x] **AutoDetectTiming MP 회복 감지**: Phase 2.5 — 미등록 MP 회복 능력 PostFirstAction 자동 분류
- [x] **0 AP 버프 일괄 사용**: PlanFreeAttackBuffs() — 모든 0 AP PreAttackBuff 전부 계획 (전 Plan Phase 4.05/3.05/4.955b/4.75)
- [x] **0 AP 공격 소진**: PlanZeroAPAttacks() — AP 예산 무관 무료 공격 계획 (전 Plan Phase 5.8/6.5, 최대 3개)

**v3.40.0에서 해결된 항목**:
- [x] **Piercing Shot Prey 인식**: CombatAPI.IsMarkedAsPrey() + ScoreAttackBuff Prey 대상 +60점 (HuntDownThePrey/ChoosePrey_Noble 지원)
- [x] **Cautious/Confident Approach 자동 전환**: PlanApproachStance() — HP/위협/역할 기반 스탠스 선택 (전 Plan Phase 1.8, DPS/Overseer=Confident, Tank/Support=Cautious)
- [x] **Voice of Command 등록 확인**: 기존 등록 (`9c78e44bf8ff44a9afff8370c673c9ad`, PreCombatBuff, AllyTarget)
- [ ] **공격제한 미포함 공격 구분**: 보류 — 게임 API에 명시적 구분 없음, 0 AP는 PlanZeroAPAttacks()에서 이미 처리

### 9. 게시판 피드백 Fix-α (v3.118.0-2) — 구현 완료, ⚠️ 인게임 검증 대기

**배경**: 유저 피드백 4건 트리아지(2026-07-07) 중 확정 갭 3건 수정. 상세 진단은 세션 메모리 `nexus_feedback_triage_2026_07_07.md`.

**v3.118.0 — 빈자리 AoE (포인트 타겟 점유 재검증)**:
- [x] TurnPlan 1-3b: 포인트-공격 패턴 내 의식 있는 적 0 → 리플랜
- [x] ActionExecutor 백스톱: 점유 + 포인트 타겟 아군안전(IsAoESafe) 재검증
- [x] CombatAPI.TryCountUnitsInPattern (패턴 계산 실패 fail-open 신호)
- [x] **✅ 인게임 검증 완료 (2026-07-07 로그)**: `Replan needed: point AoE Machine Spirit Communion ... no longer hits any enemy` + `Plasma Overcharge ...` 2건 실포착. 예외 0.

**v3.118.1→.3 — 자해 능력 HP 게이트 (블루프린트 덤프 실측으로 전제 교정)**:
- [x] ~~v3.118.1: DealDamage 스캔~~ → **死코드였음** (게임 자해는 DealDamage 안 씀)
- [x] v3.118.3: CombatAPI.IsSelfDamagingAbility 를 실제 메커니즘으로 재작성 — `AbilityResourceWounds`(HP 코스트, 주) + self-scoped DealDamage/ApplyDOT(보조), HealInsteadOfDamageFact 회복 변환 제외
- [x] **블루프린트 실측 확정**: 키벨라 자해 3종(BloodOath `590c990c`/VeilOfBlades=BladeShroud `8b7bcaa0`/OathOfVengeance `3774147440`) 전부 AbilityResourceWounds. Bloodletting=Ensanguinate=ApplyDOT
- [x] **⚠️ 근본 수정 아님**: 이 3종은 v3.9.64(2026-02-17)부터 hpThreshold 70f 등록 + Marker/PreCombatBuff/TurnEnding 분기가 이미 HP<70% 차단 중 → v3.118.3은 死코드 교정 + 메커니즘 기반 미등록 방어(defense-in-depth)
- [x] **✅ 인게임 검증 완료 (2026-07-07 로그)**: `[Analyzer] Blocked self-damage Blood Oath: HP 65% < threshold 70%` 12건 — 키벨라 Blood Oath(AbilityResourceWounds) 70% 게이트 작동, 자살 스팸 불가 확정. 예외 0.
- [ ] **제보 원인 재확인 (미해결)**: 최신 버전에서 자해 게이트됨 확인 → 키벨라 사망은 근접 노출(Blade Dance/Spring Attack) 쪽. **제보자 버전 + GameLogFull 필요**

**v3.118.2 — PreferRanged 근접 누수 3경로 차단**:
- [x] FilterAbilitiesByRangePreference 폴백 제거 (하드 제약)
- [x] PlanMeleeAoEAttack 조기 반환 + PlanPostMoveAttack/FindAnyAttackAbility 근접 폴백 배제
- [ ] **인게임 로그 증거**: `RangeFilter: PreferRanged - no ranged available this turn` 발생 턴에 근접 공격 없음 (버프/재배치로 대체되는지 확인)

### 10. 블루프린트 덤프 감사 교정 (v3.118.4-5) — ⚠️ 인게임 검증 대기

**배경**: 블루프린트 원본 덤프 3중 감사(펫/Warp Relay/분류). 상세 `blueprint_audit_findings_2026_07_07.md`.

**v3.118.4 — 능력 분류 3건 교정**:
- [x] Assassin Extermination Mark(`0fab919b`) 미등록 → Marker/EnemyTarget (0뎀 공격 오분류 해소)
- [x] Ensanguinate(`858e84`) SelfDamage/hp60 → PreAttackBuff/hp40 (HP코스트 오인 교정, +3MP 템포)
- [x] RavenCycle(`78e54abc`) PreCombatBuff → FamiliarOnly (제네릭 버프 경쟁 제거)
- [x] **검증 후 제외**: Stabilize(SelfTargetOnly 실은 정확 — 파티효과=릴레이), Growl(저가치)
- [x] **✅ Ensanguinate 검증 (2026-07-07 로그)**: 키벨라 자기시전 1회 — 이전 60%↓ 사장 해소, 자살 아님. 예외 0.
- [ ] **미검증(시나리오 미발생)**: Extermination Mark(Assassin 미출전) / Cycle(Raven Cycle 미발생) — 회귀 없음

**v3.118.5 — Warp Relay 진단 RedirectTargetType 정밀화**:
- [x] CombatAPI.GetRelayRedirectTargetType/IsRelayRedirectEnemyOnly/GetRelayRedirectTypeName
- [x] FamiliarSupport: Enemy-리다이렉트 오탐 Warn 소거 + Any/Ally 로그에 redirect 종류 기록. 하드 veto 미도입(증거 우선)
- [ ] **미검증(시나리오 미발생)**: 2026-07-07 로그에 Warp Relay Psychic Attack 0건(Overseer+Raven+Momentum+피해사이킥 조합 미발생) — 회귀 없음, 다음 기회에 관찰

### 11. Fix γ 대기 — 로그로 확정된 미해결 (2026-07-07)
- **파스칼 DPS 공격불가 (확정)**: `[Analyzer] Pasqal abilities: Debuffs=6, Attacks=0` → Hittable=0 → "DPS no targets" 턴종료 6회 (전투 통틀어 공격19/디버프51/no-target종료6). 공격 kit 이 전부 Debuff 분류 → 제보 "DPS인데 디버프만" 실증. **다음 작업 최우선 후보**.
- **카시아 (부분)**: Support/Hittable=0(Lidless Stare 아군차단) + Frontline 키스톤 시전. 단 HP 100% 유지 → 이번 세션엔 "bullet sponge" 미재현. 포지셔닝 Phase 2 territory.

### 12. AoE 대피 이중계산 + 재대피 루프 (v3.118.6) — ✅ 인게임 검증 완료 (2026-07-11)

**배경**: 사용자 관찰 + 로그 확정. 대피가 여러 번 위치선택/이동(비효율) + 대피 후 공격 안 하고 턴엔드.

- [x] **이중계산 근본**: 대피 TurnPlan 이 짧은 생성자→InitialAP/MP=0→NeedsReplan 3-2 "AP 증가(0→5)" 오판→같은 대피 반복. 로그: `Replan needed: AP increased (0.0->5.0)`.
- [x] **CreateEarlyPhasePlan 헬퍼**: Ultimate/대피/긴급힐에 situation 스냅샷 전달(3개 초기 Phase 공통 버그 일괄).
- [x] **재대피 루프 근본**: 포화 전장서 대피 이동이 AoE 못 벗어남→`Standing in DAMAGING AoE` 재발→루프→stagnation→턴엔드(Hittable>0 인데 공격 안 함).
- [x] **Phase 0.5 `!HasMovedThisTurn` 가드**: 이미 이동했는데 여전히 AoE면 재대피 대신 공격. 첫 대피 보존.
- [x] **인게임 검증 (2026-07-11, v3.118.11 + F2/F3)**: AoE 위험지대 전투에서 3역할(Heinrix DPS/DOOM Overseer/Abelard Tank) 대피 발동 — 유닛당 대피 **1회**만, `AP increased (0.0->5.0)` **소멸**, 재대피 루프 **없음**(대피 후 공격/버프 전환 = F3 게이트 홀딩), Stagnant #1에서 정지(#2/#3·강제 턴엔드 0건). 단, **대피 자체가 AoE를 못 벗어나는 별개 결함 발견 → §14**.

### 13. v3.118.0-6 코드 리뷰 확정 결함 15건 — 수정 대기 (2026-07-10)

**배경**: 릴리즈 범위 c970229..bdf6a8f 전수 리뷰(파인더 10각도 + 적대적 검증 5 + 갭스윕). **작업 지시서: [docs/reviews/2026-07-10-v3.118-code-review.md](docs/reviews/2026-07-10-v3.118-code-review.md)** — 항목별 앵커/메커니즘/수정 방향 + 반박 4건(재수정 금지) 포함. 재발 방지 가드는 적용 완료(CLAUDE.md "AI 플래닝 코드 함정" + Lesson 20 + code-metrics.sh 정규식 확장).

- [x] **그룹 A — 필터 API 내재화 (v3.118.9, 구현 완료 — 인게임 검증 대기)**: F4(자해 게이트 우회, 키벨라 Blood Oath)·F8(Blade Dance 재수집)·F14(0-AP preference) — 관통 원인 1 해소
  - 공유 헬퍼 `CombatAPI.IsSelfDamageBlockedAtHP(ability, hp%)` 신설(임계값 = DB 등록값 우선, 없으면 SC 기본). SituationAnalyzer:833 게이트를 이 헬퍼로 리팩토링(DRY).
  - F4: FindAnyAttackAbility psyker 패스 + 최종 offensive 폴백에 헬퍼 게이트 적용 → Blood Oath 등 raw 재조회 누수 차단.
  - F14: GetZeroAPAttacks에 자해 게이트(무조건) + `preference` 파라미터(PreferRanged 근접 배제) 내재화. planning(PlanZeroAPAttacks)만 실제 preference 전달, count 호출자(스냅샷/replan)는 기본 Adaptive 유지 → F2/F12 count 일관성 보존.
  - F8: PlanSelfTargetedAoEAttack에 `PreferRanged && GetWeaponAttackType==Melee` 게이트(필터와 동일 기준) → Blade Dance 재수집 누수 차단, 원거리 self-AoE 노바는 유지(blanket 아님).
- [x] **그룹 B — 게이트 의도 플래그 (v3.118.7, 구현 완료 — 인게임 검증 대기)**: F1(**Overwatch/Veil TurnEnding 시전 사멸 회귀 — 최상위**)·F5(AllTargets 스테일 시전 무검증)
  - `PlannedAction.RequiresEnemyOccupancy` 플래그 신설(기본 true = Fix E 유지). `PositionalAttack(..., requiresEnemyOccupancy=false)` 옵트아웃 2곳만: BuffPlanner.cs:1623(TurnEnding Overwatch/Veil)·MovementPlanner.cs:1136(후퇴 대시).
  - F1: TurnPlan 1-3b + ActionExecutor 백스톱(:281) 두 게이트에 `&& RequiresEnemyOccupancy` 추가 → Overwatch 3중 차단(replan 루프+백스톱+ally체크) 우회. 양방향 감사: AttackPlanner:963/1060/1371(공격형 AoE)·auto-convert(:129)·MovementPlanner leap(:322/447)는 default true 유지 → Fix E 무손상.
  - F5: AllTargets 생산자는 AerialRush(MultiTargetAttack) 유일. FindBestAerialRushPath 선택 기준과 동일한 Bresenham `CountEnemiesInChargePath` 로 실행 시점(ActionExecutor)+replan(TurnPlan 1-3c) 재검증 → 스테일 라인 시전 시 실패→replan. 죽은 팩토리 2개(MultiTargetSupport/MoveThenMultiTargetAttack, 호출자 0) 제거.
- [x] **그룹 C — replan 생존 상태 (v3.118.8, 구현 완료 — 인게임 검증 대기)**: F2(대피 zero-AP 루프 — v3.118.6 §12 무효화)·F12(짧은 생성자 9곳)·F3(!HasMovedThisTurn 대피 과잉 억제)·F7(RavenCycle 유실)
  - F2+F12: `CreateEarlyPhasePlan` → `CreatePlanWithSnapshot` 리네임 + zeroAP 하드코딩 `0` → `CombatAPI.GetZeroAPAttacks(situation.Unit).Count`. 짧은 생성자 9곳 전부 스냅샷 라우팅(DPS/Tank/Support/Overseer 무기전환·재활성화 + Movement Ultimate실패/무기전환 + TurnPlanner error 폴백 인라인). 잔여 `new TurnPlan(...스냅샷...)`은 풀플랜 엔드포인트 5곳뿐.
  - F3: `PlannedAction.IsEvacuationMove` + `TurnState.HasEvacuatedThisTurn`(RecordAction Move case) + `Situation.HasEvacuatedThisTurn`(SituationAnalyzer 미러). 게이트 `!HasMovedThisTurn` → `!HasEvacuatedThisTurn` → 공격 이동 후 위험지대 재대피 차단 해소.
  - F7: `TurnState.HasExecutedAbilityMatching(predicate)` 신설(HasUsedAbility 옆). `usedWarpRelay` 초기값을 플랜-로컬 false → `Raven && turnState.HasExecutedAbilityMatching(IsWarpRelayTarget)`(Movement ExecuteFamiliarSupportPhase에 turnState 파라미터 추가 + 3콜러 갱신, OverseerPlan:101). OverseerPlan:370 inert 분기(`isRavenBuffPhase && Raven`) 제거 → `if (usedWarpRelay)`.
- [x] **그룹 D — 독립 소형 (v3.118.10, F6/F10/F11/F13/F15 구현 완료 — 인게임 검증 대기 · F9는 설계 결정 대기)**
  - F6: `CombatAPI.GetRangePreference(unit)` 헬퍼(ModSettings 소스, 분석기와 동일) 신설, 하드코딩 `FindAnyAttackAbility(unit, PreferRanged)` 7곳(4파일: AbilityChecks·WeaponSystem·MovementAPI·BestPositionFinding)을 실제 preference 전달로 교체 → 근접 유닛 포지셔닝 hittable=0 붕괴 해소.
  - F10: BuffPlanner 마진 페널티(:628) + BasePlan.Common Phase 9 차단(:71)을 `info.Timing==SelfDamage || CombatAPI.IsSelfDamagingAbility(ability)`로 확장 + 임계값 폴백(등록값>0 ? : SC 기본). 컴포넌트 감지 미등록 wounds 버프도 보호.
  - F11: SelectBestAttack 필터에 `!(PreferRanged && IsGapCloser)` 추가 → 원거리 옵션 0 시 갭클로저 단독 돌격 차단(후퇴 대시는 MovementPlanner 직접 소비라 무영향).
  - F13: Extermination Mark New GUID `542f7f3cab6a41a6859da3ba9c984168` 동일 Marker/EnemyTarget 등록.
  - F15: GetRelayRedirectTargetType의 silent catch(Warn+ex.Message) → `Log.Engine.Error(ex,…)` (무음 실패 해소, 진단 오염 방지).
  - 컷라인: AbilityDatabase.cs 날짜 스탬프 ★ 마커 2곳(:198/:897) → 평문 주석(why 보존, 마커 제거).
  - [x] **F9 (v3.118.11, 사용자 선택 A=warn-only 확정 → 구현 완료)**: SituationAnalyzer 필터 직후 `PreferRanged && !HasRangedWeapon && AvailableAttacks==0`일 때 유닛당 1회 Warn(`_f9WarnedUnits` static). v3.118.2 하드 제약 유지(auto-ignore 아님) — 오설정을 가시화만. 원거리 사이킥 보유 유닛은 필터 후 공격이 남아 미발화.
- ⚠️ **§9/§12 인게임 검증 교차**: §12 검증은 F2/F3 수정 전 **실패 예상** — 로그 해석 시 혼동 금지. §9 근접누수 확인 시 F8(Blade Dance)/F14(0-AP Kick)가 예외로 관찰될 수 있음. F1은 수정 전 `point AoE Overwatch|Veil` grep으로 실증 데이터 확보 가능.
- [x] **로그 사전 점검 (2026-07-10)**: F1 흔적 없음(보유자 미출전 — 판정은 코드 추적 유지) / §12 버그 현장 8회+Stagnant 3유닛 실증(v3.118.6 이전 바이너리) / F2 감시 라인 = 대피 턴 `New 0 AP attack`(Heinrix Slash 보유 확인) / Blood Oath 차단 주체는 이 로그 기준 DOOM(§9 "키벨라" 귀속 재확인 필요). 상세: 리뷰 문서 말미.
- [x] **인게임 검증 1차 (2026-07-11, v3.118.11 두 세션)**: **F9 확정**(Cassia PreferRanged+원거리무기無 → 정확히 1회 Warn, 스팸 없음) / **F2·F3 확정**(§12 참조) / F4 과잉차단 없음(키벨라 HP=100% Blood Oath 정상 시전; hp70 미만 케이스 미발생) / 크래시·예외·replan 루프 0건. **미발동**: F1(Overwatch/Veil 미시전), F5(AerialRush 미시전), F8/F14(해당 유닛 턴 미관찰) — 후속 세션 필요.

### 14. 대피 목적지 도달 불가 — 게임 실행기 트림/턴 사멸 (v3.118.12) — ⚠️ 인게임 검증 대기

**배경 (2026-07-11 AoE 전투 로그)**: §12 재검증 중 발견. 3유닛 전부 대피 목적지가 게임 패스파인더에서 `unreachable, trim path` — Heinrix 한 칸 못미침(여전히 AoE 안), DOOM (66,83)→(66,82) 트림, **Abelard는 완전 실패 → `Nothing to do, finish turn` → AP 5.0 전량 미사용 턴 사멸**.

**근본 원인 (디컴파일 확정)**: 게임 실행기 `TaskNodeSetupMoveCommand`가 endpoint부터 역방향 `CanStopAtNode` = **`UnitMoveVariants.cells[node].IsCanStand`** 검사(SetupMoveCommandHelper.cs:318) + `RuleCalculateMovementCost.Calculate`가 위협지역/override 코스트로 재계산해 추가 절단. 정지가능 prefix < 2포인트면 Failure → 우리 트리가 TaskNodeTryFinishTurn 폴백 = 턴 사멸. 우리 쪽은 **PlanAoEEvacuation과 SetupMovement만 IsCanStand 미검사**(코드베이스 나머지 12곳+는 관례 준수) + 유클리드 거리 사용 + 실패 시 `IsFinishedTurn=true`.

- [x] **Fix A (탐색)**: PlanAoEEvacuation에 `!IsCanStand → continue` + 거리 기준 유클리드 → `cell.Length`(실경로 MP).
- [x] **Fix B (핸드오프)**: CustomBehaviourTree.SetupMovement 4분기(정확일치/A*역탐색/최근접/MP트림) 전부 standability 준수 + 트림 후 부모 체인 standable-walk → 게임이 거부할 endpoint를 아예 안 넘김.
- [x] **Fix C (턴 사멸 복구)**: `TurnOrchestrator.NotifyMoveSetupFailed` 신설 — RecordAction(success=true) 선기록 회수(WasSuccessful/HasEvacuatedThisTurn/HasMovedThisTurn/MoveCount 롤백) + 플랜 취소 → decision node가 턴 종료 대신 Running 반환 → 다음 틱 재계획. ConsecutiveFailures(≤3)+FallbackReplan(≤2) 가드로 바운드. 트리 개조는 배제(게임 Loop가 자식 Failure 시 같은 프레임 동기 재반복 → 프리즈 위험).
- [x] **인게임 검증 1차 (2026-07-11, v3.118.12)**: ① `unreachable, trim path` **0건**(이전 3건) ✅ ③ 턴 사멸 **소멸**(Abelard 정상 대피+후속 플랜, Move setup failed 미발생) ✅ — 그러나 ② **미달**: 3유닛 전부 요청 노드가 게임 UnitMoveVariants에서 거부돼 Fix B 폴백이 1칸 못미친 노드 선택(Heinrix (18.23,31.73)→(16.87,31.73) 등), 여전히 AoE 안 착지. 원인 = **우리 MovementAPI dict(타임아웃 시 player 폴백) vs 게임 AI 변형의 도달성 발산** (서로 다른 3개 타일 전부 거부 = 체계적).
- [x] **Fix D (v3.118.13, 발산 구조 제거)**: 플랜은 BT 틱 안에서 실행되고 게임의 `UnitMoveVariants`가 DecisionContext에 이미 존재(AsyncTaskNodeCreateMoveVariants가 decision node 직전 실행) → `MovementAPI.Set/Get/ClearTickMoveVariants`로 decision node가 ProcessTurn 전후 stash/clear, PlanAoEEvacuation이 **게임 딕셔너리 우선** 사용(없을 때만 자체 계산 폴백). 선택 노드가 게임 변형에 by-construction 존재 → SetupMovement 정확일치 → 전체 경로 실행. 게임 변형에 AoE 밖 정지가능 타일이 없으면 대피 생략(부분 이동으로 MP 낭비 대신 제자리 전투 — 올바른 정책).
- [x] **인게임 검증 2차 (2026-07-11, v3.118.13) — ✅ 전 항목 통과**: ② DOOM 요청 (10.13,39.83)→BestCell (62,84) **정확 일치**·Abelard (19.58,35.78)→(69,81) **정확 일치**, 트림 0, **대피 직후 `Standing in DAMAGING AoE` 미재발 = AoE 탈출 확인**. Abelard는 탈출 후 SmartTaunt 이동+Taunting Scream 3적 도발까지. Heinrix는 3회 검색 전부 `No safe tile found`(게임 메트릭상 탈출 불가) → **제자리 풀 턴**(버프 4+공격 4+이동 2, "No AP remaining" 정상 종료) — 의도한 정책 그대로. 관찰: 같은 턴 내 검색 실패→성공 전이(DOOM/Abelard 첫 시도 실패, 수 초 후 성공) = 틱별 게임 상태(존 만료/MP) 변화의 정직한 반영, 무해.

### 15. 포인트 AoE 착탄 밀림 — 플래너 사전검증 부재 (v3.118.14 수정, 인게임 검증 대기)

**배경 (v3.118.13 검증 로그)**: DOOM이 MP=0/AP=4/Hittable=0 상태에서 Phase 9 "Final debuff Enfeeble → Cutthroat Rebel"이 point (27.7,39.8)를 **3연속 동일하게 선택**, 매번 점유 게이트가 차단 → Fallback replan #1/#2 → Stagnant #3 강제 턴엔드(AP=4 미사용).

**조사 결과 (2026-07-11, 디컴파일+블루프린트 확정) — 게이트가 옳았음**:
- Enfeeble 블루프린트(`Biomancy_Enfeeble_Ability.jbp`): 포인트 AoE 확정 — `AbilityTargetsInPattern` Custom 패턴 반경 3, `IgnoreLos=false`, `IgnoreLevelDifference=false`, CustomRange 10. 우리 DB 등록(PointTarget) 정확.
- **착탄 메커니즘**: 게임 `AoEPatternHelper.GetActualCastNode`가 시전자→타겟 **그리드 라인캐스트**로 착탄점을 정함 — 장애물/절벽에서 멈추면 패턴 중심이 타겟 앞으로 밀림. DOOM(하층 y=-16.1)→적(상층 y=-13.5, 2.6m 절벽): 라인캐스트가 절벽에서 멈춤 → 패턴이 하층에 깔림 + `IgnoreLevelDifference=false`로 상층 배제 → **적 미포함(비어있지 않은 패턴) → count 0 → 게이트 정당 차단**. 실제 시전했어도 같은 계산으로 헛방.
- **결함 = 플래너 사전검증 부재**: `CanUseAbilityOn(유닛)`은 시야 LOS 기준이라 통과 → 안 닿는 타겟을 3연속 재선택. 공격 경로는 Analyzer hittable 계산의 `IsAoEHeightInRange`(:595)가 이미 사전 필터하지만 **디버프/마커 경로는 착탄 검증 전무**. BuffPlanner.PlanDebuff 경로는 Type=Debuff라 1-3b 게이트도 안 타서 **조용한 헛방**(관찰된 Attack-type보다 나쁜 변형).

- [x] **수정 (v3.118.14)**: `CombatAPI.WillPointCastReachTarget(ability, caster, target)` 신설 — 게이트(TryCountUnitsInPattern)와 **동일 계산**으로 "포인트 변환 시전이 타겟을 실제로 맞추는지" 사전 검증, 비포인트/계산실패는 fail-open(게이트와 동일 시맨틱, 과잉차단 방지). 적용 3곳: BasePlan.Common Phase 9 Final debuff(실증 사이트) + BuffPlanner.PlanDebuff(조용한 헛방 변형) + PlanMarker(보험). 기존 site 관례(IsAttackSafeForTarget도 현재 위치 기준)와 동일하게 현재 위치 기준.
- [ ] **인게임 검증**: 다층 맵에서 psyker 디버프 보유 유닛(DOOM Enfeeble) 전투 — `Final debuff SKIPPED (target not in pattern)` 로그 확인 + Enfeeble 3연속 차단→Stagnant 턴엔드 패턴 소멸(대신 다른 행동 또는 정상 턴엔드).

### 16. v3.118.7~14 코드 리뷰 — R1 이동 설정 실패 무한 재계획(프리즈) 회귀 + 위생 8건 (v3.118.15) — ⚠️ 인게임 검증 대기

**배경**: 릴리즈 범위 `bdf6a8f..fa3d1e6` 리뷰. 다중 에이전트 워크플로우가 세션 한도로 규약 각도 1개만 완료 → 나머지 6각도는 단독 정독. **리뷰 문서: [docs/reviews/2026-07-11-v3.118.7-14-code-review.md](docs/reviews/2026-07-11-v3.118.7-14-code-review.md)** (CONFIRMED 1 + 위생 8 + 안전 확인 + 관찰).

- [x] **R1 (medium, v3.118.12 Fix C 회귀)**: `NotifyMoveSetupFailed` 의 `ConsecutiveFailures++` 는 MoveTo 선기록 `RecordAction(success=true)` 가 매 사이클 0 리셋 → 0↔1 진동, 상한 불가. StagnantPlan 은 이미 공격한 턴엔 안 셈 → 포위 상태 재배치 Move 반복 시 **AI 타임아웃 300s 까지 프리즈** 가능(인게임 미발생 — 대피는 게임 dict 로 성공, 잠재 회귀). 수정: `TurnState.MoveSetupFailCount` 전용 카운터 — 1회 재계획(이동 허용) / 2회 `MovementBlockedThisTurn` → Analyzer `CanMove=false` 미러 + ExecuteNextAction 잔여 Move 스킵 → **제자리 재계획** / 3회 턴 종료(하드 상한). `GameConstants.MOVE_SETUP_FAILURES_BLOCK_MOVEMENT=2 / MAX_MOVE_SETUP_FAILURES=3`.
- [x] **위생 H1~H9**: catch 3곳 `Error(ex,…)` / 4 Role 플랜 종결부 `CreatePlanWithSnapshot` 통합(−16줄, ★12) / 차지라인 재검증 `PointTargetingHelper.ChargeLineHitsAnyEnemy` 헬퍼(1-3c+F5 통합) / `HasUsedWarpRelayThisTurn` 헬퍼 / 자해 차단 로그 임계값 복원(`GetSelfDamageHPThreshold`) / XML doc(ClearTickMoveVariants·GetZeroAPAttacks preference 계약) / 날짜 스탬프 3·★ 2 제거 / F9 문구 정정 / deep-if 4209→4202.
- [ ] **인게임 검증**: 이동 설정 실패 로그 관찰 시 — `Move setup failed — cancelling plan for replan (setup failures=1/2 …)` → 재실패면 `movement blocked for the rest of this turn` 후 제자리 플랜(공격/버프)으로 AP 소진 → 프리즈 없음. `Skipping Move — movement blocked` 가 뜨면 플래너가 CanMove=false 를 우회한 경로가 있다는 뜻(어느 플래너인지 앞 로그로 식별).
- 관찰(후속 후보, 결함 아님): 후퇴 대시 착지 AoE 피해의 아군 안전 미검사(v3.118.0 이전부터, IsAoESafe 가 피해 미구분이라 현재 구조론 과잉차단) / 자체 dict 즉시 이동 경로의 게임 도달성 발산 잔존(R1 로 바운드) / code-metrics.sh `Error+ex.Message` 변종 31곳 미집계.

### 17. 커뮤니티 피드백 2건 (v3.119.0) — ⚠️ 인게임 검증 대기

**배경**: 넥서스/커뮤니티 제보 2건. 사용자 전달 → 원인 코드 확인 후 수정.

- [x] **제보 A — "체력 높은 적(보스)과 전투를 피한다"**: 회피 로직은 없음(ShouldRetreat 는 적 체력 미참조). 실제 원인은 **타겟 점수 구조**: 1타킬 +60 / 킬시퀀스 +40~90(효율 비례) vs 위협도 최대 +30 → 체력 큰 보스는 킬 보너스를 **구조적으로 못 받아** 마무리 가능한 잡몹에 항상 밀림.
  - 수정: `CharacterSettings.FinishLowHPEnemies`(기존 **미사용 데드 설정**) 를 실제 배선. `TargetScorer.GetKillPriorityFactor(situation)` 단일 헬퍼로 1타킬·킬시퀀스 **두 경로에 동일 계수** 적용(불일치 방지). 켜짐(기본)=1.0 → **기존 동작 무변경**, 꺼짐=`SC.KillPriorityDisabledMultiplier`(0.33) → 킬 보너스가 위협도와 같은 급이 되어 보스와 경쟁.
  - UI: 캐릭터별 토글 + 설명(5개 언어), 기본값 리셋에 포함.
  - 참고: 같은 클래스의 **미사용 설정 4개 잔존** — `AllowRetreat`/`ConserveAmmo`/`SeekCover`/`UseBuffsBeforeAttack`(UI 미노출이라 사용자 오해는 없음). 배선 또는 제거는 별도 판단.
- [x] **제보 B — "Machine Spirit이 응답하지 않는다"**: 원인은 **실패의 완전 침묵**. `onError` 10곳이 전부 `Log.MachineSpirit.Debug("... (silent)")` 로만 처리 → UI 무표시, 로그도 Debug 라 기본 비노출. "연결 테스트" 버튼도 인사 메시지 1회 전송이 전부라 서버 미실행 시 아무 반응 없음.
  - 수정: `ReportLLMFailure(raw)` 중앙 처리기 — ① 채팅에 `[ERROR] …` 메시지(이 접두사는 ContextBuilder·요약에서 이미 제외되어 대화 오염 없음) ② `DescribeLLMError` 로 원시 오류를 조치 문장으로 변환(연결 거부/404 모델 없음/401·403 키/429/타임아웃/빈 응답) ③ `LastError` 보관 ④ Warn 로그(provider/model 포함). 10곳 전부 교체.
  - `RunConnectionDiagnostic()` 신설 — 설정 유효성 → (Ollama) 서버 도달 + **모델 설치 여부** → 실제 응답 1회(60s) 단계별 판정. "연결 테스트" 버튼이 이걸 호출.
  - 설정 UI 상태줄: 진단 상태(초록/노랑/빨강) + 마지막 실패 사유 + `Provider · Model · ApiUrl` 상시 표시.
- [ ] **인게임 검증**: ① 보스 전투에서 마무리 우선 OFF 시 보스 타겟팅 빈도 증가 ② Ollama 서버 끈 상태로 연결 테스트 → "Cannot reach Ollama at …" 표시, 모델 미설치 시 "ollama pull …" 안내 ③ 채팅에서 실패 시 `[ERROR]` 메시지 노출

### 18. Machine Spirit / LLM 계층 구조 검토 + 오류 진단 일원화 (v3.119.1) — ⚠️ 인게임 검증 대기

**배경**: MS 서브시스템을 프론트/백엔드 관점으로 검토(백엔드 6,861줄 + 프론트 ~1,000줄 + 별도 전투 LLM 스택 5,159줄).

**검토 결과 — 계층은 살아있으나 경계 침식 3곳**:
- ✅ **좋음**: `ChatWindow`(302줄)는 채팅 기록을 주입받고 백엔드 호출이 `OnUserMessage` 하나뿐인 깨끗한 뷰. 메인스레드 블로킹 0(`.Wait()`/`Thread.Sleep` 없음, 전부 코루틴). 프롬프트 5개 언어 분기. 모델별 샘플링 프리셋(공식값+버그 회피). API 키 프로바이더별 분리. `[ERROR]` 접두 규약이 렌더·컨텍스트·요약에서 일관 처리.
- ⚠️ **MainUI ↔ OllamaSetup 결합**: UI 가 `OllamaSetup` 멤버 9종을 직접 조작(State/InstalledModels/IsFetching/IsDeleting/DeleteConfirmModel/TemplateFixedModel/Fetch/Delete/SetupState) + `CoroutineRunner.Start` 9회 → **UI 가 상태 기계를 대신 운전**. ChatWindow 수준 파사드로 좁힐 여지.
- ⚠️ **ContextBuilder 1,945줄**: 공개 API 는 `Build*` 10개인데 1,528줄까지 전부 private. 게임 상태 수집(Party/Combat/World/Equipment/Buffs/Stats)이 프롬프트 빌더 안에 동거, 80자+ 리터럴 102개.
- ⚠️ **전송 계층 2벌**: `MachineSpirit/LLMClient`(631, 스트리밍+클라우드 4종) vs `Planning/LLM/LLMHttpClient`(369, Ollama 전용 결정적). 둘 다 `/api/chat` + UnityWebRequest 수명주기 + keep_alive/options 를 각자 구현. 후자는 "4파일 중복 70% 제거"용 통합 계층인데 MachineSpirit 과는 미통합.
- 기타: `LLMClient._isRequesting` 불리언 하나로 전역 직렬화 → 겹친 요청은 큐 없이 **유실**. RAG 인덱싱은 코루틴(메인스레드 슬라이스, `i%50`/`batch%10` 양보).

- [x] **수정 (v3.119.1) — 오류 진단 일원화**: 검토에서 확인된 **최우선 항목**(방금 고친 대화 쪽과 동일 클래스가 전투 LLM 에 그대로 잔존).
  - `Planning/LLM/LLMDiagnostics.cs` 신설 — `DescribeFailure(raw, httpStatus, wasTimeout, isLocalOllama, apiUrl, model)` 공용 해석기(연결거부/404/401·403/429/5xx/타임아웃/빈응답). `MachineSpirit.DescribeLLMError` 는 이 함수에 위임 → **두 스택이 같은 문구** 사용.
  - 전투 LLM 상태: `CombatLastError`/`CombatLastSuccessTime`/`CombatFailureCount` + `RecordCombatFailure`(Warn 로그, 조치 문구 포함)/`RecordCombatSuccess`. **Judge·Scorer·Commander 3곳 성공·실패 양쪽 배선**.
  - UI: LLM 전투 AI 섹션에 상태 표시 — 실패 시 빨강 `⚠ <조치문구> (휴리스틱 대체 중, N회)`, 정상 시 초록. 5개 언어.
  - `OnCombatEnd` 에서 `ResetCombatState()` — 지난 전투 실패 문구 잔류 방지.
  - **왜 중요한가**: 전투 LLM 은 실패해도 휴리스틱으로 정상 폴백하므로 게임은 계속된다 → 표시가 없으면 "켜져 있는데 실제로는 안 쓰이는" 상태를 사용자가 **영원히 모른다**.
- [ ] **인게임 검증**: Ollama 끈 채 LLM 전투 AI 켜고 전투 → 설정 화면에 `⚠ Cannot reach Ollama at … (휴리스틱 대체 중, N회)` 표시, 서버 켜고 재전투 시 초록 전환.
- [ ] **후속 후보(미착수)**: MainUI↔OllamaSetup 파사드 / ContextBuilder 게임상태 수집 분리 / 전송 계층 통합 / `_isRequesting` 요청 유실.

### 19. 인게임 검증에서 드러난 LLM 오류 노이즈 2건 (v3.119.2) — ⚠️ 재검증 대기

**배경**: §17/§18 검증 중 사용자가 "UI에 에러 메시지가 보임" 보고. 로그 확인 결과 **표시 자체는 의도대로 동작**(Ollama 미실행 → `HTTP 0: Cannot connect` → 채팅 `[ERROR]` + 상태줄)했으나, **반복 노출 2건**이 드러남. 앞서 "도배 위험 없음"이라 판단한 것은 오판(IdleMode 기본 Off 가정 — 실제 사용자는 High).

- [x] **N1 — 자동 발화 실패가 채팅을 채움 (v3.119.0 이 유발)**: IdleMode High 에서 60초마다 유휴 코멘트 시도 → 매번 실패 → `[ERROR]` 메시지가 분당 1개 누적(실측 6분간 7건). 인사·이벤트 반응·요약도 동일 경로.
  - 수정: `ReportLLMFailure(raw, **userInitiated**)` — **사용자가 직접 보낸 요청(채팅 입력·연결 테스트)만 채팅에 표시**, 자동 발화는 설정 상태줄(`LastError`)로만 알림. 호출 10곳 중 사용자 경로 2곳(OnUserMessage 스트리밍/비스트리밍)만 true, 자동 6곳 false.
  - Warn 로그도 동일 사유 반복 시 60초 1회로 억제(사용자 요청은 항상 기록 — 본인이 방금 시도했으므로 즉시 근거 필요).
- [x] **N2 — LLMWarmup 무한 재시도 로그 폭주 (기존 결함, 이번에 노출)**: `TryTickWarmup` 은 매 프레임 호출인데 실패 시 `_warmedModels` 에 등록하지 않아 재시도 간격이 사실상 연결거부 왕복시간(~1.2초). **실측 6.5분간 `Preloading` Info 로그 324줄**(전체 886줄의 37%) — 진단 로그가 묻힘. 게다가 실패 사유는 Debug 라 보이지도 않음.
  - 수정: 백오프 `5→15→30→60초`(`_nextAttemptTime`/`_consecutiveFailures`), 첫 시도만 Info·이후 Debug, **첫 실패에서 `LLMDiagnostics.RecordCombatFailure`** 호출 → 전투 시작 전에 설정 화면에서 "LLM 사용 불가" 확인 가능. 성공 시 백오프·상태 리셋.
- [ ] **재검증**: Ollama 끈 채 5분 방치 → ① 채팅에 `[ERROR]` 1건 이하(사용자가 직접 물었을 때만) ② `Preloading` 로그 5줄 이하 ③ 설정 상태줄에 `⚠ Cannot reach Ollama …` 표시. Ollama 켜면 초록 전환 + 채팅 정상 응답.

### 20. UI 디자인 — 개발자 UI 인상 완화 + 배율 스케일링 완성 (v3.120.0) — ⚠️ 인게임 검증 대기

**배경**: 사용자 피드백 "개발자 UI 스타일보다 보기 편한 스타일이어야 할 듯, 몇몇 부분은 복잡해 보임". 측정 결과 **복잡도가 2개 탭에 집중**:

| 탭 | 줄수 | 컨트롤 | |
|---|---|---|---|
| Party/Gameplay/Combat/Language | 31/52/68/36 | 0/6/2/1 | 플레이어용 — **이미 단순** |
| Performance/Debug | 47/84 | 1/7 | 개발자용 |
| **LLM Combat AI** | **460** | **11** | 파워유저 |
| **Machine Spirit** | **803** | **25** | 파워유저 |

→ **"UI 가 복잡하다"의 정체 = 선택적 고급 기능이 필수 기능과 같은 무게로 노출됨**(LLM 2개 탭이 전체 78%).

- [x] **A. 탭 2단 구조**: 필수(Party·Gameplay·Combat·**Machine Spirit**·Language) 항상 표시 + 고급(LLM Combat AI·Performance·Debug)은 `▶ 고급` 토글로 접힘. 기본 접힘, `Settings.ShowAdvancedTabs` 로 세션 간 유지. 접을 때 고급 탭을 보고 있었으면 Party 로 복귀(빈 화면 방지). **Machine Spirit 은 모드 간판 기능이라 사용자 결정으로 필수 탭 유지**. 첫 화면 컨트롤 노출 36개 → 8개.
- [x] **C-1. 간격 스케일링 (핵심 결함)**: `GUILayout.Space(n)` **93곳이 전부 고정 픽셀** — 배율 0.8~2.5x 에서 글자·버튼만 커지고 여백은 그대로라 고배율에서 답답하고 저배율에서 성겼다(너비/높이는 66곳 중 65곳이 이미 `Sd()` 적용 — 간격만 누락). `UIStyles.Space(baseDim)` 헬퍼 + 4단계 토큰(`SpaceXS 3 / SM 5 / MD 10 / LG 15`)으로 **93곳 전부 치환**, 기존 7종 임의값(1/2/3/5/8/10/15) 통일.
- [x] **C-2. 대비 미달 색상**: `TextDim #666666` → `#7A7A7A` (배경 #1A1A1E 대비 3.0:1 → 4.6:1, WCAG AA 충족). 8곳 사용.
- [x] **C-3. ChatWindow 배율 대응**: MIN/MAX 크기(280×250 / 800×1000)와 버블 패딩이 하드코딩이라 고배율에서 최소폭에 글자가 몇 자 못 들어가던 문제 → `Sd()` 적용.
- [ ] **인게임 검증**: ① 첫 화면에 탭 5개 + `▶ 고급` ② 고급 펼침/접힘이 재시작 후 유지 ③ **배율 0.8x·1.5x·2.5x 에서 레이아웃 확인**(여백이 비례 확대되는지) ④ 채팅창 고배율에서 최소 크기 정상
- 미착수(후속 후보): Machine Spirit 탭 내부 단계 분리(B안 — 상태 한 줄 + "설정 변경" 뒤로 설치·모델관리 숨김, 803줄 재구성) / 색상 토큰 중복(`Danger`=`RoleRed`, `Green`=`RoleGreen`) 의미 기준 통일.

### 21. 이동/타일 선택 — "아직 안 움직인 적은 제자리에 있다" 가정 (v3.120.1 계측) — ⚠️ 데이터 수집 대기

**배경**: 사용자 가설 — "각 유닛이 자신의 시야에 안 보이는 적은 없다고 보고 그 방향을 안전하다고 판단하는 것 아닌가".

**코드 분석 결과 — 가설은 절반 맞음, 원인은 다름**:
- **가시성 개념 자체가 없음**: `IsVisible`/`Stealth`/`FogOfWar` 코드베이스 grep 0건. `CombatAPI.GetEnemies` 는 시야 무관하게 전투 참가 적 전원을 반환 → "안 보이는 적을 없다고 취급"하지는 **않음**.
- **타일 점수의 위험 4항목**(`MovementAPI.PositionScoring.TotalScore`):

| 항목 | 크기 | LOS 의존 | 적 이동 반영 |
|---|---|---|---|
| `+ HideScore` | **최대 110 (최대 항목)** | 예 | **조건부** ⚠️ |
| `− ExposureScore` | sqrt(n)×10 (1명 10 · 10명 32) | 예 | **아니오** ⚠️ |
| `− EnemyTurnThreatSum × 8` | 적 1명당 8 | **아니오** | **예** ✅ |
| `+ StayingAwayBonus` | ×10~40 | 아니오 | 예 ✅ |

- **진짜 구멍**: `TileScorerPort.GetEnsuredCoverComponents`(:164~203)는 적별로 예상 이동 위치 전체에 대해 worst-cover 를 취하지만, **예상 이동이 없는 적은 현재 위치 LOS 로 fallback**. 예상 이동 출처인 `EnemyMoveCache` 는 Harmony 로 **게임이 그 적의 턴에 계산한** `AsyncUpdateEnemyMoveVariants` 를 가로채 저장(`EnemyMoveCachePatch.cs:87`) → **아직 이번 전투에서 행동하지 않은 적은 캐시가 없음**.
  - 즉 정확한 표현은 "안 보이는 적을 무시"가 아니라 **"아직 안 움직인 적은 지금 자리에 계속 있을 것으로 가정"**. 벽 뒤에 숨었는데 그 적이 걸어 나와 쏘는 상황이 이 구멍.
  - `EnemyTurnThreatSum`(LOS 무관·이동 반영)이 부분적으로 상쇄하지만 적 1명당 8점 vs HideScore 최대 110 으로 비중 차이가 큼.
- **부수 발견 — 거짓 설정**: `UsePredictiveMovement` 가 UI 에 노출·저장되는데 **로직에서 읽히지 않아** 꺼도 아무 일이 없었음. (앞서 찾은 데드 설정 4개는 UI 미노출이라 무해했으나 이건 사용자가 끌 수 있고 껐다고 믿게 됨 — 더 나쁜 종류.)

- [x] **C. 계측 추가 (v3.120.1)**: `PredictedEnemyMoves.Compute` 의 캐시 히트 로그를 Debug → **불완전할 때만 Info**(라운드 번호 포함, 완전하면 Debug 유지 = 정상 상태는 조용히). 형식: `[PredictedMoves] R2: 3/8 enemies have predicted moves — 5 uncached (their cover/exposure judged from current position only)`
- [x] **D. 거짓 설정 배선 (v3.120.1)**: `situation.CharacterSettings?.UsePredictiveMovement ?? true` 게이트 추가 — 끄면 `PredictedMoves = null` 로 예측 없던 시절 동작.
- [ ] **데이터 수집**: 전투 1~2판 후 `[PredictedMoves]` 로그 확인 — **라운드별 미보유 비율**이 핵심. R1 에서 높고 R2+ 에서 낮아지면 "첫 라운드 한정 문제", 계속 높으면 구조적 문제.
- [ ] **A안 (데이터 확인 후 판단)**: 캐시 없는 적을 `GetEnemyThreatRangeInTiles` 기반 도달 반경으로 근사해 worst-cover 계산. **타일 점수 최대 항목(110)을 건드리므로 전 유닛 포지셔닝이 바뀜** — LESSONS_LEARNED "AI 점수 튜닝의 한계"에 따라 인게임 관찰 없이 착수 금지.

### 22. 후퇴 위치 선정이 "적 추격 가능성"을 안 봄 + 쿨다운 턴에도 사거리 상한 적용 (v3.121.0) — ⚠️ 인게임 검증 대기

**배경**(카시아 후퇴는 2026-08-16 23:04 세션에서 개선 확인됨): 사용자 관찰 "전투 초반 카시아 첫 이동이 적에게 너무 가까웠고 실제로 총에 맞았다" → 로그 실측으로 **원인 2겹 확정**.

**실측 (2026-08-16 22:28 세션, v3.120.1)**:
- 이동 사유 `[Support] Phase 8.7: Tactical reposition (all attacks on cooldown, MP=23.0)`
- 카시아: `EffectiveRange=10.0`, `AutoMinSafe=3.0`, **MP=23** (≈17타일 이동 가능)
- 판정 `InDanger=False` → 이동 후 **HP 100% → 85% → 69%** (피격 확인)

**원인 ① 후퇴 점수에 적 턴 위협 누락**: `FindRetreatPositionSync` 점수 구성은 거리/이동거리/경로위협(AoO·AoE)/엄폐/아군밀집뿐 — **`EnemyTurnThreatSum`(적이 다음 턴 이 자리를 칠 수 있는가)이 빠져 있었다.** 일반 공격 위치 선정(`FindRangedAttackPositionSync`)에는 이미 있고 TotalScore 에서 ×8 로 반영된다. 즉 **"물러설 자리를 고르면서 적이 쫓아올 수 있는지는 안 봤다"**(사용자 표현: "행동 이후의 미래를 생각 못함").
  - ※ 검토 중 오독 정정: 로그의 `TurnThreat=-7.0` 은 점수가 아니라 **위협 적 수(7명)** 이며 실제 감점은 ×8 = −56. 일반 이동 경로의 위협 반영은 정상 작동 중이었다(검산: 107.6+25+20+18.6+12+24+7.2−10−56 = 148.4 = 로그 score 일치).

**원인 ② 쿨다운 턴에도 사거리 상한**: `maxSafeDistance = MaxRetreatDistance = EffectiveRange − 1` (카시아 9칸). 초과 시 `excess²×10` 제곱 패널티 + `effectiveDistForScore = min(dist, maxSafe)` 로 **9칸 초과는 안전 점수가 더 오르지 않음** → 멀리 갈수록 이득 0/벌점 폭증 = 사실상 하드 캡. 그런데 Phase 8.7 은 **정의상 "이번 턴 공격 전부 쿨다운"** 일 때만 실행 → 사거리 유지로 얻는 게 없는 상황에서 적 사거리 안에 강제로 남았다.

- [x] **수정 ①**: `FindRetreatPositionSync` 점수에 `EnemyTurnThreatSum` 추가 (공격 위치 선정과 동일 계산 재사용).
- [x] **수정 ②**: Phase 8.7 한정으로 상한 완화 — `maxSafeDistance = max(사거리−1, 사거리 + 다음턴MP타일)`. 원칙 "다음 턴에 사거리로 복귀할 수 있는 만큼은 물러서도 된다". 이동력 낮은 유닛은 상한이 자연히 작아져 과도 후퇴도 방지. `CombatAPI.GetNextTurnMP(unit)` 신설(턴 시작 AP Blue, 실패 시 현재 MP 폴백).
- [x] **검증 로그**: `TacticalReposition: (x,z), score=…, move=…m, cover=…, nearestEnemy=Nt, enemyTurnThreat=N, maxSafe=Nt`
- [ ] **인게임 검증**: 같은 상황(공격 쿨다운) 재현 시 ① `maxSafe` 가 사거리−1 보다 크게 잡히는지 ② `nearestEnemy` 가 이전보다 멀어지는지 ③ `enemyTurnThreat` 가 0 에 가까운 자리를 고르는지 ④ 후퇴 후 피격이 줄었는지. **후퇴 행동 전반이 바뀌므로 다른 유닛의 후퇴도 함께 관찰할 것.**
- ✅ §39 에서 처리(사용자 제기, 별건): **서포터는 무기 사거리가 아니라 "아군 지원 거리" 기준이어야** — Phase 8.7 후퇴는 역할 무관하게 무기 사거리만 본다. `PlanMoveTowardAllies` 가 별도로 있으나 이 경로와 연결돼 있지 않음. / `AutoMinSafe = 사거리×0.3`(카시아 3칸) 적정성 — 원거리 유닛 치고 가까움(단 이번 사건의 원인은 아님).

### 23. Overseer 후퇴가 존재하지 않는 사역마(맵 원점)를 향함 + 한 턴 이중 이동 (v3.121.1)

**배경**: §22 수정 인게임 확인 중 사용자 관찰 — "카시아는 안전해졌는데 DOOM(주인공)이 적 한복판으로 들어갔다. 다만 주변 적의 행동 순서가 나중이었으니 그걸 계산한 선택이면 괜찮을 수도."

**답: 턴 순서 계산이 아니다.** 턴 순서를 보는 곳은 `TargetScorer`(`TurnUrgency` — 먼저 행동할 적을 우선 사격)뿐이고 **위치 선정 경로에는 이니셔티브 개념이 전혀 없다.** 또 라운드제에서는 순서와 무관하게 각 적이 내 다음 턴 전에 정확히 1회 행동하므로 "적 턴이 나중 = 더 안전"도 성립하지 않는다(유일한 실제 차이는 "그 사이 아군이 먼저 처치할 가능성"이며 이는 모델링돼 있지 않음).

**실측 (2026-08-16 23:04 세션, v3.121.0)**:
```
[Overseer] CreatePlan: AP=1.0, MP=5.0, FamiliarType=, HasFamiliar=False
[Overseer] PlanOverseerRetreat: maxFamiliarRange=15.0m, currentDist=205.1m
[Overseer] Retreating toward familiar (current=205.1m → 199.3m)
[Overseer] Phase 8.5: Safe retreat within familiar range: ahead of party (7.5m forward)
[MovementPlanner] TacticalReposition: (-93.8,174.8), … nearestEnemy=2.8t, enemyTurnThreat=3, maxSafe=12.7t
[Overseer] Phase 8.7: Tactical reposition (all attacks on cooldown, MP=5.0)
[TurnPlan] Created: Actions=3  — [Move]→(-87.08,54.53,170.78) / [Move]→(-93.83,54.49,174.83) / [Buff]
```

**원인 ① 사역마 없음인데 사역마 후퇴 실행 → 좌표가 (0,0,0)**: `SituationAnalyzer`(:1424~1427)는 `HasFamiliar=false` 면 `FamiliarPosition` 대입 **전에 조기 return** → `default(Vector3)` = 맵 원점으로 남는다. `PlanOverseerRetreat` 은 `HasFamiliar` 를 확인하지 않고 `Distance(unit.Position, Vector3.zero)` 를 "사역마까지 거리"로 사용.
  - **검산 확정**: 이동 목적지 `(-87.08, 54.53, 170.78)` 의 원점까지 거리 = √(7582.9+2973.5+29165.8) = **199.30m** = 로그의 "→ 199.3m" 소수점 일치. 두 번 발생했고 둘 다 `currentDist=205.1m`(동일 시작 위치, 원점 기준).
  - 게다가 이 "사역마 쪽으로 이동" 폴백 분기(:1318~1326)에는 **적 거리 검증이 없다** — 검증(`distImprovement >= 2m`)은 `bestPos.HasValue` 분기에만 있음. 즉 **적을 전혀 보지 않고** 원점 방향 타일을 고름.
  - DOOM 은 자동 감지가 `Support=42, Overseer=0 → Support` 인데 **사용자 수동 설정이 Overseer**(`GetEffectiveRole`: Auto 가 아니면 설정값 그대로). 사역마(Raven)가 있는 턴/없는 턴이 섞여 있어 없는 턴마다 이 경로를 탔다.

**원인 ② 한 턴 이중 이동**: `hasMoveAfterPhase8` 은 Phase 8.5 **이전**(:1052)에 계산되는데 Phase 8.5 가 Move 를 추가하고도 **플래그를 갱신하지 않아** Phase 8.7 이 두 번째 Move 를 추가. 두 이동 모두 **이동 전 위치·동일 `remainingMP`** 기준으로 계산(`Cache HIT slot1 (AP=5.0, 58 tiles)`)되어 서로 모순. 이번엔 첫 이동으로 MP 가 0 이 되어 두 번째는 버려졌으나(`MP=0.0`), MP 가 넉넉했으면 비정상 이동.

- [x] **수정 ①**: `PlanOverseerRetreat` 진입 가드 — `!HasFamiliar || Familiar == null` 이면 `PlanRetreat`(= `FindRetreatPositionSync`, §22 에서 적 턴 위협 반영됨)로 위임.
- [x] **수정 ②**: Phase 8.5 가 Move 를 추가하면 `hasMoveAfterPhase8 = true`. 로그 문구도 "within familiar range" 제거(실제로 일반 후퇴일 수 있어 오해 유발 — 이번 조사에서 실제로 오해를 유발했음).
- [ ] **인게임 검증**: 사역마 없는 턴의 DOOM 이 ① `PlanOverseerRetreat: No familiar — delegating to standard retreat` 를 찍는지 ② 한 턴에 Move 가 1개만 잡히는지 ③ 적과의 거리가 확보되는지.
- 별건(미착수): **위치 선정에 턴 순서 반영** — "아군이 먼저 처리할 적"을 덜 위협으로 볼지. 이번 건의 원인은 아니므로 독립 과제.

### 24. 설정 파일에 적/NPC 항목 795개 누적 (v3.121.2)

**배경**: §23 의 "DOOM 역할이 Overseer 로 잘못 잡혀 있다" 를 계기로 사용자가 "여러 세이브를 오가며 설정이 꼬인 것 아닌가, 저장 기준점을 바꿔야 하나" 제기.

**먼저 확인한 것 — 세이브 분리는 정상. DOOM 건은 세이브 꼬임이 아니다.**
- 설정은 이미 회차별 파일(`settings_{Player.GameId}.json`). 실제로 5개 파일이 분리 존재.
- 현재 회차 파일에 DOOM `"Role": 4`(= Overseer) 가 **실제로 저장돼 있음** → 다른 세이브에서 새어 들어온 게 아니라 이 회차에서 UI 로 설정된 값.
- 모드가 `Role` 을 프로그램적으로 쓰는 경로는 `TurnOrchestrator:1798`(게스트 아군 → DPS) 하나뿐이고 Overseer 를 쓰지 않는다.
- 같은 회차 안에서 세이브 슬롯이 달라도 설정을 공유하는 것은 의도된 동작이며 정상 작동 중.

**실제 결함 (실측)**: 현재 회차 파일 **500KB / 항목 813개**, 그중 **795개가 `CharacterName` 이 빈 문자열**(적·NPC). 실제 캐릭터는 18개뿐.
- `GetOrCreateSettings(unit.UniqueId, ...)` 가 **분석되는 모든 유닛**(적 포함)에 대해 항목을 생성한다. `AoESafetyChecker.cs:347/446` 은 이름 인자 없이 호출 → 이름 빈 항목.
- v3.6.23 은 **자동 저장만** 껐고 **항목 생성 자체는 그대로** → 게임 저장 시점에 전부 파일로 나간다.
- UI 에는 `GetPartyMembers()`(파티만) 로 표시되므로 사용자 눈에는 안 보인다.

- [x] **수정: 무정보 항목 프룬** — `PruneUninformativeEntries` 를 `Load()`/`Save()` 양쪽에 연결. **보존 규칙: 이름이 있거나 로스터에 속하면 무조건 보존.**
  - **무손실 근거**: 이름 없는 항목은 값이 항상 `DefaultSettings` 사본이다 — 사용자가 편집할 방법이 없기 때문. UI 편집은 `DrawCharacterRow → GetOrCreateSettings(character.Id, character.Name)` 를 거치고 `character.Name` 은 `GetPartyMembers()` 의 `unit.CharacterName ?? "Unnamed"` 라 **항상 비어 있지 않다**. 게스트 아군 자동 설정도 이름과 함께 생성된다. 따라서 제거해도 다음 조회 때 동일 값으로 재생성된다.
  - **로스터 기준은 `Player.AllCharacters`** — `PartyAndPets` 가 아니다. 디컴파일 확인(`Player.cs:615`, `AddCharacterToLists`): 파티·펫·벤치(Remote/Detached) 동료·크로스씬 유닛을 모두 포함 → **배에 두고 온 동료의 설정이 지워지지 않는다.** 조회 실패 시 `null` 반환 → 이름 규칙만 적용(더 보수적).
- [ ] **인게임 검증**: 로드 시 `[PerSaveSettings] Loaded … — N 개 무정보 항목 제거됨`, 게임 저장 후 `settings_6101f716….json` 크기가 500KB → 10KB 대로 감소, 파티 탭 설정이 그대로 유지되는지.
- 미착수(사용자와 합의하에 보류): **동료 설정을 블루프린트 GUID 기준 전역 저장** → 새 회차에도 튜닝 유지. 단 주인공·용병은 블루프린트가 공유돼 회차끼리 섞일 위험이 있어 "동료=전역 / 주인공·용병=회차별" 2층 구조 + 기존 파일 마이그레이션이 필요. 실익은 분명하나 설계 변경이라 별건.

### 25. 모델 목록 최신화 — 폐기된 Groq 모델 3종·존재하지 않는 태그·크기 판정 붕괴 (v3.122.0)

**배경**: 사용자 제기 "머신스피릿과 전투 LLM 의 모델들이 옛날 것 같다. 커스텀 모델은 빼고 Gemma/Qwen 같은 검증된 것으로." → 전수 조사 결과 **이미 고장난 항목**이 있었다.

**조사 결과 (2026-08-16 기준, Ollama·Groq·Gemini·OpenAI 공식 문서 확인)**

- **Groq 프리셋 3종 전부 폐기**: `llama-3.3-70b-versatile`(**2026-08-16 폐기**, Groq 기본값이었음), `qwen/qwen3-32b`·`meta-llama/llama-4-scout-17b-16e-instruct`(**2026-07-17 폐기**). → Groq 공급자가 통째로 동작 불능이었다. 공식 대체: `qwen/qwen3.6-27b`, `openai/gpt-oss-20b/120b`.
- **`gemma4:27b` 은 존재하지 않는 태그**(MS 27B+ 티어의 ★ 항목). Gemma 4 실제 크기는 **e2b · e4b · 12b · 26b · 31b**.
- **`GetModelSizeClass` 가 부분 문자열 매칭이라 신형 태그에서 붕괴**: `gemma4:31b`→"1b" 매칭→**소형(4096 컨텍스트)**, `qwen3.5:0.8b`→"8b" 매칭→중형, `gemma4:26b`·`e2b`·`qwen3.5:2b`·`:35b`·`:122b`→매칭 실패→중형 폴백. 이 값이 컨텍스트 크기와 히스토리 윈도우를 결정하므로, **고치지 않고 모델만 추가하면 새 모델이 조용히 잘못 설정된다.**
- **기본값과 추천 불일치**: MS 기본 `gemma3:4b-it-qat`(1년 전) vs UI ★추천 `gemma4:e4b` → 처음 켜는 사용자가 구세대를 받았다.
- **티어 라벨 오류**: "4B (6GB GPU)" 티어에 `gemma4:e4b` = **9.6GB**(6GB VRAM 에 안 들어감). 같은 모델의 QAT 판 `gemma4:e4b-it-qat` 는 **6.1GB**.
- **세대 불일치**: 전투 탭 `qwen3.5`(2개월) vs MS 탭 `qwen3:14b`/`qwen3:32b`(10개월).
- **클라우드 노후**: OpenAI `gpt-4o`/`gpt-4o-mini`, Gemini `2.5-*`(현행 stable 은 3.x).

- [x] **`GetModelSizeClass` 숫자 파싱으로 교체** — `ParseParamBillions` 신설. `숫자+b`(십억)/`숫자+m`(백만) 중 **가장 앞의 것**을 취한다(MoE `26b-a4b` 는 총량이 메모리를 결정하므로 앞의 26 이 맞다). 경계 상수 `SIZE_CLASS_SMALL_MAX_B=6` / `SIZE_CLASS_LARGE_MIN_B=20`. **csc 로 30 케이스 검증 전부 통과**(신형 태그 + 사용자 로컬 설치 모델 + 양자화 접미사 오탐 + 회귀 케이스).
- [x] **Groq 3종 교체** + Gemini 3.x + OpenAI GPT-5.4/5.5 로 클라우드 갱신. **Gemini 3.1 Pro 는 preview 라 제외** — preview 는 2주 예고로 폐기 가능해 프리셋에 넣으면 이번 Groq 사태가 반복된다.
- [x] **MS Ollama 티어 재구성** (Gemma 4 + Qwen 3.5 만): Light(6GB) `gemma4:e4b-it-qat`★/`e2b-it-qat`/`qwen3.5:4b` · Medium(12GB) `gemma4:12b`★/`e4b`/`qwen3.5:9b` · Large(24GB) `gemma4:26b`★/`31b`/`qwen3.5:27b`. `gemma4:27b`(존재하지 않음) 제거.
- [x] **커스텀 모델 4종 제거**: `elated_hamilton_557/daichi-12b`, `michaelbui/nemomix-unleashed-12b:q4-k-m`, `jean-luc/big-tiger-gemma:27b-v1c-Q3_K_M`, `VladimirGav/gemma4-26b-16GB-VRAM`. **단 `DetectFamily` 의 이름 매핑(daichi/big-tiger/nemomix)은 존치** — 이미 설치해 쓰는 사용자의 샘플링 설정이 바뀌지 않도록.
- [x] **전투 카탈로그 보강**: `gemma4:e2b-it-qat`(4.3GB)·`e4b-it-qat`(6.1GB)·`12b`(7.6GB)·`31b`(20GB)·`qwen3.5:35b`(24GB) 추가.
- [x] **기본 모델 갱신**: Ollama `gemma4:e4b-it-qat`, Groq `qwen/qwen3.6-27b`, Gemini `gemini-3.5-flash-lite`, OpenAI `gpt-5.4-mini`.
- [x] **인접 결함 수정 — 진단이 거짓 양성을 냈음**: `RunConnectionDiagnostic` 의 설치 모델 확인이 **양방향 `StartsWith`** 라 `gemma4:e4b` 설치 + `gemma4:e4b-it-qat` 설정이면 "설치됨" 으로 통과시켰다. Ollama 는 태그를 정확히 찾으므로 실제 호출은 404 → **진단을 통과했는데 동작하지 않는** 상태가 된다(§18 에서 만든 진단의 존재 이유를 무력화). 정확 일치 + 태그 생략 시 `:latest` 별칭만 허용으로 축소.
- **의도적으로 유지**: `RECOMMENDED_JUDGE_MODEL` / `LLMHttpClient` 폴백 = `gemma4:e4b`. QAT 로 바꾸면 이미 `gemma4:e4b` 를 받아 둔 사용자(테스터 포함)의 전투 LLM 이 즉시 404 가 된다.
- **보류**: qwen3.6(27b/35b)·qwen3.8(27b) — 각각 2026-08-14·08-15 출시로 검증 기간이 짧고, **27B 이상 크기만 있어** 저사양 사용자에게 의미가 없다.
- [ ] **인게임 검증**: MS 탭 티어 3개가 새 목록으로 뜨는지, 모델 다운로드가 실제로 되는지(`gemma4:e4b-it-qat`), 설치 안 된 모델 설정 시 연결 테스트가 **정직하게 실패**하는지.

### 26. LLM 방법론 최신화 — 구조화 출력 재도입 + 대화 프롬프트 캐시 복구 (v3.123.0)

**배경**: 사용자 제기 "LLM 대화 방법론과 전투 로직이 예전에 개발한 내용이라 최신 기준으로 개선할 게 있는지 검토".

#### ① 전투 LLM: Ollama Structured Output(`format`) 재도입

**이전 상태**: `LLMJudge` 주석은 "Structured Output 으로 강제"라고 적혀 있었으나 **실제 요청에 `format` 필드가 없었다.** 응답은 수동 문자열 파싱(`IndexOf`/`Substring`/문자 단위 스캔) + 3중 폴백.

**금지 사유가 해소됨**: 메모리 [[llm-gemma4-primacy-bias]] 에 "Ollama `think=false` + `format` 조합 버그(issue #15260) — format 재도입 시도 금지" 로 기록돼 있었다. 그 이슈는 **PR #15678 (2026-04-21 머지)** 로 수정됐다 — think 값에 따라 첫 토큰부터 format 을 적용하도록 변경.

**재도입 전 실측** (Ollama 0.24.0 및 업데이트 후 0.32.13, 모두 `think=false`):
| 모델 | 스키마 | 결과 |
|---|---|---|
| gemma4:e4b | 문자열 enum + 정수 범위 (Scorer 형태) | 3/3 준수, temp=0 에서 완전 결정적 |
| qwen3.5:9b | 동일 | 3/3 준수, 결정적 |
| gemma4:e4b | 배열+문자열 (Confidence 형태) | 3/3 준수, ratios 합=1.0 |

- [x] `LLMSchemas.cs` 신설 — Scorer/JudgeChoice/JudgeConfidence 스키마. Scorer 는 **숫자가 아니라 문자열 enum** 으로 강제(v3.102.0 이 카테고리를 우선한 이유와 동일 — 소형 모델은 범주가 안정적).
- [x] `LLMHttpClient.BuildChatRequest` 에 `format` 옵션 파라미터 추가. 미지정 시 종전 요청과 바이트 동일.
- [x] Scorer / Judge(choice) / Judge(confidence) 3곳 배선. 프롬프트에도 "Return as JSON" 명시(Ollama 권장).
- [x] `TryParseConfidenceJson` 추가 — `{"ratios":[...],"narration":"..."}` 처리. **기존 텍스트 파서는 전부 존치** (구버전 Ollama·미지원 모델 폴백).
- 부수 관찰: 시험 프롬프트에서 `priority_target` 이 0 이 아닌 값(가장 약한 적)을 골랐다. 다만 프롬프트가 달라 primacy bias 해소의 증거로는 불충분 — 실제 인코더로 로그 확인 필요.

#### ② 대화 LLM: KV 캐시 프리픽스 복구

**정확한 기전 (첫 진단을 측정으로 정정함)**: 처음엔 "휘발성 상태가 system 에 있어 매 요청 프리픽스가 깨진다"고 봤으나, **`GetSystemPrompt()`(고정)가 system 안에서 이미 앞에 오므로 고정 부분 자체는 캐시되고 있었다.** 실제 손해는 **휘발성 블록 뒤에 오는 대화 히스토리 전체가 무효화**되는 것이다. 히스토리가 짧으면 차이가 없고(1차 측정에서 확인), 길수록 손해가 커진다.

**측정** (gemma4:e4b, 고정 ~2.8K 토큰 + 히스토리 16턴, 센서 데이터 변경 후 2턴째 `prompt_eval_duration`):
| 배치 | 2턴째 prefill |
|---|---|
| A 기존 (휘발성이 system 안) | 216 / 219 / 225 ms |
| B 신규 (휘발성이 마지막 user 턴) | 62 / 56 / 56 ms |

**약 3.7배 단축.** 히스토리가 길수록 격차가 커진다.

- [x] `BuildSystemContent` 를 `BuildStableContent`(페르소나·규칙) / `BuildVolatileContent`(요약·SENSOR DATA·반복방지)로 분리.
- [x] `Build()` — system=고정, 휘발성은 **가장 최근 user 턴** 앞에 부착. `userMessage` 가 없는 빌드(아이들 등)도 마지막 user 턴에 이어 붙이거나 새 user 턴을 만들어 **상황 정보가 사라지지 않게** 처리.
- [x] `BuildForKnowledgeQuery` 도 동일 분리. REFERENCE DATA 는 질의마다 달라지므로 휘발성 쪽. **`sysInUser` 분기에서 `queryContent` 를 `query` 로 되돌려 참고 자료가 사라지던 버그도 함께 수정.**
- 전투 쪽 `LLMScorer` 는 원래부터 올바른 구조였다(시스템=역할별 캐시, 전장=user 메시지). 같은 저장소 안에서 두 방식이 갈려 있던 것.
- [ ] **인게임 검증**: ① 전투 로그에서 Scorer/Judge 응답이 스키마대로 오는지, 폴백 경로(`Structured confidence parse failed`) 가 뜨지 않는지 ② `priority_target` 분포가 0 편중에서 벗어나는지 ③ 머신스피릿 다회 대화에서 응답 시작이 빨라지는지 ④ **SENSOR DATA 위치가 프롬프트 끝으로 옮겨졌으므로 답변 품질·환각 여부 관찰 필요**(내용은 동일하나 배치가 바뀜).

**보류**: 임베딩 모델 교체(`nomic-embed-text` → `embeddinggemma`, 재계산 비용) / 소형 모델 컨텍스트 4096 상향(VRAM 비용, 이득 불확실) / Judge CoT·양방향 평가(지연 2배, 현재 셔플이 합리적 타협).

---

### 27. 외부 코드 감사(2026-08-24) 대조 검증 + 팀 집계 데이터 소스 교정 (v3.124.0)

**배경**: 다른 PC 에서 작성된 `2026-08-24-companionai-logic-review.md`(v3.123.1/`ea83743` 대상, 대조군 DynastyRetinue·BodyGuard)를 실제 코드와 전수 대조. 감사 문서는 **버그 2건 + 부수 결함 3건**을 보고했다.

#### 대조 결과

| 지적 | 판정 | 근거 |
|---|:-:|---|
| §6.1 DamageRatio 단위 불일치 | ✅ 사실 | `_combatDamageTaken` 저장소 전체 0건, `_roundDamageDealt` 계산 미사용 |
| §6.2 혼합 제어 팀 집계 왜곡 | ✅ 사실 | `RegisterUnitSituation` 호출처 1곳(`TurnOrchestrator.cs:221`), `ShouldControl` 게이트 확인 |
| §6.3a 주석 `킬당 0.2` vs `0.25f` | ✅ 사실 | 307행 vs 310행 |
| §7-7 OllamaSetup localhost 7곳 | ✅ 사실 | 정확히 7곳 (저장소 전체로는 18곳) |
| §6.3b RecordKill 로그가 이전 라운드 값 | ❌ **오류** | 344행이 로그 직전에 `KillMomentum += 0.15f` 로 즉시 갱신. 감사가 한 줄 위를 놓침 |
| §6.3c / §7-6 클라우드로 스크린샷 전송 | ❌ **오류** | `VisionCapture.CaptureBase64()` 호출처는 1곳뿐이고 런타임(`MachineSpirit.cs:1087`)·UI(`MainUI.cs:1077-1088`) 이중으로 `Provider == Ollama` 에 잠겨 있다. **클라우드 전송 경로 없음** |
| §7.1 `Main.Log*` 9건 잔존 | ❌ **오류** | 9건 전부 주석/XML 문서. `code-metrics.sh` 의 실제 패턴 `Main\.Log\w*\(` 은 **0** 을 반환 — 스크립트는 정상, 감사 쪽 임시 grep 이 느슨했던 것 |

**수치 검증**: 142파일 / 81,822 LOC / `interface` 0 / `static class` 86 / 빈 `catch {}` 108 / 테스트 0 / SC.cs const 85 / TurnOrchestrator LLM static 11 — **전부 일치**. `ref float remainingAP 317` = 선언 108 + 호출처 209 로 확인. 싱글턴 12→9, const 총수 312→394 는 계수 방식 차이. 부록 C 행 번호 일부 밀림(`ShouldControl` 1726→1760).

#### 🆕 감사가 놓친 결함 — `_unitSituations` 가 죽은 유닛을 제거하지 않음

`Situation` 은 unitId 별로 풀링되고(`SituationAnalyzer.cs:28,71-78`) `HPPercent` 는 **저장된 스냅샷**이다(`Situation.cs:23` ← `SituationAnalyzer.cs:140`). 유닛이 죽으면 재분석이 멈추므로 사망 직전 HP 가 `Clear()`(전투 종료) 까지 남는다. 같은 파일 안에 사망 체크 비대칭이 있었다:

```
✅ DetermineSharedTarget / ComputeHeroicActPriority  → IsDead 체크 있음
❌ CalculateTeamHP / GetMostWoundedAlly / numberFactor → 없음
```

귀결: `GetMostWoundedAlly()` 가 시체를 반환 → 시체의 실제 HP 는 0 이라 `SupportPlan` 의 80% 폴백이 발동하지 않음 → `PlanAllyHeal`(사망 가드 없음) 실패 → `PlanMoveToHeal`(사망 가드 없음)로 **시체 쪽으로 이동**.

#### 수정 (v3.124.0)

- [x] `CombatAPI.CollectPlayerCombatants(buffer)` 신설 — 플레이어 진영 생존 전투원 전수. `GetEnemies` 와 **동일한 `IsInCombat` 필터**를 써서 아군 수와 적 수의 기준을 맞췄다. 사역마 제외, 자기 자신 포함, 재사용 버퍼.
- [x] `TeamBlackboard` 에 `_allyRoster` 도입하고 관심사를 명시 분리:
  - **(A) AI 간 계획 공유** — `SharedTarget` / 예약 / `CountAlliesTargeting` → `_unitSituations` **유지가 맞다**. AI 는 사람의 의도를 추측할 수 없다.
  - **(B) 팀 전체 관측** — `CalculateTeamHP` / `numberFactor` / `GetMostWoundedAlly` → `_allyRoster` + **현재 HP**(스냅샷 아님)로 전환. §6.2 와 죽은 유닛 문제가 **한 번에** 해소된다(`CollectPlayerCombatants` 가 `IsDead` 를 거르므로).
- [x] §6.1 — `DamageRatio` 를 라운드 단위로 통일. 대칭이 깨져 있던 `_combatDamageTaken` 을 신설해 `_combatDamageDealt` 와 짝을 맞추고 라운드 로그에 둘 다 노출(죽은 필드 방지).
- [x] §6.3a — 주석 `킬당 0.2` → `0.25`.
- [x] `HasActiveHealer()` **제거** — 호출처 0곳이면서 `_unitSituations` 를 "팀"으로 읽는 잘못된 전제를 담고 있어 다음 사용자를 오도한다.
- 조치 불필요: §6.3c(경로 없음), `code-metrics.sh`(이미 정상).

- [ ] **인게임 검증**: ① 파티 일부만 AI 로 켠 상태에서 `AvgHP` / `Numbers` 가 실제 파티 기준으로 나오는지(로그 `[TeamBlackboard] Team: AvgHP=...`, `Confidence=... Numbers=...`) ② 수동 조종 빈사 아군을 AI Support 가 힐 대상으로 잡는지 ③ 아군 사망 후 `AvgHP` 가 시체를 빼고 계산되는지 ④ 장기전(6라운드+)에서 `DmgRatio` 가 1 로 수렴하지 않는지(라운드 로그 `dealt=/taken=/DmgRatio=`)

**남은 감사 권고(미착수)**: 진단 내보내기+익명화(DR `DiagnosticReport.cs` 패턴) / SelfCheck(리플렉션 타깃 검증) / 적 **행동** 예측 후킹 / 빈 `catch {}` 108건 / `★ vX.Y` 마커 3,496 정체 / CI 부재.

#### 인게임 검증 1차 (v3.124.0, 2026-08-24 21:00~21:10) — 절반 확인, 절반은 더 깊은 원인 발견

세팅: AI 2명(아르젠타·카시아) + 나머지 수동, 적 22→9명, 2라운드.

**✅ §6.2 팀 집계 수정은 작동한다.** `numberFactor` 역산으로 확인:

| 시각 | 로그 `Numbers` | 적 수 | 역산 아군 수 | `_unitSituations.Count` |
|---|---:|---:|---:|---:|
| 21:00:55 | 0.14 | 21 | **≈ 6** | 2 |
| 21:08:42 | 0.17 | 12 | **≈ 4** | 2 |
| 21:09:50 | 0.22 | 9 | **≈ 4** | 2 |

수정 전이라면 `2/(9+0.1)×0.5 = 0.11` 이 나왔어야 한다. 실제 파티 인원을 세고 있고, 적이 죽으면서 `Numbers` 가 올라가는 것도 정상. `CollectPlayerCombatants error` 0건.

**❌ §6.1 DamageRatio 수정은 관측상 무의미했다 — 더 깊은 원인이 있었다.**

```
[TeamBlackboard] Round 2 started. Combat kills=1, dealt=79, taken=0, DmgRatio=0.99
                                                        ↑ 아군 HP 는 100%→79% 로 떨어졌는데 0
```

**`RecordDamageTaken()` 은 v3.5.00 이래 호출처가 0곳이었다.** 저장소 전체 검색으로 확정 —
`RecordDamageDealt`(ActionExecutor.cs:338)와 `RecordKill`(:457)만 배선돼 있었다.

즉 `_roundDamageTaken` 이 **항상 0** 이므로 공식이 무엇이든
`DamageRatio = dealt/(dealt+1)` 로 첫 공격 직후 ~0.99 에 고정된다.
감사가 예측한 "라운드가 갈수록 오르는 편향"이 아니라 **처음부터 상수인 죽은 입력**이었다.
신뢰도 가중치 10% 가 상수 `+0.099` 로 굳어 있었고, 이는 v3.5.00 이후 전 기간에 해당한다.

감사의 §6.1 진단(단위 불일치)은 사실이었지만 **작동 원인이 아니었다.** 코드만 읽고 값의 실측을
안 했기 때문이다. 내 v3.124.0 수정도 같은 이유로 관측 가능한 변화를 못 냈다.

##### v3.124.1 수정

- [x] `TurnEventHandler` 에 `IDamageHandler` 추가 — `Main.cs:115` 에서 이미 무조건 `EventBus.Subscribe` 되는 핸들러라 별도 수명주기가 필요 없다. (`GameEventCollector` 의 `IDamageHandler` 는 `MachineSpirit.IsActive` 게이트라 재사용 불가.)
- [x] `HandleDamageDealt(RuleDealDamage)` — **아군 피격을 먼저 판정**. 자해(`AbilityResourceWounds`)와 오사가 전과로 잡히는 것을 막는다. 그 다음 아군이 가한 피해를 집계.
- [x] `ActionExecutor` 의 추정치 기반 `RecordDamageDealt(EstimateDamage(...))` 제거 — 실행 **시점** 추정이라 빗나간 공격도 전과로 셌고, 실제 피해 집계와 이중 계상된다. 추정치는 디버그 로그로만 남김.

- [ ] **재검증**: 라운드 로그 `taken=` 이 0 이 아닌 값으로 오르는지, `DmgRatio` 가 0.99 고정에서 벗어나 진동하는지. 아군이 피해를 입은 라운드가 최소 2회 있어야 판정 가능.

#### 인게임 검증 2차 (v3.124.1, 2026-08-24 23:04~) — 3건 확정, 같은 유형 결함 1건 추가 발견

세팅: AI 2명(카시아·파스칼) + 수동 4명 = 6인 파티, 적 20→2.

**✅ v3.124.1 `taken` 배선 성공**
```
Round 2 started. Combat kills=1, dealt=2043, taken=316, DmgRatio=0.87
```
개별 값 정상(받은 피해 2·20·6·7·21·4·3·3·23·6…115). `DmgRatio` 가 0.99 포화에서 벗어남
(`2043/(2043+316+1)=0.866` 공식 일치). `HandleDamageDealt failed` 0건.
디컴파일로 `RuleDealDamage.Result => RollDamageRule.ResultValue` = **감소 적용 후 최종 피해** 확인
(`ResultWithoutReduction` 이 별도 존재하므로 과대 집계 아님).

**✅ §6.2 팀 집계 — 6인 파티로 재확정** (`numberFactor` 역산)

| 적 수 | `Numbers` | 역산 아군 | `_unitSituations.Count` |
|---:|---:|---:|---:|
| 20 | 0.15 | **6.0** | 2 |
| 17 | 0.18 | 6.2 | 2 |
| 11 | 0.27 | 6.0 | 2 |
| 5 | 0.49 | **5.0** | 2 |
| 3 | 0.81 | 5.0 | 2 |

수정 전이라면 시작 시 `2/20.1×0.5 = 0.05`.

**✅ 죽은 유닛 제외 — 관측됨.** 위 표에서 아군이 6 → 5 로 감소. `AllyHP=0.72` 가 그 뒤 안정적인 것도
시체 스냅샷이 평균에 안 섞인다는 뜻.

**⚠️ 미확정**: `DmgRatio` 진동(라운드 데이터 2개뿐 — 4라운드 이상 필요) / 수동 아군 힐(AI 조합에 힐 능력 없었음).

##### 🆕 `KillMomentum` 도 같은 유형의 죽은 입력이었다

```
Round 2 started. Combat kills=1, ...     ← 라운드 1 전체에서 킬 1개, 그런데 적은 20→2
```

`RecordKill()` 호출처가 `ActionExecutor.CheckForKills()` 하나뿐이고, 그건 **AI 가 직접 때린 대상의
스냅샷만** 검사한다. 따라서 (a) 수동 조종 아군이 잡은 적, (b) DoT·오버워치·지형 피해로 죽은 적이
전부 누락됐다. 부분 AI 파티에서 신뢰도 가중치 15% 가 구조적으로 과소 계상 —
`RecordDamageTaken` 과 **정확히 같은 구조의 결함**이다.

##### v3.124.2 수정

- [x] `TurnEventHandler` 에 `IUnitDeathHandler` 추가. 디컴파일 확인:
      `Kingmaker.PubSubSystem.IUnitDeathHandler : ISubscriber` → `HandleUnitDeath(AbstractUnitEntity)`.
      전역 구독이라 태그 없이 붙는다.
- [x] `IsCombatActive` 게이트 + `IsPlayerFaction` 제외(아군 사망은 킬이 아님).
- [x] `ActionExecutor.CheckForKills()` 의 `RecordKill` 호출 제거(이중 계상 방지). 로그는
      "AI 유닛의 전과"로서 의미가 있어 존치.

- [ ] **재검증**: 4라운드 이상 전투에서 ① `Combat kills=` 가 실제 처치 수와 맞는지 ② `Momentum=` 이
      1.00 에 조기 포화하지 않는지 ③ `DmgRatio` 가 라운드마다 진동하는지 ④ 힐 능력 보유자를
      Support 로 지정해 수동 조종 빈사 아군을 힐 대상으로 잡는지

### 28. 2026-12 DLC 게임 업데이트 호환 (v3.125.0) — ⚠️ 인게임 검증 대기

**제보**: GitHub 이슈 #2 (2026-12-10) — 새 DLC 이후 모드가 제어하는 캐릭터가 턴을 그냥 넘긴다.

**원인 (확정 — 바이너리 참조 대조)**: v3.124.2 DLL 이 새 `Code.dll` 에 없는 멤버 6개를 참조한다
(`PathfindingService.FindPathTB_Blocking` / `FindPathChargeTB_Blocking` / `FindAllReachableTiles_Blocking` / `FindAllReachableTiles_Delayed_Task`,
`PartOverwatch.IsStopped`, `BlueprintAbility.VeilThicknessPointsToAdd`). 계획 중 예외가 나면
`TurnOrchestrator.ProcessTurn` 의 바깥 catch 가 `EndTurn("Exception: …")` 을 돌려주므로 턴 넘김이 된다.

- [x] 턴제 경로탐색 9곳 → `TurnBasedPathfindingService` (서명·본문 동일, 돌진 경로 캐시만 시뮬레이션/미리보기로 분리됨)
- [x] `PartOverwatch` — 구역이 `AreaEffectEntity` 가 됨. `IsStopped` 조건 제거(`Contains` 가 살아 있는 구역만 true), 무음 `catch { }` 2곳에 로그
- [x] Veil — 증가량은 `AbilityData.GetVeilThicknessPointsToAdd(isPrediction: true)`(시전자 특성 반영, 난수 미소모), Major 판정은 `PsychicPowerLevel`. 특성으로 증가량이 음수가 된 Major 가 Blocked 를 우회하지 않게 함
- [x] `IsPsychicAbility` — `[Flags]` 를 등호로 비교해 복합 사이킥 능력 6개를 놓치던 것 수정 (`IsPsykerAbility`)
- [x] 궁극기 라운드 제한 — `IsDesperateMeasureUsedThisRound`. 이제 HeroicAct 사용은 이 제한을 걸지 않는다
- [x] **Insanity 자동 사용 차단** — DLC 신규 능력 21개. AP 0 · 자기 대상이라 `PreAttackBuff` 로 자동 분류되지만 아군 공격·전투 종료까지 가는 페널티가 있다. `IsAbilityAvailable` 한 곳에서 차단 (수집·replan·실행 공통)
- [x] 유탄발사기 벨트 재장전(`7767f019…`) 을 `Reload` 로 등록 — 미등록 상태에서는 아군 버프로 오분류. 무기 탄약을 채우지 않으므로 `situation.ReloadAbility` 슬롯에서는 제외
- [x] **GUID 재사용 3건 정리** — 게임이 삭제한 능력의 GUID 를 다른 능력에 다시 쓴다. `Reload_Plasma`(→ 증강 팔 공격 `Augment_Arm_04_Attack_Enemy_Ability`), `ExterminationMark`(→ 테스트 능력), `ExterminationMark_New`(→ `Grenade_Demoralizing_Ability`) 등록 제거
- [x] 비헤이비어 트리 캐시 — 제어 대상이 아닌 동안 게임이 트리를 다시 만들면(매혹·두뇌 교체) 캐시가 남아 네이티브 트리가 턴을 끝내던 것 수정 (`UpdateBehaviourTree_Postfix` 에서 무효화)
- [x] 정적 검증: 새 빌드의 미해결 게임 참조 0 / Harmony 대상 시그니처 동일 / 모드 GUID 301개를 `Bundles/cheatdata.json` 과 이름까지 대조 (`scripts/check-blueprint-guids.js`; `7767f019…` 의 CHANGED 표시는 정상 — 옛 덤프에서는 독침이었음)

- [ ] **인게임 검증**: ① 로드 시 Harmony 오류 없음 ② AI 동료가 이동·공격·버프를 실행하고 로그에 `Critical error` / `MissingMethodException` 0건 ③ 갭클로저·Overseer 사역마 돌진 1회 이상 ④ 사이커 턴의 `[Veil]` 로그 수치가 게임 툴팁과 일치 ⑤ Momentum 이 낮을 때 Insanity 를 AI 가 쓰지 않음 ⑥ 매혹 등에서 풀려난 동료가 다음 턴에 정상 행동

**후속 후보(미착수)**: 유탄발사기 본격 지원 — 벨트가 비었을 때 재장전 판단(`NeedsReloadAnyRanged` 는 `CurrentAmmo` 만 봄), 벨트 수류탄에 따라 바뀌는 사격 패턴(`AbilityAoEPatternFromGrenadeOnBelt`).

**후속 후보(기존 결함, 이번 업데이트와 무관)**: ① `FindAllReachableTiles_Delayed_Task` 는 다음 스텝에 완료되는데 메인 스레드에서 `Wait(100)` 하므로 마지막 로그 기준 7회 중 7회 타임아웃 — 매번 100ms 정지 후 폴백 ② 끼어들기 턴(`IInterruptTurnStartHandler`) 미구독 — 같은 라운드에 두 번 끼어들면 이전 턴 상태·캐시를 재사용 ③ 위치 의존 시전 제한(Blade Dance 계열: 적 인접 필요)은 이동 전 계획에서 제외됨 ④ `CanUseAbilityOn` 의 실패 사유가 LoS·면역도 `OutOfRange` 로 기록됨(로그 표시만)

**별건**: AbilityDatabase 의 GUID 13개는 현재 게임에도 이전 덤프에도 없는 죽은 항목 (RunAndGun·FinestHour·Overwatch·Medikit 계열 등). 동작 영향은 없으나 정리 대상.

### 29. AI 로직 검토 1차 수정 — 공격 선택·버프 중복·추가 턴 (v3.126.0) — ⚠️ 인게임 검증 대기

**근거**: [docs/reviews/2026-12-22-ai-logic-review.md](docs/reviews/2026-12-22-ai-logic-review.md) 1~4번. 전투 로그 1회(계획 30회) 기준 공격 불가 계획 15/30, 중복 버프 계획 8/30.

- [x] **이동 후 공격을 목적지 기준으로 판정** — `AttackReachability.Check` 하나로 사거리·시야·위협·높이·아군 안전을 검사하고, 공격 선택 / Hittable 재계산 / 0-AP 공격 / 콤보 선행 공격이 모두 이것을 쓴다. `AttackPhaseContext.HasPendingMove`(bool) → `PlannedPosition`(위치)
- [x] 이동 단계 뒤 공격의 목적지가 항상 null 이던 것 수정 (4개 역할; `Move` 는 `Target` 이 아니라 `MoveDestination` 을 채운다)
- [x] 계획 후 검증이 모든 공격을 첫 이동 목적지로 검사하던 것 → 행동 순서대로 그 시점의 위치로 검사 (돌진 착지 포함)
- [x] **AP 에 맞는 공격 선택** — 최고점 공격이 비싸면 다음 후보를 고른다
- [x] **Support 공격** — 전용 폴백(최저가 순, 광역기 제외) 제거, 다른 역할과 같은 선택기 사용(근접만 제외). 광역기는 아군 안전 검사를 통과해야 한다
- [x] **Support 공격 AP 보존** — 버프·디버프 단계 동안 공격 1회분을 떼어 두고, 끝내 공격하지 못하면 아군 버프에 돌려쓴다
- [x] **재사용 대기 버프 중복 배정 차단** — `CombatAPI.PutsOnCooldown` 이 게임 규칙(자체 대기 + 공유 그룹 대기)으로 판정. 대기 없는 버프는 계속 여러 명에게 쓴다. Support/Overseer 의 버프 루프는 `PlanAllyBuffs` 로 통합
- [x] **추가 턴** — `IInterruptTurnStartHandler` / `IInterruptTurnEndHandler` 구독. 자기 턴 도중의 추가 턴이면 원래 상태를 보관했다가 복원. 누구의 추가 턴이든 끝나면 중단됐던 턴은 계획을 새로 세운다
- [x] Gemini 검토 2회(`Rmngivz0`, `Amrm4c1j`) 지적을 코드로 확인해 반영 — 돌진 착지 칸, 위협 외 능력 제한, 턴 종료 예약 AP, 주력 공격 중복, 유닛 광역의 이동 전 판정, DPS 선제 후퇴 뒤 재계산

- [ ] **인게임 검증**: ① `Extra turn started` / `Extra turn ended` 로그가 짝을 이루고 행동 번호가 추가 턴마다 처음부터 시작 ② 같은 버프를 두 번째 대상에게 쓰다 `IsOnCooldown` 으로 실패하는 일이 없음 ③ 지원 역할이 버프 뒤에도 공격함, 카시아가 주력 광역기를 쓰고 아군을 맞히지 않음 ④ 이동 뒤 공격이 실행됨 (`PostMoveAttack` / `from planned position`) ⑤ 공격 불가 계획 비율이 15/30 보다 줄어듦

**알아 둘 변화**: 지원 역할의 공격 선택 기준이 "가장 싼 것"에서 "점수가 가장 높은 것"으로 바뀌었다.

**남은 문제(기존 동작, 이번 범위 밖)**: Support 는 Phase 6 에서 근접 공격을 쓰지 않는다 — 근접 무기만 든 지원 역할은 이동 후 공격에서만 때린다. 이때 공격 실패 진단이 근접 공격까지 넣고 다시 검사해 불필요한 이동을 강제할 수 있다(Gemini `Rmngivz0` 2번, 보류 — 근접 지원 역할의 공격 방식과 함께 바꿔야 함). 자기 추가 턴은 전투 리포트에서 원래 턴과 합쳐져 기록된다. 검토 문서 5~8번(엄폐 방향, 멈춤, 점수·규칙, 설정)은 미착수.

### 30. AI 로직 검토 2차 수정 — 엄폐 방향·멈춤·점수·설정 (v3.127.0) — 일부 인게임 확인

**근거**: [docs/reviews/2026-12-22-ai-logic-review.md](docs/reviews/2026-12-22-ai-logic-review.md) 5~8번. 수정 전 기준 수치(전투 로그 1회): 한 번에 멈춘 최대 시간 3.5초(11회 합 약 11초), 프레임 분산 평가 합 약 21초(22회), 경로탐색 시간 초과 14/14, 로그의 24%가 자리 평가 중 반복된 아군 안전 차단.

- [x] **엄폐 방향** — 엄폐는 총알이 도착하는 칸 기준이라 양쪽이 다르다. 공격 효율·공격 가능 수는 나→적(`GetBestShootingNode`), 노출·내 엄폐는 적→나로 따로 계산
- [x] **멈춤** — 원거리 위치 탐색을 `MovementAPI.RangedPositionSearch` 로 옮겨 칸 평가뿐 아니라 후처리(명중률·마무리·광역)까지 프레임별 시간 예산으로 나눈다. 계획이 먼저 필요해지면 남은 만큼만 이어서 계산한다. 광역 패턴은 조준점마다 한 번만 구하고, 닿지 않는 조준점은 건너뛴다. 피해 예측은 적마다 한 번
- [x] 전략 평가와 이동 플래너가 "예상 MP 없음"과 "현재 MP"를 다른 탐색으로 취급해 두 번 계산하던 것 → 같은 캐시 키
- [x] 절대 끝나지 않던 경로탐색 대기(`task.Wait(100)`, 매번 0.1초 정지) 제거 — 늘 쓰이던 폴백을 바로 계산
- [x] **명중률** — 엄폐가 대신 맞는 확률(`ResultCoverHitChanceRule`)을 반영. 산탄도 엄폐 판정은 받는다. `GetHitChance` 는 `GetHitChanceFromPosition` 으로 통합
- [x] **거리 단위** — 후퇴 판단·무기 교체·버프 점수의 미터↔타일 혼용 수정, 이동력을 1.35 로 한 번 더 나누던 3곳 수정(MP 1 = 1칸)
- [x] **적만 맞는 광역기** — `CombatAPI.HitsOnlyEnemies` 로 아군 안전 검사에서 제외. 게임이 대상 구분을 실제로 적용하는 전달 방식일 때만이다(`BlueprintCache.AppliesAoETargetFilter`). 산탄·연사, 투사체가 퍼지는 패턴(`SpreadWithProjectile` 은 대상 구분을 보지 않음), 구역을 남기는 능력은 계속 검사한다
- [x] **역할** — `RoleDetector.GetEffectiveRole` 하나로 통일(수동 설정 우선). 조회는 `ModSettings.PeekSettings` 로 해 설정 파일에 새 항목을 만들지 않는다
- [x] 턴 순서 가산점에도 공격 효과 배율 적용, 지원 역할의 치료 기준 80% 고정값 → 사용자 설정
- [x] 효과가 없던 설정 7개 제거 — `UseBuffsBeforeAttack`, `AllowRetreat`, `SeekCover`, `ConserveAmmo`, `ShowAIThoughts`, `MaxEnemiesToAnalyze`, `MaxTilesPerEnemy`. 옛 설정 파일의 남은 키는 무시된다
- [x] v3.126.0 커밋 뒤 검토(`Rmxmldfn`) 2건 — 돌진·후퇴 뒤 공격 가능 수 재계산을 한 함수로(`RecalculateHittableAfterPlannedMove`), 구역 효과로 막힌 능력을 이동 목적지 기준으로 판정
- [x] 자리 탐색 도중 추가 턴이 끼어들면 끝난 뒤 이전 전황으로 계획을 세우던 것 → 단계와 관계없이 분석부터 다시(`Rnlvi6qr`)
- [x] Gemini 전체 검토(`Anmudorb`) 5건을 코드·디컴파일로 확인해 반영
  - 전술 이동이 "현재 MP"가 아니라 "MP 회복 예상량"만으로 갈 곳을 찾던 것 → 현재 MP. (이 이동은 회복 버프보다 먼저 실행되므로 합산하면 갈 수 없는 자리를 고른다. 버프 뒤 이동은 Phase 8 이 따로 계획)
  - 재장전·버프·치유·지점 광역 뒤에도 이전 자리 탐색 결과를 다시 쓰던 것 → `ClearPositionResults` / 전체 비우기. 전투가 끝날 때도 비운다
  - 팀 전술 점수가 "보이는 적 수"로 매겨지던 것 → 실제 공격 가능 수를 구한 뒤 매긴다. 제자리 평가(`EvaluateCurrentPosition`)도 같은 기준
  - 광역 조준점 거리 필터를 실제로 시전자에서 뻗는 패턴에만 적용
- [x] 세워 둔 계획을 그대로 이어 갈 때는 자리 탐색을 다시 하지 않는다 (행동할 때마다 결과를 버리고 새로 계산하던 낭비)

- [ ] **인게임 검증**: ① `[Perf] RangedPositionSearch` 의 longestStep 이 예산(12ms) 근처이고 턴 시작 때 멈춤이 줄었는지 ② `Precompute timeout` 없음 ③ 원거리 유닛이 엄폐한 적만 보이는 자리보다 열린 적이 보이는 자리를 고르는지, 아군 옆 산탄 사고가 없는지 ④ 후퇴 빈도와 거리가 자연스러운지(타일 기준으로 바뀌어 예전보다 자주 물러설 수 있음) ⑤ 적만 맞는 광역기를 아군 근처에서도 쓰고 아군이 다치지 않는지 ⑥ 수동 역할 유닛이 그 역할로 대우받는지 ⑦ 설정 화면이 정상이고 기존 설정이 유지되는지

**관찰 항목**: 산탄 무기의 최소 안전 거리는 0 이다 — 적에게 지나치게 붙는지 로그로 확인한 뒤 판단.

**인게임 결과 (2026-12-22 v3.127.0 전투 1회, 수정 전 로그와 같은 집계)**

| 항목 | 수정 전 | v3.127.0 |
|---|---|---|
| 공격할 적과 AP 가 있는데 공격이 없는 계획 | 9/30 | 0/66 |
| 한 번에 멈춘 최대 시간 | 3.5초 | 30ms |
| 로그 중 아군 안전 차단 비율 | 24% | 1% 미만 |
| 추가 턴 | 행동 번호가 원래 턴과 섞임 | 매번 새 상태, 끝난 뒤 재계획 |

①·②와 §29 ①은 확인됨. 턴 시작을 기다리는 시간은 여전히 길었고(카시아 7~8초) §31 에서 고쳤다. 나머지 항목은 계속 관찰.

### 31. v3.127.0 테스트 로그에서 찾은 문제 (v3.128.0) — 일부 인게임 확인

- [x] **근접 공격이 원거리로 분류됨** — 게임은 근접 단타도 `SingleShot` 으로 표시한다. 근접 선호 동료가 공격 11개 중 10개를 잃었다. `GetWeaponAttackType` 은 `IsMelee` 를 먼저 보고, 우선순위는 예전처럼 발사 방식으로 고른다
- [x] **원거리 전용인데 지팡이 타격** — Hittable 폴백이 근접 공격을 되살리던 것 차단
- [x] **무기 없는 공격 조회** — 디버프를 주 공격으로 고르고, 아군도 맞을 수 있는 광역 공격(카시아 "눈꺼풀 없는 응시")은 찾지 못했다. `IsDirectOffense` 로 통일
- [x] **자리 탐색의 광역 후보** — 전략가 구역·버프까지 "적을 여럿 맞히는 공격"으로 계산(1.5초). 분석기가 공격으로 분류한 것만 센다
- [x] **턴 시작 대기** — 게임은 AI 를 약 3프레임에 한 번 부른다. 화면 프레임마다 이어서 계산한다(`TurnOrchestrator.OnFrame`)
- [x] **전투 중 저장 불러오기** — 이때는 `ITurnBasedModeResumeHandler` 만 온다. 전투 시작과 같은 준비를 한다
- [x] **한 번 쓸 공격을 여러 번 계획** — 재사용 대기와 보너스 사용 횟수(`UnitPartBonusAbility`)를 세어 제외(`ExcludeSpentAttacks`, 4개 역할 — 킬 시퀀스·마무리·무료 공격 단계 포함)
- [x] **선 자리로 이동** — 지금 칸이 최적이면 "이동 후 공격" 후보에서 뺀다
- [x] **대상을 달아나게 하는 디버프** — 뒤이어 공격할 때는 먼저 쓰지 않는다(`BlueprintCache.DisplacesTarget`)
- [x] **이동 전용 추가 턴** — AP 0·MP 만 있는 추가 턴에서 움직일 수 있게 하고, 움직여 얻을 것이 있는 아군에게만 준다
- [x] **오사 경고** — 피해가 0 인 명중은 경고하지 않는다
- [x] **순간이동 베기의 피해 예측 0** — 실제로 쓰는 무기 공격으로 예측
- [x] Gemini 검토 2회(`R3sqx5sp`, `A3uhm0y4`) 지적을 게임 코드로 확인해 반영 — 다른 능력의 보너스까지 깎던 계산, 현재 칸만 아군 안전을 검사하지 않던 비대칭(산탄), 다른 유닛 턴에도 이어지던 자리 계산, 무료 공격 단계의 중복. 기각: 전투 중 다시 불러오면 정리가 안 된다는 지적(게임이 `StopAllModes` 로 종료 이벤트를 먼저 보낸다), 지팡이 원거리 기술이 근접으로 분류된다는 지적(`IsMelee` 는 전달 방식을 먼저 본다)

- [ ] **인게임 검증**: ① 카시아가 공격하는지 ② 근접 동료가 여러 공격을 섞어 쓰는지 ③ 턴 시작 대기가 줄었는지, 화면이 끊기지 않는지 ④ 전투 중 저장을 불러온 뒤 `Combat resumed from a save` 가 뜨고 정상 진행 ⑤ "이동, 이동, 이동!" 을 받은 아군이 실제로 움직이는지
  - 2026-12-22 14:00 로그: ①(응시 5회)·②·④(재개 로그 2회) 확인, ③ 분석 최대 128ms·자리 계산 한 단계 최대 38ms, ⑤ 는 나온 적 없음

**원인 미확인**: 이디라의 아크 소총 연쇄 뒤 아벨라드가 기절했다(04:28:21, 피해는 절연으로 0). 충격(Jolt) 특성은 능력치만 낮추고 기절을 걸지 않는다. 다시 일어나면 어떤 버프인지부터 확인할 것.

**관찰 항목**: 아벨라드 추가 턴에서 "확고한 우세" 뒤 "대담한 돌파"를 못 씀(시전자 제한), 파스칼이 AP 2~3 을 남기고 턴 종료.

### 32. 능력 분류 재정립 + 전용 로직 재작성 (v3.129.0) — ⚠️ 인게임 검증 대기

**근거**: [docs/reviews/2026-12-22-ability-classification-review.md](docs/reviews/2026-12-22-ability-classification-review.md)

- [x] **사실 추출기** — `AbilityFactExtractor` 가 블루프린트의 컴포넌트·액션 트리·부여 버프를 끝까지 읽어 `AbilityFact` 로 기록하고, `AbilityTimingResolver` 가 거기서 분류를 정한다. 게임 밖에서 추정 획득 능력 620개로 돌려 오류 0, 이전과 달라진 115개는 목록으로 확인
- [x] **예외 표** — 사실로 알 수 없는 사용 요령만 남기고, 없는 GUID·틀린 분류를 지웠다
- [x] **쓰지 않을 능력** — 손해가 분명하고 이득이 불확실한 능력(각인된 영혼, 열의 `305858b9`, 어둠의 계약 등)과 약물·증강 과부하는 `ManualOnly`. HP 조건·장막 조건과 함께 `CombatAPI.IsAllowedForAI` 한 곳에서 막아 재조회 경로도 우회하지 못한다
- [x] **오버시어·사역마** — 명령 표(`FamiliarAbilities`)와 종류별 계획기(`FamiliarMastiffPlanner`, `FamiliarEaglePlanner`, `FamiliarRelayPlanner`)로 다시 썼다. 네 역할이 `ExecuteFamiliarPhase` 하나를 쓴다. 중계 가능 여부와 받는 유닛은 게임 규칙에 묻는다(`FamiliarRelay`)
- [x] **블레이드댄서** — 도약은 착지점에서 실제로 맞는 적으로 고르고, 칼날 춤은 이동할 자리 기준으로 적·아군을 세며, 곡예의 극치는 시작 칸으로 빠지는 이득도 본다
- [x] **열성자** — 끌어당기기·울림 피해를 아군 안전에 반영. 집중 투척은 열성의 투척이 계획에 있을 때만 바로 앞에 넣는다(`InsertAttackBoosts`)
- [x] **황제의 빛** — 자기 대상이라 자신이 다쳤을 때만 쓰이던 것 → 황제의 말씀을 받은 아군이 다쳤을 때도 쓴다
- [x] **무기에 따라 달라지는 값의 캐시** — 능력 GUID 만으로 기억해 다른 무기의 근접·연사·산탄 여부가 섞이던 것 수정. `GetAbilityRange` 가 지점 광역기의 폭발 반경을 사거리로 돌려주던 것 수정
- [x] **독립 검토 반영** — 필사적 수단이 일반 상황에서도 선택되게 함, 대담한 돌파의 분류 복구, 울림 피해의 실행 직전 검사, 헛일이 된 사역마 명령의 재확인(`FamiliarCommandCheck`), 과충전 할인을 남은 중첩만큼만 계산, 같은 명령·같은 재사용 대기 중복 차단, 한 계획에 궁극기 두 개가 들어가던 것 수정, 0 AP 새 능력을 쓴 계획은 정체로 세지 않음(`TurnState.IsStuckAtPlanStart`)

- [ ] **인게임 검증**: ① 사역마 종류마다 명령이 실제로 나가는지(`Familiar:` 로그) ② 까마귀·서보스컬 중계가 여러 명에게 걸리는지 ③ 과충전 뒤 한 번 다시 계획하고 멈추지 않는지 ④ 같은 명령을 되풀이하지 않는지 ⑤ 쓰러진 사역마를 되살리는지 ⑥ 도약·칼날 춤이 적이 많은 자리에서 나가는지, 아군이 다치지 않는지 ⑦ 직접 쓰던 소모품·증강을 AI 가 쓰지 않는지 ⑧ `Replan needed: ... familiar` 로그가 한 턴에 되풀이되지 않는지 ⑨ 모멘텀이 낮을 때 필사적 수단을 너무 자주 쓰지 않는지

### 33. 독수리 일격의 시작점·끝점·방향 재작성 (v3.129.1) — 인게임에서 1회 확인

예전 탐색(`PointTargetingHelper.FindBestAerialRushPath`)이 게임 규칙과 달랐던 점:

- [x] **방향** — '독수리가 지금 있는 칸 → 적' 직선만 봤다. 게임에서는 시작 칸까지 피해 없이 자유롭게 날아간 뒤 돌진하므로 방향은 독수리 위치와 상관없다
- [x] **시작점** — 보통 판의 사거리는 독수리 자리에서 재는데 주인에게서 최대 60칸까지 찾았다. 멀면 명령이 거부된다. 독수리 바로 옆의 적은 아예 건너뛰었다
- [x] **끝점** — 적 뒤 정해진 거리 여섯 곳만 보고, 게임에 없는 시야·높이·직선 연결 조건으로 버렸다. 거리도 게임의 칸 거리가 아닌 직선거리로 쟀다
- [x] **지나는 칸** — 자로 그은 직선으로 세었다. 게임의 돌진은 남은 거리가 짧은 칸부터 펴서 정해진다(`OpenCharge`)
- [x] **주인 이동** — 주인에게 필요한 것은 거리가 아니라 시작점이 보이는 시야다(`TryMoveForRush`)
- [x] 재확인을 `FamiliarCommandCheck` 로 모으고 게임의 돌진 계산으로 판정. `PointTargetingHelper.cs`(1,201줄) 삭제, `EagleRush.cs`·`OpenCharge.cs` 로 대체
- [x] 실명 일격도 독수리가 날아갈 수 있는 칸인지, 이동한 뒤의 주인 자리에서 보이는지 확인. 위험한 아군을 엄호하는 동안에는 보호를 먼저 하는 역할이 공격으로 엄호를 깨지 않는다
- [x] 게임 밖 확인 — 경로 1,148개가 게임 길찾기를 따로 옮긴 코드와 모두 일치. 장애물 없는 무작위 배치 240판에서 맞히는 적이 평균 1.1명 → 2.4명
- [x] 독립 검토(Gemini) — §35 에서 반영

- [ ] **인게임 검증**: ① 독수리가 `Rush through N enemies` 뒤 실제로 N명을 맞히는지 ② `Replan needed` 와 `aborted: start cell/landing cell` 이 되풀이되지 않는지 ③ 독수리 턴에 화면이 끊기지 않는지
  - 2026-12-22 14:03:54: 계획 3명 → 게임이 3명에게 효과 적용(1명 처치), 되풀이 없음. 표본이 1회뿐이라 더 지켜볼 것
  - 2026-12-22 저녁(v3.129.3): 계획 2명 → 2명 명중. 되풀이 없음

### 34. v3.129.1 테스트 로그에서 찾은 문제 (v3.129.2) — ⚠️ 인게임 검증 대기

- [x] **때릴 수 있는 적을 면역으로 판정** — 피해 감소 값을 게임의 피해 계산 밖에서 구해 게임이 예외를 남기고(한 판에 1,182회) 0 을 돌려줬고, 0 을 "피해 전부 무효"로 읽었다. 보스가 528회 공격·도발 대상에서 빠졌다. 그 버프(예속의 끈)는 `100 − 25 × 중첩` 이라 4중첩일 때만 진짜 면역이다. 값이 변하는 효과는 게임의 피해 계산 결과에서 읽는다(`CombatAPI.DamageImmunity.cs`)
- [x] 같은 곳의 다른 오류 — 무효화 확률을 거꾸로 읽어 진짜 무적을 놓침 / 그 적이 "주는" 피해를 줄이는 효과까지 면역으로 셈 / 첫 공격·방향 조건 무시. 맞으면 벗겨지는 보호막(홀로필드 등)은 때릴 수 있는 것으로 본다
- [x] **부채꼴·직선 공격의 겨냥 대상** — 적 A 방향으로 안전을 계산하고 명령은 맞는 유닛 목록의 첫 적 B 에게 내렸다. 실행 직전 검사에서 3회 막히고 턴이 끝났다. `AoEScore.PrimaryTarget` 을 쓴다
- [x] **묶인 유닛의 이동 계획** — 게임은 묶인 유닛에게도 이동력을 남겨 둔다. 무모한 돌진으로 AP 를 쓰고 이동을 계획해 6회 실패했다. `Situation.MovementBlocked` 이면 이동력 0, 이동력만 되찾는 능력은 후보에서 뺀다(4개 역할)
- [x] **표적 뒤 아군 피격** — 단발탄은 표적을 뚫거나 빗나가면 사거리 끝까지 날아간다. 무늬가 없는 공격이라 아군 검사를 통과했다(`ShotLine`). 현상금 청구처럼 무기 공격을 대신 실행하는 능력은 실제로 나가는 공격으로도 검사한다. 허용 수는 기존 설정 `MaxPlayerAlliesHit`(기본 0)을 따른다
- [x] 시험 빌드, 게임 밖 능력 분류 620개 오류 0
- [x] 독립 검토(Gemini) — 배포 뒤에 받아 §35 에서 반영

- [ ] **인게임 검증**: ① 게임 로그에 피해 값 계산 예외가 사라졌는지 ② 예속의 끈이 붙은 적을 4중첩 전에는 공격하는지 ③ 묶인 유닛이 제자리 공격을 하는지, `Move setup failed` 가 줄었는지 ④ `FriendlyFire DETECTED` 가 사라졌는지 ⑤ `Shot line unsafe` 때문에 원거리 동료가 공격을 못 하고 턴을 넘기는 일이 없는지 — 잦으면 막는 대신 점수로 낮추는 방식으로 바꿀 것
  - 2026-12-22 저녁(v3.129.3, 전투 2회): ① 1,182회 → 7회, 모드 호출에서 난 것 없음 ④ 0회 ⑤ 1회뿐, 노는 동료 없음. ②③ 은 해당 상황이 나오지 않음

### 35. v3.129.2 와 독수리 일격의 독립 검토 반영 (v3.129.3) — ⚠️ 인게임 검증 대기

Gemini 지적 28건을 게임 디컴파일·블루프린트와 대조해 확인된 것만 고쳤다.

- [x] **묶인 유닛의 런 앤 건 차단 (v3.129.2 회귀)** — 이동력만 되찾는 능력으로 봤지만 추가 공격도 준다. `SelfAP` 또는 `SelfBonusUse` 가 있으면 남긴다
- [x] **양손 공격이 적힌 능력(돌격, 칼날 가르기 등)** — 첫 번째 손만 봐서, 주 손에 총을 들면 돌격을 사격으로 보고 사선을 검사했다. 게임처럼 근접 무기를 든 손을 우선한다
- [x] **사선 후보 거름** — 가까운 표적을 비스듬히 쏘면 멀리 있는 아군이 빠졌다. 허용 폭을 거리에 비례해 넓히고, 사거리 밖은 뺀다
- [x] **면역 판정** — 확률 무효화와 벗겨지는 보호막이 겹친 경우, 가산 감소와 가산 보너스가 겹친 경우, 맨손인 유닛, 조건 필드를 못 찾은 경우
- [x] **독수리: 주인이 시작 칸·끝 칸에 서서 제 돌진을 막던 것** — 이동할 자리에서 두 칸을 뺀다
- [x] **독수리: 얇은 벽·난간으로 끊긴 칸** — 이웃 칸의 연결까지 보고 후보를 만든다. 지형으로 끊긴 구역의 시작 칸은 처음부터 뺀다
- [x] **독수리: 주인 이동 탐색의 상한** — 보이지 않는 시작점 10개에서 포기하던 것을 시야 검사 횟수로 바꿨다
- [x] 실행 직전에 시작 칸까지 날아갈 길이 있는지도 확인

**맞지만 남긴 것**
- [x] (§39 에서 처리) `IsTargetImmuneToDamage` 는 주 무기의 피해 종류만 본다. 다른 손 무기나 사이킥으로 때릴 수 있는 적도 제외된다. 공격마다 판정하도록 바꿔야 하며 호출부가 40곳 가까이 된다
- (§39 에서 처리) 독수리가 장애물을 돌아 돌진하는 경로와, 활공 때 적에게서 4칸 넘게 떨어진 시작 칸은 찾지 않는다. 놓칠 수는 있어도 잘못된 명령은 내지 않는다

**기각** — 단발 사선이 표적 앞 칸을 포함한다(게임은 표적 칸부터 센다), 단발탄이 적만 맞힌다(게임은 대상을 가리지 않는다), 대기 중인 돌진을 이동 전에 검사한다(바로 다음 행동만 검사한다), 한 능력에 근접·원거리 공격이 함께 실행된다(해당 능력 없음) 등

- [ ] **인게임 검증**: ① 묶인 병사가 런 앤 건 뒤 한 번 더 쏘는지 ② 권총과 검을 든 동료가 돌격하는지 ③ `Move to order an eagle rush` 뒤 실제로 돌진하는지 ④ 분석 시간이 늘지 않았는지
  - 2026-12-22 저녁(전투 2회): ② 돌격 정상 ④ 152회 중앙값 7ms, 최대 83ms. ①③ 은 해당 상황이 나오지 않음

### 36. v3.129.3 테스트 로그에서 찾은 문제 (v3.129.4) — ⚠️ 인게임 검증 대기

- [x] **무료 궁극기를 받고도 턴을 버림** — AP 8·MP 31 로 아무것도 하지 않고 끝냈다. 원인 셋:
  - 잠재력 초월은 궁극기 외의 공격을 모두 막는데, 점수 계산은 "쓸 수 있는 공격이 없으면 영웅적 행위도 불가"로 봤다
  - 필사의 수단은 한 라운드에 한 번뿐인데 무료 궁극기면 이 제한도 풀린다고 봤다. 게임의 최종 판정(`IsAvailable`)을 따른다
  - 닿는 적이 없으면 바로 턴을 끝냈다. 닿는 자리로 먼저 이동하고(`UltimateTargeting.PlanApproach`), 그럴 자리도 없으면 평소대로 계획한다. 무료 궁극기 반지를 낀 동료가 궁극기를 못 쓰는 턴마다 멈추는 문제도 함께 없어진다
- [x] 궁극기 대상 — 우선 대상 하나만 보고 포기하던 것을, 닿고 아군이 안전한 다른 적까지 찾는다
- [x] **계획 중 약 2초 멈춤** — 사거리 제한이 없는 이동 능력(`따르기!`)까지 "걸어가서 뛰기" 자리를 적마다 찾았다. 이미 닿는 거리면 찾지 않는다
- [x] **AP 를 버프에 다 써서 공격을 못 함** — 사역마 명령을 한 번 할인하고 사라지는 효과가 다섯 가지인데 과충전만 셌다(`SingleUseDiscountBuffs`)
- [x] **MP 를 비우는 공격 뒤에 이동을 계획해 실패** — 후퇴·전술 이동·복구 이동 앞에서 확인하고, 마지막 검증에서도 뺀다(`LeavesNoMP`, 4개 역할)
- [x] **전략가 구역끼리 겹쳐 거부됨** — 중심 거리 대신 실제 칸으로 보고, 같은 계획에서 먼저 놓을 구역도 포함한다(`FindZonePosition`)
- [x] 킬 시퀀스·DoT 강화를 계획하고도 "공격 실패"로 보고 돌진을 찾던 것(DPS)

- [x] 독립 검토(Gemini) 4건 — v3.130.0 에 반영:
  - 상황 한정 피해 감소(첫 공격만, 특정 방향만)를 항상 걸린 감소로 세어 면역으로 오판하던 것
  - 한 번뿐인 사역마 명령 할인을 앞 명령이 먼저 쓰는 순서까지 AP 계산에 반영
  - 전략가 구역 탐색 반경이 한 칸 모자라던 것 ("반경 0" 이라는 지적 자체는 틀림: 로그에서 r=2.0)
  - 무료 궁극기 대상 후보에서 무적인 적 제외
- [ ] **인게임 검증**: ① 무료 궁극기를 받은 동료가 `Ultimate: moving into reach` 뒤 궁극기를 쓰는지 ② `No free ultimate usable` 뒤에 평소 행동을 하는지, 같은 턴에 되풀이하지 않는지 ③ 약 2초 멈춤이 사라졌는지 ④ 사역마 주인이 버프 뒤에도 공격하는지 ⑤ `Move setup failed` 와 `StrategistZonesCantOverlap` 이 사라졌는지

### 37. 전투 목표물: 구조물 파괴와 장치 조작 (v3.130.0) — ⚠️ 인게임 검증 대기

적을 쓰러뜨리는 것만으로 끝나지 않는 전투(부활, 무적, 무한 증원, 패배 시계)를 AI 가 처리하게 했다. 네 역할이 모두 부르는 공통 초기 단계(`ExecuteCommonEarlyPhases` Phase 1.4)에 있다.

- [x] **목록** `Data/CombatObjectives.cs` — 물체에 연결된 동작 묶음(ActionsHolder) GUID 44개. 원본에서 효과를 끝까지 따라가 확인한 것만 넣었다. 부수면 적이 나오거나 터지는 물체, 이야기 선택은 넣지 않았다
- [x] **탐색** `ObjectiveScanner` — 라운드마다 한 번. 이미 끝난 일(에튀드, 플래그 상태)은 거른다. 목록에 없어도 하는 일이 "살아 있는 적의 무적 해제"뿐이면 목표로 삼고, 나머지는 로그에만 남긴다
- [x] **구조물** — AP 당 피해가 큰 무기 공격. 함께 부숴야 하는 것은 체력이 많은 쪽부터 깎고, 나머지를 팀이 한 라운드에 부술 수 없으면 마지막 타격을 미룬다. 아군이 맞는 자리와 폭발 범위는 피한다
- [x] **장치** — 성공률이 15%p 이상 높은 동료가 닿을 수 있으면 양보한다. 소모품은 쓰지 않는다
- [x] **순서** — 부활·패배·무적은 적보다 먼저이고 여러 턴에 걸쳐 다가간다. 증원·지속 피해는 이번 턴에 닿을 때만 하고, 끝낼 수 있는 적이 있으면 그쪽이 먼저다. 적이 하나도 없으면 다가간다
- [x] 독립 검토(Gemini) 4건 중 3건 반영, 1건 기각(꺼진 잠금은 게임도 통과로 친다)

게임 규칙에서 주의할 점:
- 선택지가 있는 장치를 선택지 없이 조작하면 게임이 딸린 잠금을 모두 정산해 **소모품이 빠진다**. "도구 없음" 선택지를 넘겨야 한다. 소모 여부는 `RequiredItem` 이 아니라 `RequiredItemsCount` 로 가린다
- 논리(Logic) 판정 장치는 도구 없이 한 번만 시도할 수 있다
- 명령에 `IsSynchronized` 를 붙이면 버퍼에 들어가 늦게 시작된다. AI 는 붙이지 않는다
- 구조물의 `Position` 은 높이가 빠져 있다. `GetDamagePrediction` 은 한 발 기준이다

한계:
- (§39 에서 처리) 멜타 폭탄 같은 소모품이 꼭 필요한 장치는 플레이어가 직접 해야 한다
- 목록에 없는 전투는 로그의 `scripted objects are not known objectives` 를 보고 추가한다

- [ ] **인게임 검증**: ① 애프터라이트 보스전에서 `[Objective] Found SalisPrime` 과 렌즈 공격, 두 렌즈가 비슷한 때 부서지는지 ② 평범한 전투에서 엄폐물을 공격하지 않는지 ③ 장치가 있는 전투에서 `[Executor] Interact` 뒤 AP 가 줄고 턴이 이어지는지, 소모품이 줄지 않는지 ④ 라운드가 바뀔 때 멈칫하지 않는지
  - 2026-12-23 (전투 4회): ① 렌즈 두 개 정상 파괴(18:06:59, 18:07:00). ③ 등불 세 개를 같은 라운드에 켜서 승리(18:15:15~18:15:41 켬, 18:15:57 승리). 첫 시도(18:12)는 둘만 켜서 도로 꺼졌다 → §38

### 38. v3.130.0 테스트에서 찾은 문제 (v3.131.0) — ⚠️ 인게임 검증 대기

- [x] **피해가 0 인 요새를 계속 공격** — "특정 표식이 없는 공격자의 피해는 0" 처럼 조건이 달린 면역을 읽지 않았다. 때리는 방법과 상관없는 조건(표식, 아군 여부 등)이면 게임의 피해 계산으로 확인한다(`IsLasting`). 무기 없는 유닛도 판정하고, 범위 공격은 피해가 통하지 않는 적을 맞힌 수에서 뺀다(`IsWastedOn`)
- [x] **폭발을 요새로 유도** (`GameInterface/BlastLure.cs`) — 마구스는 자기에게 가장 가까운 유닛의 칸에 폭발을 예고한다. 가장 가까운 유닛이 요새 곁(2칸)에 서게 하고, 나머지는 그보다 앞으로 나서지 않는다. 먼 요새부터 차례로, 마지막은 마구스 자신
- [x] **예고된 폭발을 피하지 않음** (`CombatAPI.HazardZones.cs`) — 들어설 때 바로 피해를 주는 구역만 알아봤다. 조건에 싸인 피해, 끝날 때 터지는 구역, 지속 피해, 묶음 구역까지 본다. 원본 구역 315개 중 해로운 것 71개를 알아보고, 전에 놓치던 32개가 포함된다. 사역마도 이런 자리에 놓지 않는다
- [x] **끊긴 다리 앞에서 턴을 버림** — 길을 여는 장치(`ObjectiveEffect.OpensPath`)를 추가했다. 목록 8개, 그리고 문을 여닫거나 장애물을 치우는 일만 하는 장치는 목록에 없어도 쓴다. 걸어서도 쏘아서도 닿을 적이 없을 때만 찾는다
- [x] **등불을 일부만 켜고 멈춤** — 묶음 가운데 하나라도 처리했으면 끝까지 한다(`IsPartlyDone`)
- [x] 독립 검토(Gemini) 반영: 범위 공격의 피해 종류를 주 무기가 아니라 그 능력의 무기로 판정, 무기 없는 유닛은 배율만으로 판정, 버프로 다치는 구역, 사역마가 위험 지대 안에 있을 때, 다리 장치를 건너편을 쏠 수 있는 동료에게 미루던 교착, 묶음의 남은 목표물이 멀 때 다가가지 않던 것, 누군가 두목에게 붙어 있을 때 유도를 멈춤
- 유도·장치 부분만 따로 보낸 검토 세 번은 시간 초과로 답을 받지 못했다. 자동 검토 한 번이 같은 변경을 봤다
- 기각: 면역인 적을 조준점으로 삼아 뒤쪽 적을 맞히는 경우(요새를 겨누지 않는 것이 요구), 끝나는 때를 알 수 없는 구역, 두 라운드 뒤에 터지는 구역에 들어가는 것(다음 차례에 나올 수 있다)
- 이 전투는 임무가 "마구스 처치"라 마구스가 자기 폭발에 먼저 죽어도 막히지 않는다(`DLC1_VCArena_Combat_Main`)
- (§39 에서 처리) 남은 것: 사이커 봉쇄 구역 안에서는 다른 위험 구역도 거르지 않는다(전부터 있던 동작)
- [ ] **인게임 검증**: ① 요새 전투에서 요새를 때리지 않는지, `Blast lure` 뒤 폭발이 요새에 떨어지는지, 폭발 전에 물러나는지(`[Hazard] … hurts: Ending`) ② 다리 전투에서 `[Objective] Found Bridge` 뒤 장치를 조작하고 건너가는지 ③ 화염·독 구역을 전보다 잘 피하는지, 반대로 지나치게 피해 제자리에 머무는 일은 없는지 ④ 라운드마다 멈칫하지 않는지

### 39. 남겨 두었던 다섯 가지 (v3.132.0) — ⚠️ 인게임 검증 대기

- [x] **면역을 공격마다 판정** (`CombatAPI.DamageImmunity.cs`, `AbilityFactExtractor.cs`) — 능력마다 주는 피해의 종류(직접 피해, 손에 든 무기, 지속 피해)를 원본에서 읽는다. 적이 "면역"인 것은 그 유닛이 쓸 수 있는 공격이 하나도 통하지 않을 때뿐이다. 통하지 않는 공격을 고르는 것은 `CanUseAbilityOn`/`CanTargetFromPosition` 이 막는다(기절·약화·밀치기가 함께 걸리면 허용). 자리를 고를 때도 기준 무기가 안 통하는 적은 통하는 공격으로 견준다(`GetWorkingAttack`). 종류를 알 수 없는 피해는 통한다고 본다
- [x] **소모품이 필요한 장치** (`CombatObjective.cs`) — 처리하지 않으면 이길 수 없는 장치(부활·패배·무적·길 열기)이고 공짜 방법이 없을 때만, 가지고 있는 멜타 폭탄·만능열쇠·의식 도구를 쓴다. 증원·지속 피해 장치에는 쓰지 않는다. 실패한 뒤 도구로 다시 할 수 있는 장치도 다시 한다. 쓰면 로그의 `Operate` 줄에 `spends` 가 붙는다
- [x] **독수리 우회 경로** (`RushBoard.cs`, `OpenCharge.cs`) — 곧은 길이 지형에 막힌 시작·끝 칸은, 돌아가면 더 많은 적을 지날 가망이 있을 때 게임과 같은 순서로 길을 찾는다. 활공 중에는 막힌 길이 있었을 때만 돌진 거리만큼 물러난 시작 칸까지 다시 찾는다. 벽을 넣은 무작위 판 831개에서 전수 조사 결과와 모두 일치(판당 평균 13ms, 최악 78ms)
- [x] **위험 구역을 종류마다 판정** (`CombatAPI.EntersHazard`) — 사이커 봉쇄 구역 안에 있어도 불·독은 피한다. 대피할 때 다치는 자리로는 가지 않고, 다치는 구역에서 나오는 사이커는 봉쇄 구역을 마지막 선택으로 쓴다
- [x] **지원 역할의 후퇴** (`RetreatLimits.cs`) — 적에게서는 다음 차례에 돌아올 수 있는 만큼 물러나고, 아군을 돕는 능력이 닿는 거리를 벗어나면 감점한다. 걸어서·대시로·재사용 대기 중에 물러나는 경우 모두 같은 기준을 쓴다. 다른 역할은 전과 같다
- 독립 검토 반영: ① 다 쓴 소모품·모자란 모멘텀·끼어든 차례에 막힌 공격과 사역마가 대신하는 공격은 "통하는 공격"으로 세지 않는다(재장전하거나 자리를 옮기면 풀리는 사유는 센다) ② 칼날 춤처럼 무기에 딸리지 않은 능력이 어느 손의 무기로 때리는지 게임과 같은 규칙으로 찾는다(`CombatAPI.StrikingWeapons.cs`) ③ 적이 선 자리를 겨냥하는 범위 공격도 "지금 때릴 수 있는 적" 판정에서 면역을 본다 ④ 바닥 구역 하나에 들어 있다고 다른 구역까지 눈감지 않고, 새로 위험해지지 않는 칸 중에서도 안전한 칸을 먼저 고른다 ⑤ 후퇴 대시는 적에게서 멀어지는 칸만 후보로 삼는다(아군이 적 쪽에 있으면 적 쪽 칸이 뽑혀 대시를 포기하던 문제). 도울 아군이 없으면 지원 역할도 보통 후퇴를 한다. 1칸짜리 치료는 머무를 거리로 치지 않는다
- 면역·장치·독수리 부분의 별도 검토 세 건은 540초 제한을 넘겨 답을 받지 못했다. 변경 전체를 본 다른 검토는 면역만 지적했고, 장치와 독수리는 지적이 없었다. 독수리 경로는 무작위 지형 전수 조사와의 대조로 확인했다
- [ ] **인게임 검증**: ① 독·신경 피해에 면역인 적(악마 기계, 너글, 타란툴라)을 다른 무기나 사이킥으로 때리는지, 반대로 안 통하는 공격을 하지 않는지 ② 소모품이 드는 장치에서 `spends` 로그와 줄어든 수량 ③ 벽이 많은 곳에서 독수리 돌진이 실제로 맞힌 수와 계획(`Rush through N enemies`)이 같은지 ④ 지원 역할이 물러날 때 로그의 `allies within` 과 실제 위치 ⑤ 봉쇄 구역 안의 사이커가 불·독으로 들어가지 않는지

### 40. 전투 AI 바깥 기능 수정: 머신 스피릿, 지식 검색, 전투 기록 (v3.133.0) — ⚠️ 인게임 검증 대기

근거: [docs/reviews/2026-12-23-side-features-review.md](docs/reviews/2026-12-23-side-features-review.md) 의 1·2·3·4·6번. 5번(전투 LLM 의 판단)은 이번 범위가 아니다.

- [x] **대화** (`MachineSpirit/`) — 모든 발화가 `Send` 하나를 지난다. 정상 영어 문장을 지우던 정리 규칙, 한글이 조각 경계에서 깨지던 수신, 모두 "연결 불가" 로 나오던 오류 문구를 고쳤다. 응답을 만드는 중에 보낸 말은 끝난 뒤 답한다. 모델·서비스·성격을 바꾸면 진행 중인 요청을 끊고 새로 시작한다. 요약은 이전 요약을 이어받고 기록이 100개를 넘어도 계속된다. 회차가 바뀌면 대화를 새로 시작한다
- [x] **지식 검색** (`MachineSpirit/Knowledge/`) — 게임 화면의 이름과 설명으로 색인을 다시 만들었다. 무기·능력·임무·백과사전만 넣고, 이름 언급을 먼저 본 뒤 한글 두 글자 조각으로 견준다. 게임 버전·언어·언어 파일이 바뀌면 다시 만든다. 쓰지 않던 `VectorSearch`, `HybridSearch`, `BM25Search` 는 지웠다
- [x] **켜고 끄기와 설정** — 꺼진 기능은 서버에 접속하지도 색인하지도 않는다. 모드를 껐다 켜면 화면 표시가 돌아온다. 혼잣말 Off 는 모든 자동 발화를 끈다. 모델은 서버의 `/api/pull` 로 내려받아 끝나면 바로 선택한다. 사용자가 정한 Ollama 주소를 쓴다. 최대 토큰을 낮춘 값이 유지되고, 동료 설정은 바꾸는 즉시 저장된다
- [x] **전투 기록** — 패배(`IGameOverHandler`)와 중단(전투 중 불러오기·나가기)을 승리와 구분한다. 중단된 전투는 전술 기억에 넣지 않는다. 끊긴 턴은 실제 남은 AP/MP 로 적고 낭비로 세지 않는다. 학습 자료는 턴마다 한 줄만 쓴다
- [x] **대사와 화면 표시** — 전술 대사 파일을 DLL 안에 넣었다(배포 zip 에 없어 영어 기본 대사만 나오던 문제). 전투마다 첫 대사에서 0번이 빠지던 고르기를 고쳤다(`LineRotation`). 전장 표시가 화면 배율을 따르고 전투가 끝나면 지워진다
- 독립 검토(Gemini) 5묶음 중 4건 반영: 예외가 나도 "진행 중" 표시가 풀리게(`GuardedCoroutine`, 요청·모델 관리의 finally), 색인 중 언어를 바꾸면 버리고 다시 시작, 창을 닫을 때 입력 칸 초점 해제, 전투를 끝낸 턴도 학습 자료에 기록
- 기각: 게임 오버 뒤 두 번째 전투 종료(이미 비어 있어 아무것도 쓰지 않는다), 불러오기가 승리로 적힐 가능성(게임이 불러오기 표시를 먼저 켠다), 화면 배율을 바꿀 때 1×1 텍스처가 남는 것(전부터 있었고 몇 KB)
- 시험: 글 처리와 코루틴 914건, 실제 게임 글 2,141건으로 한국어·영어 질문 검색, 기존 분류·구역·돌진 검사 모두 통과. 대화 전송과 화면은 게임에서만 확인할 수 있다
- 남은 것: 전투 LLM(점검 문서 5번)
- [ ] **인게임 검증**: ① 머신 스피릿을 켜면 대화 창이 뜨고 인사하는지, 답하는 중에 한 번 더 말해도 답이 오는지 ② 입력 중 게임 단축키가 눌리지 않고, Esc 나 창 밖을 누르면 다시 눌리는지 ③ 첫 실행 때 `[KnowledgeIndex] Ready` 로그와 색인 중 끊김 여부, "엄폐가 뭐야?" 에 게임 설명대로 답하는지 ④ 모드를 껐다 켠 뒤 화면 표시가 나오는지 ⑤ 전투에서 지거나 전투 중 불러왔을 때 리포트의 `Result` 가 Defeat / Aborted 인지, 이긴 전투는 Victory 인지 ⑥ 전장 표시의 글자와 원 크기

### 41. 전투 LLM 의 판단 수정 (v3.134.0) — ⚠️ 인게임 검증 대기

근거: [docs/reviews/2026-12-23-side-features-review.md](docs/reviews/2026-12-23-side-features-review.md) 의 5번. 전투 LLM 은 기본 꺼짐이다. 켜지 않았을 때 달라지는 것은 궁극기 하나다: 계획만 하고 쓰지 않은 궁극기를 이번 턴에 다시 고를 수 있다.

- [x] **흐름** — `TurnOrchestrator` 에 흩어져 있던 상태와 단계를 `Planning/LLM/LLMTurnFlow` 로 옮겼다. 물음 하나마다 `LLMRequest` 가 진행 상태와 답을 따로 들고 있어, 취소한 물음의 늦은 답이 다음 유닛에게 가지 않는다. 턴이 바뀌면 전송도 끊는다. 답을 기다리는 동안 전장 분석을 되풀이하지 않는다
- [x] **실패** — 연결 실패와 읽을 수 없는 답은 "답 없음" 으로 다루고 세 단계 모두 설정 화면에 원인을 표시한다 (`LLMCombatCall`). 길이 제한으로 설명이 잘린 답은 앞의 값을 살려 쓴다
- [x] **대상** — 우선 대상과 팀 집중 대상을 순번이 아니라 적의 고유 ID 로 기억한다. 지휘관이 본 번호와 유닛에게 보여 준 번호가 달라 다른 적을 가리키던 것도 고쳤다
- [x] **후보 계획** — 두 후보가 같은 상황에서 출발한다. 이번 턴에 한 일을 모두 알고, 버린 후보의 예약(이동 자리·치유·도발)은 남지 않는다. 고른 답은 같은 턴에 계획을 다시 세울 때도 이어진다
- [x] **가중치가 실제로 계획을 바꾸게** — 광역 줄이기(적에게 닿는 단일 공격이 있을 때만 광역을 건너뛴다. 제자리 광역은 제외), 방어 태세(안전 거리 1.5배, 방어 강화와 신중한 접근 우선), 치유(시작 HP% 기준을 옮긴다), 강화(전략 점수에 곱하고, "skip" 이면 AP 드는 비필수 강화를 건너뛴다)
- [x] **전투 기억** — 그 전투에서 본 모든 적을 종류(블루프린트)로 기록하고, 절반 이상 겹치는 전투를 비슷한 순서로 떠올린다. 옛 기록 34건은 마지막 적만 적혀 있어 회상에서 뺐다(파일에는 남고 새 기록이 쌓이면 밀려난다)
- [x] **없앤 것** — 적 턴의 미리 계산(`LLMPreCompute`): 게임은 AP 를 그 유닛의 차례가 될 때 채우므로 언제나 지난 AP 와 못 쓰는 능력으로 물었다. 가중치 캐시(`LLMScorerCache`): 같은 턴의 답은 이미 이어 쓰고, 다른 턴은 위치가 달라 같은 물음이 아니다
- 독립 검토: Gemini 는 사용 한도가 차서 하지 못했고, 별도 검토 에이전트로 대신했다. 반영: 계획 단계에서 궁극기를 "사용함" 으로 적어 둘째 후보부터 빠지던 것, 오류로 만든 턴 종료 계획이 후보가 되던 것, 방어하라는 턴에 "강화 skip" 이 방어 태세를 막던 것, 한 단계의 성공이 다른 단계의 실패 표시를 지우던 것, 전투 기록에 후보 구분이 없던 것
- 그대로 둔 것: 팀 지시의 전투 유형은 전투 LLM 을 끈 동료의 전략 점수에도 0.90~1.15배로 반영된다(이전부터 있던 동작, 팀 전체에 주는 지시). 자동으로 탱커가 된 동료는 수동 탱커와 달리 방어 태세가 공격용 AP 예약을 넘지 못한다(이전부터)
- 시험: 답 해석·섞기·판정·요청 취소·적 명단을 포함한 글 처리 1,004건, qwen3.5:9b 로 세 물음 실제 응답(형식 준수, 잘림 없음), 기존 분류·구역·돌진 검사 모두 통과
- [ ] **인게임 검증** (전투 LLM 을 켜고): ① 턴마다 `[LLMScorer]`, `[LLMJudge]`, `[LLMTurnFlow]` 로그가 이어지고 멈춤 없이 진행되는지 ② 우선 대상이 죽은 뒤 엉뚱한 적을 집중하지 않는지 ③ Ollama 를 끄면 설정 화면에 원인이 나오고 평소 AI 로 계속하는지 ④ 새 기록으로 두 번째 비슷한 전투에서 `[TacticalMemory] Recalled` 가 나오는지 ⑤ 전투 LLM 을 끈 상태에서 평소와 같은지

### 42. 기적술사·광신자와 탱커·지원의 궁극기 (v3.135.0) — ⚠️ 인게임 검증 대기

근거: 2026-12-24 게임 패치(1.7.2.2549)의 원본과 디컴파일. 테스트 로그에는 새 동료가 전투에 나온 기록이 없어 실제 전투로는 아직 확인하지 못했다.

- [x] **후광 방출(Halo Flare)** — 시전자의 후광 표식이 붙은 유닛에게만 듣는다. 새 분류 `LastAction` 으로 두고 `LastActionPlanner` 가 턴을 넘기기 직전에 표식을 세어 적에게 쓰는 것과 아군에게 쓰는 것 중 하나를 고른다. 표식이 없으면 쓰지 않는다. AP 를 다 쓴 뒤에도 쓴다
- [x] **후광 속성 바꾸기 5종** — `ManualOnly`. 어느 속성이 나은지는 장비와 특성에 달려 있어 플레이어가 정한 대로 둔다
- [x] **광신자 궁극기(Unchained Punishment)** — `RampagePlanner`. 지나가는 칸마다 곁의 모두를 때리므로 칸마다 맞는 적·아군과 남는 중첩을 세어 길을 고르고, 단일 근접 공격으로 마무리한다. 아군이 허용 수를 넘게 맞는 길, 위험 구역을 지나는 길, 필사적 수단에서 HP 40% 아래로 떨어지는 길은 제외한다. 중첩을 모두 실은 마무리 한 방만큼도 얻지 못하면 쓰지 않는다. 효과가 남아 있는 동안 다른 이동·돌진·무기 전환은 막는다
- [x] **탱커·지원의 궁극기 단계** — 네 역할이 `ExecuteHeroicActPhase` 를 함께 쓴다. 탱커와 지원은 자기 강화형을 지금 때릴 적이 있을 때만 쓴다
- [x] **궁극기를 일반 버프에서 분리** — `Situation.AvailableUltimates`. 전에는 탱커·지원의 선제 버프, 아군 버프, 남는 AP 단계가 궁극기를 대상 판정과 DPS 우선 규칙 없이 쓸 수 있었다. 아군에게 추가 턴을 주는 궁극기(Finest Hour!)는 DPS 우선 규칙에서 뺐다
- 독립 검토: Gemini 는 사용 한도가 차서 별도 검토 에이전트로 대신했다. 반영: 탱커·지원의 버프 단계가 광신자 궁극기를 가치 판정 없이 쓰던 것, 효과 중의 돌진
- 시험: 분류 620건 중 바뀐 것은 후광 방출 둘뿐, 경로 점수 15건 추가, 기존 구역·돌진 검사 통과
- 확인하지 못한 것: 이동 공격이 정말 모든 칸에서 나가는지(걷는 동작의 이벤트에 달려 있다), 울림 범위를 넓히는 특성이 이동 공격에도 그대로 붙는지
- [ ] **인게임 검증**: ① `[LastAction]` 로그가 기적술사 턴 끝에 나오고 바로 턴이 넘어가는지 ② `[Rampage]` 로그의 hits·stacks 가 실제로 맞은 수와 줄어든 중첩에 맞는지, 아군이 맞지 않는지 ③ 탱커·지원이 `Heroic Act` 로그와 함께 궁극기를 쓰는지 ④ 장교의 Finest Hour! 가 전처럼 아군에게 쓰이는지

### 43. DLC 두목전과 소환 (v3.136.0) — ⚠️ 인게임 검증 대기

근거: 게임 1.7.2.2549 의 원본과 디컴파일. 사용자가 해당 전투를 직접 하기 어려워 게임 코드만으로 만들고 두 차례 독립 검토를 거쳤다.

- [x] **Uralon 의 악마 소환** — `SummonPlanner`. 유닛을 부르기만 하는 지점 능력을 `PositionalBuff` 로 분류하고, 부를 유닛이 설 수 있는 칸 가운데 적에게 가장 가까운 곳에 쓴다. 기회공격을 받을 처지면 쓰지 않는다. Change the Way 는 대상이 옮겨지는 능력인데 돌진으로 분류되던 것을 고쳤다 (`ManualOnly`)
- [x] **Lucius 와 Stella** — `LifeLink`. 두목이 맞을 때마다 피해의 일부(등급×9%)가 Stella 에게 전해지고 보호막 한 겹이 한 대를 막는다. 치명타·타수·최소 파티 피해·보호막을 셈해 쓰러질 수 있는 공격은 막고, Stella 가 직접 맞는 공격은 언제나 막는다. 관통·울림·연쇄·착지·까마귀 전달·독수리 돌진·광신자의 이동 공격까지 본다. 피해를 알 수 없는 공격은 두목에게 닿지 않게 하고, 대상을 옮겨 다니는 공격(`StrayingAttacks`: 사냥꾼·리퍼·전술가·처형자 궁극기 등)은 이 전투에서 쓰지 않는다
- [x] **Heldrake** — `FlameCover`, `ShelterPlanner`. 화염을 막아 주는 자리에서 칠 수 있으면 그리로 옮겨 싸우고, 턴을 넘기기 전에 드러나 있으면 물러난다. 한 번 맞으면 쓰러질 유닛은 공격을 못 하더라도 숨는다
- [x] **증원을 부르는 적** — `EnemyMarks`, 우선 표적 점수
- [x] **장치 3곳** — 성소 장벽(단추 둘), Pasqal 사다리, 심문소 서고의 포탑
- [x] **연쇄 공격 예측(모든 전투)** — 게임은 옮겨붙을 때마다 처음 겨눈 대상에서 거리를 재는데 마지막에 맞은 유닛에서 재고 있었다. 아군 오사 판정에도 영향이 있던 기존 오류
- 독립 검토: Gemini 는 사용 한도가 차서 별도 검토 에이전트로 대신했다. 1차 12건, 2차 14건 을 반영. 남긴 것: 치명타 배수가 특별한 무기 하나(3249a0b9), 엄폐로 옮길 때 붙어 있던 적의 기회공격은 따지지 않음
- 시험: 원본 대조와 계산 173건, 기존 분류 620건 중 의도한 것만 변경, 기존 구역·돌진 검사 통과
- 확인하지 못한 것: 실제 전투 전부. 적 차례에 나가는 경계사격·기회공격이 두목을 때리는 것은 막지 않는다. 성소의 같은 단추를 두 번 누를 수 있는지도 모른다
- [ ] **인게임 검증**: ① Uralon 이 악마를 부르는지 ② Lucius 전투에서 `WardInDanger` 사유가 나오고, 그래도 턴이 공격 없이 끝나기만 하지는 않는지 ③ Heldrake 전투의 `Attack from cover against the flames` / `End the turn behind cover` ④ 세 장치를 조작한 로그 (`ObjectivePlanner`) ⑤ `[LifeLink]` 오류 로그가 없는지

### 44. 몸에 다는 증강 (v3.137.0) — ⚠️ 인게임 검증 대기

근거: 게임 1.7.2.2549 의 원본과 디컴파일. 증강은 무기나 능력이 아니라 유닛의 특성에만 적혀 있어 지금까지 AI 가 몰랐다.

- [x] **둘레로 번지는 공격** — `AugmentSpill`, `CombatAPI.WeaponChain`. 근접 한 방이 가까운 유닛으로 옮겨붙는 전류(Galvanic Carapace, 거리 3, 수는 편향값), 무기로 전격·에너지 피해를 줄 때 시전자 둘레 2칸이 다치는 것(Eogunn 의 Lectro-Integrated Celling)을 아군 오사 판정 전부에 더했다. Hand of the Cursed 는 대상 곁의 아군 수만큼 표적 점수를 조금 깎는다
- [x] **턴 끝의 불 고리** — `FireRing`. 이동할 자리의 점수에 타는 적(가점)·아군(감점)을 더하고(원거리·근접·후퇴), 턴을 넘기기 전에 아군이 타면 비켜선다 (`ShelterPlanner`)
- [x] **Pasqal 의 집중 칸** — `FocusCells`, `FocusPlanner`. 칠 수 있는 칸으로 옮겨 공격하고, AP 가 두 번 칠 만큼 남으면 다음 칸으로 옮겨 또 친다. 원거리인데 적과 붙었거나, 칸의 덤을 다 쓰고 적이 안전거리 안이면 칸을 떠나도 된다
- [x] **과부하 27종** — 24종은 손해가 전투 끝까지 남거나 이득을 확인할 수 없어 쓰지 않는다. 쓰는 것: 잠재 에너지(43b9835a, HP 60% 이상), 네 칸 안의 적 베기(99f16b2c, 근접 유닛·적 2명 이상·HP 60% 이상), 방어구 폭발(ecf41086, 남은 적이 모두 쓰러지고 아군이 안 다칠 때만)
- 편향값 계산(`GetDeflection`)을 게임 규칙으로 바꿨다. 버프와 상한이 빠져 있었다
- 독립 검토(Gemini 사용 한도로 별도 검토 에이전트): 확정 지적 8묶음 가운데 쓸모없던 눈 광선 과부하 제거, Eogunn 몸통 과부하 제외(HP 절반 아래 아군이 맞을 때마다 능력치 9종 -7) 등을 반영
- 남긴 것: 접근만 하는 이동에는 불 고리 점수가 없다(턴 끝 비켜서기로만 보완). Hand of the Cursed 과부하 범위는 원인데 정사각형으로 센다(점수 영향 작음). 제자리 회전 공격에 전류가 옮겨붙는지는 확인하지 못했다. 재장전이 실패하면 그 턴의 재계획 한 번을 쓴다
- 시험: 원본 대조와 계산 232건, 기존 분류 620건 중 의도한 것만 변경, 구역·돌진 검사 통과. 실제 전투는 확인하지 못했다
- [ ] **인게임 검증**: ① Pasqal 이 Neural Agony Probe 를 달고 `moving to a focus cell to attack` 뒤 실제로 공격하는지, 같은 턴에 칸을 옮겨 두 번 이상 치는지 ② Argenta 가 불 고리를 달면 `stepping aside so the fire ring burns` ③ Eogunn 이 아군 곁에서 전격 무기를 쏠 때 `spills onto` 로 막히는지, 막힌 뒤 자리를 옮겨 공격하는지 ④ `[AugmentSpill]`·`[FireRing]`·`[FocusCells]` 오류 로그가 없는지

### 45. 릴리즈 전 코드 리뷰 (v3.137.1) — ⚠️ 인게임 검증 대기

v3.129.2 이후의 변경 전체(.cs 147개)를 리뷰했다. 턴이 멈추거나 예외로 끊기는 문제는 나오지 않았고 아래 4건을 고쳤다.

- [x] Ollama 모델을 내려받는 동안 다른 서비스로 바꾸면, 끝날 때 그 서비스의 모델 이름을 덮어쓰던 것 (`MachineSpirit.OnModelInstalled`)
- [x] 시전자 둘레로 번진 피해와 범위 공격에 함께 걸리는 아군을 두 번 감점하던 것 (`AoESafetyChecker` 세 곳)
- [x] 증강의 연쇄가 있으면 무기 자체의 연쇄를 보지 않던 것 (`CombatAPI.GetOnHitChains`)
- [x] 사거리 안이지만 시야나 착지할 칸이 막힌 도약을, 걸어가서 뛰는 방법을 찾지 않고 포기하던 것 (`GapCloserPlanner.FindApproach`, v3.129.4 회귀). 거리 제한이 없는 능력만 건너뛴다
- [ ] **인게임 검증**: 도약 능력이 모퉁이 뒤의 적에게 `Approach for` 이동 뒤 이어지는지, 계획이 길게 멈추지 않는지
