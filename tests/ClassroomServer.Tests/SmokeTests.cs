using System.Text.Json.Nodes;
using System.Net;
using System.Net.Sockets;
using ClassroomServer;
using Xunit;

namespace ClassroomServer.Tests;

public class SmokeTests : IDisposable
{
    private readonly string _dir=Path.Combine(Directory.GetCurrentDirectory(),"_test_runs","run-"+Guid.NewGuid().ToString("N"));
    private readonly Manager _m;
    private readonly string _entry="Aa1!"+Guid.NewGuid().ToString("N");
    public SmokeTests(){Directory.CreateDirectory(_dir);_m=new Manager(Path.Combine(_dir,"m.sqlite3"),1000);}
    public void Dispose(){_m.Dispose();try{Directory.Delete(_dir,true);}catch{}}

    [Fact] public void Manager_Audit_Retention_Backup()
    {
        Assert.Equal(1,_m.SchemaVersion);_m.CreateUser("admin","Админ",_entry,"admin");
        Assert.True(_m.HasPermission("teacher","command.send"));Assert.False(_m.HasPermission("teacher","audit.view"));
        var rowId=_m.AppendAudit("old","Test","success",createdAt:Util.Iso(DateTimeOffset.UtcNow.AddDays(-200)),details:new Dictionary<string,object>{{"password","must-not-leak"}});
        Assert.DoesNotContain("must-not-leak",Util.Serialize(_m.ListAudit()));
        Assert.ThrowsAny<Exception>(()=>_m.Exec("UPDATE audit_logs SET action='hack' WHERE id=$i",("$i",rowId)));
        Assert.Equal(1,_m.CleanupRetention()["audit"]);Assert.Empty(_m.ListAudit());
        var backup=_m.Backup(Path.Combine(_dir,"backups"),1);Assert.True(File.Exists(backup));
    }
    private JsonObject Call(Core core,string cid,string op,params (string,object?)[] fields)
    {var m=new JsonObject{["v"]=1,["id"]="t",["op"]=op};foreach(var (k,v) in fields)m[k]=Util.Node(v);var r=core.Handle(m,cid);Assert.True(Util.Bool(r,"ok"),r.ToJsonString());return r["result"]!.AsObject();}

    [Fact] public void Core_Registration_Lease_Command_Result()
    {
        var cfg=new ServerConfig{DbPath=_m.DbPath,AllowPlaintextLocalhost=true,VpsStorageDir=Path.Combine(_dir,"vps")};
        var sent=new List<(string,JsonObject)>();var core=new Core(_m,cfg,(cid,msg)=>sent.Add((cid,msg)));
        _m.CreateUser("admin","Админ",_entry,"admin");var room=_m.CreateClassroom("101","101");
        var at=Call(core,"adm","staff.login",("username","admin"),("password",_entry))["access_token"]!.ToString();
        var rk=Call(core,"adm","registration_key.create",("access_token",at),("classroom_id",room["id"]),("ttl_seconds",60));
        var pc=Call(core,"new","register.workstation",("name","PC-1"),("display_name","Экран"),("registration_key",rk["key"]));
        Call(core,"a1","workstation.login",("workstation_id",pc["id"]!.ToString()),("access_token",pc["access_token"]!.ToString()));
        var le=Call(core,"a1","lease.acquire",("access_token",at),("classroom_id",room["id"]));Assert.Equal("admin",(string?)le["holder"]);
        var g=Call(core,"a1","command.send",("access_token",at),("module","Network"),("action","bolck.app"),("target",new{type="classroom",id=room["id"]!.ToString()}),("payload",new{app="game.exe"}));
        var cmd=g["commands"]![0]!.AsObject();Assert.Equal("dispatched",(string?)cmd["status"]);Assert.Contains(sent,x=>x.Item1=="a1"&&Util.Str(x.Item2,"event")=="command");
        foreach(var st in new[]{"acknowledged","running","succeeded"})Call(core,"a1","command.status",("workstation_id",pc["id"]!.ToString()),("access_token",pc["access_token"]!.ToString()),("command_id",cmd["id"]!.ToString()),("status",st),("result",new{ok=true}));
        Assert.Equal("succeeded",(string?)_m.GetCommand(cmd["id"]!.ToString())["status"]);Assert.Single(_m.ListAudit(action:"command.send"));
        var entered=_m.ListAudit(action:"staff.login");Assert.NotEmpty(entered);Assert.Contains("127.0.0.1",Util.Serialize(entered[0]["details"]));
        Call(core,"adm","staff.logout",("access_token",at));var exited=_m.ListAudit(action:"staff.logout");Assert.NotEmpty(exited);Assert.Contains("\"username\":\"admin\"",Util.Serialize(exited[0]["details"]));Assert.Contains("\"role\":\"admin\"",Util.Serialize(exited[0]["details"]));
        var pcLogins=_m.ListAudit(action:"workstation.login");Assert.NotEmpty(pcLogins);Assert.Contains("127.0.0.1",Util.Serialize(pcLogins[0]["details"]));
    }

    [Fact] public void Internet_Tls_Certificate_Ready()
    {
        var (cert,key)=NetworkSetup.EnsureSelfSigned(Path.Combine(_dir,"tls"));
        Assert.True(File.Exists(cert));Assert.True(File.Exists(key));
        var pem=System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(cert,key);
        Assert.True(pem.HasPrivateKey);
        var cfg=new ServerConfig{Host="0.0.0.0",Port=7443,DbPath=_m.DbPath,AllowPlaintextLocalhost=false,TlsCert=cert,TlsKey=key,VpsStorageDir=Path.Combine(_dir,"vps")};cfg.Validate();
        Assert.NotNull(System.Security.Cryptography.X509Certificates.RSACertificateExtensions.GetRSAPublicKey(pem));
    }
    [Fact] public async Task Internet_Tls_Handshake_Works()
    {
        var sock=new TcpListener(IPAddress.Loopback,0);sock.Start();var port=((IPEndPoint)sock.LocalEndpoint).Port;sock.Stop();
        var (cert,key)=NetworkSetup.EnsureSelfSigned(Path.Combine(_dir,"tls"));
        var cfg=new ServerConfig{Host="0.0.0.0",Port=port,DbPath=_m.DbPath,AllowPlaintextLocalhost=false,TlsCert=cert,TlsKey=key,VpsStorageDir=Path.Combine(_dir,"vps")};cfg.Validate();
        _m.CreateUser("admin","Админ",_entry,"admin");
        await using var server=new CoreServer(_m,cfg);server.Start();
        await using var client=new CoreClient("127.0.0.1",port,cert);
        var info=(await client.Request("system.info"))!.AsObject();Assert.Equal(ClassroomServer.Core.ProtocolVersion,(int)info["protocol_version"]!);
        var login=(await client.Request("staff.login",("username","admin"),("password",_entry)))!.AsObject();Assert.NotNull(login["access_token"]);
    }
}
