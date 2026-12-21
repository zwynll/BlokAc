using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("BlokAc")]
[assembly: AssemblyDescription("Local DPI bypass proxy")]
[assembly: AssemblyProduct("BlokAc")]
[assembly: AssemblyVersion("2.1.0.0")]
[assembly: AssemblyFileVersion("2.1.0.0")]

namespace BlokAc
{
    static class Program
    {
        internal static int Port = 8881;
        static int Mode = 1;
        static int DelayMs = 10;
        static bool TestMode = false;
        static bool Verbose = false;

        const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        internal const string StopEventName = "BlokAc_stop_event";
        internal const string ShowEventName = "BlokAc_show_event";
        const string BypassList =
            "localhost;127.*;10.*;192.168.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;" +
            "172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;<local>";

        internal static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        static string BackupPath;
        internal static int ActiveConns = 0;
        internal static long TotalConns = 0;
        internal static long TlsSplit = 0;
        internal static long Failed = 0;

        static readonly object ProxyLock = new object();
        internal static volatile bool ProxyOn = false;
        internal static string LastRestore = "direct";
        internal static DateTime OnSince = DateTime.Now;
        static HandlerRoutine CtrlHandler;

        [STAThread]
        static int Main(string[] args)
        {
            string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlokAc");
            try { Directory.CreateDirectory(dataDir); } catch { }
            BackupPath = Path.Combine(dataDir, "proxy-backup.txt");
            string oldBackup = Path.Combine(BaseDir, "proxy-backup.txt");
            if (File.Exists(oldBackup) && !File.Exists(BackupPath))
            {
                try { File.Move(oldBackup, BackupPath); } catch { }
            }

            bool off = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--off") off = true;
                else if (a == "--test") TestMode = true;
                else if (a == "--verbose" || a == "-v") Verbose = true;
                else if (a == "--port" && i + 1 < args.Length) Port = int.Parse(args[++i]);
                else if (a == "--mode" && i + 1 < args.Length) Mode = int.Parse(args[++i]);
                else if (a == "--delay" && i + 1 < args.Length) DelayMs = int.Parse(args[++i]);
            }

            if (off) return RunOff();

            if (!TestMode)
            {
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                if (Verbose)
                {
                    AllocConsole();
                    CtrlHandler = new HandlerRoutine(delegate (int t) { TurnOff(); return false; });
                    SetConsoleCtrlHandler(CtrlHandler, true);
                }
            }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            bool createdNew;
            Mutex mutex = new Mutex(true, TestMode ? "BlokAc_test_" + Port : "BlokAc_main", out createdNew);
            if (!createdNew)
            {
                EventWaitHandle ev;
                if (!TestMode && EventWaitHandle.TryOpenExisting(ShowEventName, out ev)) ev.Set();
                return 1;
            }

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start(512);
            }
            catch (Exception e)
            {
                string msg = string.Format("Port {0} açıla bilmədi: {1}", Port, e.Message);
                if (TestMode) Console.WriteLine(msg);
                else MessageBox.Show(msg, "BlokAç", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            Thread acc = new Thread(delegate () { AcceptLoop(listener); });
            acc.IsBackground = true;
            acc.Start();

            if (TestMode)
            {
                Console.WriteLine("BlokAc test rejimi: 127.0.0.1:{0}, rejim {1}", Port, Mode);
                Thread.Sleep(Timeout.Infinite);
            }

            Application.Run(new App());
            GC.KeepAlive(mutex);
            return 0;
        }

        static int RunOff()
        {
            AttachConsole(-1);
            EventWaitHandle running;
            if (EventWaitHandle.TryOpenExisting(StopEventName, out running))
            {
                running.Set();
                Thread.Sleep(1500);
                Console.WriteLine("BlokAc dayandirildi, proxy ayarlari geri qaytarildi.");
            }
            else if (File.Exists(BackupPath) || CurrentProxyIsOurs())
            {
                RestoreProxy();
                Console.WriteLine("Proxy ayarlari berpa olundu. Internet normal rejimdedir.");
            }
            else Console.WriteLine("BlokAc islemir, berpa edilecek hec ne yoxdur.");
            return 0;
        }

        static void AcceptLoop(TcpListener listener)
        {
            while (true)
            {
                Socket c;
                try { c = listener.AcceptSocket(); }
                catch { Thread.Sleep(100); continue; }
                Thread t = new Thread(HandleClient, 256 * 1024);
                t.IsBackground = true;
                t.Start(c);
            }
        }

        internal static void StartSignalThread(string name, ThreadStart onSignal)
        {
            EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            Thread t = new Thread(delegate ()
            {
                while (true) { ev.WaitOne(); onSignal(); }
            });
            t.IsBackground = true;
            t.Start();
        }

        internal static void TurnOn()
        {
            lock (ProxyLock)
            {
                if (ProxyOn) return;
                BackupProxy(false);
                ApplyOurProxy();
                OnSince = DateTime.Now;
                ProxyOn = true;
            }
        }

        internal static string TurnOff()
        {
            lock (ProxyLock)
            {
                if (!ProxyOn) return LastRestore;
                LastRestore = RestoreProxy();
                ProxyOn = false;
                return LastRestore;
            }
        }

        internal static void AdoptForeignProxyAndReapply()
        {
            lock (ProxyLock)
            {
                if (!ProxyOn) return;
                if (OtherLoopbackProxy() != null) BackupProxy(true);
                ApplyOurProxy();
            }
        }

        static readonly byte[] CrLfCrLf = { 13, 10, 13, 10 };
        static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        static void HandleClient(object o)
        {
            Socket client = (Socket)o;
            Socket up = null;
            Interlocked.Increment(ref ActiveConns);
            Interlocked.Increment(ref TotalConns);
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 30000;

                byte[] buf = new byte[65536];
                int n = 0, headEnd = -1;
                while (headEnd < 0)
                {
                    if (n >= buf.Length) return;
                    int r = client.Receive(buf, n, buf.Length - n, SocketFlags.None);
                    if (r <= 0) return;
                    n += r;
                    headEnd = IndexOf(buf, n, CrLfCrLf, 0);
                }
                client.ReceiveTimeout = 0;

                string head = Latin1.GetString(buf, 0, headEnd);
                int bodyStart = headEnd + 4;
                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                string[] reqLine = lines[0].Split(' ');
                if (reqLine.Length < 3) return;
                string method = reqLine[0].ToUpperInvariant();

                if (method == "CONNECT")
                {
                    string host; int port;
                    if (!ParseHostPort(reqLine[1], 443, out host, out port) || IsSelf(host, port))
                    {
                        SendText(client, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }
                    long t0 = Environment.TickCount;
                    long dnsMs;
                    up = ConnectUpstream(host, port, out dnsMs);
                    long connMs = Environment.TickCount - t0 - dnsMs;
                    if (up == null)
                    {
                        Interlocked.Increment(ref Failed);
                        Log("XƏTA  {0}:{1} qoşulmadı (dns {2} ms)", host, port, dnsMs);
                        SendText(client, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }
                    Log("{0}:{1}  dns {2} ms, tcp {3} ms", host, port, dnsMs, connMs);
                    SendText(client, "HTTP/1.1 200 Connection Established\r\n\r\n");

                    int have = n - bodyStart;
                    if (have > 0) Buffer.BlockCopy(buf, bodyStart, buf, 0, have);
                    else if (client.Poll(5000000, SelectMode.SelectRead))
                    {
                        have = client.Receive(buf, 0, buf.Length, SocketFlags.None);
                        if (have <= 0) return;
                    }

                    if (have > 0)
                    {
                        if (Mode != 0 && IsTlsClientHello(buf, have))
                        {
                            have = ReadFullRecord(client, buf, have);
                            if (SendTlsSplit(up, buf, have)) Interlocked.Increment(ref TlsSplit);
                            else Log("{0}: SNI tapılmadı, olduğu kimi göndərildi", host);
                        }
                        else SendAll(up, buf, 0, have);
                    }
                    Relay(client, up);
                }
                else
                {
                    Uri uri;
                    if (!Uri.TryCreate(reqLine[1], UriKind.Absolute, out uri) || uri.Scheme != "http" || IsSelf(uri.DnsSafeHost, uri.Port))
                    {
                        SendText(client, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }
                    long dnsMs2;
                    up = ConnectUpstream(uri.DnsSafeHost, uri.Port, out dnsMs2);
                    Log("http {0}:{1}{2}", uri.DnsSafeHost, uri.Port, up == null ? "  XƏTA" : "");
                    if (up == null)
                    {
                        Interlocked.Increment(ref Failed);
                        SendText(client, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        return;
                    }

                    StringBuilder sb = new StringBuilder();
                    sb.Append(reqLine[0]).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(reqLine[2]).Append("\r\n");
                    for (int i = 1; i < lines.Length; i++)
                    {
                        string l = lines[i];
                        if (l.Length == 0) continue;
                        string lower = l.ToLowerInvariant();
                        if (lower.StartsWith("proxy-connection:") || lower.StartsWith("connection:") ||
                            lower.StartsWith("proxy-authorization:") || lower.StartsWith("keep-alive:")) continue;
                        sb.Append(l).Append("\r\n");
                    }
                    sb.Append("Connection: close\r\n\r\n");
                    byte[] req = Latin1.GetBytes(sb.ToString());

                    int hp = IndexOfHostHeader(req);
                    if (Mode != 0 && hp > 0 && hp + 10 < req.Length)
                    {
                        int split = hp + 9;
                        SendAll(up, req, 0, split);
                        Thread.Sleep(DelayMs);
                        SendAll(up, req, split, req.Length - split);
                    }
                    else SendAll(up, req, 0, req.Length);

                    if (n > bodyStart) SendAll(up, buf, bodyStart, n - bodyStart);
                    Relay(client, up);
                }
            }
            catch { }
            finally
            {
                CloseQuiet(client);
                CloseQuiet(up);
                Interlocked.Decrement(ref ActiveConns);
            }
        }

        static bool IsTlsClientHello(byte[] d, int len)
        {
            return len >= 6 && d[0] == 0x16 && d[1] == 0x03 && d[5] == 0x01;
        }

        static int ReadFullRecord(Socket s, byte[] buf, int have)
        {
            int need = 5 + ((buf[3] << 8) | buf[4]);
            if (need > buf.Length) return have;
            int old = s.ReceiveTimeout;
            s.ReceiveTimeout = 2000;
            try
            {
                while (have < need)
                {
                    int r = s.Receive(buf, have, buf.Length - have, SocketFlags.None);
                    if (r <= 0) break;
                    have += r;
                }
            }
            catch { }
            s.ReceiveTimeout = old;
            return have;
        }

        static bool SendTlsSplit(Socket up, byte[] d, int len)
        {
            int recLen = (d[3] << 8) | d[4];
            int recEnd = 5 + recLen;
            int hostOff, hostLen;
            if (recEnd > len || !FindSni(d, recEnd, out hostOff, out hostLen))
            {
                SendAll(up, d, 0, len);
                return false;
            }
            int mid = hostOff + Math.Max(1, hostLen / 2);

            if (Mode == 2)
            {
                SendPiece(up, d, 0, 1);
                SendPiece(up, d, 1, mid - 1);
                SendAll(up, d, mid, len - mid);
                return true;
            }

            if (Mode == 3)
            {
                int[] cuts = { hostOff + 1, mid, hostOff + hostLen - 1 };
                int start = 5;
                foreach (int cut in cuts)
                {
                    if (cut <= start || cut >= recEnd) continue;
                    byte[] rec = MakeRecord(d, start, cut - start);
                    SendPiece(up, rec, 0, rec.Length);
                    start = cut;
                }
                byte[] last = MakeRecord(d, start, recEnd - start);
                SendAll(up, last, 0, last.Length);
                if (len > recEnd) SendAll(up, d, recEnd, len - recEnd);
                return true;
            }

            byte[] r1 = MakeRecord(d, 5, mid - 5);
            byte[] r2 = MakeRecord(d, mid, recEnd - mid);
            SendPiece(up, r1, 0, 1);
            SendPiece(up, r1, 1, r1.Length - 1);
            SendAll(up, r2, 0, r2.Length);
            if (len > recEnd) SendAll(up, d, recEnd, len - recEnd);
            return true;
        }

        static byte[] MakeRecord(byte[] d, int off, int count)
        {
            byte[] r = new byte[5 + count];
            r[0] = d[0]; r[1] = d[1]; r[2] = d[2];
            r[3] = (byte)(count >> 8); r[4] = (byte)count;
            Buffer.BlockCopy(d, off, r, 5, count);
            return r;
        }

        static bool FindSni(byte[] d, int end, out int hostOff, out int hostLen)
        {
            hostOff = -1; hostLen = 0;
            try
            {
                int p = 5;
                if (d[p] != 0x01) return false;
                p += 4 + 2 + 32;
                p += 1 + d[p];
                p += 2 + ((d[p] << 8) | d[p + 1]);
                p += 1 + d[p];
                int extEnd = p + 2 + ((d[p] << 8) | d[p + 1]);
                if (extEnd > end) extEnd = end;
                p += 2;
                while (p + 4 <= extEnd)
                {
                    int type = (d[p] << 8) | d[p + 1];
                    int elen = (d[p + 2] << 8) | d[p + 3];
                    p += 4;
                    if (type == 0)
                    {
                        if (elen >= 5 && d[p + 2] == 0)
                        {
                            int nl = (d[p + 3] << 8) | d[p + 4];
                            if (nl > 0 && p + 5 + nl <= end) { hostOff = p + 5; hostLen = nl; return true; }
                        }
                        return false;
                    }
                    p += elen;
                }
            }
            catch (IndexOutOfRangeException) { }
            return false;
        }

        static int IndexOfHostHeader(byte[] req)
        {
            for (int i = 0; i + 7 < req.Length; i++)
            {
                if (req[i] == 13 && req[i + 1] == 10 &&
                    (req[i + 2] | 0x20) == 'h' && (req[i + 3] | 0x20) == 'o' &&
                    (req[i + 4] | 0x20) == 's' && (req[i + 5] | 0x20) == 't' && req[i + 6] == ':')
                    return i;
            }
            return -1;
        }

        static void SendPiece(Socket s, byte[] b, int off, int count)
        {
            if (count <= 0) return;
            SendAll(s, b, off, count);
            Thread.Sleep(DelayMs);
        }

        static void SendAll(Socket s, byte[] b, int off, int count)
        {
            while (count > 0)
            {
                int w = s.Send(b, off, count, SocketFlags.None);
                if (w <= 0) throw new IOException("send");
                off += w; count -= w;
            }
        }

        static void SendText(Socket s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            SendAll(s, b, 0, b.Length);
        }

        static void Relay(Socket a, Socket b)
        {
            Thread t = new Thread(delegate () { Pump(b, a); }, 128 * 1024);
            t.IsBackground = true;
            t.Start();
            Pump(a, b);
            if (!t.Join(120000)) { CloseQuiet(a); CloseQuiet(b); t.Join(5000); }
        }

        static void Pump(Socket from, Socket to)
        {
            byte[] buf = new byte[131072];
            try
            {
                while (true)
                {
                    int r = from.Receive(buf, 0, buf.Length, SocketFlags.None);
                    if (r <= 0) break;
                    SendAll(to, buf, 0, r);
                }
                try { to.Shutdown(SocketShutdown.Send); } catch { }
            }
            catch
            {
                CloseQuiet(from);
                CloseQuiet(to);
            }
        }

        static void Log(string fmt, params object[] args)
        {
            if (!Verbose) return;
            try { Console.WriteLine("[{0:HH:mm:ss}] {1}", DateTime.Now, string.Format(fmt, args)); } catch { }
        }

        static Socket ConnectUpstream(string host, int port, out long dnsMs)
        {
            IPAddress[] addrs;
            IPAddress ip;
            long t0 = Environment.TickCount;
            dnsMs = 0;
            try
            {
                if (IPAddress.TryParse(host, out ip)) addrs = new IPAddress[] { ip };
                else addrs = Dns.GetHostAddresses(host);
            }
            catch { dnsMs = Environment.TickCount - t0; return null; }
            dnsMs = Environment.TickCount - t0;

            for (int pass = 0; pass < 2; pass++)
            {
                foreach (IPAddress a in addrs)
                {
                    bool v4 = a.AddressFamily == AddressFamily.InterNetwork;
                    if ((pass == 0) != v4) continue;
                    Socket s = null;
                    try
                    {
                        s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        s.NoDelay = true;
                        IAsyncResult ar = s.BeginConnect(a, port, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(8000))
                        {
                            s.EndConnect(ar);
                            return s;
                        }
                    }
                    catch { }
                    CloseQuiet(s);
                }
            }
            return null;
        }

        static bool ParseHostPort(string s, int defPort, out string host, out int port)
        {
            host = s; port = defPort;
            if (s.StartsWith("["))
            {
                int rb = s.IndexOf(']');
                if (rb < 0) return false;
                host = s.Substring(1, rb - 1);
                if (rb + 2 < s.Length && s[rb + 1] == ':') return int.TryParse(s.Substring(rb + 2), out port);
                return true;
            }
            int c = s.LastIndexOf(':');
            if (c > 0)
            {
                host = s.Substring(0, c);
                return int.TryParse(s.Substring(c + 1), out port) && port > 0 && port < 65536;
            }
            return host.Length > 0;
        }

        static bool IsSelf(string host, int port)
        {
            if (port != Port) return false;
            string h = host.ToLowerInvariant();
            return h == "localhost" || h.StartsWith("127.") || h == "::1";
        }

        static int IndexOf(byte[] hay, int len, byte[] needle, int start)
        {
            for (int i = start; i + needle.Length <= len; i++)
            {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        static void CloseQuiet(Socket s)
        {
            if (s == null) return;
            try { s.Close(); } catch { }
        }

        static string OurServer { get { return "127.0.0.1:" + Port; } }

        internal static string OtherLoopbackProxy()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
            {
                if (k == null) return null;
                object en = k.GetValue("ProxyEnable");
                string srv = k.GetValue("ProxyServer") as string;
                if (en is int && (int)en == 1 && srv != null && IsLoopbackServer(srv) && srv != OurServer) return srv;
            }
            return null;
        }

        internal static bool CurrentProxyIsOurs()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
            {
                object en = k == null ? null : k.GetValue("ProxyEnable");
                string srv = k == null ? null : k.GetValue("ProxyServer") as string;
                return en is int && (int)en == 1 && srv == OurServer;
            }
        }

        static void BackupProxy(bool force)
        {
            if (!force && File.Exists(BackupPath)) return;
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
            {
                object en = k == null ? null : k.GetValue("ProxyEnable");
                string srv = k == null ? null : k.GetValue("ProxyServer") as string;
                string ovr = k == null ? null : k.GetValue("ProxyOverride") as string;
                string pac = k == null ? null : k.GetValue("AutoConfigURL") as string;
                int enable = (en is int) ? (int)en : 0;
                if (srv == OurServer) { enable = 0; srv = ""; }
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("enable=" + enable);
                sb.AppendLine("server=" + (srv ?? ""));
                sb.AppendLine("override=" + (ovr ?? ""));
                sb.AppendLine("pac=" + (pac ?? ""));
                sb.AppendLine("autodetect=" + (ReadAutoDetect() ? 1 : 0));
                File.WriteAllText(BackupPath, sb.ToString(), Encoding.UTF8);
            }
        }

        static void ApplyOurProxy()
        {
            ApplyProxy(PROXY_TYPE_DIRECT | PROXY_TYPE_PROXY, OurServer, BypassList, null, 1);
        }

        static string RestoreProxy()
        {
            string result = "direct";
            try
            {
                int enable = 0; string server = "", ovr = "", pac = ""; bool autodetect = true;
                if (File.Exists(BackupPath))
                {
                    foreach (string line in File.ReadAllLines(BackupPath, Encoding.UTF8))
                    {
                        int eq = line.IndexOf('=');
                        if (eq < 0) continue;
                        string key = line.Substring(0, eq), val = line.Substring(eq + 1);
                        if (key == "enable") int.TryParse(val, out enable);
                        else if (key == "server") server = val;
                        else if (key == "override") ovr = val;
                        else if (key == "pac") pac = val;
                        else if (key == "autodetect") autodetect = val == "1";
                    }
                }
                if (IsLoopbackServer(server) && !LocalProxyAlive(server)) { enable = 0; server = ""; }

                bool useProxy = enable == 1 && server.Length > 0;
                int flags = PROXY_TYPE_DIRECT;
                if (useProxy) flags |= PROXY_TYPE_PROXY;
                if (pac.Length > 0) flags |= PROXY_TYPE_AUTO_PROXY_URL;
                if (autodetect) flags |= PROXY_TYPE_AUTO_DETECT;
                ApplyProxy(flags, server.Length > 0 ? server : null, ovr.Length > 0 ? ovr : null, pac.Length > 0 ? pac : null, useProxy ? 1 : 0);
                try { File.Delete(BackupPath); } catch { }
                if (useProxy) result = IsLoopbackServer(server) ? "local" : "proxy";
            }
            catch { }
            return result;
        }

        static bool IsLoopbackServer(string server)
        {
            string s = server.ToLowerInvariant();
            return s.Contains("127.0.0.1") || s.Contains("localhost");
        }

        static bool LocalProxyAlive(string server)
        {
            Match m = Regex.Match(server, @"(?:127\.0\.0\.1|localhost):(\d+)", RegexOptions.IgnoreCase);
            int port;
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out port) || port == Port) return false;
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    IAsyncResult ar = s.BeginConnect(IPAddress.Loopback, port, null, null);
                    return ar.AsyncWaitHandle.WaitOne(500) && s.Connected;
                }
            }
            catch { return false; }
        }

        static bool ReadAutoDetect()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath + @"\Connections"))
                {
                    byte[] b = k == null ? null : k.GetValue("DefaultConnectionSettings") as byte[];
                    if (b != null && b.Length > 8) return (b[8] & PROXY_TYPE_AUTO_DETECT) != 0;
                }
            }
            catch { }
            return true;
        }

        static void ApplyProxy(int flags, string server, string bypass, string pac, int regEnable)
        {
            try { SetPerConnOptions(flags, server, bypass, pac); } catch { }

            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath))
                {
                    k.SetValue("ProxyEnable", regEnable, RegistryValueKind.DWord);
                    if (server != null) k.SetValue("ProxyServer", server, RegistryValueKind.String);
                    else if (k.GetValue("ProxyServer") != null) k.DeleteValue("ProxyServer", false);
                    if (bypass != null) k.SetValue("ProxyOverride", bypass, RegistryValueKind.String);
                    if (pac != null) k.SetValue("AutoConfigURL", pac, RegistryValueKind.String);
                    else if (k.GetValue("AutoConfigURL") != null) k.DeleteValue("AutoConfigURL", false);
                }
            }
            catch { }

            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        static void SetPerConnOptions(int flags, string server, string bypass, string pac)
        {
            int optSize = Marshal.SizeOf(typeof(PerConnOption));
            IntPtr pServer = server == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(server);
            IntPtr pBypass = bypass == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(bypass);
            IntPtr pPac = pac == null ? IntPtr.Zero : Marshal.StringToHGlobalUni(pac);
            IntPtr pOpts = Marshal.AllocHGlobal(optSize * 4);
            IntPtr pList = IntPtr.Zero;
            try
            {
                PerConnOption[] opts = new PerConnOption[4];
                opts[0].dwOption = INTERNET_PER_CONN_FLAGS; opts[0].value = new IntPtr(flags);
                opts[1].dwOption = INTERNET_PER_CONN_PROXY_SERVER; opts[1].value = pServer;
                opts[2].dwOption = INTERNET_PER_CONN_PROXY_BYPASS; opts[2].value = pBypass;
                opts[3].dwOption = INTERNET_PER_CONN_AUTOCONFIG_URL; opts[3].value = pPac;
                for (int i = 0; i < 4; i++)
                    Marshal.StructureToPtr(opts[i], new IntPtr(pOpts.ToInt64() + i * optSize), false);

                PerConnOptionList list = new PerConnOptionList();
                list.dwSize = Marshal.SizeOf(typeof(PerConnOptionList));
                list.pszConnection = IntPtr.Zero;
                list.dwOptionCount = 4;
                list.dwOptionError = 0;
                list.pOptions = pOpts;
                pList = Marshal.AllocHGlobal(list.dwSize);
                Marshal.StructureToPtr(list, pList, false);
                InternetSetOption(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, list.dwSize);
            }
            finally
            {
                if (pList != IntPtr.Zero) Marshal.FreeHGlobal(pList);
                Marshal.FreeHGlobal(pOpts);
                if (pServer != IntPtr.Zero) Marshal.FreeHGlobal(pServer);
                if (pBypass != IntPtr.Zero) Marshal.FreeHGlobal(pBypass);
                if (pPac != IntPtr.Zero) Marshal.FreeHGlobal(pPac);
            }
        }

        const int INTERNET_OPTION_REFRESH = 37;
        const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;
        const int INTERNET_PER_CONN_FLAGS = 1;
        const int INTERNET_PER_CONN_PROXY_SERVER = 2;
        const int INTERNET_PER_CONN_PROXY_BYPASS = 3;
        const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;
        const int PROXY_TYPE_DIRECT = 0x1;
        const int PROXY_TYPE_PROXY = 0x2;
        const int PROXY_TYPE_AUTO_PROXY_URL = 0x4;
        const int PROXY_TYPE_AUTO_DETECT = 0x8;

        [StructLayout(LayoutKind.Sequential)]
        struct PerConnOption
        {
            public int dwOption;
            public IntPtr value;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PerConnOptionList
        {
            public int dwSize;
            public IntPtr pszConnection;
            public int dwOptionCount;
            public int dwOptionError;
            public IntPtr pOptions;
        }

        delegate bool HandlerRoutine(int ctrlType);

        [DllImport("kernel32.dll")]
        static extern bool SetConsoleCtrlHandler(HandlerRoutine handler, bool add);

        [DllImport("kernel32.dll")]
        static extern bool AllocConsole();

        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int processId);

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
    }

    class App : ApplicationContext
    {
        internal static Icon IconOn, IconOff;
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem miToggle;
        readonly MainForm form;
        readonly System.Windows.Forms.Timer timer;
        volatile bool pendingStop, pendingShow;
        bool hintShown = false;
        int ticks = 0;
        DateTime lastWarn = DateTime.MinValue;

        public App()
        {
            IconOn = Ui.MakeIcon(Ui.Green);
            IconOff = Ui.MakeIcon(Ui.Gray);

            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem miOpen = new ToolStripMenuItem("Pəncərəni aç", null, delegate { ShowWindow(); });
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miToggle = new ToolStripMenuItem("Söndür və bağla", null, delegate { ExitApp(); });
            menu.Items.Add(miOpen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miToggle);

            tray = new NotifyIcon();
            tray.ContextMenuStrip = menu;
            tray.Icon = IconOff;
            tray.Text = "BlokAç";
            tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowWindow(); };
            tray.Visible = true;

            form = new MainForm(this);

            SystemEvents.SessionEnding += delegate { Program.TurnOff(); };
            AppDomain.CurrentDomain.ProcessExit += delegate { Program.TurnOff(); };
            Program.StartSignalThread(Program.StopEventName, delegate { pendingStop = true; });
            Program.StartSignalThread(Program.ShowEventName, delegate { pendingShow = true; });

            TurnOn(false);
            ShowWindow();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 500;
            timer.Tick += OnTick;
            timer.Start();
        }

        void OnTick(object sender, EventArgs e)
        {
            if (pendingStop) { pendingStop = false; ExitApp(); return; }
            if (pendingShow) { pendingShow = false; ShowWindow(); }

            if (++ticks % 6 == 0 && Program.ProxyOn && !Program.CurrentProxyIsOurs())
            {
                Program.AdoptForeignProxyAndReapply();
                if ((DateTime.Now - lastWarn).TotalSeconds > 60)
                {
                    lastWarn = DateTime.Now;
                    Balloon("Proxy yenidən quruldu",
                        "Başqa proqram (Psiphon?) ayarı dəyişdi. BlokAç-ı söndürsən, ona keçəcək.");
                }
            }
            if (form.Visible) form.UpdateStats();
        }

        void TurnOn(bool notify)
        {
            bool psiphon = Program.OtherLoopbackProxy() != null;
            Program.TurnOn();
            RefreshUi();
            if (psiphon) Balloon("BlokAç yandı", "Psiphon da açıqdır. BlokAç-ı söndürsən, Psiphon-a keçəcək.");
            else if (notify) Balloon("BlokAç yandı", "Bloklu saytlar açıqdır.");
        }

        internal void Toggle()
        {
            if (Program.ProxyOn)
            {
                Program.TurnOff();
                RefreshUi();
            }
            else TurnOn(false);
        }

        void RefreshUi()
        {
            bool on = Program.ProxyOn;
            tray.Icon = on ? IconOn : IconOff;
            tray.Text = on ? "BlokAç: YANILI" : "BlokAç: SÖNÜLÜ";
            form.RefreshState();
        }

        internal void ShowWindow()
        {
            form.Show();
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
            form.BringToFront();
            form.UpdateStats();
        }

        internal void WindowHidden()
        {
            if (hintShown) return;
            hintShown = true;
            Balloon("BlokAç işləməyə davam edir", "Tray ikonuna klik edib pəncərəni aça bilərsən.");
        }

        internal void ExitApp()
        {
            timer.Stop();
            Program.TurnOff();
            try { tray.Visible = false; tray.Dispose(); } catch { }
            Environment.Exit(0);
        }

        void Balloon(string title, string text)
        {
            try { tray.ShowBalloonTip(3000, title, text, ToolTipIcon.Info); } catch { }
        }
    }

    class MainForm : Form
    {
        readonly App app;
        readonly OrbPanel orb;
        readonly Label lblState, lblDesc, lblTime, lblHint;
        readonly Button btnToggle;
        string lastTime = "";

        public MainForm(App app)
        {
            this.app = app;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "BlokAç";
            ClientSize = new Size(340, 462);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Ui.Bg;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9.5F);
            Icon = App.IconOn;

            Label title = new Label();
            title.Text = "BlokAç";
            title.Font = new Font("Segoe UI Semibold", 16F);
            title.TextAlign = ContentAlignment.MiddleCenter;
            title.Bounds = new Rectangle(0, 14, 340, 36);

            orb = new OrbPanel();
            orb.Bounds = new Rectangle(105, 62, 130, 130);
            orb.BackColor = Ui.Bg;
            orb.Cursor = Cursors.Hand;
            orb.Click += delegate { app.Toggle(); };

            lblState = new Label();
            lblState.Font = new Font("Segoe UI Semibold", 15F);
            lblState.TextAlign = ContentAlignment.MiddleCenter;
            lblState.Bounds = new Rectangle(0, 200, 340, 32);

            lblDesc = new Label();
            lblDesc.ForeColor = Ui.SubText;
            lblDesc.TextAlign = ContentAlignment.TopCenter;
            lblDesc.Bounds = new Rectangle(15, 234, 310, 42);

            btnToggle = new Button();
            btnToggle.Bounds = new Rectangle(70, 284, 200, 44);
            btnToggle.FlatStyle = FlatStyle.Flat;
            btnToggle.FlatAppearance.BorderSize = 0;
            btnToggle.Font = new Font("Segoe UI Semibold", 11F);
            btnToggle.ForeColor = Color.White;
            btnToggle.Cursor = Cursors.Hand;
            btnToggle.Click += delegate { app.Toggle(); };

            lblTime = new Label();
            lblTime.ForeColor = Ui.SubText;
            lblTime.Font = new Font("Segoe UI", 9F);
            lblTime.TextAlign = ContentAlignment.MiddleCenter;
            lblTime.Bounds = new Rectangle(5, 338, 330, 20);

            lblHint = new Label();
            lblHint.ForeColor = Ui.SubText;
            lblHint.Font = new Font("Segoe UI", 8F);
            lblHint.TextAlign = ContentAlignment.TopCenter;
            lblHint.Bounds = new Rectangle(15, 368, 310, 32);

            LinkLabel lnkHelp = MakeLink("Təlimat", new Rectangle(120, 406, 100, 22));
            lnkHelp.LinkClicked += delegate
            {
                using (HelpForm h = new HelpForm()) h.ShowDialog(this);
            };

            Label credit = new Label();
            credit.Text = "by Zeynal";
            credit.ForeColor = Ui.Credit;
            credit.Font = new Font("Segoe UI", 8F, FontStyle.Italic);
            credit.TextAlign = ContentAlignment.MiddleCenter;
            credit.Bounds = new Rectangle(0, 436, 340, 18);

            Controls.AddRange(new Control[] { title, orb, lblState, lblDesc, btnToggle, lblTime, lblHint, lnkHelp, credit });
            ResumeLayout(false);
            RefreshState();
        }

        static LinkLabel MakeLink(string text, Rectangle bounds)
        {
            LinkLabel l = new LinkLabel();
            l.Text = text;
            l.Bounds = bounds;
            l.TextAlign = ContentAlignment.MiddleCenter;
            l.LinkColor = Ui.Link;
            l.ActiveLinkColor = Color.White;
            l.VisitedLinkColor = Ui.Link;
            l.LinkBehavior = LinkBehavior.HoverUnderline;
            return l;
        }

        internal void RefreshState()
        {
            bool on = Program.ProxyOn;
            lblState.Text = on ? "YANILI" : "SÖNÜLÜ";
            lblState.ForeColor = on ? Ui.Green : Ui.SubText;
            if (on) lblDesc.Text = "Bloklu saytlar açıqdır.\nİnternet adi sürətlə işləyir.";
            else if (Program.LastRestore == "local") lblDesc.Text = "BlokAç sönülüdür.\nİnternet Psiphon üzərindən gedir.";
            else lblDesc.Text = "BlokAç sönülüdür.\nBloklar yenə işləyir.";
            lblHint.Text = on ? "X bassan tray-ə düşəcək və işləməyə davam edəcək."
                              : "X bassan proqram tam bağlanacaq.";
            btnToggle.Text = on ? "Söndür" : "Yandır";
            UpdateStats();
            btnToggle.BackColor = on ? Ui.BtnDark : Ui.Green;
            btnToggle.FlatAppearance.MouseOverBackColor = on ? Ui.BtnDarkHover : Ui.GreenHover;
            Icon = on ? App.IconOn : App.IconOff;
            orb.On = on;
            orb.Invalidate();
        }

        internal void UpdateStats()
        {
            string s = "";
            if (Program.ProxyOn)
            {
                TimeSpan t = DateTime.Now - Program.OnSince;
                s = string.Format("Yanılı: {0:00}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds);
            }
            if (s != lastTime) { lastTime = s; lblTime.Text = s; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Ui.DarkTitle(this);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && Program.ProxyOn)
            {
                e.Cancel = true;
                Hide();
                app.WindowHidden();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            app.ExitApp();
        }
    }

    class HelpForm : Form
    {
        public HelpForm()
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "BlokAç - Təlimat";
            ClientSize = new Size(370, 630);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Ui.Bg;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9.5F);
            Icon = App.IconOn;

            FlowLayoutPanel flow = new FlowLayoutPanel();
            flow.FlowDirection = FlowDirection.TopDown;
            flow.WrapContents = false;
            flow.AutoScroll = true;
            flow.BackColor = Ui.Bg;
            flow.Padding = new Padding(22, 10, 10, 10);
            flow.Bounds = new Rectangle(0, 0, 370, 576);

            Section(flow, "Necə işlədim?",
                "1. Psiphon və ya VPN açıqdırsa, bağla.\n" +
                "2. BlokAç-ı aç, özü yanır.\n" +
                "3. Brauzeri və Claude-u bağlayıb yenidən aç.");
            Section(flow, "Düymələr",
                "Söndür / Yandır: böyük düymə, ya da yaşıl dairə.\n" +
                "X: yanılıdırsa tray-ə düşür, sönülüdürsə proqram bağlanır.\n" +
                "Tray ikonu: klik etsən pəncərə açılır.");
            Section(flow, "Bu VPN deyil",
                "İnternet heç yerdən keçmir, elə öz internetindir. Ona görə sürət dəyişmir. " +
                "Sadəcə saytın adını filtrin oxuya bilmədiyi formada göndərir.");
            Section(flow, "Diqqət",
                "IP ilə bloklanan saytları və oyunların özünü aça bilmir. " +
                "Sayt açılmırsa təkrar-təkrar basma, bəzi şəbəkələr buna görə interneti bir müddət kəsir.");
            Section(flow, "İnternet getdisə",
                "Kompüter BlokAç açıq ikən birdən sönübsə, BlokAç-ı bir də aç və Söndür bas.");
            Section(flow, "Psiphon",
                "Psiphon da açıqdırsa, BlokAç-ı söndürəndə internet Psiphon-a keçir.");

            Version v = typeof(Program).Assembly.GetName().Version;
            LinkLabel gh = new LinkLabel();
            gh.Text = "github.com/zwynll/BlokAc   ·   v" + v.Major + "." + v.Minor;
            gh.LinkArea = new LinkArea(0, "github.com/zwynll/BlokAc".Length);
            gh.AutoSize = true;
            gh.ForeColor = Ui.Credit;
            gh.LinkColor = Ui.Link;
            gh.ActiveLinkColor = Color.White;
            gh.VisitedLinkColor = Ui.Link;
            gh.LinkBehavior = LinkBehavior.HoverUnderline;
            gh.Font = new Font("Segoe UI", 8.5F);
            gh.Margin = new Padding(0, 16, 0, 0);
            gh.TabStop = false;
            gh.LinkClicked += delegate
            {
                try { Process.Start("https://github.com/zwynll/BlokAc"); } catch { }
            };
            flow.Controls.Add(gh);

            Button close = new Button();
            close.Text = "Bağla";
            close.Bounds = new Rectangle(125, 582, 120, 36);
            close.FlatStyle = FlatStyle.Flat;
            close.FlatAppearance.BorderSize = 0;
            close.BackColor = Ui.BtnDark;
            close.FlatAppearance.MouseOverBackColor = Ui.BtnDarkHover;
            close.ForeColor = Color.White;
            close.Font = new Font("Segoe UI Semibold", 10F);
            close.Cursor = Cursors.Hand;
            close.DialogResult = DialogResult.OK;

            Controls.Add(flow);
            Controls.Add(close);
            AcceptButton = close;
            CancelButton = close;
            ActiveControl = close;
            ResumeLayout(false);
        }

        static void Section(FlowLayoutPanel flow, string title, string body)
        {
            Label h = new Label();
            h.Text = title;
            h.AutoSize = true;
            h.ForeColor = Color.White;
            h.Font = new Font("Segoe UI Semibold", 10.5F);
            h.Margin = new Padding(0, 10, 0, 2);
            flow.Controls.Add(h);

            Label t = new Label();
            t.Text = body;
            t.AutoSize = true;
            t.MaximumSize = new Size(320, 0);
            t.ForeColor = Ui.SubText;
            t.Margin = new Padding(0, 0, 0, 0);
            flow.Controls.Add(t);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Ui.DarkTitle(this);
        }
    }

    class OrbPanel : Panel
    {
        internal bool On;

        public OrbPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color c = On ? Ui.Green : Ui.Gray;
            Rectangle r = ClientRectangle;
            r.Inflate(-5, -5);
            using (Pen ring = new Pen(Color.FromArgb(70, c), 6f)) g.DrawEllipse(ring, r);
            Rectangle inner = r;
            inner.Inflate(-r.Width / 9, -r.Height / 9);
            using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, inner);
            Ui.DrawPower(g, inner, Color.White);
        }
    }

    static class Ui
    {
        internal static readonly Color Bg = Color.FromArgb(28, 27, 34);
        internal static readonly Color Green = Color.FromArgb(46, 184, 92);
        internal static readonly Color GreenHover = Color.FromArgb(60, 200, 106);
        internal static readonly Color Gray = Color.FromArgb(105, 105, 118);
        internal static readonly Color SubText = Color.FromArgb(165, 165, 178);
        internal static readonly Color BtnDark = Color.FromArgb(58, 57, 68);
        internal static readonly Color BtnDarkHover = Color.FromArgb(72, 71, 84);
        internal static readonly Color Link = Color.FromArgb(140, 170, 255);
        internal static readonly Color Credit = Color.FromArgb(95, 95, 108);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        internal static void DarkTitle(Form f)
        {
            try { int dark = 1; DwmSetWindowAttribute(f.Handle, 20, ref dark, 4); } catch { }
        }

        internal static void DrawPower(Graphics g, Rectangle area, Color color)
        {
            float cx = area.X + area.Width / 2f, cy = area.Y + area.Height / 2f;
            float rad = area.Width * 0.24f;
            using (Pen p = new Pen(color, Math.Max(2f, area.Width * 0.075f)))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawArc(p, cx - rad, cy - rad, 2 * rad, 2 * rad, -60, 300);
                g.DrawLine(p, cx, cy - rad * 1.3f, cx, cy - rad * 0.15f);
            }
        }

        internal static Icon MakeIcon(Color c)
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                DrawPower(g, new Rectangle(1, 1, 30, 30), Color.White);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
