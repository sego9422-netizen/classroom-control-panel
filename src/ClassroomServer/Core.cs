using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace ClassroomServer;

public sealed class StaffSession { public string Token="",UserId="",Username="",DisplayName="",Role="",Ip=""; public HashSet<string> Rooms=new(); public DateTimeOffset Expires; public string? Conn; }
public sealed class AgentConn { public string ConnId="",PcId=""; public DateTimeOffset LastSeen; public bool Unresponsive; }
public sealed class Lease { public string Room="",HolderId="",HolderName="",Conn=""; public DateTimeOffset Acquired,Expires; }
public sealed class Subscription { public string Conn="",Token=""; public HashSet<string>? Types; }

/// <summary>Core: RBAC, сессии, команды, политики, аренда, события. Не работает с SqliteConnection напрямую.</summary>
public sealed class Core
{
    public const int ProtocolVersion=1;
    public readonly Manager Manager; public readonly ServerConfig Config;
    public Action<string,JsonObject> Sender { get; set; }
    public Dictionary<string,StaffSession> Sessions=new();
    public Dictionary<string,AgentConn> Connections=new();
    public Dictionary<string,Lease> Leases=new();
    public Dictionary<string,Subscription> Subscriptions=new();
    private static readonly HashSet<string> AdminOnly = ["Software/install","Software/uninstall","Software/remove","Administration/terminal"];
    private static readonly HashSet<string> Deferrable = ["Software/install","Files/send","Files/transfer","Files/offer"];
    private readonly List<(string Conn,double Time)> _rate=new();
    private readonly object _sync=new();

    public Core(Manager manager,ServerConfig config,Action<string,JsonObject>? sender=null)
    { Manager=manager; Config=config; Sender=sender??((_,_)=>{}); Recover(); }

    public List<string> Recover()
    {
        var uncertain=Manager.RecoverIncompleteCommands();
        if(uncertain.Count>0) Manager.AppendAudit("core.recovery_uncertain","Core","warning",details:new{commands=uncertain});
        return uncertain;
    }

    public JsonObject Handle(JsonObject msg,string cid,string ip="127.0.0.1")
    {
        JsonNode? id=msg["id"]?.DeepClone();
        JsonObject Reply(bool ok,object? payload=null,JsonObject? error=null)
        {
            var r=new JsonObject { ["v"]=ProtocolVersion,["id"]=id?.DeepClone(),["ok"]=ok };
            if(ok) r["result"]=Util.Node(payload); else r["error"]=error;
            return r;
        }
        try
        {
            if(Util.Int(msg,"v",0)!=ProtocolVersion) throw new AppException("validation_error","Несовместимая версия протокола");
            var now=DateTimeOffset.UtcNow;
            lock(_sync)
            {
                _rate.RemoveAll(x=>x.Conn==cid&&x.Time<now.AddSeconds(-1).ToUnixTimeMilliseconds());
                if(_rate.Count(x=>x.Conn==cid)>=Config.RateLimitPerSec) throw new AppException("rate_limited","Слишком много запросов",429);
                _rate.Add((cid,now.ToUnixTimeMilliseconds()));
                var op=Util.Str(msg,"op")??"";
                return Reply(true,Dispatch(op,msg,cid,ip));
            }
        }
        catch(AppException ex) { return Reply(false,error:new JsonObject { ["code"]=ex.Code,["message"]=ex.Message,["details"]=Util.Node(ex.Details) }); }
        catch(Exception ex) { return Reply(false,error:new JsonObject { ["code"]="internal_error",["message"]="Внутренняя ошибка сервера",["details"]=ex.GetType().Name }); }
    }

    private object? Dispatch(string op,JsonObject m,string cid,string ip) => op switch
    {
        "system.info"=>Util.Node(new{name="classroom-core",protocol_version=ProtocolVersion,heartbeat_interval=Config.HeartbeatInterval,heartbeat_timeout=Config.HeartbeatTimeout}),
        "staff.login"=>StaffLogin(m,cid,ip),
        "staff.logout"=>StaffLogout(m,cid),
        "registration_key.create"=>RegKey(m),
        "register.workstation"=>Register(m,ip),
        "workstation.login"=>WsLogin(m,cid,ip),
        "workstation.heartbeat"=>Heartbeat(m,cid),
        "workstation.list"=>WsList(m),
        "workstation.get"=>WsGet(m),
        "workstation.approve"=>WsApprove(m),
        "workstation.revoke"=>WsRevoke(m),
        "workstation.restore_access"=>WsRestoreAccess(m),
        "workstation.delete"=>WsDelete(m),
        "workstation.restore"=>WsRestore(m),
        "classroom.list"=>ClassroomList(m),
        "classroom.get"=>ClassroomGet(m),
        "classroom.create"=>ClassroomCreate(m),
        "classroom.delete"=>ClassroomDelete(m),
        "classroom.restore"=>ClassroomRestore(m),
        "user.create"=>UserCreate(m),
        "user.list"=>UserList(m),
        "user.update"=>UserUpdate(m),
        "user.delete"=>UserDelete(m),
        "command.send"=>CommandSend(m),
        "command.status"=>CommandStatus(m,cid),
        "command.get"=>CommandGet(m),
        "command.group.get"=>GroupGet(m),
        "command.list"=>CommandList(m),
        "command.cancel"=>CommandCancel(m),
        "command.retry"=>CommandRetry(m),
        "policy.create"=>PolicyCreate(m),
        "policy.list"=>PolicyList(m),
        "policy.get"=>PolicyGet(m),
        "policy.update"=>PolicyUpdate(m),
        "policy.delete"=>PolicyDelete(m),
        "policy.restore"=>PolicyRestore(m),
        "policy.assign"=>PolicyAssign(m),
        "policy.revoke"=>PolicyRevoke(m),
        "policy.effective"=>PolicyEffective(m),
        "policy.states"=>PolicyStates(m),
        "policy.report"=>PolicyReport(m,cid),
        "lease.acquire"=>LeaseAcquire(m,cid),
        "lease.release"=>LeaseRelease(m),
        "lease.force_release"=>LeaseForce(m),
        "lease.state"=>LeaseState(m),
        "events.subscribe"=>Subscribe(m,cid),
        "events.unsubscribe"=>Unsubscribe(m,cid),
        "events.list"=>EventsList(m),
        "telemetry.publish"=>Telemetry(m,cid),
        "inventory.report"=>Inventory(m,cid),
        "file.transfer.create"=>TransferCreate(m),
        "file.upload.chunk"=>TransferUpload(m,cid),
        "file.fetch.chunk"=>TransferFetch(m,cid),
        "file.transfer.progress"=>TransferProgress(m,cid),
        "file.transfer.complete"=>TransferComplete(m,cid),
        "file.transfer.list"=>TransferList(m),
        "audit.list"=>AuditList(m),
        "settings.get"=>SettingsGet(m),
        "settings.set"=>SettingsSet(m),
        "maintenance.run"=>Maintenance(m),
        _=>throw new AppException("not_found","Неизвестная операция",404,new{op})
    };

    private StaffSession Staff(string? token)
    {
        if(string.IsNullOrEmpty(token)||!Sessions.TryGetValue(token,out var s)) throw new AppException("authentication_failed","Требуется вход сотрудника",401);
        if(s.Expires<=DateTimeOffset.UtcNow){Sessions.Remove(token);throw new AppException("authentication_failed","Сессия истекла",401);}
        var u=Manager.GetUser(s.UserId); s.Role=(string)u["role"]!; s.Rooms=((List<object?>)u["classroom_ids"]!).Select(x=>(string)x!).ToHashSet(); return s;
    }
    private StaffSession Require(string? token,string perm){var s=Staff(token);if(!Manager.HasPermission(s.Role,perm))throw new AppException("permission_denied","Недостаточно полномочий",403,new{permission=perm});return s;}
    private bool Admin(StaffSession s)=>s.Role=="admin";
    private void Scope(StaffSession s,string? room){if(!Admin(s)&&(room==null||!s.Rooms.Contains(room)))throw new AppException("permission_denied","Аудитория вне области полномочий",403);}
    private void ScopePc(StaffSession s,Dictionary<string,object?> pc){if(!Admin(s))Scope(s,pc["classroom_id"] as string);}
    private AgentConn Agent(JsonObject m,string cid)
    {
        var id=Util.Str(m,"workstation_id")??"";var token=Util.Str(m,"access_token")??"";Manager.AuthenticateWorkstation(id,token);
        if(!Connections.TryGetValue(id,out var c)||c.ConnId!=cid)throw new AppException("authentication_failed","Сессия ПК не активна",401);
        if((DateTimeOffset.UtcNow-c.LastSeen).TotalSeconds>Config.HeartbeatTimeout){c.Unresponsive=true;throw new AppException("authentication_failed","Сессия ПК просрочена",401);}return c;
    }
    private void Push(string cid,string ev,object payload)
    {
        try{Sender(cid,new JsonObject{["v"]=ProtocolVersion,["event"]=ev,["payload"]=Util.Node(payload)?.DeepClone()});}catch{}
    }
    private void Notify(string type,object payload,string? source=null,string? room=null)
    {
        foreach(var (cid,sub) in Subscriptions.ToList()){if(!Sessions.TryGetValue(sub.Token,out var s)||s.Expires<=DateTimeOffset.UtcNow){Subscriptions.Remove(cid);continue;}if(sub.Types!=null&&!sub.Types.Contains(type))continue;if(room!=null&&s.Role!="admin"&&!s.Rooms.Contains(room))continue;Push(cid,type,new{payload,source_id=source,classroom_id=room,time=Util.Iso()});}
    }
    private void Event(string type,object payload,string? source=null,string? room=null,bool persist=true){if(persist)Manager.AddEvent(type,Util.Serialize(payload),source,room);Notify(type,payload,source,room);}

    private object StaffLogin(JsonObject m,string cid,string ip)
    {
        var username=Util.Str(m,"username")??"";Dictionary<string,object?> u;
        try{u=Manager.AuthenticateUser(username,Util.Str(m,"password")??"");}
        catch(AppException ex){Manager.AppendAudit("staff.login.failed","Auth","failed",details:new{username,ip},error:ex.Message);throw;}
        var token=Util.Token();var s=new StaffSession{Token=token,UserId=(string)u["id"]!,Username=(string)u["username"]!,DisplayName=(string)u["display_name"]!,Role=(string)u["role"]!,Ip=ip,Rooms=((List<object?>)u["classroom_ids"]!).Select(x=>(string)x!).ToHashSet(),Expires=DateTimeOffset.UtcNow.AddSeconds(Config.StaffSessionTtl),Conn=cid};
        Sessions[token]=s;Manager.AppendAudit("staff.login","Auth","success",s.UserId,s.Role,"session",s.UserId,new{username=s.Username,display_name=s.DisplayName,role=s.Role,ip});
        Event("staff.login",new{user_id=s.UserId,username=s.Username,display_name=s.DisplayName,role=s.Role,ip},s.UserId);
        return new{access_token=token,expires_at=Util.Iso(s.Expires),user=u,permissions=Manager.PermissionsFor(s.Role)};
    }
    private object StaffLogout(JsonObject m,string cid)
    {
        var s=Staff(Util.Str(m,"access_token"));Sessions.Remove(s.Token);foreach(var (id,l) in Leases.Where(x=>x.Value.HolderId==s.UserId).ToList()){Leases.Remove(id);Event("lease.released",new{classroom_id=id,reason="logout"},s.UserId,id);}
        Manager.AppendAudit("staff.logout","Auth","success",s.UserId,s.Role,"session",s.UserId,new{username=s.Username,display_name=s.DisplayName,role=s.Role,ip=s.Ip});
        Event("staff.logout",new{user_id=s.UserId,username=s.Username,display_name=s.DisplayName,role=s.Role,ip=s.Ip},s.UserId);
        return new{logged_out=true};
    }
    private object RegKey(JsonObject m)
    {
        var s=Require(Util.Str(m,"access_token"),"workstation.register");var room=Util.Str(m,"classroom_id");if(room!=null)Scope(s,room);var key=Manager.CreateRegistrationKey(s.UserId,room,Util.Int(m,"ttl_seconds",3600));Manager.AppendAudit("registration_key.create","Registration","success",s.UserId,s.Role,"classroom",room,new{expires_at=key["expires_at"]});return key;
    }
    private object Register(JsonObject m,string ip)
    {
        var pc=Manager.RegisterWorkstation(Util.Str(m,"name")??"",Util.Str(m,"display_name")??"",Util.Str(m,"classroom_id"),Util.Str(m,"registration_key"),Util.Str(m,"client_version"),Util.Str(m,"os_info"),ip);
        if((string?)pc["registration_status"]=="pending"&&Config.AutoApproveWorkstations)
        {
            var newToken=pc["access_token"];Manager.SetWorkstationStatus((string)pc["id"]!,"active");pc=Manager.GetWorkstation((string)pc["id"]!);pc["access_token"]=newToken;
        }
        Manager.AppendAudit("workstation.register","Registration","success",(string)pc["id"]!,"agent","workstation",(string)pc["id"]!,new{method=pc["registration_method"],status=pc["registration_status"],classroom_id=pc["classroom_id"]});Event("workstation.registration",new{workstation_id=pc["id"],status=pc["registration_status"]},(string)pc["id"]!,pc["classroom_id"] as string);return pc;
    }
    private object WsLogin(JsonObject m,string cid,string ip)
    {
        var id=Util.Str(m,"workstation_id")??"";var pc=Manager.AuthenticateWorkstation(id,Util.Str(m,"access_token")??"");if(Connections.TryGetValue(id,out var old)&&old.ConnId!=cid){Push(old.ConnId,"session.replaced",new{reason="duplicate_session"});}Connections[id]=new AgentConn{ConnId=cid,PcId=id,LastSeen=DateTimeOffset.UtcNow};
        var version=Util.Str(m,"client_version");Manager.UpdatePresence(id,"online",version,m["modules"]?.ToJsonString(),ip,true);var policies=Manager.EffectivePolicies(id);var delivered=DeliverPending(id);
        Manager.AppendAudit("workstation.login","Auth","success",id,"agent","workstation",id,new{name=pc["name"],display_name=pc["display_name"],classroom_id=pc["classroom_id"],ip,client_version=version});
        Event("workstation.connected",new{workstation_id=id,name=pc["name"],display_name=pc["display_name"],ip,classroom_id=pc["classroom_id"]},id,pc["classroom_id"] as string);
        return new{workstation=Manager.GetWorkstation(id),policies,commands=delivered,heartbeat_interval=Config.HeartbeatInterval,heartbeat_timeout=Config.HeartbeatTimeout};
    }
    private object Heartbeat(JsonObject m,string cid)
    {
        var c=Agent(m,cid);c.LastSeen=DateTimeOffset.UtcNow;var was=c.Unresponsive;c.Unresponsive=false;var pc=Manager.GetWorkstation(c.PcId);Manager.UpdatePresence(c.PcId,"online",seen:true);if(was)Event("workstation.connected",new{workstation_id=c.PcId,heartbeat_resumed=true},c.PcId,pc["classroom_id"] as string);return new{server_time=Util.Iso(),next_heartbeat_in=Config.HeartbeatInterval};
    }
    private object WsList(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var rows=Manager.ListWorkstations(Util.Str(m,"classroom_id"));return Admin(s)?rows:rows.Where(x=>x["classroom_id"] is string r&&s.Rooms.Contains(r)).ToList();}
    private object WsGet(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var p=Manager.GetWorkstation(Util.Str(m,"workstation_id")??"");ScopePc(s,p);return p;}
    private object WsApprove(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.register");var p=Manager.SetWorkstationStatus(Util.Str(m,"workstation_id")??"","active");Manager.AppendAudit("workstation.approve","Registration","success",s.UserId,s.Role,"workstation",(string)p["id"]!);return p;}
    private object WsRevoke(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.register");var p=Manager.SetWorkstationStatus(Util.Str(m,"workstation_id")??"","disabled");if(Connections.Remove((string)p["id"]!,out var c))Push(c.ConnId,"workstation.disabled",new{ });Manager.AppendAudit("workstation.revoke","Registration","success",s.UserId,s.Role,"workstation",(string)p["id"]!);return p;}
    private object WsRestoreAccess(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.register");var p=Manager.SetWorkstationStatus(Util.Str(m,"workstation_id")??"","active");Manager.AppendAudit("workstation.restore_access","Registration","success",s.UserId,s.Role,"workstation",(string)p["id"]!);return p;}
    private object WsDelete(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.register");var id=Util.Str(m,"workstation_id")??"";Manager.DeleteWorkstation(id);Manager.AppendAudit("workstation.delete","Workstations","success",s.UserId,s.Role,"workstation",id);return new{deleted=true};}
    private object WsRestore(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.register");var p=Manager.RestoreWorkstation(Util.Str(m,"workstation_id")??"");Manager.AppendAudit("workstation.restore","Workstations","success",s.UserId,s.Role,"workstation",(string)p["id"]!);return p;}
    private object ClassroomList(JsonObject m){var s=Require(Util.Str(m,"access_token"),"classroom.view");var rows=Manager.ListClassrooms(Util.Bool(m,"include_deleted"));return Admin(s)?rows:rows.Where(x=>s.Rooms.Contains((string)x["id"]!)).ToList();}
    private object ClassroomGet(JsonObject m){var s=Require(Util.Str(m,"access_token"),"classroom.view");var r=Manager.GetClassroom(Util.Str(m,"classroom_id")??"");Scope(s,(string)r["id"]!);return r;}
    private object ClassroomCreate(JsonObject m){var s=Require(Util.Str(m,"access_token"),"settings.manage");var r=Manager.CreateClassroom(Util.Str(m,"name")??"",Util.Str(m,"number")??"");Manager.AppendAudit("classroom.create","Classrooms","success",s.UserId,s.Role,"classroom",(string)r["id"]!);return r;}
    private object ClassroomDelete(JsonObject m){var s=Require(Util.Str(m,"access_token"),"settings.manage");var id=Util.Str(m,"classroom_id")??"";Manager.DeleteClassroom(id);Manager.AppendAudit("classroom.delete","Classrooms","success",s.UserId,s.Role,"classroom",id);return new{deleted=true};}
    private object ClassroomRestore(JsonObject m){var s=Require(Util.Str(m,"access_token"),"settings.manage");var r=Manager.RestoreClassroom(Util.Str(m,"classroom_id")??"");Manager.AppendAudit("classroom.restore","Classrooms","success",s.UserId,s.Role,"classroom",(string)r["id"]!);return r;}
    private object UserCreate(JsonObject m){var s=Require(Util.Str(m,"access_token"),"user.manage");var rooms=Util.Arr(m,"classroom_ids")?.Select(x=>(string)x!).ToList();var u=Manager.CreateUser(Util.Str(m,"username")??"",Util.Str(m,"display_name")??"",Util.Str(m,"password")??"",Util.Str(m,"role")??"teacher",rooms);Manager.AppendAudit("user.create","Users","success",s.UserId,s.Role,"user",(string)u["id"]!);return u;}
    private object UserList(JsonObject m){Require(Util.Str(m,"access_token"),"user.manage");return Manager.ListUsers(Util.Bool(m,"include_deleted"));}
    private object UserUpdate(JsonObject m){var s=Require(Util.Str(m,"access_token"),"user.manage");var rooms=Util.Arr(m,"classroom_ids")?.Select(x=>(string)x!).ToList();var u=Manager.UpdateUser(Util.Str(m,"user_id")??"",Util.Str(m,"display_name"),Util.Str(m,"role"),Util.Str(m,"status"),Util.Str(m,"password"),rooms);Manager.AppendAudit("user.update","Users","success",s.UserId,s.Role,"user",(string)u["id"]!);return u;}
    private object UserDelete(JsonObject m){var s=Require(Util.Str(m,"access_token"),"user.manage");var id=Util.Str(m,"user_id")??"";Manager.DeleteUser(id);Manager.AppendAudit("user.delete","Users","success",s.UserId,s.Role,"user",id);return new{deleted=true};}

    private List<Dictionary<string,object?>> Targets(StaffSession s,JsonObject? target)
    {
        if(target==null)throw new AppException("validation_error","target обязателен");var kind=Util.Str(target,"type");List<Dictionary<string,object?>> list=new();
        if(kind=="workstation"){var p=Manager.GetWorkstation(Util.Str(target,"id")??"");ScopePc(s,p);list.Add(p);}
        else if(kind=="classroom"){var rid=Util.Str(target,"id")??"";Scope(s,rid);Manager.GetClassroom(rid);list=Manager.ListWorkstations(rid);}
        else if(kind=="workstations"){foreach(var x in Util.Arr(target,"ids")??[]){var p=Manager.GetWorkstation((string)x!);ScopePc(s,p);if(!list.Any(y=>Equals(y["id"],p["id"])))list.Add(p);}}
        else if(kind=="all")list=Manager.ListWorkstations().Where(p=>Admin(s)||(p["classroom_id"] is string r&&s.Rooms.Contains(r))).ToList();else throw new AppException("validation_error","Неизвестный тип target");
        list=list.Where(p=>(string?)p["registration_status"]=="active").ToList();if(list.Count==0)throw new AppException("validation_error","Нет зарегистрированных получателей");return list;
    }
    private object CommandSend(JsonObject m)
    {
        var s=Require(Util.Str(m,"access_token"),"command.send");var module=Util.Str(m,"module")??"";var action=Util.Str(m,"action")??"";if(module.Length==0||action.Length==0||module.Length>64||action.Length>128)throw new AppException("validation_error","Нужны module и action");if(AdminOnly.Contains(module+"/"+action)&&!Admin(s))throw new AppException("permission_denied","Только администратор",403);
        var payload=Util.Obj(m,"payload")??new JsonObject();if(Util.HasSecret(payload))throw new AppException("validation_error","Секреты запрещено передавать в параметрах");var mode=Util.Str(m,"mode")??"Immediate";if(mode is not ("Immediate" or "Deferred"))throw new AppException("validation_error","mode: Immediate или Deferred");if(mode=="Deferred"&&!Deferrable.Contains(module+"/"+action))throw new AppException("validation_error","Операция не может быть отложена");
        var now=DateTimeOffset.UtcNow;var expStr=Util.Str(m,"expires_at");DateTimeOffset exp;if(expStr!=null){exp=Util.ParseIso(expStr);if(exp<=now)throw new AppException("validation_error","Срок уже истёк");if(mode=="Deferred"&&exp>now.AddSeconds(Config.MaxDeferredTtl))throw new AppException("validation_error","Срок отложенной команды превышает лимит");}else exp=now.AddSeconds(mode=="Immediate"?Config.DefaultCommandTtl:Math.Min(3600,Config.MaxDeferredTtl));
        var targets=Targets(s,Util.Obj(m,"target"));if(s.Role=="teacher")foreach(var rid in targets.Where(p=>p["classroom_id"]!=null).Select(p=>(string)p["classroom_id"]!).Distinct()){if(!Leases.TryGetValue(rid,out var l)||l.HolderId!=s.UserId||l.Expires<=now)throw new AppException("conflict","Сначала получите эксклюзивное право управления аудиторией",409,new{classroom_id=rid});}
        var statuses=targets.Select(p=>Connections.TryGetValue((string)p["id"]!,out var c)&&!c.Unresponsive?"queued":mode=="Deferred"?"deferred":"unavailable").ToList();
        var g=Manager.CreateCommandGroup(s.UserId,module,action,mode,targets.Select(p=>(string)p["id"]!).ToList(),payload.ToJsonString(),Util.Iso(exp),statuses);var commands=(List<Dictionary<string,object?>>)g["commands"]!;
        foreach(var cmd in commands.Where(c=>(string?)c["status"]=="queued")){if(!DispatchCommand(cmd))Manager.TransitionCommand((string)cmd["id"]!,["queued"],mode=="Deferred"?"deferred":"unavailable",error:"Канал недоступен");}
        g=Manager.GetCommandGroup((string)g["id"]!);Manager.AppendAudit("command.send","Commands","success",s.UserId,s.Role,"group",(string)g["id"]!,new{module,action,mode,targets=targets.Select(p=>p["id"]).ToList(),payload},createdAt:null);return g;
    }
    private bool DispatchCommand(Dictionary<string,object?> cmd)
    {
        if(!Connections.TryGetValue((string)cmd["target_workstation_id"]!,out var c)||c.Unresponsive)return false;var cid=(string)c.ConnId;var issued=Util.Iso();Manager.TransitionCommand((string)cmd["id"]!,["queued","deferred"],"dispatched");
        Push(cid,"command",new{id=cmd["id"],group_id=cmd["group_id"],module=cmd["module"],action=cmd["action"],payload=cmd["payload"],created_at=cmd["created_at"],expires_at=cmd["expires_at"],issued_at=issued});return true;
    }
    private List<Dictionary<string,object?>> DeliverPending(string pc)
    {
        var delivered=new List<Dictionary<string,object?>>();var now=Util.Iso();foreach(var cmd in Manager.ListCommands(targetId:pc,statuses:["queued","deferred"])){if(string.CompareOrdinal((string)cmd["expires_at"]!,now)<=0)continue;try{var u=Manager.TransitionCommand((string)cmd["id"]!,[(string)cmd["status"]!],"dispatched");if(DispatchAlreadyDispatched(u))delivered.Add(u);else Manager.TransitionCommand((string)cmd["id"]!,["dispatched"],"deferred",error:"Не удалось доставить");}catch(AppException){}}return delivered;
    }
    private bool DispatchAlreadyDispatched(Dictionary<string,object?> cmd)
    {
        if(!Connections.TryGetValue((string)cmd["target_workstation_id"]!,out var c))return false;Push(c.ConnId,"command",new{id=cmd["id"],group_id=cmd["group_id"],module=cmd["module"],action=cmd["action"],payload=cmd["payload"],created_at=cmd["created_at"],expires_at=cmd["expires_at"]});return true;
    }
    private object CommandStatus(JsonObject m,string cid)
    {
        var a=Agent(m,cid);var cmd=Manager.GetCommand(Util.Str(m,"command_id")??"");if((string?)cmd["target_workstation_id"]!=a.PcId)throw new AppException("permission_denied","Команда адресована другому ПК",403);var st=Util.Str(m,"status")??"";Dictionary<string,string[]> tr=new(){["acknowledged"]=["dispatched"],["running"]=["acknowledged","dispatched"],["succeeded"]=["acknowledged","running","dispatched"],["failed"]=["acknowledged","running","dispatched"]};if(!tr.TryGetValue(st,out var from))throw new AppException("validation_error","Недопустимый статус результата");
        try{var result=m["result"]?.ToJsonString();var u=Manager.TransitionCommand((string)cmd["id"]!,from,st,result,Util.Str(m,"error"));if(st is "succeeded" or "failed")Event("command.completed",new{command_id=cmd["id"],status=st,group_id=cmd["group_id"]},a.PcId);Manager.AppendAudit("command.result","Commands",st,a.PcId,"agent","command",(string)cmd["id"]!,new{result=Util.Node(result),status=st},Util.Str(m,"error"));return u;}
        catch(AppException ex) when(ex.Code=="conflict"){var cur=Manager.GetCommand((string)cmd["id"]!);if((string?)cur["status"]==st)return cur;throw;}
    }
    private object CommandGet(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var c=Manager.GetCommand(Util.Str(m,"command_id")??"");AuthorizeRead(s,c);return c;}
    private void AuthorizeRead(StaffSession s,Dictionary<string,object?> c){if(Admin(s)||(string?)c["initiator_id"]==s.UserId)return;var pc=Manager.GetWorkstation((string)c["target_workstation_id"]!);if(pc["classroom_id"] is string r&&s.Rooms.Contains(r))return;throw new AppException("permission_denied","Команда вне области",403);}
    private object GroupGet(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var g=Manager.GetCommandGroup(Util.Str(m,"group_id")??"");if(!Admin(s)){var cs=((List<Dictionary<string,object?>>)g["commands"]!).Where(c=>{try{AuthorizeRead(s,c);return true;}catch{return false;}}).ToList();g["commands"]=cs;}return g;}
    private object CommandList(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var rows=Manager.ListCommands(statuses:Util.Arr(m,"statuses")?.Select(x=>(string)x!).ToList());return Admin(s)?rows:rows.Where(c=>{try{AuthorizeRead(s,c);return true;}catch{return false;}}).ToList();}
    private object CommandCancel(JsonObject m)
    {
        var s=Require(Util.Str(m,"access_token"),"command.send");var g=Manager.GetCommandGroup(Util.Str(m,"group_id")??"");if(!Admin(s)&&(string?)g["initiator_id"]!=s.UserId)throw new AppException("permission_denied","Отменить может инициатор или администратор",403);
        foreach(var c in (List<Dictionary<string,object?>>)g["commands"]!){if(ActiveStates.Contains((string?)c["status"])){try{Manager.TransitionCommand((string)c["id"]!,ActiveStates,"cancelled",error:"Отменено инициатором");}catch{}if(Connections.TryGetValue((string)c["target_workstation_id"]!,out var conn))Push(conn.ConnId,"command.cancel",new{command_id=c["id"]});}}
        Manager.SetGroupCancelled((string)g["id"]!);Manager.AppendAudit("command.cancel","Commands","success",s.UserId,s.Role,"group",(string)g["id"]!);return Manager.GetCommandGroup((string)g["id"]!);
    }
    private static readonly string[] ActiveStates=["queued","deferred","dispatched","acknowledged","running"];
    private object CommandRetry(JsonObject m)
    {
        var s=Require(Util.Str(m,"access_token"),"command.send");var g=Manager.GetCommandGroup(Util.Str(m,"group_id")??"");if(!Admin(s)&&(string?)g["initiator_id"]!=s.UserId)throw new AppException("permission_denied","Повтор может инициатор или администратор",403);var selected=Util.Arr(m,"workstation_ids")?.Select(x=>(string)x!).ToHashSet();var retried=new List<Dictionary<string,object?>>();
        foreach(var c in (List<Dictionary<string,object?>>)g["commands"]!){if(selected!=null&&!selected.Contains((string)c["target_workstation_id"]!))continue;if((string?)c["status"] is not ("failed" or "unavailable" or "timed_out"))continue;if(string.CompareOrdinal((string)c["expires_at"]!,Util.Iso())<=0)throw new AppException("conflict","Срок команды истёк",409);var pc=Manager.GetWorkstation((string)c["target_workstation_id"]!);ScopePc(s,pc);var ng=Manager.CreateCommandGroup(s.UserId,(string)c["module"]!,(string)c["action"]!,"Immediate",[(string)pc["id"]!],Util.Serialize(c["payload"]),(string)c["expires_at"]!,[Connections.ContainsKey((string)pc["id"]!)?"queued":"unavailable"]);var nc=((List<Dictionary<string,object?>>)ng["commands"]!)[0];if((string?)nc["status"]=="queued")DispatchCommand(nc);retried.Add(Manager.GetCommand((string)nc["id"]!));}
        if(retried.Count==0)throw new AppException("conflict","Нет получателей для повтора",409);Manager.AppendAudit("command.retry","Commands","success",s.UserId,s.Role,"group",(string)g["id"]!,new{workstation_ids=retried.Select(x=>x["target_workstation_id"]).ToList()});return new{retried};
    }

    private JsonNode Desired(JsonObject m) => m["desired"]?.DeepClone() ?? new JsonObject();
    private void PushPolicy(string policyId)
    {
        foreach(var (pc,conn) in Connections.ToList()){try{var eff=Manager.EffectivePolicies(pc);var p=eff.FirstOrDefault(x=>Equals(x["policy_id"],policyId));if(p!=null)Push(conn.ConnId,"policy",p);}catch{}}
        Event("policy.changed",new{policy_id=policyId},persist:true);
    }
    private object PolicyCreate(JsonObject m){var s=Require(Util.Str(m,"access_token"),"policy.manage");var p=Manager.CreatePolicy(Util.Str(m,"name")??"",Util.Str(m,"type")??"",Desired(m).ToJsonString(),s.UserId,Util.Int(m,"schema_version",1));Manager.AppendAudit("policy.create","Policies","success",s.UserId,s.Role,"policy",(string)p["id"]!);return p;}
    private object PolicyList(JsonObject m){Require(Util.Str(m,"access_token"),"policy.manage");return Manager.ListPolicies(Util.Bool(m,"include_deleted"));}
    private object PolicyGet(JsonObject m){Require(Util.Str(m,"access_token"),"policy.manage");return Manager.GetPolicy(Util.Str(m,"policy_id")??"");}
    private object PolicyUpdate(JsonObject m){var s=Require(Util.Str(m,"access_token"),"policy.manage");var p=Manager.UpdatePolicy(Util.Str(m,"policy_id")??"",Desired(m).ToJsonString(),s.UserId,m["expected_revision"] is JsonValue?Util.Int(m,"expected_revision"):null);Manager.AppendAudit("policy.update","Policies","success",s.UserId,s.Role,"policy",(string)p["id"]!,new{revision=p["revision"]});PushPolicy((string)p["id"]!);return p;}
    private object PolicyDelete(JsonObject m){var s=Require(Util.Str(m,"access_token"),"policy.manage");var id=Util.Str(m,"policy_id")??"";Manager.DeletePolicy(id);Manager.AppendAudit("policy.delete","Policies","success",s.UserId,s.Role,"policy",id);return new{deleted=true};}
    private object PolicyRestore(JsonObject m){var s=Require(Util.Str(m,"access_token"),"policy.manage");var p=Manager.RestorePolicy(Util.Str(m,"policy_id")??"");Manager.AppendAudit("policy.restore","Policies","success",s.UserId,s.Role,"policy",(string)p["id"]!);return p;}
    private object PolicyAssign(JsonObject m)
    {
        var s=Require(Util.Str(m,"access_token"),"policy.manage");var type=Util.Str(m,"target_type")??"";var tid=Util.Str(m,"target_id")??"";if(type=="workstation")ScopePc(s,Manager.GetWorkstation(tid));else if(type=="classroom"){Scope(s,tid);if(s.Role=="teacher"&&(!Leases.TryGetValue(tid,out var l)||l.HolderId!=s.UserId||l.Expires<=DateTimeOffset.UtcNow))throw new AppException("conflict","Сначала получите право управления аудиторией",409);}else throw new AppException("validation_error","target_type: workstation или classroom");
        var a=Manager.AssignPolicy(Util.Str(m,"policy_id")??"",type,tid,s.UserId,Util.Str(m,"expires_at"));Manager.AppendAudit("policy.assign","Policies","success",s.UserId,s.Role,type,tid,a);PushPolicy((string)a["policy_id"]!);return a;
    }
    private object PolicyRevoke(JsonObject m){var s=Require(Util.Str(m,"access_token"),"policy.manage");var id=Util.Str(m,"assignment_id")??"";Manager.RevokeAssignment(id);Manager.AppendAudit("policy.revoke","Policies","success",s.UserId,s.Role,"assignment",id);return new{revoked=true};}
    private object PolicyEffective(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var p=Manager.GetWorkstation(Util.Str(m,"workstation_id")??"");ScopePc(s,p);return Manager.EffectivePolicies((string)p["id"]!);}
    private object PolicyReport(JsonObject m,string cid){var a=Agent(m,cid);var rep=m["reported"]?.ToJsonString()??"null";var st=Manager.ReportPolicyState(a.PcId,Util.Str(m,"policy_id")??"",Util.Str(m,"revision_id")??"",rep,Util.Str(m,"error"));var pc=Manager.GetWorkstation(a.PcId);Event((string?)st["status"]=="applied"?"policy.applied":"policy.conflict",new{policy_id=st["policy_id"],workstation_id=a.PcId,status=st["status"]},a.PcId,pc["classroom_id"] as string);return st;}
    private object PolicyStates(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var rows=Manager.PolicyStates(Util.Str(m,"workstation_id"));if(Admin(s))return rows;var allowed=Manager.ListWorkstations().Where(p=>p["classroom_id"] is string r&&s.Rooms.Contains(r)).Select(p=>(string)p["id"]!).ToHashSet();return rows.Where(r=>allowed.Contains((string)r["workstation_id"]!)).ToList();}

    private object LeaseAcquire(JsonObject m,string cid)
    {
        var s=Require(Util.Str(m,"access_token"),"classroom.control");var rid=Util.Str(m,"classroom_id")??"";Manager.GetClassroom(rid);Scope(s,rid);var now=DateTimeOffset.UtcNow;if(Leases.TryGetValue(rid,out var old)&&old.Expires>now&&old.HolderId!=s.UserId)throw new AppException("conflict","Аудиторией уже управляет другой преподаватель",409,new{holder=old.HolderName,expires_at=Util.Iso(old.Expires)});var l=new Lease{Room=rid,HolderId=s.UserId,HolderName=s.Username,Conn=cid,Acquired=now,Expires=now.AddSeconds(Math.Max(60,Config.HeartbeatTimeout*2))};Leases[rid]=l;Manager.AppendAudit("lease.acquire","Classrooms","success",s.UserId,s.Role,"classroom",rid);return LeaseView(l);
    }
    private object LeaseView(Lease l){var r=Manager.GetClassroom(l.Room);return new{classroom_id=l.Room,classroom_name=r["name"],holder_id=l.HolderId,holder=l.HolderName,acquired_at=Util.Iso(l.Acquired),expires_at=Util.Iso(l.Expires)};}
    private object LeaseRelease(JsonObject m){var s=Require(Util.Str(m,"access_token"),"classroom.control");var rid=Util.Str(m,"classroom_id")??"";if(Leases.TryGetValue(rid,out var l)&&l.HolderId!=s.UserId)throw new AppException("permission_denied","Освободить может владелец или администратор",403);var has=Leases.Remove(rid);if(has){Event("lease.released",new{classroom_id=rid,reason="released"},s.UserId,rid);Manager.AppendAudit("lease.release","Classrooms","success",s.UserId,s.Role,"classroom",rid);}return new{released=has};}
    private object LeaseForce(JsonObject m){var s=Require(Util.Str(m,"access_token"),"settings.manage");var rid=Util.Str(m,"classroom_id")??"";var has=Leases.Remove(rid);if(has)Event("lease.released",new{classroom_id=rid,reason="administrative"},s.UserId,rid);Manager.AppendAudit("lease.force_release","Classrooms","success",s.UserId,s.Role,"classroom",rid);return new{released=has};}
    private object LeaseState(JsonObject m){var s=Require(Util.Str(m,"access_token"),"classroom.view");var rid=Util.Str(m,"classroom_id")??"";Scope(s,rid);if(Leases.TryGetValue(rid,out var l)&&l.Expires<=DateTimeOffset.UtcNow){Leases.Remove(rid);l=null;}return l!=null?LeaseView(l):new{classroom_id=rid,holder_id=(string?)null,free=true};}
    private object Subscribe(JsonObject m,string cid){var s=Require(Util.Str(m,"access_token"),"event.subscribe");var types=Util.Arr(m,"types")?.Select(x=>(string)x!).ToHashSet();Subscriptions[cid]=new Subscription{Conn=cid,Token=s.Token,Types=types};return new{subscribed=true,types=types?.OrderBy(x=>x).ToList()};}
    private object Unsubscribe(JsonObject m,string cid){Staff(Util.Str(m,"access_token"));return new{unsubscribed=Subscriptions.Remove(cid)};}
    private object EventsList(JsonObject m){var s=Require(Util.Str(m,"access_token"),"workstation.view");var rows=Manager.ListEvents(Util.Int(m,"limit",100));return Admin(s)?rows:rows.Where(r=>r["classroom_id"]==null||(r["classroom_id"] is string room&&s.Rooms.Contains(room))).ToList();}
    private object Telemetry(JsonObject m,string cid){var a=Agent(m,cid);var metrics=Util.Obj(m,"metrics")??throw new AppException("validation_error","metrics должен быть объектом");var pc=Manager.GetWorkstation(a.PcId);Notify("telemetry.current",new{workstation_id=a.PcId,metrics,time=Util.Iso()},a.PcId,pc["classroom_id"] as string);return new{accepted=true};}
    private object Inventory(JsonObject m,string cid){var a=Agent(m,cid);Manager.SaveInventory(a.PcId,(m["hardware"]??new JsonObject()).ToJsonString(),(m["software"]??new JsonArray()).ToJsonString());var pc=Manager.GetWorkstation(a.PcId);Event("inventory.updated",new{workstation_id=a.PcId},a.PcId,pc["classroom_id"] as string);return new{workstation_id=a.PcId,collected_at=Util.Iso()};}

    private List<Dictionary<string,object?>> BothPcs(StaffSession s,JsonObject m)
    {
        var sender=Manager.GetWorkstation(Util.Str(m,"sender_workstation_id")??"");var receiver=Manager.GetWorkstation(Util.Str(m,"receiver_workstation_id")??"");ScopePc(s,sender);ScopePc(s,receiver);foreach(var p in new[]{sender,receiver})if((string?)p["registration_status"]!="active"||!Connections.ContainsKey((string)p["id"]!))throw new AppException("unavailable","Отправитель и получатель должны быть онлайн",503);return new(){sender,receiver};
    }
    private string VpsPath(string name){var root=Path.GetFullPath(Config.VpsStorageDir);Directory.CreateDirectory(root);var p=Path.GetFullPath(Path.Combine(root,name));if(Path.GetDirectoryName(p)!=root)throw new AppException("validation_error","Недопустимое имя файла");return p;}
    private string? VpsName(Dictionary<string,object?>? t)=>t==null?null:(Manager.GetTransferFile((string)t["id"]!)["storage_name"] as string);
    private object TransferCreate(JsonObject m)
    {
        var s=Require(Util.Str(m,"access_token"),"file.manage");var pcs=BothPcs(s,m);var filename=Util.Str(m,"filename")??"";if(filename.Length==0||filename.Contains('/')||filename.Contains('\\')||filename.Contains(".."))throw new AppException("validation_error","Некорректное имя файла");var size=Util.Long(m,"size_bytes",-1);if(size<0)throw new AppException("validation_error","size_bytes >= 0");var sha=(Util.Str(m,"sha256")??"").ToLowerInvariant();if(sha.Length!=64||sha.Any(c=>!"0123456789abcdef".Contains(c)))throw new AppException("validation_error","sha256: 64 hex-символа");var threshold=Manager.GetSetting("file.vps_threshold_bytes")??Config.FileThresholdBytes;var transport=size<=threshold?"VPS":"LAN";if(transport=="VPS"&&Manager.VpsUsed()+size>Config.VpsQuotaBytes)throw new AppException("unavailable","Превышена квота VPS",503);var hours=m["retention_hours"] is JsonValue?Util.Int(m,"retention_hours"):(int)(Manager.GetSetting("retention.vps_files_hours")??Config.VpsRetentionHours);var t=Manager.CreateTransfer(s.UserId,(string)pcs[0]["id"]!,(string)pcs[1]["id"]!,filename,size,sha,transport,Util.Iso(DateTimeOffset.UtcNow.AddHours(hours)));var ticket=Util.Token();
        foreach(var (pc,role) in new[]{(pcs[0],"sender"),(pcs[1],"receiver")})Push(Connections[(string)pc["id"]!].ConnId,"transfer.offer",new{transfer_id=t["id"],role,transport,filename,size_bytes=size,sha256=sha,peer_workstation_id=role=="sender"?pcs[1]["id"]:pcs[0]["id"],temporary_permission=role=="sender"?ticket:null,expires_at=t["expires_at"]});Manager.AppendAudit("file.transfer.create","Files","success",s.UserId,s.Role,"transfer",(string)t["id"]!,new{filename,size_bytes=size,transport,sha256=sha});return t;
    }
    private Dictionary<string,object?> Participant(AgentConn a,string id){var t=Manager.GetTransfer(id);if((string?)t["sender_workstation_id"]!=a.PcId&&(string?)t["receiver_workstation_id"]!=a.PcId)throw new AppException("permission_denied","ПК не участвует в передаче",403);return t;}
    private object TransferUpload(JsonObject m,string cid)
    {
        var a=Agent(m,cid);var t=Participant(a,Util.Str(m,"transfer_id")??"");if((string?)t["transport"]!="VPS"||(string?)t["sender_workstation_id"]!=a.PcId)throw new AppException("permission_denied","Загружать VPS-файл может только отправитель",403);var offset=Util.Long(m,"offset",-1);if(offset<0)throw new AppException("validation_error","offset >= 0");byte[] chunk;try{chunk=Convert.FromBase64String(Util.Str(m,"data_base64")??"");}catch{throw new AppException("validation_error","Некорректные base64-данные");}if(chunk.Length==0||chunk.Length>Config.MaxFrameBytes)throw new AppException("validation_error","Недопустимый размер блока");var size=(long)t["size_bytes"]!;if(offset+chunk.Length>size)throw new AppException("validation_error","Блок выходит за размер файла");if(Manager.VpsUsed()>Config.VpsQuotaBytes)throw new AppException("unavailable","Превышена квота VPS",503);var path=VpsPath(VpsName(t)!);var current=new FileInfo(path).Exists?new FileInfo(path).Length:0;if(offset!=current)throw new AppException("conflict","Неверное смещение",409,new{expected_offset=current});using(var fs=new FileStream(path,offset==0?FileMode.Create:FileMode.Append,FileAccess.Write))fs.Write(chunk);var u=Manager.RecordUploaded((string)t["id"]!,current+chunk.Length);return new{transfer_id=t["id"],uploaded_bytes=current+chunk.Length,status=u["status"],progress_percent=u["progress_percent"]};
    }
    private object TransferFetch(JsonObject m,string cid)
    {
        var a=Agent(m,cid);var t=Participant(a,Util.Str(m,"transfer_id")??"");if((string?)t["transport"]!="VPS")throw new AppException("validation_error","LAN-файлы передаются напрямую");if((string?)t["status"]!="completed")throw new AppException("conflict","Файл ещё не принят",409);var offset=Util.Long(m,"offset",0);var len=Util.Int(m,"length",32768);if(offset<0||len is <1 or >48000)throw new AppException("validation_error","offset>=0 length 1..48000");var path=VpsPath(VpsName(t)!);if(!File.Exists(path))throw new AppException("not_found","Временный файл удалён",404);using var fs=File.OpenRead(path);fs.Seek(offset,SeekOrigin.Begin);var buf=new byte[Math.Min(len,(int)Math.Max(0,fs.Length-offset))];var n=fs.Read(buf,0,buf.Length);return new{transfer_id=t["id"],offset,eof=offset+n>=fs.Length,data_base64=Convert.ToBase64String(buf,0,n)};
    }
    private object TransferProgress(JsonObject m,string cid){var a=Agent(m,cid);var t=Participant(a,Util.Str(m,"transfer_id")??"");var pct=Util.Int(m,"progress_percent",-1);if(pct is <0 or >100)throw new AppException("validation_error","progress_percent 0..100");var u=Manager.UpdateTransfer((string)t["id"]!,pct<100?"in_progress":"ready",pct);var pc=Manager.GetWorkstation(a.PcId);Event("transfer.progress",new{transfer_id=t["id"],progress_percent=pct,status=u["status"]},a.PcId,pc["classroom_id"] as string);return u;}
    private object TransferComplete(JsonObject m,string cid)
    {
        var a=Agent(m,cid);var t=Participant(a,Util.Str(m,"transfer_id")??"");var actual=(Util.Str(m,"sha256")??"").ToLowerInvariant();bool ok;if((string?)t["transport"]=="VPS"){if((string?)t["sender_workstation_id"]!=a.PcId)throw new AppException("permission_denied","VPS завершает отправитель",403);var path=VpsPath(VpsName(t)!);if(!File.Exists(path)||new FileInfo(path).Length!=(long)t["size_bytes"]!)return Manager.UpdateTransfer((string)t["id"]!,"failed",error:"Файл загружен не полностью");using var fs=File.OpenRead(path);var computed=Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();ok=CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(computed),System.Text.Encoding.UTF8.GetBytes((string)t["sha256"]!))&&actual==(string?)t["sha256"];}else{if((string?)t["receiver_workstation_id"]!=a.PcId)throw new AppException("permission_denied","LAN подтверждает получатель",403);ok=actual==(string?)t["sha256"];}
        var u=Manager.UpdateTransfer((string)t["id"]!,ok?"completed":"failed",ok?100:null,ok?null:"Контрольная сумма SHA-256 не совпала");var pc=Manager.GetWorkstation(a.PcId);Event("transfer.completed",new{transfer_id=t["id"],status=u["status"]},a.PcId,pc["classroom_id"] as string);Manager.AppendAudit("file.transfer.complete","Files",(string)u["status"]!,a.PcId,"agent","transfer",(string)t["id"]!,new{sha256=actual});return u;
    }
    private object TransferList(JsonObject m){var s=Require(Util.Str(m,"access_token"),"file.manage");var rows=Manager.ListTransfers();if(Admin(s))return rows;var ids=Manager.ListWorkstations().Where(p=>p["classroom_id"] is string r&&s.Rooms.Contains(r)).Select(p=>(string)p["id"]!).ToHashSet();return rows.Where(t=>ids.Contains((string?)t["sender_workstation_id"]??"")||ids.Contains((string?)t["receiver_workstation_id"]??"")).ToList();}

    private object AuditList(JsonObject m){Require(Util.Str(m,"access_token"),"audit.view");return Manager.ListAudit(Util.Int(m,"limit",100),Util.Int(m,"offset",0),Util.Str(m,"action"));}
    private object SettingsGet(JsonObject m){Require(Util.Str(m,"access_token"),"settings.manage");return new{retention=Manager.Retention(),backup_keep=Manager.GetSetting("backup.keep"),backup_interval_hours=Manager.GetSetting("backup.interval_hours"),file_vps_threshold_bytes=Manager.GetSetting("file.vps_threshold_bytes")};}
    private object SettingsSet(JsonObject m){var s=Require(Util.Str(m,"access_token"),"settings.manage");var changes=Util.Obj(m,"changes")??throw new AppException("validation_error","changes обязателен");if(changes.Count==0)throw new AppException("validation_error","changes пуст");foreach(var kv in changes){if(kv.Value is not JsonValue v||!v.TryGetValue<long>(out var n))throw new AppException("validation_error","Значение должно быть целым");Manager.SetSetting(kv.Key,n,s.UserId);}Manager.AppendAudit("settings.update","Settings","success",s.UserId,s.Role,details:changes);return new{applied=changes,settings=SettingsGet(m)};}
    private object Maintenance(JsonObject m){var s=Require(Util.Str(m,"access_token"),"settings.manage");var d=Manager.CleanupRetention();var files=0;foreach(var t in Manager.ExpiredVps()){var path=VpsPath((string)t["storage_name"]!);if(File.Exists(path)){File.Delete(path);files++;}Manager.UpdateTransfer((string)t["id"]!,"expired",error:"Истёк срок хранения");}Manager.AppendAudit("maintenance.run","Settings","success",s.UserId,s.Role,details:new{deleted=d,expired_vps_files=files});return new{deleted=d,expired_vps_files=files};}

    public void Disconnect(string cid)
    {
        lock(_sync)
        {
            Subscriptions.Remove(cid);foreach(var s in Sessions.Values.Where(s=>s.Conn==cid).ToList()){Sessions.Remove(s.Token);Manager.AppendAudit("staff.disconnected","Auth","warning",s.UserId,s.Role,"session",s.UserId,new{username=s.Username,display_name=s.DisplayName,role=s.Role,ip=s.Ip,reason="connection_lost"});}
            foreach(var (rid,l) in Leases.Where(x=>x.Value.Conn==cid).ToList()){Leases.Remove(rid);Event("lease.released",new{classroom_id=rid,reason="connection_lost"},l.HolderId,rid);}
            foreach(var (pc,c) in Connections.Where(x=>x.Value.ConnId==cid).ToList()){Connections.Remove(pc);try{var p=Manager.GetWorkstation(pc);Manager.UpdatePresence(pc,"offline",seen:true);Manager.AppendAudit("workstation.disconnected","Auth","success",pc,"agent","workstation",pc,new{name=p["name"],display_name=p["display_name"],classroom_id=p["classroom_id"],ip=p["ip_address"]});Event("workstation.disconnected",new{workstation_id=pc,name=p["name"],display_name=p["display_name"],ip=p["ip_address"],classroom_id=p["classroom_id"]},pc,p["classroom_id"] as string);}catch{}}
        }
    }
    public void Sweep(DateTimeOffset? now=null)
    {
        var n=now??DateTimeOffset.UtcNow;lock(_sync){foreach(var c in Connections.Values.Where(c=>!c.Unresponsive&&(n-c.LastSeen).TotalSeconds>Config.HeartbeatTimeout)){c.Unresponsive=true;Manager.UpdatePresence(c.PcId,"unresponsive");var pc=Manager.GetWorkstation(c.PcId);Event("workstation.unresponsive",new{workstation_id=c.PcId},c.PcId,pc["classroom_id"] as string);}foreach(var l in Leases.Values.Where(l=>l.Expires<=n).ToList()){Leases.Remove(l.Room);Event("lease.expired",new{classroom_id=l.Room,holder_id=l.HolderId},l.HolderId,l.Room);}foreach(var cmd in Manager.ExpireCommands())Event("command.completed",new{command_id=cmd["id"],status=cmd["status"]},(string)cmd["target_workstation_id"]!);}
    }
}
