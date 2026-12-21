using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClassroomServer;

public sealed class ServerConfig
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 7443;
    [JsonPropertyName("db_path")] public string DbPath { get; set; } = "data/manager.sqlite3";
    [JsonPropertyName("tls_cert")] public string? TlsCert { get; set; }
    [JsonPropertyName("tls_key")] public string? TlsKey { get; set; }
    [JsonPropertyName("allow_plaintext_localhost")] public bool AllowPlaintextLocalhost { get; set; }
    [JsonPropertyName("auto_approve_workstations")] public bool AutoApproveWorkstations { get; set; }
    [JsonPropertyName("heartbeat_interval")] public int HeartbeatInterval { get; set; } = 10;
    [JsonPropertyName("heartbeat_timeout")] public int HeartbeatTimeout { get; set; } = 30;
    [JsonPropertyName("default_command_ttl")] public int DefaultCommandTtl { get; set; } = 300;
    [JsonPropertyName("max_deferred_ttl")] public int MaxDeferredTtl { get; set; } = 86400;
    [JsonPropertyName("max_frame_bytes")] public int MaxFrameBytes { get; set; } = 65536;
    [JsonPropertyName("max_connections")] public int MaxConnections { get; set; } = 512;
    [JsonPropertyName("rate_limit_per_sec")] public int RateLimitPerSec { get; set; } = 100;
    [JsonPropertyName("file_threshold_bytes")] public long FileThresholdBytes { get; set; } = 10 * 1024 * 1024;
    [JsonPropertyName("vps_storage_dir")] public string VpsStorageDir { get; set; } = "data/vps";
    [JsonPropertyName("vps_quota_bytes")] public long VpsQuotaBytes { get; set; } = 1024L * 1024 * 1024;
    [JsonPropertyName("vps_retention_hours")] public int VpsRetentionHours { get; set; } = 24;
    [JsonPropertyName("technical_log_dir")] public string TechnicalLogDir { get; set; } = "data/logs";
    [JsonPropertyName("technical_log_retention_days")] public int TechnicalLogRetentionDays { get; set; } = 14;
    [JsonPropertyName("backup_dir")] public string BackupDir { get; set; } = "data/backups";
    [JsonPropertyName("backup_keep")] public int BackupKeep { get; set; } = 7;
    [JsonPropertyName("backup_interval_hours")] public int BackupIntervalHours { get; set; } = 24;
    [JsonPropertyName("staff_session_ttl")] public int StaffSessionTtl { get; set; } = 28800;

    public static ServerConfig Load(string path) =>
        JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidOperationException("Пустая конфигурация");

    public void Validate()
    {
        if (Port is < 1 or > 65535) throw new InvalidOperationException("port вне диапазона");
        if (HeartbeatInterval < 1 || HeartbeatTimeout <= HeartbeatInterval) throw new InvalidOperationException("heartbeat_timeout должен быть больше heartbeat_interval");
        if (MaxFrameBytes < 1024) throw new InvalidOperationException("max_frame_bytes слишком мал");
        if (string.IsNullOrEmpty(TlsCert) != string.IsNullOrEmpty(TlsKey)) throw new InvalidOperationException("tls_cert и tls_key задаются вместе");
        if (string.IsNullOrEmpty(TlsCert) && !AllowPlaintextLocalhost) throw new InvalidOperationException("Нужен TLS или allow_plaintext_localhost для localhost");
        if (AllowPlaintextLocalhost && Host is not ("127.0.0.1" or "::1" or "localhost")) throw new InvalidOperationException("Открытый текст только на loopback");
        if (DefaultCommandTtl < 1 || HeartbeatTimeout < 3) throw new InvalidOperationException("Некорректный тайм-аут");
    }
}
