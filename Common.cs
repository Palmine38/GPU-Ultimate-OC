// Common.cs — code partagé par VramOC et GpuOC.
// CUDA driver API, NVML, langue FR/EN, console, droits admin, profils MSI Afterburner.
// Shared code for VramOC and GpuOC: CUDA driver API, NVML, FR/EN language, console, admin, Afterburner profiles.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace OcTools
{
    // ===================================================================== langue
    // Anglais par défaut ; le choix est enregistré dans settings.ini (menu Settings).
    static class Lang
    {
        public static bool Fr = false;

        public static void Init(string[] args) { Settings.Load(args); }

        public static void Toggle()
        {
            Fr = !Fr;
            Settings.Save();
        }

        public static string Code { get { return Fr ? "fr" : "en"; } }
        public static string T(string fr, string en) { return Fr ? fr : en; }
    }

    // ===================================================================== réglages (settings.ini)
    // language = en | fr
    // ocmode   = gaming (Standard : charge variable façon jeu/benchmark) | stress (charge constante, mode historique)
    static class Settings
    {
        public static bool Gaming = true;
        static string FilePath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini"); } }

        public static void Load(string[] args)
        {
            string lang = null, mode = null;
            try
            {
                if (File.Exists(FilePath))
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim().ToLowerInvariant();
                        if (k == "language") lang = v;
                        else if (k == "ocmode") mode = v;
                    }
            }
            catch { }
            if (args != null)
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i].ToLowerInvariant();
                    string v = i + 1 < args.Length ? args[i + 1].ToLowerInvariant() : null;
                    if (a == "--lang" && v != null) lang = v;
                    else if (a == "--ocmode" && v != null) mode = v;
                    else if (a == "--stress") mode = "stress";
                    else if (a == "--gaming") mode = "gaming";
                }
            Lang.Fr = lang == "fr";
            Gaming = mode != "stress";
        }

        public static void Save()
        {
            try { File.WriteAllLines(FilePath, new[] { "language=" + Lang.Code, "ocmode=" + ModeCode }); } catch { }
        }

        public static string ModeCode { get { return Gaming ? "gaming" : "stress"; } }
        public static string ModeName { get { return Gaming ? Lang.T("Standard (jeux)", "Standard (gaming)") : "Stress test"; } }
    }

    // ===================================================================== une seule instance
    // Deux tests en même temps se marchent dessus (offsets, verrou de fréquence, restauration) : un mutex global
    // est pris par le processus qui fait le test, pour toute sa durée. OcApply refuse aussi de tourner pendant un test.
    static class InstanceGuard
    {
        const string Name = "Global\\GpuUltimateOC_Test";
        static Mutex held;

        // Un autre processus fait-il déjà un test ? (ne prend rien)
        public static bool OtherRunning()
        {
            if (held != null) return false;
            try
            {
                Mutex m;
                if (Mutex.TryOpenExisting(Name, System.Security.AccessControl.MutexRights.Synchronize, out m)) { m.Dispose(); return true; }
                return false;
            }
            catch (UnauthorizedAccessException) { return true; }   // créé par un processus admin : il existe, donc un test tourne
            catch { return false; }
        }

        public static bool Acquire()
        {
            if (held != null) return true;
            try
            {
                bool created;
                var m = new Mutex(false, Name, out created);
                bool got;
                try { got = m.WaitOne(0); }
                catch (AbandonedMutexException) { got = true; }   // l'ancien propriétaire a planté : on récupère
                if (!got) { m.Dispose(); return false; }
                held = m;
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static void Release()
        {
            if (held == null) return;
            try { held.ReleaseMutex(); } catch { }
            held.Dispose();
            held = null;
        }

        public static void SayAlreadyRunning()
        {
            Con.Say(Lang.T("GpuOC fait déjà un test dans une autre fenêtre. Ferme-la (ou attends la fin) avant d'en lancer un autre :",
                           "GpuOC is already running a test in another window. Close it (or wait for it to finish) before starting another one:"), ConsoleColor.Red);
            Con.Say(Lang.T("deux tests en même temps se marchent dessus et peuvent laisser un mauvais réglage appliqué.",
                           "two tests at once fight over the clocks and can leave a bad setting applied."), ConsoleColor.Red);
        }
    }

    // ===================================================================== CUDA
    class CudaException : Exception
    {
        public int Code;
        public CudaException(int code, string what)
            : base(what + " -> CUDA error " + code + " (" + Cu.ErrName(code) + ")") { Code = code; }
    }

    static class Cu
    {
        const string D = "nvcuda.dll";
        [DllImport(D)] public static extern int cuInit(uint flags);
        [DllImport(D)] public static extern int cuDeviceGetCount(out int count);
        [DllImport(D)] public static extern int cuDeviceGet(out int dev, int ordinal);
        [DllImport(D)] public static extern int cuDeviceGetName(byte[] name, int len, int dev);
        [DllImport(D)] public static extern int cuDeviceGetPCIBusId(byte[] id, int len, int dev);
        [DllImport(D)] public static extern int cuDeviceGetAttribute(out int v, int attrib, int dev);
        [DllImport(D)] public static extern int cuDevicePrimaryCtxRetain(out IntPtr ctx, int dev);
        [DllImport(D)] public static extern int cuDevicePrimaryCtxRelease_v2(int dev);
        [DllImport(D)] public static extern int cuDevicePrimaryCtxReset_v2(int dev);
        [DllImport(D)] public static extern int cuCtxSetCurrent(IntPtr ctx);
        [DllImport(D)] public static extern int cuCtxSynchronize();
        [DllImport(D)] public static extern int cuMemGetInfo_v2(out ulong free, out ulong total);
        [DllImport(D)] public static extern int cuMemAlloc_v2(out ulong dptr, ulong bytes);
        [DllImport(D)] public static extern int cuMemFree_v2(ulong dptr);
        [DllImport(D)] public static extern int cuMemAllocHost_v2(out IntPtr p, ulong bytes);
        [DllImport(D)] public static extern int cuMemFreeHost(IntPtr p);
        [DllImport(D)] public static extern int cuMemcpyHtoD_v2(ulong dst, IntPtr src, ulong bytes);
        [DllImport(D)] public static extern int cuMemcpyDtoH_v2(IntPtr dst, ulong src, ulong bytes);
        [DllImport(D)] public static extern int cuMemcpyDtoDAsync_v2(ulong dst, ulong src, ulong bytes, IntPtr stream);
        [DllImport(D)] public static extern int cuMemsetD32_v2(ulong dst, uint value, ulong count);
        [DllImport(D)] public static extern int cuEventCreate(out IntPtr ev, uint flags);
        [DllImport(D)] public static extern int cuEventDestroy_v2(IntPtr ev);
        [DllImport(D)] public static extern int cuEventRecord(IntPtr ev, IntPtr stream);
        [DllImport(D)] public static extern int cuEventSynchronize(IntPtr ev);
        [DllImport(D)] public static extern int cuEventElapsedTime(out float ms, IntPtr start, IntPtr end);
        [DllImport(D)] public static extern int cuModuleLoadDataEx(out IntPtr module, byte[] image, uint numOptions, int[] options, IntPtr[] values);
        [DllImport(D)] public static extern int cuModuleUnload(IntPtr module);
        [DllImport(D, CharSet = CharSet.Ansi)] public static extern int cuModuleGetFunction(out IntPtr f, IntPtr module, string name);
        [DllImport(D)] public static extern int cuLaunchKernel(IntPtr f, uint gx, uint gy, uint gz, uint bx, uint by, uint bz,
                                                               uint sharedMem, IntPtr stream, IntPtr kernelParams, IntPtr extra);
        [DllImport(D)] static extern int cuGetErrorName(int err, out IntPtr str);

        public const int ATTR_SM_COUNT = 16;
        public const int ATTR_MEM_BUS_WIDTH = 37;

        public static string ErrName(int code)
        {
            try { IntPtr p; if (cuGetErrorName(code, out p) == 0 && p != IntPtr.Zero) return Marshal.PtrToStringAnsi(p); }
            catch { }
            return "?";
        }
        public static void Check(int r, string what) { if (r != 0) throw new CudaException(r, what); }
        public static string Str(byte[] b) { int n = Array.IndexOf(b, (byte)0); if (n < 0) n = b.Length; return Encoding.ASCII.GetString(b, 0, n); }

        // Compile un module PTX (JIT du driver) ; renvoie le log d'erreur en cas d'échec.
        public static IntPtr LoadPtx(string ptx)
        {
            var img = Encoding.ASCII.GetBytes(ptx + "\0");
            IntPtr log = Marshal.AllocHGlobal(16384);
            try
            {
                Marshal.WriteByte(log, 0);
                var opts = new[] { 5, 6 };   // CU_JIT_ERROR_LOG_BUFFER, CU_JIT_ERROR_LOG_BUFFER_SIZE_BYTES
                var vals = new[] { log, (IntPtr)16384 };
                IntPtr mod;
                int rc = cuModuleLoadDataEx(out mod, img, 2, opts, vals);
                if (rc != 0) throw new CudaException(rc, "PTX JIT: " + Marshal.PtrToStringAnsi(log));
                return mod;
            }
            finally { Marshal.FreeHGlobal(log); }
        }
    }

    // ===================================================================== NVML
    [StructLayout(LayoutKind.Sequential)]
    struct NvmlClockOffset
    {
        public uint Version;   // nvmlClockOffset_v1 = sizeof(24) | (1 << 24)
        public int Type;       // NVML_CLOCK_GRAPHICS = 0, NVML_CLOCK_MEM = 2
        public int PState;     // NVML_PSTATE_0 = 0
        public int Offset;
        public int Min;
        public int Max;
    }

    static class Nv
    {
        const string D = "nvml.dll";
        [DllImport(D)] static extern int nvmlInit_v2();
        [DllImport(D)] static extern int nvmlShutdown();
        [DllImport(D)] static extern IntPtr nvmlErrorString(int r);
        [DllImport(D)] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
        [DllImport(D, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetHandleByPciBusId_v2(string bus, out IntPtr dev);
        [DllImport(D)] static extern int nvmlDeviceGetClockInfo(IntPtr dev, int type, out uint mhz);
        [DllImport(D)] static extern int nvmlDeviceGetMaxClockInfo(IntPtr dev, int type, out uint mhz);
        [DllImport(D)] static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint t);
        [DllImport(D)] static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mw);
        [DllImport(D)] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint mw);
        [DllImport(D)] static extern int nvmlDeviceGetPerformanceState(IntPtr dev, out int p);
        [DllImport(D)] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr dev, out ulong r);
        [DllImport(D)] static extern int nvmlDeviceGetClockOffsets(IntPtr dev, ref NvmlClockOffset o);
        [DllImport(D)] static extern int nvmlDeviceSetClockOffsets(IntPtr dev, ref NvmlClockOffset o);
        [DllImport(D)] static extern int nvmlDeviceSetGpuLockedClocks(IntPtr dev, uint minMHz, uint maxMHz);
        [DllImport(D)] static extern int nvmlDeviceResetGpuLockedClocks(IntPtr dev);
        [DllImport(D)] static extern int nvmlSystemGetDriverVersion(byte[] v, uint len);

        // Version du driver ("581.57"), ou null.
        public static string DriverVersion()
        {
            if (!ok) return null;
            try { var b = new byte[80]; return nvmlSystemGetDriverVersion(b, (uint)b.Length) == 0 ? Cu.Str(b) : null; }
            catch { return null; }
        }

        public const int CLK_GRAPHICS = 0, CLK_MEM = 2;
        const uint OffsetV1 = 24 | (1u << 24);
        static bool ok;
        static IntPtr dev;
        public static bool Available { get { return ok; } }

        public static void Init(string pciBusId, int index)
        {
            try
            {
                if (nvmlInit_v2() != 0) return;
                IntPtr d;
                if ((pciBusId == null || nvmlDeviceGetHandleByPciBusId_v2(pciBusId, out d) != 0) &&
                    nvmlDeviceGetHandleByIndex_v2((uint)index, out d) != 0) return;
                dev = d; ok = true;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }
        public static void Shutdown() { if (ok) { ok = false; try { nvmlShutdown(); } catch { } } }
        public static uint MemClock() { uint v; return ok && nvmlDeviceGetClockInfo(dev, 2, out v) == 0 ? v : 0; }
        public static uint GpuClock() { uint v; return ok && nvmlDeviceGetClockInfo(dev, 0, out v) == 0 ? v : 0; }
        public static uint MaxGpuClock() { uint v; return ok && nvmlDeviceGetMaxClockInfo(dev, 0, out v) == 0 ? v : 0; }
        public static int Temp() { uint v; return ok && nvmlDeviceGetTemperature(dev, 0, out v) == 0 ? (int)v : -1; }
        public static double PowerW() { uint v; return ok && nvmlDeviceGetPowerUsage(dev, out v) == 0 ? v / 1000.0 : -1; }
        public static double PowerLimitW() { uint v; return ok && nvmlDeviceGetEnforcedPowerLimit(dev, out v) == 0 ? v / 1000.0 : -1; }
        public static int PState() { int v; return ok && nvmlDeviceGetPerformanceState(dev, out v) == 0 ? v : -1; }

        public static ulong ThrottleReasons()
        {
            ulong r;
            try { return ok && nvmlDeviceGetCurrentClocksThrottleReasons(dev, out r) == 0 ? r : 0; }
            catch (EntryPointNotFoundException) { return 0; }
        }

        // Texte court des limiteurs actifs (puissance, température...).
        public static string LimitersText()
        {
            ulong r = ThrottleReasons();
            var l = new List<string>();
            if ((r & 0x4) != 0) l.Add(Lang.T("puissance", "power"));
            if ((r & 0x20) != 0 || (r & 0x40) != 0) l.Add(Lang.T("température", "thermal"));
            if ((r & 0x8) != 0 || (r & 0x80) != 0) l.Add(Lang.T("ralentissement matériel", "HW slowdown"));
            if ((r & 0x2) != 0) l.Add(Lang.T("fréquence verrouillée", "clock lock"));
            return l.Count == 0 ? "—" : string.Join(", ", l);
        }

        public static int GetOffset(int type, out int off, out int min, out int max)
        {
            off = min = max = 0;
            if (!ok) return 999;
            var o = new NvmlClockOffset { Version = OffsetV1, Type = type, PState = 0 };
            int rc;
            try { rc = nvmlDeviceGetClockOffsets(dev, ref o); }
            catch (EntryPointNotFoundException) { return 13; }
            if (rc == 0) { off = o.Offset; min = o.Min; max = o.Max; }
            return rc;
        }
        public static int SetOffset(int type, int off)
        {
            if (!ok) return 999;
            var o = new NvmlClockOffset { Version = OffsetV1, Type = type, PState = 0, Offset = off };
            try { return nvmlDeviceSetClockOffsets(dev, ref o); }
            catch (EntryPointNotFoundException) { return 13; }
        }
        public static int GetMemOffset(out int off, out int min, out int max) { return GetOffset(CLK_MEM, out off, out min, out max); }
        public static int SetMemOffset(int off) { return SetOffset(CLK_MEM, off); }

        public static int LockGpuClocks(uint minMHz, uint maxMHz)
        {
            if (!ok) return 999;
            try { return nvmlDeviceSetGpuLockedClocks(dev, minMHz, maxMHz); }
            catch (EntryPointNotFoundException) { return 13; }
        }
        public static int ResetGpuLockedClocks()
        {
            if (!ok) return 999;
            try { return nvmlDeviceResetGpuLockedClocks(dev); }
            catch (EntryPointNotFoundException) { return 13; }
        }

        public static string Err(int rc)
        {
            if (rc == 999) return Lang.T("NVML indisponible", "NVML unavailable");
            // Les offsets NVML (nvmlDeviceGet/SetClockOffsets) existent depuis le driver R555.
            if (rc == 13) return Lang.T("fonction absente : mets à jour le driver NVIDIA (555 ou plus récent)",
                                        "function missing: update the NVIDIA driver (555 or newer)") + " (code 13)";
            try { IntPtr p = nvmlErrorString(rc); if (p != IntPtr.Zero) return Marshal.PtrToStringAnsi(p) + " (code " + rc + ")"; }
            catch { }
            return "code " + rc;
        }
    }

    // ===================================================================== console
    static class Con
    {
        static readonly List<KeyValuePair<string, ConsoleColor>> Out = new List<KeyValuePair<string, ConsoleColor>>();
        static int PrevLines;

        public static void L(string s, ConsoleColor c) { Out.Add(new KeyValuePair<string, ConsoleColor>(s ?? "", c)); }
        public static void L(string s) { L(s, ConsoleColor.Gray); }

        public static void Flush()
        {
            int w;
            try { w = Math.Max(40, Console.WindowWidth - 1); } catch { w = 119; }
            try { Console.SetCursorPosition(0, 0); } catch { }
            foreach (var kv in Out)
            {
                Console.ForegroundColor = kv.Value;
                string s = kv.Key.Length > w ? kv.Key.Substring(0, w) : kv.Key;
                Console.WriteLine(s.PadRight(w));
            }
            for (int i = Out.Count; i < PrevLines; i++) Console.WriteLine(new string(' ', w));
            PrevLines = Out.Count;
            Out.Clear();
            Console.ResetColor();
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int h);
        [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr h, out uint mode);
        [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr h, uint mode);
        static int vt = -1; // -1 = pas encore testé, 0 = non, 1 = séquences VT actives

        [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);

        // Agrandit la fenêtre au lancement (plein écran fenêtré : le menu et les tableaux tiennent sans défiler).
        public static void Maximize()
        {
            try
            {
                IntPtr w = GetConsoleWindow();
                if (w != IntPtr.Zero && !Console.IsOutputRedirected) ShowWindow(w, 3); // SW_MAXIMIZE
            }
            catch { }
        }

        // Un clic dans la fenêtre met la console en mode « Sélection » : Windows bloque alors tout affichage du programme,
        // donc le test entier se fige jusqu'à une touche. On coupe ce mode (Édition rapide) pendant l'exécution.
        public static void DisableQuickEdit()
        {
            try
            {
                IntPtr h = GetStdHandle(-10);
                uint m;
                if (!GetConsoleMode(h, out m)) return;
                uint orig = m;
                if (SetConsoleMode(h, (m & ~0x0040u) | 0x0080u)) // - ENABLE_QUICK_EDIT_MODE, + ENABLE_EXTENDED_FLAGS
                    AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { SetConsoleMode(h, orig); } catch { } };
            }
            catch { }
        }

        // Efface l'écran ET l'historique de défilement : sinon, dans Windows Terminal, un menu plus haut que la fenêtre
        // laisse son début dans l'historique et il s'empile à chaque retour au menu.
        public static void SafeClear()
        {
            try { Console.Clear(); } catch (IOException) { }
            if (vt < 0)
            {
                vt = 0;
                try
                {
                    if (!Console.IsOutputRedirected)
                    {
                        IntPtr h = GetStdHandle(-11);
                        uint m;
                        if (GetConsoleMode(h, out m) && SetConsoleMode(h, m | 0x0004)) vt = 1; // ENABLE_VIRTUAL_TERMINAL_PROCESSING
                    }
                }
                catch { }
            }
            if (vt == 1) { try { Console.Write("\x1b[3J\x1b[H"); } catch { } }
            PrevLines = 0;
        }

        public static void Pause(bool noPause)
        {
            if (noPause) return;
            Console.WriteLine();
            Console.WriteLine(Lang.T("Appuie sur une touche pour fermer...", "Press any key to close..."));
            try { Console.ReadKey(true); } catch { }
        }

        public static void Say(string s, ConsoleColor c)
        {
            Console.ForegroundColor = c;
            Console.WriteLine(s);
            Console.ResetColor();
        }

        // Attend une touche parmi 'allowed' (majuscules ; '\r' = Entrée). Renvoie '\r' si l'entrée est redirigée.
        public static char Ask(string allowed)
        {
            while (true)
            {
                ConsoleKeyInfo k;
                try { k = Console.ReadKey(true); } catch { return '\r'; }
                char c = k.Key == ConsoleKey.Enter ? '\r' : char.ToUpperInvariant(k.KeyChar);
                if (allowed.IndexOf(c) >= 0) { Console.WriteLine(c == '\r' ? "" : c.ToString()); return c; }
            }
        }

        // Oui/non bilingue (O/Y = oui).
        public static bool YesNo()
        {
            char c = Ask("OYN");
            return c == 'O' || c == 'Y';
        }
    }

    // ===================================================================== admin
    static class Admin
    {
        public static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }

        public static bool RelaunchElevated(IEnumerable<string> args)
        {
            var list = args.Select(x => "\"" + x + "\"").ToList();
            list.Add("--lang"); list.Add(Lang.Code);
            list.Add("--ocmode"); list.Add(Settings.ModeCode);
            var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, string.Join(" ", list))
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };
            try { Process.Start(psi); return true; }
            catch (Win32Exception) { return false; }
        }
    }

    // ===================================================================== fichier INI (profils Afterburner)
    class Ini
    {
        public List<string> Lines = new List<string>();

        public static Ini Load(string path)
        {
            var ini = new Ini();
            ini.Lines = File.ReadAllLines(path, Encoding.Default).ToList();
            return ini;
        }
        public void Save(string path) { File.WriteAllLines(path, Lines, Encoding.Default); }

        int SectionStart(string sec)
        {
            string h = "[" + sec + "]";
            for (int i = 0; i < Lines.Count; i++) if (string.Equals(Lines[i].Trim(), h, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
        int SectionEnd(int start)
        {
            for (int i = start + 1; i < Lines.Count; i++) if (Lines[i].TrimStart().StartsWith("[")) return i;
            return Lines.Count;
        }

        public bool HasSection(string sec) { return SectionStart(sec) >= 0; }

        // Clés d'une section (dans l'ordre du fichier).
        public List<KeyValuePair<string, string>> Keys(string sec)
        {
            var l = new List<KeyValuePair<string, string>>();
            int s = SectionStart(sec);
            if (s < 0) return l;
            int e = SectionEnd(s);
            for (int i = s + 1; i < e; i++)
            {
                int eq = Lines[i].IndexOf('=');
                if (eq > 0) l.Add(new KeyValuePair<string, string>(Lines[i].Substring(0, eq).Trim(), Lines[i].Substring(eq + 1).Trim()));
            }
            return l;
        }

        public void RemoveSection(string sec)
        {
            int s = SectionStart(sec);
            if (s < 0) return;
            Lines.RemoveRange(s, SectionEnd(s) - s);
        }

        public string Get(string sec, string key)
        {
            int s = SectionStart(sec);
            if (s < 0) return null;
            int e = SectionEnd(s);
            for (int i = s + 1; i < e; i++)
            {
                int eq = Lines[i].IndexOf('=');
                if (eq > 0 && string.Equals(Lines[i].Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return Lines[i].Substring(eq + 1).Trim();
            }
            return null;
        }

        public void Set(string sec, string key, string val)
        {
            int s = SectionStart(sec);
            if (s < 0)
            {
                Lines.Add("[" + sec + "]");
                Lines.Add(key + "=" + val);
                return;
            }
            int e = SectionEnd(s);
            for (int i = s + 1; i < e; i++)
            {
                int eq = Lines[i].IndexOf('=');
                if (eq > 0 && string.Equals(Lines[i].Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    Lines[i] = key + "=" + val;
                    return;
                }
            }
            int ins = e;
            while (ins - 1 > s && Lines[ins - 1].Trim().Length == 0) ins--;
            Lines.Insert(ins, key + "=" + val);
        }
    }

    // ===================================================================== courbe tension/fréquence Afterburner
    // Format du blob VFCurve (déduit des profils Afterburner) :
    //   u32 0x00020000, u32 nombre de points (127), u32 0, puis par point 3 float : tension (mV), fréquence (MHz), offset (MHz).
    //   Fréquence réelle = fréquence + offset. Les points "aplatis" (undervolt) ont un gros offset négatif.
    class VfPoint { public float V, F, Off; }

    static class VfCurve
    {
        public static byte[] FromHex(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return null;
            var b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }
        public static string ToHex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("X2"));
            return sb.ToString();
        }

        public static List<VfPoint> Parse(byte[] b)
        {
            if (b == null || b.Length < 12) return null;
            uint n = BitConverter.ToUInt32(b, 4);
            if (n == 0 || n > 512 || b.Length < 12 + n * 12) return null;
            var pts = new List<VfPoint>();
            for (int i = 0; i < n; i++)
            {
                int o = 12 + i * 12;
                pts.Add(new VfPoint { V = BitConverter.ToSingle(b, o), F = BitConverter.ToSingle(b, o + 4), Off = BitConverter.ToSingle(b, o + 8) });
            }
            return pts;
        }

        public static byte[] Build(byte[] template, List<VfPoint> pts)
        {
            var b = (byte[])template.Clone();
            for (int i = 0; i < pts.Count; i++)
            {
                int o = 12 + i * 12;
                Array.Copy(BitConverter.GetBytes(pts[i].V), 0, b, o, 4);
                Array.Copy(BitConverter.GetBytes(pts[i].F), 0, b, o + 4, 4);
                Array.Copy(BitConverter.GetBytes(pts[i].Off), 0, b, o + 8, 4);
            }
            return b;
        }

        // Courbe stock (fréquence réelle par point).
        public static List<VfPoint> Stock(List<VfPoint> defaults)
        {
            return defaults.Select(p => new VfPoint { V = p.V, F = p.F + p.Off, Off = 0 }).ToList();
        }

        // Offset global 'off' (MHz) + plafond 'cap' (0 = pas de plafond) -> même courbe qu'Afterburner :
        // le premier point qui atteint le plafond est calé dessus, tous les points au-dessus sont aplatis.
        public static List<VfPoint> Make(List<VfPoint> stock, int off, int cap)
        {
            var r = new List<VfPoint>();
            int anchor = -1;
            for (int i = 0; i < stock.Count; i++)
            {
                float f = stock[i].F;
                if (cap <= 0 || f + off < cap) r.Add(new VfPoint { V = stock[i].V, F = f, Off = off });
                else if (anchor < 0) { anchor = i; r.Add(new VfPoint { V = stock[i].V, F = f, Off = cap - f }); }
                else r.Add(null);
            }
            if (anchor >= 0 && anchor + 1 < stock.Count)
            {
                float maxF = stock.Max(p => p.F);
                float cFlat = Math.Min(500f - stock[anchor + 1].F, (cap - 30f) - maxF);
                for (int i = anchor + 1; i < stock.Count; i++)
                    r[i] = new VfPoint { V = stock[i].V, F = cap - cFlat, Off = cFlat };
            }
            return r;
        }

        // Tension estimée pour tenir 'clock' MHz avec un offset 'off' (premier point de la courbe qui y arrive).
        public static double Voltage(List<VfPoint> stock, int off, double clock)
        {
            if (stock == null || stock.Count == 0 || clock <= 0) return double.NaN;
            foreach (var p in stock) if (p.F + off >= clock - 7) return p.V;
            return stock[stock.Count - 1].V;
        }
    }

    // ===================================================================== état actuel (OC actif ou non)
    static class Status
    {
        // Lignes colorées décrivant ce qui est appliqué en ce moment. Lecture seule, pas besoin d'admin.
        public static List<KeyValuePair<string, ConsoleColor>> Lines(int pciBus)
        {
            var l = new List<KeyValuePair<string, ConsoleColor>>();
            Action<string, ConsoleColor> add = (s, c) => l.Add(new KeyValuePair<string, ConsoleColor>(s, c));
            if (!Nv.Available) { add(Lang.T("NVML indisponible : état inconnu.", "NVML unavailable: state unknown."), ConsoleColor.Red); return l; }

            int mo, co, mn, mx;
            bool memOk = Nv.GetMemOffset(out mo, out mn, out mx) == 0;
            bool coreOk = Nv.GetOffset(Nv.CLK_GRAPHICS, out co, out mn, out mx) == 0;
            if (!memOk) add(Lang.T("VRAM  : offset illisible", "VRAM  : offset unreadable"), ConsoleColor.Yellow);
            // L'offset driver (= curseur Memory Clock d'Afterburner) est en débit effectif : la fréquence réelle monte de moitié.
            else if (mo != 0) add(Lang.T("VRAM  : OC ACTIF, ", "VRAM  : OC ACTIVE, ") + (mo > 0 ? "+" : "") + mo / 2 + " MHz  (" +
                                  Lang.T("offset Afterburner ", "Afterburner offset ") + (mo > 0 ? "+" : "") + mo + ")", ConsoleColor.Green);
            else add(Lang.T("VRAM  : stock (aucun OC)", "VRAM  : stock (no OC)"), ConsoleColor.DarkGray);
            if (!coreOk) add(Lang.T("Core  : offset illisible", "Core  : offset unreadable"), ConsoleColor.Yellow);
            else if (co != 0) add(Lang.T("Core  : offset global ACTIF ", "Core  : global offset ACTIVE ") + (co > 0 ? "+" : "") + co, ConsoleColor.Green);
            else add(Lang.T("Core  : pas d'offset global (une courbe Afterburner peut quand même être appliquée)",
                            "Core  : no global offset (an Afterburner curve may still be applied)"), ConsoleColor.DarkGray);

            string ocCfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocapply_demarrage.txt");
            if (File.Exists(ocCfg))
            {
                string a = "";
                try { a = File.ReadAllText(ocCfg).Trim(); } catch { }
                add(Lang.T("OcApply : appliqué à chaque démarrage de Windows (", "OcApply: applied at every Windows startup (") + a + ")", ConsoleColor.Green);
            }
            else add(Lang.T("OcApply : rien d'installé au démarrage", "OcApply: nothing installed at startup"), ConsoleColor.DarkGray);

            string dir = Afterburner.Dir;
            if (dir == null) { add(Lang.T("Afterburner : non installé", "Afterburner: not installed"), ConsoleColor.DarkGray); return l; }
            bool running = Afterburner.IsRunning;
            string prof = Afterburner.FindGpuProfile(pciBus);
            string sMem = null, sCurve = null, sCore = null;
            if (prof != null)
            {
                try
                {
                    var ini = Ini.Load(prof);
                    sMem = ini.Get("Startup", "MemClkBoost");
                    sCurve = ini.Get("Startup", "VFCurve");
                    sCore = ini.Get("Startup", "CoreClkBoost");
                }
                catch { }
            }
            bool startup = !string.IsNullOrEmpty(sMem) || !string.IsNullOrEmpty(sCurve) || !string.IsNullOrEmpty(sCore);
            add("Afterburner : " + (running ? Lang.T("ouvert", "running") : Lang.T("fermé", "closed")) + "  |  " +
                (startup
                    ? Lang.T("applique un profil au démarrage de Windows", "applies a profile at Windows startup") +
                      (!string.IsNullOrEmpty(sMem) ? "  (Memory Clock +" + (long.Parse(sMem) / 1000) + ")" : "") +
                      (!string.IsNullOrEmpty(sCurve) ? Lang.T("  (courbe core)", "  (core curve)") : "")
                    : File.Exists(ocCfg)
                        ? Lang.T("n'applique rien au démarrage (OcApply s'en charge)", "applies nothing at startup (OcApply handles it)")
                        : Lang.T("n'applique RIEN au démarrage -> l'OC disparaît à chaque redémarrage",
                                 "applies NOTHING at startup -> the OC is lost at every reboot")),
                startup || File.Exists(ocCfg) ? ConsoleColor.Green : ConsoleColor.Yellow);
            if (startup && !running)
                add(Lang.T("  (Afterburner doit se lancer avec Windows pour appliquer ce profil)", "  (Afterburner must start with Windows to apply it)"), ConsoleColor.Yellow);
            return l;
        }

        public static void Print(int pciBus)
        {
            foreach (var kv in Lines(pciBus)) Con.Say(kv.Key, kv.Value);
        }
    }

    // ===================================================================== MSI Afterburner
    class AbCandidate
    {
        public string Label;
        public Dictionary<string, string> Keys = new Dictionary<string, string>();
        // Appelé après l'application du profil ; peut corriger via AbSession.Reapply. Renvoie un message.
        public Func<AbSession, string> Verify;
    }

    class AbSession
    {
        public string ProfilePath;
        public int Slot;
        public bool Startup;

        // Réécrit des clés dans le profil (et au démarrage si choisi), puis réapplique via Afterburner.
        public void Reapply(Dictionary<string, string> keys)
        {
            Afterburner.Stop();
            Afterburner.WriteKeys(ProfilePath, Slot, keys, Startup);
            Afterburner.Start(Slot);
            Thread.Sleep(6000);
        }
    }

    static class Afterburner
    {
        public static string Dir
        {
            get
            {
                foreach (var p in Process.GetProcessesByName("MSIAfterburner"))
                {
                    try { return Path.GetDirectoryName(p.MainModule.FileName); } catch { }
                }
                var c = new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "MSI Afterburner"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MSI Afterburner")
                };
                foreach (var d in c) if (File.Exists(Path.Combine(d, "MSIAfterburner.exe"))) return d;
                return null;
            }
        }

        public static bool IsRunning { get { return Process.GetProcessesByName("MSIAfterburner").Length > 0; } }

        public static void Stop()
        {
            foreach (var p in Process.GetProcessesByName("MSIAfterburner"))
            {
                try { p.Kill(); p.WaitForExit(8000); } catch { }
            }
            Thread.Sleep(500);
        }

        // slot 0 = lancement normal, sans appliquer de profil.
        public static void Start(int slot)
        {
            string d = Dir;
            if (d == null) return;
            Process.Start(new ProcessStartInfo(Path.Combine(d, "MSIAfterburner.exe"), slot > 0 ? "-Profile" + slot : "")
            {
                UseShellExecute = true,
                WorkingDirectory = d
            });
        }

        // Vrai si SaveFlow vient d'écrire et d'appliquer un nouveau profil (à garder à la fin du test).
        public static bool ProfileSaved;

        // Fichier de profil du GPU : "VEN_10DE&DEV_xxxx&...&BUS_<bus>&DEV_0&FN_0.cfg".
        public static string FindGpuProfile(int pciBus)
        {
            string d = Dir;
            if (d == null) return null;
            string pd = Path.Combine(d, "Profiles");
            if (!Directory.Exists(pd)) return null;
            var files = Directory.GetFiles(pd, "VEN_10DE*.cfg");
            if (files.Length == 0) return null;
            if (files.Length == 1) return files[0];
            var m = files.FirstOrDefault(f => Path.GetFileName(f).IndexOf("&BUS_" + pciBus + "&", StringComparison.OrdinalIgnoreCase) >= 0);
            return m ?? files[0];
        }

        public static int PciBusFromId(string busId)
        {
            // "0000:01:00.0" -> 1
            try { var parts = busId.Split(':'); return Convert.ToInt32(parts[parts.Length - 2], 16); }
            catch { return 1; }
        }

        // Courbe stock du GPU (section [Defaults] capturée par Afterburner).
        public static byte[] DefaultCurveBlob(int pciBus)
        {
            try
            {
                string p = FindGpuProfile(pciBus);
                if (p == null) return null;
                var b = VfCurve.FromHex(Ini.Load(p).Get("Defaults", "VFCurve"));
                return VfCurve.Parse(b) != null ? b : null;
            }
            catch { return null; }
        }

        public static bool SlotUsed(Ini ini, int slot)
        {
            string s = "Profile" + slot;
            foreach (var k in new[] { "CoreClkBoost", "VFCurve", "MemClkBoost" })
                if (!string.IsNullOrEmpty(ini.Get(s, k))) return true;
            return false;
        }

        public static void WriteKeys(string profPath, int slot, Dictionary<string, string> keys, bool startup)
        {
            var ini = Ini.Load(profPath);
            string sec = "Profile" + slot;
            if (ini.Get(sec, "Format") == null) ini.Set(sec, "Format", "2");
            foreach (var kv in keys) ini.Set(sec, kv.Key, kv.Value);
            if (startup)
            {
                ini.Set("Startup", "Format", "2");
                foreach (var k in new[] { "CoreClkBoost", "VFCurve", "MemClkBoost" })
                {
                    string v = ini.Get(sec, k);
                    if (v != null) ini.Set("Startup", k, v);
                }
            }
            ini.Save(profPath);

            // Marqueur de slot utilisé par Afterburner (Profiles\ProfileN.cfg).
            string marker = Path.Combine(Path.GetDirectoryName(profPath), "Profile" + slot + ".cfg");
            if (!File.Exists(marker)) File.WriteAllText(marker, "[Settings]\r\nProfileContents=1\r\n", Encoding.Default);
        }

        // Dialogue complet : choix du réglage, du slot, du démarrage, écriture, application, vérification.
        public static void SaveFlow(List<AbCandidate> cands, int pciBus, string backupDir)
        {
            if (cands == null || cands.Count == 0) return;
            Console.WriteLine();
            Con.Say(Lang.T("=== Sauvegarde dans MSI Afterburner ===", "=== Save to MSI Afterburner ==="), ConsoleColor.Cyan);
            string prof = FindGpuProfile(pciBus);
            if (Dir == null) { Con.Say(Lang.T("MSI Afterburner introuvable : sauvegarde impossible.", "MSI Afterburner not found: cannot save."), ConsoleColor.Yellow); return; }
            if (prof == null) { Con.Say(Lang.T("Profil GPU d'Afterburner introuvable : lance Afterburner une fois, puis réessaie.", "Afterburner GPU profile not found: run Afterburner once, then retry."), ConsoleColor.Yellow); return; }

            string letters = "";
            for (int i = 0; i < cands.Count && i < 26; i++)
            {
                char l = (char)('A' + i);
                letters += l;
                Console.WriteLine("  [" + l + "] " + cands[i].Label);
            }
            Console.WriteLine(Lang.T("  [Entrée] ne rien sauvegarder", "  [Enter] don't save"));
            Console.Write(Lang.T("Choix : ", "Choice: "));
            char c = Con.Ask("\r" + letters);
            if (c == '\r') return;
            var cand = cands[c - 'A'];

            var ini = Ini.Load(prof);
            Console.WriteLine(Lang.T("Dans quel profil Afterburner ? ", "Which Afterburner profile slot? "));
            for (int s = 1; s <= 5; s++)
                Console.WriteLine("  [" + s + "] " + (SlotUsed(ini, s) ? Lang.T("occupé", "in use") : Lang.T("vide", "empty")));
            Console.Write(Lang.T("Slot (1-5, Entrée = annuler) : ", "Slot (1-5, Enter = cancel): "));
            char sc = Con.Ask("12345\r");
            if (sc == '\r') return;
            int slot = sc - '0';
            if (SlotUsed(ini, slot))
            {
                Console.Write(Lang.T("Le profil " + slot + " contient déjà des réglages. L'écraser ? [O/N] ",
                                     "Profile " + slot + " already has settings. Overwrite? [Y/N] "));
                if (!Con.YesNo()) return;
            }
            Console.Write(Lang.T("L'appliquer aussi au démarrage de Windows ? [O/N] ", "Also apply it at Windows startup? [Y/N] "));
            bool startup = Con.YesNo();
            if (IsRunning)
            {
                Console.Write(Lang.T("Afterburner est ouvert : il va être fermé puis relancé. Continuer ? [O/N] ",
                                     "Afterburner is running: it will be closed and restarted. Continue? [Y/N] "));
                if (!Con.YesNo()) return;
            }

            try
            {
                string backup = Path.Combine(backupDir, "afterburner_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".cfg");
                File.Copy(prof, backup, true);
                Stop();
                WriteKeys(prof, slot, cand.Keys, startup);
                Start(slot);
                ProfileSaved = true;
                Con.Say(Lang.T("Profil " + slot + " écrit et appliqué par Afterburner.", "Profile " + slot + " written and applied by Afterburner."), ConsoleColor.Green);
                Console.WriteLine(Lang.T("Ancien fichier sauvegardé : ", "Previous file backed up: ") + backup);
                if (cand.Verify != null)
                {
                    Console.WriteLine(Lang.T("Vérification de ce qu'Afterburner a appliqué...", "Checking what Afterburner applied..."));
                    Thread.Sleep(6000);
                    string msg = cand.Verify(new AbSession { ProfilePath = prof, Slot = slot, Startup = startup });
                    if (!string.IsNullOrEmpty(msg)) Console.WriteLine(msg);
                }
            }
            catch (Exception ex)
            {
                Con.Say(Lang.T("Échec de la sauvegarde : ", "Save failed: ") + ex.Message, ConsoleColor.Red);
            }
        }
    }

    // ===================================================================== réglages Afterburner pendant un test
    // Avant un test, les réglages appliqués par MSI Afterburner (offsets, courbe tension/fréquence, power limit...)
    // faussent la mesure. Plutôt que de demander un Reset, le test les désapplique lui-même :
    //   1. Afterburner est fermé ; un profil "stock" (sa section [Defaults]) est écrit dans un slot temporaire ;
    //   2. Afterburner est relancé sur ce slot pour l'appliquer, puis refermé ; le fichier de profil est remis
    //      exactement comme avant (aucun slot de l'utilisateur ne change) ;
    //   3. à la fin, ses réglages de démarrage sont réappliqués de la même façon ([Startup] d'Afterburner, puis
    //      ocapply_demarrage.txt ou à défaut les offsets d'avant), et Afterburner est relancé s'il était ouvert.
    // Si un nouveau profil vient d'être enregistré (SaveFlow), c'est lui qui reste appliqué.
    // Chronométrage des étapes de démarrage/fin, dans gpuoc_etapes.txt (pour trouver ce qui est lent).
    static class Steps
    {
        static readonly Stopwatch Sw = Stopwatch.StartNew();
        static double last;
        static string PathTxt { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gpuoc_etapes.txt"); } }

        public static void Reset()
        {
            Sw.Restart(); last = 0;
            try { File.WriteAllText(PathTxt, "GpuOC " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n"); } catch { }
        }

        // Renvoie la durée depuis l'étape précédente, en secondes.
        public static double Mark(string what)
        {
            double now = Sw.Elapsed.TotalSeconds, d = now - last;
            last = now;
            try { File.AppendAllText(PathTxt, string.Format(CultureInfo.InvariantCulture, "{0,8:0.0} s  (+{1,6:0.0} s)  {2}\r\n", now, d, what)); } catch { }
            return d;
        }
    }

    static class AbNeutral
    {
        static bool active, wasRunning, snapOk;
        static string prof;
        static int pciBus, snapCore, snapMem;
        static string BackupPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "afterburner_a_restaurer.cfg"); } }
        static string OcApplyCfg { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocapply_demarrage.txt"); } }
        static string T(string fr, string en) { return Lang.T(fr, en); }

        public static void Begin(int device)
        {
            try
            {
                pciBus = 1;
                try
                {
                    int dev; var pb = new byte[64];
                    if (Cu.cuInit(0) == 0 && Cu.cuDeviceGet(out dev, device) == 0 && Cu.cuDeviceGetPCIBusId(pb, pb.Length, dev) == 0)
                        pciBus = Afterburner.PciBusFromId(Cu.Str(pb));
                }
                catch { }
                Steps.Mark("Begin: CUDA bus");
                prof = Afterburner.FindGpuProfile(pciBus);
                RecoverPending();
                Steps.Mark("Begin: profil trouvé / profile found");
                if (prof == null) return;
                var ini = Ini.Load(prof);
                var stock = ini.Keys("Defaults").Where(k => k.Value.Length > 0).ToList();
                if (stock.Count(k => !k.Key.Equals("Format", StringComparison.OrdinalIgnoreCase)) == 0) return;

                Nv.Init(null, device);
                int mn, mx;
                snapOk = Nv.GetOffset(Nv.CLK_GRAPHICS, out snapCore, out mn, out mx) == 0 & Nv.GetMemOffset(out snapMem, out mn, out mx) == 0;
                wasRunning = Afterburner.IsRunning;
                Console.WriteLine(T("Désactivation des réglages MSI Afterburner pour le test (ils sont réappliqués à la fin)...",
                                    "Un-applying MSI Afterburner settings for the test (they are re-applied at the end)..."));
                active = true;
                var sw = Stopwatch.StartNew();
                ApplyViaTempSlot(stock);

                // Filet de sécurité : si Afterburner n'a rien appliqué, au moins les offsets globaux repartent de 0.
                int co, mo;
                if (Nv.GetOffset(Nv.CLK_GRAPHICS, out co, out mn, out mx) == 0 && co != 0) Nv.SetOffset(Nv.CLK_GRAPHICS, 0);
                if (Nv.GetMemOffset(out mo, out mn, out mx) == 0 && mo != 0) Nv.SetMemOffset(0);
                Nv.ResetGpuLockedClocks();
                Nv.Shutdown();
                Steps.Mark("Begin: offsets NVML remis à 0 / NVML offsets reset");
                Con.Say(T("  terminé en ", "  done in ") + sw.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s", ConsoleColor.DarkGray);
            }
            catch (Exception ex)
            {
                Con.Say(T("Impossible de désactiver les réglages Afterburner : ", "Could not un-apply the Afterburner settings: ") + ex.Message, ConsoleColor.Yellow);
            }
        }

        public static void End()
        {
            if (!active) return;
            active = false;
            try
            {
                Console.WriteLine();
                if (Afterburner.ProfileSaved)
                {
                    Console.WriteLine(T("Afterburner garde le profil qui vient d'être enregistré.", "Afterburner keeps the profile that was just saved."));
                    return;
                }
                Steps.Mark("End: début / start");
                Console.WriteLine(T("Réapplication de tes réglages de démarrage...", "Re-applying your startup settings..."));
                var startup = Ini.Load(prof).Keys("Startup").Where(k => k.Value.Length > 0).ToList();
                bool abHas = startup.Any(k => !k.Key.Equals("Format", StringComparison.OrdinalIgnoreCase));
                if (abHas) ApplyViaTempSlot(startup);

                // Par-dessus, comme au démarrage de Windows : OcApply (tâche lancée après Afterburner), sinon les offsets d'avant.
                Nv.Init(null, 0);
                if (File.Exists(OcApplyCfg)) ApplyOcApplyConfig();
                else if (snapOk && !abHas) { Nv.SetOffset(Nv.CLK_GRAPHICS, snapCore); Nv.SetMemOffset(snapMem); }
                Nv.Shutdown();

                if (wasRunning && !Afterburner.IsRunning) Afterburner.Start(0);
                Steps.Mark("End: terminé / done");
                Con.Say(T("Réglages d'avant le test réappliqués", "Pre-test settings re-applied") +
                        (abHas ? T(" (profil de démarrage Afterburner", " (Afterburner startup profile") + (File.Exists(OcApplyCfg) ? " + OcApply)" : ")") :
                         File.Exists(OcApplyCfg) ? " (OcApply)" : "") + ".", ConsoleColor.Green);
                if (!abHas && wasRunning)
                    Console.WriteLine(T("Afterburner n'a pas de profil de démarrage : si tu avais appliqué un profil à la main, reclique dessus.",
                                        "Afterburner has no startup profile: if you had applied a profile by hand, click it again."));
            }
            catch (Exception ex)
            {
                Con.Say(T("Réapplication incomplète : ", "Re-apply incomplete: ") + ex.Message + T(" (un redémarrage remet tout comme au démarrage).", " (a reboot puts everything back as at startup)."), ConsoleColor.Yellow);
            }
        }

        // Fenêtre fermée en plein test : pas le temps de tout refaire, on relance au moins Afterburner
        // (il réapplique son profil de démarrage).
        public static void OnClose()
        {
            if (!active || Afterburner.ProfileSaved) return;
            active = false;
            try { if (wasRunning && !Afterburner.IsRunning) Afterburner.Start(0); } catch { }
        }

        // Écrit les clés dans un slot vide (sinon le 5), fait appliquer ce slot par Afterburner, puis remet
        // le fichier de profil à l'identique. La copie de secours n'existe que pendant ces quelques secondes.
        static void ApplyViaTempSlot(List<KeyValuePair<string, string>> keys)
        {
            File.Copy(prof, BackupPath, true);
            var original = File.ReadAllBytes(prof);
            string pdir = Path.GetDirectoryName(prof);
            var ini = Ini.Load(prof);
            int slot = 5;
            for (int s = 1; s <= 5; s++) if (!Afterburner.SlotUsed(ini, s)) { slot = s; break; }
            string marker = Path.Combine(pdir, "Profile" + slot + ".cfg");
            bool markerCreated = !File.Exists(marker);
            try
            {
                Console.Write(T("  fermeture d'Afterburner... ", "  closing Afterburner... "));
                Afterburner.Stop();
                Steps.Mark("TempSlot: Afterburner fermé / closed");
                string sec = "Profile" + slot;
                ini.RemoveSection(sec);
                if (!keys.Any(k => k.Key.Equals("Format", StringComparison.OrdinalIgnoreCase))) ini.Set(sec, "Format", "2");
                foreach (var kv in keys) ini.Set(sec, kv.Key, kv.Value);
                ini.Save(prof);
                if (markerCreated) File.WriteAllText(marker, "[Settings]\r\nProfileContents=1\r\n", Encoding.Default);
                Console.Write(T("application du profil... ", "applying the profile... "));
                Afterburner.Start(slot);
                Steps.Mark("TempSlot: Afterburner lancé / started (-Profile" + slot + ")");
                Thread.Sleep(6000);
                Afterburner.Stop();
                Steps.Mark("TempSlot: 6 s + fermeture / close");
                Console.WriteLine("OK");
            }
            finally
            {
                File.WriteAllBytes(prof, original);
                if (markerCreated) { try { File.Delete(marker); } catch { } }
                try { File.Delete(BackupPath); } catch { }
            }
        }

        // Plantage pendant les quelques secondes où le profil était modifié : on remet la copie.
        static void RecoverPending()
        {
            if (!File.Exists(BackupPath)) return;
            try
            {
                if (prof != null)
                {
                    Afterburner.Stop();
                    File.Copy(BackupPath, prof, true);
                }
                File.Delete(BackupPath);
            }
            catch { }
        }

        static void ApplyOcApplyConfig()
        {
            string[] a;
            try { a = File.ReadAllText(OcApplyCfg).Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries); }
            catch { return; }
            for (int i = 0; i + 1 < a.Length; i++)
            {
                int v;
                if (!int.TryParse(a[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) continue;
                string k = a[i].ToLowerInvariant();
                if (k == "--mem") Nv.SetOffset(Nv.CLK_MEM, v);
                else if (k == "--core") Nv.SetOffset(Nv.CLK_GRAPHICS, v);
                else if (k == "--lock") { if (v > 0) Nv.LockGpuClocks(210, (uint)v); else Nv.ResetGpuLockedClocks(); }
            }
        }
    }
}
