# AI 로직 검토 (2026-12-22, v3.125.0)

- 자료: 실전 로그 1회(약 4분, 계획 30회, 실행 60회), 현행 코드, 게임 디컴파일(2026-12), 블루프린트 원본.
- 방법: 직접 조사와 Gemini 독립 분석 3건(`Almad8uh` 판단, `Alotm7un` 전술, `Alq9ib2n` 성능)을 코드·로그로 대조.
- 상태: **1~4번은 v3.126.0(WORK_TRACKER §29), 5~8번은 v3.127.0(§30)에서 수정. 모두 인게임 검증 대기.** 본문은 수정 전 코드 기준이다. 아래 "확인"은 코드·로그로 확인했다는 뜻이며, 고친 뒤 게임에서 시험한 것은 아니다.

## 확인한 문제

### 1. 이동·AP·공격 선택이 서로 맞지 않음 (공격 불가 계획 15/30)
- `AttackPlanner.PlanAttack` 은 `HasPendingMove` 우회(101행) 전에 `SelectBestAttack` 을 부르고, 그 안의 `CanUseAbilityOn` 은 이동 전 위치로 검사한다. 이동해야 닿는 적은 우회에 도달하기 전에 탈락한다.
- `SupportPlan`(241행)·`TankPlan`(320행)은 전술 이동을 추가하기 **전에** `HasPendingMove` 를 판정한다. Support 의 `PlanSafeRangedAttackFallback` 은 context 를 받지 않는다.
- `SelectBestAttack` 은 남은 AP 를 모른다. 최고점 공격이 비싸면 싼 공격을 시도하지 않고 그 적을 건너뛴다(81~86행).
- `SupportPlan` 아군 버프 반복문(163행)은 공격용 AP 를 남기지 않고, `TacticalOptionEvaluator` 는 남은 AP 를 보지 않는다. 15회 중 10회가 Support(주인공 6, 카시아 4), 나머지는 파스칼 3, 아벨라드 2.

### 2. 재사용 대기 버프를 한 계획에서 여러 명에게 배정 (8/30)
- `BasePlan.BuffDebuff.cs:229` 의 `GetAvailableForCastCount()` 는 쿨다운을 세지 않아 -1 을 돌려주고, `> 0` 조건 때문에 중복 방지가 꺼진다. 첫 사용 뒤 재계획으로 이어진다.

### 3. 추가 턴이 새 턴으로 처리되지 않음
- 게임은 추가 턴에 `IInterruptTurnStartHandler`/`IInterruptTurnEndHandler` 만 보낸다(`TurnController`). `TurnEventHandler` 는 구독하지 않고 `IsNewTurn` 은 라운드 변화만 본다.
- 로그: 파스칼의 행동 번호가 여러 추가 턴에 걸쳐 16번까지 이어짐.

### 4. 지원 역할의 주력 광역 공격 제외
- `SupportPlan.cs:715` 만 `IsDangerousAoE` 를 통째로 제외한다. `LidlessGaze` 가 여기 해당하고, 광역 단계는 보통 적 2명 이상을 요구한다. 카시아는 로그에서 공격 0회(유력한 원인, 고쳐서 확인 필요).

### 5. 원거리 자리 점수의 엄폐 방향이 거꾸로
- `MovementAPI.PositionEvaluation.cs:582` 는 `GetWarhammerLos(적, 나)` 로 **내가 받는 엄폐**를 구해 공격 효율로 쓴다. 주석의 "LOS 대칭" 전제는 틀렸다(`GetEffectiveCover` 는 도착 칸의 엄폐만 본다). 게임 AI 는 `GetWarhammerLos(GetBestShootingNode(나), 적)` 이다.
- 결과: 내가 완전히 노출되면 최고 +30, 엄폐하면 거의 0. `HideScore`(최대 약 108)가 따로 있어 많이 상쇄되지만, 주인공은 Cover=30/Hide=0, 적 1.4칸 자리를 골랐다.
- 산탄 무기는 최소 안전거리 0(`AutoMinSafe=0.0`)이라 근접 감점도 없다.

### 6. 멈춤
- `FindRangedAttackPositionSync` 동기 정지 합계 약 11초(최대 3.5초, 11회).
- 프레임 분산 위치 평가 합계 약 21초(22회). 근접 유닛(하인릭스·아벨라드) 7회 약 3.5초 포함. 같은 키를 다시 계산한 것이 5회 약 5.2초.
- `TileScorerPort.GetEnsuredCoverComponents` 에 게임 원본의 `if (coverType == None) break;` 가 빠져 있다. 결과를 바꾸지 않고 추가할 수 있다.
- `FindAllReachableTilesWithThreatsSync` 의 `task.Wait(100)` 은 성공할 수 없다. 완료 신호가 다음 게임 스텝의 메인 스레드에서 오는데 그 스레드를 막고 기다린다. 14/14 시간 초과.
- 타일 반복문 안에서 위치와 무관한 `GetDamagePrediction` 과 같은 안전 검사를 되풀이한다. 구간별 시간은 **미측정**.

### 7. 점수·규칙 오류
- 게임은 명중 판정과 별도로 엄폐 차단을 굴리지만(`RulePerformAttackRoll`), `GetHitChance` 는 `ResultCoverHitChanceRule` 을 쓰지 않아 엄폐한 적의 명중률을 높게 본다.
- `ShouldRetreat` 는 미터(`NearestEnemyDistance`)와 타일(`MinSafeDistance`)을 비교한다. `CanAnyZeroAPAttackReachEnemy`·`PlanMarker` 는 MP 를 1.35 로 한 번 더 나눈다.
- `TargetScorer` 의 `TurnUrgency` 는 주석과 달리 명중 기대값 가중이 빠져 있다(626행).
- `SupportPlan.cs:103` 은 사용자가 정한 치료 기준 대신 80% 고정값을 쓴다.
- `AoESafetyChecker` 는 적만 맞는 광역도 아군 때문에 막는다. `PointOfCuriosityAbility`(Targets=Enemy)가 657번 차단됐다.
- `EnemyTargetingMap`·`TeamBlackboard` 는 수동 역할 설정을 무시하고 자동 감지를 다시 돌린다.

### 8. 효과 없는 설정
- 화면에 보이지만 쓰이지 않음: `MaxEnemiesToAnalyze`, `MaxTilesPerEnemy`, `ShowAIThoughts`.
- 저장만 됨: `UseBuffsBeforeAttack`, `AllowRetreat`, `SeekCover`, `ConserveAmmo`.

## 채택하지 않은 Gemini 의견
- "치료 점수 역전으로 빈사 아군이 밀린다": 곡선이 평평한 것은 맞지만, `ScoreHeal` 은 정해진 아군에게 쓸 능력을 고를 때만 쓰여 대상 선택에는 영향이 없다.
- "카시아의 주력 광역이 잘못 차단된다": `LidlessStareAbility` 는 Targets=Any 라 아군도 맞는다. 차단이 맞다.
- "두 번째 3.5초 정지는 캐시 키 불일치 탓": 두 번 모두 같은 키였고, 그 사이 다른 유닛의 이동이 캐시를 비웠다.

## 수정 순서 제안
1. 1~4번(행동 결정). 공격 횟수에 직접 영향을 준다.
2. 6번 중 결과가 바뀌지 않는 것(대기 제거, break, 중복 계산, 근접 유닛 생략).
3. 5번과 7번(점수·규칙). 행동 전반이 바뀌므로 따로 시험한다.
4. 8번(설정 연결 또는 제거).

## 검증 기준
같은 로그 집계로 비교: 공격 불가 계획 15/30, 중복 버프 계획 8/30, 동기 정지 최대 3.5초, 경로탐색 시간 초과 14/14, 추가 턴 시작 시 새 TurnState 생성 여부.
