// MachineSpirit/VisionCapture.cs
// 화면을 작게 줄여 base64 PNG 로 만든다 (혼잣말의 화면 관찰용).
using System;
using UnityEngine;
using CompanionAI_v3.Logging;

namespace CompanionAI_v3.MachineSpirit
{
    public static class VisionCapture
    {
        /// <summary>긴 변의 길이. 짧은 변은 화면 비율을 따른다.</summary>
        private const int MAX_SIDE = 512;

        /// <summary>
        /// Capture current screen, downscale, encode as base64 PNG.
        /// 프레임이 다 그려진 뒤(WaitForEndOfFrame)에 불러야 한다.
        /// Returns null on failure. All textures are destroyed internally.
        /// </summary>
        public static string CaptureBase64()
        {
            Texture2D screenshot = null;
            Texture2D resized = null;
            try
            {
                screenshot = ScreenCapture.CaptureScreenshotAsTexture();
                if (screenshot == null) return null;

                float scale = Mathf.Min(1f, MAX_SIDE / (float)Mathf.Max(screenshot.width, screenshot.height));
                resized = ResizeTexture(screenshot,
                    Mathf.Max(1, Mathf.RoundToInt(screenshot.width * scale)),
                    Mathf.Max(1, Mathf.RoundToInt(screenshot.height * scale)));
                return Convert.ToBase64String(ImageConversion.EncodeToPNG(resized));
            }
            catch (Exception ex)
            {
                Log.MachineSpirit.Error(ex, $"[VisionCapture] Failed");
                return null;
            }
            finally
            {
                if (screenshot != null) UnityEngine.Object.Destroy(screenshot);
                if (resized != null) UnityEngine.Object.Destroy(resized);
            }
        }

        private static Texture2D ResizeTexture(Texture2D source, int width, int height)
        {
            var previous = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;

                var result = new Texture2D(width, height, TextureFormat.RGB24, false);
                result.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                result.Apply();
                return result;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }
    }
}
