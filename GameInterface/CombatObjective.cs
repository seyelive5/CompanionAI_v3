using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.ElementsSystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Stats.Base;
using Kingmaker.Interaction;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.View.MapObjects;
using Kingmaker.View.MapObjects.InteractionComponentBase;
using Kingmaker.View.MapObjects.InteractionRestrictions;
using UnityEngine;
using CompanionAI_v3.Data;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>전투 중 맵에 있는 목표물 하나. 부술 구조물이거나 조작할 장치다.</summary>
    public sealed class CombatObjective
    {
        private const int Certain = 100;

        public readonly MapObjectEntity Entity;
        public readonly ObjectiveInfo Info;
        public readonly ActionsHolder Script;
        /// <summary>조작할 장치. 구조물이면 null.</summary>
        public readonly InteractionPart Switch;

        public CombatObjective(MapObjectEntity entity, ObjectiveInfo info, ActionsHolder script, InteractionPart interaction)
        {
            Entity = entity;
            Info = info;
            Script = script;
            Switch = interaction;
        }

        public DestructibleEntity Structure => Switch == null ? Entity as DestructibleEntity : null;
        public string Name => $"{Info.Group}:{Entity.View?.name ?? Entity.UniqueId}";
        public int HitPoints => Structure?.Health.HitPointsLeft ?? 0;

        /// <summary>구조물의 위치는 높이가 빠져 있어 거리 계산에 쓸 수 없다. 서 있는 칸의 좌표를 쓴다.</summary>
        public Vector3 Position => Entity.CurrentUnwalkableNode?.Vector3Position ?? Entity.Position;

        /// <summary>플레이어도 지금 건드릴 수 있는 상태인가. 조건은 게임의 클릭 처리와 같다.</summary>
        public bool IsAvailable
            => Entity.IsInGame && Entity.IsRevealed && Entity.IsAwarenessCheckPassed
               && (Switch != null ? IsUsable(Switch, MaySpendItems) : Structure.CanBeAttackedDirectly && Structure.IsIntactDestructible());

        public static bool IsUsable(InteractionPart interaction, bool maySpendItems)
            => interaction.Type == InteractionType.Approach && !interaction.HasVisibleTrap() && interaction.CanInteract()
               && (!(interaction is InteractionSkillCheckPart check) || !check.AlreadyUsed || (check.IsFailed && !check.Settings.OnlyCheckOnce))
               && TryChooseMethod(interaction, maySpendItems, out _);

        /// <summary>멜타 폭탄·만능열쇠·의식 도구를 써도 되는가. 처리하지 않으면 전투를 이길 수 없는 장치에만 쓴다.</summary>
        public bool MaySpendItems => Switch != null && Info.IsUrgent;

        /// <summary>실패하면 다시 굴릴 수 없거나, 다시 하는 데 소모품이 드는 장치인가. 가장 잘하는 동료가 맡아야 한다.</summary>
        public bool HasSingleChance
            => (Switch is InteractionSkillCheckPart check && (check.Settings.OnlyCheckOnce || check.Settings.InteractOnlyWithToolAfterFail))
               || SpentItem != null;

        /// <summary>조작하면 줄어드는 소모품의 이름. 공짜로 조작할 수 있으면 null.</summary>
        public string SpentItem
        {
            get
            {
                if (!MaySpendItems || TryChooseMethod(Switch, false, out _)) return null;
                TryChooseMethod(Switch, true, out var option);
                return (option ?? ItemLocks(Switch).FirstOrDefault(IsInStock))?.RequiredItem?.Name;
            }
        }

        /// <summary>
        /// 조작 명령. 플레이어 입력용 표시(IsSynchronized)를 붙이면 버퍼에 들어가 늦게 시작되고,
        /// 그 사이 모드는 명령이 끝난 줄 알고 다음 행동으로 넘어간다.
        /// </summary>
        public static UnitInteractWithObjectParams CreateCommand(InteractionPart interaction, bool maySpendItems)
        {
            TryChooseMethod(interaction, maySpendItems, out var option);
            return new UnitInteractWithObjectParams(interaction, option);
        }

        /// <summary>
        /// 조작하는 방법. 공짜로 되면 언제나 그쪽을 고르고, 소모품은 허락받았고 가지고 있을 때만 쓴다.
        /// 선택지가 있는 장치에서 선택지를 정하지 않으면 게임이 딸린 잠금을 모두 정산해 의식 도구나 만능열쇠가 빠진다.
        /// 선택지가 없는 장치에 소모품 잠금이 달려 있으면 공짜로 조작할 방법이 없다.
        /// </summary>
        private static bool TryChooseMethod(InteractionPart interaction, bool maySpendItems, out IInteractionVariantActor option)
        {
            option = null;
            // 실패한 뒤로는 도구를 써야만 다시 할 수 있는 장치가 있다.
            bool needsTool = interaction is InteractionSkillCheckPart check && check.IsFailed && check.Settings.InteractOnlyWithToolAfterFail;
            if (HasOptions(interaction))
            {
                var options = ((IHasInteractionVariantActors)interaction).GetInteractionVariantActors()
                    ?.Where(a => !(a is UnlockRestrictionPart) && a.CanUse).ToList() ?? new List<IInteractionVariantActor>();
                if (!needsTool) option = options.Find(a => !ConsumesItem(a));
                if (option == null && maySpendItems) option = options.Find(a => ConsumesItem(a) && IsInStock(a));
                return option != null;
            }

            var itemLocks = ItemLocks(interaction);
            return itemLocks.Count == 0 ? !needsTool : maySpendItems && itemLocks.Exists(IsInStock);
        }

        private static List<IInteractionVariantActor> ItemLocks(InteractionPart interaction)
            => interaction.Owner.Parts.GetAll<InteractionRestrictionPart>().Where(r => !r.IsDisabled)
                .OfType<IInteractionVariantActor>().Where(ConsumesItem).ToList();

        private static bool IsInStock(IInteractionVariantActor actor)
            => actor.RequiredItem != null && Game.Instance.Player.Inventory.Contains(actor.RequiredItem);

        private static bool HasOptions(InteractionPart interaction)
            => interaction is IHasInteractionVariantActors variants && variants.InteractThroughVariants;

        /// <summary>도구 없는 선택지도 RequiredItem 에 도구 이름을 싣는다. 실제 소모 여부는 개수로 가린다.</summary>
        private static bool ConsumesItem(IInteractionVariantActor actor) => actor.RequiredItemsCount > 0;

        /// <summary>이 유닛이 조작에 성공할 확률(0~100). 게임의 판정을 미리 굴리지 않고 능력치로만 구한다.</summary>
        public int GetSuccessChance(BaseUnitEntity unit)
        {
            int unlock = GetUnlockChance(unit);
            if (unlock == 0 || !(Switch is InteractionSkillCheckPart check)) return unlock;

            var skill = check.SkillOverride.IsSkill() ? check.SkillOverride : check.Settings.Skill;
            if (skill == StatType.Unknown) return unlock;
            int difficulty = check.DCOverride != 0 ? check.DCOverride : check.Settings.GetDC();
            return unlock * InteractionHelper.GetInteractionSkillCheckChance(unit, skill, difficulty) / Certain;
        }

        private int GetUnlockChance(BaseUnitEntity unit)
        {
            if (Switch.AlreadyUnlocked || HasOptions(Switch)) return Certain;
            var locks = Entity.Parts.GetAll<InteractionRestrictionPart>().ToList();
            return locks.Count == 0 ? Certain : locks.Max(l => GetUnlockChance(unit, l));
        }

        private static int GetUnlockChance(BaseUnitEntity unit, InteractionRestrictionPart restriction)
        {
            // 게임은 잠금 중 하나만 통과해도 열어 주고, 꺼진 잠금은 통과로 친다.
            if (restriction.IsDisabled) return Certain;
            // 능력치 판정이 없는 잠금은 물어봐도 주사위를 굴리지 않는다.
            if (!(restriction is IInteractionVariantActor actor) || actor.Skill == StatType.Unknown)
                return restriction.CheckRestriction(unit) ? Certain : 0;
            // 소모품만 있으면 통과하는 잠금이 싣는 능력치는 장치 자체의 판정이라 따로 셈한다.
            if (ConsumesItem(actor) && !RollsSkill(restriction)) return IsInStock(actor) ? Certain : 0;
            return restriction.GetUserPriority(unit) < 0
                ? 0
                : InteractionHelper.GetInteractionSkillCheckChance(unit, actor.Skill, actor.InteractionDC ?? 0);
        }

        private static bool RollsSkill(InteractionRestrictionPart restriction)
        {
            for (var type = restriction.GetType(); type != null; type = type.BaseType)
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(SkillUseRestrictionPart<>)) return true;
            return false;
        }
    }
}
