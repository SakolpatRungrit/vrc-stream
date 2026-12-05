namespace VRCStream;

/// Opens a router port through Windows' built-in UPnP client (HNetCfg.NATUPnP). No extra dependency.
public static class Upnp
{
    /// Maps TCP port -> lanIp:port. Returns the router's external IP, or null if the router has UPnP off.
    public static string? Map(int port, string lanIp)
    {
        try
        {
            dynamic? maps = Collection();
            if (maps == null) return null;
            try { maps.Remove(port, "TCP"); } catch { }   // stale mapping, maybe to an old LAN IP
            dynamic m = maps.Add(port, "TCP", port, lanIp, true, "VRC Stream");
            return (string)m.ExternalIPAddress;
        }
        catch { return null; }
    }

    public static void Unmap(int port)
    {
        try { Collection()?.Remove(port, "TCP"); } catch { }
    }

    static dynamic? Collection()
    {
        var type = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
        if (type == null) return null;
        dynamic nat = Activator.CreateInstance(type)!;
        return nat.StaticPortMappingCollection;   // null when no UPnP router answers
    }
}
