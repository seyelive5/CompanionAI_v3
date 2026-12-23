// MachineSpirit/GuardedCoroutine.cs
using System;
using System.Collections;
using System.Collections.Generic;

namespace CompanionAI_v3.MachineSpirit
{
    /// <summary>
    /// 코루틴이 도중에 예외를 던져도 finally 가 실행되게 한다.
    /// Unity 는 안쪽 코루틴에서 예외가 나면 바깥 코루틴을 그대로 버리므로, "진행 중" 표시가 영영 남는다.
    /// 게임·Unity 에 의존하지 않는다 (게임 없이 시험할 수 있어야 하므로).
    /// </summary>
    internal static class GuardedCoroutine
    {
        /// <param name="isUnityInstruction">Unity 가 직접 기다려야 하는 값인지 (WaitForSecondsRealtime 등은 IEnumerator 이기도 하다).</param>
        public static IEnumerator Run(IEnumerator routine, Func<object, bool> isUnityInstruction, Action<Exception> onFault)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(routine);
            try
            {
                while (stack.Count > 0)
                {
                    bool moved;
                    try
                    {
                        moved = stack.Peek().MoveNext();
                    }
                    catch (Exception ex)
                    {
                        onFault(ex);
                        yield break;
                    }

                    if (!moved)
                    {
                        stack.Pop();
                        continue;
                    }
                    object current = stack.Peek().Current;
                    if (current is IEnumerator inner && !isUnityInstruction(current)) stack.Push(inner);
                    else yield return current;
                }
            }
            finally
            {
                // 안쪽부터 정리한다 — Dispose 가 남은 finally 를 실행한다
                while (stack.Count > 0) (stack.Pop() as IDisposable)?.Dispose();
            }
        }
    }
}
