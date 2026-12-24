using System;
using Kingmaker.EntitySystem.Entities;

namespace CompanionAI_v3.Data
{
    /// <summary>전투 규칙이 특별한 적을 원본의 표식으로 알아본다.</summary>
    public static class EnemyMarks
    {
        /// <summary>살아 있는 동안 라운드마다 증원이 오고, 쓰러지면 멈추는 적의 표식.</summary>
        private static readonly string[] _reinforcementCallers =
        {
            "4b13f6fc74014ceeac64b5e08e6303b7", // Heldrake
            "22ef9e9a4b224e9b9132b7d910874b51"  // 광신도 유적의 사이커
        };

        public static bool CallsReinforcements(BaseUnitEntity unit)
            => unit != null && unit.Facts.List.Exists(fact =>
                Array.IndexOf(_reinforcementCallers, fact?.Blueprint?.AssetGuid?.ToString()) >= 0);
    }
}
