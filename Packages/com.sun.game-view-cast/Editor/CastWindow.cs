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
        const string InputKey = SessionKey + ".touch";
        const string MatchKey = SessionKey + ".match";
        const string BindingPrefix = "com.sun.game-view-cast.bound.v1.";
        static readonly int[] Sizes = { 854, 1280, 1920, 2560, 3200, 4096 };
        static readonly List<string> Presets = new List<string> { "UI 高清", "流畅", "自定义", "极速", "均衡" };
        [SerializeField] int preset = 1;
        [SerializeField] bool matchScreen = true;
        static readonly int[] Rates = { 5, 10, 15, 24, 30, 60 };
        [SerializeField] string address;
        [SerializeField] int port = 8787, maxSide = 1280, fps = 24, quality = 80;
        [SerializeField] bool flip;

        [NonSerialized] CastServer server;
        [NonSerialized] FramePump pump;
        [NonSerialized] TouchRouter router;
        [SerializeField] bool allowTouch = true;
        [NonSerialized] string touchError;
        [NonSerialized] string boundKey;
        [NonSerialized] double pairingEnd;
        [NonSerialized] Texture2D bindingQr;
        Label bindingNote, modeNote;
        Button bind, forget;
        VisualElement custom;
        [NonSerialized] PhoneResolution phone;
        [NonSerialized] string sizeError;
        [NonSerialized] Texture2D qr;
        [NonSerialized] string url, error;
        Label state, info, stats, warning, endpoint, qualityValue, foot;
        Toggle touch, match;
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
                rect.size = new Vector2(404, 794);
                window.position = rect;
            }
            window.Show();
        }

        void OnEnable()
        {
            EditorApplication.update += UpdateStream;
            EditorApplication.playModeStateChanged += OnPlayMode;
            EditorApplication.quitting += Stop;
            EditorApplication.delayCall += Restore;
        }

        void Restore()
        {
            string token = SessionState.GetString(SessionKey, "");
            if (server == null && token.Length > 0)
            {
                allowTouch = SessionState.GetBool(InputKey, allowTouch);
                matchScreen = SessionState.GetBool(MatchKey, matchScreen);
                StartCast(token);
            }
        }

        void OnPlayMode(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode) router?.Suspend();
        }

        void OnDisable()
        {
            EditorApplication.delayCall -= Restore;
            EditorApplication.quitting -= Stop;
            EditorApplication.update -= UpdateStream;
            EditorApplication.playModeStateChanged -= OnPlayMode;
            Release();
        }

        void OnDestroy() => Stop();

        void Release()
        {
            router?.Dispose();
            router = null;
            if (server != null) SyncPairing();
            server?.Dispose();
            server = null;
            pump?.Dispose();
            pump = null;
            try { phone?.Dispose(); }
            catch (Exception ex) { sizeError = "请手动恢复 Game 分辨率。 " + ex.GetBaseException().Message; }
            phone = null;
            if (qr) DestroyImmediate(qr);
            qr = null;
            if (bindingQr) DestroyImmediate(bindingQr);
            bindingQr = null;
            url = null;
        }

        void Stop()
        {
            SessionState.EraseString(SessionKey);
            SessionState.EraseBool(InputKey);
            SessionState.EraseBool(MatchKey);
            touchError = null;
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
                boundKey = EditorPrefs.GetString(BindingPrefix + port, "");
                server.RequirePairingForInput = true;
                server.ConfigurePairing(boundKey);
                pump = new FramePump(server);
                router = new TouchRouter(server);
                phone = new PhoneResolution();
                SessionState.SetString(SessionKey, token);
                SessionState.SetBool(InputKey, allowTouch);
                SessionState.SetBool(MatchKey, matchScreen);
                Refresh();
            }
            catch (Exception ex)
            {
                error = ex is SocketException ? "无法监听该地址。请刷新网卡或更换端口。 " + ex.Message : ex.GetBaseException().Message;
                Stop();
            }
        }

        // The phone selects a transmission profile. The Game view keeps the
        // real window dimensions for UI layout and normalized touch events.
        (int side, int rate, int jpeg, bool still, string title) Profile(string mode)
        {
            int index;
            switch (mode)
            {
                case "hd": index = 0; break;
                case "smooth": index = 1; break;
                case "fast": index = 3; break;
                case "balanced": index = 4; break;
                default: index = preset; break;
            }
            switch (index)
            {
                case 0: return (4096, 10, 95, true, "UI 高清");
                case 2: return (maxSide, fps, quality, false, "自定义");
                case 3: return (960, 60, 65, false, "极速");
                case 4: return (1600, 30, 85, false, "均衡");
                default: return (1280, 30, 76, false, "流畅");
            }
        }

        void UpdateStream()
        {
            if (server == null) return;
            try
            {
                if (server.Error != null) throw new InvalidOperationException(server.Error);
                SyncPairing();
                try { phone.Update(server, matchScreen); }
                catch (Exception ex)
                {
                    matchScreen = false;
                    SessionState.SetBool(MatchKey, false);
                    sizeError = "已关闭分辨率匹配。 " + ex.GetBaseException().Message;
                    phone.Restore();
                }
                var profile = Profile(server.RequestedMode);
                pump.Tick(profile.side, profile.rate, profile.jpeg, flip, profile.still);
                try { router.Tick(allowTouch && pump.Notice == null, flip); }
                catch (Exception ex)
                {
                    allowTouch = false;
                    SessionState.SetBool(InputKey, false);
                    router.Suspend();
                    touchError = "已关闭触控。 " + ex.GetBaseException().Message;
                }
            }
            catch (Exception ex)
            {
                error = "投屏已停止。 " + ex.GetBaseException().Message;
                Stop();
            }
        }

        // A binding belongs to this computer's Unity user and port. The normal
        // HTTP link always expires on Stop, even if a phone is bound.
        void TogglePairing()
        {
            if (server == null) return;
            if (server.PairingPending) server.CancelPairing();
            else
            {
                string key = NewToken();
                if (bindingQr) DestroyImmediate(bindingQr);
                bindingQr = CreateQr($"gvc://{address}:{port}/{key}/");
                server.BeginPairing(key);
                pairingEnd = EditorApplication.timeSinceStartup + 90;
            }
            SyncPairing();
            Refresh();
        }

        void SyncPairing()
        {
            string current = server.PairedKey ?? "";
            if (current != boundKey)
            {
                boundKey = current;
                if (current.Length != 0)
                {
                    EditorPrefs.SetString(BindingPrefix + port, current);
                    ShowNotification(new GUIContent("手机已绑定，下次打开 App 自动重连"), 2);
                }
            }
            if (bindingQr && !server.PairingPending)
            {
                DestroyImmediate(bindingQr);
                bindingQr = null;
            }
        }

        void ForgetPhone()
        {
            server?.CancelPairing();
            server?.ConfigurePairing(null);
            EditorPrefs.DeleteKey(BindingPrefix + port);
            boundKey = "";
            if (server != null) SyncPairing();
            Refresh();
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
            Add(idle, new Label("手机与电脑接入同一局域网。开始投屏后可临时扫码，也可绑定手机自动重连。"), "hint");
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

            var device = Add(body, new VisualElement(), "panel");
            var bindingRow = Add(device, new VisualElement(), "line");
            Add(bindingRow, new Label("安卓设备"), "grow");
            bind = Add(bindingRow, new Button(TogglePairing), "small");
            forget = Add(bindingRow, new Button(ForgetPhone) { text = "解绑" }, "small");
            forget.style.marginLeft = 8;
            bindingNote = Add(device, new Label(), "hint");
            bindingNote.style.marginTop = 4;
            var config = Add(body, new VisualElement(), "panel");
            Add(config, new Label("画面设置"), "section");
            var modes = Add(Row(config, "电脑预设"), new DropdownField(Presets, preset), "grow");
            modes.tooltip = "安卓 App 可直接切换画质。选择「跟随电脑」后使用此预设。浏览器及旧版 App 默认跟随电脑。";
            modes.RegisterValueChangedCallback(evt =>
            {
                preset = Presets.IndexOf(evt.newValue);
                Refresh();
            });
            modeNote = Add(config, new Label(), "hint");
            custom = Add(config, new VisualElement());
            Choice(custom, "长边上限", Sizes, maxSide, " px", v => maxSide = v);
            Choice(custom, "帧率上限", Rates, fps, " fps", v => fps = v);
            var q = Row(custom, "JPEG 画质");
            var slider = Add(q, new SliderInt(35, 100) { value = quality }, "grow");
            qualityValue = Add(q, new Label(quality.ToString()), "value");
            slider.RegisterValueChangedCallback(evt => { quality = evt.newValue; qualityValue.text = quality.ToString(); });
            var misc = Add(config, new VisualElement(), "line");
            var invert = Add(misc, new Toggle { text = "上下翻转", value = flip }, "grow");
            invert.RegisterValueChangedCallback(evt => flip = evt.newValue);
            Add(misc, new Button(GameViewSource.Show) { text = "显示 Game 视图" }, "small");
            match = Add(Add(config, new VisualElement(), "line"), new Toggle { text = "匹配手机分辨率" }, "grow");
            match.tooltip = "以第一台安卓客户端的全屏像素为准，随横竖屏切换。关闭后恢复 Game 原分辨率。传输清晰度仍受长边上限影响。";
            match.RegisterValueChangedCallback(evt =>
            {
                matchScreen = evt.newValue;
                sizeError = null;
                if (server != null) SessionState.SetBool(MatchKey, matchScreen);
                Refresh();
            });
            var inputRow = Add(config, new VisualElement(), "line");
            touch = Add(inputRow, new Toggle { text = "允许手机触控（仅 Play 模式）" }, "grow");
            touch.tooltip = "仅在 Play 中且 Game 有焦点时生效。有绑定时仅允许绑定手机触控，无绑定时允许临时连接的安卓客户端触控。";
            touch.RegisterValueChangedCallback(evt =>
            {
                allowTouch = evt.newValue && TouchRouter.Create != null;
                touchError = null;
                if (server != null) SessionState.SetBool(InputKey, allowTouch);
                if (!allowTouch) router?.Suspend();
                Refresh();
            });
            var bottom = Add(root, new VisualElement(), "bottom");
            warning = Add(bottom, new Label(), "warning");
            action = Add(bottom, new Button(() => { if (server == null) StartCast(NewToken()); else Stop(); }), "primary");
            foot = Add(bottom, new Label(), "foot");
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
            bool pending = on && bindingQr && server.PairingPending;
            bool paired = on ? !string.IsNullOrEmpty(boundKey) : EditorPrefs.HasKey(BindingPrefix + port);
            code.image = pending ? bindingQr : qr;
            bind.style.display = on ? DisplayStyle.Flex : DisplayStyle.None;
            bind.text = pending ? "取消绑定码" : paired ? "更换手机" : "绑定手机";
            forget.style.display = paired ? DisplayStyle.Flex : DisplayStyle.None;
            bindingNote.text = pending ? "请用新版 App 扫上方绑定码。扫码成功后替换原绑定，勿分享此码。" :
                paired ? "已绑定  ·  本机同端口跨工程可用，开启投屏后打开 App 自动重连。" :
                "绑定后本机同端口的工程可共用一台手机。仅在开启投屏时连接。";
            custom.style.display = preset == 2 ? DisplayStyle.Flex : DisplayStyle.None;
            string request = server?.RequestedMode;
            var profile = Profile(request);
            bool legacy = on && server.ViewerCount > 0 && !server.SupportsHD;
            string source = request == null ? "电脑" : "手机";
            modeNote.text = $"{source} · {profile.title}   {Math.Min(profile.side, legacy ? 2560 : 4096)} px 上限  ·  {profile.rate} fps" +
                (profile.still ? (legacy ? "  ·  JPEG" : "  ·  静止无损") : "");
            int count = server?.ViewerCount ?? 0;
            info.text = pending ? $"请用 App 扫码绑定  ·  {Math.Max(0, (int)Math.Ceiling(pairingEnd - EditorApplication.timeSinceStartup))} 秒" :
                count == 0 ? (paired ? "打开已绑定的 App 即可连接" : "临时观看码  ·  长期使用请点「绑定手机」") : $"{count} 个客户端已连接";
            stats.text = count == 0 ? "等待连接" : pump?.Stats ?? "正在获取画面…";
            endpoint.text = $"{address}:{port}";
            endpoint.tooltip = "地址包含临时密钥，请使用右侧按钮复制完整链接。";
            touch.SetEnabled(TouchRouter.Create != null);
            match.SetValueWithoutNotify(matchScreen);
            match.text = "匹配手机分辨率" + (phone?.Dimensions != null ? "  ·  " + phone.Dimensions :
                matchScreen && on ? "  ·  等待安卓连接" : "");
            touch.SetValueWithoutNotify(allowTouch && TouchRouter.Create != null);
            foot.text = TouchRouter.Create == null ? "仅观看 · 触控需安装并启用 Unity Input System" :
                allowTouch ? (paired ? "Play 触控仅限绑定手机  ·  仅在可信局域网使用" :
                    "未绑定时，持有链接的安卓客户端可在 Play 模式操作游戏。") :
                "仅观看 · HTTP 明文传输，请仅在可信局域网使用";
            string note = error ?? touchError ?? sizeError ?? phone?.Note ?? pump?.Notice;
            if (note == null && on && allowTouch && EditorApplication.isPlaying && !Application.isFocused)
                note = "请点击「显示 Game 视图」聚焦游戏，恢复手机触控。";
            if (!on && string.IsNullOrEmpty(address) && note == null) note = "未找到局域网 IPv4 地址，请联网后刷新。";
            warning.text = note ?? "";
            warning.style.display = note == null ? DisplayStyle.None : DisplayStyle.Flex;
        }
    }
}
