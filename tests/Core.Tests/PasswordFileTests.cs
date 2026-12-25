using System.Text;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

public sealed class PasswordFileTests
{
    private const string Text = "first\r\n\r\n  two words \nGr\u00fc\u00dfe\u20ac\nfirst\n";
    private static readonly string[] Expected = ["first", "two words", "Gr\u00fc\u00dfe\u20ac"];

    [Fact]
    public void One_password_per_line_in_every_usual_encoding()
    {
        Assert.Equal(Expected, PasswordFile.Read(new UTF8Encoding(false).GetBytes(Text)));
        foreach (var e in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
            Assert.Equal(Expected, PasswordFile.Read([.. e.GetPreamble(), .. e.GetBytes(Text)]));
        Assert.Equal(Expected, PasswordFile.Read(CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes(Text)));
        Assert.Empty(PasswordFile.Read([]));
    }

    [Theory]
    [InlineData("a\0b")]
    [InlineData("-----BEGIN PGP MESSAGE-----\nabc")]
    public void Other_files_are_refused(string text) => Assert.Throws<FormatException>(() => PasswordFile.Read(Encoding.UTF8.GetBytes(text)));
}
