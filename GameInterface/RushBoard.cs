using System;
using System.Collections.Generic;
using Kingmaker.Utility;
using UnityEngine;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 돌진할 수 있는 구역을 옮겨 적은 판. 시작 칸과 끝 칸을 모두 견주느라 수십만 번 읽으므로 배열에 담고 게임을 부르지 않는다.
    /// 열린 길을 먼저 보고, 막힌 길은 돌아가도 더 많은 적을 지날 가망이 있을 때만 게임과 같은 순서로 길을 찾아 본다.
    /// </summary>
    public sealed class RushBoard
    {
        public const int Free = -1;
        /// <summary>유닛이 있어 내려앉지 못하지만 지나갈 수는 있는 칸.</summary>
        public const int Taken = -2;
        public const int Blocked = -3;

        private const int NoWay = -1;

        public struct Line
        {
            public int Start;
            public int End;
        }

        /// <summary>시작 칸에서 끝 칸까지 가는 길. 칸은 시작 칸에서 떨어진 배열 번호, 걸음은 앞 칸에서 본 이웃 번호.</summary>
        private struct Ride
        {
            public Vector2Int Target;
            public int[] Cells;
            public int[] Steps;
            /// <summary>돌아가더라도 벗어날 수 없는 칸들.</summary>
            public int[] Band;
            public int End;
        }

        private readonly int[] _cells;
        private readonly byte[] _links;
        private readonly int[] _crowd;
        private readonly int _depth;
        private readonly int _reach;
        private readonly int _floor;
        private readonly int[] _offsets = new int[8];
        private readonly List<Ride> _rides = new List<Ride>();
        private readonly List<int>[] _enemyCells;

        private readonly List<Line>[] _lines;
        /// <summary>열린 길이 막힌 (시작 칸, 길) 의 묶음. 번호는 돌아갈 때 지날 수 있는 적 수의 상한.</summary>
        private readonly List<int>[] _detours;

        private readonly int[] _lastSeen;
        private int _sweep;
        private readonly int[] _flooded;
        private int _flood;
        private int _floodStart = NoWay;
        private readonly Queue<int> _frontier = new Queue<int>();
        private readonly Func<Vector2Int, int, bool> _canStep;
        private int _traceStart;

        /// <param name="cells">칸마다 적의 번호(0 이상) 또는 Free/Taken/Blocked. x * depth + z 순서.</param>
        /// <param name="links">칸마다 이어진 이웃 번호의 비트. 얇은 벽·난간·단차로 끊긴 이웃은 빠진다.</param>
        /// <param name="crowd">칸마다 맞닿은 적 칸의 수.</param>
        /// <param name="floor">이보다 많은 적을 지나는 길만 찾는다.</param>
        public RushBoard(int[] cells, byte[] links, int[] crowd, int depth, int reach, int enemyCount, int floor)
        {
            _cells = cells;
            _links = links;
            _crowd = crowd;
            _depth = depth;
            _reach = reach;
            _floor = floor;
            _flooded = new int[cells.Length];
            _lastSeen = new int[enemyCount];
            _lines = NewBuckets<Line>(enemyCount + 1);
            _detours = NewBuckets<int>(enemyCount + 1);
            _enemyCells = NewBuckets<int>(enemyCount);
            _canStep = CanStep;

            for (int i = 0; i < cells.Length; i++)
                if (cells[i] >= 0) _enemyCells[cells[i]].Add(i);
            for (int direction = 0; direction < _offsets.Length; direction++) _offsets[direction] = Offset(OpenCharge.StepOf(direction));
            AddRidesWithinReach();
        }

        /// <summary>적을 가장 많이 지날 때의 수. 이 수부터 하나씩 내려가며 LinesThrough 를 부른다.</summary>
        public int MostHits => _lines.Length - 1;

        /// <summary>이만큼보다 많은 적을 지날 수 있었는데 지형에 막힌 길이 있었는가.</summary>
        public bool WasBlockedAbove(int hits)
        {
            for (int bound = hits + 1; bound < _detours.Length; bound++)
                if (_detours[bound].Count > 0) return true;
            return false;
        }

        /// <summary>시작 칸에서 열린 길을 모두 견준다. 지나는 적 수가 같으면 가장 한산한 끝 칸만 남긴다.</summary>
        public void AddStart(int start)
        {
            if (_cells[start] != Free || CountEnemiesNear(start) <= _floor) return;

            var bestEnd = new int[_lines.Length];
            for (int hits = 0; hits < bestEnd.Length; hits++) bestEnd[hits] = NoWay;
            for (int i = 0; i < _rides.Count; i++)
            {
                var ride = _rides[i];
                int end = start + ride.End;
                if (_cells[end] != Free) continue;

                int hits = CountOn(ride, start);
                if (hits == NoWay) NoteDetour(start, i);
                else if (hits > _floor && (bestEnd[hits] < 0 || _crowd[end] < _crowd[bestEnd[hits]])) bestEnd[hits] = end;
            }
            for (int hits = _floor + 1; hits < bestEnd.Length; hits++)
                if (bestEnd[hits] >= 0) _lines[hits].Add(new Line { Start = start, End = bestEnd[hits] });
        }

        /// <summary>적을 정확히 hits 명 지나는 길. 큰 수부터 차례로 불러야 돌아가는 길이 빠지지 않는다.</summary>
        public List<Line> LinesThrough(int hits)
        {
            foreach (int detour in _detours[hits])
            {
                int start = detour / _rides.Count;
                var ride = _rides[detour % _rides.Count];
                _traceStart = start;
                var path = OpenCharge.FindPath(ride.Target, _canStep);
                if (path == null) continue;
                int actual = CountOn(path, start);
                if (actual > _floor) _lines[actual].Add(new Line { Start = start, End = start + ride.End });
            }
            return _lines[hits];
        }

        private static List<T>[] NewBuckets<T>(int count)
        {
            var buckets = new List<T>[count];
            for (int i = 0; i < count; i++) buckets[i] = new List<T>();
            return buckets;
        }

        private int Offset(Vector2Int cell) => cell.x * _depth + cell.y;

        private void AddRidesWithinReach()
        {
            for (int x = -_reach; x <= _reach; x++)
            {
                for (int z = -_reach; z <= _reach; z++)
                {
                    var target = new Vector2Int(x, z);
                    int length = Kingmaker.Pathfinding.CustomGraphHelper.GetWarhammerLength(target);
                    if (length >= 2 && length <= _reach) _rides.Add(ToRide(target));
                }
            }
        }

        private Ride ToRide(Vector2Int target)
        {
            var path = OpenCharge.CellsTo(target);
            var ride = new Ride { Target = target, Cells = new int[path.Length], Steps = new int[path.Length], End = Offset(target) };
            var previous = Vector2Int.zero;
            for (int i = 0; i < path.Length; i++)
            {
                ride.Cells[i] = Offset(path[i]);
                ride.Steps[i] = OpenCharge.DirectionOf(path[i] - previous);
                previous = path[i];
            }
            ride.Band = OpenCharge.BandTo(target).ConvertAll(Offset).ToArray();
            return ride;
        }

        private int CountEnemiesNear(int start)
        {
            int count = 0;
            foreach (var cells in _enemyCells)
                if (cells.Exists(cell => IsWithinReach(start, cell))) count++;
            return count;
        }

        private bool IsWithinReach(int from, int to)
            => Kingmaker.Pathfinding.CustomGraphHelper.GetWarhammerLength(
                   new Vector2Int(to / _depth - from / _depth, to % _depth - from % _depth)) < _reach;

        /// <summary>길 위의 적 수. 길이 막혔으면 NoWay.</summary>
        private int CountOn(Ride ride, int start)
        {
            int hits = 0;
            int at = start;
            _sweep++;
            for (int i = 0; i < ride.Cells.Length; i++)
            {
                if ((_links[at] >> ride.Steps[i] & 1) == 0) return NoWay;
                at = start + ride.Cells[i];
                if (_cells[at] == Blocked) return NoWay;
                if (IsNewEnemy(at)) hits++;
            }
            return hits;
        }

        private int CountOn(Vector2Int[] path, int start)
        {
            int hits = 0;
            _sweep++;
            foreach (var cell in path)
                if (IsNewEnemy(start + Offset(cell))) hits++;
            return hits;
        }

        /// <summary>몸집이 큰 적은 여러 칸을 차지하므로 한 번만 센다.</summary>
        private bool IsNewEnemy(int cell)
        {
            int enemy = _cells[cell];
            if (enemy < 0 || _lastSeen[enemy] == _sweep) return false;
            _lastSeen[enemy] = _sweep;
            return true;
        }

        private void NoteDetour(int start, int rideIndex)
        {
            if (_floodStart != start) Flood(start);
            var ride = _rides[rideIndex];
            if (_flooded[start + ride.End] != _flood) return;

            int bound = 0;
            _sweep++;
            foreach (int cell in ride.Band)
                if (_flooded[start + cell] == _flood && IsNewEnemy(start + cell)) bound++;
            if (bound > _floor) _detours[bound].Add(start * _rides.Count + rideIndex);
        }

        /// <summary>시작 칸에서 돌진 거리 안의 이어진 칸을 모두 표시한다. 벽 너머로 끊긴 곳은 길을 찾아 볼 것도 없다.</summary>
        private void Flood(int start)
        {
            _floodStart = start;
            _flood++;
            _flooded[start] = _flood;
            _frontier.Enqueue(start);
            int startX = start / _depth, startZ = start % _depth;
            while (_frontier.Count > 0)
            {
                int at = _frontier.Dequeue();
                for (int direction = 0; direction < _offsets.Length; direction++)
                {
                    if ((_links[at] >> direction & 1) == 0) continue;
                    var step = OpenCharge.StepOf(direction);
                    if (Math.Abs(at / _depth + step.x - startX) > _reach || Math.Abs(at % _depth + step.y - startZ) > _reach) continue;
                    int next = at + _offsets[direction];
                    if (_flooded[next] == _flood || _cells[next] == Blocked) continue;
                    _flooded[next] = _flood;
                    _frontier.Enqueue(next);
                }
            }
        }

        private bool CanStep(Vector2Int cell, int direction)
        {
            int at = _traceStart + Offset(cell);
            return (_links[at] >> direction & 1) != 0 && _cells[at + _offsets[direction]] != Blocked;
        }
    }
}
