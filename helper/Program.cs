// Blur Sounds Pro audio helper.
// Talks JSON lines over stdin/stdout with the Electron main process.
// Uses Windows Core Audio (via NAudio) for per-app sessions and endpoints,
// Windows media sessions (GSMTC) for now playing, and the (undocumented but
// widely used, e.g. by EarTrumpet) AudioPolicyConfig factory for per-app output routing.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.Control;

namespace Bsp;

static class Program
{
    static readonly object OutLock = new();
    static readonly object AudioLock = new();
    static MMDeviceEnumerator Enumerator;
    static List<MMDevice> RenderDevices = new();
    static List<MMDevice> CaptureDevices = new();
    static List<(int pid, AudioSessionControl s, string deviceId)> Sessions = new();
    static WasapiCapture MicCapture;
    static string MicCaptureId;
    static volatile float MicPeak;
    static string LastMediaJson = "";
    static string DefaultRenderId;
    static DateTime LastMediaSent = DateTime.MinValue;

    // --selftest: proves the bundled runtime and every native library load on this PC (used by the app's diagnostics/logs).
    static int SelfTest()
    {
        var r = new JsonObject
        {
            ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            // "" = the runtime is bundled inside this exe (self-contained single-file), otherwise the shared .NET install it came from
            ["runtimeFrom"] = typeof(object).Assembly.Location == "" ? "bundled" : Path.GetDirectoryName(typeof(object).Assembly.Location),
        };
        var nat = new JsonObject();
        foreach (var n in new[] { "df.dll", "speexdsp.dll", "rnnoise.dll", "libvosk.dll" })
        {
            var full = Path.Combine(AppContext.BaseDirectory, n);
            if (!File.Exists(full)) { nat[n] = "missing"; continue; }
            nat[n] = System.Runtime.InteropServices.NativeLibrary.TryLoad(full, out var h) ? "ok" : "load failed";
        }
        r["natives"] = nat;
        try { using var en = new MMDeviceEnumerator(); r["renderDevices"] = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Count; r["captureDevices"] = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Count; }
        catch (Exception e) { r["audioError"] = e.Message; }
        Console.Out.WriteLine(r.ToJsonString()); return 0;
    }

    // v2.6.1: run a 48 kHz mono wav through the real mic voice chain (HPF 90 Hz + noise suppression) and report which engine ran.
    static int NsTest(string inWav, string outWav, string engine, double amount, string model)
    {
        float[] x; int sr;
        using (var wr = new WaveFileReader(inWav)) { var rd = wr.ToSampleProvider(); sr = rd.WaveFormat.SampleRate; int ch = rd.WaveFormat.Channels; var all = new List<float>(); var buf = new float[48000 * ch]; int got; while ((got = rd.Read(buf, 0, buf.Length)) > 0) for (int i = 0; i < got; i += ch) all.Add(buf[i]); x = all.ToArray(); }
        if (sr != 48000) { Console.WriteLine("ERROR input must be 48 kHz"); return 1; }
        model ??= Path.Combine(AppContext.BaseDirectory, "..", "models", "deepfilter", "DeepFilterNet3_onnx.tar.gz");
        using var vc = new VoiceChain { HpfOn = true, HpfFreq = 90, NsOn = engine != "off", NsEngine = engine, NsAmount = amount, ModelPath = model };
        var blk = new float[480]; var sw = Stopwatch.StartNew();
        // DeepFilterNet loads in the background: feed silence until it is running (or failed), like the live engine does
        while (engine == "deep" && vc.NsActive != "DeepFilterNet3" && string.IsNullOrEmpty(vc.NsError) && sw.ElapsedMilliseconds < 15000) { Array.Clear(blk); vc.Process(blk, 480); Thread.Sleep(5); }
        for (int i = 0; i < 20; i++) { Array.Clear(blk); vc.Process(blk, 480); }
        var y = new float[x.Length]; sw.Restart();
        for (int p = 0; p + 480 <= x.Length; p += 480) { Array.Copy(x, p, blk, 0, 480); vc.Process(blk, 480); Array.Copy(blk, 0, y, p, 480); }
        double ms = sw.Elapsed.TotalMilliseconds;
        using (var w = new WaveFileWriter(outWav, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1))) w.WriteSamples(y, 0, y.Length);
        Console.WriteLine(new JsonObject { ["engine"] = vc.NsActive, ["error"] = vc.NsError, ["realtimeFactor"] = Math.Round(ms / (x.Length / 48.0), 4) }.ToJsonString());
        return vc.NsActive == "off" && engine != "off" ? 2 : 0;
    }

    static void Send(JsonObject o)
    {
        var s = o.ToJsonString();
        lock (OutLock) { Console.Out.WriteLine(s); Console.Out.Flush(); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        // v2.2.2: plain UTF-8 pipes instead of console code pages (setting Console.*Encoding can throw on some systems).
        try { Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
        try { Console.SetIn(new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))); } catch { }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { try { Console.Error.WriteLine("fatal: " + e.ExceptionObject); } catch { } };
        if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
        // v2.2: the helper must see the real Windows default, never a per-app route Windows remembered for it.
        if (args.Length == 0) { try { AppRouting.Set(Environment.ProcessId, "", "render"); } catch { } }
        if (args.Length > 0 && args[0] == "--stats")
        {
            Console.WriteLine(SysStats.Get("1.1.1.1").ToJsonString()); Thread.Sleep(1500);
            Console.WriteLine(SysStats.Get("1.1.1.1").ToJsonString()); Console.WriteLine(Adl.Probe()); return 0;
        }
        if (args.Length > 0 && args[0] == "--echorec") return EchoRec.Run(args);
        if (args.Length > 1 && args[0] == "--loopmute") { var th = new Thread(() => LoopMuteTest(int.Parse(args[1]))); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); return 0; }
        if (args.Length > 0 && args[0] == "--eqtest") { string r = null; var th = new Thread(() => { try { r = Engine.EqTest(); } catch (Exception e) { r = "EQ CHECK FAILED " + e; } }); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); Console.Write(r); return r.Contains("FAILED") ? 1 : 0; }
        if (args.Length > 2 && args[0] == "--tonelevel") { var th = new Thread(() => ToneLevel.Run(args[1], double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture), args.Length > 3 ? args[3] : "1000,250")); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); return 0; }
        if (args.Length > 2 && args[0] == "--tone") { var th = new Thread(() => ToneTest.Play(args[1], double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture), args.Length > 3 ? args[3] : "440", args.Length > 4 ? double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 0.05)); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); return 0; }
        if (args.Length > 3 && args[0] == "--vctest") { string r = null; var th = new Thread(() => { try { r = VoiceChanger.Test(args[1], args[2], args[3], args.Length > 4 && args[4] == "realtime"); } catch (Exception e) { r = "ERROR " + e.Message; } }); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); Console.WriteLine(r); return r.StartsWith("ERROR") ? 1 : 0; }
        if (args.Length > 3 && args[0] == "--micchaintest") { string r = null; var th = new Thread(() => { try { r = Engine.MicChainTest(args[1], args[2], args[3]); } catch (Exception e) { r = "ERROR " + e.Message; } }); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); Console.WriteLine(r); return r.StartsWith("ERROR") ? 1 : 0; }
        if (args.Length > 2 && args[0] == "--singtest") { string r = null; var th = new Thread(() => { try { r = SingVoice.Test(args[1], args[2], args.Length > 3 ? args[3] : "natural"); } catch (Exception e) { r = "ERROR " + e.Message; } }); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); Console.WriteLine(r); return r.StartsWith("ERROR") ? 1 : 0; }
        if (args.Length > 1 && args[0] == "--calib") { JsonNode r = null; var th = new Thread(() => { try { r = Calib.Run(JsonNode.Parse(File.ReadAllText(args[1])), (t, p) => Console.Error.WriteLine($"{p:P0} {t}")); } catch (Exception e) { r = new JsonObject { ["error"] = e.ToString() }; } }); th.SetApartmentState(ApartmentState.MTA); th.Start(); th.Join(); Console.WriteLine(r.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); return r["error"] != null && r["candidates"] == null ? 1 : 0; }
        if (args.Length > 4 && args[0] == "--nstest") return NsTest(args[1], args[2], args[3], double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture), args.Length > 5 ? args[5] : null); // v2.6.1
        if (args.Length > 0 && args[0] == "--bustest") { var r = BusMixer.Test(); Console.Write(r); return r.Contains("FAILED") ? 1 : 0; }
        if (args.Length > 0 && args[0] == "--pitchtest") { var r = PitchCheck.Run(); Console.Write(r); return r.Contains("FAILED") ? 1 : 0; }
        if (args.Length > 2 && args[0] == "--setrate") { Console.WriteLine(PolicyConfig.SetRate(args[1], int.Parse(args[2])).ToJsonString()); return 0; }
        if (args.Length > 2 && args[0] == "--tonetest") return ToneTest.Run(args[1], args[2], args.Length > 3 ? double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 3, args.Length > 4 ? double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 0.05);
        if (args.Length > 0 && args[0] == "--snapshot")
        {
            Enumerator = new MMDeviceEnumerator();
            var sw = Stopwatch.StartNew();
            Console.WriteLine(Snapshot().ToJsonString());
            Console.Error.WriteLine("snapshot ms " + sw.ElapsedMilliseconds);
            return 0;
        }
        var t = new Thread(AudioThread) { IsBackground = true };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start(); t.Join();
        _ = Task.Run(MediaLoop);
        Send(new JsonObject { ["event"] = "ready", ["version"] = "1.0.0" });
        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            Commands.Add(line);
        }
        // stdin closed (the app quit or crashed): put turned-down app sessions back before exiting
        bool any; lock (Restore) any = Restore.Count > 0;
        if (any) { Commands.Add("{\"id\":0,\"cmd\":\"restoreSessions\"}"); Thread.Sleep(1200); }
        return 0;
    }

    static readonly System.Collections.Concurrent.BlockingCollection<string> Commands = new();
    static readonly Dictionary<int, float> Restore = new();
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> Ducked = new();

    // Core Audio work runs on MTA threads: one for commands, one for snapshots, one for meters.
    static void StartMta(Action loop)
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try { loop(); }
                catch (Exception ex) { Send(new JsonObject { ["event"] = "log", ["message"] = ex.ToString() }); Thread.Sleep(500); }
            }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
    }

    // v2.6.2: never leave an app at 1% when its audio isn't actually being played back boosted.
    // (2.4.2-2.6.1: a duck left behind by an unclean exit stayed at 1% forever, because the next run saw the volume
    // already "right", never registered it as turned down, and so the engine kept that app silent.)
    static readonly Dictionary<int, long> staleSince = new();
    // v2.6.3: the apps turned down right now are also kept in ducked.json (by process name). If the helper is killed
    // outright (Task Manager, a crash, the app being force-closed), the next start puts any of them still at 1% back.
    // Windows remembers an app's volume across restarts, so a lost duck would otherwise stick even after a reboot.
    static readonly string DuckFile = Path.Combine(Environment.GetEnvironmentVariable("BSP_STATE_DIR") is string sd && sd.Length > 0 ? sd
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Blur Sounds Pro"), "ducked.json");
    static readonly Dictionary<int, string> duckNames = new();
    static bool leftoversDone;
    static string ProcName(int pid) { lock (duckNames) { if (duckNames.TryGetValue(pid, out var n)) return n; } try { using var p = Process.GetProcessById(pid); var n = p.ProcessName.ToLowerInvariant(); lock (duckNames) duckNames[pid] = n; return n; } catch { return null; } }
    static void SaveDucks()
    {
        try
        {
            var o = new JsonObject();
            lock (Restore) foreach (var (p, v) in Restore) { var n = ProcName(p); if (n != null) o[n] = Math.Max(v, (double?)o[n] ?? 0); }
            Directory.CreateDirectory(Path.GetDirectoryName(DuckFile));
            var tmp = DuckFile + ".tmp"; File.WriteAllText(tmp, o.ToJsonString()); File.Move(tmp, DuckFile, true);
        }
        catch { }
    }
    static void RestoreLeftovers()
    {
        JsonObject saved = null;
        try { if (File.Exists(DuckFile)) saved = JsonNode.Parse(File.ReadAllText(DuckFile)) as JsonObject; } catch { }
        if (saved == null || saved.Count == 0) return;
        List<(int pid, AudioSessionControl s, string deviceId)> list; lock (AudioLock) list = Sessions;
        foreach (var (pid, sc, _) in list)
        {
            if (pid <= 0 || Ducked.ContainsKey(pid)) continue;
            var n = ProcName(pid); if (n == null || saved[n] == null) continue;
            float v; try { v = sc.SimpleAudioVolume.Volume; } catch { continue; }
            if (v > 0.0105f) continue;
            float rv = (float)Math.Clamp((double?)saved[n] ?? 1, 0.02, 1);
            try { sc.SimpleAudioVolume.Volume = rv; } catch { continue; }
            Send(new JsonObject { ["event"] = "hearFallback", ["data"] = new JsonObject { ["pid"] = pid, ["reason"] = "left at 1% by a previous run", ["volume"] = rv } });
        }
        SaveDucks();
    }
    static void DuckWatchdog()
    {
        var eng = Eng; long now = DateTime.UtcNow.Ticks;
        if (!leftoversDone) { List<(int pid, AudioSessionControl s, string deviceId)> l0; lock (AudioLock) l0 = Sessions; if (l0 != null && l0.Count > 0) { leftoversDone = true; RestoreLeftovers(); } }
        foreach (var (pid, at) in Ducked.ToArray())
        {
            if (now - at < TimeSpan.TicksPerSecond * 2) continue; // give a fresh duck time to start playing
            var why = eng == null ? "engine not running" : eng.HearProblem(pid);
            if (why == null) continue;
            float rv; lock (Restore) { if (!Restore.TryGetValue(pid, out rv)) rv = 1f; Restore.Remove(pid); }
            Ducked.TryRemove(pid, out _); SaveDucks();
            try { ForPid(pid, x => x.SimpleAudioVolume.Volume = rv); } catch { }
            Send(new JsonObject { ["event"] = "hearFallback", ["data"] = new JsonObject { ["pid"] = pid, ["reason"] = why, ["volume"] = rv } });
        }
        // A session sitting at the 1% duck level on an EQ channel that this run never turned down is a leftover:
        // put it back to full volume (the app turns it down again properly if EQ is still on).
        if (eng == null) return;
        List<(int pid, AudioSessionControl s, string deviceId)> list; lock (AudioLock) list = Sessions;
        if (list == null) return;
        var seen = new HashSet<int>();
        foreach (var (pid, sc, _) in list)
        {
            if (pid <= 0 || Ducked.ContainsKey(pid) || !seen.Add(pid)) continue;
            float v; try { v = sc.SimpleAudioVolume.Volume; } catch { continue; }
            if (v < 0.005f || v > 0.0105f || !eng.IsHearPid(pid)) { staleSince.Remove(pid); continue; }
            if (!staleSince.TryGetValue(pid, out var t0)) { staleSince[pid] = now; continue; }
            if (now - t0 < TimeSpan.TicksPerSecond * 4) continue;
            staleSince.Remove(pid);
            try { ForPid(pid, x => x.SimpleAudioVolume.Volume = 1f); } catch { }
            Send(new JsonObject { ["event"] = "hearFallback", ["data"] = new JsonObject { ["pid"] = pid, ["reason"] = "leftover 1% volume", ["volume"] = 1 } });
        }
    }

    static readonly AutoResetEvent SnapNow = new(false);
    public static Engine Eng;
    static void AudioThread()
    {
        try { Enumerator = new MMDeviceEnumerator(); Eng = new Engine(new MMDeviceEnumerator()) { Emit = Send }; }
        catch (Exception e)
        {
            // Windows Audio service stopped/disabled: tell the app why instead of crashing with an obscure code.
            Console.Error.WriteLine("audio service unavailable: " + e.Message);
            Send(new JsonObject { ["event"] = "fatal", ["code"] = "audio-service", ["message"] = e.Message });
            Environment.Exit(3);
        }
        StartMta(() =>
        {
            var snap = Snapshot();
            Send(new JsonObject { ["event"] = "snapshot", ["data"] = snap });
            SnapNow.WaitOne(1500);
        });
        StartMta(() =>
        {
            JsonObject lv;
            lock (AudioLock) lv = Levels();
            Send(new JsonObject { ["event"] = "levels", ["data"] = lv });
            Thread.Sleep(33); // ~30 Hz meters (UI smooths: instant attack, slow decay)
        });
        StartMta(() => { Thread.Sleep(1000); DuckWatchdog(); }); // v2.6.2
        StartMta(() =>
        {
            var line = Commands.Take();
            Handle(line);
        });
    }

    static readonly bool Debug = Environment.GetEnvironmentVariable("BSP_DEBUG") == "1";
    static void Dbg(string m) { if (Debug) Console.Error.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + m); }

    static void Handle(string line)
    {
        Dbg("handle " + line);
        JsonObject req = null; JsonNode result = null; string err = null;
        try
        {
            req = JsonNode.Parse(line).AsObject();
            var cmd = (string)req["cmd"];
            switch (cmd)
            {
                case "snapshot": result = Snapshot(); break;
                case "setSessionVolume":
                {
                    int sp = (int)req["pid"]; bool duck = req["restore"] != null;
                    // v2.4.2 "EQ what you hear": the engine only scales an app back up once its session really is turned down
                    // (and stops before it is turned back up), so there is never a loud burst while the volume changes.
                    if (!duck) Ducked.TryRemove(sp, out _);
                    ForPid(sp, s => s.SimpleAudioVolume.Volume = Clamp((float)(double)req["volume"]));
                    if (duck) Ducked[sp] = DateTime.UtcNow.AddMilliseconds(250).Ticks; // let audio captured before the change drain first
                    // a session turned down for "EQ what you hear" is put back if the app goes away without doing it
                    lock (Restore) { if (duck) Restore[sp] = Clamp((float)(double)req["restore"]); else Restore.Remove(sp); }
                    SaveDucks();
                    break;
                }
                case "restoreSessions": Ducked.Clear(); lock (Restore) { foreach (var (rp, rv) in Restore.ToList()) { try { ForPid(rp, s => s.SimpleAudioVolume.Volume = rv); } catch { } } Restore.Clear(); } SaveDucks(); break;
                case "setSessionMute": ForPid((int)req["pid"], s => s.SimpleAudioVolume.Mute = (bool)req["mute"]); break;
                case "setDeviceVolume": Dev((string)req["deviceId"]).AudioEndpointVolume.MasterVolumeLevelScalar = Clamp((float)(double)req["volume"]); break;
                case "setDeviceMute": Dev((string)req["deviceId"]).AudioEndpointVolume.Mute = (bool)req["mute"]; break;
                case "setDefaultDevice": PolicyConfig.SetDefault((string)req["deviceId"], (bool?)req["communications"] ?? true); break;
                case "setDeviceRate": result = PolicyConfig.SetRate((string)req["deviceId"], (int)req["rate"]); break;
                case "setMicMeter": break; // v2: the engine owns the mic capture
                case "engineConfig": Eng.Configure(req["config"]); break;
                case "engineStatus": result = Eng.Status(); break;
                case "saveClip": result = Eng.SaveClip((string)req["path"], (double)req["seconds"]); break;
                case "recStart": Eng.RecStart((string)req["path"]); break;
                case "recStop": result = Eng.RecStop(); break;
                case "engineReset": Eng.Reset(); break;
                case "setAppOutput": result = AppRouting.Set((int)req["pid"], (string)req["deviceId"], (string)req["flow"] ?? "render"); break;
                case "getAppOutput": result = AppRouting.Get((int)req["pid"], (string)req["flow"] ?? "render"); break;
                case "clearAppOutputs": AppRouting.ClearAll(); break;
                case "mediaControl": _ = MediaControl((string)req["action"]); break;
                case "ping": result = "pong"; break;
                case "sysStats": result = SysStats.Get((string)req["pingHost"]); break;
                case "refresh": SnapNow.Set(); break;
                // v2.6.0 voice changer calibration
                case "vcRecStart": Eng.CalStart((string)req["path"], (string)req["rawPath"], (double?)req["maxSec"] ?? 35); break;
                case "vcRecStop": result = Eng.CalStop(); break;
                case "vcRecState": result = Eng.CalState(); break;
                case "vcCalibrate":
                {
                    var rq = req.DeepClone();
                    var th = new Thread(() =>
                    {
                        JsonNode res;
                        try { res = Calib.Run(rq, (t, p) => Send(new JsonObject { ["event"] = "vcCalib", ["data"] = new JsonObject { ["stage"] = t, ["pct"] = Math.Round(p, 3) } })); }
                        catch (Exception e) { res = new JsonObject { ["error"] = e.Message }; }
                        Send(new JsonObject { ["event"] = "vcCalib", ["data"] = new JsonObject { ["done"] = true, ["result"] = res } });
                    }) { IsBackground = true, Name = "bsp-calib" };
                    th.SetApartmentState(ApartmentState.MTA); th.Start(); result = "started"; break;
                }
                default: err = "unknown command " + cmd; break;
            }
        }
        catch (Exception ex) { err = ex.Message; }
        if (req != null && req["id"] != null)
        {
            var o = new JsonObject { ["id"] = req["id"].GetValue<int>(), ["ok"] = err == null };
            if (result != null) o["result"] = result;
            if (err != null) o["error"] = err;
            Send(o);
        }
    }

    static float Clamp(float v) => Math.Max(0f, Math.Min(1f, v));

    static MMDevice Dev(string id)
    {
        if (string.IsNullOrEmpty(id)) return Enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return Enumerator.GetDevice(id);
    }

    // Diagnostic: does process loopback still capture an app whose session is muted / at 0 volume?
    static int LoopMuteTest(int pid)
    {
        var en = new MMDeviceEnumerator(); var ss = new List<AudioSessionControl>();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) { var sm = d.AudioSessionManager; sm.RefreshSessions(); for (int i = 0; i < sm.Sessions.Count; i++) if ((int)sm.Sessions[i].GetProcessID == pid) ss.Add(sm.Sessions[i]); }
        var ring = new FloatRing(48000 * 4); var pc = new ProcessCapture(pid, ring); pc.Start(); var buf = new float[48000 * 4];
        float Measure(int ms) { Thread.Sleep(300); ring.Read(buf, ring.Count, 48000 * 8); Thread.Sleep(ms); int n = ring.Count; ring.Read(buf, n, 48000 * 8); float pk = 0; for (int i = 0; i < n; i++) pk = Math.Max(pk, Math.Abs(buf[i])); return pk; }
        string Db(float v) => v > 0 ? (20 * Math.Log10(v)).ToString("F1") + " dB" : "silent";
        Console.WriteLine($"sessions for pid {pid}: {ss.Count}");
        Console.WriteLine("normal:        " + Db(Measure(1500)));
        foreach (var s in ss) s.SimpleAudioVolume.Mute = true; Console.WriteLine("session muted: " + Db(Measure(1500)));
        foreach (var s in ss) { s.SimpleAudioVolume.Mute = false; s.SimpleAudioVolume.Volume = 0f; } Console.WriteLine("volume 0:      " + Db(Measure(1500)));
        foreach (var s in ss) s.SimpleAudioVolume.Volume = 0.1f; Console.WriteLine("volume 0.1:    " + Db(Measure(1500)));
        foreach (var s in ss) s.SimpleAudioVolume.Volume = 1f; Console.WriteLine("restored:      " + Db(Measure(1500)));
        pc.Dispose(); return 0;
    }

    static void ForPid(int pid, Action<AudioSessionControl> act)
    {
        int n = 0;
        List<(int pid, AudioSessionControl s, string deviceId)> list;
        lock (AudioLock) list = Sessions;
        foreach (var (p, s, _) in list) if (p == pid) { try { act(s); n++; } catch { } }
        if (n == 0) throw new Exception("no session for pid " + pid);
    }

    static void DisposeList(List<MMDevice> l) { foreach (var d in l) { try { d.Dispose(); } catch { } } l.Clear(); }

    static JsonObject Snapshot()
    {
        var newRender = new List<MMDevice>(); var newCapture = new List<MMDevice>();
        var newSessions = new List<(int pid, AudioSessionControl s, string deviceId)>();
        string defRender = null, defCapture = null, defCommsCapture = null;
        try { defRender = Enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
        try { defCapture = Enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID; } catch { }
        try { defCommsCapture = Enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID; } catch { }
        var outputs = new JsonArray(); var inputs = new JsonArray();
        foreach (var d in Enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) { newRender.Add(d); outputs.Add(DevJson(d, d.ID == defRender)); }
        foreach (var d in Enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) { newCapture.Add(d); inputs.Add(DevJson(d, d.ID == defCapture, d.ID == defCommsCapture)); }

        var apps = new Dictionary<int, JsonObject>();
        foreach (var d in newRender)
        {
            SessionCollection sc;
            try { var m = d.AudioSessionManager; m.RefreshSessions(); sc = m.Sessions; } catch { continue; }
            for (int i = 0; i < sc.Count; i++)
            {
                var s = sc[i];
                try
                {
                    if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                    int pid = (int)s.GetProcessID;
                    newSessions.Add((pid, s, d.ID));
                    if (!apps.TryGetValue(pid, out var a))
                    {
                        var info = ProcInfo(pid, s);
                        a = new JsonObject
                        {
                            ["pid"] = pid,
                            ["process"] = info.name,
                            ["name"] = info.display,
                            ["path"] = info.path,
                            ["volume"] = s.SimpleAudioVolume.Volume,
                            ["muted"] = s.SimpleAudioVolume.Mute,
                            ["active"] = false,
                            ["system"] = s.IsSystemSoundsSession,
                            ["devices"] = new JsonArray()
                        };
                        apps[pid] = a;
                    }
                    if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) a["active"] = true;
                    ((JsonArray)a["devices"]).Add(d.ID);
                }
                catch { }
            }
        }
        var arr = new JsonArray();
        foreach (var a in apps.Values) arr.Add(a);
        List<MMDevice> oldR, oldC;
        lock (AudioLock)
        {
            oldR = RenderDevices; oldC = CaptureDevices;
            RenderDevices = newRender; CaptureDevices = newCapture; Sessions = newSessions;
            DefaultRenderId = defRender;
        }
        DisposeList(oldR); DisposeList(oldC);
        return new JsonObject
        {
            ["outputs"] = outputs,
            ["inputs"] = inputs,
            ["defaultOutput"] = defRender,
            ["defaultInput"] = defCapture,
            ["defaultCommsInput"] = defCommsCapture,
            ["sessions"] = arr,
            ["routingSupported"] = AppRouting.Supported
        };
    }

    static JsonObject DevJson(MMDevice d, bool isDefault, bool isComms = false)
    {
        var o = new JsonObject { ["id"] = d.ID, ["name"] = d.FriendlyName, ["default"] = isDefault, ["comms"] = isComms };
        try { o["volume"] = d.AudioEndpointVolume.MasterVolumeLevelScalar; o["muted"] = d.AudioEndpointVolume.Mute; } catch { }
        // v2.4.1: the endpoint's Windows format (Sound settings > Advanced). Hi-Fi Cable has no rate converter, so its two sides must match.
        try { if (d.Properties[PropertyKeys.PKEY_AudioEngine_DeviceFormat].Value is byte[] f && f.Length >= 16) { o["rate"] = BitConverter.ToInt32(f, 4); o["channels"] = BitConverter.ToUInt16(f, 2); o["bits"] = BitConverter.ToUInt16(f, 14); } } catch { }
        return o;
    }

    // v2.3: cache is keyed by pid + process start time, so a restarted app (or a reused pid) is re-identified.
    static readonly Dictionary<int, (string name, string display, string path, long started)> ProcCache = new();
    // Audio that plays from a helper/host process belongs to the app that launched it (WebView2, CEF, Qt WebEngine...).
    static readonly HashSet<string> HostProcs = new(StringComparer.OrdinalIgnoreCase) { "msedgewebview2", "CefSharp.BrowserSubprocess", "QtWebEngineProcess", "steamwebhelper", "CefSubprocess", "cef_subprocess", "WebViewHost" };
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PBI pbi, int len, out int ret);
    [StructLayout(LayoutKind.Sequential)] struct PBI { public IntPtr r1, peb, r2a, r2b, pid, parent; }
    static int ParentPid(Process p) { try { var b = new PBI(); return NtQueryInformationProcess(p.Handle, 0, ref b, Marshal.SizeOf(b), out _) == 0 ? (int)b.parent : 0; } catch { return 0; } }
    static long StartTicks(int pid) { try { using var p = Process.GetProcessById(pid); return p.StartTime.Ticks; } catch { return 0; } }
    static (string name, string display, string path) ProcInfo(int pid, AudioSessionControl s)
    {
        if (pid == 0 || s.IsSystemSoundsSession) return ("System", "System sounds", null);
        long st = StartTicks(pid);
        if (ProcCache.TryGetValue(pid, out var c) && c.started == st) return (c.name, c.display, c.path);
        string name = "pid " + pid, display = null, path = null;
        try
        {
            var p = Process.GetProcessById(pid);
            // climb out of host/helper processes to the owning app (max 4 levels)
            for (int k = 0; k < 4 && HostProcs.Contains(p.ProcessName); k++)
            {
                int pp = ParentPid(p); if (pp <= 4) break;
                try { var par = Process.GetProcessById(pp); if (par.StartTime > p.StartTime) break; p.Dispose(); p = par; } catch { break; }
            }
            name = p.ProcessName;
            try { path = p.MainModule?.FileName; display = p.MainModule?.FileVersionInfo?.FileDescription; } catch { }
            if (string.IsNullOrWhiteSpace(display)) { try { display = p.MainWindowTitle; } catch { } }
            p.Dispose();
        }
        catch { }
        var dn = s.DisplayName;
        if (!string.IsNullOrWhiteSpace(dn) && !dn.StartsWith("@")) display = dn;
        if (string.IsNullOrWhiteSpace(display)) display = name;
        var r = (name, display.Trim(), path);
        ProcCache[pid] = (r.name, r.Item2, r.path, st);
        return r;
    }

    static JsonObject Levels()
    {
        var o = new JsonObject();
        var per = new Dictionary<int, float>();
        foreach (var (pid, s, _) in Sessions)
        {
            try { var v = s.AudioMeterInformation.MasterPeakValue; per[pid] = Math.Max(per.TryGetValue(pid, out var e) ? e : 0, v); } catch { }
        }
        var sess = new JsonObject();
        foreach (var kv in per) sess[kv.Key.ToString()] = Math.Round(kv.Value, 3);
        o["sessions"] = sess;
        var el = Eng?.Levels();
        o["mic"] = el != null ? Math.Max(Math.Round(MicPeak, 3), (double)el["micPre"]) : Math.Round(MicPeak, 3);
        MicPeak *= 0.6f;
        if (el != null) o["engine"] = el;
        try
        {
            var def = RenderDevices.FirstOrDefault(d => d.ID == DefaultRenderId);
            o["master"] = def != null ? Math.Round(def.AudioMeterInformation.MasterPeakValue, 3) : 0;
        }
        catch { }
        return o;
    }

    static void SetMicMeter(string id)
    {
        if (MicCaptureId == id && MicCapture != null) return;
        try { MicCapture?.StopRecording(); MicCapture?.Dispose(); } catch { }
        MicCapture = null; MicCaptureId = id;
        if (string.IsNullOrEmpty(id)) return;
        var dev = Enumerator.GetDevice(id);
        var cap = new WasapiCapture(dev, true, 50);
        cap.DataAvailable += (s, e) =>
        {
            var fmt = cap.WaveFormat; float peak = 0;
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32))
            {
                for (int i = 0; i + 4 <= e.BytesRecorded; i += 4) { var v = Math.Abs(BitConverter.ToSingle(e.Buffer, i)); if (v > peak) peak = v; }
            }
            else if (fmt.BitsPerSample == 16)
            {
                for (int i = 0; i + 2 <= e.BytesRecorded; i += 2) { var v = Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f); if (v > peak) peak = v; }
            }
            if (peak > MicPeak) MicPeak = Math.Min(1f, peak);
        };
        cap.StartRecording();
        MicCapture = cap;
    }

    // ---------- media sessions / focused window ----------
    static GlobalSystemMediaTransportControlsSessionManager Gsmtc;
    static async Task MediaLoop()
    {
        while (true)
        {
            try
            {
                Gsmtc ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                var o = new JsonObject();
                var sessions = Gsmtc.GetSessions();
                GlobalSystemMediaTransportControlsSession pick = null;
                // Prefer a playing session, Spotify first.
                foreach (var s in sessions.OrderByDescending(x => x.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase)))
                {
                    var pi = s.GetPlaybackInfo();
                    if (pi.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) { pick = s; break; }
                }
                pick ??= Gsmtc.GetCurrentSession();
                if (pick != null)
                {
                    var props = await pick.TryGetMediaPropertiesAsync();
                    var pb = pick.GetPlaybackInfo();
                    var tl = pick.GetTimelineProperties();
                    o["app"] = pick.SourceAppUserModelId;
                    o["title"] = props?.Title ?? "";
                    o["artist"] = props?.Artist ?? "";
                    o["album"] = props?.AlbumTitle ?? "";
                    o["status"] = pb.PlaybackStatus.ToString().ToLowerInvariant();
                    o["position"] = tl.Position.TotalSeconds;
                    o["duration"] = (tl.EndTime - tl.StartTime).TotalSeconds;
                    o["updated"] = tl.LastUpdatedTime.ToUnixTimeMilliseconds();
                }
                var fg = Foreground();
                o["focus"] = fg;
                var js = o.ToJsonString();
                var key = (string)o["title"] + "|" + (string)o["artist"] + "|" + (string)o["status"] + "|" + fg?.ToJsonString();
                if (key != LastMediaJson || (DateTime.UtcNow - LastMediaSent).TotalSeconds > 5)
                { LastMediaJson = key; LastMediaSent = DateTime.UtcNow; Send(new JsonObject { ["event"] = "media", ["data"] = JsonNode.Parse(js) }); }
            }
            catch (Exception ex) { Send(new JsonObject { ["event"] = "log", ["message"] = "media: " + ex.Message }); Gsmtc = null; await Task.Delay(5000); }
            await Task.Delay(1000);
        }
    }

    static async Task MediaControl(string action)
    {
        try
        {
            Gsmtc ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var s = Gsmtc.GetCurrentSession(); if (s == null) return;
            switch (action)
            {
                case "toggle": await s.TryTogglePlayPauseAsync(); break;
                case "next": await s.TrySkipNextAsync(); break;
                case "prev": await s.TrySkipPreviousAsync(); break;
            }
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    static JsonObject Foreground()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        GetWindowThreadProcessId(h, out var pid);
        var sb = new StringBuilder(512); GetWindowText(h, sb, 512);
        string name = null, desc = null;
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; try { desc = p.MainModule?.FileVersionInfo?.FileDescription; } catch { } } catch { }
        long started = 0; try { using var p2 = Process.GetProcessById((int)pid); started = new DateTimeOffset(p2.StartTime).ToUnixTimeMilliseconds(); } catch { }
        return new JsonObject { ["process"] = name, ["name"] = string.IsNullOrWhiteSpace(desc) ? name : desc, ["title"] = sb.ToString(), ["started"] = started };
    }
}

// Set Windows default endpoint (IPolicyConfig, used by many audio switchers).
static class PolicyConfig
{
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr fmt);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out IntPtr fmt);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFmt, IntPtr mixFmt);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility(IntPtr a, int b);
    }
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] class CPolicyConfigClient { }

    public static void SetDefault(string id, bool comms)
    {
        var pc = (IPolicyConfig)new CPolicyConfigClient();
        Marshal.ThrowExceptionForHR(pc.SetDefaultEndpoint(id, 0)); // console
        Marshal.ThrowExceptionForHR(pc.SetDefaultEndpoint(id, 1)); // multimedia
        if (comms) Marshal.ThrowExceptionForHR(pc.SetDefaultEndpoint(id, 2)); // communications
        Marshal.ReleaseComObject(pc);
    }
    // v2.4.1: change an endpoint's shared-mode sample rate (same as Sound settings > Properties > Advanced > Default Format).
    static IntPtr WithRate(IntPtr src, int rate)
    {
        int cb = Marshal.ReadInt16(src, 16); int size = 18 + (Marshal.ReadInt16(src, 0) == unchecked((short)0xFFFE) ? Math.Max(cb, 22) : cb);
        var mem = Marshal.AllocCoTaskMem(size); var tmp = new byte[size]; Marshal.Copy(src, tmp, 0, size); Marshal.Copy(tmp, 0, mem, size);
        int align = Marshal.ReadInt16(mem, 12); Marshal.WriteInt32(mem, 4, rate); Marshal.WriteInt32(mem, 8, rate * align);
        return mem;
    }
    public static JsonObject SetRate(string id, int rate)
    {
        var pc = (IPolicyConfig)new CPolicyConfigClient(); IntPtr df = IntPtr.Zero, mf = IntPtr.Zero, nd = IntPtr.Zero, nm = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(pc.GetDeviceFormat(id, 0, out df)); Marshal.ThrowExceptionForHR(pc.GetMixFormat(id, out mf));
            int before = Marshal.ReadInt32(df, 4); if (before == rate) return new JsonObject { ["ok"] = true, ["before"] = before, ["rate"] = rate, ["changed"] = false };
            nd = WithRate(df, rate); nm = WithRate(mf, rate);
            int hr = pc.SetDeviceFormat(id, nd, nm);
            return new JsonObject { ["ok"] = hr == 0, ["before"] = before, ["rate"] = rate, ["changed"] = hr == 0, ["hr"] = hr == 0 ? null : "0x" + hr.ToString("X8") };
        }
        finally { foreach (var p in new[] { df, mf, nd, nm }) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p); Marshal.ReleaseComObject(pc); }
    }
}

// Per-app output device (same mechanism as Windows "App volume and device preferences").
static unsafe class AppRouting
{
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string s, int len, out IntPtr h);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr h);
    [DllImport("combase.dll")] static extern IntPtr WindowsGetStringRawBuffer(IntPtr h, out uint len);

    const string RenderIface = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    const string CaptureIface = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";
    const string Token = @"\\?\SWD#MMDEVAPI#";
    static IntPtr Factory;
    static bool Tried;

    public static bool Supported { get { Init(); return Factory != IntPtr.Zero; } }

    static void Init()
    {
        if (Tried) return; Tried = true;
        try
        {
            WindowsCreateString("Windows.Media.Internal.AudioPolicyConfig", "Windows.Media.Internal.AudioPolicyConfig".Length, out var cls);
            var iid = new Guid("ab3d4648-e242-459f-b02f-541c70306324"); // 21H2+ variant
            if (RoGetActivationFactory(cls, ref iid, out var f) == 0) Factory = f;
            WindowsDeleteString(cls);
        }
        catch { }
    }

    // vtable: IUnknown(3) + IInspectable(3) + 19 unrelated methods, then Set/Get/ClearAll.
    const int SetIdx = 25, GetIdx = 26, ClearIdx = 27;
    static IntPtr Slot(int i) => (*(IntPtr**)Factory)[i];

    public static JsonNode Set(int pid, string deviceId, string flow)
    {
        Init(); if (Factory == IntPtr.Zero) throw new Exception("per-app routing not supported on this Windows build");
        int f = flow == "capture" ? 1 : 0;
        IntPtr h = IntPtr.Zero;
        if (!string.IsNullOrEmpty(deviceId))
        {
            var full = Token + deviceId + (f == 1 ? CaptureIface : RenderIface);
            WindowsCreateString(full, full.Length, out h);
        }
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr, int>)Slot(SetIdx);
        int hr1 = fn(Factory, (uint)pid, f, 0, h); // eConsole
        int hr2 = fn(Factory, (uint)pid, f, 1, h); // eMultimedia
        if (h != IntPtr.Zero) WindowsDeleteString(h);
        if (hr1 != 0) Marshal.ThrowExceptionForHR(hr1);
        return hr2;
    }

    public static JsonNode Get(int pid, string flow)
    {
        Init(); if (Factory == IntPtr.Zero) return null;
        int f = flow == "capture" ? 1 : 0;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr*, int>)Slot(GetIdx);
        IntPtr h;
        int hr = fn(Factory, (uint)pid, f, 1, &h);
        if (hr != 0 || h == IntPtr.Zero) return null;
        var raw = WindowsGetStringRawBuffer(h, out var len);
        var s = Marshal.PtrToStringUni(raw, (int)len);
        WindowsDeleteString(h);
        // strip token/interface suffix -> MMDevice ID
        if (s.StartsWith(Token)) s = s.Substring(Token.Length);
        var hash = s.LastIndexOf("#{", StringComparison.Ordinal);
        if (hash > 0) s = s.Substring(0, hash);
        return s;
    }

    public static void ClearAll()
    {
        Init(); if (Factory == IntPtr.Zero) return;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(ClearIdx);
        fn(Factory);
    }
}
