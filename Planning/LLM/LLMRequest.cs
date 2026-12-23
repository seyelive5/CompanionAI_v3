using System.Diagnostics;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 전투 LLM 에 보낸 물음 하나. 진행 상태와 답을 물음마다 따로 들고 있어,
    /// 취소한 물음의 늦은 답이 다음 물음의 답으로 읽히지 않는다.
    /// 게임·Unity 에 의존하지 않는다 (게임 없이 시험할 수 있어야 하므로).
    /// </summary>
    public sealed class LLMRequest<T> where T : class
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

        public bool IsFinished { get; private set; }
        public bool IsCancelled { get; private set; }
        public bool IsPending => !IsFinished && !IsCancelled;

        /// <summary>답. 연결 실패·해석 불가·취소면 null.</summary>
        public T Result { get; private set; }

        public long ElapsedMs => _stopwatch.ElapsedMilliseconds;

        /// <summary>먼저 온 쪽만 받는다. 취소됐거나 이미 끝났으면 무시한다.</summary>
        public void Finish(T result)
        {
            if (!IsPending) return;
            _stopwatch.Stop();
            Result = result;
            IsFinished = true;
        }

        public void Cancel()
        {
            if (!IsPending) return;
            _stopwatch.Stop();
            IsCancelled = true;
        }
    }
}
