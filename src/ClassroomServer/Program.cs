using System.Text;
using System.Text.Json.Nodes;

namespace ClassroomServer;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding=Encoding.UTF8;
        if(args.Length==0){Console.WriteLine("Команды: gen-config | init | serve | backup | cleanup");return 1;}
        var cmd=args[0];string? Arg(string name){var i=Array.IndexOf(args,name);return i>=0&&i+1<args.Length?args[i+1]:null;}
        if(cmd=="gen-config"){var path=Arg("--output")??"config.json";var local=args.Contains("--local");var c=new ServerConfig{AllowPlaintextLocalhost=local};File.WriteAllText(path,JsonSerializerIndented(c));Console.WriteLine(path);return 0;}
        var cfgPath=Arg("--config")??"config.json";var cfg=ServerConfig.Load(cfgPath);
        if(cmd=="init")
        {
            cfg.Validate();using var m=new Manager(cfg.DbPath);var user=Arg("--username")??"admin";if(m.GetUserByUsername(user)!=null)throw new InvalidOperationException("Пользователь уже существует");var pass=Arg("--password")??Environment.GetEnvironmentVariable("CORE_ADMIN_PASSWORD");if(string.IsNullOrEmpty(pass)){Console.Write("Пароль администратора: ");pass=ReadHidden();}
            var u=m.CreateUser(user,Arg("--display-name")??"Администратор",pass!,"admin");Dictionary<string,object?>? room=null;if(args.Contains("--demo-classroom"))room=m.CreateClassroom("Демонстрационная аудитория","101");Console.WriteLine(Util.Serialize(new{user=u,classroom=room,schema_version=m.SchemaVersion,db_path=cfg.DbPath}));return 0;
        }
        if(cmd=="backup"){using var m=new Manager(cfg.DbPath);Console.WriteLine(m.Backup(cfg.BackupDir));return 0;}
        if(cmd=="cleanup"){using var m=new Manager(cfg.DbPath);Console.WriteLine(Util.Serialize(m.CleanupRetention()));return 0;}
        if(cmd=="serve")
        {
            cfg.Validate();Directory.CreateDirectory(cfg.TechnicalLogDir);using var m=new Manager(cfg.DbPath);await using var s=new CoreServer(m,cfg);s.Start();Console.WriteLine($"Core слушает {cfg.Host}:{s.Port} TLS={!string.IsNullOrEmpty(cfg.TlsCert)}");var done=new TaskCompletionSource();Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;done.TrySetResult();};AppDomain.CurrentDomain.ProcessExit+=(_,_)=>done.TrySetResult();await done.Task;return 0;
        }
        Console.Error.WriteLine("Неизвестная команда");return 1;
    }
    private static string JsonSerializerIndented(object o)=>System.Text.Json.JsonSerializer.Serialize(o,new System.Text.Json.JsonSerializerOptions(Util.JsonOpts){WriteIndented=true});
    private static string ReadHidden(){var s=new StringBuilder();while(true){var k=Console.ReadKey(true);if(k.Key==ConsoleKey.Enter){Console.WriteLine();return s.ToString();}if(k.Key==ConsoleKey.Backspace){if(s.Length>0)s.Length--;}else if(!char.IsControl(k.KeyChar))s.Append(k.KeyChar);}}
}
