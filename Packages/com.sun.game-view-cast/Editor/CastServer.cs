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
    // A read-only HTTP endpoint. No Unity calls run on the network threads.
    internal sealed class CastServer : IDisposable
    {
        const int MaxClients = 16;
        const int TimeoutMs = 5000;
        readonly TcpListener listener;
        readonly Thread acceptThread;
        readonly string host, root;
        readonly byte[] page;
        readonly object gate = new object();
        readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        readonly List<(string id, long seen)> viewers = new List<(string, long)>();
        readonly Stopwatch timer = Stopwatch.StartNew();
        volatile bool stopped;
        volatile string error;
        long sequence = DateTime.UtcNow.Ticks;
        string frameId;
        byte[] frame;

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
                    long now = timer.ElapsedMilliseconds;
                    for (int i = viewers.Count - 1; i >= 0; --i)
                        if (now - viewers[i].seen >= TimeoutMs) viewers.RemoveAt(i);
                    return viewers.Count;
                }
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
            if (parts.Length != 3 || parts[0] != "GET" || parts[2] != "HTTP/1.1")
                return Send(output, "400 Bad Request", false);

            bool keep = true, validHost = false;
            for (int i = 1; i < lines.Length; ++i)
            {
                int colon = lines[i].IndexOf(':');
                if (colon < 1) return Send(output, "400 Bad Request", false);
                string name = lines[i].Substring(0, colon).Trim().ToLowerInvariant();
                if (name == "transfer-encoding") return Send(output, "400 Bad Request", false);
                string value = lines[i].Substring(colon + 1).Trim();
                if (name == "content-length" && value != "0") return Send(output, "400 Bad Request", false);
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
            if (path == root) return Send(output, "200 OK", keep, page, "Content-Type: text/html; charset=utf-8\r\n");
            if (path + "/" == root) return Send(output, "302 Found", keep, null, "Location: " + root + "\r\n");
            if (!path.StartsWith(root + "frame?", StringComparison.Ordinal))
                return Send(output, "404 Not Found", false);

            string id = null, since = null;
            foreach (string arg in path.Substring(root.Length + 6).Split('&'))
            {
                if (arg.StartsWith("id=", StringComparison.Ordinal)) id = arg.Substring(3);
                if (arg.StartsWith("since=", StringComparison.Ordinal)) since = arg.Substring(6);
            }
            if (!ValidId(id)) return Send(output, "400 Bad Request", false);

            byte[] jpeg;
            string current;
            lock (gate)
            {
                if (stopped) return false;
                for (int i = viewers.Count - 1; i >= 0; --i)
                    if (viewers[i].id == id) viewers.RemoveAt(i);
                if (viewers.Count >= 2 * MaxClients) viewers.RemoveAt(0);
                viewers.Add((id, timer.ElapsedMilliseconds));
                if (frame == null || frameId == since) Monitor.Wait(gate, 1000);
                if (stopped) return false;
                jpeg = frame;
                current = frameId;
            }
            if (jpeg == null || current == since) return Send(output, "204 No Content", keep);
            return Send(output, "200 OK", keep, jpeg, "Content-Type: image/jpeg\r\nX-Frame-Id: " + current + "\r\n");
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
                viewers.Clear();
                Monitor.PulseAll(gate);
            }
            listener.Stop();
            foreach (var client in connections) client.Close();
            acceptThread.Join(150);
        }
    }
}
