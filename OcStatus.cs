// OcStatus - affiche si un OC VRAM / core est actif en ce moment, et ce qu'Afterburner applique au démarrage.
// OcStatus - shows whether a VRAM / core OC is active right now, and what Afterburner applies at startup.
// Lecture seule, pas besoin des droits admin. Compilation : build.bat (OcStatus.cs + Common.cs).

using System;
using System.Text;
using OcTools;

static class OcStatusProgram
{
    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Lang.Init(args);
        bool noPause = Array.Exists(args, a => a.ToLowerInvariant() == "--nopause");

        string bus = null;
        string name = "GPU NVIDIA";
        try
        {
            int dev;
            if (Cu.cuInit(0) == 0 && Cu.cuDeviceGet(out dev, 0) == 0)
            {
                var nb = new byte[256]; if (Cu.cuDeviceGetName(nb, nb.Length, dev) == 0) name = Cu.Str(nb);
                var pb = new byte[64]; if (Cu.cuDeviceGetPCIBusId(pb, pb.Length, dev) == 0) bus = Cu.Str(pb);
            }
        }
        catch (DllNotFoundException) { }

        Nv.Init(bus, 0);
        Con.Say("OcStatus — " + name + " — " + DateTime.Now.ToString("HH:mm:ss"), ConsoleColor.Cyan);
        Console.WriteLine(new string('─', 70));
        Status.Print(bus != null ? Afterburner.PciBusFromId(bus) : 1);
        uint mem = Nv.MemClock(), core = Nv.GpuClock();
        Console.WriteLine(new string('─', 70));
        Console.WriteLine(Lang.T("Fréquences actuelles : core ", "Current clocks: core ") + core + " MHz, " +
                          Lang.T("mémoire ", "memory ") + mem + " MHz (P" + Nv.PState() + ")");
        Con.Say(Lang.T("(au repos la carte baisse ses fréquences : c'est l'offset qui dit si l'OC est actif)",
                       "(at idle the card lowers its clocks: the offset tells whether the OC is active)"), ConsoleColor.DarkGray);
        Nv.Shutdown();
        Con.Pause(noPause);
        return 0;
    }
}
