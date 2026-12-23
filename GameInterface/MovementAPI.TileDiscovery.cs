using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker;
using Kingmaker.AI;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Parts;
using Pathfinding;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    public static partial class MovementAPI
    {
        #region Tick Move Variants (게임 DecisionContext 권위 데이터)

        // CompanionAIDecisionNode가 ProcessTurn 직전에 게임의 UnitMoveVariants.cells를 등록.
        // 게임 실행기(TaskNodeSetupMoveCommand)가 실제로 수락하는 도달성/IsCanStand의 원본이므로,
        // 즉시 실행할 이동 목적지 선택(대피 등)은 자체 재계산보다 이 데이터를 우선해야 발산이 없다.
        // (자체 FindAllReachableTilesWithThreatsSync는 100ms 타임아웃 시 player 폴백 —
        //  실증: AoE 대피 3유닛의 목적지가 전부 게임 변형에 부재 → 1칸 못미쳐 AoE 안 착지)
        private static string _tickVariantsUnitId;
        private static Dictionary<GraphNode, WarhammerPathAiCell> _tickVariantsCells;

        /// <summary>게임 틱의 UnitMoveVariants 등록 (decision node 전용, ProcessTurn 동안만 유효)</summary>
        public static void SetTickMoveVariants(BaseUnitEntity unit, Dictionary<GraphNode, WarhammerPathAiCell> cells)
        {
            if (unit == null || cells == null || cells.Count == 0)
            {
                _tickVariantsUnitId = null;
                _tickVariantsCells = null;
                return;
            }
            _tickVariantsUnitId = unit.UniqueId;
            _tickVariantsCells = cells;
        }

        /// <summary>틱 이동 변형 해제 — decision node 가 ProcessTurn 종료(finally) 시 호출, stale 참조 방지</summary>
        public static void ClearTickMoveVariants()
        {
            _tickVariantsUnitId = null;
            _tickVariantsCells = null;
        }

        /// <summary>현재 틱의 게임 이동 변형 조회 — 해당 유닛 것이 아니거나 없으면 null (호출자는 자체 계산 폴백)</summary>
        public static Dictionary<GraphNode, WarhammerPathAiCell> GetTickMoveVariants(BaseUnitEntity unit)
        {
            if (unit == null || _tickVariantsCells == null) return null;
            return _tickVariantsUnitId == unit.UniqueId ? _tickVariantsCells : null;
        }

        #endregion

        #region Tile Discovery

        /// <summary>
        /// 끊긴 다리나 닫힌 문에 막히지 않고 걸어서 이어진 곳에 있는 적이 하나라도 있는가. 유닛이 길목을 막은 것은 따지지 않는다.
        /// </summary>
        public static bool IsConnectedToAny(BaseUnitEntity unit, List<BaseUnitEntity> targets)
        {
            var start = unit.CurrentUnwalkableNode;
            if (start == null || !start.Walkable) return true;

            bool IsConnected(CustomGridNodeBase node) => node.Walkable && node.Area == start.Area;
            return targets.Exists(target =>
            {
                var node = target != null && target.IsConscious ? target.CurrentUnwalkableNode : null;
                if (node == null) return false;
                // 포탑처럼 걸을 수 없는 칸에 선 적은 둘레의 칸으로 판단한다.
                return node.Walkable
                    ? IsConnected(node)
                    : GridAreaHelper.GetNodesSpiralAround(node, target.SizeRect, 1).Any(IsConnected);
            });
        }

        public static Dictionary<GraphNode, WarhammerPathPlayerCell> FindAllReachableTilesSync(
            BaseUnitEntity unit,
            float? maxAP = null)
        {
            // 경로 계산 자체는 묶인 유닛에게도 칸을 돌려주지만, 게임은 실제 이동 단계에서 거부한다.
            if (unit == null || !CombatAPI.CanMove(unit)) return new Dictionary<GraphNode, WarhammerPathPlayerCell>();

            try
            {
                float ap = maxAP ?? unit.CombatState?.ActionPointsBlue ?? 0f;
                if (ap <= 0) return new Dictionary<GraphNode, WarhammerPathPlayerCell>();

                var agent = unit.View?.MovementAgent;
                if (agent == null) return new Dictionary<GraphNode, WarhammerPathPlayerCell>();

                var tiles = TurnBasedPathfindingService.Instance.FindAllReachableTiles_Blocking(
                    agent,
                    unit.Position,
                    ap,
                    ignoreThreateningAreaCost: false
                );

                if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Found {tiles?.Count ?? 0} reachable tiles");
                return tiles ?? new Dictionary<GraphNode, WarhammerPathPlayerCell>();
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[MovementAPI] FindAllReachableTilesSync error");
                return new Dictionary<GraphNode, WarhammerPathPlayerCell>();
            }
        }

        /// <summary>
        /// ★ v3.8.13: AI용 패스파인딩 - 경로 위협 데이터 포함 (ProvokedAttacks, EnteredAoE, StepsInsideDamagingAoE)
        /// ★ v3.8.15: 캐싱 추가 - 한 턴에 한 번만 계산하여 스터터링 방지
        ///
        /// 게임의 AI와 동일한 메서드 사용 (AiAreaScanner.FindAllReachableNodesAsync 참조)
        ///
        /// 핵심 차이점:
        /// - FindAllReachableTilesSync: WarhammerPathPlayerCell 반환 (위협 데이터 없음)
        /// - FindAllReachableTilesWithThreatsSync: WarhammerPathAiCell 반환 (위협 데이터 포함)
        /// </summary>
        public static Dictionary<GraphNode, WarhammerPathAiCell> FindAllReachableTilesWithThreatsSync(
            BaseUnitEntity unit,
            float? maxAP = null)
        {
            if (unit == null || !CombatAPI.CanMove(unit)) return new Dictionary<GraphNode, WarhammerPathAiCell>();

            try
            {
                float ap = maxAP ?? unit.CombatState?.ActionPointsBlue ?? 0f;
                if (ap <= 0) return new Dictionary<GraphNode, WarhammerPathAiCell>();

                string unitId = unit.UniqueId;
                int currentTurn = Game.Instance?.TurnController?.CombatRound ?? -1;

                // ★ v3.8.78: 2-슬롯 LRU 캐시 체크
                if (_cachedAiTiles1 != null && _cachedUnitId1 == unitId &&
                    _cachedTurnNumber1 == currentTurn && Math.Abs(_cachedAP1 - ap) < 0.1f)
                {
                    _lastUsedSlot = 1;
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Cache HIT slot1 (AP={ap:F1}, {_cachedAiTiles1.Count} tiles)");
                    return _cachedAiTiles1;
                }
                if (_cachedAiTiles2 != null && _cachedUnitId2 == unitId &&
                    _cachedTurnNumber2 == currentTurn && Math.Abs(_cachedAP2 - ap) < 0.1f)
                {
                    _lastUsedSlot = 2;
                    if (Main.IsDebugEnabled) Log.Engine.Debug($"[MovementAPI] {unit.CharacterName}: Cache HIT slot2 (AP={ap:F1}, {_cachedAiTiles2.Count} tiles)");
                    return _cachedAiTiles2;
                }

                var agent = unit.View?.MovementAgent;
                if (agent == null) return new Dictionary<GraphNode, WarhammerPathAiCell>();

                // ★ 게임 AI와 동일: 먼저 위협 데이터 수집
                var threatsDict = AiBrainHelper.GatherThreatsData(unit);

                // 게임의 AI 경로탐색은 완료를 다음 게임 스텝의 메인 스레드에서 알려 주므로 여기서 기다리면 끝나지 않는다.
                // 바로 계산되는 플레이어 경로에 칸별 위협 데이터를 입혀 쓴다.
                var tiles = ConvertToAiCells(FindAllReachableTilesSync(unit, maxAP), threatsDict);
                CacheAiTiles(unitId, ap, currentTurn, tiles);
                return tiles;
            }
            catch (Exception ex)
            {
                if (Main.IsDebugEnabled) Log.Engine.Error(ex, $"[MovementAPI] FindAllReachableTilesWithThreatsSync error");
                return ConvertToAiCells(FindAllReachableTilesSync(unit, maxAP));
            }
        }

        /// <summary>이번에 가서 설 수 있는 칸을 안전한 칸부터, 이동 거리가 짧은 순서로. 지금 서 있는 칸과 새로 위험해지는 칸은 뺀다.</summary>
        public static List<CustomGridNodeBase> FindStandableNodesByDistance(BaseUnitEntity unit, float mp)
        {
            var tiles = FindAllReachableTilesSync(unit, mp);
            var nodes = new List<CustomGridNodeBase>();
            foreach (var tile in tiles)
            {
                if (!tile.Value.IsCanStand || !(tile.Key is CustomGridNodeBase node) || node == unit.CurrentUnwalkableNode) continue;
                if (CombatAPI.EntersHazard(node.Vector3Position, unit)) continue;
                nodes.Add(node);
            }
            return nodes.OrderBy(node => CombatAPI.IsPositionInHazardZone(node.Vector3Position, unit)).ThenBy(node => tiles[node].Length).ToList();
        }

        /// <summary>
        /// ★ v3.8.13: WarhammerPathPlayerCell → WarhammerPathAiCell 변환 (폴백용)
        /// ★ v3.9.42: threatsDict가 있으면 각 노드의 AoE/AoO 위협 데이터 복원
        /// </summary>
        private static Dictionary<GraphNode, WarhammerPathAiCell> ConvertToAiCells(
            Dictionary<GraphNode, WarhammerPathPlayerCell> playerCells,
            Dictionary<GraphNode, AiBrainHelper.ThreatsInfo> threatsDict = null)
        {
            var result = new Dictionary<GraphNode, WarhammerPathAiCell>();
            if (playerCells == null) return result;

            int threatsRestored = 0;
            foreach (var kvp in playerCells)
            {
                var pc = kvp.Value;
                var node = pc.Node as CustomGridNodeBase;
                if (node == null) continue;

                int enteredAoE = 0;
                int stepsInsideDamagingAoE = 0;
                int provokedAttacks = 0;

                // ★ v3.9.42: threatsDict에서 해당 노드의 위협 데이터 조회
                if (threatsDict != null && threatsDict.TryGetValue(kvp.Key, out var threats))
                {
                    if (threats.aes != null) enteredAoE = threats.aes.Count;
                    if (threats.dmgOnMoveAes != null) stepsInsideDamagingAoE = threats.dmgOnMoveAes.Count;
                    if (threats.aooUnits != null) provokedAttacks = threats.aooUnits.Count;
                    if (enteredAoE > 0 || stepsInsideDamagingAoE > 0 || provokedAttacks > 0)
                        threatsRestored++;
                }

                result[kvp.Key] = new WarhammerPathAiCell(
                    pc.Position,
                    pc.DiagonalsCount,
                    pc.Length,
                    pc.Node,
                    pc.ParentNode,
                    pc.IsCanStand,
                    enteredAoE,
                    stepsInsideDamagingAoE,
                    provokedAttacks
                );
            }

            if (threatsRestored > 0 && Main.IsDebugEnabled)
                Log.Engine.Debug($"[MovementAPI] ConvertToAiCells: Restored threat data for {threatsRestored}/{result.Count} tiles");

            return result;
        }

        #endregion
    }
}
