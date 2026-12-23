// MachineSpirit/OllamaInstaller.cs
// Ollama 모델 내려받기 — 머신 스피릿 탭과 전투 LLM 탭이 함께 쓴다.
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using CompanionAI_v3.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace CompanionAI_v3.MachineSpirit
{
    /// <summary>
    /// 서버의 /api/pull 로 모델을 내려받는다. 진행률과 실패 이유가 응답에 그대로 실려 오고,
    /// 사용자가 정한 주소의 서버에 설치된다. 한 번에 하나만 받는다.
    /// </summary>
    public static class OllamaInstaller
    {
        public static bool IsInstalling { get; private set; }

        /// <summary>진행 상황 또는 마지막 결과. 없으면 빈 문자열.</summary>
        public static string Status { get; private set; } = "";

        /// <summary>마지막 설치가 실패했는지 (Status 는 그 이유).</summary>
        public static bool Failed { get; private set; }

        /// <param name="onInstalled">성공했을 때 호출 — 설치된 모델을 선택하는 데 쓴다.</param>
        public static void Install(string modelId, Action<string> onInstalled)
        {
            if (IsInstalling) return;
            CoroutineRunner.Start(InstallRoutine(modelId, onInstalled));
        }

        private static IEnumerator InstallRoutine(string modelId, Action<string> onInstalled)
        {
            IsInstalling = true;
            Failed = false;
            Status = $"Starting download: {modelId}...";
            bool finished = false;
            try
            {
                yield return OllamaSetup.FetchInstalledModels();
                if (!OllamaSetup.ServerReachable)
                {
                    Status = "Starting the Ollama server...";
                    yield return StartLocalServer();
                }
                if (!OllamaSetup.ServerReachable)
                {
                    finished = true;
                    Fail($"Cannot reach Ollama at {OllamaSetup.BaseUrl}. Install or start Ollama, then try again.");
                    yield break;
                }

                yield return Pull(modelId);
                finished = true;
                if (Failed) yield break;

                yield return OllamaSetup.FetchInstalledModels();
                Status = $"✓ {modelId} installed!";
                Log.MachineSpirit.Info($"[OllamaInstaller] Model '{modelId}' installed");
                onInstalled?.Invoke(modelId);
            }
            finally
            {
                IsInstalling = false;
                if (!finished) Fail($"Install failed — check the Ollama address ({OllamaSetup.BaseUrl}).");   // 예외로 끊김, 원인은 로그에
            }
        }

        private static void Fail(string reason)
        {
            Failed = true;
            Status = reason;
            Log.MachineSpirit.Warn($"[OllamaInstaller] {reason}");
        }

        private static IEnumerator Pull(string modelId)
        {
            var body = new JObject { ["model"] = modelId, ["stream"] = true };
            var handler = new NdjsonHandler();
            using (var web = new UnityWebRequest(OllamaSetup.BaseUrl + "/api/pull", "POST"))
            {
                web.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body.ToString(Formatting.None)));
                web.downloadHandler = handler;
                web.SetRequestHeader("Content-Type", "application/json");
                // 큰 모델은 몇 시간도 걸리므로 시간 제한을 두지 않는다 — 끊기면 요청 자체가 실패로 끝난다

                string error = null;
                bool succeeded = false;
                var op = web.SendWebRequest();
                while (true)
                {
                    bool finished = op.isDone;   // 완료를 본 뒤 한 번 더 비워야 마지막 줄을 놓치지 않는다
                    while (handler.TryRead(out var line))
                    {
                        error = line["error"]?.ToString() ?? error;
                        string status = line["status"]?.ToString();
                        if (status == "success") succeeded = true;
                        else if (status != null) Status = DescribeProgress(modelId, status, line);
                    }
                    if (finished) break;
                    yield return null;
                }

                if (error == null && web.result != UnityWebRequest.Result.Success) error = web.error;
                if (error != null) Fail($"Install failed: {error}");
                else if (!succeeded) Fail("Install failed: the download ended before it was complete.");
            }
        }

        private static string DescribeProgress(string modelId, string status, JObject line)
        {
            const float BytesPerGB = 1024f * 1024f * 1024f;
            long total = line["total"]?.Value<long>() ?? 0;
            if (total <= 0) return $"{modelId}: {status}...";
            long done = line["completed"]?.Value<long>() ?? 0;
            return $"Downloading {modelId}... {100f * done / total:F0}% ({done / BytesPerGB:F1}/{total / BytesPerGB:F1} GB)";
        }

        /// <summary>
        /// 이 컴퓨터에 설치된 Ollama 가 꺼져 있으면 켠다.
        /// ollama 명령은 서버가 없을 때 앱을 스스로 띄우므로, 가벼운 명령 하나를 실행하고 응답을 기다린다.
        /// </summary>
        private static IEnumerator StartLocalServer()
        {
            if (!Uri.TryCreate(OllamaSetup.BaseUrl, UriKind.Absolute, out var server) || !server.IsLoopback) yield break;

            string installed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = File.Exists(installed) ? installed : "ollama",
                    Arguments = "list",
                    UseShellExecute = false,
                    CreateNoWindow = true
                })?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Log.MachineSpirit.Info($"[OllamaInstaller] Ollama is not installed on this computer: {ex.Message}");
                yield break;
            }

            float deadline = Time.realtimeSinceStartup + 20f;
            while (!OllamaSetup.ServerReachable && Time.realtimeSinceStartup < deadline)
            {
                yield return new WaitForSecondsRealtime(1f);
                yield return OllamaSetup.FetchInstalledModels();
            }
        }
    }
}
