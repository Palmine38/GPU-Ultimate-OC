// GpuOC - overclock & undervolt du core GPU NVIDIA, en auto ou en manuel, avec sauvegarde dans MSI Afterburner.
// GpuOC - NVIDIA GPU core overclock & undervolt, auto or manual, with saving to MSI Afterburner.
//
// Stress test : kernel CUDA (PTX écrit à la main) plein de FMA sur une suite chaotique x -> 1 - 1.99x².
// Le résultat est déterministe : n'importe quelle erreur de calcul (même 1 bit) change le résultat final,
// donc chaque lancement est comparé à une référence calculée au stock.
// Chaque palier commence par une charge "lourde" (tous les SM) qui sert à mesurer, puis :
//  - mode Stress test : charge "légère" constante (1/4 des SM, boost max) ;
//  - mode Standard (jeux, par défaut) : charge "jeu" variable (rafales de taille variable, creux, pics brutaux,
//    copies VRAM vérifiées sur le GPU), qui reproduit les transitions d'un jeu ou d'un benchmark comme Time Spy.
//
// Overclock  = offset core global (NVML).
// Undervolt  = offset core + fréquence max verrouillée (NVML) : le GPU atteint cette fréquence à une tension
//              plus basse. C'est exactement une courbe "aplatie" d'Afterburner, qu'on sait écrire dans ses profils.
// Module du programme unique GpuOC.exe (lanceur : Main.cs). Compilation : build.bat.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OcTools;

namespace GpuOC
{
    class Cfg
    {
        public int Off, Cap;
        public List<double> Perf = new List<double>(), Clk = new List<double>(), Pwr = new List<double>();
        public List<double> LClk = new List<double>(), LPwr = new List<double>();
        public int MaxTemp;
        public long Errors;
        public bool Crashed;
    }

    class Row
    {
        public Cfg C;
        public double Perf, Clk, Pwr, LClk, Volt, LVolt, DPerf = double.NaN, DPwr = double.NaN, Eff;
        public bool Enough, Stable, Disturbed;
        public double PerfPerMhz;
        public string Verdict;
        public ConsoleColor Color;
    }

    struct Sample { public double Tflops, Clk, Pwr; public long Errors, MemErrors; }

    class Result { public string Label; public int Off, Cap; public Cfg Tested; }

    class CapException : Exception { public CapException(string m) : base(m) { } }

    static class Program
    {
        static string T(string fr, string en) { return Lang.T(fr, en); }

        public enum Mode { None, Manual, AutoOC, AutoUV }
        static Mode RunMode = Mode.None;
        static bool NoPause, ReadOnly;

        // Full auto : offset mémoire trouvé par l'étape VRAM, appliqué pendant tout le test core (la VRAM OC
        // consomme une part du budget de puissance et charge le contrôleur mémoire : le core doit être validé avec).
        static int ChainMem = 0, OrigMem;
        static bool UseMem { get { return ChainMem > 0; } }
        static int Device = 0, SampleMs = 250, DurationSec = 0;
        const int MinHeavy = 12, MinLight = 6;

        static int BaseSec = 30, StepSec = 20, FineSec = 30, ConfirmSec = 90, UvConfirmSec = 60;
        const int OcStep = 30, Fine = 15, CapStep = 30, MaxOffset = 600;

        // CUDA
        static int CudaDev, SmCount, PciBus = 1;
        static string GpuName = "?";
        static bool CtxRetained;
        static IntPtr Module, Fn, EvStart, EvStop, HostOut, ParamOut, ParamIters, ParamArr;
        static ulong OutBuf;
        static uint HeavyBlocks, LightBlocks;
        const uint BlockThreads = 256;
        static int Iters;
        static int[] Reference;
        const double FlopsPerIter = 96.0;   // 4 tours x 8 chaînes x (mul + fma = 3 flops)

        // Charge "jeu" (mode Standard) : kernel court ~2 ms (FMA + chaîne entière), copies VRAM, comparaison sur le GPU.
        static IntPtr FnGame, FnCmp, CmpVals, CmpArr, HostCnt;
        static int ItersShort;
        static int[] RefGame;
        static ulong MemA, MemB, MemCnt, MemWords;
        static readonly Random Rnd = new Random(20261206);
        static double SceneFrameMs, SceneLoad;
        static int SceneFrames;
        static uint SceneMinBlocks;
        static bool SceneSpike;
        static long TotalMemErrors;
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
        static bool TimerRes;

        // réglages GPU
        static int OrigOffset, OffMin = -1000, OffMax = 1000, CurOff, CurCap;
        static bool Touched;
        static readonly object Lk = new object();
        static string RestorePath, RestoreWarning = "";
        static uint MinLockClk = 210;
        static List<VfPoint> Stock;
        static byte[] CurveTemplate;

        // stats
        static readonly List<Cfg> Cfgs = new List<Cfg>();
        static Cfg Cur;
        static int Settle;
        static bool LightPhase;
        static Sample Last;
        static double LastHeavyClk;
        static long TotalErrors;
        static volatile bool Quit;
        static StreamWriter Log;
        static string LogPath, ResultPath;
        static string Phase = "", Message = "";
        static readonly Stopwatch AutoTimer = new Stopwatch();
        static readonly List<string> Events = new List<string>();
        static bool Interrupted;
        static readonly List<Result> Results = new List<Result>();

        delegate bool ConsoleCtrlDelegate(int ctrlType);
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate h, bool add);
        static readonly ConsoleCtrlDelegate CtrlHandler = OnConsoleCtrl;
        static bool OnConsoleCtrl(int type)
        {
            if (type <= 1) { Quit = true; return true; }
            Restore();
            return false;
        }

        // Point d'entrée appelé par le lanceur (Main.cs). chainMem > 0 : offset mémoire à appliquer pendant le test (Full auto).
        public static int Entry(string[] args, Mode mode, int chainMem, bool noPause)
        {
            RunMode = mode == Mode.None ? Mode.Manual : mode;
            ChainMem = chainMem;
            NoPause = noPause;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                string v = i + 1 < args.Length ? args[i + 1] : null;
                if (v == null) continue;
                if (a == "--device") { Device = int.Parse(v); i++; }
                else if (a == "--duree" || a == "--duration") { DurationSec = int.Parse(v); i++; }
            }
            RestorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gpuoc_a_restaurer.txt");
            if (Settings.Gaming)
            {
                // Mode Standard : chaque palier contient une phase lourde (mesure) puis une phase "jeu" plus longue.
                StepSec = 25; FineSec = 35; ConfirmSec = 120; UvConfirmSec = 90;
            }

            SetConsoleCtrlHandler(CtrlHandler, true);
            int rc = 0;
            try { Run(); }
            catch (DllNotFoundException)
            {
                rc = 1;
                Console.WriteLine(T("nvcuda.dll introuvable : il faut une carte NVIDIA avec son driver.", "nvcuda.dll not found: an NVIDIA GPU with its driver is required."));
            }
            catch (Exception ex)
            {
                rc = 1;
                Restore();
                Console.ResetColor();
                Console.WriteLine();
                Con.Say(T("Erreur : ", "Error: ") + ex.Message, ConsoleColor.Red);
                if (Cfgs.Count > 0) { PrintSummary(); }
            }
            finally
            {
                Cleanup();
                SetConsoleCtrlHandler(CtrlHandler, false);
            }
            if (Touched)
                Con.Say(T("ATTENTION : les réglages d'origine n'ont pas pu être restaurés. Redémarre le PC.",
                          "WARNING: the original settings could not be restored. Reboot the PC."), ConsoleColor.Red);
            Con.Pause(NoPause);
            return rc;
        }

        // ===================================================================== initialisation
        static void Run()
        {
            InitCuda();
            CheckPendingRestore();
            Preflight();
            Console.WriteLine(T("Compilation du stress test et calibration...", "Compiling the stress test and calibrating..."));
            // Pauses de quelques ms entre les "images" de la charge jeu : il faut un timer Windows à 1 ms.
            try { TimerRes = timeBeginPeriod(1) == 0; } catch { }
            AllocResources();
            LoadStockCurve();
            Steps.Mark("Core : CUDA + calibration");

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            LogPath = Path.Combine(dir, "gpuoc_log_" + stamp + ".csv");
            ResultPath = Path.Combine(dir, T("gpuoc_resultat_", "gpuoc_result_") + stamp + ".txt");
            Log = new StreamWriter(LogPath, false, new UTF8Encoding(false)) { AutoFlush = true };
            Log.WriteLine("time,offset,cap,load,tflops,gpu_clock_mhz,power_w,temp_c,errors");

            if (RunMode != Mode.Manual) Apply(0, 0);
            Calibrate();

            Con.SafeClear();
            try { Console.CursorVisible = false; } catch { }

            if (RunMode == Mode.AutoOC) RunAutoOC();
            else if (RunMode == Mode.AutoUV) RunAutoUV();
            else RunManual();

            Restore();
            Con.SafeClear();
            PrintSummary();
            OfferSave();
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
            Cu.Check(Cu.cuDeviceGetAttribute(out SmCount, Cu.ATTR_SM_COUNT, CudaDev), "SM count");
            Nv.Init(Cu.Str(pb), Device);
        }

        static void Preflight()
        {
            if (!Nv.Available) throw new Exception(T("NVML indisponible.", "NVML unavailable."));
            int off, min, max;
            int rc = Nv.GetOffset(Nv.CLK_GRAPHICS, out off, out min, out max);
            if (rc != 0)
            {
                if (RunMode != Mode.Manual) throw new Exception(T("Ce GPU/driver ne permet pas de lire l'offset core (", "This GPU/driver cannot read the core offset (") + Nv.Err(rc) + ").");
                ReadOnly = true;
                return;
            }
            OrigOffset = off; OffMin = min; OffMax = max; CurOff = off; CurCap = 0;
            if (UseMem)
            {
                int mrc = Nv.GetMemOffset(out OrigMem, out min, out max);
                if (mrc != 0) throw new Exception(T("Impossible de lire l'offset mémoire (", "Cannot read the memory offset (") + Nv.Err(mrc) + ").");
            }
            if (!Admin.IsAdmin()) rc = 4;
            else rc = Nv.SetOffset(Nv.CLK_GRAPHICS, off);
            if (rc != 0)
            {
                if (RunMode != Mode.Manual)
                    throw new Exception(T("Le driver refuse de modifier les fréquences (", "The driver refuses to change clocks (") + Nv.Err(rc) +
                                        T("). Lance GpuOC en administrateur.", "). Run GpuOC as administrator."));
                ReadOnly = true;
            }
        }

        static void LoadStockCurve()
        {
            CurveTemplate = Afterburner.DefaultCurveBlob(PciBus);
            var pts = VfCurve.Parse(CurveTemplate);
            if (pts != null)
            {
                Stock = VfCurve.Stock(pts);
                MinLockClk = (uint)Math.Max(210, Stock.Min(p => p.F));
            }
        }

        // ---------- PTX du stress test ----------
        static string BuildPtx()
        {
            var sb = new StringBuilder();
            sb.AppendLine(".version 6.0");
            sb.AppendLine(".target sm_50");
            sb.AppendLine(".address_size 64");
            EmitKernel(sb, "stress", false);
            EmitKernel(sb, "game", true);
            EmitCompare(sb);
            return sb.ToString();
        }

        // Comparaison de deux tampons VRAM (mots de 64 bits) sur le GPU : compte les différences dans *p_cnt.
        static void EmitCompare(StringBuilder sb)
        {
            sb.AppendLine(".visible .entry cmp(.param .u64 p_a, .param .u64 p_b, .param .u64 p_n, .param .u64 p_cnt)");
            sb.AppendLine("{");
            sb.AppendLine(".reg .pred %p<3>;");
            sb.AppendLine(".reg .b32 %r<8>;");
            sb.AppendLine(".reg .b64 %rd<16>;");
            sb.AppendLine("ld.param.u64 %rd1, [p_a];");
            sb.AppendLine("ld.param.u64 %rd2, [p_b];");
            sb.AppendLine("ld.param.u64 %rd3, [p_n];");
            sb.AppendLine("ld.param.u64 %rd4, [p_cnt];");
            sb.AppendLine("cvta.to.global.u64 %rd1, %rd1;");
            sb.AppendLine("cvta.to.global.u64 %rd2, %rd2;");
            sb.AppendLine("cvta.to.global.u64 %rd4, %rd4;");
            sb.AppendLine("mov.u32 %r1, %ctaid.x;");
            sb.AppendLine("mov.u32 %r2, %ntid.x;");
            sb.AppendLine("mov.u32 %r3, %tid.x;");
            sb.AppendLine("mov.u32 %r4, %nctaid.x;");
            sb.AppendLine("cvt.u64.u32 %rd6, %r3;");
            sb.AppendLine("mad.wide.u32 %rd5, %r1, %r2, %rd6;");
            sb.AppendLine("mul.wide.u32 %rd7, %r4, %r2;");
            sb.AppendLine("$C_loop:");
            sb.AppendLine("setp.ge.u64 %p1, %rd5, %rd3;");
            sb.AppendLine("@%p1 bra $C_end;");
            sb.AppendLine("shl.b64 %rd8, %rd5, 3;");
            sb.AppendLine("add.s64 %rd9, %rd1, %rd8;");
            sb.AppendLine("add.s64 %rd10, %rd2, %rd8;");
            sb.AppendLine("ld.global.u64 %rd11, [%rd9];");
            sb.AppendLine("ld.global.u64 %rd12, [%rd10];");
            sb.AppendLine("setp.ne.u64 %p2, %rd11, %rd12;");
            sb.AppendLine("@%p2 atom.global.add.u32 %r5, [%rd4], 1;");
            sb.AppendLine("add.s64 %rd5, %rd5, %rd7;");
            sb.AppendLine("bra $C_loop;");
            sb.AppendLine("$C_end:");
            sb.AppendLine("ret;");
            sb.AppendLine("}");
        }

        // stress : FMA pures (mode historique). game : mêmes FMA + une chaîne entière (ALU entières en plus,
        // comme un vrai jeu qui mélange les unités). Les deux sont déterministes : 1 bit faux change le résultat.
        static void EmitKernel(StringBuilder sb, string name, bool game)
        {
            sb.AppendLine(".visible .entry " + name + "(.param .u64 p_out, .param .u32 p_iters)");
            sb.AppendLine("{");
            sb.AppendLine(".reg .pred %p<2>;");
            sb.AppendLine(".reg .b32 %r<12>;");
            sb.AppendLine(".reg .b32 %h<4>;");
            sb.AppendLine(".reg .f32 %f<40>;");
            sb.AppendLine(".reg .b64 %rd<5>;");
            sb.AppendLine("ld.param.u64 %rd1, [p_out];");
            sb.AppendLine("ld.param.u32 %r1, [p_iters];");
            sb.AppendLine("mov.u32 %r2, %ctaid.x;");
            sb.AppendLine("mov.u32 %r3, %ntid.x;");
            sb.AppendLine("mov.u32 %r4, %tid.x;");
            sb.AppendLine("mad.lo.s32 %r5, %r2, %r3, %r4;");
            sb.AppendLine("mul.lo.u32 %r6, %r5, 0x9E3779B1;");
            sb.AppendLine("add.u32 %r6, %r6, 0x2545F491;");
            for (int k = 1; k <= 8; k++)
            {
                // valeur de départ pseudo-aléatoire dans [-0.9, 0.9)
                sb.AppendLine("mul.lo.u32 %r6, %r6, 1664525;");
                sb.AppendLine("add.u32 %r6, %r6, 1013904223;");
                sb.AppendLine("shr.u32 %r7, %r6, 8;");
                sb.AppendLine("cvt.rn.f32.u32 %f" + k + ", %r7;");
                sb.AppendLine("fma.rn.f32 %f" + k + ", %f" + k + ", 0f33E66666, 0fBF666666;");
            }
            sb.AppendLine("mov.u32 %r8, 0;");
            if (game) sb.AppendLine("mov.u32 %h1, %r6;");
            sb.AppendLine("setp.eq.u32 %p1, %r1, 0;");
            sb.AppendLine("@%p1 bra $L_end;");
            sb.AppendLine("$L_loop:");
            for (int round = 0; round < 4; round++)
                for (int k = 1; k <= 8; k++)
                {
                    // x = 1 - 1.99 * x * x   (suite chaotique : une erreur se propage et change tout)
                    sb.AppendLine("mul.rn.f32 %f" + (10 + k) + ", %f" + k + ", 0fBFFEB852;");
                    sb.AppendLine("fma.rn.f32 %f" + k + ", %f" + (10 + k) + ", %f" + k + ", 0f3F800000;");
                    if (game && (k & 1) == 0)
                    {
                        // hachage entier (LCG + xorshift) : toute erreur se propage aussi
                        sb.AppendLine("mad.lo.u32 %h1, %h1, 1664525, 1013904223;");
                        sb.AppendLine("shr.u32 %h2, %h1, 13;");
                        sb.AppendLine("xor.b32 %h1, %h1, %h2;");
                    }
                }
            if (game) sb.AppendLine("add.u32 %h1, %h1, %r8;");
            sb.AppendLine("add.u32 %r8, %r8, 1;");
            sb.AppendLine("setp.lt.u32 %p1, %r8, %r1;");
            sb.AppendLine("@%p1 bra $L_loop;");
            sb.AppendLine("$L_end:");
            sb.AppendLine("add.rn.f32 %f20, %f1, %f2;");
            for (int k = 3; k <= 8; k++) sb.AppendLine("add.rn.f32 %f20, %f20, %f" + k + ";");
            sb.AppendLine("cvta.to.global.u64 %rd2, %rd1;");
            sb.AppendLine("mul.wide.u32 %rd3, %r5, 4;");
            sb.AppendLine("add.s64 %rd4, %rd2, %rd3;");
            if (game)
            {
                sb.AppendLine("mov.b32 %r9, %f20;");
                sb.AppendLine("xor.b32 %r9, %r9, %h1;");
                sb.AppendLine("st.global.u32 [%rd4], %r9;");
            }
            else sb.AppendLine("st.global.f32 [%rd4], %f20;");
            sb.AppendLine("ret;");
            sb.AppendLine("}");
        }

        static void AllocResources()
        {
            IntPtr ctx; Cu.Check(Cu.cuDevicePrimaryCtxRetain(out ctx, CudaDev), "cuDevicePrimaryCtxRetain");
            CtxRetained = true;
            Cu.Check(Cu.cuCtxSetCurrent(ctx), "cuCtxSetCurrent");
            Module = Cu.LoadPtx(BuildPtx());
            Cu.Check(Cu.cuModuleGetFunction(out Fn, Module, "stress"), "cuModuleGetFunction");
            Cu.Check(Cu.cuModuleGetFunction(out FnGame, Module, "game"), "cuModuleGetFunction game");
            Cu.Check(Cu.cuModuleGetFunction(out FnCmp, Module, "cmp"), "cuModuleGetFunction cmp");
            HeavyBlocks = (uint)Math.Max(1, SmCount * 4);
            LightBlocks = (uint)Math.Max(1, SmCount / 4);
            ulong bytes = HeavyBlocks * BlockThreads * 4UL;
            Cu.Check(Cu.cuMemAlloc_v2(out OutBuf, bytes), "alloc out");
            Cu.Check(Cu.cuMemAllocHost_v2(out HostOut, bytes), "alloc host");
            Cu.Check(Cu.cuEventCreate(out EvStart, 1), "event");
            Cu.Check(Cu.cuEventCreate(out EvStop, 1), "event");
            if (ParamArr == IntPtr.Zero)
            {
                ParamOut = Marshal.AllocHGlobal(8);
                ParamIters = Marshal.AllocHGlobal(4);
                ParamArr = Marshal.AllocHGlobal(16);
                Marshal.WriteIntPtr(ParamArr, 0, ParamOut);
                Marshal.WriteIntPtr(ParamArr, 8, ParamIters);
                CmpVals = Marshal.AllocHGlobal(32);
                CmpArr = Marshal.AllocHGlobal(32);
                for (int i = 0; i < 4; i++) Marshal.WriteIntPtr(CmpArr, i * 8, CmpVals + i * 8);
                HostCnt = Marshal.AllocHGlobal(8);
            }
            Marshal.WriteInt64(ParamOut, (long)OutBuf);
            if (Settings.Gaming) AllocGameMemory();
        }

        // Deux tampons VRAM (jusqu'à 256 Mo chacun) : la charge jeu les copie entre deux rafales de calcul,
        // comme un jeu qui lit textures et buffers ; la copie est vérifiée sur le GPU (kernel cmp).
        static void AllocGameMemory()
        {
            ulong free, total;
            Cu.Check(Cu.cuMemGetInfo_v2(out free, out total), "cuMemGetInfo");
            ulong size = Math.Min(256UL << 20, free / 6) & ~((1UL << 20) - 1);
            if (size < (16UL << 20)) return;   // trop peu de VRAM libre : charge jeu sans copies
            Cu.Check(Cu.cuMemAlloc_v2(out MemA, size), "alloc game A");
            Cu.Check(Cu.cuMemAlloc_v2(out MemB, size), "alloc game B");
            Cu.Check(Cu.cuMemAlloc_v2(out MemCnt, 8), "alloc game cnt");
            MemWords = size / 8;
            const int piece = 1 << 20;
            IntPtr h = Marshal.AllocHGlobal(piece);
            try
            {
                var rnd = new Random(77);
                var buf = new byte[piece];
                for (ulong off = 0; off < size; off += piece)
                {
                    rnd.NextBytes(buf);
                    Marshal.Copy(buf, 0, h, piece);
                    Cu.Check(Cu.cuMemcpyHtoD_v2(MemA + off, h, piece), "upload game A");
                }
            }
            finally { Marshal.FreeHGlobal(h); }
            Marshal.WriteInt64(CmpVals, 0, (long)MemA);
            Marshal.WriteInt64(CmpVals, 8, (long)MemB);
            Marshal.WriteInt64(CmpVals, 16, (long)MemWords);
            Marshal.WriteInt64(CmpVals, 24, (long)MemCnt);
        }

        static void FreeResources()
        {
            try { Cu.cuCtxSynchronize(); } catch { }
            if (EvStart != IntPtr.Zero) { Cu.cuEventDestroy_v2(EvStart); EvStart = IntPtr.Zero; }
            if (EvStop != IntPtr.Zero) { Cu.cuEventDestroy_v2(EvStop); EvStop = IntPtr.Zero; }
            if (HostOut != IntPtr.Zero) { Cu.cuMemFreeHost(HostOut); HostOut = IntPtr.Zero; }
            if (OutBuf != 0) { Cu.cuMemFree_v2(OutBuf); OutBuf = 0; }
            if (MemA != 0) { Cu.cuMemFree_v2(MemA); MemA = 0; }
            if (MemB != 0) { Cu.cuMemFree_v2(MemB); MemB = 0; }
            if (MemCnt != 0) { Cu.cuMemFree_v2(MemCnt); MemCnt = 0; }
            if (Module != IntPtr.Zero) { Cu.cuModuleUnload(Module); Module = IntPtr.Zero; }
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
            Restore();
            Nv.Shutdown();
            if (ParamArr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(ParamArr); Marshal.FreeHGlobal(ParamOut); Marshal.FreeHGlobal(ParamIters);
                Marshal.FreeHGlobal(CmpVals); Marshal.FreeHGlobal(CmpArr); Marshal.FreeHGlobal(HostCnt);
                ParamArr = IntPtr.Zero;
            }
            if (TimerRes) { try { timeEndPeriod(1); } catch { } TimerRes = false; }
            try { Console.CursorVisible = true; Console.ResetColor(); } catch { }
        }

        // ---------- lancement & vérification ----------
        static float Launch(bool light, out long errors)
        {
            return LaunchK(Fn, light ? LightBlocks : HeavyBlocks, Iters, Reference, out errors);
        }

        // Lance un kernel (stress ou game) et compare sa sortie à la référence (le résultat d'un thread ne dépend
        // que de son index : la référence calculée avec tous les blocs vaut aussi pour moins de blocs).
        static float LaunchK(IntPtr fn, uint blocks, int iters, int[] reference, out long errors)
        {
            Marshal.WriteInt32(ParamIters, iters);
            Cu.Check(Cu.cuEventRecord(EvStart, IntPtr.Zero), "eventRecord");
            Cu.Check(Cu.cuLaunchKernel(fn, blocks, 1, 1, BlockThreads, 1, 1, 0, IntPtr.Zero, ParamArr, IntPtr.Zero), "launch");
            Cu.Check(Cu.cuEventRecord(EvStop, IntPtr.Zero), "eventRecord");
            Cu.Check(Cu.cuEventSynchronize(EvStop), "kernel");
            float ms; Cu.Check(Cu.cuEventElapsedTime(out ms, EvStart, EvStop), "elapsed");
            int n = (int)(blocks * BlockThreads);
            Cu.Check(Cu.cuMemcpyDtoH_v2(HostOut, OutBuf, (ulong)n * 4), "download");
            errors = reference == null ? 0 : Compare(n, reference);
            return ms;
        }

        static unsafe long Compare(int n, int[] reference)
        {
            int* p = (int*)HostOut;
            long e = 0;
            for (int i = 0; i < n; i++) if (p[i] != reference[i]) e++;
            return e;
        }

        static int[] TakeReference(IntPtr fn, int iters)
        {
            long e;
            int n = (int)(HeavyBlocks * BlockThreads);
            LaunchK(fn, HeavyBlocks, iters, null, out e);
            var r = new int[n];
            Marshal.Copy(HostOut, r, 0, n);
            LaunchK(fn, HeavyBlocks, iters, r, out e);
            if (e > 0) throw new Exception(T("Résultats différents dès le départ (" + e + " erreurs) : un OC instable est déjà appliqué par un autre outil ?",
                                             "Results differ from the start (" + e + " errors): an unstable OC is already applied by another tool?"));
            return r;
        }

        static void Calibrate()
        {
            long e;
            Iters = 64;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2000)
            {
                float ms = Launch(false, out e);
                Iters = (int)Math.Max(16, Math.Min(1 << 22, Iters * 60.0 / Math.Max(ms, 0.5)));
            }
            Reference = TakeReference(Fn, Iters);

            // Charge jeu : kernel court (~2 ms, une "rafale" d'image) et sa propre référence.
            ItersShort = Math.Max(8, Iters / 30);
            for (int i = 0; i < 4; i++)
            {
                float ms = LaunchK(FnGame, HeavyBlocks, ItersShort, null, out e);
                ItersShort = (int)Math.Max(8, Math.Min(1 << 20, ItersShort * 2.0 / Math.Max(ms, 0.05)));
            }
            RefGame = TakeReference(FnGame, ItersShort);
            if (CheckMem() > 0)
                throw new Exception(T("Copie VRAM corrompue dès le départ : un OC mémoire instable est déjà appliqué par un autre outil ?",
                                      "VRAM copy corrupted from the start: an unstable memory OC is already applied by another tool?"));
        }

        // ---------- charge "jeu" (mode Standard) ----------
        // Un benchmark comme Time Spy ou un jeu ne tient pas la puissance max en continu : chaque image est une rafale
        // de travail de taille variable suivie d'une courte pause, la charge change d'une scène à l'autre, et la
        // mémoire travaille en même temps que le core. Pendant les creux, le GPU remonte sur les points hauts de sa
        // courbe tension/fréquence ; à la rafale suivante, l'appel de courant brutal fait chuter la tension. C'est là
        // que casse un OC "stable" sous charge constante (FurMark), qui reste limité par la puissance et ne
        // teste jamais ces transitions.
        static void NewScene()
        {
            SceneSpike = Rnd.NextDouble() < 0.18;
            if (SceneSpike) { SceneFrames = 1; return; }
            double[] fps = { 60, 75, 90, 120, 144, 165, 240 };
            SceneFrameMs = 1000.0 / fps[Rnd.Next(fps.Length)];
            SceneLoad = 0.45 + 0.5 * Rnd.NextDouble();   // part de l'image occupée par le GPU : 45 à 95 %
            int lo = (int)LightBlocks, hi = (int)HeavyBlocks;
            SceneMinBlocks = (uint)Math.Max(1, lo + Rnd.Next(Math.Max(1, hi - lo)));
            SceneFrames = Math.Max(4, (int)(1500 / SceneFrameMs * (0.5 + Rnd.NextDouble())));   // scènes de 0,75 à 2,25 s
        }

        static void Wait(double ms)
        {
            if (ms <= 0) return;
            var sw = Stopwatch.StartNew();
            if (ms > 2.5) Thread.Sleep((int)(ms - 1.5));
            while (sw.Elapsed.TotalMilliseconds < ms) Thread.SpinWait(64);
        }

        // Copie A -> B puis comparaison sur le GPU : nombre de mots de 64 bits différents.
        static long CheckMem()
        {
            if (MemA == 0) return 0;
            Cu.Check(Cu.cuMemcpyDtoDAsync_v2(MemB, MemA, MemWords * 8, IntPtr.Zero), "copy game");
            Cu.Check(Cu.cuMemsetD32_v2(MemCnt, 0, 1), "memset");
            Cu.Check(Cu.cuLaunchKernel(FnCmp, (uint)Math.Max(1, SmCount * 4), 1, 1, 256, 1, 1, 0, IntPtr.Zero, CmpArr, IntPtr.Zero), "cmp");
            Cu.Check(Cu.cuMemcpyDtoH_v2(HostCnt, MemCnt, 4), "cmp result");
            return (uint)Marshal.ReadInt32(HostCnt);
        }

        static Sample DoGameSample()
        {
            double clkMax = 0, kms = 0, work = 0;
            long errs = 0, e;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < SampleMs)
            {
                if (SceneFrames <= 0) NewScene();
                SceneFrames--;
                if (SceneSpike)
                {
                    // Long creux (le GPU remonte au boost max) puis pleine charge d'un coup : le pire transitoire.
                    Wait(250 + Rnd.Next(200));
                    var burst = Stopwatch.StartNew();
                    while (burst.ElapsedMilliseconds < 120)
                    {
                        kms += LaunchK(FnGame, HeavyBlocks, ItersShort, RefGame, out e);
                        errs += e;
                        work += HeavyBlocks * (double)BlockThreads * ItersShort;
                    }
                    clkMax = Math.Max(clkMax, Nv.GpuClock());
                    continue;
                }
                var frame = Stopwatch.StartNew();
                double busy = SceneFrameMs * SceneLoad * (0.8 + 0.4 * Rnd.NextDouble());
                bool copied = false;
                do
                {
                    uint blocks = (uint)Rnd.Next((int)SceneMinBlocks, (int)HeavyBlocks + 1);
                    if (MemA != 0 && !copied && Rnd.NextDouble() < 0.6)
                    {
                        Cu.Check(Cu.cuMemcpyDtoDAsync_v2(MemB, MemA, MemWords * 8, IntPtr.Zero), "copy game");
                        copied = true;
                    }
                    kms += LaunchK(FnGame, blocks, ItersShort, RefGame, out e);
                    errs += e;
                    work += blocks * (double)BlockThreads * ItersShort;
                } while (frame.Elapsed.TotalMilliseconds < busy);
                clkMax = Math.Max(clkMax, Nv.GpuClock());
                Wait(SceneFrameMs - frame.Elapsed.TotalMilliseconds);
            }
            long memErr = CheckMem();
            return new Sample
            {
                Tflops = kms > 0 ? work * FlopsPerIter / (kms / 1000.0) / 1e12 : 0,
                Clk = clkMax,                 // fréquence crête atteinte : c'est elle qui compte pour la stabilité
                Pwr = Nv.PowerW(),
                Errors = errs + memErr,
                MemErrors = memErr
            };
        }

        // Phase "légère" d'un palier : 1/4 des SM en continu (Stress test) ou charge jeu (Standard).
        static Sample LightSample() { return Settings.Gaming ? DoGameSample() : DoSample(true); }

        static Sample DoSample(bool light)
        {
            double ms = 0, clk = 0;
            long errs = 0;
            int n = 0;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < SampleMs || n == 0)
            {
                long e;
                ms += Launch(light, out e);
                errs += e;
                clk += Nv.GpuClock();
                n++;
            }
            double threads = (light ? LightBlocks : HeavyBlocks) * (double)BlockThreads;
            return new Sample
            {
                Tflops = threads * Iters * FlopsPerIter * n / (ms / 1000.0) / 1e12,
                Clk = clk / n,
                Pwr = Nv.PowerW(),
                Errors = errs
            };
        }

        static void Record(Sample s, bool light)
        {
            Last = s;
            if (!light) LastHeavyClk = s.Clk;
            int t = Nv.Temp();
            if (t > Cur.MaxTemp) Cur.MaxTemp = t;
            if (s.MemErrors > 0)
            {
                Event(T("ERREURS VRAM (copie corrompue) à offset ", "VRAM ERRORS (corrupted copy) at offset ") + Sign(Cur.Off) + CapText(Cur.Cap) +
                      (UseMem ? " / VRAM " + Sign(ChainMem) : "") + " (" + s.MemErrors + T(" mots)", " words)"));
                TotalMemErrors += s.MemErrors;
            }
            if (s.Errors > s.MemErrors && Cur.Errors == 0)
                Event(T("ERREURS DE CALCUL à offset ", "COMPUTE ERRORS at offset ") + Sign(Cur.Off) + CapText(Cur.Cap) + " (" + (s.Errors - s.MemErrors) + ")");
            if (s.Errors > 0)
            {
                Cur.Errors += s.Errors;
                TotalErrors += s.Errors;
            }
            if (Log != null)
                Log.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:HH:mm:ss.fff},{1},{2},{3},{4:F3},{5:F0},{6:F1},{7},{8}",
                    DateTime.Now, Cur.Off, Cur.Cap, light ? (Settings.Gaming ? "game" : "light") : "heavy", s.Tflops, s.Clk, s.Pwr, t, s.Errors));
            if (Settle > 0) { Settle--; return; }
            if (light) { Cur.LClk.Add(s.Clk); Cur.LPwr.Add(s.Pwr); }
            else { Cur.Perf.Add(s.Tflops); Cur.Clk.Add(s.Clk); Cur.Pwr.Add(s.Pwr); }
        }

        // ===================================================================== réglages
        static Cfg GetCfg(int off, int cap)
        {
            var c = Cfgs.FirstOrDefault(x => x.Off == off && x.Cap == cap);
            if (c == null) { c = new Cfg { Off = off, Cap = cap }; Cfgs.Add(c); }
            return c;
        }
        static Cfg FindCfg(int off, int cap) { return Cfgs.FirstOrDefault(x => x.Off == off && x.Cap == cap); }

        static void Apply(int off, int cap)
        {
            lock (Lk)
            {
                if (!Touched)
                {
                    File.WriteAllText(RestorePath, OrigOffset.ToString(CultureInfo.InvariantCulture) +
                                                   (UseMem ? " " + OrigMem.ToString(CultureInfo.InvariantCulture) : ""));
                    Touched = true;
                    if (UseMem)
                    {
                        int mrc = Nv.SetMemOffset(ChainMem);
                        if (mrc != 0) throw new Exception(T("Impossible d'appliquer l'offset mémoire ", "Cannot apply memory offset ") + ChainMem + " : " + Nv.Err(mrc));
                    }
                }
                if (off != CurOff)
                {
                    int rc = Nv.SetOffset(Nv.CLK_GRAPHICS, off);
                    if (rc != 0) throw new Exception(T("Impossible d'appliquer l'offset ", "Cannot apply offset ") + off + " : " + Nv.Err(rc));
                    CurOff = off;
                }
                if (cap != CurCap)
                {
                    int rc = cap > 0 ? Nv.LockGpuClocks(MinLockClk, (uint)cap) : Nv.ResetGpuLockedClocks();
                    if (rc != 0) throw new CapException(T("Le driver refuse de verrouiller la fréquence (", "The driver refuses to lock the clock (") + Nv.Err(rc) + ")");
                    CurCap = cap;
                }
            }
            Cur = GetCfg(off, cap);
            Settle = 3;
            Thread.Sleep(300);
        }

        // Après un plantage : retour immédiat à des réglages sûrs.
        static void SafeSettings()
        {
            lock (Lk)
            {
                try { Nv.SetOffset(Nv.CLK_GRAPHICS, 0); CurOff = 0; } catch { }
                try { Nv.ResetGpuLockedClocks(); CurCap = 0; } catch { }
            }
        }

        static void Restore()
        {
            lock (Lk)
            {
                if (!Touched) return;
                int a = Nv.SetOffset(Nv.CLK_GRAPHICS, OrigOffset);
                Nv.ResetGpuLockedClocks();
                if (UseMem && Nv.SetMemOffset(OrigMem) != 0) a = -1;
                if (a == 0)
                {
                    Touched = false;
                    CurOff = OrigOffset; CurCap = 0;
                    TryDelete(RestorePath);
                    if (Log != null) Log.WriteLine("# original settings restored (offset " + OrigOffset + ", clock lock removed" + (UseMem ? ", memory offset " + OrigMem : "") + ")");
                }
            }
        }

        static void CheckPendingRestore()
        {
            if (!File.Exists(RestorePath)) return;
            int v, m = int.MinValue;
            string txt = "";
            try { txt = File.ReadAllText(RestorePath).Trim(); } catch { }
            // format : "<offset core> [<offset mémoire>]" (le second seulement si un Full auto avait appliqué la VRAM)
            var parts = txt.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) { TryDelete(RestorePath); return; }
            if (parts.Length > 1 && !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) m = int.MinValue;
            if (Nv.SetOffset(Nv.CLK_GRAPHICS, v) == 0)
            {
                Nv.ResetGpuLockedClocks();
                if (m != int.MinValue) Nv.SetMemOffset(m);
                TryDelete(RestorePath);
                Event(T("Un test précédent s'était mal terminé : réglages d'origine restaurés.", "A previous test ended badly: original settings restored."));
            }
            else RestoreWarning = T("Un test précédent n'a pas restauré les réglages (offset d'origine " + v + "). Redémarre le PC.",
                                    "A previous test did not restore the settings (original offset " + v + "). Reboot the PC.");
        }

        static void TryDelete(string p) { try { File.Delete(p); } catch { } }

        // ===================================================================== mesure d'un palier
        static bool StepOk(Cfg c) { return c != null && !c.Crashed && c.Errors == 0; }

        static bool MeasureStep(int seconds)
        {
            var sw = Stopwatch.StartNew();
            LightPhase = false;
            try
            {
                while (!Quit && sw.Elapsed.TotalSeconds < seconds)
                {
                    HandleKeys();
                    // Stress test : 60 % lourd puis 40 % léger. Standard : 35 % lourd (mesure) puis 65 % charge jeu.
                    bool light = sw.Elapsed.TotalSeconds >= seconds * (Settings.Gaming ? 0.35 : 0.6);
                    if (light != LightPhase) { LightPhase = light; Settle = 2; }
                    Record(light ? LightSample() : DoSample(false), light);
                    Render();
                }
                return true;
            }
            catch (CudaException ex)
            {
                OnCrash(ex);
                return false;
            }
        }

        static void OnCrash(CudaException ex)
        {
            var bad = Cur;
            bad.Crashed = true;
            Event(T("PLANTAGE DU DRIVER à offset ", "DRIVER CRASH at offset ") + Sign(bad.Off) + CapText(bad.Cap) + " : " + ex.Message);
            SafeSettings();
            if (!RecoverCuda()) throw new Exception(T("Le driver ne s'est pas remis du plantage.", "The driver did not recover from the crash."));
        }

        static double Med(List<double> l)
        {
            if (l == null || l.Count == 0) return 0;
            var s = l.OrderBy(x => x).ToList();
            int n = s.Count;
            return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
        }

        static double Volt(int off, double clock) { return VfCurve.Voltage(Stock, off, clock); }
        static string VoltText(double v) { return double.IsNaN(v) ? "?" : v.ToString("F0") + " mV"; }
        static string Sign(int v) { return (v >= 0 ? "+" : "") + v; }
        static string CapText(int cap) { return cap > 0 ? T(", max ", ", max ") + cap + " MHz" : ""; }
        static string MemText() { return UseMem ? T("  + VRAM : offset driver ", "  + VRAM: driver offset ") + Sign(ChainMem) : ""; }
        static int Floor15(double v) { return (int)(Math.Floor(v / 15.0) * 15); }

        static string Info(Cfg c)
        {
            var r = Analyze().FirstOrDefault(x => x.C == c);
            if (r == null) return "?";
            return string.Format(CultureInfo.InvariantCulture,
                T("{0:F0} MHz en charge / {1:F0} MHz en léger, ~{2}, {3:F2} TFLOPS ({4}), {5:F1} W ({6}) -> {7}",
                  "{0:F0} MHz loaded / {1:F0} MHz light, ~{2}, {3:F2} TFLOPS ({4}), {5:F1} W ({6}) -> {7}"),
                r.Clk, r.LClk, VoltText(r.Volt), r.Perf, Pct(r.DPerf), r.Pwr, Pct(r.DPwr), r.Verdict);
        }

        static string Pct(double v) { return double.IsNaN(v) ? "—" : v.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + "%"; }

        static void Event(string s)
        {
            string t = AutoTimer.IsRunning ? ((int)AutoTimer.Elapsed.TotalMinutes).ToString("00") + ":" + AutoTimer.Elapsed.Seconds.ToString("00") : DateTime.Now.ToString("HH:mm:ss");
            Events.Add("[" + t + "] " + s);
            if (Log != null) Log.WriteLine("# " + s);
        }

        // ===================================================================== auto overclock
        static void RunAutoOC()
        {
            AutoTimer.Restart();
            Event(T("Offset core d'origine : ", "Original core offset: ") + Sign(OrigOffset) + T(" (plage ", " (range ") + OffMin + ".." + Sign(OffMax) + ")");
            int lastGood = 0, firstBad = int.MaxValue;
            try
            {
                Phase = T("1/4 Référence (stock)", "1/4 Baseline (stock)");
                Apply(0, 0);
                if (!MeasureStep(BaseSec) || Quit) { Interrupted = Quit; return; }
                Event(T("Référence : ", "Baseline: ") + Info(Cur));

                Phase = T("2/4 Montée par paliers (+" + OcStep + ")", "2/4 Stepping up (+" + OcStep + ")");
                int maxOff = Math.Min(OffMax, MaxOffset);
                for (int x = OcStep; x <= maxOff && !Quit; x += OcStep)
                {
                    Apply(x, 0);
                    bool ok = MeasureStep(StepSec);
                    if (Quit) break;
                    Event("Offset " + Sign(x) + " : " + Info(FindCfg(x, 0)));
                    if (!ok || !StepOk(FindCfg(x, 0))) { firstBad = x; break; }
                    lastGood = x;
                }
                if (Quit) { Interrupted = true; return; }
                if (firstBad == int.MaxValue) Event(T("Plafond de sécurité (+" + maxOff + ") atteint sans erreur.", "Safety ceiling (+" + maxOff + ") reached without errors."));

                Phase = T("3/4 Affinage (+" + Fine + ")", "3/4 Fine tuning (+" + Fine + ")");
                if (firstBad != int.MaxValue && lastGood + Fine < firstBad)
                {
                    int x = lastGood + Fine;
                    Apply(x, 0);
                    bool ok = MeasureStep(FineSec);
                    if (Quit) { Interrupted = true; return; }
                    Event(T("Affinage ", "Fine ") + Sign(x) + " : " + Info(FindCfg(x, 0)));
                    if (ok && StepOk(FindCfg(x, 0))) lastGood = x;
                }

                Phase = "4/4 Confirmation";
                for (int attempt = 0; attempt < 3 && lastGood > 0 && !Quit; attempt++)
                {
                    Apply(lastGood, 0);
                    bool ok = MeasureStep(ConfirmSec);
                    if (Quit) break;
                    if (ok && StepOk(FindCfg(lastGood, 0))) { Event(T("Confirmé à ", "Confirmed at ") + Sign(lastGood) + " : " + Info(FindCfg(lastGood, 0))); break; }
                    Event(T("La confirmation à ", "Confirmation at ") + Sign(lastGood) + T(" a échoué, on redescend.", " failed, stepping down."));
                    lastGood = Math.Max(0, lastGood - Fine);
                }
                if (Quit) Interrupted = true;
            }
            finally
            {
                Phase = Interrupted ? T("Interrompu", "Interrupted") : T("Terminé", "Done");
                Restore();
                if (!Interrupted && lastGood > 0)
                {
                    int rec = Math.Max(0, lastGood - 30);
                    var tested = FindCfg(lastGood, 0);
                    Results.Add(new Result { Off = rec, Cap = 0, Tested = tested,
                        Label = T("OC recommandé (marge -30 pour les jeux) : offset core ", "Recommended OC (-30 margin for games): core offset ") + Sign(rec) + MemText() });
                    Results.Add(new Result { Off = lastGood, Cap = 0, Tested = tested,
                        Label = T("OC max stable au test : offset core ", "Max OC stable in the test: core offset ") + Sign(lastGood) + MemText() });
                }
                Render();
            }
        }

        // ===================================================================== auto undervolt
        static void RunAutoUV()
        {
            AutoTimer.Restart();
            int xuv = 0, F = 0, capPerf = 0, xperf = 0;
            try
            {
                Phase = T("1/5 Référence (stock)", "1/5 Baseline (stock)");
                Apply(0, 0);
                if (!MeasureStep(BaseSec) || Quit) { Interrupted = Quit; return; }
                var b = Cur;
                double fh0 = Med(b.Clk), w0 = Med(b.Pwr);
                F = Floor15(fh0);
                Event(T("Référence : ", "Baseline: ") + Info(b));
                Event(T("Fréquence cible = fréquence stock en charge : ", "Target clock = stock loaded clock: ") + F + " MHz");
                if (F < 300) { Event(T("Fréquence en charge trop basse pour un undervolt.", "Loaded clock too low for an undervolt.")); return; }

                Phase = T("2/5 Verrouillage à " + F + " MHz", "2/5 Locking at " + F + " MHz");
                try { Apply(0, F); }
                catch (CapException ex) { Event(ex.Message + T(" : undervolt automatique impossible sur ce PC.", ": automatic undervolt impossible on this PC.")); return; }
                if (!MeasureStep(StepSec) || Quit) { Interrupted = Quit; return; }
                if (Med(Cur.LClk) > F + 30)
                {
                    Event(T("Le verrouillage de fréquence n'a pas d'effet : undervolt automatique impossible.", "The clock lock has no effect: automatic undervolt impossible."));
                    return;
                }
                Event(T("Verrouillé : ", "Locked: ") + Info(Cur));

                Phase = T("3/5 Undervolt (+" + OcStep + " par palier)", "3/5 Undervolting (+" + OcStep + " per step)");
                int lastGood = 0, firstBad = int.MaxValue;
                int maxOff = Math.Min(OffMax, MaxOffset);
                for (int x = OcStep; x <= maxOff && !Quit; x += OcStep)
                {
                    Apply(x, F);
                    bool ok = MeasureStep(StepSec);
                    if (Quit) break;
                    Event(Sign(x) + " @ " + F + " MHz : " + Info(FindCfg(x, F)));
                    if (!ok || !StepOk(FindCfg(x, F))) { firstBad = x; break; }
                    lastGood = x;
                    if (Stock != null && Volt(x, F) <= Stock[0].V)
                    {
                        Event(T("Tension minimale de la courbe atteinte.", "Lowest voltage of the curve reached."));
                        break;
                    }
                }
                if (Quit) { Interrupted = true; return; }
                if (firstBad != int.MaxValue && lastGood + Fine < firstBad)
                {
                    int x = lastGood + Fine;
                    Apply(x, F);
                    bool ok = MeasureStep(FineSec);
                    if (Quit) { Interrupted = true; return; }
                    Event(T("Affinage ", "Fine ") + Sign(x) + " : " + Info(FindCfg(x, F)));
                    if (ok && StepOk(FindCfg(x, F))) lastGood = x;
                }

                Phase = T("4/5 Confirmation de l'undervolt", "4/5 Confirming the undervolt");
                for (int attempt = 0; attempt < 3 && lastGood > 0 && !Quit; attempt++)
                {
                    Apply(lastGood, F);
                    bool ok = MeasureStep(UvConfirmSec);
                    if (Quit) break;
                    if (ok && StepOk(FindCfg(lastGood, F))) { Event(T("Confirmé : ", "Confirmed: ") + Sign(lastGood) + " @ " + F + " MHz"); break; }
                    Event(T("La confirmation à ", "Confirmation at ") + Sign(lastGood) + T(" a échoué, on redescend.", " failed, stepping down."));
                    lastGood = Math.Max(0, lastGood - Fine);
                }
                if (Quit) { Interrupted = true; return; }
                xuv = lastGood;
                if (xuv <= 0) { Event(T("Aucun undervolt stable trouvé.", "No stable undervolt found.")); return; }

                Phase = T("5/5 Plus de perf à conso égale", "5/5 More performance at the same power");
                capPerf = F;
                // On repart 30 sous la limite : à la limite exacte, monter la fréquence échoue tout de suite.
                xperf = Math.Max(0, xuv - 30);
                int maxCap = (Stock != null ? (int)Stock.Max(p => p.F) : (int)Nv.MaxGpuClock()) + xperf;
                for (int c = F + CapStep; c <= maxCap && !Quit; c += CapStep)
                {
                    Apply(xperf, c);
                    bool ok = MeasureStep(StepSec);
                    if (Quit) break;
                    var cf = FindCfg(xperf, c);
                    Event(T("Plafond ", "Cap ") + c + " MHz : " + Info(cf));
                    if (!ok || !StepOk(cf)) break;
                    if (Med(cf.Clk) < c - 30) { Event(T("Limité par la puissance en charge : plus de gain possible.", "Power-limited under load: no more gain possible.")); break; }
                    capPerf = c;
                    if (Med(cf.Pwr) >= w0 - 0.5) { Event(T("Conso stock atteinte.", "Stock power reached.")); break; }
                }
                if (capPerf > F && !Quit)
                {
                    Apply(xperf, capPerf);
                    bool ok = MeasureStep(UvConfirmSec);
                    if (!Quit)
                    {
                        if (ok && StepOk(FindCfg(xperf, capPerf))) Event(T("Confirmé : ", "Confirmed: ") + capPerf + " MHz " + Sign(xperf));
                        else { Event(T("Confirmation ratée, plafond réduit.", "Confirmation failed, cap lowered.")); capPerf = Math.Max(F, capPerf - CapStep); }
                    }
                }
                if (Quit) Interrupted = true;
            }
            finally
            {
                Phase = Interrupted ? T("Interrompu", "Interrupted") : T("Terminé", "Done");
                Restore();
                if (!Interrupted && xuv > 0)
                {
                    int xm = Math.Max(0, xuv - 30);
                    Results.Add(new Result { Off = xm, Cap = F, Tested = FindCfg(xuv, F),
                        Label = string.Format(T("UV économie : {0} MHz @ ~{1} (offset {2}, marge -30)", "UV eco: {0} MHz @ ~{1} (offset {2}, -30 margin)"),
                                              F, VoltText(Volt(xm, F)), Sign(xm)) + MemText() });
                    if (capPerf > F)
                        Results.Add(new Result { Off = xperf, Cap = capPerf, Tested = FindCfg(xperf, capPerf),
                            Label = string.Format(T("UV + OC : {0} MHz @ ~{1} (offset {2}, marge -30)", "UV + OC: {0} MHz @ ~{1} (offset {2}, -30 margin)"),
                                                  capPerf, VoltText(Volt(xperf, capPerf)), Sign(xperf)) + MemText() });
                }
                Render();
            }
        }

        // ===================================================================== manuel
        static void RunManual()
        {
            Cur = GetCfg(CurOff, CurCap);
            Settle = 3;
            var cycle = Stopwatch.StartNew();
            var run = Stopwatch.StartNew();
            while (!Quit)
            {
                HandleKeys();
                if (DurationSec > 0 && run.Elapsed.TotalSeconds >= DurationSec) Quit = true;
                if (Quit) break;
                if (ReadOnly)
                {
                    int o, mn, mx;
                    if (Nv.GetOffset(Nv.CLK_GRAPHICS, out o, out mn, out mx) == 0 && o != CurOff) { CurOff = o; Cur = GetCfg(o, 0); Settle = 3; }
                }
                bool light = cycle.Elapsed.TotalSeconds % 12.0 >= (Settings.Gaming ? 4.0 : 8.0);
                if (light != LightPhase) { LightPhase = light; Settle = Math.Max(Settle, 2); }
                try { Record(light ? LightSample() : DoSample(false), light); }
                catch (CudaException ex) { OnCrash(ex); Cur = GetCfg(CurOff, CurCap); }
                Render();
            }
            if (!ReadOnly) Restore();

            // candidats : réglage actuel, meilleure perf stable, meilleure efficacité stable
            var rows = Analyze().Where(r => r.Enough && r.Stable).ToList();
            var add = new List<Row>();
            var cur = rows.FirstOrDefault(r => r.C.Off == CurOff && r.C.Cap == CurCap);
            var bestPerf = rows.OrderByDescending(r => r.Perf).FirstOrDefault();
            var bestEff = rows.OrderByDescending(r => r.Eff).FirstOrDefault();
            if (cur != null) add.Add(cur);
            if (bestPerf != null && !add.Contains(bestPerf)) add.Add(bestPerf);
            if (bestEff != null && !add.Contains(bestEff)) add.Add(bestEff);
            foreach (var r in add)
            {
                string what = r == cur ? T("Réglage actuel", "Current setting") : r == bestPerf ? T("Meilleure perf stable", "Best stable performance") : T("Meilleure efficacité (perf/W)", "Best efficiency (perf/W)");
                Results.Add(new Result { Off = r.C.Off, Cap = r.C.Cap, Tested = r.C,
                    Label = what + " : offset " + Sign(r.C.Off) + CapText(r.C.Cap) + string.Format(CultureInfo.InvariantCulture, " ({0:F2} TFLOPS, {1:F1} W)", r.Perf, r.Pwr) });
            }
        }

        static void ManualApply(int off, int cap)
        {
            if (ReadOnly) { Message = T("Lecture seule (pas de droits admin) : change les réglages dans Afterburner.", "Read-only (no admin rights): change settings in Afterburner."); return; }
            off = Math.Max(OffMin, Math.Min(OffMax, off));
            if (cap < 0) cap = 0;
            try { Apply(off, cap); Message = ""; }
            catch (Exception ex) { Message = ex.Message; }
        }

        static void HandleKeys()
        {
            try
            {
                while (Console.KeyAvailable)
                {
                    var k = Console.ReadKey(true).Key;
                    if (k == ConsoleKey.Q || k == ConsoleKey.Escape) { Quit = true; continue; }
                    if (RunMode != Mode.Manual) continue;
                    int baseCap = CurCap > 0 ? CurCap : Floor15(LastHeavyClk > 0 ? LastHeavyClk : Nv.GpuClock());
                    switch (k)
                    {
                        case ConsoleKey.UpArrow: ManualApply(CurOff + 15, CurCap); break;
                        case ConsoleKey.DownArrow: ManualApply(CurOff - 15, CurCap); break;
                        case ConsoleKey.PageUp: ManualApply(CurOff + 60, CurCap); break;
                        case ConsoleKey.PageDown: ManualApply(CurOff - 60, CurCap); break;
                        case ConsoleKey.RightArrow: ManualApply(CurOff, CurCap > 0 ? CurCap + 15 : baseCap); break;
                        case ConsoleKey.LeftArrow: ManualApply(CurOff, CurCap > 0 ? CurCap - 15 : baseCap); break;
                        case ConsoleKey.C:
                        case ConsoleKey.Backspace: ManualApply(CurOff, 0); break;
                        case ConsoleKey.R: Cfgs.Clear(); Cur = GetCfg(CurOff, CurCap); Settle = 3; Message = T("Stats remises à zéro.", "Stats reset."); break;
                    }
                }
            }
            catch (InvalidOperationException) { }
        }

        // ===================================================================== analyse & affichage
        static List<Row> Analyze()
        {
            var rows = new List<Row>();
            var baseC = Cfgs.FirstOrDefault(c => c.Off == 0 && c.Cap == 0 && c.Perf.Count > 0) ?? Cfgs.FirstOrDefault(c => c.Perf.Count > 0);
            double bp = baseC != null ? Med(baseC.Perf) : 0, bw = baseC != null ? Med(baseC.Pwr) : 0;
            foreach (var c in Cfgs)
            {
                var r = new Row { C = c };
                r.Perf = Med(c.Perf); r.Clk = Med(c.Clk); r.Pwr = Med(c.Pwr); r.LClk = Med(c.LClk);
                r.Volt = Volt(c.Off, r.Clk); r.LVolt = Volt(c.Off, r.LClk);
                if (bp > 0 && r.Perf > 0) r.DPerf = (r.Perf / bp - 1) * 100;
                if (bw > 0 && r.Pwr > 0) r.DPwr = (r.Pwr / bw - 1) * 100;
                r.Eff = r.Pwr > 0 ? r.Perf * 1000 / r.Pwr : 0;
                r.Enough = c.Perf.Count >= MinHeavy && c.LClk.Count >= MinLight;
                r.Stable = StepOk(c);
                // Perf par MHz : constante pour ce kernel. Si elle chute, un autre programme utilisait le GPU.
                r.PerfPerMhz = r.Clk > 0 ? r.Perf / r.Clk : 0;
                rows.Add(r);
            }
            double bestPpm = rows.Count > 0 ? rows.Max(x => x.PerfPerMhz) : 0;
            foreach (var r in rows)
            {
                var c = r.C;
                r.Disturbed = r.Enough && bestPpm > 0 && r.PerfPerMhz < bestPpm * 0.9;
                if (c.Crashed) { r.Verdict = T("PLANTAGE DRIVER", "DRIVER CRASH"); r.Color = ConsoleColor.Red; }
                else if (c.Errors > 0) { r.Verdict = T("ERREURS DE CALCUL (", "COMPUTE ERRORS (") + c.Errors + ")"; r.Color = ConsoleColor.Red; }
                else if (!r.Enough) { r.Verdict = T("mesure en cours", "measuring") + " " + c.Perf.Count + "/" + MinHeavy; r.Color = ConsoleColor.DarkGray; }
                else if (r.Disturbed) { r.Verdict = T("stable, MESURE FAUSSÉE (autre charge GPU ?)", "stable, MEASUREMENT SKEWED (other GPU load?)"); r.Color = ConsoleColor.Yellow; }
                else { r.Verdict = T("stable (test court)", "stable (short test)"); r.Color = ConsoleColor.Green; }
            }
            return rows;
        }

        const string RowFmt = "{0}{1,6}  {2,6}  {3,9:F0}  {4,9:F0}  {5,8}  {6,7:F2}  {7,7}  {8,7:F1}  {9,7}  {10,7:F0}  {11,4}  {12}";

        static List<string> TableLines(List<Row> rows, out List<ConsoleColor> colors)
        {
            var lines = new List<string>();
            colors = new List<ConsoleColor>();
            lines.Add(string.Format("{0,7}  {1,6}  {2,9}  {3,9}  {4,8}  {5,7}  {6,7}  {7,7}  {8,7}  {9,7}  {10,4}  {11}",
                "Offset", T("Max", "Cap"), T("MHz charge", "MHz load"), Settings.Gaming ? T("MHz jeu", "MHz game") : T("MHz léger", "MHz light"), T("~Tension", "~Voltage"),
                "TFLOPS", "Δperf", T("Conso W", "Power W"), T("Δconso", "Δpower"), "GFLOP/W", "°C", "Verdict"));
            colors.Add(ConsoleColor.White);
            foreach (var r in rows)
            {
                string mark = r.C == Cur ? ">" : " ";
                lines.Add(string.Format(CultureInfo.InvariantCulture, RowFmt,
                    mark, Sign(r.C.Off), r.C.Cap > 0 ? r.C.Cap.ToString() : "—", r.Clk, r.LClk, VoltText(r.Volt).Replace(" mV", ""),
                    r.Perf, Pct(r.DPerf), r.Pwr, Pct(r.DPwr), r.Eff, r.C.MaxTemp, r.Verdict));
                colors.Add(r.Color);
            }
            return lines;
        }

        static void Render()
        {
            var rows = Analyze();
            string mode = RunMode == Mode.AutoOC ? "AUTO OVERCLOCK" : RunMode == Mode.AutoUV ? "AUTO UNDERVOLT" : T("MANUEL", "MANUAL") + (ReadOnly ? T(" (lecture seule)", " (read-only)") : "");
            Con.L("GpuOC — " + GpuName + "  |  " + SmCount + " SM  |  " + mode + "  |  " + Settings.ModeName +
                  (UseMem ? "  |  VRAM " + Sign(ChainMem) : ""), ConsoleColor.Cyan);
            Con.L(new string('─', 118), ConsoleColor.DarkCyan);
            if (RunMode != Mode.Manual)
            {
                Con.L(string.Format(T("Étape : {0}    écoulé : {1}", "Step: {0}    elapsed: {1}"), Phase,
                    ((int)AutoTimer.Elapsed.TotalMinutes).ToString("00") + ":" + AutoTimer.Elapsed.Seconds.ToString("00")), ConsoleColor.Yellow);
                Con.L(T("Ne lance rien d'autre (jeu, vidéo, navigateur) : ça fausse les mesures. Tu peux réduire la fenêtre. [Q] = arrêter et restaurer.",
                        "Don't start anything else (game, video, browser): it skews the results. You can minimize this window. [Q] = stop and restore."), ConsoleColor.Yellow);
                if (Settings.Gaming)
                    Con.L(T("Chaque palier : charge lourde (mesure), puis charge jeu (rafales variables, creux, pics, copies VRAM).",
                            "Each step: heavy load (measurement), then game-like load (variable bursts, idle gaps, spikes, VRAM copies)."), ConsoleColor.DarkGray);
            }
            else
            {
                Con.L(T("[↑/↓] offset ±15  [PgUp/PgDn] ±60  [→/←] fréquence max ±15  [C] sans fréquence max  [R] reset stats  [Q] quitter",
                        "[↑/↓] offset ±15  [PgUp/PgDn] ±60  [→/←] max clock ±15  [C] no max clock  [R] reset stats  [Q] quit"), ConsoleColor.Yellow);
                Con.L(T("Overclock : monte l'offset sans fréquence max.  Undervolt : fixe une fréquence max (→) puis monte l'offset.",
                        "Overclock: raise the offset with no max clock.  Undervolt: set a max clock (→) then raise the offset."));
            }
            if (RestoreWarning.Length > 0) Con.L(RestoreWarning, ConsoleColor.Red);
            if (Message.Length > 0) Con.L(Message, ConsoleColor.Yellow);
            Con.L("");
            Con.L(string.Format(CultureInfo.InvariantCulture,
                T("Core : {0} MHz   Mémoire : {1} MHz   {2}°C   {3:F1} W / limite {4:F0} W   P{5}   Limité par : {6}",
                  "Core: {0} MHz   Memory: {1} MHz   {2}°C   {3:F1} W / limit {4:F0} W   P{5}   Limited by: {6}"),
                Nv.GpuClock(), Nv.MemClock(), Nv.Temp(), Nv.PowerW(), Nv.PowerLimitW(), Nv.PState(), Nv.LimitersText()), ConsoleColor.White);
            Con.L(string.Format(CultureInfo.InvariantCulture,
                T("Réglage : offset {0}   fréquence max {1}   ~tension {2}   charge {3} : {4:F2} TFLOPS",
                  "Setting: offset {0}   max clock {1}   ~voltage {2}   {3} load: {4:F2} TFLOPS"),
                Sign(CurOff), CurCap > 0 ? CurCap + " MHz" : "—", VoltText(Volt(CurOff, Last.Clk)),
                LightPhase ? (Settings.Gaming ? T("jeu", "game") : T("légère", "light")) : T("lourde", "heavy"), Last.Tflops), ConsoleColor.White);
            Con.L(T("Erreurs de calcul (total) : ", "Compute errors (total): ") + TotalErrors +
                  (TotalMemErrors > 0 ? T(" (dont VRAM : ", " (VRAM: ") + TotalMemErrors + ")" : "") + (Stock == null ? T("    (courbe Afterburner introuvable : tension non estimée)", "    (Afterburner curve not found: voltage not estimated)") : ""),
                TotalErrors > 0 ? ConsoleColor.Red : ConsoleColor.Gray);
            Con.L("");
            List<ConsoleColor> colors;
            var tl = TableLines(rows, out colors);
            int skip = Math.Max(0, tl.Count - 1 - 14);   // garde l'affichage compact
            Con.L(tl[0], colors[0]);
            for (int i = 1 + skip; i < tl.Count; i++) Con.L(tl[i], colors[i]);
            Con.L("");
            if (Events.Count > 0)
            {
                Con.L(T("Journal :", "Log:"), ConsoleColor.White);
                foreach (var e in Events.Skip(Math.Max(0, Events.Count - 7)))
                    Con.L("  " + e, e.Contains("PLANTAGE") || e.Contains("CRASH") || e.Contains("ERREURS") || e.Contains("ERRORS") ? ConsoleColor.Red : ConsoleColor.Gray);
            }
            Con.Flush();
        }

        static void PrintSummary()
        {
            try { Console.CursorVisible = true; } catch { }
            var rows = Analyze();
            var sb = new StringBuilder();
            sb.AppendLine(T("GpuOC — résultats", "GpuOC — results") + " — " + GpuName + " — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine(T("Mode d'OC : ", "OC mode: ") + Settings.ModeName + (UseMem ? T("   |   VRAM appliquée pendant le test : offset driver ", "   |   VRAM applied during the test: driver offset ") + Sign(ChainMem) : ""));
            if (Settings.Gaming)
                sb.AppendLine(T("Charge = tous les SM ; jeu = rafales variables façon jeu/benchmark (creux, pics, copies VRAM), fréquence crête. Médianes par réglage.",
                                "Load = all SMs; game = game/benchmark-like variable bursts (idle gaps, spikes, VRAM copies), peak clock. Medians per setting."));
            else
                sb.AppendLine(T("Charge = tous les SM (limitée par la puissance) ; léger = 1/4 des SM (boost max). Médianes par réglage.",
                                "Load = all SMs (power-limited); light = 1/4 of the SMs (max boost). Medians per setting."));
            sb.AppendLine();
            List<ConsoleColor> colors;
            foreach (var l in TableLines(rows, out colors)) sb.AppendLine(l);
            sb.AppendLine();

            var baseRow = rows.FirstOrDefault(r => r.C.Off == 0 && r.C.Cap == 0);
            if (Interrupted) sb.AppendLine(T("Test INTERROMPU avant la fin.", "Test INTERRUPTED before the end."));
            foreach (var res in Results)
            {
                sb.AppendLine(">>> " + res.Label);
                var tr = rows.FirstOrDefault(r => r.C == res.Tested);
                if (tr != null && baseRow != null && tr != baseRow)
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        T("    vs stock : perf {0}, conso {1} ({2:F1} W -> {3:F1} W), temp max {4}°C -> {5}°C, tension en charge ~{6} -> ~{7}",
                          "    vs stock: perf {0}, power {1} ({2:F1} W -> {3:F1} W), max temp {4}°C -> {5}°C, loaded voltage ~{6} -> ~{7}"),
                        Pct(tr.DPerf), Pct(tr.DPwr), baseRow.Pwr, tr.Pwr, baseRow.C.MaxTemp, tr.C.MaxTemp, VoltText(baseRow.Volt), VoltText(tr.Volt)));
                if (tr != null && baseRow != null && (tr.Disturbed || baseRow.Disturbed) && baseRow.Clk > 0)
                    sb.AppendLine(T("    !!! Mesure de référence faussée par une autre charge GPU : le vrai gain ≈ gain de fréquence ",
                                    "    !!! Baseline skewed by another GPU load: the real gain ≈ clock gain ") + Pct((tr.Clk / baseRow.Clk - 1) * 100) +
                                  T(" (perf et conso ci-dessus non fiables).", " (perf and power above are unreliable)."));
            }
            if (Results.Count == 0 && RunMode != Mode.Manual && !Interrupted)
                sb.AppendLine(T(">>> Aucun réglage stable trouvé au-dessus du stock.", ">>> No stable setting found above stock."));
            if (Results.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(T("Important : ce test est court. Joue 1 à 2 h avant de considérer un réglage comme stable ;",
                                "Important: this test is short. Play for 1-2 h before calling a setting stable;"));
                sb.AppendLine(T("en cas de crash en jeu, baisse l'offset de 15 à 30 MHz.", "if a game crashes, lower the offset by 15-30 MHz."));
                if (!Settings.Gaming)
                    sb.AppendLine(T("Mode Stress test : charge constante uniquement. Le réglage peut planter dans un jeu ou un benchmark à charge variable (Time Spy) : utilise le mode Standard pour jouer.",
                                    "Stress test mode: constant load only. The setting may crash in a game or a variable-load benchmark (Time Spy): use Standard mode for gaming."));
            }
            if (TotalMemErrors > 0)
                sb.AppendLine(T("!!! Copies VRAM corrompues pendant la charge jeu (" + TotalMemErrors + " mots) : l'OC mémoire est trop haut pour ce test combiné.",
                                "!!! Corrupted VRAM copies during the game load (" + TotalMemErrors + " words): the memory OC is too high for this combined test."));
            sb.AppendLine(Touched ? T("!!! Réglages d'origine NON restaurés : redémarre le PC.", "!!! Original settings NOT restored: reboot the PC.")
                                  : T("Réglages d'origine restaurés (offset ", "Original settings restored (offset ") + Sign(OrigOffset) + T(", sans verrouillage).", ", no clock lock)."));
            if (Events.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(T("Journal :", "Log:"));
                foreach (var e in Events) sb.AppendLine("  " + e);
            }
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

        // ===================================================================== sauvegarde Afterburner
        static Dictionary<string, string> CurveKeys(int off, int cap)
        {
            if (Stock != null && CurveTemplate != null)
            {
                var pts = VfCurve.Make(Stock, off, cap);
                return new Dictionary<string, string>
                {
                    { "CoreClkBoost", "0" },
                    { "VFCurve", VfCurve.ToHex(VfCurve.Build(CurveTemplate, pts)) }
                };
            }
            if (cap == 0)
                return new Dictionary<string, string> { { "CoreClkBoost", (off * 1000).ToString(CultureInfo.InvariantCulture) }, { "VFCurve", "" } };
            return null;
        }

        static void OfferSave()
        {
            if (NoPause || Interrupted || Results.Count == 0) return;
            var cands = new List<AbCandidate>();
            foreach (var res in Results)
            {
                var keys = CurveKeys(res.Off, res.Cap);
                if (keys == null) continue;
                var r = res;
                // Full auto : le même profil porte aussi l'OC VRAM (avec la vérification d'unité de VramOC).
                AbCandidate mc = UseMem ? VramOC.Program.MemCandidate(ChainMem, "") : null;
                if (mc != null) foreach (var kv in mc.Keys) keys[kv.Key] = kv.Value;
                cands.Add(new AbCandidate
                {
                    Label = res.Label, Keys = keys,
                    Verify = s => (mc != null ? mc.Verify(s) + "\n" : "") + VerifyApplied(r)
                });
            }
            if (cands.Count == 0)
            {
                Con.Say(T("Courbe stock introuvable dans Afterburner : impossible d'écrire un undervolt automatiquement.",
                          "Stock curve not found in Afterburner: cannot write an undervolt automatically."), ConsoleColor.Yellow);
                return;
            }
            Afterburner.SaveFlow(cands, PciBus, AppDomain.CurrentDomain.BaseDirectory);
        }

        // Après application par Afterburner : courte mesure pour vérifier que les fréquences collent au test.
        static string VerifyApplied(Result r)
        {
            try
            {
                var heavy = new List<double>(); var light = new List<double>(); var pwr = new List<double>();
                long errs = 0;
                for (int i = 0; i < 40; i++)
                {
                    bool l = i >= 24;
                    var s = l ? LightSample() : DoSample(false);
                    errs += s.Errors;
                    if (i % 24 < 3) continue;
                    if (l) light.Add(s.Clk); else { heavy.Add(s.Clk); pwr.Add(s.Pwr); }
                }
                double hl = Med(heavy), ll = Med(light);
                double expL = r.Cap > 0 ? r.Cap : (r.Tested != null ? Med(r.Tested.LClk) - (r.Tested.Off - r.Off) : 0);
                string line = string.Format(CultureInfo.InvariantCulture,
                    T("Après application : {0:F0} MHz en charge, {1:F0} MHz en léger (attendu ~{2:F0}), {3:F1} W, {4} erreur(s).",
                      "After applying: {0:F0} MHz loaded, {1:F0} MHz light (expected ~{2:F0}), {3:F1} W, {4} error(s)."),
                    hl, ll, expL, Med(pwr), errs);
                bool ok = expL <= 0 || Math.Abs(ll - expL) <= 45;
                if (errs > 0) return line + T("\n!!! Erreurs de calcul : remets le profil par défaut dans Afterburner.", "\n!!! Compute errors: go back to the default profile in Afterburner.");
                return line + (ok ? T("\nOK : Afterburner applique bien le réglage testé.", "\nOK: Afterburner applies the tested setting.")
                                  : T("\nLes fréquences ne collent pas au test : vérifie la courbe dans Afterburner (Ctrl+F).",
                                      "\nClocks don't match the test: check the curve in Afterburner (Ctrl+F)."));
            }
            catch (Exception ex)
            {
                return T("Vérification impossible : ", "Could not verify: ") + ex.Message;
            }
        }
    }
}
