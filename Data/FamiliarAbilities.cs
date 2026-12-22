using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Data
{
    /// <summary>주인이 사역마에게 내리는 명령의 종류.</summary>
    public enum FamiliarCommand
    {
        None = 0,

        // 공통
        Reactivate,
        Relocate,
        AdvancedTracking,
        /// <summary>까마귀의 중계 상태, 서보스컬의 확장 상태를 켠다. 켜야 중계와 범위 효과가 나온다.</summary>
        StartRelaying,

        // 사이버 마스티프
        Apprehend,
        Bite,
        Protect,
        Run,
        Howl,
        FightAlone,

        // 사이버 독수리
        Rush,
        ObstructVision,
        BlindingStrike,
        Screen,
        ScreenGlide,

        // 사이버 까마귀
        RepeatRelay,
        EvilEye,
        PurificationDischarge,
        Stabilize,
        ImmateriumEmbrace,

        // 서보스컬 무리
        PrioritySignal,
        MedicaeSignal,
        ProvokeSignal,
    }

    /// <summary>
    /// 사역마 명령 표. 어떤 명령인지는 GUID 로만 정한다.
    /// 여기 없는 사역마 명령(중계 중단, 곁으로! 등)은 AI 가 쓰지 않는다.
    /// </summary>
    public static class FamiliarAbilities
    {
        private static readonly Dictionary<string, FamiliarCommand> Commands = new Dictionary<string, FamiliarCommand>
        {
            { "374265cc61d5475898f17ac969795f7c", FamiliarCommand.Reactivate },
            { "5f6ef4bf13754f7285ac540bfd2ee80f", FamiliarCommand.Relocate },          // 까마귀
            { "5376c2d18af1499db985fbde6d5fe1ce", FamiliarCommand.Relocate },          // 서보스컬
            { "d88637cec8974e63a78fbc9dee3be2e7", FamiliarCommand.AdvancedTracking },  // 마스티프
            { "9ee26691168243fe8b7fd97309c53255", FamiliarCommand.AdvancedTracking },  // 독수리
            { "0aeb900a31c44a158215d8380fea50bf", FamiliarCommand.AdvancedTracking },  // 까마귀
            { "131a915efeb5488fa080ec0c8d7b8dfb", FamiliarCommand.AdvancedTracking },  // 서보스컬

            { "fcf1f3b77e3e4cf7ba2cb960e2e6028e", FamiliarCommand.StartRelaying },     // 까마귀
            { "d68b6efac32b4db7afaf7de694eab819", FamiliarCommand.StartRelaying },     // 서보스컬

            { "3311f1213a1e452c874ce2cde5c03f59", FamiliarCommand.Apprehend },
            { "b1ad536a308a4cb49e0c1c4d31c3ee25", FamiliarCommand.Bite },
            { "78e7771b7c974111887e762d5e999a11", FamiliarCommand.Protect },
            { "05a10418b81049198fb5d792ca346f2f", FamiliarCommand.Run },
            { "1bdeaab7c66c44a09357141ff127f5ba", FamiliarCommand.Howl },
            { "b642b445adc04242ba616c3e98125972", FamiliarCommand.FightAlone },

            { "95c502e72a6743d1ad0cbadf13051225", FamiliarCommand.Rush },
            { "d830b9fd0e7240139d3f7381fa308ab7", FamiliarCommand.Rush },              // 활공
            { "9cea4a0c57c448f7a90c44998745bf96", FamiliarCommand.ObstructVision },
            { "e985b758fa94464abfd506c773409571", FamiliarCommand.ObstructVision },    // 활공
            { "40bc0f9310894ee2ace0d60daafa3c19", FamiliarCommand.BlindingStrike },
            { "31e321c9332449c6a8531cb652b7290b", FamiliarCommand.BlindingStrike },    // 활공
            { "ce847cb6b6074a528eaf4cc4479d4db0", FamiliarCommand.Screen },
            { "76f19b6b165a4d72b169a673a2f34d90", FamiliarCommand.ScreenGlide },

            { "78e54abc64dc4935a4b481f9ca745c27", FamiliarCommand.RepeatRelay },
            { "319b06b3dbad4d47ae1dff5c1647f904", FamiliarCommand.EvilEye },
            { "7962a71f962946258a64df9cd4b7c36a", FamiliarCommand.PurificationDischarge },
            { "d9580c9bca3d4b068905ba234623cf6a", FamiliarCommand.Stabilize },
            { "b41d956563354cd698492ed2890c98f5", FamiliarCommand.ImmateriumEmbrace },

            { "33aa1b047d084a9b8faf534767a3a534", FamiliarCommand.PrioritySignal },
            { "62eeb81743734fc5b8fac71b34b14683", FamiliarCommand.MedicaeSignal },
            { "a8c7d8404d104d4dad2d460ec2b470ee", FamiliarCommand.ProvokeSignal },
        };

        /// <summary>과충전: 사역마를 되살리고, 까마귀라면 이후 피해 사이킥까지 중계할 수 있게 한다.</summary>
        private static readonly HashSet<string> OverchargeGuids = new HashSet<string>
        {
            "eab4d0bba84f4d1294f5cd64a1b33084", "940f15d906b14b31a9f4bd50626366af",  // 마스티프
            "91f536b3fd54436a9c64e0218121253f", "a2697f64016e45dd9348a322d1167abe",  // 독수리
            "0ed8614ed2654308a6089d6711a47b80", "74e757684c7c439eaa741e6ee9de9120",  // 까마귀
            "d7dc051aa1ba4836868ea5db819738e2", "599740b88fca43f79b9841fb357e786c",  // 서보스컬
        };

        /// <summary>과충전 효과. 중첩마다 이 무리의 능력 하나가 AP 를 1 덜 쓴다.</summary>
        public const string OverchargeBuff = "cbe6b8d3b1c140c081eec0621914482c";
        /// <summary>같은 무리의 능력을 한 번 싸게(또는 공짜로) 해 주고 사라지는 효과.</summary>
        public static readonly string[] SingleUseDiscountBuffs =
        {
            "69b341debdc748cd8e4915167bcb8ca1",  // 제국 세계 출신 특성
            "190edccb0fc44365b2f37dc282557fd4",  // 승천 특성
            "37e9257ba57b49b7bbc9459dadbfa540",  // 주인 특성
            "696ffc80eb824def8cc0b739aa0149c0",  // 복스 비컨
        };
        private const string DiscountedGroup = "6b9a39059860455c817e4bde3e00dccf";

        public static bool IsDiscountedByOvercharge(AbilityData ability)
            => CollectionHelper.Any(ability?.AbilityGroups, g => g != null && g.AssetGuid.ToString() == DiscountedGroup);

        public static FamiliarCommand Get(AbilityData ability) => Get(ability?.Blueprint);

        public static FamiliarCommand Get(BlueprintAbility blueprint)
        {
            string guid = blueprint?.AssetGuid?.ToString();
            return guid != null && Commands.TryGetValue(guid, out var command) ? command : FamiliarCommand.None;
        }

        public static bool Is(AbilityData ability, FamiliarCommand command) => Get(ability) == command;

        public static bool IsOvercharge(AbilityData ability)
        {
            string guid = ability?.Blueprint?.AssetGuid?.ToString();
            return guid != null && OverchargeGuids.Contains(guid);
        }

        /// <summary>사역마 둘레에 퍼지는 명령의 반경(칸). 해당하지 않으면 0.</summary>
        public static float GetRadius(FamiliarCommand command)
        {
            switch (command)
            {
                case FamiliarCommand.Howl:
                    return 2f;
                case FamiliarCommand.PurificationDischarge:
                case FamiliarCommand.EvilEye:
                case FamiliarCommand.Stabilize:
                case FamiliarCommand.ImmateriumEmbrace:
                    return 4f;
                default:
                    return 0f;
            }
        }

        /// <summary>대상을 두 개 골라야 하는 명령. 대상 하나만 넘기면 엉뚱한 곳에서 실행된다.</summary>
        public static bool NeedsTwoTargets(AbilityData ability)
        {
            switch (Get(ability))
            {
                case FamiliarCommand.Rush:
                case FamiliarCommand.ObstructVision:
                case FamiliarCommand.ScreenGlide:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 주인이 지금 내릴 수 있는 명령을 모은다. 순환은 이번 계획에서 중계하고 나면 쓸 수 있게 되므로
        /// 지금 못 쓰더라도 담아 두고, 쓸 때 다시 확인한다.
        /// </summary>
        public static List<AbilityData> Collect(BaseUnitEntity master)
        {
            var result = new List<AbilityData>();
            var facts = master?.Abilities?.RawFacts;
            if (facts == null) return result;

            foreach (var fact in facts)
            {
                var command = Get(fact?.Data);
                if (command == FamiliarCommand.None) continue;

                if (command != FamiliarCommand.RepeatRelay && !CombatAPI.IsAbilityAvailable(fact.Data, out var reasons))
                {
                    if (Main.IsDebugEnabled)
                        Log.Persistence.Debug($"[FamiliarAbilities] {command} unavailable: {string.Join(", ", reasons)}");
                    continue;
                }
                result.Add(fact.Data);
            }
            return result;
        }
    }
}
