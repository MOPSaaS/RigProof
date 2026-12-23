using System.Diagnostics;
using System.Text;

namespace RigProof.Core.Infrastructure;

/// <summary>Runs a console tool and captures stdout. Returns null if it fails or times out.</summary>
public static class ProcessRunner
{
    public static string? Run(string fileName, string arguments, int timeoutMs = 8000)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(fileName, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                },
            };

            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }

            return stdout.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
