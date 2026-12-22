using System.Linq;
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
               && (Switch != null ? IsUsable(Switch) : Structure.CanBeAttackedDirectly && Structure.IsIntactDestructible());

        public static bool IsUsable(InteractionPart interaction)
            => interaction.Type == InteractionType.Approach && !interaction.HasVisibleTrap() && interaction.CanInteract()
               && (!(interaction is InteractionSkillCheckPart check) || !check.AlreadyUsed || (check.IsFailed && !AllowsOneTry(check)))
               && TryFindFreeOption(interaction, out _);

        /// <summary>실패하면 다시 굴릴 수 없거나, 그 뒤로는 소모품을 써야 하는 장치인가.</summary>
        private static bool AllowsOneTry(InteractionSkillCheckPart check)
            => check.Settings.OnlyCheckOnce || check.Settings.InteractOnlyWithToolAfterFail;

        public bool HasSingleChance => Switch is InteractionSkillCheckPart check && AllowsOneTry(check);

        /// <summary>
        /// 조작 명령. 플레이어 입력용 표시(IsSynchronized)를 붙이면 버퍼에 들어가 늦게 시작되고,
        /// 그 사이 모드는 명령이 끝난 줄 알고 다음 행동으로 넘어간다.
        /// </summary>
        public static UnitInteractWithObjectParams CreateCommand(InteractionPart interaction)
        {
            TryFindFreeOption(interaction, out var option);
            return new UnitInteractWithObjectParams(interaction, option);
        }

        /// <summary>
        /// 소모품을 쓰지 않고 조작하는 방법. 선택지가 있는 장치에서 선택지를 정하지 않으면 게임이 딸린 잠금을 모두 정산해
        /// 의식 도구나 만능열쇠가 빠진다. 선택지가 없는 장치에 소모품 잠금이 달려 있으면 공짜로 조작할 방법이 없다.
        /// </summary>
        private static bool TryFindFreeOption(InteractionPart interaction, out IInteractionVariantActor option)
        {
            option = null;
            if (HasOptions(interaction))
            {
                option = ((IHasInteractionVariantActors)interaction).GetInteractionVariantActors()
                    ?.FirstOrDefault(a => !(a is UnlockRestrictionPart) && a.CanUse && !ConsumesItem(a));
                return option != null;
            }
            return !interaction.Owner.Parts.GetAll<InteractionRestrictionPart>()
                .Any(r => !r.IsDisabled && r is IInteractionVariantActor a && ConsumesItem(a));
        }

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
            return restriction.GetUserPriority(unit) < 0
                ? 0
                : InteractionHelper.GetInteractionSkillCheckChance(unit, actor.Skill, actor.InteractionDC ?? 0);
        }
    }
}
