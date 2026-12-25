using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Phase = UnityEngine.InputSystem.TouchPhase;

namespace GameViewCast
{
    [UnityEditor.InitializeOnLoad]
    internal sealed class CastTouchDevice : ICastTouchDevice
    {
        static CastTouchDevice() => TouchRouter.Create = () => new CastTouchDevice();

        readonly Touchscreen screen = InputSystem.AddDevice<Touchscreen>("GameViewCastTouch");
        int id;
        bool held;
        Vector2 last;
        byte lastDisplay;

        public void Send(string phase, Vector2 position, byte display)
        {
            if (!screen.added) return;
            if (phase == "down")
            {
                if (held) Send("cancel", last, lastDisplay);
                held = true;
                id = id == int.MaxValue ? 1 : id + 1;
            }
            if (!held) return;
            var next = phase == "down" ? Phase.Began : phase == "move" ? Phase.Moved :
                phase == "up" ? Phase.Ended : Phase.Canceled;
            if (next == Phase.Moved && last == position) return;
            held = next == Phase.Began || next == Phase.Moved;
            last = position;
            lastDisplay = display;
            InputSystem.QueueStateEvent(screen, new TouchState
            {
                touchId = id, phase = next, position = position,
                pressure = held ? 1f : 0f, displayIndex = display
            });
        }

        public void Dispose()
        {
            if (!screen.added) return;
            // Reset only our own device. Never synthesize OS mouse or keyboard events.
            if (held) InputSystem.ResetDevice(screen);
            InputSystem.RemoveDevice(screen);
        }
    }
}
