namespace SBE1V1K.Core;

public static class UpgradePolicy
{
    public static bool HasPersistentOpenWrtRoot(string board, string mounts)
    {
        if (board.Trim() != "askey,sbe1v1k") return false;
        var entries = mounts.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 3).ToArray();
        // Only accept a running, persistent OpenWrt installation. Refuse RAM boot
        // or an unidentified backing volume instead of trying to install from it.
        return entries.Any(p => p[1] == "/" && p[2] == "overlay") &&
            entries.Any(p => p[1] == "/overlay" &&
                (p[0].StartsWith("/dev/mmcblk", StringComparison.Ordinal) ||
                 p[0].StartsWith("/dev/loop", StringComparison.Ordinal) ||
                 p[0].StartsWith("/dev/mapper/", StringComparison.Ordinal)) &&
                p[2] is "ext4" or "f2fs");
    }

    public static bool IsDirectAdapter(string state, string addresses)
    {
        if (state != "Up") return false;
        foreach (var part in addresses.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (System.Net.IPAddress.TryParse(part, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 192 && b[1] == 168 && b[2] == 1 && b[3] > 1 && b[3] < 255) return true;
            }
        }
        return false;
    }
}
