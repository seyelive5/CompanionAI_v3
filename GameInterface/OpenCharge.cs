using System;
using System.Collections.Generic;
using Kingmaker.Pathfinding;
using Kingmaker.Utility;
using UnityEngine;

namespace CompanionAI_v3.GameInterface
{
    /// <summary>
    /// 게임의 돌진(WarhammerPathCharge)이 지나는 칸. 돌진은 자로 그은 직선이 아니라 목표까지 남은 거리가
    /// 가장 짧은 칸부터 펴 가며 정해지고, 막힌 곳이 없으면 두 지점의 차이만으로 모양이 결정된다. 게임을 부르지 않고 많은 후보를 견줄 때 쓴다.
    /// </summary>
    public static class OpenCharge
    {
        /// <summary>시작점과 끝점을 잇는 직선에서 벗어날 수 있는 거리 (칸).</summary>
        private static readonly double MaxDrift = Math.Sqrt(2) * 1.1;

        /// <summary>CustomGridGraph 의 이웃 번호 순서. 남은 거리가 같을 때 어느 칸을 먼저 펴는지가 이 순서로 갈린다.</summary>
        private static readonly Vector2Int[] Directions =
        {
            new Vector2Int(0, -1), new Vector2Int(1, 0), new Vector2Int(0, 1), new Vector2Int(-1, 0),
            new Vector2Int(1, -1), new Vector2Int(1, 1), new Vector2Int(-1, 1), new Vector2Int(-1, -1)
        };

        /// <summary>맞닿은 칸으로 가는 한 걸음의 이웃 번호. CustomGridNodeBase.HasConnectionInDirection 에 그대로 쓴다.</summary>
        public static int DirectionOf(Vector2Int step) => Array.IndexOf(Directions, step);

        public static Vector2Int StepOf(int direction) => Directions[direction];

        private static readonly Dictionary<Vector2Int, Vector2Int[]> Known = new Dictionary<Vector2Int, Vector2Int[]>();

        private struct Step
        {
            public Vector2Int Cell;
            public Vector2Int From;
        }

        /// <summary>(0,0) 에서 target 까지 지나는 칸. 시작 칸은 빼고 target 은 넣는다.</summary>
        public static Vector2Int[] CellsTo(Vector2Int target)
        {
            if (!Known.TryGetValue(target, out var cells)) Known[target] = cells = FindPath(target, null);
            return cells;
        }

        /// <summary>돌진이 돌아가더라도 벗어날 수 없는 칸. 시작 칸은 빼고 target 은 넣는다.</summary>
        public static List<Vector2Int> BandTo(Vector2Int target)
        {
            var band = new List<Vector2Int>();
            for (int x = Math.Min(0, target.x); x <= Math.Max(0, target.x); x++)
            {
                for (int z = Math.Min(0, target.y); z <= Math.Max(0, target.y); z++)
                {
                    var cell = new Vector2Int(x, z);
                    if (cell != Vector2Int.zero && IsNearLine(cell, target)) band.Add(cell);
                }
            }
            return band;
        }

        // 막힌 길을 하나씩 확인할 때 수천 번 불리므로 담는 그릇을 다시 쓴다.
        private static Vector2Int _target;
        private static readonly Dictionary<Vector2Int, Vector2Int> CameFrom = new Dictionary<Vector2Int, Vector2Int>();
        // 남은 거리가 같은 칸들의 순서까지 맞추려고 게임이 쓰는 것과 같은 큐를 쓴다.
        private static readonly PriorityQueue<Step> Open = new PriorityQueue<Step>(
            Comparer<Step>.Create((a, b) => Remaining(a).CompareTo(Remaining(b))), EqualityComparer<Step>.Default);

        private static int Remaining(Step step) => CustomGraphHelper.GetWarhammerLength(_target - step.Cell);

        /// <summary>
        /// (0,0) 에서 target 까지 지나는 칸. canStep 은 그 칸에서 그 이웃 번호로 나아갈 수 있는지 답하고, null 이면 모두 열려 있다고 본다.
        /// 길이 없으면 null.
        /// </summary>
        public static Vector2Int[] FindPath(Vector2Int target, Func<Vector2Int, int, bool> canStep)
        {
            _target = target;
            CameFrom.Clear();
            Open.Clear();
            Open.Enqueue(new Step());
            while (Open.Count > 0 && !CameFrom.ContainsKey(target))
            {
                var step = Open.Dequeue();
                if (CameFrom.ContainsKey(step.Cell)) continue;
                CameFrom[step.Cell] = step.From;
                for (int direction = 0; direction < Directions.Length; direction++)
                {
                    var next = step.Cell + Directions[direction];
                    if (IsAllowed(step.Cell, next, target) && (canStep == null || canStep(step.Cell, direction)))
                        Open.Enqueue(new Step { Cell = next, From = step.Cell });
                }
            }
            if (!CameFrom.ContainsKey(target)) return null;

            var path = new List<Vector2Int>();
            for (var cell = target; cell != Vector2Int.zero; cell = CameFrom[cell]) path.Add(cell);
            path.Reverse();
            return path.ToArray();
        }

        private static bool IsAllowed(Vector2Int from, Vector2Int to, Vector2Int target)
        {
            if (Math.Abs(target.x - to.x) > Math.Abs(target.x - from.x)) return false;
            if (Math.Abs(target.y - to.y) > Math.Abs(target.y - from.y)) return false;
            return IsNearLine(to, target);
        }

        private static bool IsNearLine(Vector2Int cell, Vector2Int target)
            => Math.Abs(cell.x * target.y - cell.y * target.x) / Math.Sqrt(target.x * target.x + target.y * target.y) <= MaxDrift;
    }
}
