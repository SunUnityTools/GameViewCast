using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GameViewCast
{
    // A single slot bounds latency and memory, even if the GPU or encoder is slow.
    internal sealed class FramePump : IDisposable
    {
        readonly CastServer server;
        readonly Action<AsyncGPUReadbackRequest> completed;
        RenderTexture scaled;
        Texture2D fallback;
        byte[] rgba;
        Task encode;
        AsyncGPUReadbackRequest request;
        bool pending, disposed, synchronous;
        int quality, frames;
        double next, sampleStart;
        public string Notice { get; private set; }
        public string Stats { get; private set; }

        internal FramePump(CastServer server)
        {
            this.server = server;
            completed = Readback;
            synchronous = !SystemInfo.supportsAsyncGPUReadback;
        }

        internal void Tick(int maxSide, int fps, int jpegQuality, bool invert)
        {
            if (disposed || pending || (encode != null && !encode.IsCompleted)) return;
            if (encode != null)
            {
                encode.GetAwaiter().GetResult();
                encode = null;
                frames++;
            }
            double now = EditorApplication.timeSinceStartup;
            if (server.ViewerCount == 0)
            {
                if (scaled)
                {
                    server.ClearFrame();
                    ReleaseTextures();
                }
                Stats = Notice = null;
                frames = 0;
                sampleStart = now;
                return;
            }
            if (now < next || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            double step = 1.0 / fps;
            next = next + step > now ? next + step : now + step;
            var source = GameViewSource.GetFrame(out string message);
            Notice = message;
            if (!source)
            {
                server.ClearFrame();
                Stats = null;
                next = now + 0.25;
                return;
            }
            float scale = Mathf.Min(1, maxSide / (float)Mathf.Max(source.width, source.height));
            int width = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
            int height = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));
            if (!scaled || scaled.width != width || scaled.height != height)
            {
                ReleaseTextures();
                scaled = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                    { name = "Game View Cast", hideFlags = HideFlags.HideAndDontSave };
                if (!scaled.Create()) throw new InvalidOperationException("无法创建采集纹理，请降低分辨率。");
                rgba = new byte[width * height * 4];
                sampleStart = now;
                frames = 0;
            }
            if (now - sampleStart >= 1)
            {
                Stats = $"{width} × {height}    {frames / (now - sampleStart):0.0} fps";
                sampleStart = now;
                frames = 0;
            }

            quality = jpegQuality;
            var active = RenderTexture.active;
            bool srgb = GL.sRGBWrite;
            try
            {
                GL.sRGBWrite = scaled.sRGB;
                if (SystemInfo.graphicsUVStartsAtTop ^ invert)
                    Graphics.Blit(source, scaled, new Vector2(1, -1), new Vector2(0, 1));
                else Graphics.Blit(source, scaled);

                if (!synchronous)
                {
                    request = AsyncGPUReadback.Request(scaled, 0, TextureFormat.RGBA32, completed);
                    pending = true;
                }
                else
                {
                    if (!fallback) fallback = new Texture2D(width, height, TextureFormat.RGBA32, false)
                        { hideFlags = HideFlags.HideAndDontSave };
                    RenderTexture.active = scaled;
                    fallback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    fallback.GetRawTextureData<byte>().CopyTo(rgba);
                    EncodeFrame();
                }
            }
            finally
            {
                RenderTexture.active = active;
                GL.sRGBWrite = srgb;
            }
        }

        void Readback(AsyncGPUReadbackRequest result)
        {
            pending = false;
            if (disposed) return;
            if (result.hasError) { synchronous = true; return; }
            result.GetData<byte>().CopyTo(rgba);
            EncodeFrame();
        }

        void EncodeFrame()
        {
            var pixels = rgba;
            uint width = (uint)scaled.width, height = (uint)scaled.height;
            int q = quality;
            encode = Task.Run(() =>
            {
                var jpeg = ImageConversion.EncodeArrayToJPG(pixels, GraphicsFormat.R8G8B8A8_UNorm, width, height, 0, q);
                if (jpeg == null || jpeg.Length == 0) throw new InvalidOperationException("JPEG 编码失败。");
                server.Publish(jpeg);
            });
        }

        void ReleaseTextures()
        {
            if (scaled) { scaled.Release(); Object.DestroyImmediate(scaled); }
            if (fallback) Object.DestroyImmediate(fallback);
            rgba = null;
        }

        public void Dispose()
        {
            disposed = true;
            if (pending && !request.done) request.WaitForCompletion();
            ReleaseTextures();
        }
    }
}
