// KSP debug bridge: a local TCP server (127.0.0.1 only) through which an external script
// drives the game and reads its state. A request is one line: command and arguments separated by tabs.
// The response is one line of JSON. Client: tools/kspdbg.py, MCP server: tools/kspmcp.py.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using KSP.UI.Screens;
using UnityEngine;
using UnityEngine.Rendering;

namespace DebugBridge
{
    internal class Request
    {
        public string[] a;
        public string response;
        public readonly ManualResetEvent done = new ManualResetEvent(false);
        public void Done(string json) { response = json; done.Set(); }
    }

    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class DebugBridgeAddon : MonoBehaviour
    {
        const int Port = 48653;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        readonly Queue<Request> queue = new Queue<Request>();
        TcpListener listener;
        Thread thread;
        volatile bool running;
        // held control inputs
        float cPitch, cYaw, cRoll; bool holdCtl; float cThrottle = -1f;
        Vessel hooked;
        float spinRate;
        // per-frame telemetry recording
        readonly List<string> rec = new List<string>(); float recEvery; float recNext; bool recOn;

        void Awake()
        {
            DontDestroyOnLoad(gameObject);
            Application.runInBackground = true;
            running = true;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
                thread = new Thread(Serve) { IsBackground = true, Name = "DebugBridge" };
                thread.Start();
                Debug.Log("[DebugBridge] слушаю 127.0.0.1:" + Port);
            }
            catch (Exception e) { Debug.LogError("[DebugBridge] не удалось открыть порт: " + e); }
        }

        void OnDestroy()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
        }

        void Serve()
        {
            while (running)
            {
                TcpClient c = null;
                try
                {
                    c = listener.AcceptTcpClient();
                    using (var s = c.GetStream())
                    using (var r = new StreamReader(s, new UTF8Encoding(false)))
                    using (var w = new StreamWriter(s, new UTF8Encoding(false)))
                    {
                        string line;
                        while ((line = r.ReadLine()) != null)
                        {
                            var req = new Request { a = line.Split('\t') };
                            lock (queue) queue.Enqueue(req);
                            string resp = req.done.WaitOne(120000) ? req.response : Err("таймаут главного потока");
                            w.Write(resp.Replace("\n", " ") + "\n");
                            w.Flush();
                        }
                    }
                }
                catch (Exception) { }
                finally { try { if (c != null) c.Close(); } catch { } }
            }
        }

        // perf: frame times since the previous perf call (ms), for profiling while playing
        readonly List<float> perfFrames = new List<float>(4096);
        int perfGc0 = -1, perfGc1 = -1, perfGc2 = -1;
        float perfSince;

        void Update()
        {
            if (perfFrames.Count < 200000) perfFrames.Add(Time.unscaledDeltaTime * 1000f);
            ModProf.Tick();
            while (true)
            {
                Request req;
                lock (queue) { if (queue.Count == 0) break; req = queue.Dequeue(); }
                try { Handle(req); }
                catch (Exception e) { req.Done(Err(e.GetType().Name + ": " + e.Message + " @ " + (e.StackTrace ?? "").Split('\n')[0].Trim())); }
            }
            if (spinRate != 0f && FlightCamera.fetch != null) FlightCamera.fetch.camHdg += spinRate * Mathf.Deg2Rad;
            // bind control inputs to the active vessel
            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null && FlightGlobals.ActiveVessel != hooked)
            {
                if (hooked != null) hooked.OnFlyByWire -= Fly;
                hooked = FlightGlobals.ActiveVessel;
                hooked.OnFlyByWire += Fly;
            }
            if (recOn && HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null && Time.time >= recNext)
            {
                recNext = Time.time + recEvery;
                if (rec.Count < 20000) rec.Add(Telemetry(FlightGlobals.ActiveVessel, false));
            }
        }

        void Fly(FlightCtrlState s)
        {
            if (holdCtl) { s.pitch = cPitch; s.yaw = cYaw; s.roll = cRoll; }
            if (cThrottle >= 0f) s.mainThrottle = cThrottle;
        }

        // ---------- JSON ----------
        static string Q(string s)
        {
            if (s == null) return "null";
            var b = new StringBuilder("\"");
            foreach (char ch in s)
            {
                if (ch == '"') b.Append("\\\""); else if (ch == '\\') b.Append("\\\\");
                else if (ch == '\n') b.Append("\\n"); else if (ch == '\r') b.Append("\\r"); else if (ch == '\t') b.Append("\\t");
                else if (ch < 32) b.Append("\\u" + ((int)ch).ToString("x4")); else b.Append(ch);
            }
            return b.Append('"').ToString();
        }
        static string N(double v) { return double.IsNaN(v) || double.IsInfinity(v) ? "null" : v.ToString("0.######", Inv); }
        static string V(Vector3d v) { return "[" + N(v.x) + "," + N(v.y) + "," + N(v.z) + "]"; }
        static string B(bool v) { return v ? "true" : "false"; }
        static string Err(string m) { return "{\"ok\":false,\"error\":" + Q(m) + "}"; }
        static string Ok(string body) { return "{\"ok\":true" + (string.IsNullOrEmpty(body) ? "" : "," + body) + "}"; }
        static float F(string s) { return float.Parse(s, Inv); }

        // ---------- commands ----------
        void Handle(Request r)
        {
            string[] a = r.a;
            string cmd = a[0].Trim().ToLowerInvariant();
            switch (cmd)
            {
                case "ping": r.Done(Ok("\"pong\":true")); return;
                case "status": r.Done(Ok(Status())); return;
                case "newgame": NewGame(a[1], a.Length > 2 && a[2] == "force"); r.Done(Ok("")); return;
                case "loadsave": LoadSave(a[1]); r.Done(Ok("")); return;
                case "scene": HighLogic.LoadScene((GameScenes)Enum.Parse(typeof(GameScenes), a[1], true)); r.Done(Ok("")); return;
                case "launch": Launch(a[1], a.Length > 2 ? a[2] : "LaunchPad"); r.Done(Ok("")); return;
                case "telemetry": r.Done(HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null ? Ok(Telemetry(FlightGlobals.ActiveVessel, true).Trim('{', '}')) : Err("нет активного аппарата")); return;
                case "parts": r.Done(Ok("\"parts\":" + Parts())); return;
                case "stage": StageManager.ActivateNextStage(); r.Done(Ok("\"stage\":" + StageManager.CurrentStage)); return;
                case "throttle": cThrottle = F(a[1]); if (HighLogic.LoadedSceneIsFlight) FlightInputHandler.state.mainThrottle = Mathf.Clamp01(cThrottle); r.Done(Ok("")); return;
                case "ctl":
                    if (a.Length < 4 || a[1] == "off") { holdCtl = false; cPitch = cYaw = cRoll = 0; }
                    else { cPitch = F(a[1]); cYaw = F(a[2]); cRoll = F(a[3]); holdCtl = true; }
                    r.Done(Ok("")); return;
                case "group":
                    {
                        var g = (KSPActionGroup)Enum.Parse(typeof(KSPActionGroup), a[1], true);
                        var v = FlightGlobals.ActiveVessel;
                        if (a.Length > 2 && a[2] != "toggle") v.ActionGroups.SetGroup(g, a[2] == "1" || a[2] == "on" || a[2] == "true"); else v.ActionGroups.ToggleGroup(g);
                        r.Done(Ok("\"state\":" + B(v.ActionGroups[g]))); return;
                    }
                case "sasmode":
                    {
                        var v = FlightGlobals.ActiveVessel;
                        v.ActionGroups.SetGroup(KSPActionGroup.SAS, true);
                        var m = (VesselAutopilot.AutopilotMode)Enum.Parse(typeof(VesselAutopilot.AutopilotMode), a[1], true);
                        r.Done(Ok("\"set\":" + B(v.Autopilot.SetMode(m)))); return;
                    }
                case "warp": TimeWarp.SetRate(int.Parse(a[1]), a.Length > 2 && a[2] == "instant"); r.Done(Ok("\"index\":" + TimeWarp.CurrentRateIndex)); return;
                case "physwarp": TimeWarp.fetch.Mode = TimeWarp.Modes.LOW; TimeWarp.SetRate(int.Parse(a[1]), true); r.Done(Ok("")); return;
                case "revert": FlightDriver.RevertToLaunch(); r.Done(Ok("")); return;
                case "orbit":
                    {
                        // put the active vessel into a circular orbit of its body: altitude in km (like "Set Orbit" in the debug menu)
                        CelestialBody b = FlightGlobals.ActiveVessel.mainBody;
                        double sma = b.Radius + F(a[1]) * 1000.0;
                        FlightGlobals.fetch.SetShipOrbit(b.flightGlobalsIndex, 0.0, sma, 0.0, 0.0, 0.0, 0.0, 0.0);
                        r.Done(Ok("\"sma\":" + sma.ToString(System.Globalization.CultureInfo.InvariantCulture))); return;
                    }
                case "spin": spinRate = F(a[1]); r.Done(Ok("")); return;   // spin the camera: degrees per frame, 0 stops
                case "eva":
                    {
                        // send the first crew member on EVA; the kerbal becomes the active vessel
                        Vessel v = FlightGlobals.ActiveVessel;
                        foreach (Part p in v.parts)
                        {
                            if (p.protoModuleCrew.Count == 0 || p.airlock == null) continue;
                            ProtoCrewMember c = p.protoModuleCrew[0];
                            KerbalEVA k = FlightEVA.fetch.spawnEVA(c, p, p.airlock, true);
                            r.Done(k != null ? Ok("\"kerbal\":" + Q(c.name)) : Err("выход не удался"));
                            return;
                        }
                        r.Done(Err("нет детали с экипажем и люком")); return;
                    }
                case "switch":
                    {
                        // switch to a vessel by part of its name
                        foreach (Vessel v in FlightGlobals.Vessels)
                            if (v.vesselName.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) >= 0 || v.vesselType.ToString().Equals(a[1], StringComparison.OrdinalIgnoreCase))
                            { FlightGlobals.SetActiveVessel(v); r.Done(Ok("\"vessel\":" + Q(v.vesselName))); return; }
                        r.Done(Err("аппарат не найден")); return;
                    }
                case "camera": CameraCmd(a); r.Done(Ok(CameraState())); return;
                case "cameras": r.Done(Ok("\"cameras\":" + Cameras())); return;
                case "camset":
                    {
                        // camset <camera name> <depthmode|hdr|enabled|msaa> <value>; depthmode: None, Depth, DepthNormals, MotionVectors, comma-separated
                        int n = 0;
                        foreach (Camera c in Camera.allCameras)
                        {
                            if (c.name != a[1]) continue;
                            n++;
                            string k = a[2].ToLowerInvariant();
                            if (k == "depthmode") c.depthTextureMode = (DepthTextureMode)Enum.Parse(typeof(DepthTextureMode), a[3], true);
                            else if (k == "hdr") c.allowHDR = a[3] == "1";
                            else if (k == "msaa") c.allowMSAA = a[3] == "1";
                            else if (k == "enabled") c.enabled = a[3] == "1";
                            else throw new Exception("неизвестное свойство: " + k);
                        }
                        r.Done(n > 0 ? Ok("\"cameras\":" + n) : Err("камера не найдена: " + a[1])); return;
                    }
                case "shot": StartCoroutine(Shot(r, a[1], a.Length > 2 && a[2] == "png")); return;
                case "dumptex": StartCoroutine(DumpTex(r, a[1], a[2], a.Length > 3 ? a[3] : "color")); return;
                case "rec":
                    if (a[1] == "start") { rec.Clear(); recEvery = a.Length > 2 ? F(a[2]) : 0.5f; recNext = 0; recOn = true; r.Done(Ok("")); }
                    else if (a[1] == "stop") { recOn = false; r.Done(Ok("\"n\":" + rec.Count)); }
                    else { r.Done(Ok("\"n\":" + rec.Count + ",\"rows\":[" + string.Join(",", rec.ToArray()) + "]")); }
                    return;
                case "deploy":   // extend (or retract: deploy off) all deployable parts: solar panels, antennas
                {
                    int n = 0; bool ext = a.Length < 2 || a[1] != "off";
                    foreach (Part p in FlightGlobals.ActiveVessel.parts)
                        foreach (PartModule m in p.Modules)
                        {
                            var d = m as ModuleDeployablePart;
                            if (d == null) continue;
                            if (ext) d.Extend(); else d.Retract();
                            n++;
                        }
                    r.Done(Ok("\"count\":" + n)); return;
                }
                case "nodes":   // attach nodes of the vessel's parts: position in part axes and what is attached
                {
                    var b = new StringBuilder();
                    List<Part> nps = HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null ? EditorLogic.fetch.ship.parts
                        : FlightGlobals.ActiveVessel != null ? FlightGlobals.ActiveVessel.parts : null;
                    if (nps == null || nps.Count == 0) throw new Exception("нет аппарата (нужен ангар или полёт)");
                    foreach (Part p in nps)
                    {
                        if (a.Length > 1 && (p.partInfo == null || p.partInfo.name.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) < 0)) continue;
                        b.Append((p.partInfo != null ? p.partInfo.name : p.name) + ": ");
                        foreach (AttachNode n in p.attachNodes)
                            b.Append(n.id + "(" + n.position.x.ToString("0.###", Inv) + "," + n.position.y.ToString("0.###", Inv) + "," + n.position.z.ToString("0.###", Inv) + ")"
                                + (n.attachedPart != null ? "->" + (n.attachedPart.partInfo != null ? n.attachedPart.partInfo.name : "?") : "") + " ");
                        b.Append("| ");
                    }
                    r.Done(Ok("\"value\":" + Q(b.ToString()))); return;
                }
                case "check":   // check [tolerance_m] — are all parts connected (editor or flight) and are there gaps between nodes
                {
                    float tol = a.Length > 1 ? F(a[1]) : 0.05f;
                    List<Part> ps = HighLogic.LoadedSceneIsEditor && EditorLogic.fetch != null ? EditorLogic.fetch.ship.parts
                        : FlightGlobals.ActiveVessel != null ? FlightGlobals.ActiveVessel.parts : null;
                    if (ps == null || ps.Count == 0) throw new Exception("нет аппарата (нужен ангар или полёт)");
                    var bad = new List<string>();
                    int stack = 0, surf = 0;
                    Part root = ps[0].localRoot ?? ps[0];
                    foreach (Part p in ps)
                    {
                        string nm = p.partInfo != null ? p.partInfo.name : p.name;
                        if (p.parent == null)
                        {
                            if (p != root) bad.Add(nm + ": без родителя");
                            continue;
                        }
                        string pn = p.parent.partInfo != null ? p.parent.partInfo.name : p.parent.name;
                        AttachNode mine = p.FindAttachNodeByPart(p.parent), theirs = p.parent.FindAttachNodeByPart(p);
                        if (mine != null && theirs != null)
                        {
                            stack++;
                            float d = Vector3.Distance(p.transform.TransformPoint(mine.position), p.parent.transform.TransformPoint(theirs.position));
                            if (d > tol) bad.Add(nm + "." + mine.id + " ↔ " + pn + "." + theirs.id + ": зазор " + d.ToString("0.###", Inv) + " м");
                        }
                        else if (p.srfAttachNode != null && p.srfAttachNode.attachedPart == p.parent)
                        {
                            surf++;
                            Vector3 at = p.transform.TransformPoint(p.srfAttachNode.position);
                            float best = float.MaxValue;
                            foreach (Collider c in p.parent.GetComponentsInChildren<Collider>())
                                if (c.enabled && !c.isTrigger) best = Mathf.Min(best, Vector3.Distance(at, c.ClosestPoint(at)));
                            if (best != float.MaxValue && best > tol) bad.Add(nm + " (на поверхности " + pn + "): до поверхности " + best.ToString("0.###", Inv) + " м");
                        }
                        else bad.Add(nm + ": связан с " + pn + ", но ни узел, ни поверхность не найдены");
                    }
                    r.Done(Ok("\"parts\":" + ps.Count + ",\"stack\":" + stack + ",\"surface\":" + surf + ",\"problems\":" + bad.Count
                        + ",\"value\":" + Q(bad.Count == 0 ? "все детали соединены, зазоров нет" : string.Join(" | ", bad.ToArray())))); return;
                }
                case "editor":   // editor: load <file> — open a craft in the editor; save <file> — save it as is; parts — part count; cam <field> <value>…
                {
                    string sub = a.Length > 1 ? a[1] : "parts";
                    if (sub == "load")
                    {
                        if (!File.Exists(a[2])) throw new Exception("нет файла аппарата: " + a[2]);
                        EditorDriver.StartAndLoadVessel(a[2], EditorFacility.VAB); r.Done(Ok("")); return;
                    }
                    if (!HighLogic.LoadedSceneIsEditor || EditorLogic.fetch == null) throw new Exception("не в ангаре");
                    if (sub == "save")
                    {
                        ConfigNode n = EditorLogic.fetch.ship.SaveShip();
                        n.Save(a[2]);
                        r.Done(Ok("\"parts\":" + EditorLogic.fetch.ship.parts.Count)); return;
                    }
                    if (sub == "cam")
                    {
                        var cam = UnityEngine.Object.FindObjectOfType<VABCamera>();
                        if (cam == null) throw new Exception("нет камеры ангара");
                        var fl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                        var sb = new StringBuilder();
                        for (int i = 2; i + 1 < a.Length; i += 2)
                        {
                            var fi = typeof(VABCamera).GetField(a[i], fl);
                            if (fi == null) throw new Exception("нет поля камеры " + a[i]);
                            fi.SetValue(cam, F(a[i + 1]));
                        }
                        foreach (var fi in typeof(VABCamera).GetFields(fl))
                            if (fi.FieldType == typeof(float)) sb.Append(fi.Name + "=" + ((float)fi.GetValue(cam)).ToString("0.###", Inv) + " ");
                        r.Done(Ok("\"value\":" + Q(sb.ToString()))); return;
                    }
                    r.Done(Ok("\"parts\":" + EditorLogic.fetch.ship.parts.Count + ",\"name\":" + Q(EditorLogic.fetch.ship.shipName))); return;
                }
                case "obj":   // obj <TypeName> [field [value]] — read or set a field (property) of the first live object of this type
                {
                    UnityEngine.Object found = null;
                    foreach (MonoBehaviour mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                        if (mb.GetType().Name == a[1] || mb.GetType().FullName == a[1]) { found = mb; break; }
                    if (found == null) throw new Exception("нет объекта типа " + a[1]);
                    var fl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    if (a.Length < 3)
                    {
                        var sb = new StringBuilder();
                        foreach (FieldInfo f in found.GetType().GetFields(fl)) { object v; try { v = f.GetValue(found); } catch { v = "?"; } sb.Append(f.Name + "=" + v + " "); }
                        r.Done(Ok("\"value\":" + Q(sb.ToString()))); return;
                    }
                    FieldInfo fi = found.GetType().GetField(a[2], fl);
                    PropertyInfo pi = fi == null ? found.GetType().GetProperty(a[2], fl) : null;
                    if (fi == null && pi == null) throw new Exception("нет члена " + a[2]);
                    Type t = fi != null ? fi.FieldType : pi.PropertyType;
                    if (a.Length > 3)
                    {
                        object val = t.IsEnum ? Enum.Parse(t, a[3], true) : Convert.ChangeType(a[3], t, Inv);
                        if (fi != null) fi.SetValue(found, val); else pi.SetValue(found, val, null);
                    }
                    object cur = fi != null ? fi.GetValue(found) : pi.GetValue(found, null);
                    r.Done(Ok("\"value\":" + Q(Convert.ToString(cur, Inv)))); return;
                }
                case "mj": r.Done(Ok("\"value\":" + Q(Mj(a)))); return;
                case "get": r.Done(Ok("\"value\":" + Q(GetMember(a[1])))); return;
                case "set": SetMember(a[1], a[2]); r.Done(Ok("\"value\":" + Q(GetMember(a[1])))); return;
                case "find": r.Done(Ok("\"objects\":" + FindObjects(a[1]))); return;
                case "look": r.Done(Ok("\"objects\":" + Look(a))); return;
                case "perf": r.Done(Ok(Perf())); return;
                case "prof": r.Done(Ok(ModProf.Cmd(this, a))); return;   // per-mod profiler, see ModProf.cs
                case "log": Debug.Log("[DebugBridge] " + (a.Length > 1 ? a[1] : "")); r.Done(Ok("")); return;
                case "quit": r.Done(Ok("")); Application.Quit(); return;
                default: r.Done(Err("неизвестная команда: " + cmd)); return;
            }
        }

        string Perf()
        {
            var f = perfFrames.ToArray(); perfFrames.Clear();
            Array.Sort(f);
            int n = f.Length; double sum = 0; int over33 = 0, over50 = 0, over100 = 0; foreach (float x in f) { sum += x; if (x > 33.4f) over33++; if (x > 50f) over50++; if (x > 100f) over100++; }
            Func<double, double> pct = q => n == 0 ? 0 : f[Math.Min(n - 1, (int)(q * n))];
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            var b = new StringBuilder();
            b.Append("\"span\":" + N(Time.realtimeSinceStartup - perfSince)); perfSince = Time.realtimeSinceStartup;
            b.Append(",\"frames\":" + n + ",\"avg\":" + N(n > 0 ? sum / n : 0) + ",\"p50\":" + N(pct(0.5)) + ",\"p95\":" + N(pct(0.95)) + ",\"p99\":" + N(pct(0.99)) + ",\"max\":" + N(n > 0 ? f[n - 1] : 0));
            b.Append(",\"over33\":" + over33 + ",\"over50\":" + over50 + ",\"over100\":" + over100);
            b.Append(",\"gc0\":" + (perfGc0 < 0 ? 0 : g0 - perfGc0) + ",\"gc1\":" + (perfGc1 < 0 ? 0 : g1 - perfGc1) + ",\"gc2\":" + (perfGc2 < 0 ? 0 : g2 - perfGc2));
            perfGc0 = g0; perfGc1 = g1; perfGc2 = g2;
            b.Append(",\"monoUsedMB\":" + N(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / 1048576.0) + ",\"monoHeapMB\":" + N(UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() / 1048576.0));
            b.Append(",\"gcHeapMB\":" + N(GC.GetTotalMemory(false) / 1048576.0) + ",\"unityAllocMB\":" + N(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0));
            b.Append(",\"scene\":" + Q(HighLogic.LoadedScene.ToString()) + ",\"warp\":" + N(Time.timeScale));
            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ready)
            {
                var v = FlightGlobals.ActiveVessel;
                int loaded = 0, parts = 0; foreach (var lv in FlightGlobals.VesselsLoaded) { loaded++; parts += lv.parts.Count; }
                b.Append(",\"vessel\":" + Q(v != null ? v.vesselName : null) + ",\"activeParts\":" + (v != null ? v.parts.Count : 0) + ",\"loadedVessels\":" + loaded + ",\"loadedParts\":" + parts + ",\"vessels\":" + FlightGlobals.Vessels.Count);
                if (v != null) b.Append(",\"alt\":" + N(v.altitude) + ",\"situation\":" + Q(v.situation.ToString()) + ",\"packed\":" + B(v.packed));
            }
            return b.ToString();
        }

        string Status()
        {
            var b = new StringBuilder();
            b.Append("\"scene\":" + Q(HighLogic.LoadedScene.ToString()));
            b.Append(",\"frame\":" + Time.frameCount);
            b.Append(",\"fps\":" + N(Time.smoothDeltaTime > 0 ? 1.0 / Time.smoothDeltaTime : 0));
            b.Append(",\"screen\":[" + Screen.width + "," + Screen.height + "]");
            b.Append(",\"fullscreen\":" + B(Screen.fullScreen));
            b.Append(",\"api\":" + Q(SystemInfo.graphicsDeviceType.ToString()));
            b.Append(",\"gpu\":" + Q(SystemInfo.graphicsDeviceName));
            b.Append(",\"save\":" + Q(HighLogic.CurrentGame != null ? HighLogic.SaveFolder : null));
            b.Append(",\"ready\":" + B(HighLogic.LoadedScene != GameScenes.LOADING && HighLogic.LoadedScene != GameScenes.LOADINGBUFFER));
            if (HighLogic.LoadedSceneIsFlight)
            {
                b.Append(",\"flightReady\":" + B(FlightGlobals.ready));
                var v = FlightGlobals.ActiveVessel;
                b.Append(",\"vessel\":" + Q(v != null ? v.vesselName : null));
                if (v != null) b.Append(",\"unpacked\":" + B(!v.packed));
            }
            return b.ToString();
        }

        void NewGame(string folder, bool force)
        {
            // do not overwrite an existing save without an explicit force
            if (!force && File.Exists(Path.Combine(Path.Combine(KSPUtil.ApplicationRootPath, "saves"), Path.Combine(folder, "persistent.sfs"))))
                throw new Exception("сохранение уже есть: " + folder + " (newgame <имя> force — перезаписать)");
            Game g = GamePersistence.CreateNewGame(folder, Game.Modes.SANDBOX, GameParameters.GetDefaultParameters(Game.Modes.SANDBOX, GameParameters.Preset.Normal), "Squad/Flags/default", GameScenes.SPACECENTER, EditorFacility.VAB);
            GamePersistence.SaveGame(g, "persistent", folder, SaveMode.OVERWRITE);
            HighLogic.SaveFolder = folder;
            HighLogic.CurrentGame = g;
            // one-time mod popups tied to the save (Click Through Blocker): don't show them in a debug save
            try
            {
                Type ctb = FindType("ClickThroughFix.CTB");
                if (ctb != null)
                {
                    object node = g.Parameters.CustomParams(ctb);
                    FieldInfo fi = ctb.GetField("showPopup", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (node != null && fi != null) fi.SetValue(node, false);
                }
            }
            catch (Exception e) { Debug.Log("[DebugBridge] showPopup: " + e.Message); }
            g.Start();
        }

        void LoadSave(string folder)
        {
            Game g = GamePersistence.LoadGame("persistent", folder, true, false);
            if (g == null) throw new Exception("сохранение не загрузилось: " + folder);
            HighLogic.SaveFolder = folder;
            HighLogic.CurrentGame = g;
            g.Start();
        }

        void Launch(string craftPath, string site)
        {
            if (!File.Exists(craftPath)) throw new Exception("нет файла аппарата: " + craftPath);
            ConfigNode node = ConfigNode.Load(craftPath);
            VesselCrewManifest m = HighLogic.CurrentGame.CrewRoster.DefaultCrewForVessel(node, null, true);
            FlightDriver.StartWithNewLaunch(craftPath, "Squad/Flags/default", site, m);
        }

        string Telemetry(Vessel v, bool full)
        {
            var b = new StringBuilder("{");
            b.Append("\"ut\":" + N(Planetarium.GetUniversalTime()));
            b.Append(",\"met\":" + N(v.missionTime));
            b.Append(",\"situation\":" + Q(v.situation.ToString()));
            b.Append(",\"alt\":" + N(v.altitude));
            b.Append(",\"radarAlt\":" + N(v.radarAltitude));
            b.Append(",\"srfSpeed\":" + N(v.srfSpeed));
            b.Append(",\"hSpeed\":" + N(v.horizontalSrfSpeed));
            b.Append(",\"vSpeed\":" + N(v.verticalSpeed));
            b.Append(",\"obtSpeed\":" + N(v.obt_speed));
            b.Append(",\"mach\":" + N(v.mach));
            b.Append(",\"q\":" + N(v.dynamicPressurekPa));
            b.Append(",\"g\":" + N(v.geeForce));
            b.Append(",\"mass\":" + N(v.GetTotalMass()));
            b.Append(",\"throttle\":" + N(v.ctrlState.mainThrottle));
            b.Append(",\"stage\":" + v.currentStage);
            Vector3d up = (v.CoMD - v.mainBody.position).normalized;
            Vector3d fwd = v.ReferenceTransform.up;
            Vector3d north = Vector3d.Exclude(up, v.mainBody.transform.up).normalized;
            Vector3d east = Vector3d.Cross(up, north);
            double pitch = 90.0 - Vector3d.Angle(fwd, up);
            Vector3d fh = Vector3d.Exclude(up, fwd);
            double hdg = (Math.Atan2(Vector3d.Dot(fh, east), Vector3d.Dot(fh, north)) * 180.0 / Math.PI + 360.0) % 360.0;
            b.Append(",\"pitch\":" + N(pitch) + ",\"heading\":" + N(hdg));
            double thrust = 0; int eng = 0, engOn = 0;
            foreach (Part p in v.parts)
                foreach (PartModule pm in p.Modules)
                {
                    var me = pm as ModuleEngines;
                    if (me == null) continue;
                    eng++; if (me.EngineIgnited && !me.flameout) engOn++;
                    thrust += me.finalThrust;
                }
            b.Append(",\"thrust\":" + N(thrust) + ",\"engines\":" + eng + ",\"enginesOn\":" + engOn);
            if (v.orbit != null) b.Append(",\"ap\":" + N(v.orbit.ApA) + ",\"pe\":" + N(v.orbit.PeA) + ",\"inc\":" + N(v.orbit.inclination) + ",\"ecc\":" + N(v.orbit.eccentricity));
            if (full)
            {
                b.Append(",\"name\":" + Q(v.vesselName) + ",\"parts\":" + v.parts.Count + ",\"body\":" + Q(v.mainBody.bodyName));
                b.Append(",\"lat\":" + N(v.latitude) + ",\"lon\":" + N(v.longitude));
                b.Append(",\"landed\":" + B(v.Landed) + ",\"splashed\":" + B(v.Splashed) + ",\"packed\":" + B(v.packed));
                var res = new Dictionary<string, double[]>();
                foreach (Part p in v.parts)
                    foreach (PartResource pr in p.Resources)
                    {
                        double[] t;
                        if (!res.TryGetValue(pr.resourceName, out t)) { t = new double[2]; res[pr.resourceName] = t; }
                        t[0] += pr.amount; t[1] += pr.maxAmount;
                    }
                b.Append(",\"resources\":{");
                bool first = true;
                foreach (var kv in res) { b.Append((first ? "" : ",") + Q(kv.Key) + ":[" + N(kv.Value[0]) + "," + N(kv.Value[1]) + "]"); first = false; }
                b.Append("}");
                // center of mass relative to the root part, in its axes
                Vector3 com = v.rootPart.transform.InverseTransformPoint(v.CoM);
                b.Append(",\"comLocal\":" + V(com));
            }
            return b.Append("}").ToString();
        }

        string Parts()
        {
            var b = new StringBuilder("[");
            var v = FlightGlobals.ActiveVessel;
            bool first = true;
            foreach (Part p in v.parts)
            {
                Vector3 lp = v.rootPart.transform.InverseTransformPoint(p.transform.position);
                b.Append((first ? "" : ",") + "{\"name\":" + Q(p.partInfo != null ? p.partInfo.name : p.name) + ",\"mass\":" + N(p.mass + p.GetResourceMass()) + ",\"pos\":" + V(lp) + ",\"stage\":" + p.inverseStage + ",\"temp\":" + N(p.temperature) + "}");
                first = false;
            }
            return b.Append("]").ToString();
        }

        void CameraCmd(string[] a)
        {
            if (a.Length < 2) return;
            var fc = FlightCamera.fetch;
            if (fc == null) throw new Exception("нет полётной камеры");
            for (int i = 1; i + 1 < a.Length; i += 2)
            {
                string k = a[i].ToLowerInvariant(); string val = a[i + 1];
                if (k == "dist") fc.SetDistanceImmediate(F(val));
                else if (k == "pitch") fc.camPitch = F(val) * Mathf.Deg2Rad;
                else if (k == "hdg") fc.camHdg = F(val) * Mathf.Deg2Rad;
                else if (k == "fov") fc.SetFoV(F(val));
                else if (k == "part")   // point the camera at a part by part of its name; "root" returns to the vessel
                {
                    Part tp = null;
                    foreach (Part p in FlightGlobals.ActiveVessel.parts)
                        if (p.partInfo != null && p.partInfo.name.IndexOf(val, StringComparison.OrdinalIgnoreCase) >= 0) { tp = p; break; }
                    if (val == "root" || tp == null) fc.SetTargetVessel(FlightGlobals.ActiveVessel); else fc.SetTargetPart(tp);
                }
                else if (k == "mode") fc.setMode((FlightCamera.Modes)Enum.Parse(typeof(FlightCamera.Modes), val, true));
                else if (k == "map") { if (val == "1" || val == "on") MapView.EnterMapView(); else MapView.ExitMapView(); }
                else if (k == "ui") { if (val == "0" || val == "off") GameEvents.onHideUI.Fire(); else GameEvents.onShowUI.Fire(); }
            }
        }

        string CameraState()
        {
            var fc = FlightCamera.fetch;
            if (fc == null) return "";
            return "\"dist\":" + N(fc.Distance) + ",\"pitch\":" + N(fc.camPitch * Mathf.Rad2Deg) + ",\"hdg\":" + N(fc.camHdg * Mathf.Rad2Deg) + ",\"mode\":" + Q(fc.mode.ToString());
        }

        string Cameras()
        {
            var b = new StringBuilder("[");
            Camera[] cams = Camera.allCameras;
            Array.Sort(cams, (x, y) => x.depth.CompareTo(y.depth));
            bool first = true;
            foreach (Camera c in cams)
            {
                int cb = 0;
                foreach (CameraEvent ev in Enum.GetValues(typeof(CameraEvent))) cb += c.GetCommandBuffers(ev).Length;
                var rt = c.targetTexture;
                b.Append((first ? "" : ",") + "{\"name\":" + Q(c.name) + ",\"depth\":" + N(c.depth) + ",\"enabled\":" + B(c.enabled)
                    + ",\"clear\":" + Q(c.clearFlags.ToString()) + ",\"mask\":" + c.cullingMask + ",\"near\":" + N(c.nearClipPlane) + ",\"far\":" + N(c.farClipPlane)
                    + ",\"fov\":" + N(c.fieldOfView) + ",\"depthMode\":" + Q(c.depthTextureMode.ToString()) + ",\"path\":" + Q(c.actualRenderingPath.ToString())
                    + ",\"hdr\":" + B(c.allowHDR) + ",\"msaa\":" + B(c.allowMSAA) + ",\"rect\":[" + c.pixelWidth + "," + c.pixelHeight + "]"
                    + ",\"target\":" + Q(rt != null ? rt.name + " " + rt.width + "x" + rt.height + " " + rt.format : null) + ",\"cmdBuffers\":" + cb
                    + ",\"components\":" + Q(ComponentNames(c.gameObject)) + "}");
                first = false;
            }
            return b.Append("]").ToString();
        }

        static string ComponentNames(GameObject go)
        {
            var names = new List<string>();
            foreach (Component c in go.GetComponents<Component>()) if (c != null) names.Add(c.GetType().Name);
            return string.Join(",", names.ToArray());
        }

        IEnumerator Shot(Request r, string path, bool png)
        {
            yield return new WaitForEndOfFrame();
            string result;
            try
            {
                var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
                tex.Apply();
                File.WriteAllBytes(path, png ? tex.EncodeToPNG() : tex.EncodeToJPG(88));
                result = Ok("\"path\":" + Q(path) + ",\"size\":[" + tex.width + "," + tex.height + "]");
                Destroy(tex);
            }
            catch (Exception e) { result = Err(e.Message); }
            r.Done(result);
        }

        // Save a global shader texture (e.g. _CameraDepthTexture, _CameraMotionVectorsTexture) to PNG.
        // mode: color — as is; scale:<k> — multiply by k (for motion vectors and depth).
        IEnumerator DumpTex(Request r, string name, string path, string mode)
        {
            yield return new WaitForEndOfFrame();
            string result;
            try
            {
                Texture t = null;
                if (name.StartsWith("rt:"))
                {
                    // any RenderTexture by name, e.g. rt:KspNeural depth
                    foreach (RenderTexture x in Resources.FindObjectsOfTypeAll<RenderTexture>()) if (x.name == name.Substring(3)) { t = x; break; }
                }
                else t = Shader.GetGlobalTexture(name);
                if (t == null) { r.Done(Err("текстуры нет: " + name)); yield break; }
                var rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                Graphics.Blit(t, rt);
                var prev = RenderTexture.active; RenderTexture.active = rt;
                var tex = new Texture2D(t.width, t.height, TextureFormat.RGBAFloat, false, true);
                tex.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0); tex.Apply();
                RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
                Color[] px = tex.GetPixels();
                float k = 1f; bool abs = false;
                if (mode.StartsWith("scale:")) { k = F(mode.Substring(6)); abs = true; }
                double sr = 0, sg = 0; float mnr = float.MaxValue, mxr = float.MinValue, mng = float.MaxValue, mxg = float.MinValue; int nan = 0;
                var outPx = new Color[px.Length];
                for (int i = 0; i < px.Length; i++)
                {
                    Color c = px[i];
                    if (float.IsNaN(c.r) || float.IsNaN(c.g)) { nan++; outPx[i] = Color.magenta; continue; }
                    sr += c.r; sg += c.g; if (c.r < mnr) mnr = c.r; if (c.r > mxr) mxr = c.r; if (c.g < mng) mng = c.g; if (c.g > mxg) mxg = c.g;
                    outPx[i] = abs ? new Color(0.5f + c.r * k, 0.5f + c.g * k, 0.5f + c.b * k, 1f) : new Color(c.r, c.g, c.b, 1f);
                }
                var o = new Texture2D(t.width, t.height, TextureFormat.RGB24, false);
                o.SetPixels(outPx); o.Apply();
                File.WriteAllBytes(path, o.EncodeToPNG());
                Destroy(o); Destroy(tex);
                result = Ok("\"path\":" + Q(path) + ",\"size\":[" + t.width + "," + t.height + "],\"type\":" + Q(t.GetType().Name + (t is RenderTexture ? " " + ((RenderTexture)t).format : ""))
                    + ",\"r\":[" + N(mnr) + "," + N(sr / px.Length) + "," + N(mxr) + "],\"g\":[" + N(mng) + "," + N(sg / px.Length) + "," + N(mxg) + "],\"nan\":" + nan);
            }
            catch (Exception e) { result = Err(e.Message); }
            r.Done(result);
        }

        // ---------- reflection: read and write static fields and properties, chained with dots ----------
        static Type FindType(string name)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = asm.GetType(name, false);
                if (t != null) return t;
            }
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch { continue; }
                foreach (Type t in types) if (t.Name == name) return t;
            }
            return null;
        }

        const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

        static object Walk(string path, out object owner, out MemberInfo last)
        {
            string[] parts = path.Split('.');
            Type type = null; int i = 0;
            // the longest path prefix that is a type name
            for (int n = parts.Length - 1; n >= 1 && type == null; n--)
            {
                type = FindType(string.Join(".", parts, 0, n));
                if (type != null) i = n;
            }
            if (type == null) throw new Exception("тип не найден: " + path);
            object cur = null; owner = null; last = null;
            for (; i < parts.Length; i++)
            {
                Type t = cur != null ? cur.GetType() : type;
                FieldInfo f = t.GetField(parts[i], BF);
                PropertyInfo p = f == null ? t.GetProperty(parts[i], BF) : null;
                if (f == null && p == null) throw new Exception("нет члена " + parts[i] + " у " + t.Name);
                owner = cur; last = (MemberInfo)f ?? p;
                cur = f != null ? f.GetValue(cur) : p.GetValue(cur, null);
                if (cur == null && i < parts.Length - 1) throw new Exception(parts[i] + " = null");
            }
            return cur;
        }

        // ---- MechJeb via reflection: mj dump|get|set|enable|call <Module[.path]> [value] ----
        const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

        static object MjCore()
        {
            Vessel v = FlightGlobals.ActiveVessel;
            if (v == null) throw new Exception("нет активного аппарата");
            foreach (Part p in v.parts)
                foreach (PartModule m in p.Modules)
                    if (m.GetType().Name == "MechJebCore") return m;
            throw new Exception("на аппарате нет MechJebCore");
        }

        static object MjModule(string name)
        {
            object core = MjCore();
            if (name == "Core") return core;
            for (Type t = core.GetType(); t != null && t != typeof(object); t = t.BaseType)
                foreach (FieldInfo f in t.GetFields(Inst | BindingFlags.DeclaredOnly))
                {
                    object val = f.GetValue(core);
                    if (val == null || val is string) continue;
                    if (val.GetType().Name == name) return val;
                    var en = val as IEnumerable;
                    if (en == null) continue;
                    foreach (object o in en) if (o != null && o.GetType().Name == name) return o;
                }
            throw new Exception("модуль MechJeb не найден: " + name);
        }

        static MemberInfo FindInst(Type t, string name)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, Inst | BindingFlags.DeclaredOnly); if (f != null) return f;
                PropertyInfo pr = t.GetProperty(name, Inst | BindingFlags.DeclaredOnly); if (pr != null) return pr;
            }
            return null;
        }

        static object ReadInst(object owner, MemberInfo m)
        {
            return m is FieldInfo ? ((FieldInfo)m).GetValue(owner) : ((PropertyInfo)m).GetValue(owner, null);
        }

        // spec = "Module.member.member": returns the object and, if requested, the owner with the last member
        static object MjWalk(string spec, out object owner, out MemberInfo last)
        {
            string[] parts = spec.Split('.');
            object cur = MjModule(parts[0]); owner = null; last = null;
            for (int i = 1; i < parts.Length; i++)
            {
                if (cur == null) throw new Exception("пусто перед " + parts[i]);
                MemberInfo m = FindInst(cur.GetType(), parts[i]);
                if (m == null) throw new Exception("нет члена " + parts[i] + " у " + cur.GetType().Name);
                owner = cur; last = m; cur = ReadInst(cur, m);
            }
            return cur;
        }

        static string Show(object v)
        {
            if (v == null) return "null";
            Type t = v.GetType();
            if (t.IsPrimitive || t.IsEnum || v is string) return Convert.ToString(v, Inv);
            MemberInfo inner = FindInst(t, "Val") ?? FindInst(t, "val");
            if (inner != null) { try { return Convert.ToString(ReadInst(v, inner), Inv) + " (" + t.Name + ")"; } catch { } }
            return "<" + t.Name + "> " + v;
        }

        static void Assign(object owner, MemberInfo m, string val)
        {
            Type t = m is FieldInfo ? ((FieldInfo)m).FieldType : ((PropertyInfo)m).PropertyType;
            if (t.IsPrimitive || t.IsEnum || t == typeof(string))
            {
                object v = t.IsEnum ? Enum.Parse(t, val, true) : Convert.ChangeType(val, t, Inv);
                if (m is FieldInfo) ((FieldInfo)m).SetValue(owner, v); else ((PropertyInfo)m).SetValue(owner, v, null);
                return;
            }
            object box = ReadInst(owner, m);
            if (box == null) throw new Exception("значение пусто, тип " + t.Name);
            MemberInfo inner = FindInst(t, "Val") ?? FindInst(t, "val");
            if (inner == null) throw new Exception("не умею присваивать тип " + t.Name);
            Assign(box, inner, val);
        }

        string Mj(string[] a)
        {
            object owner; MemberInfo last;
            switch (a[1])
            {
                case "dump":
                {
                    object o = MjWalk(a[2], out owner, out last);
                    if (o == null) return "null";
                    var b = new StringBuilder(o.GetType().Name + ": ");
                    for (Type t = o.GetType(); t != null && t != typeof(object) && t.Name != "MonoBehaviour"; t = t.BaseType)
                    {
                        foreach (FieldInfo f in t.GetFields(Inst | BindingFlags.DeclaredOnly))
                        { string s; try { s = Show(f.GetValue(o)); } catch (Exception e) { s = "!" + e.GetType().Name; } b.Append(f.Name + "=" + s + "; "); }
                        foreach (PropertyInfo pr in t.GetProperties(Inst | BindingFlags.DeclaredOnly))
                        {
                            if (pr.GetIndexParameters().Length > 0 || !pr.CanRead) continue;
                            string s; try { s = Show(pr.GetValue(o, null)); } catch (Exception e) { s = "!" + e.GetType().Name; }
                            b.Append(pr.Name + "=" + s + "; ");
                        }
                    }
                    return b.ToString();
                }
                case "get": return Show(MjWalk(a[2], out owner, out last));
                case "set":
                    MjWalk(a[2], out owner, out last);
                    if (last == null) throw new Exception("нужен член: Модуль.имя");
                    Assign(owner, last, a[3]);
                    return Show(ReadInst(owner, last));
                case "enable":
                {
                    object o = MjWalk(a[2], out owner, out last);
                    bool on = a.Length < 4 || a[3] == "on";
                    MemberInfo um = FindInst(o.GetType(), "Users");
                    object users = um != null ? ReadInst(o, um) : null;
                    if (users != null)
                    {
                        MethodInfo mi = users.GetType().GetMethod(on ? "Add" : "Remove", Inst);
                        mi.Invoke(users, new object[] { this });
                    }
                    else Assign(o, FindInst(o.GetType(), "Enabled"), on ? "true" : "false");
                    return o.GetType().Name + " Enabled=" + Show(ReadInst(o, FindInst(o.GetType(), "Enabled")));
                }
                case "call":
                {
                    object o = MjWalk(a[2], out owner, out last);
                    MethodInfo mi = o.GetType().GetMethod(a[3], Inst, null, Type.EmptyTypes, null);
                    if (mi == null) throw new Exception("нет метода без параметров: " + a[3]);
                    return Show(mi.Invoke(o, null));
                }
                case "modules":
                {
                    object core = MjCore(); var b = new StringBuilder();
                    for (Type t = core.GetType(); t != null && t != typeof(object); t = t.BaseType)
                        foreach (FieldInfo f in t.GetFields(Inst | BindingFlags.DeclaredOnly))
                        {
                            var en = f.GetValue(core) as IEnumerable;
                            if (en == null || f.GetValue(core) is string) continue;
                            foreach (object o in en) if (o != null && o.GetType().Name.StartsWith("MechJebModule")) b.Append(o.GetType().Name + "; ");
                            if (b.Length > 0) return b.ToString();
                        }
                    return "пусто";
                }
            }
            throw new Exception("mj: неизвестная команда " + a[1]);
        }

        static string GetMember(string path)
        {
            object owner; MemberInfo last;
            object v = Walk(path, out owner, out last);
            if (v == null) return "null";
            var en = v as IEnumerable;
            if (en != null && !(v is string))
            {
                var b = new StringBuilder(); int n = 0;
                foreach (object o in en) { if (n++ >= 200) { b.Append("…"); break; } b.Append((o ?? "null") + "; "); }
                return v.GetType().Name + "[" + n + "]: " + b;
            }
            return Convert.ToString(v, Inv);
        }

        static void SetMember(string path, string val)
        {
            object owner; MemberInfo last;
            Walk(path, out owner, out last);
            Type t = last is FieldInfo ? ((FieldInfo)last).FieldType : ((PropertyInfo)last).PropertyType;
            object v = t.IsEnum ? Enum.Parse(t, val, true) : Convert.ChangeType(val, t, Inv);
            if (last is FieldInfo) ((FieldInfo)last).SetValue(owner, v); else ((PropertyInfo)last).SetValue(owner, v, null);
        }

        // look [N] [x0 y0 x1 y1] [min_px] - renderers currently in view of the cameras, largest on screen first.
        // The rectangle is in screen pixels, (0,0) is the top-left corner. For each hit: hierarchy path, layer, camera,
        // distance (m), screen box, bounds size, mesh, shader, texture and the assemblies (DLLs) of components up the
        // parent chain - these show which mod owns the object.
        static string Look(string[] a)
        {
            int limit = a.Length > 1 ? int.Parse(a[1], Inv) : 25;
            bool rect = a.Length > 5;
            float x0 = 0, y0 = 0, x1 = Screen.width, y1 = Screen.height;
            if (rect) { x0 = F(a[2]); y0 = F(a[3]); x1 = F(a[4]); y1 = F(a[5]); }
            float minPix = a.Length > 6 ? F(a[6]) : 2f;
            var hits = new List<KeyValuePair<float, string>>();
            var cams = new List<Camera>();
            foreach (Camera c in Camera.allCameras) if (c.enabled && c.targetTexture == null) cams.Add(c);
            foreach (Renderer rd in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (!rd.enabled || !rd.gameObject.activeInHierarchy) continue;
                if (rd is ParticleSystemRenderer || rd is TrailRenderer || rd is LineRenderer) continue;
                Bounds bb = rd.bounds;
                foreach (Camera c in cams)
                {
                    if ((c.cullingMask & (1 << rd.gameObject.layer)) == 0) continue;
                    if (!GeometryUtility.TestPlanesAABB(GeometryUtility.CalculateFrustumPlanes(c), bb)) continue;
                    // screen box from the 8 corners of the bounds
                    float sx0 = float.MaxValue, sy0 = float.MaxValue, sx1 = float.MinValue, sy1 = float.MinValue; bool front = false;
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 p = bb.center + Vector3.Scale(bb.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                        Vector3 s = c.WorldToScreenPoint(p);
                        if (s.z <= 0) continue;
                        front = true;
                        float y = Screen.height - s.y;
                        sx0 = Math.Min(sx0, s.x); sx1 = Math.Max(sx1, s.x); sy0 = Math.Min(sy0, y); sy1 = Math.Max(sy1, y);
                    }
                    if (!front) continue;
                    sx0 = Math.Max(sx0, 0); sy0 = Math.Max(sy0, 0); sx1 = Math.Min(sx1, Screen.width); sy1 = Math.Min(sy1, Screen.height);
                    if (sx1 - sx0 < minPix || sy1 - sy0 < minPix) continue;
                    if (rect && (sx1 < x0 || sx0 > x1 || sy1 < y0 || sy0 > y1)) continue;
                    float area = (sx1 - sx0) * (sy1 - sy0);
                    string mesh = "";
                    var mf = rd.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null) mesh = mf.sharedMesh.name;
                    else if (rd is SkinnedMeshRenderer && ((SkinnedMeshRenderer)rd).sharedMesh != null) mesh = ((SkinnedMeshRenderer)rd).sharedMesh.name;
                    Material m = rd.sharedMaterial;
                    string tex = "";
                    try { if (m != null && m.HasProperty("_MainTex") && m.mainTexture != null) tex = m.mainTexture.name; } catch { }
                    // path and assemblies up the parent chain
                    var path = new List<string>(); var asm = new HashSet<string>();
                    for (Transform t = rd.transform; t != null; t = t.parent)
                    {
                        path.Insert(0, t.name);
                        foreach (Component comp in t.GetComponents<Component>())
                        {
                            if (comp == null) continue;
                            string an = comp.GetType().Assembly.GetName().Name;
                            if (an.StartsWith("UnityEngine") || an == "Assembly-CSharp" || an == "mscorlib") continue;
                            asm.Add(an + ":" + comp.GetType().Name);
                        }
                    }
                    if (path.Count > 7) path.RemoveRange(1, path.Count - 6);
                    string j = "{\"path\":" + Q(string.Join("/", path.ToArray())) + ",\"layer\":" + rd.gameObject.layer
                        + ",\"cam\":" + Q(c.name) + ",\"dist\":" + Vector3.Distance(c.transform.position, bb.center).ToString("0", Inv)
                        + ",\"screen\":[" + sx0.ToString("0", Inv) + "," + sy0.ToString("0", Inv) + "," + sx1.ToString("0", Inv) + "," + sy1.ToString("0", Inv) + "]"
                        + ",\"size\":" + bb.size.magnitude.ToString("0.#", Inv)
                        + ",\"mesh\":" + Q(mesh) + ",\"shader\":" + Q(m != null && m.shader != null ? m.shader.name : "") + ",\"tex\":" + Q(tex)
                        + ",\"asm\":" + Q(string.Join(" ", new List<string>(asm).ToArray())) + "}";
                    hits.Add(new KeyValuePair<float, string>(area, j));
                    break;
                }
            }
            hits.Sort((p, q) => q.Key.CompareTo(p.Key));
            var b = new StringBuilder("[");
            for (int i = 0; i < hits.Count && i < limit; i++) b.Append(i == 0 ? "" : ",").Append(hits[i].Value);
            return b.Append("]").ToString();
        }

        static string FindObjects(string typeName)
        {
            Type t = FindType(typeName);
            if (t == null) throw new Exception("тип не найден: " + typeName);
            var b = new StringBuilder("["); bool first = true; int n = 0;
            foreach (UnityEngine.Object o in Resources.FindObjectsOfTypeAll(t))
            {
                if (n++ >= 300) break;
                var c = o as Component;
                b.Append((first ? "" : ",") + Q(o.name + (c != null ? " | " + ComponentNames(c.gameObject) + (c.gameObject.activeInHierarchy ? "" : " (выкл)") : "")));
                first = false;
            }
            return b.Append("]").ToString();
        }
    }
}
