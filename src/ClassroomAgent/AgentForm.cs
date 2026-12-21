using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClassroomServer;

namespace ClassroomAgent;

public sealed record AgentSavedSession(string Host, int Port, string Id, string Access, string Name);

public sealed class AgentForm : Form
{
    private readonly TextBox _host = new() { Text = "48.102.49.100" };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 7443 };
    private readonly TextBox _cert = new() { Text = FindCert() };
    private readonly TextBox _name = new() { Text = Environment.MachineName };
    private readonly TextBox _display = new() { Text = "Учебный ПК " + Environment.MachineName };
    private readonly TextBox _key = new();
    private readonly Button _connect = new() { Text = "Подключиться к серверу" };
    private readonly Label _state = new() { Text = "● Не подключено", ForeColor = Color.Firebrick, AutoSize = true, Font = new Font("Segoe UI", 11, FontStyle.Bold) };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(245, 247, 250), Font = new Font("Consolas", 9.5f) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1500 };
    private CoreClient? _client;
    private string? _id, _access, _who;
    private bool _connected, _busy, _closing, _auto;

    public AgentForm()
    {
        Text = "Classroom Agent — подключение к серверу";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(860, 600); MinimumSize = new Size(820, 540);
        BackColor = Color.White; Font = new Font("Segoe UI", 10);
        BuildUi();
        _timer.Tick += async (_, _) => await TickAsync();
        Shown += async (_, _) => { if (_auto || File.Exists(SessionPath)) await SafeAsync(ConnectAsync); };
        FormClosing += (_, _) => Shutdown();
    }

    private static string FindCert()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                var direct = Path.Combine(dir.FullName, "server.crt");
                if (File.Exists(direct)) return direct;
                var inDist = Path.Combine(dir.FullName, "dist", "server.crt");
                if (File.Exists(inDist)) return inDist;
            }
        }
        return Path.Combine(AppContext.BaseDirectory, "server.crt");
    }

    private static Label L(string t, int x, int y) => new() { Text = t, Location = new Point(x, y), AutoSize = true };
    private void BuildUi()
    {
        var p = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Color.FromArgb(23, 55, 94) };
        p.Controls.Add(new Label { Text = "🖥  Classroom Agent", ForeColor = Color.White, Font = new Font("Segoe UI", 18, FontStyle.Bold), AutoSize = true, Location = new Point(20, 13) });
        Controls.Add(_log); Controls.Add(p);
        var panel = new Panel { Dock = DockStyle.Top, Height = 315, Padding = new Padding(20), BackColor = Color.White };
        Controls.Add(panel); panel.BringToFront();
        int x1 = 20, x2 = 230, w = 250;
        var labels = new (string, Control, int, int, int)[] {
            ("Адрес сервера VPS:", _host, 0, 30, 230),
            ("Порт:", _port, 0, 66, 110),
            ("Сертификат server.crt:", _cert, 0, 102, 520),
            ("Имя ПК:", _name, 0, 138, 260),
            ("Отображаемое имя:", _display, 0, 174, 330),
            ("Ключ регистрации:", _key, 0, 210, 420) };
        foreach (var (text, c, _, y, width) in labels) { panel.Controls.Add(L(text, x1, y + 3)); c.Location = new Point(x2, y); c.Width = width; panel.Controls.Add(c); }
        _key.PlaceholderText = "rk_… — получите ключ в панели администратора";
        _key.UseSystemPasswordChar = false;
        panel.Controls.Add(L("Статус:", x1, 255)); _state.Location = new Point(x2, 253); panel.Controls.Add(_state);
        _connect.Location = new Point(x2, 287); _connect.Size = new Size(240, 38); _connect.BackColor = Color.FromArgb(30, 135, 90); _connect.ForeColor = Color.White; _connect.FlatStyle = FlatStyle.Flat; _connect.FlatAppearance.BorderSize = 0; _connect.Font = new Font("Segoe UI", 10, FontStyle.Bold); _connect.Click += async (_, _) => await SafeAsync(ConnectAsync); panel.Controls.Add(_connect);
        var envKey = Environment.GetEnvironmentVariable("CLASSROOM_AGENT_KEY");
        if (!string.IsNullOrWhiteSpace(envKey)) { _key.Text = envKey; _auto = Environment.GetEnvironmentVariable("CLASSROOM_AGENT_AUTOCONNECT") != "0"; }
        var envName = Environment.GetEnvironmentVariable("CLASSROOM_AGENT_NAME");
        if (!string.IsNullOrWhiteSpace(envName)) { _name.Text = envName; _display.Text = "Учебный ПК " + envName; }
        AppendLog("Запуск агента. Сервер: " + _host.Text + ":" + _port.Value);
    }

    private void AppendLog(string s) { if (InvokeRequired) { BeginInvoke(() => AppendLog(s)); return; } _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}"); }
    private static string SessionPath => Path.Combine(AppContext.BaseDirectory, "agent-session.json");
    private AgentSavedSession? LoadSession() { try { return File.Exists(SessionPath) ? JsonSerializer.Deserialize<AgentSavedSession>(File.ReadAllText(SessionPath)) : null; } catch { return null; } }
    private void SaveSession() { try { Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!); File.WriteAllText(SessionPath, JsonSerializer.Serialize(new AgentSavedSession(_host.Text.Trim(), (int)_port.Value, _id!, _access!, _name.Text.Trim()))); } catch (Exception ex) { AppendLog("Не удалось сохранить сессию: " + ex.Message); } }
    private async Task SafeAsync(Func<Task> action) { try { await action(); } catch (ClientError ex) { AppendLog("Ошибка сервера " + ex.Code + ": " + ex.Message); MessageBox.Show(this, ex.Message, "Ошибка сервера: " + ex.Code, MessageBoxButtons.OK, MessageBoxIcon.Warning); } catch (Exception ex) { AppendLog("Ошибка: " + ex.Message); MessageBox.Show(this, ex.Message, "Ошибка подключения", MessageBoxButtons.OK, MessageBoxIcon.Warning); } }

    private async Task ConnectAsync()
    {
        if (_client != null) { await DisconnectAsync(); return; }
        var host = _host.Text.Trim(); var port = (int)_port.Value; var cert = _cert.Text.Trim();
        if (host.Length == 0) throw new InvalidOperationException("Укажите адрес сервера.");
        if (!File.Exists(cert)) throw new InvalidOperationException("Не найден сертификат server.crt: " + cert);
        if (_name.Text.Trim().Length == 0) throw new InvalidOperationException("Укажите имя ПК.");
        _state.Text = "● Подключение…"; _state.ForeColor = Color.DarkOrange; _connect.Enabled = false;
        CoreClient? client = null;
        try
        {
            client = new CoreClient(host, port, cert); _client = client;
            var saved = LoadSession(); JsonObject session = null!;
            if (saved != null && saved.Host == host && saved.Port == port)
            {
                try { session = (await client.Request("workstation.login", ("workstation_id", saved.Id), ("access_token", saved.Access), ("client_version", "agent-ui-1.0"), ("modules", new { Screen = "1.0" })))!.AsObject(); _id = saved.Id; _access = saved.Access; _name.Text = saved.Name; }
                catch (ClientError ex) when (ex.Code == "authentication_failed") { AppendLog("Сохранённый токен не подошёл: " + ex.Message); }
            }
            if (session == null)
            {
                var regKey = _key.Text.Trim(); if (regKey.Length == 0) throw new InvalidOperationException("Введите ключ регистрации, полученный в панели администратора.");
                var pc = (await client.Request("register.workstation", ("name", _name.Text.Trim()), ("display_name", _display.Text.Trim()), ("registration_key", regKey), ("client_version", "agent-ui-1.0"), ("modules", new { Screen = "1.0" })))!.AsObject();
                _id = pc["id"]!.ToString(); _access = pc["access_token"]!.ToString(); _who = pc["name"]!.ToString(); SaveSession();
                if ((string?)pc["registration_status"] != "active") throw new InvalidOperationException("ПК зарегистрирован, но ожидает подтверждения администратора.");
                session = (await client.Request("workstation.login", ("workstation_id", _id), ("access_token", _access), ("client_version", "agent-ui-1.0"), ("modules", new { Screen = "1.0" })))!.AsObject();
            }
            _who = session["workstation"]?["name"]?.ToString() ?? _name.Text.Trim();
            _connected = true; _state.Text = "● Подключено к " + host + ":" + port; _state.ForeColor = Color.ForestGreen; _connect.Text = "Отключиться"; _connect.BackColor = Color.FromArgb(180, 60, 60);
            _host.Enabled = _port.Enabled = _cert.Enabled = _name.Enabled = _display.Enabled = _key.Enabled = false; _timer.Start();
            AppendLog("ПОДКЛЮЧЕНО как " + _who + " (ID " + _id + "). Ожидание команд сервера.");
            await ProcessEventsAsync();
        }
        catch
        {
            if (client != null) { try { await client.DisposeAsync(); } catch { } }
            _client = null; _connected = false; _state.Text = "● Не подключено"; _state.ForeColor = Color.Firebrick; _connect.Text = "Подключиться к серверу"; _connect.BackColor = Color.FromArgb(30, 135, 90);
            _host.Enabled = _port.Enabled = _cert.Enabled = _name.Enabled = _display.Enabled = _key.Enabled = true; _timer.Stop();
            throw;
        }
        finally { _connect.Enabled = true; }
    }

    private async Task TickAsync()
    {
        if (_client == null || !_connected || _busy || _closing) return; _busy = true;
        try
        {
            await _client.Request("workstation.heartbeat", ("workstation_id", _id), ("access_token", _access));
            await ProcessEventsAsync();
        }
        catch (Exception ex) { AppendLog("Связь с сервером потеряна: " + ex.Message); await DisconnectAsync(); }
        finally { _busy = false; }
    }

    private async Task ProcessEventsAsync()
    {
        if (_client == null) return;
        while (_client.Events.TryDequeue(out var ev))
        {
            var kind = (string?)ev["event"];
            if (kind == "command")
            {
                var payload = ev["payload"]!.AsObject(); var cmdId = payload["id"]!.ToString(); var module = payload["module"]?.ToString(); var action = payload["action"]?.ToString();
                AppendLog($"ПОЛУЧЕНА КОМАНДА {module}/{action}: {payload["payload"]?.ToJsonString()}");
                foreach (var st in new[] { "acknowledged", "running", "succeeded" })
                    await _client.Request("command.status", ("workstation_id", _id), ("access_token", _access), ("command_id", cmdId), ("status", st), ("result", new { agent = "ClassroomAgent", simulated = true, module, action }));
                AppendLog("Команда " + cmdId + " подтверждена и завершена (демо-режим агента).");
            }
            else if (kind == "command.cancel") AppendLog("Команда отменена сервером: " + ev["payload"]?["command_id"]);
        }
    }

    private async Task DisconnectAsync()
    {
        _timer.Stop(); _connected = false;
        if (_client != null) { try { await _client.DisposeAsync(); } catch { } _client = null; }
        _state.Text = "● Не подключено"; _state.ForeColor = Color.Firebrick; _connect.Text = "Подключиться к серверу"; _connect.BackColor = Color.FromArgb(30, 135, 90); _connect.Enabled = true;
        _host.Enabled = _port.Enabled = _cert.Enabled = _name.Enabled = _display.Enabled = _key.Enabled = true;
        AppendLog("Отключено.");
    }

    private void Shutdown() { if (_closing) return; _closing = true; _timer.Stop(); try { _client?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { } }
}
