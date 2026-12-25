using System.Text;

namespace NzbLeecher.Core;

/// <summary>Reads a text file with one password per line.</summary>
public static class PasswordFile
{
    private const int MaxLength = 127; // longest password of RAR

    public static List<string> Read(byte[] data)
    {
        string text = Decode(data);
        if (text.Contains('\0')) throw new FormatException("This is not a text file.");
        if (text.Contains("-----BEGIN PGP", StringComparison.Ordinal)) throw new FormatException("This is an encrypted or signed PGP file, not a list of passwords.");
        // The whole line is the password: it may contain spaces.
        return [.. text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.Length <= MaxLength).Distinct()];
    }

    private static string Decode(byte[] data)
    {
        if (data is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        if (data is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        return System.Text.Unicode.Utf8.IsValid(data) ? Encoding.UTF8.GetString(data) : CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(data);
    }
}
