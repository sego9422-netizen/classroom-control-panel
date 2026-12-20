using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace ClassroomServer;

/// <summary>Автоматический проброс TCP-порта на домашнем роутере через UPnP IGD (без PowerShell).</summary>
public static class UpnpPortMapper
{
    public sealed record Result(string ExternalIp, int Port, string ControlUrl, string ServiceType);
    public static async Task<Result?> TryMapAsync(int port, string internalIp, int leaseSeconds = 3600, int timeoutMs = 3500)
    {
        foreach (var location in await Discover(timeoutMs))
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
                var baseUri = new Uri(location);
                var xml = XDocument.Parse(await http.GetStringAsync(baseUri));
                var ns = xml.Root?.Name.Namespace ?? XNamespace.None;
                foreach (var service in xml.Descendants(ns + "service"))
                {
                    var type = service.Element(ns + "serviceType")?.Value ?? "";
                    if (!type.Contains("WANIPConnection") && !type.Contains("WANPPPConnection")) continue;
                    var control = service.Element(ns + "controlURL")?.Value; if (string.IsNullOrEmpty(control)) continue;
                    var controlUri = new Uri(baseUri, control);
                    var envelope = $"""<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:AddPortMapping xmlns:u="{type}"><NewRemoteHost></NewRemoteHost><NewExternalPort>{port}</NewExternalPort><NewProtocol>TCP</NewProtocol><NewInternalPort>{port}</NewInternalPort><NewInternalClient>{internalIp}</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>Classroom Core</NewPortMappingDescription><NewLeaseDuration>{leaseSeconds}</NewLeaseDuration></u:AddPortMapping></s:Body></s:Envelope>""";
                    using var req = new HttpRequestMessage(HttpMethod.Post, controlUri) { Content = new StringContent(envelope, Encoding.UTF8, "text/xml") };
                    req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{type}#AddPortMapping\"");
                    var resp = await http.SendAsync(req); var body = await resp.Content.ReadAsStringAsync(); if (!resp.IsSuccessStatusCode) continue;
                    var doc = XDocument.Parse(body); var ext = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value ?? "";
                    if (string.IsNullOrEmpty(ext))
                    {
                        var getIp = $"""<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:GetExternalIPAddress xmlns:u="{type}"></u:GetExternalIPAddress></s:Body></s:Envelope>""";
                        using var r2 = new HttpRequestMessage(HttpMethod.Post, controlUri) { Content = new StringContent(getIp, Encoding.UTF8, "text/xml") }; r2.Headers.TryAddWithoutValidation("SOAPAction", $"\"{type}#GetExternalIPAddress\"");
                        var a2 = await http.SendAsync(r2); var b2 = await a2.Content.ReadAsStringAsync(); ext = XDocument.Parse(b2).Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value ?? "";
                    }
                    return new Result(ext, port, controlUri.ToString(), type);
                }
            }
            catch { }
        }
        return null;
    }

    private static async Task<List<string>> Discover(int timeoutMs)
    {
        var result = new List<string>();
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var request = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n");
            await udp.SendAsync(request, request.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
            using var cts = new CancellationTokenSource(timeoutMs);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var recv = await udp.ReceiveAsync(cts.Token);
                    var text = Encoding.ASCII.GetString(recv.Buffer);
                    var location = text.Split('\n').FirstOrDefault(x => x.TrimStart().StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))?.Split(':', 2).ElementAtOrDefault(1)?.Trim();
                    if (!string.IsNullOrEmpty(location) && !result.Contains(location)) result.Add(location);
                }
                catch (OperationCanceledException) { break; }
            }
        }
        catch { }
        return result;
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return false;
        var b = ip.GetAddressBytes(); if (b.Length != 4) return true;
        return !(b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] == 127 || b[0] >= 224);
    }
}
