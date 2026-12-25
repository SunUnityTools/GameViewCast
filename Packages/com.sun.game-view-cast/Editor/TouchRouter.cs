using System;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

[assembly: InternalsVisibleTo("Sun.GameViewCast.Touch.Editor")]

namespace GameViewCast
{
    internal interface ICastTouchDevice : IDisposable
    {
        void Send(string phase, Vector2 position, byte display);
    }

    internal sealed class TouchRouter : IDisposable
    {
        // The optional assembly registers only when the project uses Input System.
        internal static Func<ICastTouchDevice> Create;
        ICastTouchDevice device;
        int sentAt = -1;
        readonly CastServer server;

        internal TouchRouter(CastServer server) { this.server = server; }

        internal void Tick(bool allow, bool flip)
        {
            if (!allow || Create == null || !EditorApplication.isPlaying ||
                !EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused || !Application.isFocused ||
                EditorApplication.isCompiling || EditorApplication.isUpdating || server.ViewerCount == 0)
            {
                Suspend();
                return;
            }

            server.InputEnabled = true;
            // Preserve very short taps: press and release must cross a player update.
            if (sentAt == Time.frameCount || !server.TryTakeTouch(out var touch)) return;
            if (!GameViewSource.GetGeometry(out Vector2 size, out byte display))
            {
                Suspend();
                return;
            }
            if (device == null)
            {
                if (touch.Phase != "down") return;
                device = Create();
            }
            float x = touch.X / 10000f, y = touch.Y / 10000f;
            var position = new Vector2(x * (size.x - 1), (flip ? y : 1 - y) * (size.y - 1));
            device.Send(touch.Phase, position, display);
            sentAt = Time.frameCount;
        }

        internal void Suspend()
        {
            if (server.InputEnabled) server.InputEnabled = false;
            var current = device;
            device = null;
            sentAt = -1;
            current?.Dispose();
        }

        public void Dispose() => Suspend();
    }
}
