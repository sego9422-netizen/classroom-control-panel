using System.Text.Json.Nodes;
using System.Net;
using ClassroomServer;

namespace ClassroomControlPanel;

public sealed record PickItem(string Id, string Text) { public override string ToString() => Text; }

public sealed class MainForm : Form
{
    private sealed record DemoAgent(CoreClient Client, string PcId, string Access, string Name, HashSet<string> Done);
    private sealed record CommandTag(string GroupId, string PcId, string CommandId, string Status);

    private readonly Manager? _managerField = null;
    private Manager? _manager;
    private CoreServer? _server;
    private ServerConfig? _cfg;
    private CoreClient? _staff;
    private string? _grant;
    private readonly List<DemoAgent> _agents = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 700 };
    private readonly System.Windows.Forms.Timer _presenceTimer = new() { Interval = 1200 };
    private readonly NotifyIcon _tray = new() { Icon = SystemIcons.Information, Text = "Панель управления аудиториями", Visible = true };
    private CoreClient? _monitor;
    private bool _presenceBusy, _presenceSeeded;
    private Dictionary<string, (string Availability, string Name, string Display, string Ip, string Room)> _knownPresence = new();
    private long _lastAuditId = -1;
    private bool _auditSeeded;
    private bool _remoteMode;
    private bool _autoConnectRemote;
    private bool _timerBusy;
    private bool _closing;
    private readonly List<JsonObject> _workstations = new();
    private readonly List<JsonObject> _rooms = new();

    private readonly TextBox _txtHost = new() { Text = "127.0.0.1" };
    private readonly NumericUpDown _numPort = new() { Minimum = 1, Maximum = 65535, Value = 7443 };
    private readonly TextBox _txtDb = new() { Text = "data/gui/manager.sqlite3" };
    private readonly CheckBox _chkPlain = new() { Text = "Локальный режим без TLS (только этот компьютер)", Checked = true, AutoSize = true };
    private readonly TextBox _txtCert = new();
    private readonly TextBox _txtKey = new();
    private readonly Button _btnStart = new() { Text = "▶ Запустить сервер" };
    private readonly Button _btnStop = new() { Text = "■ Остановить сервер", Enabled = false };
    private readonly Button _btnInternet = new() { Text = "🌐 Доступ из интернета" };
    private readonly Label _lblServer = new() { Text = "● Сервер остановлен", AutoSize = true, ForeColor = Color.Firebrick, Font = new Font("Segoe UI", 10, FontStyle.Bold) };
    private readonly TextBox _txtAdminUser = new() { Text = "operator2" };
    private readonly TextBox _txtAdminPass = new() { UseSystemPasswordChar = true };
    private readonly TextBox _txtAdminName = new() { Text = "Администратор" };
    private readonly Button _btnCreateAdmin = new() { Text = "Создать администратора" };
    private readonly Button _btnLogin = new() { Text = "Войти" };
    private readonly Button _btnLogout = new() { Text = "Выйти", Enabled = false };
    private readonly Label _lblLogin = new() { Text = "Вход не выполнен", AutoSize = true, ForeColor = Color.DimGray };
    private readonly TextBox _txtRemoteHost = new() { Text = "48.102.49.100" };
    private readonly NumericUpDown _numRemotePort = new() { Minimum = 1, Maximum = 65535, Value = 7443 };
    private readonly TextBox _txtRemoteCert = new() { Text = FindDefaultServerCert() };
    private readonly Button _btnRemoteConnect = new() { Text = "🔗 Подключиться к VPS" };
    private readonly Label _lblRemote = new() { Text = "Не подключено", AutoSize = true, ForeColor = Color.DimGray };
    private readonly RichTextBox _txtLog = new() { Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.FromArgb(245, 247, 250), BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9.5f) };

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _tabServer = new("Сервер и вход") { BackColor = Color.White, Padding = new Padding(10) };
    private readonly TabPage _tabPcs = new("Аудитории и ПК") { BackColor = Color.White, Padding = new Padding(10) };
    private readonly TabPage _tabCommands = new("Команды") { BackColor = Color.White, Padding = new Padding(10) };
    private readonly TabPage _tabAudit = new("Аудит") { BackColor = Color.White, Padding = new Padding(10) };
    private readonly DataGridView _gridPcs = MakeGrid();
    private readonly DataGridView _gridCommands = MakeGrid();
    private readonly DataGridView _gridAudit = MakeGrid();
    private readonly ComboBox _cmbTargetType = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _cmbTarget = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _cmbMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _txtModule = new() { Text = "Network" };
    private readonly TextBox _txtAction = new() { Text = "bolck.app" };
    private readonly TextBox _txtPayload = new() { Text = "{\"app\":\"game.exe\"}", Multiline = true, ScrollBars = ScrollBars.Vertical };

    public MainForm()
    {
        Text = "Панель управления компьютерными аудиториями";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1080, 720);
        Size = new Size(1240, 840);
        BackColor = Color.FromArgb(242, 245, 250);
        Font = new Font("Segoe UI", 9.5f);
        Icon = SystemIcons.Application;
        BuildUi();
        _timer.Tick += async (_, _) => await DemoTickAsync();
        _timer.Start();
        _presenceTimer.Tick += async (_, _) => await PresenceTickAsync();
        _presenceTimer.Start();
    }

    public void PrefillRemote(string username, string password, bool autoConnect)
    {
        _txtAdminUser.Text = username;
        _txtAdminPass.Text = password;
        _autoConnectRemote = autoConnect;
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_autoConnectRemote)
        {
            _autoConnectRemote = false;
            await SafeAsync(ConnectRemoteAsync);
        }
    }

    private static DataGridView MakeGrid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        AutoGenerateColumns = false, BackgroundColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
        RowHeadersVisible = false, EnableHeadersVisualStyles = false,
        ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(31, 78, 121), ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), Padding = new Padding(4) },
        ColumnHeadersHeight = 36, RowTemplate = { Height = 32 },
        AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(246, 249, 253) }
    };

    private static void Col(DataGridView g, string name, string title, int width) => g.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = title, Width = width, SortMode = DataGridViewColumnSortMode.NotSortable });
    private static Label L(string text, int x, int y, int w = 120) => new() { Text = text, Location = new Point(x, y), Size = new Size(w, 25), TextAlign = ContentAlignment.MiddleLeft };
    private static void Box(TextBox t, int x, int y, int w) { t.Location = new Point(x, y); t.Size = new Size(w, 27); }
    private static string FindDefaultServerCert()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 10 && dir != null; i++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "dist", "server.crt");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return Path.Combine(AppContext.BaseDirectory, "server.crt");
    }

    private static Button Btn(string text, int x, int y, int w, int h = 34, Color? color = null)
    {
        var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, h), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, BackColor = color ?? Color.FromArgb(31, 95, 160), ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
        b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = color.HasValue ? ControlPaint.Dark(color.Value, .06f) : Color.FromArgb(25, 80, 140);
        return b;
    }
    private static GroupBox Group(string title, int x, int y, int w, int h, AnchorStyles anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right)
    {
        var g = new GroupBox { Text = title, Location = new Point(x, y), Size = new Size(w, h), Anchor = anchor, ForeColor = Color.FromArgb(31, 78, 121), Font = new Font("Segoe UI", 10, FontStyle.Bold) };
        g.BackColor = Color.White; return g;
    }
    private static void Add(Control parent, params Control[] children) { foreach (var c in children) parent.Controls.Add(c); }

    private void BuildUi()
    {
        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Color.FromArgb(23, 55, 94), Padding = new Padding(22, 0, 22, 0) };
        var title = new Label { Text = "🖥  Панель управления аудиториями", Dock = DockStyle.Left, AutoSize = true, ForeColor = Color.White, Font = new Font("Segoe UI", 18, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(0, 13, 0, 0) };
        _lblServer.BackColor = header.BackColor; _lblServer.Dock = DockStyle.Right; _lblServer.TextAlign = ContentAlignment.MiddleRight; _lblServer.Padding = new Padding(0, 21, 0, 0); _lblServer.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        header.Controls.Add(title); header.Controls.Add(_lblServer);
        Controls.Add(_tabs); Controls.Add(header);
        _tabs.TabPages.AddRange([_tabServer, _tabPcs, _tabCommands, _tabAudit]);
        BuildServerTab(); BuildPcsTab(); BuildCommandsTab(); BuildAuditTab();
        FormClosing += (_, _) => Shutdown();
    }

    private void BuildServerTab()
    {
        var serverGroup = Group("Параметры сервера", 0, 0, 1120, 190);
        var browseDb = Btn("Обзор…", 870, 64, 100, 29, Color.FromArgb(95, 115, 135));
        Add(serverGroup,
            L("Адрес:", 20, 31, 70), Place(_txtHost, 100, 28, 170), L("Порт:", 290, 31, 55), Place(_numPort, 350, 29, 90), _chkPlain,
            L("База SQLite:", 20, 68), Place(_txtDb, 140, 65, 720), browseDb,
            L("Сертификат TLS:", 20, 105, 150), Place(_txtCert, 190, 102, 260), L("Ключ (PEM):", 465, 105, 115), Place(_txtKey, 580, 102, 250),
            _btnStart, _btnStop, _btnInternet);
        _btnStart.Location = new Point(20, 140); _btnStart.Size = new Size(190, 36); _btnStart.BackColor = Color.FromArgb(30, 135, 90); _btnStart.ForeColor = Color.White; _btnStart.FlatStyle = FlatStyle.Flat; _btnStart.FlatAppearance.BorderSize = 0; _btnStart.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        _btnStop.Location = new Point(220, 140); _btnStop.Size = new Size(190, 36); _btnStop.BackColor = Color.FromArgb(180, 60, 60); _btnStop.ForeColor = Color.White; _btnStop.FlatStyle = FlatStyle.Flat; _btnStop.FlatAppearance.BorderSize = 0;
        _btnInternet.Location = new Point(420, 140); _btnInternet.Size = new Size(235, 36); _btnInternet.BackColor = Color.FromArgb(155, 84, 20); _btnInternet.ForeColor = Color.White; _btnInternet.FlatStyle = FlatStyle.Flat; _btnInternet.FlatAppearance.BorderSize = 0; _btnInternet.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        _chkPlain.Location = new Point(470, 30); _chkPlain.ForeColor = Color.Black; _chkPlain.Font = Font;
        _chkPlain.CheckedChanged += (_, _) =>
        {
            if (_chkPlain.Checked) _txtHost.Text = "127.0.0.1";
            else if (_txtHost.Text.Trim() is "" or "127.0.0.1") _txtHost.Text = "0.0.0.0";
            _txtHost.Enabled = _server == null && !_chkPlain.Checked;
            _txtCert.Enabled = _txtKey.Enabled = _server == null && !_chkPlain.Checked;
        };
        _txtCert.Enabled = _txtKey.Enabled = false;
        _txtHost.Enabled = false;
        _btnStart.Click += async (_, _) => await SafeAsync(StartServerAsync);
        _btnStop.Click += async (_, _) => await SafeAsync(StopServerAsync);
        _btnInternet.Click += async (_, _) => await SafeAsync(OpenInternetAsync);
        browseDb.Click += (_, _) => { using var d = new SaveFileDialog { Filter = "SQLite (*.sqlite3)|*.sqlite3|Все файлы (*.*)|*.*", FileName = Path.GetFileName(_txtDb.Text), OverwritePrompt = false }; if (d.ShowDialog() == DialogResult.OK) _txtDb.Text = d.FileName; };
        _tabServer.Controls.Add(serverGroup);

        var adminGroup = Group("Администратор", 0, 196, 1120, 120);
        _btnLogin.BackColor = Color.FromArgb(30, 135, 90); _btnLogout.BackColor = Color.FromArgb(95, 115, 135);
        Add(adminGroup,
            L("Логин:", 20, 31, 62), Place(_txtAdminUser, 85, 28, 155), L("Пароль:", 265, 31, 68), Place(_txtAdminPass, 335, 28, 180),
            L("Отображаемое имя:", 515, 31, 180), Place(_txtAdminName, 700, 28, 210),
            _btnCreateAdmin, _btnLogin, _btnLogout, _lblLogin);
        _btnCreateAdmin.Location = new Point(20, 78); _btnCreateAdmin.Size = new Size(270, 34); _btnCreateAdmin.BackColor = Color.FromArgb(31, 95, 160); _btnCreateAdmin.ForeColor = Color.White; _btnCreateAdmin.FlatStyle = FlatStyle.Flat; _btnCreateAdmin.FlatAppearance.BorderSize = 0;
        _btnLogin.Location = new Point(305, 78); _btnLogin.Size = new Size(100, 34); _btnLogin.ForeColor = Color.White; _btnLogin.FlatStyle = FlatStyle.Flat; _btnLogin.FlatAppearance.BorderSize = 0;
        _btnLogout.Location = new Point(415, 78); _btnLogout.Size = new Size(95, 34); _btnLogout.ForeColor = Color.White; _btnLogout.FlatStyle = FlatStyle.Flat; _btnLogout.FlatAppearance.BorderSize = 0;
        _lblLogin.Location = new Point(530, 83); _lblLogin.Font = Font;
        _btnCreateAdmin.Click += async (_, _) => await SafeAsync(CreateAdminAsync);
        _btnLogin.Click += async (_, _) => await SafeAsync(LoginAsync);
        _btnLogout.Click += async (_, _) => await SafeAsync(LogoutAsync);
        _tabServer.Controls.Add(adminGroup);

        var remoteGroup = Group("Удалённый сервер VPS — управление и уведомления", 0, 320, 1120, 120);
        var browseCert = Btn("Обзор…", 980, 27, 110, 29, Color.FromArgb(95, 115, 135));
        Add(remoteGroup,
            L("Адрес:", 15, 31, 68), Place(_txtRemoteHost, 85, 28, 180), L("Порт:", 273, 31, 55), Place(_numRemotePort, 332, 29, 90),
            L("Сертификат:", 438, 31, 118), Place(_txtRemoteCert, 558, 28, 412), browseCert,
            _btnRemoteConnect, _lblRemote);
        _btnRemoteConnect.Location = new Point(20, 74); _btnRemoteConnect.Size = new Size(240, 34);
        _btnRemoteConnect.BackColor = Color.FromArgb(31, 95, 160); _btnRemoteConnect.ForeColor = Color.White; _btnRemoteConnect.FlatStyle = FlatStyle.Flat; _btnRemoteConnect.FlatAppearance.BorderSize = 0;
        _lblRemote.Location = new Point(280, 79); _lblRemote.Font = Font;
        browseCert.Click += (_, _) => { using var d = new OpenFileDialog { Filter = "Сертификат (*.crt;*.pem)|*.crt;*.pem|Все файлы (*.*)|*.*", FileName = Path.GetFileName(_txtRemoteCert.Text) }; if (d.ShowDialog() == DialogResult.OK) _txtRemoteCert.Text = d.FileName; };
        _btnRemoteConnect.Click += async (_, _) => await SafeAsync(ConnectRemoteAsync);
        _tabServer.Controls.Add(remoteGroup);

        var logGroup = Group("Журнал приложения", 0, 446, 1120, 240);
        logGroup.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        var logWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 23, 10, 10) }; logWrap.Controls.Add(_txtLog); logGroup.Controls.Add(logWrap);
        _tabServer.Controls.Add(logGroup);
    }
    private static T Place<T>(T c, int x, int y, int w) where T : Control { c.Location = new Point(x, y); c.Width = w; return c; }

    private void BuildPcsTab()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 84, WrapContents = true, Padding = new Padding(0, 2, 0, 4) };
        void AddBtn(string text, int w, Func<Task> act, Color? color = null) { var b = Btn(text, 0, 0, w, 34, color); b.Margin = new Padding(0, 3, 8, 3); b.Click += async (_, _) => await SafeAsync(act); bar.Controls.Add(b); }
        AddBtn("＋ Создать аудиторию", 180, CreateClassroomAsync);
        AddBtn("＋ Подключить тестовый ПК", 220, AddDemoPcAsync, Color.FromArgb(30, 135, 90));
        AddBtn("🔑 Ключ регистрации", 180, MakeKeyAsync);
        AddBtn("✓ Одобрить ПК", 135, ApprovePcAsync);
        AddBtn("⛔ Отозвать доступ", 170, RevokePcAsync, Color.FromArgb(180, 110, 30));
        AddBtn("↻ Восстановить доступ", 200, RestorePcAsync, Color.FromArgb(95, 115, 135));
        AddBtn("⟳ Обновить", 125, RefreshPcsAsync, Color.FromArgb(95, 115, 135));
        var hint = new Label { Text = "Тестовый ПК — встроенный демо-агент: он автоматически подтверждает полученные команды. Для реального ПК используйте ключ регистрации.", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(4, 12, 0, 0) };
        bar.Controls.Add(hint);
        _gridPcs.Columns.Clear(); Col(_gridPcs, "Id", "ID", 200); Col(_gridPcs, "Name", "Имя ПК", 110); Col(_gridPcs, "Display", "Название", 150); Col(_gridPcs, "Ip", "IP-адрес", 120); Col(_gridPcs, "Classroom", "Аудитория", 150); Col(_gridPcs, "Reg", "Регистрация", 95); Col(_gridPcs, "Avail", "Доступность", 95); Col(_gridPcs, "Version", "Клиент", 75); Col(_gridPcs, "Last", "Последняя связь", 160);
        _tabPcs.Controls.Add(_gridPcs); _tabPcs.Controls.Add(bar);
    }

    private void BuildCommandsTab()
    {
        var entry = Group("Новая команда", 0, 0, 1120, 210);
        _cmbTargetType.Items.AddRange(["Аудитория", "Рабочий стол", "Все разрешённые"]); _cmbTargetType.SelectedIndex = 0;
        _cmbMode.Items.AddRange(["Immediate", "Deferred"]); _cmbMode.SelectedIndex = 0;
        _cmbTargetType.SelectedIndexChanged += (_, _) => PopulateTargets();
        Add(entry,
            L("Цель:", 15, 31, 55), Place(_cmbTargetType, 80, 28, 120), Place(_cmbTarget, 245, 28, 310),
            L("Модуль:", 585, 31, 65), Place(_txtModule, 660, 28, 120), L("Действие:", 805, 31, 80), Place(_txtAction, 885, 28, 200),
            L("Режим:", 15, 70, 60), Place(_cmbMode, 80, 67, 120), L("Параметры JSON:", 245, 70, 125), Place(_txtPayload, 380, 66, 560));
        _txtPayload.Height = 70;
        var send = Btn("➤ Отправить команду", 955, 65, 150, 54, Color.FromArgb(30, 135, 90)); send.Font = new Font("Segoe UI", 10, FontStyle.Bold);
        Add(entry, send, _lblLogin is null ? Btn("",0,0,1) : Btn("⟳ Обновить список", 365, 151, 165, 32, Color.FromArgb(95, 115, 135)), Btn("Отменить выбранную группу", 540, 151, 215, 32, Color.FromArgb(180, 110, 30)), Btn("Повторить неудачные", 765, 151, 185, 32, Color.FromArgb(95, 115, 135)));
        send.Click += async (_, _) => await SafeAsync(SendCommandAsync);
        ((Button)entry.Controls[^3]).Click += async (_, _) => await SafeAsync(RefreshCommandsAsync);
        ((Button)entry.Controls[^2]).Click += async (_, _) => await SafeAsync(CancelSelectedAsync);
        ((Button)entry.Controls[^1]).Click += async (_, _) => await SafeAsync(RetrySelectedAsync);
        var listGroup = Group("История команд", 0, 220, 1120, 470);
        listGroup.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _gridCommands.Columns.Clear(); Col(_gridCommands, "Group", "Группа", 125); Col(_gridCommands, "Created", "Создана", 190); Col(_gridCommands, "Pc", "Получатель", 230); Col(_gridCommands, "Module", "Модуль", 100); Col(_gridCommands, "Action", "Действие", 120); Col(_gridCommands, "Mode", "Режим", 90); Col(_gridCommands, "Status", "Статус", 110); Col(_gridCommands, "Error", "Ошибка", 200);
        var wrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 23, 10, 10) }; wrap.Controls.Add(_gridCommands); listGroup.Controls.Add(wrap);
        _tabCommands.Controls.Add(listGroup); _tabCommands.Controls.Add(entry);
    }

    private void BuildAuditTab()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42 };
        var refresh = Btn("⟳ Обновить журнал", 0, 0, 180, 34); refresh.Margin = new Padding(0, 2, 8, 2); refresh.Click += async (_, _) => await SafeAsync(RefreshAuditAsync); bar.Controls.Add(refresh);
        bar.Controls.Add(new Label { Text = "Журнал только для чтения. Записи защищены от изменения и удаления триггерами SQLite.", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(8, 10, 0, 0) });
        _gridAudit.Columns.Clear(); Col(_gridAudit, "Time", "Время (UTC)", 190); Col(_gridAudit, "Who", "Инициатор", 180); Col(_gridAudit, "Module", "Модуль", 120); Col(_gridAudit, "Action", "Действие", 170); Col(_gridAudit, "Result", "Результат", 100); Col(_gridAudit, "Target", "Цель", 180); Col(_gridAudit, "Details", "Параметры", 260);
        _tabAudit.Controls.Add(_gridAudit); _tabAudit.Controls.Add(bar);
    }

    private ServerConfig ReadConfig() => new()
    {
        Host = _txtHost.Text.Trim(), Port = (int)_numPort.Value, DbPath = _txtDb.Text.Trim(), AllowPlaintextLocalhost = _chkPlain.Checked,
        TlsCert = _chkPlain.Checked ? null : _txtCert.Text.Trim(), TlsKey = _chkPlain.Checked ? null : _txtKey.Text.Trim(),
        VpsStorageDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_txtDb.Text.Trim())) ?? ".", "vps"),
        TechnicalLogDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_txtDb.Text.Trim())) ?? ".", "logs"),
        BackupDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_txtDb.Text.Trim())) ?? ".", "backups")
    };

    private void AppendLog(string text)
    {
        if (InvokeRequired) { BeginInvoke(() => AppendLog(text)); return; }
        _txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}"); _txtLog.SelectionStart = _txtLog.TextLength; _txtLog.ScrollToCaret();
    }
    private void SetServerState(bool running)
    {
        _lblServer.Text = running ? $"● Сервер работает · {_cfg!.Host}:{_server!.Port}{(_cfg.AllowPlaintextLocalhost ? "" : " · TLS")}" : "● Сервер остановлен";
        _lblServer.ForeColor = running ? Color.LightGreen : Color.FromArgb(255, 170, 170); _btnStart.Enabled = !running; _btnStop.Enabled = running;
        _btnInternet.Enabled = !running; _txtDb.Enabled = _chkPlain.Enabled = _numPort.Enabled = !running;
        _txtHost.Enabled = !running && !_chkPlain.Checked; _txtCert.Enabled = _txtKey.Enabled = !running && !_chkPlain.Checked;
        _btnRemoteConnect.Enabled = !running && !IsLoggedIn; _txtRemoteHost.Enabled = _numRemotePort.Enabled = _txtRemoteCert.Enabled = !running && !IsLoggedIn;
    }
    private async Task SafeAsync(Func<Task> action)
    {
        try { await action(); }
        catch (ClientError ex) { AppendLog($"Ошибка {ex.Code}: {ex.Message}"); MessageBox.Show(this, ex.Message, $"Ошибка протокола: {ex.Code}", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        catch (Exception ex) { AppendLog("Ошибка: " + ex.Message); MessageBox.Show(this, ex.Message, "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private async Task StartServerAsync()
    {
        if (_remoteMode) throw new InvalidOperationException("Сначала выйдите из удалённого VPS.");
        if (_server != null) return;
        _cfg = ReadConfig(); _cfg.Validate(); _manager = new Manager(_cfg.DbPath); _server = new CoreServer(_manager, _cfg); _server.Start();
        SetServerState(true); AppendLog($"Сервер запущен: {_cfg.Host}:{_server.Port} ({(_cfg.AllowPlaintextLocalhost ? "локально, без TLS" : "сеть, TLS")}), БД: {_cfg.DbPath}");
        if (!_cfg.AllowPlaintextLocalhost)
        {
            if (_server.UsedSystemCertificateFallback) AppendLog("TLS: использован системный сертификат Windows с закрытым ключом; публичная часть сохранена в " + _cfg.TlsCert + " для проверки клиентами.");
            var lan = NetworkSetup.LocalIPv4();
            AppendLog("Для подключения из интернета пробросьте TCP-порт " + _server.Port + " на этот компьютер" + (lan.Count > 0 ? " (" + string.Join(", ", lan) + ")" : "") + " и разрешите входящие в брандмауэре. Клиенты подключаются по публичному IP/домену с TLS.");
        }
        await Task.CompletedTask;
    }
    private async Task StopServerAsync()
    {
        if (_server == null) return;
        await LogoutAsync();
        foreach (var a in _agents.ToList()) await a.Client.DisposeAsync();
        _agents.Clear(); await _server.DisposeAsync(); _server = null; _manager?.Dispose(); _manager = null; SetServerState(false); AppendLog("Сервер остановлен."); RefreshPcsButtonStates();
    }
    private async Task OpenInternetAsync()
    {
        if (_server == null)
        {
            _chkPlain.Checked = false; _txtHost.Text = "0.0.0.0";
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(_txtDb.Text.Trim())) ?? "data/gui";
            var (cert, key) = NetworkSetup.EnsureSelfSigned(Path.Combine(baseDir, "tls"));
            _txtCert.Text = cert; _txtKey.Text = key;
            await StartServerAsync();
        }
        var port = _server!.Port; var ips = NetworkSetup.LocalIPv4(); var localIp = ips.FirstOrDefault()?.ToString();
        AppendLog("Пытаюсь автоматически настроить доступ через роутер (UPnP)…");
        UpnpPortMapper.Result? mapped = localIp == null ? null : await UpnpPortMapper.TryMapAsync(port, localIp);
        if (mapped != null && !string.IsNullOrEmpty(mapped.ExternalIp))
        {
            var ok = IPAddress.TryParse(mapped.ExternalIp, out var ext) && UpnpPortMapper.IsPublic(ext);
            AppendLog($"UPnP: внешний адрес {mapped.ExternalIp}, порт {port} проброшен на {localIp}.");
            var banner = ok
                ? "ГОТОВО! Доступ из интернета открыт автоматически.\r\n\r\nАдрес для подключения клиентов:\r\n    " + mapped.ExternalIp + ":" + port + "\r\n\r\nРоутер сам пробросил порт. Клиентский CoreClient должен использовать TLS с сертификатом:\r\n" + _txtCert.Text
                : "Порт на роутере настроен, но выданный адрес " + mapped.ExternalIp + " не является публичным (CGNAT/локальная сеть провайдера).\r\nПодключение из настоящего интернета так работать не будет. Нужен публичный IP, VPS или туннель.";
            MessageBox.Show(this, banner, "Доступ из интернета", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return;
        }
        var where = localIp ?? "IP этого компьютера в локальной сети";
        AppendLog("Автоматический проброс через UPnP не удался. Нужна ручная настройка роутера/фаервола или VPS.");
        MessageBox.Show(this,
            "Сервер уже запущен и слушает 0.0.0.0:" + port + " с TLS.\r\n\r\n" +
            "Роутер не принял автоматический проброс (UPnP отключён или не поддерживается).\r\n" +
            "Остался один шаг: в панели роутера добавьте проброс TCP " + port + " → " + where + ":" + port + ".\r\n" +
            "Либо запустите на VPS с публичным IP. После этого сообщите клиентам ваш публичный IP/домен и порт " + port + ".",
            "Доступ из интернета — нужен один шаг", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    private async Task CreateAdminAsync()
    {
        if (_remoteMode)
        {
            if (!IsLoggedIn) throw new InvalidOperationException("Сначала подключитесь к VPS.");
            var remoteUser = (await _staff!.Request("user.create", ("access_token", _grant), ("username", _txtAdminUser.Text.Trim()), ("display_name", _txtAdminName.Text.Trim()), ("password", _txtAdminPass.Text), ("role", "admin")))!.AsObject();
            AppendLog($"На VPS создан администратор «{remoteUser["username"]}»."); return;
        }
        var cfg = _server != null ? _cfg! : ReadConfig(); cfg.Validate(); _manager ??= new Manager(cfg.DbPath);
        var name = _txtAdminUser.Text.Trim(); if (_manager.GetUserByUsername(name) != null) { MessageBox.Show(this, "Пользователь с таким логином уже есть. Нажмите «Войти» или укажите другой логин.", "Администратор", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        _manager.CreateUser(name, _txtAdminName.Text.Trim(), _txtAdminPass.Text, "admin"); AppendLog($"Создан администратор «{name}». Теперь нажмите «Войти»."); await Task.CompletedTask;
    }
    private async Task LoginAsync()
    {
        if (_remoteMode) throw new InvalidOperationException("Вы уже подключены к удалённому VPS.");
        if (_server == null) throw new InvalidOperationException("Сначала нажмите «Запустить сервер».");
        var host = _cfg!.Host is "0.0.0.0" or "::" ? "127.0.0.1" : _cfg.Host;
        _staff = new CoreClient(host, _server.Port, _cfg.AllowPlaintextLocalhost ? null : _cfg.TlsCert);
        var r = (await _staff.Request("staff.login", ("username", _txtAdminUser.Text.Trim()), ("password", _txtAdminPass.Text)))!.AsObject();
        _grant = r["access_token"]!.ToString(); var user = r["user"]!.AsObject(); _lblLogin.Text = $"✓ {user["display_name"]} · {user["role"]}"; _lblLogin.ForeColor = Color.ForestGreen; _btnLogin.Enabled = false; _btnLogout.Enabled = true;
        AppendLog($"Вход выполнен: {user["username"]} ({user["role"]})."); await RefreshAllAsync();
        _monitor = new CoreClient(host, _server.Port, _cfg.AllowPlaintextLocalhost ? null : _cfg.TlsCert);
        _presenceSeeded = false; _auditSeeded = false; _lastAuditId = -1; SeedPresence(); await SeedAuditAsync();
        AppendLog("Динамические уведомления о подключениях включены.");
    }
    private async Task ConnectRemoteAsync()
    {
        if (IsLoggedIn) throw new InvalidOperationException("Сначала выйдите из текущего сеанса.");
        if (_server != null) throw new InvalidOperationException("Сначала остановите локальный сервер, затем подключайтесь к VPS.");
        var rhost = _txtRemoteHost.Text.Trim(); var rport = (int)_numRemotePort.Value; var cert = _txtRemoteCert.Text.Trim();
        if (rhost.Length == 0) throw new InvalidOperationException("Укажите адрес VPS.");
        if (!File.Exists(cert)) throw new InvalidOperationException("Не найден сертификат сервера: " + cert);
        _btnRemoteConnect.Enabled = false;
        try
        {
            _staff = new CoreClient(rhost, rport, cert);
            var r = (await _staff.Request("staff.login", ("username", _txtAdminUser.Text.Trim()), ("password", _txtAdminPass.Text)))!.AsObject();
            _grant = r["access_token"]!.ToString(); var user = r["user"]!.AsObject();
            _monitor = new CoreClient(rhost, rport, cert);
            _remoteMode = true;
            _lblLogin.Text = $"✓ VPS: {user["display_name"]} · {user["role"]}"; _lblLogin.ForeColor = Color.ForestGreen; _btnLogin.Enabled = false; _btnCreateAdmin.Enabled = true; _btnLogout.Enabled = true;
            _lblRemote.Text = $"✓ Подключено к VPS {rhost}:{rport}"; _lblRemote.ForeColor = Color.ForestGreen;
            _lblServer.Text = $"● VPS {rhost}:{rport} · TLS"; _lblServer.ForeColor = Color.LightGreen;
            _btnStart.Enabled = _btnStop.Enabled = _btnInternet.Enabled = false; _txtRemoteHost.Enabled = _numRemotePort.Enabled = _txtRemoteCert.Enabled = false;
            AppendLog($"ПОДКЛЮЧЕНИЕ К VPS {rhost}:{rport} выполнено: {user["username"]} ({user["role"]}).");
            await RefreshAllAsync();
            _presenceSeeded = false; _auditSeeded = false; _lastAuditId = -1; SeedPresence(); await SeedAuditAsync();
            AppendLog("Уведомления VPS включены: входы, выходы и подключения пользователей.");
        }
        catch
        {
            if (_monitor != null) { try { await _monitor.DisposeAsync(); } catch { } _monitor = null; }
            if (_staff != null) { try { await _staff.DisposeAsync(); } catch { } _staff = null; }
            _grant = null; _btnRemoteConnect.Enabled = true; _lblRemote.Text = "Не подключено"; _lblRemote.ForeColor = Color.DimGray;
            throw;
        }
    }
    private async Task LogoutAsync()
    {
        if (_monitor != null) { try { await _monitor.DisposeAsync(); } catch { } _monitor = null; }
        foreach (var a in _agents.ToList()) { try { await a.Client.DisposeAsync(); } catch { } }
        _agents.Clear();
        _presenceSeeded = false; _knownPresence.Clear(); _auditSeeded = false; _lastAuditId = -1;
        if (_staff != null && _grant != null) { try { await _staff.Request("staff.logout", ("access_token", _grant)); } catch { } await _staff.DisposeAsync(); }
        _staff = null; _grant = null; _remoteMode = false; _lblLogin.Text = "Вход не выполнен"; _lblLogin.ForeColor = Color.DimGray; _btnLogin.Enabled = true; _btnLogout.Enabled = false; _lblRemote.Text = "Не подключено"; _lblRemote.ForeColor = Color.DimGray; _btnCreateAdmin.Enabled = true; _gridPcs.Rows.Clear(); _gridCommands.Rows.Clear(); _gridAudit.Rows.Clear(); _workstations.Clear(); _rooms.Clear(); PopulateTargets(); SetServerState(_server != null); Text = "Панель управления компьютерными аудиториями";
    }
    private void RefreshPcsButtonStates() { }
    private async Task RefreshAllAsync() { await RefreshPcsAsync(); await RefreshCommandsAsync(); await RefreshAuditAsync(); }
    private bool IsLoggedIn => _staff != null && _grant != null;

    private async Task RefreshPcsAsync()
    {
        if (!IsLoggedIn) return;
        var rooms = (await _staff!.Request("classroom.list", ("access_token", _grant)))!.AsArray();
        var pcs = (await _staff.Request("workstation.list", ("access_token", _grant)))!.AsArray();
        ApplyPcData(rooms, pcs);
    }
    private void ApplyPcData(JsonArray rooms, JsonArray pcs)
    {
        _rooms.Clear(); foreach (var n in rooms) if (n is JsonObject o) _rooms.Add(o);
        _workstations.Clear(); foreach (var n in pcs) if (n is JsonObject o) _workstations.Add(o);
        _gridPcs.Rows.Clear();
        foreach (var w in _workstations)
        {
            var room = rooms.FirstOrDefault(x => (string?)x!["id"] == (string?)w["classroom_id"])?["name"]?.ToString() ?? "—";
            int idx = _gridPcs.Rows.Add(w["id"]?.ToString(), w["name"]?.ToString(), w["display_name"]?.ToString(), w["ip_address"]?.ToString() ?? "—", room, w["registration_status"]?.ToString(), w["availability"]?.ToString(), w["client_version"]?.ToString(), w["last_seen_at"]?.ToString());
            _gridPcs.Rows[idx].Tag = w["id"]?.ToString();
        }
        PopulateTargets();
    }
    private Dictionary<string, (string Availability, string Name, string Display, string Ip, string Room)> SnapshotPresence(JsonArray rooms, JsonArray pcs)
    {
        var dict = new Dictionary<string, (string Availability, string Name, string Display, string Ip, string Room)>();
        foreach (var n in pcs.OfType<JsonObject>())
        {
            var id = n["id"]?.ToString() ?? ""; if (id.Length == 0) continue;
            var roomId = n["classroom_id"]?.ToString();
            var room = rooms.OfType<JsonObject>().FirstOrDefault(r => r["id"]?.ToString() == roomId)?["name"]?.ToString() ?? "без аудитории";
            dict[id] = (n["availability"]?.ToString() ?? "offline", n["name"]?.ToString() ?? id, n["display_name"]?.ToString() ?? "", n["ip_address"]?.ToString() ?? "IP неизвестен", room);
        }
        return dict;
    }
    private void SeedPresence()
    {
        var rooms = new JsonArray(); foreach (var r in _rooms) rooms.Add(r.DeepClone());
        var pcs = new JsonArray(); foreach (var w in _workstations) pcs.Add(w.DeepClone());
        _knownPresence = SnapshotPresence(rooms, pcs); _presenceSeeded = true;
    }
    private async Task PresenceTickAsync()
    {
        if (_presenceBusy || _closing || !IsLoggedIn || _monitor == null || _staff == null || _grant == null || !_presenceSeeded) return;
        _presenceBusy = true;
        try
        {
            var rooms = (await _monitor.Request("classroom.list", ("access_token", _grant)))!.AsArray();
            var pcs = (await _monitor.Request("workstation.list", ("access_token", _grant)))!.AsArray();
            if (!IsLoggedIn || _closing) return;
            var current = SnapshotPresence(rooms, pcs);
            foreach (var kv in current)
            {
                var now = kv.Value;
                _knownPresence.TryGetValue(kv.Key, out var old); var existed = _knownPresence.ContainsKey(kv.Key);
                if (now.Availability == "online" && (!existed || old.Availability != "online"))
                {
                    var resumed = existed && old.Availability == "unresponsive";
                    NotifyPresence(true, now.Name, now.Display, now.Ip, now.Room, resumed);
                }
                else if (existed && old.Availability == "online" && now.Availability == "offline")
                    NotifyPresence(false, now.Name, now.Display, now.Ip, now.Room, false);
                else if (existed && old.Availability == "online" && now.Availability == "unresponsive")
                    NotifyPresence(false, now.Name, now.Display, now.Ip, now.Room, true);
            }
            bool changed = current.Count != _knownPresence.Count || current.Any(kv => !_knownPresence.TryGetValue(kv.Key, out var prev) || prev != kv.Value);
            _knownPresence = current;
            if (changed) ApplyPcData(rooms, pcs);
            await PollAuditAsync();
        }
        catch (ClientError) { }
        catch (IOException) { }
        finally { _presenceBusy = false; }
    }
    private void NotifyPresence(bool connected, string name, string display, string ip, string room, bool resumedOrLost)
    {
        var who = string.IsNullOrWhiteSpace(display) || display == name ? name : $"{display} ({name})";
        var time = DateTime.Now.ToString("HH:mm:ss");
        string title; string text;
        if (connected)
        {
            title = resumedOrLost ? "ПК снова на связи" : "ПК подключился";
            text = $"{who}\nIP: {ip}\nАудитория: {room}\nВремя: {time}";
            Text = $"🟢 Подключился: {who} · {ip} — Панель управления";
            AppendLog($"ПОДКЛЮЧЕНИЕ [{time}] {who}; IP {ip}; аудитория: {room}.");
        }
        else if (resumedOrLost)
        {
            title = "ПК перестал отвечать"; text = $"{who}\nIP: {ip}\nАудитория: {room}\nВремя: {time}";
            Text = $"🟠 Нет ответа: {who} · {ip} — Панель управления";
            AppendLog($"НЕТ ОТВЕТА [{time}] {who}; IP {ip}; аудитория: {room}.");
        }
        else
        {
            title = "ПК отключился"; text = $"{who}\nIP: {ip}\nАудитория: {room}\nВремя: {time}";
            Text = $"⚪ Отключился: {who} · {ip} — Панель управления";
            AppendLog($"ОТКЛЮЧЕНИЕ [{time}] {who}; IP {ip}; аудитория: {room}.");
        }
        _tray.ShowBalloonTip(6000, title, text, connected ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }
    private async Task SeedAuditAsync()
    {
        if (_monitor == null || _grant == null) return;
        try
        {
            var rows = (await _monitor.Request("audit.list", ("access_token", _grant), ("limit", 1)))!.AsArray();
            _lastAuditId = rows.Count > 0 && rows[0]!["id"] is JsonValue v && v.TryGetValue<long>(out var id) ? id : 0;
        }
        catch { _lastAuditId = 0; }
        _auditSeeded = true;
    }
    private async Task PollAuditAsync()
    {
        if (_monitor == null || _grant == null || !_auditSeeded) return;
        var rows = (await _monitor.Request("audit.list", ("access_token", _grant), ("limit", 300)))!.AsArray();
        var fresh = new List<(long Id, JsonObject Row)>();
        foreach (var n in rows.OfType<JsonObject>())
            if (n["id"] is JsonValue v && v.TryGetValue<long>(out var id) && id > _lastAuditId) fresh.Add((id, n));
        if (fresh.Count == 0) return;
        foreach (var item in fresh.OrderBy(x => x.Id))
        {
            var action = item.Row["action"]?.ToString() ?? "";
            if (action is "staff.login" or "staff.login.failed" or "staff.logout" or "staff.disconnected") NotifyAccountEvent(item.Row, action);
        }
        _lastAuditId = fresh.Max(x => x.Id);
    }
    private void NotifyAccountEvent(JsonObject row, string action)
    {
        var d = row["details"] as JsonObject;
        var login = d?["username"]?.ToString() ?? row["initiator_id"]?.ToString() ?? "неизвестно";
        var display = d?["display_name"]?.ToString() ?? login;
        var role = d?["role"]?.ToString() ?? row["initiator_role"]?.ToString() ?? "";
        var roleRu = role switch { "admin" => "Администратор", "teacher" => "Преподаватель", "agent" => "Агент ПК", _ => role };
        var ip = d?["ip"]?.ToString() ?? row["ip"]?.ToString() ?? "IP неизвестен";
        var who = display == login ? login : $"{display} ({login})";
        var time = DateTime.Now.ToString("HH:mm:ss");
        string title, head, line, log; ToolTipIcon icon;
        switch (action)
        {
            case "staff.login":
                title = "ВХОД ПОЛЬЗОВАТЕЛЯ"; head = $"🟢 Вошёл: {display} ({roleRu})"; line = "ВОШЁЛ"; log = $"ВХОД ПОЛЬЗОВАТЕЛЯ [{time}] {who}; роль: {roleRu}; IP: {ip}."; icon = ToolTipIcon.Info; break;
            case "staff.login.failed":
                title = "НЕУДАЧНЫЙ ВХОД"; head = $"🔴 Неудачный вход: {login}"; line = "ОШИБКА ВХОДА"; log = $"НЕУДАЧНЫЙ ВХОД [{time}] логин: {login}; IP: {ip}; {row["error"]}."; icon = ToolTipIcon.Warning; who = login; break;
            case "staff.disconnected":
                title = "СВЯЗЬ ПОТЕРЯНА"; head = $"🟠 Связь потеряна: {display} ({roleRu})"; line = "ОТКЛЮЧЁН АВАРИЙНО"; log = $"СВЯЗЬ ПОТЕРЯНА [{time}] {who}; роль: {roleRu}; IP: {ip}."; icon = ToolTipIcon.Warning; break;
            default:
                title = "ВЫХОД ПОЛЬЗОВАТЕЛЯ"; head = $"⚪ Вышел: {display} ({roleRu})"; line = "ВЫШЕЛ"; log = $"ВЫХОД ПОЛЬЗОВАТЕЛЯ [{time}] {who}; роль: {roleRu}; IP: {ip}."; icon = ToolTipIcon.Info; break;
        }
        var text = $"{who}\nРоль: {roleRu}\nIP: {ip}\nСобытие: {line}\nВремя: {time}";
        Text = $"{head} · {ip} — Панель управления";
        AppendLog(log);
        _tray.ShowBalloonTip(7000, title, text, icon);
    }
    private void PopulateTargets()
    {
        _cmbTarget.Items.Clear();
        if (_cmbTargetType.SelectedIndex == 0)
        {
            if (!IsLoggedIn || _staff == null) return;
            foreach (var x in _rooms) _cmbTarget.Items.Add(new PickItem(x["id"]!.ToString(), $"{x["number"]} · {x["name"]}"));
        }
        else if (_cmbTargetType.SelectedIndex == 1)
            foreach (var w in _workstations) _cmbTarget.Items.Add(new PickItem(w["id"]!.ToString(), $"{w["name"]} · {w["display_name"]} [{w["availability"]}]"));
        else _cmbTarget.Items.Add(new PickItem("", "Все ПК в разрешённых аудиториях"));
        if (_cmbTarget.Items.Count > 0) _cmbTarget.SelectedIndex = 0;
    }

    private async Task CreateClassroomAsync()
    {
        if (!IsLoggedIn) throw new InvalidOperationException("Сначала войдите администратором.");
        using var dlg = new ClassroomDialog(); if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var r = (await _staff!.Request("classroom.create", ("access_token", _grant), ("name", dlg.RoomName), ("number", dlg.RoomNumber)))!.AsObject(); AppendLog($"Создана аудитория {dlg.RoomNumber} «{dlg.RoomName}» ({r["id"]})."); await RefreshPcsAsync();
    }
    private async Task MakeKeyAsync()
    {
        if (!IsLoggedIn) throw new InvalidOperationException("Сначала войдите администратором.");
        if (_rooms.Count == 0) { MessageBox.Show(this, "Сначала создайте аудиторию.", "Ключ регистрации", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        using var pick = new RoomPickDialog(_rooms.Select(x => new PickItem(x["id"]!.ToString(), $"{x["number"]} · {x["name"]}")).ToList()); if (pick.ShowDialog(this) != DialogResult.OK) return;
        var r = (await _staff!.Request("registration_key.create", ("access_token", _grant), ("classroom_id", pick.Selected), ("ttl_seconds", 3600)))!.AsObject();
        using var show = new KeyDialog(r["key"]!.ToString(), r["expires_at"]!.ToString()); show.ShowDialog(this); AppendLog("Создан одноразовый ключ регистрации (действует 1 час).");
    }
    private async Task AddDemoPcAsync()
    {
        if (!IsLoggedIn) throw new InvalidOperationException("Сначала войдите администратором.");
        var rooms = (await _staff!.Request("classroom.list", ("access_token", _grant)))!.AsArray();
        JsonNode roomNode; if (rooms.Count == 0) roomNode = (await _staff.Request("classroom.create", ("access_token", _grant), ("name", "Учебная аудитория"), ("number", "101")))!; else roomNode = rooms[0]!;
        var roomId = roomNode["id"]!.ToString(); var rk = (await _staff.Request("registration_key.create", ("access_token", _grant), ("classroom_id", roomId), ("ttl_seconds", 120)))!.AsObject();
        CoreClient agent;
        if (_remoteMode) agent = new CoreClient(_txtRemoteHost.Text.Trim(), (int)_numRemotePort.Value, _txtRemoteCert.Text.Trim());
        else { var host = _cfg!.Host is "0.0.0.0" or "::" ? "127.0.0.1" : _cfg.Host; agent = new CoreClient(host, _server!.Port, _cfg.AllowPlaintextLocalhost ? null : _cfg.TlsCert); }
        var number = _agents.Count + 1; var pc = (await agent.Request("register.workstation", ("name", $"DEMO-{number:00}"), ("display_name", $"Учебный ПК {number:00}"), ("registration_key", rk["key"]!.ToString()), ("client_version", "demo-1.0"), ("modules", new { Screen = "1.0" })))!.AsObject();
        await agent.Request("workstation.login", ("workstation_id", pc["id"]!.ToString()), ("access_token", pc["access_token"]!.ToString()), ("client_version", "demo-1.0"), ("modules", new { Screen = "1.0" }));
        _agents.Add(new DemoAgent(agent, pc["id"]!.ToString(), pc["access_token"]!.ToString(), pc["name"]!.ToString(), new HashSet<string>())); AppendLog($"Подключён демо-агент {pc["name"]} в аудитории {roomNode["name"]}."); await RefreshPcsAsync();
    }
    private string? SelectedPc() => _gridPcs.CurrentRow?.Tag?.ToString();
    private async Task ApprovePcAsync() { if (!IsLoggedIn) throw new InvalidOperationException("Войдите администратором."); var id = SelectedPc() ?? throw new InvalidOperationException("Выберите ПК в таблице."); await _staff!.Request("workstation.approve", ("access_token", _grant), ("workstation_id", id)); AppendLog($"ПК {id} одобрен."); await RefreshPcsAsync(); }
    private async Task RevokePcAsync() { if (!IsLoggedIn) throw new InvalidOperationException("Войдите администратором."); var id = SelectedPc() ?? throw new InvalidOperationException("Выберите ПК в таблице."); await _staff!.Request("workstation.revoke", ("access_token", _grant), ("workstation_id", id)); AppendLog($"Доступ ПК {id} отозван."); await RefreshPcsAsync(); }
    private async Task RestorePcAsync() { if (!IsLoggedIn) throw new InvalidOperationException("Войдите администратором."); var id = SelectedPc() ?? throw new InvalidOperationException("Выберите ПК в таблице."); await _staff!.Request("workstation.restore_access", ("access_token", _grant), ("workstation_id", id)); AppendLog($"Доступ ПК {id} восстановлен."); await RefreshPcsAsync(); }

    private async Task SendCommandAsync()
    {
        if (!IsLoggedIn) throw new InvalidOperationException("Сначала войдите администратором.");
        var module = _txtModule.Text.Trim(); var action = _txtAction.Text.Trim(); if (module.Length == 0 || action.Length == 0) throw new InvalidOperationException("Укажите модуль и действие.");
        JsonNode? payload; try { payload = string.IsNullOrWhiteSpace(_txtPayload.Text) ? new JsonObject() : JsonNode.Parse(_txtPayload.Text); } catch (Exception ex) { throw new InvalidOperationException("Параметры должны быть корректным JSON: " + ex.Message); }
        if (payload is not JsonObject) throw new InvalidOperationException("Параметры команды должны быть JSON-объектом.");
        var choice = _cmbTarget.SelectedItem as PickItem ?? throw new InvalidOperationException("Выберите цель команды.");
        object target = _cmbTargetType.SelectedIndex switch { 0 => new { type = "classroom", id = choice.Id }, 1 => new { type = "workstation", id = choice.Id }, _ => new { type = "all" } };
        var g = (await _staff!.Request("command.send", ("access_token", _grant), ("module", module), ("action", action), ("mode", _cmbMode.SelectedItem!.ToString()), ("target", target), ("payload", payload)))!.AsObject();
        var counts = g["commands"]!.AsArray().GroupBy(c => c!["status"]?.ToString() ?? "?").Select(x => $"{x.Key}: {x.Count()}"); AppendLog($"Отправлена группа {g["id"]}: {module}/{action}. " + string.Join(", ", counts)); await RefreshCommandsAsync();
    }

    private async Task RefreshCommandsAsync()
    {
        if (!IsLoggedIn) return;
        var arr = (await _staff!.Request("command.list", ("access_token", _grant), ("limit", 250)))!.AsArray();
        var names = _workstations.ToDictionary(w => w["id"]!.ToString(), w => w["name"]!.ToString());
        _gridCommands.Rows.Clear();
        foreach (var n in arr.OfType<JsonObject>())
        {
            var pc = n["target_workstation_id"]?.ToString() ?? ""; var display = names.GetValueOrDefault(pc, pc.Length > 18 ? pc[..18] + "…" : pc);
            int i = _gridCommands.Rows.Add(n["group_id"]?.ToString(), n["created_at"]?.ToString(), display, n["module"]?.ToString(), n["action"]?.ToString(), n["mode"]?.ToString(), n["status"]?.ToString(), n["error"]?.ToString());
            _gridCommands.Rows[i].Tag = new CommandTag(n["group_id"]!.ToString(), pc, n["id"]!.ToString(), n["status"]!.ToString());
            if (n["status"]?.ToString() is "succeeded" or "applied") _gridCommands.Rows[i].DefaultCellStyle.ForeColor = Color.ForestGreen;
            else if (n["status"]?.ToString() is "failed" or "unavailable" or "timed_out" or "unknown") _gridCommands.Rows[i].DefaultCellStyle.ForeColor = Color.Firebrick;
        }
    }

    private async Task CancelSelectedAsync()
    {
        if (!IsLoggedIn) throw new InvalidOperationException("Войдите администратором.");
        if (_gridCommands.CurrentRow?.Tag is not CommandTag tag) throw new InvalidOperationException("Выберите команду в таблице.");
        await _staff!.Request("command.cancel", ("access_token", _grant), ("group_id", tag.GroupId)); AppendLog($"Группа {tag.GroupId} отменена (завершённые команды не меняются)."); await RefreshCommandsAsync();
    }

    private async Task RetrySelectedAsync()
    {
        if (!IsLoggedIn) throw new InvalidOperationException("Войдите администратором.");
        if (_gridCommands.CurrentRow?.Tag is not CommandTag tag) throw new InvalidOperationException("Выберите команду в таблице.");
        var r = (await _staff!.Request("command.retry", ("access_token", _grant), ("group_id", tag.GroupId), ("workstation_ids", new[] { tag.PcId })))!.AsObject();
        AppendLog($"Повтор создан для {tag.PcId}; новых команд: {r["retried"]!.AsArray().Count}."); await RefreshCommandsAsync();
    }

    private async Task RefreshAuditAsync()
    {
        if (!IsLoggedIn) return;
        var arr = (await _staff!.Request("audit.list", ("access_token", _grant), ("limit", 300)))!.AsArray();
        _gridAudit.Rows.Clear();
        foreach (var n in arr.OfType<JsonObject>())
            _gridAudit.Rows.Add(n["created_at"]?.ToString(), $"{n["initiator_role"]} / {n["initiator_id"]}", n["module"]?.ToString(), n["action"]?.ToString(), n["result"]?.ToString(), $"{n["target_type"]} {n["target_id"]}", n["details"]?.ToJsonString());
    }

    private async Task DemoTickAsync()
    {
        if (_timerBusy || _agents.Count == 0 || _closing) return; _timerBusy = true; var changed = false;
        try
        {
            foreach (var a in _agents.ToList())
            {
                try { await a.Client.Request("workstation.heartbeat", ("workstation_id", a.PcId), ("access_token", a.Access)); } catch { continue; }
                while (a.Client.Events.TryDequeue(out var ev))
                {
                    if ((string?)ev["event"] != "command") continue;
                    var payload = ev["payload"]!.AsObject(); var cmdId = payload["id"]!.ToString(); if (!a.Done.Add(cmdId)) continue;
                    try
                    {
                        await a.Client.Request("command.status", ("workstation_id", a.PcId), ("access_token", a.Access), ("command_id", cmdId), ("status", "acknowledged"));
                        await a.Client.Request("command.status", ("workstation_id", a.PcId), ("access_token", a.Access), ("command_id", cmdId), ("status", "running"));
                        await a.Client.Request("command.status", ("workstation_id", a.PcId), ("access_token", a.Access), ("command_id", cmdId), ("status", "succeeded"), ("result", new { simulated = true, module = payload["module"]?.ToString(), action = payload["action"]?.ToString() }));
                        AppendLog($"Демо-ПК {a.Name} выполнил {payload["module"]}/{payload["action"]} (команда {cmdId})."); changed = true;
                    }
                    catch (Exception ex) { AppendLog($"Демо-ПК {a.Name}: {ex.Message}"); }
                }
            }
            if (changed && IsLoggedIn) { await RefreshCommandsAsync(); await RefreshAuditAsync(); }
        }
        finally { _timerBusy = false; }
    }

    private void Shutdown()
    {
        if (_closing) return; _closing = true; _timer.Stop(); _presenceTimer.Stop();
        try { _tray.Visible = false; _tray.Dispose(); foreach (var a in _agents) a.Client.DisposeAsync().AsTask().GetAwaiter().GetResult(); if (_monitor != null) _monitor.DisposeAsync().AsTask().GetAwaiter().GetResult(); if (_staff != null) _staff.DisposeAsync().AsTask().GetAwaiter().GetResult(); _server?.DisposeAsync().AsTask().GetAwaiter().GetResult(); _manager?.Dispose(); } catch { }
    }
}

public sealed class ClassroomDialog : Form
{
    private readonly TextBox _name = new() { Text = "Учебная аудитория" }; private readonly TextBox _number = new() { Text = "101" };
    public string RoomName => _name.Text.Trim(); public string RoomNumber => _number.Text.Trim();
    public ClassroomDialog()
    {
        Text = "Новая аудитория"; FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent; MaximizeBox = MinimizeBox = false; ClientSize = new Size(390, 165); Font = new Font("Segoe UI", 10);
        Controls.Add(new Label { Text = "Название:", Location = new Point(20, 25), AutoSize = true }); _name.Location = new Point(105, 22); _name.Width = 250; Controls.Add(_name);
        Controls.Add(new Label { Text = "Номер:", Location = new Point(20, 67), AutoSize = true }); _number.Location = new Point(105, 64); _number.Width = 130; Controls.Add(_number);
        var ok = new Button { Text = "Создать", DialogResult = DialogResult.OK, Location = new Point(190, 112), Size = new Size(105, 34) }; var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Location = new Point(305, 112), Size = new Size(70, 34) }; AcceptButton = ok; CancelButton = cancel; Controls.Add(ok); Controls.Add(cancel);
        FormClosing += (_, e) => { if (DialogResult == DialogResult.OK && (RoomName.Length == 0 || RoomNumber.Length == 0)) { e.Cancel = true; MessageBox.Show(this, "Заполните название и номер."); } };
    }
}

public sealed class RoomPickDialog : Form
{
    private readonly ComboBox _combo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    public string? Selected => (_combo.SelectedItem as PickItem)?.Id;
    public RoomPickDialog(System.Collections.IEnumerable items)
    {
        Text = "Выберите аудиторию"; FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent; MaximizeBox = MinimizeBox = false; ClientSize = new Size(390, 115); Font = new Font("Segoe UI", 10); _combo.Location = new Point(20, 22); _combo.Width = 350; foreach (var i in items) _combo.Items.Add(i); if (_combo.Items.Count > 0) _combo.SelectedIndex = 0; Controls.Add(_combo);
        var ok = new Button { Text = "Выбрать", DialogResult = DialogResult.OK, Location = new Point(195, 67), Size = new Size(100, 32) }; var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Location = new Point(305, 67), Size = new Size(70, 32) }; AcceptButton = ok; CancelButton = cancel; Controls.Add(ok); Controls.Add(cancel);
    }
}

public sealed class KeyDialog : Form
{
    public KeyDialog(string key, string expires)
    {
        Text = "Ключ регистрации создан"; FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent; MaximizeBox = MinimizeBox = false; ClientSize = new Size(650, 155); Font = new Font("Segoe UI", 10);
        var value = new TextBox { Text = key, ReadOnly = true, Location = new Point(20, 25), Width = 610, Font = new Font("Consolas", 11) }; Controls.Add(new Label { Text = "Передайте ключ на регистрируемый ПК:", Location = new Point(20, 3), AutoSize = true }); Controls.Add(value);
        var copy = new Button { Text = "Скопировать ключ", Location = new Point(20, 76), Size = new Size(175, 36) }; copy.Click += (_, _) => { Clipboard.SetText(key); copy.Text = "Скопировано ✓"; }; Controls.Add(copy);
        var ok = new Button { Text = "Готово", DialogResult = DialogResult.OK, Location = new Point(535, 76), Size = new Size(95, 36) }; AcceptButton = ok; Controls.Add(ok);
        Controls.Add(new Label { Text = "Действует до (UTC): " + expires + ". Ключ одноразовый.", Location = new Point(210, 84), AutoSize = true, ForeColor = Color.DimGray });
    }
}
