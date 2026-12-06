// OcApply - applique des offsets NVML (VRAM / core) et peut s'installer au démarrage de Windows, sans Afterburner.
// OcApply - applies NVML offsets (VRAM / core) and can install itself at Windows startup, without Afterburner.
//
//   OcApply.exe --mem 1750                 applique maintenant (admin)
//   OcApply.exe --install --mem 1750       applique maintenant + tâche planifiée à l'ouverture de session
//   OcApply.exe --uninstall                supprime la tâche planifiée et remet les offsets à 0
// Compilation : build.bat (OcApply.cs + Common.cs).

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using OcTools;

static class OcApplyProgram
{
    public const string TaskName = "OcTools\\OcApply";
    static string Dir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
    static string LogPath { get { return Path.Combine(Dir, "ocapply_log.txt"); } }
    public static string ConfigPath { get { return Path.Combine(Dir, "ocapply_demarrage.txt"); } }

    static void Log(string s)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s;
        Console.WriteLine(line);
        try { File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
    }

    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Lang.Init(args);
        int? mem = null, core = null, lockClk = null;
        bool install = false, uninstall = false, noApply = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            string v = i + 1 < args.Length ? args[i + 1] : null;
            if (a == "--mem" && v != null) { mem = int.Parse(v, CultureInfo.InvariantCulture); i++; }
            else if (a == "--core" && v != null) { core = int.Parse(v, CultureInfo.InvariantCulture); i++; }
            else if (a == "--lock" && v != null) { lockClk = int.Parse(v, CultureInfo.InvariantCulture); i++; }
            else if (a == "--install") install = true;
            else if (a == "--noapply") noApply = true;   // installe sans appliquer maintenant (ex. une courbe Afterburner est encore active)
            else if (a == "--uninstall") uninstall = true;
            else if (a == "--lang") i++;
        }

        if (!Admin.IsAdmin()) { Log(Lang.T("Droits administrateur requis.", "Administrator rights required.")); return 1; }
        if (InstanceGuard.OtherRunning())
        {
            Log(Lang.T("Un test GpuOC est en cours : rien n'est appliqué (ferme GpuOC d'abord).", "A GpuOC test is running: nothing applied (close GpuOC first)."));
            return 1;
        }

        if (uninstall)
        {
            Run("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F");
            try { File.Delete(ConfigPath); } catch { }
            InitNvml();
            Nv.SetOffset(Nv.CLK_MEM, 0);
            Nv.SetOffset(Nv.CLK_GRAPHICS, 0);
            Nv.ResetGpuLockedClocks();
            Log(Lang.T("Tâche de démarrage supprimée, offsets remis à 0.", "Startup task removed, offsets reset to 0."));
            return 0;
        }
        if (mem == null && core == null && lockClk == null) { Log("Usage: OcApply [--install] [--mem N] [--core N] [--lock MHz] | --uninstall"); return 1; }

        int rc = noApply ? 0 : Apply(mem, core, lockClk);
        if (install)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string targs = (mem != null ? " --mem " + mem : "") + (core != null ? " --core " + core : "") + (lockClk != null ? " --lock " + lockClk : "");
            // Tâche à l'ouverture de session, droits maximaux, 30 s de délai pour laisser le driver se charger.
            int r = Run("schtasks.exe", "/Create /TN \"" + TaskName + "\" /TR \"\\\"" + exe + "\\\"" + targs + "\" /SC ONLOGON /RL HIGHEST /DELAY 0000:30 /F");
            File.WriteAllText(ConfigPath, targs.Trim(), Encoding.UTF8);
            Log(r == 0 ? Lang.T("Installé au démarrage :", "Installed at startup:") + targs
                       : Lang.T("ÉCHEC de création de la tâche planifiée (code ", "FAILED to create the scheduled task (code ") + r + ")");
            if (r != 0) return 1;
        }
        return rc;
    }

    static void InitNvml()
    {
        // Au démarrage de Windows le driver peut ne pas être prêt : on réessaie pendant 2 minutes.
        for (int i = 0; i < 24 && !Nv.Available; i++)
        {
            Nv.Init(null, 0);
            if (!Nv.Available) Thread.Sleep(5000);
        }
    }

    static int Apply(int? mem, int? core, int? lockClk)
    {
        InitNvml();
        if (!Nv.Available) { Log(Lang.T("NVML indisponible.", "NVML unavailable.")); return 1; }
        int bad = 0;
        if (mem != null)
        {
            int rc = Nv.SetOffset(Nv.CLK_MEM, mem.Value);
            int o, mn, mx; Nv.GetOffset(Nv.CLK_MEM, out o, out mn, out mx);
            Log("VRAM offset " + mem + " -> " + (rc == 0 ? "OK (" + o + ")" : Nv.Err(rc)));
            if (rc != 0) bad++;
        }
        if (core != null)
        {
            int rc = Nv.SetOffset(Nv.CLK_GRAPHICS, core.Value);
            Log("Core offset " + core + " -> " + (rc == 0 ? "OK" : Nv.Err(rc)));
            if (rc != 0) bad++;
        }
        if (lockClk != null)
        {
            // Fréquence max verrouillée : avec l'offset core, c'est l'undervolt testé par GpuOC (0 = pas de verrou).
            int rc = lockClk.Value > 0 ? Nv.LockGpuClocks(210, (uint)lockClk.Value) : Nv.ResetGpuLockedClocks();
            Log("Core max clock " + lockClk + " MHz -> " + (rc == 0 ? "OK" : Nv.Err(rc)));
            if (rc != 0) bad++;
        }
        Nv.Shutdown();
        return bad == 0 ? 0 : 1;
    }

    static int Run(string exe, string args)
    {
        var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true });
        p.WaitForExit();
        return p.ExitCode;
    }
}
