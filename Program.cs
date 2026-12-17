namespace PrismaRGB;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, "PrismaRGB.SingleInstance", out bool firstInstance);
        if (!firstInstance)
        {
            // Already running: ask the open copy to show itself.
            NativeShow.Signal();
            return;
        }
        // Never compete with games for the CPU.
        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal; } catch { }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(startHidden: args.Contains("--tray")));
    }
}

static class NativeShow
{
    public static readonly string EventName = "PrismaRGB.Show";
    public static void Signal()
    {
        try { using var e = EventWaitHandle.OpenExisting(EventName); e.Set(); } catch { }
    }
}
