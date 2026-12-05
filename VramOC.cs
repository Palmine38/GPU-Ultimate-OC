// VramOC - testeur de débit VRAM pour trouver la limite d'overclock mémoire (GDDR6/GDDR6X).
// VramOC - VRAM bandwidth tester to find the memory overclock limit (GDDR6/GDDR6X).
//
// La GDDR6 corrige ses erreurs de transfert (EDC : CRC + retransmission) : trop overclockée, elle ne plante
// pas mais le débit réel baisse, ou des données finissent corrompues. Le programme mesure le débit réel
// (copies VRAM->VRAM via CUDA), lit la fréquence via NVML et vérifie l'intégrité des données.
//  - Manuel : tu montes la fréquence dans Afterburner, chaque palier est mesuré.
//  - Auto   : le programme applique lui-même les offsets mémoire (admin), trouve la limite, restaure l'origine,
//             puis propose de sauvegarder le résultat dans un profil MSI Afterburner.
// Compilation : build.bat (csc.exe fourni avec Windows) — fichiers VramOC.cs + Common.cs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OcTools;

namespace VramOC
{
    class Bucket
    {
        public uint Clock;
        public int Offset = int.MinValue;
        public List<double> Samples = new List<double>();
        public int Verifies;
        public long Errors;

        public double Median()
        {
            if (Samples.Count == 0) return 0;
            var s = Samples.OrderBy(x => x).ToList();
            int n = s.Count;
            return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
        }
        public double StdPct()
        {
            int n = Samples.Count;
            if (n < 2) return 0;
            double m = Samples.Average();
            double v = Samples.Sum(x => (x - m) * (x - m)) / (n - 1);
            return Math.Sqrt(v) / m * 100;
        }
    }

    class Row
    {
        public Bucket B;
        public double Med, StdPct, Peak, Eff, Gain = double.NaN, Drop;
        public bool Enough;
        public string Verdict;
        public ConsoleColor Color;
        public int Level;   // -1 en cours, 0 OK, 1 gain réduit, 2 gain très réduit, 3 régression/erreurs
    }

    static class Program
    {
        static string T(string fr, string en) { return Lang.T(fr, en); }

        // --- paramètres ---
        static int BufMB = 512, Device = 0, SampleMs = 200, VerifySec = 30, MinSamples = 30, DurationSec = 0;
        static bool NoPause, NoElevate, AutoMode, ManualForced;
        const int SettleSamples = 3;
        const uint ClockTol = 3;

        // --- mode auto ---
        static int AutoBaselineSec = 30, AutoCoarseSec = 20, AutoFineSec = 30, AutoConfirmSec = 90;
        const int CoarseClk = 100, FineClk = 25, MaxClkGain = 1500;
        static int OrigOffset, OffMin, OffMax;
        static int CurOffset = int.MinValue;
        static bool OffsetTouched;
        static readonly object OffsetLock = new object();
        static string RestorePath, RestoreWarning = "";
        static string Phase = "";
        static readonly Stopwatch AutoTimer = new Stopwatch();
        static readonly List<string> Events = new List<string>();
        static readonly List<int> CrashedOffsets = new List<int>();
        static readonly Dictionary<int, uint> OffsetClock = new Dictionary<int, uint>();
        static int ResultOffset = int.MinValue, ResultFine;
        static uint ResultClock, BaseClock;
        static double Ratio;
        static bool Interrupted;

        static ulong Size, BufA, BufB;
        static IntPtr HostBuf, EvStart, EvStop;
        static bool CtxRetained;
        const ulong Chunk = 64UL << 20;
        static int BusBits, CudaDev, PciBus = 1;
        static string GpuName = "?";
        static ulong Seed;
        static int Iters;

        static readonly SortedDictionary<uint, Bucket> Buckets = new SortedDictionary<uint, Bucket>();
        static uint CurClock;
        static int Settle = SettleSamples;
        static double LastGbps;
        static long TotalVerifies, TotalErrors;
        static string LastVerify;
        static readonly Stopwatch VerifyTimer = Stopwatch.StartNew();
        static volatile bool Quit;
        static StreamWriter Log;
        static string LogPath, ResultPath;
        static string Message = "";

        delegate bool ConsoleCtrlDelegate(int ctrlType);
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate h, bool add);
        static readonly ConsoleCtrlDelegate CtrlHandler = OnConsoleCtrl;

        static bool OnConsoleCtrl(int type)
        {
            if (type <= 1) { Quit = true; return true; }
            RestoreOffset();
            return false;
        }

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Lang.Init(args);

            var passArgs = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                string v = i + 1 < args.Length ? args[i + 1] : null;
                if (a == "--lang" && v != null) { i++; continue; }
                passArgs.Add(args[i]);
                if (a == "--size" && v != null) { BufMB = int.Parse(v); passArgs.Add(v); i++; }
                else if (a == "--device" && v != null) { Device = int.Parse(v); passArgs.Add(v); i++; }
                else if (a == "--sample" && v != null) { SampleMs = int.Parse(v); passArgs.Add(v); i++; }
                else if (a == "--verify" && v != null) { VerifySec = int.Parse(v); passArgs.Add(v); i++; }
                else if (a == "--min" && v != null) { MinSamples = int.Parse(v); passArgs.Add(v); i++; }
                else if (a == "--duree" && v != null) { DurationSec = int.Parse(v); passArgs.Add(v); i++; }
                else if (a == "--nopause") NoPause = true;
                else if (a == "--auto") AutoMode = true;
                else if (a == "--manuel" || a == "--manual") ManualForced = true;
                else if (a == "--noelevate") NoElevate = true;
                else if (a == "-h" || a == "--help" || a == "/?")
                {
                    Console.WriteLine("VramOC [--auto | --manuel] [--lang fr|en] [--size MB(512)] [--device N(0)] [--sample ms(200)]");
                    Console.WriteLine("       [--verify s(30)] [--min " + T("échantillons", "samples") + "(30)] [--duree s(0)] [--nopause]");
                    return 0;
                }
            }
            RestorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vramoc_offset_a_restaurer.txt");
            LastVerify = T("pas encore faite", "not done yet");

            if (!AutoMode && !ManualForced && !Console.IsInputRedirected)
            {
                while (true)
                {
                    Con.SafeClear();
                    Con.Say(T("VramOC — recherche de la limite d'overclock VRAM", "VramOC — find your VRAM overclock limit"), ConsoleColor.Cyan);
                    Console.WriteLine();
                    Nv.Init(null, Device);
                    Status.Print(1);
                    Console.WriteLine();
                    Console.WriteLine(T("  [1] Mode MANUEL : tu montes la VRAM dans Afterburner, le programme mesure chaque palier.",
                                        "  [1] MANUAL mode: you raise the VRAM clock in Afterburner, the program measures each step."));
                    Console.WriteLine(T("  [2] Mode AUTO   : le programme teste tout seul les paliers et trouve l'OC idéal",
                                        "  [2] AUTO mode  : the program tests the steps by itself and finds the best OC"));
                    Console.WriteLine(T("                    (5 à 10 min, droits administrateur, sauvegarde possible dans Afterburner).",
                                        "                   (5-10 min, administrator rights, can save the result to Afterburner)."));
                    Console.WriteLine(T("  [L] Language: English", "  [L] Langue : français"));
                    Console.WriteLine();
                    Console.Write(T("Choix : ", "Choice: "));
                    char k = Con.Ask("12L");
                    if (k == 'L') { Lang.Toggle(); LastVerify = T("pas encore faite", "not done yet"); continue; }
                    if (k == '2') { AutoMode = true; passArgs.Add("--auto"); }
                    break;
                }
            }

            if (AutoMode && !Admin.IsAdmin() && !NoElevate)
            {
                if (Admin.RelaunchElevated(passArgs)) return 0;
                Con.Say(T("Le mode auto a besoin des droits administrateur (pour changer l'offset mémoire), et la demande a été refusée.",
                          "Auto mode needs administrator rights (to change the memory offset), and the request was refused."), ConsoleColor.Red);
                Con.Pause(NoPause);
                return 1;
            }

            SetConsoleCtrlHandler(CtrlHandler, true);
            int rc = 0;
            try { Run(); }
            catch (CudaException ex)
            {
                rc = 1;
                Console.ResetColor(); Con.SafeClear();
                Con.Say("!!! " + ex.Message, ConsoleColor.Red);
                if (CurClock > 0)
                    Con.Say(T("!!! Le driver GPU a probablement planté/redémarré à " + CurClock + " MHz mémoire : fréquence INSTABLE.",
                              "!!! The GPU driver probably crashed/restarted at " + CurClock + " MHz memory clock: UNSTABLE."), ConsoleColor.Red);
                if (Log != null) Log.WriteLine("# CUDA CRASH @ " + CurClock + " MHz : " + ex.Message);
                RestoreOffset();
                PrintSummary();
            }
            catch (DllNotFoundException)
            {
                rc = 1;
                Console.WriteLine(T("nvcuda.dll introuvable : il faut une carte NVIDIA avec son driver installé.",
                                    "nvcuda.dll not found: an NVIDIA GPU with its driver is required."));
            }
            catch (Exception ex)
            {
                rc = 1;
                Console.ResetColor();
                Console.WriteLine();
                Con.Say(T("Erreur : ", "Error: ") + ex.Message, ConsoleColor.Red);
            }
            finally
            {
                Cleanup();
            }
            if (OffsetTouched)
                Con.Say(T("ATTENTION : l'offset mémoire d'origine (" + OrigOffset + ") n'a pas pu être restauré. Redémarre le PC ou relance le mode auto.",
                          "WARNING: the original memory offset (" + OrigOffset + ") could not be restored. Reboot or run auto mode again."), ConsoleColor.Red);
            Con.Pause(NoPause);
            return rc;
        }

        // ================= initialisation =================
        static void Run()
        {
            InitCuda();
            CheckPendingRestore();
            if (AutoMode) PreflightAuto();

            Console.WriteLine(T("Préparation : remplissage de la VRAM avec un motif aléatoire...", "Preparing: filling VRAM with a random pattern..."));
            AllocResources();

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            LogPath = Path.Combine(dir, "vramoc_log_" + stamp + ".csv");
            ResultPath = Path.Combine(dir, T("vramoc_resultat_", "vramoc_result_") + stamp + ".txt");
            Log = new StreamWriter(LogPath, false, new UTF8Encoding(false)) { AutoFlush = true };
            Log.WriteLine("time,offset,mem_clock_mhz,gbps,efficiency_pct,gpu_clock_mhz,temp_c,power_w");

            Console.WriteLine(T("Chauffe et calibration...", "Warm-up and calibration..."));
            var sw = Stopwatch.StartNew();
            float ms = 0;
            while (sw.ElapsedMilliseconds < 1500) ms = RunCopies(4);
            double perCopy = Math.Max(0.05, ms / 4.0);
            Iters = Math.Max(2, (int)Math.Round(SampleMs / perCopy));
            if (Iters % 2 == 1) Iters++;

            Con.SafeClear();
            try { Console.CursorVisible = false; } catch { }
            CurClock = Nv.MemClock();
            VerifyTimer.Restart();

            if (AutoMode) RunAuto(); else RunManual();

            Con.SafeClear();
            PrintSummary();
            if (AutoMode) OfferSave();
        }

        static void InitCuda()
        {
            Cu.Check(Cu.cuInit(0), "cuInit");
            int count; Cu.Check(Cu.cuDeviceGetCount(out count), "cuDeviceGetCount");
            if (Device >= count) throw new Exception("GPU " + Device + T(" introuvable.", " not found."));
            Cu.Check(Cu.cuDeviceGet(out CudaDev, Device), "cuDeviceGet");
            var nb = new byte[256]; Cu.Check(Cu.cuDeviceGetName(nb, nb.Length, CudaDev), "cuDeviceGetName"); GpuName = Cu.Str(nb);
            var pb = new byte[64]; Cu.Check(Cu.cuDeviceGetPCIBusId(pb, pb.Length, CudaDev), "cuDeviceGetPCIBusId");
            PciBus = Afterburner.PciBusFromId(Cu.Str(pb));
            Cu.Check(Cu.cuDeviceGetAttribute(out BusBits, Cu.ATTR_MEM_BUS_WIDTH, CudaDev), "bus width");
            Nv.Init(Cu.Str(pb), Device);
        }

        static void AllocResources()
        {
            IntPtr ctx; Cu.Check(Cu.cuDevicePrimaryCtxRetain(out ctx, CudaDev), "cuDevicePrimaryCtxRetain");
            CtxRetained = true;
            Cu.Check(Cu.cuCtxSetCurrent(ctx), "cuCtxSetCurrent");
            if (Size == 0)
            {
                ulong free, total; Cu.Check(Cu.cuMemGetInfo_v2(out free, out total), "cuMemGetInfo");
                Size = (ulong)BufMB << 20;
                ulong reserve = 384UL << 20;
                if (2 * Size + reserve > free)
                {
                    if (free < reserve + (256UL << 20)) throw new Exception(T("Pas assez de VRAM libre.", "Not enough free VRAM."));
                    Size = ((free - reserve) / 2) & ~(Chunk - 1);
                    if (Size < (128UL << 20)) throw new Exception(T("Pas assez de VRAM libre.", "Not enough free VRAM."));
                }
                Size &= ~7UL;
            }
            Cu.Check(Cu.cuMemAlloc_v2(out BufA, Size), "alloc A");
            Cu.Check(Cu.cuMemAlloc_v2(out BufB, Size), "alloc B");
            Cu.Check(Cu.cuMemAllocHost_v2(out HostBuf, Chunk), "alloc host");
            Cu.Check(Cu.cuEventCreate(out EvStart, 1), "event");
            Cu.Check(Cu.cuEventCreate(out EvStop, 1), "event");
            FillPattern();
        }

        static void FreeResources()
        {
            try { Cu.cuCtxSynchronize(); } catch { }
            if (EvStart != IntPtr.Zero) { Cu.cuEventDestroy_v2(EvStart); EvStart = IntPtr.Zero; }
            if (EvStop != IntPtr.Zero) { Cu.cuEventDestroy_v2(EvStop); EvStop = IntPtr.Zero; }
            if (HostBuf != IntPtr.Zero) { Cu.cuMemFreeHost(HostBuf); HostBuf = IntPtr.Zero; }
            if (BufA != 0) { Cu.cuMemFree_v2(BufA); BufA = 0; }
            if (BufB != 0) { Cu.cuMemFree_v2(BufB); BufB = 0; }
            if (CtxRetained) { Cu.cuDevicePrimaryCtxRelease_v2(CudaDev); CtxRetained = false; }
        }

        static bool RecoverCuda()
        {
            Event(T("Récupération du driver en cours...", "Recovering the driver..."));
            Render();
            try { FreeResources(); } catch { }
            try { Cu.cuDevicePrimaryCtxReset_v2(CudaDev); } catch { }
            Thread.Sleep(4000);
            try
            {
                AllocResources();
                VerifyTimer.Restart();
                Event(T("Driver récupéré, le test continue.", "Driver recovered, test continues."));
                return true;
            }
            catch (Exception ex)
            {
                Event(T("Le driver ne s'est pas remis : ", "The driver did not recover: ") + ex.Message);
                return false;
            }
        }

        static void Cleanup()
        {
            try { if (Log != null) { Log.Dispose(); Log = null; } } catch { }
            try { FreeResources(); } catch { }
            RestoreOffset();
            Nv.Shutdown();
            try { Console.CursorVisible = true; Console.ResetColor(); } catch { }
        }

        // ================= offset mémoire =================
        static void CheckPendingRestore()
        {
            if (!File.Exists(RestorePath)) return;
            int v;
            string txt = "";
            try { txt = File.ReadAllText(RestorePath).Trim(); } catch { }
            if (!int.TryParse(txt, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) { TryDelete(RestorePath); return; }
            if (Nv.SetMemOffset(v) == 0)
            {
                TryDelete(RestorePath);
                Event(T("Un test précédent s'était mal terminé : offset mémoire d'origine (" + v + ") restauré.",
                        "A previous test ended badly: original memory offset (" + v + ") restored."));
            }
            else
            {
                RestoreWarning = T("Un test auto précédent n'a pas restauré l'offset mémoire (origine : " + v + "). Relance en mode auto (admin) ou redémarre le PC.",
                                   "A previous auto test did not restore the memory offset (original: " + v + "). Run auto mode (admin) again or reboot.");
            }
        }

        static void PreflightAuto()
        {
            if (!Nv.Available) throw new Exception(T("NVML indisponible : le mode auto est impossible. Utilise le mode manuel.",
                                                     "NVML unavailable: auto mode is impossible. Use manual mode."));
            int off, min, max;
            int rc = Nv.GetMemOffset(out off, out min, out max);
            if (rc != 0) throw new Exception(T("Ce GPU/driver ne permet pas de lire l'offset mémoire (", "This GPU/driver cannot read the memory offset (") +
                                             Nv.Err(rc) + T("). Utilise le mode manuel.", "). Use manual mode."));
            OrigOffset = off; OffMin = min; OffMax = max;
            rc = Nv.SetMemOffset(off);
            if (rc != 0) throw new Exception(T("Le driver refuse de modifier l'offset mémoire (", "The driver refuses to change the memory offset (") +
                                             Nv.Err(rc) + T("). Lance VramOC en administrateur.", "). Run VramOC as administrator."));
            CurOffset = off;
        }

        static void ApplyOffset(int off)
        {
            lock (OffsetLock)
            {
                if (!OffsetTouched)
                {
                    File.WriteAllText(RestorePath, OrigOffset.ToString(CultureInfo.InvariantCulture));
                    OffsetTouched = true;
                }
                int rc = Nv.SetMemOffset(off);
                if (rc != 0) throw new Exception(T("Impossible d'appliquer l'offset ", "Cannot apply offset ") + off + " : " + Nv.Err(rc));
                CurOffset = off;
                Settle = SettleSamples;
            }
            Thread.Sleep(300);
        }

        static void RestoreOffset()
        {
            lock (OffsetLock)
            {
                if (!OffsetTouched) return;
                if (Nv.SetMemOffset(OrigOffset) == 0)
                {
                    OffsetTouched = false;
                    CurOffset = OrigOffset;
                    TryDelete(RestorePath);
                    if (Log != null) Log.WriteLine("# original offset restored: " + OrigOffset);
                }
            }
        }

        static void TryDelete(string p) { try { File.Delete(p); } catch { } }

        static void Event(string s)
        {
            string t = AutoTimer.IsRunning ? FormatTime(AutoTimer.Elapsed) : DateTime.Now.ToString("HH:mm:ss");
            Events.Add("[" + t + "] " + s);
            if (Log != null) Log.WriteLine("# " + s);
        }

        static string FormatTime(TimeSpan t) { return ((int)t.TotalMinutes).ToString("00") + ":" + t.Seconds.ToString("00"); }
        static string Sign(int v) { return (v >= 0 ? "+" : "") + v; }

        // ================= mode manuel =================
        static void RunManual()
        {
            var runTimer = Stopwatch.StartNew();
            while (!Quit)
            {
                HandleKeys();
                if (DurationSec > 0 && runTimer.Elapsed.TotalSeconds >= DurationSec) Quit = true;
                if (Quit) break;
                SampleOnce();
                if (VerifyTimer.Elapsed.TotalSeconds >= VerifySec) Verify();
                Render();
            }
        }

        // ================= mode auto =================
        static int LevelAt(uint clock)
        {
            foreach (var r in Analyze()) if (Same(r.B.Clock, clock)) return r.Level < 0 ? 1 : r.Level;
            return 3;
        }

        static bool MeasureStep(int seconds)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                while (!Quit && sw.Elapsed.TotalSeconds < seconds)
                {
                    HandleKeys();
                    SampleOnce();
                    if (VerifyTimer.Elapsed.TotalSeconds >= VerifySec) Verify();
                    Render();
                }
                if (!Quit) { Verify(); Render(); }
                OffsetClock[CurOffset] = CurClock;
                return true;
            }
            catch (CudaException ex)
            {
                int bad = CurOffset;
                CrashedOffsets.Add(bad);
                Event(T("PLANTAGE DU DRIVER à l'offset ", "DRIVER CRASH at offset ") + Sign(bad) + " : " + ex.Message);
                try { lock (OffsetLock) { Nv.SetMemOffset(0); CurOffset = 0; } } catch { }
                if (!RecoverCuda()) throw new Exception(T("Le driver ne s'est pas remis du plantage à l'offset ", "The driver did not recover from the crash at offset ") + Sign(bad) + ".");
                return false;
            }
        }

        static string StepInfo(uint clock)
        {
            Bucket b = null;
            foreach (var kv in Buckets) if (Same(kv.Key, clock)) b = kv.Value;
            if (b == null) return clock + " MHz";
            var row = Analyze().FirstOrDefault(r => r.B == b);
            return string.Format(CultureInfo.InvariantCulture, "{0} MHz, {1:F2} GB/s, {2} {3:F1}% -> {4}",
                clock, b.Median(), T("effic.", "eff."), row != null ? row.Eff : 0, row != null ? row.Verdict : "?");
        }

        static void RunAuto()
        {
            AutoTimer.Restart();
            Event(T("Offset mémoire d'origine : ", "Original memory offset: ") + Sign(OrigOffset) +
                  T(" (plage autorisée ", " (allowed range ") + OffMin + T(" à ", " to ") + Sign(OffMax) + ").");
            if (Afterburner.IsRunning)
                Event(T("Afterburner est ouvert : ne touche pas à ses réglages pendant le test.", "Afterburner is running: don't touch its settings during the test."));

            int lastGood = 0, firstBad = int.MaxValue;
            try
            {
                Phase = T("1/5 Référence (offset 0)", "1/5 Baseline (offset 0)");
                ApplyOffset(0);
                if (!MeasureStep(AutoBaselineSec) || Quit) { Interrupted = Quit; return; }
                BaseClock = CurClock;
                Event(T("Référence : ", "Baseline: ") + StepInfo(CurClock));

                Phase = "2/5 Calibration";
                int probe = Math.Min(OffMax, 100);
                if (probe <= 0) { Event(T("Le driver n'autorise aucun offset positif.", "The driver allows no positive offset.")); return; }
                ApplyOffset(probe);
                if (!MeasureStep(AutoCoarseSec)) firstBad = probe;
                if (Quit) { Interrupted = true; return; }
                if (firstBad == int.MaxValue)
                {
                    Ratio = ((double)CurClock - BaseClock) / probe;
                    if (Ratio < 0.05)
                    {
                        Event(T("L'offset ne change pas la fréquence mémoire : l'OC VRAM est bloqué sur ce PC.",
                                "The offset does not change the memory clock: VRAM OC is locked on this PC."));
                        return;
                    }
                    Event(T("Calibration : offset ", "Calibration: offset ") + Sign(probe) + " = " + Sign((int)CurClock - (int)BaseClock) + " MHz. " + StepInfo(CurClock));
                    if (LevelAt(CurClock) == 0) lastGood = probe; else firstBad = probe;
                }
                else Ratio = 0.5;

                int coarse = Math.Max(1, (int)Math.Round(CoarseClk / Ratio));
                int fine = Math.Max(1, (int)Math.Round(FineClk / Ratio));
                ResultFine = fine;

                Phase = T("3/5 Montée par paliers (", "3/5 Stepping up (") + Sign(coarse) + ")";
                int o = probe, reducedRun = 0, firstReduced = int.MaxValue;
                while (firstBad == int.MaxValue && !Quit)
                {
                    o += coarse;
                    if (o > OffMax || o * Ratio > MaxClkGain) { Event(T("Plafond de sécurité atteint sans trouver de limite.", "Safety ceiling reached without finding a limit.")); break; }
                    ApplyOffset(o);
                    if (!MeasureStep(AutoCoarseSec)) { firstBad = Math.Min(o, firstReduced); break; }
                    if (Quit) break;
                    int lvl = LevelAt(CurClock);
                    Event("Offset " + Sign(o) + " : " + StepInfo(CurClock));
                    if (lvl == 0) { lastGood = o; reducedRun = 0; firstReduced = int.MaxValue; }
                    else if (lvl == 1)
                    {
                        reducedRun++;
                        if (firstReduced == int.MaxValue) firstReduced = o;
                        if (reducedRun >= 2) firstBad = firstReduced;
                    }
                    else firstBad = Math.Min(o, firstReduced);
                }
                if (Quit) { Interrupted = true; return; }

                if (firstBad != int.MaxValue)
                {
                    Phase = T("4/5 Affinage (", "4/5 Fine tuning (") + Sign(fine) + ")";
                    for (int f = lastGood + fine; f < firstBad && !Quit; f += fine)
                    {
                        ApplyOffset(f);
                        if (!MeasureStep(AutoFineSec)) { firstBad = f; break; }
                        if (Quit) break;
                        int lvl = LevelAt(CurClock);
                        Event(T("Affinage ", "Fine ") + Sign(f) + " : " + StepInfo(CurClock));
                        if (lvl == 0) lastGood = f; else { firstBad = f; break; }
                    }
                }
                if (Quit) { Interrupted = true; return; }

                Phase = "5/5 Confirmation";
                for (int attempt = 0; attempt < 3 && lastGood > 0 && !Quit; attempt++)
                {
                    ApplyOffset(lastGood);
                    bool ok = MeasureStep(AutoConfirmSec);
                    if (Quit) break;
                    if (ok && LevelAt(CurClock) == 0)
                    {
                        Event(T("Confirmé à ", "Confirmed at ") + Sign(lastGood) + " : " + StepInfo(CurClock));
                        break;
                    }
                    Event(T("La confirmation à ", "Confirmation at ") + Sign(lastGood) + T(" a échoué, on redescend d'un cran.", " failed, stepping down."));
                    lastGood = Math.Max(0, lastGood - fine);
                }
                if (Quit) Interrupted = true;
            }
            finally
            {
                ResultOffset = lastGood;
                uint c;
                ResultClock = OffsetClock.TryGetValue(lastGood, out c) ? c : BaseClock;
                Phase = Interrupted ? T("Interrompu", "Interrupted") : T("Terminé", "Done");
                RestoreOffset();
                if (!OffsetTouched) Event(T("Offset d'origine (", "Original offset (") + Sign(OrigOffset) + T(") restauré.", ") restored."));
                Render();
            }
        }

        // ================= sauvegarde Afterburner =================
        static void OfferSave()
        {
            if (NoPause || Interrupted || ResultOffset <= 0) return;
            int daily = Math.Max(0, ResultOffset - ResultFine);

            if (Afterburner.Dir == null)
            {
                Console.WriteLine();
                Con.Say(T("[A] Appliquer l'offset " + Sign(daily) + " maintenant (jusqu'au redémarrage)   —   autre touche : rien",
                          "[A] Apply offset " + Sign(daily) + " now (until reboot)   —   any other key: nothing"), ConsoleColor.Yellow);
                if (Con.Ask("A\r") == 'A')
                {
                    int rc = Nv.SetMemOffset(daily);
                    Console.WriteLine(rc == 0 ? T("Appliqué.", "Applied.") : T("Échec : ", "Failed: ") + Nv.Err(rc));
                }
                return;
            }

            var cands = new List<AbCandidate>
            {
                MemCandidate(daily, T("Avec marge pour jouer : offset driver ", "With a margin for gaming: driver offset ") + Sign(daily) + T("  (recommandé)", "  (recommended)")),
                MemCandidate(ResultOffset, T("Limite trouvée : offset driver ", "Limit found: driver offset ") + Sign(ResultOffset))
            };
            Afterburner.SaveFlow(cands, PciBus, AppDomain.CurrentDomain.BaseDirectory);
        }

        // L'unité du curseur mémoire d'Afterburner n'est pas forcément celle du driver : on écrit d'abord la valeur
        // la plus prudente (moitié), on relit l'offset réellement appliqué, puis on corrige si besoin.
        static AbCandidate MemCandidate(int target, string label)
        {
            int written = Math.Max(1, target / 2);
            var c = new AbCandidate { Label = label };
            c.Keys["MemClkBoost"] = (written * 1000).ToString(CultureInfo.InvariantCulture);
            c.Verify = s =>
            {
                int r, mn, mx;
                if (Nv.GetMemOffset(out r, out mn, out mx) != 0)
                    return T("Impossible de relire l'offset mémoire : vérifie dans Afterburner.", "Cannot read back the memory offset: check in Afterburner.");
                if (Math.Abs(r - target) <= 2)
                    return T("OK : le driver a bien l'offset mémoire " + Sign(target) + " (Afterburner affiche +" + written + ").",
                             "OK: the driver has memory offset " + Sign(target) + " (Afterburner shows +" + written + ").");
                if (r == 0)
                    return T("Afterburner n'a pas appliqué l'offset (lu : 0). Ouvre Afterburner et clique sur le profil " + s.Slot + ".",
                             "Afterburner did not apply the offset (read: 0). Open Afterburner and click profile " + s.Slot + ".");
                double k = (double)r / written;
                int fixedVal = (int)Math.Round(target / k);
                if (fixedVal <= 0 || fixedVal > 6000)
                    return T("Offset relu inattendu (" + r + ") : vérifie dans Afterburner.", "Unexpected offset read back (" + r + "): check in Afterburner.");
                Console.WriteLine(T("Unité Afterburner différente détectée, correction : Memory Clock = +", "Different Afterburner unit detected, fixing: Memory Clock = +") + fixedVal);
                s.Reapply(new Dictionary<string, string> { { "MemClkBoost", (fixedVal * 1000).ToString(CultureInfo.InvariantCulture) } });
                int r2;
                Nv.GetMemOffset(out r2, out mn, out mx);
                return Math.Abs(r2 - target) <= 2
                    ? T("OK après correction : offset driver " + Sign(r2) + " (Afterburner affiche +" + fixedVal + ").",
                        "OK after fix: driver offset " + Sign(r2) + " (Afterburner shows +" + fixedVal + ").")
                    : T("Après correction, offset relu : " + r2 + ". Vérifie dans Afterburner.", "After fix, offset read back: " + r2 + ". Check in Afterburner.");
            };
            return c;
        }

        // ================= mesure =================
        static bool Same(uint a, uint b) { return (a > b ? a - b : b - a) <= ClockTol; }

        static Bucket GetBucket(uint clock)
        {
            foreach (var kv in Buckets) if (Same(kv.Key, clock)) return kv.Value;
            var b = new Bucket { Clock = clock };
            if (AutoMode) b.Offset = CurOffset;
            Buckets[clock] = b;
            return b;
        }

        static double Peak(uint clockMHz) { return clockMHz * (double)BusBits / 4000.0; }

        static void SampleOnce()
        {
            uint c0 = Nv.MemClock();
            float t = RunCopies(Iters);
            uint c1 = Nv.MemClock();
            double gbps = 2.0 * Size * Iters / (t / 1000.0) / 1e9;
            LastGbps = gbps;

            if (!Same(c0, c1) || !Same(c1, CurClock))
            {
                CurClock = c1;
                Settle = SettleSamples;
                if (!AutoMode) Message = T("Changement de fréquence détecté -> ", "Clock change detected -> ") + c1 + T(" MHz, stabilisation...", " MHz, settling...");
            }
            else if (Settle > 0)
            {
                Settle--;
                if (Settle == 0 && !AutoMode) Message = "";
            }
            else
            {
                var b = GetBucket(CurClock);
                b.Samples.Add(gbps);
                if (!AutoMode && b.Samples.Count == MinSamples)
                    Message = T("Palier " + b.Clock + " MHz mesuré. Tu peux monter d'un cran dans Afterburner.",
                                "Step " + b.Clock + " MHz measured. You can go one notch higher in Afterburner.");
                double peak = Peak(CurClock);
                if (Log != null)
                    Log.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:HH:mm:ss.fff},{1},{2},{3:F3},{4:F3},{5},{6},{7:F1}",
                        DateTime.Now, CurOffset == int.MinValue ? "" : CurOffset.ToString(CultureInfo.InvariantCulture),
                        CurClock, gbps, peak > 0 ? gbps / peak * 100 : 0, Nv.GpuClock(), Nv.Temp(), Nv.PowerW()));
            }
        }

        static float RunCopies(int n)
        {
            Cu.Check(Cu.cuEventRecord(EvStart, IntPtr.Zero), "eventRecord");
            for (int i = 0; i < n; i++)
            {
                if ((i & 1) == 0) Cu.Check(Cu.cuMemcpyDtoDAsync_v2(BufB, BufA, Size, IntPtr.Zero), "copy A->B");
                else Cu.Check(Cu.cuMemcpyDtoDAsync_v2(BufA, BufB, Size, IntPtr.Zero), "copy B->A");
            }
            Cu.Check(Cu.cuEventRecord(EvStop, IntPtr.Zero), "eventRecord");
            Cu.Check(Cu.cuEventSynchronize(EvStop), "eventSynchronize");
            float ms; Cu.Check(Cu.cuEventElapsedTime(out ms, EvStart, EvStop), "elapsedTime");
            return ms;
        }

        static ulong Pattern(ulong i)
        {
            ulong x = i ^ Seed;
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }

        static void FillPattern()
        {
            var rnd = new Random();
            var sb = new byte[8]; rnd.NextBytes(sb);
            Seed = BitConverter.ToUInt64(sb, 0);
            Cu.Check(Cu.cuCtxSynchronize(), "sync");
            for (ulong off = 0; off < Size; off += Chunk)
            {
                ulong len = Math.Min(Chunk, Size - off);
                GenChunk(HostBuf, off / 8, (long)(len / 8));
                Cu.Check(Cu.cuMemcpyHtoD_v2(BufA + off, HostBuf, len), "upload");
            }
            Cu.Check(Cu.cuMemcpyDtoDAsync_v2(BufB, BufA, Size, IntPtr.Zero), "init copy");
            Cu.Check(Cu.cuCtxSynchronize(), "sync");
        }

        static void GenChunk(IntPtr host, ulong baseIdx, long count)
        {
            int parts = Environment.ProcessorCount;
            long per = (count + parts - 1) / parts;
            Parallel.For(0, parts, p =>
            {
                long s = p * per, e = Math.Min(count, s + per);
                unsafe { ulong* ptr = (ulong*)host; for (long i = s; i < e; i++) ptr[i] = Pattern(baseIdx + (ulong)i); }
            });
        }

        static long CompareChunk(IntPtr host, ulong baseIdx, long count)
        {
            long errs = 0;
            int parts = Environment.ProcessorCount;
            long per = (count + parts - 1) / parts;
            Parallel.For(0, parts, p =>
            {
                long s = p * per, e = Math.Min(count, s + per), local = 0;
                unsafe { ulong* ptr = (ulong*)host; for (long i = s; i < e; i++) if (ptr[i] != Pattern(baseIdx + (ulong)i)) local++; }
                if (local > 0) Interlocked.Add(ref errs, local);
            });
            return errs;
        }

        static void Verify()
        {
            Cu.Check(Cu.cuCtxSynchronize(), "sync");
            long errs = 0;
            foreach (ulong buf in new[] { BufA, BufB })
            {
                for (ulong off = 0; off < Size; off += Chunk)
                {
                    ulong len = Math.Min(Chunk, Size - off);
                    Cu.Check(Cu.cuMemcpyDtoH_v2(HostBuf, buf + off, len), "download");
                    errs += CompareChunk(HostBuf, off / 8, (long)(len / 8));
                }
            }
            TotalVerifies++;
            TotalErrors += errs;
            var b = GetBucket(CurClock);
            b.Verifies++;
            b.Errors += errs;
            LastVerify = DateTime.Now.ToString("HH:mm:ss") + (errs == 0 ? " -> OK" : " -> " + errs + T(" MOTS CORROMPUS !", " CORRUPTED WORDS!"));
            if (errs > 0)
            {
                if (Log != null) Log.WriteLine("# DATA ERRORS @ " + CurClock + " MHz : " + errs + " corrupted 64-bit words");
                if (AutoMode) Event(T("Données corrompues à ", "Corrupted data at ") + CurClock + " MHz (" + errs + T(" mots).", " words)."));
                FillPattern();
            }
            VerifyTimer.Restart();
        }

        // ================= analyse =================
        static List<Row> Analyze()
        {
            var rows = new List<Row>();
            double bestEff = 0, bestMed = 0;
            Row prev = null;
            foreach (var b in Buckets.Values)
            {
                var r = new Row { B = b };
                r.Med = b.Median();
                r.StdPct = b.StdPct();
                r.Peak = Peak(b.Clock);
                r.Eff = r.Peak > 0 ? r.Med / r.Peak * 100 : 0;
                r.Enough = b.Samples.Count >= MinSamples;
                if (prev != null && prev.Med > 0) r.Gain = (r.Med / prev.Med - 1) * 100;
                r.Drop = bestEff > 0 ? (bestEff - r.Eff) / bestEff * 100 : 0;

                if (b.Errors > 0) { r.Verdict = T("DONNÉES CORROMPUES -> instable", "CORRUPTED DATA -> unstable"); r.Color = ConsoleColor.Red; r.Level = 3; }
                else if (!r.Enough) { r.Verdict = T("mesure en cours ", "measuring ") + b.Samples.Count + "/" + MinSamples; r.Color = ConsoleColor.DarkGray; r.Level = -1; }
                else if (bestMed > 0 && r.Med < bestMed * 0.997) { r.Verdict = T("RÉGRESSION -> trop haut", "REGRESSION -> too high"); r.Color = ConsoleColor.Red; r.Level = 3; }
                else if (r.Drop > 2.0) { r.Verdict = T("gain très réduit -> EDC actif", "much smaller gain -> EDC active"); r.Color = ConsoleColor.Magenta; r.Level = 2; }
                else if (r.Drop > 0.7) { r.Verdict = T("gain réduit -> EDC probable", "smaller gain -> EDC likely"); r.Color = ConsoleColor.Yellow; r.Level = 1; }
                else { r.Verdict = T("OK, gain linéaire", "OK, linear gain"); r.Color = ConsoleColor.Green; r.Level = 0; }

                if (r.Enough)
                {
                    bestEff = Math.Max(bestEff, r.Eff);
                    bestMed = Math.Max(bestMed, r.Med);
                    prev = r;
                }
                rows.Add(r);
            }
            return rows;
        }

        static void Recommend(List<Row> rows, out Row best, out Row safe)
        {
            var done = rows.Where(r => r.Enough).ToList();
            best = done.OrderByDescending(r => r.Med).FirstOrDefault();
            safe = null;
            if (best == null) return;
            uint bestClock = best.B.Clock;
            safe = done.Where(r => r.Level == 0 && r.B.Clock <= bestClock).OrderByDescending(r => r.B.Clock).FirstOrDefault();
        }

        const string RowFmt = "{0}{1,7}  {2,8}  {3,7}  {4,5}  {5,12:F2}  {6,6:F2}  {7,9:F1}  {8,6:F1}%  {9,10}   {10}";

        static List<string> TableLines(List<Row> rows, out List<ConsoleColor> colors)
        {
            var lines = new List<string>();
            colors = new List<ConsoleColor>();
            uint baseClock = rows.Count > 0 ? rows[0].B.Clock : 0;
            lines.Add(string.Format("{0,8}  {1,8}  {2,7}  {3,5}  {4,12}  {5,6}  {6,9}  {7,7}  {8,10}   {9}",
                "Offset", T("Mém. MHz", "Mem MHz"), T("Δ base", "Δ base"), T("Éch.", "Smp."), T("Médiane GB/s", "Median GB/s"),
                "±σ %", T("Pic théo.", "Theo. pk"), T("Effic.", "Eff."), T("Gain/préc.", "Gain/prev"), "Verdict"));
            colors.Add(ConsoleColor.White);
            foreach (var r in rows)
            {
                string mark = Same(r.B.Clock, CurClock) ? ">" : " ";
                string offs = r.B.Offset == int.MinValue ? "—" : Sign(r.B.Offset);
                string gain = double.IsNaN(r.Gain) ? "—" : string.Format(CultureInfo.InvariantCulture, "{0:+0.00;-0.00}%", r.Gain);
                lines.Add(string.Format(CultureInfo.InvariantCulture, RowFmt,
                    mark, offs, r.B.Clock, "+" + (r.B.Clock - baseClock), r.B.Samples.Count, r.Med, r.StdPct,
                    r.Peak, r.Eff, gain, r.Verdict));
                colors.Add(r.Color);
            }
            return lines;
        }

        // ================= affichage =================
        static void Render()
        {
            var rows = Analyze();
            Bucket cur = null;
            foreach (var kv in Buckets) if (Same(kv.Key, CurClock)) cur = kv.Value;
            double avg = 0;
            if (cur != null && cur.Samples.Count > 0) avg = cur.Samples.Skip(Math.Max(0, cur.Samples.Count - 10)).Average();

            Con.L("VramOC — " + GpuName + "  |  bus " + BusBits + " bits  |  buffers 2 x " + (Size >> 20) + T(" Mo", " MB") +
                  (AutoMode ? T("  |  MODE AUTO", "  |  AUTO MODE") : T("  |  mode manuel", "  |  manual mode")), ConsoleColor.Cyan);
            Con.L(new string('─', 110), ConsoleColor.DarkCyan);
            if (AutoMode)
            {
                Con.L(string.Format(T("Étape : {0}    offset actuel : {1}    écoulé : {2}", "Step: {0}    current offset: {1}    elapsed: {2}"),
                    Phase, CurOffset == int.MinValue ? "?" : Sign(CurOffset), FormatTime(AutoTimer.Elapsed)), ConsoleColor.Yellow);
                Con.L(T("Ne lance rien de lourd sur le GPU et ne touche pas à Afterburner. [Q] = arrêter et restaurer l'offset d'origine.",
                        "Don't run anything heavy on the GPU and don't touch Afterburner. [Q] = stop and restore the original offset."));
            }
            else
            {
                Con.L(T("Monte la fréquence mémoire dans Afterburner par petits pas (+50 à +100 MHz). Attends que le palier",
                        "Raise the memory clock in Afterburner in small steps (+50 to +100 MHz). Wait until the step turns"));
                Con.L(T("passe en couleur (" + MinSamples + " échantillons), puis monte encore. Quand l'efficacité chute -> limite EDC.",
                        "coloured (" + MinSamples + " samples), then go higher. When efficiency drops -> EDC limit."));
            }
            if (RestoreWarning.Length > 0) Con.L(RestoreWarning, ConsoleColor.Red);
            if (!Nv.Available) Con.L(T("ATTENTION : NVML indisponible, la fréquence mémoire n'est pas lue.", "WARNING: NVML unavailable, the memory clock is not read."), ConsoleColor.Red);
            Con.L("");
            Con.L(string.Format(CultureInfo.InvariantCulture,
                T("Fréquence mémoire : {0} MHz   GPU : {1} MHz   {2}°C   {3:F1} W   P{4}", "Memory clock: {0} MHz   GPU: {1} MHz   {2}°C   {3:F1} W   P{4}"),
                CurClock, Nv.GpuClock(), Nv.Temp(), Nv.PowerW(), Nv.PState()), ConsoleColor.White);
            Con.L(string.Format(CultureInfo.InvariantCulture,
                T("Débit instantané : {0:F2} GB/s     moyenne 10 derniers : {1:F2} GB/s     ({2} copies/échantillon)",
                  "Instant bandwidth: {0:F2} GB/s     last-10 average: {1:F2} GB/s     ({2} copies/sample)"),
                LastGbps, avg, Iters), ConsoleColor.White);
            int next = Math.Max(0, VerifySec - (int)VerifyTimer.Elapsed.TotalSeconds);
            Con.L(string.Format(T("Intégrité données : {0} vérifs, {1} erreurs   (dernière : {2}, prochaine dans {3} s)",
                                  "Data integrity: {0} checks, {1} errors   (last: {2}, next in {3} s)"),
                TotalVerifies, TotalErrors, LastVerify, next), TotalErrors > 0 ? ConsoleColor.Red : ConsoleColor.Gray);
            if (!AutoMode) Con.L(Message, ConsoleColor.Yellow);
            Con.L("");

            List<ConsoleColor> colors;
            var tl = TableLines(rows, out colors);
            for (int i = 0; i < tl.Count; i++) Con.L(tl[i], colors[i]);
            Con.L("");

            if (AutoMode)
            {
                Con.L(T("Journal :", "Log:"), ConsoleColor.White);
                foreach (var e in Events.Skip(Math.Max(0, Events.Count - 8)))
                    Con.L("  " + e, e.Contains("PLANTAGE") || e.Contains("CRASH") || e.Contains("orrompu") || e.Contains("orrupted") ? ConsoleColor.Red : ConsoleColor.Gray);
                Con.L("");
                Con.L(T("[V] vérifier les données maintenant   [Q] arrêter (l'offset d'origine est restauré)",
                        "[V] check data now   [Q] stop (the original offset is restored)"), ConsoleColor.DarkGray);
            }
            else
            {
                Row best, safe;
                Recommend(rows, out best, out safe);
                if (best != null)
                {
                    Con.L(string.Format(CultureInfo.InvariantCulture, T("Débit max mesuré        : {0} MHz  ({1:F2} GB/s)", "Highest bandwidth       : {0} MHz  ({1:F2} GB/s)"), best.B.Clock, best.Med), ConsoleColor.Cyan);
                    if (safe != null)
                        Con.L(string.Format(CultureInfo.InvariantCulture, T("Dernier palier linéaire : {0} MHz  ({1:F2} GB/s)  <- recommandé", "Last linear step        : {0} MHz  ({1:F2} GB/s)  <- recommended"), safe.B.Clock, safe.Med), ConsoleColor.Green);
                }
                Con.L("");
                Con.L(T("[V] vérifier les données maintenant   [X] effacer le palier actuel   [R] tout remettre à zéro   [Q] quitter",
                        "[V] check data now   [X] clear current step   [R] reset everything   [Q] quit"), ConsoleColor.DarkGray);
            }
            Con.Flush();
        }

        static void HandleKeys()
        {
            try
            {
                while (Console.KeyAvailable)
                {
                    var k = Console.ReadKey(true).Key;
                    if (k == ConsoleKey.Q || k == ConsoleKey.Escape) Quit = true;
                    else if (k == ConsoleKey.V) { Message = T("Vérification des données...", "Checking data..."); Render(); Verify(); Message = ""; }
                    else if (AutoMode) { }
                    else if (k == ConsoleKey.R) { Buckets.Clear(); Settle = SettleSamples; Message = T("Stats remises à zéro.", "Stats reset."); }
                    else if (k == ConsoleKey.X)
                    {
                        uint key = 0; bool found = false;
                        foreach (var kv in Buckets) if (Same(kv.Key, CurClock)) { key = kv.Key; found = true; }
                        if (found) Buckets.Remove(key);
                        Settle = SettleSamples;
                        Message = T("Palier " + CurClock + " MHz effacé, nouvelle mesure.", "Step " + CurClock + " MHz cleared, measuring again.");
                    }
                }
            }
            catch (InvalidOperationException) { }
        }

        static void PrintSummary()
        {
            try { Console.CursorVisible = true; } catch { }
            var rows = Analyze();
            var sb = new StringBuilder();
            sb.AppendLine(T("VramOC — résultats", "VramOC — results") + (AutoMode ? T(" (mode auto)", " (auto mode)") : "") + " — " + GpuName + " — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine(T("Débit = copie VRAM->VRAM (lecture + écriture), médiane par palier.", "Bandwidth = VRAM->VRAM copy (read + write), median per step."));
            sb.AppendLine();
            List<ConsoleColor> colors;
            foreach (var l in TableLines(rows, out colors)) sb.AppendLine(l);
            sb.AppendLine();

            if (AutoMode)
            {
                if (CrashedOffsets.Count > 0) sb.AppendLine(T("Plantages du driver aux offsets : ", "Driver crashes at offsets: ") + string.Join(", ", CrashedOffsets.Select(Sign)));
                if (TotalErrors > 0) sb.AppendLine(T("Données corrompues détectées : ", "Corrupted data detected: ") + TotalErrors + T(" mots (voir le tableau).", " words (see table)."));
                if (Interrupted) sb.AppendLine(T("Test INTERROMPU avant la fin : le résultat ci-dessous est provisoire.", "Test INTERRUPTED: the result below is provisional."));
                if (ResultOffset > 0)
                {
                    Bucket rb = null, bb = null;
                    foreach (var kv in Buckets) if (Same(kv.Key, ResultClock)) rb = kv.Value;
                    foreach (var kv in Buckets) if (Same(kv.Key, BaseClock)) bb = kv.Value;
                    double gain = rb != null && bb != null && bb.Median() > 0 ? (rb.Median() / bb.Median() - 1) * 100 : 0;
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        T(">>> OC VRAM idéal : offset driver {0}  ->  {1} MHz  ({2:F2} GB/s, {3:+0.0;-0.0}% vs stock)",
                          ">>> Best VRAM OC: driver offset {0}  ->  {1} MHz  ({2:F2} GB/s, {3:+0.0;-0.0}% vs stock)"),
                        Sign(ResultOffset), ResultClock, rb != null ? rb.Median() : 0, gain));
                    int daily = Math.Max(0, ResultOffset - ResultFine);
                    sb.AppendLine(T(">>> Pour jouer, avec une marge (VRAM plus chaude en jeu) : offset driver ", ">>> For gaming, with a margin (VRAM runs hotter in games): driver offset ") + Sign(daily));
                }
                else if (!Interrupted)
                    sb.AppendLine(T(">>> Aucun gain stable trouvé au-dessus du stock : garde l'offset mémoire à 0.", ">>> No stable gain above stock: keep the memory offset at 0."));
                sb.AppendLine(OffsetTouched
                    ? T("!!! L'offset d'origine (" + Sign(OrigOffset) + ") n'a PAS pu être restauré : redémarre le PC.", "!!! The original offset (" + Sign(OrigOffset) + ") could NOT be restored: reboot.")
                    : T("L'offset mémoire d'origine (" + Sign(OrigOffset) + ") a été restauré.", "The original memory offset (" + Sign(OrigOffset) + ") was restored."));
                sb.AppendLine();
                sb.AppendLine(T("Journal du test :", "Test log:"));
                foreach (var e in Events) sb.AppendLine("  " + e);
            }
            else
            {
                Row best, safe;
                Recommend(rows, out best, out safe);
                if (best != null) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, T("Débit max mesuré        : {0} MHz ({1:F2} GB/s)", "Highest bandwidth       : {0} MHz ({1:F2} GB/s)"), best.B.Clock, best.Med));
                if (safe != null) sb.AppendLine(string.Format(CultureInfo.InvariantCulture, T("Dernier palier linéaire : {0} MHz ({1:F2} GB/s)  <- recommandé", "Last linear step        : {0} MHz ({1:F2} GB/s)  <- recommended"), safe.B.Clock, safe.Med));
                sb.AppendLine();
                sb.AppendLine(T("Conseil : en jeu la VRAM chauffe plus que pendant ce test ; garde 1 palier de marge sous la recommandation.",
                                "Tip: VRAM runs hotter in games than in this test; keep one step of margin below the recommendation."));
            }
            sb.AppendLine(T("Intégrité : ", "Integrity: ") + TotalVerifies + T(" vérifications, ", " checks, ") + TotalErrors + T(" mots corrompus.", " corrupted words."));

            Console.Write(sb.ToString());
            if (ResultPath != null)
            {
                try
                {
                    File.WriteAllText(ResultPath, sb.ToString(), new UTF8Encoding(false));
                    Console.WriteLine();
                    Console.WriteLine(T("Résultats : ", "Results: ") + ResultPath);
                    Console.WriteLine("Log CSV   : " + LogPath);
                }
                catch { }
            }
        }
    }
}
