using System.Text.Json;

namespace RemoteWorkbench.Services;

internal sealed record ConnectionImport(IReadOnlyList<HostProfile> Profiles, int Duplicates, int Invalid)
{
    public static ConnectionImport Read(Stream file, IEnumerable<HostProfile> existing)
    {
        var entries = JsonSerializer.Deserialize<List<HostProfile?>>(file, StateStore.Json)
            ?? throw new JsonException("配置文件应包含连接列表。");
        var ids = existing.Select(profile => profile.Id).ToHashSet();
        var keys = existing.Select(Identity).ToHashSet();
        var profiles = new List<HostProfile>();
        var duplicates = 0;
        var invalid = 0;

        foreach (var entry in entries)
        {
            var name = entry?.Name?.Trim();
            var host = entry?.Host?.Trim().TrimStart('[').TrimEnd(']');
            var user = entry?.Username?.Trim();
            if (entry is null || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(user) ||
                Uri.CheckHostName(host) == UriHostNameType.Unknown || entry.Port is < 1 or > 65535 ||
                !Enum.IsDefined(entry.Authentication) || entry.TimeoutSeconds is < 1 or > 120 ||
                entry.KeepAliveSeconds is < 1 or > 300)
            {
                invalid++;
                continue;
            }

            var profile = entry with
            {
                Id = entry.Id == Guid.Empty ? Guid.NewGuid() : entry.Id,
                Name = name, Host = host!, Username = user, Group = entry.Group?.Trim() ?? "",
                StartPath = entry.StartPath?.Trim() ?? "", KeyPath = "", ProtectedSecret = null,
                MonitorSeconds = entry.MonitorSeconds is 2 or 5 or 10 or 30 ? entry.MonitorSeconds : 5
            };
            var key = Identity(profile);
            if (ids.Contains(profile.Id) || keys.Contains(key))
            {
                duplicates++;
                continue;
            }
            ids.Add(profile.Id);
            keys.Add(key);
            profiles.Add(profile);
        }

        return new(profiles, duplicates, invalid);
    }

    private static (string Name, string Address, string User, AuthenticationKind Authentication) Identity(HostProfile profile) =>
        (profile.Name.ToUpperInvariant(), profile.TrustKey, profile.Username, profile.Authentication);
}
