using System.Diagnostics;
using System.Text;

namespace NzbLeecher.Core;

/// <summary>Runs the bundled command line tools.</summary>
public static class Tools
{
    private static readonly Lazy<string> Folder = new(() =>
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "tools", "par2.exe"))) return Path.Combine(d.FullName, "tools");
        throw new FileNotFoundException("The tools folder with par2.exe, UnRAR.exe and 7z.exe is missing next to the program.");
    });

    public static async Task<(int ExitCode, string Output)> RunAsync(string tool, IEnumerable<string> args, string workDir, Action<int>? percent, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Path.Combine(Folder.Value, tool))
        {
            WorkingDirectory = workDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("cannot start " + tool);
        p.StandardInput.Close(); // a password prompt must fail, not wait
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        using var kill = ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
        var output = new StringBuilder();
        await Task.WhenAll(Pump(p.StandardOutput, output, percent), Pump(p.StandardError, output, null));
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, output.ToString());
    }

    private static async Task Pump(StreamReader reader, StringBuilder output, Action<int>? percent)
    {
        var buffer = new char[4096];
        int number = -1, n;
        while ((n = await reader.ReadAsync(buffer)) > 0)
        {
            for (int i = 0; i < n; i++)
            {
                char c = buffer[i];
                if (char.IsAsciiDigit(c)) number = Math.Min(9999, Math.Max(number, 0) * 10 + (c - '0'));
                else if (c == '%' && number is >= 0 and <= 100) { percent?.Invoke(number); number = -1; }
                else if (c == '.' && number is >= 0 and <= 100) { percent?.Invoke(number); number = -1000; }
                else if (number >= 0 || c is not '%') number = -1;
            }
            lock (output) { output.Append(buffer, 0, n); if (output.Length > 400_000) output.Remove(0, 200_000); }
        }
    }
}
