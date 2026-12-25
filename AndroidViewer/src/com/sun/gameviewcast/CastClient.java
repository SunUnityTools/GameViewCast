package com.sun.gameviewcast;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Handler;
import android.os.Looper;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.util.ArrayDeque;
import java.util.UUID;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/** Read, decode and post touches independently, dropping stale frames at both handoffs. */
final class CastClient {
    interface Listener {
        void onFrame(Bitmap bitmap, boolean canTouch);
        void onStatus(String message);
        default void onPaired(String binding) { }
        default void onStreamState(boolean streaming, boolean controlsMode) { }
        default void onPermission(boolean canTouch) { }
    }

    private static final String OCTET = "(0|[1-9][0-9]{0,2})";
    private static final Pattern ENDPOINT = Pattern.compile("(?:http|gvc)://" + OCTET + "\\." + OCTET
            + "\\." + OCTET + "\\." + OCTET + ":([1-9][0-9]{0,4})/([0-9a-f]{32})/?");
    private static final Pattern FRAME_ID = Pattern.compile("[0-9a-zA-Z_-]{1,128}");
    private static final Pattern CHALLENGE = Pattern.compile("[0-9a-f]{32}");

    static String normalize(String raw) {
        if (raw == null || raw.length() > 256) return null;
        String value = raw.trim();
        Matcher m = ENDPOINT.matcher(value);
        if (!m.matches()) return null;
        int a = Integer.parseInt(m.group(1)), b = Integer.parseInt(m.group(2));
        if (b > 255 || Integer.parseInt(m.group(3)) > 255 || Integer.parseInt(m.group(4)) > 255
                || Integer.parseInt(m.group(5)) > 65535) return null;
        if (a != 10 && !(a == 172 && b >= 16 && b <= 31) && !(a == 192 && b == 168)) return null;
        return value.endsWith("/") ? value : value + "/";
    }

    static boolean isBinding(String normalized) {
        return normalized != null && normalized.startsWith("gvc://");
    }

    static String address(String normalized) {
        int start = normalized.indexOf("://") + 3;
        return normalized.substring(start, normalized.indexOf('/', start));
    }

    static String withAddress(String binding, String host) {
        if (!isBinding(binding) || host == null) return null;
        return normalize("gvc://" + host.trim() + binding.substring(binding.indexOf('/', 6)));
    }

    private final Handler main = new Handler(Looper.getMainLooper());
    private final String endpoint, origin;
    private final boolean pairing;
    private final Listener listener;
    private volatile Session current;
    private volatile String screenQuery = "";
    private volatile String mode = "smooth";

    CastClient(String normalizedUrl, Listener listener) {
        endpoint = normalize(normalizedUrl);
        if (endpoint == null || listener == null) throw new IllegalArgumentException();
        origin = "http://" + address(endpoint) + "/";
        pairing = isBinding(endpoint);
        this.listener = listener;
    }

    void setScreen(int width, int height) {
        // Publish both dimensions together so rotation never produces a mixed pair.
        screenQuery = width > 0 && height > 0 ? "&sw=" + width + "&sh=" + height : "";
    }

    void setMode(String value) {
        if ("fast".equals(value) || "smooth".equals(value) || "balanced".equals(value)
                || "hd".equals(value) || "editor".equals(value)) mode = value;
    }

    synchronized void start() {
        if (current != null) return;
        Session session = new Session();
        current = session;
        session.controls.start();
        session.decoder.start();
        session.frames.start();
    }

    synchronized void stop() {
        Session session = current;
        current = null;
        if (session == null) return;
        session.frames.interrupt();
        session.decoder.interrupt();
        synchronized (session.queue) {
            session.queue.clear();
            session.queue.notifyAll();
        }
        main.removeCallbacks(session.deliver);
        main.removeCallbacks(session.clearHint);
        if (session.pending != null) session.pending.recycle();
        session.pending = null;
    }

    void touch(String phase, int x, int y) {
        Session session = current;
        if (session != null) session.enqueue(phase, x, y);
    }

    private HttpURLConnection open(String url, int timeout) throws IOException {
        HttpURLConnection c = (HttpURLConnection) new URL(url).openConnection(Proxy.NO_PROXY);
        c.setInstanceFollowRedirects(false);
        c.setUseCaches(false);
        c.setConnectTimeout(timeout);
        c.setReadTimeout(timeout);
        c.setRequestProperty("Accept-Encoding", "identity");
        c.setRequestProperty("X-Cast-Client", "android");
        c.setRequestProperty("X-Cast-HD", "1");
        return c;
    }

    // A gvc:// binding is a local credential. Only the current session proof goes on the wire.
    private String sessionUrl(String challenge) throws IOException {
        if (challenge == null || !CHALLENGE.matcher(challenge).matches()) throw new IOException();
        try {
            Matcher m = ENDPOINT.matcher(endpoint);
            if (!pairing || !m.matches()) throw new IOException();
            Mac mac = Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(m.group(6).getBytes(StandardCharsets.US_ASCII), "HmacSHA256"));
            byte[] proof = mac.doFinal(("gvc-v1:" + challenge).getBytes(StandardCharsets.US_ASCII));
            final String hex = "0123456789abcdef";
            StringBuilder url = new StringBuilder(origin);
            for (byte b : proof) url.append(hex.charAt((b >> 4) & 15)).append(hex.charAt(b & 15));
            return url.append('/').toString();
        } catch (GeneralSecurityException e) {
            throw new IOException("Unable to authenticate");
        }
    }

    private static final class Point {
        final String phase;
        final int x, y;
        Point(String phase, int x, int y) {
            this.phase = phase;
            this.x = Math.max(0, Math.min(10000, x));
            this.y = Math.max(0, Math.min(10000, y));
        }
    }

    private static final class Packet {
        byte[] data = new byte[0];
        int length;
        HttpURLConnection source;

        void read(DataInputStream in, int size) throws IOException {
            if (size < 4 || size > 12 * 1024 * 1024) throw new IOException("Bad image size");
            if (data.length < size) data = new byte[(size + 65535) & ~65535];
            in.readFully(data, 0, size);
            length = size;
        }

        Bitmap decode() throws IOException {
            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inJustDecodeBounds = true;
            BitmapFactory.decodeByteArray(data, 0, length, opts);
            if (!("image/jpeg".equals(opts.outMimeType) || "image/png".equals(opts.outMimeType))
                    || opts.outWidth <= 0 || opts.outHeight <= 0 || opts.outWidth > 4096
                    || opts.outHeight > 4096 || opts.outWidth * opts.outHeight > 10000000) throw new IOException();
            opts.inJustDecodeBounds = false;
            Bitmap image = BitmapFactory.decodeByteArray(data, 0, length, opts);
            if (image == null) throw new IOException();
            return image;
        }
    }

    private final class Session {
        final String id = UUID.randomUUID().toString().replace("-", "");
        final Thread frames = new Thread(this::poll, "Cast frames");
        final Thread controls = new Thread(this::sendInputs, "Cast touch");
        final Thread decoder = new Thread(this::decodeLatest, "Cast decoder");
        volatile HttpURLConnection polling;
        volatile boolean allowed;
        volatile String base = pairing ? null : endpoint;
        // At most one buffer each for reading, waiting to decode and decoding.
        final Object slot = new Object();
        final ArrayDeque<Packet> free = new ArrayDeque<>(2);
        Packet ready;
        Packet reading = new Packet();
        volatile HttpURLConnection invalid;
        String since = "0";

        // Guarded by CastClient.this. Only the newest decoded frame waits for the UI.
        Bitmap pending;
        boolean scheduled, confirmed, notified;
        boolean haveStreamState, streaming, controlsMode, permissionKnown;
        boolean permissionShown, stateDirty;
        String status = "正在连接 Unity…", hint = "", shown;
        final Runnable deliver = () -> {
            synchronized (CastClient.this) {
                if (current != this) return;
                scheduled = false;
                if (confirmed && !notified) {
                    notified = true;
                    listener.onPaired(endpoint);
                    if (current != this) return;
                }
                if (stateDirty) {
                    stateDirty = false;
                    listener.onStreamState(streaming, controlsMode);
                    if (current != this) return;
                }
                Bitmap image = pending;
                pending = null;
                if (image != null) listener.onFrame(image, allowed);
                if (current == this && haveStreamState && (!permissionKnown || permissionShown != allowed)) {
                    permissionKnown = true;
                    permissionShown = allowed;
                    listener.onPermission(permissionShown);
                }
                String message = status.isEmpty() ? hint : status;
                if (current == this && !message.equals(shown)) {
                    shown = message;
                    listener.onStatus(message);
                }
            }
        };
        final Runnable clearHint = () -> hint("");

        void schedule() {
            if (!scheduled) scheduled = main.post(deliver);
        }

        void state(boolean live, boolean owner, boolean input) {
            if (input) allowed = true;
            else if (allowed) disable();
            synchronized (CastClient.this) {
                if (current != this) return;
                if (!haveStreamState || streaming != live || controlsMode != owner) {
                    haveStreamState = stateDirty = true;
                    streaming = live;
                    controlsMode = owner;
                }
                if (stateDirty || !permissionKnown || permissionShown != input) schedule();
            }
        }

        void publish(Bitmap image, String message) {
            synchronized (CastClient.this) {
                if (current != this) {
                    if (image != null) image.recycle();
                    return;
                }
                if (image != null) {
                    if (pending != null) pending.recycle();
                    pending = image;
                }
                status = message;
                schedule();
            }
        }

        void hint(String text) {
            synchronized (CastClient.this) {
                if (current != this) return;
                hint = text;
                main.removeCallbacks(clearHint);
                if (!text.isEmpty()) main.postDelayed(clearHint, 1700);
                schedule();
            }
        }

        void authenticate() throws IOException {
            HttpURLConnection c = open(origin + "cast/challenge", 2500);
            polling = c;
            try {
                if (current != this || c.getResponseCode() != 200) throw new IOException();
                base = sessionUrl(c.getHeaderField("X-Cast-Challenge"));
            } finally {
                polling = null;
                c.disconnect();
            }
        }

        void poll() {
            int retry = 350;
            publish(null, pairing ? "正在连接 " + address(endpoint) + "…" : "正在连接 Unity…");
            while (current == this) {
                boolean expired = false;
                try {
                    if (base == null) authenticate();
                    if (current != this) return;
                    String screen = screenQuery;
                    String selected = mode;
                    HttpURLConnection c = open(base + "frame?id=" + id + "&since=" + since + screen, 4000);
                    c.setRequestProperty("X-Cast-Stream", "1");
                    c.setRequestProperty("X-Cast-Mode", selected);
                    boolean reusable = false;
                    polling = c;
                    try {
                        if (current != this) return;
                        int code = c.getResponseCode();
                        expired = code == 404;
                        if (code != 200 && code != 204) throw new IOException();
                        if (pairing) {
                            if (!"1".equals(c.getHeaderField("X-Cast-Paired"))) throw new IOException();
                            synchronized (CastClient.this) {
                                if (current != this) return;
                                if (!confirmed) {
                                    confirmed = true;
                                    schedule();
                                }
                            }
                        }
                        if ("1".equals(c.getHeaderField("X-Cast-Stream"))) {
                            if (code != 200 || !"application/x-gameviewcast-stream".equals(c.getContentType()))
                                throw new IOException("Invalid cast stream");
                            since = "0";
                            receiveStream(c, screen, selected);
                            retry = 350;
                            continue;
                        }
                        // Older plugins ignore the stream headers and return a conventional long poll.
                        boolean input = "touch".equals(c.getHeaderField("X-Cast-Input"));
                        if (code == 204) {
                            // Idle UI frames can stay visible indefinitely. A permission change
                            // still needs one full frame to refresh the touch controls.
                            if (input != allowed) since = "0";
                            state(false, false, input && allowed);
                            if (!"1".equals(c.getHeaderField("X-Cast-Unchanged")))
                                publish(null, "等待 Unity 画面…");
                            c.getInputStream().close();
                        } else {
                            String next = c.getHeaderField("X-Frame-Id");
                            if (next == null || !FRAME_ID.matcher(next).matches()) throw new IOException();
                            try (DataInputStream in = new DataInputStream(c.getInputStream())) {
                                reading.read(in, c.getContentLength());
                            }
                            Bitmap image = reading.decode();
                            state(false, false, input);
                            since = next;
                            publish(image, "");
                        }
                        reusable = true;
                        retry = 350;
                    } finally {
                        polling = null;
                        if (!reusable) c.disconnect();
                    }
                } catch (IOException | RuntimeException e) {
                    if (current != this) return;
                    state(false, false, false);
                    since = "0";
                    if (pairing) {
                        base = null;
                        publish(null, expired ? "绑定未生效，正在重试…\n请确认 Unity 已绑定这台手机"
                                : "正在重连 " + address(endpoint) + "\n请确认 Unity 已开始投屏");
                    } else publish(null, expired ? "投屏链接失效，请重新扫码" : "连接中断，正在重连…");
                    try { Thread.sleep(!pairing && expired ? 5000 : retry); }
                    catch (InterruptedException stopped) { return; }
                    retry = Math.min(4000, retry * 2);
                }
            }
        }

        void receiveStream(HttpURLConnection c, String screen, String selected) throws IOException {
            // A mode or rotation change takes effect by reopening just this HTTP stream.
            // Keep the viewer ID, session proof and independent touch sender intact.
            DataInputStream in = new DataInputStream(new BufferedInputStream(c.getInputStream(), 32768));
            while (current == this && screen.equals(screenQuery) && selected.equals(mode)) {
                int flags = in.readInt(), length = in.readInt();
                if (invalid == c || (flags & ~7) != 0) throw new IOException("Bad cast frame");
                boolean waiting = length == 0 && (flags & 2) == 0;
                state(true, (flags & 4) != 0, (flags & 1) != 0 && !waiting);
                if (length == 0) {
                    if (waiting) publish(null, "等待 Unity 画面…");
                    continue;
                }
                reading.read(in, length);
                if (current != this || !screen.equals(screenQuery) || !selected.equals(mode)) return;
                synchronized (slot) {
                    Packet next = ready != null ? ready : free.pollFirst();
                    reading.source = c;
                    ready = reading;
                    reading = next == null ? new Packet() : next;
                    reading.source = null;
                    slot.notify();
                }
            }
        }

        void decodeLatest() {
            while (current == this) {
                Packet packet;
                synchronized (slot) {
                    while (ready == null && current == this) {
                        try { slot.wait(); }
                        catch (InterruptedException stopped) { return; }
                    }
                    if (current != this) return;
                    packet = ready;
                    ready = null;
                }
                try {
                    if (packet.source != polling) continue;
                    Bitmap image = packet.decode();
                    synchronized (CastClient.this) {
                        if (packet.source == polling) publish(image, "");
                        else image.recycle();
                    }
                } catch (IOException | RuntimeException malformed) {
                    // Stop the active reader; the network worker handles retries and pairing.
                    if (packet.source == polling) {
                        invalid = packet.source;
                        packet.source.disconnect();
                    }
                } finally {
                    packet.source = null;
                    synchronized (slot) { free.addLast(packet); }
                }
            }
        }

        final ArrayDeque<Point> queue = new ArrayDeque<>();
        Point finger; // Last position while held. Guarded by queue.
        long sequence;

        void enqueue(String phase, int x, int y) {
            synchronized (queue) {
                if (current != this || !allowed) return;
                Point p = new Point(phase, x, y);
                if ("down".equals(phase)) {
                    // Reserve room for a final move and release before accepting a new gesture.
                    if (finger != null || queue.size() > 29) return;
                    finger = p;
                } else if (finger == null) return;
                else if ("move".equals(phase)) {
                    if (!queue.isEmpty() && "move".equals(queue.peekLast().phase)) queue.removeLast();
                    finger = p;
                } else if ("up".equals(phase) || "cancel".equals(phase)) finger = null;
                else return;
                queue.addLast(p);
                queue.notifyAll();
            }
        }

        void disable() {
            synchronized (queue) {
                allowed = false;
                if (finger != null || !queue.isEmpty()) {
                    Point last = finger != null ? finger : queue.peekLast();
                    queue.clear();
                    queue.addLast(new Point("cancel", last.x, last.y));
                    finger = null;
                    queue.notifyAll();
                }
            }
        }

        Point take(long sentAt) throws InterruptedException {
            synchronized (queue) {
                while (current == this) {
                    if (!queue.isEmpty()) return queue.removeFirst();
                    if (finger == null) queue.wait();
                    else {
                        long wait = 400 - (System.nanoTime() - sentAt) / 1000000L;
                        if (wait <= 0) return new Point("move", finger.x, finger.y);
                        queue.wait(wait);
                    }
                }
                return null;
            }
        }

        void sendInputs() {
            Point active = null;
            long sentAt = 0;
            try {
                while (current == this) {
                    Point p = take(sentAt);
                    if (p == null || current != this) break;
                    if (active == null && !"down".equals(p.phase)) continue;
                    active = p;
                    sentAt = System.nanoTime();
                    int result = post(p);
                    if (result != 204) {
                        if (result != 403 && result != 409) cancel(active);
                        synchronized (queue) {
                            if (result == 403) allowed = false;
                            queue.clear();
                            finger = null;
                        }
                        hint(result == 409 ? "另一台设备正在操作" : result == 403
                                ? "触控已关闭" : "触控中断，请重试");
                        active = null;
                    } else if ("up".equals(p.phase) || "cancel".equals(p.phase)) active = null;
                }
            } catch (InterruptedException stopped) {
                Thread.currentThread().interrupt();
            } finally {
                if (active != null) cancel(active);
                // Disconnect may block. Never do this work on the activity's UI thread.
                HttpURLConnection request = polling;
                if (request != null) request.disconnect();
            }
        }

        void cancel(Point p) { post(new Point("cancel", p.x, p.y)); }

        int post(Point p) {
            HttpURLConnection c = null;
            try {
                String session = base;
                if (session == null) return -1;
                c = open(session + "input?id=" + id + "&seq=" + (++sequence) + "&phase=" + p.phase
                        + "&x=" + p.x + "&y=" + p.y, 750);
                c.setRequestMethod("POST");
                c.setDoOutput(true);
                c.setFixedLengthStreamingMode(0);
                c.getOutputStream().close();
                int result = c.getResponseCode();
                if (result == 204) {
                    c.getInputStream().close();
                    c = null; // Hand a successful keep-alive connection back to the HTTP pool.
                }
                return result;
            } catch (IOException | RuntimeException failure) {
                return -1;
            } finally {
                if (c != null) c.disconnect();
            }
        }
    }
}
