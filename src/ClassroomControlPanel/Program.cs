namespace ClassroomControlPanel;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        var form = new MainForm();
        var remoteUser = Environment.GetEnvironmentVariable("CLASSROOM_VPS_LOGIN");
        if (!string.IsNullOrWhiteSpace(remoteUser))
        {
            var remotePass = Environment.GetEnvironmentVariable("CLASSROOM_VPS_PASS") ?? "";
            form.PrefillRemote(remoteUser, remotePass, Environment.GetEnvironmentVariable("CLASSROOM_VPS_AUTOCONNECT") != "0");
        }
        Application.Run(form);
    }
}
