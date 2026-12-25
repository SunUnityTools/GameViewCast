using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameViewCast
{
    internal sealed class CastWindow : EditorWindow
    {
        const string Folder = "Packages/com.sun.game-view-cast/Editor/";
        const string SessionKey = "com.sun.game-view-cast.active";
        static readonly int[] Sizes = { 854, 1280, 1920, 2560 };
        static readonly int[] Rates = { 5, 10, 15, 24, 30, 60 };
        [SerializeField] string address;
        [SerializeField] int port = 8787, maxSide = 1280, fps = 24, quality = 80;
        [SerializeField] bool flip;

        [NonSerialized] CastServer server;
        [NonSerialized] FramePump pump;
        [NonSerialized] Texture2D qr;
        [NonSerialized] string url, error;
        Label state, info, stats, warning, endpoint, qualityValue;
        VisualElement network, pairing, idle, badge;
        DropdownField adapters;
        Button action;
        Image code;

        [MenuItem("Tools/Game View Cast")]
        public static void Open()
        {
            bool existing = HasOpenInstances<CastWindow>();
            var window = GetWindow<CastWindow>("Game View Cast");
            window.minSize = new Vector2(350, 415);
            if (!existing && !window.docked)
            {
                var rect = window.position;
                rect.size = new Vector2(398, 666);
                window.position = rect;
            }
            window.Show();
        }

        void OnEnable()
        {
            EditorApplication.update += UpdateStream;
            EditorApplication.quitting += Stop;
            EditorApplication.delayCall += Restore;
        }

        void Restore()
        {
            string token = SessionState.GetString(SessionKey, "");
            if (server == null && token.Length > 0) StartCast(token);
        }

        void OnDisable()
        {
            EditorApplication.delayCall -= Restore;
            EditorApplication.quitting -= Stop;
            EditorApplication.update -= UpdateStream;
            Release();
        }

        void OnDestroy() => Stop();

        void Release()
        {
            server?.Dispose();
            server = null;
            pump?.Dispose();
            pump = null;
            if (qr) DestroyImmediate(qr);
            qr = null;
            url = null;
        }

        void Stop()
        {
            SessionState.EraseString(SessionKey);
            Release();
            Refresh();
        }

        static string NewToken()
        {
            byte[] bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }

        void StartCast(string token)
        {
            if (server != null) return;
            error = null;
            try
            {
                if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("没有可用的局域网 IPv4 地址，请检查网络。");
                if (port < 1024 || port > 65535) throw new ArgumentException("端口范围为 1024 至 65535。");
                var page = AssetDatabase.LoadAssetAtPath<TextAsset>(Folder + "Viewer.html.txt");
                if (!page) throw new InvalidOperationException("未找到手机预览页，请检查插件是否完整。");
                url = $"http://{address}:{port}/{token}/";
                qr = CreateQr(url);
                server = new CastServer(address, port, token, page.text);
                pump = new FramePump(server);
                SessionState.SetString(SessionKey, token);
                Refresh();
            }
            catch (Exception ex)
            {
                error = ex is SocketException ? "无法监听该地址。请刷新网卡或更换端口。 " + ex.Message : ex.GetBaseException().Message;
                Stop();
            }
        }

        void UpdateStream()
        {
            if (server == null) return;
            try
            {
                if (server.Error != null) throw new InvalidOperationException(server.Error);
                pump.Tick(maxSide, fps, quality, flip);
            }
            catch (Exception ex)
            {
                error = "投屏已停止。 " + ex.GetBaseException().Message;
                Stop();
            }
        }

        static Texture2D CreateQr(string value)
        {
            bool[,] matrix = CastQr.Encode(value);
            int n = matrix.GetLength(0), size = n + 8;
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; ++y)
                for (int x = 0; x < size; ++x)
                {
                    bool black = x >= 4 && x < n + 4 && y >= 4 && y < n + 4 && matrix[x - 4, y - 4];
                    pixels[(size - 1 - y) * size + x] = black ? Color.black : Color.white;
                }
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
                { filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            return tex;
        }

        void RefreshAddresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    var props = nic.GetIPProperties();
                    foreach (var addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        byte[] b = addr.Address.GetAddressBytes();
                        if (b[0] != 10 && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                            !(b[0] == 192 && b[1] == 168)) continue;
                        string ip = addr.Address.ToString();
                        if (list.Contains(ip)) continue;
                        if (props.GatewayAddresses.Count > 0) list.Insert(0, ip);
                        else list.Add(ip);
                    }
                }
            }
            catch (Exception ex) { error = ex.Message; }
            if (server == null && !list.Contains(address) && SessionState.GetString(SessionKey, "") == "")
                address = list.Count > 0 ? list[0] : "";
            if (address != "" && address != null && !list.Contains(address)) list.Add(address);
            adapters.choices = list;
            adapters.SetValueWithoutNotify(address);
        }

        static T Add<T>(VisualElement parent, T element, string css = null) where T : VisualElement
        {
            if (css != null) element.AddToClassList(css);
            parent.Add(element);
            return element;
        }

        static VisualElement Row(VisualElement parent, string title)
        {
            var row = Add(parent, new VisualElement(), "line");
            Add(row, new Label(title), "key");
            return row;
        }

        static void Choice(VisualElement parent, string title, int[] options, int current, string unit, Action<int> update)
        {
            var labels = new List<string>();
            foreach (int v in options) labels.Add(v + unit);
            var field = Add(Row(parent, title), new DropdownField(labels, Mathf.Max(0, Array.IndexOf(options, current))), "grow");
            field.RegisterValueChangedCallback(evt => update(options[labels.IndexOf(evt.newValue)]));
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.Clear();
            root.AddToClassList("cast");
            var theme = AssetDatabase.LoadAssetAtPath<StyleSheet>(Folder + "CastWindow.uss");
            if (theme && !root.styleSheets.Contains(theme)) root.styleSheets.Add(theme);
            var scroll = Add(root, new ScrollView(ScrollViewMode.Vertical), "grow");
            var body = Add(scroll, new VisualElement(), "body");
            var header = Add(body, new VisualElement(), "line");
            Add(header, new Label("Game View Cast"), "title");
            badge = Add(header, new VisualElement(), "badge");
            Add(badge, new VisualElement(), "dot");
            state = Add(badge, new Label(), "status");
            idle = Add(body, new VisualElement(), "panel");
            Add(idle, new Label("手机实时预览"), "section");
            Add(idle, new Label("手机与电脑接入同一局域网后，扫码即可观看。"), "hint");
            network = Add(idle, new VisualElement(), "group");
            var ipRow = Row(network, "本机地址");
            adapters = Add(ipRow, new DropdownField(), "grow");
            adapters.RegisterValueChangedCallback(evt => address = evt.newValue);
            Add(ipRow, new Button(() => { error = null; RefreshAddresses(); Refresh(); }) { text = "刷新" }, "small");
            var portInput = Add(Row(network, "监听端口"), new IntegerField { value = port }, "grow");
            portInput.RegisterValueChangedCallback(evt => port = evt.newValue);
            RefreshAddresses();

            pairing = Add(body, new VisualElement(), "panel");
            code = Add(pairing, new Image { scaleMode = ScaleMode.StretchToFill }, "qr");
            info = Add(pairing, new Label(), "center");
            stats = Add(pairing, new Label(), "metrics");
            var link = Add(pairing, new VisualElement(), "line");
            endpoint = Add(link, new Label(), "grow");
            Add(link, new Button(() => { EditorGUIUtility.systemCopyBuffer = url; ShowNotification(new GUIContent("已复制完整链接"), 1); })
                { text = "复制链接" }, "small");

            var config = Add(body, new VisualElement(), "panel");
            Add(config, new Label("画面设置"), "section");
            Choice(config, "长边上限", Sizes, maxSide, " px", v => maxSide = v);
            Choice(config, "帧率上限", Rates, fps, " fps", v => fps = v);
            var q = Row(config, "JPEG 画质");
            var slider = Add(q, new SliderInt(35, 95) { value = quality }, "grow");
            qualityValue = Add(q, new Label(quality.ToString()), "value");
            slider.RegisterValueChangedCallback(evt => { quality = evt.newValue; qualityValue.text = quality.ToString(); });
            var misc = Add(config, new VisualElement(), "line");
            var invert = Add(misc, new Toggle { text = "上下翻转", value = flip }, "grow");
            invert.RegisterValueChangedCallback(evt => flip = evt.newValue);
            Add(misc, new Button(GameViewSource.Show) { text = "显示 Game 视图" }, "small");
            var bottom = Add(root, new VisualElement(), "bottom");
            warning = Add(bottom, new Label(), "warning");
            action = Add(bottom, new Button(() => { if (server == null) StartCast(NewToken()); else Stop(); }), "primary");
            Add(bottom, new Label("只读预览  ·  HTTP 明文传输，请仅在可信局域网使用"), "foot");
            body.schedule.Execute(Refresh).Every(400);
            Refresh();
        }

        void Refresh()
        {
            if (action == null) return;
            bool on = server != null;
            idle.style.display = on ? DisplayStyle.None : DisplayStyle.Flex;
            pairing.style.display = on ? DisplayStyle.Flex : DisplayStyle.None;
            action.text = on ? "停止投屏" : "开始投屏";
            action.EnableInClassList("stop", on);
            badge.EnableInClassList("active", on);
            state.text = on ? (EditorApplication.isPlaying ? "Play 模式" : "编辑模式") : "未开启";
            code.image = qr;
            int count = server?.ViewerCount ?? 0;
            info.text = count == 0 ? "手机扫码观看" : $"{count} 个页面正在观看";
            stats.text = count == 0 ? "等待连接" : pump?.Stats ?? "正在获取画面…";
            endpoint.text = $"{address}:{port}";
            endpoint.tooltip = "地址包含临时密钥，请使用右侧按钮复制完整链接。";
            string note = error ?? pump?.Notice;
            if (!on && string.IsNullOrEmpty(address) && note == null) note = "未找到局域网 IPv4 地址，请联网后刷新。";
            warning.text = note ?? "";
            warning.style.display = note == null ? DisplayStyle.None : DisplayStyle.Flex;
        }
    }
}
