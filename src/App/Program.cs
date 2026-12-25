using System.IO.Pipes;

namespace NzbLeecher.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        int d = Array.IndexOf(args, "--data"); // separate profile for tests
        if (d >= 0 && d + 1 < args.Length) { AppSettings.Folder = Path.GetFullPath(args[d + 1]); args = [.. args[..d], .. args[(d + 2)..]]; }
        var nzbs = args.Where(a => a.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) && !Core.SearchRequest.IsLink(a)).Select(Path.GetFullPath).Concat(args.Where(Core.SearchRequest.IsLink)).ToArray();

        string id = "nzbleecher-" + Convert.ToHexString(System.IO.Hashing.Crc32.Hash(System.Text.Encoding.UTF8.GetBytes(AppSettings.Folder.ToUpperInvariant())));
        using var mutex = new Mutex(true, id, out bool first);
        if (!first)
        {   // hand the files to the running window
            try
            {
                using var pipe = new NamedPipeClientStream(".", id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(3000);
                using var w = new StreamWriter(pipe);
                foreach (string n in nzbs) w.WriteLine(n);
            }
            catch (Exception e) when (e is TimeoutException or IOException) { }
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(id, nzbs));
    }
}
