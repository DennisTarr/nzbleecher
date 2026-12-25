using Microsoft.Win32;

namespace NzbLeecher.App;

/// <summary>Registration of nzblnk links for the current user. The previous program is remembered and can be restored.</summary>
internal static class LinkHandler
{
    private const string Key = @"Software\Classes\nzblnk", CommandKey = Key + @"\shell\open\command";
    private static string OurCommand => $"\"{Environment.ProcessPath}\" \"%1\"";

    private static string? Current { get { using var k = Registry.CurrentUser.OpenSubKey(CommandKey); return k?.GetValue("") as string; } }
    public static bool IsOurs => string.Equals(Current, OurCommand, StringComparison.OrdinalIgnoreCase);

    public static void Toggle(AppSettings settings)
    {
        if (IsOurs)
        {
            if (settings.OldLinkCommand is { Length: > 0 } old) Set(old); else Registry.CurrentUser.DeleteSubKeyTree(Key, false);
        }
        else
        {
            settings.OldLinkCommand = Current;
            Set(OurCommand);
        }
        settings.Save();
    }

    private static void Set(string command)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Key))
        {
            if (k.GetValue("") is null) k.SetValue("", "URL:NZB link");
            k.SetValue("URL Protocol", "");
        }
        using var c = Registry.CurrentUser.CreateSubKey(CommandKey);
        c.SetValue("", command);
    }
}
