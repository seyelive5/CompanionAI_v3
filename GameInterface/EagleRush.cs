using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility;
using UnityEngine;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 사이버 독수리의 일격 — 시작 칸으로 날아간 뒤 끝 칸까지 곧게 돌진하며 그 길 위의 적을 모두 벤다.
    /// 시작 칸까지 가는 길은 피해를 주지 않고 곧지 않아도 되므로, 돌진 방향은 독수리가 지금 있는 자리와 상관없다.
    ///
    /// 게임 규칙
    ///   시작 칸: 주인이 볼 수 있어야 한다. 사거리는 보통 때 독수리 자리에서 재고, 활공 중에는 제한이 없다.
    ///   끝 칸  : 시작 칸에서 독수리의 이동력 안, 독수리가 설 수 있는 빈 칸. 시야는 필요 없다.
    /// 판에 옮겨 적은 지형(RushBoard)으로 모든 시작·끝 칸을 견주고, 쓸 수 있는지와 맞는 적은 게임의 돌진 계산으로 확정한다.
    /// </summary>
    public static class EagleRush
    {
        /// <summary>
        /// 활공 중에는 어디서든 시작할 수 있다. 트인 곳에서는 첫 적에게서 더 물러나도 맞는 적이 늘지 않으므로 이만큼만 보고,
        /// 지형에 막힌 길이 있을 때만 돌진 거리까지 물러나 다시 찾는다.
        /// </summary>
        private const int SoaringStartTiles = 3;
        /// <summary>
        /// 맞을 적 수가 같은 후보 가운데 게임의 길찾기로 확인할 수. 지형이 막지 않으면 처음 몇 개에서 정해지고,
        /// 많이 맞는 후보가 모두 벽에 막히면 이만큼 보고 적 수가 하나 적은 후보로 넘어간다.
        /// </summary>
        private const int TrialsPerLevel = 30;

        public struct Route
        {
            public Vector3 From;
            public Vector3 To;
            public int Hits;
        }

        private struct Line
        {
            public CustomGridNodeBase Start;
            public CustomGridNodeBase End;
        }

        /// <summary>가장 많은 적을 지나는 경로. canOrder 는 주인이 그 칸을 시작점으로 고를 수 있는지 답한다.</summary>
        public static Route? Find(
            AbilityData command, BaseUnitEntity eagle, List<BaseUnitEntity> enemies, Func<CustomGridNodeBase, bool> canOrder)
        {
            try
            {
                var strike = CombatAPI.GetSecondTargetAbility(command);
                if (strike == null || eagle == null || enemies.Count == 0) return null;

                int reach = strike.RangeCells;
                var trial = new Trial(command, strike, eagle, enemies, canOrder);
                // 사거리를 사역마에게서 재는 명령만 기준 칸을 준다. 활공 판은 주지 않는다.
                if (command.TryGetCasterNodeForDistanceCalculation(out var eagleCell))
                    return PickBest(Terrain.Around(eagleCell, command.RangeCells, reach, eagle, enemies), 0, trial, out _);

                var close = Terrain.AroundEnemies(SoaringStartTiles, reach, eagle, enemies);
                var best = PickBest(close, 0, trial, out bool blocked);
                if (!blocked) return best;
                var far = Terrain.AroundEnemies(reach, reach, eagle, enemies, except: close);
                return PickBest(far, best?.Hits ?? 0, trial, out _) ?? best;
            }
            catch (Exception ex)
            {
                Log.Engine.Error(ex, $"[EagleRush] Route search failed for {command?.Name}");
                return null;
            }
        }

        /// <summary>계획해 둔 돌진을 이제 할 수 없거나 해도 헛일인 이유. 문제가 없으면 null.</summary>
        public static string WhyStale(AbilityData command, Vector3 from, Vector3 to, List<BaseUnitEntity> enemies)
        {
            var strike = CombatAPI.GetSecondTargetAbility(command);
            if (strike == null) return "the eagle can't rush";
            if (!CombatAPI.CanUseAbilityOnPoint(command, from, out string reason)) return $"start cell is unusable ({reason})";
            if (!CombatAPI.CanTargetPointFromPosition(strike, NodeAt(from), to, out reason)) return $"landing cell is unusable ({reason})";
            if (!CanReachStart(command, strike.Caster as BaseUnitEntity, NodeAt(from))) return "the eagle can't fly to the start cell";
            return enemies != null && CombatAPI.CountEnemiesInPattern(strike, to, from, enemies) == 0 ? "no enemy on the rush line" : null;
        }

        /// <summary>활공 중에는 시작 칸으로 곧바로 옮겨지므로 길이 필요 없다.</summary>
        private static bool CanReachStart(AbilityData command, BaseUnitEntity eagle, CustomGridNodeBase start)
            => !command.TryGetCasterNodeForDistanceCalculation(out _) || CanFlyTo(eagle, start);

        /// <summary>독수리가 이 칸까지 날아갈 길이 있는가. 유닛은 넘어 다니지만 지형으로 끊긴 곳에는 가지 못한다.</summary>
        public static bool CanFlyTo(BaseUnitEntity eagle, CustomGridNodeBase cell)
        {
            if (eagle.MaybeMovementAgent == null) return false;
            if (cell == eagle.CurrentUnwalkableNode) return true;

            const float unlimited = -1f;
            var path = TurnBasedPathfindingService.Instance.FindPathTB_Blocking_Cached(
                eagle.MaybeMovementAgent, eagle.Position, cell.Vector3Position, unlimited,
                ignoreThreateningAreaCost: true, ignoreBlockers: true).path;
            return path.Count > 0 && path[path.Count - 1] == cell;
        }

        #region 후보 찾기

        /// <summary>시작·끝 칸이 될 수 있는 구역의 지형. RushBoard 가 읽을 배열로 옮긴다.</summary>
        private sealed class Terrain
        {
            private readonly int _reach;
            /// <summary>끊긴 이웃 칸도 넘어 다니는 유닛인가. 게임의 길찾기와 같은 판정이다.</summary>
            private readonly bool _crossesCuts;
            private readonly BaseUnitEntity _eagle;
            private readonly List<BaseUnitEntity> _enemies;
            private readonly HashSet<CustomGridNodeBase> _starts = new HashSet<CustomGridNodeBase>();
            private readonly CustomGridGraph _graph;
            private Vector2Int _min;
            private int _depth;

            private Terrain(int reach, BaseUnitEntity eagle, List<BaseUnitEntity> enemies)
            {
                _reach = reach;
                _eagle = eagle;
                _enemies = enemies;
                _graph = (CustomGridGraph)eagle.CurrentUnwalkableNode.Graph;
                _crossesCuts = eagle.CanPassCovers();
            }

            public static Terrain Around(CustomGridNodeBase eagleCell, int range, int reach, BaseUnitEntity eagle, List<BaseUnitEntity> enemies)
            {
                var terrain = new Terrain(reach, eagle, enemies);
                terrain.AddStartsAround(eagleCell, range);
                // 독수리가 있는 곳과 지형으로 끊긴 구역에는 날아갈 수 없다.
                if (!terrain._crossesCuts) terrain._starts.RemoveWhere(cell => cell.Area != eagleCell.Area);
                return terrain;
            }

            public static Terrain AroundEnemies(
                int range, int reach, BaseUnitEntity eagle, List<BaseUnitEntity> enemies, Terrain except = null)
            {
                var terrain = new Terrain(reach, eagle, enemies);
                foreach (var enemy in enemies)
                {
                    foreach (var cell in enemy.GetOccupiedNodes()) terrain.AddStartsAround(cell, range);
                }
                if (except != null) terrain._starts.ExceptWith(except._starts);
                return terrain;
            }

            private void AddStartsAround(CustomGridNodeBase center, int tiles)
            {
                var origin = center.CoordinatesInGrid;
                for (int x = -tiles; x <= tiles; x++)
                {
                    for (int z = -tiles; z <= tiles; z++)
                    {
                        if (CustomGraphHelper.GetWarhammerLength(new Vector2Int(x, z)) > tiles) continue;
                        var node = _graph.GetNode(origin.x + x, origin.y + z);
                        if (node != null) _starts.Add(node);
                    }
                }
            }

            /// <summary>floor 명보다 많은 적을 지나는 길을 찾을 판. 시작할 칸이 없으면 null.</summary>
            public RushBoard ToBoard(int floor)
            {
                if (_starts.Count == 0) return null;

                _min = new Vector2Int(int.MaxValue, int.MaxValue);
                var max = new Vector2Int(int.MinValue, int.MinValue);
                foreach (var start in _starts)
                {
                    _min = Vector2Int.Min(_min, start.CoordinatesInGrid);
                    max = Vector2Int.Max(max, start.CoordinatesInGrid);
                }
                _min -= new Vector2Int(_reach, _reach);
                max += new Vector2Int(_reach, _reach);
                _depth = max.y - _min.y + 1;

                var cells = new int[(max.x - _min.x + 1) * _depth];
                var links = new byte[cells.Length];
                var crowd = new int[cells.Length];
                for (int i = 0; i < cells.Length; i++)
                {
                    var node = NodeAt(i);
                    cells[i] = Read(node);
                    if (cells[i] != RushBoard.Blocked) links[i] = ReadLinks(node);
                }
                for (int i = 0; i < _enemies.Count; i++) PlaceEnemy(i, max, cells, crowd);

                var board = new RushBoard(cells, links, crowd, _depth, _reach, _enemies.Count, floor);
                foreach (var start in _starts) board.AddStart(IndexOf(start.XCoordinateInGrid, start.ZCoordinateInGrid));
                return board;
            }

            private int Read(CustomGridNodeBase node)
            {
                if (node == null || !node.Walkable) return RushBoard.Blocked;
                return node.TryGetUnit(out var unit) && unit != _eagle ? RushBoard.Taken : RushBoard.Free;
            }

            private byte ReadLinks(CustomGridNodeBase node)
            {
                if (_crossesCuts) return byte.MaxValue;
                int links = 0;
                for (int direction = 0; direction < 8; direction++)
                {
                    if (node.HasConnectionInDirection(direction)) links |= 1 << direction;
                }
                return (byte)links;
            }

            private void PlaceEnemy(int enemy, Vector2Int max, int[] cells, int[] crowd)
            {
                foreach (var node in _enemies[enemy].GetOccupiedNodes())
                {
                    var cell = node.CoordinatesInGrid;
                    for (int x = Math.Max(cell.x - 1, _min.x); x <= Math.Min(cell.x + 1, max.x); x++)
                    {
                        for (int z = Math.Max(cell.y - 1, _min.y); z <= Math.Min(cell.y + 1, max.y); z++) crowd[IndexOf(x, z)]++;
                    }
                    if (cell.x >= _min.x && cell.y >= _min.y && cell.x <= max.x && cell.y <= max.y) cells[IndexOf(cell.x, cell.y)] = enemy;
                }
            }

            private int IndexOf(int x, int z) => (x - _min.x) * _depth + z - _min.y;

            public CustomGridNodeBase NodeAt(int index) => _graph.GetNode(_min.x + index / _depth, _min.y + index % _depth);

        }

        private static CustomGridNodeBase NodeAt(Vector3 position) => position.GetNearestNodeXZ() as CustomGridNodeBase;

        #endregion

        #region 확정

        /// <param name="floor">이보다 많은 적을 지나는 길만 찾는다.</param>
        /// <param name="blocked">고른 길보다 많은 적을 지날 길이 지형에 막혀 있었는가.</param>
        private static Route? PickBest(Terrain terrain, int floor, Trial trial, out bool blocked)
        {
            blocked = false;
            var board = terrain.ToBoard(floor);
            if (board == null) return null;

            Route? best = null;
            for (int hits = board.MostHits; hits > (best?.Hits ?? floor); hits--)
            {
                int trials = 0;
                foreach (var line in trial.Order(board.LinesThrough(hits).ConvertAll(l => new Line { Start = terrain.NodeAt(l.Start), End = terrain.NodeAt(l.End) })))
                {
                    if (!trial.CanStart(line.Start)) continue;
                    if (++trials > TrialsPerLevel) break;

                    int actual = trial.CountHits(line);
                    if (actual <= (best?.Hits ?? floor) || !trial.CanReachStart(line.Start)) continue;
                    best = new Route { From = line.Start.Vector3Position, To = line.End.Vector3Position, Hits = actual };
                    if (actual >= hits) break;
                }
            }
            blocked = board.WasBlockedAbove(best?.Hits ?? floor);
            return best;
        }

        /// <summary>한 번의 탐색 동안 게임에 물어본 답을 칸마다 기억한다.</summary>
        private sealed class Trial
        {
            private readonly AbilityData _command;
            private readonly AbilityData _strike;
            private readonly BaseUnitEntity _eagle;
            private readonly List<BaseUnitEntity> _enemies;
            private readonly Func<CustomGridNodeBase, bool> _canOrder;
            private readonly Dictionary<CustomGridNodeBase, bool> _startable = new Dictionary<CustomGridNodeBase, bool>();
            private readonly Dictionary<CustomGridNodeBase, bool> _reachable = new Dictionary<CustomGridNodeBase, bool>();
            private readonly Dictionary<CustomGridNodeBase, int> _danger = new Dictionary<CustomGridNodeBase, int>();

            public Trial(AbilityData command, AbilityData strike, BaseUnitEntity eagle, List<BaseUnitEntity> enemies,
                Func<CustomGridNodeBase, bool> canOrder)
            {
                _command = command;
                _strike = strike;
                _eagle = eagle;
                _enemies = enemies;
                _canOrder = canOrder;
            }

            /// <summary>내려앉은 뒤 덜 위험한 순서.</summary>
            public List<Line> Order(List<Line> lines)
            {
                lines.Sort((a, b) => GetDanger(a.End).CompareTo(GetDanger(b.End)));
                return lines;
            }

            public bool CanStart(CustomGridNodeBase start)
                => Remember(_startable, start, () => _eagle.CanStandHere(start) && _canOrder(start));

            public int CountHits(Line line)
            {
                Vector3 to = line.End.Vector3Position;
                return CombatAPI.CanTargetPointFromPosition(_strike, line.Start, to, out _)
                    ? CombatAPI.CountEnemiesInPattern(_strike, to, line.Start.Vector3Position, _enemies)
                    : 0;
            }

            public bool CanReachStart(CustomGridNodeBase start)
                => Remember(_reachable, start, () => EagleRush.CanReachStart(_command, _eagle, start));

            /// <summary>끝 칸에 맞닿은 적의 수. 피해 지대면 모든 적에게 둘러싸인 것만큼 나쁘게 본다.</summary>
            private int GetDanger(CustomGridNodeBase end)
            {
                if (_danger.TryGetValue(end, out int danger)) return danger;
                foreach (var enemy in _enemies)
                {
                    if (WarhammerGeometryUtils.DistanceToInCells(end.Vector3Position, _eagle.SizeRect, enemy.Position, enemy.SizeRect) <= 1)
                        danger++;
                }
                if (CombatAPI.IsPositionInHazardZone(end.Vector3Position, _eagle)) danger += _enemies.Count;
                return _danger[end] = danger;
            }

            private static bool Remember(Dictionary<CustomGridNodeBase, bool> answers, CustomGridNodeBase cell, Func<bool> ask)
            {
                if (!answers.TryGetValue(cell, out bool answer)) answers[cell] = answer = ask();
                return answer;
            }
        }

        #endregion
    }
}
