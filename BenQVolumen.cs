// BenQVolumen: redirige las teclas/rueda de volumen del teclado al altavoz interno del
// monitor BenQ (DDC/CI, VCP 0x62 volumen y 0x8D silencio) o al de la tele (Android TV Remote,
// ver TeleRemote.cs).
// En modo Automatico solo actua cuando la salida de audio predeterminada de Windows es el BenQ
// o la tele; con otra salida (p. ej. los auriculares) la rueda sigue controlando Windows como siempre.
// Ademas puede recibir el sonido de la tele por Bluetooth; Ctrl + rueda ajusta entonces el volumen de la tele (TvAudio.cs).
// Compilar con build.ps1 (C# 5, csc de .NET Framework).
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        bool created;
        using (var mtx = new Mutex(true, "BenQVolumen_SingleInstance", out created))
        {
            if (!created) return;
            // Sin esto Windows estira la ventana como un bitmap cuando hay escalado (>100 %) y se ve borrosa.
            try { Native.SetProcessDpiAwarenessContext(new IntPtr(-3) /*PER_MONITOR_AWARE*/); } catch { }
            // Si algo falla, queda anotado en %LOCALAPPDATA%\BenQVolumen\error.log
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { LogError(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { LogError(e.ExceptionObject as Exception); };
            Application.EnableVisualStyles();
            // /tele: arranca ya escuchando la tele por Bluetooth.
            var app = new App(Array.IndexOf(args, "/tele") >= 0);
            Application.Run();
            GC.KeepAlive(app);
        }
    }

    public static void LogError(Exception ex)
    {
        try
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BenQVolumen");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "error.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + Environment.NewLine + Environment.NewLine);
        }
        catch { }
    }
}

enum Mode { Auto, Always, Off }
enum Target { None, Benq, Tv }

class App
{
    const string MonitorTag = "BNQ";        // fabricante en el EDID
    const string AudioTag = "BenQ";         // nombre de la salida de audio
    const string TvMonitorTag = "XXX2851";  // identificador EDID de la tele TCL ("Beyond TV")
    const string TvAudioTag = "Beyond TV";  // nombre de la salida de audio de la tele
    const string TvBluetoothName = "Tele";  // nombre Bluetooth de la tele, vinculada en Windows
    const int TvPcStep = 2;                 // % por "clic" con Ctrl + rueda si la tele no está emparejada por red
    const int Step = 1;                     // pasos de 0..50 => 2 % por "clic" de rueda (tele: 1 de 100)
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "BenQVolumen";
    const string SettingsKey = @"Software\BenQVolumen";

    readonly NotifyIcon tray;
    readonly Osd osd;
    readonly SynchronizationContext ui;
    readonly System.Windows.Forms.Timer audioTimer;
    readonly Native.LowLevelKeyboardProc hookProc; // referencia viva para el GC
    IntPtr hook;
    int ticks;
    readonly AutoResetEvent signal = new AutoResetEvent(false);
    readonly ToolStripMenuItem miAuto, miAlways, miOff, miStartup, miTv, miListen;

    volatile bool active;
    volatile Target target;
    volatile bool benqIsDefault, tvIsDefault;
    Mode mode = Mode.Auto;
    int pending;
    int muteReq;
    int connectReq;

    // Tele
    volatile AtvRemote tv;
    volatile bool tvOk = true;          // false tras fallar la conexión: la rueda vuelve a Windows
    DateTime tvNextTry = DateTime.MinValue;
    DateTime tvLastAction = DateTime.MinValue;
    Rectangle tvArea = Screen.PrimaryScreen.WorkingArea;
    float tvScale = 1f;

    // Sonido de la tele en el PC (Bluetooth)
    readonly TvReceiver receiver;
    volatile bool listening;            // conectada: Ctrl + rueda es para la tele
    int tvPcPending, tvPcMuteReq;

    IntPtr phys = IntPtr.Zero;
    Rectangle benqArea = Screen.PrimaryScreen.WorkingArea;
    float benqScale = 1f;
    int lastVolume = 0, lastMax = 50; // último volumen leído sin silencio

    public App(bool listen)
    {
        ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ui);
        osd = new Osd();

        var menu = new ContextMenuStrip();
        miAuto = new ToolStripMenuItem("Automático (según la salida de audio: BenQ o tele)", null, delegate { SetMode(Mode.Auto); });
        miAlways = new ToolStripMenuItem("Siempre controlar el BenQ", null, delegate { SetMode(Mode.Always); });
        miOff = new ToolStripMenuItem("Desactivado (rueda = Windows)", null, delegate { SetMode(Mode.Off); });
        miTv = new ToolStripMenuItem("Emparejar tele…", null, delegate { PairTv(); });
        miListen = new ToolStripMenuItem("", null, delegate { receiver.SetEnabled(!receiver.Enabled); UpdateMenu(); });
        miStartup = new ToolStripMenuItem("Iniciar con Windows", null, delegate { ToggleStartup(); });
        miStartup.Checked = IsStartupEnabled();
        menu.Items.Add(miAuto);
        menu.Items.Add(miAlways);
        menu.Items.Add(miOff);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miListen);
        menu.Items.Add(miTv);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miStartup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Salir", null, delegate { Exit(); }));

        tray = new NotifyIcon();
        tray.Icon = MakeIcon();
        tray.ContextMenuStrip = menu;
        tray.Text = "BenQ Volumen";
        tray.Visible = true;
        tray.MouseClick += delegate(object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) ShowCurrentAsync();
        };

        receiver = new TvReceiver(TvBluetoothName, delegate(TvAudioState st)
        {
            listening = st == TvAudioState.Connected;
            ui.Post(delegate
            {
                UpdateMenu();
                if (st == TvAudioState.NotPaired)
                    tray.ShowBalloonTip(8000, "BenQ Volumen", "La tele («" + TvBluetoothName + "») no está vinculada por Bluetooth con este PC.", ToolTipIcon.Warning);
            }, null);
        });

        string host = LoadTvHost();
        if (host != null) UseTv(host);

        audioTimer = new System.Windows.Forms.Timer();
        audioTimer.Interval = 2000;
        audioTimer.Tick += delegate
        {
            RefreshAudio();
            // Windows quita los hooks de teclado sin avisar si alguna vez tardan en responder;
            // reinstalarlo periódicamente evita que la rueda "vuelva" a Windows.
            if (++ticks % 15 == 0) InstallHook();
        };
        audioTimer.Start();
        RefreshAudio();
        UpdateMenu();

        var worker = new Thread(WorkerLoop);
        worker.IsBackground = true;
        worker.Start();

        hookProc = HookCallback;
        InstallHook();
        if (hook == IntPtr.Zero)
            MessageBox.Show("No se pudo instalar el hook de teclado.", "BenQ Volumen");
        if (listen) receiver.SetEnabled(true);
    }

    void InstallHook()
    {
        IntPtr nh = Native.SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, hookProc, Native.GetModuleHandle(null), 0);
        if (nh == IntPtr.Zero) return;
        IntPtr old = hook;
        hook = nh;
        if (old != IntPtr.Zero) Native.UnhookWindowsHookEx(old);
    }

    // ---------- Modo / estado ----------
    void SetMode(Mode m) { mode = m; RecomputeActive(); UpdateMenu(); }

    void RecomputeActive()
    {
        Target t = Target.None;
        if (mode == Mode.Always) t = Target.Benq;
        else if (mode == Mode.Auto)
        {
            if (benqIsDefault) t = Target.Benq;
            else if (tvIsDefault && tv != null && tvOk) t = Target.Tv;
        }
        target = t;
        active = t != Target.None;
    }

    void UpdateMenu()
    {
        miAuto.Checked = mode == Mode.Auto;
        miAlways.Checked = mode == Mode.Always;
        miOff.Checked = mode == Mode.Off;
        var t = tv;
        miTv.Text = t == null ? "Emparejar tele…" : "Emparejar tele… (" + t.Host + (t.Connected ? ", conectada)" : ")");
        TvAudioState rs = receiver.State;
        miListen.Checked = receiver.Enabled;
        miListen.Text = "Escuchar la tele en el PC" + (!receiver.Enabled ? "" :
            rs == TvAudioState.Connected ? " (conectada; Ctrl + rueda = su volumen)" :
            rs == TvAudioState.NotPaired ? " (no vinculada por Bluetooth)" : " (conectando…)");
        string state = target == Target.Benq ? "rueda → BenQ" : target == Target.Tv ? "rueda → tele" : "rueda → Windows";
        SetTip("BenQ Volumen (" + state + ")");
    }

    void RefreshAudio()
    {
        Target before = target;
        string name = AudioDefault.GetDefaultOutputName();
        benqIsDefault = name != null && name.IndexOf(AudioTag, StringComparison.OrdinalIgnoreCase) >= 0;
        tvIsDefault = name != null && name.IndexOf(TvAudioTag, StringComparison.OrdinalIgnoreCase) >= 0;
        // Con el audio en la tele se mantiene la conexión abierta, para que la primera
        // pulsación no tenga que esperar al saludo; si falla se reintenta cada 10 s.
        var t = tv;
        if (((mode == Mode.Auto && tvIsDefault) || listening) && t != null && !t.Connected && DateTime.Now >= tvNextTry)
        {
            tvNextTry = DateTime.Now.AddSeconds(10);
            Interlocked.Exchange(ref connectReq, 1);
            signal.Set();
        }
        RecomputeActive();
        if (before != target) UpdateMenu();
    }

    void SetTip(string t)
    {
        if (t.Length > 63) t = t.Substring(0, 63);
        tray.Text = t;
    }

    // ---------- Hook de teclado ----------
    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (active || listening))
        {
            int vk = Marshal.ReadInt32(lParam);
            if (vk == 0xAD || vk == 0xAE || vk == 0xAF)
            {
                bool tvPc = listening && (Native.GetAsyncKeyState(0x11 /*VK_CONTROL*/) & 0x8000) != 0;
                if (!tvPc && !active) return Native.CallNextHookEx(hook, nCode, wParam, lParam);
                int msg = wParam.ToInt32();
                if (msg == 0x100 || msg == 0x104) // WM_KEYDOWN / WM_SYSKEYDOWN
                {
                    if (tvPc)
                    {
                        if (vk == 0xAD) Interlocked.Exchange(ref tvPcMuteReq, 1);
                        else Interlocked.Add(ref tvPcPending, vk == 0xAF ? Step : -Step);
                    }
                    else if (vk == 0xAF) Interlocked.Add(ref pending, Step);
                    else if (vk == 0xAE) Interlocked.Add(ref pending, -Step);
                    else Interlocked.Exchange(ref muteReq, 1);
                    signal.Set();
                }
                return (IntPtr)1; // no llega a Windows
            }
        }
        return Native.CallNextHookEx(hook, nCode, wParam, lParam);
    }

    // ---------- DDC/CI (hilo de trabajo) ----------
    bool showRequested;

    void ShowCurrentAsync() { showRequested = true; signal.Set(); }

    void WorkerLoop()
    {
        while (true)
        {
            signal.WaitOne();
            try { Apply(); }
            catch (Exception ex) { Program.LogError(ex); ResetMonitor(); }
        }
    }

    void Apply()
    {
        if (Interlocked.Exchange(ref connectReq, 0) == 1) EnsureTv();

        bool tvPcMute = Interlocked.Exchange(ref tvPcMuteReq, 0) == 1;
        int tvPcDelta = Interlocked.Exchange(ref tvPcPending, 0);
        if (tvPcMute || tvPcDelta != 0)
        {
            // Directamente en la tele; sin mando por red emparejado, en el mezclador de Windows.
            if (tv != null) ApplyTv(tvPcDelta, tvPcMute, false);
            else ApplyTvPc(tvPcDelta * TvPcStep, tvPcMute);
        }

        bool toggleMute = Interlocked.Exchange(ref muteReq, 0) == 1;
        int delta = Interlocked.Exchange(ref pending, 0);
        bool show = showRequested; showRequested = false;
        if (!toggleMute && delta == 0 && !show) return;

        if (target == Target.Tv) ApplyTv(delta, toggleMute, show);
        else ApplyBenq(delta, toggleMute);
    }

    // ---------- Sonido de la tele en el PC (Bluetooth) ----------
    void ApplyTvPc(int delta, bool toggleMute)
    {
        int level; bool muted;
        if (!TvSession.Adjust(TvBluetoothName, delta, toggleMute, out level, out muted)) return;
        ui.Post(delegate { osd.ShowValue(level, 100, muted, Screen.PrimaryScreen.WorkingArea, PrimaryScale(), "Tele en el PC"); }, null);
    }

    static float PrimaryScale()
    {
        uint dx, dy;
        try { if (Native.GetDpiForMonitor(Native.MonitorFromPoint(0, 1 /*DEFAULTTOPRIMARY*/), 0, out dx, out dy) == 0) return dx / 96f; } catch { }
        return 1f;
    }

    // ---------- Tele (Android TV Remote) ----------
    void UseTv(string host)
    {
        var old = tv;
        if (old != null) old.Close();
        var t = new AtvRemote(host);
        t.VolumeChanged = OnTvVolume;
        tvOk = true;
        tvNextTry = DateTime.MinValue;
        tv = t;
    }

    bool EnsureTv()
    {
        var t = tv;
        if (t == null) return false;
        if (t.Connected) return true;
        bool ok;
        try { ok = t.Connect(2500); }
        catch (Exception ex) { Program.LogError(ex); ok = false; }
        if (ok)
        {
            IntPtr hm; Rectangle area; float sc;
            if (FindMonitor(TvMonitorTag, out hm, out area, out sc)) { tvArea = area; tvScale = sc; }
        }
        else tvNextTry = DateTime.Now.AddSeconds(10);
        tvOk = ok;
        ui.Post(delegate { RecomputeActive(); UpdateMenu(); }, null);
        return ok;
    }

    void ApplyTv(int delta, bool toggleMute, bool show)
    {
        if (!EnsureTv()) return;
        var t = tv;
        try
        {
            // Como Windows, subir/bajar quita el silencio: lo hace la propia tele.
            if (toggleMute) Keys(t, AtvRemote.KeyVolumeMute, 1);
            if (delta != 0) Keys(t, delta > 0 ? AtvRemote.KeyVolumeUp : AtvRemote.KeyVolumeDown, Math.Abs(delta));
            // Tras una tecla, el OSD lo pinta el aviso de volumen que manda la tele (OnTvVolume).
            if (show && !toggleMute && delta == 0 && t.Level >= 0) ShowTv(t.Level, t.Max, t.Muted);
        }
        catch (Exception ex)
        {
            Program.LogError(ex);
            t.Close();
        }
    }

    void Keys(AtvRemote t, int key, int times)
    {
        for (int i = 0; i < times; i++)
        {
            t.SendKey(key);
            tvLastAction = DateTime.Now;
            Thread.Sleep(30);
        }
    }

    // Llega desde el hilo lector de la conexión cada vez que cambia el volumen de la tele.
    void OnTvVolume(int level, int max, bool muted)
    {
        // Solo los cambios provocados desde aquí; los del mando ya los muestra la tele.
        if ((DateTime.Now - tvLastAction).TotalMilliseconds > 2000) return;
        ShowTv(level, max, muted);
    }

    void ShowTv(int v, int m, bool mu)
    {
        Rectangle area = tvArea; float sc = tvScale;
        ui.Post(delegate
        {
            // Escuchándola en el PC, el indicador sale en la pantalla principal y no en la tele.
            if (listening) osd.ShowValue(v, m, mu, Screen.PrimaryScreen.WorkingArea, PrimaryScale(), "Tele");
            else osd.ShowValue(v, m, mu, area, sc, "Altavoz tele");
            SetTip("Tele: " + (mu ? "silenciada" : v + " / " + m));
        }, null);
    }

    void PairTv()
    {
        var old = tv;
        string host = InputBox.Ask("Emparejar tele", "Dirección IP de la tele (Google TV / Android TV):",
            old != null ? old.Host : (LoadTvHost() ?? ""));
        if (string.IsNullOrEmpty(host)) return;
        host = host.Trim();
        miTv.Enabled = false;
        var th = new Thread(delegate()
        {
            string error = null;
            try
            {
                AtvRemote.Pair(host, delegate
                {
                    string pin = null;
                    ui.Send(delegate { pin = InputBox.Ask("Emparejar tele", "Escribe el código de 6 caracteres que muestra la tele:", ""); }, null);
                    return pin;
                });
            }
            catch (OperationCanceledException) { error = ""; }
            catch (Exception ex) { Program.LogError(ex); error = ex.Message; }
            ui.Post(delegate
            {
                miTv.Enabled = true;
                if (error == null)
                {
                    SaveTvHost(host);
                    UseTv(host);
                    RefreshAudio();
                    UpdateMenu();
                    MessageBox.Show("Tele emparejada. Cuando el audio de Windows salga por la tele, la rueda controlará su volumen.", "BenQ Volumen");
                }
                else if (error != "")
                    MessageBox.Show("No se pudo emparejar con la tele:\n" + error, "BenQ Volumen", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }, null);
        });
        th.IsBackground = true;
        th.Start();
    }

    static string LoadTvHost()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
            return k == null ? null : k.GetValue("TvHost") as string;
    }

    static void SaveTvHost(string host)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
            k.SetValue("TvHost", host);
    }

    // ---------- BenQ (DDC/CI) ----------
    void ApplyBenq(int delta, bool toggleMute)
    {
        if (!EnsureMonitor()) return;
        uint cur, max, mute, mmax;

        if (!Get(0x8D, out mute, out mmax))
        {
            ResetMonitor();
            if (!EnsureMonitor() || !Get(0x8D, out mute, out mmax)) return;
        }
        bool muted = mute == 1;

        // Ojo: mientras está silenciado, el BenQ informa de volumen 0 en 0x62.
        // Por eso primero se ajusta el silencio y después se lee el volumen.
        if (toggleMute)
        {
            muted = !muted;
            Native.SetVCPFeature(phys, 0x8D, muted ? 1u : 2u);
        }
        if (delta != 0 && muted)
        {
            Native.SetVCPFeature(phys, 0x8D, 2u); // como Windows: subir/bajar quita el silencio
            muted = false;
        }

        if (muted)
        {
            // Silenciado: se muestra el último volumen conocido (barra en gris).
            cur = (uint)lastVolume; max = (uint)lastMax;
        }
        else
        {
            if (!Get(0x62, out cur, out max)) return;
            if (delta != 0)
            {
                int nv = Math.Max(0, Math.Min((int)max, (int)cur + delta));
                if (nv != (int)cur) Native.SetVCPFeature(phys, 0x62, (uint)nv);
                cur = (uint)nv;
            }
            lastVolume = (int)cur; lastMax = (int)max;
        }

        int v = (int)cur, m = (int)max; bool mu = muted; Rectangle area = benqArea; float sc = benqScale;
        ui.Post(delegate
        {
            osd.ShowValue(v, m, mu, area, sc, "Altavoz BenQ");
            SetTip("BenQ: " + (mu ? "silenciado" : v + " / " + m));
        }, null);
    }

    bool Get(byte code, out uint cur, out uint max)
    {
        cur = 0; max = 0;
        return phys != IntPtr.Zero && Native.GetVCPFeatureAndVCPFeatureReply(phys, code, IntPtr.Zero, out cur, out max);
    }

    void ResetMonitor()
    {
        if (phys != IntPtr.Zero) Native.DestroyPhysicalMonitor(phys);
        phys = IntPtr.Zero;
    }

    bool EnsureMonitor()
    {
        if (phys != IntPtr.Zero) return true;
        IntPtr hm; Rectangle area; float sc;
        if (!FindMonitor(MonitorTag, out hm, out area, out sc)) return false;
        uint n;
        if (Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out n) && n > 0)
        {
            var arr = new Native.PHYSICAL_MONITOR[n];
            if (Native.GetPhysicalMonitorsFromHMONITOR(hm, n, arr))
            {
                phys = arr[0].h;
                for (int k = 1; k < arr.Length; k++) Native.DestroyPhysicalMonitor(arr[k].h);
            }
        }
        benqArea = area; benqScale = sc;
        return phys != IntPtr.Zero;
    }

    // Busca la pantalla cuyo identificador EDID contiene tag (da igual el orden de las pantallas).
    static bool FindMonitor(string tag, out IntPtr hmon, out Rectangle area, out float scale)
    {
        IntPtr fh = IntPtr.Zero; Rectangle fa = Rectangle.Empty; float fs = 1f;
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hm, IntPtr hdc, IntPtr rc, IntPtr p)
        {
            var mi = new Native.MONITORINFOEX();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
            if (!Native.GetMonitorInfo(hm, ref mi)) return true;
            var dd = new Native.DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
            for (uint i = 0; Native.EnumDisplayDevices(mi.szDevice, i, ref dd, 1 /*EDD_GET_DEVICE_INTERFACE_NAME*/); i++)
            {
                if (dd.DeviceID != null && dd.DeviceID.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    fh = hm;
                    fa = Rectangle.FromLTRB(mi.rcWork.L, mi.rcWork.T, mi.rcWork.R, mi.rcWork.B);
                    uint dx, dy;
                    try { if (Native.GetDpiForMonitor(hm, 0 /*MDT_EFFECTIVE_DPI*/, out dx, out dy) == 0) fs = dx / 96f; } catch { }
                    return false;
                }
                dd.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
            }
            return true;
        }, IntPtr.Zero);
        hmon = fh; area = fa; scale = fs;
        return fh != IntPtr.Zero;
    }

    // ---------- Inicio con Windows ----------
    bool IsStartupEnabled()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue(RunName) != null;
    }

    void ToggleStartup()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (IsStartupEnabled()) k.DeleteValue(RunName, false);
            else k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
        }
        miStartup.Checked = IsStartupEnabled();
    }

    void Exit()
    {
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        var t = tv;
        if (t != null) t.Close();
        receiver.Close();
        tray.Visible = false;
        tray.Dispose();
        Application.Exit();
    }

    static Icon MakeIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var b = new SolidBrush(Color.FromArgb(124, 58, 237)))
                g.FillEllipse(b, 1, 1, 30, 30);
            // altavoz
            var pts = new[] { new Point(8, 13), new Point(12, 13), new Point(17, 8), new Point(17, 24), new Point(12, 19), new Point(8, 19) };
            g.FillPolygon(Brushes.White, pts);
            using (var pen = new Pen(Color.White, 2f))
            {
                g.DrawArc(pen, 15, 11, 7, 10, -60, 120);
                g.DrawArc(pen, 15, 7, 11, 18, -60, 120);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

// ---------- OSD ----------
class Osd : Form
{
    int val, max = 1;
    bool muted;
    string title = "";
    float s = 1f; // escala DPI del monitor donde se muestra
    readonly System.Windows.Forms.Timer hideTimer;

    public Osd()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(280, 64);
        BackColor = Color.FromArgb(32, 32, 32);
        Opacity = 0.94;
        DoubleBuffered = true;
        hideTimer = new System.Windows.Forms.Timer();
        hideTimer.Interval = 1500;
        hideTimer.Tick += delegate { hideTimer.Stop(); Hide(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 /*NOACTIVATE*/ | 0x80 /*TOOLWINDOW*/ | 0x8 /*TOPMOST*/ | 0x20 /*TRANSPARENT*/;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // DWMWCP_ROUND (Windows 11)
        try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
    }

    int S(float px) { return (int)Math.Round(px * s); }

    public void ShowValue(int v, int m, bool mu, Rectangle area, float scale, string caption)
    {
        val = v; max = Math.Max(1, m); muted = mu; s = scale; title = caption;
        int w = S(280), h = S(64);
        Bounds = new Rectangle(area.Left + (area.Width - w) / 2, area.Bottom - h - S(48), w, h);
        if (!Visible) Show();
        Invalidate();
        hideTimer.Stop();
        hideTimer.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; // ClearType se ve mal en ventanas semitransparentes
        using (var f = new Font("Segoe UI", 14f * s, GraphicsUnit.Pixel))
        using (var fb = new Font("Segoe UI Semibold", 14f * s, GraphicsUnit.Pixel))
        {
            g.DrawString(title, f, Brushes.Gainsboro, S(16), S(10));
            string right = muted ? "Silenciado" : val.ToString();
            var sz = g.MeasureString(right, fb);
            g.DrawString(right, fb, Brushes.White, Width - S(16) - sz.Width, S(10));
        }
        var track = new Rectangle(S(16), S(42), Width - S(32), S(6));
        using (var b = new SolidBrush(Color.FromArgb(70, 70, 70))) g.FillRectangle(b, track);
        int w = (int)(track.Width * (double)val / max);
        var fill = muted ? Color.FromArgb(120, 120, 120) : Color.FromArgb(139, 92, 246);
        using (var b = new SolidBrush(fill)) g.FillRectangle(b, track.X, track.Y, w, track.Height);
    }
}

// ---------- Cuadro de texto sencillo ----------
static class InputBox
{
    public static string Ask(string caption, string text, string value)
    {
        using (var f = new Form())
        {
            f.Text = caption;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MinimizeBox = false; f.MaximizeBox = false;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.TopMost = true;
            f.AutoScaleMode = AutoScaleMode.Dpi;
            f.ClientSize = new Size(360, 110);
            var lbl = new Label { Text = text, Left = 12, Top = 12, Width = 336, Height = 20 };
            var box = new TextBox { Text = value, Left = 12, Top = 36, Width = 336 };
            var ok = new Button { Text = "Aceptar", DialogResult = DialogResult.OK, Left = 192, Top = 72, Width = 75 };
            var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Left = 273, Top = 72, Width = 75 };
            f.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Shown += delegate { f.Activate(); box.Focus(); box.SelectAll(); };
            return f.ShowDialog() == DialogResult.OK ? box.Text : null;
        }
    }
}

// ---------- Salida de audio predeterminada (Core Audio) ----------
static class AudioDefault
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator { }

    // Windows comparte este objeto en todo el proceso: hay que crearlo siempre con la misma clase.
    public static object CreateEnumerator() { return new MMDeviceEnumerator(); }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int mask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        int OpenPropertyStore(int access, out IPropertyStore store);
    }

    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        int GetCount(out int c);
        int GetAt(int i, out PROPERTYKEY key);
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPVARIANT { public ushort vt; ushort r1, r2, r3; public IntPtr p; IntPtr p2; }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);

    public static string GetDefaultOutputName()
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice dev;
            if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out dev) != 0 || dev == null) return null;
            IPropertyStore store;
            if (dev.OpenPropertyStore(0, out store) != 0) return null;
            var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            PROPVARIANT pv;
            if (store.GetValue(ref key, out pv) != 0) return null;
            string name = pv.vt == 31 ? Marshal.PtrToStringUni(pv.p) : null;
            PropVariantClear(ref pv);
            Marshal.ReleaseComObject(store);
            Marshal.ReleaseComObject(dev);
            Marshal.ReleaseComObject(en);
            return name;
        }
        catch { return null; }
    }
}

// ---------- Win32 ----------
static class Native
{
    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    public delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr rc, IntPtr p);

    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc fn, IntPtr hMod, uint tid);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int n, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PHYSICAL_MONITOR
    {
        public IntPtr h;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc;
    }

    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX mi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplayDevices(string dev, uint i, ref DISPLAY_DEVICE dd, uint flags);

    [DllImport("dxva2.dll")] public static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
    [DllImport("dxva2.dll")] public static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2.dll")] public static extern bool DestroyPhysicalMonitor(IntPtr h);
    [DllImport("dxva2.dll")] public static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, IntPtr type, out uint cur, out uint max);
    [DllImport("dxva2.dll")] public static extern bool SetVCPFeature(IntPtr h, byte code, uint val);

    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(long pt, uint flags); // pt = POINT (x, y) empaquetado

    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
}
