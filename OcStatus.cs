// OcStatus - affiche si un OC VRAM / core est actif en ce moment, et ce qu'Afterburner applique au démarrage.
// OcStatus - shows whether a VRAM / core OC is active right now, and what Afterburner applies at startup.
//
//   OcStatus.exe              fenêtre console : état détaillé + menu (tray, démarrage avec Windows, langue)
//   OcStatus.exe --tray       icône dans la zone de notification, sans fenêtre (c'est ce qui est lancé au démarrage)
//   OcStatus.exe --nopause    affiche l'état et quitte (pour les scripts)
//
// Mode tray : Win32 pur (pas de WinForms, pas de CUDA) pour consommer le moins de RAM possible.
// Icône : moitié gauche = VRAM, moitié droite = core. Vert = OC actif, gris = stock,
// orange = courbe Afterburner probable, rouge = NVML indisponible.
// Lecture seule, pas besoin des droits admin. Compilation : build.bat (OcStatus.cs + Common.cs, /target:winexe).

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using OcTools;

static class OcStatusProgram
{
    const string MutexName = "Local\\OcTools_OcStatusTray";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "OcStatus";
    static string Exe { get { return Process.GetCurrentProcess().MainModule.FileName; } }

    [DllImport("kernel32.dll")] static extern bool AllocConsole();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    [STAThread]
    static int Main(string[] args)
    {
        Lang.Init(args);
        foreach (var a in args)
            if (a.ToLowerInvariant() == "--tray") return Tray.Run();

        // Exe compilé en winexe (pas de fenêtre au démarrage de Windows) : on crée la console ici.
        // --nopause (scripts) écrit dans la console du parent si elle existe.
        bool noPause = Array.Exists(args, a => a.ToLowerInvariant() == "--nopause");
        if (!(noPause && AttachConsole(-1))) AllocConsole();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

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
        int pciBus = bus != null ? Afterburner.PciBusFromId(bus) : 1;
        while (true)
        {
            Con.SafeClear();
            PrintStatus(name, pciBus);
            if (noPause) break;
            bool trayOn = TrayRunning();
            bool auto = AutoStart;
            Console.WriteLine();
            Con.Say(trayOn ? Lang.T("[T] Icône tray : déjà active", "[T] Tray icon: already running")
                           : Lang.T("[T] Mettre dans la zone de notification (tray)", "[T] Put in the notification area (tray)"),
                    trayOn ? ConsoleColor.DarkGray : ConsoleColor.White);
            Con.Say(Lang.T("[D] Démarrer avec Windows : ", "[D] Start with Windows: ") + (auto ? Lang.T("OUI", "YES") : Lang.T("non", "no")),
                    ConsoleColor.White);
            Con.Say(Lang.T("[R] Rafraîchir   [L] English   [Entrée] Quitter", "[R] Refresh   [L] Français   [Enter] Quit"), ConsoleColor.White);
            char c = Con.Ask("TDRL\r");
            if (c == '\r') break;
            if (c == 'L') Lang.Toggle();
            else if (c == 'D') SetAutoStart(!auto);
            else if (c == 'T' && !trayOn)
            {
                StartTray();
                break;
            }
        }
        Nv.Shutdown();
        if (noPause) Con.Pause(true);
        return 0;
    }

    static void PrintStatus(string name, int pciBus)
    {
        Con.Say("OcStatus — " + name + " — " + DateTime.Now.ToString("HH:mm:ss"), ConsoleColor.Cyan);
        Console.WriteLine(new string('─', 70));
        Status.Print(pciBus);
        uint mem = Nv.MemClock(), core = Nv.GpuClock();
        Console.WriteLine(new string('─', 70));
        Console.WriteLine(Lang.T("Fréquences actuelles : core ", "Current clocks: core ") + core + " MHz, " +
                          Lang.T("mémoire ", "memory ") + mem + " MHz (P" + Nv.PState() + ")");
        Con.Say(Lang.T("(au repos la carte baisse ses fréquences : c'est l'offset qui dit si l'OC est actif)",
                       "(at idle the card lowers its clocks: the offset tells whether the OC is active)"), ConsoleColor.DarkGray);
    }

    // ------------------------------------------------------------------ tray / démarrage
    public static bool TrayRunning()
    {
        bool created;
        using (new Mutex(false, MutexName, out created)) { }
        return !created;
    }

    public static Mutex TakeTrayMutex()
    {
        bool created;
        var m = new Mutex(true, MutexName, out created);
        if (created) return m;
        m.Dispose();
        return null;
    }

    public static void StartTray()
    {
        Process.Start(new ProcessStartInfo(Exe, "--tray") { UseShellExecute = false, CreateNoWindow = true });
    }

    public static void OpenDetails()
    {
        Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false });
    }

    public static bool AutoStart
    {
        get
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunValue) != null;
            }
            catch { return false; }
        }
    }

    public static void SetAutoStart(bool on)
    {
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunValue, "\"" + Exe + "\" --tray");
                else k.DeleteValue(RunValue, false);
            }
        }
        catch { }
    }
}

// ====================================================================== icône dans la zone de notification
static class Tray
{
    // ---- Win32
    delegate IntPtr WndProcFn(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint exStyle, string cls, string title, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr fn);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string s);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr m, uint flags, IntPtr id, string text);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(IntPtr m, uint flags, int x, int y, int r, IntPtr h, IntPtr rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref ICONINFO ii);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr sec, uint off);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, byte[] bits);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA d);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(IntPtr name);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);

    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out IntPtr dev);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPciInfo_v3(IntPtr dev, byte[] info);

    const uint WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_TIMER = 0x0113, WM_NULL = 0, WM_APP_TRAY = 0x8001;
    const uint WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    const uint NIIF_INFO = 1, NIIF_WARNING = 2;
    const uint MF_STRING = 0, MF_GRAYED = 1, MF_CHECKED = 8, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 2, TPM_RETURNCMD = 0x100;
    const int ID_DETAILS = 1, ID_AUTOSTART = 2, ID_QUIT = 3;
    const uint PollMs = 5000;           // offsets NVML : appel très léger
    const int AbEvery = 6;              // Afterburner (liste des processus + profil) : toutes les 30 s seulement

    // ---- état
    static WndProcFn wndProc;           // gardé en vie pour le GC
    static IntPtr hwnd, hIcon;
    static uint taskbarCreated;
    static int iconSize = 16;
    static int pciBus = 1;
    static string abProfile;
    static int tick;
    static bool first = true;

    // État lu à chaque passage
    enum Part { Stock, Active, Probable, Unknown, Error }
    static Part memState, coreState;
    static int memOff, coreOff, temp = -1;
    static bool abRunning, abStartupCore, ocApplyStartup;
    static string ocApplyArgs = "";
    static string lastIconKey;

    public static int Run()
    {
        Mutex single = OcStatusProgram.TakeTrayMutex();
        if (single == null) return 0;   // déjà lancé
        try { SetProcessDPIAware(); } catch { }
        iconSize = Math.Max(16, GetSystemMetrics(49 /* SM_CXSMICON */));

        IntPtr inst = GetModuleHandle(IntPtr.Zero);
        wndProc = WndProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = inst,
            lpszClassName = "OcStatusTrayWnd"
        };
        RegisterClassEx(ref wc);
        // Fenêtre cachée (pas « message-only » : elle doit recevoir TaskbarCreated si l'Explorateur redémarre).
        hwnd = CreateWindowEx(0, wc.lpszClassName, "OcStatus", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");

        InitNvml();
        Poll();
        AddIcon();
        SetTimer(hwnd, (IntPtr)1, PollMs, IntPtr.Zero);
        Trim();

        MSG m;
        while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref m); DispatchMessage(ref m); }

        Nv.Shutdown();
        if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        single.ReleaseMutex();
        return 0;
    }

    static void InitNvml()
    {
        Nv.Init(null, 0);
        if (!Nv.Available) return;
        try
        {
            // nvmlPciInfo_t : busIdLegacy[16], domain, bus, device, pciDeviceId, pciSubSystemId, busId[32]
            IntPtr d; var info = new byte[68];
            if (nvmlDeviceGetHandleByIndex_v2(0, out d) == 0 && nvmlDeviceGetPciInfo_v3(d, info) == 0)
                pciBus = BitConverter.ToInt32(info, 20);
        }
        catch { }
    }

    // Rend la mémoire physique inutilisée au système (le tray dort 99,9 % du temps).
    static void Trim()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    static IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            if (msg == WM_TIMER) { Poll(); UpdateIcon(); Trim(); return IntPtr.Zero; }
            if (msg == WM_APP_TRAY)
            {
                uint mouse = (uint)l.ToInt64() & 0xFFFF;
                if (mouse == WM_RBUTTONUP) ShowMenu();
                else if (mouse == WM_LBUTTONDBLCLK) OcStatusProgram.OpenDetails();
                return IntPtr.Zero;
            }
            if (msg == taskbarCreated && taskbarCreated != 0) { lastIconKey = null; AddIcon(); return IntPtr.Zero; }
            if (msg == WM_CLOSE) { DestroyWindow(h); return IntPtr.Zero; }
            if (msg == WM_DESTROY) { RemoveIcon(); PostQuitMessage(0); return IntPtr.Zero; }
        }
        catch { }
        return DefWindowProc(h, msg, w, l);
    }

    // ------------------------------------------------------------------ lecture de l'état
    static void Poll()
    {
        Part oldMem = memState, oldCore = coreState;
        if (!Nv.Available) InitNvml();   // au démarrage de Windows le driver peut ne pas être prêt
        if (!Nv.Available) { memState = coreState = Part.Error; }
        else
        {
            int mn, mx;
            memState = Nv.GetOffset(Nv.CLK_MEM, out memOff, out mn, out mx) != 0 ? Part.Unknown : memOff != 0 ? Part.Active : Part.Stock;
            coreState = Nv.GetOffset(Nv.CLK_GRAPHICS, out coreOff, out mn, out mx) != 0 ? Part.Unknown : coreOff != 0 ? Part.Active : Part.Stock;
            temp = Nv.Temp();
        }

        if (tick++ % AbEvery == 0) PollAfterburner();
        // Pas d'offset global mais Afterburner ouvert avec une courbe core au démarrage : la courbe est sans doute appliquée.
        if (coreState == Part.Stock && abRunning && abStartupCore) coreState = Part.Probable;

        if (!first && (oldMem != memState || oldCore != coreState)) Notify(oldMem, oldCore);
        first = false;
    }

    static void PollAfterburner()
    {
        var procs = Process.GetProcessesByName("MSIAfterburner");
        abRunning = procs.Length > 0;
        foreach (var p in procs) p.Dispose();

        abStartupCore = false;
        try
        {
            if (abProfile == null || !File.Exists(abProfile)) abProfile = Afterburner.FindGpuProfile(pciBus);
            if (abProfile != null)
            {
                var ini = Ini.Load(abProfile);
                abStartupCore = !string.IsNullOrEmpty(ini.Get("Startup", "VFCurve")) || !string.IsNullOrEmpty(ini.Get("Startup", "CoreClkBoost"));
            }
        }
        catch { }

        string cfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocapply_demarrage.txt");
        ocApplyStartup = File.Exists(cfg);
        ocApplyArgs = "";
        if (ocApplyStartup) { try { ocApplyArgs = File.ReadAllText(cfg).Trim(); } catch { } }
    }

    static string Signed(int v) { return (v > 0 ? "+" : "") + v; }

    static string MemText()
    {
        switch (memState)
        {
            case Part.Active: return "VRAM : OC " + Signed(memOff / 2) + " MHz";   // offset driver = débit effectif, fréquence réelle = moitié
            case Part.Stock: return Lang.T("VRAM : stock", "VRAM: stock");
            case Part.Unknown: return Lang.T("VRAM : illisible", "VRAM: unreadable");
            default: return Lang.T("NVML indisponible", "NVML unavailable");
        }
    }

    static string CoreText()
    {
        switch (coreState)
        {
            case Part.Active: return "Core : OC " + Signed(coreOff) + " MHz";
            case Part.Probable: return Lang.T("Core : courbe Afterburner (probable)", "Core: Afterburner curve (likely)");
            case Part.Stock: return Lang.T("Core : stock", "Core: stock");
            case Part.Unknown: return Lang.T("Core : illisible", "Core: unreadable");
            default: return "";
        }
    }

    static string Tip()
    {
        var sb = new StringBuilder("OcStatus");
        if (memState == Part.Error) sb.Append('\n').Append(MemText());
        else
        {
            sb.Append('\n').Append(MemText()).Append('\n').Append(CoreText());
            if (temp >= 0) sb.Append("\nGPU ").Append(temp).Append(" °C");
        }
        string s = sb.ToString();
        return s.Length > 127 ? s.Substring(0, 127) : s;
    }

    static void Notify(Part oldMem, Part oldCore)
    {
        bool lost = (oldMem == Part.Active && memState != Part.Active) || (oldCore == Part.Active && coreState != Part.Active);
        string title = lost ? Lang.T("OC désactivé", "OC turned off")
                     : (memState == Part.Active || coreState == Part.Active) ? Lang.T("OC actif", "OC active")
                     : Lang.T("État GPU changé", "GPU state changed");
        var d = NewData(NIF_INFO);
        d.szInfoTitle = title;
        d.szInfo = MemText() + "\n" + CoreText();
        d.dwInfoFlags = lost ? NIIF_WARNING : NIIF_INFO;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    // ------------------------------------------------------------------ icône
    static NOTIFYICONDATA NewData(uint flags)
    {
        return new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATA)),
            hWnd = hwnd, uID = 1, uFlags = flags, uCallbackMessage = WM_APP_TRAY,
            szTip = "", szInfo = "", szInfoTitle = ""
        };
    }

    static void AddIcon()
    {
        RebuildIcon();
        var d = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        d.hIcon = hIcon; d.szTip = Tip();
        Shell_NotifyIcon(NIM_ADD, ref d);
    }

    static void UpdateIcon()
    {
        bool changed = RebuildIcon();
        var d = NewData(NIF_TIP | (changed ? NIF_ICON : 0));
        d.hIcon = hIcon; d.szTip = Tip();
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    static void RemoveIcon()
    {
        var d = NewData(0);
        Shell_NotifyIcon(NIM_DELETE, ref d);
    }

    // Couleurs 0xRRGGBB
    static uint ColorOf(Part p)
    {
        switch (p)
        {
            case Part.Active: return 0x3CC85A;    // vert
            case Part.Probable: return 0xF0A028;  // orange
            case Part.Unknown: return 0xE6C83C;   // jaune
            case Part.Error: return 0xDC3C3C;     // rouge
            default: return 0x8C8C8C;             // gris
        }
    }

    // Recrée l'icône seulement si les couleurs changent. Renvoie true si changée.
    static bool RebuildIcon()
    {
        string key = memState + "|" + coreState;
        if (key == lastIconKey && hIcon != IntPtr.Zero) return false;
        lastIconKey = key;
        IntPtr old = hIcon;
        hIcon = MakeIcon(ColorOf(memState), ColorOf(coreState));
        if (old != IntPtr.Zero) DestroyIcon(old);
        return true;
    }

    // Disque coupé en deux (gauche = VRAM, droite = core), bord sombre, anticrénelé (4x4 sous-pixels).
    static IntPtr MakeIcon(uint left, uint right)
    {
        int n = iconSize;
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = n, biHeight = -n, biPlanes = 1, biBitCount = 32 };
        IntPtr bits;
        IntPtr color = CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
        IntPtr mask = CreateBitmap(n, n, 1, 1, new byte[((n + 15) / 16) * 2 * n]);
        var px = new int[n * n];
        double c = n / 2.0, r = n / 2.0 - 0.5, border = Math.Max(1.0, n / 14.0), gap = Math.Max(0.5, n / 32.0);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                double a = 0, cr = 0, cg = 0, cb = 0;
                for (int sy = 0; sy < 4; sy++)
                    for (int sx = 0; sx < 4; sx++)
                    {
                        double fx = x + (sx + 0.5) / 4 - c, fy = y + (sy + 0.5) / 4 - c;
                        double d = Math.Sqrt(fx * fx + fy * fy);
                        if (d > r) continue;
                        uint col;
                        if (d > r - border || Math.Abs(fx) < gap) col = 0x202020;   // contour + séparation
                        else col = fx < 0 ? left : right;
                        a += 1; cr += (col >> 16) & 0xFF; cg += (col >> 8) & 0xFF; cb += col & 0xFF;
                    }
                if (a == 0) continue;
                // ARGB prémultiplié
                double al = a / 16.0;
                int A = (int)(al * 255), R = (int)(cr / 16), G = (int)(cg / 16), B = (int)(cb / 16);
                px[y * n + x] = (A << 24) | (R << 16) | (G << 8) | B;
            }
        Marshal.Copy(px, 0, bits, px.Length);
        var ii = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = color };
        IntPtr icon = CreateIconIndirect(ref ii);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    // ------------------------------------------------------------------ menu clic droit
    static void ShowMenu()
    {
        PollAfterburner();   // état Afterburner à jour à l'ouverture du menu
        IntPtr m = CreatePopupMenu();
        AppendMenu(m, MF_STRING | MF_GRAYED, IntPtr.Zero, MemText());
        if (memState != Part.Error) AppendMenu(m, MF_STRING | MF_GRAYED, IntPtr.Zero, CoreText());
        AppendMenu(m, MF_STRING | MF_GRAYED, IntPtr.Zero, "Afterburner : " + (abRunning ? Lang.T("ouvert", "running") : Lang.T("fermé", "closed")));
        if (ocApplyStartup) AppendMenu(m, MF_STRING | MF_GRAYED, IntPtr.Zero, Lang.T("OcApply au démarrage : ", "OcApply at startup: ") + ocApplyArgs);
        AppendMenu(m, MF_SEPARATOR, IntPtr.Zero, null);
        AppendMenu(m, MF_STRING, (IntPtr)ID_DETAILS, Lang.T("Détails…", "Details…"));
        AppendMenu(m, MF_STRING | (OcStatusProgram.AutoStart ? MF_CHECKED : 0), (IntPtr)ID_AUTOSTART, Lang.T("Démarrer avec Windows", "Start with Windows"));
        AppendMenu(m, MF_SEPARATOR, IntPtr.Zero, null);
        AppendMenu(m, MF_STRING, (IntPtr)ID_QUIT, Lang.T("Quitter", "Quit"));

        POINT p; GetCursorPos(out p);
        SetForegroundWindow(hwnd);
        int cmd = TrackPopupMenu(m, TPM_RETURNCMD | TPM_RIGHTBUTTON, p.x, p.y, 0, hwnd, IntPtr.Zero);
        PostMessage(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(m);

        if (cmd == ID_DETAILS) OcStatusProgram.OpenDetails();
        else if (cmd == ID_AUTOSTART) OcStatusProgram.SetAutoStart(!OcStatusProgram.AutoStart);
        else if (cmd == ID_QUIT) PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        Trim();
    }
}
