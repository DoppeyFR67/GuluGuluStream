// GuluGuluStream Receiver for Windows.
// Plays the audio streamed by the GuluGuluStream Mac app on this PC's speakers (the Windows default or
// one picked in the tray menu), keeps this PC's volume in step with the Mac's volume slider, and
// sends this PC's microphone to the Mac (it shows up there as "PC Microphone") while a Mac app uses it.
//
// Written in C# 5 so it builds with the compiler that ships with Windows (see build.bat):
// no installs needed, and the .exe runs on the .NET Framework built into Windows 10/11.
//
// Command line (all optional):
//   --host <ip>        connect to this Mac instead of auto-discovering one
//   --latency <ms>     target buffer, default 40
//   --console          print the log to the console it was started from
//   --run-for <sec>    headless test: no tray icon, stream for <sec> seconds, then print stats and exit
//                      (exit code 0 = audio with signal arrived, 2 = only silence, 3 = no audio)
//   --test-tone <sec>  play a 440 Hz tone on the chosen speakers (checks the output path, no network)
//   --list-devices     print the speakers and microphones Windows has, then exit
//   --set-output <part of a name | default>   choose the speakers, then exit
//   --set-mic <part of a name | default>      choose the microphone sent to the Mac, then exit
//   --pair <code>      save the pairing code shown on the Mac (GuluGuluStream menu > Pair a PC…), then exit
//   --install-startup  create the "GuluGuluStream Receiver" Task Scheduler logon task (start at login), then exit
//   --uninstall-startup  remove that task, then exit

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("GuluGuluStream Receiver")]
[assembly: AssemblyDescription("Plays your Mac's audio on this PC")]
[assembly: AssemblyProduct("GuluGuluStream")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace GuluGuluStream
{
    // ------------------------------------------------------------------------------------
    // Program entry
    // ------------------------------------------------------------------------------------
    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int processId);

        [STAThread]
        static int Main(string[] args)
        {
            string host = null;
            int latency = -1;
            int runFor = 0;
            int testTone = 0;
            bool console = false;
            string startup = null;
            bool listDevices = false;
            string setOutput = null, setMic = null, pairCode = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--host" && i + 1 < args.Length) host = args[++i];
                else if (a == "--latency" && i + 1 < args.Length) latency = int.Parse(args[++i]);
                else if (a == "--run-for" && i + 1 < args.Length) runFor = int.Parse(args[++i]);
                else if (a == "--test-tone" && i + 1 < args.Length) testTone = int.Parse(args[++i]);
                else if (a == "--console") console = true;
                else if (a == "--install-startup" || a == "--uninstall-startup") startup = a;
                else if (a == "--list-devices") listDevices = true;
                else if (a == "--set-output" && i + 1 < args.Length) setOutput = args[++i];
                else if (a == "--set-mic" && i + 1 < args.Length) setMic = args[++i];
                else if (a == "--pair" && i + 1 < args.Length) pairCode = args[++i];
            }
            bool configure = listDevices || setOutput != null || setMic != null || pairCode != null;
            if (console || runFor > 0 || testTone > 0 || startup != null || configure)
            {
                AttachConsole(-1);
                Log.ToConsole = true;
            }

            Settings settings = Settings.Load();
            if (host != null) settings.Host = host;
            if (latency > 0) settings.LatencyMs = latency;

            Log.Info("GuluGuluStream Receiver " + Assembly.GetExecutingAssembly().GetName().Version + " on " + Environment.MachineName);

            if (startup != null)
            {
                string error = startup == "--install-startup" ? StartupTask.Enable() : StartupTask.Disable();
                Log.Info(startup.Substring(2) + ": " + (error ?? "ok") + " (task " + (StartupTask.IsEnabled() ? "present" : "absent") + ")");
                return error == null ? 0 : 1;
            }
            if (pairCode != null)
            {
                if (Pairing.Normalize(pairCode) == null)
                {
                    Log.Info("that isn't a valid pairing code: it has 16 letters and digits, like ABCD-EFGH-JKMN-PQRS");
                    return 1;
                }
                settings.PairingCode = Pairing.Normalize(pairCode);
                settings.Save();
                Log.Info("pairing code saved");
                if (!listDevices && setOutput == null && setMic == null) return 0;
            }
            if (configure) return Configure(settings, listDevices, setOutput, setMic);
            if (testTone > 0) return RunTestTone(settings, testTone);
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
            if (runFor > 0) return RunHeadless(settings, runFor);

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\GuluGuluStreamReceiver", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("GuluGuluStream Receiver is already running. Look for its icon in the notification area.",
                        "GuluGuluStream", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(settings));
            }
            return 0;
        }

        static int RunHeadless(Settings settings, int seconds)
        {
            StreamBuffer buffer = new StreamBuffer();
            buffer.TargetMs = settings.LatencyMs;
            AudioOutput output = new AudioOutput(buffer);
            output.PreferredDeviceId = settings.OutputDevice;
            Receiver receiver = new Receiver(buffer, settings.Host, settings.PairingCode);
            receiver.SyncVolume = settings.SyncVolume;
            receiver.RemoteVolume += output.ApplyRemoteVolume;
            output.LocalVolumeChanged += receiver.SendVolume;
            MicCapture mic = new MicCapture(receiver);
            mic.PreferredDeviceId = settings.MicDevice;
            mic.Muted = settings.MicMuted;
            output.Start();
            receiver.Start();
            mic.Start();
            DateTime end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end)
            {
                Thread.Sleep(1000);
                Log.Info(Status.Describe(receiver, buffer, output, mic));
            }
            mic.Stop();
            receiver.Stop();
            output.Stop();
            Log.Info(string.Format("RESULT packets={0} lost={1} late={2} underruns={3} skips={4} peak={5:0.0000} device=\"{6}\" {7}Hz volume={8:0.00} mic_packets={9} mic_peak={10:0.0000} mic=\"{11}\"",
                buffer.Packets, buffer.Lost, buffer.Late, buffer.Underruns, buffer.Skips, buffer.MaxPeak, output.DeviceName, output.DeviceRate,
                output.Volume, mic.PacketsSent, mic.MaxPeak, mic.DeviceName));
            if (buffer.Packets == 0) return 3;
            return buffer.MaxPeak > 0.0001 ? 0 : 2;
        }

        static int Configure(Settings settings, bool list, string setOutput, string setMic)
        {
            if (setOutput != null && !Choose(Devices.Render, setOutput, ref settings.OutputDevice, ref settings.OutputDeviceName)) return 1;
            if (setMic != null && !Choose(Devices.Capture, setMic, ref settings.MicDevice, ref settings.MicDeviceName)) return 1;
            if (setOutput != null || setMic != null) settings.Save();
            if (list || setOutput != null || setMic != null)
            {
                Log.Info("speakers (chosen: " + (settings.OutputDeviceName ?? "Windows default") + "):");
                foreach (DeviceInfo d in Devices.List(Devices.Render)) Log.Info("  " + d.Name + "   [" + d.Id + "]");
                Log.Info("microphones (sent to the Mac: " + (settings.MicDeviceName ?? "Windows default") + "):");
                foreach (DeviceInfo d in Devices.List(Devices.Capture)) Log.Info("  " + d.Name + "   [" + d.Id + "]");
            }
            return 0;
        }

        static bool Choose(int flow, string text, ref string id, ref string name)
        {
            if (text.ToLowerInvariant() == "default") { id = null; name = null; return true; }
            DeviceInfo d = Devices.FindByName(flow, text);
            if (d == null)
            {
                Log.Info("no " + (flow == Devices.Render ? "speakers" : "microphone") + " matching \"" + text + "\"");
                return false;
            }
            id = d.Id;
            name = d.Name;
            Log.Info((flow == Devices.Render ? "speakers" : "microphone") + " set to \"" + d.Name + "\"");
            return true;
        }

        static int RunTestTone(Settings settings, int seconds)
        {
            ToneSource tone = new ToneSource();
            AudioOutput output = new AudioOutput(tone);
            output.PreferredDeviceId = settings.OutputDevice;
            output.Start();
            Thread.Sleep(seconds * 1000);
            output.Stop();
            Log.Info(string.Format("test tone done on \"{0}\" ({1} Hz, {2} ch), error: {3}",
                output.DeviceName, output.DeviceRate, output.DeviceChannels, output.LastError ?? "none"));
            return output.LastError == null ? 0 : 1;
        }
    }

    // ------------------------------------------------------------------------------------
    // Settings (%APPDATA%\GuluGuluStream\receiver.ini) and log (%APPDATA%\GuluGuluStream\receiver.log)
    // ------------------------------------------------------------------------------------
    class Settings
    {
        public string Host;          // null = auto-discover
        public int LatencyMs = 40;
        public bool Muted;
        public string OutputDevice, OutputDeviceName;   // null = Windows default speakers
        public string MicDevice, MicDeviceName;         // null = Windows default microphone
        public bool MicMuted;
        public bool SyncVolume = true;
        public string PairingCode;                      // from the Mac's "Pair a PC…"; null = not paired

        public static string Folder
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GuluGuluStream");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        static string FilePath { get { return Path.Combine(Folder, "receiver.ini"); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (string line in File.ReadAllLines(FilePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                        string value = line.Substring(eq + 1).Trim();
                        if (key == "host") s.Host = value.Length > 0 ? value : null;
                        else if (key == "latencyms") { int v; if (int.TryParse(value, out v) && v >= 10 && v <= 1000) s.LatencyMs = v; }
                        else if (key == "muted") s.Muted = Flag(value);
                        else if (key == "outputdevice") s.OutputDevice = value.Length > 0 ? value : null;
                        else if (key == "outputdevicename") s.OutputDeviceName = value.Length > 0 ? value : null;
                        else if (key == "micdevice") s.MicDevice = value.Length > 0 ? value : null;
                        else if (key == "micdevicename") s.MicDeviceName = value.Length > 0 ? value : null;
                        else if (key == "micmuted") s.MicMuted = Flag(value);
                        else if (key == "syncvolume") s.SyncVolume = Flag(value);
                        else if (key == "pairingcode") s.PairingCode = Pairing.Normalize(value);
                    }
                }
            }
            catch (Exception e) { Log.Info("settings load failed: " + e.Message); }
            return s;
        }

        static bool Flag(string value) { return value == "1" || value.ToLowerInvariant() == "true"; }

        public void Save()
        {
            try
            {
                File.WriteAllLines(FilePath, new string[] {
                    "host=" + (Host ?? ""),
                    "latencyMs=" + LatencyMs,
                    "muted=" + (Muted ? "1" : "0"),
                    "outputDevice=" + (OutputDevice ?? ""),
                    "outputDeviceName=" + (OutputDeviceName ?? ""),
                    "micDevice=" + (MicDevice ?? ""),
                    "micDeviceName=" + (MicDeviceName ?? ""),
                    "micMuted=" + (MicMuted ? "1" : "0"),
                    "syncVolume=" + (SyncVolume ? "1" : "0"),
                    "pairingCode=" + (PairingCode ?? "")
                });
            }
            catch (Exception e) { Log.Info("settings save failed: " + e.Message); }
        }
    }

    // Disk use is capped: when receiver.log passes 512 KB it becomes receiver.old.log (replacing the
    // previous one), so the two files together never exceed about 1 MB, however long the app runs.
    // A message identical to one written in the last minute is counted instead of written again.
    static class Log
    {
        public static bool ToConsole;
        const long MaxBytes = 512 * 1024;
        static readonly object sync = new object();
        static readonly Dictionary<string, DateTime> lastWritten = new Dictionary<string, DateTime>();
        static readonly Dictionary<string, int> suppressed = new Dictionary<string, int>();
        public static string FilePath { get { return Path.Combine(Settings.Folder, "receiver.log"); } }
        static string OldFilePath { get { return Path.Combine(Settings.Folder, "receiver.old.log"); } }

        public static void Info(string message)
        {
            DateTime now = DateTime.Now;
            lock (sync)
            {
                DateTime last;
                if (lastWritten.TryGetValue(message, out last) && (now - last).TotalSeconds < 60)
                {
                    int n;
                    suppressed.TryGetValue(message, out n);
                    suppressed[message] = n + 1;
                    return;
                }
                int skipped;
                if (suppressed.TryGetValue(message, out skipped)) suppressed.Remove(message);
                if (lastWritten.Count > 200) { lastWritten.Clear(); suppressed.Clear(); }
                lastWritten[message] = now;

                string line = now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message +
                    (skipped > 0 ? " (+" + skipped + " identical in the last minute)" : "");
                try
                {
                    FileInfo fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length >= MaxBytes)
                    {
                        if (File.Exists(OldFilePath)) File.Delete(OldFilePath);
                        File.Move(FilePath, OldFilePath);
                    }
                    File.AppendAllText(FilePath, line + Environment.NewLine);
                }
                catch { }
                if (ToConsole) { try { Console.WriteLine(line); } catch { } }
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // Network: discovery, keepalive, audio packets (protocol described in README.md)
    // ------------------------------------------------------------------------------------
    // Pairing: the Mac shows a code (Pair a PC… in its menu) that is typed here once. Both sides turn it into
    // the same key. Every packet after discovery is signed with a per-connection key derived from it, so only
    // the paired Mac gets this PC's microphone or can change volume or speakers, and only it is played.
    static class Pairing
    {
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";   // Crockford base32: no I, L, O, U

        // Upper-case without separators; O reads as 0 and I/L as 1. Null unless it is 16 valid characters.
        public static string Normalize(string code)
        {
            if (code == null) return null;
            StringBuilder sb = new StringBuilder();
            foreach (char ch in code.ToUpperInvariant())
            {
                char c = ch == 'O' ? '0' : (ch == 'I' || ch == 'L') ? '1' : ch;
                if (Alphabet.IndexOf(c) >= 0) sb.Append(c);
                else if (c == ' ' || c == '-' || c == '_' || c == '.') continue;
                else return null;
            }
            return sb.Length == 16 ? sb.ToString() : null;
        }

        public static byte[] Key(string code)
        {
            string n = Normalize(code);
            if (n == null) return null;
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(Encoding.UTF8.GetBytes("AudioStream pairing v2:" + n));
        }

        public static byte[] Nonce()
        {
            byte[] b = new byte[16];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }

        // The key for one connection: both computers contribute a fresh nonce, so old packets can't be replayed.
        public static byte[] SessionKey(byte[] pairingKey, byte[] pcNonce, byte[] macNonce)
        {
            byte[] label = Encoding.ASCII.GetBytes("session");
            byte[] message = new byte[label.Length + 32];
            Buffer.BlockCopy(label, 0, message, 0, label.Length);
            Buffer.BlockCopy(pcNonce, 0, message, label.Length, 16);
            Buffer.BlockCopy(macNonce, 0, message, label.Length + 16, 16);
            using (HMACSHA256 h = new HMACSHA256(pairingKey)) return h.ComputeHash(message);
        }

        // [header + body][counter u32 LE][first 16 bytes of HMAC-SHA256(key, header + body + counter)]
        public static byte[] Seal(HMACSHA256 mac, byte[] packet, int length, uint counter)
        {
            byte[] result = new byte[length + 20];
            Buffer.BlockCopy(packet, 0, result, 0, length);
            result[length] = (byte)counter; result[length + 1] = (byte)(counter >> 8);
            result[length + 2] = (byte)(counter >> 16); result[length + 3] = (byte)(counter >> 24);
            byte[] tag = mac.ComputeHash(result, 0, length + 4);
            Buffer.BlockCopy(tag, 0, result, length + 4, 16);
            return result;
        }

        // Checks the signature: returns the length of header + body (or -1 if forged) and the sender's counter.
        public static int Open(HMACSHA256 mac, byte[] d, int n, out uint counter)
        {
            counter = 0;
            if (n < 8 + 20) return -1;
            int signedLength = n - 16;
            byte[] tag = mac.ComputeHash(d, 0, signedLength);
            int difference = 0;
            for (int i = 0; i < 16; i++) difference |= tag[i] ^ d[signedLength + i];
            if (difference != 0) return -1;
            counter = BitConverter.ToUInt32(d, signedLength - 4);
            return signedLength - 4;
        }

        public static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }

    class Receiver
    {
        public const int Port = 47800;
        const byte Version = 2;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("ASTR");
        const byte TypeDiscover = 0x01, TypeAnnounce = 0x02, TypeSubscribe = 0x03, TypeBye = 0x04, TypeAck = 0x05,
            TypeVolume = 0x06, TypeSpeakers = 0x07, TypeChooseSpeakers = 0x08, TypeAudio = 0x10;

        readonly StreamBuffer buffer;
        readonly string fixedHost;
        readonly byte[] pairingKey;      // null = not paired yet
        Socket socket;
        Thread thread;
        volatile bool running;

        // Connection keys. pcNonce is ours for this connection; macNonce arrives with the Mac's ack.
        readonly object sendLock = new object();
        byte[] pcNonce = Pairing.Nonce();
        byte[] macNonce;                 // network thread only
        HMACSHA256 recvMac;              // network thread only
        HMACSHA256 sendMac;              // guarded by sendLock
        uint sendCounter;                // guarded by sendLock
        uint lastControlCounter;         // network thread only

        // A Mac that announced itself but never answered our hello: most likely a different pairing code.
        string helloTarget, helloTargetName;
        DateTime firstHelloAt;
        public volatile string MismatchMacName;

        // Current sender (written by the network thread, read by the UI).
        volatile IPEndPoint sender;
        public volatile string SenderName;
        public volatile string SenderAddress;
        public volatile bool SenderStreaming;
        DateTime lastHeard = DateTime.MinValue;
        DateTime lastAudio = DateTime.MinValue;
        public bool Paired { get { return pairingKey != null; } }
        public bool Connected { get { return sender != null; } }
        public bool ReceivingAudio { get { return sender != null && (DateTime.UtcNow - lastAudio).TotalSeconds < 1.5; } }
        public event Action ConnectionChanged;

        // True while an app on the Mac is recording from "PC Microphone".
        public volatile bool MicWanted;

        // Volume sync. The PC's volume is sent when the Mac connects or starts streaming (so the PC's
        // level wins, and switching to headphones can't suddenly be loud), and whenever it changes here.
        public volatile bool SyncVolume = true;
        public event Action<float, bool> RemoteVolume;     // the Mac's slider moved
        volatile float localVolume = -1;
        volatile bool localMute;

        // The Mac's menu picked speakers on this PC (name, "" = Windows default). Raised on the network thread.
        public event Action<string> SpeakersRequested;

        public Receiver(StreamBuffer buffer, string fixedHost, string pairingCode)
        {
            this.buffer = buffer;
            this.fixedHost = string.IsNullOrEmpty(fixedHost) ? null : fixedHost.Trim();
            pairingKey = Pairing.Key(pairingCode);
        }

        public void Start()
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.EnableBroadcast = true;
            socket.ReceiveBufferSize = 1 << 20;
            // Without this, an ICMP "port unreachable" (Mac app not running) makes the next receive throw.
            const int SIO_UDP_CONNRESET = -1744830452;
            try { socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            socket.ReceiveTimeout = 250;
            running = true;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "GuluGuluStream network";
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
            Log.Info("network: local port " + ((IPEndPoint)socket.LocalEndPoint).Port +
                (fixedHost != null ? ", Mac fixed at " + fixedHost : ", auto-discovering the Mac") +
                (pairingKey == null ? ", NOT PAIRED (Pair with Mac…)" : ""));
        }

        public void Stop()
        {
            running = false;
            if (thread != null) thread.Join(2000);
            SendSealed(Header(TypeBye), 8);
            try { socket.Close(); } catch { }
        }

        public static byte[] Header(byte type)
        {
            return new byte[] { Magic[0], Magic[1], Magic[2], Magic[3], type, Version, 0, 0 };
        }

        void Run()
        {
            byte[] data = new byte[4096];
            DateTime nextControl = DateTime.MinValue;
            while (running)
            {
                DateTime now = DateTime.UtcNow;
                if (now >= nextControl)
                {
                    SendControl(now);
                    nextControl = now.AddMilliseconds(sender == null ? 1500 : 1000);
                }

                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = socket.ReceiveFrom(data, ref from); }
                catch (SocketException e)
                {
                    if (e.SocketErrorCode != SocketError.TimedOut && e.SocketErrorCode != SocketError.ConnectionReset)
                    {
                        Log.Info("network receive error: " + e.SocketErrorCode);
                        Thread.Sleep(200);
                    }
                    continue;
                }
                catch (ObjectDisposedException) { break; }
                if (n < 8 || data[0] != Magic[0] || data[1] != Magic[1] || data[2] != Magic[2] || data[3] != Magic[3]) continue;
                Handle(data, n, (IPEndPoint)from);
            }
        }

        void SendControl(DateTime now)
        {
            try
            {
                if (sender != null && (now - lastHeard).TotalSeconds > 5)
                {
                    Log.Info("lost contact with " + SenderName + " (" + SenderAddress + ")");
                    SetSender(null, null, false);
                }
                if (sender != null) SendKeepalive();
                else
                {
                    if (helloTarget != null && (now - firstHelloAt).TotalSeconds > 4 && MismatchMacName == null)
                    {
                        MismatchMacName = helloTargetName;
                        Log.Info("found Mac \"" + helloTargetName + "\" at " + helloTarget + ", but it doesn't answer: the pairing code doesn't match");
                    }
                    byte[] discover = Header(TypeDiscover);
                    foreach (IPAddress target in DiscoveryTargets())
                    {
                        try { socket.SendTo(discover, new IPEndPoint(target, Port)); } catch { }
                    }
                }
            }
            catch (Exception e) { Log.Info("network send error: " + e.Message); }
        }

        List<IPAddress> DiscoveryTargets()
        {
            List<IPAddress> list = new List<IPAddress>();
            if (fixedHost != null)
            {
                IPAddress ip;
                if (IPAddress.TryParse(fixedHost, out ip)) list.Add(ip);
                else
                {
                    try
                    {
                        foreach (IPAddress a in Dns.GetHostAddresses(fixedHost))
                            if (a.AddressFamily == AddressFamily.InterNetwork) { list.Add(a); break; }
                    }
                    catch { }
                }
                return list;
            }
            list.Add(IPAddress.Broadcast);
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        if (mask[0] == 255 && mask[1] == 255 && mask[2] == 255 && mask[3] >= 254) continue; // /31, /32 (VPN)
                        if (ip[0] == 169 && ip[1] == 254) continue;                                            // link-local
                        byte[] b = new byte[4];
                        for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                        IPAddress bcast = new IPAddress(b);
                        if (!list.Contains(bcast)) list.Add(bcast);
                    }
                }
            }
            catch { }
            return list;
        }

        void Handle(byte[] d, int n, IPEndPoint from)
        {
            byte type = d[4];
            if (type == TypeAnnounce)
            {
                // "A Mac is here" (unsigned). Say hello, signed with the pairing key; only the paired Mac answers.
                if (pairingKey == null) return;
                string name = n > 8 ? Encoding.UTF8.GetString(d, 8, n - 8) : from.Address.ToString();
                IPEndPoint current = sender;
                if (current == null)
                {
                    if (fixedHost == null || DiscoveryTargets().Contains(from.Address)) SendHello(from, name);
                }
                else if (from.Equals(current)) SendHello(from, name);   // the Mac forgot us (it restarted): connect again
                return;
            }
            if (d[5] != Version) return;
            if (type == TypeAck) { HandleAck(d, n, from); return; }

            IPEndPoint s = sender;
            if (s == null || !from.Equals(s) || recvMac == null) return;
            uint counter;
            int length = Pairing.Open(recvMac, d, n, out counter);
            if (length < 0) return;                                     // not signed by the paired Mac
            if (type != TypeAudio)
            {
                if (counter <= lastControlCounter) return;              // a replayed packet
                lastControlCounter = counter;
            }
            DateTime now = DateTime.UtcNow;
            lastHeard = now;
            if (type == TypeAudio && length >= 20)
            {
                uint seq = BitConverter.ToUInt32(d, 8);
                int rate = (int)BitConverter.ToUInt32(d, 12);
                int channels = d[16];
                int bits = d[17];
                int frames = BitConverter.ToUInt16(d, 18);
                if (channels != 2 || bits != 16 || rate < 8000 || rate > 384000 || 20 + frames * 4 > length) return;
                lastAudio = now;
                buffer.Push(seq, rate, d, 20, frames);
            }
            else if (type == TypeChooseSpeakers)
            {
                Action<string> handler = SpeakersRequested;
                if (handler != null) handler(Encoding.UTF8.GetString(d, 8, length - 8));
            }
            else if (type == TypeVolume && length >= 13)
            {
                float value = BitConverter.ToSingle(d, 8);
                bool muted = d[12] != 0;
                Action<float, bool> handler = RemoteVolume;
                if (SyncVolume && handler != null && !float.IsNaN(value) && value >= 0 && value <= 1) handler(value, muted);
            }
        }

        // Ack body: flags u8 (bit 0 streaming, bit 1 mic wanted), the Mac's nonce (16 bytes), the Mac's name.
        // Signed with the connection key, which needs both nonces and the pairing key: a valid ack proves the
        // Mac is the paired one.
        void HandleAck(byte[] d, int n, IPEndPoint from)
        {
            if (pairingKey == null || n < 25 + 20) return;
            IPEndPoint current = sender;
            if (current != null && !from.Equals(current)) return;
            if (current == null && fixedHost != null && !DiscoveryTargets().Contains(from.Address)) return;
            byte[] nonce = new byte[16];
            Buffer.BlockCopy(d, 9, nonce, 0, 16);
            bool sameSession = current != null && recvMac != null && Pairing.Same(nonce, macNonce);
            HMACSHA256 mac = sameSession ? recvMac : new HMACSHA256(Pairing.SessionKey(pairingKey, pcNonce, nonce));
            uint counter;
            int length = Pairing.Open(mac, d, n, out counter);
            if (length < 0)
            {
                if (!sameSession) mac.Dispose();
                return;
            }
            if (sameSession && counter <= lastControlCounter) return;   // a replayed ack
            lastControlCounter = counter;
            bool streaming = (d[8] & 1) != 0;
            string name = length > 25 ? Encoding.UTF8.GetString(d, 25, length - 25) : from.Address.ToString();
            lastHeard = DateTime.UtcNow;
            MicWanted = (d[8] & 2) != 0;

            if (!sameSession)
            {
                // A new connection (first contact, or the Mac restarted).
                if (recvMac != null) recvMac.Dispose();
                recvMac = mac;
                macNonce = nonce;
                lock (sendLock)
                {
                    if (sendMac != null) sendMac.Dispose();
                    sendMac = new HMACSHA256(Pairing.SessionKey(pairingKey, pcNonce, nonce));
                    sendCounter = 0;
                }
                helloTarget = null;
                MismatchMacName = null;
                Log.Info((current == null ? "connected to Mac \"" : "reconnected to Mac \"") + name + "\" at " + from);
                if (current == null || streaming != SenderStreaming || name != SenderName) SetSender(from, name, streaming);
                SendKeepalive();     // proves we know the key: the Mac starts streaming to us now
                AnnounceVolume();
                return;
            }
            if (streaming != SenderStreaming || name != SenderName)
            {
                bool started = streaming && !SenderStreaming;
                Log.Info("Mac \"" + name + "\" is " + (streaming ? "streaming" : "paused"));
                SetSender(from, name, streaming);
                if (started) AnnounceVolume();
            }
        }

        // Subscribe body: mode u8 (0 = hello, signed with the pairing key; 1 = keepalive, signed with the
        // connection key), our nonce (16 bytes), this PC's name.
        byte[] Subscribe(byte mode)
        {
            byte[] name = Encoding.UTF8.GetBytes(Environment.MachineName);
            byte[] packet = new byte[25 + name.Length];
            Buffer.BlockCopy(Header(TypeSubscribe), 0, packet, 0, 8);
            packet[8] = mode;
            Buffer.BlockCopy(pcNonce, 0, packet, 9, 16);
            Buffer.BlockCopy(name, 0, packet, 25, name.Length);
            return packet;
        }

        void SendHello(IPEndPoint target, string name)
        {
            string key = target.ToString();
            if (helloTarget != key) { helloTarget = key; helloTargetName = name; firstHelloAt = DateTime.UtcNow; }
            byte[] packet = Subscribe(0);
            using (HMACSHA256 mac = new HMACSHA256(pairingKey))
            {
                try { socket.SendTo(Pairing.Seal(mac, packet, packet.Length, 0), target); } catch { }
            }
        }

        void SendKeepalive()
        {
            byte[] packet = Subscribe(1);
            SendSealed(packet, packet.Length);
        }

        // Signs a packet with the connection key and sends it to the Mac. Callable from any thread.
        bool SendSealed(byte[] packet, int length)
        {
            IPEndPoint target = sender;
            if (target == null) return false;
            lock (sendLock)
            {
                if (sendMac == null) return false;
                // Sent inside the lock so control packets leave in counter order (the Mac drops older counters).
                try { socket.SendTo(Pairing.Seal(sendMac, packet, length, ++sendCounter), target); return true; }
                catch { return false; }
            }
        }

        void SetSender(IPEndPoint ep, string name, bool streaming)
        {
            sender = ep;
            SenderName = name;
            SenderAddress = ep == null ? null : ep.Address.ToString();
            SenderStreaming = streaming;
            if (ep == null)
            {
                buffer.Clear();
                MicWanted = false;
                // Forget the connection; the next one uses a fresh nonce.
                if (recvMac != null) { recvMac.Dispose(); recvMac = null; }
                lock (sendLock)
                {
                    if (sendMac != null) { sendMac.Dispose(); sendMac = null; }
                }
                macNonce = null;
                pcNonce = Pairing.Nonce();
                helloTarget = null;
            }
            Action handler = ConnectionChanged;
            if (handler != null) handler();
        }

        // This PC's volume changed (or is known for the first time): tell the Mac.
        public void SendVolume(float value, bool muted)
        {
            localVolume = value;
            localMute = muted;
            AnnounceVolume();
        }

        void AnnounceVolume()
        {
            float value = localVolume;
            if (!SyncVolume || value < 0) return;
            byte[] packet = new byte[13];
            Buffer.BlockCopy(Header(TypeVolume), 0, packet, 0, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(value), 0, packet, 8, 4);
            packet[12] = (byte)(localMute ? 1 : 0);
            SendSealed(packet, packet.Length);
        }

        // Tells the Mac which speakers this PC has (packet 0x07, built by TrayApp.BuildSpeakerList).
        public void SendSpeakers(byte[] payload)
        {
            byte[] packet = new byte[8 + payload.Length];
            Buffer.BlockCopy(Header(TypeSpeakers), 0, packet, 0, 8);
            Buffer.BlockCopy(payload, 0, packet, 8, payload.Length);
            SendSealed(packet, packet.Length);
        }

        public bool SendMic(byte[] packet, int length)
        {
            return SendSealed(packet, length);
        }
    }

    // ------------------------------------------------------------------------------------
    // Jitter buffer + clock-drift-compensating resampler
    // ------------------------------------------------------------------------------------
    interface IAudioSource
    {
        // Fill `output` with `frames` interleaved stereo float frames at `outputRate`.
        void Read(float[] output, int frames, int outputRate);
    }

    class StreamBuffer : IAudioSource
    {
        const int Capacity = 1 << 17;   // frames (~2.7 s at 48 kHz)
        const int Mask = Capacity - 1;
        const int Half = 32;            // sinc half-width (64 taps)
        const int Phases = 512;

        readonly float[] ring = new float[Capacity * 2];
        readonly object sync = new object();
        long writeFrame;                // absolute index of the next frame to write
        double readPos;                 // absolute fractional read position
        bool playing;                   // false while (re)filling to the target
        bool haveSeq;
        uint expectedSeq;
        int lateRun;
        int sourceRate;
        double avgFill;
        int overFrames;                 // how long the buffer has been well above the target

        // Network hiccups (typically the Mac's Wi-Fi scanning for networks, which pauses its radio for up to
        // ~100 ms at a time over a few seconds): after the buffer runs dry, hold a bigger margin for a while so
        // the rest of the hiccup is inaudible, then shrink it back slowly by playing up to 0.3% faster (the same
        // range the clock-drift correction always uses, too small to hear).
        const double HiccupMarginMs = 150;
        const double HiccupHoldSeconds = 20;
        const double ShrinkMsPerSecond = 2;
        double boostMs;                 // extra margin: the target is max(TargetMs, boostMs); 0 = none
        double holdFrames;              // output frames left before the margin starts shrinking
        bool pendingHiccup;             // ran dry; if audio is back within a second it was a hiccup
        long framesSinceDry;
        public long Hiccups;
        public double TargetNowMs;

        float[] table;                  // [Phases + 1][2 * Half]
        int tableSrc, tableDst;

        public volatile int TargetMs = 40;
        public volatile bool Muted;

        // Stats (read by the UI without locking; approximate is fine)
        public long Packets, Lost, Late, Underruns, Skips;
        public double FillMs, Ratio = 1;
        public int SourceRate { get { return sourceRate; } }
        public float Peak;              // recent peak, decays
        public float MaxPeak;           // highest peak ever seen

        public void Clear()
        {
            lock (sync)
            {
                writeFrame = 0; readPos = 0; playing = false; haveSeq = false;
                FillMs = 0;
                boostMs = 0; holdFrames = 0; pendingHiccup = false;
            }
        }

        public void Push(uint seq, int rate, byte[] data, int offset, int frames)
        {
            lock (sync)
            {
                if (rate != sourceRate)
                {
                    Log.Info("stream format: " + rate + " Hz stereo");
                    sourceRate = rate;
                    writeFrame = 0; readPos = 0; playing = false; haveSeq = false;
                }
                if (haveSeq)
                {
                    int diff = (int)(seq - expectedSeq);
                    if (diff < 0 && diff > -2000 && ++lateRun < 20) { Late++; return; }   // duplicate / reordered
                    if (diff > 0 && diff <= 50)
                    {
                        // Lost packets: keep timing by inserting silence of the same length.
                        Lost += diff;
                        for (int i = 0; i < diff * frames; i++)
                        {
                            int w = (int)(writeFrame & Mask) * 2;
                            ring[w] = 0; ring[w + 1] = 0;
                            writeFrame++;
                        }
                    }
                    // Bigger jumps: sender restarted or a long outage; just continue.
                }
                expectedSeq = seq + 1;
                haveSeq = true;
                lateRun = 0;
                Packets++;

                float peak = Peak;
                for (int i = 0; i < frames; i++)
                {
                    int p = offset + i * 4;
                    float l = (short)(data[p] | (data[p + 1] << 8)) / 32768f;
                    float r = (short)(data[p + 2] | (data[p + 3] << 8)) / 32768f;
                    int w = (int)(writeFrame & Mask) * 2;
                    ring[w] = l; ring[w + 1] = r;
                    writeFrame++;
                    float a = Math.Max(Math.Abs(l), Math.Abs(r));
                    if (a > peak) peak = a;
                }
                Peak = peak;
                if (peak > MaxPeak) MaxPeak = peak;

                // Never let the writer lap the reader.
                if (writeFrame - (long)readPos > Capacity - 8192)
                {
                    readPos = writeFrame - TargetFrames();
                    Skips++;
                }
            }
        }

        double TargetFrames() { return Math.Max(256, Math.Max(TargetMs, boostMs) * sourceRate / 1000.0); }

        public void Read(float[] output, int frames, int outputRate)
        {
            lock (sync)
            {
                Peak *= 0.97f;
                int o = 0;
                if (sourceRate == 0) { Array.Clear(output, 0, frames * 2); return; }
                if (table == null || tableSrc != sourceRate || tableDst != outputRate) BuildTable(sourceRate, outputRate);

                if (boostMs > 0)
                {
                    if (holdFrames > 0) holdFrames -= frames;
                    else
                    {
                        boostMs -= ShrinkMsPerSecond * frames / outputRate;
                        if (boostMs <= TargetMs) boostMs = 0;
                    }
                }
                double target = TargetFrames();
                TargetNowMs = target * 1000.0 / sourceRate;
                double fill = writeFrame - readPos;
                FillMs = fill * 1000.0 / sourceRate;

                if (!playing)
                {
                    if (pendingHiccup)
                    {
                        framesSinceDry += frames;
                        if (fill >= target + Half)
                        {
                            // Audio is flowing again. Back within a second: a network hiccup, so keep a bigger
                            // margin for a while. Later (the Mac paused or restarted): just carry on as before.
                            pendingHiccup = false;
                            if (framesSinceDry < outputRate && TargetMs < HiccupMarginMs)
                            {
                                boostMs = HiccupMarginMs;
                                holdFrames = HiccupHoldSeconds * outputRate;
                                Hiccups++;
                                target = TargetFrames();
                                TargetNowMs = target * 1000.0 / sourceRate;
                            }
                        }
                    }
                    if (fill >= target + Half)
                    {
                        playing = true;
                        readPos = writeFrame - target;   // start exactly at the target delay
                        avgFill = target;
                    }
                    else { Array.Clear(output, 0, frames * 2); return; }
                }

                // Way behind (e.g. a burst after a network hiccup): jump forward to the target delay.
                double maxFill = target + Math.Max(target, 0.12 * sourceRate);
                if (fill > maxFill)
                {
                    readPos = writeFrame - target;
                    avgFill = target;
                    Skips++;
                    fill = target;
                }

                // Still well above the target half a second later: packets that the network held back
                // (e.g. while the Mac's Wi-Fi scans for networks) arrived in a burst. Drop the backlog now;
                // the drift control below could only drain it at 0.3%, i.e. over tens of seconds.
                double slack = Math.Max(0.025 * sourceRate, 0.5 * target);
                if (fill > target + slack)
                {
                    overFrames += frames;
                    if (overFrames > outputRate / 2)
                    {
                        readPos = writeFrame - target;
                        avgFill = target;
                        Skips++;
                        fill = target;
                        overFrames = 0;
                    }
                }
                else overFrames = 0;

                // Clock drift: nudge the resampling ratio (at most +/-0.3%) to hold the buffer at the target.
                avgFill += (fill - avgFill) * 0.01;
                double err = (avgFill - target) / target;
                double gain = boostMs > 0 ? 0.02 : 0.002;   // follow a shrinking margin closely
                double adjust = Math.Max(-0.003, Math.Min(0.003, err * gain));
                double step = (double)sourceRate / outputRate * (1 + adjust);
                Ratio = 1 + adjust;

                bool muted = Muted;
                float[] t = table;
                const int taps = 2 * Half;
                for (; o < frames; o++)
                {
                    long i0 = (long)Math.Floor(readPos);
                    if (i0 + Half >= writeFrame)
                    {
                        // Ran dry: output silence and refill to the target before resuming.
                        playing = false;
                        Underruns++;
                        pendingHiccup = true;
                        framesSinceDry = 0;
                        break;
                    }
                    double frac = readPos - i0;
                    double ph = frac * Phases;
                    int p = (int)ph;
                    float a = (float)(ph - p);
                    int t0 = p * taps, t1 = t0 + taps;
                    float l = 0, r = 0;
                    long start = i0 - Half + 1;
                    for (int k = 0; k < taps; k++)
                    {
                        float c = t[t0 + k] + (t[t1 + k] - t[t0 + k]) * a;
                        int idx = (int)((start + k) & Mask) * 2;
                        l += ring[idx] * c;
                        r += ring[idx + 1] * c;
                    }
                    if (muted) { l = 0; r = 0; }
                    output[2 * o] = l;
                    output[2 * o + 1] = r;
                    readPos += step;
                }
                if (o < frames) Array.Clear(output, o * 2, (frames - o) * 2);
            }
        }

        // Windowed-sinc interpolation table. Each phase is normalised to unity DC gain.
        void BuildTable(int src, int dst)
        {
            const int taps = 2 * Half;
            double cutoff = Math.Min(1.0, (double)dst / src) * 0.96;
            float[] t = new float[(Phases + 1) * taps];
            for (int p = 0; p <= Phases; p++)
            {
                double frac = (double)p / Phases;
                double sum = 0;
                for (int k = 0; k < taps; k++)
                {
                    double x = (k - Half + 1) - frac;     // distance in source samples
                    double sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * cutoff * x) / (Math.PI * cutoff * x);
                    double wx = x / Half;
                    double w = Math.Abs(wx) >= 1 ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * wx) + 0.08 * Math.Cos(2 * Math.PI * wx);
                    double v = cutoff * sinc * w;
                    t[p * taps + k] = (float)v;
                    sum += v;
                }
                for (int k = 0; k < taps; k++) t[p * taps + k] = (float)(t[p * taps + k] / sum);
            }
            table = t;
            tableSrc = src;
            tableDst = dst;
            Log.Info("resampler: " + src + " Hz -> " + dst + " Hz");
        }
    }

    class ToneSource : IAudioSource
    {
        double phase;
        public void Read(float[] output, int frames, int outputRate)
        {
            for (int i = 0; i < frames; i++)
            {
                float v = (float)(0.2 * Math.Sin(phase));
                phase += 2 * Math.PI * 440 / outputRate;
                if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
                output[2 * i] = v;
                output[2 * i + 1] = v;
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // Audio devices: list them, and pick the chosen one if it's connected (else the default)
    // ------------------------------------------------------------------------------------
    class DeviceInfo
    {
        public string Id;
        public string Name;
    }

    static class Devices
    {
        public const int Render = 0, Capture = 1;

        public static List<DeviceInfo> List(int flow)
        {
            List<DeviceInfo> list = new List<DeviceInfo>();
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDeviceCollection collection = null;
            try
            {
                enumerator.EnumAudioEndpoints(flow, 1 /*DEVICE_STATE_ACTIVE*/, out collection);
                uint count;
                collection.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice device;
                    collection.Item(i, out device);
                    DeviceInfo info = new DeviceInfo();
                    info.Id = Id(device);
                    info.Name = FriendlyName(device);
                    Marshal.ReleaseComObject(device);
                    list.Add(info);
                }
            }
            catch (Exception e) { Log.Info("listing audio devices failed: " + e.Message); }
            finally
            {
                if (collection != null) Marshal.ReleaseComObject(collection);
                Marshal.ReleaseComObject(enumerator);
            }
            return list;
        }

        public static DeviceInfo FindByName(int flow, string text)
        {
            foreach (DeviceInfo d in List(flow))
                if (d.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) return d;
            return null;
        }

        // The preferred device if it is connected, otherwise the Windows default device.
        public static IMMDevice Resolve(IMMDeviceEnumerator enumerator, int flow, string preferredId)
        {
            if (!string.IsNullOrEmpty(preferredId))
            {
                try
                {
                    IMMDevice device;
                    enumerator.GetDevice(preferredId, out device);
                    int state;
                    device.GetState(out state);
                    if (state == 1 /*ACTIVE*/) return device;
                    Marshal.ReleaseComObject(device);
                }
                catch { }
            }
            IMMDevice fallback;
            enumerator.GetDefaultAudioEndpoint(flow, 1 /*eMultimedia*/, out fallback);
            return fallback;
        }

        public static string Id(IMMDevice device)
        {
            string id;
            device.GetId(out id);
            return id;
        }

        public static string FriendlyName(IMMDevice device)
        {
            IPropertyStore store = null;
            try
            {
                device.OpenPropertyStore(0 /*STGM_READ*/, out store);
                PropertyKey key = new PropertyKey();
                key.fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
                key.pid = 14; // PKEY_Device_FriendlyName
                PropVariant value;
                store.GetValue(ref key, out value);
                string name = value.vt == 31 /*VT_LPWSTR*/ ? Marshal.PtrToStringUni(value.pointerValue) : "audio device";
                PropVariantClear(ref value);
                return name;
            }
            catch { return "audio device"; }
            finally { if (store != null) Marshal.ReleaseComObject(store); }
        }

        // Reads a WASAPI mix format: returns channels, rate, bits and whether samples are float.
        public static void ParseFormat(IntPtr format, out int channels, out int rate, out int bits, out bool isFloat)
        {
            int tag = Marshal.ReadInt16(format, 0) & 0xFFFF;
            channels = Marshal.ReadInt16(format, 2);
            rate = Marshal.ReadInt32(format, 4);
            bits = Marshal.ReadInt16(format, 14);
            isFloat = tag == 3;
            if (tag == 0xFFFE)
            {
                byte[] sub = new byte[16];
                Marshal.Copy(new IntPtr(format.ToInt64() + 24), sub, 0, 16);
                isFloat = new Guid(sub) == new Guid("00000003-0000-0010-8000-00aa00389b71");
            }
            if (!(isFloat && bits == 32) && !(!isFloat && (bits == 16 || bits == 32)))
                throw new Exception("unsupported device format: " + bits + "-bit tag 0x" + tag.ToString("X"));
        }

        public static string Describe(Exception e)
        {
            return e is COMException ? string.Format("0x{0:X8} {1}", ((COMException)e).ErrorCode, e.Message) : e.Message;
        }

        [DllImport("ole32.dll")]
        static extern int PropVariantClear(ref PropVariant pvar);
    }

    // ------------------------------------------------------------------------------------
    // WASAPI shared-mode output on the chosen speakers (or the Windows default).
    // Also reads/sets that device's volume so it can be kept in sync with the Mac's slider.
    // ------------------------------------------------------------------------------------
    class AudioOutput
    {
        readonly IAudioSource source;
        Thread thread;
        volatile bool stopping;
        volatile bool switchRequested;
        public volatile string PreferredDeviceId;     // null = Windows default
        public volatile string DeviceName = "";
        public volatile int DeviceRate;
        public volatile int DeviceChannels;
        public volatile string LastError;
        public volatile bool Active;

        // Volume slider position (0..1) and mute of the device we play on; -1 = unknown.
        public volatile float Volume = -1;
        public volatile bool VolumeMuted;
        // Raised on the output thread when the volume changes on this PC (not when the Mac set it),
        // and once when a device starts, so that on a device switch the PC's volume wins.
        public event Action<float, bool> LocalVolumeChanged;
        readonly object volumeLock = new object();
        float pendingVolume = -1;
        bool pendingMute;
        static Guid volumeContext = new Guid("8D3C1B1E-5A7C-4C55-9F7E-3B1A2F6C9D01");

        public AudioOutput(IAudioSource source) { this.source = source; }

        public void Start()
        {
            stopping = false;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "GuluGuluStream output";
            thread.Priority = ThreadPriority.Highest;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            stopping = true;
            if (thread != null) thread.Join(2000);
        }

        public void SwitchTo(string deviceId)
        {
            PreferredDeviceId = deviceId;
            switchRequested = true;
        }

        // The Mac's slider moved: set this device's volume to match.
        public void ApplyRemoteVolume(float value, bool muted)
        {
            lock (volumeLock) { pendingVolume = value; pendingMute = muted; }
        }

        void Run()
        {
            while (!stopping)
            {
                try
                {
                    RenderUntilDeviceChanges();
                }
                catch (Exception e)
                {
                    Active = false;
                    string message = Devices.Describe(e);
                    if (LastError != message) Log.Info("audio output error: " + message);
                    LastError = message;
                    for (int i = 0; i < 10 && !stopping; i++) Thread.Sleep(100);
                }
            }
        }

        void RenderUntilDeviceChanges()
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IAudioEndpointVolume endpointVolume = null;
            IntPtr mixFormat = IntPtr.Zero;
            AutoResetEvent ready = new AutoResetEvent(false);
            try
            {
                device = Devices.Resolve(enumerator, Devices.Render, PreferredDeviceId);
                string deviceId = Devices.Id(device);
                string name = Devices.FriendlyName(device);

                Guid iidClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                object o;
                device.Activate(ref iidClient, 0x17 /*CLSCTX_ALL*/, IntPtr.Zero, out o);
                client = (IAudioClient)o;

                client.GetMixFormat(out mixFormat);
                int channels, rate, bits;
                bool isFloat;
                Devices.ParseFormat(mixFormat, out channels, out rate, out bits, out isFloat);

                const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
                long bufferDuration = 200000; // 20 ms (100 ns units)
                client.Initialize(0 /*shared*/, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, bufferDuration, 0, mixFormat, IntPtr.Zero);
                uint bufferFrames;
                client.GetBufferSize(out bufferFrames);
                client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
                Guid iidRender = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
                object r;
                client.GetService(ref iidRender, out r);
                render = (IAudioRenderClient)r;

                try
                {
                    Guid iidVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
                    object v;
                    device.Activate(ref iidVolume, 0x17, IntPtr.Zero, out v);
                    endpointVolume = (IAudioEndpointVolume)v;
                }
                catch (Exception e) { Log.Info("volume control unavailable on " + name + ": " + Devices.Describe(e)); }

                DeviceName = name;
                DeviceRate = rate;
                DeviceChannels = channels;
                LastError = null;
                switchRequested = false;
                Log.Info(string.Format("output: \"{0}\" {1} Hz, {2} ch, {3}-bit {4}, buffer {5} frames",
                    name, rate, channels, bits, isFloat ? "float" : "int", bufferFrames));

                float[] stereo = new float[bufferFrames * 2];
                float[] outFloat = isFloat ? new float[bufferFrames * channels] : null;
                short[] out16 = !isFloat && bits == 16 ? new short[bufferFrames * channels] : null;
                int[] out32 = !isFloat && bits == 32 ? new int[bufferFrames * channels] : null;

                // A level the Mac sent while no device was open must not land on this one: the device's own
                // volume wins and is sent to the Mac instead (switching to headphones never gets loud).
                lock (volumeLock) pendingVolume = -1;
                client.Start();
                Active = true;
                DateTime nextDeviceCheck = DateTime.UtcNow.AddSeconds(2);
                DateTime nextVolumeCheck = DateTime.MinValue;
                float lastVolume = -1, appliedVolume = -1;
                bool lastMute = false, appliedMute = false;
                DateTime appliedAt = DateTime.MinValue;
                while (!stopping)
                {
                    ready.WaitOne(100);
                    uint padding;
                    client.GetCurrentPadding(out padding);
                    int available = (int)(bufferFrames - padding);
                    if (available > 0)
                    {
                        source.Read(stereo, available, rate);
                        IntPtr dest;
                        render.GetBuffer((uint)available, out dest);
                        int samples = available * channels;
                        for (int f = 0; f < available; f++)
                        {
                            float l = stereo[2 * f], rr = stereo[2 * f + 1];
                            for (int c = 0; c < channels; c++)
                            {
                                float v = channels == 1 ? (l + rr) * 0.5f : c == 0 ? l : c == 1 ? rr : 0f;
                                int idx = f * channels + c;
                                if (outFloat != null) outFloat[idx] = v;
                                else
                                {
                                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                                    if (out16 != null) out16[idx] = (short)(v * 32767f);
                                    else out32[idx] = (int)(v * 2147483520f);
                                }
                            }
                        }
                        if (outFloat != null) Marshal.Copy(outFloat, 0, dest, samples);
                        else if (out16 != null) Marshal.Copy(out16, 0, dest, samples);
                        else Marshal.Copy(out32, 0, dest, samples);
                        render.ReleaseBuffer((uint)available, 0);
                    }

                    DateTime now = DateTime.UtcNow;
                    if (endpointVolume != null && now >= nextVolumeCheck)
                    {
                        nextVolumeCheck = now.AddMilliseconds(100);
                        float pv;
                        bool pm;
                        lock (volumeLock) { pv = pendingVolume; pm = pendingMute; pendingVolume = -1; }
                        if (pv >= 0)
                        {
                            endpointVolume.SetMasterVolumeLevelScalar(Math.Min(1f, pv), ref volumeContext);
                            endpointVolume.SetMute(pm, ref volumeContext);
                            appliedVolume = pv;
                            appliedMute = pm;
                            appliedAt = now;
                        }
                        float current;
                        bool muted;
                        endpointVolume.GetMasterVolumeLevelScalar(out current);
                        endpointVolume.GetMute(out muted);
                        Volume = current;
                        VolumeMuted = muted;
                        if (lastVolume < 0 || Math.Abs(current - lastVolume) > 0.001f || muted != lastMute)
                        {
                            bool first = lastVolume < 0;
                            lastVolume = current;
                            lastMute = muted;
                            bool echo = !first && (now - appliedAt).TotalSeconds < 0.5 &&
                                Math.Abs(current - appliedVolume) < 0.03f && muted == appliedMute;
                            Action<float, bool> handler = LocalVolumeChanged;
                            if (!echo && handler != null) handler(current, muted);
                        }
                    }

                    if (switchRequested)
                    {
                        Log.Info("switching speakers");
                        break;
                    }
                    if (now >= nextDeviceCheck)
                    {
                        nextDeviceCheck = now.AddSeconds(2);
                        IMMDevice current = Devices.Resolve(enumerator, Devices.Render, PreferredDeviceId);
                        string currentId = Devices.Id(current);
                        Marshal.ReleaseComObject(current);
                        if (currentId != deviceId)
                        {
                            Log.Info("speakers changed, switching");
                            break;
                        }
                    }
                }
                client.Stop();
            }
            finally
            {
                Active = false;
                if (mixFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormat);
                if (endpointVolume != null) Marshal.ReleaseComObject(endpointVolume);
                if (render != null) Marshal.ReleaseComObject(render);
                if (client != null) Marshal.ReleaseComObject(client);
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
                ready.Close();
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // PC microphone -> Mac ("PC Microphone" there). Captures only while the Mac asks for it,
    // i.e. while some app on the Mac is recording from "PC Microphone".
    // ------------------------------------------------------------------------------------
    class MicCapture
    {
        const byte TypeMic = 0x11;
        const int FramesPerPacket = 480;   // mono 16-bit: 960 bytes + 20 header

        public volatile Receiver Receiver;
        Thread thread;
        volatile bool stopping;
        volatile bool switchRequested;
        public volatile string PreferredDeviceId;   // null = Windows default recording device
        public volatile bool Muted;
        public volatile bool Active;
        public volatile string DeviceName = "";
        public volatile string LastError;
        public long PacketsSent;
        public float Peak;
        public float MaxPeak;
        uint seq;

        public MicCapture(Receiver receiver) { Receiver = receiver; }

        public void Start()
        {
            stopping = false;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "GuluGuluStream microphone";
            thread.Priority = ThreadPriority.Highest;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            stopping = true;
            if (thread != null) thread.Join(2000);
        }

        public void SwitchTo(string deviceId)
        {
            PreferredDeviceId = deviceId;
            switchRequested = true;
        }

        bool Wanted
        {
            get { Receiver rx = Receiver; return rx != null && rx.MicWanted && !Muted; }
        }

        void Run()
        {
            while (!stopping)
            {
                if (!Wanted) { Thread.Sleep(100); continue; }
                try
                {
                    CaptureWhileWanted();
                }
                catch (Exception e)
                {
                    Active = false;
                    string message = Devices.Describe(e);
                    if (LastError != message) Log.Info("microphone error: " + message);
                    LastError = message;
                    for (int i = 0; i < 10 && !stopping; i++) Thread.Sleep(100);
                }
            }
        }

        void CaptureWhileWanted()
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr mixFormat = IntPtr.Zero;
            AutoResetEvent ready = new AutoResetEvent(false);
            try
            {
                device = Devices.Resolve(enumerator, Devices.Capture, PreferredDeviceId);
                string deviceId = Devices.Id(device);
                string name = Devices.FriendlyName(device);

                Guid iidClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                object o;
                device.Activate(ref iidClient, 0x17, IntPtr.Zero, out o);
                client = (IAudioClient)o;
                client.GetMixFormat(out mixFormat);
                int channels, rate, bits;
                bool isFloat;
                Devices.ParseFormat(mixFormat, out channels, out rate, out bits, out isFloat);

                const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
                client.Initialize(0, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 200000, 0, mixFormat, IntPtr.Zero);
                client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
                Guid iidCapture = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
                object c;
                client.GetService(ref iidCapture, out c);
                capture = (IAudioCaptureClient)c;

                byte[] packet = new byte[20 + FramesPerPacket * 2];
                Buffer.BlockCopy(Receiver.Header(TypeMic), 0, packet, 0, 8);
                int pending = 0;
                float[] fbuf = new float[0];
                short[] sbuf = new short[0];
                int[] ibuf = new int[0];
                float peak = 0;

                client.Start();
                Active = true;
                DeviceName = name;
                LastError = null;
                switchRequested = false;
                Log.Info(string.Format("microphone: sending \"{0}\" ({1} Hz, {2} ch) to the Mac", name, rate, channels));

                DateTime notWantedSince = DateTime.MaxValue;
                DateTime nextDeviceCheck = DateTime.UtcNow.AddSeconds(2);
                while (!stopping)
                {
                    ready.WaitOne(100);
                    uint frames;
                    capture.GetNextPacketSize(out frames);
                    while (frames > 0)
                    {
                        IntPtr data;
                        uint got, flags;
                        ulong position, qpc;
                        capture.GetBuffer(out data, out got, out flags, out position, out qpc);
                        int count = (int)got * channels;
                        bool silent = (flags & 0x2 /*AUDCLNT_BUFFERFLAGS_SILENT*/) != 0 || Muted;
                        if (!silent)
                        {
                            if (isFloat) { if (fbuf.Length < count) fbuf = new float[count]; Marshal.Copy(data, fbuf, 0, count); }
                            else if (bits == 16) { if (sbuf.Length < count) sbuf = new short[count]; Marshal.Copy(data, sbuf, 0, count); }
                            else { if (ibuf.Length < count) ibuf = new int[count]; Marshal.Copy(data, ibuf, 0, count); }
                        }
                        for (int f = 0; f < got; f++)
                        {
                            float v = 0;
                            if (!silent)
                            {
                                float sum = 0;
                                for (int ch = 0; ch < channels; ch++)
                                {
                                    int idx = f * channels + ch;
                                    sum += isFloat ? fbuf[idx] : bits == 16 ? sbuf[idx] / 32768f : ibuf[idx] / 2147483648f;
                                }
                                v = sum / channels;
                            }
                            float a = Math.Abs(v);
                            if (a > peak) peak = a;
                            if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                            short s = (short)(v * 32767f);
                            int p = 20 + pending * 2;
                            packet[p] = (byte)s;
                            packet[p + 1] = (byte)(s >> 8);
                            if (++pending == FramesPerPacket)
                            {
                                Send(packet, rate, pending);
                                pending = 0;
                            }
                        }
                        capture.ReleaseBuffer(got);
                        capture.GetNextPacketSize(out frames);
                    }
                    Peak = peak;
                    if (peak > MaxPeak) MaxPeak = peak;
                    peak *= 0.97f;

                    DateTime now = DateTime.UtcNow;
                    if (Wanted) notWantedSince = DateTime.MaxValue;
                    else if (notWantedSince == DateTime.MaxValue) notWantedSince = now;
                    else if ((now - notWantedSince).TotalSeconds > 2) break;   // Mac stopped listening

                    if (switchRequested) { Log.Info("switching microphone"); break; }
                    if (now >= nextDeviceCheck)
                    {
                        nextDeviceCheck = now.AddSeconds(2);
                        IMMDevice current = Devices.Resolve(enumerator, Devices.Capture, PreferredDeviceId);
                        string currentId = Devices.Id(current);
                        Marshal.ReleaseComObject(current);
                        if (currentId != deviceId) { Log.Info("microphone changed, switching"); break; }
                    }
                }
                client.Stop();
                Log.Info("microphone: stopped (" + PacketsSent + " packets sent so far)");
            }
            finally
            {
                Active = false;
                Peak = 0;
                if (mixFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormat);
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
                ready.Close();
            }
        }

        void Send(byte[] packet, int rate, int frames)
        {
            uint s = seq++;
            packet[8] = (byte)s; packet[9] = (byte)(s >> 8); packet[10] = (byte)(s >> 16); packet[11] = (byte)(s >> 24);
            packet[12] = (byte)rate; packet[13] = (byte)(rate >> 8); packet[14] = (byte)(rate >> 16); packet[15] = (byte)(rate >> 24);
            packet[16] = 1;    // mono
            packet[17] = 16;   // bits
            packet[18] = (byte)frames; packet[19] = (byte)(frames >> 8);
            Receiver rx = Receiver;
            if (rx != null && rx.SendMic(packet, 20 + frames * 2)) PacketsSent++;
        }
    }

    // --- Core Audio COM interop -----------------------------------------------------------
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        void RegisterEndpointNotificationCallback(IntPtr client);
        void UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(int access, out IPropertyStore properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointerValue;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        void GetBufferSize(out uint bufferFrames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr eventHandle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint numFramesRequested, out IntPtr data);
        void ReleaseBuffer(uint numFramesWritten, int flags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float levelDB, ref Guid context);
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float levelDB);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float levelDB, ref Guid context);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        void GetChannelVolumeLevel(uint channel, out float levelDB);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        void GetVolumeStepInfo(out uint step, out uint stepCount);
        void VolumeStepUp(ref Guid context);
        void VolumeStepDown(ref Guid context);
        void QueryHardwareSupport(out uint mask);
        void GetVolumeRange(out float minDB, out float maxDB, out float incrementDB);
    }

    // ------------------------------------------------------------------------------------
    // Status text shared by the tray and the headless test
    // ------------------------------------------------------------------------------------
    static class Status
    {
        public static string Describe(Receiver rx, StreamBuffer buf, AudioOutput output, MicCapture mic)
        {
            string net;
            if (!rx.Paired) net = "not paired with a Mac";
            else if (!rx.Connected) net = rx.MismatchMacName != null ? "found " + rx.MismatchMacName + ", pairing code doesn't match" : "searching for the Mac";
            else if (!rx.SenderStreaming) net = "connected to " + rx.SenderName + " (paused on the Mac)";
            else if (!rx.ReceivingAudio) net = "connected to " + rx.SenderName + ", waiting for audio";
            else net = "playing from " + rx.SenderName;
            return string.Format("{0} | buffer {1:0} ms (target {10:0}), ratio {2:0.00000}, packets {3}, lost {4}, underruns {5}, skips {6}, peak {7:0.000} | out: {8} | mic: {9}",
                net, buf.FillMs, buf.Ratio, buf.Packets, buf.Lost, buf.Underruns, buf.Skips, buf.Peak,
                output.Active ? output.DeviceName + " " + output.DeviceRate + " Hz, volume " + VolumeText(output) : "inactive" + (output.LastError != null ? " (" + output.LastError + ")" : ""),
                mic.Active ? string.Format("{0} -> Mac, {1} packets, peak {2:0.000}", mic.DeviceName, mic.PacketsSent, mic.Peak)
                    : rx.MicWanted ? "wanted" + (mic.Muted ? " (muted here)" : mic.LastError != null ? " (" + mic.LastError + ")" : "") : "idle",
                buf.TargetNowMs);
        }

        public static string VolumeText(AudioOutput output)
        {
            if (output.Volume < 0) return "?";
            return output.VolumeMuted ? "muted" : Math.Round(output.Volume * 100) + "%";
        }
    }

    // ------------------------------------------------------------------------------------
    // "Start with Windows": one Task Scheduler logon task for the current user, limited rights
    // ------------------------------------------------------------------------------------
    static class StartupTask
    {
        public const string Name = "GuluGuluStream Receiver";

        public static bool IsEnabled()
        {
            string output;
            return Schtasks(new string[] { "/Query", "/TN", Name }, out output) == 0;
        }

        // Returns null on success, otherwise the error text.
        public static string Enable()
        {
            string exe = Assembly.GetExecutingAssembly().Location;
            string dir = Path.GetDirectoryName(exe);
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>Plays your Mac's audio on this PC (GuluGuluStream).</Description></RegistrationInfo>\r\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + Escape(user) + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>4</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + Escape(exe) + "</Command><WorkingDirectory>" + Escape(dir) + "</WorkingDirectory></Exec></Actions>\r\n" +
                "</Task>\r\n";
            string file = Path.Combine(Path.GetTempPath(), "GuluGuluStreamReceiver-task.xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                string output;
                int code = Schtasks(new string[] { "/Create", "/TN", Name, "/XML", file, "/F" }, out output);
                if (code != 0) return output.Trim();
            }
            catch (Exception e) { return e.Message; }
            finally { try { File.Delete(file); } catch { } }
            RemoveLegacyRunKey();
            return null;
        }

        public static string Disable()
        {
            RemoveLegacyRunKey();
            if (!IsEnabled()) return null;
            string output;
            return Schtasks(new string[] { "/Delete", "/TN", Name, "/F" }, out output) == 0 ? null : output.Trim();
        }

        static void RemoveLegacyRunKey()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (key != null) key.DeleteValue("AudioStream Receiver", false);
            }
            catch { }
        }

        static string Escape(string s) { return System.Security.SecurityElement.Escape(s); }

        static int Schtasks(string[] args, out string output)
        {
            StringBuilder line = new StringBuilder();
            foreach (string a in args) line.Append(a.IndexOf(' ') >= 0 ? "\"" + a + "\" " : a + " ");
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), line.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                System.Threading.Tasks.Task<string> errTask = p.StandardError.ReadToEndAsync(); // avoid pipe deadlock
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = errTask.Result;
                p.WaitForExit();
                output = stderr.Length > 0 ? stderr : stdout;
                return p.ExitCode;
            }
        }
    }

    // ------------------------------------------------------------------------------------
    // Notification-area (tray) app
    // ------------------------------------------------------------------------------------
    class TrayApp : ApplicationContext
    {
        readonly Settings settings;
        readonly StreamBuffer buffer = new StreamBuffer();
        readonly AudioOutput output;
        readonly MicCapture mic;
        volatile Receiver receiver;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem statusItem, detailItem, deviceItem, micItem, muteItem, startupItem, hostItem, pairItem;
        readonly ToolStripMenuItem speakersMenu, micMenu, micMuteItem, syncItem;
        readonly List<ToolStripMenuItem> latencyItems = new List<ToolStripMenuItem>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        Icon iconPlaying, iconIdle, iconPaused, iconMuted;
        string lastState = "";
        int tick;
        readonly SynchronizationContext ui;
        byte[] lastSpeakers;                 // speaker list last sent to the Mac
        DateTime lastSpeakersSent = DateTime.MinValue;
        bool speakersDirty, wasConnected;

        public TrayApp(Settings settings)
        {
            this.settings = settings;
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            buffer.TargetMs = settings.LatencyMs;
            buffer.Muted = settings.Muted;
            output = new AudioOutput(buffer);
            output.PreferredDeviceId = settings.OutputDevice;
            output.LocalVolumeChanged += delegate (float value, bool muted)
            {
                Receiver rx = receiver;
                if (rx != null) rx.SendVolume(value, muted);
            };
            mic = new MicCapture(null);
            mic.PreferredDeviceId = settings.MicDevice;
            mic.Muted = settings.MicMuted;

            iconPlaying = MakeIcon(Color.FromArgb(46, 204, 113), true);
            iconIdle = MakeIcon(Color.FromArgb(150, 150, 150), false);
            iconPaused = MakeIcon(Color.FromArgb(241, 196, 15), false);
            iconMuted = MakeIcon(Color.FromArgb(231, 76, 60), false);

            ToolStripMenuItem title = new ToolStripMenuItem("GuluGuluStream Receiver");
            title.Font = new Font(title.Font, FontStyle.Bold);
            title.Enabled = false;
            statusItem = new ToolStripMenuItem("Starting\u2026") { Enabled = false };
            detailItem = new ToolStripMenuItem("") { Enabled = false };
            deviceItem = new ToolStripMenuItem("") { Enabled = false };
            micItem = new ToolStripMenuItem("") { Enabled = false };

            speakersMenu = new ToolStripMenuItem("Speakers");
            speakersMenu.DropDownItems.Add("(none)");
            speakersMenu.DropDownOpening += delegate { FillDeviceMenu(speakersMenu, Devices.Render, settings.OutputDevice, null); };

            micMenu = new ToolStripMenuItem("Microphone for the Mac");
            micMuteItem = new ToolStripMenuItem("Mute microphone", null, delegate { ToggleMicMute(); });
            micMuteItem.Checked = settings.MicMuted;
            micMenu.DropDownItems.Add("(none)");
            micMenu.DropDownOpening += delegate { FillDeviceMenu(micMenu, Devices.Capture, settings.MicDevice, micMuteItem); };

            syncItem = new ToolStripMenuItem("Sync volume with Mac", null, delegate { ToggleSync(); });
            syncItem.Checked = settings.SyncVolume;

            muteItem = new ToolStripMenuItem("Mute Mac audio", null, delegate { ToggleMute(); });
            muteItem.Checked = settings.Muted;

            ToolStripMenuItem latency = new ToolStripMenuItem("Delay");
            int[] values = { 20, 40, 80, 150 };
            string[] labels = { "Lowest (20 ms) - wired network", "Low (40 ms)", "Medium (80 ms)", "High (150 ms) - Wi-Fi" };
            for (int i = 0; i < values.Length; i++)
            {
                int v = values[i];
                ToolStripMenuItem item = new ToolStripMenuItem(labels[i], null, delegate { SetLatency(v); });
                item.Tag = v;
                item.Checked = settings.LatencyMs == v;
                latency.DropDownItems.Add(item);
                latencyItems.Add(item);
            }

            hostItem = new ToolStripMenuItem("", null, delegate { AskForHost(); });
            pairItem = new ToolStripMenuItem("Pair with Mac\u2026", null, delegate { AskForPairingCode(); });
            startupItem = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
            startupItem.Checked = StartupTask.IsEnabled();

            menu.Items.Add(title);
            menu.Items.Add(statusItem);
            menu.Items.Add(detailItem);
            menu.Items.Add(deviceItem);
            menu.Items.Add(micItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(speakersMenu);
            menu.Items.Add(micMenu);
            menu.Items.Add(syncItem);
            menu.Items.Add(muteItem);
            menu.Items.Add(latency);
            menu.Items.Add(pairItem);
            menu.Items.Add(hostItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Open log", null, delegate { OpenLog(); }));
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { ExitThread(); }));
            menu.Opening += delegate { Refresh(); };

            tray.ContextMenuStrip = menu;
            tray.Icon = iconIdle;
            tray.Text = "GuluGuluStream: starting";
            tray.Visible = true;
            tray.MouseClick += delegate (object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    MethodInfo show = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (show != null) show.Invoke(tray, null);
                }
            };

            output.Start();
            StartReceiver();
            mic.Start();

            timer.Interval = 1000;
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Refresh();
        }

        void StartReceiver()
        {
            Receiver rx = new Receiver(buffer, settings.Host, settings.PairingCode);
            rx.SyncVolume = settings.SyncVolume;
            rx.RemoteVolume += output.ApplyRemoteVolume;
            rx.SpeakersRequested += delegate (string name) { ui.Post(delegate { ChooseFromMac(name); }, null); };
            if (output.Volume >= 0) rx.SendVolume(output.Volume, output.VolumeMuted);   // remembered for when the Mac connects
            rx.Start();
            receiver = rx;
            mic.Receiver = rx;
        }

        void FillDeviceMenu(ToolStripMenuItem parent, int flow, string chosenId, ToolStripMenuItem extra)
        {
            parent.DropDownItems.Clear();
            bool render = flow == Devices.Render;
            ToolStripMenuItem def = new ToolStripMenuItem("Windows default", null, delegate { ChooseDevice(flow, null, null); });
            def.Checked = chosenId == null;
            parent.DropDownItems.Add(def);
            parent.DropDownItems.Add(new ToolStripSeparator());
            bool found = false;
            foreach (DeviceInfo d in Devices.List(flow))
            {
                DeviceInfo device = d;
                ToolStripMenuItem item = new ToolStripMenuItem(d.Name, null, delegate { ChooseDevice(flow, device.Id, device.Name); });
                item.Checked = d.Id == chosenId;
                if (item.Checked) found = true;
                parent.DropDownItems.Add(item);
            }
            if (chosenId != null && !found)
            {
                // Chosen device unplugged: the default is used until it's back.
                string name = render ? settings.OutputDeviceName : settings.MicDeviceName;
                ToolStripMenuItem missing = new ToolStripMenuItem((name ?? "device") + " (not connected, using the default)");
                missing.Checked = true;
                missing.Enabled = false;
                parent.DropDownItems.Add(missing);
            }
            if (extra != null)
            {
                parent.DropDownItems.Add(new ToolStripSeparator());
                parent.DropDownItems.Add(extra);
            }
        }

        void ChooseDevice(int flow, string id, string name)
        {
            if (flow == Devices.Render)
            {
                settings.OutputDevice = id;
                settings.OutputDeviceName = name;
                output.SwitchTo(id);
            }
            else
            {
                settings.MicDevice = id;
                settings.MicDeviceName = name;
                mic.SwitchTo(id);
            }
            settings.Save();
            Log.Info((flow == Devices.Render ? "speakers" : "microphone") + " chosen: " + (name ?? "Windows default"));
            if (flow == Devices.Render) speakersDirty = true;
        }

        // The Mac's "Speakers on PC" menu. Picking the speakers already in use changes nothing.
        void ChooseFromMac(string name)
        {
            Log.Info("the Mac asked for speakers: " + (name.Length == 0 ? "Windows default" : name));
            if (name.Length == 0)
            {
                if (settings.OutputDevice != null) ChooseDevice(Devices.Render, null, null);
            }
            else
            {
                List<DeviceInfo> list = Devices.List(Devices.Render);
                DeviceInfo match = list.Find(delegate (DeviceInfo d) { return d.Name == name; });
                if (match == null) match = list.Find(delegate (DeviceInfo d) { return d.Name.StartsWith(name, StringComparison.Ordinal); });
                if (match == null) Log.Info("no speakers named \"" + name + "\"");
                else if (match.Id != settings.OutputDevice) ChooseDevice(Devices.Render, match.Id, match.Name);
            }
            speakersDirty = true;
            Refresh();
        }

        // Sends the speaker list to the Mac when the Mac connects, when it changes, and every 10 s.
        void UpdateSpeakerList()
        {
            Receiver rx = receiver;
            if (!rx.Connected) { wasConnected = false; return; }
            DateTime now = DateTime.UtcNow;
            bool justConnected = !wasConnected;
            wasConnected = true;
            if (!justConnected && !speakersDirty && tick % 3 != 0) return;
            byte[] payload = BuildSpeakerList();
            bool changed = lastSpeakers == null || Convert.ToBase64String(payload) != Convert.ToBase64String(lastSpeakers);
            if (changed || justConnected || speakersDirty || (now - lastSpeakersSent).TotalSeconds >= 10)
            {
                rx.SendSpeakers(payload);
                lastSpeakers = payload;
                // Right after connecting, send it once more a couple of seconds later in case it raced the subscribe.
                lastSpeakersSent = justConnected ? now.AddSeconds(-8) : now;
                speakersDirty = false;
            }
        }

        // count u8, chosen u8 (0 = Windows default, 1..n, 255 = chosen device not connected), playing u8 (0 = unknown, 1..n),
        // then each name as length u8 + UTF-8, then the missing device's name when chosen = 255.
        byte[] BuildSpeakerList()
        {
            List<DeviceInfo> list = Devices.List(Devices.Render);
            if (list.Count > 24) list = list.GetRange(0, 24);
            int chosen = 0, playing = 0;
            if (settings.OutputDevice != null)
            {
                chosen = 255;
                for (int i = 0; i < list.Count; i++) if (list[i].Id == settings.OutputDevice) chosen = i + 1;
            }
            if (output.Active)
                for (int i = 0; i < list.Count; i++) if (list[i].Name == output.DeviceName) { playing = i + 1; break; }
            List<byte> b = new List<byte>();
            b.Add((byte)list.Count);
            b.Add((byte)chosen);
            b.Add((byte)playing);
            foreach (DeviceInfo d in list) AddName(b, d.Name);
            if (chosen == 255) AddName(b, settings.OutputDeviceName ?? "");
            return b.ToArray();
        }

        static void AddName(List<byte> b, string name)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            int length = Math.Min(bytes.Length, 80);
            while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80) length--;   // don't split a character
            b.Add((byte)length);
            for (int i = 0; i < length; i++) b.Add(bytes[i]);
        }

        void ToggleMicMute()
        {
            settings.MicMuted = !settings.MicMuted;
            mic.Muted = settings.MicMuted;
            micMuteItem.Checked = settings.MicMuted;
            settings.Save();
            Refresh();
        }

        void ToggleSync()
        {
            settings.SyncVolume = !settings.SyncVolume;
            syncItem.Checked = settings.SyncVolume;
            Receiver rx = receiver;
            rx.SyncVolume = settings.SyncVolume;
            if (settings.SyncVolume && output.Volume >= 0) rx.SendVolume(output.Volume, output.VolumeMuted);
            settings.Save();
            Log.Info("volume sync " + (settings.SyncVolume ? "on" : "off"));
        }

        void Refresh()
        {
            tick++;
            string state;
            Icon icon;
            if (!receiver.Paired)
            {
                state = "Not paired: choose Pair with Mac\u2026";
                icon = iconPaused;
            }
            else if (!receiver.Connected && receiver.MismatchMacName != null)
            {
                state = "Found " + receiver.MismatchMacName + ", but the pairing code doesn't match";
                icon = iconPaused;
            }
            else if (!receiver.Connected)
            {
                state = settings.Host != null ? "Looking for the Mac at " + settings.Host + "\u2026" : "Looking for your Mac\u2026";
                icon = iconIdle;
            }
            else if (!receiver.SenderStreaming)
            {
                state = "Paused on " + receiver.SenderName;
                icon = iconPaused;
            }
            else if (!receiver.ReceivingAudio)
            {
                state = "Connected to " + receiver.SenderName + ", waiting for audio";
                icon = iconIdle;
            }
            else
            {
                state = "Playing from " + receiver.SenderName;
                icon = iconPlaying;
            }
            if (buffer.Muted) icon = iconMuted;

            statusItem.Text = state;
            detailItem.Text = receiver.Connected
                ? string.Format("{0}  \u00B7  delay {1:0} ms  \u00B7  lost {2}  \u00B7  dropouts {3}", receiver.SenderAddress, buffer.FillMs, buffer.Lost, buffer.Underruns)
                : !receiver.Paired ? "The code is on the Mac: GuluGuluStream menu \u203A Pair a PC\u2026"
                : "Both computers must be on the same network";
            deviceItem.Text = output.Active ? "Speakers: " + output.DeviceName + "  \u00B7  volume " + Status.VolumeText(output)
                : "Speakers: unavailable" + (output.LastError != null ? " (" + output.LastError + ")" : "");
            if (mic.Active) micItem.Text = "Microphone: " + mic.DeviceName + " \u2192 Mac (in use)";
            else if (settings.MicMuted) micItem.Text = "Microphone: muted";
            else if (receiver.MicWanted && mic.LastError != null) micItem.Text = "Microphone: unavailable (" + mic.LastError + ")";
            else micItem.Text = "Microphone: " + (settings.MicDeviceName ?? "Windows default") + " (idle until a Mac app uses it)";
            hostItem.Text = settings.Host == null ? "Mac address: automatic\u2026" : "Mac address: " + settings.Host + "\u2026";

            if (tray.Icon != icon) tray.Icon = icon;
            string tip = "GuluGuluStream: " + state;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "\u2026" : tip;

            if (state != lastState)
            {
                Log.Info("status: " + state);
                if (state.StartsWith("Playing") && !lastState.StartsWith("Playing") && tick > 1)
                    tray.ShowBalloonTip(2000, "GuluGuluStream", state + " on " + output.DeviceName, ToolTipIcon.None);
                lastState = state;
            }
            if (tick % 1800 == 0 && receiver.Connected) Log.Info(Status.Describe(receiver, buffer, output, mic)); // every 30 min
            UpdateSpeakerList();
        }

        void ToggleMute()
        {
            settings.Muted = !settings.Muted;
            buffer.Muted = settings.Muted;
            muteItem.Checked = settings.Muted;
            settings.Save();
            Refresh();
        }

        void SetLatency(int ms)
        {
            settings.LatencyMs = ms;
            buffer.TargetMs = ms;
            foreach (ToolStripMenuItem item in latencyItems) item.Checked = (int)item.Tag == ms;
            settings.Save();
            Log.Info("delay set to " + ms + " ms");
        }

        void AskForPairingCode()
        {
            string value = Prompt("Pair with Mac",
                "Type the code shown on your Mac (GuluGuluStream menu \u203A Pair a PC\u2026).", "");
            if (value == null) return;
            string code = Pairing.Normalize(value);
            if (code == null)
            {
                MessageBox.Show("That isn't a valid code. It has 16 letters and digits, like ABCD-EFGH-JKMN-PQRS.", "GuluGuluStream");
                return;
            }
            settings.PairingCode = code;
            settings.Save();
            Log.Info("pairing code changed");
            mic.Receiver = null;
            receiver.Stop();
            StartReceiver();
            Refresh();
        }

        void AskForHost()
        {
            string current = settings.Host ?? "";
            string value = Prompt("GuluGuluStream",
                "Your Mac's IP address (shown in the Mac's Network settings).\nLeave empty to find it automatically.", current);
            if (value == null) return;
            value = value.Trim();
            settings.Host = value.Length == 0 ? null : value;
            settings.Save();
            mic.Receiver = null;
            receiver.Stop();
            StartReceiver();
            Refresh();
        }

        void ToggleStartup()
        {
            string error = StartupTask.IsEnabled() ? StartupTask.Disable() : StartupTask.Enable();
            if (error != null) MessageBox.Show("Couldn't change \"Start with Windows\":\n" + error, "GuluGuluStream");
            startupItem.Checked = StartupTask.IsEnabled();
        }

        static void OpenLog()
        {
            try { Process.Start("notepad.exe", "\"" + Log.FilePath + "\""); } catch { }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            tray.Visible = false;
            mic.Stop();
            receiver.Stop();
            output.Stop();
            Log.Info("exit");
            base.ExitThreadCore();
        }

        static Icon MakeIcon(Color color, bool waves)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush b = new SolidBrush(color))
                    {
                        g.FillRectangle(b, 3, 11, 7, 10);
                        g.FillPolygon(b, new Point[] { new Point(9, 11), new Point(18, 3), new Point(18, 29), new Point(9, 21) });
                    }
                    using (Pen p = new Pen(color, 3f))
                    {
                        g.DrawArc(p, 14, 9, 10, 14, -50, 100);
                        if (waves) g.DrawArc(p, 13, 4, 16, 24, -55, 110);
                    }
                }
                IntPtr h = bmp.GetHicon();
                return Icon.FromHandle(h);
            }
        }

        static string Prompt(string title, string text, string value)
        {
            using (Form form = new Form())
            {
                form.Text = title;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false; form.MaximizeBox = false;
                form.ClientSize = new Size(360, 130);
                form.AutoScaleMode = AutoScaleMode.Font;
                Label label = new Label { Text = text, Left = 12, Top = 10, Width = 336, Height = 40 };
                TextBox box = new TextBox { Text = value, Left = 12, Top = 54, Width = 336 };
                Button ok = new Button { Text = "OK", Left = 192, Top = 90, Width = 75, DialogResult = DialogResult.OK };
                Button cancel = new Button { Text = "Cancel", Left = 273, Top = 90, Width = 75, DialogResult = DialogResult.Cancel };
                form.Controls.AddRange(new Control[] { label, box, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;
                form.TopMost = true;
                return form.ShowDialog() == DialogResult.OK ? box.Text : null;
            }
        }
    }
}
