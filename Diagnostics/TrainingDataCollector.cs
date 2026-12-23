// Diagnostics/TrainingDataCollector.cs
using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using CompanionAI_v3.Core;
using CompanionAI_v3.GameInterface;
using CompanionAI_v3.Planning.LLM;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.Diagnostics
{
    /// <summary>
    /// LLM 이 관여한 턴의 입력(전투 상태) + 출력(가중치, 플랜) + 결과(AP 사용, 행동 수)를
    /// 턴이 끝날 때마다 한 줄씩 기록한다. 미래 fine-tuning 데이터셋 구축용.
    ///
    /// 출력 경로: [ModPath]/training_data/combat_YYYYMMDD.jsonl
    /// </summary>
    public static class TrainingDataCollector
    {
        /// <summary>이 세션에서 파일에 기록한 턴 수</summary>
        public static int TotalRecorded { get; private set; }

        /// <param name="unitName">유닛 이름</param>
        /// <param name="role">역할 (DPS, Tank, Support, Overseer)</param>
        /// <param name="compactState">CompactBattlefieldEncoder 출력 (전투 상태 요약)</param>
        /// <param name="weights">LLM이 출력한 스코어링 가중치</param>
        /// <param name="planSummary">PlanSummarizer 출력 (플랜 자연어 요약)</param>
        /// <param name="turnState">턴 상태 (행동 수, AP 사용량 등)</param>
        public static void RecordTurn(
            string unitName, string role,
            string compactState,
            ScorerWeights weights,
            int priorityIndex,   // compactState 의 E 라인 번호. 모델이 배울 답의 형식과 같다
            string planSummary,
            TurnState turnState)
        {
            if (turnState?.Unit == null) return;

            try
            {
                float apUsed = Math.Max(0f, turnState.StartingAP - CombatAPI.GetCurrentAP(turnState.Unit));

                var entry = new JObject
                {
                    ["timestamp"] = DateTime.UtcNow.ToString("o"),
                    ["unit"] = unitName ?? "Unknown",
                    ["role"] = role ?? "Unknown",
                    ["state"] = compactState ?? "",
                    ["weights"] = weights != null ? JObject.FromObject(new
                    {
                        aoe_weight = weights.AoEWeight,
                        focus_fire = weights.FocusFire,
                        priority_target = priorityIndex,
                        heal_priority = weights.HealPriority,
                        buff_priority = weights.BuffPriority,
                        defensive_stance = weights.DefensiveStance
                    }) : new JObject(),
                    ["plan"] = planSummary ?? "",
                    ["actions"] = turnState.ActionCount,
                    ["ap_used"] = Math.Round(apUsed, 1),
                    ["attacked"] = turnState.HasAttackedThisTurn,
                    ["moved"] = turnState.HasMovedThisTurn
                };

                string dir = Path.Combine(Main.ModPath, "training_data");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, $"combat_{DateTime.Now:yyyyMMdd}.jsonl"),
                    entry.ToString(Formatting.None) + "\n");
                TotalRecorded++;
            }
            catch (Exception ex)
            {
                Log.Diagnostics.Error(ex, $"[TrainingData] RecordTurn failed");
            }
        }
    }
}
