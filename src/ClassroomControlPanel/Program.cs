namespace ClassroomControlPanel;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        var form = new MainForm();
        var remoteUser = Environment.GetEnvironmentVariable("CLASSROOM_VPS_LOGIN");
        var remotePass = Environment.GetEnvironmentVariable("CLASSROOM_VPS_PASS") ?? "";
        if (string.IsNullOrWhiteSpace(remoteUser))
        {
            // Локальный профиль автоматического подключения (не входит в репозиторий).
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassroomControlPanel", "remote-login.txt");
            if (File.Exists(profile))
            {
                var lines = File.ReadAllLines(profile);
                if (lines.Length >= 2 && !string.IsNullOrWhiteSpace(lines[0])) { remoteUser = lines[0].Trim(); remotePass = lines[1]; }
            }
        }
        if (!string.IsNullOrWhiteSpace(remoteUser))
        {
            form.PrefillRemote(remoteUser, remotePass, Environment.GetEnvironmentVariable("CLASSROOM_VPS_AUTOCONNECT") != "0");
        }
        Application.Run(form);
    }
}
