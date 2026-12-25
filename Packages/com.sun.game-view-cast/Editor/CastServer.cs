using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace GameViewCast
{
    internal struct CastTouch
    {
        public int X, Y;
        public string Phase;
    }

    // HTTP preview is read-only by default. No Unity calls run on the network threads.
    internal sealed class CastServer : IDisposable
    {
        sealed class Viewer
        {
            public string Id;
            public long Seen, LastSequence;
            public long ScreenSeen, ScreenOrder;
            public int Width, Height;
        }

        const int MaxClients = 16;
        const int TimeoutMs = 5000;
        const int GestureTimeoutMs = 2000;
        const int MaxTouches = 128;
        const string InputHeader = "X-Cast-Input: touch\r\n";
        readonly TcpListener listener;
        readonly Thread acceptThread;
        readonly string host, root;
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
        bool inputEnabled;
        Viewer gestureOwner;
        CastTouch lastTouch;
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

        // A valid Android report leases control for five seconds. Frame-only polling
        // does not extend that lease. The earliest uninterrupted reporter wins.
        public bool TryGetScreen(out int width, out int height)
        {
            lock (gate)
            {
                long now = timer.ElapsedMilliseconds;
                Viewer owner = null;
                foreach (Viewer viewer in viewers)
                {
                    if (viewer.Width == 0 || now - viewer.ScreenSeen >= TimeoutMs) continue;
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
                touch = touches[0];
                touches.RemoveAt(0);
                return true;
            }
        }

        // All viewer and gesture bookkeeping below runs with gate held.
        Viewer FindViewer(string id)
        {
            foreach (Viewer viewer in viewers)
                if (viewer.Id == id) return viewer;
            return null;
        }

        void RemoveInactiveViewers(long now)
        {
            for (int i = viewers.Count - 1; i >= 0; --i)
                if (now - viewers[i].Seen >= TimeoutMs) viewers.RemoveAt(i);
        }

        void RegisterViewer(string id, int width, int height)
        {
            long now = timer.ElapsedMilliseconds;
            RemoveInactiveViewers(now);
            var viewer = FindViewer(id);
            if (viewer == null) viewer = new Viewer { Id = id };
            else viewers.Remove(viewer);
            if (viewers.Count >= 2 * MaxClients) viewers.RemoveAt(0);
            viewer.Seen = now;
            if (width >= 240 && width <= 4096 && height >= 240 && height <= 4096 &&
                width * height <= 10000000)
            {
                if (viewer.Width == 0 || now - viewer.ScreenSeen >= TimeoutMs)
                    viewer.ScreenOrder = ++screenOrder;
                viewer.ScreenSeen = now;
                viewer.Width = width;
                viewer.Height = height;
            }
            viewers.Add(viewer);
        }

        void CancelExpiredGesture(long now)
        {
            if (gestureOwner == null) return;
            if (now - lastTouchTime < GestureTimeoutMs && now - gestureOwner.Seen < TimeoutMs) return;
            lastTouch.Phase = "cancel";
            touches.Add(lastTouch);
            gestureOwner = null;
        }

        string ReceiveTouch(string id, long seq, CastTouch touch)
        {
            lock (gate)
            {
                if (!inputEnabled || stopped) return "403 Forbidden";
                long now = timer.ElapsedMilliseconds;
                CancelExpiredGesture(now);
                RemoveInactiveViewers(now);
                Viewer viewer = FindViewer(id);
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

        // Ownership of the completed JPEG transfers to the server. Slow clients skip old frames.
        public void Publish(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length == 0) return;
            lock (gate)
            {
                if (stopped) return;
                frame = jpeg;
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
                        if (request == null || !Respond(request, stream)) break;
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

        bool Respond(string request, Stream output)
        {
            string[] lines = request.Split('\n');
            string[] parts = lines[0].TrimEnd().Split(' ');
            if (parts.Length != 3 || (parts[0] != "GET" && parts[0] != "POST") || parts[2] != "HTTP/1.1")
                return Send(output, "400 Bad Request", false);

            bool keep = true, validHost = false, android = false;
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
            if (parts[0] == "POST")
            {
                if (!path.StartsWith(root, StringComparison.Ordinal)) return Send(output, "404 Not Found", false);
                if (!android || !path.StartsWith(root + "input?", StringComparison.Ordinal))
                    return Send(output, "400 Bad Request", false);
                string status = ParseTouch(path.Substring(root.Length + 6));
                return Send(output, status, keep, null, status == "204 No Content" ? InputHeader : "");
            }
            if (path == root) return Send(output, "200 OK", keep, page, "Content-Type: text/html; charset=utf-8\r\n");
            if (path + "/" == root) return Send(output, "302 Found", keep, null, "Location: " + root + "\r\n");
            if (!path.StartsWith(root + "frame?", StringComparison.Ordinal))
                return Send(output, "404 Not Found", false);

            string id = null, since = null, sw = null, sh = null;
            foreach (string arg in path.Substring(root.Length + 6).Split('&'))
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

            byte[] jpeg;
            string current, headers;
            lock (gate)
            {
                if (stopped) return false;
                RegisterViewer(id, width, height);
                if (frame == null || frameId == since) Monitor.Wait(gate, 1000);
                if (stopped) return false;
                jpeg = frame;
                current = frameId;
                headers = inputEnabled ? InputHeader : "";
            }
            if (jpeg == null || current == since) return Send(output, "204 No Content", keep, null, headers);
            return Send(output, "200 OK", keep, jpeg, headers + "Content-Type: image/jpeg\r\nX-Frame-Id: " + current + "\r\n");
        }

        string ParseTouch(string query)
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
            return ReceiveTouch(id, n, new CastTouch { X = px, Y = py, Phase = phase });
        }

        static bool ValidId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
            foreach (char c in value)
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') return false;
            return true;
        }

        static bool Send(Stream output, string status, bool keep, byte[] body = null, string headers = "")
        {
            if (status != "204 No Content")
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
