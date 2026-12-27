using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// NanoQControl: single control surface for the Rombica Nano-Q Miracast projector.
//
//   * Hosts the shared control block that NanoQEngine.exe (the D3D11 overlay
//     shader) reads: white ceiling, contrast, gamma and optional unsharp mask.
//   * Shows a compact settings window + tray icon.
//   * Remembers the confirmed baseline (white ceiling 60%, no sharpening).
//   * Optionally keeps windows pinned to the projector (NanoQGuard behaviour)
//     and can start at logon.
//
// The projector monitor is identified by its hardware parent
// (SWD\WiFiDirect\16:5D:34:2B:1C:AE#Miracast), never by its DISPLAYn index.
static class Native
{
    public const int GW_HWNDPREV = 3;
    public const int DWMWA_CLOAKED = 14;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(string device, int index, ref DISPLAY_DEVICE result, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int ChangeDisplaySettingsEx(string deviceName, ref DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cw, int ch, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int idx);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int val, int size);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Locate_DevNodeW(out uint dev, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    public static extern int CM_Get_Parent(out uint parent, uint dev, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_IDW(uint dev, StringBuilder id, int len, uint flags);
}

// One field-compatible mirror of the engine's ControlState struct.
struct SharedControl
{
    public uint magic;
    public int version;
    public int shutdown;
    public float toneOut;
    public float contrast;
    public float gamma;
    public float sharpAmount;
    public float sharpRadius;
    public float sharpThreshold;
    public int sharpMode;
    public int pad;
    public int status;
    public int frames;
    // v2: split-tone
    public float shadowLift;
    public float midGain;
    public float highlightCut;
    public float shadowPivot;
    public float highlightPivot;
    // v2: projector-defect corrections
    public float vignette;
    public float ca;
    public float keystoneX;
    public float keystoneY;
    public float denoise;
    public float colorTemp;
    public float saturation;
    public float sharpBoost;
    public float zoom;
}

sealed class Settings
{
    public int levelPct;      // 100 = neutral, 60 = confirmed baseline
    public decimal contrast;  // 1.00 neutral
    public decimal gamma;     // 1.00 neutral
    public int sharpenMode;   // 0 = USM, 1 = CAS
    public decimal sharpenAmount;   // 0.00 = off
    public decimal sharpenRadius;
    public decimal sharpenThreshold;
    public bool pinWindows;   // NanoQGuard behaviour
    public bool startWithWindows;
    // v2: split-tone
    public decimal shadowLift;      // -0.30..0.30
    public decimal midGain;         // 0.60..1.40
    public decimal highlightCut;    // -0.30..0.30
    public decimal shadowPivot;     // 0.05..0.50
    public decimal highlightPivot;  // 0.50..0.95
    // v2: projector-defect corrections
    public decimal vignette;        // 0..1
    public decimal ca;              // -0.02..0.02
    public decimal keystoneX;       // -0.50..0.50
    public decimal keystoneY;       // -0.50..0.50
    public decimal denoise;         // 0..1
    public decimal colorTemp;       // -0.30..0.30
    public decimal saturation;      // 0..2
    public decimal sharpBoost;      // 0..2
    public decimal zoom;            // 0.80..1.20

    public const int DefaultLevel = 60;
    public static readonly string Path =
        System.IO.Path.ChangeExtension(Application.ExecutablePath, ".ini");

    public static Settings Load()
    {
        var s = new Settings();
        s.levelPct = ReadInt("Tone", "LevelPercent", DefaultLevel);
        s.contrast = ReadDec("Tone", "Contrast", 1.00m);
        s.gamma = ReadDec("Tone", "Gamma", 1.00m);
        s.sharpenMode = ReadInt("Sharpen", "Mode", 1);
        s.sharpenAmount = ReadDec("Sharpen", "Amount", 0.00m);
        s.sharpenRadius = ReadDec("Sharpen", "Radius", 1.70m);
        s.sharpenThreshold = ReadDec("Sharpen", "Threshold", 0.0120m);
        s.shadowLift = ReadDec("SplitTone", "ShadowLift", 0.00m);
        s.midGain = ReadDec("SplitTone", "MidGain", 1.00m);
        s.highlightCut = ReadDec("SplitTone", "HighlightCut", 0.00m);
        s.shadowPivot = ReadDec("SplitTone", "ShadowPivot", 0.25m);
        s.highlightPivot = ReadDec("SplitTone", "HighlightPivot", 0.65m);
        s.vignette = ReadDec("Correction", "Vignette", 0.00m);
        s.ca = ReadDec("Correction", "ChromaticAberration", 0.00m);
        s.keystoneX = ReadDec("Correction", "KeystoneX", 0.00m);
        s.keystoneY = ReadDec("Correction", "KeystoneY", 0.00m);
        s.denoise = ReadDec("Correction", "Denoise", 0.00m);
        s.colorTemp = ReadDec("Correction", "ColorTemp", 0.00m);
        s.saturation = ReadDec("Correction", "Saturation", 1.00m);
        s.sharpBoost = ReadDec("Correction", "SharpBoost", 0.00m);
        s.zoom = ReadDec("Correction", "Zoom", 1.00m);
        s.pinWindows = ReadInt("Guard", "PinWindows", 0) != 0;
        s.startWithWindows = ReadInt("Autostart", "Enabled", 1) != 0;
        s.Clamp();
        return s;
    }

    public void Save()
    {
        Clamp();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Write("Tone", "LevelPercent", levelPct.ToString());
        Write("Tone", "Contrast", contrast.ToString("0.000", inv));
        Write("Tone", "Gamma", gamma.ToString("0.000", inv));
        Write("Sharpen", "Mode", sharpenMode.ToString());
        Write("Sharpen", "Amount", sharpenAmount.ToString("0.000", inv));
        Write("Sharpen", "Radius", sharpenRadius.ToString("0.000", inv));
        Write("Sharpen", "Threshold", sharpenThreshold.ToString("0.0000", inv));
        Write("SplitTone", "ShadowLift", shadowLift.ToString("0.000", inv));
        Write("SplitTone", "MidGain", midGain.ToString("0.000", inv));
        Write("SplitTone", "HighlightCut", highlightCut.ToString("0.000", inv));
        Write("SplitTone", "ShadowPivot", shadowPivot.ToString("0.000", inv));
        Write("SplitTone", "HighlightPivot", highlightPivot.ToString("0.000", inv));
        Write("Correction", "Vignette", vignette.ToString("0.000", inv));
        Write("Correction", "ChromaticAberration", ca.ToString("0.0000", inv));
        Write("Correction", "KeystoneX", keystoneX.ToString("0.000", inv));
        Write("Correction", "KeystoneY", keystoneY.ToString("0.000", inv));
        Write("Correction", "Denoise", denoise.ToString("0.000", inv));
        Write("Correction", "ColorTemp", colorTemp.ToString("0.000", inv));
        Write("Correction", "Saturation", saturation.ToString("0.000", inv));
        Write("Correction", "SharpBoost", sharpBoost.ToString("0.000", inv));
        Write("Correction", "Zoom", zoom.ToString("0.000", inv));
        Write("Guard", "PinWindows", pinWindows ? "1" : "0");
        Write("Autostart", "Enabled", startWithWindows ? "1" : "0");
    }

    public void Clamp()
    {
        if (levelPct < 30) levelPct = 30;
        if (levelPct > 100) levelPct = 100;
        if (contrast < 0.80m) contrast = 0.80m;
        if (contrast > 1.20m) contrast = 1.20m;
        if (gamma < 0.80m) gamma = 0.80m;
        if (gamma > 1.20m) gamma = 1.20m;
        if (sharpenAmount < 0m) sharpenAmount = 0m;
        if (sharpenAmount > 2.5m) sharpenAmount = 2.5m;
        if (sharpenRadius < 0.7m) sharpenRadius = 0.7m;
        if (sharpenRadius > 2.2m) sharpenRadius = 2.2m;
        if (sharpenThreshold < 0m) sharpenThreshold = 0m;
        if (sharpenThreshold > 0.05m) sharpenThreshold = 0.05m;
        if (sharpenMode != 0 && sharpenMode != 1) sharpenMode = 1;
        shadowLift = ClampDec(shadowLift, -0.30m, 0.30m);
        midGain = ClampDec(midGain, 0.60m, 1.40m);
        highlightCut = ClampDec(highlightCut, -0.30m, 0.30m);
        shadowPivot = ClampDec(shadowPivot, 0.05m, 0.50m);
        highlightPivot = ClampDec(highlightPivot, 0.50m, 0.95m);
        vignette = ClampDec(vignette, 0m, 1m);
        ca = ClampDec(ca, -0.02m, 0.02m);
        keystoneX = ClampDec(keystoneX, -0.50m, 0.50m);
        keystoneY = ClampDec(keystoneY, -0.50m, 0.50m);
        denoise = ClampDec(denoise, 0m, 1m);
        colorTemp = ClampDec(colorTemp, -0.30m, 0.30m);
        saturation = ClampDec(saturation, 0m, 2m);
        sharpBoost = ClampDec(sharpBoost, 0m, 2m);
        zoom = ClampDec(zoom, 0.80m, 1.20m);
    }

    static decimal ClampDec(decimal v, decimal lo, decimal hi)
    {
        return v < lo ? lo : (v > hi ? hi : v);
    }

    public float ToneOut { get { return levelPct / 100f; } }

    static int ReadInt(string sec, string key, int def)
    {
        string v = ReadStr(sec, key);
        int n;
        return int.TryParse(v, out n) ? n : def;
    }
    static decimal ReadDec(string sec, string key, decimal def)
    {
        string v = ReadStr(sec, key);
        decimal n;
        return decimal.TryParse(v, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out n) ? n : def;
    }
    static string ReadStr(string sec, string key)
    {
        var sb = new StringBuilder(128);
        GetPrivateProfileString(sec, key, "", sb, sb.Capacity, Path);
        return sb.ToString();
    }
    static void Write(string sec, string key, string val)
    {
        WritePrivateProfileString(sec, key, val, Path);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetPrivateProfileString(string sec, string key, string def, StringBuilder sb, int size, string file);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool WritePrivateProfileString(string sec, string key, string val, string file);
}

// Projector identity + topology + window pinning (the NanoQGuard feature set,
// minus the automatic resolution forcing which the user does not want).
static class Projector
{
    const string Target = @"SWD\WiFiDirect\16:5D:34:2B:1C:AE#Miracast";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "NanoQControl";

    public static bool IsNanoQ(string device)
    {
        var mon = new Native.DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE)) };
        if (!Native.EnumDisplayDevices(device, 0, ref mon, 1) || (mon.StateFlags & 1) == 0) return false;
        string[] parts = mon.DeviceID.Split('#');
        if (parts.Length != 4 || !parts[0].Equals(@"\\?\DISPLAY", StringComparison.OrdinalIgnoreCase)) return false;
        string instance = @"DISPLAY\" + parts[1] + @"\" + parts[2];
        uint child, parent;
        var id = new StringBuilder(256);
        if (Native.CM_Locate_DevNodeW(out child, instance, 0) != 0) return false;
        if (Native.CM_Get_Parent(out parent, child, 0) != 0) return false;
        if (Native.CM_Get_Device_IDW(parent, id, id.Capacity, 0) != 0) return false;
        if (!Target.Equals(id.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
        return !Native.EnumDisplayDevices(device, 1, ref mon, 1);
    }

    public static string FindDeviceName()
    {
        foreach (Screen s in Screen.AllScreens)
            if (IsNanoQ(s.DeviceName)) return s.DeviceName;
        return null;
    }

    public static Rectangle FindBounds()
    {
        foreach (Screen s in Screen.AllScreens)
            if (IsNanoQ(s.DeviceName)) return s.Bounds;
        return Rectangle.Empty;
    }

    public static void SetAutostart(bool on)
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            if (k == null) return;
            if (on) k.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
            else if (k.GetValue(RunValue) != null) k.DeleteValue(RunValue, false);
        }
    }
}

// Pinned-window bookkeeping for the projector: restores windows that live on
// the projector when Miracast reconnects or the topology shifts.
sealed class WindowGuard
{
    sealed class Tracked
    {
        public IntPtr Hwnd;
        public string Title;
        public bool WasFull;
        public int RelX, RelY, W, H;
    }

    readonly Dictionary<IntPtr, Tracked> tracked = new Dictionary<IntPtr, Tracked>();
    Rectangle lastRect = Rectangle.Empty;
    string lastSig = "";
    DateTime lastApply = DateTime.MinValue;

    static string Sig()
    {
        var sb = new StringBuilder();
        foreach (Screen s in Screen.AllScreens)
            sb.AppendFormat("{0}:{1}x{2}({3},{4});", s.DeviceName, s.Bounds.Width, s.Bounds.Height, s.Bounds.X, s.Bounds.Y);
        return sb.ToString();
    }

    static bool IsUserWindow(IntPtr h)
    {
        if (!Native.IsWindowVisible(h) && !Native.IsIconic(h)) return false;
        var t = new StringBuilder(256);
        Native.GetWindowText(h, t, 256);
        if (t.Length == 0 || t.ToString() == "Program Manager" || t.ToString().Contains("NanoQControl")) return false;
        int ex = Native.GetWindowLong(h, -20);
        if ((ex & 0x80) != 0) return false;
        return true;
    }

    public void Sample()
    {
        var r = Projector.FindBounds();
        if (r.IsEmpty) return;
        lastRect = r;
        var next = new Dictionary<IntPtr, Tracked>();
        Native.EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            if (!IsUserWindow(h) || Native.IsIconic(h)) return true;
            Native.RECT wr;
            if (!Native.GetWindowRect(h, out wr)) return true;
            if (wr.Left < -10000) return true;
            var center = new Point((wr.Left + wr.Right) / 2, (wr.Top + wr.Bottom) / 2);
            if (r.Contains(center))
            {
                int w = wr.Right - wr.Left, hh = wr.Bottom - wr.Top;
                next[h] = new Tracked {
                    Hwnd = h,
                    Title = GetTitle(h),
                    WasFull = w >= r.Width - 20 && hh >= r.Height - 20,
                    RelX = Math.Max(0, wr.Left - r.Left), RelY = Math.Max(0, wr.Top - r.Top),
                    W = Math.Min(w, r.Width), H = Math.Min(hh, r.Height)
                };
            }
            return true;
        }, IntPtr.Zero);
        tracked.Clear();
        foreach (var kv in next) tracked[kv.Key] = kv.Value;
    }

    public void Restore(bool force)
    {
        if (lastRect.IsEmpty) return;
        foreach (var kv in tracked)
        {
            var tw = kv.Value;
            if (!Native.IsWindowVisible(tw.Hwnd) && !Native.IsIconic(tw.Hwnd)) continue;
            if (Native.IsIconic(tw.Hwnd)) Native.ShowWindow(tw.Hwnd, 9);
            Native.RECT r;
            if (!Native.GetWindowRect(tw.Hwnd, out r)) continue;
            var center = new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            if (!force && lastRect.Contains(center)) continue;
            int x = lastRect.Left + (tw.WasFull ? 0 : Math.Min(tw.RelX, Math.Max(0, lastRect.Width - tw.W)));
            int y = lastRect.Top + (tw.WasFull ? 0 : Math.Min(tw.RelY, Math.Max(0, lastRect.Height - tw.H)));
            int w = tw.WasFull ? lastRect.Width : Math.Min(tw.W, lastRect.Width);
            int hh = tw.WasFull ? lastRect.Height : Math.Min(tw.H, lastRect.Height);
            Native.SetWindowPos(tw.Hwnd, IntPtr.Zero, x, y, w, hh, 0x0040 | 0x0020);
            Log.Info("Restored '{0}' to ({1},{2}) {3}x{4}", tw.Title, x, y, w, hh);
        }
    }

    public void PinForeground()
    {
        var r = Projector.FindBounds();
        if (r.IsEmpty) return;
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        Native.ShowWindow(fg, 9);
        Native.SetWindowPos(fg, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, 0x0040 | 0x0020);
        Sample();
    }

    public void Tick()
    {
        string sig = Sig();
        if (sig != lastSig)
        {
            lastSig = sig;
            if (DateTime.Now - lastApply > TimeSpan.FromSeconds(2)) lastApply = DateTime.Now;
            Restore(true);
            Sample();
            return;
        }
        var r = Projector.FindBounds();
        if (!r.IsEmpty) lastRect = r;
    }

    static string GetTitle(IntPtr h)
    {
        var sb = new StringBuilder(256);
        Native.GetWindowText(h, sb, 256);
        return sb.ToString();
    }
}

static class Log
{
    static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"WirelessView\NanoQControl.log");
    public static void Info(string fmt, params object[] a)
    {
        try { File.AppendAllText(Path, DateTime.Now.ToString("HH:mm:ss.fff ") + string.Format(fmt, a) + "\r\n"); }
        catch { }
    }
}

// Owns the shared memory the engine reads; maps it and writes the settings.
sealed class ControlBlock : IDisposable
{
    public const uint Magic = 0x4E514331u;      // "NQC1"
    const string Name = "Local\\NanoQControl_SharedV1";
    IntPtr hFile, hView;

    public ControlBlock()
    {
        hFile = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, 0x04, 0, (uint)Marshal.SizeOf(typeof(SharedControl)), Name);
        hView = MapViewOfFile(hFile, 0xF001F, 0, 0, (UIntPtr)Marshal.SizeOf(typeof(SharedControl)));
        if (hView == IntPtr.Zero) return;
        var c = new SharedControl { magic = Magic, version = 1 };
        Marshal.StructureToPtr(c, hView, false);
    }

    public void Write(Settings s)
    {
        if (hView == IntPtr.Zero) return;
        var c = new SharedControl {
            magic = Magic,
            version = 2,
            shutdown = 0,
            toneOut = s.ToneOut,
            contrast = (float)s.contrast,
            gamma = (float)s.gamma,
            sharpAmount = (float)s.sharpenAmount,
            sharpRadius = (float)s.sharpenRadius,
            sharpThreshold = (float)s.sharpenThreshold,
            sharpMode = s.sharpenMode,
            shadowLift = (float)s.shadowLift,
            midGain = (float)s.midGain,
            highlightCut = (float)s.highlightCut,
            shadowPivot = (float)s.shadowPivot,
            highlightPivot = (float)s.highlightPivot,
            vignette = (float)s.vignette,
            ca = (float)s.ca,
            keystoneX = (float)s.keystoneX,
            keystoneY = (float)s.keystoneY,
            denoise = (float)s.denoise,
            colorTemp = (float)s.colorTemp,
            saturation = (float)s.saturation,
            sharpBoost = (float)s.sharpBoost,
            zoom = (float)s.zoom
        };
        Marshal.StructureToPtr(c, hView, false);
    }

    public SharedControl ReadStatus()
    {
        if (hView == IntPtr.Zero) return new SharedControl();
        return (SharedControl)Marshal.PtrToStructure(hView, typeof(SharedControl));
    }

    public void RequestShutdown()
    {
        if (hView == IntPtr.Zero) return;
        var c = (SharedControl)Marshal.PtrToStructure(hView, typeof(SharedControl));
        c.shutdown = 1;
        Marshal.StructureToPtr(c, hView, false);
    }

    public void Dispose()
    {
        if (hView != IntPtr.Zero) { UnmapViewOfFile(hView); hView = IntPtr.Zero; }
        if (hFile != IntPtr.Zero) { CloseHandle(hFile); hFile = IntPtr.Zero; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr attrs, uint protect, uint maxHi, uint maxLo, string name);
    [DllImport("kernel32.dll")] static extern IntPtr MapViewOfFile(IntPtr h, uint access, uint offHi, uint offLo, UIntPtr bytes);
    [DllImport("kernel32.dll")] static extern bool UnmapViewOfFile(IntPtr p);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}

sealed class SettingsForm : Form
{
    readonly Settings s;
    readonly Action<Settings> apply;
    readonly Action closeApp;

    readonly List<Slider> sliders = new List<Slider>();
    ComboBox sharpMode;
    Label statusLabel;
    CheckBox pin, autostart;
    System.Windows.Forms.Timer statusTimer;
    bool loading = true;

    sealed class Slider
    {
        public TrackBar Bar;
        public Label Val;
        public Func<float> Get;
        public Action<float> Set;
        public Func<float, string> Fmt;
    }

    public SettingsForm(Settings settings, Action<Settings> onApply, Action onClose)
    {
        s = settings;
        apply = onApply;
        closeApp = onClose;

        Text = "Nano-Q Control";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(460, 640);
        BackColor = Color.FromArgb(250, 250, 250);

        var tabs = new TabControl { Left = 10, Top = 10, Width = 440, Height = 540 };
        tabs.TabPages.Add(BuildTuneTab());
        tabs.TabPages.Add(BuildLevelsTab());
        tabs.TabPages.Add(BuildCorrectionTab());
        tabs.TabPages.Add(BuildOptionsTab());
        Controls.Add(tabs);

        var reset = new Button { Text = "Сброс (60%)", Left = 10, Top = 560, Width = 130, Height = 30 };
        reset.Click += delegate { ResetToDefault(); };
        Controls.Add(reset);

        var hide = new Button { Text = "Скрыть в трей", Left = 150, Top = 560, Width = 130, Height = 30 };
        hide.Click += delegate { Hide(); };
        Controls.Add(hide);

        var quit = new Button { Text = "Выход", Left = 290, Top = 560, Width = 160, Height = 30 };
        quit.Click += delegate { closeApp(); };
        Controls.Add(quit);

        statusLabel = new Label { Left = 12, Top = 598, Width = 430, Height = 20, ForeColor = Color.DimGray };
        Controls.Add(statusLabel);

        loading = false;
        statusTimer = new System.Windows.Forms.Timer { Interval = 700 };
        statusTimer.Tick += delegate { RefreshStatus(); };
        statusTimer.Start();
    }

    // ---- helpers ----

    void AddSlider(Control parent, ref int y, string title, int min, int max, int value,
                   Func<int, string> fmt, float scale)
    {
        var lbl = new Label { Text = title, Left = 14, Top = y, Width = 400, AutoEllipsis = false };
        parent.Controls.Add(lbl);
        y += 22;
        var tb = new TrackBar {
            Left = 10, Top = y, Width = 350, Height = 32,
            Minimum = min, Maximum = max, SmallChange = 1, LargeChange = (max - min) / 10
        };
        if (max - min > 20) tb.TickFrequency = (max - min) / 10;
        else tb.TickFrequency = 1;
        tb.Value = Math.Max(min, Math.Min(max, value));
        var vl = new Label { Left = 365, Top = y + 5, Width = 60, Height = 20, Text = fmt(tb.Value) };
        parent.Controls.Add(tb);
        parent.Controls.Add(vl);
        parent.Tag = null;
        sliders.Add(new Slider {
            Bar = tb, Val = vl,
            Get = delegate { return tb.Value / scale; },
            Set = delegate(float v) {
                int iv = (int)Math.Round(v * scale);
                tb.Value = Math.Max(min, Math.Min(max, iv));
                vl.Text = fmt(tb.Value);
            },
            Fmt = delegate(float v) { return fmt((int)Math.Round(v * scale)); }
        });
        tb.Scroll += delegate { vl.Text = fmt(tb.Value); Push(); };
        y += 48;
    }

    void AddCheck(Control parent, ref int y, string text, bool value, Action<bool> set)
    {
        var cb = new CheckBox { Text = text, Left = 14, Top = y, Width = 410, Checked = value };
        cb.CheckedChanged += delegate { set(cb.Checked); Push(); };
        parent.Controls.Add(cb);
        y += 30;
    }

    static string TwoDec(int v) { return (v / 100.0).ToString("0.00"); }
    static string ThreeDec(int v) { return (v / 10000.0).ToString("0.000"); }

    TabPage BuildTuneTab()
    {
        var page = new TabPage("Тон / резкость");
        int y = 10;
        AddSlider(page, ref y, "Уровень белого (яркость)", 30, 100, s.levelPct,
            v => v + "%" + (v == 100 ? " — без коррекции" : ""), 1);
        AddSlider(page, ref y, "Контрастность", 80, 120, (int)(s.contrast * 100), TwoDec, 100);
        AddSlider(page, ref y, "Гамма", 80, 120, (int)(s.gamma * 100), TwoDec, 100);
        AddSlider(page, ref y, "Резкость (Unsharp Mask / CAS)", 0, 250, (int)(s.sharpenAmount * 100), TwoDec, 100);

        page.Controls.Add(new Label { Text = "Алгоритм резкости", Left = 14, Top = y, Width = 400 });
        y += 20;
        sharpMode = new ComboBox { Left = 14, Top = y, Width = 400, DropDownStyle = ComboBoxStyle.DropDownList };
        sharpMode.Items.Add("Unsharp Mask (мягкий, чистый)");
        sharpMode.Items.Add("CAS (адаптивный)");
        sharpMode.SelectedIndex = s.sharpenMode;
        sharpMode.SelectedIndexChanged += delegate { Push(); };
        page.Controls.Add(sharpMode);
        return page;
    }

    TabPage BuildLevelsTab()
    {
        var page = new TabPage("Уровни: тени / света");
        int y = 10;
        AddSlider(page, ref y, "Тени (подъём / прижатие)", -30, 30, (int)(s.shadowLift * 100), TwoDec, 100);
        AddSlider(page, ref y, "Средние тона (усиление)", 60, 140, (int)(s.midGain * 100), TwoDec, 100);
        AddSlider(page, ref y, "Света (затемнение / подъём)", -30, 30, (int)(s.highlightCut * 100), TwoDec, 100);
        AddSlider(page, ref y, "Граница теней", 5, 50, (int)(s.shadowPivot * 100), TwoDec, 100);
        AddSlider(page, ref y, "Граница светов", 50, 95, (int)(s.highlightPivot * 100), TwoDec, 100);
        page.Controls.Add(new Label {
            Text = "Тени поднимают глубокие тона (проектор их проваливает),\n"
                 + "средние — усиление середины, света — сжатие верха (пересвет).",
            Left = 14, Top = y + 4, Width = 400, Height = 40, ForeColor = Color.DimGray
        });
        return page;
    }

    TabPage BuildCorrectionTab()
    {
        var page = new TabPage("Коррекция дефектов");
        int y = 10;
        AddSlider(page, ref y, "Виньетка (подъём углов)", 0, 100, (int)(s.vignette * 100), TwoDec, 100);
        AddSlider(page, ref y, "Хроматич. аберрация (сдвиг каналов)", -200, 200, (int)(s.ca * 10000), ThreeDec, 10000);
        AddSlider(page, ref y, "Трапеция по X (keystone)", -50, 50, (int)(s.keystoneX * 100), TwoDec, 100);
        AddSlider(page, ref y, "Трапеция по Y", -50, 50, (int)(s.keystoneY * 100), TwoDec, 100);
        AddSlider(page, ref y, "Зум / обрезка краёв (1.00 = вкл)", 80, 120, (int)(s.zoom * 100), TwoDec, 100);
        AddSlider(page, ref y, "Подавление шума / звона", 0, 100, (int)(s.denoise * 100), TwoDec, 100);
        AddSlider(page, ref y, "Цветовая температура (тепло+/холод-)", -30, 30, (int)(s.colorTemp * 100), TwoDec, 100);
        AddSlider(page, ref y, "Насыщенность", 0, 200, (int)(s.saturation * 100), TwoDec, 100);
        AddSlider(page, ref y, "Резкость по краям (для мягких углов)", 0, 200, (int)(s.sharpBoost * 100), TwoDec, 100);
        return page;
    }

    TabPage BuildOptionsTab()
    {
        var page = new TabPage("Прочее");
        int y = 14;
        pin = new CheckBox {
            Text = "Удерживать окна на проекторе (восстанавливать после переподключения)",
            Left = 14, Top = y, Width = 400, Height = 40
        };
        pin.Checked = s.pinWindows;
        pin.CheckedChanged += delegate { s.pinWindows = pin.Checked; Push(); };
        page.Controls.Add(pin);
        y += 48;

        autostart = new CheckBox {
            Text = "Запускать при входе в Windows",
            Left = 14, Top = y, Width = 400
        };
        autostart.Checked = s.startWithWindows;
        autostart.CheckedChanged += delegate
        {
            s.startWithWindows = autostart.Checked;
            Projector.SetAutostart(s.startWithWindows);
            Push();
        };
        page.Controls.Add(autostart);
        y += 40;

        page.Controls.Add(new Label {
            Text = "Проектор: Rombica Nano-Q (Miracast).\n"
                 + "Все коррекции работают только на проекторе,\n"
                 + "основной монитор не затрагивается.",
            Left = 14, Top = y, Width = 400, Height = 60, ForeColor = Color.DimGray
        });
        return page;
    }

    void ResetToDefault()
    {
        loading = true;
        s.levelPct = Settings.DefaultLevel;
        s.contrast = 1.00m;
        s.gamma = 1.00m;
        s.sharpenAmount = 0m;
        s.sharpenMode = 1;
        s.shadowLift = 0m;
        s.midGain = 1.00m;
        s.highlightCut = 0m;
        s.shadowPivot = 0.25m;
        s.highlightPivot = 0.65m;
        s.vignette = 0m;
        s.ca = 0m;
        s.keystoneX = 0m;
        s.keystoneY = 0m;
        s.zoom = 1.00m;
        s.denoise = 0m;
        s.colorTemp = 0m;
        s.saturation = 1.00m;
        s.sharpBoost = 0m;
        RefreshAllSliders();
        sharpMode.SelectedIndex = 1;
        loading = false;
        Push();
    }

    void RefreshAllSliders()
    {
        loading = true;
        for (int i = 0; i < sliders.Count; ++i)
            sliders[i].Set(SettingsValueFor(i));
        loading = false;
    }

    float SettingsValueFor(int idx)
    {
        // Order of sliders in the form:
        // 0 levelPct, 1 contrast, 2 gamma, 3 sharpenAmount,
        // 4 shadowLift, 5 midGain, 6 highlightCut, 7 shadowPivot, 8 highlightPivot,
        // 9 vignette, 10 ca, 11 keystoneX, 12 keystoneY, 13 zoom, 14 denoise,
        // 15 colorTemp, 16 saturation, 17 sharpBoost
        switch (idx)
        {
            case 0: return s.levelPct;
            case 1: return (float)s.contrast;
            case 2: return (float)s.gamma;
            case 3: return (float)s.sharpenAmount;
            case 4: return (float)s.shadowLift;
            case 5: return (float)s.midGain;
            case 6: return (float)s.highlightCut;
            case 7: return (float)s.shadowPivot;
            case 8: return (float)s.highlightPivot;
            case 9: return (float)s.vignette;
            case 10: return (float)s.ca;
            case 11: return (float)s.keystoneX;
            case 12: return (float)s.keystoneY;
            case 13: return (float)s.zoom;
            case 14: return (float)s.denoise;
            case 15: return (float)s.colorTemp;
            case 16: return (float)s.saturation;
            case 17: return (float)s.sharpBoost;
            default: return 0f;
        }
    }

    void Push()
    {
        if (loading) return;
        // Read every slider back into the Settings object.
        int i = 0;
        foreach (var sl in sliders)
        {
            float v = sl.Get();
            switch (i)
            {
                case 0: s.levelPct = (int)Math.Round(v); break;
                case 1: s.contrast = (decimal)v; break;
                case 2: s.gamma = (decimal)v; break;
                case 3: s.sharpenAmount = (decimal)v; break;
                case 4: s.shadowLift = (decimal)v; break;
                case 5: s.midGain = (decimal)v; break;
                case 6: s.highlightCut = (decimal)v; break;
                case 7: s.shadowPivot = (decimal)v; break;
                case 8: s.highlightPivot = (decimal)v; break;
                case 9: s.vignette = (decimal)v; break;
                case 10: s.ca = (decimal)v; break;
                case 11: s.keystoneX = (decimal)v; break;
                case 12: s.keystoneY = (decimal)v; break;
                case 13: s.zoom = (decimal)v; break;
                case 14: s.denoise = (decimal)v; break;
                case 15: s.colorTemp = (decimal)v; break;
                case 16: s.saturation = (decimal)v; break;
                case 17: s.sharpBoost = (decimal)v; break;
            }
            i++;
        }
        s.sharpenMode = sharpMode.SelectedIndex;
        if (pin != null) s.pinWindows = pin.Checked;
        if (autostart != null) s.startWithWindows = autostart.Checked;
        s.Clamp();
        apply(s);
    }

    public void SyncFromSettings()
    {
        loading = true;
        for (int i = 0; i < sliders.Count; ++i)
            sliders[i].Set(SettingsValueFor(i));
        if (sharpMode != null) sharpMode.SelectedIndex = s.sharpenMode;
        loading = false;
    }

    void RefreshStatus()
    {
        if (!Visible) return;
        string t = "Ожидание проектора";
        var st = Program.Block.ReadStatus();
        if (Program.EngineRunning)
        {
            switch (st.status)
            {
                case 1: t = "Активно на Nano-Q"; break;
                case 2: t = "Ожидание проектора"; break;
                case 3: t = "Ошибка оверлея"; break;
                default: t = st.magic == ControlBlock.Magic ? "Коррекция выключена" : "Ожидание движка"; break;
            }
        }
        statusLabel.Text = t;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        statusTimer.Stop();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && statusTimer != null) statusTimer.Dispose();
        base.Dispose(disposing);
    }
}

// Embedded LAN HTTP control API so the Android companion app can change
// settings and have them applied immediately.
//   GET  /state          -> current settings as JSON
//   POST /settings       -> JSON with one or more fields (partial update)
//   POST /reset          -> restore defaults
// Uses a raw TcpListener (not HttpListener) so it binds 0.0.0.0:8766 without
// needing an elevated URL-ACL reservation. Plain HTTP, no auth - LAN only.
sealed class ControlServer
{
    public const int Port = 8766;
    public const int DiscoveryPort = 8767;
    static readonly object Gate = new object();
    System.Net.Sockets.TcpListener tcp;
    System.Net.Sockets.UdpClient udp;
    System.Threading.Thread thread;
    System.Threading.Thread udpThread;
    volatile bool running;
    public static string LastError;

    public void Start()
    {
        try
        {
            tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, Port);
            tcp.Start();
            running = true;
            thread = new System.Threading.Thread(Loop) { IsBackground = true, Name = "NanoQHttp" };
            thread.Start();
        }
        catch (Exception ex) { LastError = ex.Message; }
        try
        {
            // UDP auto-discovery responder: the Android app broadcasts NANOQ_DISCOVER
            // to 255.255.255.255:8767; we answer with NANOQ_HERE <port>.
            udp = new System.Net.Sockets.UdpClient(DiscoveryPort);
            udp.EnableBroadcast = true;
            udpThread = new System.Threading.Thread(UdpLoop) { IsBackground = true, Name = "NanoQDiscover" };
            udpThread.Start();
        }
        catch (Exception ex) { if (LastError == null) LastError = ex.Message; }
    }

    public void Stop()
    {
        running = false;
        try { if (tcp != null) tcp.Stop(); } catch { }
        try { if (udp != null) udp.Close(); } catch { }
    }

    void UdpLoop()
    {
        while (running)
        {
            try
            {
                System.Net.IPEndPoint remote = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                byte[] data = udp.Receive(ref remote);
                string text = System.Text.Encoding.ASCII.GetString(data).Trim();
                if (text == "NANOQ_DISCOVER")
                {
                    byte[] reply = System.Text.Encoding.ASCII.GetBytes("NANOQ_HERE " + Port);
                    udp.Send(reply, reply.Length, remote);
                }
            }
            catch { if (!running) break; }
        }
    }

    void Loop()
    {
        while (running)
        {
            System.Net.Sockets.TcpClient client;
            try { client = tcp.AcceptTcpClient(); }
            catch { if (!running) break; continue; }
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { HandleClient(client); });
        }
    }

    static void HandleClient(System.Net.Sockets.TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            using (client)
            using (var ns = client.GetStream())
            {
                var buf = new byte[8192];
                var sb = new StringBuilder();
                int headerEnd = -1;
                while (headerEnd < 0)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n <= 0) return;
                    sb.Append(System.Text.Encoding.ASCII.GetString(buf, 0, n));
                    headerEnd = sb.ToString().IndexOf("\r\n\r\n");
                    if (sb.Length > 65536) return;
                }
                string head = sb.ToString();
                int sep = head.IndexOf("\r\n\r\n");
                string[] lines = head.Substring(0, sep).Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] req = lines[0].Split(' ');
                if (req.Length < 2) return;
                string method = req[0].ToUpperInvariant();
                string path = req[1].Split('?')[0].ToLowerInvariant();
                Log.Info("HTTP {0} {1} from {2}", method, path, ((System.Net.IPEndPoint)client.Client.RemoteEndPoint).Address);

                int contentLength = 0;
                for (int i = 1; i < lines.Length; ++i)
                {
                    if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(lines[i].Substring(15).Trim(), out contentLength);
                }
                string body = head.Substring(sep + 4);
                var bodyBytes = new System.Collections.Generic.List<byte>(System.Text.Encoding.UTF8.GetBytes(body));
                while (bodyBytes.Count < contentLength)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    for (int k = 0; k < n; ++k) bodyBytes.Add(buf[k]);
                }
                if (bodyBytes.Count > contentLength && contentLength > 0)
                    bodyBytes.RemoveRange(contentLength, bodyBytes.Count - contentLength);
                string bodyStr = System.Text.Encoding.UTF8.GetString(bodyBytes.ToArray());

                int code; string resp;
                if (method == "OPTIONS") { code = 204; resp = ""; }
                else if (method == "GET" && path == "/state") { code = 200; resp = Json.State(Program.Settings); }
                else if (method == "POST" && path == "/settings")
                {
                    string err = Json.Apply(Program.Settings, bodyStr);
                    if (err != null) { code = 400; resp = "{\"error\":\"" + Json.Escape(err) + "\"}"; }
                    else
                    {
                        lock (Gate)
                        {
                            Program.Settings.Clamp();
                            Program.Apply(Program.Settings);
                        }
                        Program.SyncFormFromSettings();
                        code = 200; resp = Json.State(Program.Settings);
                    }
                }
                else if (method == "POST" && path == "/reset")
                {
                    lock (Gate) Program.ApplyReset();
                    code = 200; resp = Json.State(Program.Settings);
                }
                else { code = 404; resp = "{\"error\":\"not found\"}"; }

                byte[] rb = System.Text.Encoding.UTF8.GetBytes(resp);
                string status = code == 200 ? "200 OK" : code == 204 ? "204 No Content" : code == 400 ? "400 Bad Request" : "404 Not Found";
                var hdr = new StringBuilder();
                hdr.Append("HTTP/1.1 " + status + "\r\n");
                hdr.Append("Content-Type: application/json; charset=utf-8\r\n");
                hdr.Append("Content-Length: " + rb.Length + "\r\n");
                hdr.Append("Access-Control-Allow-Origin: *\r\n");
                hdr.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
                hdr.Append("Access-Control-Allow-Headers: Content-Type\r\n");
                hdr.Append("Connection: close\r\n\r\n");
                byte[] hb = System.Text.Encoding.ASCII.GetBytes(hdr.ToString());
                ns.Write(hb, 0, hb.Length);
                if (rb.Length > 0) ns.Write(rb, 0, rb.Length);
                ns.Flush();
            }
        }
        catch { }
    }
}

// Tiny hand-written JSON (no external dependency in a single-file build).
static class Json
{
    public static string F(float v)
    {
        return v.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);
    }
    public static string Escape(string s)
    {
        if (s == null) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }

    public static string State(Settings s)
    {
        var b = new StringBuilder();
        b.Append("{\"ok\":true,");
        b.Append("\"levelPct\":" + s.levelPct + ",");
        b.Append("\"contrast\":" + F((float)s.contrast) + ",");
        b.Append("\"gamma\":" + F((float)s.gamma) + ",");
        b.Append("\"sharpenMode\":" + s.sharpenMode + ",");
        b.Append("\"sharpenAmount\":" + F((float)s.sharpenAmount) + ",");
        b.Append("\"sharpenRadius\":" + F((float)s.sharpenRadius) + ",");
        b.Append("\"sharpenThreshold\":" + F((float)s.sharpenThreshold) + ",");
        b.Append("\"shadowLift\":" + F((float)s.shadowLift) + ",");
        b.Append("\"midGain\":" + F((float)s.midGain) + ",");
        b.Append("\"highlightCut\":" + F((float)s.highlightCut) + ",");
        b.Append("\"shadowPivot\":" + F((float)s.shadowPivot) + ",");
        b.Append("\"highlightPivot\":" + F((float)s.highlightPivot) + ",");
        b.Append("\"vignette\":" + F((float)s.vignette) + ",");
        b.Append("\"ca\":" + F((float)s.ca) + ",");
        b.Append("\"keystoneX\":" + F((float)s.keystoneX) + ",");
        b.Append("\"keystoneY\":" + F((float)s.keystoneY) + ",");
        b.Append("\"denoise\":" + F((float)s.denoise) + ",");
        b.Append("\"colorTemp\":" + F((float)s.colorTemp) + ",");
        b.Append("\"saturation\":" + F((float)s.saturation) + ",");
        b.Append("\"sharpBoost\":" + F((float)s.sharpBoost) + ",");
        b.Append("\"zoom\":" + F((float)s.zoom) + ",");
        b.Append("\"pinWindows\":" + (s.pinWindows ? "true" : "false") + ",");
        b.Append("\"startWithWindows\":" + (s.startWithWindows ? "true" : "false") + "");
        b.Append("}");
        return b.ToString();
    }

    public static string Apply(Settings s, string json)
    {
        if (string.IsNullOrEmpty(json)) return "empty body";
        int i = 0;
        json = json.Trim();
        if (json.Length < 2 || json[0] != '{' || json[json.Length - 1] != '}') return "expected object";
        i = 1;
        int end = json.Length - 1;
        while (i < end)
        {
            while (i < end && (json[i] == ' ' || json[i] == ',' || json[i] == '\n' || json[i] == '\r' || json[i] == '\t')) i++;
            if (i >= end) break;
            if (json[i] != '"') return "expected key quote";
            i++;
            var key = new StringBuilder();
            while (i < end && json[i] != '"') { if (json[i] == '\\' && i + 1 < end) { i++; key.Append(json[i]); } else key.Append(json[i]); i++; }
            i++;
            while (i < end && (json[i] == ' ' || json[i] == ':')) i++;
            int vstart = i;
            if (i < end && (json[i] == '"'))
            {
                i++;
                var val = new StringBuilder();
                while (i < end && json[i] != '"') { if (json[i] == '\\' && i + 1 < end) { i++; val.Append(json[i]); } else val.Append(json[i]); i++; }
                i++;
                if (!SetString(s, key.ToString(), val.ToString())) return "unknown key: " + key;
            }
            else
            {
                while (i < end && json[i] != ',' && json[i] != '}') i++;
                string raw = json.Substring(vstart, i - vstart).Trim().TrimEnd(',');
                if (raw == "true" || raw == "false")
                {
                    if (!SetBool(s, key.ToString(), raw == "true")) return "unknown key: " + key;
                }
                else
                {
                    decimal d;
                    if (!decimal.TryParse(raw, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out d))
                        return "bad number for " + key;
                    if (!SetNumber(s, key.ToString(), d)) return "unknown key: " + key;
                }
            }
        }
        return null;
    }

    static bool SetNumber(Settings s, string k, decimal d)
    {
        switch (k)
        {
            case "levelPct": s.levelPct = (int)Math.Round(d); return true;
            case "contrast": s.contrast = d; return true;
            case "gamma": s.gamma = d; return true;
            case "sharpenMode": s.sharpenMode = (int)Math.Round(d); return true;
            case "sharpenAmount": s.sharpenAmount = d; return true;
            case "sharpenRadius": s.sharpenRadius = d; return true;
            case "sharpenThreshold": s.sharpenThreshold = d; return true;
            case "shadowLift": s.shadowLift = d; return true;
            case "midGain": s.midGain = d; return true;
            case "highlightCut": s.highlightCut = d; return true;
            case "shadowPivot": s.shadowPivot = d; return true;
            case "highlightPivot": s.highlightPivot = d; return true;
            case "vignette": s.vignette = d; return true;
            case "ca": s.ca = d; return true;
            case "keystoneX": s.keystoneX = d; return true;
            case "keystoneY": s.keystoneY = d; return true;
            case "denoise": s.denoise = d; return true;
            case "colorTemp": s.colorTemp = d; return true;
            case "saturation": s.saturation = d; return true;
            case "sharpBoost": s.sharpBoost = d; return true;
            case "zoom": s.zoom = d; return true;
            default: return false;
        }
    }
    static bool SetBool(Settings s, string k, bool v)
    {
        switch (k)
        {
            case "pinWindows": s.pinWindows = v; return true;
            case "startWithWindows": s.startWithWindows = v; return true;
            default: return false;
        }
    }
    static bool SetString(Settings s, string k, string v) { return false; }
}

static class Program
{
    public static ControlBlock Block;
    public static Settings Settings;
    public static bool EngineRunning;
    static Process engine;
    static NotifyIcon tray;
    static SettingsForm form;
    static ControlServer server;
    static WindowGuard guard;
    static System.Windows.Forms.Timer tick;
    static bool exiting;

    [STAThread]
    static void Main()
    {
        bool first;
        using (var mutex = new Mutex(true, @"Local\NanoQControl_UI_v1", out first))
        {
            if (!first) return;
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();

            Settings = Settings.Load();
            Block = new ControlBlock();

            guard = new WindowGuard();
            guard.Sample();

            form = new SettingsForm(Settings, Apply, Quit);
            BuildTray();

            EnsureEngine();
            Apply(Settings);

            server = new ControlServer();
            server.Start();

            tick = new System.Windows.Forms.Timer { Interval = 1500 };
            tick.Tick += delegate
            {
                EnsureEngine();
                if (Settings.pinWindows) guard.Tick();
            };
            tick.Start();

            Application.Run();
            Shutdown();
        }
    }

    public static void SyncFormFromSettings()
    {
        try { if (form != null) form.Invoke(new Action(form.SyncFromSettings)); } catch { }
    }

    public static void Apply(Settings s)
    {
        Block.Write(s);
        s.Save();
        UpdateTooltip();
    }

    static void EnsureEngine()
    {
        if (EngineRunning && engine != null && !engine.HasExited) return;
        string exe = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "NanoQEngine.exe");
        if (!File.Exists(exe)) return;
        try
        {
            engine = Process.Start(new ProcessStartInfo {
                FileName = exe, UseShellExecute = false, CreateNoWindow = true
            });
            EngineRunning = engine != null;
        }
        catch (Exception ex) { Log.Info("engine start failed: {0}", ex.Message); }
    }

    static void BuildTray()
    {
        tray = new NotifyIcon();
        var icon = new Icon(SystemIcons.Application, SystemIcons.Application.Size);
        tray.Icon = icon;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть настройки", null, delegate { ShowSettings(); });
        menu.Items.Add("Сброс на 60%", null, delegate { ApplyReset(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, delegate { Quit(); });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += delegate(object o, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) ShowSettings();
        };
        tray.Visible = true;
        UpdateTooltip();
    }

    static void UpdateTooltip()
    {
        if (tray == null) return;
        string tip = "Nano-Q • яркость " + Settings.levelPct + "%";
        if (tip.Length > 63) tip = tip.Substring(0, 63);
        tray.Text = tip;
    }

    static void ShowSettings()
    {
        form.Show();
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        form.Activate();
    }

    public static void ApplyReset()
    {
        Settings.levelPct = Settings.DefaultLevel;
        Settings.contrast = 1.00m;
        Settings.gamma = 1.00m;
        Settings.sharpenAmount = 0m;
        Settings.sharpenMode = 1;
        Settings.shadowLift = 0m;
        Settings.midGain = 1.00m;
        Settings.highlightCut = 0m;
        Settings.shadowPivot = 0.25m;
        Settings.highlightPivot = 0.65m;
        Settings.vignette = 0m;
        Settings.ca = 0m;
        Settings.keystoneX = 0m;
        Settings.keystoneY = 0m;
        Settings.zoom = 1.00m;
        Settings.denoise = 0m;
        Settings.colorTemp = 0m;
        Settings.saturation = 1.00m;
        Settings.sharpBoost = 0m;
        if (form != null) form.SyncFromSettings();
        Apply(Settings);
    }

    static void Quit()
    {
        if (exiting) return;
        exiting = true;
        Application.ExitThread();
    }

    static void Shutdown()
    {
        if (tick != null) tick.Dispose();
        if (server != null) server.Stop();
        if (tray != null) { tray.Visible = false; tray.Dispose(); }
        try { Block.RequestShutdown(); } catch { }
        Thread.Sleep(120);
        Block.Dispose();
        if (engine != null && !engine.HasExited)
        {
            try { engine.Kill(); } catch { }
        }
    }
}
