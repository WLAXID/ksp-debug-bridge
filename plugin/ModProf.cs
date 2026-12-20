// Per-mod profiler: while it runs, it wraps (Harmony) the per-frame methods of every MonoBehaviour
// (Update, FixedUpdate, LateUpdate, OnGUI, OnUpdate, OnFixedUpdate, OnLateUpdate) and the bodies of mod
// coroutines (MoveNext), and measures the self time of each method, excluding nested wrapped calls.
// Bridge commands: prof start [mods] (mods: skip stock classes); prof report [N]; prof reset;
// prof stop (remove the wrappers and write the full report to PluginData).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace DebugBridge
{
    internal static class ModProf
    {
        const string HarmonyId = "wlaxid.debugbridge.modprof";
        static readonly HashSet<string> Names = new HashSet<string> { "Update", "FixedUpdate", "LateUpdate", "OnGUI", "OnUpdate", "OnFixedUpdate", "OnLateUpdate" };
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        class Entry { public string asm, name; public long self, total; public long calls; }

        static Harmony harmony;
        static readonly Dictionary<MethodBase, Entry> map = new Dictionary<MethodBase, Entry>();
        static readonly long[] child = new long[512];
        static int depth;
        static int mainThread;
        static bool patching;
        static int patched, failed, pending;
        static long winStart; static int frameStart;
        static readonly List<float> frames = new List<float>(65536);

        public static void Tick()
        {
            if (harmony != null && !patching && frames.Count < 500000) frames.Add(Time.unscaledDeltaTime * 1000f);
        }

        public static string Cmd(MonoBehaviour host, string[] a)
        {
            string sub = a.Length > 1 ? a[1] : "report";
            switch (sub)
            {
                case "start":
                    if (harmony != null) return Status();
                    mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                    harmony = new Harmony(HarmonyId);
                    host.StartCoroutine(PatchAll(a.Length > 2 && a[2] == "mods"));
                    Phases.Install(host, harmony);
                    return Status();
                case "status": return Status();
                case "reset": Reset(); return Status();
                case "report": return Report(a.Length > 2 ? int.Parse(a[2]) : 30, false);
                case "stop":
                    if (harmony == null) return "\"error\":\"profiler is not running\"";
                    string rep = Report(a.Length > 2 ? int.Parse(a[2]) : 30, true);
                    Phases.Uninstall();
                    harmony.UnpatchAll(HarmonyId);
                    harmony = null; map.Clear(); patched = failed = 0;
                    return rep;
            }
            return "\"error\":\"prof start|status|report|reset|stop\"";
        }

        static string Status()
        {
            return "\"active\":" + (harmony != null ? "true" : "false") + ",\"patching\":" + (patching ? "true" : "false")
                + ",\"patched\":" + patched + ",\"failed\":" + failed + ",\"pending\":" + pending;
        }

        static void Reset()
        {
            foreach (var e in map.Values) { e.self = e.total = e.calls = 0; }
            frames.Clear();
            Phases.Reset();
            winStart = Stopwatch.GetTimestamp(); frameStart = Time.frameCount;
        }

        static bool Skip(Assembly asm)
        {
            string n = asm.GetName().Name;
            return asm == typeof(ModProf).Assembly || n == "0Harmony" || n.StartsWith("System") || n.StartsWith("Unity") || n.StartsWith("Mono.")
                || n == "mscorlib" || n.StartsWith("TMPro") || n.StartsWith("Microsoft");
        }

        static IEnumerator PatchAll(bool modsOnly)
        {
            patching = true;
            var targets = new List<MethodBase>();
            var asms = new List<Assembly>();
            foreach (var la in AssemblyLoader.loadedAssemblies) if (la.assembly != null && !Skip(la.assembly)) asms.Add(la.assembly);
            if (!modsOnly) asms.Add(typeof(Part).Assembly);
            Type mb = typeof(MonoBehaviour);
            foreach (var asm in asms.Distinct())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); } catch { continue; }
                bool stock = asm == typeof(Part).Assembly;
                foreach (var t in types)
                {
                    if (t.IsGenericTypeDefinition || t.ContainsGenericParameters) continue;
                    try
                    {
                        if (mb.IsAssignableFrom(t))
                        {
                            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                                if (Names.Contains(m.Name) && m.GetParameters().Length == 0 && !m.IsAbstract && !m.IsGenericMethod && m.GetMethodBody() != null)
                                    targets.Add(m);
                        }
                        else if (!stock && t.IsNested && t.Name.IndexOf('<') >= 0 && typeof(IEnumerator).IsAssignableFrom(t))
                        {
                            // compiler-generated coroutine body
                            var m = t.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                            if (m != null && m.GetMethodBody() != null) targets.Add(m);
                        }
                    }
                    catch { }
                }
            }
            var pre = new HarmonyMethod(typeof(ModProf).GetMethod("Prefix", BindingFlags.Static | BindingFlags.NonPublic));
            var fin = new HarmonyMethod(typeof(ModProf).GetMethod("Finalizer", BindingFlags.Static | BindingFlags.NonPublic));
            pending = targets.Count;
            var sw = Stopwatch.StartNew();
            foreach (var m in targets)
            {
                try
                {
                    harmony.Patch(m, prefix: pre, finalizer: fin);
                    string asmName = m.DeclaringType.Assembly.GetName().Name;
                    Type owner = m.DeclaringType;
                    while (owner.IsNested && owner.Name.IndexOf('<') >= 0) owner = owner.DeclaringType;
                    string name = owner.FullName + "." + (m.DeclaringType != owner ? m.DeclaringType.Name.Split('>')[0].TrimStart('<') + "()" : m.Name);
                    map[m] = new Entry { asm = asmName, name = name };
                    patched++;
                }
                catch (Exception ex) { failed++; if (failed <= 20) UnityEngine.Debug.LogWarning("[ModProf] cannot wrap " + m.DeclaringType + "." + m.Name + ": " + ex.Message); }
                pending--;
                // do not hold a frame longer than ~50 ms: wrappers are applied in chunks
                if (sw.ElapsedMilliseconds > 50) { yield return null; sw.Reset(); sw.Start(); }
            }
            UnityEngine.Debug.Log("[ModProf] wrapped methods: " + patched + ", failed: " + failed);
            depth = 0;
            patching = false;
            Reset();
        }

        static void Prefix(out long __state)
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != mainThread) { __state = -1; return; }
            if (++depth < child.Length) child[depth] = 0;
            __state = Stopwatch.GetTimestamp();
        }

        static void Finalizer(MethodBase __originalMethod, long __state)
        {
            if (__state < 0) return;
            long el = Stopwatch.GetTimestamp() - __state;
            long ch = depth < child.Length ? child[depth] : 0;
            depth--;
            if (depth >= 0 && depth < child.Length) child[depth] += el;
            else if (depth < 0) depth = 0;
            Entry e;
            if (!patching && map.TryGetValue(__originalMethod, out e)) { e.self += el - ch; e.total += el; e.calls++; }
        }

        static string N(double v) { return v.ToString("0.###", Inv); }
        static string Q(string s) { return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }

        static string Report(int top, bool toFile)
        {
            if (harmony == null) return "\"error\":\"profiler is not running: prof start\"";
            if (patching) return Status();
            int nf = Math.Max(1, Time.frameCount - frameStart);
            double tick = 1000.0 / Stopwatch.Frequency;
            double wallMs = (Stopwatch.GetTimestamp() - winStart) * tick;
            var f = frames.ToArray(); Array.Sort(f);
            double avg = f.Length > 0 ? f.Average() : 0;
            double p50 = f.Length > 0 ? f[f.Length / 2] : 0, p95 = f.Length > 0 ? f[Math.Min(f.Length - 1, (int)(f.Length * 0.95))] : 0;
            var byAsm = map.Values.GroupBy(e => e.asm).Select(g => new { asm = g.Key, self = g.Sum(e => e.self) * tick / nf, calls = g.Sum(e => e.calls) / (double)nf })
                .Where(x => x.self > 0.0005).OrderByDescending(x => x.self).ToList();
            var byM = map.Values.Where(e => e.calls > 0).OrderByDescending(e => e.self).Take(top).ToList();
            double measured = byAsm.Sum(x => x.self);
            var b = new StringBuilder();
            b.Append("\"frames\":" + nf + ",\"wallS\":" + N(wallMs / 1000) + ",\"frameAvgMs\":" + N(avg) + ",\"frameP50Ms\":" + N(p50) + ",\"frameP95Ms\":" + N(p95));
            b.Append(",\"scriptsMsPerFrame\":" + N(measured) + ",\"patched\":" + patched);
            b.Append(",\"scene\":" + Q(HighLogic.LoadedScene.ToString()));
            if (HighLogic.LoadedSceneIsFlight && FlightGlobals.ActiveVessel != null)
                b.Append(",\"vessel\":" + Q(FlightGlobals.ActiveVessel.vesselName) + ",\"parts\":" + FlightGlobals.ActiveVessel.parts.Count + ",\"warp\":" + N(Time.timeScale));
            double fixedScripts = map.Values.Where(e => e.name.EndsWith("FixedUpdate")).Sum(e => e.self) * tick / nf;
            b.Append(",\"phases\":{" + Phases.Report(nf, tick, fixedScripts) + "}");
            b.Append(",\"byAssembly\":[");
            for (int i = 0; i < byAsm.Count; i++) { if (i > 0) b.Append(','); b.Append("{\"asm\":" + Q(byAsm[i].asm) + ",\"ms\":" + N(byAsm[i].self) + ",\"calls\":" + N(byAsm[i].calls) + "}"); }
            b.Append("],\"top\":[");
            for (int i = 0; i < byM.Count; i++)
            {
                var e = byM[i]; if (i > 0) b.Append(',');
                b.Append("{\"m\":" + Q(e.asm + ": " + e.name) + ",\"ms\":" + N(e.self * tick / nf) + ",\"incl\":" + N(e.total * tick / nf) + ",\"calls\":" + N(e.calls / (double)nf) + "}");
            }
            b.Append("]");
            if (toFile)
            {
                try
                {
                    string dir = Path.Combine(KSPUtil.ApplicationRootPath, "GameData/zz_DebugBridge/PluginData");
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, "prof-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".json");
                    string all = Report(100000, false);
                    File.WriteAllText(path, "{" + all + "}");
                    b.Append(",\"file\":" + Q(path));
                }
                catch (Exception ex) { b.Append(",\"fileError\":" + Q(ex.Message)); }
            }
            return b.ToString();
        }
    }

    // Frame phases: physics step (TimingPre.FixedUpdate to WaitForFixedUpdate), Update, LateUpdate,
    // rendering (first camera to end of frame) and the time of each camera (onPreCull to onPostRender).
    internal static class Phases
    {
        static bool on;
        static long tFix, tUpd, tLate, tRender0; static bool renderStarted;
        static long fixedAcc, updAcc, lateAcc, renderAcc; static int fixedN;
        static readonly Dictionary<string, long> cam = new Dictionary<string, long>();
        static readonly Dictionary<string, int> camN = new Dictionary<string, int>();
        static readonly Dictionary<Camera, long> camStart = new Dictionary<Camera, long>();
        static long Now { get { return Stopwatch.GetTimestamp(); } }
        static HarmonyMethod HM(string n) { return new HarmonyMethod(typeof(Phases).GetMethod(n, BindingFlags.Static | BindingFlags.NonPublic)); }

        public static void Install(MonoBehaviour host, Harmony h)
        {
            on = true;
            try
            {
                Type tp = typeof(TimingPre);
                h.Patch(AccessTools.Method(tp, "FixedUpdate"), prefix: HM("FixPre"));
                h.Patch(AccessTools.Method(tp, "Update"), prefix: HM("UpdPre"));
                h.Patch(AccessTools.Method(tp, "LateUpdate"), prefix: HM("LatePre"));
            }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[ModProf] phases: " + ex.Message); }
            Camera.onPreCull += PreCull; Camera.onPostRender += PostRender;
            host.StartCoroutine(WaitFixed()); host.StartCoroutine(EndFrame());
        }
        public static void Uninstall() { on = false; Camera.onPreCull -= PreCull; Camera.onPostRender -= PostRender; }
        public static void Reset() { fixedAcc = updAcc = lateAcc = renderAcc = 0; fixedN = 0; cam.Clear(); camN.Clear(); }

        static void FixPre() { tFix = Now; }
        static void UpdPre() { tUpd = Now; }
        static void LatePre() { long n = Now; if (tUpd > 0) { updAcc += n - tUpd; tUpd = 0; } tLate = n; }
        static void PreCull(Camera c)
        {
            long n = Now;
            if (!renderStarted) { renderStarted = true; tRender0 = n; if (tLate > 0) { lateAcc += n - tLate; tLate = 0; } }
            camStart[c] = n;
        }
        static void PostRender(Camera c)
        {
            long s; if (!camStart.TryGetValue(c, out s) || s == 0) return;
            camStart[c] = 0;
            string k = c.name; long v; cam.TryGetValue(k, out v); cam[k] = v + (Now - s);
            int m; camN.TryGetValue(k, out m); camN[k] = m + 1;
        }
        static IEnumerator WaitFixed()
        {
            var w = new WaitForFixedUpdate();
            while (on) { yield return w; if (tFix > 0) { fixedAcc += Now - tFix; fixedN++; tFix = 0; } }
        }
        static IEnumerator EndFrame()
        {
            var w = new WaitForEndOfFrame();
            while (on) { yield return w; if (renderStarted) { renderAcc += Now - tRender0; renderStarted = false; } }
        }

        static string N(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
        public static string Report(int nf, double tick, double fixedScripts)
        {
            double fx = fixedAcc * tick / nf;
            var b = new StringBuilder();
            b.Append("\"fixedStepsPerFrame\":" + N(fixedN / (double)nf) + ",\"fixedMs\":" + N(fx) + ",\"fixedScriptsMs\":" + N(fixedScripts) + ",\"physicsEstMs\":" + N(fx - fixedScripts));
            b.Append(",\"updateMs\":" + N(updAcc * tick / nf) + ",\"lateMs\":" + N(lateAcc * tick / nf) + ",\"renderMs\":" + N(renderAcc * tick / nf));
            b.Append(",\"cameras\":[");
            bool first = true;
            foreach (var kv in cam.OrderByDescending(x => x.Value))
            {
                if (!first) b.Append(','); first = false;
                b.Append("{\"cam\":\"" + kv.Key.Replace("\"", "'") + "\",\"ms\":" + N(kv.Value * tick / nf) + ",\"perFrame\":" + N(camN[kv.Key] / (double)nf) + "}");
            }
            b.Append("]");
            return b.ToString();
        }
    }
}
