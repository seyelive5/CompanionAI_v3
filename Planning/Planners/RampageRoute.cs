namespace CompanionAI_v3.Planning.Planners
{
    /// <summary>
    /// 광신자 궁극기를 쓴 채 걸어온 길의 결과. 칸마다 곁의 모두를 때리고, 곁에 적이 있던 칸마다 중첩이 하나 준다.
    /// 값의 단위는 무기로 한 번 맞히는 피해다.
    /// </summary>
    public readonly struct RampageRoute
    {
        /// <summary>남은 중첩 하나가 마무리 공격에 보태는 피해.</summary>
        private const float FinisherBonusPerStack = 0.5f;

        public readonly int Hits;
        public readonly int AllyHits;
        public readonly int Stacks;
        public readonly int Cells;

        public RampageRoute(int hits, int allyHits, int stacks, int cells = 0)
        {
            Hits = hits;
            AllyHits = allyHits;
            Stacks = stacks;
            Cells = cells;
        }

        /// <summary>한 칸 더 간다. 중첩이 다 떨어지면 효과가 사라져 더는 때리지 않는다.</summary>
        public RampageRoute Step(int hits, int allyHits, bool nextToEnemy)
        {
            if (Stacks <= 0) return new RampageRoute(Hits, AllyHits, 0, Cells + 1);
            return new RampageRoute(Hits + hits, AllyHits + allyHits, nextToEnemy ? Stacks - 1 : Stacks, Cells + 1);
        }

        /// <param name="finishes">길 끝에서 단일 공격으로 마무리할 수 있는가.</param>
        public float Value(bool finishes) => Hits + (finishes ? FullFinisher(Stacks) : 0f);

        /// <summary>중첩을 하나도 쓰지 않고 바로 마무리했을 때의 값.</summary>
        public static float FullFinisher(int stacks) => 1f + FinisherBonusPerStack * stacks;
    }
}
