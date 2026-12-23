using System;
using System.Collections;
using CompanionAI_v3.Logging;
using Newtonsoft.Json.Linq;

namespace CompanionAI_v3.Planning.LLM
{
    /// <summary>
    /// 전투 LLM 에 물음 하나를 보내고 답을 읽는 공통 과정 (지휘관·가중치·판정이 함께 쓴다).
    /// 실패는 여기서 모두 기록하므로 부른 쪽은 답이 null 인지만 보면 된다.
    /// </summary>
    internal static class LLMCombatCall
    {
        private const int TIMEOUT_SECONDS = 30;   // 모델을 처음 올리는 시간을 포함

        /// <param name="source">로그와 진단에 쓰는 이름</param>
        /// <param name="parse">답을 읽는 함수. 읽을 수 없으면 null 을 돌려줘야 한다.</param>
        public static LLMRequest<T> Start<T>(
            string source, string systemMsg, string userMsg, int numPredict, JObject format, Func<string, T> parse)
            where T : class
        {
            var request = new LLMRequest<T>();
            MachineSpirit.CoroutineRunner.Start(Run(request, source, systemMsg, userMsg, numPredict, format, parse));
            return request;
        }

        private static IEnumerator Run<T>(
            LLMRequest<T> request, string source, string systemMsg, string userMsg, int numPredict, JObject format, Func<string, T> parse)
            where T : class
        {
            try
            {
                string model = LLMHttpClient.ResolveModel();
                string baseUrl = Main.Settings?.MachineSpirit?.OllamaUrl;
                var body = LLMHttpClient.BuildChatRequest(model, systemMsg, userMsg, numPredict, format: format);
                // 프롬프트가 길어지면 답이 느려진다 — 대략의 토큰 수(글자/4)를 남겨 둔다
                Log.Planning.Debug($"[{source}] → {LLMHttpClient.NormalizeBaseUrl(baseUrl)}/api/chat, model={model}, " +
                    $"userMsg={userMsg.Length}ch (~{userMsg.Length / 4}tok)");

                LLMHttpClient.Response response = default;
                yield return LLMHttpClient.PostChatAsync(baseUrl, body, TIMEOUT_SECONDS,
                    r => response = r, () => request.IsCancelled);
                if (request.IsCancelled) yield break;   // 턴이 바뀌었다. 답도 실패도 남기지 않는다

                string error = response.ErrorMessage;
                T result = null;
                if (response.Success)
                {
                    string content = LLMHttpClient.ExtractContent(response.RawJson);
                    Log.Planning.Debug($"[{source}] Answer: {content}");
                    result = parse(content);
                    error = content.Length == 0 ? LLMDiagnostics.EmptyResponse : LLMDiagnostics.UnreadableResponse;
                }

                request.Finish(result);
                if (result != null)
                {
                    LLMDiagnostics.RecordCombatSuccess(source, request.ElapsedMs);
                    Log.Planning.Info($"[{source}] {result} ({request.ElapsedMs}ms)");
                }
                else
                {
                    LLMDiagnostics.RecordCombatFailure(source, error, response.HttpStatusCode, response.WasTimeout,
                        LLMHttpClient.NormalizeBaseUrl(baseUrl), model);
                }
            }
            finally
            {
                request.Finish(null);   // 예외로 끝나도 기다리는 쪽이 풀려나게 한다. 이미 끝났으면 아무 일도 없다
            }
        }
    }
}
