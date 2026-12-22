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
    /// 돌아가지 않아도 되는 경로(OpenCharge)로 모든 시작·끝 칸을 견주고, 쓸 수 있는지와 맞는 적은 게임의 돌진 계산으로 확정한다.
    /// </summary>
    public static class EagleRush
    {
        /// <summary>활공 중에는 어디서든 시작할 수 있다. 첫 적에게서 더 물러나도 맞는 적은 늘지 않으므로 이만큼만 본다.</summary>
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

                var lines = new Board(command, strike.RangeCells, eagle, enemies).CollectLines();
                return PickBest(lines, new Trial(command, strike, eagle, enemies, canOrder));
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

        /// <summary>시작 칸에서 끝 칸까지 가는 길. 칸은 시작 칸에서 떨어진 배열 번호, 걸음은 앞 칸에서 본 이웃 번호.</summary>
        private struct Ride
        {
            public int[] Cells;
            public int[] Steps;
            public int End => Cells[Cells.Length - 1];
        }

        /// <summary>시작·끝 칸이 될 수 있는 구역을 옮겨 적은 판. 수십만 번 읽으므로 배열에 담는다.</summary>
        private sealed class Board
        {
            private const int Free = -1;
            /// <summary>유닛이 있어 내려앉지 못하지만 지나갈 수는 있는 칸.</summary>
            private const int Taken = -2;
            private const int Blocked = -3;

            private readonly int _reach;
            /// <summary>끊긴 이웃 칸도 넘어 다니는 유닛인가. 게임의 길찾기와 같은 판정이다.</summary>
            private readonly bool _crossesCuts;
            private readonly List<BaseUnitEntity> _enemies;
            private readonly HashSet<CustomGridNodeBase> _starts = new HashSet<CustomGridNodeBase>();
            private readonly CustomGridGraph _graph;
            private readonly Vector2Int _min;
            private readonly int _depth;
            /// <summary>칸마다 적의 번호(0 이상) 또는 Free/Taken/Blocked.</summary>
            private readonly int[] _cells;
            /// <summary>칸마다 이어진 이웃 번호의 비트. 얇은 벽·난간·단차로 끊긴 이웃은 빠진다.</summary>
            private readonly byte[] _links;
            /// <summary>칸마다 맞닿은 적 칸의 수.</summary>
            private readonly int[] _crowd;
            private readonly int[] _lastLine;
            private int _line;

            public Board(AbilityData command, int reach, BaseUnitEntity eagle, List<BaseUnitEntity> enemies)
            {
                _reach = reach;
                _enemies = enemies;
                _lastLine = new int[enemies.Count];
                _graph = (CustomGridGraph)eagle.CurrentUnwalkableNode.Graph;
                _crossesCuts = eagle.CanPassCovers();
                CollectStarts(command);

                _min = new Vector2Int(int.MaxValue, int.MaxValue);
                var max = new Vector2Int(int.MinValue, int.MinValue);
                foreach (var start in _starts)
                {
                    _min = Vector2Int.Min(_min, start.CoordinatesInGrid);
                    max = Vector2Int.Max(max, start.CoordinatesInGrid);
                }
                if (_starts.Count == 0) return;

                _min -= new Vector2Int(reach, reach);
                max += new Vector2Int(reach, reach);
                _depth = max.y - _min.y + 1;
                _cells = new int[(max.x - _min.x + 1) * _depth];
                _crowd = new int[_cells.Length];
                _links = new byte[_cells.Length];
                for (int i = 0; i < _cells.Length; i++)
                {
                    var node = NodeAt(i);
                    _cells[i] = Read(node, eagle);
                    if (_cells[i] != Blocked) _links[i] = ReadLinks(node);
                }
                for (int i = 0; i < enemies.Count; i++) PlaceEnemy(i, max);
            }

            private void CollectStarts(AbilityData command)
            {
                // 사거리를 사역마에게서 재는 명령만 기준 칸을 준다. 활공 판은 주지 않는다.
                if (command.TryGetCasterNodeForDistanceCalculation(out var eagleCell))
                {
                    AddStartsAround(eagleCell, command.RangeCells);
                    // 독수리가 있는 곳과 지형으로 끊긴 구역에는 날아갈 수 없다.
                    if (!_crossesCuts) _starts.RemoveWhere(cell => cell.Area != eagleCell.Area);
                    return;
                }
                foreach (var enemy in _enemies)
                {
                    foreach (var cell in enemy.GetOccupiedNodes()) AddStartsAround(cell, SoaringStartTiles);
                }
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

            private static int Read(CustomGridNodeBase node, BaseUnitEntity eagle)
            {
                if (node == null || !node.Walkable) return Blocked;
                return node.TryGetUnit(out var unit) && unit != eagle ? Taken : Free;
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

            private void PlaceEnemy(int enemy, Vector2Int max)
            {
                foreach (var node in _enemies[enemy].GetOccupiedNodes())
                {
                    var cell = node.CoordinatesInGrid;
                    for (int x = Math.Max(cell.x - 1, _min.x); x <= Math.Min(cell.x + 1, max.x); x++)
                    {
                        for (int z = Math.Max(cell.y - 1, _min.y); z <= Math.Min(cell.y + 1, max.y); z++) _crowd[IndexOf(x, z)]++;
                    }
                    if (cell.x >= _min.x && cell.y >= _min.y && cell.x <= max.x && cell.y <= max.y) _cells[IndexOf(cell.x, cell.y)] = enemy;
                }
            }

            private int IndexOf(int x, int z) => (x - _min.x) * _depth + z - _min.y;

            private CustomGridNodeBase NodeAt(int index) => _graph.GetNode(_min.x + index / _depth, _min.y + index % _depth);

            /// <summary>맞을 적 수마다 모은 경로. lines[n] 은 n 명을 지난다. 시작 칸마다 적 수가 같으면 가장 한산한 끝 칸만 남긴다.</summary>
            public List<List<Line>> CollectLines()
            {
                var lines = new List<List<Line>> { new List<Line>() };
                foreach (var _ in _enemies) lines.Add(new List<Line>());

                var rides = RidesWithinReach();
                var bestEnd = new int[lines.Count];
                foreach (var start in _starts)
                {
                    int from = IndexOf(start.XCoordinateInGrid, start.ZCoordinateInGrid);
                    if (_cells[from] != Free || !HasEnemyInReach(start)) continue;

                    for (int hits = 0; hits < bestEnd.Length; hits++) bestEnd[hits] = -1;
                    foreach (var ride in rides)
                    {
                        int end = from + ride.End;
                        if (_cells[end] != Free) continue;
                        int hits = CountOn(ride, from);
                        if (hits > 0 && (bestEnd[hits] < 0 || _crowd[end] < _crowd[bestEnd[hits]])) bestEnd[hits] = end;
                    }
                    for (int hits = 1; hits < bestEnd.Length; hits++)
                    {
                        if (bestEnd[hits] >= 0) lines[hits].Add(new Line { Start = start, End = NodeAt(bestEnd[hits]) });
                    }
                }
                return lines;
            }

            /// <summary>돌진 거리 안의 모든 끝 칸까지 가는 길.</summary>
            private List<Ride> RidesWithinReach()
            {
                var rides = new List<Ride>();
                for (int x = -_reach; x <= _reach; x++)
                {
                    for (int z = -_reach; z <= _reach; z++)
                    {
                        var target = new Vector2Int(x, z);
                        int length = CustomGraphHelper.GetWarhammerLength(target);
                        if (length < 2 || length > _reach) continue;
                        rides.Add(ToRide(OpenCharge.CellsTo(target)));
                    }
                }
                return rides;
            }

            private Ride ToRide(Vector2Int[] path)
            {
                var ride = new Ride { Cells = new int[path.Length], Steps = new int[path.Length] };
                var previous = Vector2Int.zero;
                for (int i = 0; i < path.Length; i++)
                {
                    ride.Cells[i] = path[i].x * _depth + path[i].y;
                    ride.Steps[i] = OpenCharge.DirectionOf(path[i] - previous);
                    previous = path[i];
                }
                return ride;
            }

            private bool HasEnemyInReach(CustomGridNodeBase start)
            {
                foreach (var enemy in _enemies)
                {
                    if (WarhammerGeometryUtils.DistanceToInCells(start.Vector3Position, default, enemy.Position, enemy.SizeRect) < _reach) return true;
                }
                return false;
            }

            private int CountOn(Ride ride, int from)
            {
                int hits = 0;
                int at = from;
                _line++;
                for (int i = 0; i < ride.Cells.Length; i++)
                {
                    if ((_links[at] >> ride.Steps[i] & 1) == 0) return 0;
                    at = from + ride.Cells[i];
                    int cell = _cells[at];
                    if (cell == Blocked) return 0;
                    if (cell < 0 || _lastLine[cell] == _line) continue;
                    _lastLine[cell] = _line;
                    hits++;
                }
                return hits;
            }
        }

        private static CustomGridNodeBase NodeAt(Vector3 position) => position.GetNearestNodeXZ() as CustomGridNodeBase;

        #endregion

        #region 확정

        private static Route? PickBest(List<List<Line>> lines, Trial trial)
        {
            Route? best = null;
            for (int hits = lines.Count - 1; hits > 0; hits--)
            {
                if (best.HasValue && best.Value.Hits >= hits) break;
                int trials = 0;
                foreach (var line in trial.Order(lines[hits]))
                {
                    if (!trial.CanStart(line.Start)) continue;
                    if (++trials > TrialsPerLevel) break;

                    int actual = trial.CountHits(line);
                    if (actual <= (best?.Hits ?? 0) || !trial.CanReachStart(line.Start)) continue;
                    best = new Route { From = line.Start.Vector3Position, To = line.End.Vector3Position, Hits = actual };
                    if (actual >= hits) break;
                }
            }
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
