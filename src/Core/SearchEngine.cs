using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

public enum EngineKind
{
    /// <summary>nzbindex.com and its interface.</summary>
    NzbIndex,
    /// <summary>binsearch.info: its pages, the same database as NZBIndex.</summary>
    Binsearch,
    /// <summary>Indexers with the common Newznab interface: address and key are enough.</summary>
    Newznab,
    /// <summary>Any page with links to NZBs. Finds one post by its header, for NZB links only.</summary>
    WebPage,
    /// <summary>nzbking.com: its pages, with a free account.</summary>
    NzbKing,
}

/// <summary>A search engine. LinkPattern and NzbAddress describe a web page: the first group of the pattern replaces {id}.</summary>
public sealed record SearchEngine(string Name, EngineKind Kind, string Address, string Key = "", string LinkPattern = "", string NzbAddress = "")
{
    /// <summary>For sites with an account, Key is the password then.</summary>
    public string User { get; init; } = "";

    // Addresses and patterns follow NZB Monkey Go (MIT licence, Tensai).
    public static readonly SearchEngine[] Defaults =
    [
        new("NZBIndex", EngineKind.NzbIndex, "https://nzbindex.com"),
        new("Binsearch", EngineKind.Binsearch, "https://binsearch.info"),
        new("NZBKing", EngineKind.NzbKing, "https://www.nzbking.com"),
    ];

    /// <summary>Whether a new or restored engine starts enabled.</summary>
    public bool DefaultEnabled => Kind != EngineKind.NzbKing; // needs an account

    public string Base => Address.TrimEnd('/');

    /// <summary>Newznab indexers answer under /api. Users copy the address with or without it.</summary>
    public string Api => Base.EndsWith("/api", StringComparison.OrdinalIgnoreCase) || Base.EndsWith(".php", StringComparison.OrdinalIgnoreCase) ? Base : Base + "/api";

    /// <summary>What is wrong with the setup, or null.</summary>
    public string? Problem()
    {
        if (Name.Trim().Length == 0) return "The name is missing.";
        if (!IsWeb(Address)) return "The address must start with https:// or http://.";
        if (Kind != EngineKind.WebPage) return null;
        if (!Address.Contains("{q}") && !Address.Contains("{words}")) return "The search address needs {q} or {words} where the search text belongs.";
        if (!IsWeb(NzbAddress) || !NzbAddress.Contains("{id}")) return "The NZB address must be a web address with {id} in it.";
        try { return new Regex(LinkPattern).GetGroupNumbers().Length < 2 ? "The link pattern needs a group in brackets for the id, like (.+?)." : null; }
        catch (ArgumentException e) { return "The link pattern is not valid: " + e.Message; }
    }

    private static bool IsWeb(string s) => Uri.TryCreate(s.Replace("{q}", "x").Replace("{words}", "x").Replace("{id}", "x"), UriKind.Absolute, out var u) && u.Scheme is ("https" or "http");
}
