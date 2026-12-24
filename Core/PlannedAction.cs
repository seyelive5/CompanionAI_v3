using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using Kingmaker.View.MapObjects.InteractionComponentBase;
using UnityEngine;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Core
{
    /// <summary>
    /// 계획된 단일 행동
    /// TurnPlanner가 생성하고, ActionExecutor가 실행
    /// </summary>
    public class PlannedAction
    {
        // ★ v3.18.0: GroupTag prefix 상수 — 문자열 매칭 대신 상수 참조로 안전성 확보
        public const string GROUP_KILL_SEQUENCE = "KillSeq_";
        public const string GROUP_COMBO = "Combo_";

        /// <summary>행동 유형</summary>
        public ActionType Type { get; set; }

        /// <summary>사용할 능력 (Attack, Buff, Heal 등)</summary>
        public AbilityData Ability { get; set; }

        /// <summary>능력의 타겟</summary>
        public TargetWrapper Target { get; set; }

        /// <summary>이동 목적지 (Move 타입일 때)</summary>
        public Vector3? MoveDestination { get; set; }

        /// <summary>
        /// 이 Move 가 AoE 긴급 대피 이동인지 (F3: 대피 시도 추적용).
        /// TurnState.RecordAction 이 이 플래그를 보고 HasEvacuatedThisTurn 을 set —
        /// "이동했음"(HasMovedThisTurn)과 "이번 턴 대피를 이미 시도함"을 구분해
        /// 공격 이동 후 위험지대 재대피가 영구 차단되는 것을 방지.
        /// </summary>
        public bool IsEvacuationMove { get; set; }

        /// <summary>두목의 화염을 막아 주는 자리로 가거나, 자기 증강의 불길에 아군이 타지 않게 비켜서는 이동.</summary>
        public bool IsShelterMove { get; private set; }

        /// <summary>공격하기 전에 집중 칸으로 옮기는 이동 (Pasqal 의 증강).</summary>
        public bool IsFocusMove { get; private set; }

        /// <summary>지나가면서 적을 때리는 이동 (광신자 궁극기). AP 를 쓰지 않아도 진행으로 친다.</summary>
        public bool StrikesOnTheWay { get; private set; }

        /// <summary>이 행동의 AP 비용</summary>
        public float APCost { get; set; }

        /// <summary>이 행동을 선택한 이유</summary>
        public string Reason { get; set; }

        /// <summary>우선순위 (낮을수록 먼저 실행)</summary>
        public int Priority { get; set; }

        /// <summary>
        /// ★ v3.7.20: 사역마 타겟 플래그
        /// true일 경우 실행 시점에 FamiliarAPI.GetFamiliar()로 타겟 재해석
        /// 계획 시점의 엔티티 참조가 stale해지는 문제 방지
        /// </summary>
        public bool IsFamiliarTarget { get; set; }

        /// <summary>
        /// 대상을 둘 이상 골라야 하는 사역마 명령의 대상 목록 (유닛이나 지점)
        /// </summary>
        public List<TargetWrapper> AllTargets { get; set; }

        /// <summary>사역마에게 써서 둘레의 유닛에게 퍼뜨리는 능력인가. 실행 직전에 받을 유닛이 남아 있는지 다시 센다.</summary>
        public bool IsRelay { get; set; }

        /// <summary>
        /// 이 공격이 "적이 있어야" 유효한지 여부 (기본 true).
        /// true  = 빈 자리 시전 차단 대상. Point 공격이
        ///          실행·replan 시점에 대상 지점에 의식 있는 적이 0이면 실패 → replan.
        /// false = 구역 선점형(Overwatch/Veil of Blades 등 턴종료 스탠스)·후퇴 대시처럼 적이
        ///          없어도 시전이 정상인 능력. 점유 게이트에서 제외.
        /// </summary>
        public bool RequiresEnemyOccupancy { get; set; } = true;

        /// <summary>적이 아니라 전투 목표물(구조물, 장치) 때문에 하는 행동.</summary>
        public bool IsObjective { get; private set; }

        /// <summary>공격 대상이 유닛이 아니라 구조물일 때 그 구조물.</summary>
        public DestructibleEntity TargetStructure { get; private set; }

        /// <summary>조작할 장치 (Interact 전용).</summary>
        public InteractionPart Interaction { get; private set; }

        /// <summary>장치를 조작하는 데 소모품을 써도 되는가 (Interact 전용).</summary>
        public bool MaySpendItems { get; private set; }

        /// <summary>
        /// ★ v3.8.86: 액션 그룹 태그 - 논리적 단위를 연결
        /// null이면 독립 액션 (기존 동작과 동일, 하위 호환)
        /// 같은 문자열 = 같은 그룹 (예: "KillSeq_적ID", "Combo_능력GUID")
        /// </summary>
        public string GroupTag { get; set; }

        /// <summary>
        /// ★ v3.8.86: 이 액션 실패 시 그룹에 대한 정책
        /// GroupTag가 설정된 경우에만 의미있음
        /// </summary>
        public GroupFailurePolicy FailurePolicy { get; set; }

        /// <summary>
        /// ★ v3.9.72: 무기 세트 전환 대상 인덱스 (0 또는 1)
        /// WeaponSwitch 타입에서만 사용
        /// </summary>
        public int WeaponSetIndex { get; set; } = -1;

        /// <summary>
        /// ★ v3.11.2: 이 액션이 성공 시 보호하는 예약 타겟
        /// 도발: ReserveTaunt(NearestEnemy) 시 해당 적의 참조 저장
        /// 실행 실패 시 TeamBlackboard.ReleaseTaunt() 호출에 사용
        /// </summary>
        public BaseUnitEntity ReservedTarget { get; set; }

        /// <summary>실행 완료 여부</summary>
        public bool IsExecuted { get; set; }

        /// <summary>실행 결과</summary>
        public bool? WasSuccessful { get; set; }

        /// <summary>행동들이 쓰는 능력을 차례대로.</summary>
        public static List<AbilityData> GetAbilities(IEnumerable<PlannedAction> actions)
        {
            var abilities = new List<AbilityData>();
            foreach (var action in actions)
            {
                if (action.Ability != null) abilities.Add(action.Ability);
            }
            return abilities;
        }

        #region Factory Methods

        public static PlannedAction Buff(AbilityData ability, BaseUnitEntity self, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Buff,
                Ability = ability,
                Target = new TargetWrapper(self),
                APCost = apCost,
                Reason = reason,
                Priority = 10
            };
        }

        public static PlannedAction Attack(AbilityData ability, BaseUnitEntity target, string reason, float apCost)
        {
            // ★ v3.7.80: Point 타겟 능력은 계획 단계에서부터 위치 기반으로 생성
            // 사이킥 비명 등 Point AOE 능력이 Unit 타겟으로 잘못 생성되는 것 방지
            // ★ v3.8.08: Directional 패턴 (Ray/Cone/Sector)은 Unit 타겟 유지!
            // - Ray/Cone은 방향이 필요하므로 Unit 타겟으로 방향 결정
            // - Point 타겟 시 ContextConditionIsAlly 등이 "Target unit is missing" 에러 발생
            // ★ v3.8.09: GetActualIsDirectional() 사용으로 게임 실제 로직 적용
            var patternType = CombatAPI.GetPatternType(ability);
            bool isActuallyDirectional = CombatAPI.GetActualIsDirectional(ability);

            // ★ v3.9.22: 근접 능력은 Point 변환 제외 — 유닛 타겟 유지
            // 근접 AOE(칼날 가르기 등)를 Point로 변환하면 target.Position이 대형 유닛 중심 좌표가 됨
            // 게임은 유닛 타겟 시 SizeRect(가장자리)로 사거리 계산하지만
            // Point 타겟 시 중심까지 직선거리로 계산 → 대형 유닛에서 TargetTooFar 발생
            if (CombatAPI.IsPointTargetAbility(ability) && !isActuallyDirectional && !ability.IsMelee)
            {
                Log.Engine.Debug($"[PlannedAction] Attack auto-converted to PositionalAttack: {ability.Name} (Point-target ability, non-directional)");
                return PositionalAttack(ability, target.Position, reason, apCost);
            }

            if (isActuallyDirectional)
            {
                Log.Engine.Debug($"[PlannedAction] Directional pattern kept as unit target: {ability.Name} (PatternType={patternType}, IsDirectional=true)");
            }

            return new PlannedAction
            {
                Type = ActionType.Attack,
                Ability = ability,
                Target = new TargetWrapper(target),
                APCost = apCost,
                Reason = reason,
                Priority = 50
            };
        }

        /// <summary>대상을 고르지 않고 제자리에서 쓰는 광역 공격.</summary>
        public static PlannedAction SelfAttack(AbilityData ability, BaseUnitEntity self, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Attack,
                Ability = ability,
                Target = new TargetWrapper(self),
                APCost = apCost,
                Reason = reason,
                Priority = 50
            };
        }

        public static PlannedAction Reload(AbilityData ability, BaseUnitEntity self, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Reload,
                Ability = ability,
                Target = new TargetWrapper(self),
                APCost = apCost,
                Reason = "Reload weapon",
                Priority = 5
            };
        }

        public static PlannedAction Heal(AbilityData ability, BaseUnitEntity target, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Heal,
                Ability = ability,
                Target = new TargetWrapper(target),
                APCost = apCost,
                Reason = reason,
                Priority = 1
            };
        }

        public static PlannedAction Move(Vector3 destination, string reason)
        {
            return new PlannedAction
            {
                Type = ActionType.Move,
                MoveDestination = destination,
                APCost = 0,  // 이동은 MP 소모
                Reason = reason,
                Priority = 20
            };
        }

        /// <summary>지나가는 칸마다 곁의 적을 때리는 이동.</summary>
        public static PlannedAction StrikingMove(Vector3 destination, string reason)
        {
            var move = Move(destination, reason);
            move.StrikesOnTheWay = true;
            return move;
        }

        /// <summary>전투 목표물에 다가가는 이동.</summary>
        public static PlannedAction MoveToObjective(Vector3 destination, string reason)
        {
            var move = Move(destination, reason);
            move.IsObjective = true;
            return move;
        }

        public static PlannedAction ShelterMove(Vector3 destination, string reason)
        {
            var move = Move(destination, reason);
            move.IsShelterMove = true;
            return move;
        }

        public static PlannedAction FocusMove(Vector3 destination, string reason)
        {
            var move = Move(destination, reason);
            move.IsFocusMove = true;
            return move;
        }

        /// <summary>유닛이 아닌 구조물 공격. 대상 적이 없는 것이 정상이다.</summary>
        public static PlannedAction AttackStructure(AbilityData ability, DestructibleEntity structure, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Attack,
                Ability = ability,
                Target = new TargetWrapper(structure),
                APCost = apCost,
                Reason = reason,
                Priority = 50,
                IsObjective = true,
                TargetStructure = structure,
                RequiresEnemyOccupancy = false
            };
        }

        /// <summary>장치 조작.</summary>
        public static PlannedAction Interact(InteractionPart interaction, bool maySpendItems, string reason)
        {
            return new PlannedAction
            {
                Type = ActionType.Interact,
                Interaction = interaction,
                MaySpendItems = maySpendItems,
                Target = new TargetWrapper(interaction.Owner),
                APCost = interaction.ActionPointsCost,
                Reason = reason,
                Priority = 50,
                IsObjective = true
            };
        }

        public static PlannedAction Debuff(AbilityData ability, BaseUnitEntity target, string reason, float apCost)
        {
            // ★ v3.7.80: Point 타겟 능력은 계획 단계에서부터 위치 기반으로 생성
            if (CombatAPI.IsPointTargetAbility(ability))
            {
                Log.Engine.Debug($"[PlannedAction] Debuff auto-converted to PositionalDebuff: {ability.Name} (Point-target ability)");
                return PositionalDebuff(ability, target.Position, reason, apCost);
            }

            return new PlannedAction
            {
                Type = ActionType.Debuff,
                Ability = ability,
                Target = new TargetWrapper(target),
                APCost = apCost,
                Reason = reason,
                Priority = 30
            };
        }

        /// <summary>
        /// ★ v3.7.80: 위치 타겟 디버프 (Point AOE 디버프 능력)
        /// </summary>
        public static PlannedAction PositionalDebuff(AbilityData ability, Vector3 position, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Debuff,
                Ability = ability,
                Target = new TargetWrapper(position),
                APCost = apCost,
                Reason = reason,
                Priority = 28  // 일반 Debuff(30)보다 약간 우선
            };
        }

        public static PlannedAction Support(AbilityData ability, BaseUnitEntity target, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Support,
                Ability = ability,
                Target = new TargetWrapper(target),
                APCost = apCost,
                Reason = reason,
                Priority = 15
            };
        }

        /// <summary>
        /// ★ v3.0.21: 위치 타겟 버프 (전방/보조/후방 구역 등)
        /// </summary>
        public static PlannedAction PositionalBuff(AbilityData ability, Vector3 position, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Support,  // Support 타입 재사용 (실행 로직 동일)
                Ability = ability,
                Target = new TargetWrapper(position),
                APCost = apCost,
                Reason = reason,
                Priority = 12  // 일반 Support(15)보다 약간 우선
            };
        }

        /// <summary>
        /// ★ v3.0.81: 위치 타겟 공격 (Death from Above 등 갭클로저)
        /// requiresEnemyOccupancy=false 는 구역 선점형(Overwatch/Veil TurnEnding)·후퇴 대시 전용 —
        /// 적이 없어도 시전이 정상이므로 빈 자리 AoE 게이트에서 제외 (기본 true = 게이트 적용).
        /// </summary>
        public static PlannedAction PositionalAttack(AbilityData ability, Vector3 position, string reason, float apCost, bool requiresEnemyOccupancy = true)
        {
            return new PlannedAction
            {
                Type = ActionType.Attack,
                Ability = ability,
                Target = new TargetWrapper(position),
                APCost = apCost,
                Reason = reason,
                Priority = 25,  // 일반 Attack(50)보다 우선 (갭클로저 → 공격 연계)
                RequiresEnemyOccupancy = requiresEnemyOccupancy
            };
        }

        /// <summary>대상을 두 개 고르는 사역마 명령. 지금도 쓸 수 있는지는 FamiliarCommandCheck 가 다시 본다.</summary>
        public static PlannedAction TwoTargetCommand(
            AbilityData ability, TargetWrapper first, Vector3 second, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Support,
                Ability = ability,
                Target = first,
                AllTargets = new List<TargetWrapper> { first, new TargetWrapper(second) },
                APCost = apCost,
                Reason = reason,
                Priority = 12,
                RequiresEnemyOccupancy = false
            };
        }

        /// <summary>사역마에게 써서 둘레의 유닛에게 퍼뜨리는 능력.</summary>
        public static PlannedAction Relay(AbilityData ability, BaseUnitEntity familiar, bool harmful, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = harmful ? ActionType.Debuff : ActionType.Support,
                Ability = ability,
                Target = new TargetWrapper(familiar),
                APCost = apCost,
                Reason = reason,
                Priority = harmful ? 28 : 12,
                IsFamiliarTarget = true,
                IsRelay = true
            };
        }

        /// <summary>
        /// ★ v3.1.17: 위치 타겟 힐 (AOE 힐 등)
        /// </summary>
        public static PlannedAction PositionalHeal(AbilityData ability, Vector3 position, string reason, float apCost)
        {
            return new PlannedAction
            {
                Type = ActionType.Heal,
                Ability = ability,
                Target = new TargetWrapper(position),
                APCost = apCost,
                Reason = reason,
                Priority = 2  // 일반 Heal(1)보다 약간 후순위
            };
        }

        /// <summary>
        /// ★ v3.9.72: 무기 세트 전환 (0 AP 무료 액션)
        /// </summary>
        public static PlannedAction WeaponSwitch(int targetSetIndex, string reason)
        {
            return new PlannedAction
            {
                Type = ActionType.WeaponSwitch,
                WeaponSetIndex = targetSetIndex,
                APCost = 0,  // 무료!
                Reason = reason,
                Priority = 35  // 공격(50) 전, 이동(20) 후
            };
        }

        public static PlannedAction EndTurn(string reason = "No more actions available")
        {
            return new PlannedAction
            {
                Type = ActionType.EndTurn,
                Reason = reason,
                Priority = 100
            };
        }

        #endregion

        public override string ToString()
        {
            // ★ EndTurn은 별도 처리
            if (Type == ActionType.EndTurn)
            {
                return $"[EndTurn] ({Reason})";
            }

            // Move도 별도 처리
            if (Type == ActionType.Move)
            {
                return $"[Move] -> {MoveDestination?.ToString() ?? "unknown"} ({Reason})";
            }

            // ★ v3.9.72: WeaponSwitch 별도 처리
            if (Type == ActionType.WeaponSwitch)
            {
                return $"[WeaponSwitch] -> Set {WeaponSetIndex} ({Reason})";
            }

            if (Type == ActionType.Interact)
            {
                return $"[Interact] -> {Target?.Entity?.View?.GO?.name} ({Reason})";
            }

            string targetName = Target?.Entity is BaseUnitEntity unit ? unit.CharacterName
                : TargetStructure != null ? "structure" : "point";
            string groupInfo = GroupTag != null ? $" [G:{GroupTag}]" : "";
            return $"[{Type}] {Ability?.Name ?? "?"} -> {targetName}{groupInfo} ({Reason})";
        }
    }

    /// <summary>
    /// 행동 유형
    /// </summary>
    public enum ActionType
    {
        /// <summary>자기 버프</summary>
        Buff,

        /// <summary>이동</summary>
        Move,

        /// <summary>공격</summary>
        Attack,

        /// <summary>재장전</summary>
        Reload,

        /// <summary>힐링 (자신 또는 아군)</summary>
        Heal,

        /// <summary>아군 지원 버프</summary>
        Support,

        /// <summary>적 디버프</summary>
        Debuff,

        /// <summary>특수 능력 (DoT 콤보, 연쇄 등)</summary>
        Special,

        /// <summary>맵의 장치 조작 (스위치, 제어판)</summary>
        Interact,

        /// <summary>★ v3.9.72: 무기 세트 전환 (0 AP)</summary>
        WeaponSwitch,

        /// <summary>턴 종료</summary>
        EndTurn
    }

    /// <summary>
    /// ★ v3.8.86: 그룹 내 액션 실패 시 정책
    /// </summary>
    public enum GroupFailurePolicy
    {
        /// <summary>같은 GroupTag의 나머지 액션 스킵 (기본값)</summary>
        SkipRemainingInGroup = 0,

        /// <summary>그룹 내 다른 액션은 계속 실행</summary>
        ContinueGroup = 1
    }
}
