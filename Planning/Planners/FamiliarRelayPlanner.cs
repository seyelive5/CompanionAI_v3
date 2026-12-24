using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Enums;
using Kingmaker.UnitLogic.Abilities;
using UnityEngine;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.Core;
using CompanionAI_v3.Data;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 까마귀와 서보스컬 무리. 주인의 능력을 사역마에게 써서 둘레 4칸에 퍼뜨린다.
    /// 아군에게 줄 것은 아군 곁에서, 적에게 줄 것은 적 곁에서 써야 하므로 재배치 앞뒤로 나누어 계획한다.
    /// </summary>
    public static class FamiliarRelayPlanner
    {
        private const float EffectTiles = FamiliarPositioner.EFFECT_RADIUS_TILES;
        private const float WoundedPercent = 70f;
        private const int MedicaeMinWounded = 2;
        private const int StabilizeMinAllies = 2;
        private const int EvilEyeMinEnemies = 2;
        private const int EmbraceMinEnemies = 2;

        private const string PrioritySignalBuff = "8fc3cb3f332c446a99aed593be340f78";
        private const string MedicaeSignalBuff = "9ac7219d156c4f00b9e32639b023e4be";
        private const string ProvokeSignalBuff = "2b231dde9f834211822251cfa4bf644a";

        private sealed class Relay
        {
            public AbilityData Ability;
            public bool Harmful;
            public int Receivers;
            public float Value;
        }

        public static void Plan(FamiliarPlanContext ctx)
        {
            var abilities = CollectRelayable(ctx);
            var optimal = ctx.Situation.NeedsFamiliarRelocate ? ctx.Situation.OptimalFamiliarPosition : null;
            bool towardEnemies = optimal != null && !optimal.IsBuffPhase;

            // 적 쪽으로 보낼 때는 아군에게 줄 것을 먼저 퍼뜨린다. 아군 쪽으로 갈 때는 도착한 뒤에 퍼뜨린다.
            if (towardEnemies) PlanHelpful(ctx, abilities);
            // 이번 턴에 아군에게 퍼뜨렸다면 적진으로 떠나지 않는다. 다음 턴에 주인이 닿지 않는 곳에 있게 된다.
            bool helped = ctx.RelayedGuids.Count > 0 || HelpedThisTurn();
            if (optimal != null && !(towardEnemies && helped)) TryRelocate(ctx, optimal);
            if (!towardEnemies) PlanHelpful(ctx, abilities);

            PlanHarmful(ctx, abilities);

            if (ctx.Situation.FamiliarType == PetType.Raven) PlanRavenAttacks(ctx);
            else PlanSignal(ctx);
        }

        #region 중계

        private static bool HelpedThisTurn()
            => TurnOrchestrator.Instance?.GetCurrentTurnState()?.HasExecuted(a => a.IsRelay && a.Type == ActionType.Support) == true;

        private static List<AbilityData> CollectRelayable(FamiliarPlanContext ctx)
        {
            var result = new List<AbilityData>();
            var seen = new HashSet<string>();
            var situation = ctx.Situation;
            foreach (var list in new[]
                     {
                         situation.AvailableBuffs, situation.AvailableDebuffs, situation.AvailableAttacks,
                         situation.AvailableHeals, situation.AvailableSpecialAbilities
                     })
            {
                foreach (var ability in list)
                {
                    if (IsReservedForOtherPhase(ability) || !seen.Add(Guid(ability))) continue;
                    if (FamiliarRelay.CanRelay(ability, ctx.Pet)) result.Add(ability);
                }
            }
            return result;
        }

        private static bool IsReservedForOtherPhase(AbilityData ability)
        {
            switch (AbilityDatabase.GetTiming(ability))
            {
                case AbilityTiming.HeroicAct:
                case AbilityTiming.DesperateMeasure:
                case AbilityTiming.TurnEnding:
                    return true;
                default:
                    return false;
            }
        }

        private static void PlanHelpful(FamiliarPlanContext ctx, List<AbilityData> abilities)
        {
            foreach (var relay in Evaluate(ctx, abilities, harmful: false))
            {
                if (ctx.IsSpent(relay.Ability) || !ctx.CanAfford(relay.Ability, ctx.AttackReserve)) continue;
                AddRelay(ctx, relay, $"Relay {relay.Ability.Name} to {relay.Receivers} allies");
            }
        }

        private static void PlanHarmful(FamiliarPlanContext ctx, List<AbilityData> abilities)
        {
            var relays = Evaluate(ctx, abilities, harmful: true);
            if (relays.Count == 0) return;

            // 까마귀의 고급 추적은 중계할 때마다 적 하나를 묶으므로 두 번 이상 중계할 수 있을 때만 값을 한다.
            var tracking = ctx.Situation.FamiliarType == PetType.Raven ? ctx.Find(FamiliarCommand.AdvancedTracking) : null;
            var first = new List<AbilityData> { relays[0].Ability };
            var second = relays.Find(r => r != relays[0] && !CombatAPI.IsSpentAfter(first, r.Ability));
            if (tracking != null && second != null)
            {
                float needed = ctx.CostOf(relays[0].Ability) + ctx.CostOf(second.Ability);
                if (ctx.CanAfford(tracking, needed)) ctx.Command(tracking, "Immobilise an enemy with every relay");
            }

            foreach (var relay in relays)
            {
                if (ctx.IsSpent(relay.Ability) || !ctx.CanAfford(relay.Ability)) continue;
                AddRelay(ctx, relay, $"Relay {relay.Ability.Name} to {relay.Receivers} enemies");
            }
        }

        /// <summary>사역마의 예상 위치에서 실제로 도움이 되는 중계를 값어치 순으로.</summary>
        private static List<Relay> Evaluate(FamiliarPlanContext ctx, List<AbilityData> abilities, bool harmful)
        {
            var relays = new List<Relay>();
            foreach (var ability in abilities)
            {
                if (ctx.RelayedGuids.Contains(Guid(ability)) || FamiliarRelay.IsHarmful(ability) != harmful) continue;

                int receivers = CountReceivers(ctx, ability, harmful);
                if (receivers == 0 || ctx.IsSpent(ability) || !CanCastOnPet(ctx, ability)) continue;

                float cost = Mathf.Max(0.5f, ctx.CostOf(ability));
                float weight = AbilityFacts.Of(ability).HasAny(AbilityFact.EnemyDamage | AbilityFact.AllyTurn) ? 2f : 1f;
                relays.Add(new Relay { Ability = ability, Harmful = harmful, Receivers = receivers, Value = receivers * weight / cost });
            }
            relays.Sort((a, b) => b.Value.CompareTo(a.Value));
            return relays;
        }

        /// <summary>새로 이득을 보는 유닛 수. 해로운 능력이 아군에게도 간다면 0 으로 친다.</summary>
        private static int CountReceivers(FamiliarPlanContext ctx, AbilityData ability, bool harmful)
        {
            var facts = AbilityFacts.Of(ability);
            int receivers = 0;
            var targets = FamiliarRelay.GetTargets(ability, ctx.Pet, ctx.PetPosition);
            if (harmful && LifeLink.RelayEndangers(ability, targets, ctx.PetPosition)) return 0;
            foreach (var unit in targets)
            {
                bool enemy = ctx.Master.IsEnemy(unit);
                if (harmful)
                {
                    if (!enemy) return 0;
                    if (IsHarmed(ctx, ability, facts, unit)) receivers++;
                }
                else if (!enemy && IsHelped(ability, facts, unit)) receivers++;
            }
            return receivers;
        }

        private static bool IsHarmed(FamiliarPlanContext ctx, AbilityData ability, AbilityFacts facts, BaseUnitEntity unit)
            => facts.Has(AbilityFact.EnemyDamage)
                ? !CombatAPI.IsWastedOn(ability, unit, ctx.Master)
                : !AllyStateCache.HasBuff(unit, ability);

        private static bool IsHelped(AbilityData ability, AbilityFacts facts, BaseUnitEntity unit)
        {
            if (FamiliarAPI.IsFamiliar(unit)) return false;
            if (facts.Has(AbilityFact.AllyHeal) && !facts.Has(AbilityFact.AllyBuff)) return CombatCache.GetHPPercent(unit) < WoundedPercent;
            return !AllyStateCache.HasBuff(unit, ability);
        }

        private static bool CanCastOnPet(FamiliarPlanContext ctx, AbilityData ability)
            => ctx.PetPosition == ctx.Pet.Position
                ? ctx.CanUseOn(ability, ctx.Pet)
                : FamiliarRelay.CanReach(ability, ctx.Master, ctx.MasterPosition, ctx.Pet, ctx.PetPosition);

        private static void AddRelay(FamiliarPlanContext ctx, Relay relay, string reason)
        {
            ctx.Add(PlannedAction.Relay(relay.Ability, ctx.Pet, relay.Harmful, reason, ctx.CostOf(relay.Ability)));
            ctx.RelayedGuids.Add(Guid(relay.Ability));
        }

        private static string Guid(AbilityData ability) => ability.Blueprint.AssetGuid.ToString();

        #endregion

        #region 재배치

        private static void TryRelocate(FamiliarPlanContext ctx, FamiliarPositioner.PositionScore optimal)
        {
            var relocate = ctx.Find(FamiliarCommand.Relocate);
            if (relocate == null) return;

            // 자리를 고르는 것은 사역마의 지원 능력이므로 그 능력의 규칙으로 확인한다.
            var move = relocate.InitialTargetAbility;
            if (!CombatAPI.CanUseAbilityOnPoint(move, optimal.Position, out string reason))
            {
                if (Main.IsDebugEnabled) Log.Planning.Debug($"[{ctx.RoleName}] Familiar relocate blocked: {reason}");
                return;
            }

            ctx.Add(PlannedAction.PositionalBuff(relocate, optimal.Position,
                $"Relocate ({optimal.AlliesInRange} allies, {optimal.EnemiesInRange} enemies in range)",
                ctx.CostOf(relocate)));
            ctx.PetPosition = optimal.Position;
        }

        #endregion

        #region 까마귀 명령

        private static void PlanRavenAttacks(FamiliarPlanContext ctx)
        {
            TryRepeatRelay(ctx);

            var discharge = ctx.Find(FamiliarCommand.PurificationDischarge);
            int enemies = ctx.CountEnemiesNearPet(EffectTiles);
            bool mayStrike = !FamiliarCommandCheck.EndangersWard(ctx.Pet, ctx.PetPosition, EffectTiles);
            if (discharge != null && enemies > 0 && mayStrike) ctx.Command(discharge, $"Discharge into {Mathf.Min(enemies, 3)} enemies");

            var evilEye = ctx.Find(FamiliarCommand.EvilEye);
            if (evilEye != null && mayStrike && enemies >= EvilEyeMinEnemies) ctx.Command(evilEye, $"Evil eye on {enemies} enemies");

            // 아군과 까마귀 자신도 다치고 피해가 휘말린 수에 비례하므로 적만 여럿 있을 때 쓴다.
            var embrace = ctx.Find(FamiliarCommand.ImmateriumEmbrace, ctx.AttackReserve);
            if (embrace != null && mayStrike && enemies >= EmbraceMinEnemies && ctx.CountAlliesNearPet(EffectTiles) == 0
                && !IsMasterNearPet(ctx) && CombatCache.GetHPPercent(ctx.Pet) >= 50f)
                ctx.Command(embrace, $"Warp embrace on {enemies} enemies");
        }

        /// <summary>'순환의 완성' 은 마지막으로 중계한 능력을 지금 까마귀 둘레에 다시 건다.</summary>
        private static void TryRepeatRelay(FamiliarPlanContext ctx)
        {
            var repeat = ctx.Find(FamiliarCommand.RepeatRelay);
            if (repeat == null) return;

            var last = ctx.RelayedGuids.Count > 0
                ? CollectionHelper.FirstOrDefault(Reversed(ctx.Actions), a => a.IsRelay)?.Ability
                : FamiliarRelay.GetLastRelayed(ctx.Master);
            if (!FamiliarRelay.IsRelayable(last)) return;
            if (ctx.RelayedGuids.Count == 0 && !CombatAPI.IsAbilityAvailable(repeat, out _)) return;

            // 이미 걸린 강화·약화를 또 거는 것은 헛일이다. 이번 계획에서 방금 건 것이면 피해를 주는 능력만 되풀이한다.
            bool damages = AbilityFacts.Of(last).Has(AbilityFact.EnemyDamage);
            if (ctx.RelayedGuids.Count > 0 && !damages) return;

            int receivers = CountReceivers(ctx, last, FamiliarRelay.IsHarmful(last));
            if (receivers == 0) return;
            ctx.Command(repeat, $"Repeat {last.Name} on {receivers} units");
        }

        public static void PlanRavenLeftover(FamiliarPlanContext ctx)
        {
            var stabilize = ctx.Find(FamiliarCommand.Stabilize);
            if (stabilize == null || !ctx.Situation.HasLivingEnemies) return;

            int allies = ctx.CountAlliesNearPet(EffectTiles) + (IsMasterNearPet(ctx) ? 1 : 0);
            if (allies >= StabilizeMinAllies) ctx.Command(stabilize, $"Shield {allies} allies");
        }

        private static bool IsMasterNearPet(FamiliarPlanContext ctx)
            => CombatAPI.MetersToTiles(Vector3.Distance(ctx.PetPosition, ctx.MasterPosition)) <= EffectTiles;

        private static List<PlannedAction> Reversed(List<PlannedAction> actions)
        {
            var reversed = new List<PlannedAction>(actions);
            reversed.Reverse();
            return reversed;
        }

        #endregion

        #region 서보스컬 신호

        /// <summary>신호는 계속 유지되고 보통 하나만 켤 수 있다. 다친 아군이 여럿이면 치료, 아니면 적을 흩뜨리는 신호.</summary>
        private static void PlanSignal(FamiliarPlanContext ctx)
        {
            int wounded = ctx.CountAlliesNearPet(EffectTiles, a => CombatCache.GetHPPercent(a) < WoundedPercent);
            if (IsMasterNearPet(ctx) && CombatCache.GetHPPercent(ctx.Master) < WoundedPercent) wounded++;

            var medicae = ctx.Find(FamiliarCommand.MedicaeSignal);
            if (medicae != null && wounded >= MedicaeMinWounded && !CombatAPI.HasBuff(ctx.Pet, MedicaeSignalBuff))
            {
                TryTracking(ctx, medicae);
                ctx.Command(medicae, $"Heal {wounded} wounded allies each turn");
                return;
            }

            if (CombatAPI.HasBuff(ctx.Pet, MedicaeSignalBuff) && wounded > 0) return;
            if (CombatAPI.HasBuff(ctx.Pet, PrioritySignalBuff) || CombatAPI.HasBuff(ctx.Pet, ProvokeSignalBuff)) return;

            int enemies = ctx.CountEnemiesNearPet(EffectTiles);
            if (enemies == 0) return;

            // 도발 신호는 적이 '가장 가까운 생물' 을 치게 하므로 적끼리 몰려 있고 아군이 끼어 있지 않을 때만 이득이다.
            var provoke = ctx.Find(FamiliarCommand.ProvokeSignal);
            bool enemiesOnly = ctx.CountAlliesNearPet(EffectTiles) == 0 && !IsMasterNearPet(ctx);
            if (provoke != null && enemies >= 2 && enemiesOnly) ctx.Command(provoke, $"Provoke {enemies} enemies into each other");
            else
            {
                var priority = ctx.Find(FamiliarCommand.PrioritySignal, ctx.AttackReserve);
                if (priority != null) ctx.Command(priority, $"Draw {enemies} enemies to the swarm");
            }
        }

        /// <summary>서보스컬의 고급 추적은 신호를 바꿔도 앞의 신호가 한 라운드 더 이어지게 한다.</summary>
        private static void TryTracking(FamiliarPlanContext ctx, AbilityData signal)
        {
            bool replaces = CombatAPI.HasBuff(ctx.Pet, PrioritySignalBuff) || CombatAPI.HasBuff(ctx.Pet, ProvokeSignalBuff);
            if (!replaces) return;
            var tracking = ctx.FindLeadIn(FamiliarCommand.AdvancedTracking, signal);
            if (tracking != null) ctx.Command(tracking, "Keep the current signal for one more round");
        }

        #endregion
    }
}
