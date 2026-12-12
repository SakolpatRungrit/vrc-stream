namespace VRCStream;

/// Opens a router port through Windows' built-in UPnP client (HNetCfg.NATUPnP). No extra dependency.
public static class Upnp
{
    /// Maps router TCP externalPort -> lanIp:internalPort. Returns the router's external IP, or null with the reason in `why`.
    public static string? Map(int externalPort, int internalPort, string lanIp, out string why)
    {
        // shortcut: Linux has no built-in UPnP client; add SSDP + SOAP (or miniupnpc) if Linux users need it.
        if (!OperatingSystem.IsWindows()) { why = "automatic port opening is Windows-only"; return null; }
        why = "no UPnP router answered - check the network is set to Private in Windows";
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                // Windows often returns null on the first ask while SSDP discovery is still running.
                dynamic? maps = Collection();
                if (maps != null)
                {
                    try { maps.Remove(externalPort, "TCP"); } catch { }   // stale mapping, maybe to an old LAN IP
                    dynamic m = maps.Add(externalPort, "TCP", internalPort, lanIp, true, "VRC Stream");
                    return (string)m.ExternalIPAddress;
                }
            }
            catch (Exception ex) { why = $"router refused: {ex.Message}"; }
            Thread.Sleep(2000);
        }
        return null;
    }

    public static void Unmap(int port)
    {
        if (!OperatingSystem.IsWindows()) return;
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
