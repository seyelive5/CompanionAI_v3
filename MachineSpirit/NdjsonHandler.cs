// MachineSpirit/NdjsonHandler.cs
using System.Collections.Concurrent;
using CompanionAI_v3.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Networking;

namespace CompanionAI_v3.MachineSpirit
{
    /// <summary>
    /// 줄마다 JSON 하나씩 오는 응답(Ollama 의 대화·내려받기 스트림)을 받는 대로 풀어 쌓는다.
    /// 받는 쪽은 매 프레임 <see cref="TryRead"/> 로 꺼내 쓴다.
    /// </summary>
    internal sealed class NdjsonHandler : DownloadHandlerScript
    {
        private readonly Utf8LineBuffer _lines = new Utf8LineBuffer();
        private readonly ConcurrentQueue<JObject> _items = new ConcurrentQueue<JObject>();

        public NdjsonHandler() : base(new byte[4096]) { }

        public bool TryRead(out JObject item) => _items.TryDequeue(out item);

        protected override bool ReceiveData(byte[] data, int dataLength)
        {
            _lines.Append(data, dataLength, ParseLine);
            return true;
        }

        protected override void CompleteContent() => _lines.Flush(ParseLine);

        private void ParseLine(string line)
        {
            try
            {
                _items.Enqueue(JObject.Parse(line));
            }
            catch (JsonException ex)
            {
                Log.MachineSpirit.Warn($"[Ollama] Unreadable stream line ({ex.Message}): {line}");
            }
        }
    }
}
