using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ClassroomServer;

/// <summary>Подготовка TLS для подключений из сети: самоподписанный PEM-сертификат с SAN.</summary>
public static class NetworkSetup
{
    public static (string CertPath, string KeyPath) EnsureSelfSigned(string directory, IEnumerable<string>? extraDnsNames = null)
    {
        var dir = Path.GetFullPath(directory);
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, "server.crt");
        var keyPath = Path.Combine(dir, "server.key");
        if (File.Exists(certPath) && File.Exists(keyPath)) return (certPath, keyPath);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Classroom Core", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var address in LocalIPv4()) san.AddIpAddress(address);
        if (extraDnsNames != null) foreach (var name in extraDnsNames.Where(x => !string.IsNullOrWhiteSpace(x))) { try { san.AddDnsName(name.Trim()); } catch { } }
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
        File.WriteAllText(certPath, certificate.ExportCertificatePem(), new UTF8Encoding(false));
        var privateKey = rsa.ExportPkcs8PrivateKey();
        File.WriteAllText(keyPath, PemEncoding.WriteString("PRIVATE KEY", privateKey), new UTF8Encoding(false));
        return (certPath, keyPath);
    }

    public static List<IPAddress> LocalIPv4()
    {
        var result = new List<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var info in nic.GetIPProperties().UnicastAddresses)
                if (info.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(info.Address) && !result.Contains(info.Address)) result.Add(info.Address);
        }
        return result;
    }

    /// <summary>Резерв: сертификат с закрытым ключом из хранилища пользователя (например, dev-cert Visual Studio).</summary>
    public static X509Certificate2? FindSystemCertificate()
    {
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var now = DateTime.Now;
            foreach (var cert in store.Certificates)
            {
                if (!cert.HasPrivateKey || cert.NotAfter <= now || cert.NotBefore > now) continue;
                var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
                if (eku != null && !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1")) continue;
                try { if (cert.GetRSAPrivateKey() != null) return cert; } catch { }
            }
        }
        catch { }
        return null;
    }
}
