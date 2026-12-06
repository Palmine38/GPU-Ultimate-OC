// GpuOC - programme unique : overclock VRAM + overclock / undervolt du core NVIDIA, avec sauvegarde dans MSI Afterburner.
// GpuOC - single program: NVIDIA VRAM overclock + core overclock / undervolt, saved to MSI Afterburner.
//
// Ce fichier est le lanceur : menu, réglages (mode d'OC, langue), droits admin, garde-fou "une seule instance",
// puis il appelle les modules VramOC.cs (mémoire) et GpuOC.cs (core). Le "Full auto" enchaîne les deux :
// la VRAM d'abord, puis le core testé AVEC l'OC VRAM appliqué, et un seul profil Afterburner pour les deux.
// Compilation : build.bat (Main.cs + GpuOC.cs + VramOC.cs + Common.cs).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace OcTools
{
    enum RunKind { None, FullOC, FullUV, CoreOC, CoreUV, CoreManual, VramAuto, VramManual }

    static class Launcher
    {
        static string T(string fr, string en) { return Lang.T(fr, en); }

        static readonly Dictionary<string, RunKind> Flags = new Dictionary<string, RunKind>
        {
            { "--full-oc", RunKind.FullOC }, { "--full-uv", RunKind.FullUV },
            { "--auto-oc", RunKind.CoreOC }, { "--auto-uv", RunKind.CoreUV },
            { "--manual", RunKind.CoreManual }, { "--manuel", RunKind.CoreManual },
            { "--vram-auto", RunKind.VramAuto }, { "--vram-manual", RunKind.VramManual }
        };

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Lang.Init(args);
            Con.DisableQuickEdit();
            Con.Maximize();

            RunKind kind = RunKind.None;
            bool noPause = false, noElevate = false;
            int device = 0;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                RunKind k;
                if (Flags.TryGetValue(a, out k)) kind = k;
                else if (a == "--nopause") noPause = true;
                else if (a == "--noelevate") noElevate = true;
                else if (a == "--device" && i + 1 < args.Length) int.TryParse(args[i + 1], out device);
                else if (a == "-h" || a == "--help" || a == "/?") { Help(); return 0; }
            }

            // Garde-fou : un test tourne déjà dans une autre fenêtre.
            if (InstanceGuard.OtherRunning()) { InstanceGuard.SayAlreadyRunning(); Con.Pause(noPause); return 1; }

            if (kind == RunKind.None)
            {
                if (Console.IsInputRedirected) { Help(); return 1; }
                kind = Menu(device);
                if (kind == RunKind.None) return 0;
            }

            // Tout sauf la VRAM manuelle change des fréquences : droits admin (relance élevée avec le mode choisi).
            if (kind != RunKind.VramManual && !Admin.IsAdmin() && !noElevate)
            {
                if (InstanceGuard.OtherRunning()) { InstanceGuard.SayAlreadyRunning(); Con.Pause(noPause); return 1; }
                var pass = StripLauncherArgs(args);
                pass.Add(Flags.First(f => f.Value == kind).Key);
                if (Admin.RelaunchElevated(pass)) return 0;
                Con.Say(T("GpuOC a besoin des droits administrateur pour changer les fréquences, et la demande a été refusée.",
                          "GpuOC needs administrator rights to change clocks, and the request was refused."), ConsoleColor.Red);
                Con.Pause(noPause);
                return 1;
            }

            if (kind != RunKind.VramManual && !BeforeTest(noPause)) return 0;
            if (!InstanceGuard.Acquire()) { InstanceGuard.SayAlreadyRunning(); Con.Pause(noPause); return 1; }
            // Tests qui changent les fréquences : les réglages d'Afterburner sont désappliqués avant, réappliqués après.
            // (La VRAM manuelle se règle justement dans Afterburner : on n'y touche pas.)
            bool neutral = kind != RunKind.VramManual && Admin.IsAdmin();
            SetConsoleCtrlHandler(CtrlHandler, true);
            int rc = 1;
            try
            {
                Steps.Reset();
                if (neutral) AbNeutral.Begin(device);
                Steps.Mark("Test : début / start (" + kind + ")");
                rc = Dispatch(kind, args);
            }
            finally
            {
                if (neutral) AbNeutral.End();
                InstanceGuard.Release();
            }
            Con.Pause(noPause);
            return rc;
        }

        // Fenêtre fermée en plein test : les modules restaurent leurs offsets, ici on relance Afterburner.
        delegate bool ConsoleCtrlDelegate(int ctrlType);
        [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate h, bool add);
        static readonly ConsoleCtrlDelegate CtrlHandler = OnConsoleCtrl;
        static bool OnConsoleCtrl(int type)
        {
            if (type >= 2) AbNeutral.OnClose();
            return false;
        }

        // Les modules ne font pas de pause finale : le lanceur réapplique d'abord les réglages, puis fait la pause.
        static int Dispatch(RunKind kind, string[] args)
        {
            switch (kind)
            {
                case RunKind.FullOC: return FullAuto(args, GpuOC.Program.Mode.AutoOC);
                case RunKind.FullUV: return FullAuto(args, GpuOC.Program.Mode.AutoUV);
                case RunKind.CoreOC: return GpuOC.Program.Entry(args, GpuOC.Program.Mode.AutoOC, 0, true);
                case RunKind.CoreUV: return GpuOC.Program.Entry(args, GpuOC.Program.Mode.AutoUV, 0, true);
                case RunKind.CoreManual: return GpuOC.Program.Entry(args, GpuOC.Program.Mode.Manual, 0, true);
                case RunKind.VramAuto: return VramOC.Program.Entry(args, true, false, true);
                case RunKind.VramManual: return VramOC.Program.Entry(args, false, false, true);
            }
            return 1;
        }

        // VRAM auto, puis core auto avec l'OC VRAM "pour jouer" appliqué, puis un seul profil Afterburner.
        static int FullAuto(string[] args, GpuOC.Program.Mode core)
        {
            int rc = VramOC.Program.Entry(args, true, true, true);
            if (rc != 0 || VramOC.Program.WasInterrupted || VramOC.Program.ChainDaily < 0)
            {
                Console.WriteLine();
                Con.Say(T("Full auto arrêté après l'étape VRAM : le test core n'est pas lancé.",
                          "Full auto stopped after the VRAM step: the core test is not started."), ConsoleColor.Yellow);
                return rc != 0 ? rc : 1;
            }
            int mem = VramOC.Program.ChainDaily;
            Console.WriteLine();
            Con.Say(mem > 0
                ? T("Étape VRAM terminée : offset driver +" + mem + " (avec marge). Le core va être testé avec cet OC VRAM appliqué.",
                    "VRAM step done: driver offset +" + mem + " (with margin). The core will be tested with this VRAM OC applied.")
                : T("Étape VRAM terminée : pas de gain stable, la VRAM reste au stock pour le test core.",
                    "VRAM step done: no stable gain, VRAM stays at stock for the core test."), ConsoleColor.Green);
            Console.WriteLine(T("Résultats VRAM enregistrés dans le fichier vramoc_resultat_*.txt.", "VRAM results saved in the vramoc_result_*.txt file."));
            if (!Countdown(10)) { Con.Say(T("Arrêté.", "Stopped."), ConsoleColor.Yellow); return 1; }
            return GpuOC.Program.Entry(args, core, mem, true);
        }

        // Compte à rebours ; false si l'utilisateur appuie sur Q / Échap.
        static bool Countdown(int seconds)
        {
            for (int s = seconds; s > 0; s--)
            {
                Console.Write("\r" + T("Test core dans " + s + " s   ([Q] = arrêter ici)   ", "Core test in " + s + " s   ([Q] = stop here)   "));
                for (int i = 0; i < 10; i++)
                {
                    try
                    {
                        while (Console.KeyAvailable)
                        {
                            var k = Console.ReadKey(true).Key;
                            if (k == ConsoleKey.Q || k == ConsoleKey.Escape) { Console.WriteLine(); return false; }
                        }
                    }
                    catch (InvalidOperationException) { }
                    Thread.Sleep(100);
                }
            }
            Console.WriteLine();
            return true;
        }

        // ---- prérequis, détectés une fois pour le menu
        class Req
        {
            public string Gpu = "?", Driver;
            public int CcMajor = -1, CcMinor;
            public bool Nvidia, Offsets, Afterburner;
            public bool Gen10 { get { return CcMajor >= 6; } }          // Pascal (GTX 10) ou plus récent
            public bool Lock { get { return CcMajor >= 7; } }           // verrouillage de fréquence : Volta/Turing (GTX 16 / RTX 20) et +
            public bool DriverOk
            {
                get
                {
                    int maj;
                    return Driver != null && int.TryParse(Driver.Split('.')[0], out maj) && maj >= 555;
                }
            }
        }
        static Req req;

        static Req Detect(int device)
        {
            var r = new Req();
            try
            {
                int dev;
                if (Cu.cuInit(0) == 0 && Cu.cuDeviceGet(out dev, device) == 0)
                {
                    r.Nvidia = true;
                    var nb = new byte[256];
                    if (Cu.cuDeviceGetName(nb, nb.Length, dev) == 0) r.Gpu = Cu.Str(nb);
                    Cu.cuDeviceGetAttribute(out r.CcMajor, 75, dev);   // CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR
                    Cu.cuDeviceGetAttribute(out r.CcMinor, 76, dev);
                }
            }
            catch { }
            Nv.Init(null, device);
            r.Driver = Nv.DriverVersion();
            int o, mn, mx;
            r.Offsets = Nv.GetOffset(Nv.CLK_GRAPHICS, out o, out mn, out mx) == 0;
            Nv.Shutdown();
            r.Afterburner = Afterburner.Dir != null;
            return r;
        }

        static string Arch(int major, int minor)
        {
            if (major < 0) return "?";
            if (major == 6) return "Pascal";
            if (major == 7) return minor >= 5 ? "Turing" : "Volta";
            if (major == 8) return minor >= 9 ? "Ada" : "Ampere";
            if (major == 9) return "Hopper";
            if (major >= 10) return "Blackwell";
            return "Maxwell";
        }

        // Ligne "Requis : a · b · c" sous une option : verte si tout est bon, sinon rouge avec ce qui manque.
        static void Needs(bool admin, bool lockClk, bool afterburner)
        {
            var need = new List<string>();
            var missing = new List<string>();
            Action<bool, string> add = (okk, s) => { need.Add(s); if (!okk) missing.Add(s); };
            if (lockClk) add(req.Lock, T("GTX 16 / RTX 20 ou +", "GTX 16 / RTX 20 or newer"));
            else if (admin) add(req.Gen10, T("GTX 10 ou +", "GTX 10 or newer"));
            if (admin) add(req.DriverOk && req.Offsets, T("driver 555+", "driver 555+"));
            if (afterburner) add(req.Afterburner, "MSI Afterburner");
            if (admin) need.Add(T("droits admin", "admin rights"));
            string line = T("Requis : ", "Requires: ") + string.Join("  ·  ", need);
            if (missing.Count == 0) Con.Say("         " + line + "   " + T("[OK]", "[OK]"), ConsoleColor.DarkGreen);
            else Con.Say("         " + line + "   " + T("[manque : ", "[missing: ") + string.Join(", ", missing) + "]", ConsoleColor.Red);
        }

        static void ReqSection()
        {
            Section(T("PRÉREQUIS", "REQUIREMENTS"), null);
            Action<bool, string, string> line = (okk, label, val) =>
            {
                Console.ForegroundColor = okk ? ConsoleColor.Green : ConsoleColor.Red;
                Console.Write("    " + (okk ? "[OK]" : "[X] ") + "  ");
                Console.ForegroundColor = ConsoleColor.Gray;
                Console.Write(label.PadRight(18));
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine(val);
                Console.ResetColor();
            };
            line(req.Nvidia && req.Gen10, "GPU", req.Gpu + "  (" + Arch(req.CcMajor, req.CcMinor) + ")" +
                 (req.Nvidia && !req.Gen10 ? T("  -> GTX 10 ou + requise", "  -> GTX 10 or newer required") : ""));
            line(req.DriverOk && req.Offsets, T("Driver NVIDIA", "NVIDIA driver"), (req.Driver ?? "?") +
                 (!req.DriverOk ? T("  -> mets à jour (555 ou +)", "  -> update it (555 or newer)") : ""));
            line(req.Afterburner, "MSI Afterburner", req.Afterburner ? T("installé", "installed")
                                                                     : T("non installé (nécessaire pour enregistrer l'OC)", "not installed (needed to save the OC)"));
        }

        static RunKind Menu(int device)
        {
            if (req == null) req = Detect(device);
            while (true)
            {
                Con.SafeClear();
                Console.WriteLine();
                Con.Say(T("  GpuOC — overclock VRAM + core / undervolt NVIDIA", "  GpuOC — NVIDIA VRAM + core overclock / undervolt"), ConsoleColor.Cyan);
                Rule();
                Nv.Init(null, device);
                foreach (var kv in Status.Lines(1)) Con.Say("  " + kv.Key, kv.Value);
                Nv.Shutdown();
                Console.WriteLine();
                Con.Say(T("  Mode d'OC : ", "  OC mode: ") + Settings.ModeName +
                        (Settings.Gaming ? T("  (charge variable façon jeu/benchmark)", "  (game/benchmark-like variable load)")
                                         : T("  (charge constante : peut être instable en jeu)", "  (constant load: may be unstable in games)")),
                        Settings.Gaming ? ConsoleColor.Green : ConsoleColor.Yellow);

                ReqSection();

                Section(T("FULL AUTO", "FULL AUTO"), T("VRAM puis core, un seul profil Afterburner (recommandé)",
                                                       "VRAM then core, one Afterburner profile (recommended)"));
                Opt('1', T("OC VRAM + OVERCLOCK core", "VRAM OC + core OVERCLOCK"), T("15 à 20 min", "15-20 min"));
                Needs(true, false, true);
                Console.WriteLine();
                Opt('2', T("OC VRAM + UNDERVOLT core", "VRAM OC + core UNDERVOLT"), T("18 à 25 min", "18-25 min"));
                Note(T("moins de conso et de chauffe, puis plus de perf à conso égale",
                       "less power and heat, then more performance at the same power"));
                Needs(true, true, true);

                Section(T("CORE SEUL", "CORE ONLY"), null);
                Opt('3', T("Auto overclock", "Auto overclock"), null);
                Needs(true, false, true);
                Console.WriteLine();
                Opt('4', T("Auto undervolt", "Auto undervolt"), null);
                Needs(true, true, true);
                Console.WriteLine();
                Opt('5', T("Manuel", "Manual"), T("flèches, test en continu", "arrow keys, continuous test"));
                Needs(true, false, true);

                Section(T("VRAM SEULE", "VRAM ONLY"), null);
                Opt('6', T("Auto", "Auto"), null);
                Needs(true, false, true);
                Console.WriteLine();
                Opt('7', T("Manuel", "Manual"), T("tu montes la VRAM dans Afterburner", "you raise the VRAM clock in Afterburner"));
                Needs(false, false, true);

                Console.WriteLine();
                Rule();
                Opt('S', T("Réglages", "Settings"), T("mode d'OC, langue", "OC mode, language"));
                Opt('Q', T("Quitter", "Quit"), null);
                Console.WriteLine();
                Console.Write(T("  Choix : ", "  Choice: "));
                char c = Con.Ask("1234567SQ");
                switch (c)
                {
                    case '1': return RunKind.FullOC;
                    case '2': return RunKind.FullUV;
                    case '3': return RunKind.CoreOC;
                    case '4': return RunKind.CoreUV;
                    case '5': return RunKind.CoreManual;
                    case '6': return RunKind.VramAuto;
                    case '7': return RunKind.VramManual;
                    case 'S': SettingsMenu(); break;
                    case 'Q': return RunKind.None;
                }
            }
        }

        // Consignes avant un test qui mesure : tout ce qui tourne à côté sur le GPU fausse les mesures.
        static bool BeforeTest(bool noPause)
        {
            Con.SafeClear();
            Console.WriteLine();
            Con.Say(T("  AVANT DE COMMENCER", "  BEFORE YOU START"), ConsoleColor.Yellow);
            Con.Say("  " + new string('─', 72), ConsoleColor.DarkGray);
            Console.WriteLine();
            Con.Say(T("  Pendant tout le test, ne lance rien d'autre et laisse le PC tranquille :",
                      "  For the whole test, don't start anything else and leave the PC alone:"), ConsoleColor.White);
            Console.WriteLine(T("    - ferme les jeux, vidéos, streams, le navigateur et les logiciels de capture (OBS...) ;",
                                "    - close games, videos, streams, the browser and capture software (OBS...);"));
            Console.WriteLine(T("    - ne joue pas et ne lance pas de benchmark en même temps ;",
                                "    - don't play or run a benchmark at the same time;"));
            Console.WriteLine(T("    - si tu es sur un PC portable, garde-le branché sur secteur ;",
                                "    - if you're on a laptop, please keep it plugged in;"));
            Console.WriteLine(T("    - ne ferme pas cette fenêtre (Q = arrêter proprement).",
                                "    - don't close this window (Q = stop cleanly)."));
            Console.WriteLine();
            Con.Say(T("  Sinon les mesures sont faussées et l'OC trouvé est trop bas, ou instable.",
                      "  Otherwise the measurements are wrong and the OC found is too low, or unstable."), ConsoleColor.DarkGray);
            Console.WriteLine();
            if (noPause || Console.IsInputRedirected) return true;
            Console.Write(T("  [Entrée] démarrer    [Q] annuler : ", "  [Enter] start    [Q] cancel: "));
            return Con.Ask("\rQ") == '\r';
        }

        // ---- mise en forme des menus
        // Trait collé à ce qui précède (titre), une ligne vide après.
        static void Rule()
        {
            Con.Say("  " + new string('─', 72), ConsoleColor.DarkGray);
            Console.WriteLine();
        }

        static void Section(string title, string sub)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.White;
            Console.Write("  " + title);
            if (sub != null) { Console.ForegroundColor = ConsoleColor.DarkGray; Console.Write("  —  " + sub); }
            Console.WriteLine();
            Console.ResetColor();
        }

        // "    [1]  Libellé ................ note"
        static void Opt(char key, string label, string note)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.Write("    [" + key + "]  ");
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.Write(note == null ? label : label.PadRight(30));
            if (note != null) { Console.ForegroundColor = ConsoleColor.DarkGray; Console.Write(note); }
            Console.WriteLine();
            Console.ResetColor();
        }

        static void Note(string s) { Con.Say("         " + s, ConsoleColor.DarkGray); }

        static void SettingsMenu()
        {
            while (true)
            {
                Con.SafeClear();
                Console.WriteLine();
                Con.Say(T("  Réglages", "  Settings"), ConsoleColor.Cyan);
                Rule();
                Opt('1', T("Mode d'OC : ", "OC mode:  ") + Settings.ModeName, null);
                Note(T("Standard (jeux) : chaque palier alterne charge lourde et charge « jeu » variable",
                       "Standard (gaming): each step mixes heavy load and a variable game-like load"));
                Note(T("(rafales, creux, pics brutaux, copies VRAM), comme Time Spy ou un jeu.",
                       "(bursts, idle gaps, sudden spikes, VRAM copies), like Time Spy or a game."));
                Note(T("Réglage plus sûr pour jouer.", "Safer setting for gaming."));
                Note(T("Stress test : charge constante uniquement (ancien mode, façon FurMark).",
                       "Stress test: constant load only (previous mode, FurMark-like)."));
                Note(T("Trouve un OC plus haut, mais qui peut planter dans un jeu ou un benchmark.",
                       "Finds a higher OC that may crash in a game or a benchmark."));
                Console.WriteLine();
                Opt('2', T("Langue :   Français", "Language: English"), null);
                Console.WriteLine();
                Rule();
                Con.Say(T("  [Entrée]  retour", "  [Enter]   back"), ConsoleColor.Gray);
                Console.WriteLine();
                Console.Write(T("  Choix : ", "  Choice: "));
                char c = Con.Ask("12\r");
                if (c == '1') { Settings.Gaming = !Settings.Gaming; Settings.Save(); }
                else if (c == '2') Lang.Toggle();
                else return;
            }
        }

        // Garde les options des modules (--device, --duree...) mais pas le mode ni la langue/le mode d'OC,
        // que RelaunchElevated rajoute lui-même.
        static List<string> StripLauncherArgs(string[] args)
        {
            var l = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (Flags.ContainsKey(a) || a == "--stress" || a == "--gaming") continue;
                if (a == "--lang" || a == "--ocmode") { i++; continue; }
                l.Add(args[i]);
            }
            return l;
        }

        static void Help()
        {
            Console.WriteLine("GpuOC [--full-oc | --full-uv | --auto-oc | --auto-uv | --manual | --vram-auto | --vram-manual]");
            Console.WriteLine("      [--gaming | --stress] [--lang en|fr] [--device N] [--duree s] [--nopause] [--noelevate]");
            Console.WriteLine("      VRAM: [--size MB] [--sample ms] [--verify s] [--min samples]");
        }
    }
}
