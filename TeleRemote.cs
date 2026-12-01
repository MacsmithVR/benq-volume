// Cliente mínimo del protocolo "Android TV Remote v2" (el que usa la app mando de Google TV),
// para controlar el volumen de una tele Google TV / Android TV por la red local.
//   - Emparejamiento: TLS al puerto 6467 + PIN de 6 caracteres que muestra la tele.
//   - Mando: TLS al puerto 6466 con el mismo certificado de cliente; se envían pulsaciones
//     de tecla y la tele informa del volumen (nivel y máximo) cada vez que cambia.
// Los mensajes son protobuf precedidos de su longitud (varint); aquí se codifican a mano.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

static class PB
{
    public static void Varint(Stream s, ulong v) { while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; } s.WriteByte((byte)v); }
    public static void U(Stream s, int f, ulong v) { Varint(s, (ulong)(f << 3)); Varint(s, v); }
    public static void B(Stream s, int f, byte[] b) { Varint(s, (ulong)((f << 3) | 2)); Varint(s, (ulong)b.Length); s.Write(b, 0, b.Length); }
    public static void S(Stream s, int f, string t) { B(s, f, Encoding.UTF8.GetBytes(t)); }
    public static byte[] M(Action<Stream> a) { var m = new MemoryStream(); a(m); return m.ToArray(); }

    public static Dictionary<int, List<object>> Parse(byte[] d)
    {
        var r = new Dictionary<int, List<object>>();
        int p = 0;
        while (p < d.Length)
        {
            ulong key = ReadVarint(d, ref p);
            int f = (int)(key >> 3), wt = (int)(key & 7);
            object v;
            if (wt == 0) v = ReadVarint(d, ref p);
            else if (wt == 2) { int n = (int)ReadVarint(d, ref p); var b = new byte[n]; Array.Copy(d, p, b, 0, n); p += n; v = b; }
            else if (wt == 5) { v = (ulong)BitConverter.ToUInt32(d, p); p += 4; }
            else if (wt == 1) { v = BitConverter.ToUInt64(d, p); p += 8; }
            else throw new InvalidDataException("protobuf: wire type " + wt);
            if (!r.ContainsKey(f)) r[f] = new List<object>();
            r[f].Add(v);
        }
        return r;
    }

    static ulong ReadVarint(byte[] d, ref int p)
    {
        ulong v = 0; int sh = 0;
        while (true) { byte b = d[p++]; v |= (ulong)(b & 0x7f) << sh; if ((b & 0x80) == 0) return v; sh += 7; }
    }

    public static ulong GetU(Dictionary<int, List<object>> m, int f) { return m.ContainsKey(f) && m[f][0] is ulong ? (ulong)m[f][0] : 0; }
    public static byte[] GetB(Dictionary<int, List<object>> m, int f) { return m.ContainsKey(f) ? m[f][0] as byte[] : null; }
}

class AtvRemote
{
    public const int KeyVolumeUp = 24, KeyVolumeDown = 25, KeyVolumeMute = 164;
    const int Features = 622; // PING | KEY | IME | VOICE | POWER | VOLUME | APP_LINK
    const string CertFriendlyName = "BenQVolumen - mando de la tele";

    public readonly string Host;
    public volatile int Level = -1, Max = 100;
    public volatile bool Muted;
    public Action<int, int, bool> VolumeChanged; // se llama desde el hilo lector

    readonly object connLock = new object(), writeLock = new object();
    TcpClient tcp;
    SslStream ssl;
    volatile bool connected;

    public AtvRemote(string host) { Host = host; }
    public bool Connected { get { return connected; } }

    // ---------- Certificado de cliente ----------
    // El emparejamiento queda ligado a este certificado, así que se guarda en el almacén
    // de certificados del usuario (Personal) y se reutiliza siempre.
    public static X509Certificate2 Cert()
    {
        using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
        {
            store.Open(OpenFlags.ReadWrite);
            foreach (var c in store.Certificates)
                if (c.FriendlyName == CertFriendlyName && c.HasPrivateKey) return c;

            // .pfx suelto de una versión de prueba: se importa para conservar el emparejamiento.
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BenQVolumen", "atvremote.pfx");
            byte[] pfx;
            if (File.Exists(old)) pfx = File.ReadAllBytes(old);
            else
            {
                using (var rsa = RSA.Create(2048))
                {
                    var req = new CertificateRequest("CN=BenQVolumen atvremote", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    pfx = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30)).Export(X509ContentType.Pfx, "");
                }
            }
            var nc = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
            nc.FriendlyName = CertFriendlyName;
            store.Add(nc);
            if (File.Exists(old)) File.Delete(old);
            return nc;
        }
    }

    static SslStream Tls(TcpClient t, string host, X509Certificate2 cert)
    {
        // La tele usa un certificado autofirmado: no hay cadena que validar.
        var s = new SslStream(t.GetStream(), false, delegate { return true; }, delegate { return cert; });
        s.AuthenticateAsClient(host, new X509CertificateCollection { cert }, SslProtocols.Tls12, false);
        return s;
    }

    static TcpClient Tcp(string host, int port, int timeoutMs)
    {
        var t = new TcpClient();
        var ar = t.BeginConnect(host, port, null, null);
        if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { t.Close(); throw new TimeoutException("La tele no responde en " + host + ":" + port); }
        t.EndConnect(ar);
        t.NoDelay = true;
        return t;
    }

    static void Write(Stream s, byte[] msg)
    {
        var m = new MemoryStream();
        PB.Varint(m, (ulong)msg.Length);
        m.Write(msg, 0, msg.Length);
        var b = m.ToArray();
        s.Write(b, 0, b.Length);
        s.Flush();
    }

    static byte[] Read(Stream s)
    {
        ulong len = 0; int sh = 0;
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) throw new EndOfStreamException("La tele cerró la conexión");
            len |= (ulong)(b & 0x7f) << sh;
            if ((b & 0x80) == 0) break;
            sh += 7;
        }
        var buf = new byte[len];
        int o = 0;
        while (o < (int)len)
        {
            int n = s.Read(buf, o, (int)len - o);
            if (n <= 0) throw new EndOfStreamException("La tele cerró la conexión");
            o += n;
        }
        return buf;
    }

    // ---------- Emparejamiento (puerto 6467) ----------
    // askPin se llama cuando la tele ya muestra el código; devolver null cancela.
    public static void Pair(string host, Func<string> askPin)
    {
        var cert = Cert();
        using (var t = Tcp(host, 6467, 3000))
        using (var s = Tls(t, host, cert))
        {
            var server = new X509Certificate2(s.RemoteCertificate);
            Write(s, Outer(10, PB.M(x => { PB.S(x, 1, "atvremote"); PB.S(x, 2, "BenQVolumen (" + Environment.MachineName + ")"); })));
            Expect(s, 11);
            var enc = PB.M(x => { PB.U(x, 1, 3); PB.U(x, 2, 6); }); // código hexadecimal de 6 símbolos
            Write(s, Outer(20, PB.M(x => { PB.B(x, 1, enc); PB.U(x, 3, 1); })));
            Expect(s, 20);
            Write(s, Outer(30, PB.M(x => { PB.B(x, 1, enc); PB.U(x, 2, 1); })));
            Expect(s, 31);

            string pin = askPin();
            if (pin == null) throw new OperationCanceledException();
            pin = pin.Trim().ToUpperInvariant();
            if (pin.Length != 6) throw new Exception("El código debe tener 6 caracteres.");
            var code = new byte[3];
            for (int i = 0; i < 3; i++) code[i] = Convert.ToByte(pin.Substring(i * 2, 2), 16);

            // secreto = SHA-256(módulo y exponente del cliente, ídem del servidor, bytes 2 y 3 del código);
            // el primer byte del código sirve para comprobarlo.
            RSAParameters c = cert.GetRSAPublicKey().ExportParameters(false);
            RSAParameters sv = server.GetRSAPublicKey().ExportParameters(false);
            byte[] hash;
            using (var sha = SHA256.Create())
            {
                var all = new MemoryStream();
                foreach (var part in new[] { c.Modulus, c.Exponent, sv.Modulus, sv.Exponent, new[] { code[1], code[2] } })
                    all.Write(part, 0, part.Length);
                hash = sha.ComputeHash(all.ToArray());
            }
            if (hash[0] != code[0]) throw new Exception("El código no es correcto.");
            Write(s, Outer(40, PB.M(x => PB.B(x, 1, hash))));
            Expect(s, 41);
        }
    }

    static byte[] Outer(int field, byte[] inner)
    {
        return PB.M(s => { PB.U(s, 1, 2); PB.U(s, 2, 200); PB.B(s, field, inner); });
    }

    static void Expect(Stream s, int field)
    {
        var m = PB.Parse(Read(s));
        ulong st = PB.GetU(m, 2);
        if (st != 200) throw new Exception("La tele rechazó el emparejamiento (estado " + st + ").");
        if (!m.ContainsKey(field)) throw new Exception("Respuesta inesperada de la tele durante el emparejamiento.");
    }

    // ---------- Mando (puerto 6466) ----------
    public bool Connect(int timeoutMs)
    {
        lock (connLock)
        {
            if (connected) return true;
            Close();
            var cert = Cert();
            var t = Tcp(Host, 6466, timeoutMs);
            t.ReceiveTimeout = 20000; // la tele manda un ping cada ~5 s: si calla, la conexión está muerta
            SslStream s;
            try { s = Tls(t, Host, cert); }
            catch { t.Close(); throw; }
            tcp = t; ssl = s;
            var activated = new ManualResetEvent(false);
            var th = new Thread(() => ReadLoop(s, activated));
            th.IsBackground = true;
            th.Start();
            if (!activated.WaitOne(timeoutMs)) { Close(); return false; }
            // La tele ignora las teclas que llegan justo después del saludo.
            Thread.Sleep(1000);
            connected = ssl == s;
            return connected;
        }
    }

    void ReadLoop(SslStream s, ManualResetEvent activated)
    {
        try
        {
            while (true)
            {
                var m = PB.Parse(Read(s));
                if (m.ContainsKey(1)) // RemoteConfigure: contestamos con nuestras capacidades
                {
                    var info = PB.M(x => { PB.S(x, 1, "BenQVolumen"); PB.S(x, 2, "PC"); PB.U(x, 3, 1); PB.S(x, 4, "1"); PB.S(x, 5, "atvremote"); PB.S(x, 6, "1.0.0"); });
                    Send(s, PB.M(x => PB.B(x, 1, PB.M(y => { PB.U(y, 1, Features); PB.B(y, 2, info); }))));
                }
                else if (m.ContainsKey(2)) // RemoteSetActive
                {
                    Send(s, PB.M(x => PB.B(x, 2, PB.M(y => PB.U(y, 1, Features)))));
                    activated.Set();
                }
                else if (m.ContainsKey(8)) // ping
                {
                    var p = PB.Parse(PB.GetB(m, 8));
                    Send(s, PB.M(x => PB.B(x, 9, PB.M(y => PB.U(y, 1, PB.GetU(p, 1))))));
                }
                else if (m.ContainsKey(50)) // RemoteSetVolumeLevel: 6 = máximo, 7 = nivel, 8 = silenciado
                {
                    var v = PB.Parse(PB.GetB(m, 50));
                    Max = (int)PB.GetU(v, 6);
                    Level = (int)PB.GetU(v, 7);
                    Muted = PB.GetU(v, 8) != 0;
                    var h = VolumeChanged;
                    if (h != null) h(Level, Max, Muted);
                }
            }
        }
        catch (Exception)
        {
            if (ssl == s) connected = false;
            try { s.Close(); } catch { }
        }
    }

    void Send(SslStream s, byte[] msg)
    {
        lock (writeLock) Write(s, msg);
    }

    public void SendKey(int keyCode)
    {
        var s = ssl;
        if (!connected || s == null) throw new IOException("Sin conexión con la tele");
        try { Send(s, PB.M(x => PB.B(x, 10, PB.M(y => { PB.U(y, 1, (ulong)keyCode); PB.U(y, 2, 3 /*SHORT*/); })))); }
        catch { connected = false; throw; }
    }

    public void Close()
    {
        connected = false;
        var s = ssl; var t = tcp;
        ssl = null; tcp = null;
        try { if (s != null) s.Close(); } catch { }
        try { if (t != null) t.Close(); } catch { }
    }
}
