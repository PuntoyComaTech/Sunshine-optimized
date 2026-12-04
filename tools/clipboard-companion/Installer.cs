using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace SunshineClipboard;

/// <summary>
/// Per-user install without administrator rights: the exe is copied to %LOCALAPPDATA%\SunshineClipboard and started at
/// logon by a scheduled task in the user's desktop session (restarted if it ever crashes). If the task cannot be
/// created, a HKCU Run entry is used instead.
/// </summary>
static class Installer
{
    public const string TaskName = "Sunshine Clipboard Companion";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "SunshineClipboardCompanion";

    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SunshineClipboard");
    public static string InstalledExe => Path.Combine(DataDir, "SunshineClipboard.exe");

    public static string Install()
    {
        Directory.CreateDirectory(DataDir);
        StopRunning();
        var self = Environment.ProcessPath!;
        if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
            File.Copy(self, InstalledExe, true);

        string how;
        if (RegisterTask(out var error))
        {
            DeleteRunEntry();
            how = "a logon task";
            if (!Schtasks($"/Run /TN \"{TaskName}\"", out _)) StartDetached();
        }
        else
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(RunValue, $"\"{InstalledExe}\" --run");
            how = $"a Run entry (the logon task could not be created: {error})";
            StartDetached();
        }
        return $"Installed to {DataDir} and started; it starts at logon via {how}.\n\n" +
               "It reads Moonlight's own pairing, so there is nothing to configure: the clipboard is shared while a " +
               "Moonlight stream to a Sunshine host with clipboard sharing is open.";
    }

    public static string Uninstall()
    {
        Schtasks($"/End /TN \"{TaskName}\"", out _);
        Schtasks($"/Delete /TN \"{TaskName}\" /F", out _);
        DeleteRunEntry();
        StopRunning();
        // The running exe cannot delete itself; leave it when uninstalling from the installed copy.
        try { if (!IsSelf(InstalledExe)) File.Delete(InstalledExe); } catch { }
        foreach (var f in new[] { "clipboard.log", "clipboard.log.1" })
            try { File.Delete(Path.Combine(DataDir, f)); } catch { }
        return $"Removed the logon task and stopped the companion. Settings, if any, are left in {DataDir}.";
    }

    static bool IsSelf(string path) =>
        string.Equals(Path.GetFullPath(Environment.ProcessPath!), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

    static void DeleteRunEntry()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
        k?.DeleteValue(RunValue, false);
    }

    /// <summary>Stops running copies of the installed exe in any session of this user.</summary>
    static void StopRunning()
    {
        Schtasks($"/End /TN \"{TaskName}\"", out _);
        try { using var e = EventWaitHandle.OpenExisting(@"Local\SunshineClipboard.stop"); e.Set(); } catch { }
        var deadline = Environment.TickCount64 + 3000;
        foreach (var p in Process.GetProcessesByName("SunshineClipboard"))
        {
            using (p)
            {
                if (p.Id == Environment.ProcessId) continue;
                string path;
                try { path = p.MainModule?.FileName; } catch { continue; }
                if (path == null || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (!p.WaitForExit((int)Math.Max(0, deadline - Environment.TickCount64))) { p.Kill(); p.WaitForExit(2000); }
                }
                catch { }
            }
        }
    }

    static void StartDetached()
    {
        Process.Start(new ProcessStartInfo(InstalledExe, "--run") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = DataDir })?.Dispose();
    }

    static bool RegisterTask(out string error)
    {
        var user = WindowsIdentity.GetCurrent().Name;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Shares the clipboard with Sunshine hosts while a Moonlight stream is open. Runs hidden.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>999</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{SecurityElement.Escape(InstalledExe)}"</Command>
                  <Arguments>--run</Arguments>
                  <WorkingDirectory>{SecurityElement.Escape(DataDir)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), $"SunshineClipboard-{Environment.ProcessId}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            return Schtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", out error);
        }
        finally { try { File.Delete(file); } catch { } }
    }

    /// <summary>Runs schtasks.exe without a console window.</summary>
    static bool Schtasks(string arguments, out string output)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        output = (stderr.Trim().Length > 0 ? stderr : stdout.Result).Trim();
        return p.HasExited && p.ExitCode == 0;
    }
}
