using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.ElementsSystem;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.Settings;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Mechanics.Damage;
using Kingmaker.Utility;
using Kingmaker.Utility.StatefulRandom;
using UnityEngine;
using CompanionAI_v3.Data;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 두목이 맞을 때마다 그 피해의 일부를 우리가 지켜야 할 인물이 함께 입는 전투 (Lucius 와 Stella).
    /// 그 인물이 쓰러지면 게임이 끝난다. 비율은 의식을 돕는 적이 하나 죽을 때마다 줄어든다.
    /// 지속 피해는 전해지지 않고, 인물의 보호막은 한 겹이 한 대를 통째로 막는다.
    /// 인물은 전투 동안 중립이라 아군을 피하는 검사에 잡히지 않으므로, 직접 맞는 경우도 여기서 본다.
    /// </summary>
    public static class LifeLink
    {
        private const string LinkBuff = "022207b8df7b46d2a7d3a319514c161e";
        private const string WardMark = "477a55c1227c42fd939f07f010d68734";
        private const string WardShield = "95606cabe2634006a09c89aaab46643d";
        /// <summary>이 약화에 걸린 공격자의 피해는 전해지지 않는다.</summary>
        private const string SilencedLink = "1e4f0d864dd34435aaa24f80fe501a11";
        private const int PercentPerRank = 9;

        private static int _frame = -1;
        private static BaseUnitEntity _boss;
        private static BaseUnitEntity _ward;
        private static int _rank;
        private static int _shields;
        private static readonly Dictionary<AbilityData, Strike> _strikes = new Dictionary<AbilityData, Strike>();

        private static readonly List<BaseUnitEntity> _fighters = new List<BaseUnitEntity>();

        /// <summary>능력을 한 번 썼을 때 인물이 겪을 수 있는 가장 나쁜 일. 같은 프레임 안에서는 한 번만 구한다.</summary>
        private sealed class Strike
        {
            /// <summary>한 대상을 때리는 횟수.</summary>
            public int Hits;
            /// <summary>두목이 한 대 맞을 때 전해지는 피해.</summary>
            public int Shared;
            /// <summary>한 번 쓸 때 전해지는 피해의 합이 이보다 클 수 없다.</summary>
            public int Limit = int.MaxValue;
            /// <summary>피해를 미리 알 수 없는가. 두목에게 닿으면 쓰러질 수 있다고 본다.</summary>
            public bool IsUnmeasured;
            /// <summary>고른 대상 말고도 둘레나 표식을 따라 옮겨 다니며 때려 누가 맞을지 알 수 없는가.</summary>
            public bool Scatters;
            /// <summary>
            /// 닿으면 인물도 직접 다치는가. 그 피해는 재지 않고 언제나 피한다. 보호막이 남아 있는 동안에는
            /// 게임의 예측이 0 이라 잴 수 없고, 보호막을 벗기는 것만으로도 다음에 전해질 피해를 막지 못하게 된다.
            /// </summary>
            public bool HurtsWard;

            /// <summary>두목이 이 공격을 times 번 맞을 때 전해지는 피해. 보호막 한 겹이 한 대를 막는다.</summary>
            public int GetHarm(int times = 1)
            {
                if (IsUnmeasured && times > 0) return int.MaxValue;
                long harm = Math.Max(0, (long)Hits * times - _shields) * Shared;
                return (int)Math.Min(harm, Math.Min((long)Limit * times, int.MaxValue));
            }
        }

        /// <summary>지켜야 할 인물. 그런 전투가 아니면 null.</summary>
        public static BaseUnitEntity Ward
        {
            get
            {
                Refresh();
                return _ward;
            }
        }

        /// <summary>target 을 겨눈 이 공격이 인물을 직접 맞히거나, 가장 크게 들어갔을 때 두목을 거쳐 쓰러뜨릴 수 있는가.</summary>
        /// <param name="fromNode">쏠 자리. null 이면 지금 자리.</param>
        public static bool Endangers(AbilityData ability, TargetWrapper target, CustomGridNodeBase fromNode = null)
        {
            Refresh();
            if (_boss == null || target == null || !(ability?.Caster is BaseUnitEntity caster) || !caster.IsEnemy(_boss)) return false;
            // 사역마 명령은 주인이 아니라 사역마의 자리에서 일어나므로 FamiliarCommandCheck 가 본다.
            if (AbilityFacts.Of(ability).Has(AbilityFact.PetCommand)) return false;
            return Endangers(ability, caster, new[] { target }, fromNode?.Vector3Position ?? caster.Position);
        }

        /// <summary>사역마가 둘레의 유닛 모두에게 퍼뜨리는 능력. from 은 사역마의 자리다.</summary>
        public static bool RelayEndangers(AbilityData ability, List<BaseUnitEntity> receivers, Vector3 from)
        {
            Refresh();
            if (_boss == null || !(ability?.Caster is BaseUnitEntity caster) || !caster.IsEnemy(_boss)) return false;
            return Endangers(ability, caster, receivers.ConvertAll(r => new TargetWrapper(r)), from);
        }

        private static bool Endangers(AbilityData ability, BaseUnitEntity caster, IReadOnlyCollection<TargetWrapper> targets, Vector3 from)
        {
            var strike = GetStrike(ability);
            if (strike.Scatters) return true;
            if (strike.HurtsWard && targets.Any(t => Reaches(_ward, ability, t, caster, from))) return true;
            // 닿는지 따지는 일이 더 무거우므로 피해부터 본다.
            return IsLethal(strike, targets.Count) && IsLethal(strike, targets.Count(t => Reaches(_boss, ability, t, caster, from)));
        }

        private static bool IsLethal(Strike strike, int times) => strike.GetHarm(times) >= _ward.Health.HitPointsLeft;

        /// <summary>
        /// 광역 공격의 범위에 이 유닛이 들어가면 안 되는가. 지켜야 할 인물 자신이거나, 맞으면 그 인물이 쓰러질 수 있는 두목이다.
        /// </summary>
        public static bool MustNotHit(AbilityData ability, BaseUnitEntity unit)
        {
            Refresh();
            if (_boss == null) return false;
            if (unit != _ward && unit != _boss) return false;
            var strike = GetStrike(ability);
            return strike.Scatters || (unit == _ward ? strike.HurtsWard : IsLethal(strike, 1));
        }

        /// <summary>
        /// 얼마나 아플지 미리 잴 수 없는 공격(걸으며 때리기, 사역마의 광역 명령)이 건드리면 안 되는 유닛. 그런 전투가 아니면 비어 있다.
        /// </summary>
        public static List<BaseUnitEntity> GetUntouchables(BaseUnitEntity attacker)
        {
            Refresh();
            var units = new List<BaseUnitEntity>();
            if (_boss == null || !attacker.IsEnemy(_boss)) return units;
            units.Add(_ward);
            if (CombatAPI.GetBuffRank(attacker, SilencedLink) == 0) units.Add(_boss);
            return units;
        }

        /// <summary>이 공격으로 unit 을 때리면 지켜야 할 인물이 남은 체력의 얼마를 잃을 수 있는가 (0~1).</summary>
        public static float GetBacklashRatio(AbilityData ability, BaseUnitEntity unit)
        {
            Refresh();
            if (_boss == null || unit != _boss || ability == null) return 0f;
            return Mathf.Clamp01(GetStrike(ability).GetHarm() / (float)Mathf.Max(1, _ward.Health.HitPointsLeft));
        }

        private static void Refresh()
        {
            if (_frame == Time.frameCount) return;
            _frame = Time.frameCount;
            _boss = _ward = null;
            _strikes.Clear();
            _fighters.Clear();

            try
            {
                if (Game.Instance.TurnController.TurnBasedModeActive) FindLink();
            }
            catch (Exception ex)
            {
                _boss = _ward = null;
                Log.Engine.Error(ex, "[LifeLink] Failed to read the fight");
            }
        }

        private static void FindLink()
        {
            BaseUnitEntity boss = null, ward = null;
            foreach (var unit in Game.Instance.State.AllBaseUnits)
            {
                if (!unit.IsInCombat || !unit.IsConscious) continue;
                _fighters.Add(unit);
                int rank = CombatAPI.GetBuffRank(unit, LinkBuff);
                if (rank > 0)
                {
                    boss = unit;
                    _rank = rank;
                }
                else if (CombatAPI.GetBuffRank(unit, WardMark) > 0) ward = unit;
            }
            if (boss == null || ward == null) return;

            _boss = boss;
            _ward = ward;
            _shields = CombatAPI.GetBuffRank(ward, WardShield);
        }

        private static Strike GetStrike(AbilityData ability)
        {
            if (!_strikes.TryGetValue(ability, out var strike)) _strikes[ability] = strike = MeasureStrike(ability);
            return strike;
        }

        private static Strike MeasureStrike(AbilityData ability)
        {
            var strike = new Strike();
            var facts = AbilityFacts.Of(ability);
            if (!(ability.Caster is BaseUnitEntity caster) || !facts.HasAny(AbilityFact.EnemyDamage | AbilityFact.EnemyDot)) return strike;

            bool silenced = CombatAPI.GetBuffRank(caster, SilencedLink) > 0;
            strike.HurtsWard = !CombatAPI.HitsOnlyEnemies(ability);
            strike.Scatters = (strike.HurtsWard || !silenced) && StrayingAttacks.Contains(ability);
            if (strike.Scatters || silenced || !facts.Has(AbilityFact.EnemyDamage)) return strike;

            int largest = GetLargestHit(ability, caster);
            strike.IsUnmeasured = largest <= 0;
            if (strike.IsUnmeasured) return strike;

            int shared = largest * _rank * PercentPerRank / 100;
            if (shared > 0) strike.Shared = ApplyWardDefences(shared);

            // 무기가 때릴 때 따로 들어가는 추가 피해도 하나하나가 보호막을 벗긴다.
            int extra = CountDamages(ability.Blueprint.ElementsArray);
            if (facts.Has(AbilityFact.WeaponDamage))
            {
                int onHit = ability.AdditionalEffects.Sum(effect => CountDamages(effect?.OnHitActions?.Actions));
                strike.Hits = CountHits(ability, caster) * (1 + onHit) + extra;
                return strike;
            }
            // 무기가 아닌 공격의 예측은 모든 피해를 더한 값이다.
            strike.Hits = Math.Max(1, extra);
            strike.Limit = strike.Shared;
            return strike;
        }

        private static int CountDamages(IEnumerable<Element> elements) => elements?.Count(e => e is ContextActionDealDamage) ?? 0;

        /// <summary>한 대상을 때리는 횟수. 여러 번 베는 능력의 횟수는 시전 맥락 안에서만 읽을 수 있다.</summary>
        private static int CountHits(AbilityData ability, BaseUnitEntity caster)
        {
            try
            {
                if (IsFlurry(ability)) return GetFlurryHits(ability);
                var dance = ability.Blueprint.GetComponent<AbilityCustomBladeDance>();
                if (dance != null) return Math.Max(1, dance.RateOfAttack.Calculate(ability.CreateExecutionContext(caster)));
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[LifeLink] Hit count failed for {ability.Name}");
            }
            if (CombatAPI.IsBurstAttack(ability)) return Math.Max(1, ability.BurstAttacksCount);
            if (ability.Weapon != null || !AbilityFacts.Of(ability).Has(AbilityFact.WeaponDamage)) return 1;

            // 무기의 첫 공격을 대신 쏘는 능력은 그 공격의 타수, 든 무기로 직접 때리는 능력은 쓰는 무기의 수.
            var delivered = CombatAPI.FindDeliveredWeaponAttack(ability, caster);
            return delivered != null ? CountHits(delivered, caster) : Math.Max(1, CombatAPI.GetStrikingWeapons(ability, caster).Count);
        }

        private static bool IsFlurry(AbilityData ability) => ability.Blueprint.GetComponent<AbilityMeleeBurst>() != null;

        private static int GetFlurryHits(AbilityData ability)
            => Math.Max(1, ability.Blueprint.GetComponent<AbilityMeleeBurst>().GetRateOfFire(ability.CreateExecutionContext(_boss)));

        /// <summary>
        /// 이 능력이 두목에게 줄 수 있는 한 대의 최대 피해. 게임의 예측은 치명타를 빼고 보여 주므로 따로 구해 큰 쪽을 쓰고,
        /// 난이도 설정이 보장하는 파티의 최소 피해보다 작게 보지 않는다. 피해를 알 수 없으면 0.
        /// </summary>
        private static int GetLargestHit(AbilityData ability, BaseUnitEntity caster)
        {
            int largest = CombatAPI.GetDamagePrediction(ability, _boss).MaxDamage;
            try
            {
                using (ContextData<DisableStatefulRandomContext>.Request())
                {
                    // 근접 연속 공격만은 게임이 모든 타를 더한 값을 보여 준다.
                    if (IsFlurry(ability)) largest = Mathf.CeilToInt(largest / (float)GetFlurryHits(ability));
                    if (AbilityFacts.Of(ability).Has(AbilityFact.WeaponDamage))
                    {
                        foreach (var attack in GetWeaponAttacks(ability, caster))
                        {
                            var critical = new CalculateDamageParams(caster, _boss, attack, forceCrit: true).Trigger().ResultDamage;
                            if (critical != null) largest = Math.Max(largest, Math.Max(critical.MaxValue, GetGuaranteed(critical.MaxValueWithoutArmorReduction)));
                        }
                    }
                    else if (largest > 0) largest = Math.Max(largest, GetGuaranteed(UndoArmour(ability, caster, largest)));
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[LifeLink] Largest hit failed for {ability.Name}");
                return 0;
            }
            return largest > 0 ? Math.Max(largest, SettingsRoot.Difficulty.MinPartyDamage) : 0;
        }

        /// <summary>방어에 막혀도 난이도 설정이 보장하는, 막히기 전 피해의 일부.</summary>
        private static int GetGuaranteed(float beforeArmour)
            => Mathf.CeilToInt(beforeArmour * SettingsRoot.Difficulty.MinPartyDamageFraction / 100f);

        /// <summary>예측은 두목의 방어를 거친 값만 알려 주므로, 같은 종류의 시험 피해가 줄어드는 비율로 되돌린다.</summary>
        private static float UndoArmour(AbilityData ability, BaseUnitEntity caster, int damage)
        {
            const int probe = 100;
            float before = damage;
            foreach (var deal in ability.Blueprint.ElementsArray.OfType<ContextActionDealDamage>())
            {
                var reduced = new CalculateDamageParams(caster, _boss, ability,
                    baseDamageOverride: deal.DamageType.CreateDamage(probe, probe)).Trigger().ResultDamage;
                if (reduced != null) before = Mathf.Max(before, damage * (reduced.MaxValueWithoutArmorReduction / (float)Mathf.Max(1, reduced.MaxValue)));
            }
            return before;
        }

        /// <summary>실제로 때리는 무기 공격. 클래스 능력은 무기에 딸려 있지 않으므로 쓰는 무기의 첫 공격으로 대신한다.</summary>
        private static IEnumerable<AbilityData> GetWeaponAttacks(AbilityData ability, BaseUnitEntity caster)
            => ability.Weapon != null || IsFlurry(ability)
                ? new[] { ability }
                : CombatAPI.GetStrikingWeapons(ability, caster).Select(weapon => (weapon.Shield?.Abilities ?? weapon.Abilities)?.FirstOrDefault()?.Data).Where(attack => attack != null);

        /// <summary>전해진 피해는 두목이 주는 워프 피해로 다시 계산되어 인물의 방어와 난이도 보정을 거친다.</summary>
        private static int ApplyWardDefences(int shared)
        {
            try
            {
                using (ContextData<DisableStatefulRandomContext>.Request())
                {
                    var damage = new CalculateDamageParams(_boss, _ward, null,
                        baseDamageOverride: new DamageData(DamageType.Warp, shared)).Trigger().ResultDamage;
                    return damage?.MaxValue ?? shared;
                }
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, "[LifeLink] Shared damage failed");
                return shared;
            }
        }

        private static bool Reaches(BaseUnitEntity unit, AbilityData ability, TargetWrapper target, BaseUnitEntity caster, Vector3 from)
        {
            if (target.Entity == unit) return true;
            if (AugmentSpill.ReachesAroundCaster(ability, caster, from, unit)) return true;
            if (target.Entity == caster) return AreaImpact.SelfCastReaches(ability, caster, from, unit, _fighters);
            if (AbilityDatabase.IsGapCloser(ability) && AreaImpact.LandingReaches(ability, caster, from, target.Point, unit)) return true;

            foreach (var node in CombatAPI.GetAffectedNodes(ability, target, from).Nodes)
                if (unit.IsUnitPositionContainsNode(unit.Position, node)) return true;

            return target.Entity is BaseUnitEntity struck
                   && (ShotLine.PassesThrough(ability, from, struck, unit)
                       || AreaImpact.EchoReaches(ability, caster, from, struck, unit)
                       || SpecialAbilityHandler.PredictChainTargets(ability, struck).Contains(unit)
                       || AoESafetyChecker.PredictOnHitChain(ability, struck, caster).Contains(unit));
        }
    }
}
