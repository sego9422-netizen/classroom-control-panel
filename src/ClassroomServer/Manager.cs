using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace ClassroomServer;

/// <summary>Единственный слой доступа к SQLite. Core не использует SqliteConnection напрямую.</summary>
public sealed partial class Manager : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();
    private readonly int _iterations;
    public string DbPath { get; }
    public static readonly string[] ActiveStates = ["queued","deferred","dispatched","acknowledged","running"];
    public static readonly string[] TerminalStates = ["succeeded","failed","timed_out","cancelled","unavailable","unknown"];

    public Manager(string dbPath, int iterations = 210000)
    {
        DbPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        _iterations = iterations;
        _db = new SqliteConnection($"Data Source={DbPath};Mode=ReadWriteCreate;Cache=Shared;Foreign Keys=True");
        _db.Open();
        ExecRaw("PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=30000;");
        Migrate();
    }
    public void Dispose() => _db.Dispose();
    public SqliteConnection Connection => _db;

    private void ExecRaw(string sql)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
        }
    }
    public int Exec(string sql, params (string, object?)[] ps)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand(); cmd.CommandText = sql;
            foreach (var (k,v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            return cmd.ExecuteNonQuery();
        }
    }
    public Dictionary<string, object?>? One(string sql, params (string, object?)[] ps)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand(); cmd.CommandText = sql;
            foreach (var (k,v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            using var r = cmd.ExecuteReader(); if (!r.Read()) return null;
            var d = new Dictionary<string, object?>();
            for (int i=0;i<r.FieldCount;i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            return d;
        }
    }
    public List<Dictionary<string, object?>> Many(string sql, params (string, object?)[] ps)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand(); cmd.CommandText = sql;
            foreach (var (k,v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            using var r = cmd.ExecuteReader(); var list = new List<Dictionary<string, object?>>();
            while (r.Read()) { var d = new Dictionary<string, object?>(); for (int i=0;i<r.FieldCount;i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i); list.Add(d); }
            return list;
        }
    }
    private T Tx<T>(Func<T> action)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            try { var result = action(); tx.Commit(); return result; }
            catch { tx.Rollback(); throw; }
        }
    }
    private void Tx(Action action) => Tx<object?>(() => { action(); return null; });

    private void Migrate()
    {
        ExecRaw("CREATE TABLE IF NOT EXISTS schema_migrations(version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL)");
        var current = Convert.ToInt32(One("SELECT COALESCE(MAX(version),0) v FROM schema_migrations")!["v"]);
        if (current >= 1) return;
        ExecRaw("""
BEGIN IMMEDIATE;
CREATE TABLE roles (name TEXT PRIMARY KEY);
CREATE TABLE permissions (name TEXT PRIMARY KEY);
CREATE TABLE role_permissions (role TEXT NOT NULL REFERENCES roles(name), permission TEXT NOT NULL REFERENCES permissions(name), PRIMARY KEY(role,permission));
INSERT INTO roles VALUES ('admin'),('teacher'),('agent');
INSERT INTO permissions VALUES ('workstation.view'),('classroom.view'),('telemetry.view'),('event.subscribe'),('command.send'),('screen.request'),('power.manage'),('policy.manage'),('file.manage'),('classroom.control'),('admin.terminal'),('software.manage'),('workstation.register'),('user.manage'),('rights.manage'),('audit.view'),('settings.manage');
INSERT INTO role_permissions SELECT 'admin',name FROM permissions;
INSERT INTO role_permissions VALUES ('teacher','workstation.view'),('teacher','classroom.view'),('teacher','telemetry.view'),('teacher','event.subscribe'),('teacher','command.send'),('teacher','screen.request'),('teacher','power.manage'),('teacher','policy.manage'),('teacher','file.manage'),('teacher','classroom.control');
CREATE TABLE users (id TEXT PRIMARY KEY, username TEXT NOT NULL, display_name TEXT NOT NULL, password_hash TEXT NOT NULL, role TEXT NOT NULL REFERENCES roles(name), status TEXT NOT NULL DEFAULT 'active' CHECK(status IN ('active','disabled')), created_at TEXT NOT NULL, last_login_at TEXT, deleted_at TEXT);
CREATE UNIQUE INDEX users_login_uq ON users(username) WHERE deleted_at IS NULL;
CREATE TABLE user_classrooms (user_id TEXT NOT NULL REFERENCES users(id), classroom_id TEXT NOT NULL, PRIMARY KEY(user_id,classroom_id));
CREATE TABLE classrooms (id TEXT PRIMARY KEY, name TEXT NOT NULL, number TEXT NOT NULL, width REAL NOT NULL DEFAULT 1000, height REAL NOT NULL DEFAULT 600, canvas_json TEXT NOT NULL DEFAULT '{}', objects_json TEXT NOT NULL DEFAULT '[]', created_at TEXT NOT NULL, updated_at TEXT NOT NULL, deleted_at TEXT);
CREATE TABLE workstations (id TEXT PRIMARY KEY, name TEXT NOT NULL, display_name TEXT NOT NULL, classroom_id TEXT REFERENCES classrooms(id), registration_status TEXT NOT NULL CHECK(registration_status IN ('pending','active','disabled')), availability TEXT NOT NULL DEFAULT 'offline' CHECK(availability IN ('online','offline','unresponsive')), registration_method TEXT NOT NULL, auth_token_hash TEXT NOT NULL, os_info TEXT, mac_address TEXT, ip_address TEXT, client_version TEXT, modules_json TEXT NOT NULL DEFAULT '{}', registered_at TEXT NOT NULL, last_seen_at TEXT, deleted_at TEXT);
CREATE INDEX workstations_classroom_idx ON workstations(classroom_id);
CREATE TABLE registration_keys (id TEXT PRIMARY KEY, key_hash TEXT NOT NULL UNIQUE, classroom_id TEXT, created_by TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT, used_by_workstation TEXT);
CREATE TABLE policies (id TEXT PRIMARY KEY, name TEXT NOT NULL, type TEXT NOT NULL, schema_version INTEGER NOT NULL DEFAULT 1, current_revision_id TEXT, created_by TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, deleted_at TEXT);
CREATE TABLE policy_revisions (id TEXT PRIMARY KEY, policy_id TEXT NOT NULL REFERENCES policies(id), revision INTEGER NOT NULL, desired_json TEXT NOT NULL, author_id TEXT NOT NULL, created_at TEXT NOT NULL, UNIQUE(policy_id,revision));
CREATE TABLE policy_assignments (id TEXT PRIMARY KEY, policy_id TEXT NOT NULL REFERENCES policies(id), target_type TEXT NOT NULL CHECK(target_type IN ('workstation','classroom')), target_id TEXT NOT NULL, revision_id TEXT NOT NULL REFERENCES policy_revisions(id), created_by TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT, revoked_at TEXT);
CREATE INDEX policy_assignments_target_idx ON policy_assignments(target_type,target_id);
CREATE TABLE policy_states (policy_id TEXT NOT NULL, workstation_id TEXT NOT NULL, desired_revision TEXT NOT NULL, desired_json TEXT NOT NULL, reported_json TEXT, reported_revision TEXT, status TEXT NOT NULL DEFAULT 'pending', error TEXT, updated_at TEXT NOT NULL, applied_at TEXT, PRIMARY KEY(policy_id,workstation_id));
CREATE TABLE command_groups (id TEXT PRIMARY KEY, initiator_id TEXT NOT NULL, module TEXT NOT NULL, action TEXT NOT NULL, mode TEXT NOT NULL CHECK(mode IN ('Immediate','Deferred')), created_at TEXT NOT NULL, expires_at TEXT NOT NULL, cancelled_at TEXT);
CREATE TABLE commands (id TEXT PRIMARY KEY, group_id TEXT NOT NULL REFERENCES command_groups(id), initiator_id TEXT NOT NULL, target_workstation_id TEXT NOT NULL REFERENCES workstations(id), module TEXT NOT NULL, action TEXT NOT NULL, payload_json TEXT NOT NULL DEFAULT '{}', status TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, dispatched_at TEXT, acknowledged_at TEXT, started_at TEXT, completed_at TEXT, result_json TEXT, error TEXT, updated_at TEXT NOT NULL);
CREATE INDEX commands_group_idx ON commands(group_id); CREATE INDEX commands_status_idx ON commands(status);
CREATE TABLE events (id TEXT PRIMARY KEY, type TEXT NOT NULL, source_id TEXT, classroom_id TEXT, payload_json TEXT NOT NULL DEFAULT '{}', created_at TEXT NOT NULL);
CREATE INDEX events_created_idx ON events(created_at);
CREATE TABLE inventory (workstation_id TEXT PRIMARY KEY, collected_at TEXT NOT NULL, hardware_json TEXT NOT NULL DEFAULT '{}', software_json TEXT NOT NULL DEFAULT '[]', changes_json TEXT NOT NULL DEFAULT '[]', critical_events_json TEXT NOT NULL DEFAULT '[]');
CREATE TABLE transfers (id TEXT PRIMARY KEY, initiator_id TEXT NOT NULL, sender_workstation_id TEXT, receiver_workstation_id TEXT, filename TEXT NOT NULL, size_bytes INTEGER NOT NULL, sha256 TEXT NOT NULL, transport TEXT NOT NULL, status TEXT NOT NULL, progress_percent INTEGER NOT NULL DEFAULT 0, expires_at TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, error TEXT);
CREATE TABLE transfer_files (transfer_id TEXT PRIMARY KEY REFERENCES transfers(id), storage_name TEXT NOT NULL, uploaded_bytes INTEGER NOT NULL DEFAULT 0);
CREATE TABLE audit_logs (id INTEGER PRIMARY KEY AUTOINCREMENT, created_at TEXT NOT NULL, initiator_id TEXT, initiator_role TEXT, action TEXT NOT NULL, module TEXT NOT NULL, target_type TEXT, target_id TEXT, result TEXT NOT NULL, details_json TEXT NOT NULL DEFAULT '{}', error TEXT, related_ids_json TEXT NOT NULL DEFAULT '[]');
CREATE INDEX audit_created_idx ON audit_logs(created_at);
CREATE TABLE audit_purge_context (token TEXT PRIMARY KEY);
CREATE TRIGGER audit_no_update BEFORE UPDATE ON audit_logs BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
CREATE TRIGGER audit_no_delete BEFORE DELETE ON audit_logs WHEN NOT EXISTS (SELECT 1 FROM audit_purge_context) BEGIN SELECT RAISE(ABORT,'audit is append-only'); END;
CREATE TABLE settings (key TEXT PRIMARY KEY, value_json TEXT NOT NULL, updated_at TEXT NOT NULL, updated_by TEXT);
INSERT INTO settings VALUES ('retention.main_entities','-1','2026-01-01T00:00:00.000000Z',NULL),('retention.policy_revisions','90','2026-01-01T00:00:00.000000Z',NULL),('retention.commands','30','2026-01-01T00:00:00.000000Z',NULL),('retention.audit','180','2026-01-01T00:00:00.000000Z',NULL),('retention.technical_logs','14','2026-01-01T00:00:00.000000Z',NULL),('retention.vps_files_hours','24','2026-01-01T00:00:00.000000Z',NULL),('backup.keep','7','2026-01-01T00:00:00.000000Z',NULL),('backup.interval_hours','24','2026-01-01T00:00:00.000000Z',NULL),('file.vps_threshold_bytes','10485760','2026-01-01T00:00:00.000000Z',NULL);
INSERT INTO schema_migrations VALUES (1,'2026-01-01T00:00:00.000000Z');
COMMIT;
""");
    }
    public int SchemaVersion => Convert.ToInt32(One("SELECT COALESCE(MAX(version),0) v FROM schema_migrations")!["v"]);

    // ---- users, permissions, classrooms, workstations ----
    private Dictionary<string,object?> UserRow(Dictionary<string,object?> r)
    {
        r.Remove("password_hash");
        r["classroom_ids"] = Many("SELECT classroom_id FROM user_classrooms WHERE user_id=$u ORDER BY classroom_id", ("$u",r["id"])).Select(x => x["classroom_id"]).ToList();
        return r;
    }
    public Dictionary<string,object?> CreateUser(string username, string displayName, string password, string role, IEnumerable<string>? classrooms=null)
    {
        username = username.Trim().ToLowerInvariant();
        if (username.Length==0 || username.Any(char.IsWhiteSpace)) throw new AppException("validation_error","Некорректное имя входа");
        if (role is not ("admin" or "teacher")) throw new AppException("validation_error","Роль: admin или teacher");
        var id=Util.NewId("usr_"); var now=Util.Iso(); var hash=Util.HashPassword(password,_iterations);
        try { Tx(() => { Exec("INSERT INTO users(id,username,display_name,password_hash,role,status,created_at) VALUES($id,$u,$d,$p,$r,'active',$t)",("$id",id),("$u",username),("$d",displayName),("$p",hash),("$r",role),("$t",now));
            foreach(var room in (classrooms??[]).Distinct()) { if(One("SELECT 1 x FROM classrooms WHERE id=$r AND deleted_at IS NULL",("$r",room))==null) throw new AppException("not_found","Аудитория не найдена",404); Exec("INSERT INTO user_classrooms VALUES($u,$r)",("$u",id),("$r",room)); } }); }
        catch (SqliteException ex) when (ex.SqliteErrorCode==19) { throw new AppException("conflict","Пользователь уже существует",409); }
        return UserRow(One("SELECT * FROM users WHERE id=$i",("$i",id))!);
    }
    public Dictionary<string,object?>? GetUserByUsername(string u, bool includeDeleted=false) { var r=One("SELECT * FROM users WHERE username=$u"+(includeDeleted?"":" AND deleted_at IS NULL"),("$u",u.ToLowerInvariant())); return r==null?null:UserRow(r); }
    public Dictionary<string,object?> GetUser(string id) { var r=One("SELECT * FROM users WHERE id=$i AND deleted_at IS NULL",("$i",id))??throw new AppException("not_found","Пользователь не найден",404); return UserRow(r); }
    public List<Dictionary<string,object?>> ListUsers(bool includeDeleted=false) => Many("SELECT * FROM users"+(includeDeleted?"":" WHERE deleted_at IS NULL")+" ORDER BY username").Select(UserRow).ToList();
    public Dictionary<string,object?> AuthenticateUser(string username,string password)
    {
        var raw=One("SELECT * FROM users WHERE username=$u AND deleted_at IS NULL",("$u",username.ToLowerInvariant()));
        if(raw==null || raw["status"] as string!="active" || !Util.VerifyPassword(password,(string)raw["password_hash"]!)) throw new AppException("authentication_failed","Неверное имя входа или пароль",401);
        Exec("UPDATE users SET last_login_at=$t WHERE id=$i",("$t",Util.Iso()),("$i",raw["id"])); return UserRow(raw);
    }
    public Dictionary<string,object?> UpdateUser(string id, string? displayName=null,string? role=null,string? status=null,string? password=null,IEnumerable<string>? rooms=null)
    {
        return Tx(() => {
            if(One("SELECT 1 x FROM users WHERE id=$i AND deleted_at IS NULL",("$i",id))==null) throw new AppException("not_found","Пользователь не найден",404);
            if(displayName!=null) Exec("UPDATE users SET display_name=$v WHERE id=$i",("$v",displayName),("$i",id));
            if(role!=null) { if(role is not ("admin" or "teacher")) throw new AppException("validation_error","Некорректная роль"); Exec("UPDATE users SET role=$v WHERE id=$i",("$v",role),("$i",id)); }
            if(status!=null) { if(status is not ("active" or "disabled")) throw new AppException("validation_error","Некорректный статус"); Exec("UPDATE users SET status=$v WHERE id=$i",("$v",status),("$i",id)); }
            if(password!=null) Exec("UPDATE users SET password_hash=$v WHERE id=$i",("$v",Util.HashPassword(password,_iterations)),("$i",id));
            if(rooms!=null) { Exec("DELETE FROM user_classrooms WHERE user_id=$i",("$i",id)); foreach(var room in rooms.Distinct()) Exec("INSERT INTO user_classrooms VALUES($u,$r)",("$u",id),("$r",room)); }
            return UserRow(One("SELECT * FROM users WHERE id=$i",("$i",id))!);
        });
    }
    public void DeleteUser(string id) { if(Exec("UPDATE users SET deleted_at=$t,status='disabled' WHERE id=$i AND deleted_at IS NULL",("$t",Util.Iso()),("$i",id))==0) throw new AppException("not_found","Пользователь не найден",404); }
    public Dictionary<string,object?> RestoreUser(string id) { if(Exec("UPDATE users SET deleted_at=NULL,status='active' WHERE id=$i AND deleted_at IS NOT NULL",("$i",id))==0) throw new AppException("not_found","Удалённый пользователь не найден",404); return GetUser(id); }
    public bool HasPermission(string role,string permission) => One("SELECT 1 x FROM role_permissions WHERE role=$r AND permission=$p",("$r",role),("$p",permission))!=null;
    public List<string> PermissionsFor(string role) => Many("SELECT permission FROM role_permissions WHERE role=$r ORDER BY permission",("$r",role)).Select(r=>(string)r["permission"]!).ToList();

    private Dictionary<string,object?> ClassroomRow(Dictionary<string,object?> r) { r["canvas"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["canvas_json"]!); r["objects"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["objects_json"]!); r.Remove("canvas_json"); r.Remove("objects_json"); return r; }
    public Dictionary<string,object?> CreateClassroom(string name,string number,double width=1000,double height=600)
    { var id=Util.NewId("room_"); var t=Util.Iso(); Exec("INSERT INTO classrooms(id,name,number,width,height,created_at,updated_at) VALUES($i,$n,$no,$w,$h,$t,$t)",("$i",id),("$n",name),("$no",number),("$w",width),("$h",height),("$t",t)); return GetClassroom(id); }
    public Dictionary<string,object?> GetClassroom(string id,bool includeDeleted=false) => ClassroomRow(One("SELECT * FROM classrooms WHERE id=$i"+(includeDeleted?"":" AND deleted_at IS NULL"),("$i",id))??throw new AppException("not_found","Аудитория не найдена",404));
    public List<Dictionary<string,object?>> ListClassrooms(bool includeDeleted=false) => Many("SELECT * FROM classrooms"+(includeDeleted?"":" WHERE deleted_at IS NULL")+" ORDER BY number").Select(ClassroomRow).ToList();
    public void DeleteClassroom(string id) { if(Many("SELECT 1 x FROM workstations WHERE classroom_id=$r AND registration_status='active' AND deleted_at IS NULL",("$r",id)).Count>0) throw new AppException("conflict","В аудитории есть активные ПК",409); if(Exec("UPDATE classrooms SET deleted_at=$t WHERE id=$r AND deleted_at IS NULL",("$t",Util.Iso()),("$r",id))==0) throw new AppException("not_found","Аудитория не найдена",404); }
    public Dictionary<string,object?> RestoreClassroom(string id) { Exec("UPDATE classrooms SET deleted_at=NULL WHERE id=$i",("$i",id)); return GetClassroom(id); }

    private Dictionary<string,object?> WsRow(Dictionary<string,object?> r) { r.Remove("auth_token_hash"); r["modules"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["modules_json"]!); r.Remove("modules_json"); return r; }
    public Dictionary<string,object?> CreateRegistrationKey(string createdBy,string? classroomId,int ttl)
    { if(ttl is <1 or >2592000) throw new AppException("validation_error","ttl_seconds вне диапазона"); var raw="rk_"+Util.Token(); var id=Util.NewId("key_"); var exp=Util.Iso(DateTimeOffset.UtcNow.AddSeconds(ttl)); Exec("INSERT INTO registration_keys(id,key_hash,classroom_id,created_by,created_at,expires_at) VALUES($i,$h,$r,$c,$t,$e)",("$i",id),("$h",Util.HashToken(raw)),("$r",classroomId),("$c",createdBy),("$t",Util.Iso()),("$e",exp)); return new(){["id"]=id,["key"]=raw,["classroom_id"]=classroomId,["expires_at"]=exp}; }
    public Dictionary<string,object?> RegisterWorkstation(string name,string displayName,string? classroomId,string? regKey=null,string? version=null,string? os=null,string? ip=null)
    {
        if(string.IsNullOrWhiteSpace(name)||string.IsNullOrWhiteSpace(displayName)) throw new AppException("validation_error","Имя ПК обязательно");
        var raw=Util.Token(); var id=Util.NewId("pc_"); var now=Util.Iso(); string method="admin_approval",status="pending";
        Tx(() => {
            if(regKey!=null) { var k=One("SELECT * FROM registration_keys WHERE key_hash=$h",("$h",Util.HashToken(regKey))); if(k==null||k["used_at"]!=null||Util.ParseIso((string)k["expires_at"]!)<=DateTimeOffset.UtcNow) throw new AppException("authentication_failed","Ключ регистрации недействителен или истёк",401); classroomId??=(string?)k["classroom_id"]; method="registration_key"; status="active"; Exec("UPDATE registration_keys SET used_at=$t,used_by_workstation=$w WHERE id=$i",("$t",now),("$w",id),("$i",k["id"])); }
            if(classroomId!=null && One("SELECT 1 x FROM classrooms WHERE id=$r AND deleted_at IS NULL",("$r",classroomId))==null) throw new AppException("not_found","Аудитория не найдена",404);
            Exec("INSERT INTO workstations(id,name,display_name,classroom_id,registration_status,availability,registration_method,auth_token_hash,os_info,ip_address,client_version,registered_at,last_seen_at) VALUES($i,$n,$d,$r,$s,'offline',$m,$h,$o,$ip,$v,$t,$t)",("$i",id),("$n",name),("$d",displayName),("$r",classroomId),("$s",status),("$m",method),("$h",Util.HashToken(raw)),("$o",os),("$ip",ip),("$v",version),("$t",now));
        });
        var r=WsRow(One("SELECT * FROM workstations WHERE id=$i",("$i",id))!); r["access_token"]=raw; return r;
    }
    public Dictionary<string,object?> GetWorkstation(string id,bool includeDeleted=false) => WsRow(One("SELECT * FROM workstations WHERE id=$i"+(includeDeleted?"":" AND deleted_at IS NULL"),("$i",id))??throw new AppException("not_found","Рабочая станция не найдена",404));
    public List<Dictionary<string,object?>> ListWorkstations(string? classroom=null,bool includeDeleted=false) => Many("SELECT * FROM workstations WHERE 1=1"+(includeDeleted?"":" AND deleted_at IS NULL")+(classroom!=null?" AND classroom_id=$r":"")+" ORDER BY name",("$r",classroom)).Select(WsRow).ToList();
    public Dictionary<string,object?> AuthenticateWorkstation(string id,string token) { var raw=One("SELECT * FROM workstations WHERE id=$i AND deleted_at IS NULL",("$i",id)); if(raw==null||(string?)raw["registration_status"]!="active"||!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(Util.HashToken(token)),System.Text.Encoding.UTF8.GetBytes((string)raw["auth_token_hash"]!))) throw new AppException("authentication_failed","ПК не зарегистрирован или доступ отозван",401); return WsRow(raw); }
    public Dictionary<string,object?> SetWorkstationStatus(string id,string status) { if(Exec("UPDATE workstations SET registration_status=$s,availability=CASE WHEN $s='disabled' THEN 'offline' ELSE availability END WHERE id=$i AND deleted_at IS NULL",("$s",status),("$i",id))==0) throw new AppException("not_found","ПК не найден",404); return GetWorkstation(id); }
    public void UpdatePresence(string id,string? availability=null,string? clientVersion=null,string? modules=null,string? ip=null,bool seen=false)
    { var sets=new List<string>(); var ps=new List<(string,object?)>(); if(availability!=null){sets.Add("availability=$a");ps.Add(("$a",availability));} if(clientVersion!=null){sets.Add("client_version=$v");ps.Add(("$v",clientVersion));} if(modules!=null){sets.Add("modules_json=$m");ps.Add(("$m",modules));} if(ip!=null){sets.Add("ip_address=$ip");ps.Add(("$ip",ip));} if(seen){sets.Add("last_seen_at=$t");ps.Add(("$t",Util.Iso()));} if(sets.Count>0) Exec("UPDATE workstations SET "+string.Join(",",sets)+" WHERE id=$i",ps.Append(("$i",id)).ToArray()); }
    public void DeleteWorkstation(string id)=>Exec("UPDATE workstations SET deleted_at=$t,registration_status='disabled',availability='offline' WHERE id=$i",("$t",Util.Iso()),("$i",id));
    public Dictionary<string,object?> RestoreWorkstation(string id) { Exec("UPDATE workstations SET deleted_at=NULL,registration_status='disabled',availability='offline' WHERE id=$i",("$i",id)); return GetWorkstation(id); }

    // ---- audit, settings, retention ----
    public long AppendAudit(string action,string module,string result,string? initiatorId=null,string? role=null,string? targetType=null,string? targetId=null,object? details=null,string? error=null,string? createdAt=null)
    {
        var safe=Util.Redact(Util.Node(details??new Dictionary<string,object?>()));
        Exec("INSERT INTO audit_logs(created_at,initiator_id,initiator_role,action,module,target_type,target_id,result,details_json,error) VALUES($t,$i,$r,$a,$m,$tt,$ti,$res,$d,$e)",("$t",createdAt??Util.Iso()),("$i",initiatorId),("$r",role),("$a",action),("$m",module),("$tt",targetType),("$ti",targetId),("$res",result),("$d",safe?.ToJsonString()??"{}"),("$e",error));
        return Convert.ToInt64(One("SELECT last_insert_rowid() x")!["x"]);
    }
    public List<Dictionary<string,object?>> ListAudit(int limit=100,int offset=0,string? action=null)
    {
        var rows=Many("SELECT * FROM audit_logs WHERE ($a IS NULL OR action=$a) ORDER BY id DESC LIMIT $l OFFSET $o",("$a",action),("$l",limit),("$o",offset));
        foreach(var r in rows){ r["details"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["details_json"]!); r.Remove("details_json"); } return rows;
    }
    public long? GetSetting(string key) { var x=One("SELECT value_json FROM settings WHERE key=$k",("$k",key)); return x==null?null:long.Parse((string)x["value_json"]!); }
    public void SetSetting(string key,long value,string? user=null)
    {
        if(key.StartsWith("retention.")) { var allowed=new[]{"retention.main_entities","retention.policy_revisions","retention.commands","retention.audit","retention.technical_logs","retention.vps_files_hours"}; if(!allowed.Contains(key)) throw new AppException("validation_error","Неизвестная категория хранения"); if(key=="retention.main_entities"&&value!=-1) throw new AppException("validation_error","Основные сущности хранятся бессрочно"); if(value!=-1&&value<=0) throw new AppException("validation_error","Срок > 0 или -1"); }
        else if(value<0) throw new AppException("validation_error","Значение не может быть отрицательным");
        Exec("INSERT INTO settings(key,value_json,updated_at,updated_by) VALUES($k,$v,$t,$u) ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json,updated_at=excluded.updated_at,updated_by=excluded.updated_by",("$k",key),("$v",value.ToString()),("$t",Util.Iso()),("$u",user));
    }
    public Dictionary<string,long> Retention() => new(){["main_entities"]=GetSetting("retention.main_entities")??-1,["policy_revisions"]=GetSetting("retention.policy_revisions")??90,["commands"]=GetSetting("retention.commands")??30,["audit"]=GetSetting("retention.audit")??180,["technical_logs"]=GetSetting("retention.technical_logs")??14,["vps_files_hours"]=GetSetting("retention.vps_files_hours")??24};
    public Dictionary<string,int> CleanupRetention(DateTimeOffset? now=null)
    {
        var n=now??DateTimeOffset.UtcNow; var ret=Retention(); string? Cut(long v,int hours=24)=>v==-1?null:Util.Iso(n.AddHours(-v*hours));
        var d=new Dictionary<string,int>(); var cmdCut=Cut(ret["commands"]); var auditCut=Cut(ret["audit"]); var revCut=Cut(ret["policy_revisions"]);
        Tx(() => {
            if(cmdCut!=null){ d["commands"]=Exec("DELETE FROM commands WHERE expires_at<$c AND status IN ('succeeded','failed','timed_out','cancelled','unavailable','unknown')",("$c",cmdCut)); Exec("DELETE FROM command_groups WHERE id NOT IN (SELECT group_id FROM commands) AND (expires_at<$c OR cancelled_at IS NOT NULL)",("$c",cmdCut)); d["events"]=Exec("DELETE FROM events WHERE created_at<$c",("$c",cmdCut)); }
            if(auditCut!=null){ Exec("INSERT INTO audit_purge_context VALUES($t)",("$t",Util.Token())); d["audit"]=Exec("DELETE FROM audit_logs WHERE created_at<$c",("$c",auditCut)); Exec("DELETE FROM audit_purge_context"); }
            if(revCut!=null) d["policy_revisions"]=Exec("DELETE FROM policy_revisions WHERE created_at<$c AND id NOT IN (SELECT current_revision_id FROM policies WHERE current_revision_id IS NOT NULL) AND id NOT IN (SELECT revision_id FROM policy_assignments)",("$c",revCut));
        }); return d;
    }
    public string Backup(string? directory=null,int? keep=null)
    {
        var dir=Path.GetFullPath(directory??Path.Combine(Path.GetDirectoryName(DbPath)!,"backups")); Directory.CreateDirectory(dir);
        var file=Path.Combine(dir,$"manager-{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmssffffff'Z'}.sqlite3");
        lock(_lock){ using var dst=new SqliteConnection($"Data Source={file}"); dst.Open(); _db.BackupDatabase(dst); using var c=dst.CreateCommand(); c.CommandText="PRAGMA integrity_check"; if((string?)c.ExecuteScalar()!="ok") throw new InvalidOperationException("Некорректная копия"); }
        var files=Directory.GetFiles(dir,"manager-*.sqlite3").OrderBy(x=>x).ToList(); var k=keep??(int)(GetSetting("backup.keep")??7); foreach(var old in files.Take(Math.Max(0,files.Count-Math.Max(1,k)))) File.Delete(old); return file;
    }
}

public sealed partial class Manager
{
    private Dictionary<string,object?> CmdRow(Dictionary<string,object?> r) { r["payload"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["payload_json"]!); r.Remove("payload_json"); r["result"]=r["result_json"]==null?null:System.Text.Json.JsonSerializer.Deserialize<object>((string)r["result_json"]!); r.Remove("result_json"); return r; }
    public Dictionary<string,object?> CreateCommandGroup(string initiatorId,string module,string action,string mode,List<string> targets,string payloadJson,string expiresAt,List<string> statuses)
    {
        if(targets.Count==0||targets.Count!=statuses.Count) throw new AppException("validation_error","Нужен хотя бы один получатель"); var gid=Util.NewId("grp_"); var now=Util.Iso();
        Tx(() => { Exec("INSERT INTO command_groups(id,initiator_id,module,action,mode,created_at,expires_at) VALUES($i,$u,$m,$a,$md,$t,$e)",("$i",gid),("$u",initiatorId),("$m",module),("$a",action),("$md",mode),("$t",now),("$e",expiresAt));
            for(int i=0;i<targets.Count;i++) Exec("INSERT INTO commands(id,group_id,initiator_id,target_workstation_id,module,action,payload_json,status,created_at,expires_at,updated_at) VALUES($i,$g,$u,$p,$m,$a,$pl,$s,$t,$e,$t)",("$i",Util.NewId("cmd_")),("$g",gid),("$u",initiatorId),("$p",targets[i]),("$m",module),("$a",action),("$pl",payloadJson),("$s",statuses[i]),("$t",now),("$e",expiresAt)); });
        return GetCommandGroup(gid);
    }
    public Dictionary<string,object?> GetCommand(string id)=>CmdRow(One("SELECT * FROM commands WHERE id=$i",("$i",id))??throw new AppException("not_found","Команда не найдена",404));
    public List<Dictionary<string,object?>> ListCommands(string? groupId=null,string? targetId=null,string? initiatorId=null,IEnumerable<string>? statuses=null,int limit=500)
    {
        var sql="SELECT * FROM commands WHERE 1=1"; var ps=new List<(string,object?)>(); if(groupId!=null){sql+=" AND group_id=$g";ps.Add(("$g",groupId));} if(targetId!=null){sql+=" AND target_workstation_id=$t";ps.Add(("$t",targetId));} if(initiatorId!=null){sql+=" AND initiator_id=$u";ps.Add(("$u",initiatorId));} if(statuses!=null){var a=statuses.ToList(); if(a.Count>0){sql+=" AND status IN ("+string.Join(",",a.Select((_,i)=>"$s"+i))+")"; for(int i=0;i<a.Count;i++) ps.Add(("$s"+i,a[i]));}} sql+=" ORDER BY created_at,id LIMIT $l"; ps.Add(("$l",limit)); return Many(sql,ps.ToArray()).Select(CmdRow).ToList();
    }
    public Dictionary<string,object?> GetCommandGroup(string id)
    {
        var g=One("SELECT * FROM command_groups WHERE id=$i",("$i",id))??throw new AppException("not_found","Групповая операция не найдена",404); g["commands"]=ListCommands(groupId:id); return g;
    }
    public Dictionary<string,object?> TransitionCommand(string id,IEnumerable<string> allowedFrom,string toStatus,string? resultJson=null,string? error=null)
    {
        var allowed=allowedFrom.ToList(); if(allowed.Count==0) throw new AppException("conflict","Недопустимый переход",409); var now=Util.Iso(); var sets=new List<string>{"status=$s","updated_at=$t"}; var ps=new List<(string,object?)>{("$s",toStatus),("$t",now),("$id",id)};
        if(toStatus is "dispatched" or "acknowledged" or "running") { var col=toStatus switch{"dispatched"=>"dispatched_at","acknowledged"=>"acknowledged_at",_=>"started_at"}; sets.Add(col+"=$now"); ps.Add(("$now",now)); }
        if(TerminalStates.Contains(toStatus)){ sets.Add("completed_at=$now");sets.Add("result_json=$r");sets.Add("error=$e");ps.Add(("$now",now));ps.Add(("$r",resultJson));ps.Add(("$e",error)); }
        for(int i=0;i<allowed.Count;i++) ps.Add(("$a"+i,allowed[i]));
        var changed=Exec("UPDATE commands SET "+string.Join(",",sets)+" WHERE id=$id AND status IN ("+string.Join(",",allowed.Select((_,i)=>"$a"+i))+")",ps.ToArray());
        if(changed==0){ var cur=One("SELECT status FROM commands WHERE id=$i",("$i",id)); if(cur==null) throw new AppException("not_found","Команда не найдена",404); throw new AppException("conflict","Недопустимый переход статуса команды",409,new{current=cur["status"],requested=toStatus}); }
        return GetCommand(id);
    }
    public List<string> RecoverIncompleteCommands()
    {
        var ids=Many("SELECT id FROM commands WHERE status IN ('dispatched','acknowledged','running')").Select(x=>(string)x["id"]!).ToList(); var now=Util.Iso();
        Tx(() => { Exec("UPDATE commands SET status='unknown',updated_at=$t,completed_at=$t,error=$e WHERE status IN ('dispatched','acknowledged','running')",("$t",now),("$e","Исход не определён после перезапуска; нужна сверка")); Exec("UPDATE commands SET status='timed_out',updated_at=$t,completed_at=$t,error=$e WHERE status IN ('queued','deferred') AND expires_at<=$t",("$t",now),("$e","Срок истёк до отправки")); }); return ids;
    }
    public List<Dictionary<string,object?>> ExpireCommands()
    {
        var now=Util.Iso(); var ids=Many("SELECT id FROM commands WHERE status IN ('queued','deferred') AND expires_at<=$t",("$t",now)).Select(x=>(string)x["id"]!).ToList(); if(ids.Count>0) Exec("UPDATE commands SET status='timed_out',updated_at=$t,completed_at=$t,error=$e WHERE status IN ('queued','deferred') AND expires_at<=$t",("$t",now),("$e","Истёк срок команды")); return ids.Select(GetCommand).ToList();
    }
    public void SetGroupCancelled(string id)=>Exec("UPDATE command_groups SET cancelled_at=$t WHERE id=$i",("$t",Util.Iso()),("$i",id));

    // ---- policies ----
    private Dictionary<string,object?> PolicyRow(Dictionary<string,object?> p)
    {
        var rev=One("SELECT * FROM policy_revisions WHERE id=$r",("$r",p["current_revision_id"])); if(rev!=null){p["revision"]=rev["revision"]; p["desired"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)rev["desired_json"]!);} else {p["revision"]=null;p["desired"]=null;} return p;
    }
    public Dictionary<string,object?> CreatePolicy(string name,string type,string desiredJson,string author,int schemaVersion=1)
    {
        var id=Util.NewId("pol_");var rid=Util.NewId("rev_");var now=Util.Iso(); Tx(() => { Exec("INSERT INTO policies(id,name,type,schema_version,current_revision_id,created_by,created_at,updated_at) VALUES($i,$n,$t,$s,$r,$a,$now,$now)",("$i",id),("$n",name),("$t",type),("$s",schemaVersion),("$r",rid),("$a",author),("$now",now)); Exec("INSERT INTO policy_revisions(id,policy_id,revision,desired_json,author_id,created_at) VALUES($r,$p,1,$d,$a,$now)",("$r",rid),("$p",id),("$d",desiredJson),("$a",author),("$now",now)); }); return GetPolicy(id);
    }
    public Dictionary<string,object?> GetPolicy(string id,bool includeDeleted=false)=>PolicyRow(One("SELECT * FROM policies WHERE id=$i"+(includeDeleted?"":" AND deleted_at IS NULL"),("$i",id))??throw new AppException("not_found","Политика не найдена",404));
    public List<Dictionary<string,object?>> ListPolicies(bool includeDeleted=false)=>Many("SELECT * FROM policies"+(includeDeleted?"":" WHERE deleted_at IS NULL")+" ORDER BY name").Select(PolicyRow).ToList();
    public Dictionary<string,object?> UpdatePolicy(string id,string desiredJson,string author,int? expected=null)
    {
        var rid=Util.NewId("rev_");var now=Util.Iso();Tx(() => {var p=One("SELECT * FROM policies WHERE id=$i AND deleted_at IS NULL",("$i",id))??throw new AppException("not_found","Политика не найдена",404);var cur=One("SELECT revision FROM policy_revisions WHERE id=$r",("$r",p["current_revision_id"]))!;var num=Convert.ToInt32(cur["revision"]);if(expected!=null&&expected!=num) throw new AppException("conflict","Политика уже изменена",409,new{current_revision=num});Exec("INSERT INTO policy_revisions(id,policy_id,revision,desired_json,author_id,created_at) VALUES($r,$p,$n,$d,$a,$t)",("$r",rid),("$p",id),("$n",num+1),("$d",desiredJson),("$a",author),("$t",now));Exec("UPDATE policies SET current_revision_id=$r,updated_at=$t WHERE id=$p",("$r",rid),("$t",now),("$p",id));});return GetPolicy(id);
    }
    public Dictionary<string,object?> ClonePolicy(string id,string name,string author){var p=GetPolicy(id);return CreatePolicy(name,(string)p["type"]!,Util.Serialize(p["desired"]),author,Convert.ToInt32(p["schema_version"]));}
    public void DeletePolicy(string id){Exec("UPDATE policies SET deleted_at=$t WHERE id=$i",("$t",Util.Iso()),("$i",id));Exec("UPDATE policy_assignments SET revoked_at=$t WHERE policy_id=$i AND revoked_at IS NULL",("$t",Util.Iso()),("$i",id));}
    public Dictionary<string,object?> RestorePolicy(string id){Exec("UPDATE policies SET deleted_at=NULL WHERE id=$i",("$i",id));return GetPolicy(id);}
    public Dictionary<string,object?> AssignPolicy(string policyId,string targetType,string targetId,string author,string? expiresAt)
    {
        var p=GetPolicy(policyId); var aid=Util.NewId("asg_"); if(expiresAt!=null&&Util.ParseIso(expiresAt)<=DateTimeOffset.UtcNow)throw new AppException("validation_error","Срок назначения истёк"); Exec("INSERT INTO policy_assignments(id,policy_id,target_type,target_id,revision_id,created_by,created_at,expires_at) VALUES($i,$p,$tt,$ti,$r,$a,$t,$e)",("$i",aid),("$p",policyId),("$tt",targetType),("$ti",targetId),("$r",p["current_revision_id"]),("$a",author),("$t",Util.Iso()),("$e",expiresAt)); return new(){["id"]=aid,["policy_id"]=policyId,["target_type"]=targetType,["target_id"]=targetId,["expires_at"]=expiresAt};
    }
    public void RevokeAssignment(string id){if(Exec("UPDATE policy_assignments SET revoked_at=$t WHERE id=$i AND revoked_at IS NULL",("$t",Util.Iso()),("$i",id))==0)throw new AppException("not_found","Назначение не найдено",404);}
    public List<Dictionary<string,object?>> EffectivePolicies(string pcId)
    {
        var pc=GetWorkstation(pcId);var now=Util.Iso();var rows=Many("""SELECT p.id policy_id,p.name,p.type,p.schema_version,r.id revision_id,r.revision,r.desired_json,a.id assignment_id,a.expires_at FROM policy_assignments a JOIN policies p ON p.id=a.policy_id AND p.deleted_at IS NULL JOIN policy_revisions r ON r.id=p.current_revision_id WHERE a.revoked_at IS NULL AND (a.expires_at IS NULL OR a.expires_at>$now) AND ((a.target_type='workstation' AND a.target_id=$pc) OR (a.target_type='classroom' AND a.target_id=$room)) ORDER BY p.id""",("$now",now),("$pc",pcId),("$room",pc["classroom_id"]??""));
        foreach(var r in rows){var d=(string)r["desired_json"]!;r["desired"]=System.Text.Json.JsonSerializer.Deserialize<object>(d);r.Remove("desired_json");Exec("INSERT INTO policy_states(policy_id,workstation_id,desired_revision,desired_json,updated_at) VALUES($p,$w,$r,$d,$t) ON CONFLICT(policy_id,workstation_id) DO UPDATE SET desired_revision=excluded.desired_revision,desired_json=excluded.desired_json,updated_at=excluded.updated_at",("$p",r["policy_id"]),("$w",pcId),("$r",r["revision_id"]),("$d",d),("$t",now));}return rows;
    }
    public Dictionary<string,object?> ReportPolicyState(string pcId,string policyId,string revisionId,string reportedJson,string? error=null)
    {
        GetWorkstation(pcId);var now=Util.Iso();var rev=One("SELECT * FROM policy_revisions WHERE id=$r AND policy_id=$p",("$r",revisionId),("$p",policyId))??throw new AppException("validation_error","Редакция не найдена");var desiredCanon=Util.Serialize(System.Text.Json.JsonSerializer.Deserialize<object>((string)rev["desired_json"]!));var reportedObj=System.Text.Json.JsonSerializer.Deserialize<object>(reportedJson);var same=desiredCanon==Util.Serialize(reportedObj);var status=error!=null?"error":(same?"applied":"conflict");
        Exec("INSERT INTO policy_states(policy_id,workstation_id,desired_revision,desired_json,reported_json,reported_revision,status,error,updated_at,applied_at) VALUES($p,$w,$r,$d,$rep,$rr,$s,$e,$t,$a) ON CONFLICT(policy_id,workstation_id) DO UPDATE SET reported_json=excluded.reported_json,reported_revision=excluded.reported_revision,status=excluded.status,error=excluded.error,updated_at=excluded.updated_at,applied_at=excluded.applied_at",("$p",policyId),("$w",pcId),("$r",revisionId),("$d",(string)rev["desired_json"]!),("$rep",reportedJson),("$rr",revisionId),("$s",status),("$e",error),("$t",now),("$a",status=="applied"?now:null));return GetPolicyState(policyId,pcId);
    }
    public Dictionary<string,object?> GetPolicyState(string policyId,string pcId)
    {
        var r=One("SELECT * FROM policy_states WHERE policy_id=$p AND workstation_id=$w",("$p",policyId),("$w",pcId))??throw new AppException("not_found","Состояние не найдено",404);r["desired"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["desired_json"]!);r["reported"]=r["reported_json"]==null?null:System.Text.Json.JsonSerializer.Deserialize<object>((string)r["reported_json"]!);r.Remove("desired_json");r.Remove("reported_json");r["in_sync"]=(string?)r["status"]=="applied"&&Equals(r["reported_revision"],r["desired_revision"]);return r;
    }
    public List<Dictionary<string,object?>> PolicyStates(string? pc=null)=>Many("SELECT policy_id,workstation_id FROM policy_states"+ (pc!=null?" WHERE workstation_id=$p":""),("$p",pc)).Select(r=>GetPolicyState((string)r["policy_id"]!,(string)r["workstation_id"]!)).ToList();

    // ---- events, inventory, transfers ----
    public Dictionary<string,object?> AddEvent(string type,string payloadJson,string? source=null,string? classroom=null){var id=Util.NewId("evt_");Exec("INSERT INTO events(id,type,source_id,classroom_id,payload_json,created_at) VALUES($i,$t,$s,$c,$p,$now)",("$i",id),("$t",type),("$s",source),("$c",classroom),("$p",payloadJson),("$now",Util.Iso()));return new(){["id"]=id,["type"]=type,["source_id"]=source,["classroom_id"]=classroom,["payload"]=System.Text.Json.JsonSerializer.Deserialize<object>(payloadJson),["created_at"]=Util.Iso()};}
    public List<Dictionary<string,object?>> ListEvents(int limit=100)=>Many("SELECT * FROM events ORDER BY created_at DESC LIMIT $l",("$l",limit)).Select(r=>{r["payload"]=System.Text.Json.JsonSerializer.Deserialize<object>((string)r["payload_json"]!);r.Remove("payload_json");return r;}).ToList();
    public void SaveInventory(string pc,string hardwareJson,string softwareJson)=>Exec("INSERT INTO inventory(workstation_id,collected_at,hardware_json,software_json) VALUES($p,$t,$h,$s) ON CONFLICT(workstation_id) DO UPDATE SET collected_at=excluded.collected_at,hardware_json=excluded.hardware_json,software_json=excluded.software_json",("$p",pc),("$t",Util.Iso()),("$h",hardwareJson),("$s",softwareJson));
    public Dictionary<string,object?> CreateTransfer(string initiator,string sender,string receiver,string filename,long size,string sha,string transport,string expiresAt)
    { var id=Util.NewId("trf_");var now=Util.Iso();Tx(()=>{Exec("INSERT INTO transfers(id,initiator_id,sender_workstation_id,receiver_workstation_id,filename,size_bytes,sha256,transport,status,expires_at,created_at,updated_at) VALUES($i,$u,$s,$r,$f,$z,$h,$tr,'created',$e,$t,$t)",("$i",id),("$u",initiator),("$s",sender),("$r",receiver),("$f",filename),("$z",size),("$h",sha),("$tr",transport),("$e",expiresAt),("$t",now));if(transport=="VPS")Exec("INSERT INTO transfer_files VALUES($i,$n,0)",("$i",id),("$n",id+".part"));});return GetTransfer(id); }
    public Dictionary<string,object?> GetTransfer(string id)=>One("SELECT * FROM transfers WHERE id=$i",("$i",id))??throw new AppException("not_found","Передача не найдена",404);
    public Dictionary<string,object?> UpdateTransfer(string id,string status,int? progress=null,string? error=null){Exec("UPDATE transfers SET status=$s,updated_at=$t,error=$e,progress_percent=COALESCE($p,progress_percent) WHERE id=$i",("$s",status),("$t",Util.Iso()),("$e",error),("$p",progress),("$i",id));return GetTransfer(id);}
    public long VpsUsed()=>Convert.ToInt64(One("SELECT COALESCE(SUM(size_bytes),0) x FROM transfers WHERE transport='VPS' AND status NOT IN ('failed','cancelled','expired')")!["x"]);
    public Dictionary<string,object?> GetTransferFile(string id)=>One("SELECT * FROM transfer_files WHERE transfer_id=$i",("$i",id))??throw new AppException("not_found","Временный файл не найден",404);
    public Dictionary<string,object?> RecordUploaded(string id,long bytes)
    { return Tx(()=>{var t=GetTransfer(id);if(t["status"] as string is not ("created" or "in_progress" or "ready"))throw new AppException("conflict","Передача завершена",409);var size=(long)t["size_bytes"]!;if(bytes<0||bytes>size)throw new AppException("validation_error","Размер вне файла");Exec("UPDATE transfer_files SET uploaded_bytes=$b WHERE transfer_id=$i",("$b",bytes),("$i",id));var pct=size==0?100:(int)Math.Min(100,bytes*100/size);var st=bytes==size?"ready":"in_progress";Exec("UPDATE transfers SET status=$s,progress_percent=$p,updated_at=$t WHERE id=$i",("$s",st),("$p",pct),("$t",Util.Iso()),("$i",id));return GetTransfer(id);}); }
    public List<Dictionary<string,object?>> ExpiredVps()=>Many("SELECT t.*,f.storage_name FROM transfers t JOIN transfer_files f ON f.transfer_id=t.id WHERE t.transport='VPS' AND t.expires_at<=$t AND t.status NOT IN ('cancelled','expired')",("$t",Util.Iso()));
    public List<Dictionary<string,object?>> ListTransfers()=>Many("SELECT * FROM transfers ORDER BY created_at DESC LIMIT 500");
}
