using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GameViewCast
{
    internal struct CastTouch
    {
        public int X, Y;
        public string Phase;
        internal bool Paired;
    }

    // No Unity calls run on the network threads.
    internal sealed class CastServer : IDisposable
    {
        sealed class Viewer
        {
            public string Id;
            public long Seen, LastSequence;
            public long ScreenSeen, ScreenOrder;
            public int Width, Height;
            public bool Paired, HD;
            public TcpClient Stream;
            public string Mode;
            public long StreamOrder;
        }

        const int MaxClients = 16;
        const int TimeoutMs = 5000;
        const int GestureTimeoutMs = 2000;
        const int MaxTouches = 128;
        const int PairingTimeoutMs = 90000;
        const int HeartbeatMs = 500;
        const string InputHeader = "X-Cast-Input: touch\r\n";
        readonly TcpListener listener;
        readonly Thread acceptThread;
        readonly string host, root, challenge;
        readonly byte[] page;
        readonly object gate = new object();
        readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        readonly List<Viewer> viewers = new List<Viewer>();
        readonly List<CastTouch> touches = new List<CastTouch>();
        readonly Stopwatch timer = Stopwatch.StartNew();
        volatile bool stopped;
        volatile string error;
        long sequence = DateTime.UtcNow.Ticks;
        long screenOrder;
        string frameId;
        byte[] frame;
        bool framePng, frameRequiresHD;
        string pairedKey, pairedRoot, pendingKey, pendingRoot;
        long pendingUntil;
        bool inputEnabled, requirePairingForInput;
        Viewer gestureOwner;
        CastTouch lastTouch, delivered;
        long lastTouchTime;

        public string Error => error;

        public CastServer(string address, int port, string token, string html)
        {
            var ip = IPAddress.Parse(address);
            if (ip.AddressFamily != AddressFamily.InterNetwork || ip.Equals(IPAddress.Any))
                throw new ArgumentException("Select a specific IPv4 address.", nameof(address));
            if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            if (!ValidId(token)) throw new ArgumentException("Invalid session ID.", nameof(token));

            host = ip + ":" + port.ToString(CultureInfo.InvariantCulture);
            root = "/" + token + "/";
            byte[] nonce = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
            challenge = Hex(nonce);
            page = Encoding.UTF8.GetBytes(html);
            listener = new TcpListener(ip, port);
            acceptThread = new Thread(Accept) { IsBackground = true, Name = "Game View Cast listener" };
            try
            {
                listener.Start(MaxClients);
                acceptThread.Start();
            }
            catch
            {
                listener.Stop();
                throw;
            }
        }

        public int ViewerCount
        {
            get
            {
                lock (gate)
                {
                    RemoveInactiveViewers(timer.ElapsedMilliseconds);
                    return viewers.Count;
                }
            }
        }

        // All viewers share one frame. Downgrade as soon as a legacy viewer arrives.
        internal bool SupportsHD
        {
            get
            {
                lock (gate)
                {
                    RemoveInactiveViewers(timer.ElapsedMilliseconds);
                    foreach (var viewer in viewers) if (!viewer.HD) return false;
                    return viewers.Count > 0;
                }
            }
        }

        // Encoding is shared. An active bound app takes precedence; otherwise
        // let the earliest streaming app control the preset until it leaves.
        Viewer ModeOwner(long now)
        {
            Viewer owner = null;
            foreach (var viewer in viewers)
            {
                if (viewer.Stream == null || now - viewer.Seen >= TimeoutMs) continue;
                if (owner == null || viewer.Paired && !owner.Paired ||
                    viewer.Paired == owner.Paired && viewer.StreamOrder < owner.StreamOrder)
                    owner = viewer;
            }
            return owner;
        }

        internal string RequestedMode
        {
            get
            {
                lock (gate)
                {
                    string mode = ModeOwner(timer.ElapsedMilliseconds)?.Mode;
                    return mode == "editor" ? null : mode;
                }
            }
        }

        static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        // The long-lived secret is shared out of band via QR. Only a session-scoped
        // bearer URL travels over HTTP, which still requires a trusted local network.
        string PairRoot(string key)
        {
            if (key == null || key.Length != 32) throw new ArgumentException("Invalid pairing key.");
            foreach (char c in key)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f'))
                    throw new ArgumentException("Invalid pairing key.");
            using (var mac = new HMACSHA256(Encoding.ASCII.GetBytes(key)))
                return "/" + Hex(mac.ComputeHash(Encoding.ASCII.GetBytes("gvc-v1:" + challenge))) + "/";
        }

        internal string PairedKey { get { lock (gate) return pairedKey; } }
        internal bool PairingPending { get { lock (gate) return Pending(); } }

        internal void ConfigurePairing(string savedKey)
        {
            if (string.IsNullOrEmpty(savedKey)) savedKey = null;
            string path = savedKey == null ? null : PairRoot(savedKey);
            lock (gate) ReplacePairing(savedKey, path);
        }

        internal void BeginPairing(string key)
        {
            string path = PairRoot(key);
            lock (gate)
            {
                pendingKey = key;
                pendingRoot = path;
                pendingUntil = timer.ElapsedMilliseconds + PairingTimeoutMs;
            }
        }

        internal void CancelPairing()
        {
            lock (gate) pendingKey = pendingRoot = null;
        }

        bool Pending()
        {
            if (timer.ElapsedMilliseconds >= pendingUntil) pendingKey = pendingRoot = null;
            return pendingKey != null;
        }

        void ReplacePairing(string key, string path)
        {
            pendingKey = pendingRoot = null;
            if (pairedKey == key) return;
            pairedKey = key;
            pairedRoot = path;
            viewers.RemoveAll(v => v.Paired);
            CancelInput(true);
            if (requirePairingForInput && key != null) CancelInput(false);
            Monitor.PulseAll(gate);
        }

        // An active finger needs a final cancel even when its queued release is discarded.
        void CancelInput(bool paired)
        {
            if (gestureOwner?.Paired == paired) gestureOwner = null;
            touches.RemoveAll(t => t.Paired == paired);
            if (delivered.Paired == paired && (delivered.Phase == "down" || delivered.Phase == "move"))
            {
                var cancel = delivered;
                cancel.Phase = "cancel";
                touches.Insert(0, cancel);
            }
        }

        internal bool RequirePairingForInput
        {
            get { lock (gate) return requirePairingForInput; }
            set
            {
                lock (gate)
                {
                    if (stopped || value == requirePairingForInput) return;
                    requirePairingForInput = value;
                    if (value && pairedRoot != null) CancelInput(false);
                    Monitor.PulseAll(gate);
                }
            }
        }

        bool InputAllowed(bool paired) => inputEnabled && (!requirePairingForInput || pairedRoot == null || paired);

        // A valid Android report leases control for five seconds. Frame-only polling
        // does not extend that lease. Prefer the active bound stream, then the first reporter.
        public bool TryGetScreen(out int width, out int height)
        {
            lock (gate)
            {
                long now = timer.ElapsedMilliseconds;
                Viewer active = ModeOwner(now), owner = null;
                foreach (Viewer viewer in viewers)
                {
                    if (viewer.Width == 0 || now - viewer.ScreenSeen >= TimeoutMs) continue;
                    if (viewer == active && viewer.Paired) { owner = viewer; break; }
                    if (owner == null || viewer.ScreenOrder < owner.ScreenOrder) owner = viewer;
                }
                width = owner?.Width ?? 0;
                height = owner?.Height ?? 0;
                return owner != null;
            }
        }

        public bool InputEnabled
        {
            get { lock (gate) return inputEnabled; }
            set
            {
                lock (gate)
                {
                    if (stopped || value == inputEnabled) return;
                    inputEnabled = value;
                    gestureOwner = null;
                    delivered = default;
                    touches.Clear();
                    Monitor.PulseAll(gate); // Advertise the change even on an idle frame.
                }
            }
        }

        public bool TryTakeTouch(out CastTouch touch)
        {
            lock (gate)
            {
                CancelExpiredGesture(timer.ElapsedMilliseconds);
                if (touches.Count == 0)
                {
                    touch = default;
                    return false;
                }
                delivered = touch = touches[0];
                touches.RemoveAt(0);
                return true;
            }
        }

        // All viewer and gesture bookkeeping below runs with gate held.
        Viewer FindViewer(string id, bool paired)
        {
            foreach (Viewer viewer in viewers)
                if (viewer.Id == id && viewer.Paired == paired) return viewer;
            return null;
        }

        void RemoveInactiveViewers(long now)
        {
            for (int i = viewers.Count - 1; i >= 0; --i)
                if (now - viewers[i].Seen >= TimeoutMs) viewers.RemoveAt(i);
        }

        static bool ValidSize(int width, int height) =>
            width >= 240 && width <= 4096 && height >= 240 && height <= 4096 && width * height <= 10000000;

        Viewer RegisterViewer(string id, int width, int height, bool paired, bool hd)
        {
            long now = timer.ElapsedMilliseconds;
            RemoveInactiveViewers(now);
            var viewer = FindViewer(id, paired);
            if (viewer == null) viewer = new Viewer { Id = id, Paired = paired };
            else viewers.Remove(viewer);
            // Streaming clients register only once. Never evict one to admit a short poll.
            if (viewers.Count >= 2 * MaxClients) viewers.RemoveAt(viewers.FindIndex(v => v.Stream == null));
            viewer.Seen = now;
            viewer.HD = hd;
            if (ValidSize(width, height))
            {
                if (viewer.Width == 0 || now - viewer.ScreenSeen >= TimeoutMs)
                    viewer.ScreenOrder = ++screenOrder;
                viewer.ScreenSeen = now;
                viewer.Width = width;
                viewer.Height = height;
            }
            viewers.Add(viewer);
            return viewer;
        }

        void CancelExpiredGesture(long now)
        {
            if (gestureOwner == null) return;
            if (now - lastTouchTime < GestureTimeoutMs && now - gestureOwner.Seen < TimeoutMs) return;
            lastTouch.Phase = "cancel";
            touches.Add(lastTouch);
            gestureOwner = null;
        }

        string ReceiveTouch(string route, string id, long seq, CastTouch touch)
        {
            lock (gate)
            {
                touch.Paired = route != root;
                if (touch.Paired && route != pairedRoot) return "404 Not Found";
                if (!InputAllowed(touch.Paired) || stopped) return "403 Forbidden";
                long now = timer.ElapsedMilliseconds;
                CancelExpiredGesture(now);
                RemoveInactiveViewers(now);
                Viewer viewer = FindViewer(id, touch.Paired);
                if (viewer == null) return "403 Forbidden";
                if (seq <= viewer.LastSequence) return "409 Conflict";
                viewer.LastSequence = seq;

                if (touch.Phase == "down")
                {
                    // Always leave room for the last move and a terminal up/cancel.
                    if (gestureOwner != null || touches.Count > MaxTouches - 3) return "409 Conflict";
                    gestureOwner = viewer;
                }
                else if (gestureOwner != viewer) return "409 Conflict";

                lastTouchTime = now;
                if (touch.Phase == "move")
                {
                    // A stationary keepalive renews the gesture without synthesizing a drag.
                    if (touch.X == lastTouch.X && touch.Y == lastTouch.Y) return "204 No Content";
                    int last = touches.Count - 1;
                    if (last >= 0 && touches[last].Phase == "move") touches.RemoveAt(last);
                }
                if (touch.Phase == "up" || touch.Phase == "cancel") gestureOwner = null;
                touches.Add(touch);
                lastTouch = touch;
                return "204 No Content";
            }
        }

        // Ownership of the completed image transfers to the server. Slow clients skip old frames.
        public void Publish(byte[] jpeg) => Publish(jpeg, false, false);

        internal void Publish(byte[] data, bool png, bool requiresHD)
        {
            if (data == null || data.Length == 0) return;
            lock (gate)
            {
                if (stopped) return;
                frame = data;
                framePng = png;
                frameRequiresHD = png || requiresHD;
                frameId = (++sequence).ToString(CultureInfo.InvariantCulture);
                Monitor.PulseAll(gate);
            }
        }

        public void ClearFrame()
        {
            lock (gate) frame = null;
        }

        void Accept()
        {
            try
            {
                while (!stopped)
                {
                    TcpClient client = listener.AcceptTcpClient();
                    lock (gate)
                    {
                        if (stopped || clients.Count >= MaxClients)
                        {
                            client.Close();
                            continue;
                        }
                        clients.Add(client);
                        var thread = new Thread(() => Serve(client))
                            { IsBackground = true, Name = "Game View Cast viewer" };
                        thread.Start();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!stopped) error = ex.Message;
            }
        }

        void Serve(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.SendTimeout = client.ReceiveTimeout = TimeoutMs;
                NetworkStream stream = client.GetStream();
                using (var input = new BufferedStream(stream))
                {
                    var buffer = new byte[8192];
                    while (!stopped)
                    {
                        string request = ReadHeader(input, buffer);
                        if (request == null || !Respond(request, stream, client)) break;
                    }
                }
            }
            catch (IOException) { } // Disconnect, interrupted write or idle timeout.
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { } // Disconnected before GetStream.
            catch (Exception) when (stopped) { } // Mono may clear the socket while configuring it.
            finally
            {
                client.Close();
                lock (gate) clients.Remove(client);
            }
        }

        string ReadHeader(Stream input, byte[] buffer)
        {
            long deadline = timer.ElapsedMilliseconds + TimeoutMs;
            int tail = 0;
            for (int i = 0; i < buffer.Length; ++i)
            {
                int b = input.ReadByte();
                if (b < 0 || timer.ElapsedMilliseconds > deadline) break;
                buffer[i] = (byte)b;
                tail = (tail << 8) | b;
                if (tail == 0x0D0A0D0A) return Encoding.ASCII.GetString(buffer, 0, i - 3);
            }
            return null;
        }

        bool Respond(string request, Stream output, TcpClient client)
        {
            string[] lines = request.Split('\n');
            string[] parts = lines[0].TrimEnd().Split(' ');
            if (parts.Length != 3 || (parts[0] != "GET" && parts[0] != "POST") || parts[2] != "HTTP/1.1")
                return Send(output, "400 Bad Request", false);

            bool keep = true, validHost = false, android = false, hd = false, streaming = false;
            string mode = null;
            for (int i = 1; i < lines.Length; ++i)
            {
                int colon = lines[i].IndexOf(':');
                if (colon < 1) return Send(output, "400 Bad Request", false);
                string name = lines[i].Substring(0, colon).Trim().ToLowerInvariant();
                if (name == "transfer-encoding") return Send(output, "400 Bad Request", false);
                string value = lines[i].Substring(colon + 1).Trim();
                if (name == "content-length" && value != "0") return Send(output, "400 Bad Request", false);
                if (name == "x-cast-client")
                {
                    if (android || value != "android") return Send(output, "400 Bad Request", false);
                    android = true;
                }
                if (name == "x-cast-hd")
                {
                    if (hd || value != "1") return Send(output, "400 Bad Request", false);
                    hd = true;
                }
                if (name == "x-cast-stream")
                {
                    if (streaming || value != "1") return Send(output, "400 Bad Request", false);
                    streaming = true;
                }
                if (name == "x-cast-mode")
                {
                    if (mode != null || (value != "fast" && value != "smooth" && value != "balanced" &&
                        value != "hd" && value != "editor")) return Send(output, "400 Bad Request", false);
                    mode = value;
                }
                if (name == "connection" && value.Equals("close", StringComparison.OrdinalIgnoreCase))
                    keep = false;
                if (name == "host")
                {
                    if (validHost || (value != host && value + ":80" != host))
                        return Send(output, "400 Bad Request", false);
                    validHost = true;
                }
            }
            if (!validHost) return Send(output, "400 Bad Request", false);

            string path = parts[1];
            if (parts[0] == "GET")
            {
                if (android && path == "/cast/challenge")
                    return Send(output, "200 OK", keep, null, "X-Cast-Challenge: " + challenge + "\r\n");
                if (path == root) return Send(output, "200 OK", keep, page, "Content-Type: text/html; charset=utf-8\r\n");
                if (path + "/" == root) return Send(output, "302 Found", keep, null, "Location: " + root + "\r\n");
            }

            // For Android a derived route may replace the temporary root. Authenticate
            // under the same lock as frame delivery or input to respect revocation.
            string route = root;
            if (!path.StartsWith(root, StringComparison.Ordinal))
            {
                if (!android || path.Length < 66 || path[0] != '/' || path[65] != '/')
                    return Send(output, "404 Not Found", false);
                route = path.Substring(0, 66);
            }
            string action = path.Substring(route.Length);
            if (parts[0] == "POST")
            {
                if (!android || !action.StartsWith("input?", StringComparison.Ordinal))
                    return Send(output, "400 Bad Request", false);
                string status = ParseTouch(route, action.Substring(6));
                return Send(output, status, keep, null, status == "204 No Content" ? InputHeader : "");
            }
            if (!action.StartsWith("frame?", StringComparison.Ordinal))
                return Send(output, "404 Not Found", false);

            string id = null, since = null, sw = null, sh = null;
            foreach (string arg in action.Substring(6).Split('&'))
            {
                if (arg.StartsWith("id=", StringComparison.Ordinal)) id = arg.Substring(3);
                if (arg.StartsWith("since=", StringComparison.Ordinal)) since = arg.Substring(6);
                if (android && arg.StartsWith("sw=", StringComparison.Ordinal))
                    sw = sw == null ? arg.Substring(3) : "";
                if (android && arg.StartsWith("sh=", StringComparison.Ordinal))
                    sh = sh == null ? arg.Substring(3) : "";
            }
            if (!ValidId(id)) return Send(output, "400 Bad Request", false);
            int.TryParse(sw, NumberStyles.None, CultureInfo.InvariantCulture, out int width);
            int.TryParse(sh, NumberStyles.None, CultureInfo.InvariantCulture, out int height);

            if (streaming)
            {
                if (!android || !hd) return Send(output, "400 Bad Request", false);
                StreamFrames(client, output, route, id, width, height, mode ?? "smooth");
                return false;
            }
            string result = Poll(route, hd, id, since, width, height, out byte[] image, out string headers);
            return !stopped && Send(output, result, keep, image, headers);
        }

        bool AuthorizeFrame(string route)
        {
            if (stopped) return false;
            if (route == root || route == pairedRoot) return true;
            if (!Pending() || route != pendingRoot) return false;
            ReplacePairing(pendingKey, pendingRoot);
            return true;
        }

        // One close-delimited HTTP response contains repeated big-endian (flags, size)
        // pairs followed by the encoded image. Zero-size packets renew an idle lease.
        void StreamFrames(TcpClient client, Stream output, string route, string id, int width, int height, string mode)
        {
            client.SendBufferSize = 64 * 1024;
            client.SendTimeout = 2000;
            bool paired = route != root;
            Viewer viewer = null;
            lock (gate)
            {
                if (AuthorizeFrame(route))
                {
                    viewer = RegisterViewer(id, width, height, paired, true);
                    if (viewer.StreamOrder == 0) viewer.StreamOrder = ++screenOrder;
                    // Rotation and quality changes open a replacement connection with
                    // the same viewer ID. Only that connection can renew the lease.
                    viewer.Stream = client;
                    viewer.Mode = mode;
                    Monitor.PulseAll(gate);
                }
            }
            if (viewer == null) { Send(output, "404 Not Found", false); return; }
            try
            {
                Send(output, "200 OK", false, null, "Content-Type: application/x-gameviewcast-stream\r\n" +
                    "X-Cast-Stream: 1\r\n" + (paired ? "X-Cast-Paired: 1\r\n" : ""), true);
                bool reported = ValidSize(width, height);
                byte[] prefix = new byte[8192];
                int previous = -1;
                long sent = -1;
                while (!stopped)
                {
                    byte[] image;
                    int flags;
                    lock (gate)
                    {
                        long deadline = timer.ElapsedMilliseconds + HeartbeatMs;
                        while (true)
                        {
                            if (stopped || viewer.Stream != client || !viewers.Contains(viewer) ||
                                (paired && route != pairedRoot)) return;
                            long now = timer.ElapsedMilliseconds;
                            flags = (InputAllowed(paired) ? 1 : 0) | (frame != null ? 2 : 0) |
                                (ModeOwner(now) == viewer ? 4 : 0);
                            image = sent != sequence ? frame : null;
                            if (image != null || flags != previous || now >= deadline) break;
                            Monitor.Wait(gate, (int)(deadline - now));
                        }
                        previous = flags;
                        if (image != null) { sent = sequence; flags &= ~2; }
                    }
                    // No queue: a slow writer takes the latest frame on its next pass.
                    // Send the prefix and first bytes together instead of a tiny TCP packet.
                    int length = image?.Length ?? 0;
                    prefix[3] = (byte)flags;
                    prefix[4] = (byte)(length >> 24);
                    prefix[5] = (byte)(length >> 16);
                    prefix[6] = (byte)(length >> 8);
                    prefix[7] = (byte)length;
                    int first = Math.Min(length, prefix.Length - 8);
                    if (first > 0) Buffer.BlockCopy(image, 0, prefix, 8, first);
                    output.Write(prefix, 0, 8 + first);
                    if (length > first) output.Write(image, first, length - first);
                    lock (gate)
                    {
                        if (viewer.Stream != client || !viewers.Contains(viewer)) return;
                        viewer.Seen = timer.ElapsedMilliseconds;
                        if (reported) viewer.ScreenSeen = viewer.Seen;
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    if (viewer.Stream == client)
                    {
                        viewer.Stream = null;
                        Monitor.PulseAll(gate);
                    }
                }
            }
        }

        string Poll(string route, bool hd, string id, string since, int width, int height,
            out byte[] image, out string headers)
        {
            image = null;
            headers = "";
            bool paired = route != root;
            lock (gate)
            {
                if (!AuthorizeFrame(route)) return "404 Not Found";
                RegisterViewer(id, width, height, paired, hd);
                if (frame == null || frameId == since || (!hd && frameRequiresHD)) Monitor.Wait(gate, 1000);
                if (stopped || (paired && route != pairedRoot)) return "404 Not Found";
                if (paired) headers += "X-Cast-Paired: 1\r\n";
                if (InputAllowed(paired)) headers += InputHeader;
                if (frame == null || (!hd && frameRequiresHD)) return "204 No Content";
                if (frameId == since)
                {
                    if (hd) headers += "X-Cast-Unchanged: 1\r\n";
                    return "204 No Content";
                }
                image = frame;
                headers += "Content-Type: " + (framePng ? "image/png" : "image/jpeg") +
                    "\r\nX-Frame-Id: " + frameId + "\r\n";
                return "200 OK";
            }
        }

        string ParseTouch(string route, string query)
        {
            const string bad = "400 Bad Request";
            string[] fields = query.Split('&');
            if (fields.Length != 5 || query.IndexOf('\0') >= 0) return bad;
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string field in fields)
            {
                int split = field.IndexOf('=');
                if (split < 1) return bad;
                string name = field.Substring(0, split);
                if (args.ContainsKey(name)) return bad;
                args.Add(name, field.Substring(split + 1));
            }
            var culture = CultureInfo.InvariantCulture;
            if (!args.TryGetValue("id", out string id) || !ValidId(id) ||
                !args.TryGetValue("seq", out string seq) || !long.TryParse(seq, NumberStyles.None, culture, out long n) || n <= 0 ||
                !args.TryGetValue("x", out string x) || !int.TryParse(x, NumberStyles.None, culture, out int px) || px > 10000 ||
                !args.TryGetValue("y", out string y) || !int.TryParse(y, NumberStyles.None, culture, out int py) || py > 10000 ||
                !args.TryGetValue("phase", out string phase) ||
                (phase != "down" && phase != "move" && phase != "up" && phase != "cancel")) return bad;
            return ReceiveTouch(route, id, n, new CastTouch { X = px, Y = py, Phase = phase });
        }

        static bool ValidId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
            foreach (char c in value)
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') return false;
            return true;
        }

        static bool Send(Stream output, string status, bool keep, byte[] body = null, string headers = "",
            bool streaming = false)
        {
            if (!streaming && status != "204 No Content")
                headers += "Content-Length: " + (body?.Length ?? 0).ToString(CultureInfo.InvariantCulture) + "\r\n";
            var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + headers +
                "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n" +
                "X-Content-Type-Options: nosniff\r\nCross-Origin-Resource-Policy: same-origin\r\n" +
                "Connection: " + (keep ? "keep-alive" : "close") + "\r\n\r\n");
            output.Write(bytes, 0, bytes.Length);
            if (body != null) output.Write(body, 0, body.Length);
            return keep;
        }

        public void Dispose()
        {
            TcpClient[] connections;
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                connections = new TcpClient[clients.Count];
                clients.CopyTo(connections);
                frame = null;
                inputEnabled = false;
                gestureOwner = null;
                touches.Clear();
                viewers.Clear();
                Monitor.PulseAll(gate);
            }
            listener.Stop();
            foreach (var client in connections) client.Close();
            acceptThread.Join(150);
        }
    }
}
