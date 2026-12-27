package com.nanoq.control;

import android.app.Activity;
import android.content.Context;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.SeekBar;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Nano-Q Control — remote control for the NanoQControl desktop utility.
 *
 * The PC runs a small HTTP API on port 8766 (LAN). This app shows a slider for
 * every setting; each move is sent immediately (debounced) to POST /settings,
 * where NanoQControl applies it to the projector overlay in real time.
 */
public class MainActivity extends Activity {

    static final int PORT_DEFAULT = 8766;

    // ---- state ----
    Handler handler = new Handler(Looper.getMainLooper());
    SharedPreferences prefs;
    EditText ipField;
    TextView statusView;
    LinearLayout rows;
    JSONObject state = new JSONObject();
    final Map<String, SliderRow> controls = new LinkedHashMap<>();
    boolean loading = false;

    // ---- model of a slider ----
    static class Def {
        String key, label, group;
        float min, max, step, scale;
        boolean isInt;
        boolean neutral; // not actually neutral but a device toggle
        Def(String key, String label, String group, float min, float max, float step, float scale, boolean isInt) {
            this.key = key; this.label = label; this.group = group;
            this.min = min; this.max = max; this.step = step; this.scale = scale; this.isInt = isInt;
        }
    }

    static class SliderRow {
        SeekBar bar;
        TextView value;
        Def def;
        float current;
    }

    List<Def> defs() {
        List<Def> d = new ArrayList<>();
        // Tone
        d.add(new Def("levelPct", "Уровень белого (яркость)", "Тон", 30, 100, 1, 1, true));
        d.add(new Def("contrast", "Контрастность", "Тон", 0.80f, 1.20f, 0.01f, 100, false));
        d.add(new Def("gamma", "Гамма", "Тон", 0.80f, 1.20f, 0.01f, 100, false));
        d.add(new Def("sharpenAmount", "Резкость", "Тон", 0, 2.5f, 0.05f, 100, false));
        d.add(new Def("sharpenRadius", "Радиус резкости", "Тон", 0.7f, 2.2f, 0.05f, 100, false));
        // Split-tone
        d.add(new Def("shadowLift", "Тени (подъём / прижатие)", "Уровни", -0.30f, 0.30f, 0.01f, 100, false));
        d.add(new Def("midGain", "Средние тона (усиление)", "Уровни", 0.60f, 1.40f, 0.01f, 100, false));
        d.add(new Def("highlightCut", "Света (затемнение / подъём)", "Уровни", -0.30f, 0.30f, 0.01f, 100, false));
        d.add(new Def("shadowPivot", "Граница теней", "Уровни", 0.05f, 0.50f, 0.01f, 100, false));
        d.add(new Def("highlightPivot", "Граница светов", "Уровни", 0.50f, 0.95f, 0.01f, 100, false));
        // Correction
        d.add(new Def("vignette", "Виньетка (подъём углов)", "Коррекция", 0, 1, 0.01f, 100, false));
        d.add(new Def("ca", "Хроматич. аберрация", "Коррекция", -0.02f, 0.02f, 0.0005f, 10000, false));
        d.add(new Def("keystoneX", "Трапеция по X", "Коррекция", -0.50f, 0.50f, 0.01f, 100, false));
        d.add(new Def("keystoneY", "Трапеция по Y", "Коррекция", -0.50f, 0.50f, 0.01f, 100, false));
        d.add(new Def("zoom", "Зум / обрезка краёв", "Коррекция", 0.80f, 1.20f, 0.01f, 100, false));
        d.add(new Def("denoise", "Подавление шума", "Коррекция", 0, 1, 0.01f, 100, false));
        d.add(new Def("colorTemp", "Цветовая температура", "Коррекция", -0.30f, 0.30f, 0.01f, 100, false));
        d.add(new Def("saturation", "Насыщенность", "Коррекция", 0, 2, 0.01f, 100, false));
        d.add(new Def("sharpBoost", "Резкость по краям", "Коррекция", 0, 2, 0.01f, 100, false));
        return d;
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        prefs = getSharedPreferences("nanoq", Context.MODE_PRIVATE);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(dp(12), dp(12), dp(12), dp(12));

        // --- connection bar ---
        LinearLayout conn = new LinearLayout(this);
        conn.setOrientation(LinearLayout.HORIZONTAL);
        conn.setGravity(Gravity.CENTER_VERTICAL);

        ipField = new EditText(this);
        ipField.setHint("IP ПК, напр. 192.168.1.66");
        ipField.setInputType(InputType.TYPE_CLASS_TEXT);
        ipField.setSingleLine(true);
        ipField.setText(prefs.getString("host", ""));
        LinearLayout.LayoutParams ilp = new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
        conn.addView(ipField, ilp);

        Button connect = new Button(this);
        connect.setText("Подключить");
        connect.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { saveHost(); refreshState(); }
        });
        conn.addView(connect);
        root.addView(conn);

        // --- discovery row: auto-find the PC on the LAN (no IP needed) ---
        LinearLayout discRow = new LinearLayout(this);
        discRow.setOrientation(LinearLayout.HORIZONTAL);
        discRow.setGravity(Gravity.CENTER_VERTICAL);
        Button find = new Button(this);
        find.setText("Найти ПК в сети");
        find.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { discoverAndConnect(); }
        });
        discRow.addView(find);
        root.addView(discRow);

        statusView = new TextView(this);
        statusView.setText("Не подключено");
        statusView.setPadding(0, dp(6), 0, dp(6));
        root.addView(statusView);

        // When no IP is saved yet, try automatic discovery on launch.
        if (prefs.getString("host", "").trim().isEmpty()) {
            discoverAndConnect();
        }

        // --- sliders ---
        ScrollView scroll = new ScrollView(this);
        rows = new LinearLayout(this);
        rows.setOrientation(LinearLayout.VERTICAL);
        scroll.addView(rows);

        String lastGroup = null;
        for (Def d : defs()) {
            if (!d.group.equals(lastGroup)) {
                lastGroup = d.group;
                TextView h = new TextView(this);
                h.setText(d.group);
                h.setTextSize(16);
                h.setPadding(0, dp(10), 0, dp(4));
                h.setTextColor(Color.rgb(30, 90, 160));
                rows.addView(h);
            }
            addSliderRow(d);
        }

        // --- buttons ---
        LinearLayout btns = new LinearLayout(this);
        btns.setOrientation(LinearLayout.HORIZONTAL);
        Button reset = new Button(this);
        reset.setText("Сброс (60%)");
        reset.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { doReset(); }
        });
        btns.addView(reset);
        Button refresh = new Button(this);
        refresh.setText("Обновить");
        refresh.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { refreshState(); }
        });
        btns.addView(refresh);
        root.addView(btns);

        root.addView(scroll, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f));
        setContentView(root);

        refreshState();
    }

    void addSliderRow(final Def d) {
        final SliderRow row = new SliderRow();
        row.def = d;

        TextView label = new TextView(this);
        label.setText(d.label);
        label.setTextSize(13);
        rows.addView(label);

        LinearLayout line = new LinearLayout(this);
        line.setOrientation(LinearLayout.HORIZONTAL);
        line.setGravity(Gravity.CENTER_VERTICAL);

        SeekBar bar = new SeekBar(this);
        int max = Math.round((d.max - d.min) / d.step);
        bar.setMax(max);
        row.bar = bar;

        TextView value = new TextView(this);
        value.setWidth(dp(56));
        value.setGravity(Gravity.END);
        row.value = value;

        line.addView(bar, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        line.addView(value);
        rows.addView(line);
        controls.put(d.key, row);

        bar.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override public void onProgressChanged(SeekBar seekBar, int progress, boolean fromUser) {
                float v = d.min + progress * d.step;
                row.current = v;
                row.value.setText(fmt(d, v));
                if (fromUser && !loading) {
                    scheduleSend(d.key, v);
                }
            }
            @Override public void onStartTrackingTouch(SeekBar seekBar) { }
            @Override public void onStopTrackingTouch(SeekBar seekBar) { sendNow(); }
        });
    }

    static String fmt(Def d, float v) {
        if (d.isInt) return String.valueOf(Math.round(v));
        if (d.scale >= 10000) return String.format(java.util.Locale.US, "%.4f", v);
        if (d.scale >= 100) return String.format(java.util.Locale.US, "%.2f", v);
        return String.valueOf(v);
    }

    int progressFor(Def d, float v) {
        if (v < d.min) v = d.min;
        if (v > d.max) v = d.max;
        return Math.round((v - d.min) / d.step);
    }

    // ---- networking ----

    String baseUrl() {
        String h = ipField.getText().toString().trim();
        if (h.startsWith("http://")) h = h.substring(7);
        if (h.endsWith("/")) h = h.substring(0, h.length() - 1);
        if (!h.contains(":")) h = h + ":" + PORT_DEFAULT;
        return "http://" + h;
    }

    void saveHost() {
        prefs.edit().putString("host", ipField.getText().toString().trim()).apply();
    }

    void setStatus(final String s) {
        handler.post(new Runnable() { @Override public void run() { statusView.setText(s); } });
    }

    void refreshState() {
        saveHost();
        final String url = baseUrl() + "/state";
        setStatus("Соединение…");
        new Thread(new Runnable() {
            @Override public void run() {
                try {
                    String body = http("GET", url, null);
                    final JSONObject o = new JSONObject(body);
                    handler.post(new Runnable() { @Override public void run() { applyState(o); statusView.setText("Подключено: " + baseUrl()); } });
                } catch (final Exception e) {
                    setStatus("Ошибка: " + e.getMessage());
                }
            }
        }).start();
    }

    // ---- LAN auto-discovery (UDP broadcast, no IP needed) ----

    static final int DISCOVERY_PORT = 8767;

    /**
     * Broadcasts NANOQ_DISCOVER on the local network and waits for a reply
     * "NANOQ_HERE <port>". Returns the PC's IP address, or null on timeout.
     */
    String discoverPc(int timeoutMs) {
        DatagramSocket sock = null;
        try {
            sock = new DatagramSocket();
            sock.setBroadcast(true);
            sock.setSoTimeout(300);

            byte[] probe = "NANOQ_DISCOVER".getBytes("US-ASCII");
            // Global broadcast + common directed broadcasts.
            String[] targets = new String[] { "255.255.255.255" };
            List<InetAddress> addrs = new ArrayList<>();
            for (String t : targets) addrs.add(InetAddress.getByName(t));

            // Send the probe repeatedly until a reply arrives or timeout.
            long deadline = System.currentTimeMillis() + timeoutMs;
            while (System.currentTimeMillis() < deadline) {
                for (InetAddress a : addrs) {
                    try {
                        DatagramPacket p = new DatagramPacket(probe, probe.length, a, DISCOVERY_PORT);
                        sock.send(p);
                    } catch (Exception ignore) {}
                }
                // Drain replies until timeout.
                byte[] buf = new byte[256];
                DatagramPacket resp = new DatagramPacket(buf, buf.length);
                try {
                    sock.receive(resp);
                    String text = new String(resp.getData(), 0, resp.getLength(), "US-ASCII").trim();
                    if (text.startsWith("NANOQ_HERE")) {
                        return resp.getAddress().getHostAddress();
                    }
                } catch (SocketTimeoutException timeout) {
                    // retry until deadline
                }
            }
        } catch (Exception e) {
            return null;
        } finally {
            if (sock != null) try { sock.close(); } catch (Exception ignore) {}
        }
        return null;
    }

    void discoverAndConnect() {
        setStatus("Поиск ПК в сети…");
        new Thread(new Runnable() {
            @Override public void run() {
                final String ip = discoverPc(3000);
                handler.post(new Runnable() {
                    @Override public void run() {
                        if (ip != null) {
                            ipField.setText(ip);
                            saveHost();
                            statusView.setText("Найден ПК: " + ip + " — подключаюсь…");
                            refreshState();
                        } else {
                            statusView.setText("ПК не найден в сети. Введите IP вручную.");
                        }
                    }
                });
            }
        }).start();
    }

    void applyState(JSONObject o) {
        state = o;
        loading = true;
        for (Map.Entry<String, SliderRow> e : controls.entrySet()) {
            SliderRow row = e.getValue();
            if (o.has(row.def.key)) {
                float v = (float) o.optDouble(row.def.key, row.def.min);
                row.bar.setProgress(progressFor(row.def, v));
                row.current = v;
                row.value.setText(fmt(row.def, v));
            }
        }
        loading = false;
    }

    // debounce sends while dragging
    Runnable pendingSend;
    String pendingKey;
    float pendingValue;
    void scheduleSend(final String key, final float v) {
        if (pendingSend != null) handler.removeCallbacks(pendingSend);
        pendingKey = key;
        pendingValue = v;
        pendingSend = new Runnable() {
            @Override public void run() { pendingSend = null; sendField(key, v); }
        };
        handler.postDelayed(pendingSend, 120);
    }
    void sendNow() {
        // Flush the last slider value immediately: a tap often produces a single
        // onProgressChanged followed at once by onStopTrackingTouch, so simply
        // cancelling the debounce would drop the value on the floor.
        if (pendingSend != null) {
            handler.removeCallbacks(pendingSend);
            pendingSend = null;
            sendField(pendingKey, pendingValue);
        }
    }

    void sendField(final String key, final float v) {
        theThreadField(key, v);
    }
    void theThreadField(final String key, final float v) {
        new Thread(new Runnable() {
            @Override public void run() {
                try {
                    JSONObject body = new JSONObject();
                    JSONObject one = new JSONObject();
                    one.put(key, v);
                    http("POST", baseUrl() + "/settings", one.toString());
                } catch (Exception e) {
                    setStatus("Ошибка отправки: " + e.getMessage());
                }
            }
        }).start();
    }

    void doReset() {
        setStatus("Сброс…");
        new Thread(new Runnable() {
            @Override public void run() {
                try {
                    String body = http("POST", baseUrl() + "/reset", "{}");
                    final JSONObject o = new JSONObject(body);
                    handler.post(new Runnable() { @Override public void run() { applyState(o); statusView.setText("Сброшено: " + baseUrl()); } });
                } catch (final Exception e) {
                    setStatus("Ошибка: " + e.getMessage());
                }
            }
        }).start();
    }

    String http(String method, String urlStr, String body) throws Exception {
        HttpURLConnection c = (HttpURLConnection) new URL(urlStr).openConnection();
        c.setConnectTimeout(4000);
        c.setReadTimeout(4000);
        c.setRequestMethod(method);
        c.setRequestProperty("Content-Type", "application/json");
        if (body != null) {
            c.setDoOutput(true);
            byte[] b = body.getBytes("UTF-8");
            c.setFixedLengthStreamingMode(b.length);
            OutputStream os = c.getOutputStream();
            os.write(b);
            os.close();
        }
        int code = c.getResponseCode();
        InputStream is = code >= 400 ? c.getErrorStream() : c.getInputStream();
        ByteArrayOutputStream bo = new ByteArrayOutputStream();
        if (is != null) {
            byte[] buf = new byte[4096];
            int n;
            while ((n = is.read(buf)) > 0) bo.write(buf, 0, n);
            is.close();
        }
        c.disconnect();
        String s = bo.toString("UTF-8");
        if (code >= 400) throw new Exception("HTTP " + code + " " + s);
        return s;
    }

    int dp(int v) { return Math.round(v * getResources().getDisplayMetrics().density); }
}
