using System.Formats.Tar;
using System.IO.Compression;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

public sealed class UnpackerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nzbu-").FullName;
    private string Out => Path.Combine(_dir, "_unpack");
    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Tar(bool link = false)
    {
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, TarEntryFormat.Pax, true))
        {
            foreach (var (name, text) in new[] { ("pack/a.txt", "hello"), ("pack/sub/b\u00fc.txt", new string('x', 300_000)) })
                w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)) });
            if (link) w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "pack/link.txt") { LinkName = "a.txt" });
        }
        return ms.ToArray();
    }

    private static byte[] Gz(byte[] data) { var ms = new MemoryStream(); using (var g = new GZipStream(ms, CompressionLevel.Fastest, true)) g.Write(data); return ms.ToArray(); }

    private async Task<(UnpackResult Result, string Message)> Unpack(int archives = 1)
    {
        var found = Unpacker.Find(_dir);
        Assert.Equal(archives, found.Count);
        var r = await Unpacker.ExtractAsync(found[0], Out, [null, "some"], null, default);
        return (r.Result, r.Message);
    }

    private void CheckFiles()
    {
        Assert.Equal("hello", File.ReadAllText(Path.Combine(Out, "pack", "a.txt")));
        Assert.Equal(300_000, new FileInfo(Path.Combine(Out, "pack", "sub", "b\u00fc.txt")).Length);
        Assert.Single(Directory.GetFileSystemEntries(Out));
        Assert.False(File.Exists(Out + ".tar"));
    }

    [Theory]
    [InlineData("x.tar")]
    [InlineData("x.tar.gz")]
    [InlineData("X.TGZ")]
    public async Task Tar_files_are_unpacked_completely(string name)
    {
        File.WriteAllBytes(Path.Combine(_dir, name), name.EndsWith("gz", StringComparison.OrdinalIgnoreCase) ? Gz(Tar()) : Tar());
        Assert.Equal((UnpackResult.Ok, ""), await Unpack());
        CheckFiles();
    }

    [Theory]
    [InlineData("xz")]
    [InlineData("bzip2")]
    public async Task Other_compressed_tars_work_too(string type)
    {
        string tar = Path.Combine(_dir, "x.tar"), packed = tar + (type == "xz" ? ".xz" : ".bz2");
        File.WriteAllBytes(tar, Tar());
        Assert.Equal(0, (await Tools.RunAsync("7z.exe", ["a", "-t" + type, packed, tar], _dir, null, default)).Item1);
        File.Delete(tar);
        Assert.Equal((UnpackResult.Ok, ""), await Unpack());
        CheckFiles();
    }

    [Theory]
    [InlineData("x.tar.gz")]
    [InlineData("x.tar")]
    public async Task Split_tars_are_joined(string name)
    {
        var data = name.EndsWith("gz") ? Gz(Tar()) : Tar();
        int half = data.Length / 2;
        File.WriteAllBytes(Path.Combine(_dir, name + ".001"), data[..half]);
        File.WriteAllBytes(Path.Combine(_dir, name + ".002"), data[half..]);
        Assert.Equal((UnpackResult.Ok, ""), await Unpack());
        CheckFiles();
    }

    [Fact]
    public async Task Single_gz_gives_its_file()
    {
        File.WriteAllBytes(Path.Combine(_dir, "notes.txt.gz"), Gz("text"u8.ToArray()));
        Assert.Equal(UnpackResult.Ok, (await Unpack()).Result);
        Assert.Equal("text", File.ReadAllText(Path.Combine(Out, "notes.txt")));
    }

    [Fact]
    public async Task Tar_with_a_link_is_not_a_failure()
    {
        File.WriteAllBytes(Path.Combine(_dir, "x.tar.gz"), Gz(Tar(link: true)));
        var r = await Unpack();
        Assert.Equal(UnpackResult.Ok, r.Result);
        Assert.Contains(r.Message, new[] { "", "1 links left out" }); // administrators may create links
        Assert.Equal("hello", File.ReadAllText(Path.Combine(Out, "pack", "a.txt")));
        // a link does not hide real damage
        File.WriteAllBytes(Path.Combine(_dir, "x.tar.gz"), Gz(Tar(link: true))[..^60]);
        Assert.Equal(UnpackResult.Failed, (await Unpack()).Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Damaged_files_fail_and_leave_nothing(bool outer)
    {
        byte[] data;
        if (outer) data = Gz(Tar())[..^400]; else data = Gz(Tar()[..200_000]);
        File.WriteAllBytes(Path.Combine(_dir, "x.tar.gz"), data);
        Assert.Equal(UnpackResult.Failed, (await Unpack()).Result);
        Assert.False(Directory.Exists(Out));
    }
}
