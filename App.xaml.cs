using System.Windows;

namespace DynamicIsland;

public partial class App : Application
{
    Mutex? _single; // kept alive so a second launch sees it

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--selftest")) { Shutdown(SelfTest() ? 0 : 1); return; }

        _single = new Mutex(true, "DynamicIsland.SingleInstance", out var first);
        if (!first) { Shutdown(); return; }
        new MainWindow().Show();
    }

    // Run: DynamicIsland.exe --selftest ; exit code 0 = ok
    static bool SelfTest() =>
        SysStats.CpuPercent(idleD: 50, kernelD: 80, userD: 20) == 50   // kernel time includes idle
        && SysStats.CpuPercent(0, 0, 0) == 0
        && SysStats.MonthOffset(new DateTime(2026, 12, 1), DayOfWeek.Monday) == 1 // Tue
        && SysStats.MonthOffset(new DateTime(2026, 11, 1), DayOfWeek.Monday) == 6 // Sun
        && SysStats.MonthOffset(new DateTime(2026, 11, 1), DayOfWeek.Sunday) == 0
        && SysStats.Rate(2048) == "2 KB/s"
        && LyricsOk();

    static bool LyricsOk()
    {
        var l = Lyrics.ParseLrc("[ar:Radiohead]\n[00:05.50] second\n[00:01.00][01:00.00] first & chorus\n[00:09.00]");
        return l.Count == 4
            && l[0] == (TimeSpan.FromSeconds(1), "first & chorus")
            && l[1] == (TimeSpan.FromSeconds(5.5), "second")
            && l[2] == (TimeSpan.FromSeconds(9), "")
            && l[3].At == TimeSpan.FromMinutes(1)
            && Lyrics.LineAt(l, TimeSpan.FromSeconds(0.5)) == -1
            && Lyrics.LineAt(l, TimeSpan.FromSeconds(5.5)) == 1
            && Lyrics.LineAt(l, TimeSpan.FromMinutes(5)) == 3;
    }
}
