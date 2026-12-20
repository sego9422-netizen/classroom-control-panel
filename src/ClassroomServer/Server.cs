using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace ClassroomServer;

public sealed class CoreServer : IAsyncDisposable
{
    private readonly Manager _manager; private readonly ServerConfig _config; private TcpListener? _listener; private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<string, Stream> _streams=new(); private Task? _acceptTask,_maintenance; private int _connections; private X509Certificate2? _tlsCertificate;
    public bool UsedSystemCertificateFallback { get; private set; }
    public Core Core { get; } public int Port => ((IPEndPoint)_listener!.LocalEndpoint).Port;
    public CoreServer(Manager manager,ServerConfig config){_manager=manager;_config=config;Core=new Core(manager,config,Send);}
    private void Send(string cid,JsonObject msg)
    {
        if(!_streams.TryGetValue(cid,out var s))throw new IOException("Соединение закрыто");var bytes=Encoding.UTF8.GetBytes(msg.ToJsonString()+"\n");lock(s)s.Write(bytes);
    }
    public void Start()
    {
        _config.Validate();
        if(!string.IsNullOrEmpty(_config.TlsCert))
        {
            try { _tlsCertificate=LoadServerCertificate(_config.TlsCert,_config.TlsKey!); }
            catch(InvalidOperationException)
            {
                var fallback=NetworkSetup.FindSystemCertificate();
                if(fallback==null)throw;
                _tlsCertificate=fallback;
                UsedSystemCertificateFallback=true;
                try { File.WriteAllText(_config.TlsCert!, _tlsCertificate.ExportCertificatePem()); } catch { }
            }
        }
        _cts=new CancellationTokenSource();_listener=new TcpListener(IPAddress.Parse(_config.Host),_config.Port);_listener.Start();_acceptTask=Task.Run(AcceptLoop);_maintenance=Task.Run(MaintLoop);
    }
    private static X509Certificate2 LoadServerCertificate(string certPath,string keyPath)
    {
        var pem=X509Certificate2.CreateFromPemFile(certPath,keyPath);
        var pfx=pem.Export(X509ContentType.Pkcs12,"classroom-server");
        Exception? last=null;
        foreach(var flags in new[]{X509KeyStorageFlags.UserKeySet|X509KeyStorageFlags.PersistKeySet|X509KeyStorageFlags.Exportable,X509KeyStorageFlags.MachineKeySet|X509KeyStorageFlags.PersistKeySet|X509KeyStorageFlags.Exportable})
        {
            try
            {
                var loaded=X509CertificateLoader.LoadPkcs12(pfx,"classroom-server",flags);
                if(loaded.GetRSAPrivateKey()==null)throw new CryptographicException("В сертификате нет RSA-ключа");
                return loaded;
            }
            catch(CryptographicException ex){last=ex;}
        }
        throw new InvalidOperationException("Не удалось подготовить закрытый ключ TLS. Запустите приложение под обычной учётной записью Windows с доступом к хранилищу ключей пользователя.",last);
    }
    private async Task AcceptLoop()
    {
        while(!_cts!.IsCancellationRequested)
        {
            TcpClient client;try{client=await _listener!.AcceptTcpClientAsync(_cts.Token);}catch{break;}
            _=Task.Run(()=>HandleClient(client));
        }
    }
    private async Task HandleClient(TcpClient client)
    {
        var id=Util.NewId("conn_");var ip=((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();_streams[id]=client.GetStream();
        if(Interlocked.Increment(ref _connections)>_config.MaxConnections){await WriteAsync(_streams[id],new JsonObject{["v"]=1,["ok"]=false,["error"]=new JsonObject{["code"]="too_many_connections",["message"]="Превышен лимит подключений"}});client.Close();return;}
        try
        {
            Stream stream=client.GetStream();
            if(!string.IsNullOrEmpty(_config.TlsCert))
            {
                var ssl=new SslStream(stream,false);await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=_tlsCertificate,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,ClientCertificateRequired=false});stream=ssl;_streams[id]=ssl;
            }
            while(!_cts!.IsCancellationRequested)
            {
                var line=await ReadLine(stream,_config.MaxFrameBytes+1);if(line==null)break;
                JsonObject? msg;try{msg=JsonNode.Parse(line) as JsonObject;}catch{msg=null;}
                if(msg==null){await WriteAsync(stream,new JsonObject{["v"]=1,["ok"]=false,["id"]=null,["error"]=new JsonObject{["code"]="invalid_json",["message"]="Некорректный JSON"}});continue;}
                var resp=Core.Handle(msg,id,ip);await WriteAsync(stream,resp);
                if(Util.Str(msg,"op")=="staff.logout"&&Util.Bool(resp,"ok"))break;
            }
        }
        catch(SocketException){}catch(IOException){}catch(OperationCanceledException){}catch(Exception ex){Console.Error.WriteLine("Connection error: "+ex);}
        finally{_streams.TryRemove(id,out _);Core.Disconnect(id);Interlocked.Decrement(ref _connections);client.Dispose();}
    }
    private static async Task<string?> ReadLine(Stream s,int maxBytes)
    {
        using var ms=new MemoryStream();var b=new byte[1];
        while(ms.Length<maxBytes){var n=await s.ReadAsync(b);if(n==0)return ms.Length==0?null:Encoding.UTF8.GetString(ms.ToArray());if(b[0]==(byte)'\n')return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r');ms.WriteByte(b[0]);}
        throw new IOException("frame_too_large");
    }
    private static async Task WriteAsync(Stream s,JsonObject msg){var bytes=Encoding.UTF8.GetBytes(msg.ToJsonString()+"\n");await s.WriteAsync(bytes);await s.FlushAsync();}
    private async Task MaintLoop()
    {
        try{while(!_cts!.IsCancellationRequested){await Task.Delay(TimeSpan.FromSeconds(30),_cts.Token);Core.Sweep();_manager.CleanupRetention();try{_manager.Backup(_config.BackupDir);}catch{}}}catch(OperationCanceledException){}
    }
    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();_listener?.Stop();foreach(var s in _streams.Values){try{s.Dispose();}catch{}}if(_acceptTask!=null)await Task.WhenAny(_acceptTask,Task.Delay(1000));if(_maintenance!=null)await Task.WhenAny(_maintenance,Task.Delay(1000));_tlsCertificate?.Dispose();_cts?.Dispose();
    }
}

public sealed class ClientError : Exception { public JsonObject Error { get; } public ClientError(JsonObject e):base(Util.Str(e,"message")??"Ошибка") { Error=e; } public string Code=>Util.Str(Error,"code")??""; }

/// <summary>Тестовый/примерный клиент протокола.</summary>
public sealed class CoreClient : IAsyncDisposable
{
    private TcpClient _tcp;private Stream _stream;private StreamReader _reader;private StreamWriter _writer;private int _seq;
    public ConcurrentQueue<JsonObject> Events=new();
    public CoreClient(string host,int port,string? cafile=null)
    {
        _tcp=new TcpClient();_tcp.Connect(host,port);Stream s=_tcp.GetStream();
        if(cafile!=null){
            using var trust=X509Certificate2.CreateFromPem(File.ReadAllText(cafile));
            var pinned=SHA256.HashData(trust.GetRawCertData());
            var ssl=new SslStream(s,false,(_,certificate,_,_)=>{
                if(certificate==null)return false;
                return CryptographicOperations.FixedTimeEquals(pinned,SHA256.HashData(certificate.GetRawCertData()));
            });
            ssl.AuthenticateAsClient(new SslClientAuthenticationOptions{TargetHost=host,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13});
            s=ssl;
        }
        _stream=s;_reader=new StreamReader(s,new UTF8Encoding(false),false,65536,true);_writer=new StreamWriter(s,new UTF8Encoding(false)){AutoFlush=true,NewLine="\n"};
    }
    public async Task<JsonNode?> Request(string op,params (string,object?)[] fields)
    {
        var id=$"r{Interlocked.Increment(ref _seq)}";var m=new JsonObject{["v"]=1,["id"]=id,["op"]=op};foreach(var (k,v) in fields)m[k]=Util.Node(v)?.DeepClone();
        await _writer.WriteLineAsync(m.ToJsonString());
        while(true){var line=await _reader.ReadLineAsync()??throw new IOException("Соединение закрыто");var r=JsonNode.Parse(line)!.AsObject();if(r["event"]!=null){Events.Enqueue(r);continue;}if((string?)r["id"]!=id)continue;if(!Util.Bool(r,"ok"))throw new ClientError(r["error"]!.AsObject());return r["result"]?.DeepClone();}
    }
    public async Task<JsonObject> WaitEvent(Func<JsonObject,bool> pred,int seconds=5)
    {
        var end=DateTimeOffset.UtcNow.AddSeconds(seconds);while(DateTimeOffset.UtcNow<end){foreach(var e in Events){if(pred(e))return e;}await Task.Delay(20);}throw new TimeoutException("Ожидаемое событие не получено");
    }
    public async ValueTask DisposeAsync(){_tcp.Dispose();await Task.CompletedTask;}
}
