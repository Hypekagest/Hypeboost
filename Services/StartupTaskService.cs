using System.Diagnostics;
using System.IO;

namespace HypeBoost;

/// <summary>
/// Manages elevated Windows Task Scheduler logon task ("HypeBoost_AutoStart")
/// using full System32\schtasks.exe path.
/// </summary>
public sealed class StartupTaskService
{
    public const string TaskName = "HypeBoost_AutoStart";

    public bool IsTaskRegistered()
    {
        try
        {
            var (code, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return code == 0;
        }
        catch { return false; }
    }

    public (bool Success, string Message) EnableStartupTask(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return (false, "Percorso HypeBoost.exe non valido.");

        string canonical;
        try { canonical = Path.GetFullPath(exePath.Trim()); }
        catch { return (false, "Percorso eseguibile non valido."); }

        if (!File.Exists(canonical) || canonical.IndexOfAny(new[] { '"', '\r', '\n', '&', '|', ';', '`', '$' }) >= 0)
            return (false, "Percorso eseguibile non sicuro o inesistente.");

        string command = $"\\\"{canonical}\\\" --startup";
        var (code, output) = RunSchtasks($"/Create /TN \"{TaskName}\" /TR \"{command}\" /SC ONLOGON /RL HIGHEST /F");
        if (code == 0)
        {
            string note = SecurityHelper.IsInProtectedProgramFiles(canonical)
                ? ""
                : " (Consiglio sicurezza: sposta HypeBoost in Programmi per ACL piu' restrittive.)";
            return (true, $"Avvio automatico con Windows attivato.{note}");
        }
        return (false, $"Impossibile registrare l'avvio automatico: {(string.IsNullOrWhiteSpace(output) ? $"codice {code}" : output.Trim())}");
    }

    public bool RefreshTaskPathIfStale(string currentExePath)
    {
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath)) return false;
        try
        {
            string canonical = Path.GetFullPath(currentExePath.Trim());
            var (code, output) = RunSchtasks($"/Query /TN \"{TaskName}\" /FO LIST /V");
            if (code != 0 || string.IsNullOrWhiteSpace(output)) return false;
            if (output.Contains(canonical, StringComparison.OrdinalIgnoreCase)) return false;
            return EnableStartupTask(canonical).Success;
        }
        catch { return false; }
    }

    public (bool Success, string Message) DisableStartupTask()
    {
        var (code, output) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        if (code == 0 || !IsTaskRegistered())
            return (true, "Avvio automatico con Windows disattivato.");
        return (false, $"Impossibile rimuovere il task: {output.Trim()}");
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = SecurityHelper.SchtasksExePath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "Impossibile avviare schtasks.exe");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
    }
}
