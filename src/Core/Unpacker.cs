using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

public enum UnpackResult { Ok, NeedsPassword, Failed }

public static partial class Unpacker
{
    [GeneratedRegex(@"^(?<b>.+)\.part(?<n>\d+)\.rar$", RegexOptions.IgnoreCase)] private static partial Regex PartRar();
    [GeneratedRegex(@"^(?<b>.+)\.(?<n>rar|[r-z]\d\d)$", RegexOptions.IgnoreCase)] private static partial Regex OldRar();
    [GeneratedRegex(@"^(?<b>.+\.(7z|zip|tar|gz|tgz|bz2|tbz2?|xz|txz|zst|tzst))\.(?<n>\d{3})$", RegexOptions.IgnoreCase)] private static partial Regex Split();
    [GeneratedRegex(@"^(?<b>.+)\.(7z|zip|tar|gz|tgz|bz2|tbz2?|xz|txz|zst|tzst)$", RegexOptions.IgnoreCase)] private static partial Regex Single();
    [GeneratedRegex("ERRORS?:")] private static partial Regex AnyError();
    [GeneratedRegex("ERROR: (Cannot create (symbolic|hard) link|Dangerous link path was ignored)")] private static partial Regex LinkError();
    [GeneratedRegex(@"Sub items Errors: (\d+)")] private static partial Regex SubErrors();
    /// <summary>A tar inside a compressed file: 7-Zip unpacks only the outer layer.</summary>
    [GeneratedRegex(@"\.(tar\.(gz|bz2|xz|zst)|tgz|tbz2?|txz|tzst)(\.\d{3})?$", RegexOptions.IgnoreCase)] private static partial Regex PackedTar();

    public sealed record Archive(string First, List<string> Parts, bool Rar);

    public static List<Archive> Find(string folder)
    {
        var groups = new Dictionary<string, List<(string Order, string Path)>>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(folder))
        {
            string name = Path.GetFileName(path), key, order;
            if (PartRar().Match(name) is { Success: true } a) { key = "rar|part|" + a.Groups["b"]; order = a.Groups["n"].Value.PadLeft(9, '0'); }
            else if (OldRar().Match(name) is { Success: true } b)
            { key = "rar|old|" + b.Groups["b"]; order = b.Groups["n"].Value.ToLowerInvariant() is "rar" ? "" : b.Groups["n"].Value.ToLowerInvariant(); }
            else if (Split().Match(name) is { Success: true } c) { key = "7z|split|" + c.Groups["b"]; order = c.Groups["n"].Value; }
            else if (Single().Match(name).Success) { key = "7z|one|" + name; order = ""; }
            else continue;
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add((order, path));
        }
        return groups.Select(g =>
        {
            var parts = g.Value.OrderBy(p => p.Order, StringComparer.Ordinal).Select(p => p.Path).ToList();
            return new Archive(parts[0], parts, g.Key.StartsWith("rar"));
        }).OrderBy(a => a.First, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The first volume of the largest archive of a post. Without archive names it is the first file, which often is a volume with a random name.
    /// </summary>
    public static NzbFile? FirstVolume(IReadOnlyList<NzbFile> files)
    {
        var data = files.Where(f => !f.IsPar2 && !f.Deferred).ToList();
        var volumes = data.Select(f => (File: f, Part: PartRar().Match(f.Name), Old: OldRar().Match(f.Name))).Where(v => v.Part.Success || v.Old.Success)
            .GroupBy(v => (v.Part.Success ? "part|" + v.Part.Groups["b"] : "old|" + v.Old.Groups["b"]).ToLowerInvariant())
            .MaxBy(g => g.Sum(v => v.File.TotalBytes));
        return volumes is null ? data.FirstOrDefault()
            : volumes.MinBy(v => v.Part.Success ? int.TryParse(v.Part.Groups["n"].Value, out int n) ? n : int.MaxValue : v.Old.Groups["n"].Value.Equals("rar", StringComparison.OrdinalIgnoreCase) ? 0 : 1).File;
    }

    [GeneratedRegex("Checksum error in the encrypted file")] private static partial Regex EncryptedError();

    /// <summary>
    /// RAR5 says "Incorrect password". RAR4 only reports a checksum error, but the file cut off at the end of the volume always has one,
    /// also with the right password: that one says nothing.
    /// </summary>
    private static bool WrongPassword(int code, string output) =>
        code == 11 || output.Contains("Incorrect password") || EncryptedError().Count(output) > (output.Contains("Cannot find volume") ? 1 : 0);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    /// <summary>
    /// False only when it is certain that none of the passwords (null = none) opens the archive, seen from its first volume alone. RAR5 always
    /// tells, RAR4 only with encrypted names or a small file in the first volume. Split 7z and zip have their index at the end, so they never do.
    /// </summary>
    public static async Task<(bool Opens, string? Password)> CheckFirstAsync(string volume, IEnumerable<string?> passwords, CancellationToken ct)
    {
        var magic = new byte[6];
        using (var f = new FileStream(volume, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) _ = f.ReadAtLeast(magic, 6, false);
        if (!magic.AsSpan().SequenceEqual("Rar!\x1a\x07"u8)) return (true, null);
        // Alone in a folder: UnRAR would go on with the next volumes, or take other files with similar names for volumes.
        string alone = Path.Combine(Path.GetDirectoryName(volume)!, "_check"), link = Path.Combine(alone, "first.rar");
        Directory.CreateDirectory(alone);
        try
        {
            File.Delete(link);
            if (!CreateHardLink(link, volume, 0)) link = volume; // not on every file system
            foreach (string? password in passwords)
            {
                var (code, output) = await Tools.RunAsync("UnRAR.exe", ["t", "-y", "-cfg-", string.IsNullOrEmpty(password) ? "-p-" : "-p" + password, "--", link], alone, null, ct);
                if (!WrongPassword(code, output)) return (true, password);
            }
            return (false, null);
        }
        finally { try { Directory.Delete(alone, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>
    /// Number of links 7-Zip could not create (Windows allows them only to administrators) or refused because they lead out of
    /// the folder. 0 when anything else went wrong as well.
    /// </summary>
    private static int SkippedLinks(string output)
    {
        // Progress and errors share the output, so an error need not start a line.
        int errors = AnyError().Count(output), links = LinkError().Count(output);
        return links == errors && SubErrors().Match(output) is { Success: true } m && m.Groups[1].Value == links.ToString() ? links : 0;
    }

    /// <summary>Tries each password (null = none) until one works. A message with Ok says what was left out.</summary>
    public static async Task<(UnpackResult Result, string Message, string? Password)> ExtractAsync(
        Archive archive, string target, IEnumerable<string?> passwords, Action<int>? percent, CancellationToken ct)
    {
        var last = (UnpackResult.Failed, "no attempt", (string?)null);
        foreach (string? password in passwords)
        {
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.CreateDirectory(target);
            string[] args = archive.Rar
                ? ["x", "-y", "-o+", "-cfg-", string.IsNullOrEmpty(password) ? "-p-" : "-p" + password, "--", archive.First, target + Path.DirectorySeparatorChar]
                : ["x", "-y", "-bsp1", "-p" + password, "-o" + target, "--", archive.First];
            var (code, output) = await Tools.RunAsync(archive.Rar ? "UnRAR.exe" : "7z.exe", args, Path.GetDirectoryName(archive.First)!, percent, ct);
            if (code == 0 && PackedTar().IsMatch(archive.First) && Directory.GetFileSystemEntries(target) is [var tar] && File.Exists(tar))
            {
                string inner = target + ".tar";
                File.Move(tar, inner, true);
                try { (code, output) = await Tools.RunAsync("7z.exe", ["x", "-y", "-ttar", "-bsp1", "-o" + target, "--", inner], Path.GetDirectoryName(archive.First)!, percent, ct); }
                finally { File.Delete(inner); }
            }
            if (code == 0) return (UnpackResult.Ok, "", password);
            if (!archive.Rar && SkippedLinks(output) is > 0 and var links) return (UnpackResult.Ok, $"{links} links left out", password);
            bool wrong = (archive.Rar && code == 11) || output.Contains("password", StringComparison.OrdinalIgnoreCase);
            string message = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 3 && !l.StartsWith("Total errors")) ?? "";
            last = (wrong ? UnpackResult.NeedsPassword : UnpackResult.Failed, $"exit code {code}: {message}", null);
            if (!wrong) break;
        }
        if (Directory.Exists(target)) Directory.Delete(target, true);
        return last;
    }
}
