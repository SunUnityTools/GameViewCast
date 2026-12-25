using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace GameViewCast
{
    // Unity has no public API for the composited Game view in Edit mode.
    // Isolate private bindings here. Never fall back to capturing the desktop.
    internal static class GameViewSource
    {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly Type View = typeof(EditorWindow).Assembly.GetType("UnityEditor.PlayModeView");
        static readonly Type Game = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        static readonly MethodInfo Main = View?.GetMethod("GetMainPlayModeView",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        static readonly FieldInfo Target = View?.GetField("m_TargetTexture", Instance);
        static readonly FieldInfo Texture = Game?.GetField("m_RenderTexture", Instance);
        static readonly FieldInfo Parent = typeof(EditorWindow).GetField("m_Parent", Instance);
        static readonly PropertyInfo Selected = Parent?.FieldType.GetProperty("actualView", Instance);
        static readonly PropertyInfo Display = View?.GetProperty("targetDisplay", Instance);
        static readonly PropertyInfo Gizmos = View?.GetProperty("showGizmos", Instance);
        static readonly PropertyInfo Imgui = View?.GetProperty("renderIMGUI", Instance);
        static readonly PropertyInfo Size = View?.GetProperty("targetSize", Instance);
        static readonly MethodInfo Prepare = View?.GetMethod("RenderView", Instance, null,
            new[] { typeof(Vector2), typeof(bool) }, null);
        static readonly MethodInfo Render = typeof(EditorGUIUtility).GetMethod("RenderPlayModeViewCamerasInternal",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null,
            new[] { typeof(RenderTexture), typeof(int), typeof(Vector2), typeof(bool), typeof(bool) }, null);

        internal static void Show()
        {
            if (Game == null) return;
            var window = EditorWindow.GetWindow(Game);
            window.ShowTab();
            window.Focus();
        }

        internal static EditorWindow Current()
        {
            var view = Main?.Invoke(null, null) as EditorWindow;
            return view && Game != null && Game.IsInstanceOfType(view) ? view : null;
        }

        internal static bool GetGeometry(out Vector2 size, out byte display)
        {
            size = Vector2.zero;
            display = 0;
            var view = Main?.Invoke(null, null) as EditorWindow;
            if (!view || Game == null || !Game.IsInstanceOfType(view)) return false;
            var source = Target?.GetValue(view) as RenderTexture;
            if (!source) source = Texture?.GetValue(view) as RenderTexture;
            if (!source || !source.IsCreated()) return false;
            size = new Vector2(source.width, source.height);
            display = (byte)(int)(Display?.GetValue(view) ?? 0);
            return size.x > 1 && size.y > 1;
        }

        internal static RenderTexture GetFrame(out string notice)
        {
            notice = null;
            if (Main == null || (Target == null && Texture == null) || Game == null)
                throw new NotSupportedException("此 Unity 版本的 Game 视图接口不兼容。");

            var view = Main.Invoke(null, null) as EditorWindow;
            if (!view || !Game.IsInstanceOfType(view))
            {
                notice = "请打开 Game 视图，切换到 Game 标签。";
                return null;
            }

            var parent = Parent?.GetValue(view);
            bool hidden = parent != null && Selected != null && !ReferenceEquals(Selected.GetValue(parent), view);
            var source = Target?.GetValue(view) as RenderTexture;
            if (!source) source = Texture?.GetValue(view) as RenderTexture;
            if (!hidden) view.Repaint();
            // An assembly reload destroys the render target of inactive tabs.
            // Let Unity allocate a replacement with the view's original dimensions.
            if (hidden && Prepare != null && Size?.GetValue(view) is Vector2 size && size.x > 1 && size.y > 1 &&
                (!source || !source.IsCreated() || source.width != Mathf.RoundToInt(size.x) ||
                    source.height != Mathf.RoundToInt(size.y)))
            {
                var previous = RenderTexture.active;
                try { source = Prepare.Invoke(view, new object[] { new Vector2(-1, -1), false }) as RenderTexture; }
                finally { RenderTexture.active = previous; }
            }
            if (!source || !source.IsCreated() || source.width <= 1 || source.height <= 1)
            {
                notice = "等待 Game 画面，请先显示一次 Game 标签。";
                return null;
            }
            if (hidden)
            {
                // Inactive tabs get no Repaint event. RenderView would only return the
                // stale texture outside OnGUI, so ask Unity's compositor to refresh it.
                if (Render == null)
                {
                    notice = "当前版本需要保持 Game 标签可见。";
                    return null;
                }
                var previous = RenderTexture.active;
                try
                {
                    Render.Invoke(null, new[] { source, Display?.GetValue(view) ?? 0,
                        new Vector2(-1, -1), Gizmos?.GetValue(view) ?? false, Imgui?.GetValue(view) ?? true });
                }
                finally { RenderTexture.active = previous; }
            }
            return source;
        }
    }
}
