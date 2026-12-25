package com.sun.gameviewcast;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.res.Configuration;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.RectF;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Build;
import android.os.Bundle;
import android.os.SystemClock;
import android.text.InputType;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.view.inputmethod.InputMethodManager;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;
import android.widget.Toast;

/** Portrait first. The preview is native, so it never enters a browser's landscape player. */
@SuppressWarnings("deprecation")
public final class MainActivity extends Activity implements CastClient.Listener {
    private static final int MATCH = -1, WRAP = -2, SCAN = 3;
    private static final int MINT = 0xff67e4c1, BG = 0xff101820, SUB = 0xffacbdc8, WHITE = 0xfff7fafc;
    private static final String BINDING = "binding", PROFILE = "profile", AUTO_TOUCH = "autoTouch";
    private static final String[] MODES = {"fast", "smooth", "balanced", "hd", "editor"};
    private static final String[] NAMES = {"极速", "流畅", "均衡", "UI 高清", "跟随电脑"};
    private static final String[] LIMITS = {"960 px  ·  60 fps", "1280 px  ·  30 fps", "1600 px  ·  30 fps",
            "4096 px  ·  10 fps  ·  静止无损", "使用 Unity 面板设置"};
    private CastClient client;
    private FrameLayout player, tools;
    private GameSurface surface;
    private TextView status, size, rotate, fit, touch, quality;
    private boolean resumed, landscape, crop, allowed, operating;
    private boolean autoTouch, wantsTouch, touchHintShown, streamKnown, streaming, controlsMode;
    private int mode = 1, drawn, displayFps = -1;
    private long sampleStart;
    private final Runnable hide = () -> { if (tools != null) tools.setVisibility(View.GONE); };
    private final Runnable measure = new Runnable() {
        @Override public void run() {
            if (player == null || !resumed) return;
            long now = SystemClock.uptimeMillis();
            displayFps = Math.round(drawn * 1000f / Math.max(1L, now - sampleStart));
            drawn = 0;
            sampleStart = now;
            if (tools.getVisibility() == View.VISIBLE) updateSize();
            player.postDelayed(this, 1000);
        }
    };

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        String profile = getPreferences(MODE_PRIVATE).getString(PROFILE, "smooth");
        for (int i = 0; i < MODES.length; i++) if (MODES[i].equals(profile)) mode = i;
        autoTouch = getPreferences(MODE_PRIVATE).getBoolean(AUTO_TOUCH, true);
        if (Build.VERSION.SDK_INT >= 28) {
            WindowManager.LayoutParams p = getWindow().getAttributes();
            p.layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            getWindow().setAttributes(p);
        }
        // Only start automatically on a fresh launch. Returning home must always stay disconnected.
        String saved = binding();
        if (saved != null && state == null) connect(saved);
        else home();
    }

    private void immerse() {
        Window w = getWindow();
        if (Build.VERSION.SDK_INT >= 30) {
            w.setDecorFitsSystemWindows(false);
            WindowInsetsController c = w.getInsetsController();
            if (c != null) {
                c.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                c.hide(WindowInsets.Type.systemBars());
            }
        } else {
            w.getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY |
                View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_FULLSCREEN |
                View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN |
                View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
        }
    }

    @Override public void onWindowFocusChanged(boolean focused) {
        super.onWindowFocusChanged(focused);
        if (focused) immerse();
        if (surface != null) {
            if (!focused) surface.cancel();
            syncTouch();
        }
    }

    @Override protected void onResume() {
        super.onResume();
        resumed = true;
        immerse();
        if (client != null) startPreview();
    }

    @Override protected void onPause() {
        resumed = false;
        if (client != null) {
            player.removeCallbacks(measure);
            onPermission(false);
            client.stop();
            status.setText("正在重新连接…");
            status.setVisibility(View.VISIBLE);
            showTools();
        }
        super.onPause();
    }

    @Override public void onConfigurationChanged(Configuration config) {
        super.onConfigurationChanged(config);
        if (surface != null) surface.cancel();
        immerse();
    }

    @Override public void onBackPressed() {
        if (client == null) { super.onBackPressed(); return; }
        if (operating) { wantsTouch = false; syncTouch(); return; }
        home();
    }

    private int dp(int v) { return Math.round(v * getResources().getDisplayMetrics().density); }

    private GradientDrawable shape(int color, int radius) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(color);
        d.setCornerRadius(dp(radius));
        return d;
    }

    private TextView label(String s, int sp, int color, boolean bold) {
        TextView v = new TextView(this);
        v.setText(s);
        v.setTextSize(sp);
        v.setTextColor(color);
        v.setGravity(Gravity.CENTER);
        v.setTypeface(Typeface.create("sans-serif", bold ? Typeface.BOLD : Typeface.NORMAL));
        return v;
    }

    private TextView button(String s, boolean primary, View.OnClickListener callback) {
        TextView v = label(s, primary ? 17 : 15, primary ? BG : WHITE, primary);
        v.setBackground(shape(primary ? MINT : 0xe924323e, primary ? 15 : 14));
        v.setMinHeight(dp(48));
        v.setPadding(dp(12), dp(6), dp(12), dp(6));
        v.setOnClickListener(callback);
        v.setFocusable(true);
        int[] attrs = {android.R.attr.selectableItemBackground};
        android.content.res.TypedArray ta = obtainStyledAttributes(attrs);
        v.setForeground(ta.getDrawable(0));
        ta.recycle();
        return v;
    }

    private void column(LinearLayout parent, View v, int top, int height) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(MATCH, height == WRAP ? WRAP : dp(height));
        lp.topMargin = dp(top);
        parent.addView(v, lp);
    }

    private String binding() {
        String saved = CastClient.normalize(getPreferences(MODE_PRIVATE).getString(BINDING, null));
        return CastClient.isBinding(saved) ? saved : null;
    }

    @Override public void onPaired(String endpoint) {
        if (!CastClient.isBinding(endpoint) || endpoint.equals(binding())) return;
        getPreferences(MODE_PRIVATE).edit().putString(BINDING, endpoint).apply();
        toast("已绑定 " + CastClient.address(endpoint) + "，下次打开将自动连接");
    }

    private void forget() {
        new AlertDialog.Builder(this).setTitle("忘记这台电脑？")
                .setMessage("手机将删除绑定，不再自动连接。你也可以在 Unity 的 Game View Cast 面板解除授权。")
                .setPositiveButton("忘记", (dialog, which) -> {
                    getPreferences(MODE_PRIVATE).edit().remove(BINDING).apply();
                    home();
                }).setNegativeButton("取消", null).show();
    }

    private void home() {
        if (client != null) {
            surface.cancel();
            client.stop();
            player.removeCallbacks(hide);
            player.removeCallbacks(measure);
            client = null;
            player = tools = null;
            surface = null;
            status = size = rotate = fit = touch = quality = null;
        }
        landscape = crop = operating = allowed = false;
        setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_PORTRAIT);
        getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setBackground(new GradientDrawable(GradientDrawable.Orientation.TL_BR,
            new int[] {0xff183735, BG, 0xff0b1119}));
        LinearLayout body = new LinearLayout(this);
        body.setOrientation(LinearLayout.VERTICAL);
        body.setGravity(Gravity.CENTER);
        int side = Math.max(dp(28), (getResources().getDisplayMetrics().widthPixels - dp(412)) / 2);
        body.setPadding(side, dp(48), side, dp(42));
        ImageView logo = new ImageView(this);
        logo.setImageResource(R.drawable.cast_icon);
        String saved = binding();
        boolean paired = saved != null;
        column(body, logo, 0, paired ? 68 : 84);
        column(body, label("Game View Cast", 29, WHITE, true), 18, WRAP);
        column(body, label("Unity 手机预览", 15, MINT, false), 4, WRAP);
        if (paired) {
            LinearLayout card = new LinearLayout(this);
            card.setOrientation(LinearLayout.VERTICAL);
            card.setPadding(dp(16), dp(18), dp(16), dp(14));
            card.setBackground(shape(0xd11a2933, 20));
            column(card, label("已绑定电脑  ·  启动时自动连接", 13, MINT, false), 0, WRAP);
            column(card, label(CastClient.address(saved), 21, WHITE, true), 7, WRAP);
            column(card, button("重新连接", true, v -> connect(saved)), 18, 52);
            LinearLayout row = new LinearLayout(this);
            row.addView(button("修改地址", false, v -> prompt(saved)), new LinearLayout.LayoutParams(0, dp(48), 1f));
            row.addView(new View(this), new LinearLayout.LayoutParams(dp(10), 0));
            row.addView(button("忘记电脑", false, v -> forget()), new LinearLayout.LayoutParams(0, dp(48), 1f));
            column(card, row, 10, WRAP);
            column(body, card, 26, WRAP);
        } else {
            TextView help = label("手机和电脑接入同一局域网\n在 Unity 的 Tools → Game View Cast\n点击「开始投屏」，再点「绑定手机」\n扫码一次，之后打开即可自动连接", 15, SUB, false);
            help.setLineSpacing(dp(6), 1);
            column(body, help, 34, WRAP);
        }
        column(body, button("扫码连接", !paired, v ->
                startActivityForResult(new Intent(this, ScanActivity.class), SCAN)), paired ? 22 : 32, 54);
        column(body, button("粘贴投屏链接", false, v -> prompt(null)), 12, 52);
        column(body, label("默认竖屏全屏  ·  仅连接可信局域网", 12, SUB, false), 24, WRAP);
        scroll.addView(body, new ScrollView.LayoutParams(MATCH, WRAP));
        setContentView(scroll);
    }

    private void prompt(String saved) {
        boolean editing = saved != null;
        EditText field = new EditText(this);
        field.setTextSize(15);
        field.setSingleLine(true);
        field.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI |
            InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        field.setHint(editing ? "192.168.1.2:8787" : "http://192.168.…");
        if (editing) {
            field.setText(CastClient.address(saved));
            field.selectAll();
        }
        field.setSaveEnabled(false);
        if (Build.VERSION.SDK_INT >= 26) field.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        FrameLayout wrap = new FrameLayout(this);
        wrap.setPadding(dp(22), dp(12), dp(22), 0);
        wrap.addView(field, new FrameLayout.LayoutParams(MATCH, WRAP));
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle(editing ? "修改电脑地址" : "粘贴投屏链接")
            .setMessage(editing ? "输入 Unity 面板显示的局域网 IP 和端口。验证成功后自动保存。"
                    : "在 Unity 面板点击「复制链接」，粘贴完整地址。普通链接仅用于本次投屏。")
            .setView(wrap).setPositiveButton("连接", null).setNegativeButton("取消", null).create();
        dialog.setOnShowListener(d -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> {
            String value = field.getText().toString();
            String url = editing ? CastClient.withAddress(saved, value) : CastClient.normalize(value);
            if (url == null) {
                field.setError(editing ? "请输入局域网 IP 和端口，如 192.168.1.2:8787" : "请输入完整的 Game View Cast 局域网链接");
                return;
            }
            ((InputMethodManager)getSystemService(INPUT_METHOD_SERVICE)).hideSoftInputFromWindow(field.getWindowToken(), 0);
            dialog.dismiss();
            connect(url);
        }));
        dialog.show();
    }

    @Override protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != SCAN || resultCode != RESULT_OK || data == null) return;
        String url = CastClient.normalize(data.getStringExtra("url"));
        if (url == null) toast("未识别到投屏链接，请扫描 Unity 面板上的二维码。");
        else connect(url);
    }

    private void toast(String message) { Toast.makeText(this, message, Toast.LENGTH_SHORT).show(); }

    private void connect(String url) {
        if (client != null) return;
        client = new CastClient(url, this);
        client.setMode(MODES[mode]);
        wantsTouch = autoTouch;
        touchHintShown = streamKnown = streaming = controlsMode = false;
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        player = new FrameLayout(this);
        player.setBackgroundColor(Color.BLACK);
        surface = new GameSurface();
        player.addView(surface, new FrameLayout.LayoutParams(MATCH, MATCH));
        tools = new FrameLayout(this);
        player.addView(tools, new FrameLayout.LayoutParams(MATCH, MATCH));
        tools.setOnApplyWindowInsetsListener((v, insets) -> {
            int left = 0, top = 0, right = 0, bottom = 0;
            if (Build.VERSION.SDK_INT >= 28 && insets.getDisplayCutout() != null) {
                android.view.DisplayCutout cut = insets.getDisplayCutout();
                left = cut.getSafeInsetLeft(); top = cut.getSafeInsetTop();
                right = cut.getSafeInsetRight(); bottom = cut.getSafeInsetBottom();
            }
            v.setPadding(left + dp(14), top + dp(14), right + dp(14), bottom + dp(18));
            return insets;
        });
        LinearLayout top = new LinearLayout(this);
        top.setGravity(Gravity.CENTER_VERTICAL);
        top.addView(button("断开", false, v -> home()), new LinearLayout.LayoutParams(WRAP, dp(48)));
        size = label("", 12, WHITE, false);
        size.setBackground(shape(0xdc111b25, 14));
        size.setVisibility(View.INVISIBLE);
        LinearLayout.LayoutParams meter = new LinearLayout.LayoutParams(0, dp(48), 1f);
        meter.setMargins(dp(8), 0, dp(8), 0);
        top.addView(size, meter);
        quality = button("", false, v -> showQuality());
        quality.setTextSize(14);
        quality.setTextColor(MINT);
        updateQuality();
        top.addView(quality, new LinearLayout.LayoutParams(WRAP, dp(48)));
        tools.addView(top, new FrameLayout.LayoutParams(MATCH, WRAP, Gravity.TOP));
        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER);
        rotate = button("切换横屏", false, v -> {
            surface.cancel();
            landscape = !landscape;
            rotate.setText(landscape ? "切换竖屏" : "切换横屏");
            setRequestedOrientation(landscape ? ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE :
                ActivityInfo.SCREEN_ORIENTATION_PORTRAIT);
            showTools();
        });
        fit = button("铺满", false, v -> {
            surface.cancel();
            crop = !crop;
            fit.setText(crop ? "显示完整" : "铺满");
            surface.layoutFrame();
            showTools();
        });
        touch = button("仅观看", false, v -> {
            if (allowed) { wantsTouch = !operating; syncTouch(); }
            else { toast("请进入 Play 并聚焦 Game 视图，确认 Unity 已允许此手机触控。"); showTools(); }
        });
        for (TextView control : new TextView[] {rotate, fit, touch}) {
            control.setTextSize(14);
            control.setPadding(dp(5), dp(6), dp(5), dp(6));
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, dp(48), 1f);
            lp.setMargins(dp(3), 0, dp(3), 0);
            row.addView(control, lp);
        }
        tools.addView(row, new FrameLayout.LayoutParams(MATCH, WRAP, Gravity.BOTTOM));
        status = label("正在连接 Unity…", 14, WHITE, false);
        status.setPadding(dp(18), dp(10), dp(18), dp(10));
        status.setBackground(shape(0xe1192631, 18));
        player.addView(status, new FrameLayout.LayoutParams(WRAP, WRAP, Gravity.CENTER));
        setContentView(player);
        immerse();
        if (resumed) startPreview();
    }

    private void startPreview() {
        drawn = 0;
        displayFps = -1;
        sampleStart = SystemClock.uptimeMillis();
        player.removeCallbacks(measure);
        player.postDelayed(measure, 1000);
        client.start();
    }

    private void updateSize() {
        Bitmap frame = surface.frame;
        if (frame == null) return;
        size.setText(frame.getWidth() + " × " + frame.getHeight() + "\n" +
                (displayFps < 0 ? "测量中" : displayFps == 0 ? "静止" : displayFps + " fps"));
        size.setVisibility(View.VISIBLE);
    }

    @Override public void onStreamState(boolean streaming, boolean controlsMode) {
        streamKnown = true;
        this.streaming = streaming;
        this.controlsMode = controlsMode;
        updateQuality();
    }

    private void updateQuality() {
        if (quality == null) return;
        String label = streamKnown && !streaming ? "电脑" : streamKnown && !controlsMode ? "跟随" : NAMES[mode];
        quality.setText("画质 · " + label);
    }

    private void showQuality() {
        surface.cancel();
        player.removeCallbacks(hide);
        ScrollView scroll = new ScrollView(this);
        LinearLayout content = new LinearLayout(this);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(18), dp(14), dp(18), dp(4));
        String note = streamKnown && !streaming ? "旧版插件仅支持跟随电脑，升级至 1.3.0 后可切换。"
                : streamKnown && !controlsMode ? "当前跟随主设备。已绑定或首先连接的手机可切换。"
                : "下方为传输长边和帧率上限，手机布局不变。";
        column(content, label(note, 13, SUB, false), 0, WRAP);
        scroll.addView(content, new ScrollView.LayoutParams(MATCH, WRAP));
        AlertDialog dialog = new AlertDialog.Builder(this).setTitle("画质与触控")
                .setView(scroll).setNegativeButton("完成", null).create();
        for (int i = 0; i < MODES.length; i++) {
            final int selected = i;
            boolean active = i == mode;
            TextView option = button(NAMES[i] + (i == 1 ? "  ·  推荐" : "") + "\n" + LIMITS[i], false, v -> {
                mode = selected;
                getPreferences(MODE_PRIVATE).edit().putString(PROFILE, MODES[mode]).apply();
                updateQuality();
                client.setMode(MODES[mode]);
                dialog.dismiss();
            });
            option.setTextSize(14);
            option.setBackground(shape(active ? 0xff21433e : 0xff202d38, 12));
            if (active) {
                option.setTextColor(MINT);
                ((GradientDrawable)option.getBackground()).setStroke(dp(1), MINT);
            }
            option.setEnabled(!streamKnown || (streaming && controlsMode));
            if (!option.isEnabled()) option.setAlpha(.54f);
            column(content, option, 7, WRAP);
        }
        Switch auto = new Switch(this);
        auto.setText("Play 时自动触控");
        auto.setTextSize(15);
        auto.setTextColor(WHITE);
        auto.setChecked(autoTouch);
        auto.setOnCheckedChangeListener((button, checked) -> {
            autoTouch = wantsTouch = checked;
            getPreferences(MODE_PRIVATE).edit().putBoolean(AUTO_TOUCH, checked).apply();
        });
        column(content, auto, 5, 50);
        dialog.setOnDismissListener(d -> {
            if (client == null) return;
            syncTouch();
            if (!operating) showTools();
        });
        dialog.show();
    }

    private void showTools() {
        player.removeCallbacks(hide);
        updateSize();
        tools.setVisibility(View.VISIBLE);
        if (surface.frame != null && status.getVisibility() == View.GONE) player.postDelayed(hide, 3800);
    }

    private void syncTouch() {
        // A Back press changes this connection's intent only. Permission changes,
        // fullscreen rotation and reconnects must never override that decision.
        boolean enable = wantsTouch && allowed && resumed && hasWindowFocus()
                && surface.frame != null && status.getVisibility() == View.GONE;
        if (enable == operating) return;
        surface.cancel();
        operating = enable;
        touch.setText(operating ? "退出触控" : allowed ? "开启触控" : "仅观看");
        if (operating) {
            if (!touchHintShown) {
                toast("已开启触控，按返回键退出触控并调整画质");
                touchHintShown = true;
            }
            hide.run();
        } else showTools();
    }

    @Override public void onPermission(boolean canTouch) {
        if (client == null || allowed == canTouch) return;
        allowed = canTouch;
        if (!allowed) {
            surface.cancel();
            if (!autoTouch) wantsTouch = false;
        }
        touch.setText(allowed ? "开启触控" : "仅观看");
        touch.setTextColor(allowed ? MINT : WHITE);
        syncTouch();
        if (!operating) showTools();
    }

    @Override public void onFrame(Bitmap bitmap, boolean canTouch) {
        Bitmap prev = surface.frame;
        boolean resized = prev == null || prev.getWidth() != bitmap.getWidth() || prev.getHeight() != bitmap.getHeight();
        surface.frame = bitmap;
        surface.newFrame = true;
        if (resized) {
            surface.cancel();
            surface.layoutFrame();
            if (!operating) showTools();
        } else surface.invalidate();
        onPermission(canTouch);
        if (prev == null) syncTouch();
        // Old bitmaps may still be referenced by RenderThread. Let the platform free them.
    }

    @Override public void onStatus(String message) {
        status.setText(message);
        status.setVisibility(message.isEmpty() ? View.GONE : View.VISIBLE);
        syncTouch();
        if (!message.isEmpty()) {
            showTools();
        } else if (!operating && tools.getVisibility() == View.VISIBLE) showTools();
    }

    private final class GameSurface extends View {
        final Paint paint = new Paint(Paint.FILTER_BITMAP_FLAG);
        final FrameGeometry geometry = new FrameGeometry();
        final RectF dest = new RectF();
        Bitmap frame;
        boolean newFrame;
        int pointer = -1, x, y;

        GameSurface() { super(MainActivity.this); setClickable(true); }

        void layoutFrame() {
            if (frame == null) return;
            geometry.set(getWidth(), getHeight(), frame.getWidth(), frame.getHeight(), crop);
            dest.set(geometry.left, geometry.top, geometry.left + geometry.width, geometry.top + geometry.height);
            invalidate();
        }

        @Override protected void onSizeChanged(int w, int h, int oldw, int oldh) {
            cancel();
            layoutFrame();
            if (this == surface && client != null && w > 0 && h > 0) client.setScreen(w, h);
        }
        @Override protected void onDraw(Canvas canvas) {
            if (frame != null) {
                canvas.drawBitmap(frame, null, dest, paint);
                if (newFrame) { drawn++; newFrame = false; }
            }
        }

        void cancel() {
            if (pointer != -1 && client != null) client.touch("cancel", x, y);
            pointer = -1;
        }

        @Override public boolean performClick() {
            super.performClick();
            if (tools.getVisibility() == View.VISIBLE && frame != null) hide.run();
            else showTools();
            return true;
        }

        @Override public boolean onTouchEvent(MotionEvent e) {
            int action = e.getActionMasked();
            if (!operating) {
                if (action == MotionEvent.ACTION_UP) performClick();
                return true;
            }
            if (action == MotionEvent.ACTION_CANCEL) { cancel(); return true; }
            if (action == MotionEvent.ACTION_DOWN) {
                cancel();
                if (!geometry.contains(e.getX(), e.getY())) return true;
                pointer = e.getPointerId(0);
            }
            if (pointer < 0) return true;
            int i = e.findPointerIndex(pointer);
            if (i < 0) { cancel(); return true; }
            if (action == MotionEvent.ACTION_POINTER_DOWN ||
                (action == MotionEvent.ACTION_POINTER_UP && i != e.getActionIndex())) return true;
            x = geometry.x(e.getX(i));
            y = geometry.y(e.getY(i));
            boolean up = action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_POINTER_UP;
            client.touch(up ? "up" : action == MotionEvent.ACTION_DOWN ? "down" : "move", x, y);
            if (up) pointer = -1;
            return true;
        }
    }
}
