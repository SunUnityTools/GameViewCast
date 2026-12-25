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
        byte[] rgba, previous;
        bool hd, refine, havePrevious, refined;
        int lastQuality;
        double stillSince;
        volatile string format;
        const int MaxFrameBytes = 12 * 1024 * 1024;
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

        internal void Tick(int maxSide, int fps, int jpegQuality, bool invert, bool refineStill = false)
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
                havePrevious = false;
                Stats = null;
                next = now + 0.25;
                return;
            }
            bool supportsHD = server.SupportsHD;
            if (hd != supportsHD || refine != refineStill)
            {
                havePrevious = false;
                hd = supportsHD;
                refine = refineStill;
            }
            int limit = Mathf.Min(maxSide, hd ? 4096 : 2560);
            float scale = Mathf.Min(1, limit / (float)Mathf.Max(source.width, source.height));
            scale = Mathf.Min(scale, Mathf.Sqrt(10000000f / ((float)source.width * source.height)));
            int width = Mathf.Max(1, Mathf.RoundToInt(source.width * scale));
            int height = Mathf.Max(1, Mathf.RoundToInt(source.height * scale));
            if (width * height > 10000000)
            {
                if (width >= height) width = 10000000 / height;
                else height = 10000000 / width;
            }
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
            if (Stats == null || now - sampleStart >= 1)
            {
                string rate = now > sampleStart ? $"  ·  {frames / (now - sampleStart):0.0} fps" : "";
                Stats = $"{width} × {height}  ·  {format ?? "采集中"}{rate}";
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
            uint width = (uint)scaled.width, height = (uint)scaled.height;
            double now = EditorApplication.timeSinceStartup;
            // The next capture waits for this worker. Both buffers stay owned by
            // this job even if the window closes while a PNG is being encoded.
            var pixels = rgba;
            bool checkStill = hd && refine;
            var prior = checkStill ? previous : null;
            if (checkStill)
            {
                previous = pixels;
                rgba = prior ?? new byte[pixels.Length];
            }
            else previous = null;
            int q = quality;
            encode = Task.Run(() =>
            {
                bool changed = !checkStill || !havePrevious || prior == null || q != lastQuality ||
                    !pixels.AsSpan().SequenceEqual(prior);
                if (changed)
                {
                    havePrevious = true;
                    lastQuality = q;
                    stillSince = now;
                    refined = false;
                    byte[] jpeg;
                    do
                    {
                        jpeg = ImageConversion.EncodeArrayToJPG(pixels, GraphicsFormat.R8G8B8A8_UNorm, width, height, 0, q);
                        if (jpeg == null || jpeg.Length == 0) throw new InvalidOperationException("JPEG 编码失败。");
                        if (jpeg.Length <= MaxFrameBytes) break;
                        q -= 10;
                    } while (q >= 15);
                    if (jpeg.Length > MaxFrameBytes) throw new InvalidOperationException("图片过大，请降低分辨率。");
                    server.Publish(jpeg, false, width > 2560 || height > 2560);
                    format = "JPEG " + q;
                    return;
                }
                if (refined || now - stillSince < 0.3) return;
                refined = true;
                // The Game view's alpha is not display opacity. Pack RGB so PNG
                // renders exactly like the opaque preview, even with a clear camera.
                var rgb = new byte[pixels.Length / 4 * 3];
                for (int i = 0, j = 0; i < pixels.Length; i += 4)
                {
                    rgb[j++] = pixels[i];
                    rgb[j++] = pixels[i + 1];
                    rgb[j++] = pixels[i + 2];
                }
                var png = ImageConversion.EncodeArrayToPNG(rgb, GraphicsFormat.R8G8B8_UNorm, width, height);
                if (png != null && png.Length > 0 && png.Length <= MaxFrameBytes)
                {
                    server.Publish(png, true, true);
                    format = "PNG 无损";
                }
            });
        }

        void ReleaseTextures()
        {
            if (scaled) { scaled.Release(); Object.DestroyImmediate(scaled); }
            if (fallback) Object.DestroyImmediate(fallback);
            rgba = previous = null;
            havePrevious = false;
            format = Stats = null;
        }

        public void Dispose()
        {
            disposed = true;
            if (pending && !request.done) request.WaitForCompletion();
            ReleaseTextures();
        }
    }
}
