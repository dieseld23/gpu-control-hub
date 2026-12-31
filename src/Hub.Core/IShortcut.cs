namespace Hub.Core;

/// <summary>The ssh shortcut for a system (`ssh <key>`): moved to another address when the route changes.</summary>
public interface IShortcut
{
    /// <summary>The shortcut to address; user (when given) is the system's Linux user, written when ssh would log in as
    /// someone else (a system added through the API has no shortcut yet). Null when done (or nothing to do), else what went
    /// wrong.</summary>
    Task<string?> Point(string key, string address, string? user = null);
}
