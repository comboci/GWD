using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// No arbitrary role name or server role may enter the reviewed UI DDL path.
internal static class SqlUtilitySecurityPolicy
{
    internal static readonly string[] RolePresets = ["Connect only", "Reader", "Writer", "Reader + Writer"];

    internal static string[] Roles(string preset) => preset switch
    {
        "Connect only" => [],
        "Reader" => ["db_datareader"],
        "Writer" => ["db_datawriter"],
        "Reader + Writer" => ["db_datareader", "db_datawriter"],
        _ => throw new IOException("Unknown database permission preset.")
    };

    internal static string RequireRole(string role) => role is "db_datareader" or "db_datawriter" ? role :
        throw new IOException("Only db_datareader and db_datawriter can be changed through this utility.");

    internal static void RequireNewPrincipalName(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,79}\z", RegexOptions.CultureInvariant) ||
            new[] { "sa", "dbo", "guest", "sys", "information_schema", "public", "sysadmin", "securityadmin",
                "serveradmin", "setupadmin", "processadmin", "diskadmin", "dbcreator", "bulkadmin" }
                .Contains(name, StringComparer.OrdinalIgnoreCase) ||
            name.StartsWith("db_", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Use a new literal non-reserved SQL principal name, 1–80 letters/digits/underscore/dot/hyphen.");
    }

    internal static bool IsOrdinarySqlLogin(int id, string name, string sid, string type, bool disabled, string roles) =>
        id > 1 && !string.IsNullOrWhiteSpace(sid) && !sid.Equals("01", StringComparison.OrdinalIgnoreCase) &&
        type == "SQL_LOGIN" && !disabled && string.IsNullOrEmpty(roles) &&
        !name.Equals("sa", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("##", StringComparison.Ordinal);

    internal static string[] ApplyRole(string[] current, string role, bool grant)
    {
        RequireRole(role);
        var set = current.ToHashSet(StringComparer.Ordinal);
        if (grant ? !set.Add(role) : !set.Remove(role))
            throw new IOException("Requested role membership is already in that state; refresh security inventory.");
        return set.Order(StringComparer.Ordinal).ToArray();
    }
}
