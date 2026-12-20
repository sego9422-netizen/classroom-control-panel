using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClassroomServer;

public sealed class AppException : Exception
{
    public string Code { get; }
    public int Status { get; }
    public object? Details { get; }
    public AppException(string code, string message, int status = 400, object? details = null) : base(message)
    { Code = code; Status = status; Details = details; }
}

public static class Util
{
    public static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
    public static string Iso(DateTimeOffset? value = null) => (value ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
    public static DateTimeOffset ParseIso(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    public static string NewId(string prefix = "") => prefix + Guid.NewGuid().ToString();
    public static string Token() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    public static string Serialize(object? value) => JsonSerializer.Serialize(value, JsonOpts);
    public static JsonNode? Node(object? value) => JsonSerializer.SerializeToNode(value, JsonOpts);
    public static string Dumps(object? value) => Serialize(value);

    public static string HashPassword(string password, int iterations = 210000)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 12) throw new AppException("validation_error", "Пароль должен содержать не менее 12 символов");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2_sha256${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }
    public static bool VerifyPassword(string password, string encoded)
    {
        try
        {
            var p = encoded.Split('$');
            if (p.Length != 4 || p[0] != "pbkdf2_sha256") return false;
            var salt = Convert.FromBase64String(p[2]);
            var expected = Convert.FromBase64String(p[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, int.Parse(p[1]), HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch { return false; }
    }
    public static string? Str(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    public static int Int(JsonObject? o, string key, int fallback = 0) => o?[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : fallback;
    public static long Long(JsonObject? o, string key, long fallback = 0) => o?[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : fallback;
    public static bool Bool(JsonObject? o, string key, bool fallback = false) => o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
    public static JsonObject? Obj(JsonObject? o, string key) => o?[key] as JsonObject;
    public static JsonArray? Arr(JsonObject? o, string key) => o?[key] as JsonArray;
    public static bool HasSecret(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            foreach (var kv in o)
                if (SecretWord(kv.Key) || HasSecret(kv.Value)) return true;
        }
        else if (node is JsonArray a)
            foreach (var x in a) if (HasSecret(x)) return true;
        return false;
    }
    private static bool SecretWord(string key) { var k = key.ToLowerInvariant(); return new[]{"password","passwd","secret","token","private_key","credential"}.Any(k.Contains); }
    public static JsonNode? Redact(JsonNode? node)
    {
        if (node is JsonObject o) { var r = new JsonObject(); foreach (var kv in o) r[kv.Key] = SecretWord(kv.Key) ? JsonValue.Create("[REDACTED]") : Redact(kv.Value)?.DeepClone(); return r; }
        if (node is JsonArray a) { var r = new JsonArray(); foreach (var x in a) r.Add(Redact(x)?.DeepClone()); return r; }
        return node?.DeepClone();
    }
}
