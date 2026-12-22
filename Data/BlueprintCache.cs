using Kingmaker.Blueprints;
using Kingmaker.Mechanics.Actions;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Mechanics.Actions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Data
{
    /// <summary>
    /// ★ v3.7.30: 능력 블루프린트 캐시
    /// - 블루프린트의 실제 속성을 분석하여 능력 유형 결정
    /// - GUID/키워드 하드코딩 없이 자동 분류
    /// </summary>
    public static class BlueprintCache
    {
        // ========================================
        // 능력 유형 분류 (블루프린트 속성 기반)
        // ========================================

        public enum AbilityCategory
        {
            Unknown,
            Attack,         // 적 공격 (단일/다중)
            AoEAttack,      // AOE 공격
            Burst,          // 버스트 공격
            Movement,       // 이동 능력 (차지, 점프 등)
            Heal,           // 아군 치유
            Buff,           // 아군 버프
            Debuff,         // 적 디버프
            SelfBuff,       // 자기 버프
            HeroicAct,      // 영웅적 행동
            DesperateMeasure, // 절망적 수단
            Psychic,        // 사이커 능력
            Grenade,        // 수류탄
            Utility,        // 비전투 유틸리티
            MultiTarget,    // 다중 타겟 (2+ points)
        }

        public class AbilityBlueprintInfo
        {
            public string GUID { get; set; }
            public string BlueprintName { get; set; }
            public string DisplayName { get; set; }

            // ========================================
            // 블루프린트 직접 속성 (팩트)
            // ========================================
            public bool IsAoE { get; set; }
            public bool IsAoEDamage { get; set; }
            public bool IsBurst { get; set; }
            public bool IsMoveUnit { get; set; }
            public bool IsCharge { get; set; }
            public bool IsHeroicAct { get; set; }
            public bool IsDesperateMeasure { get; set; }
            public bool IsMomentum { get; set; }
            public bool IsPsykerAbility { get; set; }
            public bool IsWeaponAbility { get; set; }
            public bool IsSpell { get; set; }
            public bool IsGrenade { get; set; }
            public bool NotOffensive { get; set; }
            public bool HasMultiTarget { get; set; }

            // ★ v3.8.82: AbilityData 인스턴스 속성 (무기 의존)
            public bool IsMelee { get; set; }
            public bool IsScatter { get; set; }

            // ★ v3.8.86: 이동 제한 감지 (WarhammerEndTurn 컴포넌트)
            public bool ClearMPAfterUse { get; set; }

            // ★ v3.8.88: ControlledScatter — 산탄 레이가 아군을 자동 회피
            public bool ControlledScatter { get; set; }

            /// <summary>게임이 AoETargets(적/아군/모두) 구분을 실제 적중에 적용하는 전달 방식인가.</summary>
            public bool AppliesAoETargetFilter { get; set; }

            // 타겟팅
            public bool CanTargetPoint { get; set; }
            public bool CanTargetSelf { get; set; }
            public bool CanTargetFriends { get; set; }
            public bool CanTargetEnemies { get; set; }

            // 효과
            public string EffectOnAlly { get; set; }    // Helpful, Harmful, None
            public string EffectOnEnemy { get; set; }   // Helpful, Harmful, None
            public string AoETargets { get; set; }      // Enemy, Ally, Any

            // 수치
            public string Range { get; set; }
            public int AoERadius { get; set; }
            public int ActionPointCost { get; set; }
            public int CooldownRounds { get; set; }

            // ========================================
            // 계산된 분류
            // ========================================
            public AbilityCategory Category { get; set; }
        }

        // GUID -> Info
        private static Dictionary<string, AbilityBlueprintInfo> _guidCache
            = new Dictionary<string, AbilityBlueprintInfo>(StringComparer.OrdinalIgnoreCase);

        // BlueprintName -> GUID
        private static Dictionary<string, string> _nameToGuidCache
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly object _lock = new object();

        // ★ v3.8.62: AbilityEffectRunAction 컴포넌트 캐시
        // GetComponent<T>()는 O(n) ComponentsArray 순회 — 같은 블루프린트에 대해 반복 호출 불필요
        // 블루프린트 컴포넌트는 불변이므로 세션 단위 캐시 안전
        private static readonly Dictionary<string, AbilityEffectRunAction> _runActionCache
            = new Dictionary<string, AbilityEffectRunAction>();

        // ========================================
        // 능력 분석 및 캐시
        // ========================================

        /// <summary>
        /// 무기 공격 패턴은 투사체가 퍼지며 맞히는 방식(AbilityAoEPatternAttack.SpreadWithProjectile)일 때만 대상 구분을
        /// 무시한다. 바닥에 구역을 남기는 능력은 구역이 누구를 해치는지 여기서 알 수 없으므로 적용되지 않는다고 본다.
        /// </summary>
        private static bool AppliesTargetFilter(BlueprintAbility bp)
        {
            if (bp.GetComponent<WarhammerAreaEffectSimultaneousWithAttack>() != null) return false;
            foreach (var element in bp.ElementsArray)
                if (element is ContextActionSpawnAreaEffect) return false;

            var delivery = bp.GetComponent<WarhammerAbilityAttackDelivery>();
            if (delivery != null)
                return delivery.IsPattern
                    && (bp.IsCustomProjectileDistribution || !delivery.IsRanged || !delivery.PatternSpreadWithProjectile);

            return bp.GetComponent<AbilityTargetsInPattern>() != null
                || bp.GetComponent<AbilityTargetsInPatternTrail>() != null;
        }

        /// <summary>
        /// AbilityData를 분석하고 캐시에 추가
        /// </summary>
        public static AbilityBlueprintInfo CacheAbility(AbilityData ability)
        {
            if (ability?.Blueprint == null) return null;

            try
            {
                var bp = ability.Blueprint;
                string guid = bp.AssetGuid?.ToString();

                if (string.IsNullOrEmpty(guid)) return null;

                // 이미 캐시에 있으면 반환
                lock (_lock)
                {
                    if (_guidCache.TryGetValue(guid, out var existing))
                        return existing;
                }

                // 블루프린트 속성 직접 읽기
                // ★ v3.7.72: ability.Name 접근 시 Localization 예외 방지
                string displayName;
                try
                {
                    displayName = ability.Name;
                    if (string.IsNullOrEmpty(displayName))
                        displayName = bp.Name ?? bp.name ?? "Unknown";
                }
                catch
                {
                    displayName = bp.name ?? "Unknown";
                }

                var info = new AbilityBlueprintInfo
                {
                    GUID = guid,
                    BlueprintName = bp.name ?? "Unknown",
                    DisplayName = displayName,

                    // 블루프린트 직접 속성 (팩트)
                    IsAoE = bp.IsAoE,
                    IsAoEDamage = bp.IsAoEDamage,
                    IsBurst = bp.IsBurst,
                    IsMoveUnit = bp.IsMoveUnit,
                    IsCharge = bp.IsCharge,
                    IsHeroicAct = bp.IsHeroicAct,
                    IsDesperateMeasure = bp.IsDesperateMeasure,
                    IsMomentum = bp.IsMomentum,
                    IsPsykerAbility = bp.IsPsykerAbility,
                    IsWeaponAbility = bp.IsWeaponAbility,
                    IsSpell = bp.IsSpell,
                    IsGrenade = bp.IsGrenade,
                    NotOffensive = bp.NotOffensive,
                    HasMultiTarget = bp.GetComponent<AbilityMultiTarget>() != null,

                    // ★ v3.8.82: AbilityData 인스턴스 속성 (무기 의존)
                    IsMelee = ability.IsMelee,
                    IsScatter = ability.IsScatter,

                    // ★ v3.8.86: 이동 제한 캐싱
                    ClearMPAfterUse = ability.ClearMPAfterUse,

                    // ★ v3.8.88: ControlledScatter 캐싱
                    ControlledScatter = bp.GetComponent<WarhammerAbilityAttackDelivery>()?.ControlledScatter ?? false,
                    AppliesAoETargetFilter = AppliesTargetFilter(bp),

                    // 타겟팅
                    CanTargetPoint = bp.CanTargetPoint,
                    CanTargetSelf = bp.CanTargetSelf,
                    CanTargetFriends = bp.CanTargetFriends,
                    CanTargetEnemies = bp.CanTargetEnemies,

                    // 효과
                    EffectOnAlly = bp.EffectOnAlly.ToString(),
                    EffectOnEnemy = bp.EffectOnEnemy.ToString(),
                    AoETargets = bp.AoETargets.ToString(),

                    // 수치
                    Range = bp.Range.ToString(),
                    AoERadius = bp.AoERadius,
                    ActionPointCost = bp.ActionPointCost,
                    CooldownRounds = bp.CooldownRounds,
                };

                // 카테고리 계산
                info.Category = DetermineCategory(info);

                // 캐시에 추가
                lock (_lock)
                {
                    _guidCache[info.GUID] = info;
                    if (!string.IsNullOrEmpty(info.BlueprintName))
                        _nameToGuidCache[info.BlueprintName] = info.GUID;
                }

                return info;
            }
            catch (Exception ex)
            {
                Log.Persistence.Error(ex, $"[BlueprintCache] Error caching ability");
                return null;
            }
        }

        /// <summary>
        /// 블루프린트 속성을 기반으로 카테고리 결정
        /// </summary>
        private static AbilityCategory DetermineCategory(AbilityBlueprintInfo info)
        {
            // 우선순위 기반 분류

            // 1. MultiTarget (2+ point 타겟)
            if (info.HasMultiTarget)
                return AbilityCategory.MultiTarget;

            // 2. 영웅적 행동 / 절망적 수단
            if (info.IsHeroicAct)
                return AbilityCategory.HeroicAct;
            if (info.IsDesperateMeasure)
                return AbilityCategory.DesperateMeasure;

            // 3. 이동 능력
            if (info.IsMoveUnit || info.IsCharge)
                return AbilityCategory.Movement;

            // 4. 수류탄
            if (info.IsGrenade)
                return AbilityCategory.Grenade;

            // 5. 사이커 능력
            if (info.IsPsykerAbility)
                return AbilityCategory.Psychic;

            // 6. 비공격적 능력
            if (info.NotOffensive)
            {
                // 아군 힐/버프
                if (info.EffectOnAlly == "Helpful")
                {
                    if (info.CanTargetFriends && !info.CanTargetSelf)
                        return AbilityCategory.Buff;
                    if (info.CanTargetSelf)
                        return AbilityCategory.SelfBuff;
                }
                return AbilityCategory.Utility;
            }

            // 7. AOE 공격
            if (info.IsAoE || info.IsAoEDamage)
                return AbilityCategory.AoEAttack;

            // 8. 버스트 공격
            if (info.IsBurst)
                return AbilityCategory.Burst;

            // 9. 적 디버프 (적에게 해롭고 공격이 아닌 경우)
            if (info.EffectOnEnemy == "Harmful" && !info.IsWeaponAbility)
            {
                // 아군에게도 적용 가능하면 버프일 수 있음
                if (!info.CanTargetFriends)
                    return AbilityCategory.Debuff;
            }

            // 10. 아군 치유/버프
            if (info.EffectOnAlly == "Helpful")
            {
                if (info.CanTargetFriends)
                    return AbilityCategory.Buff;
                if (info.CanTargetSelf && !info.CanTargetEnemies)
                    return AbilityCategory.SelfBuff;
            }

            // 11. 기본 공격
            if (info.CanTargetEnemies && info.EffectOnEnemy == "Harmful")
                return AbilityCategory.Attack;

            return AbilityCategory.Unknown;
        }

        // ========================================
        // 조회 API
        // ========================================

        public static AbilityBlueprintInfo GetByGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            lock (_lock)
            {
                return _guidCache.TryGetValue(guid, out var info) ? info : null;
            }
        }

        public static AbilityBlueprintInfo GetByName(string blueprintName)
        {
            if (string.IsNullOrEmpty(blueprintName)) return null;
            lock (_lock)
            {
                if (_nameToGuidCache.TryGetValue(blueprintName, out var guid))
                    return GetByGuid(guid);
            }
            return null;
        }

        public static string GetGuidByName(string blueprintName)
        {
            if (string.IsNullOrEmpty(blueprintName)) return null;
            lock (_lock)
            {
                return _nameToGuidCache.TryGetValue(blueprintName, out var guid) ? guid : null;
            }
        }

        /// <summary>
        /// ★ v3.8.82: AbilityData에서 캐시된 정보를 조회 (미캐시 시 자동 캐시)
        /// AoESafetyChecker, AttackPlanner 등 핫패스에서 Blueprint 직접 접근 대신 사용
        /// </summary>
        public static AbilityBlueprintInfo GetOrCache(AbilityData ability)
        {
            if (ability?.Blueprint == null) return null;
            string guid = ability.Blueprint.AssetGuid?.ToString();
            if (string.IsNullOrEmpty(guid)) return null;

            var info = GetByGuid(guid);
            if (info != null) return info;

            return CacheAbility(ability);
        }

        public static bool IsMultiTarget(string guidOrName)
        {
            var info = GetByGuid(guidOrName) ?? GetByName(guidOrName);
            return info?.HasMultiTarget == true;
        }

        /// <summary>
        /// ★ v3.8.62: AbilityData 직접 받는 오버로드 (미캐시 시 자동 캐시)
        /// </summary>
        public static bool IsMultiTarget(AbilityData ability)
        {
            if (ability?.Blueprint == null) return false;
            string guid = ability.Blueprint.AssetGuid?.ToString();
            if (string.IsNullOrEmpty(guid)) return false;

            var info = GetByGuid(guid);
            if (info != null) return info.HasMultiTarget;

            // 미캐시: CacheAbility 후 재시도
            info = CacheAbility(ability);
            return info?.HasMultiTarget == true;
        }

        /// <summary>
        /// ★ v3.8.62: 캐시된 AbilityEffectRunAction 컴포넌트 반환
        /// GetComponent 호출을 능력당 최초 1회로 제한 (이후 O(1) 캐시 히트)
        /// null도 캐시 (컴포넌트 없는 능력에 대해 반복 검색 방지)
        /// </summary>
        public static AbilityEffectRunAction GetCachedRunAction(BlueprintAbility bp)
        {
            if (bp == null) return null;
            string guid = bp.AssetGuid?.ToString();
            if (string.IsNullOrEmpty(guid)) return null;

            lock (_lock)
            {
                if (_runActionCache.TryGetValue(guid, out var cached))
                    return cached;
            }

            var runAction = bp.GetComponent<AbilityEffectRunAction>();
            lock (_lock)
            {
                _runActionCache[guid] = runAction;
            }
            return runAction;
        }

        /// <summary>맞은 대상을 다른 칸으로 옮길 수 있는 능력인가 (공포로 달아나게 하기, 밀치기 등).</summary>
        public static bool DisplacesTarget(AbilityData ability)
        {
            var elements = ability?.Blueprint?.ElementsArray;
            if (elements == null) return false;

            foreach (var element in elements)
            {
                if (element is ContextActionMoveOutsideZone || element is ContextActionPush
                    || element is ContextActionMoveFromCasterByLine || element is ContextActionMoveToCoverFromCaster)
                    return true;
            }
            return false;
        }

        public static List<AbilityBlueprintInfo> GetByCategory(AbilityCategory category)
        {
            lock (_lock)
            {
                return _guidCache.Values.Where(i => i.Category == category).ToList();
            }
        }

        public static List<AbilityBlueprintInfo> Search(string keyword)
        {
            if (string.IsNullOrEmpty(keyword)) return new List<AbilityBlueprintInfo>();
            lock (_lock)
            {
                return _guidCache.Values
                    .Where(info =>
                        (info.BlueprintName?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (info.DisplayName?.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0))
                    .ToList();
            }
        }

        // ========================================
        // 파일 덤프
        // ========================================

        public static void DumpToFile(string filename = null)
        {
            try
            {
                if (string.IsNullOrEmpty(filename))
                {
                    string logFolder = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low",
                        "Owlcat Games", "Warhammer 40000 Rogue Trader", "UnityModManager", "CompanionAI_v3");

                    Directory.CreateDirectory(logFolder);
                    filename = Path.Combine(logFolder, "AbilityBlueprints.txt");
                }

                List<AbilityBlueprintInfo> snapshot;
                lock (_lock)
                {
                    snapshot = _guidCache.Values.ToList();
                }

                var sb = new StringBuilder();
                sb.AppendLine($"=== CompanionAI v3 Ability Blueprint Cache ===");
                sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"Total Cached: {snapshot.Count}");
                sb.AppendLine();

                // 카테고리별 통계
                sb.AppendLine("=== Category Statistics ===");
                foreach (AbilityCategory cat in Enum.GetValues(typeof(AbilityCategory)))
                {
                    int count = snapshot.Count(i => i.Category == cat);
                    if (count > 0)
                        sb.AppendLine($"  {cat}: {count}");
                }
                sb.AppendLine();

                // MultiTarget 먼저
                var multiTargets = snapshot.Where(i => i.HasMultiTarget).OrderBy(i => i.BlueprintName).ToList();
                sb.AppendLine($"=== MultiTarget Abilities ({multiTargets.Count}) ===");
                foreach (var info in multiTargets)
                {
                    WriteAbilityInfo(sb, info);
                }

                // 카테고리별 출력
                foreach (AbilityCategory cat in Enum.GetValues(typeof(AbilityCategory)))
                {
                    if (cat == AbilityCategory.MultiTarget) continue; // 이미 출력됨

                    var abilities = snapshot.Where(i => i.Category == cat && !i.HasMultiTarget)
                        .OrderBy(i => i.BlueprintName).ToList();
                    if (abilities.Count == 0) continue;

                    sb.AppendLine();
                    sb.AppendLine($"=== {cat} ({abilities.Count}) ===");
                    foreach (var info in abilities)
                    {
                        WriteAbilityInfo(sb, info);
                    }
                }

                File.WriteAllText(filename, sb.ToString());
                Log.Persistence.Info($"[BlueprintCache] Dumped {snapshot.Count} abilities to: {filename}");
            }
            catch (Exception ex)
            {
                Log.Persistence.Info($"[BlueprintCache] ERROR dumping to file: {ex.Message}");
            }
        }

        private static void WriteAbilityInfo(StringBuilder sb, AbilityBlueprintInfo info)
        {
            sb.AppendLine($"[{info.GUID}] {info.BlueprintName}");
            sb.AppendLine($"  DisplayName: {info.DisplayName}");
            sb.AppendLine($"  Category: {info.Category}");
            sb.AppendLine($"  Target: Point={info.CanTargetPoint}, Self={info.CanTargetSelf}, " +
                $"Friends={info.CanTargetFriends}, Enemies={info.CanTargetEnemies}");
            sb.AppendLine($"  Effects: OnAlly={info.EffectOnAlly}, OnEnemy={info.EffectOnEnemy}, AoETargets={info.AoETargets}");
            sb.AppendLine($"  Flags: AoE={info.IsAoE}, Burst={info.IsBurst}, Melee={info.IsMelee}, Scatter={info.IsScatter}, " +
                $"Move={info.IsMoveUnit}, Charge={info.IsCharge}, Heroic={info.IsHeroicAct}, Offensive={!info.NotOffensive}");
            sb.AppendLine($"  Stats: Range={info.Range}, AoERadius={info.AoERadius}, AP={info.ActionPointCost}, CD={info.CooldownRounds}");
            sb.AppendLine();
        }

        // ========================================
        // 통계
        // ========================================

        public static int CacheCount
        {
            get { lock (_lock) { return _guidCache.Count; } }
        }

        public static void Clear()
        {
            lock (_lock)
            {
                _guidCache.Clear();
                _nameToGuidCache.Clear();
                _runActionCache.Clear();  // ★ v3.8.62
            }
        }
    }
}
