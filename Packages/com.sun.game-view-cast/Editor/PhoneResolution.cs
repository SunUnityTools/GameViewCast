using System;
using System.Reflection;
using UnityEditor;

namespace GameViewCast
{
    // Use the editor's own Game size selector. Only remove the object we created,
    // by reference; a matching custom entry can belong to the user.
    internal sealed class PhoneResolution : IDisposable
    {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly Assembly Editor = typeof(EditorWindow).Assembly;
        static readonly Type Sizes = Editor.GetType("UnityEditor.GameViewSizes");
        static readonly Type Size = Editor.GetType("UnityEditor.GameViewSize");
        static readonly Type Kind = Editor.GetType("UnityEditor.GameViewSizeType");
        static readonly Type Group = Editor.GetType("UnityEditor.GameViewSizeGroup");
        static readonly Type Game = Editor.GetType("UnityEditor.GameView");
        static readonly PropertyInfo Selection = Game?.GetProperty("selectedSizeIndex", Instance);
        static readonly MethodInfo Choose = Game?.GetMethod("SizeSelectionCallback", Instance, null,
            new[] { typeof(int), typeof(object) }, null);
        static readonly MethodInfo Count = Group?.GetMethod("GetTotalCount", Instance);
        static readonly MethodInfo At = Group?.GetMethod("GetGameViewSize", Instance);
        static readonly MethodInfo Add = Group?.GetMethod("AddCustomSize", Instance);
        static readonly MethodInfo Remove = Group?.GetMethod("RemoveCustomSize", Instance);
        static readonly PropertyInfo Width = Size?.GetProperty("width", Instance);
        static readonly PropertyInfo Height = Size?.GetProperty("height", Instance);
        static readonly PropertyInfo Mode = Size?.GetProperty("sizeType", Instance);
        static readonly PropertyInfo Collection = Sizes?.BaseType?.GetProperty("instance",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly PropertyInfo CurrentGroup = Sizes?.GetProperty("currentGroup", Instance);

        object group, original, temporary, selected;
        EditorWindow view;
        int requestedWidth, requestedHeight;
        double changedAt, checkAt;
        internal string Note { get; private set; }
        internal string Dimensions { get; private set; }

        static object ActiveGroup() => CurrentGroup?.GetValue(Collection?.GetValue(null));
        int Total => (int)Count.Invoke(group, null);
        object Entry(int index) => At.Invoke(group, new object[] { index });
        int Find(object value)
        {
            if (value == null) return -1;
            int total = Total;
            for (int i = 0; i < total; i++) if (ReferenceEquals(Entry(i), value)) return i;
            return -1;
        }

        void Select(int index)
        {
            Choose.Invoke(view, new object[] { index, null });
            view.Repaint();
        }

        internal void Update(CastServer server, bool enabled)
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < checkAt) return;
            checkAt = now + 0.2;
            if (!server.TryGetScreen(out int width, out int height))
            {
                Dimensions = null;
                requestedWidth = requestedHeight = 0;
                Restore();
                Note = null;
                return;
            }
            Dimensions = $"{width} × {height}";
            if (!enabled) { Restore(); Note = null; return; }
            if (width != requestedWidth || height != requestedHeight)
            {
                requestedWidth = width;
                requestedHeight = height;
                changedAt = now;
                Note = null;
            }
            if (now - changedAt < 0.3 || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode) return;
            var current = GameViewSource.Current();
            if (!current) { Note = "请打开 Game 视图以匹配手机分辨率。"; return; }
            if (view == current && selected != null && ReferenceEquals(ActiveGroup(), group)
                && (int)Width.GetValue(selected) == width && (int)Height.GetValue(selected) == height)
                return;
            Restore();
            if (Choose == null || Selection == null || Count == null || At == null || Add == null ||
                Remove == null || Width == null || Height == null || Mode == null || Kind == null ||
                Collection == null || CurrentGroup == null)
                throw new NotSupportedException("此 Unity 版本不支持匹配手机分辨率。");
            view = current;
            group = ActiveGroup();
            original = Entry((int)Selection.GetValue(current));
            object fixedSize = Enum.Parse(Kind, "FixedResolution");
            int n = Total, index = n;
            for (int i = 0; i < n; i++)
            {
                var candidate = Entry(i);
                if (Equals(Mode.GetValue(candidate), fixedSize) && (int)Width.GetValue(candidate) == width &&
                    (int)Height.GetValue(candidate) == height) { index = i; break; }
            }
            if (index == n)
            {
                temporary = Activator.CreateInstance(Size, Instance, null,
                    new object[] { fixedSize, width, height, "Game View Cast" }, null);
                Add.Invoke(group, new[] { temporary });
            }
            selected = Entry(index);
            Select(index);
            Note = null;
        }

        internal void Restore()
        {
            try
            {
                if (group == null) return;
                int temp = Find(temporary);
                if (view && ReferenceEquals(ActiveGroup(), group))
                {
                    int old = Find(original), current = (int)Selection.GetValue(view);
                    if (old >= 0 && current == Find(selected) && old != current) Select(old);
                }
                if (temp >= 0) Remove.Invoke(group, new object[] { temp });
            }
            finally
            {
                view = null;
                original = group = temporary = selected = null;
            }
        }

        public void Dispose() => Restore();
    }
}
