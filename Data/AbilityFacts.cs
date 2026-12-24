using System;
using System.Collections.Generic;
using Code.Enums;                               // DOT
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Mechanics.Damage;     // DamageTypeMask

namespace CompanionAI_v3.Data
{
    /// <summary>능력을 쓰면 실제로 일어나는 일. 블루프린트의 컴포넌트·액션 트리·부여 버프에서 읽는다.</summary>
    [Flags]
    public enum AbilityFact : long
    {
        None = 0,

        // 적
        EnemyDamage = 1L << 0,
        EnemyDot = 1L << 1,
        /// <summary>행동이나 이동을 못 하게 한다.</summary>
        EnemyHardCC = 1L << 2,
        /// <summary>적에게 버프(=약화·표식)를 건다.</summary>
        EnemyWeaken = 1L << 3,
        EnemyDisplace = 1L << 4,

        // 아군 (시전자 제외)
        AllyDamage = 1L << 5,
        AllyBuff = 1L << 6,
        AllyHeal = 1L << 7,
        AllyTurn = 1L << 8,
        AllyResource = 1L << 9,

        // 시전자
        SelfBuff = 1L << 10,
        SelfHeal = 1L << 11,
        /// <summary>시전자가 직접 피해·지속 피해를 받는다.</summary>
        SelfDamage = 1L << 12,
        /// <summary>비용을 시전자의 HP 로 낸다.</summary>
        WoundCost = 1L << 13,
        SelfHardCC = 1L << 14,
        SelfAP = 1L << 15,
        SelfMP = 1L << 16,
        SelfBonusUse = 1L << 17,
        SelfTurn = 1L << 18,
        /// <summary>시전자가 건 다음 공격 한 번에만 적용되고 사라지는 강화.</summary>
        NextAttackBuff = 1L << 19,
        /// <summary>강화가 이동하면 사라진다.</summary>
        LostOnMove = 1L << 20,

        // 진행
        EndsTurn = 1L << 21,
        ClearsMP = 1L << 22,
        MovesCaster = 1L << 23,
        Reload = 1L << 24,
        Zone = 1L << 25,
        Summon = 1L << 26,
        Dispel = 1L << 27,

        // 사역마
        PetEffect = 1L << 28,
        PetTurn = 1L << 29,
        /// <summary>대상으로 사역마만 고를 수 있다.</summary>
        TargetsPetOnly = 1L << 30,
        /// <summary>시전은 주인이 하지만 실행은 사역마가 하는 명령.</summary>
        PetCommand = 1L << 34,

        // 분류표가 붙은 위험 능력
        CombatDrug = 1L << 31,
        Overdrive = 1L << 32,

        /// <summary>자기 자신에게 쓰지만 효과는 주변 유닛에게 간다.</summary>
        SelfCentered = 1L << 33,

        /// <summary>거리와 상관없이 전투 중인 모두에게 간다.</summary>
        Everywhere = 1L << 35,

        /// <summary>적을 시전자 쪽으로 끌어온다.</summary>
        EnemyPull = 1L << 36,
        /// <summary>맞은 대상 너머로 한 줄 뻗어 나가는 울림. 아군도 다친다.</summary>
        EchoLine = 1L << 37,
        /// <summary>맞은 대상 둘레로 퍼지는 울림. 아군도 다친다.</summary>
        EchoAround = 1L << 38,

        // 적에게 주는 피해의 종류를 무엇으로 정하는가
        /// <summary>손에 든 무기의 피해로 때린다.</summary>
        WeaponDamage = 1L << 39,
        /// <summary>종류를 알 수 없거나, 피해 종류 면역을 거치지 않는 피해를 준다.</summary>
        UntypedDamage = 1L << 40,

        /// <summary>전투 중인 유닛 가운데 시전자의 후광 표식(<see cref="AbilityFacts.HaloMark"/>)이 붙은 유닛에게만 간다.</summary>
        HaloOnly = 1L << 41,

        AnyEnemyHarm = EnemyDamage | EnemyDot | EnemyHardCC | EnemyWeaken | EnemyDisplace,
        AnyAllyHelp = AllyBuff | AllyHeal | AllyTurn | AllyResource,
        AnySelfHelp = SelfBuff | SelfHeal | SelfAP | SelfMP | SelfBonusUse | SelfTurn | NextAttackBuff,
    }

    /// <summary>능력 하나의 사실 모음. 블루프린트에서만 정해지므로 GUID 단위로 한 번만 만든다.</summary>
    public sealed class AbilityFacts
    {
        public static readonly AbilityFacts Empty = new AbilityFacts(AbilityFact.None);

        public readonly AbilityFact All;
        /// <summary>능력이 스스로 정해 둔 피해 종류. 무기로 주는 피해는 들어 있지 않다.</summary>
        public readonly DamageTypeMask DamageTypes;
        /// <summary>적에게 거는 지속 피해.</summary>
        public readonly IReadOnlyCollection<DOT> Dots;

        public AbilityFacts(AbilityFact all, DamageTypeMask damageTypes = DamageTypeMask.None, IReadOnlyCollection<DOT> dots = null)
        {
            All = all;
            DamageTypes = damageTypes;
            Dots = dots ?? Array.Empty<DOT>();
        }

        public bool Has(AbilityFact fact) => (All & fact) == fact;
        public bool HasAny(AbilityFact facts) => (All & facts) != 0;

        /// <summary>기적술사의 후광 안에 있거나 후광을 옮기는 공격에 맞은 유닛에게 붙는 버프.</summary>
        public const string HaloMark = "395fe5b2fb2240759daa7c84cbcc753c";

        public static AbilityFacts Of(AbilityData ability) => Of(ability?.Blueprint);
        public static AbilityFacts Of(BlueprintAbility blueprint) => AbilityFactExtractor.Get(blueprint);
    }
}
