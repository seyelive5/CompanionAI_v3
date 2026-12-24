using System;
using System.Collections.Generic;
using System.Reflection;
using CompanionAI_v3.Logging;
using Kingmaker.Blueprints;
using Code.Enums;
using Code.Mechanics.Actions;
using Kingmaker.Code.Mechanics.Actions;
using Kingmaker.Designers.EventConditionActionSystem.Actions;
using Kingmaker.Designers.Mechanics.Facts;
using Kingmaker.ElementsSystem;
using Kingmaker.Enums;
using Kingmaker.Mechanics.Actions;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Abilities.Components.AreaEffects;
using Kingmaker.UnitLogic.Abilities.Components.Base;
using Kingmaker.UnitLogic.Abilities.Components.TargetCheckers;
using Kingmaker.UnitLogic.Buffs.Blueprints;
using Kingmaker.UnitLogic.Buffs.Components;
using Kingmaker.UnitLogic.Enums;
using Kingmaker.UnitLogic.FactLogic;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.UnitLogic.Mechanics.Components;
using Kingmaker.UnitLogic.Mechanics.Conditions;
using Kingmaker.UnitLogic.Mechanics.Damage;
using UnityEngine;

namespace CompanionAI_v3.Data
{
    /// <summary>
    /// 블루프린트를 끝까지 따라가며 <see cref="AbilityFact"/> 를 모은다.
    /// 액션마다 "누구에게 일어나는가"를 들고 다녀서, 같은 피해·버프라도 적·아군·시전자·사역마를 구분한다.
    /// </summary>
    public static class AbilityFactExtractor
    {
        private enum Subject { Nobody, Caster, Pet, Enemy, Ally, Anyone }

        // 게임이 스스로 붙여 둔 분류 그룹(BlueprintAbilityGroup)
        private const string OverdriveGroup = "4089c282e29f4418aeb926ed4f149689";
        private const string DrugsGroup = "bb1db4866a58483589f80b732dafce93";
        private const string PetCommandGroup = "ebd03dd1480a4abaa561ce4ed9ef9ba5";
        private const int MaxAbilityDepth = 4;

        private static readonly Dictionary<string, AbilityFacts> _cache = new Dictionary<string, AbilityFacts>();
        private static readonly Dictionary<Type, FieldInfo[]> _actionListFields = new Dictionary<Type, FieldInfo[]>();
        private static readonly Dictionary<Type, FieldInfo[]> _actionBranchFields = new Dictionary<Type, FieldInfo[]>();
        private static readonly Dictionary<Type, FieldInfo[]> _abilityReferenceFields = new Dictionary<Type, FieldInfo[]>();

        public static AbilityFacts Get(BlueprintAbility blueprint)
        {
            string guid = blueprint?.AssetGuid;
            if (string.IsNullOrEmpty(guid)) return AbilityFacts.Empty;

            lock (_cache)
            {
                if (_cache.TryGetValue(guid, out var cached)) return cached;
            }

            AbilityFacts facts;
            try
            {
                facts = Extract(blueprint);
            }
            catch (Exception ex)
            {
                Log.Persistence.Error(ex, $"[AbilityFacts] Could not read {blueprint.name} [{guid}]");
                facts = AbilityFacts.Empty;
            }

            lock (_cache) { _cache[guid] = facts; }
            return facts;
        }

        /// <summary>캐시와 예외 처리 없이 바로 읽는다.</summary>
        public static AbilityFacts Extract(BlueprintAbility blueprint)
        {
            var reader = new Reader();
            reader.ReadAbility(blueprint, PrimarySubject(blueprint), 0);
            return new AbilityFacts(reader.Facts, reader.DamageTypes, reader.Dots);
        }

        /// <summary>능력의 "대상"에게 실행되는 액션이 실제로 닿는 유닛.</summary>
        private static Subject PrimarySubject(BlueprintAbility bp)
        {
            if (HasArea(bp))
            {
                switch (bp.AoETargets)
                {
                    case TargetType.Enemy: return Subject.Enemy;
                    case TargetType.Ally: return Subject.Ally;
                    default: return Subject.Anyone;
                }
            }
            if (bp.Range == AbilityRange.Personal) return Subject.Caster;
            if (bp.CanTargetEnemies && bp.CanTargetFriends)
                return bp.EffectOnAlly == AbilityEffectOnUnit.Helpful ? Subject.Anyone : Subject.Enemy;
            if (bp.CanTargetEnemies) return Subject.Enemy;
            if (bp.CanTargetFriends) return Subject.Ally;
            if (bp.CanTargetPoint) return Subject.Nobody;
            return bp.CanTargetSelf ? Subject.Caster : Subject.Nobody;
        }

        private static bool HasArea(BlueprintAbility bp)
            => bp.PatternSettings?.Pattern != null || bp.GetComponent<AbilityTargetsInPattern>() != null
               || bp.AoERadius > 0;

        private static FieldInfo[] FieldsOf(Type type, Dictionary<Type, FieldInfo[]> cache, Predicate<Type> accept)
        {
            lock (cache)
            {
                if (cache.TryGetValue(type, out var known)) return known;

                var found = new List<FieldInfo>();
                for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public
                                 | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (accept(field.FieldType)) found.Add(field);
                    }
                }
                return cache[type] = found.ToArray();
            }
        }

        private static FieldInfo[] ActionLists(Type type)
            => FieldsOf(type, _actionListFields, t => t == typeof(ActionList));

        /// <summary>액션 목록을 담은 작은 묶음의 배열 (무작위 갈래 등).</summary>
        private static FieldInfo[] ActionBranches(Type type)
            => FieldsOf(type, _actionBranchFields,
                t => t.IsArray && t.GetElementType().IsClass && t.GetElementType().IsNested
                     && ActionLists(t.GetElementType()).Length > 0);

        private static FieldInfo[] AbilityReferences(Type type)
            => FieldsOf(type, _abilityReferenceFields,
                t => t == typeof(BlueprintAbilityReference) || t == typeof(BlueprintAbilityReference[]));

        private sealed class Reader
        {
            public AbilityFact Facts;
            public DamageTypeMask DamageTypes;
            public readonly HashSet<DOT> Dots = new HashSet<DOT>();

            private BlueprintAbility _ability;
            private readonly HashSet<string> _visited = new HashSet<string>();
            /// <summary>대상이 된 유닛이 대신 시전하는 능력의 안쪽을 읽고 있는 깊이. 0 이 아니면 옮겨 가는 것은 시전자가 아니라 그 유닛이다.</summary>
            private int _castByTargetDepth;

            private void Add(AbilityFact fact) => Facts |= fact;

            public void ReadAbility(BlueprintAbility bp, Subject target, int depth)
            {
                if (bp == null || depth > MaxAbilityDepth || !_visited.Add($"{bp.AssetGuid}/{target}/{_castByTargetDepth > 0}")) return;

                var outer = _ability;
                _ability = bp;
                if (depth == 0) ReadHeader(bp);

                foreach (var component in bp.ComponentsArray)
                    if (component != null) ReadComponent(component, target, depth);

                _ability = outer;
            }

            private void ReadHeader(BlueprintAbility bp)
            {
                if (bp.AbilityTag == AbilityTag.UsingCombatDrug) Add(AbilityFact.CombatDrug);
                foreach (var group in bp.AbilityGroups)
                {
                    if (group == null) continue;
                    if (group.AssetGuid == OverdriveGroup) Add(AbilityFact.Overdrive);
                    else if (group.AssetGuid == DrugsGroup) Add(AbilityFact.CombatDrug);
                    else if (group.AssetGuid == PetCommandGroup) Add(AbilityFact.PetCommand);
                }
                if (bp.CanTargetOnlyPetUnitsComponent is AbilityCanTargetOnlyPetUnits pets && !pets.Inverted)
                    Add(AbilityFact.TargetsPetOnly);
                if (bp.Range == AbilityRange.Personal && HasArea(bp)) Add(AbilityFact.SelfCentered);
            }

            #region Components

            private void ReadComponent(BlueprintComponent component, Subject target, int depth)
            {
                switch (component)
                {
                    case WarhammerEndTurn end:
                        if (depth == 0) Add(end.clearMPInsteadOfEndingTurn ? AbilityFact.ClearsMP : AbilityFact.EndsTurn);
                        if (end.BuffToCaster != null) ReadBuff(end.BuffToCaster, Subject.Caster, depth);
                        return;
                    case AbilityResourceWounds _:
                        Add(AbilityFact.WoundCost);
                        return;
                    case WeaponReloadLogic _:
                        Add(AbilityFact.Reload);
                        return;
                    case AbilityMultiTarget multi:
                        ReadMultiTarget(multi, depth);
                        return;
                    case AbilityEffectRunActionOnTargetsPet pet:
                        ReadActions(pet.Actions, Subject.Pet, depth);
                        return;
                    case WarhammerAbilityAttackDelivery _:
                    case AbilityDeliverAttackWithWeapon _:
                    case AbilityMeleeBurst _:
                    case AbilityCustomDirectedFirestorm _:
                        AddWeaponHit(target);
                        return;
                    case AbilityCustomBladeDance dance:
                        AddWeaponHit(Subject.Enemy);
                        Add(AbilityFact.SelfCentered);
                        if (!dance.TargetOnlyEnemies) Add(AbilityFact.AllyDamage);
                        return;
                }

                bool runsOnCast = component is AbilityDeliverEffect || component is AbilityApplyEffect
                                  || component is AbilitySelectTarget || component is AbilityExecuteActionOnCast
                                  || component is AbilityLifecycleTriggerCaster;
                if (!runsOnCast) return;

                bool moves = (component is AbilityCustomLogic custom && custom.IsMoveUnit)
                             || component is AbilityLandCombatTeleport || component is AbilityCustomTeleport;
                if (moves && _castByTargetDepth == 0)
                    Add(AbilityFact.MovesCaster);
                ReadNestedActions(component, target, depth);
                ReadNestedAbilities(component, target, depth);
            }

            private void ReadMultiTarget(AbilityMultiTarget multi, int depth)
            {
                foreach (var item in MultiTargetQueue(multi))
                {
                    var bp = item.Ability?.Get();
                    if (bp == null) continue;
                    if (item.Caster != AbilityMultiTarget.CasterType.PetOfCaster)
                    {
                        ReadAbility(bp, PrimarySubject(bp), depth + 1);
                        continue;
                    }
                    Add(AbilityFact.PetEffect);
                    var primary = PrimarySubject(bp);
                    ReadAbility(bp, primary == Subject.Caster ? Subject.Pet : primary, depth + 1);
                }
            }

            private static readonly FieldInfo _multiTargetQueue = typeof(AbilityMultiTarget)
                .GetField("m_AbilityQueue", BindingFlags.Instance | BindingFlags.NonPublic);

            private static List<AbilityMultiTarget.QueueItem> MultiTargetQueue(AbilityMultiTarget multi)
                => _multiTargetQueue?.GetValue(multi) as List<AbilityMultiTarget.QueueItem>
                   ?? new List<AbilityMultiTarget.QueueItem>();

            #endregion

            #region Actions

            /// <summary>이름에 Caster 가 들어간 목록은 시전자에게, 나머지는 현재 대상에게 실행된다.</summary>
            private void ReadNestedActions(object owner, Subject target, int depth)
            {
                foreach (var field in ActionLists(owner.GetType()))
                {
                    bool onCaster = field.Name.IndexOf("OnCaster", StringComparison.Ordinal) >= 0
                                    || field.Name == "m_ActionsAfterMoved";
                    ReadActions(field.GetValue(owner) as ActionList, onCaster ? Subject.Caster : target, depth);
                }
                foreach (var field in ActionBranches(owner.GetType()))
                {
                    if (!(field.GetValue(owner) is Array branches)) continue;
                    foreach (var branch in branches)
                        if (branch != null) ReadNestedActions(branch, target, depth);
                }
            }

            private void ReadNestedAbilities(object owner, Subject target, int depth)
            {
                foreach (var field in AbilityReferences(owner.GetType()))
                {
                    var value = field.GetValue(owner);
                    if (value is BlueprintAbilityReference single) ReadAbility(single.Get(), target, depth + 1);
                    else if (value is BlueprintAbilityReference[] many)
                        foreach (var reference in many) ReadAbility(reference?.Get(), target, depth + 1);
                }
            }

            /// <summary>후광 표식이 붙은 유닛에게만 가는 효과인가. 표식은 거르는 조건이나 안쪽의 첫 조건에 적혀 있다.</summary>
            private static bool IsHaloOnly(ContextActionOnAllUnitsInCombat all)
            {
                foreach (var fact in all.FilterHaveAnyFact)
                    if (fact?.AssetGuid == AbilityFacts.HaloMark) return true;

                var actions = all.Actions?.Actions;
                if (actions == null || actions.Length != 1 || !(actions[0] is Conditional gate) || gate.ConditionsChecker?.Conditions == null) return false;
                foreach (var condition in gate.ConditionsChecker.Conditions)
                    if (condition is ContextConditionHasBuffFromCaster mark && !mark.Not && mark.Buff?.AssetGuid == AbilityFacts.HaloMark) return true;
                return false;
            }

            private void ReadActions(ActionList list, Subject subject, int depth)
            {
                if (list?.Actions == null) return;
                foreach (var action in list.Actions)
                    if (action != null) ReadAction(action, subject, depth);
            }

            private void ReadAction(GameAction action, Subject subject, int depth)
            {
                switch (action)
                {
                    case Conditional conditional:
                        ReadConditional(conditional, subject, depth);
                        return;
                    case ContextActionOnContextCaster onCaster:
                        ReadActions(onCaster.Actions, Subject.Caster, depth);
                        return;
                    case ContextActionOnContextCasterPet onPet:
                        ReadActions(onPet.Actions, Subject.Pet, depth);
                        return;
                    case ContextActionOnAllUnitsInCombat all:
                        Add(AbilityFact.Everywhere);
                        if (IsHaloOnly(all)) Add(AbilityFact.HaloOnly);
                        ReadActions(all.Actions,
                            all.OnlyEnemies ? Subject.Enemy : all.OnlyAllies ? Subject.Ally : Subject.Anyone, depth);
                        return;
                    case ContextActionOnRandomTargetsAround around:
                        MarkSelfCentered(subject);
                        ReadActions(around.Actions,
                            around.OnEnemies ? Subject.Enemy : around.OnlyAllies ? Subject.Ally : Subject.Anyone, depth);
                        return;
                    case ContextActionApplyBuff apply:
                        ReadActions(apply.ActionsOnApply, apply.ToCaster ? Subject.Caster : subject, depth);
                        if (apply.Buff != null) ReadBuff(apply.Buff, apply.ToCaster ? Subject.Caster : subject, depth);
                        return;
                    case ContextActionRunActionOnNearestUnit nearest:
                        ReadActions(nearest.Actions, subject == Subject.Nobody ? Subject.Anyone : subject, depth);
                        return;
                    case ContextActionCastSpell cast:
                        bool byTarget = cast.CastByTarget && subject != Subject.Caster;
                        if (byTarget) _castByTargetDepth++;
                        ReadCast(cast.Spell, subject, depth);
                        if (byTarget) _castByTargetDepth--;
                        return;
                    case CastSpell cast:
                        ReadCast(cast.Ability, subject, depth);
                        return;
                    case AttachBuff attach:
                        if (attach.Buff != null) ReadBuff(attach.Buff, subject, depth);
                        return;
                    case ContextActionSpawnAreaEffect zone:
                        Add(AbilityFact.Zone);
                        ReadZone(zone.AreaEffect, depth);
                        return;
                }

                if (!ReadHarm(action, subject)) Add(DirectFact(action, subject));
                ReadNestedActions(action, subject, depth);
                if (action is ContextActionJumpToTarget || action is ContextActionDeliverAbilityEffectsInContour
                    || action is ContextActionDeliverAbilityEffectsInLineContour)
                {
                    if (subject == Subject.Caster && !(action is ContextActionJumpToTarget)) MarkSelfCentered(subject);
                    ReadDeliveredAbilities(action, depth);
                }
            }

            /// <summary>
            /// 액션이 다른 능력을 시전한다. 광역이면 그 능력의 대상 설정을, 아니면 지금 대상을 따른다.
            /// 사역마에게 시키는 시전은 사역마의 행동이다.
            /// </summary>
            private void ReadCast(BlueprintAbility bp, Subject subject, int depth)
            {
                if (bp == null) return;
                if (subject == Subject.Pet) Add(AbilityFact.PetEffect);
                bool area = HasArea(bp);
                if (area && subject == Subject.Caster) Add(AbilityFact.SelfCentered);
                ReadAbility(bp, area || (subject == Subject.Pet && bp.Range != AbilityRange.Personal)
                    ? PrimarySubject(bp) : subject, depth + 1);
            }

            /// <summary>착지·광역 전달 액션이 부르는 내부 능력은 자기 대상 설정대로 적중한다.</summary>
            private void ReadDeliveredAbilities(GameAction action, int depth)
            {
                bool echo = !(action is ContextActionJumpToTarget);
                if (action is ContextActionDeliverAbilityEffectsInContour) Add(AbilityFact.EchoAround);
                if (action is ContextActionDeliverAbilityEffectsInLineContour) Add(AbilityFact.EchoLine);
                foreach (var field in AbilityReferences(action.GetType()))
                {
                    var value = field.GetValue(action);
                    if (value is BlueprintAbilityReference single) ReadDelivered(single.Get(), echo, depth);
                    else if (value is BlueprintAbilityReference[] many)
                        foreach (var reference in many) ReadDelivered(reference?.Get(), echo, depth);
                }
            }

            private void ReadDelivered(BlueprintAbility bp, bool echo, int depth)
            {
                if (bp == null) return;
                if (echo)
                {
                    // 울림은 칸에 있는 모든 유닛에게 그대로 적용된다.
                    ReadAbility(bp, Subject.Anyone, depth + 1);
                    return;
                }
                var primary = PrimarySubject(bp);
                ReadAbility(bp, primary == Subject.Caster || primary == Subject.Nobody ? Subject.Enemy : primary, depth + 1);
            }

            private void MarkSelfCentered(Subject subject)
            {
                if (subject == Subject.Caster) Add(AbilityFact.SelfCentered);
            }

            private void ReadConditional(Conditional conditional, Subject subject, int depth)
            {
                Subject whenTrue = subject, whenFalse = subject;
                var conditions = conditional.ConditionsChecker?.Conditions;
                if (conditions != null)
                {
                    foreach (var condition in conditions)
                    {
                        var side = SideOf(condition);
                        if (side == Subject.Nobody) continue;
                        var other = side == Subject.Enemy ? Subject.Ally : side == Subject.Ally ? Subject.Enemy : subject;
                        whenTrue = Narrow(subject, condition.Not ? other : side);
                        if (conditions.Length == 1) whenFalse = Narrow(subject, condition.Not ? side : other);
                    }
                }
                ReadActions(conditional.IfTrue, whenTrue, depth);
                ReadActions(conditional.IfFalse, whenFalse, depth);
            }

            private static Subject SideOf(Condition condition)
            {
                switch (condition)
                {
                    case ContextConditionIsEnemy _: return Subject.Enemy;
                    case ContextConditionIsAlly _: return Subject.Ally;
                    case ContextConditionIsCaster _: return Subject.Caster;
                    default: return Subject.Nobody;
                }
            }

            private static Subject Narrow(Subject current, Subject side)
                => current == Subject.Anyone || (current == Subject.Ally && side == Subject.Caster) ? side : current;

            /// <summary>
            /// 체력을 깎는 액션이면 누가 다치는지와 피해 종류를 함께 적는다.
            /// 상처는 체력을 바로 깎아 면역을 거치지 않고, 벨트의 수류탄과 남의 불길을 모은 폭발은 쓸 때까지 종류를 모른다.
            /// </summary>
            private bool ReadHarm(GameAction action, Subject subject)
            {
                switch (action)
                {
                    case ContextActionDealDamage damage:
                        var type = damage.DamageType?.Type ?? DamageType.None;
                        if (AddHarm(subject, AbilityFact.EnemyDamage, type == DamageType.None)) DamageTypes |= ToMask(type);
                        return true;
                    case ContextActionDealWounds _:
                    case ContextActionIncinerate _:
                    case ContextActionShootGrenadeFromBelt _:
                        AddHarm(subject, AbilityFact.EnemyDamage, untyped: true);
                        return true;
                    case ContextActionAttackWithFirstWeaponAbility _:
                    case WarhammerContextActionPerformAttack _:
                        AddWeaponHit(subject);
                        return true;
                    case ContextActionDealDoTDamage burst:
                        if (AddHarm(subject, AbilityFact.EnemyDamage, burst.AllTypes) && !burst.AllTypes) Dots.Add(burst.Type);
                        return true;
                    case ContextActionApplyDOT dot:
                        if (AddHarm(subject, AbilityFact.EnemyDot, untyped: false)) Dots.Add(dot.Type);
                        return true;
                    case ContextActionIntensifyDOT dot:
                        if (AddHarm(subject, AbilityFact.EnemyDot, untyped: false)) Dots.Add(dot.Type);
                        return true;
                    default:
                        return false;
                }
            }

            /// <summary>적이 다치는 경우에만 true.</summary>
            private bool AddHarm(Subject subject, AbilityFact onEnemy, bool untyped)
            {
                var harm = HarmTo(subject, onEnemy);
                Add(harm);
                if ((harm & onEnemy) == 0) return false;
                if (untyped) Add(AbilityFact.UntypedDamage);
                return true;
            }

            private void AddWeaponHit(Subject subject)
            {
                if (AddHarm(subject, AbilityFact.EnemyDamage, untyped: false)) Add(AbilityFact.WeaponDamage);
            }

            private static DamageTypeMask ToMask(DamageType type)
                => type == DamageType.None ? DamageTypeMask.None : (DamageTypeMask)(1 << (int)type);

            private AbilityFact DirectFact(GameAction action, Subject subject)
            {
                switch (action)
                {
                    case ContextActionMoveToCaster _:
                        return subject == Subject.Enemy || subject == Subject.Anyone
                            ? AbilityFact.EnemyDisplace | AbilityFact.EnemyPull : AbilityFact.None;
                    case ContextActionPush _:
                    case ContextActionMoveOutsideZone _:
                        return subject == Subject.Enemy || subject == Subject.Anyone
                            ? AbilityFact.EnemyDisplace : AbilityFact.None;
                    case ContextActionHealTarget _:
                    case ContextActionHealWounds _:
                    case ContextActionMedicae _:
                    case ContextActionHealTraumas _:
                    case HealUnit _:
                        return HelpTo(subject, AbilityFact.AllyHeal, AbilityFact.SelfHeal);
                    case ContextActionStartAdditionalTurn _:
                        return HelpTo(subject, AbilityFact.AllyTurn, AbilityFact.SelfTurn, AbilityFact.PetTurn);
                    case WarhammerContextActionRestoreActionPoints restore:
                        return RestoredPoints(restore, subject);
                    case ContextActionAddBonusAbilityUsage _:
                        return HelpTo(subject, AbilityFact.AllyResource, AbilityFact.SelfBonusUse);
                    case ContextActionRequestEndTurn _:
                        return subject == Subject.Caster ? AbilityFact.EndsTurn : AbilityFact.None;
                    case ContextActionJumpToTarget _:
                        return AbilityFact.MovesCaster;
                    case WarhammerContextActionReloadWeapon _:
                        return subject == Subject.Caster ? AbilityFact.Reload : AbilityFact.None;
                    case ContextActionSpawnMonster _:
                        return AbilityFact.Summon;
                    case ContextActionRemoveBuffsFromGroup remove:
                        return remove.ToCaster || subject == Subject.Caster || subject == Subject.Ally
                            ? AbilityFact.Dispel : AbilityFact.None;
                    default:
                        return AbilityFact.None;
                }
            }

            private static AbilityFact RestoredPoints(WarhammerContextActionRestoreActionPoints restore, Subject subject)
            {
                bool ap = restore.ActionPointsToMax || IsGain(restore.ActionPoints);
                bool mp = restore.MovePointsToMax || IsGain(restore.MovePoints);
                var self = (ap ? AbilityFact.SelfAP : AbilityFact.None) | (mp ? AbilityFact.SelfMP : AbilityFact.None);
                return self == AbilityFact.None ? AbilityFact.None : HelpTo(subject, AbilityFact.AllyResource, self);
            }

            private static bool IsGain(Kingmaker.UnitLogic.Mechanics.ContextValue value)
                => value != null && (!value.IsValueSimple || value.Value > 0);

            #endregion

            #region Buffs and zones

            private void ReadBuff(BlueprintBuff buff, Subject subject, int depth)
            {
                if (depth > MaxAbilityDepth || !_visited.Add($"{buff.AssetGuid}/{subject}")) return;

                Add(GrantedBuff(buff, subject));
                foreach (var component in buff.ComponentsArray)
                {
                    switch (component)
                    {
                        case AddFactContextActions onApply:
                            ReadActions(onApply.Activated, subject, depth + 1);
                            ReadActions(onApply.NewRound, subject, depth + 1);
                            break;
                        case MovedInCombatTrigger moved when subject == Subject.Caster && RemovesItself(moved.Actions, buff):
                            Add(AbilityFact.LostOnMove);
                            break;
                        case AbilityLifecycleTriggerCaster _:
                        case WarhammerDamageTriggerInitiator _:
                        case WarhammerWeaponHitTriggerInitiator _:
                        case WarhammerAfterAttackRollTrigger _:
                            if (subject == Subject.Caster && RemovesItself(component, buff)) Add(AbilityFact.NextAttackBuff);
                            break;
                    }
                }
            }

            private AbilityFact GrantedBuff(BlueprintBuff buff, Subject subject)
            {
                bool hidden = buff.IsHiddenInUI && buff.ComponentsArray.Length == 0;
                bool control = IsHardControl(buff);
                switch (subject)
                {
                    case Subject.Caster:
                        return control ? AbilityFact.SelfHardCC : hidden ? AbilityFact.None : AbilityFact.SelfBuff;
                    case Subject.Pet:
                        return AbilityFact.PetEffect;
                    case Subject.Ally:
                        return control || hidden ? AbilityFact.None : AbilityFact.AllyBuff;
                    case Subject.Enemy:
                        return control ? AbilityFact.EnemyHardCC : hidden ? AbilityFact.None : AbilityFact.EnemyWeaken;
                    case Subject.Anyone:
                        if (control) return AbilityFact.EnemyHardCC;
                        if (hidden) return AbilityFact.None;
                        return _ability?.EffectOnAlly == AbilityEffectOnUnit.Helpful
                            ? AbilityFact.AllyBuff : AbilityFact.EnemyWeaken;
                    default:
                        return AbilityFact.None;
                }
            }

            private static bool IsHardControl(BlueprintBuff buff)
            {
                foreach (var component in buff.ComponentsArray)
                {
                    if (component is HardCrowdControlBuff) return true;
                    if (component is AddMechanicsFeature feature
                        && (feature.Feature == MechanicsFeatureType.CantAct || feature.Feature == MechanicsFeatureType.CantMove))
                        return true;
                    if (component is AddCondition condition
                        && (condition.Condition == UnitCondition.Stunned || condition.Condition == UnitCondition.Prone
                            || condition.Condition == UnitCondition.CantAct || condition.Condition == UnitCondition.CantMove))
                        return true;
                }
                return false;
            }

            private static bool RemovesItself(object owner, BlueprintBuff buff)
            {
                foreach (var field in ActionLists(owner.GetType()))
                    if (RemovesItself(field.GetValue(owner) as ActionList, buff)) return true;
                return false;
            }

            private static bool RemovesItself(ActionList list, BlueprintBuff buff)
            {
                if (list?.Actions == null) return false;
                foreach (var action in list.Actions)
                {
                    if (action is ContextActionRemoveSelf) return true;
                    if (action is ContextActionRemoveBuff remove && remove.Buff == buff) return true;
                    if (action != null && RemovesItself((object)action, buff)) return true;
                }
                return false;
            }

            private void ReadZone(BlueprintAbilityAreaEffect zone, int depth)
            {
                if (zone == null || depth > MaxAbilityDepth || !_visited.Add(zone.AssetGuid)) return;

                foreach (var component in zone.ComponentsArray)
                {
                    if (component is AbilityAreaEffectRunAction run)
                    {
                        ReadActions(run.UnitEnter, ZoneSubject(), depth + 1);
                        ReadActions(run.Round, ZoneSubject(), depth + 1);
                        ReadActions(run.UnitMove, ZoneSubject(), depth + 1);
                    }
                    else if (component is AbilityAreaEffectBuff inside && inside.Buff != null)
                    {
                        ReadBuff(inside.Buff, ZoneSubject(), depth + 1);
                    }
                }
            }

            private Subject ZoneSubject()
            {
                if (_ability.EffectOnAlly == AbilityEffectOnUnit.Helpful && _ability.EffectOnEnemy != AbilityEffectOnUnit.Harmful)
                    return Subject.Ally;
                return _ability.EffectOnEnemy == AbilityEffectOnUnit.Harmful && _ability.EffectOnAlly == AbilityEffectOnUnit.None
                    ? Subject.Enemy : Subject.Anyone;
            }

            #endregion

            #region Subject → fact

            private static AbilityFact HarmTo(Subject subject, AbilityFact onEnemy)
            {
                switch (subject)
                {
                    case Subject.Caster: return AbilityFact.SelfDamage;
                    case Subject.Ally: return AbilityFact.AllyDamage;
                    case Subject.Pet: return AbilityFact.PetEffect;
                    case Subject.Anyone: return onEnemy | AbilityFact.AllyDamage;
                    default: return onEnemy;
                }
            }

            private static AbilityFact HelpTo(Subject subject, AbilityFact ally, AbilityFact self,
                AbilityFact pet = AbilityFact.PetEffect)
            {
                switch (subject)
                {
                    case Subject.Caster: return self;
                    case Subject.Pet: return pet | AbilityFact.PetEffect;
                    case Subject.Ally:
                    case Subject.Anyone: return ally;
                    default: return AbilityFact.None;
                }
            }

            #endregion
        }
    }
}
