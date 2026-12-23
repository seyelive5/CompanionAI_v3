using System.Linq;
using Kingmaker;
using Kingmaker.Controllers.TurnBased;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Interfaces;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.PubSubSystem;
using Kingmaker.PubSubSystem.Core;
using Kingmaker.PubSubSystem.Core.Interfaces;
using Kingmaker.RuleSystem.Rules.Damage;   // ★ v3.124.1: RuleDealDamage
using Kingmaker.Mechanics.Entities;        // ★ v3.124.2: AbstractUnitEntity
using CompanionAI_v3.Core;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// ★ v3.0.76: 게임의 턴 이벤트를 직접 구독
    /// AP 기반 추측 대신 게임 이벤트 활용
    /// </summary>
    public class TurnEventHandler : ITurnStartHandler, ITurnEndHandler,
        IInterruptTurnStartHandler, IInterruptTurnEndHandler, ITurnBasedModeHandler, ITurnBasedModeResumeHandler, IGameOverHandler, IDamageHandler, IUnitDeathHandler
    {
        private static TurnEventHandler _instance;
        private bool _isSubscribed = false;

        public static TurnEventHandler Instance => _instance ??= new TurnEventHandler();

        /// <summary>
        /// 이벤트 구독 시작
        /// </summary>
        public void Subscribe()
        {
            if (_isSubscribed) return;

            EventBus.Subscribe(this);
            _isSubscribed = true;
            Log.Engine.Info("[TurnEventHandler] Subscribed to turn events");
        }

        /// <summary>
        /// 이벤트 구독 해제
        /// </summary>
        public void Unsubscribe()
        {
            if (!_isSubscribed) return;

            EventBus.Unsubscribe(this);
            _isSubscribed = false;
            Log.Engine.Info("[TurnEventHandler] Unsubscribed from turn events");
        }

        /// <summary>
        /// ITurnStartHandler - 유닛 턴 시작 시 호출
        /// </summary>
        public void HandleUnitStartTurn(bool isTurnBased)
        {
            if (!isTurnBased) return;
            if (!Main.Enabled) return;

            var unit = EventInvokerExtensions.MechanicEntity as BaseUnitEntity;
            if (unit == null) return;

            // ★ v3.21.6: 함선 AI 위임 — ForceAIControl로 게임 네이티브 AI 활성화
            if (TurnOrchestrator.IsShipAIDelegated(unit))
            {
                TurnOrchestrator.ApplyShipForceAI(unit);
                return;  // CompanionAI는 개입하지 않음, 게임 네이티브 AI가 제어
            }

            // 우리가 제어하는 유닛인지 확인
            if (!TurnOrchestrator.Instance.ShouldControl(unit))
            {
                // ★ v3.82.0: 적/비제어 유닛 턴 → LLM Scorer pre-compute 시도
                // 다음 아군 턴을 위해 LLM 스코어링(가중치)을 미리 계산
                try { Planning.LLM.LLMPreCompute.TryStartPreCompute(); }
                catch (System.Exception ex) { Log.Engine.Error(ex, $"[TurnEventHandler] PreCompute failed"); }
                return;
            }

            Log.Engine.Debug($"[TurnEventHandler] Turn started for {unit.CharacterName}");

            // TurnOrchestrator에 새 턴 시작 알림
            TurnOrchestrator.Instance.OnTurnStart(unit);

            // ★ v3.5.26: 턴 시작 시간 기록 (IsActingEnabled 구현용)
            CustomBehaviourTreePatch.RecordTurnStart(unit.UniqueId);

            // ★ v3.10.0: 디시전 노드 도달 추적 초기화
            CustomBehaviourTreePatch.ClearDecisionNodeTracking(unit.UniqueId);
        }

        /// <summary>
        /// ITurnEndHandler - 유닛 턴 종료 시 호출
        /// </summary>
        public void HandleUnitEndTurn(bool isTurnBased)
        {
            if (!isTurnBased) return;
            if (!Main.Enabled) return;

            var unit = EventInvokerExtensions.MechanicEntity as BaseUnitEntity;
            if (unit == null) return;

            Log.Engine.Debug($"[TurnEventHandler] Turn ended for {unit.CharacterName}");

            // ★ v3.21.6: 함선 ForceAIControl 해제
            TurnOrchestrator.RemoveShipForceAI(unit);

            // ★ v3.10.0: 디시전 노드 도달 여부 진단
            if (TurnOrchestrator.Instance.ShouldControl(unit) &&
                !CustomBehaviourTreePatch.WasDecisionNodeReached(unit.UniqueId))
            {
                Log.Engine.Warn($"[TurnEventHandler] ★ TURN SKIPPED: {unit.CharacterName} — " +
                    $"CompanionAIDecisionNode was NEVER reached this turn! " +
                    $"Possible cause: CanActInTurnBased=false, stun, or tree failure. " +
                    $"CanAct={unit.State?.CanActInTurnBased}, Commands.Empty={unit.Commands?.Empty}");
            }

            // TurnOrchestrator에 턴 종료 알림
            TurnOrchestrator.Instance.OnTurnEnd(unit);

            ClearTurnPresentation(unit);
        }

        /// <summary>
        /// IInterruptTurnStartHandler - 추가 턴 시작. 이때 게임은 ITurnStartHandler 를 부르지 않는다.
        /// </summary>
        public void HandleUnitStartInterruptTurn(InterruptionData interruptionData)
        {
            if (!Main.Enabled) return;

            var unit = EventInvokerExtensions.MechanicEntity as BaseUnitEntity;
            if (unit == null || TurnOrchestrator.IsShipAIDelegated(unit)) return;
            if (!TurnOrchestrator.Instance.ShouldControl(unit)) return;

            TurnOrchestrator.Instance.OnInterruptTurnStart(unit);
            CustomBehaviourTreePatch.RecordTurnStart(unit.UniqueId);
            CustomBehaviourTreePatch.ClearDecisionNodeTracking(unit.UniqueId);
        }

        /// <summary>
        /// IInterruptTurnEndHandler - 추가 턴 종료. 이때 게임은 ITurnEndHandler 를 부르지 않는다.
        /// </summary>
        public void HandleUnitEndInterruptTurn()
        {
            if (!Main.Enabled) return;

            var unit = EventInvokerExtensions.MechanicEntity as BaseUnitEntity;
            if (unit == null || TurnOrchestrator.IsShipAIDelegated(unit)) return;

            // 조종하지 않는 유닛의 추가 턴이라도, 중단됐던 우리 유닛의 계획은 다시 세워야 한다.
            TurnOrchestrator.Instance.OnInterruptTurnEnd(unit);
            if (TurnOrchestrator.Instance.ShouldControl(unit)) ClearTurnPresentation(unit);
        }

        private static void ClearTurnPresentation(BaseUnitEntity unit)
        {
            Diagnostics.TacticalNarrator.OnTurnEnd();
            UI.LLMCombatPanel.Hide();
            UI.LLMVisualOverlay.Clear();
            CustomBehaviourTreePatch.ClearTurnStart(unit.UniqueId);
        }

        /// <summary>
        /// ITurnBasedModeHandler - 턴제 모드 전환 시 호출
        /// </summary>
        public void HandleTurnBasedModeSwitched(bool isTurnBased)
        {
            if (!Main.Enabled) return;

            if (!isTurnBased)
            {
                EndCombat(OutcomeOfFinishedCombat());
            }
            else
            {
                Log.Engine.Info("[TurnEventHandler] Combat started");
                PrepareCombat();
            }
        }

        /// <summary>
        /// IGameOverHandler - 게임 오버. 턴제 모드는 그 뒤 저장을 불러올 때에야 꺼지므로 패배는 여기서 기록한다.
        /// </summary>
        public void HandleGameOver(Player.GameOverReasonType reason)
        {
            if (!Main.Enabled || !TeamBlackboard.Instance.IsCombatActive) return;
            EndCombat(reason == Player.GameOverReasonType.Won ? CombatOutcome.Victory : CombatOutcome.Defeat);
        }

        /// <summary>턴제 모드는 전투를 마쳤을 때뿐 아니라 저장을 불러오거나 메뉴로 나갈 때도 꺼진다.</summary>
        private static CombatOutcome OutcomeOfFinishedCombat()
        {
            if (Game.Instance?.Player?.GameOverReason != null) return CombatOutcome.Defeat;
            return LoadingProcess.Instance.IsLoadingInProcess ? CombatOutcome.Aborted : CombatOutcome.Victory;
        }

        private static void EndCombat(CombatOutcome outcome)
        {
            // 승리 환호 — OnCombatEnd() 가 대사 상태를 비우기 전에
            if (outcome == CombatOutcome.Victory) AnnounceVictory();

            TurnOrchestrator.Instance.OnCombatEnd(outcome);
            Diagnostics.TacticalNarrator.OnCombatEnd();
            UI.LLMCombatPanel.Reset();
            UI.LLMVisualOverlay.Clear();   // 마지막 유닛의 턴 도중에 끝나면 턴 종료 정리가 오지 않는다
            CombatAPI.ClearPatternCache();
            BattlefieldGrid.Instance.Clear();
            MovementAPI.ClearApproachPathCache();
            Planning.LLM.LLMScorer.Reset();   // 점수를 매기던 중에 끝난 경우의 잠금 해제
        }

        private static void AnnounceVictory()
        {
            try
            {
                var party = Game.Instance?.Player?.PartyAndPets;
                if (party == null) return;

                var conscious = new System.Collections.Generic.List<BaseUnitEntity>();
                foreach (var u in party)
                    if (u?.LifeState?.IsConscious == true) conscious.Add(u);
                if (conscious.Count > 0) CompanionDialogue.AnnounceVictory(conscious);
            }
            catch (System.Exception ex)
            {
                Log.Engine.Error(ex, $"[TurnEventHandler] Victory bark error");
            }
        }

        /// <summary>
        /// ITurnBasedModeResumeHandler - 전투 중 저장을 불러오면 게임은 "전투 시작" 대신 이것만 보낸다.
        /// 컷신 등으로 턴 컨트롤러가 다시 켜질 때도 오므로 이미 진행 중인 전투의 기록은 지우지 않는다.
        /// </summary>
        public void HandleTurnBasedModeResumed()
        {
            if (!Main.Enabled || TeamBlackboard.Instance.IsCombatActive) return;

            Log.Engine.Info("[TurnEventHandler] Combat resumed from a save");
            PrepareCombat();
        }

        private static void PrepareCombat()
        {
            // ★ v3.111.19 Phase D.5: Defense-in-depth — combat end cleanup이 누락되는 경로
            //   (게임 crash, save/load, 비정상 종료 등)에서 stale cache 방지.
            //   정상 흐름에서는 OnCombatEnd → ClearPool에서 이미 Clear됨.
            EnemyMoveCache.Clear();

            // ★ v3.82.0: LLM Scorer Cache + Pre-compute 초기화
            Planning.LLM.LLMScorerCache.Clear();
            Planning.LLM.LLMPreCompute.Clear();

            // ★ v3.2.10: TeamBlackboard 초기화
            TeamBlackboard.Instance.InitializeCombat();
            ObjectiveScanner.Reset();

            // ★ v3.7.62: BattlefieldGrid 초기화 - 전장 맵 구조 캐싱
            try
            {
                var allUnits = Game.Instance?.TurnController?.AllUnits?
                    .OfType<BaseUnitEntity>()
                    .ToList() ?? new System.Collections.Generic.List<BaseUnitEntity>();
                BattlefieldGrid.Instance.InitializeFromCombat(allUnits);
            }
            catch (System.Exception ex)
            {
                Log.Engine.Error($"[TurnEventHandler] BattlefieldGrid init failed: {ex.Message}");
            }
        }

        /// <summary>
        /// ★ v3.124.1: 실제 피해 집계 — TeamBlackboard.DamageRatio 의 입력.
        ///
        /// v3.5.00 부터 RecordDamageTaken() 은 **호출처가 0곳**이었다. 받은 피해가 항상 0 이라
        /// DamageRatio = dealt/(dealt+1) 로 첫 공격 직후 ~0.99 에 고정됐다 — 즉 신뢰도 가중치 10%가
        /// 상수 +0.099 로 굳어 있었다(변수가 아니라 죽은 입력).
        ///
        /// 가한 피해도 여기서 집계한다. 이전에는 ActionExecutor 가 공격 **실행 시점**에
        /// EstimateDamage() 추정치를 넣어 빗나간 공격까지 가한 피해로 셌다.
        /// </summary>
        public void HandleDamageDealt(RuleDealDamage dealDamage)
        {
            if (!Main.Enabled) return;
            if (dealDamage == null) return;

            try
            {
                int damage = dealDamage.Result;
                if (damage <= 0) return;

                var target = dealDamage.Target as BaseUnitEntity;
                if (target == null) return;

                // 아군 피격이 우선 판정 — 자해(AbilityResourceWounds)와 오사도 "받은 피해"다.
                // 이 순서가 아니면 아군을 맞힌 AoE 가 전과로 잡힌다.
                if (target.IsPlayerFaction)
                {
                    TeamBlackboard.Instance.RecordDamageTaken(damage);
                    return;
                }

                var initiator = dealDamage.Initiator as BaseUnitEntity;
                if (initiator != null && initiator.IsPlayerFaction)
                    TeamBlackboard.Instance.RecordDamageDealt(damage);
            }
            catch (System.Exception ex)
            {
                Log.Engine.Error(ex, $"[TurnEventHandler] HandleDamageDealt failed");
            }
        }

        /// <summary>
        /// ★ v3.124.2: 킬 집계 — TeamBlackboard.KillMomentum 의 입력.
        ///
        /// 이전에는 ActionExecutor.CheckForKills() 가 자신이 때린 대상 스냅샷만 검사했다.
        /// 그래서 (a) 수동 조종 아군이 잡은 적, (b) DoT·오버워치·지형 피해로 죽은 적이 전부 빠졌다.
        /// 부분 AI 파티(EnableCustomAI 기본 false)에서는 대부분의 킬이 누락돼
        /// 신뢰도 가중치 15% 가 구조적으로 과소 계상됐다 — RecordDamageTaken 과 같은 유형의 결함.
        /// </summary>
        public void HandleUnitDeath(AbstractUnitEntity unitEntity)
        {
            if (!Main.Enabled) return;

            try
            {
                // 전투 중에만 집계. Clear()/InitializeCombat() 가 라운드 상태를 관리하므로
                // 전투 밖 사망(스크립트 연출 등)이 모멘텀을 오염시키지 않게 한다.
                if (!TeamBlackboard.Instance.IsCombatActive) return;

                var unit = unitEntity as BaseUnitEntity;
                if (unit == null) return;
                if (unit.IsPlayerFaction) return;   // 아군 사망은 킬이 아니다

                TeamBlackboard.Instance.RecordKill(unit);
            }
            catch (System.Exception ex)
            {
                Log.Engine.Error(ex, $"[TurnEventHandler] HandleUnitDeath failed");
            }
        }

    }
}
