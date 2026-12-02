using System.Runtime.InteropServices;

namespace Nagrywarka;

/// <summary>
/// Oddaje systemowi pamięć, której program już nie potrzebuje (np. po zamknięciu edytora albo schowaniu okna do zasobnika):
/// sprzątanie .NET + EmptyWorkingSet. Menedżer zadań pokazuje wtedy realne zużycie programu działającego w tle.
/// </summary>
public static class MemoryTrim
{
    [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);

    public static void Now()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            EmptyWorkingSet(self.Handle);
        }
        catch { }
    }

    /// <summary>Po chwili (gdy okna zdążą się zamknąć i zwolnić zasoby), tylko jeśli żadne okno nie jest widoczne.</summary>
    public static void Later(int ms = 1500)
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!app.Windows.OfType<System.Windows.Window>().Any(w => w.IsVisible && w is MainWindow or EditorWindow)) Now();
        };
        t.Start();
    }
}
