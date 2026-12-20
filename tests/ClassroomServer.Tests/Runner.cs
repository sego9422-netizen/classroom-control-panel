namespace ClassroomServer.Tests;

public static class Runner
{
    public static int Main()
    {
        var tests = new (string, Action)[]
        {
            ("Manager_Audit_Retention_Backup", () => { using var t = new SmokeTests(); t.Manager_Audit_Retention_Backup(); }),
            ("Core_Registration_Lease_Command_Result", () => { using var t = new SmokeTests(); t.Core_Registration_Lease_Command_Result(); }),
            ("Internet_Tls_Certificate_Ready", () => { using var t = new SmokeTests(); t.Internet_Tls_Certificate_Ready(); }),
            ("Internet_Tls_Handshake_Works", () => { using var t = new SmokeTests(); t.Internet_Tls_Handshake_Works().GetAwaiter().GetResult(); })
        };
        var failed = 0;
        foreach (var (name, run) in tests)
        {
            try { run(); Console.WriteLine($"PASS {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"FAIL {name}: {ex}"); }
        }
        Console.WriteLine($"Итого: {tests.Length - failed}/{tests.Length} успешно");
        return failed == 0 ? 0 : 1;
    }
}
