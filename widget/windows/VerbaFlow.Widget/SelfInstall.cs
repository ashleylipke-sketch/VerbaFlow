using System.Diagnostics;

namespace VerbaFlow.Widget;

/// <summary>
/// The downloadable Widget (one self-contained file from GitHub, "VerbaFlow-Widget-Windows.exe") installs itself: when it is
/// started from anywhere other than its own folder, it copies itself to %LOCALAPPDATA%\VerbaFlow\Widget\app, adds VerbaFlow
/// Widget to the Start menu and starts the copy. Running a newer download again updates it. Nothing needs administrator rights,
/// .NET or the VerbaFlow code. A Widget built from the code with widget-windows.cmd is not a single file and never does this.
/// </summary>
internal static class SelfInstall
{
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VerbaFlow", "Widget", "app");
    public static readonly string Target = Path.Combine(Folder, "VerbaFlowWidget.exe");
    private static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "VerbaFlow Widget.lnk");

    /// <summary>True when this is the single downloadable file started from outside its folder, so it should install itself.</summary>
    public static bool Needed()
    {
        // A single-file program has no assembly location; a normal build has one (that is exactly what is asked here).
#pragma warning disable IL3000
        if (!string.IsNullOrEmpty(typeof(SelfInstall).Assembly.Location)) return false;
#pragma warning restore IL3000
        var me = Environment.ProcessPath;
        return me is not null && !string.Equals(Path.GetFullPath(me), Path.GetFullPath(Target), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Installs (or updates) and starts the installed copy. Says what happened in plain words.</summary>
    public static void Run()
    {
        var updating = File.Exists(Target);
        if (MessageBox.Show(
                (updating ? "This updates the VerbaFlow Widget on this computer." : "This installs the VerbaFlow Widget for you on this computer.") +
                "\n\nIt lets you speak into any Windows program. It is added to the Start menu as VerbaFlow Widget and its icon sits near the clock." +
                "\n\nCarry on?", "VerbaFlow Widget", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        try
        {
            StopRunning();
            Directory.CreateDirectory(Folder);
            CopyWithRetry(Environment.ProcessPath!, Target);
            MakeShortcut();
            Process.Start(new ProcessStartInfo(Target) { UseShellExecute = true, WorkingDirectory = Folder });
            MessageBox.Show((updating ? "The VerbaFlow Widget is updated" : "The VerbaFlow Widget is installed") +
                " and running. Its icon is near the clock (click the ^ arrow if you cannot see it)." +
                (updating ? "" : "\n\nIts settings open next: type the VerbaFlow address you were given, then sign in.") +
                "\n\nYou can delete the file you downloaded.", "VerbaFlow Widget", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e)
        {
            Program.Log(e);
            MessageBox.Show("The VerbaFlow Widget could not be installed. A note of what went wrong was saved in\n\n" + Program.ErrorLog +
                "\n\nSend that file's text to whoever looks after VerbaFlow.", "VerbaFlow Widget", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>An installed Widget that is running holds its file, so it is closed first (it is started again after).</summary>
    private static void StopRunning()
    {
        var me = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("VerbaFlowWidget"))
            using (p)
            {
                if (p.Id == me) continue;
                try { p.Kill(); p.WaitForExit(5000); }
                catch (Exception) { /* already gone, or someone else's */ }
            }
    }

    private static void CopyWithRetry(string from, string to)
    {
        for (var i = 0; ; i++)
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (i < 10) { Thread.Sleep(500); }
    }

    private static void MakeShortcut()
    {
        if (Type.GetTypeFromProgID("WScript.Shell") is not { } type) return;
        dynamic? shell = null;
        try
        {
            shell = Activator.CreateInstance(type);
            if (shell is null) return;
            dynamic link = shell.CreateShortcut(Shortcut);
            link.TargetPath = Target;
            link.WorkingDirectory = Folder;
            link.Description = "Speak into any Windows program with VerbaFlow";
            link.Save();
        }
        catch (Exception e) { Program.Log(e); /* the Widget still runs; only the Start menu entry is missing */ }
        finally { if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }
}
