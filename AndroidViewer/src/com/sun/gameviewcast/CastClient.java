package com.sun.gameviewcast;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Handler;
import android.os.Looper;

import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.util.ArrayDeque;
import java.util.UUID;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/** One frame poll and one independent, ordered touch stream per connection. */
final class CastClient {
    interface Listener {
        void onFrame(Bitmap bitmap, boolean canTouch);
        void onStatus(String message);
    }

    private static final String OCTET = "(0|[1-9][0-9]{0,2})";
    private static final Pattern ENDPOINT = Pattern.compile("http://" + OCTET + "\\." + OCTET
            + "\\." + OCTET + "\\." + OCTET + ":([1-9][0-9]{0,4})/([0-9a-f]{32})/?");
    private static final Pattern FRAME_ID = Pattern.compile("[0-9a-zA-Z_-]{1,128}");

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

    private final Handler main = new Handler(Looper.getMainLooper());
    private final String base;
    private final Listener listener;
    private volatile Session current;
    private volatile String screenQuery = "";

    CastClient(String normalizedUrl, Listener listener) {
        base = normalize(normalizedUrl);
        if (base == null || listener == null) throw new IllegalArgumentException();
        this.listener = listener;
    }

    void setScreen(int width, int height) {
        // Publish both dimensions together so rotation never produces a mixed pair.
        screenQuery = width > 0 && height > 0 ? "&sw=" + width + "&sh=" + height : "";
    }

    synchronized void start() {
        if (current != null) return;
        Session session = new Session();
        current = session;
        session.controls.start();
        session.frames.start();
    }

    synchronized void stop() {
        Session session = current;
        current = null;
        if (session == null) return;
        session.frames.interrupt();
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

    private HttpURLConnection open(String path, int timeout) throws IOException {
        HttpURLConnection c = (HttpURLConnection) new URL(base + path).openConnection(Proxy.NO_PROXY);
        c.setInstanceFollowRedirects(false);
        c.setUseCaches(false);
        c.setConnectTimeout(timeout);
        c.setReadTimeout(timeout);
        c.setRequestProperty("Accept-Encoding", "identity");
        c.setRequestProperty("X-Cast-Client", "android");
        return c;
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

    private final class Session {
        final String id = UUID.randomUUID().toString().replace("-", "");
        final Thread frames = new Thread(this::poll, "Cast frames");
        final Thread controls = new Thread(this::sendInputs, "Cast touch");
        volatile HttpURLConnection polling;
        volatile boolean allowed;
        byte[] jpeg = new byte[0];
        String since = "0";

        // Guarded by CastClient.this. Only the newest decoded frame waits for the UI.
        Bitmap pending;
        boolean scheduled;
        String status = "正在连接 Unity…", hint = "", shown;
        final Runnable deliver = () -> {
            synchronized (CastClient.this) {
                if (current != this) return;
                scheduled = false;
                Bitmap image = pending;
                pending = null;
                if (image != null) listener.onFrame(image, allowed);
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

        void poll() {
            int retry = 350;
            publish(null, "正在连接 Unity…");
            while (current == this) {
                boolean expired = false;
                try {
                    HttpURLConnection c = open("frame?id=" + id + "&since=" + since + screenQuery, 4000);
                    polling = c;
                    try {
                        if (current != this) return;
                        int code = c.getResponseCode();
                        expired = code == 404;
                        if (code != 200 && code != 204) throw new IOException();
                        boolean input = "touch".equals(c.getHeaderField("X-Cast-Input"));
                        if (code == 204) {
                            // A toggle may wake a long poll before a new JPEG exists. Fetch the
                            // current frame again so the UI receives the new permission with it.
                            if (input != allowed) since = "0";
                            if (!input) disable();
                            publish(null, "等待 Unity 画面…");
                        } else {
                            String next = c.getHeaderField("X-Frame-Id");
                            if (next == null || !FRAME_ID.matcher(next).matches()) throw new IOException();
                            Bitmap image = decode(c);
                            if (input) allowed = true;
                            else disable();
                            since = next;
                            publish(image, "");
                        }
                        retry = 350;
                    } finally {
                        polling = null;
                        c.disconnect();
                    }
                } catch (IOException | RuntimeException e) {
                    if (current != this) return;
                    disable();
                    since = "0";
                    publish(null, expired ? "投屏链接失效，请重新扫码" : "连接中断，正在重连…");
                    try { Thread.sleep(expired ? 5000 : retry); }
                    catch (InterruptedException stopped) { return; }
                    retry = Math.min(4000, retry * 2);
                }
            }
        }

        Bitmap decode(HttpURLConnection c) throws IOException {
            int length = c.getContentLength();
            if (length < 4 || length > 12 * 1024 * 1024) throw new IOException();
            if (jpeg.length < length) jpeg = new byte[(length + 65535) & ~65535];
            try (InputStream in = c.getInputStream()) {
                for (int pos = 0; pos < length;) {
                    if (current != this) throw new IOException();
                    int n = in.read(jpeg, pos, length - pos);
                    if (n <= 0) throw new EOFException();
                    pos += n;
                }
            }
            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inJustDecodeBounds = true;
            BitmapFactory.decodeByteArray(jpeg, 0, length, opts);
            if (!"image/jpeg".equals(opts.outMimeType) || opts.outWidth <= 0 || opts.outHeight <= 0
                    || opts.outWidth > 2560 || opts.outHeight > 2560) throw new IOException();
            opts.inJustDecodeBounds = false;
            Bitmap image = BitmapFactory.decodeByteArray(jpeg, 0, length, opts);
            if (image == null) throw new IOException();
            return image;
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
                c = open("input?id=" + id + "&seq=" + (++sequence) + "&phase=" + p.phase
                        + "&x=" + p.x + "&y=" + p.y, 750);
                c.setRequestMethod("POST");
                c.setDoOutput(true);
                c.setFixedLengthStreamingMode(0);
                c.getOutputStream().close();
                return c.getResponseCode();
            } catch (IOException | RuntimeException failure) {
                return -1;
            } finally {
                if (c != null) c.disconnect();
            }
        }
    }
}
