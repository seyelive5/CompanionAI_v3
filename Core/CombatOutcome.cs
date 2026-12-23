// Core/CombatOutcome.cs
namespace CompanionAI_v3.Core
{
    public enum CombatOutcome
    {
        Victory,
        Defeat,
        /// <summary>전투 중에 다른 저장을 불러오거나 메뉴로 나감 — 승패가 없다.</summary>
        Aborted
    }
}
