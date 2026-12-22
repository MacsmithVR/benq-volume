// Sonido de la tele en el PC por Bluetooth.
// TvReceiver: el PC hace de altavoz Bluetooth (AudioPlaybackConnection de Windows).
// TvSession: volumen y silencio de ese sonido en el mezclador de Windows, sin tocar el resto.
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Media.Audio;

enum TvAudioState { Off, Connecting, NotPaired, Connected }

class TvReceiver
{
    const int RetryMs = 20000; // la tele puede estar apagada: no conviene insistir más a menudo
    const int PollMs = 1000;

    readonly string deviceName;
    readonly Action<TvAudioState> changed; // se llama desde el hilo del receptor
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly Thread thread;
    volatile bool enabled, quit;
    volatile TvAudioState state = TvAudioState.Off;
    AudioPlaybackConnection conn; // solo la usa el hilo del receptor

    public TvReceiver(string deviceName, Action<TvAudioState> changed)
    {
        this.deviceName = deviceName;
        this.changed = changed;
        thread = new Thread(Loop);
        thread.IsBackground = true;
        thread.Start();
    }

    public bool Enabled { get { return enabled; } }
    public TvAudioState State { get { return state; } }

    public void SetEnabled(bool on) { enabled = on; wake.Set(); }

    public void Close() { enabled = false; quit = true; wake.Set(); thread.Join(2000); }

    void Loop()
    {
        DateTime nextTry = DateTime.MinValue;
        while (!quit)
        {
            if (!enabled)
            {
                Release();
                SetState(TvAudioState.Off);
                nextTry = DateTime.MinValue;
                wake.WaitOne();
                continue;
            }
            try
            {
                if (IsOpen()) SetState(TvAudioState.Connected);
                else
                {
                    if (state != TvAudioState.NotPaired) SetState(TvAudioState.Connecting);
                    if (DateTime.Now >= nextTry)
                    {
                        TryOpen();
                        nextTry = DateTime.Now.AddMilliseconds(RetryMs);
                        continue; // publica enseguida el resultado
                    }
                }
            }
            catch (Exception ex)
            {
                if (enabled) Program.LogError(ex);
                Release();
                nextTry = DateTime.Now.AddMilliseconds(RetryMs);
            }
            wake.WaitOne(PollMs);
        }
        Release();
    }

    bool IsOpen() { return conn != null && conn.State == AudioPlaybackConnectionState.Opened; }

    void TryOpen()
    {
        if (conn == null)
        {
            string id = null;
            foreach (DeviceInformation d in Wait(DeviceInformation.FindAllAsync(AudioPlaybackConnection.GetDeviceSelector())))
                if (string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase)) { id = d.Id; break; }
            if (id != null) conn = AudioPlaybackConnection.TryCreateFromId(id);
            if (conn == null) { SetState(TvAudioState.NotPaired); return; }
            SetState(TvAudioState.Connecting);
            IAsyncAction start = conn.StartAsync();
            WaitInfo(start);
            start.GetResults();
        }
        // Si no contesta se conserva la conexión: así la tele también puede conectarse ella sola.
        AudioPlaybackConnectionOpenResult r = Wait(conn.OpenAsync());
        if (r.Status != AudioPlaybackConnectionOpenResultStatus.Success &&
            r.Status != AudioPlaybackConnectionOpenResultStatus.RequestTimedOut) Release();
    }

    T Wait<T>(IAsyncOperation<T> op) { WaitInfo(op); return op.GetResults(); }

    void WaitInfo(IAsyncInfo op)
    {
        for (int i = 0; op.Status == AsyncStatus.Started; i++)
        {
            if (!enabled || i > 600) { op.Cancel(); throw new OperationCanceledException(); }
            Thread.Sleep(50);
        }
    }

    void Release()
    {
        AudioPlaybackConnection c = conn;
        conn = null;
        if (c == null) return;
        try { ((IDisposable)c).Dispose(); } catch (Exception ex) { Program.LogError(ex); }
    }

    void SetState(TvAudioState s)
    {
        if (state == s) return;
        state = s;
        changed(s);
    }
}

static class TvSession
{
    // Suma delta (en %) y/o alterna el silencio del canal de la tele. Devuelve false si no suena.
    public static bool Adjust(string deviceName, int delta, bool toggleMute, out int level, out bool muted)
    {
        level = 0; muted = false;
        ISimpleAudioVolume v = Find(deviceName);
        if (v == null) return false;
        Guid ctx = Guid.Empty;
        float f; int m;
        Check(v.GetMasterVolume(out f));
        Check(v.GetMute(out m));
        level = (int)Math.Round(f * 100);
        muted = m != 0;
        bool newMuted = toggleMute ? !muted : muted;
        if (delta != 0) newMuted = false; // como Windows: subir/bajar quita el silencio
        if (newMuted != muted) { Check(v.SetMute(newMuted ? 1 : 0, ref ctx)); muted = newMuted; }
        if (delta != 0)
        {
            level = Math.Max(0, Math.Min(100, level + delta));
            Check(v.SetMasterVolume(level / 100f, ref ctx));
        }
        return true;
    }

    static void Check(int hr) { Marshal.ThrowExceptionForHR(hr); }

    // Windows llama a este canal «Micrófono (Tele A2DP SNK)». Se busca en todas las salidas,
    // porque sigue a la salida predeterminada; si hay varios se prefiere el que está sonando.
    static ISimpleAudioVolume Find(string deviceName)
    {
        string tag = "(" + deviceName + " A2DP SNK)";
        ISimpleAudioVolume idle = null;
        IMMDeviceCollection devs;
        Check(((IMMDeviceEnumerator)AudioDefault.CreateEnumerator()).EnumAudioEndpoints(0 /*eRender*/, 1 /*ACTIVE*/, out devs));
        int nd;
        Check(devs.GetCount(out nd));
        for (int i = 0; i < nd; i++)
        {
            IMMDevice dev; object o; IAudioSessionEnumerator list; int ns;
            Guid iid = typeof(IAudioSessionManager2).GUID;
            if (devs.Item(i, out dev) != 0 || dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) continue;
            if (((IAudioSessionManager2)o).GetSessionEnumerator(out list) != 0 || list.GetCount(out ns) != 0) continue;
            for (int j = 0; j < ns; j++)
            {
                object so; string name; int st;
                if (list.GetSession(j, out so) != 0) continue;
                var c = (IAudioSessionControl)so;
                if (c.GetDisplayName(out name) != 0 || name == null || name.IndexOf(tag, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (c.GetState(out st) != 0) continue;
                if (st == 1 /*Active*/) return (ISimpleAudioVolume)so;
                if (st == 0 && idle == null) idle = (ISimpleAudioVolume)so;
            }
        }
        return idle;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int mask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int n);
        [PreserveSig] int Item(int i, out IMMDevice dev);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        int GetAudioSessionControl_(); int GetSimpleAudioVolume_();
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int n);
        [PreserveSig] int GetSession(int i, [MarshalAs(UnmanagedType.IUnknown)] out object s);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int s);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, ref Guid ctx);
        [PreserveSig] int GetMute(out int mute);
    }
}
